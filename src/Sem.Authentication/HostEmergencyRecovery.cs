namespace Sem.Authentication;

/// <summary>
/// ホスト運用者が始める緊急復旧（WP05 PR③b）の調整値。いずれも正本で<b>未確定</b>の暫定値。確定時はここだけを変える。
/// 管理者が始める復旧の<see cref="PasskeyRecoveryOptions"/>・特権初期設定の<see cref="PrivilegedSetupOptions"/>とは意図的に共有しない。
/// </summary>
public sealed class HostEmergencyRecoveryOptions
{
    /// <summary>運用者が発行する復旧リンクの有効期間（暫定: 1時間）。<c>PasskeyRecoveryOperations.ExpiresAt</c>に置き、再発行でだけ更新する。</summary>
    public TimeSpan LinkLifetime { get; set; } = TimeSpan.FromHours(1);
    /// <summary>本人が確認した後の「新しいキー登録」の猶予（暫定: 確認から10分と復旧リンクの全体期限の早い方）。延長しない。</summary>
    public TimeSpan GrantLifetime { get; set; } = TimeSpan.FromMinutes(10);
}

/// <summary>
/// ホスト運用者起点の復旧（<c>HostEmergency</c>／<c>HostPrepared</c>）で、運用者コマンド（<c>Sem.Hosting</c>）と公開API（本人完了）が共有する<b>定数と純関数だけ</b>。
/// 復旧行の作成（<c>HostPrepared</c>）は運用者コマンドだけが行い、公開API側（<see cref="PasskeyRecoveryCompletionService"/>）は発行済みトークンを消費することしかできない。
/// HTTPの境界を持つ<c>Sem.Authentication</c>は<c>Sem.Hosting</c>を参照できないため、公開APIから運用者の処理は呼べない。
/// </summary>
public static class HostEmergencyRecovery
{
    public const string Mode = "HostEmergency";
    public const string ActorType = "HostOperator";
    /// <summary>運用者は個人のアカウントではないため、監査・復旧行のActorIdは固定の識別子にする（1〜128文字のCHECKに合う）。</summary>
    public const string ActorId = "host-operator";
    public const string PreparedStatus = "HostPrepared";
    public const int MinReasonLength = PasskeyRecoveryService.MinReasonLength, MaxReasonLength = PasskeyRecoveryService.MaxReasonLength;

    /// <summary>復旧リンクのトークンのハッシュ（管理者起点と同じ用途接頭辞。公開APIの確認が同じ関数で引く）。</summary>
    public static string TokenHash(string token) => AuthenticationSession.Hash(PasskeyRecoveryService.TokenPurpose + token);
    /// <summary>開始時の保存済みメール（正規化）のハッシュ。確認・完了時に現在のメールと照合し、変更されていれば拒否する。</summary>
    public static string OriginalEmailHash(string normalizedEmail) => AuthenticationSession.Hash(PasskeyRecoveryService.OriginalPurpose + normalizedEmail);
    /// <summary>理由はtrim後に3〜500文字（制御文字なし）。範囲外はnull。</summary>
    public static string? NormalizeReason(string raw) => PasskeyRecoveryService.NormalizeReason(raw);
}
