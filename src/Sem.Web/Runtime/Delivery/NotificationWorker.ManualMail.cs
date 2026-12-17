using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 任意通知のメール（<c>ManualNotificationMailDeliveries</c>。T58 PR-3）。ロールバックの知らせのメール（<see cref="RunRollbackMailAsync"/>）と同じ流儀：期限切れ・lease切れの整理 → 期日の来た Pending を最大20件、
/// 1件ずつ条件付きUPDATEで claim（Sending・乱数Claim・lease120秒〔期限を超えない〕・Attempts＋1）→ トランザクションの外で最大5並列に再確認＋送信 → claim が一致する行だけを確定。
/// 件名・本文は送信時に操作行（受付時に固定済み）から、宛先は送信時点の確認済みアドレスから組み立てる（保存しない）。Status は Pending／Sending／Sent／Cancelled／Failed、理由は <c>Error</c> の固定語だけ。期限は受付から24時間。
/// <b>再確認</b>（読取だけ。満たさなければ送らず Cancelled）：期限内（<c>Expired</c>）／宛先行・操作行・Admission が現在もあり、操作Idが <c>mno:</c>（<c>Recipient</c>）／利用者が有効・メール確認済み・アドレスあり（<c>User</c>）／
/// 本人が<b>送信時点でも</b>受け取りを有効にしている（<c>OptedOut</c>。強制送付（Admission の Mode＝Forced）は、強制した管理者が送信時点でも権限を持つ間だけ受け取りの設定を無視する）／イベントがあり本人に見える（<c>NotVisible</c>）。
/// 結果：Accepted＝Sent／NotConfigured＝試行を消費せず1分後へ（成功にしない。期限で Cancelled＝<c>Expired</c>）／Transient＝1・5・15・60分後へ再試行（試行5回で Failed＝<c>RetryLimit</c>、期限を超えるなら Cancelled＝<c>RetryWindow</c>）／Permanent＝Failed。
/// 結果不明（lease切れ）は再送を許容する（Message-ID は同じ）。宛先・件名・本文はログ・監査・例外・保存列へ出さない（このクラスはログを書かない）。時刻は <see cref="TimeProvider"/> だけ。
/// </summary>
public sealed partial class NotificationWorker
{
    static IQueryable<ManualNotificationMailDelivery> ManualMails(ApplicationDbContext db) => db.Set<ManualNotificationMailDelivery>();

    async Task<int> RunManualMailAsync(CancellationToken ct)
    {
        List<(string Id, string Claim)> claimed;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            await SweepManualMailAsync(db, now, ct);
            claimed = await ClaimManualMailAsync(db, now, ct);
        }
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = EventMailConcurrency, CancellationToken = ct }, async (item, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await ProcessManualMailAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), item.Id, item.Claim, token);
        });
        return claimed.Count;
    }

    static async Task SweepManualMailAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        await ManualMails(db).Where(d => d.Status == Pending && d.Expires <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, Expired), ct);
        await ManualMails(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, Expired).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await ManualMails(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires > now && d.Attempts >= MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Failed).SetProperty(d => d.Error, "RetryLimit").SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await ManualMails(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires > now && d.Attempts < MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Pending).SetProperty(d => d.Error, "LeaseExpired").SetProperty(d => d.Due, now).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
    }

    static async Task<List<(string Id, string Claim)>> ClaimManualMailAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        var ids = await ManualMails(db).AsNoTracking().Where(d => d.Status == Pending && d.Due <= now && d.Expires > now && d.Attempts < MaxAttempts)
            .OrderBy(d => d.Due).ThenBy(d => d.RecipientId).Select(d => d.RecipientId).Take(EventMailClaimMax).ToListAsync(ct);
        var leaseEnd = now + LeaseSeconds;
        var result = new List<(string, string)>();
        foreach (var id in ids)
        {
            var claim = Guid.NewGuid().ToString("N");
            var changed = await ManualMails(db).Where(d => d.RecipientId == id && d.Status == Pending && d.Due <= now && d.Expires > now && d.Attempts < MaxAttempts)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Sending).SetProperty(d => d.Claim, claim)
                    .SetProperty(d => d.LeaseUntil, d => (long?)(d.Expires < leaseEnd ? d.Expires : leaseEnd)).SetProperty(d => d.Attempts, d => d.Attempts + 1), ct);
            if (changed == 1) result.Add((id, claim));
        }
        return result;
    }

    async Task ProcessManualMailAsync(ApplicationDbContext db, string id, string claim, CancellationToken ct)
    {
        var row = await ManualMails(db).AsNoTracking().SingleOrDefaultAsync(d => d.RecipientId == id && d.Status == Sending && d.Claim == claim, ct);
        if (row is null) return; // lease切れで他へ移った
        var (state, reason, email) = await VerifyManualMailAsync(db, row, clock.GetUtcNow(), ct);
        if (state is not null || email is null) { await FinishManualMailAsync(db, row, claim, state ?? Failed, reason, row.Due, null, 0, ct); return; }

        EmailSendOutcome outcome;
        try { outcome = await (mail ?? new DisabledEmailSender()).SendAsync(email, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // claimは残り、lease切れで回復する
        catch (Exception) { outcome = EmailSendOutcome.TransientFailure; } // 内容は記録しない

        var after = clock.GetUtcNow().ToUnixTimeSeconds();
        switch (outcome)
        {
            case EmailSendOutcome.Accepted: await FinishManualMailAsync(db, row, claim, Sent, null, row.Due, after, 0, ct); break;
            case EmailSendOutcome.NotConfigured: // 試行を消費しない。期限が来れば掃除で Cancelled（Expired）になる。成功にしない。
                await FinishManualMailAsync(db, row, claim, Pending, "NotConfigured", after + NotConfiguredRetrySeconds, null, -1, ct); break;
            case EmailSendOutcome.PermanentFailure: await FinishManualMailAsync(db, row, claim, Failed, "Permanent", row.Due, null, 0, ct); break;
            default: // Transient
                if (row.Attempts >= MaxAttempts) await FinishManualMailAsync(db, row, claim, Failed, "RetryLimit", row.Due, null, 0, ct);
                else
                {
                    var due = after + BackoffSeconds[Math.Min(row.Attempts, BackoffSeconds.Length) - 1];
                    if (due >= row.Expires) await FinishManualMailAsync(db, row, claim, Cancelled, "RetryWindow", row.Due, null, 0, ct);
                    else await FinishManualMailAsync(db, row, claim, Pending, "Transient", due, null, 0, ct);
                }
                break;
        }
    }

    // 送信直前の再確認。読取だけ。送れるときは State が null でメールを返す。
    static async Task<(string? State, string Reason, OutgoingEmail? Email)> VerifyManualMailAsync(ApplicationDbContext db, ManualNotificationMailDelivery row, DateTimeOffset now, CancellationToken ct)
    {
        var unix = now.ToUnixTimeSeconds();
        if (unix >= row.Expires) return (Cancelled, Expired, null);
        var recipient = await db.Set<ManualNotificationRecipient>().AsNoTracking().Where(r => r.Id == row.RecipientId).Select(r => new { r.UserId, r.OperationId, r.EventId }).SingleOrDefaultAsync(ct);
        if (recipient is null || !recipient.OperationId.StartsWith("mno:", StringComparison.Ordinal)) return (Cancelled, "Recipient", null); // ロールバックの知らせの操作には行を作らない設計。念のため送らない
        var operation = await db.Set<ManualNotificationOperation>().AsNoTracking().Where(o => o.Id == recipient.OperationId && o.EventId == recipient.EventId).Select(o => new { o.Subject, o.Body, o.ActorId }).SingleOrDefaultAsync(ct);
        var admission = await db.Set<ManualNotificationMailAdmission>().AsNoTracking().Where(a => a.OperationId == recipient.OperationId).Select(a => a.Mode).SingleOrDefaultAsync(ct);
        if (operation is null || admission is null) return (Cancelled, "Recipient", null);
        var user = await db.Users.AsNoTracking().Where(u => u.Id == recipient.UserId).Select(u => new { u.Enabled, u.EmailConfirmed, u.Email, u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || !user.Enabled || !user.EmailConfirmed || !ManualMailPlanner.UsableAddress(user.Email)) return (Cancelled, "User", null);
        // 本人が送信時点でも受け取りを有効にしていること（受付後に無効にした人へは送らない）。強制送付は、強制した管理者が今も権限を持つ間だけ本人の設定を無視する（権限を失っていれば本人の選択を尊重する）。
        var forced = admission == ManualMailPlanner.ModeForced && await ManualPushPlanner.ActorMayForceAsync(db, operation.ActorId, recipient.EventId, ct);
        if (!forced && !await db.Set<UserNotificationPreference>().AsNoTracking().AnyAsync(p => p.UserId == recipient.UserId && p.ManualMailOptedIn, ct)) return (Cancelled, ManualPushPlanner.OptedOut, null);
        var ev = await db.SessionEvents.AsNoTracking().Include(e => e.Phases).Include(e => e.Admins).SingleOrDefaultAsync(e => e.Id == recipient.EventId, ct);
        if (ev is null || !NotificationReader.IsVisible(ev, recipient.UserId, user.IsAdmin, now)) return (Cancelled, "NotVisible", null);
        try { return (null, "Send", ManualNotificationMailComposer.Compose(row.RecipientId, user.Email!, ev.Title, operation.Subject, operation.Body, forced)); }
        catch (ArgumentException) { return (Failed, "Payload", null); } // 件名・宛先に使えない値
    }

    // claim が一致する行だけを確定する。0行（lease切れで他へ移った）は何もしない。
    static Task<int> FinishManualMailAsync(ApplicationDbContext db, ManualNotificationMailDelivery row, string claim, string status, string? error, long due, long? sentAt, int attemptsDelta, CancellationToken ct) =>
        ManualMails(db).Where(d => d.RecipientId == row.RecipientId && d.Status == Sending && d.Claim == claim)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, status).SetProperty(d => d.Error, error).SetProperty(d => d.Due, due).SetProperty(d => d.SentAt, sentAt)
                .SetProperty(d => d.Attempts, d => d.Attempts + attemptsDelta).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
}
