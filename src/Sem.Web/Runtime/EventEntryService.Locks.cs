using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// パート参加の仮申し込み（ロック）。「パート参加を申し込み」を押した時点で、選んだ枠を <see cref="EventEntryLocks.Minutes"/> 分だけ本人のために押さえる。
/// 押さえている間、他の人には「他ユーザーが手続き中」と見せ、登録もできない。期限は押した時刻から数え、サーバーが <c>ExpiresAt</c> と現在時刻を返す
/// （画面の残り時間はこの2つの差で計算し、端末の時計のずれと画面の開き直しの影響を受けない）。期限が切れた行は次のロック操作で消す。
/// 押した時点で、本登録と同じ判定（フェーズ・兼務・参加人数・曲数）を行う。1枠でも押さえられなければ何も書かず、全体を拒否する。
/// </summary>
public static class EventEntryLocks
{
    /// <summary>仮申し込みの期限（分）。画面の表示とサーバーの判定が使う唯一の値。</summary>
    public const int Minutes = 5;
}

public sealed partial class EventEntryService
{
    /// <summary>仮申し込み。本登録と同じコアで判定し、通れば枠を押さえて期限を返す。</summary>
    public Task<EventEntryResult> LockAsync(AccountPasskeySession s, string eventId, string phaseId, string[] slotIds, CancellationToken ct) =>
        InTransactionAsync(() => RegisterCoreAsync(s, s.UserId, eventId, new EventEntryInput(Guid.NewGuid().ToString("N"), phaseId, slotIds), ct, acquireLock: true), ct);

    /// <summary>本人がこのイベントで押さえている仮申し込みをすべて手放す（閉じる・取り消し）。無ければ何もしない冪等な操作。</summary>
    public Task<EventEntryResult> ReleaseLocksAsync(AccountPasskeySession s, string eventId, CancellationToken ct) =>
        InTransactionAsync(async () =>
        {
            var (status, _, _, _) = await AuthorizeCoreAsync(s, eventId, clock.GetUtcNow(), ct);
            if (status != EventEntryStatus.Ok) throw new Abort(new(status));
            var released = await db.EventSlotLocks.Where(x => x.EventId == eventId && x.UserId == s.UserId).ExecuteDeleteAsync(ct);
            return new EventEntryResult(EventEntryStatus.Ok, Code: released > 0 ? "released" : "none");
        }, ct);

    // 期限内のロック（枠ID→持ち主）。期限は「ExpiresAt が現在より後」。文字列は固定長のUTC表記なので辞書順で比べられる。
    async Task<Dictionary<string, string>> ActiveLocksAsync(string eventId, DateTimeOffset now, CancellationToken ct)
    {
        var stamp = ProfileQrService.Format(now);
        return await db.EventSlotLocks.AsNoTracking().Where(x => x.EventId == eventId && x.ExpiresAt.CompareTo(stamp) > 0)
            .ToDictionaryAsync(x => x.SlotId, x => x.UserId, StringComparer.Ordinal, ct);
    }

    async Task<EventEntryResult> AcquireLocksAsync(string eventId, string subject, string[] slotIds, List<SlotRow> candidates, Dictionary<string, string> outcome, DateTimeOffset now, CancellationToken ct)
    {
        if (candidates.Count != slotIds.Length)
            return new(EventEntryStatus.Conflict, slotIds.Select(id => new EventEntrySlotResult(id, outcome.GetValueOrDefault(id, Unavailable))).ToArray(), Code: "slotUnavailable");
        var stamp = ProfileQrService.Format(now);
        await db.EventSlotLocks.Where(x => x.EventId == eventId && (x.ExpiresAt.CompareTo(stamp) <= 0 || x.UserId == subject)).ExecuteDeleteAsync(ct); // 期限切れと、本人の前の仮申し込み
        var expires = ProfileQrService.Format(now.AddMinutes(EventEntryLocks.Minutes));
        foreach (var slot in candidates) db.EventSlotLocks.Add(new EventSlotLock { SlotId = slot.Id, EventId = eventId, UserId = subject, LockedAt = stamp, ExpiresAt = expires });
        if (await db.SaveChangesAsync(ct) != candidates.Count) throw new Abort(new(EventEntryStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventEntryStatus.Ok, slotIds.Select(id => new EventEntrySlotResult(id, Locked)).ToArray(), LockExpiresAt: expires, ServerNow: stamp);
    }
}
