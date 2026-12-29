using Sem.Authentication.Mail;
using Sem.Web.Runtime.PushDelivery;
namespace Sem.Web.Runtime;

public static partial class AdminApprovalLink
{
    /// <summary>
    /// 署名つきのメールへリンクを添える。署名はすべてのメールの最後に付くため、リンク（または固定の案内）の行は署名の直前に入れる（署名の追加でリンクが署名の後ろへ回ったり消えたりしない）。
    /// 署名が空、または本文の末尾が署名でないときは、従来どおり末尾へ添える。
    /// </summary>
    public static OutgoingEmail Append(OutgoingEmail email, string? origin, string? reference, MailTemplateCommon? common)
    {
        var signature = common?.SignatureBlock ?? "";
        if (signature.Length == 0 || !email.TextBody.EndsWith(signature, StringComparison.Ordinal)) return Append(email, origin, reference);
        var withLink = Append(new OutgoingEmail(email.MessageId, email.Recipient, email.Subject, email.TextBody[..^signature.Length]), origin, reference);
        return new OutgoingEmail(email.MessageId, email.Recipient, email.Subject, withLink.TextBody + signature);
    }
}
