using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// VAPID送信設定（WP25 PR⑤）。<c>SEM_PUSH_VAPID_PRIVATE_KEY_FILE</c>（PKCS#8 PEMのP-256秘密鍵のファイルパス）・<c>SEM_PUSH_VAPID_SUBJECT</c>（mailto:／https:）・
/// <c>SEM_PUSH_VAPID_PUBLIC_KEY</c>（既存。購読用の公開鍵）の3つが揃い妥当なときだけ有効。欠けた・不正なら null（＝送信しない）。値は <see cref="ToString"/>・例外へ出さない。
/// </summary>
public sealed class PushVapidSettings
{
    public const string PrivateKeyFileSetting = "SEM_PUSH_VAPID_PRIVATE_KEY_FILE", SubjectSetting = "SEM_PUSH_VAPID_SUBJECT", PublicKeySetting = PushEndpoints.PublicKeySetting;
    public string PrivateKeyFile { get; }
    public string Subject { get; }
    public string PublicKey { get; }
    public PushVapidSettings(string privateKeyFile, string subject, string publicKey)
    {
        PrivateKeyFile = privateKeyFile; Subject = subject; PublicKey = publicKey;
    }
    public override string ToString() => "PushVapidSettings(redacted)";

    public static bool ValidSubject(string? subject) =>
        subject is { Length: > 8 and <= 255 } && subject.All(c => c is >= '!' and <= '~') &&
        (subject.StartsWith("mailto:", StringComparison.Ordinal) && subject.Length > 10 && subject.IndexOf('@') > 7 ||
         Uri.TryCreate(subject, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.HostNameType == UriHostNameType.Dns);

    public static PushVapidSettings? Load(Func<string, string?> env)
    {
        var file = env(PrivateKeyFileSetting); var subject = env(SubjectSetting); var key = PushDeviceRules.ValidPublicKey(env(PublicKeySetting));
        if (string.IsNullOrWhiteSpace(file) || file.Length > 1024 || file.Contains('\0') || !ValidSubject(subject) || key is null) return null;
        return new PushVapidSettings(file, subject!, key);
    }
}

/// <summary>VAPID秘密鍵の保持とES256 JWTの署名。鍵・JWTは返値以外へ出さない。</summary>
public sealed class PushVapidSigner : IDisposable
{
    public const int JwtLifetimeSeconds = 3600; // 12時間以下（RFC 8292）
    readonly ECDsa key;
    PushVapidSigner(ECDsa key, string publicKey) { this.key = key; PublicKey = publicKey; }

    public string PublicKey { get; }

    /// <summary>鍵ファイルを読み、P-256であり、導出した公開鍵が設定の公開鍵と一致するときだけ署名器を返す。それ以外は null（NotConfigured）。</summary>
    public static PushVapidSigner? TryLoad(PushVapidSettings settings)
    {
        ECDsa? ecdsa = null;
        try
        {
            var info = new FileInfo(settings.PrivateKeyFile);
            if (!info.Exists || info.Length is 0 or > 4096) return null;
            ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(File.ReadAllText(settings.PrivateKeyFile));
            var p = ecdsa.ExportParameters(false);
            if (ecdsa.KeySize != 256 || p.Curve.Oid.Value != "1.2.840.10045.3.1.7" || p.Q.X is not { Length: 32 } x || p.Q.Y is not { Length: 32 } y) { ecdsa.Dispose(); return null; }
            var derived = Base64Url.EncodeToString([0x04, .. x, .. y]);
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(derived), Encoding.ASCII.GetBytes(settings.PublicKey))) { ecdsa.Dispose(); return null; }
            return new PushVapidSigner(ecdsa, derived);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException or NotSupportedException)
        {
            ecdsa?.Dispose(); return null;
        }
    }

    /// <summary>ES256 JWT（claims：aud＝endpointのorigin・exp・sub）。署名は R||S（IEEE P1363）。</summary>
    public string CreateJwt(string audience, string subject, DateTimeOffset now)
    {
        var header = Base64Url.EncodeToString("{\"typ\":\"JWT\",\"alg\":\"ES256\"}"u8);
        var claims = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["aud"] = audience, ["exp"] = now.ToUnixTimeSeconds() + JwtLifetimeSeconds, ["sub"] = subject }));
        var signing = header + "." + claims;
        var signature = key.SignData(Encoding.ASCII.GetBytes(signing), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return signing + "." + Base64Url.EncodeToString(signature);
    }

    public void Dispose() => key.Dispose();
}
