#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;

/// <summary>
/// 管理者による解除API（POST /api/ui/events/{id}/releases。WP16 PR③）の検査。実HTTP経路・合成DB・偽の時計。
/// 登録・解除の同時実行は ReleaseConcurrencyChecks.cs。応答・監査・操作記録・ログへ、理由・名前・メールを出さないことも確かめる。
/// </summary>
static class ReleaseChecks
{
    internal const string ReasonSentinel = "理由SENTINEL-release-7d2f";

    /// <summary>解除のユーザー別の流量制限を（既定30回/分から）実質無制限にする。ホストの起動後に、同じ設定オブジェクトを書き換える（Harness.cs を変えない）。</summary>
    internal static void Unlimit(Harness h) => h.App.Services.GetRequiredService<IOptions<EventAdminOptions>>().Value.ReleaseUserPermitLimit = 1_000_000;

    internal static string RPath(string id) => $"/api/ui/events/{id}/releases";
    internal static Task<Resp> RRaw(Client c, string e, string json) => c.Send(HttpMethod.Post, RPath(e), json);
    internal static string Op() => Guid.NewGuid().ToString();

    internal static object B(string reason, (string Slot, Seed User)[]? slots = null, params Seed[] spectators) => new Dictionary<string, object>
    {
        ["reason"] = reason,
        ["slots"] = (slots ?? []).ToDictionary(x => x.Slot, x => x.User.Id),
        ["spectators"] = spectators.Select(x => x.Id).ToArray()
    };

    internal static Task<Resp> Rel(Client c, string e, object[] batches, string? op = null) =>
        c.Post(RPath(e), new Dictionary<string, object?> { ["operationId"] = op ?? Op(), ["batches"] = batches });

    static string RawBody(string batchesJson, string? op = null) => $"{{\"operationId\":\"{op ?? Op()}\",\"batches\":{batchesJson}}}";
    static string Bt(string reasonJson, string slotsJson = "{}", string spectatorsJson = "[]") => $"{{\"reason\":{reasonJson},\"slots\":{slotsJson},\"spectators\":{spectatorsJson}}}";
    static string One(string reasonJson, string slotsJson = "{}", string spectatorsJson = "[]") => "[" + Bt(reasonJson, slotsJson, spectatorsJson) + "]";

    internal static Task Assign(Harness h, string slot, Seed user, string phaseId) => h.Db(async d =>
        await d.SongParts.Where(x => x.Id == slot).ExecuteUpdateAsync(u => u.SetProperty(x => x.AssignedUserId, user.Id).SetProperty(x => x.PhaseId, phaseId).SetProperty(x => x.RowVersion, x => x.RowVersion + 1)));

    internal static Task Spec(Harness h, string e, Seed user, string at = "2026-10-26T00:00:00.000Z") => h.Db(async d =>
    {
        d.EventSpectators.Add(new EventSpectator { EventId = e, UserId = user.Id, RegisteredAt = at, RegisteredBy = user.Id });
        await d.SaveChangesAsync();
    });

    /// <summary>登録・観覧・操作記録・監査・参加状態を全て元（空き・記録なし）へ戻す（解除は行版を進めるため、全枠の行版も0へ戻す）。</summary>
    internal static Task ResetAll(Harness h) => h.Db(async d =>
    {
        await d.SongParts.ExecuteUpdateAsync(u => u.SetProperty(x => x.AssignedUserId, (string?)null).SetProperty(x => x.PhaseId, (string?)null).SetProperty(x => x.RowVersion, 0L));
        await d.BusinessNotifications.ExecuteDeleteAsync();
        await d.RegistrationMailItems.ExecuteDeleteAsync();
        await d.RegistrationOperations.ExecuteDeleteAsync();
        await d.Audits.ExecuteDeleteAsync();
        await d.EventSpectators.ExecuteDeleteAsync();
        await d.EventParticipantStates.ExecuteDeleteAsync();
    });

    static async Task<(string? User, string? Phase, long Version)> Own(Harness h, string slot) => await h.Db(async d =>
    {
        var s = await d.SongParts.AsNoTracking().SingleAsync(x => x.Id == slot);
        return (s.AssignedUserId, s.PhaseId, s.RowVersion);
    });

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        Unlimit(h);
        var ua = await h.SeedUser("ra", "合成 アルファ"); var ub = await h.SeedUser("rb", "合成 ブラボー"); var uc = await h.SeedUser("rc", "合成 チャーリー");
        var admin = await h.SeedUser("radm", "合成 全体管理者", admin: true);
        var mgr = await h.SeedUser("rmgr", "合成 担当管理者"); var other = await h.SeedUser("rother", "合成 別イベントの管理者");
        const string E1 = "re1", E2 = "re2", EH = "re-h", EW = "re-w";
        await SeedEvent(h, E1, admins: mgr);
        await SeedEvent(h, E2, admins: other);
        await SeedEvent(h, EH, active: "hidden", admins: mgr);
        await SeedEvent(h, EW, admins: mgr);
        var anon = h.NewClient();
        var (a, _) = await h.Login(ua); var (mg, _) = await h.Login(mgr); var (adm, _) = await h.Login(admin); var (oth, _) = await h.Login(other);
        foreach (var x in new[] { a, mg, adm, oth }) await x.Csrf();
        var cuPhase = E1 + ":cu";

        // ---- 認証・権限（入力検査より先） ---------------------------------------------------------------------------
        await Assign(h, Sl(E1, "s1", "gt"), ua, cuPhase);
        var s0 = await State(h);
        var good = new[] { B(ReasonSentinel, [(Sl(E1, "s1", "gt"), ua)]) };
        var anonR = await Rel(anon, E1, good); Check(anonR.Code == 401 && NoStore(anonR), "未認証は401・no-store " + anonR.Code + anonR.Body + anonR.Headers);
        Check((await RRaw(anon, E1, "{}")).Code == 401 && (await RRaw(anon, "nonexistent", "{}")).Code == 401, "未認証は入力検査・存在確認より先に401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{mgr.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await Rel(limited, E1, good)).Code == 403 && (await RRaw(limited, E1, "{}")).Code == 403, "限定Cookie(" + kind + ")は403（入力検査より先）");
        }
        var dis = await h.SeedUser("rdis", admin: true); var unc = await h.SeedUser("runc", admin: true); var stamp = await h.SeedUser("rstamp", admin: true); var rev = await h.SeedUser("rrev", admin: true);
        var (cd, _) = await h.Login(dis); var (cu, _) = await h.Login(unc); var (cs, _) = await h.Login(stamp); var (cr, rvSession) = await h.Login(rev);
        await h.Db(async d =>
        {
            (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false;
            (await d.Users.SingleAsync(u => u.Id == unc.Id)).EmailConfirmed = false;
            (await d.Users.SingleAsync(u => u.Id == stamp.Id)).SecurityStamp = Guid.NewGuid().ToString("N");
            d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(rvSession), UserId = rev.Id, RevokedAt = "2026-10-26T00:00:00Z" });
            await d.SaveChangesAsync();
        });
        foreach (var (cl, label) in new[] { (cd, "停止中"), (cu, "メール未確認"), (cs, "SecurityStamp不一致"), (cr, "失効セッション") })
            Check((await Rel(cl, E1, good)).Code == 401, label + "（全体管理者でも）は401");
        // 一般の利用者・別イベントの担当管理者・不明なイベントは区別できない同じ404（入力検査の結果も返さない）
        var plain = await Rel(a, E1, good); var foreign = await Rel(oth, E1, good); var unknown = await Rel(adm, "nonexistent", good);
        var plainBad = await RRaw(a, E1, "{}"); var foreignBad = await RRaw(oth, E1, RawBody("[]"));
        Check(plain.Code == 404 && foreign.Code == 404 && unknown.Code == 404 && plain.Body == foreign.Body && plain.Body == unknown.Body && plain.Headers == foreign.Headers && plain.Headers == unknown.Headers && NoStore(plain), "一般利用者・別イベントの担当管理者・不明なイベントは同じ本文・ヘッダーの404");
        Check(plainBad.Code == 404 && plainBad.Body == plain.Body && foreignBad.Code == 404 && foreignBad.Body == plain.Body, "権限の確認は入力検査（400）より先に404");
        Check(s0 == await State(h), "権限エラーでは何も書かない");

        // ---- 境界・入力検査 -----------------------------------------------------------------------------------------
        var okOp = Op();
        Check((await mg.Send(HttpMethod.Get, RPath(E1), sendOrigin: false, csrfHeader: false)).Code is 404 or 405, "GETは受け付けない（解除APIはPOSTだけ）");
        Check((await mg.Send(HttpMethod.Post, RPath(E1) + "?x=1", RawBody(One("\"x\"")))).Code == 400, "クエリ文字列は400");
        Check((await mg.Send(HttpMethod.Post, RPath(E1), RawBody(One("\"x\"")), origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await mg.Send(HttpMethod.Post, RPath(E1), RawBody(One("\"x\"")), csrfHeader: false)).Code == 400, "CSRFなしは400");
        Check((await mg.Send(HttpMethod.Post, RPath(E1), RawBody(One("\"x\"")), contentType: "text/plain")).Code == 415, "application/json以外は415");
        Check((await RRaw(mg, E1, "not json")).Code == 400 && Code(await RRaw(mg, E1, "not json")) == "body", "JSONでない本文は400 body");
        string In(string raw) { var r = RRaw(mg, E1, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        string Sx(string slot = "\"" + E1 + ":s2-gt\"", string user = "\"u\"") => $"{{{slot}:{user}}}";
        Check(In("[]") == "400:body" && In("{}") == "400:body" && In("null") == "400:body", "オブジェクト以外・空は400 body");
        Check(In($"{{\"operationId\":\"{okOp}\",\"batches\":[],\"extra\":1}}") == "400:body", "余分な項目は400 body");
        Check(In($"{{\"operationId\":\"{okOp}\"}}") == "400:body" && In($"{{\"batches\":{One("\"x\"", Sx())}}}") == "400:body", "欠落項目は400 body");
        Check(In($"{{\"operationId\":\"{okOp}\",\"operationId\":\"{okOp}\",\"batches\":[]}}") == "400:body", "重複項目は400 body");
        foreach (var opv in new[] { "\"abc\"", "\"" + Guid.Empty + "\"", "123", "\"" + Guid.NewGuid().ToString("N") + "\"", "null", "\"\\ud800\"" })
            Check(In($"{{\"operationId\":{opv},\"batches\":{One("\"x\"", Sx())}}}") == "400:operationId", "operationId不正は400 operationId " + opv[..Math.Min(6, opv.Length)]);
        Check(In(RawBody("{}")) == "400:batches" && In(RawBody("\"x\"")) == "400:batches" && In(RawBody("[1]")) == "400:batches" && In(RawBody("[{}]")) == "400:batches" &&
              In(RawBody("[{\"reason\":\"x\",\"slots\":{},\"spectators\":[],\"z\":1}]")) == "400:batches" && In(RawBody("[{\"reason\":\"x\",\"slots\":[],\"spectators\":[]}]")) == "400:batches" &&
              In(RawBody("[{\"reason\":\"x\",\"slots\":{},\"spectators\":\"u\"}]")) == "400:batches" && In(RawBody("[{\"reason\":\"x\",\"slots\":{}}]")) == "400:batches", "batchesの型・構造の違反は400 batches");
        Check(In(RawBody("[]")) == "400:count" && In(RawBody("[" + string.Join(",", Enumerable.Range(0, 21).Select(i => Bt("\"x\"", "{}", $"[\"u{i}\"]"))) + "]")) == "400:count", "batchが0件・21件は400 count");
        Check(In(RawBody(One("\"x\""))) == "400:count", "対象が0件のbatchは400 count");
        var many = (int n, int from) => string.Join(",", Enumerable.Range(from, n).Select(i => $"\"u{i}\""));
        Check(In(RawBody(One("\"x\"", "{}", "[" + many(101, 0) + "]"))) == "400:count" && In(RawBody("[" + Bt("\"x\"", "{}", "[" + many(60, 0) + "]") + "," + Bt("\"y\"", "{}", "[" + many(41, 100) + "]") + "]")) == "400:count", "対象が全体で101件は400 count");
        foreach (var rs in new[] { "\"\"", "\"   \"", "\"\\n\\t \"", "5", "null", "\"a\\u0001b\"", "\"a\\u007fb\"", "\"\\ud800\"", "\"x\\udc00\"", "\"" + new string('あ', 501) + "\"", "\"" + string.Concat(Enumerable.Repeat("😀", 501)) + "\"" })
            Check(In(RawBody(One(rs, "{}", "[\"u\"]"))) == "400:reason", "reason不正は400 reason " + rs[..Math.Min(8, rs.Length)].Replace("\\", ""));
        foreach (var (sl, code) in new[]
        {
            ("\"x\"", "batches"), ("[1]", "batches"), ("[]", "batches"), ("{\"a\":5}", "userId"), ("{\"a\":null}", "userId"), ("{\"a\":[]}", "body"), ("{\"a\":{}}", "body"),
            ("{\"\":\"u\"}", "slotId"), ("{\"" + new string('s', 129) + "\":\"u\"}", "slotId"), ("{\"a\\nb\":\"u\"}", "slotId"), ("{\"a\\u0000b\":\"u\"}", "slotId"),
            ("{\"\\ud800\":\"u\"}", "slotId"), ("{\"a\":\"u\",\"a\":\"v\"}", "slotId")
        })
            Check(In(RawBody(One("\"x\"", sl))) == "400:" + code, "slotsの型・形式・重複の違反は400 " + code + " " + sl[..Math.Min(14, sl.Length)]);
        Check(In(RawBody("[" + Bt("\"x\"", "{\"a\":\"u\"}") + "," + Bt("\"y\"", "{\"a\":\"v\"}") + "]")) == "400:slotId", "slotIdはbatchをまたいでも重複不可");
        foreach (var us in new[] { "5", "null", "\"\"", "\"" + new string('u', 129) + "\"", "\"a\\nb\"", "\"\\ud800\"" })
        {
            Check(In(RawBody(One("\"x\"", Sx(user: us)))) == "400:userId", "slots[].userId不正は400 userId " + us[..Math.Min(8, us.Length)].Replace("\\", ""));
            Check(In(RawBody(One("\"x\"", "{}", "[" + us + "]"))) == "400:userId", "spectators[]不正は400 userId " + us[..Math.Min(8, us.Length)].Replace("\\", ""));
        }
        Check(In(RawBody(One("\"x\"", "{}", "[\"u\",\"u\"]"))) == "400:userId" && In(RawBody(Bt("\"x\"", "{}", "[\"u\"]").Insert(0, "[") + "," + Bt("\"y\"", "{}", "[\"u\"]") + "]")) == "400:userId", "観覧者は重複不可（batchをまたいでも）");
        Check(s0 == await State(h), "入力エラーでは何も書かない");

        // ---- 本文上限 -----------------------------------------------------------------------------------------------
        var big = await RRaw(mg, E1, $"{{\"operationId\":\"{Op()}\",\"batches\":[{Bt("\"" + new string('x', EventReleaseEndpoints.BodyLimit) + "\"", "{}", "[\"u\"]")}]}}");
        Check(big.Code == 413 && NoStore(big) && s0 == await State(h), "本文が上限（32KiB）を超えれば413で何も書かない");
        var dense = string.Join(",", Enumerable.Range(0, 100).Select(i => "\"" + i.ToString("D3") + new string('x', 125) + "\""));
        var fit = await RRaw(mg, E1, RawBody(One("\"" + new string('あ', 500) + "\"", "{}", "[" + dense + "]")));
        Check(fit.Code == 200 && St(fit).Length == 100 && St(fit).All(x => x == "already") && s0 == await State(h), "対象100件・理由500文字の要求は受け付ける（観覧がない項目は already・何も書かない）");

        // ---- 解除の成功：枠 -------------------------------------------------------------------------------------------
        await ResetAll(h);
        await Assign(h, Sl(E1, "s1", "gt"), ua, cuPhase); await Assign(h, Sl(E1, "s1", "vo"), ua, cuPhase); await Assign(h, Sl(E1, "s2", "gt"), ua, cuPhase); await Assign(h, Sl(E1, "s3", "gt"), ub, cuPhase);
        await Spec(h, E1, uc);
        var ud = await h.SeedUser("rd", "合成 デルタ"); await Spec(h, E1, ud, "2026-10-25T00:00:00.000Z");
        var op1 = Op();
        var reasonA = ReasonSentinel + "A\n二行目\t改行・タブも可 ";
        var r1 = await Rel(mg, E1, [B(reasonA, [(Sl(E1, "s1", "gt"), ua), (Sl(E1, "s1", "vo"), ua)], uc), B(ReasonSentinel + "B", [(Sl(E1, "s2", "gt"), ua)], ud)], op1);
        Check(r1.Code == 200 && NoStore(r1) && r1.Json().GetProperty("operationId").GetString() == op1 && r1.Json().GetProperty("released").GetInt32() == 3 && r1.Json().GetProperty("removed").GetInt32() == 2 &&
              J(St(r1)) == "released,released,removed,released,removed", "複数batch・枠と観覧の解除は項目別の結果・件数を返す（要求の順）");
        Check(r1.Json().EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["operationId", "released", "removed", "results"]) &&
              r1.Json().GetProperty("results").EnumerateArray().All(x => x.GetProperty("kind").GetString() == "slot"
                  ? x.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["kind", "slotId", "status"])
                  : x.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["kind", "status", "userId"])), "応答のDTOは項目別の結果だけ（理由・名前・メールを含めない）");
        foreach (var needle in new[] { ReasonSentinel, "合成", "example.invalid", "@" }) Check(!r1.Body.Contains(needle), "応答へ理由・名前・メールを出さない: " + needle);
        Check((await Own(h, Sl(E1, "s1", "gt"))) == (null, null, 2) && (await Own(h, Sl(E1, "s1", "vo"))) == (null, null, 2) && (await Own(h, Sl(E1, "s2", "gt"))) == (null, null, 2) && (await Own(h, Sl(E1, "s3", "gt"))) == (ub.Id, cuPhase, 1), "解除した枠は空き・フェーズなし・行版+1。他の枠は変わらない");
        await h.Db(async d =>
        {
            Check(await d.EventSpectators.CountAsync() == 0, "観覧申込みが削除される");
            var ops = await d.RegistrationOperations.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
            Check(ops.Count == 4 && ops.All(x => x.Id.StartsWith("rel:") && x.EventId == E1 && x.ActorId == mgr.Id && x.PhaseId == cuPhase && x.RequestHash == ops[0].RequestHash && x.RequestHash.Length == 32), "操作記録は(batch,対象者,種類)ごと（同じ対象者の複数枠は1行）・操作者・フェーズ・同じハッシュ");
            Check(ops.Select(x => x.Id.Split('/')[1]).SequenceEqual(["0", "1", "2", "3"]) && ops.Select(x => (x.Kind, x.SubjectId, x.Reason)).SequenceEqual(new[]
            {
                ("Release", ua.Id, reasonA.Trim()), ("RemoveSpectator", uc.Id, reasonA.Trim()), ("Release", ua.Id, ReasonSentinel + "B"), ("RemoveSpectator", ud.Id, ReasonSentinel + "B")
            }), "操作記録のKind・対象者・理由（trim済み・改行タブ保持）");
            Check(ops[0].ResultJson.Contains("\"released\"") && JsonDocument.Parse(ops[0].ResultJson).RootElement.GetArrayLength() == 5 && ops.Skip(1).All(x => x.ResultJson == "[]"), "全項目の結果は行0だけ");
            var audits = await d.Audits.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
            Check(audits.Count == 5 && audits.All(x => x.ActorId == mgr.Id && x.Id.StartsWith(ops[0].Id.Split('/')[0] + "#")) &&
                  audits.Count(x => x.Action == "SongPartReleased") == 3 && audits.Where(x => x.Action == "SongPartReleased").Select(x => x.EntityId).Order().SequenceEqual(new[] { E1 + ":s1", E1 + ":s1", E1 + ":s2" }) &&
                  audits.Count(x => x.Action == "SpectatorRemoved") == 2 && audits.Where(x => x.Action == "SpectatorRemoved").All(x => x.EntityId == E1), "監査は枠ごとに SongPartReleased（曲ID）・観覧者ごとに SpectatorRemoved（イベントID）");
            // 理由は Detail だけに書く（N04）。Detail 以外の列と操作の結果には理由・名前・パート名・メールを書かない。
            var all = JsonSerializer.Serialize(new object[] { audits.Select(x => new { x.Id, x.ActorId, x.Action, x.EntityId, x.At }), ops.Select(x => x.ResultJson) });
            foreach (var needle in new[] { ReasonSentinel, "ボーカル", "ギター", "合成", "example.invalid" }) Check(!all.Contains(needle), "監査（Detail以外の列）・操作の結果へ理由・名前・パート名・メールを書かない: " + needle);
            var detailAll = string.Join("\n", audits.Select(x => x.Detail));
            foreach (var needle in new[] { "ボーカル", "ギター", "合成", "example.invalid", "@", ua.Id, uc.Id, ud.Id }) Check(!detailAll.Contains(needle), "Detailへ名前・パート名・メール・内部IDを書かない: " + needle);
            var relDetails = audits.Where(x => x.Action == "SongPartReleased").Select(x => x.Detail).ToArray();
            var remDetails = audits.Where(x => x.Action == "SpectatorRemoved").Select(x => x.Detail).ToArray();
            Check(relDetails.Length == 3 && relDetails.All(x => x is not null && x.StartsWith("枠の解除：理由＝" + ReasonSentinel, StringComparison.Ordinal)) && remDetails.Length == 2 && remDetails.All(x => x is not null && x.StartsWith("観覧申込みの削除：理由＝" + ReasonSentinel, StringComparison.Ordinal)), "Detailは対象の区別（枠の解除／観覧申込みの削除）と理由だけ");
            var cleanA = ReasonSentinel + "A二行目改行・タブも可"; // 制御文字（改行・タブ）は除き、前後の空白も除く
            Check(relDetails.Count(x => x == "枠の解除：理由＝" + cleanA) == 2 && remDetails.Count(x => x == "観覧申込みの削除：理由＝" + cleanA) == 1 && audits.All(x => x.Detail is { Length: <= 140 } dt && dt.All(c => !char.IsControl(c))), "理由の改行・タブなど制御文字はDetailから除く");
            var st = await d.EventParticipantStates.AsNoTracking().OrderBy(x => x.UserId).ToListAsync();
            Check(st.Count == 3 && st.All(x => x.EventId == E1 && x.RowVersion == 1) && st.Select(x => x.UserId).Order(StringComparer.Ordinal).SequenceEqual(new[] { ua.Id, uc.Id, ud.Id }.Order(StringComparer.Ordinal)), "参加状態は対象者ごとに1回だけ+1（無ければ作る）");
            Check((await d.BusinessNotifications.AsNoTracking().OrderBy(x => x.Id).ToListAsync()).Select(x => (x.Id, x.Kind, x.UserId, x.Status)).SequenceEqual(ops.Where(o => o.Kind == "Release").OrderBy(o => o.Id).Select(o => (o.Id, "Release", ua.Id, "Pending"))), "解除メール（BusinessNotifications）は解除した対象者の操作（Release）ごとに1通だけ積む（観覧の削除には積まない。詳細は BusinessMailChecks.cs）");
        });
        var viewMgr = await mg.Get($"/api/ui/events/{E1}");
        Check(viewMgr.Code == 200 && viewMgr.Json().GetProperty("slots").EnumerateArray().Where(x => x.GetProperty("id").GetString() is string sid && (sid == Sl(E1, "s1", "gt") || sid == Sl(E1, "s2", "gt"))).All(x => x.GetProperty("displayName").ValueKind == JsonValueKind.Null), "詳細には解除した枠が空きとして出る");

        // ---- 監査ログ閲覧の表示名 -------------------------------------------------------------------------------------
        Check(EventAuditReader.ActionLabel("SongPartReleased") == "演奏登録の解除" && EventAuditReader.ActionLabel("SpectatorRemoved") == "観覧申込みの削除", "監査ログの表示名（演奏登録の解除・観覧申込みの削除）");
        var auditView = await mg.Get($"/api/ui/events/{E1}/audit");
        var rowsAudit = auditView.Json().GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("action").GetString()).ToArray();
        Check(auditView.Code == 200 && rowsAudit.Count(x => x == "演奏登録の解除") == 3 && rowsAudit.Count(x => x == "観覧申込みの削除") == 2 && !auditView.Body.Contains("その他の操作") && !auditView.Body.Contains("@") && auditView.Json().GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("detail").GetString()).Count(x => x is not null && x.Contains(ReasonSentinel)) == 5, "イベント監査ログ閲覧に解除・削除が出る（その他の操作は出ない）。理由は detail にだけ出る");

        // ---- 冪等 ---------------------------------------------------------------------------------------------------
        var snap = await State(h);
        var replay = await Rel(mg, E1, [B(reasonA, [(Sl(E1, "s1", "gt"), ua), (Sl(E1, "s1", "vo"), ua)], uc), B(ReasonSentinel + "B", [(Sl(E1, "s2", "gt"), ua)], ud)], op1);
        Check(replay.Code == 200 && J(St(replay)) == J(St(r1)) && replay.Body == r1.Body && snap == await State(h), "同じ操作番号・同じ内容の再送は保存済みの結果を返し、何も書かない");
        await Assign(h, Sl(E1, "s1", "gt"), ub, cuPhase); // 解除後に別の人が登録した状態でも、再送は再解除しない
        snap = await State(h);
        var replay2 = await Rel(mg, E1, [B(reasonA, [(Sl(E1, "s1", "gt"), ua), (Sl(E1, "s1", "vo"), ua)], uc), B(ReasonSentinel + "B", [(Sl(E1, "s2", "gt"), ua)], ud)], op1);
        Check(replay2.Code == 200 && replay2.Body == r1.Body && snap == await State(h) && (await Own(h, Sl(E1, "s1", "gt"))).User == ub.Id, "解除後に再登録されていても、同じ操作番号の再送は再解除しない");
        var diff = await Rel(mg, E1, [B("別の理由", [(Sl(E1, "s1", "gt"), ua)])], op1);
        Check(diff.Code == 409 && Code(diff) == "operationId" && NoStore(diff) && snap == await State(h), "同じ操作番号で内容が違えば409 operationId・何も書かない");
        var diffOrder = await Rel(mg, E1, [B(ReasonSentinel + "B", [(Sl(E1, "s2", "gt"), ua)], ud), B(reasonA, [(Sl(E1, "s1", "gt"), ua), (Sl(E1, "s1", "vo"), ua)], uc)], op1);
        Check(diffOrder.Code == 409 && Code(diffOrder) == "operationId", "batchの順序が違う要求も別内容として409 operationId");
        var sameOpOtherActor = await Rel(adm, E1, [B("別管理者の解除", [(Sl(E1, "s1", "gt"), ub)])], op1);
        Check(sameOpOtherActor.Code == 200 && J(St(sameOpOtherActor)) == "released", "同じ操作番号でも別の操作者は独立（操作者ごとに束縛）");
        Check(await h.Db(async d => await d.RegistrationOperations.AsNoTracking().Where(x => x.ActorId == admin.Id).Select(x => x.Reason).SingleAsync()) == "別管理者の解除", "全体管理者の解除も記録される");

        // ---- Detailの理由は100字まで（N04）・変更なしでは監査もDetailも書かない ------------------------------------------------
        await ResetAll(h);
        await Assign(h, Sl(E1, "s1", "gt"), ua, cuPhase);
        var longReason = new string('長', 300);
        var lr = await Rel(mg, E1, [B(longReason, [(Sl(E1, "s1", "gt"), ua)])], Op());
        var lrDetail = await h.Db(async d => (await d.Audits.AsNoTracking().SingleAsync(x => x.Action == "SongPartReleased")).Detail);
        Check(lr.Code == 200 && lrDetail == "枠の解除：理由＝" + new string('長', 100) + "…", "長い理由はDetailで100字までに切り詰める（…付き）：" + lrDetail?.Length);
        var noopCount = await h.Db(async d => await d.Audits.CountAsync());
        var noop = await Rel(mg, E1, [B("既に空いた枠", [(Sl(E1, "s1", "gt"), ua)])], Op());
        Check(noop.Code == 200 && J(St(noop)) == "already" && await h.Db(async d => await d.Audits.CountAsync()) == noopCount, "既に空いた枠（変更なし）は監査もDetailも書かない");

        // ---- already（空いた枠・既にない観覧）・全件拒否でない項目別 --------------------------------------------------------
        await ResetAll(h);
        await Assign(h, Sl(E1, "s1", "gt"), ua, cuPhase); await Spec(h, E1, uc);
        snap = await State(h);
        var allAlready = await Rel(mg, E1, [B("既に空き", [(Sl(E1, "s2", "gt"), ua), (Sl(E1, "s2", "vo"), ub)], ud)]);
        Check(allAlready.Code == 200 && J(St(allAlready)) == "already,already,already" && allAlready.Json().GetProperty("released").GetInt32() == 0 && allAlready.Json().GetProperty("removed").GetInt32() == 0 && snap == await State(h), "全て既に空き・既にない観覧なら already（何も書かない・記録も監査もなし）");
        var opMixed = Op();
        var mixed = await Rel(mg, E1, [B("一部だけ", [(Sl(E1, "s1", "gt"), ua), (Sl(E1, "s2", "gt"), ub)], ud, uc)], opMixed);
        Check(mixed.Code == 200 && J(St(mixed)) == "released,already,already,removed", "一部が already でも他は解除される（項目別）");
        await h.Db(async d =>
        {
            Check(await d.RegistrationOperations.CountAsync() == 2 && await d.Audits.CountAsync() == 2 && await d.EventParticipantStates.CountAsync() == 2, "変更した対象者だけ記録・監査・参加状態を書く（already は書かない）");
        });
        await Assign(h, Sl(E1, "s1", "gt"), ud, cuPhase);
        Check((await Rel(mg, E1, [B("一部だけ", [(Sl(E1, "s1", "gt"), ua), (Sl(E1, "s2", "gt"), ub)], ud, uc)], opMixed)).Body == mixed.Body, "一部が already の要求の再送も保存済みの結果");
        await ResetAll(h);

        // ---- 全件拒否 assignmentChanged -------------------------------------------------------------------------------
        await Assign(h, Sl(E1, "s1", "gt"), ua, cuPhase); await Assign(h, Sl(E1, "s2", "gt"), ub, cuPhase); await Spec(h, E1, uc);
        await SeedEvent(h, "re-x", songs: 2); await Assign(h, Sl("re-x", "s1", "gt"), ua, "re-x:cu");
        await Assign(h, Sl(E1, "sx", "gt"), ua, cuPhase); await Assign(h, Sl(E1, "s1", "dx"), ua, cuPhase); // 削除済みの曲・定義の枠（本来は登録できない状態）
        snap = await State(h);
        var okItem = (Sl(E1, "s1", "gt"), ua);
        foreach (var (label, bad) in new[]
        {
            ("登録者が画面と違う", (Sl(E1, "s2", "gt"), ua)), ("存在しない枠", ("re1:none", ua)), ("他イベントの枠", (Sl("re-x", "s1", "gt"), ua)),
            ("削除済みの曲の枠", (Sl(E1, "sx", "gt"), ua)), ("削除済みの定義の枠", (Sl(E1, "s1", "dx"), ua))
        })
        {
            var rej = await Rel(mg, E1, [B("拒否", [okItem, bad], uc)]);
            Check(rej.Code == 409 && Code(rej) == "assignmentChanged" && NoStore(rej) && rej.Json().GetProperty("slotIds").EnumerateArray().Select(x => x.GetString()).SequenceEqual([bad.Item1]) && snap == await State(h) && !rej.Body.Contains(ReasonSentinel),
                $"{label}は全件拒否の409 assignmentChanged（有効な項目・観覧者も書かない・slotIdsに対象枠）");
        }
        var rejTwo = await Rel(mg, E1, [B("拒否", [okItem]), B("拒否2", [(Sl(E1, "s2", "gt"), ua), ("re1:none", ub)])]);
        Check(rejTwo.Code == 409 && rejTwo.Json().GetProperty("slotIds").EnumerateArray().Select(x => x.GetString()).SequenceEqual(["re1:none", Sl(E1, "s2", "gt")]) && snap == await State(h), "複数の不一致は slotIds へ全て（並べ替え済み）");
        Check((await Rel(mg, E1, [B("別人", [(Sl(E1, "s2", "gt"), uc)])])).Code == 409 && snap == await State(h), "登録者が別人（観覧者など）でも全件拒否");
        // 空き枠は不一致でも already（登録者がいないので別人にならない）
        Check(J(St(await Rel(mg, E1, [B("空き", [(Sl(E1, "s3", "gt"), uc)])]))) == "already", "空き枠は userId が何でも already");
        await ResetAll(h);

        // ---- フェーズの制限なし・人数上限なし・Hiddenでも管理者は解除できる -----------------------------------------------
        foreach (var phase in new[] { "view", "c0", "c1", "hidden" })
        {
            await Activate(h, E1, phase);
            await Assign(h, Sl(E1, "s1", "gt"), ua, cuPhase);
            var rp = await Rel(mg, E1, [B("フェーズ " + phase, [(Sl(E1, "s1", "gt"), ua)])]);
            var op = await h.Db(async d => await d.RegistrationOperations.AsNoTracking().SingleAsync());
            Check(rp.Code == 200 && J(St(rp)) == "released" && op.PhaseId == E1 + ":" + phase, $"有効フェーズが {phase} でも解除できる（操作記録は実効フェーズ）");
            await ResetAll(h);
        }
        await Activate(h, E1, "cu");
        await Assign(h, Sl(EH, "s1", "gt"), ua, EH + ":cu"); await Assign(h, Sl(EH, "s2", "gt"), ua, EH + ":cu");
        var hid = await Rel(adm, EH, [B("Hidden", [(Sl(EH, "s1", "gt"), ua)])]);
        var hidMgr = await Rel(mg, EH, [B("Hidden", [(Sl(EH, "s2", "gt"), ua)])]);
        Check(hid.Code == 200 && hidMgr.Code == 200, "Hiddenのイベントでも全体管理者・担当管理者は解除できる");
        await ResetAll(h);

        // ---- 詳細の managedSpectators ---------------------------------------------------------------------------------
        await Assign(h, Sl(E1, "s1", "gt"), ua, cuPhase); await Spec(h, E1, uc, "2026-10-26T01:00:00.000Z"); await Spec(h, E1, ud, "2026-10-25T00:00:00.000Z");
        var dm = await mg.Get($"/api/ui/events/{E1}"); var da = await adm.Get($"/api/ui/events/{E1}"); var dp = await a.Get($"/api/ui/events/{E1}"); var dForeign = await oth.Get($"/api/ui/events/{E1}");
        string[] Managed(Resp r) => r.Json().GetProperty("managedSpectators").EnumerateArray().Select(x => x.GetProperty("userId").GetString() + "@" + x.GetProperty("registeredAt").GetString()).ToArray();
        var expectManaged = new[] { ud.Id + "@2026-10-25T00:00:00.0000000+00:00", uc.Id + "@2026-10-26T01:00:00.0000000+00:00" };
        Check(Managed(dm).SequenceEqual(expectManaged) && Managed(da).SequenceEqual(expectManaged), "担当管理者・全体管理者の詳細には managedSpectators（申込み順）が出る");
        Check(dm.Json().GetProperty("managedSpectators").EnumerateArray().All(x => x.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["registeredAt", "userId"])) && !dm.Body.Contains("example.invalid"), "managedSpectators は userId と registeredAt だけ（名前・メールなし）");
        Check(dp.Json().GetProperty("managedSpectators").ValueKind == JsonValueKind.Null && dForeign.Json().GetProperty("managedSpectators").ValueKind == JsonValueKind.Null && dp.Json().GetProperty("canManage").GetBoolean() == false, "一般の利用者・別イベントの担当管理者には managedSpectators を出さない（null）");
        await ResetAll(h);

        // ---- 保存データを判定できない場合は422 ---------------------------------------------------------------------------
        await Assign(h, Sl(E2, "s1", "gt"), ua, E2 + ":cu");
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E2)).OpensAt = "2027-01-01T00:00:00.000Z"; await d.SaveChangesAsync(); });
        snap = await State(h);
        var bad422 = await Rel(oth, E2, [B("422", [(Sl(E2, "s1", "gt"), ua)])]);
        Check(bad422.Code == 422 && NoStore(bad422) && snap == await State(h), "保存済みデータが判定不能なら422（登録・詳細と同じ基準）で何も書かない");
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E2)).OpensAt = null; await d.SaveChangesAsync(); });
        await ResetAll(h);

        // ---- 理由（trim・500文字・サロゲートペア・改行） --------------------------------------------------------------------
        await Assign(h, Sl(E1, "s1", "gt"), ua, cuPhase); await Assign(h, Sl(E1, "s2", "gt"), ua, cuPhase);
        var emoji = string.Concat(Enumerable.Repeat("😀", 500));
        var rr = await Rel(mg, E1, [B("  " + emoji + "  \n", [(Sl(E1, "s1", "gt"), ua)])]);
        Check(rr.Code == 200 && await h.Db(async d => await d.RegistrationOperations.AsNoTracking().Select(x => x.Reason).SingleAsync()) == emoji, "理由は500コードポイントまで（絵文字500個＝UTF-16で1000でも保存できる）・前後の空白はtrim");
        var r501 = await Rel(mg, E1, [B(emoji + "😀", [(Sl(E1, "s2", "gt"), ua)])]);
        Check(r501.Code == 400 && Code(r501) == "reason", "理由が501コードポイントは400 reason");
        await ResetAll(h);

        // ---- 途中失敗は全体を巻き戻す・詳細を返さない -----------------------------------------------------------------------
        await Assign(h, Sl(E1, "s1", "gt"), ua, cuPhase); await Assign(h, Sl(E1, "s2", "gt"), ub, cuPhase); await Spec(h, E1, uc);
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_release_audit BEFORE INSERT ON Audits WHEN NEW.Action = 'SpectatorRemoved' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        snap = await State(h);
        var failed = await Rel(mg, E1, [B(ReasonSentinel, [(Sl(E1, "s1", "gt"), ua), (Sl(E1, "s2", "gt"), ub)], uc)]);
        Check(failed.Code == 500 && NoStore(failed) && !failed.Body.Contains("forced") && !failed.Body.Contains("Audits") && !failed.Body.Contains(ReasonSentinel) && snap == await State(h), "途中失敗は500（詳細なし）で、枠・観覧・操作記録・参加状態・監査を含め全体を巻き戻す");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_release_audit;"));
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_release_op BEFORE INSERT ON RegistrationOperations WHEN NEW.Kind = 'RemoveSpectator' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var failedOp = await Rel(mg, E1, [B(ReasonSentinel, [(Sl(E1, "s1", "gt"), ua)], uc)]);
        Check(failedOp.Code == 500 && snap == await State(h), "操作記録の書込み失敗でも全体を巻き戻す（先に更新した枠も元へ）");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_release_op;"));
        Check((await Rel(mg, E1, [B("復旧後", [(Sl(E1, "s1", "gt"), ua)], uc)])).Code == 200, "（後始末）失敗の原因を除けば解除できる");
        await ResetAll(h);

        // ---- 解除後は登録できる・解除と登録の整合 -------------------------------------------------------------------------
        await Assign(h, Sl(E1, "s1", "gt"), ua, cuPhase);
        var (b2, _) = await h.Login(ub); await b2.Csrf();
        Check((await Reg(b2, E1, "cu", [Sl(E1, "s1", "gt")])).Json().GetProperty("results")[0].GetProperty("status").GetString() == "taken", "解除前は他の人が取れない");
        Check((await Rel(mg, E1, [B("交代", [(Sl(E1, "s1", "gt"), ua)])])).Code == 200 && St(await Reg(b2, E1, "cu", [Sl(E1, "s1", "gt")]))[0] == "registered", "解除した枠は他の人が登録できる");
        await ResetAll(h);

        // ---- 解除は他の行を書かない ------------------------------------------------------------------------------------
        await Assign(h, Sl(E1, "s1", "gt"), ua, cuPhase);
        var otherBefore = await h.Db(async d => JsonSerializer.Serialize(new object[]
        {
            await d.SessionEvents.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, x.Title, x.RowVersion, x.Capacity }).ToListAsync(), await d.Phases.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
            await d.Songs.AsNoTracking().OrderBy(x => x.Id).ToListAsync(), await d.EventPartDefinitions.AsNoTracking().OrderBy(x => x.Id).ToListAsync(), await d.TimeParts.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
            await d.EventAdmins.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.UserId).ToListAsync(), await d.EventQuestionAnswers.AsNoTracking().ToListAsync(), await d.EventComments.AsNoTracking().ToListAsync(),
            await d.Users.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, x.SecurityStamp, x.Enabled, x.DisplayName }).ToListAsync()
        }));
        Check((await Rel(mg, E1, [B("確認", [(Sl(E1, "s1", "gt"), ua)])])).Code == 200, "（準備）解除");
        Check(otherBefore == await h.Db(async d => JsonSerializer.Serialize(new object[]
        {
            await d.SessionEvents.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, x.Title, x.RowVersion, x.Capacity }).ToListAsync(), await d.Phases.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
            await d.Songs.AsNoTracking().OrderBy(x => x.Id).ToListAsync(), await d.EventPartDefinitions.AsNoTracking().OrderBy(x => x.Id).ToListAsync(), await d.TimeParts.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
            await d.EventAdmins.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.UserId).ToListAsync(), await d.EventQuestionAnswers.AsNoTracking().ToListAsync(), await d.EventComments.AsNoTracking().ToListAsync(),
            await d.Users.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, x.SecurityStamp, x.Enabled, x.DisplayName }).ToListAsync()
        })), "解除は概要・フェーズ・曲・定義・タイムパート・担当管理者・回答・コメント・利用者を書かない");

        // ---- ログ ---------------------------------------------------------------------------------------------------
        foreach (var needle in new[] { "example.invalid", ReasonSentinel, "合成 アルファ" }) Check(!h.Logs.Text.Contains(needle), "ログへメール・表示名・理由を出さない: " + needle);

        // ---- 流量制限（ユーザー別） ----------------------------------------------------------------------------------------
        await using (var limited = await Harness.StartAsync())
        {
            limited.App.Services.GetRequiredService<IOptions<EventAdminOptions>>().Value.ReleaseUserPermitLimit = 3;
            var m = await limited.SeedUser("rl-m"); var m2 = await limited.SeedUser("rl-m2"); var pu = await limited.SeedUser("rl-u");
            await SeedEvent(limited, "lim-r", songs: 3, admins: [m, m2]);
            var (c1, _) = await limited.Login(m); var (c2, _) = await limited.Login(m2);
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 5; i++) { last = await Rel(c1, "lim-r", [B("流量", [(Sl("lim-r", "s1", "gt"), pu)])]); codes.Add(last.Code); }
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429) && NoStore(last!), "ユーザー別の流量制限（4回目から429・no-store）");
            Check((await Rel(c2, "lim-r", [B("流量", [(Sl("lim-r", "s1", "gt"), pu)])])).Code == 200, "ユーザー別の制限は他の管理者へ及ばない");
        }
        Console.WriteLine($"  解除API検査（認証〜流量）: {watch.Elapsed.TotalSeconds:F1}秒");
    }
}
