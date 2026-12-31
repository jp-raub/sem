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
/// 管理者による代理の回答更新API（POST /api/ui/events/{id}/proxy/answers。代理登録の設計書 6.3 PR④）の検査。実HTTP経路・合成DB・偽の時計。
/// 権限（全体管理者・担当管理者・担当外・一般・未認証）、対象者の条件、自分自身、受付期間外、回答の規則（有効な設問・YES/NO・必須・参加者）を回避させないこと、
/// expectedAt の照合（1つでも違えば全体を拒否し何も保存しない）、冪等、本人宛メール通知の強制（同一トランザクション・積めなければ巻き戻し）、メール文面、
/// 監査の値（YES/NOは前後・自由記述は「更新」だけ・対象者の表示名）、監査・応答・ログへ個人情報が出ないこと、本人との同時更新、既存 /answers の挙動不変を確かめる。実メール・実SMTPへは接続しない。
/// </summary>
static class ProxyAnswersChecks
{
    const string ReasonSentinel = "PXANSREASON-SENTINEL-7c21", Secret = "PXANS-FREE-TEXT-SECRET-55e0", Phase = "cu", Old = "2026-10-20T00:00:00.000Z";
    static string PPath(string id) => $"/api/ui/events/{id}/proxy/answers";
    static string Email(Seed s) => $"event-admin-{s.Tag}@example.invalid";

    static Dictionary<string, object?> A(params (string Q, string Value, string ExpectedAt)[] items) =>
        items.ToDictionary(x => x.Q, x => (object?)new Dictionary<string, object?> { ["value"] = x.Value, ["expectedAt"] = x.ExpectedAt });
    static Task<Resp> PAns(Client c, string e, Seed subject, string phase, Dictionary<string, object?> answers, string? op = null, string reason = ReasonSentinel) =>
        c.Post(PPath(e), new Dictionary<string, object?> { ["operationId"] = op ?? Op(), ["subjectId"] = subject.Id, ["phaseId"] = e + ":" + phase, ["reason"] = reason, ["answers"] = answers });
    static Task<Resp> PRaw(Client c, string e, string json) => c.Send(HttpMethod.Post, PPath(e), json);
    static string Body(string? op = null, string subject = "\"u\"", string phase = "\"x:cu\"", string reason = "\"r\"", string answers = "{\"q\":{\"value\":\"YES\",\"expectedAt\":\"\"}}") =>
        $"{{\"operationId\":\"{op ?? Op()}\",\"subjectId\":{subject},\"phaseId\":{phase},\"reason\":{reason},\"answers\":{answers}}}";

    static IDataProtector Protector(Harness h) => h.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(BusinessMailOutbox.ProtectorPurpose);
    static Task<List<BusinessNotification>> Mails(Harness h) => h.Db(d => d.BusinessNotifications.AsNoTracking().OrderBy(x => x.Id).ToListAsync());
    static BusinessMailOutbox.Payload? Open(Harness h, BusinessNotification n) => BusinessMailOutbox.Open(Protector(h), n.ProtectedPayload);
    static Task<List<Audit>> Audits(Harness h) => h.Db(async d => (await d.Audits.AsNoTracking().ToListAsync()).OrderBy(a => a.Id, StringComparer.Ordinal).ToList());
    static Task<List<RegistrationOperation>> Ops(Harness h) => h.Db(async d => (await d.RegistrationOperations.AsNoTracking().ToListAsync()).OrderBy(a => a.Id, StringComparer.Ordinal).ToList());
    static string Keys(JsonElement e) => string.Join(",", e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    static Task<EventQuestionAnswer?> Row(Harness h, Seed u, string q) => h.Db(d => d.EventQuestionAnswers.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == u.Id && x.QuestionId == q));
    static async Task<string> At(Harness h, Seed u, string q) => (await Row(h, u, q))?.UpdatedAt ?? "";
    static Task SetAnswer(Harness h, Seed u, string q, string? value, string at = Old) => h.Db(async d =>
    {
        await d.EventQuestionAnswers.Where(x => x.UserId == u.Id && x.QuestionId == q).ExecuteDeleteAsync();
        d.EventQuestionAnswers.Add(new EventQuestionAnswer { QuestionId = q, UserId = u.Id, Value = value, UpdatedAt = at });
        await d.SaveChangesAsync();
    });
    static string[] QIds(Resp r) => r.Json().GetProperty("questionIds").EnumerateArray().Select(x => x.GetString()!).ToArray();

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        Unlimit(h);
        var options = h.App.Services.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        options.ProxyAnswersUserPermitLimit = 1_000_000;
        h.App.Services.GetRequiredService<IOptions<EventEntryOptions>>().Value.AnswersUserPermitLimit = 1_000_000;

        var admin = await h.SeedUser("paadm", "合成 全体管理者", admin: true);
        var mgr = await h.SeedUser("pamgr", "合成 担当管理者"); var other = await h.SeedUser("paother", "合成 別イベントの担当"); var plain = await h.SeedUser("paplain", "合成 一般");
        var sa = await h.SeedUser("pasa", "合成 対象アルファ"); var sb = await h.SeedUser("pasb", "合成 対象ブラボー"); var sc = await h.SeedUser("pasc", "合成 対象チャーリー");
        var sd = await h.SeedUser("pasd", "合成 対象デルタ");
        var noMail = await h.SeedUser("panomail", "合成 メールなし"); var ctrl = await h.SeedUser("pactrl", "合成 制御文字メール");
        var disabled = await h.SeedUser("padis", "合成 停止中"); var unconfirmed = await h.SeedUser("paunc", "合成 未確認");
        const string E1 = "pa1", E2 = "pa2";
        await SeedEvent(h, E1, admins: mgr);
        await SeedEvent(h, E2, admins: other);
        string Q(string n) => E1 + ":" + n;
        await h.Db(async d =>
        {
            (await d.SessionEvents.SingleAsync(x => x.Id == E1)).Title = "合成の代理回答 " + E1;
            EventQuestion Qn(string n, string type, bool required, bool disabled = false, string? text = null) =>
                new() { Id = Q(n), EventId = E1, Text = text ?? "合成の設問 " + n, Type = type, Required = required, Disabled = disabled, SortOrder = int.Parse(n[1..]) };
            d.EventQuestions.AddRange(Qn("q1", "YesNo", true), Qn("q2", "Text", false), Qn("q3", "Text", false, disabled: true), Qn("q4", "YesNo", false),
                Qn("q5", "Text", false, text: "長い設問\u0001" + new string('長', 60)));
            await d.SaveChangesAsync();
        });
        // 参加者：sa・ctrl・noMail＝演奏者、sb＝観覧者、sd＝演奏者（必須の回答なし）。sc＝非参加者。
        foreach (var (u, slot) in new[] { (sa, "s1"), (ctrl, "s2"), (noMail, "s3"), (sd, "s4"), (disabled, "s5"), (unconfirmed, "s5") })
            if (u != unconfirmed) await Assign(h, Sl(E1, slot, "gt"), u, E1 + ":" + Phase); else await Assign(h, Sl(E1, slot, "dr"), u, E1 + ":" + Phase);
        await Spec(h, E1, sb);
        await h.Db(async d =>
        {
            await d.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET Email = NULL WHERE Id = {0}", noMail.Id);
            await d.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET Email = {1} WHERE Id = {0}", ctrl.Id, "a\nb@example.invalid"); // 積込みで使えない保存メール（制御文字）
            (await d.Users.SingleAsync(u => u.Id == disabled.Id)).Enabled = false;
            (await d.Users.SingleAsync(u => u.Id == unconfirmed.Id)).EmailConfirmed = false;
            await d.SaveChangesAsync();
        });
        foreach (var u in new[] { sa, sb, ctrl }) await SetAnswer(h, u, Q("q1"), "YES");
        var anon = h.NewClient();
        var (a, _) = await h.Login(admin); var (m, _) = await h.Login(mgr); var (o, _) = await h.Login(other); var (g, _) = await h.Login(plain);
        var (ca, _) = await h.Login(sa);
        foreach (var x in new[] { a, m, o, g, ca }) await x.Csrf();
        var cuPhase = E1 + ":" + Phase;
        var ok = A((Q("q1"), "NO", Old));

        // ---- 認証・権限（入力検査より先） ---------------------------------------------------------------------------
        var s0 = await AnswerChecks.AState(h);
        var anonR = await PAns(anon, E1, sa, Phase, ok);
        Check(anonR.Code == 401 && NoStore(anonR) && (await PRaw(anon, E1, "{}")).Code == 401 && (await PRaw(anon, "nonexistent", "{}")).Code == 401, "未認証は401・no-store（入力検査・存在確認より先）");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{mgr.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await PAns(limited, E1, sa, Phase, ok)).Code == 403 && (await PRaw(limited, E1, "{}")).Code == 403, "限定Cookie(" + kind + ")は403（入力検査より先）");
        }
        var dis = await h.SeedUser("paxd", admin: true); var stamp = await h.SeedUser("paxs", admin: true);
        var (cdis, _) = await h.Login(dis); var (cst, _) = await h.Login(stamp);
        await h.Db(async d =>
        {
            (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false;
            (await d.Users.SingleAsync(u => u.Id == stamp.Id)).SecurityStamp = Guid.NewGuid().ToString("N");
            await d.SaveChangesAsync();
        });
        Check((await PAns(cdis, E1, sa, Phase, ok)).Code == 401 && (await PAns(cst, E1, sa, Phase, ok)).Code == 401, "停止中・SecurityStamp不一致（全体管理者でも）は401");
        var plainR = await PAns(g, E1, sa, Phase, ok); var foreignR = await PAns(o, E1, sa, Phase, ok); var unknownR = await PAns(a, "nonexistent", sa, Phase, ok);
        var subjectSelf = await PAns(ca, E1, sa, Phase, ok); // 対象者本人（一般利用者）も管理者でなければ404
        Check(plainR.Code == 404 && foreignR.Code == 404 && unknownR.Code == 404 && subjectSelf.Code == 404 && plainR.Body == foreignR.Body && plainR.Body == unknownR.Body && plainR.Headers == foreignR.Headers && NoStore(plainR),
            "一般利用者・本人・別イベントの担当管理者（担当外）・不明なイベントは同じ本文・ヘッダーの404");
        Check((await PRaw(g, E1, "{}")).Body == plainR.Body && (await PRaw(o, E1, Body())).Body == plainR.Body, "権限の確認は入力検査（400）より先に404");
        Check(s0 == await AnswerChecks.AState(h), "権限エラーでは何も書かない");

        // ---- 境界・入力検査 -----------------------------------------------------------------------------------------
        Check((await m.Send(HttpMethod.Get, PPath(E1), sendOrigin: false, csrfHeader: false)).Code is 404 or 405, "GETは受け付けない（POSTだけ）");
        Check((await m.Send(HttpMethod.Post, PPath(E1) + "?x=1", Body())).Code == 400, "クエリ文字列は400");
        Check((await m.Send(HttpMethod.Post, PPath(E1), Body(), origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await m.Send(HttpMethod.Post, PPath(E1), Body(), csrfHeader: false)).Code == 400, "CSRFなしは400");
        Check((await m.Send(HttpMethod.Post, PPath(E1), Body(), contentType: "text/plain")).Code == 415, "application/json以外は415");
        Check((await m.Send(HttpMethod.Post, PPath(E1), Body(answers: "{\"q\":{\"value\":\"" + new string('x', 330 * 1024) + "\",\"expectedAt\":\"\"}}"))).Code == 413, "本文上限（320KiB）超過は413");
        string In(string raw) { var r = PRaw(m, E1, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        var opx = Op();
        Check(In("not json") == "400:body" && In("[]") == "400:body" && In("{}") == "400:body" && In("null") == "400:body", "JSONでない・オブジェクトでない・空は400 body");
        Check(In(Body(opx).Replace("\"reason\"", "\"notify\":false,\"reason\"")) == "400:body" && In(Body(opx).Replace("\"reason\"", "\"skipMail\":true,\"reason\"")) == "400:body" && In(Body(opx).Replace("\"reason\"", "\"comment\":\"abc\",\"reason\"")) == "400:body",
            "通知の有無を変える項目（notify・skipMail）・コメントを足しても余分な項目として400 body（通知を省略する経路は無い・代理ではコメントを扱わない）");
        Check(In($"{{\"operationId\":\"{opx}\",\"subjectId\":\"u\",\"phaseId\":\"x\",\"answers\":{{}}}}") == "400:body", "reasonの欠落は400 body");
        foreach (var opv in new[] { "\"abc\"", "\"" + Guid.Empty + "\"", "123", "null" })
            Check(In($"{{\"operationId\":{opv},\"subjectId\":\"u\",\"phaseId\":\"x\",\"reason\":\"r\",\"answers\":{{}}}}") == "400:operationId", "operationId不正は400 operationId " + opv[..Math.Min(6, opv.Length)]);
        foreach (var sv in new[] { "\"\"", "5", "null", "\"a\\u0001b\"", "\"" + new string('x', 129) + "\"" })
            Check(In(Body(subject: sv)) == "400:subjectId", "subjectId不正は400 subjectId " + sv[..Math.Min(6, sv.Length)].Replace("\\", ""));
        foreach (var pv in new[] { "\"\"", "5", "null", "\"a\\u0001b\"" })
            Check(In(Body(phase: pv)) == "400:phaseId", "phaseId不正は400 phaseId " + pv[..Math.Min(6, pv.Length)].Replace("\\", ""));
        foreach (var rs in new[] { "\"\"", "\"   \"", "5", "null", "\"a\\u0001b\"", "\"" + new string('あ', 501) + "\"" })
            Check(In(Body(reason: rs)) == "400:reason", "reason不正（必須・1〜500字）は400 reason " + rs[..Math.Min(8, rs.Length)].Replace("\\", ""));
        var badAnswers = new (string Json, string Label)[]
        {
            ("{}", "0件"), ("[]", "配列"), ("\"x\"", "文字列"), ("{\"q\":\"YES\"}", "値が文字列（新形式でない）"), ("{\"q\":{\"value\":\"YES\"}}", "expectedAtの欠落"),
            ("{\"q\":{\"expectedAt\":\"\"}}", "valueの欠落"), ("{\"q\":{\"value\":\"YES\",\"expectedAt\":\"\",\"x\":1}}", "余分な項目"), ("{\"q\":{\"value\":1,\"expectedAt\":\"\"}}", "valueの型"),
            ("{\"q\":{\"value\":\"YES\",\"expectedAt\":null}}", "expectedAtの型"), ("{\"q\":{\"value\":\"YES\",\"expectedAt\":\"a\\u0001\"}}", "expectedAtの制御文字"),
            ("{\"q\":{\"value\":\"YES\",\"expectedAt\":\"" + new string('1', 65) + "\"}}", "expectedAt 65字"), ("{\"q\":{\"value\":\"" + new string('x', 2001) + "\",\"expectedAt\":\"\"}}", "value 2001字"),
            ("{\"q\":{\"value\":\"a\\u0001b\",\"expectedAt\":\"\"}}", "valueの制御文字"), ("{\"\":{\"value\":\"YES\",\"expectedAt\":\"\"}}", "空の設問ID"),
            ("{\"q\":{\"value\":\"YES\",\"expectedAt\":\"\"},\"q\":{\"value\":\"NO\",\"expectedAt\":\"\"}}", "設問IDの重複"),
            ("{" + string.Join(",", Enumerable.Range(0, 51).Select(i => $"\"q{i}\":{{\"value\":\"\",\"expectedAt\":\"\"}}")) + "}", "51件")
        };
        foreach (var (json, label) in badAnswers) Check(In(Body(answers: json)).StartsWith("400:"), "answers不正（" + label + "）は400");
        foreach (var (json, label) in badAnswers.Where(x => x.Label != "設問IDの重複")) Check(In(Body(answers: json)) == "400:answers", "answers不正（" + label + "）は400 answers");
        Check(s0 == await AnswerChecks.AState(h), "入力不正では何も書かない");

        // ---- 対象者の条件：不明・停止中・未確認・メールなし・本人は区別しない400 subjectId -----------------------------------------
        var bad = new List<(string Label, Resp R)>
        {
            ("不明", await m.Post(PPath(E1), new Dictionary<string, object?> { ["operationId"] = Op(), ["subjectId"] = Guid.NewGuid().ToString(), ["phaseId"] = cuPhase, ["reason"] = ReasonSentinel, ["answers"] = ok })),
            ("停止中", await PAns(m, E1, disabled, Phase, ok)), ("メール未確認", await PAns(m, E1, unconfirmed, Phase, ok)), ("メールなし", await PAns(m, E1, noMail, Phase, ok)),
            ("担当管理者本人", await PAns(m, E1, mgr, Phase, ok)), ("全体管理者本人", await PAns(a, E1, admin, Phase, ok))
        };
        foreach (var (label, r) in bad) Check(r.Code == 400 && Code(r) == "subjectId" && r.Body == bad[0].R.Body && NoStore(r), "対象者の条件を満たさない（" + label + "）は区別できない400 subjectId");
        Check(s0 == await AnswerChecks.AState(h), "対象者の不適格では何も書かない");

        // ---- 全体管理者による代理の回答更新：回答・操作記録・監査・通知・応答 ------------------------------------------------------------
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var op1 = Op();
        var body1 = A((Q("q1"), "NO", Old), (Q("q2"), Secret, ""));
        var r1 = await PAns(a, E1, sa, Phase, body1, op1);
        Check(r1.Code == 200 && NoStore(r1) && Keys(r1.Json()) == "changed,operationId,status,subjectId" && r1.Json().GetProperty("changed").GetInt32() == 2 && r1.Json().GetProperty("status").GetString() == "updated" &&
              r1.Json().GetProperty("subjectId").GetString() == sa.Id && r1.Json().GetProperty("operationId").GetString() == op1, "全体管理者の代理の回答更新は成功し、応答は固定キー集合（名前・メール・理由・値を含まない）");
        var nowStamp = ProfileQrService.Format(h.Clock.GetUtcNow());
        Check((await Row(h, sa, Q("q1")))!.Value == "NO" && (await Row(h, sa, Q("q2")))!.Value == Secret && await At(h, sa, Q("q1")) == nowStamp && await At(h, sa, Q("q2")) == nowStamp, "対象者の回答が保存され、UpdatedAt は操作時刻（次の expectedAt）");
        var ops = await Ops(h);
        Check(ops.Count == 1 && ops[0].Id.StartsWith("pra:", StringComparison.Ordinal) && ops[0].Kind == "Answers" && ops[0].ActorId == admin.Id && ops[0].SubjectId == sa.Id && ops[0].Reason == ReasonSentinel && ops[0].PhaseId == cuPhase && ops[0].ResultJson == "{\"changed\":2}",
            "操作記録は pra: ・Kind=Answers・Actor＝管理者・Subject＝対象者・理由・変わった件数");
        var mails = await Mails(h);
        Check(mails.Count == 1 && mails[0].Id == ops[0].Id && mails[0].Kind == "Answers" && mails[0].UserId == sa.Id && mails[0].EventId == E1 && mails[0].Status == "Pending", "本人宛の通知が操作記録と同じIdで1通積まれる（Kind=Answers。新migrationで許可）");
        var p1 = Open(h, mails[0]);
        Check(p1 is { V: 1, Op: "ProxyAnswers" } && p1.By == "合成 全体管理者" && p1.To == Email(sa) && p1.Reason == "" && p1.Title == "合成の代理回答 " + E1 && p1.On == nowStamp, "payload は代理の印（ProxyAnswers）・変更者の表示名・操作日時・本人のメール・理由なし");
        var audits = await Audits(h);
        Check(audits.Count == 1 && audits[0].Action == EventEntryService.ProxyAnswersAction && audits[0].ActorId == admin.Id && audits[0].EntityId == E1 && audits[0].Id == ops[0].Id + "#0", "監査は新Action 1行・ActorId＝管理者・EntityId＝イベント");
        Check(audits[0].Detail == "代理更新：対象＝合成 対象アルファ；理由＝" + ReasonSentinel + "；合成の設問 q1：YES→NO；合成の設問 q2（自由記述）：更新", "監査Detail＝対象者の表示名・理由・YES/NOの前後・自由記述は「更新」だけ（サーバー組立・表示順）");
        Check(!audits[0].Detail!.Contains(Secret) && !audits[0].Detail!.Contains('@') && !audits[0].Detail!.Contains(sa.Id) && !audits[0].Detail!.Contains(admin.Id), "監査Detailへ自由記述の本文・メール・利用者IDを書かない");
        Check((await h.Db(d => d.Audits.AsNoTracking().CountAsync(x => x.Action == EventEntryService.AnswersAction))) == 0, "本人の回答更新の監査（EventAnswersUpdated）は書かない（代理の行だけ）");
        Check((await h.Db(d => d.EventParticipantStates.AsNoTracking().CountAsync())) == 0 && await Owner(h, Sl(E1, "s1", "gt")) == sa.Id, "参加状態・枠は変えない");
        await NoLeak(h, "全体管理者の代理の回答更新", r1, sa, admin);
        var inbox = await h.Db(d => d.Messages.AsNoTracking().Where(m => m.UserId == sa.Id).ToListAsync());
        Check(inbox.Count == 1 && inbox[0].Title == "「合成の代理回答 " + E1 + "」の設問への回答が、管理者（合成 全体管理者）により更新されました" && inbox[0].Body == inbox[0].Title && !inbox[0].Body.Contains(Secret) && !inbox[0].Body.Contains(ReasonSentinel) && !inbox[0].Body.Contains('@'),
            "代理の回答更新は本人の受信箱へ1通（イベント名・変更者の表示名だけ。回答の値・理由・メールを載せない）");
        Check((await h.Db(d => d.Messages.AsNoTracking().CountAsync(m => m.UserId != sa.Id))) == 0, "受信箱に載るのは対象者だけ（管理者・他の人へは出ない）");

        // ---- メール文面（代理の回答更新の分岐・変更者名・理由と値が出ない） -------------------------------------------------------------
        var mail1 = BusinessMailComposer.Compose(mails[0].Id, mails[0].Kind, p1!);
        Check(mail1.Subject == "【SEM】管理者があなたの回答を更新しました：合成の代理回答 " + E1 && mail1.Recipient == Email(sa), "件名は代理の回答更新用・宛先は本人");
        Check(mail1.TextBody.Contains("合成 全体管理者 さん（管理者）が、あなたの代わりに設問への回答を更新しました。") && mail1.TextBody.Contains("種類：代理による回答の更新") && mail1.TextBody.Contains("イベント：合成の代理回答 " + E1) &&
              mail1.TextBody.Contains("操作日時：2026年10月26日（") && mail1.TextBody.Contains("回答の内容は SEM のイベントページで確認できます。") && mail1.TextBody.Contains("開催日時：2026年12月1日（"), "本文は変更者の表示名・種別・操作日時・イベントを示す");
        Check(!mail1.TextBody.Contains(ReasonSentinel) && !mail1.TextBody.Contains("理由") && !mail1.TextBody.Contains(Secret) && !mail1.TextBody.Contains("NO") && !mail1.TextBody.Contains("合成の設問") && !mail1.TextBody.Contains("http") && !mail1.TextBody.Contains('@') && !mail1.TextBody.Contains("対象アルファ"),
            "本文へ理由・回答の値・設問・URL・メール・本人名を出さない（QPROXY2：理由を出すのは代理登録と解除だけ。回答更新は従来どおり）");
        bool Throws(Func<object> f) { try { f(); return false; } catch (ArgumentException) { return true; } }
        Check(Throws(() => BusinessMailComposer.Compose("x", "Answers", p1! with { Op = null, By = null })) && Throws(() => BusinessMailComposer.Compose("x", "Register", p1!)) && Throws(() => BusinessMailComposer.Compose("x", "Release", p1! with { Op = "ProxyRegister" })),
            "Kind と代理の印の組が合わない（Answers＋印なし・Register＋ProxyAnswers・Release＋ProxyRegister）は文面を作らない（誤った文面を送らない）");
        Check(BusinessMailComposer.Compose("x", "Register", p1! with { Op = "ProxyRegister" }).Subject.StartsWith("【SEM】管理者があなたの演奏登録を行いました") && BusinessMailComposer.Compose("x", "Register", p1! with { Op = null, By = null }).Subject.StartsWith("【SEM】演奏登録を受け付けました"),
            "代理登録・本人の登録の文面は従来どおり");
        Check(!BusinessMailComposer.Compose("x", "Answers", p1! with { On = null }).TextBody.Contains("操作日時"), "操作時刻が無ければ操作日時の欄を出さない");

        // ---- 冪等：同じ操作番号の再送・別内容の同キー -----------------------------------------------------------------------------------
        var s1 = await AnswerChecks.AState(h);
        var replay = await PAns(a, E1, sa, Phase, body1, op1);
        Check(replay.Code == 200 && replay.Json().GetProperty("changed").GetInt32() == 2 && s1 == await AnswerChecks.AState(h) && (await Mails(h)).Count == 1, "同じ操作番号・同じ内容の再送は元の結果（expectedAt が古くても再実行しない・通知は1通のまま）");
        Check(Code(await PAns(a, E1, sa, Phase, A((Q("q1"), "YES", Old), (Q("q2"), Secret, "")), op1)) == "operationId", "同じ操作番号で別の値は409 operationId");
        Check(Code(await PAns(a, E1, sa, Phase, A((Q("q1"), "NO", nowStamp), (Q("q2"), Secret, "")), op1)) == "operationId", "同じ操作番号で別の expectedAt は409 operationId");
        Check(Code(await PAns(a, E1, sb, Phase, body1, op1)) == "operationId", "同じ操作番号で別の対象者は409 operationId");
        Check(Code(await PAns(a, E1, sa, Phase, body1, op1, "別の理由")) == "operationId", "同じ操作番号で別の理由は409 operationId");
        Check(Code(await PAns(a, E1, sa, "c1", body1, op1)) == "operationId" && s1 == await AnswerChecks.AState(h), "同じ操作番号で別のフェーズは409 operationId・何も書かない");
        // 本人用 /answers と pra: は衝突しない（同じ操作番号でも別キー）。本人の回答更新は通知を積まない（既存の挙動）
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var selfR = await AnswerOnlyChecks.Ans(ca, E1, Phase, new() { [Q("q4")] = "YES" }, op: op1);
        Check(selfR.Code == 200 && (await Ops(h)).Count(x => x.Id.StartsWith("ans:", StringComparison.Ordinal)) == 1 && (await Mails(h)).Count == 1 && (await Audits(h)).Count(x => x.Action == EventEntryService.AnswersAction) == 1,
            "本人の /answers と同じ操作番号でも代理は別キー（ans:／pra:）。本人の回答更新は従来どおり通知を積まず、監査は EventAnswersUpdated");

        // ---- expectedAt の照合：1つでも違えば全体を拒否（何も保存しない） ---------------------------------------------------------------
        var q1At = await At(h, sa, Q("q1")); var q4At = await At(h, sa, Q("q4"));
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var e0 = await AnswerChecks.AState(h);
        var stale = await PAns(a, E1, sa, Phase, A((Q("q1"), "YES", q1At), (Q("q4"), "NO", Old)));
        Check(stale.Code == 409 && Code(stale) == "answerChanged" && J(QIds(stale)) == Q("q4") && stale.Json().GetProperty("error").GetString() == "本人または別の管理者が先に回答を更新しています。" && e0 == await AnswerChecks.AState(h),
            "1つの設問だけ expectedAt が古い（本人が先に更新）→ 409 answerChanged（該当設問ID）で、合っている設問も含め何も保存しない（通知・監査・操作記録なし）");
        Check(!stale.Body.Contains("YES") && !stale.Body.Contains(Secret) && !stale.Body.Contains(sa.Id), "answerChanged の応答へ回答の値・利用者IDを出さない");
        var emptyForExisting = await PAns(a, E1, sa, Phase, A((Q("q4"), "NO", "")));
        var setForMissing = await PAns(a, E1, sb, Phase, A((Q("q2"), "x", Old)));
        Check(Code(emptyForExisting) == "answerChanged" && Code(setForMissing) == "answerChanged" && e0 == await AnswerChecks.AState(h), "行があるのに空の expectedAt・行が無いのに時刻つきの expectedAt も不一致（全体を拒否）");
        var allStale = await PAns(a, E1, sa, Phase, A((Q("q1"), "YES", Old), (Q("q4"), "NO", Old)));
        Check(Code(allStale) == "answerChanged" && J(QIds(allStale)) == J(Q("q1"), Q("q4")), "不一致の設問IDを全て返す");
        var fixedR = await PAns(a, E1, sa, Phase, A((Q("q1"), "YES", q1At), (Q("q4"), "NO", q4At)));
        Check(fixedR.Code == 200 && fixedR.Json().GetProperty("changed").GetInt32() == 2 && (await Row(h, sa, Q("q4")))!.Value == "NO" && (await Mails(h)).Count == 2, "最新の expectedAt で送り直せば成功する");
        Check((await Audits(h)).Count(x => x.Action == EventEntryService.ProxyAnswersAction) == 2 && (await Audits(h)).Any(x => x.Action == EventEntryService.ProxyAnswersAction && x.Detail == "代理更新：対象＝合成 対象アルファ；理由＝" + ReasonSentinel + "；合成の設問 q1：NO→YES；合成の設問 q4：YES→NO"), "監査：YES/NOの前後");

        // ---- 値の変化なし・消去 -----------------------------------------------------------------------------------------------------------
        var nc0 = await AnswerChecks.AState(h);
        var same = await PAns(a, E1, sa, Phase, A((Q("q4"), "NO", await At(h, sa, Q("q4")))));
        Check(same.Code == 200 && same.Json().GetProperty("changed").GetInt32() == 0 && (await Mails(h)).Count == 2 && (await Audits(h)).Count(x => x.Action == EventEntryService.ProxyAnswersAction) == 2 && (await Ops(h)).Count(x => x.Id.StartsWith("pra:")) == 3,
            "値が変わらない要求は changed=0・通知も監査も書かない（操作記録だけ。本人の回答更新と同じ）");
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var clear = await PAns(m, E1, sa, Phase, A((Q("q2"), "", await At(h, sa, Q("q2"))), (Q("q4"), "", await At(h, sa, Q("q4")))));
        Check(clear.Code == 200 && clear.Json().GetProperty("changed").GetInt32() == 2 && (await Row(h, sa, Q("q2")))!.Value is null && (await Row(h, sa, Q("q4")))!.Value is null, "担当管理者の代理更新：空文字は消去（行は残り値は NULL）");
        var clearAudit = (await Audits(h)).Single(x => x.Action == EventEntryService.ProxyAnswersAction && x.ActorId == mgr.Id);
        Check(clearAudit.Detail == "代理更新：対象＝合成 対象アルファ；理由＝" + ReasonSentinel + "；合成の設問 q2（自由記述）：更新；合成の設問 q4：NO→未回答",
            "消去の監査：自由記述は「更新」・YES/NOは「→未回答」。担当管理者が Actor");
        Check((await Mails(h)).Count == 3 && (await Mails(h)).Count(x => Open(h, x)!.By == "合成 担当管理者") == 1, "担当管理者の操作は変更者名＝担当管理者で1通");
        Check(Code(await PAns(a, E1, sa, Phase, A((Q("q1"), "", await At(h, sa, Q("q1")))))) == "answers", "必須の設問の消去は400 answers（通常規則を回避しない）");

        // ---- 回答の規則・参加者・権限の範囲を回避させない ------------------------------------------------------------------------------------
        var rl0 = await AnswerChecks.AState(h);
        Check(Code(await PAns(a, E1, sa, Phase, A(("pa1:nosuch", "x", "")))) == "answers", "未知の設問IDは400 answers");
        Check(Code(await PAns(a, E1, sa, Phase, A((Q("q3"), "x", "")))) == "answers", "使用停止の設問は400 answers");
        Check(Code(await PAns(a, E1, sa, Phase, A((Q("q4"), "MAYBE", await At(h, sa, Q("q4")))))) == "answers", "YES/NO以外は400 answers");
        Check(Code(await PAns(a, E1, sd, Phase, A((Q("q2"), "x", "")))) == "answers", "必須の設問が未回答の対象者は、他の設問だけの更新も400 answers（保存済みで補えない）");
        var np = await PAns(a, E1, sc, Phase, A((Q("q1"), "YES", "")));
        Check(np.Code == 409 && Code(np) == "notParticipant" && np.Json().GetProperty("error").GetString()!.Contains("参加登録のない参加者"), "非参加者は409 notParticipant");
        Check(rl0 == await AnswerChecks.AState(h), "規則違反では何も書かない");
        Check((await PAns(m, E2, sa, Phase, ok)).Code == 404 && rl0 == await AnswerChecks.AState(h), "担当権限は他イベントへ波及しない（担当外は404）");
        var spec = await PAns(a, E1, sb, Phase, A((Q("q1"), "NO", await At(h, sb, Q("q1")))));
        Check(spec.Code == 200 && spec.Json().GetProperty("changed").GetInt32() == 1 && (await Row(h, sb, Q("q1")))!.Value == "NO", "観覧者（参加者）の回答も代理で更新できる");
        Check(!await h.Db(d => d.EventSpectators.AnyAsync(x => x.UserId == sa.Id)) && await h.Db(d => d.EventSpectators.AnyAsync(x => x.UserId == sb.Id)), "観覧・枠の状態は変えない");
        // 受付期間外：Custom 中のみ（本人と同じ。上限0の Custom は回答の更新が可＝本人と同じ）
        foreach (var (phase, label) in new[] { ("view", "閲覧フェーズ"), ("hidden", "非表示フェーズ") })
        {
            await Activate(h, E1, phase);
            var before = await AnswerChecks.AState(h);
            var closed = await PAns(a, E1, sa, phase, A((Q("q4"), "YES", await At(h, sa, Q("q4")))));
            Check(closed.Code == 409 && Code(closed) == "phaseClosed" && before == await AnswerChecks.AState(h), "受付期間外（" + label + "）は管理者でも409 phaseClosed・何も書かない");
        }
        await Activate(h, E1, "c0");
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        Check((await PAns(a, E1, sa, "c0", A((Q("q4"), "YES", await At(h, sa, Q("q4")))))).Code == 200 && (await AnswerOnlyChecks.Ans(ca, E1, "c0", new() { [Q("q4")] = "NO" })).Code == 200, "上限0の Custom フェーズでも回答の更新は本人と同じく可");
        await Activate(h, E1, Phase);
        var pc = await PAns(a, E1, sa, "c1", A((Q("q4"), "YES", await At(h, sa, Q("q4")))));
        Check(pc.Code == 409 && Code(pc) == "phaseChanged" && pc.Json().GetProperty("currentPhaseId").GetString() == cuPhase, "画面のフェーズが現在と違えば409 phaseChanged（現在のフェーズIDを返す）");

        // ---- 通知の強制：積めなければ全体を巻き戻して 409 notifyUnavailable ------------------------------------------------------
        var snap = await AnswerChecks.AState(h);
        var nu = await PAns(a, E1, ctrl, Phase, A((Q("q1"), "NO", await At(h, ctrl, Q("q1"))), (Q("q2"), Secret, "")));
        Check(nu.Code == 409 && Code(nu) == "notifyUnavailable" && nu.Json().GetProperty("error").GetString() == "本人へ通知できないため、変更しませんでした。" && snap == await AnswerChecks.AState(h) && (await Row(h, ctrl, Q("q1")))!.Value == "YES",
            "保存メールが通知に使えない対象者は409 notifyUnavailable・回答／操作記録／監査／通知を何も残さない");
        Check(!nu.Body.Contains("example.invalid") && !nu.Body.Contains(ctrl.Id), "notifyUnavailable の応答へメール・利用者IDを出さない");
        var nuSame = await PAns(a, E1, ctrl, Phase, A((Q("q1"), "YES", await At(h, ctrl, Q("q1")))));
        Check(nuSame.Code == 200 && nuSame.Json().GetProperty("changed").GetInt32() == 0 && (await Row(h, ctrl, Q("q1")))!.Value == "YES", "値が変わらない要求は通知が不要なので積めなくても成功（changed=0。本人の回答は変わらない）");
        snap = await AnswerChecks.AState(h);
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        Check((await Row(h, sa, Q("q4")))!.Value == "NO", "（前提）本人が c0 で NO にした値が残る");
        var change = A((Q("q4"), "YES", await At(h, sa, Q("q4"))));
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_pa_notice BEFORE INSERT ON BusinessNotifications BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var f1 = await PAns(a, E1, sa, Phase, change);
        Check(f1.Code == 500 && !f1.Body.Contains("forced") && snap == await AnswerChecks.AState(h), "通知の書込みが失敗すれば代理の回答更新も全体が巻き戻る（500・何も残らない）");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_pa_notice;"));
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_pa_audit BEFORE INSERT ON Audits WHEN NEW.Action = 'EventAnswersUpdatedByProxy' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var f2 = await PAns(a, E1, sa, Phase, change);
        Check(f2.Code == 500 && snap == await AnswerChecks.AState(h), "監査の書込みが失敗しても全体が巻き戻る（通知だけが残らない）");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_pa_audit;"));
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_pa_answer BEFORE UPDATE ON EventQuestionAnswers BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var f3 = await PAns(a, E1, sa, Phase, change);
        Check(f3.Code == 500 && snap == await AnswerChecks.AState(h), "回答の書込みが失敗しても全体が巻き戻る");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_pa_answer;"));
        Check((await PAns(a, E1, sa, Phase, change)).Code == 200, "（後始末）失敗の原因を除けば更新できる");

        // ---- 表示名・設問名の整形（制御文字・長い名前） ------------------------------------------------------------------------------
        var longAdmin = await h.SeedUser("palong", "合成\u0001‮" + new string('長', 60) + "\n管理者", admin: true);
        await h.Db(async d => { (await d.Users.SingleAsync(x => x.Id == sb.Id)).DisplayName = "対象\n制御\u0001名" + new string('い', 60); await d.SaveChangesAsync(); });
        var (lc, _) = await h.Login(longAdmin); await lc.Csrf();
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        Check((await PAns(lc, E1, sb, Phase, A((Q("q5"), Secret, ""), (Q("q1"), "YES", await At(h, sb, Q("q1")))))).Code == 200, "（前提）長い・制御文字を含む表示名・設問名でも更新できる");
        var lp = Open(h, (await Mails(h)).Single(x => x.UserId == sb.Id && Open(h, x)!.By!.StartsWith("合成")  && x.CreatedAt == ProfileQrService.Format(h.Clock.GetUtcNow())))!;
        var ld = (await Audits(h)).Single(x => x.Action == EventEntryService.ProxyAnswersAction && x.ActorId == longAdmin.Id).Detail!;
        Check(lp.By!.Length <= 41 && !lp.By.Any(char.IsControl) && !ld.Any(char.IsControl) && ld.Length <= 1000 && ld.Contains("対象＝対象制御名") && ld.Contains("；長い設問" + new string('長', 36)) && ld.Contains("（自由記述）：更新") && !ld.Contains(Secret),
            "変更者名・対象者名・設問名は制御文字を除き40字までに整形され、自由記述の本文は書かない");
        await h.Db(async d => { (await d.Users.SingleAsync(x => x.Id == sb.Id)).DisplayName = "合成 対象ブラボー"; await d.SaveChangesAsync(); });

        // ---- 本人との同時更新：本人が先なら代理は answerChanged（本人の値を上書きしない）、代理が先なら本人の更新が後勝ち ------------------------------
        for (var k = 1; k <= 6; k++)
        {
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            await SetAnswer(h, sa, Q("q4"), null, ProfileQrService.Format(h.Clock.GetUtcNow())); // 未回答から始め、代理・本人のどちらが先でも値が変わるようにする
            var seen = await At(h, sa, Q("q4"));
            h.Clock.Advance(TimeSpan.FromMilliseconds(5));
            var mailsBefore = (await Mails(h)).Count;
            var proxyValue = k % 2 == 0 ? "YES" : "NO"; var selfValue = proxyValue == "YES" ? "NO" : "YES";
            var results = await Task.WhenAll(PAns(a, E1, sa, Phase, A((Q("q4"), proxyValue, seen))), AnswerOnlyChecks.Ans(ca, E1, Phase, new() { [Q("q4")] = selfValue }));
            var (px, self) = (results[0], results[1]);
            Check(self.Code == 200, $"同時更新（{k}回目）：本人の回答更新は常に成功する");
            var final = (await Row(h, sa, Q("q4")))!.Value;
            var proxyWon = px.Code == 200;
            Check(proxyWon ? final == selfValue && (await Mails(h)).Count == mailsBefore + 1 : px.Code == 409 && Code(px) == "answerChanged" && final == selfValue && (await Mails(h)).Count == mailsBefore,
                $"同時更新（{k}回目）：代理が先なら本人の後勝ち（通知1通）、本人が先なら代理は answerChanged で何も保存しない（本人の値を上書きしない・通知なし）");
        }
        // 同じ時刻に本人が先に更新した場合も、本人の UpdatedAt（ミリ秒）が変われば検出できる
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var seen2 = await At(h, sa, Q("q4"));
        h.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Check((await AnswerOnlyChecks.Ans(ca, E1, Phase, new() { [Q("q4")] = "YES" })).Code == 200 && Code(await PAns(a, E1, sa, Phase, A((Q("q4"), "NO", seen2)))) == "answerChanged" && (await Row(h, sa, Q("q4")))!.Value == "YES",
            "管理者が読んだ後に本人が更新すると、代理の更新は answerChanged（本人の値を保持）");
        var dup = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => PAns(a, E1, sa, Phase, A((Q("q4"), "NO", "2099-01-01T00:00:00.000Z")), "22222222-2222-2222-2222-222222222222")));
        Check(dup.All(x => x.Code == 409 && Code(x) == "answerChanged"), "（前提）照合に失敗した要求は記録されない（全件拒否と同じ）");
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var mailsBeforeDup = (await Mails(h)).Count; var opsBeforeDup = (await Ops(h)).Count;
        var cur = await At(h, sa, Q("q4"));
        var dup2 = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => PAns(a, E1, sa, Phase, A((Q("q4"), "NO", cur)), "33333333-3333-3333-3333-333333333333")));
        Check(dup2.All(x => x.Code == 200 && x.Json().GetProperty("changed").GetInt32() == 1) && (await Mails(h)).Count == mailsBeforeDup + 1 && (await Ops(h)).Count == opsBeforeDup + 1, "同じ操作番号の同時再送でも通知は1通・操作記録は1件（再送は元の結果）");

        // ---- 本人への表示（設計書 3.3・PR⑤）：詳細の読取へ proxyChanges（種別・日時・変更者の表示名）だけを足す ---------------------------------------
        {
            string[] Changes(Resp r) => r.Json().GetProperty("proxyChanges").EnumerateArray().Select(x => Keys(x) + "|" + x.GetProperty("kind").GetString() + "|" + x.GetProperty("byName").GetString()).ToArray();
            var own = await ca.Get($"/api/ui/events/{E1}");
            var seen = Changes(own);
            Check(own.Code == 200 && seen.Length is >= 1 and <= 3 && seen.All(x => x == "at,byName,kind|answers|合成 全体管理者"), "本人の詳細に proxyChanges（最大3件・種別・日時・変更者の表示名だけ）が出る");
            Check(!own.Body.Contains(ReasonSentinel) && !own.Body.Contains(admin.Id) && !own.Body.Contains(Secret) && !own.Body.Contains("example.invalid"), "proxyChanges に理由・変更者のID・回答値・メールを含めない");
            var proxyOps = (await Ops(h)).Where(x => x.SubjectId == sa.Id && x.EventId == E1 && x.ActorId != sa.Id && x.Kind == "Answers").Count();
            Check(proxyOps >= seen.Length, "（前提）代理の操作記録から派生している");
            var da = await a.Get($"/api/ui/events/{E1}"); var dm = await m.Get($"/api/ui/events/{E1}"); var db2 = await g.Get($"/api/ui/events/{E1}");
            Check(da.Json().GetProperty("proxyChanges").GetArrayLength() == 0 && dm.Json().GetProperty("proxyChanges").GetArrayLength() == 0 && db2.Json().GetProperty("proxyChanges").GetArrayLength() == 0,
                "操作した管理者・担当管理者・別の利用者の詳細には、本人でない限り proxyChanges が出ない（本人の操作は対象外）");
            // 値が変わらなかった代理の回答更新は表示しない（操作記録だけが残る）
            var before = Changes(await ca.Get($"/api/ui/events/{E1}")).Length;
            var curAt = await At(h, sa, Q("q4")); var cv = (await Row(h, sa, Q("q4")))!.Value!;
            Check((await PAns(a, E1, sa, Phase, A((Q("q4"), cv, curAt)))).Json().GetProperty("changed").GetInt32() == 0 && Changes(await ca.Get($"/api/ui/events/{E1}")).Length == before, "値が変わらなかった代理の回答更新は proxyChanges に出さない");
            // 本人の操作（Actor＝Subject）は出ない
            Check((await AnswerOnlyChecks.Ans(ca, E1, Phase, new() { [Q("q4")] = cv == "YES" ? "NO" : "YES" })).Code == 200 && Changes(await ca.Get($"/api/ui/events/{E1}")).Length == before, "本人自身の操作は proxyChanges に出ない");
        }

        // ---- 流量：ユーザー別（429）・窓内の上限 ---------------------------------------------------------------------------------------
        options.ProxyAnswersUserPermitLimit = 2;
        var th = await h.SeedUser("pathr", admin: true); var (tc, _) = await h.Login(th); await tc.Csrf();
        var t1 = await PAns(tc, E1, sa, Phase, A((Q("q4"), "NO", "x"))); var t2 = await PAns(tc, E1, sa, Phase, A((Q("q4"), "NO", "x"))); var t3 = await PAns(tc, E1, sa, Phase, A((Q("q4"), "NO", "x")));
        Check(t1.Code == 409 && t2.Code == 409 && t3.Code == 429 && NoStore(t3), "ユーザー別の流量制限は超過で429");
        options.ProxyAnswersUserPermitLimit = 1_000_000;

        // ---- 最後に：個人情報の漏えい検査（全体） ---------------------------------------------------------------------------------------
        var logs = string.Join("\n", h.Logs.Text.Split('\n').Where(l => !l.Contains("/test/login/", StringComparison.Ordinal))); // 検査専用のログイン準備（URLに利用者IDを含む）は製品の経路ではない
        foreach (var needle in new[] { ReasonSentinel, Secret, "example.invalid", "対象アルファ", "合成 全体管理者", sa.Id, admin.Id })
            Check(!logs.Contains(needle), "ログへ個人情報・理由・回答・利用者IDを出さない " + needle[..Math.Min(8, needle.Length)]);
        var opsDump = JsonSerializer.Serialize((await Ops(h)).Select(x => new { x.Id, x.ResultJson, x.RequestHash }));
        Check(!opsDump.Contains(Secret) && !opsDump.Contains(ReasonSentinel), "操作記録の結果・ハッシュへ回答の値・理由を平文で出さない（理由は Reason 列だけ）");
    }

    static async Task<string?> Owner(Harness h, string slot) => await h.Db(async d => (await d.SongParts.AsNoTracking().SingleAsync(x => x.Id == slot)).AssignedUserId);

    // 通知の保存列・監査・操作記録・応答・ログへ、メール・名前・理由・回答が平文で出ないこと（理由は監査Detail（サーバー組立・100字）と操作記録のReason列だけ）。
    static async Task NoLeak(Harness h, string label, Resp response, Seed subject, Seed actor)
    {
        var dump = await h.Db(async d => JsonSerializer.Serialize(new object[]
        {
            (await d.BusinessNotifications.AsNoTracking().ToListAsync()).Select(x => new { x.Id, x.EventId, x.UserId, x.Kind, x.CreatedAt, x.Status, x.Error, Payload = x.ProtectedPayload }),
            (await d.Audits.AsNoTracking().ToListAsync()).Select(x => new { x.Id, x.ActorId, x.Action, x.EntityId, x.Detail }),
            await d.RegistrationOperations.AsNoTracking().Select(x => new { x.Id, x.ResultJson, x.RequestHash }).ToListAsync()
        }));
        Check(!dump.Contains("example.invalid") && !dump.Contains(Email(subject)) && !dump.Contains(Secret), label + ": 通知の保存列・監査・操作記録へメール・自由記述の回答を平文で出さない");
        var notices = await h.Db(async d => JsonSerializer.Serialize((await d.BusinessNotifications.AsNoTracking().ToListAsync()).Select(x => new { x.Id, x.Kind, x.Status, x.Error, x.ProtectedPayload })));
        Check(!notices.Contains(ReasonSentinel) && !notices.Contains("合成 全体管理者") && !notices.Contains("対象アルファ"), label + ": 通知の保存列（暗号化payload）へ理由・変更者名・本人名を平文で出さない");
        Check(!response.Body.Contains("example.invalid") && !response.Body.Contains(ReasonSentinel) && !response.Body.Contains(Secret) && !response.Body.Contains("対象アルファ") && !response.Body.Contains("合成 全体管理者") && !response.Body.Contains(actor.Id),
            label + ": 応答へメール・理由・回答・名前・操作者IDを出さない");
        foreach (var needle in new[] { "example.invalid", ReasonSentinel, Secret, "対象アルファ", "合成 全体管理者" }) Check(!h.Logs.Text.Contains(needle), label + ": ログへ個人情報・理由・回答を出さない " + needle[..Math.Min(8, needle.Length)]);
    }
}
