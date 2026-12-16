using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 本人の通知の既定（イベントの既定。メール／Push × 開催・曲準備・曲開始）の読取・保存API（T64-1。画面は T62）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// <c>GET /api/ui/notification-defaults</c>：本人の現在の既定（行なしは既定値・version 0）。<c>POST</c>：本文は <c>{expectedVersion, pushOpening, pushPreparation, pushPartStart, mailOpening, mailPreparation, mailPartStart}</c> だけ（過不足・型違い・重複は400）。
/// 通常セッション（未認証401・用途限定403）の本人だけ。キーは常にセッションの利用者で、他人の設定を指定する入力はない。順序：クエリ（なし）→（POSTは境界〔1KiB・Origin・CSRF〕）→ セッション → ユーザー別の流量 → 入力検査 → 保存。
/// 応答は <c>{pushOpening, pushPreparation, pushPartStart, mailOpening, mailPreparation, mailPartStart, version}</c> だけ（入力値は反響しない）。期待版が現在の版と違えば409（code=version）。
/// </summary>
public static class NotificationDefaultsEndpoints
{
    public const string Route = "/api/ui/notification-defaults";
    public const int BodyLimit = 1024;
    const string Unauthenticated = "ログインしてください。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string VersionConflict = "設定は他の操作で更新されています。開き直して最新の状態を確認してください。";

    public static void MapSemNotificationDefaults(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, NotificationSettingsService service) =>
        {
            try { await Read(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost(Route, async (HttpContext c, NotificationSettingsService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static bool UserAllowed(HttpContext c, AccountPasskeySession s)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("notification-defaults:" + s.UserId,
            c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.NotificationDefaultsUserPermitLimit, o.Window);
    }

    static object Body(NotificationSettingsView v) => new
    {
        pushOpening = v.Flags.PushOpening, pushPreparation = v.Flags.PushPreparation, pushPartStart = v.Flags.PushPartStart,
        mailOpening = v.Flags.MailOpening, mailPreparation = v.Flags.MailPreparation, mailPartStart = v.Flags.MailPartStart, version = v.Version
    };

    static async Task<bool> Respond(HttpContext c, NotificationSettingsResult r)
    {
        switch (r.Status)
        {
            case NotificationSettingsStatus.Ok: await c.Response.WriteAsJsonAsync(Body(r.View!), c.RequestAborted); return true;
            case NotificationSettingsStatus.Conflict:
                c.Response.StatusCode = StatusCodes.Status409Conflict;
                await c.Response.WriteAsJsonAsync(new { error = VersionConflict, code = r.Code }, c.RequestAborted);
                return true;
            case NotificationSettingsStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static async Task Read(HttpContext c, NotificationSettingsService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        if (!UserAllowed(c, session)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        await Respond(c, await service.GetDefaultsAsync(session, c.RequestAborted));
    }

    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    static async Task Save(HttpContext c, NotificationSettingsService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            NotificationDefaultsInput input;
            try { input = NotificationSettingsRules.Parse(document.RootElement); }
            catch (NotificationSettingsInputException e) { await WriteInvalid(c, e.Code); return; }
            await Respond(c, await service.SaveDefaultsAsync(session, input, c.RequestAborted));
        }
    }
}
