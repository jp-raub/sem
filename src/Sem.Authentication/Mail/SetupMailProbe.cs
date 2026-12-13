using System.Net;
using MailKit.Security;
namespace Sem.Authentication.Mail;

/// <summary>初回設定（初期化待ちホスト）の③で入力した値（docs/auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md 4.2）。パスワードは平文のため <see cref="ToString"/> で伏せ、送信の間だけ持つ。</summary>
public sealed record SetupMailInput(string Host, int Port, MailSecurity Security, string? Username, string? Password, string FromAddress, string FromDisplayName, string Recipient)
{
    public override string ToString() => "SetupMailInput(redacted)";
}

/// <summary>
/// 検査用の差し込み口（<see cref="MailProbeOverride"/> の公開の窓口）。<b>tests だけ</b>が渡し、製品は渡さない（null＝製品の規則：
/// <see cref="MailEndpointGuard"/> の接続先の検査とTLS）。
/// </summary>
public sealed class SetupMailProbeHooks
{
    public bool AllowLoopback { get; init; }
    public bool Plaintext { get; init; }
    public Func<int, int>? PortMap { get; init; }
    public Func<string, CancellationToken, Task<IPAddress[]>>? Resolve { get; init; }
}

/// <summary>初回設定の試し送信の公開の窓口。接続先の検査・送信・結果コードは管理画面のテスト送信（<see cref="MailProbe"/>）と同じ部品を使う。</summary>
public static class SetupMailProbe
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <returns>固定の結果コード（<c>accepted</c> など）。SMTPの応答本文・ホストは返さない。</returns>
    public static async Task<string> SendAsync(SetupMailInput input, OutgoingEmail mail, SetupMailProbeHooks? test, CancellationToken ct)
    {
        var target = new MailProbeTarget(input.Host, input.Port, input.Security, input.Username, input.Password, input.FromAddress, input.FromDisplayName);
        var hooks = test is null ? null : new MailProbeOverride
        {
            AllowLoopback = test.AllowLoopback, Security = test.Plaintext ? SecureSocketOptions.None : null, PortMap = test.PortMap, Resolve = test.Resolve,
        };
        return MailProbe.Code(await MailProbe.SendAsync(target, mail, Timeout, hooks, ct));
    }
}
