namespace Sem.Authentication;

/// <summary>
/// 確認メール再送の回数・間隔を、追加手続きごとに数える。メモリ上・有界。再起動で消えてよい（上限が緩むだけで、
/// 手続き自体の期限は行のExpiresが決める）。
/// </summary>
public sealed class PasskeyAdditionResendThrottle
{
    const int Capacity = 4096;
    readonly object gate = new();
    readonly Dictionary<string, (int Count, DateTimeOffset Next, DateTimeOffset Until)> state = [];
    /// <summary>最初の送信（再認証の完了時）を記録する。直後の再送も最短間隔の対象にする。再送の回数には数えない。</summary>
    public void Start(string additionId, DateTimeOffset now, TimeSpan interval, DateTimeOffset until)
    {
        lock (gate)
        {
            foreach (var key in state.Where(e => e.Value.Until <= now).Select(e => e.Key).ToArray()) state.Remove(key);
            if (state.Count < Capacity) state[additionId] = (0, now + interval, until);
        }
    }
    public bool TryEnter(string additionId, DateTimeOffset now, TimeSpan interval, int max, DateTimeOffset until)
    {
        lock (gate)
        {
            foreach (var key in state.Where(e => e.Value.Until <= now).Select(e => e.Key).ToArray()) state.Remove(key);
            state.TryGetValue(additionId, out var current);
            if (current.Count >= max && state.ContainsKey(additionId)) return false;
            if (state.ContainsKey(additionId) && current.Next > now) return false;
            if (!state.ContainsKey(additionId) && state.Count >= Capacity) return false;
            state[additionId] = (current.Count + 1, now + interval, until);
            return true;
        }
    }
}

/// <summary>ユーザー別の固定窓。IP別の制限（レート制限ポリシー）は認証前に評価されるため、ユーザー別はここで数える。</summary>
public sealed class AccountPasskeyUserLimiter
{
    const int Capacity = 4096;
    readonly object gate = new();
    readonly Dictionary<string, (DateTimeOffset Start, int Count)> windows = [];
    public bool TryEnter(string userId, DateTimeOffset now, int limit, TimeSpan window)
    {
        lock (gate)
        {
            foreach (var key in windows.Where(e => e.Value.Start + window <= now).Select(e => e.Key).ToArray()) windows.Remove(key);
            if (!windows.TryGetValue(userId, out var current))
            {
                if (windows.Count >= Capacity) return false;
                windows[userId] = (now, 1);
                return true;
            }
            if (current.Count >= limit) return false;
            windows[userId] = (current.Start, current.Count + 1);
            return true;
        }
    }
}
