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

// 設定：未指定はnull、完全指定は読み取り、既定値はStartTls/587。
Check(MailSettings.Load(_ => null) is null, "設定なしは送信しない（null）");
var full = MailSettings.Load(n => Env(mail, n))!;
Check(full.Host == "smtp.example.invalid" && full.Port == 465 && full.Security == MailSecurity.SslOnConnect && full.Username == "sender-secret-user", "完全指定の読取");
var minimal = MailSettings.Load(n => n switch { "SEM_MAIL_SMTP_HOST" => "smtp.example.invalid", "SEM_MAIL_FROM" => "noreply@example.invalid", _ => null })!;
Check(minimal.Port == 587 && minimal.Security == MailSecurity.StartTls && minimal.Username is null && minimal.PasswordFile is null, "既定値と認証なし");
Check(!full.ToString().Contains("example.invalid") && !full.ToString().Contains("secret"), "設定のToStringに値を出さない");

// 設定：一部欠落・不正値は拒否し、例外へ値を含めない。
foreach (var name in new[] { "SEM_MAIL_SMTP_HOST", "SEM_MAIL_FROM", "SEM_MAIL_SMTP_USERNAME", "SEM_MAIL_SMTP_PASSWORD_FILE" }) {
    var partial = new Dictionary<string, string>(mail); partial.Remove(name);
    try { MailSettings.Load(n => Env(partial, n)); throw new Exception("欠落を拒否:" + name); } catch (ArgumentException e) { Check(string.IsNullOrEmpty(e.Message) || !e.Message.Contains("example"), "欠落拒否:" + name); }
}
foreach (var (key, value) in new[] { ("SEM_MAIL_SMTP_PORT", "0"), ("SEM_MAIL_SMTP_PORT", "65536"), ("SEM_MAIL_SMTP_PORT", "25x"), ("SEM_MAIL_SMTP_PORT", "-1"),
    ("SEM_MAIL_SMTP_SECURITY", "None"), ("SEM_MAIL_SMTP_SECURITY", "starttls"), ("SEM_MAIL_FROM", "A <a@example.invalid>"), ("SEM_MAIL_FROM", "not-address"),
    ("SEM_MAIL_SMTP_HOST", "bad host"), ("SEM_MAIL_SMTP_PASSWORD_FILE", "relative/secret"), ("SEM_MAIL_SMTP_USERNAME", "u\nx") }) {
    var bad = new Dictionary<string, string>(mail) { [key] = value };
    Throws<ArgumentException>(() => MailSettings.Load(n => Env(bad, n)), $"不正値拒否:{key}={value}");
}

// 製品配置：demoへ混在させない／authenticatedで読み取る／不正は固定コードで拒否する。
var product = new Dictionary<string, string> {
    ["SEM_APPLICATION_MODE"] = "authenticated", ["SEM_AUTH_ORIGIN"] = "https://localhost:19876", ["SEM_AUTH_DATABASE"] = "/srv/sem/data/sem.sqlite",
    ["SEM_AUTH_KEYS_DIRECTORY"] = "/srv/sem/keys", ["SEM_AUTH_BACKUP_DIRECTORY"] = "/srv/sem-backup",
};
Check(ProductSettings.Load(n => Env(product, n))!.Mail is null && !ProductSettings.Load(n => Env(product, n))!.MailEnvironmentPresent, "メール設定なしの実配置はMail=null・環境変数なし");
var withMail = new Dictionary<string, string>(product); foreach (var kv in mail) withMail[kv.Key] = kv.Value;
// 環境変数 SEM_MAIL_* は読まない（Q45=A）：値が正しくても、不正でも、一部だけでも、起動は止まらず、設定は取り込まれず、有無だけが分かる。
foreach (var (name, map) in new (string, Dictionary<string, string>)[] {
    ("完全指定", withMail),
    ("不正値", new(withMail) { ["SEM_MAIL_SMTP_PORT"] = "0" }),
    ("一部だけ", new(product) { ["SEM_MAIL_SMTP_HOST"] = "smtp.example.invalid" }),
    ("存在しないパスワードファイル", new(withMail) { ["SEM_MAIL_SMTP_PASSWORD_FILE"] = "/nonexistent/sem-mail-secret" }) }) {
    var loaded = ProductSettings.Load(n => Env(map, n))!;
    Check(loaded.Mail is null && loaded.MailEnvironmentPresent && loaded.Database == "/srv/sem/data/sem.sqlite", $"環境変数のメール設定は読まず、有無だけを控える（{name}）");
}
var demoMixed = new Dictionary<string, string> { ["SEM_MAIL_FROM"] = "noreply@example.invalid" };
Rejected(n => Env(demoMixed, n), "demoへメール設定を混在しない");
var demoExplicit = new Dictionary<string, string>(demoMixed) { ["SEM_APPLICATION_MODE"] = "demo" };
Rejected(n => Env(demoExplicit, n), "明示demoへメール設定を混在しない");
Check(ProductSettings.Load(_ => null) is null, "既定はdemo（メール設定なし）");

// 送信：未接続は常にNotConfigured。Acceptedを偽装しない。
await using (var provider = new ServiceCollection().AddSemMail(null).BuildServiceProvider()) {
    var sender = provider.GetRequiredService<ISemEmailSender>();
    Check(!SemMail.IsAvailable(sender) && !SemMail.IsAvailable(null) && !SemMail.IsAvailable(new DisabledEmailSender()), "設定なしは使えない判定（DisabledEmailSender と同じ）");
    var message = new OutgoingEmail(SemMessageId.For("check", "1"), "to@example.invalid", "件名", "本文");
    Check(await sender.SendAsync(message, CancellationToken.None) == EmailSendOutcome.NotConfigured, "設定なしはNotConfigured");
}
// 設定ありでもパスワードファイルが読めなければ、接続せずNotConfiguredを返す。
await using (var provider = new ServiceCollection().AddSemMail(full).BuildServiceProvider()) {
    var message = new OutgoingEmail(SemMessageId.For("check", "1"), "to@example.invalid", "件名", "本文");
    Check(provider.GetRequiredService<ISemEmailSender>() is ConfiguredEmailSender { IsConfigured: true } && SemMail.IsAvailable(provider.GetRequiredService<ISemEmailSender>()), "設定ありは使える送信器（DBの有効設定が無い間は環境変数のSMTP送信器で送る）");
    Check(await provider.GetRequiredService<ISemEmailSender>().SendAsync(message, CancellationToken.None) == EmailSendOutcome.NotConfigured, "パスワードファイルが読めなければNotConfigured（接続しない）");
}
Check((await new ServiceCollection().AddSemMail(null).BuildServiceProvider().GetRequiredService<ISemEmailSender>().SendAsync(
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
    var passwordFile = Path.Combine(tempDir, "smtp-password");
    File.WriteAllText(passwordFile, secretPassword + "\n");
    MailSettings Settings(int port, bool auth) => new("127.0.0.1", port, MailSecurity.StartTls, "noreply@example.invalid", auth ? "synthetic-user" : null, auth ? passwordFile : null);
    SmtpEmailSender Sender(MailSettings s, int timeoutMs = 5000) => new(s, MailKit.Security.SecureSocketOptions.None, TimeSpan.FromMilliseconds(timeoutMs));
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
        Check(server.AuthUser == "synthetic-user" && server.AuthPassword == secretPassword, "パスワードファイルの値（末尾改行除く）で認証");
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
        var missing = Settings(server.Port, true) with { PasswordFile = Path.Combine(tempDir, "no-such-file") };
        Check(await Sender(missing).SendAsync(outgoing, CancellationToken.None) == EmailSendOutcome.NotConfigured, "パスワードファイルなしはNotConfigured");
        File.WriteAllText(Path.Combine(tempDir, "empty"), "\n");
        Check(await Sender(missing with { PasswordFile = Path.Combine(tempDir, "empty") }).SendAsync(outgoing, CancellationToken.None) == EmailSendOutcome.NotConfigured, "空のパスワードファイルはNotConfigured");
        Check(server.Connections == 0, "設定不備では接続しない");
    }
    Check(!Settings(1, true).ToString().Contains(secretPassword) && !Settings(1, true).ToString().Contains("synthetic-user"), "設定の文字列表現に認証情報を出さない");
} finally { Directory.Delete(tempDir, true); }

// 送信器の動的化（DBの有効設定→環境変数→NotConfigured。MAIL-SETTINGS-WEB-DESIGN 10章②）。
checks += await DatabaseMailChecks.RunAsync((ok, label) => { if (!ok) throw new Exception(label); });

Console.WriteLine($"メール送信基盤 {checks}検査: 成功（合成データのみ。loopbackの偽SMTPだけを使用し、実SMTP・実メールへ接続していない）");
