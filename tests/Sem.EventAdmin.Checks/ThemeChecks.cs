#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// テーマAPI（GET /api/ui/themes/editor・POST /api/ui/themes。WP22 PR⑤。サーバーのみ・UI未接続）の検査。
/// 実HTTP経路・合成DB・偽の時計。テーブル全体の指紋（RoleChecks.All）で、変更された表と巻き戻しを確認する。
/// </summary>
static class ThemeChecks
{
    const string Editor = "/api/ui/themes/editor", Save = "/api/ui/themes", Create = "/api/ui/events", CreationEditor = "/api/ui/event-creation/editor";
    const string Sentinel = "SENTINEL-THEME-9c41";
    static readonly string[] BuiltIns = ["green", "blue", "purple", "amber", "rose", "teal", "slate", "navy", "coral", "mono"];

    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static string Str(JsonElement e, string key) => e.GetProperty(key).GetString()!;
    static JsonElement[] Themes(Resp r) => r.Json().GetProperty("themes").EnumerateArray().ToArray();
    static JsonElement Theme(Resp r, string id) => Themes(r).Single(t => Str(t, "id") == id);
    static string IdOf(Resp r, string key) => r.Json().GetProperty("created").EnumerateArray().Single(c => Str(c, "key") == key).GetProperty("id").GetString()!;
    static long SiteVer(Resp r) => r.Json().GetProperty("site").GetProperty("version").GetInt64();
    static string Op() => Guid.NewGuid().ToString();

    static Dictionary<string, object?> New(string key, string name, string accent = "#112233") =>
        new() { ["id"] = null, ["key"] = key, ["expectedVersion"] = 0, ["name"] = name, ["accent"] = accent, ["background"] = "#F5F5F5", ["surface"] = "#FFFFFF", ["text"] = "#222222" };
    static Dictionary<string, object?> Edit(string id, long version, string name, string accent = "#112233") =>
        new() { ["id"] = id, ["key"] = null, ["expectedVersion"] = version, ["name"] = name, ["accent"] = accent, ["background"] = "#F5F5F5", ["surface"] = "#FFFFFF", ["text"] = "#222222" };
    static object Del(string id, long version) => new Dictionary<string, object?> { ["id"] = id, ["expectedVersion"] = version };
    static Dictionary<string, object?> SiteTheme(long expected, string? id = null, string? key = null, string? mode = null, string? style = null) => new()
    {
        ["expectedVersion"] = expected, ["theme"] = id is not null ? new { id } : key is not null ? new { key } : null, ["mode"] = mode, ["style"] = style
    };
    static Dictionary<string, object?> Req(object[]? upserts = null, object[]? deleted = null, Dictionary<string, object?>? site = null, string? op = null) =>
        new() { ["operationId"] = op ?? Op(), ["upserts"] = upserts ?? [], ["deleted"] = deleted ?? [], ["site"] = site };

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunInUseAsync();
        await RunLimitsOfCountAsync();
        await RunConcurrencyAsync();
        await RunRollbackAsync();
        await RunLimitsAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "th-admin"); var admin2 = await RoleChecks.Admin(h, "th-admin2");
        var general = await h.SeedUser("th-general"); var manager = await h.SeedUser("th-manager");
        var anon = h.NewClient();
        var (ca, _) = await h.Login(admin); var (cb, _) = await h.Login(admin2); var (cg, _) = await h.Login(general); var (cm, _) = await h.Login(manager);

        var presets = (await ca.Get(CreationEditor)).Json();
        var created = await ca.Post(Create, new Dictionary<string, object?>
        {
            ["operationId"] = Op(), ["title"] = "テーマ検査イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        Check(created.Code == 200, "（前提）既存イベントの作成");
        var eventId = created.Json().GetProperty("id").GetString()!;
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = eventId, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        var auditBefore = (await ca.Get($"/api/ui/events/{eventId}/audit")).Body;

        // ---- 認可：未認証・限定Cookie・失効・停止・SecurityStamp・降格後・一般・担当。拒否では何も書かない ------------------------------------
        var snapshot = await RoleChecks.All(h);
        var probe = Req([New("new-1", "未認証")]);
        Check((await anon.Get(Editor)).Code == 401 && (await anon.Post(Save, probe)).Code == 401, "未認証は読取・保存とも401");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{admin.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            limited.ResetCsrf();
            Check((await limited.Get(Editor)).Code == 403 && (await limited.Post(Save, probe)).Code == 403, $"限定Cookie（{scheme}）は読取・保存とも403");
        }
        var revokedSeed = await RoleChecks.Admin(h, "th-revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await revoked.Get(Editor)).Code == 401 && (await revoked.Post(Save, probe)).Code == 401, "失効後は401");
        var stamped = await RoleChecks.Admin(h, "th-stamp"); var (stampedClient, _) = await h.Login(stamped);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamped.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        Check((await stampedClient.Get(Editor)).Code == 401 && (await stampedClient.Post(Save, probe)).Code == 401, "SecurityStamp変更後は401");
        var disabled = await RoleChecks.Admin(h, "th-disabled"); var (disabledClient, _) = await h.Login(disabled);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == disabled.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await disabledClient.Get(Editor)).Code == 401 && (await disabledClient.Post(Save, probe)).Code == 401, "停止中の利用者は401");
        var demoted = await RoleChecks.Admin(h, "th-demoted"); var (demotedClient, _) = await h.Login(demoted);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        Check((await demotedClient.Get(Editor)).Code == 403 && (await demotedClient.Post(Save, probe)).Code == 403, "権限が外れた後は（古いclaimがあっても）403");
        snapshot = await RoleChecks.All(h);
        foreach (var (who, c) in new[] { ("一般", cg), ("担当管理者", cm) })
        {
            Check((await c.Get(Editor)).Code == 403, $"{who}は編集用の読取が403");
            Check((await c.Post(Save, probe)).Code == 403 && (await c.Post(Save, new { bad = 1 })).Code == 403 && (await c.Send(HttpMethod.Post, Save, "{}")).Code == 403, $"{who}は保存が403（入力検査の結果（400）を返さない）");
        }
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では何も書かない");

        // ---- GETの形 ----------------------------------------------------------------------------------------------------------
        var g0 = await ca.Get(Editor);
        Check(g0.Code == 200 && g0.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["site", "themes"]), "編集用のキーはthemes・site");
        var t0 = Themes(g0);
        Check(t0.Select(t => Str(t, "id")).SequenceEqual(BuiltIns) && t0.All(t => t.GetProperty("builtIn").GetBoolean() && t.GetProperty("version").GetInt64() == 0 && !t.GetProperty("inUse").GetBoolean()), "組み込み10件（定義順・版0・未使用）");
        Check(t0[0].EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["accent", "background", "builtIn", "id", "inUse", "name", "surface", "text", "version"]), "テーマのキーは id・name・4色・builtIn・version・inUse");
        var s0 = g0.Json().GetProperty("site");
        Check(s0.GetProperty("themeId").ValueKind == JsonValueKind.Null && s0.GetProperty("mode").ValueKind == JsonValueKind.Null && s0.GetProperty("version").GetInt64() == 0 && s0.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["mode", "style", "themeId", "version"]), "サイト既定は行なしで themeId・mode null・版0");
        Check((await ca.Get(Editor + "?x=1")).Code == 400 && (await ca.Get(Editor)).Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "GETのクエリは400・no-store");

        // ---- 400の表：形式・項目（拒否では何も書かない。入力値を反映しない）------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        Task<Resp> Raw(string json) => ca.Send(HttpMethod.Post, Save, json);
        string Item(string overrides = "") => "{\"id\":null,\"key\":\"new-1\",\"expectedVersion\":0,\"name\":\"名前\",\"accent\":\"#112233\",\"background\":\"#F5F5F5\",\"surface\":\"#FFFFFF\",\"text\":\"#222222\"" + overrides + "}";
        string Body(string upserts = "[]", string deleted = "[]", string site = "null", string? op = null) =>
            "{\"operationId\":\"" + (op ?? Op()) + "\",\"upserts\":" + upserts + ",\"deleted\":" + deleted + ",\"site\":" + site + "}";
        string WithField(string name, string value) => Regex.Replace(Item(), "\"" + name + "\":(\"[^\"]*\"|null|[0-9]+)", "\"" + name + "\":" + value);
        string Valid(string id = "green", int v = 0) => "{\"id\":\"" + id + "\",\"key\":null,\"expectedVersion\":" + v + ",\"name\":\"名前\",\"accent\":\"#112233\",\"background\":\"#F5F5F5\",\"surface\":\"#FFFFFF\",\"text\":\"#222222\"}";
        var bad = new (string Label, Resp R, string Expect)[]
        {
            ("名前31字", await ca.Post(Save, Req([New("new-1", new string('あ', 31))])), "name"), ("名前が空", await ca.Post(Save, Req([New("new-1", "")])), "name"),
            ("名前が空白だけ", await ca.Post(Save, Req([New("new-1", " \u3000 ")])), "name"), ("名前に制御文字", await ca.Post(Save, Req([New("new-1", "名\u0007前")])), "name"),
            ("名前に改行", await ca.Post(Save, Req([New("new-1", "名\n前")])), "name"), ("名前にゼロ幅文字", await ca.Post(Save, Req([New("new-1", "名\u200B前")])), "name"),
            ("emoji31字", await ca.Post(Save, Req([New("new-1", string.Concat(Enumerable.Repeat("😀", 31)))])), "name"),
            ("名前が文字列でない", await Raw(Body("[" + WithField("name", "1") + "]")), "name"),
            ("名前に孤立サロゲート", await Raw(Body("[" + WithField("name", "\"\\ud800\"") + "]")), "body"),
            ("色が3桁", await ca.Post(Save, Req([New("new-1", "名前", "#123")])), "color"), ("色に#なし", await ca.Post(Save, Req([New("new-1", "名前", "112233")])), "color"),
            ("色が16進でない", await ca.Post(Save, Req([New("new-1", "名前", "#12345G")])), "color"), ("色がrgb()", await ca.Post(Save, Req([New("new-1", "名前", "rgb(0,0,0)")])), "color"),
            ("色がnull", await Raw(Body("[" + WithField("accent", "null") + "]")), "color"), ("背景色が不正", await Raw(Body("[" + WithField("background", "\"#12\"") + "]")), "color"),
            ("表面色が不正", await Raw(Body("[" + WithField("surface", "\"red\"") + "]")), "color"), ("文字色が不正", await Raw(Body("[" + WithField("text", "\"#GGGGGG\"") + "]")), "color"),
            ("keyが不正", await ca.Post(Save, Req([New("new-1x", "名前")])), "themeId"), ("keyが4桁", await ca.Post(Save, Req([New("new-1000", "名前")])), "themeId"),
            ("idもkeyもnull", await Raw(Body("[" + WithField("key", "null") + "]")), "themeId"), ("idとkeyが両方", await Raw(Body("[" + WithField("id", "\"green\"") + "]")), "themeId"),
            ("idが大文字", await ca.Post(Save, Req([Edit("Green", 0, "名前")])), "themeId"), ("idが65字", await ca.Post(Save, Req([Edit(new string('a', 65), 0, "名前")])), "themeId"),
            ("idに連続ハイフン", await ca.Post(Save, Req([Edit("a--b", 0, "名前")])), "themeId"), ("key重複", await ca.Post(Save, Req([New("new-1", "A"), New("new-1", "B")])), "themeId"),
            ("id重複", await ca.Post(Save, Req([Edit("green", 0, "A"), Edit("green", 0, "B")])), "themeId"), ("更新と削除で同じid", await ca.Post(Save, Req([Edit("green", 0, "A")], [Del("green", 0)])), "themeId"),
            ("削除のid重複", await ca.Post(Save, Req(null, [Del("c-1", 0), Del("c-1", 0)])), "themeId"), ("削除のidが不正", await ca.Post(Save, Req(null, [Del("C_1", 0)])), "themeId"),
            ("新規のexpectedVersionが0以外", await Raw(Body("[" + WithField("expectedVersion", "2") + "]")), "body"),
            ("expectedVersionが負", await ca.Post(Save, Req([Edit("green", -1, "名前")])), "body"), ("expectedVersionが文字列", await Raw(Body("[" + Valid().Replace("\"expectedVersion\":0", "\"expectedVersion\":\"0\"") + "]")), "body"),
            ("expectedVersionが小数", await Raw(Body("[" + Valid().Replace("\"expectedVersion\":0", "\"expectedVersion\":0.5") + "]")), "body"),
            ("upsertsに余分な項目", await Raw(Body("[" + Item(",\"x\":1") + "]")), "body"), ("upsertsの項目欠落", await Raw(Body("[{\"id\":null,\"key\":\"new-1\"}]")), "body"),
            ("upsertsの項目重複", await Raw(Body("[" + Item(",\"name\":\"別名\"") + "]")), "body"), ("upsertsが配列でない", await Raw(Body("{}")), "body"),
            ("deletedが配列でない", await Raw(Body("[]", "1")), "body"), ("deletedに余分な項目", await Raw(Body("[]", "[{\"id\":\"c-1\",\"expectedVersion\":0,\"x\":1}]")), "body"),
            ("要素がオブジェクトでない", await Raw(Body("[1]")), "body"), ("101件の配列", await Raw(Body("[" + string.Join(",", Enumerable.Range(0, 101).Select(_ => Item())) + "]")), "body"),
            ("何も変えない要求", await ca.Post(Save, Req()), "body"),
            ("operationIdが不正", await ca.Post(Save, Req([New("new-1", "名前")], null, null, "not-a-guid")), "operationId"), ("operationIdが空GUID", await ca.Post(Save, Req([New("new-1", "名前")], null, null, Guid.Empty.ToString())), "operationId"),
            ("本文に余分な項目", await Raw("{\"operationId\":\"" + Op() + "\",\"upserts\":[],\"deleted\":[],\"site\":null,\"x\":1}"), "body"), ("本文の項目欠落", await Raw("{\"operationId\":\"" + Op() + "\",\"upserts\":[]}"), "body"),
            ("本文が配列", await Raw("[]"), "body"), ("本文がJSONでない", await Raw("{"), "body"),
            ("siteのexpectedVersionが負", await ca.Post(Save, Req(null, null, SiteTheme(-1, "green"))), "body"), ("siteの項目欠落", await Raw(Body("[]", "[]", "{\"expectedVersion\":0,\"theme\":null}")), "body"),
            ("siteがオブジェクトでない", await Raw(Body("[]", "[]", "1")), "body"),
            ("site.themeが文字列", await Raw(Body("[]", "[]", "{\"expectedVersion\":0,\"theme\":\"green\",\"mode\":null,\"style\":null}")), "siteTheme"),
            ("site.themeのidが不正", await ca.Post(Save, Req(null, null, SiteTheme(0, "Green"))), "siteTheme"),
            ("site.themeにid・key両方", await Raw(Body("[]", "[]", "{\"expectedVersion\":0,\"theme\":{\"id\":\"green\",\"key\":\"new-1\"},\"mode\":null,\"style\":null}")), "siteTheme"),
            ("site.themeのkeyがupsertsにない", await ca.Post(Save, Req([New("new-1", "名前")], null, SiteTheme(0, null, "new-2"))), "siteTheme"),
            ("site.themeのkeyの形式が不正", await ca.Post(Save, Req([New("new-1", "名前")], null, SiteTheme(0, null, "x"))), "siteTheme"),
            ("site.themeが空オブジェクト", await Raw(Body("[]", "[]", "{\"expectedVersion\":0,\"theme\":{},\"mode\":null,\"style\":null}")), "siteTheme"),
            ("site.styleが不正", await ca.Post(Save, Req(null, null, SiteTheme(0, "green", null, null, "round"))), "style"),
            ("site.styleが数値", await Raw(Body("[]", "[]", "{\"expectedVersion\":0,\"theme\":null,\"mode\":null,\"style\":2}")), "style"),
            ("site.modeが不正", await ca.Post(Save, Req(null, null, SiteTheme(0, "green", null, "bright"))), "mode"),
            ("site.modeが数値", await Raw(Body("[]", "[]", "{\"expectedVersion\":0,\"theme\":null,\"mode\":1,\"style\":null}")), "mode"),
            ("存在しないサイト既定のテーマ", await ca.Post(Save, Req(null, null, SiteTheme(0, "no-such-theme"))), "siteTheme"),
            ("組み込みの削除", await ca.Post(Save, Req(null, [Del("green", 0)])), "builtIn"),
            ("重複（組み込みと同名・大文字小文字違い）", await ca.Post(Save, Req([New("new-1", "forest")])), "duplicate"),
            ("重複（要求内）", await ca.Post(Save, Req([New("new-1", "同名"), New("new-2", "同名")])), "duplicate"),
            ("重複（要求内・大文字小文字違い）", await ca.Post(Save, Req([New("new-1", "Abc"), New("new-2", "aBC")])), "duplicate"),
            ("組み込みの名前を別の組み込みの名前へ", await ca.Post(Save, Req([Edit("green", 0, "Ocean")])), "duplicate")
        };
        foreach (var (label, r, expect) in bad)
            Check(r.Code == 400 && Code(r) == expect, $"{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        Check(bad.All(x => !x.R.Body.Contains("名前") && !x.R.Body.Contains("#112233") && !x.R.Body.Contains("no-such-theme")), "400の応答へ入力値を出さない");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "入力の拒否では何も書かない");

        // ---- 作成：サーバーがIdを生成・名前はtrim・色は大文字・版1。変わる表はカタログとAuditsだけ -------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var c1 = await ca.Post(Save, Req([New("new-1", "  合成テーマA  ", "#aabbcc"), New("new-2", string.Concat(Enumerable.Repeat("😀", 30)))]));
        Check(c1.Code == 200 && c1.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["created", "site", "themes"]) && Themes(c1).Length == 12, "2件の作成（絵文字30字も可）。キーは created・site・themes");
        var idA = IdOf(c1, "new-1"); var idB = IdOf(c1, "new-2");
        Check(Regex.IsMatch(idA, "^c-[0-9a-f]{16}$") && Regex.IsMatch(idB, "^c-[0-9a-f]{16}$") && idA != idB, "Idは c-＋hex16（サーバー生成）");
        var ta = Theme(c1, idA);
        Check(Str(ta, "name") == "合成テーマA" && Str(ta, "accent") == "#AABBCC" && !ta.GetProperty("builtIn").GetBoolean() && ta.GetProperty("version").GetInt64() == 1 && !ta.GetProperty("inUse").GetBoolean(), "名前はtrim・色は大文字・カスタム・版1・未使用");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits,ThemeCatalogEntries", "作成で変わる表はカタログとAuditsだけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        Check(Themes(c1).Take(10).Select(t => Str(t, "id")).SequenceEqual(BuiltIns) && Themes(await ca.Get(Editor)).Length == 12, "GETの順は組み込み→カスタム");
        Check(Str((await cb.Get(Editor)).Json().GetProperty("themes").EnumerateArray().Last(), "name").Length > 0 && !(await ca.Get(Editor)).Body.Contains("created"), "編集用の読取は別の管理者にも同じ内容（createdは保存応答だけ）");

        // ---- 更新：版つき。組み込みも名前・色は編集できる（版0→1）。古い版は409 themeVersion ----------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var u1 = await ca.Post(Save, Req([Edit(idA, 1, "合成テーマA改", "#010203"), Edit("green", 0, "Forest改", "#445566")]));
        Check(u1.Code == 200 && Str(Theme(u1, idA), "name") == "合成テーマA改" && Theme(u1, idA).GetProperty("version").GetInt64() == 2 && Str(Theme(u1, "green"), "accent") == "#445566" && Theme(u1, "green").GetProperty("version").GetInt64() == 1 && Theme(u1, "green").GetProperty("builtIn").GetBoolean(), "更新で版+1（組み込みも編集可・builtInは不変）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits,ThemeCatalogEntries" && u1.Json().GetProperty("created").GetArrayLength() == 0, "更新で変わる表はカタログとAuditsだけ・createdは空");
        snapshot = await RoleChecks.All(h);
        var stale = await ca.Post(Save, Req([Edit(idA, 1, "古い版", "#999999")]));
        Check(stale.Code == 409 && Code(stale) == "themeVersion" && !stale.Body.Contains("古い版") && !stale.Body.Contains(idA) && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "古い版は409 themeVersion（何も書かない・入力を出さない）");
        var staleMixed = await ca.Post(Save, Req([New("new-1", "混在の新規"), Edit(idA, 1, "混在の古い版")], null, SiteTheme(0, "green")));
        Check(staleMixed.Code == 409 && Code(staleMixed) == "themeVersion" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "混在の要求は1件でも版が古ければ全体が409（新規・サイト既定も書かない）");
        Check((await ca.Post(Save, Req([Edit("c-0000000000000000", 0, "存在しない")]))).Code == 409 && (await ca.Post(Save, Req(null, [Del("c-0000000000000000", 0)]))).Code == 409, "存在しないIdの更新・削除は409 themeVersion");
        Check((await ca.Post(Save, Req([Edit("green", 0, "Forest改2")]))).Code == 409 && (await ca.Post(Save, Req([Edit(idA, 9, "先の版")]))).Code == 409, "先の版・古い版は409");
        var swap = await ca.Post(Save, Req([Edit(idA, 2, "合成テーマB"), Edit(idB, 1, "合成テーマA改")]));
        Check(swap.Code == 200 && Str(Theme(swap, idA), "name") == "合成テーマB" && Str(Theme(swap, idB), "name") == "合成テーマA改", "名前の入れ替えは保存後の集合で重複がなければ可");
        Check((await ca.Post(Save, Req([Edit(idA, 3, "合成テーマA改")]))).Code == 400 && (await ca.Post(Save, Req([Edit(idA, 3, "合成テーマB")]))).Code == 200, "他のテーマと同名は400 duplicate・自分の名前のままは可（版+1）");

        // ---- 削除：版つき・カスタムのみ。版違いは409・組み込みは400 ---------------------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var delStale = await ca.Post(Save, Req(null, [Del(idB, 9)]));
        Check(delStale.Code == 409 && Code(delStale) == "themeVersion" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "削除の版違いは409 themeVersion（何も書かない）");
        var del = await ca.Post(Save, Req(null, [Del(idB, 2)]));
        Check(del.Code == 200 && Themes(del).All(t => Str(t, "id") != idB) && Themes(del).Length == 11, "削除（版が合えば）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits,ThemeCatalogEntries", "削除で変わる表はカタログとAuditsだけ");
        Check(await h.Db(d => d.ThemeCatalogEntries.CountAsync(t => t.BuiltIn)) == 10, "組み込み10件は残る");

        // ---- サイト既定：新規と同時の設定・既定から外して同じ要求で削除・版競合 ---------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var s1 = await ca.Post(Save, Req([New("new-1", "既定にするテーマ")], null, SiteTheme(0, null, "new-1", "dark")));
        var defaultId = IdOf(s1, "new-1");
        Check(s1.Code == 200 && Str(s1.Json().GetProperty("site"), "themeId") == defaultId && Str(s1.Json().GetProperty("site"), "mode") == "dark" && SiteVer(s1) == 1 && Theme(s1, defaultId).GetProperty("inUse").GetBoolean(), "新規テーマをkeyで同じ要求のサイト既定にできる（版1・inUse true）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits,SiteThemePreferences,ThemeCatalogEntries", "変わる表はカタログ・サイト既定・Auditsだけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        snapshot = await RoleChecks.All(h);
        var siteStale = await ca.Post(Save, Req(null, null, SiteTheme(0, "green")));
        Check(siteStale.Code == 409 && Code(siteStale) == "siteVersion" && siteStale.Json().GetProperty("currentVersion").GetInt64() == 1 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "サイト既定の古い版は409 siteVersion（currentVersion付き・何も書かない）");
        var inUse = await ca.Post(Save, Req(null, [Del(defaultId, 1)]));
        Check(inUse.Code == 409 && Code(inUse) == "themeInUse" && inUse.Json().GetProperty("id").GetString() == defaultId && inUse.Json().GetProperty("layers").EnumerateArray().Select(x => x.GetString()).SequenceEqual(["site"]) && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "サイト既定のテーマの削除は409 themeInUse（layers=site・何も書かない）");
        Check(inUse.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["code", "error", "id", "layers"]) && siteStale.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["code", "currentVersion", "error"]), "409の本文は固定のキーだけ（themeInUseは code・error・id・layers）");
        var swapDefault = await ca.Post(Save, Req(null, [Del(defaultId, 1)], SiteTheme(1, "blue", null, "light")));
        Check(swapDefault.Code == 200 && Themes(swapDefault).All(t => Str(t, "id") != defaultId) && Str(swapDefault.Json().GetProperty("site"), "themeId") == "blue" && Str(swapDefault.Json().GetProperty("site"), "mode") == "light" && SiteVer(swapDefault) == 2 && Theme(swapDefault, "blue").GetProperty("inUse").GetBoolean(),
            "既定を別のテーマへ変えて同じ要求で元のテーマを削除できる");
        var delSame = await ca.Post(Save, Req(null, null, SiteTheme(2, "c-0000000000000000")));
        Check(delSame.Code == 400 && Code(delSame) == "siteTheme", "存在しないIdをサイト既定にはできない（400 siteTheme）");
        var other = await ca.Post(Save, Req([New("new-1", "削除予定")]));
        var otherId = IdOf(other, "new-1");
        var bothDel = await ca.Post(Save, Req(null, [Del(otherId, 1)], SiteTheme(2, otherId)));
        Check(bothDel.Code == 400 && Code(bothDel) == "siteTheme", "同じ要求で削除するテーマはサイト既定にできない（400 siteTheme）");
        var clear = await ca.Post(Save, Req(null, null, SiteTheme(2, null, null, null)));
        Check(clear.Code == 200 && clear.Json().GetProperty("site").GetProperty("themeId").ValueKind == JsonValueKind.Null && clear.Json().GetProperty("site").GetProperty("mode").ValueKind == JsonValueKind.Null && SiteVer(clear) == 3 && !Theme(clear, "blue").GetProperty("inUse").GetBoolean(), "サイト既定を継承（null）へ戻せる（行は残り版+1）");
        Check(await h.Db(d => d.SiteThemePreferences.CountAsync()) == 1, "サイト既定の行は1つのまま");
        Check((await ca.Post(Save, Req(null, [Del(otherId, 1)]))).Code == 200, "どこからも参照されなければ削除できる");

        // ---- 冪等：同じ操作番号・同じ内容の再送は200で同じ結果（createdも同じ）。内容違いは409 operationId。操作者ごとに独立 ----------------------------
        var op = Op();
        var first = await ca.Post(Save, Req([New("new-1", "冪等テーマ"), New("new-2", "冪等テーマ2")], null, SiteTheme(3, null, "new-2", "system"), op));
        snapshot = await RoleChecks.All(h);
        var replay = await ca.Post(Save, Req([New("new-1", "冪等テーマ"), New("new-2", "冪等テーマ2")], null, SiteTheme(3, null, "new-2", "system"), op));
        Check(first.Code == 200 && replay.Code == 200 && replay.Body == first.Body && IdOf(replay, "new-1") == IdOf(first, "new-1") && IdOf(replay, "new-2") == IdOf(first, "new-2") && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号・同じ内容の再送は200で同じ応答（createdのIdも同じ・何も書かない）");
        var different = await ca.Post(Save, Req([New("new-1", "異なる名前Z")], null, null, op));
        Check(different.Code == 409 && Code(different) == "operationId" && !different.Body.Contains("異なる名前Z") && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号で内容違いは409 operationId");
        var otherActor = await cb.Post(Save, Req([New("new-1", "別の管理者のテーマ")], null, null, op));
        Check(otherActor.Code == 200, "操作番号は操作者ごとに独立");
        var later = await ca.Post(Save, Req([New("new-1", "冪等テーマ"), New("new-2", "冪等テーマ2")], null, SiteTheme(3, null, "new-2", "system"), op));
        Check(later.Code == 200 && Themes(later).Any(t => Str(t, "name") == "別の管理者のテーマ") && IdOf(later, "new-1") == IdOf(first, "new-1"), "再送は再適用せず現在の状態を返す");

        // ---- 監査：種類とEntityIdだけ・名前も色も書かない・イベント別の監査へ混ざらない --------------------------------------------------------------
        var rows = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("thm:")).ToListAsync());
        var text = string.Join("\n", rows.Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId + "|" + x.At));
        Check(rows.Count > 0 && rows.All(x => x.Action is "SystemThemeCreated" or "SystemThemeUpdated" or "SystemThemeDeleted" or "SiteThemeChanged"), "監査の種類は4つだけ");
        Check(rows.Select(x => x.Action).Distinct().Count() == 4 && rows.Where(x => x.Action == "SiteThemeChanged").All(x => x.EntityId == "site") && rows.Where(x => x.Action != "SiteThemeChanged").All(x => x.EntityId.StartsWith("c-") || BuiltIns.Contains(x.EntityId)), "SiteThemeChanged は EntityId=site・他はテーマのId");
        Check(rows.Where(x => x.Action == "SystemThemeCreated").All(x => x.BeforeState is null && x.AfterState is not null) && rows.Where(x => x.Action == "SystemThemeDeleted").All(x => x.BeforeState is not null && x.AfterState is null) && rows.Where(x => x.Action == "SystemThemeUpdated").All(x => x.BeforeState is not null && x.AfterState is not null) && rows.Where(x => x.Action == "SiteThemeChanged").All(x => x.AfterState is not null), "テーマの状態データ：追加は操作後だけ・削除は操作前だけ・更新は両方・サイト既定は操作後あり");
        Check(!text.Contains("合成") && !text.Contains("冪等") && !Regex.IsMatch(text, "#[0-9A-Fa-f]{6}") && !text.Contains("Forest"), "監査に名前・色を書かない");
        var themeDetails = rows.Where(x => x.Detail != null).Select(x => x.Detail!).ToList();
        Check(themeDetails.Count > 0 && themeDetails.All(t => t.StartsWith("システムテーマ ") || t == "サイト既定変更" || t.StartsWith("システムテーマ ") && t.EndsWith("；サイト既定変更")) && !string.Join("\n", themeDetails).Contains("合成") && !Regex.IsMatch(string.Join("\n", themeDetails), "#[0-9A-Fa-f]{6}") && rows.Where(x => x.Id.Contains('#')).All(x => x.Detail is null), "Detailはテーマの件数とサイト既定変更の有無だけ（名前・色は書かず、先頭行だけ）");
        var (ca2, _) = await h.Login(admin);
        Check((await ca2.Get($"/api/ui/events/{eventId}/audit")).Body == auditBefore, "イベント別の監査ログにテーマの変更が混ざらない");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method・no-store・ログ ------------------------------------------------------------
        var (cd, _) = await h.Login(admin);
        string Json() => JsonSerializer.Serialize(Req([New("new-1", Sentinel)]));
        snapshot = await RoleChecks.All(h);
        Check((await cd.Send(HttpMethod.Post, Save, Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await cd.Send(HttpMethod.Post, Save, Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await cd.Send(HttpMethod.Post, Save, Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await cd.Send(HttpMethod.Post, Save, Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await cd.Send(HttpMethod.Post, Save + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await cd.Send(HttpMethod.Post, Save, Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check(ThemeEditEndpoints.BodyLimit == 32 * 1024 && (await cd.Send(HttpMethod.Post, Save, new string('x', ThemeEditEndpoints.BodyLimit + 1))).Code == 413, "本文上限（32KiB）超は413");
        Check((await cd.Send(HttpMethod.Put, Save, Json())).Code == 405 && (await cd.Send(HttpMethod.Delete, Save, sendOrigin: true)).Code == 405 && (await cd.Send(HttpMethod.Post, Editor, Json())).Code == 405, "許可されないmethodは405");
        Check((await cd.Http.PostAsync(Save, null)).Headers.CacheControl?.NoStore == true, "応答はno-store（拒否応答も）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "境界での拒否では何も書かない");
        Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("synthetic-failure") && !h.Logs.Text.Contains("冪等テーマ"), "ログへ入力値を出さない");
        Check((await ca.Post(Save, Req([New("new-1", Sentinel)]))).Code == 200 && !h.Logs.Text.Contains(Sentinel), "保存した値をログへ出さない");
        await h.Db(async d => Check(!(await d.Audits.AsNoTracking().Select(a => a.Id + a.EntityId).ToListAsync()).Any(x => x.Contains(Sentinel)), "監査に保存した値を書かない"));

        // 画面デザイン：サイト既定へ保存でき、null（未設定）へ戻せる。版は他の項目と同じく保存ごとに+1。
        var v0 = await SiteVersion(ca);
        var sharp = await ca.Post(Save, Req(null, null, SiteTheme(v0, null, null, null, "sharp")));
        Check(sharp.Code == 200 && Str(sharp.Json().GetProperty("site"), "style") == "sharp" && SiteVer(sharp) == v0 + 1 && (await ca.Get(Editor)).Json().GetProperty("site").GetProperty("style").GetString() == "sharp", "サイト既定の画面デザインを保存でき、編集用読取へ反映（版+1）");
        var unstyled = await ca.Post(Save, Req(null, null, SiteTheme(v0 + 1)));
        Check(unstyled.Code == 200 && unstyled.Json().GetProperty("site").GetProperty("style").ValueKind == JsonValueKind.Null && SiteVer(unstyled) == v0 + 2, "画面デザインをnull（未設定＝A）へ戻せる");
    }

    // 参照（個人設定・イベント・サイト既定）がある間は削除できない。拒否では何も書かず、他の変更（新規・更新・サイト既定の変更）も巻き戻す。
    static async Task RunInUseAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "iu-admin"); var general = await h.SeedUser("iu-general"); var general2 = await h.SeedUser("iu-general2");
        var (ca, _) = await h.Login(admin);
        var presets = (await ca.Get(CreationEditor)).Json();
        var created = await ca.Post(Create, new Dictionary<string, object?>
        {
            ["operationId"] = Op(), ["title"] = "参照検査イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        var eventId = created.Json().GetProperty("id").GetString()!;
        var made = await ca.Post(Save, Req([New("new-1", "個人用"), New("new-2", "イベント用"), New("new-3", "複数参照"), New("new-4", "未使用")]));
        var forUser = IdOf(made, "new-1"); var forEvent = IdOf(made, "new-2"); var forBoth = IdOf(made, "new-3"); var unused = IdOf(made, "new-4");
        await h.Db(async d =>
        {
            d.UserThemePreferences.Add(new UserThemePreference { UserId = general.Id, ThemeId = forUser, Mode = 2, RowVersion = 1 });
            d.UserThemePreferences.Add(new UserThemePreference { UserId = general2.Id, ThemeId = forBoth, Mode = null, RowVersion = 1 });
            d.EventThemePreferences.Add(new EventThemePreference { EventId = eventId, ThemeId = forEvent, Mode = null, RowVersion = 1 });
            await d.SaveChangesAsync();
        });
        var g = await ca.Get(Editor);
        Check(Theme(g, forUser).GetProperty("inUse").GetBoolean() && Theme(g, forEvent).GetProperty("inUse").GetBoolean() && Theme(g, forBoth).GetProperty("inUse").GetBoolean() && !Theme(g, unused).GetProperty("inUse").GetBoolean(), "他の利用者の個人設定・イベントの参照も inUse になる");
        // 個人設定の行が両方NULL（継承）なら参照ではない。
        await h.Db(async d => { var p = await d.UserThemePreferences.SingleAsync(x => x.UserId == general2.Id); p.ThemeId = null; p.RowVersion = 2; await d.SaveChangesAsync(); });
        Check(!Theme(await ca.Get(Editor), forBoth).GetProperty("inUse").GetBoolean(), "個人設定がテーマ未選択（NULL）なら参照ではない");
        await h.Db(async d => { var p = await d.UserThemePreferences.SingleAsync(x => x.UserId == general2.Id); p.ThemeId = forBoth; p.RowVersion = 3; await d.SaveChangesAsync(); });
        await h.Db(async d => { var p = await d.EventThemePreferences.SingleAsync(x => x.EventId == eventId); p.ThemeId = forEvent; await d.SaveChangesAsync(); });
        var siteSet = await ca.Post(Save, Req(null, null, SiteTheme(0, forBoth, null, "light")));
        Check(siteSet.Code == 200, "（前提）サイト既定に複数参照のテーマを設定");
        var version = async (string id) => Theme(await ca.Get(Editor), id).GetProperty("version").GetInt64();

        var snapshot = await RoleChecks.All(h);
        async Task<string[]> Layers(Resp r) => r.Json().GetProperty("layers").EnumerateArray().Select(x => x.GetString()!).ToArray();
        var d1 = await ca.Post(Save, Req(null, [Del(forUser, await version(forUser))]));
        Check(d1.Code == 409 && Code(d1) == "themeInUse" && Str(d1.Json(), "id") == forUser && (await Layers(d1)).SequenceEqual(["user"]) && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "個人設定が参照するテーマは409 themeInUse（layers=user・何も書かない）");
        var d2 = await ca.Post(Save, Req(null, [Del(forEvent, await version(forEvent))]));
        Check(d2.Code == 409 && (await Layers(d2)).SequenceEqual(["event"]) && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "イベントが参照するテーマは409 themeInUse（layers=event）");
        var d3 = await ca.Post(Save, Req(null, [Del(forBoth, await version(forBoth))]));
        Check(d3.Code == 409 && (await Layers(d3)).SequenceEqual(["user", "site"]) && d3.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["code", "error", "id", "layers"]) && !d3.Body.Contains(general.Id) && !d3.Body.Contains(eventId), "複数の層から参照されるテーマはlayersに全て（固定語彙のみ・利用者ID・イベントIDを出さない）");
        // 全巻き戻し：同じ要求の新規・更新・サイト既定の変更・他の削除は、1件でも使用中なら全て取り消す。
        var mixed2 = await ca.Post(Save, Req([New("new-1", "巻き戻し新規"), Edit(unused, await version(unused), "巻き戻し更新")], [Del(forUser, await version(forUser))], SiteTheme(1, null, "new-1", "dark")));
        Check(mixed2.Code == 409 && Code(mixed2) == "themeInUse" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "新規・更新・サイト既定の変更と同時の使用中テーマの削除は409で全て巻き戻る（途中で書いたサイト既定・新規も残らない）");
        // 参照を外せば削除できる（個人設定 → NULL）。
        await h.Db(async d => { var p = await d.UserThemePreferences.SingleAsync(x => x.UserId == general.Id); p.ThemeId = null; p.RowVersion = 2; await d.SaveChangesAsync(); });
        Check((await ca.Post(Save, Req(null, [Del(forUser, await version(forUser))]))).Code == 200, "参照が外れたテーマは削除できる");
        // 使用中の削除が拒否された後も、サイト既定を外す（同じ要求で別テーマへ）なら削除できる。
        var both = await ca.Post(Save, Req(null, [Del(forBoth, await version(forBoth))], SiteTheme(1, "blue")));
        Check(both.Code == 409 && (await Layers(both)).SequenceEqual(["user"]), "サイト既定から外しても個人設定の参照が残れば409（layers=user）");
        snapshot = await RoleChecks.All(h);

        // 参照を作る側（別接続）との競合：削除が先なら参照の保存は外部キーで失敗し、参照が先なら削除は409。どちらでも宙に浮いた参照は残らない。
        for (var i = 0; i < 8; i++)
        {
            var made2 = await ca.Post(Save, Req([New("new-1", "競合" + i)]));
            var id = IdOf(made2, "new-1");
            var ver = await version(id);
            var deleteTask = ca.Post(Save, Req(null, [Del(id, ver)]));
            var insertTask = Task.Run(async () =>
            {
                try { await h.Db(async d => { var p = await d.UserThemePreferences.SingleAsync(x => x.UserId == general.Id); p.ThemeId = id; p.RowVersion++; await d.SaveChangesAsync(); }); return true; }
                catch (Exception e) when (e is DbUpdateException or Microsoft.Data.Sqlite.SqliteException) { return false; }
            });
            var del = await deleteTask; var inserted = await insertTask;
            var exists = await h.Db(d => d.ThemeCatalogEntries.AnyAsync(t => t.Id == id));
            var referenced = await h.Db(d => d.UserThemePreferences.AnyAsync(p => p.ThemeId == id));
            Check((del.Code == 200 && !exists && !referenced && !inserted) || (del.Code == 409 && Code(del) == "themeInUse" && exists && referenced && inserted),
                $"削除と参照の同時実行でも宙に浮いた参照は残らない（{i}）。実際：{del.Code} exists={exists} referenced={referenced} inserted={inserted}");
            await h.Db(async d => { var p = await d.UserThemePreferences.SingleAsync(x => x.UserId == general.Id); p.ThemeId = null; p.RowVersion++; await d.SaveChangesAsync(); });
        }

        // 外部キー制約の最終防御：確認の後に参照が現れる（トリガーで再現）と、削除は制約違反で失敗し409 themeInUse・全体を巻き戻す。
        var victim = IdOf(await ca.Post(Save, Req([New("new-1", "制約違反")])), "new-1");
        var victimVersion = await version(victim);
        snapshot = await RoleChecks.All(h);
        await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER th_fk_race BEFORE DELETE ON ThemeCatalogEntries BEGIN UPDATE UserThemePreferences SET ThemeId = OLD.Id WHERE UserId = '{general.Id}'; END;"));
        var fk = await ca.Post(Save, Req(null, [Del(victim, victimVersion)], SiteTheme(await SiteVersion(ca), "blue", null, null)));
        await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER th_fk_race;"));
        Check(fk.Code == 409 && Code(fk) == "themeInUse" && Str(fk.Json(), "id") == victim && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "削除の時点で外部キー制約に反すると409 themeInUse（全体を巻き戻す）。実際：" + fk.Code + " " + Code(fk) + " " + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
    }

    static async Task<long> SiteVersion(Client c) => (await c.Get(Editor)).Json().GetProperty("site").GetProperty("version").GetInt64();

    // 件数：カスタムは40件まで。
    static async Task RunLimitsOfCountAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "ct-admin"); var (c, _) = await h.Login(admin);
        var snapshot = await RoleChecks.All(h);
        var over = await c.Post(Save, Req(Enumerable.Range(1, 41).Select(i => (object)New("new-" + i, "テーマ" + i)).ToArray()));
        Check(over.Code == 400 && Code(over) == "count" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "1回の要求で41件は400 count（何も書かない）");
        var ok = await c.Post(Save, Req(Enumerable.Range(1, 40).Select(i => (object)New("new-" + i, "テーマ" + i)).ToArray()));
        Check(ok.Code == 200 && Themes(ok).Count(t => !t.GetProperty("builtIn").GetBoolean()) == 40 && Themes(ok).Length == 50, "ちょうど40件は可（組み込みは件数に含めない）");
        var one = await c.Post(Save, Req([New("new-1", "41件目")]));
        Check(one.Code == 400 && Code(one) == "count", "41件目は400 count");
        var swap = await c.Post(Save, Req([New("new-1", "入れ替え")], [Del(Str(Themes(ok).Last(), "id"), Themes(ok).Last().GetProperty("version").GetInt64())]));
        Check(swap.Code == 200 && Themes(swap).Count(t => !t.GetProperty("builtIn").GetBoolean()) == 40, "同じ要求で1件削除して1件作れば40件のまま可");
        var edit = await c.Post(Save, Req([Edit(Str(Themes(swap).Last(), "id"), Themes(swap).Last().GetProperty("version").GetInt64(), "更新は件数に影響しない")]));
        Check(edit.Code == 200, "40件でも更新はできる");
    }

    // 競合：複数の接続（別々のDbContext）が同じ期待版・同じ名前で同時に保存する。
    static async Task RunConcurrencyAsync()
    {
        await using var h = await Harness.StartAsync();
        var a = await RoleChecks.Admin(h, "cc-a"); var b = await RoleChecks.Admin(h, "cc-b");
        var (ca, _) = await h.Login(a); var (cb, _) = await h.Login(b);
        await cb.Csrf(); // 並列の最初の要求がCSRFトークンの取得を競合しないよう先に取得する
        var made = await ca.Post(Save, Req([New("new-1", "競合テーマ")]));
        var id = IdOf(made, "new-1");
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? ca : cb).Post(Save, Req([Edit(id, 1, "競合" + i)]))));
        Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 409 && Code(r) == "themeVersion") == 19 && Theme(await ca.Get(Editor), id).GetProperty("version").GetInt64() == 2,
            "同じ期待版の20並列で成功1件・残り19件は409 themeVersion・版は+1だけ。実際：" + string.Join(",", results.Select(r => r.Code)));
        var names = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => (i % 2 == 0 ? ca : cb).Post(Save, Req([New("new-1", "同名の新規")]))));
        Check(names.Count(r => r.Code == 200) == 1 && names.Count(r => r.Code == 400 && Code(r) == "duplicate") == 9 && Themes(await ca.Get(Editor)).Count(t => Str(t, "name") == "同名の新規") == 1, "同名の新規を同時に作っても1件だけ（残りは400 duplicate）");
        var cur = Theme(await ca.Get(Editor), id).GetProperty("version").GetInt64();
        var site = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => (i % 2 == 0 ? ca : cb).Post(Save, Req(null, null, SiteTheme(0, i % 2 == 0 ? "green" : "blue")))));
        Check(site.Count(r => r.Code == 200) == 1 && site.Count(r => r.Code == 409 && Code(r) == "siteVersion") == 9 && await SiteVersion(ca) == 1, "サイト既定の同時保存も成功1件・残りは409 siteVersion");
        var delRace = await Task.WhenAll(new[] { ca, cb, ca, cb }.Select(c => c.Post(Save, Req(null, [Del(id, cur)]))));
        Check(delRace.Count(r => r.Code == 200) == 1 && delRace.Count(r => r.Code == 409 && Code(r) == "themeVersion") == 3, "同じテーマの同時削除は成功1件・残りは409 themeVersion");
        var rows = await h.Db(d => d.Audits.AsNoTracking().CountAsync(x => x.Id.StartsWith("thm:")));
        Check(rows == 1 + 1 + 1 + 1 + 1, "監査は成功した保存の数だけ（作成・更新・作成・サイト既定・削除）。実際：" + rows);
    }

    // 途中失敗の巻き戻し（トリガー注入）：どの表・どの段階で失敗しても全体が元に戻り、500は固定文言。
    static async Task RunRollbackAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "rb-admin"); var (c, _) = await h.Login(admin);
        var seeded = await c.Post(Save, Req([New("new-1", "既存A"), New("new-2", "既存B")], null, SiteTheme(0, "green", null, "light")));
        var a = IdOf(seeded, "new-1"); var b = IdOf(seeded, "new-2");
        async Task Trigger(string table, string kind, string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE {kind} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));
        // 新規・更新・サイト既定の変更・削除・監査を全て含む要求。
        Dictionary<string, object?> Big() => Req([New("new-1", "失敗新規"), Edit(a, 1, "失敗更新")], [Del(b, 1)], SiteTheme(1, null, "new-1", "dark"));
        foreach (var (table, kind, name) in new[]
        {
            ("Audits", "INSERT", "t_fail_audit"), ("ThemeCatalogEntries", "INSERT", "t_fail_theme_insert"), ("ThemeCatalogEntries", "UPDATE", "t_fail_theme_update"),
            ("ThemeCatalogEntries", "DELETE", "t_fail_theme_delete"), ("SiteThemePreferences", "UPDATE", "t_fail_site_update")
        })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, kind, name);
            var failed = await c.Post(Save, Big());
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", $"{table}の{kind}が失敗すると500で全テーブル不変。実際：{failed.Code} {RoleChecks.Changed(before, await RoleChecks.All(h))}");
            Check(!failed.Body.Contains("synthetic-failure") && failed.Json().GetProperty("error").GetString() == "保存できませんでした。時間をおいて再度お試しください。", "失敗の応答は固定文言で、例外本文を出さない");
            await Drop(name);
        }
        // 行なしのサイト既定のINSERTの失敗。
        await using (var fresh = await Harness.StartAsync())
        {
            var adm = await RoleChecks.Admin(fresh, "rb-admin2"); var (c2, _) = await fresh.Login(adm);
            await fresh.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER t_fail_site_insert BEFORE INSERT ON SiteThemePreferences BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
            var before = await RoleChecks.All(fresh);
            var failed = await c2.Post(Save, Req([New("new-1", "失敗新規")], null, SiteTheme(0, null, "new-1")));
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(fresh)) == "", "サイト既定のINSERTが失敗すると500で全テーブル不変（同じ要求の新規も残らない）");
        }
        var ok = await c.Post(Save, Big());
        Check(ok.Code == 200 && Themes(ok).Any(t => Str(t, "name") == "失敗新規"), "失敗は記録を残さず、同じ内容を保存し直せる");
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.ThemeSaveUserPermitLimit = 3))
        {
            var a = await RoleChecks.Admin(limited, "tl-a"); var b = await RoleChecks.Admin(limited, "tl-b");
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Save, Req([New("new-1", "流量" + i)]))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の流量制限（上限を超えると429）。実際：" + string.Join(",", codes));
            Check((await c2.Post(Save, Req([New("new-1", "別の利用者")]))).Code == 200, "別の利用者の枠は独立");
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Post(Save, Req([New("new-1", "窓が過ぎた")]))).Code == 200, "窓が過ぎれば再び通る");
            Check(new EventAdminOptions().ThemeSaveUserPermitLimit == 30 && new EventAdminOptions().Window == TimeSpan.FromMinutes(1), "既定は30回/分（暫定値）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 3))
        {
            var a = await RoleChecks.Admin(limited, "tl-ip"); var (c, _) = await limited.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Save, Req([New("new-1", "IP" + i)]))).Code);
            Check(codes[0] == 200 && codes.Count(x => x == 429) >= 1, "IP別の流量制限（既存の sem-event-admin。枠を超えると429）。実際：" + string.Join(",", codes));
        }
        await using (var product = await Harness.StartAsync(productReadLimit: true))
        {
            var a = await RoleChecks.Admin(product, "tl-read"); var (c, _) = await product.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 185; i++) codes.Add((await c.Get(Editor)).Code);
            Check(codes.Take(180).All(x => x == 200) && codes.Skip(180).All(x => x == 429), "編集用の読取は製品の読取流量制限（180回/分）に従う。実際の429の数：" + codes.Count(x => x == 429));
        }
    }
}
