using Microsoft.Extensions.Options;
namespace Sem.Web.Runtime;

/// <summary>
/// ロールバックの再認証の失敗ロック（EVENT-ROLLBACK-EXECUTE-DESIGN 3.7）。利用者ごとの失敗（再認証の消費が false の全部）を数え、
/// <see cref="EventAdminOptions.EventRollbackReauthFailureLimit"/> 回に達したら、その時点から <see cref="EventAdminOptions.EventRollbackReauthFailureWindow"/> の間ロックする。
/// メモリ上・有界（<see cref="Capacity"/>）。再起動で消えてよい（上限が緩むだけ）。満杯のときは新しい利用者の失敗を数えない（既存の利用者の計数・ロックは保つ）。
/// 残り回数・解除時刻は外へ返さない。シングルトン。
/// </summary>
public sealed class EventRollbackReauthLock(IOptions<EventAdminOptions> options)
{
    public const int Capacity = 4096;
    readonly object gate = new();
    readonly Dictionary<string, (DateTimeOffset Start, int Count, DateTimeOffset? LockedUntil)> state = [];

    void Purge(DateTimeOffset now, TimeSpan window)
    {
        foreach (var k in state.Where(e => e.Value.LockedUntil is { } until ? until <= now : e.Value.Start + window <= now).Select(e => e.Key).ToArray()) state.Remove(k);
    }

    /// <summary>この利用者が今ロック中か。</summary>
    public bool IsLocked(string userId, DateTimeOffset now)
    {
        lock (gate)
        {
            Purge(now, options.Value.EventRollbackReauthFailureWindow);
            return state.TryGetValue(userId, out var e) && e.LockedUntil is { } until && until > now;
        }
    }

    /// <summary>再認証の失敗を1回数える。</summary>
    public void RecordFailure(string userId, DateTimeOffset now)
    {
        var o = options.Value;
        lock (gate)
        {
            Purge(now, o.EventRollbackReauthFailureWindow);
            if (!state.TryGetValue(userId, out var e))
            {
                if (state.Count >= Capacity) return;
                e = (now, 0, null);
            }
            if (e.LockedUntil is not null) return; // ロック中は延長しない
            var count = e.Count + 1;
            state[userId] = count >= o.EventRollbackReauthFailureLimit ? (e.Start, count, now + o.EventRollbackReauthFailureWindow) : (e.Start, count, null);
        }
    }
}
