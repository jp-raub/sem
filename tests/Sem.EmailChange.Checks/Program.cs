using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static T;

// メールアドレス変更（WP04 PR①）の合成検査。実DB・実鍵・実メール・実個人情報には触れない（example.invalid・一時SQLite・loopback）。
// 注意: パスキーの暗号検証（署名・challenge・Origin・RP）はここでは固定結果の差し替え境界（IPasskeyReauthentication）で代替する。
//       標準Identityを呼ぶ実装が既定であることだけを検査し、実暗号検証はPR②の仮想認証器（CDP）で確認する。
int checks = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception("検査失敗: " + label); checks++; }
var collected = new List<string>(); // 応答・DB・ログへ出てはいけない秘密（トークン）
var bodies = new List<string>();     // 観測した応答本文（秘密が出ていないことの確認用）

// ---- 0. 既定は標準Identity・サービス登録・暫定値 ----
{
    var services = new ServiceCollection().AddLogging().AddSemNativeAuthentication(new AuthenticationSettings("https://x.example.invalid", Path.Combine(Path.GetTempPath(), "sem-email-change-di-" + Guid.NewGuid().ToString("N"))));
    var r = services.Single(x => x.ServiceType == typeof(IPasskeyReauthentication));
    Check(r.ImplementationType == typeof(IdentityPasskeyReauthentication) && r.Lifetime == ServiceLifetime.Scoped, "DIの既定のassertion検証は標準Identityを呼ぶ実装");
    var asm = typeof(IdentityPasskeyReauthentication).Assembly;
    Check(asm.GetTypes().All(t => t.IsInterface || !typeof(IPasskeyReauthentication).IsAssignableFrom(t) || t == typeof(IdentityPasskeyReauthentication)), "製品assemblyに検査用の固定assertion実装を含めない");
    Check(services.Any(x => x.ServiceType == typeof(EmailChangeService) && x.Lifetime == ServiceLifetime.Scoped), "サービス登録");
    var o = new EmailChangeOptions();
    Check(o.ChallengeLifetime == TimeSpan.FromMinutes(5) && o.ConfirmationLifetime == TimeSpan.FromMinutes(15) && o.MaxFailures == 5 && o.FailureWindow == TimeSpan.FromMinutes(15) &&
          o.MaxSends == 3 && o.SendWindow == TimeSpan.FromHours(1) && o.SendInterval == TimeSpan.FromSeconds(60), "暫定値: challenge5分・確認15分・失敗5回/15分・送信3回/時・間隔60秒");
    Check(AuthenticationSession.Hash(EmailChangeService.TokenPurpose + "x") != AuthenticationSession.Hash("passkey-add-email:x") &&
          AuthenticationSession.Hash(EmailChangeService.TokenPurpose + "x") != AuthenticationSession.Hash("join-email:x") &&
          AuthenticationSession.Hash(EmailChangeService.TokenPurpose + "x") != AuthenticationSession.Hash("join-enroll:x"), "トークンの用途接頭辞はパスキー追加・招待登録と分離");
}

// ---- 共通の流れ ----
async Task<(string Id, string Options)> Begin(Client c, string email)
{
    var r = await c.Post(Base + "begin", new { email });
    Check(r.Code == 200, $"begin {r.Code} {r.Body}");
    bodies.Add(r.Body);
    var j = r.Json();
    return (j.GetProperty("id").GetString()!, j.GetProperty("options").GetRawText());
}
// 再認証まで進めて、確認メールのトークンを返す（使用中の宛先ならnull＝通知のみ）。
async Task<string?> Reauth(Harness h, Client c, Seed u, (string Id, string Options) b, int key = 1)
{
    var before = h.Mail.All.Length;
    var r = await c.Post(Base + "reauth", new { id = b.Id, credential = Cred.Assertion(b.Options, u.Key(key)) });
    Check(r.Code == 200, $"reauth {r.Code} {r.Body}");
    bodies.Add(r.Body);
    Check(h.Mail.All.Length == before + 1, "reauth後のメールは1通");
    var token = RecordingMail.TokenOf(h.Mail.All[^1]);
    if (token.Length == 0) return null;
    collected.Add(token);
    return token;
}
async Task<(Client C, Seed U, string Id, string Token, string Target)> Ready(Harness h, string tag, string? target = null)
{
    var u = await h.SeedUser(tag, 2); var (c, _) = await h.Login(u);
    target ??= Harness.NewAddress(tag);
    var b = await Begin(c, target);
    var token = await Reauth(h, c, u, b);
    Check(token is { Length: > 20 }, "確認トークンが届く");
    return (c, u, b.Id, token!, target);
}
async Task<Resp> Confirm(Client c, string token) { var r = await c.Post(Base + "confirm", new { token }); bodies.Add(r.Body); return r; }
async Task<EmailChangeOperation> Op(Harness h, string userId) => await h.Db(d => d.EmailChangeOperations.AsNoTracking().SingleAsync(o => o.UserId == userId));
async Task<ApplicationUser> User(Harness h, string userId) => await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == userId));
async Task<JsonElement> State(Client c)
{
    var r = await c.Get(Base + "state");
    Check(r.Code == 200, $"state {r.Code}");
    return r.Json();
}
// 応答の「形」。IDと時刻は毎回違うため値は比べない。
async Task<string> Shape(Resp r)
{
    await Task.CompletedTask;
    var j = r.Json(); var parts = new List<string> { r.Code.ToString() };
    foreach (var p in j.EnumerateObject().OrderBy(p => p.Name))
    {
        parts.Add(p.Name);
        if (p.Value.ValueKind == JsonValueKind.Object) foreach (var q in p.Value.EnumerateObject().OrderBy(q => q.Name)) parts.Add(p.Name + "." + q.Name + (q.Name == "stage" ? "=" + q.Value.GetString() : ""));
        else if (p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False) parts.Add(p.Name + "=" + p.Value.GetBoolean());
        else if (p.Value.ValueKind == JsonValueKind.String && p.Name is "error" or "message") parts.Add(p.Name + "=" + p.Value.GetString());
    }
    return string.Join("|", parts);
}

// ======================================================================================
// 1. 認証の境界：通常セッションだけ。登録用Cookie・未ログイン・失効は入れない
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var u = await h.SeedUser("auth", 2);
    var anon = h.NewClient();
    Check((await anon.Get(Base + "state")).Code == 401, "未ログインのstateは401");
    Check((await anon.Post(Base + "begin", new { email = "a@example.invalid" })).Code == 401, "未ログインのbeginは401");
    Check((await anon.Post(Base + "confirm", new { token = "x" })).Code == 401, "未ログインのconfirmは401");
    var enr = h.NewClient();
    Check((await enr.Get($"/test/enrollment-cookie/{u.Id}")).Code == 200 && enr.HasCookie("__Host-SEM-Enrollment"), "登録用Cookieを付与（検査用）");
    Check((await enr.Get(Base + "state")).Code == 401 && (await enr.Post(Base + "begin", new { email = "a@example.invalid" })).Code == 401, "登録用Cookieではメールを変更できない");
    Check((await enr.Post(Base + "confirm", new { token = "x" })).Code == 401, "登録用Cookieではconfirmできない（復旧・登録用の限定セッションは対象外）");

    var (c, session) = await h.Login(u);
    var s = await State(c);
    Check(s.GetProperty("change").ValueKind == JsonValueKind.Null, "stateは変更なし");
    await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Hash(session), UserId = u.Id, RevokedAt = DateTimeOffset.UtcNow.ToString("O") }); await d.SaveChangesAsync(); });
    Check((await c.Get(Base + "state")).Code == 401 && (await c.Post(Base + "begin", new { email = "a@example.invalid" })).Code == 401, "失効したセッションでは変更できない");
    var (c2, _) = await h.Login(u);
    Check((await c2.Get(Base + "state")).Code == 200, "別セッションは有効");
    await h.Db(d => d.Users.Where(x => x.Id == u.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.SecurityStamp, Guid.NewGuid().ToString("N"))));
    Check((await c2.Get(Base + "state")).Code == 401, "SecurityStamp変更後は入れない");
    var v = await h.SeedUser("auth-b", 1); var (cv, _) = await h.Login(v);
    await h.Db(d => d.Users.Where(x => x.Id == v.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.Enabled, false)));
    Check((await cv.Get(Base + "state")).Code == 401, "停止ユーザーは入れない");
    var w = await h.SeedUser("auth-c", 1); var (cw, _) = await h.Login(w);
    await h.Db(d => d.Users.Where(x => x.Id == w.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.EmailConfirmed, false)));
    Check((await cw.Get(Base + "state")).Code == 401, "EmailConfirmedが外れたユーザーは入れない");
    Check(await h.Db(d => d.EmailChangeOperations.CountAsync()) == 0, "拒否した操作はDBを変えない");
}

// ======================================================================================
// 2. HTTP境界：POST限定・クエリ禁止・Origin・CSRF・Content-Type・本文上限・厳格JSON・余分な項目
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var u = await h.SeedUser("boundary", 2);
    var (c, _) = await h.Login(u);
    var ok = "{\"email\":\"" + Harness.NewAddress("b") + "\"}";
    Check((await c.Send(HttpMethod.Get, Base + "begin", sendOrigin: false, csrfHeader: false)).Code == 405, "beginのGETは405");
    Check((await c.Send(HttpMethod.Post, Base + "state", "{}")).Code == 405, "stateのPOSTは405");
    Check((await c.Send(HttpMethod.Post, Base + "begin?x=1", ok)).Code == 400, "クエリは400");
    Check((await c.Get(Base + "state?x=1")).Code == 400, "stateのクエリも400");
    Check((await c.Post(Base + "nope", new { })).Code == 404, "未知の操作は404");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, origin: "https://evil.example.invalid")).Code == 403, "Origin不一致は403");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, sendOrigin: false)).Code == 403, "Origin無しは403");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, origin: h.Origin + "/")).Code == 403, "Originは完全一致");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, csrfOverride: "bogus")).Code == 400, "CSRFトークン不正は400");
    var stale = h.NewClient(); var staleToken = await stale.Csrf();
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, csrfOverride: staleToken)).Code == 400, "別の主体のCSRFトークンは拒否");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "{\"email\":\"" + new string('x', 5000) + "\"}")).Code == 413, "本文上限（4KiB）を超えると413");
    Check((await c.Send(HttpMethod.Post, Base + "reauth", "{\"id\":\"a\",\"credential\":\"" + new string('x', 70_000) + "\"}")).Code == 413, "reauthでも上限（64KiB）で413");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "{")).Code == 400, "壊れたJSONは400");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ((char)0xFEFF).ToString() + ok)).Code == 400, "BOM付きは400");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "[]")).Code == 400, "配列は400");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "{\"email\":\"a@example.invalid\",\"extra\":\"x\"}")).Code == 400, "beginへの余分な項目は400");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "{\"email\":\"a@example.invalid\",\"email\":\"b@example.invalid\"}")).Code == 400, "重複項目は400");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "{\"email\":1}")).Code == 400, "文字列以外は400");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "{\"email\":\"\"}")).Code == 400, "空のメールは400");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "{}")).Code == 400, "メール無しは400");
    Check((await c.Send(HttpMethod.Post, Base + "confirm", "{\"token\":\"a\",\"extra\":\"x\"}")).Code == 400, "confirmへの余分な項目は400");
    Check((await c.Send(HttpMethod.Post, Base + "confirm", "{\"token\":\"" + new string('a', 129) + "\"}")).Code == 400, "長すぎるトークンは400");
    Check((await c.Send(HttpMethod.Post, Base + "confirm", "{\"token\":\"a\\nb\"}")).Code == 400, "制御文字入りのトークンは400");
    Check((await c.Send(HttpMethod.Post, Base + "cancel", "{\"id\":\"a\",\"x\":\"y\"}")).Code == 400, "cancelへの余分な項目は400");
    Check(await h.Db(d => d.EmailChangeOperations.CountAsync()) == 0 && await h.Db(d => d.EmailChangeRateStates.CountAsync()) == 0, "境界で拒否した要求はDBを変えない");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok)).Code == 200, "正しい要求は通る");
}

// ======================================================================================
// 3. begin：検査・メール未設定は503でDB不変・旧行の入替・平文なし
// ======================================================================================
foreach (var mode in new[] { MailMode.Disabled, MailMode.Missing })
    await using (var h = await Harness.StartAsync(mail: mode))
    {
        var u = await h.SeedUser("nomail", 2); var (c, _) = await h.Login(u);
        Check((await c.Post(Base + "begin", new { email = Harness.NewAddress("nm") })).Code == 503, $"メール送信が使えない配置（{mode}）ではbeginは503");
        Check((await c.Post(Base + "reauth", new { id = "x", credential = "{}" })).Code == 503 && (await c.Post(Base + "resend", new { id = "x" })).Code == 503, $"{mode}: reauth・resendも503");
        Check(await h.Db(d => d.EmailChangeOperations.CountAsync()) == 0 && await h.Db(d => d.EmailChangeRateStates.CountAsync()) == 0, $"{mode}: DBを変えない");
        Check((await c.Post(Base + "confirm", new { token = "x" })).Code == 400 && (await c.Post(Base + "cancel", new { id = "x" })).Code == 404, $"{mode}: 確認・取消は送信不要で通常どおり拒否");
    }
await using (var h = await Harness.StartAsync())
{
    var u = await h.SeedUser("begin", 2); var (c, _) = await h.Login(u);
    foreach (var bad in new[] { "not-an-email", "a@b", "a b@example.invalid", "a@example.invalid\nb@example.invalid", "<a@example.invalid>", new string('x', 250) + "@example.invalid", "a@@example.invalid", "a@localhost" })
        Check((await c.Post(Base + "begin", new { email = bad })).Code == 400, "形式不正のメールは400: " + (bad.Length > 20 ? bad[..20] : bad.Replace("\n", "\\n")));
    Check((await c.Post(Base + "begin", new { email = u.Email })).Code == 400, "現在のアドレスと同じなら400");
    Check((await c.Post(Base + "begin", new { email = u.Email.ToUpperInvariant() })).Code == 400, "大文字違いでも現在のアドレスと同じなら400");
    Check(await h.Db(d => d.EmailChangeOperations.CountAsync()) == 0 && h.Mail.All.Length == 0, "拒否したbeginはDBもメールも変えない");

    var target = Harness.NewAddress("begin");
    var b = await Begin(c, target);
    var row = await Op(h, u.Id);
    Check(row.Id == b.Id && row.Status == "Pending" && row.ReauthenticatedAt is null && row.TokenHash is null && row.ChallengeHash is { Length: 64 }, "begin直後はPending・再認証前・トークン無し・challengeのハッシュあり");
    Check(row.ExpiresAt - row.CreatedAt == 300 && row.ChallengeExpiresAt == row.ExpiresAt, "beginのchallenge期限は5分");
    Check(row.SessionHash.Length == 64 && row.SecurityStamp == (await User(h, u.Id)).SecurityStamp, "セッション・stampへ束縛");
    Check(row.OriginalEmailHash == Hash("email-change-original:" + u.Email.ToUpperInvariant()), "旧アドレスは用途付きハッシュ");
    Check(row.TargetEmailHash == Hash($"email-change-target:{u.Id}:{target.ToUpperInvariant()}"), "変更先は本人IDを混ぜた用途付きハッシュ");
    Check(row.ProtectedTargetEmail.Length > 0 && !row.ProtectedTargetEmail.Contains(Sentinel) && !row.ProtectedTargetEmail.Contains("example.invalid"), "変更先は保護して保存（平文でない）");
    using (var scope = h.App.Services.CreateScope())
        Check(scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector("SEM.EmailChange.Target.v1").Unprotect(row.ProtectedTargetEmail) == target, "保護した変更先はDataProtectionで復元できる");
    var allowed = JsonDocument.Parse(b.Options).RootElement.GetProperty("allowCredentials").EnumerateArray().Select(x => x.GetProperty("id").GetString()).OrderBy(x => x).ToArray();
    Check(allowed.SequenceEqual((await h.KeyCredentialIds(u.Id)).OrderBy(x => x)), "再認証optionsは本人の鍵だけを許可する");
    var st = (await State(c)).GetProperty("change");
    Check(st.GetProperty("id").GetString() == b.Id && st.GetProperty("stage").GetString() == "reauthentication", "stateの段階: reauthentication");
    Check(h.Mail.All.Length == 0, "beginはメールを送らない");

    // 再度beginすると旧行を入れ替える（UserId一意）。旧Idは使えない。
    var b2 = await Begin(c, Harness.NewAddress("begin2"));
    Check(b2.Id != b.Id && await h.Db(d => d.EmailChangeOperations.CountAsync()) == 1, "再beginは旧行を削除して新しいIdで入れ替える");
    Check((await c.Post(Base + "reauth", new { id = b.Id, credential = Cred.Assertion(b.Options, u.Key(1)) })).Code == 400, "入れ替えられた旧Idでは再認証できない");
    Check((await c.Post(Base + "reauth", new { id = "no-such", credential = Cred.Assertion(b2.Options, u.Key(1)) })).Code == 400, "存在しないidは拒否");
}

// ======================================================================================
// 4. reauth：再認証なしでは確認できない・拒否条件・成功時の固定
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var u = await h.SeedUser("reauth", 2); var (c, _) = await h.Login(u);
    var target = Harness.NewAddress("reauth");
    var b = await Begin(c, target);
    Check((await c.Post(Base + "confirm", new { token = "anything" })).Code == 400, "再認証前のconfirmは不可");
    Check((await c.Post(Base + "resend", new { id = b.Id })).Code == 400, "再認証前のresendは不可");
    Check((await c.Post(Base + "reauth", new { id = b.Id, credential = "{}" })).Code == 400, "challengeの無いcredentialは拒否");
    Check(h.Mail.All.Length == 0, "拒否した操作はメールを送らない");

    h.Reauth.WrongUser = true;
    Check((await c.Post(Base + "reauth", new { id = b.Id, credential = Cred.Assertion(b.Options, u.Key(1)) })).Code == 400, "別人のassertionは拒否");
    h.Reauth.WrongUser = false;
    var r1 = await Op(h, u.Id);
    Check(r1.Status == "Cancelled" && r1.ChallengeHash is null && r1.TargetEmailHash is null && r1.ProtectedTargetEmail == "", "検証に失敗した手続きは取り消す（変更先・challengeも消す）");
    Check((await c.Post(Base + "reauth", new { id = b.Id, credential = Cred.Assertion(b.Options, u.Key(1)) })).Code == 400, "取り消された手続きへは再認証できない");
    Check(JsonSerializer.Deserialize<long[]>((await h.Db(d => d.EmailChangeRateStates.AsNoTracking().SingleAsync(r => r.UserId == u.Id))).PasskeyFailures)!.Length == 1, "失敗はユーザー別のPasskeyFailuresに記録");

    var b2 = await Begin(c, target);
    h.Reauth.NotUserVerified = true;
    Check((await c.Post(Base + "reauth", new { id = b2.Id, credential = Cred.Assertion(b2.Options, u.Key(1)) })).Code == 400, "UVが無いassertionは拒否");
    h.Reauth.NotUserVerified = false;
    var b3 = await Begin(c, target);
    h.Reauth.Reject = true;
    Check((await c.Post(Base + "reauth", new { id = b3.Id, credential = Cred.Assertion(b3.Options, u.Key(1)) })).Code == 400, "検証失敗は拒否");
    h.Reauth.Reject = false;
    var b4 = await Begin(c, target);
    h.Reauth.ThrowInvalid = true;
    Check((await c.Post(Base + "reauth", new { id = b4.Id, credential = Cred.Assertion(b4.Options, u.Key(1)) })).Code == 400, "標準基盤が例外を返しても400（500にしない）");
    h.Reauth.ThrowInvalid = false;
    Check(h.Mail.All.Length == 0, "再認証に失敗した間はメールを送らない");

    // 別のchallenge（他の手続きのoptions）では通らない。
    var other = await h.SeedUser("reauth-other", 1); var (co, _) = await h.Login(other);
    var ob = await Begin(co, Harness.NewAddress("reauth-o"));
    var b5 = await Begin(c, target);
    Check((await c.Post(Base + "reauth", new { id = b5.Id, credential = Cred.Assertion(ob.Options, u.Key(1)) })).Code == 400, "他人のchallengeでは再認証できない");
    Check((await c.Post(Base + "reauth", new { id = ob.Id, credential = Cred.Assertion(ob.Options, other.Key(1)) })).Code == 400, "他人のIdでは再認証できない（セッション束縛）");
    Check((await Op(h, u.Id)).Status == "Pending", "challenge不一致では手続きを取り消さない（消費もしない）");

    // challenge期限（5分ちょうどで失効）
    var b6 = await Begin(c, target);
    h.Clock.Advance(TimeSpan.FromMinutes(5));
    Check((await c.Post(Base + "reauth", new { id = b6.Id, credential = Cred.Assertion(b6.Options, u.Key(1)) })).Code == 400, "challengeは5分で失効");
    var b7 = await Begin(c, target);
    h.Clock.Advance(TimeSpan.FromSeconds(299));
    var reauthAt = h.Clock.Unix;
    var token = await Reauth(h, c, u, b7);
    var row = await Op(h, u.Id);
    Check(token is { Length: > 20 } && row.ReauthenticatedAt == reauthAt && row.ExpiresAt == reauthAt + 900 && row.LastSentAt == reauthAt, "成功で確認期限を「今＋15分」に固定し、送信時刻を記録");
    Check(row.TokenHash == Hash("email-change-token:" + token) && row.ChallengeHash is null, "トークンは用途付きハッシュだけを保存・challengeは消費済み");
    var m = h.Mail.All[^1];
    Check(m.To == target && m.Body.Contains(h.Origin + "/#/account/email?change=" + token) && !m.Body.Contains("localhost:" + (h.Port + 1)), "確認リンクは新アドレスへ・設定済みOrigin＋#/account/email?change=");
    Check((await c.Post(Base + "reauth", new { id = b7.Id, credential = Cred.Assertion(b7.Options, u.Key(1)) })).Code == 400, "challengeは一回限り（再認証の再実行は不可）");
    var st = (await State(c)).GetProperty("change");
    Check(st.GetProperty("stage").GetString() == "email" && DateTimeOffset.Parse(st.GetProperty("expiresAt").GetString()!).ToUnixTimeSeconds() == reauthAt + 900, "stateの段階: email・期限は固定");
    Check(!(await c.Get(Base + "state")).Body.Contains(token!) && !(await c.Get(Base + "state")).Body.Contains(Sentinel), "stateにトークン・メールを出さない");
}

// ======================================================================================
// 5. confirm（成功）：原子的な更新・セッション失効・通知・無効化
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var r = await Ready(h, "confirm");
    var (c, u, id, token, target) = r;
    var before = await User(h, u.Id);
    // 進行中のパスキー追加・未消費の削除証明（旧アドレス基準）を用意する。
    var proofId = Guid.NewGuid().ToString("N");
    var addId = Guid.NewGuid().ToString();
    await h.Db(async d =>
    {
        d.PasskeyAdditions.Add(new PasskeyAddition { Id = addId, UserId = u.Id, SessionHash = Hash("s"), Email = Hash("x"), SecurityStamp = before.SecurityStamp!, EmailTokenHash = Hash("t"), CreationChallengeHash = Hash("c"), Created = h.Clock.Unix, Expires = h.Clock.Unix + 900 });
        d.PasskeyDeletionProofs.Add(new PasskeyDeletionProof { Id = proofId, UserId = u.Id, CredentialHash = Hash("cred"), SessionHash = Hash("s"), SecurityStamp = before.SecurityStamp!, ChallengeHash = Hash("ch"), CreatedAt = h.Clock.Unix, ExpiresAt = h.Clock.Unix + 300 });
        await d.SaveChangesAsync();
    });
    var mailsBefore = h.Mail.All.Length;
    var res = await Confirm(c, token);
    Check(res.Code == 200 && res.Json().TryGetProperty("message", out _), "confirmは成功");
    var after = await User(h, u.Id);
    var normalized = target.ToUpperInvariant();
    Check(after.Id == u.Id, "内部ユーザーIDは変わらない");
    Check(after.UserName == target && after.Email == target && after.NormalizedUserName == normalized && after.NormalizedEmail == normalized && after.EmailConfirmed, "UserName・Email・NormalizedXxx・EmailConfirmedが更新される");
    Check(after.SecurityStamp != before.SecurityStamp && after.ConcurrencyStamp != before.ConcurrencyStamp && after.Enabled && after.DisplayName == before.DisplayName && after.IsAdmin == before.IsAdmin, "stamp・ConcurrencyStampが更新され、他の属性は不変");
    Check(await h.Db(d => d.UserPasskeys.CountAsync(p => p.UserId == u.Id)) == 2, "パスキーは維持される");
    var op = await Op(h, u.Id);
    Check(op.Status == "Completed" && op.TokenHash is null && op.ChallengeHash is null && op.TargetEmailHash is null && op.ProtectedTargetEmail == "", "完了後はトークン・challenge・変更先・保護済みアドレスが消える");
    Check((await c.Get(Base + "state")).Code == 401, "確認した現在のセッションは失効する（ログインし直し）");
    Check(await h.Db(d => d.RevokedAuthSessions.CountAsync(x => x.UserId == u.Id)) == 1, "現在のセッションがRevokedAuthSessionsに入る");
    var (c2, _) = await h.Login(new Seed(u.Id, target, "confirm", 2));
    Check((await State(c2)).GetProperty("change").ValueKind == JsonValueKind.Null, "新しいセッションでは完了済みの手続きは出ない");
    var addRow = await h.Db(d => d.PasskeyAdditions.AsNoTracking().SingleAsync(a => a.Id == addId));
    Check(addRow.Cancelled && addRow.EmailTokenHash is null && addRow.CreationChallengeHash is null, "進行中のパスキー追加が無効になる");
    var proof = await h.Db(d => d.PasskeyDeletionProofs.AsNoTracking().SingleAsync(p => p.Id == proofId));
    Check(proof.ConsumedAt is not null && proof.ChallengeHash is null, "未消費の削除証明が消費済みになる");
    Check(h.Mail.All.Length == mailsBefore + 1, "確定後の通知は1通");
    var notice = h.Mail.All[^1];
    Check(notice.To == u.Email && !notice.Body.Contains("http") && !notice.Body.Contains("#/") && !notice.Body.Contains(target) && !notice.Body.Contains("example.invalid") && !notice.Subject.Contains(target), "通知は旧アドレスへ・リンク無し・新アドレスを書かない");
    Check(notice.MessageId == SemMessageId.For("email-change-notice", id), "通知のMessage-IDは操作Idから決まる");
    Check((await Confirm(c2, token)).Code == 400, "トークンは再使用できない");
    h.Clock.Advance(TimeSpan.FromSeconds(61)); // 送信の最短間隔
    Check((await c2.Post(Base + "begin", new { email = u.Email })).Code == 200, "旧アドレスは次の変更先として再び使える（旧行は入れ替わる）");
    // 旧アドレスでは新しい手続きもログインも成立しない。
    Check((await h.Db(d => d.Users.CountAsync(x => x.NormalizedEmail == u.Email.ToUpperInvariant() || x.NormalizedUserName == u.Email.ToUpperInvariant()))) == 0, "旧アドレスのユーザーはもう無い");
}

// ======================================================================================
// 6. 束縛：別セッション・stamp・旧アドレス変更・他人・他用途のトークンの拒否
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, u, id, token, target) = await Ready(h, "bind");
    // 別セッション（同じユーザー）
    var (c2, _) = await h.Login(u);
    Check((await State(c2)).GetProperty("change").ValueKind == JsonValueKind.Null, "別セッションにはstateに出ない");
    Check((await Confirm(c2, token)).Code == 400, "別セッションのトークン使用は拒否");
    Check((await c2.Post(Base + "cancel", new { id })).Code == 404, "別セッションからは取り消せない");
    Check((await c2.Post(Base + "resend", new { id })).Code == 400, "別セッションからは再送できない");
    Check((await User(h, u.Id)).Email == u.Email, "拒否した確認はユーザーを変えない");
    // 他人
    var o = await h.SeedUser("bind-other", 1); var (co, _) = await h.Login(o);
    Check((await Confirm(co, token)).Code == 400, "他人のトークンは使えない");
    Check((await co.Post(Base + "cancel", new { id })).Code == 404, "他人の手続きは取り消せない");
    // パスキー追加用のトークンは使えない（逆も）
    var ab = await c.Post("/api/account/passkeys/add-begin", new { });
    Check(ab.Code == 200, "パスキー追加のbegin（同じホスト）");
    var aj = ab.Json();
    var before = h.Mail.All.Length;
    var ar = await c.Post("/api/account/passkeys/add-reauth", new { id = aj.GetProperty("id").GetString(), credential = Cred.Assertion(aj.GetProperty("options").GetRawText(), u.Key(1)) });
    Check(ar.Code == 200 && h.Mail.All.Length == before + 1, "パスキー追加の確認メール");
    var passkeyToken = Regex.Match(h.Mail.All[^1].Body, @"addition=([A-Za-z0-9_\-]+)").Groups[1].Value;
    collected.Add(passkeyToken);
    Check(passkeyToken.Length > 20 && (await Confirm(c, passkeyToken)).Code == 400, "パスキー追加用トークンではメール変更を確認できない");
    Check((await c.Post("/api/account/passkeys/add-confirm", new { token })).Code == 400, "メール変更用トークンではパスキー追加を確認できない");
    Check((await c.Post("/api/account/passkeys/add-confirm", new { token = passkeyToken })).Code == 200, "パスキー追加のトークンは本来の用途では有効");
    // 失敗はユーザー別に数えられるが、正しいトークンはまだ使える
    Check((await Op(h, u.Id)).Status == "Pending", "誤りの確認で手続きは壊れない");
    // stampが変わったら（別経路でのログアウト・停止相当）使えない
    await h.Db(d => d.Users.Where(x => x.Id == u.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.SecurityStamp, Guid.NewGuid().ToString("N"))));
    { var sc = await Confirm(c, token); Check(sc.Code is 400 or 401, $"stamp変更後は確認できない（セッション失効。CSRFトークンも主体に束縛されるため400または401）{sc.Code}"); }
    Check((await User(h, u.Id)).Email == u.Email, "stamp変更後はユーザーを変えない");
}
await using (var h = await Harness.StartAsync())
{
    // stampだけが手続きとずれる（セッションのstampも同時にずらし、手続きの束縛を単独で確かめる）
    var (c, u, id, token, target) = await Ready(h, "bind-stamp");
    var newStamp = Guid.NewGuid().ToString("N");
    await h.Db(d => d.EmailChangeOperations.Where(o => o.UserId == u.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.SecurityStamp, "different")));
    Check((await State(c)).GetProperty("change").ValueKind == JsonValueKind.Null, "手続きのstampとずれたらstateに出ない");
    Check((await Confirm(c, token)).Code == 400 && (await User(h, u.Id)).Email == u.Email, "手続きのstampとずれたら確認できない");
}
await using (var h = await Harness.StartAsync())
{
    // 旧アドレスが変わった（別経路でメールが変わった）手続きは失効
    var (c, u, id, token, target) = await Ready(h, "bind-email");
    var other = Harness.NewAddress("bind-email-other");
    await h.Db(d => d.Users.Where(x => x.Id == u.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.Email, other).SetProperty(y => y.NormalizedEmail, other.ToUpperInvariant())));
    Check((await State(c)).GetProperty("change").ValueKind == JsonValueKind.Null, "旧アドレスが変わったらstateに出ない");
    Check((await Confirm(c, token)).Code == 400 && (await c.Post(Base + "resend", new { id })).Code == 400, "旧アドレスが変わったら確認・再送できない");
    Check((await User(h, u.Id)).NormalizedEmail == other.ToUpperInvariant(), "ユーザーは変更されない");
}

// ======================================================================================
// 7. 期限：確認期限15分の境界・再送で延びない・再送の旧トークン無効
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, u, id, token, target) = await Ready(h, "expiry-a");
    h.Clock.Advance(TimeSpan.FromSeconds(899));
    Check((await Confirm(c, token)).Code == 200, "期限の1秒前は確認できる");
    var (c2, u2, id2, token2, target2) = await Ready(h, "expiry-b");
    h.Clock.Advance(TimeSpan.FromSeconds(900));
    Check((await Confirm(c2, token2)).Code == 400, "期限ちょうど（15分）で確認できない");
    Check((await State(c2)).GetProperty("change").ValueKind == JsonValueKind.Null && (await User(h, u2.Id)).Email == u2.Email, "期限後はstateに出ず、ユーザーも変わらない");
}
await using (var h = await Harness.StartAsync())
{
    var (c, u, id, token, target) = await Ready(h, "resend");
    var firstExpires = (await Op(h, u.Id)).ExpiresAt;
    Check((await c.Post(Base + "resend", new { id })).Code == 429, "直後の再送は最短間隔（60秒）で429");
    h.Clock.Advance(TimeSpan.FromSeconds(60));
    var rr = await c.Post(Base + "resend", new { id }); bodies.Add(rr.Body);
    Check(rr.Code == 200 && rr.Json().GetProperty("mailAccepted").GetBoolean(), "60秒後の再送は成功");
    var token2 = RecordingMail.TokenOf(h.Mail.All[^1]); collected.Add(token2);
    Check(token2 != token && h.Mail.All[^1].To == target, "再送は新トークンを新アドレスへ");
    var row = await Op(h, u.Id);
    Check(row.ExpiresAt == firstExpires, "再送でExpiresAtは延びない");
    Check(row.TokenHash == Hash("email-change-token:" + token2) && row.LastSentAt == h.Clock.Unix, "再送は旧トークンを無効にして新トークンのハッシュを保存");
    Check((await Confirm(c, token)).Code == 400, "旧トークンは使えない");
    h.Clock.Advance(TimeSpan.FromSeconds(60));
    Check((await c.Post(Base + "resend", new { id })).Code == 200, "3回目の送信（再送2回目）は成功");
    var token3 = RecordingMail.TokenOf(h.Mail.All[^1]); collected.Add(token3);
    h.Clock.Advance(TimeSpan.FromSeconds(60));
    Check((await c.Post(Base + "resend", new { id })).Code == 429, "1時間あたり3回（初回含む）を超える再送は429");
    Check((await Op(h, u.Id)).TokenHash == Hash("email-change-token:" + token3) && h.Mail.All.Length == 3, "上限で拒否した再送はトークンもメールも変えない");
    // 作り直し・取消でも窓はリセットされない
    Check((await c.Post(Base + "cancel", new { id })).Code == 200, "取消");
    Check((await c.Post(Base + "begin", new { email = target })).Code == 429, "取消・作り直しでも送信の窓はリセットされない");
    h.Clock.Advance(TimeSpan.FromHours(1));
    Check((await c.Post(Base + "begin", new { email = target })).Code == 200, "窓が明けると再び始められる");
}

// ======================================================================================
// 8. 失敗の上限：確認トークンの誤り5回でInvalidated・窓の間は新しい試行も止まる
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, u, id, token, target) = await Ready(h, "fail");
    for (var i = 1; i <= 5; i++) Check((await Confirm(c, "wrong-token-" + i)).Code == 400, $"誤りのトークン {i}回目は400");
    var row = await Op(h, u.Id);
    Check(row.Status == "Invalidated" && row.TokenHash is null && row.TargetEmailHash is null && row.ProtectedTargetEmail == "", "5回の失敗で手続きはInvalidated（トークン・変更先も消える）");
    Check(JsonSerializer.Deserialize<long[]>((await h.Db(d => d.EmailChangeRateStates.AsNoTracking().SingleAsync(r => r.UserId == u.Id))).VerificationFailures)!.Length == 5, "失敗はVerificationFailuresに5件");
    Check((await Confirm(c, token)).Code == 429, "窓の間は正しいトークンでも止まる（総当たりの継続を防ぐ）");
    Check((await c.Post(Base + "begin", new { email = target })).Code == 429, "窓の間は新しい手続きも始められない");
    Check((await State(c)).GetProperty("change").ValueKind == JsonValueKind.Null && (await User(h, u.Id)).Email == u.Email, "stateに出ず、ユーザーも変わらない");
    h.Clock.Advance(TimeSpan.FromMinutes(15));
    Check((await c.Post(Base + "begin", new { email = target })).Code == 200, "失敗の窓（15分）が明けると再び始められる");
}
await using (var h = await Harness.StartAsync())
{
    var u = await h.SeedUser("fail-passkey", 2); var (c, _) = await h.Login(u);
    h.Reauth.Reject = true;
    for (var i = 1; i <= 5; i++)
    {
        var b = await Begin(c, Harness.NewAddress("fp"));
        Check((await c.Post(Base + "reauth", new { id = b.Id, credential = Cred.Assertion(b.Options, u.Key(1)) })).Code == 400, $"再認証の失敗 {i}回目");
    }
    Check((await c.Post(Base + "begin", new { email = Harness.NewAddress("fp") })).Code == 429, "再認証の失敗が上限に達したら、新しい手続きも止まる（作り直しでリセットされない）");
    h.Reauth.Reject = false;
    h.Clock.Advance(TimeSpan.FromMinutes(15));
    Check((await c.Post(Base + "begin", new { email = Harness.NewAddress("fp") })).Code == 200, "窓が明けると再び始められる");
}

// ======================================================================================
// 9. アカウント存在を漏らさない：使用中の新アドレスでも応答は同じ・一意制約違反で漏れない
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var existing = await h.SeedUser("exists", 1);            // 既存ユーザー（Email＝UserName）
    var byName = await h.SeedUser("byname", 1);               // UserNameだけが一致するケース
    var nameOnly = Harness.NewAddress("name-only");
    await h.Db(d => d.Users.Where(x => x.Id == byName.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.UserName, nameOnly).SetProperty(y => y.NormalizedUserName, nameOnly.ToUpperInvariant())));
    var shapes = new List<(string Label, string Begin, string Reauth, string State, bool Token, bool Accepted)>();
    foreach (var (label, target) in new[] { ("空き", Harness.NewAddress("free-x")), ("Email一致", existing.Email), ("Email大文字小文字違い", existing.Email.ToUpperInvariant()), ("UserNameだけ一致", nameOnly) })
    {
        var u = await h.SeedUser("probe-" + shapes.Count, 2); var (c, _) = await h.Login(u);
        var bResp = await c.Post(Base + "begin", new { email = target }); bodies.Add(bResp.Body);
        Check(bResp.Code == 200, $"begin（{label}）は常に200");
        var b = (bResp.Json().GetProperty("id").GetString()!, bResp.Json().GetProperty("options").GetRawText());
        var before = h.Mail.All.Length;
        var rResp = await c.Post(Base + "reauth", new { id = b.Item1, credential = Cred.Assertion(b.Item2, u.Key(1)) }); bodies.Add(rResp.Body);
        Check(h.Mail.All.Length == before + 1 && h.Mail.All[^1].To == target, $"（{label}）宛先へ1通だけ送る");
        var token = RecordingMail.TokenOf(h.Mail.All[^1]);
        var st = await c.Get(Base + "state"); bodies.Add(st.Body);
        shapes.Add((label, await Shape(bResp), await Shape(rResp), await Shape(st), token.Length > 0, rResp.Json().GetProperty("mailAccepted").GetBoolean()));
        var row = await Op(h, u.Id);
        if (label == "空き") Check(row.TokenHash is not null && token.Length > 0 && h.Mail.All[^1].Body.Contains("#/account/email?change="), "空きの宛先にはリンク付きの確認メール");
        else
        {
            Check(row.TokenHash is null && token.Length == 0 && !h.Mail.All[^1].Body.Contains("http") && h.Mail.All[^1].Body.Contains("変更できません"), $"（{label}）使用中の宛先にはリンク無しの「変更できません」通知だけ・トークン無し");
            Check((await Confirm(c, "guess-token")).Code == 400 && (await User(h, u.Id)).Email == u.Email, $"（{label}）確認はできない");
            var users = await h.Db(d => d.Users.AsNoTracking().Where(x => x.Id == existing.Id || x.Id == byName.Id).ToListAsync());
            Check(users.All(x => x.Email == existing.Email || x.Id == byName.Id), $"（{label}）既存ユーザーは変わらない");
        }
    }
    Check(shapes.Skip(1).All(x => x.Begin == shapes[0].Begin && x.Reauth == shapes[0].Reauth && x.State == shapes[0].State && x.Accepted == shapes[0].Accepted),
        "使用中でも空きでも、begin・reauth・stateの応答の形（HTTP・項目・段階・mailAccepted）が同じ: " + string.Join(" / ", shapes.Select(x => x.Reauth)));
    // 配送失敗でもmailAcceptedの扱いは同じ（偽らない）
    h.Mail.Outcome = EmailSendOutcome.TransientFailure;
    var fails = new List<string>();
    foreach (var target in new[] { Harness.NewAddress("free-y"), existing.Email })
    {
        h.Clock.Advance(TimeSpan.FromMinutes(20));
        var u = await h.SeedUser("probe-f" + fails.Count, 2); var (c, _) = await h.Login(u);
        var b = await Begin(c, target);
        var rr = await c.Post(Base + "reauth", new { id = b.Id, credential = Cred.Assertion(b.Options, u.Key(1)) });
        Check(rr.Code == 200 && !rr.Json().GetProperty("mailAccepted").GetBoolean(), "配送が受理されなければmailAcceptedはfalse（偽らない）");
        fails.Add(await Shape(rr));
    }
    Check(fails[0] == fails[1], "配送失敗時も空き・使用中で応答の形が同じ");
    h.Mail.Outcome = EmailSendOutcome.Accepted;

    // 使用中の宛先でresendしても同じ形・リンク無しの通知（トークンは作らない）
    var ru = await h.SeedUser("probe-resend", 2); var (rc, _) = await h.Login(ru);
    var rb = await Begin(rc, existing.Email);
    await Reauth(h, rc, ru, rb);
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    var rs = await rc.Post(Base + "resend", new { id = rb.Id });
    Check(rs.Code == 200 && (await Op(h, ru.Id)).TokenHash is null && !h.Mail.All[^1].Body.Contains("http"), "使用中の宛先への再送もトークン無しの通知だけ");

    // 2人が同じ宛先へ変更中でも、手続きの作成・再認証は衝突しない（変更先ハッシュに本人IDを混ぜる）
    var a = await h.SeedUser("same-a", 2); var bb = await h.SeedUser("same-b", 2);
    var (ca, _) = await h.Login(a); var (cb, _) = await h.Login(bb);
    var shared = Harness.NewAddress("shared");
    var ba = await Begin(ca, shared); var bbb = await Begin(cb, shared);
    var ta = await Reauth(h, ca, a, ba); var tb = await Reauth(h, cb, bb, bbb);
    Check(ta is not null && tb is not null && ta != tb, "同じ宛先へ2人が変更中でも、双方とも空きとして扱われ一意制約違反が出ない");
    Check((await Op(h, a.Id)).TargetEmailHash != (await Op(h, bb.Id)).TargetEmailHash, "変更先ハッシュはユーザーごとに異なる（横断の一意制約から漏れない）");
}

// ======================================================================================
// 10. 同時競合：2人が同じ新アドレスへ同時にconfirm→成功は1人だけ（複数ラウンド）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    for (var round = 1; round <= 4; round++)
    {
        var shared = Harness.NewAddress("race" + round);
        var a = await Ready(h, $"race{round}a", shared); var b = await Ready(h, $"race{round}b", shared);
        var res = await Task.WhenAll(Confirm(a.C, a.Token), Confirm(b.C, b.Token));
        var wins = res.Count(r => r.Code == 200);
        Check(wins == 1 && res.Count(r => r.Code == 400) == 1, $"ラウンド{round}: 同じ新アドレスへの同時確認は成功が1人だけ（{string.Join(',', res.Select(r => r.Code))}）");
        var holders = await h.Db(d => d.Users.CountAsync(x => x.NormalizedEmail == shared.ToUpperInvariant() && x.NormalizedUserName == shared.ToUpperInvariant()));
        Check(holders == 1, $"ラウンド{round}: 新アドレスを持つユーザーは1人だけ");
        var loser = res[0].Code == 200 ? b : a; var winner = res[0].Code == 200 ? a : b;
        Check((await User(h, loser.U.Id)).Email == loser.U.Email && (await Op(h, loser.U.Id)).Status == "Pending", $"ラウンド{round}: 負けた側はユーザーも手続きも変わらない（全体を巻き戻す）");
        var loserBody = res[0].Code == 200 ? res[1].Body : res[0].Body;
        var wrong = await Confirm(loser.C, "totally-wrong-token");
        Check(loserBody == wrong.Body && (await Shape(res[0].Code == 200 ? res[1] : res[0])) == (await Shape(wrong)), $"ラウンド{round}: 負けた側の拒否は誤りトークンと理由を区別しない同一応答");
        Check((await User(h, winner.U.Id)).Email == shared, $"ラウンド{round}: 勝った側は更新済み");
    }
    // 同じトークンの同時確認も1回だけ
    var t = await Ready(h, "race-same");
    var same = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Confirm(t.C, t.Token)));
    Check(same.Count(r => r.Code == 200) == 1, $"同じトークンの同時確認は1回だけ成功（{string.Join(',', same.Select(r => r.Code))}）");
    Check(h.Mail.All.Count(m => m.To == t.U.Email && m.Subject.Contains("変更されました")) == 1, "通知も1回だけ");
}

// ======================================================================================
// 11. 確定の途中失敗は全体ロールバック・送信失敗でも確定は残る
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, u, id, token, target) = await Ready(h, "rollback");
    var before = await User(h, u.Id);
    var addId = Guid.NewGuid().ToString(); var proofId = Guid.NewGuid().ToString("N");
    await h.Db(async d =>
    {
        d.PasskeyAdditions.Add(new PasskeyAddition { Id = addId, UserId = u.Id, SessionHash = Hash("s"), Email = Hash("x"), SecurityStamp = before.SecurityStamp!, EmailTokenHash = Hash("t"), Created = h.Clock.Unix, Expires = h.Clock.Unix + 900 });
        d.PasskeyDeletionProofs.Add(new PasskeyDeletionProof { Id = proofId, UserId = u.Id, CredentialHash = Hash("cred"), SessionHash = Hash("s"), SecurityStamp = before.SecurityStamp!, ChallengeHash = Hash("ch"), CreatedAt = h.Clock.Unix, ExpiresAt = h.Clock.Unix + 300 });
        await d.SaveChangesAsync();
    });
    // 最後の手順（現在のセッションの失効）だけが失敗する状況を作る。
    await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_revoke BEFORE INSERT ON RevokedAuthSessions BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;"));
    var mails = h.Mail.All.Length;
    var res = await Confirm(c, token);
    Check(res.Code == 400 && !res.Body.Contains("synthetic"), "途中で失敗した確認は理由を区別しない拒否（500にしない）");
    var after = await User(h, u.Id); var op = await Op(h, u.Id);
    Check(after.Email == before.Email && after.UserName == before.UserName && after.NormalizedEmail == before.NormalizedEmail && after.SecurityStamp == before.SecurityStamp && after.ConcurrencyStamp == before.ConcurrencyStamp, "ユーザーは変わらない");
    Check(op.Status == "Pending" && op.TokenHash == Hash("email-change-token:" + token) && op.ProtectedTargetEmail.Length > 0 && op.TargetEmailHash is not null, "手続きの完了印も巻き戻る（トークンはそのまま）");
    Check(!(await h.Db(d => d.PasskeyAdditions.AsNoTracking().SingleAsync(a => a.Id == addId))).Cancelled && (await h.Db(d => d.PasskeyDeletionProofs.AsNoTracking().SingleAsync(p => p.Id == proofId))).ConsumedAt is null, "パスキー追加・削除証明の無効化も巻き戻る");
    Check(await h.Db(d => d.RevokedAuthSessions.CountAsync()) == 0 && (await c.Get(Base + "state")).Code == 200 && h.Mail.All.Length == mails, "セッションは失効せず、通知も送らない");
    await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_revoke"));
    // 配送が失敗しても確定は取り消さない
    h.Mail.Throw = true;
    var ok = await Confirm(c, token);
    Check(ok.Code == 200 && (await User(h, u.Id)).Email == target, "巻き戻した後の同じトークンで確定でき、通知の送信が例外でも確定は残る");
    h.Mail.Throw = false;
    // ユーザー更新の段階で失敗しても全体を巻き戻す
    var r2 = await Ready(h, "rollback2");
    await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_user BEFORE UPDATE OF NormalizedEmail ON AspNetUsers BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;"));
    Check((await Confirm(r2.C, r2.Token)).Code == 400 && (await Op(h, r2.U.Id)).Status == "Pending" && (await User(h, r2.U.Id)).Email == r2.U.Email, "ユーザー更新の失敗でも手続きの完了印を含めて巻き戻る");
    await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_user"));
    Check((await Confirm(r2.C, r2.Token)).Code == 200, "巻き戻した手続きは再度確定できる");
}
await using (var h = await Harness.StartAsync())
{
    // 確認までの間に新アドレスが他ユーザーに使われたら確定しない（全体拒否）
    var (c, u, id, token, target) = await Ready(h, "late-use");
    await h.Db(async d => { d.Users.Add(new ApplicationUser { Id = Guid.NewGuid().ToString(), UserName = target, NormalizedUserName = target.ToUpperInvariant(), Email = "x-" + target, NormalizedEmail = ("x-" + target).ToUpperInvariant(), EmailConfirmed = true, Enabled = true, DisplayName = "後から", SecurityStamp = "s", ConcurrencyStamp = "c" }); await d.SaveChangesAsync(); });
    Check((await Confirm(c, token)).Code == 400 && (await User(h, u.Id)).Email == u.Email && (await Op(h, u.Id)).Status == "Pending", "確認時に他ユーザーが使っていれば全体拒否");
    // 送信失敗でもreauth・確認は進む
    h.Mail.Outcome = EmailSendOutcome.PermanentFailure;
    var u2 = await h.SeedUser("mailfail", 2); var (c2, _) = await h.Login(u2);
    var b = await Begin(c2, Harness.NewAddress("mailfail"));
    var rr = await c2.Post(Base + "reauth", new { id = b.Id, credential = Cred.Assertion(b.Options, u2.Key(1)) });
    Check(rr.Code == 200 && !rr.Json().GetProperty("mailAccepted").GetBoolean() && (await Op(h, u2.Id)).TokenHash is not null, "送信が受理されなくても手続きは残り、mailAcceptedはfalse");
}

// ======================================================================================
// 12. 取消
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, u, id, token, target) = await Ready(h, "cancel");
    Check((await c.Post(Base + "cancel", new { id = "no-such" })).Code == 404, "存在しないidの取消は404");
    Check((await c.Post(Base + "cancel", new { id })).Code == 200, "本人・同じセッションの取消は成功");
    var op = await Op(h, u.Id);
    Check(op.Status == "Cancelled" && op.TokenHash is null && op.TargetEmailHash is null && op.ProtectedTargetEmail == "" && op.ChallengeHash is null, "取消でトークン・変更先が消える");
    Check((await Confirm(c, token)).Code == 400 && (await c.Post(Base + "cancel", new { id })).Code == 404, "取消後はトークンも再取消も使えない");
    Check((await State(c)).GetProperty("change").ValueKind == JsonValueKind.Null, "取消後はstateに出ない");
}

// ======================================================================================
// 13. 平文・秘密がDB・応答・ログに無い
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, u, id, token, target) = await Ready(h, "secrets");
    h.Clock.Advance(TimeSpan.FromSeconds(61)); // 送信の最短間隔
    var begin2 = await c.Post(Base + "begin", new { email = target }); // 手続きの作り直し後の状態でも確認する
    var b2 = (begin2.Json().GetProperty("id").GetString()!, begin2.Json().GetProperty("options").GetRawText());
    var challenge2 = JsonDocument.Parse(b2.Item2).RootElement.GetProperty("challenge").GetString()!;
    h.Clock.Advance(TimeSpan.FromMinutes(20));
    var rr = await c.Post(Base + "reauth", new { id = b2.Item1, credential = Cred.Assertion(b2.Item2, u.Key(1)) });
    Check(rr.Code == 400, "期限切れのchallengeは拒否");
    h.Mail.Throw = true;
    var b3 = await Begin(c, target);
    var challenge3 = JsonDocument.Parse(b3.Options).RootElement.GetProperty("challenge").GetString()!;
    await Reauth(h, c, u, b3);
    h.Mail.Throw = false;
    var dump = await h.Db(async d => JsonSerializer.Serialize(await d.EmailChangeOperations.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.EmailChangeRateStates.AsNoTracking().ToListAsync()));
    var secrets = collected.Concat([challenge2, challenge3, target, target.ToUpperInvariant(), u.Email, Sentinel, "example.invalid", u.Key(1), u.Key(2)]).ToList();
    foreach (var secret in secrets) Check(!dump.Contains(secret, StringComparison.Ordinal), "DB（変更手続き・失敗/送信の記録）に平文のトークン・challenge・メール・Credential IDが無い");
    var logText = h.Logs.Text;
    foreach (var secret in secrets.Concat(["SMTP failed"])) Check(!logText.Contains(secret, StringComparison.Ordinal), "ログにトークン・challenge・宛先・Credential ID・例外本文が出ない");
    Check(logText.Contains("SEM_EMAIL_CHANGE_BOUNDARY") && logText.Contains("SEM_EMAIL_CHANGE_MAIL"), "診断と送信結果は固定語だけで記録される");
    foreach (var body in bodies) Check(!body.Contains(Sentinel) && !body.Contains("SMTP failed") && collected.All(t => !body.Contains(t)), "応答にトークン・宛先・例外本文が出ない");
    var errs = new[] { await c.Post(Base + "confirm", new { token = "x" }), await c.Post(Base + "begin", new { email = u.Email }), await c.Post(Base + "reauth", new { id = "x", credential = "{}" }), await c.Post(Base + "cancel", new { id = "x" }) };
    foreach (var e in errs) Check(e.Code >= 400 && !e.Body.Contains(Sentinel) && !e.Body.Contains("cred-") && collected.All(t => !e.Body.Contains(t)), "失敗応答に秘密を含めない");
    var okState = await c.Get(Base + "state");
    Check(!okState.Body.Contains(Sentinel) && !okState.Body.Contains(u.Id) && collected.All(t => !okState.Body.Contains(t)), "stateにメール・ユーザーID・トークンを出さない");
    // 完了後は保護済みアドレスも空
    var live = await Ready(h, "secrets2");
    await Confirm(live.C, live.Token);
    var done = await Op(h, live.U.Id);
    Check(done.ProtectedTargetEmail == "" && done.TargetEmailHash is null && done.TokenHash is null, "完了後はDBに変更先の痕跡が無い");
    Check(!JsonSerializer.Serialize(await h.Db(d => d.EmailChangeOperations.AsNoTracking().Where(o => o.UserId == live.U.Id).ToListAsync())).Contains(live.Target, StringComparison.OrdinalIgnoreCase), "完了後の手続き行に新アドレスの平文が無い");
    Check(h.Mail.All.Where(m => m.Body.Contains("change=")).All(m => m.To == Harness.NewAddress("secrets") || m.To == Harness.NewAddress("secrets2")), "確認メールは変更先のアドレスだけへ");
}

// ======================================================================================
// 14. レート制限：IP別（ポリシー）とユーザー別（認証後）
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
    Check(codes.Take(3).All(x => x == 401) && codes.Skip(3).All(x => x == 429), $"IP別の上限（sem-account-email）を超えると429（{string.Join(',', codes)}）");
}

Console.WriteLine($"メールアドレス変更（API）: {checks}検査成功。合成データ・一時SQLite・loopbackのみ。");
Console.WriteLine("注意: パスキーの暗号検証（署名・challenge・Origin・RP）は固定結果の差し替え境界で代替した。標準Identityを呼ぶ実装が既定であることだけを検査している。実暗号検証は後続PR②のブラウザー検査（CDP仮想認証器）で確認する。");
