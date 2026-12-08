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

    // 手動は別枠（新しい3件）。手動を何回取っても自動の7件は押し出されず、自動を取っても手動は減らない。
    static async Task RetManualSeparate()
    {
        var l = await NewAsync("ret-manual");
        var autos = new List<string>();
        for (int i = 0; i < 7; i++) autos.Add((await l.Runner(RetBase.AddDays(i)).RunAsync(BackupKind.Auto)).Name!);
        var manuals = new List<string>();
        for (int i = 0; i < 5; i++) manuals.Add((await l.Runner(RetBase.AddDays(10).AddMinutes(i)).RunAsync(BackupKind.Manual)).Name!);
        Check(Verified(l, "auto-").Order().SequenceEqual(autos.Order()), "保持：手動を5回取っても自動の7件は不変");
        Check(Verified(l, "manual-").Order().SequenceEqual(manuals.Skip(2).Order()), "保持：手動は新しい3件だけ残す");
        var next = await l.Runner(RetBase.AddDays(20)).RunAsync(BackupKind.Auto);
        Check(Verified(l, "manual-").Length == 3 && Verified(l, "auto-").Length == 7 && !File.Exists(Path.Combine(l.Bk, autos[0], "verified.json")) && next.Succeeded, "保持：自動を足しても手動は減らず、自動は最古だけ消える");
        // 設定した枠（KeepManual／KeepAuto）に従う。
        var small = await NewAsync("ret-small");
        for (int i = 0; i < 4; i++) await small.Runner2(RetBase.AddDays(i), keepAuto: 2, keepManual: 1).RunAsync(BackupKind.Auto);
        for (int i = 0; i < 3; i++) await small.Runner2(RetBase.AddDays(i), keepAuto: 2, keepManual: 1).RunAsync(BackupKind.Manual);
        Check(Verified(small, "auto-").Length == 2 && Verified(small, "manual-").Length == 1, "保持：枠の設定（自動2・手動1）に従う");
    }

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
        var result = BackupRetention.Apply(sw.Bk, victims[8], BackupKind.Auto, 7, 3, n => { if (n == victims[0]) throw new IOException("x"); });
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
            Check(Verified(l, "manual-").Length == Math.Min(3, succeeded) && Unverified(l).Length == 0, "保持：並行実行のあとも手動は成功数と3の小さい方・残骸なし（round " + round + "）");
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
        var zero = await l.Runner2(RetBase.AddDays(4), keepAuto: 0, keepManual: 0).RunAsync(BackupKind.Auto);
        Check(zero.Succeeded && Verified(l, "auto-").SequenceEqual(new[] { zero.Name! }) && Directory.Exists(Path.Combine(l.Bk, zero.Name!)), "保持：枠を0にしても最新の検証済み1件は消さない");
        var manual = await l.Runner2(RetBase.AddDays(5), keepAuto: -3, keepManual: 0).RunAsync(BackupKind.Manual);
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
        var res = BackupRetention.Apply(nv.Bk, ghost, BackupKind.Auto, 7, 3);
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
        var blocked = BackupRetention.Apply(Path.Combine(l.Dir, "no-such-dir"), "auto-x", BackupKind.Auto, 7, 3);
        Check(blocked.Result == "scan-failed" && blocked.Deleted == 0, "保持：保存先を列挙できなければ何も消さず scan-failed");
    }
}
