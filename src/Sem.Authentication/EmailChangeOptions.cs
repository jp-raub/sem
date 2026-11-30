namespace Sem.Authentication;

/// <summary>
/// メールアドレス変更の調整値。いずれも正本で<b>未確定</b>の暫定値（旧実装の値を踏襲）。確定時はここだけを変える。
/// アカウントのパスキー追加の<see cref="PasskeyAdditionOptions"/>・招待登録の<see cref="JoinOptions"/>とは意図的に共有しない
/// （一方を確定・変更しても他方へ波及させないため）。
/// </summary>
public sealed class EmailChangeOptions
{
    /// <summary>再認証に使うchallengeと、開始から再認証までの猶予（暫定: 5分）。一回限り。</summary>
    public TimeSpan ChallengeLifetime { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>再認証後の確認期限（暫定: 15分）。再認証で1回だけ固定し、再送しても延びない。</summary>
    public TimeSpan ConfirmationLifetime { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>失敗（再認証の検証失敗／確認トークンの誤り）の上限回数（暫定: 窓の中で5回）。到達で手続きを無効化し、窓の間は新しい試行も止める。</summary>
    public int MaxFailures { get; set; } = 5;
    /// <summary>失敗を数える窓（暫定: 15分）。操作の作り直し・取消でリセットしない（ユーザー別に保存）。</summary>
    public TimeSpan FailureWindow { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>メール送信（確認・使用中の通知・再送）の上限回数（暫定: 窓の中で3回）。</summary>
    public int MaxSends { get; set; } = 3;
    /// <summary>送信回数を数える窓（暫定: 1時間）。</summary>
    public TimeSpan SendWindow { get; set; } = TimeSpan.FromHours(1);
    /// <summary>送信の最短間隔（暫定: 60秒）。</summary>
    public TimeSpan SendInterval { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>IP別の上限（暫定: 1分あたり60回）。レート制限ポリシー<c>sem-account-email</c>。</summary>
    public int IpPermitLimit { get; set; } = 60;
    /// <summary>ユーザー別の上限（暫定: 1分あたり30回）。認証後に処理内で数える。</summary>
    public int UserPermitLimit { get; set; } = 30;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}
