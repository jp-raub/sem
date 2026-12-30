using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// Push購読のAPI（WP24 PR①。UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。通常セッション（用途限定セッションは403）の本人だけ。
/// <c>GET /api/ui/push/config</c>＝{available, applicationServerKey}（VAPID公開鍵は環境変数 <c>SEM_PUSH_VAPID_PUBLIC_KEY</c>。未設定・不正なら available:false で、鍵の値は出さない）。
/// <c>POST /api/ui/push/current/status</c>＝{state:"bound"|"unbound"}（読取専用）。<c>POST /api/ui/push/current</c>＝登録（{state:"bound"}。409 は code binding／limit）。
/// WP24 PR②：<c>POST /api/ui/push/current/unregister</c>＝{endpoint}。現在のセッションに紐付く行（Endpoint・UserId・SecurityStamp・SessionHash 全一致）だけを削除。
/// <c>POST /api/ui/push/current/release</c>＝{endpoint,p256dh,auth}。両鍵が一致する行だけを所有者・セッションに関係なく削除（ログイン直後の古い購読の切り離し用）。
/// どちらも成功は常に同一の {state:"unbound"}（削除の有無・存在を区別させない）。
/// WP24 PR④：<c>GET /push-worker</c>＝Push用Service Worker（ProductUI/push-worker.js）。認証不要・秘密を含まない固定ファイル。UIは notification-view.js が有効化の押下時だけ登録する。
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

    public const string WorkerPath = "/push-worker";
    public const string WorkerScope = "/sem-push/";

    public static void MapSemPush(this WebApplication app)
    {
        // WP24 PR④：Push用のService Worker（ProductUI/push-worker.js）。認証不要・秘密を含まない固定の静的ファイル。
        // 拡張子なしの経路で配る（製品の .js 遮断を通すため。Program.cs は変更しない）。scope は /sem-push/ だけ許可し、キャッシュさせずブラウザーが常に更新確認できるようにする。
        var worker = Path.Combine(app.Environment.ContentRootPath, "ProductUI", "push-worker.js");
        app.MapGet(WorkerPath, (HttpContext c) =>
        {
            if (!File.Exists(worker)) return Results.NotFound();
            c.Response.Headers.CacheControl = "no-cache";
            c.Response.Headers["X-Content-Type-Options"] = "nosniff";
            c.Response.Headers["Service-Worker-Allowed"] = WorkerScope;
            return Results.File(worker, "text/javascript; charset=utf-8");
        });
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
        app.MapPost("/api/ui/push/current/unregister", async (HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Unregister(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/push/current/release", async (HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Release(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    internal static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    internal static bool UserAllowed(HttpContext c, AccountPasskeySession s, string kind, Func<EventAdminOptions, int> limit)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("push-" + kind + ":" + s.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), limit(o), o.Window);
    }

    internal static async Task WriteInvalid(HttpContext c, string code)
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
    internal static async Task Post<T>(HttpContext c, IAntiforgery antiforgery, AuthenticationSettings settings, string kind, Func<EventAdminOptions, int> limit,
        Func<JsonElement, T> parse, Func<AccountPasskeySession, T, Task> run)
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
            T input;
            try { input = parse(document.RootElement); }
            catch (PushDeviceInputException e) { await WriteInvalid(c, e.Code); return; }
            await run(session, input);
        }
    }

    static Task Status(HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        Post(c, antiforgery, settings, "status", static o => o.PushStatusUserPermitLimit, PushDeviceRules.Parse, async (session, input) =>
        {
            var r = await service.StatusAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok: await c.Response.WriteAsJsonAsync(new { state = r.Bound ? "bound" : "unbound" }, c.RequestAborted); break;
                case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        });

    /// <summary>登録した購読を、アクセスのあった端末（種類・ブラウザー・OSの分類）へ紐付ける。端末の一覧にプッシュの状況を出すためだけに使う。失敗しても登録は取り消さない。</summary>
    static async Task LinkAccessDevice(HttpContext c, string userId, string endpoint)
    {
        try
        {
            var info = DeviceClassifier.Classify(c.Request.Headers.UserAgent.ToString());
            var db = c.RequestServices.GetRequiredService<ApplicationDbContext>();
            var deviceId = await db.AccountDevices.AsNoTracking().Where(d => d.UserId == userId && d.DeviceClass == info.DeviceClass && d.Browser == info.Browser && d.Os == info.Os)
                .Select(d => d.Id).FirstOrDefaultAsync(c.RequestAborted);
            if (deviceId is null) return;
            await db.PushDevices.Where(p => p.Endpoint == endpoint && p.UserId == userId).ExecuteUpdateAsync(u => u.SetProperty(p => p.AccountDeviceId, deviceId), c.RequestAborted);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // 紐付けは表示のためだけ。失敗しても登録は成功のまま（ログへは何も書かない）。
        }
    }

    static Task Register(HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        Post(c, antiforgery, settings, "register", static o => o.PushRegisterUserPermitLimit, PushDeviceRules.Parse, async (session, input) =>
        {
            var r = await service.RegisterAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok: await LinkAccessDevice(c, session.UserId, input.Endpoint); await c.Response.WriteAsJsonAsync(new { state = "bound" }, c.RequestAborted); break;
                case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case EventAdminStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = r.Code == "limit" ? LimitConflict : BindingConflict, code = r.Code }, c.RequestAborted);
                    break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        });

    // 解除・release：削除の有無・対象の存在は区別せず、成功は常に同一の {state:"unbound"}。
    static async Task Removed(HttpContext c, EventAdminStatus status)
    {
        switch (status)
        {
            case EventAdminStatus.Ok: await c.Response.WriteAsJsonAsync(new { state = "unbound" }, c.RequestAborted); break;
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
        }
    }

    static Task Unregister(HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        Post(c, antiforgery, settings, "unregister", static o => o.PushUnregisterUserPermitLimit, PushDeviceRules.ParseEndpoint,
            async (session, endpoint) => await Removed(c, await service.UnregisterAsync(session, endpoint, c.RequestAborted)));

    static Task Release(HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        Post(c, antiforgery, settings, "release", static o => o.PushReleaseUserPermitLimit, PushDeviceRules.Parse,
            async (session, input) => await Removed(c, await service.ReleaseAsync(session, input, c.RequestAborted)));
}
