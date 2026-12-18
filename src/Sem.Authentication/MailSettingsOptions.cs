namespace Sem.Authentication;

/// <summary>
/// メール送信設定API（MAIL-SETTINGS-WEB-DESIGN 10章③）の調整値。期限は設計書5章の【判断】、回数はいずれも<b>未確定</b>の暫定値。確定時はここだけを変える。
/// 他フロー（<see cref="EmailChangeOptions"/>・<see cref="PasskeyAdditionOptions"/>等）とは意図的に共有しない。
/// </summary>
public sealed class MailSettingsOptions
{
    /// <summary>再認証（UV）のchallengeの有効期間（暫定: 5分）。一回限り・用途（submit／approve）とセッションに束縛。</summary>
    public TimeSpan ChallengeLifetime { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>変更承認URL（確認メールのリンク。T61）の有効期間（30分）。一回限り。旧の検証リンク（<c>msv:</c>。PR-3 で撤去）とは別の接頭辞で、旧リンクは承認に使えない。</summary>
    public TimeSpan ApprovalLifetime { get; set; } = TimeSpan.FromMinutes(30);
    /// <summary>接続確認・確認メール送信それぞれの上限時間（暫定: 15秒。送信器と同じ）。</summary>
    public TimeSpan TestSendTimeout { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>確認メール送信（submit・resend）の利用者別上限（暫定: 1時間に5回）。踏み台化・ポートスキャナー化の抑止。</summary>
    public int TestSendUserLimit { get; set; } = 5;
    /// <summary>確認メール送信のIP別上限（暫定: 1時間に10回）。</summary>
    public int TestSendIpLimit { get; set; } = 10;
    public TimeSpan TestSendWindow { get; set; } = TimeSpan.FromHours(1);
    /// <summary>承認（approve）の利用者別上限（暫定: 15分に5回。成功も数える）。</summary>
    public int VerifyUserLimit { get; set; } = 5;
    public TimeSpan VerifyWindow { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>APIのIP別上限（暫定: 1分あたり60回）。レート制限ポリシー<c>sem-admin-mail-settings</c>。</summary>
    public int IpPermitLimit { get; set; } = 60;
    /// <summary>APIの利用者別上限（暫定: 1分あたり30回）。認証後に処理内で数える。</summary>
    public int UserPermitLimit { get; set; } = 30;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}
