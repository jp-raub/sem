using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 管理者向け日次ダイジェスト（<c>DailyDigestMails</c>。WP25 PR⑪）の作成と送信。同じ周期の末尾で、(1) <see cref="DailyDigestPlanner"/> が送信日 08:00 JST 以降に Run と Mail を作り、(2) 登録・解除メールと同じ流儀（claim／lease／再確認／確定）で送る。
/// 再確認（読取だけ。満たさなければ送らない）：期限内（送信日の 24:00 JST。超えたら Failed＝<c>Expired</c>）／宛先が現在も有効かつメール確認済み（<c>User</c>）／全体管理者または担当管理者のまま（<c>Role</c>）／対象日の成功した登録・解除が現在も1件以上（<c>Empty</c>）／日次ダイジェストをオプトアウトしていない（<c>OptedOut</c>＝Cancelled＝スキップとして記録。UserNotificationPreferences）。
/// 宛先は送信時点の確認済みメール（送信行に宛先の列は無い＝積んだ時点との比較はしない。メール変更後は再確認済みのときだけ新しい宛先へ送る）。結果と再試行は登録・解除メールと同じ（Accepted＝Sent／NotConfigured＝成功にせず1分後・期限でFailed／Transient＝バックオフ・5回で打切り／Permanent＝Failed）。
/// 宛先・件名・本文・イベント名はログ・監査・例外・保存列へ出さない（<c>Error</c> は固定語だけ）。時刻は <see cref="TimeProvider"/> だけ。
/// </summary>
public sealed partial class NotificationWorker
{
    static IQueryable<DailyDigestMail> Digests(ApplicationDbContext db) => db.DailyDigestMails;

    async Task<int> RunDigestAsync(CancellationToken ct)
    {
        await DailyDigestPlanner.RunAsync(scopes, clock, ct);
        List<(string Id, string Claim)> claimed;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            await SweepDigestAsync(db, now, ct);
            claimed = await ClaimDigestAsync(db, now, ct);
        }
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = MailConcurrency, CancellationToken = ct }, async (item, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await ProcessDigestAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), item.Id, item.Claim, token);
        });
        return claimed.Count;
    }

    static async Task SweepDigestAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        await Digests(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Attempts >= MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Failed).SetProperty(d => d.Error, "RetryLimit").SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await Digests(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Attempts < MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Pending).SetProperty(d => d.Error, "LeaseExpired").SetProperty(d => d.Due, now).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
    }

    static async Task<List<(string Id, string Claim)>> ClaimDigestAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        var ids = await Digests(db).AsNoTracking().Where(d => d.Status == Pending && d.Due <= now && d.Attempts < MaxAttempts)
            .OrderBy(d => d.Due).ThenBy(d => d.Id).Select(d => d.Id).Take(MailClaimMax).ToListAsync(ct);
        var result = new List<(string, string)>();
        foreach (var id in ids)
        {
            var claim = Guid.NewGuid().ToString("N");
            var changed = await Digests(db).Where(d => d.Id == id && d.Status == Pending && d.Due <= now && d.Attempts < MaxAttempts)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Sending).SetProperty(d => d.Claim, claim).SetProperty(d => d.LeaseUntil, (long?)(now + LeaseSeconds)).SetProperty(d => d.Attempts, d => d.Attempts + 1), ct);
            if (changed == 1) result.Add((id, claim));
        }
        return result;
    }

    async Task ProcessDigestAsync(ApplicationDbContext db, string id, string claim, CancellationToken ct)
    {
        var row = await Digests(db).AsNoTracking().SingleOrDefaultAsync(d => d.Id == id && d.Status == Sending && d.Claim == claim, ct);
        if (row is null) return; // lease切れで他へ移った
        var (state, reason, email) = await VerifyDigestAsync(db, row, clock.GetUtcNow(), ct);
        if (state is not null || email is null) { await FinishDigestAsync(db, row, claim, state ?? Failed, reason, row.Due, null, 0, ct); return; }

        EmailSendOutcome outcome;
        try { outcome = await (mail ?? new DisabledEmailSender()).SendAsync(email, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // claimは残り、lease切れで回復する
        catch (Exception) { outcome = EmailSendOutcome.TransientFailure; } // 内容は記録しない

        var after = clock.GetUtcNow().ToUnixTimeSeconds();
        var deadline = DailyDigestPlanner.DeadlineOf(row.Day);
        switch (outcome)
        {
            case EmailSendOutcome.Accepted: await FinishDigestAsync(db, row, claim, Sent, null, row.Due, after, 0, ct); break;
            case EmailSendOutcome.NotConfigured: // 試行を消費しない。期限で Failed＝Expired（遅れて送らない）。
                await FinishDigestAsync(db, row, claim, Pending, "NotConfigured", after + NotConfiguredRetrySeconds, null, -1, ct); break;
            case EmailSendOutcome.PermanentFailure: await FinishDigestAsync(db, row, claim, Failed, "Permanent", row.Due, null, 0, ct); break;
            default: // Transient
                if (row.Attempts >= MaxAttempts) await FinishDigestAsync(db, row, claim, Failed, "RetryLimit", row.Due, null, 0, ct);
                else
                {
                    var due = after + BackoffSeconds[Math.Min(row.Attempts, BackoffSeconds.Length) - 1];
                    if (due >= deadline) await FinishDigestAsync(db, row, claim, Failed, "RetryWindow", row.Due, null, 0, ct);
                    else await FinishDigestAsync(db, row, claim, Pending, "Transient", due, null, 0, ct);
                }
                break;
        }
    }

    // 送信直前の再確認。読取だけ。送れるときは State が null でメールを返す。
    static async Task<(string? State, string Reason, OutgoingEmail? Email)> VerifyDigestAsync(ApplicationDbContext db, DailyDigestMail row, DateTimeOffset now, CancellationToken ct)
    {
        if (now.ToUnixTimeSeconds() >= DailyDigestPlanner.DeadlineOf(row.Day)) return (Failed, Expired, null);
        var user = await db.Users.AsNoTracking().Where(u => u.Id == row.UserId).Select(u => new { u.Enabled, u.EmailConfirmed, u.Email, u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || !user.Enabled || !user.EmailConfirmed || string.IsNullOrWhiteSpace(user.Email)) return (Cancelled, "User", null);
        var isAdmin = user.IsAdmin || await db.Set<EventAdmin>().AsNoTracking().AnyAsync(a => a.UserId == row.UserId, ct);
        if (!isAdmin) return (Cancelled, "Role", null);
        // 日次ダイジェストをオプトアウトした管理者へは送らない（送った扱いにしない。Cancelled＝スキップとして記録。行が無い＝受け取る）。
        if (await db.Set<UserNotificationPreference>().AsNoTracking().AnyAsync(p => p.UserId == row.UserId && p.DailyDigestOptedOut, ct)) return (Cancelled, "OptedOut", null);
        var lines = await DailyDigestPlanner.LinesAsync(db, await DailyDigestPlanner.TallyAsync(db, row.Day, ct), row.UserId, user.IsAdmin, ct);
        if (lines.Count == 0) return (Cancelled, "Empty", null);
        try
        {
            var (template, common) = await MailTemplateStore.LoadAsync(db, user.IsAdmin ? MailTemplateCatalog.DigestDailyGlobal : MailTemplateCatalog.DigestDaily, ct); // 読取だけ。読めなければ既定。全体管理者向けとイベント管理者向けで文面が別
            return (null, "Send", DailyDigestComposer.Compose(row.Id, row.Day, user.Email, lines, template, common, user.IsAdmin));
        }
        catch (ArgumentException) { return (Failed, "Payload", null); } // 件名・宛先に使えない値
    }

    static Task<int> FinishDigestAsync(ApplicationDbContext db, DailyDigestMail row, string claim, string status, string? error, long due, long? sentAt, int attemptsDelta, CancellationToken ct) =>
        Digests(db).Where(d => d.Id == row.Id && d.Status == Sending && d.Claim == claim)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, status).SetProperty(d => d.Error, error).SetProperty(d => d.Due, due).SetProperty(d => d.SentAt, sentAt)
                .SetProperty(d => d.Attempts, d => d.Attempts + attemptsDelta).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
}
