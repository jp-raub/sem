using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Data;

// migration自動適用の設計 PR②「適用コア」（MigrationApplier）の検査。docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 3章・5.1②。
// 合成の一時ディレクトリ・合成DB（前版まで適用）・合成鍵だけを使い、実DB・鍵・volumeには触れない。起動時の判定（PR③）は MigrationStartupChecks.cs。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static partial class MigrationApplierChecks
{
    const string Sentinel = "SENTINEL-m1g7a2"; // パスへ混ぜ、出力・状態ファイルへ漏れないことを確かめる番兵
    static int checks;
    static void Check(bool ok, string label) { if (!ok) throw new Exception("migration: " + label); checks++; }
    static readonly UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    static string Root = "";
    static string[] Known = [];
    static string PriorTemplate = "", FullTemplate = "";

    sealed class FixedClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }

    sealed class Layout
    {
        public string Dir = "", Data = "", Keys = "", Startup = "", Bk = "", Db = "";
        public StringWriter Err = new();
        public ProductSettings Product => new(Db, Startup, new("https://localhost:19879", Keys));
        public MigrationApplier Applier(MigrationLedger? ledger = null, bool withBackup = true, long maxRows = MigrationApplier.DefaultMaxRebuildRows,
            long maxBytes = MigrationApplier.DefaultMaxDatabaseBytes, Func<string, Task>? hook = null) =>
            new(Product, withBackup ? new BackupSettings(Bk) : null,
                new MigrationApplierOptions(new FixedClock(new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero)), Err, RefuseRoot: false, FreeSpaceMarginBytes: 1024 * 1024, MaxRebuildRows: maxRows, MaxDatabaseBytes: maxBytes))
            { LedgerOverride = ledger, StageHook = hook };
    }

    public static async Task RunAsync()
    {
        Root = Path.Combine(Path.GetTempPath(), "sem-migration-check-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Root, Dir700);
        try {
            using (var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite("Data Source=:memory:").Options)) Known = db.Database.GetMigrations().ToArray();
            PriorTemplate = await TemplateAsync("prior", Known[^2]);
            FullTemplate = await TemplateAsync("full", null);
            Ledger();
            Names();
            await HeldByLedger();
            await AutoApplied();
            await CliApplied();
            await StageFailures();
            await Crashes();
            await RollbackFailed();
            await LeftoverWork();
            await Refusals();
            await Holds();
            await Busy();
            await CliCommand(); // PR④：--host-operator apply-migrations（ApplyMigrationsCliChecks.cs）
            await StartupIntegration(); // PR③：起動時の判定（MigrationStartupChecks.cs）
            await WebExecution(); // PR⑤：保留時のWeb（保留画面と実行API。MigrationWebChecks.cs）
            await WebCode(); // 保留時のWebを起動ログの一回限りコードで使う経路（MigrationWebCodeChecks.cs）
        } finally { SqliteConnection.ClearAllPools(); Directory.Delete(Root, true); }
        Console.WriteLine($"migration適用コア・CLI・起動統合・Web実行 {checks}検査: 成功（合成DB／鍵のみ）");
    }

    // ---- 合成の配置 ------------------------------------------------------------------------------------------------

    // 前版（最後のmigrationの1つ前）または最新まで適用した合成DB＋合成鍵の雛形を作る。利用者1人と監査1行を入れる。
    static async Task<string> TemplateAsync(string tag, string? target)
    {
        var dir = Path.Combine(Root, "template-" + tag); Directory.CreateDirectory(Path.Combine(dir, "keys"), Dir700);
        var dbPath = Path.Combine(dir, "sem.sqlite");
        var services = new ServiceCollection(); services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(dbPath, SqliteOpenMode.ReadWriteCreate)));
        services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
        await using (var provider = services.BuildServiceProvider()) {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.GetService<IMigrator>().MigrateAsync(target);
            db.Users.Add(new() { Id = "synthetic", UserName = "synthetic@example.invalid", Email = "synthetic@example.invalid", EmailConfirmed = true, SecurityStamp = "synthetic-stamp", DisplayName = "合成人物", Enabled = true });
            await db.SaveChangesAsync();
        }
        Exec(dbPath, "INSERT INTO Audits (Id, ActorId, Action, EntityId, At, Detail) VALUES ('a1', 'synthetic', 'SyntheticBefore', 'e1', 1, 'synthetic');");
        var keys = new ServiceCollection(); keys.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dir, "keys")));
        using (var sp = keys.BuildServiceProvider()) sp.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture").Protect("synthetic-only");
        SqliteConnection.ClearAllPools();
        return dir;
    }

    static Layout New(string tag, bool full = false)
    {
        var dir = Path.Combine(Root, tag + "-" + Sentinel); Directory.CreateDirectory(dir, Dir700);
        var l = new Layout { Dir = dir, Data = Path.Combine(dir, "data") };
        l.Keys = Path.Combine(l.Data, "keys"); l.Startup = Path.Combine(dir, "startup"); l.Bk = Path.Combine(dir, "bk"); l.Db = Path.Combine(l.Data, "sem.sqlite");
        foreach (var d in new[] { l.Data, l.Keys, l.Startup, l.Bk }) Directory.CreateDirectory(d, Dir700);
        var template = full ? FullTemplate : PriorTemplate;
        File.Copy(Path.Combine(template, "sem.sqlite"), l.Db);
        foreach (var k in Directory.GetFiles(Path.Combine(template, "keys"))) File.Copy(k, Path.Combine(l.Keys, Path.GetFileName(k)));
        return l;
    }

    static void Exec(string db, string sql, bool foreignKeys = true)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, ForeignKeys = foreignKeys, Pooling = false }.ToString());
        c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }
    static long Scalar(string db, string sql)
    {
        using var c = new SqliteConnection(ProductStorage.ConnectionString(db, SqliteOpenMode.ReadOnly)); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar());
    }
    static string[] Applied(string db)
    {
        using var c = new SqliteConnection(ProductStorage.ConnectionString(db, SqliteOpenMode.ReadOnly)); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId";
        var list = new List<string>(); using var r = cmd.ExecuteReader(); while (r.Read()) list.Add(r.GetString(0)); return list.ToArray();
    }
    static string Hash(string file) { using var s = File.OpenRead(file); return Convert.ToHexStringLower(SHA256.HashData(s)); }
    static string Tree(string dir) => string.Join("|", Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(p => Path.GetRelativePath(dir, p) + (File.Exists(p) ? ":" + Hash(p) : "")));
    // SQLite は WAL のDBを読み取り専用で開いても -wal／-shm（SQLite自身の共有ファイル）を作ることがあるので、それだけを除いて比べる。DB本体はバイト比較する。
    static string Quiet(string dir) => string.Join("|", Tree(dir).Split('|').Where(e => !e.Contains(".sqlite-wal") && !e.Contains(".sqlite-shm")));
    static string Original(Layout l) => Hash(l.Db) + "#" + Tree(l.Keys);
    static string[] PreMigrates(Layout l) => Directory.GetDirectories(l.Bk).Select(Path.GetFileName).Where(n => n!.StartsWith("pre-migrate-", StringComparison.Ordinal)).Select(n => n!).ToArray();
    static string Status(Layout l) => File.ReadAllText(Path.Combine(l.Data, MigrationApplier.StatusFileName));
    static string StatusField(Layout l, string name) { using var d = JsonDocument.Parse(Status(l)); return d.RootElement.GetProperty(name).ValueKind == JsonValueKind.Null ? "" : d.RootElement.GetProperty(name).ToString(); }
    static string[] Staging(Layout l) => Directory.GetFileSystemEntries(l.Data, MigrationApplier.WorkPrefix + "*").ToArray();

    // 標準エラー・状態ファイルに、パス・番兵・利用者情報・鍵・例外本文が出ないこと。
    static void NoLeak(Layout l, string label)
    {
        var texts = new List<string> { l.Err.ToString() };
        if (File.Exists(Path.Combine(l.Data, MigrationApplier.StatusFileName))) texts.Add(Status(l));
        Check(texts.All(t => !t.Contains(Sentinel) && !t.Contains(l.Dir) && !t.Contains(Root) && !t.Contains("example.invalid") && !t.Contains("synthetic-stamp") && !t.Contains("<key") && !t.Contains("Exception") && !t.Contains("SELECT")), label + "：出力・状態ファイルにパス・秘密・例外本文なし");
        Check(l.Err.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).All(x => x.StartsWith("SEM_MIGRATION_", StringComparison.Ordinal) || x.TrimEnd('\r') is "SEM_BACKUP_RETENTION_FAILED kind=pre-migrate stage=delete" or "SEM_BACKUP_RETENTION_FAILED kind=pre-migrate stage=scan" or "SEM_BACKUP_RETENTION_FAILED kind=pre-migrate stage=clock-rewind"), label + "：標準エラーは固定語の行だけ");
    }

    static MigrationLedger Embedded => MigrationLedger.LoadEmbedded();
    // 合成の台帳：最後の1件（前版DBの未適用分）だけを auto にする。製品の台帳（全件 manual）は変えない。
    static MigrationLedger LastAuto(Func<MigrationClassEntry, MigrationClassEntry>? edit = null) =>
        new(Embedded.Migrations.Select((m, i) => i == Embedded.Migrations.Count - 1 ? (edit ?? (x => x))(m with { Class = "auto" }) : m).ToList());

    // ---- 台帳・名前 -------------------------------------------------------------------------------------------------

    static void Ledger()
    {
        var ledger = Embedded;
        Check(ledger.Migrations.Select(m => m.Id).SequenceEqual(Known), "埋め込みの台帳は有効migrationと全件・同順で一致");
        Check(ledger.Migrations.All(m => m.Class == "manual"), "埋め込みの台帳は全件 manual（QMIG2）");
        foreach (var bad in new[] { "{", "{\"schema\":2,\"migrations\":[]}", "{\"schema\":1,\"migrations\":[{\"id\":\"x\",\"class\":\"maybe\",\"rebuildTables\":[],\"authSafe\":true}]}",
                     "{\"schema\":1,\"migrations\":[{\"id\":\"x\",\"class\":\"auto\",\"rebuildTables\":[\"T\\\";DROP\"],\"authSafe\":true}]}" }) {
            try { MigrationLedger.Parse(System.Text.Encoding.UTF8.GetBytes(bad)); Check(false, "不正な台帳を拒否"); }
            catch (InvalidOperationException e) { Check(e.Message == "SEM_MIGRATION_LEDGER_INVALID", "不正な台帳は固定語で拒否（区分・表名の検証）"); }
        }
    }

    static void Names()
    {
        var name = BackupNames.CreatePreMigrate(DateTimeOffset.UtcNow);
        Check(BackupNames.PreMigrate.IsMatch(name) && BackupNames.IsRestorableName(name) && !BackupNames.IsBackupName(name), "pre-migrate-* は復元できる名前（QMIG3）で、日次の保持・残骸の対象外");
        Check(!BackupNames.IsRestorableName("pre-migrate-x") && !BackupNames.IsRestorableName(name + "/") && !BackupNames.IsRestorableName("PRE-MIGRATE-" + name[12..]), "形式外の pre-migrate は拒否");
    }

    // ---- 判定：製品の台帳（全件 manual）では自動適用しない --------------------------------------------------------------

    static async Task HeldByLedger()
    {
        var l = New("held-manual"); var before = Original(l); var tree = Quiet(l.Dir);
        var a = await l.Applier().AssessAsync();
        Check(a.Decision == "held" && a.Reason == "manual" && a.Pending.SequenceEqual([Known[^1]]) && a.AuthSafe, "判定コアは manual を held と判定（未適用1件・認証表に触れない）");
        Check(Quiet(l.Dir) == tree, "事前判定は何も書かない（lock・状態ファイルも作らない。WALの共有ファイルを除く）");
        var r = await l.Applier().RunAsync(MigrationTrigger.Auto);
        Check(r.State == "held" && r.Reason == "manual" && r.Pending == 1, "自動は manual を適用しない");
        Check(Original(l) == before && PreMigrates(l).Length == 0 && Staging(l).Length == 0, "保留では原DB・鍵不変・バックアップも作業領域も作らない");
        Check(l.Err.ToString().Trim() == "SEM_MIGRATION_HELD reason=manual pending=1", "保留の固定語1行");
        Check(StatusField(l, "state") == "held" && StatusField(l, "reason") == "manual", "状態ファイルに held・理由");
        NoLeak(l, "保留");
    }

    // ---- 自動適用（合成の台帳で auto）：成功・既存行保持・冪等 ------------------------------------------------------------

    static async Task AutoApplied()
    {
        var l = New("auto"); var keys = Tree(l.Keys);
        Check(Applied(l.Db).SequenceEqual(Known[..^1]), "前版まで適用した合成DB");
        var ledger = LastAuto();
        var a = await l.Applier(ledger).AssessAsync();
        Check(a.Decision == "auto" && a.Reason is null && a.Pending.Count == 1, "未適用が全て auto なら判定は auto");
        var r = await l.Applier(ledger).RunAsync(MigrationTrigger.Auto);
        Check(r.State == "applied" && r.Applied == 1 && r.Stage is null && r.RollbackComplete && BackupNames.PreMigrate.IsMatch(r.Backup!), "自動適用が成功（適用前バックアップの名前は pre-migrate-*）");
        Check(Applied(l.Db).SequenceEqual(Known), "適用後は既知一覧と完全一致");
        Check(Scalar(l.Db, "SELECT COUNT(*) FROM AspNetUsers WHERE Id='synthetic' AND SecurityStamp='synthetic-stamp'") == 1 && Scalar(l.Db, "SELECT COUNT(*) FROM Audits WHERE Action='SyntheticBefore'") == 1, "既存行（利用者・SecurityStamp・監査）を保持");
        Check(Scalar(l.Db, "SELECT COUNT(*) FROM pragma_table_info('SessionEvents') WHERE name='SelfReleaseAllowed'") == 1, "未適用分の列が追加された");
        Check(Scalar(l.Db, "SELECT COUNT(*) FROM Audits WHERE Action='MigrationApplied' AND ActorId='host-migration' AND Detail LIKE 'count=1 backup=pre-migrate-%trigger=auto'") == 1, "監査 MigrationApplied（自動は固定ID）");
        Check(Tree(l.Keys) == keys, "鍵は不変");
        Check(Staging(l).Length == 0 && !Directory.GetFiles(l.Data).Any(f => f.EndsWith("-wal") || f.EndsWith("-journal")), "作業領域・付随ファイルが残らない");
        var pre = Path.Combine(l.Bk, r.Backup!);
        using (var marker = JsonDocument.Parse(File.ReadAllText(Path.Combine(pre, "verified.json")))) {
            Check(marker.RootElement.GetProperty("kind").GetString() == "pre-migrate" && marker.RootElement.GetProperty("migrations").EnumerateArray().Select(x => x.GetString()).SequenceEqual(Known[..^1]),
                "適用前バックアップは検証済みで、migration一覧は適用前（旧イメージで復元できる）");
        }
        Check(Applied(Path.Combine(pre, "database.sqlite")).SequenceEqual(Known[..^1]), "適用前バックアップのDBは適用前のまま");
        Check(Directory.GetDirectories(l.Startup, "startup-*").Length == 1, "事後検証は製品と同じ起動時保全を通る");
        Check(StatusField(l, "state") == "applied" && StatusField(l, "stage") == "done" && StatusField(l, "trigger") == "auto" && StatusField(l, "backup") == r.Backup && StatusField(l, "work") == "", "状態ファイルに applied");
        Check(l.Err.ToString().Trim() == "SEM_MIGRATION_APPLIED count=1 backup=" + r.Backup, "成功の固定語1行");
        var list = BackupRestorer.List(l.Product, new BackupSettings(l.Bk), new RestoreBackupHooks(TreatAsRoot: false));
        Check(list.Items!.Any(i => i.Name == r.Backup && i.Kind == "pre-migrate" && i.Migrations == "mismatch"), "復元の一覧は pre-migrate を認識（今のイメージとは不一致＝旧イメージで復元）");
        NoLeak(l, "自動適用");

        // 冪等：もう一度は up-to-date で、DB・バックアップ・状態を変えない。
        var dbHash = Hash(l.Db); var status = Status(l); var bk = Tree(l.Bk); l.Err.GetStringBuilder().Clear();
        var again = await l.Applier(ledger).RunAsync(MigrationTrigger.Auto);
        Check(again.State == "up-to-date" && Hash(l.Db) == dbHash && Status(l) == status && Tree(l.Bk) == bk && l.Err.ToString().Length == 0, "再実行は up-to-date（何も変えない・出力なし）");
        Check((await l.Applier(ledger).AssessAsync()).Decision == "up-to-date", "判定も up-to-date");
    }

    // ---- 人の判断（CLI）は manual の保留を越えて適用できる（④が使う） ------------------------------------------------------

    static async Task CliApplied()
    {
        var l = New("cli");
        var r = await l.Applier().RunAsync(MigrationTrigger.Cli);
        Check(r.State == "applied" && Applied(l.Db).SequenceEqual(Known), "CLI は manual でも適用する（製品の台帳のまま）");
        Check(Scalar(l.Db, "SELECT COUNT(*) FROM Audits WHERE Action='MigrationApplied' AND ActorId='host-operator' AND Detail LIKE '%trigger=cli'") == 1, "監査の実行者は運用者の固定ID");
        var w = New("web");
        var wr = await w.Applier().RunAsync(MigrationTrigger.Web, "synthetic");
        Check(wr.State == "applied" && Scalar(w.Db, "SELECT COUNT(*) FROM Audits WHERE Action='MigrationApplied' AND ActorId='synthetic' AND Detail LIKE '%trigger=web'") == 1, "Web は実行した管理者を監査に記録");
        NoLeak(l, "CLI"); NoLeak(w, "Web");
    }

    // ---- 各段階の失敗注入：原DB・鍵は不変、退避は戻る、次回の自動は保留 -------------------------------------------------------

    static async Task StageFailures()
    {
        foreach (var (point, stage) in new[] { ("backup", "backup"), ("prepare", "prepare"), ("apply", "apply"), ("verify", "verify"), ("swap-moved", "swap"), ("swap", "swap"), ("post-verify", "post-verify") }) {
            var l = New("fail-" + point); var before = Original(l); var ledger = LastAuto();
            var r = await l.Applier(ledger, hook: s => s == point ? throw new InvalidOperationException(Sentinel + " " + l.Db) : Task.CompletedTask).RunAsync(MigrationTrigger.Auto);
            Check(r.State == "failed" && r.Stage == stage && r.RollbackComplete && r.Applied == 0, "失敗注入 " + point + "：failed・段階の固定語・巻き戻し完了");
            Check(Original(l) == before && Applied(l.Db).SequenceEqual(Known[..^1]), "失敗注入 " + point + "：原DB・鍵はバイト単位で不変");
            Check(StatusField(l, "state") == "failed" && StatusField(l, "stage") == stage && StatusField(l, "rollback") == "rolled-back", "失敗注入 " + point + "：状態ファイルに failed");
            Check(l.Err.ToString().Trim() == "SEM_MIGRATION_FAILED stage=" + stage + " rollback=complete", "失敗注入 " + point + "：固定語1行");
            Check(PreMigrates(l).Length == 1 && BackupRetention.IsVerified(Path.Combine(l.Bk, PreMigrates(l)[0])), "失敗注入 " + point + "：適用前バックアップは検証済みで残る");
            NoLeak(l, "失敗注入 " + point);
            l.Err.GetStringBuilder().Clear();
            var next = await l.Applier(ledger).RunAsync(MigrationTrigger.Auto);
            Check(next.State == "held" && next.Reason is "previous-failed" && Original(l) == before, "失敗注入 " + point + "：次回の自動は前回の失敗で保留（同じ失敗を反復しない）");
            Check(StatusField(l, "state") == "failed", "失敗注入 " + point + "：失敗の記録は人が確認するまで残す");
        }
    }

    // ---- クラッシュ注入：巻き戻さずに落ちる→次回 interrupted・退避の戻し・自動再開しない ------------------------------------------

    static async Task Crashes()
    {
        foreach (var point in new[] { "apply", "swap-moved", "swap", "post-verify" }) {
            var l = New("crash-" + point); var before = Original(l); var ledger = LastAuto();
            try { await l.Applier(ledger, hook: s => s == point ? throw new SimulatedCrashException() : Task.CompletedTask).RunAsync(MigrationTrigger.Auto); Check(false, "クラッシュ注入が伝わる"); }
            catch (SimulatedCrashException) { }
            SqliteConnection.ClearAllPools();
            Check(StatusField(l, "state") == "applying", "クラッシュ " + point + "：状態は applying のまま残る（段階の開始前に記録）");
            if (point == "swap-moved") Check(!File.Exists(l.Db), "クラッシュ swap-moved：原DBは退避されたまま");
            var a = await l.Applier(ledger).AssessAsync();
            Check(a.Decision == "held" && a.Reason == "interrupted", "クラッシュ " + point + "：読み取り専用の判定は interrupted");
            var r = await l.Applier(ledger).RunAsync(MigrationTrigger.Auto);
            Check(r.State == "held" && r.Reason == "interrupted", "クラッシュ " + point + "：次回の自動は再開せず保留");
            Check(Original(l) == before && Applied(l.Db).SequenceEqual(Known[..^1]), "クラッシュ " + point + "：退避の戻しで原DBがバイト単位で元どおり");
            Check(StatusField(l, "state") == "interrupted" && StatusField(l, "rollback") == "rolled-back", "クラッシュ " + point + "：状態は interrupted");
            Check(Staging(l).Length == 1, "クラッシュ " + point + "：作業領域は削除せず残す");
            Check(l.Err.ToString().Contains("SEM_MIGRATION_INTERRUPTED") && l.Err.ToString().Contains("SEM_MIGRATION_HELD reason=interrupted pending=1"), "クラッシュ " + point + "：中断と保留の固定語");
            NoLeak(l, "クラッシュ " + point);
            if (point == "swap") {
                // 人の判断（CLI）なら、中断・作業領域の残りを越えて適用できる。
                var cli = await l.Applier(ledger).RunAsync(MigrationTrigger.Cli);
                Check(cli.State == "applied" && Applied(l.Db).SequenceEqual(Known) && StatusField(l, "state") == "applied", "中断の後に CLI で適用できる");
                Check(Staging(l).Length == 1 && File.Exists(Path.Combine(Staging(l)[0], "interrupted-database.sqlite")), "中断の戻しで退けたDBのある作業領域は、成功しても残す");
            }
        }
    }

    // 中断の戻しができない（退避先に同名の項目がある）：何も消さず refused rollback-failed。以後も人が確かめるまで進めない。
    static async Task RollbackFailed()
    {
        var l = New("crash-unrecoverable"); var ledger = LastAuto();
        try { await l.Applier(ledger, hook: s => s == "swap" ? throw new SimulatedCrashException() : Task.CompletedTask).RunAsync(MigrationTrigger.Auto); Check(false, "クラッシュ注入が伝わる"); }
        catch (SimulatedCrashException) { }
        SqliteConnection.ClearAllPools();
        var work = Staging(l).Single(); Directory.CreateDirectory(Path.Combine(work, "interrupted-database.sqlite"));
        var placed = Hash(l.Db); var old = Hash(Path.Combine(work, "old", "sem.sqlite"));
        var r = await l.Applier(ledger).RunAsync(MigrationTrigger.Auto);
        Check(r.State == "refused" && r.Reason == "rollback-failed", "戻せない中断は refused rollback-failed");
        Check(Hash(l.Db) == placed && Hash(Path.Combine(work, "old", "sem.sqlite")) == old, "戻せない中断：置かれたDB・退避した原DBのどちらも消さない");
        foreach (var trigger in new[] { MigrationTrigger.Auto, MigrationTrigger.Cli })
            Check((await l.Applier(ledger).RunAsync(trigger)).Reason == "rollback-failed", "戻せない中断の後は " + trigger + " でも進めない（人の確認）");
        Check((await l.Applier(ledger).AssessAsync()).Reason == "rollback-failed", "判定も rollback-failed");
        NoLeak(l, "戻せない中断");
    }

    // ---- 成功した適用は、以前の失敗した実行の作業領域を片付ける（残すと次の更新が staging-present で止まり続ける） ---------------------

    static string FakeWork(Layout l, char c, params string[] files)
    {
        var work = Path.Combine(l.Data, MigrationApplier.WorkPrefix + new string(c, 32)); Directory.CreateDirectory(Path.Combine(work, "old"), Dir700);
        foreach (var f in files) File.WriteAllText(Path.Combine(work, f), "synthetic");
        return work;
    }

    static async Task LeftoverWork()
    {
        foreach (var point in new[] { "prepare", "verify", "swap-moved", "post-verify" }) {
            var l = New("leftover-" + point); var ledger = LastAuto();
            await l.Applier(ledger, hook: s => s == point ? throw new IOException("x") : Task.CompletedTask).RunAsync(MigrationTrigger.Auto);
            Check(Staging(l).Length == 1, "失敗した適用（" + point + "）の作業領域は残る");
            var again = await l.Applier(ledger, hook: s => s == "verify" ? throw new IOException("x") : Task.CompletedTask).RunAsync(MigrationTrigger.Web, "synthetic");
            Check(again.State == "failed" && Staging(l).Length == 2, "失敗した適用（" + point + "）は以前の作業領域を消さない");
            l.Err.GetStringBuilder().Clear();
            var r = await l.Applier(ledger).RunAsync(MigrationTrigger.Web, "synthetic");
            Check(r.State == "applied" && Staging(l).Length == 0, "成功した適用は以前の失敗（" + point + "）の作業領域を片付ける");
            Check(l.Err.ToString().Trim() == "SEM_MIGRATION_APPLIED count=1 backup=" + r.Backup, "片付けた場合の出力は成功の1行だけ（" + point + "）");
        }

        // 消すのは、形式どおりの実ディレクトリで、中身が作業コピーと空の old/ だけのもの。
        var keep = New("leftover-keep");
        var outside = Path.Combine(keep.Dir, "outside"); Directory.CreateDirectory(Path.Combine(outside, "old"), Dir700); File.WriteAllText(Path.Combine(outside, "database.sqlite"), "synthetic");
        var disposable = FakeWork(keep, '1', "database.sqlite", "failed-database.sqlite");
        var interrupted = FakeWork(keep, '2', "database.sqlite", "interrupted-database.sqlite");
        var setAside = FakeWork(keep, '3'); File.WriteAllText(Path.Combine(setAside, "old", "sem.sqlite"), "synthetic");
        var linkInside = FakeWork(keep, '4'); File.CreateSymbolicLink(Path.Combine(linkInside, "database.sqlite"), Path.Combine(outside, "database.sqlite"));
        var linkedOld = FakeWork(keep, '5'); Directory.Delete(Path.Combine(linkedOld, "old")); Directory.CreateSymbolicLink(Path.Combine(linkedOld, "old"), Path.Combine(outside, "old"));
        var unknownDir = FakeWork(keep, '6'); Directory.CreateDirectory(Path.Combine(unknownDir, "other"), Dir700);
        var linked = Path.Combine(keep.Data, MigrationApplier.WorkPrefix + new string('7', 32)); Directory.CreateSymbolicLink(linked, outside);
        var shortName = Path.Combine(keep.Data, MigrationApplier.WorkPrefix + "manual"); Directory.CreateDirectory(shortName, Dir700);
        var upper = Path.Combine(keep.Data, MigrationApplier.WorkPrefix + new string('A', 32)); Directory.CreateDirectory(upper, Dir700);
        var plainFile = Path.Combine(keep.Data, MigrationApplier.WorkPrefix + new string('8', 32)); File.WriteAllText(plainFile, "synthetic");
        var outsideTree = Tree(outside);
        var kr = await keep.Applier(LastAuto()).RunAsync(MigrationTrigger.Cli);
        Check(kr.State == "applied" && !Directory.Exists(disposable), "作業コピーだけの残りは消す");
        foreach (var (path, label) in new[] { (interrupted, "中断の戻しで退けたDB"), (setAside, "退避したDB"), (linkInside, "中のリンク"), (linkedOld, "old がリンク"), (unknownDir, "想定外のディレクトリ"), (linked, "リンクの作業領域"), (shortName, "形式外の名前"), (upper, "大文字の名前") })
            Check(Directory.Exists(path), "残す：" + label);
        Check(File.Exists(plainFile) && Tree(outside) == outsideTree, "残す：通常ファイル。リンク先は変えない");
        Check(RetentionLines(keep).Length == 0 && keep.Err.ToString().Contains("SEM_MIGRATION_LEFTOVER kept=9"), "残した作業領域の数を固定語で出す");
        NoLeak(keep, "作業領域を残す");

        if (Environment.IsPrivilegedProcess) Console.WriteLine("未実施：root では権限で削除を失敗させられないため、作業領域の削除失敗の検査を飛ばした");
        else {
            var stuck = New("leftover-delete-fail"); var work = FakeWork(stuck, '1', "database.sqlite");
            File.SetUnixFileMode(work, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try {
                var sr = await stuck.Applier(LastAuto()).RunAsync(MigrationTrigger.Cli);
                Check(sr.State == "applied" && StatusField(stuck, "state") == "applied" && Directory.Exists(work) && stuck.Err.ToString().Contains("SEM_MIGRATION_LEFTOVER kept=1"), "作業領域の削除に失敗しても適用は成功のまま");
                NoLeak(stuck, "作業領域の削除失敗");
            } finally { File.SetUnixFileMode(work, Dir700); }
        }
    }

    // ---- 拒否：未知履歴・ダウングレード・整合性破損・schema不一致（auto の台帳でも適用しない） --------------------------------------

    static async Task Refusals()
    {
        var cases = new (string Tag, bool Full, string Sql, bool ForeignKeys, string Reason)[] {
            ("unknown", false, "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('20261209000000_SyntheticUnknown', '10.0.0');", true, "unknown-history"),
            ("downgrade", true, "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('29991231000000_SyntheticFuture', '10.0.0');", true, "downgrade"),
            ("integrity", false, "INSERT INTO AspNetUserClaims (UserId, ClaimType, ClaimValue) VALUES ('missing-user', 't', 'v');", false, "integrity-failed"),
            ("schema", false, "CREATE TABLE UnknownFixture (Id TEXT);", true, "schema-mismatch"),
            ("nohistory", false, "DROP TABLE __EFMigrationsHistory;", true, "no-history"),
        };
        foreach (var (tag, full, sql, fk, reason) in cases) {
            var l = New("refuse-" + tag, full); Exec(l.Db, sql, fk); var before = Original(l);
            var a = await l.Applier(LastAuto()).AssessAsync();
            Check(a.Decision == "refused" && a.Reason == reason, "拒否 " + tag + "：判定は refused " + reason);
            foreach (var trigger in new[] { MigrationTrigger.Auto, MigrationTrigger.Cli }) {
                var r = await l.Applier(LastAuto()).RunAsync(trigger);
                Check(r.State == "refused" && r.Reason == reason, "拒否 " + tag + "：" + trigger + " でも適用しない");
            }
            Check(Original(l) == before && PreMigrates(l).Length == 0 && Staging(l).Length == 0, "拒否 " + tag + "：原DB不変・バックアップも作業領域も作らない");
            Check(StatusField(l, "state") == "refused" && StatusField(l, "reason") == reason && l.Err.ToString().Contains("SEM_MIGRATION_REFUSED reason=" + reason), "拒否 " + tag + "：状態・固定語");
            NoLeak(l, "拒否 " + tag);
        }
        var missing = New("refuse-missing"); File.Delete(missing.Db);
        Check((await missing.Applier(LastAuto()).RunAsync(MigrationTrigger.Auto)).Reason == "database-missing" && !File.Exists(missing.Db), "DBが無ければ作らずに拒否");
    }

    // ---- 保留：バックアップ先未設定（QMIG10）・規模（QMIG4）・台帳の不一致・適用前バックアップの保持 ----------------------------------

    static async Task Holds()
    {
        var l = New("hold-nobackup"); var before = Original(l);
        foreach (var trigger in new[] { MigrationTrigger.Auto, MigrationTrigger.Cli }) {
            var r = await l.Applier(LastAuto(), withBackup: false).RunAsync(trigger);
            Check(r.State == "held" && r.Reason == "backup-not-configured", "SEM_BACKUP_DIRECTORY 未設定は " + trigger + " でも適用しない（QMIG10）");
        }
        Check(Original(l) == before, "バックアップ先未設定：原DB不変");

        var big = New("hold-size"); before = Original(big);
        Check((await big.Applier(LastAuto(m => m with { RebuildTables = ["AspNetUsers"] }), maxRows: 0).RunAsync(MigrationTrigger.Auto)).Reason == "too-large", "再作成する表の行数が上限超えなら保留（QMIG4）");
        Check((await big.Applier(LastAuto(m => m with { RebuildTables = ["AspNetUsers"] }), maxRows: 1).AssessAsync()).Decision == "auto", "上限以下なら auto");
        Check((await big.Applier(LastAuto(), maxBytes: 1024).AssessAsync()).Reason == "too-large", "DBの大きさが上限超えなら保留（QMIG4）");
        Check(MigrationApplier.DefaultMaxRebuildRows == 100_000 && MigrationApplier.DefaultMaxDatabaseBytes == 1L << 30, "既定の上限は10万行・1GiB");
        Check(Original(big) == before && PreMigrates(big).Length == 0, "規模の保留：原DB不変");

        var ledger = new MigrationLedger(LastAuto().Migrations.Take(Known.Length - 1).ToList());
        Check((await big.Applier(ledger).AssessAsync()).Reason == "ledger-mismatch", "台帳に無いIDがあれば保留");

        // 適用前バックアップは件数で保留しない。適用に成功した後に新しい3件を残す（更新の流れの見直し 3.1）。
        var keep = New("retain-keep"); var olds = OldPreMigrates(keep);
        var kr = await keep.Applier(LastAuto()).RunAsync(MigrationTrigger.Cli);
        Check(kr.State == "applied" && PreMigrates(keep).Length == BackupRunner.PreMigrateKeep && PreMigrates(keep).Contains(kr.Backup!) && !PreMigrates(keep).Contains(olds[0]), "3件あっても適用し、今回を含む新しい3件を残して最古を消す");
        Check(!keep.Err.ToString().Contains("SEM_BACKUP_RETENTION_FAILED"), "保持の成功は何も出さない");

        var stuck = New("retain-delete-fail"); olds = OldPreMigrates(stuck);
        if (Environment.IsPrivilegedProcess) Console.WriteLine("未実施：root では権限で削除を失敗させられないため、適用前バックアップの削除失敗の検査を飛ばした");
        else {
            var locked = Path.Combine(stuck.Bk, olds[0], "locked"); Directory.CreateDirectory(locked, Dir700); File.WriteAllText(Path.Combine(locked, "f"), "f");
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try {
                var sr = await stuck.Applier(LastAuto()).RunAsync(MigrationTrigger.Cli);
                Check(sr.State == "applied" && File.Exists(Path.Combine(locked, "f")) && RetentionLines(stuck).SequenceEqual(["SEM_BACKUP_RETENTION_FAILED kind=pre-migrate stage=delete"]), "削除に失敗しても適用は続け、固定語を1行出す");
                NoLeak(stuck, "保持の削除失敗");
            } finally { File.SetUnixFileMode(locked, Dir700); }

            var blind = New("retain-scan-fail"); OldPreMigrates(blind);
            File.SetUnixFileMode(blind.Bk, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            try {
                var br = await blind.Applier(LastAuto()).RunAsync(MigrationTrigger.Cli);
                Check(br.State == "applied" && RetentionLines(blind).SequenceEqual(["SEM_BACKUP_RETENTION_FAILED kind=pre-migrate stage=scan"]), "列挙に失敗しても適用は続け、固定語を1行出す");
                NoLeak(blind, "保持の列挙失敗");
            } finally { File.SetUnixFileMode(blind.Bk, Dir700); }
            Check(PreMigrates(blind).Length == 4, "列挙に失敗したら何も消さない");
        }
        await RetentionAfterApply();
        NoLeak(l, "保留"); NoLeak(big, "規模"); NoLeak(keep, "保持");
    }

    // 適用前バックアップの整理は、適用に成功した（applied を記録した）後にだけ、backup.lock を持ったまま行う。
    static async Task RetentionAfterApply()
    {
        foreach (var stage in new[] { "backup", "prepare", "apply", "verify", "swap-moved", "swap", "post-verify" }) {
            var f = New("retain-failed-" + stage); var old = OldPreMigrates(f); var deletes = 0;
            var applier = f.Applier(LastAuto(), hook: s => s == stage ? throw new IOException("x") : Task.CompletedTask);
            applier.RetentionDeleteHook = _ => deletes++;
            var r = await applier.RunAsync(MigrationTrigger.Cli);
            Check(r.State == "failed" && deletes == 0 && PreMigrates(f).Length == 4 && old.All(PreMigrates(f).Contains) && RetentionLines(f).Length == 0, stage + " で失敗した適用は適用前バックアップを1件も消さない");
        }
        var crashed = New("retain-crash"); var kept = OldPreMigrates(crashed);
        try { await crashed.Applier(LastAuto(), hook: s => s == "post-verify" ? throw new SimulatedCrashException() : Task.CompletedTask).RunAsync(MigrationTrigger.Cli); Check(false, "クラッシュ注入"); }
        catch (SimulatedCrashException) { }
        Check(PreMigrates(crashed).Length == 4 && kept.All(PreMigrates(crashed).Contains), "中断した適用は何も消さない");

        // 失敗の分はたまり、次に成功した適用でまとめて整理される。
        var later = New("retain-later"); kept = OldPreMigrates(later);
        var failed = await later.Applier(LastAuto(), hook: s => s == "verify" ? throw new IOException("x") : Task.CompletedTask).RunAsync(MigrationTrigger.Cli);
        var states = new List<string>(); var locked = true;
        var retry = later.Applier(LastAuto());
        retry.RetentionDeleteHook = _ => { states.Add(StatusField(later, "state")); using var other = BackupRunner.TryLock(later.Bk); locked &= other is null; };
        var done = await retry.RunAsync(MigrationTrigger.Cli);
        Check(failed.State == "failed" && done.State == "applied" && PreMigrates(later).Length == BackupRunner.PreMigrateKeep && PreMigrates(later).Contains(done.Backup!) && PreMigrates(later).Contains(failed.Backup!) && PreMigrates(later).Contains(kept[2]), "成功した適用で、今回を含む新しい3件を残して整理する");
        Check(states.Count == 2 && states.All(s => s == "applied") && locked, "整理は applied の記録後、backup.lock を持ったまま");

        // 整理の失敗は適用の成功を取り消さない（想定外の例外も同じ）。
        foreach (var (tag, error, line) in new (string, Exception, string)[] { ("io", new IOException("x"), "delete"), ("unexpected", new NotSupportedException("x"), "scan") }) {
            var f = New("retain-hook-" + tag); OldPreMigrates(f);
            var applier = f.Applier(LastAuto()); applier.RetentionDeleteHook = _ => throw error;
            var r = await applier.RunAsync(MigrationTrigger.Cli);
            Check(r.State == "applied" && StatusField(f, "state") == "applied" && PreMigrates(f).Length == 4 && RetentionLines(f).SequenceEqual(["SEM_BACKUP_RETENTION_FAILED kind=pre-migrate stage=" + line]), "整理の失敗（" + tag + "）でも適用は成功のまま、固定語を1行");
            NoLeak(f, "整理の失敗 " + tag);
        }

        // 時計の巻き戻り：何も消さず、固定語で見えるようにする。
        var rewound = New("retain-rewind");
        var future = OldPreMigrates(rewound, month: 12, firstDay: 20);
        var rr = await rewound.Applier(LastAuto()).RunAsync(MigrationTrigger.Cli);
        Check(rr.State == "applied" && PreMigrates(rewound).Length == 4 && future.All(PreMigrates(rewound).Contains) && RetentionLines(rewound).SequenceEqual(["SEM_BACKUP_RETENTION_FAILED kind=pre-migrate stage=clock-rewind"]), "時計の巻き戻りでは整理せず stage=clock-rewind を1行出す");
        NoLeak(rewound, "時計の巻き戻り");
    }

    // 検証済みを装う古い適用前バックアップ3件（古い順）。
    static string[] OldPreMigrates(Layout l, int month = 11, int firstDay = 1) => Enumerable.Range(firstDay, 3).Select(day => {
        var name = BackupNames.CreatePreMigrate(new(2026, month, day, 0, 0, 0, TimeSpan.Zero)); var dir = Path.Combine(l.Bk, name);
        Directory.CreateDirectory(dir, Dir700); File.WriteAllText(Path.Combine(dir, "verified.json"), "{\"files\":[]}");
        return name;
    }).ToArray();
    static string[] RetentionLines(Layout l) => l.Err.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.TrimEnd('\r')).Where(x => x.StartsWith("SEM_BACKUP_", StringComparison.Ordinal)).ToArray();

    // ---- 排他：稼働中（lease保持）は何も変えず busy ------------------------------------------------------------------------

    static async Task Busy()
    {
        var l = New("busy"); var before = Original(l);
        using (StorageLease.Acquire(l.Data)) {
            Check((await l.Applier(LastAuto()).AssessAsync()).Decision == "busy", "稼働中の判定は busy");
            var r = await l.Applier(LastAuto()).RunAsync(MigrationTrigger.Auto);
            Check(r.State == "busy" && Original(l) == before && PreMigrates(l).Length == 0 && !File.Exists(Path.Combine(l.Data, MigrationApplier.StatusFileName)), "稼働中は busy で何も変えない");
        }
        using (BackupRunner.TryLock(l.Bk)) {
            var r = await l.Applier(LastAuto()).RunAsync(MigrationTrigger.Auto);
            Check(r.State == "busy" && Original(l) == before && PreMigrates(l).Length == 0, "バックアップの実行中（backup.lock）も busy");
        }
    }
}
