using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 管理者向け通知（承認の依頼など）のメール・Push配信（<c>AdminNotificationDeliveries</c>）。ロールバックの知らせのメール・任意通知のメールと同じ流儀：期限切れ・lease切れの整理 →
/// 期日の来た Pending を最大20件、1件ずつ条件付きUPDATEで claim（Sending・乱数Claim・lease120秒〔期限を超えない〕・Attempts＋1）→ トランザクションの外で最大5並列に再確認＋送信 → claim が一致する行だけを確定。
/// 件名・本文は送信時に受信箱の通知（<c>Messages</c>。サーバーの固定文）から、宛先は送信時点の確認済みアドレス、Push の端末は送信時点で有効なものを組み立てる（保存しない）。期限はメール24時間・Push10分。
/// <b>再確認</b>（読取だけ。満たさなければ送らず Cancelled）：期限内（<c>Expired</c>）／受信箱の通知が現在もあり宛先が同じ（<c>Message</c>）／宛先が有効・メール確認済みの全体管理者（<c>User</c>）／
/// 本人が<b>送信時点でも</b>その種類のその経路を有効にしている（<c>OptedOut</c>）／メールはアドレスあり（<c>User</c>）、Push は有効な端末（SecurityStamp一致・セッション未失効）が1台以上（<c>NoDevice</c>）。
/// 結果：メール＝Accepted→Sent／NotConfigured→試行を消費せず1分後へ（成功にしない）／Transient→1・5・15・60分後へ（試行5回で Failed＝<c>RetryLimit</c>、期限を超えるなら Cancelled＝<c>RetryWindow</c>）／Permanent→Failed。
/// Push＝端末ごとに送り、1台でも受理されれば Sent。受理が無ければ Transient／NotConfigured は上と同じ、すべて失効（404・410）なら Failed＝<c>Gone</c>（端末行を削除して監査 <c>PushDeviceGone</c>）。サービス全体のPush可否（VAPID）は送信器が NotConfigured を返すことで反映する。
/// 結果不明（lease切れ）は再送を許容する（Message-ID は同じ）。宛先・件名・本文・endpoint・鍵はログ・監査・例外・保存列へ出さない。時刻は <see cref="TimeProvider"/> だけ。
/// </summary>
public sealed partial class NotificationWorker
{
    public const int AdminNoticeClaimMax = 20, AdminNoticeConcurrency = 5, AdminNoticeDeviceMax = 10;

    static IQueryable<AdminNotificationDelivery> AdminNotices(ApplicationDbContext db) => db.Set<AdminNotificationDelivery>();

    sealed record AdminDevice(string Id, string Endpoint, string P256dh, string Auth);
    sealed record AdminVerdict(string? State, string Reason, string Title = "", string Body = "", string? Email = null, List<AdminDevice>? Devices = null, string? Ref = null);

    async Task<int> RunAdminNoticeAsync(CancellationToken ct)
    {
        List<(string Id, string Channel, string Claim)> claimed;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            await SweepAdminNoticeAsync(db, now, ct);
            claimed = await ClaimAdminNoticeAsync(db, now, ct);
        }
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = AdminNoticeConcurrency, CancellationToken = ct }, async (item, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await ProcessAdminNoticeAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), scope.ServiceProvider.GetService<IDataProtectionProvider>(), item.Id, item.Channel, item.Claim, token);
        });
        return claimed.Count;
    }

    static async Task SweepAdminNoticeAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        await AdminNotices(db).Where(d => d.Status == Pending && d.Expires <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, Expired), ct);
        await AdminNotices(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, Expired).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await AdminNotices(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires > now && d.Attempts >= MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Failed).SetProperty(d => d.Error, "RetryLimit").SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await AdminNotices(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires > now && d.Attempts < MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Pending).SetProperty(d => d.Error, "LeaseExpired").SetProperty(d => d.Due, now).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
    }

    static async Task<List<(string Id, string Channel, string Claim)>> ClaimAdminNoticeAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        var keys = await AdminNotices(db).AsNoTracking().Where(d => d.Status == Pending && d.Due <= now && d.Expires > now && d.Attempts < MaxAttempts)
            .OrderBy(d => d.Due).ThenBy(d => d.MessageId).ThenBy(d => d.Channel).Select(d => new { d.MessageId, d.Channel }).Take(AdminNoticeClaimMax).ToListAsync(ct);
        var leaseEnd = now + LeaseSeconds;
        var result = new List<(string, string, string)>();
        foreach (var k in keys)
        {
            var claim = Guid.NewGuid().ToString("N");
            var changed = await AdminNotices(db).Where(d => d.MessageId == k.MessageId && d.Channel == k.Channel && d.Status == Pending && d.Due <= now && d.Expires > now && d.Attempts < MaxAttempts)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Sending).SetProperty(d => d.Claim, claim)
                    .SetProperty(d => d.LeaseUntil, d => (long?)(d.Expires < leaseEnd ? d.Expires : leaseEnd)).SetProperty(d => d.Attempts, d => d.Attempts + 1), ct);
            if (changed == 1) result.Add((k.MessageId, k.Channel, claim));
        }
        return result;
    }

    async Task ProcessAdminNoticeAsync(ApplicationDbContext db, IDataProtectionProvider? protection, string id, string channel, string claim, CancellationToken ct)
    {
        var row = await AdminNotices(db).AsNoTracking().SingleOrDefaultAsync(d => d.MessageId == id && d.Channel == channel && d.Status == Sending && d.Claim == claim, ct);
        if (row is null) return; // lease切れで他へ移った
        var verdict = await VerifyAdminNoticeAsync(db, row, clock.GetUtcNow(), ct);
        if (verdict.State is not null) { await FinishAdminNoticeAsync(db, row, claim, verdict.State, verdict.Reason, row.Due, null, 0, ct); return; }

        // 結果は Accepted／NotConfigured／Transient／Permanent の4つに集約する（Push は端末ごとの結果を束ねる）。
        var outcome = channel == AdminNotificationPlanner.Mail ? await SendAdminMailAsync(row, verdict, db, ct) : await SendAdminPushAsync(db, protection, row, verdict, ct);
        var after = clock.GetUtcNow().ToUnixTimeSeconds();
        switch (outcome)
        {
            case "Accepted": await FinishAdminNoticeAsync(db, row, claim, Sent, null, row.Due, after, 0, ct); break;
            case "NotConfigured": // 試行を消費しない。期限が来れば掃除で Cancelled（Expired）になる。成功にしない。
                await FinishAdminNoticeAsync(db, row, claim, Pending, "NotConfigured", after + NotConfiguredRetrySeconds, null, -1, ct); break;
            case "Gone": await FinishAdminNoticeAsync(db, row, claim, Failed, "Gone", row.Due, null, 0, ct); break;
            case "Permanent": await FinishAdminNoticeAsync(db, row, claim, Failed, "Permanent", row.Due, null, 0, ct); break;
            default: // Transient
                if (row.Attempts >= MaxAttempts) await FinishAdminNoticeAsync(db, row, claim, Failed, "RetryLimit", row.Due, null, 0, ct);
                else
                {
                    var due = after + BackoffSeconds[Math.Min(row.Attempts, BackoffSeconds.Length) - 1];
                    if (due >= row.Expires) await FinishAdminNoticeAsync(db, row, claim, Cancelled, "RetryWindow", row.Due, null, 0, ct);
                    else await FinishAdminNoticeAsync(db, row, claim, Pending, "Transient", due, null, 0, ct);
                }
                break;
        }
    }

    async Task<string> SendAdminMailAsync(AdminNotificationDelivery row, AdminVerdict v, ApplicationDbContext db, CancellationToken ct)
    {
        OutgoingEmail email;
        try
        {
            var (template, common) = await MailTemplateStore.LoadAsync(db, MailTemplateCatalog.AdminNotice, ct); // 読取だけ。読めなければ既定
            email = AdminNoticeMailComposer.Compose(row.MessageId, v.Email!, v.Title, v.Body, template, common);
            using (var scope = scopes.CreateScope()) // 承認待ちボックスのモーダルを直接開くリンク（公開オリジン＋固定の道筋＋検証済みの参照だけ）。オリジンが無い構成・参照が解決できない通知は、従来どおりリンクなし
                email = AdminApprovalLink.Append(email, scope.ServiceProvider.GetService<Sem.Authentication.AuthenticationSettings>()?.PublicOrigin, v.Ref, common);
        }
        catch (ArgumentException) { return "Permanent"; } // 件名・宛先に使えない値
        EmailSendOutcome outcome;
        try { outcome = await (mail ?? new DisabledEmailSender()).SendAsync(email, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // claimは残り、lease切れで回復する
        catch (Exception) { outcome = EmailSendOutcome.TransientFailure; } // 内容は記録しない
        return outcome switch { EmailSendOutcome.Accepted => "Accepted", EmailSendOutcome.NotConfigured => "NotConfigured", EmailSendOutcome.PermanentFailure => "Permanent", _ => "Transient" };
    }

    async Task<string> SendAdminPushAsync(ApplicationDbContext db, IDataProtectionProvider? protection, AdminNotificationDelivery row, AdminVerdict v, CancellationToken ct)
    {
        var ttl = (int)Math.Clamp(row.Expires - clock.GetUtcNow().ToUnixTimeSeconds(), 0, 600);
        var service = await ServiceName.ForMessagesAsync(db, ct);
        bool accepted = false, transient = false, notConfigured = false, permanent = false; var gone = new List<AdminDevice>();
        foreach (var device in v.Devices!)
        {
            var content = BuildContent(protection, v.Ref is null ? "admin" : "admin:" + v.Ref, new SealedKeys(device.P256dh, device.Auth), service); // 本文は送信1回分だけ。作れなければ null（本文なしで送る）
            PushSendResult result;
            try { result = await sender.SendAsync(new PushTarget(device.Endpoint, ttl, "normal", content), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { result = new(PushSendOutcome.Transient); } // 送信器の想定外の失敗は再試行できる失敗として扱う（内容は記録しない）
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

    // 購読が失効（404／410）した端末行を削除し、監査を残す（endpoint・鍵は書かない）。同じトランザクション。
    async Task DropGoneDeviceAsync(ApplicationDbContext db, string userId, AdminDevice device, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.PushDevices.Where(d => d.Id == device.Id && d.Endpoint == device.Endpoint).ExecuteDeleteAsync(ct) == 1)
        {
            db.Audits.Add(new Audit { Id = "psg:" + Guid.NewGuid().ToString("N"), ActorId = userId, Action = AuditGone, EntityId = device.Id, At = clock.GetUtcNow().ToUnixTimeSeconds() });
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    // 送信直前の再確認。読取だけ。送れるときは State が null。
    static async Task<AdminVerdict> VerifyAdminNoticeAsync(ApplicationDbContext db, AdminNotificationDelivery row, DateTimeOffset now, CancellationToken ct)
    {
        if (now.ToUnixTimeSeconds() >= row.Expires) return new(Cancelled, Expired);
        var message = await db.Messages.AsNoTracking().Where(m => m.Id == row.MessageId && m.UserId == row.UserId).Select(m => new { m.Title, m.Body }).SingleOrDefaultAsync(ct);
        if (message is null) return new(Cancelled, "Message");
        var user = await db.Users.AsNoTracking().Where(u => u.Id == row.UserId).Select(u => new { u.Enabled, u.EmailConfirmed, u.IsAdmin, u.Email, u.SecurityStamp }).SingleOrDefaultAsync(ct);
        if (user is null || !user.Enabled || !user.EmailConfirmed) return new(Cancelled, "User");
        // 全体管理者向けの種類は全体管理者のまま。担当管理者向けの種類（参加者の取り消し）は、送信時点でもいずれかのイベントの担当管理者であること。
        if (AdminNotificationKinds.IsEventAdminKind(row.Kind) ? !user.IsAdmin && !await db.EventAdmins.AsNoTracking().AnyAsync(a => a.UserId == row.UserId, ct) : !user.IsAdmin) return new(Cancelled, "User");
        // 本人が送信時点でもその経路を有効にしていること（受付後に無効にした・種類の選択を変えた場合は送らない。受信箱は影響なし）。
        var prefKind = AdminNotificationKinds.PreferenceKind(row.Kind);
        var pref = await db.AdminNotificationPreferences.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == row.UserId && p.Kind == prefKind, ct);
        var anyDevice = await db.PushDevices.AsNoTracking().AnyAsync(d => d.UserId == row.UserId, ct);
        var (wantMail, wantPush) = AdminNotificationPlanner.Resolve(pref, anyDevice);
        // メール・Pushに載せるのは固定の文面だけ（種類名と案内。申請者名・理由・イベント名は載せない。受信箱の通知は申請ごとの文面のまま）。
        var (title, body) = AdminNotificationKinds.IsKnown(row.Kind) ? (AdminNotificationKinds.NoticeTitle, AdminNotificationKinds.NoticeBody) : (message.Title, message.Body);
        if (row.Channel == AdminNotificationPlanner.Mail)
        {
            if (!wantMail) return new(Cancelled, ManualPushPlanner.OptedOut);
            if (!AdminNotificationPlanner.UsableAddress(user.Email)) return new(Cancelled, "User");
            return new(null, "Send", title, body, user.Email, null, await ResolveApprovalRefAsync(db, row, ct));
        }
        if (!wantPush) return new(Cancelled, ManualPushPlanner.OptedOut);
        var devices = await db.PushDevices.AsNoTracking()
            .Where(d => d.UserId == row.UserId && d.SecurityStamp != null && d.SecurityStamp == user.SecurityStamp && d.SessionHash != null && !db.RevokedAuthSessions.Any(r => r.TokenHash == d.SessionHash))
            .OrderBy(d => d.Id).Take(AdminNoticeDeviceMax).Select(d => new AdminDevice(d.Id, d.Endpoint, d.P256dh, d.Auth)).ToListAsync(ct);
        return devices.Count == 0 ? new(Cancelled, "NoDevice") : new(null, "Send", title, body, null, devices, await ResolveApprovalRefAsync(db, row, ct));
    }

    // 通知の行に業務Idの列が無いため、種類ごとの確認待ちの申請から「通知Idが一致するもの」を探して "deletion/<id>" などの参照にする（読取だけ。見つからない・承認済みは null＝リンクなし）。
    static async Task<string?> ResolveApprovalRefAsync(ApplicationDbContext db, AdminNotificationDelivery row, CancellationToken ct)
    {
        string? type; List<string> ids;
        switch (row.Kind)
        {
            case "account-deletion-request": type = "deletion"; ids = await db.AccountDeletionRequests.AsNoTracking().Where(q => q.Status == "Pending").Select(q => q.Id).Take(AdminApprovalLink.ScanMax).ToListAsync(ct); break;
            case "account-recovery-request": type = "recovery"; ids = await db.AccountRecoveryRequests.AsNoTracking().Where(q => q.Status == "Pending").Select(q => q.Id).Take(AdminApprovalLink.ScanMax).ToListAsync(ct); break;
            case "InvitationRequested": type = "invitation"; ids = await db.InvitationRequests.AsNoTracking().Where(q => q.Status == "Pending").Select(q => q.Id).Take(AdminApprovalLink.ScanMax).ToListAsync(ct); break;
            case AdminNotificationKinds.SelfRelease: type = "selfRelease"; ids = await db.SelfReleaseRequests.AsNoTracking().Where(q => q.Status == "Pending").Select(q => q.Id).Take(AdminApprovalLink.ScanMax).ToListAsync(ct); break;
            case AdminNotificationKinds.PartException: type = "partException"; ids = await db.PartExceptionRequests.AsNoTracking().Where(q => q.Status == "Pending").Select(q => q.Id).Take(AdminApprovalLink.ScanMax).ToListAsync(ct); break;
            default: return null;
        }
        foreach (var id in ids) if (InboxNotifications.Id(row.Kind, id, row.UserId) == row.MessageId) return AdminApprovalLink.IsRef(type + "/" + id) ? type + "/" + id : null;
        return null;
    }

    // claim が一致する行だけを確定する。0行（lease切れで他へ移った）は何もしない。
    static Task<int> FinishAdminNoticeAsync(ApplicationDbContext db, AdminNotificationDelivery row, string claim, string status, string? error, long due, long? sentAt, int attemptsDelta, CancellationToken ct) =>
        AdminNotices(db).Where(d => d.MessageId == row.MessageId && d.Channel == row.Channel && d.Status == Sending && d.Claim == claim)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, status).SetProperty(d => d.Error, error).SetProperty(d => d.Due, due).SetProperty(d => d.SentAt, sentAt)
                .SetProperty(d => d.Attempts, d => d.Attempts + attemptsDelta).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
}
