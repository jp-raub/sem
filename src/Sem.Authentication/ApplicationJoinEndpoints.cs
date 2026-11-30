using System.ComponentModel.DataAnnotations;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sem.Web.Data;
namespace Sem.Authentication;

/// <summary>
/// 招待登録のHTTP境界。境界検査（POST限定・クエリ禁止・本文上限・JSON/UTF-8厳格・Origin完全一致・CSRF）は
/// ログインと同等。画面・業務APIは含めない。登録用Cookieは別スキーム（既定スキームから見えない）。
/// </summary>
public static class ApplicationJoinEndpoints
{
    public const string EnrollmentScheme = "SEM.Enrollment";
    public const string EnrollmentCookieName = "__Host-SEM-Enrollment";
    public const string NonceClaim = "sem.enrollment-nonce";
    public const string StampClaim = "sem.enrollment-stamp";
    const int StartBodyLimit = 4 * 1024, SmallBodyLimit = 4 * 1024, CompleteBodyLimit = 64 * 1024, MaxCredentialLength = 50_000;
    static readonly UTF8Encoding StrictUtf8 = new(false, true);
    const string Accepted = "受け付けました。メールが届かない場合は、時間をおいてもう一度お試しください。";
    const string InvalidInvitation = "招待リンクが無効、期限切れ、または利用上限に達しています。";
    const string InvalidInput = "入力内容を確認してください。";
    const string MailUnavailable = "現在メールを送信できないため、登録を開始できません。";
    const string InvalidConfirm = "確認リンクは無効、期限切れ、または使用済みです。";
    const string NoEnrollment = "登録の手続きを続行できません。招待メールのリンクからやり直してください。";
    const string CompleteFailed = "登録を完了できませんでした。招待メールのリンクからやり直してください。";

    public static void ConfigureEnrollmentCookie(CookieAuthenticationOptions o, JoinOptions join)
    {
        o.Cookie.Name = EnrollmentCookieName;
        o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        o.Cookie.HttpOnly = true; o.Cookie.Path = "/"; o.Cookie.SameSite = SameSiteMode.Strict; o.Cookie.IsEssential = true;
        // 非永続・延長なし。実際の有効期限は行（EmailTicket）が決め、毎回DBで確認する。
        o.ExpireTimeSpan = join.EnrollmentLifetime; o.SlidingExpiration = false;
        o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
        o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
    }

    public static async Task Handle(HttpContext context, AuthenticationSettings settings, IAntiforgery antiforgery)
    {
        var action = context.Request.RouteValues["action"]?.ToString();
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Sem.JoinBoundary");
        var diagnosticId = Guid.NewGuid().ToString("N");
        context.Response.Headers["X-SEM-Join-Diagnostic"] = diagnosticId;
        // メール・トークン・Cookie・credential・例外本文等の秘密値を記録しない。
        void Diagnose(string stage, string reason) =>
            logger.LogInformation(new EventId(4311, "JoinBoundary"),
                "SEM_JOIN_BOUNDARY action={Action} stage={Stage} reason={Reason} diagnostic={DiagnosticId}", action, stage, reason, diagnosticId);

        if (action is not ("start" or "confirm" or "status" or "passkey-options" or "complete"))
        {
            await WriteError(context, StatusCodes.Status404NotFound, "操作が見つかりません。");
            return;
        }
        if (context.Request.QueryString.HasValue)
        {
            await WriteError(context, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。");
            return;
        }
        if (action == "status")
        {
            if (!HttpMethods.IsGet(context.Request.Method))
            {
                context.Response.Headers.Allow = "GET";
                await WriteError(context, StatusCodes.Status405MethodNotAllowed, "この操作ではGETを使用してください。");
                return;
            }
            if (context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
            {
                await WriteError(context, StatusCodes.Status400BadRequest, "本文は使用できません。");
                return;
            }
            await Status(context, Diagnose);
            return;
        }
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.Headers.Allow = "POST";
            await WriteError(context, StatusCodes.Status405MethodNotAllowed, "この操作ではPOSTを使用してください。");
            return;
        }

        var bodyLimit = action switch { "start" => StartBodyLimit, "complete" => CompleteBodyLimit, _ => SmallBodyLimit };
        if (context.Request.ContentLength is long contentLength && contentLength > bodyLimit)
        {
            await WriteError(context, StatusCodes.Status413PayloadTooLarge, "リクエスト本文が大きすぎます。");
            return;
        }
        if (!HasJsonContentType(context.Request.ContentType))
        {
            await WriteError(context, StatusCodes.Status415UnsupportedMediaType, "application/jsonで送信してください。");
            return;
        }
        var contentEncoding = context.Request.Headers["Content-Encoding"];
        if (contentEncoding.Count > 1 || contentEncoding.Count == 1 &&
            !string.Equals(contentEncoding[0]?.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
        {
            await WriteError(context, StatusCodes.Status415UnsupportedMediaType, "圧縮されたリクエスト本文は使用できません。");
            return;
        }
        if (!string.Equals(context.Request.Headers.Origin.ToString(), settings.PublicOrigin, StringComparison.Ordinal))
        {
            var origins = context.Request.Headers.Origin;
            Diagnose("origin-rejected", origins.Count == 0 ? "missing" : origins.Count != 1 ? "multiple" : origins[0] == "null" ? "opaque" : "mismatch");
            await WriteError(context, StatusCodes.Status403Forbidden, "この送信元からの操作は許可されていません。");
            return;
        }
        if (!context.Request.Headers.TryGetValue("X-CSRF-TOKEN", out var csrfValues) || csrfValues.Count != 1 || string.IsNullOrWhiteSpace(csrfValues[0]))
        {
            Diagnose("csrf-rejected", "header-missing-or-invalid");
            await WriteError(context, StatusCodes.Status400BadRequest, "ページを再読み込みしてください。");
            return;
        }
        // CSRF検証より前に本文サイズを制限する。
        var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = bodyLimit;
        try { await antiforgery.ValidateRequestAsync(context); }
        catch (AntiforgeryValidationException) { Diagnose("csrf-rejected", "validation-failed"); throw; }
        // 通常セッション中の利用者は対象外（別人の登録でセッションが入れ替わる混乱を防ぐ）。
        if (context.User.Identity?.IsAuthenticated == true)
        {
            Diagnose("rejected", "already-authenticated");
            await WriteError(context, StatusCodes.Status403Forbidden, "ログアウトしてから操作してください。");
            return;
        }
        Diagnose("request-boundary-passed", "origin-and-csrf-valid");

        byte[] bytes;
        try { bytes = await ReadBoundedBodyAsync(context.Request, bodyLimit, context.RequestAborted); }
        catch (BodyTooLargeException)
        {
            await WriteError(context, StatusCodes.Status413PayloadTooLarge, "リクエスト本文が大きすぎます。");
            return;
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await WriteError(context, StatusCodes.Status413PayloadTooLarge, "リクエスト本文が大きすぎます。");
            return;
        }
        string json;
        try { json = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new JsonException(); }
        if (json.Length > 0 && json[0] == '﻿') throw new JsonException();
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 4
        });

        switch (action)
        {
            case "start": await Start(context, document.RootElement, Diagnose); break;
            case "confirm": await Confirm(context, document.RootElement, Diagnose); break;
            case "passkey-options":
                ReadStrings(document.RootElement, [], []);
                await PasskeyOptions(context, Diagnose); break;
            default: await Complete(context, document.RootElement, Diagnose); break;
        }
    }

    // ---- start ----

    static async Task Start(HttpContext context, JsonElement root, Action<string, string> diagnose)
    {
        var f = ReadStrings(root, ["invite", "name", "reading", "email"], [128, 200, 200, 400], allowEmpty: true);
        var join = context.RequestServices.GetRequiredService<JoinService>();
        switch (await join.StartAsync(f[0], f[1], f[2], f[3], context.RequestAborted))
        {
            case JoinStartResult.MailUnavailable:
                diagnose("start-rejected", "mail-unavailable");
                await WriteError(context, StatusCodes.Status503ServiceUnavailable, MailUnavailable); return;
            case JoinStartResult.InvalidInput:
                diagnose("start-rejected", "invalid-input");
                await WriteError(context, StatusCodes.Status400BadRequest, InvalidInput); return;
            case JoinStartResult.InvalidInvitation:
                diagnose("start-rejected", "invitation-unusable");
                await WriteError(context, StatusCodes.Status400BadRequest, InvalidInvitation); return;
        }
        diagnose("start-accepted", "uniform");
        context.Response.StatusCode = StatusCodes.Status202Accepted;
        await context.Response.WriteAsJsonAsync(new { message = Accepted }, context.RequestAborted);
    }

    // ---- confirm ----

    static async Task Confirm(HttpContext context, JsonElement root, Action<string, string> diagnose)
    {
        var token = ReadStrings(root, ["token"], [128])[0];
        var join = context.RequestServices.GetRequiredService<JoinService>();
        var confirmation = await join.ConfirmAsync(token, context.RequestAborted);
        if (confirmation is null)
        {
            diagnose("confirm-rejected", "uniform");
            await WriteError(context, StatusCodes.Status400BadRequest, InvalidConfirm);
            return;
        }
        var view = await join.ValidateAsync(confirmation.Claims, context.RequestAborted);
        if (view is null)
        {
            await WriteError(context, StatusCodes.Status400BadRequest, InvalidConfirm);
            return;
        }
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, confirmation.Claims.UserId),
            new Claim(NonceClaim, confirmation.Claims.Nonce),
            new Claim(StampClaim, confirmation.Claims.Stamp)], EnrollmentScheme));
        await context.SignInAsync(EnrollmentScheme, principal, new AuthenticationProperties
        {
            IsPersistent = false, AllowRefresh = false, ExpiresUtc = confirmation.ExpiresAt
        });
        diagnose("confirm-accepted", "enrollment-issued");
        await context.Response.WriteAsJsonAsync(new
        {
            message = "メールアドレスを確認しました。続けてパスキーを登録してください。",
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
            await WriteError(context, StatusCodes.Status401Unauthorized, NoEnrollment);
            return;
        }
        // 表示名・段階・期限だけ。メール・ID・stampは返さない。
        await context.Response.WriteAsJsonAsync(new { displayName = view.DisplayName, stage = "passkey-pending", emailConfirmed = true, expiresAt = view.ExpiresAt }, context.RequestAborted);
    }

    // ---- passkey-options ----

    static async Task PasskeyOptions(HttpContext context, Action<string, string> diagnose)
    {
        var (claims, view) = await Session(context);
        if (view is null || claims is null)
        {
            diagnose("options-rejected", "uniform");
            await WriteError(context, StatusCodes.Status401Unauthorized, NoEnrollment);
            return;
        }
        var passkeys = context.RequestServices.GetRequiredService<IPasskeyEnrollment>();
        var options = await passkeys.CreateOptionsAsync(new PasskeyUserEntity { Id = view.UserId, Name = view.UserName, DisplayName = view.DisplayName });
        using var parsed = JsonDocument.Parse(options);
        var attempts = context.RequestServices.GetRequiredService<EnrollmentAttemptStore>();
        var token = attempts.Issue(claims.Nonce, parsed.RootElement.GetProperty("challenge").GetString()!);
        if (token is null)
        {
            await WriteError(context, StatusCodes.Status429TooManyRequests, "時間をおいてお試しください。");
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
        var credential = ReadStrings(root, ["credential"], [MaxCredentialLength])[0];
        var (claims, view) = await Session(context);
        if (view is null || claims is null)
        {
            diagnose("complete-rejected", "no-enrollment");
            await WriteError(context, StatusCodes.Status401Unauthorized, NoEnrollment);
            return;
        }
        string challenge;
        try { challenge = EnrollmentAttemptStore.ReadChallenge(credential); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw new ValidationException(CompleteFailed);
        }
        // challengeは一回限り。失敗した試行も再使用できない。
        context.Response.Cookies.Delete(EnrollmentAttemptStore.CookieName, EnrollmentAttemptStore.CookieOptions());
        var attempts = context.RequestServices.GetRequiredService<EnrollmentAttemptStore>();
        if (!attempts.Consume(context.Request.Cookies[EnrollmentAttemptStore.CookieName], claims.Nonce, challenge))
        {
            diagnose("complete-rejected", "challenge-not-consumable");
            await WriteError(context, StatusCodes.Status400BadRequest, CompleteFailed);
            return;
        }
        PasskeyAttestationResult attestation;
        try { attestation = await context.RequestServices.GetRequiredService<IPasskeyEnrollment>().VerifyAsync(credential); }
        catch (Exception e) when (e is InvalidOperationException or JsonException or FormatException or ArgumentException)
        {
            diagnose("complete-rejected", "native-state-invalid");
            await WriteError(context, StatusCodes.Status400BadRequest, CompleteFailed);
            return;
        }
        if (!attestation.Succeeded || attestation.Passkey is null || !attestation.Passkey.IsUserVerified ||
            attestation.UserEntity?.Id != claims.UserId)
        {
            diagnose("complete-rejected", "attestation-refused");
            await WriteError(context, StatusCodes.Status400BadRequest, CompleteFailed);
            return;
        }
        var join = context.RequestServices.GetRequiredService<JoinService>();
        if (!await join.CompleteAsync(claims, attestation.Passkey, context.RequestAborted))
        {
            diagnose("complete-rejected", "transaction-refused");
            await WriteError(context, StatusCodes.Status400BadRequest, CompleteFailed);
            return;
        }
        // 有効化済み。限定Cookieを消し、ログインと同じ方法で通常セッションを発行する。
        await context.SignOutAsync(EnrollmentScheme);
        var users = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var signin = context.RequestServices.GetRequiredService<SignInManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(claims.UserId);
        if (user is not { Enabled: true, EmailConfirmed: true })
        {
            await WriteError(context, StatusCodes.Status500InternalServerError, "登録は完了しました。ログイン画面からログインしてください。");
            return;
        }
        await signin.SignInWithClaimsAsync(user, false,
            [new Claim(AuthenticationSession.SessionClaim, AuthenticationSession.NewSession())]);
        diagnose("complete-accepted", "session-issued");
        await context.Response.WriteAsJsonAsync(new { message = "登録が完了しました。" }, context.RequestAborted);
    }

    // ---- 共通 ----

    /// <summary>登録用Cookie→行・ユーザー・招待の確認。どこで外れても同じ結果（null）。</summary>
    static async Task<(JoinEnrollmentClaims?, JoinEnrollmentView?)> Session(HttpContext context)
    {
        var result = await context.AuthenticateAsync(EnrollmentScheme);
        if (!result.Succeeded || result.Principal is null) return (null, null);
        var id = AuthenticationSession.SingleClaim(result.Principal, ClaimTypes.NameIdentifier);
        var nonce = AuthenticationSession.SingleClaim(result.Principal, NonceClaim);
        var stamp = AuthenticationSession.SingleClaim(result.Principal, StampClaim);
        if (id is null || nonce is null || stamp is null) return (null, null);
        var claims = new JoinEnrollmentClaims(id, nonce, stamp);
        var view = await context.RequestServices.GetRequiredService<JoinService>().ValidateAsync(claims, context.RequestAborted);
        return view is null ? (null, null) : (claims, view);
    }

    static bool HasJsonContentType(string? value)
    {
        if (!MediaTypeHeaderValue.TryParse(value, out var mediaType) ||
            !string.Equals(mediaType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)) return false;
        var parameters = mediaType.Parameters.ToArray();
        return parameters.Length == 0 || parameters.Length == 1 &&
            string.Equals(parameters[0].Name, "charset", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(parameters[0].Value?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase);
    }

    // 期待するプロパティだけを、文字列として、重複なく受け取る。空文字・制御文字は意味検査へ回さず拒否。
    static string[] ReadStrings(JsonElement root, string[] names, int[] maxLengths, bool allowEmpty = false)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new ValidationException(InvalidInput);
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != names.Length || properties.Select(p => p.Name).Distinct().Count() != names.Length)
            throw new ValidationException(InvalidInput);
        var values = new string[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            var property = properties.SingleOrDefault(p => p.Name == names[i]);
            if (property.Value.ValueKind != JsonValueKind.String) throw new ValidationException(InvalidInput);
            var value = property.Value.GetString()?.Trim();
            if (value is null || (!allowEmpty && value.Length == 0) || value.Length > maxLengths[i] || value.Any(char.IsControl))
                throw new ValidationException(InvalidInput);
            values[i] = value;
        }
        return values;
    }

    static async Task<byte[]> ReadBoundedBodyAsync(HttpRequest request, int maxBytes, CancellationToken ct)
    {
        using var output = new MemoryStream(Math.Min(maxBytes, 4096));
        var buffer = new byte[Math.Min(maxBytes + 1, 4096)];
        while (true)
        {
            var remaining = maxBytes + 1 - checked((int)output.Length);
            if (remaining <= 0) throw new BodyTooLargeException();
            var read = await request.Body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), ct);
            if (read == 0) break;
            output.Write(buffer, 0, read);
            if (output.Length > maxBytes) throw new BodyTooLargeException();
        }
        return output.ToArray();
    }

    static async Task WriteError(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new { error = message }, context.RequestAborted);
    }

    sealed class BodyTooLargeException : Exception { }
}
