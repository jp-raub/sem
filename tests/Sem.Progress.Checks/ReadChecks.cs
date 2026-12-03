using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static Seeds;

/// <summary>
/// 当日進行の読取API（GET /api/ui/events/{id}/progress。WP20 PR①）の検査。実HTTP経路・合成DB・偽の時計。
/// 進行状態・実績・見積・方針には書込み経路がまだ無い（後続のPR）ので、検査のシードで直接作る（この検査プロジェクトの合成DBだけ）。
/// 401／403／同一の404・キー集合（参加者に管理者キーがない）・eventDay境界（JST）・未開始（現在のタイムテーブル）と凍結後（PlanJson）・準備null／0・繰上げ・ミリ秒保持・日付跨ぎ・
/// 保存データ不正の422・書込みなし・フィールド漏えいなし・流量制限を確かめる。
/// </summary>
static class ReadChecks
{
    static readonly string[] Common = ["view", "serverNow", "eventDay", "started", "version", "health", "current", "next", "mine"];
    static readonly string[] ManagerOnly = ["rows", "nextAction", "canRecord", "target", "proposal"];
    const string SecretName = "合成の秘密な氏名";

    static JsonElement Row(JsonElement j, string e, string part) => j.GetProperty("rows").EnumerateArray().Single(x => x.GetProperty("partId").GetString() == (part == "opening" ? part : e + ":" + part));
    static JsonElement Pt(JsonElement row, string point) => row.GetProperty("points").EnumerateArray().Single(x => x.GetProperty("point").GetString() == point);
    static string S(JsonElement e, string name) => e.GetProperty(name).GetString()!;

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var adm = await h.SeedUser("gadm", "合成 全体管理者", admin: true); var mgr = await h.SeedUser("gmgr", "合成 担当管理者"); var mgr2 = await h.SeedUser("gmgr2", "合成 別の担当管理者");
        var p1 = await h.SeedUser("gp1", SecretName); var np = await h.SeedUser("gnp", "合成 非参加者");
        const string E1 = "pg-1", E2 = "pg-2", E3 = "pg-3", E4 = "pg-4", E5 = "pg-5", E6 = "pg-6", E7 = "pg-7", EH = "pg-h", EW = "pg-w", EOther = "pg-o";
        const string Early = "2026-10-26T00:00:00.000Z";
        foreach (var id in new[] { E1, E2, E3, E4, E6, E7, EW }) await SeedEvent(h, id, admins: [mgr]);
        await SeedEvent(h, EH, active: "hidden", admins: [mgr]); await SeedEvent(h, EOther, admins: [mgr2]);
        await SeedEvent(h, E5, date: "2026-10-26T14:50:00.000Z", opens: "2026-10-26T14:00:00.000Z", admins: [mgr]);
        foreach (var id in new[] { E1, E2, E3, E4, E5, EH }) await Assign(h, id, "s1", p1);

        // ---- 認証 ----------------------------------------------------------------------------------------------------
        var anon = h.NewClient();
        var a401 = await anon.Get(Path(E1)); var a401x = await anon.Get(Path("nonexistent"));
        Check(a401.Code == 401 && NoStore(a401) && a401x.Code == 401 && a401x.Body == a401.Body, "未認証は401・no-store（存在確認より先）");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{adm.Id}"); limited.ResetCsrf();
            Check((await limited.Get(Path(E1))).Code == 403, "限定Cookie(" + kind + ")は管理者本人でも403");
        }
        var dis = await h.SeedUser("gdis", admin: true); var (cd, _) = await h.Login(dis);
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false; await d.SaveChangesAsync(); });
        Check((await cd.Get(Path(E1))).Code == 401, "停止中のユーザーは401");

        var cadm = await Who(h, adm, Early); var cmgr = await Who(h, mgr, Early); var cmgr2 = await Who(h, mgr2, Early); var cp1 = await Who(h, p1, Early); var cnp = await Who(h, np, Early);
        var before = await State(h);

        // ---- 同じ404（不明・Hidden非管理者・長すぎるID・別イベントの担当管理者は管理者として見えるので除く） ----------------------------------------
        var denied = new List<(string Label, Resp R)>
        {
            ("不明なイベント（全体管理者）", await cadm.Get(Path("nonexistent"))), ("不明なイベント（一般）", await cnp.Get(Path("nonexistent"))), ("Hiddenイベントの参加者", await cp1.Get(Path(EH))),
            ("Hiddenイベントの非参加者", await cnp.Get(Path(EH))), ("Hiddenイベントの別イベント担当管理者", await cmgr2.Get(Path(EH))), ("長すぎるID", await cadm.Get(Path(new string('x', 300))))
        };
        foreach (var (label, r) in denied)
            Check(r.Code == 404 && NoStore(r) && r.Body == denied[0].R.Body && r.Headers == denied[0].R.Headers, label + "は同じ404（本文・ヘッダー同一・no-store）");
        Check(denied.All(x => !x.R.Body.Contains("合成")), "404の本文にイベント・氏名を含まない");
        Check((await cmgr.Get(Path(EH))).Code == 200 && (await cadm.Get(Path(EH))).Code == 200, "Hiddenイベントは管理者（担当・全体）だけが読める");
        Check((await cadm.Get(Path(E1) + "?x=1")).Code == 400 && (await cadm.Send(HttpMethod.Get, Path(E1), "x", sendOrigin: false, csrfHeader: false)).Code == 400, "クエリ文字列・本文は400");
        Check((await cadm.Post(Path(E1), new { })).Code is 404 or 405 or 400 && (await cadm.Send(HttpMethod.Put, Path(E1), "{}")).Code is 404 or 405 or 400 && (await cadm.Send(HttpMethod.Delete, Path(E1), null)).Code is 404 or 405 or 400, "GET以外では進行を返さない（このPRに書込みAPIはない）");

        // ---- 未開始（進行状態なし）：現在のタイムテーブルから当初計画を計算。管理者・参加者の投影 --------------------------------------------------
        var m1 = await cmgr.Get(Path(E1)); var a1 = await cadm.Get(Path(E1)); var u1 = await cp1.Get(Path(E1)); var n1 = await cnp.Get(Path(E1));
        Check(m1.Code == 200 && NoStore(m1) && a1.Code == 200 && m1.Body == a1.Body, "担当管理者と全体管理者は同じ内容の200（no-store）");
        var jm = m1.Json(); var ju = u1.Json(); var jn = n1.Json();
        Check(Same(jm, Common.Concat(ManagerOnly).ToArray()) && jm.GetProperty("view").GetString() == "manager", "管理者投影のキー集合（共通＋rows・nextAction・canRecord・target・proposal）");
        Check(Same(ju, Common) && ju.GetProperty("view").GetString() == "participant" && Same(jn, Common), "参加者投影のキー集合は共通だけ（管理者キーが一切ない）");
        Check(!ManagerOnly.Where(k => k != "target").Any(k => u1.Body.Contains("\"" + k + "\"")) && !u1.Body.Contains("artist") && !u1.Body.Contains("prepInput") && !u1.Body.Contains("shorten") && !u1.Body.Contains("estimable"), "参加者の本文に管理者のキー・値が出ない");
        Check(jm.GetProperty("eventDay").GetBoolean() && !jm.GetProperty("started").GetBoolean() && jm.GetProperty("version").GetInt64() == 0 && S(jm, "serverNow") == Early, "未開始：eventDay・started=false・version=0・serverNow（UTCミリ秒）");
        Check(await h.Db(async d => await d.EventProgressStates.CountAsync()) == 0 && before == await State(h), "読取は進行状態を作らず何も書かない");
        var rows = jm.GetProperty("rows").EnumerateArray().ToArray();
        Check(rows.Length == 5 && S(rows[0], "partId") == "opening" && S(rows[1], "partId") == E1 + ":p1" && S(rows[2], "partId") == E1 + ":mc" && S(rows[4], "partId") == E1 + ":p3", "行：開場・曲・進行・曲・曲（削除済みの曲は含まない）");
        Check(rows.All(r => Same(r, "partId", "kind", "title", "artist", "icon", "status", "prepSeconds", "lengthSeconds", "prepInput", "points", "shorten", "estimable") && r.GetProperty("status").GetString() == "waiting" && r.GetProperty("points").EnumerateArray().All(p => Same(p, "point", "original", "latest", "actual") && p.GetProperty("actual").ValueKind == JsonValueKind.Null && S(p, "original") == S(p, "latest"))), "行のキー集合・未開始は全て waiting・実績null・当初＝最新");
        Check(S(Pt(Row(jm, E1, "p1"), "PrepStart"), "original") == "2026-10-26T10:00:00.000Z" && S(Pt(Row(jm, E1, "p1"), "Start"), "original") == "2026-10-26T10:10:00.000Z" && S(Pt(Row(jm, E1, "p1"), "End"), "original") == "2026-10-26T10:14:30.000Z", "曲の当初計画（準備開始・演奏開始・終了）");
        Check(Row(jm, E1, "mc").GetProperty("points").GetArrayLength() == 2 && Row(jm, E1, "opening").GetProperty("points").GetArrayLength() == 2 && Row(jm, E1, "mc").GetProperty("prepSeconds").ValueKind == JsonValueKind.Null && Row(jm, E1, "p1").GetProperty("points").GetArrayLength() == 3, "曲は3点、開場・進行は2点（準備なし）");
        Check(S(Pt(Row(jm, E1, "p3"), "End"), "original") == "2026-10-26T10:26:30.000Z" && S(jm, "target") == "2026-10-26T10:26:30.000Z", "target＝PlannedEndAtがなければ当初の最終終了");
        var cur = jm.GetProperty("current"); var nxt = jm.GetProperty("next");
        Check(S(cur, "partId") == "opening" && S(cur, "kind") == "opening" && S(cur, "phase") == "waiting" && S(cur, "target") == "2026-10-26T09:00:00.000Z" && S(cur, "targetKind") == "Start" && Same(cur, "partId", "kind", "title", "phase", "target", "targetKind"), "現在：開場の開始待ち（目標＝開場の開始）");
        Check(S(nxt, "partId") == E1 + ":p1" && S(nxt, "kind") == "song" && S(nxt, "prepStart") == "2026-10-26T10:00:00.000Z" && S(nxt, "start") == "2026-10-26T10:10:00.000Z" && S(nxt, "end") == "2026-10-26T10:14:30.000Z" && Same(nxt, "partId", "kind", "title", "prepStart", "start", "end"), "次：最初の曲（準備開始・開始・終了）");
        var na = jm.GetProperty("nextAction");
        Check(S(na, "partId") == "opening" && S(na, "point") == "Start" && S(na, "label") == "開始" && na.GetProperty("also").ValueKind == JsonValueKind.Null && Same(na, "partId", "point", "label", "also") && jm.GetProperty("canRecord").GetBoolean(), "次の操作：開場の開始（canRecord）");
        Check(jm.GetProperty("health").GetProperty("deltaMs").GetInt64() == 0 && !jm.GetProperty("health").GetProperty("behind").GetBoolean() && Same(jm.GetProperty("health"), "deltaMs", "behind"), "開催前のhealthは遅れなし");
        Check(ju.GetProperty("mine").GetArrayLength() == 1 && S(ju.GetProperty("mine")[0], "partId") == E1 + ":p1" && S(ju.GetProperty("mine")[0], "title") == "合成の曲1" && S(ju.GetProperty("mine")[0], "prepStart") == "2026-10-26T10:00:00.000Z" && S(ju.GetProperty("mine")[0], "start") == "2026-10-26T10:10:00.000Z" && Same(ju.GetProperty("mine")[0], "partId", "title", "prepStart", "start") && jn.GetProperty("mine").GetArrayLength() == 0, "自分の出番：割り当てられた曲だけ（非参加者は空）");
        Check(!new[] { u1.Body, n1.Body, m1.Body }.Any(b => b.Contains(SecretName) || b.Contains("example.invalid") || b.Contains("合成 全体管理者")) && !h.Logs.Text.Contains(SecretName), "氏名・メールをどの投影にもログにも出さない");
        // 準備0秒の曲 s2（曲自身の設定0）。当初計画の準備開始＝演奏開始。
        Check(Row(jm, E1, "p2").GetProperty("prepSeconds").GetInt32() == 0 && S(Pt(Row(jm, E1, "p2"), "PrepStart"), "original") == S(Pt(Row(jm, E1, "p2"), "Start"), "original") && Row(jm, E1, "p2").GetProperty("prepInput").GetInt32() == 0 && Row(jm, E1, "p1").GetProperty("prepInput").ValueKind == JsonValueKind.Null && Row(jm, E1, "p1").GetProperty("prepSeconds").GetInt32() == 600, "準備null（イベント既定600秒）と0（準備なし）の区別");
        Check(Row(jm, E1, "p1").GetProperty("estimable").GetBoolean() && Row(jm, E1, "mc").GetProperty("estimable").GetBoolean() && !Row(jm, E1, "opening").GetProperty("estimable").GetBoolean(), "見積可：曲・進行（開場は不可）");

        // 開催日の遅れ（未開始でも当初の最初の点を過ぎれば遅れ）
        var late = await (await Who(h, mgr, "2026-10-26T09:30:00.000Z")).Get(Path(E1));
        Check(late.Json().GetProperty("health").GetProperty("deltaMs").GetInt64() == 1_800_000 && late.Json().GetProperty("health").GetProperty("behind").GetBoolean(), "未開始で最初の点を30分過ぎるとhealth=30分の遅れ");

        // ---- eventDay の境界（日本時間：開催日0:00〜翌日の終わり） -----------------------------------------------------------------
        async Task<(bool Day, JsonElement J)> Day(Seed who, string now) { var j = (await (await Who(h, who, now)).Get(Path(E1))).Json(); return (j.GetProperty("eventDay").GetBoolean(), j); }
        var (b1, j1) = await Day(adm, "2026-10-25T14:59:59.999Z"); var (b2, _) = await Day(adm, "2026-10-25T15:00:00.000Z");
        var (b3, _) = await Day(adm, "2026-10-27T14:59:59.999Z"); var (b4, j4) = await Day(adm, "2026-10-27T15:00:00.000Z");
        Check(!b1 && b2 && b3 && !b4, "eventDay：開催日(JST)0:00の1ミリ秒前は偽・ちょうどで真／翌日(JST)の終わりの1ミリ秒前は真・ちょうどで偽");
        Check(Same(j1, "view", "serverNow", "eventDay") && Same(j4, "view", "serverNow", "eventDay") && j1.GetProperty("view").GetString() == "manager", "eventDay:false は view・serverNow・eventDay だけ");
        var (_, jp) = await Day(np, "2026-10-25T14:59:59.999Z");
        Check(Same(jp, "view", "serverNow", "eventDay") && jp.GetProperty("view").GetString() == "participant" && S(jp, "serverNow") == "2026-10-25T14:59:59.999Z", "参加者の eventDay:false も同じ最小の形（serverNowはミリ秒）");

        // ---- 凍結後（PlanJson）＋実績：繰上げ・ミリ秒保持 ---------------------------------------------------------------------------
        await Freeze(h, E2, adm, version: 3, marks:
        [
            ("opening", "Start", "2026-10-26T09:00:00.000Z"), ("opening", "End", "2026-10-26T09:50:00.000Z"),
            ("p1", "PrepStart", "2026-10-26T09:50:00.000Z"), ("p1", "Start", "2026-10-26T10:00:00.250Z")
        ]);
        // 凍結後にタイムテーブルを変えても、読取は凍結済みの計画だけを使う。
        await h.Db(async d => { var s = await d.Songs.SingleAsync(x => x.Id == E2 + ":s1"); s.Title = "変更後の曲名"; s.PerformanceSeconds = 999; await d.SaveChangesAsync(); });
        var w = await (await Who(h, mgr, "2026-10-26T10:01:00.000Z")).Get(Path(E2)); var jw = w.Json();
        Check(w.Code == 200 && jw.GetProperty("started").GetBoolean() && jw.GetProperty("version").GetInt64() == 3, "凍結後：started・版は運営版");
        var wp1 = Row(jw, E2, "p1");
        Check(S(Row(jw, E2, "p1"), "title") == "合成の曲1" && wp1.GetProperty("lengthSeconds").GetInt32() == 270, "凍結後の計画は変更後のタイムテーブルを反映しない");
        Check(S(Pt(wp1, "PrepStart"), "original") == "2026-10-26T10:00:00.000Z" && S(Pt(wp1, "PrepStart"), "latest") == "2026-10-26T09:50:00.000Z" && S(Pt(wp1, "PrepStart"), "actual") == "2026-10-26T09:50:00.000Z" &&
              S(Pt(wp1, "Start"), "actual") == "2026-10-26T10:00:00.250Z" && S(Pt(wp1, "Start"), "latest") == "2026-10-26T10:00:00.250Z" && S(Pt(wp1, "Start"), "original") == "2026-10-26T10:10:00.000Z" &&
              S(Pt(wp1, "End"), "latest") == "2026-10-26T10:04:30.250Z" && S(Pt(wp1, "End"), "original") == "2026-10-26T10:14:30.000Z" && Pt(wp1, "End").GetProperty("actual").ValueKind == JsonValueKind.Null, "点ごとの当初・最新・実績（繰上げ。ミリ秒を保持）");
        Check(S(Pt(Row(jw, E2, "mc"), "Start"), "latest") == "2026-10-26T10:04:30.250Z" && S(Pt(Row(jw, E2, "mc"), "End"), "latest") == "2026-10-26T10:06:30.250Z" && S(Pt(Row(jw, E2, "p3"), "End"), "latest") == "2026-10-26T10:16:30.250Z" && S(Pt(Row(jw, E2, "p3"), "End"), "original") == "2026-10-26T10:26:30.000Z", "後続の最新予定は繰り上がり、当初は変わらない");
        Check(Row(jw, E2, "opening").GetProperty("status").GetString() == "done" && wp1.GetProperty("status").GetString() == "performing" && Row(jw, E2, "mc").GetProperty("status").GetString() == "waiting" && !Row(jw, E2, "p1").GetProperty("estimable").GetBoolean(), "状態：完了／演奏中／待機。演奏開始済みの曲は見積不可");
        var cw = jw.GetProperty("current");
        Check(S(cw, "partId") == E2 + ":p1" && S(cw, "phase") == "performing" && S(cw, "target") == "2026-10-26T10:04:30.250Z" && S(cw, "targetKind") == "End" && S(jw.GetProperty("next"), "partId") == E2 + ":mc" && S(jw.GetProperty("next"), "start") == "2026-10-26T10:04:30.250Z" && jw.GetProperty("next").GetProperty("prepStart").ValueKind == JsonValueKind.Null, "現在：演奏中（目標＝終了の最新予定）・次：進行（prepStartなし）");
        var nw = jw.GetProperty("nextAction");
        Check(S(nw, "point") == "End" && S(nw, "label") == "終了＋合成のMCの開始" && S(nw.GetProperty("also"), "partId") == E2 + ":mc" && S(nw.GetProperty("also"), "point") == "Start" && Same(nw.GetProperty("also"), "partId", "point"), "次の操作：終了＋次の進行の開始（同時刻の連鎖）");
        Check(jw.GetProperty("health").GetProperty("deltaMs").GetInt64() == -599_750 && !jw.GetProperty("health").GetProperty("behind").GetBoolean(), "health＝当初計画との差（早い＝負・ミリ秒）");
        var up = await (await Who(h, p1, "2026-10-26T10:01:00.000Z")).Get(Path(E2)); var jup = up.Json();
        Check(Same(jup, Common) && S(jup.GetProperty("mine")[0], "prepStart") == "2026-10-26T09:50:00.000Z" && S(jup.GetProperty("mine")[0], "start") == "2026-10-26T10:00:00.250Z" && S(jup.GetProperty("current"), "partId") == E2 + ":p1", "参加者投影も最新予定（自分の出番の準備開始・開始）");

        // ---- 遅れ：準備開始が遅れた場合 ---------------------------------------------------------------------------------------------
        await Freeze(h, E3, adm, marks: [("opening", "Start", "2026-10-26T09:00:00.000Z"), ("opening", "End", "2026-10-26T10:00:00.000Z"), ("p1", "PrepStart", "2026-10-26T10:05:00.000Z")]);
        var jl = (await (await Who(h, mgr, "2026-10-26T10:12:00.000Z")).Get(Path(E3))).Json();
        Check(S(jl.GetProperty("current"), "phase") == "prep" && S(jl.GetProperty("current"), "targetKind") == "Start" && S(jl.GetProperty("current"), "target") == "2026-10-26T10:15:00.000Z" && S(jl.GetProperty("nextAction"), "label") == "演奏開始", "準備中：目標＝準備開始＋準備秒の演奏開始");
        Check(jl.GetProperty("health").GetProperty("deltaMs").GetInt64() == 300_000 && jl.GetProperty("health").GetProperty("behind").GetBoolean() && S(Pt(Row(jl, E3, "mc"), "Start"), "latest") == "2026-10-26T10:19:30.000Z", "準備開始が5分遅れ→health=5分・後続も遅れる");
        var jl2 = (await (await Who(h, mgr, "2026-10-26T10:20:00.000Z")).Get(Path(E3))).Json();
        Check(jl2.GetProperty("health").GetProperty("deltaMs").GetInt64() == 600_000, "記録がなくても予定を過ぎれば遅れが増える（now−当初の演奏開始）");

        // ---- 見積（準備null／0・進行の所要時間・演奏は変えない）と方針 ---------------------------------------------------------------------
        await Freeze(h, E4, adm, marks: [("opening", "Start", "2026-10-26T09:00:00.000Z"), ("opening", "End", "2026-10-26T10:00:00.000Z")],
            estimates: [("p1", 0, null), ("mc", null, 30), ("p2", 600, null), ("p3", null, 777)]);
        await h.Db(async d =>
        {
            d.EventShorteningPolicies.Add(new EventShorteningPolicy { EventId = E4, PartId = E4 + ":p1", Scope = "Live", AllowPrep = true, MinPrepSeconds = 120 });
            d.EventShorteningPolicies.Add(new EventShorteningPolicy { EventId = E4, PartId = E4 + ":mc", Scope = "Live", AllowDuration = true, MinDurationSeconds = 30 });
            d.EventShorteningPolicies.Add(new EventShorteningPolicy { EventId = E4, PartId = E4 + ":p2", Scope = "Plan", AllowPrep = true, MinPrepSeconds = 10 });
            await d.SaveChangesAsync();
        });
        var re = await (await Who(h, mgr, "2026-10-26T10:00:00.000Z")).Get(Path(E4)); var je = re.Json();
        Check(re.Code == 200 && Row(je, E4, "p1").GetProperty("prepSeconds").GetInt32() == 0 && Row(je, E4, "p1").GetProperty("prepInput").GetInt32() == 0 && S(Pt(Row(je, E4, "p1"), "Start"), "latest") == "2026-10-26T10:00:00.000Z" && S(Pt(Row(je, E4, "p1"), "Start"), "original") == "2026-10-26T10:10:00.000Z", "準備0の見積：最新の演奏開始が準備開始と同時刻（当初は変わらない）");
        var ne = je.GetProperty("nextAction"); var ce = je.GetProperty("current");
        Check(S(ne, "partId") == E4 + ":p1" && S(ne, "point") == "Start" && S(ne, "label") == "演奏開始" && S(ne.GetProperty("also"), "partId") == E4 + ":p1" && S(ne.GetProperty("also"), "point") == "PrepStart" && S(ce, "phase") == "waiting" && S(ce, "targetKind") == "Start", "最新の準備が0秒で準備開始が未記録なら、次の操作は演奏開始（準備開始を同時記録）");
        Check(S(Pt(Row(je, E4, "mc"), "End"), "latest") == "2026-10-26T10:05:00.000Z" && Row(je, E4, "mc").GetProperty("lengthSeconds").GetInt32() == 30, "進行の所要時間の見積が連鎖する");
        Check(S(Pt(Row(je, E4, "p2"), "Start"), "latest") == "2026-10-26T10:15:00.000Z" && Row(je, E4, "p2").GetProperty("prepSeconds").GetInt32() == 600 && Row(je, E4, "p2").GetProperty("prepInput").GetInt32() == 600, "準備0の曲に準備600秒の見積");
        Check(Row(je, E4, "p3").GetProperty("prepSeconds").GetInt32() == 60 && Row(je, E4, "p3").GetProperty("prepInput").GetInt32() == 60 && Row(je, E4, "p3").GetProperty("lengthSeconds").GetInt32() == 270 && S(Pt(Row(je, E4, "p3"), "Start"), "latest") == "2026-10-26T10:20:30.000Z" && S(Pt(Row(je, E4, "p3"), "End"), "latest") == "2026-10-26T10:25:00.000Z", "準備null＝計画のまま（60秒）。曲の演奏時間の見積は読まない");
        var sh = (JsonElement r) => r.GetProperty("shorten");
        Check(sh(Row(je, E4, "p1")).GetProperty("allow").GetBoolean() && sh(Row(je, E4, "p1")).GetProperty("minSeconds").GetInt32() == 120 && sh(Row(je, E4, "mc")).GetProperty("allow").GetBoolean() && sh(Row(je, E4, "mc")).GetProperty("minSeconds").GetInt32() == 30 &&
              sh(Row(je, E4, "p2")).ValueKind == JsonValueKind.Null && sh(Row(je, E4, "opening")).ValueKind == JsonValueKind.Null, "短縮の可否は当日(Live)の方針だけ（事前計画のPlanは使わない）。曲は準備・進行は所要時間");
        var ue = await (await Who(h, p1, "2026-10-26T10:00:00.000Z")).Get(Path(E4));
        Check(Same(ue.Json(), Common) && !ue.Body.Contains("minSeconds") && S(ue.Json().GetProperty("mine")[0], "start") == "2026-10-26T10:00:00.000Z", "参加者へ方針・見積の内訳は出さない（最新の出番だけ）");

        // ---- 日付跨ぎ（日本時間 0:00 を跨ぐ進行） ----------------------------------------------------------------------------------------
        await Freeze(h, E5, adm, marks: [("opening", "Start", "2026-10-26T14:00:00.000Z"), ("opening", "End", "2026-10-26T14:50:00.000Z"), ("p1", "PrepStart", "2026-10-26T14:50:00.000Z"), ("p1", "Start", "2026-10-26T15:00:00.123Z")]);
        var jx = (await (await Who(h, mgr, "2026-10-26T15:02:00.000Z")).Get(Path(E5))).Json();
        Check(jx.GetProperty("eventDay").GetBoolean() && S(Pt(Row(jx, E5, "mc"), "Start"), "latest") == "2026-10-26T15:04:30.123Z" && S(Pt(Row(jx, E5, "p3"), "End"), "latest") == "2026-10-26T15:16:30.123Z", "日付跨ぎ：日本時間0時を過ぎても連鎖して計算し、時刻はUTCで返す");
        var jx2 = (await (await Who(h, mgr, "2026-10-27T14:59:59.999Z")).Get(Path(E5))).Json();
        Check(jx2.GetProperty("eventDay").GetBoolean() && jx2.GetProperty("health").GetProperty("deltaMs").GetInt64() > 0, "日付跨ぎ：翌日(JST)の終わりまで操作期間");

        // ---- 保存データの不正は422（固定文・内容を出さない） --------------------------------------------------------------------------------
        await Freeze(h, E6, adm, planJson: "{}");
        var bad = await (await Who(h, mgr, "2026-10-26T10:00:00.000Z")).Get(Path(E6));
        Check(bad.Code == 422 && NoStore(bad) && !bad.Body.Contains("PlanJson") && !bad.Body.Contains("合成") && !bad.Body.Contains("SQL"), "凍結済みの計画が空・不正なら422（固定文）");
        var badPlan = (await PlanOf(h, E7)).Serialize().Replace("\"v\":1", "\"v\":2");
        await Freeze(h, E7, adm, planJson: badPlan);
        Check((await (await Who(h, mgr, "2026-10-26T10:00:00.000Z")).Get(Path(E7))).Code == 422, "計画の版が違えば422");
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == EW)).OpensAt = "2026-10-26T10:30:00.000Z"; await d.SaveChangesAsync(); });
        var ew = await (await Who(h, mgr, "2026-10-26T10:00:00.000Z")).Get(Path(EW));
        Check(ew.Code == 422 && !ew.Body.Contains("合成"), "未開始でタイムテーブルが計算できない（開場が開始より後）なら422");

        // ---- 全体の確認 -----------------------------------------------------------------------------------------------------------------
        Check(!h.Logs.Text.Contains(SecretName) && !h.Logs.Text.Contains("example.invalid"), "ログに氏名・メールを出さない");

        // ---- 流量制限（ユーザー別 60回/分） ----------------------------------------------------------------------------------------------------
        var lim = await h.SeedUser("glim", admin: true); var clim = await Who(h, lim, Early);
        var snap = await State(h);
        var ok = 0; Resp? limited429 = null;
        for (var i = 0; i < 70; i++) { var r = await clim.Get(Path(E1)); if (r.Code == 200) ok++; else { limited429 = r; break; } }
        Check(ok == 60 && limited429 is { Code: 429 } && NoStore(limited429) && snap == await State(h), "ユーザー別の読取制限（61回目から429・no-store・何も書かない）");
        Check((await (await Who(h, mgr, Early)).Get(Path(E1))).Code == 200, "他のユーザーは影響されない");
        h.Clock.Advance(TimeSpan.FromMinutes(2));
        Check((await clim.Get(Path(E1))).Code == 200, "窓が過ぎれば再び読める");

        Harness.ReadOptions = o => o.IpPermitLimit = 3;
        try
        {
            await using var h2 = await Harness.StartAsync();
            var x1 = await h2.SeedUser("gx1", admin: true); var x2 = await h2.SeedUser("gx2", admin: true); await SeedEvent(h2, "pg-i");
            var (c1, _) = await h2.Login(x1); var (c2, _) = await h2.Login(x2);
            var codes = new List<int> { (await c1.Get(Path("pg-i"))).Code, (await c2.Get(Path("pg-i"))).Code, (await c1.Get(Path("pg-i"))).Code };
            var fourth = await c2.Get(Path("pg-i"));
            Check(codes.All(x => x == 200) && fourth.Code == 429 && NoStore(fourth), "IP別の読取制限（4回目から429・no-store）");
        }
        finally { Harness.ReadOptions = null; }
        Console.WriteLine($"  当日進行の読取API: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
