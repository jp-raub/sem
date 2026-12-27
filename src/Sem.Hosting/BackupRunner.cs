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
    /// <summary>復元前の退避（設計10.3-2）。保持の対象外で、自動では消さない。</summary>
    public static readonly Regex PreRestore = new(@"^pre-restore-[0-9]{8}T[0-9]{9}-[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    /// <summary>
    /// migration適用前のバックアップ（自動適用の設計 3.1・QMIG3）。日次の保持・残骸の対象外。適用に成功した後にだけ、新しい<see cref="BackupRunner.PreMigrateKeep"/>件を残して消す
    /// （<see cref="BackupRetention.ApplyPreMigrate"/>。4回以上前の適用の直前には戻せない）。
    /// 中身は適用<b>前</b>のDB（migration一覧は旧イメージと同じ）なので、戻すときは<b>旧イメージ</b>の <c>restore-backup</c> で復元する。
    /// そのため、この名前を認識する版（本PR以降）を、migrationを含まない更新として<b>先に</b>配置しておく必要がある（それより前のイメージは
    /// <c>pre-migrate-*</c> を <c>invalid-name</c> で拒否する）。
    /// </summary>
    public static readonly Regex PreMigrate = new(@"^pre-migrate-[0-9]{8}T[0-9]{9}-[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    /// <summary>イベント単位のスナップショット（設計 EVENT-BACKUP-ROLLBACK-DESIGN 4.2）。自動は全体の <c>auto-*</c> と同じ時刻部。全体の一覧・復元・残骸の数には含めない（<see cref="IsBackupName"/> は見ない）。</summary>
    public static readonly Regex EventAuto = new(@"^event-auto-[0-9]{8}-[0-9]{8}T[0-9]{9}-[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    public static readonly Regex EventManual = new(@"^event-manual-[0-9]{8}T[0-9]{9}-[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    public static readonly Regex EventPreRollback = new(@"^event-prerb-[0-9]{8}T[0-9]{9}-[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    /// <summary>
    /// サービス管理の設定情報の自動バックアップ（設定を編集・保存するたびに取る。<see cref="ServiceSettingsBackupWriter"/>）。件数の上限はなく、作成から7日を超えたものだけを消す（<see cref="BackupRetention.ApplyServiceSettings"/>）。
    /// 設定の表だけを書き出した小さなJSONで、イベント・利用者・鍵・メールのパスワードは含まない。全体の一覧・復元・残骸の数・日次の保持には含めない（<see cref="IsBackupName"/> は見ない）。
    /// </summary>
    public static readonly Regex ServiceSettings = new(@"^settings-[0-9]{8}T[0-9]{9}-[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    public static string CreateServiceSettings(DateTimeOffset utcNow) =>
        "settings-" + utcNow.UtcDateTime.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
    public static bool IsBackupName(string name) => Auto.IsMatch(name) || Manual.IsMatch(name);
    /// <summary>復元の対象にできる名前（自動・手動・復元前の退避・migration適用前）。</summary>
    public static bool IsRestorableName(string name) => IsBackupName(name) || PreRestore.IsMatch(name) || PreMigrate.IsMatch(name);
    public static string CreatePreRestore(DateTimeOffset utcNow) =>
        "pre-restore-" + utcNow.UtcDateTime.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
    public static string CreatePreMigrate(DateTimeOffset utcNow) =>
        "pre-migrate-" + utcNow.UtcDateTime.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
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
        var progress = new Progress();
        FileStream? held = null;
        BackupOutcome? success = null; RetentionResult? retention = null; string? eventResult = null;
        try {
            ct.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsLinux()) throw new InvalidOperationException();
            var root = CheckRoot();
            held = TryLock(root);
            // 他の実行が保存先を使用中。失敗ではないので状態・標準エラーには書かない。
            if (held is null) return new(false, "busy", null, 0, Seconds(watch));
            // 残骸（検証されないまま残ったコピー）が上限に達していれば、人が確認して消すまで新しい作成をしない（設計書7.2-5）。
            progress.Stage = "failed-attempts-limit";
            if (BackupRetention.CountRemnants(root) >= remnantLimit) throw new InvalidOperationException();
            await CreateSnapshotAsync(root, kind == BackupKind.Auto ? "auto" : "manual", t => BackupNames.Create(kind, t), watch, progress, ct);
            success = new BackupOutcome(true, "ok", progress.Name, progress.Bytes, progress.Seconds);
            // 今回が検証済みになった後だけ、同じ種類の枠を整理する（7.2-1）。失敗しても今回の成功は取り消さない。
            retention = BackupRetention.Apply(root, progress.Name!, kind, keepAuto, manualRetentionDays, clock.GetUtcNow(), RetentionDeleteHook);
            // 自動のときだけ、検証済みになった全体バックアップから同じ時点のイベント単位のスナップショットを作る（設計4.4）。失敗しても全体の成功は取り消さない。
            if (kind == BackupKind.Auto) eventResult = await WriteEventSnapshotsAsync(root, progress.Name!, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            progress.Stage = "cancelled";
        } catch {
            // 例外本文・パスは出さない。段階の固定語だけ。
        }
        var stage = progress.Stage; var name = progress.Name; var bytes = progress.Bytes;
        var outcome = success ?? new BackupOutcome(false, stage, name, bytes, Seconds(watch));
        // 状態の記録はlockを手放す前に行う。
        if (held is not null) { Record(Path.GetDirectoryName(held.Name)!, kind, outcome, retention, eventResult); held.Dispose(); }
        // 失敗時だけ標準エラーへ固定語1行（kindとstageだけ）。成功は書かない。
        if (retention is { Failed: > 0 } or { Result: "scan-failed" }) try { error.WriteLine("SEM_BACKUP_RETENTION_FAILED kind=" + (kind == BackupKind.Auto ? "auto" : "manual") + " stage=" + (retention.Result == "scan-failed" ? "scan" : "delete")); } catch (IOException) { }
        if (!outcome.Succeeded) try { error.WriteLine("SEM_BACKUP_FAILED kind=" + (kind == BackupKind.Auto ? "auto" : "manual") + " stage=" + stage); } catch (IOException) { }
        return outcome;
    }

    /// <summary>検査用：イベント書き出しの失敗注入（段階名で呼ぶ）。</summary>
    internal Func<string, Task>? EventStageHook { get; set; }

    // 固定語（ok／space／copy／verify／mark／remnant-limit）を返す。例外本文・パスは出さない。失敗時は標準エラーへ固定語1行。
    private async Task<string> WriteEventSnapshotsAsync(string root, string fullName, CancellationToken ct)
    {
        var result = await new EventSnapshotWriter(clock, margin, EventStageHook).WriteAutoAsync(root, fullName, remnantLimit, ct);
        if (result.Stage == "ok") BackupRetention.ApplyEventAuto(root, result.Name!, keepAuto, RetentionDeleteHook);
        else try { error.WriteLine("SEM_EVENT_SNAPSHOT_FAILED stage=" + result.Stage); } catch (IOException) { }
        return result.Stage;
    }

    private sealed class Progress { public string Stage = "unavailable"; public string? Name; public long Bytes; public double Seconds; }

    /// <summary>保存先の <c>backup.lock</c> を <c>FileShare.None</c> で開く（<c>StorageLease</c> と同じ作法・リンク拒否）。他が使用中なら null。</summary>
    internal static FileStream? TryLock(string root)
    {
        var lockPath = Path.Combine(root, LockFileName);
        StorageLease.RejectLinks(lockPath);
        try {
            return new FileStream(lockPath, new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None, UnixCreateMode = SnapshotParts.PrivateFile });
        } catch (IOException) { return null; }
    }

    /// <summary>
    /// 復元の直前に、今のDB＋鍵の検証済みコピー <c>pre-restore-*</c> を作る（設計10.3-2）。呼び出し側が <c>backup.lock</c> を保持している前提で、保持・状態・残骸上限は扱わない。
    /// 3件以上たまっていれば作らず <c>pre-restore-limit</c>（自動では消さない）。失敗時の <see cref="BackupOutcome.Stage"/> は固定語（space／copy／verify／mark）。
    /// </summary>
    internal async Task<BackupOutcome> CreatePreRestoreAsync(string root, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var progress = new Progress { Stage = "pre-restore-limit" };
        try {
            if (Directory.EnumerateDirectories(root).Count(d => BackupNames.PreRestore.IsMatch(Path.GetFileName(d))) >= PreRestoreLimit) throw new InvalidOperationException();
            await CreateSnapshotAsync(root, "pre-restore", BackupNames.CreatePreRestore, watch, progress, ct);
            return new(true, "ok", progress.Name, progress.Bytes, progress.Seconds);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            return new(false, "cancelled", progress.Name, progress.Bytes, Seconds(watch));
        } catch {
            return new(false, progress.Stage, progress.Name, progress.Bytes, Seconds(watch));
        }
    }

    /// <summary>復元前の退避の上限。これ以上たまったら復元を拒否し、人の整理を求める（設計10.3-2）。</summary>
    public const int PreRestoreLimit = 3;

    /// <summary>migration適用前のバックアップを残す件数（更新の流れの見直し 3.1）。適用に成功した後にだけ、これより古いものを消す。</summary>
    public const int PreMigrateKeep = 3;

    /// <summary>
    /// migration適用の直前に、今のDB＋鍵の検証済みコピー <c>pre-migrate-*</c> を作る（自動適用の設計 3.1 の <c>backup</c>）。呼び出し側が <c>backup.lock</c> を保持している前提で、
    /// 保持・状態・残骸上限は扱わない（保持は適用に成功した後に <see cref="MigrationApplier"/> が行う）。DBは未適用migrationがある版なので、適用済み一覧が既知一覧の先頭一致であることだけを求める（<c>verified.json</c> の <c>migrations</c> は適用前の一覧）。
    /// 失敗時の <see cref="BackupOutcome.Stage"/> は固定語（space／copy／verify／mark）。
    /// </summary>
    internal async Task<BackupOutcome> CreatePreMigrateAsync(string root, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var progress = new Progress();
        try {
            await CreateSnapshotAsync(root, "pre-migrate", BackupNames.CreatePreMigrate, watch, progress, ct, allowPending: true);
            return new(true, "ok", progress.Name, progress.Bytes, progress.Seconds);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            return new(false, "cancelled", progress.Name, progress.Bytes, Seconds(watch));
        } catch {
            return new(false, progress.Stage, progress.Name, progress.Bytes, Seconds(watch));
        }
    }

    // 1件の中身（DB・鍵のコピーと検証、verified.json）を作る。lockの保持・状態・保持整理は呼び出し側。段階・名前・バイト数は progress へ書く。
    private async Task CreateSnapshotAsync(string root, string kindLabel, Func<DateTimeOffset, string> newName, Stopwatch watch, Progress progress, CancellationToken ct, bool allowPending = false)
    {
        progress.Stage = "copy";
        var keys = SnapshotParts.ListKeyFiles(product.Authentication.KeysDirectory);
        StorageLease.RejectLinks(product.Database);
        var need = (new FileInfo(product.Database).Length + keys.Sum(k => new FileInfo(k).Length)) * 2 + margin;
        progress.Stage = "space";
        if (FreeBytes(root) < need) throw new InvalidOperationException();

        progress.Stage = "copy";
        var name = progress.Name = newName(clock.GetUtcNow());
        var snapshot = Path.Combine(root, name);
        Directory.CreateDirectory(snapshot, SnapshotParts.PrivateDirectory);
        var keysCopy = Path.Combine(snapshot, "keys");
        Directory.CreateDirectory(keysCopy, SnapshotParts.PrivateDirectory);
        var copy = Path.Combine(snapshot, "database.sqlite");
        using (SnapshotParts.CreateNew(copy)) { }
        await Hook(progress.Stage, ct);
        await CopyDatabaseAsync(copy, ct);
        await SnapshotParts.CopyKeysAsync(keys, keysCopy, ct);

        progress.Stage = "verify";
        await Hook(progress.Stage, ct);
        SnapshotParts.RequireKeyElement(keysCopy);
        if (new[] { "-wal", "-shm", "-journal" }.Any(s => File.Exists(copy + s))) throw new InvalidOperationException();
        CheckIntegrity(copy);
        var migrations = await SnapshotParts.VerifyCopyAsync(copy, keysCopy, SqliteOpenMode.ReadOnly, null, ct, allowPending);

        progress.Stage = "mark";
        await Hook(progress.Stage, ct);
        var manifest = Directory.GetFiles(snapshot, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(p => new { file = Path.GetRelativePath(snapshot, p), sha256 = SnapshotParts.HashFile(p), size = new FileInfo(p).Length }).ToArray();
        progress.Bytes = manifest.Sum(m => m.size);
        progress.Seconds = Seconds(watch);
        var marker = Path.Combine(snapshot, "verified.json");
        await using (var output = SnapshotParts.CreateNew(marker)) {
            await JsonSerializer.SerializeAsync(output, new {
                schema = 1, files = manifest.Select(m => new { m.file, m.sha256 }).ToArray(),
                kind = kindLabel, createdAt = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                migrations, seconds = progress.Seconds, bytes = progress.Bytes
            }, cancellationToken: ct);
            output.Flush(true);
        }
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

    internal string CheckRoot()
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
    internal static void CheckIntegrity(string copy)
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
    private void Record(string root, BackupKind kind, BackupOutcome outcome, RetentionResult? retention, string? eventResult)
    {
        try {
            var path = Path.Combine(root, StatusFileName);
            StorageLease.RejectLinks(path);
            int failures = 0; JsonElement? lastAuto = null, lastManual = null, lastRetention = null, lastRestore = null, lastEvent = null;
            try {
                if (File.Exists(path)) {
                    using var old = JsonDocument.Parse(File.ReadAllBytes(path));
                    if (old.RootElement.TryGetProperty("consecutiveFailures", out var f) && f.TryGetInt32(out var n)) failures = n;
                    if (old.RootElement.TryGetProperty("lastAuto", out var a)) lastAuto = a.Clone();
                    if (old.RootElement.TryGetProperty("lastManual", out var m)) lastManual = m.Clone();
                    if (old.RootElement.TryGetProperty("retention", out var rt)) lastRetention = rt.Clone();
                    if (old.RootElement.TryGetProperty("eventSnapshots", out var es)) lastEvent = es.Clone();
                    if (old.RootElement.TryGetProperty("lastRestore", out var lr)) lastRestore = lr.Clone(); // 復元の記録（BackupRestorer）は消さない
                }
            } catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { failures = 0; lastAuto = lastManual = lastRetention = lastRestore = lastEvent = null; }
            var entry = new { kind = kind == BackupKind.Auto ? "auto" : "manual", result = outcome.Stage, name = outcome.Name, at = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), bytes = outcome.Bytes, seconds = outcome.Seconds };
            var entryJson = JsonSerializer.SerializeToElement(entry);
            if (kind == BackupKind.Auto) lastAuto = entryJson; else lastManual = entryJson;
            // 保持の最後の結果（固定語と件数）。この実行で保持をしなかった（失敗）ときは前回の記録を残す。
            if (retention is not null) lastRetention = JsonSerializer.SerializeToElement(new { kind = entry.kind, result = retention.Result, deleted = retention.Deleted, failed = retention.Failed, skipped = retention.Skipped, at = entry.at });
            // イベント単位のスナップショットの最後の結果（固定語と時刻だけ）。この実行で作らなかった（全体が失敗）ときは前回の記録を残す。
            if (eventResult is not null) lastEvent = JsonSerializer.SerializeToElement(new { result = eventResult, name = outcome.Name is null ? null : "event-" + outcome.Name, at = entry.at });
            failures = outcome.Succeeded ? 0 : failures + 1;
            var remnants = BackupRetention.CountRemnants(root);
            var temp = path + ".tmp";
            File.Delete(temp);
            using (var output = SnapshotParts.CreateNew(temp)) {
                JsonSerializer.Serialize(output, new { schema = 1, lastAuto, lastManual, consecutiveFailures = failures, remnants, retention = lastRetention, lastRestore, eventSnapshots = lastEvent });
                output.Flush(true);
            }
            File.Move(temp, path, true);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }
}
