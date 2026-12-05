using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
namespace Sem.Web.Runtime;

/// <summary>検証済みのPush購読の入力（WP24 PR①）。endpoint・鍵とも検証済みの正規形（鍵はパディング無しのbase64url）。</summary>
public sealed record PushDeviceInput(string Endpoint, string P256dh, string Auth);

public sealed class PushDeviceInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// Push購読の入力検査（WP24 PR①）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// endpoint：ASCII印字文字だけの1〜2048字・<c>Uri.AbsoluteUri</c> と完全一致・https・443・userinfo/fragment/query不可・ホストはDNS名（IPリテラル・localhost不可）で許可ホストと完全一致・パスは「/」より長い。
/// p256dh：base64url（パディング無し・正規形）→65バイト・先頭0x04・nistP256の有効な点。auth：base64url（パディング無し・正規形）→16バイト。
/// </summary>
public static class PushDeviceRules
{
    public const int EndpointMax = 2048, PublicKeyLength = 65, AuthLength = 16;
    /// <summary>許可するPushサービスのホスト（FCM／Mozilla autopush／Apple Web Push）。完全一致だけで、サブドメイン・Edge等は含めない。</summary>
    public static readonly string[] AllowedHosts = ["fcm.googleapis.com", "updates.push.services.mozilla.com", "web.push.apple.com"];
    static readonly string[] Fields = ["endpoint", "p256dh", "auth"];

    /// <summary>base64url（パディング無し）の厳密な復号。余分な文字・パディング・末尾の未使用ビットがあれば null。</summary>
    internal static byte[]? DecodeBase64Url(string text)
    {
        if (text.Length == 0 || text.Length > 128) return null;
        try
        {
            var bytes = Base64Url.DecodeFromChars(text);
            return Base64Url.EncodeToString(bytes) == text ? bytes : null; // 正規形だけ（'='・末尾ビット違いを除く）
        }
        catch (FormatException) { return null; }
    }

    /// <summary>非圧縮のP-256公開鍵（0x04＋X＋Y の65バイト）が曲線上の有効な点か。</summary>
    internal static bool IsValidP256Point(byte[] key)
    {
        if (key.Length != PublicKeyLength || key[0] != 0x04) return false;
        try
        {
            using var ecdh = ECDiffieHellman.Create();
            ecdh.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = key[1..33], Y = key[33..65] } });
            return true;
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException) { return false; }
    }

    /// <summary>VAPID公開鍵（applicationServerKey）の検査。base64url 65バイトの有効な点だけを返す。失敗した値は呼び出し側へ残さない。</summary>
    public static string? ValidPublicKey(string? value) =>
        value is not null && DecodeBase64Url(value) is { } bytes && IsValidP256Point(bytes) ? value : null;

    static bool Endpoint(string text)
    {
        if (text.Length is 0 or > EndpointMax || text.Any(ch => ch < 0x21 || ch > 0x7E)) return false;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.AbsoluteUri != text) return false;
        return uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.Query.Length == 0 &&
            uri.HostNameType == UriHostNameType.Dns && uri.AbsolutePath.Length > 1 && AllowedHosts.Contains(uri.Host, StringComparer.Ordinal);
    }

    /// <summary>登録時と同じ許可規則（送信直前の再検証用。WP25 PR⑤）。</summary>
    public static bool IsAllowedEndpoint(string text) => Endpoint(text);

    // 本文は fields の項目だけ（余分・欠落・重複・型違いは固定語で拒否）。値は項目名の順に返す。
    static string[] Strings(JsonElement root, string[] fields)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new PushDeviceInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length ||
            !fields.All(f => properties.Any(p => p.Name == f))) throw new PushDeviceInputException("body");
        string S(string name)
        {
            var element = properties.Single(p => p.Name == name).Value;
            if (element.ValueKind != JsonValueKind.String) throw new PushDeviceInputException(name);
            try { return element.GetString()!; }
            catch (InvalidOperationException) { throw new PushDeviceInputException("body"); } // 変換できない文字列（孤立サロゲート等）
        }
        return fields.Select(S).ToArray();
    }

    /// <summary>解除（unregister）の入力：本文は <c>endpoint</c> だけ。endpointの検査は登録と同じ。</summary>
    public static string ParseEndpoint(JsonElement root)
    {
        var endpoint = Strings(root, ["endpoint"])[0];
        if (!Endpoint(endpoint)) throw new PushDeviceInputException("endpoint");
        return endpoint;
    }

    public static PushDeviceInput Parse(JsonElement root)
    {
        var values = Strings(root, Fields);
        var endpoint = values[0]; var p256dh = values[1]; var auth = values[2];
        if (!Endpoint(endpoint)) throw new PushDeviceInputException("endpoint");
        if (DecodeBase64Url(p256dh) is not { } key || !IsValidP256Point(key)) throw new PushDeviceInputException("p256dh");
        if (DecodeBase64Url(auth) is not { Length: AuthLength }) throw new PushDeviceInputException("auth");
        return new PushDeviceInput(endpoint, p256dh, auth);
    }
}
