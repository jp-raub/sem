using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 受信箱の通知のメール・Push配信（<c>NoticeDeliveries</c>。管理者向け通知の配信 <c>AdminNotificationDeliveries</c> を、種類を限定せず一般化したもの）。流儀は同じ：期限切れ・lease切れの整理 →
/// 期日の来た Pending を最大20件、1件ずつ条件付きUPDATEで claim → トランザクションの外で最大5並列に再確認＋送信 → claim が一致する行だけを確定。
/// Pushに載せるのは種類ごとの固定文だけ（<see cref="PushMessageContent.ForKind"/>。イベント名・日時・利用者名は載せない）。端末は送信時点で有効なものから組み立てる（保存しない）。
/// <b>再確認</b>（読取だけ。満たさなければ送らず Cancelled）：期限内（<c>Expired</c>）／経路がPush（<c>Channel</c>。メールは未接続）／受信箱の通知が現在もあり宛先が同じ（<c>Message</c>）／宛先が有効・メール確認済み（<c>User</c>）／
/// 本人が<b>送信時点でも</b>その種類のPushを有効にしている（<c>OptedOut</c>）／有効な端末（SecurityStamp一致・セッション未失効・<c>ExcludeSessionHash</c> のセッションではない）が1台以上（<c>NoDevice</c>）。
/// 結果の扱いは管理者向けと同じ（Accepted→Sent／NotConfigured→試行を消費せず1分後／Transient→再試行／Permanent・Gone→Failed）。期限は10分。
/// </summary>
public sealed partial class NotificationWorker
{
    static IQueryable<NoticeDelivery> NoticeRows(ApplicationDbContext db) => db.Set<NoticeDelivery>();

    sealed record NoticeVerdict(string? State, string Reason, List<AdminDevice>? Devices = null, string? Email = null, string Title = "", string Body = "");

    async Task<int> RunNoticeAsync(CancellationToken ct)
    {
        List<(string Id, string Channel, string Claim)> claimed;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            await SweepNoticeAsync(db, now, ct);
            claimed = await ClaimNoticeAsync(db, now, ct);
        }
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = AdminNoticeConcurrency, CancellationToken = ct }, async (item, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await ProcessNoticeAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), scope.ServiceProvider.GetService<IDataProtectionProvider>(), item.Id, item.Channel, item.Claim, token);
        });
        return claimed.Count;
    }

    static async Task SweepNoticeAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        await NoticeRows(db).Where(d => d.Status == Pending && d.Expires <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, Expired), ct);
        await NoticeRows(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, Expired).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await NoticeRows(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires > now && d.Attempts >= MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Failed).SetProperty(d => d.Error, "RetryLimit").SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await NoticeRows(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires > now && d.Attempts < MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Pending).SetProperty(d => d.Error, "LeaseExpired").SetProperty(d => d.Due, now).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
    }

    static async Task<List<(string Id, string Channel, string Claim)>> ClaimNoticeAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        var keys = await NoticeRows(db).AsNoTracking().Where(d => d.Status == Pending && d.Due <= now && d.Expires > now && d.Attempts < MaxAttempts)
            .OrderBy(d => d.Due).ThenBy(d => d.MessageId).ThenBy(d => d.Channel).Select(d => new { d.MessageId, d.Channel }).Take(AdminNoticeClaimMax).ToListAsync(ct);
        var leaseEnd = now + LeaseSeconds;
        var result = new List<(string, string, string)>();
        foreach (var k in keys)
        {
            var claim = Guid.NewGuid().ToString("N");
            var changed = await NoticeRows(db).Where(d => d.MessageId == k.MessageId && d.Channel == k.Channel && d.Status == Pending && d.Due <= now && d.Expires > now && d.Attempts < MaxAttempts)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Sending).SetProperty(d => d.Claim, claim)
                    .SetProperty(d => d.LeaseUntil, d => (long?)(d.Expires < leaseEnd ? d.Expires : leaseEnd)).SetProperty(d => d.Attempts, d => d.Attempts + 1), ct);
            if (changed == 1) result.Add((k.MessageId, k.Channel, claim));
        }
        return result;
    }

    async Task ProcessNoticeAsync(ApplicationDbContext db, IDataProtectionProvider? protection, string id, string channel, string claim, CancellationToken ct)
    {
        var row = await NoticeRows(db).AsNoTracking().SingleOrDefaultAsync(d => d.MessageId == id && d.Channel == channel && d.Status == Sending && d.Claim == claim, ct);
        if (row is null) return; // lease切れで他へ移った
        var verdict = await VerifyNoticeAsync(db, row, clock.GetUtcNow(), ct);
        if (verdict.State is not null) { await FinishNoticeAsync(db, row, claim, verdict.State, verdict.Reason, row.Due, null, 0, ct); return; }

        var outcome = row.Channel == NoticeDeliveryPlanner.Mail ? await SendNoticeMailAsync(db, row, verdict, ct) : await SendNoticePushAsync(db, protection, row, verdict.Devices!, ct);
        var after = clock.GetUtcNow().ToUnixTimeSeconds();
        switch (outcome)
        {
            case "Accepted": await FinishNoticeAsync(db, row, claim, Sent, null, row.Due, after, 0, ct); break;
            case "NotConfigured": await FinishNoticeAsync(db, row, claim, Pending, "NotConfigured", after + NotConfiguredRetrySeconds, null, -1, ct); break; // 試行を消費しない。成功にしない
            case "Gone": await FinishNoticeAsync(db, row, claim, Failed, "Gone", row.Due, null, 0, ct); break;
            case "Permanent": await FinishNoticeAsync(db, row, claim, Failed, "Permanent", row.Due, null, 0, ct); break;
            default: // Transient
                if (row.Attempts >= MaxAttempts) await FinishNoticeAsync(db, row, claim, Failed, "RetryLimit", row.Due, null, 0, ct);
                else
                {
                    var due = after + BackoffSeconds[Math.Min(row.Attempts, BackoffSeconds.Length) - 1];
                    if (due >= row.Expires) await FinishNoticeAsync(db, row, claim, Cancelled, "RetryWindow", row.Due, null, 0, ct);
                    else await FinishNoticeAsync(db, row, claim, Pending, "Transient", due, null, 0, ct);
                }
                break;
        }
    }

    async Task<string> SendNoticeMailAsync(ApplicationDbContext db, NoticeDelivery row, NoticeVerdict v, CancellationToken ct)
    {
        OutgoingEmail email;
        try { var (template, common) = await MailTemplateStore.LoadAsync(db, MailTemplateCatalog.UserNotice, ct); email = NoticeMailComposer.Compose(row.MessageId, v.Email!, v.Title, v.Body, template, common); } // 読取だけ。読めなければ既定
        catch (ArgumentException) { return "Permanent"; } // 件名・宛先に使えない値
        EmailSendOutcome outcome;
        try { outcome = await (mail ?? new DisabledEmailSender()).SendAsync(email, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // claimは残り、lease切れで回復する
        catch (Exception) { outcome = EmailSendOutcome.TransientFailure; } // 内容は記録しない
        return outcome switch { EmailSendOutcome.Accepted => "Accepted", EmailSendOutcome.NotConfigured => "NotConfigured", EmailSendOutcome.PermanentFailure => "Permanent", _ => "Transient" };
    }

    async Task<string> SendNoticePushAsync(ApplicationDbContext db, IDataProtectionProvider? protection, NoticeDelivery row, List<AdminDevice> devices, CancellationToken ct)
    {
        var ttl = (int)Math.Clamp(row.Expires - clock.GetUtcNow().ToUnixTimeSeconds(), 0, 600);
        var service = await ServiceName.ForMessagesAsync(db, ct);
        bool accepted = false, transient = false, notConfigured = false, permanent = false; var gone = new List<AdminDevice>();
        foreach (var device in devices)
        {
            var content = BuildContent(protection, row.Kind, new SealedKeys(device.P256dh, device.Auth), service); // 種類ごとの固定文。作れなければ null（本文なしで送る）
            PushSendResult result;
            try { result = await sender.SendAsync(new PushTarget(device.Endpoint, ttl, "normal", content), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { result = new(PushSendOutcome.Transient); } // 内容は記録しない
            finally { Wipe(content); }
            switch (result.Outcome)
            {
                case PushSendOutcome.Accepted: accepted = true; break;
                case PushSendOutcome.NotConfigured: notConfigured = true; break;
                case PushSendOutcome.Permanent: permanent = true; break;
                case PushSendOutcome.Gone: gone.Add(device); break;
                default: transient = true; break;
            }
        }
        foreach (var device in gone) await DropGoneDeviceAsync(db, row.UserId, device, ct);
        return accepted ? "Accepted" : transient ? "Transient" : notConfigured ? "NotConfigured" : permanent ? "Permanent" : "Gone";
    }

    // 送信直前の再確認。読取だけ。送れるときは State が null。
    static async Task<NoticeVerdict> VerifyNoticeAsync(ApplicationDbContext db, NoticeDelivery row, DateTimeOffset now, CancellationToken ct)
    {
        if (now.ToUnixTimeSeconds() >= row.Expires) return new(Cancelled, Expired);
        var message = await db.Messages.AsNoTracking().Where(m => m.Id == row.MessageId && m.UserId == row.UserId).Select(m => new { m.Title, m.Body }).SingleOrDefaultAsync(ct);
        if (message is null) return new(Cancelled, "Message");
        var user = await db.Users.AsNoTracking().Where(u => u.Id == row.UserId).Select(u => new { u.Enabled, u.EmailConfirmed, u.SecurityStamp, u.Email }).SingleOrDefaultAsync(ct);
        if (user is null || !user.Enabled || !user.EmailConfirmed) return new(Cancelled, "User");
        var (wantMail, wantPush) = await NoticeDeliveryPlanner.WantedAsync(db, row.Kind, row.UserId, ct);
        if (row.Channel == NoticeDeliveryPlanner.Mail)
        {
            if (!wantMail) return new(Cancelled, ManualPushPlanner.OptedOut);
            if (!NoticeDeliveryPlanner.UsableAddress(user.Email)) return new(Cancelled, "User");
            return new(null, "Send", null, user.Email, message.Title, message.Body);
        }
        if (!wantPush) return new(Cancelled, ManualPushPlanner.OptedOut);
        var devices = await db.PushDevices.AsNoTracking()
            .Where(d => d.UserId == row.UserId && d.SecurityStamp != null && d.SecurityStamp == user.SecurityStamp && d.SessionHash != null && !db.RevokedAuthSessions.Any(r => r.TokenHash == d.SessionHash)
                && (row.ExcludeSessionHash == null || d.SessionHash != row.ExcludeSessionHash))
            .OrderBy(d => d.Id).Take(AdminNoticeDeviceMax).Select(d => new AdminDevice(d.Id, d.Endpoint, d.P256dh, d.Auth)).ToListAsync(ct);
        return devices.Count == 0 ? new(Cancelled, "NoDevice") : new(null, "Send", devices);
    }

    static Task<int> FinishNoticeAsync(ApplicationDbContext db, NoticeDelivery row, string claim, string status, string? error, long due, long? sentAt, int attemptsDelta, CancellationToken ct) =>
        NoticeRows(db).Where(d => d.MessageId == row.MessageId && d.Channel == row.Channel && d.Status == Sending && d.Claim == claim)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, status).SetProperty(d => d.Error, error).SetProperty(d => d.Due, due).SetProperty(d => d.SentAt, sentAt)
                .SetProperty(d => d.Attempts, d => d.Attempts + attemptsDelta).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
}
