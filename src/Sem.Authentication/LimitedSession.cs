using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
namespace Sem.Authentication;

/// <summary>
/// 通常セッション（Application）ではなく、登録用・復旧用・初期設定用の限定Cookieだけを持つ要求かどうかの確認。
/// 業務API（本人プロフィールの保存など）が「限定Cookieでは使えない（403）」と「未認証（401）」を区別するために使う。限定Cookieの中身は読まない。
/// </summary>
internal static class LimitedSession
{
    public static async Task<bool> PresentAsync(HttpContext context)
    {
        foreach (var scheme in new[] { ApplicationJoinEndpoints.EnrollmentScheme, PasskeyRecoveryCompletionEndpoints.RecoveryScheme, PrivilegedSetupEndpoints.SetupScheme })
        {
            try { if ((await context.AuthenticateAsync(scheme)).Succeeded) return true; }
            catch (InvalidOperationException) { } // スキーム未登録の配置では限定Cookieは存在しない
        }
        return false;
    }
}
