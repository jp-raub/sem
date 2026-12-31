#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;
using static ReleaseChecks;

/// <summary>
/// 管理者による代理登録API（POST /api/ui/events/{id}/proxy/registrations。代理登録の設計書 6.3 PR③）の検査。実HTTP経路・合成DB・偽の時計。
/// 権限（全体管理者・担当管理者・担当外・一般・未認証）、対象者の条件、通常規則（曲数・人数・先着・兼務）を回避させないこと、冪等、
/// 本人宛メール通知の強制（同一トランザクション・積めなければ巻き戻し）、メール文面（代理分岐・変更者名・理由が出ない）、
/// 監査・応答・ログへ個人情報が出ないこと、既存 /registration の挙動不変を確かめる。実メール・実SMTPへは接続しない。
/// </summary>
static class ProxyRegisterChecks
{
    const string ReasonSentinel = "PXREASON-SENTINEL-3f9a", Phase = "cu";
    static string PPath(string id) => $"/api/ui/events/{id}/proxy/registrations";
    static string Email(Seed s) => $"event-admin-{s.Tag}@example.invalid";

    static Task<Resp> PReg(Client c, string e, Seed subject, string phase, string[] slots, string? op = null, string reason = ReasonSentinel) =>
        c.Post(PPath(e), new Dictionary<string, object?> { ["operationId"] = op ?? Op(), ["subjectId"] = subject.Id, ["phaseId"] = e + ":" + phase, ["reason"] = reason, ["slotIds"] = slots });
    static Task<Resp> PRaw(Client c, string e, string json) => c.Send(HttpMethod.Post, PPath(e), json);
    static string Body(string? op = null, string subject = "\"u\"", string phase = "\"x:cu\"", string reason = "\"r\"", string slots = "[\"s\"]") =>
        $"{{\"operationId\":\"{op ?? Op()}\",\"subjectId\":{subject},\"phaseId\":{phase},\"reason\":{reason},\"slotIds\":{slots}}}";

    static IDataProtector Protector(Harness h) => h.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(BusinessMailOutbox.ProtectorPurpose);
    internal static Task<List<BusinessNotification>> Mails(Harness h) => h.Db(d => d.BusinessNotifications.AsNoTracking().OrderBy(x => x.Id).ToListAsync());
    static BusinessMailOutbox.Payload? Open(Harness h, BusinessNotification n) => BusinessMailOutbox.Open(Protector(h), n.ProtectedPayload);
    internal static Task<List<Audit>> Audits(Harness h) => h.Db(async d => (await d.Audits.AsNoTracking().ToListAsync()).OrderBy(a => a.Id, StringComparer.Ordinal).ToList());
    internal static Task<List<RegistrationOperation>> Ops(Harness h) => h.Db(async d => (await d.RegistrationOperations.AsNoTracking().ToListAsync()).OrderBy(a => a.Id, StringComparer.Ordinal).ToList());
    static async Task<string?> Owner(Harness h, string slot) => await h.Db(async d => (await d.SongParts.AsNoTracking().SingleAsync(x => x.Id == slot)).AssignedUserId);
    static string Keys(JsonElement e) => string.Join(",", e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        Unlimit(h);
        var options = h.App.Services.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        options.ProxyRegisterUserPermitLimit = 1_000_000;

        var admin = await h.SeedUser("pgadm", "合成 全体管理者", admin: true);
        var mgr = await h.SeedUser("pgmgr", "合成 担当管理者"); var other = await h.SeedUser("pgother", "合成 別イベントの担当"); var plain = await h.SeedUser("pgplain", "合成 一般");
        var sa = await h.SeedUser("pgsa", "合成 対象アルファ"); var sb = await h.SeedUser("pgsb", "合成 対象ブラボー"); var sc = await h.SeedUser("pgsc", "合成 対象チャーリー");
        var sd = await h.SeedUser("pgsd", "合成 対象デルタ"); var se = await h.SeedUser("pgse", "合成 対象エコー");
        var noMail = await h.SeedUser("pgnomail", "合成 メールなし"); var blank = await h.SeedUser("pgblank", "合成 メール空白");
        var ctrl = await h.SeedUser("pgctrl", "合成 制御文字メール"); var disabled = await h.SeedUser("pgdis", "合成 停止中"); var unconfirmed = await h.SeedUser("pgunc", "合成 未確認");
        await h.Db(async d =>
        {
            await d.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET Email = NULL WHERE Id = {0}", noMail.Id);
            await d.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET Email = '' WHERE Id = {0}", blank.Id);
            await d.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET Email = {1} WHERE Id = {0}", ctrl.Id, "a\nb@example.invalid"); // 積込みで使えない保存メール（制御文字）
            (await d.Users.SingleAsync(u => u.Id == disabled.Id)).Enabled = false;
            (await d.Users.SingleAsync(u => u.Id == unconfirmed.Id)).EmailConfirmed = false;
            await d.SaveChangesAsync();
        });
        const string E1 = "pg1", E2 = "pg2", EC = "pg3";
        await SeedEvent(h, E1, admins: mgr);
        await SeedEvent(h, E2, admins: other);
        await SeedEvent(h, EC, capacity: 1, songs: 4, slotDefs: ["gt"], admins: mgr);
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E1)).Title = "合成の代理 " + E1; await d.SaveChangesAsync(); });
        var anon = h.NewClient();
        var (a, _) = await h.Login(admin); var (m, _) = await h.Login(mgr); var (o, _) = await h.Login(other); var (g, _) = await h.Login(plain);
        var (ca, _) = await h.Login(sa); var (cb, _) = await h.Login(sb);
        foreach (var x in new[] { a, m, o, g, ca, cb }) await x.Csrf();
        var cuPhase = E1 + ":cu";
        string S(string song, string def = "gt") => Sl(E1, song, def);

        // ---- 認証・権限（入力検査より先） ---------------------------------------------------------------------------
        var s0 = await State(h);
        var anonR = await PReg(anon, E1, sa, Phase, [S("s1")]);
        Check(anonR.Code == 401 && NoStore(anonR), "未認証は401・no-store");
        Check((await PRaw(anon, E1, "{}")).Code == 401 && (await PRaw(anon, "nonexistent", "{}")).Code == 401, "未認証は入力検査・存在確認より先に401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{mgr.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await PReg(limited, E1, sa, Phase, [S("s1")])).Code == 403 && (await PRaw(limited, E1, "{}")).Code == 403, "限定Cookie(" + kind + ")は403（入力検査より先）");
        }
        var dis = await h.SeedUser("pgxd", admin: true); var unc = await h.SeedUser("pgxu", admin: true); var stamp = await h.SeedUser("pgxs", admin: true); var rev = await h.SeedUser("pgxr", admin: true);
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
            Check((await PReg(cl, E1, sa, Phase, [S("s1")])).Code == 401, label + "（全体管理者でも）は401");
        var plainR = await PReg(g, E1, sa, Phase, [S("s1")]); var foreignR = await PReg(o, E1, sa, Phase, [S("s1")]); var unknownR = await PReg(a, "nonexistent", sa, Phase, [S("s1")]);
        var plainBad = await PRaw(g, E1, "{}"); var foreignBad = await PRaw(o, E1, Body());
        Check(plainR.Code == 404 && foreignR.Code == 404 && unknownR.Code == 404 && plainR.Body == foreignR.Body && plainR.Body == unknownR.Body && plainR.Headers == foreignR.Headers && plainR.Headers == unknownR.Headers && NoStore(plainR),
            "一般利用者・別イベントの担当管理者（担当外）・不明なイベントは同じ本文・ヘッダーの404");
        Check(plainBad.Code == 404 && plainBad.Body == plainR.Body && foreignBad.Code == 404 && foreignBad.Body == plainR.Body, "権限の確認は入力検査（400）より先に404");
        Check(s0 == await State(h), "権限エラーでは何も書かない");

        // ---- 境界・入力検査 -----------------------------------------------------------------------------------------
        Check((await m.Send(HttpMethod.Get, PPath(E1), sendOrigin: false, csrfHeader: false)).Code is 404 or 405, "GETは受け付けない（POSTだけ）");
        Check((await m.Send(HttpMethod.Post, PPath(E1) + "?x=1", Body())).Code == 400, "クエリ文字列は400");
        Check((await m.Send(HttpMethod.Post, PPath(E1), Body(), origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await m.Send(HttpMethod.Post, PPath(E1), Body(), csrfHeader: false)).Code == 400, "CSRFなしは400");
        Check((await m.Send(HttpMethod.Post, PPath(E1), Body(), contentType: "text/plain")).Code == 415, "application/json以外は415");
        string In(string raw) { var r = PRaw(m, E1, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        var opx = Op();
        Check(In("not json") == "400:body" && In("[]") == "400:body" && In("{}") == "400:body" && In("null") == "400:body", "JSONでない・オブジェクトでない・空は400 body");
        Check(In(Body(opx).Replace("}", ",\"notify\":false}")) == "400:body" && In(Body(opx).Replace("}", ",\"skipMail\":true}")) == "400:body" && In(Body(opx).Replace("}", ",\"extra\":1}")) == "400:body",
            "通知の有無を変える項目（notify・skipMail）を足しても余分な項目として400 body（通知を省略する経路は無い）");
        Check(In($"{{\"operationId\":\"{opx}\",\"subjectId\":\"u\",\"phaseId\":\"x\",\"slotIds\":[\"s\"]}}") == "400:body", "reasonの欠落は400 body");
        Check(In(Body(opx).Replace("\"subjectId\":\"u\",", "\"subjectId\":\"u\",\"subjectId\":\"u\",")) == "400:body", "重複項目は400 body");
        foreach (var opv in new[] { "\"abc\"", "\"" + Guid.Empty + "\"", "123", "null", "\"\\ud800\"" })
            Check(In($"{{\"operationId\":{opv},\"subjectId\":\"u\",\"phaseId\":\"x\",\"reason\":\"r\",\"slotIds\":[\"s\"]}}") == "400:operationId", "operationId不正は400 operationId " + opv[..Math.Min(6, opv.Length)]);
        foreach (var sv in new[] { "\"\"", "5", "null", "\"a\\u0001b\"", "\"\\ud800\"", "\"" + new string('x', 129) + "\"" })
            Check(In(Body(subject: sv)) == "400:subjectId", "subjectId不正は400 subjectId " + sv[..Math.Min(6, sv.Length)].Replace("\\", ""));
        foreach (var pv in new[] { "\"\"", "5", "null", "\"a\\u0001b\"", "\"" + new string('x', 129) + "\"" })
            Check(In(Body(phase: pv)) == "400:phaseId", "phaseId不正は400 phaseId " + pv[..Math.Min(6, pv.Length)].Replace("\\", ""));
        foreach (var rs in new[] { "\"\"", "\"   \"", "\"\\n\\t \"", "5", "null", "\"a\\u0001b\"", "\"a\\u007fb\"", "\"\\ud800\"", "\"" + new string('あ', 501) + "\"", "\"" + string.Concat(Enumerable.Repeat("😀", 501)) + "\"" })
            Check(In(Body(reason: rs)) == "400:reason", "reason不正（必須・1〜500字）は400 reason " + rs[..Math.Min(8, rs.Length)].Replace("\\", ""));
        Check(In(Body(slots: "[]")) == "400:count" && In(Body(slots: "[" + string.Join(",", Enumerable.Range(0, 101).Select(i => $"\"s{i}\"")) + "]")) == "400:count", "slotIdsが0件・101件は400 count");
        Check(In(Body(slots: "\"s\"")) == "400:slotIds" && In(Body(slots: "[1]")) == "400:slotIds" && In(Body(slots: "[\"\"]")) == "400:slotIds" && In(Body(slots: "[\"a\",\"a\"]")) == "400:slotIds" && In(Body(slots: "[\"a\\u0001\"]")) == "400:slotIds", "slotIdsの型・重複・不正文字は400 slotIds");
        Check(s0 == await State(h), "入力不正では何も書かない");

        // ---- 対象者の条件：不明・停止中・未確認・メールなし・メール空白・本人は区別しない400 subjectId -----------------------------------------
        var bad = new List<(string Label, Resp R)>
        {
            ("不明", await m.Post(PPath(E1), new Dictionary<string, object?> { ["operationId"] = Op(), ["subjectId"] = Guid.NewGuid().ToString(), ["phaseId"] = cuPhase, ["reason"] = ReasonSentinel, ["slotIds"] = new[] { S("s1") } })),
            ("停止中", await PReg(m, E1, disabled, Phase, [S("s1")])), ("メール未確認", await PReg(m, E1, unconfirmed, Phase, [S("s1")])),
            ("メールなし", await PReg(m, E1, noMail, Phase, [S("s1")])), ("メール空白", await PReg(m, E1, blank, Phase, [S("s1")])),
            ("担当管理者本人", await PReg(m, E1, mgr, Phase, [S("s1")])), ("全体管理者本人", await PReg(a, E1, admin, Phase, [S("s1")]))
        };
        foreach (var (label, r) in bad) Check(r.Code == 400 && Code(r) == "subjectId" && r.Body == bad[0].R.Body && NoStore(r), "対象者の条件を満たさない（" + label + "）は区別できない400 subjectId");
        Check(s0 == await State(h), "対象者の不適格では何も書かない");
        var otherAdminTarget = await PReg(a, E1, mgr, Phase, [S("s9")]);
        Check(otherAdminTarget.Code == 200 && St(otherAdminTarget)[0] == "unavailable", "他の管理者を対象にするのは可（存在しない枠は項目別unavailable。何も書かない）");
        Check(s0 == await State(h), "（前提）全て unavailable なら書込みなし");

        // ---- 全体管理者による代理登録：操作記録・監査・通知・応答 ------------------------------------------------------------
        var op1 = Op();
        var r1 = await PReg(a, E1, sa, Phase, [S("s1", "gt"), S("s1", "vo"), S("s2", "gt")], op1);
        Check(r1.Code == 200 && NoStore(r1) && J(St(r1)) == "registered,registered,registered", "全体管理者の代理登録は成功する");
        Check(Keys(r1.Json()) == "maxPicks,operationId,ownPhaseSongs,registered,results,spectatorConverted,subjectId" && r1.Json().GetProperty("registered").GetInt32() == 3 && r1.Json().GetProperty("ownPhaseSongs").GetInt32() == 2 &&
              r1.Json().GetProperty("maxPicks").GetInt32() == -1 && !r1.Json().GetProperty("spectatorConverted").GetBoolean() && r1.Json().GetProperty("subjectId").GetString() == sa.Id && r1.Json().GetProperty("operationId").GetString() == op1,
            "応答は固定キー集合（名前・メール・理由を含まない）");
        Check(await Owner(h, S("s1", "gt")) == sa.Id && await Owner(h, S("s1", "vo")) == sa.Id && await Owner(h, S("s2", "gt")) == sa.Id, "枠の持ち主は対象者（操作者ではない）");
        var ops = await Ops(h);
        Check(ops.Count == 1 && ops[0].Id.StartsWith("prg:", StringComparison.Ordinal) && ops[0].Kind == "Register" && ops[0].ActorId == admin.Id && ops[0].SubjectId == sa.Id && ops[0].Reason == ReasonSentinel && ops[0].EventId == E1 && ops[0].PhaseId == cuPhase,
            "操作記録は prg: ・Actor＝管理者・Subject＝対象者・理由つき（新migrationなし）");
        var mails = await Mails(h);
        Check(mails.Count == 1 && mails[0].Id == ops[0].Id && mails[0].Kind == "Register" && mails[0].UserId == sa.Id && mails[0].EventId == E1 && mails[0].Status == "Pending" && mails[0].Attempts == 0, "本人宛の通知が操作記録と同じIdで1通積まれる（Kind=Register）");
        var p1 = Open(h, mails[0]);
        Check(p1 is { V: 1, Op: "ProxyRegister" } && p1.By == "合成 全体管理者" && p1.To == Email(sa) && p1.Reason == ReasonSentinel && p1.Title == "合成の代理 " + E1, "payload は代理の印（Op）・変更者の表示名（By）・本人のメール・管理者が入力した理由");
        var audits = await Audits(h);
        Check(audits.Count == 3 && audits.All(x => x.Action == EventEntryService.ProxyRegisteredAction && x.ActorId == admin.Id && x.Id.StartsWith(ops[0].Id + "#", StringComparison.Ordinal)), "監査は新Action・ActorId＝管理者（枠ごとに1行）");
        var gt1 = audits.Single(x => x.EntityId == E1 + ":s1" && x.Detail!.Contains("パート＝ギター")); var vo1 = audits.Single(x => x.EntityId == E1 + ":s1" && x.Detail!.Contains("パート＝ボーカル"));
        Check(gt1.Detail == "代理登録：対象＝合成 対象アルファ；パート＝ギター；空き→登録；理由＝" + ReasonSentinel && vo1.Detail!.StartsWith("代理登録：対象＝合成 対象アルファ；") && audits.Count(x => x.EntityId == E1 + ":s2") == 1,
            "監査Detail＝対象者の表示名・パート・遷移・理由（サーバー組立）");
        var detail = string.Join("\n", audits.Select(x => x.Detail));
        Check(!detail.Contains('@') && !detail.Contains("example.invalid") && !detail.Contains(sa.Id) && !detail.Contains(admin.Id), "監査Detailへメール・利用者IDを書かない");
        Check((await h.Db(d => d.EventParticipantStates.AsNoTracking().SingleAsync(x => x.UserId == sa.Id))).RowVersion == 1, "参加状態の行版は対象者の分だけ進む");
        await NoLeak(h, "全体管理者の代理登録", r1, sa, admin);

        // ---- メール文面（代理分岐・変更者名・理由が出ない） -------------------------------------------------------------------
        var mail1 = BusinessMailComposer.Compose(mails[0].Id, mails[0].Kind, p1!);
        Check(mail1.Subject == "【SEM】管理者があなたの演奏登録を行いました：合成の代理 " + E1 && mail1.Recipient == Email(sa), "件名は代理用・宛先は本人");
        Check(mail1.TextBody.Contains("合成 全体管理者 さん（管理者）が、あなたの代わりに演奏登録を行いました。") && mail1.TextBody.Contains("種類：代理による演奏登録") && mail1.TextBody.Contains("イベント：合成の代理 " + E1) &&
              mail1.TextBody.Contains("操作日時：2026年10月26日（") && mail1.TextBody.Contains("09:00（日本時間）") && mail1.TextBody.Contains("開催日時：2026年12月1日（"), "本文は変更者の表示名・種別・操作日時・イベントを示す");
        Check(mail1.TextBody.Contains("\n管理者が入力した理由：\n" + ReasonSentinel + "\n") && !mail1.Subject.Contains(ReasonSentinel) && !mail1.TextBody.Contains("http") && !mail1.TextBody.Contains('@') && !mail1.TextBody.Contains("対象アルファ") && !mail1.Subject.Contains("合成の曲"),
            "本文へ理由の本文を出す（件名には出さない）。URL・メール・本人名は出さない");
        Check(mail1.TextBody.Contains("\n登録した曲とパート：\n合成の曲1：ボーカル、ギター\n合成の曲2："), "代理登録の本文は、登録した曲とパートを曲ごとに1行で示す");
        // 理由はプレーンテキストの本文にそのまま入る（HTMLとして解釈されない）。改行は \n へ揃え、件名・宛先（ヘッダー）へは入らない。
        var odd = BusinessMailComposer.Compose(mails[0].Id, mails[0].Kind, p1! with { Reason = "<b>x</b> & \"q\"\r\nBcc: evil@example.invalid\rline3" });
        Check(odd.TextBody.Contains("<b>x</b> & \"q\"\nBcc: evil@example.invalid\nline3") && !odd.TextBody.Contains('\r') && odd.Subject == mail1.Subject && odd.Recipient == Email(sa) && !odd.Subject.Contains("evil") && !odd.Subject.Contains('\n'),
            "理由の記号・改行はヘッダー（件名・宛先）へ影響せず、本文のプレーンテキストにだけ入る");
        Check(!BusinessMailComposer.Compose(mails[0].Id, mails[0].Kind, p1! with { Reason = "" }).TextBody.Contains("理由"), "理由が空なら理由の節を作らない");
        Check(!BusinessMailComposer.Compose("a", "Register", p1! with { Op = null, By = null }).TextBody.Contains("管理者") && BusinessMailComposer.Compose("a", "Register", p1! with { Op = null, By = null }).Subject.StartsWith("【SEM】演奏登録を受け付けました"),
            "Op が無ければ本人の通常メール（既存の文面）");
        // 変更者の表示名は積込み時の値で固定される（のちの改名・無効化で変わらない）
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == admin.Id); u.DisplayName = "改名後の管理者"; await d.SaveChangesAsync(); });
        Check(Open(h, (await Mails(h))[0])!.By == "合成 全体管理者", "操作者の改名後も payload の By は積込み時の値");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == admin.Id); u.DisplayName = "合成 全体管理者"; await d.SaveChangesAsync(); });

        // ---- 担当管理者による代理登録・同じ操作番号のレプレイ・別内容の同キー ------------------------------------------------------
        var s1 = await State(h);
        var replay = await PReg(a, E1, sa, Phase, [S("s1", "gt"), S("s1", "vo"), S("s2", "gt")], op1);
        Check(replay.Code == 200 && J(St(replay)) == "registered,registered,registered" && s1 == await State(h) && (await Mails(h)).Count == 1, "同じ操作番号・同じ内容の再送は元の結果（再実行しない・通知は1通のまま）");
        Check((await PReg(a, E1, sa, Phase, [S("s3")], op1)).Code == 409 && Code(await PReg(a, E1, sa, Phase, [S("s3")], op1)) == "operationId", "同じ操作番号で別の枠は409 operationId");
        Check(Code(await PReg(a, E1, sb, Phase, [S("s1", "gt"), S("s1", "vo"), S("s2", "gt")], op1)) == "operationId", "同じ操作番号で別の対象者は409 operationId");
        Check(Code(await PReg(a, E1, sa, Phase, [S("s1", "gt"), S("s1", "vo"), S("s2", "gt")], op1, "別の理由")) == "operationId", "同じ操作番号で別の理由は409 operationId");
        Check(Code(await PReg(a, E1, sa, "c1", [S("s1", "gt"), S("s1", "vo"), S("s2", "gt")], op1)) == "operationId" && s1 == await State(h), "同じ操作番号で別のフェーズは409 operationId・何も書かない");
        var otherActor = await PReg(m, E1, sa, Phase, [S("s1", "gt")], op1);
        Check(otherActor.Code == 200 && J(St(otherActor)) == "already" && s1 == await State(h), "別の操作者が同じ操作番号を使っても別操作（キーは操作者に束縛）。already は書込みなし");
        // 本人用 /registration と prg: は衝突しない（同じ操作番号でも別キー）
        var selfOp = Op();
        var self1 = await Reg(ca, E1, Phase, [S("s5", "gt")], selfOp);
        var proxySame = await PReg(a, E1, sa, Phase, [S("s5", "vo")], selfOp);
        Check(self1.Code == 200 && J(St(self1)) == "registered" && proxySame.Code == 200 && J(St(proxySame)) == "registered", "本人の /registration と同じ操作番号でも代理は別キー（衝突しない）");
        Check((await Ops(h)).Count(x => x.Id.StartsWith("reg:", StringComparison.Ordinal)) == 1 && (await Ops(h)).Count(x => x.Id.StartsWith("prg:", StringComparison.Ordinal)) == 2, "接頭辞は本人 reg:・代理 prg:");
        var selfMail = (await Mails(h)).Single(x => x.Id.StartsWith("reg:", StringComparison.Ordinal));
        var raw = Protector(h).Unprotect(selfMail.ProtectedPayload);
        Check(!raw.Contains("\"By\"") && !raw.Contains("\"Op\"") && Open(h, selfMail) is { Op: null, By: null } && BusinessMailComposer.Compose(selfMail.Id, selfMail.Kind, Open(h, selfMail)!).Subject.StartsWith("【SEM】演奏登録を受け付けました"),
            "既存の本人の登録メールは従来どおり（payload に By・Op を足さない・文面は通常）");
        await Reset(h);

        // 担当管理者（担当イベント）：成功。担当外のイベントは404のまま
        var mr = await PReg(m, E1, sb, Phase, [S("s1", "gt")]);
        Check(mr.Code == 200 && J(St(mr)) == "registered" && (await Ops(h)).Single().ActorId == mgr.Id && Open(h, (await Mails(h)).Single())!.By == "合成 担当管理者", "担当管理者の代理登録は成功（Actor・変更者名は担当管理者）");
        var s2 = await State(h);
        Check((await PReg(m, E2, sb, Phase, [Sl(E2, "s1", "gt")])).Code == 404 && (await PReg(o, E1, sb, Phase, [S("s2")])).Code == 404 && s2 == await State(h), "担当権限は他イベントへ波及しない（担当外は404・何も書かない）");
        Check((await PReg(a, E2, sb, Phase, [Sl(E2, "s1", "gt")])).Code == 200, "全体管理者は担当外のイベントでも代理登録できる");
        await Reset(h);

        // ---- 通常規則を管理者でも回避させない ----------------------------------------------------------------------------
        // 曲数上限（c1＝2曲）：本人の既存枠＋今回で超えれば全件拒否
        await Activate(h, E1, "c1");
        var lim0 = await State(h);
        var lim = await PReg(a, E1, sc, "c1", [S("s1", "gt"), S("s2", "gt"), S("s3", "gt")]);
        Check(lim.Code == 409 && Code(lim) == "pickLimit" && lim.Json().GetProperty("maxPicks").GetInt32() == 2 && lim.Json().GetProperty("requestedSongs").GetInt32() == 3 && lim0 == await State(h), "曲数上限超過は全件拒否（409 pickLimit・何も書かない・通知も積まない）");
        Check((await PReg(a, E1, sc, "c1", [S("s1", "gt"), S("s2", "gt")])).Code == 200, "上限ちょうどは成功");
        var lim2 = await PReg(m, E1, sc, "c1", [S("s3", "gt")]);
        Check(lim2.Code == 409 && Code(lim2) == "pickLimit" && lim2.Json().GetProperty("currentSongs").GetInt32() == 2, "対象者の既存の登録も上限に数える（管理者が重ねても超えない）");
        // 兼務：同じ曲に Play を2つ
        await Activate(h, E1, Phase);
        var cmp0 = await State(h);
        var cmp = await PReg(a, E1, sd, Phase, [S("s4", "gt"), S("s4", "dr")]);
        Check(cmp.Code == 409 && Code(cmp) == "compatibility" && cmp.Json().GetProperty("songIds").EnumerateArray().Single().GetString() == E1 + ":s4" && cmp0 == await State(h), "兼務違反（同じ曲に楽器2つ）は全件拒否（409 compatibility）");
        Check((await PReg(a, E1, sd, Phase, [S("s4", "gt"), S("s4", "vo")])).Code == 200, "声1つ＋楽器1つの兼務は通常どおり成功");
        // 兼務の例外（partException。QRQ19）：兼務の制限だけを外す。曲数・人数・先着・フェーズ・対象者の条件は外さない。
        var exu = await h.SeedUser("pgexc", "合成 対象ゴルフ");
        const string EX = "pg4"; await SeedEvent(h, EX, songs: 6, admins: mgr); string X(string song, string def) => Sl(EX, song, def);
        Check((await PReg(a, EX, sa, Phase, [X("s4", "gt")])).Code == 200, "例外の準備：他の人の枠");
        Task<Resp> PExc(Client c, Seed subject, string phase, string[] slots, string? exOp = null, object? value = null) =>
            c.Post(PPath(EX), new Dictionary<string, object?> { ["operationId"] = exOp ?? Op(), ["subjectId"] = subject.Id, ["phaseId"] = EX + ":" + phase, ["reason"] = ReasonSentinel, ["slotIds"] = slots, ["partException"] = value ?? true });
        var exc0 = await State(h);
        var excType = await PExc(m, exu, Phase, [X("s6", "gt")], value: "true"); var excOff = await PExc(m, exu, Phase, [X("s6", "gt"), X("s6", "dr")], value: false);
        Check(excType.Code == 400 && Code(excType) == "partException" && excOff.Code == 409 && Code(excOff) == "compatibility" && exc0 == await State(h), "partException は真偽だけ（型違いは400）・false は従来どおり兼務の制限で拒否・何も書かない");
        Check((await PExc(g, exu, Phase, [X("s6", "gt")])).Code == 404 && Code(await PExc(m, mgr, Phase, [X("s6", "gt")])) == "subjectId" && exc0 == await State(h), "例外でも一般利用者は404・自分自身は対象にできない");
        var excOp = Op(); string[] excSlots = [X("s6", "gt"), X("s6", "dr"), X("s5", "vo")];
        var exc = await PExc(m, exu, Phase, excSlots, excOp);
        Check(exc.Code == 200 && J(St(exc)) == "registered,registered,registered" && exc.Json().GetProperty("ownPhaseSongs").GetInt32() == 2 && await Owner(h, X("s6", "dr")) == exu.Id, "例外：担当管理者は楽器2つの兼務を登録できる（兼務は1曲と数える）");
        var excOps = (await Ops(h)).Where(x => x.SubjectId == exu.Id).ToList();
        var excDetails = (await Audits(h)).Where(x => x.Id.StartsWith(excOps.Single().Id + "#", StringComparison.Ordinal)).ToDictionary(x => x.EntityId + "|" + x.Id, x => x.Detail ?? "");
        Check(excDetails.Count == 3 && excDetails.All(x => x.Value.Contains("兼務の例外") == x.Key.StartsWith(EX + ":s6|", StringComparison.Ordinal)) && excOps[0].Reason == ReasonSentinel && (await Mails(h)).Count(x => x.UserId == exu.Id) == 1, "例外：制限を超えた曲の枠だけ監査に「兼務の例外」・理由を操作記録に残す・通知は1通");
        var excAfter = await State(h);
        Check(J(St(await PExc(m, exu, Phase, excSlots, excOp))) == "registered,registered,registered" && Code(await PReg(m, EX, exu, Phase, excSlots, excOp)) == "operationId" && excAfter == await State(h), "例外：同じ内容の再送は元の結果・例外の有無だけが違う再利用は409 operationId");
        Check(J(St(await PExc(m, exu, Phase, [X("s4", "gt")]))) == "taken" && excAfter == await State(h), "例外でも他の人の枠は取れない（taken）");
        await Activate(h, EX, "c1"); // 上限2曲
        var excLimit = await PExc(m, exu, "c1", [X("s1", "dr"), X("s2", "dr"), X("s3", "dr")]);
        await Activate(h, EX, "view");
        var excClosed = await PExc(m, exu, "view", [X("s6", "vo")]);
        Check(Code(excLimit) == "pickLimit" && Code(excClosed) == "phaseClosed" && excAfter == await State(h), "例外でも曲数の上限・受付期間外は従来どおり拒否");
        await Activate(h, EX, Phase);
        // 先着：他人が確保済みの枠は taken（部分成功）・自分の枠は already・存在しない枠は unavailable
        var mixed = await PReg(a, E1, se, Phase, [S("s1", "gt"), S("s4", "gt"), S("s5", "gt"), S("s5", "xx")]);
        Check(mixed.Code == 200 && J(St(mixed)) == "taken,taken,registered,unavailable" && await Owner(h, S("s5", "gt")) == se.Id, "先着：確保済みの枠は taken・空き枠だけ登録・存在しない枠は unavailable（部分成功）");
        Check((await Mails(h)).Count(x => x.UserId == se.Id) == 1 && (await Ops(h)).Count(x => x.SubjectId == se.Id) == 1, "部分成功でも通知は成功分に対して1通");
        var again = await PReg(m, E1, se, Phase, [S("s5", "gt")]);
        Check(again.Code == 200 && J(St(again)) == "already" && (await Mails(h)).Count(x => x.UserId == se.Id) == 1, "すでに対象者の枠は already（書込みなし・通知は増えない）");
        var allTaken = await PReg(a, E1, se, Phase, [S("s1", "gt")]);
        var tk = await State(h);
        Check(allTaken.Code == 200 && J(St(allTaken)) == "taken" && tk == await State(h), "全て他人の枠（成功0件）は書込みなし・通知なし");
        // 受付期間外：Custom 中のみ
        foreach (var (phase, label) in new[] { ("view", "閲覧フェーズ"), ("hidden", "非表示フェーズ"), ("c0", "受付なし（上限0）") })
        {
            await Activate(h, E1, phase);
            var before = await State(h);
            var closed = await PReg(a, E1, sc, phase, [S("s5", "dr")]);
            Check(closed.Code == 409 && Code(closed) == "phaseClosed" && before == await State(h), "受付期間外（" + label + "）は管理者でも409 phaseClosed・何も書かない");
        }
        await Activate(h, E1, Phase);
        var changed = await PReg(a, E1, sc, "c1", [S("s5", "dr")]);
        Check(changed.Code == 409 && Code(changed) == "phaseChanged" && changed.Json().GetProperty("currentPhaseId").GetString() == cuPhase, "画面のフェーズが現在と違えば409 phaseChanged（現在のフェーズIDを返す）");
        // 人数上限：演奏＋観覧のユニーク人数
        var capOk = await PReg(a, EC, sa, Phase, [Sl(EC, "s1", "gt")]);
        var cap0 = await State(h);
        var cap = await PReg(a, EC, sb, Phase, [Sl(EC, "s2", "gt")]);
        Check(capOk.Code == 200 && cap.Code == 409 && Code(cap) == "capacity" && cap0 == await State(h), "人数上限に達していれば管理者でも409 capacity（全件拒否・何も書かない）");
        // 観覧→演奏の切替：観覧の解除・人数を増やさない・監査に代理の変更
        await Spec(h, EC, sc);
        // EC は満員（演奏の sa＋観覧の sc。上限1）。観覧者 sc は新規の参加者ではないので、演奏への切替は人数を増やさず通る。
        var conv = await PReg(a, EC, sc, Phase, [Sl(EC, "s3", "gt")]);
        Check(conv.Code == 200 && J(St(conv)) == "registered" && conv.Json().GetProperty("spectatorConverted").GetBoolean(), "観覧者を演奏へ切り替える代理登録は人数を増やさず成功（spectatorConverted）");
        var convAudit = (await Audits(h)).Where(x => x.Action == EventEntryService.ProxyConvertedAction).ToList();
        Check(convAudit.Count == 1 && convAudit[0].ActorId == admin.Id && convAudit[0].EntityId == EC && convAudit[0].Detail == "代理登録に伴い観覧を解除：対象＝合成 対象チャーリー" &&
              !await h.Db(d => d.EventSpectators.AnyAsync(x => x.EventId == EC && x.UserId == sc.Id)), "観覧からの切替は代理用の監査（対象者の表示名）・観覧を解除");
        await Reset(h);

        // ---- 通知の強制：積めなければ全体を巻き戻して 409 notifyUnavailable ------------------------------------------------------
        var snap = await State(h);
        var nu = await PReg(a, E1, ctrl, Phase, [S("s1", "gt"), S("s2", "vo")]);
        Check(nu.Code == 409 && Code(nu) == "notifyUnavailable" && nu.Json().GetProperty("error").GetString() == "本人へ通知できないため、変更しませんでした。" && snap == await State(h), "保存メールが通知に使えない対象者は409 notifyUnavailable・枠／操作記録／監査／参加状態／通知を何も残さない");
        Check(!nu.Body.Contains("example.invalid") && !nu.Body.Contains(ctrl.Id), "notifyUnavailable の応答へメール・利用者IDを出さない");
        var ctrlTaken = await PReg(a, E1, ctrl, Phase, [S("s9")]);
        Check(ctrlTaken.Code == 200 && J(St(ctrlTaken)) == "unavailable" && snap == await State(h), "何も確保できない要求（成功0件）は書込みが無いので通知も不要（200・何も書かない）");
        // 強制失敗：通知の書込みが失敗すれば登録も巻き戻る（500）
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_pg_notice BEFORE INSERT ON BusinessNotifications BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var f1 = await PReg(a, E1, sa, Phase, [S("s1", "gt")]);
        Check(f1.Code == 500 && !f1.Body.Contains("forced") && snap == await State(h), "通知の書込みが失敗すれば代理登録も全体が巻き戻る（500・何も残らない）");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_pg_notice;"));
        // 強制失敗：監査の書込みが失敗しても通知だけが残ることはない
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_pg_audit BEFORE INSERT ON Audits WHEN NEW.Action = 'SongPartRegisteredByProxy' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var f2 = await PReg(a, E1, sa, Phase, [S("s1", "gt")]);
        Check(f2.Code == 500 && !f2.Body.Contains("forced") && snap == await State(h) && (await Mails(h)).Count == 0, "監査の書込みが失敗しても全体が巻き戻る（通知だけが残らない）");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_pg_audit;"));
        // 強制失敗：操作記録
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_pg_op BEFORE INSERT ON RegistrationOperations BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var f3 = await PReg(a, E1, sa, Phase, [S("s1", "gt")]);
        Check(f3.Code == 500 && snap == await State(h), "操作記録の書込みが失敗しても全体が巻き戻る");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_pg_op;"));
        Check((await PReg(a, E1, sa, Phase, [S("s1", "gt")])).Code == 200 && (await Mails(h)).Count == 1 && (await Ops(h)).Count == 1, "（後始末）失敗の原因を除けば登録でき、通知は1通");
        await Reset(h);

        // ---- 表示名の整形（制御文字・長い名前） ------------------------------------------------------------------------------
        var longAdmin = await h.SeedUser("pglong", "合成\u0001\u202e" + new string('長', 60) + "\n管理者", admin: true);
        var longSubject = await h.SeedUser("pglsub", "対象\n制御\u0001名" + new string('い', 60));
        var (lc, _) = await h.Login(longAdmin); await lc.Csrf();
        Check((await PReg(lc, E1, longSubject, Phase, [S("s1", "gt")])).Code == 200, "（前提）長い・制御文字を含む表示名でも登録できる");
        var lp = Open(h, (await Mails(h)).Single())!;
        var ld = (await Audits(h)).Single().Detail!;
        Check(lp.By!.Length <= 41 && !lp.By.Any(char.IsControl) && lp.By.StartsWith("合成") && !ld.Any(char.IsControl) && ld.Length <= 1000 && ld.Contains("対象＝対象制御名"), "変更者名・対象者名は制御文字を除き40字までに整形される");
        Check(!BusinessMailComposer.Compose("x", "Register", lp with { On = null }).TextBody.Contains("操作日時") && BusinessMailComposer.Compose("x", "Register", lp with { On = null }).TextBody.Contains(lp.By), "操作時刻が無ければ操作日時の欄を出さない（誤った日時を出さない）");
        await Reset(h);

        // ---- 本人との同時操作：最後の1枠は1名だけ・通知は勝者の1通だけ ----------------------------------------------------------------
        for (var k = 1; k <= 5; k++)
        {
            var slot = S("s" + k, "dr");
            var results = await Task.WhenAll(PReg(a, E1, sa, Phase, [slot]), Reg(cb, E1, Phase, [slot])); // 管理者は sa の代理、sb は本人として同じ枠を取り合う
            var okCount = results.Count(x => x.Code == 200 && J(St(x)) == "registered"); var takenCount = results.Count(x => x.Code == 200 && J(St(x)) == "taken");
            var winner = results[0].Code == 200 && J(St(results[0])) == "registered" ? sa.Id : sb.Id;
            Check(okCount == 1 && takenCount == 1 && await Owner(h, slot) == winner, $"代理登録と本人の同時登録（{k}回目）：同じ枠は1名・勝者の枠");
            Check((await Mails(h)).Count == 1 && (await Ops(h)).Count == 1, $"同時登録（{k}回目）：通知・操作記録は勝者の1つだけ");
            await Reset(h);
        }
        var dup = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => PReg(a, E1, sa, Phase, [S("s1", "gt")], "11111111-1111-1111-1111-111111111111")));
        Check(dup.All(x => x.Code == 200 && J(St(x)) == "registered") && (await Mails(h)).Count == 1 && (await Ops(h)).Count == 1, "同じ操作番号の同時再送でも通知は1通・操作記録は1件");
        await Reset(h);

        // ---- 日次ダイジェスト：代理の登録も確定した登録として1件に数える（Q10の既定） -----------------------------------------------------
        Check((await PReg(a, E1, sa, Phase, [S("s1", "gt")])).Code == 200 && (await Reg(cb, E1, Phase, [S("s2", "gt")])).Code == 200, "（前提）代理の登録と本人の登録を1件ずつ");
        var tally = await h.Db(d => DailyDigestPlanner.TallyAsync(d, "2026-10-26", CancellationToken.None));
        Check(tally.TryGetValue(E1, out var t) && t.Registered == 2 && t.Released == 0, "日次ダイジェストの件数は代理の登録も1件として数える");
        await Reset(h);

        // ---- 流量：ユーザー別（429）・窓内の上限 ---------------------------------------------------------------------------------------
        options.ProxyRegisterUserPermitLimit = 2;
        var th = await h.SeedUser("pgthr", admin: true); var (tc, _) = await h.Login(th); await tc.Csrf();
        var t1 = await PReg(tc, E1, sa, Phase, [S("s1", "gt")]); var t2 = await PReg(tc, E1, sa, Phase, [S("s2", "gt")]); var t3 = await PReg(tc, E1, sa, Phase, [S("s3", "gt")]);
        Check(t1.Code == 200 && t2.Code == 200 && t3.Code == 429 && NoStore(t3) && await Owner(h, S("s3", "gt")) is null, "ユーザー別の流量制限は超過で429（何も書かない）");
        options.ProxyRegisterUserPermitLimit = 1_000_000;
        await Reset(h);

        // ---- 最後に：個人情報の漏えい検査（全体） ---------------------------------------------------------------------------------------
        Check((await PReg(a, E1, sa, Phase, [S("s1", "gt")])).Code == 200, "（前提）漏えい検査用の最後の登録");
        var logs = string.Join("\n", h.Logs.Text.Split('\n').Where(l => !l.Contains("/test/login/", StringComparison.Ordinal))); // 検査専用のログイン準備（URLに利用者IDを含む）は製品の経路ではない
        foreach (var needle in new[] { ReasonSentinel, "example.invalid", "対象アルファ", "合成 全体管理者", sa.Id, admin.Id })
            Check(!logs.Contains(needle), "ログへ個人情報・理由・利用者IDを出さない " + needle[..Math.Min(8, needle.Length)]);
    }

    // 通知の保存列・監査・操作記録・応答・ログへ、メール・名前・理由が平文で出ないこと（理由は監査Detail（サーバー組立・100字）と操作記録のReason列だけ）。
    static async Task NoLeak(Harness h, string label, Resp response, Seed subject, Seed actor)
    {
        var dump = await h.Db(async d => JsonSerializer.Serialize(new object[]
        {
            (await d.BusinessNotifications.AsNoTracking().ToListAsync()).Select(x => new { x.Id, x.EventId, x.UserId, x.Kind, x.CreatedAt, x.Status, x.Error, Payload = x.ProtectedPayload }),
            (await d.Audits.AsNoTracking().ToListAsync()).Select(x => new { x.Id, x.ActorId, x.Action, x.EntityId, x.Detail }),
            await d.RegistrationOperations.AsNoTracking().Select(x => new { x.Id, x.ResultJson, x.RequestHash }).ToListAsync()
        }));
        Check(!dump.Contains("example.invalid") && !dump.Contains(Email(subject)), label + ": 通知の保存列・監査・操作記録へメールを平文で出さない");
        var notices = await h.Db(async d => JsonSerializer.Serialize((await d.BusinessNotifications.AsNoTracking().ToListAsync()).Select(x => new { x.Id, x.Kind, x.Status, x.Error, x.ProtectedPayload })));
        Check(!notices.Contains(ReasonSentinel) && !notices.Contains("合成 全体管理者") && !notices.Contains("対象アルファ"), label + ": 通知の保存列（暗号化payload）へ理由・変更者名・本人名を平文で出さない");
        Check(!response.Body.Contains("example.invalid") && !response.Body.Contains(ReasonSentinel) && !response.Body.Contains("対象アルファ") && !response.Body.Contains("合成 全体管理者") && !response.Body.Contains(actor.Id), label + ": 応答へメール・理由・名前・操作者IDを出さない");
        foreach (var needle in new[] { "example.invalid", ReasonSentinel, "対象アルファ", "合成 全体管理者" }) Check(!h.Logs.Text.Contains(needle), label + ": ログへ個人情報・理由を出さない " + needle[..Math.Min(8, needle.Length)]);
    }
}
