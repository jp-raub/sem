using Microsoft.AspNetCore.Http;
namespace Sem.Authentication;

/// <summary>
/// 招待登録のパスキー作成challengeを一回限り・5分で消費する。<see cref="LoginAttemptStore"/>と同じ仕組みを、
/// ログインとは別のCookie・別のインスタンスで使う（ログインのchallengeと互換にしない）。署名検証は行わない。
/// challengeは登録用セッションのnonceへ束縛する（別セッションへの転用不可）。
/// </summary>
public sealed class EnrollmentAttemptStore(TimeProvider clock)
{
    public const string CookieName = "__Host-SEM-EnrollmentAttempt";
    public static TimeSpan Lifetime => LoginAttemptStore.Lifetime;
    readonly LoginAttemptStore inner = new(clock);
    static string Bind(string nonce, string challenge) => nonce + ":" + challenge;
    public string? Issue(string nonce, string challenge) => inner.Issue(Bind(nonce, challenge));
    public bool Consume(string? token, string nonce, string challenge) => inner.Consume(token, Bind(nonce, challenge));
    public static string ReadChallenge(string credential) => LoginAttemptStore.ReadChallenge(credential);
    public static CookieOptions CookieOptions() => new() {
        Secure=true, HttpOnly=true, SameSite=SameSiteMode.Strict, Path="/", MaxAge=Lifetime, IsEssential=true
    };
}
