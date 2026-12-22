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
    Check(o.ChallengeLifetime == TimeSpan.FromMinutes(5) &&
          o.TestSendUserLimit == 5 && o.TestSendIpLimit == 10 && o.TestSendWindow == TimeSpan.FromHours(1) && o.ApprovalLifetime == TimeSpan.FromMinutes(30), "既定値：challenge5分・変更承認リンク30分・確認メール送信5回/時（IP10回/時）");
    Check(typeof(MailSettingsOptions).GetProperty("VerificationLifetime") is null && typeof(MailSettingsOptions).GetProperty("ActivationWindow") is null, "旧の検証リンク・切替猶予の調整値は撤去した（T61 PR-3）");
    // 承認の理由（T61・Q48=A）：前後の空白を除いて1〜500字。制御・書式・行／段落区切り・未割当・私用・孤立サロゲートは不可。AuditDetailText と同じ除外カテゴリ。
    static bool ReasonOk(string? r) { try { MailSettingsRules.Reason(r); return true; } catch (MailSettingsInputException e) when (e.Code == "reason") { return false; } }
    Check(ReasonOk("費用の変更に伴う切替") && ReasonOk("  前後の空白は除く  ") && ReasonOk(new string('あ', 500)) && ReasonOk("絵文字😀を含む"), "理由：1〜500字は受ける");
    Check(!ReasonOk("") && !ReasonOk("   ") && !ReasonOk(null) && !ReasonOk(new string('あ', 501)), "理由：空・空白だけ・501字は拒否");
    Check(!ReasonOk("a\nb") && !ReasonOk("a\tb") && !ReasonOk("a\u0000b") && !ReasonOk("a\u202Eb") && !ReasonOk("a\u200Bb") && !ReasonOk("a\u2028b") && !ReasonOk("a\u2029b") && !ReasonOk("a\uD800b") && !ReasonOk("a\uDC00b") && !ReasonOk("a\uE000b") && !ReasonOk("a\u0378b"),
          "理由：制御・書式・行／段落区切り・孤立サロゲート・私用・未割当は拒否");
    Check(MailSettingsRules.AuditReason("  理由 😀 ") == "理由 😀", "監査へ書く理由は入力（前後の空白を除く）と同一");
    // 監査 Detail の区切り「；」を作れる文字（NFKC で「;」になるもの）は理由に使えない。区切り語の完全一致だけでは、見えない文字を挟む・全角／互換文字で回避できる（独立レビューの指摘）。
    Check(!ReasonOk("問題なし；変更項目=なし；理由=偽") && !ReasonOk("x；理由=y") && !ReasonOk("；変更項目=なし") && !ReasonOk("a；段階=check") && !ReasonOk("a；結果=accepted"), "理由：区切り語（；理由=・；変更項目=・；段階=・；結果=）を含むものは拒否（従来どおり）");
    Check(!ReasonOk("a；\u034F理由=b") && !ReasonOk("a；\uFE0F理由=b") && !ReasonOk("a；\U000E0100理由=b") && !ReasonOk("a\u034F理由=b") && !ReasonOk("a\uFE00b") && !ReasonOk("a\U000E01EFb") && !ReasonOk("a\u20DDb"),
          "理由：区切り語の間に見えない結合文字（U+034F・異体字選択子 FE00〜FE0F／E0100〜E01EF・囲み記号 Me）を挟んだものも、単独の見えない文字も拒否");
    Check(!ReasonOk("a；理由＝b") && !ReasonOk("a﹔理由=b") && !ReasonOk("a;理由=b") && !ReasonOk("a\u037E理由=b") && !ReasonOk("；") && !ReasonOk("費用；契約の都合") && !ReasonOk("a;b"), "理由：全角・半角・互換のセミコロン（；・﹔・;・U+037E）は単独でも拒否");
    Check(ReasonOk("理由=は単独なら可") && ReasonOk("費用の変更：契約の都合") && ReasonOk("カ\u3099ナ濁点の結合文字は可") && ReasonOk("理由:コロンは区切りではない"), "理由：セミコロンを含まない通常の文章・濁点の結合文字は受ける");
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
async Task<Resp> Submit(Client c, Seed u, string host, int port, string username, string password, string operationId = "", string fromName = "合成 送信者", string security = "starttls") =>
    await c.Post("submit", DraftBody(await Options(c, u, "submit"), host, port, username, password, operationId: operationId, fromName: fromName, security: security));
async Task<Resp> Approve(Client c, Seed u, string revisionId, string token, long epoch, string reason = "合成の承認理由", string? operationId = null, string? credential = null) =>
    await c.Post("approve", new { operationId = operationId ?? Guid.NewGuid().ToString(), credential = credential ?? await Options(c, u, "approve"), revisionId, token, reason, expectedEpoch = epoch });
string LastApprove(FakeSmtpServer s, string revisionId)
{
    var m = Parse(Received(s)[^1]);
    Check(RevisionOf(m.TextBody ?? "") == revisionId && (m.TextBody ?? "").Contains("/#/admin/mail?revision=" + revisionId + "&approve="), "確認メールの変更承認URLは候補の改訂を指す（#/admin/mail?revision=…&approve=…）");
    var token = ApproveOf(m.TextBody ?? "");
    Check(token.Length == 43, "確認メールに256bitの承認トークン");
    secrets.Add(token);
    return token;
}
async Task<long> EpochOf(Client c) => (await c.State()).Json().GetProperty("epoch").GetInt64();
async Task<int> TicketCount(Harness h, string prefix) => await h.Db(d => d.EmailTickets.CountAsync(t => t.Id.StartsWith(prefix)));
async Task<MailSettingsState> StateRow(Harness h) => await h.Db(d => d.MailSettingsStates.AsNoTracking().SingleAsync(x => x.Id == 1));
async Task<EmailSendOutcome> SendVia(Harness h, string tag) =>
    await h.Sender.SendAsync(new OutgoingEmail(SemMessageId.For("mail-settings-check", tag + Guid.NewGuid()), Email("recipient-" + tag), "合成 件名", "合成 本文 " + tag), CancellationToken.None);
// 旧の API（PR-3 で撤去）。管理者でも404（操作名の検査が権限・入力検査より先）。
string[] RemovedActions = ["draft", "test-send", "verify", "activate", "rollback"];
async Task<bool> AllRemoved(Client c) { foreach (var x in RemovedActions) if ((await c.Post(x, new { operationId = Guid.NewGuid().ToString(), revisionId = Guid.NewGuid().ToString(), expectedEpoch = 0 })).Code != 404 || (await c.Get(T.Base + x)).Code != 404) return false; return true; }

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
    Check((await anon.State()).Code == 401 && (await anon.Get(T.Base + "pending")).Code == 401 && (await anon.Post("submit", new { nonsense = 1 })).Code == 401, "未認証の読取・新しい操作は401");
    Check((await anon.Post("reauth-options", new { purpose = "submit" })).Code == 401, "未認証の操作は401");
    var limited = h.NewClient();
    await limited.Get("/test/enrollment-cookie/" + member.Id); limited.ResetCsrf();
    Check((await limited.State()).Code == 403 && (await limited.Post("reauth-options", new { purpose = "submit" })).Code == 403 && (await limited.Get(T.Base + "pending")).Code == 403 &&
          (await limited.Post("approve", new { nonsense = 1 })).Code == 403, "限定セッション（登録用Cookie）は403（新しい操作・pending も）");
    var mc = await h.Login(member);
    var memberCodes = new List<int> { (await mc.State()).Code };
    memberCodes.Add((await mc.Get(T.Base + "pending")).Code);
    foreach (var action in new[] { "reauth-options", "submit", "resend", "approve", "draft", "test-send", "verify", "activate", "rollback" })
        memberCodes.Add((await mc.Post(action, new { nonsense = 1 })).Code);
    Check(memberCodes.All(x => x == 404), $"全体管理者以外は読取・全操作（撤去した旧操作の名前も）で404（入力検査より先。{string.Join(',', memberCodes)}）");
    Check((await mc.Post("submit", new { operationId = Guid.NewGuid().ToString(), credential = "x", host = HostA, port = 587, security = "starttls", username = UserA, password = "", fromAddress = "sender@example.invalid", fromDisplayName = "合成" })).Code == 404, "全体管理者以外は、パスワード不足の入力でも404（有効な設定の有無を答えない）");
    var bc = await h.Login(bootstrap);
    Check((await bc.State()).Code == 200 && (await bc.Get(T.Base + "pending")).Code == 200, "特権アカウント（全体管理者）は読取できる（pending も）");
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
    Check((await c.Send(HttpMethod.Get, Base + "submit", sendOrigin: false, csrfHeader: false)).Code == 405, "操作はPOSTだけ");
    Check((await c.Send(HttpMethod.Post, Base + "nope", "{}")).Code == 404, "未知の操作は404");
    Check((await c.Send(HttpMethod.Post, Base + "reauth-options", "{\"purpose\":\"submit\"}", origin: "https://evil.example.invalid")).Code == 403, "Origin不一致は403");
    Check((await c.Send(HttpMethod.Post, Base + "reauth-options", "{\"purpose\":\"submit\"}", sendOrigin: false)).Code == 403, "Originなしは403");
    Check((await c.Send(HttpMethod.Post, Base + "reauth-options", "{\"purpose\":\"submit\"}", csrfHeader: false)).Code == 400, "CSRFトークンなしは400");
    Check((await c.Send(HttpMethod.Post, Base + "submit", "{\"x\":\"" + new string('a', 70_000) + "\"}")).Code == 413, "本文の上限（64KiB）を超えると413");
    Check((await c.Post("reauth-options", new { purpose = "delete" })).Code == 400, "未知の再認証用途は400");
    Check((await c.Post("reauth-options", new { purpose = "draft" })).Code == 400 && (await c.Post("reauth-options", new { purpose = "activate" })).Code == 400 && (await c.Post("reauth-options", new { purpose = "rollback" })).Code == 400,
          "旧の再認証用途（draft・activate・rollback）は400（理由なしの入れ替えに使える challenge を発行しない）");
    Check(await AllRemoved(c) && await AllRemoved(bc), "旧操作（draft・test-send・verify・activate・rollback）は管理者でも POST・GET とも404（撤去）");
    var stateKeys = s.Json().EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal).ToArray();
    Check(stateKeys.SequenceEqual(["active", "changedAt", "environmentConfigured", "epoch", "operatorAddress", "status"]) && !s.Body.Contains("candidate") && !s.Body.Contains("previous") && !s.Body.Contains("changedBy"),
          "状態APIは status・epoch・environmentConfigured・active・changedAt・operatorAddress だけ（candidate・previous・changedBy を返さない。Q49）");
    Check((await c.Post("reauth-options", new { purpose = "submit" })).Code == 200 && (await c.Post("reauth-options", new { purpose = "approve" })).Code == 200, "再認証の用途に submit・approve を追加");
    Check((await c.Send(HttpMethod.Post, Base + "approve", "{\"x\":\"" + new string('a', 70_000) + "\"}")).Code == 413 && (await c.Send(HttpMethod.Post, Base + "resend", "{\"operationId\":\"" + new string('a', 2000) + "\"}")).Code == 413, "新しい操作の本文上限（approve は64KiB・resend は1KiB）");
    var pend0 = await c.Get(T.Base + "pending");
    Check(pend0.Code == 200 && pend0.Json().GetProperty("pending").ValueKind == JsonValueKind.Null && (await c.Send(HttpMethod.Post, Base + "pending", "{}")).Code == 405, "pending はGET・候補なしなら null");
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
    var r = await c.Post("submit", DraftBody(fake, HostA, 587, UserA, PasswordA));
    Check(r.Code == 400 && r.Str("code") == "reauthentication" && await RevisionCount() == 0, "再認証なしの候補保存は拒否・改訂を作らない");
    Check((await c.Post("submit", DraftBody("{}", HostA, 587, UserA, PasswordA))).Code == 400 && await RevisionCount() == 0, "credentialが不正なら拒否");
    // 用途違い（承認用のchallengeで保存）
    var activateCred = await Options(c, admin, "approve");
    Check((await c.Post("submit", DraftBody(activateCred, HostA, 587, UserA, PasswordA))).Str("code") == "reauthentication", "別用途のchallengeは使えない");
    // 他人のchallenge
    var otherCred = await Options(oc, other, "submit");
    Check((await c.Post("submit", DraftBody(otherCred, HostA, 587, UserA, PasswordA))).Str("code") == "reauthentication", "他人（別セッション）のchallengeは使えない");
    // UVなし・別ユーザー
    h.Reauth.NotUserVerified = true;
    Check((await c.Post("submit", DraftBody(await Options(c, admin, "submit"), HostA, 587, UserA, PasswordA))).Str("code") == "reauthentication", "UVなしは拒否");
    h.Reauth.NotUserVerified = false; h.Reauth.WrongUser = true;
    Check((await c.Post("submit", DraftBody(await Options(c, admin, "submit"), HostA, 587, UserA, PasswordA))).Str("code") == "reauthentication", "本人以外の鍵は拒否");
    h.Reauth.WrongUser = false;
    // 一回限り・期限
    var once = await Options(c, admin, "submit");
    Check((await c.Post("submit", DraftBody(once, HostA, 587, UserA, PasswordA))).Code == 200, "正しい再認証で候補を保存");
    Check((await c.Post("submit", DraftBody(once, HostA, 587, UserA, PasswordA))).Str("code") == "reauthentication", "同じchallengeは2回使えない");
    var late = await Options(c, admin, "submit");
    h.Clock.Advance(TimeSpan.FromMinutes(6));
    Check((await c.Post("submit", DraftBody(late, HostA, 587, UserA, PasswordA))).Str("code") == "reauthentication", "期限切れ（5分）のchallengeは使えない");
    // 入力検査（入力値は応答に出さない）。再認証は消費されない（入力検査が先）。
    async Task Bad(object body, string code, string label)
    {
        var x = await c.Post("submit", body);
        Check(x.Code == 400 && x.Str("code") == code && !x.Body.Contains(Sentinel), label + $"（{x.Body}）");
    }
    var cred = await Options(c, admin, "submit");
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
    Check((await c.Post("submit", DraftBody(cred, HostA, 587, "", ""))).Code == 200, "入力検査の失敗ではchallengeを消費しない（同じchallengeで保存できる）");
    // 新規の改訂で「引き継ぐ」パスワードが無い
    var noInherit = await c.Post("submit", DraftBody(await Options(c, admin, "submit"), HostA, 587, UserA, ""));
    Check(noInherit.Code == 400 && noInherit.Str("code") == "password", "有効な改訂が無いときパスワード空欄（引き継ぎ）は拒否");
}

// ======================================================================================
// 3. 一連の流れ：A保存→確認メール→承認→B（パスワード引き継ぎ）→承認→B停止→Aの設定を新しい変更として承認（旧の巻き戻しは撤去。理由は必須）
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    h.Names[HostA] = [IPAddress.Loopback]; h.Names[HostB] = [IPAddress.Loopback];
    h.Ports[587] = a.Port; h.Ports[2525] = b.Port;
    var admin = await h.SeedUser("flow-admin", admin: true);
    var admin2 = await h.SeedUser("flow-admin2", admin: true);
    var c = await h.Login(admin); var c2 = await h.Login(admin2);
    Check(await SendVia(h, "before") == EmailSendOutcome.NotConfigured, "設定が無い間の送信器は NotConfigured");

    var before = Received(a).Length;
    var sA = await Submit(c, admin, HostA, 587, UserA, PasswordA);
    var revA = sA.Str("revisionId")!;
    Check(sA.Code == 200 && sA.Str("stage") == "send" && sA.Str("result") == "accepted", $"A を保存：接続確認→確認メール {sA.Body}");
    var revRow = await h.Db(d => d.MailSettingsRevisions.AsNoTracking().SingleAsync(x => x.Id == revA));
    Check(revRow.State == "Draft" && revRow.Host == HostA && revRow.ProtectedPassword is not null, "候補は Draft・パスワードは保護したBLOBだけ");
    var stA = await c.State(); var stA2 = await c2.State();
    Check(stA.Str("status") == "unset" && stA.Json().GetProperty("active").ValueKind == JsonValueKind.Null && !stA.Body.Contains("candidate") && !stA.Body.Contains(HostA) && !stA.Body.Contains(UserA[^4..]), "承認前の状態APIは候補の接続先・ユーザー名を返さない（保存した本人にも）");
    Check(!stA2.Body.Contains("candidate") && !stA2.Body.Contains(HostA) && !stA2.Body.Contains("sender@example.invalid") && !stA2.Body.Contains(UserA[^4..]), "他の管理者の状態APIにも、承認待ちの候補の host・ユーザー名・差出人は出ない（Q49）");
    Check(Received(a).Length == before + 1 && a.AuthUser == UserA && a.AuthPassword == PasswordA, "確認メールは候補の設定（ユーザー名・パスワード）で送る");
    var msg = Parse(Received(a)[^1]);
    Check(msg.To.Mailboxes.Single().Address == admin.Email && msg.From.Mailboxes.Single().Name == "合成 送信者" && msg.From.Mailboxes.Single().Address == "sender@example.invalid", "宛先は操作者本人だけ・差出人名つき");
    var tokenA = LastApprove(a, revA);
    Check((await Approve(c, admin, revA, tokenA[..^1] + (tokenA[^1] == 'A' ? 'B' : 'A'), 0)).Code == 400, "誤ったトークンは拒否");
    Check((await Approve(c2, admin2, revA, tokenA, 0)).Code == 400, "保存した本人以外（別の管理者）は承認できない");
    Check((await Approve(c, admin, revA, tokenA, 5)).Str("code") == "expectedEpoch", "expectedEpoch が違えば409");
    var act = await Approve(c, admin, revA, tokenA, 0, reason: "初回の切替");
    Check(act.Code == 200 && act.Str("status") == "active" && act.Json().GetProperty("epoch").GetInt64() == 1 && act.Json().GetProperty("active").GetProperty("id").GetString() == revA, "承認で有効（Epoch 1）");
    Check(await SendVia(h, "a1") == EmailSendOutcome.Accepted && Received(a).Length == before + 2, "承認後は送信器がDBの有効設定（A）で送る");
    h.EnvironmentConfigured = true;
    var sBoth = await c.State();
    Check(sBoth.Str("status") == "active" && sBoth.Json().GetProperty("environmentConfigured").GetBoolean() && !sBoth.Body.Contains("env-smtp") && !sBoth.Body.Contains("env-sender"),
          "DBの有効設定と環境変数が両方あれば status=active・environmentConfigured=true（環境変数は無視されている。値は返さない）");
    Check(await WithEnv(h, envSettings).EnvironmentNoticeAsync(CancellationToken.None) == "SEM_MAIL_ENV_IGNORED" && await WithEnv(h, null).EnvironmentNoticeAsync(CancellationToken.None) is null,
          "DBの有効設定があり環境変数も残っていれば起動時に SEM_MAIL_ENV_IGNORED（環境変数が無ければ警告なし）");
    // 実配置に SEM_MAIL_* とパスワードファイルが残っていても（ファイルが無い・読めない場合を含む）、送信はDBの有効設定（A）で成功し、環境変数の宛先へは送らない。
    {
        var leftover = new MailSettings("env-smtp.example.invalid", 587, MailSecurity.StartTls, "env-sender@example.invalid", "env-user", "/nonexistent/sem-mail-password");
        var envSender = h.Make(leftover);
        var beforeA = Received(a).Length;
        var sent = await envSender.SendAsync(new OutgoingEmail(SemMessageId.For("mail-settings-check", "env-left" + Guid.NewGuid()), Email("recipient-env-left"), "合成 件名", "合成 本文 env-left"), CancellationToken.None);
        Check(sent == EmailSendOutcome.Accepted && Received(a).Length == beforeA + 1, $"SEM_MAIL_* とパスワードファイル（存在しない）が残っていても、送信はDBの有効設定（A）で成功する（環境変数は読まれない）。実際：{sent}, {Received(a).Length - beforeA}");
    }
    h.EnvironmentConfigured = false;

    // パスワード空欄の引き継ぎ（12章 1点目）：host・port・暗号化方式・username のすべてが有効な改訂と同じときだけ。1つでも違えば password の入力エラー（既存のパスワードを別ホストへ送らせない）。
    var revisionsBefore = await h.Db(d => d.MailSettingsRevisions.CountAsync());
    foreach (var (name, hh, pp, uu, sec) in new[] { ("ホストだけ変更", HostB, 587, UserA, "starttls"), ("ポートだけ変更", HostA, 2525, UserA, "starttls"), ("ユーザー名だけ変更", HostA, 587, UserB, "starttls"), ("暗号化方式だけ変更", HostA, 587, UserA, "ssl") })
    {
        var rej = await Submit(c, admin, hh, pp, uu, "", security: sec);
        Check(rej.Code == 400 && rej.Str("code") == "password" && !rej.Body.Contains(HostA) && !rej.Body.Contains(PasswordA), "保存：" + name + "＋空パスワードは拒否（password）");
    }
    Check(await h.Db(d => d.MailSettingsRevisions.CountAsync()) == revisionsBefore, "引き継ぎを拒否したときは改訂を作らない");
    var inherit = await Submit(c, admin, HostA, 587, UserA, "", fromName: "合成 送信者2");
    var revInherit = inherit.Str("revisionId")!;
    var protectedA = await h.Db(d => d.MailSettingsRevisions.AsNoTracking().Where(x => x.Id == revA).Select(x => x.ProtectedPassword).SingleAsync());
    var protectedI = await h.Db(d => d.MailSettingsRevisions.AsNoTracking().Where(x => x.Id == revInherit).Select(x => x.ProtectedPassword).SingleAsync());
    Check(inherit.Code == 200 && protectedI is not null && protectedA!.SequenceEqual(protectedI), "host・port・方式・username がすべて同じなら、パスワード空欄は有効な改訂の保護済みの値を引き継ぐ");
    // B：別ホスト・別ユーザーはパスワードも入力する（新しい保存で revInherit は Superseded になり、リンクも消える）
    var sB = await Submit(c, admin, HostB, 2525, UserB, PasswordB);
    var revB = sB.Str("revisionId")!;
    var protectedB = await h.Db(d => d.MailSettingsRevisions.AsNoTracking().Where(x => x.Id == revB).Select(x => x.ProtectedPassword).SingleAsync());
    Check(sB.Str("result") == "accepted" && protectedB is not null && !protectedA!.SequenceEqual(protectedB) && b.AuthUser == UserB && b.AuthPassword == PasswordB, "別の接続先は入力したパスワードで保護し、その設定で接続確認・送信する");
    Check(await h.Db(d => d.MailSettingsRevisions.AsNoTracking().Where(x => x.Id == revInherit).Select(x => x.State).SingleAsync()) == "Superseded", "新しい保存で前の候補は Superseded");
    var tokenB = LastApprove(b, revB);
    var apB = await Approve(c, admin, revB, tokenB, 1, reason: "Bへ切替");
    var rowB = await StateRow(h);
    Check(apB.Code == 200 && apB.Json().GetProperty("epoch").GetInt64() == 2 && rowB.ActiveRevisionId == revB && rowB.PreviousRevisionId == revA, "B を承認：有効＝B・直前＝A・Epoch 2");
    var aCount = Received(a).Length;
    Check(await SendVia(h, "b1") == EmailSendOutcome.Accepted && Received(b).Count(m => Parse(m).Subject == "合成 件名") == 1 && Received(a).Length == aCount, "Epochの変化で送信器が読み直し、Bで送る");

    // 「巻き戻し」演習：Bを停止→送れない→旧の rollback は無い→Aの設定を新しい変更として保存し、理由つきで承認する
    await b.DisposeAsync();
    Check(await SendVia(h, "b-down") != EmailSendOutcome.Accepted, "Bを停止すると送れない（成功扱いにしない）");
    var rb = await c.Post("rollback", new { operationId = Guid.NewGuid().ToString(), credential = "{}", expectedEpoch = 2 });
    Check(rb.Code == 404 && await EpochOf(c) == 2 && (await StateRow(h)).ActiveRevisionId == revB, "旧の rollback は無い（404）。理由なしで有効設定を入れ替える手段が無い");
    var sA2 = await Submit(c, admin, HostA, 587, UserA, PasswordA);
    var revA2 = sA2.Str("revisionId")!; var tokenA2 = LastApprove(a, revA2);
    Check(sA2.Str("result") == "accepted" && revA2 != revA, "Aの設定は新しい改訂として保存・確認する");
    Check((await Approve(c, admin, revA2, tokenA2, 2, reason: "   ")).Str("code") == "reason" && (await Approve(c, admin, revA2, tokenA2, 2, reason: "x；理由=偽の理由")).Str("code") == "reason" && await EpochOf(c) == 2, "理由なし・区切り語を含む理由では切り替わらない");
    var apA2 = await Approve(c, admin, revA2, tokenA2, 2, reason: "Bの障害のためAへ戻す");
    var rowA2 = await StateRow(h);
    Check(apA2.Code == 200 && apA2.Json().GetProperty("epoch").GetInt64() == 3 && rowA2.ActiveRevisionId == revA2 && rowA2.PreviousRevisionId == revB, "理由つきの承認で A の設定へ戻る（Epoch 3）");
    Check(await SendVia(h, "a2") == EmailSendOutcome.Accepted && Received(a).Length >= aCount + 1, "戻したあとはAで送れる");
    // 監査：固定語の Action・改訂ID・項目名と結果コード（承認は理由）だけ。旧操作の Action は書かない
    var audits = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action.StartsWith("mail-settings.")).ToListAsync());
    Check(audits.Count(x => x.Action == MailSettingsService.SubmittedAction) == 4 && audits.Count(x => x.Action == MailSettingsService.ApprovedAction) == 3 && audits.All(x => x.Action is MailSettingsService.SubmittedAction or MailSettingsService.ApprovedAction),
          "監査は保存4件・承認3件だけ（旧の draft・test-sent・verified・activated・rolled-back は書かない）");
    Check(audits.Single(x => x.EntityId == revA && x.Action == MailSettingsService.SubmittedAction).Detail == "保存：変更項目=host,port,security,username,password,fromAddress,fromDisplayName；段階=send；結果=accepted" &&
          audits.Single(x => x.EntityId == revB && x.Action == MailSettingsService.SubmittedAction).Detail == "保存：変更項目=host,port,username,password；段階=send；結果=accepted" &&
          audits.Single(x => x.EntityId == revInherit && x.Action == MailSettingsService.SubmittedAction).Detail == "保存：変更項目=fromDisplayName；段階=send；結果=accepted", "保存の監査の詳細は項目名と段階・結果コードだけ");
    Check(audits.Single(x => x.EntityId == revA && x.Action == MailSettingsService.ApprovedAction).Detail == "承認：変更項目=host,port,security,username,password,fromAddress,fromDisplayName；理由=初回の切替" &&
          audits.Single(x => x.EntityId == revA2 && x.Action == MailSettingsService.ApprovedAction).Detail == "承認：変更項目=host,port,username,password；理由=Bの障害のためAへ戻す" &&
          audits.Where(x => x.Action == MailSettingsService.ApprovedAction).All(x => x.Detail!.Split("；理由=").Length == 2), "承認の監査は変更項目と理由。区切り語（；理由=）は1回だけ（理由で偽装できない）");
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

// 4. 期限切れ・古い候補・冪等の再送は、下の 8 章（承認リンクの30分・resend・submit／resend／approve の同じ operationId）で行う。


// ======================================================================================
// 5. SSRF：内部向けアドレスへ接続しない・接続確認と確認メール送信の結果コード
// ======================================================================================
await using (var h = await Harness.StartAsync())
{
    await using var trap = new FakeSmtpServer("accept");
    h.Ports[587] = trap.Port; h.Ports[465] = trap.Port; h.Ports[2525] = trap.Port;
    var admin = await h.SeedUser("ssrf-admin", admin: true);
    var c = await h.Login(admin);
    async Task Expect(string label, Resp r, string stage, string result)
    {
        Check(r.Code == 200 && r.Str("stage") == stage && r.Str("result") == result && r.Json().GetProperty("expiresAt").ValueKind == JsonValueKind.Null, $"{label}（期待 {stage}/{result}）{r.Code} {r.Body}");
        Check((await c.Get(T.Base + "pending")).Json().GetProperty("pending").ValueKind == JsonValueKind.Null, label + "：失敗した候補は承認待ちに出ない");
    }
    foreach (var (name, addrs) in new (string, string[])[] {
        ("private.mailsettings.invalid", ["10.0.0.5"]), ("metadata.mailsettings.invalid", ["169.254.169.254"]), ("ula.mailsettings.invalid", ["fd00:ec2::254"]),
        ("mixed.mailsettings.invalid", ["93.184.216.34", "192.168.1.10"]), ("mapped.mailsettings.invalid", ["::ffff:10.0.0.1"]), ("empty.mailsettings.invalid", []) })
    {
        h.Names[name] = addrs.Select(IPAddress.Parse).ToArray();
        var before = trap.Connections;
        await Expect("内部向けアドレスを含む名前 " + name, await Submit(c, admin, name, 587, "", ""), "check", "address-rejected");
        Check(trap.Connections == before, "内部向けアドレスを含む名前へは接続しない " + name);
    }
    // 検査用の差し込み口でも、ループバックを許さなければ拒否（製品の規則）
    h.Names[HostA] = [IPAddress.Loopback];
    h.Probe.AllowLoopback = false;
    await Expect("ループバックを許さない構成", await Submit(c, admin, HostA, 587, "", ""), "check", "address-rejected");
    h.Probe.AllowLoopback = true;
    // 名前解決できない・接続拒否・認証失敗・宛先拒否・TLS非対応・応答なし
    await Expect("名前解決の失敗", await Submit(c, admin, "unknown.mailsettings.invalid", 587, "", ""), "check", "connect-failed");
    h.Ports[465] = 1;
    await Expect("接続拒否", await Submit(c, admin, HostA, 465, "", ""), "check", "connect-failed");
    await using var authfail = new FakeSmtpServer("authfail");
    h.Ports[2525] = authfail.Port;
    var authResp = await Submit(c, admin, HostA, 2525, UserA, PasswordA);
    Check(authResp.Str("result") == "auth-failed" && authResp.Json().GetProperty("expiresAt").ValueKind == JsonValueKind.Null && !authResp.Body.Contains("535") && !authResp.Body.Contains(HostA), "認証失敗は固定の結果コードだけ（SMTP応答・ホストを返さない） result=" + authResp.Str("result"));
    Check(await TicketCount(h, "msp:") == 0 && Received(authfail).Length == 0, "接続確認に失敗したら承認トークンを作らず、メールも送らない");
    await using var rcpt = new FakeSmtpServer("rcpt550");
    h.Ports[2525] = rcpt.Port;
    await Expect("宛先拒否", await Submit(c, admin, HostA, 2525, "", ""), "send", "rejected");
    await using var silent = new FakeSmtpServer("silent");
    h.Ports[2525] = silent.Port;
    h.Options.TestSendTimeout = TimeSpan.FromSeconds(2);
    await Expect("応答なし", await Submit(c, admin, HostA, 2525, "", ""), "check", "timeout");
    Check(trap.Connections == 0, "SSRFの検査で偽SMTPへ一度も接続していない");
}
// STARTTLS 非対応のサーバーは tls-failed（差し込み口で平文を指定しない構成）
await using (var h = await Harness.StartAsync())
{
    await using var plain = new FakeSmtpServer("accept");
    var admin = await h.SeedUser("tls-admin", admin: true);
    var probe = h.App.Services.GetRequiredService<MailProbeOverride>();
    h.Names[HostA] = [IPAddress.Loopback]; h.Ports[587] = plain.Port;
    // 平文を指定しない差し込み口（ループバック・ポート写像・名前解決だけ）で、接続確認と確認メール送信の本体を直接呼ぶ。
    var target = new MailProbeTarget(HostA, 587, MailSecurity.StartTls, null, null, "sender@example.invalid", "合成");
    var noPlain = new MailProbeOverride { AllowLoopback = true, PortMap = probe.PortMap, Resolve = probe.Resolve };
    var result = await MailProbe.SendAsync(target, new OutgoingEmail(SemMessageId.For("tls-check", Guid.NewGuid().ToString()), admin.Email, "件名", "本文"), TimeSpan.FromSeconds(5), noPlain, CancellationToken.None);
    var check = await MailProbe.CheckAsync(target, TimeSpan.FromSeconds(5), noPlain, CancellationToken.None);
    Check(result == MailProbeResult.TlsFailed && check == MailProbeResult.TlsFailed && Received(plain).Length == 0, "STARTTLS を広告しないサーバーへは平文で送らない・接続確認も通らない（tls-failed）");
}

// ======================================================================================
// 6. 流量制限（確認メールを送る submit・resend は合計で数える。上限超過では再認証の消費・保存・送信より前に429）
// ======================================================================================
await using (var h = await Harness.StartAsync(o => { o.TestSendUserLimit = 2; o.TestSendIpLimit = 3; o.VerifyUserLimit = 2; }))
{
    await using var s1 = new FakeSmtpServer("accept");
    h.Names[HostA] = [IPAddress.Loopback]; h.Ports[587] = s1.Port;
    var u1 = await h.SeedUser("rate-1", admin: true); var u2 = await h.SeedUser("rate-2", admin: true);
    var c1 = await h.Login(u1); var c2 = await h.Login(u2);
    var first = await Submit(c1, u1, HostA, 587, "", "");
    var rev = first.Str("revisionId")!;
    var codes = new List<int> { first.Code };
    for (var i = 0; i < 2; i++) codes.Add((await c1.Post("resend", new { operationId = Guid.NewGuid().ToString(), revisionId = rev })).Code);
    Check(codes.SequenceEqual([200, 200, 429]), $"確認メール送信（submit・resend）の利用者別上限（{string.Join(',', codes)}）");
    var ip1 = (await Submit(c2, u2, HostA, 587, "", "")).Code;
    var ip2 = (await Submit(c2, u2, HostA, 587, "", "")).Code;
    Check(ip1 == 200 && ip2 == 429, $"確認メール送信のIP別上限（{ip1},{ip2}）");
    Check(Received(s1).Length == 3, "上限を超えた要求では送らない");
    h.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
    Check((await Submit(c1, u1, HostA, 587, "", "")).Code == 200, "窓が明けると再び送れる");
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
// 7. 初期設定の中のメール送信設定（10章⑤・QMAIL1 案A）：端末表示のリンクから確認した限定セッションだけに、メール未設定の間の初回設定を許す（新しい流れは 8c）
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
    // 確認メールから始めた（端末表示ではない）初期設定の限定セッションには、例外を与えない
    var (s, _, _) = await SetupSession(h, "setup-email", terminal: false);
    Check((await s.State()).Code == 403 && (await s.Post("submit", SetupDraft(HostA, 587, UserA, PasswordA))).Code == 403, "確認メールから始めた初期設定の限定セッションは403（③のまま）");
}
await using (var h = await Harness.StartAsync())
{
    // 環境変数で設定済み：例外は無効
    var (s, _, _) = await SetupSession(h, "setup-env");
    h.EnvironmentConfigured = true;
    Check((await s.State()).Code == 403 && (await s.Post("submit", SetupDraft(HostA, 587, UserA, PasswordA))).Code == 403, "環境変数でメール設定済みなら初期設定の限定セッションは403");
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

// ======================================================================================
// 8. 新しい流れ（T61 PR-1）：保存→接続確認（メールは送らない）→確認メール（変更承認URL）→承認＝有効化（理由つき・1トランザクション）
// ======================================================================================

await using (var h = await Harness.StartAsync())
{
    await using var ok = new FakeSmtpServer("accept");
    await using var authfail = new FakeSmtpServer("authfail");
    await using var rcpt = new FakeSmtpServer("rcpt550");
    await using var trap = new FakeSmtpServer("accept");
    h.Names[HostA] = [IPAddress.Loopback]; h.Names[HostB] = [IPAddress.Loopback];
    h.Ports[587] = ok.Port; h.Ports[2525] = authfail.Port; h.Ports[465] = rcpt.Port;
    var admin = await h.SeedUser("n-admin", admin: true);
    var admin2 = await h.SeedUser("n-admin2", admin: true);
    var c = await h.Login(admin); var c2 = await h.Login(admin2);
    Check(await SendVia(h, "n-before") == EmailSendOutcome.NotConfigured, "設定が無い間の送信器は NotConfigured");

    // ---- 接続確認の失敗：メールを送らず・トークンを作らず・有効設定を変えない ----
    var f1 = await Submit(c, admin, HostA, 2525, UserA, PasswordA);
    Check(f1.Code == 200 && f1.Str("stage") == "check" && f1.Str("result") == "auth-failed" && f1.Json().GetProperty("expiresAt").ValueKind == JsonValueKind.Null && Received(authfail).Length == 0 &&
          !f1.Body.Contains("535") && !f1.Body.Contains(HostA) && !f1.Body.Contains(PasswordA) && f1.Str("recipient") == "m***@example.invalid", "接続確認の失敗（auth-failed）：段階=check・メールは送らない・SMTP応答とホストを返さない（実際：" + f1.Code + " stage=" + f1.Str("stage") + " result=" + f1.Str("result") + " 受信=" + Received(authfail).Length + "）");
    Check(await TicketCount(h, "msp:") == 0 && (await c.State()).Json().GetProperty("status").GetString() == "unset" && await EpochOf(c) == 0 && await SendVia(h, "n-f1") == EmailSendOutcome.NotConfigured, "接続確認が失敗したら承認トークンを作らず、有効な設定は変わらない");
    var rev1 = f1.Str("revisionId")!;
    Check((await c.Get(T.Base + "pending")).Json().GetProperty("pending").ValueKind == JsonValueKind.Null, "接続確認に失敗した候補は承認待ちに出ない");
    Check((await Approve(c, admin, rev1, new string('A', 43), 0)).Str("code") == "approval", "トークンの無い候補は承認できない");
    h.Names["private.mailsettings.invalid"] = [IPAddress.Parse("10.0.0.5")]; h.Names["mixed.mailsettings.invalid"] = [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("169.254.169.254")];
    h.Ports[587] = trap.Port;
    foreach (var name in new[] { "private.mailsettings.invalid", "mixed.mailsettings.invalid" })
    {
        var ssrf = await Submit(c, admin, name, 587, "", "");
        Check(ssrf.Code == 200 && ssrf.Str("stage") == "check" && ssrf.Str("result") == "address-rejected" && trap.Connections == 0, "接続確認も MailEndpointGuard を通る（内部向けアドレスへは接続しない） " + name);
    }
    var unresolved = await Submit(c, admin, "unknown.mailsettings.invalid", 587, "", "");
    Check(unresolved.Str("stage") == "check" && unresolved.Str("result") == "connect-failed", "名前解決の失敗は connect-failed（check）");
    h.Ports[587] = ok.Port;
    var rejected = await Submit(c, admin, HostA, 465, "", "");
    Check(rejected.Str("stage") == "send" && rejected.Str("result") == "rejected" && rejected.Json().GetProperty("expiresAt").ValueKind == JsonValueKind.Null, "接続確認は通り送信で拒否：段階=send・result=rejected");
    Check(await h.Db(d => d.EmailTickets.Where(t => t.Id.StartsWith("msp:")).AllAsync(t => t.Used)) && (await c.Get(T.Base + "pending")).Json().GetProperty("pending").ValueKind == JsonValueKind.Null, "確認メールの送信に失敗したらトークンは使用済み（承認待ちに出ない）");

    // ---- 成功：接続確認（メールなし）→確認メール1通 ----
    var connectionsBefore = ok.Connections; var messagesBefore = Received(ok).Length;
    var opSubmit = Guid.NewGuid().ToString();
    var s1 = await Submit(c, admin, HostA, 587, UserA, PasswordA, operationId: opSubmit);
    var rev2 = s1.Str("revisionId")!;
    Check(s1.Code == 200 && s1.Str("stage") == "send" && s1.Str("result") == "accepted" && s1.Json().GetProperty("expiresAt").ValueKind == JsonValueKind.String, $"接続確認→確認メールの送信が成功 {s1.Body}");
    Check(ok.Connections == connectionsBefore + 2 && Received(ok).Length == messagesBefore + 1, "接続確認（接続・ログインだけ）と確認メール送信の2回接続し、メールは1通だけ");
    Check(ok.AuthUser == UserA && ok.AuthPassword == PasswordA, "接続確認・確認メールは候補の設定（ユーザー名・パスワード）で行う");
    var mail = Parse(Received(ok)[^1]);
    Check(mail.To.Mailboxes.Single().Address == admin.Email && mail.From.Mailboxes.Single().Name == "合成 送信者", "確認メールの宛先は操作者本人だけ・差出人名つき");
    var tok2 = LastApprove(ok, rev2);
    Check(await SendVia(h, "n-pending") == EmailSendOutcome.NotConfigured && await EpochOf(c) == 0, "承認前は送信器・有効な設定は変わらない（業務メールは旧設定のまま）");
    Check(await TicketCount(h, "msp:") == 1 && await h.Db(d => d.EmailTickets.CountAsync(t => t.Id == "msp:" + rev2 && !t.Used)) == 1, "承認トークンは改訂ごとに1行（msp:）・未使用");
    var tokenRow = await h.Db(d => d.EmailTickets.AsNoTracking().SingleAsync(t => t.Id == "msp:" + rev2));
    Check(tokenRow.Hash.Length > 0 && tokenRow.Hash != tok2 && !JsonSerializer.Serialize(tokenRow).Contains(tok2) && tokenRow.Expires - h.Clock.Now.ToUnixTimeSeconds() is > 1790 and <= 1800 && tokenRow.UserId == admin.Id, "トークンはハッシュだけを保存・30分・作成者に束縛");
    // 冪等：同じ operationId の再送は接続も送信も繰り返さない
    var again = await c.Post("submit", DraftBody("{\"not\":\"used\"}", HostA, 587, UserA, PasswordA, operationId: opSubmit));
    Check(again.Code == 200 && again.Str("revisionId") == rev2 && again.Str("stage") == "send" && again.Str("result") == "accepted" && ok.Connections == connectionsBefore + 2 && Received(ok).Length == messagesBefore + 1, "submit の同じ operationId の再送は同じ結果を返し、接続確認・送信を繰り返さない");
    Check((await c.Post("submit", DraftBody("{}", HostA, 465, UserA, PasswordA, operationId: opSubmit))).Str("code") == "operationId", "同じ operationId で内容が違えば409");
    var submitAudit = await h.Db(d => d.Audits.AsNoTracking().SingleAsync(a => a.EntityId == rev2 && a.Action == MailSettingsService.SubmittedAction));
    Check(submitAudit.Detail == "保存：変更項目=host,port,security,username,password,fromAddress,fromDisplayName；段階=send；結果=accepted", "冪等用の監査行（msa:）に変更項目・段階・結果コードを残す");

    // ---- 承認待ちの状態：作成者本人にだけ変更内容の要約（パスワード・ユーザー名は返さない） ----
    var p1 = await c.Get(T.Base + "pending");
    var pj = p1.Json().GetProperty("pending");
    Check(pj.GetProperty("state").GetString() == "awaiting" && pj.GetProperty("revisionId").GetString() == rev2 && pj.GetProperty("summary").GetProperty("host").GetString() == HostA &&
          pj.GetProperty("summary").GetProperty("port").GetInt32() == 587 && pj.GetProperty("summary").GetProperty("security").GetString() == "starttls" &&
          pj.GetProperty("summary").GetProperty("fromAddress").GetString() == "sender@example.invalid" && pj.GetProperty("summary").GetProperty("fromDisplayName").GetString() == "合成 送信者", "作成者本人には承認待ちと変更内容の要約（ホスト・ポート・方式・差出人）");
    Check(!p1.Body.Contains(UserA) && !p1.Body.Contains(PasswordA) && !p1.Body.Contains("passwordSet") && !p1.Body.Contains(tok2) && !pj.GetProperty("summary").TryGetProperty("username", out _), "要約にパスワード・ユーザー名・トークンを含めない");
    var p2 = await c2.Get(T.Base + "pending");
    Check(p2.Json().GetProperty("pending").GetProperty("state").GetString() == "other" && !p2.Body.Contains(HostA) && !p2.Body.Contains(rev2) && !p2.Body.Contains("summary\":{"), "他の管理者には state=other だけ（値・改訂IDを返さない）");
    // resend・要約は作成者本人だけ（12章 2点目）
    var m0 = Received(ok).Length; var conn0 = ok.Connections;
    var foreignResend = await c2.Post("resend", new { operationId = Guid.NewGuid().ToString(), revisionId = rev2 });
    Check(foreignResend.Code == 409 && foreignResend.Str("code") == "not-candidate" && Received(ok).Length == m0 && ok.Connections == conn0, "別の管理者の候補への resend は拒否（接続も送信もしない）");
    var foreignToken = await Approve(c2, admin2, rev2, tok2, 0);
    Check(foreignToken.Code == 400 && foreignToken.Str("code") == "approval" && await EpochOf(c) == 0, "別の管理者は、リンクを受け取っても承認できない（保存した本人だけ）");
    // 旧操作（draft／test-send／verify／activate／rollback）は撤去済み（PR-3）：管理者でも404。新しい承認トークンも旧の操作では使えない（そもそも存在しない）。
    Check(await AllRemoved(c) && Received(ok).Length == m0 && await h.Db(d => d.EmailTickets.CountAsync(t => t.Id == "msp:" + rev2 && !t.Used)) == 1, "旧操作は404で、メールも送らず承認トークンも消費しない");
    // 承認の入力・再認証・競合
    Check((await Approve(c, admin, rev2, tok2, 0, reason: "", credential: "{}")).Str("code") == "reason" && (await Approve(c, admin, rev2, tok2, 0, reason: "   ", credential: "{}")).Str("code") == "reason" &&
          (await Approve(c, admin, rev2, tok2, 0, reason: new string('あ', 501), credential: "{}")).Str("code") == "reason" && (await Approve(c, admin, rev2, tok2, 0, reason: "a\nb", credential: "{}")).Str("code") == "reason" &&
          (await Approve(c, admin, rev2, tok2, 0, reason: "a\u202Eb", credential: "{}")).Str("code") == "reason", "理由なし・空白だけ・501字・改行・書式文字は拒否（reason）");
    Check((await Approve(c, admin, rev2, tok2, 0, reason: "問題なし；変更項目=なし；理由=偽", credential: "{}")).Str("code") == "reason" && (await Approve(c, admin, rev2, tok2, 0, reason: "a；理由=b", credential: "{}")).Str("code") == "reason",
          "理由に監査の区切り語（；理由=・；変更項目=）を入れると拒否（表示の偽装を防ぐ）");
    Check((await c.Post("approve", new { operationId = Guid.NewGuid().ToString(), credential = "{}", revisionId = rev2, token = tok2, expectedEpoch = 0 })).Str("code") == "body", "理由の項目が無い承認は拒否");
    Check((await Approve(c, admin, rev2, tok2, 0, credential: await Options(c, admin, "submit"))).Str("code") == "reauthentication" &&
          (await Approve(c, admin, rev2, tok2, 0, credential: Cred.Assertion(JsonSerializer.Serialize(new { challenge = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC" }), admin.Key))).Str("code") == "reauthentication", "承認も再認証が必要（別用途・未発行のchallengeは拒否）");
    h.Reauth.NotUserVerified = true;
    Check((await Approve(c, admin, rev2, tok2, 0)).Str("code") == "reauthentication", "承認：UVなしは拒否");
    h.Reauth.NotUserVerified = false;
    Check((await Approve(c, admin, rev2, tok2[..^1] + (tok2[^1] == 'A' ? 'B' : 'A'), 0)).Str("code") == "approval", "承認：誤ったトークンは拒否（固定の理由。期限・使用済み・他人と区別しない）");
    Check((await Approve(c, admin, rev2, tok2, 5)).Str("code") == "expectedEpoch" && await EpochOf(c) == 0, "expectedEpoch が違えば409");
    Check(await h.Db(d => d.EmailTickets.CountAsync(t => t.Id == "msp:" + rev2 && !t.Used)) == 1, "expectedEpoch の競合ではトークンが消費されない（同じトランザクション）");
    // 承認＝有効化（同時承認は1件だけ）
    var c1b = await h.Login(admin);
    var credA = await Options(c, admin, "approve"); var credB = await Options(c1b, admin, "approve");
    var longReason = new string('理', 500);
    var both = await Task.WhenAll(Approve(c, admin, rev2, tok2, 0, reason: longReason, credential: credA), Approve(c1b, admin, rev2, tok2, 0, reason: longReason, credential: credB));
    Check(both.Count(x => x.Code == 200) == 1 && both.Count(x => x.Code is 400 or 409) == 1, $"同時の承認は1件だけ通る（{both[0].Code},{both[1].Code}）");
    var okApprove = both.Single(x => x.Code == 200);
    Check(okApprove.Str("status") == "active" && okApprove.Json().GetProperty("epoch").GetInt64() == 1 && okApprove.Json().GetProperty("active").GetProperty("id").GetString() == rev2 &&
          okApprove.Json().GetProperty("active").GetProperty("state").GetString() == "verified", "承認で有効になる（Verified・Epoch 1）");
    Check(await SendVia(h, "n-active") == EmailSendOutcome.Accepted, "承認後は送信器が新しい設定で送る");
    Check((await Approve(c, admin, rev2, tok2, 1)).Code == 400, "承認リンクは一回限り（承認済みは再利用できない）");
    var approveAudit = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.Action == MailSettingsService.ApprovedAction).ToListAsync());
    Check(approveAudit.Count == 1 && approveAudit[0].EntityId == rev2 && approveAudit[0].ActorId == admin.Id &&
          approveAudit[0].Detail == "承認：変更項目=host,port,security,username,password,fromAddress,fromDisplayName；理由=" + longReason && approveAudit[0].Detail!.Length <= 1000 && approveAudit[0].Detail.Split("；理由=").Length == 2, "監査 mail-settings.approved に変更項目と理由（500字まで）を記録（1000字以内）");
    // 冪等：同じ operationId の再送
    Check(await h.Db(d => d.MailSettingsRevisions.AsNoTracking().CountAsync(r => r.State == "Verified")) == 1, "Verified は承認した1件だけ");

    // ---- 12章 1点目：承認後の保存でパスワード空欄の引き継ぎは、接続先がすべて同じときだけ ----
    var countBefore = await h.Db(d => d.MailSettingsRevisions.CountAsync());
    var unusedBefore = await h.Db(d => d.EmailTickets.CountAsync(t => t.Id.StartsWith("msr:") && !t.Used));
    var rejections = 0;
    foreach (var (name, hh, pp, uu, sec) in new[] { ("ホストだけ変更", HostB, 587, UserA, "starttls"), ("ポートだけ変更", HostA, 2525, UserA, "starttls"), ("ユーザー名だけ変更", HostA, 587, UserB, "starttls"), ("暗号化方式だけ変更", HostA, 587, UserA, "ssl") })
    {
        var conns = ok.Connections + authfail.Connections;
        var rej = await Submit(c, admin, hh, pp, uu, "", security: sec);
        Check(rej.Code == 400 && rej.Str("code") == "password" && ok.Connections + authfail.Connections == conns && !rej.Body.Contains(PasswordA), "submit：" + name + "＋空パスワードは拒否（接続もしない）");
        rejections++;
    }
    Check(await h.Db(d => d.EmailTickets.CountAsync(t => t.Id.StartsWith("msr:") && !t.Used)) == unusedBefore + rejections, "パスワード不足で拒否しても、パスキーの再認証は使い切らない（取り直し不要）");
    Check(await h.Db(d => d.MailSettingsRevisions.CountAsync()) == countBefore, "拒否したときは改訂を作らない");
    Check((await Submit(c, admin, HostA, 587, UserA, "", fromName: "名前\u202E偽装")).Str("code") == "fromDisplayName", "差出人名の書式文字（Cf。U+202E）は submit で拒否");
    // ---- 引き継ぎ（同じ接続先・差出人名だけ変更）→resend→旧リンクは無効→承認 ----
    var m1 = Received(ok).Length;
    var s2 = await Submit(c, admin, HostA, 587, UserA, "", fromName: "合成 送信者2");
    var rev3 = s2.Str("revisionId")!;
    Check(s2.Code == 200 && s2.Str("result") == "accepted" && ok.AuthPassword == PasswordA && Received(ok).Length == m1 + 1, "同じ接続先ならパスワード空欄は引き継がれ、確認メールを送る");
    var pw3 = await h.Db(d => d.MailSettingsRevisions.AsNoTracking().Where(r => r.Id == rev3).Select(r => r.ProtectedPassword).SingleAsync());
    var pw2 = await h.Db(d => d.MailSettingsRevisions.AsNoTracking().Where(r => r.Id == rev2).Select(r => r.ProtectedPassword).SingleAsync());
    Check(Convert.ToHexString(pw3!) == Convert.ToHexString(pw2!), "引き継いだ保護済みの値は有効な改訂と同じ");
    var tok3a = LastApprove(ok, rev3);
    var resend = await c.Post("resend", new { operationId = Guid.NewGuid().ToString(), revisionId = rev3 });
    Check(resend.Code == 200 && resend.Str("stage") == "send" && resend.Str("result") == "accepted" && Received(ok).Length == m1 + 2, "resend：接続確認からやり直して確認メールを再送");
    var tok3b = LastApprove(ok, rev3);
    Check(tok3a != tok3b, "resend は新しいトークンを発行する");
    Check((await Approve(c, admin, rev3, tok3a, 1)).Str("code") == "approval", "resend の前のリンクは無効");
    var rsOp = Guid.NewGuid().ToString(); var m2 = Received(ok).Length;
    var rs1 = await c.Post("resend", new { operationId = rsOp, revisionId = rev3 }); var tok3c = LastApprove(ok, rev3);
    var rs2 = await c.Post("resend", new { operationId = rsOp, revisionId = rev3 });
    Check(rs1.Code == 200 && rs2.Code == 200 && rs2.Str("result") == "accepted" && Received(ok).Length == m2 + 1, "resend の同じ operationId の再送は送り直さない");
    var ap3 = await Approve(c, admin, rev3, tok3c, 1);
    Check(ap3.Code == 200 && ap3.Json().GetProperty("epoch").GetInt64() == 2 && ap3.Json().GetProperty("active").GetProperty("id").GetString() == rev3 && (await StateRow(h)).PreviousRevisionId == rev2 && !ap3.Body.Contains("previous"), "最新のリンクで承認：有効＝新・直前＝旧（DB）・Epoch 2。応答に直前は出ない");
    Check((await h.Db(d => d.Audits.AsNoTracking().SingleAsync(a => a.EntityId == rev3 && a.Action == MailSettingsService.ApprovedAction))).Detail == "承認：変更項目=fromDisplayName；理由=合成の承認理由", "監査の変更項目は有効な改訂との差（引き継いだパスワードは変更なし）");
    // 冪等の承認
    var apOp = Guid.NewGuid().ToString();
    var s3 = await Submit(c, admin, HostA, 587, UserA, "", fromName: "合成 送信者3"); var rev4 = s3.Str("revisionId")!; var tok4 = LastApprove(ok, rev4);
    var a1 = await Approve(c, admin, rev4, tok4, 2, operationId: apOp); var a2 = await Approve(c, admin, rev4, tok4, 2, operationId: apOp);
    Check(a1.Code == 200 && a2.Code == 200 && a2.Json().GetProperty("epoch").GetInt64() == 3 && await EpochOf(c) == 3, "承認の同じ operationId の再送は同じ結果（切替を繰り返さない）");
    Check((await Approve(c, admin, rev3, tok4, 3, operationId: apOp)).Str("code") == "operationId", "同じ operationId を別の改訂に使うと409");

    // ---- 期限切れ・古い候補・旧の保存との交差 ----
    var s4 = await Submit(c, admin, HostA, 587, UserA, "", fromName: "合成 送信者4"); var rev5 = s4.Str("revisionId")!; var tok5 = LastApprove(ok, rev5);
    h.Clock.Advance(TimeSpan.FromMinutes(31));
    var pExp = (await c.Get(T.Base + "pending")).Json().GetProperty("pending");
    Check(pExp.GetProperty("state").GetString() == "expired" && pExp.GetProperty("summary").GetProperty("host").GetString() == HostA, "期限切れは state=expired（作成者本人には要約も返す）");
    Check((await Approve(c, admin, rev5, tok5, 3)).Str("code") == "approval", "30分を過ぎた承認リンクは拒否");
    var rsExp = await c.Post("resend", new { operationId = Guid.NewGuid().ToString(), revisionId = rev5 }); var tok5b = LastApprove(ok, rev5);
    Check(rsExp.Str("result") == "accepted" && (await Approve(c, admin, rev5, tok5b, 3)).Code == 200, "期限切れでも resend で新しいリンクを送れば承認できる");
    var s5 = await Submit(c, admin, HostA, 587, UserA, "", fromName: "合成 送信者5"); var rev6 = s5.Str("revisionId")!; var tok6 = LastApprove(ok, rev6);
    var s6 = await Submit(c, admin, HostA, 587, UserA, "", fromName: "合成 送信者6"); var rev7 = s6.Str("revisionId")!; var tok7 = LastApprove(ok, rev7);
    Check((await Approve(c, admin, rev6, tok6, 4)).Str("code") == "approval" && await h.Db(d => d.MailSettingsRevisions.AllAsync(r => r.Id != rev6 || r.State == "Superseded")), "新しい保存で前の候補のリンクは無効（Superseded）");
    Check((await c.Post("resend", new { operationId = Guid.NewGuid().ToString(), revisionId = rev6 })).Str("code") == "not-candidate", "古い候補への resend は拒否");
    // 新しい保存で前の候補（rev7）のリンクは無効になる（msp: は常に最新の候補の1行だけ）
    var s7 = await Submit(c, admin, HostA, 587, UserA, "", fromName: "合成 送信者7"); var rev8 = s7.Str("revisionId")!; var tok8 = LastApprove(ok, rev8);
    Check(await TicketCount(h, "msp:") == 1 && (await Approve(c, admin, rev7, tok7, 4)).Str("code") == "approval" && (await c.Post("resend", new { operationId = Guid.NewGuid().ToString(), revisionId = rev7 })).Str("code") == "not-candidate",
          "新しい submit は前の候補の承認トークン（msp:）を消し、その候補を Superseded にする");
    // 承認時に Draft・最新を確かめる：承認済みの改訂（Previous など）は承認できない
    Check((await Approve(c, admin, rev2, tok2, 4)).Code == 400, "承認済みの古い改訂は承認できない");
    var ap8 = await Approve(c, admin, rev8, tok8, 4);
    Check(ap8.Code == 200 && ap8.Json().GetProperty("epoch").GetInt64() == 5, "最新の候補は承認できる（Epoch 5）");
    // 旧の activate・rollback は無い（404）ので、承認済みの直前の改訂を理由なしで再有効化する手段が無い
    Check(await AllRemoved(c) && await EpochOf(c) == 5 && (await StateRow(h)).ActiveRevisionId == rev8 && (await StateRow(h)).PreviousRevisionId == rev5, "旧の activate・rollback は無い：直前の改訂（rev5）を理由なしで有効にできない");

    // ---- 秘密：応答・監査・DB・ログに平文が無い ----
    var audits = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action.StartsWith("mail-settings.")).ToListAsync());
    var auditText = JsonSerializer.Serialize(audits);
    foreach (var secret in secrets.Concat([HostA, HostB, UserA, UserB, Sentinel, "sender@example.invalid", admin.Email]))
        Check(!auditText.Contains(secret, StringComparison.Ordinal), "新しい流れの監査にパスワード・ホスト・ユーザー名・アドレス・トークンを書かない");
    Check(audits.Where(x => x.Action == MailSettingsService.SubmittedAction || x.Action == MailSettingsService.ResentAction).All(x => x.Detail!.Contains("；段階=") && x.Detail.Contains("；結果=")), "submit・resend の監査は段階と結果コードを持つ");
    var dbText = await h.Db(async d => JsonSerializer.Serialize(await d.MailSettingsRevisions.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await d.EmailTickets.AsNoTracking().ToListAsync()));
    var files = Directory.GetFiles(h.Dir, "mail-settings.db*").Select(f => { using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var ms = new MemoryStream(); fs.CopyTo(ms); return ms.ToArray(); }).ToArray();
    foreach (var secret in secrets)
    {
        var secretBytes = Encoding.UTF8.GetBytes(secret);
        Check(!dbText.Contains(secret, StringComparison.Ordinal) && files.All(f => f.AsSpan().IndexOf(secretBytes) < 0), "DBにパスワード・承認トークンの平文が無い");
        Check(!h.Logs.Text.Contains(secret, StringComparison.Ordinal), "ログにパスワード・承認トークンを出さない");
    }
    foreach (var secret in new[] { HostA, HostB, UserA, UserB }) Check(!h.Logs.Text.Contains(secret, StringComparison.Ordinal), "ログにホスト・ユーザー名を出さない");
    Check(h.Logs.Text.Contains("action=submit") && h.Logs.Text.Contains("action=approve"), "診断は固定語の段階と結果コードだけで記録される");
    foreach (var body in Bodies) Check(secrets.All(x => !body.Contains(x, StringComparison.Ordinal)), "応答にパスワード・承認トークンを出さない");
}

// ---- 8b. 流量制限：submit と resend は合計で数え、承認は利用者別 ----
await using (var h = await Harness.StartAsync(o => { o.TestSendUserLimit = 2; o.TestSendIpLimit = 100; o.VerifyUserLimit = 2; }))
{
    await using var s1 = new FakeSmtpServer("accept");
    h.Names[HostA] = [IPAddress.Loopback]; h.Ports[587] = s1.Port;
    var u = await h.SeedUser("n-rate", admin: true);
    var c = await h.Login(u);
    var first = await Submit(c, u, HostA, 587, "", "");
    var rev = first.Str("revisionId")!;
    var codes = new List<int> { first.Code, (await c.Post("resend", new { operationId = Guid.NewGuid().ToString(), revisionId = rev })).Code };
    var throttledCred = await Options(c, u, "submit");
    var reauthBefore = await h.Db(d => d.EmailTickets.CountAsync(t => t.Id.StartsWith("msr:") && !t.Used));
    var throttled = await c.Post("submit", DraftBody(throttledCred, HostA, 587, "", ""));
    codes.Add(throttled.Code);
    Check(codes.SequenceEqual([200, 200, 429]) && Received(s1).Length == 2, $"submit と resend は合計で利用者別の上限（{string.Join(',', codes)}）。上限超過では送らない");
    Check(await h.Db(d => d.EmailTickets.CountAsync(t => t.Id.StartsWith("msr:") && !t.Used)) == reauthBefore, "流量制限は再認証の消費より前（429では発行済みの challenge を消費しない）");
    var ap = new List<int>();
    for (var i = 0; i < 3; i++) ap.Add((await c.Post("approve", new { operationId = Guid.NewGuid().ToString(), credential = await Options(c, u, "approve"), revisionId = rev, token = new string('A', 43), reason = "x", expectedEpoch = 0 })).Code);
    Check(ap.SequenceEqual([400, 400, 429]), $"承認の利用者別上限（{string.Join(',', ap)}）");
}

// ---- 8c. 初期設定（端末表示の限定セッション）：submit／approve は再認証なし・理由は固定文「初期設定」（Q46=A） ----
await using (var h = await Harness.StartAsync())
{
    await using var ok = new FakeSmtpServer("accept");
    await using var bad = new FakeSmtpServer("authfail");
    h.Names[HostA] = [IPAddress.Loopback]; h.Ports[587] = ok.Port; h.Ports[2525] = bad.Port;
    var (s, uid, mailAddr) = await SetupSession(h, "n-setup");
    var stSetup = await s.State();
    Check(stSetup.Code == 200 && stSetup.Str("status") == "unset" && !stSetup.Body.Contains("previous") && !stSetup.Body.Contains("candidate"), "端末表示から始めた初期設定の限定セッションは、メール未設定の状態を読める（旧項目なし）");
    Check((await s.Post("reauth-options", new { purpose = "submit" })).Code == 403, "初期設定の限定セッションでは再認証の発行は403");
    Check(await AllRemoved(s), "初期設定の限定セッションからも旧操作（draft・test-send・verify・activate・rollback）は404");
    Check((await s.Get("/test/business")).Code is 401 or 403 or 404, "初期設定の限定セッションは他の管理・業務APIへ入れない");
    Check((await s.Get(T.Base + "pending")).Code == 200, "初期設定の限定セッションは pending を読める");
    Check((await s.Post("submit", DraftBody("{}", HostA, 587, UserA, PasswordA))).Code == 400 && (await s.Post("approve", new { operationId = Guid.NewGuid().ToString(), credential = "{}", revisionId = Guid.NewGuid().ToString(), token = new string('A', 43), reason = "x", expectedEpoch = 0 })).Code == 400,
          "初期設定の submit・approve に credential・reason を付けると400（再認証の経路と混ぜない）");
    var fail = await s.Post("submit", SetupDraft(HostA, 2525, UserA, PasswordA));
    Check(fail.Code == 200 && fail.Str("stage") == "check" && fail.Str("result") == "auth-failed" && Received(bad).Length == 0, "初期設定にも接続確認がある（失敗したらメールは送らない）");
    // 他の利用者が作成した Draft は、承認トークン（初期設定中のアカウントに束縛した有効な行）があっても承認できない（作成者本人だけ。409 not-candidate・トークンは消費されない）
    var foreignOwner = await h.SeedUser("n-setup-foreign", admin: false);
    var foreignRevision = Guid.NewGuid().ToString(); var foreignTok = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)); secrets.Add(foreignTok);
    var nowSec = h.Clock.Now.ToUnixTimeSeconds();
    await h.Db(async d =>
    {
        d.MailSettingsRevisions.Add(new MailSettingsRevision { Id = foreignRevision, Host = HostA, Port = 587, Security = 0, FromAddress = "sender@example.invalid", FromDisplayName = "他の管理者の候補",
            CreatedAt = nowSec + 60, CreatedBy = foreignOwner.Id, State = "Draft", RowVersion = 1 });
        d.EmailTickets.Add(new Sem.Web.Runtime.EmailTicket { Id = "msp:" + foreignRevision, UserId = uid, Hash = AuthenticationSession.Hash(MailSettingsService.ApprovePurpose + foreignRevision + ":" + foreignTok), Expires = nowSec + 1800 });
        await d.SaveChangesAsync();
    });
    var foreignApprove = await s.Post("approve", new { operationId = Guid.NewGuid().ToString(), revisionId = foreignRevision, token = foreignTok, expectedEpoch = 0 });
    Check(foreignApprove.Code == 409 && foreignApprove.Str("code") == "not-candidate" && await h.Db(d => d.EmailTickets.CountAsync(x => x.Id == "msp:" + foreignRevision && !x.Used)) == 1 && !await h.Db(d => d.MailSettingsStates.AnyAsync()),
          "初期設定：他の利用者が作成した Draft は承認できない（409 not-candidate・トークンは消費されず・有効設定は変わらない）");
    var good = await s.Post("submit", SetupDraft(HostA, 587, UserA, PasswordA));
    var rev = good.Str("revisionId")!;
    Check(good.Code == 200 && good.Str("stage") == "send" && good.Str("result") == "accepted" && !good.Body.Contains(PasswordA), $"初期設定の submit（再認証なし） {good.Code} {good.Body}");
    var m = Parse(Received(ok)[^1]);
    Check(m.To.Mailboxes.Single().Address == mailAddr && (m.TextBody ?? "").Contains(h.Origin + "/#/account/setup?revision=" + rev + "&approve="), "確認メールは初期設定中のアカウントの宛先へ・リンクは初期設定の画面（#/account/setup）");
    var tok = ApproveOf(m.TextBody ?? ""); secrets.Add(tok);
    var wrong = await s.Post("approve", new { operationId = Guid.NewGuid().ToString(), revisionId = rev, token = new string('A', 43), expectedEpoch = 0 });
    Check(wrong.Str("code") == "approval", "初期設定でも誤ったトークンは拒否");
    var ap = await s.Post("approve", new { operationId = Guid.NewGuid().ToString(), revisionId = rev, token = tok, expectedEpoch = 0 });
    Check(ap.Code == 200 && ap.Str("status") == "active" && ap.Json().GetProperty("active").GetProperty("id").GetString() == rev, "初期設定の承認（再認証・理由の入力なし）で有効になる");
    var audit = await h.Db(d => d.Audits.AsNoTracking().SingleAsync(a => a.EntityId == rev && a.Action == MailSettingsService.ApprovedAction));
    Check(audit.Detail!.EndsWith("；理由=初期設定") && audit.ActorId == uid, "初期設定の承認の理由は固定文「初期設定」");
    Check(await h.Db(d => MailSettingsService.VerifiedBySetupUserAsync(d, uid, default)), "初期設定の完了条件（特権アカウント自身が承認した有効な設定）を満たす");
    Check(await SendVia(h, "n-setup") == EmailSendOutcome.Accepted, "承認後は送信器が新しい設定で送る");
    var after = new[] { (await s.Get(T.Base + "pending")).Code, (await s.Post("submit", SetupDraft(HostA, 587, UserA, PasswordA))).Code, (await s.Post("resend", new { operationId = Guid.NewGuid().ToString(), revisionId = rev })).Code };
    Check(after.All(x => x == 403), $"メール送信設定が有効になると、限定セッションの新しい操作もすべて403（{string.Join(',', after)}）");
    var stage = await s.Get("/api/setup/status");
    Check(stage.Code == 200 && stage.Str("stage") == "passkey-pending", "有効になったら最初のキー登録の段階へ進む");
    // 初期設定（8c）のログ・監査・DBに、初期設定のトークン・承認トークン・確認リンク・パスワードが出ない
    var setupLink = (m.TextBody ?? "");
    var linkBit = setupLink[setupLink.IndexOf("/#/account/setup", StringComparison.Ordinal)..].Split('\n')[0].Trim();
    var setupDb = await h.Db(async x => JsonSerializer.Serialize(await x.Audits.AsNoTracking().ToListAsync()) + JsonSerializer.Serialize(await x.MailSettingsRevisions.AsNoTracking().Select(r => new { r.Host, r.Username, r.CreatedBy }).ToListAsync()) + JsonSerializer.Serialize(await x.EmailTickets.AsNoTracking().ToListAsync()));
    foreach (var secret in secrets.Concat([tok, linkBit, PasswordA]))
        Check(!h.Logs.Text.Contains(secret, StringComparison.Ordinal) && !setupDb.Contains(secret, StringComparison.Ordinal), "初期設定のログ・監査・DBに、トークン・確認リンク・パスワードが出ない");
    Check(!h.Logs.Text.Contains("&approve=") && !h.Logs.Text.Contains("approve=" + tok), "ログに承認URL（&approve=…）を出さない");
    Check(h.Logs.Text.Contains("setup-session-out-of-scope") && h.Logs.Text.Contains("action=submit") && h.Logs.Text.Contains("action=approve"), "初期設定の操作・範囲外の拒否は固定語で記録される");
    foreach (var body in Bodies) Check(!body.Contains(tok, StringComparison.Ordinal) && !body.Contains(PasswordA, StringComparison.Ordinal), "初期設定の応答に承認トークン・パスワードを出さない");
}
await using (var h = await Harness.StartAsync())
{
    var (s, _, _) = await SetupSession(h, "n-setup-email", terminal: false);
    Check((await s.Get(T.Base + "pending")).Code == 403 && (await s.Post("submit", SetupDraft(HostA, 587, UserA, PasswordA))).Code == 403, "確認メールから始めた初期設定の限定セッションには新しい操作も403");
}


// ---- 8d. 移行期：旧の draft／test-send が残した行（msv: トークン・Draft・検証済みで未切替の Verified）があっても安全に無視され、新しい保存で掃除される ----
await using (var h = await Harness.StartAsync())
{
    await using var ok = new FakeSmtpServer("accept");
    h.Names[HostA] = [IPAddress.Loopback]; h.Ports[587] = ok.Port;
    var admin = await h.SeedUser("n-legacy", admin: true);
    var c = await h.Login(admin);
    var now = h.Clock.Now.ToUnixTimeSeconds();
    var legacyDraft = Guid.NewGuid().ToString(); var legacyVerified = Guid.NewGuid().ToString();
    var legacyToken = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)); secrets.Add(legacyToken);
    var legacyVerifiedToken = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)); secrets.Add(legacyVerifiedToken);
    await h.Db(async d =>
    {
        d.MailSettingsRevisions.Add(new MailSettingsRevision { Id = legacyVerified, Host = HostA, Port = 587, Security = 0, FromAddress = "sender@example.invalid", FromDisplayName = "旧の検証済み",
            CreatedAt = now - 120, CreatedBy = admin.Id, VerifiedAt = now - 100, VerifiedBy = admin.Id, State = "Verified", RowVersion = 1 });
        d.MailSettingsRevisions.Add(new MailSettingsRevision { Id = legacyDraft, Host = HostA, Port = 587, Security = 0, FromAddress = "sender@example.invalid", FromDisplayName = "旧の候補",
            CreatedAt = now - 60, CreatedBy = admin.Id, State = "Draft", RowVersion = 1 });
        // 旧の用途・接頭辞（msv:／mail-settings-verify:）のトークン行。旧の test-send が作ったものと同じ形。
        d.EmailTickets.Add(new Sem.Web.Runtime.EmailTicket { Id = "msv:" + legacyDraft, UserId = admin.Id, Hash = AuthenticationSession.Hash("mail-settings-verify:" + legacyDraft + ":" + legacyToken), Expires = now + 1800 });
        d.EmailTickets.Add(new Sem.Web.Runtime.EmailTicket { Id = "msv:" + legacyVerified, UserId = admin.Id, Hash = AuthenticationSession.Hash("mail-settings-verify:" + legacyVerified + ":" + legacyVerifiedToken), Expires = now + 1800 });
        await d.SaveChangesAsync();
    });
    var st = await c.State(); var pend = await c.Get(T.Base + "pending");
    Check(st.Code == 200 && st.Str("status") == "unset" && !st.Body.Contains("candidate") && pend.Code == 200 && pend.Json().GetProperty("pending").ValueKind == JsonValueKind.Null, "旧の行が残っていても状態・pending は読める（承認待ちには出ない）");
    // msv: トークンで承認を試みる（用途・接頭辞が違うので通らない。再認証は有効なものを使う）
    var legacyTry = await Approve(c, admin, legacyDraft, legacyToken, 0);
    Check(legacyTry.Code == 400 && legacyTry.Str("code") == "approval" && await EpochOf(c) == 0 && !await h.Db(d => d.MailSettingsStates.AnyAsync()), "旧の検証トークン（msv:）の行が残っていても承認は拒否される（有効設定は変わらない）");
    var legacyTry2 = await Approve(c, admin, legacyVerified, legacyVerifiedToken, 0);
    Check(legacyTry2.Str("code") == "approval", "旧の検証済み（Verified）の改訂へも msv: トークンでは承認できない");
    Check(await h.Db(d => d.EmailTickets.CountAsync(t => t.Id.StartsWith("msv:") && !t.Used)) == 2 && await AllRemoved(c), "旧の行は消費されず・旧操作は404のまま");
    // 新しい保存で旧の行（msv:・Draft・Verified）は掃除され、旧のトークンは新しい候補の承認にも使えない
    var m0 = Received(ok).Length;
    var sub = await Submit(c, admin, HostA, 587, "", "");
    var rev = sub.Str("revisionId")!; var tok = LastApprove(ok, rev);
    Check(sub.Str("result") == "accepted" && Received(ok).Length == m0 + 1 && await TicketCount(h, "msv:") == 0 && await TicketCount(h, "msp:") == 1, "新しい submit は旧の msv: 行を消す（msp: は新しい候補の1行だけ）");
    Check(await h.Db(d => d.MailSettingsRevisions.Where(r => r.Id == legacyDraft || r.Id == legacyVerified).AllAsync(r => r.State == "Superseded")), "旧の Draft・Verified の改訂は Superseded になる");
    Check((await Approve(c, admin, rev, legacyToken, 0)).Str("code") == "approval" && (await Approve(c, admin, legacyDraft, tok, 0)).Str("code") == "approval", "旧のトークンは新しい候補の承認に使えない・新しいトークンは旧の改訂に使えない");
    var good = await Approve(c, admin, rev, tok, 0);
    Check(good.Code == 200 && good.Str("status") == "active", "新しい流れの承認は通る");
}


Console.WriteLine($"メール送信設定（API）: {checks}検査成功（{watch.Elapsed.TotalSeconds:F0}秒）。合成データ・一時SQLite・使い捨て鍵・loopbackの偽SMTPのみ。");
Console.WriteLine("注意: パスキーの暗号検証は固定結果の差し替え境界で代替した。TLS経路（証明書検証）・実SMTP・実メールの到達は未確認。");
