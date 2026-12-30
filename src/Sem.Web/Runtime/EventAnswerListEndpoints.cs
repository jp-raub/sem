using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// イベント設問の回答一覧（管理者のみ）の閲覧API（GET のみ・本文／クエリ不可・no-store）。実認証モード（<c>MapSemEventOverview</c> 経由）だけに登録され、demoには存在しない。
/// 非担当・不明は区別せず同じ本文の404。応答は固定キー集合（<c>questions[].{text,type,disabled,answers[].{displayName,userId,value,at},truncated}</c> と <c>truncated</c>）で、メール・認証情報を含まない（userIdは管理者の参加者表が本人の回答を引くためだけに返す）。
/// 閲覧は <c>Audits</c> に残す（<see cref="EventAnswerListService"/>）。監査の書込みに失敗したら回答を返さず、入力・回答をechoしない。
/// </summary>
public static class EventAnswerListEndpoints
{
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、回答一覧を閲覧する権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "回答一覧を読み込めませんでした。時間をおいて再度お試しください。";

    public static void MapSemEventAnswerList(this WebApplication app) =>
        app.MapGet("/api/ui/events/{id}/questions/answers", async (HttpContext c, string id, EventAnswerListService service) =>
        {
            try { await Read(c, id, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);

    static async Task Read(HttpContext c, string id, EventAnswerListService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-answers-view:" + session.UserId,
                c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.AnswerListUserPermitLimit, o.Window))
        { await JsonPostBoundary.WriteError(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.ReadAsync(session, id, c.RequestAborted);
        switch (r.Status)
        {
            case EventQuestionStatus.Ok:
                await c.Response.WriteAsJsonAsync(new
                {
                    questions = r.State!.Questions.Select(q => new
                    {
                        text = q.Text, type = q.Type, disabled = q.Disabled,
                        answers = q.Answers.Select(a => new { displayName = a.DisplayName, userId = a.UserId, value = a.Value, at = a.At }),
                        truncated = q.Truncated
                    }),
                    truncated = r.State.Truncated
                }, c.RequestAborted);
                break;
            case EventQuestionStatus.Unauthorized: await JsonPostBoundary.WriteError(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
            case EventQuestionStatus.NotFound: await JsonPostBoundary.WriteError(c, StatusCodes.Status404NotFound, NotFound); break;
            default: await JsonPostBoundary.WriteError(c, StatusCodes.Status500InternalServerError, Failed); break;
        }
    }
}
