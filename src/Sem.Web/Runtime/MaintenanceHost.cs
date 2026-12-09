using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sem.Hosting;

namespace Sem.Web.Runtime;

/// <summary>
/// メンテナンスホスト（docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 2.1・3.3、5.1③）。明示の実認証モードで、起動時に未適用のmigrationが
/// あるときだけ立てる最小のWebホスト。通常のサービス登録（認証・業務API・ワーカー）をせず、既存の認証パイプラインも読み込まない（5.2）。
/// 画面は汎用の固定文1枚（QMIG9）、<c>/api/**</c> は 503 <c>{"reason":"maintenance"}</c>、<c>/health/ready</c> は 503 <c>{"status":"migration-*"}</c>。
/// 自動適用が成功したら止めて、同じプロセスで通常起動へ進む。保留・失敗・拒否は lease を持ったまま生存する（プロセスを落とさない）。
/// 管理者向けの保留画面・Webからの実行は後続（PR⑤）。製品の Program.cs と合成の検査ホスト（tests/Sem.Hosting.Checks の MigrationStartupHost.cs）が同じソースを使う。
/// </summary>
internal static class MaintenanceHost
{
    public const string RetryAfterSeconds = "30";
    public const string ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; img-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    /// <summary>汎用メンテナンス画面（固定文。状態・理由・未適用の名前・パス・例外本文を出さない）。採用mockに無い画面なので wwwroot ではなくここに置く。</summary>
    public const string Page = """
<!doctype html><html lang="ja"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="robots" content="noindex"><title>メンテナンス中 — SEM</title>
<style>body{font:16px/1.7 system-ui,sans-serif;margin:0;background:#f4f7f3;color:#193a34}main{max-width:36rem;margin:3rem auto;padding:1rem}section{padding:1.5rem;background:#fff;border:1px solid #cad9d2;border-radius:12px}h1{font-size:1.5rem;margin:0 0 .5rem}p{margin:0;overflow-wrap:anywhere}@media(prefers-color-scheme:dark){body{background:#13221e;color:#e4ede8}section{background:#20322a;border-color:#3a554a}}</style></head>
<body><main><section><h1>メンテナンス中です</h1><p>しばらくお待ちください。時間をおいて再読み込みしてください。</p></section></main></body></html>
""";

    sealed class State(string status) { public volatile string Status = status; }

    /// <summary>
    /// 起動時の判定・自動適用・メンテナンスホストの生存までを行う。戻り値が真なら通常起動へ進む（未適用なし、または自動適用に成功）。
    /// 偽なら終わる：起動を拒否した（<c>SEM_PRODUCT_STARTUP_REJECTED</c>・終了コード1。従来と同じ）か、メンテナンスホストが停止要求で止まった（終了コード0）。
    /// </summary>
    public static async Task<bool> RunStartupAsync(string[] args, MigrationStartup startup, Func<string?, object> version, TextWriter error)
    {
        var plan = await startup.PlanAsync();
        if (plan.Path == MigrationStartupPath.Normal) return true;
        if (plan.Path == MigrationStartupPath.Rejected) return Reject(error);

        var state = new State(plan.Status!);
        WebApplication app;
        try { app = Build(args, state, version); await app.StartAsync(); }
        catch (Exception) { return Reject(error); }
        IDisposable? lease = null;
        try {
            var after = await startup.ApplyAsync();
            if (after.Path == MigrationStartupPath.Normal) {
                // 適用済み（または最新）：メンテナンスホストを止め、同じプロセスで通常起動へ進む。
                // 適用中に停止要求（SIGTERM など）を受けていたら、適用は確定させたまま通常起動へは進まずに終わる（次の起動は最新として通常起動）。
                var stopping = app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested;
                await app.StopAsync();
                return !stopping;
            }
            if (after.Path == MigrationStartupPath.Rejected) { await app.StopAsync(); return Reject(error); }
            state.Status = after.Status!;
            // 保留・失敗・拒否：lease を持ったまま生存する（再起動の繰り返しで起動時保全を積み上げない。運用者コマンドは busy になる）。
            lease = startup.TryHoldLease();
            if (lease is null) { await app.StopAsync(); return Reject(error); }
            await app.WaitForShutdownAsync();
            return false;
        } finally {
            lease?.Dispose();
            await app.DisposeAsync();
        }
    }

    static bool Reject(TextWriter error)
    {
        error.WriteLine("SEM_PRODUCT_STARTUP_REJECTED"); Environment.ExitCode = 1; return false;
    }

    static WebApplication Build(string[] args, State state, Func<string?, object> version)
    {
        var builder = WebApplication.CreateBuilder(args);
        // 配置URL・DB／鍵パスを起動ログや例外へ出さない（製品の実認証モードと同じ）。
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.Use(async (c, next) => {
            c.Response.Headers.CacheControl = "no-store";
            c.Response.Headers.Pragma = "no-cache";
            c.Response.Headers["X-Content-Type-Options"] = "nosniff";
            c.Response.Headers["Content-Security-Policy"] = ContentSecurityPolicy;
            c.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next();
        });
        app.MapGet("/health/live", () => Results.Json(new { status = "live" }));
        app.MapGet("/health/ready", (HttpContext c) => !Probe(c, out _) ? Results.BadRequest() : Results.Json(new { status = state.Status }, statusCode: StatusCodes.Status503ServiceUnavailable));
        app.MapGet("/api/version", (HttpContext c) => Probe(c, out var p) ? Results.Json(version(p)) : Results.BadRequest());
        // それ以外は全て 503（どのメソッドも）。通常APIは固定のJSON、画面は汎用の固定文1枚。
        app.MapFallback("{*path}", async (HttpContext c) => {
            c.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            c.Response.Headers.RetryAfter = RetryAfterSeconds;
            if (c.Request.Path.StartsWithSegments("/api") || !(HttpMethods.IsGet(c.Request.Method) || HttpMethods.IsHead(c.Request.Method))) {
                await c.Response.WriteAsJsonAsync(new { reason = "maintenance" });
                return;
            }
            c.Response.ContentType = "text/html; charset=utf-8";
            await c.Response.WriteAsync(Page);
        });
        return app;
    }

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
