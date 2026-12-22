using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication.Mail;
using Sem.Hosting;

// メール送信基盤の検査。合成データ（example.invalid）だけを使い、実SMTP・実メールへ接続しない。
int checks = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception(label); checks++; }
void Throws<T>(Action run, string label) where T : Exception { try { run(); } catch (T) { checks++; return; } throw new Exception(label); }
void Rejected(Func<string, string?> env, string label)
{
    try { ProductSettings.Load(env); } catch (InvalidOperationException e) { Check(e.Message.StartsWith("SEM_PRODUCT_") && !e.Message.Contains("secret"), label); return; }
    throw new Exception(label);
}

var mail = new Dictionary<string, string> {
    ["SEM_MAIL_SMTP_HOST"] = "smtp.example.invalid", ["SEM_MAIL_SMTP_PORT"] = "465", ["SEM_MAIL_SMTP_SECURITY"] = "SslOnConnect",
    ["SEM_MAIL_SMTP_USERNAME"] = "sender-secret-user", ["SEM_MAIL_SMTP_PASSWORD_FILE"] = "/run/secrets/sem-mail-secret", ["SEM_MAIL_FROM"] = "noreply@example.invalid",
};
// MIMEのヘッダー名の大文字小文字（Message-Id等）は区別しない。
bool Has(string text, string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
string? Env(Dictionary<string, string> map, string name) => map.GetValueOrDefault(name);

// 製品配置：demoへ混在させない／authenticatedで読み取る／不正は固定コードで拒否する。
var product = new Dictionary<string, string> {
    ["SEM_APPLICATION_MODE"] = "authenticated", ["SEM_AUTH_ORIGIN"] = "https://localhost:19876", ["SEM_AUTH_DATABASE"] = "/srv/sem/data/sem.sqlite",
    ["SEM_AUTH_KEYS_DIRECTORY"] = "/srv/sem/keys", ["SEM_AUTH_BACKUP_DIRECTORY"] = "/srv/sem-backup",
};
Check(!ProductSettings.Load(n => Env(product, n))!.MailEnvironmentPresent, "メール設定なしの実配置は環境変数なし");
var withMail = new Dictionary<string, string>(product); foreach (var kv in mail) withMail[kv.Key] = kv.Value;
// 環境変数 SEM_MAIL_* は読まない（Q45=A）：値が正しくても、不正でも、一部だけでも、起動は止まらず、設定は取り込まれず、有無だけが分かる。
foreach (var (name, map) in new (string, Dictionary<string, string>)[] {
    ("完全指定", withMail),
    ("不正値", new(withMail) { ["SEM_MAIL_SMTP_PORT"] = "0" }),
    ("一部だけ", new(product) { ["SEM_MAIL_SMTP_HOST"] = "smtp.example.invalid" }),
    ("存在しないパスワードファイル", new(withMail) { ["SEM_MAIL_SMTP_PASSWORD_FILE"] = "/nonexistent/sem-mail-secret" }) }) {
    var loaded = ProductSettings.Load(n => Env(map, n))!;
    Check(loaded.MailEnvironmentPresent && loaded.Database == "/srv/sem/data/sem.sqlite", $"環境変数のメール設定は読まず、有無だけを控える（{name}）");
}
var demoMixed = new Dictionary<string, string> { ["SEM_MAIL_FROM"] = "noreply@example.invalid" };
Rejected(n => Env(demoMixed, n), "demoへメール設定を混在しない");
var demoExplicit = new Dictionary<string, string>(demoMixed) { ["SEM_APPLICATION_MODE"] = "demo" };
Rejected(n => Env(demoExplicit, n), "明示demoへメール設定を混在しない");
Check(ProductSettings.Load(_ => null) is null, "既定はdemo（メール設定なし）");

// 送信：未接続は常にNotConfigured。Acceptedを偽装しない。
await using (var provider = new ServiceCollection().AddSemMail().BuildServiceProvider()) {
    var sender = provider.GetRequiredService<ISemEmailSender>();
    Check(!SemMail.IsAvailable(sender) && !SemMail.IsAvailable(null) && !SemMail.IsAvailable(new DisabledEmailSender()), "設定なしは使えない判定（DisabledEmailSender と同じ）");
    var message = new OutgoingEmail(SemMessageId.For("check", "1"), "to@example.invalid", "件名", "本文");
    Check(await sender.SendAsync(message, CancellationToken.None) == EmailSendOutcome.NotConfigured, "設定なしはNotConfigured");
}
// 環境変数の設定が残っていても、DBの有効設定が無ければ送らない（NotConfigured）。
await using (var provider = new ServiceCollection().AddSemMail().BuildServiceProvider()) {
    var message = new OutgoingEmail(SemMessageId.For("check", "1"), "to@example.invalid", "件名", "本文");
    Check(provider.GetRequiredService<ISemEmailSender>() is ConfiguredEmailSender { IsConfigured: false } && !SemMail.IsAvailable(provider.GetRequiredService<ISemEmailSender>()), "DBの有効設定が無ければ使えない送信器");
    Check(await provider.GetRequiredService<ISemEmailSender>().SendAsync(message, CancellationToken.None) == EmailSendOutcome.NotConfigured, "DBの有効設定が無ければNotConfigured（接続しない）");
}
Check((await new ServiceCollection().AddSemMail().BuildServiceProvider().GetRequiredService<ISemEmailSender>().SendAsync(
    new OutgoingEmail(SemMessageId.For("check", "1"), "to@example.invalid", "subject", "body"), CancellationToken.None)) == EmailSendOutcome.NotConfigured, "設定なしの送信器はNotConfigured");

// メッセージ：ヘッダー注入の拒否、ToStringの秘匿、Message-IDの安定性。
Throws<ArgumentException>(() => new OutgoingEmail("<id@x.invalid>", "to@example.invalid\r\nBcc: x@example.invalid", "s", "b"), "宛先の改行拒否");
Throws<ArgumentException>(() => new OutgoingEmail("<id@x.invalid>", "to@example.invalid", "s\nBcc: x", "b"), "件名の改行拒否");
Throws<ArgumentException>(() => new OutgoingEmail("", "to@example.invalid", "s", "b"), "空のMessage-ID拒否");
var secretBody = new OutgoingEmail("<id@x.invalid>", "to@example.invalid", "subject-secret", "body-token-secret");
Check(!secretBody.ToString().Contains("example") && !secretBody.ToString().Contains("secret"), "OutgoingEmailのToStringに内容を出さない");
Check(SemMessageId.For("verify", "op-1") == SemMessageId.For("verify", "op-1"), "同じ入力のMessage-IDは同一");
Check(SemMessageId.For("verify", "op-1") != SemMessageId.For("verify", "op-2") && SemMessageId.For("verify", "op-1") != SemMessageId.For("notify", "op-1"), "入力が違えばMessage-IDも違う");
Check(System.Text.RegularExpressions.Regex.IsMatch(SemMessageId.For("verify", "op-1"), "^<[0-9a-f]{32}@mail\\.sem\\.invalid>$"), "Message-ID形式");
Throws<ArgumentException>(() => SemMessageId.For("", "x"), "用途なしのMessage-ID拒否");

// SMTP送信：loopbackの偽サーバーで、成功・認証・一時／恒久失敗・タイムアウト・取消を確認する。
var tempDir = Path.Combine(Path.GetTempPath(), "sem-mail-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
try {
    const string secretPassword = "synthetic-password-sentinel";
    // 送信は DB の有効設定（保護済みパスワード）だけ。環境変数・パスワードファイルの経路は廃止した（T31 段2）。
    var protector = Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(tempDir, "keys"))).CreateProtector(ConfiguredEmailSender.ProtectionPurpose);
    StoredMailTarget Settings(int port, bool auth, byte[]? password = null) => new("synthetic-revision", "127.0.0.1", port, MailSecurity.StartTls, auth ? "synthetic-user" : null,
        auth ? password ?? protector.Protect(System.Text.Encoding.UTF8.GetBytes(secretPassword)) : null, "noreply@example.invalid", "SEM 合成");
    SmtpEmailSender Sender(StoredMailTarget s, int timeoutMs = 5000) => new(s, protector, MailKit.Security.SecureSocketOptions.None, TimeSpan.FromMilliseconds(timeoutMs));
    var mailId = SemMessageId.For("verify", "op-1");
    var outgoing = new OutgoingEmail(mailId, "to@example.invalid", "Synthetic subject", "synthetic-body-sentinel");

    await using (var server = new FakeSmtpServer("accept")) {
        var sender = Sender(Settings(server.Port, false));
        Check(await sender.SendAsync(outgoing, CancellationToken.None) == EmailSendOutcome.Accepted, "偽SMTPが受理したらAccepted");
        Check(await sender.SendAsync(outgoing, CancellationToken.None) == EmailSendOutcome.Accepted, "同じ要求の再送もAccepted");
        string[] received; lock (server.Messages) received = server.Messages.ToArray();
        Check(received.Length == 2 && received.All(m => Has(m, "Message-ID: " + mailId) && Has(m, "synthetic-body-sentinel") && Has(m, "To: to@example.invalid")), "Message-ID・宛先・本文を送る");
        Check(Has(received[0], "Message-ID: " + mailId) && Has(received[1], "Message-ID: " + mailId), "再試行でMessage-IDが同一");
        Check(server.AuthUser is null, "認証なし設定では認証しない");
    }
    await using (var server = new FakeSmtpServer("accept")) {
        Check(await Sender(Settings(server.Port, true)).SendAsync(outgoing, CancellationToken.None) == EmailSendOutcome.Accepted, "認証あり設定でAccepted");
        Check(server.AuthUser == "synthetic-user" && server.AuthPassword == secretPassword, "保護済みパスワードを復号して認証");
    }
    await using (var server = new FakeSmtpServer("authfail"))
        Check(await Sender(Settings(server.Port, true)).SendAsync(outgoing, CancellationToken.None) == EmailSendOutcome.PermanentFailure, "認証失敗は恒久失敗");
    await using (var server = new FakeSmtpServer("rcpt550"))
        Check(await Sender(Settings(server.Port, false)).SendAsync(outgoing, CancellationToken.None) == EmailSendOutcome.PermanentFailure, "5xxは恒久失敗");
    await using (var server = new FakeSmtpServer("rcpt451"))
        Check(await Sender(Settings(server.Port, false)).SendAsync(outgoing, CancellationToken.None) == EmailSendOutcome.TransientFailure, "4xxは一時失敗");
    await using (var server = new FakeSmtpServer("drop"))
        Check(await Sender(Settings(server.Port, false)).SendAsync(outgoing, CancellationToken.None) == EmailSendOutcome.TransientFailure, "切断は一時失敗");
    await using (var server = new FakeSmtpServer("silent")) {
        var started = DateTime.UtcNow;
        Check(await Sender(Settings(server.Port, false), 600).SendAsync(outgoing, CancellationToken.None) == EmailSendOutcome.TransientFailure, "応答なしは時間内に一時失敗");
        Check(DateTime.UtcNow - started < TimeSpan.FromSeconds(10), "タイムアウトで待ち続けない");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try { await Sender(Settings(server.Port, false)).SendAsync(outgoing, cancelled.Token); throw new Exception("呼び出し側の取消は伝播する"); } catch (OperationCanceledException) { checks++; }
    }
    int closedPort; await using (var gone = new FakeSmtpServer("accept")) closedPort = gone.Port;
    Check(await Sender(Settings(closedPort, false)).SendAsync(outgoing, CancellationToken.None) == EmailSendOutcome.TransientFailure, "接続拒否は一時失敗");
    await using (var server = new FakeSmtpServer("accept")) {
        var otherKey = Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(tempDir, "other-keys"))).CreateProtector(ConfiguredEmailSender.ProtectionPurpose);
        Check(await Sender(Settings(server.Port, true, otherKey.Protect(System.Text.Encoding.UTF8.GetBytes(secretPassword)))).SendAsync(outgoing, CancellationToken.None) == EmailSendOutcome.NotConfigured, "別の鍵で保護したパスワード（鍵の喪失）はNotConfigured");
        Check(await Sender(Settings(server.Port, true, protector.Protect([]))).SendAsync(outgoing, CancellationToken.None) == EmailSendOutcome.NotConfigured, "空のパスワードはNotConfigured");
        Check(server.Connections == 0, "設定不備では接続しない");
    }
    Check(!Settings(1, true).ToString().Contains(secretPassword) && !Settings(1, true).ToString().Contains("synthetic-user"), "設定の文字列表現に認証情報を出さない");
} finally { Directory.Delete(tempDir, true); }

// 送信器の動的化（DBの有効設定→NotConfigured。環境変数は読まない。MAIL-SETTINGS-WEB-DESIGN 10章②・REWORK-DESIGN 5.3）。
checks += await DatabaseMailChecks.RunAsync((ok, label) => { if (!ok) throw new Exception(label); });

Console.WriteLine($"メール送信基盤 {checks}検査: 成功（合成データのみ。loopbackの偽SMTPだけを使用し、実SMTP・実メールへ接続していない）");
