#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;
using static ReleaseChecks;

/// <summary>
/// 本人による登録の取り消し（POST /api/ui/events/{id}/my-releases）の検査。実HTTP経路・合成DB・偽の時計。
/// 本人は自分の演奏枠・観覧のみだけを取り消せる（他人の枠・不明な枠は全件拒否）。受付フェーズ（Custom）の間だけ。冪等・監査・操作記録・通知なし・同時実行・流量を確かめる。
/// </summary>
static class SelfReleaseChecks
{
    static string SPath(string id) => $"/api/ui/events/{id}/my-releases";
    static string SetPath(string id) => $"/api/ui/events/{id}/self-release-setting";

    /// <summary>本人による取り消しの許可設定（イベントごと。管理者だけ）。</summary>
    internal static Task<Resp> Setting(Client c, string e, bool allowed) => c.Post(SetPath(e), new Dictionary<string, object?> { ["allowed"] = allowed });

    /// <summary>検査の準備用：DBで直接イベントの許可設定を変える（APIの検査は別に行う）。</summary>
    internal static Task Allow(Harness h, string e, bool allowed = true) => h.Db(async d => await d.SessionEvents.Where(x => x.Id == e).ExecuteUpdateAsync(u => u.SetProperty(x => x.SelfReleaseAllowed, allowed)));

    static Task<string> EventRows(Harness h) => h.Db(async d => JsonSerializer.Serialize(await d.SessionEvents.AsNoTracking().OrderBy(x => x.Id)
        .Select(x => new { x.Id, x.Title, x.Description, x.Capacity, x.OpensAt, x.ScheduledDate, x.PhaseKind, x.RowVersion, x.SelfReleaseAllowed }).ToListAsync()));

    static Task<Resp> Mine(Client c, string e, string[] slots, bool spectator = false, string? op = null, string? phase = null, string reason = "合成の理由です") =>
        c.Post(SPath(e), new Dictionary<string, object?> { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["phaseId"] = phase ?? e + ":cu", ["slotIds"] = slots, ["spectator"] = spectator, ["reason"] = reason });

    static string Keys2(JsonElement e) => string.Join(",", e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

    static Task<Resp> SRaw(Client c, string e, string json) => c.Send(HttpMethod.Post, SPath(e), json);

    static string Keys(Resp r) => string.Join(",", r.Json().EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

    static string[] Results(Resp r) => r.Json().GetProperty("results").EnumerateArray().Select(x => x.GetProperty("kind").GetString() + ":" + x.GetProperty("status").GetString()).ToArray();

    static Task<(string? User, string? Phase, long Version)> Own(Harness h, string slot) => h.Db(async d =>
    {
        var s = await d.SongParts.AsNoTracking().SingleAsync(x => x.Id == slot);
        return (s.AssignedUserId, s.PhaseId, s.RowVersion);
    });

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.SelfReleaseUserPermitLimit = 100000; o.IpPermitLimit = 100000; });
        Unlimit(h);
        var ua = await h.SeedUser("sr-a", "合成 アルファ"); var ub = await h.SeedUser("sr-b", "合成 ブラボー"); var mgr = await h.SeedUser("sr-mgr", "合成 担当管理者");
        const string E = "sr1", E2 = "sr2", EH = "sr-h";
        await SeedEvent(h, E, admins: mgr);
        await SeedEvent(h, E2);
        await SeedEvent(h, EH, active: "hidden", admins: mgr);
        await Allow(h, EH); // Hidden は許可していても閲覧できない本人には404（下の検査）
        var anon = h.NewClient();
        var (a, _) = await h.Login(ua); var (b, _) = await h.Login(ub); var (mg, _) = await h.Login(mgr);
        foreach (var x in new[] { a, b, mg }) await x.Csrf();
        var cu = E + ":cu";
        string S(string song, string def) => Sl(E, song, def);

        // ---- 認証・権限（入力検査より先） ----
        await Assign(h, S("s1", "gt"), ua, cu);
        var s0 = await State(h);
        var anonR = await Mine(anon, E, [S("s1", "gt")]);
        Check(anonR.Code == 401 && NoStore(anonR) && (await SRaw(anon, "nonexistent", "{}")).Code == 401, "未認証は入力検査より先に401・no-store");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{ua.Id}"); limited.ResetCsrf();
            Check((await Mine(limited, E, [S("s1", "gt")])).Code == 403 && (await SRaw(limited, E, "{}")).Code == 403, "限定Cookie(" + kind + ")は403");
        }
        var unknown = await Mine(a, "nonexistent", [S("s1", "gt")]); var unknownBad = await SRaw(a, "nonexistent", "{}"); var hiddenPlain = await Mine(a, EH, ["x"]); var hiddenBad = await SRaw(a, EH, "{}");
        Check(unknown.Code == 404 && unknownBad.Code == 404 && hiddenPlain.Code == 404 && hiddenBad.Code == 404 && unknown.Body == hiddenPlain.Body && unknown.Body == unknownBad.Body && unknown.Body == hiddenBad.Body && NoStore(unknown),
            "不明なイベント・Hiddenを見られない利用者は同じ404（入力検査より先）");
        Check(s0 == await State(h), "権限エラーでは何も書かない");

        // ---- 境界・入力検査（400） ----
        var op = Op();
        string Body(string? opJson = null, string phase = "\"" + E + ":cu\"", string slots = "[]", string spectator = "true", string extra = "") =>
            $"{{\"operationId\":{opJson ?? "\"" + op + "\""},\"phaseId\":{phase},\"slotIds\":{slots},\"spectator\":{spectator},\"reason\":\"理由です\"{extra}}}";
        Check((await a.Send(HttpMethod.Post, SPath(E) + "?x=1", Body())).Code == 400, "クエリ文字列は400");
        Check((await a.Send(HttpMethod.Post, SPath(E), "{}", origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await a.Send(HttpMethod.Post, SPath(E), "{}", contentType: "text/plain")).Code == 415, "application/json以外は415");
        string In(string raw) { var r = SRaw(a, E, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        Check(In("not json") == "400:body" && In("{}") == "400:body" && In("[]") == "400:body", "JSONでない・空・配列は400 body");
        Check(In($"{{\"operationId\":\"{op}\",\"phaseId\":\"{cu}\",\"slotIds\":[]}}") == "400:body" && In($"{{\"operationId\":\"{op}\",\"phaseId\":\"{cu}\",\"spectator\":true}}") == "400:body", "項目の欠落（spectator・slotIds）は400 body");
        Check(In(Body(extra: ",\"reason\":\"x\"")) == "400:body" && In(Body(extra: ",\"userId\":\"" + ub.Id + "\"")) == "400:body", "余分な項目（理由・対象者など）は400 body（他人を指定する経路が無い）");
        Check(In(Body("\"abc\"")) == "400:operationId" && In(Body("\"" + Guid.Empty + "\"")) == "400:operationId" && In(Body("123")) == "400:operationId", "operationId不正は400");
        Check(In(Body(phase: "\"\"")) == "400:phaseId" && In(Body(phase: "5")) == "400:phaseId", "phaseId不正は400");
        Check(In(Body(slots: "\"x\"")) == "400:slotIds" && In(Body(slots: "[1]")) == "400:slotIds" && In(Body(slots: "[\"x\",\"x\"]")) == "400:slotIds" && In(Body(slots: "[\"\"]")) == "400:slotIds", "slotIds不正（型・重複・空文字）は400");
        Check(In(Body(slots: "[" + string.Join(",", Enumerable.Range(0, 101).Select(i => "\"s" + i + "\"")) + "]")) == "400:count", "slotIdsが101件は400 count");
        Check(In(Body(spectator: "\"true\"")) == "400:spectator" && In(Body(spectator: "1")) == "400:spectator" && In(Body(spectator: "null")) == "400:spectator", "spectatorが真偽値でなければ400");
        Check(In(Body(spectator: "false")) == "400:count", "枠も観覧も無い要求は400 count");
        Check(s0 == await State(h), "入力不正では何も書かない");

        // ---- イベントごとの許可設定：既定は許可しない（採用mockの「登録後のキャンセルは運営へご相談ください」） ----
        await Assign(h, S("s1", "gt"), ua, cu); await Spec(h, E, ub);
        s0 = await State(h); var ev0 = await EventRows(h);
        Check(await h.Db(async d => await d.SessionEvents.CountAsync(x => x.SelfReleaseAllowed && x.Id != EH)) == 0, "新しく作ったイベントの既定は許可しない（SelfReleaseAllowed=false）");
        var dDefault = await a.Get($"/api/ui/events/{E}");
        var dNames = dDefault.Json().EnumerateObject().Select(p => p.Name).ToArray();
        Check(dDefault.Code == 200 && dNames[^3] == "selfReleaseAllowed" && dNames[^2] == "waitlist" && dNames[^1] == "entryLock" && dDefault.Json().GetProperty("selfReleaseAllowed").ValueKind == JsonValueKind.False, "詳細の読取の末尾に selfReleaseAllowed=false（追加の読取要求は無い）");
        var ng = await Mine(a, E, [S("s1", "gt")]); var ngSpec = await Mine(b, E, [], true);
        Check(ng.Code == 409 && Code(ng) == "selfReleaseDisabled" && NoStore(ng) && ng.Json().GetProperty("error").GetString()!.Contains("運営へご相談ください") && Keys(ng) == "code,error" &&
              ngSpec.Code == 409 && Code(ngSpec) == "selfReleaseDisabled" && s0 == await State(h) && ev0 == await EventRows(h) && (await Own(h, S("s1", "gt"))).User == ua.Id,
            "許可しないイベントでは本人の取り消し（枠・観覧）は409 selfReleaseDisabled で何も書かない");
        Check((await Mine(a, E, [S("s1", "gt")], phase: E + ":p1")).Code == 409 && Code(await Mine(a, E, [S("s1", "gt")], phase: E + ":p1")) == "selfReleaseDisabled", "許可しないイベントでは、フェーズの照合より先に selfReleaseDisabled");
        Check((await Mine(a, "nonexistent", [S("s1", "gt")])).Body == unknown.Body && (await Mine(a, EH, ["x"])).Body == unknown.Body, "不明・Hiddenは設定に関係なく同じ404（設定の有無を漏らさない）");
        Check((await Mine(mg, E, [S("s1", "gt")])).Code == 409 && Code(await Mine(mg, E, [S("s1", "gt")])) == "selfReleaseDisabled", "担当管理者自身もこのAPIでは設定に従う");

        // ---- 許可設定API（POST /api/ui/events/{id}/self-release-setting）：管理者だけ・入力検査より先に権限 ----
        var gadm = await h.SeedUser("sr-gadm", "合成 全体管理者", admin: true);
        var (ga, _) = await h.Login(gadm); await ga.Csrf();
        var setUnknown = await Setting(mg, "nonexistent", true);
        var setAnon = await Setting(anon, E, true);
        Check(setAnon.Code == 401 && NoStore(setAnon) && (await anon.Send(HttpMethod.Post, SetPath(E), "{}")).Code == 401, "未認証は入力検査より先に401・no-store");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{mgr.Id}"); limited.ResetCsrf();
            Check((await Setting(limited, E, true)).Code == 403, "限定Cookie(" + kind + ")は403");
        }
        var setByParticipant = await Setting(a, E, true); var setByParticipantBad = await a.Send(HttpMethod.Post, SetPath(E), "{\"allowed\":\"x\"}");
        var setNotAssigned = await Setting(mg, E2, true); var setHidden = await Setting(a, EH, true);
        Check(new[] { setByParticipant, setByParticipantBad, setNotAssigned, setHidden, setUnknown }.All(r => r.Code == 404 && NoStore(r) && r.Body == setUnknown.Body),
            "参加者・非担当の管理者・Hidden・不明なイベントは同じ404（入力検査より先。存在を漏らさない）");
        Check(s0 == await State(h) && ev0 == await EventRows(h), "権限エラーでは設定・監査を書かない");
        string SetIn(string raw) { var r = mg.Send(HttpMethod.Post, SetPath(E), raw).GetAwaiter().GetResult(); return r.Code + ":" + (r.Code == 400 ? Code(r) : "") + (NoStore(r) ? "" : ":cache"); }
        Check(SetIn("not json") == "400:body" && SetIn("{}") == "400:body" && SetIn("[]") == "400:body" && SetIn("true") == "400:body", "JSONでない・空・配列・値だけは400 body");
        Check(SetIn("{\"allowed\":\"true\"}") == "400:body" && SetIn("{\"allowed\":1}") == "400:body" && SetIn("{\"allowed\":null}") == "400:body" && SetIn("{\"value\":true}") == "400:body", "allowed が真偽値でない・名前違いは400 body");
        Check(SetIn("{\"allowed\":true,\"operationId\":\"x\"}") == "400:body" && SetIn("{\"allowed\":true,\"allowed\":false}") == "400:body", "余分な項目・重複は400 body");
        Check((await mg.Send(HttpMethod.Post, SetPath(E) + "?x=1", "{\"allowed\":true}")).Code == 400, "クエリ文字列は400");
        Check((await mg.Send(HttpMethod.Post, SetPath(E), "{\"allowed\":true}", origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await mg.Send(HttpMethod.Post, SetPath(E), "{\"allowed\":true}", contentType: "text/plain")).Code == 415, "application/json以外は415");
        Check((await mg.Send(HttpMethod.Post, SetPath(E), "{\"allowed\":true,\"x\":\"" + new string('a', EventSelfReleaseSettingEndpoints.BodyLimit) + "\"}")).Code == 413, "本文が1KiBを超えると413");
        Check(s0 == await State(h) && ev0 == await EventRows(h), "入力不正では何も書かない");
        var setOk = await Setting(mg, E, true);
        Check(setOk.Code == 200 && NoStore(setOk) && Keys(setOk) == "allowed,changed" && setOk.Json().GetProperty("allowed").GetBoolean() && setOk.Json().GetProperty("changed").GetBoolean(), "担当管理者が許可すると200 {allowed:true, changed:true}");
        var setAudits = await h.Db(async d => await d.Audits.AsNoTracking().ToListAsync());
        Check(setAudits.Count == 1 && setAudits[0].Action == EventSelfReleaseSettingService.AuditAction && setAudits[0].Action == "EventSelfReleaseSettingChanged" && setAudits[0].ActorId == mgr.Id && setAudits[0].EntityId == E &&
              setAudits[0].Detail == "本人による登録の取り消し：許可しない → 許可する", "監査は EventSelfReleaseSettingChanged（変更者・イベント・変更前→後）");
        Check(AuditState.Parse(setAudits[0].BeforeState)?.Any(k => k.Value == "許可しない") == true && AuditState.Parse(setAudits[0].AfterState)?.Any(k => k.Value == "許可する") == true, "本人による登録の取り消し設定の監査に操作前後の状態データが残る");
        var evAllowed = await EventRows(h);
        Check(evAllowed != ev0, "（準備）設定が変わった");
        Check(await h.Db(async d => await d.SessionEvents.AsNoTracking().Where(x => x.SelfReleaseAllowed && x.Id != EH).Select(x => x.Id).ToListAsync()) is [var onlyE] && onlyE == E &&
              (await h.Db(async d => await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E))).RowVersion == 7, "変わるのは対象イベントの列だけで、概要の版（RowVersion）は変えない（概要の編集と競合させない）");
        var setAgain = await Setting(mg, E, true);
        Check(setAgain.Code == 200 && setAgain.Json().GetProperty("allowed").GetBoolean() && !setAgain.Json().GetProperty("changed").GetBoolean() && await h.Db(async d => await d.Audits.CountAsync()) == 1,
            "同じ値の再送は200 changed:false で何も書かない（監査も増えない＝結果不明の再送は同じ本文で安全）");
        Check((await a.Get($"/api/ui/events/{E}")).Json().GetProperty("selfReleaseAllowed").GetBoolean() && !(await a.Get($"/api/ui/events/{E2}")).Json().GetProperty("selfReleaseAllowed").GetBoolean(), "詳細の selfReleaseAllowed はイベントごと");
        var setOff = await Setting(ga, E, false);
        Check(setOff.Code == 200 && !setOff.Json().GetProperty("allowed").GetBoolean() && setOff.Json().GetProperty("changed").GetBoolean() &&
              (await h.Db(async d => await d.Audits.AsNoTracking().Where(x => x.ActorId == gadm.Id).SingleAsync())).Detail == "本人による登録の取り消し：許可する → 許可しない", "全体管理者（担当外）も変更でき、監査は許可する→許可しない");
        Check((await Setting(ga, E2, true)).Code == 200 && await h.Db(async d => await d.SessionEvents.AsNoTracking().CountAsync(x => x.Id == E2 && x.SelfReleaseAllowed)) == 1, "全体管理者は担当のないイベントも設定できる");
        Check((await Setting(ga, E2, false)).Code == 200, "（後始末）E2を許可しないへ戻す");
        foreach (var (trigger, when) in new[] { ("fail_srs_aud", "BEFORE INSERT ON Audits") })
        {
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} {when} BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
            var evSnap = await EventRows(h); var auditSnap = await h.Db(async d => await d.Audits.CountAsync());
            var failed = await Setting(mg, E, true);
            Check(failed.Code == 500 && NoStore(failed) && !failed.Body.Contains("forced") && evSnap == await EventRows(h) && auditSnap == await h.Db(async d => await d.Audits.CountAsync()),
                "監査を書けなければ500（詳細なし）で設定も巻き戻す");
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        var setConc = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Setting(mg, E, true)));
        Check(setConc.All(r => r.Code == 200 && r.Json().GetProperty("allowed").GetBoolean()) && setConc.Count(r => r.Json().GetProperty("changed").GetBoolean()) == 1 &&
              await h.Db(async d => await d.Audits.CountAsync(x => x.Action == EventSelfReleaseSettingService.AuditAction && x.EntityId == E && x.Detail!.EndsWith("→ 許可する"))) == 2, "同じ値の8並列は changed が1件だけ（監査も1行だけ増える）");
        var dAllowed = await a.Get($"/api/ui/events/{E}");
        Check(dAllowed.Json().GetProperty("selfReleaseAllowed").GetBoolean(), "許可すると参加者の詳細で selfReleaseAllowed=true");
        var auditView = await mg.Get($"/api/ui/events/{E}/audit");
        Check(auditView.Code == 200 && auditView.Body.Contains("本人による取り消しの設定変更") && auditView.Body.Contains("許可しない → 許可する"), "監査ログの閲覧で日本語の操作名と変更前→後が見える");
        await ResetAll(h); await Assign(h, S("s1", "gt"), ua, cu);

        // ---- 申請：登録は変えず、担当管理者へ通知する ----
        await Allow(h, E, true); await ResetAll(h);
        await Assign(h, S("s1", "gt"), ua, cu); await Assign(h, S("s2", "dr"), ua, cu); await Assign(h, S("s1", "vo"), ub, cu);
        var before = await Own(h, S("s1", "gt"));
        var op1 = Op();
        var ok = await Mine(a, E, [S("s1", "gt")], op: op1);
        var req1 = ok.Code == 200 ? ok.Json().GetProperty("requests").EnumerateArray().Single() : default;
        Check(ok.Code == 200 && NoStore(ok) && Keys(ok) == "operationId,requests" && ok.Json().GetProperty("operationId").GetString() == op1 && req1.GetProperty("status").GetString() == "Pending" && req1.GetProperty("target").GetString() == S("s1", "gt") && Keys2(req1) == "createdAt,id,status,target",
            "申請が200（operationId・requests だけ。理由・名前を返さない）");
        Check(!ok.Body.Contains(ua.Id) && !ok.Body.Contains("アルファ") && !ok.Body.Contains("合成の理由"), "応答に利用者ID・名前・理由を含めない");
        Check((await Own(h, S("s1", "gt"))).User == ua.Id && (await Own(h, S("s1", "gt"))).Version == before.Version && await h.Db(async d => await d.RegistrationOperations.CountAsync()) == 0 && await h.Db(async d => await d.Audits.CountAsync(x => x.Action == EventReleaseService.ReleasedAction)) == 0,
            "申請しただけでは登録は変わらない（枠・操作記録・解除の監査なし）");
        var reqRow = await h.Db(async d => await d.SelfReleaseRequests.AsNoTracking().SingleAsync());
        Check(reqRow.Id == req1.GetProperty("id").GetString() && reqRow.UserId == ua.Id && reqRow.EventId == E && reqRow.Target == S("s1", "gt") && reqRow.Status == "Pending" && reqRow.Reason == "合成の理由です" && reqRow.DecidedAt is null, "申請の行（本人・イベント・対象・理由・Pending）");
        var inboxAll = await h.Db(async d => await d.Messages.AsNoTracking().OrderBy(x => x.Id).ToListAsync());
        Check(inboxAll.Count(x => x.UserId == ua.Id && x.Title.Contains("取り消しを申請しました")) == 1 && inboxAll.Count(x => x.UserId == ua.Id) == 1, "申請した本人の受信箱へ、申請の受付が1件");
        var inbox = inboxAll.Where(x => x.UserId != ua.Id).ToList();
        Check(inbox.Count == 2 && inbox.Select(x => x.UserId).Order(StringComparer.Ordinal).SequenceEqual(new[] { mgr.Id, gadm.Id }.Order(StringComparer.Ordinal)) && inbox.All(x => x.Title == "登録の取り消しの申請が届きました" && x.Body.Contains("アルファ") && !x.Body.Contains("合成の理由")), "担当管理者と全体管理者の受信箱へ通知（申請者・他の参加者へは出さない。理由は通知に書かない）");
        // 冪等・重複
        var afterOk = await State(h);
        var replay = await Mine(a, E, [S("s1", "gt")], op: op1);
        Check(replay.Code == 200 && replay.Json().GetProperty("requests").EnumerateArray().Single().GetProperty("id").GetString() == reqRow.Id && afterOk == await State(h) && await h.Db(async d => await d.SelfReleaseRequests.CountAsync()) == 1, "同じ操作番号の再送は保存済みの申請を返す（増えない）");
        var dup = await Mine(a, E, [S("s1", "gt")]);
        Check(dup.Code == 409 && Code(dup) == "requestPending" && NoStore(dup) && afterOk == await State(h), "同じ対象の確認待ちがあれば、別の操作番号でも409 requestPending");
        // 一覧
        var listMgr = await mg.Get($"/api/ui/events/{E}/my-release-requests");
        var listA = await a.Get($"/api/ui/events/{E}/my-release-requests");
        var listB = await b.Get($"/api/ui/events/{E}/my-release-requests");
        var lm = listMgr.Json().GetProperty("requests").EnumerateArray().ToArray();
        Check(listMgr.Code == 200 && NoStore(listMgr) && lm.Length == 1 && lm[0].GetProperty("reason").GetString() == "合成の理由です" && lm[0].GetProperty("displayName").GetString() == "合成 アルファ" && lm[0].GetProperty("songTitle").GetString() == "合成の曲1" && lm[0].GetProperty("partName").GetString() == "ギター", "担当管理者の一覧には、理由・表示名・曲名・パート名つきで確認待ちが並ぶ");
        Check(listA.Code == 200 && listA.Json().GetProperty("requests").GetArrayLength() == 1 && !listA.Body.Contains("reason") && !listA.Body.Contains("displayName") && listB.Json().GetProperty("requests").GetArrayLength() == 0, "本人の一覧は自分の分だけ（理由・名前なし）。他の参加者の申請は見えない");
        // 取り下げ
        var cancelOther = await b.Post($"/api/ui/events/{E}/my-release-requests/{reqRow.Id}/cancel", new Dictionary<string, object?>());
        Check(cancelOther.Code == 409 && Code(cancelOther) == "notPending" && (await h.Db(async d => await d.SelfReleaseRequests.AsNoTracking().SingleAsync())).Status == "Pending", "他人の申請は取り下げられない（409 notPending）");
        var cancelOk = await a.Post($"/api/ui/events/{E}/my-release-requests/{reqRow.Id}/cancel", new Dictionary<string, object?>());
        var cancelled = await h.Db(async d => await d.SelfReleaseRequests.AsNoTracking().SingleAsync());
        Check(cancelOk.Code == 200 && cancelled.Status == "Cancelled" && cancelled.Reason == "" && cancelled.DecidedAt is not null && (await Own(h, S("s1", "gt"))).User == ua.Id, "本人は申請を取り下げられる（理由は消え、登録はそのまま）");
        Check((await a.Post($"/api/ui/events/{E}/my-release-requests/{reqRow.Id}/cancel", new Dictionary<string, object?>())).Code == 409, "取り下げ済みの再取り下げは409");

        // ---- 承認：取り消しが確定する ----
        var opA = Op();
        var reqA = (await Mine(a, E, [S("s1", "gt")], op: opA)).Json().GetProperty("requests").EnumerateArray().Single().GetProperty("id").GetString()!;
        var byUser = await a.Post($"/api/ui/events/{E}/my-release-requests/{reqA}/decision", new Dictionary<string, object?> { ["approve"] = true });
        Check(byUser.Code == 404 && (await Own(h, S("s1", "gt"))).User == ua.Id, "本人・一般の参加者は判断できない（404）");
        var badBody = await mg.Send(HttpMethod.Post, $"/api/ui/events/{E}/my-release-requests/{reqA}/decision", "{\"approve\":\"yes\"}");
        Check(badBody.Code == 400 && Code(badBody) == "body" && (await Own(h, S("s1", "gt"))).User == ua.Id, "approve が真偽でなければ400");
        await h.Db(async d => await d.Messages.ExecuteDeleteAsync());
        var approve = await mg.Post($"/api/ui/events/{E}/my-release-requests/{reqA}/decision", new Dictionary<string, object?> { ["approve"] = true });
        Check(approve.Code == 200 && NoStore(approve) && approve.Json().GetProperty("status").GetString() == "Approved" && approve.Json().GetProperty("results").EnumerateArray().Single().GetProperty("status").GetString() == "released", "担当管理者が承認すると200・released");
        Check((await Own(h, S("s1", "gt"))).User is null && (await Own(h, S("s2", "dr"))).User == ua.Id && (await Own(h, S("s1", "vo"))).User == ub.Id, "承認した対象の枠だけが空く（他の枠・他人の枠は変わらない）");
        var decided = await h.Db(async d => await d.SelfReleaseRequests.AsNoTracking().SingleAsync(x => x.Id == reqA));
        Check(decided.Status == "Approved" && decided.Reason == "" && decided.DecidedBy == mgr.Id && decided.DecidedAt is not null, "申請は Approved（理由は消去・判断者を記録）");
        var ops = await h.Db(async d => await d.RegistrationOperations.AsNoTracking().ToListAsync());
        var aud = await h.Db(async d => await d.Audits.AsNoTracking().Where(x => x.Action == EventReleaseService.ReleasedAction).ToListAsync());
        Check(ops.Count == 1 && ops[0].Kind == "Release" && ops[0].ActorId == mgr.Id && ops[0].SubjectId == ua.Id && aud.Count == 1 && aud[0].ActorId == mgr.Id && aud[0].Detail!.Contains("本人の申請による取り消し（承認）") && aud[0].Detail!.Contains("合成の理由です"), "操作記録・監査は管理者の解除と同じ形（操作者＝承認者、対象者＝本人、理由つき）");
        var decMsg = await h.Db(async d => await d.Messages.AsNoTracking().Where(x => x.UserId == ua.Id).ToListAsync());
        Check(decMsg.Any(x => x.Title.EndsWith("の登録の取り消しが承認されました") && x.Title.StartsWith("「")), "申請者の受信箱へ承認を知らせる");
        Check((await mg.Post($"/api/ui/events/{E}/my-release-requests/{reqA}/decision", new Dictionary<string, object?> { ["approve"] = true })).Code == 409, "判断済みの再判断は409 notPending（二重に取り消さない）");
        var det = await a.Get($"/api/ui/events/{E}");
        Check(det.Json().GetProperty("selfState").GetString() == "performer", "他の枠が残る本人は演奏者のまま");
        // 本人の画面の注意書き：取り消し申請が承認された記録は「取り消しが承認された」として区別し、管理者の名前は出さない（解除は名前を出さない＝QRL1）。
        var notice = det.Json().GetProperty("proxyChanges").EnumerateArray().Select(x => x.GetProperty("kind").GetString() + "|" + (x.GetProperty("byName").ValueKind == JsonValueKind.Null ? "null" : "name") + "|" + Keys2(x)).ToArray();
        Check(notice.Length == 1 && notice[0] == "selfRelease|null|at,byName,kind" && !det.Body.Contains(mgr.Id), "本人の詳細の proxyChanges：承認された取り消しは kind=selfRelease・byName=null（名前を出さない）");

        // ---- 却下：登録は変わらない／観覧のみの申請を承認 ----
        var reqR = (await Mine(a, E, [S("s2", "dr")])).Json().GetProperty("requests").EnumerateArray().Single().GetProperty("id").GetString()!;
        var rej = await mg.Post($"/api/ui/events/{E}/my-release-requests/{reqR}/decision", new Dictionary<string, object?> { ["approve"] = false });
        var rejRow = await h.Db(async d => await d.SelfReleaseRequests.AsNoTracking().SingleAsync(x => x.Id == reqR));
        Check(rej.Code == 200 && rej.Json().GetProperty("status").GetString() == "Rejected" && rejRow.Status == "Rejected" && rejRow.Reason == "" && (await Own(h, S("s2", "dr"))).User == ua.Id && await h.Db(async d => await d.RegistrationOperations.CountAsync()) == 1, "却下すると登録は変わらず、操作記録も増えない");
        Check((await h.Db(async d => await d.Messages.AsNoTracking().Where(x => x.UserId == ua.Id && x.Title.EndsWith("の登録の取り消しが却下されました") && x.Title.StartsWith("「")).CountAsync())) == 1, "申請者の受信箱へ却下を知らせる");
        await Spec(h, E, ub);
        var reqS = (await Mine(b, E, [], true)).Json().GetProperty("requests").EnumerateArray().Single();
        var reqSRow = await h.Db(async d => await d.SelfReleaseRequests.AsNoTracking().SingleAsync(x => x.Id == reqS.GetProperty("id").GetString()));
        Check(reqS.GetProperty("target").GetString() == "spectator" && reqS.GetProperty("status").GetString() == "Approved" && reqSRow.Status == "Approved" && reqSRow.Reason == "" && reqSRow.DecidedBy == ub.Id
            && await h.Db(async d => await d.EventSpectators.CountAsync(x => x.EventId == E)) == 0 && await h.Db(async d => await d.RegistrationOperations.CountAsync(x => x.Kind == "RemoveSpectator")) == 1,
            "観覧のみの取り消しは承認なしで即時に確定し、承認待ちに残らない（RemoveSpectator）");
        Check(await h.Db(async d => await d.SelfReleaseRequests.CountAsync(x => x.EventId == E && x.UserId == ub.Id && x.Status == "Pending")) == 0, "観覧のみの申請は確認待ちを作らない");
        // 観覧のみの取り消しは承認する人がいない（即時）ので、理由は求めない（空でよい）。書いたときだけ3〜500字。演奏枠を含むときは必須のまま。
        await Spec(h, E, ub);
        var spShort = await Mine(b, E, [], true, reason: "x");
        var spEmpty = await Mine(b, E, [], true, reason: "");
        var spEmptyRow = await h.Db(async d => await d.SelfReleaseRequests.AsNoTracking().Where(x => x.EventId == E && x.UserId == ub.Id && x.Target == "spectator").OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).FirstAsync());
        var slotEmpty = await Mine(a, E, [S("s1", "gt")], reason: "");
        Check(spShort.Code == 400 && Code(spShort) == "reason" && spEmpty.Code == 200 && spEmptyRow.Status == "Approved" && spEmptyRow.Reason == "" && await h.Db(async d => await d.EventSpectators.CountAsync(x => x.EventId == E && x.UserId == ub.Id)) == 0
            && slotEmpty.Code == 400 && Code(slotEmpty) == "reason", "観覧のみの取り消しは理由が空でもよい（書くなら3〜500字）。演奏枠を含む申請は、理由が空なら400 reason");
        // 承認時に既に登録が変わっていれば変更なし（already）で申請だけ承認済みになる
        var reqC = (await Mine(a, E, [S("s2", "dr")])).Json().GetProperty("requests").EnumerateArray().Single().GetProperty("id").GetString()!;
        var s2dr = S("s2", "dr"); var ubId = ub.Id;
        await h.Db(async d => await d.SongParts.Where(x => x.Id == s2dr).ExecuteUpdateAsync(u => u.SetProperty(x => x.AssignedUserId, ubId)));
        var apC = await mg.Post($"/api/ui/events/{E}/my-release-requests/{reqC}/decision", new Dictionary<string, object?> { ["approve"] = true });
        Check(apC.Code == 200 && apC.Json().GetProperty("results").EnumerateArray().Single().GetProperty("status").GetString() == "already" && (await Own(h, S("s2", "dr"))).User == ub.Id, "承認時に枠が別の人に変わっていれば変更なし（already）で、他人の登録を外さない");
        // 管理者は自分自身の取り消し申請を承認も却下もできない（申請はできる）。ほかの管理者・ほかの人の申請は従来どおり判断できる。
        await Assign(h, S("s1", "gt"), mgr, cu);
        var reqOwn = await Mine(mg, E, [S("s1", "gt")]);
        var reqOwnId = reqOwn.Json().GetProperty("requests").EnumerateArray().Single().GetProperty("id").GetString()!;
        var ownApprove = await mg.Post($"/api/ui/events/{E}/my-release-requests/{reqOwnId}/decision", new Dictionary<string, object?> { ["approve"] = true });
        var ownReject = await mg.Post($"/api/ui/events/{E}/my-release-requests/{reqOwnId}/decision", new Dictionary<string, object?> { ["approve"] = false });
        var ownRow = await h.Db(async d => await d.SelfReleaseRequests.AsNoTracking().SingleAsync(x => x.Id == reqOwnId));
        Check(reqOwn.Code == 200 && ownApprove.Code == 409 && Code(ownApprove) == "selfDecision" && ownReject.Code == 409 && Code(ownReject) == "selfDecision" && ownRow.Status == "Pending" && (await Own(h, S("s1", "gt"))).User == mgr.Id,
            "管理者は自分の取り消し申請を承認も却下もできない（409 selfDecision・申請と登録は変わらない）");
        var ownList = (await mg.Get($"/api/ui/events/{E}/my-release-requests")).Json().GetProperty("requests").EnumerateArray().Single(x => x.GetProperty("id").GetString() == reqOwnId);
        Check(ownList.GetProperty("mine").GetBoolean(), "管理者向けの一覧では自分の申請に mine=true が付く（画面が判断ボタンを出さない）");
        Check(!ownList.GetProperty("selfApprovable").GetBoolean(), "ほかに承認できる管理者がいるあいだは selfApprovable=false");
        // QEX3=B：申請者以外に承認できる管理者（有効な全体管理者・担当管理者）がいないときだけ、承認に限り自分で承認できる（履歴に「自己承認（ほかに承認者なし）」）。
        var others = await h.Db(async d => await d.Users.Where(x => x.Id != mgr.Id && x.Enabled).Select(x => x.Id).ToListAsync());
        await h.Db(async d => await d.Users.Where(x => x.Id != mgr.Id && (x.IsAdmin || d.EventAdmins.Any(a => a.EventId == E && a.UserId == x.Id))).ExecuteUpdateAsync(u => u.SetProperty(x => x.Enabled, false)));
        var soleList = (await mg.Get($"/api/ui/events/{E}/my-release-requests")).Json().GetProperty("requests").EnumerateArray().Single(x => x.GetProperty("id").GetString() == reqOwnId);
        var soleReject = await mg.Post($"/api/ui/events/{E}/my-release-requests/{reqOwnId}/decision", new Dictionary<string, object?> { ["approve"] = false });
        var rowBefore = await h.Db(async d => await d.SelfReleaseRequests.AsNoTracking().SingleAsync(x => x.Id == reqOwnId));
        Check(soleList.GetProperty("selfApprovable").GetBoolean() && soleReject.Code == 409 && Code(soleReject) == "selfDecision" && rowBefore.Status == "Pending", "ほかに承認者がいなければ selfApprovable=true。ただし却下は常にできない（409 selfDecision・変わらない）");
        var soleApprove = await mg.Post($"/api/ui/events/{E}/my-release-requests/{reqOwnId}/decision", new Dictionary<string, object?> { ["approve"] = true });
        var soleRow = await h.Db(async d => await d.SelfReleaseRequests.AsNoTracking().SingleAsync(x => x.Id == reqOwnId));
        var soleRec = await h.Db(async d => await d.ApprovalRecords.AsNoTracking().SingleAsync(x => x.RequestId == reqOwnId));
        Check(soleApprove.Code == 200 && soleRow.Status == "Approved" && soleRow.DecidedBy == mgr.Id && soleRow.Reason == "", "自己承認：申請が承認済みになる");
        Check(string.IsNullOrEmpty((await Own(h, S("s1", "gt"))).User), "自己承認：登録が外れる");
        Check(soleRec.ApplicantId == mgr.Id && soleRec.ReviewerId == mgr.Id && soleRec.Result == "Approved", "自己承認：履歴の申請者・確認者・結果");
        Check(soleRec.Summary.Contains("自己承認（ほかに承認者なし）"), "自己承認：履歴の要約 " + soleRec.Summary);
        Check(soleApprove.Code == 200 && soleRow.Status == "Approved" && soleRow.DecidedBy == mgr.Id && soleRow.Reason == "" && string.IsNullOrEmpty((await Own(h, S("s1", "gt"))).User)
            && soleRec.ApplicantId == mgr.Id && soleRec.ReviewerId == mgr.Id && soleRec.Result == "Approved" && soleRec.Summary.Contains("自己承認（ほかに承認者なし）"),
            "ほかに承認者がいなければ、自分の取り消し申請を承認できる（登録が外れ、承認の履歴に「自己承認（ほかに承認者なし）」と残る）");
        await h.Db(async d => await d.Users.Where(x => others.Contains(x.Id)).ExecuteUpdateAsync(u => u.SetProperty(x => x.Enabled, true)));
        await Assign(h, S("s1", "gt"), mgr, cu);
        var reqOwn2 = (await Mine(mg, E, [S("s1", "gt")])).Json().GetProperty("requests").EnumerateArray().Single().GetProperty("id").GetString()!;
        var backBlocked = await mg.Post($"/api/ui/events/{E}/my-release-requests/{reqOwn2}/decision", new Dictionary<string, object?> { ["approve"] = true });
        Check(backBlocked.Code == 409 && Code(backBlocked) == "selfDecision", "ほかの管理者が有効に戻れば、自分の申請は再び承認できない");
        await mg.Post($"/api/ui/events/{E}/my-release-requests/{reqOwn2}/cancel", new Dictionary<string, object?>());
        // 他のイベントの管理者・判断の対象外
        var other = await mg.Post($"/api/ui/events/{E2}/my-release-requests/{reqC}/decision", new Dictionary<string, object?> { ["approve"] = true });
        Check(other.Code == 404, "担当でないイベントでは判断できない（404）");

        // ---- 他人の枠・存在しない枠・他イベント・削除済み曲の枠は全件拒否（申請も作らない） ----
        await ResetAll(h); await h.Db(async d => await d.SelfReleaseRequests.ExecuteDeleteAsync());
        await Assign(h, S("s1", "gt"), ua, cu); await Assign(h, S("s2", "gt"), ub, cu); await Assign(h, Sl(E2, "s1", "gt"), ub, E2 + ":cu"); await Assign(h, Sl(E, "sx", "gt"), ua, cu);
        s0 = await State(h);
        var notMine = await Mine(a, E, [S("s1", "gt"), S("s2", "gt")]);
        Check(notMine.Code == 409 && Code(notMine) == "assignmentChanged" && notMine.Json().GetProperty("slotIds").EnumerateArray().Select(x => x.GetString()).SequenceEqual([S("s2", "gt")]) && s0 == await State(h) && await h.Db(async d => await d.SelfReleaseRequests.CountAsync()) == 0, "他人の枠が1つでも含まれれば全件拒否（申請を作らない）");
        var missing = await Mine(a, E, [E + ":nothing"]); var otherEvent = await Mine(a, E, [Sl(E2, "s1", "gt")]); var deleted = await Mine(a, E, [Sl(E, "sx", "gt")]);
        Check(new[] { missing, otherEvent, deleted }.All(r => r.Code == 409 && Code(r) == "assignmentChanged") && await h.Db(async d => await d.SelfReleaseRequests.CountAsync()) == 0, "存在しない・他イベント・削除済み曲の枠も拒否");
        Check((await Mine(a, E, [], true)).Code == 409 && Code(await Mine(a, E, [], true)) == "assignmentChanged", "観覧していない本人の観覧の申請は拒否");
        Check((await Mine(mg, E, [S("s1", "gt")])).Code == 409, "担当管理者でもこのAPIで他人の枠は申請できない");

        // ---- フェーズ：受付フェーズ（Custom）の間だけ申請できる ----
        await ResetAll(h); await Assign(h, S("s1", "gt"), ua, cu);
        s0 = await State(h);
        var wrongPhase = await Mine(a, E, [S("s1", "gt")], phase: E + ":p1");
        Check(wrongPhase.Code == 409 && Code(wrongPhase) == "phaseChanged" && wrongPhase.Json().GetProperty("currentPhaseId").GetString() == cu && s0 == await State(h), "画面のフェーズと違えば409 phaseChanged");
        await Activate(h, E, "view");
        var closed = await Mine(a, E, [S("s1", "gt")], phase: E + ":view");
        Check(closed.Code == 409 && Code(closed) == "phaseClosed" && s0 == await State(h), "受付フェーズ（Custom）でなければ409 phaseClosed");
        await Activate(h, E, "hidden");
        Check((await Mine(a, E, [S("s1", "gt")], phase: E + ":hidden")).Code == 404, "Hiddenは閲覧できない本人には404");
        await Activate(h, E, "cu");

        // ---- 理由の検査・権限を失った本人 ----
        Check((await Mine(a, E, [S("s1", "gt")], reason: "ab")).Code == 400 && Code(await Mine(a, E, [S("s1", "gt")], reason: "ab")) == "reason", "理由が3字未満は400 reason");
        Check(Code(await Mine(a, E, [S("s1", "gt")], reason: new string('あ', 501))) == "reason" && Code(await Mine(a, E, [S("s1", "gt")], reason: "理由\u0001です")) == "reason", "501字・制御文字は400 reason");
        var du = await h.SeedUser("sr-dis", "合成 停止予定"); await Assign(h, S("s2", "gt"), du, cu);
        var (dc, _) = await h.Login(du);
        await h.Db(async d => await d.Users.Where(x => x.Id == du.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Enabled, false)));
        s0 = await State(h);
        var disabled = await Mine(dc, E, [S("s2", "gt")]);
        Check(disabled.Code == 401 && NoStore(disabled) && s0 == await State(h), "無効化された本人は401で何も書かない");

        // ---- 承認の途中失敗は全体を巻き戻す ----
        var reqF = (await Mine(a, E, [S("s1", "gt")])).Json().GetProperty("requests").EnumerateArray().Single().GetProperty("id").GetString()!;
        foreach (var (trigger, table, timing, when) in new[] { ("fail_sr_part", "SongParts", "UPDATE", "NEW.AssignedUserId IS NULL"), ("fail_sr_op", "RegistrationOperations", "INSERT", "1=1"), ("fail_sr_aud", "Audits", "INSERT", "NEW.Action='SongPartReleased'") })
        {
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE {timing} ON {table} WHEN {when} BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
            var snapshot = await State(h);
            var failed = await mg.Post($"/api/ui/events/{E}/my-release-requests/{reqF}/decision", new Dictionary<string, object?> { ["approve"] = true });
            Check(failed.Code == 500 && NoStore(failed) && !failed.Body.Contains("forced") && snapshot == await State(h) && (await Own(h, S("s1", "gt"))).User == ua.Id && (await h.Db(async d => await d.SelfReleaseRequests.AsNoTracking().SingleAsync(x => x.Id == reqF))).Status == "Pending",
                "承認の途中失敗（" + trigger + "）は500（詳細なし）で、枠・操作記録・監査・申請の状態を全体で巻き戻す");
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        Check((await mg.Post($"/api/ui/events/{E}/my-release-requests/{reqF}/decision", new Dictionary<string, object?> { ["approve"] = true })).Code == 200 && (await Own(h, S("s1", "gt"))).User is null, "（後始末）失敗の原因を除けば承認できる");

        // ---- 本文上限：32KiB ----
        var huge = $"{{\"operationId\":\"{Op()}\",\"phaseId\":\"{cu}\",\"slotIds\":[],\"spectator\":true,\"reason\":\"理由です\",\"x\":\"{new string('a', EventEntryEndpoints.CommentBodyLimit)}\"}}";
        var tooBig = await SRaw(a, E, huge);
        Check(tooBig.Code == 413 && NoStore(tooBig), "本文が32KiBを超えると413");

        // ---- 同時実行：同じ申請の判断は1回だけ確定する ----
        await ResetAll(h); await h.Db(async d => await d.SelfReleaseRequests.ExecuteDeleteAsync()); await Assign(h, S("s1", "gt"), ua, cu);
        var reqP = (await Mine(a, E, [S("s1", "gt")])).Json().GetProperty("requests").EnumerateArray().Single().GetProperty("id").GetString()!;
        var par = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => (i % 2 == 0 ? mg : ga).Post($"/api/ui/events/{E}/my-release-requests/{reqP}/decision", new Dictionary<string, object?> { ["approve"] = true })));
        Check(par.Count(r => r.Code == 200) == 1 && par.Count(r => r.Code == 409) == 5 && (await h.Db(async d => await d.RegistrationOperations.CountAsync())) == 1 && (await h.Db(async d => await d.Audits.CountAsync(x => x.Action == EventReleaseService.ReleasedAction))) == 1, "同じ申請の並列の承認は1回だけ確定する（残りは409）");

        // ---- 流量（ユーザー別） ----
        await using (var limited = await Harness.StartAsync(o => { o.SelfReleaseUserPermitLimit = 2; o.IpPermitLimit = 100000; }))
        {
            var u = await limited.SeedUser("sr-lim"); var v = await limited.SeedUser("sr-lim2");
            await SeedEvent(limited, "sr-l", active: "cu"); await Allow(limited, "sr-l");
            var (lc, _) = await limited.Login(u); var (lc2, _) = await limited.Login(v);
            await lc.Csrf(); await lc2.Csrf();
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await Mine(lc, "sr-l", [], true, phase: "sr-l:cu"); codes.Add(last.Code); }
            Check(codes[0] == 409 && codes[1] == 409 && codes.Skip(2).All(x => x == 429) && NoStore(last!), "ユーザー別の流量制限（3回目から429・no-store。最初の2回は観覧していないので409）");
            Check((await Mine(lc2, "sr-l", [], true, phase: "sr-l:cu")).Code == 409, "制限は他の利用者へ及ばない");
        }
        await using (var limited = await Harness.StartAsync(o => { o.IpPermitLimit = 100000; }))
        {
            Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.Extensions.Options.IOptions<EventAdminOptions>>(limited.App.Services).Value.SelfReleaseSettingUserPermitLimit = 2;
            var m1 = await limited.SeedUser("srs-lim", admin: true); var m2 = await limited.SeedUser("srs-lim2", admin: true);
            await SeedEvent(limited, "srs-l");
            var (lc, _) = await limited.Login(m1); var (lc2, _) = await limited.Login(m2);
            await lc.Csrf(); await lc2.Csrf();
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await Setting(lc, "srs-l", i % 2 == 0); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 200 && codes.Skip(2).All(x => x == 429) && NoStore(last!), "許可設定のユーザー別の流量制限（3回目から429・no-store）");
            Check((await Setting(lc2, "srs-l", true)).Code == 200, "許可設定の制限は他の管理者へ及ばない");
        }
        Check(!h.Logs.Text.Contains("example.invalid"), "ログへメールを出さない");
    }
}
