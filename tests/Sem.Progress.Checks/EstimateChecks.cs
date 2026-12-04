using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using static Checks;
using static RecordSeeds;
using static Seeds;

/// <summary>当日見積API（POST /api/ui/events/{id}/progress/estimates。WP20 PR③）の補助。</summary>
static class EstimateSeeds
{
    internal static string EPath(string e) => $"/api/ui/events/{e}/progress/estimates";

    internal static Task<Resp> Est(Client c, string e, string part, int? prep, int? duration, bool allow, int min, long expected, string? op = null) =>
        c.Post(EPath(e), new Dictionary<string, object?>
        {
            ["operationId"] = op ?? Op(), ["expectedVersion"] = expected, ["partId"] = Pid(e, part), ["prepSeconds"] = prep, ["durationSeconds"] = duration,
            ["shorten"] = new Dictionary<string, object?> { ["allow"] = allow, ["minSeconds"] = min }
        });
    internal static Task<Resp> RawE(Client c, string e, string json) => c.Send(HttpMethod.Post, EPath(e), json);

    /// <summary>（版, 見積の行数, 当日方針の行数, 見積の操作記録, 見積の監査, 進行状態の行数）。</summary>
    internal static async Task<(long Version, int Estimates, int Policies, int Ops, int Audits, int States)> ECounts(Harness h, string e) => await h.Db(async d =>
        ((await d.EventProgressStates.AsNoTracking().Where(x => x.EventId == e).Select(x => (long?)x.RowVersion).SingleOrDefaultAsync()) ?? 0,
         await d.ProgressEstimates.CountAsync(x => x.EventId == e), await d.EventShorteningPolicies.CountAsync(x => x.EventId == e && x.Scope == "Live"),
         await d.ProgressOperations.CountAsync(x => x.EventId == e && x.Kind == "Estimate"), await d.Audits.CountAsync(x => x.Action == "ProgressEstimateSaved" && x.EntityId == e),
         await d.EventProgressStates.CountAsync(x => x.EventId == e)));

    internal static Task<ProgressEstimate?> EstRow(Harness h, string e, string part) => h.Db(async d => await d.ProgressEstimates.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == e && x.PartId == Pid(e, part)));
    internal static Task<EventShorteningPolicy?> Pol(Harness h, string e, string part) => h.Db(async d => await d.EventShorteningPolicies.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == e && x.PartId == Pid(e, part) && x.Scope == "Live"));
    internal static JsonElement Row(JsonElement j, string e, string part) => j.GetProperty("rows").EnumerateArray().Single(x => x.GetProperty("partId").GetString() == Pid(e, part));
    internal static JsonElement Pt(JsonElement row, string point) => row.GetProperty("points").EnumerateArray().Single(x => x.GetProperty("point").GetString() == point);
}

/// <summary>
/// 当日見積API（WP20 PR③）の検査。実HTTP経路・合成DB・偽の時計。
/// 権限（同一404）・入力境界・null／0／秒の区別・曲の演奏（durationSeconds）400・開場／終了済み／演奏開始済みの409 partLocked・凍結計画にない行の409 partChanged・各409・冪等・
/// 初回の当初計画の凍結と不変・短縮方針（曲にAllowDuration=trueが保存されない）・連鎖不能の400 range・強制失敗の全体巻戻し・内容の非漏えいを確かめる。
/// </summary>
static class EstimateChecks
{
    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var adm = await h.SeedUser("eadm", "合成 全体管理者", admin: true); var mgr = await h.SeedUser("emgr", "合成 担当管理者"); var mgr2 = await h.SeedUser("emgr2", "合成 別の担当管理者"); var np = await h.SeedUser("enp", "合成 非管理者");
        const string E1 = "pe-1", E2 = "pe-2", E3 = "pe-3", E4 = "pe-4", E5 = "pe-5", E6 = "pe-6", E7 = "pe-7", E8 = "pe-8", E9 = "pe-9", EOther = "pe-o";
        foreach (var id in new[] { E1, E2, E3, E4, E5, E6, E7, E8, E9 }) await SeedEvent(h, id, admins: [mgr]);
        await SeedEvent(h, EOther, admins: [mgr2]);
        const string T0 = "2026-10-26T00:00:00.000Z";
        h.Clock.Now = At(T0);
        var anon = h.NewClient();
        var cadm = await Who(h, adm, T0); var cmgr = await Who(h, mgr, T0); var cmgr2 = await Who(h, mgr2, T0); var cnp = await Who(h, np, T0);
        var logs0 = h.Logs.Lines.Count;
        var others = new List<string>();

        // ---- 認証・権限 --------------------------------------------------------------------------------------------------
        var a401 = await EstimateSeeds.Est(anon, E1, "p1", 300, null, false, 0, 0);
        Check(a401.Code == 401 && NoStore(a401), "未認証は401・no-store");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{adm.Id}"); limited.ResetCsrf();
            Check((await EstimateSeeds.Est(limited, E1, "p1", 300, null, false, 0, 0)).Code == 403, "限定Cookie(" + kind + ")は管理者本人でも403");
        }
        var dis = await h.SeedUser("edis", admin: true); var (cd, _) = await h.Login(dis);
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false; await d.SaveChangesAsync(); });
        Check((await EstimateSeeds.Est(cd, E1, "p1", 300, null, false, 0, 0)).Code == 401, "停止中のユーザーは401");
        var before = await State(h);
        var n1 = await EstimateSeeds.Est(cnp, E1, "p1", 300, null, false, 0, 0); var n2 = await EstimateSeeds.Est(cmgr2, E1, "p1", 300, null, false, 0, 0); var n3 = await EstimateSeeds.Est(cadm, "nonexistent", "p1", 300, null, false, 0, 0);
        var n4 = await EstimateSeeds.RawE(cnp, E1, "{\"bad\":1}"); // 入力検査より先に権限
        Check(new[] { n1, n2, n3, n4 }.All(x => x.Code == 404 && NoStore(x) && x.Body == n1.Body && x.Headers == n1.Headers) && before == await State(h), "非管理者・非担当・不明は同じ404（入力検査より先）・何も書かない");
        others.AddRange([n1.Body, a401.Body]);

        // ---- 入力境界 ------------------------------------------------------------------------------------------------------
        string Body(string op, string prep, string dur, string shorten, string version = "0", string part = "pe-1:p1", string extra = "") =>
            "{\"operationId\":" + op + ",\"expectedVersion\":" + version + ",\"partId\":\"" + part + "\",\"prepSeconds\":" + prep + ",\"durationSeconds\":" + dur + ",\"shorten\":" + shorten + extra + "}";
        var gop = "\"" + Op() + "\""; const string ok = "{\"allow\":false,\"minSeconds\":0}";
        var bad = new (string Json, string Code, string Label)[]
        {
            (Body(gop, "300", "null", ok, extra: ",\"at\":1"), "body", "余分な項目"), ("{\"operationId\":" + gop + ",\"expectedVersion\":0,\"partId\":\"pe-1:p1\",\"prepSeconds\":300,\"shorten\":" + ok + "}", "body", "durationSeconds欠落（nullと区別する）"),
            ("{\"operationId\":" + gop + ",\"expectedVersion\":0,\"partId\":\"pe-1:p1\",\"durationSeconds\":null,\"shorten\":" + ok + "}", "body", "prepSeconds欠落"), ("[]", "body", "配列"),
            ("{\"operationId\":" + gop + ",\"expectedVersion\":0,\"partId\":\"pe-1:p1\",\"prepSeconds\":300,\"durationSeconds\":null}", "body", "shorten欠落"),
            (Body("\"x\"", "300", "null", ok), "operationId", "operationId不正"), (Body(gop, "300", "null", ok, version: "-1"), "expectedVersion", "版が負"), (Body(gop, "300", "null", ok, version: "\"0\""), "expectedVersion", "版が文字列"),
            (Body(gop, "300", "null", ok, part: ""), "partId", "partId空"), (Body(gop, "300", "null", ok, part: "a b"), "partId", "partIdに空白"),
            (Body(gop, "-1", "null", ok), "prepSeconds", "準備が負"), (Body(gop, "86401", "null", ok), "prepSeconds", "準備が86400超"), (Body(gop, "1.5", "null", ok), "prepSeconds", "準備が小数"),
            (Body(gop, "\"300\"", "null", ok), "prepSeconds", "準備が文字列"), (Body(gop, "true", "null", ok), "prepSeconds", "準備が真偽値"), (Body(gop, "300", "-1", ok), "durationSeconds", "所要が負"),
            (Body(gop, "null", "86401", ok), "durationSeconds", "所要が86400超"), (Body(gop, "null", "\"60\"", ok), "durationSeconds", "所要が文字列"),
            (Body(gop, "300", "null", "null"), "shorten", "shortenがnull"), (Body(gop, "300", "null", "[]"), "shorten", "shortenが配列"), (Body(gop, "300", "null", "{\"allow\":false}"), "shorten", "minSeconds欠落"),
            (Body(gop, "300", "null", "{\"allow\":false,\"minSeconds\":0,\"x\":1}"), "shorten", "shortenの余分な項目"), (Body(gop, "300", "null", "{\"allow\":\"true\",\"minSeconds\":0}"), "shorten", "allowが文字列"),
            (Body(gop, "300", "null", "{\"allow\":null,\"minSeconds\":0}"), "shorten", "allowがnull"), (Body(gop, "300", "null", "{\"allow\":false,\"minSeconds\":-1}"), "minSeconds", "minSecondsが負"),
            (Body(gop, "300", "null", "{\"allow\":false,\"minSeconds\":86401}"), "minSeconds", "minSecondsが86400超"), (Body(gop, "300", "null", "{\"allow\":false,\"minSeconds\":null}"), "minSeconds", "minSecondsがnull"),
            (Body(gop, "300", "null", "{\"allow\":false,\"minSeconds\":1.5}"), "minSeconds", "minSecondsが小数")
        };
        foreach (var (json, code, label) in bad)
        {
            var r = await EstimateSeeds.RawE(cmgr, E1, json);
            Check(r.Code == 400 && NoStore(r) && Code(r) == code, "400 " + code + "：" + label);
            others.Add(r.Body);
        }
        var big = await EstimateSeeds.RawE(cmgr, E1, Body(gop, "300", "null", ok, extra: ",\"pad\":\"" + new string('x', 1100) + "\""));
        Check(big.Code == 413 && await EstimateSeeds.ECounts(h, E1) == (0, 0, 0, 0, 0, 0), "1KiB超の本文は413・何も書かない");
        var q = await cmgr.Send(HttpMethod.Post, EstimateSeeds.EPath(E1) + "?x=1", Body(gop, "300", "null", ok));
        Check(q.Code == 400 && await EstimateSeeds.ECounts(h, E1) == (0, 0, 0, 0, 0, 0), "クエリ文字列は400");
        Check((await cmgr.Send(HttpMethod.Post, EstimateSeeds.EPath(E1), Body(gop, "300", "null", ok), csrfHeader: false)).Code == 400 && (await cmgr.Send(HttpMethod.Post, EstimateSeeds.EPath(E1), Body(gop, "300", "null", ok), origin: "https://evil.example")).Code == 403, "CSRFなしは400・別Originは403");
        Check((await cmgr.Get(EstimateSeeds.EPath(E1))).Code is 405 or 404, "GETでは保存できない");
        Check(before == await State(h), "不正な入力は何も書かない");

        // ---- 初回の見積：当初計画の凍結・曲の準備・最新だけが変わる ------------------------------------------------------------
        var planBefore = (await PlanOf(h, E1)).Serialize();
        var read0 = (await cmgr.Get(Path(E1))).Json();
        var op1 = Op();
        var r1 = await EstimateSeeds.Est(cmgr, E1, "p1", 300, null, true, 120, 0, op1);
        Check(r1.Code == 200 && NoStore(r1) && Same(r1.Json(), "operationId", "version", "replayed") && r1.Json().GetProperty("operationId").GetString() == op1 && r1.Json().GetProperty("version").GetInt64() == 1 && !r1.Json().GetProperty("replayed").GetBoolean(), "初回の見積：200・版1・{operationId, version, replayed}");
        var st1 = await h.Db(async d => await d.EventProgressStates.AsNoTracking().SingleAsync(x => x.EventId == E1));
        Check(st1.RowVersion == 1 && st1.PlanJson == planBefore && await EstimateSeeds.ECounts(h, E1) == (1, 1, 1, 1, 1, 1), "初回の書込みで当初計画（v:1）を凍結・版1・見積／方針／操作記録／監査が各1");
        var e1 = await EstimateSeeds.EstRow(h, E1, "p1"); var p1pol = await EstimateSeeds.Pol(h, E1, "p1");
        Check(e1 is { PrepSeconds: 300, DurationSeconds: null } && p1pol is { AllowPrep: true, MinPrepSeconds: 120, AllowDuration: false }, "曲：準備300秒・演奏の長さはnull・準備の短縮を許可（最短120）・AllowDuration=false");
        var opRow = await h.Db(async d => await d.ProgressOperations.AsNoTracking().SingleAsync(x => x.EventId == E1));
        Check(opRow.Id.StartsWith("pre:") && opRow.Id.Length == 4 + 32 && !opRow.Id.Contains(op1) && opRow.Kind == "Estimate" && opRow.ActorId == mgr.Id && !opRow.ResultJson.Contains("p1") && !opRow.ResultJson.Contains("300"), "操作記録は pre: ＋ハッシュ（操作番号の平文なし）・結果に内容なし");
        var read1 = (await cmgr.Get(Path(E1))).Json();
        var s1b = EstimateSeeds.Row(read0, E1, "p1"); var s1a = EstimateSeeds.Row(read1, E1, "p1");
        Check(s1a.GetProperty("prepSeconds").GetInt32() == 300 && s1a.GetProperty("prepInput").GetInt32() == 300 && EstimateSeeds.Pt(s1a, "Start").GetProperty("latest").GetString() == "2026-10-26T10:05:00.000Z" &&
              EstimateSeeds.Pt(s1a, "Start").GetProperty("original").GetString() == EstimateSeeds.Pt(s1b, "Start").GetProperty("original").GetString() && EstimateSeeds.Pt(s1a, "Start").GetProperty("original").GetString() == "2026-10-26T10:10:00.000Z", "読取：最新だけが前倒しになり、original（当初計画）は不変");
        var mcA = EstimateSeeds.Row(read1, E1, "mc");
        Check(EstimateSeeds.Pt(mcA, "Start").GetProperty("latest").GetString() == "2026-10-26T10:09:30.000Z" && EstimateSeeds.Pt(mcA, "Start").GetProperty("original").GetString() == "2026-10-26T10:14:30.000Z" && s1a.GetProperty("shorten").GetProperty("allow").GetBoolean() && s1a.GetProperty("shorten").GetProperty("minSeconds").GetInt32() == 120, "後続の最新が繰り上がり、短縮方針が管理者投影に出る");
        Check(!read1.GetProperty("started").GetBoolean() && read1.GetProperty("version").GetInt64() == 1, "見積だけでは started は false（実績なし）・版は1");
        // 凍結後にタイムテーブルが変わっても当初計画は変わらない
        await h.Db(async d => await d.Songs.Where(x => x.Id == E1 + ":s1").ExecuteUpdateAsync(u => u.SetProperty(x => x.PerformanceSeconds, 100)));

        // ---- null／0／秒の区別と upsert --------------------------------------------------------------------------------------------
        var u0 = await EstimateSeeds.Est(cmgr, E1, "p1", 0, null, false, 999, 1);
        var row0 = await EstimateSeeds.EstRow(h, E1, "p1"); var pol0 = await EstimateSeeds.Pol(h, E1, "p1");
        var rd0 = EstimateSeeds.Row((await cmgr.Get(Path(E1))).Json(), E1, "p1");
        Check(u0.Code == 200 && u0.Json().GetProperty("version").GetInt64() == 2 && row0 is { PrepSeconds: 0, DurationSeconds: null } && pol0 is { AllowPrep: false, MinPrepSeconds: 0, AllowDuration: false } && rd0.GetProperty("prepSeconds").GetInt32() == 0 && rd0.GetProperty("prepInput").GetInt32() == 0 &&
              EstimateSeeds.Pt(rd0, "Start").GetProperty("latest").GetString() == "2026-10-26T10:00:00.000Z" && await EstimateSeeds.ECounts(h, E1) == (2, 1, 1, 2, 2, 1), "0＝準備なし（nullと区別）・許可しないとき最短＝見積値（minSecondsの入力は使わない）・同じ行をupsert（版2）");
        var un = await EstimateSeeds.Est(cmgr, E1, "p1", null, null, false, 0, 2);
        var rowN = await EstimateSeeds.EstRow(h, E1, "p1"); var polN = await EstimateSeeds.Pol(h, E1, "p1");
        var rdN = EstimateSeeds.Row((await cmgr.Get(Path(E1))).Json(), E1, "p1");
        Check(un.Code == 200 && rowN is { PrepSeconds: null, DurationSeconds: null } && polN is { AllowPrep: false, MinPrepSeconds: 600 } && rdN.GetProperty("prepSeconds").GetInt32() == 600 && rdN.GetProperty("prepInput").ValueKind == JsonValueKind.Null &&
              EstimateSeeds.Pt(rdN, "Start").GetProperty("latest").GetString() == "2026-10-26T10:10:00.000Z", "null＝計画のまま（凍結計画の実効の準備600秒を継承・最短もその値）");
        var secs = await EstimateSeeds.Est(cmgr, E1, "p1", 90, null, true, 90, 3);
        Check(secs.Code == 200 && (await EstimateSeeds.Pol(h, E1, "p1")) is { AllowPrep: true, MinPrepSeconds: 90 }, "最短＝見積値も可（minSeconds ≤ 見積値）");
        // 進行（MC）：所要時間
        var mc = await EstimateSeeds.Est(cmgr, E1, "mc", null, 60, true, 30, 4);
        var mcRow = await EstimateSeeds.EstRow(h, E1, "mc"); var mcPol = await EstimateSeeds.Pol(h, E1, "mc");
        var mcRd = EstimateSeeds.Row((await cmgr.Get(Path(E1))).Json(), E1, "mc");
        Check(mc.Code == 200 && mcRow is { PrepSeconds: null, DurationSeconds: 60 } && mcPol is { AllowDuration: true, MinDurationSeconds: 30, AllowPrep: false } && mcRd.GetProperty("lengthSeconds").GetInt32() == 60 && mcRd.GetProperty("shorten").GetProperty("minSeconds").GetInt32() == 30, "進行：所要時間60秒・所要時間の短縮を許可（最短30）・準備は持たない");
        var mc0 = await EstimateSeeds.Est(cmgr, E1, "mc", null, 0, false, 0, 5);
        Check(mc0.Code == 200 && (await EstimateSeeds.EstRow(h, E1, "mc")) is { DurationSeconds: 0 } && (await EstimateSeeds.Pol(h, E1, "mc")) is { AllowDuration: false, MinDurationSeconds: 0 }, "進行の所要時間0秒も可");
        var after = await EstimateSeeds.ECounts(h, E1);
        Check(after == (6, 2, 2, 6, 6, 1) && (await h.Db(async d => await d.EventProgressStates.AsNoTracking().SingleAsync(x => x.EventId == E1))).PlanJson == planBefore, "以後も当初計画（PlanJson）は不変・見積と方針は部品ごとに1行");
        var rdFin = (await cmgr.Get(Path(E1))).Json();
        Check(EstimateSeeds.Pt(EstimateSeeds.Row(rdFin, E1, "p2"), "PrepStart").GetProperty("original").GetString() == EstimateSeeds.Pt(EstimateSeeds.Row(read0, E1, "p2"), "PrepStart").GetProperty("original").GetString() && ProgressPlan.Parse(planBefore)!.Rows.Length == 5, "後続の行のoriginalも見積前と同じ");

        // ---- 型依存の400（曲の演奏は見積れない） ------------------------------------------------------------------------------------
        var snap = await State(h);
        var vSong = await EstimateSeeds.Est(cmgr, E1, "p3", 60, 100, false, 0, 6); // 曲に durationSeconds
        var vSong2 = await EstimateSeeds.Est(cmgr, E1, "p3", null, 0, false, 0, 6); // 曲に durationSeconds=0（0もnullではない）
        var vTrPrep = await EstimateSeeds.Est(cmgr, E1, "mc", 30, 60, false, 0, 6); // 進行に prepSeconds
        var vTrNone = await EstimateSeeds.Est(cmgr, E1, "mc", null, null, false, 0, 6); // 進行に durationSeconds なし
        var vMinSong = await EstimateSeeds.Est(cmgr, E1, "p3", 100, null, true, 101, 6);
        var vMinSongNull = await EstimateSeeds.Est(cmgr, E1, "p3", null, null, true, 61, 6); // null＝継承（60秒）より大きい最短
        var vMinTr = await EstimateSeeds.Est(cmgr, E1, "mc", null, 60, true, 61, 6);
        Check(new[] { vSong, vSong2 }.All(x => x.Code == 400 && Code(x) == "durationSeconds") && vTrPrep.Code == 400 && Code(vTrPrep) == "prepSeconds" && vTrNone.Code == 400 && Code(vTrNone) == "durationSeconds" &&
              new[] { vMinSong, vMinSongNull, vMinTr }.All(x => x.Code == 400 && Code(x) == "minSeconds") && snap == await State(h), "曲の durationSeconds・進行の prepSeconds／durationSeconds欠落・最短＞見積値は400（何も書かない）");
        others.AddRange([vSong.Body, vTrPrep.Body, vMinSong.Body]);
        var allowMax = await EstimateSeeds.Est(cmgr, E1, "p3", 86400, null, true, 86400, 6);
        Check(allowMax.Code == 200 && (await EstimateSeeds.EstRow(h, E1, "p3")) is { PrepSeconds: 86400 }, "上限86400秒は可（連鎖が範囲内）");

        // ---- 競合：版 ------------------------------------------------------------------------------------------------------------
        var stale = await EstimateSeeds.Est(cmgr, E1, "p2", 10, null, false, 0, 3);
        Check(stale.Code == 409 && Code(stale) == "versionChanged" && stale.Json().GetProperty("currentVersion").GetInt64() == 7 && (await EstimateSeeds.ECounts(h, E1)).Version == 7, "古い版は409 versionChanged（currentVersion付き）・何も書かない");
        var zero = await EstimateSeeds.Est(cmgr, E2, "p1", 300, null, false, 0, 5);
        Check(zero.Code == 409 && Code(zero) == "versionChanged" && zero.Json().GetProperty("currentVersion").GetInt64() == 0 && await EstimateSeeds.ECounts(h, E2) == (0, 0, 0, 0, 0, 0), "状態なしで版が0でなければ409（現在の版0）・状態を作らない");
        others.Add(stale.Body);

        // ---- 部品の制限：開場・終了済み・演奏開始済み・凍結計画にない行 ----------------------------------------------------------------------
        var lockedOpening = await EstimateSeeds.Est(cmgr, E2, "opening", null, 60, false, 0, 0);
        Check(lockedOpening.Code == 409 && Code(lockedOpening) == "partLocked" && await EstimateSeeds.ECounts(h, E2) == (0, 0, 0, 0, 0, 0), "開場は409 partLocked（状態も作らない）");
        await Freeze(h, E3, mgr, version: 4, marks: [("opening", "Start", "2026-10-26T00:00:00.000Z"), ("opening", "End", "2026-10-26T00:01:00.000Z"), ("p1", "PrepStart", "2026-10-26T00:01:00.000Z"), ("p1", "Start", "2026-10-26T00:11:00.000Z"),
            ("p1", "End", "2026-10-26T00:15:00.000Z"), ("mc", "Start", "2026-10-26T00:15:00.000Z"), ("mc", "End", "2026-10-26T00:17:00.000Z"), ("p2", "PrepStart", "2026-10-26T00:17:00.000Z"), ("p2", "Start", "2026-10-26T00:17:00.000Z"),
            ("p2", "End", "2026-10-26T00:21:00.000Z"), ("p3", "PrepStart", "2026-10-26T00:21:00.000Z")]);
        var c3 = await Who(h, mgr, "2026-10-26T00:30:00.000Z");
        var l1 = await EstimateSeeds.Est(c3, E3, "p1", 60, null, false, 0, 4); // 終了済みの曲
        var l2 = await EstimateSeeds.Est(c3, E3, "mc", null, 60, false, 0, 4); // 終了済みの進行
        var l3 = await EstimateSeeds.Est(c3, E3, "p2", 60, null, false, 0, 4); // 演奏開始済み・終了済み
        var l4 = await EstimateSeeds.Est(c3, E3, "opening", null, 60, false, 0, 4);
        Check(new[] { l1, l2, l3, l4 }.All(x => x.Code == 409 && Code(x) == "partLocked") && await EstimateSeeds.ECounts(h, E3) == (4, 0, 0, 0, 0, 1), "終了済み・演奏開始済み・開場は409 partLocked・何も書かない");
        var inPrep = await EstimateSeeds.Est(c3, E3, "p3", 120, null, true, 30, 4);
        Check(inPrep.Code == 200 && inPrep.Json().GetProperty("version").GetInt64() == 5, "準備中の曲（演奏開始前）は見積を変更できる");
        var inPrepRead = (await c3.Get(Path(E3))).Json();
        Check(EstimateSeeds.Pt(EstimateSeeds.Row(inPrepRead, E3, "p3"), "Start").GetProperty("latest").GetString() == "2026-10-26T00:23:00.000Z", "準備中の曲は実際の準備開始から新しい準備秒で最新が決まる");
        // 凍結計画にない行：存在しない・凍結後に追加されたタイムテーブルの行・削除済みの行・他イベントの行
        await h.Db(async d => { d.TimeParts.Add(new TimePart { Id = E4 + ":late", EventId = E4, Kind = "Transition", Name = "凍結後の進行", DurationSeconds = 30, SortOrder = 50 }); await d.SaveChangesAsync(); });
        var c4 = await Who(h, mgr, T0);
        var f4 = await EstimateSeeds.Est(c4, E4, "p1", 100, null, false, 0, 0); // 初回の見積で凍結
        await h.Db(async d => { d.TimeParts.Add(new TimePart { Id = E4 + ":late2", EventId = E4, Kind = "Transition", Name = "凍結後の進行2", DurationSeconds = 30, SortOrder = 60 }); await d.SaveChangesAsync(); });
        var snapC = await State(h);
        var ch1 = await EstimateSeeds.Est(c4, E4, "late2", null, 30, false, 0, 1); // 凍結後に追加された行
        var ch2 = await EstimateSeeds.Est(c4, E4, "zzz", null, 30, false, 0, 1); // 存在しない行
        var ch3 = await EstimateSeeds.Est(c4, E4, "px", 10, null, false, 0, 1); // 削除済みの行
        var ch4 = await c4.Post(EstimateSeeds.EPath(E4), new Dictionary<string, object?> { ["operationId"] = Op(), ["expectedVersion"] = 1, ["partId"] = E5 + ":p1", ["prepSeconds"] = 10, ["durationSeconds"] = null, ["shorten"] = new { allow = false, minSeconds = 0 } }); // 他イベントの行
        var ch5 = await EstimateSeeds.Est(c4, E4, "late", null, 30, false, 0, 1); // 凍結前から計画にあった行？（lateは初回の凍結より前に追加＝計画にある）
        Check(f4.Code == 200 && new[] { ch1, ch2, ch3, ch4 }.All(x => x.Code == 409 && Code(x) == "partChanged") && ch5.Code == 200 && (await EstimateSeeds.ECounts(h, E4)).Estimates == 2 && snapC != await State(h), "凍結計画にない行（凍結後の追加・存在しない・削除済み・他イベント）は409 partChanged・何も書かない（計画にある行は可）");
        var partChangedBeforeLocked = await EstimateSeeds.Est(c3, E3, "nonexistent", null, 30, false, 0, 5);
        Check(partChangedBeforeLocked.Code == 409 && Code(partChangedBeforeLocked) == "partChanged", "未知の行は partChanged（partLocked ではない）");
        var versionBeforePart = await EstimateSeeds.Est(c3, E3, "p1", 60, null, false, 0, 1);
        Check(versionBeforePart.Code == 409 && Code(versionBeforePart) == "versionChanged", "版の不一致は部品の判定より先（versionChanged）");
        others.AddRange([l1.Body, ch1.Body]);

        // ---- 記録APIとの連携：演奏開始を記録すれば見積できなくなる -----------------------------------------------------------------------------
        var c5 = await Who(h, mgr, T0);
        var k1 = await Rec(c5, E5, "opening", "Start", 0); var k2 = await Rec(c5, E5, "opening", "End", 1);
        var kEst = await EstimateSeeds.Est(c5, E5, "p1", 30, null, false, 0, 2);
        var kStart = await Rec(c5, E5, "p1", "Start", 3);
        var kLocked = await EstimateSeeds.Est(c5, E5, "p1", 20, null, false, 0, 4);
        var kOther = await EstimateSeeds.Est(c5, E5, "mc", null, 90, false, 0, 4);
        var kRead = (await c5.Get(Path(E5))).Json();
        Check(new[] { k1, k2, kEst, kStart }.All(x => x.Code == 200) && kEst.Json().GetProperty("version").GetInt64() == 3 && kStart.Json().GetProperty("version").GetInt64() == 4 && kLocked.Code == 409 && Code(kLocked) == "partLocked" && kOther.Code == 200 && kOther.Json().GetProperty("version").GetInt64() == 5 &&
              kRead.GetProperty("version").GetInt64() == 5 && EstimateSeeds.Row(kRead, E5, "p1").GetProperty("estimable").GetBoolean() == false && EstimateSeeds.Row(kRead, E5, "mc").GetProperty("estimable").GetBoolean(), "記録と見積は同じ版を共有（記録後は版が進む）・演奏開始後の曲は partLocked・読取のestimableと一致");
        Check((await Rec(c5, E5, "p1", "End", 4)).Code == 409 && (await Rec(c5, E5, "p1", "End", 5)).Code == 200, "見積後も記録は次の操作どおり（古い版は409）");

        // ---- 冪等 -----------------------------------------------------------------------------------------------------------------
        var stateNow = await State(h);
        var replay = await EstimateSeeds.Est(cmgr, E1, "p1", 300, null, true, 120, 0, op1);
        Check(replay.Code == 200 && replay.Json().GetProperty("replayed").GetBoolean() && replay.Json().GetProperty("version").GetInt64() == 1 && stateNow == await State(h), "同じ操作番号・同じ内容の再送は元の結果（replayed:true）・進行後でも何も書かない");
        var conflictOp = await EstimateSeeds.Est(cmgr, E1, "p1", 301, null, true, 120, 0, op1);
        var conflictOp2 = await EstimateSeeds.Est(cmgr, E1, "p1", 300, null, false, 120, 0, op1);
        var conflictOp3 = await EstimateSeeds.Est(cmgr, E1, "p2", 300, null, true, 120, 0, op1);
        Check(new[] { conflictOp, conflictOp2, conflictOp3 }.All(x => x.Code == 409 && Code(x) == "operationId") && stateNow == await State(h), "同じ操作番号で別内容（秒・許可・部品）は409 operationId・何も書かない");
        var otherUser = await EstimateSeeds.Est(cadm, E1, "p1", 300, null, true, 120, 0, op1);
        Check(otherUser.Code == 409 && Code(otherUser) == "versionChanged", "操作番号は操作者ごと（別の管理者は同じ番号でも再送扱いにならない）");
        var recOp = Op(); var recAsEst = await Rec(cmgr, E1, "opening", "Start", 7, recOp);
        var estAsRec = await EstimateSeeds.Est(cmgr, E1, "p2", 10, null, false, 0, 8, recOp);
        Check(recAsEst.Code == 200 && estAsRec.Code == 200 && !estAsRec.Json().GetProperty("replayed").GetBoolean(), "記録と見積は操作記録のキーが別（同じ操作番号でも干渉しない）");
        others.AddRange([conflictOp.Body, otherUser.Body]);

        // ---- 操作期間 ------------------------------------------------------------------------------------------------------------
        h.Clock.Now = At("2026-10-25T14:59:59.000Z");
        var early = await EstimateSeeds.Est(cmgr, E6, "p1", 100, null, false, 0, 0);
        h.Clock.Now = At("2026-10-27T15:00:00.000Z");
        var lateDay = await EstimateSeeds.Est(cmgr, E6, "p1", 100, null, false, 0, 0);
        Check(early.Code == 409 && Code(early) == "notEventDay" && lateDay.Code == 409 && Code(lateDay) == "notEventDay" && await EstimateSeeds.ECounts(h, E6) == (0, 0, 0, 0, 0, 0), "操作期間（JST開催日0:00〜翌日末）の外は409 notEventDay・状態も作らない");
        h.Clock.Now = At("2026-10-27T14:59:59.000Z");
        Check((await EstimateSeeds.Est(cmgr, E6, "p1", 100, null, false, 0, 0)).Code == 200, "翌日（JST）の終わり直前まで保存できる");

        // ---- 保存データ不正は422・連鎖不能は400 range --------------------------------------------------------------------------------
        h.Clock.Now = At(T0);
        await Freeze(h, E7, mgr, version: 1, planJson: "{}");
        var c7 = await Who(h, mgr, T0);
        var e7 = await EstimateSeeds.Est(c7, E7, "p1", 100, null, false, 0, 1);
        Check(e7.Code == 422 && NoStore(e7) && !e7.Body.Contains("{}") && await EstimateSeeds.ECounts(h, E7) == (1, 0, 0, 0, 0, 1), "凍結済みの当初計画が不正なら422・何も書かない");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E8).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "not-a-date")));
        var e8 = await EstimateSeeds.Est(c7, E8, "p1", 100, null, false, 0, 0);
        Check(e8.Code == 422 && await EstimateSeeds.ECounts(h, E8) == (0, 0, 0, 0, 0, 0), "未開始でタイムテーブルを計算できなければ422・状態を作らない");
        // 日時の上限近くの凍結計画：連鎖が日時の範囲を超える見積は400 range
        var farPlan = new ProgressPlan(ProgressPlan.Version, Date, false, 600, null,
        [
            new ProgressPlanRow("opening", "Opening", "開場", "", "🚪", null, null, "9999-12-31T22:00:00.000Z", "9999-12-31T23:00:00.000Z", 3600, null, null),
            new ProgressPlanRow(E9 + ":p1", "Song", "合成の曲1", "", "🎵", E9 + ":s1", "9999-12-31T23:00:00.000Z", "9999-12-31T23:10:00.000Z", "9999-12-31T23:14:30.000Z", 270, 600, null)
        ]);
        await Freeze(h, E9, mgr, version: 1, planJson: farPlan.Serialize());
        var c9 = await Who(h, mgr, T0);
        var far0 = await c9.Get(Path(E9));
        var snapR = await State(h);
        var rng = await EstimateSeeds.Est(c9, E9, "p1", 7200, null, false, 0, 1);
        Check(far0.Code == 200 && rng.Code == 400 && Code(rng) == "range" && snapR == await State(h), "連鎖が日時の範囲を超える見積は400 range・何も書かない");
        var rngOk = await EstimateSeeds.Est(c9, E9, "p1", 0, null, false, 0, 1);
        Check(rngOk.Code == 200, "範囲内の見積は保存できる（同じ凍結計画）");
        others.Add(rng.Body);

        // ---- 強制失敗は全体を巻き戻す ----------------------------------------------------------------------------------------------------
        h.Clock.Now = At(T0);
        var cf = await Who(h, mgr, T0);
        async Task<Resp> Forced(string name, string sql, string e, string part, long expected)
        {
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync(sql));
            var resp = await EstimateSeeds.Est(cf, e, part, 200, null, true, 100, expected);
#pragma warning disable EF1003 // 検査用の固定名のトリガーだけ（利用者入力ではない）
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER " + name + ";"));
#pragma warning restore EF1003
            return resp;
        }
        var E10 = "pe-10"; await SeedEvent(h, E10, admins: [mgr]);
        var beforeFail = await State(h);
        var f1 = await Forced("fail_est_audit", "CREATE TRIGGER fail_est_audit BEFORE INSERT ON Audits WHEN NEW.Action = 'ProgressEstimateSaved' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E10, "p1", 0);
        Check(f1.Code == 500 && NoStore(f1) && !f1.Body.Contains("forced") && !f1.Body.Contains("Audits") && beforeFail == await State(h) && (await EstimateSeeds.ECounts(h, E10)).States == 0, "初回の見積で監査の書込みが失敗しても全体を巻き戻す（状態・凍結も残らない）");
        var f2 = await Forced("fail_est_op", "CREATE TRIGGER fail_est_op BEFORE INSERT ON ProgressOperations BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E10, "p1", 0);
        var f3 = await Forced("fail_est_est", "CREATE TRIGGER fail_est_est BEFORE INSERT ON ProgressEstimates BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E10, "p1", 0);
        var f4b = await Forced("fail_est_pol", "CREATE TRIGGER fail_est_pol BEFORE INSERT ON EventShorteningPolicies BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E10, "p1", 0);
        Check(new[] { f2, f3, f4b }.All(x => x.Code == 500 && !x.Body.Contains("forced")) && beforeFail == await State(h), "操作記録・見積・短縮方針の書込み失敗でも全体を巻き戻す");
        var ok10 = await EstimateSeeds.Est(cf, E10, "p1", 250, null, false, 0, 0);
        Check(ok10.Code == 200, "原因が消えれば成功する（初回）");
        var beforeFail2 = await State(h);
        var f5 = await Forced("fail_est_upd", "CREATE TRIGGER fail_est_upd BEFORE UPDATE ON EventShorteningPolicies BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E10, "p1", 1);
        Check(f5.Code == 500 && beforeFail2 == await State(h) && (await EstimateSeeds.ECounts(h, E10)).Version == 1, "既存の方針の更新が失敗すれば、条件付きUPDATEした版・見積の更新も戻る");
        var ok10b = await EstimateSeeds.Est(cf, E10, "p1", 200, null, true, 100, 1);
        Check(ok10b.Code == 200 && ok10b.Json().GetProperty("version").GetInt64() == 2, "原因が消えれば成功する（更新）");
        others.AddRange([f1.Body, f5.Body]);

        // ---- 曲に演奏の見積・短縮が保存されない（全イベント） -----------------------------------------------------------------------------------
        var songsOk = await h.Db(async d =>
        {
            var estimates = await d.ProgressEstimates.AsNoTracking().ToListAsync(); var policies = await d.EventShorteningPolicies.AsNoTracking().ToListAsync();
            var songIds = (await d.TimeParts.AsNoTracking().Where(x => x.Kind == "Song").Select(x => x.Id).ToListAsync()).ToHashSet();
            return estimates.Where(x => songIds.Contains(x.PartId)).All(x => x.DurationSeconds is null) && policies.Where(x => songIds.Contains(x.PartId)).All(x => !x.AllowDuration) &&
                   policies.Where(x => !songIds.Contains(x.PartId)).All(x => !x.AllowPrep) && estimates.Where(x => !songIds.Contains(x.PartId)).All(x => x.PrepSeconds is null) && policies.All(x => x.Scope == "Live");
        });
        Check(songsOk, "曲には演奏の見積（DurationSeconds）も演奏の短縮許可（AllowDuration=true）も保存されない・進行には準備を持たせない・方針はLiveだけ");

        // ---- 内容の漏えいなし ----------------------------------------------------------------------------------------------------------------
        Check(Sem.Web.Runtime.EventAuditReader.ActionLabel("ProgressEstimateSaved") == "当日見積の保存", "監査ログの表示名は「当日見積の保存」");
        var audits = JsonSerializer.Serialize(await h.Db(async d => await d.Audits.AsNoTracking().Where(x => x.Action == "ProgressEstimateSaved").Select(x => new { x.Action, x.EntityId }).ToListAsync()));
        Check(!audits.Contains(":p1") && !audits.Contains("300") && !audits.Contains("120") && !audits.Contains("pre:") && audits.Contains(E1), "監査は事実だけ（部品・秒数・短縮可否・操作番号なし）");
        var logText = string.Join("\n", h.Logs.Lines.Skip(logs0));
        var bodies = string.Join("\n", others);
        Check(!logText.Contains(op1) && !bodies.Contains(op1) && !logText.Contains(":p1") && !bodies.Contains(":p1") && !logText.Contains(":mc") && !bodies.Contains(":mc"), "操作番号・部品IDがログ・エラー応答にない");
        Check(!InBytes(h, op1), "操作番号がDBバイト列（平文）にない");
        Console.WriteLine($"  当日見積API: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
