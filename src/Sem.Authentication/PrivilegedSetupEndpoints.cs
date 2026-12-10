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
/// ホスト運用者が発行した確認トークンを消費するだけのHTTP境界（<c>/api/setup/{action}</c>：status・confirm・passkey-options・complete。WP05 PR③a）。
/// <b>特権アカウントの作成・確認トークンの発行はここにも他のHTTP経路にも無い</b>（運用者コマンドは<c>Sem.Hosting</c>にあり、このアセンブリから参照できない）。
/// 実認証モードだけに登録され、demoには存在しない。限定Cookie（<see cref="SetupScheme"/>）は別スキームで既定スキーム（Application）から見えず、
/// 業務API・<c>/api/auth/session</c>・パスキー追加・メール変更・招待登録・復旧には入れない。通常セッション・登録用Cookie・復旧用Cookieを持つ要求は使えない（403。トークンは消費しない）。
/// <b>完了してもログインCookieを発行しない</b>。画面・ProductUI・緊急復旧は含めない。
/// 運用者の端末へ表示したリンク（メール未設定のときだけの例外。QMAIL1）から始めた初期設定は、段階 <c>mail-pending</c> の間（本人が到達を確認したメール送信設定が有効になるまで）
/// options・complete を受けない（409）。この限定セッションで使えるメール送信設定の操作は <see cref="MailSettingsEndpoints"/> が範囲を決める。
/// </summary>
public static class PrivilegedSetupEndpoints
{
    public const string SetupScheme = "SEM.Setup";
    public const string SetupCookieName = "__Host-SEM-Setup";
    public const string NonceClaim = "sem.setup-nonce";
    public const string StampClaim = "sem.setup-stamp";
    const int SmallBodyLimit = 4 * 1024, CompleteBodyLimit = 64 * 1024, MaxCredentialLength = 50_000;
    const string InvalidConfirm = "初期設定のリンクは無効、期限切れ、または使用済みです。";
    const string NoSetup = "初期設定の手続きを続行できません。運用者が送った確認メールのリンクからやり直してください。";
    const string CompleteFailed = "初期設定を完了できませんでした。運用者へ連絡し、確認メールの再発行を依頼してください。";
    const string LogoutFirst = "ログアウトしてから操作してください。";
    const string Throttled = "時間をおいてお試しください。";
    const string MailFirst = "先にメール送信設定を行い、テストメールの到達を確認して有効にしてください。";

    public static void ConfigureSetupCookie(CookieAuthenticationOptions o, PrivilegedSetupOptions setup)
    {
        o.Cookie.Name = SetupCookieName;
        o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        o.Cookie.HttpOnly = true; o.Cookie.Path = "/"; o.Cookie.SameSite = SameSiteMode.Strict; o.Cookie.IsEssential = true;
        // 非永続・延長なし。実際の有効期限は行（EmailTickets）が決め、毎回DBで確認する。
        o.ExpireTimeSpan = setup.GrantLifetime; o.SlidingExpiration = false;
        o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
        o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
    }

    public static async Task Handle(HttpContext context, AuthenticationSettings settings, IAntiforgery antiforgery)
    {
        var action = context.Request.RouteValues["action"]?.ToString();
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Sem.PrivilegedSetupBoundary");
        var diagnosticId = Guid.NewGuid().ToString("N");
        context.Response.Headers["X-SEM-Setup-Diagnostic"] = diagnosticId;
        // メール・トークン・Cookie・credential・Credential ID・例外本文等の秘密値を記録しない。
        void Diagnose(string stage, string reason) =>
            logger.LogInformation(new EventId(4341, "PrivilegedSetupBoundary"),
                "SEM_SETUP_BOUNDARY action={Action} stage={Stage} reason={Reason} diagnostic={DiagnosticId}", action is "status" or "confirm" or "passkey-options" or "complete" ? action : "unknown", stage, reason, diagnosticId);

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

    /// <summary>通常セッション（Application）が有効、または登録用・復旧用の限定Cookieが読める状態か。</summary>
    static async Task<bool> Excluded(HttpContext context) =>
        context.User.Identity?.IsAuthenticated == true ||
        (await context.AuthenticateAsync(ApplicationJoinEndpoints.EnrollmentScheme)).Succeeded ||
        (await context.AuthenticateAsync(PasskeyRecoveryCompletionEndpoints.RecoveryScheme)).Succeeded;

    // ---- confirm ----

    static async Task Confirm(HttpContext context, JsonElement root, Action<string, string> diagnose)
    {
        var token = JsonPostBoundary.ReadStrings(root, ["token"], [128])[0];
        var service = context.RequestServices.GetRequiredService<PrivilegedSetupService>();
        var confirmation = await service.ConfirmAsync(token, context.RequestAborted);
        var view = confirmation is null ? null : await service.ValidateAsync(confirmation.Claims, context.RequestAborted);
        if (confirmation is null || view is null)
        {
            diagnose("confirm-rejected", "uniform"); // 誤り・期限切れ・使用済み・他用途のトークン・状態不一致を区別しない
            await JsonPostBoundary.WriteError(context, StatusCodes.Status400BadRequest, InvalidConfirm);
            return;
        }
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, confirmation.Claims.UserId),
            new Claim(NonceClaim, confirmation.Claims.Nonce),
            new Claim(StampClaim, confirmation.Claims.Stamp)], SetupScheme));
        await context.SignInAsync(SetupScheme, principal, new AuthenticationProperties
        {
            IsPersistent = false, AllowRefresh = false, ExpiresUtc = confirmation.ExpiresAt
        });
        diagnose("confirm-accepted", view.Terminal ? "setup-session-issued-terminal" : "setup-session-issued");
        await context.Response.WriteAsJsonAsync(new
        {
            message = view.Stage == PrivilegedSetupService.MailStage ? "初期設定のリンクを確認しました。続けてメール送信設定を行ってください。" : "メールアドレスを確認しました。続けて最初のパスキーを登録してください。",
            displayName = view.DisplayName, stage = view.Stage, expiresAt = view.ExpiresAt
        }, context.RequestAborted);
    }

    // ---- status ----

    static async Task Status(HttpContext context, Action<string, string> diagnose)
    {
        var (claims, view) = await Session(context);
        if (view is null || claims is null)
        {
            diagnose("status-rejected", "uniform");
            await JsonPostBoundary.WriteError(context, StatusCodes.Status401Unauthorized, NoSetup);
            return;
        }
        if (!UserAllowed(context, claims)) { diagnose("status-rejected", "throttled"); await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }
        // 表示名・段階・期限だけ。メール・ID・stamp・トークン・ハッシュは返さない。
        await context.Response.WriteAsJsonAsync(new { displayName = view.DisplayName, stage = view.Stage, expiresAt = view.ExpiresAt }, context.RequestAborted);
    }

    // ---- passkey-options ----

    static async Task PasskeyOptions(HttpContext context, Action<string, string> diagnose)
    {
        var (claims, view) = await Session(context);
        if (view is null || claims is null)
        {
            diagnose("options-rejected", "uniform");
            await JsonPostBoundary.WriteError(context, StatusCodes.Status401Unauthorized, NoSetup);
            return;
        }
        if (!UserAllowed(context, claims)) { diagnose("options-rejected", "throttled"); await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }
        if (view.Stage != PrivilegedSetupService.PasskeyStage) { diagnose("options-rejected", "mail-pending"); await JsonPostBoundary.WriteError(context, StatusCodes.Status409Conflict, MailFirst); return; }
        var passkeys = context.RequestServices.GetRequiredService<IPasskeyEnrollment>();
        // 除外するcredentialは無い（未有効の特権アカウントは鍵を持たない）。UV必須は標準Identityの設定（UserVerificationRequirement=required）。
        var options = await passkeys.CreateOptionsAsync(new PasskeyUserEntity { Id = view.UserId, Name = view.UserName, DisplayName = view.DisplayName });
        using var parsed = JsonDocument.Parse(options);
        var challenge = parsed.RootElement.GetProperty("challenge").GetString()!;
        // challengeは一回限り・5分（メモリ上。DBへは保存しない）。限定セッションのnonceへ束縛する。
        var attempts = context.RequestServices.GetRequiredService<EnrollmentAttemptStore>();
        var token = attempts.Issue(claims.Nonce, challenge);
        if (token is null) { await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }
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
            diagnose("complete-rejected", "no-setup");
            await JsonPostBoundary.WriteError(context, StatusCodes.Status401Unauthorized, NoSetup);
            return;
        }
        if (!UserAllowed(context, claims)) { diagnose("complete-rejected", "throttled"); await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }
        if (view.Stage != PrivilegedSetupService.PasskeyStage) { diagnose("complete-rejected", "mail-pending"); await JsonPostBoundary.WriteError(context, StatusCodes.Status409Conflict, MailFirst); return; }
        var service = context.RequestServices.GetRequiredService<PrivilegedSetupService>();
        var ct = context.RequestAborted;
        async Task Reject(string reason)
        {
            diagnose("complete-rejected", reason);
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
        if (!await service.CompleteAsync(claims, attestation.Passkey, ct)) { await Reject("transaction-refused"); return; }
        // 初期設定完了。限定Cookieを消す。ログインCookie（通常セッション）は発行しない＝本人は新しいキーで通常どおりログインする。
        await context.SignOutAsync(SetupScheme);
        diagnose("complete-accepted", "no-login-session");
        await context.Response.WriteAsJsonAsync(new { message = "初期設定が完了しました。登録したパスキーでログインしてください。" }, ct);
    }

    // ---- 共通 ----

    /// <summary>初期設定用の限定Cookieのclaimだけを読む（DBでの検証はしない。使う側が <see cref="PrivilegedSetupService.ValidateAsync"/> で毎回確かめる）。無ければnull。</summary>
    internal static async Task<PrivilegedSetupClaims?> ClaimsAsync(HttpContext context)
    {
        AuthenticateResult result;
        try { result = await context.AuthenticateAsync(SetupScheme); }
        catch (InvalidOperationException) { return null; } // スキーム未登録の配置
        if (!result.Succeeded || result.Principal is null) return null;
        var id = AuthenticationSession.SingleClaim(result.Principal, ClaimTypes.NameIdentifier);
        var nonce = AuthenticationSession.SingleClaim(result.Principal, NonceClaim);
        var stamp = AuthenticationSession.SingleClaim(result.Principal, StampClaim);
        return id is null || nonce is null || stamp is null ? null : new PrivilegedSetupClaims(id, nonce, stamp);
    }

    /// <summary>限定Cookie→グラント・ユーザー状態の確認。どこで外れても同じ結果（null）。</summary>
    static async Task<(PrivilegedSetupClaims?, PrivilegedSetupView?)> Session(HttpContext context)
    {
        if (await ClaimsAsync(context) is not { } claims) return (null, null);
        var view = await context.RequestServices.GetRequiredService<PrivilegedSetupService>().ValidateAsync(claims, context.RequestAborted);
        return view is null ? (null, null) : (claims, view);
    }

    static bool UserAllowed(HttpContext context, PrivilegedSetupClaims claims)
    {
        var o = context.RequestServices.GetRequiredService<IOptions<PrivilegedSetupOptions>>().Value;
        return context.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>()
            .TryEnter("privileged-setup|" + claims.UserId, context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window);
    }
}
