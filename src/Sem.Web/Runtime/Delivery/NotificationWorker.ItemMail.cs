using System.Globalization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 観覧の確定・キャンセル待ち・観覧の取り消し・参加の取り消し申請の受付のメール（<c>RegistrationMailItems</c>）の送信。<see cref="BusinessMailAggregation"/> が1通へまとめたあとの Pending を、
/// 登録・解除メール（<c>NotificationWorker.Mail.cs</c>）と同じ流儀で送る：lease切れの整理 → 期日の来た Pending を最大20件 claim → 再確認＋送信（最大5並列）→ claim が一致する行だけ確定。
/// 再確認（読取だけ）：期限内（作成から24時間。超えたら Failed＝<c>Expired</c>）／利用者が有効かつメール確認済み／宛先が積んだときから変わっていない／送る時点の設定（registration）でメールがオン。
/// 結果の扱いは登録・解除メールと同じ（NotConfigured は試行を消費せず1分後へ・成功にしない）。宛先・件名・本文は保存列・ログへ出さない。
/// </summary>
public sealed partial class NotificationWorker
{
    async Task<int> RunItemMailAsync(CancellationToken ct)
    {
        List<(string Id, string Claim)> claimed;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            await db.RegistrationMailItems.Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Attempts >= MaxAttempts)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Failed).SetProperty(d => d.Error, "RetryLimit").SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
            await db.RegistrationMailItems.Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Attempts < MaxAttempts)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Pending).SetProperty(d => d.Error, "LeaseExpired").SetProperty(d => d.Due, now).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
            claimed = [];
            var ids = await db.RegistrationMailItems.AsNoTracking().Where(d => d.Status == Pending && d.Due <= now && d.Attempts < MaxAttempts)
                .OrderBy(d => d.Due).ThenBy(d => d.Id).Select(d => d.Id).Take(MailClaimMax).ToListAsync(ct);
            foreach (var id in ids)
            {
                var claim = Guid.NewGuid().ToString("N");
                var changed = await db.RegistrationMailItems.Where(d => d.Id == id && d.Status == Pending && d.Due <= now && d.Attempts < MaxAttempts)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Sending).SetProperty(d => d.Claim, claim).SetProperty(d => d.LeaseUntil, (long?)(now + LeaseSeconds)).SetProperty(d => d.Attempts, d => d.Attempts + 1), ct);
                if (changed == 1) claimed.Add((id, claim));
            }
        }
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = MailConcurrency, CancellationToken = ct }, async (item, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await ProcessItemMailAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>(), item.Id, item.Claim, token);
        });
        return claimed.Count;
    }

    async Task ProcessItemMailAsync(ApplicationDbContext db, IDataProtectionProvider protection, string id, string claim, CancellationToken ct)
    {
        var row = await db.RegistrationMailItems.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id && d.Status == Sending && d.Claim == claim, ct);
        if (row is null) return; // lease切れで他へ移った
        var now = clock.GetUtcNow();
        var (state, reason, email) = await VerifyItemMailAsync(db, protection, row, now, ct);
        if (state is not null || email is null) { await FinishItemMailAsync(db, row, claim, state ?? Failed, reason, row.Due, null, 0, ct); return; }

        EmailSendOutcome outcome;
        try { outcome = await (mail ?? new DisabledEmailSender()).SendAsync(email, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { outcome = EmailSendOutcome.TransientFailure; }

        var after = clock.GetUtcNow().ToUnixTimeSeconds();
        switch (outcome)
        {
            case EmailSendOutcome.Accepted: await FinishItemMailAsync(db, row, claim, Sent, null, row.Due, after, 0, ct); break;
            case EmailSendOutcome.NotConfigured: await FinishItemMailAsync(db, row, claim, Pending, "NotConfigured", after + NotConfiguredRetrySeconds, null, -1, ct); break;
            case EmailSendOutcome.PermanentFailure: await FinishItemMailAsync(db, row, claim, Failed, "Permanent", row.Due, null, 0, ct); break;
            default:
                if (row.Attempts >= MaxAttempts) await FinishItemMailAsync(db, row, claim, Failed, "RetryLimit", row.Due, null, 0, ct);
                else
                {
                    var due = after + BackoffSeconds[Math.Min(row.Attempts, BackoffSeconds.Length) - 1];
                    if (due >= ItemCreatedUnix(row) + MailWindowSeconds) await FinishItemMailAsync(db, row, claim, Failed, "RetryWindow", row.Due, null, 0, ct);
                    else await FinishItemMailAsync(db, row, claim, Pending, "Transient", due, null, 0, ct);
                }
                break;
        }
    }

    static long ItemCreatedUnix(RegistrationMailItem row) =>
        DateTimeOffset.TryParse(row.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.ToUnixTimeSeconds() : 0;

    static async Task<(string? State, string Reason, OutgoingEmail? Email)> VerifyItemMailAsync(ApplicationDbContext db, IDataProtectionProvider protection, RegistrationMailItem row, DateTimeOffset now, CancellationToken ct)
    {
        if (now.ToUnixTimeSeconds() >= ItemCreatedUnix(row) + MailWindowSeconds) return (Failed, Expired, null);
        var user = await db.Users.AsNoTracking().Where(u => u.Id == row.UserId).Select(u => new { u.Enabled, u.EmailConfirmed, u.Email }).SingleOrDefaultAsync(ct);
        if (user is null || !user.Enabled || !user.EmailConfirmed || string.IsNullOrWhiteSpace(user.Email)) return (Cancelled, "User", null);
        var payload = BusinessMailOutbox.Open(protection.CreateProtector(BusinessMailOutbox.ProtectorPurpose), row.ProtectedPayload);
        if (payload is null) return (Failed, "Payload", null);
        if (!string.Equals(payload.To, user.Email, StringComparison.OrdinalIgnoreCase)) return (Cancelled, "EmailChanged", null);
        if (!(await NoticeDeliveryPlanner.WantedAsync(db, "registration", row.UserId, ct)).Mail) return (Cancelled, "MailOff", null);
        try
        {
            var (template, common) = await MailTemplateStore.LoadAsync(db, MailTemplateValues.ForItem(row.Kind, payload, "").KindId, ct); // 読取だけ。読めなければ既定
            return (null, "Send", RegistrationMailComposer.Compose(row.Id, row.Kind, payload, template, common));
        }
        catch (ArgumentException) { return (Failed, "Payload", null); }
    }

    static Task<int> FinishItemMailAsync(ApplicationDbContext db, RegistrationMailItem row, string claim, string status, string? error, long due, long? sentAt, int attemptsDelta, CancellationToken ct) =>
        db.RegistrationMailItems.Where(d => d.Id == row.Id && d.Status == Sending && d.Claim == claim)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, status).SetProperty(d => d.Error, error).SetProperty(d => d.Due, due).SetProperty(d => d.SentAt, sentAt)
                .SetProperty(d => d.Attempts, d => d.Attempts + attemptsDelta).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
}
