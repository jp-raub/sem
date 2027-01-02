using System.Globalization;
using System.Text;
using Sem.Authentication.Mail;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 開催・準備・開始のメール（T64-2）の文面。固定の日本語＋イベント名＋（準備・開始は）曲またはパートの名前＋日時（日本時間）だけ。
/// 他の利用者の氏名・メール、URL、内部ID、秘密値は含めない。宛先は送信時点の本人の確認済みアドレス（呼び出し側が渡す）。Message-ID は配信行のIdから一定（再試行でも同じ）。
/// 通知の受け取り（メール・Push）は SEM の通知設定で変えられる旨を案内する（購読解除のURLは付けない）。
/// </summary>
public static class EventMailComposer
{
    public const string MessagePurpose = "sem-event-mail";

    /// <param name="partTitle">準備・開始の対象の名前（曲名など）。開催では使わない。</param>
    /// <param name="at">開催＝開場（開催）日時、準備＝その曲の開始予定、開始＝実際の開始。</param>
    /// <param name="template">省略（null）＝既定文面。渡された編集文面はレンダラー（T30）で展開し、展開できなければ既定文面→現行の直書き文面へ安全側に倒す（送信は止めない）。</param>
    public static OutgoingEmail Compose(string deliveryId, string kind, string to, string eventTitle, string? partTitle, DateTimeOffset at, MailTemplateOverride? template = null, MailTemplateCommon? common = null)
    {
        var (id, values) = MailTemplateValues.ForEvent(kind, eventTitle, partTitle, at); // 未知の種別は ArgumentException（現行どおり）
        var (subject, body) = MailTemplateComposition.Build(id, values, template, () => { var l = ComposeLegacy(deliveryId, kind, to, eventTitle, partTitle, at, common?.ServiceName ?? ServiceName.Default); return (l.Subject, l.TextBody); }, common);
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, deliveryId), to, subject, body);
    }

    /// <summary>現行の直書き文面（レンダラーが使えないときの退避先、および既定文面の同一出力を確かめる検査の基準）。</summary>
    public static OutgoingEmail ComposeLegacy(string deliveryId, string kind, string to, string eventTitle, string? partTitle, DateTimeOffset at, string service = ServiceName.Default)
    {
        var title = BusinessMailOutbox.Clean(eventTitle);
        var part = AuditDetailText.Name(partTitle, "（名称なし）");
        var when = Jst(at);
        var (subject, lead, atLabel) = kind switch
        {
            NotificationScheduler.Opening => ($"【{service}】まもなく開催です：{title}", "次のイベントの開催が近づいています。", "開催日時："),
            NotificationScheduler.Preparation => ($"【{service}】演奏の準備をお願いします：{title}", "あなたが演奏登録している曲の準備の時間が近づいています。", "開始予定："),
            StartNotificationScheduler.Kind => ($"【{service}】演奏が始まりました：{title}", "あなたが通知を希望した曲・パートが始まりました。", "開始時刻："),
            _ => throw new ArgumentException("kind")
        };
        var body = new StringBuilder();
        body.Append(service + " です。\n\n").Append(lead).Append("\n\n").Append("イベント：").Append(title).Append('\n');
        if (kind != NotificationScheduler.Opening) body.Append(kind == NotificationScheduler.Preparation ? "曲：" : "曲・パート：").Append(part).Append('\n');
        body.Append(atLabel).Append(when).Append('\n')
            .Append("\n詳しくは " + service + " のイベントページで確認できます。\nこの通知のメールは、" + service + " の通知設定でいつでもオフにできます。\nこのメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n");
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, deliveryId), to, subject, body.ToString());
    }

    static string Jst(DateTimeOffset at)
    {
        var jst = at.ToOffset(TimeSpan.FromHours(9));
        return jst.ToString("yyyy年M月d日", CultureInfo.InvariantCulture) + "（" + "日月火水木金土"[(int)jst.DayOfWeek] + "）" + jst.ToString("HH:mm", CultureInfo.InvariantCulture) + "（日本時間）";
    }
}
