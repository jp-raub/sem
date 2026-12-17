using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 開催・準備・開始のメール配信（<c>EventMailDeliveries</c>。T64-2）。登録・解除メール・Push と同じ流儀：期限切れ・lease切れの整理 → 期日の来た Pending を最大20件、1件ずつ条件付きUPDATEで claim
/// （Sending・乱数Claim・lease120秒〔期限を超えない〕・Attempts＋1）→ トランザクションの外で最大5並列に再確認＋送信 → claim が一致する行だけを確定。Status は Pending／Sending／Sent／Cancelled／Failed、理由は <c>Error</c> の固定語だけ。
/// 配信の展開は <see cref="NotificationScheduler"/>（開催・準備）と <see cref="StartNotificationScheduler"/>（開始）が Push と同じ判断で行う（宛先＝管理者のルールがON〔開始は曲ごとの本人の指定〕かつ本人のイベント設定で該当のメールがON＝オプトイン）。
/// 再確認（送信直前。読取だけ。満たさなければ送らず Cancelled）：期限内（<c>Expired</c>）／ルールがONで RuleVersion 一致・予約が Due で指紋一致（開始は本人の指定がONで版一致・ON後の実開始が記録済みで指紋一致）／利用者が有効かつメール確認済みでアドレスがある（<c>User</c>）／
/// <see cref="NotificationReader.IsVisible"/>（<c>NotVisible</c>）／本人のイベント設定で該当のメールが<b>送信時点でも</b>ON（<c>Recipient</c>。OFFにした・行がない人へは送らない）。宛先は<b>送信時点の</b>確認済みアドレス（保存しない）。
/// 結果：Accepted＝Sent／NotConfigured＝試行を消費せず1分後へ（成功にしない。SMTP未設定の間は期限まで繰り返し、期限で Cancelled＝<c>Expired</c>）／Transient＝1・5・15・60分後へ再試行（試行5回で Failed＝<c>RetryLimit</c>、期限を超えるなら Cancelled＝<c>RetryWindow</c>）／Permanent＝Failed。
/// 再試行でも Message-ID は同じ（<see cref="SemMessageId"/>）。結果不明（lease切れ）は再送を許容する（受理の重複はあり得る）。宛先・件名・本文・理由はログ・監査・例外・保存列へ出さない（このクラスはログを書かない）。時刻は <see cref="TimeProvider"/> だけ。
/// </summary>
public sealed partial class NotificationWorker
{
    public const int EventMailClaimMax = 20, EventMailConcurrency = 5;

    static IQueryable<EventMailDelivery> EventMails(ApplicationDbContext db) => db.Set<EventMailDelivery>();

    async Task<int> RunEventMailAsync(CancellationToken ct)
    {
        List<(string Id, string Claim)> claimed;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            await SweepEventMailAsync(db, now, ct);
            claimed = await ClaimEventMailAsync(db, now, ct);
        }
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = EventMailConcurrency, CancellationToken = ct }, async (item, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await ProcessEventMailAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), item.Id, item.Claim, token);
        });
        return claimed.Count;
    }

    static async Task SweepEventMailAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        await EventMails(db).Where(d => d.Status == Pending && d.Expires <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, Expired), ct);
        await EventMails(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, Expired).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await EventMails(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires > now && d.Attempts >= MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Failed).SetProperty(d => d.Error, "RetryLimit").SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
        await EventMails(db).Where(d => d.Status == Sending && d.LeaseUntil <= now && d.Expires > now && d.Attempts < MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Pending).SetProperty(d => d.Error, "LeaseExpired").SetProperty(d => d.Due, now).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
    }

    static async Task<List<(string Id, string Claim)>> ClaimEventMailAsync(ApplicationDbContext db, long now, CancellationToken ct)
    {
        var ids = await EventMails(db).AsNoTracking().Where(d => d.Status == Pending && d.Due <= now && d.Expires > now && d.Attempts < MaxAttempts)
            .OrderBy(d => d.Due).ThenBy(d => d.Id).Select(d => d.Id).Take(EventMailClaimMax).ToListAsync(ct);
        var leaseEnd = now + LeaseSeconds;
        var result = new List<(string, string)>();
        foreach (var id in ids)
        {
            var claim = Guid.NewGuid().ToString("N");
            var changed = await EventMails(db).Where(d => d.Id == id && d.Status == Pending && d.Due <= now && d.Expires > now && d.Attempts < MaxAttempts)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Sending).SetProperty(d => d.Claim, claim)
                    .SetProperty(d => d.LeaseUntil, d => (long?)(d.Expires < leaseEnd ? d.Expires : leaseEnd)).SetProperty(d => d.Attempts, d => d.Attempts + 1), ct);
            if (changed == 1) result.Add((id, claim));
        }
        return result;
    }

    async Task ProcessEventMailAsync(ApplicationDbContext db, string id, string claim, CancellationToken ct)
    {
        var row = await EventMails(db).AsNoTracking().SingleOrDefaultAsync(d => d.Id == id && d.Status == Sending && d.Claim == claim, ct);
        if (row is null) return; // lease切れで他へ移った
        var (state, reason, email) = await VerifyEventMailAsync(db, row, clock.GetUtcNow(), ct);
        if (state is not null || email is null) { await FinishEventMailAsync(db, row, claim, state ?? Failed, reason, row.Due, null, 0, ct); return; }

        EmailSendOutcome outcome;
        try { outcome = await (mail ?? new DisabledEmailSender()).SendAsync(email, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // claimは残り、lease切れで回復する
        catch (Exception) { outcome = EmailSendOutcome.TransientFailure; } // 内容は記録しない

        var after = clock.GetUtcNow().ToUnixTimeSeconds();
        switch (outcome)
        {
            case EmailSendOutcome.Accepted: await FinishEventMailAsync(db, row, claim, Sent, null, row.Due, after, 0, ct); break;
            case EmailSendOutcome.NotConfigured: // 試行を消費しない。期限が来れば掃除で Cancelled（Expired）になる。
                await FinishEventMailAsync(db, row, claim, Pending, "NotConfigured", after + NotConfiguredRetrySeconds, null, -1, ct); break;
            case EmailSendOutcome.PermanentFailure: await FinishEventMailAsync(db, row, claim, Failed, "Permanent", row.Due, null, 0, ct); break;
            default: // Transient
                if (row.Attempts >= MaxAttempts) await FinishEventMailAsync(db, row, claim, Failed, "RetryLimit", row.Due, null, 0, ct);
                else
                {
                    var due = after + BackoffSeconds[Math.Min(row.Attempts, BackoffSeconds.Length) - 1];
                    if (due >= row.Expires) await FinishEventMailAsync(db, row, claim, Cancelled, "RetryWindow", row.Due, null, 0, ct);
                    else await FinishEventMailAsync(db, row, claim, Pending, "Transient", due, null, 0, ct);
                }
                break;
        }
    }

    // 送信直前の再確認。読取だけ。送れるときは State が null でメールを返す。
    static async Task<(string? State, string Reason, OutgoingEmail? Email)> VerifyEventMailAsync(ApplicationDbContext db, EventMailDelivery row, DateTimeOffset now, CancellationToken ct)
    {
        if (now.ToUnixTimeSeconds() >= row.Expires) return (Cancelled, Expired, null);
        var user = await db.Users.AsNoTracking().Where(u => u.Id == row.UserId).Select(u => new { u.Enabled, u.EmailConfirmed, u.Email, u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || !user.Enabled || !user.EmailConfirmed || string.IsNullOrWhiteSpace(user.Email)) return (Cancelled, "User", null);
        var ev = await db.SessionEvents.AsNoTracking().Include(e => e.Phases).Include(e => e.Admins).SingleOrDefaultAsync(e => e.Id == row.EventId, ct);
        if (ev is null || !NotificationReader.IsVisible(ev, row.UserId, user.IsAdmin, now)) return (Cancelled, "NotVisible", null);

        string? partTitle = null; DateTimeOffset at;
        if (row.Kind == StartNotificationScheduler.Kind)
        {
            if (!row.EntryId.StartsWith(StartNotificationScheduler.EntryPrefix, StringComparison.Ordinal)) return (Cancelled, StartNotificationScheduler.Changed, null);
            var partId = row.EntryId[StartNotificationScheduler.EntryPrefix.Length..];
            var pref = await db.Set<PartStartPreference>().AsNoTracking().Where(p => p.EventId == row.EventId && p.UserId == row.UserId && p.PartId == partId)
                .Select(p => new { p.Enabled, p.Version, p.ArmedAt, p.ArmedProgressVersion }).SingleOrDefaultAsync(ct);
            if (pref is not { Enabled: true } || pref.Version != row.RuleVersion || pref.ArmedAt is null) return (Cancelled, "Preference", null);
            if (!await db.Set<EventNotificationSetting>().AsNoTracking().AnyAsync(x => x.EventId == row.EventId && x.UserId == row.UserId && x.MailPartStart, ct)) return (Cancelled, "Recipient", null);
            var progress = await db.EventProgressStates.AsNoTracking().Where(p => p.EventId == row.EventId).Select(p => (long?)p.RowVersion).SingleOrDefaultAsync(ct);
            var mark = await db.ProgressMarks.AsNoTracking().Where(m => m.EventId == row.EventId && m.PartId == partId && m.Point == "Start").Select(m => m.At).SingleOrDefaultAsync(ct);
            if (ProgressCalculator.Parse(mark)?.ToUnixTimeSeconds() is not { } actual || progress is not { } version || version <= (pref.ArmedProgressVersion ?? 0) || actual < pref.ArmedAt ||
                StartNotificationScheduler.Fingerprint(row.EventId, partId, row.UserId, actual) != row.SourceFingerprint) return (Cancelled, StartNotificationScheduler.Changed, null);
            CalculatedTimetable? table;
            try { table = await NotificationReader.LoadTimetableAsync(db, ev, ct); }
            catch (ValidationException) { table = null; }
            var part = table?.Rows.FirstOrDefault(r => r.Id == partId);
            if (part is null) return (Cancelled, "Part", null);
            partTitle = part.Title; at = DateTimeOffset.FromUnixTimeSeconds(actual);
        }
        else
        {
            var rule = await db.Set<EventPushRule>().AsNoTracking().Where(r => r.EventId == row.EventId && r.Kind == row.Kind).Select(r => new { r.Enabled, r.Version }).SingleOrDefaultAsync(ct);
            if (rule is not { Enabled: true } || rule.Version != row.RuleVersion) return (Cancelled, "Rule", null);
            var reservation = await db.Set<NotificationReservation>().AsNoTracking().SingleOrDefaultAsync(r => r.EventId == row.EventId && r.Id == row.EntryId, ct);
            if (reservation is null || reservation.State != NotificationScheduler.Due || reservation.Kind != row.Kind || NotificationScheduler.Fingerprint(reservation) != row.SourceFingerprint) return (Cancelled, "Changed", null);
            var songId = reservation.PartId is null ? null : await db.TimeParts.AsNoTracking().Where(p => p.Id == reservation.PartId && p.EventId == row.EventId && p.DeletedAt == null).Select(p => p.SongId).SingleOrDefaultAsync(ct);
            if (!(await NotificationScheduler.MailRecipientsAsync(db, row.EventId, row.Kind, songId, ct)).Contains(row.UserId)) return (Cancelled, "Recipient", null); // 本人の設定が今もON・今も対象
            if (row.Kind == NotificationScheduler.Opening)
            {
                if (reservation.ReferenceAt is not { } reference) return (Cancelled, "Changed", null);
                at = DateTimeOffset.FromUnixTimeSeconds(reference);
            }
            else
            {
                CalculatedTimetable? table;
                try { table = await NotificationReader.LoadTimetableAsync(db, ev, ct); }
                catch (ValidationException) { table = null; }
                var part = table?.Rows.FirstOrDefault(r => r.Id == reservation.PartId);
                if (part is null) return (Cancelled, "Part", null);
                partTitle = part.Title; at = part.Start;
            }
        }
        try
        {
            var (template, common) = await MailTemplateStore.LoadAsync(db, MailTemplateValues.ForEvent(row.Kind, ev.Title, partTitle, at).KindId, ct); // 読取だけ。読めなければ既定
            return (null, "Send", EventMailComposer.Compose(row.Id, row.Kind, user.Email, ev.Title, partTitle, at, template, common));
        }
        catch (ArgumentException) { return (Failed, "Payload", null); } // 件名・宛先に使えない値
    }

    // claim が一致する行だけを確定する。0行（lease切れで他へ移った）は何もしない。
    static Task<int> FinishEventMailAsync(ApplicationDbContext db, EventMailDelivery row, string claim, string status, string? error, long due, long? sentAt, int attemptsDelta, CancellationToken ct) =>
        EventMails(db).Where(d => d.Id == row.Id && d.Status == Sending && d.Claim == claim)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, status).SetProperty(d => d.Error, error).SetProperty(d => d.Due, due).SetProperty(d => d.SentAt, sentAt)
                .SetProperty(d => d.Attempts, d => d.Attempts + attemptsDelta).SetProperty(d => d.Claim, (string?)null).SetProperty(d => d.LeaseUntil, (long?)null), ct);
}
