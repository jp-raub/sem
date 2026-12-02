using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 担当管理者（または全体管理者）によるイベントの担当管理者の割当API（WP14 PR①）。実認証モード（<c>MapSemEventOverview</c> 経由）だけに登録され、demoには存在しない。
/// 対象イベントはURLのIDで、非担当・不明は区別せず同じ本文の404。入力検査（400）より先に権限を確認するため、権限の無い利用者へ項目の検査結果は返さない。
/// メールアドレスは応答にも監査にも出さない（候補は <c>userId</c> と表示名だけ）。
/// </summary>
public static class EventAdminAssignEndpoints
{
    public const int BodyLimit = 8 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、担当管理者を管理する権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string VersionConflict = "担当管理者は他の操作で更新されています。最新の内容を読み込み直して確認してください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。担当管理者の内容を確認してから開き直してください。";

    public static void MapSemEventAdminAssign(this WebApplication app)
    {
        app.MapGet("/api/ui/events/{id}/admins/editor", async (HttpContext c, string id, EventAdminAssignService service) =>
        {
            try { await Editor(c, id, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost("/api/ui/events/{id}/admins", async (HttpContext c, string id, EventAdminAssignService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/events/{id}/admins/candidates", async (HttpContext c, string id, EventAdminAssignService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Candidates(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    /// <summary>権限・状態の判定結果を応答へ変換する。true なら応答済み。</summary>
    static async Task<bool> Reject(HttpContext c, EventAdminAssignStatus status)
    {
        switch (status)
        {
            case EventAdminAssignStatus.Ok: return false;
            case EventAdminAssignStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventAdminAssignStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static object Dto(EventAdminAssignState s, string selfId) => new
    {
        adminVersion = s.AdminVersion,
        canManage = s.CanManage,
        admins = s.Admins.Select(a => new { userId = a.UserId, displayName = a.DisplayName, self = a.UserId == selfId })
    };

    static bool UserAllowed(HttpContext c, AccountPasskeySession s, string kind, int limit)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter(kind + ":" + s.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), limit, o.Window);
    }

    static async Task Editor(HttpContext c, string id, EventAdminAssignService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await service.ReadAsync(session, id, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(Dto(r.State!, session.UserId), c.RequestAborted);
    }

    /// <summary>POSTの共通前処理：クエリ拒否・境界（CSRF・Origin・本文上限）・通常セッション。応答済みなら null。</summary>
    static async Task<(JsonDocument Document, AccountPasskeySession Session)?> Begin(HttpContext c, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return null; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException)
        {
            await WriteInvalid(c, "body");
            return null;
        }
        if (document is null) return null;
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) { document.Dispose(); return null; }
        return (document, session);
    }

    static async Task Save(HttpContext c, string id, EventAdminAssignService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        if (await Begin(c, antiforgery, settings) is not var (document, session)) return;
        using (document)
        {
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!UserAllowed(c, session, "event-admin-assign", o.AdminAssignUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
            EventAdminAssignInput input;
            try { input = EventAdminAssignRules.Parse(document.RootElement); }
            catch (EventAdminAssignInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; } // 変換できない文字列（孤立サロゲート等）
            var r = await service.SaveAsync(session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminAssignStatus.Ok: await c.Response.WriteAsJsonAsync(Dto(r.State!, session.UserId), c.RequestAborted); break;
                case EventAdminAssignStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(r.Code == "operationId"
                        ? new { error = OperationConflict, code = (string?)r.Code, currentVersion = (string?)null }
                        : new { error = VersionConflict, code = (string?)r.Code, currentVersion = r.CurrentVersion }, c.RequestAborted);
                    break;
                case EventAdminAssignStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    static async Task Candidates(HttpContext c, string id, EventAdminAssignService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        if (await Begin(c, antiforgery, settings) is not var (document, session)) return;
        using (document)
        {
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!UserAllowed(c, session, "event-admin-candidates", o.AdminCandidateUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
            string query;
            try { query = EventAdminAssignRules.ParseQuery(document.RootElement); }
            catch (EventAdminAssignInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.CandidatesAsync(session, id, query, c.RequestAborted);
            if (await Reject(c, r.Status)) return;
            await c.Response.WriteAsJsonAsync(new { candidates = r.Candidates!.Select(x => new { userId = x.UserId, displayName = x.DisplayName }) }, c.RequestAborted);
        }
    }

    /// <summary>項目別の固定コードだけを返す。入力値・例外本文は含めない。</summary>
    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }
}
