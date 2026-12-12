using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sem.Hosting;

namespace Sem.Web.Runtime;

/// <summary>
/// 初期化待ちホスト（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.1・3.2・8章、PR①）。明示の実認証モードで、配置が未初期化
/// （段階A：DBなしで配置が空／段階B：DBはあるが管理者なし）のときだけ立てる最小のWebホスト。メンテナンスホスト（<see cref="MaintenanceHost"/>）と同じく
/// 通常のサービス登録（認証・業務API・ワーカー）をせず、待機中は lease を保持する（運用者コマンドは busy）。
/// <b>PR①は骨組みだけで、作成操作・コード・限定セッションを持たない</b>（PR②〜④）。画面はメンテナンスホストと同じ汎用の固定文1枚（503）、
/// <c>/health/ready</c> は 503 <c>{"status":"setup-pending"}</c>、<c>GET /api/first-setup/state</c> は HTTPS・公開Originの Host の要求にだけ
/// <c>{"stage":"code"}</c>（セッション前の段階語。設計 8章）を返し、それ以外の <c>/api/**</c>・他メソッドは 503 <c>{"reason":"maintenance"}</c>。
/// 初期化済みの配置ではこのホストを立てないので、<c>/api/first-setup/*</c> は存在しない。拒否は <c>SEM_SETUP_UNAVAILABLE reason=&lt;語&gt;</c> を1行加えて従来どおり
/// <c>SEM_PRODUCT_STARTUP_REJECTED</c>。製品の Program.cs と合成の検査（tests/Sem.Hosting.Checks の FirstSetupChecks.cs）が同じソースを使う。
/// </summary>
internal static class FirstSetupHost
{
    public const string StateRoute = "/api/first-setup/state";

    /// <summary>
    /// 判定（<paramref name="plan"/>）から初期化待ちホストの生存までを行う。戻り値が真なら次の起動処理へ進む（この判定が関与しない）。
    /// 偽なら終わる：起動を拒否した（<c>SEM_PRODUCT_STARTUP_REJECTED</c>・終了コード1）か、初期化待ちホストが停止要求で止まった（終了コード0）。
    /// </summary>
    /// <param name="stop">検査用：in-process の検査がホストを止める口（製品は渡さない。停止要求は SIGTERM など通常の経路）。</param>
    public static async Task<bool> RunStartupAsync(string[] args, FirstSetupStartup startup, Func<Task<FirstSetupPlan>> plan, Func<string?, object> version, TextWriter error, CancellationToken stop = default)
    {
        FirstSetupPlan first;
        try { first = await plan(); }
        catch (Exception e) when (e is not OperationCanceledException) { return Reject(error, null); }
        if (first.Path == FirstSetupPath.NotApplicable) return true;
        if (first.Path == FirstSetupPath.Rejected) return Reject(error, first.Reason);

        var stage = first.Stage!.Value;
        var lease = startup.TryHoldLease(stage);
        if (lease is null) return Reject(error, "busy");
        WebApplication? app = null;
        try {
            // lease を取った後に同じ判定をやり直す（TOCTOU）。初期化済みになっていれば lease を手放して既存の起動へ進む。
            var again = startup.RecheckUnderLease(stage);
            if (again.Path == FirstSetupPath.NotApplicable) { lease.Dispose(); lease = null; return true; }
            if (again.Path == FirstSetupPath.Rejected) return Reject(error, again.Reason);
            try { app = Build(args, startup.Product, version); await app.StartAsync(); }
            catch (Exception) { return Reject(error, null); }
            error.WriteLine("SEM_SETUP_WAITING stage=" + again.StageWord);
            var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
            using var stopping = stop.Register(lifetime.StopApplication);
            // PR①は作成操作を持たないので、停止要求まで lease を持ったまま待つだけ（再起動の繰り返しにしない。QSETUP10）。
            await app.WaitForShutdownAsync();
            return false;
        } finally {
            lease?.Dispose();
            if (app is not null) await app.DisposeAsync();
        }
    }

    // 配置の拒否語（固定語）があれば SEM_SETUP_UNAVAILABLE を1行加える（値・パスは出さない）。続けて従来どおりの拒否行。
    static bool Reject(TextWriter error, string? reason)
    {
        if (reason is not null) error.WriteLine("SEM_SETUP_UNAVAILABLE reason=" + reason);
        error.WriteLine("SEM_PRODUCT_STARTUP_REJECTED"); Environment.ExitCode = 1; return false;
    }

    static WebApplication Build(string[] args, ProductSettings product, Func<string?, object> version)
    {
        var builder = WebApplication.CreateBuilder(args);
        // 配置URL・DB／鍵パスを起動ログや例外へ出さない（製品の実認証モードと同じ）。
        builder.Logging.ClearProviders();
        var settings = product.Authentication;
        // 信頼プロキシ1段だけの X-Forwarded-*（MaintenanceAdmin と同じ）。未設定なら接続そのもので判断する。
        builder.Services.Configure<ForwardedHeadersOptions>(o => {
            o.ForwardedHeaders = settings.TrustedProxies.Count == 0 ? ForwardedHeaders.None : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.ForwardLimit = 1;
            o.KnownIPNetworks.Clear(); o.KnownProxies.Clear();
            foreach (var proxy in settings.TrustedProxies) o.KnownProxies.Add(proxy);
        });
        var app = builder.Build();
        app.UseForwardedHeaders();
        app.Use(async (c, next) => {
            c.Response.Headers.CacheControl = "no-store";
            c.Response.Headers.Pragma = "no-cache";
            c.Response.Headers["X-Content-Type-Options"] = "nosniff";
            c.Response.Headers["Content-Security-Policy"] = MaintenanceHost.ContentSecurityPolicy;
            c.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next();
        });
        app.MapGet("/health/live", () => Results.Json(new { status = "live" }));
        app.MapGet("/health/ready", (HttpContext c) => !Probe(c, out _) ? Results.BadRequest() : Results.Json(new { status = FirstSetupStartup.Pending }, statusCode: StatusCodes.Status503ServiceUnavailable));
        app.MapGet("/api/version", (HttpContext c) => Probe(c, out var p) ? Results.Json(version(p)) : Results.BadRequest());
        // 状態（段階語だけ）。HTTPS かつ Host が公開Originの要求だけ（直接の http://…:8080 には存在を示さない。設計 4章）。
        // PR①ではコードもセッションも無いので、セッション前の段階語 code だけを返す（busy-elsewhere 以降は PR②）。
        app.MapGet(StateRoute, (HttpContext c) => {
            if (!SameOrigin(c.Request, settings.PublicOrigin) || c.Request.QueryString.HasValue) return Results.NotFound();
            return Results.Json(new { stage = "code" });
        });
        // それ以外は全て 503（どのメソッドも）。APIは固定のJSON、画面はメンテナンスホストと同じ汎用の固定文1枚（未初期化であることも、パス・理由も出さない）。
        app.MapFallback("{*path}", async (HttpContext c) => {
            c.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            c.Response.Headers.RetryAfter = MaintenanceHost.RetryAfterSeconds;
            if (c.Request.Path.StartsWithSegments("/api") || !(HttpMethods.IsGet(c.Request.Method) || HttpMethods.IsHead(c.Request.Method))) {
                await c.Response.WriteAsJsonAsync(new { reason = "maintenance" });
                return;
            }
            c.Response.ContentType = "text/html; charset=utf-8";
            await c.Response.WriteAsync(MaintenanceHost.Page);
        });
        return app;
    }

    static bool SameOrigin(HttpRequest r, string origin) =>
        r.IsHttps && string.Equals("https://" + r.Host.ToUriComponent(), origin, StringComparison.OrdinalIgnoreCase);

    // Program.cs の /api/version・/health/ready と同じ照合（probe は32桁の16進1つだけ、他のクエリは 400）。
    static bool Probe(HttpContext c, out string? probe)
    {
        probe = null;
        if (c.Request.Query.Keys.Any(k => k != "probe")) return false;
        if (!c.Request.Query.TryGetValue("probe", out var values)) return true;
        if (values.Count != 1 || values[0] is not string value || !Regex.IsMatch(value, "\\A[0-9a-f]{32}\\z")) return false;
        probe = value; return true;
    }
}
