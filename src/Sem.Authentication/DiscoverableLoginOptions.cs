namespace Sem.Authentication;

/// <summary>
/// メールなしログインのoptions発行（passkey-options）の調整値。いずれも未確定の<b>暫定値</b>で、確定時はここだけを変える。
/// 同時保留の上限（総量・IP別）は <see cref="LoginAttemptStore"/> が持ち、メール指定の区画とは数えない。
/// </summary>
public sealed class DiscoverableLoginOptions
{
    /// <summary>IP別の上限（暫定: 1分あたり20回）。レート制限ポリシー<c>sem-native-login-discoverable</c>。</summary>
    public int IpPermitLimit { get; set; } = 20;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}
