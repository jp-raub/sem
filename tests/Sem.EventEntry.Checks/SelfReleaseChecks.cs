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

    static Task<Resp> Mine(Client c, string e, string[] slots, bool spectator = false, string? op = null, string? phase = null) =>
        c.Post(SPath(e), new Dictionary<string, object?> { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["phaseId"] = phase ?? e + ":cu", ["slotIds"] = slots, ["spectator"] = spectator });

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
            $"{{\"operationId\":{opJson ?? "\"" + op + "\""},\"phaseId\":{phase},\"slotIds\":{slots},\"spectator\":{spectator}{extra}}}";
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
        Check(dDefault.Code == 200 && dNames[^2] == "selfReleaseAllowed" && dNames[^1] == "waitlist" && dDefault.Json().GetProperty("selfReleaseAllowed").ValueKind == JsonValueKind.False, "詳細の読取の末尾に selfReleaseAllowed=false（追加の読取要求は無い）");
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

        // ---- 成功：本人の枠だけを取り消す ----
        await Assign(h, S("s2", "dr"), ua, cu); await Assign(h, S("s1", "vo"), ub, cu);
        var before = await Own(h, S("s1", "gt"));
        var op1 = Op();
        var ok = await Mine(a, E, [S("s1", "gt")], op: op1);
        Check(ok.Code == 200 && NoStore(ok) && Keys(ok) == "operationId,released,removed,results" && ok.Json().GetProperty("operationId").GetString() == op1 && ok.Json().GetProperty("released").GetInt32() == 1 && ok.Json().GetProperty("removed").GetInt32() == 0 && Results(ok).SequenceEqual(["slot:released"]),
            "本人の枠の取り消しが200（operationId・results・released・removed だけ）");
        Check(!ok.Body.Contains(ua.Id) && !ok.Body.Contains("アルファ") && !ok.Body.Contains("example.invalid"), "応答に利用者ID・名前・メールを含めない");
        var after = await Own(h, S("s1", "gt"));
        Check(before.User == ua.Id && after.User is null && after.Phase is null && after.Version == before.Version + 1, "枠が空き（AssignedUserId・PhaseId が空）になり、行版が1進む");
        Check((await Own(h, S("s2", "dr"))).User == ua.Id && (await Own(h, S("s1", "vo"))).User == ub.Id, "指定していない自分の枠・他人の枠は変わらない");
        var ops = await h.Db(async d => await d.RegistrationOperations.AsNoTracking().OrderBy(x => x.Id).ToListAsync());
        Check(ops.Count == 1 && ops[0].Id.StartsWith("slf:") && ops[0].Id.EndsWith("/0") && ops[0].Id.Length == 4 + 32 + 2 && ops[0].Kind == "Release" && ops[0].ActorId == ua.Id && ops[0].SubjectId == ua.Id && ops[0].EventId == E && ops[0].PhaseId == cu && ops[0].Reason == EventEntryService.SelfReleaseReason && ops[0].RequestHash.Length == 32,
            "操作記録は Kind=Release・slf:・操作者＝対象者＝本人・固定の理由・内容のハッシュ");
        var audits = await h.Db(async d => await d.Audits.AsNoTracking().OrderBy(x => x.Id).ToListAsync());
        Check(audits.Count == 1 && audits[0].Action == EventReleaseService.ReleasedAction && audits[0].ActorId == ua.Id && audits[0].EntityId == E + ":s1" && audits[0].Id.StartsWith("slf:") && audits[0].Detail == "本人による枠の取り消し：理由＝本人の操作",
            "監査は管理者の解除と同じ Action で、操作者＝本人・Detail は本人による取り消しと分かる固定語");
        Check(!JsonSerializer.Serialize(audits).Contains("アルファ") && !JsonSerializer.Serialize(audits).Contains(ub.Id) && !JsonSerializer.Serialize(ops).Contains("アルファ"), "監査・操作記録に名前・他人のIDを残さない");
        Check(await h.Db(async d => await d.BusinessNotifications.CountAsync()) == 0, "本人の操作なので解除メール・通知は積まない");
        var inbox = await h.Db(async d => await d.Messages.AsNoTracking().OrderBy(x => x.Id).ToListAsync());
        Check(inbox.Count == 1 && inbox[0].UserId == mgr.Id && inbox[0].Title == "参加者が登録を取り消しました" && inbox[0].Body.Contains("アルファ") && inbox[0].Body.Contains("合成の登録 " + E) && inbox[0].Body.Contains("演奏パート1件"),
            "担当管理者の受信箱へだけ即時通知（取り消した本人・他のイベントの管理者には届かない）");
        Check(await h.Db(async d => await d.AdminNotificationDeliveries.CountAsync()) == 0, "端末を登録していない担当管理者には Push の配信行を作らない（メールは既定で受け取らない）");
        Check((await h.Db(async d => await d.EventParticipantStates.AsNoTracking().SingleAsync(x => x.EventId == E && x.UserId == ua.Id))).RowVersion >= 1, "参加状態の行版を進める");
        var det = await a.Get($"/api/ui/events/{E}");
        var slotView = det.Json().GetProperty("slots").EnumerateArray().Single(x => x.GetProperty("id").GetString() == S("s1", "gt"));
        Check(det.Json().GetProperty("selfState").GetString() == "performer" && slotView.GetProperty("displayName").ValueKind == JsonValueKind.Null, "詳細では枠が空きに戻り、他の枠が残る本人は演奏者のまま");

        // ---- 冪等 ----
        var afterOk = await State(h);
        var replay = await Mine(a, E, [S("s1", "gt")], op: op1);
        Check(replay.Code == 200 && Results(replay).SequenceEqual(["slot:released"]) && replay.Json().GetProperty("released").GetInt32() == 1 && afterOk == await State(h), "同じ操作番号・同じ内容の再送は保存済みの結果（released）を返し、何も書かない");
        await Allow(h, E, false);
        var replayOff = await Mine(a, E, [S("s1", "gt")], op: op1);
        var newOff = await Mine(a, E, [S("s2", "dr")]);
        Check(replayOff.Code == 200 && Results(replayOff).SequenceEqual(["slot:released"]) && newOff.Code == 409 && Code(newOff) == "selfReleaseDisabled" && afterOk == await State(h) && (await Own(h, S("s2", "dr"))).User == ua.Id,
            "許可を外した後も、成功済みの同じ操作番号の再送は保存済みの結果を返し、新しい取り消しは selfReleaseDisabled");
        await Allow(h, E, true);
        var reuse = await Mine(a, E, [S("s2", "dr")], op: op1);
        Check(reuse.Code == 409 && Code(reuse) == "operationId" && NoStore(reuse) && afterOk == await State(h) && (await Own(h, S("s2", "dr"))).User == ua.Id, "別内容の同じ操作番号は409 operationId で何も書かない");
        var reuseOther = await Mine(b, E, [S("s1", "vo")], op: op1);
        Check(reuseOther.Code == 200 && Results(reuseOther).SequenceEqual(["slot:released"]) && (await Own(h, S("s1", "vo"))).User is null, "他の本人の同じ操作番号は別の操作（ブラボーが自分の枠を取り消す）");
        var afterOk2 = await State(h);
        var again = await Mine(a, E, [S("s1", "gt")]);
        var afterAgain = await State(h);
        Check(again.Code == 200 && Results(again).SequenceEqual(["slot:already"]) && again.Json().GetProperty("released").GetInt32() == 0 && (await h.Db(async d => await d.RegistrationOperations.CountAsync())) == 2 && afterAgain == afterOk2,
            "既に空いた枠は新しい操作番号でも already で、何も記録しない");

        // ---- 他人の枠・存在しない枠・他イベント・削除済み曲の枠は全件拒否 ----
        await ResetAll(h);
        await Assign(h, S("s1", "gt"), ua, cu); await Assign(h, S("s2", "gt"), ub, cu); await Assign(h, Sl(E2, "s1", "gt"), ub, E2 + ":cu"); await Assign(h, Sl(E, "sx", "gt"), ua, cu);
        s0 = await State(h);
        var other = await Mine(a, E, [S("s1", "gt"), S("s2", "gt")]);
        Check(other.Code == 409 && Code(other) == "assignmentChanged" && NoStore(other) && other.Json().GetProperty("slotIds").EnumerateArray().Select(x => x.GetString()).SequenceEqual([S("s2", "gt")]) && s0 == await State(h), "他人の枠を含む要求は409 assignmentChanged で全件拒否（自分の枠も取り消さない）");
        var missing = await Mine(a, E, [S("s1", "gt"), E + ":nothing"]); var otherEvent = await Mine(a, E, [Sl(E2, "s1", "gt")]); var deleted = await Mine(a, E, [Sl(E, "sx", "gt")]); var deletedDef = await Mine(a, E, [Sl(E, "s1", "dx")]);
        Check(new[] { missing, otherEvent, deleted, deletedDef }.All(r => r.Code == 409 && Code(r) == "assignmentChanged") && missing.Body == other.Body.Replace(S("s2", "gt"), E + ":nothing") && s0 == await State(h), "存在しない枠・他イベントの枠・削除済みの曲／定義の枠も同じ409で何も書かない（他人の枠と区別しない）");
        Check((await Own(h, S("s2", "gt"))).User == ub.Id && (await Own(h, Sl(E2, "s1", "gt"))).User == ub.Id, "他人の枠は残る");
        var admin = await Mine(mg, E, [S("s1", "gt")]);
        Check(admin.Code == 409 && Code(admin) == "assignmentChanged" && (await Own(h, S("s1", "gt"))).User == ua.Id && s0 == await State(h), "担当管理者でもこのAPIで他人の枠は取り消せない（管理者の解除は別API）");

        // ---- 観覧のみの取り消し ----
        await ResetAll(h);
        await Spec(h, E, ub); await Assign(h, S("s1", "gt"), ua, cu);
        var op2 = Op();
        var rs = await Mine(b, E, [], true, op2);
        Check(rs.Code == 200 && Results(rs).SequenceEqual(["spectator:removed"]) && rs.Json().GetProperty("removed").GetInt32() == 1 && rs.Json().GetProperty("released").GetInt32() == 0 && !rs.Body.Contains(ub.Id), "観覧のみの取り消しが200 removed（利用者IDは返さない）");
        Check(await h.Db(async d => await d.EventSpectators.CountAsync(x => x.EventId == E)) == 0, "観覧の行が削除される");
        var sOps = await h.Db(async d => await d.RegistrationOperations.AsNoTracking().ToListAsync());
        var sAud = await h.Db(async d => await d.Audits.AsNoTracking().ToListAsync());
        Check(sOps.Count == 1 && sOps[0].Kind == "RemoveSpectator" && sOps[0].Id.StartsWith("slf:") && sOps[0].ActorId == ub.Id && sOps[0].SubjectId == ub.Id && sAud.Count == 1 && sAud[0].Action == EventReleaseService.RemovedAction && sAud[0].ActorId == ub.Id && sAud[0].EntityId == E && sAud[0].Detail == "観覧申込みの削除：理由＝本人の操作",
            "観覧の取り消しは RemoveSpectator の操作記録と SpectatorRemoved の監査（操作者＝本人）");
        Check(await h.Db(async d => await d.BusinessNotifications.CountAsync()) == 0 && (await Own(h, S("s1", "gt"))).User == ua.Id, "通知は積まず、他人の枠は変わらない");
        var sState = await State(h);
        var rsAgain = await Mine(b, E, [], true);
        var rsReplay = await Mine(b, E, [], true, op2);
        Check(rsAgain.Code == 200 && Results(rsAgain).SequenceEqual(["spectator:already"]) && rsReplay.Code == 200 && Results(rsReplay).SequenceEqual(["spectator:removed"]) && sState == await State(h), "観覧が無ければ already（何も書かない）。同じ操作番号の再送は保存済みの結果");
        var notSpec = await Mine(a, E, [], true);
        Check(notSpec.Code == 200 && Results(notSpec).SequenceEqual(["spectator:already"]) && (await Own(h, S("s1", "gt"))).User == ua.Id && sState == await State(h), "観覧していない本人（演奏者）の観覧の取り消しは already で、演奏の枠は変わらない");
        await Spec(h, E, ub); await Assign(h, S("s3", "vo"), ub, cu);
        var mixedR = await Mine(b, E, [S("s3", "vo"), S("s4", "vo")], true);
        Check(mixedR.Code == 200 && Results(mixedR).SequenceEqual(["slot:released", "slot:already", "spectator:removed"]) && mixedR.Json().GetProperty("released").GetInt32() == 1 && mixedR.Json().GetProperty("removed").GetInt32() == 1, "枠と観覧を同じ要求で取り消せる（要求順の項目別結果）");
        Check((await Own(h, S("s3", "vo"))).User is null && await h.Db(async d => await d.EventSpectators.CountAsync(x => x.EventId == E)) == 0 && await h.Db(async d => await d.RegistrationOperations.CountAsync()) == 3, "枠の解除と観覧の削除が同じ操作として記録される（枠と観覧で別の行）");
        var detB = await b.Get($"/api/ui/events/{E}");
        Check(detB.Json().GetProperty("selfState").GetString() == "none", "全て取り消すと詳細の selfState は none（観覧申込みが再び可能）");

        // ---- フェーズ：受付フェーズ（Custom）の間だけ ----
        await ResetAll(h);
        await Assign(h, S("s1", "gt"), ua, cu);
        s0 = await State(h);
        var wrongPhase = await Mine(a, E, [S("s1", "gt")], phase: E + ":p1");
        Check(wrongPhase.Code == 409 && Code(wrongPhase) == "phaseChanged" && wrongPhase.Json().GetProperty("currentPhaseId").GetString() == cu && s0 == await State(h), "画面のフェーズと違えば409 phaseChanged（現在のフェーズIDを返し、何も書かない）");
        foreach (var closed in new[] { "view" })
        {
            await Activate(h, E, closed);
            var r = await Mine(a, E, [S("s1", "gt")], phase: E + ":" + closed);
            Check(r.Code == 409 && Code(r) == "phaseClosed" && r.Json().GetProperty("error").GetString()!.Contains("取り消し") && s0 == await State(h), "受付フェーズ（Custom）でなければ409 phaseClosed（" + closed + "）");
            var rSpec = await Mine(a, E, [], true, phase: E + ":" + closed);
            Check(rSpec.Code == 409 && Code(rSpec) == "phaseClosed", "観覧の取り消しも同じ（" + closed + "）");
        }
        await Activate(h, E, "hidden");
        Check((await Mine(a, E, [S("s1", "gt")], phase: E + ":hidden")).Code == 404 && s0 == await State(h), "Hiddenは閲覧できない本人には404");
        await Activate(h, E, "c0");
        var zero = await Mine(a, E, [S("s1", "gt")], phase: E + ":c0");
        Check(zero.Code == 200 && Results(zero).SequenceEqual(["slot:released"]), "曲数上限が0（演奏登録は受付なし）のCustomでも取り消しはできる");
        await Activate(h, E, "cu"); await ResetAll(h); await Assign(h, S("s1", "gt"), ua, cu);
        var opR = Op();
        Check((await Mine(a, E, [S("s1", "gt")], op: opR)).Code == 200, "（準備）取り消す");
        await Activate(h, E, "view");
        var late = await Mine(a, E, [S("s1", "gt")], op: opR);
        Check(late.Code == 200 && Results(late).SequenceEqual(["slot:released"]), "取り消し後にフェーズが閉じても、同じ操作番号の再送は保存済みの結果を返す");
        await Activate(h, E, "cu");
        // 取り消し後に同じ枠へ再登録できる（既存の登録との整合）
        var reg = await Reg(a, E, "cu", [S("s1", "gt")]);
        Check(reg.Code == 200 && St(reg).SequenceEqual(["registered"]) && (await Own(h, S("s1", "gt"))).User == ua.Id, "取り消した枠へ、同じ本人が再び登録できる");

        // ---- 権限を失った本人・限定セッションは書かない ----
        await ResetAll(h);
        await Assign(h, S("s1", "gt"), ua, cu);
        var du = await h.SeedUser("sr-dis", "合成 停止予定"); await Assign(h, S("s2", "gt"), du, cu);
        var (dc, _) = await h.Login(du);
        await h.Db(async d => await d.Users.Where(x => x.Id == du.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Enabled, false)));
        s0 = await State(h);
        var disabled = await Mine(dc, E, [S("s2", "gt")]);
        Check(disabled.Code == 401 && NoStore(disabled) && s0 == await State(h), "無効化された本人は401で何も書かない");

        // ---- 途中失敗は全体を巻き戻す ----
        foreach (var (trigger, table, timing, when) in new[] { ("fail_sr_part", "SongParts", "UPDATE", "NEW.AssignedUserId IS NULL"), ("fail_sr_op", "RegistrationOperations", "INSERT", "1=1"), ("fail_sr_aud", "Audits", "INSERT", "1=1") })
        {
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE {timing} ON {table} WHEN {when} BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
            var snapshot = await State(h);
            var failed = await Mine(a, E, [S("s1", "gt")]);
            Check(failed.Code == 500 && NoStore(failed) && !failed.Body.Contains("forced") && !failed.Body.Contains(table) && snapshot == await State(h) && (await Own(h, S("s1", "gt"))).User == ua.Id,
                "途中失敗（" + trigger + "）は500（詳細なし）で、枠・操作記録・監査を全体で巻き戻す");
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        Check((await Mine(a, E, [S("s1", "gt")])).Code == 200 && (await Own(h, S("s1", "gt"))).User is null, "（後始末）失敗の原因を除けば取り消せる");

        // ---- 保存データを判定できない場合は422 ----
        await ResetAll(h); await Assign(h, S("s1", "gt"), ua, cu);
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E)).OpensAt = "2027-01-01T00:00:00.000Z"; await d.SaveChangesAsync(); });
        s0 = await State(h);
        var bad = await Mine(a, E, [S("s1", "gt")]);
        Check(bad.Code == 422 && NoStore(bad) && s0 == await State(h), "保存済みデータが判定不能なら422で何も書かない");
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E)).OpensAt = null; await d.SaveChangesAsync(); });

        // ---- 本文上限：32KiB ----
        var huge = $"{{\"operationId\":\"{Op()}\",\"phaseId\":\"{cu}\",\"slotIds\":[],\"spectator\":true,\"x\":\"{new string('a', EventEntryEndpoints.CommentBodyLimit)}\"}}";
        var tooBig = await SRaw(a, E, huge);
        Check(tooBig.Code == 413 && NoStore(tooBig), "本文が32KiBを超えると413");

        // ---- 同時実行 ----
        await ResetAll(h); await Assign(h, S("s1", "gt"), ua, cu);
        var opC = Op();
        var same = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Mine(a, E, [S("s1", "gt")], op: opC)));
        Check(same.All(r => r.Code == 200 && Results(r).SequenceEqual(["slot:released"])) && (await h.Db(async d => await d.RegistrationOperations.CountAsync())) == 1 && (await h.Db(async d => await d.Audits.CountAsync())) == 1, "同じ操作番号の10並列は全て released で、1回だけ書く");
        await ResetAll(h); await Assign(h, S("s1", "gt"), ua, cu);
        var diff = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Mine(a, E, [S("s1", "gt")])));
        Check(diff.All(r => r.Code == 200) && diff.Count(r => Results(r)[0] == "slot:released") == 1 && diff.Count(r => Results(r)[0] == "slot:already") == 7 && (await h.Db(async d => await d.RegistrationOperations.CountAsync())) == 1 && (await Own(h, S("s1", "gt"))).Version == 2,
            "別の操作番号の8並列は released が1件・残りは already（二重に書かない・行版は1だけ進む）");
        await ResetAll(h); await Assign(h, S("s1", "gt"), ua, cu);
        var race = await Task.WhenAll(Mine(a, E, [S("s1", "gt")]), Rel(mg, E, [B("管理者の解除", [(S("s1", "gt"), ua)])]));
        var raceOwner = (await Own(h, S("s1", "gt"))).User;
        Check(race[0].Code == 200 && race[1].Code == 200 && raceOwner is null && (await h.Db(async d => await d.Audits.CountAsync(x => x.Action == EventReleaseService.ReleasedAction))) == 1, "本人の取り消しと管理者の解除が同時でも、枠は1回だけ空く（もう一方は already）");

        // ---- 流量（ユーザー別） ----
        await using (var limited = await Harness.StartAsync(o => { o.SelfReleaseUserPermitLimit = 2; o.IpPermitLimit = 100000; }))
        {
            var u = await limited.SeedUser("sr-lim"); var v = await limited.SeedUser("sr-lim2");
            await SeedEvent(limited, "sr-l", active: "cu"); await Allow(limited, "sr-l");
            var (lc, _) = await limited.Login(u); var (lc2, _) = await limited.Login(v);
            await lc.Csrf(); await lc2.Csrf();
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await Mine(lc, "sr-l", [], true, phase: "sr-l:cu"); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 200 && codes.Skip(2).All(x => x == 429) && NoStore(last!), "ユーザー別の流量制限（3回目から429・no-store）");
            Check((await Mine(lc2, "sr-l", [], true, phase: "sr-l:cu")).Code == 200, "制限は他の利用者へ及ばない");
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
