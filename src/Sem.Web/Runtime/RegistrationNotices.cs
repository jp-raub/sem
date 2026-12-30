using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 参加の確定・解除の通知（QNT14・33）：操作ごとに受信箱へ1通（集約しない）と、Push（本人の種類ごとの設定がオンで端末のある人。<see cref="NoticeDeliveryPlanner"/>）を同じトランザクションで積む。
/// 本人が自分の操作でした場合だけ、操作したログインセッションに結びつく端末へはPushを送らない（<paramref name="excludeSessionHash"/>。QNT33）。メールは <see cref="BusinessMailOutbox"/>（別に集約）。
/// 本文は曲名・パート名を載せる受信箱の通知。Pushは固定文だけ。
/// </summary>
public static class RegistrationNotices
{
    public const string ConfirmedKind = "RegistrationConfirmed", ReleasedKind = "RegistrationReleased", SettingKind = "registration";

    public static async Task AddAsync(ApplicationDbContext db, string eventId, string eventTitle, bool released, string operationId, string userId, IReadOnlyCollection<string> slotIds, long now, string? excludeSessionHash, CancellationToken ct)
    {
        var (lines, more) = await BusinessMailOutbox.SongLinesAsync(db, eventId, slotIds, ct);
        var title = BusinessMailOutbox.Clean(eventTitle);
        if (title.Length > 80) title = title[..80];
        var head = released ? "「" + title + "」の参加が解除されました" : "「" + title + "」の参加が確定しました";
        var body = lines is { Length: > 0 } ? string.Join("\n", lines) + (more > 0 ? "\nほか" + more + "曲" : "") : head;
        var kind = released ? ReleasedKind : ConfirmedKind;
        await InboxNotifications.AddAsync(db, kind, operationId, [userId], head, body, now, ct);
        await NoticeDeliveryPlanner.AdmitAsync(db, SettingKind, kind, operationId, [userId], now, excludeSessionHash, ct);
    }
}
