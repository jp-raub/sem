using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>個人の配色保存の調整値（暫定値）。IP別は固定窓のレート制限、ユーザー別は認証後に数える。</summary>
public sealed class AppearanceEditOptions
{
    public int IpPermitLimit { get; set; } = 60;
    public int UserPermitLimit { get; set; } = 30;
    /// <summary>画面CSSの読取（ページごとに1回）のIP別の上限。他の読取と数を分け、既存の読取の枠を使い切らせない。</summary>
    public int CssReadPermitLimit { get; set; } = 120;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 本人の配色保存API（WP08-A）。実認証モード（<c>MapSemAppearance</c>）だけに登録され、demoには存在しない。
/// 対象は常に通常セッションの本人の行だけで、IDを受け取らない。サイト・イベントの層の編集は含めない。
/// 現在の保存値と版は既存の編集用読取（<c>GET /api/ui/appearance/editor</c> の version）が返す。
/// </summary>
public static class AppearanceEditEndpoints
{
    public const string Policy = "sem-appearance-edit";
    public const int BodyLimit = 4 * 1024;
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string Conflict = "表示設定は他の操作で更新されています。開き直して最新の内容を確認してください。";

    public static IServiceCollection AddSemAppearanceEdit(this IServiceCollection services)
    {
        services.AddOptions<AppearanceEditOptions>();
        services.AddScoped<AppearanceEditService>();
        services.AddScoped<CustomCssService>();
        services.AddScoped<TableDensityService>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var limits = c.RequestServices.GetRequiredService<IOptions<AppearanceEditOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|appearance-edit",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.IpPermitLimit, Window = limits.Window, QueueLimit = 0 });
        }));
        services.AddRateLimiter(o => o.AddPolicy(CustomCssEndpoints.ReadPolicy, c =>
        {
            var limits = c.RequestServices.GetRequiredService<IOptions<AppearanceEditOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|custom-css-read",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.CssReadPermitLimit, Window = limits.Window, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemAppearanceEdit(this WebApplication app) =>
        app.MapPost("/api/ui/appearance/personal", async (HttpContext c, AppearanceEditService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task Save(HttpContext c, AppearanceEditService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("appearance-edit:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            AppearanceEditInput input;
            try { input = AppearanceEditRules.Parse(document.RootElement); }
            catch (AppearanceInputException e) { await WriteInvalid(c, e.Code); return; }
            var r = await service.SaveAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case AppearanceEditStatus.Ok:
                    await c.Response.WriteAsJsonAsync(new { version = r.Saved!.Version, themeId = r.Saved.ThemeId, mode = r.Saved.Mode, style = r.Saved.Style }, c.RequestAborted);
                    break;
                case AppearanceEditStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, "ログインしてください。"); break;
                case AppearanceEditStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = Conflict, currentVersion = r.CurrentVersion }, c.RequestAborted);
                    break;
                case AppearanceEditStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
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
