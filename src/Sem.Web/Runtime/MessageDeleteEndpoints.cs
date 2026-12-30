using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 本人宛メッセージの削除API。実認証モード（<c>MapSemMessages</c>）だけに登録され、demoには存在しない。流量制限の調整値は既読保存（<see cref="MessageReadEditOptions"/>）と同じ。
/// <c>POST /api/ui/messages/{id}/delete</c>：本文は空のJSONオブジェクト <c>{}</c> だけ。対象は通常セッションの本人宛の1件だけ。別人のID・存在しないID・不正な長さのIDは同じ404。
/// 応答は <c>{deleted:true, unread:n}</c> だけで、件名・本文を返さない。配信が未完了の管理者向け通知は409。
/// </summary>
public static class MessageDeleteEndpoints
{
    public const string Policy = "sem-message-delete";
    public const int BodyLimit = 1024;
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "削除できませんでした。時間をおいて再度お試しください。";

    public static IServiceCollection AddSemMessageDelete(this IServiceCollection services)
    {
        services.AddScoped<MessageDeleteService>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var limits = c.RequestServices.GetRequiredService<IOptions<MessageReadEditOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|message-delete",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.IpPermitLimit, Window = limits.Window, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemMessageDelete(this WebApplication app) =>
        app.MapPost("/api/ui/messages/{id}/delete", async (HttpContext c, string id, MessageDeleteService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Delete(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task Delete(HttpContext c, string id, MessageDeleteService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("message-delete:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 本文は空のオブジェクトだけ。他の項目（userId など）は受け付けない。
            if (document.RootElement.ValueKind != JsonValueKind.Object || document.RootElement.EnumerateObject().Any())
            { await Error(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput); return; }
            // 不正な長さのIDは存在しないIDと同じ404（IDの形式を区別して見せない）。
            if (id.Length is < 1 or > 128) { await Error(c, StatusCodes.Status404NotFound, "メッセージが見つかりません。"); return; }
            var r = await service.DeleteAsync(session, id, c.RequestAborted);
            switch (r.Status)
            {
                case MessageDeleteStatus.Ok: await c.Response.WriteAsJsonAsync(new { deleted = true, unread = r.Unread }, c.RequestAborted); break;
                case MessageDeleteStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, "ログインしてください。"); break;
                case MessageDeleteStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, "メッセージが見つかりません。"); break;
                case MessageDeleteStatus.Busy: await Error(c, StatusCodes.Status409Conflict, "通知を配信している途中のため、まだ削除できません。しばらくしてからお試しください。"); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }
}
