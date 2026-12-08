using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 管理者による代理の回答更新API（代理登録の設計書 6.3 PR④）。<c>POST /api/ui/events/{id}/proxy/answers</c>。実認証モード（<c>MapSemEventOverview</c> 経由）だけに登録され、demoには存在しない。
/// 権限は全体管理者または当該イベントの担当管理者で、非担当・不明は区別せず同じ本文の404（入力検査（400）より先）。対象者IDはURL・クエリへ入れず本文へ置く。
/// 設問ごとの <c>expectedAt</c> が1つでも現在と違えば409 <c>answerChanged</c>（該当設問ID）で何も保存しない。値が変わったときは本人へのメール通知を必ず同じトランザクションで積み
/// （省略する引数・経路は無い）、積めなければ409 <c>notifyUnavailable</c> で何も保存しない。応答は固定キー集合で、メール・表示名・理由・回答の値を含まない。入力値・例外本文・SQLは返さずログにも出さない。
/// </summary>
public static class ProxyAnswersEndpoints
{
    /// <summary>本文上限。回答（最大50件×2000文字）と expectedAt を受けるため、本人の回答更新（<see cref="EventEntryEndpoints.BodyLimit"/>）と同じ。</summary>
    public const int BodyLimit = EventEntryEndpoints.BodyLimit;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、代理登録の権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "更新できませんでした。時間をおいて再度お試しください。";
    const string Unprocessable = "保存済みデータを表示できません。管理者へ確認してください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。イベントを開き直して確認してください。";
    const string PhaseChanged = "受付中のフェーズが変わりました。読み込み直してください。";
    const string PhaseClosed = "現在は回答の代理更新を受け付けていません。";
    const string AnswerChanged = "本人または別の管理者が先に回答を更新しています。";
    const string NotParticipant = "参加登録のない参加者の回答は更新できません。先にパートを登録してください。";
    const string NotifyUnavailable = "本人へ通知できないため、変更しませんでした。";

    public static void MapSemProxyAnswers(this WebApplication app)
    {
        app.MapPost("/api/ui/events/{id}/proxy/answers", async (HttpContext c, string id, EventEntryService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Update(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task<bool> Reject(HttpContext c, EventEntryStatus status)
    {
        switch (status)
        {
            case EventEntryStatus.Ok: return false;
            case EventEntryStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventEntryStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            case EventEntryStatus.Unprocessable: await Error(c, StatusCodes.Status422UnprocessableEntity, Unprocessable); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static Task Invalid(HttpContext c, string code) =>
        ProxySubjectEndpoints.WriteInvalid(c, code, code == "subjectId" ? ProxySubjectEndpoints.SubjectInvalid : JsonPostBoundary.InvalidInput);

    static async Task Update(HttpContext c, string id, EventEntryService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        if (await ProxySubjectEndpoints.Begin(c, antiforgery, settings, BodyLimit) is not var (document, session)) return;
        using (document)
        {
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!ProxySubjectEndpoints.UserAllowed(c, session, "proxy-answers", o.ProxyAnswersUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted, requireManage: true))) return;
            ProxyAnswersInput input;
            try { input = EventEntryRules.ParseProxyAnswers(document.RootElement); }
            catch (EventEntryInputException e) { await Invalid(c, e.Code); return; }
            catch (InvalidOperationException) { await Invalid(c, "body"); return; } // 変換できない文字列（孤立サロゲート等）
            var r = await service.ProxyAnswersAsync(session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventEntryStatus.Ok:
                    // 名前・メール・理由・回答の値は返さない（変わった件数だけ）。
                    await c.Response.WriteAsJsonAsync(new { operationId = input.OperationId, subjectId = input.SubjectId, status = "updated", changed = r.AnswersChanged }, c.RequestAborted);
                    break;
                case EventEntryStatus.Invalid: await Invalid(c, r.Code ?? "body"); break;
                case EventEntryStatus.Conflict: await WriteConflict(c, r); break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    static async Task WriteConflict(HttpContext c, EventEntryResult r)
    {
        c.Response.StatusCode = StatusCodes.Status409Conflict;
        switch (r.Code)
        {
            case "operationId": await c.Response.WriteAsJsonAsync(new { error = OperationConflict, code = r.Code }, c.RequestAborted); break;
            case "phaseChanged": await c.Response.WriteAsJsonAsync(new { error = PhaseChanged, code = r.Code, currentPhaseId = r.CurrentPhaseId }, c.RequestAborted); break;
            case "phaseClosed": await c.Response.WriteAsJsonAsync(new { error = PhaseClosed, code = r.Code }, c.RequestAborted); break;
            case "answerChanged": await c.Response.WriteAsJsonAsync(new { error = AnswerChanged, code = r.Code, questionIds = r.QuestionIds }, c.RequestAborted); break;
            case "notParticipant": await c.Response.WriteAsJsonAsync(new { error = NotParticipant, code = r.Code }, c.RequestAborted); break;
            case "notifyUnavailable": await c.Response.WriteAsJsonAsync(new { error = NotifyUnavailable, code = r.Code }, c.RequestAborted); break;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
        }
    }
}
