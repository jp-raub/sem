using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 受信箱の通知のPush配信の受付（<c>NoticeDeliveries</c>）。通知を作る業務のトランザクションの中だけで呼ぶ（<see cref="InboxNotifications.AddAsync"/> の直後。同じコミット。失敗すれば全体が巻き戻る）。
/// 受信箱の通知Id（<see cref="InboxNotifications.Id"/>）と経路で1行。宛先ごとに、本人の種類ごとの設定（<see cref="NotificationKindRules.Resolve"/> の実効値）でPushが有効で、Pushは端末を1台以上登録している人、メールは確認済みのアドレスがある人だけ積む（Pushが使えない間は設定上メールが必須）。
/// 同じ通知の再受付（冪等な再送）は既にある行を作り直さない。件名・本文・宛先・端末は保存しない。<paramref name="excludeSessionHash"/>＝その操作をしたログインセッションの指紋（その端末へは送らない）。
/// </summary>
public static class NoticeDeliveryPlanner
{
    public const long PushWindowSeconds = 600, MailWindowSeconds = 24 * 3600;
    public const string Mail = "Mail", Push = "Push", DigestKind = "daily-digest";

    /// <summary>本人の設定で、その種類のPushを送ってよいか（行がなければ従来の既定→コードの既定。端末がなければ届かない）。</summary>
    public static async Task<bool> PushWantedAsync(ApplicationDbContext db, string kindId, string userId, CancellationToken ct) => (await WantedAsync(db, kindId, userId, ct)).Push;

    /// <summary>本人の設定で、その種類のメール・Pushを送ってよいか（実効値。プッシュが使えない間はメールが必須）。</summary>
    public static async Task<(bool Mail, bool Push)> WantedAsync(ApplicationDbContext db, string kindId, string userId, CancellationToken ct)
    {
        var info = NotificationKindRules.Find(kindId);
        if (info is null) return (false, false);
        var e = (await SettingsAsync(db, info, [userId], ct)).GetValueOrDefault(userId);
        return (e?.Mail ?? false, e?.Push ?? false);
    }

    static async Task<Dictionary<string, NotificationKindEffective>> SettingsAsync(ApplicationDbContext db, NotificationKindInfo info, string[] ids, CancellationToken ct)
    {
        var rows = await db.UserNotificationKindSettings.AsNoTracking().Where(r => r.Kind == info.Id && ids.Contains(r.UserId)).ToDictionaryAsync(r => r.UserId, StringComparer.Ordinal, ct);
        var legacy = await db.Set<UserEventNotificationDefault>().AsNoTracking().Where(d => ids.Contains(d.UserId)).ToDictionaryAsync(d => d.UserId, StringComparer.Ordinal, ct);
        var withDevice = (await db.PushDevices.AsNoTracking().Where(d => ids.Contains(d.UserId)).Select(d => d.UserId).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var optedOut = info.Id == DigestKind ? (await db.Set<UserNotificationPreference>().AsNoTracking().Where(p => ids.Contains(p.UserId) && p.DailyDigestOptedOut).Select(p => p.UserId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal) : [];
        return ids.ToDictionary(u => u, u =>
        {
            var saved = rows.TryGetValue(u, out var r) ? new NotificationKindSavedSetting(r.MailEnabled, r.PushEnabled, r.LeadMinutes)
                : info.Id == DigestKind ? new NotificationKindSavedSetting(!optedOut.Contains(u), false, null) // 従来の「受け取らない」を引き継ぐ。プッシュは本人がオンにしたときだけ
                : NotificationKindService.Legacy(info.Id, legacy.GetValueOrDefault(u));
            return NotificationKindRules.Resolve(info, saved, withDevice.Contains(u));
        }, StringComparer.Ordinal);
    }

    /// <summary>
    /// メールを別の経路（業務通知の集約メール。<see cref="BusinessMailOutbox"/>）で送る通知。参加の確定・解除と代理の回答更新だけで、ここでは受信箱とPushだけを受け付け、メールの行は作らない（二重送信を避ける）。
    /// 同じ設定（<c>registration</c>）に載る観覧の確定・取り消し・キャンセル待ち・繰り上げ・参加の取り消し申請の受付は、集約メールの保管（操作記録に結びつく）に載らないので、ここでメールの行を作る（受信箱の本文をそのまま送る）。
    /// </summary>
    static bool MailBySeparatePath(string kindId, string messageKind) => (kindId == "registration" && messageKind != EventWaitlistService.NoticeKind) || kindId == DigestKind || Sem.Authentication.AccountSecurityNoticeKinds.All.Contains(kindId); // アカウント保護のメールは認証サービスが直接送る

    internal static bool UsableAddress(string? email) => !string.IsNullOrWhiteSpace(email) && !email.Any(char.IsControl) && !email.Any(char.IsWhiteSpace);

    public static async Task AdmitAsync(ApplicationDbContext db, string kindId, string messageKind, string businessId, IReadOnlyCollection<string> recipients, long now, string? excludeSessionHash, CancellationToken ct)
    {
        var info = NotificationKindRules.Find(kindId) ?? throw new InvalidOperationException("kind");
        var ids = recipients.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return;
        var users = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id) && u.Enabled && u.EmailConfirmed).Select(u => new { u.Id, u.Email }).ToListAsync(ct);
        var enabled = users.Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        var mailable = users.Where(u => UsableAddress(u.Email)).Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        var settings = await SettingsAsync(db, info, ids, ct);
        var messageIds = ids.ToDictionary(u => u, u => InboxNotifications.Id(messageKind, businessId, u), StringComparer.Ordinal);
        var keys = messageIds.Values.ToArray();
        var existing = (await db.NoticeDeliveries.AsNoTracking().Where(d => keys.Contains(d.MessageId)).Select(d => d.MessageId + "|" + d.Channel).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var withDevice = (await db.PushDevices.AsNoTracking().Where(d => ids.Contains(d.UserId)).Select(d => d.UserId).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var added = 0;
        foreach (var userId in ids.Order(StringComparer.Ordinal))
        {
            if (!enabled.Contains(userId)) continue;
            var messageId = messageIds[userId]; var want = settings.GetValueOrDefault(userId);
            if ((want?.Push ?? false) && withDevice.Contains(userId) && !existing.Contains(messageId + "|" + Push))
            { db.NoticeDeliveries.Add(new NoticeDelivery { MessageId = messageId, Channel = Push, UserId = userId, Kind = kindId, Due = now, Expires = now + PushWindowSeconds, Status = "Pending", ExcludeSessionHash = excludeSessionHash }); added++; }
            if (!MailBySeparatePath(kindId, messageKind) && (want?.Mail ?? false) && mailable.Contains(userId) && !existing.Contains(messageId + "|" + Mail))
            { db.NoticeDeliveries.Add(new NoticeDelivery { MessageId = messageId, Channel = Mail, UserId = userId, Kind = kindId, Due = now, Expires = now + MailWindowSeconds, Status = "Pending" }); added++; }
        }
        if (added > 0 && await db.SaveChangesAsync(ct) != added) throw new InvalidOperationException("delivery");
        db.ChangeTracker.Clear();
    }
}
