using System.Linq.Expressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>種類ごとの、保持期間内に残っている失敗（Failed）と期限切れ（Expired）の件数。</summary>
public sealed record DeliveryFailureCount(string Kind, int Failed, int Expired, int Sent = 0);
/// <summary>直近の失敗の1件。時刻は最後の試行の予定時刻（期限切れは期限）で、宛先・本文・件名は持たない。Reason は固定語（英字だけ）。</summary>
public sealed record DeliveryFailureRecent(DateTimeOffset At, string Kind, string State, string Reason);
public sealed record DeliveryFailureView(IReadOnlyList<DeliveryFailureCount> Counts, IReadOnlyList<DeliveryFailureRecent> Recent, IReadOnlyList<DeliveryFailureRecent>? SentRecent = null);
public sealed record DeliveryFailureResult(EventAdminStatus Status, DeliveryFailureView? View = null);

/// <summary>
/// メール・Pushの送信失敗の読取（管理画面の「送信の失敗」。読み取りだけ・移行なし）。全体管理者だけ（毎回DBで確認。非管理者は呼び出し側が404）。
/// 7種類（任意通知Push／開催・準備・開始のPush／登録・解除メール／日次ダイジェスト／開催・準備・開始のメール／ロールバックの知らせのメール／任意通知のメール）の
/// 失敗・期限切れの件数と、全種類を通した直近10件。宛先・利用者・イベント・本文・件名・端末は読まず、返さない。理由は保存済みの固定語（英字24字まで。それ以外は Other）。
/// 失敗の時刻は保存していないため、最後の試行の予定時刻（Due。期限切れは期限）で代用する（実際の失敗とは、周期の30秒＋送信の待ちまでの差）。
/// 保持日数を過ぎた記録は送信記録の削除で消えるため、件数は「記録が残っている範囲」の数である。
/// </summary>
public sealed class DeliveryFailureService(ApplicationDbContext db)
{
    public const int RecentMax = 10;
    public static readonly string[] Kinds = ["push-manual", "push-event", "mail-business", "mail-digest", "mail-event", "mail-rollback", "mail-manual"];
    const string Failed = "Failed", Expired = "Expired", Other = "Other";

    static string Word(string? w) => w is { Length: > 0 and <= 24 } && w.All(char.IsAsciiLetter) ? w : Other;

    sealed record Scan(string Kind, int Failed, int Expired, List<DeliveryFailureRecent> Recent, int Sent = 0, List<DeliveryFailureRecent>? SentRecent = null);
    const string Sent = "Sent";

    // 1種類ぶん：失敗＋期限切れの対象行（failedOrExpired）から、期限切れの件数・全件数・直近10件を読む。直近10件は行そのもの（宛先は読むが捨てる）を10行だけ取り、必要な値だけを残す。
    static async Task<Scan> ScanAsync<T>(string kind, IQueryable<T> failedOrExpired, Expression<Func<T, bool>> isExpired, Expression<Func<T, long>> atExpression, Func<T, string?> reason, CancellationToken ct) where T : class
    {
        var expired = await failedOrExpired.CountAsync(isExpired, ct);
        var total = await failedOrExpired.CountAsync(ct);
        var rows = await failedOrExpired.OrderByDescending(atExpression).Take(RecentMax).ToListAsync(ct);
        var at = atExpression.Compile(); var isExp = isExpired.Compile();
        return new(kind, total - expired, expired, rows.Select(r => new DeliveryFailureRecent(DateTimeOffset.FromUnixTimeSeconds(at(r)), kind, isExp(r) ? Expired : Failed, Word(reason(r)))).ToList());
    }

    // 成功（Push＝Accepted・メール＝Sent）の件数と直近10件。時刻は受理・送信の時刻（無ければ予定時刻）。宛先・本文は読まない。
    static async Task<Scan> WithSentAsync<T>(Scan failures, IQueryable<T> sentRows, Expression<Func<T, long>> atExpression, CancellationToken ct) where T : class
    {
        var sent = await sentRows.CountAsync(ct);
        var rows = await sentRows.OrderByDescending(atExpression).Take(RecentMax).ToListAsync(ct);
        var at = atExpression.Compile();
        return failures with { Sent = sent, SentRecent = rows.Select(r => new DeliveryFailureRecent(DateTimeOffset.FromUnixTimeSeconds(at(r)), failures.Kind, Sent, "None")).ToList() };
    }

    async Task<EventAdminStatus> AdminCoreAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return EventAdminStatus.Unauthorized;
        return user.IsAdmin ? EventAdminStatus.Ok : EventAdminStatus.Forbidden;
    }

    async Task<DeliveryFailureView> ViewAsync(CancellationToken ct)
    {
        var scans = new List<Scan>
        {
            await WithSentAsync(await ScanAsync("push-manual", db.Set<ManualNotificationPushDelivery>().AsNoTracking().Where(d => d.State == Failed || d.State == Expired),
                d => d.State == Expired || d.Reason == Expired || d.Reason == "RetryWindow", d => d.State == Expired ? d.ExpiresAt : d.DueAt, d => d.Reason, ct), db.Set<ManualNotificationPushDelivery>().AsNoTracking().Where(d => d.State == "Accepted"), d => d.ProviderAcceptedAt ?? d.DueAt, ct),
            await WithSentAsync(await ScanAsync("push-event", db.Set<EventPushDelivery>().AsNoTracking().Where(d => d.Status == Failed),
                d => d.Error == Expired || d.Error == "RetryWindow", d => d.Due, d => d.Error, ct), db.Set<EventPushDelivery>().AsNoTracking().Where(d => d.Status == "Accepted"), d => d.AcceptedAt ?? d.Due, ct),
            await WithSentAsync(await ScanAsync("mail-business", db.BusinessNotifications.AsNoTracking().Where(d => d.Status == Failed),
                d => d.Error == Expired || d.Error == "RetryWindow", d => d.Due, d => d.Error, ct), db.BusinessNotifications.AsNoTracking().Where(d => d.Status == Sent), d => d.SentAt ?? d.Due, ct),
            await WithSentAsync(await ScanAsync("mail-digest", db.DailyDigestMails.AsNoTracking().Where(d => d.Status == Failed),
                d => d.Error == Expired || d.Error == "RetryWindow", d => d.Due, d => d.Error, ct), db.DailyDigestMails.AsNoTracking().Where(d => d.Status == Sent), d => d.SentAt ?? d.Due, ct),
            await WithSentAsync(await ScanAsync("mail-event", db.Set<EventMailDelivery>().AsNoTracking().Where(d => d.Status == Failed),
                d => d.Error == Expired || d.Error == "RetryWindow", d => d.Due, d => d.Error, ct), db.Set<EventMailDelivery>().AsNoTracking().Where(d => d.Status == Sent), d => d.SentAt ?? d.Due, ct),
            await WithSentAsync(await ScanAsync("mail-rollback", db.EventRollbackMails.AsNoTracking().Where(d => d.Status == Failed),
                d => d.Error == Expired || d.Error == "RetryWindow", d => d.Due, d => d.Error, ct), db.EventRollbackMails.AsNoTracking().Where(d => d.Status == Sent), d => d.SentAt ?? d.Due, ct),
            await WithSentAsync(await ScanAsync("mail-manual", db.ManualNotificationMailDeliveries.AsNoTracking().Where(d => d.Status == Failed),
                d => d.Error == Expired || d.Error == "RetryWindow", d => d.Due, d => d.Error, ct), db.ManualNotificationMailDeliveries.AsNoTracking().Where(d => d.Status == Sent), d => d.SentAt ?? d.Due, ct),
        };
        return new(scans.Select(s => new DeliveryFailureCount(s.Kind, s.Failed, s.Expired, s.Sent)).ToList(),
            scans.SelectMany(s => s.Recent).OrderByDescending(r => r.At).ThenBy(r => r.Kind, StringComparer.Ordinal).Take(RecentMax).ToList(),
            scans.SelectMany(s => s.SentRecent ?? []).OrderByDescending(r => r.At).ThenBy(r => r.Kind, StringComparer.Ordinal).Take(RecentMax).ToList());
    }

    /// <summary>全体管理者だけの読取。権限と値を同じスナップショット（読取トランザクション）で読む。</summary>
    public async Task<DeliveryFailureResult> ReadViewAsync(AccountPasskeySession s, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var auth = await AdminCoreAsync(s, ct);
            var result = auth != EventAdminStatus.Ok ? new DeliveryFailureResult(auth) : new(EventAdminStatus.Ok, await ViewAsync(ct));
            await snapshot.CommitAsync(ct);
            return result;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventAdminStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }
}
