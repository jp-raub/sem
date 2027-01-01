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

// 管理者が始めるパスキー復旧（WP05 PR①）の合成検査。実DB・実鍵・実メール・実個人情報には触れない（example.invalid・一時SQLite・loopback）。
// 注意: パスキーの暗号検証（署名・challenge・Origin・RP）はここでは固定結果の差し替え境界（IPasskeyReauthentication）で代替する。
//       標準Identityを呼ぶ実装が既定であることだけを検査し、実暗号検証は後続の仮想認証器（CDP）のブラウザー検査で確認する。
int checks = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception("検査失敗: " + label); checks++; }
var collected = new List<string>(); // 応答・DB・ログへ出てはいけない秘密（トークン・challenge）
var bodies = new List<string>();     // 観測した応答本文

// ---- 0. 既定は標準Identity・サービス登録・暫定値 ----
{
    var services = new ServiceCollection().AddLogging().AddSemNativeAuthentication(new AuthenticationSettings("https://x.example.invalid", Path.Combine(Path.GetTempPath(), "sem-passkey-recovery-di-" + Guid.NewGuid().ToString("N"))));
    var r = services.Single(x => x.ServiceType == typeof(IPasskeyReauthentication));
    Check(r.ImplementationType == typeof(IdentityPasskeyReauthentication) && r.Lifetime == ServiceLifetime.Scoped, "DIの既定のassertion検証は標準Identityを呼ぶ実装");
    var asm = typeof(IdentityPasskeyReauthentication).Assembly;
    Check(asm.GetTypes().All(t => t.IsInterface || !typeof(IPasskeyReauthentication).IsAssignableFrom(t) || t == typeof(IdentityPasskeyReauthentication)), "製品assemblyに検査用の固定assertion実装を含めない");
    Check(services.Any(x => x.ServiceType == typeof(PasskeyRecoveryService) && x.Lifetime == ServiceLifetime.Scoped), "サービス登録");
    var o = new PasskeyRecoveryOptions();
    Check(o.ChallengeLifetime == TimeSpan.FromMinutes(5) && o.RecoveryLifetime == TimeSpan.FromMinutes(15) && o.MaxFailures == 5 && o.FailureWindow == TimeSpan.FromMinutes(15) &&
          o.MaxSends == 3 && o.SendWindow == TimeSpan.FromHours(1) && o.SendInterval == TimeSpan.FromSeconds(60), "暫定値: challenge5分・復旧リンク15分・失敗5回/15分・送信3回/時・間隔60秒");
    var tokenHash = AuthenticationSession.Hash(PasskeyRecoveryService.TokenPurpose + "x");
    Check(new[] { EmailChangeService.TokenPurpose, AccountPasskeyService.EmailTokenPurpose, JoinService.EmailPurpose, JoinService.EnrollmentPurpose }
        .All(p => AuthenticationSession.Hash(p + "x") != tokenHash), "トークンの用途接頭辞は他フローと分離");
}

// ---- 共通の流れ ----
string Reason(string s = "合成の復旧理由") => s;
async Task<(string Id, string Options)> Begin(Client c, string targetId, string reason, int expect = 200)
{
    var r = await c.Post(Base + "begin", new { targetId, reason });
    Check(r.Code == expect, $"begin {r.Code} {r.Body}");
    bodies.Add(r.Body);
    if (expect != 200) return ("", "");
    var j = r.Json();
    return (j.GetProperty("challengeId").GetString()!, j.GetProperty("options").GetRawText());
}
Task<Resp> StartRaw(Client c, string challengeId, string targetId, string reason, string credential) =>
    c.Post(Base + "start", new { challengeId, targetId, reason, credential, confirm = true });
// begin→start。成功なら復旧リンクのトークンを集める。
async Task<Resp> BeginStart(Client c, Seed admin, string targetId, string reason, int key = 1)
{
    var b = await Begin(c, targetId, reason);
    var r = await StartRaw(c, b.Id, targetId, reason, Cred.Assertion(b.Options, admin.Key(key)));
    bodies.Add(r.Body);
    return r;
}
async Task<(Client C, Seed A)> Admin(Harness h, string tag) { var a = await h.SeedUser(tag, 2, admin: true); var (c, _) = await h.Login(a); return (c, a); }
var tokensSeen = new List<string>();
string LastToken(Harness h) { var t = RecordingMail.TokenOf(h.Mail.All[^1]); collected.Add(t); tokensSeen.Add(t); return t; }
Task<PasskeyRecoveryOperation> Op(Harness h, string userId) => h.Db(d => d.PasskeyRecoveryOperations.AsNoTracking().SingleAsync(o => o.UserId == userId));
Task<ApplicationUser> User(Harness h, string userId) => h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == userId));
Task<int> KeyCount(Harness h, string userId) => h.Db(d => d.UserPasskeys.CountAsync(p => p.UserId == userId));
async Task Prep(Harness h, Seed t)
{
    var now = h.Clock.Unix;
    await h.Db(async d =>
    {
        d.UserProfiles.Add(new UserProfile { UserId = t.Id, Reading = "ごうせい", CallName = "合成さん", RowVersion = 1 });
        d.PasskeyAdditions.Add(new PasskeyAddition { UserId = t.Id, SessionHash = new string('A', 64), Email = new string('B', 64), SecurityStamp = "s", EmailTokenHash = Hash("add:" + t.Id), CreationChallengeHash = new string('D', 64), Created = now, Expires = now + 900 });
        d.PasskeyDeletionProofs.Add(new PasskeyDeletionProof { UserId = t.Id, CredentialHash = new string('E', 64), SessionHash = new string('A', 64), SecurityStamp = "s", ChallengeHash = new string('F', 64), CreatedAt = now, ExpiresAt = now + 300 });
        d.EmailChangeOperations.Add(new EmailChangeOperation { UserId = t.Id, OriginalEmailHash = new string('1', 64), TargetEmailHash = Hash("ec:" + t.Id), ProtectedTargetEmail = "protected-synthetic", SecurityStamp = "s", SessionHash = new string('A', 64), ChallengeHash = new string('3', 64), TokenHash = new string('4', 64), CreatedAt = now, ExpiresAt = now + 900, Status = "Pending" });
        d.PushDevices.Add(new PushDevice { UserId = t.Id, Endpoint = "https://push.example.invalid/" + t.Tag, P256dh = "p", Auth = "a" });
        await d.SaveChangesAsync();
    });
}
// 対象の状態の要約。拒否・巻き戻しで変わらないことの比較に使う。
async Task<string> Snapshot(Harness h, string userId) => await h.Db(async d =>
{
    var u = await d.Users.AsNoTracking().SingleAsync(x => x.Id == userId);
    return string.Join("|", u.Enabled, u.EmailConfirmed, u.SecurityStamp, u.ConcurrencyStamp, u.IsAdmin,
        await d.UserPasskeys.CountAsync(p => p.UserId == userId),
        await d.PasskeyAdditions.CountAsync(a => a.UserId == userId && !a.Cancelled && a.CompletedAt == null),
        await d.PasskeyDeletionProofs.CountAsync(p => p.UserId == userId && p.ConsumedAt == null),
        await d.EmailChangeOperations.CountAsync(o => o.UserId == userId && o.Status == "Pending"),
        await d.PushDevices.CountAsync(p => p.UserId == userId),
        await d.PasskeyRecoveryOperations.CountAsync(o => o.UserId == userId),
        await d.PasskeyRecoveryAudits.CountAsync(a => a.TargetUserId == userId));
});

// ======================================================================================
// 1. 認証の境界：通常セッションの全体管理者だけ
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (ac, admin) = await Admin(h, "auth-admin");
    var target = await h.SeedUser("auth-target", 2);
    var anon = h.NewClient();
    Check((await anon.Get(Base + "state")).Code == 401, "未認証のstateは401");
    Check((await anon.Post(Base + "begin", new { targetId = target.Id, reason = Reason() })).Code == 401, "未認証のbeginは401");
    Check((await anon.Post(Base + "start", new { challengeId = "x", targetId = target.Id, reason = Reason(), credential = "{}", confirm = true })).Code == 401, "未認証のstartは401");
    Check((await anon.Post(Base + "cancel", new { operationId = "x" })).Code == 401 && (await anon.Post(Base + "resend-begin", new { operationId = "x" })).Code == 401, "未認証のcancel・resend-beginは401");
    var enr = h.NewClient();
    Check((await enr.Get($"/test/enrollment-cookie/{admin.Id}")).Code == 200 && enr.HasCookie("__Host-SEM-Enrollment"), "登録用Cookieを付与（検査用）");
    Check((await enr.Get(Base + "state")).Code == 401 && (await enr.Post(Base + "begin", new { targetId = target.Id, reason = Reason() })).Code == 401, "管理者の登録用Cookieでは復旧を始められない（限定セッションは対象外）");

    // 一般ユーザー・イベント限定管理者（IsAdminでない）は呼べない
    var plain = await h.SeedUser("auth-plain", 2); var (pc, _) = await h.Login(plain);
    Check((await pc.Get(Base + "state")).Code == 403 && (await pc.Post(Base + "begin", new { targetId = target.Id, reason = Reason() })).Code == 403, "全体管理者でない利用者（一般・イベント限定管理者を含む）は403");
    Check((await pc.Post(Base + "resend-begin", new { operationId = "x" })).Code == 403 && (await pc.Post(Base + "cancel", new { operationId = "x" })).Code == 403 &&
          (await pc.Post(Base + "start", new { challengeId = "x", targetId = target.Id, reason = Reason(), credential = "{\"a\":1}", confirm = true })).Code == 403, "一般ユーザーはresend-begin・cancel・startも403");
    // ログイン後に管理者でなくなった場合も、毎回DBで確認して403
    var demoted = await h.SeedUser("auth-demoted", 2, admin: true); var (dc, _) = await h.Login(demoted);
    Check((await dc.Get(Base + "state")).Code == 200, "全体管理者はstateを読める");
    await h.Db(d => d.Users.Where(x => x.Id == demoted.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.IsAdmin, false)));
    Check((await dc.Get(Base + "state")).Code == 403, "管理者の権限を外された後は403（毎回DBで確認）");

    // 失効・stamp変更・停止・メール未確認の管理者は入れない
    var (rc, rs) = await h.Login(admin);
    await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Hash(rs), UserId = admin.Id, RevokedAt = DateTimeOffset.UtcNow.ToString("O") }); await d.SaveChangesAsync(); });
    Check((await rc.Get(Base + "state")).Code == 401, "失効したセッションでは401");
    var (sc, _) = await h.Login(admin);
    Check((await sc.Get(Base + "state")).Code == 200, "別セッションは有効");
    await h.Db(d => d.Users.Where(x => x.Id == admin.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.SecurityStamp, Guid.NewGuid().ToString("N"))));
    Check((await sc.Get(Base + "state")).Code == 401 && (await ac.Get(Base + "state")).Code == 401, "SecurityStamp変更後は入れない");
    var off = await h.SeedUser("auth-off", 1, admin: true); var (oc, _) = await h.Login(off);
    await h.Db(d => d.Users.Where(x => x.Id == off.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.Enabled, false)));
    Check((await oc.Get(Base + "state")).Code == 401, "停止した管理者は入れない");
    var unc = await h.SeedUser("auth-unc", 1, admin: true); var (uc, _) = await h.Login(unc);
    await h.Db(d => d.Users.Where(x => x.Id == unc.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.EmailConfirmed, false)));
    Check((await uc.Get(Base + "state")).Code == 401, "メール未確認の管理者は入れない");
    Check(await h.Db(d => d.PasskeyRecoveryAdminChallenges.CountAsync()) == 0 && await h.Db(d => d.PasskeyRecoveryOperations.CountAsync()) == 0 && h.Mail.All.Length == 0, "拒否した操作はDBもメールも変えない");
}

// ======================================================================================
// 2. HTTP境界：POST限定・クエリ禁止・Origin・CSRF・Content-Type・本文上限・厳格JSON・余分な項目
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, admin) = await Admin(h, "boundary");
    var t = await h.SeedUser("boundary-t", 2);
    var ok = "{\"targetId\":\"" + t.Id + "\",\"reason\":\"合成の復旧理由\"}";
    Check((await c.Send(HttpMethod.Get, Base + "begin", sendOrigin: false, csrfHeader: false)).Code == 405, "beginのGETは405");
    Check((await c.Send(HttpMethod.Post, Base + "state", "{}")).Code == 405, "stateのPOSTは405");
    Check((await c.Send(HttpMethod.Post, Base + "begin?x=1", ok)).Code == 400 && (await c.Get(Base + "state?x=1")).Code == 400, "クエリは400");
    Check((await c.Post(Base + "nope", new { })).Code == 404, "未知の操作は404");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, origin: "https://evil.example.invalid")).Code == 403, "Origin不一致は403");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, sendOrigin: false)).Code == 403, "Origin無しは403");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, origin: h.Origin + "/")).Code == 403, "Originは完全一致");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, csrfOverride: "bogus")).Code == 400, "CSRFトークン不正は400");
    var stale = h.NewClient(); var staleToken = await stale.Csrf();
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, csrfOverride: staleToken)).Code == 400, "別の主体のCSRFトークンは拒否");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok, contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "{\"targetId\":\"" + new string('x', 5000) + "\",\"reason\":\"abc\"}")).Code == 413, "本文上限（4KiB）を超えると413");
    Check((await c.Send(HttpMethod.Post, Base + "start", "{\"credential\":\"" + new string('x', 70_000) + "\"}")).Code == 413, "startでも上限（64KiB）で413");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "{")).Code == 400 && (await c.Send(HttpMethod.Post, Base + "begin", ((char)0xFEFF).ToString() + ok)).Code == 400 && (await c.Send(HttpMethod.Post, Base + "begin", "[]")).Code == 400, "壊れたJSON・BOM・配列は400");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "{\"targetId\":\"" + t.Id + "\",\"reason\":\"合成の復旧理由\",\"extra\":\"x\"}")).Code == 400, "beginへの余分な項目は400");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "{\"targetId\":\"a\",\"targetId\":\"b\",\"reason\":\"abc\"}")).Code == 400, "重複項目は400");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "{\"targetId\":1,\"reason\":\"abc\"}")).Code == 400 && (await c.Send(HttpMethod.Post, Base + "begin", "{\"targetId\":\"\",\"reason\":\"abc\"}")).Code == 400 &&
          (await c.Send(HttpMethod.Post, Base + "begin", "{\"targetId\":\"a\"}")).Code == 400, "文字列以外・空・欠落は400");
    Check((await c.Send(HttpMethod.Post, Base + "begin", "{\"targetId\":\"a\",\"reason\":\"ab\\nc\"}")).Code == 400, "制御文字入りの理由は400");
    string StartBody(string confirm) => "{\"challengeId\":\"a\",\"targetId\":\"a\",\"reason\":\"abc\",\"credential\":\"{}\"" + confirm + "}";
    Check((await c.Send(HttpMethod.Post, Base + "start", StartBody(""))).Code == 400, "startはconfirm無しなら400");
    Check((await c.Send(HttpMethod.Post, Base + "start", StartBody(",\"confirm\":false"))).Code == 400 && (await c.Send(HttpMethod.Post, Base + "start", StartBody(",\"confirm\":\"true\""))).Code == 400, "confirm:true以外（false・文字列）は400");
    Check((await c.Send(HttpMethod.Post, Base + "start", StartBody(",\"confirm\":true,\"x\":1"))).Code == 400, "startへの余分な項目は400");
    Check((await c.Send(HttpMethod.Post, Base + "cancel", "{\"operationId\":\"a\",\"x\":\"y\"}")).Code == 400 && (await c.Send(HttpMethod.Post, Base + "cancel", "{\"operationId\":\"a\",\"confirm\":true}")).Code == 400, "cancelへの余分な項目は400");
    Check(await h.Db(d => d.PasskeyRecoveryAdminChallenges.CountAsync()) == 0 && await h.Db(d => d.PasskeyRecoveryRateStates.CountAsync()) == 0, "境界で拒否した要求はDBを変えない");
    Check((await c.Send(HttpMethod.Post, Base + "begin", ok)).Code == 200, "正しい要求は通る");
}

// ======================================================================================
// 3. メール未設定は503でDB不変
// ======================================================================================
foreach (var mode in new[] { MailMode.Disabled, MailMode.Missing })
    await using (var h = await Harness.StartAsync(mail: mode))
    {
        var (c, admin) = await Admin(h, "nomail"); var t = await h.SeedUser("nomail-t", 2);
        await Prep(h, t);
        var before = await Snapshot(h, t.Id);
        Check((await c.Post(Base + "begin", new { targetId = t.Id, reason = Reason() })).Code == 503, $"メール送信が使えない配置（{mode}）ではbeginは503");
        Check((await c.Post(Base + "start", new { challengeId = "x", targetId = t.Id, reason = Reason(), credential = "{}", confirm = true })).Code == 503 &&
              (await c.Post(Base + "resend-begin", new { operationId = "x" })).Code == 503 &&
              (await c.Post(Base + "resend", new { operationId = "x", challengeId = "x", credential = "{}" })).Code == 503, $"{mode}: start・resend-begin・resendも503");
        Check(before == await Snapshot(h, t.Id) && await h.Db(d => d.PasskeyRecoveryAdminChallenges.CountAsync()) == 0 && await h.Db(d => d.PasskeyRecoveryRateStates.CountAsync()) == 0, $"{mode}: DBを変えない");
    }

// ======================================================================================
// 4. 対象の資格と理由：満たさない対象は理由を区別しない同一の拒否
// ======================================================================================
await using (var h = await Harness.StartAsync(o => o.MaxFailures = 100))
{
    var (c, admin) = await Admin(h, "elig");
    var privileged = await h.SeedUser("elig-bootstrap", 1, bootstrap: true, admin: true);
    var disabled = await h.SeedUser("elig-disabled", 1, enabled: false);
    var unconfirmed = await h.SeedUser("elig-unconfirmed", 1, emailConfirmed: false);
    var adminDisabledRecoveryRow = await h.SeedUser("elig-admindisabled", 1, enabled: false); // 管理者などが別の理由で停止した利用者
    var ineligible = new (string Id, string Label)[] { (privileged.Id, "特権アカウント（Bootstrap）"), (admin.Id, "自分自身"), (disabled.Id, "無効な利用者"),
        (unconfirmed.Id, "メール未確認の利用者"), (Guid.NewGuid().ToString(), "存在しない対象"), (adminDisabledRecoveryRow.Id, "別の理由で停止した利用者") };
    var shapes = new HashSet<string>();
    foreach (var (id, label) in ineligible)
    {
        var r = await c.Post(Base + "begin", new { targetId = id, reason = Reason() });
        shapes.Add(r.Code + "|" + r.Body);
        Check(r.Code == 400, label + "はbeginで拒否");
        var s = await c.Post(Base + "start", new { challengeId = "no-challenge", targetId = id, reason = Reason(), credential = Cred.Assertion("{\"challenge\":\"zzz\"}", "x"), confirm = true });
        Check(s.Code == 400, label + "はstartでも拒否");
    }
    Check(shapes.Count == 1, "資格を満たさない対象の拒否は、状態コードも本文も同一（理由・存在を区別しない）");
    Check(await h.Db(d => d.PasskeyRecoveryAdminChallenges.CountAsync()) == 0 && await h.Db(d => d.PasskeyRecoveryOperations.CountAsync()) == 0 && h.Mail.All.Length == 0, "拒否した対象にはchallengeも復旧行もメールも作らない");
    Check((await User(h, privileged.Id)).Enabled, "特権アカウントは変わらない");

    // 理由の長さ（trim後3〜500文字。コードポイント数）
    var t = await h.SeedUser("elig-t", 1);
    foreach (var bad in new[] { "ab", "  ab  ", "a", new string('あ', 501), new string('x', 600) })
        Check((await c.Post(Base + "begin", new { targetId = t.Id, reason = bad })).Code == 400, $"理由の長さ不正は400（{bad.Trim().Length}文字）");
    foreach (var good in new[] { "abc", "  abc  ", new string('あ', 500), "😀😀😀" })
    {
        var r = await c.Post(Base + "begin", new { targetId = t.Id, reason = good });
        Check(r.Code == 200, $"理由の長さが範囲内なら通る（{good.Trim().Length}文字）");
    }
    Check((await c.Post(Base + "begin", new { targetId = t.Id, reason = new string('あ', 501) })).Code == 400, "501文字は拒否");
}

// ======================================================================================
// 5. begin：challengeは管理者本人のキー・対象と理由に束縛・期限5分・平文なし
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, admin) = await Admin(h, "begin"); var t = await h.SeedUser("begin-t", 2);
    var b = await Begin(c, t.Id, Reason());
    var row = await h.Db(d => d.PasskeyRecoveryAdminChallenges.AsNoTracking().SingleAsync(x => x.Id == b.Id));
    var challenge = JsonDocument.Parse(b.Options).RootElement.GetProperty("challenge").GetString()!;
    collected.Add(challenge);
    Check(row.AdminId == admin.Id && row.TargetUserId == t.Id && row.UsedAt is null && row.ExpiresAt - row.CreatedAt == 300, "challengeは管理者・対象へ束縛、未使用、期限5分");
    Check(row.SessionHash.Length == 64 && row.ContextHash == Hash(PasskeyRecoveryService.ContextPurpose + "start\n" + t.Id + "\n" + Reason()) &&
          row.ChallengeHash == Hash(PasskeyRecoveryService.ChallengePurpose + challenge), "セッション・コンテキスト（対象と理由）・challengeは用途付きハッシュ");
    var allowed = JsonDocument.Parse(b.Options).RootElement.GetProperty("allowCredentials").EnumerateArray().Select(x => x.GetProperty("id").GetString()).OrderBy(x => x).ToArray();
    Check(allowed.SequenceEqual((await h.KeyCredentialIds(admin.Id)).OrderBy(x => x)) && !allowed.Intersect(await h.KeyCredentialIds(t.Id)).Any(), "assertion optionsは管理者本人のキーだけを許可し、対象のキーを含めない");
    Check(JsonDocument.Parse(b.Options).RootElement.GetProperty("userVerification").GetString() == "required", "UV必須");
    var b2 = await Begin(c, t.Id, Reason());
    Check(await h.Db(d => d.PasskeyRecoveryAdminChallenges.CountAsync(x => x.AdminId == admin.Id && x.TargetUserId == t.Id)) == 1 && b2.Id != b.Id, "同じ管理者・対象・セッションの未使用challengeは最新の1件だけ");
    var old = await StartRaw(c, b.Id, t.Id, Reason(), Cred.Assertion(b.Options, admin.Key(1)));
    Check(old.Code == 400 && await KeyCount(h, t.Id) == 2, "置き換えられた旧challengeでは開始できない");
    Check(await h.Db(d => d.PasskeyRecoveryOperations.CountAsync()) == 0 && h.Mail.All.Length == 0, "beginは対象に何もしない");
}

// ======================================================================================
// 6. 管理者の再認証：assertionなし・別の管理者・UVなしでは開始できない。失敗は管理者別に数えて止める
// ======================================================================================
await using (var h = await Harness.StartAsync(o => o.MaxFailures = 5))
{
    var (c, admin) = await Admin(h, "proof"); var (_, other) = await Admin(h, "proof-other");
    var t = await h.SeedUser("proof-t", 2); await Prep(h, t);
    var before = await Snapshot(h, t.Id);
    async Task<int> TryStart(Action? tweak, string? credential = null)
    {
        var b = await Begin(c, t.Id, Reason());
        tweak?.Invoke();
        try { var r = await StartRaw(c, b.Id, t.Id, Reason(), credential ?? Cred.Assertion(b.Options, admin.Key(1))); bodies.Add(r.Body); return r.Code; }
        finally { h.Reauth.Reject = false; h.Reauth.NotUserVerified = false; h.Reauth.WrongUser = false; h.Reauth.AssertAs = null; h.Reauth.ThrowInvalid = false; }
    }
    Check(await TryStart(null, "{\"x\":1}") == 400, "assertionでないcredential（challenge無し）では開始できない");
    h.Clock.Advance(TimeSpan.FromSeconds(1));
    Check(await TryStart(() => h.Reauth.Reject = true) == 400, "検証に失敗したassertionでは開始できない");
    Check(await TryStart(() => h.Reauth.AssertAs = other.Id) == 400, "別の管理者のキーでは開始できない");
    Check(await TryStart(() => h.Reauth.NotUserVerified = true) == 400, "UVなしでは開始できない");
    Check(await TryStart(() => h.Reauth.WrongUser = true) == 400, "別の利用者として検証されたassertionでは開始できない");
    Check(before == await Snapshot(h, t.Id) && h.Mail.All.Length == 0 && await h.Db(d => d.PasskeyRecoveryOperations.CountAsync()) == 0 && await h.Db(d => d.PasskeyRecoveryAudits.CountAsync()) == 0, "失敗した再認証は対象を一切変えない");
    var failures = await h.Db(d => d.PasskeyRecoveryRateStates.AsNoTracking().SingleAsync(r => r.UserId == admin.Id && r.Purpose == "AdminProof"));
    Check(JsonSerializer.Deserialize<long[]>(failures.ProofFailures)!.Length == 4, "失敗は管理者別に数える（対象の送信回数とは別）");
    Check(await TryStart(() => h.Reauth.ThrowInvalid = true) == 400, "検証が例外でも理由を区別しない拒否（500にしない）");
    // 上限到達で管理者の復旧操作を止める
    Check((await c.Post(Base + "begin", new { targetId = t.Id, reason = Reason() })).Code == 429, "失敗の上限でbeginも429");
    Check(before == await Snapshot(h, t.Id), "上限後も対象は変わらない");
    var (oc, _) = await h.Login(other);
    Check((await oc.Post(Base + "begin", new { targetId = t.Id, reason = Reason() })).Code == 200, "上限は別の管理者へ波及しない");
    h.Clock.Advance(TimeSpan.FromMinutes(16));
    Check((await c.Post(Base + "begin", new { targetId = t.Id, reason = Reason() })).Code == 200, "窓が明けると再び使える");
}

// ======================================================================================
// 7. challengeの再使用・期限切れ・コンテキストの取り違え
// ======================================================================================
await using (var h = await Harness.StartAsync(o => o.MaxFailures = 50))
{
    var (c, admin) = await Admin(h, "ctx"); var (c2, admin2) = await Admin(h, "ctx-2");
    var t = await h.SeedUser("ctx-t", 2); var t2 = await h.SeedUser("ctx-t2", 2);
    var before = await Snapshot(h, t.Id);
    var b = await Begin(c, t.Id, "理由その一");
    var cred = Cred.Assertion(b.Options, admin.Key(1));
    Check((await StartRaw(c, b.Id, t.Id, "理由その二", cred)).Code == 400, "理由の取り違えは拒否");
    // 取り違えで失敗しても、正しい組み合わせのchallengeは消費されない
    Check(before == await Snapshot(h, t.Id), "取り違えは対象を変えない");
    Check((await StartRaw(c, b.Id, t2.Id, "理由その一", cred)).Code == 400, "対象の取り違えは拒否");
    Check((await StartRaw(c2, b.Id, t.Id, "理由その一", cred)).Code == 400, "別の管理者は他人のchallengeを使えない");
    Check((await StartRaw(c, "no-such-challenge", t.Id, "理由その一", cred)).Code == 400, "存在しないchallenge Idは拒否");
    var ok = await StartRaw(c, b.Id, t.Id, "理由その一", cred);
    Check(ok.Code == 200, "正しい組み合わせなら開始できる");
    Check((await StartRaw(c, b.Id, t.Id, "理由その一", cred)).Code == 400, "challengeの再使用は拒否");
    // 期限切れ（5分）
    var b3 = await Begin(c, t2.Id, Reason());
    h.Clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
    Check((await StartRaw(c, b3.Id, t2.Id, Reason(), Cred.Assertion(b3.Options, admin.Key(1)))).Code == 400, "期限切れのchallengeは拒否");
    Check(await KeyCount(h, t2.Id) == 2, "期限切れでは対象のキーを消さない");
    // begin後に対象が資格を失った（特権アカウント化・停止）場合、startは同じ拒否で、対象のキーを消さない
    var t5 = await h.SeedUser("ctx-t5", 2); var t6 = await h.SeedUser("ctx-t6", 2);
    var b5 = await Begin(c, t5.Id, Reason()); var b6 = await Begin(c, t6.Id, Reason());
    await h.Db(d => d.Users.Where(x => x.Id == t5.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.Bootstrap, true)));
    await h.Db(d => d.Users.Where(x => x.Id == t6.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.Enabled, false)));
    Check((await StartRaw(c, b5.Id, t5.Id, Reason(), Cred.Assertion(b5.Options, admin.Key(1)))).Code == 400 && (await StartRaw(c, b6.Id, t6.Id, Reason(), Cred.Assertion(b6.Options, admin.Key(1)))).Code == 400 &&
          await KeyCount(h, t5.Id) == 2 && await KeyCount(h, t6.Id) == 2 && await h.Db(d => d.PasskeyRecoveryOperations.CountAsync(o => o.UserId == t5.Id || o.UserId == t6.Id)) == 0, "begin後に資格を失った対象（特権化・停止）はstartで拒否され、何も変わらない");
    var b4 = await Begin(c, t2.Id, Reason());
    // 別のセッション（同じ管理者の別端末）でも使えない
    var (c3, _) = await h.Login(admin);
    Check((await StartRaw(c3, b4.Id, t2.Id, Reason(), Cred.Assertion(b4.Options, admin.Key(1)))).Code == 400, "challengeは発行したセッションへ束縛される");
}

// ======================================================================================
// 8. 開始で全てが失効する（旧キー・旧セッション・stamp・他フロー・Push）。ID・役割・業務データは保持
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (ac, admin) = await Admin(h, "full");
    var t = await h.SeedUser("full-t", 3, admin: true); // 役割（IsAdmin）の保持も確認するため全体管理者の対象
    await Prep(h, t);
    var (tc, _) = await h.Login(t);
    Check((await tc.Get("/test/business")).Code == 200 && (await tc.Get("/api/account/passkeys/state")).Code == 200 && (await tc.Get("/api/account/email/state")).Code == 200, "開始前は対象の旧セッションで通常APIに入れる");
    var userBefore = await User(h, t.Id);
    var reason = "  合成の復旧理由  ";
    var r = await BeginStart(ac, admin, t.Id, reason);
    Check(r.Code == 200, $"開始できる {r.Code} {r.Body}");
    var j = r.Json();
    Check(j.GetProperty("mailAccepted").GetBoolean() && j.GetProperty("operation").GetProperty("status").GetString() == "Pending" && !j.GetProperty("operation").GetProperty("emailConfirmed").GetBoolean(), "応答は状態と送信の受理だけ");
    var after = await User(h, t.Id); var op = await Op(h, t.Id);
    Check(!after.Enabled && after.EmailConfirmed && after.SecurityStamp != userBefore.SecurityStamp && after.ConcurrencyStamp != userBefore.ConcurrencyStamp, "Enabled=0・EmailConfirmed=1のまま・stamp更新");
    Check(after.Id == userBefore.Id && after.IsAdmin && !after.Bootstrap && after.DisplayName == userBefore.DisplayName && after.Email == userBefore.Email && after.NormalizedEmail == userBefore.NormalizedEmail && after.UserName == userBefore.UserName, "ID・役割・表示名・保存済みメールは保持");
    Check(await h.Db(d => d.UserProfiles.CountAsync(p => p.UserId == t.Id && p.CallName == "合成さん" && p.Reading == "ごうせい")) == 1, "業務データ（プロフィール）は保持");
    Check(await KeyCount(h, t.Id) == 0, "旧キー（AspNetUserPasskeys）が空");
    Check((await tc.Get("/test/business")).Code == 401 && (await tc.Get("/api/account/passkeys/state")).Code == 401 && (await tc.Get("/api/account/email/state")).Code == 401, "旧セッションのCookieは通常API・パスキー・メール変更のどれにも入れない（401）");
    Check(await h.Db(d => d.PasskeyAdditions.AnyAsync(a => a.UserId == t.Id && !a.Cancelled)) == false &&
          await h.Db(d => d.PasskeyAdditions.AllAsync(a => a.UserId != t.Id || a.EmailTokenHash == null && a.CreationChallengeHash == null)), "進行中のPasskeyAdditionsは取消・トークン消去");
    var proof = await h.Db(d => d.PasskeyDeletionProofs.AsNoTracking().SingleAsync(p => p.UserId == t.Id));
    Check(proof.ConsumedAt == h.Clock.Unix && proof.ChallengeHash is null, "PasskeyDeletionProofsは消費済み");
    var ec = await h.Db(d => d.EmailChangeOperations.AsNoTracking().SingleAsync(o => o.UserId == t.Id));
    Check(ec.Status == "Invalidated" && ec.TokenHash is null && ec.ChallengeHash is null && ec.TargetEmailHash is null && ec.ProtectedTargetEmail == "", "EmailChangeのPendingはInvalidated・保護済みアドレスとトークンを消去");
    Check(await h.Db(d => d.PushDevices.CountAsync(p => p.UserId == t.Id)) == 0, "PushDevicesは削除");
    Check(op.Status == "Pending" && op.DisabledForRecovery && op.RecoveryMode == "Administrator" && op.ActorType == "Administrator" && op.AdminId == admin.Id && op.ActorId == admin.Id && op.BackupId is null &&
          op.Reason == "合成の復旧理由" && op.SecurityStamp == after.SecurityStamp && op.ExpiresAt - op.CreatedAt == 900 && op.LastSentAt == op.CreatedAt && op.GrantHash is null && op.EmailVerifiedAt is null, "復旧行：Pending・DisabledForRecovery・管理者起点・理由trim・期限15分");
    Check(op.EmailHash == Hash("passkey-recovery-original:" + userBefore.NormalizedEmail), "EmailHashは用途付きハッシュ");
    // メール：保存済みアドレスへ1通。リンクは設定済みOrigin。トークンはハッシュで保存
    Check(h.Mail.All.Length == 1 && h.Mail.All[0].To == t.Email, "復旧リンクは保存済みアドレスだけへ1通");
    var token = LastToken(h); var mail = h.Mail.All[0];
    Check(mail.Body.Contains(h.Origin + "/#/account/recovery?token=" + token) && token.Length >= 40, "リンクは設定済みOriginから作る");
    Check(op.TokenHash == Hash("passkey-recovery-email:" + token), "TokenHashは用途付きハッシュ");
    Check(mail.MessageId == SemMessageId.For("passkey-recovery", op.Id + ":" + (op.RowVersion)) && mail.Body.Contains("復旧が開始されました") && !mail.Body.Contains(admin.Email) && !mail.Body.Contains("合成の復旧理由") && !mail.Body.Contains(admin.Id), "Message-ID・開始した事実を含み、管理者の名前・理由・IDを含めない");
    var audit = await h.Db(d => d.PasskeyRecoveryAudits.AsNoTracking().SingleAsync());
    Check(audit.Action == "RecoveryStarted" && audit.ActorType == "Administrator" && audit.AdminId == admin.Id && audit.ActorId == admin.Id && audit.BackupId is null && audit.OperationId == op.Id && audit.TargetUserId == t.Id && audit.Reason == "合成の復旧理由" && audit.At == h.Clock.Unix, "監査行（Action・操作者の区別つき）が同じトランザクションで入る");
    var startRows = await h.Db(d => d.Audits.AsNoTracking().ToListAsync());
    Check(startRows.Count == 1 && startRows[0].Action == PasskeyRecoveryService.StartedAuditAction && startRows[0].ActorId == admin.Id && startRows[0].EntityId == "recovery:" + op.Id
          && startRows[0].Detail!.Contains(t.Id) && (t.Email is null || !startRows[0].Detail!.Contains(t.Email)) && !startRows[0].Detail!.Contains("合成の復旧理由"), "開始は操作の履歴（Audits）へ1行（操作者・対象・復旧の操作ID。理由・メールは入れない）");
    Check(await h.Db(d => d.PasskeyRecoveryMails.CountAsync()) == 0, "PasskeyRecoveryMails（送信worker用）には書かない");
    var rate = await h.Db(d => d.PasskeyRecoveryRateStates.AsNoTracking().SingleAsync(x => x.UserId == t.Id && x.Purpose == "Recovery"));
    Check(JsonSerializer.Deserialize<long[]>(rate.SendTimes)!.SequenceEqual([h.Clock.Unix]), "対象ごとの送信回数が1回記録される");
    // 復旧中のアカウントは入れない
    var (nc, _) = await h.Login(t); // 検査用ログインは署名・検証を迂回するため、サーバー側の毎回確認で拒否されることを見る
    Check((await nc.Get("/test/business")).Code == 401 && (await nc.Get("/api/account/passkeys/state")).Code == 401 && (await nc.Get("/api/account/email/state")).Code == 401 &&
          (await nc.Post("/api/account/passkeys/add-begin", new { })).Code == 401 && (await nc.Post("/api/account/email/begin", new { email = Harness.NewAddress("x") })).Code == 401 && (await nc.Get(Base + "state")).Code == 401, "復旧中のアカウントは新しいセッションでも通常API・パスキー追加・メール変更・復旧APIに入れない");
    using (var scope = h.App.Services.CreateScope())
    {
        var signin = scope.ServiceProvider.GetRequiredService<SignInManager<ApplicationUser>>();
        Check(!await signin.CanSignInAsync(await User(h, t.Id)), "復旧中のアカウントはログインできない（ActiveUserConfirmation）");
        // 招待登録：同じメールでの登録開始は何も変えず、メールも送らない
        var invite = "invite-" + Guid.NewGuid().ToString("N");
        await h.Db(async d => { d.Invitations.Add(new Invitation { TokenHash = Hash(invite), OwnerId = "owner", IssuerId = "owner", Limit = 5, Created = h.Clock.Unix, Expires = h.Clock.Unix + 86400 }); await d.SaveChangesAsync(); });
        var join = scope.ServiceProvider.GetRequiredService<JoinService>();
        var mails = h.Mail.All.Length; var snap = await Snapshot(h, t.Id);
        await join.StartAsync(invite, "なりすまし", "なりすまし", t.Email, default);
        Check(h.Mail.All.Length == mails && snap == await Snapshot(h, t.Id) && await h.Db(d => d.EmailTickets.CountAsync(x => x.UserId == t.Id)) == 0, "復旧中のメールでの招待登録は何も作らず、確認メールも出さない");
    }
}

// ======================================================================================
// 9. 開始途中の失敗は全体ロールバック（トリガーで注入）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, admin) = await Admin(h, "rb"); var t = await h.SeedUser("rb-t", 2); await Prep(h, t);
    var before = await Snapshot(h, t.Id);
    var triggers = new Dictionary<string, string>
    {
        ["fail_audit"] = "CREATE TRIGGER fail_audit BEFORE INSERT ON PasskeyRecoveryAudits BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_push"] = "CREATE TRIGGER fail_push BEFORE DELETE ON PushDevices BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_keys"] = "CREATE TRIGGER fail_keys BEFORE DELETE ON AspNetUserPasskeys BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_op"] = "CREATE TRIGGER fail_op BEFORE INSERT ON PasskeyRecoveryOperations BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_rate"] = "CREATE TRIGGER fail_rate BEFORE INSERT ON PasskeyRecoveryRateStates BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;"
    };
    foreach (var name in new[] { "fail_audit", "fail_push", "fail_keys", "fail_op", "fail_rate" })
    {
        var sql = triggers[name];
        await h.Db(d => d.Database.ExecuteSqlRawAsync(sql));
        var r = await BeginStart(c, admin, t.Id, Reason());
        Check(r.Code == 400 && !r.Body.Contains("synthetic"), $"途中の失敗（{name}）は理由を区別しない拒否（500にしない）");
        Check(before == await Snapshot(h, t.Id), $"途中の失敗（{name}）で全体を巻き戻す（停止・キー・他フロー・Push・復旧行・監査）");
        Check(h.Mail.All.Length == 0 && (await User(h, t.Id)).Enabled, $"{name}: メールを送らない・対象は有効のまま");
        var drop = "DROP TRIGGER IF EXISTS " + name;
        await h.Db(d => d.Database.ExecuteSqlRawAsync(drop));
    }
    Check((await BeginStart(c, admin, t.Id, Reason())).Code == 200 && !(await User(h, t.Id)).Enabled, "巻き戻した後は新しいchallengeで開始できる");
}

// ======================================================================================
// 10. 同時開始（複数ラウンド）：成功は1件だけ
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    for (var round = 1; round <= 6; round++)
    {
        var t = await h.SeedUser("race-t" + round, 2); await Prep(h, t);
        var admins = new List<(Client C, Seed A)>();
        for (var i = 0; i < 3; i++) admins.Add(await Admin(h, $"race-a{round}-{i}"));
        var prepared = new List<(Client C, string Id, string Options, Seed A)>();
        foreach (var (c, a) in admins) { var b = await Begin(c, t.Id, Reason()); prepared.Add((c, b.Id, b.Options, a)); }
        var mailsBefore = h.Mail.All.Length;
        var results = await Task.WhenAll(prepared.Select(p => StartRaw(p.C, p.Id, t.Id, Reason(), Cred.Assertion(p.Options, p.A.Key(1)))));
        var okCount = results.Count(r => r.Code == 200);
        Check(okCount == 1 && results.Count(r => r.Code == 400) == 2, $"同時開始（ラウンド{round}）の成功は1件だけ: {string.Join(",", results.Select(r => r.Code))}");
        Check(await h.Db(d => d.PasskeyRecoveryOperations.CountAsync(o => o.UserId == t.Id)) == 1 && await h.Db(d => d.PasskeyRecoveryAudits.CountAsync(a => a.TargetUserId == t.Id)) == 1 &&
              h.Mail.All.Length == mailsBefore + 1 && !(await User(h, t.Id)).Enabled && await KeyCount(h, t.Id) == 0, $"ラウンド{round}: 復旧行・監査・メールは1件だけ");
        foreach (var r in results) bodies.Add(r.Body);
    }
    // 同じ管理者が二重に送った場合（同じchallenge）も1件
    var t2 = await h.SeedUser("race-same", 2); var (sc, sa) = await Admin(h, "race-same-admin");
    var sb = await Begin(sc, t2.Id, Reason()); var scred = Cred.Assertion(sb.Options, sa.Key(1));
    var dup = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => StartRaw(sc, sb.Id, t2.Id, Reason(), scred)));
    Check(dup.Count(r => r.Code == 200) == 1 && await h.Db(d => d.PasskeyRecoveryAudits.CountAsync(a => a.TargetUserId == t2.Id)) == 1, "同じchallengeの同時送信も成功は1件");
}

// ======================================================================================
// 11. 再開始と進行中の扱い：進行中は拒否（入れ替えない）。取消・期限切れ後だけ再開始できる
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, admin) = await Admin(h, "restart"); var t = await h.SeedUser("restart-t", 2);
    Check((await BeginStart(c, admin, t.Id, Reason())).Code == 200, "最初の開始");
    var op1 = await Op(h, t.Id); var token1 = LastToken(h);
    Check((await c.Post(Base + "begin", new { targetId = t.Id, reason = Reason() })).Code == 400, "進行中（Pending・期限内）の対象はbeginで拒否（既存のPendingを入れ替えない）");
    Check((await Op(h, t.Id)).TokenHash == op1.TokenHash && h.Mail.All.Length == 1, "進行中の行・トークンは変わらず、メールも出ない");
    h.Clock.Advance(TimeSpan.FromMinutes(16)); // 期限切れ（Pendingのまま期限超過）
    Check((await c.Get(Base + "state")).Json().GetProperty("operations")[0].GetProperty("status").GetString() == "Expired", "期限切れのPendingはstateでExpired");
    Check((await BeginStart(c, admin, t.Id, "再開始の理由")).Code == 200, "期限切れ後は再開始できる（停止のままの対象）");
    var op2 = await Op(h, t.Id); var token2 = LastToken(h);
    Check(op2.Id == op1.Id && op2.Status == "Pending" && op2.TokenHash != op1.TokenHash && op2.CreatedAt > op1.CreatedAt && op2.ExpiresAt - op2.CreatedAt == 900 && op2.Reason == "再開始の理由" && op2.RowVersion > op1.RowVersion, "同じ行（監査の参照を保つ）を更新して再開始・新しいトークン・新しい期限");
    Check(token1 != token2 && h.Mail.All[0].MessageId != h.Mail.All[1].MessageId, "再開始のトークン・Message-IDは別");
    Check(await h.Db(d => d.PasskeyRecoveryAudits.CountAsync(a => a.OperationId == op1.Id && a.Action == "RecoveryStarted")) == 2 && !(await User(h, t.Id)).Enabled, "監査は開始ごとに1行・停止のまま");
    // 取消後の再開始
    Check((await c.Post(Base + "cancel", new { operationId = op2.Id })).Code == 200, "取消");
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    Check((await BeginStart(c, admin, t.Id, "取消後の再開始")).Code == 200 && (await Op(h, t.Id)).Status == "Pending", "取消後は再開始できる");
    // 送信回数の上限（1時間に3回）
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    var op3 = await Op(h, t.Id);
    await c.Post(Base + "cancel", new { operationId = op3.Id });
    Check((await c.Post(Base + "begin", new { targetId = t.Id, reason = Reason() })).Code == 200, "beginは送信上限を判定しない（対象の状態を漏らさない）");
    var rb = await Begin(c, t.Id, Reason());
    var rr = await StartRaw(c, rb.Id, t.Id, Reason(), Cred.Assertion(rb.Options, admin.Key(1)));
    Check(rr.Code == 429, "対象ごとの送信上限（1時間3回）を超える開始は429");
    // 別の理由で停止した利用者（復旧行なし）・完了済みの行は対象外/対象
    var other = await h.SeedUser("restart-admin-disabled", 1, enabled: false);
    await h.Db(async d => { d.PasskeyRecoveryOperations.Add(new PasskeyRecoveryOperation { UserId = other.Id, AdminId = admin.Id, ActorId = admin.Id, Reason = "abc", EmailHash = new string('1', 64), SecurityStamp = "s", Status = "Cancelled", CreatedAt = 1, ExpiresAt = 2, DisabledForRecovery = false }); await d.SaveChangesAsync(); });
    Check((await c.Post(Base + "begin", new { targetId = other.Id, reason = Reason() })).Code == 400, "この復旧が停止していない（DisabledForRecovery=0）利用者は再開始できない");
    var host = await h.SeedUser("restart-host", 1, enabled: false);
    await h.Db(async d => { d.PasskeyRecoveryOperations.Add(new PasskeyRecoveryOperation { UserId = host.Id, RecoveryMode = "HostEmergency", ActorType = "HostOperator", ActorId = "operator", BackupId = new string('a', 64), Reason = "abc", EmailHash = new string('1', 64), SecurityStamp = "s", Status = "Cancelled", CreatedAt = 1, ExpiresAt = 2, DisabledForRecovery = true }); await d.SaveChangesAsync(); });
    Check((await c.Post(Base + "begin", new { targetId = host.Id, reason = Reason() })).Code == 400, "ホスト運用者の緊急復旧の行は管理者から再開始できない");
}

// ======================================================================================
// 12. resend：トークンだけ入れ替え・期限は延ばさない・回数と最短間隔
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, admin) = await Admin(h, "resend"); var (c2, admin2) = await Admin(h, "resend-2"); var t = await h.SeedUser("resend-t", 2);
    var plain = await h.SeedUser("resend-plain", 1); var (pc, _) = await h.Login(plain);
    Check((await BeginStart(c, admin, t.Id, Reason())).Code == 200, "開始");
    var op0 = await Op(h, t.Id); var token0 = LastToken(h);
    async Task<(Resp Begin, Resp? Resend)> Resend(Client cl, Seed a, string opId, bool complete = true)
    {
        var rb = await cl.Post(Base + "resend-begin", new { operationId = opId });
        bodies.Add(rb.Body);
        if (rb.Code != 200 || !complete) return (rb, null);
        var j = rb.Json();
        var rs = await cl.Post(Base + "resend", new { operationId = opId, challengeId = j.GetProperty("challengeId").GetString(), credential = Cred.Assertion(j.GetProperty("options").GetRawText(), a.Key(1)) });
        bodies.Add(rs.Body);
        return (rb, rs);
    }
    // 最短間隔（開始直後は送れない）
    Check((await Resend(c, admin, op0.Id)).Resend!.Code == 429, "開始直後（最短間隔60秒の前）の再送は429");
    Check(await KeyCount(h, t.Id) == 0 && (await Op(h, t.Id)).TokenHash == op0.TokenHash, "拒否した再送はトークンを変えない");
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    var (rb1, rs1) = await Resend(c2, admin2, op0.Id); // 別の全体管理者でも再認証すれば再送できる
    Check(rs1!.Code == 200 && rs1.Json().GetProperty("mailAccepted").GetBoolean(), "最短間隔後は再送できる（再認証をやり直す）");
    var op1 = await Op(h, t.Id); var token1 = LastToken(h);
    Check(op1.ExpiresAt == op0.ExpiresAt && op1.CreatedAt == op0.CreatedAt && op1.TokenHash == Hash("passkey-recovery-email:" + token1) && op1.TokenHash != op0.TokenHash && token1 != token0, "再送でトークンだけ入れ替わり、期限は延びない");
    Check(h.Mail.All.Length == 2 && h.Mail.All[1].To == t.Email && h.Mail.All[1].Body.Contains(h.Origin + "/#/account/recovery?token=" + token1) && h.Mail.All[0].MessageId != h.Mail.All[1].MessageId, "新しいリンクを保存済みアドレスへ送る");
    Check(Hash("passkey-recovery-email:" + token0) != op1.TokenHash, "旧リンクのトークンは無効（ハッシュが一致しない）");
    var a2 = await h.Db(d => d.PasskeyRecoveryAudits.AsNoTracking().Where(a => a.Action == "RecoveryMailResent").SingleAsync());
    Check(a2.AdminId == admin2.Id && a2.ActorId == admin2.Id && a2.ActorType == "Administrator" && a2.OperationId == op0.Id && a2.TargetUserId == t.Id, "再送の監査（再送した管理者）");
    Check(op1.AdminId == admin.Id && op1.RowVersion > op0.RowVersion, "開始した管理者は保持");
    // 上限（開始＋再送で3回/時）
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    Check((await Resend(c, admin, op0.Id)).Resend!.Code == 200, "3回目（開始＋再送2回）は通る");
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    Check((await Resend(c, admin, op0.Id)).Resend!.Code == 429 && await h.Db(d => d.PasskeyRecoveryAudits.CountAsync(a => a.Action == "RecoveryMailResent")) == 2, "1時間の送信上限（3回）を超える再送は429");
    // 一般ユーザー・存在しない操作・コンテキスト取り違え・使用済みchallenge
    Check((await pc.Post(Base + "resend-begin", new { operationId = op0.Id })).Code == 403, "一般ユーザーはresend-beginできない");
    Check((await c.Post(Base + "resend-begin", new { operationId = "no-such" })).Code == 400, "存在しない操作のresend-beginは拒否");
    var t2 = await h.SeedUser("resend-t2", 2);
    h.Clock.Advance(TimeSpan.FromMinutes(3));
    Check((await BeginStart(c, admin, t2.Id, Reason())).Code == 200, "別の対象を開始");
    var op2 = await Op(h, t2.Id);
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    var rbx = await c.Post(Base + "resend-begin", new { operationId = op2.Id }); var jx = rbx.Json();
    var cred = Cred.Assertion(jx.GetProperty("options").GetRawText(), admin.Key(1)); var cid = jx.GetProperty("challengeId").GetString()!;
    Check((await c.Post(Base + "resend", new { operationId = op0.Id, challengeId = cid, credential = cred })).Code == 400, "別の操作へのchallenge取り違えは拒否");
    Check((await c.Post(Base + "resend", new { operationId = op2.Id, challengeId = cid, credential = cred })).Code == 200, "正しい操作なら再送できる");
    Check((await c.Post(Base + "resend", new { operationId = op2.Id, challengeId = cid, credential = cred })).Code == 400, "resendのchallenge再使用は拒否");
    // 期限切れ・取消後は再送できない
    h.Clock.Advance(TimeSpan.FromMinutes(20));
    Check((await Resend(c, admin, op2.Id, complete: false)).Begin.Code == 400, "期限切れの復旧は再送できない");
    var t3 = await h.SeedUser("resend-t3", 2);
    Check((await BeginStart(c, admin, t3.Id, Reason())).Code == 200, "取消用の開始");
    var op3 = await Op(h, t3.Id);
    Check((await c.Post(Base + "cancel", new { operationId = op3.Id })).Code == 200 && (await Resend(c, admin, op3.Id, complete: false)).Begin.Code == 400, "取消後は再送できない");
    // 再送の再認証失敗は数える
    var t4 = await h.SeedUser("resend-t4", 2);
    Check((await BeginStart(c, admin, t4.Id, Reason())).Code == 200, "再認証失敗用の開始");
    var op4 = await Op(h, t4.Id); h.Clock.Advance(TimeSpan.FromSeconds(61));
    h.Reauth.Reject = true;
    var failed = await Resend(c, admin, op4.Id); h.Reauth.Reject = false;
    Check(failed.Resend!.Code == 400 && (await Op(h, t4.Id)).TokenHash == op4.TokenHash, "再送の再認証に失敗するとトークンは変わらない");
}

// ======================================================================================
// 13. cancel：Pendingだけ取り消す。取り消しても旧キーは戻らずアカウントは停止のまま
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, admin) = await Admin(h, "cancel"); var t = await h.SeedUser("cancel-t", 2);
    var plain = await h.SeedUser("cancel-plain", 1); var (pc, _) = await h.Login(plain);
    Check((await BeginStart(c, admin, t.Id, Reason())).Code == 200, "開始");
    var op = await Op(h, t.Id);
    Check((await pc.Post(Base + "cancel", new { operationId = op.Id })).Code == 403 && (await Op(h, t.Id)).Status == "Pending", "一般ユーザーは取り消せない");
    Check((await c.Post(Base + "cancel", new { operationId = "no-such" })).Code == 404, "存在しない操作の取消は404");
    var stamp = (await User(h, t.Id)).SecurityStamp;
    var res = await c.Post(Base + "cancel", new { operationId = op.Id });
    Check(res.Code == 200 && res.Body.Contains("戻らず"), "取消は成功し、旧キーが戻らないことを伝える");
    var after = await Op(h, t.Id);
    Check(after.Status == "Cancelled" && after.TokenHash is null && after.GrantHash is null && after.CreationChallengeHash is null && after.RowVersion > op.RowVersion, "Cancelled・トークン消去");
    var u = await User(h, t.Id);
    Check(!u.Enabled && u.EmailConfirmed && u.SecurityStamp == stamp && await KeyCount(h, t.Id) == 0, "取り消してもアカウントは停止のまま・旧キーは戻らない（再有効化しない）");
    Check((await c.Post(Base + "cancel", new { operationId = op.Id })).Code == 404, "再取消は404");
    Check(await h.Db(d => d.PasskeyRecoveryAudits.CountAsync()) == 1, "復旧用の監査表には取消の行を足さない（Action CHECKは変えない）");
    var cancelRows = await h.Db(d => d.Audits.Where(a => a.Action == PasskeyRecoveryService.CancelledAuditAction).ToListAsync());
    Check(cancelRows.Count == 1 && cancelRows[0].ActorId == admin.Id && cancelRows[0].EntityId == "recovery:" + op.Id && cancelRows[0].Detail!.Contains(t.Id)
          && (t.Email is null || !cancelRows[0].Detail!.Contains(t.Email)) && !cancelRows[0].Detail!.Contains(Reason()), "取消は操作の履歴（Audits）へ1行（操作者・操作ID・対象の利用者ID。メール・理由は入れない）");
}

// ======================================================================================
// 14. state：最小投影（トークン・ハッシュ・メール・理由を返さない）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, admin) = await Admin(h, "state"); var t = await h.SeedUser("state-t", 2);
    Check((await c.Get(Base + "state")).Json().GetProperty("operations").GetArrayLength() == 0, "復旧が無ければ空");
    Check((await BeginStart(c, admin, t.Id, "stateの理由のsentinel")).Code == 200, "開始");
    var token = LastToken(h);
    var s = await c.Get(Base + "state"); bodies.Add(s.Body);
    var op = s.Json().GetProperty("operations")[0];
    Check(op.GetProperty("targetId").GetString() == t.Id && op.GetProperty("status").GetString() == "Pending" && !op.GetProperty("emailConfirmed").GetBoolean() && op.GetProperty("mode").GetString() == "Administrator", "対象・状態・期限・メール確認済みか");
    Check(op.EnumerateObject().Select(p => p.Name).OrderBy(x => x).SequenceEqual(["createdAt", "emailConfirmed", "expiresAt", "id", "mode", "status", "targetId"]), "返す項目は最小限");
    Check(!s.Body.Contains(token) && !s.Body.Contains(Sentinel) && !s.Body.Contains("sentinel") && !s.Body.Contains(Hash("passkey-recovery-email:" + token)) && !s.Body.Contains("hash", StringComparison.OrdinalIgnoreCase), "トークン・ハッシュ・メール・理由を返さない");
}

// ======================================================================================
// 15. メール送信失敗でも確定は残る
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, admin) = await Admin(h, "mailfail");
    h.Mail.Throw = true;
    var t = await h.SeedUser("mailfail-t", 2);
    var r = await BeginStart(c, admin, t.Id, Reason());
    Check(r.Code == 200 && !r.Json().GetProperty("mailAccepted").GetBoolean() && !(await User(h, t.Id)).Enabled && (await Op(h, t.Id)).Status == "Pending" && await KeyCount(h, t.Id) == 0, "送信が例外でも確定は取り消さない（mailAccepted=false）");
    h.Mail.Throw = false; h.Mail.Outcome = EmailSendOutcome.PermanentFailure;
    var t2 = await h.SeedUser("mailfail-t2", 2);
    var r2 = await BeginStart(c, admin, t2.Id, Reason());
    Check(r2.Code == 200 && !r2.Json().GetProperty("mailAccepted").GetBoolean() && !(await User(h, t2.Id)).Enabled, "受理されなくても確定は残る");
    // 管理者は再送できる
    h.Mail.Outcome = EmailSendOutcome.Accepted; h.Clock.Advance(TimeSpan.FromSeconds(61));
    var op = await Op(h, t2.Id);
    var rb = (await c.Post(Base + "resend-begin", new { operationId = op.Id })).Json();
    var rs = await c.Post(Base + "resend", new { operationId = op.Id, challengeId = rb.GetProperty("challengeId").GetString(), credential = Cred.Assertion(rb.GetProperty("options").GetRawText(), admin.Key(1)) });
    Check(rs.Code == 200 && rs.Json().GetProperty("mailAccepted").GetBoolean(), "配送失敗後は再送で届けられる");
}

// ======================================================================================
// 16. Hostヘッダーを使わない（リンクは設定済みOriginから）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, admin) = await Admin(h, "host"); var t = await h.SeedUser("host-t", 2);
    var b = await Begin(c, t.Id, Reason());
    using var req = new HttpRequestMessage(HttpMethod.Post, Base + "start");
    req.Headers.TryAddWithoutValidation("Origin", h.Origin);
    req.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", await c.Csrf());
    req.Headers.TryAddWithoutValidation("X-Forwarded-Host", "evil.example.invalid");
    req.Headers.TryAddWithoutValidation("X-Original-Host", "evil.example.invalid");
    req.Content = new StringContent(JsonSerializer.Serialize(new { challengeId = b.Id, targetId = t.Id, reason = Reason(), credential = Cred.Assertion(b.Options, admin.Key(1)), confirm = true }), new UTF8Encoding(false), "application/json");
    var resp = await c.Http.SendAsync(req);
    Check((int)resp.StatusCode == 200, "転送ヘッダー付きでも開始できる");
    var body = h.Mail.All[0].Body;
    Check(body.Contains(h.Origin + "/#/account/recovery?token=") && !body.Contains("evil.example.invalid"), "リンクはHost・転送ヘッダーではなく設定済みOriginから作られる");
}

// ======================================================================================
// 17. 平文・秘密がDB・応答・ログに無い
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var (c, admin) = await Admin(h, "secrets"); var t = await h.SeedUser("secrets-t", 2); await Prep(h, t);
    var b0 = await Begin(c, t.Id, Reason());
    var challenge0 = JsonDocument.Parse(b0.Options).RootElement.GetProperty("challenge").GetString()!; collected.Add(challenge0);
    var credential0 = Cred.Assertion(b0.Options, admin.Key(1));
    h.Mail.Throw = true; // 例外本文へ宛先・本文が入っても、ログへ出ないこと
    var r = await StartRaw(c, b0.Id, t.Id, Reason(), credential0); bodies.Add(r.Body);
    Check(r.Code == 200, "開始");
    var token = LastToken(h); h.Mail.Throw = false;
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    var op = await Op(h, t.Id);
    var rb = (await c.Post(Base + "resend-begin", new { operationId = op.Id })).Json();
    var rbOptions = rb.GetProperty("options").GetRawText(); collected.Add(JsonDocument.Parse(rbOptions).RootElement.GetProperty("challenge").GetString()!);
    h.Mail.Throw = true;
    var rs = await c.Post(Base + "resend", new { operationId = op.Id, challengeId = rb.GetProperty("challengeId").GetString(), credential = Cred.Assertion(rbOptions, admin.Key(1)) }); bodies.Add(rs.Body);
    h.Mail.Throw = false;
    var token2 = LastToken(h);
    var dump = await h.Db(async d => JsonSerializer.Serialize(await d.PasskeyRecoveryOperations.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.PasskeyRecoveryAdminChallenges.AsNoTracking().ToListAsync()) +
        JsonSerializer.Serialize(await d.PasskeyRecoveryRateStates.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.PasskeyRecoveryAudits.AsNoTracking().ToListAsync()) +
        JsonSerializer.Serialize(await d.EmailChangeOperations.AsNoTracking().ToListAsync()));
    var secrets = collected.Concat([token, token2, challenge0, t.Email, t.Email.ToUpperInvariant(), Sentinel, "example.invalid", t.Key(1), t.Key(2), admin.Key(1), credential0]).Distinct().ToList();
    foreach (var secret in secrets) Check(!dump.Contains(secret, StringComparison.Ordinal), "DB（復旧行・challenge・送信回数・監査・メール変更行）に平文のトークン・challenge・メール・Credential ID・資格情報が無い");
    var stampNow = (await User(h, t.Id)).SecurityStamp!;
    Check(!dump.Contains(stampNow) || op.SecurityStamp == stampNow, "stampは復旧行にだけ（監査・challengeには無い）");
    Check(!JsonSerializer.Serialize(await h.Db(d => d.PasskeyRecoveryAudits.AsNoTracking().ToListAsync())).Contains(stampNow) && !JsonSerializer.Serialize(await h.Db(d => d.PasskeyRecoveryAdminChallenges.AsNoTracking().ToListAsync())).Contains(stampNow), "監査・challengeにstampを記録しない");
    var logText = h.Logs.Text;
    foreach (var secret in secrets.Concat(["SMTP failed", stampNow])) Check(!logText.Contains(secret, StringComparison.Ordinal), "ログにトークン・challenge・宛先・Credential ID・資格情報・stamp・例外本文が出ない");
    Check(logText.Contains("SEM_PASSKEY_RECOVERY_BOUNDARY") && logText.Contains("SEM_PASSKEY_RECOVERY_MAIL"), "診断と送信結果は固定語だけで記録される");
    foreach (var body in bodies) Check(!body.Contains(Sentinel) && !body.Contains("SMTP failed") && !body.Contains("example.invalid") && tokensSeen.All(x => !body.Contains(x)), "応答にトークン・宛先・例外本文が出ない");
    var errs = new[] { await c.Post(Base + "begin", new { targetId = admin.Id, reason = Reason() }), await c.Post(Base + "start", new { challengeId = "x", targetId = t.Id, reason = Reason(), credential = "{}", confirm = true }),
        await c.Post(Base + "cancel", new { operationId = "x" }), await c.Post(Base + "resend", new { operationId = "x", challengeId = "y", credential = "{}" }) };
    foreach (var e in errs) Check(e.Code >= 400 && !e.Body.Contains(Sentinel) && !e.Body.Contains("cred-") && !e.Body.Contains(token) && !e.Body.Contains(t.Id), "失敗応答に秘密・対象IDを含めない");
}

// ======================================================================================
// 18. レート制限：IP別（ポリシー）とユーザー別（認証後）
// ======================================================================================
await using (var h = await Harness.StartAsync(o => o.UserPermitLimit = 4))
{
    var (c, _) = await Admin(h, "rate-user");
    var codes = new List<int>(); for (var i = 0; i < 6; i++) codes.Add((await c.Get(Base + "state")).Code);
    Check(codes.Take(4).All(x => x == 200) && codes.Skip(4).All(x => x == 429), $"ユーザー別の上限を超えると429（{string.Join(',', codes)}）");
    var (c2, _) = await Admin(h, "rate-user-2");
    Check((await c2.Get(Base + "state")).Code == 200, "上限は他のユーザーに影響しない");
    h.Clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
    Check((await c.Get(Base + "state")).Code == 200, "窓が明けると再び使える");
}
await using (var h = await Harness.StartAsync(o => o.IpPermitLimit = 3))
{
    var anon = h.NewClient();
    var codes = new List<int>(); for (var i = 0; i < 5; i++) codes.Add((await anon.Get(Base + "state")).Code);
    Check(codes.Take(3).All(x => x == 401) && codes.Skip(3).All(x => x == 429), $"IP別の上限（sem-admin-recovery）を超えると429（{string.Join(',', codes)}）");
}

Console.WriteLine($"パスキー復旧（管理者が始めるAPI）: {checks}検査成功。合成データ・一時SQLite・loopbackのみ。");
Console.WriteLine("注意: パスキーの暗号検証（署名・challenge・Origin・RP）は固定結果の差し替え境界で代替した。標準Identityを呼ぶ実装が既定であることだけを検査している。実暗号検証は後続の仮想認証器（CDP）のブラウザー検査で確認する。");
