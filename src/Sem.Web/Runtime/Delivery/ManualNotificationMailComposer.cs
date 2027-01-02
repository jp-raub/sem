using System.Text;
using Sem.Authentication.Mail;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 任意通知のメール（T58 PR-3・設計書5章。Q43=A）の文面。固定文＋イベント名＋管理者が書いた件名・本文（text/plain だけ。リンクへ変換しない）。
/// <b>操作者・他の利用者の名前・メール・宛先の人数・内部ID・URL（SEMのアドレス）・強制の理由は含めない。</b>宛先は送信時点の本人の確認済みアドレス（呼び出し側が渡す。保存しない）。Message-ID は配信行のIdから一定（再試行でも同じ）。
/// 強制送付でもメールは本人が受け取りを有効にした人にだけ送る（強制のメールは T59）ので、強制の注記は無い。件名に制御文字があれば <see cref="ArgumentException"/>（呼び出し側が Failed＝Payload にする）。
/// </summary>
public static class ManualNotificationMailComposer
{
    public const string MessagePurpose = "sem-manual-notification-mail";

    public static OutgoingEmail Compose(string recipientId, string to, string eventTitle, string subject, string body, string service = ServiceName.Default)
    {
        var title = EventRollbackNotice.CleanTitle(eventTitle);
        var text = new StringBuilder();
        text.Append(service).Append(" です。\n\n")
            .Append("次のイベントの管理者から、お知らせが届きました。\n\n")
            .Append("イベント：").Append(title).Append('\n')
            .Append("件名：").Append(subject).Append("\n\n")
            .Append(body.Replace("\r\n", "\n", StringComparison.Ordinal)).Append("\n\n")
            .Append("同じお知らせは、").Append(service).Append(" のメッセージ（受信箱）でも確認できます。\n");
        text.Append("このメールは、").Append(service).Append(" の通知設定で「管理者からのお知らせをメールでも受け取る」にしているため送っています。設定はいつでも変えられます。\n");
        text.Append("\nこのメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n");
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, recipientId), to, "【" + service + "】" + subject, text.ToString());
    }
}
