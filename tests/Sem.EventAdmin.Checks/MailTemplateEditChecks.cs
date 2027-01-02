using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// メール文面API（GET/POST /api/ui/admin/mail-templates…。T30 ③-3。サーバーのみ・UI未接続）の検査。
/// 実HTTP経路・合成DB・偽の時計。全テーブルの指紋で、変更された表を特定する。実SMTP・実DBには触れない。
/// </summary>
static class MailTemplateEditChecks
{
    const string Root = "/api/ui/admin/mail-templates", Common = Root + "/common";
    const string Kind = "event.opening";
    const string Subject = "【{{service_name}}】開催のお知らせ：{{event_title}}";
    const string BodyText = "SENTINEL-MT-本文\n{{event_title}} が {{at_when}} に始まります。";
    static string Url(string kind) => Root + "/" + kind;

    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static long Ver(Resp r) => r.Json().GetProperty("version").GetInt64();
    static string[] Errors(Resp r) => r.Json().TryGetProperty("errors", out var e) ? e.EnumerateArray().Select(x => x.GetString()!).ToArray() : [];
    static Dictionary<string, object?> Save(long expected, string subject, string body, string? op = null) =>
        new() { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["expectedVersion"] = expected, ["subject"] = subject, ["body"] = body };
    static Dictionary<string, object?> Reset(long expected, string? op = null) => new() { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["expectedVersion"] = expected };
    static Dictionary<string, object?> Com(long expected, string name, string signature, string? op = null) =>
        new() { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["expectedVersion"] = expected, ["serviceName"] = name, ["signature"] = signature };

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunLimitsAsync();
        await RunReauthAsync();
        await RunReauthLockAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "mt-admin"); var admin2 = await RoleChecks.Admin(h, "mt-admin2");
        var general = await h.SeedUser("mt-general"); var manager = await h.SeedUser("mt-manager");
        var anon = h.NewClient();
        var (ca, _) = await h.Login(admin); var (cb, _) = await h.Login(admin2); var (cg, _) = await h.Login(general); var (cm, _) = await h.Login(manager);
        var presets = (await ca.Get("/api/ui/event-creation/editor")).Json();
        var created = await ca.Post("/api/ui/events", new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "文面検査イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        Check(created.Code == 200, "（前提）イベントの作成");
        var eventId = created.Json().GetProperty("id").GetString()!;
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = eventId, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });

        // ---- 認可：権限なしは何も書かず、入力検査の結果（400）も返さない ----------------------------------------------------------------
        var snapshot = await RoleChecks.All(h);
        Check((await anon.Get(Root)).Code == 401 && (await anon.Get(Url(Kind))).Code == 401 && (await anon.Post(Url(Kind), Save(0, Subject, BodyText))).Code == 401 && (await anon.Post(Common, Com(0, "名", ""))).Code == 401, "未認証は401");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{admin.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            limited.ResetCsrf();
            Check((await limited.Get(Root)).Code == 403 && (await limited.Post(Url(Kind), Save(0, Subject, BodyText))).Code == 403, $"限定Cookie（{scheme}）は403");
        }
        foreach (var (who, c) in new[] { ("一般", cg), ("担当管理者", cm) })
        {
            Check((await c.Get(Root)).Code == 403 && (await c.Get(Url(Kind))).Code == 403 && (await c.Get(Url("unknown.kind"))).Code == 403, $"{who}は読取が403（種類IDの存否も教えない）");
            Check((await c.Post(Url(Kind), Save(0, Subject, BodyText))).Code == 403 && (await c.Post(Url(Kind), new { bad = 1 })).Code == 403 && (await c.Send(HttpMethod.Post, Url(Kind), "{}")).Code == 403
                && (await c.Post(Url(Kind) + "/reset", Reset(0))).Code == 403 && (await c.Post(Common, Com(0, "名", ""))).Code == 403 && (await c.Post(Url("unknown.kind"), Save(0, Subject, BodyText))).Code == 403, $"{who}は保存・既定へ戻す・共通項目が403（壊れた本文・未知の種類でも400／404にしない）");
        }
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では何も書かない");

        // ---- 一覧・取得：行なしは既定 -------------------------------------------------------------------------------------------------
        var list = await ca.Get(Root);
        var items = list.Json().GetProperty("items").EnumerateArray().ToArray();
        Check(list.Code == 200 && items.Length == 30 && items.All(i => !i.GetProperty("customized").GetBoolean() && i.GetProperty("version").GetInt64() == 0 && i.GetProperty("updatedAt").ValueKind == JsonValueKind.Null && i.GetProperty("valid").GetBoolean()), "一覧は31種・行なしは customized:false・版0・updatedAt:null・valid:true");
        Check(items.Select(i => i.GetProperty("kindId").GetString()).SequenceEqual(MailTemplateCatalog.Editable.Select(d => d.Id)) && items.All(i => i.GetProperty("label").GetString()!.Length > 0 && i.GetProperty("group").GetString() == MailTemplateLabels.GroupOf(i.GetProperty("kindId").GetString()!)), "一覧の並びはカタログ順・日本語名とgroupつき");
        Check(items.All(i => i.GetProperty("timing").GetString()!.Length > 0 && i.GetProperty("audience").GetString() == MailTemplateLabels.AudienceOf(i.GetProperty("kindId").GetString()!)) && items.Count(i => i.GetProperty("audience").GetString() == "admin") == 3 && items.Count(i => i.GetProperty("audience").GetString() == "user") == 27, "一覧は種類ごとに送信されるタイミングと向け先（管理者向け3・ユーザー向け27）を持つ");
        var common0 = list.Json().GetProperty("common");
        Check(common0.GetProperty("serviceName").GetString() == "SEM" && common0.GetProperty("signature").GetString() == "" && common0.GetProperty("version").GetInt64() == 0, "共通項目は行なしで SEM・署名なし・版0");
        var def = MailTemplateCatalog.Find(Kind)!;
        var g0 = await ca.Get(Url(Kind));
        Check(g0.Code == 200 && g0.Json().GetProperty("subject").GetString() == def.DefaultSubject && g0.Json().GetProperty("body").GetString() == def.DefaultBody && g0.Json().GetProperty("fixedTrailer").GetString() == def.FixedTrailer
            && g0.Json().GetProperty("items").GetArrayLength() == def.Items.Count && g0.Json().GetProperty("limits").GetProperty("subject").GetInt32() == 120 && g0.Json().GetProperty("limits").GetProperty("body").GetInt32() == 4000, "取得（行なし）は既定の件名・本文・固定の一文・項目・上限");
        Check(!g0.Json().TryGetProperty("updatedBy", out _) && !g0.Body.Contains(admin.Id) && !g0.Body.Contains("@"), "取得の応答に利用者ID・メールアドレスを出さない");
        var notFound = new[] { "unknown.kind", "setup.guide", "recovery.emergency", "mailsettings.verify", "auth.passkey", "Event.Opening", "a%2Fb", "common2" };
        var nf = new List<Resp>();
        foreach (var k in notFound) nf.Add(await ca.Get(Url(k)));
        Check(nf.All(r => r.Code == 404) && nf.Select(r => r.Body).Distinct().Count() == 1, "未知・編集不可・形式違いの種類IDは404（同じ本文）");
        Check((await ca.Get(Root + "?x=1")).Code == 400 && (await ca.Get(Url(Kind) + "?x=1")).Code == 400, "GETのクエリ文字列は400");
        Check(g0.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase) && list.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "GETはno-store");

        // ---- 保存の検査：拒否では何も書かない ------------------------------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        async Task<Resp> Try(string subject, string body, long expected = 0, string kind = Kind) => await ca.Post(Url(kind), Save(expected, subject, body));
        var tooLongSubject = new string('あ', 121); var tooLongBody = new string('い', 4001);
        var bad = new (string Label, Resp R, int Status, string Expect, string? Cause)[]
        {
            ("件名が空", await Try("", BodyText), 400, "template", "subject-length"), ("件名121字", await Try(tooLongSubject, BodyText), 400, "template", "subject-length"),
            ("本文が空", await Try(Subject, ""), 400, "template", "body-length"), ("本文4001字", await Try(Subject, tooLongBody), 400, "template", "body-length"),
            ("件名に制御文字", await Try("件名\u0007{{event_title}}", BodyText), 400, "template", "subject-control-char"),
            ("必須項目の欠落", await Try("件名だけ", "本文だけ {{at_when}}"), 400, "template", "missing-required"),
            ("未知のプレースホルダ", await Try(Subject, BodyText + "{{nope}}"), 400, "template", "unknown-placeholder"),
            ("件名に使えない項目", await Try(Subject + "{{at_when}}", BodyText), 400, "template", "placeholder-not-allowed-in-subject"),
            ("書式の誤り", await Try(Subject, BodyText + "{{event_title"), 400, "template", "body-syntax"),
            ("URL http", await Try(Subject, BodyText + "\nhttp://example.invalid/"), 400, "template", "url-not-allowed"),
            ("URL https（件名）", await Try("https://example.invalid {{event_title}}", BodyText), 400, "template", "url-not-allowed"),
            ("URL 大文字", await Try(Subject, BodyText + "\nHTTPS://EXAMPLE.INVALID"), 400, "template", "url-not-allowed"),
            ("URL www.", await Try(Subject, BodyText + "\nwww.example.invalid"), 400, "template", "url-not-allowed"),
            ("URL javascript:", await Try(Subject, BodyText + "\njavascript:alert(1)"), 400, "template", "url-not-allowed"),
            ("URL 全角", await Try(Subject, BodyText + "\nｈｔｔｐｓ：／／example.invalid"), 400, "template", "url-not-allowed"),
            ("URL ゼロ幅文字の挿入", await Try(Subject, BodyText + "\nht\u200Btp://example.invalid"), 400, "template", "url-not-allowed"),
            ("URL スキーム相対でない //", await Try(Subject, BodyText + "\nftp://example.invalid"), 400, "template", "url-not-allowed"),
            ("URL mailto:", await Try(Subject, BodyText + "\nmailto:someone@example.invalid"), 400, "template", "url-not-allowed"),
            ("URL ホスト名とパス", await Try(Subject, BodyText + "\nexample.invalid/path"), 400, "template", "url-not-allowed"),
            ("余分な項目 credential", await ca.Send(HttpMethod.Post, Url(Kind), "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"subject\":\"s\",\"body\":\"b\",\"credential\":{}}"), 400, "body", null),
            ("余分な項目 trailer", await ca.Send(HttpMethod.Post, Url(Kind), "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"subject\":\"s\",\"body\":\"b\",\"trailer\":\"x\"}"), 400, "body", null),
            ("項目の欠落", await ca.Send(HttpMethod.Post, Url(Kind), "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"subject\":\"s\"}"), 400, "body", null),
            ("重複した項目", await ca.Send(HttpMethod.Post, Url(Kind), "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"subject\":\"s\",\"subject\":\"s\",\"body\":\"b\"}"), 400, "body", null),
            ("件名が文字列でない", await ca.Send(HttpMethod.Post, Url(Kind), "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"subject\":1,\"body\":\"b\"}"), 400, "body", null),
            ("孤立サロゲート", await ca.Send(HttpMethod.Post, Url(Kind), "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"subject\":\"\\ud800\",\"body\":\"b\"}"), 400, "body", null),
            ("本文がJSONでない", await ca.Send(HttpMethod.Post, Url(Kind), "{"), 400, "body", null),
            ("operationIdが不正", await ca.Post(Url(Kind), Save(0, Subject, BodyText, "not-a-guid")), 400, "operationId", null),
            ("expectedVersionが負", await ca.Post(Url(Kind), Save(-1, Subject, BodyText)), 400, "expectedVersion", null),
            ("expectedVersionが小数", await ca.Send(HttpMethod.Post, Url(Kind), "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0.5,\"subject\":\"s\",\"body\":\"b\"}"), 400, "expectedVersion", null),
            ("未知の種類", await Try(Subject, BodyText, 0, "unknown.kind"), 404, "", null), ("編集不可の種類", await Try(Subject, BodyText, 0, "setup.guide"), 404, "", null),
        };
        foreach (var (label, r, status, expect, cause) in bad)
            Check(r.Code == status && (status == 404 || Code(r) == expect) && (cause is null || Errors(r).Contains(cause)), $"保存の拒否：{label}（{status} {expect} {cause}）。実際：{r.Code} {r.Body}");
        Check(bad.Where(b => b.Status == 400).All(b => !b.R.Body.Contains("SENTINEL-MT") && !b.R.Body.Contains("example.invalid")), "拒否の応答へ入力を出さない");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "保存の拒否では何も書かない");
        var exact = await Try(new string('あ', 120 - "{{event_title}}".Length) + "{{event_title}}", "{{event_title}} {{at_when}}\n" + new string('い', 4000 - "{{event_title}} {{at_when}}\n".Length));
        Check(exact.Code == 200 && Ver(exact) == 1, "長さの上限ちょうど（件名120・本文4000）は保存できる。実際：" + exact.Code + " " + exact.Body);
        Check((await Try(Subject, BodyText, 1)).Code == 200, "（前提）版1から保存し直す");
        // 状態を揃える：以降は版2。
        // ---- 保存・取得・一覧・CRLF ---------------------------------------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var crlf = await Try(Subject, "SENTINEL-MT-本文\r\n{{event_title}} {{at_when}}\r\n2行目", 2);
        Check(crlf.Code == 200 && Ver(crlf) == 3 && crlf.Json().GetProperty("customized").GetBoolean() && !crlf.Json().GetProperty("replayed").GetBoolean() && crlf.Json().GetProperty("body").GetString() == "SENTINEL-MT-本文\n{{event_title}} {{at_when}}\n2行目",
            "保存で版+1・customized・CRLFはLFに正規化。実際：" + crlf.Body);
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits,MailTemplates", "UPDATEで変わる表はMailTemplatesとAuditsだけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        var row = await h.Db(d => d.MailTemplates.AsNoTracking().SingleAsync(x => x.KindId == Kind));
        Check(row.Version == 3 && row.UpdatedBy == admin.Id && row.UpdatedAt == h.Clock.GetUtcNow().ToUnixTimeSeconds() && row.BodyTemplate!.Contains('\n') && !row.BodyTemplate.Contains('\r'), "UpdatedBy・UpdatedAt・LFの保存");
        var gAfter = await ca.Get(Url(Kind));
        Check(gAfter.Json().GetProperty("subject").GetString() == Subject && Ver(gAfter) == 3 && gAfter.Json().GetProperty("customized").GetBoolean() && gAfter.Json().GetProperty("defaultSubject").GetString() == def.DefaultSubject, "取得は保存後の文面・版（既定も併記）");
        var listAfter = (await ca.Get(Root)).Json().GetProperty("items").EnumerateArray().Single(i => i.GetProperty("kindId").GetString() == Kind);
        Check(listAfter.GetProperty("customized").GetBoolean() && listAfter.GetProperty("version").GetInt64() == 3 && listAfter.GetProperty("updatedAt").ValueKind == JsonValueKind.Number, "一覧にも反映");
        var stored = await MailTemplateStoreSnapshot(h, Kind);
        Check(stored is { } s && s.Subject == Subject && s.Body.Contains("2行目"), "送信側の読み出し（MailTemplateStore）が保存直後の文面を返す（キャッシュなし）");

        // ---- 版：古い版・行なしでの1・既定に戻した後の古い版（ABA） ---------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var stale = await Try(Subject + "古", BodyText, 2);
        Check(stale.Code == 409 && Code(stale) == "version" && stale.Json().GetProperty("currentVersion").GetInt64() == 3 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "" && !stale.Body.Contains("古"), "古い版は409 version（currentVersion 3・何も書かない・入力を返さない）");
        Check((await Try("【{{service_name}}】開始：{{part_title}}", "{{event_title}} {{part_title}} {{at_when}}", 1, "event.start")).Code == 409 && (await Try(Subject, BodyText, 9)).Code == 409, "行なしで expectedVersion=1 は409／先の版も409");
        var reset = await ca.Post(Url(Kind) + "/reset", Reset(3));
        Check(reset.Code == 200 && Ver(reset) == 4 && !reset.Json().GetProperty("customized").GetBoolean() && reset.Json().GetProperty("subject").GetString() == def.DefaultSubject && reset.Json().GetProperty("body").GetString() == def.DefaultBody, "既定に戻す：版+1・customized:false・既定の文面");
        var rowAfterReset = await h.Db(d => d.MailTemplates.AsNoTracking().SingleAsync(x => x.KindId == Kind));
        Check(rowAfterReset.SubjectTemplate is null && rowAfterReset.BodyTemplate is null && rowAfterReset.Version == 4, "行は残り、件名・本文がNULL・版+1");
        Check(await MailTemplateStoreSnapshot(h, Kind) is null, "既定に戻すと送信側は既定文面（null）");
        var abaStale = await Try(Subject + "ABA", BodyText, 3);
        Check(abaStale.Code == 409 && Code(abaStale) == "version" && abaStale.Json().GetProperty("currentVersion").GetInt64() == 4, "既定に戻した後に古い版で保存すると409（ABAが起きない）");
        snapshot = await RoleChecks.All(h);
        var noop = await ca.Post(Url(Kind) + "/reset", Reset(4));
        Check(noop.Code == 200 && Ver(noop) == 4 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "既に既定なら何も書かず監査もしない（200）");
        Check((await ca.Post(Url(Kind) + "/reset", Reset(1))).Code == 409 && (await ca.Post(Url("event.start") + "/reset", Reset(0))).Code == 200 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "既定へ戻すも古い版は409・行なし（版0）は何も書かず200");
        Check((await ca.Post(Url("setup.guide") + "/reset", Reset(0))).Code == 404 && (await ca.Post(Url(Kind) + "/reset", new { operationId = Guid.NewGuid().ToString(), expectedVersion = 4, x = 1 })).Code == 400, "既定へ戻すの不正な種類は404・余分な項目は400");
        var saveAgain = await Try(Subject, BodyText, 4);
        Check(saveAgain.Code == 200 && Ver(saveAgain) == 5, "既定に戻した後に最新の版で保存できる");

        // ---- 冪等 ---------------------------------------------------------------------------------------------------------------------
        var op = Guid.NewGuid().ToString();
        var s1 = await ca.Post(Url("event.start"), Save(0, "【{{service_name}}】開始：{{part_title}}", "{{event_title}} {{part_title}} {{at_when}}", op));
        snapshot = await RoleChecks.All(h);
        var replay = await ca.Post(Url("event.start"), Save(0, "【{{service_name}}】開始：{{part_title}}", "{{event_title}} {{part_title}} {{at_when}}", op));
        Check(s1.Code == 200 && Ver(s1) == 1 && replay.Code == 200 && replay.Json().GetProperty("replayed").GetBoolean() && Ver(replay) == 1 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号・同じ内容の再送は200 replayed:true（版を進めず監査を増やさない）");
        var diff = await ca.Post(Url("event.start"), Save(0, "【{{service_name}}】別：{{part_title}}", "{{event_title}} {{part_title}} {{at_when}}", op));
        Check(diff.Code == 409 && Code(diff) == "operationId" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号で内容違いは409 operationId");
        var otherKind = await ca.Post(Url("event.preparation"), Save(0, "【{{service_name}}】準備：{{part_title}}", "{{event_title}} {{part_title}} {{at_when}}", op));
        Check(otherKind.Code == 409 && Code(otherKind) == "operationId", "同じ操作番号を別の種類に使うと409 operationId");
        var rop = Guid.NewGuid().ToString();
        var r1 = await ca.Post(Url("event.start") + "/reset", Reset(1, rop));
        var r2 = await ca.Post(Url("event.start") + "/reset", Reset(1, rop));
        Check(r1.Code == 200 && Ver(r1) == 2 && r2.Code == 200 && r2.Json().GetProperty("replayed").GetBoolean() && Ver(r2) == 2, "既定へ戻すの再送は200 replayed:true");
        var viaB = await cb.Post(Url("event.start"), Save(2, "【{{service_name}}】開始：{{part_title}}", "{{event_title}} {{part_title}} {{at_when}}", op));
        Check(viaB.Code == 200 && Ver(viaB) == 3, "操作番号は操作者ごとに独立（別の管理者が同じ番号を使っても衝突しない）");

        // ---- 並行：同じ期待版で20並列 → 成功1件 --------------------------------------------------------------------------------------
        var before = Ver(await ca.Get(Url("event.preparation")));
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? ca : cb).Post(Url("event.preparation"), Save(before, "【{{service_name}}】準備" + i + "：{{part_title}}", "{{event_title}} {{part_title}} {{at_when}} " + i))));
        var after = Ver(await ca.Get(Url("event.preparation")));
        Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 409 && Code(r) == "version") == 19 && after == before + 1, "20並列で成功1件・残り19件は409 version・版は+1だけ。実際：" + string.Join(",", results.Select(r => r.Code)));

        // ---- 共通項目 -----------------------------------------------------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var badCommon = new (string Label, Resp R, string Expect)[]
        {
            ("サービス名が空", await ca.Post(Common, Com(0, "  ", "")), "serviceName"), ("サービス名31字", await ca.Post(Common, Com(0, new string('あ', 31), "")), "serviceName"),
            ("サービス名に改行", await ca.Post(Common, Com(0, "名\n前", "")), "serviceName"), ("サービス名に {{", await ca.Post(Common, Com(0, "名{{x}}", "")), "serviceName"),
            ("サービス名にURL", await ca.Post(Common, Com(0, "www.example.invalid", "")), "serviceName"), ("署名201字", await ca.Post(Common, Com(0, "名前", new string('い', 201))), "signature"),
            ("署名に {{", await ca.Post(Common, Com(0, "名前", "{{service_name}}")), "signature"), ("署名に制御文字", await ca.Post(Common, Com(0, "名前", "署名\u0007")), "signature"),
            ("署名にURL", await ca.Post(Common, Com(0, "名前", "https://example.invalid")), "signature"),
            ("余分な項目", await ca.Send(HttpMethod.Post, Common, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":0,\"serviceName\":\"a\",\"signature\":\"\",\"x\":1}"), "body"),
        };
        foreach (var (label, r, expect) in badCommon) Check(r.Code == 400 && Code(r) == expect, $"共通項目の拒否：{label}。実際：{r.Code} {r.Body}");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "共通項目の拒否では何も書かない");
        var c1 = await ca.Post(Common, Com(0, "  合成サービス  ", "署名1行目\r\n署名2行目"));
        Check(c1.Code == 200 && c1.Json().GetProperty("serviceName").GetString() == "合成サービス" && c1.Json().GetProperty("signature").GetString() == "署名1行目\n署名2行目" && Ver(c1) == 1, "共通項目の保存（trim・LF正規化・版1）");
        Check((await ca.Post(Common, Com(0, "古い", ""))).Code == 409 && Code(await ca.Post(Common, Com(0, "古い", ""))) == "version", "共通項目の古い版は409 version");
        var commonStored = await h.Db(d => MailTemplateStore.CommonAsync(d, CancellationToken.None));
        Check(commonStored.ServiceName == "合成サービス" && commonStored.Signature == "署名1行目\n署名2行目", "送信側の読み出しが共通項目を返す");
        var cr = await ca.Post(Common + "/reset", Reset(1));
        Check(cr.Code == 200 && Ver(cr) == 2 && cr.Json().GetProperty("serviceName").GetString() == "SEM" && cr.Json().GetProperty("signature").GetString() == "", "共通項目を既定に戻す（行は残り版+1）");
        snapshot = await RoleChecks.All(h);
        Check((await ca.Post(Common + "/reset", Reset(2))).Code == 200 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "" && (await ca.Post(Common, Com(1, "ABA", ""))).Code == 409, "既に既定なら何も書かない・古い版は409（ABAなし）");

        // ---- 監査：種類・版・文字数・ハッシュだけ。文面の文字はどこにも出ない -----------------------------------------------------------------
        var audits = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.Id.StartsWith("mtp:")).ToListAsync());
        var actions = audits.GroupBy(a => a.Action).ToDictionary(g => g.Key, g => g.Count());
        Check(audits.All(a => a.EntityId.StartsWith("mail-template:") && a.Detail is { Length: > 0 and <= 1000 } && a.ActorId.Length > 0) && actions.GetValueOrDefault("MailTemplateUpdated") >= 5 && actions.GetValueOrDefault("MailTemplateReset") == 2
            && actions.GetValueOrDefault("MailTemplateSettingsUpdated") == 1 && actions.GetValueOrDefault("MailTemplateSettingsReset") == 1, "監査は保存・既定へ戻す・共通項目の各1件ずつ（再送・無変化・拒否は書かない）。実際：" + string.Join(",", actions.Select(x => x.Key + "=" + x.Value)));
        var everything = string.Join("\n", await h.Db(d => d.Audits.AsNoTracking().Select(a => a.Id + "|" + a.ActorId + "|" + a.Action + "|" + a.EntityId + "|" + a.Detail).ToListAsync()));
        Check(!everything.Contains("SENTINEL-MT") && !everything.Contains("開催のお知らせ") && !everything.Contains("合成サービス") && !everything.Contains("署名1行目") && !everything.Contains("2行目") && !everything.Contains("{{"), "Audits全体に件名・本文・署名・サービス名の文字がどこにも無い");
        var detail = audits.First(a => a.Action == "MailTemplateUpdated").Detail!;
        Check(detail.Contains("種類：") && detail.Contains("版 ") && detail.Contains("内容 ") && System.Text.RegularExpressions.Regex.IsMatch(detail, "内容 [0-9a-f]{12}$"), "Detail は種類・版・文字数・内容ハッシュ12字の形");
        var global = await ca.Get("/api/ui/admin/audit");
        Check(global.Code == 200 && global.Body.Contains("メール文面の変更") && global.Body.Contains("メール文面を既定に戻す") && !global.Body.Contains("SENTINEL-MT"), "全体の監査履歴に日本語の操作名が出て、文面は出ない");
        Check(!h.Logs.Text.Contains("SENTINEL-MT") && !h.Logs.Text.Contains("合成サービス"), "ログへ文面を出さない");

        // ---- 境界 -----------------------------------------------------------------------------------------------------------------------
        var okBody = JsonSerializer.Serialize(Reset(0));
        snapshot = await RoleChecks.All(h);
        var (cd, _) = await h.Login(admin);
        Check((await cd.Send(HttpMethod.Post, Url("event.opening") + "/reset", okBody, csrfHeader: false)).Code == 400 && (await cd.Send(HttpMethod.Post, Url("event.opening") + "/reset", okBody, origin: "https://evil.invalid")).Code == 403
            && (await cd.Send(HttpMethod.Post, Url("event.opening") + "/reset", okBody, sendOrigin: false)).Code == 403 && (await cd.Send(HttpMethod.Post, Url("event.opening") + "/reset?x=1", okBody)).Code == 400
            && (await cd.Send(HttpMethod.Post, Url("event.opening") + "/reset", okBody, contentType: "text/plain")).Code == 415, "CSRF・Origin・クエリ・Content-Typeの境界");
        Check(MailTemplateEditEndpoints.BodyLimit == 32 * 1024 && (await cd.Send(HttpMethod.Post, Url(Kind), new string('x', MailTemplateEditEndpoints.BodyLimit + 1))).Code == 413, "本文上限（32KiB）超は413");
        Check((await cd.Send(HttpMethod.Put, Url(Kind), okBody)).Code == 405 && (await cd.Send(HttpMethod.Delete, Url(Kind), sendOrigin: true)).Code == 405 && (await cd.Send(HttpMethod.Post, Root, okBody)).Code == 405, "PUT・DELETE・一覧へのPOSTは405");
        Check((await cd.Http.PostAsync(Url(Kind), null)).Headers.CacheControl?.NoStore == true, "書込みの応答はno-store");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "境界での拒否では何も書かない");
    }

    static async Task<MailTemplateOverride?> MailTemplateStoreSnapshot(Harness h, string kind)
    {
        return await h.Db(d => MailTemplateStore.FindAsync(d, kind, CancellationToken.None));
    }

    // ---- リンクつき認証メール4種：再認証つきの保存（T30 ⑤ 段階B-2a）。固定結果の再認証（標準Identityの暗号検証はAuthentication側の検査） ----
    static async Task RunReauthAsync()
    {
        const string K = "join.verify", Reauth = Root + "/" + K + "/reauth-options";
        const string Subj = "【{{service_name}}】確認のお願い", Body = "SENTINEL-LINK-本文\n次のリンクから進めてください。\n{{link}}\n";
        var state = new RollbackFixedReauthState();
        await using var h = await Harness.StartAsync(o => { o.MailTemplateReauthFailureLimit = 100000; o.MailTemplateReauthUserPermitLimit = 100000; }, services: s => { s.Configure<BoundActionReauthenticationOptions>(b => b.MaxOutstandingChallenges = 1000); s.AddSingleton(state); s.AddScoped<IPasskeyReauthentication, RollbackFixedReauth>(); });
        var admin = await RoleChecks.Admin(h, "mtr-admin"); var admin2 = await RoleChecks.Admin(h, "mtr-admin2"); var general = await h.SeedUser("mtr-general");
        var key = await EventRollbackChecks.AddKey(h, admin); var key2 = await EventRollbackChecks.AddKey(h, admin2);
        var (ca, _) = await h.Login(admin); var (cb, _) = await h.Login(admin2); var (cg, _) = await h.Login(general); var anon = h.NewClient();
        var def = MailTemplateCatalog.Find(K)!;
        Check(MailTemplateCatalog.Editable.Any(d => d.Id == K) && (await ca.Get(Root)).Json().GetProperty("items").EnumerateArray().Any(i => i.GetProperty("kindId").GetString() == K && i.GetProperty("group").GetString() == "authentication"), "一覧（画面用）に出る（group: authentication）");
        var got = await ca.Get(Url(K));
        Check(got.Code == 200 && got.Json().GetProperty("requiresReauth").GetBoolean() && got.Json().GetProperty("defaultBody").GetString() == def.DefaultBody && got.Json().GetProperty("fixedTrailer").GetString()!.Contains("{{valid_for}}") && got.Json().GetProperty("items").EnumerateArray().Any(i => i.GetProperty("name").GetString() == "link" && i.GetProperty("required").GetBoolean()), "GET：既定の文面・固定部品・{{link}}（必須）を返す");
        string Hash(string subject, string body) => MailTemplateEditRules.ContentHash(subject, body);
        async Task<Resp> Options(Client c, long expected, string op, string hash, string kind = K) => await c.Post(Root + "/" + kind + "/reauth-options", new Dictionary<string, object?> { ["operationId"] = op, ["expectedVersion"] = expected, ["contentHash"] = hash });
        Dictionary<string, object?> SaveCred(long expected, string op, string subject, string body, string cred) => new() { ["operationId"] = op, ["expectedVersion"] = expected, ["subject"] = subject, ["body"] = body, ["credential"] = cred };
        async Task<string> Cred(Client c, string id, long expected, string op, string subject, string body)
        {
            var o = await Options(c, expected, op, Hash(subject, body));
            if (o.Code != 200) throw new Exception("検査失敗: options発行 " + o.Code + " " + o.Body);
            return RollbackCred.Assertion(o.Json().GetProperty("options").GetRawText(), id);
        }
        async Task<(long Rows, long Audits)> Counts() => await h.Db(async d => (await d.MailTemplates.LongCountAsync(), await d.Audits.LongCountAsync(a => a.Action == MailTemplateEditService.UpdatedAction)));

        // 認可・形
        Check((await Options(anon, 0, Guid.NewGuid().ToString(), Hash(Subj, Body))).Code == 401 && (await Options(cg, 0, Guid.NewGuid().ToString(), Hash(Subj, Body))).Code == 403, "options：未認証401・一般403");
        Check((await Options(ca, 0, Guid.NewGuid().ToString(), Hash(Subj, Body), Kind)).Code == 404 && (await Options(ca, 0, Guid.NewGuid().ToString(), Hash(Subj, Body), "setup.guide")).Code == 404 && (await Options(ca, 0, Guid.NewGuid().ToString(), Hash(Subj, Body), "unknown.kind")).Code == 404, "options：再認証を要しない種類・編集不可・未知は404");
        foreach (var (label, body) in new (string, Dictionary<string, object?>)[]
        {
            ("contentHash が大文字", new() { ["operationId"] = Guid.NewGuid().ToString(), ["expectedVersion"] = 0, ["contentHash"] = new string('A', 64) }),
            ("contentHash が短い", new() { ["operationId"] = Guid.NewGuid().ToString(), ["expectedVersion"] = 0, ["contentHash"] = "abc" }),
            ("項目の不足", new() { ["operationId"] = Guid.NewGuid().ToString(), ["expectedVersion"] = 0 }),
            ("余分な項目", new() { ["operationId"] = Guid.NewGuid().ToString(), ["expectedVersion"] = 0, ["contentHash"] = Hash(Subj, Body), ["x"] = 1 }),
        })
            Check((await ca.Post(Reauth, body)).Code == 400, "options：形の不正は400（" + label + "）");

        // 再認証なし・不正は保存されない
        var op1 = Guid.NewGuid().ToString();
        var before = await Counts();
        Check((await ca.Post(Url(K), Save(0, Subj, Body, op1))).Code == 400, "credential なしの保存は400（形が違う）");
        Check((await ca.Post(Url(Kind), SaveCred(0, Guid.NewGuid().ToString(), Subject, BodyText, "{}"))).Code == 400, "再認証を要しない種類へ credential を付けると400（余分な項目）");
        Check((await ca.Post(Url(K), SaveCred(0, op1, Subj, Body, "{}"))).Code == 400 && await Counts() == before, "壊れた credential は400 reauthentication で何も書かない");
        var c1 = await Cred(ca, key, 0, op1, Subj, Body);
        var r1 = await ca.Post(Url(K), SaveCred(0, op1, Subj, Body + "すり替え", c1));
        Check(r1.Code == 400 && Code(r1) == "reauthentication" && await Counts() == before, "再認証のあとで文面をすり替えると通らない（束縛が文面のハッシュを含む）");
        var cWrongOp = await Cred(ca, key, 0, Guid.NewGuid().ToString(), Subj, Body);
        Check((await ca.Post(Url(K), SaveCred(0, op1, Subj, Body, cWrongOp))).Code == 400, "別の操作番号の再認証では通らない");
        var cWrongVer = await Cred(ca, key, 5, op1, Subj, Body);
        Check((await ca.Post(Url(K), SaveCred(0, op1, Subj, Body, cWrongVer))).Code == 400, "別の版の再認証では通らない");
        var cOther = await Cred(cb, key2, 0, op1, Subj, Body);
        Check((await ca.Post(Url(K), SaveCred(0, op1, Subj, Body, cOther))).Code == 400, "他の管理者の再認証では通らない（セッションに束縛）");
        var cNoUv = await Cred(ca, key, 0, op1, Subj, Body); state.NotUserVerified = true;
        var rNoUv = await ca.Post(Url(K), SaveCred(0, op1, Subj, Body, cNoUv)); state.NotUserVerified = false;
        Check(rNoUv.Code == 400, "ユーザー確認（UV）なしでは通らない");
        var cWrongUser = await Cred(ca, key, 0, op1, Subj, Body); state.WrongUser = true;
        var rWrongUser = await ca.Post(Url(K), SaveCred(0, op1, Subj, Body, cWrongUser)); state.WrongUser = false;
        Check(rWrongUser.Code == 400 && await Counts() == before, "本人でない鍵の結果では通らない");

        // 内容の検査は再認証より前（資格情報を無駄に消費しない）・URLは拒否
        var badBody = "{{link}} {{nope}}";
        var cBad = await Cred(ca, key, 0, op1, Subj, badBody);
        var rBad = await ca.Post(Url(K), SaveCred(0, op1, Subj, badBody, cBad));
        Check(rBad.Code == 400 && Errors(rBad).Contains("unknown-placeholder"), "未知の項目は400（再認証より前に検査）");
        var urlBody = "https://example.invalid/x {{link}}";
        var rUrl = await ca.Post(Url(K), SaveCred(0, op1, Subj, urlBody, await Cred(ca, key, 0, op1, Subj, urlBody)));
        Check(rUrl.Code == 400 && Errors(rUrl).Contains("url-not-allowed"), "本文のURLの直書きは拒否");
        var rNoLink = await ca.Post(Url(K), SaveCred(0, op1, Subj, "リンクなし", await Cred(ca, key, 0, op1, Subj, "リンクなし")));
        Check(rNoLink.Code == 400 && Errors(rNoLink).Contains("missing-required"), "{{link}} の無い本文は拒否");
        var rSubj = await ca.Post(Url(K), SaveCred(0, op1, "{{link}}", Body, await Cred(ca, key, 0, op1, "{{link}}", Body)));
        Check(rSubj.Code == 400 && Errors(rSubj).Contains("placeholder-not-allowed-in-subject"), "件名の {{link}} は拒否");

        // 成功：保存・版・監査（文面そのものは監査に書かない）
        var good = await ca.Post(Url(K), SaveCred(0, op1, Subj, Body, c1 = await Cred(ca, key, 0, op1, Subj, Body)));
        Check(good.Code == 200 && Ver(good) == 1 && !good.Json().GetProperty("replayed").GetBoolean() && good.Json().GetProperty("subject").GetString() == Subj, "再認証つきの保存が通る（版1）");
        Check((await Counts()) == (before.Rows + 1, before.Audits + 1), "行1・監査1");
        var audit = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.Action == MailTemplateEditService.UpdatedAction).Select(a => a.Detail).SingleAsync());
        Check(!audit.Contains("SENTINEL-LINK") && !audit.Contains(c1), "監査へ文面・資格情報を書かない");
        var mtState = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.Action == MailTemplateEditService.UpdatedAction).Select(a => new { a.BeforeState, a.AfterState }).SingleAsync());
        Check(mtState.BeforeState is { } mb && mb.Contains("既定の文面") && mtState.AfterState is { } ma && ma.Contains("件名") && ma.Contains("本文") && !ma.Contains(c1),
            "メール文面の状態データ：操作前は既定の文面、操作後は保存した件名・本文。資格情報は入れない。実際：" + mtState.BeforeState + " → " + mtState.AfterState);
        // 一度きり：同じ資格情報の使い回しは通らない。再送（同じ操作番号）は再認証を消費せず保存済みの結果
        var replay = await ca.Post(Url(K), SaveCred(0, op1, Subj, Body, "{}"));
        Check(replay.Code == 200 && replay.Json().GetProperty("replayed").GetBoolean() && Ver(replay) == 1, "同じ操作番号の再送は再認証なしで保存済みの結果（replayed）");
        var reuse = await ca.Post(Url(K), SaveCred(1, Guid.NewGuid().ToString(), Subj, Body + "二回目", c1));
        Check(reuse.Code == 400, "使用済みの資格情報は再利用できない");
        var conflict = await ca.Post(Url(K), SaveCred(0, op1, Subj, Body + "別内容", "{}"));
        Check(conflict.Code == 409 && Code(conflict) == "operationId", "同じ操作番号で別内容は409");
        var op2 = Guid.NewGuid().ToString();
        var stale = await ca.Post(Url(K), SaveCred(0, op2, Subj, Body + "古い版", await Cred(ca, key, 0, op2, Subj, Body + "古い版")));
        Check(stale.Code == 409 && Code(stale) == "version", "版の食い違いは409");

        // 既定へ戻す：再認証なし。保存された行は送信側が使う
        var composed = await h.Db(async d => await new Sem.Web.Runtime.PushDelivery.AuthMailTemplates(d).ComposeAsync(K, new Dictionary<string, string> { ["link"] = "https://sem.example.invalid/x", ["valid_for"] = "1時間" }, () => ("L", "L"), CancellationToken.None));
        Check(composed.Subject == "【SEM】確認のお願い" && composed.Body.StartsWith("SENTINEL-LINK-本文\n次のリンクから進めてください。\nhttps://sem.example.invalid/x\n") && composed.Body.EndsWith("このメールを破棄してください。\n", StringComparison.Ordinal) && composed.Body.Contains("1時間"), "保存した文面で送られ、有効期間と安全の一文は固定部品として付く");
        var reset = await ca.Post(Url(K) + "/reset", Reset(1));
        Check(reset.Code == 200 && Ver(reset) == 2 && !reset.Json().GetProperty("customized").GetBoolean(), "既定へ戻すは再認証なしで通る");
    }


    // 失敗ロック（上限3）：数えるのは再認証の失敗だけ。ロック中はoptionsも保存も429。他の管理者・保存済みの再送には影響しない
    static async Task RunReauthLockAsync()
    {
        const string K = "join.verify";
        const string Subj = "【{{service_name}}】確認のお願い", Body = "次のリンクから進めてください。\n{{link}}\n";
        var state = new RollbackFixedReauthState();
        await using var h = await Harness.StartAsync(o => { o.MailTemplateReauthFailureLimit = 3; }, services: s => { s.AddSingleton(state); s.AddScoped<IPasskeyReauthentication, RollbackFixedReauth>(); });
        var admin = await RoleChecks.Admin(h, "mtl-admin"); var admin2 = await RoleChecks.Admin(h, "mtl-admin2");
        var key = await EventRollbackChecks.AddKey(h, admin);
        var (ca, _) = await h.Login(admin); var (cb, _) = await h.Login(admin2);
        Dictionary<string, object?> SaveCred(long expected, string op, string cred) => new() { ["operationId"] = op, ["expectedVersion"] = expected, ["subject"] = Subj, ["body"] = Body, ["credential"] = cred };
        var op1 = Guid.NewGuid().ToString();
        var o1 = await ca.Post(Root + "/" + K + "/reauth-options", new Dictionary<string, object?> { ["operationId"] = op1, ["expectedVersion"] = 0, ["contentHash"] = MailTemplateEditRules.ContentHash(Subj, Body) });
        var good = await ca.Post(Url(K), SaveCred(0, op1, RollbackCred.Assertion(o1.Json().GetProperty("options").GetRawText(), key)));
        Check(o1.Code == 200 && good.Code == 200, "（前提）再認証つきの保存が通る");
        // 失敗ロック（上限3）：数えるのは再認証の失敗だけ。ロック中はoptionsも保存も429
        for (var i = 0; i < 3; i++) Check((await ca.Post(Url(K), SaveCred(1, Guid.NewGuid().ToString(), "{}"))).Code == 400, "失敗 " + (i + 1));
        var lockedSave = await ca.Post(Url(K), SaveCred(1, Guid.NewGuid().ToString(), "{}"));
        Task<Resp> Opt(Client c, long expected) => c.Post(Root + "/" + K + "/reauth-options", new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["expectedVersion"] = expected, ["contentHash"] = MailTemplateEditRules.ContentHash(Subj, Body) });
        var lockedOpt = await Opt(ca, 1);
        Check(lockedSave.Code == 429 && Code(lockedSave) == "reauth-locked" && lockedOpt.Code == 429 && Code(lockedOpt) == "reauth-locked", "上限に達するとロック（optionsも保存も429 reauth-locked）");
        Check((await Opt(cb, 1)).Code == 200, "他の管理者はロックされない");
        var lockedReplay = await ca.Post(Url(K), SaveCred(0, op1, "{}"));
        Check(lockedReplay.Code == 200, "ロック中でも保存済みの操作の再送は結果を返す（消費しない）");
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.MailTemplateSaveUserPermitLimit = 3))
        {
            var a = await RoleChecks.Admin(limited, "ml-a"); var b = await RoleChecks.Admin(limited, "ml-b");
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Url("event.opening") + "/reset", Reset(0))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "保存・既定へ戻すの枠は利用者別（上限を超えると429）。実際：" + string.Join(",", codes));
            Check((await c2.Post(Common + "/reset", Reset(0))).Code == 200, "別の利用者の枠は独立");
            Check((await c.Get(Root)).Code == 200, "読取は枠を食わない");
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Post(Url("event.opening") + "/reset", Reset(0))).Code == 200, "窓が過ぎれば再び通る");
            Check(new EventAdminOptions().MailTemplateSaveUserPermitLimit == 10 && new EventAdminOptions().Window == TimeSpan.FromMinutes(1), "既定は10回/分（暫定値）");
        }
    }
}
