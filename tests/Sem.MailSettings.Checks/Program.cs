using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using static T;

// メール送信設定API（MAIL-SETTINGS-WEB-DESIGN 10章③）の合成検査。実DB・実鍵・実SMTP・実メール・実個人情報には触れない
// （一時SQLite・使い捨て鍵・example.invalid・loopbackの偽SMTP 2台・合成の名前解決表）。
// 注意: パスキーの暗号検証（署名・challenge・Origin・RP）は固定結果の差し替え境界（IPasskeyReauthentication）で代替する。
//       TLS経路（STARTTLS／暗黙TLS・証明書検証）は偽SMTPが平文のため確認していない（検査用の差し込み口で平文にしている）。
var watch = Stopwatch.StartNew();
int checks = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception("検査失敗: " + label); checks++; }
const string PasswordA = "smtp-key-A-" + Sentinel + "-9f3k", PasswordB = "smtp-key-B-" + Sentinel + "-q8w2";
const string UserA = "smtp-user-a-" + Sentinel, UserB = "smtp-user-b-" + Sentinel;
const string HostA = "smtp-a.mailsettings.invalid", HostB = "smtp-b.mailsettings.invalid";
var secrets = new List<string> { PasswordA, PasswordB };

static MimeMessage Parse(string m) => MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(m)));
static string[] Received(FakeSmtpServer s) { lock (s.Messages) return s.Messages.ToArray(); }

var envSettings = new MailSettings("env-smtp.example.invalid", 587, MailSecurity.StartTls, "env-sender@example.invalid", null, null);
ConfiguredEmailSender WithEnv(Harness h, MailSettings? e) => new(h.App.Services.GetRequiredService<IServiceScopeFactory>(), h.App.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(), e, null);

// ---- 0. 製品の既定・規則 ----
{
    var services = new ServiceCollection().AddLogging().AddSemNativeAuthentication(new AuthenticationSettings("https://x.example.invalid", Path.Combine(Path.GetTempPath(), "sem-mail-settings-di-" + Guid.NewGuid().ToString("N"))));
    Check(services.Any(x => x.ServiceType == typeof(MailSettingsService) && x.Lifetime == ServiceLifetime.Scoped), "サービス登録（Scoped）");
    Check(services.All(x => x.ServiceType != typeof(MailProbeOverride)), "製品は検査用の差し込み口（MailProbeOverride）を登録しない");
    Check(services.Single(x => x.ServiceType == typeof(IPasskeyReauthentication)).ImplementationType == typeof(IdentityPasskeyReauthentication), "再認証の既定は標準Identity");
    var o = new MailSettingsOptions();
    Check(o.ChallengeLifetime == TimeSpan.FromMinutes(5) && o.VerificationLifetime == TimeSpan.FromMinutes(30) && o.ActivationWindow == TimeSpan.FromMinutes(30) &&
          o.TestSendUserLimit == 5 && o.TestSendIpLimit == 10 && o.TestSendWindow == TimeSpan.FromHours(1), "既定値：challenge5分・検証リンク30分・切替猶予30分・テスト送信5回/時（IP10回/時）");
    foreach (var addr in new[] { "127.0.0.1", "10.1.2.3", "172.16.0.1", "172.31.255.255", "192.168.0.1", "169.254.169.254", "100.64.0.1", "0.0.0.0", "224.0.0.1", "255.255.255.255",
                 "198.18.0.1", "192.0.2.1", "::1", "::", "fe80::1", "fd00::1", "fd00:ec2::254", "fc00::1", "fec0::1", "ff02::1", "::ffff:10.0.0.1", "::ffff:127.0.0.1",
                 "64:ff9b::a00:1", "2002:a00:1::1", "2001::1", "2001:db8::1", "::10.0.0.1" })
        Check(!MailEndpointGuard.AllowsAddress(IPAddress.Parse(addr)), "内部向けアドレスを拒否 " + addr);
    foreach (var addr in new[] { "93.184.216.34", "1.1.1.1", "2606:4700::1111", "2a00:1450:4001:80b::200e" })
        Check(MailEndpointGuard.AllowsAddress(IPAddress.Parse(addr)), "公開アドレスは許可 " + addr);
    Check(!MailEndpointGuard.Allows(IPAddress.Parse("10.0.0.1"), allowLoopback: true) && MailEndpointGuard.Allows(IPAddress.Loopback, allowLoopback: true), "検査用の差し込み口が許すのはループバックだけ（プライベートは許さない）");
    foreach (var bad in new[] { "127.0.0.1", "10.0.0.1", "[::1]", "::1", "0x7f.1", "2130706433", "1.2.3", "smtp..example.invalid", "-smtp.example.invalid", "smtp.example.invalid:25", "smtp example.invalid", "smtp\r\n.example.invalid", "ｓｍｔｐ.example.invalid", "" })
        Check(!MailSettingsRules.ValidHost(bad), "ホストの不正値を拒否 " + bad.Replace("\r\n", "CRLF"));
    Check(MailSettingsRules.ValidHost("smtp-relay.brevo.example") && MailSettingsRules.ValidHost("xn--smtp-xyz.example.invalid"), "DNS名は許可");
    Check(MailSettingsService.MaskUsername("abcdefgh") == "****efgh" && MailSettingsService.MaskUsername("abc") == "****" && MailSettingsService.MaskAddress("someone@example.invalid") == "s***@example.invalid", "ユーザー名・宛先の伏せ方");
}

// ---- 共通の流れ ----
async Task<string> Options(Client c, Seed u, string purpose)
{
    var r = await c.Post("reauth-options", new { purpose });
    Check(r.Code == 200, $"reauth-options {purpose} {r.Code} {r.Body}");
    return Cred.Assertion(r.Json().GetProperty("options").GetRawText(), u.Key);
}
object DraftBody(string credential, string host, int port, string username, string password, string operationId = "", string fromName = "合成 送信者", string security = "starttls", string from = "sender@example.invalid") =>
    new { operationId = operationId.Length == 0 ? Guid.NewGuid().ToString() : operationId, credential, host, port, security, username, password, fromAddress = from, fromDisplayName = fromName };
async Task<string> Draft(Client c, Seed u, string host, int port, string username, string password)
{
    var r = await c.Post("draft", DraftBody(await Options(c, u, "draft"), host, port, username, password));
    Check(r.Code == 200, $"draft {r.Code} {r.Body}");
    return r.Json().GetProperty("candidate").GetProperty("id").GetString()!;
}
async Task<string> TestSend(Client c, string revisionId, string expected = "accepted")
{
    var r = await c.Post("test-send", new { operationId = Guid.NewGuid().ToString(), revisionId });
    Check(r.Code == 200 && r.Str("result") == expected, $"test-send 期待={expected} {r.Code} {r.Body}");
    return r.Str("result")!;
}
string LastToken(FakeSmtpServer s, string revisionId)
{
    var m = Parse(Received(s)[^1]);
    Check(RevisionOf(m.TextBody ?? "") == revisionId, "検証メールのリンクは候補の改訂を指す");
    var token = TokenOf(m.TextBody ?? "");
    Check(token.Length == 43, "検証メールに256bitのトークン");
    secrets.Add(token);
    return token;
}
async Task<Resp> Verify(Client c, string revisionId, string token) => await c.Post("verify", new { revisionId, token });
async Task<Resp> Activate(Client c, Seed u, string revisionId, long epoch, string? operationId = null, string? credential = null) =>
    await c.Post("activate", new { operationId = operationId ?? Guid.NewGuid().ToString(), credential = credential ?? await Options(c, u, "activate"), revisionId, expectedEpoch = epoch });
async Task<Resp> Rollback(Client c, Seed u, long epoch, string? operationId = null, string? credential = null) =>
    await c.Post("rollback", new { operationId = operationId ?? Guid.NewGuid().ToString(), credential = credential ?? await Options(c, u, "rollback"), expectedEpoch = epoch });
async Task<EmailSendOutcome> SendVia(Harness h, string tag) =>
    await h.Sender.SendAsync(new OutgoingEmail(SemMessageId.For("mail-settings-check", tag + Guid.NewGuid()), Email("recipient-" + tag), "合成 件名", "合成 本文 " + tag), CancellationToken.None);

await using var a = new FakeSmtpServer("accept");
await using var b = new FakeSmtpServer("accept");

// ======================================================================================
// 1. 権限（401／403／404）と境界
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var admin = await h.SeedUser("perm-admin", admin: true);
    var member = await h.SeedUser("perm-member", admin: false);
    var bootstrap = await h.SeedUser("perm-bootstrap", admin: true, bootstrap: true);
    var anon = h.NewClient();
    Check((await anon.State()).Code == 401, "未認証の読取は401");
    Check((await anon.Post("reauth-options", new { purpose = "draft" })).Code == 401, "未認証の操作は401");
    var limited = h.NewClient();
    await limited.Get("/test/enrollment-cookie/" + member.Id); limited.ResetCsrf();
    Check((await limited.State()).Code == 403 && (await limited.Post("reauth-options", new { purpose = "draft" })).Code == 403, "限定セッション（登録用Cookie）は403");
    var mc = await h.Login(member);
    var memberCodes = new List<int> { (await mc.State()).Code };
    foreach (var action in new[] { "reauth-options", "draft", "test-send", "verify", "activate", "rollback" })
        memberCodes.Add((await mc.Post(action, new { nonsense = 1 })).Code);
    Check(memberCodes.All(x => x == 404), $"全体管理者以外は読取・全操作で404（入力検査より先。{string.Join(',', memberCodes)}）");
    var bc = await h.Login(bootstrap);
    Check((await bc.State()).Code == 200, "特権アカウント（全体管理者）は読取できる");
    var c = await h.Login(admin);
    var s = await c.State();
    Check(s.Code == 200 && s.Str("status") == "unset" && s.Json().GetProperty("epoch").GetInt64() == 0 && s.Json().GetProperty("active").ValueKind == JsonValueKind.Null, "未設定の状態");
    // ---- 10章⑥ 環境変数の警告：状態APIは「環境変数の設定があるか」だけを返し、値を返さない。起動時の固定語はDBの有効設定の有無で変わる ----
    Check(await WithEnv(h, null).EnvironmentNoticeAsync(CancellationToken.None) is null && s.Json().GetProperty("environmentConfigured").GetBoolean() == false, "環境変数が無ければ警告なし（状態APIも false）");
    Check(await WithEnv(h, envSettings).EnvironmentNoticeAsync(CancellationToken.None) == "SEM_MAIL_ENV_IN_USE", "環境変数だけで動作中なら起動時に SEM_MAIL_ENV_IN_USE");
    h.EnvironmentConfigured = true;
    var sEnv = await c.State();
    Check(sEnv.Str("status") == "env" && sEnv.Json().GetProperty("environmentConfigured").GetBoolean() && !sEnv.Body.Contains("env-smtp") && !sEnv.Body.Contains("env-sender") && !sEnv.Body.Contains("SEM_MAIL_SMTP"),
          "環境変数だけの状態は status=env・environmentConfigured=true（ホスト・差出人・変数名・パスワードファイルを返さない）");
    h.EnvironmentConfigured = false;
    Check(s.Raw.Headers.CacheControl?.NoStore == true, "応答は no-store");
    Check(s.Str("operatorAddress") == "m***@example.invalid" && !s.Body.Contains(Sentinel), "操作者のアドレスは伏せて返す");
    Check((await c.Send(HttpMethod.Get, Base + "state?x=1", sendOrigin: false, csrfHeader: false)).Code == 400, "クエリ文字列は400");
    Check((await c.Send(HttpMethod.Post, Base + "state", "{}")).Code == 405, "stateはGETだけ");
    Check((await c.Send(HttpMethod.Get, Base + "draft", sendOrigin: false, csrfHeader: false)).Code == 405, "操作はPOSTだけ");
    Check((await c.Send(HttpMethod.Post, Base + "nope", "{}")).Code == 404, "未知の操作は404");
    Check((await c.Send(HttpMethod.Post, Base + "reauth-options", "{\"purpose\":\"draft\"}", origin: "https://evil.example.invalid")).Code == 403, "Origin不一致は403");
    Check((await c.Send(HttpMethod.Post, Base + "reauth-options", "{\"purpose\":\"draft\"}", sendOrigin: false)).Code == 403, "Originなしは403");
    Check((await c.Send(HttpMethod.Post, Base + "reauth-options", "{\"purpose\":\"draft\"}", csrfHeader: false)).Code == 400, "CSRFトークンなしは400");
    Check((await c.Send(HttpMethod.Post, Base + "test-send", "{\"operationId\":\"" + new string('a', 2000) + "\"}")).Code == 413, "本文の上限（1KiB）を超えると413");
    Check((await c.Send(HttpMethod.Post, Base + "draft", "{\"x\":\"" + new string('a', 70_000) + "\"}")).Code == 413, "本文の上限（64KiB）を超えると413");
    Check((await c.Post("reauth-options", new { purpose = "delete" })).Code == 400, "未知の再認証用途は400");
}

// ======================================================================================
// 2. 再認証なし・不正な再認証の拒否、入力検査（ヘッダー注入・IPリテラル・ポート）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    var admin = await h.SeedUser("reauth-admin", admin: true);
    var other = await h.SeedUser("reauth-other", admin: true);
    var c = await h.Login(admin);
    var oc = await h.Login(other);
    async Task<int> RevisionCount() => await h.Db(d => d.MailSettingsRevisions.CountAsync());
    // 再認証なし（発行していないchallenge）
    var fake = Cred.Assertion(JsonSerializer.Serialize(new { challenge = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" }), admin.Key);
    var r = await c.Post("draft", DraftBody(fake, HostA, 587, UserA, PasswordA));
    Check(r.Code == 400 && r.Str("code") == "reauthentication" && await RevisionCount() == 0, "再認証なしの候補保存は拒否・改訂を作らない");
    Check((await c.Post("draft", DraftBody("{}", HostA, 587, UserA, PasswordA))).Code == 400 && await RevisionCount() == 0, "credentialが不正なら拒否");
    // 用途違い（切替用のchallengeで候補保存）
    var activateCred = await Options(c, admin, "activate");
    Check((await c.Post("draft", DraftBody(activateCred, HostA, 587, UserA, PasswordA))).Str("code") == "reauthentication", "別用途のchallengeは使えない");
    // 他人のchallenge
    var otherCred = await Options(oc, other, "draft");
    Check((await c.Post("draft", DraftBody(otherCred, HostA, 587, UserA, PasswordA))).Str("code") == "reauthentication", "他人（別セッション）のchallengeは使えない");
    // UVなし・別ユーザー
    h.Reauth.NotUserVerified = true;
    Check((await c.Post("draft", DraftBody(await Options(c, admin, "draft"), HostA, 587, UserA, PasswordA))).Str("code") == "reauthentication", "UVなしは拒否");
    h.Reauth.NotUserVerified = false; h.Reauth.WrongUser = true;
    Check((await c.Post("draft", DraftBody(await Options(c, admin, "draft"), HostA, 587, UserA, PasswordA))).Str("code") == "reauthentication", "本人以外の鍵は拒否");
    h.Reauth.WrongUser = false;
    // 一回限り・期限
    var once = await Options(c, admin, "draft");
    Check((await c.Post("draft", DraftBody(once, HostA, 587, UserA, PasswordA))).Code == 200, "正しい再認証で候補を保存");
    Check((await c.Post("draft", DraftBody(once, HostA, 587, UserA, PasswordA))).Str("code") == "reauthentication", "同じchallengeは2回使えない");
    var late = await Options(c, admin, "draft");
    h.Clock.Advance(TimeSpan.FromMinutes(6));
    Check((await c.Post("draft", DraftBody(late, HostA, 587, UserA, PasswordA))).Str("code") == "reauthentication", "期限切れ（5分）のchallengeは使えない");
    // 入力検査（入力値は応答に出さない）。再認証は消費されない（入力検査が先）。
    async Task Bad(object body, string code, string label)
    {
        var x = await c.Post("draft", body);
        Check(x.Code == 400 && x.Str("code") == code && !x.Body.Contains(Sentinel), label + $"（{x.Body}）");
    }
    var cred = await Options(c, admin, "draft");
    await Bad(DraftBody(cred, "127.0.0.1", 587, UserA, PasswordA), "host", "IPリテラルのホストは拒否");
    await Bad(DraftBody(cred, "[::1]", 587, UserA, PasswordA), "host", "IPv6リテラルのホストは拒否");
    await Bad(DraftBody(cred, HostA, 25, UserA, PasswordA), "port", "許可リスト外のポートは拒否");
    await Bad(DraftBody(cred, HostA, 587, UserA, PasswordA, security: "none"), "security", "平文の接続方式は選べない");
    await Bad(DraftBody(cred, HostA, 587, UserA, PasswordA, fromName: "名前\r\nBcc: x@example.invalid"), "fromDisplayName", "差出人名の改行（ヘッダー注入）を拒否");
    await Bad(DraftBody(cred, HostA, 587, UserA, PasswordA, fromName: "名前\u2028x"), "fromDisplayName", "差出人名の行区切りを拒否");
    await Bad(DraftBody(cred, HostA, 587, UserA, PasswordA, from: "Name <sender@example.invalid>"), "fromAddress", "表示名つきの差出人アドレスを拒否");
    await Bad(DraftBody(cred, HostA, 587, UserA, PasswordA, from: "sender@example.invalid\r\nBcc: x@example.invalid"), "fromAddress", "差出人アドレスの改行を拒否");
    await Bad(DraftBody(cred, HostA, 587, "user\nname", PasswordA), "username", "ユーザー名の改行を拒否");
    await Bad(DraftBody(cred, HostA, 587, "", PasswordA), "password", "認証なしでパスワードだけは受けない");
    await Bad(DraftBody(cred, HostA, 587, UserA, "pass\u0000word"), "password", "パスワードの制御文字を拒否");
    await Bad(new { operationId = Guid.NewGuid().ToString(), credential = cred, host = HostA, port = 587, security = "starttls", username = UserA, password = PasswordA, fromAddress = "sender@example.invalid", fromDisplayName = "x", replyTo = "r@example.invalid" }, "body", "Reply-To等の余分な項目は拒否");
    await Bad(DraftBody(cred, HostA, 587, UserA, PasswordA, operationId: "not-a-guid"), "operationId", "operationIdはGUIDだけ");
    Check((await c.Post("draft", DraftBody(cred, HostA, 587, "", ""))).Code == 200, "入力検査の失敗ではchallengeを消費しない（同じchallengeで保存できる）");
    // 新規の改訂で「引き継ぐ」パスワードが無い
    var noInherit = await c.Post("draft", DraftBody(await Options(c, admin, "draft"), HostA, 587, UserA, ""));
    Check(noInherit.Code == 400 && noInherit.Str("code") == "password", "有効な改訂が無いときパスワード空欄（引き継ぎ）は拒否");
}

// ======================================================================================
// 3. 一連の流れ：A候補→テスト送信→検証→切替→B候補（パスワード引き継ぎ）→同時切替→B停止→巻き戻し→Aで送れる
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    h.Names[HostA] = [IPAddress.Loopback]; h.Names[HostB] = [IPAddress.Loopback];
    h.Ports[587] = a.Port; h.Ports[2525] = b.Port;
    var admin = await h.SeedUser("flow-admin", admin: true);
    var admin2 = await h.SeedUser("flow-admin2", admin: true);
    var c = await h.Login(admin); var c2 = await h.Login(admin2);
    Check(await SendVia(h, "before") == EmailSendOutcome.NotConfigured, "設定が無い間の送信器は NotConfigured");

    var revA = await Draft(c, admin, HostA, 587, UserA, PasswordA);
    var st = (await c.State()).Json();
    var cand = st.GetProperty("candidate").GetProperty("revision");
    Check(st.GetProperty("status").GetString() == "unset" && cand.GetProperty("state").GetString() == "draft" && cand.GetProperty("host").GetString() == HostA &&
          cand.GetProperty("username").GetString() == "****" + UserA[^4..] && cand.GetProperty("passwordSet").GetBoolean() && !cand.TryGetProperty("password", out _), "候補は Draft・ホストは表示・ユーザー名は伏せる・パスワードは有無だけ");
    Check((await Activate(c, admin, revA, 0)).Str("code") == "not-verified", "未検証の候補は切り替えられない（409）");
    var before = Received(a).Length;
    await TestSend(c, revA);
    Check(Received(a).Length == before + 1 && a.AuthUser == UserA && a.AuthPassword == PasswordA, "テスト送信は候補の設定（ユーザー名・パスワード）で送る");
    var msg = Parse(Received(a)[^1]);
    Check(msg.To.Mailboxes.Single().Address == admin.Email && msg.From.Mailboxes.Single().Name == "合成 送信者" && msg.From.Mailboxes.Single().Address == "sender@example.invalid", "宛先は操作者本人だけ・差出人名つき");
    var tokenA = LastToken(a, revA);
    Check((await c.State()).Json().GetProperty("candidate").GetProperty("verificationPending").GetBoolean(), "テスト送信後は確認待ち");
    Check((await Verify(c, revA, tokenA[..^1] + (tokenA[^1] == 'A' ? 'B' : 'A'))).Code == 400, "誤ったトークンは拒否");
    Check((await Verify(c2, revA, tokenA)).Code == 400, "テスト送信した本人以外（別の管理者）では確認できない");
    Check((await Activate(c, admin, revA, 0)).Str("code") == "not-verified", "確認前は切り替えられない");
    var v = await Verify(c, revA, tokenA);
    Check(v.Code == 200 && v.Json().GetProperty("candidate").GetProperty("state").GetString() == "verified", "ボタン操作で確認すると Verified");
    Check((await Verify(c, revA, tokenA)).Code == 400, "確認リンクは一回限り");
    Check((await Activate(c, admin, revA, 5)).Str("code") == "expectedEpoch", "expectedEpoch が違えば409");
    var act = await Activate(c, admin, revA, 0);
    Check(act.Code == 200 && act.Str("status") == "active" && act.Json().GetProperty("epoch").GetInt64() == 1 && act.Json().GetProperty("active").GetProperty("id").GetString() == revA, "切り替え（Epoch 1）");
    Check(await SendVia(h, "a1") == EmailSendOutcome.Accepted && Received(a).Length == before + 2, "切り替え後は送信器がDBの有効設定（A）で送る");
    h.EnvironmentConfigured = true;
    var sBoth = await c.State();
    Check(sBoth.Str("status") == "active" && sBoth.Json().GetProperty("environmentConfigured").GetBoolean() && !sBoth.Body.Contains("env-smtp") && !sBoth.Body.Contains("env-sender"),
          "DBの有効設定と環境変数が両方あれば status=active・environmentConfigured=true（環境変数は無視されている。値は返さない）");
    Check(await WithEnv(h, envSettings).EnvironmentNoticeAsync(CancellationToken.None) == "SEM_MAIL_ENV_IGNORED" && await WithEnv(h, null).EnvironmentNoticeAsync(CancellationToken.None) is null,
          "DBの有効設定があり環境変数も残っていれば起動時に SEM_MAIL_ENV_IGNORED（環境変数が無ければ警告なし）");
    h.EnvironmentConfigured = false;

    // B候補：パスワード空欄＝Aから引き継ぐ（保護済みの値を複製）
    var revB = await Draft(c, admin, HostB, 2525, UserB, "");
    var protectedA = await h.Db(d => d.MailSettingsRevisions.AsNoTracking().Where(x => x.Id == revA).Select(x => x.ProtectedPassword).SingleAsync());
    var protectedB = await h.Db(d => d.MailSettingsRevisions.AsNoTracking().Where(x => x.Id == revB).Select(x => x.ProtectedPassword).SingleAsync());
    Check(protectedB is not null && protectedA!.SequenceEqual(protectedB), "パスワード空欄は有効な改訂の保護済みの値を引き継ぐ");
    await TestSend(c, revB);
    Check(b.AuthUser == UserB && b.AuthPassword == PasswordA, "引き継いだパスワードでBへ送る");
    var tokenB = LastToken(b, revB);
    Check((await Verify(c, revB, tokenB)).Code == 200, "Bを確認");
    // 同時要求：2人の管理者が同じ expectedEpoch で切り替え→成功は1件だけ
    var credA = await Options(c, admin, "activate"); var credB = await Options(c2, admin2, "activate");
    var both = await Task.WhenAll(Activate(c, admin, revB, 1, credential: credA), Activate(c2, admin2, revB, 1, credential: credB));
    Check(both.Count(x => x.Code == 200) == 1 && both.Count(x => x.Code == 409) == 1, $"同時の切り替えは1件だけ成功し、他方は409（{both[0].Code},{both[1].Code}）");
    var st2 = (await c.State()).Json();
    Check(st2.GetProperty("epoch").GetInt64() == 2 && st2.GetProperty("active").GetProperty("id").GetString() == revB && st2.GetProperty("previous").GetProperty("id").GetString() == revA, "有効＝B・直前＝A・Epoch 2");
    var aCount = Received(a).Length;
    Check(await SendVia(h, "b1") == EmailSendOutcome.Accepted && Received(b).Count(m => Parse(m).Subject == "合成 件名") == 1 && Received(a).Length == aCount, "Epochの変化で送信器が読み直し、Bで送る");

    // 巻き戻し演習：Bを停止→送れない→Aへ戻す→Aで送れる
    await b.DisposeAsync();
    Check(await SendVia(h, "b-down") != EmailSendOutcome.Accepted, "Bを停止すると送れない（成功扱いにしない）");
    var noCred = Cred.Assertion(JsonSerializer.Serialize(new { challenge = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB" }), admin.Key);
    Check((await Rollback(c, admin, 2, credential: noCred)).Str("code") == "reauthentication", "再認証なしの巻き戻しは拒否");
    Check((await Rollback(c, admin, 1)).Str("code") == "expectedEpoch", "巻き戻しも expectedEpoch 条件付き");
    var rbOp = Guid.NewGuid().ToString();
    var rb = await Rollback(c, admin, 2, operationId: rbOp);
    Check(rb.Code == 200 && rb.Json().GetProperty("epoch").GetInt64() == 3 && rb.Json().GetProperty("active").GetProperty("id").GetString() == revA &&
          rb.Json().GetProperty("previous").GetProperty("id").GetString() == revB, "巻き戻しは有効と直前を入れ替える（再検証なし・Epoch 3）");
    Check(await SendVia(h, "a2") == EmailSendOutcome.Accepted && Received(a).Length == aCount + 1, "巻き戻し後はAで送れる");
    // 冪等：同じ operationId の再送は2回目の入れ替えをしない
    var replay = await Rollback(c, admin, 2, operationId: rbOp);
    Check(replay.Code == 200 && replay.Json().GetProperty("epoch").GetInt64() == 3 && replay.Json().GetProperty("active").GetProperty("id").GetString() == revA, "巻き戻しの再送は同じ結果（入れ替えを繰り返さない）");
    Check((await Activate(c, admin, revB, 3, operationId: rbOp)).Str("code") == "operationId", "同じ operationId を別の操作に使うと409");
    // 監査：固定語の Action・改訂ID・項目名と結果コードだけ
    var audits = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action.StartsWith("mail-settings.")).ToListAsync());
    Check(audits.Count(x => x.Action == MailSettingsService.DraftAction) == 2 && audits.Count(x => x.Action == MailSettingsService.TestSentAction) == 2 &&
          audits.Count(x => x.Action == MailSettingsService.VerifiedAction) == 2 && audits.Count(x => x.Action == MailSettingsService.ActivatedAction) == 2 &&
          audits.Count(x => x.Action == MailSettingsService.RolledBackAction) == 1, "監査は候補保存・テスト送信・検証・切替・巻き戻しを1件ずつ記録");
    Check(audits.Single(x => x.EntityId == revA && x.Action == MailSettingsService.DraftAction).Detail == "候補の保存：変更項目=host,port,security,username,password,fromAddress,fromDisplayName" &&
          audits.Single(x => x.EntityId == revB && x.Action == MailSettingsService.DraftAction).Detail == "候補の保存：変更項目=host,port,username" &&
          audits.Where(x => x.Action == MailSettingsService.TestSentAction).All(x => x.Detail == "テスト送信：結果=accepted"), "監査の詳細は項目名と結果コードだけ");
    var auditText = JsonSerializer.Serialize(audits);
    foreach (var secret in secrets.Concat([HostA, HostB, UserA, UserB, Sentinel, "sender@example.invalid"]))
        Check(!auditText.Contains(secret, StringComparison.Ordinal), "監査にパスワード・ホスト・ユーザー名・アドレス・トークンを書かない");
    Check(audits.All(x => x.ActorId == admin.Id || x.ActorId == admin2.Id), "監査は操作者を記録する");

    // 秘密：応答・DBの平文・DBファイル・ログに無い
    var dbText = await h.Db(async d => JsonSerializer.Serialize(await d.MailSettingsRevisions.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.EmailTickets.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.MailSettingsStates.AsNoTracking().ToListAsync()));
    var files = Directory.GetFiles(h.Dir, "mail-settings.db*").Select(f => { using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var ms = new MemoryStream(); fs.CopyTo(ms); return ms.ToArray(); }).ToArray();
    foreach (var secret in secrets)
    {
        Check(!dbText.Contains(secret, StringComparison.Ordinal), "DBの値にパスワード・トークンの平文が無い");
        var bytes = Encoding.UTF8.GetBytes(secret);
        Check(files.All(f => f.AsSpan().IndexOf(bytes) < 0), "DBファイルのバイト列にパスワード・トークンの平文が無い");
    }
    var logText = h.Logs.Text;
    Check(logText.Contains("SEM_MAIL_SETTINGS_BOUNDARY"), "診断は固定語で記録される");
    foreach (var secret in secrets.Concat([HostA, HostB, UserA, UserB, Sentinel])) Check(!logText.Contains(secret, StringComparison.Ordinal), "ログにパスワード・ホスト・ユーザー名・宛先・トークンを出さない");
    foreach (var body in Bodies) Check(secrets.All(x => !body.Contains(x, StringComparison.Ordinal)), "応答にパスワード・トークンを出さない");
}

// ======================================================================================
// 4. 期限切れ・古い候補・冪等の再送
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    await using var c1 = new FakeSmtpServer("accept");
    h.Names[HostA] = [IPAddress.Loopback]; h.Ports[587] = c1.Port;
    var admin = await h.SeedUser("expiry-admin", admin: true);
    var c = await h.Login(admin);
    // 検証リンクの期限（30分）
    var r1 = await Draft(c, admin, HostA, 587, UserA, PasswordA);
    await TestSend(c, r1);
    var t1 = LastToken(c1, r1);
    h.Clock.Advance(TimeSpan.FromMinutes(31));
    Check((await Verify(c, r1, t1)).Str("code") == "verification", "期限切れ（30分）の検証リンクは拒否");
    // 再送で前のリンクは無効
    await TestSend(c, r1);
    var t2 = LastToken(c1, r1);
    await TestSend(c, r1);
    var t3 = LastToken(c1, r1);
    Check((await Verify(c, r1, t2)).Code == 400, "テスト送信をやり直すと前のリンクは無効");
    Check((await Verify(c, r1, t3)).Code == 200, "最新のリンクで確認できる");
    // 検証から切替までの猶予（30分）
    h.Clock.Advance(TimeSpan.FromMinutes(31));
    Check((await Activate(c, admin, r1, 0)).Str("code") == "verification-expired", "検証から30分を過ぎた候補は切り替えられない");
    // 新しい候補で古い候補は無効（リンク・テスト送信・切替とも）
    var r2 = await Draft(c, admin, HostA, 587, UserA, PasswordA);
    await TestSend(c, r2);
    var t4 = LastToken(c1, r2);
    var r3 = await Draft(c, admin, HostA, 587, UserA, PasswordB);
    Check((await Verify(c, r2, t4)).Code == 400, "別の候補を保存すると前の候補の検証リンクは無効");
    var stale = await c.Post("test-send", new { operationId = Guid.NewGuid().ToString(), revisionId = r2 });
    Check(stale.Code == 409 && stale.Str("code") == "not-candidate", "前の候補へはテスト送信できない");
    Check(await h.Db(d => d.MailSettingsRevisions.Where(x => x.Id == r1 || x.Id == r2).AllAsync(x => x.State == "Superseded")), "前の候補は Superseded");
    // 冪等：候補保存の再送
    var op = Guid.NewGuid().ToString();
    var first = await c.Post("draft", DraftBody(await Options(c, admin, "draft"), HostA, 587, UserA, PasswordA, operationId: op));
    var count = await h.Db(d => d.MailSettingsRevisions.CountAsync());
    var again = await c.Post("draft", DraftBody("{\"not\":\"used\"}", HostA, 587, UserA, PasswordA, operationId: op));
    Check(first.Code == 200 && again.Code == 200 && again.Json().GetProperty("candidate").GetProperty("id").GetString() == first.Json().GetProperty("candidate").GetProperty("id").GetString() &&
          await h.Db(d => d.MailSettingsRevisions.CountAsync()) == count, "同じ operationId・同じ内容の再送は同じ候補を返し、改訂を増やさない");
    Check((await c.Post("draft", DraftBody("{}", HostA, 465, UserA, PasswordA, operationId: op))).Str("code") == "operationId", "同じ operationId で内容が違えば409");
    Check((await c.Post("draft", DraftBody("{}", HostA, 587, UserA, PasswordB, operationId: op))).Str("code") == "operationId", "同じ operationId でパスワードが違えば409");
    // 冪等：テスト送信の再送は2通目を送らない
    var revNow = first.Json().GetProperty("candidate").GetProperty("id").GetString()!;
    var top = Guid.NewGuid().ToString();
    var n0 = Received(c1).Length;
    var s1 = await c.Post("test-send", new { operationId = top, revisionId = revNow });
    var s2 = await c.Post("test-send", new { operationId = top, revisionId = revNow });
    Check(s1.Str("result") == "accepted" && s2.Code == 200 && s2.Str("result") == "accepted" && Received(c1).Length == n0 + 1, "同じ operationId のテスト送信の再送は送り直さない");
    _ = r3;
}

// ======================================================================================
// 5. SSRF：内部向けアドレスへ接続しない・テスト送信の結果コード
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    await using var trap = new FakeSmtpServer("accept");
    h.Ports[587] = trap.Port; h.Ports[465] = trap.Port; h.Ports[2525] = trap.Port;
    var admin = await h.SeedUser("ssrf-admin", admin: true);
    var c = await h.Login(admin);
    foreach (var (name, addrs) in new (string, string[])[] {
        ("private.mailsettings.invalid", ["10.0.0.5"]), ("metadata.mailsettings.invalid", ["169.254.169.254"]), ("ula.mailsettings.invalid", ["fd00:ec2::254"]),
        ("mixed.mailsettings.invalid", ["93.184.216.34", "192.168.1.10"]), ("mapped.mailsettings.invalid", ["::ffff:10.0.0.1"]), ("empty.mailsettings.invalid", []) })
    {
        h.Names[name] = addrs.Select(IPAddress.Parse).ToArray();
        var rev = await Draft(c, admin, name, 587, "", "");
        var before = trap.Connections;
        await TestSend(c, rev, "address-rejected");
        Check(trap.Connections == before, "内部向けアドレスを含む名前へは接続しない " + name);
    }
    // 検査用の差し込み口でも、ループバックを許さなければ拒否（製品の規則）
    h.Names[HostA] = [IPAddress.Loopback];
    h.Probe.AllowLoopback = false;
    var loop = await Draft(c, admin, HostA, 587, "", "");
    await TestSend(c, loop, "address-rejected");
    h.Probe.AllowLoopback = true;
    // 名前解決できない・接続拒否・認証失敗・宛先拒否・TLS非対応・応答なし
    var unresolved = await Draft(c, admin, "unknown.mailsettings.invalid", 587, "", "");
    await TestSend(c, unresolved, "connect-failed");
    h.Ports[465] = 1;
    var refused = await Draft(c, admin, HostA, 465, "", "");
    await TestSend(c, refused, "connect-failed");
    await using var authfail = new FakeSmtpServer("authfail");
    h.Ports[2525] = authfail.Port;
    var auth = await Draft(c, admin, HostA, 2525, UserA, PasswordA);
    var authResp = await c.Post("test-send", new { operationId = Guid.NewGuid().ToString(), revisionId = auth });
    Check(authResp.Str("result") == "auth-failed" && authResp.Json().GetProperty("expiresAt").ValueKind == JsonValueKind.Null && !authResp.Body.Contains("535") && !authResp.Body.Contains(HostA), "認証失敗は固定の結果コードだけ（SMTP応答・ホストを返さない）");
    Check(!(await c.State()).Json().GetProperty("candidate").GetProperty("verificationPending").GetBoolean(), "送信に失敗したら検証リンクは無効");
    await using var rcpt = new FakeSmtpServer("rcpt550");
    h.Ports[2525] = rcpt.Port;
    await TestSend(c, await Draft(c, admin, HostA, 2525, "", ""), "rejected");
    await using var silent = new FakeSmtpServer("silent");
    h.Ports[2525] = silent.Port;
    h.Options.TestSendTimeout = TimeSpan.FromSeconds(2);
    await TestSend(c, await Draft(c, admin, HostA, 2525, "", ""), "timeout");
    Check(trap.Connections == 0, "SSRFの検査で偽SMTPへ一度も接続していない");
}
// STARTTLS 非対応のサーバーは tls-failed（差し込み口で平文を指定しない構成）
await using (var h = await Harness.StartAsync())
{
    await using var plain = new FakeSmtpServer("accept");
    var admin = await h.SeedUser("tls-admin", admin: true);
    var c = await h.Login(admin);
    var probe = h.App.Services.GetRequiredService<MailProbeOverride>();
    h.Names[HostA] = [IPAddress.Loopback]; h.Ports[587] = plain.Port;
    var rev = await Draft(c, admin, HostA, 587, "", "");
    // 平文を指定しない差し込み口（ループバック・ポート写像・名前解決だけ）で、候補と同じ接続先へテスト送信の本体を直接呼ぶ。
    var result = await MailProbe.SendAsync(new MailProbeTarget(HostA, 587, MailSecurity.StartTls, null, null, "sender@example.invalid", "合成"),
        new OutgoingEmail(SemMessageId.For("tls-check", rev), admin.Email, "件名", "本文"), TimeSpan.FromSeconds(5),
        new MailProbeOverride { AllowLoopback = true, PortMap = probe.PortMap, Resolve = probe.Resolve }, CancellationToken.None);
    Check(result == MailProbeResult.TlsFailed && Received(plain).Length == 0, "STARTTLS を広告しないサーバーへは平文で送らない（tls-failed）");
}

// ======================================================================================
// 6. 流量制限
// ======================================================================================
await using (var h = await Harness.StartAsync(o => { o.TestSendUserLimit = 2; o.TestSendIpLimit = 3; o.VerifyUserLimit = 2; }))
{
    await using var s1 = new FakeSmtpServer("accept");
    h.Names[HostA] = [IPAddress.Loopback]; h.Ports[587] = s1.Port;
    var u1 = await h.SeedUser("rate-1", admin: true); var u2 = await h.SeedUser("rate-2", admin: true);
    var c1 = await h.Login(u1); var c2 = await h.Login(u2);
    var rev = await Draft(c1, u1, HostA, 587, "", "");
    var codes = new List<int>();
    for (var i = 0; i < 3; i++) codes.Add((await c1.Post("test-send", new { operationId = Guid.NewGuid().ToString(), revisionId = rev })).Code);
    Check(codes.SequenceEqual([200, 200, 429]), $"テスト送信の利用者別上限（{string.Join(',', codes)}）");
    var ip1 = (await c2.Post("test-send", new { operationId = Guid.NewGuid().ToString(), revisionId = rev })).Code;
    var ip2 = (await c2.Post("test-send", new { operationId = Guid.NewGuid().ToString(), revisionId = rev })).Code;
    Check(ip1 == 200 && ip2 == 429, $"テスト送信のIP別上限（{ip1},{ip2}）");
    Check(Received(s1).Length == 3, "上限を超えた要求では送らない");
    var v = new List<int>();
    for (var i = 0; i < 3; i++) v.Add((await c1.Post("verify", new { revisionId = rev, token = new string('A', 43) })).Code);
    Check(v.SequenceEqual([400, 400, 429]), $"検証の利用者別上限（{string.Join(',', v)}）");
    h.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
    Check((await c1.Post("test-send", new { operationId = Guid.NewGuid().ToString(), revisionId = rev })).Code == 200, "窓が明けると再び送れる");
}
await using (var h = await Harness.StartAsync(o => o.UserPermitLimit = 3))
{
    var u = await h.SeedUser("rate-req", admin: true);
    var c = await h.Login(u);
    var codes = new List<int>(); for (var i = 0; i < 5; i++) codes.Add((await c.State()).Code);
    Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), $"利用者別の要求上限（{string.Join(',', codes)}）");
}
await using (var h = await Harness.StartAsync(o => o.IpPermitLimit = 3))
{
    var anon = h.NewClient();
    var codes = new List<int>(); for (var i = 0; i < 5; i++) codes.Add((await anon.State()).Code);
    Check(codes.Take(3).All(x => x == 401) && codes.Skip(3).All(x => x == 429), $"IP別の上限（sem-admin-mail-settings。{string.Join(',', codes)}）");
}

// ======================================================================================
// 7. 初期設定の中のメール送信設定（10章⑤・QMAIL1 案A）：端末表示のリンクから確認した限定セッションだけに、メール未設定の間の初回設定を許す
// ======================================================================================
// 運用者コマンド（--link-to-terminal）が作るのと同じ行（特権アカウント・SiteState・端末表示の確認チケット）を合成し、公開API /api/setup/confirm で限定セッションを得る。
async Task<(Client C, string UserId, string Email)> SetupSession(Harness h, string tag, bool terminal = true)
{
    var id = Guid.NewGuid().ToString(); var email = Email(tag); var now = h.Clock.Now.ToUnixTimeSeconds();
    var token = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)); secrets.Add(token);
    await h.Db(async d =>
    {
        d.Users.Add(new ApplicationUser { Id = id, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(), EmailConfirmed = false, Enabled = false,
            IsAdmin = false, Bootstrap = true, DisplayName = "合成 初期管理者", SecurityStamp = Guid.NewGuid().ToString("N"), ConcurrencyStamp = Guid.NewGuid().ToString("N") });
        d.SiteStates.Add(new Sem.Web.Runtime.SiteState { Id = 1, Name = "SEM", Initialized = false, PendingAdminId = id, PendingUntil = now + 3600 });
        d.EmailTickets.Add(new Sem.Web.Runtime.EmailTicket { Id = terminal ? PrivilegedSetupService.TerminalTicketPrefix + Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString(), UserId = id,
            Hash = AuthenticationSession.Hash(PrivilegedSetupService.TokenPurpose + token), Expires = now + 900 });
        await d.SaveChangesAsync();
    });
    var c = h.NewClient();
    var r = await c.Send(HttpMethod.Post, "/api/setup/confirm", JsonSerializer.Serialize(new { token }));
    Check(r.Code == 200 && r.Str("stage") == (terminal ? "mail-pending" : "passkey-pending"), $"初期設定の確認（{tag}） {r.Code} {r.Body}");
    c.ResetCsrf();
    return (c, id, email);
}
object SetupDraft(string host, int port, string username, string password) =>
    new { operationId = Guid.NewGuid().ToString(), host, port, security = "starttls", username, password, fromAddress = "sender@example.invalid", fromDisplayName = "合成 送信者" };
await using (var h = await Harness.StartAsync())
{
    h.Names[HostA] = [IPAddress.Loopback]; h.Ports[587] = a.Port;
    var (s, uid, mail) = await SetupSession(h, "setup-boot");
    var st = await s.State();
    Check(st.Code == 200 && st.Str("status") == "unset" && st.Json().GetProperty("previous").ValueKind == JsonValueKind.Null, "端末表示から始めた初期設定の限定セッションは、メール未設定の状態を読める");
    var outCodes = new[] { (await s.Post("reauth-options", new { purpose = "draft" })).Code, (await s.Post("rollback", new { operationId = Guid.NewGuid().ToString(), expectedEpoch = 0 })).Code };
    Check(outCodes.All(x => x == 403), $"初期設定の限定セッションでは再認証・巻き戻しは403（{string.Join(',', outCodes)}）");
    Check((await s.Get("/test/business")).Code is 401 or 403 or 404, "初期設定の限定セッションは他の管理・業務APIへ入れない");
    Check((await s.Post("draft", DraftBody("{}", HostA, 587, UserA, PasswordA))).Code == 400, "初期設定の候補保存に credential を付けると400（再認証の経路と混ぜない）");
    var d = await s.Post("draft", SetupDraft(HostA, 587, UserA, PasswordA));
    Check(d.Code == 200 && !d.Body.Contains(PasswordA), $"初期設定の候補保存（再認証なし） {d.Code} {d.Body}");
    var rev = d.Json().GetProperty("candidate").GetProperty("id").GetString()!;
    Check((await s.Post("activate", new { operationId = Guid.NewGuid().ToString(), revisionId = rev, expectedEpoch = 0 })).Str("code") == "not-verified", "確認前の候補は有効にできない（409）");
    // 他の利用者が確認した候補は、初期設定の限定セッションからは有効にできない（自分で確認した候補だけ）
    var other = await h.SeedUser("setup-other", admin: false);
    var foreignRev = Guid.NewGuid().ToString();
    await h.Db(async x =>
    {
        x.MailSettingsRevisions.Add(new MailSettingsRevision { Id = foreignRev, Host = HostA, Port = 587, Security = 0, FromAddress = "sender@example.invalid", FromDisplayName = "合成 送信者",
            CreatedAt = h.Clock.Now.ToUnixTimeSeconds(), CreatedBy = other.Id, VerifiedAt = h.Clock.Now.ToUnixTimeSeconds(), VerifiedBy = other.Id, State = "Verified", RowVersion = 1 });
        await x.SaveChangesAsync();
    });
    Check((await s.Post("activate", new { operationId = Guid.NewGuid().ToString(), revisionId = foreignRev, expectedEpoch = 0 })).Str("code") == "not-verified", "初期設定中のアカウント以外が確認した候補は有効にできない");
    var before = Received(a).Length;
    await TestSend(s, rev);
    var m = Parse(Received(a)[^1]);
    Check(Received(a).Length == before + 1 && m.To.Mailboxes.Single().Address == mail && (m.TextBody ?? "").Contains(h.Origin + "/#/account/setup?revision=" + rev + "&verify="),
        "テスト送信は初期設定中のアカウントの宛先へ・確認リンクは初期設定の画面（#/account/setup）");
    var tok = LastToken(a, rev);
    var v = await Verify(s, rev, tok);
    Check(v.Code == 200 && v.Json().GetProperty("candidate").GetProperty("state").GetString() == "verified", "初期設定の限定セッションで確認できる");
    Check((await Verify(s, rev, tok)).Code == 400, "確認リンクは使い回せない");
    Check((await s.Post("activate", new { operationId = Guid.NewGuid().ToString(), credential = "{}", revisionId = rev, expectedEpoch = 0 })).Code == 400, "初期設定の切替に credential を付けると400");
    var act = await s.Post("activate", new { operationId = Guid.NewGuid().ToString(), revisionId = rev, expectedEpoch = 0 });
    Check(act.Code == 200 && act.Str("status") == "active" && act.Json().GetProperty("active").GetProperty("id").GetString() == rev, "自分で確認した候補を再認証なしで有効にできる");
    Check(await SendVia(h, "setup") == EmailSendOutcome.Accepted, "有効にした設定で送信器が送れる");
    var after = new[] { (await s.State()).Code, (await s.Post("draft", SetupDraft(HostA, 587, UserA, PasswordA))).Code,
        (await s.Post("test-send", new { operationId = Guid.NewGuid().ToString(), revisionId = rev })).Code, (await s.Post("activate", new { operationId = Guid.NewGuid().ToString(), revisionId = rev, expectedEpoch = 1 })).Code };
    Check(after.All(x => x == 403), $"メール送信設定が有効になると、限定セッションのメール設定操作はすべて403（例外は無効。{string.Join(',', after)}）");
    var stage = await s.Get("/api/setup/status");
    Check(stage.Code == 200 && stage.Str("stage") == "passkey-pending", "有効になったら最初のキー登録の段階へ進む");
    var audits = await h.Db(async x => JsonSerializer.Serialize(await x.Audits.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await x.MailSettingsRevisions.AsNoTracking().Select(r => new { r.Host, r.Username, r.CreatedBy }).ToListAsync()));
    foreach (var secret in secrets) Check(!audits.Contains(secret, StringComparison.Ordinal) && !h.Logs.Text.Contains(secret, StringComparison.Ordinal), "監査・ログに初期設定のトークン・検証トークン・パスワードが出ない");
    Check(h.Logs.Text.Contains("setup-session-out-of-scope"), "範囲外の操作の拒否は固定語で記録される");
}
await using (var h = await Harness.StartAsync())
{
    // 確認メールから始めた（端末表示ではない）初期設定の限定セッションには、例外を与えない
    var (s, _, _) = await SetupSession(h, "setup-email", terminal: false);
    Check((await s.State()).Code == 403 && (await s.Post("draft", SetupDraft(HostA, 587, UserA, PasswordA))).Code == 403, "確認メールから始めた初期設定の限定セッションは403（③のまま）");
}
await using (var h = await Harness.StartAsync())
{
    // 環境変数で設定済み：例外は無効
    var (s, _, _) = await SetupSession(h, "setup-env");
    h.EnvironmentConfigured = true;
    Check((await s.State()).Code == 403 && (await s.Post("draft", SetupDraft(HostA, 587, UserA, PasswordA))).Code == 403, "環境変数でメール設定済みなら初期設定の限定セッションは403");
}
await using (var h = await Harness.StartAsync())
{
    // 確認後の限定セッションの期限切れ（45分）
    var (s, _, _) = await SetupSession(h, "setup-exp");
    Check((await s.State()).Code == 200, "期限内は読める");
    h.Clock.Advance(TimeSpan.FromMinutes(45) + TimeSpan.FromSeconds(1));
    var code = (await s.State()).Code;
    Check(code is 401 or 403, $"期限切れの限定セッションでは読めない（{code}）");
}

Console.WriteLine($"メール送信設定（API）: {checks}検査成功（{watch.Elapsed.TotalSeconds:F0}秒）。合成データ・一時SQLite・使い捨て鍵・loopbackの偽SMTPのみ。");
Console.WriteLine("注意: パスキーの暗号検証は固定結果の差し替え境界で代替した。TLS経路（証明書検証）・実SMTP・実メールの到達は未確認。");
