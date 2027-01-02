using System.Text;
using Sem.Authentication.Mail;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// ロールバック後の参加登録変更の知らせのメール（T57 PR⑤）の文面。固定の日本語＋イベント名＋変更日時（日本時間）＋オプトアウトを無視して送っている旨だけ（全員同じ）。
/// <b>理由・操作者名・他の利用者の氏名・メール・内部ID・URL・秘密値は含めない。</b>宛先は送信時点の本人の確認済みアドレス（呼び出し側が渡す。保存しない）。Message-ID は配信行のIdから一定（再試行でも同じ）。
/// </summary>
public static class EventRollbackMailComposer
{
    public const string MessagePurpose = "sem-event-rollback-mail";

    public static OutgoingEmail Compose(string deliveryId, string to, string eventTitle, long changedAt, string service = ServiceName.Default)
    {
        var title = EventRollbackNotice.CleanTitle(eventTitle);
        var body = new StringBuilder();
        body.Append(service).Append(" です。\n\n")
            .Append("次のイベントの参加登録が、管理者の操作によって変更されました。\n\n")
            .Append("イベント：").Append(title).Append('\n')
            .Append("変更日時：").Append(EventRollbackNotice.Jst(changedAt)).Append('\n')
            .Append("\nご自身の現在の参加登録は、").Append(service).Append(" のイベントのページで確認できます。\n\n")
            .Append(EventRollbackNotice.OptOutNotice).Append('\n')
            .Append("\nこのメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n");
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, deliveryId), to, "【" + service + "】参加登録が変更されました：" + title, body.ToString());
    }
}
