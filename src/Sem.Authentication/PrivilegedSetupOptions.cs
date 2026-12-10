namespace Sem.Authentication;

/// <summary>
/// ホスト運用者が発行する特権初期設定（WP05 PR③a）の調整値。いずれも正本で<b>未確定</b>の暫定値。確定時はここだけを変える。
/// 他フロー（<see cref="JoinOptions"/>・<see cref="PasskeyRecoveryOptions"/>等）とは意図的に共有しない。
/// </summary>
public sealed class PrivilegedSetupOptions
{
    /// <summary>運用者が発行する確認リンクの有効期間（暫定: 1時間）。<c>SiteStates.PendingUntil</c>にも同じ値を置く。</summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromHours(1);
    /// <summary>メール確認後の「最初のキー登録」の猶予（暫定: 確認から10分と確認リンクの全体期限の早い方）。延長しない。</summary>
    public TimeSpan GrantLifetime { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>
    /// 端末表示（<c>setup-privileged --link-to-terminal</c>。メール未設定のときだけの例外。MAIL-SETTINGS-WEB-DESIGN 4.1 案A・QMAIL1）のリンクの有効期間（暫定: 15分。メールの1時間より短い）。
    /// </summary>
    public TimeSpan TerminalTokenLifetime { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>端末表示のリンクを確認した後の猶予（暫定: 45分。メール送信設定の候補保存→テスト送信→到達確認→切替→最初のキー登録まで）。<c>PendingUntil</c>＝発行＋リンク＋猶予。延長しない。</summary>
    public TimeSpan TerminalGrantLifetime { get; set; } = TimeSpan.FromMinutes(45);
    /// <summary>公開API（<c>/api/setup/*</c>）のIP別上限（暫定: 1分あたり30回）。レート制限ポリシー<c>sem-setup</c>。</summary>
    public int IpPermitLimit { get; set; } = 30;
    /// <summary>公開APIの特権アカウント別上限（暫定: 1分あたり20回）。限定Cookieの確認後に処理内で数える。</summary>
    public int UserPermitLimit { get; set; } = 20;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}
