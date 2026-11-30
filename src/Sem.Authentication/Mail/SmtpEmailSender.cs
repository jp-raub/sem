using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
namespace Sem.Authentication.Mail;

// MailKitによるSMTP送信。ログ・例外へ宛先・件名・本文・認証情報・ホストを出さず、結果コードだけを返す。
// 証明書は既定の検証を使う（検証コールバックで緩めない）。平文接続は内部のテスト用経路だけで、環境変数からは指定できない。
public sealed class SmtpEmailSender : ISemEmailSender
{
    readonly MailSettings settings;
    readonly SecureSocketOptions security;
    readonly TimeSpan timeout;

    public SmtpEmailSender(MailSettings settings) : this(settings, settings.Security == MailSecurity.SslOnConnect ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, TimeSpan.FromSeconds(15)) { }

    internal SmtpEmailSender(MailSettings settings, SecureSocketOptions security, TimeSpan timeout)
    {
        this.settings = settings;
        this.security = security;
        this.timeout = timeout;
    }

    public async Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken cancellationToken)
    {
        string? password = null;
        if (settings.PasswordFile is not null) {
            // 設定済みなのに読めない・空の場合は、送れない設定として扱う（送信を試みない）。
            try { password = (await File.ReadAllTextAsync(settings.PasswordFile, cancellationToken)).TrimEnd('\r', '\n'); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return EmailSendOutcome.NotConfigured; }
            if (password.Length == 0) return EmailSendOutcome.NotConfigured;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try {
            var message = new MimeMessage();
            message.From.Add(MailboxAddress.Parse(settings.From));
            message.To.Add(MailboxAddress.Parse(mail.Recipient));
            message.Subject = mail.Subject;
            message.MessageId = mail.MessageId.Trim('<', '>');
            message.Body = new TextPart("plain") { Text = mail.TextBody };
            using var client = new SmtpClient { Timeout = (int)timeout.TotalMilliseconds };
            await client.ConnectAsync(settings.Host, settings.Port, security, deadline.Token);
            if (settings.Username is not null) await client.AuthenticateAsync(settings.Username, password!, deadline.Token);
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
