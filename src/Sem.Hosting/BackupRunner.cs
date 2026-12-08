using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
namespace Sem.Hosting;

public enum BackupKind { Auto, Manual }

/// <summary>1回の実行結果。<see cref="Stage"/>は固定語（ok／unavailable／busy／failed-attempts-limit／space／copy／verify／mark／cancelled）。パス・例外本文は含めない。</summary>
public sealed record BackupOutcome(bool Succeeded, string Stage, string? Name, long Bytes, double Seconds);

public sealed record BackupRunnerOptions(TimeProvider? Clock = null, TextWriter? Error = null, bool RefuseRoot = true, long FreeSpaceMarginBytes = 64L * 1024 * 1024, int KeepAuto = 7, int ManualRetentionDays = BackupRetention.DefaultManualRetentionDays, int RemnantLimit = BackupRetention.DefaultRemnantLimit);

/// <summary>バックアップ先の項目名（7.1の正規表現）。保持（後続PR）も同じ判定を使う。</summary>
public static class BackupNames
{
    public static readonly Regex Auto = new(@"^auto-[0-9]{8}-[0-9]{8}T[0-9]{9}-[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    public static readonly Regex Manual = new(@"^manual-[0-9]{8}T[0-9]{9}-[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    public static bool IsBackupName(string name) => Auto.IsMatch(name) || Manual.IsMatch(name);
    static readonly TimeSpan Jst = TimeSpan.FromHours(9); // JST固定（夏時間なし。コンテナのTZに依存しない）
    public static string Create(BackupKind kind, DateTimeOffset utcNow)
    {
        var stamp = utcNow.UtcDateTime.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
        return kind == BackupKind.Auto ? "auto-" + utcNow.ToOffset(Jst).ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-" + stamp : "manual-" + stamp;
    }
}

/// <summary>
/// 1件のバックアップ（DBのオンラインbackup APIによる整合コピー＋Data Protection鍵）を作り、コピー上で検証してから <c>verified.json</c> を最後に付ける。
/// 稼働中のアプリ（sem.runtime.lock の保持者）の内側から呼ぶ前提で、そのlockは取らない。多重実行は保存先の <c>backup.lock</c> で防ぐ。
/// 保持・削除、時刻判定、API、復元はここに含めない。失敗したコピーは削除せず、<c>verified.json</c> が無いので検証済みとは扱わない。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class BackupRunner(ProductSettings product, BackupSettings backup, BackupRunnerOptions? options = null)
{
    public const string LockFileName = "backup.lock";
    public const string StatusFileName = "backup-status.json";
    private readonly TimeProvider clock = options?.Clock ?? TimeProvider.System;
    private readonly TextWriter error = options?.Error ?? Console.Error;
    private readonly bool refuseRoot = options?.RefuseRoot ?? true;
    private readonly long margin = options?.FreeSpaceMarginBytes ?? 64L * 1024 * 1024;
    private readonly int keepAuto = options?.KeepAuto ?? BackupRetention.DefaultKeepAuto;
    private readonly int remnantLimit = options?.RemnantLimit ?? BackupRetention.DefaultRemnantLimit;
    private readonly int manualRetentionDays = options?.ManualRetentionDays ?? BackupRetention.DefaultManualRetentionDays;
    /// <summary>失敗注入（検査用）。保持が1件を削除する直前に、その名前で呼ぶ。</summary>
    internal Action<string>? RetentionDeleteHook { get; set; }
    /// <summary>失敗注入（検査用）。段階名（copy／verify／mark）に入る直前に呼ぶ。</summary>
    internal Func<string, Task>? StageHook { get; set; }

    public async Task<BackupOutcome> RunAsync(BackupKind kind, CancellationToken ct = default)
    {
        var watch = Stopwatch.StartNew();
        var stage = "unavailable";
        FileStream? held = null;
        string? name = null; long bytes = 0; BackupOutcome? success = null; RetentionResult? retention = null;
        try {
            ct.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsLinux()) throw new InvalidOperationException();
            var root = CheckRoot();
            var lockPath = Path.Combine(root, LockFileName);
            StorageLease.RejectLinks(lockPath);
            try {
                held = new FileStream(lockPath, new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None, UnixCreateMode = SnapshotParts.PrivateFile });
            } catch (IOException) {
                // 他の実行が保存先を使用中。失敗ではないので状態・標準エラーには書かない。
                return new(false, "busy", null, 0, Seconds(watch));
            }
            // 残骸（検証されないまま残ったコピー）が上限に達していれば、人が確認して消すまで新しい作成をしない（設計書7.2-5）。
            stage = "failed-attempts-limit";
            if (BackupRetention.CountRemnants(root) >= remnantLimit) throw new InvalidOperationException();
            stage = "copy";
            var keys = SnapshotParts.ListKeyFiles(product.Authentication.KeysDirectory);
            StorageLease.RejectLinks(product.Database);
            var need = (new FileInfo(product.Database).Length + keys.Sum(k => new FileInfo(k).Length)) * 2 + margin;
            stage = "space";
            if (FreeBytes(root) < need) throw new InvalidOperationException();

            stage = "copy";
            name = BackupNames.Create(kind, clock.GetUtcNow());
            var snapshot = Path.Combine(root, name);
            Directory.CreateDirectory(snapshot, SnapshotParts.PrivateDirectory);
            var keysCopy = Path.Combine(snapshot, "keys");
            Directory.CreateDirectory(keysCopy, SnapshotParts.PrivateDirectory);
            var copy = Path.Combine(snapshot, "database.sqlite");
            using (SnapshotParts.CreateNew(copy)) { }
            await Hook(stage, ct);
            await CopyDatabaseAsync(copy, ct);
            await SnapshotParts.CopyKeysAsync(keys, keysCopy, ct);

            stage = "verify";
            await Hook(stage, ct);
            SnapshotParts.RequireKeyElement(keysCopy);
            if (new[] { "-wal", "-shm", "-journal" }.Any(s => File.Exists(copy + s))) throw new InvalidOperationException();
            CheckIntegrity(copy);
            var migrations = await SnapshotParts.VerifyCopyAsync(copy, keysCopy, SqliteOpenMode.ReadOnly, null, ct);

            stage = "mark";
            await Hook(stage, ct);
            var manifest = Directory.GetFiles(snapshot, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                .Select(p => new { file = Path.GetRelativePath(snapshot, p), sha256 = SnapshotParts.HashFile(p), size = new FileInfo(p).Length }).ToArray();
            bytes = manifest.Sum(m => m.size);
            var seconds = Seconds(watch);
            var marker = Path.Combine(snapshot, "verified.json");
            await using (var output = SnapshotParts.CreateNew(marker)) {
                await JsonSerializer.SerializeAsync(output, new {
                    schema = 1, files = manifest.Select(m => new { m.file, m.sha256 }).ToArray(),
                    kind = kind == BackupKind.Auto ? "auto" : "manual", createdAt = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                    migrations, seconds, bytes
                }, cancellationToken: ct);
                output.Flush(true);
            }
            success = new BackupOutcome(true, "ok", name, bytes, seconds);
            // 今回が検証済みになった後だけ、同じ種類の枠を整理する（7.2-1）。失敗しても今回の成功は取り消さない。
            retention = BackupRetention.Apply(root, name, kind, keepAuto, manualRetentionDays, clock.GetUtcNow(), RetentionDeleteHook);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            stage = "cancelled";
        } catch {
            // 例外本文・パスは出さない。段階の固定語だけ。
        }
        var outcome = success ?? new BackupOutcome(false, stage, name, bytes, Seconds(watch));
        // 状態の記録はlockを手放す前に行う。
        if (held is not null) { Record(Path.GetDirectoryName(held.Name)!, kind, outcome, retention); held.Dispose(); }
        // 失敗時だけ標準エラーへ固定語1行（kindとstageだけ）。成功は書かない。
        if (retention is { Failed: > 0 } or { Result: "scan-failed" }) try { error.WriteLine("SEM_BACKUP_RETENTION_FAILED kind=" + (kind == BackupKind.Auto ? "auto" : "manual") + " stage=" + (retention.Result == "scan-failed" ? "scan" : "delete")); } catch (IOException) { }
        if (!outcome.Succeeded) try { error.WriteLine("SEM_BACKUP_FAILED kind=" + (kind == BackupKind.Auto ? "auto" : "manual") + " stage=" + stage); } catch (IOException) { }
        return outcome;
    }

    /// <summary>検査・計測用：直近の実行でoriginal DBがBUSY／LOCKEDだったために取り直した回数。</summary>
    internal int LastBusyRetries { get; private set; }
    private const int BusyAttempts = 50;
    private static readonly TimeSpan BusyDelay = TimeSpan.FromMilliseconds(100);

    // 原DBはread-only。オンラインbackup APIがWAL・rollback journalのどちらでも取得時点の整合したコピーを作る。
    // BackupDatabaseはsource側のロックが取れないと待たずにSQLITE_BUSY／LOCKEDを返す（計測済み。docsに記録）ので、
    // 空のコピーから取り直す。合計で約5秒（接続のDefaultTimeoutと同程度）までで、超えれば失敗（copy）とする。
    private async Task CopyDatabaseAsync(string copy, CancellationToken ct)
    {
        LastBusyRetries = 0;
        for (var attempt = 1; ; attempt++) {
            try {
                using var original = new SqliteConnection(ProductStorage.ConnectionString(product.Database, SqliteOpenMode.ReadOnly));
                using var destination = new SqliteConnection(ProductStorage.ConnectionString(copy));
                await original.OpenAsync(ct); await destination.OpenAsync(ct);
                original.BackupDatabase(destination);
                // 原DBがWALだとコピーもWAL形式になり、-wal／-shmが残る。単一ファイルで完結させる。
                using var mode = destination.CreateCommand(); mode.CommandText = "PRAGMA journal_mode=DELETE;"; mode.ExecuteNonQuery();
                return;
            } catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6 && attempt < BusyAttempts) {
                LastBusyRetries++;
                File.Delete(copy); using (SnapshotParts.CreateNew(copy)) { }
                await Task.Delay(BusyDelay, ct);
            }
        }
    }

    private async Task Hook(string stage, CancellationToken ct)
    {
        if (StageHook is not null) await StageHook(stage);
        ct.ThrowIfCancellationRequested();
    }

    private string CheckRoot()
    {
        // 設定の検査はBackupSettings.Load。ここでは実体を確かめる：存在・リンクなし・所有者以外が書けない・root実行でない。
        var root = Path.GetFullPath(backup.Directory);
        StorageLease.RejectLinks(root);
        if (!Directory.Exists(root)) throw new InvalidOperationException();
        if (refuseRoot && Environment.IsPrivilegedProcess) throw new InvalidOperationException();
        if ((File.GetUnixFileMode(root) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0) throw new InvalidOperationException();
        return root;
    }

    private static long FreeBytes(string directory) => new DriveInfo(directory).AvailableFreeSpace;
    private static double Seconds(Stopwatch w) => Math.Round(w.Elapsed.TotalSeconds, 3);

    // コピー上のPRAGMA integrity_check（ok）とforeign_key_check（0行）。コピーは書き換えない。
    private static void CheckIntegrity(string copy)
    {
        using var c = new SqliteConnection(ProductStorage.ConnectionString(copy, SqliteOpenMode.ReadOnly));
        c.Open();
        using (var integrity = c.CreateCommand()) {
            integrity.CommandText = "PRAGMA integrity_check;";
            using var r = integrity.ExecuteReader();
            if (!r.Read() || r.GetString(0) != "ok" || r.Read()) throw new InvalidOperationException();
        }
        using var fk = c.CreateCommand(); fk.CommandText = "PRAGMA foreign_key_check;";
        using var rows = fk.ExecuteReader();
        if (rows.Read()) throw new InvalidOperationException();
    }

    // 状態ファイル：固定語・名前・時刻・件数・バイト数・所要秒だけ。lock保持中に一時ファイル経由で置き換える。失敗しても本体の結果は変えない。
    private void Record(string root, BackupKind kind, BackupOutcome outcome, RetentionResult? retention)
    {
        try {
            var path = Path.Combine(root, StatusFileName);
            StorageLease.RejectLinks(path);
            int failures = 0; JsonElement? lastAuto = null, lastManual = null, lastRetention = null;
            try {
                if (File.Exists(path)) {
                    using var old = JsonDocument.Parse(File.ReadAllBytes(path));
                    if (old.RootElement.TryGetProperty("consecutiveFailures", out var f) && f.TryGetInt32(out var n)) failures = n;
                    if (old.RootElement.TryGetProperty("lastAuto", out var a)) lastAuto = a.Clone();
                    if (old.RootElement.TryGetProperty("lastManual", out var m)) lastManual = m.Clone();
                    if (old.RootElement.TryGetProperty("retention", out var rt)) lastRetention = rt.Clone();
                }
            } catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { failures = 0; lastAuto = lastManual = lastRetention = null; }
            var entry = new { kind = kind == BackupKind.Auto ? "auto" : "manual", result = outcome.Stage, name = outcome.Name, at = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), bytes = outcome.Bytes, seconds = outcome.Seconds };
            var entryJson = JsonSerializer.SerializeToElement(entry);
            if (kind == BackupKind.Auto) lastAuto = entryJson; else lastManual = entryJson;
            // 保持の最後の結果（固定語と件数）。この実行で保持をしなかった（失敗）ときは前回の記録を残す。
            if (retention is not null) lastRetention = JsonSerializer.SerializeToElement(new { kind = entry.kind, result = retention.Result, deleted = retention.Deleted, failed = retention.Failed, skipped = retention.Skipped, at = entry.at });
            failures = outcome.Succeeded ? 0 : failures + 1;
            var remnants = BackupRetention.CountRemnants(root);
            var temp = path + ".tmp";
            File.Delete(temp);
            using (var output = SnapshotParts.CreateNew(temp)) {
                JsonSerializer.Serialize(output, new { schema = 1, lastAuto, lastManual, consecutiveFailures = failures, remnants, retention = lastRetention });
                output.Flush(true);
            }
            File.Move(temp, path, true);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }
}
