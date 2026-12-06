using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Web.Runtime.PushDelivery;
namespace Sem.Web.Runtime;

/// <summary>
/// 任意通知のPush配信の全体スイッチAPI（WP25 PR⑩。UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// <c>GET /api/ui/admin/manual-push</c>＝{enabled, epoch, senderConfigured}、<c>POST /api/ui/admin/manual-push</c>＝{operationId, expectedEpoch, enabled} → {enabled, epoch}。
/// 全体管理者以外は404（非公開方針。未認証は401、限定セッションは403）。権限は入力検査（400）より先に確認する。応答へ入力値を出さない。
/// <c>senderConfigured</c> は送信器が有効（<see cref="DisabledPushSender"/> でない）かの真偽だけで、鍵・設定値は返さない。
/// </summary>
public static class ManualPushActivationEndpoints
{
    public const string Route = "/api/ui/admin/manual-push";
    public const int BodyLimit = 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "見つかりません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string VersionConflict = "設定は他の操作で更新されています。開き直して最新の状態を確認してください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。開き直して最新の状態を確認してください。";

    public static void MapSemManualPushActivation(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, ManualPushActivationService service) =>
        {
            try { await Read(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost(Route, async (HttpContext c, ManualPushActivationService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task<bool> Reject(HttpContext c, EventAdminStatus status)
    {
        switch (status)
        {
            case EventAdminStatus.Ok: return false;
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static bool UserAllowed(HttpContext c, AccountPasskeySession s, string kind)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("manual-push-activation-" + kind + ":" + s.UserId,
            c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.ManualPushActivationUserPermitLimit, o.Window);
    }

    static async Task Read(HttpContext c, ManualPushActivationService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        if (!UserAllowed(c, session, "read")) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.ReadViewAsync(session, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        var configured = c.RequestServices.GetService<IPushSender>() is { } sender and not DisabledPushSender;
        await c.Response.WriteAsJsonAsync(new { enabled = r.View!.Enabled, epoch = r.View.Epoch, senderConfigured = configured }, c.RequestAborted);
    }

    static async Task Save(HttpContext c, ManualPushActivationService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException)
        {
            await WriteInvalid(c, "body");
            return;
        }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            if (!UserAllowed(c, session, "save")) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限を確認する（非管理者へ項目の検査結果を返さない）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, c.RequestAborted))) return;
            ManualPushActivationInput input;
            try { input = ManualPushActivationRules.Parse(document.RootElement); }
            catch (ManualPushActivationInputException e) { await WriteInvalid(c, e.Code); return; }
            var r = await service.SetAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok:
                    await c.Response.WriteAsJsonAsync(new { enabled = r.View!.Enabled, epoch = r.View.Epoch }, c.RequestAborted);
                    break;
                case EventAdminStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = r.Code == "operationId" ? OperationConflict : VersionConflict, code = r.Code }, c.RequestAborted);
                    break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    /// <summary>項目別の固定コードだけを返す。入力値・例外本文は含めない。</summary>
    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }
}
