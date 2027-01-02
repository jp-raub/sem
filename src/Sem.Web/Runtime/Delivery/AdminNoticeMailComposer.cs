using Sem.Authentication.Mail;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 管理者向け通知（承認の依頼など）のメールの文面。件名・本文の中身は受信箱の通知（サーバーの固定文。利用者の入力・メール・トークンを含まない）をそのまま使う。
/// 編集文面（メール文面の編集機能の「管理者向け通知」）があれば展開し、展開できなければ既定文面→直書きの文面へ安全側に倒す（送信は止めない）。URL・他の利用者の名前・メール・内部IDは含めない。
/// 宛先は送信時点の本人の確認済みアドレス（呼び出し側が渡す。保存しない）。Message-ID は受信箱のメッセージIdから一定（再試行でも同じ）。
/// </summary>
public static class AdminNoticeMailComposer
{
    public const string MessagePurpose = "sem-admin-notice-mail";

    public static OutgoingEmail Compose(string messageId, string to, string title, string body, MailTemplateOverride? template = null, MailTemplateCommon? common = null)
    {
        var (id, values) = MailTemplateValues.ForAdminNotice(title, body);
        var (subject, text) = MailTemplateComposition.Build(id, values, template, () => { var l = ComposeLegacy(messageId, to, title, body, common?.ServiceName ?? ServiceName.Default); return (l.Subject, l.TextBody); }, common);
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, messageId), to, subject, text);
    }

    /// <summary>直書きの文面（レンダラーが使えないときの退避先、および既定文面の同一出力を確かめる検査の基準）。</summary>
    public static OutgoingEmail ComposeLegacy(string messageId, string to, string title, string body, string service = ServiceName.Default)
    {
        var text = service + " です。\n\n管理者向けのお知らせです。\n\n" + title + "\n" + body +
            "\n\n詳しくは " + service + " のメッセージ（受信箱）で確認できます。\nこの通知のメールは、サービス管理の「管理者向け通知の設定」でいつでもオフにできます。\nこのメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n";
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, messageId), to, "【" + service + "】" + title, text);
    }
}
