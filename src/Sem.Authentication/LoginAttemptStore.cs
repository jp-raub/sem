using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
namespace Sem.Authentication;

/// <summary>標準Identityのchallengeへ一回限りのサーバー側消費を追加。署名検証は行わない。</summary>
public sealed class LoginAttemptStore(TimeProvider clock)
{
    public const string CookieName = "__Host-SEM-LoginAttempt";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    /// <summary>メール指定のoptions（従来経路）の同時保留上限。</summary>
    const int Capacity = 4096;
    /// <summary>メールなしoptionsの同時保留の総量上限。メール指定の区画とは数えない（満杯でも従来経路は止まらない）。</summary>
    public const int DiscoverableCapacity = 2048;
    /// <summary>メールなしoptionsの、接続元IP1つあたりの同時保留上限。</summary>
    public const int DiscoverablePerIpCapacity = 8;
    readonly object gate = new();
    readonly Dictionary<string, (string ChallengeHash, DateTimeOffset Until, string? DiscoverableIpHash)> pending = [];
    public string? Issue(string challenge)
    {
        lock (gate) {
            var now = clock.GetUtcNow();
            Sweep(now);
            if (pending.Count(e => e.Value.DiscoverableIpHash is null) >= Capacity) return null;
            var token = AuthenticationSession.NewSession();
            pending.Add(AuthenticationSession.Hash(token), (AuthenticationSession.Hash(challenge), now + Lifetime, null));
            return token;
        }
    }
    /// <summary>
    /// メールなし（ユーザーに依存しない）optionsの発行。誰でも発行できるため、総量・IP別の上限を別に持つ。
    /// 同じブラウザーの直前のメールなし試行（<paramref name="previousToken"/>）は置き換える。満杯なら null。
    /// </summary>
    public string? IssueDiscoverable(string challenge, string remoteAddress, string? previousToken)
    {
        var ip = AuthenticationSession.Hash("discoverable-ip:" + remoteAddress);
        lock (gate) {
            var now = clock.GetUtcNow();
            Sweep(now);
            if (previousToken is { Length: 64 } && pending.TryGetValue(AuthenticationSession.Hash(previousToken), out var previous) &&
                previous.DiscoverableIpHash == ip)
                pending.Remove(AuthenticationSession.Hash(previousToken));
            var discoverable = pending.Values.Where(e => e.DiscoverableIpHash is not null).ToArray();
            if (discoverable.Length >= DiscoverableCapacity ||
                discoverable.Count(e => e.DiscoverableIpHash == ip) >= DiscoverablePerIpCapacity) return null;
            var token = AuthenticationSession.NewSession();
            pending.Add(AuthenticationSession.Hash(token), (AuthenticationSession.Hash(challenge), now + Lifetime, ip));
            return token;
        }
    }
    void Sweep(DateTimeOffset now)
    {
        foreach (var key in pending.Where(e => e.Value.Until <= now).Select(e => e.Key).ToArray()) pending.Remove(key);
    }
    public bool Consume(string? token, string challenge)
    {
        if (token is null || token.Length != 64) return false;
        lock (gate) {
            return pending.Remove(AuthenticationSession.Hash(token), out var attempt) &&
                attempt.Until > clock.GetUtcNow() && attempt.ChallengeHash == AuthenticationSession.Hash(challenge);
        }
    }
    public static string ReadChallenge(string credential)
    {
        using var outer = JsonDocument.Parse(credential, new JsonDocumentOptions {MaxDepth=8});
        var encoded = outer.RootElement.GetProperty("response").GetProperty("clientDataJSON").GetString()!;
        using var client = JsonDocument.Parse(WebEncoders.Base64UrlDecode(encoded), new JsonDocumentOptions {MaxDepth=4});
        return client.RootElement.GetProperty("challenge").GetString() ?? throw new JsonException();
    }
    public static CookieOptions CookieOptions() => new() {
        Secure=true, HttpOnly=true, SameSite=SameSiteMode.Strict, Path="/", MaxAge=Lifetime, IsEssential=true
    };
}
