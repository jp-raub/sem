using System.Security.Cryptography;
using System.Text;
namespace Sem.Authentication.Mail;

// 送信結果。Acceptedは「送信側サーバーが受理した」だけを意味し、受信・閲覧・exactly-onceを保証しない。
public enum EmailSendOutcome { Accepted, NotConfigured, TransientFailure, PermanentFailure }

// 宛先・件名・本文を含むため、ToStringでは内容を出さない（ログ・例外への混入防止）。
public sealed class OutgoingEmail
{
    public string MessageId { get; }
    public string Recipient { get; }
    public string Subject { get; }
    public string TextBody { get; }
    public OutgoingEmail(string messageId, string recipient, string subject, string textBody)
    {
        MessageId = Header(messageId);
        Recipient = Header(recipient);
        Subject = Header(subject);
        TextBody = textBody ?? throw new ArgumentNullException(nameof(textBody));
    }
    // ヘッダーへ入る値の改行・NULを拒否してヘッダー注入を防ぐ。値は例外へ含めない。
    static string Header(string value) =>
        string.IsNullOrWhiteSpace(value) || value.Any(c => c is '\r' or '\n' or '\0') ? throw new ArgumentException("Invalid header value.") : value;
    public override string ToString() => "OutgoingEmail(redacted)";
}

public interface ISemEmailSender
{
    // 業務側へ例外を投げず、結果で返す。配送失敗で業務確定を取り消さない。
    Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken cancellationToken);
}

public static class SemMessageId
{
    // 用途と安定IDから決まるMessage-ID。再試行でも同一になり、受信側での重複判別に使える。
    public static string For(string purpose, string stableId)
    {
        if (string.IsNullOrWhiteSpace(purpose) || string.IsNullOrWhiteSpace(stableId)) throw new ArgumentException("Invalid message id source.");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(purpose + ":" + stableId))).ToLowerInvariant();
        return $"<{hash[..32]}@mail.sem.invalid>";
    }
}

// 送信設定が無い、または未接続のとき。常にNotConfiguredを返し、成功を偽装しない。
public sealed class DisabledEmailSender : ISemEmailSender
{
    public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken cancellationToken) =>
        Task.FromResult(EmailSendOutcome.NotConfigured);
}
