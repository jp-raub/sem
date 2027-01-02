using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 任意通知のPush配信ワーカー（WP25 PR⑤）。<see cref="PeriodicTimer"/>（<see cref="TimeProvider"/>）で既定30秒ごとに <see cref="RunOnceAsync"/> を呼ぶ。登録は実認証モードのイベント読取の登録（<c>AddSemEventReads</c>）の中だけ。
/// 1周期：(1) 期限切れの <c>Pending</c> を <c>Expired</c>、リース切れの <c>Claimed</c> を <c>Pending</c>（試行が上限なら <c>Failed</c>、期限切れなら <c>Expired</c>）へ戻す →
/// (2) 期限内・時刻到来の <c>Pending</c> を最大50件、1件ずつ条件付きUPDATEで claim（Claim＝乱数・LeaseUntil＝120秒後〔期限を超えない〕・Attempts＋1。同時に動く別ワーカーとは同じ行を取り合わず、片方だけが成功する）→
/// (3) トランザクションの外で、最大20並列で再確認＋送信 → (4) claim が一致する行だけを結果で確定（lease切れで他へ移っていれば何もしない）。
/// 再確認（送信直前）：Activation がON・Admission の Epoch が現在値・期限内・宛先が受付時の受信者・利用者が有効かつメール確認済み・端末が存在し束縛の指紋・利用者のSecurityStampが一致・セッション失効なし・
/// <see cref="NotificationReader.IsVisible"/>。満たさなければ送らず Suppressed／Expired。結果不明（lease切れ）は再送を許容する（受理の重複はあり得る）。
/// 結果：Accepted＝Accepted／NotConfigured＝試行を消費せず1分後へ（期限が来れば Expired）／Transient＝1・5・15・60分後へ再試行（試行5回で Failed、期限を超えるなら Expired）／Permanent＝Failed／Gone＝Failed＋端末行を削除（監査 PushDeviceGone）。
/// 開催通知・準備通知（<c>EventPushDelivery</c>。WP25 PR⑧）は同じ周期の先頭で予約の照合・展開（<see cref="NotificationScheduler"/>）を行い、同じ流儀の claim／lease／再確認／確定で送る（<c>NotificationWorker.Scheduled.cs</c>）。
/// 登録・解除メール（<c>BusinessNotifications</c>。WP25 PR⑩）は同じ周期の末尾で、同じ流儀の claim／lease／再確認／確定で <see cref="ISemEmailSender"/> へ送る（<c>NotificationWorker.Mail.cs</c>）。
/// 管理者向け日次ダイジェスト（<c>DailyDigestMails</c>。WP25 PR⑪）は同じ周期の最後で、送信日 08:00 JST 以降に作成し、同じ流儀で送る（<c>NotificationWorker.Digest.cs</c>）。
/// 開催・準備・開始のメール（<c>EventMailDeliveries</c>。T64-2）は、同じ周期の日次ダイジェストの後で、同じ流儀の claim／lease／再確認／確定で送る（<c>NotificationWorker.EventMail.cs</c>）。
/// ロールバック後の参加登録変更の知らせのメール（<c>EventRollbackMails</c>。T57 PR⑤）は、その後で同じ流儀（強制＝本人のオプトアウト・全体スイッチを見ない）で送る（<c>NotificationWorker.RollbackMail.cs</c>）。
/// 任意通知のメール（T58 PR-3）は、その後で同じ流儀（本人の受け取り設定を送信時点でも確認。強制送付は設定を無視）で送る（<c>NotificationWorker.ManualMail.cs</c>）。
/// 管理者向け通知（承認の依頼など）のメール・Push（<c>AdminNotificationDeliveries</c>）は、その後で同じ流儀（本人の選択を送信時点でも確認）で送る（<c>NotificationWorker.AdminNotice.cs</c>）。
/// 送信記録の保持日数による削除は同じ周期の最後（<c>NotificationWorker.Retention.cs</c>）。
/// endpoint・鍵・JWT・応答本文・件名・本文はログ・監査・例外へ出さない（このクラスは通常のログを書かない。周期の失敗・回復だけ、固定語1行を標準エラーへ出す＝<see cref="NoteCycle"/>）。時刻は <see cref="TimeProvider"/> だけ。
/// </summary>
public sealed partial class NotificationWorker(IServiceScopeFactory scopes, TimeProvider clock, IPushSender sender, ISemEmailSender? mail = null) : BackgroundService
{
    public const int Period = 30, ClaimMax = 50, SendConcurrency = 20, MaxAttempts = 5, LeaseSeconds = 120, NotConfiguredRetrySeconds = 60;
    public const string AuditGone = "PushDeviceGone";
    public static readonly int[] BackoffSeconds = [60, 300, 900, 3600];
    const string Pending = "Pending", Claimed = "Claimed", Accepted = "Accepted", Expired = "Expired", Suppressed = "Suppressed", Failed = "Failed";

    public const string FailureNotice = "SEM_NOTIFICATION_WORKER_FAILED", RecoveredNotice = "SEM_NOTIFICATION_WORKER_RECOVERED";
    public const int FailureNoticeIntervalSeconds = 600;
    long lastFailureNoticeAt = long.MinValue; int suppressedFailures; bool failing;
    readonly object noticeLock = new();

    /// <summary>
    /// 周期の結果を運用の記録（標準エラー）へ固定語の1行だけ残す。失敗は初回すぐ、同じ失敗が続くときは10分に1行（間の回数は repeated=N）、回復したら1行。
    /// 例外の本文・SQL・宛先・値は出さない（種類も出さない）。この製品ホストは通常のログを出さないため、これが送信ワーカーの失敗の唯一の手掛かりになる。
    /// </summary>
    public void NoteCycle(bool failed)
    {
        lock (noticeLock)
        {
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            if (failed)
            {
                failing = true;
                if (lastFailureNoticeAt == long.MinValue || now - lastFailureNoticeAt >= FailureNoticeIntervalSeconds)
                {
                    Console.Error.WriteLine(suppressedFailures > 0 ? FailureNotice + " repeated=" + (suppressedFailures + 1) : FailureNotice);
                    lastFailureNoticeAt = now; suppressedFailures = 0;
                }
                else suppressedFailures++;
            }
            else if (failing)
            {
                failing = false; suppressedFailures = 0; lastFailureNoticeAt = long.MinValue;
                Console.Error.WriteLine(RecoveredNotice);
            }
        }
    }

    sealed record Verdict(string? State, string Reason, string? Endpoint = null, string? Message = null, SealedKeys? Keys = null);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Period), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await RunOnceAsync(stoppingToken); NoteCycle(failed: false); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception) { NoteCycle(failed: true); /* 次の周期でやり直す。例外の内容（SQL・値）は記録しない（固定語の1行だけ）。 */ }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// <summary>1周期を実行する。戻り値は今回 claim した件数。</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        await NotificationScheduler.RunAsync(scopes, clock, ct); // 開催通知・準備通知の予約の照合と配信の展開（WP25 PR⑧）
        await StartNotificationScheduler.RunAsync(scopes, clock, ct); // 本人の開始通知（PartStart）の照合と配信の展開（WP25 PR⑨）
        List<(string Id, string Claim)> claimed;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            await SweepAsync(db, now, ct);
            claimed = await ClaimAsync(db, now, ct);
        }
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = SendConcurrency, CancellationToken = ct }, async (item, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await ProcessAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), scope.ServiceProvider.GetService<IDataProtectionProvider>(), item.Id, item.Claim, token);
        });
        var total = claimed.Count + await RunScheduledAsync(ct) + await RunMailAsync(ct) + await RunItemMailAsync(ct) + await RunDigestAsync(ct) + await RunEventMailAsync(ct) + await RunRollbackMailAsync(ct) + await RunManualMailAsync(ct) + await RunAdminNoticeAsync(ct) + await EventChangeNotices.RunAsync(scopes, clock, ct) + await EventPhaseNotices.RunAsync(scopes, clock, ct) + await RunNoticeAsync(ct) + await RunAccountDeletionMailAsync(ct); // 登録・解除メール（WP25 PR⑩。.Mail.cs）・管理者向け日次ダイジェスト（PR⑪。.Digest.cs）
        await RunRetentionAsync(ct); // 送信記録の保持日数による削除（1時間に1回まで。.Retention.cs）
        return total;
    }

    static IQueryable<ManualNotificationPushDelivery> Rows(ApplicationDbContext db) => db.Set<ManualNotificationPushDelivery>();

    // 期限切れ・リース切れの整理。どれも条件付きの1文で、同時に動く別ワーカーと競合しても二重に遷移しない。
    static async Task SweepAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        await Rows(db).Where(d => d.State == Pending && d.ExpiresAt <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, Expired).SetProperty(d => d.Reason, Expired), ct);
        await Rows(db).Where(d => d.State == Claimed && d.LeaseUntil <= now && d.ExpiresAt <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, Expired).SetProperty(d => d.Reason, Expired).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await Rows(db).Where(d => d.State == Claimed && d.LeaseUntil <= now && d.ExpiresAt > now && d.Attempts >= MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, Failed).SetProperty(d => d.Reason, "RetryLimit").SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await Rows(db).Where(d => d.State == Claimed && d.LeaseUntil <= now && d.ExpiresAt > now && d.Attempts < MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, Pending).SetProperty(d => d.Reason, "LeaseExpired").SetProperty(d => d.DueAt, now).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
    }

    static async Task<List<(string Id, string Claim)>> ClaimAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        var ids = await Rows(db).AsNoTracking().Where(d => d.State == Pending && d.DueAt <= now && d.ExpiresAt > now && d.Attempts < MaxAttempts)
            .OrderBy(d => d.DueAt).ThenBy(d => d.Id).Select(d => d.Id).Take(ClaimMax).ToListAsync(ct);
        var leaseEnd = now + LeaseSeconds;
        var result = new List<(string, string)>();
        foreach (var id in ids)
        {
            var claim = Guid.NewGuid().ToString("N");
            var changed = await Rows(db).Where(d => d.Id == id && d.State == Pending && d.DueAt <= now && d.ExpiresAt > now && d.Attempts < MaxAttempts)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, Claimed).SetProperty(d => d.Claim, claim)
                    .SetProperty(d => d.LeaseUntil, d => (long?)(d.ExpiresAt < leaseEnd ? d.ExpiresAt : leaseEnd)).SetProperty(d => d.Attempts, d => d.Attempts + 1), ct);
            if (changed == 1) result.Add((id, claim));
        }
        return result;
    }

    async Task ProcessAsync(ApplicationDbContext db, IDataProtectionProvider? protection, string id, string claim, CancellationToken ct)
    {
        var row = await Rows(db).AsNoTracking().SingleOrDefaultAsync(d => d.Id == id && d.State == Claimed && d.Claim == claim, ct);
        if (row is null) return; // lease切れで他へ移った
        var now = clock.GetUtcNow();
        var verdict = await VerifyAsync(db, row, now, ct);
        if (verdict.State is not null) { await FinishAsync(db, row, claim, verdict.State, verdict.Reason, row.DueAt, null, 0, ct); return; }

        var ttl = (int)Math.Clamp(row.ExpiresAt - now.ToUnixTimeSeconds(), 0, 600);
        PushSendResult result;
        var content = BuildContent(protection, verdict.Message, verdict.Keys, await ServiceName.ForMessagesAsync(db, ct)); // 本文は送信1回分だけ。作れなければ null（本文なしで送る）
        try { result = await sender.SendAsync(new PushTarget(verdict.Endpoint!, ttl, "normal", content), ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // claimは残り、lease切れで回復する
        catch (Exception) { result = new(PushSendOutcome.Transient); } // 送信器の想定外の失敗は再試行できる失敗として扱う（内容は記録しない）
        finally { Wipe(content); }

        var after = clock.GetUtcNow().ToUnixTimeSeconds();
        switch (result.Outcome)
        {
            case PushSendOutcome.Accepted: await FinishAsync(db, row, claim, Accepted, Accepted, row.DueAt, after, 0, ct); break;
            case PushSendOutcome.NotConfigured: // 試行を消費しない。期限が来れば掃除で Expired になる。
                await FinishAsync(db, row, claim, Pending, "NotConfigured", after + NotConfiguredRetrySeconds, null, -1, ct); break;
            case PushSendOutcome.Permanent: await FinishAsync(db, row, claim, Failed, "Permanent", row.DueAt, null, 0, ct); break;
            case PushSendOutcome.Gone: await FinishGoneAsync(db, row, claim, verdict.Endpoint!, after, ct); break;
            default: // Transient
                if (row.Attempts >= MaxAttempts) await FinishAsync(db, row, claim, Failed, "RetryLimit", row.DueAt, null, 0, ct);
                else
                {
                    var due = after + BackoffSeconds[Math.Min(row.Attempts, BackoffSeconds.Length) - 1];
                    if (due >= row.ExpiresAt) await FinishAsync(db, row, claim, Expired, "RetryWindow", row.DueAt, null, 0, ct);
                    else await FinishAsync(db, row, claim, Pending, "Transient", due, null, 0, ct);
                }
                break;
        }
    }

    // 送信直前の再確認。読取だけ。送れるときは State が null で endpoint を返す。
    static async Task<Verdict> VerifyAsync(ApplicationDbContext db, ManualNotificationPushDelivery row, DateTimeOffset now, CancellationToken ct)
    {
        var unix = now.ToUnixTimeSeconds();
        if (unix >= row.ExpiresAt) return new(Expired, Expired);
        var recipient = await db.Set<ManualNotificationRecipient>().AsNoTracking().Where(r => r.Id == row.RecipientId).Select(r => new { r.UserId, r.OperationId, r.EventId }).SingleOrDefaultAsync(ct);
        if (recipient is null) return new(Suppressed, "Recipient");
        // ロールバックの知らせ（T57 PR⑤。操作Idが mrb:）は Admission を見ない強制の知らせ（Q26=B）。他の任意通知は受付（Admission）が無ければ送らない（サービス全体のPush配信が無効だった時の受付・受付Txを経ない行）。
        var rollbackNotice = recipient.OperationId.StartsWith(EventRollbackNotice.OperationPrefix, StringComparison.Ordinal);
        if (!rollbackNotice)
        {
            var admission = await db.Set<ManualNotificationPushAdmission>().AsNoTracking().SingleOrDefaultAsync(a => a.OperationId == recipient.OperationId, ct);
            if (admission is null) return new(Suppressed, "Deactivated");
        }
        var operation = await db.Set<ManualNotificationOperation>().AsNoTracking().Where(o => o.Id == recipient.OperationId && o.EventId == recipient.EventId).Select(o => new { o.PushMode, o.ActorId }).SingleOrDefaultAsync(ct);
        if (operation is null) return new(Suppressed, "Recipient");
        // 配信優先：受付の有無（上）→ Push指定 Off → 期限（先頭）→ 利用者の有効性 → オプトアウト（強制を除く）→ 端末 → 送信器の設定（送信時）。
        if (operation.PushMode == ManualNotificationRules.ModeOff) return new(Suppressed, "ModeOff");
        var user = await db.Users.AsNoTracking().Where(u => u.Id == recipient.UserId).Select(u => new { u.Enabled, u.EmailConfirmed, u.SecurityStamp, u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || !user.Enabled || !user.EmailConfirmed) return new(Suppressed, "User");
        // 送信直前の再確認：任意通知のPushをオプトアウトした利用者へは送らない（受付後にオプトアウトした場合も止める。受信箱は影響なし）。
        // 強制（Forced）は、強制した管理者が送信時点でも権限を持つ間だけオプトアウトを無視する（権限を失っていれば本人の選択を尊重する）。
        // ロールバックの知らせは操作者の権限に関わらず（実行の時点で確認済み）オプトアウトを無視する。
        var overrideOptOut = rollbackNotice || operation.PushMode == ManualNotificationRules.ModeForced && await ManualPushPlanner.ActorMayForceAsync(db, operation.ActorId, recipient.EventId, ct);
        if (!overrideOptOut && await db.Set<UserNotificationPreference>().AsNoTracking().AnyAsync(p => p.UserId == recipient.UserId && p.ManualPushOptedOut, ct)) return new(Suppressed, ManualPushPlanner.OptedOut);
        var device = await db.PushDevices.AsNoTracking().Where(d => d.Id == row.DeviceId).Select(d => new { d.Id, d.UserId, d.Endpoint, d.SecurityStamp, d.SessionHash, d.P256dh, d.Auth }).SingleOrDefaultAsync(ct);
        if (device is null) return new(Suppressed, "NoDevice");
        if (device.UserId != recipient.UserId || ManualPushPlanner.Fingerprint(device.Id, device.Endpoint, device.SecurityStamp, device.SessionHash) != row.BindingFingerprint) return new(Suppressed, "DeviceChanged");
        if (device.SecurityStamp is null || device.SecurityStamp != user.SecurityStamp) return new(Suppressed, "Stamp");
        if (device.SessionHash is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == device.SessionHash, ct)) return new(Suppressed, "Session");
        var ev = await db.SessionEvents.AsNoTracking().Include(e => e.Phases).Include(e => e.Admins).SingleOrDefaultAsync(e => e.Id == recipient.EventId, ct);
        // ロールバックの知らせ（mrb:）は表示権限を見ない（Q36=A：公開前へ戻した結果も影響を受けた人へ送る）。他の通知は従来どおり。
        if (ev is null || !rollbackNotice && !NotificationReader.IsVisible(ev, recipient.UserId, user.IsAdmin, now)) return new(Suppressed, "NotVisible");
        return new(null, "Send", device.Endpoint, rollbackNotice ? "rollback" : "manual", new SealedKeys(device.P256dh, device.Auth));
    }

    // claim が一致する行だけを確定する。0行（lease切れで他へ移った）は何もしない。
    static Task<int> FinishAsync(ApplicationDbContext db, ManualNotificationPushDelivery row, string claim, string state, string reason, long dueAt, long? acceptedAt, int attemptsDelta, CancellationToken ct) =>
        Rows(db).Where(d => d.Id == row.Id && d.State == Claimed && d.Claim == claim)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, state).SetProperty(d => d.Reason, reason).SetProperty(d => d.DueAt, dueAt).SetProperty(d => d.ProviderAcceptedAt, acceptedAt)
                .SetProperty(d => d.Attempts, d => d.Attempts + attemptsDelta).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);

    // 購読が失効（404／410）：配信を Failed にし、同じトランザクションで端末行を削除して監査を残す（endpoint・鍵は書かない）。
    static async Task FinishGoneAsync(ApplicationDbContext db, ManualNotificationPushDelivery row, string claim, string endpoint, long now, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var immediate = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(immediate, ct);
            if (await FinishAsync(db, row, claim, Failed, "Gone", row.DueAt, null, 0, ct) == 1)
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
