using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 表の行の高さのAPI（本人のアカウントに保存）。実認証モード（<c>MapSemAppearance</c> 経由）だけに登録され、demoには存在しない。
/// <c>GET /api/ui/table-density</c>：本人の設定（density・version）。<c>POST /api/ui/table-density</c>：保存（expectedVersion・density）。
/// </summary>
public static class TableDensityEndpoints
{
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string Conflict = "表の行の高さは他の操作で更新されています。最新の状態を読み込み直してください。";

    public static void MapSemTableDensity(this WebApplication app)
    {
        app.MapGet("/api/ui/table-density", async (HttpContext c, TableDensityService service) =>
        {
            try { await Read(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(CustomCssEndpoints.ReadPolicy);
        app.MapPost("/api/ui/table-density", async (HttpContext c, TableDensityService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(AppearanceEditEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);
    static object Body(TableDensityView v) => new { density = v.Density, version = v.Version };

    static async Task Read(HttpContext c, TableDensityService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await service.ReadAsync(session, c.RequestAborted);
        if (r.Status != TableDensityStatus.Ok) { await Error(c, StatusCodes.Status401Unauthorized, "ログインしてください。"); return; }
        await c.Response.WriteAsJsonAsync(Body(r.View!), c.RequestAborted);
    }

    static async Task Save(HttpContext c, TableDensityService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, 1024, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException) { await WriteInvalid(c, "body"); return; }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            var o = c.RequestServices.GetRequiredService<IOptions<AppearanceEditOptions>>().Value;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("table-density:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            TableDensityInput input;
            try { input = TableDensityService.Parse(document.RootElement); }
            catch (TableDensityInputException e) { await WriteInvalid(c, e.Code); return; }
            var r = await service.SaveAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case TableDensityStatus.Ok: await c.Response.WriteAsJsonAsync(Body(r.View!), c.RequestAborted); break;
                case TableDensityStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, "ログインしてください。"); break;
                case TableDensityStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = Conflict, currentVersion = r.CurrentVersion }, c.RequestAborted);
                    break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }

    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }
}
