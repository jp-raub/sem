using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 受信箱の通知のPush配信の受付（<c>NoticeDeliveries</c>）。通知を作る業務のトランザクションの中だけで呼ぶ（<see cref="InboxNotifications.AddAsync"/> の直後。同じコミット。失敗すれば全体が巻き戻る）。
/// 受信箱の通知Id（<see cref="InboxNotifications.Id"/>）と経路で1行。宛先ごとに、本人の種類ごとの設定（<see cref="NotificationKindRules.Resolve"/> の実効値）でPushが有効で、端末を1台以上登録している人だけ積む。
/// 同じ通知の再受付（冪等な再送）は既にある行を作り直さない。件名・本文・宛先・端末は保存しない。<paramref name="excludeSessionHash"/>＝その操作をしたログインセッションの指紋（その端末へは送らない）。
/// </summary>
public static class NoticeDeliveryPlanner
{
    public const long PushWindowSeconds = 600;
    public const string Mail = "Mail", Push = "Push";

    /// <summary>本人の設定で、その種類のPushを送ってよいか（行がなければ従来の既定→コードの既定。端末がなければ届かない）。</summary>
    public static async Task<bool> PushWantedAsync(ApplicationDbContext db, string kindId, string userId, CancellationToken ct)
    {
        var info = NotificationKindRules.Find(kindId);
        if (info is null) return false;
        var set = await SettingsAsync(db, info, [userId], ct);
        return set.GetValueOrDefault(userId)?.Push ?? false;
    }

    static async Task<Dictionary<string, NotificationKindEffective>> SettingsAsync(ApplicationDbContext db, NotificationKindInfo info, string[] ids, CancellationToken ct)
    {
        var rows = await db.UserNotificationKindSettings.AsNoTracking().Where(r => r.Kind == info.Id && ids.Contains(r.UserId)).ToDictionaryAsync(r => r.UserId, StringComparer.Ordinal, ct);
        var legacy = await db.Set<UserEventNotificationDefault>().AsNoTracking().Where(d => ids.Contains(d.UserId)).ToDictionaryAsync(d => d.UserId, StringComparer.Ordinal, ct);
        var withDevice = (await db.PushDevices.AsNoTracking().Where(d => ids.Contains(d.UserId)).Select(d => d.UserId).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        return ids.ToDictionary(u => u, u =>
        {
            var saved = rows.TryGetValue(u, out var r) ? new NotificationKindSavedSetting(r.MailEnabled, r.PushEnabled, r.LeadMinutes) : NotificationKindService.Legacy(info.Id, legacy.GetValueOrDefault(u));
            return NotificationKindRules.Resolve(info, saved, withDevice.Contains(u));
        }, StringComparer.Ordinal);
    }

    public static async Task AdmitAsync(ApplicationDbContext db, string kindId, string messageKind, string businessId, IReadOnlyCollection<string> recipients, long now, string? excludeSessionHash, CancellationToken ct)
    {
        var info = NotificationKindRules.Find(kindId) ?? throw new InvalidOperationException("kind");
        var ids = recipients.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return;
        var enabled = (await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id) && u.Enabled && u.EmailConfirmed).Select(u => u.Id).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var settings = await SettingsAsync(db, info, ids, ct);
        var messageIds = ids.ToDictionary(u => u, u => InboxNotifications.Id(messageKind, businessId, u), StringComparer.Ordinal);
        var keys = messageIds.Values.ToArray();
        var existing = (await db.NoticeDeliveries.AsNoTracking().Where(d => keys.Contains(d.MessageId)).Select(d => d.MessageId + "|" + d.Channel).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var withDevice = (await db.PushDevices.AsNoTracking().Where(d => ids.Contains(d.UserId)).Select(d => d.UserId).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var added = 0;
        foreach (var userId in ids.Order(StringComparer.Ordinal))
        {
            if (!enabled.Contains(userId) || !withDevice.Contains(userId) || !(settings.GetValueOrDefault(userId)?.Push ?? false)) continue;
            var messageId = messageIds[userId];
            if (existing.Contains(messageId + "|" + Push)) continue;
            db.NoticeDeliveries.Add(new NoticeDelivery { MessageId = messageId, Channel = Push, UserId = userId, Kind = kindId, Due = now, Expires = now + PushWindowSeconds, Status = "Pending", ExcludeSessionHash = excludeSessionHash });
            added++;
        }
        if (added > 0 && await db.SaveChangesAsync(ct) != added) throw new InvalidOperationException("delivery");
        db.ChangeTracker.Clear();
    }
}
