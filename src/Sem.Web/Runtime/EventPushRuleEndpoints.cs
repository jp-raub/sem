using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 管理ルール（開催通知・準備通知）の保存API（WP25 PR⑥。サーバーのみ・UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// <c>POST /api/ui/events/{id}/notifications/rules/{kind}</c>（kind＝<c>opening</c>／<c>preparation</c>）：本文は <c>{"enabled":bool,"expectedVersion":整数}</c> だけ（過不足・型違い・重複・負数は400）。
/// 読取は既存の <c>GET /api/ui/events/{id}/notifications</c> の <c>rules[].version</c>（行なしは0）。新規GETは増やさない。
/// 全体管理者または担当管理者だけ。権限なし・不明イベント・未知のkind・長すぎるIDは区別せず同じ本文の404。競合（版の食い違い）は409。
/// 順序：クエリ → 境界（1KiB・Origin・CSRF）→ セッション → ユーザー別の流量 → 権限（DB）→ 入力 → 保存（Tx内で再確認）。応答は <c>{enabled, version}</c> だけ（no-store）。エラーは固定文だけで入力を返さない。
/// </summary>
public static class EventPushRuleEndpoints
{
    public const int BodyLimit = 1024, EventIdMax = 128;
    public const string Route = "/api/ui/events/{id}/notifications/rules/{kind}";
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、通知を設定する権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string VersionConflict = "通知設定が更新されています。開き直して最新の内容を確認してください。";

    public static void MapSemEventPushRules(this WebApplication app) =>
        app.MapPost(Route, async (HttpContext c, string id, string kind, EventPushRuleService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, id, kind, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static bool UserAllowed(HttpContext c, AccountPasskeySession s)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("push-rule:" + s.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.PushRuleSaveUserPermitLimit, o.Window);
    }

    // {enabled: bool, expectedVersion: 0以上の整数} と、任意の leadMinutes（1〜1440の整数）だけ。他の項目・重複・型違い（文字列・小数・負数・範囲外）は拒否する。
    static bool TryParse(JsonElement root, out bool enabled, out long expected, out int? lead, out bool reset)
    {
        enabled = false; expected = 0; lead = null; reset = false;
        if (root.ValueKind != JsonValueKind.Object) return false;
        var properties = root.EnumerateObject().ToArray();
        var hasLead = properties.Count(p => p.Name == "leadMinutes") == 1;
        if (properties.Length != (hasLead ? 3 : 2) || properties.Count(p => p.Name == "enabled") != 1 || properties.Count(p => p.Name == "expectedVersion") != 1) return false;
        var e = properties.Single(p => p.Name == "enabled").Value; var v = properties.Single(p => p.Name == "expectedVersion").Value;
        if (e.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out expected) || expected < 0) return false;
        if (hasLead)
        {
            var l = properties.Single(p => p.Name == "leadMinutes").Value;
            if (l.ValueKind == JsonValueKind.Null) reset = true; // null＝何分前を空（既定）へ戻す
            else
            {
                if (l.ValueKind != JsonValueKind.Number || !l.TryGetInt32(out var minutes) || minutes < EventPushRuleService.MinLeadMinutes || minutes > EventPushRuleService.MaxLeadMinutes) return false;
                lead = minutes;
            }
        }
        enabled = e.GetBoolean();
        return true;
    }

    static async Task Save(HttpContext c, string id, string route, EventPushRuleService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException)
        {
            await Error(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput);
            return;
        }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            if (!UserAllowed(c, session)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 保存できない長さのID・未知のkindは存在しないイベントと同じ404（形式を区別して見せない）。
            var kind = EventPushRuleService.KindOf(route);
            if (kind is null || id.Length is < 1 or > EventIdMax) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            // 入力の検査より先に権限と対象を確認する（権限なし・不明は同じ404）。保存では同じトランザクション内で再確認する。
            var auth = await service.AuthorizeAsync(session, id, c.RequestAborted);
            if (await Reject(c, auth)) return;
            if (!TryParse(document.RootElement, out var enabled, out var expected, out var lead, out var reset)) { await Error(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput); return; }
            var r = await service.SaveAsync(session, id, kind, enabled, expected, c.RequestAborted, lead, reset);
            if (await Reject(c, r.Status)) return;
            // 「何分前」を送ってきたときだけ leadMinutes を返す（従来の {enabled, version} の応答は変えない）。
            if (lead is null && !reset) await c.Response.WriteAsJsonAsync(new { enabled = r.Enabled, version = r.Version }, c.RequestAborted);
            else await c.Response.WriteAsJsonAsync(new { enabled = r.Enabled, version = r.Version, leadMinutes = r.LeadMinutes }, c.RequestAborted);
        }
    }

    static async Task<bool> Reject(HttpContext c, EventPushRuleStatus status)
    {
        switch (status)
        {
            case EventPushRuleStatus.Ok: return false;
            case EventPushRuleStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventPushRuleStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            case EventPushRuleStatus.Conflict:
                c.Response.StatusCode = StatusCodes.Status409Conflict;
                await c.Response.WriteAsJsonAsync(new { error = VersionConflict, code = "version" }, c.RequestAborted);
                return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }
}
