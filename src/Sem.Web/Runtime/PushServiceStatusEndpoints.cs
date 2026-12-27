using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Web.Runtime.PushDelivery;
namespace Sem.Web.Runtime;

/// <summary>
/// サービス全体のPush配信の状態（読取専用）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// <c>GET /api/ui/admin/push-service</c>＝{enabled}。<c>enabled</c> はVAPID設定が揃い送信器が有効かの真偽だけ（鍵・設定値は返さない）。切り替えるAPIは無い（VAPIDの有無で決まる）。
/// 全体管理者以外は404（非公開方針。未認証は401、限定セッションは403）。
/// </summary>
public static class PushServiceStatusEndpoints
{
    public const string Route = "/api/ui/admin/push-service";
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "見つかりません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "表示できませんでした。時間をおいて再度お試しください。";

    public static void MapSemPushServiceStatus(this WebApplication app) =>
        app.MapGet(Route, async (HttpContext c, PushServiceStatusService service) =>
        {
            try { await Read(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task Read(HttpContext c, PushServiceStatusService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("push-service-read:" + session.UserId,
                c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.PushServiceReadUserPermitLimit, o.Window)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        switch (await service.AuthorizeAsync(session, c.RequestAborted))
        {
            case EventAdminStatus.Ok: break;
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return;
            case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status404NotFound, NotFound); return;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return;
        }
        await c.Response.WriteAsJsonAsync(new { enabled = PushAvailability.IsConfigured(c.RequestServices.GetService<IPushSender>()) }, c.RequestAborted);
    }
}
