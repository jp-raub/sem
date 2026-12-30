using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 要確認通知の設問API。実認証モード（<c>MapSemMessages</c>）だけに登録され、demoには存在しない。応答は no-store。入力値（設問・回答）は応答・ログへ含めない。
/// <c>GET /api/ui/notice-question-sets</c>（見られるセット）、<c>POST /api/ui/notice-question-sets</c>（作成・更新。<c>id</c> が null なら新規）、<c>POST /api/ui/notice-question-sets/{id}/delete</c>、
/// <c>POST /api/ui/messages/{id}/answers</c>（受け手の回答。本人宛の設問つき通知だけ）、<c>GET /api/ui/events/{eventId}/notifications/manual/{operationId}/answers</c>（送信者と全体管理者だけが見る回答の一覧）。
/// 設問セットの作成・閲覧は通知作成者（全体管理者またはいずれかのイベントの担当管理者）だけ。回答は本人宛のメッセージだけ（他人のID・不存在は同じ404）。
/// </summary>
public static class NoticeQuestionEndpoints
{
    public const int BodyLimit = 64 * 1024;
    public const string Policy = "sem-message-read";
    const string Unauthenticated = "ログインしてください。", Forbidden = "通知を作れる管理者だけが使えます。", NotFound = "見つかりません。", Throttled = "時間をおいてお試しください。", Failed = "処理できませんでした。時間をおいて再度お試しください。";

    public static void MapSemNoticeQuestions(this WebApplication app)
    {
        app.MapGet("/api/ui/notice-question-sets", async (HttpContext c, NoticeQuestionService service) => await Run(c, async () =>
        {
            var session = await Begin(c, "notice-sets-read:"); if (session is null) return;
            await Reply(c, await service.ListSetsAsync(session, c.RequestAborted), r => new { sets = r.Sets!.Select(SetJson) });
        })).RequireRateLimiting(Policy);
        app.MapPost("/api/ui/notice-question-sets", async (HttpContext c, NoticeQuestionService service, IAntiforgery af, AuthenticationSettings st) => await Run(c, async () =>
        {
            var body = await Body(c, af, st, "notice-sets-write:"); if (body is null) return;
            NoticeQuestionSetInput input;
            try { input = NoticeQuestionRules.ParseSet(body.Value.Doc.RootElement); } catch (NoticeQuestionInputException e) { await Invalid(c, e.Code); return; }
            await Reply(c, await service.SaveSetAsync(body.Value.Session, input, c.RequestAborted), r => new { set = SetJson(r.Set!) });
        })).RequireRateLimiting(Policy);
        app.MapPost("/api/ui/notice-question-sets/{id}/delete", async (HttpContext c, string id, NoticeQuestionService service, IAntiforgery af, AuthenticationSettings st) => await Run(c, async () =>
        {
            var body = await Body(c, af, st, "notice-sets-write:"); if (body is null) return;
            if (body.Value.Doc.RootElement.ValueKind != JsonValueKind.Object || body.Value.Doc.RootElement.EnumerateObject().Any() || id.Length is < 1 or > 128) { await Invalid(c, "body"); return; }
            await Reply(c, await service.DeleteSetAsync(body.Value.Session, id, c.RequestAborted), _ => new { deleted = true });
        })).RequireRateLimiting(Policy);
        app.MapPost("/api/ui/messages/{id}/answers", async (HttpContext c, string id, NoticeQuestionService service, IAntiforgery af, AuthenticationSettings st) => await Run(c, async () =>
        {
            var body = await Body(c, af, st, "message-answers:"); if (body is null) return;
            if (id.Length is < 1 or > 128) { await JsonPostBoundary.WriteError(c, StatusCodes.Status404NotFound, "メッセージが見つかりません。"); return; }
            NoticeAnswerInput[] answers;
            try { answers = NoticeQuestionRules.ParseAnswers(body.Value.Doc.RootElement); } catch (NoticeQuestionInputException e) { await Invalid(c, e.Code); return; }
            var r = await service.AnswerAsync(body.Value.Session, id, answers, c.RequestAborted);
            if (r.Status == NoticeQuestionStatus.Invalid && r.Code == "required") { c.Response.StatusCode = StatusCodes.Status400BadRequest; await c.Response.WriteAsJsonAsync(new { error = "必須の設問に回答してください（入力した分は保存しました）。", code = "required" }, c.RequestAborted); return; }
            await Reply(c, r, x => new { read = true, unread = x.Unread, confirmedAt = x.ConfirmedAt });
        })).RequireRateLimiting(Policy);
        app.MapGet("/api/ui/events/{eventId}/notifications/manual/{operationId}/answers", async (HttpContext c, string eventId, string operationId, NoticeQuestionService service) => await Run(c, async () =>
        {
            var session = await Begin(c, "notice-answers-read:"); if (session is null) return;
            var r = await service.SheetAsync(session, eventId, operationId, c.RequestAborted);
            switch (r.Status)
            {
                case NoticeQuestionStatus.Ok:
                    await c.Response.WriteAsJsonAsync(new
                    {
                        questions = r.Sheet!.Questions.Select(q => new { id = q.Id, text = q.Text, type = q.Type, required = q.Required }),
                        recipients = r.Sheet.Recipients.Select(x => new { userId = x.UserId, displayName = x.DisplayName, confirmedAt = x.ConfirmedAt, answers = x.Answers }),
                        confirmedCount = r.Sheet.ConfirmedCount
                    }, c.RequestAborted);
                    break;
                case NoticeQuestionStatus.Unauthorized: await JsonPostBoundary.WriteError(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case NoticeQuestionStatus.NotFound: await JsonPostBoundary.WriteError(c, StatusCodes.Status404NotFound, NotFound); break;
                default: await JsonPostBoundary.WriteError(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        })).RequireRateLimiting(Policy);
    }

    static object SetJson(NoticeQuestionSetView s) => new { id = s.Id, name = s.Name, shared = s.Shared, mine = s.Mine, canEdit = s.CanEdit, questions = s.Questions.Select(q => new { id = q.Id, text = q.Text, type = q.Type, required = q.Required }) };

    static async Task Run(HttpContext c, Func<Task> body)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        try { await body(); }
        catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
    }

    static async Task<AccountPasskeySession?> Begin(HttpContext c, string key)
    {
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return null;
        var o = c.RequestServices.GetRequiredService<IOptions<MessageReadEditOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter(key + session.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window))
        { await JsonPostBoundary.WriteError(c, StatusCodes.Status429TooManyRequests, Throttled); return null; }
        return session;
    }

    static async Task<(JsonDocument Doc, AccountPasskeySession Session)?> Body(HttpContext c, IAntiforgery af, AuthenticationSettings st, string key)
    {
        JsonDocument? doc;
        try { doc = await JsonPostBoundary.ReadAsync(c, st, af, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput); return null; }
        if (doc is null) return null;
        var session = await Begin(c, key);
        if (session is null) { doc.Dispose(); return null; }
        return (doc, session);
    }

    static async Task Invalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    static async Task Reply(HttpContext c, NoticeAnswerResult r, Func<NoticeAnswerResult, object> ok)
    {
        switch (r.Status)
        {
            case NoticeQuestionStatus.Ok: await c.Response.WriteAsJsonAsync(ok(r), c.RequestAborted); break;
            case NoticeQuestionStatus.Unauthorized: await JsonPostBoundary.WriteError(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
            case NoticeQuestionStatus.Forbidden: await JsonPostBoundary.WriteError(c, StatusCodes.Status403Forbidden, Forbidden); break;
            case NoticeQuestionStatus.NotFound: await JsonPostBoundary.WriteError(c, StatusCodes.Status404NotFound, NotFound); break;
            case NoticeQuestionStatus.Invalid: await Invalid(c, r.Code ?? "body"); break;
            default: await JsonPostBoundary.WriteError(c, StatusCodes.Status500InternalServerError, Failed); break;
        }
    }
}
