namespace Sem.Web.Runtime.PushDelivery;

/// <summary>Push送信の結果（WP25 PR⑤）。Accepted は「Pushサービスが受理した」だけを意味し、端末への到達・表示を保証しない。</summary>
public enum PushSendOutcome
{
    /// <summary>Pushサービスが受理した（2xx）。</summary>
    Accepted,
    /// <summary>送信設定（VAPID鍵・件名・公開鍵の一致）が無い。成功にしない。</summary>
    NotConfigured,
    /// <summary>再試行できる失敗（429・408・5xx・タイムアウト・接続失敗）。</summary>
    Transient,
    /// <summary>再試行しても成功しない失敗（400・401・403・413・その他4xx・3xx・許可されない宛先）。</summary>
    Permanent,
    /// <summary>購読が失効している（404・410）。呼び出し側は端末行を削除する。</summary>
    Gone
}

public readonly record struct PushSendResult(PushSendOutcome Outcome);

/// <summary>
/// 送信先。endpoint を含むため <see cref="ToString"/> では内容を出さない（ログ・例外への混入防止）。
/// payloadは持たない（暗号化は実装しない。受け取ったService Workerは固定文言を表示する）。
/// </summary>
public sealed class PushTarget
{
    public static readonly string[] Urgencies = ["very-low", "low", "normal", "high"];
    public string Endpoint { get; }
    public int TtlSeconds { get; }
    public string Urgency { get; }
    public PushTarget(string endpoint, int ttlSeconds, string urgency = "normal")
    {
        if (string.IsNullOrEmpty(endpoint) || ttlSeconds is < 0 or > 86400 || !Urgencies.Contains(urgency, StringComparer.Ordinal)) throw new ArgumentException("Invalid push target.");
        Endpoint = endpoint; TtlSeconds = ttlSeconds; Urgency = urgency;
    }
    public override string ToString() => "PushTarget(redacted)";
}

/// <summary>業務側へ例外を投げず結果で返す（呼び出し側のキャンセルだけは <see cref="OperationCanceledException"/>）。</summary>
public interface IPushSender
{
    Task<PushSendResult> SendAsync(PushTarget target, CancellationToken cancellationToken);
}

/// <summary>送信設定が無いとき。常に NotConfigured を返し、成功を偽装しない。</summary>
public sealed class DisabledPushSender : IPushSender
{
    public Task<PushSendResult> SendAsync(PushTarget target, CancellationToken cancellationToken) =>
        Task.FromResult(new PushSendResult(PushSendOutcome.NotConfigured));
}
