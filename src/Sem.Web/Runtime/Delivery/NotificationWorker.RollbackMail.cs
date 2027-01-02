using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// ロールバック後の参加登録変更の知らせのメール（<c>EventRollbackMails</c>。T57 PR⑤）。開催・準備・開始のメール（<see cref="RunEventMailAsync"/>）と同じ流儀：期限切れ・lease切れの整理 → 期日の来た Pending を最大20件、
/// 1件ずつ条件付きUPDATEで claim（Sending・乱数Claim・lease120秒〔期限を超えない〕・Attempts＋1）→ トランザクションの外で最大5並列に再確認＋送信 → claim が一致する行だけを確定。
/// Status は Pending／Sending／Sent／Cancelled／Failed、理由は <c>Error</c> の固定語だけ。期限は実行から24時間（<see cref="EventRollbackRunner.MailWindowSeconds"/>）。
/// <b>強制の知らせ</b>：本人のメール設定・Push設定・オプトアウト・全体スイッチを見ない（業務メールと同じ）。見るのは、期限内（<c>Expired</c>）／利用者が<b>送信時点でも</b>有効かつメール確認済みでアドレスがある（<c>User</c>）／
/// イベントの存在だけ（<c>NotVisible</c>。表示権限は見ない：Q36=A）。満たさなければ送らず Cancelled。宛先は<b>送信時点の</b>確認済みアドレス（保存しない）。
/// 結果：Accepted＝Sent／NotConfigured＝試行を消費せず1分後へ（成功にしない。SMTP未設定の間は期限まで繰り返し、期限で Cancelled＝<c>Expired</c>）／Transient＝1・5・15・60分後へ再試行（試行5回で Failed＝<c>RetryLimit</c>、期限を超えるなら Cancelled＝<c>RetryWindow</c>）／Permanent＝Failed。
/// 結果不明（lease切れ）は再送を許容する（受理の重複はあり得る。Message-ID は同じ）。宛先・件名・本文・理由はログ・監査・例外・保存列へ出さない（このクラスはログを書かない）。時刻は <see cref="TimeProvider"/> だけ。
/// </summary>
public sealed partial class NotificationWorker
{
    static IQueryable<EventRollbackMail> RollbackMails(ApplicationDbContext db) => db.Set<EventRollbackMail>();

    async Task<int> RunRollbackMailAsync(CancellationToken ct)
    {
        List<(string Id, string Claim)> claimed;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            await SweepRollbackMailAsync(db, now, ct);
            claimed = await ClaimRollbackMailAsync(db, now, ct);
        }
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = EventMailConcurrency, CancellationToken = ct }, async (item, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await ProcessRollbackMailAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), item.Id, item.Claim, token);
        });
        return claimed.Count;
    }

    static async Task SweepRollbackMailAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        await RollbackMails(db).Where(d => d.Status == Pending && d.Expires <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, Expired), ct);
        await RollbackMails(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, Expired).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await RollbackMails(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires > now && d.Attempts >= MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Failed).SetProperty(d => d.Error, "RetryLimit").SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await RollbackMails(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires > now && d.Attempts < MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Pending).SetProperty(d => d.Error, "LeaseExpired").SetProperty(d => d.Due, now).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
    }

    static async Task<List<(string Id, string Claim)>> ClaimRollbackMailAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        var ids = await RollbackMails(db).AsNoTracking().Where(d => d.Status == Pending && d.Due <= now && d.Expires > now && d.Attempts < MaxAttempts)
            .OrderBy(d => d.Due).ThenBy(d => d.Id).Select(d => d.Id).Take(EventMailClaimMax).ToListAsync(ct);
        var leaseEnd = now + LeaseSeconds;
        var result = new List<(string, string)>();
        foreach (var id in ids)
        {
            var claim = Guid.NewGuid().ToString("N");
            var changed = await RollbackMails(db).Where(d => d.Id == id && d.Status == Pending && d.Due <= now && d.Expires > now && d.Attempts < MaxAttempts)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Sending).SetProperty(d => d.Claim, claim)
                    .SetProperty(d => d.LeaseUntil, d => (long?)(d.Expires < leaseEnd ? d.Expires : leaseEnd)).SetProperty(d => d.Attempts, d => d.Attempts + 1), ct);
            if (changed == 1) result.Add((id, claim));
        }
        return result;
    }

    async Task ProcessRollbackMailAsync(ApplicationDbContext db, string id, string claim, CancellationToken ct)
    {
        var row = await RollbackMails(db).AsNoTracking().SingleOrDefaultAsync(d => d.Id == id && d.Status == Sending && d.Claim == claim, ct);
        if (row is null) return; // lease切れで他へ移った
        var (state, reason, email) = await VerifyRollbackMailAsync(db, row, clock.GetUtcNow(), ct);
        if (state is not null || email is null) { await FinishRollbackMailAsync(db, row, claim, state ?? Failed, reason, row.Due, null, 0, ct); return; }

        EmailSendOutcome outcome;
        try { outcome = await (mail ?? new DisabledEmailSender()).SendAsync(email, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // claimは残り、lease切れで回復する
        catch (Exception) { outcome = EmailSendOutcome.TransientFailure; } // 内容は記録しない

        var after = clock.GetUtcNow().ToUnixTimeSeconds();
        switch (outcome)
        {
            case EmailSendOutcome.Accepted: await FinishRollbackMailAsync(db, row, claim, Sent, null, row.Due, after, 0, ct); break;
            case EmailSendOutcome.NotConfigured: // 試行を消費しない。期限が来れば掃除で Cancelled（Expired）になる。成功にしない。
                await FinishRollbackMailAsync(db, row, claim, Pending, "NotConfigured", after + NotConfiguredRetrySeconds, null, -1, ct); break;
            case EmailSendOutcome.PermanentFailure: await FinishRollbackMailAsync(db, row, claim, Failed, "Permanent", row.Due, null, 0, ct); break;
            default: // Transient
                if (row.Attempts >= MaxAttempts) await FinishRollbackMailAsync(db, row, claim, Failed, "RetryLimit", row.Due, null, 0, ct);
                else
                {
                    var due = after + BackoffSeconds[Math.Min(row.Attempts, BackoffSeconds.Length) - 1];
                    if (due >= row.Expires) await FinishRollbackMailAsync(db, row, claim, Cancelled, "RetryWindow", row.Due, null, 0, ct);
                    else await FinishRollbackMailAsync(db, row, claim, Pending, "Transient", due, null, 0, ct);
                }
                break;
        }
    }

    // 送信直前の再確認。読取だけ。送れるときは State が null でメールを返す。強制の知らせなので、本人の通知設定（オプトアウト等）は見ない。
    static async Task<(string? State, string Reason, OutgoingEmail? Email)> VerifyRollbackMailAsync(ApplicationDbContext db, EventRollbackMail row, DateTimeOffset now, CancellationToken ct)
    {
        if (now.ToUnixTimeSeconds() >= row.Expires) return (Cancelled, Expired, null);
        var user = await db.Users.AsNoTracking().Where(u => u.Id == row.UserId).Select(u => new { u.Enabled, u.EmailConfirmed, u.Email, u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || !user.Enabled || !user.EmailConfirmed || string.IsNullOrWhiteSpace(user.Email)) return (Cancelled, "User", null);
        var ev = await db.SessionEvents.AsNoTracking().Include(e => e.Phases).Include(e => e.Admins).SingleOrDefaultAsync(e => e.Id == row.EventId, ct);
        // Q36=A：ロールバックの知らせは、結果としてイベントが一般の参加者に見えなくなる場合（公開前へ戻す等）も影響を受けた人へ送る。表示権限（IsVisible）は見ない（イベントが無ければ送らない）。
        // イベント名は EventRollbackMailComposer が CleanTitle（制御文字除去・40字）で整える。
        if (ev is null) return (Cancelled, "NotVisible", null);
        try { return (null, "Send", EventRollbackMailComposer.Compose(row.Id, user.Email, ev.Title, row.ChangedAt, await ServiceName.ForMessagesAsync(db, ct))); }
        catch (ArgumentException) { return (Failed, "Payload", null); } // 件名・宛先に使えない値
    }

    // claim が一致する行だけを確定する。0行（lease切れで他へ移った）は何もしない。
    static Task<int> FinishRollbackMailAsync(ApplicationDbContext db, EventRollbackMail row, string claim, string status, string? error, long due, long? sentAt, int attemptsDelta, CancellationToken ct) =>
        RollbackMails(db).Where(d => d.Id == row.Id && d.Status == Sending && d.Claim == claim)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, status).SetProperty(d => d.Error, error).SetProperty(d => d.Due, due).SetProperty(d => d.SentAt, sentAt)
                .SetProperty(d => d.Attempts, d => d.Attempts + attemptsDelta).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
}
