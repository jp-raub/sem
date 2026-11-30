namespace Sem.Authentication;

/// <summary>
/// 管理者が始めるパスキー復旧の調整値。いずれも正本で<b>未確定</b>の暫定値（旧実装の値を踏襲）。確定時はここだけを変える。
/// メール変更の<see cref="EmailChangeOptions"/>・パスキー追加の<see cref="PasskeyAdditionOptions"/>・招待登録の<see cref="JoinOptions"/>とは
/// 意図的に共有しない（一方を確定・変更しても他方へ波及させないため）。
/// </summary>
public sealed class PasskeyRecoveryOptions
{
    /// <summary>管理者の再認証に使うchallengeの有効期間（暫定: 5分）。一回限り。</summary>
    public TimeSpan ChallengeLifetime { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>復旧リンクの有効期間（暫定: 15分）。開始時に1回だけ固定し、再送しても延びない。</summary>
    public TimeSpan RecoveryLifetime { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>管理者の再認証失敗の上限回数（暫定: 窓の中で5回）。到達で窓の間、管理者の復旧操作を止める。</summary>
    public int MaxFailures { get; set; } = 5;
    /// <summary>失敗を数える窓（暫定: 15分）。</summary>
    public TimeSpan FailureWindow { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>対象ごとのメール送信（開始・再送）の上限回数（暫定: 窓の中で3回）。</summary>
    public int MaxSends { get; set; } = 3;
    /// <summary>送信回数を数える窓（暫定: 1時間）。</summary>
    public TimeSpan SendWindow { get; set; } = TimeSpan.FromHours(1);
    /// <summary>送信の最短間隔（暫定: 60秒）。</summary>
    public TimeSpan SendInterval { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>IP別の上限（暫定: 1分あたり30回）。レート制限ポリシー<c>sem-admin-recovery</c>。</summary>
    public int IpPermitLimit { get; set; } = 30;
    /// <summary>ユーザー別（管理者別）の上限（暫定: 1分あたり20回）。認証後に処理内で数える。</summary>
    public int UserPermitLimit { get; set; } = 20;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
    // ---- 本人が復旧を完了する側（WP05 PR②）。管理者側の値とは別に持つ。いずれも正本で未確定の暫定値 ----
    /// <summary>メール確認後の「新しいキー登録」の猶予（暫定: 確認から5分）。実際の期限は復旧リンクの全体期限との<b>早い方</b>。延長しない。</summary>
    public TimeSpan GrantLifetime { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>本人側の失敗の上限回数（暫定: 窓の中で5回）。到達で復旧操作をExpiredにする（アカウントは無効のまま。管理者が再開始する）。</summary>
    public int MaxUserFailures { get; set; } = 5;
    /// <summary>本人側の失敗を数える窓（暫定: 15分）。</summary>
    public TimeSpan UserFailureWindow { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>本人側API（<c>/api/recovery/*</c>）のIP別上限（暫定: 1分あたり30回）。レート制限ポリシー<c>sem-recovery</c>。</summary>
    public int SelfIpPermitLimit { get; set; } = 30;
    /// <summary>本人側APIの復旧操作別の上限（暫定: 1分あたり20回）。限定Cookieの確認後に処理内で数える。</summary>
    public int SelfUserPermitLimit { get; set; } = 20;
}
