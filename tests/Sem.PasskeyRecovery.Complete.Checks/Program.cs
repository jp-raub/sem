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

// 本人が復旧を完了するサーバー側API（WP05 PR②：メール確認と新しいキーの登録）の合成検査。
// 実DB・実鍵・実メール・実個人情報には触れない（example.invalid・一時SQLite・loopback）。偽の時計（TimeProvider）を使う。
// 注意: パスキーの暗号検証（署名・challenge・Origin・RP）はここでは固定結果の差し替え境界（IPasskeyEnrollment／IPasskeyReauthentication）で代替する。
//       標準Identityを呼ぶ実装が既定であることだけを検査し、実暗号検証は後続の仮想認証器（CDP）のブラウザー検査で確認する。
int checks = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception("検査失敗: " + label); checks++; }
var collected = new List<string>(); // 応答・DB・ログへ出てはいけない秘密（トークン・challenge・新しいCredential ID）
var bodies = new List<string>();     // 観測した応答本文

// ---- 0. 既定は標準Identity・サービス登録・暫定値・限定スキームは既定でない ----
{
    var services = new ServiceCollection().AddLogging().AddSemNativeAuthentication(new AuthenticationSettings("https://x.example.invalid", Path.Combine(Path.GetTempPath(), "sem-passkey-recovery-complete-di-" + Guid.NewGuid().ToString("N"))));
    var e = services.Single(x => x.ServiceType == typeof(IPasskeyEnrollment));
    Check(e.ImplementationType == typeof(IdentityPasskeyEnrollment) && e.Lifetime == ServiceLifetime.Scoped, "DIの既定のattestation検証は標準Identityを呼ぶ実装");
    var asm = typeof(IdentityPasskeyEnrollment).Assembly;
    Check(asm.GetTypes().All(t => t.IsInterface || !typeof(IPasskeyEnrollment).IsAssignableFrom(t) || t == typeof(IdentityPasskeyEnrollment)), "製品assemblyに検査用の固定attestation実装を含めない");
    Check(services.Any(x => x.ServiceType == typeof(PasskeyRecoveryCompletionService) && x.Lifetime == ServiceLifetime.Scoped), "完了サービスの登録");
    var o = new PasskeyRecoveryOptions();
    Check(o.GrantLifetime == TimeSpan.FromMinutes(5) && o.MaxUserFailures == 5 && o.UserFailureWindow == TimeSpan.FromMinutes(15) && o.RecoveryLifetime == TimeSpan.FromMinutes(15), "暫定値: グラント5分・失敗5回/15分・復旧リンク15分");
    var tokenHash = AuthenticationSession.Hash(PasskeyRecoveryService.TokenPurpose + "x");
    Check(new[] { EmailChangeService.TokenPurpose, AccountPasskeyService.EmailTokenPurpose, JoinService.EmailPurpose, JoinService.EnrollmentPurpose, PasskeyRecoveryCompletionService.GrantPurpose, PasskeyRecoveryCompletionService.CreationPurpose }
        .All(p => AuthenticationSession.Hash(p + "x") != tokenHash) &&
        AuthenticationSession.Hash(PasskeyRecoveryCompletionService.GrantPurpose + "x") != AuthenticationSession.Hash(PasskeyRecoveryCompletionService.CreationPurpose + "x"), "トークン・グラント・challengeの用途接頭辞は他フローと分離");
    Check(PasskeyRecoveryCompletionEndpoints.RecoveryScheme == "SEM.Recovery" && PasskeyRecoveryCompletionEndpoints.RecoveryCookieName == "__Host-SEM-Recovery", "復旧用の限定スキーム・Cookie名");
}

// ---- 共通の流れ ----
string Reason() => "合成の復旧理由";
Task<PasskeyRecoveryOperation> Op(Harness h, string userId) => h.Db(d => d.PasskeyRecoveryOperations.AsNoTracking().SingleAsync(o => o.UserId == userId));
Task<ApplicationUser> User(Harness h, string userId) => h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == userId));
Task<int> KeyCount(Harness h, string userId) => h.Db(d => d.UserPasskeys.CountAsync(p => p.UserId == userId));
Task<int> Audits(Harness h, string userId, string action) => h.Db(d => d.PasskeyRecoveryAudits.CountAsync(a => a.TargetUserId == userId && a.Action == action));
int Completed(Harness h) => h.Mail.All.Count(m => m.Subject.Contains("復旧が完了"));
async Task<(Client C, Seed A)> Admin(Harness h, string tag) { var a = await h.SeedUser(tag, 2, admin: true); var (c, _) = await h.Login(a); return (c, a); }
async Task<Resp> StartRecovery(Harness h, Client c, Seed admin, string targetId)
{
    var b = await c.Post(Base + "begin", new { targetId, reason = Reason() });
    Check(b.Code == 200, $"begin {b.Code}");
    var j = b.Json(); var options = j.GetProperty("options").GetRawText();
    var r = await c.Post(Base + "start", new { challengeId = j.GetProperty("challengeId").GetString(), targetId, reason = Reason(), credential = Cred.Assertion(options, admin.Key(1)), confirm = true });
    Check(r.Code == 200, $"start {r.Code} {r.Body}");
    return r;
}
string LastToken(Harness h) { var t = RecordingMail.TokenOf(h.Mail.All.Last(m => m.Body.Contains("token="))); collected.Add(t); return t; }

// 管理者が開始した復旧（PR①のAPIで）。通常セッションの旧クライアント・本人用の未ログインクライアントを返す。
async Task<Ctx> Started(Harness h, string tag, int keys = 2, bool admin = false)
{
    var (ac, a) = await Admin(h, tag + "-a");
    var t = await h.SeedUser(tag + "-t", keys, admin: admin);
    await h.Db(async d => { d.UserProfiles.Add(new UserProfile { UserId = t.Id, Reading = "ごうせい", CallName = "合成さん", RowVersion = 1 }); await d.SaveChangesAsync(); });
    var (oldClient, oldSession) = await h.Login(t);
    await StartRecovery(h, ac, a, t.Id);
    var token = LastToken(h);
    return new Ctx(h, ac, a, t, oldClient, token, (await Op(h, t.Id)).Id, h.NewClient());
}
Task<Resp> Confirm(Client u, string token) => u.Post(R + "confirm", new { token });
async Task<(Resp Resp, string Options, string Challenge)> Options(Client u)
{
    var r = await u.Post(R + "passkey-options", new { }); // optionsの応答はchallengeを含むのが正しいため、秘密の漏えい検査（bodies）へは入れない
    if (r.Code != 200) return (r, "", "");
    var challenge = JsonDocument.Parse(r.Body).RootElement.GetProperty("challenge").GetString()!; collected.Add(challenge);
    return (r, r.Body, challenge);
}
Task<Resp> CompleteWith(Client u, string options, string newId) => u.Post(R + "complete", new { credential = Cred.Attestation(options, newId) });
// confirm→options→complete
async Task<Resp> Full(Ctx x, string newId)
{
    var c = await Confirm(x.U, x.Token); Check(c.Code == 200, $"confirm {c.Code} {c.Body}");
    var o = await Options(x.U); Check(o.Resp.Code == 200, $"options {o.Resp.Code}");
    collected.Add(newId);
    var r = await CompleteWith(x.U, o.Options, newId); bodies.Add(r.Body);
    return r;
}
async Task<string> Snap(Harness h, string userId) => await h.Db(async d =>
{
    var u = await d.Users.AsNoTracking().SingleAsync(x => x.Id == userId);
    var op = await d.PasskeyRecoveryOperations.AsNoTracking().SingleAsync(x => x.UserId == userId);
    return string.Join("|", u.Enabled, u.EmailConfirmed, u.SecurityStamp, u.ConcurrencyStamp, u.IsAdmin, u.Email,
        await d.UserPasskeys.CountAsync(p => p.UserId == userId), op.Status, op.TokenHash, op.GrantHash, op.CreationChallengeHash, op.GrantExpiresAt, op.DisabledForRecovery, op.RowVersion,
        await d.PasskeyRecoveryAudits.CountAsync(a => a.TargetUserId == userId));
});
IEnumerable<string> SetCookies(Resp r) => r.Raw.Headers.TryGetValues("Set-Cookie", out var v) ? v : [];
const string Uniform = "復旧リンクは無効、期限切れ、または使用済みです。";

// ======================================================================================
// 1. 一連の流れ：管理者が開始→本人がconfirm→passkey-options→complete→新キーで通常ログインできる
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var sch = (await h.NewClient().Get("/test/default-scheme")).Json();
    Check(sch.GetProperty("auth").GetString() == "Identity.Application" && sch.GetProperty("signin").GetString() != "SEM.Recovery" && sch.GetProperty("challenge").GetString() != "SEM.Recovery", "限定スキーム（SEM.Recovery）は既定の認証・サインイン・チャレンジのスキームではない");

    var x = await Started(h, "flow", admin: true);
    var oldKeys = await h.KeyCredentialIds(x.T.Id);
    var before = await User(h, x.T.Id);
    var op0 = await Op(h, x.T.Id);
    Check(x.Token.Length > 20 && h.Mail.All.Last().To == x.T.Email, "開始で復旧リンクのメールが保存済みアドレスへ届く");
    Check(!(await User(h, x.T.Id)).Enabled && await KeyCount(h, x.T.Id) == 0 && (await x.Old.Get("/api/auth/session")).Code == 401, "復旧の完了前は旧セッションで通常APIに入れず、旧キーも無い");

    // リンクを開いただけ（GET・status）では消費されない
    var snap0 = await Snap(h, x.T.Id);
    Check((await x.U.Get(R + "confirm")).Code == 405 && (await x.U.Get(R + "status")).Code == 401 && (await x.U.Get(R + "passkey-options")).Code == 405 && (await x.U.Get(R + "complete")).Code == 405, "リンクを開いただけ（GET・status）では何も起きない（statusは匿名と同じ401）");
    Check(snap0 == await Snap(h, x.T.Id) && (await Op(h, x.T.Id)).TokenHash == Hash(PasskeyRecoveryService.TokenPurpose + x.Token), "GET・statusではトークンを消費しない");

    var c = await Confirm(x.U, x.Token); bodies.Add(c.Body);
    Check(c.Code == 200 && c.Json().GetProperty("stage").GetString() == "passkey-pending" && c.Json().GetProperty("displayName").GetString() == "合成 flow-t", $"confirmで限定セッションを発行 {c.Code}");
    Check(x.U.HasCookie("__Host-SEM-Recovery") && !x.U.HasCookie("__Host-SEM-Auth"), "発行するのは限定Cookieだけ（ログインCookieは発行しない）");
    var setCookie = string.Join(";", SetCookies(c));
    Check(setCookie.Contains("__Host-SEM-Recovery") && setCookie.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase) && setCookie.Contains("httponly", StringComparison.OrdinalIgnoreCase) &&
          setCookie.Contains("secure", StringComparison.OrdinalIgnoreCase) && !setCookie.Contains("expires", StringComparison.OrdinalIgnoreCase) && !setCookie.Contains("max-age", StringComparison.OrdinalIgnoreCase), "限定Cookieは Strict・Secure・HttpOnly・非永続");
    var op1 = await Op(h, x.T.Id);
    Check(op1.Status == "EmailConfirmed" && op1.TokenHash is null && op1.GrantHash is { Length: 64 } && op1.EmailVerifiedAt == h.Clock.Unix && op1.GrantExpiresAt == h.Clock.Unix + 300 && op1.CreationChallengeHash is null && op1.DisabledForRecovery, "確認でトークンを消費し、グラントは確認+5分（全体期限より早い）");
    Check(await Audits(h, x.T.Id, "RecoveryEmailConfirmed") == 1 && !(await User(h, x.T.Id)).Enabled, "確認の監査が1件・アカウントはまだ無効");
    var tokenAgain = await Confirm(h.NewClient(), x.Token);
    Check(tokenAgain.Code == 400 && tokenAgain.Body.Contains(Uniform), "トークンは一回限り");

    var st = await x.U.Get(R + "status"); bodies.Add(st.Body);
    var sj = st.Json();
    Check(st.Code == 200 && sj.GetProperty("displayName").GetString() == "合成 flow-t" && sj.GetProperty("stage").GetString() == "passkey-pending" && sj.EnumerateObject().Count() == 3 &&
          !st.Body.Contains(x.Token) && !st.Body.Contains(op1.GrantHash!) && !st.Body.Contains(Sentinel) && !st.Body.Contains(x.T.Id) && !st.Body.Contains("example.invalid"), "statusは表示名・段階・期限だけ（トークン・ハッシュ・メール・IDを返さない）");
    // 限定Cookieでは通常APIに入れない
    Check((await x.U.Get("/api/auth/session")).Code == 401 && (await x.U.Get("/test/business")).Code == 401, "限定Cookieでは/api/auth/sessionも業務APIにも入れない（既定スキームから見えない）");
    Check((await x.U.Get("/api/account/passkeys/state")).Code == 401 && (await x.U.Get("/api/account/email/state")).Code == 401 && (await x.U.Get("/api/join/status")).Code == 401 && (await x.U.Get(Base + "state")).Code == 401, "限定Cookieではパスキー追加・メール変更・招待登録・管理者の復旧APIにも入れない");

    var opt = await Options(x.U);
    var oj = JsonDocument.Parse(opt.Options).RootElement;
    Check(opt.Resp.Code == 200 && oj.GetProperty("authenticatorSelection").GetProperty("userVerification").GetString() == "required" && oj.GetProperty("authenticatorSelection").GetProperty("residentKey").GetString() == "required" && oj.GetProperty("authenticatorSelection").GetProperty("requireResidentKey").GetBoolean() && oj.GetProperty("user").GetProperty("id").GetString() == x.T.Id &&
          oj.GetProperty("excludeCredentials").GetArrayLength() == 0, "optionsは新規作成・UV必須・本人のUserEntity・除外するcredentialは無い");
    Check((await Op(h, x.T.Id)).CreationChallengeHash == Hash(PasskeyRecoveryCompletionService.CreationPurpose + opt.Challenge) && x.U.HasCookie("__Host-SEM-EnrollmentAttempt"), "challengeは用途付きハッシュで保存・登録試行Cookie（一回限り・5分）");

    var newId = "newcred-flow"; collected.Add(newId);
    var done = await CompleteWith(x.U, opt.Options, newId); bodies.Add(done.Body);
    Check(done.Code == 200, $"complete {done.Code} {done.Body}");
    var cookieNames = SetCookies(done).Select(s => s.Split('=')[0]).ToArray();
    Check(!cookieNames.Any(n => n.Contains("SEM-Auth") || n.Contains("Identity.Application")) && !x.U.HasCookie("__Host-SEM-Auth") && !x.U.HasCookie("__Host-SEM-Recovery"), "完了でログインCookieを発行せず、限定Cookieは削除する");
    var after = await User(h, x.T.Id);
    Check(after.Enabled && after.EmailConfirmed && after.Id == before.Id && after.IsAdmin == before.IsAdmin && after.DisplayName == before.DisplayName && after.Email == before.Email && after.SecurityStamp != before.SecurityStamp, "再有効化：ID・役割・表示名・メールを保持し、stampは更新");
    Check(await h.Db(d => d.UserProfiles.CountAsync(p => p.UserId == x.T.Id && p.Reading == "ごうせい" && p.CallName == "合成さん")) == 1, "復旧前の業務データ（プロフィール）を保持");
    var newKeys = await h.KeyCredentialIds(x.T.Id);
    Check(newKeys.Length == 1 && newKeys[0] == WebEncoders_Encode(newId) && !newKeys.Intersect(oldKeys).Any(), "キーは新しい1件だけ（旧キーは使えない）");
    var op2 = await Op(h, x.T.Id);
    Check(op2.Status == "Completed" && op2.TokenHash is null && op2.GrantHash is null && op2.CreationChallengeHash is null && !op2.DisabledForRecovery, "操作はCompleted・トークン・グラント・challengeのハッシュを消去");
    Check(await Audits(h, x.T.Id, "RecoveryStarted") == 1 && await Audits(h, x.T.Id, "RecoveryEmailConfirmed") == 1 && await Audits(h, x.T.Id, "RecoveryCompleted") == 1, "監査は開始・確認・完了の各1件（同じトランザクション）");
    var doneRows = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.Action == PasskeyRecoveryService.CompletedAuditAction).ToListAsync());
    Check(doneRows.Count == 1 && doneRows[0].ActorId == x.T.Id && doneRows[0].EntityId.StartsWith("recovery:") && !doneRows[0].Detail!.Contains("newcred"), "完了は操作の履歴（Audits）へ1行（本人の操作。資格情報・メールは入れない）");
    Check(Completed(h) == 1 && h.Mail.All.Last().To == x.T.Email && !h.Mail.All.Last().Body.Contains("http") && !h.Mail.All.Last().Body.Contains("token=") && !h.Mail.All.Last().Body.Contains(h.Origin) &&
          h.Mail.All.Last().MessageId == SemMessageId.For("passkey-recovery-completed", x.OpId), "完了通知は保存済みアドレスだけへ・リンク無し・Message-IDは操作Id由来");
    // 新しいキーのユーザーで通常セッションに入れる／旧セッションは使えない／同じ手順は再利用できない
    var (nc, _) = await h.Login(new Seed(x.T.Id, x.T.Email, x.T.Tag, 1));
    var sess = await nc.Get("/api/auth/session");
    Check(sess.Code == 200 && sess.Json().GetProperty("id").GetString() == x.T.Id && sess.Json().GetProperty("isAdmin").GetBoolean() && (await nc.Get("/test/business")).Code == 200, "復旧後は通常セッション（ログイン）で業務APIに入れる（実キーでのログインは仮想認証器のブラウザー検査で確認）");
    Check((await x.Old.Get("/api/auth/session")).Code == 401, "復旧前の旧セッションは使えない");
    Check((await x.U.Post(R + "complete", new { credential = Cred.Attestation(opt.Options, "newcred-flow-again") })).Code == 401 && (await Confirm(h.NewClient(), x.Token)).Code == 400, "完了後はcomplete・confirmを再利用できない");
    Check((await x.U.Get(R + "status")).Code == 401, "完了後のstatusは401");
}

// ======================================================================================
// 2. 通常セッション中の利用者・登録用Cookieでは復旧APIを使えない（トークンは消費されない）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Started(h, "excl");
    var other = await h.SeedUser("excl-other", 1); var (oc, _) = await h.Login(other);
    var snap = await Snap(h, x.T.Id);
    Check((await Confirm(oc, x.Token)).Code == 403 && (await oc.Get(R + "status")).Code == 403 && (await oc.Post(R + "passkey-options", new { })).Code == 403 &&
          (await oc.Post(R + "complete", new { credential = "{}" })).Code == 403, "通常セッション中の利用者はconfirm・status・options・completeのすべてで403");
    var enr = h.NewClient();
    Check((await enr.Get($"/test/enrollment-cookie/{other.Id}")).Code == 200 && enr.HasCookie("__Host-SEM-Enrollment"), "登録用Cookieを付与（検査用）");
    Check((await Confirm(enr, x.Token)).Code == 403 && (await enr.Get(R + "status")).Code == 403 && (await enr.Post(R + "complete", new { credential = "{}" })).Code == 403, "登録用Cookieでは復旧APIを使えない（403）");
    Check(snap == await Snap(h, x.T.Id), "拒否した操作はトークンを消費せず何も変えない");
    Check((await Confirm(x.U, x.Token)).Code == 200, "拒否の後も正しい未ログインの利用者はconfirmできる");
}

// ======================================================================================
// 3. トークンの拒否：誤り・使用済み・期限切れ・旧リンク・別フローのトークン・ホスト運用者起点・停止の理由が違う行は、同一の固定文
// ======================================================================================
await using (var h = await Harness.StartAsync(o => o.MaxUserFailures = 1000))
{
    var shapes = new HashSet<string>();
    async Task Reject(Client c, string token, string label)
    {
        var r = await Confirm(c, token); bodies.Add(r.Body); shapes.Add(r.Code + "|" + r.Body);
        Check(r.Code == 400 && r.Body.Contains(Uniform), label + "は拒否");
    }
    var baseline = await Confirm(h.NewClient(), "random-" + Guid.NewGuid().ToString("N")); shapes.Add(baseline.Code + "|" + baseline.Body);
    Check(baseline.Code == 400, "誤ったトークンは400");

    var a = await Started(h, "tk-a"); var b = await Started(h, "tk-b");
    // 使用済み
    Check((await Confirm(a.U, a.Token)).Code == 200, "正しいトークン");
    await Reject(h.NewClient(), a.Token, "使用済みトークン");
    // 他人：Aの確認がBの操作へ影響しない・Bのトークンは別操作として独立
    var opB = await Op(h, b.T.Id);
    Check(opB.Status == "Pending" && opB.TokenHash == Hash(PasskeyRecoveryService.TokenPurpose + b.Token), "Aの確認はBの操作を変えない");
    // 期限切れ（15分）：ちょうどの時刻は拒否・直前は通る
    var c = await Started(h, "tk-c"); var d = await Started(h, "tk-d");
    h.Clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
    Check((await Confirm(h.NewClient(), d.Token)).Code == 200, "期限の1秒前までは確認できる");
    h.Clock.Advance(TimeSpan.FromSeconds(1));
    await Reject(h.NewClient(), c.Token, "期限（15分）に達したトークン");
    await Reject(h.NewClient(), b.Token, "期限切れの別操作のトークン");
    // 旧リンク（再送で入れ替わった）：期限は延びない
    var e = await Started(h, "tk-e");
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    var rb = (await e.Admin.Post(Base + "resend-begin", new { operationId = e.OpId })).Json();
    var rbo = rb.GetProperty("options").GetRawText();
    Check((await e.Admin.Post(Base + "resend", new { operationId = e.OpId, challengeId = rb.GetProperty("challengeId").GetString(), credential = Cred.Assertion(rbo, e.A.Key(1)) })).Code == 200, "再送");
    var token2 = LastToken(h);
    await Reject(h.NewClient(), e.Token, "再送で無効になった旧リンク");
    Check((await Confirm(e.U, token2)).Code == 200, "再送した新しいリンクは使える");
    // 別フローのトークン（他フローの用途で保存したハッシュ）
    var f = await h.SeedUser("tk-foreign", 1);
    var foreign = "foreign-" + Guid.NewGuid().ToString("N");
    var now = h.Clock.Unix;
    await h.Db(async db =>
    {
        db.EmailTickets.Add(new EmailTicket { UserId = f.Id, Hash = Hash(JoinService.EmailPurpose + foreign), Expires = now + 3600 });
        db.PasskeyAdditions.Add(new PasskeyAddition { UserId = f.Id, SessionHash = new string('A', 64), Email = new string('B', 64), SecurityStamp = "s", EmailTokenHash = Hash(AccountPasskeyService.EmailTokenPurpose + foreign), CreationChallengeHash = new string('D', 64), Created = now, Expires = now + 900 });
        db.EmailChangeOperations.Add(new EmailChangeOperation { UserId = f.Id, OriginalEmailHash = new string('1', 64), TargetEmailHash = Hash("ec:" + f.Id), ProtectedTargetEmail = "protected-synthetic", SecurityStamp = "s", SessionHash = new string('A', 64), ChallengeHash = new string('3', 64), TokenHash = Hash(EmailChangeService.TokenPurpose + foreign), CreatedAt = now, ExpiresAt = now + 900, Status = "Pending" });
        await db.SaveChangesAsync();
    });
    await Reject(h.NewClient(), foreign, "招待登録用・パスキー追加用・メール変更用のトークンの流用");
    Check(await h.Db(db => db.EmailTickets.CountAsync(t => t.UserId == f.Id && !t.Used)) == 1 && await h.Db(db => db.PasskeyAdditions.CountAsync(t => t.UserId == f.Id && !t.Cancelled && t.CompletedAt == null)) == 1 &&
          await h.Db(db => db.EmailChangeOperations.CountAsync(t => t.UserId == f.Id && t.Status == "Pending")) == 1, "別フローの行は復旧のconfirmで変わらない");
    // 復旧のトークンを他フローへ流用しても何も消費されない
    var g = await Started(h, "tk-g");
    var join = await h.NewClient().Post("/api/join/confirm", new { token = g.Token });
    Check(join.Code == 400 && (await Op(h, g.T.Id)).Status == "Pending", "復旧のトークンを招待登録のconfirmへ流用しても拒否され、復旧は消費されない");
    // ホスト運用者起点（HostPrepared・HostEmergency）・復旧が停止した行でない
    var hp = await Started(h, "tk-hp");
    await h.Db(db => db.PasskeyRecoveryOperations.Where(o => o.Id == hp.OpId).ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, "HostPrepared")));
    await Reject(h.NewClient(), hp.Token, "HostPrepared状態の行（PR③で扱う。このPRでは拒否）");
    var he = await Started(h, "tk-he");
    await h.Db(db => db.Database.ExecuteSqlRawAsync("UPDATE PasskeyRecoveryOperations SET RecoveryMode='HostEmergency', ActorType='HostOperator', AdminId=NULL, ActorId='operator', BackupId={0} WHERE Id={1}", new string('9', 64), he.OpId));
    await Reject(h.NewClient(), he.Token, "ホスト運用者起点（HostEmergency）の行");
    var nd = await Started(h, "tk-nd");
    await h.Db(db => db.PasskeyRecoveryOperations.Where(o => o.Id == nd.OpId).ExecuteUpdateAsync(u => u.SetProperty(o => o.DisabledForRecovery, false)));
    await Reject(h.NewClient(), nd.Token, "復旧が停止した行でない（DisabledForRecovery=0）");
    var cancelled = await Started(h, "tk-cancel");
    Check((await cancelled.Admin.Post(Base + "cancel", new { operationId = cancelled.OpId })).Code == 200, "取消");
    await Reject(h.NewClient(), cancelled.Token, "取り消した復旧のトークン");
    var enabled = await Started(h, "tk-enabled");
    await h.Db(db => db.Users.Where(u => u.Id == enabled.T.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Enabled, true)));
    await Reject(h.NewClient(), enabled.Token, "すでに有効なアカウント");
    Check(shapes.Count == 1, $"すべての拒否は状態コードも本文も同一の固定文（{shapes.Count}種類）");
    Check((await h.Db(db => db.PasskeyRecoveryOperations.CountAsync(o => o.Status == "EmailConfirmed"))) == 3, "拒否の間に成功したのは確認済みの3件（a・d・e）だけ");
}

// ======================================================================================
// 4. グラント期限：確認+5分と全体期限の早い方。ちょうどの時刻は拒否
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Started(h, "grant");
    h.Clock.Advance(TimeSpan.FromMinutes(1));
    Check((await Confirm(x.U, x.Token)).Code == 200, "確認（開始+1分）");
    Check((await Op(h, x.T.Id)).GrantExpiresAt == h.Clock.Unix + 300, "全体期限が先でなければグラントは確認+5分");
    var o1 = await Options(x.U);
    h.Clock.Advance(TimeSpan.FromSeconds(299));
    Check((await x.U.Get(R + "status")).Code == 200, "グラント期限の1秒前は有効");
    h.Clock.Advance(TimeSpan.FromSeconds(1));
    Check((await x.U.Get(R + "status")).Code == 401 && (await Options(x.U)).Resp.Code == 401 && (await CompleteWith(x.U, o1.Options, "late-1")).Code == 401, "グラント期限（確認+5分）ちょうどでstatus・options・completeとも拒否");
    Check(!(await User(h, x.T.Id)).Enabled && await KeyCount(h, x.T.Id) == 0 && Completed(h) == 0, "期限切れでは何も変わらない（無効のまま・鍵なし・通知なし）");

    var y = await Started(h, "grant-late");
    h.Clock.Advance(TimeSpan.FromMinutes(14));
    Check((await Confirm(y.U, y.Token)).Code == 200, "確認（開始+14分）");
    var opY = await Op(h, y.T.Id);
    Check(opY.GrantExpiresAt == opY.ExpiresAt && opY.ExpiresAt - h.Clock.Unix == 60, "グラントは全体期限（開始+15分）を超えない（早い方）");
    h.Clock.Advance(TimeSpan.FromSeconds(59));
    Check((await y.U.Get(R + "status")).Code == 200, "全体期限の1秒前は有効");
    h.Clock.Advance(TimeSpan.FromSeconds(1));
    Check((await y.U.Get(R + "status")).Code == 401, "全体期限ちょうどで拒否");
}

// グラント期限はDB側でも毎回確認する（Cookieの期限とは独立。サービスを直接呼んで確かめる）
await using (var h = await Harness.StartAsync())
{
    var x = await Started(h, "grant-db");
    RecoveryClaims claims; using (var scope = h.App.Services.CreateScope())
        claims = (await scope.ServiceProvider.GetRequiredService<PasskeyRecoveryCompletionService>().ConfirmAsync(x.Token, default))!.Claims;
    async Task<T2> Svc<T2>(Func<PasskeyRecoveryCompletionService, Task<T2>> f) { using var scope = h.App.Services.CreateScope(); return await f(scope.ServiceProvider.GetRequiredService<PasskeyRecoveryCompletionService>()); }
    Check(await Svc(s => s.StoreCreationChallengeAsync(claims, "grant-db-challenge", default)) && await Svc(s => s.ValidateAsync(claims, default)) is not null, "確認直後はグラントが有効");
    h.Clock.Advance(TimeSpan.FromSeconds(299));
    Check(await Svc(s => s.ValidateAsync(claims, default)) is not null, "グラント期限の1秒前は有効（DB）");
    h.Clock.Advance(TimeSpan.FromSeconds(1));
    var info = new UserPasskeyInfo(Encoding.UTF8.GetBytes("grant-db-new"), [1, 2, 3], DateTimeOffset.UtcNow, 0, [], true, true, false, [], []);
    Check(await Svc(s => s.ValidateAsync(claims, default)) is null && !await Svc(s => s.StoreCreationChallengeAsync(claims, "grant-db-challenge-2", default)) &&
          !await Svc(s => s.CompleteAsync(claims, "grant-db-challenge", info, default)), "グラント期限ちょうどでvalidate・challenge保存・completeを拒否（DBの条件）");
    Check(!(await User(h, x.T.Id)).Enabled && await KeyCount(h, x.T.Id) == 0, "期限切れの完了は何も変えない");
}

// ======================================================================================
// 5. 失敗5回でExpired（アカウントは無効のまま）。管理者は再開始できる
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    // 本人側の失敗（complete）
    var x = await Started(h, "fail-c");
    Check((await Confirm(x.U, x.Token)).Code == 200, "確認");
    h.Enroll.Reject = true;
    for (var i = 1; i <= 5; i++)
    {
        var o = await Options(x.U);
        var r = await CompleteWith(x.U, o.Options, "bad-" + i);
        Check(i < 5 ? o.Resp.Code == 200 && r.Code == 400 : o.Resp.Code == 200 && r.Code == 400, $"検証に失敗するcomplete（{i}回目）は固定の拒否");
    }
    h.Enroll.Reject = false;
    var opX = await Op(h, x.T.Id);
    Check(opX.Status == "Expired" && opX.GrantHash is null && opX.TokenHash is null && opX.CreationChallengeHash is null, "失敗5回で操作はExpired・ハッシュを消去");
    Check(!(await User(h, x.T.Id)).Enabled && await KeyCount(h, x.T.Id) == 0 && Completed(h) == 0, "アカウントは無効のまま・鍵なし");
    Check((await x.U.Get(R + "status")).Code == 401 && (await Options(x.U)).Resp.Code == 401, "Expired後は限定セッションも使えない");
    // 管理者は再開始できる（新しいトークンで最初から。送信の最短間隔60秒を空ける）
    h.Clock.Advance(TimeSpan.FromSeconds(61));
    await StartRecovery(h, x.Admin, x.A, x.T.Id);
    var restarted = new Ctx(h, x.Admin, x.A, x.T, x.Old, LastToken(h), x.OpId, h.NewClient());
    Check((await Full(restarted, "newcred-fail-c")).Code == 200 && (await User(h, x.T.Id)).Enabled, "再開始した復旧は最後まで通る");

    // confirm段階の失敗（トークンで操作を特定できる失敗）：保存済みメールが変わっている
    var y = await Started(h, "fail-e");
    await h.Db(db => db.Users.Where(u => u.Id == y.T.Id).ExecuteUpdateAsync(u => u.SetProperty(z => z.NormalizedEmail, "CHANGED-FAIL-E@EXAMPLE.INVALID")));
    for (var i = 1; i <= 5; i++) Check((await Confirm(h.NewClient(), y.Token)).Code == 400, $"メールが変わっている確認（{i}回目）は拒否");
    var opY = await Op(h, y.T.Id);
    Check(opY.Status == "Expired" && opY.TokenHash is null && !(await User(h, y.T.Id)).Enabled, "confirm段階の失敗も5回でExpired・無効のまま");
    var rate = await h.Db(db => db.PasskeyRecoveryRateStates.AsNoTracking().SingleAsync(r => r.UserId == y.T.Id && r.Purpose == "RecoveryUser"));
    Check(JsonSerializer.Deserialize<long[]>(rate.EmailFailures)!.Length == 5, "失敗は永続して数える（PasskeyRecoveryRateStates）");
    // 窓の外の失敗は数えない
    var z = await Started(h, "fail-w");
    await h.Db(db => db.Users.Where(u => u.Id == z.T.Id).ExecuteUpdateAsync(u => u.SetProperty(q => q.NormalizedEmail, "CHANGED-FAIL-W@EXAMPLE.INVALID")));
    for (var i = 1; i <= 4; i++) await Confirm(h.NewClient(), z.Token);
    Check((await Op(h, z.T.Id)).Status == "Pending", "4回の失敗ではExpiredにならない");
    h.Clock.Advance(TimeSpan.FromMinutes(16));
    await Confirm(h.NewClient(), z.Token);
    Check((await Op(h, z.T.Id)).Status == "Pending", "窓（15分）の外の失敗は数えない（合計5回でもExpiredにならない）");
}

// ======================================================================================
// 6. 確認時・確認後にメール変更またはstamp更新があれば拒否（別のメールアドレスで完了できない）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var a = await Started(h, "chg-mail");
    await h.Db(db => db.Users.Where(u => u.Id == a.T.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.NormalizedEmail, "OTHER-ADDRESS@EXAMPLE.INVALID").SetProperty(x => x.Email, "other-address@example.invalid")));
    var snapA = await Snap(h, a.T.Id);
    Check((await Confirm(a.U, a.Token)).Code == 400 && !a.U.HasCookie("__Host-SEM-Recovery") && (await Op(h, a.T.Id)).Status == "Pending" && !(await User(h, a.T.Id)).Enabled, "確認時に保存済みメールが開始時と違えば拒否（限定Cookieも出さない）");
    Check(snapA == await Snap(h, a.T.Id), "拒否で状態は変わらない");

    var b = await Started(h, "chg-stamp");
    await h.Db(db => db.Users.Where(u => u.Id == b.T.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, Guid.NewGuid().ToString("N"))));
    Check((await Confirm(b.U, b.Token)).Code == 400 && !b.U.HasCookie("__Host-SEM-Recovery"), "確認時にstampが更新されていれば拒否");

    // 確認の後の変更：status・options・completeを拒否し、何も変えない
    var c = await Started(h, "chg-after");
    Check((await Confirm(c.U, c.Token)).Code == 200, "確認");
    var o = await Options(c.U);
    var snapC = await Snap(h, c.T.Id);
    await h.Db(db => db.Users.Where(u => u.Id == c.T.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.NormalizedEmail, "AFTER-CONFIRM@EXAMPLE.INVALID")));
    Check((await c.U.Get(R + "status")).Code == 401 && (await Options(c.U)).Resp.Code == 401 && (await CompleteWith(c.U, o.Options, "after-mail")).Code == 401, "確認後にメールが変わればstatus・options・completeを拒否");
    Check(!(await User(h, c.T.Id)).Enabled && await KeyCount(h, c.T.Id) == 0 && Completed(h) == 0, "別のメールアドレスでは完了できない（無効のまま・鍵なし・通知なし）");

    var d = await Started(h, "chg-stamp2");
    Check((await Confirm(d.U, d.Token)).Code == 200, "確認");
    var od = await Options(d.U);
    await h.Db(db => db.Users.Where(u => u.Id == d.T.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, Guid.NewGuid().ToString("N"))));
    Check((await d.U.Get(R + "status")).Code == 401 && (await CompleteWith(d.U, od.Options, "after-stamp")).Code == 401 && !(await User(h, d.T.Id)).Enabled && await KeyCount(h, d.T.Id) == 0, "確認後にstampが更新されれば拒否");
    // 操作がHostPreparedなどへ変わった後も拒否
    var e = await Started(h, "chg-host");
    Check((await Confirm(e.U, e.Token)).Code == 200, "確認");
    await h.Db(db => db.PasskeyRecoveryOperations.Where(o2 => o2.Id == e.OpId).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "HostPrepared")));
    Check((await e.U.Get(R + "status")).Code == 401 && (await Options(e.U)).Resp.Code == 401, "確認後にHostPreparedへ変わった行は拒否");
    // 別のメールアドレスを送っても受け付けない（余分な項目）
    var f = await Started(h, "chg-extra");
    Check((await f.U.Post(R + "confirm", new { token = f.Token, email = "new-address@example.invalid" })).Code == 400 && (await Op(h, f.T.Id)).Status == "Pending", "confirmへメールアドレスを添えても受け付けない");
    Check((await Confirm(f.U, f.Token)).Code == 200, "正しいconfirmは通る");
    var of = await Options(f.U);
    Check((await f.U.Post(R + "complete", new { credential = Cred.Attestation(of.Options, "extra-1"), email = "new-address@example.invalid" })).Code == 400 && !(await User(h, f.T.Id)).Enabled, "completeへ別のメールアドレスを添えても受け付けない");
}

// ======================================================================================
// 7. challenge：再使用・別のchallenge・期限切れ・別操作への転用の拒否
// ======================================================================================
await using (var h = await Harness.StartAsync(o => { o.RecoveryLifetime = TimeSpan.FromMinutes(60); o.GrantLifetime = TimeSpan.FromMinutes(30); o.MaxUserFailures = 1000; }))
{
    var a = await Started(h, "ch-a"); var b = await Started(h, "ch-b");
    Check((await Confirm(a.U, a.Token)).Code == 200 && (await Confirm(b.U, b.Token)).Code == 200, "AとBを確認");
    // 置き換えられた古いchallenge
    var o1 = await Options(a.U); var o2 = await Options(a.U);
    Check((await Op(h, a.T.Id)).CreationChallengeHash == Hash(PasskeyRecoveryCompletionService.CreationPurpose + o2.Challenge), "challengeは最新の1件だけ有効");
    Check((await CompleteWith(a.U, o1.Options, "old-challenge")).Code == 400 && await KeyCount(h, a.T.Id) == 0, "置き換えられた旧challengeでは完了できない");
    // 別操作への転用：Aのoptionsのcredentialを、Bの限定セッションで送る
    var o3 = await Options(a.U); await Options(b.U); // Bも自分のoptionsを持つ状態で、Aのchallengeを送る
    var cross = await CompleteWith(b.U, o3.Options, "cross-operation");
    Check(cross.Code == 400 && !(await User(h, b.T.Id)).Enabled && await KeyCount(h, b.T.Id) == 0 && !(await User(h, a.T.Id)).Enabled, "別の操作のchallengeは転用できない（どちらも変わらない）");
    // 期限切れ（登録試行は5分）：グラントはまだ有効
    var o4 = await Options(a.U);
    h.Clock.Advance(TimeSpan.FromSeconds(301));
    Check((await a.U.Get(R + "status")).Code == 200 && (await CompleteWith(a.U, o4.Options, "expired-challenge")).Code == 400 && await KeyCount(h, a.T.Id) == 0, "challengeは5分で失効（グラントが有効でも完了できない）");
    // 新しいoptionsなら完了でき、同じcredentialの再送は拒否
    var o5 = await Options(a.U);
    var okCred = Cred.Attestation(o5.Options, "newcred-ch-a"); collected.Add("newcred-ch-a");
    Check((await a.U.Post(R + "complete", new { credential = okCred })).Code == 200, "新しいchallengeで完了");
    Check((await a.U.Post(R + "complete", new { credential = okCred })).Code == 401 && await KeyCount(h, a.T.Id) == 1, "完了済みのcredentialの再送は拒否（キーは1件のまま）");
    // Bのデータベース側のchallengeが一致しない場合：Cookie上のchallengeを通っても拒否される
    var ob = await Options(b.U);
    await h.Db(db => db.PasskeyRecoveryOperations.Where(o => o.Id == b.OpId).ExecuteUpdateAsync(u => u.SetProperty(x => x.CreationChallengeHash, new string('0', 64))));
    Check((await CompleteWith(b.U, ob.Options, "db-mismatch")).Code == 400 && !(await User(h, b.T.Id)).Enabled, "保存したchallengeのハッシュと一致しなければ拒否");
}

// ======================================================================================
// 8. UVなし・UserEntity不一致・検証失敗・既存Credential IDとの衝突の拒否
// ======================================================================================
await using (var h = await Harness.StartAsync(o => o.MaxUserFailures = 1000))
{
    var x = await Started(h, "att"); var other = await h.SeedUser("att-other", 1);
    Check((await Confirm(x.U, x.Token)).Code == 200, "確認");
    var s0 = await Snap(h, x.T.Id);
    h.Enroll.NotUserVerified = true; var o1 = await Options(x.U);
    var r1 = await CompleteWith(x.U, o1.Options, "no-uv"); h.Enroll.NotUserVerified = false;
    h.Enroll.WrongUser = true; var o2 = await Options(x.U);
    var r2 = await CompleteWith(x.U, o2.Options, "wrong-user"); h.Enroll.WrongUser = false;
    Check(r1.Code == 400 && r2.Code == 400 && r1.Body == r2.Body, "UVなし・UserEntity不一致は同一の固定拒否");
    var s1 = await Snap(h, x.T.Id);
    Check(s0.Split('|').Take(9).SequenceEqual(s1.Split('|').Take(9)) && !(await User(h, x.T.Id)).Enabled && await KeyCount(h, x.T.Id) == 0, "拒否で再有効化もキー保存もされない");
    // 既存のCredential ID（他人のキー）との衝突：他人へ付け替えない・全体を巻き戻す
    var o3 = await Options(x.U);
    var before = await Snap(h, x.T.Id);
    var clash = await CompleteWith(x.U, o3.Options, other.Key(1));
    Check(clash.Code == 400 && !(await User(h, x.T.Id)).Enabled && await KeyCount(h, x.T.Id) == 0 && await KeyCount(h, other.Id) == 1, "他人の既存Credential IDとの衝突は拒否（他人のキーを付け替えない）");
    var op = await Op(h, x.T.Id);
    Check(op.Status == "EmailConfirmed" && op.GrantHash is { Length: 64 } && op.CreationChallengeHash == Hash(PasskeyRecoveryCompletionService.CreationPurpose + o3.Challenge) && before == await Snap(h, x.T.Id) &&
          (await h.KeyCredentialIds(other.Id)).Single() == WebEncoders_Encode(other.Key(1)), "衝突でグラント・challengeの消費も含めて巻き戻る");
    var o4 = await Options(x.U);
    Check((await CompleteWith(x.U, o4.Options, "att-new")).Code == 200 && (await User(h, x.T.Id)).Enabled, "衝突の後、新しいchallengeで完了できる");
    // 検証で例外（標準基盤の状態不整合）でも500にしない
    var y = await Started(h, "att-garbage");
    Check((await Confirm(y.U, y.Token)).Code == 200, "確認");
    var og = await Options(y.U);
    Check((await y.U.Post(R + "complete", new { credential = "{\"response\":{\"clientDataJSON\":\"AAAA\"}}" })).Code == 400 && (await y.U.Post(R + "complete", new { credential = "not-json" })).Code == 400, "壊れたcredentialは固定の400（500にしない）");
}

// ======================================================================================
// 9. 同時complete（複数ラウンド）：成功は1件だけ
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    for (var round = 1; round <= 5; round++)
    {
        // HTTP：同じ限定Cookieを持つ複数のクライアントから同じcredentialを同時に送る
        var x = await Started(h, "race-h" + round);
        Check((await Confirm(x.U, x.Token)).Code == 200, "確認");
        var o = await Options(x.U);
        var credential = Cred.Attestation(o.Options, "race-http-" + round);
        var clients = Enumerable.Range(0, 4).Select(_ => x.U.Clone()).ToList();
        var results = await Task.WhenAll(clients.Select(c => c.Post(R + "complete", new { credential })));
        Check(results.Count(r => r.Code == 200) == 1 && await KeyCount(h, x.T.Id) == 1 && await Audits(h, x.T.Id, "RecoveryCompleted") == 1 && Completed(h) == round * 2 - 1, $"同時complete（HTTP・ラウンド{round}）の成功は1件: {string.Join(",", results.Select(r => r.Code))}");

        // サービス：登録試行のCookieを経由せず、DBの条件付きUPDATEだけで一回限りになる（別DbContext・別キーを同時に）
        var y = await Started(h, "race-s" + round);
        RecoveryClaims claims; using (var scope = h.App.Services.CreateScope())
            claims = (await scope.ServiceProvider.GetRequiredService<PasskeyRecoveryCompletionService>().ConfirmAsync(y.Token, default))!.Claims;
        using (var scope = h.App.Services.CreateScope())
            Check(await scope.ServiceProvider.GetRequiredService<PasskeyRecoveryCompletionService>().StoreCreationChallengeAsync(claims, "synthetic-challenge", default), "challengeを保存");
        var tasks = Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
        {
            using var scope = h.App.Services.CreateScope();
            var info = new UserPasskeyInfo(Encoding.UTF8.GetBytes($"race-svc-{round}-{i}"), [1, 2, 3], DateTimeOffset.UtcNow, 0, [], true, true, false, [], []);
            return await scope.ServiceProvider.GetRequiredService<PasskeyRecoveryCompletionService>().CompleteAsync(claims, "synthetic-challenge", info, default);
        })).ToList();
        var svc = await Task.WhenAll(tasks);
        Check(svc.Count(r => r) == 1 && await KeyCount(h, y.T.Id) == 1 && await Audits(h, y.T.Id, "RecoveryCompleted") == 1 && (await User(h, y.T.Id)).Enabled, $"同時complete（サービス・ラウンド{round}）の成功は1件: {string.Join(",", svc)}");
    }
}

// ======================================================================================
// 10. 完了の途中失敗は全体を巻き戻す（トリガーで注入）
// ======================================================================================
await using (var h = await Harness.StartAsync(o => o.MaxUserFailures = 1000))
{
    var x = await Started(h, "rb");
    Check((await Confirm(x.U, x.Token)).Code == 200, "確認");
    var triggers = new Dictionary<string, string>
    {
        ["fail_audit"] = "CREATE TRIGGER fail_audit BEFORE INSERT ON PasskeyRecoveryAudits WHEN NEW.Action='RecoveryCompleted' BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_key"] = "CREATE TRIGGER fail_key BEFORE INSERT ON AspNetUserPasskeys BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_user"] = "CREATE TRIGGER fail_user BEFORE UPDATE ON AspNetUsers WHEN NEW.Enabled=1 AND OLD.Enabled=0 BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_op"] = "CREATE TRIGGER fail_op BEFORE UPDATE ON PasskeyRecoveryOperations WHEN NEW.Status='Completed' BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["ignore_user"] = "CREATE TRIGGER ignore_user BEFORE UPDATE ON AspNetUsers WHEN NEW.Enabled=1 AND OLD.Enabled=0 BEGIN SELECT RAISE(IGNORE); END;",
        ["ignore_op"] = "CREATE TRIGGER ignore_op BEFORE UPDATE ON PasskeyRecoveryOperations WHEN NEW.Status='Completed' BEGIN SELECT RAISE(IGNORE); END;"
    };
    foreach (var (name, sql) in triggers)
    {
        var o = await Options(x.U);
        var before = await Snap(h, x.T.Id);
        await h.Db(d => d.Database.ExecuteSqlRawAsync(sql));
        var r = await CompleteWith(x.U, o.Options, "rb-" + name); bodies.Add(r.Body);
        Check(r.Code == 400 && !r.Body.Contains("synthetic"), $"途中の失敗（{name}）は固定の拒否（500にしない）");
        Check(before == await Snap(h, x.T.Id) && !(await User(h, x.T.Id)).Enabled && await KeyCount(h, x.T.Id) == 0 && Completed(h) == 0 && await Audits(h, x.T.Id, "RecoveryCompleted") == 0, $"途中の失敗（{name}）で全体を巻き戻す（Enabled=0・グラント・challenge・キー・監査・通知が元のまま）");
        var drop = "DROP TRIGGER IF EXISTS " + name;
        await h.Db(d => d.Database.ExecuteSqlRawAsync(drop));
    }
    var okOptions = await Options(x.U);
    Check((await CompleteWith(x.U, okOptions.Options, "rb-ok")).Code == 200 && (await User(h, x.T.Id)).Enabled && await KeyCount(h, x.T.Id) == 1, "巻き戻した後は新しいchallengeで完了できる");
}

// ======================================================================================
// 11. 完了通知：保存済みアドレスだけ・送信失敗でも確定は残る・ログに宛先を出さない
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Started(h, "mail");
    h.Mail.Throw = true; // 例外本文へ宛先・本文が入っても、ログへ漏れないこと
    var r = await Full(x, "newcred-mail");
    h.Mail.Throw = false;
    Check(r.Code == 200 && (await User(h, x.T.Id)).Enabled && (await Op(h, x.T.Id)).Status == "Completed" && await KeyCount(h, x.T.Id) == 1, "通知の送信に失敗しても確定は取り消されない（応答も成功）");
    Check(Completed(h) == 1 && h.Mail.All.Last().To == x.T.Email && h.Mail.All.Where(m => m.Subject.Contains("復旧が完了")).All(m => m.To == x.T.Email), "通知は保存済みアドレスだけへ（試行は1回）");
    var logs = h.Logs.Text;
    Check(logs.Contains("SEM_PASSKEY_RECOVERY_COMPLETE_MAIL outcome=Exception") && !logs.Contains("SMTP failed") && !logs.Contains(x.T.Email) && !logs.Contains(Sentinel), "送信失敗は種別だけ記録し、宛先・本文・例外本文を出さない");
    var y = await Started(h, "mail-rej");
    h.Mail.Outcome = EmailSendOutcome.PermanentFailure;
    Check((await Full(y, "newcred-mail-rej")).Code == 200 && (await User(h, y.T.Id)).Enabled, "配送が拒否されても確定は残る");
    h.Mail.Outcome = EmailSendOutcome.Accepted;
}

// ======================================================================================
// 12. HTTP境界：POST限定・クエリ禁止・Origin・CSRF・Content-Type・本文上限・厳格JSON・余分な項目
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Started(h, "bnd");
    var c = x.U; var ok = "{\"token\":\"" + x.Token + "\"}";
    var snap = await Snap(h, x.T.Id);
    Check((await c.Send(HttpMethod.Get, R + "confirm", sendOrigin: false, csrfHeader: false)).Code == 405 && (await c.Send(HttpMethod.Post, R + "status", "{}")).Code == 405, "confirmのGET・statusのPOSTは405");
    Check((await c.Send(HttpMethod.Post, R + "confirm?x=1", ok)).Code == 400 && (await c.Get(R + "status?x=1")).Code == 400, "クエリは400");
    Check((await c.Post(R + "nope", new { })).Code == 404, "未知の操作は404");
    Check((await c.Send(HttpMethod.Post, R + "confirm", ok, origin: "https://evil.example.invalid")).Code == 403 && (await c.Send(HttpMethod.Post, R + "confirm", ok, sendOrigin: false)).Code == 403 && (await c.Send(HttpMethod.Post, R + "confirm", ok, origin: h.Origin + "/")).Code == 403, "Origin不一致・無し・末尾スラッシュは403（完全一致）");
    Check((await c.Send(HttpMethod.Post, R + "confirm", ok, csrfHeader: false)).Code == 400 && (await c.Send(HttpMethod.Post, R + "confirm", ok, csrfOverride: "bogus")).Code == 400, "CSRFヘッダー無し・不正は400");
    Check((await c.Send(HttpMethod.Post, R + "confirm", ok, contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
    Check((await c.Send(HttpMethod.Post, R + "confirm", "{\"token\":\"" + new string('x', 5000) + "\"}")).Code == 413 && (await c.Send(HttpMethod.Post, R + "complete", "{\"credential\":\"" + new string('x', 70_000) + "\"}")).Code == 413, "本文上限（confirm 4KiB・complete 64KiB）を超えると413");
    Check((await c.Send(HttpMethod.Post, R + "confirm", "{")).Code == 400 && (await c.Send(HttpMethod.Post, R + "confirm", ((char)0xFEFF).ToString() + ok)).Code == 400 && (await c.Send(HttpMethod.Post, R + "confirm", "[]")).Code == 400, "壊れたJSON・BOM・配列は400");
    Check((await c.Send(HttpMethod.Post, R + "confirm", "{\"token\":\"a\",\"token\":\"b\"}")).Code == 400 && (await c.Send(HttpMethod.Post, R + "confirm", "{\"token\":1}")).Code == 400 && (await c.Send(HttpMethod.Post, R + "confirm", "{\"token\":\"\"}")).Code == 400 &&
          (await c.Send(HttpMethod.Post, R + "confirm", "{\"token\":\"" + x.Token + "\",\"extra\":\"x\"}")).Code == 400 && (await c.Send(HttpMethod.Post, R + "confirm", "{\"token\":\"a\\nb\"}")).Code == 400, "重複・文字列以外・空・余分な項目・制御文字は400");
    Check((await c.Send(HttpMethod.Post, R + "passkey-options", "{\"x\":1}")).Code == 400 && (await c.Send(HttpMethod.Post, R + "complete", "{\"credential\":\"{}\",\"x\":1}")).Code == 400, "options・completeの余分な項目は400");
    Check(snap == await Snap(h, x.T.Id) && (await Op(h, x.T.Id)).Status == "Pending", "境界で拒否した要求はトークンを消費せず何も変えない");
    Check((await c.Send(HttpMethod.Post, R + "confirm", ok)).Code == 200, "正しい要求は通る");
}

// ======================================================================================
// 13. レート制限：IP別（ポリシー）と復旧操作別
// ======================================================================================
await using (var h = await Harness.StartAsync(o => o.SelfUserPermitLimit = 3))
{
    var x = await Started(h, "rate-u");
    Check((await Confirm(x.U, x.Token)).Code == 200, "確認");
    var codes = new List<int>(); for (var i = 0; i < 5; i++) codes.Add((await x.U.Get(R + "status")).Code);
    Check(codes.Take(3).All(c => c == 200) && codes.Skip(3).All(c => c == 429), $"復旧操作別の上限を超えると429（{string.Join(',', codes)}）");
    h.Clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
    Check((await x.U.Get(R + "status")).Code == 200, "窓が明けると再び使える");
}
await using (var h = await Harness.StartAsync(o => o.SelfIpPermitLimit = 3))
{
    var anon = h.NewClient();
    var codes = new List<int>(); for (var i = 0; i < 5; i++) codes.Add((await anon.Get(R + "status")).Code);
    Check(codes.Take(3).All(c => c == 401) && codes.Skip(3).All(c => c == 429), $"IP別の上限（sem-recovery）を超えると429（{string.Join(',', codes)}）");
}

// ======================================================================================
// 14. 平文・秘密がDB・応答・ログに無い
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Started(h, "secrets");
    var failed = await Confirm(h.NewClient(), "wrong-" + Sentinel); bodies.Add(failed.Body);
    var r = await Full(x, "newcred-secrets");
    Check(r.Code == 200, "完了");
    var dump = await h.Db(async d => JsonSerializer.Serialize(await d.PasskeyRecoveryOperations.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.PasskeyRecoveryAdminChallenges.AsNoTracking().ToListAsync()) +
        JsonSerializer.Serialize(await d.PasskeyRecoveryRateStates.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.PasskeyRecoveryAudits.AsNoTracking().ToListAsync()));
    var secrets = collected.Concat([x.T.Email, x.T.Email.ToUpperInvariant(), Sentinel, "example.invalid", x.T.Key(1), x.T.Key(2), "newcred-secrets"]).Distinct().ToList();
    foreach (var secret in secrets) Check(!dump.Contains(secret, StringComparison.Ordinal), "DB（復旧行・challenge・送信回数・監査）に平文のトークン・challenge・メール・Credential IDが無い");
    var logText = h.Logs.Text;
    foreach (var secret in secrets.Concat(["SMTP failed"])) Check(!logText.Contains(secret, StringComparison.Ordinal), "ログにトークン・challenge・宛先・Credential ID・例外本文が出ない");
    Check(logText.Contains("SEM_RECOVERY_BOUNDARY") && logText.Contains("confirm-accepted") && logText.Contains("complete-accepted"), "診断は段階と理由の固定語だけで記録される");
    foreach (var body in bodies) Check(!body.Contains(Sentinel) && !body.Contains("example.invalid") && !body.Contains("cred-") && secrets.All(s => !body.Contains(s)), "応答にトークン・宛先・Credential IDが出ない");
    var stampNow = (await User(h, x.T.Id)).SecurityStamp!;
    Check(!dump.Contains(stampNow) && !logText.Contains(stampNow), "新しいstampをDBの復旧記録・ログに残さない");
}

Console.WriteLine($"パスキー復旧（本人が完了するAPI：メール確認と新しいキーの登録）: {checks}検査成功。合成データ・一時SQLite・loopbackのみ。");
Console.WriteLine("注意: パスキーの暗号検証（署名・challenge・Origin・RP）は固定結果の差し替え境界で代替した。標準Identityを呼ぶ実装が既定であることだけを検査している。実暗号検証は後続の仮想認証器（CDP）のブラウザー検査で確認する。");

static string WebEncoders_Encode(string id) => Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(id));

sealed record Ctx(Harness H, Client Admin, Seed A, Seed T, Client Old, string Token, string OpId, Client U);
