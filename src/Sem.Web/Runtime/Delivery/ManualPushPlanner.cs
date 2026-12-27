using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 任意通知のPush受付（WP25 PR⑤）。<see cref="ManualNotificationService"/> の送信トランザクションの中だけで呼ぶ（同じコミット。ロールバックされれば何も残らない）。
/// Activation（行が無ければOFF）が ON のときだけ、Admission（Epoch・受付時刻・期限＝受付＋600秒）、宛先ごとの Preparation、有効な端末ごとの Delivery を作る。
/// OFFのときは何も作らない＝<b>ON前に送られた通知は遡及して送られない</b>（Admission は元の受付Txでしか作らない）。
/// 端末の集合は受付時点で固定する（Preparation）。Delivery には endpoint・鍵・SecurityStamp・セッションを複製せず、端末Id と束縛の指紋（ダイジェスト）だけを持つ。
/// </summary>
public static class ManualPushPlanner
{
    public const int AdmissionSeconds = 600;
    public const string Prepared = "Prepared", NoDevice = "NoDevice", OptedOut = "OptedOut";

    static string Hex(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>端末の束縛の指紋（64字）。endpoint・SecurityStamp・セッションのどれかが変わると変わる（端末の差し替え・再束縛の検出）。</summary>
    public static string Fingerprint(string deviceId, string endpoint, string? securityStamp, string? sessionHash) =>
        Hex("mpb|" + deviceId + "|" + endpoint + "|" + securityStamp + "|" + sessionHash);

    public static string DeliveryId(string recipientId, string deviceId) => Hex("mpd|" + recipientId + "|" + deviceId);

    /// <param name="recipients">受付で確定した宛先（利用者Id）。受信箱の通知Id（<c>InboxNotifications.Id</c>）が <c>ManualNotificationRecipient.Id</c> と同じ。</param>
    /// <summary>強制送信の権限（受付時と送信直前の両方で使う）：強制した管理者が有効・メール確認済みで、全体管理者またはそのイベントの担当管理者であること。</summary>
    internal static Task<bool> ActorMayForceAsync(ApplicationDbContext db, string actorId, string eventId, CancellationToken ct) =>
        db.Users.AsNoTracking().AnyAsync(u => u.Id == actorId && u.Enabled && u.EmailConfirmed &&
            (u.IsAdmin || db.SessionEvents.Any(e => e.Id == eventId && e.Admins.Any(a => a.UserId == actorId))), ct);

    /// <summary>Push配信を受け付けた操作（Admission がある）のId。履歴と作成応答の <c>pushAdmitted</c> に使う（読取だけ）。</summary>
    internal static async Task<HashSet<string>> AdmittedAsync(ApplicationDbContext db, string[] operationIds, CancellationToken ct) =>
        (await db.Set<ManualNotificationPushAdmission>().AsNoTracking().Where(a => operationIds.Contains(a.OperationId)).Select(a => a.OperationId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

    /// <param name="pushMode">"Off" なら何も作らない（Admission も作らない）。"Forced" は受付時のオプトアウトを無視する（強制した管理者の権限は呼び出し側が保存Tx内で確認済み）。</param>
    /// <param name="pushAvailable">サービス全体のPush配信が有効か（VAPID設定が揃い送信器が有効。<see cref="PushAvailability.IsConfigured"/>）。無効なら Admission も作らない（受信箱だけ）。</param>
    internal static async Task AdmitAsync(ApplicationDbContext db, string operationId, string[] recipients, string pushMode, bool pushAvailable, long now, CancellationToken ct)
    {
        if (pushMode == ManualNotificationRules.ModeOff || !pushAvailable) return;
        var forced = pushMode == ManualNotificationRules.ModeForced;
        // Epoch は旧・全体スイッチの世代。スイッチ廃止後は参照しない固定値（列は NOT NULL かつ >0 の制約があるため 1 を入れる。migrationは足さない）。
        db.Set<ManualNotificationPushAdmission>().Add(new ManualNotificationPushAdmission { OperationId = operationId, Epoch = 1, AcceptedAt = now, ExpiresAt = now + AdmissionSeconds });
        if (await db.SaveChangesAsync(ct) != 1) throw new InvalidOperationException("admission");
        db.ChangeTracker.Clear();
        await PrepareAsync(db, operationId, recipients, forced, now, ct);
    }

    /// <summary>
    /// ロールバック後の参加登録変更の知らせ（T57 PR⑤）専用のPush受付。<b>Admission を作らず見ない</b>（Q26=B：任意通知の受付の可否に関わらず送る）。オプトアウトも無視する（強制）。
    /// 任意通知（<see cref="AdmitAsync"/>）の既存の規則は変えない：この入口は <c>mrb:</c> で始まる操作Id（<see cref="EventRollbackNotice.OperationPrefix"/>）だけに使う。
    /// 端末が無い・通知許可が無い人へは送れない（Preparation の結果が NoDevice）。VAPID未設定は送信器の側で未設定として扱われ、期限で Expired になる（成功に見せない）。
    /// </summary>
    internal static async Task AdmitRollbackAsync(ApplicationDbContext db, string operationId, string[] recipients, long now, CancellationToken ct)
    {
        if (!operationId.StartsWith(EventRollbackNotice.OperationPrefix, StringComparison.Ordinal)) throw new InvalidOperationException("operation");
        await PrepareAsync(db, operationId, recipients, forced: true, now, ct);
    }

    static async Task PrepareAsync(ApplicationDbContext db, string operationId, string[] recipients, bool forced, long now, CancellationToken ct)
    {
        // 任意通知のPushをオプトアウトした利用者（UserNotificationPreferences.ManualPushOptedOut）へは端末を作らない（受信箱への配信は別で影響しない）。行が無い＝受け取る。
        // PushMode=Forced（強制）はオプトアウトを無視する。ただし端末が無い・端末の通知許可が無い利用者へは送れない（下の端末の絞り込みはそのまま）。
        var optedOut = forced ? new HashSet<string>(StringComparer.Ordinal)
            : (await db.Set<UserNotificationPreference>().AsNoTracking().Where(p => p.ManualPushOptedOut && recipients.Contains(p.UserId)).Select(p => p.UserId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        // 受付時点で有効な端末だけ（利用者の現在のSecurityStampと一致・セッション未失効）。
        var devices = (await db.PushDevices.AsNoTracking()
            .Where(d => recipients.Contains(d.UserId) && (forced || !db.Set<UserNotificationPreference>().Any(p => p.UserId == d.UserId && p.ManualPushOptedOut)) && d.SecurityStamp != null && d.SessionHash != null &&
                db.Users.Any(u => u.Id == d.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == d.SecurityStamp) &&
                !db.RevokedAuthSessions.Any(r => r.TokenHash == d.SessionHash))
            .Select(d => new { d.Id, d.UserId, d.Endpoint, d.SecurityStamp, d.SessionHash }).ToListAsync(ct))
            .OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
        var byUser = devices.GroupBy(d => d.UserId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        foreach (var userId in recipients)
        {
            var skipped = optedOut.Contains(userId);
            var count = byUser.TryGetValue(userId, out var own) ? own.Count : 0;
            db.Set<ManualNotificationPushPreparation>().Add(new ManualNotificationPushPreparation
            {
                RecipientId = InboxNotifications.Id(ManualNotificationService.NotificationKind, operationId, userId), Outcome = skipped ? OptedOut : count > 0 ? Prepared : NoDevice, PreparedAt = now, DeviceCount = count
            });
        }
        if (await db.SaveChangesAsync(ct) != recipients.Length) throw new InvalidOperationException("preparation");
        db.ChangeTracker.Clear();

        var deliveries = 0;
        foreach (var userId in recipients)
        {
            if (!byUser.TryGetValue(userId, out var own)) continue;
            var recipientId = InboxNotifications.Id(ManualNotificationService.NotificationKind, operationId, userId);
            foreach (var d in own)
            {
                db.Set<ManualNotificationPushDelivery>().Add(new ManualNotificationPushDelivery
                {
                    Id = DeliveryId(recipientId, d.Id), RecipientId = recipientId, DeviceId = d.Id, BindingFingerprint = Fingerprint(d.Id, d.Endpoint, d.SecurityStamp, d.SessionHash),
                    ExpiresAt = now + AdmissionSeconds, DueAt = now, State = "Pending", Reason = Prepared, Attempts = 0
                });
                deliveries++;
            }
        }
        if (deliveries > 0 && await db.SaveChangesAsync(ct) != deliveries) throw new InvalidOperationException("delivery");
        db.ChangeTracker.Clear();
    }
}
