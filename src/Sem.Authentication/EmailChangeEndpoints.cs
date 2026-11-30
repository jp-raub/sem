using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
namespace Sem.Authentication;

/// <summary>
/// メールアドレス変更のHTTP境界（<c>/api/account/email/{action}</c>）。実認証モードだけに登録され、demoには存在しない。
/// 通常セッション（Application）を<see cref="AuthenticationSession.ValidAsync"/>（<see cref="AccountPasskeyEndpoints.SessionAsync"/>経由）で<b>毎回</b>確認する。
/// 登録用Cookie（別スキーム）や将来の復旧スキームでは入れない＝復旧トークンではメールを変更できない。画面・ProductUIは含めない。
/// </summary>
public static class EmailChangeEndpoints
{
    public const int SmallBodyLimit = 4 * 1024, LargeBodyLimit = 64 * 1024, MaxCredentialLength = 50_000, MaxEmailLength = 254;
    const string Unauthenticated = "ログインしてください。";
    const string Rejected = "操作を完了できませんでした。最初からやり直してください。";
    const string NotFound = "対象が見つかりません。";
    const string Throttled = "時間をおいてお試しください。";
    const string MailUnavailable = "現在メールを送信できないため、メールアドレスを変更できません。";

    static readonly string[] Actions = ["state", "begin", "reauth", "resend", "confirm", "cancel"];

    public static async Task Handle(HttpContext context, AuthenticationSettings settings, IAntiforgery antiforgery)
    {
        var action = context.Request.RouteValues["action"]?.ToString();
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Sem.EmailChangeBoundary");
        var diagnosticId = Guid.NewGuid().ToString("N");
        context.Response.Headers["X-SEM-EmailChange-Diagnostic"] = diagnosticId;
        // メール・トークン・Cookie・credential・例外本文等の秘密値を記録しない。
        void Diagnose(string stage, string reason) =>
            logger.LogInformation(new EventId(4322, "EmailChangeBoundary"),
                "SEM_EMAIL_CHANGE_BOUNDARY action={Action} stage={Stage} reason={Reason} diagnostic={DiagnosticId}", action, stage, reason, diagnosticId);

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
            var s0 = await AccountPasskeyEndpoints.SessionAsync(context);
            if (s0 is null) { Diagnose("state-rejected", "no-session"); await JsonPostBoundary.WriteError(context, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
            if (!UserAllowed(context, s0)) { await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var change = await context.RequestServices.GetRequiredService<EmailChangeService>().GetStateAsync(s0, context.RequestAborted);
            await context.Response.WriteAsJsonAsync(new { change = change is null ? null : ChangeView(change) }, context.RequestAborted);
            return;
        }

        var bodyLimit = action == "reauth" ? LargeBodyLimit : SmallBodyLimit;
        using var document = await JsonPostBoundary.ReadAsync(context, settings, antiforgery, bodyLimit, Diagnose);
        if (document is null) return;
        var session = await AccountPasskeyEndpoints.SessionAsync(context);
        if (session is null) { Diagnose("rejected", "no-session"); await JsonPostBoundary.WriteError(context, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
        if (!UserAllowed(context, session)) { Diagnose("rejected", "throttled"); await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }

        var service = context.RequestServices.GetRequiredService<EmailChangeService>();
        var ct = context.RequestAborted;
        var root = document.RootElement;
        switch (action)
        {
            case "begin":
            {
                var f = JsonPostBoundary.ReadStrings(root, ["email"], [MaxEmailLength]);
                var r = await service.BeginAsync(session, f[0], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { id = r.Value!.Id, options = ParseOptions(r.Value.Options), expiresAt = r.Value.ExpiresAt }, ct);
                break;
            }
            case "reauth":
            {
                var f = JsonPostBoundary.ReadStrings(root, ["id", "credential"], [64, MaxCredentialLength]);
                var r = await service.ReauthenticateAsync(session, f[0], f[1], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { change = ChangeView(r.Value!.Change), mailAccepted = r.Value.MailAccepted }, ct);
                break;
            }
            case "resend":
            {
                var f = JsonPostBoundary.ReadStrings(root, ["id"], [64]);
                var r = await service.ResendAsync(session, f[0], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { change = ChangeView(r.Value!.Change), mailAccepted = r.Value.MailAccepted }, ct);
                break;
            }
            case "confirm":
            {
                var f = JsonPostBoundary.ReadStrings(root, ["token"], [128]);
                var r = await service.ConfirmAsync(session, f[0], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { message = "メールアドレスを変更しました。新しいメールアドレスでログインし直してください。" }, ct);
                break;
            }
            default: // cancel
            {
                var f = JsonPostBoundary.ReadStrings(root, ["id"], [64]);
                if (!await Fail(context, await service.CancelAsync(session, f[0], ct), Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { message = "メールアドレスの変更を取り消しました。" }, ct);
                break;
            }
        }
        Diagnose("completed", "ok");
    }

    static object ChangeView(EmailChangeView c) => new { id = c.Id, stage = c.Stage, expiresAt = c.ExpiresAt };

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
            AccountPasskeyStatus.Throttled => (StatusCodes.Status429TooManyRequests, Throttled),
            AccountPasskeyStatus.MailUnavailable => (StatusCodes.Status503ServiceUnavailable, MailUnavailable),
            _ => (StatusCodes.Status400BadRequest, Rejected)
        };
        await JsonPostBoundary.WriteError(context, code, message);
        return false;
    }

    static bool UserAllowed(HttpContext context, AccountPasskeySession session)
    {
        var o = context.RequestServices.GetRequiredService<IOptions<EmailChangeOptions>>().Value;
        // パスキー操作と同じ上限器を使うが、キーに用途を付けて数えを分ける。
        return context.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>()
            .TryEnter("email-change|" + session.UserId, context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window);
    }
}
