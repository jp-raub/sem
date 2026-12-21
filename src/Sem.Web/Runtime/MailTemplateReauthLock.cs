using Microsoft.Extensions.Options;
namespace Sem.Web.Runtime;

/// <summary>
/// リンクつき認証メールの文面の保存の再認証の失敗ロック（T30 ⑤ 段階B-2）。<see cref="EventRollbackReauthLock"/> と同じ規則（利用者ごとの失敗を数え、
/// <see cref="EventAdminOptions.MailTemplateReauthFailureLimit"/> 回に達したら <see cref="EventAdminOptions.MailTemplateReauthFailureWindow"/> の間ロック。メモリ上・有界・再起動で消えてよい。残り回数・解除時刻は外へ返さない）。
/// ロールバックとは別の調整値・別の計数で、互いの失敗を数えない。シングルトン。
/// </summary>
public sealed class MailTemplateReauthLock(IOptions<EventAdminOptions> options)
{
    public const int Capacity = 4096;
    readonly object gate = new();
    readonly Dictionary<string, (DateTimeOffset Start, int Count, DateTimeOffset? LockedUntil)> state = [];

    void Purge(DateTimeOffset now, TimeSpan window)
    {
        foreach (var k in state.Where(e => e.Value.LockedUntil is { } until ? until <= now : e.Value.Start + window <= now).Select(e => e.Key).ToArray()) state.Remove(k);
    }

    public bool IsLocked(string userId, DateTimeOffset now)
    {
        lock (gate)
        {
            Purge(now, options.Value.MailTemplateReauthFailureWindow);
            return state.TryGetValue(userId, out var e) && e.LockedUntil is { } until && until > now;
        }
    }

    public void RecordFailure(string userId, DateTimeOffset now)
    {
        var o = options.Value;
        lock (gate)
        {
            Purge(now, o.MailTemplateReauthFailureWindow);
            if (!state.TryGetValue(userId, out var e))
            {
                if (state.Count >= Capacity) return;
                e = (now, 0, null);
            }
            if (e.LockedUntil is not null) return; // ロック中は延長しない
            var count = e.Count + 1;
            state[userId] = count >= o.MailTemplateReauthFailureLimit ? (e.Start, count, now + o.MailTemplateReauthFailureWindow) : (e.Start, count, null);
        }
    }
}
