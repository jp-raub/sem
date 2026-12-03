using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Web.Core;
namespace Sem.Web.Runtime;

/// <summary>当日進行API（読取）の調整値（暫定値）。ユーザー別60回/分、IP別600回/分（会場の共有回線を考慮）。</summary>
public sealed class ProgressReadOptions
{
    public int IpPermitLimit { get; set; } = 600;
    public int UserPermitLimit { get; set; } = 60;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 当日進行の読取API（WP20 PR①。<c>GET /api/ui/events/{id}/progress</c>）。実認証モード（<c>MapSemEventDetail</c> 経由）だけに登録され、demoには存在しない。画面（ProductUI）は含めない。
/// 見えるイベントの通常セッション本人だけ。管理者（全体・担当）には管理者投影、それ以外には参加者投影（管理者キーを含めない）。不明・見えないイベントは区別せず同じ本文の404。応答はno-store。
/// 操作期間（開催日0:00〜翌日終わり、JST）の外は eventDay:false だけを返す。エラーは固定文だけで、例外・SQLは返さずログにも出さない。何も書かない。
/// </summary>
public static class ProgressEndpoints
{
    public const string Policy = "sem-progress-read";
    public const string Route = "/api/ui/events/{id}/progress";
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、進行を確認できません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Invalid = "保存済みのタイムテーブルから進行を計算できません。管理者へ確認してください。";
    const string Failed = "進行を読み込めませんでした。時間をおいて再度お試しください。";

    public static IServiceCollection AddSemProgress(this IServiceCollection services)
    {
        services.AddOptions<ProgressReadOptions>();
        services.AddScoped<ProgressReader>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var l = c.RequestServices.GetRequiredService<IOptions<ProgressReadOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|progress-read", _ => new FixedWindowRateLimiterOptions { PermitLimit = l.IpPermitLimit, Window = l.Window, QueueLimit = 0 });
        }));
        services.AddSemProgressRecord(); // 記録（WP20 PR②）
        services.AddSemProgressEstimate(); // 当日見積（WP20 PR③）
        return services.AddSemProgressShortening(); // 短縮案の承認（WP20 PR④）
    }

    public static void MapSemProgress(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, string id) =>
        {
            try { await Read(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        app.MapSemProgressRecord(); // 管理者の記録（WP20 PR②）
        app.MapSemProgressEstimate(); // 管理者の当日見積（WP20 PR③）
        app.MapSemProgressShortening(); // 管理者の短縮案の承認（WP20 PR④）
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task Read(HttpContext c, string id)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<ProgressReadOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("progress-read:" + session.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window))
        { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await c.RequestServices.GetRequiredService<ProgressReader>().ReadAsync(session, id.Length is < 1 or > 128 ? "" : id, c.RequestAborted);
        switch (r.Status)
        {
            case ProgressStatus.Ok: break;
            case ProgressStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return;
            case ProgressStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return;
            case ProgressStatus.Invalid: await Error(c, StatusCodes.Status422UnprocessableEntity, Invalid); return;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return;
        }
        var v = r.View!;
        var view = v.Manager ? "manager" : "participant";
        if (v.Body is not { } b) { await c.Response.WriteAsJsonAsync(new { view, serverNow = v.ServerNow, eventDay = false }, c.RequestAborted); return; }
        var common = new Dictionary<string, object?>
        {
            ["view"] = view, ["serverNow"] = v.ServerNow, ["eventDay"] = true, ["started"] = b.Started, ["version"] = b.Version,
            ["health"] = new { deltaMs = b.DeltaMilliseconds, behind = b.Behind },
            ["current"] = b.Current is null ? null : new { partId = b.Current.PartId, kind = b.Current.Kind, title = b.Current.Title, phase = b.Current.Phase, target = b.Current.Target, targetKind = b.Current.TargetKind },
            ["next"] = b.Next is null ? null : new { partId = b.Next.PartId, kind = b.Next.Kind, title = b.Next.Title, prepStart = b.Next.PrepStart, start = b.Next.Start, end = b.Next.End },
            ["mine"] = b.Mine.Select(x => new { partId = x.PartId, title = x.Title, prepStart = x.PrepStart, start = x.Start })
        };
        if (b.Manager is { } m)
        {
            common["rows"] = m.Rows.Select(x => new
            {
                partId = x.PartId, kind = x.Kind, title = x.Title, artist = x.Artist, icon = x.Icon, status = x.Status, prepSeconds = x.PrepSeconds, lengthSeconds = x.LengthSeconds, prepInput = x.PrepInput,
                points = x.Points.Select(p => new { point = p.Point, original = p.Original, latest = p.Latest, actual = p.Actual }),
                shorten = x.Shorten is null ? null : new { allow = x.Shorten.Allow, minSeconds = x.Shorten.MinSeconds }, estimable = x.Estimable
            });
            common["nextAction"] = m.NextAction is null ? null : new { partId = m.NextAction.PartId, point = m.NextAction.Point, label = m.NextAction.Label,
                also = m.NextAction.AlsoPartId is null ? null : new { partId = m.NextAction.AlsoPartId, point = m.NextAction.AlsoPoint } };
            common["canRecord"] = m.CanRecord;
            common["target"] = m.Target;
            common["proposal"] = new
            {
                token = m.Proposal.Token, target = m.Proposal.Target is { } t ? ProgressCalculator.Format(t) : null, delaySeconds = m.Proposal.DelaySeconds, absorbedSeconds = m.Proposal.AbsorbedSeconds, remainingSeconds = m.Proposal.RemainingSeconds,
                cuts = m.Proposal.Cuts.Select(x => new { partId = x.PartId, title = x.Title, field = x.Field, beforeSeconds = x.BeforeSeconds, afterSeconds = x.AfterSeconds })
            };
        }
        await c.Response.WriteAsJsonAsync(common, c.RequestAborted);
    }
}
