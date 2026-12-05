using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// Push購読のAPI（WP24 PR①。UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。通常セッション（用途限定セッションは403）の本人だけ。
/// <c>GET /api/ui/push/config</c>＝{available, applicationServerKey}（VAPID公開鍵は環境変数 <c>SEM_PUSH_VAPID_PUBLIC_KEY</c>。未設定・不正なら available:false で、鍵の値は出さない）。
/// <c>POST /api/ui/push/current/status</c>＝{state:"bound"|"unbound"}（読取専用）。<c>POST /api/ui/push/current</c>＝登録（{state:"bound"}。409 は code binding／limit）。
/// 順序：クエリ → 境界（4KiB・Origin・CSRF）→ セッション → ユーザー別の流量 → 入力検査 → 書込み（トランザクション内で再確認）。
/// 応答・監査・ログへ endpoint・鍵・SessionHash を出さない（エラーは固定語と code だけ）。実Pushの送信・サーバーからendpointへの接続はしない。
/// </summary>
public static class PushEndpoints
{
    public const int BodyLimit = 4 * 1024;
    public const string PublicKeySetting = "SEM_PUSH_VAPID_PUBLIC_KEY";
    const string Unauthenticated = "ログインしてください。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "処理できませんでした。時間をおいて再度お試しください。";
    const string BindingConflict = "この通知先は登録できません。ブラウザーの通知設定を確認してから、もう一度お試しください。";
    const string LimitConflict = "登録できる端末の上限に達しています。";

    public static void MapSemPush(this WebApplication app)
    {
        app.MapGet("/api/ui/push/config", async (HttpContext c, IConfiguration configuration) =>
        {
            try { await Config(c, configuration); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/push/current/status", async (HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Status(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/push/current", async (HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Register(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static bool UserAllowed(HttpContext c, AccountPasskeySession s, string kind, Func<EventAdminOptions, int> limit)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("push-" + kind + ":" + s.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), limit(o), o.Window);
    }

    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    static async Task Config(HttpContext c, IConfiguration configuration)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        if (!UserAllowed(c, session, "config", static o => o.PushStatusUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        // 公開鍵は検証に通ったときだけ返す。検証に失敗した値は応答にもログにも出さない。
        var key = PushDeviceRules.ValidPublicKey(configuration[PublicKeySetting]);
        await c.Response.WriteAsJsonAsync(new { available = key is not null, applicationServerKey = key }, c.RequestAborted);
    }

    // 共通の流れ：クエリ → 境界 → セッション → 流量 → 入力検査。検査に通った入力だけを run へ渡す。
    static async Task Post(HttpContext c, IAntiforgery antiforgery, AuthenticationSettings settings, string kind, Func<EventAdminOptions, int> limit,
        Func<AccountPasskeySession, PushDeviceInput, Task> run)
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
            if (!UserAllowed(c, session, kind, limit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            PushDeviceInput input;
            try { input = PushDeviceRules.Parse(document.RootElement); }
            catch (PushDeviceInputException e) { await WriteInvalid(c, e.Code); return; }
            await run(session, input);
        }
    }

    static Task Status(HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        Post(c, antiforgery, settings, "status", static o => o.PushStatusUserPermitLimit, async (session, input) =>
        {
            var r = await service.StatusAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok: await c.Response.WriteAsJsonAsync(new { state = r.Bound ? "bound" : "unbound" }, c.RequestAborted); break;
                case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        });

    static Task Register(HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        Post(c, antiforgery, settings, "register", static o => o.PushRegisterUserPermitLimit, async (session, input) =>
        {
            var r = await service.RegisterAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok: await c.Response.WriteAsJsonAsync(new { state = "bound" }, c.RequestAborted); break;
                case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case EventAdminStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = r.Code == "limit" ? LimitConflict : BindingConflict, code = r.Code }, c.RequestAborted);
                    break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        });
}
