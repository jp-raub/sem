using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 送信記録の保持日数による削除（<c>ServiceSettings.DeliveryRetentionDays</c>。既定90、-1＝無制限＝何もしない、0＝残さない。行が無ければ90）。<see cref="RunOnceAsync"/> の最後で呼ばれ、前回の実行から1時間以上たったときだけ動く（状態はワーカーのメモリ。再起動後は最初の周期で動く）。
/// 判定時刻 cutoff＝現在 − 日数×86400秒。<b>完了状態かつ期限超過</b>の行だけを行ごと削除する（Pending／再試行待ち／Sending／Claimed／Unknown は消さない）：
/// <c>EventPushDeliveries</c>（Accepted／Cancelled／Failed かつ <c>Expires &lt;= cutoff</c>）・<c>ManualNotificationPushDeliveries</c>（Accepted／Expired／Suppressed／Failed かつ <c>ExpiresAt &lt;= cutoff</c>）・
/// <c>BusinessNotifications</c>・<c>RegistrationMailItems</c>（Sent／Cancelled／Failed かつ <c>Due + MailWindowSeconds &lt;= cutoff</c>）・<c>DailyDigestMails</c>（Sent／Cancelled／Failed かつ <c>DeadlineOf(Day) &lt;= cutoff</c>）・<c>EventMailDeliveries</c>（Sent／Cancelled／Failed かつ <c>Expires &lt;= cutoff</c>。T64-2）。
/// 期限超過だけを消すので、予約・開始通知の照合（期限内の行が無ければ作り直す）は削除済みの行を作り直さない。日次ダイジェストは <c>DailyDigestRuns</c> が残るので同じ日を作り直さない。
/// 消さないもの：DailyDigestRuns・ManualNotificationOperations／Recipients／PushAdmissions／PushPreparations／MailAdmissions・PushActivations・Audits・RegistrationOperations・NotificationReservations／ScheduleStates・MailTemplates／MailTemplateSettings（メール文面の設定。送信記録ではない）・ForceReason（保持日数では消さない）。
/// 1回あたり各表500件まで、<c>IN (SELECT … LIMIT 500)</c> の1文（＝表ごとの短い暗黙トランザクション）。どの表も他の表から参照されない末端なので、削除順による外部キー違反は起きない。残りは次回以降。
/// ログ・Console は使わず、時刻は <see cref="TimeProvider"/> だけ。失敗しても配信の周期を止めない（内容は記録しない）。
/// </summary>
public sealed partial class NotificationWorker
{
    public const int RetentionIntervalSeconds = 3600, RetentionBatch = 500, DefaultRetentionDays = 90;
    static readonly string[] EventDoneStates = ["Accepted", "Cancelled", "Failed"];
    static readonly string[] ManualDoneStates = ["Accepted", "Expired", "Suppressed", "Failed"];
    static readonly string[] MailDoneStates = ["Sent", "Cancelled", "Failed"];
    long? lastRetentionAt;

    async Task RunRetentionAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        if (lastRetentionAt is { } last && now >= last && now - last < RetentionIntervalSeconds) return;
        lastRetentionAt = now;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var days = await db.ServiceSettings.AsNoTracking().Where(s => s.Id == 1).Select(s => (int?)s.DeliveryRetentionDays).SingleOrDefaultAsync(ct) ?? DefaultRetentionDays;
            if (days < 0) return; // -1＝無制限
            await PurgeAsync(db, now - days * 86400L, ct);
            await PurgeEventMailAsync(db, now - days * 86400L, ct); // 開催・準備・開始のメール（T64-2）。PurgeAsync の戻り値は変えない
            await PurgeRollbackMailAsync(db, now - days * 86400L, ct); // ロールバック後の知らせのメール（T57 PR⑤）
            await PurgeManualMailAsync(db, now - days * 86400L, ct); // 任意通知のメール（T58 PR-3）
            await PurgeAdminNoticeAsync(db, now - days * 86400L, ct); // 管理者向け通知のメール・Push
            await PurgeNoticeAsync(db, now - days * 86400L, ct); // 受信箱の通知のメール・Push
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { /* 次の実行でやり直す。例外の内容（SQL・値）は記録しない。 */ }
    }

    /// <summary>cutoff（Unix秒）以前に期限が切れた完了状態の送信記録を、各表500件まで削除する。戻り値は表ごとの削除件数（イベントPush・任意通知Push・登録解除メール・日次ダイジェスト）。</summary>
    internal static async Task<(int EventPush, int ManualPush, int Mail, int Digest)> PurgeAsync(ApplicationDbContext db, long cutoff, CancellationToken ct)
    {
        var eventPick = db.Set<EventPushDelivery>().Where(d => EventDoneStates.Contains(d.Status) && d.Expires <= cutoff).OrderBy(d => d.Id).Select(d => d.Id).Take(RetentionBatch);
        var eventPush = await db.Set<EventPushDelivery>().Where(d => eventPick.Contains(d.Id)).ExecuteDeleteAsync(ct);
        var manualPick = Rows(db).Where(d => ManualDoneStates.Contains(d.State) && d.ExpiresAt <= cutoff).OrderBy(d => d.Id).Select(d => d.Id).Take(RetentionBatch);
        var manualPush = await Rows(db).Where(d => manualPick.Contains(d.Id)).ExecuteDeleteAsync(ct);
        var mailLimit = cutoff - MailWindowSeconds;
        var mailPick = Mails(db).Where(d => MailDoneStates.Contains(d.Status) && d.Due <= mailLimit).OrderBy(d => d.Id).Select(d => d.Id).Take(RetentionBatch);
        var mail = await Mails(db).Where(d => mailPick.Contains(d.Id)).ExecuteDeleteAsync(ct);
        var itemPick = db.RegistrationMailItems.Where(d => MailDoneStates.Contains(d.Status) && d.Due <= mailLimit).OrderBy(d => d.Id).Select(d => d.Id).Take(RetentionBatch); // 観覧・取り消し申請の受付メール（登録・解除メールと同じ期限）
        mail += await db.RegistrationMailItems.Where(d => itemPick.Contains(d.Id)).ExecuteDeleteAsync(ct);
        var dayLimit = DigestDayLimit(cutoff); // DeadlineOf(Day)＝Day の 00:00 JST ＋48時間 <= cutoff ⇔ Day <= (cutoff−48時間) の日本時間の日付
        var digestPick = Digests(db).Where(d => MailDoneStates.Contains(d.Status) && d.Day.CompareTo(dayLimit) <= 0).OrderBy(d => d.Id).Select(d => d.Id).Take(RetentionBatch);
        var digest = await Digests(db).Where(d => digestPick.Contains(d.Id)).ExecuteDeleteAsync(ct);
        return (eventPush, manualPush, mail, digest);
    }

    internal static string DigestDayLimit(long cutoff) =>
        DateTimeOffset.FromUnixTimeSeconds(cutoff - 48 * 3600).ToOffset(TimeSpan.FromHours(9)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>開催・準備・開始のメール（<c>EventMailDeliveries</c>。T64-2）の完了状態（Sent／Cancelled／Failed）かつ <c>Expires &lt;= cutoff</c> の行を、500件まで削除する。戻り値は削除件数。他の表と同じく末端なので外部キー違反は起きない。</summary>
    internal static async Task<int> PurgeEventMailAsync(ApplicationDbContext db, long cutoff, CancellationToken ct)
    {
        var pick = EventMails(db).Where(d => MailDoneStates.Contains(d.Status) && d.Expires <= cutoff).OrderBy(d => d.Id).Select(d => d.Id).Take(RetentionBatch);
        return await EventMails(db).Where(d => pick.Contains(d.Id)).ExecuteDeleteAsync(ct);
    }

    /// <summary>ロールバック後の知らせのメール（<c>EventRollbackMails</c>。T57 PR⑤）の完了状態（Sent／Cancelled／Failed）かつ <c>Expires &lt;= cutoff</c> の行を、500件まで削除する。戻り値は削除件数。末端の表なので外部キー違反は起きない。操作記録（<c>EventRollbackOperations</c>）・受信箱・Push行は消さない。</summary>
    internal static async Task<int> PurgeRollbackMailAsync(ApplicationDbContext db, long cutoff, CancellationToken ct)
    {
        var pick = RollbackMails(db).Where(d => MailDoneStates.Contains(d.Status) && d.Expires <= cutoff).OrderBy(d => d.Id).Select(d => d.Id).Take(RetentionBatch);
        return await RollbackMails(db).Where(d => pick.Contains(d.Id)).ExecuteDeleteAsync(ct);
    }

    /// <summary>任意通知のメール（<c>ManualNotificationMailDeliveries</c>。T58 PR-3）の完了状態（Sent／Cancelled／Failed）かつ <c>Expires &lt;= cutoff</c> の行を、500件まで削除する。戻り値は削除件数。末端の表なので外部キー違反は起きない。Admission・操作行・宛先行・受信箱は消さない。</summary>
    internal static async Task<int> PurgeManualMailAsync(ApplicationDbContext db, long cutoff, CancellationToken ct)
    {
        var pick = ManualMails(db).Where(d => MailDoneStates.Contains(d.Status) && d.Expires <= cutoff).OrderBy(d => d.RecipientId).Select(d => d.RecipientId).Take(RetentionBatch);
        return await ManualMails(db).Where(d => pick.Contains(d.RecipientId)).ExecuteDeleteAsync(ct);
    }

    /// <summary>管理者向け通知の配信記録（<c>AdminNotificationDeliveries</c>）の完了状態（Sent／Cancelled／Failed）かつ <c>Expires &lt;= cutoff</c> の行を、500件まで削除する。戻り値は削除件数。末端の表なので外部キー違反は起きない。</summary>
    static IQueryable<NoticeDelivery> Notices(ApplicationDbContext db) => db.Set<NoticeDelivery>();

    /// <summary>受信箱の通知の配信記録（<c>NoticeDeliveries</c>）。条件・件数は管理者向けと同じ。</summary>
    internal static async Task<int> PurgeNoticeAsync(ApplicationDbContext db, long cutoff, CancellationToken ct)
    {
        var pick = Notices(db).Where(d => MailDoneStates.Contains(d.Status) && d.Expires <= cutoff).OrderBy(d => d.MessageId).ThenBy(d => d.Channel).Select(d => d.MessageId + "|" + d.Channel).Take(RetentionBatch);
        return await Notices(db).Where(d => pick.Contains(d.MessageId + "|" + d.Channel)).ExecuteDeleteAsync(ct);
    }

    internal static async Task<int> PurgeAdminNoticeAsync(ApplicationDbContext db, long cutoff, CancellationToken ct)
    {
        var pick = AdminNotices(db).Where(d => MailDoneStates.Contains(d.Status) && d.Expires <= cutoff).OrderBy(d => d.MessageId).ThenBy(d => d.Channel).Select(d => d.MessageId + "|" + d.Channel).Take(RetentionBatch);
        return await AdminNotices(db).Where(d => pick.Contains(d.MessageId + "|" + d.Channel)).ExecuteDeleteAsync(ct);
    }
}
