using System.Text.Json;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 兼務の例外の申請のAPI（実認証モードだけ）。境界・流量（IP別は登録と同じ政策）・権限の確認順は演奏登録と同じ（<see cref="Begin"/>）。
/// <c>POST …/part-exception-requests</c>（本人の申請 <c>{operationId, phaseId, slotId, reason}</c>）・<c>GET</c>（一覧）・<c>POST …/{requestId}/cancel</c>（取り下げ <c>{}</c>）・<c>POST …/{requestId}/decision</c>（管理者の判断 <c>{approve[, reason]}</c>）。
/// </summary>
public static partial class EventEntryEndpoints
{
    const string PartExceptionRoute = "/api/ui/events/{id}/part-exception-requests", PartExceptionFailed = "申請を処理できませんでした。時間をおいて再度お試しください。";

    static void AddPartExceptionRoutes(WebApplication app)
    {
        app.MapPost(PartExceptionRoute, (HttpContext c, string id) => Guarded(c, () => PartExceptionPost(c, id, null, "request"))).RequireRateLimiting(Policy);
        app.MapPost(PartExceptionRoute + "/{requestId}/cancel", (HttpContext c, string id, string requestId) => Guarded(c, () => PartExceptionPost(c, id, requestId, "cancel"))).RequireRateLimiting(Policy);
        app.MapPost(PartExceptionRoute + "/{requestId}/decision", (HttpContext c, string id, string requestId) => Guarded(c, () => PartExceptionPost(c, id, requestId, "decision"))).RequireRateLimiting(Policy);
        app.MapGet(PartExceptionRoute, (HttpContext c, string id) => Guarded(c, () => PartExceptionList(c, id))).RequireRateLimiting(Policy);
    }

    static async Task Guarded(HttpContext c, Func<Task> work)
    {
        try { await work(); }
        catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
    }

    static async Task PartExceptionPost(HttpContext c, string id, string? requestId, string action)
    {
        var entry = await Begin(c, id, "event-entry-part-exception:", o => o.SelfReleaseUserPermitLimit, action == "cancel" ? 256 : CommentBodyLimit, requireManage: action == "decision");
        if (entry is null) return;
        using (entry.Document)
        {
            var service = c.RequestServices.GetRequiredService<EventEntryService>();
            if (requestId is not null && (requestId.Length is 0 or > 64 || !requestId.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-'))) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            EventEntryResult r;
            try
            {
                var root = entry.Document.RootElement;
                switch (action)
                {
                    case "request": r = await service.RequestPartExceptionAsync(entry.Session, id, EventEntryRules.ParsePartException(root), c.RequestAborted); break;
                    case "cancel":
                        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any()) throw new EventEntryInputException("body");
                        r = await service.CancelPartExceptionAsync(entry.Session, id, requestId!, c.RequestAborted); break;
                    default:
                        var (approve, reason) = EventEntryRules.ParseDecision(root);
                        r = await service.DecidePartExceptionAsync(entry.Session, id, requestId!, approve, reason, c.RequestAborted); break;
                }
            }
            catch (EventEntryInputException e) { await WriteInvalid(c, e.Code); return; }
            switch (r.Status)
            {
                case EventEntryStatus.Ok:
                    var x = r.PartExceptions?.Single();
                    await c.Response.WriteAsJsonAsync(new { id = x?.Id ?? requestId, status = x?.Status ?? "Cancelled" }, c.RequestAborted);
                    break;
                case EventEntryStatus.Conflict: await PartExceptionConflict(c, r, action == "decision"); break;
                default: await Reject(c, r.Status, PartExceptionFailed); break;
            }
        }
    }

    static async Task PartExceptionConflict(HttpContext c, EventEntryResult r, bool deciding)
    {
        var message = r.Code switch
        {
            "requestPending" => "このパートは、既に申請しています。",
            "notNeeded" => "このパートは申請しなくても登録できます。通常の申し込みから登録してください。",
            "notPending" => "この申請は既に判断または取り下げられています。",
            "selfDecision" => "自分自身の申請は、承認も却下もできません。ほかの管理者に判断を依頼してください。",
            "applicantUnavailable" => "申請した人のアカウントが利用できない状態のため、承認できません。却下はできます。",
            "notifyUnavailable" => "申請した人へ通知できない状態のため、承認できません。何も登録していません。",
            "slotUnavailable" when deciding => "このパートは、ほかの人が登録済みか手続き中、または削除されているため承認できません。申請は確認待ちのままです。",
            "slotUnavailable" => "このパートは、ほかの人が登録済みか手続き中、または削除されているため申請できません。",
            "pickLimit" when deciding => $"申請した人の登録できる曲数の上限（{r.MaxPicks}曲）を超えるため承認できません。申請は確認待ちのままです。",
            "phaseClosed" when deciding => "現在のフェーズでは参加登録を受け付けていないため承認できません。申請は確認待ちのままです。",
            "capacity" when deciding => "イベントの参加人数の上限に達しているため承認できません。申請は確認待ちのままです。",
            _ => null
        };
        if (message is null) { await WriteConflict(c, r, "現在は申請を受け付けていません。"); return; }
        c.Response.StatusCode = StatusCodes.Status409Conflict;
        await c.Response.WriteAsJsonAsync(new { error = message, code = r.Code }, c.RequestAborted);
    }

    static async Task PartExceptionList(HttpContext c, string id)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventEntryOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-entry-part-exception-list:" + session.UserId,
                c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.SelfReleaseUserPermitLimit, o.Window)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await c.RequestServices.GetRequiredService<EventEntryService>().ListPartExceptionsAsync(session, id, c.RequestAborted);
        if (await Reject(c, r.Status, PartExceptionFailed)) return;
        await c.Response.WriteAsJsonAsync(new { requests = r.PartExceptions }, c.RequestAborted);
    }
}
