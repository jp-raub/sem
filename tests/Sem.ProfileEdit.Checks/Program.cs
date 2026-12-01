using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;

// WP06 PR①：プロフィール文面保存API。合成データ・一時SQLite・loopback HTTPS・偽の時計。実HTTP経路（境界→通常セッション→保存→読取API）を通す。
var checks = 0;
void Check(bool value, string label) { if (!value) throw new Exception("検査失敗: " + label); checks++; }
const string Edit = "/api/ui/profile/text", Editor = "/api/ui/profile/editor";
const string Sentinel = "SENTINEL-PROFILE-EDIT-9f3a";

await using var h = await Harness.StartAsync();
await h.Db(async d =>
{
    d.ProfileQuestions.AddRange(
        new ProfileQuestion { Id = "q-text", Text = "好きな曲", Type = "Text", SortOrder = 0 },
        new ProfileQuestion { Id = "q-yn", Text = "経験あり", Type = "YesNo", SortOrder = 1 },
        new ProfileQuestion { Id = "q-text2", Text = "ひとこと", Type = "Text", SortOrder = 2 },
        new ProfileQuestion { Id = "q-off", Text = "停止中の設問", Type = "Text", Enabled = false, SortOrder = 3 });
    await d.SaveChangesAsync();
});

int opSeq = 0;
Dictionary<string, object?> Body(long expected, Action<Dictionary<string, object?>>? change = null)
{
    var body = new Dictionary<string, object?>
    {
        ["operationId"] = "op-" + (++opSeq), ["expectedVersion"] = expected, ["displayName"] = "山田 太郎", ["reading"] = "やまだ たろう",
        ["callName"] = "たろう", ["icon"] = "🎸", ["social"] = Array.Empty<object>(), ["answers"] = Array.Empty<object>()
    };
    change?.Invoke(body);
    return body;
}
object[] Social(params (string S, string U)[] items) => items.Select(i => (object)new { service = i.S, url = i.U }).ToArray();
object[] Answers(params (string Id, string V)[] items) => items.Select(i => (object)new { id = i.Id, value = i.V }).ToArray();
async Task<(string Name, string Reading, string Call, string Icon, string Social, long Ver)> Row(string id) => await h.Db(async d =>
{
    var name = await d.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.DisplayName).SingleAsync();
    var p = await d.UserProfiles.AsNoTracking().SingleAsync(x => x.UserId == id);
    return (name, p.Reading, p.CallName, p.Icon, p.SocialJson, p.RowVersion);
});
Task<Dictionary<string, (string Value, string At)>> Stored(string id) => h.Db(async d =>
    await d.ProfileAnswers.AsNoTracking().Where(a => a.UserId == id).ToDictionaryAsync(a => a.QuestionId, a => (a.Value, a.UpdatedAt)));
async Task<string> Snapshot(string id)
{
    var r = await Row(id); var a = await Stored(id);
    return JsonSerializer.Serialize(new { r, a = a.OrderBy(x => x.Key).Select(x => new { x.Key, x.Value.Value, x.Value.At }) });
}
async Task<string> Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";

// ---- 認証：未認証・限定Cookie・失効 ------------------------------------------------------------
var alice = await h.SeedUser("alice");
var bob = await h.SeedUser("bob");
var anon = h.NewClient();
Check((await anon.Get(Editor)).Code == 401, "未認証の編集用取得は401");
Check((await anon.Post(Edit, Body(1))).Code == 401, "未認証の保存は401");
foreach (var kind in new[] { "enrollment", "recovery", "setup" })
{
    var limited = h.NewClient();
    Check((await limited.Get($"/test/limited-cookie/{kind}/{alice.Id}")).Code == 200, "限定Cookie準備 " + kind);
    limited.ResetCsrf();
    Check((await limited.Get(Editor)).Code == 403, "限定Cookie(" + kind + ")の編集用取得は403");
    Check((await limited.Post(Edit, Body(1))).Code == 403, "限定Cookie(" + kind + ")の保存は403");
}
var carolSeed = await h.SeedUser("carol");
var (carol, carolSession) = await h.Login(carolSeed);
Check((await carol.Get(Editor)).Code == 200, "通常セッションは編集用取得できる");
await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(carolSession), UserId = carolSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
Check((await carol.Get(Editor)).Code == 401 && (await carol.Post(Edit, Body(1))).Code == 401, "失効後は取得も保存も401");
var dave = await h.SeedUser("dave"); var (daveClient, _) = await h.Login(dave);
var daveBefore = await Snapshot(dave.Id);
await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == dave.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
Check((await daveClient.Post(Edit, Body(1))).Code == 401 && daveBefore == await Snapshot(dave.Id), "SecurityStamp変更後は保存を拒否し何も変えない");
var erin = await h.SeedUser("erin"); var (erinClient, _) = await h.Login(erin);
await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == erin.Id); u.Enabled = false; await d.SaveChangesAsync(); });
Check((await erinClient.Post(Edit, Body(1))).Code == 401, "無効化された利用者は拒否");

// ---- 編集用取得 ---------------------------------------------------------------------------------
var (a, _) = await h.Login(alice);
var (b, _) = await h.Login(bob);
await h.Db(async d => { d.ProfileAnswers.Add(new ProfileAnswer { UserId = alice.Id, QuestionId = "q-off", Value = "OLD_DISABLED", UpdatedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
var ed = await a.Get(Editor);
Check(ed.Code == 200, "編集用取得 200");
var edj = ed.Json();
Check(edj.GetProperty("id").GetString() == alice.Id && edj.GetProperty("textVersion").GetInt64() == 1 && edj.GetProperty("reading").GetString() == "ごうせい" && edj.GetProperty("icon").GetString() == "🎸", "本人の保存値と版を返す");
Check(edj.GetProperty("answers").GetArrayLength() == 3 && !ed.Body.Contains("q-off") && !ed.Body.Contains("OLD_DISABLED") && !ed.Body.Contains("停止中の設問"), "有効な設問だけ（停止中の設問・回答は出さない）");
Check(!ed.Body.Contains("registrations") && !ed.Body.Contains("hasImage") && edj.GetProperty("imageVersion").GetInt64() == 0, "公開用の登録一覧・画像有無を含めず、画像の版（imageVersion、画像が無ければ0）だけを持つ（画像APIはPR②）");
Check((await a.Send(HttpMethod.Get, Editor + "?x=1", sendOrigin: false, csrfHeader: false)).Code == 400, "クエリ文字列は400");
Check(ed.Body.Contains("\"answers\"") && edj.GetProperty("answers")[1].GetProperty("value").ValueKind == JsonValueKind.Null, "未回答はnull");
Check((await a.Send(HttpMethod.Get, Edit, sendOrigin: false, csrfHeader: false)).Code == 405, "保存の経路はGETで405");

// ---- 正常系：全項目の保存→読取APIで同じ値 ------------------------------------------------------------
var full = Body(1, x =>
{
    x["displayName"] = "  山田　太郎 <b>&amp;</b>  "; x["reading"] = "ﾔﾏﾀﾞ ヤマダ　タロウ"; x["callName"] = "ﾀﾛｳ たろう"; x["icon"] = "🎸";
    x["social"] = Social(("独自SNS", "https://example.invalid/a?x=1&y=2"), ("X", "http://example.invalid/b"));
    x["answers"] = Answers(("q-text", "<img src=x> 自由記述\n二行目"), ("q-yn", "NO"), ("q-off", "IGNORED_DISABLED"));
});
var saved = await a.Post(Edit, full);
Check(saved.Code == 200, "全項目の保存は200 " + saved.Code + saved.Body);
var sj = saved.Json();
Check(sj.GetProperty("version").GetInt64() == 2 && sj.GetProperty("displayName").GetString() == "山田　太郎 <b>&amp;</b>" && sj.GetProperty("reading").GetString() == "やまだ やまだ たろう" && sj.GetProperty("callName").GetString() == "タロウ たろう", "応答は正規化後の値（読み・呼称はNFKC、読みはカタカナ→ひらがな）");
Check(sj.GetProperty("skippedQuestions").GetArrayLength() == 1 && sj.GetProperty("skippedQuestions")[0].GetString() == "q-off", "停止中の設問IDだけをskippedQuestionsへ");
var row = await Row(alice.Id); var st = await Stored(alice.Id);
Check(row.Name == "山田　太郎 <b>&amp;</b>" && row.Ver == 2 && st["q-text"].Value == "<img src=x> 自由記述\n二行目" && st["q-yn"].Value == "NO", "表示名・設問回答も同じ保存で更新され、HTMLは加工せず文字として保存");
Check(st["q-off"].Value == "OLD_DISABLED" && st["q-off"].At == "2026-01-01T00:00:00.000Z", "停止中の設問の保存済み回答には触れない");
var own = (await a.Get($"/api/ui/profiles/{alice.Id}")).Json();
Check(own.GetProperty("displayName").GetString() == row.Name && own.GetProperty("reading").GetString() == row.Reading && own.GetProperty("callName").GetString() == row.Call && own.GetProperty("icon").GetString() == "🎸", "読取APIで同じ値（表示名・読み・呼称・絵文字）");
var readSocial = own.GetProperty("social");
Check(readSocial.GetArrayLength() == 2 && readSocial[0].GetProperty("service").GetString() == "独自SNS" && readSocial[0].GetProperty("url").GetString() == "https://example.invalid/a?x=1&y=2" && readSocial[1].GetProperty("url").GetString() == "http://example.invalid/b", "保存したSNSと読取APIの表示が一致（独自サービス名を保持）");
var readAnswers = own.GetProperty("answers");
Check(readAnswers[0].GetProperty("value").GetString() == "<img src=x> 自由記述\n二行目" && readAnswers[1].GetProperty("value").GetString() == "NO" && readAnswers[2].GetProperty("value").ValueKind == JsonValueKind.Null, "読取APIの回答（NOと未回答を区別）");
Check(!row.Social.Contains("\\u"), "SNS JSONは日本語を\\u表記にしない");
var ed2 = (await a.Get(Editor)).Json();
Check(ed2.GetProperty("textVersion").GetInt64() == 2 && ed2.GetProperty("displayName").GetString() == row.Name, "編集用取得は保存後の版と値");
// 他人向けの読取DTOに版・本人専用の項目が出ない
var seen = await b.Get($"/api/ui/profiles/{alice.Id}");
Check(seen.Code == 200 && !seen.Body.Contains("textVersion", StringComparison.OrdinalIgnoreCase) && !seen.Body.Contains("version", StringComparison.OrdinalIgnoreCase) && !seen.Body.Contains("skipped") && !seen.Body.Contains("IGNORED_DISABLED") && !seen.Body.Contains("OLD_DISABLED"), "他人向けの読取DTOに版・本人専用の項目が出ない");
Check(!(await a.Get($"/api/ui/profiles/{alice.Id}")).Body.Contains("version", StringComparison.OrdinalIgnoreCase), "本人の読取DTOにも版は出ない（既存の挙動を変えない）");

// ---- 正規化と検証 -------------------------------------------------------------------------------
long v = 2;
async Task<Resp> Try(Action<Dictionary<string, object?>> change)
{
    var r = await a.Post(Edit, Body(v, change));
    if (r.Code == 200) v = r.Json().GetProperty("version").GetInt64();
    return r;
}
async Task Reject(string label, string field, Action<Dictionary<string, object?>> change)
{
    var before = await Snapshot(alice.Id);
    var r = await Try(change);
    Check(r.Code == 400 && await Code(r) == field && before == await Snapshot(alice.Id), label + "は" + field + "として拒否し何も変えない");
    Check(!r.Body.Contains(Sentinel), label + "の応答は入力値を含めない");
}
async Task Accept(string label, Action<Dictionary<string, object?>> change, Func<JsonElement, bool> verify)
{
    var r = await Try(change);
    Check(r.Code == 200 && verify(r.Json()), label);
}
await Accept("読み：全角半角スペース・カタカナ→ひらがな", x => x["reading"] = "ヴァイオリン　ｶﾞｷﾞ ・ー", j => j.GetProperty("reading").GetString() == "ゔぁいおりん がぎ ・ー");
await Accept("読み：空は許容", x => x["reading"] = "", j => j.GetProperty("reading").GetString() == "");
await Reject("読みの英字", "reading", x => x["reading"] = Sentinel);
await Reject("読みの漢字", "reading", x => x["reading"] = "山田" + Sentinel);
await Reject("読みの途中の改行（\\sを許さない）", "reading", x => x["reading"] = "やま\nだ");
await Reject("読みのタブ", "reading", x => x["reading"] = "や\tまだ");
await Reject("読みの81字", "reading", x => x["reading"] = new string('あ', 81));
await Accept("読み：80字", x => x["reading"] = new string('あ', 80), j => j.GetProperty("reading").GetString()!.Length == 80);
await Accept("呼称：カタカナ・ひらがな・長音・中点", x => x["callName"] = "タロウ・ちゃん　ー", j => j.GetProperty("callName").GetString() == "タロウ・ちゃん ー");
await Reject("呼称の漢字", "callName", x => x["callName"] = "太郎" + Sentinel);
await Reject("呼称の61字", "callName", x => x["callName"] = new string('た', 61));
await Reject("呼称の改行", "callName", x => x["callName"] = "た\nろう");
await Accept("表示名：前後空白はtrim", x => x["displayName"] = "  名前  ", j => j.GetProperty("displayName").GetString() == "名前");
await Accept("表示名：60字", x => x["displayName"] = new string('あ', 60), j => j.GetProperty("displayName").GetString()!.Length == 60);
await Reject("表示名の61字", "displayName", x => x["displayName"] = new string('あ', 61));
await Reject("表示名の空", "displayName", x => x["displayName"] = "   ");
await Reject("表示名の制御文字", "displayName", x => x["displayName"] = Sentinel + "\u0007");
await Reject("表示名の改行", "displayName", x => x["displayName"] = "a\nb" + Sentinel);
await Reject("表示名の双方向制御（U+202E）", "displayName", x => x["displayName"] = "abc\u202Edef" + Sentinel);
await Reject("表示名の双方向制御（U+2066）", "displayName", x => x["displayName"] = "\u2066abc");
await Reject("表示名のゼロ幅（書式文字）", "displayName", x => x["displayName"] = "a\u200Bb" + Sentinel);
await Reject("表示名の私用領域", "displayName", x => x["displayName"] = "a\uE000b");
await Accept("絵文字：空は「アイコン無し」", x => x["icon"] = "", j => j.GetProperty("icon").GetString() == "");
await Accept("絵文字：ZWJ列は1書記素", x => x["icon"] = "👨‍👩‍👧‍👦", j => j.GetProperty("icon").GetString() == "👨‍👩‍👧‍👦");
await Accept("絵文字：国旗は1書記素", x => x["icon"] = "🇯🇵", j => j.GetProperty("icon").GetString() == "🇯🇵");
await Reject("絵文字の複数書記素", "icon", x => x["icon"] = "🎸🎹");
await Reject("絵文字でない文字", "icon", x => x["icon"] = "A");
await Reject("絵文字でない1文字（漢字）", "icon", x => x["icon"] = "山");
await Reject("絵文字の65バイト以上", "icon", x => x["icon"] = string.Join("\u200D", Enumerable.Repeat("👨", 13)));

// SNS
await Accept("SNS：64件まで", x => x["social"] = Social(Enumerable.Range(0, 64).Select(i => ($"s{i}", $"https://example.invalid/{i}")).ToArray()), j => j.GetProperty("social").GetArrayLength() == 64);
await Reject("SNSの65件目", "social", x => x["social"] = Social(Enumerable.Range(0, 65).Select(i => ($"s{i}", $"https://example.invalid/{i}")).ToArray()));
foreach (var bad in new[] { "javascript:alert(1)", "data:text/html,x", "file:///etc/passwd", "ftp://example.invalid/", "https://user:pw@example.invalid/", "https://user@example.invalid/", "https://example.invalid/a b", "https://example.invalid/\u202E", "//example.invalid/", "example.invalid", "https:///path", "https://example.invalid\\x", "" })
    await Reject("SNSのURL「" + (bad.Length > 12 ? bad[..12] : bad).Replace("\u202E", "RLO") + "」", "social", x => x["social"] = Social(("名前", bad)));
await Reject("SNSのURL501字", "social", x => x["social"] = Social(("名前", "https://example.invalid/" + new string('a', 501 - 24))));
await Accept("SNSのURL500字", x => x["social"] = Social(("名前", "https://example.invalid/" + new string('a', 500 - 24))), j => j.GetProperty("social")[0].GetProperty("url").GetString()!.Length == 500);
await Reject("SNS JSON全体が32000字超", "social", x => x["social"] = Social(Enumerable.Range(0, 64).Select(i => ($"s{i}", "https://example.invalid/" + i + new string('a', 470))).ToArray()));
await Reject("SNSの同一URL重複", "social", x => x["social"] = Social(("A", "https://example.invalid/x"), ("B", "https://EXAMPLE.invalid/x")));
await Reject("SNSサービス名が空", "social", x => x["social"] = Social(("", "https://example.invalid/x")));
await Reject("SNSサービス名が61字", "social", x => x["social"] = Social((new string('s', 61), "https://example.invalid/x")));
await Reject("SNSサービス名の制御文字", "social", x => x["social"] = Social(("a\u0001b", "https://example.invalid/x")));
await Reject("SNS項目の余分な項目", "social", x => x["social"] = new object[] { new { service = "a", url = "https://example.invalid/", extra = 1 } });
await Accept("SNS：安全なURLは保存値と表示が一致", x => x["social"] = Social((" 独自 ", " https://example.invalid/p?q=1#f ")), j => j.GetProperty("social")[0].GetProperty("service").GetString() == "独自" && j.GetProperty("social")[0].GetProperty("url").GetString() == "https://example.invalid/p?q=1#f");
var afterSocial = (await a.Get($"/api/ui/profiles/{alice.Id}")).Json().GetProperty("social");
Check(afterSocial.GetArrayLength() == 1 && afterSocial[0].GetProperty("url").GetString() == "https://example.invalid/p?q=1#f", "読取APIの表示は保存値と一致（黙って除外されない）");

// 設問
await Accept("設問：Textの保存", x => x["answers"] = Answers(("q-text", "  自由記述  "), ("q-text2", "別の回答")), j => j.GetProperty("skippedQuestions").GetArrayLength() == 0);
Check((await Stored(alice.Id))["q-text"].Value == "自由記述", "Textの回答はtrimして保存");
var stBefore = await Stored(alice.Id);
Check(stBefore["q-yn"].Value == "NO", "（前提）YesNoのNOが保存済み");
var clockMark = "2026-10-26T00:00:00.000Z";
h.Clock.Advance(TimeSpan.FromHours(1)); clockMark = "2026-10-26T01:00:00.000Z";
await Accept("設問：変更した行だけUpdatedAtが進み、要求に無い設問は不変", x => x["answers"] = Answers(("q-text", "更新後")), _ => true);
var stAfter = await Stored(alice.Id);
Check(stAfter["q-text"].Value == "更新後" && stAfter["q-text"].At == clockMark && stAfter["q-yn"] == stBefore["q-yn"] && stAfter["q-text2"] == stBefore["q-text2"], "更新した行だけUpdatedAtを更新し、要求に含まれない設問は値もUpdatedAtも不変");
await Accept("設問：同じ値の再保存はUpdatedAtを変えない", x => x["answers"] = Answers(("q-text", "更新後")), _ => true);
Check((await Stored(alice.Id))["q-text"].At == clockMark, "変更の無い回答行は触れない");
await Accept("設問：YES", x => x["answers"] = Answers(("q-yn", "YES")), _ => true);
Check((await Stored(alice.Id))["q-yn"].Value == "YES", "YESを保存");
await Accept("設問：NO", x => x["answers"] = Answers(("q-yn", "NO")), _ => true);
Check((await Stored(alice.Id))["q-yn"].Value == "NO" && (await a.Get($"/api/ui/profiles/{alice.Id}")).Json().GetProperty("answers")[1].GetProperty("value").GetString() == "NO", "NOは行として保存され読取でも「NO」");
await Accept("設問：YesNoの空は行を削除（未回答）", x => x["answers"] = Answers(("q-yn", "")), _ => true);
Check(!(await Stored(alice.Id)).ContainsKey("q-yn") && (await a.Get($"/api/ui/profiles/{alice.Id}")).Json().GetProperty("answers")[1].GetProperty("value").ValueKind == JsonValueKind.Null, "未回答はNOと区別され行が無い");
await Accept("設問：Textの空は行を削除", x => x["answers"] = Answers(("q-text2", "   ")), _ => true);
Check(!(await Stored(alice.Id)).ContainsKey("q-text2"), "Textの空白のみは行を削除");
await Accept("設問：未回答の空の再保存は成功", x => x["answers"] = Answers(("q-text2", "")), _ => true);
await Reject("YesNoにYES/NO以外", "answers", x => x["answers"] = Answers(("q-yn", "MAYBE" + Sentinel)));
await Reject("YesNoの小文字", "answers", x => x["answers"] = Answers(("q-yn", "yes")));
await Reject("Textの1001字", "answers", x => x["answers"] = Answers(("q-text", new string('あ', 1001))));
await Accept("Textの1000字", x => x["answers"] = Answers(("q-text", new string('あ', 1000))), _ => true);
await Reject("存在しない設問ID", "answers", x => x["answers"] = Answers(("q-text", "x"), ("no-such-question", "x")));
await Reject("同じ設問IDの重複", "answers", x => x["answers"] = Answers(("q-text", "a"), ("q-text", "b")));
await Reject("回答の制御文字", "answers", x => x["answers"] = Answers(("q-text", "a\u0000b")));
await Accept("停止中の設問だけを含む要求は成功し、保存済みの値は不変", x => x["answers"] = Answers(("q-off", "X")), j => j.GetProperty("skippedQuestions")[0].GetString() == "q-off");
Check((await Stored(alice.Id))["q-off"].Value == "OLD_DISABLED", "停止中の保存済み回答は不変");
await Accept("停止中の設問へ不正な値でも無視", x => x["answers"] = Answers(("q-off", new string('x', 10))), _ => true);
// 本人行の無い利用者（版0）
var frank = await h.SeedUser("frank", profileRow: false); var (f, _) = await h.Login(frank);
Check((await f.Get(Editor)).Json().GetProperty("textVersion").GetInt64() == 0, "行が無い利用者の版は0");
var rr = await f.Post(Edit, Body(1));
Check(rr.Code == 409 && rr.Json().GetProperty("currentVersion").GetInt64() == 0, "行が無いとき期待値1は409（currentVersion 0）");
var created = await f.Post(Edit, Body(0, x => x["displayName"] = "新規行"));
Check(created.Code == 200 && created.Json().GetProperty("version").GetInt64() == 1 && (await Row(frank.Id)).Ver == 1 && (await Row(frank.Id)).Name == "新規行", "行が無い利用者は期待値0で行を作る（版1）");

// ---- 版競合・無関係な更新・同時保存・再送 -------------------------------------------------------------
var gina = await h.SeedUser("gina"); var (g, _) = await h.Login(gina);
var g1 = await g.Post(Edit, Body(1, x => x["displayName"] = "G1"));
Check(g1.Code == 200 && g1.Json().GetProperty("version").GetInt64() == 2, "保存で版+1");
var stale = await g.Post(Edit, Body(1, x => x["displayName"] = "G2"));
Check(stale.Code == 409 && stale.Json().GetProperty("currentVersion").GetInt64() == 2 && (await Row(gina.Id)).Name == "G1", "古いexpectedVersionは409（currentVersion）で何も変えない");
Check(!stale.Body.Contains("G2"), "409は入力値をエコーしない");
// 無関係な更新（メール変更相当・画像）で文面の版が変わらない
await h.Db(async d =>
{
    var u = await d.Users.SingleAsync(x => x.Id == gina.Id); u.Email = "changed-" + Sentinel + "@example.invalid"; u.NormalizedEmail = u.Email.ToUpperInvariant(); u.ConcurrencyStamp = Guid.NewGuid().ToString("N");
    d.ProfileImages.Add(new ProfileImage { UserId = gina.Id, RowVersion = 7, Width = 1, Height = 1, Data = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLttAAAAABJRU5ErkJggg==") });
    await d.SaveChangesAsync();
    var img = await d.ProfileImages.SingleAsync(x => x.UserId == gina.Id); img.RowVersion = 8; await d.SaveChangesAsync();
});
Check((await g.Get(Editor)).Json().GetProperty("textVersion").GetInt64() == 2, "メール変更・ConcurrencyStamp更新・画像更新で文面の版は変わらない");
Check((await g.Post(Edit, Body(2, x => x["displayName"] = "G3"))).Code == 200, "無関係な更新の後も期待値のまま保存できる");
// 再送
var op = Body(3, x => { x["displayName"] = "再送"; x["answers"] = Answers(("q-text", "再送回答"), ("q-yn", "YES")); });
var first = await g.Post(Edit, op);
Check(first.Code == 200 && first.Json().GetProperty("version").GetInt64() == 4, "初回は200");
var replay = await g.Post(Edit, op);
Check(replay.Code == 200 && replay.Body == first.Body && (await Row(gina.Id)).Ver == 4, "同じ内容の再送（期待値+1）は200で同じ結果、版は進まない");
var stBeforeReplay = await Stored(gina.Id);
var replay2 = await g.Post(Edit, Body(3, x => { x["operationId"] = "another-op"; x["displayName"] = "再送"; x["answers"] = Answers(("q-text", "再送回答"), ("q-yn", "YES")); }));
Check(replay2.Code == 200 && (await Row(gina.Id)).Ver == 4 && (await Stored(gina.Id)).SequenceEqual(stBeforeReplay), "operationIdが違っても内容が一致すれば再送とみなす（保存しない）");
var diff = await g.Post(Edit, Body(3, x => { x["displayName"] = "再送"; x["answers"] = Answers(("q-text", "違う回答"), ("q-yn", "YES")); }));
Check(diff.Code == 409 && diff.Json().GetProperty("currentVersion").GetInt64() == 4, "内容が違えば409");
Check((await g.Post(Edit, Body(3, x => x["displayName"] = "違う名前"))).Code == 409, "表示名が違えば409");
Check((await g.Post(Edit, Body(2, x => { x["displayName"] = "再送"; }))).Code == 409, "期待値が2以上古い再送は409");
// 同時保存
var hana = await h.SeedUser("hana"); var (hc, _) = await h.Login(hana);
long hv = 1;
await hc.Csrf(); // 並列要求の前にトークンを確定する（並列取得でCookieが入れ替わるのを避ける）
for (var round = 0; round < 5; round++)
{
    var tasks = Enumerable.Range(0, 4).Select(i => hc.Post(Edit, Body(hv, x => x["displayName"] = $"R{round}-{i}"))).ToArray();
    var results = await Task.WhenAll(tasks);
    var ok = results.Where(r => r.Code == 200).ToArray(); var conflicts = results.Where(r => r.Code == 409).ToArray();
    Check(ok.Length == 1 && conflicts.Length == 3, $"同時保存（{round + 1}回目）は成功1件・他は409（成功{ok.Length}／409 {conflicts.Length}）");
    Check(conflicts.All(c => c.Json().GetProperty("currentVersion").GetInt64() == hv + 1), "409はcurrentVersionを返す");
    hv++;
    var rowNow = await Row(hana.Id);
    Check(rowNow.Ver == hv && rowNow.Name == ok[0].Json().GetProperty("displayName").GetString(), "勝った保存だけが反映され版は1だけ進む");
}

// ---- IDOR：他人の行は書けない ---------------------------------------------------------------------
var bobBefore = await Snapshot(bob.Id);
var idor = await a.Post(Edit, Body((await Row(alice.Id)).Ver, x => x["userId"] = bob.Id));
Check(idor.Code == 400 && await Code(idor) == "body", "リクエストにuserIdを含めると400");
var idor2 = await a.Post(Edit, Body((await Row(alice.Id)).Ver, x => x["id"] = bob.Id));
Check(idor2.Code == 400, "リクエストにidを含めると400");
var own2 = await a.Post(Edit, Body((await Row(alice.Id)).Ver, x => { x["displayName"] = "アリスだけ"; x["answers"] = Answers(("q-text", "アリス回答")); }));
Check(own2.Code == 200 && bobBefore == await Snapshot(bob.Id) && (await Row(alice.Id)).Name == "アリスだけ", "保存は本人の行だけに作用し、他人の行は不変");

// ---- ロールバック（トリガー注入） ---------------------------------------------------------------------
var ivy = await h.SeedUser("ivy"); var (ic, _) = await h.Login(ivy);
Check((await ic.Post(Edit, Body(1, x => { x["social"] = Social(("元", "https://example.invalid/orig")); x["answers"] = Answers(("q-text", "元の回答")); }))).Code == 200, "（前提）元の値を保存");
var ivyBefore = await Snapshot(ivy.Id);
await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_answer_insert BEFORE INSERT ON ProfileAnswers BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
var failed = await ic.Post(Edit, Body(2, x => { x["displayName"] = "途中失敗" + "A"; x["social"] = Social(("新", "https://example.invalid/new")); x["answers"] = Answers(("q-text", "更新回答"), ("q-text2", "新規回答")); }));
Check(failed.Code == 500 && ivyBefore == await Snapshot(ivy.Id), "回答の途中失敗で表示名・SNS・版・回答のどれも元のまま（全体ロールバック）");
Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains("途中失敗") && !h.Logs.Text.Contains("途中失敗"), "失敗の応答・ログに入力値や例外本文を出さない");
await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_answer_insert;"));
await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_user_update BEFORE UPDATE OF DisplayName ON AspNetUsers BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
var failed2 = await ic.Post(Edit, Body(2, x => { x["displayName"] = "表示名段階で失敗"; x["social"] = Social(("新", "https://example.invalid/new")); }));
Check(failed2.Code == 500 && ivyBefore == await Snapshot(ivy.Id), "表示名の更新失敗でUserProfiles（版・SNS）も元のまま");
await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_user_update;"));
var retry = await ic.Post(Edit, Body(2, x => x["displayName"] = "復旧後"));
Check(retry.Code == 200 && (await Row(ivy.Id)).Ver == 3, "失敗後も同じ期待値で保存できる");

// ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・余分な項目 -----------------------------------------
var ver = (await Row(alice.Id)).Ver;
var snap = await Snapshot(alice.Id);
Check((await a.Send(HttpMethod.Post, Edit, JsonSerializer.Serialize(Body(ver)), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
Check((await a.Send(HttpMethod.Post, Edit, JsonSerializer.Serialize(Body(ver)), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
Check((await a.Send(HttpMethod.Post, Edit, JsonSerializer.Serialize(Body(ver)), origin: "https://evil.invalid")).Code == 403, "別Originは403");
Check((await a.Send(HttpMethod.Post, Edit, JsonSerializer.Serialize(Body(ver)), sendOrigin: false)).Code == 403, "Origin無しは403");
Check((await a.Send(HttpMethod.Post, Edit + "?x=1", JsonSerializer.Serialize(Body(ver)))).Code == 400, "クエリ文字列は400");
Check((await a.Send(HttpMethod.Post, Edit, JsonSerializer.Serialize(Body(ver)), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
Check((await a.Send(HttpMethod.Post, Edit, new string('x', 64 * 1024 + 1))).Code == 413, "本文64KiB超は413");
Check((await a.Send(HttpMethod.Post, Edit, "{")).Code == 400, "不正JSONは400");
Check((await a.Send(HttpMethod.Post, Edit, "[]")).Code == 400, "配列ルートは400");
Check((await a.Send(HttpMethod.Post, Edit, JsonSerializer.Serialize(Body(ver)).Replace("\"icon\"", "\"displayName\":\"dup\",\"icon\""))).Code == 400, "重複項目は400");
Check((await a.Send(HttpMethod.Post, Edit, JsonSerializer.Serialize(Body(ver, x => x.Remove("icon"))))).Code == 400, "欠落した項目は400");
Check((await a.Send(HttpMethod.Post, Edit, JsonSerializer.Serialize(Body(ver, x => x["extra"] = 1)))).Code == 400, "余分な項目は400");
Check((await a.Send(HttpMethod.Post, Edit, "{\"operationId\":\"o\",\"expectedVersion\":" + ver + ",\"displayName\":\"\\ud800\",\"reading\":\"\",\"callName\":\"\",\"icon\":\"\",\"social\":[],\"answers\":[]}")).Code == 400, "対のないサロゲートは400");
foreach (var (label, value) in new (string, object?)[] { ("負の版", -1), ("小数の版", 1.5), ("文字列の版", "1"), ("nullの版", null), ("巨大な版", long.MaxValue) })
    Check((await a.Post(Edit, Body(ver, x => x["expectedVersion"] = value))).Code == 400, label + "は400");
foreach (var bad in new[] { "", "a b", "a/b", new string('a', 65), "日本語", "a\n" })
    Check((await a.Post(Edit, Body(ver, x => x["operationId"] = bad))).Code == 400, "不正なoperationId「" + bad.Replace("\n", "\\n") + "」は400");
Check((await a.Post(Edit, Body(ver, x => x["operationId"] = new string('a', 64)))).Code == 200, "operationId 64字は許容");
Check((await a.Post(Edit, Body(ver + 1, x => { x["operationId"] = "A.b:c-d_e"; x["displayName"] = "境界確認"; }))).Code == 200, "operationIdの許容文字");
Check((await a.Send(HttpMethod.Post, Edit, JsonSerializer.Serialize(Body(ver)))).Code is 409 or 200, "（前提）境界検査後も通常の経路は生きている");

// ---- 流量制限（ユーザー別） -------------------------------------------------------------------------
await using (var limited = await Harness.StartAsync(o => o.UserPermitLimit = 3))
{
    var (lc, _) = await limited.Login(await limited.SeedUser("limit"));
    var codes = new List<int>();
    for (var i = 0; i < 5; i++) codes.Add((await lc.Get(Editor)).Code);
    Check(codes.Take(3).All(c => c == 200) && codes.Skip(3).All(c => c == 429), "ユーザー別の流量制限（4回目から429）");
}

// ---- ログ・応答に入力値を出さない／Auditsへ書かない ---------------------------------------------------------
var sentinelUser = await h.SeedUser("sentinel"); var (sc, _) = await h.Login(sentinelUser);
var sResp = await sc.Post(Edit, Body(1, x =>
{
    x["displayName"] = "名前" + Sentinel; x["reading"] = "よみ"; x["callName"] = "ふつう"; x["icon"] = "🎸";
    x["social"] = Social(("SNS" + Sentinel, "https://example.invalid/" + Sentinel)); x["answers"] = Answers(("q-text", "回答" + Sentinel));
}));
Check(sResp.Code == 200, "（前提）センチネルの保存");
var rejectedSentinel = await sc.Post(Edit, Body(2, x => { x["displayName"] = new string('x', 80) + Sentinel; x["answers"] = Answers(("q-text", "回答" + Sentinel)); }));
var conflictSentinel = await sc.Post(Edit, Body(1, x => x["displayName"] = "競合" + Sentinel));
Check(!rejectedSentinel.Body.Contains(Sentinel) && !conflictSentinel.Body.Contains(Sentinel), "拒否・競合の応答に入力値を出さない");
Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("山田") && !h.Logs.Text.Contains("やまだ"), "ログへ表示名・読み・SNS・回答を出さない");
Check(await h.Db(d => d.Audits.CountAsync()) == 0, "監査（Audits）へは書かない");

// ---- WP07 PR①：プロフィールQR（別ファイル QrChecks.cs） ------------------------------------------------
await QrChecks.RunAsync(Check);

Console.WriteLine($"プロフィール文面・プロフィールQRのAPI {checks}検査: 成功（合成データ・一時SQLiteのみ）");
