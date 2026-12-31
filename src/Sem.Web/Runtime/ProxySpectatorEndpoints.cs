using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 管理者による代理の観覧申込みAPI（QNT44=B）。<c>POST /api/ui/events/{id}/proxy/spectators</c>。実認証モードだけ。権限は全体管理者または当該イベントの担当管理者（非担当・不明は同じ404）。
/// 応答は固定キー（操作番号・対象者ID・キャンセル待ちか）で、名前・メール・理由を含まない。解除は既存の管理者による解除（<c>POST .../releases</c> の観覧申込みの削除）。
/// </summary>
public static class ProxySpectatorEndpoints
{
    const string Unauthenticated = "ログインしてください。", NotFound = "イベントがないか、代理登録の権限がありません。", Throttled = "時間をおいてお試しください。",
        Failed = "申し込めませんでした。時間をおいて再度お試しください。", Unprocessable = "保存済みデータを表示できません。管理者へ確認してください。",
        OperationConflict = "この操作番号は別の内容で使用済みです。イベントを開き直して確認してください。", PhaseChanged = "受付中のフェーズが変わりました。読み込み直してください。",
        PhaseClosed = "現在は代理登録を受け付けていません。", Performer = "演奏者として登録済みのため、観覧は申し込めません。", Already = "すでに観覧を申し込んでいます。",
        Waiting = "すでにキャンセル待ちに並んでいます。", Capacity = "参加人数の上限に達しているため申し込めません。", WaitlistClosed = "キャンセル待ちの受付期間ではありません。";

    public static void MapSemProxySpectator(this WebApplication app)
    {
        app.MapPost("/api/ui/events/{id}/proxy/spectators", async (HttpContext c, string id, EventEntryService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Spectate(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);
    static Task Invalid(HttpContext c, string code) => ProxySubjectEndpoints.WriteInvalid(c, code, code == "subjectId" ? ProxySubjectEndpoints.SubjectInvalid : JsonPostBoundary.InvalidInput);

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

    static async Task Spectate(HttpContext c, string id, EventEntryService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        if (await ProxySubjectEndpoints.Begin(c, antiforgery, settings) is not var (document, session)) return;
        using (document)
        {
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!ProxySubjectEndpoints.UserAllowed(c, session, "proxy-spectate", o.ProxyRegisterUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted, requireManage: true))) return;
            ProxySpectateInput input;
            try { input = ProxySpectateRules.Parse(document.RootElement); }
            catch (EventEntryInputException e) { await Invalid(c, e.Code); return; }
            catch (InvalidOperationException) { await Invalid(c, "body"); return; }
            var r = await service.ProxySpectateAsync(session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventEntryStatus.Ok:
                    await c.Response.WriteAsJsonAsync(new { operationId = input.OperationId, subjectId = input.SubjectId, waitlisted = r.Waitlisted }, c.RequestAborted);
                    break;
                case EventEntryStatus.Invalid: await Invalid(c, r.Code ?? "body"); break;
                case EventEntryStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(r.Code switch
                    {
                        "operationId" => new { error = OperationConflict, code = r.Code, currentPhaseId = (string?)null },
                        "phaseChanged" => new { error = PhaseChanged, code = r.Code, currentPhaseId = r.CurrentPhaseId },
                        "phaseClosed" => new { error = PhaseClosed, code = r.Code, currentPhaseId = (string?)null },
                        "performer" => new { error = Performer, code = r.Code, currentPhaseId = (string?)null },
                        "already" => new { error = Already, code = r.Code, currentPhaseId = (string?)null },
                        "waiting" => new { error = Waiting, code = r.Code, currentPhaseId = (string?)null },
                        "waitlistClosed" => new { error = WaitlistClosed, code = r.Code, currentPhaseId = (string?)null },
                        _ => new { error = Capacity, code = "capacity", currentPhaseId = (string?)null }
                    }, c.RequestAborted);
                    break;
                default: await Reject(c, r.Status); break;
            }
        }
    }
}
