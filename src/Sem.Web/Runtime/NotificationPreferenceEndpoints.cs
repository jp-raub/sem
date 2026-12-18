using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 本人の通知オプトアウトの保存API（UIは <c>notification-view.js</c>）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// <c>POST /api/ui/notification-preferences</c>：本文は <c>{expectedVersion, manualPushOptedOut, dailyDigestOptedOut}</c> と任意の <c>manualMail</c>（bool。省略は変更なし）だけ（過不足・型違い・重複は400）。通常セッション（未認証401・用途限定403）の本人だけ。
/// 順序：クエリ → 境界（1KiB・Origin・CSRF）→ セッション → IP＋ユーザー別の流量 → 入力検査 → 保存（トランザクション内で再確認）。応答は <c>{manualPush:{optedOut,version}, dailyDigest:{optedOut}|null, manualMail}</c> だけ（入力値は反響しない）。
/// 期待版が現在の版と違えば409（code=version）。読取は既存の <c>GET /api/ui/notifications</c> の <c>manualPush</c>／<c>dailyDigest</c>／<c>manualMail</c>。
/// </summary>
public static class NotificationPreferenceEndpoints
{
    public const string Route = "/api/ui/notification-preferences";
    public const int BodyLimit = 1024;
    const string Unauthenticated = "ログインしてください。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string VersionConflict = "設定は他の操作で更新されています。開き直して最新の状態を確認してください。";

    public static void MapSemNotificationPreferences(this WebApplication app) =>
        app.MapPost(Route, async (HttpContext c, NotificationPreferenceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static bool UserAllowed(HttpContext c, AccountPasskeySession s)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("notification-preferences:" + s.UserId,
            c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.NotificationPreferenceUserPermitLimit, o.Window);
    }

    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    static async Task Save(HttpContext c, NotificationPreferenceService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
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
            if (!UserAllowed(c, session)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            NotificationPreferenceInput input;
            try { input = NotificationPreferenceRules.Parse(document.RootElement); }
            catch (NotificationPreferenceInputException e) { await WriteInvalid(c, e.Code); return; }
            var r = await service.SaveAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok:
                    await c.Response.WriteAsJsonAsync(new
                    {
                        manualPush = new { optedOut = r.View!.ManualPushOptedOut, version = r.View.Version },
                        dailyDigest = r.View.DailyDigestOptedOut is { } d ? new { optedOut = d } : null,
                        manualMail = r.View.ManualMailOptedIn
                    }, c.RequestAborted);
                    break;
                case EventAdminStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = VersionConflict, code = r.Code }, c.RequestAborted);
                    break;
                case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }
}
