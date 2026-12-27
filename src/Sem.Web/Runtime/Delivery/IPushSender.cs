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
/// 本文（平文）と購読の鍵（p256dh＝65バイトの非圧縮点・auth＝16バイト）の組（T71 PR②）。<see cref="HttpPushSender"/> が RFC 8291 で暗号化して送る。
/// 平文は UTF-8 の1〜1024バイト。値（平文・鍵）は <see cref="ToString"/>・例外へ出さない。呼び出し側は送信の間だけ持ち、使い終えたら破棄する。
/// </summary>
public sealed class PushContent
{
    public byte[] Plaintext { get; }
    public byte[] P256dh { get; }
    public byte[] Auth { get; }
    public PushContent(byte[] plaintext, byte[] p256dh, byte[] auth)
    {
        if (plaintext is null || plaintext.Length is 0 or > PushPayloadEncryption.MaxAppPlaintextLength ||
            p256dh is null || p256dh.Length != PushPayloadEncryption.KeyIdLength || p256dh[0] != 0x04 ||
            auth is null || auth.Length != PushPayloadEncryption.AuthSecretLength) throw new ArgumentException("Invalid push content.");
        Plaintext = plaintext; P256dh = p256dh; Auth = auth;
    }
    public override string ToString() => "PushContent(redacted)";
}

/// <summary>
/// 送信先。endpoint を含むため <see cref="ToString"/> では内容を出さない（ログ・例外への混入防止）。
/// <see cref="Content"/> が null のときは本文なし（空本文。受け取ったService Workerは固定文言を表示する）。あるときは暗号化した本文を載せる（T71）。
/// </summary>
public sealed class PushTarget
{
    public static readonly string[] Urgencies = ["very-low", "low", "normal", "high"];
    public string Endpoint { get; }
    public int TtlSeconds { get; }
    public string Urgency { get; }
    public PushContent? Content { get; }
    public PushTarget(string endpoint, int ttlSeconds, string urgency = "normal", PushContent? content = null)
    {
        if (string.IsNullOrEmpty(endpoint) || ttlSeconds is < 0 or > 86400 || !Urgencies.Contains(urgency, StringComparer.Ordinal)) throw new ArgumentException("Invalid push target.");
        Endpoint = endpoint; TtlSeconds = ttlSeconds; Urgency = urgency; Content = content;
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

/// <summary>サービス全体のPush配信が有効か。スイッチは無く、VAPID設定が揃い送信器が有効（<see cref="DisabledPushSender"/> でない）かどうかだけで決まる。送信器の登録が無い（demo）ときは無効。</summary>
public static class PushAvailability
{
    public static bool IsConfigured(IPushSender? sender) => sender is not null and not DisabledPushSender;
}
