using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 管理者向け通知の受け取り方法のAPI。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。全体管理者本人だけ。
/// <c>GET /api/ui/administration/admin-notifications</c>：通知の種類ごとの現在の選択と、メール・Pushが使えるかの状態。
/// <c>POST /api/ui/administration/admin-notifications</c>：<c>{"changes":[{"kind","mail","push","expectedVersion"}]}</c>（変更する種類だけ。版が違えば409）。応答は保存後の全体。
/// 順序：クエリ → 境界（本文・CSRF）→ セッション → 流量 → 権限（サービスがDBで確認。非管理者は403）→ 入力。応答に宛先・メール・端末を出さない。
/// </summary>
public static class AdminNotificationEndpoints
{
    public const int BodyLimit = 8 * 1024;
    const int UserPermitLimit = 30;
    static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    public const string Route = "/api/ui/administration/admin-notifications";

    public static void MapSemAdminNotifications(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, AdminNotificationService service) =>
        {
            try { await Guard(c, false, null, null, async (s, _) =>
            {
                var r = await service.ReadAsync(s, c.RequestAborted);
                if (r.Status != AdminNotificationStatus.Ok) { await Fail(c, r); return; }
                await c.Response.WriteAsJsonAsync(r.View, c.RequestAborted);
            }); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost(Route, async (HttpContext c, AdminNotificationService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Guard(c, true, antiforgery, settings, async (s, root) =>
            {
                var auth = await service.AuthorizeAsync(s, c.RequestAborted);
                if (auth != AdminNotificationStatus.Ok) { await Fail(c, new(auth)); return; } // 401・403 を入力の 400 より先に返す
                if (!Parse(root, out var changes)) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "入力を確認してください。"); return; }
                var r = await service.SaveAsync(s, changes, c.RequestAborted);
                if (r.Status != AdminNotificationStatus.Ok) { await Fail(c, r); return; }
                await c.Response.WriteAsJsonAsync(r.View, c.RequestAborted);
            }); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static async Task Guard(HttpContext c, bool withBody, IAntiforgery? antiforgery, AuthenticationSettings? settings, Func<AccountPasskeySession, JsonElement, Task> run)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document = null;
        if (withBody)
        {
            try { document = await JsonPostBoundary.ReadAsync(c, settings!, antiforgery!, BodyLimit, static (_, _) => { }); }
            catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException)
            { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "入力を確認してください。"); return; }
            if (document is null) return;
        }
        else if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("admin-notification:" + session.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), UserPermitLimit, Window))
            { await JsonPostBoundary.WriteError(c, StatusCodes.Status429TooManyRequests, "時間をおいてお試しください。"); return; }
            await run(session, document?.RootElement ?? default);
        }
    }

    /// <summary>項目は <c>changes</c>（配列）だけ。各要素は kind（文字列）・mail・push（bool）・expectedVersion（0以上の整数）の4つだけで、余分・重複・欠落・型違いは拒否する。</summary>
    static bool Parse(JsonElement root, out IReadOnlyList<AdminNotificationChange> changes)
    {
        changes = [];
        if (root.ValueKind != JsonValueKind.Object) return false;
        var props = root.EnumerateObject().ToArray();
        if (props.Length != 1 || props[0].Name != "changes" || props[0].Value.ValueKind != JsonValueKind.Array) return false;
        var list = new List<AdminNotificationChange>();
        foreach (var item in props[0].Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return false;
            var p = item.EnumerateObject().ToArray();
            string[] names = ["kind", "mail", "push", "expectedVersion"];
            if (p.Length != 4 || p.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != 4 || !names.All(n => p.Any(x => x.Name == n))) return false;
            JsonElement V(string n) => p.Single(x => x.Name == n).Value;
            var kind = V("kind"); var mail = V("mail"); var push = V("push"); var version = V("expectedVersion");
            if (kind.ValueKind != JsonValueKind.String || kind.GetString() is not { Length: > 0 and <= 48 } k) return false;
            if (mail.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || push.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var v) || v is < 0 or > (1L << 53)) return false;
            list.Add(new AdminNotificationChange(k, mail.ValueKind == JsonValueKind.True, push.ValueKind == JsonValueKind.True, v));
            if (list.Count > 50) return false;
        }
        changes = list;
        return list.Count > 0;
    }

    static Task Fail(HttpContext c, AdminNotificationResult r) => r.Status switch
    {
        AdminNotificationStatus.Unauthorized => JsonPostBoundary.WriteError(c, StatusCodes.Status401Unauthorized, "ログインしてください。"),
        AdminNotificationStatus.Forbidden => JsonPostBoundary.WriteError(c, StatusCodes.Status403Forbidden, "管理者向け通知の設定ができるのは全体管理者だけです。"),
        AdminNotificationStatus.Conflict => JsonPostBoundary.WriteError(c, StatusCodes.Status409Conflict, "ほかの操作で設定が変わりました。開き直して最新の内容を確認してください。"),
        AdminNotificationStatus.Invalid => JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "入力を確認してください。"),
        _ => JsonPostBoundary.WriteError(c, StatusCodes.Status500InternalServerError, "処理できませんでした。時間をおいて再度お試しください。"),
    };
}
