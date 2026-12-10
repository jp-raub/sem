using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using MailKit.Security;
using Microsoft.AspNetCore.Identity;
using MimeKit;
using Sem.Authentication.Mail;
using Sem.Web.Data;

// メール送信設定の管理画面（#/admin/mail。MAIL-SETTINGS-WEB-DESIGN 10章④）のブラウザー検査用。合成利用者（全体管理者2人・一般1人）と、loopbackだけで待ち受ける偽SMTP 3台、
// 合成の名前解決表（外部DNSへ出ない）だけを置く。テスト送信の差し込み口（MailProbeOverride）は internal で、この検査専用projectだけが登録する（製品ホストは登録しない）。
// 偽SMTP：A（587）＝受理、B（2525）＝受理、C（465）＝宛先拒否（550）。受け取ったメールの本文から検証リンクを取り出すだけで、秘密値は返さない。この型は検査専用projectにだけ置く。
internal sealed class MailSettingsFixture : IAsyncDisposable
{
    public const string AdminId = "ms-admin", PeerId = "ms-peer", PlainId = "ms-plain";
    public static bool Known(string id) => id is AdminId or PeerId or PlainId;
    public static string EmailOfId(string id) => id + "@example.invalid";

    public readonly FakeSmtpServer A = new("accept"), B = new("accept"), C = new("rcpt550");
    public readonly MailProbeOverride Probe;
    static readonly Dictionary<string, IPAddress[]> Names = new()
    {
        ["smtp-a.example.test"] = [IPAddress.Loopback], ["smtp-b.example.test"] = [IPAddress.Loopback], ["smtp-c.example.test"] = [IPAddress.Loopback],
        ["smtp-private.example.test"] = [IPAddress.Parse("10.0.0.5")]
    };

    public MailSettingsFixture()
    {
        Probe = new MailProbeOverride
        {
            AllowLoopback = true, Security = SecureSocketOptions.None,
            PortMap = p => p switch { 587 => A.Port, 2525 => B.Port, 465 => C.Port, _ => 1 },
            Resolve = (host, _) => Names.TryGetValue(host, out var a) ? Task.FromResult(a) : throw new SocketException((int)SocketError.HostNotFound)
        };
    }

    /// <summary>環境変数 SEM_MAIL_* で送信設定している配置の模擬（10章⑥）。合成値だけで、ファイル・実ホストは指さない。検査から切り替える。</summary>
    public volatile bool EnvironmentConfigured;
    public MailSettings? EnvironmentSettings() => EnvironmentConfigured ? new("env-smtp.example.invalid", 587, MailSecurity.StartTls, "env-sender@example.invalid", null, null) : null;

    public FakeSmtpServer? Server(string name) => name switch { "a" => A, "b" => B, "c" => C, _ => null };

    public static async Task Seed(UserManager<ApplicationUser> users)
    {
        async Task Create(string id, string name, bool admin)
        {
            var created = await users.CreateAsync(new ApplicationUser { Id = id, UserName = EmailOfId(id), Email = EmailOfId(id), EmailConfirmed = true, Enabled = true, IsAdmin = admin, DisplayName = name });
            if (!created.Succeeded) throw new InvalidOperationException("合成ユーザー作成失敗");
        }
        await Create(AdminId, "合成 管理者", true);
        await Create(PeerId, "合成 全体管理者B", true);
        await Create(PlainId, "合成 一般利用者", false);
    }

    /// <summary>最後に受け取ったメールの件数・宛先・検証リンク。リンクが無ければ null。</summary>
    public static object Last(FakeSmtpServer server)
    {
        string[] messages;
        lock (server.Messages) messages = server.Messages.ToArray();
        if (messages.Length == 0) return new { count = 0, link = (string?)null, to = (string?)null };
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(messages[^1]));
        var message = MimeMessage.Load(stream);
        var match = Regex.Match(message.TextBody ?? "", @"https://localhost:\d+/#/(?:admin/mail|account/setup)\?\S+");
        return new { count = messages.Length, link = match.Success ? match.Value : null, to = message.To.Mailboxes.FirstOrDefault()?.Address };
    }

    public async ValueTask DisposeAsync() { await A.DisposeAsync(); await B.DisposeAsync(); await C.DisposeAsync(); }
}
