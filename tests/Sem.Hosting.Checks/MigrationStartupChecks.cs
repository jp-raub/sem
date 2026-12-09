using Microsoft.Data.Sqlite;
using Sem.Hosting;

// migration自動適用の設計 PR③「起動統合」の判定（MigrationStartup）の検査。docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 2.1・3.3・5.1③。
// MigrationApplierChecks の合成配置（一時ディレクトリ・前版まで適用した合成DB・合成鍵）だけを使う。メンテナンスホスト（HTTP）は
// scripts/migration-startup-browser.cjs が実製品ホストと合成の検査ホストで確かめる。
static partial class MigrationApplierChecks
{
    static MigrationStartup Startup(Layout l, MigrationLedger? ledger = null, bool withBackup = true, Func<string, Task>? hook = null) =>
        new(l.Product, withBackup ? new BackupSettings(l.Bk) : null,
            new MigrationApplierOptions(new FixedClock(new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero)), l.Err, RefuseRoot: false, FreeSpaceMarginBytes: 1024 * 1024))
        { LedgerOverride = ledger, StageHook = hook };

    static bool Is(MigrationStartupPlan p, MigrationStartupPath path, string? status = null) => p.Path == path && p.Status == status;

    static async Task StartupIntegration()
    {
        var start = checks;

        // 最新のDB：通常起動（従来どおり ProductStorage.OpenAsync へ）。判定は何も書かない。
        {
            var l = New("startup-current", full: true); var tree = Quiet(l.Dir);
            Check(Is(await Startup(l).PlanAsync(), MigrationStartupPath.Normal), "起動：最新なら通常起動");
            Check(Quiet(l.Dir) == tree && l.Err.ToString().Length == 0, "起動：最新の判定は何も書かず、何も出さない");
        }

        // 製品の台帳（全件 manual）：保留。メンテナンスホストで生存し、自動では適用しない（現在の製品は常にこれ）。
        {
            var l = New("startup-held"); var before = Original(l); var tree = Quiet(l.Dir);
            Check(Is(await Startup(l).PlanAsync(), MigrationStartupPath.Maintenance, MigrationStartup.Held), "起動：製品の台帳では held（migration-held）");
            Check(Quiet(l.Dir) == tree, "起動：判定（PlanAsync）は何も書かない");
            Check(Is(await Startup(l).ApplyAsync(), MigrationStartupPath.Maintenance, MigrationStartup.Held), "起動：自動の経路でも held のまま");
            Check(Original(l) == before && PreMigrates(l).Length == 0 && Staging(l).Length == 0, "起動 held：原DB・鍵不変・バックアップも作業領域も作らない");
            Check(StatusField(l, "state") == "held" && StatusField(l, "reason") == "manual" && l.Err.ToString().Trim() == "SEM_MIGRATION_HELD reason=manual pending=1", "起動 held：状態ファイルと固定語1行");
            using (var lease = Startup(l).TryHoldLease()) {
                Check(lease is not null && Startup(l).TryHoldLease() is null, "起動 held：メンテナンスホストは lease を保持し、2つ目は取れない");
                Check(Is(await Startup(l).PlanAsync(), MigrationStartupPath.Rejected), "起動 held：保持中の2つ目の起動は従来どおり拒否（busy）");
            }
            Check(Startup(l).TryHoldLease() is IDisposable again && Dispose(again), "起動 held：停止後は lease を再取得できる");
            NoLeak(l, "起動 held");
        }

        // 合成の台帳（最後の1件だけ auto）：適用中→自動適用→通常起動。
        {
            var l = New("startup-auto"); var ledger = LastAuto(); var seen = new List<string>();
            Check(Is(await Startup(l, ledger).PlanAsync(), MigrationStartupPath.Maintenance, MigrationStartup.Applying), "起動：未適用が全て auto なら migration-applying");
            var plan = await Startup(l, ledger, hook: s => { seen.Add(s); return Task.CompletedTask; }).ApplyAsync();
            Check(Is(plan, MigrationStartupPath.Normal), "起動 auto：適用に成功したら通常起動へ進む");
            Check(Applied(l.Db).SequenceEqual(Known) && PreMigrates(l).Length == 1 && StatusField(l, "state") == "applied" && StatusField(l, "trigger") == "auto", "起動 auto：適用済み・適用前バックアップ・状態 applied（trigger=auto）");
            Check(seen.SequenceEqual(["backup", "prepare", "apply", "verify", "swap-moved", "swap", "post-verify"]), "起動 auto：適用コアの全段階を通る");
            Check(Scalar(l.Db, "SELECT COUNT(*) FROM Audits WHERE Action='MigrationApplied' AND ActorId='host-migration'") == 1, "起動 auto：監査は自動の固定ID");
            using (var storage = await ProductStorage.OpenAsync(l.Product)) Check(true, "起動 auto：適用後は通常起動の起動時検証を通る");
            Check(Is(await Startup(l, ledger).PlanAsync(), MigrationStartupPath.Normal), "起動 auto：次の起動は最新として通常起動");
            NoLeak(l, "起動 auto");
        }

        // 自動の条件を満たさない（バックアップ先未設定 QMIG10）：保留。
        {
            var l = New("startup-nobackup"); var before = Original(l);
            Check(Is(await Startup(l, LastAuto(), withBackup: false).PlanAsync(), MigrationStartupPath.Maintenance, MigrationStartup.Held), "起動：auto でもバックアップ先が無ければ held");
            Check(Is(await Startup(l, LastAuto(), withBackup: false).ApplyAsync(), MigrationStartupPath.Maintenance, MigrationStartup.Held) && Original(l) == before, "起動：バックアップ先が無ければ適用しない");
        }

        // 失敗：原DBは不変で migration-failed。次の起動は前回の失敗で保留（同じ失敗を自動で繰り返さない）。
        {
            var l = New("startup-failed"); var before = Original(l); var ledger = LastAuto();
            var plan = await Startup(l, ledger, hook: s => s == "apply" ? throw new InvalidOperationException(Sentinel) : Task.CompletedTask).ApplyAsync();
            Check(Is(plan, MigrationStartupPath.Maintenance, MigrationStartup.Failed) && Original(l) == before, "起動：適用の失敗は migration-failed・原DB不変");
            Check(Is(await Startup(l, ledger).PlanAsync(), MigrationStartupPath.Maintenance, MigrationStartup.Held), "起動：前回の失敗の後は held（previous-failed）");
            NoLeak(l, "起動 failed");
        }

        // 中断（適用中にプロセスが落ちた）：次の起動は held（interrupted）。自動の経路は退避の戻しだけを行い、再開しない。
        {
            var l = New("startup-crash"); var before = Original(l); var ledger = LastAuto();
            var crashed = await Startup(l, ledger, hook: s => s == "swap-moved" ? throw new SimulatedCrashException() : Task.CompletedTask).ApplyAsync();
            SqliteConnection.ClearAllPools();
            Check(Is(crashed, MigrationStartupPath.Maintenance, MigrationStartup.Failed) && !File.Exists(l.Db), "起動：適用中の想定外の例外は migration-failed（原DBは退避されたまま）");
            Check(Is(await Startup(l, ledger).PlanAsync(), MigrationStartupPath.Maintenance, MigrationStartup.Held), "起動：中断の後は held（DBが退避中でも拒否せず保留）");
            Check(Is(await Startup(l, ledger).ApplyAsync(), MigrationStartupPath.Maintenance, MigrationStartup.Held) && Original(l) == before, "起動：自動の経路は退避を戻すだけで再開しない");
            Check(StatusField(l, "state") == "interrupted", "起動：状態は interrupted");
        }

        // migrationの拒否（ダウングレード・未知の履歴）：メンテナンスホストで生存（migration-refused）。配置の誤りは従来どおり起動拒否。
        foreach (var (tag, full, sql) in new[] {
                     ("downgrade", true, "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('29991231000000_SyntheticFuture', '10.0.0');"),
                     ("unknown", false, "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('20261209000000_SyntheticUnknown', '10.0.0');") }) {
            var l = New("startup-refuse-" + tag, full); Exec(l.Db, sql); var before = Original(l);
            Check(Is(await Startup(l, LastAuto()).PlanAsync(), MigrationStartupPath.Maintenance, MigrationStartup.Refused), "起動 " + tag + "：migration-refused");
            Check(Is(await Startup(l, LastAuto()).ApplyAsync(), MigrationStartupPath.Maintenance, MigrationStartup.Refused) && Original(l) == before, "起動 " + tag + "：適用せず migration-refused のまま・原DB不変");
            NoLeak(l, "起動 " + tag);
        }
        {
            var l = New("startup-missing"); File.Delete(l.Db);
            Check(Is(await Startup(l).PlanAsync(), MigrationStartupPath.Rejected) && !File.Exists(l.Db), "起動：DBが無ければ従来どおり起動拒否（作らない）");
            var link = New("startup-link"); var real = link.Data + "-real"; Directory.Move(link.Data, real); Directory.CreateSymbolicLink(link.Data, real);
            Check(Is(await Startup(link).PlanAsync(), MigrationStartupPath.Rejected), "起動：配置のリンクは従来どおり起動拒否");
        }
        Console.WriteLine($"migration起動統合の判定 {checks - start}検査: 成功（合成DB／鍵のみ）");
    }

    static bool Dispose(IDisposable d) { d.Dispose(); return true; }
}
