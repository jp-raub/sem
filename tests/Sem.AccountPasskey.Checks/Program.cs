using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static T;

// アカウントのパスキー追加・削除（WP03 PR①）の合成検査。実DB・実鍵・実メール・実個人情報には触れない（example.invalid・一時SQLite・loopback）。
// 注意: パスキーの暗号検証（署名・challenge・Origin・RP）はここでは固定結果の差し替え境界（IPasskeyEnrollment／IPasskeyReauthentication）で代替する。
//       標準Identityを呼ぶ実装が既定であることだけを検査し、実暗号検証はPR②の仮想認証器（CDP）で確認する。
int checks = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception("検査失敗: " + label); checks++; }
var collected = new List<string>(); // 応答・DB・ログへ出てはいけない秘密（トークン・credential ID・challenge）

// ---- 0. 暗号検証の既定は標準Identity ----
{
    var services = new ServiceCollection().AddLogging().AddSemNativeAuthentication(new AuthenticationSettings("https://x.example.invalid", Path.Combine(Path.GetTempPath(), "sem-account-passkey-di-" + Guid.NewGuid().ToString("N"))));
    var r = services.Single(x => x.ServiceType == typeof(IPasskeyReauthentication));
    Check(r.ImplementationType == typeof(IdentityPasskeyReauthentication) && r.Lifetime == ServiceLifetime.Scoped, "DIの既定のassertion検証は標準Identityを呼ぶ実装");
    var e = services.Single(x => x.ServiceType == typeof(IPasskeyEnrollment));
    Check(e.ImplementationType == typeof(IdentityPasskeyEnrollment), "DIの既定の作成検証は標準Identityを呼ぶ実装");
    var asm = typeof(IdentityPasskeyReauthentication).Assembly;
    Check(asm.GetTypes().All(t => t.IsInterface || !typeof(IPasskeyReauthentication).IsAssignableFrom(t) || t == typeof(IdentityPasskeyReauthentication)), "製品assemblyに検査用の固定assertion実装を含めない");
    Check(services.Any(x => x.ServiceType == typeof(AccountPasskeyService)) && services.Any(x => x.ServiceType == typeof(PasskeyAdditionResendThrottle)), "サービス登録");
    var o = new PasskeyAdditionOptions();
    Check(o.AdditionLifetime == TimeSpan.FromMinutes(15) && o.RegistrationWindow == TimeSpan.FromMinutes(5) && o.ChallengeLifetime == TimeSpan.FromMinutes(5), "暫定値: 15分・5分・5分");
}

// ---- 共通の流れ ----
async Task<(string Id, string Options)> BeginAdd(Client c)
{
    var r = await c.Post(Base + "add-begin", new { });
    Check(r.Code == 200, $"add-begin {r.Code} {r.Body}");
    var j = r.Json();
    return (j.GetProperty("id").GetString()!, j.GetProperty("options").GetRawText());
}
// 再認証まで進めて、確認メールのトークンを返す。
async Task<string> ReauthAdd(Harness h, Client c, Seed u, (string Id, string Options) b, int key = 1)
{
    var before = h.Mail.All.Length;
    var r = await c.Post(Base + "add-reauth", new { id = b.Id, credential = Cred.Assertion(b.Options, u.Key(key)) });
    Check(r.Code == 200, $"add-reauth {r.Code} {r.Body}");
    var token = RecordingMail.TokenOf(h.Mail.All[^1]);
    Check(h.Mail.All.Length == before + 1 && token.Length > 20, "確認メール1通");
    collected.Add(token);
    return token;
}
async Task<string> ConfirmAdd(Client c, string token)
{
    var r = await c.Post(Base + "add-confirm", new { token });
    Check(r.Code == 200, $"add-confirm {r.Code} {r.Body}");
    return r.Body;
}
async Task<PasskeyAddition> Row(Harness h, string id) => await h.Db(d => d.PasskeyAdditions.AsNoTracking().SingleAsync(a => a.Id == id));
async Task<int> KeyCount(Harness h, Seed u) => await h.Db(d => d.UserPasskeys.CountAsync(p => p.UserId == u.Id));
async Task<JsonElement> State(Client c)
{
    var r = await c.Get(Base + "state");
    Check(r.Code == 200, $"state {r.Code}");
    return r.Json();
}
async Task<string> CreationOptions(Client c)
{
    var r = await c.Post(Base + "add-options", new { });
    Check(r.Code == 200, $"add-options {r.Code} {r.Body}");
    return r.Body;
}
async Task<Resp> Complete(Client c, string options, string credId, string name = "新しい鍵") =>
    await c.Post(Base + "add-complete", new { credential = Cred.Attestation(options, credId), name });
// 確認済み・作成options取得済みの状態まで進める。
async Task<(Client C, Seed U, string AddId, string Options)> ReadyToComplete(Harness h, string tag, int keys = 2)
{
    var u = await h.SeedUser(tag, keys);
    var (c, _) = await h.Login(u);
    var b = await BeginAdd(c);
    var token = await ReauthAdd(h, c, u, b);
    await ConfirmAdd(c, token);
    return (c, u, b.Id, await CreationOptions(c));
}

// ======================================================================================
// 1. 認証の境界：通常セッションだけ。登録用Cookie・未ログイン・失効は入れない
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var u = await h.SeedUser("auth", 2);
    var anon = h.NewClient();
    Check((await anon.Get(Base + "state")).Code == 401, "未ログインのstateは401");
    Check((await anon.Post(Base + "add-begin", new { })).Code == 401, "未ログインのadd-beginは401");
    Check((await anon.Post(Base + "delete-begin", new { @ref = "x" })).Code == 401, "未ログインのdelete-beginは401");

    // 登録用Cookie（別スキーム）だけでは入れない
    var enr = h.NewClient();
    Check((await enr.Get($"/test/enrollment-cookie/{u.Id}")).Code == 200 && enr.HasCookie("__Host-SEM-Enrollment"), "登録用Cookieを付与（検査用）");
    Check((await enr.Get(Base + "state")).Code == 401 && (await enr.Post(Base + "add-begin", new { })).Code == 401, "登録用Cookieでは追加できない");

    var (c, session) = await h.Login(u);
    var s = await State(c);
    Check(s.GetProperty("keys").GetArrayLength() == 2 && s.GetProperty("addition").ValueKind == JsonValueKind.Null, "stateは鍵2本・追加なし");
    var stateBody = (await c.Get(Base + "state")).Body;
    Check(!stateBody.Contains(Sentinel) && !stateBody.Contains(u.Id) && !stateBody.Contains(u.Key(1)) && !stateBody.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(u.Key(1)))) &&
          !stateBody.Contains(WebEncoders_B64(u.Key(1))), "stateにメール・ユーザーID・Credential IDを出さない");
    Check(s.GetProperty("keys")[0].GetProperty("ref").GetString()!.Length == 64 && s.GetProperty("keys")[0].GetProperty("name").GetString() == "鍵1", "refは不透明な64文字・名前と作成日時を返す");
    Check(s.GetProperty("keys")[0].TryGetProperty("createdAt", out _), "作成日時");
    // refはユーザー別（同じ鍵IDでも他人と一致しない）
    Check(AccountPasskeyService.KeyRef(u.Id, Encoding.UTF8.GetBytes(u.Key(1))) != AccountPasskeyService.KeyRef("other", Encoding.UTF8.GetBytes(u.Key(1))), "refはユーザーIDを含めて導出");

    // セッション失効（ログアウト相当）で入れない
    await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Hash(session), UserId = u.Id, RevokedAt = DateTimeOffset.UtcNow.ToString("O") }); await d.SaveChangesAsync(); });
    Check((await c.Get(Base + "state")).Code == 401 && (await c.Post(Base + "add-begin", new { })).Code == 401, "失効したセッションでは追加できない");

    // stamp変更で入れない
    var (c2, _) = await h.Login(u);
    Check((await c2.Get(Base + "state")).Code == 200, "別セッションは有効");
    await h.Db(d => d.Users.Where(x => x.Id == u.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.SecurityStamp, Guid.NewGuid().ToString("N"))));
    Check((await c2.Get(Base + "state")).Code == 401, "SecurityStamp変更後は入れない");
    // 停止・メール未確認でも入れない
    var v = await h.SeedUser("auth-b", 1); var (cv, _) = await h.Login(v);
    await h.Db(d => d.Users.Where(x => x.Id == v.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.Enabled, false)));
    Check((await cv.Get(Base + "state")).Code == 401, "停止ユーザーは入れない");
    var w = await h.SeedUser("auth-c", 1); var (cw, _) = await h.Login(w);
    await h.Db(d => d.Users.Where(x => x.Id == w.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.EmailConfirmed, false)));
    Check((await cw.Get(Base + "state")).Code == 401, "EmailConfirmedが外れたユーザーは入れない");
}

// ======================================================================================
// 2. HTTP境界：POST限定・クエリ禁止・Origin・CSRF・Content-Type・本文上限・厳格JSON・余分な項目
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var u = await h.SeedUser("boundary", 2);
    var (c, _) = await h.Login(u);
    async Task<int> DbRows() => await h.Db(d => d.PasskeyAdditions.CountAsync());
    Check((await c.Send(HttpMethod.Get, Base + "add-begin", sendOrigin: false, csrfHeader: false)).Code == 405, "add-beginのGETは405");
    Check((await c.Send(HttpMethod.Post, Base + "state", "{}")).Code == 405, "stateのPOSTは405");
    Check((await c.Send(HttpMethod.Post, Base + "add-begin?x=1", "{}")).Code == 400, "クエリは400");
    Check((await c.Get(Base + "state?x=1")).Code == 400, "stateのクエリも400");
    Check((await c.Post(Base + "nope", new { })).Code == 404, "未知の操作は404");
    Check((await c.Send(HttpMethod.Post, Base + "add-begin", "{}", origin: "https://evil.example.invalid")).Code == 403, "Origin不一致は403");
    Check((await c.Send(HttpMethod.Post, Base + "add-begin", "{}", sendOrigin: false)).Code == 403, "Origin無しは403");
    Check((await c.Send(HttpMethod.Post, Base + "add-begin", "{}", origin: h.Origin + "/")).Code == 403, "Originは完全一致（末尾スラッシュも不可）");
    Check((await c.Send(HttpMethod.Post, Base + "add-begin", "{}", csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
    Check((await c.Send(HttpMethod.Post, Base + "add-begin", "{}", csrfOverride: "bogus")).Code == 400, "CSRFトークン不正は400");
    // 匿名で取得したCSRFトークンはログイン中の利用者には使えない
    var stale = h.NewClient(); var staleToken = await stale.Csrf();
    Check((await c.Send(HttpMethod.Post, Base + "add-begin", "{}", csrfOverride: staleToken)).Code == 400, "別の主体のCSRFトークンは拒否");
    Check((await c.Send(HttpMethod.Post, Base + "add-begin", "{}", contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
    Check((await c.Send(HttpMethod.Post, Base + "add-begin", "{\"a\":\"" + new string('x', 5000) + "\"}")).Code == 413, "本文上限（4KiB）を超えると413");
    Check((await c.Send(HttpMethod.Post, Base + "add-reauth", "{\"id\":\"a\",\"credential\":\"" + new string('x', 70_000) + "\"}")).Code == 413, "大きい操作でも上限（64KiB）で413");
    Check((await c.Send(HttpMethod.Post, Base + "add-begin", "{")).Code == 400, "壊れたJSONは400");
    Check((await c.Send(HttpMethod.Post, Base + "add-begin", ((char)0xFEFF).ToString() + "{}")).Code == 400, "BOM付きは400");
    Check((await c.Send(HttpMethod.Post, Base + "add-begin", "[]")).Code == 400, "配列は400");
    Check((await c.Send(HttpMethod.Post, Base + "add-begin", "{\"extra\":\"x\"}")).Code == 400, "add-beginへの余分な項目は400");
    Check((await c.Send(HttpMethod.Post, Base + "add-confirm", "{\"token\":\"a\",\"extra\":\"x\"}")).Code == 400, "add-confirmへの余分な項目は400");
    Check((await c.Send(HttpMethod.Post, Base + "add-confirm", "{\"token\":\"a\",\"token\":\"b\"}")).Code == 400, "重複項目は400");
    Check((await c.Send(HttpMethod.Post, Base + "add-confirm", "{\"token\":1}")).Code == 400, "文字列以外は400");
    Check((await c.Send(HttpMethod.Post, Base + "add-confirm", "{\"token\":\"\"}")).Code == 400, "空のトークンは400");
    Check((await c.Send(HttpMethod.Post, Base + "add-confirm", "{\"token\":\"" + new string('a', 129) + "\"}")).Code == 400, "長すぎるトークンは400");
    Check((await c.Send(HttpMethod.Post, Base + "add-confirm", "{\"token\":\"a\\nb\"}")).Code == 400, "制御文字入りのトークンは400");
    Check((await c.Send(HttpMethod.Post, Base + "add-complete", "{\"credential\":\"x\"}")).Code == 400, "add-completeにnameが無ければ400");
    Check((await c.Send(HttpMethod.Post, Base + "delete-begin", "{\"ref\":\"x\",\"y\":\"z\"}")).Code == 400, "delete-beginへの余分な項目は400");
    Check(await DbRows() == 0, "境界で拒否した要求はDBを変えない");
    Check((await c.Post(Base + "add-begin", new { })).Code == 200, "正しい要求は通る");
}

// ======================================================================================
// 3. 追加の前提：再認証なし・EmailConfirmedだけ・既存セッションだけでは追加できない。再認証の拒否条件
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var u = await h.SeedUser("gate", 2);
    var (c, _) = await h.Login(u);
    // 既存セッションだけ（begin前）
    foreach (var (name, body) in new (string, object)[] { ("add-reauth", new { id = "x", credential = "{}" }), ("add-resend", new { id = "x" }), ("add-confirm", new { token = "x" }),
        ("add-options", new { }), ("add-complete", new { credential = "{}", name = "n" }), ("add-cancel", new { id = "x" }) })
        Check((await c.Post(Base + name, body)).Code is 400 or 404, $"beginなしの{name}は拒否");
    Check(h.Mail.All.Length == 0, "拒否した操作はメールを送らない");

    var b = await BeginAdd(c);
    var row = await Row(h, b.Id);
    Check(row.ReauthenticatedAt is null && row.EmailTokenHash is null && row.EmailVerifiedAt is null && row.RegistrationUntil is null && row.ReauthenticationChallengeHash is not null, "begin直後は再認証前（トークン無し）");
    Check(row.Expires - row.Created == 300, "beginのchallenge期限は5分");
    Check(row.Email.Length == 64 && !row.Email.Contains(Sentinel) && !row.Email.Contains("example.invalid"), "メールは平文で保存しない");
    var opts = JsonDocument.Parse(b.Options).RootElement;
    var allowed = opts.GetProperty("allowCredentials").EnumerateArray().Select(x => x.GetProperty("id").GetString()).OrderBy(x => x).ToArray();
    Check(allowed.SequenceEqual((await h.KeyCredentialIds(u.Id)).OrderBy(x => x)), "再認証optionsは本人の鍵だけを許可する");
    Check((await State(c)).GetProperty("addition").GetProperty("stage").GetString() == "reauthentication", "stateの段階: reauthentication");
    // 再認証前は確認・作成・完了できない
    Check((await c.Post(Base + "add-confirm", new { token = "anything" })).Code == 400, "再認証前のconfirmは不可");
    Check((await c.Post(Base + "add-options", new { })).Code == 400, "再認証前のoptionsは不可");
    Check((await c.Post(Base + "add-resend", new { id = b.Id })).Code == 400, "再認証前のresendは不可");
    var fake = Cred.Attestation(b.Options, "cred-new");
    Check((await c.Post(Base + "add-complete", new { credential = fake, name = "n" })).Code == 400, "再認証前のcompleteは不可（challengeが作成用ではない）");

    // 再認証の拒否: 別のchallenge・本人以外・UV無し・検証失敗・不正なJSON
    Check((await c.Post(Base + "add-reauth", new { id = b.Id, credential = "{}" })).Code == 400, "challengeの無いcredentialは拒否");
    Check((await c.Post(Base + "add-reauth", new { id = "no-such-id", credential = Cred.Assertion(b.Options, u.Key(1)) })).Code == 400, "存在しないidは拒否");
    var b2 = await BeginAdd(c);
    Check((await Row(h, b.Id)).Cancelled, "同じセッションで再度beginすると前の追加は取り消される");
    Check((await c.Post(Base + "add-reauth", new { id = b.Id, credential = Cred.Assertion(b.Options, u.Key(1)) })).Code == 400, "取り消された追加へは再認証できない");
    Check(await h.Db(d => d.PasskeyAdditions.CountAsync(a => a.UserId == u.Id && !a.Cancelled && a.CompletedAt == null)) == 1, "有効な追加はセッションごとに1件");

    h.Reauth.WrongUser = true;
    Check((await c.Post(Base + "add-reauth", new { id = b2.Id, credential = Cred.Assertion(b2.Options, u.Key(1)) })).Code == 400, "別人のassertionは拒否");
    h.Reauth.WrongUser = false;
    Check((await Row(h, b2.Id)).Cancelled, "検証に失敗した追加は取り消す（再利用させない）");
    var b3 = await BeginAdd(c);
    h.Reauth.NotUserVerified = true;
    Check((await c.Post(Base + "add-reauth", new { id = b3.Id, credential = Cred.Assertion(b3.Options, u.Key(1)) })).Code == 400, "UVが無いassertionは拒否");
    h.Reauth.NotUserVerified = false;
    var b4 = await BeginAdd(c);
    h.Reauth.Reject = true;
    Check((await c.Post(Base + "add-reauth", new { id = b4.Id, credential = Cred.Assertion(b4.Options, u.Key(1)) })).Code == 400, "標準検証が拒否したassertionは拒否");
    h.Reauth.Reject = false;
    var b5 = await BeginAdd(c);
    h.Reauth.ThrowInvalid = true;
    Check((await c.Post(Base + "add-reauth", new { id = b5.Id, credential = Cred.Assertion(b5.Options, u.Key(1)) })).Code == 400, "検証の内部状態エラーは400（例外を漏らさない）");
    h.Reauth.ThrowInvalid = false;
    var b6 = await BeginAdd(c);
    // challengeは一回限り: 検証失敗で消費済みなので、同じ資格情報の再送は不可
    var cred6 = Cred.Assertion(b6.Options, u.Key(1));
    Check((await c.Post(Base + "add-reauth", new { id = b6.Id, credential = cred6 })).Code == 200, "正しい再認証は成功");
    Check((await c.Post(Base + "add-reauth", new { id = b6.Id, credential = cred6 })).Code == 400, "同じassertionの再送は不可（challenge一回限り）");
    Check(h.Mail.All.Length == 1, "失敗した再認証ではメールを送らない（成功の1通だけ）");
    // challenge期限: 5分を過ぎたら不可
    var b7 = await BeginAdd(c);
    h.Clock.Advance(TimeSpan.FromSeconds(301));
    Check((await c.Post(Base + "add-reauth", new { id = b7.Id, credential = Cred.Assertion(b7.Options, u.Key(1)) })).Code == 400, "challengeは5分で失効");
    Check(h.Mail.All.Length == 1, "期限切れでもメールを送らない");
}

// ======================================================================================
// 4. 期限の規則：再送しても全体期限は延びない。確認+5分と全体15分の早い方
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    // 4-a. 再認証から14分後に再送しても期限は延びない
    var u = await h.SeedUser("timeline-a", 2);
    var (c, _) = await h.Login(u);
    var b = await BeginAdd(c);
    var t0 = h.Clock.Unix;
    var token1 = await ReauthAdd(h, c, u, b);
    var r1 = await Row(h, b.Id);
    Check(r1.Expires == t0 + 900 && r1.ReauthenticatedAt == t0 && r1.EmailTokenHash == Hash("passkey-add-email:" + token1), "再認証で全体期限15分に固定・トークンは用途付きSHA-256で保存");
    Check(r1.EmailTokenHash != Hash(token1) && r1.EmailTokenHash != token1, "トークンの平文・無接頭辞ハッシュを保存しない");
    var m1 = h.Mail.All[^1];
    Check(m1.To == u.Email && m1.Body.Contains($"{h.Origin}/#/account/passkeys?addition={token1}") && m1.MessageId == SemMessageId.For("passkey-add-verify", Hash("passkey-add-email:" + token1)), "リンクは設定済み公開Origin・宛先は本人");
    Check((await State(c)).GetProperty("addition").GetProperty("stage").GetString() == "email", "stateの段階: email");
    h.Clock.Advance(TimeSpan.FromMinutes(14));
    var resend = await c.Post(Base + "add-resend", new { id = b.Id });
    Check(resend.Code == 200, $"再送 {resend.Code}");
    var token2 = RecordingMail.TokenOf(h.Mail.All[^1]); collected.Add(token2);
    var r2 = await Row(h, b.Id);
    Check(token2 != token1 && r2.Expires == r1.Expires && r2.EmailTokenHash == Hash("passkey-add-email:" + token2), "14分後に再送しても全体期限は延びない・新トークンへ入れ替わる");
    Check((await c.Post(Base + "add-confirm", new { token = token1 })).Code == 400, "旧トークンは無効");
    // 全体期限が12分目で確認した場合と同じ規則: 14分で確認 → min(15分, 14+5)=15分
    var conf = await c.Post(Base + "add-confirm", new { token = token2 });
    Check(conf.Code == 200, "新トークンで確認");
    var r3 = await Row(h, b.Id);
    Check(r3.EmailVerifiedAt == t0 + 840 && r3.RegistrationUntil == t0 + 900 && r3.EmailTokenHash is null, "確認が14分なら全体15分まで（確認+5分より早い）・トークンは消費");
    Check((await State(c)).GetProperty("addition").GetProperty("stage").GetString() == "registration", "stateの段階: registration");
    Check((await c.Post(Base + "add-confirm", new { token = token2 })).Code == 400, "確認済みトークンの再使用は不可");
    Check((await c.Post(Base + "add-resend", new { id = b.Id })).Code == 400, "確認後の再送は不可");
    h.Clock.Advance(TimeSpan.FromSeconds(59));
    Check((await c.Post(Base + "add-options", new { })).Code == 200, "全体期限の1秒前は作成options可");
    h.Clock.Advance(TimeSpan.FromSeconds(2));
    Check((await c.Post(Base + "add-options", new { })).Code == 400, "全体期限を過ぎたら不可");
    Check((await State(c)).GetProperty("addition").ValueKind == JsonValueKind.Null, "期限切れの追加はstateに出ない");
}
await using (var h = await Harness.StartAsync())
{
    // 4-b. 確認が1分なら確認+5分まで
    var u = await h.SeedUser("timeline-b", 2);
    var (c, _) = await h.Login(u);
    var b = await BeginAdd(c); var t0 = h.Clock.Unix;
    var token = await ReauthAdd(h, c, u, b);
    h.Clock.Advance(TimeSpan.FromMinutes(1));
    await ConfirmAdd(c, token);
    var row = await Row(h, b.Id);
    Check(row.RegistrationUntil == t0 + 60 + 300 && row.Expires == t0 + 900, "確認が1分なら確認+5分まで");
    h.Clock.Advance(TimeSpan.FromSeconds(299));
    var options = await CreationOptions(c);
    h.Clock.Advance(TimeSpan.FromSeconds(2));
    Check((await Complete(c, options, "cred-late")).Code == 400, "作成可能時間（確認+5分）を過ぎたら完了できない");
    Check(await KeyCount(h, u) == 2, "拒否した完了は鍵を増やさない");
}
await using (var h = await Harness.StartAsync())
{
    // 4-c. 確認が12分なら全体15分まで
    var u = await h.SeedUser("timeline-c", 2);
    var (c, _) = await h.Login(u);
    var b = await BeginAdd(c); var t0 = h.Clock.Unix;
    var token = await ReauthAdd(h, c, u, b);
    h.Clock.Advance(TimeSpan.FromMinutes(12));
    await ConfirmAdd(c, token);
    Check((await Row(h, b.Id)).RegistrationUntil == t0 + 900, "確認が12分なら全体15分まで");
    // 4-d. 全体期限を過ぎてからの確認は不可
    var u2 = await h.SeedUser("timeline-d", 2);
    var (c2, _) = await h.Login(u2);
    var b2 = await BeginAdd(c2);
    var token2 = await ReauthAdd(h, c2, u2, b2);
    h.Clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));
    Check((await c2.Post(Base + "add-confirm", new { token = token2 })).Code == 400, "全体期限を過ぎたら確認できない");
}
await using (var h = await Harness.StartAsync())
{
    // 4-e. 再送の回数・間隔の上限（暫定: 3回・60秒）
    var u = await h.SeedUser("resend", 2);
    var (c, _) = await h.Login(u);
    var b = await BeginAdd(c);
    await ReauthAdd(h, c, u, b);
    Check((await c.Post(Base + "add-resend", new { id = b.Id })).Code == 429, "間隔内の再送は429");
    for (var i = 1; i <= 3; i++)
    {
        h.Clock.Advance(TimeSpan.FromSeconds(61));
        Check((await c.Post(Base + "add-resend", new { id = b.Id })).Code == 200, $"{i}回目の再送は可");
    }
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    Check((await c.Post(Base + "add-resend", new { id = b.Id })).Code == 429, "上限（3回）を超える再送は429");
    Check(h.Mail.All.Length == 4, "送信は初回＋再送3回");
}

// ======================================================================================
// 5. 完了：名前・通知・再利用不可・トークンの取り違え
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, u, addId, options) = await ReadyToComplete(h, "complete", 2);
    var optRow = await Row(h, addId);
    Check(optRow.CreationChallengeHash is not null && optRow.CompletedAt is null, "作成optionsでchallengeのハッシュを保存");
    var before = h.Mail.All.Length;
    // 名前の制限（不正な名前ではchallengeを消費しない）
    var badNames = new (string Name, string Label)[]
    {
        ("", "空"), ("   ", "空白のみ"), (new string('あ', 61), "61文字"), ("a" + (char)0x202E + "b", "右から左への上書き（書式文字）"), ("a" + (char)0x200B + "b", "ゼロ幅スペース（Cf）"),
        ("a" + (char)0x2066 + "b", "双方向分離（Cf）"), ("a" + (char)0x85 + "b", "NEL（制御）"), ("a" + (char)0x2028 + "b", "行区切り"), ("a" + (char)0xE000 + "b", "私用領域"), ("a" + (char)0xD800 + "b", "不正なサロゲート"), ("a" + (char)0x9 + "b", "タブ"), ("a" + (char)0x0 + "b", "NUL")
    };
    foreach (var (name, label) in badNames)
    {
        var code = (await c.Send(HttpMethod.Post, Base + "add-complete", JsonSerializer.Serialize(new { credential = Cred.Attestation(options, "cred-bad"), name })) ).Code;
        Check(code == 400, $"名前の拒否: {label} ({code})");
    }
    Check(await KeyCount(h, u) == 2 && (await Row(h, addId)).CompletedAt is null && (await Row(h, addId)).CreationChallengeHash == optRow.CreationChallengeHash, "不正な名前は鍵を増やさず、challengeも消費しない");
    // 検証の失敗: 本人以外のUserEntity・UV無し・検証失敗 → challengeを焼く
    h.Passkeys.WrongUser = true;
    Check((await Complete(c, options, "cred-x")).Code == 400, "UserEntityが本人でないattestationは拒否");
    h.Passkeys.WrongUser = false;
    Check((await Row(h, addId)).CreationChallengeHash is null, "失敗した試行のchallengeは再使用できない");
    Check((await Complete(c, options, "cred-x")).Code == 400, "焼いたchallengeでは完了できない");
    options = await CreationOptions(c);
    h.Passkeys.NotUserVerified = true;
    Check((await Complete(c, options, "cred-x")).Code == 400, "UV無しのattestationは拒否");
    h.Passkeys.NotUserVerified = false;
    options = await CreationOptions(c);
    h.Passkeys.Reject = true;
    Check((await Complete(c, options, "cred-x")).Code == 400, "標準検証が拒否したattestationは拒否");
    h.Passkeys.Reject = false;
    options = await CreationOptions(c);
    Check(await KeyCount(h, u) == 2 && h.Mail.All.Length == before, "拒否した完了は鍵もメールも増やさない");

    // 成功: NFC正規化・60文字・前後空白除去
    h.Mail.Throw = true; // 通知メールの送信失敗でも業務は残る
    var ok = await Complete(c, options, "cred-new-1", "  e" + (char)0x301 + " 合成の鍵  ");
    h.Mail.Throw = false;
    Check(ok.Code == 200 && ok.Json().GetProperty("message").GetString()!.Length > 0, $"完了 {ok.Code} {ok.Body}");
    var keys = await h.Db(d => d.UserPasskeys.AsNoTracking().Where(p => p.UserId == u.Id).ToListAsync());
    Check(keys.Count == 3, "鍵が3本になる（メール送信失敗でも残る）");
    var state = await State(c);
    var names = state.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("name").GetString()).ToArray();
    Check(names.Contains("é 合成の鍵"), "名前はNFC正規化・前後空白除去で保存");
    Check(state.GetProperty("addition").ValueKind == JsonValueKind.Null, "完了後は追加手続きが消える");
    var done = await Row(h, addId);
    Check(done.CompletedAt == h.Clock.Unix && done.CreationChallengeHash is null && !done.Cancelled, "CompletedAtを記録しchallengeを消費");
    var notice = h.Mail.All[^1];
    Check(notice.To == u.Email && notice.MessageId == SemMessageId.For("passkey-added", addId) && !notice.Body.Contains("http") && !notice.Body.Contains("#/") && !notice.Body.Contains("token"), "追加の通知メールは本人宛・リンク無し・Message-IDは行IDから決まる");
    Check((await Complete(c, options, "cred-new-2")).Code == 400, "同じchallengeでの再完了は不可");
    Check((await c.Post(Base + "add-confirm", new { token = collected[^1] })).Code == 400, "完了後はトークンも使えない");
    Check((await c.Post(Base + "add-cancel", new { id = addId })).Code == 404, "完了した追加は取り消せない");
    // 次の追加は最初から
    var b2 = await BeginAdd(c);
    Check(b2.Id != addId, "完了後は新しい手続きとして始まる");

    // 60文字ちょうどは可・1文字の名前も可
    foreach (var name in new[] { new string('あ', 60), "鍵" })
    {
        var rb = await BeginAdd(c); var tok = await ReauthAdd(h, c, u, rb); await ConfirmAdd(c, tok);
        var opt = await CreationOptions(c);
        Check((await Complete(c, opt, "cred-len-" + name.Length, name)).Code == 200, $"{name.Length}文字の名前は可");
    }
    Check(await KeyCount(h, u) == 5, "鍵が5本");
}

// ======================================================================================
// 6. トークンの取り違え・他人・他セッション・失効・取り消し
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var a = await h.SeedUser("tok-a", 2); var b = await h.SeedUser("tok-b", 2);
    var (ca, _) = await h.Login(a); var (cb, _) = await h.Login(b);
    var (ca2, _) = await h.Login(a); // 同じユーザーの別セッション
    var add = await BeginAdd(ca);
    var token = await ReauthAdd(h, ca, a, add);
    Check((await cb.Post(Base + "add-confirm", new { token })).Code == 400, "他人のトークンは拒否");
    Check((await ca2.Post(Base + "add-confirm", new { token })).Code == 400, "同じユーザーでも別セッションのトークンは拒否");
    Check((await ca2.Post(Base + "add-resend", new { id = add.Id })).Code == 400, "別セッションは再送できない");
    Check((await ca2.Post(Base + "add-cancel", new { id = add.Id })).Code == 404, "別セッションは取り消せない（存在も教えない）");
    Check((await cb.Post(Base + "add-cancel", new { id = add.Id })).Code == 404, "他人は取り消せない");
    Check((await ca2.Post(Base + "add-reauth", new { id = add.Id, credential = Cred.Assertion(add.Options, a.Key(1)) })).Code == 400, "別セッションは再認証もできない");
    Check((await Row(h, add.Id)).EmailVerifiedAt is null && !(await Row(h, add.Id)).Cancelled, "拒否した操作は状態を変えない");
    // 招待登録用のトークン（join-*）は流用できない
    var joinToken = "join-synthetic-token-value";
    await h.Db(async d => { d.EmailTickets.Add(new EmailTicket { UserId = a.Id, Hash = Hash("join-email:" + joinToken), Expires = h.Clock.Unix + 3600 }); d.EmailTickets.Add(new EmailTicket { UserId = a.Id, Hash = Hash("join-enroll:" + joinToken), Expires = h.Clock.Unix + 3600 }); await d.SaveChangesAsync(); });
    Check((await ca.Post(Base + "add-confirm", new { token = joinToken })).Code == 400, "招待登録のトークン（join-*）では確認できない");
    // 逆方向: パスキー追加のトークンは招待登録の確認に使えない
    var anon = h.NewClient();
    Check((await anon.Post("/api/join/confirm", new { token })).Code == 400, "パスキー追加のトークンは招待登録でも使えない");
    // 生ハッシュ（用途接頭辞無し）が保存されていても一致しない
    Check((await ca.Post(Base + "add-confirm", new { token = Hash("passkey-add-email:" + token) })).Code == 400, "保存されたハッシュ値そのものは受け付けない");
    // 本人・本セッションなら通る。通ったトークンは再使用できない
    await ConfirmAdd(ca, token);
    Check((await ca.Post(Base + "add-confirm", new { token })).Code == 400, "トークンは一回限り");
    // 取り消し
    Check((await ca.Post(Base + "add-cancel", new { id = add.Id })).Code == 200, "本人・同セッションは取り消せる");
    Check((await Row(h, add.Id)).Cancelled, "取り消しを記録");
    Check((await ca.Post(Base + "add-options", new { })).Code == 400, "取り消し後は作成optionsを出さない");
    Check((await ca.Post(Base + "add-cancel", new { id = add.Id })).Code == 404, "二重の取り消しは404");
    Check((await State(ca)).GetProperty("addition").ValueKind == JsonValueKind.Null, "取り消し後はstateに出ない");
    // 取り消しでメール確認前のトークンも失効
    var add2 = await BeginAdd(ca); var token2 = await ReauthAdd(h, ca, a, add2);
    Check((await ca.Post(Base + "add-cancel", new { id = add2.Id })).Code == 200, "メール確認前でも取り消せる");
    Check((await ca.Post(Base + "add-confirm", new { token = token2 })).Code == 400, "取り消した追加のトークンは使えない");
}

// ======================================================================================
// 7. 失効：stamp変更・メール変更・セッション失効で最初からやり直し
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    // 7-a. メール変更（確認前）→ 確認できない
    var (c, u, addId, _) = await ReadyToComplete(h, "inv-a", 2); // 作成options取得済み
    // 確認済みの状態でメールを変更 → options・completeとも拒否、鍵は増えない
    var options = await CreationOptions(c);
    await h.Db(d => d.Users.Where(x => x.Id == u.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.Email, "changed@example.invalid").SetProperty(y => y.NormalizedEmail, "CHANGED@EXAMPLE.INVALID")));
    Check((await c.Post(Base + "add-options", new { })).Code == 400, "メール変更後は作成optionsを出さない");
    Check((await Complete(c, options, "cred-after-mail")).Code == 400, "メール変更後は完了できない");
    Check(await KeyCount(h, u) == 2 && (await Row(h, addId)).CompletedAt is null, "メール変更後は鍵を増やさず完了にもしない");
    var before = h.Mail.All.Length;
    var b = await BeginAdd(c);
    var token = await ReauthAdd(h, c, u, b);
    Check(h.Mail.All[^1].To == "changed@example.invalid" && h.Mail.All.Length == before + 1, "最初からやり直すと現在のアドレス宛に送る");
    await ConfirmAdd(c, token);
}
await using (var h = await Harness.StartAsync())
{
    // 7-b. メール変更（再認証後・確認前）→ 確認できない
    var u = await h.SeedUser("inv-b", 2); var (c, _) = await h.Login(u);
    var b = await BeginAdd(c); var token = await ReauthAdd(h, c, u, b);
    await h.Db(d => d.Users.Where(x => x.Id == u.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.NormalizedEmail, "CHANGED2@EXAMPLE.INVALID")));
    Check((await c.Post(Base + "add-confirm", new { token })).Code == 400, "メール変更後は確認できない");
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    Check((await c.Post(Base + "add-resend", new { id = b.Id })).Code == 400, "メール変更後は再送もできない");
    // 7-c. 完了直前のメール変更（optionsの後）→ 全体ロールバック
    var u2 = await h.SeedUser("inv-c", 2); var (c2, _) = await h.Login(u2);
    var b2 = await BeginAdd(c2); var t2 = await ReauthAdd(h, c2, u2, b2); await ConfirmAdd(c2, t2); var o2 = await CreationOptions(c2);
    await h.Db(d => d.Users.Where(x => x.Id == u2.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.NormalizedEmail, "CHANGED3@EXAMPLE.INVALID")));
    Check((await Complete(c2, o2, "cred-race")).Code == 400, "完了直前のメール変更は拒否");
    var r2 = await Row(h, b2.Id);
    Check(r2.CompletedAt is null && r2.CreationChallengeHash is not null && await KeyCount(h, u2) == 2, "完了の途中で拒否すると全体が巻き戻る（CompletedAt・challenge・鍵）");
}
await using (var h = await Harness.StartAsync())
{
    // 7-d. stamp変更・セッション失効 → 以後のどの操作も不可
    var (c, u, addId, options) = await ReadyToComplete(h, "inv-d", 2);
    await h.Db(d => d.Users.Where(x => x.Id == u.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.SecurityStamp, Guid.NewGuid().ToString("N"))));
    // 主体が無効になると、そのCSRFトークンも不一致になるため境界の400で止まる場合がある。どちらも拒否で、状態は変わらない。
    var stampOpt = await c.Post(Base + "add-options", new { }); var stampComplete = await Complete(c, options, "cred-stamp");
    Check(stampOpt.Code is 400 or 401 && stampComplete.Code is 400 or 401 && (await c.Get(Base + "state")).Code == 401, "SecurityStamp変更後は完了できない（400／401・stateは401）");
    Check(await KeyCount(h, u) == 2 && (await Row(h, addId)).CompletedAt is null, "stamp変更後は鍵を増やさない");
    // 同じユーザーが新しくログインしても、旧セッションの追加手続きは引き継げない
    var (c2, _) = await h.Login(u);
    Check((await State(c2)).GetProperty("addition").ValueKind == JsonValueKind.Null, "新しいセッションに旧セッションの追加は現れない");
    Check((await c2.Post(Base + "add-options", new { })).Code == 400, "新しいセッションは最初からやり直す");
    // セッション失効
    var (c3, s3) = await h.Login(u);
    var b = await BeginAdd(c3);
    await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Hash(s3), UserId = u.Id, RevokedAt = DateTimeOffset.UtcNow.ToString("O") }); await d.SaveChangesAsync(); });
    Check((await c3.Post(Base + "add-reauth", new { id = b.Id, credential = Cred.Assertion(b.Options, u.Key(1)) })).Code is 400 or 401 && (await c3.Get(Base + "state")).Code == 401, "セッション失効後は再認証できない");
    Check(!(await Row(h, b.Id)).ReauthenticatedAt.HasValue, "失効後の再認証は状態を変えない");
}
await using (var h = await Harness.StartAsync())
{
    // 7-e. 完了の途中失敗（既存のCredential IDと衝突）→ 全体ロールバック。他人の鍵を奪わない
    var (c, u, addId, options) = await ReadyToComplete(h, "rollback", 2);
    var other = await h.SeedUser("rollback-other", 1);
    h.Passkeys.OverrideCredentialId = other.Key(1);
    var r = await Complete(c, options, "ignored");
    h.Passkeys.OverrideCredentialId = null;
    Check(r.Code == 400, "既存のCredential IDと衝突する完了は拒否");
    var row = await Row(h, addId);
    Check(row.CompletedAt is null && row.CreationChallengeHash is not null, "完了印・challenge消費は巻き戻る");
    Check(await KeyCount(h, u) == 2 && await h.Db(d => d.UserPasskeys.CountAsync(p => p.UserId == other.Id)) == 1, "鍵は増えず、他人の鍵の持ち主も変わらない");
    // 自分の既存の鍵と同じIDでも上書きしない
    h.Passkeys.OverrideCredentialId = u.Key(1);
    Check((await Complete(c, options, "ignored")).Code == 400, "自分の既存の鍵と同じCredential IDでも拒否");
    h.Passkeys.OverrideCredentialId = null;
    Check((await Complete(c, options, "cred-fine")).Code == 200 && await KeyCount(h, u) == 3, "巻き戻し後も正しい完了は成功する");
}

// ======================================================================================
// 8. 削除：任意の鍵で再認証・他人／存在しないrefは一律404・最後の鍵は409・通知
// ======================================================================================
async Task<string[]> Refs(Client c) => (await State(c)).GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("ref").GetString()!).ToArray();
// confirm=true：届いたメールのリンクのトークンで delete-confirm まで済ませる（QNT16・18：メールのリンクでも確認する）。
async Task<(string ProofId, string Options)> BeginDelete(Harness h, Client c, string keyRef, bool confirm = true)
{
    var r = await c.Post(Base + "delete-begin", new { @ref = keyRef });
    Check(r.Code == 200, $"delete-begin {r.Code} {r.Body}");
    var j = r.Json();
    if (confirm)
    {
        var token = RecordingMail.DeleteTokenOf(h.Mail.All.Last(m => m.Body.Contains("deletion=")));
        var cf = await c.Post(Base + "delete-confirm", new { token });
        Check(cf.Code == 200, $"delete-confirm {cf.Code} {cf.Body}");
    }
    return (j.GetProperty("proofId").GetString()!, j.GetProperty("options").GetRawText());
}
Task<Resp> CompleteDelete(Client c, (string ProofId, string Options) b, string credId) =>
    c.Post(Base + "delete-complete", new { proofId = b.ProofId, credential = Cred.Assertion(b.Options, credId) });

await using (var h = await Harness.StartAsync())
{
    var u = await h.SeedUser("del", 3); var o = await h.SeedUser("del-other", 2);
    var (c, _) = await h.Login(u); var (co, _) = await h.Login(o);
    var refs = await Refs(c); var otherRefs = await Refs(co);
    // 他人のref・存在しないref・形式不正は一律404（同一本文）
    var r404a = await c.Post(Base + "delete-begin", new { @ref = otherRefs[0] });
    var r404b = await c.Post(Base + "delete-begin", new { @ref = new string('A', 64) });
    var r404c = await c.Post(Base + "delete-begin", new { @ref = "not-a-ref" });
    Check(r404a.Code == 404 && r404b.Code == 404 && r404c.Code == 404 && r404a.Body == r404b.Body && r404b.Body == r404c.Body, "他人のref・存在しないref・不正なrefは一律404（同一本文）");
    Check(await h.Db(d => d.PasskeyDeletionProofs.CountAsync()) == 0 && await KeyCount(h, u) == 3, "404の要求はDBを変えない");
    // 名前変更：本人のrefだけ。名前の規則は追加時と同じ。鍵の数・他人の鍵・再認証は変わらない。
    Check((await c.Post(Base + "rename", new { @ref = otherRefs[0], name = "Stolen" })).Code == 404 && (await c.Post(Base + "rename", new { @ref = new string('A', 64), name = "Stolen" })).Code == 404, "他人のref・存在しないrefの名称変更は404");
    Check((await c.Post(Base + "rename", new { @ref = refs[1], name = "" })).Code == 400 && (await c.Post(Base + "rename", new { @ref = refs[1], name = new string('x', 61) })).Code == 400 && (await c.Post(Base + "rename", new { @ref = refs[1], name = "a\u200Bb" })).Code == 400, "空・61文字・書式文字の名称変更は400");
    Check((await c.Post(Base + "rename", new { @ref = refs[1], name = "  Renamed key  " })).Code == 200, "本人のパスキーは名称変更できる");
    var renamedState = (await c.Get(Base + "state")).Body;
    Check(renamedState.Contains("\"Renamed key\"") && !renamedState.Contains("Stolen") && await KeyCount(h, u) == 3 && !(await co.Get(Base + "state")).Body.Contains("Renamed key"), "名称変更は前後空白を除いて保存し、鍵の数と他人の一覧は変えない");

    var b = await BeginDelete(h, c, refs[0], confirm: false);
    var proof = await h.Db(d => d.PasskeyDeletionProofs.AsNoTracking().SingleAsync(p => p.Id == b.ProofId));
    Check(proof.UserId == u.Id && proof.CredentialHash.Length == 64 && proof.CredentialHash != refs[0] && proof.ChallengeHash!.Length == 64 && proof.ExpiresAt - proof.CreatedAt == 900 && proof.ConsumedAt is null && proof.VerifiedAt is null, "証明行: CredentialHash・ChallengeHash・5分");
    var allowed = JsonDocument.Parse(b.Options).RootElement.GetProperty("allowCredentials").EnumerateArray().Select(x => x.GetProperty("id").GetString()).OrderBy(x => x).ToArray();
    Check(allowed.SequenceEqual((await h.KeyCredentialIds(u.Id)).OrderBy(x => x)), "削除用optionsは本人の任意の鍵を許可（削除対象に限らない）");
    // メールのリンクの確認前は完了できない（412）。証明は消費されず、確認後に完了できる。
    var delMail = h.Mail.All.Last(m => m.Body.Contains("deletion="));
    var delToken = RecordingMail.DeleteTokenOf(delMail);
    Check(delMail.To == u.Email && delMail.Body.Contains($"{h.Origin}/#/account/passkeys?deletion={delToken}") && delMail.MessageId == SemMessageId.For("passkey-delete-verify", Hash("passkey-delete-email:" + delToken)), "削除の確認メールは本人宛・リンクは設定済み公開Origin");
    Check(proof.EmailTokenHash == Hash("passkey-delete-email:" + delToken) && proof.EmailSentAt == proof.CreatedAt && proof.EmailConfirmedAt is null, "トークンは用途付きSHA-256で保存・未確認");
    Check((await CompleteDelete(c, b, u.Key(2))).Code == 412 && await KeyCount(h, u) == 3 && (await h.Db(d => d.PasskeyDeletionProofs.AsNoTracking().SingleAsync(p => p.Id == b.ProofId))).ConsumedAt is null, "メール確認前の完了は412で、鍵も証明も変えない");
    Check((await co.Post(Base + "delete-confirm", new { token = delToken })).Code == 400, "他人はトークンで確認できない");
    var (csOther, _) = await h.Login(u);
    Check((await csOther.Post(Base + "delete-confirm", new { token = delToken })).Code == 400, "同じユーザーでも別セッションは確認できない");
    Check((await c.Post(Base + "delete-confirm", new { token = new string('A', 43) })).Code == 400, "違うトークンは400");
    Check((await c.Post(Base + "delete-confirm", new { token = delToken })).Code == 200, "本人の同じセッションなら確認できる");
    Check((await c.Post(Base + "delete-confirm", new { token = delToken })).Code == 400, "トークンは一回限り");
    // 他人・他セッションのproofIdでは完了できない
    Check((await co.Post(Base + "delete-complete", new { proofId = b.ProofId, credential = Cred.Assertion(b.Options, u.Key(2)) })).Code == 400, "他人は他人の証明を完了できない");
    var (cs, _) = await h.Login(u);
    Check((await CompleteDelete(cs, b, u.Key(2))).Code == 400, "同じユーザーでも別セッションは完了できない");
    Check(await KeyCount(h, u) == 3, "拒否した完了は鍵を消さない");
    // 本人以外のassertion・UV無し → 拒否し、証明を焼く
    h.Reauth.WrongUser = true;
    Check((await CompleteDelete(c, b, u.Key(2))).Code == 400, "別人のassertionは拒否");
    h.Reauth.WrongUser = false;
    Check((await h.Db(d => d.PasskeyDeletionProofs.AsNoTracking().SingleAsync(p => p.Id == b.ProofId))).ConsumedAt is not null, "失敗した試行の証明は消費される");
    Check((await CompleteDelete(c, b, u.Key(2))).Code == 400, "消費済みの証明は再利用できない");
    var b2 = await BeginDelete(h, c, refs[0]);
    Check((await h.Db(d => d.PasskeyDeletionProofs.AsNoTracking().SingleAsync(p => p.Id == b.ProofId))).ConsumedAt is not null && b2.ProofId != b.ProofId, "同じ鍵の新しいbeginは前の証明を取り消す");
    h.Reauth.NotUserVerified = true;
    Check((await CompleteDelete(c, b2, u.Key(2))).Code == 400, "UV無しのassertionは拒否");
    h.Reauth.NotUserVerified = false;
    var b3 = await BeginDelete(h, c, refs[0]);
    var mails = h.Mail.All.Length;
    // 削除する鍵とは別の鍵（key 3）で再認証して key 1 を削除できる（紛失した鍵も消せる）
    var done = await CompleteDelete(c, b3, u.Key(3));
    Check(done.Code == 200, $"別の鍵での再認証で削除できる {done.Code} {done.Body}");
    var left = (await h.KeyCredentialIds(u.Id)).Select(x => Encoding.UTF8.GetString(Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(x))).OrderBy(x => x).ToArray();
    Check(left.SequenceEqual([u.Key(2), u.Key(3)]), "対象の鍵だけが消える");
    var pr = await h.Db(d => d.PasskeyDeletionProofs.AsNoTracking().SingleAsync(p => p.Id == b3.ProofId));
    Check(pr.ConsumedAt == h.Clock.Unix && pr.ChallengeHash is null, "証明を消費");
    var note = h.Mail.All[^1];
    Check(h.Mail.All.Length == mails + 1 && note.To == u.Email && note.MessageId == SemMessageId.For("passkey-deleted", b3.ProofId) && !note.Body.Contains("http"), "削除の通知メールは本人宛・リンク無し");
    Check((await CompleteDelete(c, b3, u.Key(3))).Code == 400, "完了済みの証明は再利用できない");
    Check((await c.Post(Base + "delete-begin", new { @ref = refs[0] })).Code == 404, "削除済みの鍵のrefは404");
    // 期限切れの証明
    var refs2 = await Refs(c);
    var b4 = await BeginDelete(h, c, refs2[0]);
    h.Clock.Advance(TimeSpan.FromSeconds(901));
    Check((await CompleteDelete(c, b4, u.Key(3))).Code == 400 && await KeyCount(h, u) == 2, "証明は15分で失効");
    // 通知メールの送信失敗でも削除は残る
    var b5 = await BeginDelete(h, c, refs2[0]);
    h.Mail.Throw = true;
    var failed = await CompleteDelete(c, b5, u.Key(3));
    h.Mail.Throw = false;
    Check(failed.Code == 200 && await KeyCount(h, u) == 1, "通知メールの送信失敗でも削除は残る");
    // 最後の鍵は409
    var last = (await Refs(c))[0];
    var b6 = await BeginDelete(h, c, last);
    var lastRes = await CompleteDelete(c, b6, u.Key(3));
    Check(lastRes.Code == 409 && await KeyCount(h, u) == 1, "最後の鍵は削除できない（409）");
    Check((await h.Db(d => d.PasskeyDeletionProofs.AsNoTracking().SingleAsync(p => p.Id == b6.ProofId))).ConsumedAt is not null, "409でも証明は消費される");
    Check(!lastRes.Body.Contains(u.Id) && !lastRes.Body.Contains(Sentinel), "409の本文に識別子を含めない");
    // 他のユーザーの鍵は影響を受けない
    Check(await KeyCount(h, o) == 2, "他のユーザーの鍵は変わらない");
}

// ======================================================================================
// 9. 同時削除：成功は鍵が残る範囲だけ（複数ラウンド）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    for (var round = 0; round < 12; round++)
    {
        // 2本の鍵を同時に削除 → 成功は1件・409が1件・1本残る
        var u = await h.SeedUser($"race2-{round}", 2); var (c, _) = await h.Login(u);
        var refs = await Refs(c); await c.Csrf();
        var p1 = await BeginDelete(h, c, refs[0]); var p2 = await BeginDelete(h, c, refs[1]);
        var results = await Task.WhenAll(CompleteDelete(c, p1, u.Key(1)), CompleteDelete(c, p2, u.Key(2)));
        var codes = results.Select(r => r.Code).OrderBy(x => x).ToArray();
        Check(codes.SequenceEqual([200, 409]) && await KeyCount(h, u) == 1, $"2本の同時削除: 成功1件・409が1件・1本残る（round {round}: {string.Join(',', codes)}）");
    }
    for (var round = 0; round < 6; round++)
    {
        // 3本を同時に削除 → 成功2件・409が1件・1本残る
        var u = await h.SeedUser($"race3-{round}", 3); var (c, _) = await h.Login(u);
        var refs = await Refs(c); await c.Csrf();
        var ps = new List<(string, string)>(); foreach (var r in refs) ps.Add(await BeginDelete(h, c, r));
        var results = await Task.WhenAll(ps.Select((p, i) => CompleteDelete(c, p, u.Key(i + 1))));
        var codes = results.Select(r => r.Code).OrderBy(x => x).ToArray();
        Check(codes.SequenceEqual([200, 200, 409]) && await KeyCount(h, u) == 1, $"3本の同時削除: 成功2件・409が1件・1本残る（round {round}: {string.Join(',', codes)}）");
    }
    for (var round = 0; round < 6; round++)
    {
        // 同じ証明の同時再送 → 成功は1件
        var u = await h.SeedUser($"race1-{round}", 2); var (c, _) = await h.Login(u);
        var refs = await Refs(c); await c.Csrf();
        var p = await BeginDelete(h, c, refs[0]);
        var cred = Cred.Assertion(p.Options, u.Key(2));
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => c.Post(Base + "delete-complete", new { proofId = p.ProofId, credential = cred })));
        Check(results.Count(r => r.Code == 200) == 1 && await KeyCount(h, u) == 1, $"同じ証明の同時再送は成功1件（round {round}）");
    }
    // 同じ完了の同時再送（追加）→ 成功は1件
    var (c2, u2, addId, options) = await ReadyToComplete(h, "race-add", 2);
    var attestation = Cred.Attestation(options, "cred-concurrent");
    var adds = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => c2.Post(Base + "add-complete", new { credential = attestation, name = "同時" })));
    Check(adds.Count(r => r.Code == 200) == 1 && await KeyCount(h, u2) == 3, "同じ追加の同時完了は成功1件");
    _ = addId;
}

// ======================================================================================
// 10. メール：未設定は503でDB不変・送信失敗でも業務は残る
// ======================================================================================
foreach (var mode in new[] { MailMode.Disabled, MailMode.Missing })
{
    await using var h = await Harness.StartAsync(mail: mode);
    var u = await h.SeedUser("mail-" + mode, 2); var (c, _) = await h.Login(u);
    var r = await c.Post(Base + "add-begin", new { });
    Check(r.Code == 503, $"メール送信が使えない配置（{mode}）は503");
    Check(await h.Db(d => d.PasskeyAdditions.CountAsync()) == 0, $"{mode}: DBを変えない");
    Check((await c.Post(Base + "add-reauth", new { id = "x", credential = "{}" })).Code == 503 && (await c.Post(Base + "add-resend", new { id = "x" })).Code == 503, $"{mode}: 再認証・再送も503");
    Check((await c.Get(Base + "state")).Code == 200, $"{mode}: 一覧は使える");
    // 削除もメールのリンクで確認するため、メールが使えない間は始められない（QNT19。メール修正か復旧で対処）
    var refs = await Refs(c);
    Check((await c.Post(Base + "delete-begin", new { @ref = refs[0] })).Code == 503 && await h.Db(d => d.PasskeyDeletionProofs.CountAsync()) == 0 && await KeyCount(h, u) == 2, $"{mode}: 削除は始められず503・DBを変えない");
}
await using (var h = await Harness.StartAsync())
{
    var u = await h.SeedUser("mailfail", 2); var (c, _) = await h.Login(u);
    var b = await BeginAdd(c);
    h.Mail.Outcome = EmailSendOutcome.TransientFailure;
    var r = await c.Post(Base + "add-reauth", new { id = b.Id, credential = Cred.Assertion(b.Options, u.Key(1)) });
    Check(r.Code == 200 && !r.Json().GetProperty("mailAccepted").GetBoolean(), "送信が失敗しても再認証は残り、mailAcceptedはfalse");
    var row = await Row(h, b.Id);
    Check(row.ReauthenticatedAt is not null && row.EmailTokenHash is not null && !row.Cancelled, "送信失敗でも追加手続きは取り消さない");
    h.Mail.Outcome = EmailSendOutcome.Accepted; h.Mail.Throw = true;
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    var r2 = await c.Post(Base + "add-resend", new { id = b.Id });
    var tokenThrown = RecordingMail.TokenOf(h.Mail.All[^1]); collected.Add(tokenThrown);
    Check(r2.Code == 200 && !r2.Json().GetProperty("mailAccepted").GetBoolean() && !r2.Body.Contains(tokenThrown), "送信が例外でも再送は業務として残る（トークンを応答へ出さない）");
    h.Mail.Throw = false;
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    Check((await c.Post(Base + "add-resend", new { id = b.Id })).Code == 200, "送信が回復したら再送できる");
    var good = RecordingMail.TokenOf(h.Mail.All[^1]); collected.Add(good);
    await ConfirmAdd(c, good);
}

// ======================================================================================
// 11. 保存内容・応答・ログに秘密が出ない
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, u, addId, options) = await ReadyToComplete(h, "secret", 2);
    var begin = await BeginAdd(c);           // 追加のやり直し（旧行は取り消し）
    var tok = await ReauthAdd(h, c, u, begin);
    h.Mail.Throw = true; h.Clock.Advance(TimeSpan.FromSeconds(61));
    var resendBody = (await c.Post(Base + "add-resend", new { id = begin.Id })).Body; // 例外本文に宛先・本文を入れた送信失敗
    h.Mail.Throw = false;
    var refs = await Refs(c); var del = await BeginDelete(h, c, refs[0]);
    h.Mail.Throw = true;
    var delRes = await CompleteDelete(c, del, u.Key(2));
    h.Mail.Throw = false;
    Check(delRes.Code == 200, "秘密の検査用の削除");
    var latest = RecordingMail.TokenOf(h.Mail.All.Last(m => m.Body.Contains("addition=")));
    collected.Add(latest);

    var dump = await h.Db(async d =>
        JsonSerializer.Serialize(await d.PasskeyAdditions.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.PasskeyDeletionProofs.AsNoTracking().ToListAsync()));
    var challenges = new List<string> { JsonDocument.Parse(options).RootElement.GetProperty("challenge").GetString()!, JsonDocument.Parse(begin.Options).RootElement.GetProperty("challenge").GetString()!, JsonDocument.Parse(del.Options).RootElement.GetProperty("challenge").GetString()! };
    foreach (var secret in collected.Concat(challenges).Concat([u.Email, Sentinel, "example.invalid", u.Key(1), u.Key(2), WebEncoders_B64(u.Key(1)), WebEncoders_B64(u.Key(2))]))
        Check(!dump.Contains(secret, StringComparison.Ordinal), "DB（追加・削除の証明）に平文のトークン・challenge・メール・Credential IDが無い");
    var logText = h.Logs.Text;
    foreach (var secret in collected.Concat(challenges).Concat([u.Email, Sentinel, "example.invalid", u.Key(1), u.Key(2), WebEncoders_B64(u.Key(1)), WebEncoders_B64(u.Key(2)), "SMTP failed"]))
        Check(!logText.Contains(secret, StringComparison.Ordinal), "ログにトークン・challenge・宛先・Credential ID・例外本文が出ない");
    Check(logText.Contains("SEM_ACCOUNT_PASSKEY_BOUNDARY") && logText.Contains("SEM_PASSKEY_MAIL"), "診断と送信結果は固定語だけで記録される");
    foreach (var body in new[] { resendBody, delRes.Body })
        Check(!body.Contains(Sentinel) && !body.Contains("SMTP failed") && collected.All(t => !body.Contains(t)), "応答にトークン・宛先・例外本文が出ない");
    // 応答の網羅: 失敗応答にも秘密が出ない
    var errs = new[] { await c.Post(Base + "add-confirm", new { token = tok }), await c.Post(Base + "delete-begin", new { @ref = "x" }), await c.Post(Base + "add-complete", new { credential = Cred.Attestation(options, "cred-e"), name = "n" }) };
    foreach (var e in errs) Check(e.Code >= 400 && !e.Body.Contains(latest) && !e.Body.Contains(tok) && !e.Body.Contains(Sentinel) && !e.Body.Contains("cred-"), "失敗応答に秘密を含めない");
    Check(h.Mail.All.Where(m => m.Body.Contains("addition=")).All(m => m.To == u.Email), "確認メールは本人のアドレスだけへ");
}

// ======================================================================================
// 12. レート制限：IP別（ポリシー）とユーザー別（認証後）
// ======================================================================================
await using (var h = await Harness.StartAsync(o => o.UserPermitLimit = 4))
{
    var u = await h.SeedUser("rate-user", 1); var (c, _) = await h.Login(u);
    var codes = new List<int>(); for (var i = 0; i < 6; i++) codes.Add((await c.Get(Base + "state")).Code);
    Check(codes.Take(4).All(x => x == 200) && codes.Skip(4).All(x => x == 429), $"ユーザー別の上限を超えると429（{string.Join(',', codes)}）");
    var other = await h.SeedUser("rate-user-2", 1); var (c2, _) = await h.Login(other);
    Check((await c2.Get(Base + "state")).Code == 200, "上限は他のユーザーに影響しない");
    h.Clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
    Check((await c.Get(Base + "state")).Code == 200, "窓が明けると再び使える");
}
await using (var h = await Harness.StartAsync(o => o.IpPermitLimit = 3))
{
    var anon = h.NewClient();
    var codes = new List<int>(); for (var i = 0; i < 5; i++) codes.Add((await anon.Get(Base + "state")).Code);
    Check(codes.Take(3).All(x => x == 401) && codes.Skip(3).All(x => x == 429), $"IP別の上限（sem-account-passkey）を超えると429（{string.Join(',', codes)}）");
}

static string WebEncoders_B64(string s) => Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(s));
Console.WriteLine($"アカウントのパスキー追加・削除（API）: {checks}検査成功。合成データ・一時SQLite・loopbackのみ。");
Console.WriteLine("注意: パスキーの暗号検証（署名・challenge・Origin・RP）は固定結果の差し替え境界で代替した。標準Identityを呼ぶ実装が既定であることだけを検査している。実暗号検証は後続PR②のブラウザー検査（CDP仮想認証器）で確認する。");
