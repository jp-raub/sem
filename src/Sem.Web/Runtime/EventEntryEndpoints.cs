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
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 通常セッションの本人による演奏登録API（WP15 PR①）。実認証モード（<c>MapSemEventDetail</c> 経由）だけに登録され、demoには存在しない。
/// 対象イベントはURLのIDで、不明・Hidden非管理者は区別せず同じ本文の404。入力検査（400）より先に権限を確認する。
/// 応答には名前・メールを含めない（行別の結果と集計値だけ）。エラーは固定語のcodeだけで、入力値・例外本文・SQLは返さずログにも出さない。
/// </summary>
public static class EventEntryEndpoints
{
    public const string Policy = "sem-event-entry";
    public const int BodyLimit = 320 * 1024; // 回答（最大50件×2000文字＝約300KB）とコメントを同じ要求で受けるため（PR①は16KiB）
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
    const string CommentClosed = "コメントの受付期間を過ぎています。コメントを外して登録してください。";
    const string Capacity = "参加人数の上限に達しているため登録できません。";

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

    static async Task Register(HttpContext c, string id)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        var service = c.RequestServices.GetRequiredService<EventEntryService>();
        var antiforgery = c.RequestServices.GetRequiredService<IAntiforgery>();
        var settings = c.RequestServices.GetRequiredService<AuthenticationSettings>();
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
            var o = c.RequestServices.GetRequiredService<IOptions<EventEntryOptions>>().Value;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-entry-register:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.RegisterUserPermitLimit, o.Window)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限と対象を確認する（不明・Hidden非管理者は同じ404）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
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

    static async Task WriteConflict(HttpContext c, EventEntryResult r)
    {
        c.Response.StatusCode = StatusCodes.Status409Conflict;
        switch (r.Code)
        {
            case "operationId": await c.Response.WriteAsJsonAsync(new { error = OperationConflict, code = r.Code }, c.RequestAborted); break;
            case "phaseChanged": await c.Response.WriteAsJsonAsync(new { error = PhaseChanged, code = r.Code, currentPhaseId = r.CurrentPhaseId }, c.RequestAborted); break;
            case "phaseClosed": await c.Response.WriteAsJsonAsync(new { error = PhaseClosed, code = r.Code }, c.RequestAborted); break;
            case "pickLimit": await c.Response.WriteAsJsonAsync(new { error = PickLimit, code = r.Code, maxPicks = r.MaxPicks, currentSongs = r.CurrentSongs, requestedSongs = r.RequestedSongs }, c.RequestAborted); break;
            case "commentClosed": await c.Response.WriteAsJsonAsync(new { error = CommentClosed, code = r.Code }, c.RequestAborted); break;
            case "compatibility": await c.Response.WriteAsJsonAsync(new { error = Compatibility, code = r.Code, songIds = r.SongIds }, c.RequestAborted); break;
            default: await c.Response.WriteAsJsonAsync(new { error = Capacity, code = "capacity" }, c.RequestAborted); break;
        }
    }

    /// <summary>項目別の固定コードだけを返す。入力値・例外本文は含めない。</summary>
    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }
}
