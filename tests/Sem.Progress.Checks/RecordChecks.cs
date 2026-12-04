using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using static Checks;
using static Seeds;

/// <summary>当日進行の記録API（POST /api/ui/events/{id}/progress/records。WP20 PR②）の補助。</summary>
static class RecordSeeds
{
    internal static string RPath(string e) => $"/api/ui/events/{e}/progress/records";
    internal static string Op() => Guid.NewGuid().ToString("D");
    internal static string Pid(string e, string part) => part == "opening" ? part : e + ":" + part;

    internal static Task<Resp> Rec(Client c, string e, string part, string point, long expected, string? op = null) =>
        c.Post(RPath(e), new Dictionary<string, object?> { ["operationId"] = op ?? Op(), ["expectedVersion"] = expected, ["partId"] = Pid(e, part), ["point"] = point });
    internal static Task<Resp> Raw(Client c, string e, string json) => c.Send(HttpMethod.Post, RPath(e), json);
    internal static string Code(Resp r) => r.Json().GetProperty("code").GetString()!;
    /// <summary>応答の marks を「partId|point|at」の並びにする。</summary>
    internal static string[] Marks(Resp r) => r.Json().GetProperty("marks").EnumerateArray().Select(m => m.GetProperty("partId").GetString() + "|" + m.GetProperty("point").GetString() + "|" + m.GetProperty("at").GetString()).ToArray();
    internal static string Mk(string e, string part, string point, string at) => Pid(e, part) + "|" + point + "|" + at;

    internal static async Task<(long Version, int Marks, int Ops, int Audits, int States)> Counts(Harness h, string e) => await h.Db(async d =>
        ((await d.EventProgressStates.AsNoTracking().Where(x => x.EventId == e).Select(x => (long?)x.RowVersion).SingleOrDefaultAsync()) ?? 0,
         await d.ProgressMarks.CountAsync(x => x.EventId == e), await d.ProgressOperations.CountAsync(x => x.EventId == e),
         await d.Audits.CountAsync(x => x.Action == "ProgressRecorded" && x.EntityId == e), await d.EventProgressStates.CountAsync(x => x.EventId == e)));

    /// <summary>DBファイル（とWAL）のバイト列に文字列がないこと。</summary>
    internal static bool InBytes(Harness h, string text)
    {
        SqliteConnection.ClearAllPools();
        var needle = Encoding.UTF8.GetBytes(text);
        foreach (var path in new[] { h.DbPath, h.DbPath + "-wal" })
        {
            if (!File.Exists(path)) continue;
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var ms = new MemoryStream(); f.CopyTo(ms);
            if (ms.ToArray().AsSpan().IndexOf(needle) >= 0) return true;
        }
        return false;
    }
}

/// <summary>
/// 当日進行の記録API（WP20 PR②）の検査。実HTTP経路・合成DB・偽の時計。
/// 権限（同一404）・入力境界（時刻項目は400 body）・初回の当初計画の凍結と版1・連鎖（終了＋次の開始が同一時刻・最後は1点・準備0の同時記録）・
/// 各409（notEventDay／versionChanged／stateChanged／timeReversed）・冪等・日付跨ぎ・予定超過でも自動生成しない・422・強制失敗の全体巻戻し・内容の非漏えいを確かめる。
/// </summary>
static class RecordChecks
{
    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var adm = await h.SeedUser("radm", "合成 全体管理者", admin: true); var mgr = await h.SeedUser("rmgr", "合成 担当管理者"); var mgr2 = await h.SeedUser("rmgr2", "合成 別の担当管理者");
        var np = await h.SeedUser("rnp", "合成 非管理者");
        const string E1 = "pr-1", E2 = "pr-2", E3 = "pr-3", E4 = "pr-4", E5 = "pr-5", E6 = "pr-6", E7 = "pr-7", E8 = "pr-8", EOther = "pr-o";
        foreach (var id in new[] { E1, E2, E3, E4, E5, E6, E7, E8 }) await SeedEvent(h, id, admins: [mgr]);
        await SeedEvent(h, EOther, admins: [mgr2]);
        const string T0 = "2026-10-26T00:00:00.000Z";
        h.Clock.Now = At(T0);
        var anon = h.NewClient();
        var cadm = await Who(h, adm, T0); var cmgr = await Who(h, mgr, T0); var cmgr2 = await Who(h, mgr2, T0); var cnp = await Who(h, np, T0);
        var logs0 = h.Logs.Lines.Count;
        var others = new List<string>();

        // ---- 認証・権限 --------------------------------------------------------------------------------------------------
        var a401 = await RecordSeeds.Rec(anon, E1, "opening", "Start", 0);
        Check(a401.Code == 401 && NoStore(a401), "未認証は401・no-store");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{adm.Id}"); limited.ResetCsrf();
            Check((await RecordSeeds.Rec(limited, E1, "opening", "Start", 0)).Code == 403, "限定Cookie(" + kind + ")は管理者本人でも403");
        }
        var dis = await h.SeedUser("rdis", admin: true); var (cd, _) = await h.Login(dis);
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false; await d.SaveChangesAsync(); });
        Check((await RecordSeeds.Rec(cd, E1, "opening", "Start", 0)).Code == 401, "停止中のユーザーは401");
        var before = await State(h);
        var n1 = await RecordSeeds.Rec(cnp, E1, "opening", "Start", 0); var n2 = await RecordSeeds.Rec(cmgr2, E1, "opening", "Start", 0); var n3 = await RecordSeeds.Rec(cadm, "nonexistent", "opening", "Start", 0);
        var n4 = await RecordSeeds.Raw(cnp, E1, "{\"bad\":1}"); // 入力検査より先に権限（形式不正でも非管理者は404）
        Check(new[] { n1, n2, n3, n4 }.All(x => x.Code == 404 && NoStore(x) && x.Body == n1.Body && x.Headers == n1.Headers) && before == await State(h), "非管理者・非担当・不明は同じ404（入力検査より先）・何も書かない");
        others.AddRange([n1.Body, a401.Body]);

        // ---- 入力境界（時刻項目は受け付けない） ----------------------------------------------------------------------------------
        var good = "\"operationId\":\"" + RecordSeeds.Op() + "\",\"expectedVersion\":0,\"partId\":\"opening\",\"point\":\"Start\"";
        var bad = new (string Json, string Code, string Label)[]
        {
            ("{" + good + ",\"at\":\"2026-10-26T00:00:00.000Z\"}", "body", "時刻項目 at"), ("{" + good + ",\"now\":1}", "body", "時刻項目 now"), ("{" + good + ",\"serverNow\":\"x\"}", "body", "時刻項目 serverNow"),
            ("{\"operationId\":\"" + RecordSeeds.Op() + "\",\"expectedVersion\":0,\"partId\":\"opening\"}", "body", "point欠落"), ("[]", "body", "配列"), ("{" + good + "," + good + "}", "body", "重複項目"),
            ("{\"operationId\":\"x\",\"expectedVersion\":0,\"partId\":\"opening\",\"point\":\"Start\"}", "operationId", "operationId不正"),
            ("{\"operationId\":\"00000000-0000-0000-0000-000000000000\",\"expectedVersion\":0,\"partId\":\"opening\",\"point\":\"Start\"}", "operationId", "operationId空GUID"),
            ("{\"operationId\":\"" + RecordSeeds.Op() + "\",\"expectedVersion\":-1,\"partId\":\"opening\",\"point\":\"Start\"}", "expectedVersion", "版が負"),
            ("{\"operationId\":\"" + RecordSeeds.Op() + "\",\"expectedVersion\":\"0\",\"partId\":\"opening\",\"point\":\"Start\"}", "expectedVersion", "版が文字列"),
            ("{\"operationId\":\"" + RecordSeeds.Op() + "\",\"expectedVersion\":1.5,\"partId\":\"opening\",\"point\":\"Start\"}", "expectedVersion", "版が小数"),
            ("{\"operationId\":\"" + RecordSeeds.Op() + "\",\"expectedVersion\":0,\"partId\":\"\",\"point\":\"Start\"}", "partId", "partId空"),
            ("{\"operationId\":\"" + RecordSeeds.Op() + "\",\"expectedVersion\":0,\"partId\":\"a b\",\"point\":\"Start\"}", "partId", "partIdに空白"),
            ("{\"operationId\":\"" + RecordSeeds.Op() + "\",\"expectedVersion\":0,\"partId\":\"" + new string('x', 129) + "\",\"point\":\"Start\"}", "partId", "partIdが長すぎる"),
            ("{\"operationId\":\"" + RecordSeeds.Op() + "\",\"expectedVersion\":0,\"partId\":\"opening\",\"point\":\"start\"}", "point", "pointの大文字小文字"),
            ("{\"operationId\":\"" + RecordSeeds.Op() + "\",\"expectedVersion\":0,\"partId\":\"opening\",\"point\":null}", "point", "pointがnull")
        };
        foreach (var (json, code, label) in bad)
        {
            var r = await RecordSeeds.Raw(cmgr, E1, json);
            Check(r.Code == 400 && NoStore(r) && RecordSeeds.Code(r) == code, "400 " + code + "：" + label);
            others.Add(r.Body);
        }
        var big = await RecordSeeds.Raw(cmgr, E1, "{" + good + ",\"pad\":\"" + new string('x', 1100) + "\"}");
        Check(big.Code == 413 && (await RecordSeeds.Counts(h, E1)) == (0, 0, 0, 0, 0), "1KiB超の本文は413・何も書かない");
        var q = await cmgr.Send(HttpMethod.Post, RecordSeeds.RPath(E1) + "?x=1", "{" + good + "}");
        Check(q.Code == 400 && (await RecordSeeds.Counts(h, E1)) == (0, 0, 0, 0, 0), "クエリ文字列は400");
        Check((await cmgr.Send(HttpMethod.Post, RecordSeeds.RPath(E1), "{" + good + "}", csrfHeader: false)).Code == 400 && (await cmgr.Send(HttpMethod.Post, RecordSeeds.RPath(E1), "{" + good + "}", origin: "https://evil.example")).Code == 403, "CSRFなしは400・別Originは403");
        Check((await cmgr.Get(RecordSeeds.RPath(E1))).Code is 405 or 404, "GETでは記録できない");
        Check(before == await State(h), "不正な入力は何も書かない");

        // ---- 初回の記録：当初計画の凍結と版1 ------------------------------------------------------------------------------------
        var planBefore = (await PlanOf(h, E1)).Serialize();
        var op1 = RecordSeeds.Op();
        var r1 = await RecordSeeds.Rec(cmgr, E1, "opening", "Start", 0, op1);
        Check(r1.Code == 200 && NoStore(r1) && Same(r1.Json(), "operationId", "version", "marks", "replayed") && r1.Json().GetProperty("operationId").GetString() == op1 && r1.Json().GetProperty("version").GetInt64() == 1 && !r1.Json().GetProperty("replayed").GetBoolean() &&
              RecordSeeds.Marks(r1).SequenceEqual([RecordSeeds.Mk(E1, "opening", "Start", T0)]), "初回の記録：200・版1・サーバー時刻の1点");
        var st1 = await h.Db(async d => await d.EventProgressStates.AsNoTracking().SingleAsync(x => x.EventId == E1));
        Check(st1.RowVersion == 1 && st1.PlanJson == planBefore && ProgressPlan.Parse(st1.PlanJson)!.V == ProgressPlan.Version && (await RecordSeeds.Counts(h, E1)) == (1, 1, 1, 1, 1), "初回の書込みで当初計画（v:1）を凍結・版1でINSERT・実績/操作記録/監査が各1");
        var opRow = await h.Db(async d => await d.ProgressOperations.AsNoTracking().SingleAsync(x => x.EventId == E1));
        Check(opRow.Id.StartsWith("prr:") && opRow.Id.Length == 4 + 32 && !opRow.Id.Contains(op1) && opRow.Kind == "Record" && opRow.ActorId == mgr.Id, "操作記録は prr: ＋ハッシュ（操作番号の平文なし）");
        // 凍結後にタイムテーブルが変わっても当初計画は変わらない
        await h.Db(async d => await d.Songs.Where(x => x.Id == E1 + ":s1").ExecuteUpdateAsync(u => u.SetProperty(x => x.PerformanceSeconds, 100)));
        Check((await PlanOf(h, E1)).Serialize() != planBefore, "（前提）タイムテーブルを変えると現在の計算は変わる");

        // ---- 競合：版・次の操作・逆行 ---------------------------------------------------------------------------------------
        var stale = await RecordSeeds.Rec(cmgr, E1, "opening", "End", 0);
        Check(stale.Code == 409 && RecordSeeds.Code(stale) == "versionChanged" && stale.Json().GetProperty("currentVersion").GetInt64() == 1, "古い版は409 versionChanged（currentVersion付き）");
        var dup = await RecordSeeds.Rec(cmgr, E1, "opening", "Start", 1);
        var wrongPart = await RecordSeeds.Rec(cmgr, E1, "p1", "PrepStart", 1);
        var unknownPart = await RecordSeeds.Rec(cmgr, E1, "zzz", "Start", 1);
        Check(new[] { dup, wrongPart, unknownPart }.All(x => x.Code == 409 && RecordSeeds.Code(x) == "stateChanged") && (await RecordSeeds.Counts(h, E1)) == (1, 1, 1, 1, 1), "記録済みの点・次でない行・未知の行は409 stateChanged・何も書かない");
        h.Clock.Now = At("2026-10-25T23:59:30.000Z");
        var rev = await RecordSeeds.Rec(cmgr, E1, "opening", "End", 1);
        Check(rev.Code == 409 && RecordSeeds.Code(rev) == "timeReversed" && (await RecordSeeds.Counts(h, E1)) == (1, 1, 1, 1, 1), "既存の実績より前の時刻は409 timeReversed・何も書かない");
        others.AddRange([stale.Body, dup.Body, rev.Body]);

        // ---- 連鎖：終了＋次の開始は同一時刻の2点 --------------------------------------------------------------------------------
        const string T1 = "2026-10-26T00:01:00.123Z";
        h.Clock.Now = At(T1);
        var r2 = await RecordSeeds.Rec(cmgr, E1, "opening", "End", 1);
        Check(r2.Code == 200 && r2.Json().GetProperty("version").GetInt64() == 2 && RecordSeeds.Marks(r2).SequenceEqual([RecordSeeds.Mk(E1, "opening", "End", T1), RecordSeeds.Mk(E1, "p1", "PrepStart", T1)]), "開場の終了＋曲1の準備開始は同一時刻の2点・版+1（ミリ秒保持）");
        h.Clock.Now = At("2026-10-26T00:01:00.123Z");
        var same = await RecordSeeds.Rec(cmgr, E1, "p1", "Start", 2);
        Check(same.Code == 200 && RecordSeeds.Marks(same).SequenceEqual([RecordSeeds.Mk(E1, "p1", "Start", T1)]), "既存実績と同時刻の記録は可（逆行ではない）・演奏開始は1点");
        const string T2 = "2026-10-26T00:06:00.000Z";
        h.Clock.Now = At(T2);
        var r4 = await RecordSeeds.Rec(cmgr, E1, "p1", "End", 3);
        Check(r4.Code == 200 && RecordSeeds.Marks(r4).SequenceEqual([RecordSeeds.Mk(E1, "p1", "End", T2), RecordSeeds.Mk(E1, "mc", "Start", T2)]), "曲の終了＋進行の開始は同一時刻");
        var r5 = await RecordSeeds.Rec(cmgr, E1, "mc", "End", 4);
        Check(r5.Code == 200 && RecordSeeds.Marks(r5).SequenceEqual([RecordSeeds.Mk(E1, "mc", "End", T2), RecordSeeds.Mk(E1, "p2", "PrepStart", T2)]), "進行の終了＋曲2の準備開始は同一時刻");
        var r6 = await RecordSeeds.Rec(cadm, E1, "p2", "Start", 5);
        Check(r6.Code == 200 && RecordSeeds.Marks(r6).Length == 1, "全体管理者も記録できる（準備開始済みの曲は演奏開始だけ）");
        var r7 = await RecordSeeds.Rec(cmgr, E1, "p2", "End", 6);
        var r8 = await RecordSeeds.Rec(cmgr, E1, "p3", "Start", 7);
        Check(r7.Code == 200 && RecordSeeds.Marks(r7).Length == 2 && r8.Code == 200 && RecordSeeds.Marks(r8).Length == 1, "曲2の終了＋曲3の準備開始・曲3の演奏開始");
        // 予定を大きく過ぎても実績は自動生成されない
        h.Clock.Now = At("2026-10-26T14:00:00.000Z");
        var late = await cmgr.Get(Path(E1));
        Check(late.Code == 200 && (await RecordSeeds.Counts(h, E1)).Marks == 12 && late.Json().GetProperty("health").GetProperty("behind").GetBoolean(), "予定を過ぎても実績は自動生成されない（遅れとして表示されるだけ）");
        var last = await RecordSeeds.Rec(cmgr, E1, "p3", "End", 8);
        Check(last.Code == 200 && RecordSeeds.Marks(last).SequenceEqual([RecordSeeds.Mk(E1, "p3", "End", "2026-10-26T14:00:00.000Z")]) && last.Json().GetProperty("version").GetInt64() == 9, "最後の行の終了は1点だけ（イベント完了）");
        var after = await RecordSeeds.Rec(cmgr, E1, "p3", "End", 9);
        Check(after.Code == 409 && RecordSeeds.Code(after) == "stateChanged" && (await RecordSeeds.Counts(h, E1)) == (9, 13, 9, 9, 1), "全完了後は409 stateChanged・実績13点・版9");
        var fin = await cmgr.Get(Path(E1));
        Check(fin.Json().GetProperty("version").GetInt64() == 9 && fin.Json().GetProperty("nextAction").ValueKind == JsonValueKind.Null && !fin.Json().GetProperty("canRecord").GetBoolean() && fin.Json().GetProperty("current").ValueKind == JsonValueKind.Null, "読取APIは全完了（nextAction null・canRecord false）");
        var marksAll = await h.Db(async d => await d.ProgressMarks.AsNoTracking().Where(x => x.EventId == E1).ToListAsync());
        Check(marksAll.All(x => x.ActorId is var a && (a == mgr.Id || a == adm.Id) && x.OperationId.StartsWith("prr:") && x.At.Length == 24 && x.At.EndsWith("Z")), "実績は操作者・操作記録・ミリ秒UTC表記を持つ");
        Check((await h.Db(async d => await d.EventProgressStates.AsNoTracking().SingleAsync(x => x.EventId == E1))).PlanJson == planBefore, "以後も当初計画は凍結のまま（PlanJson不変）");

        // ---- 冪等 -----------------------------------------------------------------------------------------------------------
        var countsDone = await RecordSeeds.Counts(h, E1); var stateDone = await State(h);
        var replay = await RecordSeeds.Rec(cmgr, E1, "opening", "Start", 0, op1);
        Check(replay.Code == 200 && replay.Json().GetProperty("replayed").GetBoolean() && replay.Json().GetProperty("version").GetInt64() == 1 && RecordSeeds.Marks(replay).SequenceEqual(RecordSeeds.Marks(r1)) && stateDone == await State(h), "同じ操作番号・同じ内容の再送は元の結果（replayed:true）・進行後でも何も書かない");
        var conflictOp = await RecordSeeds.Rec(cmgr, E1, "opening", "End", 0, op1);
        Check(conflictOp.Code == 409 && RecordSeeds.Code(conflictOp) == "operationId" && stateDone == await State(h), "同じ操作番号で別内容は409 operationId・何も書かない");
        var otherUserSameOp = await RecordSeeds.Rec(cadm, E1, "opening", "Start", 0, op1);
        Check(otherUserSameOp.Code == 409 && RecordSeeds.Code(otherUserSameOp) == "versionChanged", "操作番号は操作者ごと（別の管理者は同じ番号でも再送扱いにならない）");
        others.AddRange([conflictOp.Body, otherUserSameOp.Body]); // 成功の応答は呼び出し側の操作番号を返す（エラー応答だけを確かめる）

        // ---- 日付跨ぎ・操作期間 ----------------------------------------------------------------------------------------------------
        h.Clock.Now = At("2026-10-25T14:59:59.000Z");
        var early = await RecordSeeds.Rec(cmgr, E2, "opening", "Start", 0);
        h.Clock.Now = At("2026-10-27T15:00:00.000Z");
        var lateDay = await RecordSeeds.Rec(cmgr, E2, "opening", "Start", 0);
        Check(early.Code == 409 && RecordSeeds.Code(early) == "notEventDay" && lateDay.Code == 409 && RecordSeeds.Code(lateDay) == "notEventDay" && (await RecordSeeds.Counts(h, E2)) == (0, 0, 0, 0, 0), "操作期間（JST開催日0:00〜翌日末）の外は409 notEventDay・状態も作らない");
        h.Clock.Now = At("2026-10-26T23:50:00.000Z");
        var d1 = await RecordSeeds.Rec(cmgr, E2, "opening", "Start", 0);
        h.Clock.Now = At("2026-10-27T00:10:00.000Z");
        var d2 = await RecordSeeds.Rec(cmgr, E2, "opening", "End", 1);
        Check(d1.Code == 200 && d2.Code == 200 && RecordSeeds.Marks(d2).SequenceEqual([RecordSeeds.Mk(E2, "opening", "End", "2026-10-27T00:10:00.000Z"), RecordSeeds.Mk(E2, "p1", "PrepStart", "2026-10-27T00:10:00.000Z")]), "UTC日付を跨いでも順序どおりに記録できる（開催翌日の操作も可）");
        h.Clock.Now = At("2026-10-26T23:59:00.000Z");
        var back = await RecordSeeds.Rec(cmgr, E2, "p1", "Start", 2);
        Check(back.Code == 409 && RecordSeeds.Code(back) == "timeReversed", "日付跨ぎの実績より前に時計が戻れば timeReversed");
        h.Clock.Now = At("2026-10-27T14:59:59.000Z");
        var lastDay = await RecordSeeds.Rec(cmgr, E2, "p1", "Start", 2);
        Check(lastDay.Code == 200, "翌日（JST）の終わり直前まで記録できる");

        // ---- 準備0の曲：準備開始と演奏開始は同一時刻 ---------------------------------------------------------------------------------
        h.Clock.Now = At("2026-10-26T01:00:00.000Z");
        await Freeze(h, E3, mgr, version: 5, marks: [("opening", "Start", "2026-10-26T00:00:00.000Z"), ("opening", "End", "2026-10-26T00:01:00.000Z"), ("p1", "PrepStart", "2026-10-26T00:01:00.000Z"), ("p1", "Start", "2026-10-26T00:11:00.000Z"),
            ("p1", "End", "2026-10-26T00:15:00.000Z"), ("mc", "Start", "2026-10-26T00:15:00.000Z"), ("mc", "End", "2026-10-26T00:17:00.000Z")]);
        var c3 = await Who(h, mgr, "2026-10-26T01:00:00.000Z");
        var bad0 = await RecordSeeds.Rec(c3, E3, "p2", "PrepStart", 5);
        var p0 = await RecordSeeds.Rec(c3, E3, "p2", "Start", 5);
        Check(bad0.Code == 409 && RecordSeeds.Code(bad0) == "stateChanged" && p0.Code == 200 && p0.Json().GetProperty("version").GetInt64() == 6 &&
              RecordSeeds.Marks(p0).SequenceEqual([RecordSeeds.Mk(E3, "p2", "Start", "2026-10-26T01:00:00.000Z"), RecordSeeds.Mk(E3, "p2", "PrepStart", "2026-10-26T01:00:00.000Z")]), "準備0秒の曲は演奏開始で準備開始も同一時刻に記録（準備開始だけの記録は stateChanged）");
        Check((await h.Db(async d => await d.EventProgressStates.AsNoTracking().SingleAsync(x => x.EventId == E3))).RowVersion == 6, "既存の状態は条件付きUPDATEで版+1（5→6）");

        // ---- 既存実績の投入後・未来の実績 ---------------------------------------------------------------------------------------------
        await Freeze(h, E4, mgr, version: 1);
        var c4 = await Who(h, mgr, "2026-10-26T01:00:00.000Z");
        await h.Db(async d => { d.ProgressMarks.Add(new ProgressMark { EventId = E4, PartId = "opening", Point = "Start", At = "2026-10-26T00:30:00.000Z", ActorId = adm.Id, OperationId = "prr:" + E4 }); await d.SaveChangesAsync(); });
        var e4 = await RecordSeeds.Rec(c4, E4, "opening", "Start", 1);
        Check(e4.Code == 409 && RecordSeeds.Code(e4) == "stateChanged" && (await RecordSeeds.Counts(h, E4)) == (1, 1, 1, 0, 1), "他で実績が先に入っていれば（版が同じでも）409 stateChanged・何も書かない");
        await Freeze(h, E5, mgr, version: 1, marks: [("opening", "Start", "2026-10-26T02:00:00.000Z")]);
        var e5 = await RecordSeeds.Rec(c4, E5, "opening", "End", 1);
        Check(e5.Code == 409 && RecordSeeds.Code(e5) == "timeReversed" && (await RecordSeeds.Counts(h, E5)) == (1, 1, 1, 0, 1), "未来の実績があれば409 timeReversed（実績は書き換えない）");

        // ---- 保存データ不正は422 ---------------------------------------------------------------------------------------------------
        await Freeze(h, E8, mgr, version: 1, planJson: "{}");
        var e8 = await RecordSeeds.Rec(c4, E8, "opening", "Start", 1);
        Check(e8.Code == 422 && NoStore(e8) && !e8.Body.Contains("{}") && (await RecordSeeds.Counts(h, E8)) == (1, 0, 1, 0, 1), "凍結済みの当初計画が不正なら422・何も書かない");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E7).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "not-a-date")));
        var e7 = await RecordSeeds.Rec(c4, E7, "opening", "Start", 0);
        Check(e7.Code == 422 && (await RecordSeeds.Counts(h, E7)) == (0, 0, 0, 0, 0), "未開始でタイムテーブルを計算できなければ422・状態を作らない");

        // ---- 強制失敗は全体を巻き戻す -----------------------------------------------------------------------------------------------
        h.Clock.Now = At("2026-10-26T01:00:00.000Z");
        async Task<Resp> Forced(string name, string sql, string e, string part, string point, long expected)
        {
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync(sql));
            var resp = await RecordSeeds.Rec(c4, e, part, point, expected);
#pragma warning disable EF1003 // 検査用の固定名のトリガーだけ（利用者入力ではない）
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER " + name + ";"));
#pragma warning restore EF1003
            return resp;
        }
        var beforeFail = await State(h);
        var f1 = await Forced("fail_prog_audit", "CREATE TRIGGER fail_prog_audit BEFORE INSERT ON Audits WHEN NEW.Action = 'ProgressRecorded' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E6, "opening", "Start", 0);
        Check(f1.Code == 500 && NoStore(f1) && !f1.Body.Contains("forced") && !f1.Body.Contains("Audits") && beforeFail == await State(h) && (await RecordSeeds.Counts(h, E6)).States == 0, "初回の記録で監査の書込みが失敗しても全体を巻き戻す（状態・凍結も残らない）");
        var f2 = await Forced("fail_prog_op", "CREATE TRIGGER fail_prog_op BEFORE INSERT ON ProgressOperations BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E6, "opening", "Start", 0);
        var f3 = await Forced("fail_prog_mark", "CREATE TRIGGER fail_prog_mark BEFORE INSERT ON ProgressMarks BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E6, "opening", "Start", 0);
        Check(f2.Code == 500 && f3.Code == 500 && beforeFail == await State(h), "操作記録・実績の書込み失敗でも全体を巻き戻す");
        var ok6 = await RecordSeeds.Rec(c4, E6, "opening", "Start", 0);
        Check(ok6.Code == 200, "原因が消えれば成功する（初回）");
        var beforeFail2 = await State(h);
        var f4 = await Forced("fail_prog_second", "CREATE TRIGGER fail_prog_second BEFORE INSERT ON ProgressMarks WHEN NEW.Point = 'PrepStart' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E6, "opening", "End", 1);
        Check(f4.Code == 500 && !f4.Body.Contains("forced") && beforeFail2 == await State(h) && (await RecordSeeds.Counts(h, E6)).Version == 1, "連鎖の2点目で失敗すれば1点目・条件付きUPDATEした版も戻る（1点だけ残らない）");
        var ok6b = await RecordSeeds.Rec(c4, E6, "opening", "End", 1);
        Check(ok6b.Code == 200 && ok6b.Json().GetProperty("version").GetInt64() == 2, "原因が消えれば成功する（連鎖）");
        others.AddRange([f1.Body, f4.Body]);

        // ---- 内容の漏えいなし ---------------------------------------------------------------------------------------------------------
        Check(Sem.Web.Runtime.EventAuditReader.ActionLabel("ProgressRecorded") == "進行の記録", "監査ログの表示名は「進行の記録」");
        var audits = JsonSerializer.Serialize(await h.Db(async d => await d.Audits.AsNoTracking().Where(x => x.Action == "ProgressRecorded").Select(x => new { x.Action, x.EntityId }).ToListAsync()));
        Check(!audits.Contains(":p1") && !audits.Contains("PrepStart") && !audits.Contains("opening") && !audits.Contains("2026-10") && audits.Contains(E1) && !audits.Contains("prr:"), "監査は事実だけ（部品・点・時刻・操作番号なし）");
        var logText = string.Join("\n", h.Logs.Lines.Skip(logs0));
        var bodies = string.Join("\n", others);
        Check(!logText.Contains(op1) && !bodies.Contains(op1), "操作番号がログ・エラー応答にない");
        Check(!logText.Contains(":p1") && !bodies.Contains(":p1"), "部品IDがログ・エラー応答にない");
        Check(!RecordSeeds.InBytes(h, op1), "操作番号がDBバイト列（平文）にない");
        Console.WriteLine($"  当日進行の記録API: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
