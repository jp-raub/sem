using Sem.Web.Runtime.PushDelivery;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 観覧の確定・キャンセル待ち・観覧の取り消し・参加の取り消し申請の受付のメール（QNT32〜35）の送信待ち（<c>RegistrationMailItems</c>）。
/// <see cref="BusinessMailOutbox"/>（参加の確定・解除と代理）は主キーが操作記録の1:1で、操作記録のない取り消し申請の受付を載せられないため、同じ流儀の別の表に積む。
/// 積むのは呼び出し側のトランザクション内（操作記録と同じ <c>SaveChanges</c>）。送信は <see cref="BusinessMailAggregation"/> が同じイベント・本人のグループ（<c>BusinessNotifications</c> の送信待ちを含む）を
/// 1通へまとめたあと、<c>NotificationWorker.ItemMail.cs</c> が送る。宛先・イベント名は <see cref="BusinessMailOutbox.ProtectorPurpose"/> の保護済み payload にだけ置く。
/// </summary>
public static class RegistrationMailItems
{
    public const string SpectatorConfirmed = "SpectatorConfirmed", SpectatorWaiting = "SpectatorWaiting", SpectatorReleased = "SpectatorReleased", ReleaseRequested = "ReleaseRequested";

    public static bool IsKind(string kind) => kind is SpectatorConfirmed or SpectatorWaiting or SpectatorReleased or ReleaseRequested;

    /// <summary>1通にまとめるときの1行の要点（件名・本文の文言と同じ語）。</summary>
    public static string Line(string kind) => kind switch
    {
        SpectatorConfirmed => "観覧が確定しました",
        SpectatorWaiting => "観覧のキャンセル待ちを受け付けました",
        SpectatorReleased => "観覧を取り消しました",
        ReleaseRequested => "参加の取り消しを申請しました（管理者の承認をお待ちください）",
        _ => throw new ArgumentException("kind")
    };

    /// <summary>
    /// 送信待ちを1件、コンテキストへ追加する（保存は呼び出し側）。宛先が無効・メール確認前なら何も積まず false。
    /// 送信時刻は、同じイベント・本人の本人グループの送信待ち（<c>BusinessNotifications</c>・本表）がある限り、最後の操作から5分（最初の操作から10分が上限）へ延ばす（QNT32）。
    /// </summary>
    public static async Task<bool> AddAsync(ApplicationDbContext db, IDataProtector protector, SessionEvent e, string kind, string id, string? operationId, string userId, DateTimeOffset now, CancellationToken ct)
    {
        if (!IsKind(kind)) throw new ArgumentException("kind");
        var email = await db.Users.AsNoTracking().Where(u => u.Id == userId && u.Enabled && u.EmailConfirmed && u.Email != null).Select(u => u.Email).SingleOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(email) || email.Any(char.IsControl)) return false;
        var payload = new BusinessMailOutbox.Payload(1, email, BusinessMailOutbox.Clean(e.Title), e.ScheduledDate, "");
        var due = await BusinessMailAggregation.ExtendGroupAsync(db, protector, e.Id, userId, false, now.ToUnixTimeSeconds(), ct);
        db.RegistrationMailItems.Add(new RegistrationMailItem
        {
            Id = kind + ":" + id, EventId = e.Id, UserId = userId, Kind = kind, OperationId = operationId, CreatedAt = ProfileQrService.Format(now), Due = due, Status = "Pending",
            ProtectedPayload = protector.Protect(JsonSerializer.Serialize(payload))
        });
        return true;
    }
}

/// <summary>観覧・取り消し申請の受付メールの文面。固定の日本語文言＋イベント名＋開催日時（日本時間）だけ。氏名・他の利用者・URLは載せない。1通にまとめた分は <see cref="BusinessMailComposer.ComposeMixed"/>（件名「申し込み内容の変更のお知らせ」）で並べる。</summary>
public static class RegistrationMailComposer
{
    /// <summary>既定文面（<paramref name="template"/>＝null）または編集文面で作る。展開できなければ現行の直書き文面へ倒す（送信は止めない）。</summary>
    public static OutgoingEmail Compose(string itemId, string kind, BusinessMailOutbox.Payload p, MailTemplateOverride? template = null, MailTemplateCommon? common = null)
    {
        if (p.Extra is { Length: > 0 }) return BusinessMailComposer.ComposeMixed(itemId, p, RegistrationMailItems.Line(kind), template, common); // 種類の違う通知を1通にまとめたもの
        var (id, values) = MailTemplateValues.ForItem(kind, p);
        var (subject, body) = MailTemplateComposition.Build(id, values, template, () => { var l = ComposeLegacy(itemId, kind, p, common?.ServiceName ?? ServiceName.Default); return (l.Subject, l.TextBody); }, common);
        return new OutgoingEmail(SemMessageId.For(BusinessMailComposer.MessagePurpose, itemId), p.To, subject, body);
    }

    /// <summary>現行の直書き文面（退避先・既定文面の同一出力の基準）。</summary>
    public static OutgoingEmail ComposeLegacy(string itemId, string kind, BusinessMailOutbox.Payload p, string service = ServiceName.Default)
    {
        var (subject, did) = kind switch
        {
            RegistrationMailItems.SpectatorConfirmed => ("観覧が確定しました", "次のイベントの観覧が確定しました。"),
            RegistrationMailItems.SpectatorWaiting => ("キャンセル待ちを受け付けました", "次のイベントの観覧のキャンセル待ちを受け付けました。"),
            RegistrationMailItems.SpectatorReleased => ("観覧を取り消しました", "次のイベントの観覧を取り消しました。"),
            RegistrationMailItems.ReleaseRequested => ("参加の取り消しを申請しました", "次のイベントの参加の取り消しの申請を受け付けました。管理者の承認をお待ちください。"),
            _ => throw new ArgumentException("kind")
        };
        var body = new System.Text.StringBuilder();
        body.Append(service).Append(" です。\n\n").Append(did).Append("\n\nイベント：").Append(p.Title).Append('\n');
        if (EventListReader.Instant(p.At) is { } at)
        {
            var jst = at.ToOffset(TimeSpan.FromHours(9));
            body.Append("開催日時：").Append(jst.ToString("yyyy年M月d日", System.Globalization.CultureInfo.InvariantCulture)).Append('（').Append("日月火水木金土"[(int)jst.DayOfWeek]).Append('）')
                .Append(jst.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)).Append("（日本時間）\n");
        }
        body.Append("\n現在の状況は ").Append(service).Append(" のイベントページで確認できます。\nこのメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n");
        return new OutgoingEmail(SemMessageId.For(BusinessMailComposer.MessagePurpose, itemId), p.To, $"【{service}】{subject}：{p.Title}", body.ToString());
    }
}
