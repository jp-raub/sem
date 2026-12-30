using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using System.ComponentModel.DataAnnotations;
namespace Sem.Web.Runtime;

/// <summary>プロフィール文面保存の調整値（暫定値）。IP別は固定窓のレート制限、ユーザー別は認証後に数える。</summary>
public sealed class ProfileEditOptions
{
    public int IpPermitLimit { get; set; } = 60;
    public int UserPermitLimit { get; set; } = 30;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 本人プロフィール文面の編集API（WP06 PR①）。実認証モード（<c>MapSemProfiles</c>）だけに登録され、demoには存在しない。
/// 対象は常に通常セッション（Application）の本人の行だけで、IDを受け取らない。画像・画面は含めない。
/// </summary>
public static class ProfileEditEndpoints
{
    public const string Policy = "sem-profile-edit";
    public const int BodyLimit = 64 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string Forbidden = "この操作はこのログイン状態では使用できません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string Conflict = "プロフィールは他の操作で更新されています。最新の内容を確認してください。";
    const string Unreadable = "保存済みプロフィールを表示できません。管理者へ確認してください。";

    public static IServiceCollection AddSemProfileEdit(this IServiceCollection services)
    {
        services.AddOptions<ProfileEditOptions>();
        services.AddSemProfileImage();
        services.AddSemProfileQr();
        services.AddScoped<ProfileEditService>();
        services.AddSemAppearanceEdit();
        services.AddSemMessageReadEdit();
        services.AddScoped<NoticeQuestionService>();
        services.AddSemMessageDelete();
        services.AddSemEventAdmin();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var limits = c.RequestServices.GetRequiredService<IOptions<ProfileEditOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|profile-edit",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.IpPermitLimit, Window = limits.Window, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemProfileEdit(this WebApplication app)
    {
        app.MapGet("/api/ui/profile/editor", async (HttpContext c, ProfileEditService service) =>
        {
            try { await Editor(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        app.MapPost("/api/ui/profile/text", async (HttpContext c, ProfileEditService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    /// <summary>通常セッション以外は拒否する。登録用・復旧用・初期設定用の限定Cookieだけを持つ場合は403、何も無い・失効済みは401。</summary>
    internal static async Task<AccountPasskeySession?> Session(HttpContext c)
    {
        var session = await AccountPasskeyEndpoints.SessionAsync(c);
        if (session is not null) return session;
        var limited = await LimitedSession.PresentAsync(c);
        await Error(c, limited ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized, limited ? Forbidden : Unauthenticated);
        return null;
    }

    static bool UserAllowed(HttpContext c, AccountPasskeySession s)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<ProfileEditOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("profile-edit:" + s.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window);
    }

    static async Task Editor(HttpContext c, ProfileEditService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await Session(c);
        if (session is null) return;
        if (!UserAllowed(c, session)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.ReadAsync(session, c.RequestAborted);
        switch (r.Status)
        {
            case ProfileEditStatus.Ok: await c.Response.WriteAsJsonAsync(r.View, c.RequestAborted); break;
            case ProfileEditStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
            default: await Error(c, StatusCodes.Status422UnprocessableEntity, Unreadable); break;
        }
    }

    static async Task Save(HttpContext c, ProfileEditService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            var session = await Session(c);
            if (session is null) return;
            if (!UserAllowed(c, session)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            ProfileTextInput input;
            try { input = ProfileTextRules.Parse(document.RootElement); }
            catch (ProfileInputException e) { await WriteInvalid(c, e.Code); return; }
            var r = await service.SaveAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case ProfileEditStatus.Ok:
                    var s = r.Saved!;
                    await c.Response.WriteAsJsonAsync(new { version = s.Version, displayName = s.DisplayName, reading = s.Reading, callName = s.CallName, icon = s.Icon, social = s.Social, skippedQuestions = s.SkippedQuestions }, c.RequestAborted);
                    break;
                case ProfileEditStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case ProfileEditStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = Conflict, currentVersion = r.CurrentVersion }, c.RequestAborted);
                    break;
                case ProfileEditStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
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
