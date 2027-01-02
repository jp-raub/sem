using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// サイト設定（サービス名・説明）のAPI（WP22 PR③。UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// 編集用の読取（<c>GET /api/ui/site-settings/editor</c>）と保存（<c>POST /api/ui/site-settings</c>）は全体管理者だけ（一般・担当管理者は403。資源がイベントでないため404統一は対象外）。
/// 公開用の読取（<c>GET /api/ui/site</c>）は通常の認証済みセッションなら誰でも（名前・説明のみ。未認証は401）。
/// 権限は入力検査（400）より先に確認する。応答へ入力値を出さない。
/// </summary>
public static class SiteSettingsEditEndpoints
{
    public const int BodyLimit = 4 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotAdmin = "サイト設定を変更できるのは全体管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string VersionConflict = "サイト設定は他の操作で更新されています。開き直して最新の内容を確認してください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。開き直して最新の内容を確認してください。";

    public static void MapSemSiteSettings(this WebApplication app)
    {
        app.MapGet("/api/ui/site-settings/editor", async (HttpContext c, SiteSettingsEditService service) =>
        {
            try { await Read(c, service, editor: true); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapGet("/api/ui/site", async (HttpContext c, SiteSettingsEditService service) =>
        {
            try { await Read(c, service, editor: false); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost("/api/ui/site-settings", async (HttpContext c, SiteSettingsEditService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task<bool> Reject(HttpContext c, EventAdminStatus status)
    {
        switch (status)
        {
            case EventAdminStatus.Ok: return false;
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static async Task Read(HttpContext c, SiteSettingsEditService service, bool editor)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = editor ? await service.EditorAsync(session, c.RequestAborted) : await service.PublicAsync(session, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        if (editor) await c.Response.WriteAsJsonAsync(new { name = r.View!.Name, description = r.View.Description, version = r.View.Version, deliveryRetentionDays = r.View.DeliveryRetentionDays, dailyDigestHourJst = r.View.DailyDigestHourJst, dailyDigestMinuteJst = r.View.DailyDigestMinuteJst }, c.RequestAborted);
        else await c.Response.WriteAsJsonAsync(new { name = r.View!.Name, description = r.View.Description }, c.RequestAborted);
    }

    static async Task Save(HttpContext c, SiteSettingsEditService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("site-settings-save:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.SiteSettingsUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限を確認する（非管理者へ項目の検査結果を返さない）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, c.RequestAborted))) return;
            SiteSettingsInput input;
            try { input = SiteSettingsEditRules.Parse(document.RootElement); }
            catch (SiteSettingsInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.SaveAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok:
                    await c.Response.WriteAsJsonAsync(new { name = r.View!.Name, description = r.View.Description, version = r.View.Version, deliveryRetentionDays = r.View.DeliveryRetentionDays, dailyDigestHourJst = r.View.DailyDigestHourJst, dailyDigestMinuteJst = r.View.DailyDigestMinuteJst }, c.RequestAborted);
                    break;
                case EventAdminStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(r.Code == "operationId"
                        ? new { error = OperationConflict, code = (string?)r.Code, currentVersion = (long?)null }
                        : new { error = VersionConflict, code = (string?)r.Code, currentVersion = (long?)r.CurrentVersion }, c.RequestAborted);
                    break;
                case EventAdminStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    /// <summary>項目別の固定コードだけを返す。入力値・例外本文は含めない。</summary>
    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }
}
