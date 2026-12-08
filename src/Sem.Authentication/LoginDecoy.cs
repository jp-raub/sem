using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.WebUtilities;
namespace Sem.Authentication;

/// <summary>
/// メール指定のlogin-optionsで、宛先の有無・状態（未登録・無効・メール未確認・パスキー未登録）を応答から推測させないための見かけ上の
/// 許可資格情報（allowCredentials）。宛先のメールとサーバー秘密のHMACから決定的に作る（同じ宛先には何度でも同じ値）。
/// 署名の検証・資格情報の照合はしない（標準Identityが最終のloginで行う）。ここで作る値でログインが成功することはない。
/// </summary>
public sealed class LoginDecoy(IKeyManager keys)
{
    static readonly int[] IdLengths = [16, 32, 32, 64];
    static readonly string[][] TransportSets =
        [[], ["internal"], ["internal", "hybrid"], ["usb"], ["usb", "nfc"]];
    readonly object gate = new();
    byte[]? secret;

    /// <summary>
    /// データ保護の鍵リング（本番は永続化済み）の最も古い有効な鍵から派生する。再起動で変わらず、新しいファイルも作らない。
    /// 鍵の素材そのものは外へ出さず、SHA-256で用途を分けた派生値だけを使う（ログにも出さない）。
    /// </summary>
    byte[] Secret()
    {
        lock (gate)
        {
            if (secret is not null) return secret;
            var key = keys.GetAllKeys().Where(k => !k.IsRevoked).OrderBy(k => k.CreationDate).ThenBy(k => k.KeyId).FirstOrDefault()
                ?? throw new InvalidOperationException("SEM_LOGIN_DECOY_KEY_UNAVAILABLE");
            var material = Encoding.UTF8.GetBytes(key.Descriptor.ExportToXml().SerializedDescriptorElement.ToString(System.Xml.Linq.SaveOptions.DisableFormatting));
            return secret = HMACSHA256.HashData(Encoding.UTF8.GetBytes("SEM.LoginDecoy.v1"), material);
        }
    }

    byte[] Hmac(string purpose, string email) => HMACSHA256.HashData(Secret(), Encoding.UTF8.GetBytes(purpose + "\n" + email));

    /// <summary>実在のユーザーIDと同じ形（GUIDの標準表記）の擬似ユーザーID。保存はしない（標準のoptions発行の対象に渡すだけ）。</summary>
    public string UserId(string email) => new Guid(Hmac("user", email).AsSpan(0, 16)).ToString();

    /// <summary>標準のoptions（allowCredentials空）のallowCredentialsを、決定的な擬似資格情報1〜2件へ置き換えた本文を返す。</summary>
    public string WithDecoyCredentials(string optionsJson, string email)
    {
        var options = JsonNode.Parse(optionsJson)!.AsObject();
        var seed = Hmac("shape", email);
        var list = new JsonArray();
        for (var i = 0; i < 1 + seed[0] % 2; i++)
        {
            var id = Hmac("credential-" + i, email);
            var length = IdLengths[seed[1 + i] % IdLengths.Length];
            var bytes = length <= id.Length ? id[..length] : id.Concat(Hmac("credential-extra-" + i, email)).Take(length).ToArray();
            list.Add(new JsonObject
            {
                ["type"] = "public-key",
                ["id"] = WebEncoders.Base64UrlEncode(bytes),
                ["transports"] = new JsonArray(TransportSets[seed[3 + i] % TransportSets.Length].Select(t => (JsonNode)JsonValue.Create(t)!).ToArray())
            });
        }
        options["allowCredentials"] = list;
        return options.ToJsonString();
    }
}
