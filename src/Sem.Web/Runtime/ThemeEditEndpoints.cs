using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// テーマ（カタログ）とサイト既定のAPI（WP22 PR⑤。UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// 編集用の読取（<c>GET /api/ui/themes/editor</c>）と保存（<c>POST /api/ui/themes</c>）は全体管理者だけ（一般・担当管理者は403。資源がイベントでないため404統一は対象外）。
/// 権限は入力検査（400）より先に確認する。応答へ入力値を出さない（409 themeInUse の <c>id</c> はDBに存在を確認した値、<c>layers</c> は固定語彙）。
/// </summary>
public static class ThemeEditEndpoints
{
    public const int BodyLimit = 32 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotAdmin = "テーマを変更できるのは全体管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string ThemeVersion = "テーマが他の操作で更新されています。開き直して最新の内容を確認してください。";
    const string SiteVersion = "サイトの既定の配色が他の操作で更新されています。開き直して最新の内容を確認してください。";
    const string InUse = "使用中のテーマは削除できません。先に設定を変更してください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。開き直して最新の内容を確認してください。";

    public static void MapSemThemes(this WebApplication app)
    {
        app.MapGet("/api/ui/themes/editor", async (HttpContext c, ThemeEditService service) =>
        {
            try { await Read(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost("/api/ui/themes", async (HttpContext c, ThemeEditService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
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

    static IEnumerable<object> Themes(ThemeEditorView v) => v.Themes.Select(t => (object)new
        { id = t.Id, name = t.Name, accent = t.Accent, background = t.Background, surface = t.Surface, text = t.Text, builtIn = t.BuiltIn, version = t.Version, inUse = t.InUse });
    static object Site(ThemeEditorView v) => new { themeId = v.Site.ThemeId, mode = v.Site.Mode, style = v.Site.Style, version = v.Site.Version };

    static async Task Read(HttpContext c, ThemeEditService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await service.EditorAsync(session, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(new { themes = Themes(r.View!), site = Site(r.View!) }, c.RequestAborted);
    }

    static async Task Save(HttpContext c, ThemeEditService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("theme-save:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.ThemeSaveUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限を確認する（非管理者へ項目の検査結果を返さない）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, c.RequestAborted))) return;
            ThemeSaveInput input;
            try { input = ThemeEditRules.Parse(document.RootElement); }
            catch (ThemeInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.SaveAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok:
                    await c.Response.WriteAsJsonAsync(new { themes = Themes(r.View!), site = Site(r.View!), created = r.Created!.Select(x => new { key = x.Key, id = x.Id }) }, c.RequestAborted);
                    break;
                case EventAdminStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    switch (r.Code)
                    {
                        case "operationId": await c.Response.WriteAsJsonAsync(new { error = OperationConflict, code = r.Code }, c.RequestAborted); break;
                        case "siteVersion": await c.Response.WriteAsJsonAsync(new { error = SiteVersion, code = r.Code, currentVersion = r.CurrentVersion }, c.RequestAborted); break;
                        case "themeInUse": await c.Response.WriteAsJsonAsync(new { error = InUse, code = r.Code, id = r.ThemeId, layers = r.Layers }, c.RequestAborted); break;
                        default: await c.Response.WriteAsJsonAsync(new { error = ThemeVersion, code = "themeVersion" }, c.RequestAborted); break;
                    }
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
