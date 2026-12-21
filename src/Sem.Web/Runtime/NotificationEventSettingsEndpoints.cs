using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 本人のイベントごとの通知設定（イベントページの「あなたへの通知」タブ。T65 PR-3。画面は PR-4）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// <c>GET /api/ui/events/{id}/notification-settings</c>（読取。書かない）、<c>POST …/notification-settings</c>（保存。本文は expectedVersion と6つの bool のちょうど7項目）、<c>POST …/notification-settings/reset</c>（デフォルトに戻す。本文は expectedVersion だけ）。
/// 通常セッション（未認証401・用途限定403）の本人だけ。キーは常にセッションの利用者で、他人の設定を指定する入力はない。順序：クエリ → （POSTは境界：1KiB・Origin・CSRF）→ セッション → 利用者別の流量 → 入力検査 → 処理。
/// 見えない・存在しない・長すぎるイベントIDは区別せず404。従来のイベント（行が1つもない）は、読取が <c>{"mode":"legacy"}</c> だけ、書込みは409 <c>code=legacy</c>。応答は入力の反響ではなく保存後の値。監査行は作らない。
/// </summary>
public static class NotificationEventSettingsEndpoints
{
    public const string Route = "/api/ui/events/{id}/notification-settings";
    public const int BodyLimit = 1024, EventIdMax = 100;
    const string Unauthenticated = "ログインしてください。";
    const string Throttled = "時間をおいてお試しください。";
    const string NotFound = "通知の対象が見つかりません。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string VersionConflict = "設定は他の操作で更新されています。開き直して最新の状態を確認してください。";
    const string LegacyConflict = "このイベントは以前からの通知方式のため、ここでは変更できません。";

    public static void MapSemNotificationEventSettings(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, string id, NotificationSettingsService service) =>
        {
            try { await Read(c, id, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost(Route, async (HttpContext c, string id, NotificationSettingsService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Write(c, id, service, antiforgery, settings, reset: false); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost(Route + "/reset", async (HttpContext c, string id, NotificationSettingsService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Write(c, id, service, antiforgery, settings, reset: true); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static bool UserAllowed(HttpContext c, AccountPasskeySession s)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("notification-event-settings:" + s.UserId,
            c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.NotificationEventSettingsUserPermitLimit, o.Window);
    }

    static string? Iso(long? unix) => unix is null ? null : DateTimeOffset.FromUnixTimeSeconds(unix.Value).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    // 応答の鍵は固定集合。従来のイベントは mode だけ。
    static object Body(EventNotificationState v) => v.Legacy
        ? new { mode = "legacy" }
        : new
        {
            mode = "event", source = v.FromEvent ? "event" : "default", partStartScope = v.PartStartScope,
            pushOpening = v.Setting.Flags.PushOpening, pushPreparation = v.Setting.Flags.PushPreparation, pushPartStart = v.Setting.Flags.PushPartStart,
            mailOpening = v.Setting.Flags.MailOpening, mailPreparation = v.Setting.Flags.MailPreparation, mailPartStart = v.Setting.Flags.MailPartStart,
            version = v.Setting.Version, copiedFromDefaultAt = Iso(v.Setting.CopiedFromDefaultAt), changedAt = Iso(v.ChangedAt),
            defaults = new
            {
                pushOpening = v.Defaults.Flags.PushOpening, pushPreparation = v.Defaults.Flags.PushPreparation, pushPartStart = v.Defaults.Flags.PushPartStart,
                mailOpening = v.Defaults.Flags.MailOpening, mailPreparation = v.Defaults.Flags.MailPreparation, mailPartStart = v.Defaults.Flags.MailPartStart, version = v.Defaults.Version
            },
            rules = new { opening = v.RuleOpening, preparation = v.RulePreparation }
        };

    // 読取の結果を書く。保存・戻すの成功後も、保存後の値を同じ形で返すために使う。
    static async Task WriteState(HttpContext c, string id, AccountPasskeySession session, NotificationSettingsService service)
    {
        var r = await service.ReadEventAsync(session, id, c.RequestAborted);
        switch (r.Status)
        {
            case NotificationSettingsStatus.Ok: await c.Response.WriteAsJsonAsync(Body(r.State!), c.RequestAborted); break;
            case NotificationSettingsStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
            case NotificationSettingsStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
        }
    }

    static async Task Read(HttpContext c, string id, NotificationSettingsService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        if (!UserAllowed(c, session)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        if (id.Length is < 1 or > EventIdMax) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
        await WriteState(c, id, session, service);
    }

    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    // デフォルトに戻す：{expectedVersion} だけ（過不足・型違い・重複は400）。
    static long ParseReset(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new NotificationSettingsInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != 1 || properties[0].Name != "expectedVersion") throw new NotificationSettingsInputException("body");
        var v = properties[0].Value;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) throw new NotificationSettingsInputException("expectedVersion");
        return expected;
    }

    static async Task Write(HttpContext c, string id, NotificationSettingsService service, IAntiforgery antiforgery, AuthenticationSettings settings, bool reset)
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
            NotificationDefaultsInput input = default!; long expectedReset = 0;
            try { if (reset) expectedReset = ParseReset(document.RootElement); else input = NotificationSettingsRules.ParseEvent(document.RootElement); }
            catch (NotificationSettingsInputException e) { await WriteInvalid(c, e.Code); return; }
            if (id.Length is < 1 or > EventIdMax) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            var r = reset ? await service.ResetEventSettingAsync(session, id, expectedReset, c.RequestAborted) : await service.SaveEventAsync(session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case NotificationSettingsStatus.Ok: await WriteState(c, id, session, service); break;
                case NotificationSettingsStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = r.Code == "legacy" ? LegacyConflict : VersionConflict, code = r.Code }, c.RequestAborted);
                    break;
                case NotificationSettingsStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case NotificationSettingsStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }
}
