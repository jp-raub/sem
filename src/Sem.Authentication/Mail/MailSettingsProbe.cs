using System.Net;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
namespace Sem.Authentication.Mail;

/// <summary>
/// 管理者が入力したSMTPホストへの接続先アドレスの規則（SSRF対策。MAIL-SETTINGS-WEB-DESIGN 9章）。
/// 名前解決後の<b>全</b>アドレスを検査し、1つでも内部向け（ループバック・プライベート・リンクローカル（メタデータの 169.254.169.254 を含む）・CGNAT・ULA・
/// サイトローカル・マルチキャスト・未指定・文書用・ベンチマーク・6to4／NAT64／Teredo・IPv4互換）なら接続しない。
/// 接続は<b>検査したIPへ直接</b>行い（DNS rebinding 対策）、TLSのSNI・証明書検証はホスト名のまま（MailKit の <c>ConnectAsync(Socket, host, …)</c>）。
/// 理由は区別して返さない（例外は値を持たない）。
/// </summary>
public static class MailEndpointGuard
{
    /// <summary>製品の規則。ループバックも拒否する。</summary>
    public static bool AllowsAddress(IPAddress address) => Allows(address, allowLoopback: false);

    internal static bool Allows(IPAddress address, bool allowLoopback)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return allowLoopback; // 検査用の差し込み口（MailProbeOverride）だけが許す
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork) return PublicV4(b);
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal || address.IsIPv6Teredo) return false;
        if (b.Take(12).All(x => x == 0)) return false; // ::／::1以外のIPv4互換（::a.b.c.d）
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false; // 2001:db8::/32 文書用
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] < 0x02) return false; // 2001::/23 のうち IETF 予約（Teredo・ベンチマーク等）
        if (b[0] == 0x01 && b[1] == 0x00 && b.Skip(2).Take(6).All(x => x == 0)) return false; // 100::/64 破棄
        if (b[0] == 0x20 && b[1] == 0x02) return false; // 2002::/16 6to4（内部のIPv4を埋め込める）
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b) return false; // 64:ff9b::/96・/48 NAT64
        return true;
    }

    static bool PublicV4(byte[] b) =>
        !(b[0] is 0 or 10 or 127 || b[0] == 100 && b[1] is >= 64 and <= 127 || b[0] == 169 && b[1] == 254 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
          b[0] == 192 && b[1] == 168 || b[0] == 192 && b[1] == 0 && b[2] is 0 or 2 || b[0] == 192 && b[1] == 88 && b[2] == 99 ||
          b[0] == 198 && b[1] is 18 or 19 || b[0] == 198 && b[1] == 51 && b[2] == 100 || b[0] == 203 && b[1] == 0 && b[2] == 113 || b[0] >= 224);

    /// <summary>製品の接続（名前解決は OS の DNS、ループバック不可）。送信器（DBの有効設定）とテスト送信が使う。</summary>
    internal static Task<Socket> ConnectAsync(string host, int port, CancellationToken ct) => ConnectAsync(host, port, null, false, ct);

    /// <summary>名前解決→全アドレスを検査→検査したアドレスへ順に接続。IPリテラルは受け付けない（入力検査でも拒否済み）。</summary>
    internal static async Task<Socket> ConnectAsync(string host, int port, Func<string, CancellationToken, Task<IPAddress[]>>? resolve, bool allowLoopback, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out _)) throw new MailAddressBlockedException();
        var addresses = resolve is null ? await Dns.GetHostAddressesAsync(host, ct) : await resolve(host, ct);
        if (addresses.Length == 0 || addresses.Any(a => !Allows(a, allowLoopback))) throw new MailAddressBlockedException();
        Exception? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), ct);
                return socket;
            }
            catch (SocketException e) { socket.Dispose(); last = e; }
            catch { socket.Dispose(); throw; }
        }
        throw last ?? new SocketException();
    }
}

/// <summary>規則に反する接続先。値は持たない（ホスト・アドレスを例外へ入れない）。</summary>
internal sealed class MailAddressBlockedException : Exception { }

/// <summary>テスト送信の結果。応答・画面へは固定の結果コード（<see cref="MailProbe.Code"/>）だけを出し、SMTP応答本文・ホストは返さない。</summary>
public enum MailProbeResult { Accepted, AddressRejected, ConnectFailed, TlsFailed, AuthFailed, Rejected, Timeout }

/// <summary>
/// 検査用の差し込み口（MAIL-SETTINGS-WEB-DESIGN 10章③）。<b>tests だけ</b>が DI へ登録する internal 型で、製品は登録しない（既定は null＝製品の規則）。
/// 許すのはループバック（プライベート等は許さない）・平文の偽SMTP・改訂ポート（587／465／2525）から偽SMTPのポートへの写像・名前解決の差し替えだけ。
/// </summary>
internal sealed class MailProbeOverride
{
    public bool AllowLoopback { get; set; }
    public SecureSocketOptions? Security { get; init; }
    public Func<int, int>? PortMap { get; init; }
    public Func<string, CancellationToken, Task<IPAddress[]>>? Resolve { get; init; }
}

/// <summary>テスト送信の接続先と認証情報。パスワードは平文のため、呼び出し側が送信の直前に復号して渡し、使い終えたら捨てる。</summary>
internal sealed record MailProbeTarget(string Host, int Port, MailSecurity Security, string? Username, string? Password, string FromAddress, string FromDisplayName)
{
    public override string ToString() => "MailProbeTarget(redacted)";
}

/// <summary>
/// 候補の設定で検証メールを1通だけ直接送る（MAIL-SETTINGS-WEB-DESIGN 5章②）。送信器（<see cref="ConfiguredEmailSender"/>）を通さず、有効設定を変えない。
/// 接続は <see cref="MailEndpointGuard"/> を通し、TLSの証明書検証は既定のまま（緩めない）。ログは出さず、例外本文・応答本文を結果へ入れない。
/// </summary>
internal static class MailProbe
{
    public static string Code(MailProbeResult r) => r switch
    {
        MailProbeResult.Accepted => "accepted",
        MailProbeResult.AddressRejected => "address-rejected",
        MailProbeResult.ConnectFailed => "connect-failed",
        MailProbeResult.TlsFailed => "tls-failed",
        MailProbeResult.AuthFailed => "auth-failed",
        MailProbeResult.Rejected => "rejected",
        _ => "timeout",
    };

    /// <summary>
    /// 接続確認だけ（接続・TLS・ログイン。<b>メールは送らない</b>。T61）。結果は <see cref="MailProbeResult.Accepted"/>（確認できた）か失敗の固定コード。
    /// 接続先は送信と同じ <see cref="MailEndpointGuard"/> を通す（SSRF対策）。
    /// </summary>
    public static Task<MailProbeResult> CheckAsync(MailProbeTarget target, TimeSpan timeout, MailProbeOverride? test, CancellationToken ct) =>
        RunAsync(target, timeout, test, async (client, token) =>
        {
            try { await client.DisconnectAsync(true, CancellationToken.None); } catch (Exception e) when (e is not OperationCanceledException) { }
            return MailProbeResult.Accepted;
        }, ct);

    public static Task<MailProbeResult> SendAsync(MailProbeTarget target, OutgoingEmail mail, TimeSpan timeout, MailProbeOverride? test, CancellationToken ct) =>
        RunAsync(target, timeout, test, async (client, token) =>
        {
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(target.FromDisplayName, target.FromAddress));
            message.To.Add(MailboxAddress.Parse(mail.Recipient));
            message.Subject = mail.Subject;
            message.MessageId = mail.MessageId.Trim('<', '>');
            message.Body = new TextPart("plain") { Text = mail.TextBody };
            try { await client.SendAsync(message, token); }
            catch (SmtpCommandException) { return MailProbeResult.Rejected; }
            try { await client.DisconnectAsync(true, CancellationToken.None); } catch (Exception e) when (e is not OperationCanceledException) { }
            return MailProbeResult.Accepted;
        }, ct);

    /// <summary>接続（<see cref="MailEndpointGuard"/>）→TLS→ログイン（ユーザー名があるとき）まで行い、<paramref name="session"/> へ渡す。結果コードは接続確認と送信で共通。</summary>
    static async Task<MailProbeResult> RunAsync(MailProbeTarget target, TimeSpan timeout, MailProbeOverride? test,
        Func<SmtpClient, CancellationToken, Task<MailProbeResult>> session, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var port = test?.PortMap?.Invoke(target.Port) ?? target.Port;
        var security = test?.Security ?? SmtpEmailSender.Options(target.Security);
        Socket socket;
        try { socket = await MailEndpointGuard.ConnectAsync(target.Host, port, test?.Resolve, test?.AllowLoopback == true, deadline.Token); }
        catch (MailAddressBlockedException) { return MailProbeResult.AddressRejected; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return MailProbeResult.Timeout; }
        catch (Exception) { return MailProbeResult.ConnectFailed; } // 名前解決の失敗・接続拒否（理由は区別しない）

        // 全体の期限（deadline）を先に効かせる。MailKit の読み書きの期限はそれより長くし、無応答を timeout として区別する。
        using var client = new SmtpClient { Timeout = (int)(timeout + TimeSpan.FromSeconds(5)).TotalMilliseconds };
        try
        {
            try { await client.ConnectAsync(socket, target.Host, port, security, deadline.Token); }
            catch (Exception e) when (e is SslHandshakeException or NotSupportedException) { return MailProbeResult.TlsFailed; } // STARTTLS非対応もTLS失敗
            catch (Exception e) when (e is not OperationCanceledException) { return deadline.IsCancellationRequested ? MailProbeResult.Timeout : MailProbeResult.ConnectFailed; }
            if (target.Username is not null)
            {
                try { await client.AuthenticateAsync(target.Username, target.Password ?? "", deadline.Token); }
                catch (Exception e) when (e is AuthenticationException or NotSupportedException or SmtpCommandException) { return MailProbeResult.AuthFailed; }
            }
            return await session(client, deadline.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return MailProbeResult.Timeout; }
        catch (Exception) { return deadline.IsCancellationRequested ? MailProbeResult.Timeout : MailProbeResult.ConnectFailed; } // 通信断・プロトコル違反（本文は返さない）
        finally { socket.Dispose(); }
    }
}
