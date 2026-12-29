using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 画面CSSの上書きのAPI。実認証モード（<c>MapSemAppearance</c> 経由）だけに登録され、demoには存在しない。
/// <c>GET /api/ui/custom-css</c>：サイトと本人の層（本文・有効・版）。<c>POST /api/ui/custom-css/personal</c>：本人の層の保存。
/// <c>POST /api/ui/custom-css/site</c>：サイトの層の保存（全体管理者だけ・監査あり）。本文の検査はサーバーが行い、応答へ入力値を出さない。
/// </summary>
public static class CustomCssEndpoints
{
    public const string ReadPolicy = "sem-custom-css-read";
    public const int BodyLimit = 3 * CustomCssRules.MaxLength + 1024;   // JSONの引用符・エスケープ分の余裕
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string Conflict = "CSSは他の操作で更新されています。開き直して最新の内容を確認してください。";
    const string NotAdmin = "サイトのCSSを変更できるのは全体管理者だけです。";

    public static void MapSemCustomCss(this WebApplication app)
    {
        app.MapGet("/api/ui/custom-css", async (HttpContext c, CustomCssService service) =>
        {
            try { await Read(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(ReadPolicy);
        foreach (var scope in new[] { "personal", "site" })
            app.MapPost("/api/ui/custom-css/" + scope, async (HttpContext c, CustomCssService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
            {
                try { await Save(c, service, antiforgery, settings, scope == "site"); }
                catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
            }).RequireRateLimiting(AppearanceEditEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);
    static object Layer(CustomCssLayer l) => new { css = l.Css, enabled = l.Enabled, version = l.Version };

    static async Task Read(HttpContext c, CustomCssService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var (status, view) = await service.ReadAsync(session, c.RequestAborted);
        if (status != CustomCssStatus.Ok) { await Error(c, StatusCodes.Status401Unauthorized, "ログインしてください。"); return; }
        await c.Response.WriteAsJsonAsync(new { site = Layer(view!.Site), personal = Layer(view.Personal) }, c.RequestAborted);
    }

    static async Task Save(HttpContext c, CustomCssService service, IAntiforgery antiforgery, AuthenticationSettings settings, bool site)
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
            var o = c.RequestServices.GetRequiredService<IOptions<AppearanceEditOptions>>().Value;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("custom-css:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            CustomCssInput input;
            try { input = CustomCssInputRules.Parse(document.RootElement); }
            catch (CustomCssInputException e) { await WriteInvalid(c, e.Code); return; }
            var r = site ? await service.SaveSiteAsync(session, input, c.RequestAborted) : await service.SavePersonalAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case CustomCssStatus.Ok: await c.Response.WriteAsJsonAsync(Layer(r.Saved!), c.RequestAborted); break;
                case CustomCssStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, "ログインしてください。"); break;
                case CustomCssStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); break;
                case CustomCssStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = Conflict, currentVersion = r.CurrentVersion }, c.RequestAborted);
                    break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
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
