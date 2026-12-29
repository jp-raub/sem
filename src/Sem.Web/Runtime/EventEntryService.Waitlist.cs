using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 観覧のキャンセル待ちの取り下げ（<c>POST /api/ui/events/{id}/my-waitlist-cancel</c>、本文は <c>{}</c>）。
/// 本人の行だけを消す（登録の取り消しと違い、イベントごとの許可設定・管理者の承認・フェーズは問わない。順番待ちをやめるだけで、確定した登録ではないため）。
/// 値の指定に近い冪等な操作：行があれば削除して <c>cancelled</c>、無ければ何も書かず <c>already</c>。行を消したときだけ監査（<see cref="EventWaitlistService.WaitCancelledAction"/>）を書く。
/// </summary>
public sealed partial class EventEntryService
{
    public Task<EventEntryResult> CancelWaitlistAsync(AccountPasskeySession s, string eventId, CancellationToken ct) =>
        InTransactionAsync(() => CancelWaitlistCoreAsync(s, eventId, ct), ct);

    async Task<EventEntryResult> CancelWaitlistCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var (status, e, _, _) = await AuthorizeCoreAsync(s, eventId, now, ct);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        var me = s.UserId;
        if (await db.EventSpectatorWaits.Where(x => x.EventId == eventId && x.UserId == me).ExecuteDeleteAsync(ct) != 1) return new(EventEntryStatus.Ok, Code: "already");
        db.Audits.Add(new Audit { ActorId = me, Action = EventWaitlistService.WaitCancelledAction, EntityId = eventId, Detail = "観覧のキャンセル待ちを取り下げ", At = now.ToUnixTimeSeconds() });
        if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventEntryStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventEntryStatus.Ok, Code: "cancelled");
    }
}
