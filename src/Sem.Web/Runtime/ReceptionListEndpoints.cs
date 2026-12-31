using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>受付一覧API（管理者の読取）の調整値（暫定値）。IP別とユーザー別の読取流量。</summary>
public sealed class ReceptionListOptions
{
    public int IpPermitLimit { get; set; } = 120;
    public int UserPermitLimit { get; set; } = 60;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 管理者向けの受付一覧・履歴API（WP19 PR⑤。<c>GET /api/ui/events/{id}/receptions</c>）。実認証モード（<c>MapSemEventDetail</c> 経由）だけに登録され、demoには存在しない。画面（ProductUI）は含めない。
/// 全体管理者または担当管理者だけ。非担当・不明は区別せず同じ本文の404。応答はno-store。トークン・ハッシュ・メールは返さない。エラーは固定文だけで、例外・SQLは返さずログにも出さない。
/// </summary>
public static class ReceptionListEndpoints
{
    public const string Policy = "sem-reception-list";
    public const string Route = "/api/ui/events/{id}/receptions";
    public const string LogPolicy = "sem-reception-log";
    public const string LogRoute = "/api/ui/events/{id}/reception-log";
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、受付を確認する権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "受付の一覧を読み込めませんでした。時間をおいて再度お試しください。";

    public static IServiceCollection AddSemReceptionList(this IServiceCollection services)
    {
        services.AddOptions<ReceptionListOptions>();
        services.AddScoped<ReceptionListReader>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var l = c.RequestServices.GetRequiredService<IOptions<ReceptionListOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|reception-list", _ => new FixedWindowRateLimiterOptions { PermitLimit = l.IpPermitLimit, Window = l.Window, QueueLimit = 0 });
        }));
        services.AddRateLimiter(o => o.AddPolicy(LogPolicy, c =>
        {
            var l = c.RequestServices.GetRequiredService<IOptions<ReceptionListOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|reception-log", _ => new FixedWindowRateLimiterOptions { PermitLimit = l.IpPermitLimit, Window = l.Window, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemReceptionList(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, string id) =>
        {
            try { await List(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        app.MapGet(LogRoute, async (HttpContext c, string id) =>
        {
            try { await Log(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(LogPolicy);
    }

    // 履歴の続き。クエリは kind（reads|history）と cursor（一覧が返した readsNext／historyNext）だけ。
    static async Task Log(HttpContext c, string id)
    {
        c.Response.Headers.CacheControl = "no-store";
        var session = await ProfileEditEndpoints.Session(c); // 未ログインは、クエリの検査より先に401
        if (session is null) return;
        var q = c.Request.Query;
        if (q.Keys.Any(k => k is not ("kind" or "cursor")) || q["kind"].Count != 1 || q["cursor"].Count > 1)
        { await Error(c, StatusCodes.Status400BadRequest, "指定できないクエリです。"); return; }
        var kind = q["kind"].ToString();
        string? cursor = q["cursor"].Count == 1 ? q["cursor"].ToString() : null;
        if (kind is not (ReceptionListReader.KindReads or ReceptionListReader.KindHistory) || !ReceptionListReader.CursorValid(cursor))
        { await Error(c, StatusCodes.Status400BadRequest, "指定できないクエリです。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var o = c.RequestServices.GetRequiredService<IOptions<ReceptionListOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("reception-log:" + session.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window))
        { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await c.RequestServices.GetRequiredService<ReceptionListReader>().ReadLogAsync(session, id, kind, cursor, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        var p = r.Page!;
        if (kind == ReceptionListReader.KindReads)
            await c.Response.WriteAsJsonAsync(new { reads = p.Reads.Select(x => new { at = x.At, displayName = x.DisplayName, actorDisplayName = x.ActorDisplayName }), next = p.Next }, c.RequestAborted);
        else
            await c.Response.WriteAsJsonAsync(new { history = p.History.Select(x => new { receptionId = x.ReceptionId, userId = x.UserId, at = x.At, actorDisplayName = x.ActorDisplayName, method = x.Method, cancelledAt = x.CancelledAt, cancelledByDisplayName = x.CancelledByDisplayName }), next = p.Next }, c.RequestAborted);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task<bool> Reject(HttpContext c, ReceptionListStatus status)
    {
        switch (status)
        {
            case ReceptionListStatus.Ok: return false;
            case ReceptionListStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case ReceptionListStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static async Task List(HttpContext c, string id)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<ReceptionListOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("reception-list:" + session.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window))
        { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await c.RequestServices.GetRequiredService<ReceptionListReader>().ReadAsync(session, id, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        var v = r.View!;
        await c.Response.WriteAsJsonAsync(new
        {
            participants = v.Participants.Select(p => new
            {
                userId = p.UserId, displayName = p.DisplayName, reading = p.Reading, entry = p.Entry,
                reception = new { state = p.Reception.State, version = p.Reception.Version, receptionId = p.Reception.ReceptionId, at = p.Reception.At, actorDisplayName = p.Reception.ActorDisplayName, method = p.Reception.Method, note = p.Reception.Note },
                lastRead = p.LastRead is null ? null : new { at = p.LastRead.At, actorDisplayName = p.LastRead.ActorDisplayName }
            }),
            reads = v.Reads.Select(x => new { at = x.At, displayName = x.DisplayName, actorDisplayName = x.ActorDisplayName }),
            history = v.History.Select(x => new { receptionId = x.ReceptionId, userId = x.UserId, at = x.At, actorDisplayName = x.ActorDisplayName, method = x.Method, cancelledAt = x.CancelledAt, cancelledByDisplayName = x.CancelledByDisplayName }),
            readsNext = v.ReadsNext, historyNext = v.HistoryNext
        }, c.RequestAborted);
    }
}
