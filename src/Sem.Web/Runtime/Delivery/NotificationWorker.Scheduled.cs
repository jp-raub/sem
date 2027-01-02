using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 開催通知・準備通知の配信（<c>EventPushDelivery</c>。WP25 PR⑧）。任意通知と同じ流儀：期限切れ・lease切れの整理 → 期日の来た Pending を最大50件、1件ずつ条件付きUPDATEで claim（Sending・乱数Claim・lease120秒〔期限を超えない〕・Attempts＋1）→
/// トランザクションの外で最大20並列に再確認＋送信 → claim が一致する行だけを確定。Status は Pending／Sending／Accepted／Cancelled／Failed、理由は <c>Error</c> の固定語だけ（endpoint・鍵・宛先は入れない）。
/// 再確認（送信直前）：期限内・ルールがONで RuleVersion 一致・予約が Due で SourceFingerprint 一致・端末の持ち主が現在も受信対象・利用者が有効かつメール確認済み・端末が存在し束縛の指紋一致・SecurityStamp一致・セッション失効なし・
/// <see cref="NotificationReader.IsVisible"/>。満たさなければ送らず Cancelled。結果：Accepted／NotConfigured＝試行を消費せず1分後（成功にしない。送信設定が無い間は期限まで繰り返し、期限で Cancelled）／Transient＝既存のバックオフ（試行5回で Failed）／Permanent＝Failed／Gone＝Failed＋端末行削除。
/// サービス全体のPush配信にスイッチは無い（旧・任意通知の全体設定は廃止）。送信の全体ゲートは <see cref="IPushSender"/>（VAPID設定が無ければ <see cref="DisabledPushSender"/>）。
/// </summary>
public sealed partial class NotificationWorker
{
    const string Sending = "Sending", Cancelled = "Cancelled";
    static readonly string[] ScheduledKinds = [NotificationScheduler.Opening, NotificationScheduler.Preparation, StartNotificationScheduler.Kind];

    static IQueryable<EventPushDelivery> Scheduled(ApplicationDbContext db) => db.Set<EventPushDelivery>();

    async Task<int> RunScheduledAsync(CancellationToken ct)
    {
        List<(string Id, string Claim)> claimed;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            await SweepScheduledAsync(db, now, ct);
            claimed = await ClaimScheduledAsync(db, now, ct);
        }
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = SendConcurrency, CancellationToken = ct }, async (item, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await ProcessScheduledAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), scope.ServiceProvider.GetService<IDataProtectionProvider>(), item.Id, item.Claim, token);
        });
        return claimed.Count;
    }

    static async Task SweepScheduledAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        await Scheduled(db).Where(d => d.Status == Pending && d.Expires <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, Expired), ct);
        await Scheduled(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, Expired).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await Scheduled(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires > now && d.Attempts >= MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Failed).SetProperty(d => d.Error, "RetryLimit").SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await Scheduled(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires > now && d.Attempts < MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Pending).SetProperty(d => d.Error, "LeaseExpired").SetProperty(d => d.Due, now).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
    }

    static async Task<List<(string Id, string Claim)>> ClaimScheduledAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        var ids = await Scheduled(db).AsNoTracking().Where(d => ScheduledKinds.Contains(d.Kind) && d.Status == Pending && d.Due <= now && d.Expires > now && d.Attempts < MaxAttempts)
            .OrderBy(d => d.Due).ThenBy(d => d.Id).Select(d => d.Id).Take(ClaimMax).ToListAsync(ct);
        var leaseEnd = now + LeaseSeconds;
        var result = new List<(string, string)>();
        foreach (var id in ids)
        {
            var claim = Guid.NewGuid().ToString("N");
            var changed = await Scheduled(db).Where(d => d.Id == id && d.Status == Pending && d.Due <= now && d.Expires > now && d.Attempts < MaxAttempts)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Sending).SetProperty(d => d.Claim, claim)
                    .SetProperty(d => d.LeaseUntil, d => (long?)(d.Expires < leaseEnd ? d.Expires : leaseEnd)).SetProperty(d => d.Attempts, d => d.Attempts + 1), ct);
            if (changed == 1) result.Add((id, claim));
        }
        return result;
    }

    async Task ProcessScheduledAsync(ApplicationDbContext db, IDataProtectionProvider? protection, string id, string claim, CancellationToken ct)
    {
        var row = await Scheduled(db).AsNoTracking().SingleOrDefaultAsync(d => d.Id == id && d.Status == Sending && d.Claim == claim, ct);
        if (row is null) return; // lease切れで他へ移った
        var now = clock.GetUtcNow();
        var verdict = await VerifyScheduledAsync(db, row, now, ct);
        if (verdict.State is not null) { await FinishScheduledAsync(db, row, claim, verdict.State, verdict.Reason, row.Due, null, 0, ct); return; }

        var ttl = (int)Math.Clamp(row.Expires - now.ToUnixTimeSeconds(), 0, 600);
        PushSendResult result;
        var content = BuildContent(protection, verdict.Message, verdict.Keys, await ServiceName.ForMessagesAsync(db, ct)); // 本文は送信1回分だけ。作れなければ null（本文なしで送る）
        try { result = await sender.SendAsync(new PushTarget(verdict.Endpoint!, ttl, "normal", content), ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // claimは残り、lease切れで回復する
        catch (Exception) { result = new(PushSendOutcome.Transient); } // 内容は記録しない
        finally { Wipe(content); }

        var after = clock.GetUtcNow().ToUnixTimeSeconds();
        switch (result.Outcome)
        {
            case PushSendOutcome.Accepted: await FinishScheduledAsync(db, row, claim, Accepted, null, row.Due, after, 0, ct); break;
            case PushSendOutcome.NotConfigured: await FinishScheduledAsync(db, row, claim, Pending, "NotConfigured", after + NotConfiguredRetrySeconds, null, -1, ct); break;
            case PushSendOutcome.Permanent: await FinishScheduledAsync(db, row, claim, Failed, "Permanent", row.Due, null, 0, ct); break;
            case PushSendOutcome.Gone: await FinishScheduledGoneAsync(db, row, claim, verdict.Endpoint!, after, ct); break;
            default: // Transient
                if (row.Attempts >= MaxAttempts) await FinishScheduledAsync(db, row, claim, Failed, "RetryLimit", row.Due, null, 0, ct);
                else
                {
                    var due = after + BackoffSeconds[Math.Min(row.Attempts, BackoffSeconds.Length) - 1];
                    if (due >= row.Expires) await FinishScheduledAsync(db, row, claim, Cancelled, "RetryWindow", row.Due, null, 0, ct);
                    else await FinishScheduledAsync(db, row, claim, Pending, "Transient", due, null, 0, ct);
                }
                break;
        }
    }

    // 送信直前の再確認。読取だけ。送れるときは State が null で endpoint を返す。
    static async Task<Verdict> VerifyScheduledAsync(ApplicationDbContext db, EventPushDelivery row, DateTimeOffset now, CancellationToken ct)
    {
        if (now.ToUnixTimeSeconds() >= row.Expires) return new(Cancelled, Expired);
        if (row.Kind == StartNotificationScheduler.Kind) return await VerifyStartAsync(db, row, now, ct); // 本人の開始通知は予約・ルールではなく本人の設定と実開始の記録で再確認する（NotificationWorker.Start.cs）
        var rule = await db.Set<EventPushRule>().AsNoTracking().Where(r => r.EventId == row.EventId && r.Kind == row.Kind).Select(r => new { r.Enabled, r.Version }).SingleOrDefaultAsync(ct);
        if (rule is not { Enabled: true } || rule.Version != row.RuleVersion) return new(Cancelled, "Rule");
        var reservation = await db.Set<NotificationReservation>().AsNoTracking().SingleOrDefaultAsync(r => r.EventId == row.EventId && r.Id == row.EntryId, ct);
        if (reservation is null || reservation.State != NotificationScheduler.Due || reservation.Kind != row.Kind || NotificationScheduler.Fingerprint(reservation) != row.SourceFingerprint) return new(Cancelled, "Changed");
        var user = await db.Users.AsNoTracking().Where(u => u.Id == row.UserId).Select(u => new { u.Enabled, u.EmailConfirmed, u.SecurityStamp, u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || !user.Enabled || !user.EmailConfirmed) return new(Cancelled, "User");
        var device = await db.PushDevices.AsNoTracking().Where(d => d.Id == row.DeviceId).Select(d => new { d.Id, d.UserId, d.Endpoint, d.SecurityStamp, d.SessionHash, d.P256dh, d.Auth }).SingleOrDefaultAsync(ct);
        if (device is null) return new(Cancelled, "NoDevice");
        if (device.UserId != row.UserId || ManualPushPlanner.Fingerprint(device.Id, device.Endpoint, device.SecurityStamp, device.SessionHash) != row.DeviceFingerprint) return new(Cancelled, "DeviceChanged");
        if (device.SecurityStamp is null || device.SecurityStamp != user.SecurityStamp) return new(Cancelled, "Stamp");
        if (device.SessionHash is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == device.SessionHash, ct)) return new(Cancelled, "Session");
        var ev = await db.SessionEvents.AsNoTracking().Include(e => e.Phases).Include(e => e.Admins).SingleOrDefaultAsync(e => e.Id == row.EventId, ct);
        if (ev is null || !NotificationReader.IsVisible(ev, row.UserId, user.IsAdmin, now)) return new(Cancelled, "NotVisible");
        var songId = reservation.PartId is null ? null : await db.TimeParts.AsNoTracking().Where(p => p.Id == reservation.PartId && p.EventId == row.EventId && p.DeletedAt == null).Select(p => p.SongId).SingleOrDefaultAsync(ct);
        if (!(await NotificationScheduler.RecipientsAsync(db, row.EventId, row.Kind, songId, ct)).Contains(row.UserId)) return new(Cancelled, "Recipient");
        return new(null, "Send", device.Endpoint, MessageOf(row.Kind), new SealedKeys(device.P256dh, device.Auth));
    }

    static Task<int> FinishScheduledAsync(ApplicationDbContext db, EventPushDelivery row, string claim, string status, string? error, long due, long? acceptedAt, int attemptsDelta, CancellationToken ct) =>
        Scheduled(db).Where(d => d.Id == row.Id && d.Status == Sending && d.Claim == claim)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, status).SetProperty(d => d.Error, error).SetProperty(d => d.Due, due).SetProperty(d => d.AcceptedAt, acceptedAt)
                .SetProperty(d => d.Attempts, d => d.Attempts + attemptsDelta).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);

    // 購読が失効（404／410）：配信を Failed にし、同じトランザクションで端末行を削除して監査を残す（endpoint・鍵は書かない）。
    static async Task FinishScheduledGoneAsync(ApplicationDbContext db, EventPushDelivery row, string claim, string endpoint, long now, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var immediate = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(immediate, ct);
            if (await FinishScheduledAsync(db, row, claim, Failed, "Gone", row.Due, null, 0, ct) == 1)
            {
                var userId = await db.PushDevices.AsNoTracking().Where(d => d.Id == row.DeviceId && d.Endpoint == endpoint).Select(d => d.UserId).SingleOrDefaultAsync(ct);
                if (userId is not null && await db.PushDevices.Where(d => d.Id == row.DeviceId && d.Endpoint == endpoint).ExecuteDeleteAsync(ct) == 1)
                {
                    db.Audits.Add(new Audit { Id = "psg:" + Guid.NewGuid().ToString("N"), ActorId = userId, Action = AuditGone, EntityId = row.DeviceId, At = now });
                    await db.SaveChangesAsync(ct);
                }
            }
            await immediate.CommitAsync(ct);
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }
}
