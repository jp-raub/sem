using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>メッセージ既読保存の調整値（暫定値）。IP別は固定窓のレート制限、ユーザー別は認証後に数える。</summary>
public sealed class MessageReadEditOptions
{
    public int IpPermitLimit { get; set; } = 120;
    public int UserPermitLimit { get; set; } = 60;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 本人宛メッセージの既読保存API（WP08-B）。実認証モード（<c>MapSemMessages</c>）だけに登録され、demoには存在しない。
/// <c>POST /api/ui/messages/{id}/read</c>：本文は空のJSONオブジェクト <c>{}</c> だけ。対象は通常セッションの本人宛の1件だけ。
/// 別人のID・存在しないID・不正な長さのIDは同じ404。応答は <c>{read:true, unread:n}</c> だけで、件名・本文を返さない。
/// </summary>
public static class MessageReadEditEndpoints
{
    public const string Policy = "sem-message-read";
    public const int BodyLimit = 1024;
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "既読を保存できませんでした。時間をおいて再度お試しください。";

    public static IServiceCollection AddSemMessageReadEdit(this IServiceCollection services)
    {
        services.AddOptions<MessageReadEditOptions>();
        services.AddScoped<MessageReadEditService>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var limits = c.RequestServices.GetRequiredService<IOptions<MessageReadEditOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|message-read",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.IpPermitLimit, Window = limits.Window, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemMessageReadEdit(this WebApplication app)
    {
        app.MapPost("/api/ui/messages/{id}/read", async (HttpContext c, string id, MessageReadEditService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, id, service, antiforgery, settings, confirm: false); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        // 要確認通知の「確認した」ボタン。本文・制限・応答の形は既読保存と同じ（{read:true, unread:n}）。
        app.MapPost("/api/ui/messages/{id}/confirm", async (HttpContext c, string id, MessageReadEditService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, id, service, antiforgery, settings, confirm: true); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task Save(HttpContext c, string id, MessageReadEditService service, IAntiforgery antiforgery, AuthenticationSettings settings, bool confirm)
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
            var o = c.RequestServices.GetRequiredService<IOptions<MessageReadEditOptions>>().Value;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("message-read:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 本文は空のオブジェクトだけ。他の項目（userId・readAtなど）は受け付けない。
            if (document.RootElement.ValueKind != JsonValueKind.Object || document.RootElement.EnumerateObject().Any())
            { await Error(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput); return; }
            // 不正な長さのIDは存在しないIDと同じ404（IDの形式を区別して見せない）。
            if (id.Length is < 1 or > 128) { await Error(c, StatusCodes.Status404NotFound, "メッセージが見つかりません。"); return; }
            var r = confirm ? await service.ConfirmAsync(session, id, c.RequestAborted) : await service.MarkReadAsync(session, id, c.RequestAborted);
            switch (r.Status)
            {
                case MessageReadStatus.Ok: await c.Response.WriteAsJsonAsync(new { read = true, unread = r.Unread }, c.RequestAborted); break;
                case MessageReadStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, "ログインしてください。"); break;
                case MessageReadStatus.NotConfirmable: await Error(c, StatusCodes.Status409Conflict, "この通知は確認ボタンの対象ではありません。"); break;
                case MessageReadStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, "メッセージが見つかりません。"); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }
}
