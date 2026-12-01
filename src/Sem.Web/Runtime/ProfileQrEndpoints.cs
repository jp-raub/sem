using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>プロフィールQR APIの調整値（暫定値）。発行は厳しめ、公開解決はIP別の固定窓。</summary>
public sealed class ProfileQrOptions
{
    public int IssueIpPermitLimit { get; set; } = 20;
    public int IssueUserPermitLimit { get; set; } = 5;
    public TimeSpan IssueWindow { get; set; } = TimeSpan.FromMinutes(10);
    public int ReadIpPermitLimit { get; set; } = 60;
    public TimeSpan ReadWindow { get; set; } = TimeSpan.FromMinutes(1);
    public int ResolveIpPermitLimit { get; set; } = 30;
    public TimeSpan ResolveWindow { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// プロフィールQR API（WP07 PR①）。実認証モード（<c>MapSemProfiles</c>）だけに登録され、demoには存在しない。画面（ProductUI）は含めない（PR②）。
/// 本人側（状態・発行）は常に通常セッションの本人だけでIDを受け取らない。公開解決は認証不要で、トークンは本文だけ（URL・クエリに置かない）。
/// 受付QR（WP19）とは別機能：接頭辞・表・期限を共用しない。
/// </summary>
public static class ProfileQrEndpoints
{
    public const string ReadPolicy = "sem-profile-qr-read";
    public const string IssuePolicy = "sem-profile-qr-issue";
    public const string ResolvePolicy = "sem-profile-qr-resolve";
    public const string Route = "/api/ui/profile/qr";
    public const string ResolveRoute = "/api/ui/profile-qr/resolve";
    public const int BodyLimit = 1024;
    const string Unauthenticated = "ログインしてください。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "発行できませんでした。時間をおいて再度お試しください。";
    const string Conflict = "プロフィールQRは他の操作で更新されています。最新の状態を確認してください。";
    /// <summary>無効・期限切れ・停止中・形式不正・存在しないの全てで同じ固定文（本文は完全一致）。</summary>
    const string NotFound = "このQRは使用できません。";

    public static IServiceCollection AddSemProfileQr(this IServiceCollection services)
    {
        services.AddOptions<ProfileQrOptions>();
        services.AddScoped<ProfileQrService>();
        static string Ip(HttpContext c) => c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        services.AddRateLimiter(o =>
        {
            o.AddPolicy(ReadPolicy, c =>
            {
                var l = c.RequestServices.GetRequiredService<IOptions<ProfileQrOptions>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter(Ip(c) + "|profile-qr-read", _ => new FixedWindowRateLimiterOptions { PermitLimit = l.ReadIpPermitLimit, Window = l.ReadWindow, QueueLimit = 0 });
            });
            o.AddPolicy(IssuePolicy, c =>
            {
                var l = c.RequestServices.GetRequiredService<IOptions<ProfileQrOptions>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter(Ip(c) + "|profile-qr-issue", _ => new FixedWindowRateLimiterOptions { PermitLimit = l.IssueIpPermitLimit, Window = l.IssueWindow, QueueLimit = 0 });
            });
            o.AddPolicy(ResolvePolicy, c =>
            {
                var l = c.RequestServices.GetRequiredService<IOptions<ProfileQrOptions>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter(Ip(c) + "|profile-qr-resolve", _ => new FixedWindowRateLimiterOptions { PermitLimit = l.ResolveIpPermitLimit, Window = l.ResolveWindow, QueueLimit = 0 });
            });
        });
        return services;
    }

    public static void MapSemProfileQr(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, ProfileQrService service) =>
        {
            try { await State(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(ReadPolicy);
        app.MapPost(Route, async (HttpContext c, ProfileQrService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Issue(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(IssuePolicy);
        app.MapPost(ResolveRoute, async (HttpContext c, ProfileQrService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Resolve(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(ResolvePolicy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task State(HttpContext c, ProfileQrService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await service.ReadAsync(session, c.RequestAborted);
        if (r.Status != ProfileQrStatus.Ok) { await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
        var s = r.State!;
        // トークン・ハッシュは返さない。
        await c.Response.WriteAsJsonAsync(new { issued = s.Issued, issuedAt = s.IssuedAt, expiresAt = s.ExpiresAt, expired = s.Expired, version = s.Version }, c.RequestAborted);
    }

    static async Task Invalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    static async Task Issue(HttpContext c, ProfileQrService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException) { await Invalid(c, "body"); return; }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            var o = c.RequestServices.GetRequiredService<IOptions<ProfileQrOptions>>().Value;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("profile-qr-issue:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.IssueUserPermitLimit, o.IssueWindow))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var root = document.RootElement;
            // 期待する項目は expectedVersion だけ（対象IDなど余分な項目は拒否）。行なし＝0。
            var props = root.ValueKind == JsonValueKind.Object ? root.EnumerateObject().ToArray() : [];
            if (props.Length != 1 || props[0].Name != "expectedVersion") { await Invalid(c, "body"); return; }
            var v = props[0].Value;
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) { await Invalid(c, "expectedVersion"); return; }
            var r = await service.IssueAsync(session, expected, c.RequestAborted);
            switch (r.Status)
            {
                case ProfileQrStatus.Ok:
                    // 公開オリジンは配置設定から取る（要求のHostヘッダーは使わない）。トークンはフラグメントへ置き、サーバーへ送られない。
                    var url = settings.PublicOrigin + "/#/profile-qr?token=" + r.Token;
                    await c.Response.WriteAsJsonAsync(new { version = r.Version, issuedAt = r.IssuedAt, expiresAt = r.ExpiresAt, url, qrSvg = ProfileQrSvg.Create(url) }, c.RequestAborted);
                    break;
                case ProfileQrStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case ProfileQrStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = Conflict, currentVersion = r.CurrentVersion }, c.RequestAborted);
                    break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }

    static async Task Resolve(HttpContext c, ProfileQrService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException) { await Invalid(c, "body"); return; }
        if (document is null) return;
        using (document)
        {
            string token;
            try { token = JsonPostBoundary.ReadStrings(document.RootElement, ["token"], [256], allowEmpty: true)[0]; }
            catch (ValidationException) { await Invalid(c, "body"); return; }
            var view = await service.ResolveAsync(token, c.RequestAborted);
            if (view is null) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            await c.Response.WriteAsJsonAsync(new { displayName = view.DisplayName, reading = view.Reading, callName = view.CallName, social = view.Social, answers = view.Answers, expiresAt = view.ExpiresAt }, c.RequestAborted);
        }
    }
}
