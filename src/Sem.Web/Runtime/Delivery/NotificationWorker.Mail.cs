using System.Globalization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 登録・解除メール（<c>BusinessNotifications</c>。WP25 PR⑩）の送信。<see cref="RunOnceAsync"/> の周期の末尾で、Push と同じ流儀：lease切れの整理 → 期日の来た Pending を最大20件、1件ずつ条件付きUPDATEで claim
/// （Sending・乱数Claim・LeaseUntil＝120秒後・Attempts＋1）→ トランザクションの外で最大5並列に再確認＋送信 → claim が一致する行だけを確定。Status は Pending／Sending／Sent／Cancelled／Failed、理由は <c>Error</c> の固定語だけ。
/// 再確認（送信直前。読取だけ。満たさなければ送らず Cancelled）：期限内（<see cref="MailWindowSeconds"/>＝作成から24時間。超えたら Failed＝<c>Expired</c>）／操作記録が現在もあり Kind・対象者・イベントが一致（<c>Operation</c>）／
/// 利用者が有効かつメール確認済み（<c>User</c>）／宛先メールが積んだときから変わっていない（<c>EmailChanged</c>）。復号できない・形が違う payload は Failed（<c>Payload</c>）。
/// 結果：Accepted＝Sent／NotConfigured＝試行を消費せず1分後へ（<b>成功にしない</b>。SMTP未設定の間は Pending のまま、期限で Failed＝<c>Expired</c>）／Transient＝1・5・15・60分後へ再試行（試行5回で Failed＝<c>RetryLimit</c>、期限を超えるなら Failed＝<c>RetryWindow</c>）／Permanent＝Failed。
/// 再試行でも Message-ID は同じ（<see cref="SemMessageId"/>。用途と通知Idから決まる）。結果不明（lease切れ）は再送を許容する（受理の重複はあり得る）。送信器が例外を投げたときは Transient として扱う。
/// 宛先・件名・本文・理由はログ・監査・例外・保存列（Error含む）へ出さない（このクラスはログを書かない）。時刻は <see cref="TimeProvider"/> だけ。
/// </summary>
public sealed partial class NotificationWorker
{
    public const int MailClaimMax = 20, MailConcurrency = 5, MailWindowSeconds = 24 * 3600;
    const string Sent = "Sent";

    static IQueryable<BusinessNotification> Mails(ApplicationDbContext db) => db.BusinessNotifications;

    async Task<int> RunMailAsync(CancellationToken ct)
    {
        List<(string Id, string Claim)> claimed;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            await SweepMailAsync(db, now, ct);
            await BusinessMailAggregation.RunAsync(scopes, clock, ct); // 同じイベント・本人・グループの操作を1通へまとめる（QNT32〜35）
            claimed = await ClaimMailAsync(db, now, ct);
        }
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = MailConcurrency, CancellationToken = ct }, async (item, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await ProcessMailAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>(), item.Id, item.Claim, token);
        });
        return claimed.Count;
    }

    // lease切れの Sending の整理（条件付きの1文）。試行が上限なら Failed、そうでなければ Pending へ戻す（期限は claim 後の再確認で見る）。
    static async Task SweepMailAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        await Mails(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Attempts >= MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Failed).SetProperty(d => d.Error, "RetryLimit").SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await Mails(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Attempts < MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Pending).SetProperty(d => d.Error, "LeaseExpired").SetProperty(d => d.Due, now).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
    }

    static async Task<List<(string Id, string Claim)>> ClaimMailAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        var ids = await Mails(db).AsNoTracking().Where(d => d.Status == Pending && d.Due <= now && d.Attempts < MaxAttempts)
            .OrderBy(d => d.Due).ThenBy(d => d.Id).Select(d => d.Id).Take(MailClaimMax).ToListAsync(ct);
        var result = new List<(string, string)>();
        foreach (var id in ids)
        {
            var claim = Guid.NewGuid().ToString("N");
            var changed = await Mails(db).Where(d => d.Id == id && d.Status == Pending && d.Due <= now && d.Attempts < MaxAttempts)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Sending).SetProperty(d => d.Claim, claim).SetProperty(d => d.LeaseUntil, (long?)(now + LeaseSeconds)).SetProperty(d => d.Attempts, d => d.Attempts + 1), ct);
            if (changed == 1) result.Add((id, claim));
        }
        return result;
    }

    async Task ProcessMailAsync(ApplicationDbContext db, IDataProtectionProvider protection, string id, string claim, CancellationToken ct)
    {
        var row = await Mails(db).AsNoTracking().SingleOrDefaultAsync(d => d.Id == id && d.Status == Sending && d.Claim == claim, ct);
        if (row is null) return; // lease切れで他へ移った
        var now = clock.GetUtcNow();
        var (state, reason, email) = await VerifyMailAsync(db, protection, row, now, ct);
        if (state is not null || email is null) { await FinishMailAsync(db, row, claim, state ?? Failed, reason, row.Due, null, 0, ct); return; }

        EmailSendOutcome outcome;
        try { outcome = await (mail ?? new DisabledEmailSender()).SendAsync(email, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // claimは残り、lease切れで回復する
        catch (Exception) { outcome = EmailSendOutcome.TransientFailure; } // 送信器の想定外の失敗は再試行できる失敗として扱う（内容は記録しない）

        var after = clock.GetUtcNow().ToUnixTimeSeconds();
        switch (outcome)
        {
            case EmailSendOutcome.Accepted: await FinishMailAsync(db, row, claim, Sent, null, row.Due, after, 0, ct); break;
            case EmailSendOutcome.NotConfigured: // 試行を消費しない。作成から24時間で打ち切る（Expired）。
                await FinishMailAsync(db, row, claim, Pending, "NotConfigured", after + NotConfiguredRetrySeconds, null, -1, ct); break;
            case EmailSendOutcome.PermanentFailure: await FinishMailAsync(db, row, claim, Failed, "Permanent", row.Due, null, 0, ct); break;
            default: // Transient
                if (row.Attempts >= MaxAttempts) await FinishMailAsync(db, row, claim, Failed, "RetryLimit", row.Due, null, 0, ct);
                else
                {
                    var due = after + BackoffSeconds[Math.Min(row.Attempts, BackoffSeconds.Length) - 1];
                    if (due >= CreatedUnix(row) + MailWindowSeconds) await FinishMailAsync(db, row, claim, Failed, "RetryWindow", row.Due, null, 0, ct);
                    else await FinishMailAsync(db, row, claim, Pending, "Transient", due, null, 0, ct);
                }
                break;
        }
    }

    static long CreatedUnix(BusinessNotification row) =>
        DateTimeOffset.TryParse(row.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.ToUnixTimeSeconds() : 0;

    // 送信直前の再確認。読取だけ。送れるときは State が null でメールを返す。
    static async Task<(string? State, string Reason, OutgoingEmail? Email)> VerifyMailAsync(ApplicationDbContext db, IDataProtectionProvider protection, BusinessNotification row, DateTimeOffset now, CancellationToken ct)
    {
        if (now.ToUnixTimeSeconds() >= CreatedUnix(row) + MailWindowSeconds) return (Failed, Expired, null);
        if (!await db.RegistrationOperations.AsNoTracking().AnyAsync(o => o.Id == row.Id && o.Kind == row.Kind && o.SubjectId == row.UserId && o.EventId == row.EventId, ct)) return (Cancelled, "Operation", null);
        var user = await db.Users.AsNoTracking().Where(u => u.Id == row.UserId).Select(u => new { u.Enabled, u.EmailConfirmed, u.Email }).SingleOrDefaultAsync(ct);
        if (user is null || !user.Enabled || !user.EmailConfirmed || string.IsNullOrWhiteSpace(user.Email)) return (Cancelled, "User", null);
        var payload = BusinessMailOutbox.Open(protection.CreateProtector(BusinessMailOutbox.ProtectorPurpose), row.ProtectedPayload);
        if (payload is null) return (Failed, "Payload", null);
        if (!string.Equals(payload.To, user.Email, StringComparison.OrdinalIgnoreCase)) return (Cancelled, "EmailChanged", null);
        if (!BusinessMailOutbox.IsProxyGroup(row.Kind, payload) && !(await NoticeDeliveryPlanner.WantedAsync(db, "registration", row.UserId, ct)).Mail) return (Cancelled, "MailOff", null); // 送る時点の設定（QNT35）
        try
        {
            var (template, common) = await MailTemplateStore.LoadAsync(db, MailTemplateValues.ForBusiness(row.Kind, payload).KindId, ct); // 読取だけ。読めなければ既定
            return (null, "Send", BusinessMailComposer.Compose(row.Id, row.Kind, payload, template, common));
        }
        catch (ArgumentException) { return (Failed, "Payload", null); } // 件名・宛先に使えない値
    }

    // claim が一致する行だけを確定する。0行（lease切れで他へ移った）は何もしない。
    static Task<int> FinishMailAsync(ApplicationDbContext db, BusinessNotification row, string claim, string status, string? error, long due, long? sentAt, int attemptsDelta, CancellationToken ct) =>
        Mails(db).Where(d => d.Id == row.Id && d.Status == Sending && d.Claim == claim)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, status).SetProperty(d => d.Error, error).SetProperty(d => d.Due, due).SetProperty(d => d.SentAt, sentAt)
                .SetProperty(d => d.Attempts, d => d.Attempts + attemptsDelta).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
}
