using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Hosting;

/// <summary>検査用の失敗注入点。各段階の<b>完了直後</b>に呼ばれ、例外を投げるとその段階の失敗として退避から巻き戻す。<see cref="BeforePostVerify"/>は<c>sem.runtime.lock</c>を手放した後（製品と同じ起動時検証の直前）。</summary>
public enum RestoreStage { AfterPreRestore, AfterPrepare, AfterOldMoved, AfterKeysPlaced, AfterDbPlaced, BeforePostVerify }

/// <summary>検査用の差し込み口。製品は渡さない（root判定は実プロセス、失敗注入なし）。</summary>
public sealed record RestoreBackupHooks(Func<RestoreStage, Task>? Fault = null, bool? TreatAsRoot = null);

public enum RestoreOutcome { Listed, Checked, Restored, Rejected, Failed, Partial }

/// <summary>一覧の1件。値は固定語・名前・UTC時刻だけ（パス・秘密を持たない）。<see cref="Migrations"/>は match／mismatch／unreadable。</summary>
public sealed record RestoreListItem(string Name, string Kind, string CreatedAtUtc, string Migrations);

/// <summary>復元コマンドの結果。値は固定語・名前・件数だけで、パス・例外本文を持たない。</summary>
public sealed record RestoreResult(RestoreOutcome Outcome, string? Reason = null, string? Stage = null, bool RollbackComplete = true,
    IReadOnlyList<RestoreListItem>? Items = null, int Unverified = 0, string? Name = null, string? Kind = null, string? PreRestore = null,
    int Migrations = 0, int Files = 0, string? SnapshotId = null, int Users = 0, int Suppressed = 0, bool CleanupIncomplete = false, string? Work = null, int Erased = 0);

/// <summary>Web画面の「復旧の予約」から呼ぶときの由来。<see cref="RequestedBy"/>は予約した全体管理者の利用者ID（復元後の監査 <c>BackupRestored</c> の詳細へ書く）。運用者コマンドは渡さない。</summary>
public sealed record RestoreOrigin(string RequestedBy);

/// <summary>
/// 復元 第1段階（設計書10.3・10.4。<c>--host-operator restore-backup --list|--check|--confirm</c>）。アプリ停止中に実行する前提で、
/// <c>sem.runtime.lock</c>が取れなければ（稼働中は）何も変えず拒否する。<c>--list</c>・<c>--check</c>は何も書き換えない。
/// <c>--confirm</c>は、選んだコピーの検証→復元前の退避（<c>pre-restore-*</c>）→作業領域で準備（SecurityStamp更新・未送信配信の抑止・監査）→
/// 今のDB・鍵を退避して上書きなしで配置→検証→製品と同じ起動時検証、の順で行い、確定前の失敗は退避から巻き戻す。
/// 復元元のコピー（保存先）は書き換えない。Web UIからの復元（第2段階）・migrationの適用・DBの新規作成はここに含めない。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public static class BackupRestorer
{
    const UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    public const string WorkPrefix = ".sem-restore-";
    /// <summary>監査行（Audits.Action）の名前。操作履歴の表示名の対応表（OperationHistoryCatalog）に載せる。</summary>
    public const string AuditAction = "BackupRestored";
    const string Marker = "verified.json";
    static readonly Regex KeyEntry = new(@"^keys/[^/\\\x00-\x1f]+\.xml\z", RegexOptions.CultureInvariant);
    static readonly Regex Sha = new(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    static RestoreResult Reject(string reason) => new(RestoreOutcome.Rejected, Reason: reason);

    static string[] KnownMigrations()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite("Data Source=:memory:").Options);
        return db.Database.GetMigrations().ToArray();
    }

    // 全モード共通の前提検査（何も作らない）。拒否の語（問題なければnull）と、検査済みの保存先の実体を返す。
    static string? Precheck(ProductSettings product, BackupSettings backup, RestoreBackupHooks? hooks, out string root)
    {
        root = "";
        if (!OperatingSystem.IsLinux()) return "unsupported-platform";
        try {
            root = Path.GetFullPath(backup.Directory);
            try { StorageLease.RejectLinks(root); } catch (InvalidOperationException) { return "symlink"; }
            if (hooks?.TreatAsRoot ?? (Environment.IsPrivilegedProcess || Environment.UserName == "root")) return "root-not-allowed";
            if (!Directory.Exists(root)) return "backup-directory-missing";
            // 他者が書ける保存先は受け入れない。所有者UIDの照合は作らない（既存の仮判断に従う）。
            if ((File.GetUnixFileMode(root) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0) return "unsafe-permissions";
            return null;
        } catch (UnauthorizedAccessException) { return "permission-denied"; }
        catch (IOException) { return "backup-directory-missing"; }
    }

    static string Stamp(string name) { var i = name.IndexOf('T'); return name.Substring(i - 8, 8 + 1 + 9); }
    static string CreatedAt(string name) =>
        DateTime.TryParseExact(Stamp(name), "yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)
            ? t.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) : "unknown";
    static string KindOf(string name) => name.StartsWith("auto-", StringComparison.Ordinal) ? "auto" : name.StartsWith("manual-", StringComparison.Ordinal) ? "manual"
        : name.StartsWith("pre-migrate-", StringComparison.Ordinal) ? "pre-migrate" : "pre-restore";

    static bool IsRealDirectory(string path) { var d = new DirectoryInfo(path); return d.Exists && d.LinkTarget is null && (d.Attributes & FileAttributes.ReparsePoint) == 0; }
    static bool ContainsLink(string dir)
    {
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly)) {
            if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0) return true;
            if (entry is DirectoryInfo child && ContainsLink(child.FullName)) return true;
        }
        return false;
    }

    // ---- --list ----------------------------------------------------------------------------------------------

    /// <summary>保存先の検証済みコピー（自動・手動・復元前）を新しい順に一覧する。未検証の残骸・形式外・リンクは載せず、残骸の件数だけ数える。</summary>
    public static RestoreResult List(ProductSettings product, BackupSettings backup, RestoreBackupHooks? hooks = null)
    {
        var reason = Precheck(product, backup, hooks, out var root);
        if (reason is not null) return Reject(reason);
        try {
            var known = KnownMigrations();
            var items = new List<RestoreListItem>(); var unverified = 0;
            foreach (var name in Directory.EnumerateDirectories(root).Select(Path.GetFileName).Select(n => n!).Where(BackupNames.IsRestorableName)
                         .OrderByDescending(Stamp, StringComparer.Ordinal).ThenByDescending(n => n, StringComparer.Ordinal)) {
                var dir = Path.Combine(root, name);
                if (!IsRealDirectory(dir)) continue;
                if (!BackupRetention.IsVerified(dir)) { unverified++; continue; }
                items.Add(new(name, KindOf(name), CreatedAt(name), MigrationState(dir, known)));
            }
            return new(RestoreOutcome.Listed, Items: items, Unverified: unverified);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Reject("backup-directory-missing"); }
    }

    static string MigrationState(string dir, string[] known)
    {
        try {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, Marker)));
            if (!doc.RootElement.TryGetProperty("migrations", out var m) || m.ValueKind != JsonValueKind.Array || m.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)) return "unreadable";
            return m.EnumerateArray().Select(x => x.GetString()!).SequenceEqual(known, StringComparer.Ordinal) ? "match" : "mismatch";
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return "unreadable"; }
    }

    // ---- 検査（--check と --confirm の最初の段階。何も書き換えない） -------------------------------------------------

    sealed record Inspection(string Name, string Kind, string Dir, string Database, string KeysDirectory, (string File, string Sha)[] Files, int Migrations);

    static async Task<(Inspection? Result, string? Reason)> InspectAsync(string root, string name, CancellationToken ct)
    {
        if (!BackupNames.IsRestorableName(name)) return (null, "invalid-name");
        try {
            var dir = Path.Combine(root, name);
            try { StorageLease.RejectLinks(dir); } catch (InvalidOperationException) { return (null, "link-detected"); }
            if (!Directory.Exists(dir)) return (null, "not-found");
            if (!IsRealDirectory(dir) || ContainsLink(dir)) return (null, "link-detected");

            // verified.json：存在・JSON・files。無ければ検証済みとみなさない（残骸）。
            var marker = new FileInfo(Path.Combine(dir, Marker));
            if (!marker.Exists || marker.Length > 16 * 1024 * 1024) return (null, "not-verified");
            JsonDocument doc;
            try { doc = JsonDocument.Parse(File.ReadAllBytes(marker.FullName)); } catch (JsonException) { return (null, "not-verified"); }
            string[] migrations; (string File, string Sha)[] files;
            using (doc) {
                var r = doc.RootElement;
                if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("files", out var f) || f.ValueKind != JsonValueKind.Array) return (null, "not-verified");
                try {
                    files = f.EnumerateArray().Select(x => (x.GetProperty("file").GetString()!, x.GetProperty("sha256").GetString()!)).ToArray();
                    if (!r.TryGetProperty("migrations", out var m) || m.ValueKind != JsonValueKind.Array) return (null, "invalid-manifest");
                    migrations = m.EnumerateArray().Select(x => x.GetString()!).ToArray();
                } catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or ArgumentNullException) { return (null, "invalid-manifest"); }
            }
            // 記録されたファイルは database.sqlite と keys/*.xml だけ（重複・上位への参照を許さない）。
            if (files.Any(x => x.File is null || x.Sha is null || !Sha.IsMatch(x.Sha) || (x.File != "database.sqlite" && !KeyEntry.IsMatch(x.File))) ||
                files.Select(x => x.File).Distinct(StringComparer.Ordinal).Count() != files.Length || files.Count(x => x.File == "database.sqlite") != 1 ||
                files.Count(x => x.File != "database.sqlite") is < 1 or > 256) return (null, "invalid-manifest");
            // 実体がちょうど記録どおり（余分・欠落なし）で、SHA-256が一致すること。
            var all = Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories);
            if (all.Where(Directory.Exists).Any(d => Path.GetRelativePath(dir, d) != "keys")) return (null, "file-set-mismatch");
            var actual = all.Where(p => !Directory.Exists(p)).Select(p => Path.GetRelativePath(dir, p).Replace('\\', '/')).Where(r => r != Marker).Order(StringComparer.Ordinal).ToArray();
            if (!actual.SequenceEqual(files.Select(x => x.File).Order(StringComparer.Ordinal), StringComparer.Ordinal)) return (null, "file-set-mismatch");
            foreach (var (file, sha) in files)
                if (!string.Equals(SnapshotParts.HashFile(Path.Combine(dir, file)), sha, StringComparison.Ordinal)) return (null, "checksum-mismatch");

            var db = Path.Combine(dir, "database.sqlite"); var keys = Path.Combine(dir, "keys");
            try { BackupRunner.CheckIntegrity(db); } catch (Exception e) when (e is InvalidOperationException or SqliteException) { return (null, "integrity-failed"); }
            if (!migrations.SequenceEqual(KnownMigrations(), StringComparer.Ordinal)) return (null, "migration-mismatch");
            try { SnapshotParts.RequireKeyElement(keys); }
            catch (Exception e) when (e is InvalidOperationException or System.Xml.XmlException) { return (null, "key-ring-invalid"); }
            try { await SnapshotParts.VerifyCopyAsync(db, keys, SqliteOpenMode.ReadOnly, null, ct); }
            catch (InvalidOperationException e) { return (null, e.Message == "SEM_PRODUCT_INVALID_KEY_RING" ? "key-ring-invalid" : "migration-mismatch"); }
            catch (SqliteException) { return (null, "integrity-failed"); }
            catch (Exception e) when (e is System.Xml.XmlException or System.Security.Cryptography.CryptographicException or FormatException or ArgumentException) { return (null, "key-ring-invalid"); }
            SqliteConnection.ClearAllPools();
            return (new(name, KindOf(name), dir, db, keys, files, migrations.Length), null);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, "unreadable"); }
    }

    // ---- --check ---------------------------------------------------------------------------------------------

    /// <summary>復元前の検査だけ（10.3-1）。保存先・今のDB・鍵には何も書かない。アプリが稼働中でも実行できる。</summary>
    public static async Task<RestoreResult> CheckAsync(ProductSettings product, BackupSettings backup, string name, RestoreBackupHooks? hooks = null, CancellationToken ct = default)
    {
        var reason = Precheck(product, backup, hooks, out var root);
        if (reason is not null) return Reject(reason);
        var (inspection, why) = await InspectAsync(root, name, ct);
        return inspection is null ? Reject(why!) : new(RestoreOutcome.Checked, Name: inspection.Name, Kind: inspection.Kind, Migrations: inspection.Migrations, Files: inspection.Files.Length);
    }

    // ---- --confirm -------------------------------------------------------------------------------------------

    /// <summary>復元の全手順（10.3）。確定前の失敗は退避から巻き戻して <see cref="RestoreOutcome.Failed"/>、確定後の後片付けだけの失敗は <see cref="RestoreOutcome.Partial"/>。</summary>
    public static async Task<RestoreResult> ConfirmAsync(ProductSettings product, BackupSettings backup, string name, RestoreBackupHooks? hooks = null, TimeProvider? clock = null, CancellationToken ct = default, RestoreOrigin? origin = null)
    {
        clock ??= TimeProvider.System;
        var reason = Precheck(product, backup, hooks, out var root);
        if (reason is not null) return Reject(reason);
        var (inspection, why) = await InspectAsync(root, name, ct);
        if (inspection is null) return Reject(why!);

        var data = Path.GetDirectoryName(product.Database)!;
        var keysDir = product.Authentication.KeysDirectory;
        var db = product.Database;
        string[] sidecars = [db + "-wal", db + "-shm", db + "-journal"];
        try {
            try { foreach (var p in new[] { data, db, keysDir, product.BackupDirectory }.Concat(sidecars)) StorageLease.RejectLinks(p); }
            catch (InvalidOperationException) { return Reject("symlink"); }
            // 復元は今のDB・鍵を置き換える操作で、DBを新規に作る経路ではない（無ければ init-storage を先に行う）。
            if (Directory.Exists(data) && Directory.EnumerateFileSystemEntries(data, WorkPrefix + "*").Any()) return Reject("staging-present"); // 前回の失敗の痕跡。人が確認するまで進めない
            if (!File.Exists(db) || !Directory.Exists(keysDir) || !Directory.Exists(product.BackupDirectory)) return Reject("target-not-ready");
            SnapshotParts.ListKeyFiles(keysDir);
        } catch (InvalidOperationException) { return Reject("target-not-ready"); }
        catch (UnauthorizedAccessException) { return Reject("permission-denied"); }
        catch (IOException) { return Reject("target-not-ready"); }

        // アプリ停止中であること（runtime lockが取れる）。稼働中は何も変えない。
        StorageLease? lease = null;
        try { lease = StorageLease.Acquire(data); }
        catch (InvalidOperationException) { return Reject("storage-not-ready"); }
        FileStream? backupLock = null;
        try { backupLock = BackupRunner.TryLock(root); } catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { }
        if (backupLock is null) { lease.Dispose(); return Reject("busy"); }

        return await RunConfirmedAsync(product, backup, inspection, root, data, hooks, clock, lease, backupLock, ct, origin);
    }

    static async Task<RestoreResult> RunConfirmedAsync(ProductSettings product, BackupSettings backup, Inspection source, string root, string data,
        RestoreBackupHooks? hooks, TimeProvider clock, StorageLease lease, FileStream backupLock, CancellationToken ct, RestoreOrigin? origin)
    {
        var db = product.Database; var keysDir = product.Authentication.KeysDirectory;
        var work = Path.Combine(data, WorkPrefix + Guid.NewGuid().ToString("N"));
        var stage = "pre-restore"; string? preName = null;
        var moves = new List<(string From, string To)>();   // 退避（今のDB・鍵を作業領域へ）。巻き戻しは逆順
        var placedKeys = new List<string>();                 // keys/ へ置いた復元側の鍵ファイル名
        var placedDb = false;
        var committed = false;
        StorageLease? held = lease;
        try {
            // 1. 復元前の退避：今のDB＋鍵の検証済みコピー。作れなければ復元しない。
            var runner = new BackupRunner(product, backup, new BackupRunnerOptions(clock, TextWriter.Null, RefuseRoot: false));
            var pre = await runner.CreatePreRestoreAsync(root, ct);
            preName = pre.Name;
            if (!pre.Succeeded) {
                // 何も置き換えていない（巻き戻す物なし）。作りかけの退避は検証済みでないまま残る（削除しない）。
                RecordStatus(root, clock, pre.Stage == "pre-restore-limit" ? "refused" : "failed", source.Name, null, "pre-restore");
                return pre.Stage == "pre-restore-limit" ? Reject("pre-restore-limit") : new(RestoreOutcome.Failed, Stage: "pre-restore", Reason: pre.Stage);
            }
            await Fault(hooks, RestoreStage.AfterPreRestore);

            // 2. 作業領域（DBと同じ場所）へ復元元をコピーし、記録どおりのSHA-256であることを確かめる。復元元は書き換えない。
            stage = "prepare";
            Directory.CreateDirectory(work, Dir700);
            foreach (var d in new[] { "new-keys", "old", "old-keys" }) Directory.CreateDirectory(Path.Combine(work, d), Dir700);
            var stagedDb = Path.Combine(work, "database.sqlite");
            var stagedKeys = Path.Combine(work, "new-keys");
            foreach (var (file, sha) in source.Files) {
                var target = file == "database.sqlite" ? stagedDb : Path.Combine(stagedKeys, Path.GetFileName(file));
                await using (var input = File.OpenRead(Path.Combine(source.Dir, file)))
                await using (var output = SnapshotParts.CreateNew(target)) { await input.CopyToAsync(output, ct); output.Flush(true); }
                if (!string.Equals(SnapshotParts.HashFile(target), sha, StringComparison.Ordinal)) throw new InvalidOperationException();
            }
            await Fault(hooks, RestoreStage.AfterPrepare);

            // 3. 作業コピー上の調整（10.3-5・6・7）。
            stage = "adjust";
            var (users, suppressed, erased) = Adjust(stagedDb, source.Name, preName!, clock.GetUtcNow(), Path.Combine(root, preName!, "database.sqlite"), origin?.RequestedBy);
            SqliteConnection.ClearAllPools();
            using (var f = new FileStream(stagedDb, FileMode.Open, FileAccess.ReadWrite)) f.Flush(true);
            if (new[] { "-wal", "-shm", "-journal" }.Any(s => File.Exists(stagedDb + s))) throw new InvalidOperationException();

            // 4. 配置前の検証（作業コピー）。
            stage = "verify";
            BackupRunner.CheckIntegrity(stagedDb);
            SnapshotParts.RequireKeyElement(stagedKeys);
            await SnapshotParts.VerifyCopyAsync(stagedDb, stagedKeys, SqliteOpenMode.ReadOnly, null, ct);
            SqliteConnection.ClearAllPools();

            // 5. 上書きしない入れ替え：今のDB（-wal・-shm・-journalも）と鍵を作業領域へ退避し、復元側の鍵とDBを置く。
            stage = "place";
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) {
                var from = db + suffix;
                if (!File.Exists(from)) continue;
                var to = Path.Combine(work, "old", Path.GetFileName(from));
                File.Move(from, to, overwrite: false); moves.Add((from, to));
            }
            foreach (var key in Directory.GetFileSystemEntries(keysDir)) {
                var to = Path.Combine(work, "old-keys", Path.GetFileName(key));
                File.Move(key, to, overwrite: false); moves.Add((key, to));
            }
            await Fault(hooks, RestoreStage.AfterOldMoved);
            foreach (var key in Directory.GetFiles(stagedKeys)) {
                File.Move(key, Path.Combine(keysDir, Path.GetFileName(key)), overwrite: false); placedKeys.Add(Path.GetFileName(key));
            }
            await Fault(hooks, RestoreStage.AfterKeysPlaced);
            File.Move(stagedDb, db, overwrite: false); placedDb = true;
            await Fault(hooks, RestoreStage.AfterDbPlaced);

            // 6. 配置後の検証（lease保持のまま）。続けてleaseを手放し、製品と同じ起動時検証（起動時保全の作成を含む）を通す。
            stage = "verify-placed";
            BackupRunner.CheckIntegrity(db);
            await SnapshotParts.VerifyCopyAsync(db, keysDir, SqliteOpenMode.ReadOnly, null, ct);
            SqliteConnection.ClearAllPools();
            held.Dispose(); held = null;
            await Fault(hooks, RestoreStage.BeforePostVerify);
            stage = "post-verify";
            string snapshotId;
            using (var storage = await ProductStorage.OpenAsync(product, ct)) snapshotId = storage.SnapshotId;

            committed = true;
            var cleanupIncomplete = false;
            try { Directory.Delete(work, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { cleanupIncomplete = true; }
            RecordStatus(root, clock, cleanupIncomplete ? "partial" : "ok", source.Name, preName, null, erased);
            ClearBlock(root);
            return new(cleanupIncomplete ? RestoreOutcome.Partial : RestoreOutcome.Restored, Name: source.Name, PreRestore: preName, SnapshotId: snapshotId,
                Users: users, Suppressed: suppressed, CleanupIncomplete: cleanupIncomplete, Work: cleanupIncomplete ? Path.GetFileName(work) : null, Erased: erased);
        } catch (Exception) when (!committed) {
            // 確定前の失敗：退避から巻き戻す。leaseを手放していれば取り直す（取れなければ何も触らず、人の判断に委ねる）。
            SqliteConnection.ClearAllPools();
            var complete = false;
            try { held ??= StorageLease.Acquire(data); complete = Rollback(); } catch (Exception) { complete = false; }
            RecordStatus(root, clock, complete ? "rolled-back" : "rollback-failed", source.Name, preName, stage);
            if (!complete) MarkBlocked(root);
            return new(RestoreOutcome.Failed, Stage: stage, RollbackComplete: complete, PreRestore: preName, Work: complete ? null : Path.GetFileName(work));
        } finally { held?.Dispose(); backupLock.Dispose(); }

        // 巻き戻し：逆順に戻す。置いた新しいDB・鍵は作業領域へ移す（消さない）。全て戻れたときだけ作業領域を消す。
        bool Rollback()
        {
            var complete = true;
            if (placedDb) { try { File.Move(db, Path.Combine(work, "failed-database.sqlite"), overwrite: true); } catch (Exception) { complete = false; } }
            Directory.CreateDirectory(Path.Combine(work, "failed-keys"), Dir700);
            foreach (var key in placedKeys) { try { File.Move(Path.Combine(keysDir, key), Path.Combine(work, "failed-keys", key), overwrite: true); } catch (Exception) { complete = false; } }
            for (var i = moves.Count - 1; i >= 0; i--) {
                try { File.Move(moves[i].To, moves[i].From, overwrite: false); } catch (Exception) { complete = false; }
            }
            if (complete) { try { Directory.Delete(work, true); } catch (Exception) { /* 作業領域の残りは次回 staging-present で人に知らせる */ } }
            return complete;
        }
    }

    /// <summary>元へ戻せなかった復元の印（<c>restore-blocked</c>）。ある間は通常起動しない（壊れたか中途半端なDBへ利用者が書き込まないため）。運用者が復旧前の退避から戻すと外れる。</summary>
    public const string BlockFileName = "restore-blocked";
    public static bool Blocked(BackupSettings backup) => File.Exists(Path.Combine(backup.Directory, BlockFileName));
    static void MarkBlocked(string root) { try { File.WriteAllText(Path.Combine(root, BlockFileName), "rollback-failed\n"); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* 記録できなくても状態ファイルに rollback-failed は残る */ } }
    static void ClearBlock(string root) { try { File.Delete(Path.Combine(root, BlockFileName)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* 次の起動で再び止まる側に倒す */ } }

    static Task Fault(RestoreBackupHooks? hooks, RestoreStage stage) => hooks?.Fault?.Invoke(stage) ?? Task.CompletedTask;

    // 作業コピー上の調整。1つのトランザクションで、全利用者のSecurityStamp更新（既存ログインの失効）・未送信配信の抑止・削除済みアカウントの再消去・監査 BackupRestored を行う。
    // currentDb＝復元前の退避（pre-restore-*）のDB。バックアップより後に承認された削除を、戻った個人情報から再び消すために読む（読み取り専用）。渡さなければ再消去しない（検査用）。
    internal static (int Users, int Suppressed, int Erased) Adjust(string workDb, string sourceName, string preRestoreName, DateTimeOffset now, string? currentDb = null, string? requestedBy = null)
    {
        using var c = new SqliteConnection(ProductStorage.ConnectionString(workDb)); c.Open();
        using var tx = c.BeginTransaction();
        int Run(string sql, Action<SqliteCommand>? bind = null) { using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql; bind?.Invoke(cmd); return cmd.ExecuteNonQuery(); }
        var users = Run("UPDATE AspNetUsers SET SecurityStamp=lower(hex(randomblob(16))), ConcurrencyStamp=lower(hex(randomblob(16)));");
        // 送信済みか不明な未送信の配信は、バックアップ時点の「未送信」を復元後に再び送らないよう止める（設計15章 Q4：送らない）。
        var suppressed =
            Run("UPDATE DailyDigestMails SET Status='Cancelled', Claim=NULL, LeaseUntil=NULL WHERE Status IN ('Pending','Sending');") +
            Run("UPDATE BusinessNotifications SET Status='Cancelled', Claim=NULL, LeaseUntil=NULL WHERE Status IN ('Pending','Sending');") +
            Run("UPDATE RegistrationMailItems SET Status='Cancelled', Claim=NULL, LeaseUntil=NULL WHERE Status IN ('Pending','Sending');") + // 観覧・取り消し申請の受付メールの送信待ち（復元後に古い知らせを送らない）
            Run("UPDATE EventPushDeliveries SET Status='Cancelled', Claim=NULL, LeaseUntil=NULL WHERE Status IN ('Pending','Sending');") +
            Run("UPDATE EventMailDeliveries SET Status='Cancelled', Claim=NULL, LeaseUntil=NULL WHERE Status IN ('Pending','Sending');") +
            Run("UPDATE EventRollbackMails SET Status='Cancelled', Claim=NULL, LeaseUntil=NULL WHERE Status IN ('Pending','Sending');") + // T57 PR⑤：ロールバック後の知らせのメール（復元後に送らない）
            Run("UPDATE NoticeDeliveries SET Status='Cancelled', Claim=NULL, LeaseUntil=NULL WHERE Status IN ('Pending','Sending');") + // 受信箱の通知のメール・Push（復元後に古い通知を送らない）
            Run("UPDATE AccountDeletionMails SET Status='Cancelled', Claim=NULL, LeaseUntil=NULL WHERE Status IN ('Pending','Sending');") + // アカウント削除の完了メール（復元後に古い知らせを送らない。暗号化した宛先は期限で消える）
            Run("UPDATE AdminNotificationDeliveries SET Status='Cancelled', Claim=NULL, LeaseUntil=NULL WHERE Status IN ('Pending','Sending');") + // 管理者向け通知のメール・Push（復元後に古い通知を送らない）
            Run("UPDATE ManualNotificationMailDeliveries SET Status='Cancelled', Claim=NULL, LeaseUntil=NULL WHERE Status IN ('Pending','Sending');") + // T58 PR-1：任意通知のメール（復元後に古い任意通知を送らない）
            Run("UPDATE ManualNotificationPushDeliveries SET State='Suppressed', Claim=NULL, LeaseUntil=NULL WHERE State IN ('Pending','Claimed');");
        var erased = currentDb is null ? 0 : ReapplyDeletions(c, tx, currentDb, now);
        Run("INSERT INTO Audits (Id, ActorId, Action, EntityId, At, Detail) VALUES ($id, $actor, $action, $entity, $at, $detail);", cmd => {
            cmd.Parameters.AddWithValue("$action", AuditAction);
            cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
            cmd.Parameters.AddWithValue("$actor", HostEmergencyRecovery.ActorId);
            cmd.Parameters.AddWithValue("$entity", sourceName);
            cmd.Parameters.AddWithValue("$at", now.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$detail", "source=" + sourceName + " pre=" + preRestoreName + (requestedBy is null ? "" : " requestedBy=" + requestedBy) + (erased > 0 ? " erased=" + erased : ""));
        });
        tx.Commit();
        return (users, suppressed, erased);
    }

    // 復元前の退避（今のDB）で削除済みの利用者のうち、バックアップに未削除のまま居る人を、作業コピー上で再び消去する（DeletedAccounts の印・承認済みの申請も戻す）。
    // バックアップに居ない利用者（復元で存在しなくなる）は対象外。復旧キーのハッシュも引き継ぐので、本人が受け取った復旧キーは復元後も同じ人の履歴に使える。
    static int ReapplyDeletions(SqliteConnection work, SqliteTransaction tx, string currentDb, DateTimeOffset now)
    {
        var live = new List<(string UserId, long DeletedAt, string Hash, string RequestId, long? RecoveredAt, string? RecoveredTo, long RequestCreatedAt, string? DecidedBy)>();
        using (var current = new SqliteConnection(ProductStorage.ConnectionString(currentDb, SqliteOpenMode.ReadOnly)))
        {
            current.Open();
            using var read = current.CreateCommand();
            read.CommandText = "SELECT d.UserId, d.DeletedAt, d.RecoveryKeyHash, d.RequestId, d.RecoveredAt, d.RecoveredToUserId, r.CreatedAt, r.DecidedBy FROM DeletedAccounts d JOIN AccountDeletionRequests r ON r.Id = d.RequestId ORDER BY d.UserId";
            using var rows = read.ExecuteReader();
            while (rows.Read())
                live.Add((rows.GetString(0), rows.GetInt64(1), rows.GetString(2), rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetInt64(4), rows.IsDBNull(5) ? null : rows.GetString(5), rows.GetInt64(6), rows.IsDBNull(7) ? null : rows.GetString(7)));
        }
        SqliteConnection.ClearAllPools();
        long? Scalar(string sql, params (string, object)[] ps)
        {
            using var cmd = work.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
            var o = cmd.ExecuteScalar(); return o is null or DBNull ? null : Convert.ToInt64(o, CultureInfo.InvariantCulture);
        }
        void Exec(string sql, params (string, object?)[] ps)
        {
            using var cmd = work.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        var count = 0;
        foreach (var d in live)
        {
            if (Scalar("SELECT 1 FROM AspNetUsers WHERE Id=@id", ("@id", d.UserId)) is null) continue;          // 復元で存在しなくなる利用者
            if (Scalar("SELECT 1 FROM DeletedAccounts WHERE UserId=@id", ("@id", d.UserId)) is not null) continue; // バックアップの時点で削除済み
            var decidedBy = d.DecidedBy is not null && Scalar("SELECT 1 FROM AspNetUsers WHERE Id=@id", ("@id", d.DecidedBy)) is not null ? d.DecidedBy : null;
            var recoveredTo = d.RecoveredTo is not null && Scalar("SELECT 1 FROM AspNetUsers WHERE Id=@id", ("@id", d.RecoveredTo)) is not null ? d.RecoveredTo : null;
            // この利用者の確認待ちの申請は、承認済みの1件へ置き換える（理由は空へ消去）。
            Exec("UPDATE AccountDeletionRequests SET Status='Cancelled', Reason='', DecidedAt=@now WHERE UserId=@id AND Status='Pending' AND Id<>@rid", ("@now", now.ToUnixTimeSeconds()), ("@id", d.UserId), ("@rid", d.RequestId));
            if (Scalar("SELECT 1 FROM AccountDeletionRequests WHERE Id=@rid", ("@rid", d.RequestId)) is null)
                Exec("INSERT INTO AccountDeletionRequests (Id, UserId, Reason, Status, CreatedAt, DecidedAt, DecidedBy) VALUES (@rid, @id, '', 'Approved', @c, @at, @by)",
                    ("@rid", d.RequestId), ("@id", d.UserId), ("@c", d.RequestCreatedAt), ("@at", d.DeletedAt), ("@by", decidedBy));
            else
                Exec("UPDATE AccountDeletionRequests SET Status='Approved', Reason='', DecidedAt=@at, DecidedBy=@by WHERE Id=@rid", ("@at", d.DeletedAt), ("@by", decidedBy), ("@rid", d.RequestId));
            Exec("INSERT INTO DeletedAccounts (UserId, DeletedAt, RecoveryKeyHash, RequestId, RecoveredAt, RecoveredToUserId) VALUES (@id, @at, @h, @rid, @ra, @rt)",
                ("@id", d.UserId), ("@at", d.DeletedAt), ("@h", d.Hash), ("@rid", d.RequestId), ("@ra", recoveredTo is null ? null : d.RecoveredAt), ("@rt", recoveredTo));
            AccountErasure.Apply(work, tx, d.UserId);
            count++;
        }
        return count;
    }

    // DBの外の結果記録（DBを戻すとDB内の記録も戻るため。設計10.3-7）。backup.lock保持中に、既存の項目を残して lastRestore だけを置き換える。失敗しても本体の結果は変えない。
    public static void RecordStatus(string root, TimeProvider clock, string result, string source, string? preRestore, string? stage, int erased = 0)
    {
        try {
            var path = Path.Combine(root, BackupRunner.StatusFileName);
            StorageLease.RejectLinks(path);
            JsonObject node;
            try { node = File.Exists(path) ? (JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject ?? new JsonObject()) : new JsonObject(); }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { node = new JsonObject(); }
            if (!node.ContainsKey("schema")) node["schema"] = 1;
            node["lastRestore"] = new JsonObject {
                ["result"] = result, ["source"] = source, ["preRestore"] = preRestore, ["stage"] = stage,
                ["at"] = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["scheduleRestoredFromBackup"] = true
            };
            if (erased > 0) node["lastRestore"]!["erasedAccounts"] = erased;
            var temp = path + ".tmp";
            File.Delete(temp);
            using (var output = SnapshotParts.CreateNew(temp)) { output.Write(System.Text.Encoding.UTF8.GetBytes(node.ToJsonString())); output.Flush(true); }
            File.Move(temp, path, true);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }
}
