using Microsoft.AspNetCore.Identity;
using Sem.Web.Data;
namespace Sem.Authentication;

/// <summary>assertion検証の結果。署名・challenge・Origin・RPの検証は標準Identityが行った後の要約だけを持つ。</summary>
public sealed record PasskeyReauthenticationResult(bool Succeeded, string? UserId, bool UserVerified, byte[]? CredentialId);

/// <summary>
/// 既存パスキーでの再認証（assertion）の暗号検証の境界。既定は標準Identityの<c>PerformPasskeyAssertionAsync</c>を呼ぶ
/// <see cref="IdentityPasskeyReauthentication"/>（<c>PasskeySignInAsync</c>は使わない＝セッションを発行しない）。
/// 検査用の固定結果実装はtestsだけに置く（製品へ登録しない）。作成側は既存の<see cref="IPasskeyEnrollment"/>を再利用する。
/// </summary>
public interface IPasskeyReauthentication
{
    /// <summary>navigator.credentials.getへ渡すoptions JSON。本人の登録済みパスキーだけを許可し、UV必須。</summary>
    Task<string> CreateOptionsAsync(ApplicationUser user);
    /// <summary>assertion（challenge・Origin・RP・署名・UV）の検証。</summary>
    Task<PasskeyReauthenticationResult> VerifyAsync(string credentialJson);
}

/// <summary>標準のIdentityパスキーAPIだけを呼ぶ。独自の暗号検証を持たない。</summary>
public sealed class IdentityPasskeyReauthentication(SignInManager<ApplicationUser> signin, UserManager<ApplicationUser> users) : IPasskeyReauthentication
{
    public Task<string> CreateOptionsAsync(ApplicationUser user) => signin.MakePasskeyRequestOptionsAsync(user);

    public async Task<PasskeyReauthenticationResult> VerifyAsync(string credentialJson)
    {
        var assertion = await signin.PerformPasskeyAssertionAsync(credentialJson);
        if (!assertion.Succeeded || assertion.User is null || assertion.Passkey is null)
            return new PasskeyReauthenticationResult(false, null, false, null);
        // 署名カウンター等を更新する（ログインと同じ扱い）。失敗したら再認証としても成功にしない。
        var saved = await users.AddOrUpdatePasskeyAsync(assertion.User, assertion.Passkey);
        if (!saved.Succeeded) return new PasskeyReauthenticationResult(false, null, false, null);
        return new PasskeyReauthenticationResult(true, assertion.User.Id, assertion.Passkey.IsUserVerified, assertion.Passkey.CredentialId);
    }
}
