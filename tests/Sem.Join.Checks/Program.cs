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

// 招待登録（WP02 PR①）の合成検査。実DB・実鍵・実メール・実個人情報には触れない（example.invalid・一時SQLite・loopback）。
// 注意: パスキーの暗号検証（署名・challenge・Origin・RP）はここでは固定結果の差し替え境界で代替する。
//       実暗号検証は標準Identity（IdentityPasskeyEnrollment）が既定であることだけを検査し、後続PR②のブラウザー検査（CDP仮想認証器）で確認する。
int checks = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception("検査失敗: " + label); checks++; }

// ---- 0. 暗号検証の既定は標準Identity ----
{
    var services = new ServiceCollection().AddLogging().AddSemNativeAuthentication(new AuthenticationSettings("https://x.example.invalid", Path.Combine(Path.GetTempPath(), "sem-join-di-" + Guid.NewGuid().ToString("N"))));
    var d = services.Single(x => x.ServiceType == typeof(IPasskeyEnrollment));
    Check(d.ImplementationType == typeof(IdentityPasskeyEnrollment) && d.Lifetime == ServiceLifetime.Scoped, "DIの既定は標準Identityを呼ぶ実装");
    Check(typeof(IdentityPasskeyEnrollment).Assembly.GetTypes().All(t => t.IsInterface || !typeof(IPasskeyEnrollment).IsAssignableFrom(t) || t == typeof(IdentityPasskeyEnrollment)), "製品assemblyに検査用の固定実装を含めない");
    Check(services.Any(x => x.ServiceType == typeof(JoinService)), "JoinService登録");
}

async Task<(string Token, Client Client)> StartMail(Harness h, string invite, string email, string name = "合成 太郎", string reading = "ごうせい たろう", Client? client = null)
{
    var c = client ?? h.NewClient();
    var before = h.Mail.All.Length;
    var r = await c.Post("/api/join/start", new { invite, name, reading, email });
    Check(r.Code == 202, $"start 受付 {r.Code}");
    var all = h.Mail.All;
    return (all.Length > before ? h.Mail.TokenOf(all[^1]) : "", c);
}
async Task<Resp> Enroll(Client c, string token) => await c.Post("/api/join/confirm", new { token });
async Task<(Resp Options, string Credential)> Options(Harness h, Client c, string credId)
{
    var o = await c.Post("/api/join/passkey-options", new { });
    return (o, o.Code == 200 ? JoinCredential.Make(o.Body, credId) : "");
}
async Task<Client> ReadyToComplete(Harness h, string invite, string email, string name = "合成 太郎")
{
    var (token, c) = await StartMail(h, invite, email, name);
    Check((await Enroll(c, token)).Code == 200, "confirm成功");
    return c;
}

// ======================================================================================
// 1. 正常系と、各段階の保存内容
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var invite = "invite-ok-1"; var inviteId = await h.SeedInvite(invite, limit: 2);
    var email = Email("a");
    var c = h.NewClient();
    var s1 = await c.Post("/api/join/start", new { invite, name = "合成 太郎", reading = "ごうせい たろう", email = email.ToUpperInvariant() });
    var startBody = s1.Body;
    Check(s1.Code == 202 && !startBody.Contains(Sentinel) && !startBody.Contains("example.invalid"), "start応答は受付だけ・宛先を含まない");
    var sent = h.Mail.All; Check(sent.Length == 1 && sent[0].To == email, "確認メール1通・宛先は正規化メール");
    var token = h.Mail.TokenOf(sent[0]);
    Check(sent[0].Body.Contains($"{h.Origin}/#/account/enrollment?token={token}"), "確認リンクは設定済み公開Origin");
    var user = await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Email == email));
    Check(!user.Enabled && !user.EmailConfirmed && !user.Bootstrap && user.UserName == email && user.InvitationId == inviteId && user.DisplayName == "合成 太郎", "登録途中ユーザー（無効・未確認・UserName=正規化メール）");
    var tickets = await h.Db(d => d.EmailTickets.AsNoTracking().Where(t => t.UserId == user.Id).ToListAsync());
    Check(tickets.Count == 1 && tickets[0].Hash == Hash("join-email:" + token) && tickets[0].Hash != Hash(token) && tickets[0].Hash != token && !tickets[0].Used, "トークンは用途付きSHA-256大文字16進で保存");
    Check(tickets[0].Expires - h.Clock.Unix == 3600, "確認トークンの期限は1時間（暫定値）");
    Check(sent[0].MessageId == SemMessageId.For("join-verify", tickets[0].Id), "Message-IDは確認チケットIDから決まる");
    Check((await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == inviteId))).Uses == 0, "startでは人数を消費しない");
    Check((await h.Db(d => d.UserProfiles.AsNoTracking().SingleAsync(p => p.UserId == user.Id))).Reading == "ごうせい たろう", "読み方を保持");

    // 登録用Cookieがない間はstatus・options・completeに入れない（同一の失敗）
    var st0 = await c.Get("/api/join/status"); var anon = await h.NewClient().Get("/api/join/status");
    Check(st0.Code == 401 && st0.Body == anon.Body, "Cookie無し＝匿名と同一の失敗");
    Check((await c.Post("/api/join/passkey-options", new { })).Code == 401, "確認前はoptions不可");

    var conf = await Enroll(c, token);
    Check(conf.Code == 200 && c.HasCookie("__Host-SEM-Enrollment") && !conf.Body.Contains(Sentinel) && !conf.Body.Contains(user.Id) && conf.Json().GetProperty("displayName").GetString() == "合成 太郎", "confirm成功で限定Cookie");
    var setCookie = string.Join("\n", conf.Raw.Headers.GetValues("Set-Cookie"));
    Check(setCookie.Contains("__Host-SEM-Enrollment=") && setCookie.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase) && setCookie.Contains("secure", StringComparison.OrdinalIgnoreCase) && setCookie.Contains("httponly", StringComparison.OrdinalIgnoreCase) && !setCookie.Contains("expires=", StringComparison.OrdinalIgnoreCase) && !setCookie.Contains("max-age", StringComparison.OrdinalIgnoreCase), "限定Cookie: Strict・Secure・HttpOnly・非永続");
    var userAfterConfirm = await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id));
    Check(!userAfterConfirm.Enabled && !userAfterConfirm.EmailConfirmed, "確認だけでは有効化しない");
    var enrollRows = await h.Db(d => d.EmailTickets.AsNoTracking().Where(t => t.UserId == user.Id && !t.Used).ToListAsync());
    Check(enrollRows.Count == 1 && enrollRows[0].Expires - h.Clock.Unix == 1200, "登録用セッション行は20分（暫定値）");
    Check((await Enroll(c, token)).Code == 400, "確認トークンは一回限り");
    var status = await c.Get("/api/join/status");
    Check(status.Code == 200 && status.Json().GetProperty("stage").GetString() == "passkey-pending" && !status.Body.Contains(Sentinel) && !status.Body.Contains(user.Id), "status: 表示名・段階・期限だけ");

    // 限定セッションは業務APIに入れない
    Check((await c.Get("/api/auth/session")).Code == 401 && (await c.Get("/test/business")).Code == 401, "登録途中ユーザーは業務APIに入れない");

    var (o, cred) = await Options(h, c, "cred-a");
    Check(o.Code == 200 && c.HasCookie("__Host-SEM-EnrollmentAttempt"), "optionsとchallenge Cookie");
    var done = await c.Post("/api/join/complete", new { credential = cred });
    Check(done.Code == 200, $"complete成功 {done.Code} {done.Body}");
    var completedMail = h.Mail.All.Skip(sent.Length).ToArray();
    Check(completedMail.Length == 1 && completedMail[0].To == email && completedMail[0].Subject.Contains("登録が完了") && !completedMail[0].Body.Contains("http"), "完了で本人へ登録完了のメール1通（リンクなし）");
    var activated = await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id));
    Check(activated.Enabled && activated.EmailConfirmed && activated.SecurityStamp != user.SecurityStamp, "有効化・stamp更新");
    Check((await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == inviteId))).Uses == 1, "完了でUses+1");
    Check(await h.Db(d => d.UserPasskeys.CountAsync(p => p.UserId == user.Id)) == 1, "パスキー保存");
    // 監査（QN04＝A）：完了と同じトランザクションで1行。操作者は本人、対象は招待。メール・表示名・トークンを書かない
    var joinAudits = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.Action == JoinService.CompletedAction).ToListAsync());
    Check(joinAudits.Count == 1 && joinAudits[0].ActorId == user.Id && joinAudits[0].EntityId == JoinService.CompletedEntityPrefix + inviteId && joinAudits[0].Detail == JoinService.CompletedDetail,
        "完了で監査が1行（操作者＝本人・対象＝招待・固定文）");
    var joinAuditText = System.Text.Json.JsonSerializer.Serialize(joinAudits);
    Check(!joinAuditText.Contains("@") && !joinAuditText.Contains("合成 太郎") && !joinAuditText.Contains(Sentinel), "監査にメール・表示名・トークンを書かない");
    var session = await c.Get("/api/auth/session");
    Check(session.Code == 200 && session.Json().GetProperty("displayName").GetString() == "合成 太郎", "通常セッション発行（業務APIの認証に通る）");
    Check((await c.Get("/test/business")).Code == 200, "有効化後は業務API");
    Check((await c.Get("/api/join/status")).Code == 401 && !c.HasCookie("__Host-SEM-Enrollment"), "限定Cookieは削除され再利用不可");
    Check((await c.Post("/api/join/complete", new { credential = cred })).Code is 400 or 401 or 403, "完了の再送は拒否");

    // ---- 重複メール：応答同一・通知メール・二重アカウントなし ----
    var invite2 = "invite-dup"; await h.SeedInvite(invite2, limit: 5);
    var other = h.NewClient();
    var mailsBefore = h.Mail.All.Length;
    var dup = await other.Post("/api/join/start", new { invite = invite2, name = "別の人", reading = "べつ", email = email.ToUpperInvariant() });
    var fresh = await h.NewClient().Post("/api/join/start", new { invite = invite2, name = "別の人", reading = "べつ", email = Email("fresh") });
    Check(dup.Code == fresh.Code && dup.Body == startBody && fresh.Body == startBody, "登録済み・新規・初回で応答が同一");
    var notices = h.Mail.All.Skip(mailsBefore).ToArray();
    Check(notices.Length == 2 && notices[0].To == email && !notices[0].Body.Contains("token=") && !notices[0].Body.Contains("#/account/enrollment") && notices[0].Subject.Contains("登録済み"), "登録済み宛には通知だけ（リンク無し）");
    Check(await h.Db(d => d.Users.CountAsync(u => u.NormalizedEmail == email.ToUpperInvariant())) == 1, "二重アカウントなし");
    Check(await h.Db(d => d.EmailTickets.CountAsync(t => t.UserId == user.Id)) == 2, "登録済みユーザーへチケットを増やさない（確認+登録用の2件のまま）");
    var dup2 = await h.NewClient().Post("/api/join/start", new { invite = invite2, name = "別の人", reading = "べつ", email });
    Check(dup2.Body == startBody && h.Mail.All.Length == mailsBefore + 2, "通知の連打は同一応答のまま抑制");
    Check((await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id))).DisplayName == "合成 太郎", "登録済みユーザーを書き換えない");

    // ---- 通常セッション中の利用者はstart不可（匿名のみ）----
    c.ResetCsrf(); // 認証後のantiforgeryトークンは利用者に束縛される
    Check((await c.Post("/api/join/start", new { invite = invite2, name = "x", reading = "x", email = Email("zz") })).Code == 403, "通常セッション中は拒否");
}

// ======================================================================================
// 2. 招待の拒否（開始時・確認時・完了直前）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var now = h.Clock.Unix;
    await h.SeedInvite("inv-expired", expires: now - 1);
    await h.SeedInvite("inv-full", limit: 1, uses: 1);
    await h.SeedInvite("inv-disabled", disabled: true);
    await h.SeedInvite("inv-revoked", revokedAt: now - 10);
    await h.SeedInvite("inv-zero", limit: 0);
    var users0 = await h.Db(d => d.Users.CountAsync());
    string? first = null;
    foreach (var bad in new[] { "inv-expired", "inv-full", "inv-disabled", "inv-revoked", "inv-zero", "inv-unknown" })
    {
        var r = await h.NewClient().Post("/api/join/start", new { invite = bad, name = "合成", reading = "ごうせい", email = Email("rej") });
        first ??= r.Body;
        Check(r.Code == 400 && r.Body == first && !r.Body.Contains(Sentinel), $"開始時に拒否（理由を区別しない）: {bad}");
    }
    Check(h.Mail.All.Length == 0 && await h.Db(d => d.Users.CountAsync()) == users0 && await h.Db(d => d.EmailTickets.CountAsync()) == 0, "拒否ではメールもユーザーも作らない");

    // 確認時の再確認：startの後に失効→confirmは拒否（チケットは消費されない）
    var inv = await h.SeedInvite("inv-late-revoked", limit: 3);
    var (token, c) = await StartMail(h, "inv-late-revoked", Email("late"));
    await h.Db(d => d.Invitations.Where(i => i.Id == inv).ExecuteUpdateAsync(u => u.SetProperty(i => i.RevokedAt, h.Clock.Unix)));
    Check((await Enroll(c, token)).Code == 400, "確認時に緊急失効を拒否");
    Check(!await h.Db(d => d.EmailTickets.AnyAsync(t => t.Used)), "拒否した確認はチケットを消費しない");
    await h.Db(d => d.Invitations.Where(i => i.Id == inv).ExecuteUpdateAsync(u => u.SetProperty(i => i.RevokedAt, (long?)null)));
    Check((await Enroll(c, token)).Code == 200, "失効が解けた場合は同じチケットで進める");

    // 完了直前：各理由で拒否し、何も変えない
    async Task Pre(string label, string invite, Func<ApplicationDbContext, string, Task> mutate, Func<Resp, bool>? statusOk = null)
    {
        var id = await h.SeedInvite(invite, limit: 5);
        var cl = await ReadyToComplete(h, invite, Email(label));
        var (o, cred) = await Options(h, cl, "cred-" + label);
        Check(o.Code == 200, label + " options");
        await h.Db(d => mutate(d, id));
        var po = await cl.Post("/api/join/passkey-options", new { });
        Check(po.Code == 401, $"passkey-options は招待が使えなければ従来どおり401: {label} {po.Code}");
        var st = await cl.Get("/api/join/status");
        var res = await cl.Post("/api/join/complete", new { credential = cred });
        var u = await h.Db(d => d.Users.AsNoTracking().SingleAsync(x => x.Email == Email(label)));
        // status は入口で招待を確認して401、complete は入口で招待を見ず Tx 内の最終判定で400（到着順に依らず一様）。
        Check(st.Code == 401 && res.Code == 400, $"完了直前に拒否: {label} status={st.Code} complete={res.Code}");
        Check(!u.Enabled && !u.EmailConfirmed && await h.Db(d => d.UserPasskeys.CountAsync(p => p.UserId == u.Id)) == 0 && (await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == id))).Uses is 0 or 5, $"拒否では何も変えない: {label}");
        Check((await cl.Get("/api/auth/session")).Code == 401, "通常セッションは発行されない: " + label);
    }
    await Pre("expire", "inv-pre-expire", (d, id) => d.Invitations.Where(i => i.Id == id).ExecuteUpdateAsync(u => u.SetProperty(i => i.Expires, h.Clock.Unix - 1)));
    await Pre("full", "inv-pre-full", (d, id) => d.Invitations.Where(i => i.Id == id).ExecuteUpdateAsync(u => u.SetProperty(i => i.Uses, 5)));
    await Pre("disabled", "inv-pre-disabled", (d, id) => d.Invitations.Where(i => i.Id == id).ExecuteUpdateAsync(u => u.SetProperty(i => i.Disabled, true)));
    await Pre("revoked", "inv-pre-revoked", (d, id) => d.Invitations.Where(i => i.Id == id).ExecuteUpdateAsync(u => u.SetProperty(i => i.RevokedAt, h.Clock.Unix)));
}

// ======================================================================================
// 3. 再送抑制・再startによる旧チケット失効・期限・用途分離
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    await h.SeedInvite("inv-r", limit: 9);
    var email = Email("resend");
    var tokens = new List<string>();
    for (var i = 0; i < 3; i++) tokens.Add((await StartMail(h, "inv-r", email, "名前" + i)).Token);
    Check(tokens.All(t => t.Length > 0) && tokens.Distinct().Count() == 3, "3回までは送信");
    Check(await h.Db(d => d.Users.CountAsync(u => u.Email == email)) == 1, "同じ登録途中ユーザーを再利用（二重アカウントなし）");
    var u = await h.Db(d => d.Users.AsNoTracking().SingleAsync(x => x.Email == email));
    Check(u.DisplayName == "名前2", "再startで表示名を更新");
    var fourth = await h.NewClient().Post("/api/join/start", new { invite = "inv-r", name = "x", reading = "x", email });
    Check(fourth.Code == 202 && h.Mail.All.Length == 3 && await h.Db(d => d.EmailTickets.CountAsync(t => t.UserId == u.Id)) == 3, "4回目は同一応答のまま送信しない");
    Check((await Enroll(h.NewClient(), tokens[0])).Code == 400 && (await Enroll(h.NewClient(), tokens[1])).Code == 400, "新しい確認で旧トークンは失効");
    h.Clock.Now += TimeSpan.FromMinutes(61);
    var again = await StartMail(h, "inv-r", email);
    Check(again.Token.Length > 0 && h.Mail.All.Length == 4, "1時間後は再び送信できる");
    Check((await Enroll(h.NewClient(), tokens[2])).Code == 400, "期限切れ・失効済みトークンは拒否");

    // 登録用セッションの期限（延長なし）
    var c = await ReadyToComplete(h, "inv-r", Email("exp"));
    var (o, cred) = await Options(h, c, "cred-exp");
    h.Clock.Now += TimeSpan.FromMinutes(21);
    Check((await c.Get("/api/join/status")).Code == 401 && (await c.Post("/api/join/complete", new { credential = cred })).Code == 401, "登録用セッションは20分で失効");
    Check(!(await h.Db(d => d.Users.AsNoTracking().SingleAsync(x => x.Email == Email("exp")))).Enabled, "期限切れでは有効化しない");

    // 確認トークンの期限
    var (t1, c1) = await StartMail(h, "inv-r", Email("tokexp"));
    h.Clock.Now += TimeSpan.FromSeconds(3601);
    Check((await Enroll(c1, t1)).Code == 400, "確認トークンは1時間で失効");

    // 用途の取り違え
    var (t2, c2) = await StartMail(h, "inv-r", Email("purpose"));
    var uid = (await h.Db(d => d.Users.AsNoTracking().SingleAsync(x => x.Email == Email("purpose")))).Id;
    var stamp = (await h.Db(d => d.Users.AsNoTracking().SingleAsync(x => x.Id == uid))).SecurityStamp!;
    using (var scope = h.App.Services.CreateScope())
    {
        var join = scope.ServiceProvider.GetRequiredService<JoinService>();
        Check(await join.ValidateAsync(new JoinEnrollmentClaims(uid, t2, stamp), default) is null, "join-emailトークンをjoin-enrollとして使えない");
    }
    var nonce = "forged-enroll-nonce-0123456789";
    await h.Db(async d => { d.EmailTickets.Add(new EmailTicket { UserId = uid, Hash = Hash("join-enroll:" + nonce), Expires = h.Clock.Unix + 600 }); await d.SaveChangesAsync(); });
    Check((await Enroll(c2, nonce)).Code == 400, "join-enrollのnonceをjoin-emailとして使えない");
    using (var scope = h.App.Services.CreateScope())
    {
        var join = scope.ServiceProvider.GetRequiredService<JoinService>();
        Check(await join.ValidateAsync(new JoinEnrollmentClaims(uid, nonce, stamp), default) is not null, "（対照）正しい用途なら通る");
        Check(await join.ValidateAsync(new JoinEnrollmentClaims(uid, nonce, "old-stamp"), default) is null, "stampが違うセッションは拒否");
    }
    // 並行confirm：1件だけ成功
    var (t3, _) = await StartMail(h, "inv-r", Email("par"));
    var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => h.NewClient().Post("/api/join/confirm", new { token = t3 })));
    Check(replies.Count(r => r.Code == 200) == 1 && replies.Count(r => r.Code == 400) == 7, "8並行confirmで成功は1件だけ");

    // 他の状態のユーザーは再利用・通知の対象にしない
    await h.Db(async d =>
    {
        d.Users.Add(new ApplicationUser { Id = "boot", UserName = Email("boot"), NormalizedUserName = Email("boot").ToUpperInvariant(), Email = Email("boot"), NormalizedEmail = Email("boot").ToUpperInvariant(), Bootstrap = true, SecurityStamp = "s", DisplayName = "初期" });
        d.Users.Add(new ApplicationUser { Id = "susp", UserName = Email("susp"), NormalizedUserName = Email("susp").ToUpperInvariant(), Email = Email("susp"), NormalizedEmail = Email("susp").ToUpperInvariant(), EmailConfirmed = true, Enabled = false, SecurityStamp = "s", DisplayName = "停止" });
        await d.SaveChangesAsync();
    });
    var mails = h.Mail.All.Length; var tix = await h.Db(d => d.EmailTickets.CountAsync());
    foreach (var e in new[] { Email("boot"), Email("susp") })
        Check((await h.NewClient().Post("/api/join/start", new { invite = "inv-r", name = "x", reading = "x", email = e })).Body == fourth.Body, "初期管理者・停止中も同一応答");
    Check(h.Mail.All.Length == mails && await h.Db(d => d.EmailTickets.CountAsync()) == tix && (await h.Db(d => d.Users.AsNoTracking().SingleAsync(x => x.Id == "boot"))).DisplayName == "初期", "初期管理者・停止中は何も変えず送らない");
}

// ======================================================================================
// 4. 並行complete・ロールバック・WebAuthn境界の拒否
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var rounds = int.TryParse(Environment.GetEnvironmentVariable("SEM_JOIN_CAP1_ROUNDS"), out var rr) && rr > 0 ? rr : 3;
    for (var round = 0; round < rounds; round++)
    {
        var invite = "inv-cap1-" + round; var id = await h.SeedInvite(invite, limit: 1);
        var a = await ReadyToComplete(h, invite, Email($"p{round}a")); var b = await ReadyToComplete(h, invite, Email($"p{round}b"));
        var (oa, ca) = await Options(h, a, $"cred-p{round}a"); var (ob, cb) = await Options(h, b, $"cred-p{round}b");
        var results = await Task.WhenAll(a.Post("/api/join/complete", new { credential = ca }), b.Post("/api/join/complete", new { credential = cb }));
        Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 400) == 1, $"容量1に2人同時完了→成功は1人 round{round}: {string.Join(",", results.Select(r => r.Code))}（本文: {string.Join(" | ", results.Select(r => r.Code + ' ' + r.Body))}。completeの入口は招待の満員を見ないので401にはならない）");
        Check((await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == id))).Uses == 1, "Usesは1");
        Check(await h.Db(d => d.Users.CountAsync(u => (u.Email == Email($"p{round}a") || u.Email == Email($"p{round}b")) && u.Enabled)) == 1, "有効化は1人だけ");
        var loserEmail = results[0].Code == 200 ? Email($"p{round}b") : Email($"p{round}a");
        var loser = await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Email == loserEmail));
        Check(!loser.EmailConfirmed && await h.Db(d => d.UserPasskeys.CountAsync(p => p.UserId == loser.Id)) == 0 && await h.Db(d => d.EmailTickets.CountAsync(t => t.UserId == loser.Id && !t.Used)) == 1, "敗者は全体が巻き戻る（登録用セッションも未消費）");
    }

    // 決定的な回帰：勝者の完了後に敗者を送る（入口で満員を見て401になっていた到着順）→ 必ず400で何も変えない
    {
        var invL = "inv-late-loser"; var idL = await h.SeedInvite(invL, limit: 1);
        var w = await ReadyToComplete(h, invL, Email("lw")); var l = await ReadyToComplete(h, invL, Email("ll"));
        var (_, cw) = await Options(h, w, "cred-lw"); var (_, cl2) = await Options(h, l, "cred-ll");
        Check((await w.Post("/api/join/complete", new { credential = cw })).Code == 200, "勝者の完了");
        var late = await l.Post("/api/join/complete", new { credential = cl2 });
        Check(late.Code == 400, $"勝者のコミット後に敗者が完了→必ず400: {late.Code} {late.Body}");
        var lu = await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Email == Email("ll")));
        Check(!lu.Enabled && !lu.EmailConfirmed && await h.Db(d => d.UserPasskeys.CountAsync(p => p.UserId == lu.Id)) == 0 && (await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == idL))).Uses == 1, "敗者は何も変わらずUsesは1");
        Check((await l.Get("/api/join/status")).Code == 401 && (await l.Post("/api/join/passkey-options", new { })).Code == 401, "status／passkey-optionsは満員で従来どおり401");

        // stamp違い・消費済みセッションのcompleteは従来どおり401（招待は使える状態）
        var inv401 = await h.SeedInvite("inv-401", limit: 5);
        var sc = await ReadyToComplete(h, "inv-401", Email("s401")); var (_, cs) = await Options(h, sc, "cred-s401");
        await h.Db(d => d.Users.Where(u => u.Email == Email("s401")).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, "rotated-stamp")));
        Check((await sc.Post("/api/join/complete", new { credential = cs })).Code == 401, "stamp違いのcompleteは401");
        var peer = await ReadyToComplete(h, "inv-401", Email("o401")); var (_, cp) = await Options(h, peer, "cred-o401");
        Check((await sc.Post("/api/join/complete", new { credential = cp })).Code == 401, "他人のcredentialを自分のセッションで送っても401（自分のセッションは無効）");
        var (_, cp2) = await Options(h, peer, "cred-o401b");
        Check((await peer.Post("/api/join/complete", new { credential = cp2 })).Code == 200, "（対照）招待が使える状態の別セッションは完了できる");
        Check((await peer.Post("/api/join/complete", new { credential = cp2 })).Code != 200, "完了済みセッションの再送は成功しない");
        Check((await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == inv401))).Uses == 1, "401の試行ではUsesを消費しない");
    }

    // ロールバック：Uses更新だけ0行（SQLiteトリガーでRAISE(IGNORE)）→ 有効化・チケット消費も戻る
    var inv = await h.SeedInvite("inv-rb", limit: 3);
    var c = await ReadyToComplete(h, "inv-rb", Email("rb"));
    var user = await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Email == Email("rb")));
    await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER join_check_ignore BEFORE UPDATE OF Uses ON Invitations BEGIN SELECT RAISE(IGNORE); END;"));
    var (o1, cred1) = await Options(h, c, "cred-rb1");
    Check((await c.Post("/api/join/complete", new { credential = cred1 })).Code == 400, "条件付きUPDATEが0行なら失敗");
    async Task<bool> Untouched() => !(await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id))).Enabled &&
        !(await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id))).EmailConfirmed &&
        await h.Db(d => d.UserPasskeys.CountAsync(p => p.UserId == user.Id)) == 0 &&
        await h.Db(d => d.EmailTickets.CountAsync(t => t.UserId == user.Id && !t.Used)) == 1 &&
        (await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == inv))).Uses == 0 &&
        await h.Db(d => d.Audits.CountAsync(a => a.ActorId == user.Id)) == 0; // 監査も戻る
    Check(await Untouched(), "有効化・チケット消費・監査を含め全体を巻き戻す");
    await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER join_check_ignore;"));
    // パスキー保存の失敗（ABORT）でも全体を戻す
    await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER join_check_abort BEFORE INSERT ON AspNetUserPasskeys BEGIN SELECT RAISE(ABORT, 'synthetic'); END;"));
    var (o2, cred2) = await Options(h, c, "cred-rb2");
    Check((await c.Post("/api/join/complete", new { credential = cred2 })).Code == 400 && await Untouched(), "パスキー保存の失敗でも全体を巻き戻す");
    await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER join_check_abort;"));
    var (o3, cred3) = await Options(h, c, "cred-rb3");
    Check((await c.Post("/api/join/complete", new { credential = cred3 })).Code == 200, "巻き戻した登録用セッションは、あらためて完了できる");

    // 標準検証・UV・userEntity・challenge束縛
    var invite2 = "inv-sec"; await h.SeedInvite(invite2, limit: 20);
    var s = await ReadyToComplete(h, invite2, Email("sec")); var other = await ReadyToComplete(h, invite2, Email("sec2"));
    var secUser = (await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Email == Email("sec")))).Id;
    async Task<bool> SecUntouched() => !(await h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == secUser))).Enabled && await h.Db(d => d.UserPasskeys.CountAsync(p => p.UserId == secUser)) == 0;
    var noOptions = await s.Post("/api/join/complete", new { credential = JoinCredential.MakeWithChallenge("never-issued", "cred-x") });
    Check(noOptions.Code == 400 && await SecUntouched(), "options無し（challenge Cookie無し）は拒否");
    var (_, otherCred) = await Options(h, other, "cred-other"); // 別セッションのchallenge
    var (os, _) = await Options(h, s, "cred-s0");
    Check((await s.Post("/api/join/complete", new { credential = otherCred })).Code == 400 && await SecUntouched(), "他セッションのchallengeは転用不可");
    h.Passkeys.Reject = true; var (_, c1) = await Options(h, s, "cred-s1");
    Check((await s.Post("/api/join/complete", new { credential = c1 })).Code == 400 && await SecUntouched(), "標準検証の失敗は拒否"); h.Passkeys.Reject = false;
    h.Passkeys.NotUserVerified = true; var (_, c2) = await Options(h, s, "cred-s2");
    Check((await s.Post("/api/join/complete", new { credential = c2 })).Code == 400 && await SecUntouched(), "UV無しは拒否"); h.Passkeys.NotUserVerified = false;
    h.Passkeys.WrongUser = true; var (_, c3) = await Options(h, s, "cred-s3");
    Check((await s.Post("/api/join/complete", new { credential = c3 })).Code == 400 && await SecUntouched(), "UserEntity.Id不一致は拒否"); h.Passkeys.WrongUser = false;
    var (_, c4) = await Options(h, s, "cred-s4");
    Check((await s.Post("/api/join/complete", new { credential = c4 })).Code == 200, "（対照）正しい完了");
    Check((await s.Post("/api/join/complete", new { credential = c4 })).Code != 200, "同じcredentialの再送は成功しない");
}

// ======================================================================================
// 5. メール未設定（503・DB無変更）／送信失敗／漏えい
// ======================================================================================
foreach (var mode in new[] { MailMode.Disabled, MailMode.Missing })
{
    await using var h = await Harness.StartAsync(mail: mode);
    var id = await h.SeedInvite("inv-nomail", limit: 3);
    var before = (await h.Db(d => d.Users.CountAsync()), await h.Db(d => d.EmailTickets.CountAsync()), await h.Db(d => d.UserProfiles.CountAsync()));
    var r = await h.NewClient().Post("/api/join/start", new { invite = "inv-nomail", name = "合成", reading = "ごうせい", email = Email("nomail") });
    var existing = await h.NewClient().Post("/api/join/start", new { invite = "inv-nomail", name = "合成", reading = "ごうせい", email = Email("nomail2") });
    Check(r.Code == 503 && existing.Body == r.Body && !r.Body.Contains(Sentinel), $"メール未設定は503（{mode}）・宛先に依らず同一");
    Check(before == (await h.Db(d => d.Users.CountAsync()), await h.Db(d => d.EmailTickets.CountAsync()), await h.Db(d => d.UserProfiles.CountAsync())) && (await h.Db(d => d.Invitations.AsNoTracking().SingleAsync(i => i.Id == id))).Uses == 0, $"メール未設定ではDB無変更（{mode}）");
}
await using (var h = await Harness.StartAsync())
{
    await h.SeedInvite("inv-leak", limit: 10);
    var secretMail = Email("leak");
    h.Mail.Throw = true;
    var r = await h.NewClient().Post("/api/join/start", new { invite = "inv-leak", name = "合成 漏えい", reading = "ろうえい", email = secretMail });
    Check(r.Code == 202 && !r.Body.Contains(Sentinel), "送信器が例外でも応答は同一・取り消さない");
    Check(await h.Db(d => d.Users.CountAsync(u => u.Email == secretMail)) == 1 && await h.Db(d => d.EmailTickets.CountAsync()) == 1, "送信失敗でも登録途中の状態は残る（再試行可能）");
    h.Mail.Throw = false; h.Mail.Outcome = EmailSendOutcome.TransientFailure;
    Check((await h.NewClient().Post("/api/join/start", new { invite = "inv-leak", name = "合成 漏えい", reading = "ろうえい", email = secretMail })).Code == 202, "送信失敗の結果でも同一応答");
    h.Mail.Outcome = EmailSendOutcome.Accepted;
    var c = await ReadyToComplete(h, "inv-leak", Email("leak2"));
    var (o, cred) = await Options(h, c, "credential-sentinel-id-77");
    await c.Post("/api/join/complete", new { credential = cred });
    await c.Post("/api/join/complete", new { credential = "not-json" });
    await h.NewClient().Post("/api/join/confirm", new { token = "token-sentinel-xyz" });
    var logs = h.Logs.Text;
    var tokens = h.Mail.All.Select(m => h.Mail.TokenOf(m)).Where(t => t.Length > 0).ToList();
    Check(tokens.Count >= 2 && tokens.All(t => !logs.Contains(t)), "ログに確認トークンが出ない");
    Check(!logs.Contains(Sentinel) && !logs.Contains("example.invalid") && !logs.Contains("credential-sentinel-id-77") && !logs.Contains("token-sentinel-xyz") && !logs.Contains("inv-leak") && !logs.Contains("合成 漏えい"), "ログに宛先・招待・資格情報・名前が出ない（例外本文を含む）");
    Check(logs.Contains("SEM_JOIN_BOUNDARY") && logs.Contains("SEM_JOIN_MAIL"), "診断は残る（秘密値なし）");
}

// ======================================================================================
// 6. 境界（Origin・CSRF・メソッド・本文上限・形式）とレート制限
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    await h.SeedInvite("inv-b", limit: 10);
    var good = JsonSerializer.Serialize(new { invite = "inv-b", name = "合成", reading = "ごうせい", email = Email("b") });
    var c = h.NewClient();
    Check((await c.Send(HttpMethod.Get, "/api/join/start", sendOrigin: false, csrfHeader: false)).Code == 405, "startはGET不可");
    Check((await c.Send(HttpMethod.Post, "/api/join/status", "{}")).Code == 405, "statusはPOST不可");
    Check((await c.Send(HttpMethod.Post, "/api/join/start?x=1", good)).Code == 400 && (await c.Get("/api/join/status?x=1")).Code == 400, "クエリ文字列は拒否");
    Check((await c.Send(HttpMethod.Post, "/api/join/nothing", "{}")).Code == 404, "未知の操作は404");
    Check((await c.Send(HttpMethod.Post, "/api/join/start", good, sendOrigin: false)).Code == 403, "Origin無しは拒否");
    Check((await c.Send(HttpMethod.Post, "/api/join/start", good, origin: "https://evil.example.invalid")).Code == 403, "Origin不一致は拒否");
    Check((await c.Send(HttpMethod.Post, "/api/join/start", good, origin: h.Origin + "/")).Code == 403, "Originは完全一致");
    Check((await c.Send(HttpMethod.Post, "/api/join/start", good, csrfHeader: false)).Code == 400, "CSRFヘッダー無しは拒否");
    using (var bad = new HttpRequestMessage(HttpMethod.Post, "/api/join/start") { Content = new StringContent(good, Encoding.UTF8, "application/json") })
    {
        bad.Headers.TryAddWithoutValidation("Origin", h.Origin); bad.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", "forged-token");
        Check((int)(await c.Http.SendAsync(bad)).StatusCode == 400, "偽CSRFトークンは拒否");
    }
    Check((await c.Send(HttpMethod.Post, "/api/join/start", good, contentType: "text/plain")).Code == 415, "JSON以外は415");
    Check((await c.Send(HttpMethod.Post, "/api/join/start", new string('a', 4097))).Code is 413 or 415, "本文上限(4KiB)超過は拒否");
    Check((await c.Send(HttpMethod.Post, "/api/join/start", JsonSerializer.Serialize(new { invite = "inv-b", name = "合成", reading = "ごうせい", email = Email("b"), pad = new string('a', 4200) }))).Code == 413, "start本文は4KiB上限");
    Check((await c.Send(HttpMethod.Post, "/api/join/complete", JsonSerializer.Serialize(new { credential = new string('a', 70_000) }))).Code == 413, "complete本文は64KiB上限");
    Check((await c.Send(HttpMethod.Post, "/api/join/start", "{broken")).Code == 400, "壊れたJSONは拒否");
    Check((await c.Send(HttpMethod.Post, "/api/join/start", "﻿" + good)).Code == 400, "BOMは拒否");
    Check((await c.Post("/api/join/start", new { invite = "inv-b", name = "合成", reading = "ごうせい", email = Email("b"), extra = "x" })).Code == 400, "余分なプロパティは拒否");
    Check((await c.Post("/api/join/start", new { invite = "inv-b", name = "合成", email = Email("b") })).Code == 400, "不足は拒否");
    Check((await c.Send(HttpMethod.Post, "/api/join/start", """{"invite":"inv-b","name":1,"reading":"x","email":"a@example.invalid"}""")).Code == 400, "文字列以外は拒否");
    foreach (var badEmail in new[] { "not-an-email", "a@b", "a b@example.invalid", new string('a', 250) + "@example.invalid", "a@example.invalid\r\nBcc: x@example.invalid" })
        Check((await c.Post("/api/join/start", new { invite = "inv-b", name = "合成", reading = "ごうせい", email = badEmail })).Code == 400, "不正なメールは拒否");
    Check((await c.Post("/api/join/start", new { invite = "inv-b", name = new string('あ', 61), reading = "ごうせい", email = Email("b") })).Code == 400 && h.Mail.All.Length == 0, "名前の長さ上限");
    Check((await c.Post("/api/join/start", new { invite = "inv-b", name = "合成", reading = "ごうせい", email = Email("b") })).Code == 202, "（対照）正しい入力");
}
await using (var h = await Harness.StartAsync(o => { o.StartPermitLimit = 2; o.StartWindow = TimeSpan.FromMinutes(10); }))
{
    await h.SeedInvite("inv-rate", limit: 10);
    var codes = new List<int>();
    for (var i = 0; i < 3; i++) codes.Add((await h.NewClient().Post("/api/join/start", new { invite = "inv-rate", name = "合成", reading = "ごうせい", email = Email("rate" + i) })).Code);
    Check(codes.SequenceEqual([202, 202, 429]), "レート制限 sem-join（startはIP別）: " + string.Join(",", codes));
    Check((await h.NewClient().Get("/api/join/status")).Code == 401, "start以外は別枠");
}

Console.WriteLine($"招待登録（ドメイン層＋API）: {checks}検査成功。合成データ・一時SQLite・loopbackのみ。");
Console.WriteLine("注意: パスキーの暗号検証（署名・challenge・Origin・RP）は固定結果の差し替え境界で代替した。標準Identityを呼ぶ実装が既定であることだけを検査している。実暗号検証は後続PR②のブラウザー検査（CDP仮想認証器）で確認する。");
