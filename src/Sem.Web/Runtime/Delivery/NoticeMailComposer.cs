using Sem.Authentication.Mail;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 受信箱の通知のメールの文面（<c>NoticeDeliveries</c> のメール）。件名・本文の中身は受信箱の通知（サーバーが組み立てた文。メール・トークン・他の利用者の情報を含まない）をそのまま使う。
/// 固定の枠だけの文面で、メール文面の編集機能の対象ではない（種類ごとの編集は後続）。宛先は送信時点の本人の確認済みアドレス（保存しない）。Message-ID は受信箱のメッセージIdから一定（再試行でも同じ）。
/// </summary>
public static class NoticeMailComposer
{
    public const string MessagePurpose = "sem-notice-mail";

    public static OutgoingEmail Compose(string messageId, string to, string title, string body)
    {
        var text = "SEM（Session Event Manager）です。\n\n" + title + "\n\n" + body +
            "\n\n詳しくは SEM のメッセージ（受信箱）で確認できます。\nこの通知のメールは、マイアカウントの通知設定でいつでもオフにできます。\nこのメールに心当たりがない場合は、破棄してください。\n";
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, messageId), to, "【SEM】" + title, text);
    }
}
