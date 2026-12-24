using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// イベントのヘッダー画像の保存・削除API。実認証モード（<c>MapSemEventOverview</c> 経由）だけに登録され、demoには存在しない。
/// <c>PUT /api/ui/events/{id}/header</c>（画像のバイト列。最大10MiB）と <c>DELETE</c>。読取は既存の <c>GET /api/ui/events/{id}/header</c>。
/// 境界検査・変換ゲート・形式／寸法の事前検査はプロフィール画像と共通。権限は入力検査・変換より先に確認し、権限の無い利用者へ画像の検査結果は返さない。
/// 対象は非担当・不明を区別せず404。操作の結果に画像のバイト・ファイル名・例外本文は含めない。
/// </summary>
public static class EventHeaderImageEndpoints
{
    const string Unauthenticated = "ログインしてください。";
    const string Forbidden = "この操作はこのログイン状態では使用できません。";
    const string NotFound = "イベントがないか、ヘッダー画像を編集する権限がありません。";
    const string Unprocessable = "保存済みのイベントを確認できないため保存できません。管理者へ確認してください。";

    public static void MapSemEventHeaderImage(this WebApplication app)
    {
        app.MapPut("/api/ui/events/{id}/header", async (HttpContext c, string id, EventHeaderImageService service, ProfileImageGate gate, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Handle(c, id, service, gate, antiforgery, settings, delete: false); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapDelete("/api/ui/events/{id}/header", async (HttpContext c, string id, EventHeaderImageService service, ProfileImageGate gate, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Handle(c, id, service, gate, antiforgery, settings, delete: true); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static async Task<bool> Reject(HttpContext c, EventOverviewSaveStatus status)
    {
        switch (status)
        {
            case EventOverviewSaveStatus.Ok: return false;
            case EventOverviewSaveStatus.Unauthorized: await ProfileImageEndpoints.Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventOverviewSaveStatus.Forbidden: await ProfileImageEndpoints.Error(c, StatusCodes.Status403Forbidden, Forbidden); return true;
            case EventOverviewSaveStatus.NotFound: await ProfileImageEndpoints.Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            case EventOverviewSaveStatus.Unprocessable: await ProfileImageEndpoints.Error(c, StatusCodes.Status422UnprocessableEntity, Unprocessable); return true;
            default: await ProfileImageEndpoints.Error(c, StatusCodes.Status500InternalServerError, ProfileImageEndpoints.Failed); return true;
        }
    }

    static async Task Handle(HttpContext c, string id, EventHeaderImageService service, ProfileImageGate gate, IAntiforgery antiforgery, AuthenticationSettings settings, bool delete)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (id.Length is < 1 or > 128) { await ProfileImageEndpoints.Error(c, StatusCodes.Status400BadRequest, "イベントを指定してください。"); return; }
        if (!await ProfileImageEndpoints.Boundary(c, antiforgery, settings, delete)) return;
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-header-image:" + session.UserId,
                c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.HeaderImageUserPermitLimit, o.Window))
        { await ProfileImageEndpoints.Error(c, StatusCodes.Status429TooManyRequests, ProfileImageEndpoints.Throttled); return; }
        // 本文を読む前に権限と対象を確認する（非担当・不明は同じ404。権限の無い利用者から画像の検査結果を引き出せない）。書込みでは同じトランザクション内で再確認する。
        if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;

        EventHeaderImageResult result;
        if (delete) result = await service.DeleteAsync(session, id, c.RequestAborted);
        else
        {
            var length = (int)c.Request.ContentLength!.Value;
            if (length < 12) { await ProfileImageEndpoints.Invalid(c, StatusCodes.Status400BadRequest, "decode"); return; }
            var sizeFeature = c.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = length;
            var input = new byte[length];
            try { await c.Request.Body.ReadExactlyAsync(input, c.RequestAborted); }
            catch (Exception e) when (e is EndOfStreamException or IOException or BadHttpRequestException) { await ProfileImageEndpoints.Invalid(c, StatusCodes.Status400BadRequest, "body"); return; }
            EventHeaderImageOutput output;
            try
            {
                ProfileImageProcessor.Inspect(input); // 形式・寸法・画素数。変換より前に、ゲートを使わずに拒否する。
                if (!gate.TryEnter()) { await ProfileImageEndpoints.Error(c, StatusCodes.Status429TooManyRequests, ProfileImageEndpoints.Busy); return; }
                try { output = await Task.Run(() => EventHeaderImageProcessor.Convert(input, Math.Min(o.HeaderImageMaxOutputBytes, EventHeaderImageProcessor.MaxOutputBytes))); }
                finally { gate.Exit(); }
            }
            catch (ProfileImageException e) { await ProfileImageEndpoints.Invalid(c, e.Status, e.Code); return; }
            result = await service.SaveAsync(session, id, output, c.RequestAborted);
        }
        if (result.Status != EventOverviewSaveStatus.Ok) { await Reject(c, result.Status); return; }
        await c.Response.WriteAsJsonAsync(delete ? new { hasHeader = false, changed = result.Changed, width = 0, height = 0 } : new { hasHeader = true, changed = result.Changed, width = result.Width, height = result.Height }, c.RequestAborted);
    }
}
