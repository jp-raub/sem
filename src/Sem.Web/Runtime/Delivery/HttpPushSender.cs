using System.Net;
using System.Net.Sockets;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>送信先として許す endpoint と接続先アドレスの規則（SSRF対策）。本番は <see cref="ProductionPushEndpointPolicy"/> だけ。検査用の別実装は tests 内にだけ置く。</summary>
public interface IPushEndpointPolicy
{
    bool AllowsEndpoint(string endpoint);
    bool AllowsAddress(IPAddress address);
}

/// <summary>
/// 本番の規則。endpoint は登録時と同じ <see cref="PushDeviceRules"/> の許可規則（https・443・許可ホストの完全一致・IPリテラル／localhost不可）。
/// 接続先アドレスは、ループバック・プライベート・リンクローカル・CGNAT・マルチキャスト・未指定・予約を拒否する（許可ホストのDNSが内部を指しても接続しない）。
/// </summary>
public sealed class ProductionPushEndpointPolicy : IPushEndpointPolicy
{
    public static readonly ProductionPushEndpointPolicy Instance = new();
    ProductionPushEndpointPolicy() { }
    public bool AllowsEndpoint(string endpoint) => PushDeviceRules.IsAllowedEndpoint(endpoint);
    public bool AllowsAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None)) return false;
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return !(b[0] is 0 or 10 or 127 || b[0] == 100 && b[1] is >= 64 and <= 127 || b[0] == 169 && b[1] == 254 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
                     b[0] == 192 && b[1] == 168 || b[0] == 192 && b[1] == 0 && b[2] is 0 or 2 || b[0] == 198 && b[1] is 18 or 19 || b[0] == 198 && b[1] == 51 && b[2] == 100 ||
                     b[0] == 203 && b[1] == 0 && b[2] == 113 || b[0] >= 224);
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal || address.IsIPv6Teredo ||
                     b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8);
        return false;
    }
}

/// <summary>規則に反する接続先。内部用の例外で、値は持たない。</summary>
sealed class PushAddressBlockedException : Exception { }

/// <summary>
/// Web Push（VAPID。RFC 8030／8292）の送信（WP25 PR⑤）。本文は <see cref="PushTarget.Content"/> があるときだけ <see cref="PushPayloadEncryption"/>（RFC 8291 aes128gcm）で暗号化して載せる（T71 PR②）。
/// 無いときは従来どおり空本文のPOST（ヘッダーも従来のまま）。本文あり：<c>Content-Encoding: aes128gcm</c>・<c>Content-Type: application/octet-stream</c>。<c>Topic</c>・<c>Crypto-Key</c>・<c>Encryption</c> は付けない。
/// 暗号化は送信のたびにやり直す（saltと使い捨て鍵を再利用しない）。AES-GCMが使えない環境は NotConfigured、鍵の形の誤りは Permanent。
/// <c>Authorization: vapid t=&lt;ES256 JWT&gt;, k=&lt;公開鍵&gt;</c>（aud＝endpointのorigin・exp＝1時間）・<c>TTL</c>・<c>Urgency</c>。
/// HttpClient はタイムアウト付き・リダイレクト不追従・プロキシ／Cookie不使用。endpoint は送信直前にも規則で再検証し、接続先アドレスも接続時に検査する。
/// 鍵・endpoint・JWT・応答本文は例外・戻り値へ出さない（応答本文は読まない）。公開鍵が秘密鍵と一致しない・鍵が読めない場合は NotConfigured。
/// </summary>
public sealed class HttpPushSender : IPushSender, IDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    readonly PushVapidSettings settings;
    readonly TimeProvider clock;
    readonly IPushEndpointPolicy policy;
    readonly HttpClient http;
    readonly object gate = new();
    PushVapidSigner? signer;

    /// <summary>本番の構成（<see cref="ProductionPushEndpointPolicy"/> 固定）。</summary>
    public HttpPushSender(PushVapidSettings settings, TimeProvider clock) : this(settings, clock, ProductionPushEndpointPolicy.Instance, DefaultTimeout) { }

    /// <summary>規則とタイムアウトを指定する構成（検査用。本番のDI登録は上の2引数版だけを使う）。</summary>
    public HttpPushSender(PushVapidSettings settings, TimeProvider clock, IPushEndpointPolicy policy, TimeSpan timeout)
    {
        this.settings = settings; this.clock = clock; this.policy = policy;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2), ConnectCallback = ConnectAsync
        };
        http = new HttpClient(handler, disposeHandler: true) { Timeout = timeout };
    }

    async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        if (addresses.Length == 0 || addresses.Any(a => !policy.AllowsAddress(a))) throw new PushAddressBlockedException();
        Exception? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception e) when (e is SocketException) { socket.Dispose(); last = e; }
            catch { socket.Dispose(); throw; }
        }
        throw last ?? new SocketException();
    }

    PushVapidSigner? Signer()
    {
        lock (gate)
        {
            // 送信時に確認する（起動時ではない）。成功した署名器だけを保持し、失敗は次の送信で再試行する（鍵ファイルの修正に再起動を要しない）。
            return signer ??= PushVapidSigner.TryLoad(settings);
        }
    }

    public async Task<PushSendResult> SendAsync(PushTarget target, CancellationToken cancellationToken)
    {
        if (Signer() is not { } sign) return new(PushSendOutcome.NotConfigured);
        if (!policy.AllowsEndpoint(target.Endpoint) || !Uri.TryCreate(target.Endpoint, UriKind.Absolute, out var uri)) return new(PushSendOutcome.Permanent);
        byte[]? encrypted = null;
        try
        {
            ByteArrayContent content;
            if (target.Content is { } payload)
            {
                if (!PushPayloadEncryption.IsSupported) return new(PushSendOutcome.NotConfigured); // 暗号化できないのに成功にしない
                try { encrypted = PushPayloadEncryption.Encrypt(payload.Plaintext, payload.P256dh, payload.Auth); }
                catch (Exception e) when (e is ArgumentException or System.Security.Cryptography.CryptographicException or PlatformNotSupportedException) { return new(PushSendOutcome.Permanent); } // 鍵の形の誤り（値は出さない）
                content = new ByteArrayContent(encrypted);
                content.Headers.ContentEncoding.Add("aes128gcm");
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            }
            else content = new ByteArrayContent([]);
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
            var jwt = sign.CreateJwt(uri.GetLeftPart(UriPartial.Authority), settings.Subject, clock.GetUtcNow());
            request.Headers.TryAddWithoutValidation("Authorization", "vapid t=" + jwt + ", k=" + sign.PublicKey);
            request.Headers.TryAddWithoutValidation("TTL", target.TtlSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.TryAddWithoutValidation("Urgency", target.Urgency);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return new(Classify((int)response.StatusCode)); // 本文は読まない
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new(PushSendOutcome.Transient); } // タイムアウト
        catch (HttpRequestException e) { return new(e.InnerException is PushAddressBlockedException ? PushSendOutcome.Permanent : PushSendOutcome.Transient); }
        catch (PushAddressBlockedException) { return new(PushSendOutcome.Permanent); }
        finally { if (encrypted is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(encrypted); }
    }

    /// <summary>応答コードの分類。2xx＝Accepted、404／410＝Gone、408／429／5xx＝Transient、その他（3xxを含む）＝Permanent。</summary>
    public static PushSendOutcome Classify(int status) => status switch
    {
        >= 200 and <= 299 => PushSendOutcome.Accepted,
        404 or 410 => PushSendOutcome.Gone,
        408 or 429 or >= 500 and <= 599 => PushSendOutcome.Transient,
        _ => PushSendOutcome.Permanent
    };

    public void Dispose() { http.Dispose(); lock (gate) { signer?.Dispose(); signer = null; } }
}
