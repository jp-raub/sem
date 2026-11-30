namespace Sem.Authentication;

/// <summary>
/// アカウントのパスキー追加・削除の調整値。いずれも正本で未確定の<b>暫定値</b>（旧実装の値を踏襲）。確定時はここだけを変える。
/// 招待登録の<see cref="JoinOptions"/>・ログインの<see cref="LoginAttemptStore.Lifetime"/>とは意図的に共有しない
/// （一方を確定・変更しても他方へ波及させないため）。
/// </summary>
public sealed class PasskeyAdditionOptions
{
    /// <summary>再認証後の追加手続き全体の期限（暫定: 15分）。再認証で固定し、再送しても延びない。</summary>
    public TimeSpan AdditionLifetime { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>メール確認後に作成操作ができる時間（暫定: 5分）。ただし全体期限を超えない。</summary>
    public TimeSpan RegistrationWindow { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>再認証・削除の確認に使うchallengeの有効期間（暫定: 5分）。一回限り。</summary>
    public TimeSpan ChallengeLifetime { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>確認メールの再送の上限回数（暫定: 1回の追加手続きにつき3回）。メモリ上・再起動で戻る。</summary>
    public int MaxResends { get; set; } = 3;
    /// <summary>確認メールの再送の最短間隔（暫定: 60秒）。</summary>
    public TimeSpan ResendInterval { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>IP別の上限（暫定: 1分あたり60回）。レート制限ポリシー<c>sem-account-passkey</c>。</summary>
    public int IpPermitLimit { get; set; } = 60;
    /// <summary>ユーザー別の上限（暫定: 1分あたり30回）。認証後に処理内で数える。</summary>
    public int UserPermitLimit { get; set; } = 30;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}
