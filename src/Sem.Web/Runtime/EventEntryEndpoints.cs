using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>演奏登録（WP15 PR①）の調整値（暫定値）。IP別は固定窓のレート制限、ユーザー別は認証後に数える。</summary>
public sealed class EventEntryOptions
{
    public int IpPermitLimit { get; set; } = 120;
    public int RegisterUserPermitLimit { get; set; } = 20;
    public int SpectateUserPermitLimit { get; set; } = 20;
    public int AnswersUserPermitLimit { get; set; } = 20;
    public int CommentUserPermitLimit { get; set; } = 20;
    public int CommentDeleteUserPermitLimit { get; set; } = 30;
    public int OwnCommentDeleteUserPermitLimit { get; set; } = 30;
    public int SelfReleaseUserPermitLimit { get; set; } = 20;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 通常セッションの本人による演奏登録API（WP15 PR①）。実認証モード（<c>MapSemEventDetail</c> 経由）だけに登録され、demoには存在しない。
/// 対象イベントはURLのIDで、不明・Hidden非管理者は区別せず同じ本文の404。入力検査（400）より先に権限を確認する。
/// 応答には名前・メールを含めない（行別の結果と集計値だけ）。エラーは固定語のcodeだけで、入力値・例外本文・SQLは返さずログにも出さない。
/// </summary>
public static partial class EventEntryEndpoints
{
    public const string Policy = "sem-event-entry";
    public const int BodyLimit = 320 * 1024; // 回答（最大50件×2000文字＝約300KB）とコメントを同じ要求で受けるため（PR①は16KiB）
    public const int CommentBodyLimit = 32 * 1024; // コメントのみ（最大2000文字＋項目。日本語・\u表記でも収まる）
    public const int CommentDeleteBodyLimit = 4 * 1024; // コメント削除（GUID2つだけ）
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントが見つかりません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "登録できませんでした。時間をおいて再度お試しください。";
    const string Unprocessable = "保存済みデータを表示できません。管理者へ確認してください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。イベントを開き直して確認してください。";
    const string PhaseChanged = "受付中のフェーズが変わりました。最新の内容を読み込み直して確認してください。";
    const string PhaseClosed = "現在は演奏の登録を受け付けていません。";
    const string PickLimit = "このフェーズで選べる曲数を超えます。選択を減らしてください。";
    const string Compatibility = "同じ曲で選べるのは、1つのパート、または声1つと楽器1つまでです。";
    const string SlotUnavailable = "選んだパートのうち、他の人が登録済み、または手続き中のものがあります。最新の内容を読み込み直して選び直してください。";
    const string LockExpired = "パートの確保の期限（5分）が過ぎました。もう一度パートを選んで申し込んでください。";
    const string CommentClosed = "コメントの受付期間を過ぎています。コメントを外して登録してください。";
    const string CommentDeleteExpired = "投稿から10分を過ぎたため、ご自身では削除できません。削除が必要な場合は、イベントの管理者へ依頼してください。";
    const string Capacity = "参加人数の上限に達しているため登録できません。";
    const string SpectatePhaseClosed = "現在は観覧の申込みを受け付けていません。";
    const string Performer = "演奏者として登録済みのため、観覧には申し込めません。";
    const string AlreadySpectator = "既に観覧を申し込んでいます。";
    const string Waiting = "既に観覧のキャンセル待ちに並んでいます。";
    const string WaitlistClosed = "参加人数の上限に達しており、キャンセル待ちの受付期限も過ぎているため申し込めません。";
    const string SelfReleaseFailed = "取り消しできませんでした。時間をおいて再度お試しください。";
    const string SelfReleasePhaseClosed = "現在は登録の取り消しを受け付けていません。";
    const string SelfAssignmentChanged = "登録の状況が変わっています。最新の内容を読み込み直して確認してください。";
    const string SelfReleaseDisabled = "このイベントでは、登録後のキャンセルは運営へご相談ください。";
    const string AnswersPhaseClosed = "現在は設問回答を更新できません。";
    const string NotParticipant = "演奏者または観覧者として参加している場合だけ、設問回答を更新できます。";

    public static IServiceCollection AddSemEventEntry(this IServiceCollection services)
    {
        services.AddOptions<EventEntryOptions>();
        services.AddScoped<EventEntryService>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var limits = c.RequestServices.GetRequiredService<IOptions<EventEntryOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|event-entry",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.IpPermitLimit, Window = limits.Window, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemEventEntry(this WebApplication app)
    {
        // サービスはリクエスト内で解決する（登録を持たないホストでも起動時の束縛を要求しない）。
        app.MapPost("/api/ui/events/{id}/registration", async (HttpContext c, string id) =>
        {
            try { await Register(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        // 観覧申込み（WP16 PR①）。境界・流量（IP別は登録と同じ政策）・権限の確認順は演奏登録と同じ。
        app.MapPost("/api/ui/events/{id}/spectator", async (HttpContext c, string id) =>
        {
            try { await Spectate(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        // 回答だけの更新（WP17 PR①）。境界・流量（IP別は登録と同じ政策）・権限の確認順は演奏登録と同じ。
        app.MapPost("/api/ui/events/{id}/answers", async (HttpContext c, string id) =>
        {
            try { await UpdateAnswers(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        // コメントのみの投稿（WP17 PR③）。境界・流量（IP別は登録と同じ政策）・権限の確認順は演奏登録と同じ。本文上限だけ小さい。
        app.MapPost("/api/ui/events/{id}/comments", async (HttpContext c, string id) =>
        {
            try { await PostComment(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        // 管理者によるコメント削除（WP17 PR⑤）。境界・流量・確認順は同じ。権限は全体管理者または担当管理者だけ（非担当・不明は同じ404）。
        app.MapPost("/api/ui/events/{id}/comment-deletions", async (HttpContext c, string id) =>
        {
            try { await DeleteComment(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        // 本人によるコメント削除（WP17 PR⑦）。境界・流量（IP別は登録と同じ政策）・確認順は同じ。権限は演奏登録・コメント投稿と同じ閲覧権限で、消せるのは本人のコメントだけ。
        app.MapPost("/api/ui/events/{id}/my-comment-deletions", async (HttpContext c, string id) =>
        {
            try { await DeleteOwnComment(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        // パート参加の仮申し込み（5分のロック）と手放し。境界・流量・確認順は演奏登録と同じ。
        app.MapPost("/api/ui/events/{id}/entry-locks", async (HttpContext c, string id) =>
        {
            try { await LockSlots(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        app.MapPost("/api/ui/events/{id}/entry-lock-release", async (HttpContext c, string id) =>
        {
            try { await ReleaseLocks(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        // 観覧のキャンセル待ちの取り下げ。本文は {}。本人の行だけを消す冪等な操作。
        app.MapPost("/api/ui/events/{id}/my-waitlist-cancel", async (HttpContext c, string id) =>
        {
            try { await CancelWaitlist(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        // 本人による登録の取り消し。境界・流量（IP別は登録と同じ政策）・権限の確認順は演奏登録と同じ。対象は常に操作者本人の登録だけ。
        app.MapPost("/api/ui/events/{id}/my-releases", async (HttpContext c, string id) =>
        {
            try { await SelfRelease(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        // 申請の一覧（担当管理者は確認待ちすべて、一般の参加者は本人の分だけ）・取り下げ（本人）・判断（担当管理者・全体管理者）。いずれも本文は `{}`（判断だけ approve）。
        app.MapGet("/api/ui/events/{id}/my-release-requests", async (HttpContext c, string id) =>
        {
            try { await SelfReleaseRequestList(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        app.MapPost("/api/ui/events/{id}/my-release-requests/{requestId}/cancel", async (HttpContext c, string id, string requestId) =>
        {
            try { await SelfReleaseRequestAction(c, id, requestId, "cancel"); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        app.MapPost("/api/ui/events/{id}/my-release-requests/{requestId}/decision", async (HttpContext c, string id, string requestId) =>
        {
            try { await SelfReleaseRequestAction(c, id, requestId, "decision"); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        AddPartExceptionRoutes(app); // 兼務の例外の申請・取り下げ・判断・一覧
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task<bool> Reject(HttpContext c, EventEntryStatus status, string failed = Failed)
    {
        switch (status)
        {
            case EventEntryStatus.Ok: return false;
            case EventEntryStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventEntryStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            case EventEntryStatus.Unprocessable: await Error(c, StatusCodes.Status422UnprocessableEntity, Unprocessable); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, failed); return true;
        }
    }

    sealed record Entry(JsonDocument Document, AccountPasskeySession Session);

    // 演奏登録・観覧申込みで共通の前段：no-store・クエリ拒否・境界（Origin／CSRF／本文）→通常セッション→ユーザー別の流量→権限・対象の確認（入力検査より先。不明・Hidden非管理者は同じ404）。
    // 応答を書いて終えたときは null。呼び出し側は返された文書を破棄する。
    static async Task<Entry?> Begin(HttpContext c, string id, string limiterKey, Func<EventEntryOptions, int> limit, int bodyLimit = BodyLimit, bool requireManage = false)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return null; }
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        var antiforgery = c.RequestServices.GetRequiredService<IAntiforgery>();
        var settings = c.RequestServices.GetRequiredService<AuthenticationSettings>();
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, bodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException)
        {
            await WriteInvalid(c, "body");
            return null;
        }
        if (document is null) return null;
        var session = await ProfileEditEndpoints.Session(c);
        var o = c.RequestServices.GetRequiredService<IOptions<EventEntryOptions>>().Value;
        if (session is null) { document.Dispose(); return null; }
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter(limiterKey + session.UserId,
                c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), limit(o), o.Window)) { document.Dispose(); await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return null; }
        if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted, requireManage))) { document.Dispose(); return null; }
        return new Entry(document, session);
    }

    static async Task Register(HttpContext c, string id)
    {
        var entry = await Begin(c, id, "event-entry-register:", o => o.RegisterUserPermitLimit);
        if (entry is null) return;
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        var session = entry.Session;
        using (entry.Document)
        {
            var document = entry.Document;
            EventEntryInput input;
            try { input = EventEntryRules.Parse(document.RootElement); }
            catch (EventEntryInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; } // 変換できない文字列（孤立サロゲート等）
            var r = await service.RegisterAsync(session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventEntryStatus.Ok:
                    // 回答・コメントを送った要求にだけ、その結果の項目を足す（無い要求の応答はPR①のまま）。
                    var body = new Dictionary<string, object>
                    {
                        ["operationId"] = input.OperationId,
                        ["results"] = r.Results!.Select(x => new { slotId = x.SlotId, status = x.Status }).ToArray(),
                        ["registered"] = r.Results!.Count(x => x.Status == "registered"),
                        ["ownPhaseSongs"] = r.OwnPhaseSongs,
                        ["maxPicks"] = r.MaxPicks,
                        ["spectatorConverted"] = r.SpectatorConverted
                    };
                    if (input.Answers is not null) body["answersSaved"] = r.AnswersSaved;
                    if (input.Comment is not null) body["commentPosted"] = r.CommentPosted;
                    await c.Response.WriteAsJsonAsync(body, c.RequestAborted);
                    break;
                case EventEntryStatus.Conflict: await WriteConflict(c, r); break;
                case EventEntryStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    static async Task Spectate(HttpContext c, string id)
    {
        var entry = await Begin(c, id, "event-entry-spectate:", o => o.SpectateUserPermitLimit);
        if (entry is null) return;
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        using (entry.Document)
        {
            EventSpectateInput input;
            try { input = EventEntryRules.ParseSpectate(entry.Document.RootElement); }
            catch (EventEntryInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.SpectateAsync(entry.Session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventEntryStatus.Ok:
                    // 名前・ID・本文は返さない（件数と投稿の有無だけ）。
                    await c.Response.WriteAsJsonAsync(new { operationId = input.OperationId, status = r.Waitlisted ? "waitlisted" : "registered", answersSaved = r.AnswersSaved, commentPosted = r.CommentPosted }, c.RequestAborted);
                    break;
                case EventEntryStatus.Conflict: await WriteConflict(c, r, SpectatePhaseClosed); break;
                case EventEntryStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    static async Task UpdateAnswers(HttpContext c, string id)
    {
        var entry = await Begin(c, id, "event-entry-answers:", o => o.AnswersUserPermitLimit);
        if (entry is null) return;
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        using (entry.Document)
        {
            EventAnswersInput input;
            try { input = EventEntryRules.ParseAnswersOnly(entry.Document.RootElement); }
            catch (EventEntryInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.AnswersOnlyAsync(entry.Session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventEntryStatus.Ok:
                    // 名前・ID・本文は返さない（件数と投稿の有無だけ）。
                    await c.Response.WriteAsJsonAsync(new { operationId = input.OperationId, status = "updated", answersSaved = r.AnswersSaved, commentPosted = r.CommentPosted }, c.RequestAborted);
                    break;
                case EventEntryStatus.Conflict: await WriteConflict(c, r, AnswersPhaseClosed); break;
                case EventEntryStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    static async Task PostComment(HttpContext c, string id)
    {
        var entry = await Begin(c, id, "event-entry-comment:", o => o.CommentUserPermitLimit, CommentBodyLimit);
        if (entry is null) return;
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        using (entry.Document)
        {
            EventCommentInput input;
            try { input = EventEntryRules.ParseCommentOnly(entry.Document.RootElement); }
            catch (EventEntryInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.CommentOnlyAsync(entry.Session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventEntryStatus.Ok:
                    // 名前・本文・IDは返さない。
                    await c.Response.WriteAsJsonAsync(new { operationId = input.OperationId, status = "posted" }, c.RequestAborted);
                    break;
                case EventEntryStatus.Conflict: await WriteConflict(c, r); break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    static async Task DeleteComment(HttpContext c, string id)
    {
        var entry = await Begin(c, id, "event-entry-comment-delete:", o => o.CommentDeleteUserPermitLimit, CommentDeleteBodyLimit, requireManage: true);
        if (entry is null) return;
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        using (entry.Document)
        {
            EventCommentDeleteInput input;
            try { input = EventEntryRules.ParseCommentDelete(entry.Document.RootElement); }
            catch (EventEntryInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.DeleteCommentAsync(entry.Session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventEntryStatus.Ok:
                    // 名前・本文・IDは返さない。削除対象が既に無いときは already。
                    await c.Response.WriteAsJsonAsync(new { operationId = input.OperationId, status = r.CommentDeleted ? "deleted" : "already" }, c.RequestAborted);
                    break;
                case EventEntryStatus.Conflict: await WriteConflict(c, r); break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    static async Task DeleteOwnComment(HttpContext c, string id)
    {
        var entry = await Begin(c, id, "event-entry-my-comment-delete:", o => o.OwnCommentDeleteUserPermitLimit, CommentDeleteBodyLimit);
        if (entry is null) return;
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        using (entry.Document)
        {
            EventCommentDeleteInput input;
            try { input = EventEntryRules.ParseCommentDelete(entry.Document.RootElement); }
            catch (EventEntryInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.DeleteOwnCommentAsync(entry.Session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventEntryStatus.Ok:
                    // 名前・本文・IDは返さない。対象が既に無い・本人のものでないときは already（区別しない）。
                    await c.Response.WriteAsJsonAsync(new { operationId = input.OperationId, status = r.CommentDeleted ? "deleted" : "already" }, c.RequestAborted);
                    break;
                case EventEntryStatus.Conflict: await WriteConflict(c, r); break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    static async Task LockSlots(HttpContext c, string id)
    {
        var entry = await Begin(c, id, "event-entry-lock:", o => o.RegisterUserPermitLimit, CommentBodyLimit);
        if (entry is null) return;
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        using (entry.Document)
        {
            (string PhaseId, string[] SlotIds) input;
            try { input = EventEntryRules.ParseLock(entry.Document.RootElement); }
            catch (EventEntryInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.LockAsync(entry.Session, id, input.PhaseId, input.SlotIds, c.RequestAborted);
            switch (r.Status)
            {
                case EventEntryStatus.Ok:
                    await c.Response.WriteAsJsonAsync(new { slotIds = input.SlotIds, expiresAt = r.LockExpiresAt, serverNow = r.ServerNow, minutes = EventEntryLocks.Minutes }, c.RequestAborted);
                    break;
                case EventEntryStatus.Conflict: await WriteConflict(c, r); break;
                case EventEntryStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    static async Task ReleaseLocks(HttpContext c, string id)
    {
        var entry = await Begin(c, id, "event-entry-lock-release:", o => o.RegisterUserPermitLimit, CommentBodyLimit);
        if (entry is null) return;
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        using (entry.Document)
        {
            if (entry.Document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object || entry.Document.RootElement.EnumerateObject().Any()) { await WriteInvalid(c, "body"); return; }
            var r = await service.ReleaseLocksAsync(entry.Session, id, c.RequestAborted);
            if (r.Status == EventEntryStatus.Ok) await c.Response.WriteAsJsonAsync(new { status = r.Code }, c.RequestAborted);
            else await Reject(c, r.Status, Failed);
        }
    }

    static async Task CancelWaitlist(HttpContext c, string id)
    {
        var entry = await Begin(c, id, "event-entry-wait-cancel:", o => o.SelfReleaseUserPermitLimit, CommentBodyLimit);
        if (entry is null) return;
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        using (entry.Document)
        {
            if (entry.Document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object || entry.Document.RootElement.EnumerateObject().Any()) { await WriteInvalid(c, "body"); return; }
            var r = await service.CancelWaitlistAsync(entry.Session, id, c.RequestAborted);
            if (r.Status == EventEntryStatus.Ok) await c.Response.WriteAsJsonAsync(new { status = r.Code }, c.RequestAborted);
            else await Reject(c, r.Status, SelfReleaseFailed);
        }
    }

    static async Task SelfRelease(HttpContext c, string id)
    {
        var entry = await Begin(c, id, "event-entry-my-release:", o => o.SelfReleaseUserPermitLimit, CommentBodyLimit);
        if (entry is null) return;
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        using (entry.Document)
        {
            EventSelfReleaseInput input;
            try { input = EventEntryRules.ParseSelfRelease(entry.Document.RootElement); }
            catch (EventEntryInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.SelfReleaseAsync(entry.Session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventEntryStatus.Ok:
                    // 申請の結果（申請Id・対象・状態だけ。理由・名前は返さない）。登録は変わらない。
                    await c.Response.WriteAsJsonAsync(new { operationId = input.OperationId, requests = r.SelfRequests!.Select(x => RequestJson(x, false)) }, c.RequestAborted);
                    break;
                case EventEntryStatus.Conflict:
                    if (r.Code == "selfReleaseDisabled") { c.Response.StatusCode = StatusCodes.Status409Conflict; await c.Response.WriteAsJsonAsync(new { error = SelfReleaseDisabled, code = r.Code }, c.RequestAborted); }
                    else if (r.Code == "requestPending") { c.Response.StatusCode = StatusCodes.Status409Conflict; await c.Response.WriteAsJsonAsync(new { error = "この登録は、既に取り消しを申請しています。", code = r.Code }, c.RequestAborted); }
                    else if (r.Code == "assignmentChanged") { c.Response.StatusCode = StatusCodes.Status409Conflict; await c.Response.WriteAsJsonAsync(new { error = SelfAssignmentChanged, code = r.Code, slotIds = r.SlotIds }, c.RequestAborted); }
                    else await WriteConflict(c, r, SelfReleasePhaseClosed);
                    break;
                default: await Reject(c, r.Status, SelfReleaseFailed); break;
            }
        }
    }

    static async Task WriteConflict(HttpContext c, EventEntryResult r, string phaseClosed = PhaseClosed)
    {
        c.Response.StatusCode = StatusCodes.Status409Conflict;
        switch (r.Code)
        {
            case "operationId": await c.Response.WriteAsJsonAsync(new { error = OperationConflict, code = r.Code }, c.RequestAborted); break;
            case "phaseChanged": await c.Response.WriteAsJsonAsync(new { error = PhaseChanged, code = r.Code, currentPhaseId = r.CurrentPhaseId }, c.RequestAborted); break;
            case "phaseClosed": await c.Response.WriteAsJsonAsync(new { error = phaseClosed, code = r.Code }, c.RequestAborted); break;
            case "pickLimit": await c.Response.WriteAsJsonAsync(new { error = PickLimit, code = r.Code, maxPicks = r.MaxPicks, currentSongs = r.CurrentSongs, requestedSongs = r.RequestedSongs }, c.RequestAborted); break;
            case "slotUnavailable": await c.Response.WriteAsJsonAsync(new { error = SlotUnavailable, code = r.Code, results = r.Results!.Select(x => new { slotId = x.SlotId, status = x.Status }).ToArray() }, c.RequestAborted); break;
            case "lockExpired": await c.Response.WriteAsJsonAsync(new { error = LockExpired, code = r.Code }, c.RequestAborted); break;
            case "commentClosed": await c.Response.WriteAsJsonAsync(new { error = CommentClosed, code = r.Code }, c.RequestAborted); break;
            case "commentDeleteExpired": await c.Response.WriteAsJsonAsync(new { error = CommentDeleteExpired, code = r.Code }, c.RequestAborted); break;
            case "compatibility": await c.Response.WriteAsJsonAsync(new { error = Compatibility, code = r.Code, songIds = r.SongIds }, c.RequestAborted); break;
            case "performer": await c.Response.WriteAsJsonAsync(new { error = Performer, code = r.Code }, c.RequestAborted); break;
            case "notParticipant": await c.Response.WriteAsJsonAsync(new { error = NotParticipant, code = r.Code }, c.RequestAborted); break;
            case "already": await c.Response.WriteAsJsonAsync(new { error = AlreadySpectator, code = r.Code }, c.RequestAborted); break;
            case "waiting": await c.Response.WriteAsJsonAsync(new { error = Waiting, code = r.Code }, c.RequestAborted); break;
            case "waitlistClosed": await c.Response.WriteAsJsonAsync(new { error = WaitlistClosed, code = r.Code }, c.RequestAborted); break;
            default: await c.Response.WriteAsJsonAsync(new { error = Capacity, code = "capacity" }, c.RequestAborted); break;
        }
    }

    /// <summary>項目別の固定コードだけを返す。入力値・例外本文は含めない。</summary>
    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    static object RequestJson(SelfReleaseRequestView x, bool manage) => x.ToJson(manage);

    // 申請の一覧・取り下げ・判断。本文は list・cancel が空のオブジェクト、decision が {approve: 真偽} だけ。
    static async Task SelfReleaseRequestAction(HttpContext c, string id, string? requestId, string action)
    {
        var entry = await Begin(c, id, "event-entry-my-release-request:", o => o.SelfReleaseUserPermitLimit, action == "decision" ? 2560 : 256, requireManage: action == "decision");
        if (entry is null) return;
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        using (entry.Document)
        {
            var root = entry.Document.RootElement;
            bool approve = false; string? decisionReason = null;
            if (root.ValueKind != JsonValueKind.Object) { await WriteInvalid(c, "body"); return; }
            var props = root.EnumerateObject().ToArray();
            if (action == "decision")
            {
                // 本文は {approve} または {approve, reason}（reason は承認・否認の理由。任意・500字まで）。
                var ap = props.Where(p => p.Name == "approve").ToArray(); var rs = props.Where(p => p.Name == "reason").ToArray();
                if (props.Length is not (1 or 2) || ap.Length != 1 || rs.Length != props.Length - 1 || ap[0].Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                    || rs.Length == 1 && (rs[0].Value.ValueKind != JsonValueKind.String || !AccountDeletionEndpoints.ReasonText(rs[0].Value.GetString() ?? "", out decisionReason))) { await WriteInvalid(c, "body"); return; }
                approve = ap[0].Value.ValueKind == JsonValueKind.True;
            }
            else if (props.Length != 0) { await WriteInvalid(c, "body"); return; }
            if (requestId is not null && (requestId.Length is 0 or > 64 || !requestId.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is ':' or '-' or '_'))) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            var manage = action != "cancel";
            var r = action switch
            {
                                "cancel" => await service.CancelSelfReleaseRequestAsync(entry.Session, id, requestId!, c.RequestAborted),
                _ => await service.DecideSelfReleaseAsync(entry.Session, id, requestId!, approve, c.RequestAborted, decisionReason)
            };
            switch (r.Status)
            {
                case EventEntryStatus.Ok:
                    if (action == "cancel") await c.Response.WriteAsJsonAsync(new { status = "Cancelled" }, c.RequestAborted);
                    else await c.Response.WriteAsJsonAsync(new { status = r.SelfRequests![0].Status, results = r.ReleaseItems?.Select(x => x.Kind == "slot" ? (object)new { kind = x.Kind, slotId = x.SlotId, status = x.Status } : new { kind = x.Kind, status = x.Status }) ?? [] }, c.RequestAborted);
                    break;
                case EventEntryStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = r.Code == "notPending" ? "この申請は既に判断または取り下げられています。" : r.Code == "selfDecision" ? "自分自身の申請は、承認も却下もできません。ほかの管理者に判断を依頼してください。" : SelfAssignmentChanged, code = r.Code, slotIds = r.SlotIds }, c.RequestAborted);
                    break;
                default: await Reject(c, r.Status, SelfReleaseFailed); break;
            }
        }
    }
    // 申請の一覧（読み取りだけなのでGET。担当管理者は確認待ちすべて、一般の参加者は本人の分だけ）。
    static async Task SelfReleaseRequestList(HttpContext c, string id)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventEntryOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-entry-my-release-request-list:" + session.UserId,
                c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.SelfReleaseUserPermitLimit, o.Window)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted, false))) return;
        var r = await service.ListSelfReleaseRequestsAsync(session, id, c.RequestAborted);
        if (r.Status != EventEntryStatus.Ok) { await Reject(c, r.Status, SelfReleaseFailed); return; }
        // 管理権限があるかは、理由が含まれるかで分かる（一般の参加者の分は理由・名前なし）。
        await c.Response.WriteAsJsonAsync(new { requests = r.SelfRequests!.Select(x => RequestJson(x, x.Reason is not null)) }, c.RequestAborted);
    }
}
