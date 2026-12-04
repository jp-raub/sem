using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 招待の書込みAPI（WP23。UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// PR①＝招待依頼の送信 <c>POST /api/ui/invitations/requests</c>（通常セッションの全員）。
/// PR②＝判断 <c>POST /api/ui/administration/invitations/requests/{id}/decision</c> と直接発行 <c>POST /api/ui/administration/invitations/direct</c>（全体管理者だけ。用途限定セッションは403）。
/// PR③＝緊急失効 <c>POST /api/ui/administration/invitations/{id}/revoke</c>（全体管理者だけ。新規登録だけを拒否し、既存ユーザーは失効させない）。
/// <c>POST /api/ui/invitations</c> は登録しない（405のまま）。
/// 入力検査（400）はセッション・権限の確認（401／403）の後。応答へ入力値（理由・コメント・目的）と招待リンクのトークンを出さない。
/// </summary>
public static class InvitationWriteEndpoints
{
    public const int BodyLimit = 4 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "送信できませんでした。時間をおいて再度お試しください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。開き直して最新の内容を確認してください。";
    const string NotAdmin = "招待の判断・発行ができるのは全体管理者だけです。";
    const string NotFound = "招待依頼が見つかりません。";
    const string IssueFailed = "処理できませんでした。時間をおいて再度お試しください。";
    const string RequestDecided = "この依頼はすでに判断されています。開き直して最新の内容を確認してください。";
    const string RequestInvalid = "この依頼の人数または日数が範囲外のため許可できません。";
    const string RequesterInactive = "依頼者が停止中またはメール未確認のため許可できません。";
    const string InvitationNotFound = "招待が見つかりません。";
    const string AlreadyRevoked = "この招待はすでに失効しています。開き直して最新の内容を確認してください。";
    const string PendingExists ="確認待ちの依頼があります。判断されるまでお待ちください。";

    public static void MapSemInvitationWrites(this WebApplication app)
    {
        app.MapPost("/api/ui/invitations/requests", async (HttpContext c, InvitationRequestService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Submit(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/administration/invitations/requests/{id}/decision", async (HttpContext c, string id, InvitationIssueService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Issue(c, service, antiforgery, settings, "invitation-decision:", static o => o.InvitationDecisionUserPermitLimit, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/administration/invitations/direct", async (HttpContext c, InvitationIssueService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Issue(c, service, antiforgery, settings, "invitation-direct:", static o => o.InvitationDirectUserPermitLimit, null); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/administration/invitations/{id}/revoke", async (HttpContext c, string id, InvitationRevokeService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Revoke(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    // ---- PR③：緊急失効。順序：クエリ → 境界 → セッション → 流量 → 権限（DB）→ 入力 → 書込み。応答は {id, state, revokedAt} だけ（理由・トークンを出さない）。
    static async Task Revoke(HttpContext c, string id, InvitationRevokeService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("invitation-revoke:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.InvitationRevokeUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var auth = await service.AuthorizeAsync(session, c.RequestAborted);
            if (auth == EventAdminStatus.Unauthorized) { await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
            if (auth == EventAdminStatus.Forbidden) { await Error(c, StatusCodes.Status403Forbidden, NotAdmin); return; }
            if (auth != EventAdminStatus.Ok) { await Error(c, StatusCodes.Status500InternalServerError, IssueFailed); return; }
            InvitationRevokeResult r;
            try { r = await service.RevokeAsync(session, InvitationRevokeRules.Parse(InvitationIssueRules.ParseId(id), document.RootElement), c.RequestAborted); }
            catch (InvitationRequestInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            switch (r.Status)
            {
                case EventAdminStatus.Ok:
                    await c.Response.WriteAsJsonAsync(new { id = r.Invitation!.Id, state = r.Invitation.State, revokedAt = r.Invitation.RevokedAt }, c.RequestAborted);
                    break;
                case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); break;
                case EventAdminStatus.Invalid: await Error(c, StatusCodes.Status404NotFound, InvitationNotFound); break;
                case EventAdminStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = r.Code == "operationId" ? OperationConflict : AlreadyRevoked, code = r.Code }, c.RequestAborted);
                    break;
                default: await Error(c, StatusCodes.Status500InternalServerError, IssueFailed); break;
            }
        }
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

    // 判断（requestId あり）と直接発行（null）の共通処理。順序：クエリ → 境界（CSRF・Origin・本文）→ セッション → 流量 → 権限（DB）→ 入力 → 書込み。
    static async Task Issue(HttpContext c, InvitationIssueService service, IAntiforgery antiforgery, AuthenticationSettings settings, string limiterKey, Func<EventAdminOptions, int> limit, string? requestId)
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
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter(limiterKey + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), limit(o), o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限を確認する（非管理者へ項目の検査結果を返さない）。書込みでは同じトランザクション内で再確認する。
            var auth = await service.AuthorizeAsync(session, c.RequestAborted);
            if (auth == EventAdminStatus.Unauthorized) { await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
            if (auth == EventAdminStatus.Forbidden) { await Error(c, StatusCodes.Status403Forbidden, NotAdmin); return; }
            if (auth != EventAdminStatus.Ok) { await Error(c, StatusCodes.Status500InternalServerError, IssueFailed); return; }
            InvitationIssueResult r;
            try
            {
                if (requestId is not null)
                    r = await service.DecideAsync(session, InvitationIssueRules.ParseDecision(InvitationIssueRules.ParseId(requestId), document.RootElement), c.RequestAborted);
                else
                    r = await service.IssueDirectAsync(session, InvitationIssueRules.ParseDirect(document.RootElement), c.RequestAborted);
            }
            catch (InvitationRequestInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            switch (r.Status)
            {
                case EventAdminStatus.Ok when requestId is not null:
                    await c.Response.WriteAsJsonAsync(new
                    {
                        request = new { id = r.Request!.Id, status = r.Request.Status, decidedAt = r.Request.DecidedAt },
                        invitation = r.Invitation is null ? null : new { id = r.Invitation.Id, limit = r.Invitation.Limit, expiresAt = r.Invitation.ExpiresAt }
                    }, c.RequestAborted);
                    break;
                case EventAdminStatus.Ok:
                    await c.Response.WriteAsJsonAsync(new
                    {
                        invitation = new { id = r.Invitation!.Id, limit = r.Invitation.Limit, uses = r.Invitation.Uses, createdAt = r.Invitation.CreatedAt, expiresAt = r.Invitation.ExpiresAt }
                    }, c.RequestAborted);
                    break;
                case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); break;
                case EventAdminStatus.Invalid: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
                case EventAdminStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new
                    {
                        error = r.Code switch { "operationId" => OperationConflict, "requestInvalid" => RequestInvalid, "requesterInactive" => RequesterInactive, _ => RequestDecided },
                        code = r.Code
                    }, c.RequestAborted);
                    break;
                default: await Error(c, StatusCodes.Status500InternalServerError, IssueFailed); break;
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
