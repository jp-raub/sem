using Sem.Hosting;

// migration自動適用の設計 PR④「CLI」（--host-operator apply-migrations --check|--confirm）の検査。docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 4.2 W4・5.1④。
// MigrationApplierChecks の合成配置（一時ディレクトリ・前版まで適用した合成DB・合成鍵）を使い、実DB・鍵・volumeには触れない。
static partial class MigrationApplierChecks
{
    sealed record CliOp(int Code, string Out, string Err);

    static Dictionary<string, string> CliEnv(Layout l, bool withBackup = true)
    {
        var map = new Dictionary<string, string> {
            ["SEM_APPLICATION_MODE"] = "authenticated", ["SEM_AUTH_ORIGIN"] = "https://localhost:19879", ["SEM_AUTH_DATABASE"] = l.Db,
            ["SEM_AUTH_KEYS_DIRECTORY"] = l.Keys, ["SEM_AUTH_BACKUP_DIRECTORY"] = l.Startup };
        if (withBackup) map["SEM_BACKUP_DIRECTORY"] = l.Bk;
        return map;
    }

    static async Task<CliOp> Cli(Layout l, string[] args, MigrationLedger? ledger = null, Func<string, Task>? hook = null, Dictionary<string, string>? env = null, bool asRoot = false)
    {
        var map = env ?? CliEnv(l); var o = new StringWriter(); var e = new StringWriter();
        var hooks = new ApplyMigrationsHooks(TreatAsRoot: asRoot, FreeSpaceMarginBytes: 1024 * 1024) { Ledger = ledger, StageHook = hook };
        var code = await HostOperator.RunAsync(["apply-migrations", .. args], k => map.GetValueOrDefault(k), o, e,
            new HostOperatorEnvironment(new FixedClock(new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero)), ApplyMigrations: hooks));
        var op = new CliOp(code, o.ToString(), e.ToString());
        // 出力は固定語の行だけで、パス・番兵・利用者情報・鍵・例外本文・SQLを出さない。
        Check(new[] { op.Out, op.Err }.All(t => !t.Contains(Sentinel) && !t.Contains(l.Dir) && !t.Contains(Root) && !t.Contains("example.invalid") && !t.Contains("synthetic-stamp") && !t.Contains("<key") && !t.Contains("Exception") && !t.Contains("SELECT")),
            "CLI：出力にパス・秘密・例外本文なし（" + string.Join(" ", args) + "）");
        Check((op.Out + op.Err).Split('\n', StringSplitOptions.RemoveEmptyEntries).All(x => x.StartsWith("SEM_", StringComparison.Ordinal)), "CLI：出力は固定語の行だけ");
        if (File.Exists(Path.Combine(l.Data, MigrationApplier.StatusFileName))) NoLeakStatus(l);
        return op;
    }

    static void NoLeakStatus(Layout l)
    {
        var s = Status(l);
        Check(!s.Contains(Sentinel) && !s.Contains(l.Dir) && !s.Contains("example.invalid") && !s.Contains("Exception"), "CLI：状態ファイルにパス・秘密なし");
    }

    static bool CliRejected(CliOp op, string reason) => op.Code == 1 && op.Out.Length == 0 && op.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=" + reason;
    static string Untouched(Layout l) => Quiet(l.Dir);

    static async Task CliCommand()
    {
        var pendingLine = "SEM_APPLY_MIGRATIONS_PENDING id=" + Known[^1];

        // ---- 引数・配置の拒否：何も書かない ----
        var u = New("cli-usage"); var tree = Untouched(u);
        foreach (var args in new[] { Array.Empty<string>(), ["--check", "--confirm"], ["--confirm", "x"], ["--Check"], ["--check", "--check"], ["--list"] })
            Check(CliRejected(await Cli(u, args), "usage"), "CLI：不正な引数は usage（" + string.Join(" ", args) + "）");
        Check(CliRejected(await Cli(u, ["--check"], env: new()), "demo"), "CLI：demo 配置では動かない");
        var badBackup = CliEnv(u); badBackup["SEM_BACKUP_DIRECTORY"] = u.Data;
        Check(CliRejected(await Cli(u, ["--confirm"], env: badBackup), "configuration"), "CLI：保存先がDBと重なる設定は configuration");
        foreach (var mode in new[] { "--check", "--confirm" })
            Check(CliRejected(await Cli(u, [mode], asRoot: true), "root-not-allowed"), "CLI：root 実行は拒否（" + mode + "）");
        Check(Untouched(u) == tree, "CLI：拒否では何も書かない");

        // ---- --check：製品の台帳（全件 manual）は保留だが人の --confirm で適用できる。何も書かない ----
        var c = New("cli-check"); var before = Original(c); tree = Untouched(c);
        var check = await Cli(c, ["--check"]);
        Check(check.Code == 0 && check.Err.Length == 0, "CLI --check：manual の保留は終了コード0（--confirm で適用できる）");
        Check(check.Out.Contains(pendingLine + " class=manual\n") &&
              check.Out.Contains("SEM_HOST_OPERATOR_OK command=apply-migrations mode=check result=held reason=manual pending=1 authSafe=yes staging=0 next=confirm"), "CLI --check：未適用一覧と判定を固定語で表示");
        Check(Untouched(c) == tree && Original(c) == before && !File.Exists(Path.Combine(c.Data, MigrationApplier.StatusFileName)) && !File.Exists(Path.Combine(c.Data, "sem.runtime.lock")) && PreMigrates(c).Length == 0,
            "CLI --check：DBバイト・鍵・状態ファイル・lock・保存先を変えない");
        var autoCheck = await Cli(c, ["--check"], LastAuto());
        Check(autoCheck.Code == 0 && autoCheck.Out.Contains(pendingLine + " class=auto\n") && autoCheck.Out.Contains("result=auto pending=1") && autoCheck.Out.Contains("next=confirm") && Untouched(c) == tree,
            "CLI --check：台帳が auto なら result=auto（何も書かない）");

        // ---- 稼働中（lease を他が保持）は busy で何も変えない ----
        using (StorageLease.Acquire(c.Data)) {
            // lock ファイルは保持中は読めないので、DB・鍵（Original）・保存先・起動時保全・状態ファイルで比べる。
            tree = Tree(c.Bk) + "#" + Tree(c.Startup);
            var busyCheck = await Cli(c, ["--check"]);
            Check(busyCheck.Code == 1 && busyCheck.Out.Length == 0 && busyCheck.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED command=apply-migrations mode=check result=busy reason=busy", "CLI --check：稼働中は busy");
            var busyConfirm = await Cli(c, ["--confirm"]);
            Check(busyConfirm.Code == 1 && busyConfirm.Out.Length == 0 && busyConfirm.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED command=apply-migrations mode=confirm result=busy reason=busy", "CLI --confirm：稼働中は busy");
            Check(Tree(c.Bk) + "#" + Tree(c.Startup) == tree && Original(c) == before && PreMigrates(c).Length == 0 && !File.Exists(Path.Combine(c.Data, MigrationApplier.StatusFileName)), "CLI：busy では何も変えない（DB・状態ファイル・バックアップ）");
        }

        // ---- --confirm：manual でも人の明示で適用・既存行保持・監査・冪等 ----
        var confirm = await Cli(c, ["--confirm"]);
        var pre = PreMigrates(c);
        Check(confirm.Code == 0 && pre.Length == 1 && confirm.Out.Contains("SEM_HOST_OPERATOR_OK command=apply-migrations mode=confirm result=applied count=1 backup=" + pre[0] + " runId="),
            "CLI --confirm：manual の保留を人の指示で越えて適用（終了コード0）");
        Check(confirm.Out.Contains("SEM_HOST_OPERATOR_NOTICE command=apply-migrations rollback=restore-backup-with-previous-image backup=" + pre[0]), "CLI --confirm：戻し方（旧イメージで適用前バックアップを復元）を固定語で示す");
        Check(confirm.Err.Trim() == "SEM_MIGRATION_APPLIED count=1 backup=" + pre[0], "CLI --confirm：標準エラーは適用コアの固定語1行");
        Check(Applied(c.Db).SequenceEqual(Known), "CLI --confirm：適用後は既知一覧と完全一致");
        Check(Scalar(c.Db, "SELECT COUNT(*) FROM AspNetUsers WHERE Id='synthetic' AND SecurityStamp='synthetic-stamp'") == 1 && Scalar(c.Db, "SELECT COUNT(*) FROM Audits WHERE Action='SyntheticBefore'") == 1,
            "CLI --confirm：既存行（利用者・SecurityStamp・監査）を保持");
        Check(Scalar(c.Db, "SELECT COUNT(*) FROM Audits WHERE Action='MigrationApplied' AND ActorId='host-operator' AND Detail LIKE '%trigger=cli'") == 1, "CLI --confirm：監査は運用者の固定ID・経路 cli");
        Check(StatusField(c, "state") == "applied" && StatusField(c, "trigger") == "cli" && Staging(c).Length == 0, "CLI --confirm：状態ファイルに applied・作業領域なし");
        var dbHash = Hash(c.Db); var bk = Tree(c.Bk); var status = Status(c);
        var again = await Cli(c, ["--confirm"]);
        Check(again.Code == 0 && again.Out.Trim() == "SEM_HOST_OPERATOR_OK command=apply-migrations mode=confirm result=up-to-date count=0" && again.Err.Length == 0, "CLI --confirm：再実行は up-to-date（冪等）");
        Check(Hash(c.Db) == dbHash && Tree(c.Bk) == bk && Status(c) == status, "CLI --confirm：再実行は DB・バックアップ・状態を変えない");
        var upCheck = await Cli(c, ["--check"]);
        Check(upCheck.Code == 0 && upCheck.Out.Trim() == "SEM_HOST_OPERATOR_OK command=apply-migrations mode=check result=up-to-date pending=0 authSafe=yes staging=0 next=none", "CLI --check：適用後は up-to-date");

        // ---- 拒否（未知の履歴・ダウングレード）：--check も --confirm も終了コード1・適用しない ----
        foreach (var (tag, full, id, reason) in new[] { ("unknown", false, "20261209000000_SyntheticUnknown", "unknown-history"), ("downgrade", true, "29991231000000_SyntheticFuture", "downgrade") }) {
            var r = New("cli-refuse-" + tag, full);
            Exec(r.Db, $"INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('{id}', '10.0.0');");
            before = Original(r); tree = Untouched(r);
            var rc = await Cli(r, ["--check"], LastAuto());
            Check(rc.Code == 1 && rc.Out.Length == 0 && rc.Err.Trim() == $"SEM_HOST_OPERATOR_REJECTED command=apply-migrations mode=check result=refused reason={reason} pending=0 authSafe=no staging=0", "CLI --check：" + reason + " は拒否（終了コード1）");
            Check(Untouched(r) == tree, "CLI --check：" + reason + " でも何も書かない");
            var rf = await Cli(r, ["--confirm"], LastAuto());
            Check(rf.Code == 1 && rf.Out.Length == 0 && rf.Err.Contains($"SEM_HOST_OPERATOR_REJECTED command=apply-migrations mode=confirm result=refused reason={reason} pending=0") && rf.Err.Contains("SEM_MIGRATION_REFUSED reason=" + reason),
                "CLI --confirm：" + reason + " は人の指示でも適用しない（終了コード1）");
            Check(Original(r) == before && PreMigrates(r).Length == 0 && Staging(r).Length == 0, "CLI --confirm：" + reason + " で原DB不変・バックアップも作業領域も作らない");
        }

        // ---- 物理的な前提の保留（SEM_BACKUP_DIRECTORY 未設定。QMIG10）：人の指示でも適用しない ----
        var nb = New("cli-nobackup"); before = Original(nb); tree = Untouched(nb);
        var nbc = await Cli(nb, ["--check"], env: CliEnv(nb, withBackup: false));
        Check(nbc.Code == 1 && nbc.Out.Trim() == pendingLine + " class=manual" && nbc.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED command=apply-migrations mode=check result=held reason=backup-not-configured pending=1 authSafe=yes staging=0", "CLI --check：バックアップ先未設定は保留（--confirm でも適用できないので終了コード1）");
        Check(Untouched(nb) == tree, "CLI --check：保留でも何も書かない");
        var nbf = await Cli(nb, ["--confirm"], env: CliEnv(nb, withBackup: false));
        Check(nbf.Code == 1 && nbf.Out.Length == 0 && nbf.Err.Contains("SEM_HOST_OPERATOR_REJECTED command=apply-migrations mode=confirm result=held reason=backup-not-configured pending=1") && Original(nb) == before && Applied(nb.Db).SequenceEqual(Known[..^1]),
            "CLI --confirm：バックアップ先未設定では適用しない（原DB不変）");

        // ---- 失敗注入：終了コード1・巻き戻し・次回の --check は previous-failed（人の --confirm で再実行できる） ----
        var f = New("cli-fail"); before = Original(f);
        var ff = await Cli(f, ["--confirm"], hook: s => s == "apply" ? throw new InvalidOperationException(Sentinel + " " + f.Db) : Task.CompletedTask);
        Check(ff.Code == 1 && ff.Out.Length == 0 && ff.Err.Contains("SEM_HOST_OPERATOR_FAILED command=apply-migrations stage=apply rollback=complete backup=pre-migrate-") && ff.Err.Contains("SEM_MIGRATION_FAILED stage=apply rollback=complete"),
            "CLI --confirm：段階の失敗は固定語と終了コード1");
        Check(Original(f) == before && Applied(f.Db).SequenceEqual(Known[..^1]), "CLI --confirm：失敗しても原DB・鍵はバイト単位で不変");
        var fc = await Cli(f, ["--check"]);
        Check(fc.Code == 0 && fc.Out.Contains("result=held reason=previous-failed pending=1") && fc.Out.Contains("next=confirm"), "CLI --check：前回の失敗は保留（人の --confirm で越えられる）");
        var fr = await Cli(f, ["--confirm"]);
        Check(fr.Code == 0 && fr.Out.Contains("result=applied count=1") && Applied(f.Db).SequenceEqual(Known), "CLI --confirm：前回の失敗の後に人の指示で適用できる");
    }
}
