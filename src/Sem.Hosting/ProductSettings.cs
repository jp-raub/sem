using Sem.Authentication;
namespace Sem.Hosting;

// 既定は独立した画面デモ。実認証は全配置値を明示した場合だけ起動する。
public sealed record ProductSettings(string Database, string BackupDirectory, AuthenticationSettings Authentication, bool MailEnvironmentPresent = false)
{
    public static ProductSettings? Load(Func<string, string?> env)
    {
        var mode = env("SEM_APPLICATION_MODE");
        string[] names = ["SEM_AUTH_ORIGIN", "SEM_AUTH_DATABASE", "SEM_AUTH_KEYS_DIRECTORY", "SEM_AUTH_BACKUP_DIRECTORY", "SEM_AUTH_TRUSTED_PROXIES", BackupSettings.VariableName];
        if (mode is null or "demo") {
            if (names.Any(n => env(n) is not null) || MailEnvironment.AnyPresent(env)) throw new InvalidOperationException("SEM_PRODUCT_MIXED_CONFIGURATION");
            return null;
        }
        if (mode != "authenticated") throw new InvalidOperationException("SEM_PRODUCT_INVALID_MODE");
        try {
            string Required(string name) => env(name) is { Length: > 0 } value ? value : throw new ArgumentException();
            string Absolute(string name) {
                var value = Required(name);
                if (!Path.IsPathFullyQualified(value) || value.Any(char.IsControl)) throw new ArgumentException();
                return Path.GetFullPath(value);
            }
            var db = Absolute("SEM_AUTH_DATABASE");
            var backup = Absolute("SEM_AUTH_BACKUP_DIRECTORY");
            var keys = Absolute("SEM_AUTH_KEYS_DIRECTORY");
            var (proxies, networks) = env("SEM_AUTH_TRUSTED_PROXIES") is { Length: > 0 } raw
                ? TrustedProxyList.Parse(raw) : ([], []);
            var auth = new AuthenticationSettings(Required("SEM_AUTH_ORIGIN"), keys, proxies, networks);
            var data = Path.GetDirectoryName(db)!;
            bool Within(string a, string b) => a == b || a.StartsWith(b.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            if (data == Path.GetPathRoot(data) || keys == Path.GetPathRoot(keys) || backup == Path.GetPathRoot(backup) ||
                Within(backup, data) || Within(data, backup) || Within(backup, keys) || Within(keys, backup) || Within(db, keys)) throw new ArgumentException();
            // SEM_MAIL_* は読まない（値も検査しない）。有無だけを控え、起動時に固定語 SEM_MAIL_ENV_RETIRED を1行出す（送信はDBの有効設定だけ。MAIL-SETTINGS-REWORK-DESIGN 5.3）。
            return new(db, backup, auth, MailEnvironment.AnyPresent(env));
        } catch (Exception e) when (e is ArgumentException or FormatException or NotSupportedException or OverflowException) {
            throw new InvalidOperationException("SEM_PRODUCT_INVALID_CONFIGURATION");
        }
    }
}

/// <summary>配置に残りうる旧メール設定の環境変数名。<b>名前の有無だけ</b>を見る（値は読まない・検査しない。T31）。</summary>
public static class MailEnvironment
{
    public static readonly string[] Keys =
        ["SEM_MAIL_SMTP_HOST", "SEM_MAIL_SMTP_PORT", "SEM_MAIL_SMTP_SECURITY", "SEM_MAIL_SMTP_USERNAME", "SEM_MAIL_SMTP_PASSWORD_FILE", "SEM_MAIL_FROM"];

    public static bool AnyPresent(Func<string, string?> env) => Keys.Any(k => env(k) is not null);
}
