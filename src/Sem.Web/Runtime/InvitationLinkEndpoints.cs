using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 招待リンクの表示API（WP23 PR④。UIは未接続・読取専用）。実認証モード（<c>MapSemInvitationWrites</c> 経由）だけに登録され、demoには存在しない。
/// 本人 <c>GET /api/ui/invitations/{id}/link</c>（通常セッション。所有者だけ。他人・存在しないIDは同じ404）と、
/// 管理者 <c>GET /api/ui/administration/invitations/{id}/link</c>（全体管理者だけ。用途限定セッションは403）。応答は <c>{token}</c> だけ。
/// 順序：クエリ・本文 → セッション → 流量（IPは既存の読取政策・ユーザー別は本API用）→ 権限（DB）→ ID検査 → 状態 → 復号。
/// トークンは応答の本文以外（ログ・監査・エラー文言）へ出さない。常に <c>Cache-Control: no-store</c>。
/// </summary>
public static class InvitationLinkEndpoints
{
    const string Unauthenticated = "ログインしてください。";
    const string Throttled = "時間をおいてお試しください。";
    const string NotAdmin = "招待リンクを表示できるのは全体管理者だけです。";
    const string NotFound = "招待が見つかりません。";
    const string NotUsable = "この招待は有効ではないため、リンクを表示できません。";
    const string Undecryptable = "リンクを表示できません。管理者へ確認してください。";
    const string Failed = "処理できませんでした。時間をおいて再度お試しください。";

    public static void MapSemInvitationLinks(this WebApplication app)
    {
        app.MapGet("/api/ui/invitations/{id}/link", async (HttpContext c, string id, InvitationLinkService service) =>
        {
            try { await Show(c, id, service, false); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapGet("/api/ui/administration/invitations/{id}/link", async (HttpContext c, string id, InvitationLinkService service) =>
        {
            try { await Show(c, id, service, true); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task Show(HttpContext c, string id, InvitationLinkService service, bool admin)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter((admin ? "invitation-link-admin:" : "invitation-link:") + session.UserId,
                c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.InvitationLinkUserPermitLimit, o.Window))
        { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.ReadAsync(session, id, admin, c.RequestAborted);
        switch (r.Status)
        {
            case EventAdminStatus.Ok: await c.Response.WriteAsJsonAsync(new { token = r.Token }, c.RequestAborted); break;
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
            case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); break;
            case EventAdminStatus.Invalid when r.Code == InvitationLinkService.IdCode:
                c.Response.StatusCode = StatusCodes.Status400BadRequest;
                await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code = InvitationLinkService.IdCode }, c.RequestAborted);
                break;
            case EventAdminStatus.Invalid: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
            case EventAdminStatus.Conflict:
                c.Response.StatusCode = StatusCodes.Status409Conflict;
                await c.Response.WriteAsJsonAsync(new { error = NotUsable, code = InvitationLinkService.NotUsable }, c.RequestAborted);
                break;
            case EventAdminStatus.Failed when r.Code == InvitationLinkService.Undecryptable:
                c.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
                await c.Response.WriteAsJsonAsync(new { error = Undecryptable, code = InvitationLinkService.Undecryptable }, c.RequestAborted);
                break;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
        }
    }
}
