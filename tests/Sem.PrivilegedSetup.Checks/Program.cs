using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Hosting;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static T;

// ホスト運用者限定の特権初期設定（WP05 PR③a：運用者コマンド＋発行済みトークンを消費するだけの公開API）の合成検査。
// 実DB・実鍵・実メール・実個人情報には触れない（example.invalid・一時ディレクトリの合成DB／鍵・loopback）。偽の時計（TimeProvider）を使う。
// 注意: パスキーの暗号検証（署名・challenge・Origin・RP）はここでは固定結果の差し替え境界（IPasskeyEnrollment／IPasskeyReauthentication）で代替する。
//       標準Identityを呼ぶ実装が既定であることだけを検査し、実暗号検証はPR④の仮想認証器（CDP）のブラウザー検査で確認する。
int checks = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception("検査失敗: " + label); checks++; }
var collected = new List<string>(); // 応答・DB・ログ・コマンド出力へ出てはいけない秘密（トークン・challenge・新しいCredential ID）
var bodies = new List<string>();     // 観測した応答本文
const string Uniform = "初期設定のリンクは無効、期限切れ、または使用済みです。";

// ---- 共通 ----
Task<ApplicationUser?> UserOf(Harness h, string email) => h.Db(d => d.Users.AsNoTracking().SingleOrDefaultAsync(u => u.NormalizedEmail == email.ToUpperInvariant()));
Task<ApplicationUser> UserById(Harness h, string id) => h.Db(d => d.Users.AsNoTracking().SingleAsync(u => u.Id == id));
Task<int> KeyCount(Harness h, string userId) => h.Db(d => d.UserPasskeys.CountAsync(p => p.UserId == userId));
Task<SiteState?> Site(Harness h) => h.Db(d => d.SiteStates.AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1));
Task<int> Specials(Harness h) => h.Db(d => d.Users.CountAsync(u => u.IsAdmin || u.Bootstrap));
Task<int> UserCount(Harness h) => h.Db(d => d.Users.CountAsync(u => u.Id != "synthetic-owner")); // 合成の設定者（DBの有効設定の作成者）は数えない
Task<List<EmailTicket>> Tickets(Harness h) => h.Db(d => d.EmailTickets.AsNoTracking().OrderBy(t => t.Hash).ToListAsync());
async Task<string> Snap(Harness h, string userId) => await h.Db(async d =>
{
    var u = await d.Users.AsNoTracking().SingleAsync(x => x.Id == userId);
    var s = await d.SiteStates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1);
    var tickets = await d.EmailTickets.AsNoTracking().OrderBy(t => t.Hash).ToListAsync();
    return string.Join("|", u.Enabled, u.EmailConfirmed, u.IsAdmin, u.Bootstrap, u.SecurityStamp, u.ConcurrencyStamp, u.Email, await d.UserPasskeys.CountAsync(p => p.UserId == userId),
        s?.Initialized, s?.PendingAdminId, s?.PendingUntil, await d.Users.CountAsync(u => u.Id != "synthetic-owner"), string.Join(",", tickets.Select(t => $"{t.Hash}:{t.Used}:{t.Expires}")));
});
IEnumerable<string> SetCookies(Resp r) => r.Raw.Headers.TryGetValues("Set-Cookie", out var v) ? v : [];
string TokenFromLastMail(Harness h, string email) { var t = RecordingMail.TokenOf(h.Mail.All.Last(m => m.To == email && m.Body.Contains("token="))); collected.Add(t); return t; }
void Quiet(Harness h, CmdResult r, string label, params string[] also)
{
    var text = r.All;
    var secrets = collected.Concat(also).Concat([Sentinel, "example.invalid", h.Dir, h.DbPath, h.Keys, h.Backup, "SMTP failed", "@"]).Distinct();
    foreach (var s in secrets) Check(!text.Contains(s, StringComparison.Ordinal), $"{label}: コマンド出力にメール・トークン・パス・例外本文が出ない");
}
async Task<Ctx> Issued(Harness h, string tag, string? name = null)
{
    var email = T.Email(tag);
    var r = await h.Setup(email, name ?? "合成 管理者");
    Check(r.Code == 0, $"運用者コマンド（{tag}）が成功 {r.All}");
    var u = await UserOf(h, email);
    return new Ctx(h, email, TokenFromLastMail(h, email), u!.Id, h.NewClient());
}
Task<Resp> Confirm(Client u, string token) => u.Post(R + "confirm", new { token });
async Task<(Resp Resp, string Options, string Challenge)> Options(Client u)
{
    var r = await u.Post(R + "passkey-options", new { });
    if (r.Code != 200) return (r, "", "");
    var challenge = JsonDocument.Parse(r.Body).RootElement.GetProperty("challenge").GetString()!; collected.Add(challenge);
    return (r, r.Body, challenge);
}
Task<Resp> CompleteWith(Client u, string options, string newId) => u.Post(R + "complete", new { credential = Cred.Attestation(options, newId) });
async Task<Resp> Full(Ctx x, string newId)
{
    var c = await Confirm(x.U, x.Token); Check(c.Code == 200, $"confirm {c.Code} {c.Body}");
    var o = await Options(x.U); Check(o.Resp.Code == 200, $"options {o.Resp.Code}");
    collected.Add(newId);
    var r = await CompleteWith(x.U, o.Options, newId); bodies.Add(r.Body);
    return r;
}
async Task InsertTicket(Harness h, string userId, string hash, long expires) =>
    await h.Db(async d => { d.EmailTickets.Add(new EmailTicket { UserId = userId, Hash = hash, Expires = expires }); await d.SaveChangesAsync(); });

// ======================================================================================
// 0. 既定は標準Identity・サービス登録・暫定値・運用者コマンドはHTTPに存在しない
// ======================================================================================
{
    var services = new ServiceCollection().AddLogging().AddSemNativeAuthentication(new AuthenticationSettings("https://x.example.invalid", Path.Combine(Path.GetTempPath(), "sem-privsetup-di-" + Guid.NewGuid().ToString("N"))));
    var e = services.Single(x => x.ServiceType == typeof(IPasskeyEnrollment));
    Check(e.ImplementationType == typeof(IdentityPasskeyEnrollment) && e.Lifetime == ServiceLifetime.Scoped, "DIの既定のattestation検証は標準Identityを呼ぶ実装");
    Check(typeof(HostOperator).Assembly.GetTypes().All(t => t.IsInterface || !typeof(IPasskeyEnrollment).IsAssignableFrom(t)) &&
          typeof(PrivilegedSetupService).Assembly.GetTypes().All(t => t.IsInterface || !typeof(IPasskeyEnrollment).IsAssignableFrom(t) || t == typeof(IdentityPasskeyEnrollment)), "製品assemblyに検査用の固定attestation実装を含めない");
    Check(services.Any(x => x.ServiceType == typeof(PrivilegedSetupService) && x.Lifetime == ServiceLifetime.Scoped), "公開API側のサービスの登録");
    Check(!services.Any(x => x.ServiceType.Name.Contains("Operator") || x.ImplementationType?.Name.Contains("Operator") == true), "運用者側の型はDIに登録されない（HTTPから解決できない）");
    var asm = typeof(PrivilegedSetupService).Assembly;
    Check(!asm.GetReferencedAssemblies().Any(a => a.Name == "Sem.Hosting") && asm.GetTypes().All(t => t.Name is not ("HostOperator" or "PrivilegedSetupOperator" or "PrivilegedSetupIssue")),
        "HTTPの境界を持つSem.Authenticationは運用者コマンド（Sem.Hosting）を参照できず、作成・発行の型も持たない");
    var o = new PrivilegedSetupOptions();
    Check(o.TokenLifetime == TimeSpan.FromHours(1) && o.GrantLifetime == TimeSpan.FromMinutes(10), "暫定値: 確認リンク1時間・グラント10分");
    var tokenHash = AuthenticationSession.Hash(PrivilegedSetupService.TokenPurpose + "x");
    Check(new[] { EmailChangeService.TokenPurpose, AccountPasskeyService.EmailTokenPurpose, JoinService.EmailPurpose, JoinService.EnrollmentPurpose, PasskeyRecoveryService.TokenPurpose, PasskeyRecoveryCompletionService.GrantPurpose, PrivilegedSetupService.GrantPurpose }
        .All(p => AuthenticationSession.Hash(p + "x") != tokenHash) &&
        AuthenticationSession.Hash(PrivilegedSetupService.GrantPurpose + "x") != tokenHash, "確認トークン・グラントの用途接頭辞は他フローと分離");
    Check(PrivilegedSetupEndpoints.SetupScheme == "SEM.Setup" && PrivilegedSetupEndpoints.SetupCookieName == "__Host-SEM-Setup", "限定スキーム・Cookie名（招待登録・復旧とは別）");
}

// ======================================================================================
// 1. 運用者コマンド：拒否（デモ・引数・確認なし・状態・入力・メール設定・DBなし・アプリ起動中）
// ======================================================================================
{
    // デモ配置（ProductSettings.Loadがnull）では動かない。何も作らない。
    var o = new StringWriter(); var e = new StringWriter();
    var code = await HostOperator.RunAsync(["setup-privileged", "--email", T.Email("demo"), "--display-name", "合成", "--confirm"], _ => null, o, e);
    Check(code == 1 && e.ToString().Trim() == "SEM_HOST_OPERATOR_REJECTED reason=demo" && o.ToString().Length == 0, "demo（設定なし）では拒否");
    var mixed = new Dictionary<string, string> { ["SEM_AUTH_ORIGIN"] = "https://localhost:1" };
    e = new StringWriter();
    code = await HostOperator.RunAsync(["setup-privileged", "--email", T.Email("demo"), "--display-name", "合成", "--confirm"], k => mixed.GetValueOrDefault(k), new StringWriter(), e);
    Check(code == 1 && e.ToString().Trim() == "SEM_HOST_OPERATOR_REJECTED reason=configuration", "demoへ実配置値が混在した設定は拒否");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    var mail0 = h.Mail.All.Length;
    async Task Rejected(string reason, string label, params string[] args)
    {
        var before = Directory.GetDirectories(h.Backup).Length;
        var r = await h.Cmd(args);
        Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=" + reason && r.Out.Length == 0, $"{label}: 拒否（{reason}）{r.All}");
        Quiet(h, r, label);
        Check(await UserCount(h) == 0 && await Site(h) is null && (await Tickets(h)).Count == 0 && h.Mail.All.Length == mail0, $"{label}: 何も作らず・メールも送らない");
        Check(Directory.GetDirectories(h.Backup).Length == before, $"{label}: 入力検査の拒否ではDBへ触れず保全も作らない");
    }
    var email = T.Email("rej");
    await Rejected("usage", "引数なし");
    await Rejected("usage", "未知のコマンド", "nope", "--email", email, "--display-name", "合成", "--confirm");
    await Rejected("usage", "未知の引数", "setup-privileged", "--email", email, "--display-name", "合成", "--confirm", "--force");
    await Rejected("usage", "値の欠落", "setup-privileged", "--email");
    await Rejected("usage", "表示名なし", "setup-privileged", "--email", email, "--confirm");
    await Rejected("usage", "メールの重複指定", "setup-privileged", "--email", email, "--email", email, "--display-name", "合成", "--confirm");
    await Rejected("confirm-required", "--confirmなし", "setup-privileged", "--email", email, "--display-name", "合成");
    foreach (var bad in new[] { "no-at-sign", "a@b", "a b@example.invalid", "", "a@example.invalid\r\nBcc: x@example.invalid", new string('a', 250) + "@example.invalid" })
        await Rejected("invalid-input", "メール形式不正", "setup-privileged", "--email", bad, "--display-name", "合成", "--confirm");
    await Rejected("invalid-input", "表示名が長すぎる", "setup-privileged", "--email", email, "--display-name", new string('あ', 61), "--confirm");
    await Rejected("invalid-input", "表示名の制御文字", "setup-privileged", "--email", email, "--display-name", "合成\n名", "--confirm");
}
await using (var h = await Harness.StartAsync(mailSettings: false, startHost: false))
{
    var r = await h.Setup(T.Email("nomail"));
    Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=mail-not-configured" && await UserCount(h) == 0 && await Site(h) is null && Directory.GetDirectories(h.Backup).Length == 0, "メール送信設定が無ければ拒否し、何も作らず保全も作らない");
}
// メール設定の読み先（MAIL-SETTINGS-WEB-DESIGN 10章②）：環境変数が無くてもDBに有効設定があれば送る。両方あればDBを優先し、固定語を1行だけ出す（値は出さない）。
async Task SeedActiveMail(Harness h)
{
    var owner = await h.SeedUser("mail-owner", 1);
    var protector = h.Svc.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>().CreateProtector(ConfiguredEmailSender.ProtectionPurpose);
    await h.Db(async d =>
    {
        var rev = new Sem.Web.Core.MailSettingsRevision { Host = "smtp.example.invalid", Port = 587, Security = 0, Username = "synthetic-db-user", ProtectedPassword = protector.Protect(Encoding.UTF8.GetBytes(Sentinel)),
            FromAddress = "sem@example.invalid", FromDisplayName = "合成 送信者", CreatedAt = 1, CreatedBy = owner.Id, VerifiedAt = 2, VerifiedBy = owner.Id, State = "Verified", RowVersion = 1 };
        d.MailSettingsRevisions.Add(rev);
        d.MailSettingsStates.Add(new Sem.Web.Core.MailSettingsState { Id = 1, ActiveRevisionId = rev.Id, Epoch = 1, ChangedAt = 3, ChangedBy = owner.Id });
        await d.SaveChangesAsync();
    });
}
await using (var h = await Harness.StartAsync(mailSettings: false, startHost: false))
{
    await SeedActiveMail(h);
    var r = await h.Setup(T.Email("dbmail"));
    Check(r.Code == 0 && r.Out.Contains("mail=sent") && h.ResolvedMail == (true, true) && h.Mail.All.Length == 1 && !r.Err.Contains(ConfiguredEmailSender.EnvironmentRetiredNotice), "環境変数が無くてもDBの有効設定があれば確認メールを送る（DBを読み先にする）");
    Quiet(h, r, "DBのメール設定", "synthetic-db-user", "合成 送信者");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    // DBの有効設定があり、環境変数 SEM_MAIL_* も残っている配置（Q45=A）：環境変数は読まず、固定語を1行だけ出して、DBの設定で送る。
    h.Env["SEM_MAIL_SMTP_HOST"] = "smtp.example.invalid"; h.Env["SEM_MAIL_FROM"] = "sem@example.invalid";
    var r = await h.Setup(T.Email("dbenv"));
    Check(r.Code == 0 && h.ResolvedMail == (true, true) && h.Mail.All.Length == 1 && r.Err.Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(l => l.Trim() == ConfiguredEmailSender.EnvironmentRetiredNotice) == 1, "DBの有効設定があり環境変数も残っていれば、DBで送り、固定語 SEM_MAIL_ENV_RETIRED を1行だけ出す");
    Quiet(h, r, "DBと環境変数のメール設定", "synthetic-db-user", "合成 送信者");
}
await using (var h = await Harness.StartAsync(mailSettings: false, startHost: false))
{
    // DBに有効設定が無く環境変数だけ：読まないので送らず、従来どおり拒否する（環境変数で動作させない）。
    h.Env["SEM_MAIL_SMTP_HOST"] = "smtp.example.invalid"; h.Env["SEM_MAIL_FROM"] = "sem@example.invalid";
    var r = await h.Setup(T.Email("envonly"));
    Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=mail-not-configured" && h.Mail.All.Length == 0 && await UserCount(h) == 0, "DBに有効設定が無ければ、環境変数が残っていても送らず mail-not-configured で拒否する（環境変数は読まない）");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    // 初期化済み（Initialized=1）
    await h.Db(async d => { d.SiteStates.Add(new SiteState { Id = 1, Name = "SESSION ROOM", Initialized = true }); await d.SaveChangesAsync(); });
    var r = await h.Setup(T.Email("init"));
    Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=already-initialized" && await UserCount(h) == 0 && (await Tickets(h)).Count == 0 && h.Mail.All.Length == 0, "SiteState.Initialized=1 では拒否（何も作らない）");
    Quiet(h, r, "初期化済み");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    // 既に管理者がいる／特権アカウントがいる
    var admin = await h.SeedUser("existing-admin", 1, admin: true);
    var r = await h.Setup(T.Email("adm"));
    Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=admin-exists" && await UserCount(h) == 1 && await Site(h) is null && h.Mail.All.Length == 0, "全体管理者が既にいれば拒否（SiteStateの行も作らない）");
    Check((await h.Setup(T.Email("adm"), "合成", "--reissue")).Err.Contains("reason=admin-exists"), "再発行でも管理者がいれば拒否");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    // 完了後の特権アカウント（Bootstrap=1・IsAdmin=0でも）が既にいる／待機状態なしの孤立したBootstrap
    await h.SeedUser("orphan-boot", 1, bootstrap: true, enabled: false, emailConfirmed: false);
    var r = await h.Setup(T.Email("boot"));
    Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=pending-exists" && await UserCount(h) == 1 && h.Mail.All.Length == 0, "特権アカウント（Bootstrap）が既にいれば拒否");
    var re = await h.Setup(T.Email("boot"), "合成", "--reissue");
    Check(re.Code == 1 && re.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=inconsistent-state" && h.Mail.All.Length == 0, "待機状態と整合しないBootstrapは再発行も拒否（安全側）");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    // 既存利用者のメールを特権アカウントへ乗っ取らない
    var other = await h.SeedUser("taken", 1);
    var r = await h.Setup(other.Email);
    Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=email-in-use" && await Specials(h) == 0 && h.Mail.All.Length == 0 && await Site(h) is null, "既存の利用者と同じメールは拒否（アカウントを昇格させない）");
    Check((await h.Setup(T.Email("none"), "合成", "--reissue")).Err.Contains("reason=no-pending"), "進行中が無いのに--reissueは拒否");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    // DBが無い新規インストール：新規作成しない。
    h.Env["SEM_AUTH_DATABASE"] = Path.Combine(h.Data, "missing.sqlite");
    var r = await h.Setup(T.Email("nodb"));
    Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=mail-not-configured" && !File.Exists(Path.Combine(h.Data, "missing.sqlite")) && h.Mail.All.Length == 0, "DBが無ければ（メールの有効設定も読めないので）拒否し、DBを新規作成しない");
    Quiet(h, r, "DBなし");
    h.Env["SEM_AUTH_DATABASE"] = h.DbPath;
    // アプリ起動中（StorageLease保持）は動かない。
    using (StorageLease.Acquire(h.Data))
    {
        var busy = await h.Setup(T.Email("busy"));
        Check(busy.Code == 1 && busy.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=storage-not-ready" && await UserCount(h) == 0 && await Site(h) is null && h.Mail.All.Length == 0, "アプリ（StorageLease）が動作中なら拒否する");
        Quiet(h, busy, "起動中");
    }
    Check((await h.Setup(T.Email("busy"))).Code == 0, "アプリ停止後は実行できる");
}

// ======================================================================================
// 2. 運用者コマンド：正常系（1トランザクションで利用者・SiteState・確認トークン）・出力
// ======================================================================================
await using (var h = await Harness.StartAsync(startHost: false))
{
    var email = T.Email("ok");
    var r = await h.Setup(email, "合成 初期管理者");
    Check(r.Code == 0 && r.Err.Length == 0, $"成功 {r.All}");
    var u = (await UserOf(h, email))!;
    Check(r.Out.StartsWith("SEM_HOST_OPERATOR_OK command=setup-privileged result=created mail=sent userId=" + u.Id + " snapshot=startup-"), "成功コードは固定語・利用者ID・保全スナップショットIDだけ");
    Check(u.Bootstrap && !u.IsAdmin && !u.Enabled && !u.EmailConfirmed && u.UserName == email && u.NormalizedUserName == email.ToUpperInvariant() && u.DisplayName == "合成 初期管理者" && await KeyCount(h, u.Id) == 0, "利用者は Bootstrap=1・IsAdmin=0・Enabled=0・EmailConfirmed=0・鍵なし");
    var site = (await Site(h))!;
    Check(!site.Initialized && site.PendingAdminId == u.Id && site.PendingUntil == h.Clock.Unix + 3600 && site.Name == "SESSION ROOM", "SiteState: Initialized=0・PendingAdminId・PendingUntil（暫定1時間）");
    var token = TokenFromLastMail(h, email);
    var tickets = await Tickets(h);
    Check(tickets.Count == 1 && tickets[0].UserId == u.Id && !tickets[0].Used && tickets[0].Expires == site.PendingUntil && tickets[0].Hash == AuthenticationSession.Hash("privileged-setup-email:" + token) && tickets[0].Hash != token, "確認トークンはハッシュだけ（用途接頭辞付き）で保存");
    var sent = h.Mail.All.Single();
    Check(sent.To == email && sent.Body.Contains(h.Origin + "/#/account/setup?token=" + token) && !sent.Body.Contains(u.Id), "確認メールは保存済みのメールへ・リンクは設定済みOrigin（要求のHostではない）");
    Quiet(h, r, "正常系");
    var snapshotId = r.Out.Split("snapshot=")[1].Trim();
    var snapDir = Path.Combine(h.Backup, snapshotId);
    Check(File.Exists(Path.Combine(snapDir, "verified.json")) && File.Exists(Path.Combine(snapDir, "database.sqlite")), "検証済み保全スナップショット（verified.json）が作られる");
    // 保全は変更の前に取る＝スナップショットの中にはまだ特権アカウントがいない。
    await using (var snap = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(ProductStorage.ConnectionString(Path.Combine(snapDir, "database.sqlite"))).Options))
        Check(!await snap.Users.AnyAsync(u => u.Id != "synthetic-owner") && !await snap.EmailTickets.AnyAsync(), "保全スナップショットは変更の前の状態");
    SqliteConnection.ClearAllPools();
}

// ======================================================================================
// 3. 運用者コマンド：再実行・再発行・期限切れ・メール送信失敗
// ======================================================================================
await using (var h = await Harness.StartAsync(startHost: false))
{
    var x = await Issued(h, "again");
    var snap0 = await Snap(h, x.UserId);
    var mails = h.Mail.All.Length;
    var r = await h.Setup(x.Email);
    Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=pending-exists" && snap0 == await Snap(h, x.UserId) && h.Mail.All.Length == mails, "進行中の再実行（--reissueなし）は拒否し何も変えない");
    var other = await h.Setup(T.Email("again-other"));
    Check(other.Err.Contains("reason=pending-exists") && await Specials(h) == 1, "進行中に別のメールで2人目の特権アカウントは作れない");
    h.Clock.Advance(TimeSpan.FromHours(2));
    Check((await h.Setup(x.Email)).Err.Contains("reason=pending-exists"), "期限切れの進行中も--reissueなしでは置き換えない（明示を要求）");
    // 再発行（別のメールへの訂正を含む）。同じ利用者行を更新し、旧トークンを無効にし、旧Cookieを失効させる。
    var newEmail = T.Email("again-fixed");
    var re = await h.Setup(newEmail, "訂正 管理者", "--reissue");
    Check(re.Code == 0 && re.Out.Contains("result=reissued mail=sent userId=" + x.UserId), $"--reissueで再発行 {re.All}");
    var u = await UserById(h, x.UserId);
    Check(u.Email == newEmail && u.NormalizedEmail == newEmail.ToUpperInvariant() && u.UserName == newEmail && u.DisplayName == "訂正 管理者" && u.Bootstrap && !u.Enabled && !u.EmailConfirmed && await UserCount(h) == 1 && await Specials(h) == 1, "同じ利用者行のメール・表示名を更新（2人目を作らない）");
    var tickets = await Tickets(h);
    Check(tickets.Count == 2 && tickets.Count(t => t.Used) == 1 && tickets.Count(t => !t.Used) == 1, "旧トークンは無効（使用済み）・新トークンが1件");
    var site = (await Site(h))!;
    Check(site.PendingAdminId == x.UserId && site.PendingUntil == h.Clock.Unix + 3600 && tickets.Single(t => !t.Used).Expires == site.PendingUntil, "待機の期限を更新");
    Check(u.SecurityStamp != null && !(await h.Db(d => d.Users.AnyAsync(a => a.NormalizedEmail == x.Email.ToUpperInvariant()))), "旧メールは残らない");
    var again = await h.Setup(x.Email, "合成", "--reissue");
    Check(again.Code == 0, "再発行は繰り返せる");
    var third = await h.Setup(T.Email("again-x"), "合成", "--reissue");
    Check(third.Code == 0 && await UserCount(h) == 1, "再発行は常に同じ1人の特権アカウントだけ");
    var seed = await h.SeedUser("again-taken", 1);
    var clash = await h.Setup(seed.Email, "合成", "--reissue");
    Check(clash.Err.Contains("reason=email-in-use") && await Specials(h) == 1, "再発行でも他の利用者のメールへは変えられない");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    // メール送信の失敗：作成済み・送信失敗を区別（終了コード2）。例外本文（宛先・本文）は出さない。
    var email = T.Email("mailfail");
    h.Mail.Throw = true;
    var r = await h.Setup(email);
    var u = (await UserOf(h, email))!;
    Check(r.Code == 2 && r.Out.Length == 0 && r.Err.Trim().StartsWith("SEM_HOST_OPERATOR_PARTIAL command=setup-privileged result=created mail=failed userId=" + u.Id + " snapshot=startup-") && r.Err.Contains("next=reissue"), $"送信失敗は「作成済み・送信失敗」（成功コードにしない）{r.All}");
    Quiet(h, r, "送信失敗（例外）");
    Check(await Specials(h) == 1 && (await Tickets(h)).Count == 1 && !u.Enabled, "送信に失敗しても作成済みの状態は残る（コミット後に送信）");
    h.Mail.Throw = false; h.Mail.Outcome = EmailSendOutcome.PermanentFailure;
    var rej = await h.Setup(email, "合成", "--reissue");
    Check(rej.Code == 2 && rej.Err.Contains("result=reissued mail=failed"), "配送が拒否されたときも区別する");
    h.Mail.Outcome = EmailSendOutcome.Accepted;
    var ok = await h.Setup(email, "合成", "--reissue");
    Check(ok.Code == 0 && ok.Out.Contains("result=reissued mail=sent") && await UserCount(h) == 1, "--reissueで届け直せる");
    Quiet(h, ok, "再発行");
}

// ======================================================================================
// 4. 運用者側の途中失敗は全体を巻き戻す（トリガー注入）
//    注意: トリガーを足したDBはSqliteStorageInitializerの厳密なschema照合で（保全コピー上でも）拒否されるため、コマンド経由ではなく
//    コマンドが呼ぶ同じ1つのトランザクション（PrivilegedSetupOperator）を直接呼ぶ。
// ======================================================================================
await using (var h = await Harness.StartAsync(startHost: false))
{
    async Task<PrivilegedSetupIssue> Issue(string email, bool reissue)
    {
        using var scope = h.Svc.CreateScope();
        return await new PrivilegedSetupOperator(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), h.Clock, new PrivilegedSetupOptions()).IssueAsync(email, "合成", reissue, default);
    }
    var triggers = new Dictionary<string, string>
    {
        ["fail_ticket"] = "CREATE TRIGGER fail_ticket BEFORE INSERT ON EmailTickets BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_site"] = "CREATE TRIGGER fail_site BEFORE INSERT ON SiteStates BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_user"] = "CREATE TRIGGER fail_user BEFORE INSERT ON AspNetUsers BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;"
    };
    foreach (var (name, sql) in triggers)
    {
        await h.Db(d => d.Database.ExecuteSqlRawAsync(sql));
        var r = await Issue(T.Email("rb-" + name), false);
        Check(r.Result == PrivilegedSetupIssueResult.Failed && r.Token is null && r.UserId is null, $"途中の失敗（{name}）は固定の失敗結果（トークンを返さない）");
        Check(await UserCount(h) == 0 && await Site(h) is null && (await Tickets(h)).Count == 0, $"途中の失敗（{name}）で全体を巻き戻す（利用者・SiteState・確認トークンが残らない）");
        var dropSql = "DROP TRIGGER " + name; await h.Db(d => d.Database.ExecuteSqlRawAsync(dropSql));
    }
    var okIssue = await Issue(T.Email("rb-ok"), false);
    Check(okIssue.Result == PrivilegedSetupIssueResult.Created && await Specials(h) == 1, "巻き戻した後は実行できる");
    // 再発行の途中失敗：旧状態が元のまま。
    var before = await Snap(h, okIssue.UserId!);
    await h.Db(d => d.Database.ExecuteSqlRawAsync(triggers["fail_ticket"]));
    var re = await Issue(T.Email("rb-ok-2"), true);
    Check(re.Result == PrivilegedSetupIssueResult.Failed && before == await Snap(h, okIssue.UserId!), "再発行の途中失敗でも旧トークン・旧メール・stamp・待機期限が元のまま");
}

// ======================================================================================
// 5. 運用者コマンドの同時実行：特権アカウントは1つだけ（複数ラウンド）
// ======================================================================================
for (var round = 1; round <= 3; round++)
{
    await using var h = await Harness.StartAsync(startHost: false);
    // 実コマンド：アプリのlease（排他）で同時に動けるのは1つだけ。
    var cmds = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => h.Setup(T.Email($"race-c{round}-{i}"))));
    Check(cmds.Count(c => c.Code == 0) == 1 && await Specials(h) == 1 && await UserCount(h) == 1, $"同時の運用者コマンド（ラウンド{round}）の成功は1件: {string.Join(",", cmds.Select(c => c.Code))}");
    // サービス：leaseを経由せず、IMMEDIATEだけで1人になる（別DbContext・別メールを同時に）。
    await using var g = await Harness.StartAsync(startHost: false);
    var tasks = Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
    {
        using var scope = g.Svc.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await new PrivilegedSetupOperator(db, g.Clock, new PrivilegedSetupOptions()).IssueAsync(T.Email($"race-s{round}-{i}"), "合成", false, default);
    })).ToList();
    var issued = await Task.WhenAll(tasks);
    Check(issued.Count(i => i.Result == PrivilegedSetupIssueResult.Created) == 1 && issued.Count(i => i.Result == PrivilegedSetupIssueResult.PendingExists) == 3 && await Specials(g) == 1 && (await Tickets(g)).Count == 1, $"同時のIssue（ラウンド{round}）の成功は1件: {string.Join(",", issued.Select(i => i.Result))}");
}

// ======================================================================================
// 6. 公開API：一連の流れ（コマンドで作成→メールのリンク→confirm→options→complete→新キーで通常ログイン）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var sch = (await h.NewClient().Get("/test/default-scheme")).Json();
    Check(sch.GetProperty("auth").GetString() == "Identity.Application" && sch.GetProperty("signin").GetString() != "SEM.Setup" && sch.GetProperty("challenge").GetString() != "SEM.Setup", "限定スキーム（SEM.Setup）は既定の認証・サインイン・チャレンジのスキームではない");
    // 運用者コマンドはHTTPのルートとして存在しない。
    var patterns = ((IEndpointRouteBuilder)h.App).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().Select(e => e.RoutePattern.RawText!.ToLowerInvariant()).ToList();
    Check(patterns.Count(p => p.Contains("setup")) == 1 && patterns.Contains("/api/setup/{action}") && !patterns.Any(p => p.Contains("operator") || p.Contains("bootstrap") || p.Contains("privileged") || p.Contains("issue") || p.Contains("host-")), "HTTPのルートに運用者コマンド・作成・発行は無い（/api/setup/{action}だけ）");
    var probe = h.NewClient();
    foreach (var a in new[] { "create", "issue", "reissue", "start", "begin", "setup-privileged", "bootstrap", "resend", "operator", "host-operator" })
        Check((await probe.Post(R + a, new { })).Code == 404 && (await probe.Get(R + a)).Code == 404, $"/api/setup/{a} は存在しない（404。作成・発行の経路ではない）");
    Check((await probe.Get("/api/host-operator/setup-privileged")).Code == 404 && (await probe.Post("/api/admin/setup", new { })).Code == 404, "運用者コマンドに対応するHTTP経路は無い");

    var x = await Issued(h, "flow");
    var u0 = await UserById(h, x.UserId);
    Check(x.Token.Length > 20 && h.Mail.All.Last().To == x.Email, "コマンドで確認メールが保存済みのメールへ届く");
    // 完了前は通常利用できない（confirm前）。
    async Task NotUsable(string when)
    {
        var (c, _) = await h.Login(new Seed(x.UserId, x.Email, "flow", 0)); // 検査専用の偽造セッション（実ログインではない）
        Check(!(await h.NewClient().Get("/test/can-sign-in/" + x.UserId)).Json().GetProperty("can").GetBoolean(), $"{when}: 通常ログイン（SignIn可否）に入れない");
        Check((await c.Get("/api/auth/session")).Code == 401 && (await c.Get("/test/business")).Code == 401, $"{when}: 通常セッションがあっても /api/auth/session・業務APIに入れない");
        Check((await c.Get("/api/account/passkeys/state")).Code == 401 && (await c.Get("/api/account/email/state")).Code == 401 && (await c.Get("/api/join/status")).Code == 401 && (await c.Get("/api/admin/recovery/state")).Code == 401, $"{when}: パスキー追加・メール変更・招待登録・管理者の復旧にも入れない");
        var p1 = await c.Post("/api/account/passkeys/add-begin", new { }); var p2 = await c.Post("/api/account/email/begin", new { newEmail = Harness.NewAddress("x") });
        Check(p1.Code is 401 or 403 or 400 && p2.Code is 401 or 403 or 400 && p1.Code != 200 && p2.Code != 200, $"{when}: パスキー追加・メール変更の開始は拒否");
    }
    await NotUsable("confirm前");
    // リンクを開いただけ（GET・status）では消費されない。
    var snap0 = await Snap(h, x.UserId);
    Check((await x.U.Get(R + "confirm")).Code == 405 && (await x.U.Get(R + "status")).Code == 401 && (await x.U.Get(R + "passkey-options")).Code == 405 && (await x.U.Get(R + "complete")).Code == 405, "リンクを開いただけ（GET・status）では何も起きない（statusは匿名と同じ401）");
    Check(snap0 == await Snap(h, x.UserId), "GET・statusではトークンを消費しない");
    var c1 = await Confirm(x.U, x.Token); bodies.Add(c1.Body);
    Check(c1.Code == 200 && c1.Json().GetProperty("stage").GetString() == "passkey-pending" && c1.Json().GetProperty("displayName").GetString() == "合成 管理者", $"confirmで限定セッションを発行 {c1.Code}");
    Check(x.U.HasCookie("__Host-SEM-Setup") && !x.U.HasCookie("__Host-SEM-Auth"), "発行するのは限定Cookieだけ（ログインCookieは発行しない）");
    var sc = string.Join(";", SetCookies(c1));
    Check(sc.Contains("__Host-SEM-Setup") && sc.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase) && sc.Contains("httponly", StringComparison.OrdinalIgnoreCase) && sc.Contains("secure", StringComparison.OrdinalIgnoreCase) &&
          !sc.Contains("expires", StringComparison.OrdinalIgnoreCase) && !sc.Contains("max-age", StringComparison.OrdinalIgnoreCase), "限定Cookieは Strict・Secure・HttpOnly・非永続");
    var tk = await Tickets(h);
    Check(tk.Count == 2 && tk.Single(t => t.Hash == PrivilegedSetupService.TokenHash(x.Token)).Used && tk.Count(t => !t.Used) == 1 && tk.Single(t => !t.Used).Expires == h.Clock.Unix + 600, "確認でトークンを消費（ハッシュ行のUsed=1）し、グラントは確認+10分");
    Check(await Specials(h) == 1, "confirm後もまだ特権アカウントは未有効");
    var again = await Confirm(h.NewClient(), x.Token);
    Check(again.Code == 400 && again.Body.Contains(Uniform), "トークンは一回限り");
    var st = await x.U.Get(R + "status"); bodies.Add(st.Body);
    var sj = st.Json();
    Check(st.Code == 200 && sj.GetProperty("displayName").GetString() == "合成 管理者" && sj.GetProperty("stage").GetString() == "passkey-pending" && sj.EnumerateObject().Count() == 3 &&
          !st.Body.Contains(x.Token) && !st.Body.Contains(Sentinel) && !st.Body.Contains(x.UserId) && !st.Body.Contains("example.invalid"), "statusは表示名・段階・期限だけ（トークン・メール・IDを返さない）");
    Check((await x.U.Get("/api/auth/session")).Code == 401 && (await x.U.Get("/test/business")).Code == 401, "限定Cookieでは/api/auth/sessionも業務APIにも入れない（既定スキームから見えない）");
    Check((await x.U.Get("/api/account/passkeys/state")).Code == 401 && (await x.U.Get("/api/account/email/state")).Code == 401 && (await x.U.Get("/api/join/status")).Code == 401 && (await x.U.Get("/api/admin/recovery/state")).Code == 401 && (await x.U.Get("/api/recovery/status")).Code == 401, "限定Cookieではパスキー追加・メール変更・招待登録・復旧APIにも入れない");
    await NotUsable("confirm後・complete前");
    var opt = await Options(x.U);
    var oj = JsonDocument.Parse(opt.Options).RootElement;
    Check(opt.Resp.Code == 200 && oj.GetProperty("authenticatorSelection").GetProperty("userVerification").GetString() == "required" && oj.GetProperty("authenticatorSelection").GetProperty("residentKey").GetString() == "required" && oj.GetProperty("authenticatorSelection").GetProperty("requireResidentKey").GetBoolean() && oj.GetProperty("user").GetProperty("id").GetString() == x.UserId && oj.GetProperty("excludeCredentials").GetArrayLength() == 0, "optionsは新規作成・UV必須・本人のUserEntity・除外するcredentialは無い");
    Check(x.U.HasCookie("__Host-SEM-EnrollmentAttempt"), "challengeは登録試行Cookie（メモリ上・一回限り・5分）で束縛し、DBへ保存しない");
    await NotUsable("options後・complete前");
    var newId = "newcred-flow"; collected.Add(newId);
    var done = await CompleteWith(x.U, opt.Options, newId); bodies.Add(done.Body);
    Check(done.Code == 200, $"complete {done.Code} {done.Body}");
    var names = SetCookies(done).Select(s => s.Split('=')[0]).ToArray();
    Check(!names.Contains("__Host-SEM-Auth") && !x.U.HasCookie("__Host-SEM-Auth") && !x.U.HasCookie("__Host-SEM-Setup") && (await x.U.Get("/api/auth/session")).Code == 401, "完了でログインCookieを発行しない（限定Cookieは削除）。完了直後も未ログイン");
    var u = await UserById(h, x.UserId);
    Check(u.IsAdmin && u.Enabled && u.EmailConfirmed && u.Bootstrap && u.Email == x.Email && u.SecurityStamp != u0.SecurityStamp, "完了で IsAdmin=1・Enabled=1・EmailConfirmed=1（Bootstrapは1のまま）・stamp更新・メールは保存済みのまま");
    var site = (await Site(h))!;
    Check(site.Initialized && site.PendingAdminId is null && site.PendingUntil == 0, "SiteState: Initialized=1・待機状態をクリア");
    // 監査（QN04＝A）：完了と同じトランザクションで1行。メール・表示名・グラントを書かない
    var setupAudits = await h.Db(d => d.Audits.AsNoTracking().ToListAsync());
    Check(setupAudits.Count == 1 && setupAudits[0].Action == PrivilegedSetupService.CompletedAction && setupAudits[0].ActorId == x.UserId && setupAudits[0].EntityId == PrivilegedSetupService.CompletedEntity
        && setupAudits[0].Detail == PrivilegedSetupService.CompletedDetail && !JsonSerializer.Serialize(setupAudits).Contains("@"), "完了で監査が1行（操作者＝特権アカウント・固定文・メールを書かない）");
    var keyRows = await h.Db(d => d.UserPasskeys.AsNoTracking().Where(p => p.UserId == x.UserId).ToListAsync());
    Check(keyRows.Count == 1 && keyRows[0].Data.Name == "最初のパスキー" && Encoding.UTF8.GetString(keyRows[0].CredentialId) == newId, "最初のキーを標準ストアで保存");
    Check((await Tickets(h)).All(t => t.Used), "確認トークン・グラントはすべて使用済み");
    // 新しいキーで通常どおりログインできる（通常セッションの発行は検査用の手段。実際のパスキーログインは仮想認証器の検査で確認する）。
    Check((await h.NewClient().Get("/test/can-sign-in/" + x.UserId)).Json().GetProperty("can").GetBoolean(), "完了後は通常ログインの条件を満たす");
    var (nc, _) = await h.Login(new Seed(x.UserId, x.Email, "flow", 0));
    var me = await nc.Get("/api/auth/session");
    Check(me.Code == 200 && me.Json().GetProperty("isAdmin").GetBoolean() && (await nc.Get("/test/business")).Code == 200, "新しいキー相当の通常セッションで全体管理者として業務APIに入れる");
    Check(await Specials(h) == 1 && await UserCount(h) == 1, "特権アカウントは1人だけ");

    // 完了後の一回限り：2回目のcomplete・再確認・再発行・2人目の作成はすべて拒否。
    var snapDone = await Snap(h, x.UserId);
    Check((await x.U.Post(R + "complete", new { credential = Cred.Attestation(opt.Options, "newcred-flow-2") })).Code == 401, "完了後の2回目のcompleteは拒否（限定Cookieなし）");
    Check((await Confirm(h.NewClient(), x.Token)).Code == 400 && (await h.NewClient().Post(R + "passkey-options", new { })).Code == 401, "完了後は同じトークンの再確認もoptionsも拒否");
    var after = await h.Setup(T.Email("flow-2"));
    var afterRe = await h.Setup(x.Email, "合成", "--reissue");
    Check(after.Err.Contains("reason=already-initialized") && afterRe.Err.Contains("reason=already-initialized") && snapDone == await Snap(h, x.UserId) && await Specials(h) == 1, "完了後の2人目の特権作成・再発行は拒否（Initialized=1）");
}

// ======================================================================================
// 7. トークンの拒否：誤り・使用済み・期限切れ・他用途のトークンの流用は、同一の固定文
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Issued(h, "tok");
    var rejects = new List<Resp>();
    async Task<Resp> Reject(string token, string label)
    {
        var snap = await Snap(h, x.UserId);
        var r = await Confirm(h.NewClient(), token); rejects.Add(r);
        Check(r.Code == 400 && r.Body.Contains(Uniform) && !r.Body.Contains(token) && snap == await Snap(h, x.UserId), $"{label}: 固定文で拒否し何も変えない");
        return r;
    }
    await Reject("wrong-" + Sentinel, "誤りのトークン");
    await Reject(x.Token.ToUpperInvariant(), "大文字小文字違い");
    await Reject(AuthenticationSession.Hash(PrivilegedSetupService.TokenPurpose + x.Token), "ハッシュそのもの");
    await Reject(x.Token + "x", "末尾違い");
    // 他用途のトークン（同じ利用者・同じ生トークン・別の用途接頭辞）。
    var other = await h.SeedUser("tok-other", 1);
    var expires = h.Clock.Unix + 3600;
    foreach (var (purpose, name) in new[] { (JoinService.EmailPurpose, "招待登録（確認）"), (JoinService.EnrollmentPurpose, "招待登録（登録用セッション）"), (PasskeyRecoveryService.TokenPurpose, "パスキー復旧"), (AccountPasskeyService.EmailTokenPurpose, "パスキー追加"), (EmailChangeService.TokenPurpose, "メール変更"), (PrivilegedSetupService.GrantPurpose, "特権初期設定のグラント") })
    {
        var raw = "foreign-" + name.Length + "-" + Guid.NewGuid().ToString("N");
        await InsertTicket(h, x.UserId, AuthenticationSession.Hash(purpose + raw), expires);
        await InsertTicket(h, other.Id, AuthenticationSession.Hash(purpose + raw + "o"), expires);
        await Reject(raw, "他用途のトークン流用（" + name + "）");
        await Reject(raw + "o", "他用途のトークン・別の利用者（" + name + "）");
    }
    Check(rejects.Select(r => r.Body).Distinct().Count() == 1 && rejects.Select(r => r.Code).Distinct().Count() == 1, "すべての拒否は状態コードも本文も同一（理由・存在を区別しない）");
    // 招待登録・復旧の確認に特権のトークンを渡しても通らず、消費もされない。
    var join = await h.NewClient().Post("/api/join/confirm", new { token = x.Token });
    var rec = await h.NewClient().Post("/api/recovery/confirm", new { token = x.Token });
    Check(join.Code == 400 && rec.Code == 400 && (await Tickets(h)).Single(t => t.Hash == PrivilegedSetupService.TokenHash(x.Token)).Used == false, "特権のトークンは招待登録・復旧の確認には使えず、消費もされない");
    // 他用途の「トークン」を持つ利用者を特権アカウントにも昇格させない。
    Check(!(await UserById(h, other.Id)).IsAdmin && await Specials(h) == 1, "他の利用者は昇格しない");
    // 通常セッション中の利用者・登録用Cookieでは使えない（403。トークンは消費されない）。
    var (login, _) = await h.Login(other);
    var blocked = await login.Post(R + "confirm", new { token = x.Token });
    var enrollment = h.NewClient(); await enrollment.Get("/test/enrollment-cookie/" + other.Id);
    var blocked2 = await enrollment.Post(R + "confirm", new { token = x.Token });
    Check(blocked.Code == 403 && blocked2.Code == 403 && (await login.Get(R + "status")).Code == 403, "通常セッション中・登録用Cookieを持つ要求は使えない（403）");
    Check((await Tickets(h)).Single(t => t.Hash == PrivilegedSetupService.TokenHash(x.Token)).Used == false, "403の要求はトークンを消費しない");
    Check((await Confirm(x.U, x.Token)).Code == 200, "正しいトークンは通る");
}
// 期限切れ：ちょうど期限の時刻は拒否。直前は通る。
await using (var h = await Harness.StartAsync())
{
    var a = await Issued(h, "exp-a");
    h.Clock.Advance(TimeSpan.FromSeconds(3599));
    Check((await Confirm(a.U, a.Token)).Code == 200, "期限の1秒前は確認できる");
}
await using (var h = await Harness.StartAsync())
{
    var a = await Issued(h, "exp-b");
    h.Clock.Advance(TimeSpan.FromSeconds(3600));
    var snap = await Snap(h, a.UserId);
    var r = await Confirm(a.U, a.Token);
    Check(r.Code == 400 && r.Body.Contains(Uniform) && snap == await Snap(h, a.UserId), "ちょうど期限の時刻は拒否（固定文・何も変えない）");
    // 運用者が再発行すれば、新しいトークンで進められる。旧トークンは無効。
    var re = await h.Setup(a.Email, "合成", "--reissue");
    Check(re.Code == 0, "期限切れは運用者の再発行で復帰");
    var token2 = TokenFromLastMail(h, a.Email);
    Check((await Confirm(h.NewClient(), a.Token)).Code == 400 && (await Confirm(a.U, token2)).Code == 200, "旧トークンは無効・新トークンで確認できる");
}
// グラント：確認+10分と確認リンクの全体期限の早い方。
await using (var h = await Harness.StartAsync())
{
    var a = await Issued(h, "grant-a");
    h.Clock.Advance(TimeSpan.FromSeconds(10));
    Check((await Confirm(a.U, a.Token)).Code == 200, "確認");
    Check((await Tickets(h)).Single(t => !t.Used).Expires == h.Clock.Unix + 600, "グラントは確認+10分");
    h.Clock.Advance(TimeSpan.FromSeconds(599));
    Check((await a.U.Get(R + "status")).Code == 200, "グラント期限の1秒前は使える");
    h.Clock.Advance(TimeSpan.FromSeconds(1));
    var o = await a.U.Post(R + "passkey-options", new { });
    Check((await a.U.Get(R + "status")).Code == 401 && o.Code == 401, "ちょうどグラント期限の時刻は拒否（延長しない）");
}
await using (var h = await Harness.StartAsync())
{
    var b = await Issued(h, "grant-b");
    h.Clock.Advance(TimeSpan.FromSeconds(3300)); // 確認リンクの期限まで残り5分
    Check((await Confirm(b.U, b.Token)).Code == 200 && (await Tickets(h)).Single(t => !t.Used && t.UserId == b.UserId).Expires == (await Site(h))!.PendingUntil, "確認リンクの全体期限が先ならグラントはそこまで（延長しない）");
}

// ======================================================================================
// 8. 再発行で旧Cookie・旧グラントを失効／別のメールでは完了できない／状態が合わなければ拒否
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Issued(h, "reissue");
    Check((await Confirm(x.U, x.Token)).Code == 200 && (await x.U.Get(R + "status")).Code == 200, "確認");
    var o = await Options(x.U);
    Check((await h.Setup(x.Email, "合成", "--reissue")).Code == 0, "運用者が再発行");
    var done = await CompleteWith(x.U, o.Options, "newcred-reissue");
    Check(done.Code == 401 && (await x.U.Get(R + "status")).Code == 401 && await KeyCount(h, x.UserId) == 0 && !(await UserById(h, x.UserId)).IsAdmin, "再発行後は旧限定Cookie・旧グラントで完了できない（stamp更新）");
    // 別のメールアドレスでは完了できない（APIにメール項目が無く、余分な項目は拒否）。
    var token2 = TokenFromLastMail(h, x.Email);
    var c = h.NewClient();
    Check((await c.Post(R + "confirm", new { token = token2, email = Harness.NewAddress("other") })).Code == 400 && (await Tickets(h)).Count(t => !t.Used) == 1, "confirmにメール項目を付けても拒否（トークンを消費しない）");
    Check((await Confirm(c, token2)).Code == 200, "確認");
    var o2 = await Options(c);
    Check((await c.Post(R + "complete", new { credential = Cred.Attestation(o2.Options, "newcred-reissue-2"), email = Harness.NewAddress("other") })).Code == 400 && await KeyCount(h, x.UserId) == 0, "completeにメール項目を付けても拒否");
    // 確認後に利用者の状態が変わったら拒否（保存済みメールを使い回して別人が完了しない）。
    await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET SecurityStamp='tampered' WHERE Id={0}", x.UserId));
    var o3 = await Options(c);
    Check(o3.Resp.Code == 401, "確認後にstampが変わったらoptionsも拒否");
}
await using (var h = await Harness.StartAsync())
{
    // 状態の不一致：待機状態がクリアされた／他に管理者がいる／鍵がある → 確認も完了も拒否（理由は区別しない）
    var a = await Issued(h, "state-a");
    await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE SiteStates SET PendingAdminId=NULL WHERE Id=1"));
    var r1 = await Confirm(a.U, a.Token);
    Check(r1.Code == 400 && r1.Body.Contains(Uniform) && (await Tickets(h)).Single().Used == false, "待機状態が無ければ確認を拒否（トークンは巻き戻して消費しない）");
    await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE SiteStates SET PendingAdminId={0} WHERE Id=1", a.UserId));
    Check((await Confirm(a.U, a.Token)).Code == 200, "状態を戻せば確認できる");
    var o = await Options(a.U);
    // 同時に2つの特権アカウントはできない：他に管理者がいれば完了を拒否。
    var admin = await h.SeedUser("state-admin", 1, admin: true);
    var snap = await Snap(h, a.UserId);
    var denied = await CompleteWith(a.U, o.Options, "newcred-state");
    Check(denied.Code is 400 or 401 && snap == await Snap(h, a.UserId) && !(await Site(h))!.Initialized && !(await UserById(h, a.UserId)).IsAdmin && await KeyCount(h, a.UserId) == 0, "他に管理者がいれば完了を拒否し、全体を巻き戻す（Initializedも元のまま）");
    // 管理者の復旧は特権アカウント（Bootstrap）を対象にできない。
    var (ac, _) = await h.Login(admin);
    var begin = await ac.Post("/api/admin/recovery/begin", new { targetId = a.UserId, reason = "合成の復旧理由" });
    Check(begin.Code == 400 && (await Snap(h, a.UserId)) == snap, "管理者の復旧は特権アカウントを対象にできない");
}

// ======================================================================================
// 9. UVなし・UserEntity不一致・検証失敗・既存Credential IDとの衝突の拒否
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Issued(h, "att");
    Check((await Confirm(x.U, x.Token)).Code == 200, "確認");
    var snap = await Snap(h, x.UserId);
    async Task Refused(string label, Action? setup, Action? reset, string newId = "att-key")
    {
        var o = await Options(x.U); setup?.Invoke();
        var r = await CompleteWith(x.U, o.Options, newId); bodies.Add(r.Body);
        reset?.Invoke();
        Check(r.Code == 400 && snap == await Snap(h, x.UserId), $"{label}は拒否し何も変えない");
    }
    await Refused("UVなし", () => h.Enroll.NotUserVerified = true, () => h.Enroll.NotUserVerified = false);
    await Refused("UserEntity不一致", () => h.Enroll.WrongUser = true, () => h.Enroll.WrongUser = false);
    await Refused("検証失敗", () => h.Enroll.Reject = true, () => h.Enroll.Reject = false);
    var other = await h.SeedUser("att-other", 1);
    snap = await Snap(h, x.UserId);
    await Refused("既存のCredential IDとの衝突", null, null, other.Key(1));
    var oldKey = await h.Db(d => d.UserPasskeys.AsNoTracking().SingleAsync(p => p.UserId == other.Id));
    Check(oldKey.UserId == other.Id, "他人のキーを付け替えない");
    // challengeの再使用・別challenge・期限切れ
    var o1 = await Options(x.U);
    var cred = Cred.Attestation(o1.Options, "att-reuse");
    var other2 = await Options(x.U); // 新しいchallengeが最新の1件
    Check((await x.U.Post(R + "complete", new { credential = cred })).Code == 400, "最新でない（置き換えられた）challengeは拒否");
    var o2 = await Options(x.U);
    h.Clock.Advance(EnrollmentAttemptStore.Lifetime + TimeSpan.FromSeconds(1));
    Check((await CompleteWith(x.U, o2.Options, "att-late")).Code is 400 or 401 && await KeyCount(h, x.UserId) == 0, "challengeの期限切れは拒否");
}

// ======================================================================================
// 10. 同時complete（複数ラウンド）・同時confirm：成功は1件だけ
// ======================================================================================
for (var round = 1; round <= 3; round++)
{
    // HTTP：同じ限定Cookieを持つ複数のクライアントから同じcredentialを同時に送る
    await using (var h = await Harness.StartAsync())
    {
        var x = await Issued(h, "race-h" + round);
        Check((await Confirm(x.U, x.Token)).Code == 200, "確認");
        var o = await Options(x.U);
        var credential = Cred.Attestation(o.Options, "race-http-" + round);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => x.U.Clone()).Select(c => c.Post(R + "complete", new { credential })));
        Check(results.Count(r => r.Code == 200) == 1 && await KeyCount(h, x.UserId) == 1 && (await Site(h))!.Initialized && (await UserById(h, x.UserId)).IsAdmin, $"同時complete（HTTP・ラウンド{round}）の成功は1件: {string.Join(",", results.Select(r => r.Code))}");
    }
    // サービス：登録試行のCookieを経由せず、DBの条件付きUPDATEとIMMEDIATEだけで一回限りになる（別DbContext・別キーを同時に）
    await using (var h = await Harness.StartAsync())
    {
        var y = await Issued(h, "race-s" + round);
        var confirms = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            using var scope = h.App.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<PrivilegedSetupService>().ConfirmAsync(y.Token, default);
        })));
        Check(confirms.Count(c => c is not null) == 1 && (await Tickets(h)).Count(t => !t.Used) == 1, $"同時confirm（ラウンド{round}）の成功は1件");
        var claims = confirms.Single(c => c is not null)!.Claims;
        var tasks = Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
        {
            using var scope = h.App.Services.CreateScope();
            var info = new UserPasskeyInfo(Encoding.UTF8.GetBytes($"race-svc-{round}-{i}"), [1, 2, 3], DateTimeOffset.UtcNow, 0, [], true, true, false, [], []);
            return await scope.ServiceProvider.GetRequiredService<PrivilegedSetupService>().CompleteAsync(claims, info, default);
        })).ToList();
        var svc = await Task.WhenAll(tasks);
        Check(svc.Count(r => r) == 1 && await KeyCount(h, y.UserId) == 1 && (await UserById(h, y.UserId)).IsAdmin && (await Site(h))!.Initialized, $"同時complete（サービス・ラウンド{round}）の成功は1件: {string.Join(",", svc)}");
    }
}

// ======================================================================================
// 11. 完了の途中失敗は全体を巻き戻す（トリガーで注入。Initializedも元に戻る）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Issued(h, "rb");
    Check((await Confirm(x.U, x.Token)).Code == 200, "確認");
    var triggers = new Dictionary<string, string>
    {
        ["fail_key"] = "CREATE TRIGGER fail_key BEFORE INSERT ON AspNetUserPasskeys BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_site"] = "CREATE TRIGGER fail_site BEFORE UPDATE ON SiteStates WHEN NEW.Initialized=1 BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_user"] = "CREATE TRIGGER fail_user BEFORE UPDATE ON AspNetUsers WHEN NEW.IsAdmin=1 BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["fail_grant"] = "CREATE TRIGGER fail_grant BEFORE UPDATE ON EmailTickets WHEN NEW.Used=1 AND OLD.Used=0 BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;",
        ["ignore_site"] = "CREATE TRIGGER ignore_site BEFORE UPDATE ON SiteStates WHEN NEW.Initialized=1 BEGIN SELECT RAISE(IGNORE); END;",
        ["ignore_user"] = "CREATE TRIGGER ignore_user BEFORE UPDATE ON AspNetUsers WHEN NEW.IsAdmin=1 BEGIN SELECT RAISE(IGNORE); END;"
    };
    foreach (var (name, sql) in triggers)
    {
        var o = await Options(x.U);
        var before = await Snap(h, x.UserId);
        await h.Db(d => d.Database.ExecuteSqlRawAsync(sql));
        var r = await CompleteWith(x.U, o.Options, "rb-" + name); bodies.Add(r.Body);
        Check(r.Code == 400 && !r.Body.Contains("synthetic"), $"途中の失敗（{name}）は固定の拒否（500にしない）");
        var site = (await Site(h))!;
        Check(before == await Snap(h, x.UserId) && !await h.Db(d => d.Audits.AnyAsync()) && !site.Initialized && site.PendingAdminId == x.UserId && !(await UserById(h, x.UserId)).IsAdmin && !(await UserById(h, x.UserId)).Enabled && await KeyCount(h, x.UserId) == 0,
            $"途中の失敗（{name}）で全体を巻き戻す（Initialized・IsAdmin・Enabled・グラント・キーが元のまま）");
        var dropIf = "DROP TRIGGER IF EXISTS " + name; await h.Db(d => d.Database.ExecuteSqlRawAsync(dropIf));
    }
    var okOptions = await Options(x.U);
    Check((await CompleteWith(x.U, okOptions.Options, "rb-ok")).Code == 200 && (await Site(h))!.Initialized && await KeyCount(h, x.UserId) == 1, "巻き戻した後は新しいchallengeで完了できる");
}

// ======================================================================================
// 12. HTTP境界：POST限定・クエリ禁止・Origin・CSRF・Content-Type・本文上限・厳格JSON・余分な項目
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var x = await Issued(h, "bnd");
    var c = x.U; var ok = "{\"token\":\"" + x.Token + "\"}";
    var snap = await Snap(h, x.UserId);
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
    Check(snap == await Snap(h, x.UserId), "境界で拒否した要求はトークンを消費せず何も変えない");
    Check((await c.Send(HttpMethod.Post, R + "confirm", ok)).Code == 200, "正しい要求は通る");
}

// ======================================================================================
// 13. レート制限：IP別（ポリシー）と特権アカウント別
// ======================================================================================
await using (var h = await Harness.StartAsync(o => o.UserPermitLimit = 3))
{
    var x = await Issued(h, "rate-u");
    Check((await Confirm(x.U, x.Token)).Code == 200, "確認");
    var codes = new List<int>(); for (var i = 0; i < 5; i++) codes.Add((await x.U.Get(R + "status")).Code);
    Check(codes.Take(3).All(c => c == 200) && codes.Skip(3).All(c => c == 429), $"特権アカウント別の上限を超えると429（{string.Join(',', codes)}）");
    h.Clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
    Check((await x.U.Get(R + "status")).Code == 200, "窓が明けると再び使える");
}
await using (var h = await Harness.StartAsync(o => o.IpPermitLimit = 3))
{
    var anon = h.NewClient();
    var codes = new List<int>(); for (var i = 0; i < 5; i++) codes.Add((await anon.Get(R + "status")).Code);
    Check(codes.Take(3).All(c => c == 401) && codes.Skip(3).All(c => c == 429), $"IP別の上限（sem-setup）を超えると429（{string.Join(',', codes)}）");
}

// ======================================================================================
// 15. メール未設定の配置：確認リンクを運用者の端末へ1回だけ表示（--link-to-terminal。MAIL-SETTINGS-WEB-DESIGN 10章⑤・QMAIL1 案A）
// ======================================================================================
{
    var o = new PrivilegedSetupOptions();
    Check(o.TerminalTokenLifetime == TimeSpan.FromMinutes(15) && o.TerminalGrantLifetime == TimeSpan.FromMinutes(45), "暫定値: 端末表示のリンク15分・確認後の限定セッション45分");
}
Task<CmdResult> Term(Harness h, string email, params string[] extra) => h.Setup(email, "合成 初期管理者", ["--link-to-terminal", .. extra]);
// 端末表示の成功出力から、リンクの行を除いた残り（固定語・案内）。リンクの行だけがトークンを含んでよい。
CmdResult WithoutLink(CmdResult r) => r with { Out = string.Join("\n", r.Out.Split('\n').Where(l => !l.Contains("token="))) };
async Task SeedActiveVerifiedBy(Harness h, string userId) => await h.Db(async d =>
{
    var rev = new Sem.Web.Core.MailSettingsRevision { Host = "smtp.example.invalid", Port = 587, Security = 0, FromAddress = "sem@example.invalid", FromDisplayName = "合成 送信者",
        CreatedAt = 1, CreatedBy = userId, VerifiedAt = 2, VerifiedBy = userId, State = "Verified", RowVersion = 1 };
    d.MailSettingsRevisions.Add(rev);
    d.MailSettingsStates.Add(new Sem.Web.Core.MailSettingsState { Id = 1, ActiveRevisionId = rev.Id, Epoch = 1, ChangedAt = 3, ChangedBy = userId });
    await d.SaveChangesAsync();
});
await using (var h = await Harness.StartAsync(mailSettings: false))
{
    var email = T.Email("term");
    // 標準出力が対話端末でない（パイプ・ファイル・コンテナのログ）：リンクを作らず、従来どおりの拒否（保全も作らない）
    h.Terminal = false;
    var nt = await Term(h, email);
    Check(nt.Code == 1 && nt.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=mail-not-configured" && nt.Out.Length == 0 && await UserCount(h) == 0 && await Site(h) is null && (await Tickets(h)).Count == 0 && Directory.GetDirectories(h.Backup).Length == 0,
        "標準出力が端末でなければリンクを作らず・表示せず、従来の拒否（mail-not-configured）にする");
    // 対話端末：1回だけ表示。メールは送らない。保存はハッシュだけ。
    h.Terminal = true;
    var r = await Term(h, email);
    var lines = r.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    var u = (await UserOf(h, email))!;
    Check(r.Code == 0 && r.Err.Length == 0 && lines.Length == 3 && lines[0].StartsWith("SEM_HOST_OPERATOR_OK command=setup-privileged result=created mail=terminal userId=" + u.Id + " snapshot=startup-") && lines[0].EndsWith(" expiresInMinutes=15"),
        $"端末表示の成功は固定語1行＋リンク1行＋案内1行（標準エラーは空） {WithoutLink(r).All}");
    Check(lines[1].StartsWith(h.Origin + "/#/account/setup?mode=terminal&token=") && lines.Count(l => l.Contains("token=")) == 1, "リンクは設定済みOriginから作り、1回だけ出す");
    var token = lines[1].Split("token=")[1]; collected.Add(token);
    Quiet(h, WithoutLink(r), "端末表示（リンクの行以外）");
    Check(h.Mail.All.Length == 0, "端末表示ではメールを送らない");
    var site = (await Site(h))!; var t0 = (await Tickets(h)).Single();
    Check(t0.Id.StartsWith(PrivilegedSetupService.TerminalTicketPrefix) && t0.Hash == AuthenticationSession.Hash(PrivilegedSetupService.TokenPurpose + token) && t0.Hash != token && !t0.Id.Contains(token) &&
          t0.Expires == h.Clock.Unix + 900 && site.PendingUntil == h.Clock.Unix + 3600 && u.Bootstrap && !u.Enabled && !u.EmailConfirmed,
        "端末表示のリンクはハッシュだけを保存し、期限15分（初期設定全体は1時間）");
    // 2回目の表示は拒否（有効なリンクがある間）
    var second = await Term(h, email, "--reissue");
    Check(second.Code == 1 && second.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=terminal-link-active" && second.Out.Length == 0 && (await Tickets(h)).Count == 1, "有効な端末表示のリンクがある間は、2回目の表示を拒否する");
    Check((await Term(h, T.Email("term-other"))).Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=pending-exists", "別の宛先でも進行中があれば拒否");
    Check(h.Mail.All.Length == 0 && !h.Logs.Text.Contains(token), "トークンはメール・ログへ出ない");
    // 確認 → メール送信設定の段階
    var c = h.NewClient();
    var conf = await Confirm(c, token); bodies.Add(conf.Body);
    Check(conf.Code == 200 && conf.Json().GetProperty("stage").GetString() == PrivilegedSetupService.MailStage && c.HasCookie(PrivilegedSetupEndpoints.SetupCookieName), "端末表示のリンクの確認後は mail-pending の段階");
    var status = await c.Get(R + "status"); bodies.Add(status.Body);
    Check(status.Code == 200 && status.Json().GetProperty("stage").GetString() == "mail-pending" && status.Json().EnumerateObject().Count() == 3, "状態は3項目のまま、段階が mail-pending");
    var grant = (await Tickets(h)).Single(x => !x.Used);
    Check(grant.Id.StartsWith(PrivilegedSetupService.TerminalGrantPrefix) && grant.Expires == h.Clock.Unix + 2700, "確認後の限定セッションは45分（初期設定全体の期限内）");
    Check((await Confirm(h.NewClient(), token)).Code == 400, "使用済みの端末表示のリンクは使い回せない");
    var early = await c.Post(R + "passkey-options", new { }); bodies.Add(early.Body);
    Check(early.Code == 409 && (await c.Post(R + "complete", new { credential = "{}" })).Code == 409 && await KeyCount(h, u.Id) == 0, "メール送信設定が有効になるまで、最初のキー登録も完了もできない（409）");
    var again = await Term(h, email, "--reissue");
    Check(again.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=terminal-link-active", "確認後の限定セッションが有効な間も、2回目の表示を拒否する");
    // 本人が確認した有効な設定ができたら、例外は無効・キー登録へ進める
    await SeedActiveVerifiedBy(h, u.Id);
    Check((await c.Get(R + "status")).Json().GetProperty("stage").GetString() == "passkey-pending", "本人が確認した設定が有効になると passkey-pending へ進む");
    var configured = await Term(h, email, "--reissue");
    Check(configured.Code == 1 && configured.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=mail-configured" && configured.Out.Length == 0, "メール送信設定が有効なら端末表示はできない（例外は無効）");
    var opt = await Options(c); Check(opt.Resp.Code == 200, "キー登録の開始");
    collected.Add("newcred-term");
    var done = await CompleteWith(c, opt.Options, "newcred-term"); bodies.Add(done.Body);
    var after = await UserById(h, u.Id);
    Check(done.Code == 200 && after.Enabled && after.IsAdmin && after.EmailConfirmed && after.Bootstrap && (await Site(h))!.Initialized, $"メール送信設定のあとで初期設定を完了できる {done.Code}");
    foreach (var x in new[] { nt, second, configured, again }) Quiet(h, x, "端末表示の拒否");
}
await using (var h = await Harness.StartAsync(mailSettings: false))
{
    // 期限切れ：リンク15分・確認後45分。期限切れの後は --reissue で新しいリンクを1回だけ表示でき、古いリンクは無効。
    h.Terminal = true;
    var email = T.Email("term-exp");
    var first = await Term(h, email); var token1 = first.Out.Split("token=")[1].Split('\n')[0].Trim(); collected.Add(token1);
    h.Clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));
    Check((await Confirm(h.NewClient(), token1)).Code == 400, "15分を過ぎた端末表示のリンクは使えない");
    var re = await Term(h, email, "--reissue"); var token2 = re.Out.Split("token=")[1].Split('\n')[0].Trim(); collected.Add(token2);
    Check(re.Code == 0 && re.Out.Contains("result=reissued mail=terminal") && token2 != token1, "期限切れの後は --reissue で新しいリンクを表示できる");
    Check((await Confirm(h.NewClient(), token1)).Code == 400, "古いリンクは再表示後も無効");
    var c = h.NewClient();
    Check((await Confirm(c, token2)).Code == 200, "新しいリンクで確認");
    h.Clock.Advance(TimeSpan.FromMinutes(45) + TimeSpan.FromSeconds(1));
    Check((await c.Get(R + "status")).Code == 401, "確認後45分を過ぎた限定セッションは使えない");
    Quiet(h, WithoutLink(re), "端末表示の再表示");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    // 環境変数でメール送信設定済み：例外は無効。何も作らない。
    h.Terminal = true;
    var r = await Term(h, T.Email("term-env"));
    Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=mail-configured" && r.Out.Length == 0 && await UserCount(h) == 0 && Directory.GetDirectories(h.Backup).Length == 0, "環境変数でメール設定済みなら端末表示はできない（何も作らない）");
}
await using (var h = await Harness.StartAsync(mailSettings: false, startHost: false))
{
    // DBの有効設定あり：例外は無効。
    await SeedActiveMail(h);
    h.Terminal = true;
    var r = await Term(h, T.Email("term-db"));
    Check(r.Code == 1 && r.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=mail-configured" && r.Out.Length == 0 && await Site(h) is null, "DBに有効なメール設定があれば端末表示はできない");
}

// ======================================================================================
// 16. 初回設定のWeb化 PR④（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.4・5章）：初期化待ちホストがブラウザーへ渡したトークン（psw:）
//     確認後は端末表示と同じ限定セッション（pstg:・メール送信設定の初回設定→UV必須のパスキー登録）になり、complete で初めて Initialized=1。
//     発行は初期化待ちホストが呼ぶのと同じ PrivilegedSetupOperator（web: true）。Web からの再発行は、Web 発行以外の有効なリンクを無効にしない。
// ======================================================================================
await using (var h = await Harness.StartAsync(mailSettings: false))
{
    async Task<PrivilegedSetupIssue> Web(string email, bool reissue, bool terminal = false)
    {
        using var scope = h.Svc.CreateScope();
        return await new PrivilegedSetupOperator(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), h.Clock, new PrivilegedSetupOptions()).IssueAsync(email, "合成 初期管理者", reissue, default, terminal: terminal, web: true);
    }
    // 旧版が残した psw: の行（発行はもうしない）：15分のトークン・待機全体は＋60分を合成で置く。
    async Task<string> LegacyTicket(string userId)
    {
        var token = "legacy-" + Guid.NewGuid().ToString("N"); collected.Add(token);
        await h.Db(async d => {
            await d.EmailTickets.Where(t => t.UserId == userId && !t.Used).ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true));
            d.EmailTickets.Add(new EmailTicket { Id = "psw:" + Guid.NewGuid().ToString("N"), UserId = userId, Hash = PrivilegedSetupService.TokenHash(token), Expires = h.Clock.Unix + 900 });
            (await d.SiteStates.SingleAsync()).PendingUntil = h.Clock.Unix + 3600;
            await d.SaveChangesAsync();
        });
        return token;
    }
    var email = T.Email("web");
    var threw = false;
    try { await Web(email, false, terminal: true); } catch (ArgumentException) { threw = true; }
    Check(threw && await UserCount(h) == 0, "Web からの端末表示の発行（psw:）はできない（ArgumentException・何も作らない）");
    var issued = await Web(email, false); collected.Add(issued.Token!);
    var t0 = (await Tickets(h)).Single();
    Check(issued.Result == PrivilegedSetupIssueResult.Created && !t0.Id.StartsWith("ps") && t0.Hash == PrivilegedSetupService.TokenHash(issued.Token!) && t0.Expires == h.Clock.Unix + 3600 &&
          (await Site(h))!.PendingUntil == t0.Expires && h.Mail.All.Length == 0, "Web の発行はメールのリンクの行（psw: を作らない）");
    var legacy = await LegacyTicket(issued.UserId!);
    // Web からの再発行（再開）：psw: だけが残る待機中は同じ利用者行を更新し、旧トークンを無効にする。
    var stamp = (await UserById(h, issued.UserId!)).SecurityStamp;
    var again = await Web(email, true); collected.Add(again.Token!);
    Check(again.Result == PrivilegedSetupIssueResult.Reissued && again.UserId == issued.UserId && (await UserById(h, issued.UserId!)).SecurityStamp != stamp &&
          (await Tickets(h)).Count(t => !t.Used) == 1 && (await Confirm(h.NewClient(), legacy)).Code == 400, "Web からの再発行：同じ行を更新・旧トークンは使えない");
    legacy = await LegacyTicket(issued.UserId!);
    var c = h.NewClient();
    var conf = await Confirm(c, legacy); bodies.Add(conf.Body);
    Check(conf.Code == 200 && conf.Json().GetProperty("stage").GetString() == PrivilegedSetupService.MailStage, "psw: のトークンの確認後は端末表示と同じ mail-pending の段階");
    var grant = (await Tickets(h)).Single(x => !x.Used);
    Check(grant.Id.StartsWith(PrivilegedSetupService.TerminalGrantPrefix) && grant.Expires == h.Clock.Unix + 2700, "確認後は pstg: の限定セッション（メール送信設定の初回設定を許す・45分）");
    // 確認後の限定セッション（pstg:）が有効な間は、Web からの再発行で無効にしない（ブラウザーの初期設定を横取りしない）。
    var blocked = await Web(T.Email("web-other"), true);
    Check(blocked.Result == PrivilegedSetupIssueResult.PendingExists && (await Tickets(h)).Single(x => !x.Used).Id == grant.Id, "Web 発行以外の有効なグラントがあれば Web からの再発行は pending-exists");
    var early = await c.Post(R + "passkey-options", new { }); bodies.Add(early.Body);
    Check(early.Code == 409 && !(await Site(h))!.Initialized, "メール送信設定が有効になるまで最初のキー登録へ進めない（Initialized=0 のまま）");
    await SeedActiveVerifiedBy(h, issued.UserId!);
    var opt = await Options(c); Check(opt.Resp.Code == 200, "キー登録の開始（UV必須）");
    collected.Add("newcred-web");
    var done = await CompleteWith(c, opt.Options, "newcred-web"); bodies.Add(done.Body);
    var after = await UserById(h, issued.UserId!);
    Check(done.Code == 200 && after.Enabled && after.IsAdmin && after.EmailConfirmed && (await Site(h)) is { Initialized: true, PendingAdminId: null }, "パスキー登録の完了で初めて Initialized=1・全体管理者");
    Check((await Web(T.Email("web-late"), false)).Result == PrivilegedSetupIssueResult.AlreadyInitialized && (await Web(T.Email("web-late"), true)).Result == PrivilegedSetupIssueResult.AlreadyInitialized,
        "初期化済みなら Web からの作成・再発行は already-initialized");
    Check(!h.Logs.Text.Contains(issued.Token!) && !h.Logs.Text.Contains(again.Token!) && !h.Logs.Text.Contains(legacy), "トークンはログへ出ない");
}
await using (var h = await Harness.StartAsync(startHost: false))
{
    // CLI のメールのリンク（接頭辞なし）が有効な待機中：Web からの再発行はそのリンクを無効にしない。
    var cli = await h.Setup(T.Email("web-cli"));
    Check(cli.Code == 0, "CLI のメール発行");
    using var scope = h.Svc.CreateScope();
    var r = await new PrivilegedSetupOperator(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), h.Clock, new PrivilegedSetupOptions()).IssueAsync(T.Email("web-cli2"), "合成", true, default, terminal: false, web: true);
    Check(r.Result == PrivilegedSetupIssueResult.PendingExists && (await Tickets(h)).Single() is { Used: false } t && !t.Id.StartsWith("ps"), "有効な CLI のメールのリンクがあれば Web からの再発行は pending-exists（リンクは有効のまま）");
}

// ======================================================================================
// 14. 平文・秘密がDB・応答・ログ・コマンド出力に無い
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var cmdOutputs = new List<CmdResult>();
    var email = T.Email("secrets");
    h.Mail.Throw = true; // 例外本文へ宛先・本文が入っても、出力へ漏れないこと
    var first = await h.Setup(email); cmdOutputs.Add(first);
    h.Mail.Throw = false;
    var second = await h.Setup(email, "合成 管理者", "--reissue"); cmdOutputs.Add(second);
    var x = new Ctx(h, email, TokenFromLastMail(h, email), (await UserOf(h, email))!.Id, h.NewClient());
    var failed = await Confirm(h.NewClient(), "wrong-" + Sentinel); bodies.Add(failed.Body);
    var r = await Full(x, "newcred-secrets");
    Check(r.Code == 200, "完了");
    var users = await h.Db(async d => (await d.Users.AsNoTracking().ToListAsync()).Select(u => { u.Email = null; u.UserName = null; u.NormalizedEmail = null; u.NormalizedUserName = null; return u; }).ToList());
    var dump = await h.Db(async d => JsonSerializer.Serialize(await d.EmailTickets.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.SiteStates.AsNoTracking().ToListAsync()) +
        JsonSerializer.Serialize(await d.Audits.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.PasskeyRecoveryOperations.AsNoTracking().ToListAsync())) + JsonSerializer.Serialize(users);
    var secrets = collected.Concat([x.Email, x.Email.ToUpperInvariant(), Sentinel, "example.invalid", "newcred-secrets"]).Distinct().ToList();
    foreach (var secret in secrets) Check(!dump.Contains(secret, StringComparison.Ordinal), "DB（確認チケット・SiteState・監査・他の列）に平文のトークン・challenge・メール・Credential IDが無い（メールはIdentityの正規化列だけ）");
    var stampNow = (await UserById(h, x.UserId)).SecurityStamp!;
    Check(!dump.Contains(x.Token) && !dump.Contains(AuthenticationSession.Hash("privileged-setup-email:" + "wrong-" + Sentinel)), "DBにはトークンのハッシュだけ");
    var logText = h.Logs.Text;
    foreach (var secret in secrets.Concat(["SMTP failed", stampNow])) Check(!logText.Contains(secret, StringComparison.Ordinal), "ログにトークン・challenge・宛先・Credential ID・stamp・例外本文が出ない");
    Check(logText.Contains("SEM_SETUP_BOUNDARY") && logText.Contains("confirm-accepted") && logText.Contains("complete-accepted"), "診断は段階と理由の固定語だけで記録される");
    foreach (var body in bodies) Check(!body.Contains(Sentinel) && !body.Contains("example.invalid") && !body.Contains("cred-") && secrets.All(s => !body.Contains(s)), "応答にトークン・宛先・Credential IDが出ない");
    foreach (var c in cmdOutputs) Quiet(h, c, "コマンド出力");
    var sideTables = await h.Db(async d => JsonSerializer.Serialize(await d.EmailTickets.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.SiteStates.AsNoTracking().ToListAsync()));
    Check(!sideTables.Contains(stampNow), "stampをチケット・SiteStateへ残さない");
}

Console.WriteLine($"特権初期設定（運用者コマンド＋発行済みトークンを消費する公開API）: {checks}検査成功。合成データ・一時ディレクトリの合成DB／鍵・loopbackのみ。");
Console.WriteLine("注意: パスキーの暗号検証（署名・challenge・Origin・RP）は固定結果の差し替え境界で代替した。標準Identityを呼ぶ実装が既定であることだけを検査している。実暗号検証（署名・challenge・Origin・RP）とパスキーでの実ログインはPR④の仮想認証器（CDP）のブラウザー検査で確認する。");

sealed record Ctx(Harness H, string Email, string Token, string UserId, Client U);
