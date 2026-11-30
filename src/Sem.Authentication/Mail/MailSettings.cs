using System.Globalization;
using System.Net.Mail;
namespace Sem.Authentication.Mail;

public enum MailSecurity { StartTls, SslOnConnect }

// SMTP配置値。値は診断・ログ・例外へ出さない。パスワードは値ではなく絶対パスのファイルで受け取る。
public sealed record MailSettings(string Host, int Port, MailSecurity Security, string From, string? Username, string? PasswordFile)
{
    public static readonly string[] Keys =
        ["SEM_MAIL_SMTP_HOST", "SEM_MAIL_SMTP_PORT", "SEM_MAIL_SMTP_SECURITY", "SEM_MAIL_SMTP_USERNAME", "SEM_MAIL_SMTP_PASSWORD_FILE", "SEM_MAIL_FROM"];

    public override string ToString() => "MailSettings(redacted)";

    public static bool AnyPresent(Func<string, string?> env) => Keys.Any(k => env(k) is not null);

    // 設定が1つも無ければnull（送信しない）。一部だけ・不正な値はArgumentException（値は含めない）。
    public static MailSettings? Load(Func<string, string?> env)
    {
        if (!AnyPresent(env)) return null;
        string Required(string name) => env(name) is { Length: > 0 } v && !v.Any(char.IsControl) ? v : throw new ArgumentException();
        var host = Required("SEM_MAIL_SMTP_HOST");
        if (host.Length > 253 || Uri.CheckHostName(host) == UriHostNameType.Unknown) throw new ArgumentException();
        var port = 587;
        if (env("SEM_MAIL_SMTP_PORT") is not null &&
            (!int.TryParse(Required("SEM_MAIL_SMTP_PORT"), NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)) throw new ArgumentException();
        var security = MailSecurity.StartTls;
        if (env("SEM_MAIL_SMTP_SECURITY") is not null)
            security = Required("SEM_MAIL_SMTP_SECURITY") switch { "StartTls" => MailSecurity.StartTls, "SslOnConnect" => MailSecurity.SslOnConnect, _ => throw new ArgumentException() };
        var from = Required("SEM_MAIL_FROM");
        if (!MailAddress.TryCreate(from, out var address) || address.Address != from) throw new ArgumentException();
        // 認証は「ユーザー名とパスワードファイルの両方」または「どちらも無し」。
        var userPresent = env("SEM_MAIL_SMTP_USERNAME") is not null;
        var passwordPresent = env("SEM_MAIL_SMTP_PASSWORD_FILE") is not null;
        if (userPresent != passwordPresent) throw new ArgumentException();
        string? user = null, passwordFile = null;
        if (userPresent) {
            user = Required("SEM_MAIL_SMTP_USERNAME");
            if (user.Length > 256) throw new ArgumentException();
            passwordFile = Required("SEM_MAIL_SMTP_PASSWORD_FILE");
            if (!Path.IsPathFullyQualified(passwordFile)) throw new ArgumentException();
        }
        return new(host, port, security, from, user, passwordFile);
    }
}
