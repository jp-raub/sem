using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sem.Web.Data;
namespace Sem.Authentication;

/// <summary>
/// アカウントのパスキー追加・削除のHTTP境界（<c>/api/account/passkeys/{action}</c>）。実認証モードだけに登録され、demoには存在しない。
/// 通常セッション（Application）を<see cref="AuthenticationSession.ValidAsync"/>で<b>毎回</b>確認する。
/// 登録用Cookie（別スキーム）や将来の復旧スキームでは入れない。画面・ProductUIは含めない。
/// </summary>
public static class AccountPasskeyEndpoints
{
    public const int SmallBodyLimit = 4 * 1024, LargeBodyLimit = 64 * 1024, MaxCredentialLength = 50_000;
    const string Unauthenticated = "ログインしてください。";
    const string Rejected = "操作を完了できませんでした。最初からやり直してください。";
    const string NotFound = "対象が見つかりません。";
    const string Conflict = "最後のパスキーは削除できません。または、対象はすでに変更されています。最新の状態を確認してください。";
    const string Throttled = "時間をおいてお試しください。";
    const string MailUnavailable = "現在メールを送信できないため、パスキーの追加・削除はできません。";
    const string EmailUnconfirmed = "メールのリンクでの確認がまだ完了していません。届いたメールのリンクを開いてから、もう一度お試しください。";

    static readonly string[] Actions =
        ["state", "add-begin", "add-reauth", "add-resend", "add-confirm", "add-options", "add-complete", "add-cancel", "delete-begin", "delete-confirm", "delete-complete", "rename"];

    public static async Task Handle(HttpContext context, AuthenticationSettings settings, IAntiforgery antiforgery)
    {
        var action = context.Request.RouteValues["action"]?.ToString();
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Sem.AccountPasskeyBoundary");
        var diagnosticId = Guid.NewGuid().ToString("N");
        context.Response.Headers["X-SEM-AccountPasskey-Diagnostic"] = diagnosticId;
        // メール・トークン・Cookie・credential・Credential ID・例外本文等の秘密値を記録しない。
        void Diagnose(string stage, string reason) =>
            logger.LogInformation(new EventId(4321, "AccountPasskeyBoundary"),
                "SEM_ACCOUNT_PASSKEY_BOUNDARY action={Action} stage={Stage} reason={Reason} diagnostic={DiagnosticId}", action, stage, reason, diagnosticId);

        if (action is null || !Actions.Contains(action))
        {
            await JsonPostBoundary.WriteError(context, StatusCodes.Status404NotFound, "操作が見つかりません。");
            return;
        }
        if (context.Request.QueryString.HasValue)
        {
            await JsonPostBoundary.WriteError(context, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。");
            return;
        }
        if (action == "state")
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
            var s0 = await SessionAsync(context);
            if (s0 is null) { Diagnose("state-rejected", "no-session"); await JsonPostBoundary.WriteError(context, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
            if (!UserAllowed(context, s0)) { await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var state = await context.RequestServices.GetRequiredService<AccountPasskeyService>().GetStateAsync(s0, context.RequestAborted);
            await context.Response.WriteAsJsonAsync(new
            {
                keys = state.Keys.Select(k => new { @ref = k.Ref, name = k.Name, createdAt = k.CreatedAt }),
                addition = state.Addition is null ? null : AdditionView(state.Addition)
            }, context.RequestAborted);
            return;
        }

        var bodyLimit = action is "add-reauth" or "add-complete" or "delete-complete" ? LargeBodyLimit : SmallBodyLimit;
        using var document = await JsonPostBoundary.ReadAsync(context, settings, antiforgery, bodyLimit, Diagnose);
        if (document is null) return;
        var session = await SessionAsync(context);
        if (session is null) { Diagnose("rejected", "no-session"); await JsonPostBoundary.WriteError(context, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
        if (!UserAllowed(context, session)) { Diagnose("rejected", "throttled"); await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }

        var service = context.RequestServices.GetRequiredService<AccountPasskeyService>();
        var ct = context.RequestAborted;
        var root = document.RootElement;
        switch (action)
        {
            case "add-begin":
            {
                JsonPostBoundary.ReadStrings(root, [], []);
                var r = await service.BeginAddAsync(session, ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { id = r.Value!.Id, stage = "reauthentication", options = ParseOptions(r.Value.Options), expiresAt = r.Value.ExpiresAt }, ct);
                break;
            }
            case "add-reauth":
            {
                var f = JsonPostBoundary.ReadStrings(root, ["id", "credential"], [64, MaxCredentialLength]);
                var r = await service.ReauthenticateAsync(session, f[0], f[1], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { addition = AdditionView(r.Value!.Addition), mailAccepted = r.Value.MailAccepted }, ct);
                break;
            }
            case "add-resend":
            {
                var f = JsonPostBoundary.ReadStrings(root, ["id"], [64]);
                var r = await service.ResendAsync(session, f[0], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { addition = AdditionView(r.Value!.Addition), mailAccepted = r.Value.MailAccepted }, ct);
                break;
            }
            case "add-confirm":
            {
                var f = JsonPostBoundary.ReadStrings(root, ["token"], [128]);
                var r = await service.ConfirmAsync(session, f[0], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { addition = AdditionView(r.Value!) }, ct);
                break;
            }
            case "add-options":
            {
                JsonPostBoundary.ReadStrings(root, [], []);
                var r = await service.CreationOptionsAsync(session, ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(r.Value!, ct);
                break;
            }
            case "add-complete":
            {
                var f = JsonPostBoundary.ReadStrings(root, ["credential", "name"], [MaxCredentialLength, 200]);
                var r = await service.CompleteAddAsync(session, f[0], f[1], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { message = "パスキーを追加しました。" }, ct);
                break;
            }
            case "add-cancel":
            {
                var f = JsonPostBoundary.ReadStrings(root, ["id"], [64]);
                if (!await Fail(context, await service.CancelAddAsync(session, f[0], ct), Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { message = "パスキーの追加を取り消しました。" }, ct);
                break;
            }
            case "rename":
            {
                var f = JsonPostBoundary.ReadStrings(root, ["ref", "name"], [64, 200]);
                if (!await Fail(context, await service.RenameAsync(session, f[0], f[1], ct), Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { message = "パスキーの名前を変更しました。" }, ct);
                break;
            }
            case "delete-begin":
            {
                var f = JsonPostBoundary.ReadStrings(root, ["ref"], [64]);
                var r = await service.BeginDeleteAsync(session, f[0], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { proofId = r.Value!.ProofId, options = ParseOptions(r.Value.Options), expiresAt = r.Value.ExpiresAt, mailAccepted = r.Value.MailAccepted }, ct);
                break;
            }
            case "delete-confirm":
            {
                var f = JsonPostBoundary.ReadStrings(root, ["token"], [128]);
                var r = await service.ConfirmDeleteAsync(session, f[0], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { message = "メールアドレスを確認しました。元の画面へ戻って、削除を続けてください。" }, ct);
                break;
            }
            default: // delete-complete
            {
                var f = JsonPostBoundary.ReadStrings(root, ["proofId", "credential"], [64, MaxCredentialLength]);
                var r = await service.CompleteDeleteAsync(session, f[0], f[1], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { message = "パスキーを削除しました。" }, ct);
                break;
            }
        }
        Diagnose("completed", "ok");
    }

    static object AdditionView(AccountPasskeyAddition a) => new { id = a.Id, stage = a.Stage, expiresAt = a.ExpiresAt, registrationUntil = a.RegistrationUntil };

    // Identityが作ったoptions JSONを再エンコードせずにそのまま入れ子へ渡す。
    static JsonElement ParseOptions(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>Ok以外は応答を書いてfalse。失敗の理由は固定文だけ（入力・トークン・宛先を含めない）。</summary>
    static async Task<bool> Fail(HttpContext context, AccountPasskeyStatus status, Action<string, string> diagnose)
    {
        if (status == AccountPasskeyStatus.Ok) return true;
        diagnose("rejected", status.ToString());
        var (code, message) = status switch
        {
            AccountPasskeyStatus.NotFound => (StatusCodes.Status404NotFound, NotFound),
            AccountPasskeyStatus.Conflict => (StatusCodes.Status409Conflict, Conflict),
            AccountPasskeyStatus.Throttled => (StatusCodes.Status429TooManyRequests, Throttled),
            AccountPasskeyStatus.MailUnavailable => (StatusCodes.Status503ServiceUnavailable, MailUnavailable),
            AccountPasskeyStatus.EmailUnconfirmed => (StatusCodes.Status412PreconditionFailed, EmailUnconfirmed),
            _ => (StatusCodes.Status400BadRequest, Rejected)
        };
        await JsonPostBoundary.WriteError(context, code, message);
        return false;
    }

    static bool UserAllowed(HttpContext context, AccountPasskeySession session)
    {
        var o = context.RequestServices.GetRequiredService<IOptions<PasskeyAdditionOptions>>().Value;
        return context.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>()
            .TryEnter(session.UserId, context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window);
    }

    /// <summary>通常セッション（Application）の確認。毎回DBで、有効・メール確認済み・stamp一致・失効していないことを見る。</summary>
    internal static async Task<AccountPasskeySession?> SessionAsync(HttpContext context)
    {
        var principal = context.User;
        // 既定スキーム（Application）のCookie由来だけを受け付ける。登録用Cookie・他のスキームは対象外。
        if (principal.Identity is not { IsAuthenticated: true } ||
            !string.Equals(principal.Identity.AuthenticationType, IdentityConstants.ApplicationScheme, StringComparison.Ordinal)) return null;
        var db = context.RequestServices.GetRequiredService<ApplicationDbContext>();
        var identity = context.RequestServices.GetRequiredService<IOptions<IdentityOptions>>().Value;
        if (!await AuthenticationSession.ValidAsync(db, principal, identity, context.RequestAborted)) return null;
        var id = AuthenticationSession.SingleClaim(principal, identity.ClaimsIdentity.UserIdClaimType);
        var stamp = AuthenticationSession.SingleClaim(principal, identity.ClaimsIdentity.SecurityStampClaimType);
        var session = AuthenticationSession.SingleClaim(principal, AuthenticationSession.SessionClaim);
        if (id is null || stamp is null || session is null) return null;
        return new AccountPasskeySession(id, AuthenticationSession.Hash(session), stamp);
    }
}
