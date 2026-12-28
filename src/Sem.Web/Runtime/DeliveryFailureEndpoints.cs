using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// メール・Pushの送信失敗の読取API（管理画面「送信の失敗」。読み取りだけ・移行なし）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// <c>GET /api/ui/admin/delivery-failures</c>＝{counts:[{kind,failed,expired}×7], recent:[{at,kind,state,reason}×最大10]}。
/// 全体管理者以外は404（非公開方針。未認証は401、限定セッションは403）。応答へ宛先・利用者・イベント・本文・件名・端末を出さない。reason は固定語。
/// </summary>
public static class DeliveryFailureEndpoints
{
    public const string Route = "/api/ui/admin/delivery-failures";
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "見つかりません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "読み込めませんでした。時間をおいて再度お試しください。";

    public static void MapSemDeliveryFailures(this WebApplication app) =>
        app.MapGet(Route, async (HttpContext c, DeliveryFailureService service) =>
        {
            try { await Read(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task Read(HttpContext c, DeliveryFailureService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("delivery-failures-read:" + session.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.PushServiceReadUserPermitLimit, o.Window))
        { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.ReadViewAsync(session, c.RequestAborted);
        switch (r.Status)
        {
            case EventAdminStatus.Ok: break;
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return;
            case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status404NotFound, NotFound); return;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return;
        }
        await c.Response.WriteAsJsonAsync(new
        {
            counts = r.View!.Counts.Select(x => new { kind = x.Kind, failed = x.Failed, expired = x.Expired, sent = x.Sent }),
            recent = r.View.Recent.Select(x => new { at = x.At.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), kind = x.Kind, state = x.State.ToLowerInvariant(), reason = x.Reason }),
            sentRecent = (r.View.SentRecent ?? []).Select(x => new { at = x.At.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), kind = x.Kind, state = x.State.ToLowerInvariant(), reason = x.Reason })
        }, c.RequestAborted);
    }
}
