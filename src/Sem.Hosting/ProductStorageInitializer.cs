using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Web.Data;
using Microsoft.AspNetCore.Identity;
namespace Sem.Hosting;

/// <summary>検査用の失敗注入点。各段階の<b>完了直後</b>に呼ばれ、例外を投げるとその段階の失敗として巻き戻す。<see cref="BeforePostVerify"/>だけは確定後（lease解放後）で、副作用を起こす用途。</summary>
public enum StorageInitStage { AfterCreateDatabase, AfterMigrate, AfterGenerateKeys, AfterVerify, AfterKeysPlaced, BeforePostVerify }

/// <summary>検査用の差し込み口。製品は渡さない（root判定は実プロセス、失敗注入なし）。</summary>
public sealed record StorageInitHooks(Func<StorageInitStage, Task>? Fault = null, bool? TreatAsRoot = null);

public enum StorageInitOutcome { Initialized, ReadyToInitialize, Rejected, Failed, Partial }

/// <summary>初期化の結果。値は固定語・件数・スナップショットIDだけで、パス・例外本文を持たない。</summary>
public sealed record StorageInitResult(StorageInitOutcome Outcome, string? Reason = null, string? Stage = null, bool RollbackComplete = true,
    int Migrations = 0, string? SnapshotId = null, bool VerifyFailed = false, bool CleanupIncomplete = false);

/// <summary>
/// 新規インストールの初期化（<c>--host-operator init-storage</c>）。空の配置へ「DB（既存migration適用済み）・Data Protection鍵1本・保全先」だけを作る。
/// 利用者・SiteStatesは作らない。<b>DBの配置が確定点</b>で、作業領域（<c>.sem-init-*</c>）で作って製品と同じ<see cref="ProductStorage.OpenAsync"/>で検証してから、
/// 鍵→DBの順に上書きなしで移す。確定前の失敗は今回作ったものだけを戻す（元からあった空directory・ロックファイルは消さない）。自動の再開・清掃はしない。
/// </summary>
public static class ProductStorageInitializer
{
    const UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    const UnixFileMode File600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    const string StagingPrefix = ".sem-init-";
    const string LockName = "sem.runtime.lock";

    public static async Task<StorageInitResult> InitializeAsync(ProductSettings settings, StorageInitHooks? hooks = null, bool checkOnly = false, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux()) return Reject("unsupported-platform");
        var data = Path.GetDirectoryName(settings.Database)!;
        var keys = settings.Authentication.KeysDirectory;
        var backup = settings.BackupDirectory;
        var root = hooks?.TreatAsRoot ?? (Environment.IsPrivilegedProcess || Environment.UserName == "root");
        var reason = PrecheckWithBusy(settings, data, keys, backup, root);
        if (reason is not null) return Reject(reason);
        if (checkOnly) return new(StorageInitOutcome.ReadyToInitialize);

        var created = new List<string>();      // 今回作ったdirectory（作った順）。巻き戻しの削除対象はこの一覧と作業領域だけ
        var id = Guid.NewGuid().ToString("N");
        var dataStage = Path.Combine(data, StagingPrefix + id);
        var keysStage = Path.Combine(keys, StagingPrefix + id);
        var movedKeys = new List<string>();    // keys/へ移した鍵ファイル名
        var committed = false;
        var stage = "create-database";
        StorageLease? lease = null;
        try
        {
            // 2〜5：lease取得前後の検査（TOCTOU）と、無いdirectoryの作成。ここまでの失敗は拒否（確定物なし）。
            try
            {
                if (!Directory.Exists(data)) { Directory.CreateDirectory(data, Dir700); created.Add(data); }
                try { lease = StorageLease.Acquire(data); }
                catch (InvalidOperationException) { Rollback(); return Reject("busy"); }
                reason = Precheck(settings, data, keys, backup, root);
                if (reason is not null) { lease.Dispose(); lease = null; Rollback(); return Reject(reason); }
                foreach (var p in new[] { keys, backup })
                    if (!Directory.Exists(p)) { Directory.CreateDirectory(p, Dir700); created.Add(p); }
            }
            catch (UnauthorizedAccessException) { lease?.Dispose(); lease = null; Rollback(); return Reject("permission-denied"); }

            // 6〜8：作業領域でDB・鍵を作る。
            Directory.CreateDirectory(dataStage, Dir700);
            Directory.CreateDirectory(Path.Combine(dataStage, "db"), Dir700);
            Directory.CreateDirectory(Path.Combine(dataStage, "backup"), Dir700);
            Directory.CreateDirectory(keysStage, Dir700);
            var stagedDb = Path.Combine(dataStage, "db", "database.sqlite");
            using (new FileStream(stagedDb, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = File600 })) { }
            await Fault(hooks, StorageInitStage.AfterCreateDatabase);

            stage = "migrate";
            var migrations = await MigrateAsync(stagedDb, ct);
            await Fault(hooks, StorageInitStage.AfterMigrate);

            stage = "generate-keys";
            var keyFiles = await GenerateKeyAsync(keysStage, ct);
            var manifest = Path.Combine(dataStage, "manifest.json");
            var databaseHash = HashFile(stagedDb);
            await using (var output = new FileStream(manifest, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = File600 }))
            {
                await JsonSerializer.SerializeAsync(output, new { schema = 1, database = new { sha256 = databaseHash }, keys = keyFiles.Select(k => new { file = k, sha256 = HashFile(Path.Combine(keysStage, k)) }).ToArray() }, cancellationToken: ct);
                output.Flush(true);
            }
            await Fault(hooks, StorageInitStage.AfterGenerateKeys);

            // 9：配置前検証。製品の受入条件（OpenAsync）を作業領域だけの設定へ同じ形で適用する。
            stage = "verify";
            var staged = settings with { Database = stagedDb, BackupDirectory = Path.Combine(dataStage, "backup"), Authentication = new AuthenticationSettings(settings.Authentication.PublicOrigin, keysStage, settings.Authentication.TrustedProxies, settings.Authentication.TrustedNetworks) };
            using (await ProductStorage.OpenAsync(staged, ct)) { }
            if (HashFile(stagedDb) != databaseHash) throw new InvalidOperationException();
            await Fault(hooks, StorageInitStage.AfterVerify);

            // 10：配置（上書き禁止）。鍵→DBの順。DBの配置が確定点。
            stage = "place";
            foreach (var key in keyFiles) { File.Move(Path.Combine(keysStage, key), Path.Combine(keys, key), overwrite: false); movedKeys.Add(key); }
            await Fault(hooks, StorageInitStage.AfterKeysPlaced);
            File.Move(stagedDb, settings.Database, overwrite: false);
            committed = true;

            // 11：後片付け（今回の作業領域だけ）。
            var cleanupIncomplete = false;
            try { Directory.Delete(keysStage, true); Directory.Delete(dataStage, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { cleanupIncomplete = true; }
            lease.Dispose(); lease = null;

            // 12：lease解放後に本番設定で事後検証。確定済みなので失敗しても配置物は消さない。
            await Fault(hooks, StorageInitStage.BeforePostVerify);
            try
            {
                using var storage = await ProductStorage.OpenAsync(settings, ct);
                return new(cleanupIncomplete ? StorageInitOutcome.Partial : StorageInitOutcome.Initialized, Migrations: migrations, SnapshotId: storage.SnapshotId, CleanupIncomplete: cleanupIncomplete);
            }
            catch (InvalidOperationException) { return new(StorageInitOutcome.Partial, Migrations: migrations, VerifyFailed: true, CleanupIncomplete: cleanupIncomplete); }
        }
        catch (Exception) when (!committed)
        {
            lease?.Dispose(); lease = null;
            var complete = Rollback();
            return new(StorageInitOutcome.Failed, Stage: stage, RollbackComplete: complete);
        }
        finally { lease?.Dispose(); }

        // 確定点前の失敗の巻き戻し。配置済み鍵を作業領域へ戻し、作業領域と今回作った空directoryだけを消す。
        bool Rollback()
        {
            var complete = true;
            foreach (var key in movedKeys)
            {
                try { File.Move(Path.Combine(keys, key), Path.Combine(keysStage, key), overwrite: false); } catch (Exception) { complete = false; }
            }
            movedKeys.Clear();
            foreach (var path in new[] { keysStage, dataStage })
            {
                try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch (Exception) { complete = false; }
            }
            // 今回作ったdirectoryだけ（後に作ったものから）。dataは再実行で許容されるロックファイルを含むため残す。
            foreach (var path in Enumerable.Reverse(created).Where(p => p != data))
            {
                try { if (Directory.Exists(path)) Directory.Delete(path, false); } catch (Exception) { complete = false; }
            }
            return complete;
        }
    }

    /// <summary>進行中の初期化・起動中のアプリの痕跡に見える拒否は、ロックファイルが既にあって保持されているなら<c>busy</c>として報告する（作成はしない）。</summary>
    static string? PrecheckWithBusy(ProductSettings settings, string data, string keys, string backup, bool root)
    {
        var reason = Precheck(settings, data, keys, backup, root);
        if (reason is not ("staging-present" or "keys-present" or "backup-present" or "data-not-empty" or "database-present" or "database-residue-present" or "invalid-layout")) return reason;
        if (!File.Exists(Path.Combine(data, LockName))) return reason;
        try { using var probe = StorageLease.Acquire(data); }
        catch (InvalidOperationException) { return "busy"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return reason; }
        return Precheck(settings, data, keys, backup, root);
    }

    /// <summary>初期化待ちホスト（<see cref="FirstSetupStartup"/>）が自分の lease を持った後にやり直す前提検査（TOCTOU の吸収）。何も作らない。lease の判定はしない。</summary>
    internal static string? PrecheckHeld(ProductSettings settings, StorageInitHooks? hooks = null)
    {
        var root = hooks?.TreatAsRoot ?? (Environment.IsPrivilegedProcess || Environment.UserName == "root");
        return Precheck(settings, Path.GetDirectoryName(settings.Database)!, settings.Authentication.KeysDirectory, settings.BackupDirectory, root);
    }

    static StorageInitResult Reject(string reason) => new(StorageInitOutcome.Rejected, Reason: reason);
    static Task Fault(StorageInitHooks? hooks, StorageInitStage stage) => hooks?.Fault?.Invoke(stage) ?? Task.CompletedTask;

    /// <summary>lease無しで何も作らずに検査する。拒否の語を返す（問題なければnull）。</summary>
    static string? Precheck(ProductSettings settings, string data, string keys, string backup, bool root)
    {
        if (!OperatingSystem.IsLinux()) return "unsupported-platform";
        try
        {
            var db = settings.Database;
            string[] sidecars = [db + "-wal", db + "-shm", db + "-journal"];
            try { foreach (var p in new[] { data, db, keys, backup }.Concat(sidecars)) StorageLease.RejectLinks(p); }
            catch (InvalidOperationException) { return "symlink"; }
            if (root) return "root-not-allowed";
            bool Exists(string p) => File.Exists(p) || Directory.Exists(p);
            var dataExists = Directory.Exists(data);
            if (Exists(data) && !dataExists) return "invalid-layout";
            if (!Directory.Exists(Path.GetDirectoryName(data)!)) return "invalid-layout";
            // keys／backupは、親が既にあるか、これから作るdata直下であること（mkdir -pはしない）。
            foreach (var p in new[] { keys, backup })
            {
                var parent = Path.GetDirectoryName(p)!;
                if (Exists(p) && !Directory.Exists(p)) return "invalid-layout";
                if (!Directory.Exists(parent) && !(parent == data && !dataExists)) return "invalid-layout";
            }
            if (Exists(db)) return "database-present";
            if (sidecars.Any(Exists)) return "database-residue-present";
            if (Directory.Exists(keys))
            {
                var entries = Directory.GetFileSystemEntries(keys);
                if (entries.Any(e => Path.GetFileName(e).StartsWith(StagingPrefix, StringComparison.Ordinal))) return "staging-present";
                if (entries.Length != 0) return "keys-present";
            }
            if (Directory.Exists(backup) && Directory.GetFileSystemEntries(backup).Length != 0) return "backup-present";
            if (dataExists)
            {
                var entries = Directory.GetFileSystemEntries(data);
                if (entries.Any(e => Path.GetFileName(e).StartsWith(StagingPrefix, StringComparison.Ordinal))) return "staging-present";
                foreach (var entry in entries)
                {
                    if (entry == keys && Directory.Exists(entry)) continue;
                    if (Path.GetFileName(entry) == LockName && File.Exists(entry) && new FileInfo(entry).Length == 0) continue;
                    return "data-not-empty";
                }
            }
            // 他者が書ける既存directoryは受け入れない。所有者UIDの照合は作らない（PRIVILEGED-SETUPの既存の仮判断に従う）。
            foreach (var p in new[] { data, keys, backup })
                if (Directory.Exists(p) && (File.GetUnixFileMode(p) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0) return "unsafe-permissions";
            return null;
        }
        catch (UnauthorizedAccessException) { return "permission-denied"; }
        catch (IOException) { return "invalid-layout"; }
    }

    /// <summary>空の0バイトDBへ既存migrationを適用して閉じ、適用件数を返す。<c>ReadWriteCreate</c>は使わない（呼び出し側が先に空ファイルを作る）。</summary>
    static async Task<int> MigrateAsync(string path, CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(path)));
        services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
        int count;
        await using (var provider = services.BuildServiceProvider())
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await SqliteStorageInitializer.InitializeAsync(db, ct);
            var known = db.Database.GetMigrations().ToArray();
            var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
            if (known.Length == 0 || !known.SequenceEqual(applied, StringComparer.Ordinal)) throw new InvalidOperationException();
            count = applied.Length;
        }
        SqliteConnection.ClearAllPools();
        if (new[] { "-wal", "-shm", "-journal" }.Any(s => File.Exists(path + s))) throw new InvalidOperationException();
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite)) file.Flush(true);
        return count;
    }

    /// <summary>標準APIで鍵を1本だけ作る（自動生成は無効）。鍵ファイル名の一覧を返す。</summary>
    static async Task<string[]> GenerateKeyAsync(string keysStage, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var services = new ServiceCollection();
        services.AddLogging(); // ログの出力先は登録しない
        services.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(keysStage)).DisableAutomaticKeyGeneration();
        await using (var provider = services.BuildServiceProvider())
        {
            var now = DateTimeOffset.UtcNow;
            provider.GetRequiredService<IKeyManager>().CreateNewKey(now, now + provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.NewKeyLifetime);
        }
        ct.ThrowIfCancellationRequested();
        var files = Directory.GetFiles(keysStage);
        if (files.Length != 1 || Path.GetExtension(files[0]) != ".xml") throw new InvalidOperationException();
        File.SetUnixFileMode(files[0], File600);
        using (var file = new FileStream(files[0], FileMode.Open, FileAccess.ReadWrite)) file.Flush(true);
        return [Path.GetFileName(files[0])];
    }

    static string HashFile(string path) { using var stream = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(stream)); }
}
