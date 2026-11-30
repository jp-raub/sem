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
Check(ProductSettings.Load(n => Env(product, n))!.Mail is null, "メール設定なしの実配置はMail=null");
var withMail = new Dictionary<string, string>(product); foreach (var kv in mail) withMail[kv.Key] = kv.Value;
Check(ProductSettings.Load(n => Env(withMail, n))!.Mail?.Host == "smtp.example.invalid", "実配置でメール設定を読取");
var invalid = new Dictionary<string, string>(withMail) { ["SEM_MAIL_SMTP_PORT"] = "0" };
Rejected(n => Env(invalid, n), "不正メール設定は起動拒否");
var partialProduct = new Dictionary<string, string>(product) { ["SEM_MAIL_SMTP_HOST"] = "smtp.example.invalid" };
Rejected(n => Env(partialProduct, n), "一部だけのメール設定は起動拒否");
var demoMixed = new Dictionary<string, string> { ["SEM_MAIL_FROM"] = "noreply@example.invalid" };
Rejected(n => Env(demoMixed, n), "demoへメール設定を混在しない");
var demoExplicit = new Dictionary<string, string>(demoMixed) { ["SEM_APPLICATION_MODE"] = "demo" };
Rejected(n => Env(demoExplicit, n), "明示demoへメール設定を混在しない");
Check(ProductSettings.Load(_ => null) is null, "既定はdemo（メール設定なし）");

// 送信：未接続は常にNotConfigured。Acceptedを偽装しない。
await using (var provider = new ServiceCollection().AddSemMail(null).BuildServiceProvider()) {
    var sender = provider.GetRequiredService<ISemEmailSender>();
    var message = new OutgoingEmail(SemMessageId.For("check", "1"), "to@example.invalid", "件名", "本文");
    Check(await sender.SendAsync(message, CancellationToken.None) == EmailSendOutcome.NotConfigured, "設定なしはNotConfigured");
}
await using (var provider = new ServiceCollection().AddSemMail(full).BuildServiceProvider()) {
    var message = new OutgoingEmail(SemMessageId.For("check", "1"), "to@example.invalid", "件名", "本文");
    Check(await provider.GetRequiredService<ISemEmailSender>().SendAsync(message, CancellationToken.None) != EmailSendOutcome.Accepted, "SMTP未接続の間は成功を偽装しない");
}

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

Console.WriteLine($"メール送信基盤 {checks}検査: 成功（合成データのみ。実SMTP・実メールへ接続していない）");
