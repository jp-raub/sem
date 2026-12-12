using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using IPNetwork = System.Net.IPNetwork;
namespace Sem.Authentication;

/// <summary>
/// 信頼プロキシ（単体IPまたはCIDR）の解釈・検証・転送ヘッダー設定への適用。認証パイプラインとメンテナンスホストが共有する。
/// 診断には入力値を含めない（固定語だけ）。
/// </summary>
public static class TrustedProxyList
{
    /// <summary>
    /// 許す最短プレフィックス長。IPv4・IPv6とも /8（IPv4 は 10.0.0.0/8、IPv6 は fd00::/8 が最大の私設範囲）。
    /// これより広い範囲（IPv4 /0〜/7、IPv6 /0〜/7。fc00::/7 全体や 2000::/3 を含む）は、転送元の詐称を広く許すため拒否する。
    /// </summary>
    public const int MinimumPrefixLength = 8;

    public const string InvalidDiagnostic = "SEM_AUTH_INVALID_TRUSTED_PROXIES";

    /// <summary>カンマ区切りの値を単体IPとCIDRへ分ける。空要素・不正値・過大範囲・ホストビット・重複は <see cref="ArgumentException"/>。</summary>
    public static (IReadOnlyList<IPAddress> Proxies, IReadOnlyList<IPNetwork> Networks) Parse(string raw)
    {
        var proxies = new List<IPAddress>();
        var networks = new List<IPNetwork>();
        foreach (var part in raw.Split(','))
        {
            var value = part.Trim();
            if (value.Length == 0) throw Invalid();
            var slash = value.IndexOf('/');
            if (slash < 0)
            {
                // 単体IPは従来どおり IPAddress.Parse の解釈をそのまま使う。
                if (!IPAddress.TryParse(value, out var address)) throw Invalid();
                proxies.Add(address);
                continue;
            }
            var prefixText = value[(slash + 1)..];
            if (!IPAddress.TryParse(value[..slash], out var baseAddress) || (baseAddress.AddressFamily == AddressFamily.InterNetworkV6 && baseAddress.ScopeId != 0) ||
                prefixText.Length is 0 or > 3 || !prefixText.All(char.IsAsciiDigit)) throw Invalid();
            networks.Add(Network(baseAddress, int.Parse(prefixText, System.Globalization.CultureInfo.InvariantCulture)));
        }
        Validate(proxies, networks);
        return (proxies, networks);
    }

    /// <summary>範囲・ホストビット・重複を検証する（<see cref="AuthenticationSettings"/> の構築時にも使う）。</summary>
    public static void Validate(IReadOnlyCollection<IPAddress> proxies, IReadOnlyCollection<IPNetwork> networks)
    {
        foreach (var network in networks) Network(network.BaseAddress, network.PrefixLength);
        if (proxies.Distinct().Count() != proxies.Count || networks.Distinct().Count() != networks.Count) throw Invalid();
    }

    /// <summary>転送ヘッダー設定へ適用する。未指定なら転送ヘッダーを一切信頼しない。指定時も一段（ForwardLimit=1）だけ。</summary>
    public static void Apply(ForwardedHeadersOptions options, AuthenticationSettings settings)
    {
        var any = settings.TrustedProxies.Count != 0 || settings.TrustedNetworks.Count != 0;
        options.ForwardedHeaders = any ? ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto : ForwardedHeaders.None;
        options.ForwardLimit = 1;
        options.KnownIPNetworks.Clear(); options.KnownProxies.Clear();
        foreach (var proxy in settings.TrustedProxies) options.KnownProxies.Add(proxy);
        foreach (var network in settings.TrustedNetworks) options.KnownIPNetworks.Add(network);
    }

    static IPNetwork Network(IPAddress baseAddress, int prefixLength)
    {
        var bits = baseAddress.AddressFamily switch { AddressFamily.InterNetwork => 32, AddressFamily.InterNetworkV6 => 128, _ => 0 };
        if (bits == 0 || prefixLength < MinimumPrefixLength || prefixLength > bits) throw Invalid();
        // ホストビットが立った値は正規化せずに拒否する（意図と異なる範囲を黙って信頼しない）。
        var bytes = baseAddress.GetAddressBytes();
        for (var i = prefixLength; i < bits; i++)
            if ((bytes[i / 8] & (0x80 >> (i % 8))) != 0) throw Invalid();
        return new IPNetwork(baseAddress, prefixLength);
    }

    static ArgumentException Invalid() => new(InvalidDiagnostic);
}
