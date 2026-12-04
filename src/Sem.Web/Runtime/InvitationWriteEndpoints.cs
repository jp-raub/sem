using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 招待の書込みAPI（WP23。PR①＝招待依頼の送信 <c>POST /api/ui/invitations/requests</c>。UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// 通常セッションの全員が送れる。<c>POST /api/ui/invitations</c> は登録しない（405のまま）。
/// 入力検査（400）はセッション確認（401／403）の後。応答へ入力値（理由）を出さない。
/// </summary>
public static class InvitationWriteEndpoints
{
    public const int BodyLimit = 4 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "送信できませんでした。時間をおいて再度お試しください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。開き直して最新の内容を確認してください。";
    const string PendingExists = "確認待ちの依頼があります。判断されるまでお待ちください。";

    public static void MapSemInvitationWrites(this WebApplication app)
    {
        app.MapPost("/api/ui/invitations/requests", async (HttpContext c, InvitationRequestService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Submit(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task Submit(HttpContext c, InvitationRequestService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("invitation-request:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.InvitationRequestUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先にセッションを確認する。書込みでは同じトランザクション内で再確認する。
            var auth = await service.AuthorizeAsync(session, c.RequestAborted);
            if (auth == EventAdminStatus.Unauthorized) { await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
            if (auth != EventAdminStatus.Ok) { await Error(c, StatusCodes.Status500InternalServerError, Failed); return; }
            InvitationRequestInput input;
            try { input = InvitationRequestRules.Parse(document.RootElement); }
            catch (InvitationRequestInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.SubmitAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok:
                    await c.Response.WriteAsJsonAsync(new { id = r.View!.Id, status = r.View.Status, count = r.View.Count, days = r.View.Days, createdAt = r.View.CreatedAt }, c.RequestAborted);
                    break;
                case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case EventAdminStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = r.Code == "operationId" ? OperationConflict : PendingExists, code = r.Code }, c.RequestAborted);
                    break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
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
