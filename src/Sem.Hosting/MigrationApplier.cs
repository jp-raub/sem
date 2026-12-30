using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Hosting;

/// <summary>適用を始めた経路（状態ファイル・監査に記録する固定語 auto／web／cli）。</summary>
public enum MigrationTrigger { Auto, Web, Cli }

/// <summary>分類台帳の1件（<c>migration-classes.json</c>。設計 2.4）。実行時は台帳だけを信じ、<c>Up()</c> は解析しない。</summary>
public sealed record MigrationClassEntry(string Id, string Class, IReadOnlyList<string> RebuildTables, bool AuthSafe);

/// <summary>分類台帳。製品は埋め込みリソース（<c>Sem.Hosting.migration-classes.json</c>）だけを読む。検査は合成の台帳を差し替えられる。</summary>
public sealed record MigrationLedger(IReadOnlyList<MigrationClassEntry> Migrations)
{
    public const string ResourceName = "Sem.Hosting.migration-classes.json";
    static readonly Regex Identifier = new(@"^[A-Za-z_][A-Za-z0-9_]{0,127}\z", RegexOptions.CultureInvariant);

    public static MigrationLedger LoadEmbedded()
    {
        using var stream = typeof(MigrationLedger).Assembly.GetManifestResourceStream(ResourceName) ?? throw new InvalidOperationException();
        using var memory = new MemoryStream(); stream.CopyTo(memory);
        return Parse(memory.ToArray());
    }

    /// <summary>形式（schema=1・id・class が auto／manual・rebuildTables は識別子・authSafe は真偽）を満たさなければ <see cref="InvalidOperationException"/>。</summary>
    public static MigrationLedger Parse(byte[] json)
    {
        try {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("schema", out var schema) || schema.GetInt32() != 1) throw new InvalidOperationException();
            var list = new List<MigrationClassEntry>();
            foreach (var e in root.GetProperty("migrations").EnumerateArray()) {
                var id = e.GetProperty("id").GetString() ?? throw new InvalidOperationException();
                var cls = e.GetProperty("class").GetString();
                if (cls is not ("auto" or "manual")) throw new InvalidOperationException();
                var tables = e.GetProperty("rebuildTables").EnumerateArray().Select(t => t.GetString() ?? "").ToArray();
                if (tables.Any(t => !Identifier.IsMatch(t))) throw new InvalidOperationException();
                list.Add(new(id, cls, tables, e.GetProperty("authSafe").GetBoolean()));
            }
            return new(list);
        } catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException) {
            throw new InvalidOperationException("SEM_MIGRATION_LEDGER_INVALID");
        }
    }
}

/// <summary>
/// 事前判定（読み取り専用）の結果。<see cref="Decision"/>は固定語 up-to-date／auto／held／refused／busy、<see cref="Reason"/>は保留・拒否の固定語（設計 2.2・2.3）。
/// 値は固定語・migration ID・件数だけで、パス・例外本文を持たない。
/// </summary>
public sealed record MigrationAssessment(string Decision, string? Reason, IReadOnlyList<string> Pending, bool AuthSafe, int Staging);

/// <summary>
/// 適用1回の結果。<see cref="State"/>は固定語 up-to-date／applied／partial／held／refused／failed／busy。<see cref="Stage"/>は失敗した段階の固定語（設計 3.1）。
/// 値は固定語・件数・バックアップ名・実行IDだけで、パス・例外本文を持たない。
/// </summary>
public sealed record MigrationResult(string State, string? Reason = null, string? Stage = null, int Pending = 0, int Applied = 0,
    string? Backup = null, bool RollbackComplete = true, string? RunId = null);

/// <summary>既定値は QMIG4（再作成する表10万行以下・DB 1GiB以下）。<see cref="RefuseRoot"/>は検査だけが外す。</summary>
/// <summary>
/// 状態ファイル <c>migration-status.json</c> の公開できる要約（Web の保留画面・実行API＝PR⑤が読む）。値は固定語・ID・件数・バックアップ名・UTC時刻だけで、
/// パス・作業領域の名前・例外本文を持たない。<see cref="OperationId"/>は Web の受付の冪等キー（DBの外に残す。設計 4.3）。
/// </summary>
public sealed record MigrationStatusSummary(string? State, string? Stage, string? Reason, string? Backup, string? RunId, string? Trigger,
    string? StartedAt, string? FinishedAt, int Attempts, string? Rollback, string? OperationId);

public sealed record MigrationApplierOptions(TimeProvider? Clock = null, TextWriter? Error = null, bool RefuseRoot = true,
    long FreeSpaceMarginBytes = 64L * 1024 * 1024, long MaxRebuildRows = MigrationApplier.DefaultMaxRebuildRows, long MaxDatabaseBytes = MigrationApplier.DefaultMaxDatabaseBytes);

/// <summary>検査用：失敗注入の口から投げると、プロセスが落ちた場合と同じく巻き戻し・状態記録をせずに抜ける（クラッシュ注入）。</summary>
internal sealed class SimulatedCrashException : Exception;

/// <summary>
/// migrationの適用コア（docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 3章・PR②）。自動・Web・CLIで共通に使う。
/// 段階：判定（precheck）→適用前バックアップ <c>pre-migrate-*</c>（backup）→作業コピー（prepare）→作業コピー上で適用（apply）→検証（verify）→
/// 入れ替え（swap）→製品と同じ起動時検証（post-verify）→後片付け（done）。原DBは入れ替えまで読み取り専用でしか開かず、確定前の失敗は退避から巻き戻す。
/// 自動では、未適用分が全て台帳で <c>auto</c> のときだけ適用する（既存分は QMIG2 で全件 manual なので、現在は常に保留）。自動ダウングレードはしない。
/// 状態はDBの外の <c>migration-status.json</c>（DBと同じディレクトリ）へ、段階の開始ごとに先に書く。中断の痕跡があれば次回は自動再開せず、退避の戻しだけを行う。
/// CLI は <c>--host-operator apply-migrations</c>（PR④。<c>HostOperator.ApplyMigrations.cs</c>）。起動経路（Program.cs）・Webへの接続は後続PR（③⑤）。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class MigrationApplier(ProductSettings product, BackupSettings? backup, MigrationApplierOptions? options = null)
{
    public const string StatusFileName = "migration-status.json";
    public const string WorkPrefix = ".sem-migrate-";
    public const long DefaultMaxRebuildRows = 100_000;
    public const long DefaultMaxDatabaseBytes = 1L << 30;
    /// <summary>自動適用の監査行の ActorId（個人ではない固定の識別子）。CLI は <see cref="HostEmergencyRecovery.ActorId"/>、Web は実行した管理者。</summary>
    public const string AutoActorId = "host-migration";
    /// <summary>監査行（Audits.Action）の名前。操作履歴の表示名の対応表（OperationHistoryCatalog）に載せる。</summary>
    public const string AuditAction = "MigrationApplied";
    const UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    static readonly Regex RunIdShape = new(@"^[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    static readonly Regex WorkName = new(@"^\.sem-migrate-[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    static readonly string[] Sidecars = ["-wal", "-shm", "-journal"];
    static readonly HashSet<string> Stages = new(StringComparer.Ordinal) { "backup", "prepare", "apply", "verify", "swap", "post-verify", "done" };

    // 人の判断（Web・CLI）で越えてよい保留の理由。これ以外（バックアップ未設定・保存先不可・容量）はどの経路でも適用しない。
    static readonly HashSet<string> Overridable = new(StringComparer.Ordinal) { "manual", "too-large", "ledger-mismatch", "previous-failed", "interrupted", "staging-present", "status-unreadable" };

    /// <summary>失敗注入（検査用）。適用前バックアップの整理が1件を削除する直前に、その名前で呼ぶ。</summary>
    internal Action<string>? RetentionDeleteHook { get; set; }

    /// <summary>人の判断（Web・CLI）で越えてよい保留の理由か（運用者コマンドの <c>--check</c> が <c>--confirm</c> で適用できるかを示すのに使う）。</summary>
    public static bool HumanCanOverride(string reason) => Overridable.Contains(reason);

    readonly TimeProvider clock = options?.Clock ?? TimeProvider.System;
    readonly TextWriter error = options?.Error ?? Console.Error;
    readonly bool refuseRoot = options?.RefuseRoot ?? true;
    readonly long margin = options?.FreeSpaceMarginBytes ?? 64L * 1024 * 1024;
    readonly long maxRows = options?.MaxRebuildRows ?? DefaultMaxRebuildRows;
    readonly long maxBytes = options?.MaxDatabaseBytes ?? DefaultMaxDatabaseBytes;

    /// <summary>検査用：分類台帳の差し替え（製品は埋め込みの台帳だけ）。</summary>
    internal MigrationLedger? LedgerOverride { get; set; }
    /// <summary>検査用の失敗注入。各段階の<b>完了直後</b>に段階名（backup／prepare／apply／verify／swap-moved／swap／post-verify）で呼ぶ。
    /// 例外はその段階の失敗として巻き戻す。<see cref="SimulatedCrashException"/>だけは巻き戻さずに抜ける。post-verify は lease を手放した後。</summary>
    internal Func<string, Task>? StageHook { get; set; }

    string Data => Path.GetDirectoryName(product.Database)!;
    string Db => product.Database;

    // ---- 事前判定（読み取り専用） ---------------------------------------------------------------------------------

    /// <summary>
    /// 読み取り専用の事前判定（設計 2.2・2.3）。DB・鍵・保存先・状態ファイルへ何も書かず、lockも作らない（他が保持していれば busy）。
    /// 中断の痕跡は <c>interrupted</c> として報告するだけで、戻しは <see cref="RunAsync"/> が lease を取って行う。
    /// </summary>
    public async Task<MigrationAssessment> AssessAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux()) return new("refused", "unsupported-platform", [], false, 0);
        var basic = CheckLayout();
        if (basic == "symlink") return new("refused", basic, [], false, 0);
        if (LeaseHeldElsewhere()) return new("busy", null, [], false, 0);
        var status = ReadStatus(out var unreadable);
        // 前回が applying のまま（中断）。原DBが退避されたままのこともあるので、DBを読まずに報告する。
        if (status?.State == "applying") return new("held", "interrupted", status.Pending, false, CountStaging());
        if (basic is not null) return new("refused", basic, [], false, 0);
        return await AssessCoreAsync(status, unreadable, ct);
    }

    string? CheckLayout()
    {
        try {
            foreach (var p in new[] { Data, Db, product.Authentication.KeysDirectory }.Concat(Sidecars.Select(s => Db + s))) StorageLease.RejectLinks(p);
        } catch (InvalidOperationException) { return "symlink"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "database-missing"; }
        return File.Exists(Db) ? null : "database-missing";
    }

    // 既存のlockファイルを開けるかだけを見る（作らない）。
    bool LeaseHeldElsewhere()
    {
        var path = Path.Combine(Data, "sem.runtime.lock");
        try { using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
        catch (FileNotFoundException) { return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    async Task<MigrationAssessment> AssessCoreAsync(StatusRecord? previous, bool statusUnreadable, CancellationToken ct)
    {
        // 前回の巻き戻しが完了しなかった：DB・作業領域の状態を人が確かめるまで、どの経路でも進めない（確認後に状態ファイルを人が退避する）。
        if (previous?.Rollback == "rollback-failed") return new("refused", "rollback-failed", previous.Pending, false, CountStaging());
        var previousState = previous?.State;
        var known = KnownMigrations();
        string[] applied; bool hasHistory; long legacyEvents;
        try {
            using var c = new SqliteConnection(ProductStorage.ConnectionString(Db, SqliteOpenMode.ReadOnly)); c.Open();
            hasHistory = Scalar(c, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='__EFMigrationsHistory';") == 1;
            applied = hasHistory ? Strings(c, "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\";") : [];
            legacyEvents = Scalar(c, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='Events';") == 1 ? Scalar(c, "SELECT COUNT(*) FROM \"Events\";") : 0;
        } catch (SqliteException) { return new("refused", "integrity-failed", [], false, 0); }

        // 履歴：既知一覧の先頭一致だけを受け入れる。多い（新しいイメージで適用済み）は downgrade、食い違いは unknown-history。
        if (!hasHistory || applied.Length == 0) return new("refused", "no-history", [], false, 0);
        if (applied.Length > known.Length)
            return new("refused", known.SequenceEqual(applied.Take(known.Length), StringComparer.Ordinal) ? "downgrade" : "unknown-history", [], false, 0);
        if (!known.Take(applied.Length).SequenceEqual(applied, StringComparer.Ordinal)) return new("refused", "unknown-history", [], false, 0);
        var pending = known.Skip(applied.Length).ToArray();
        var staging = CountStaging();
        if (pending.Length == 0) return new("up-to-date", null, [], true, staging);

        // 整合性・旧テストイベント・schema（製品の初期化器と同じ検査を、原DBのschemaだけを写したメモリ上の複製で行う）。
        try { BackupRunner.CheckIntegrity(Db); } catch (Exception e) when (e is InvalidOperationException or SqliteException) { return new("refused", "integrity-failed", pending, false, staging); }
        if (legacyEvents != 0) return new("refused", "legacy-events", pending, false, staging);
        if (!await SchemaMatchesAsync(ct)) return new("refused", "schema-mismatch", pending, false, staging);

        MigrationLedger? ledger = null;
        try { ledger = LedgerOverride ?? MigrationLedger.LoadEmbedded(); } catch (InvalidOperationException) { }
        var byId = ledger is not null && ledger.Migrations.Select(m => m.Id).SequenceEqual(known, StringComparer.Ordinal)
            ? ledger.Migrations.ToDictionary(m => m.Id, StringComparer.Ordinal) : null;
        var authSafe = byId is not null && pending.All(p => byId[p].AuthSafe);

        // 物理的な前提（どの経路でも越えない）：バックアップ先（QMIG10）・保存先の実体・容量。
        if (backup is null) return new("held", "backup-not-configured", pending, authSafe, staging);
        string root;
        try { root = Runner().CheckRoot(); } catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { return new("held", "backup-unavailable", pending, authSafe, staging); }
        try {
            var size = new FileInfo(Db).Length + Sidecars.Where(s => File.Exists(Db + s)).Sum(s => new FileInfo(Db + s).Length);
            if (new DriveInfo(Data).AvailableFreeSpace < size * 2 + margin || new DriveInfo(root).AvailableFreeSpace < size * 2 + margin)
                return new("held", "space", pending, authSafe, staging);

            // 方針（Web・CLIの人の判断では越えてよい）：前回の失敗・中断（A4）・作業領域の残り・台帳（A1）・規模（A6・QMIG4）。
            if (previousState == "interrupted") return new("held", "interrupted", pending, authSafe, staging);
            if (previousState == "failed") return new("held", "previous-failed", pending, authSafe, staging);
            if (statusUnreadable) return new("held", "status-unreadable", pending, authSafe, staging);
            if (staging > 0) return new("held", "staging-present", pending, authSafe, staging);
            if (byId is null) return new("held", "ledger-mismatch", pending, authSafe, staging);
            if (pending.Any(p => byId[p].Class != "auto")) return new("held", "manual", pending, authSafe, staging);
            if (size > maxBytes) return new("held", "too-large", pending, authSafe, staging);
            using var c = new SqliteConnection(ProductStorage.ConnectionString(Db, SqliteOpenMode.ReadOnly)); c.Open();
            foreach (var table in pending.SelectMany(p => byId[p].RebuildTables).Distinct(StringComparer.Ordinal)) {
                // 名前は台帳の読込で識別子に限定済み。未作成の表（同じ未適用分で作る表）は0行。
                if (Scalar(c, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$n;", table) == 0) continue;
                if (Scalar(c, "SELECT COUNT(*) FROM \"" + table + "\";") > maxRows) return new("held", "too-large", pending, authSafe, staging);
            }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException) { return new("held", "backup-unavailable", pending, authSafe, staging); }
        return new("auto", null, pending, authSafe, staging);
    }

    // 原DBのschema（DDL）と履歴の行だけをメモリ上のDBへ写し、製品の初期化器（先頭一致・schema一致・整合性・未適用分の適用）を通す。原DBは読み取り専用。
    async Task<bool> SchemaMatchesAsync(CancellationToken ct)
    {
        try {
            using var source = new SqliteConnection(ProductStorage.ConnectionString(Db, SqliteOpenMode.ReadOnly)); source.Open();
            using var clone = new SqliteConnection("Data Source=:memory:"); clone.Open();
            var ddl = new List<string>();
            using (var cmd = source.CreateCommand()) {
                cmd.CommandText = "SELECT sql FROM sqlite_master WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'index' THEN 1 WHEN 'view' THEN 2 ELSE 3 END, name;";
                using var r = cmd.ExecuteReader(); while (r.Read()) ddl.Add(r.GetString(0));
            }
            foreach (var sql in ddl) { using var cmd = clone.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
            using (var read = source.CreateCommand()) {
                read.CommandText = "SELECT \"MigrationId\", \"ProductVersion\" FROM \"__EFMigrationsHistory\";";
                using var r = read.ExecuteReader();
                while (r.Read()) {
                    using var insert = clone.CreateCommand();
                    insert.CommandText = "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ($id, $v);";
                    insert.Parameters.AddWithValue("$id", r.GetString(0)); insert.Parameters.AddWithValue("$v", r.GetString(1));
                    insert.ExecuteNonQuery();
                }
            }
            // 製品と同じ登録（Identity の schema 版を含む）でモデルを組む。
            var services = new ServiceCollection(); services.AddLogging();
            services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(clone));
            services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            await SqliteStorageInitializer.InitializeAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), ct);
            return true;
        } catch (Exception e) when (e is InvalidOperationException or SqliteException or DbUpdateException) { return false; }
    }

    int CountStaging()
    {
        try { return Directory.EnumerateFileSystemEntries(Data, WorkPrefix + "*").Count(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>このイメージが持つ migration の ID（順序つき）。台帳との一致の確認（<see cref="MigrationWeb"/>）に使う。</summary>
    internal static string[] KnownMigrationIds() => KnownMigrations();

    static string[] KnownMigrations()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite("Data Source=:memory:").Options);
        return db.Database.GetMigrations().ToArray();
    }

    static long Scalar(SqliteConnection c, string sql, string? name = null)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        if (name is not null) cmd.Parameters.AddWithValue("$n", name);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    static string[] Strings(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        var list = new List<string>(); using var r = cmd.ExecuteReader(); while (r.Read()) list.Add(r.GetString(0));
        return list.ToArray();
    }

    BackupRunner Runner() => new(product, backup!, new BackupRunnerOptions(clock, TextWriter.Null, refuseRoot, margin));

    // ---- 適用 ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// 判定から適用までを行う（設計 3.1）。<paramref name="trigger"/>が <see cref="MigrationTrigger.Auto"/> なら判定が auto のときだけ適用し、
    /// Web・CLI（人の判断）は方針上の保留（manual など）も越えて適用する。拒否（refused）と物理的な前提の保留はどの経路でも適用しない。
    /// <c>sem.runtime.lock</c> が取れなければ（稼働中・他の実行中）何も変えず busy。<paramref name="actorId"/>は Web の管理者ID（監査行の ActorId）。
    /// </summary>
    public async Task<MigrationResult> RunAsync(MigrationTrigger trigger, string? actorId = null, CancellationToken ct = default)
        => await RunAsync(trigger, actorId, null, null, ct);

    /// <summary>
    /// <see cref="RunAsync(MigrationTrigger, string?, CancellationToken)"/> と同じ。Web の受付（PR⑤）は、受付時に返した <paramref name="runId"/>（32桁の16進）と
    /// 冪等キー <paramref name="operationId"/> を状態ファイルへ残す（再送・別端末・再読込で同じ実行を示すため）。
    /// </summary>
    public async Task<MigrationResult> RunAsync(MigrationTrigger trigger, string? actorId, string? operationId, string? runId, CancellationToken ct = default)
    {
        if (runId is not null && !RunIdShape.IsMatch(runId)) throw new ArgumentException("runId");
        if (operationId is not null && !RunIdShape.IsMatch(operationId)) throw new ArgumentException("operationId");
        if (!OperatingSystem.IsLinux()) return Refuse("unsupported-platform", 0);
        var actor = trigger switch { MigrationTrigger.Auto => AutoActorId, MigrationTrigger.Cli => HostEmergencyRecovery.ActorId, _ => actorId };
        if (actor is null || actor.Length is < 1 or > 128) throw new ArgumentException("actor");
        var layout = CheckLayout();
        if (layout is not null && !(layout == "database-missing" && ReadStatus(out _)?.State == "applying")) return Refuse(layout, 0);

        StorageLease lease;
        try { lease = StorageLease.Acquire(Data); } catch (InvalidOperationException) { return new("busy"); }
        StorageLease? held = lease;
        FileStream? backupLock = null;
        var status = ReadStatus(out var unreadable) ?? new StatusRecord();
        try {
            // 中断の痕跡（前回が applying のまま）：自動再開はせず、退避の戻しだけを行う（設計 3.2）。
            if (status.State == "applying") {
                var recovered = RecoverInterrupted(status);
                status.State = recovered ? "interrupted" : "refused";
                status.Reason = recovered ? "interrupted" : "rollback-failed";
                status.Rollback = recovered ? "rolled-back" : "rollback-failed";
                status.FinishedAt = Now();
                WriteStatus(status);
                if (!recovered) return Refuse("rollback-failed", status.Pending.Length);
                Line("SEM_MIGRATION_INTERRUPTED stage=" + (Stages.Contains(status.Stage ?? "") ? status.Stage : "unknown") + " rollback=complete");
            }
            if (CheckLayout() is { } missing) return Refuse(missing, 0);

            var a = await AssessCoreAsync(status, unreadable, ct);
            if (a.Decision == "up-to-date") {
                if (status.State is "held" or "refused" or "failed" or "interrupted") { status.State = "up-to-date"; status.Reason = null; status.Pending = []; WriteStatus(status); }
                return new("up-to-date");
            }
            if (a.Decision == "refused") {
                status.State = "refused"; status.Reason = a.Reason; status.Pending = a.Pending.ToArray(); status.FinishedAt = Now();
                if (!unreadable) WriteStatus(status); // 読めない状態ファイルは上書きしない（中断の痕跡を消さない）
                return Refuse(a.Reason!, a.Pending.Count);
            }
            if (a.Decision == "held" && (trigger == MigrationTrigger.Auto || !Overridable.Contains(a.Reason!))) {
                // 中断・失敗の記録は人が確認するまで消さない（state は held へ変えず、理由だけを残す）。
                if (status.State is not ("interrupted" or "failed")) { status.State = "held"; status.Reason = a.Reason; }
                status.Pending = a.Pending.ToArray();
                if (!unreadable) WriteStatus(status);
                Line("SEM_MIGRATION_HELD reason=" + a.Reason + " pending=" + a.Pending.Count.ToString(CultureInfo.InvariantCulture));
                return new("held", a.Reason, null, a.Pending.Count);
            }

            backupLock = BackupRunner.TryLock(Runner().CheckRoot());
            if (backupLock is null) return new("busy", Pending: a.Pending.Count);
            status.OperationId = operationId;
            return await ApplyAsync(trigger, actor, a.Pending.ToArray(), status, () => held, h => held = h, runId, ct);
        } catch (SimulatedCrashException) {
            throw;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException) {
            // 判定段階の想定外（保存先の消失など）。何も適用していない。
            Line("SEM_MIGRATION_FAILED stage=precheck rollback=complete");
            return new("failed", null, "precheck");
        } finally {
            backupLock?.Dispose(); held?.Dispose(); SqliteConnection.ClearAllPools();
        }
    }

    async Task<MigrationResult> ApplyAsync(MigrationTrigger trigger, string actor, string[] pending, StatusRecord status,
        Func<StorageLease?> getLease, Action<StorageLease?> setLease, string? presetRunId, CancellationToken ct)
    {
        var runId = presetRunId ?? Guid.NewGuid().ToString("N");
        var work = Path.Combine(Data, WorkPrefix + runId);
        var stage = "backup"; string? preName = null;
        var moves = new List<(string From, string To)>();
        var placed = false; var committed = false;
        status.State = "applying"; status.Reason = null; status.RunId = runId; status.Trigger = Label(trigger); status.Pending = pending;
        status.StartedAt = Now(); status.FinishedAt = null; status.Backup = null; status.Work = null; status.Rollback = null; status.Attempts++;
        try {
            // backup：適用前バックアップ（DB＋鍵・verified.json）。作れなければ適用しない（何も変えていない）。
            Enter(status, stage);
            var pre = await Runner().CreatePreMigrateAsync(Path.GetFullPath(backup!.Directory), ct);
            preName = status.Backup = pre.Name;
            if (!pre.Succeeded) throw new InvalidOperationException();
            await Hook("backup");

            // prepare：適用前バックアップのDBを、DBと同じファイルシステムの作業領域へ写す（記録どおりのSHA-256であること）。
            stage = "prepare"; status.Work = Path.GetFileName(work); Enter(status, stage);
            Directory.CreateDirectory(work, Dir700); Directory.CreateDirectory(Path.Combine(work, "old"), Dir700);
            var source = Path.Combine(Path.GetFullPath(backup.Directory), preName!, "database.sqlite");
            var staged = Path.Combine(work, "database.sqlite");
            await using (var input = File.OpenRead(source))
            await using (var output = SnapshotParts.CreateNew(staged)) { await input.CopyToAsync(output, ct); output.Flush(true); }
            if (SnapshotParts.HashFile(staged) != SnapshotParts.HashFile(source)) throw new InvalidOperationException();
            await Hook("prepare");

            // apply：作業コピー上で製品の初期化器（履歴の先頭一致・schema・整合性の検査込みで MigrateAsync）。原DBは不変。
            stage = "apply"; Enter(status, stage);
            await MigrateCopyAsync(staged, ct);
            await Hook("apply");

            // verify：監査行を作業コピーへ書き、整合性・既知一覧との完全一致・鍵リングを検証する。
            stage = "verify"; Enter(status, stage);
            WriteAudit(staged, actor, pending, preName!, trigger);
            SqliteConnection.ClearAllPools();
            using (var f = new FileStream(staged, FileMode.Open, FileAccess.ReadWrite)) f.Flush(true);
            if (Sidecars.Any(s => File.Exists(staged + s))) throw new InvalidOperationException();
            BackupRunner.CheckIntegrity(staged);
            await SnapshotParts.VerifyCopyAsync(staged, product.Authentication.KeysDirectory, SqliteOpenMode.ReadOnly, null, ct);
            SqliteConnection.ClearAllPools();
            await Hook("verify");

            // swap：原DB（-wal・-shm・-journal も）を作業領域へ退避し、作業コピーを上書きなしで置く。DB本体を最初に退避する（中断時の判定に使う）。
            stage = "swap"; Enter(status, stage);
            foreach (var suffix in new[] { "" }.Concat(Sidecars)) {
                var from = Db + suffix;
                if (!File.Exists(from)) continue;
                var to = Path.Combine(work, "old", Path.GetFileName(from));
                File.Move(from, to, overwrite: false); moves.Add((from, to));
            }
            await Hook("swap-moved");
            File.Move(staged, Db, overwrite: false); placed = true;
            await Hook("swap");

            // post-verify：leaseを手放し、製品と同じ起動時検証（起動時保全の作成を含む）を通す。
            stage = "post-verify"; Enter(status, stage);
            getLease()?.Dispose(); setLease(null);
            await Hook("post-verify");
            using (await ProductStorage.OpenAsync(product, ct)) {
                // 確定点：起動時検証の lease を持ったまま applied を記録する。記録できなければ確定しない（次回 applying のままなら戻す側に倒れるため、
                // 記録より前に通常起動へ進まない）。
                status.State = "applied"; status.Stage = "done"; status.FinishedAt = Now(); status.Attempts = 0;
                WriteStatus(status);
                committed = true;
            }

            // done：確定後。作業領域（退避した原DBを含む）の削除に失敗しても成功は取り消さない（partial）。
            var cleanup = true;
            try {
                setLease(StorageLease.Acquire(Data));
                Directory.Delete(work, true); status.Work = null; WriteStatus(status);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { cleanup = false; }
            if (getLease() is not null) RemoveLeftovers(work); // lease と backup.lock を持っている間だけ
            Line("SEM_MIGRATION_APPLIED count=" + pending.Length.ToString(CultureInfo.InvariantCulture) + " backup=" + preName + (cleanup ? "" : " cleanup=incomplete"));
            PrunePreMigrate(preName!); // applied を記録した後だけ（失敗・巻き戻しでは何も消さない）。backup.lock は呼び出し元が持ったまま。
            return new(cleanup ? "applied" : "partial", null, cleanup ? null : "done", pending.Length, pending.Length, preName, true, runId);
        } catch (SimulatedCrashException) {
            throw; // プロセスが落ちた場合と同じ：巻き戻しも状態の更新もしない（次回 interrupted）
        } catch (Exception) when (!committed) {
            SqliteConnection.ClearAllPools();
            var complete = false;
            try {
                if (getLease() is null) setLease(StorageLease.Acquire(Data));
                complete = Rollback(work, moves, placed);
            } catch (Exception) { complete = false; }
            status.State = "failed"; status.Reason = complete ? null : "rollback-failed"; status.Stage = stage;
            status.Rollback = complete ? "rolled-back" : "rollback-failed"; status.FinishedAt = Now();
            WriteStatus(status);
            Line("SEM_MIGRATION_FAILED stage=" + stage + " rollback=" + (complete ? "complete" : "incomplete"));
            return new("failed", complete ? null : "rollback-failed", stage, pending.Length, 0, preName, complete, runId);
        }
    }

    // 適用前バックアップの整理（新しい3件を残す）。どの失敗も適用の成功は取り消さず、整理できなかったことを固定語1行で出す。
    void PrunePreMigrate(string newName)
    {
        string result;
        try { result = BackupRetention.ApplyPreMigrate(Path.GetFullPath(backup!.Directory), newName, BackupRunner.PreMigrateKeep, RetentionDeleteHook).Result; }
        catch (Exception) { result = "scan-failed"; }
        if (result != "ok")
            Line("SEM_BACKUP_RETENTION_FAILED kind=pre-migrate stage=" + (result == "scan-failed" ? "scan" : result == "delete-failed" ? "delete" : "clock-rewind"));
    }

    // 適用の成功後に、以前の失敗した実行の作業領域を片付ける（残すと次の更新が staging-present で止まり続ける）。
    // どの失敗も適用の成功は取り消さない。残した（消せなかった場合を含む）件数は固定語で出す。
    void RemoveLeftovers(string ownWork)
    {
        var kept = 0;
        try {
            foreach (var path in Directory.GetFileSystemEntries(Data, WorkPrefix + "*")) { // staging の件数と同じ数え方
                if (path == ownWork) continue; // 今回分の削除失敗は partial として報告済み
                try {
                    var work = new DirectoryInfo(path);
                    if (WorkName.IsMatch(work.Name) && work.Exists && work.LinkTarget is null && Disposable(work)) work.Delete(true);
                    else kept++;
                } catch (Exception) { kept++; }
            }
        } catch (Exception) { return; }
        if (kept > 0) Line("SEM_MIGRATION_LEFTOVER kept=" + kept.ToString(CultureInfo.InvariantCulture));
    }

    // 消してよい中身は、通常ファイル（作業コピー・巻き戻しで退けた適用後のコピー）と空の old/ だけ。
    // リンク、中断の戻しで退けたDB、old/ に残る退避した原DB、想定外のディレクトリがあれば人が確認する。
    static bool Disposable(DirectoryInfo work) => work.EnumerateFileSystemInfos().All(e =>
        e.LinkTarget is null && !e.Name.StartsWith("interrupted-database.sqlite", StringComparison.Ordinal)
        && (e is FileInfo || (e is DirectoryInfo { Name: "old" } old && !old.EnumerateFileSystemInfos().Any())));

    // 巻き戻し：置いた新しいDB（と付随ファイル）を作業領域へ移し、退避を逆順に戻す。何も消さない（作業領域は人が確認する）。
    bool Rollback(string work, List<(string From, string To)> moves, bool placed)
    {
        var complete = true;
        if (placed) {
            foreach (var suffix in new[] { "" }.Concat(Sidecars)) {
                if (!File.Exists(Db + suffix)) continue;
                try { File.Move(Db + suffix, Path.Combine(work, "failed-database.sqlite" + suffix), overwrite: false); } catch (Exception) { complete = false; }
            }
        }
        for (var i = moves.Count - 1; i >= 0; i--) {
            try { File.Move(moves[i].To, moves[i].From, overwrite: false); } catch (Exception) { complete = false; }
        }
        return complete && File.Exists(Db);
    }

    // 中断の戻し（設計 3.2）。退避（old/）にDB本体があれば原DBが移されているので、置かれた新しいDB（あれば）を作業領域へ移してから退避を戻す。
    bool RecoverInterrupted(StatusRecord status)
    {
        try {
            if (status.Work is null) return File.Exists(Db);
            if (!WorkName.IsMatch(status.Work)) return false;
            var work = Path.Combine(Data, status.Work);
            StorageLease.RejectLinks(work);
            var old = Path.Combine(work, "old");
            var dbName = Path.GetFileName(Db);
            if (!File.Exists(Path.Combine(old, dbName))) return File.Exists(Db); // 原DBは動いていない
            if (File.Exists(Db)) {
                // 新しいDBは配置済み（退避が全て済んだ後に置くので、ここにある付随ファイルも新しい側のもの）。
                foreach (var suffix in new[] { "" }.Concat(Sidecars))
                    if (File.Exists(Db + suffix)) File.Move(Db + suffix, Path.Combine(work, "interrupted-database.sqlite" + suffix), overwrite: false);
            }
            foreach (var suffix in new[] { "" }.Concat(Sidecars)) {
                var from = Path.Combine(old, dbName + suffix);
                if (File.Exists(from)) File.Move(from, Db + suffix, overwrite: false);
            }
            return File.Exists(Db);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    static async Task MigrateCopyAsync(string path, CancellationToken ct)
    {
        var services = new ServiceCollection(); services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(path)));
        services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        await SqliteStorageInitializer.InitializeAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), ct);
    }

    // 監査行 MigrationApplied（BackupRestorer の BackupRestored と同じ要領）。Detail は件数・バックアップ名・経路だけ。
    void WriteAudit(string path, string actor, string[] pending, string preName, MigrationTrigger trigger)
    {
        using var c = new SqliteConnection(ProductStorage.ConnectionString(path)); c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO Audits (Id, ActorId, Action, EntityId, At, Detail) VALUES ($id, $actor, $action, $entity, $at, $detail);";
        cmd.Parameters.AddWithValue("$action", AuditAction);
        cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
        cmd.Parameters.AddWithValue("$actor", actor);
        cmd.Parameters.AddWithValue("$entity", pending[^1]);
        cmd.Parameters.AddWithValue("$at", clock.GetUtcNow().ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$detail", "count=" + pending.Length.ToString(CultureInfo.InvariantCulture) + " backup=" + preName + " trigger=" + Label(trigger));
        cmd.ExecuteNonQuery();
    }

    async Task Hook(string stage) { if (StageHook is not null) await StageHook(stage); }

    void Enter(StatusRecord status, string stage) { status.Stage = stage; WriteStatus(status); }

    static string Label(MigrationTrigger t) => t switch { MigrationTrigger.Auto => "auto", MigrationTrigger.Web => "web", _ => "cli" };

    string Now() => clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    MigrationResult Refuse(string reason, int pending)
    {
        Line("SEM_MIGRATION_REFUSED reason=" + reason);
        return new("refused", reason, null, pending);
    }

    // 標準エラーへ固定語1行（設計 3.5）。パス・例外本文・SQL・鍵・利用者情報は出さない。
    void Line(string text) { try { error.WriteLine(text); } catch (IOException) { } }

    // ---- 状態ファイル（DBの外。DBと同じディレクトリ） ---------------------------------------------------------------

    internal sealed class StatusRecord
    {
        public string? State, Stage, Reason, Backup, RunId, Trigger, StartedAt, FinishedAt, Work, Rollback, OperationId;
        public string[] Pending = [];
        public int Attempts;
    }

    /// <summary>状態ファイルの公開できる要約（読むだけ。lockを取らない）。無い・読めなければ null（<paramref name="unreadable"/>で区別）。</summary>
    public MigrationStatusSummary? ReadStatusSummary(out bool unreadable)
    {
        var s = ReadStatus(out unreadable);
        if (s is null) return null;
        static string? Word(string? v) => v is not null && v.Length <= 64 && Regex.IsMatch(v, @"^[a-z][a-z0-9-]*\z") ? v : null;
        static string? Id(string? v) => v is not null && RunIdShape.IsMatch(v) ? v : null;
        static string? Time(string? v) => v is not null && Regex.IsMatch(v, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z\z") ? v : null;
        return new(Word(s.State), Word(s.Stage), Word(s.Reason), s.Backup is not null && BackupNames.PreMigrate.IsMatch(s.Backup) ? s.Backup : null,
            Id(s.RunId), Word(s.Trigger), Time(s.StartedAt), Time(s.FinishedAt), Math.Max(0, s.Attempts), Word(s.Rollback), Id(s.OperationId));
    }

    StatusRecord? ReadStatus(out bool unreadable)
    {
        unreadable = false;
        var path = Path.Combine(Data, StatusFileName);
        try {
            StorageLease.RejectLinks(path);
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > 1024 * 1024) { unreadable = true; return null; }
            if (JsonNode.Parse(File.ReadAllBytes(path)) is not JsonObject o) { unreadable = true; return null; }
            string? S(string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            return new StatusRecord {
                State = S("state"), Stage = S("stage"), Reason = S("reason"), Backup = S("backup"), RunId = S("runId"), Trigger = S("trigger"),
                StartedAt = S("startedAt"), FinishedAt = S("finishedAt"), Work = S("work"), Rollback = S("rollback"), OperationId = S("operationId"),
                Pending = o["pending"] is JsonArray a ? a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").ToArray() : [],
                Attempts = o["attempts"] is JsonValue n && n.TryGetValue<int>(out var i) ? i : 0,
            };
        } catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException) { unreadable = true; return null; }
    }

    // 一時ファイル経由で置き換える（lease保持中）。書けなければ例外（状態を記録できないまま破壊的な段階へ進まない）。
    void WriteStatus(StatusRecord s)
    {
        var path = Path.Combine(Data, StatusFileName);
        StorageLease.RejectLinks(path);
        var node = new JsonObject {
            ["schema"] = 1, ["state"] = s.State, ["stage"] = s.Stage, ["reason"] = s.Reason,
            ["pending"] = new JsonArray(s.Pending.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
            ["backup"] = s.Backup, ["runId"] = s.RunId, ["trigger"] = s.Trigger, ["startedAt"] = s.StartedAt, ["finishedAt"] = s.FinishedAt,
            ["attempts"] = s.Attempts, ["work"] = s.Work, ["rollback"] = s.Rollback, ["operationId"] = s.OperationId,
        };
        var temp = path + ".tmp";
        File.Delete(temp);
        using (var output = SnapshotParts.CreateNew(temp)) { output.Write(System.Text.Encoding.UTF8.GetBytes(node.ToJsonString())); output.Flush(true); }
        File.Move(temp, path, true);
    }
}
