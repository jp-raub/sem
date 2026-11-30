using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
namespace Sem.Authentication;

/// <summary>
/// 本人が復旧を完了するHTTP境界（<c>/api/recovery/{action}</c>：status・confirm・passkey-options・complete。WP05 PR②）。
/// 実認証モードだけに登録され、demoには存在しない。復旧用の限定Cookie（<see cref="RecoveryScheme"/>）は別スキームで、
/// 既定スキーム（Application）から見えない（業務API・<c>/api/auth/session</c>・パスキー追加・メール変更には入れない）。
/// 通常セッション中の利用者・登録用Cookieでは使えない（403）。<b>完了してもログインCookieを発行しない</b>。
/// 境界検査（POST限定・クエリ禁止・本文上限・JSON/UTF-8厳格・Origin完全一致・CSRF）は共通の<see cref="JsonPostBoundary"/>。
/// 画面・ProductUI・ホスト運用者の緊急復旧は含めない。
/// </summary>
public static class PasskeyRecoveryCompletionEndpoints
{
    public const string RecoveryScheme = "SEM.Recovery";
    public const string RecoveryCookieName = "__Host-SEM-Recovery";
    public const string NonceClaim = "sem.recovery-nonce";
    public const string StampClaim = "sem.recovery-stamp";
    public const string OperationClaim = "sem.recovery-operation";
    const int SmallBodyLimit = 4 * 1024, CompleteBodyLimit = 64 * 1024, MaxCredentialLength = 50_000;
    const string InvalidConfirm = "復旧リンクは無効、期限切れ、または使用済みです。";
    const string NoRecovery = "復旧の手続きを続行できません。復旧メールのリンクからやり直してください。";
    const string CompleteFailed = "復旧を完了できませんでした。復旧メールのリンクからやり直してください。";
    const string LogoutFirst = "ログアウトしてから操作してください。";
    const string Throttled = "時間をおいてお試しください。";

    public static void ConfigureRecoveryCookie(CookieAuthenticationOptions o, PasskeyRecoveryOptions recovery)
    {
        o.Cookie.Name = RecoveryCookieName;
        o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        o.Cookie.HttpOnly = true; o.Cookie.Path = "/"; o.Cookie.SameSite = SameSiteMode.Strict; o.Cookie.IsEssential = true;
        // 非永続・延長なし。実際の有効期限は操作行（GrantExpiresAt）が決め、毎回DBで確認する。
        o.ExpireTimeSpan = recovery.GrantLifetime; o.SlidingExpiration = false;
        o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
        o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
    }

    public static async Task Handle(HttpContext context, AuthenticationSettings settings, IAntiforgery antiforgery)
    {
        var action = context.Request.RouteValues["action"]?.ToString();
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Sem.PasskeyRecoveryCompletionBoundary");
        var diagnosticId = Guid.NewGuid().ToString("N");
        context.Response.Headers["X-SEM-Recovery-Diagnostic"] = diagnosticId;
        // メール・トークン・Cookie・credential・Credential ID・例外本文等の秘密値を記録しない。
        void Diagnose(string stage, string reason) =>
            logger.LogInformation(new EventId(4331, "PasskeyRecoveryCompletionBoundary"),
                "SEM_RECOVERY_BOUNDARY action={Action} stage={Stage} reason={Reason} diagnostic={DiagnosticId}", action, stage, reason, diagnosticId);

        if (action is not ("status" or "confirm" or "passkey-options" or "complete"))
        {
            await JsonPostBoundary.WriteError(context, StatusCodes.Status404NotFound, "操作が見つかりません。");
            return;
        }
        if (context.Request.QueryString.HasValue)
        {
            await JsonPostBoundary.WriteError(context, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。");
            return;
        }
        if (action == "status")
        {
            if (!HttpMethods.IsGet(context.Request.Method))
            {
                context.Response.Headers.Allow = "GET";
                await JsonPostBoundary.WriteError(context, StatusCodes.Status405MethodNotAllowed, "この操作ではGETを使用してください。");
                return;
            }
            if (context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
            {
                await JsonPostBoundary.WriteError(context, StatusCodes.Status400BadRequest, "本文は使用できません。");
                return;
            }
            if (await Excluded(context)) { Diagnose("status-rejected", "other-session"); await JsonPostBoundary.WriteError(context, StatusCodes.Status403Forbidden, LogoutFirst); return; }
            await Status(context, Diagnose);
            return;
        }
        var bodyLimit = action == "complete" ? CompleteBodyLimit : SmallBodyLimit;
        using var document = await JsonPostBoundary.ReadAsync(context, settings, antiforgery, bodyLimit, Diagnose, async () =>
        {
            // 通常セッション中の利用者・登録用Cookieでは使えない（別人の手続きでセッションが入れ替わる混乱と、限定セッションの混用を防ぐ）。
            if (!await Excluded(context)) return true;
            Diagnose("rejected", "other-session");
            await JsonPostBoundary.WriteError(context, StatusCodes.Status403Forbidden, LogoutFirst);
            return false;
        });
        if (document is null) return;

        switch (action)
        {
            case "confirm": await Confirm(context, document.RootElement, Diagnose); break;
            case "passkey-options":
                JsonPostBoundary.ReadStrings(document.RootElement, [], []);
                await PasskeyOptions(context, Diagnose); break;
            default: await Complete(context, document.RootElement, Diagnose); break;
        }
    }

    /// <summary>通常セッション（Application）が有効、または登録用Cookieが読める状態か。</summary>
    static async Task<bool> Excluded(HttpContext context) =>
        context.User.Identity?.IsAuthenticated == true || (await context.AuthenticateAsync(ApplicationJoinEndpoints.EnrollmentScheme)).Succeeded;

    // ---- confirm ----

    static async Task Confirm(HttpContext context, JsonElement root, Action<string, string> diagnose)
    {
        var token = JsonPostBoundary.ReadStrings(root, ["token"], [128])[0];
        var service = context.RequestServices.GetRequiredService<PasskeyRecoveryCompletionService>();
        var confirmation = await service.ConfirmAsync(token, context.RequestAborted);
        var view = confirmation is null ? null : await service.ValidateAsync(confirmation.Claims, context.RequestAborted);
        if (confirmation is null || view is null)
        {
            diagnose("confirm-rejected", "uniform"); // 誤り・期限切れ・使用済み・別操作・別フロー等を区別しない
            await JsonPostBoundary.WriteError(context, StatusCodes.Status400BadRequest, InvalidConfirm);
            return;
        }
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, confirmation.Claims.UserId),
            new Claim(OperationClaim, confirmation.Claims.OperationId),
            new Claim(NonceClaim, confirmation.Claims.Nonce),
            new Claim(StampClaim, confirmation.Claims.Stamp)], RecoveryScheme));
        await context.SignInAsync(RecoveryScheme, principal, new AuthenticationProperties
        {
            IsPersistent = false, AllowRefresh = false, ExpiresUtc = confirmation.ExpiresAt
        });
        diagnose("confirm-accepted", "recovery-session-issued");
        await context.Response.WriteAsJsonAsync(new
        {
            message = "メールアドレスを確認しました。続けて新しいパスキーを登録してください。",
            displayName = view.DisplayName, stage = "passkey-pending", expiresAt = view.ExpiresAt
        }, context.RequestAborted);
    }

    // ---- status ----

    static async Task Status(HttpContext context, Action<string, string> diagnose)
    {
        var (claims, view) = await Session(context);
        if (view is null || claims is null)
        {
            diagnose("status-rejected", "uniform");
            await JsonPostBoundary.WriteError(context, StatusCodes.Status401Unauthorized, NoRecovery);
            return;
        }
        if (!UserAllowed(context, claims)) { diagnose("status-rejected", "throttled"); await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }
        // 表示名・段階・期限だけ。メール・ID・stamp・トークン・ハッシュは返さない。
        await context.Response.WriteAsJsonAsync(new { displayName = view.DisplayName, stage = "passkey-pending", expiresAt = view.ExpiresAt }, context.RequestAborted);
    }

    // ---- passkey-options ----

    static async Task PasskeyOptions(HttpContext context, Action<string, string> diagnose)
    {
        var (claims, view) = await Session(context);
        if (view is null || claims is null)
        {
            diagnose("options-rejected", "uniform");
            await JsonPostBoundary.WriteError(context, StatusCodes.Status401Unauthorized, NoRecovery);
            return;
        }
        if (!UserAllowed(context, claims)) { diagnose("options-rejected", "throttled"); await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var passkeys = context.RequestServices.GetRequiredService<IPasskeyEnrollment>();
        // 除外するcredentialは無い（旧キーは開始時にすべて削除済み）。UV必須は標準Identityの設定（UserVerificationRequirement=required）。
        var options = await passkeys.CreateOptionsAsync(new PasskeyUserEntity { Id = view.UserId, Name = view.UserName, DisplayName = view.DisplayName });
        using var parsed = JsonDocument.Parse(options);
        var challenge = parsed.RootElement.GetProperty("challenge").GetString()!;
        var service = context.RequestServices.GetRequiredService<PasskeyRecoveryCompletionService>();
        var attempts = context.RequestServices.GetRequiredService<EnrollmentAttemptStore>();
        var token = attempts.Issue(claims.Nonce, challenge);
        if (token is null) { await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }
        if (!await service.StoreCreationChallengeAsync(claims, challenge, context.RequestAborted))
        {
            diagnose("options-rejected", "grant-not-usable");
            await JsonPostBoundary.WriteError(context, StatusCodes.Status401Unauthorized, NoRecovery);
            return;
        }
        context.Response.Cookies.Append(EnrollmentAttemptStore.CookieName, token, EnrollmentAttemptStore.CookieOptions());
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(options, context.RequestAborted);
        diagnose("options-issued", "completed");
    }

    // ---- complete ----

    static async Task Complete(HttpContext context, JsonElement root, Action<string, string> diagnose)
    {
        var credential = JsonPostBoundary.ReadStrings(root, ["credential"], [MaxCredentialLength])[0];
        var (claims, view) = await Session(context);
        if (view is null || claims is null)
        {
            diagnose("complete-rejected", "no-recovery");
            await JsonPostBoundary.WriteError(context, StatusCodes.Status401Unauthorized, NoRecovery);
            return;
        }
        if (!UserAllowed(context, claims)) { diagnose("complete-rejected", "throttled"); await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var service = context.RequestServices.GetRequiredService<PasskeyRecoveryCompletionService>();
        var ct = context.RequestAborted;
        async Task Reject(string reason)
        {
            diagnose("complete-rejected", reason);
            await service.RecordFailureAsync(claims.OperationId, claims.UserId, email: false, ct);
            await JsonPostBoundary.WriteError(context, StatusCodes.Status400BadRequest, CompleteFailed);
        }
        string challenge;
        try { challenge = EnrollmentAttemptStore.ReadChallenge(credential); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
        {
            await Reject("credential-unreadable");
            return;
        }
        // challengeは一回限り。失敗した試行も再使用できない。
        context.Response.Cookies.Delete(EnrollmentAttemptStore.CookieName, EnrollmentAttemptStore.CookieOptions());
        var attempts = context.RequestServices.GetRequiredService<EnrollmentAttemptStore>();
        if (!attempts.Consume(context.Request.Cookies[EnrollmentAttemptStore.CookieName], claims.Nonce, challenge)) { await Reject("challenge-not-consumable"); return; }
        PasskeyAttestationResult attestation;
        try { attestation = await context.RequestServices.GetRequiredService<IPasskeyEnrollment>().VerifyAsync(credential); }
        catch (Exception e) when (e is InvalidOperationException or JsonException or FormatException or ArgumentException)
        {
            await Reject("native-state-invalid");
            return;
        }
        if (!attestation.Succeeded || attestation.Passkey is null || !attestation.Passkey.IsUserVerified || attestation.UserEntity?.Id != claims.UserId)
        {
            await Reject("attestation-refused");
            return;
        }
        if (!await service.CompleteAsync(claims, challenge, attestation.Passkey, ct)) { await Reject("transaction-refused"); return; }
        // 復旧完了。限定Cookieを消す。ログインCookie（通常セッション）は発行しない＝利用者は新しいキーで通常どおりログインする。
        await context.SignOutAsync(RecoveryScheme);
        diagnose("complete-accepted", "no-login-session");
        await context.Response.WriteAsJsonAsync(new { message = "復旧が完了しました。新しいパスキーでログインしてください。" }, ct);
    }

    // ---- 共通 ----

    /// <summary>復旧用Cookie→操作行・ユーザー・グラントの確認。どこで外れても同じ結果（null）。</summary>
    static async Task<(RecoveryClaims?, RecoveryView?)> Session(HttpContext context)
    {
        var result = await context.AuthenticateAsync(RecoveryScheme);
        if (!result.Succeeded || result.Principal is null) return (null, null);
        var id = AuthenticationSession.SingleClaim(result.Principal, ClaimTypes.NameIdentifier);
        var operation = AuthenticationSession.SingleClaim(result.Principal, OperationClaim);
        var nonce = AuthenticationSession.SingleClaim(result.Principal, NonceClaim);
        var stamp = AuthenticationSession.SingleClaim(result.Principal, StampClaim);
        if (id is null || operation is null || nonce is null || stamp is null) return (null, null);
        var claims = new RecoveryClaims(id, operation, nonce, stamp);
        var view = await context.RequestServices.GetRequiredService<PasskeyRecoveryCompletionService>().ValidateAsync(claims, context.RequestAborted);
        return view is null ? (null, null) : (claims, view);
    }

    static bool UserAllowed(HttpContext context, RecoveryClaims claims)
    {
        var o = context.RequestServices.GetRequiredService<IOptions<PasskeyRecoveryOptions>>().Value;
        return context.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>()
            .TryEnter("passkey-recovery-self|" + claims.OperationId, context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.SelfUserPermitLimit, o.Window);
    }
}
