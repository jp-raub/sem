using System.Text.Json;
using Sem.Hosting;

// 日次バックアップPR2「保持」（BackupRetention）の検査。合成の一時ディレクトリ・合成DB・合成鍵だけを使い、実DB・鍵・volumeには触れない。
// 設計書 docs/runtime/DAILY-BACKUP-DESIGN.ja.md 7章・13章-8 に対応する。BackupRunnerChecks と同じ部品（NewAsync など）を共有する。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static partial class BackupRunnerChecks
{
    static readonly DateTimeOffset RetBase = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    static string[] Verified(Layout l, string prefix) => Snapshots(l).Where(n => n.StartsWith(prefix) && BackupRetention.IsVerified(Path.Combine(l.Bk, n))).ToArray();
    static string[] Unverified(Layout l) => Snapshots(l).Where(n => BackupNames.IsBackupName(n) && !BackupRetention.IsVerified(Path.Combine(l.Bk, n))).ToArray();
    static JsonElement RetStatus(Layout l) { using var d = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(l.Bk, BackupRunner.StatusFileName))); return d.RootElement.Clone(); }

    // 検証済みを装う合成コピー（検査用の直接配置。時刻は名前に入れる）
    static string Fake(Layout l, BackupKind kind, DateTimeOffset at, bool verified = true)
    {
        var name = BackupNames.Create(kind, at); var dir = Path.Combine(l.Bk, name);
        Directory.CreateDirectory(dir, Dir700); File.WriteAllText(Path.Combine(dir, "database.sqlite"), "x");
        if (verified) File.WriteAllText(Path.Combine(dir, "verified.json"), "{\"files\":[]}");
        return name;
    }

    static async Task RetentionAsync()
    {
        await RetAutoSeven();
        await RetManualSeparate();
        await RetRemnantsAndOddItems();
        await RetLinks();
        await RetConcurrent();
        await RetLatestProtected();
        await RetFailures();
        await RetPreMigrate();
    }

    // 自動：7回分。8回目で最古の1件だけが消える。日数は使わない（間が何日空いても7件残る）。
    static async Task RetAutoSeven()
    {
        var l = await NewAsync("ret-auto");
        var names = new List<string>();
        for (int i = 0; i < 7; i++) { var r = await l.Runner(RetBase.AddDays(i * 3)).RunAsync(BackupKind.Auto); Check(r.Succeeded, "保持：自動の作成 " + i); names.Add(r.Name!); }
        Check(Verified(l, "auto-").Length == 7, "保持：7件までは何も消えない（間が3日ずつ空いても）");
        var eighth = await l.Runner(RetBase.AddDays(30)).RunAsync(BackupKind.Auto); names.Add(eighth.Name!);
        var left = Verified(l, "auto-").Order(StringComparer.Ordinal).ToArray();
        Check(eighth.Succeeded && left.Length == 7 && !left.Contains(names[0]) && names.Skip(1).All(left.Contains), "保持：8件目で最古の1件だけを消し新しい7件を残す");
        var rt = RetStatus(l).GetProperty("retention");
        Check(rt.GetProperty("result").GetString() == "ok" && rt.GetProperty("deleted").GetInt32() == 1 && rt.GetProperty("failed").GetInt32() == 0 && rt.GetProperty("kind").GetString() == "auto", "保持：状態ファイルに結果と件数（固定語）");
        Check(NoLeak(l, File.ReadAllText(Path.Combine(l.Bk, BackupRunner.StatusFileName)), l.Err.ToString()) && l.Err.ToString().Length == 0, "保持：成功時は出力なし・状態にパスなし");
        // 7件未満（停止が続いた）の途中では何も消えない。
        var few = await NewAsync("ret-few");
        for (int i = 0; i < 5; i++) await few.Runner(RetBase.AddDays(i)).RunAsync(BackupKind.Auto);
        Check(Verified(few, "auto-").Length == 5, "保持：5件なら何も消さない");
    }

    // 手動は別枠で件数上限なし（作成から180日で期限切れ）。手動を何回取っても自動の7件は押し出されず、自動を取っても手動は減らない。
    static async Task RetManualSeparate()
    {
        var l = await NewAsync("ret-manual");
        var autos = new List<string>();
        for (int i = 0; i < 7; i++) autos.Add((await l.Runner(RetBase.AddDays(i)).RunAsync(BackupKind.Auto)).Name!);
        var manuals = new List<string>();
        for (int i = 0; i < 5; i++) manuals.Add((await l.Runner(RetBase.AddDays(10).AddMinutes(i)).RunAsync(BackupKind.Manual)).Name!);
        Check(Verified(l, "auto-").Order().SequenceEqual(autos.Order()), "保持：手動を5回取っても自動の7件は不変");
        Check(Verified(l, "manual-").Order().SequenceEqual(manuals.Order()), "保持：手動は件数で消えない（期限内の5件が全部残る）");
        var next = await l.Runner(RetBase.AddDays(20)).RunAsync(BackupKind.Auto);
        Check(Verified(l, "manual-").Length == 5 && Verified(l, "auto-").Length == 7 && !File.Exists(Path.Combine(l.Bk, autos[0], "verified.json")) && next.Succeeded, "保持：自動を足しても手動は減らず、自動は最古だけ消える");
        // 手動の整理は自動に触れない：期限切れの手動を消す回でも、古い自動（7件枠の中）は残る。
        var iso = await NewAsync("ret-manual-iso");
        var oldAuto = Fake(iso, BackupKind.Auto, RetBase.AddDays(-400));
        var oldManual = Fake(iso, BackupKind.Manual, RetBase.AddDays(-400));
        var m = await iso.Runner(RetBase).RunAsync(BackupKind.Manual);
        Check(m.Succeeded && !Directory.Exists(Path.Combine(iso.Bk, oldManual)) && File.Exists(Path.Combine(iso.Bk, oldAuto, "verified.json")), "保持：期限切れの手動だけを消し、古い自動には触れない");
        // 自動の整理は手動に触れない：古い手動が残っていても自動の回では消えない。
        var a = await iso.Runner(RetBase.AddDays(1)).RunAsync(BackupKind.Auto);
        Check(a.Succeeded && Verified(iso, "manual-").SequenceEqual(new[] { m.Name! }), "保持：自動の回は手動に触れない");
        // 自動は枠の設定（自動2）に従う。手動は日数の設定に従う。
        var small = await NewAsync("ret-small");
        for (int i = 0; i < 4; i++) await small.Runner2(RetBase.AddDays(i), keepAuto: 2, manualDays: 180).RunAsync(BackupKind.Auto);
        Check(Verified(small, "auto-").Length == 2, "保持：自動の枠の設定（2）に従う");
        var days = await NewAsync("ret-days");
        var d0 = Fake(days, BackupKind.Manual, RetBase.AddDays(-5)); var d1 = Fake(days, BackupKind.Manual, RetBase.AddDays(-1));
        var dr = await days.Runner2(RetBase, keepAuto: 7, manualDays: 3).RunAsync(BackupKind.Manual);
        Check(dr.Succeeded && !Directory.Exists(Path.Combine(days.Bk, d0)) && Directory.Exists(Path.Combine(days.Bk, d1)), "保持：手動の日数の設定（3日）に従う");
        await RetManualBoundary();
    }

    // 180日の境界（偽の時計）：179日は残し、181日は消す。ちょうど180日は「超えた」ではないので残す。最新の検証済みは期限後も残す。
    static async Task RetManualBoundary()
    {
        var l = await NewAsync("ret-boundary");
        var d179 = Fake(l, BackupKind.Manual, RetBase.AddDays(-179));
        var d180 = Fake(l, BackupKind.Manual, RetBase.AddDays(-180));
        var d180p = Fake(l, BackupKind.Manual, RetBase.AddDays(-180).AddMilliseconds(-1));
        var d181 = Fake(l, BackupKind.Manual, RetBase.AddDays(-181));
        var d300 = Fake(l, BackupKind.Manual, RetBase.AddDays(-300));
        var auto = Fake(l, BackupKind.Auto, RetBase.AddDays(-300));
        var pre = "pre-restore-20250101T000000000-" + new string('a', 32); Directory.CreateDirectory(Path.Combine(l.Bk, pre)); File.WriteAllText(Path.Combine(l.Bk, pre, "verified.json"), "{\"files\":[]}");
        var remnant = Fake(l, BackupKind.Manual, RetBase.AddDays(-400), verified: false);
        var r = await l.Runner(RetBase).RunAsync(BackupKind.Manual);
        bool Has(string n) => File.Exists(Path.Combine(l.Bk, n, "verified.json"));
        Check(r.Succeeded && Has(d179) && Has(d180) && Has(r.Name!), "保持：179日・ちょうど180日・今回分は残す");
        Check(!Directory.Exists(Path.Combine(l.Bk, d180p)) && !Directory.Exists(Path.Combine(l.Bk, d181)) && !Directory.Exists(Path.Combine(l.Bk, d300)), "保持：180日を超えた手動（180日と1ミリ秒・181日・300日）は消える");
        Check(Has(auto) && Directory.Exists(Path.Combine(l.Bk, pre)) && Directory.Exists(Path.Combine(l.Bk, remnant)), "保持：期限判定は自動・pre-restore・残骸に触れない");
        var rt = RetStatus(l).GetProperty("retention");
        Check(rt.GetProperty("kind").GetString() == "manual" && rt.GetProperty("result").GetString() == "ok" && rt.GetProperty("deleted").GetInt32() == 3, "保持：状態の retention は kind=manual・ok・削除3件");
        // 最新の検証済み1件は期限が過ぎても残す：今回分より前の唯一の古いコピーは、今回分があるので消える。今回分が最新なので全体で検証済みが0にならない。
        var only = await NewAsync("ret-only");
        var ancient = Fake(only, BackupKind.Manual, RetBase.AddDays(-500));
        var res = BackupRetention.Apply(only.Bk, ancient, BackupKind.Manual, 7, 180, RetBase);
        Check(res.Deleted == 0 && Has2(only, ancient), "保持：期限切れでも最新の検証済み（唯一のコピー）は消さない");
        // 時計の巻き戻り：同じ種類に今回より新しい時刻があれば、期限切れがあっても何も消さない。
        var rw = await NewAsync("ret-man-rewind");
        var oldM = Fake(rw, BackupKind.Manual, RetBase.AddDays(-400)); var futureM = Fake(rw, BackupKind.Manual, RetBase.AddDays(50));
        var rr = await rw.Runner(RetBase).RunAsync(BackupKind.Manual);
        Check(rr.Succeeded && Has2(rw, oldM) && Has2(rw, futureM) && Has2(rw, rr.Name!) && RetStatus(rw).GetProperty("retention").GetProperty("result").GetString() == "clock-rewind", "保持：手動も時計の巻き戻りでは何も消さない（clock-rewind）");
        // 期限切れの削除失敗は成功扱いにしない。
        var ff = await NewAsync("ret-man-fail");
        var oldF = Fake(ff, BackupKind.Manual, RetBase.AddDays(-400));
        var fr = ff.Runner(RetBase); fr.RetentionDeleteHook = _ => throw new IOException("x");
        var fo = await fr.RunAsync(BackupKind.Manual);
        Check(fo.Succeeded && Has2(ff, oldF) && RetStatus(ff).GetProperty("retention").GetProperty("result").GetString() == "delete-failed" && ff.Err.ToString() == "SEM_BACKUP_RETENTION_FAILED kind=manual stage=delete" + Environment.NewLine, "保持：手動の期限切れ削除に失敗したら delete-failed を固定語で残す");
    }
    static bool Has2(Layout l, string n) => File.Exists(Path.Combine(l.Bk, n, "verified.json"));

    // 残骸（verified.jsonなし・壊れたverified.json）は数えず消さない。形式外・通常ファイル・pre-restore・人のファイルにも触れない。
    static async Task RetRemnantsAndOddItems()
    {
        var l = await NewAsync("ret-remnant");
        var old = new List<string>();
        for (int i = 0; i < 7; i++) old.Add(Fake(l, BackupKind.Auto, RetBase.AddDays(i)));
        var remnant = Fake(l, BackupKind.Auto, RetBase.AddDays(-5), verified: false); // 最古の残骸
        var remnantNew = Fake(l, BackupKind.Auto, RetBase.AddDays(2).AddHours(1), verified: false); // 検証済みの間の残骸
        var brokenJson = Fake(l, BackupKind.Auto, RetBase.AddDays(-4), verified: false); File.WriteAllText(Path.Combine(l.Bk, brokenJson, "verified.json"), "{not json");
        var noFiles = Fake(l, BackupKind.Auto, RetBase.AddDays(-3), verified: false); File.WriteAllText(Path.Combine(l.Bk, noFiles, "verified.json"), "{\"schema\":1}");
        var emptyMarker = Fake(l, BackupKind.Auto, RetBase.AddDays(-2), verified: false); File.WriteAllText(Path.Combine(l.Bk, emptyMarker, "verified.json"), "");
        var preRestore = "pre-restore-20261201T000000000-" + new string('a', 32); Directory.CreateDirectory(Path.Combine(l.Bk, preRestore)); File.WriteAllText(Path.Combine(l.Bk, preRestore, "verified.json"), "{\"files\":[]}");
        var oddDir = "auto-synthetic-odd"; Directory.CreateDirectory(Path.Combine(l.Bk, oddDir));
        var upper = "auto-20261201-20261201T000000000-" + new string('A', 32); Directory.CreateDirectory(Path.Combine(l.Bk, upper)); File.WriteAllText(Path.Combine(l.Bk, upper, "verified.json"), "{\"files\":[]}");
        var human = Path.Combine(l.Bk, "human-note.txt"); File.WriteAllText(human, "h");
        var fileNamed = Path.Combine(l.Bk, BackupNames.Create(BackupKind.Auto, RetBase.AddDays(-9))); File.WriteAllText(fileNamed, "f"); // 形式一致の通常ファイル
        var r = await l.Runner(RetBase.AddDays(10)).RunAsync(BackupKind.Auto);
        var verified = Verified(l, "auto-").Where(n => BackupNames.Auto.IsMatch(n)).Order().ToArray();
        Check(r.Succeeded && verified.Length == 7 && !verified.Contains(old[0]) && verified.Contains(old[1]) && verified.Contains(r.Name!), "保持：残骸を数えず、検証済みの新しい7件を残す");
        Check(new[] { remnant, remnantNew, brokenJson, noFiles, emptyMarker }.All(n => Directory.Exists(Path.Combine(l.Bk, n))), "保持：残骸（verified.jsonなし・壊れ・files欠落・空）は消さない");
        Check(Directory.Exists(Path.Combine(l.Bk, preRestore)) && File.Exists(Path.Combine(l.Bk, preRestore, "verified.json")) && Directory.Exists(Path.Combine(l.Bk, oddDir)) && Directory.Exists(Path.Combine(l.Bk, upper)) && File.Exists(human) && File.Exists(fileNamed), "保持：pre-restore・形式外・通常ファイル・人のファイルに触れない");
        Check(RetStatus(l).GetProperty("remnants").GetInt32() == 5 && RetStatus(l).GetProperty("retention").GetProperty("deleted").GetInt32() == 1, "保持：残骸件数は状態に残り、削除は検証済みの最古1件だけ");
        // 検証に失敗した今回の実行は何も消さない（7.2-1）。
        var failing = await NewAsync("ret-failed-run");
        for (int i = 0; i < 7; i++) Fake(failing, BackupKind.Auto, RetBase.AddDays(i));
        var fr = failing.Runner(RetBase.AddDays(10)); fr.StageHook = s => s == "verify" ? throw new IOException("x") : Task.CompletedTask;
        var before = Verified(failing, "auto-");
        var bad = await fr.RunAsync(BackupKind.Auto);
        Check(!bad.Succeeded && Verified(failing, "auto-").SequenceEqual(before) && Unverified(failing).Length == 1, "保持：作成・検証に失敗した回は何も消さない");
        Check(!RetStatus(failing).TryGetProperty("retention", out var none) || none.ValueKind == JsonValueKind.Null, "保持：失敗した回は保持の記録を書かない");
    }

    // リンク：リンクのディレクトリ・リンクを含むコピー・verified.jsonがリンクのコピーには触れず、リンク先も辿らない。
    static async Task RetLinks()
    {
        var l = await NewAsync("ret-link");
        var outside = Path.Combine(l.Dir, "outside"); Directory.CreateDirectory(outside); File.WriteAllText(Path.Combine(outside, "keep.txt"), "k");
        File.WriteAllText(Path.Combine(outside, "verified.json"), "{\"files\":[]}");
        var oldest = Fake(l, BackupKind.Auto, RetBase.AddDays(-20)); // 内部にリンクを含む検証済み
        Directory.CreateSymbolicLink(Path.Combine(l.Bk, oldest, "inner"), outside);
        var linkName = BackupNames.Create(BackupKind.Auto, RetBase.AddDays(-19)); Directory.CreateSymbolicLink(Path.Combine(l.Bk, linkName), outside); // 保存先直下のリンク
        var markerLink = Fake(l, BackupKind.Auto, RetBase.AddDays(-18), verified: false); Directory.CreateSymbolicLink(Path.Combine(l.Bk, markerLink, "verified.json"), Path.Combine(outside, "verified.json")); // 印がリンク
        var normal = new List<string>();
        for (int i = 0; i < 7; i++) normal.Add(Fake(l, BackupKind.Auto, RetBase.AddDays(i)));
        var outsideTree = Tree(outside);
        var r = await l.Runner(RetBase.AddDays(10)).RunAsync(BackupKind.Auto);
        Check(r.Succeeded && Directory.Exists(Path.Combine(l.Bk, oldest)) && new DirectoryInfo(Path.Combine(l.Bk, oldest, "inner")).LinkTarget is not null, "保持：リンクを含む検証済みコピーは超過でも消さない");
        Check(new DirectoryInfo(Path.Combine(l.Bk, linkName)).LinkTarget is not null && new FileInfo(Path.Combine(l.Bk, markerLink, "verified.json")).LinkTarget is not null && Directory.Exists(Path.Combine(l.Bk, markerLink)), "保持：直下のリンク・印がリンクのコピーに触れない");
        Check(Tree(outside) == outsideTree && File.Exists(Path.Combine(outside, "verified.json")), "保持：リンク先を辿って消さない（保存先の外は不変）");
        Check(!Directory.Exists(Path.Combine(l.Bk, normal[0])) && Verified(l, "auto-").Length >= 7, "保持：通常のコピーの超過分は消える");
        Check(RetStatus(l).GetProperty("retention").GetProperty("skipped").GetInt32() >= 1, "保持：触れなかった件数を状態に残す");
        // 超過のうち1件の削除が失敗しても、残りの整理は続ける。
        var sw = await NewAsync("ret-swap");
        var victims = new List<string>(); for (int i = 0; i < 9; i++) victims.Add(Fake(sw, BackupKind.Auto, RetBase.AddDays(i)));
        var target = Path.Combine(sw.Dir, "target"); Directory.CreateDirectory(target); File.WriteAllText(Path.Combine(target, "keep.txt"), "k");
        var result = BackupRetention.Apply(sw.Bk, victims[8], BackupKind.Auto, 7, 180, RetBase.AddDays(30), n => { if (n == victims[0]) throw new IOException("x"); });
        Check(result.Result == "delete-failed" && result.Failed == 1 && result.Deleted == 1 && !Directory.Exists(Path.Combine(sw.Bk, victims[1])) && Directory.Exists(Path.Combine(sw.Bk, victims[0])) && File.Exists(Path.Combine(target, "keep.txt")), "保持：削除直前の失敗は検証済みを残して失敗を数える（他の超過分は続けて整理）");
    }

    // 並行実行：backup.lockで直列化される。同時に取っても保持は壊れず、残骸も出ない。
    static async Task RetConcurrent()
    {
        var l = await NewAsync("ret-concurrent"); var succeeded = 0;
        for (int round = 0; round < 3; round++) {
            var tasks = Enumerable.Range(0, 6).Select(i => Task.Run(() => l.Runner(RetBase.AddDays(round * 10).AddMinutes(i)).RunAsync(BackupKind.Manual))).ToArray();
            var results = await Task.WhenAll(tasks);
            Check(results.All(r => r.Succeeded || r.Stage == "busy") && results.Any(r => r.Succeeded), "保持：並行実行は成功かbusyだけ（round " + round + "）");
            succeeded += results.Count(r => r.Succeeded);
            Check(Verified(l, "manual-").Length == succeeded && Unverified(l).Length == 0, "保持：並行実行のあとも手動は成功した数だけ残る（180日以内）・残骸なし（round " + round + "）");
        }
        // 整理はlockを保持したまま行う：整理（削除）の最中に入った別の実行はbusyになる。
        for (int i = 0; i < 9; i++) Fake(l, BackupKind.Auto, RetBase.AddDays(-30 + i));
        var mid = new TaskCompletionSource(); var go = new TaskCompletionSource();
        var holder = l.Runner(RetBase.AddDays(40)); holder.RetentionDeleteHook = _ => { mid.TrySetResult(); go.Task.Wait(); };
        var running = Task.Run(() => holder.RunAsync(BackupKind.Auto)); await mid.Task;
        var during = await l.Runner(RetBase.AddDays(41)).RunAsync(BackupKind.Manual);
        Check(during.Stage == "busy" && !during.Succeeded, "保持：整理の最中に入った別の実行はbusy");
        go.SetResult(); var finished = await running;
        Check(finished.Succeeded && Verified(l, "auto-").Length == 7, "保持：整理は最後まで終わり自動は7件");
    }

    // 最新の検証済みは消さない：枠を0にしても1件は残る。時計が巻き戻っても今回分を消さない。
    static async Task RetLatestProtected()
    {
        var l = await NewAsync("ret-latest");
        var aOld = Fake(l, BackupKind.Auto, RetBase.AddDays(1)); var aMid = Fake(l, BackupKind.Auto, RetBase.AddDays(2)); var aNew = Fake(l, BackupKind.Auto, RetBase.AddDays(3));
        var zero = await l.Runner2(RetBase.AddDays(4), keepAuto: 0, manualDays: 0).RunAsync(BackupKind.Auto);
        Check(zero.Succeeded && Verified(l, "auto-").SequenceEqual(new[] { zero.Name! }) && Directory.Exists(Path.Combine(l.Bk, zero.Name!)), "保持：枠を0にしても最新の検証済み1件は消さない");
        var manual = await l.Runner2(RetBase.AddDays(5), keepAuto: -3, manualDays: 0).RunAsync(BackupKind.Manual);
        Check(manual.Succeeded && Verified(l, "manual-").Length == 1, "保持：手動も最新1件は必ず残す");

        var rw = await NewAsync("ret-rewind");
        var names = new List<string>(); for (int i = 0; i < 7; i++) names.Add(Fake(rw, BackupKind.Auto, RetBase.AddDays(10 + i)));
        var rewound = await rw.Runner(RetBase.AddDays(1)).RunAsync(BackupKind.Auto); // 時計が過去へ戻った
        Check(rewound.Succeeded && Verified(rw, "auto-").Length == 8 && Directory.Exists(Path.Combine(rw.Bk, rewound.Name!)) && names.All(n => Directory.Exists(Path.Combine(rw.Bk, n))), "保持：時計の巻き戻りでは整理せず、今回分も消さない");
        Check(RetStatus(rw).GetProperty("retention").GetProperty("result").GetString() == "clock-rewind" && RetStatus(rw).GetProperty("retention").GetProperty("deleted").GetInt32() == 0, "保持：巻き戻りは状態に固定語で残す");
        // 今回が検証済みでなければ（呼び出しの誤り）何も消さない。
        var nv = await NewAsync("ret-notverified");
        for (int i = 0; i < 9; i++) Fake(nv, BackupKind.Auto, RetBase.AddDays(i));
        var ghost = Fake(nv, BackupKind.Auto, RetBase.AddDays(20), verified: false);
        var res = BackupRetention.Apply(nv.Bk, ghost, BackupKind.Auto, 7, 180, RetBase.AddDays(30));
        Check(res.Deleted == 0 && Verified(nv, "auto-").Length == 9, "保持：今回分が検証済みでなければ何も消さない");
    }

    // 削除失敗：成功扱いにせず、状態ファイルへ固定語で残し、標準エラーは固定語1行。作成の成功は取り消さない。次回に回す。
    static async Task RetFailures()
    {
        var l = await NewAsync("ret-fail");
        var olds = new List<string>(); for (int i = 0; i < 7; i++) olds.Add(Fake(l, BackupKind.Auto, RetBase.AddDays(i)));
        var runner = l.Runner(RetBase.AddDays(10));
        runner.RetentionDeleteHook = n => throw new IOException("path " + l.Dir + " " + Sentinel + " <key>secret</key>");
        var r = await runner.RunAsync(BackupKind.Auto);
        Check(r.Succeeded && r.Stage == "ok" && File.Exists(Path.Combine(l.Bk, r.Name!, "verified.json")), "保持：削除に失敗しても今回の作成の成功は取り消さない");
        Check(Directory.Exists(Path.Combine(l.Bk, olds[0])) && File.Exists(Path.Combine(l.Bk, olds[0], "verified.json")), "保持：削除に失敗した検証済みは元のまま残る");
        var rt = RetStatus(l).GetProperty("retention");
        Check(rt.GetProperty("result").GetString() == "delete-failed" && rt.GetProperty("failed").GetInt32() == 1 && rt.GetProperty("deleted").GetInt32() == 0, "保持：削除失敗を状態ファイルへ固定語で残す（成功扱いにしない）");
        Check(l.Err.ToString() == "SEM_BACKUP_RETENTION_FAILED kind=auto stage=delete" + Environment.NewLine, "保持：削除失敗の標準エラーは固定語1行");
        Check(NoLeak(l, l.Err.ToString(), File.ReadAllText(Path.Combine(l.Bk, BackupRunner.StatusFileName))), "保持：削除失敗の出力・状態にパス・本文・秘密がない");
        Check(RetStatus(l).GetProperty("consecutiveFailures").GetInt32() == 0 && RetStatus(l).GetProperty("lastAuto").GetProperty("result").GetString() == "ok", "保持：削除失敗はバックアップの連続失敗に数えない");
        // 次回：回復していれば前回の持ち越し分もあわせて消える。
        l.Err.GetStringBuilder().Clear();
        var again = await l.Runner(RetBase.AddDays(11)).RunAsync(BackupKind.Auto);
        Check(again.Succeeded && Verified(l, "auto-").Length == 7 && !Directory.Exists(Path.Combine(l.Bk, olds[0])) && l.Err.ToString().Length == 0 && RetStatus(l).GetProperty("retention").GetProperty("result").GetString() == "ok", "保持：次回に持ち越した超過分も消え、状態が ok へ戻る");
        // 保存先が壊れて列挙できない場合（保存先の実体確認で拒否）は消さずscan-failed。
        var blocked = BackupRetention.Apply(Path.Combine(l.Dir, "no-such-dir"), "auto-x", BackupKind.Auto, 7, 180, RetBase.AddDays(30));
        Check(blocked.Result == "scan-failed" && blocked.Deleted == 0, "保持：保存先を列挙できなければ何も消さず scan-failed");
    }

    // ---- 適用前バックアップ（pre-migrate-*）の保持：検証後に新しい3件を残す（更新の流れの見直し 3.1） ----------------------------

    static string FakeNamed(Layout l, string name, bool verified = true)
    {
        var dir = Path.Combine(l.Bk, name); Directory.CreateDirectory(dir, Dir700); File.WriteAllText(Path.Combine(dir, "database.sqlite"), name);
        if (verified) File.WriteAllText(Path.Combine(dir, "verified.json"), "{\"files\":[]}");
        return name;
    }
    static string Pre(Layout l, int day, bool verified = true) => FakeNamed(l, BackupNames.CreatePreMigrate(RetBase.AddDays(day)), verified);
    static bool Has(Layout l, string name) => Directory.Exists(Path.Combine(l.Bk, name));
    // リンクを辿らずに、保存先の1項目の実体と中身を表す。
    static string Item(Layout l, string name)
    {
        var path = Path.Combine(l.Bk, name);
        if (new DirectoryInfo(path).LinkTarget is { } target) return "link:" + target;
        if (File.Exists(path)) return "file:" + Hash(path);
        return Directory.Exists(path) ? "dir:" + Tree(path) : "gone";
    }

    static async Task RetPreMigrate()
    {
        // KeepNewestThree
        var l = await NewAsync("ret-pre");
        var olds = new List<string>(); for (int i = 0; i < 5; i++) olds.Add(Pre(l, i));
        var newest = Pre(l, 10);
        var r = BackupRetention.ApplyPreMigrate(l.Bk, newest, BackupRunner.PreMigrateKeep);
        Check(BackupRunner.PreMigrateKeep == 3 && r is { Result: "ok", Deleted: 3, Failed: 0, Skipped: 0 }, "KeepNewestThree：3件削除して ok");
        Check(Snapshots(l).SequenceEqual(new[] { olds[3], olds[4], newest }.Order(StringComparer.Ordinal)), "KeepNewestThree：今回を含む新しい3件だけが残る");

        // OthersUntouched：対象外は、古くても新しくても（時刻の枠を取らず）件数も中身も変わらない。
        var o = await NewAsync("ret-pre-others");
        var mine = new List<string>(); for (int i = 0; i < 4; i++) mine.Add(Pre(o, i * 2));
        var now = Pre(o, 20);
        var others = new List<string>();
        foreach (var day in new[] { -30, 3, 5, 40 }) {
            others.Add(FakeNamed(o, BackupNames.Create(BackupKind.Auto, RetBase.AddDays(day))));
            others.Add(FakeNamed(o, BackupNames.Create(BackupKind.Manual, RetBase.AddDays(day))));
            others.Add(FakeNamed(o, BackupNames.CreatePreRestore(RetBase.AddDays(day))));
        }
        var shaped = BackupNames.CreatePreMigrate(RetBase.AddDays(41));
        others.Add(FakeNamed(o, "pre-migrate-x"));
        others.Add(FakeNamed(o, shaped + "-old"));
        others.Add(FakeNamed(o, "PRE-MIGRATE-" + shaped[12..]));
        others.Add(Pre(o, -20, verified: false)); others.Add(Pre(o, 1, verified: false)); others.Add(Pre(o, 30, verified: false));
        var broken = Pre(o, -19, verified: false); File.WriteAllText(Path.Combine(o.Bk, broken, "verified.json"), "{not json"); others.Add(broken);
        var noFiles = Pre(o, -18, verified: false); File.WriteAllText(Path.Combine(o.Bk, noFiles, "verified.json"), "{\"schema\":1}"); others.Add(noFiles);
        var outside = Path.Combine(o.Dir, "outside"); Directory.CreateDirectory(outside); File.WriteAllText(Path.Combine(outside, "verified.json"), "{\"files\":[]}"); File.WriteAllText(Path.Combine(outside, "keep.txt"), "k");
        var markerLink = Pre(o, -17, verified: false); File.CreateSymbolicLink(Path.Combine(o.Bk, markerLink, "verified.json"), Path.Combine(outside, "verified.json")); others.Add(markerLink);
        foreach (var day in new[] { -10, 7, 50 }) {
            var link = BackupNames.CreatePreMigrate(RetBase.AddDays(day)); Directory.CreateSymbolicLink(Path.Combine(o.Bk, link), outside); others.Add(link);
        }
        var file = BackupNames.CreatePreMigrate(RetBase.AddDays(8)); File.WriteAllText(Path.Combine(o.Bk, file), "f"); others.Add(file);
        var before = others.Select(n => Item(o, n)).ToArray(); var outsideTree = Tree(outside);
        r = BackupRetention.ApplyPreMigrate(o.Bk, now, 3);
        Check(r is { Result: "ok", Deleted: 2, Failed: 0, Skipped: 0 }, "OthersUntouched：数えるのは検証済みの pre-migrate-* の実ディレクトリだけ");
        Check(!Has(o, mine[0]) && !Has(o, mine[1]) && Has(o, mine[2]) && Has(o, mine[3]) && Has(o, now), "OthersUntouched：対象の新しい3件が残る");
        Check(others.Select(n => Item(o, n)).SequenceEqual(before) && Tree(outside) == outsideTree, "OthersUntouched：auto・manual・pre-restore・形式外・未検証・通常ファイル・リンクは不変");

        // UnverifiedNewDeletesNothing
        var u = await NewAsync("ret-pre-unverified");
        for (int i = 0; i < 5; i++) Pre(u, i);
        var ghost = Pre(u, 10, verified: false); var all = Snapshots(u);
        foreach (var name in new[] { ghost, BackupNames.CreatePreMigrate(RetBase.AddDays(11)), FakeNamed(u, BackupNames.Create(BackupKind.Manual, RetBase.AddDays(12))) }) {
            r = BackupRetention.ApplyPreMigrate(u.Bk, name, 3);
            Check(r is { Result: "ok", Deleted: 0, Failed: 0 } && all.All(n => Has(u, n)), "UnverifiedNewDeletesNothing：今回分が検証済みの pre-migrate-* でなければ何も消さない");
        }

        // ClockRewind
        var c = await NewAsync("ret-pre-rewind");
        for (int i = 0; i < 5; i++) Pre(c, 10 + i);
        var past = Pre(c, 1); all = Snapshots(c);
        r = BackupRetention.ApplyPreMigrate(c.Bk, past, 3);
        Check(r is { Result: "clock-rewind", Deleted: 0, Failed: 0 } && Snapshots(c).SequenceEqual(all), "ClockRewind：今回より新しい時刻があれば何も消さない");

        // 同じ時刻で名前順が後ろの3件があっても、枠を0にしても、今回分は消さない。
        var t = await NewAsync("ret-pre-tie");
        var stamp = "pre-migrate-20261210T000000000-";
        var same = FakeNamed(t, stamp + new string('0', 32));
        foreach (var ch in "def") FakeNamed(t, stamp + new string(ch, 32));
        r = BackupRetention.ApplyPreMigrate(t.Bk, same, 3);
        Check(r is { Result: "ok", Failed: 0 } && Has(t, same), "同じ時刻でも今回分は消さない");
        var z = await NewAsync("ret-pre-zero");
        Pre(z, 0); var latest = Pre(z, 1);
        r = BackupRetention.ApplyPreMigrate(z.Bk, latest, 0);
        Check(r.Deleted == 1 && Snapshots(z).SequenceEqual(new[] { latest }), "枠を0にしても今回分は残る");

        // DeleteFailureContinues
        var d = await NewAsync("ret-pre-fail");
        olds.Clear(); for (int i = 0; i < 5; i++) olds.Add(Pre(d, i));
        newest = Pre(d, 10); var calls = 0;
        r = BackupRetention.ApplyPreMigrate(d.Bk, newest, 3, _ => { if (++calls == 1) throw new IOException("x"); });
        Check(r is { Result: "delete-failed", Failed: 1, Deleted: 2 } && Has(d, olds[2]) && File.Exists(Path.Combine(d.Bk, olds[2], "verified.json")) && !Has(d, olds[1]) && !Has(d, olds[0]), "DeleteFailureContinues：1件目の失敗は残し、他は削除する");

        // LinkInside
        var n = await NewAsync("ret-pre-inner");
        var linked = Pre(n, 0); var target = Path.Combine(n.Dir, "target"); Directory.CreateDirectory(target); File.WriteAllText(Path.Combine(target, "keep.txt"), "k");
        Directory.CreateDirectory(Path.Combine(n.Bk, linked, "keys")); Directory.CreateSymbolicLink(Path.Combine(n.Bk, linked, "keys", "inner"), target);
        for (int i = 1; i < 4; i++) Pre(n, i);
        newest = Pre(n, 10); var kept = Item(n, linked);
        r = BackupRetention.ApplyPreMigrate(n.Bk, newest, 3);
        Check(r is { Result: "ok", Deleted: 1, Skipped: 1, Failed: 0 } && Item(n, linked) == kept && File.Exists(Path.Combine(target, "keep.txt")), "LinkInside：中にリンクを含む古いコピーは残す");

        // 一覧を作った後にリンクへ差し替わっても、削除の直前の確認で辿らない。
        var s = await NewAsync("ret-pre-swapped");
        olds.Clear(); for (int i = 0; i < 5; i++) olds.Add(Pre(s, i));
        newest = Pre(s, 10);
        outside = Path.Combine(s.Dir, "outside"); Directory.CreateDirectory(outside); File.WriteAllText(Path.Combine(outside, "verified.json"), "{\"files\":[]}"); File.WriteAllText(Path.Combine(outside, "keep.txt"), "k");
        outsideTree = Tree(outside); var swapped = false;
        r = BackupRetention.ApplyPreMigrate(s.Bk, newest, 3, name => {
            if (swapped) return;
            swapped = true; var victim = name == olds[1] ? olds[0] : olds[1];
            Directory.Delete(Path.Combine(s.Bk, victim), true); Directory.CreateSymbolicLink(Path.Combine(s.Bk, victim), outside);
        });
        Check(swapped && r.Deleted == 2 && r.Failed + r.Skipped == 1 && Tree(outside) == outsideTree && new DirectoryInfo(Path.Combine(s.Bk, olds[1])).LinkTarget is not null, "差し替わったリンクは辿らず残す");

        // 保存先がリンクなら列挙も削除もしない。
        var k = await NewAsync("ret-pre-rootlink");
        for (int i = 0; i < 4; i++) Pre(k, i);
        newest = Pre(k, 10); all = Snapshots(k);
        var alias = Path.Combine(k.Dir, "alias"); Directory.CreateSymbolicLink(alias, k.Bk);
        r = BackupRetention.ApplyPreMigrate(alias, newest, 3);
        Check(r is { Result: "scan-failed", Deleted: 0 } && Snapshots(k).SequenceEqual(all), "保存先がリンクなら scan-failed で何も消さない");

        await RetPreMigrateCreate();
    }

    // 作成（CreatePreMigrateAsync）：検証できた後にだけ整理する。整理の失敗は作成の成功を取り消さない。
    static async Task RetPreMigrateCreate()
    {
        foreach (var stage in new[] { "copy", "verify", "mark" }) {
            var f = await NewAsync("ret-pre-create-" + stage);
            for (int i = 0; i < 5; i++) Pre(f, i);
            var verifiedBefore = Verified(f, "pre-migrate-");
            var failing = f.Runner(RetBase.AddDays(10)); failing.StageHook = s => s == stage ? throw new IOException("x") : Task.CompletedTask;
            var deletes = 0; failing.RetentionDeleteHook = _ => deletes++;
            var bad = await failing.CreatePreMigrateAsync(f.Bk, CancellationToken.None);
            Check(!bad.Outcome.Succeeded && bad.Outcome.Stage == stage && bad.Retention is null && deletes == 0 && Verified(f, "pre-migrate-").SequenceEqual(verifiedBefore), "適用前バックアップの " + stage + " が失敗すれば何も消さない");
        }
        var l = await NewAsync("ret-pre-create");
        var olds = new List<string>(); for (int i = 0; i < 5; i++) olds.Add(Pre(l, i));
        var made = await l.Runner(RetBase.AddDays(10)).CreatePreMigrateAsync(l.Bk, CancellationToken.None);
        Check(made.Outcome.Succeeded && made.Retention is { Result: "ok", Deleted: 3 } && Verified(l, "pre-migrate-").Order(StringComparer.Ordinal).SequenceEqual(new[] { olds[3], olds[4], made.Outcome.Name! }.Order(StringComparer.Ordinal)), "適用前バックアップ：件数で保留せず、作成・検証の後に新しい3件を残す");
        var runner = l.Runner(RetBase.AddDays(11)); runner.RetentionDeleteHook = _ => throw new IOException("x");
        var kept = await runner.CreatePreMigrateAsync(l.Bk, CancellationToken.None);
        Check(kept.Outcome.Succeeded && kept.Retention is { Result: "delete-failed", Failed: 1 }, "適用前バックアップ：削除の失敗は作成の成功を取り消さない");
        runner = l.Runner(RetBase.AddDays(12)); runner.RetentionDeleteHook = _ => throw new NotSupportedException("x");
        kept = await runner.CreatePreMigrateAsync(l.Bk, CancellationToken.None);
        Check(kept.Outcome.Succeeded && kept.Retention is { Result: "scan-failed" }, "適用前バックアップ：保持の想定外の例外も作成の成功を取り消さない");
    }
}
