using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// そのイベントでの本人の通知設定の「実効」を1か所で決める（T64・T65 Q39=A。docs/runtime/NOTIFICATION-EVENT-TAB-DESIGN.ja.md 2.4）。
/// 従来のイベント（<c>EventNotificationSettings</c> にそのイベントの行が1つもない）：<see cref="Legacy"/>＝true。Push は従来の規則（イベント単位の設定で除かない）、メールは送らない。
/// 新方式のイベント：本人の行があればその値、行がなければ（作成後に登録を終えた人）本人の現在の既定（<c>UserEventNotificationDefaults</c>、無ければ <see cref="NotificationDefaults.Value"/>）。
/// 読むだけで行は作らない。配信の宛先の決定と、送信直前の再確認が同じものを使う。人数は招待制の小規模を前提に、そのイベントの行と既定の行をまとめて読む。
/// </summary>
internal sealed class EventNotificationResolver
{
    readonly Dictionary<string, NotificationFlags> rows;
    readonly Dictionary<string, NotificationFlags> defaults;
    EventNotificationResolver(bool legacy, Dictionary<string, NotificationFlags> rows, Dictionary<string, NotificationFlags> defaults) { Legacy = legacy; this.rows = rows; this.defaults = defaults; }

    public bool Legacy { get; }

    static NotificationFlags Of(bool a, bool b, bool c, bool d, bool e, bool f) => new(a, b, c, d, e, f);

    public static async Task<EventNotificationResolver> LoadAsync(ApplicationDbContext db, string eventId, CancellationToken ct)
    {
        var rows = (await db.Set<EventNotificationSetting>().AsNoTracking().Where(x => x.EventId == eventId)
            .Select(x => new { x.UserId, x.PushOpening, x.PushPreparation, x.PushPartStart, x.MailOpening, x.MailPreparation, x.MailPartStart }).ToListAsync(ct))
            .ToDictionary(x => x.UserId, x => Of(x.PushOpening, x.PushPreparation, x.PushPartStart, x.MailOpening, x.MailPreparation, x.MailPartStart), StringComparer.Ordinal);
        if (rows.Count == 0) return new(true, rows, new(StringComparer.Ordinal));
        var defaults = (await db.Set<UserEventNotificationDefault>().AsNoTracking()
            .Select(x => new { x.UserId, x.PushOpening, x.PushPreparation, x.PushPartStart, x.MailOpening, x.MailPreparation, x.MailPartStart }).ToListAsync(ct))
            .ToDictionary(x => x.UserId, x => Of(x.PushOpening, x.PushPreparation, x.PushPartStart, x.MailOpening, x.MailPreparation, x.MailPartStart), StringComparer.Ordinal);
        return new(false, rows, defaults);
    }

    /// <summary>新方式のイベントでの本人の実効の設定。従来のイベントでは呼ばない（<see cref="Legacy"/> を先に見る）。</summary>
    public NotificationFlags For(string userId) => rows.TryGetValue(userId, out var r) ? r : defaults.TryGetValue(userId, out var d) ? d : NotificationDefaults.Value;
}
