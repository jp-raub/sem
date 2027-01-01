using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 観覧のキャンセル待ち（上限に達した観覧申込みだけが対象。演奏登録は対象外）。
/// ・受け入れるかはイベントごと（<c>SessionEvents.WaitlistEnabled</c>。既定false）。期限（<c>WaitlistDeadline</c>。null なら開催日の7日前の終日＝日本時間 23:59:59.999）まで申込める。
/// ・枠が空いたとき（先着の観覧者・演奏者の取り消し、管理者による解除、上限の引き上げ）に、<see cref="PromoteAsync"/> が先着順（<c>Sequence</c>）に <c>EventSpectators</c> へ繰り上げ、本人の受信箱へ通知する。
/// ・期限を過ぎると、新規の申込みも繰り上げも行わない（キャンセル待ちは期限切れとして残り、本人が取り下げられる）。
/// ・呼び出し側の BEGIN IMMEDIATE のトランザクション内で呼ぶ。保存はここで行い、失敗は呼び出し側が全体を巻き戻す。
/// </summary>
public static class EventWaitlistService
{
    public const string PromotedAction = "SpectatorPromoted", WaitRegisteredAction = "SpectatorWaitRegistered", WaitCancelledAction = "SpectatorWaitCancelled";
    public const string NoticeKind = "waitlist-promoted";
    static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    /// <summary>キャンセル待ちの期限。設定が無ければ開催日の7日前の終日（日本時間）の終わり。開催日時が読めなければ null。</summary>
    public static DateTimeOffset? Deadline(string scheduledDate, string? stored)
    {
        if (stored is not null && EventListReader.Instant(stored) is { } d) return d;
        if (EventListReader.Instant(scheduledDate) is not { } s) return null;
        var day = s.ToOffset(Jst).Date.AddDays(-7);
        return new DateTimeOffset(day, Jst).AddDays(1).AddMilliseconds(-1);
    }

    public static bool Open(SessionEvent e, DateTimeOffset now) => e.WaitlistEnabled && Deadline(e.ScheduledDate, e.WaitlistDeadline) is { } d && now <= d;

    /// <summary>演奏者（削除されていない曲・パート定義の枠を持つ人）と観覧者のユニーク人数。</summary>
    public static async Task<int> PeopleAsync(ApplicationDbContext db, string eventId, CancellationToken ct)
    {
        var performers = await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && x.AssignedUserId != null &&
            db.Songs.Any(g => g.Id == x.SongId && g.EventId == eventId && g.DeletedAt == null) &&
            db.EventPartDefinitions.Any(d => d.Id == x.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null)).Select(x => x.AssignedUserId!).Distinct().ToListAsync(ct);
        return performers.Union(await db.EventSpectators.AsNoTracking().Where(x => x.EventId == eventId).Select(x => x.UserId).ToListAsync(ct), StringComparer.Ordinal).Count();
    }

    /// <summary>空きがある限り、先着のキャンセル待ちを観覧へ繰り上げる。繰り上げた人数を返す。</summary>
    public static async Task<int> PromoteAsync(ApplicationDbContext db, string eventId, DateTimeOffset now, CancellationToken ct)
    {
        var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Select(x => new { x.Id, x.Title, x.Capacity, x.ScheduledDate, x.WaitlistDeadline }).SingleOrDefaultAsync(ct);
        if (e is null) return 0;
        if (Deadline(e.ScheduledDate, e.WaitlistDeadline) is not { } deadline || now > deadline) return 0;
        var waits = await db.EventSpectatorWaits.AsNoTracking().Where(x => x.EventId == eventId).OrderBy(x => x.Sequence).ToListAsync(ct);
        if (waits.Count == 0) return 0;
        var people = await PeopleAsync(db, eventId, ct);
        var stamp = ProfileQrService.Format(now);
        var at = now.ToUnixTimeSeconds();
        var promoted = 0;
        foreach (var w in waits)
        {
            if (e.Capacity is { } cap && people >= cap) break;
            var already = await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == w.UserId, ct) ||
                await db.SongParts.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.AssignedUserId == w.UserId, ct);
            var enabled = await db.Users.AsNoTracking().AnyAsync(u => u.Id == w.UserId && u.Enabled, ct);
            if (await db.EventSpectatorWaits.Where(x => x.EventId == eventId && x.UserId == w.UserId).ExecuteDeleteAsync(ct) != 1) continue;
            if (already || !enabled) continue; // 既に参加済み・無効なアカウントの行は、繰り上げずに片付ける。
            db.EventSpectators.Add(new EventSpectator { EventId = eventId, UserId = w.UserId, RegisteredAt = stamp, RegisteredBy = w.RegisteredBy });
            db.Audits.Add(new Audit { ActorId = w.UserId, Action = PromotedAction, EntityId = eventId, Detail = "観覧のキャンセル待ちから繰り上げ", At = at });
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            if (await db.EventParticipantStates.Where(x => x.EventId == eventId && x.UserId == w.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.RowVersion, x => x.RowVersion + 1), ct) == 0)
            {
                db.EventParticipantStates.Add(new EventParticipantState { EventId = eventId, UserId = w.UserId, RowVersion = 1 });
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
            }
            await InboxNotifications.AddAsync(db, NoticeKind, eventId + "|" + w.Sequence, [w.UserId], RegistrationNotices.QuotedTitle(e.Title) + "の観覧がキャンセル待ちから繰り上がりました",
                $"イベント「{e.Title}」の観覧に空きが出たため、キャンセル待ちから観覧の参加が確定しました。内容はイベントの画面で確認してください。", at, ct);
            await NoticeDeliveryPlanner.AdmitAsync(db, RegistrationNotices.SettingKind, NoticeKind, eventId + "|" + w.Sequence, [w.UserId], at, null, ct); // Push（繰り上がりは本人の操作ではないので、端末の除外はなし）
            db.ChangeTracker.Clear();
            people++; promoted++;
        }
        return promoted;
    }
}
