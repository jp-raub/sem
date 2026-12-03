using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using static Checks;
using static RecordSeeds;
using static Seeds;

/// <summary>短縮案の承認API（POST /api/ui/events/{id}/progress/shortening/approve。WP20 PR④）の補助。</summary>
static class ShorteningSeeds
{
    internal static string SPath(string e) => $"/api/ui/events/{e}/progress/shortening/approve";
    internal static string Hex64(char c) => new(c, 64);

    internal static Task<Resp> Apr(Client c, string e, string token, long expected, string? op = null) =>
        c.Post(SPath(e), new Dictionary<string, object?> { ["operationId"] = op ?? Op(), ["expectedVersion"] = expected, ["proposalToken"] = token });
    internal static Task<Resp> RawS(Client c, string e, string json) => c.Send(HttpMethod.Post, SPath(e), json);

    /// <summary>管理者投影の proposal。</summary>
    internal static async Task<JsonElement> Proposal(Client c, string e) => (await c.Get(Path(e))).Json().GetProperty("proposal").Clone();
    internal static async Task<string> Token(Client c, string e) => (await Proposal(c, e)).GetProperty("token").GetString()!;
    internal static string[] CutText(JsonElement cuts) => cuts.EnumerateArray().Select(x => x.GetProperty("partId").GetString() + "|" + x.GetProperty("field").GetString() + "|" + x.GetProperty("beforeSeconds").GetInt32() + ">" + x.GetProperty("afterSeconds").GetInt32()).ToArray();

    internal static Task Policy(Harness h, string e, string part, bool allowPrep, int minPrep, bool allowDuration, int minDuration) => h.Db(async d =>
    {
        d.EventShorteningPolicies.Add(new EventShorteningPolicy { EventId = e, PartId = Pid(e, part), Scope = "Live", AllowPrep = allowPrep, MinPrepSeconds = minPrep, AllowDuration = allowDuration, MinDurationSeconds = minDuration });
        await d.SaveChangesAsync();
    });

    /// <summary>遅れた進行（p1 の準備開始が 10:03:00＝3分遅れ）。凍結済み（版1）。mc の進行の所要時間（最短60秒）・p3 の準備（最短0秒）が短縮可能。
    /// 曲 p2 の所要時間は（許可されていても）対象外、開始済みの p1 の準備も対象外。目標 10:26:30・最新の最終終了 10:29:30（遅れ180秒）。</summary>
    internal static async Task SeedLate(Harness h, string e, Seed actor, Seed admin, bool mcEstimate = false)
    {
        await SeedEvent(h, e, admins: [admin]);
        await Freeze(h, e, actor, marks: [("p1", "PrepStart", "2026-10-26T10:03:00.000Z")], estimates: mcEstimate ? [("mc", null, 120)] : null);
        await Policy(h, e, "mc", false, 0, true, 60);
        await Policy(h, e, "p3", true, 0, false, 270);
        await Policy(h, e, "p2", false, 0, true, 10); // 曲の所要時間の許可は読まれない
        await Policy(h, e, "p1", true, 0, false, 270); // 開始済みの行は対象外
    }

    /// <summary>終了予定を 10:25:30 に前倒した未開始のイベント（目標 10:25:30・最新の最終終了 10:26:30＝遅れ60秒）。p3 の準備（最短0）が短縮可能。frozen なら版1で凍結済み。</summary>
    internal static async Task SeedPlanned(Harness h, string e, Seed actor, Seed admin, bool frozen)
    {
        await SeedEvent(h, e, admins: [admin]);
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == e).ExecuteUpdateAsync(u => u.SetProperty(x => x.PlannedEndAt, "2026-10-26T10:25:30.000Z")));
        if (frozen) await Freeze(h, e, actor);
        await Policy(h, e, "p3", true, 0, false, 270);
    }

    /// <summary>（版, 見積の行数, 承認の操作記録, 承認の監査, 進行状態の行数）。</summary>
    internal static async Task<(long Version, int Estimates, int Ops, int Audits, int States)> SCounts(Harness h, string e) => await h.Db(async d =>
        ((await d.EventProgressStates.AsNoTracking().Where(x => x.EventId == e).Select(x => (long?)x.RowVersion).SingleOrDefaultAsync()) ?? 0,
         await d.ProgressEstimates.CountAsync(x => x.EventId == e), await d.ShorteningOperations.CountAsync(x => x.EventId == e && x.Kind == "Approve"),
         await d.Audits.CountAsync(x => x.Action == "ShorteningApproved" && x.EntityId == e), await d.EventProgressStates.CountAsync(x => x.EventId == e)));
}

/// <summary>
/// 短縮案（GET …/progress の管理者投影の proposal）と承認API（WP20 PR④）の検査。実HTTP経路・合成DB・偽の時計。
/// 計算：演奏は短縮されない・開始済み／開場／許可なしは対象外・二分探索と繰上げ段差・終了予定の有無・吸収不能の残量・token。
/// API：権限（同一404）・入力境界・各409（operationId／notEventDay／versionChanged／proposalChanged／noCuts）・冪等・当初計画の凍結と不変・承認後もhealth不変・強制失敗の全体巻戻し・内容の非漏えい。
/// </summary>
static class ShorteningChecks
{
    static DateTimeOffset T(string iso) => At(iso);
    static string F(DateTimeOffset v) => ProgressCalculator.Format(v);
    static ProgressMark Mk(string part, string point, string at) => new() { EventId = "e", PartId = part, Point = point, At = at, ActorId = "a", OperationId = "o" };
    static EventShorteningPolicy Pol(string part, bool prep, int minPrep, bool dur, int minDur) => new() { EventId = "e", PartId = part, Scope = "Live", AllowPrep = prep, MinPrepSeconds = minPrep, AllowDuration = dur, MinDurationSeconds = minDur };
    static ProgressEstimate Es(string part, int? prep, int? duration) => new() { EventId = "e", PartId = part, PrepSeconds = prep, DurationSeconds = duration };

    // 開始 10:00。s1（準備600秒＝既定・演奏270秒）→ MC（120秒）→ s2（準備0・演奏270秒）→ s3（準備60・演奏270秒）。round なら曲は分単位に切り上げ。opening なら開場 09:30。
    static ProgressPlan PlanFor(bool round, string? plannedEnd = null, bool opening = false)
    {
        var e = new SessionEvent { Id = "e", ScheduledDate = "2026-10-26T10:00:00.000Z", OpensAt = opening ? "2026-10-26T09:30:00.000Z" : null, RoundStarts = round, DefaultPrepSeconds = 600, PlannedEndAt = plannedEnd };
        var songs = new[]
        {
            new Song { Id = "s1", EventId = "e", Title = "曲1", Artist = "歌手1", PerformanceSeconds = 270 }, new Song { Id = "s2", EventId = "e", Title = "曲2", Artist = "歌手2", PerformanceSeconds = 270, PrepSeconds = 0 },
            new Song { Id = "s3", EventId = "e", Title = "曲3", Artist = "歌手3", PerformanceSeconds = 270, PrepSeconds = 60 }
        };
        var parts = new[]
        {
            new TimePart { Id = "p1", EventId = "e", Kind = "Song", SongId = "s1", SortOrder = 1 }, new TimePart { Id = "mc", EventId = "e", Kind = "Transition", Name = "MC", DurationSeconds = 120, SortOrder = 2 },
            new TimePart { Id = "p2", EventId = "e", Kind = "Song", SongId = "s2", SortOrder = 3 }, new TimePart { Id = "p3", EventId = "e", Kind = "Song", SongId = "s3", SortOrder = 4 }
        };
        return ProgressPlan.FromTimetable(e, TimetableCalculator.Calculate(e, parts, songs), songs.ToDictionary(x => x.Id));
    }

    static ShorteningProposal Build(ProgressPlan plan, ProgressMark[] marks, ProgressEstimate[] estimates, EventShorteningPolicy[] policies, long version = 1) => ShorteningCalculator.Build("e", version, plan, marks, estimates, policies);
    static string[] Cuts(ShorteningProposal p) => p.Cuts.Select(c => c.PartId + "|" + c.Field + "|" + c.BeforeSeconds + ">" + c.AfterSeconds).ToArray();

    static void PureChecks()
    {
        var late = new[] { Mk("p1", "PrepStart", "2026-10-26T10:03:00.000Z") }; // 3分遅れ（RoundStarts=false）
        // ---- 先頭から順に・曲は準備だけ・進行は所要時間だけ・演奏は短縮されない -------------------------------------------------------------------
        var plan = PlanFor(false);
        var p1 = Build(plan, late, [], [Pol("p1", true, 0, true, 0), Pol("mc", false, 0, true, 60), Pol("p2", false, 0, true, 0), Pol("p3", true, 0, true, 0)]);
        Check(Cuts(p1).SequenceEqual(["mc|duration|120>60", "p3|prep|60>0"]) && p1.DelaySeconds == 180 && p1.AbsorbedSeconds == 120 && p1.RemainingSeconds == 60 && F(p1.Target!.Value) == "2026-10-26T10:26:30.000Z", "先頭から順に削る（進行は所要時間・曲は準備だけ・最短まで）・吸収できない残量が出る");
        Check(p1.Cuts.All(c => c.Field is "prep" or "duration") && !p1.Cuts.Any(c => c.PartId is "p2" or "p1" && c.Field == "duration"), "曲の演奏（Duration）は短縮案に出ない（曲に所要時間の許可があっても無視する）");
        // 開始済みの行・許可なし・開場は対象外
        var p2 = Build(plan, late, [], [Pol("p1", true, 0, false, 0), Pol("mc", false, 0, false, 60), Pol("p3", false, 0, false, 0)]);
        Check(p2.Cuts.Length == 0 && p2.RemainingSeconds == 180 && p2.AbsorbedSeconds == 0, "開始済みの行（準備開始だけでも）・許可なしの行は対象外（残りは吸収できない）");
        var p3 = Build(plan, [late[0], Mk("p3", "Start", "2026-10-26T10:25:00.000Z")], [], [Pol("mc", false, 0, true, 60), Pol("p3", true, 0, false, 0)]);
        Check(Cuts(p3).SequenceEqual(["mc|duration|120>60"]), "いずれかの点が記録済みの行（p3 の演奏開始）は準備を削らない");
        var open = PlanFor(false, opening: true);
        var po = Build(open, late, [], [Pol("opening", true, 0, true, 0), Pol("mc", false, 0, true, 60)]);
        Check(open.Rows[0].Kind == "Opening" && Cuts(po).SequenceEqual(["mc|duration|120>60"]), "開場は（方針があっても）対象外");
        // 最短時間より短くしない・最短が現在値以上なら削らない
        var p4 = Build(plan, late, [], [Pol("mc", false, 0, true, 100)]);
        Check(Cuts(p4).SequenceEqual(["mc|duration|120>100"]) && p4.RemainingSeconds == 160, "最短時間（100秒）より短くしない");
        var p5 = Build(plan, late, [], [Pol("mc", false, 0, true, 120), Pol("p3", true, 60, false, 0), Pol("p2", true, 0, false, 0)]);
        Check(p5.Cuts.Length == 0, "最短＝現在値なら削らない（準備0の曲も削らない）");
        // 見積済みの値が「現在値」になる（見積後の再計算）
        var p6 = Build(plan, late, [Es("mc", null, 90)], [Pol("mc", false, 0, true, 60)]);
        Check(Cuts(p6).SequenceEqual(["mc|duration|90>60"]) && p6.DelaySeconds == 150, "見積済みの所要時間（90秒）が現在値");

        // ---- 目標：終了予定なしは当初最終終了・あれば終了予定 -----------------------------------------------------------------------------------
        Check(F(p1.Target!.Value) == plan.Rows[^1].End && plan.PlannedEndAt is null, "終了予定なしの目標は当初計画の最終終了");
        var pe = PlanFor(false, "2026-10-26T10:20:00.000Z");
        var p7 = Build(pe, late, [], [Pol("mc", false, 0, true, 0)]);
        Check(F(p7.Target!.Value) == "2026-10-26T10:20:00.000Z" && p7.DelaySeconds == 570 && Cuts(p7).SequenceEqual(["mc|duration|120>0"]) && p7.RemainingSeconds == 450, "終了予定があればそれが目標（遅れ＝最新最終終了−目標）");
        var pl = Build(PlanFor(false, "2026-10-26T10:40:00.000Z"), late, [], [Pol("mc", false, 0, true, 0)]);
        Check(pl.DelaySeconds == 0 && pl.Cuts.Length == 0 && pl.RemainingSeconds == 0, "目標より早ければ遅れ0・削らない");
        var pf = Build(plan, [late[0], Mk("p1", "Start", "2026-10-26T10:13:00.250Z")], [], [Pol("mc", false, 0, true, 60)], 3);
        Check(pf.DelaySeconds == 181, "遅れは秒切上げ（180.25秒→181秒）");

        // ---- 二分探索と繰上げ段差（RoundStarts=true） ---------------------------------------------------------------------------------------------
        var round = PlanFor(true);
        var lateR = new[] { Mk("p1", "PrepStart", "2026-10-26T10:01:00.000Z") }; // 1分遅れ
        var pr = Build(round, lateR, [], [Pol("mc", false, 0, true, 0)]);
        Check(F(pr.Target!.Value) == "2026-10-26T10:27:30.000Z" && pr.DelaySeconds == 60 && Cuts(pr).SequenceEqual(["mc|duration|120>90"]) && pr.AbsorbedSeconds == 60 && pr.RemainingSeconds == 0, "分単位の切上げの段差：30秒削れば60秒回復する（削りすぎない）");
        long EndWith(int seconds) => ProgressCalculator.Calculate(round, lateR, [Es("mc", null, seconds)])[^1].Point("End")!.Latest.UtcTicks;
        Check(EndWith(90) <= T("2026-10-26T10:27:30.000Z").UtcTicks && EndWith(91) > T("2026-10-26T10:27:30.000Z").UtcTicks && EndWith(0) <= EndWith(90), "90秒は目標に収まり91秒は収まらない（最大の秒数を選んでいる）");
        var pr2 = Build(round, [Mk("p1", "PrepStart", "2026-10-26T10:03:00.000Z")], [], [Pol("mc", false, 0, true, 0)]);
        Check(Cuts(pr2).SequenceEqual(["mc|duration|120>0"]) && pr2.RemainingSeconds > 0 && pr2.AbsorbedSeconds < pr2.DelaySeconds, "段差のため最短まで削っても吸収しきれない場合は残量が出る");
        var pr3 = Build(round, lateR, [], [Pol("mc", false, 0, true, 0), Pol("p3", true, 0, false, 0)]);
        Check(Cuts(pr3).SequenceEqual(["mc|duration|120>90"]), "先頭の行で収まれば後ろの行は削らない");

        // ---- 行なし・token ----------------------------------------------------------------------------------------------------------------------
        var emptyEvent = new SessionEvent { Id = "e", ScheduledDate = "2026-10-26T10:00:00.000Z" };
        var empty = Build(ProgressPlan.FromTimetable(emptyEvent, TimetableCalculator.Calculate(emptyEvent, [], []), new Dictionary<string, Song>()), [], [], []);
        Check(empty.Target is null && empty.Cuts.Length == 0 && empty.DelaySeconds == 0 && empty.Token.Length == 64, "行がなければ目標なし・削る枠なし");
        var pol = new[] { Pol("mc", false, 0, true, 60) };
        var t0 = Build(plan, late, [], pol).Token;
        var variants = new[]
        {
            Build(plan, late, [], pol, 2).Token, Build(plan, [late[0], Mk("p1", "Start", "2026-10-26T10:13:00.000Z")], [], pol).Token, Build(plan, late, [Es("mc", null, 90)], pol).Token, Build(plan, late, [], [Pol("mc", false, 0, true, 61)]).Token,
            Build(plan, late, [], [Pol("mc", false, 0, true, 60), Pol("p3", true, 0, false, 0)]).Token, Build(PlanFor(false, "2026-10-26T10:20:00.000Z"), late, [], pol).Token, Build(PlanFor(true), late, [], pol).Token,
            ShorteningCalculator.Build("e2", 1, plan, late, [], pol).Token
        };
        Check(t0.Length == 64 && t0.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && t0 == Build(plan, late, [], pol).Token && variants.All(v => v != t0) && variants.Distinct().Count() == variants.Length, "token＝凍結計画・実績・見積・方針・運営版・イベントのSHA-256（64桁・入力が変わると変わる・同じ入力なら同じ）");
        Check(Build(plan, late, [], [.. pol, new EventShorteningPolicy { EventId = "e", PartId = "mc", Scope = "Plan", AllowDuration = true, MinDurationSeconds = 0 }]).Token == t0, "事前計画（Plan）の方針は入力にしない");
    }

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        PureChecks();
        await using var h = await Harness.StartAsync();
        var adm = await h.SeedUser("sadm", "合成 全体管理者", admin: true); var mgr = await h.SeedUser("smgr", "合成 担当管理者"); var mgr2 = await h.SeedUser("smgr2", "合成 別の担当管理者"); var np = await h.SeedUser("snp", "合成 非管理者"); var part = await h.SeedUser("spart", "合成 参加者");
        const string E1 = "ps-1", E2 = "ps-2", E3 = "ps-3", E4 = "ps-4", E5 = "ps-5", E6 = "ps-6", E7 = "ps-7", E8 = "ps-8", E9 = "ps-9", EOther = "ps-o";
        await ShorteningSeeds.SeedLate(h, E1, mgr, mgr);
        await ShorteningSeeds.SeedLate(h, E3, mgr, mgr);
        await ShorteningSeeds.SeedLate(h, E4, mgr, mgr);
        await ShorteningSeeds.SeedLate(h, E6, mgr, mgr, mcEstimate: true);
        await ShorteningSeeds.SeedPlanned(h, E5, mgr, mgr, frozen: false);
        await ShorteningSeeds.SeedPlanned(h, E7, mgr, mgr, frozen: false);
        await ShorteningSeeds.SeedPlanned(h, E8, mgr, mgr, frozen: true);
        await SeedEvent(h, E2, admins: [mgr]); await SeedEvent(h, E9, admins: [mgr]);
        await SeedEvent(h, EOther, admins: [mgr2]);
        await Assign(h, E1, "s1", part);
        const string T0 = "2026-10-26T10:20:00.000Z"; // 開催日（日本時間19:20）。先頭の開場が未記録なので health は遅れ（当初計画との比較）
        h.Clock.Now = At(T0);
        var anon = h.NewClient();
        var cadm = await Who(h, adm, T0); var cmgr = await Who(h, mgr, T0); var cmgr2 = await Who(h, mgr2, T0); var cnp = await Who(h, np, T0); var cpart = await Who(h, part, T0);
        var logs0 = h.Logs.Lines.Count;
        var others = new List<string>();

        // ---- 短縮案の読取（管理者投影だけ・何も書かない） -------------------------------------------------------------------------------------------------
        var before0 = await State(h);
        var read0 = await cmgr.Get(Path(E1)); var jm = read0.Json(); var prop0 = jm.GetProperty("proposal");
        Check(read0.Code == 200 && Same(prop0, "token", "target", "delaySeconds", "absorbedSeconds", "remainingSeconds", "cuts") && prop0.GetProperty("cuts").EnumerateArray().All(c => Same(c, "partId", "title", "field", "beforeSeconds", "afterSeconds")), "管理者投影の proposal のキー集合");
        Check(prop0.GetProperty("token").GetString()!.Length == 64 && prop0.GetProperty("target").GetString() == "2026-10-26T10:26:30.000Z" && prop0.GetProperty("delaySeconds").GetInt64() == 180 && prop0.GetProperty("absorbedSeconds").GetInt64() == 120 && prop0.GetProperty("remainingSeconds").GetInt64() == 60 &&
              ShorteningSeeds.CutText(prop0.GetProperty("cuts")).SequenceEqual([E1 + ":mc|duration|120>60", E1 + ":p3|prep|60>0"]) && prop0.GetProperty("cuts")[0].GetProperty("title").GetString() == "合成のMC", "遅れ180秒・mc の所要時間120→60・p3 の準備60→0・残り60秒（演奏・開始済みの p1・曲の所要時間の許可は対象外）");
        var pOk = await cpart.Get(Path(E1)); var pJson = pOk.Json();
        Check(pOk.Code == 200 && pJson.GetProperty("view").GetString() == "participant" && !pJson.TryGetProperty("proposal", out _) && !pOk.Body.Contains("proposal") && !pOk.Body.Contains(prop0.GetProperty("token").GetString()!) && !pOk.Body.Contains("beforeSeconds"), "参加者投影に proposal がない（トークン・削減量も出ない）");
        var jadm = (await cadm.Get(Path(E1))).Json();
        Check(jadm.GetProperty("proposal").GetProperty("token").GetString() == prop0.GetProperty("token").GetString() && before0 == await State(h), "全体管理者も同じ案・読取は何も書かない（状態を作らない）");
        var j2 = (await cmgr.Get(Path(E2))).Json().GetProperty("proposal");
        Check(j2.GetProperty("cuts").GetArrayLength() == 0 && j2.GetProperty("delaySeconds").GetInt64() == 0 && j2.GetProperty("remainingSeconds").GetInt64() == 0 && j2.GetProperty("token").GetString()!.Length == 64 && j2.GetProperty("target").GetString() == "2026-10-26T10:26:30.000Z", "遅れも方針もなければ削る枠は空・目標は当初の最終終了（終了予定なし）");

        // ---- 認証・権限 --------------------------------------------------------------------------------------------------
        var tok = prop0.GetProperty("token").GetString()!;
        var a401 = await ShorteningSeeds.Apr(anon, E1, tok, 1);
        Check(a401.Code == 401 && NoStore(a401), "未認証は401・no-store");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{adm.Id}"); limited.ResetCsrf();
            Check((await ShorteningSeeds.Apr(limited, E1, tok, 1)).Code == 403, "限定Cookie(" + kind + ")は管理者本人でも403");
        }
        var dis = await h.SeedUser("sdis", admin: true); var (cd, _) = await h.Login(dis);
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false; await d.SaveChangesAsync(); });
        Check((await ShorteningSeeds.Apr(cd, E1, tok, 1)).Code == 401, "停止中のユーザーは401");
        var before = await State(h);
        var n1 = await ShorteningSeeds.Apr(cnp, E1, tok, 1); var n2 = await ShorteningSeeds.Apr(cmgr2, E1, tok, 1); var n3 = await ShorteningSeeds.Apr(cadm, "nonexistent", tok, 1); var n4 = await ShorteningSeeds.RawS(cnp, E1, "{\"bad\":1}"); var n5 = await ShorteningSeeds.Apr(cpart, E1, tok, 1);
        Check(new[] { n1, n2, n3, n4, n5 }.All(x => x.Code == 404 && NoStore(x) && x.Body == n1.Body && x.Headers == n1.Headers) && before == await State(h), "非管理者・参加者・非担当・不明は同じ404（入力検査より先）・何も書かない");
        others.AddRange([n1.Body, a401.Body]);

        // ---- 入力境界 ------------------------------------------------------------------------------------------------------
        string Body(string op, string version, string token, string extra = "") => "{\"operationId\":" + op + ",\"expectedVersion\":" + version + ",\"proposalToken\":" + token + extra + "}";
        var gop = "\"" + Op() + "\""; var goodTok = "\"" + tok + "\"";
        var bad = new (string Json, string Code, string Label)[]
        {
            (Body(gop, "1", goodTok, ",\"at\":1"), "body", "余分な項目（時刻）"), (Body(gop, "1", goodTok, ",\"cuts\":[]"), "body", "余分な項目（削減量）"), ("{\"operationId\":" + gop + ",\"expectedVersion\":1}", "body", "proposalToken欠落"),
            ("{\"expectedVersion\":1,\"proposalToken\":" + goodTok + "}", "body", "operationId欠落"), ("[]", "body", "配列"), ("null", "body", "null"),
            (Body("\"x\"", "1", goodTok), "operationId", "operationId不正"), (Body("\"00000000-0000-0000-0000-000000000000\"", "1", goodTok), "operationId", "空のGUID"), (Body("123", "1", goodTok), "operationId", "operationIdが数値"),
            (Body(gop, "-1", goodTok), "expectedVersion", "版が負"), (Body(gop, "\"1\"", goodTok), "expectedVersion", "版が文字列"), (Body(gop, "1.5", goodTok), "expectedVersion", "版が小数"), (Body(gop, "null", goodTok), "expectedVersion", "版がnull"),
            (Body(gop, "1", "\"" + new string('a', 63) + "\""), "proposalToken", "tokenが63桁"), (Body(gop, "1", "\"" + new string('a', 65) + "\""), "proposalToken", "tokenが65桁"), (Body(gop, "1", "\"" + new string('A', 64) + "\""), "proposalToken", "tokenが大文字"),
            (Body(gop, "1", "\"" + new string('g', 64) + "\""), "proposalToken", "tokenが16進でない"), (Body(gop, "1", "123"), "proposalToken", "tokenが数値"), (Body(gop, "1", "null"), "proposalToken", "tokenがnull"), (Body(gop, "1", "\"\""), "proposalToken", "tokenが空")
        };
        foreach (var (json, code, label) in bad)
        {
            var r = await ShorteningSeeds.RawS(cmgr, E1, json);
            Check(r.Code == 400 && NoStore(r) && Code(r) == code, "400 " + code + "：" + label);
            others.Add(r.Body);
        }
        var big = await ShorteningSeeds.RawS(cmgr, E1, Body(gop, "1", goodTok, ",\"pad\":\"" + new string('x', 1100) + "\""));
        Check(big.Code == 413 && before == await State(h), "1KiB超の本文は413・何も書かない");
        var q = await cmgr.Send(HttpMethod.Post, ShorteningSeeds.SPath(E1) + "?x=1", Body(gop, "1", goodTok));
        Check(q.Code == 400 && before == await State(h), "クエリ文字列は400");
        Check((await cmgr.Send(HttpMethod.Post, ShorteningSeeds.SPath(E1), Body(gop, "1", goodTok), csrfHeader: false)).Code == 400 && (await cmgr.Send(HttpMethod.Post, ShorteningSeeds.SPath(E1), Body(gop, "1", goodTok), origin: "https://evil.example")).Code == 403, "CSRFなしは400・別Originは403");
        Check((await cmgr.Get(ShorteningSeeds.SPath(E1))).Code is 405 or 404, "GETでは承認できない");
        Check(before == await State(h), "不正な入力は何も書かない");

        // ---- 承認：見積へ反映・当初計画と health は不変 ---------------------------------------------------------------------------------------------------
        var planBefore = await h.Db(async d => (await d.EventProgressStates.AsNoTracking().SingleAsync(x => x.EventId == E1)).PlanJson);
        var policiesBefore = await h.Db(async d => JsonSerializer.Serialize(await d.EventShorteningPolicies.AsNoTracking().Where(x => x.EventId == E1).OrderBy(x => x.PartId).ToListAsync()));
        var marksBefore = await h.Db(async d => JsonSerializer.Serialize(await d.ProgressMarks.AsNoTracking().Where(x => x.EventId == E1).ToListAsync()));
        var healthBefore = jm.GetProperty("health").GetRawText();
        Check(jm.GetProperty("health").GetProperty("deltaMs").GetInt64() > 0 && jm.GetProperty("health").GetProperty("behind").GetBoolean(), "承認前の health は遅れている（当初計画との比較）");
        string Originals(JsonElement j) => string.Join(";", j.GetProperty("rows").EnumerateArray().Select(r => string.Join(",", r.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("point").GetString() + "=" + p.GetProperty("original").GetString()))));
        var op1 = Op();
        var ap = await ShorteningSeeds.Apr(cmgr, E1, tok, 1, op1);
        var aj = ap.Json();
        Check(ap.Code == 200 && NoStore(ap) && Same(aj, "operationId", "version", "cuts", "remainingSeconds", "replayed") && aj.GetProperty("operationId").GetString() == op1 && aj.GetProperty("version").GetInt64() == 2 && !aj.GetProperty("replayed").GetBoolean() && aj.GetProperty("remainingSeconds").GetInt64() == 60 &&
              ShorteningSeeds.CutText(aj.GetProperty("cuts")).SequenceEqual(ShorteningSeeds.CutText(prop0.GetProperty("cuts"))), "承認：200・版2・{operationId, version, cuts, remainingSeconds, replayed}・削る枠は案のとおり");
        Check(await ShorteningSeeds.SCounts(h, E1) == (2, 2, 1, 1, 1), "版2・見積2行（mc・p3）・承認の操作記録1・監査1・状態1");
        var mcId = E1 + ":mc"; var p3Id = E1 + ":p3"; // ログに部品IDの定数を出さないため、式へ直接書かない
        var estMc = await h.Db(async d => await d.ProgressEstimates.AsNoTracking().SingleAsync(x => x.EventId == E1 && x.PartId == mcId)); var estP3 = await h.Db(async d => await d.ProgressEstimates.AsNoTracking().SingleAsync(x => x.EventId == E1 && x.PartId == p3Id));
        Check(estMc is { PrepSeconds: null, DurationSeconds: 60 } && estP3 is { PrepSeconds: 0, DurationSeconds: null }, "進行は DurationSeconds（60）・曲は PrepSeconds の明示秒（0＝準備なし）・曲の DurationSeconds は書かない");
        Check(await h.Db(async d => (await d.EventProgressStates.AsNoTracking().SingleAsync(x => x.EventId == E1)).PlanJson) == planBefore && await h.Db(async d => JsonSerializer.Serialize(await d.EventShorteningPolicies.AsNoTracking().Where(x => x.EventId == E1).OrderBy(x => x.PartId).ToListAsync())) == policiesBefore &&
              await h.Db(async d => JsonSerializer.Serialize(await d.ProgressMarks.AsNoTracking().Where(x => x.EventId == E1).ToListAsync())) == marksBefore, "当初計画（PlanJson）・短縮方針・実績は承認で変わらない");
        var opRow = await h.Db(async d => await d.ShorteningOperations.AsNoTracking().SingleAsync(x => x.EventId == E1));
        Check(opRow.Id.StartsWith("sha:") && opRow.Id.Length == 4 + 32 && !opRow.Id.Contains(op1) && opRow.Kind == "Approve" && opRow.ActorId == mgr.Id && !opRow.ResultJson.Contains(tok) && !opRow.Fingerprint.Contains(tok), "承認の操作記録は sha: ＋ハッシュ（操作番号の平文なし）・token を平文で持たない");
        var read1 = await cmgr.Get(Path(E1)); var j1 = read1.Json();
        Check(j1.GetProperty("health").GetRawText() == healthBefore && Originals(j1) == Originals(jm) && j1.GetProperty("version").GetInt64() == 2, "承認後も health（現在の遅れ）と当初の予定は変わらない（将来の回復で遅れを隠さない）");
        var mcAfter = EstimateSeeds.Row(j1, E1, "mc"); var p3After = EstimateSeeds.Row(j1, E1, "p3");
        Check(EstimateSeeds.Pt(mcAfter, "End").GetProperty("latest").GetString() == "2026-10-26T10:18:30.000Z" && EstimateSeeds.Pt(p3After, "End").GetProperty("latest").GetString() == "2026-10-26T10:27:30.000Z" && p3After.GetProperty("prepSeconds").GetInt32() == 0 && mcAfter.GetProperty("lengthSeconds").GetInt32() == 60, "最新の予定だけが前倒しになる（mc 10:18:30 まで・最終終了 10:27:30）");
        var prop1 = j1.GetProperty("proposal");
        Check(prop1.GetProperty("delaySeconds").GetInt64() == 60 && prop1.GetProperty("cuts").GetArrayLength() == 0 && prop1.GetProperty("token").GetString() != tok && prop1.GetProperty("remainingSeconds").GetInt64() == 60, "承認後の案：現在の遅れ60秒・削る枠なし・tokenは変わる");

        // ---- 冪等・各409 --------------------------------------------------------------------------------------------------------------------
        var stateSnap = await State(h);
        var rp = await ShorteningSeeds.Apr(cmgr, E1, tok, 1, op1);
        var rj = rp.Json();
        Check(rp.Code == 200 && rj.GetProperty("replayed").GetBoolean() && rj.GetProperty("version").GetInt64() == 2 && ShorteningSeeds.CutText(rj.GetProperty("cuts")).SequenceEqual(ShorteningSeeds.CutText(aj.GetProperty("cuts"))) && rj.GetProperty("remainingSeconds").GetInt64() == 60 && stateSnap == await State(h), "同じ操作番号の再送は元の結果（版・削る枠）を replayed:true で返し、何も書かない");
        var rpa = await ShorteningSeeds.Apr(cadm, E1, tok, 1, op1); // 別の操作者は同じ操作番号でも別の操作
        Check(rpa.Code == 409 && Code(rpa) == "versionChanged" && stateSnap == await State(h), "別の操作者は同じ操作番号でも別の操作（再送にならない）");
        var rp1 = await ShorteningSeeds.Apr(cmgr, E1, prop1.GetProperty("token").GetString()!, 2, op1);
        var rp2 = await ShorteningSeeds.Apr(cmgr, E1, tok, 7, op1);
        Check(rp1.Code == 409 && Code(rp1) == "operationId" && rp2.Code == 409 && Code(rp2) == "operationId" && stateSnap == await State(h), "同じ操作番号で別内容（token・版）は409 operationId");
        var v1 = await ShorteningSeeds.Apr(cmgr, E1, tok, 1);
        Check(v1.Code == 409 && Code(v1) == "versionChanged" && v1.Json().GetProperty("currentVersion").GetInt64() == 2 && stateSnap == await State(h), "古い版は409 versionChanged（現在の版つき）");
        var nc = await ShorteningSeeds.Apr(cmgr, E1, prop1.GetProperty("token").GetString()!, 2);
        Check(nc.Code == 409 && Code(nc) == "noCuts" && !nc.Body.Contains("currentVersion") && stateSnap == await State(h), "削る枠がなければ409 noCuts・何も書かない");
        var pc = await ShorteningSeeds.Apr(cmgr, E1, ShorteningSeeds.Hex64('a'), 2);
        Check(pc.Code == 409 && Code(pc) == "proposalChanged" && stateSnap == await State(h), "token が合わなければ409 proposalChanged・何も書かない");
        others.AddRange([v1.Body, nc.Body, pc.Body, rp1.Body]);

        // 古い token：同じ版のまま入力（方針）が変わった場合
        var tok3 = await ShorteningSeeds.Token(cmgr, E3);
        var mc3 = E3 + ":mc";
        await h.Db(async d => await d.EventShorteningPolicies.Where(x => x.EventId == E3 && x.PartId == mc3).ExecuteUpdateAsync(u => u.SetProperty(x => x.MinDurationSeconds, 90)));
        var snap3 = await State(h);
        var st = await ShorteningSeeds.Apr(cmgr, E3, tok3, 1);
        Check(st.Code == 409 && Code(st) == "proposalChanged" && snap3 == await State(h), "古い token（同じ版のまま方針が変わった）は409 proposalChanged");
        var tok3b = await ShorteningSeeds.Token(cmgr, E3);
        Check(tok3b != tok3 && (await ShorteningSeeds.Apr(cmgr, E3, tok3b, 1)).Code == 200, "取り直した token なら承認できる");

        // 開催期間の外は409 notEventDay（版・token より先）
        var tok4 = await ShorteningSeeds.Token(cmgr, E4);
        var c4 = await Who(h, mgr, "2026-10-28T00:00:00.000Z");
        var nd = await ShorteningSeeds.Apr(c4, E4, tok4, 99);
        Check(nd.Code == 409 && Code(nd) == "notEventDay" && (await ShorteningSeeds.SCounts(h, E4)) == (1, 0, 0, 0, 1), "開催期間（開催日〜翌日）の外は409 notEventDay（版・tokenより先）・何も書かない");
        h.Clock.Now = At(T0);
        cmgr = await Who(h, mgr, T0); cadm = await Who(h, adm, T0);

        // 削る枠なし（遅れも方針もない）
        var tok2 = await ShorteningSeeds.Token(cmgr, E2);
        var z = await ShorteningSeeds.Apr(cmgr, E2, tok2, 0);
        Check(z.Code == 409 && Code(z) == "noCuts" && await ShorteningSeeds.SCounts(h, E2) == (0, 0, 0, 0, 0), "未開始で削る枠がなければ409 noCuts・進行状態も作らない");

        // ---- 初回の承認：当初計画を凍結して版1 -----------------------------------------------------------------------------------------------------------
        var plan5 = (await PlanOf(h, E5)).Serialize();
        var read5 = (await cmgr.Get(Path(E5))).Json(); var prop5 = read5.GetProperty("proposal");
        Check(read5.GetProperty("version").GetInt64() == 0 && !read5.GetProperty("started").GetBoolean() && prop5.GetProperty("target").GetString() == "2026-10-26T10:25:30.000Z" && prop5.GetProperty("delaySeconds").GetInt64() == 60 && prop5.GetProperty("remainingSeconds").GetInt64() == 0 &&
              ShorteningSeeds.CutText(prop5.GetProperty("cuts")).SequenceEqual([E5 + ":p3|prep|60>0"]) && await ShorteningSeeds.SCounts(h, E5) == (0, 0, 0, 0, 0), "未開始でも終了予定を前倒しすれば案が出る（目標＝終了予定・読むだけでは状態を作らない）");
        var a5 = await ShorteningSeeds.Apr(cmgr, E5, prop5.GetProperty("token").GetString()!, 0);
        var st5 = await h.Db(async d => await d.EventProgressStates.AsNoTracking().SingleAsync(x => x.EventId == E5));
        Check(a5.Code == 200 && a5.Json().GetProperty("version").GetInt64() == 1 && st5.RowVersion == 1 && st5.PlanJson == plan5 && await ShorteningSeeds.SCounts(h, E5) == (1, 1, 1, 1, 1), "初回の承認で当初計画を凍結して版1・見積1・承認1・監査1");
        var after5 = (await cmgr.Get(Path(E5))).Json();
        Check(after5.GetProperty("proposal").GetProperty("delaySeconds").GetInt64() == 0 && after5.GetProperty("proposal").GetProperty("cuts").GetArrayLength() == 0 && EstimateSeeds.Pt(EstimateSeeds.Row(after5, E5, "p3"), "End").GetProperty("latest").GetString() == "2026-10-26T10:25:30.000Z" &&
              EstimateSeeds.Pt(EstimateSeeds.Row(after5, E5, "p3"), "End").GetProperty("original").GetString() == "2026-10-26T10:26:30.000Z", "承認後は目標に収まる・当初の予定は不変");

        // ---- 強制失敗は全体を巻き戻す --------------------------------------------------------------------------------------------------------------------
        var tok6 = await ShorteningSeeds.Token(cmgr, E6);
        async Task<Resp> Forced(string name, string sql, string e, string token, long expected)
        {
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync(sql));
            var resp = await ShorteningSeeds.Apr(cmgr, e, token, expected);
#pragma warning disable EF1003 // 検査用の固定名のトリガーだけ（利用者入力ではない）
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER " + name + ";"));
#pragma warning restore EF1003
            return resp;
        }
        var beforeFail = await State(h);
        var f1 = await Forced("fail_sh_audit", "CREATE TRIGGER fail_sh_audit BEFORE INSERT ON Audits WHEN NEW.Action = 'ShorteningApproved' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E6, tok6, 1);
        var f2 = await Forced("fail_sh_op", "CREATE TRIGGER fail_sh_op BEFORE INSERT ON ShorteningOperations BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E6, tok6, 1);
        var f3 = await Forced("fail_sh_ins", "CREATE TRIGGER fail_sh_ins BEFORE INSERT ON ProgressEstimates BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E6, tok6, 1);
        var f4 = await Forced("fail_sh_upd", "CREATE TRIGGER fail_sh_upd BEFORE UPDATE ON ProgressEstimates BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E6, tok6, 1);
        var f5 = await Forced("fail_sh_ver", "CREATE TRIGGER fail_sh_ver BEFORE UPDATE ON EventProgressStates BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", E6, tok6, 1);
        Check(new[] { f1, f2, f3, f4, f5 }.All(x => x.Code == 500 && NoStore(x) && !x.Body.Contains("forced") && !x.Body.Contains("Audits") && !x.Body.Contains(tok6)) && beforeFail == await State(h), "監査・操作記録・見積の追加・見積の更新・版の更新のどれが失敗しても全体を巻き戻す（版・見積・方針とも元のまま）");
        Check((await ShorteningSeeds.Apr(cmgr, E6, tok6, 1)).Code == 200, "原因が消えれば同じ token で承認できる");
        var t7 = await ShorteningSeeds.Token(cmgr, E7);
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_sh_state BEFORE INSERT ON EventProgressStates BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var f6 = await ShorteningSeeds.Apr(cmgr, E7, t7, 0);
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_sh_state;"));
        Check(f6.Code == 500 && !f6.Body.Contains("forced") && await ShorteningSeeds.SCounts(h, E7) == (0, 0, 0, 0, 0), "初回の承認で進行状態の作成が失敗しても全体を巻き戻す（状態・凍結が残らない）");
        others.AddRange([f1.Body, f5.Body, f6.Body]);

        // ---- 凍結済みの当初計画が不正なら422 -------------------------------------------------------------------------------------------------------------------
        await h.Db(async d => await d.EventProgressStates.Where(x => x.EventId == E8).ExecuteUpdateAsync(u => u.SetProperty(x => x.PlanJson, "{}")));
        var snap8 = await State(h);
        var e8 = await ShorteningSeeds.Apr(cmgr, E8, ShorteningSeeds.Hex64('b'), 1);
        Check(e8.Code == 422 && NoStore(e8) && snap8 == await State(h), "凍結済みの当初計画が不正なら422・何も書かない");

        // ---- 曲の演奏は短縮されない（全イベント） ---------------------------------------------------------------------------------------------------------------
        var songsOk = await h.Db(async d =>
        {
            var estimates = await d.ProgressEstimates.AsNoTracking().ToListAsync();
            var songIds = (await d.TimeParts.AsNoTracking().Where(x => x.Kind == "Song").Select(x => x.Id).ToListAsync()).ToHashSet();
            return estimates.Where(x => songIds.Contains(x.PartId)).All(x => x.DurationSeconds is null) && estimates.Where(x => !songIds.Contains(x.PartId)).All(x => x.PrepSeconds is null);
        });
        Check(songsOk, "承認後も、曲に演奏の見積（DurationSeconds）は保存されない・進行に準備を持たせない");

        // ---- 内容の漏えいなし ----------------------------------------------------------------------------------------------------------------------------------------
        Check(Sem.Web.Runtime.EventAuditReader.ActionLabel("ShorteningApproved") == "短縮案の承認", "監査ログの表示名は「短縮案の承認」");
        var audits = JsonSerializer.Serialize(await h.Db(async d => await d.Audits.AsNoTracking().Where(x => x.Action == "ShorteningApproved").ToListAsync()));
        Check(!audits.Contains(":mc") && !audits.Contains(":p3") && !audits.Contains(tok) && !audits.Contains("sha:") && audits.Contains(E1), "監査は事実だけ（部品・秒数・token・操作番号なし）");
        var logText = string.Join("\n", h.Logs.Lines.Skip(logs0)); var bodies = string.Join("\n", others);
        Check(!logText.Contains(op1) && !bodies.Contains(op1) && !logText.Contains(tok) && !bodies.Contains(tok) && !logText.Contains(":mc") && !bodies.Contains(":mc") && !logText.Contains(":p3") && !bodies.Contains(":p3"), "操作番号・token・部品IDがログ・エラー応答にない");
        Check(!InBytes(h, op1) && !InBytes(h, tok), "操作番号・tokenがDBバイト列（平文）にない");
        Console.WriteLine($"  短縮案の承認API: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
