using Sem.Authentication.Mail;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 受信箱の通知のメールの文面（<c>NoticeDeliveries</c> のメール）。件名・本文の中身は受信箱の通知（サーバーが組み立てた文。メール・トークン・他の利用者の情報を含まない）をそのまま使う。
/// 固定の枠＋受信箱の件名・本文。メール文面の編集の「お知らせメール」（notice.user）で枠を直せる。宛先は送信時点の本人の確認済みアドレス（保存しない）。Message-ID は受信箱のメッセージIdから一定（再試行でも同じ）。
/// </summary>
public static class NoticeMailComposer
{
    public const string MessagePurpose = "sem-notice-mail";

    /// <param name="template">編集文面（メール文面の編集の「お知らせメール」）。省略（null）＝既定文面。展開できなければ既定文面→直書きの文面へ安全側に倒す（送信は止めない）。</param>
    public static OutgoingEmail Compose(string messageId, string to, string title, string body, MailTemplateOverride? template = null, MailTemplateCommon? common = null)
    {
        var (id, values) = MailTemplateValues.ForNotice(title, body);
        var (subject, text) = MailTemplateComposition.Build(id, values, template, () => { var l = ComposeLegacy(messageId, to, title, body, common?.ServiceName ?? ServiceName.Default); return (l.Subject, l.TextBody); }, common);
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, messageId), to, subject, text);
    }

    /// <summary>直書きの文面（レンダラーが使えないときの退避先、および既定文面の同一出力を確かめる検査の基準）。</summary>
    public static OutgoingEmail ComposeLegacy(string messageId, string to, string title, string body, string service = ServiceName.Default)
    {
        var text = service + " です。\n\n" + title + "\n\n" + body +
            "\n\n詳しくは " + service + " のメッセージ（受信箱）で確認できます。\nこの通知のメールは、マイアカウントの通知設定でいつでもオフにできます。\nこのメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n";
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, messageId), to, "【" + service + "】" + title, text);
    }
}
