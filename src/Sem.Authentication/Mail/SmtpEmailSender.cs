using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.DataProtection;
using MimeKit;
namespace Sem.Authentication.Mail;

// MailKitによるSMTP送信。ログ・例外へ宛先・件名・本文・認証情報・ホストを出さず、結果コードだけを返す。
// 証明書は既定の検証を使う（検証コールバックで緩めない）。平文接続は内部のテスト用経路だけで、環境変数・DBの設定からは指定できない。
public sealed class SmtpEmailSender : ISemEmailSender
{
    readonly string host;
    readonly int port;
    readonly Func<MailboxAddress> from;
    readonly string? username;
    // 認証あり設定のパスワードの取り出し。null を返したら送れない設定（NotConfigured。接続しない）。
    readonly Func<CancellationToken, Task<string?>>? password;
    readonly SecureSocketOptions security;
    readonly TimeSpan timeout;
    // 接続先アドレスの検査付き接続（SSRF対策。DBの有効改訂の製品経路だけ。MailEndpointGuard）。null はホスト名のまま MailKit が接続する。
    readonly Func<string, int, CancellationToken, Task<Socket>>? connect;

    public SmtpEmailSender(MailSettings settings) : this(settings, Options(settings.Security), TimeSpan.FromSeconds(15)) { }

    // 環境変数の設定（現行どおり）：差出人はアドレスだけ、パスワードは送信のたびにファイルから読む。
    internal SmtpEmailSender(MailSettings settings, SecureSocketOptions security, TimeSpan timeout)
        : this(settings.Host, settings.Port, () => MailboxAddress.Parse(settings.From), settings.Username,
            settings.PasswordFile is null ? null : ct => ReadPasswordFileAsync(settings.PasswordFile, ct), security, timeout) { }

    // DBの有効改訂（ConfiguredEmailSender が検査済みの値だけを渡す）：差出人名は MailboxAddress(name, address) で符号化し（文字列連結でヘッダーを作らない）、
    // パスワードは Data Protection で保護済みのバイト列を送信のたびに復号する（平文を保持・保存しない）。port は検査用の差し替えだけ。
    // connect は製品の経路で MailEndpointGuard（名前解決後の全アドレスを検査し、検査したIPへ接続）を渡す。検査用の差し替え（平文の偽SMTP）では null。
    internal SmtpEmailSender(StoredMailTarget target, IDataProtector? protector, SecureSocketOptions security, TimeSpan timeout, int? port = null,
        Func<string, int, CancellationToken, Task<Socket>>? connect = null)
        : this(target.Host, port ?? target.Port, () => new MailboxAddress(target.FromDisplayName, target.FromAddress), target.Username,
            target.ProtectedPassword is null ? null : _ => Task.FromResult(Unprotect(protector, target.ProtectedPassword)), security, timeout, connect) { }

    SmtpEmailSender(string host, int port, Func<MailboxAddress> from, string? username, Func<CancellationToken, Task<string?>>? password, SecureSocketOptions security, TimeSpan timeout,
        Func<string, int, CancellationToken, Task<Socket>>? connect = null)
    {
        this.connect = connect;
        this.host = host;
        this.port = port;
        this.from = from;
        this.username = username;
        this.password = password;
        this.security = security;
        this.timeout = timeout;
    }

    internal static SecureSocketOptions Options(MailSecurity security) =>
        security == MailSecurity.SslOnConnect ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;

    // 設定済みなのに読めない・空の場合は、送れない設定として扱う（送信を試みない）。
    static async Task<string?> ReadPasswordFileAsync(string path, CancellationToken ct)
    {
        string value;
        try { value = (await File.ReadAllTextAsync(path, ct)).TrimEnd('\r', '\n'); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        return value.Length == 0 ? null : value;
    }

    // 鍵の喪失・改ざん・目的違いは復号できず、送れない設定として扱う（成功扱いにしない。例外本文は出さない）。
    static string? Unprotect(IDataProtector? protector, byte[] protectedPassword)
    {
        if (protector is null) return null;
        byte[] plain;
        try { plain = protector.Unprotect(protectedPassword); }
        catch (CryptographicException) { return null; }
        try {
            var value = new UTF8Encoding(false, true).GetString(plain);
            return value.Length == 0 || value.Any(char.IsControl) ? null : value;
        } catch (DecoderFallbackException) { return null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public async Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken cancellationToken)
    {
        string? secret = null;
        if (password is not null) {
            secret = await password(cancellationToken);
            if (secret is null) return EmailSendOutcome.NotConfigured;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try {
            var message = new MimeMessage();
            message.From.Add(from());
            message.To.Add(MailboxAddress.Parse(mail.Recipient));
            message.Subject = mail.Subject;
            message.MessageId = mail.MessageId.Trim('<', '>');
            message.Body = new TextPart("plain") { Text = mail.TextBody };
            using var client = new SmtpClient { Timeout = (int)timeout.TotalMilliseconds };
            if (connect is null) await client.ConnectAsync(host, port, security, deadline.Token);
            else {
                // 検査したIPへ接続し、SNIと証明書検証はホスト名のまま。接続済みソケットは MailKit が引き取る（失敗時はここで閉じる）。
                var socket = await connect(host, port, deadline.Token);
                try { await client.ConnectAsync(socket, host, port, security, deadline.Token); }
                catch { socket.Dispose(); throw; }
            }
            if (username is not null) await client.AuthenticateAsync(username, secret!, deadline.Token);
            await client.SendAsync(message, deadline.Token);
            await client.DisconnectAsync(true, CancellationToken.None);
            return EmailSendOutcome.Accepted;
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        } catch (OperationCanceledException) {
            return EmailSendOutcome.TransientFailure; // タイムアウト
        } catch (Exception e) {
            return Classify(e);
        }
    }

    // 4xxと通信断は再試行可能、5xxと認証・宛先不正は再試行しても変わらない。判定不能は再試行可能側へ倒す。
    static EmailSendOutcome Classify(Exception e) => e switch {
        AuthenticationException => EmailSendOutcome.PermanentFailure,
        SmtpCommandException c => (int)c.StatusCode >= 500 ? EmailSendOutcome.PermanentFailure : EmailSendOutcome.TransientFailure,
        FormatException => EmailSendOutcome.PermanentFailure,
        SslHandshakeException => EmailSendOutcome.PermanentFailure,
        SmtpProtocolException or ServiceNotConnectedException or ServiceNotAuthenticatedException or IOException or SocketException or TimeoutException => EmailSendOutcome.TransientFailure,
        _ => EmailSendOutcome.TransientFailure,
    };
}
