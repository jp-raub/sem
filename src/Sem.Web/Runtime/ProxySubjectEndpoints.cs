using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 管理者による代理登録の対象者の検索・現状読取API（代理登録の設計書 6.3 PR②。読み取りのみ）。実認証モード（<c>MapSemEventOverview</c> 経由）だけに登録され、demoには存在しない。
/// 対象イベントはURLのIDで、非担当・不明は区別せず同じ本文の404。入力検査（400）より先に権限を確認する。対象者IDはURL・クエリへ入れず本文へ置く。
/// 応答は固定キー集合で、メール・認証情報を含まない。入力値・例外本文・SQLは返さずログにも出さない。
/// </summary>
public static class ProxySubjectEndpoints
{
    public const int BodyLimit = 32 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、代理登録の権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "読み込めませんでした。時間をおいて再度お試しください。";
    const string Unprocessable = "保存済みデータを表示できません。管理者へ確認してください。";
    internal const string SubjectInvalid = "対象の参加者を選び直してください。";

    public static void MapSemProxySubject(this WebApplication app)
    {
        app.MapPost("/api/ui/events/{id}/proxy/subjects/search", async (HttpContext c, string id, ProxySubjectService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Search(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/events/{id}/proxy/subjects/list", async (HttpContext c, string id, ProxySubjectService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await List(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/events/{id}/proxy/subject", async (HttpContext c, string id, ProxySubjectService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Read(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task<bool> Reject(HttpContext c, ProxySubjectStatus status)
    {
        switch (status)
        {
            case ProxySubjectStatus.Ok: return false;
            case ProxySubjectStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case ProxySubjectStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            case ProxySubjectStatus.Unprocessable: await Error(c, StatusCodes.Status422UnprocessableEntity, Unprocessable); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    internal static bool UserAllowed(HttpContext c, AccountPasskeySession s, string kind, int limit)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter(kind + ":" + s.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), limit, o.Window);
    }

    /// <summary>POSTの共通前処理：no-store・クエリ拒否・境界（CSRF・Origin・本文上限）・通常セッション。応答済みなら null。</summary>
    internal static async Task<(JsonDocument Document, AccountPasskeySession Session)?> Begin(HttpContext c, IAntiforgery antiforgery, AuthenticationSettings settings, int bodyLimit = BodyLimit)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return null; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, bodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException)
        {
            await WriteInvalid(c, "body", JsonPostBoundary.InvalidInput);
            return null;
        }
        if (document is null) return null;
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) { document.Dispose(); return null; }
        return (document, session);
    }

    static async Task Search(HttpContext c, string id, ProxySubjectService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        if (await Begin(c, antiforgery, settings) is not var (document, session)) return;
        using (document)
        {
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!UserAllowed(c, session, "proxy-subject-search", o.ProxySearchUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
            string query;
            try { query = ProxySubjectRules.ParseQuery(document.RootElement); }
            catch (ProxySubjectInputException e) { await WriteInvalid(c, e.Code, JsonPostBoundary.InvalidInput); return; }
            var r = await service.SearchAsync(session, id, query, c.RequestAborted);
            if (await Reject(c, r.Status)) return;
            await c.Response.WriteAsJsonAsync(new { candidates = r.Candidates!.Select(x => new { userId = x.UserId, displayName = x.DisplayName, participation = x.Participation }) }, c.RequestAborted);
        }
    }

    static async Task List(HttpContext c, string id, ProxySubjectService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        if (await Begin(c, antiforgery, settings) is not var (document, session)) return;
        using (document)
        {
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!UserAllowed(c, session, "proxy-subject-search", o.ProxySearchUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
            int offset;
            try { offset = ProxySubjectRules.ParseOffset(document.RootElement); }
            catch (ProxySubjectInputException e) { await WriteInvalid(c, e.Code, JsonPostBoundary.InvalidInput); return; }
            var r = await service.ListAsync(session, id, offset, c.RequestAborted);
            if (await Reject(c, r.Status)) return;
            await c.Response.WriteAsJsonAsync(new { candidates = r.Candidates!.Select(x => new { userId = x.UserId, displayName = x.DisplayName, participation = x.Participation }), hasMore = r.HasMore }, c.RequestAborted);
        }
    }

    static async Task Read(HttpContext c, string id, ProxySubjectService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        if (await Begin(c, antiforgery, settings) is not var (document, session)) return;
        using (document)
        {
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!UserAllowed(c, session, "proxy-subject-read", o.ProxySubjectUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
            string subjectId;
            try { subjectId = ProxySubjectRules.ParseSubject(document.RootElement); }
            catch (ProxySubjectInputException e) { await WriteInvalid(c, e.Code, e.Code == "subjectId" ? SubjectInvalid : JsonPostBoundary.InvalidInput); return; }
            var r = await service.ReadAsync(session, id, subjectId, c.RequestAborted);
            if (r.Status == ProxySubjectStatus.Invalid) { await WriteInvalid(c, "subjectId", SubjectInvalid); return; }
            if (await Reject(c, r.Status)) return;
            var s = r.State!;
            await c.Response.WriteAsJsonAsync(new
            {
                userId = s.UserId, displayName = s.DisplayName, selfState = s.SelfState, phaseId = s.PhaseId, ownPhaseSongs = s.OwnPhaseSongs, maxPicks = s.MaxPicks,
                slots = s.Slots.Select(x => new { slotId = x.SlotId, songId = x.SongId, partName = x.PartName }),
                questions = s.Questions.Select(q => new { id = q.Id, text = q.Text, type = q.Type, required = q.Required, value = q.Value, updatedAt = q.UpdatedAt })
            }, c.RequestAborted);
        }
    }

    /// <summary>項目別の固定コードだけを返す。入力値・例外本文は含めない。</summary>
    internal static async Task WriteInvalid(HttpContext c, string code, string message)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = message, code }, c.RequestAborted);
    }
}
