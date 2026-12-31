using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// メール・Pushの送信失敗の読取API（管理画面「送信の失敗」。読み取りだけ・移行なし）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// <c>GET /api/ui/admin/delivery-failures</c>＝{counts:[{kind,failed,expired}×7], recent:[{at,kind,state,reason}×最大10]}。
/// 全体管理者以外は404（非公開方針。未認証は401、限定セッションは403）。応答へ宛先・利用者・イベント・本文・件名・端末を出さない。reason は固定語。
/// </summary>
public static class DeliveryFailureEndpoints
{
    public const string Route = "/api/ui/admin/delivery-failures";
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "見つかりません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "読み込めませんでした。時間をおいて再度お試しください。";

    public static void MapSemDeliveryFailures(this WebApplication app) =>
        app.MapGet(Route, async (HttpContext c, DeliveryFailureService service) =>
        {
            try { await Read(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);

    static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    /// <summary>
    /// 絞り込み（kind・state・from・to・limit）。from・to は日本時間の日付（yyyy-MM-dd。to はその日を含む）。
    /// 同じ名前の重複・未知の名前・範囲外の値は拒否する。指定なしは従来と同じ（直近10件）。
    /// </summary>
    internal static bool TryFilter(IQueryCollection q, out DeliveryFailureFilter filter)
    {
        filter = new DeliveryFailureFilter();
        string? kind = null, state = null; long? from = null, to = null; var limit = DeliveryFailureService.RecentMax;
        foreach (var (key, values) in q)
        {
            if (values.Count != 1 || values[0] is not { } v) return false;
            switch (key)
            {
                case "kind": if (!DeliveryFailureService.Kinds.Contains(v)) return false; kind = v; break;
                case "state": if (!DeliveryFailureService.States.Contains(v)) return false; state = v; break;
                case "from": case "to":
                    if (!DateOnly.TryParseExact(v, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day)) return false;
                    var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), Jst).ToUnixTimeSeconds();
                    if (key == "from") from = start; else to = start + 86400;
                    break;
                case "limit": if (!int.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out limit) || !DeliveryFailureService.Limits.Contains(limit)) return false; break;
                default: return false;
            }
        }
        if (from is long f && to is long t && f >= t) return false;
        filter = new DeliveryFailureFilter(kind, state, from, to, limit);
        return true;
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task Read(HttpContext c, DeliveryFailureService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (!TryFilter(c.Request.Query, out var filter)) { await Error(c, StatusCodes.Status400BadRequest, "絞り込みの指定が正しくありません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("delivery-failures-read:" + session.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.PushServiceReadUserPermitLimit, o.Window))
        { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.ReadViewAsync(session, c.RequestAborted, filter);
        switch (r.Status)
        {
            case EventAdminStatus.Ok: break;
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return;
            case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status404NotFound, NotFound); return;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return;
        }
        var tail = new
        {
            counts = r.View!.Counts.Select(x => new { kind = x.Kind, failed = x.Failed, expired = x.Expired, sent = x.Sent }),
            recent = r.View.Recent.Select(x => new { at = x.At.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), kind = x.Kind, state = x.State.ToLowerInvariant(), reason = x.Reason }),
            sentRecent = (r.View.SentRecent ?? []).Select(x => new { at = x.At.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), kind = x.Kind, state = x.State.ToLowerInvariant(), reason = x.Reason })
        };
        // 絞り込みを指定したときだけ、条件に合う履歴の件数（matched）を足す。指定なしの応答は従来と同じキー。
        if (c.Request.QueryString.HasValue) await c.Response.WriteAsJsonAsync(new { matched = r.View.Matched, tail.counts, tail.recent, tail.sentRecent }, c.RequestAborted);
        else await c.Response.WriteAsJsonAsync(tail, c.RequestAborted);
    }
}
