using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;

// WP08-A：個人の配色（テーマ・明暗）の保存API。合成データ・一時SQLite・loopback HTTPS・偽の時計。実HTTP経路（境界→通常セッション→保存→既存の読取API）を通す。
var checks = 0;
void Check(bool value, string label) { if (!value) throw new Exception("検査失敗: " + label); checks++; }
const string Save = "/api/ui/appearance/personal", Editor = "/api/ui/appearance/editor", Resolved = "/api/ui/appearance";
const string Sentinel = "SENTINEL-APPEARANCE-EDIT-5c1e";

await using var h = await Harness.StartAsync();

Dictionary<string, object?> Body(long expected, string? themeId, string? mode, Action<Dictionary<string, object?>>? change = null)
{
    var body = new Dictionary<string, object?> { ["expectedVersion"] = expected, ["themeId"] = themeId, ["mode"] = mode, ["style"] = null };
    change?.Invoke(body);
    return body;
}
async Task<(string? Theme, int? Mode, long Ver)?> Row(string id) => await h.Db(async d =>
{
    var p = await d.UserThemePreferences.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == id);
    return p is null ? ((string? Theme, int? Mode, long Ver)?)null : (p.ThemeId, p.Mode, p.RowVersion);
});
async Task<string> Snapshot(string id) => JsonSerializer.Serialize(await Row(id));
string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
async Task<long> Version(Client c) => (await c.Get(Editor)).Json().GetProperty("version").GetInt64();

// ---- 認証：未認証・限定Cookie・失効 ------------------------------------------------------------
var alice = await h.SeedUser("alice");
var bob = await h.SeedUser("bob");
var anon = h.NewClient();
Check((await anon.Get(Editor)).Code == 401, "未認証の編集用読取は401");
Check((await anon.Post(Save, Body(0, "rose", "dark"))).Code == 401, "未認証の保存は401");
foreach (var kind in new[] { "enrollment", "recovery", "setup" })
{
    var limited = h.NewClient();
    Check((await limited.Get($"/test/limited-cookie/{kind}/{alice.Id}")).Code == 200, "限定Cookie準備 " + kind);
    limited.ResetCsrf();
    Check((await limited.Post(Save, Body(0, "rose", "dark"))).Code == 403, "限定Cookie(" + kind + ")の保存は403");
}
Check(await Row(alice.Id) is null, "（前提）拒否された保存で行は作られない");
var carolSeed = await h.SeedUser("carol");
var (carol, carolSession) = await h.Login(carolSeed);
Check((await carol.Get(Editor)).Code == 200, "通常セッションは編集用読取できる");
await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(carolSession), UserId = carolSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
Check((await carol.Post(Save, Body(0, "rose", "dark"))).Code == 401 && await Row(carolSeed.Id) is null, "失効後の保存は401で何も書かない");
var dave = await h.SeedUser("dave"); var (daveClient, _) = await h.Login(dave);
await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == dave.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
Check((await daveClient.Post(Save, Body(0, "rose", "dark"))).Code == 401 && await Row(dave.Id) is null, "SecurityStamp変更後は保存を拒否し何も書かない");
var erin = await h.SeedUser("erin"); var (erinClient, _) = await h.Login(erin);
await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == erin.Id); u.Enabled = false; await d.SaveChangesAsync(); });
Check((await erinClient.Post(Save, Body(0, "rose", "dark"))).Code == 401 && await Row(erin.Id) is null, "無効化された利用者は拒否");

// ---- 正常系：保存→既存の読取APIの合成結果へ反映 ----------------------------------------------------------
var (a, _) = await h.Login(alice);
var (b, _) = await h.Login(bob);
var ed0 = (await a.Get(Editor)).Json();
Check(ed0.GetProperty("version").GetInt64() == 0 && ed0.GetProperty("color").ValueKind == JsonValueKind.Null && ed0.GetProperty("mode").ValueKind == JsonValueKind.Null, "初期は行なし＝版0・色もモードも未選択（継承）");
var first = await a.Post(Save, Body(0, "rose", "dark"));
Check(first.Code == 200 && first.Json().GetProperty("version").GetInt64() == 1 && first.Json().GetProperty("themeId").GetString() == "rose" && first.Json().GetProperty("mode").GetString() == "dark", "初回保存は200・版1・保存値を返す");
Check(first.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["mode", "style", "themeId", "version"]), "保存応答は版・テーマ・モード・デザインだけ");
Check(await Row(alice.Id) is ("rose", 2, 1), "DBへテーマ・モード(2＝dark)・版1");
var ed1 = (await a.Get(Editor)).Json();
Check(ed1.GetProperty("version").GetInt64() == 1 && ed1.GetProperty("color").GetString() == "rose" && ed1.GetProperty("mode").GetString() == "dark", "編集用読取は保存後の値と版");
var r1 = (await a.Get(Resolved)).Json();
Check(r1.GetProperty("mode").GetString() == "dark" && r1.GetProperty("palette").GetString() == "green" && r1.GetProperty("colors").GetProperty("accent").GetString() == "#A14365", "既存の読取APIの合成結果へ反映（rose・dark）");
Check(r1.GetProperty("actorId").GetString() == alice.Id, "合成結果は本人");
var second = await a.Post(Save, Body(1, "blue", "light"));
var r2 = (await a.Get(Resolved)).Json();
Check(second.Code == 200 && second.Json().GetProperty("version").GetInt64() == 2 && r2.GetProperty("palette").GetString() == "blue" && r2.GetProperty("mode").GetString() == "light" && r2.GetProperty("colors").ValueKind == JsonValueKind.Null, "更新は版+1で、固定mockの基本色blue・lightとして解決");
var modeOnly = await a.Post(Save, Body(2, null, "system"));
var r3 = (await a.Get(Resolved)).Json();
Check(modeOnly.Code == 200 && modeOnly.Json().GetProperty("themeId").ValueKind == JsonValueKind.Null && r3.GetProperty("palette").GetString() == "green" && r3.GetProperty("mode").GetString() == "system", "色とモードは独立（モードだけ明示、色は既定へ）");
foreach (var id in new[] { "green", "blue", "purple", "amber", "rose", "teal", "slate", "navy", "coral", "mono" })
{
    var ver = await Version(a);
    Check((await a.Post(Save, Body(ver, id, "dark"))).Code == 200 && (await a.Get(Resolved)).Code == 200, "標準テーマ " + id + " を保存して読取できる");
}

// ---- 継承：個人が未設定ならサイトの層へ従う／取消で既定（サイト）へ戻る -------------------------------------------------
await h.Db(async d => { d.SiteThemePreferences.Add(new SiteThemePreference { Id = 1, ThemeId = "teal", Mode = 2 }); await d.SaveChangesAsync(); });
var vBeforeCancel = await Version(a);
var cancelled = await a.Post(Save, Body(vBeforeCancel, null, null));
var rc = (await a.Get(Resolved)).Json();
Check(cancelled.Code == 200 && cancelled.Json().GetProperty("version").GetInt64() == vBeforeCancel + 1 && cancelled.Json().GetProperty("themeId").ValueKind == JsonValueKind.Null && cancelled.Json().GetProperty("mode").ValueKind == JsonValueKind.Null, "取消（null,null）は200で版を進める");
Check(rc.GetProperty("mode").GetString() == "dark" && rc.GetProperty("colors").GetProperty("accent").ValueKind == JsonValueKind.String, "取消後はサイトの層（teal・dark）へ戻る");
var cancelledRow = await Row(alice.Id);
var cv = cancelledRow?.Ver ?? -1;
Check(cancelledRow is (null, null, _) && cv == vBeforeCancel + 1, "取消は行を残して両方NULL・版は戻さない");
var edc = (await a.Get(Editor)).Json();
Check(edc.GetProperty("color").ValueKind == JsonValueKind.Null && edc.GetProperty("mode").ValueKind == JsonValueKind.Null && edc.GetProperty("version").GetInt64() == cv, "取消後の編集用読取は未選択・版を保持");
Check((await a.Post(Save, Body(vBeforeCancel, "rose", "light"))).Code == 409, "取消前の古い版での保存は409（版が戻らず、ABAで上書きされない）");
Check((await a.Post(Save, Body(cv, null, null))).Code == 200, "取消済みからの再取消も版を進めて200");
await h.Db(async d => { d.SiteThemePreferences.RemoveRange(d.SiteThemePreferences); await d.SaveChangesAsync(); });

// ---- 入力検査 ----------------------------------------------------------------------------------
var av = await Version(a); var aSnap = await Snapshot(alice.Id);
var unknown = await a.Post(Save, Body(av, "no-such-theme", "dark"));
Check(unknown.Code == 400 && Code(unknown) == "themeId" && !unknown.Body.Contains("no-such-theme"), "存在しないthemeIdは400（入力値は返さない）");
foreach (var bad in new[] { "", "Rose", "ro se", "-rose", "rose-", "ro--se", new string('a', 65), "日本語", "rose\n", "../etc", "<img src=x>" })
{
    var r = await a.Post(Save, Body(av, bad, "dark"));
    Check(r.Code == 400 && Code(r) == "themeId", "不正なthemeId「" + bad.Replace("\n", "\\n") + "」は400");
}
foreach (var bad in new object?[] { "auto", "Dark", "", 0, 1, 2, true, new[] { "dark" } })
    Check((await a.Post(Save, Body(av, "rose", null, x => x["mode"] = bad))).Code == 400, "範囲外・型違いのmode " + JsonSerializer.Serialize(bad) + " は400");
Check((await a.Post(Save, Body(av, "rose", null, x => x["themeId"] = 5))).Code == 400, "数値のthemeIdは400");
Check((await a.Post(Save, Body(av, "rose", null, x => x["themeId"] = new[] { "rose" }))).Code == 400, "配列のthemeIdは400");
foreach (var (label, value) in new (string, object?)[] { ("負の版", -1), ("小数の版", 1.5), ("文字列の版", "1"), ("nullの版", null), ("巨大な版", long.MaxValue) })
    Check((await a.Post(Save, Body(av, "rose", "dark", x => x["expectedVersion"] = value))).Code == 400, label + "は400");
Check(aSnap == await Snapshot(alice.Id), "拒否された入力では何も書かない");
// 画面デザイン（style）：個人の層の保存と、読取APIの合成（個人→サイト→既定のsoft）。
{
    var ed = (await a.Get(Editor)).Json();
    var v = ed.GetProperty("version").GetInt64();
    Check(ed.GetProperty("style").ValueKind == JsonValueKind.Null && (await a.Get(Resolved)).Json().GetProperty("style").GetString() == "soft", "デザイン未設定は読取でsoft（既定のA）");
    foreach (var name in new[] { "clean", "tonal", "sharp", "soft" })
    {
        var saved = await a.Post(Save, Body(v, null, null, x => x["style"] = name));
        Check(saved.Code == 200 && saved.Json().GetProperty("style").GetString() == name && (await a.Get(Resolved)).Json().GetProperty("style").GetString() == name, "style " + name + " は保存でき読取APIへ反映");
        v++;
    }
    foreach (var bad in new object?[] { "round", "", 1, true, "CLEAN" })
        Check((await a.Post(Save, Body(v, null, null, x => x["style"] = bad))).Code == 400, "範囲外・型違いのstyle " + JsonSerializer.Serialize(bad) + " は400");
    Check((await a.Send(HttpMethod.Post, Save, JsonSerializer.Serialize(Body(v, null, null, x => x.Remove("style"))))).Code == 400, "欠落したstyleは400");
    var cleared = await a.Post(Save, Body(v, null, null));
    Check(cleared.Code == 200 && (await a.Get(Resolved)).Json().GetProperty("style").GetString() == "soft", "styleをnullで保存すると継承（未設定＝soft）へ戻る");
}
foreach (var mode in new[] { "system", "light", "dark" })
{
    var v = await Version(a);
    Check((await a.Post(Save, Body(v, "rose", mode))).Code == 200 && (await a.Get(Resolved)).Json().GetProperty("mode").GetString() == mode, "mode " + mode + " は保存でき読取APIへ反映");
}
Check((await a.Post(Save, Body(await Version(a), null, "dark"))).Code == 200 && (await a.Post(Save, Body(await Version(a), "rose", null))).Code == 200, "色だけ・モードだけの保存も可");

// ---- 版競合・再送・同時保存 ----------------------------------------------------------------------
var gina = await h.SeedUser("gina"); var (g, _) = await h.Login(gina);
Check((await g.Post(Save, Body(0, "purple", "light"))).Code == 200, "（前提）版0から保存");
var conflict = await g.Post(Save, Body(0, "teal", "dark"));
Check(conflict.Code == 409 && conflict.Json().GetProperty("currentVersion").GetInt64() == 1 && await Row(gina.Id) is ("purple", 1, 1), "古い版は409でcurrentVersionを返し、保存値は不変");
Check((await g.Post(Save, Body(5, "teal", "dark"))).Code == 409, "先の版（行より進んだ値）も409");
Check((await g.Post(Save, Body(1, "teal", "dark"))).Code == 200 && await Row(gina.Id) is ("teal", 2, 2), "（前提）版1から保存して版2");
var replay = await g.Post(Save, Body(1, "teal", "dark"));
Check(replay.Code == 200 && replay.Json().GetProperty("version").GetInt64() == 2 && await Row(gina.Id) is ("teal", 2, 2), "同じ内容の再送は200で版を進めない");
Check((await g.Post(Save, Body(1, "teal", "light"))).Code == 409 && (await g.Post(Save, Body(1, null, "dark"))).Code == 409, "内容が違う再送は409");
Check((await g.Post(Save, Body(0, "teal", "dark"))).Code == 409, "期待値が2以上古い再送は409");
var hana = await h.SeedUser("hana"); var (hc, _) = await h.Login(hana);
await hc.Csrf();
long hv = 0;
for (var round = 0; round < 5; round++)
{
    var themes = new[] { "rose", "teal", "slate", "navy" };
    var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => hc.Post(Save, Body(hv, themes[i], "dark"))));
    var ok = results.Where(r => r.Code == 200).ToArray(); var conflicts = results.Where(r => r.Code == 409).ToArray();
    Check(ok.Length == 1 && conflicts.Length == 3, $"同時保存（{round + 1}回目）は成功1件・他は409（成功{ok.Length}／409 {conflicts.Length}）");
    Check(conflicts.All(c => c.Json().GetProperty("currentVersion").GetInt64() == hv + 1), "409はcurrentVersionを返す");
    hv++;
    Check(await Row(hana.Id) is (var t, 2, var v2) && v2 == hv && t == ok[0].Json().GetProperty("themeId").GetString(), "勝った保存だけが反映され版は1だけ進む");
}

// ---- IDOR・他人への影響なし -----------------------------------------------------------------------
var bobBefore = await Snapshot(bob.Id);
var bobResolvedBefore = (await b.Get(Resolved)).Body;
var bv = await Version(a);
var idor = await a.Post(Save, Body(bv, "coral", "light", x => x["userId"] = bob.Id));
Check(idor.Code == 400 && Code(idor) == "body", "リクエストにuserIdを含めると400");
Check((await a.Post(Save, Body(bv, "coral", "light", x => x["id"] = bob.Id))).Code == 400, "リクエストにidを含めると400");
Check((await a.Post(Save, Body(bv, "coral", "light", x => x["actorId"] = bob.Id))).Code == 400, "リクエストにactorIdを含めると400");
Check((await a.Send(HttpMethod.Post, Save + "/" + bob.Id, JsonSerializer.Serialize(Body(bv, "coral", "light")))).Code is 404 or 405, "対象IDを経路へ置く入口は無い");
Check((await a.Post(Save, Body(bv, "coral", "light"))).Code == 200 && bobBefore == await Snapshot(bob.Id) && bobResolvedBefore == (await b.Get(Resolved)).Body, "保存は本人の行だけに作用し、他人の行・他人の読取は不変");
Check((await b.Post(Save, Body(0, "mono", "light"))).Code == 200 && (await a.Get(Resolved)).Json().GetProperty("palette").GetString() == "green" && (await Row(alice.Id)) is ("coral", 1, _), "他人の保存は自分の設定・読取に影響しない");
Check((await b.Get(Editor)).Json().GetProperty("actorId").GetString() == bob.Id && !(await b.Get(Editor)).Body.Contains(alice.Id), "編集用読取に他人のIDを含めない");

// ---- ロールバック（トリガー注入） -----------------------------------------------------------------------
var ivy = await h.SeedUser("ivy"); var (ic, _) = await h.Login(ivy);
Check((await ic.Post(Save, Body(0, "rose", "dark"))).Code == 200, "（前提）元の値を保存");
var ivyBefore = await Snapshot(ivy.Id);
await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_theme_update BEFORE UPDATE ON UserThemePreferences BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
var failed = await ic.Post(Save, Body(1, "teal", "light"));
Check(failed.Code == 500 && ivyBefore == await Snapshot(ivy.Id), "更新の失敗は500で保存値・版を変えない");
Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains("teal"), "失敗の応答に例外本文・入力値を出さない");
await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_theme_update;"));
Check((await ic.Post(Save, Body(1, "teal", "light"))).Code == 200 && await Row(ivy.Id) is ("teal", 1, 2), "失敗後も同じ期待値で保存できる");

// ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・余分な項目 -----------------------------------------
var ver0 = await Version(a); var snap = await Snapshot(alice.Id);
string Json(long v) => JsonSerializer.Serialize(Body(v, "slate", "dark"));
Check((await a.Send(HttpMethod.Post, Save, Json(ver0), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
Check((await a.Send(HttpMethod.Post, Save, Json(ver0), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
Check((await a.Send(HttpMethod.Post, Save, Json(ver0), origin: "https://evil.invalid")).Code == 403, "別Originは403");
Check((await a.Send(HttpMethod.Post, Save, Json(ver0), sendOrigin: false)).Code == 403, "Origin無しは403");
Check((await a.Send(HttpMethod.Post, Save + "?x=1", Json(ver0))).Code == 400, "クエリ文字列は400");
Check((await a.Send(HttpMethod.Post, Save, Json(ver0), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
Check((await a.Send(HttpMethod.Post, Save, new string('x', 4 * 1024 + 1))).Code == 413, "本文4KiB超は413");
Check((await a.Send(HttpMethod.Post, Save, "{")).Code == 400, "不正JSONは400");
Check((await a.Send(HttpMethod.Post, Save, "[]")).Code == 400, "配列ルートは400");
Check((await a.Send(HttpMethod.Post, Save, Json(ver0).Replace("\"mode\"", "\"themeId\":\"dup\",\"mode\""))).Code == 400, "重複項目は400");
Check((await a.Send(HttpMethod.Post, Save, JsonSerializer.Serialize(Body(ver0, "slate", "dark", x => x.Remove("mode"))))).Code == 400, "欠落した項目は400");
Check((await a.Send(HttpMethod.Post, Save, JsonSerializer.Serialize(Body(ver0, "slate", "dark", x => x["extra"] = 1)))).Code == 400, "余分な項目は400");
Check((await a.Send(HttpMethod.Get, Save, sendOrigin: false, csrfHeader: false)).Code == 405, "保存の経路はGETで405");
Check(snap == await Snapshot(alice.Id), "境界で拒否された要求は何も書かない");
Check((await a.Send(HttpMethod.Get, Editor + "?x=1", sendOrigin: false, csrfHeader: false)).Code == 400 && (await a.Post(Editor, new { })).Code == 405, "編集用読取のクエリ拒否・POST拒否（既存契約）");
var noStore = await a.Http.PostAsync(Save, null);
Check(noStore.Headers.CacheControl?.NoStore == true, "保存応答はno-store（拒否応答も）");
var okResp = await a.Send(HttpMethod.Post, Save, Json(ver0));
Check(okResp.Code == 200, "（前提）境界検査後も通常の経路は生きている");

// ---- 流量制限（ユーザー別） -------------------------------------------------------------------------
await using (var limited = await Harness.StartAsync(o => o.UserPermitLimit = 3))
{
    var (lc, _) = await limited.Login(await limited.SeedUser("limit"));
    var codes = new List<int>();
    for (var i = 0; i < 5; i++) codes.Add((await lc.Post(Save, Body(i, "rose", "dark"))).Code);
    Check(codes.Take(3).All(c => c == 200) && codes.Skip(3).All(c => c == 429), "ユーザー別の流量制限（4回目から429）");
}
await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 2))
{
    var (lc, _) = await limited.Login(await limited.SeedUser("iplimit"));
    var codes = new List<int>();
    for (var i = 0; i < 4; i++) codes.Add((await lc.Post(Save, Body(i, "rose", "dark"))).Code);
    Check(codes.Take(2).All(c => c == 200) && codes.Skip(2).All(c => c == 429), "IP別の流量制限（3回目から429）");
}

// ---- ログ・応答に入力値を出さない／Auditsへ書かない ---------------------------------------------------------
var sentinelUser = await h.SeedUser("sentinel"); var (sc, _) = await h.Login(sentinelUser);
var rejected = await sc.Post(Save, Body(0, Sentinel.ToLowerInvariant(), "dark"));
var rejectedMode = await sc.Post(Save, Body(0, "rose", Sentinel));
Check((await sc.Post(Save, Body(0, "rose", "dark"))).Code == 200, "（前提）保存");
var conflictResp = await sc.Post(Save, Body(0, "teal", "dark"));
Check(rejected.Code == 400 && rejectedMode.Code == 400 && !rejected.Body.Contains(Sentinel.ToLowerInvariant()) && !rejectedMode.Body.Contains(Sentinel) && !conflictResp.Body.Contains("teal"), "拒否・競合の応答に入力値を出さない");
Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains(Sentinel.ToLowerInvariant()), "ログへ拒否された入力値を出さない");
Check(await h.Db(d => d.Audits.CountAsync()) == 0, "監査（Audits）へは書かない");
Check(!(await sc.Get(Editor)).Body.Contains("@example.invalid") && !(await sc.Get(Resolved)).Body.Contains("@example.invalid"), "読取にもメール等を出さない");


// ---- 画面CSSの上書き（個人・サイト）：検査規則・保存・分離・監査 ---------------------------------------------------
const string CssApi = "/api/ui/custom-css", CssPersonal = "/api/ui/custom-css/personal", CssSite = "/api/ui/custom-css/site";
Dictionary<string, object?> CssBody(long v, string css, bool on) => new() { ["expectedVersion"] = v, ["css"] = css, ["enabled"] = on };
foreach (var good in new[] { "body{background:#fff}", ".panel{border-radius:2px;padding:4px 8px}", "@media (max-width:600px){.panel{padding:2px}}", "@supports (display:grid){main{display:grid}}",
    "@keyframes pulse{from{opacity:.5}to{opacity:1}}", "html{scroll-behavior:smooth}", "/* 説明 */ .x{color:red}", ".a::after{content:\"ok\"}" })
    Check(CustomCssRules.Validate(good) is null, "許可するCSS: " + good);
foreach (var (bad, code) in new[] { ("a{background:url(https://x.invalid/a.png)}", "url"), ("a{background:URL( x )}", "url"), ("a{background:u/**/rl(x)}", "url"), ("a{background:image-set(x 1x)}", "url"), ("a{background:src(x)}", "url"),
    ("@import 'x.css';", "import"), ("@  import url(x);", "import"), ("@font-face{font-family:x}", "at-rule"), ("@namespace x;", "at-rule"), ("@charset 'x';", "script"),
    ("a{width:expression(alert(1))}", "script"), ("a{behavior:url(x.htc)}", "url"), ("a{-moz-binding:x}", "script"), ("a{background:javascript:x}", "script"), ("a{b:data:text/html,x}", "script"),
    ("a{color:red!important}", "important"), ("a{color:red ! IMPORTANT}", "important"), ("a{c\\6fl\\6fr:red}", "escape"), ("</style><script>", "markup"),
    ("a{color:red}}", "braces"), ("a{color:red", "braces"), ("a{content:\"x}", "quote"), ("/* 閉じていない", "comment"), ("a{color:red}*/", "comment"), ("a{color:red\u0001}", "control"),
    (new string('a', CustomCssRules.MaxLength + 1), "size") })
    Check(CustomCssRules.Validate(bad) == code, "拒否するCSS(" + code + "): " + (bad.Length > 40 ? bad[..40] : bad));
Check(CustomCssRules.Validate("a{}" + new string(' ', CustomCssRules.MaxLength - 3)) is null, "上限ちょうど（16384文字）は許可");

var cssAlice = await h.SeedUser("css-alice"); var cssBob = await h.SeedUser("css-bob"); var cssAdmin = await h.SeedUser("css-admin"); var cssAdmin2 = await h.SeedUser("css-admin2");
await h.Db(async d => { foreach (var id in new[] { cssAdmin.Id, cssAdmin2.Id }) (await d.Users.SingleAsync(x => x.Id == id)).IsAdmin = true; await d.SaveChangesAsync(); });
var (ca, _) = await h.Login(cssAlice); var (cb, _) = await h.Login(cssBob); var (cadm, _) = await h.Login(cssAdmin);
Check((await anon.Get(CssApi)).Code == 401 && (await anon.Post(CssPersonal, CssBody(0, "a{}", true))).Code == 401 && (await anon.Post(CssSite, CssBody(0, "a{}", true))).Code == 401, "未認証の読取・保存は401");
var cssFirst = (await ca.Get(CssApi)).Json();
Check(cssFirst.GetProperty("personal").GetProperty("version").GetInt64() == 0 && cssFirst.GetProperty("personal").GetProperty("css").GetString() == "" && !cssFirst.GetProperty("site").GetProperty("enabled").GetBoolean(), "初期は本文なし・無効・版0");
var cssOk = await ca.Post(CssPersonal, CssBody(0, ".panel{padding:3px}", true));
Check(cssOk.Code == 200 && cssOk.Json().GetProperty("version").GetInt64() == 1 && cssOk.Json().GetProperty("enabled").GetBoolean() && cssOk.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["css", "enabled", "version"]), "個人のCSSを保存でき、応答は本文・有効・版だけ");
var mine = (await ca.Get(CssApi)).Json();
Check(mine.GetProperty("personal").GetProperty("css").GetString() == ".panel{padding:3px}" && mine.GetProperty("personal").GetProperty("enabled").GetBoolean(), "保存した個人のCSSを読める");
var theirs = (await cb.Get(CssApi)).Json();
Check(theirs.GetProperty("personal").GetProperty("css").GetString() == "" && theirs.GetProperty("site").GetProperty("css").GetString() == "", "他の利用者・サイトへは影響しない（自分の画面だけ）");
Check((await ca.Post(CssPersonal, CssBody(0, ".panel{padding:3px}", true))).Code == 200 && (await ca.Get(CssApi)).Json().GetProperty("personal").GetProperty("version").GetInt64() == 1, "同じ内容の再送は同じ結果（版は増えない）");
Check((await ca.Post(CssPersonal, CssBody(0, ".other{}", true))).Code == 409, "古い版の保存は409");
var evil = await ca.Post(CssPersonal, CssBody(1, "a{background:url(" + Sentinel + ")}", true));
Check(evil.Code == 400 && Code(evil) == "url" && !evil.Body.Contains(Sentinel) && !h.Logs.Text.Contains(Sentinel), "危険な記法は400・固定コードだけで入力値を返さずログにも出さない");
Check((await ca.Post(CssPersonal, CssBody(1, "", true))).Code == 400 && Code(await ca.Post(CssPersonal, CssBody(1, "  ", true))) == "enabled", "本文が空のまま有効にはできない");
Check((await ca.Send(HttpMethod.Post, CssPersonal, JsonSerializer.Serialize(new Dictionary<string, object?> { ["expectedVersion"] = 1, ["css"] = "a{}" }))).Code == 400 && (await ca.Post(CssPersonal, new Dictionary<string, object?> { ["expectedVersion"] = 1, ["css"] = 1, ["enabled"] = true })).Code == 400, "欠落・型違いは400");
var off = await ca.Post(CssPersonal, CssBody(1, ".panel{padding:3px}", false));
var offRead = (await ca.Get(CssApi)).Json().GetProperty("personal");
Check(off.Code == 200 && !offRead.GetProperty("enabled").GetBoolean() && offRead.GetProperty("css").GetString() == ".panel{padding:3px}", "無効にしても本文は残る（直して再び有効にできる）");
Check((await ca.Post(CssPersonal, CssBody(2, "", false))).Code == 200 && (await ca.Get(CssApi)).Json().GetProperty("personal").GetProperty("css").GetString() == "", "空にして保存すると本文なしへ戻る");
Check((await ca.Get(Editor)).Json().GetProperty("version").GetInt64() == 3, "版は配色の保存と共通の行の版（保存ごとに+1）");
Check(await h.Db(d => d.Audits.CountAsync()) == 0, "個人のCSSは監査へ書かない（本人の設定は対象外）");

Check((await cb.Post(CssSite, CssBody(0, "a{}", true))).Code == 403 && (await cb.Get(CssApi)).Json().GetProperty("site").GetProperty("version").GetInt64() == 0, "一般利用者のサイトCSS保存は403で何も書かない");
var siteOk = await cadm.Post(CssSite, CssBody(0, ".hero{border-radius:0}", true));
Check(siteOk.Code == 200 && siteOk.Json().GetProperty("version").GetInt64() == 1, "全体管理者はサイトCSSを保存できる");
Check((await cb.Get(CssApi)).Json().GetProperty("site").GetProperty("css").GetString() == ".hero{border-radius:0}" && (await cb.Get(CssApi)).Json().GetProperty("site").GetProperty("enabled").GetBoolean(), "サイトのCSSは全員の読取に含まれる");
var audit = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == "SiteCustomCssChanged").ToListAsync());
Check(audit.Count == 1 && audit[0].ActorId == cssAdmin.Id && audit[0].EntityId == "site" && audit[0].Detail == "有効；" + ".hero{border-radius:0}".Length + "文字" && !JsonSerializer.Serialize(audit).Contains("hero"), "サイトCSSの変更を監査へ記録（本文は書かず、有効・無効と文字数だけ）");
Check(audit[0].BeforeState is not null && audit[0].AfterState is not null && !(audit[0].BeforeState + audit[0].AfterState).Contains("hero") && AuditState.Parse(audit[0].AfterState)?.Any(k => k.Key == "文字数") == true, "サイトCSSの監査に操作前後の状態データが残る（本文は入れず、有効・無効と文字数だけ）");
Check((await cadm.Post(CssSite, CssBody(0, "a{}", true))).Code == 409, "サイトの古い版は409（監査も増えない）");
var cssAdmin2Client = (await h.Login(cssAdmin2)).Client;
Check((await cadm.Post(CssSite, CssBody(1, "a{color:red!important}", true))).Code == 400 && (await cssAdmin2Client.Post(CssSite, CssBody(1, ".hero{border-radius:0}", false))).Code == 200, "サイトでも危険な記法は400・無効化は保存できる");
Check(await h.Db(d => d.Audits.CountAsync(x => x.Action == "SiteCustomCssChanged")) == 2, "監査は保存に成功した分だけ");
// 保存後に検査が強化された・DBが直接書き換えられた本文は、適用しない（無効として返し、本文は編集用に残す）。
await h.Db(async d => { var r = await d.SiteThemePreferences.SingleAsync(x => x.Id == 1); r.CustomCss = "a{background:url(x)}"; r.CustomCssEnabled = true; await d.SaveChangesAsync(); });
var tampered = (await cb.Get(CssApi)).Json().GetProperty("site");
Check(!tampered.GetProperty("enabled").GetBoolean() && tampered.GetProperty("css").GetString() == "a{background:url(x)}", "DB上の不正な本文は無効として返す");
await using (var limited = await Harness.StartAsync(o => o.UserPermitLimit = 2))
{
    var (lc, _) = await limited.Login(await limited.SeedUser("csslimit"));
    var codes = new List<int>();
    for (var i = 0; i < 4; i++) codes.Add((await lc.Post(CssPersonal, CssBody(i, "a{}", true))).Code);
    Check(codes.Take(2).All(c => c == 200) && codes.Skip(2).All(c => c == 429), "画面CSSの保存にもユーザー別の流量制限");
}

// ---- 表の行の高さ（アカウントに保存。どの端末でも同じ） ----------------------------------------------------------
const string DensApi = "/api/ui/table-density";
Dictionary<string, object?> DensBody(long v, object? d) => new() { ["expectedVersion"] = v, ["density"] = d };
var denAlice = await h.SeedUser("den-alice"); var denBob = await h.SeedUser("den-bob");
var (da, _) = await h.Login(denAlice); var (db2, _) = await h.Login(denBob);
Check((await anon.Get(DensApi)).Code == 401 && (await anon.Post(DensApi, DensBody(0, "compact"))).Code == 401, "表の行の高さ：未認証の読取・保存は401");
var d0 = (await da.Get(DensApi)).Json();
Check(d0.GetProperty("density").GetString() == "standard" && d0.GetProperty("version").GetInt64() == 0 && d0.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["density", "version"]), "表の行の高さ：初期は標準・版0");
var d1 = await da.Post(DensApi, DensBody(0, "compact"));
Check(d1.Code == 200 && d1.Json().GetProperty("density").GetString() == "compact" && d1.Json().GetProperty("version").GetInt64() == 1 && (await da.Get(DensApi)).Json().GetProperty("density").GetString() == "compact", "表の行の高さ：保存でき、読み直しても同じ（別の端末でも同じ）");
Check((await db2.Get(DensApi)).Json().GetProperty("density").GetString() == "standard", "表の行の高さ：他の利用者へは影響しない");
Check((await da.Post(DensApi, DensBody(0, "compact"))).Code == 200 && (await da.Get(DensApi)).Json().GetProperty("version").GetInt64() == 1, "表の行の高さ：同じ内容の再送は同じ結果（版は増えない）");
Check((await da.Post(DensApi, DensBody(0, "comfortable"))).Code == 409, "表の行の高さ：古い版の保存は409");
foreach (var (label, bad) in new (string, object?)[] { ("範囲外", "huge"), ("null", null), ("数値", 1), ("大文字", "Compact") })
{
    var r = await da.Post(DensApi, DensBody(1, bad));
    Check(r.Code == 400 && Code(r) == "density", "表の行の高さ：" + label + "は400 density");
}
Check((await da.Post(DensApi, new Dictionary<string, object?> { ["expectedVersion"] = 1 })).Code == 400 && (await da.Post(DensApi, new Dictionary<string, object?> { ["expectedVersion"] = 1, ["density"] = "standard", ["x"] = 1 })).Code == 400, "表の行の高さ：欠落・余分な項目は400");
var d2 = await da.Post(DensApi, DensBody(1, "standard"));
Check(d2.Code == 200 && d2.Json().GetProperty("version").GetInt64() == 2 && (await da.Get(DensApi)).Json().GetProperty("density").GetString() == "standard", "表の行の高さ：標準へ戻せる");
await h.Db(async d => { var r = await d.UserThemePreferences.SingleAsync(x => x.UserId == denAlice.Id); r.TableDensity = "bogus"; await d.SaveChangesAsync(); });
Check((await da.Get(DensApi)).Json().GetProperty("density").GetString() == "standard", "表の行の高さ：DB上の範囲外の値は標準として返す");

Console.WriteLine($"個人の配色保存API {checks}検査: 成功（合成データ・一時SQLiteのみ）");
