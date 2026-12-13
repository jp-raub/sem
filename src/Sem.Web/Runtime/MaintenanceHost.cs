using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sem.Hosting;

namespace Sem.Web.Runtime;

// MaintenanceAdmin（Linux専用の適用コアを使う）は OperatingSystem.IsLinux() のときだけ作る（null なら呼ばない）。呼び出し箇所の CA1416 はそれで満たす。
#pragma warning disable CA1416

/// <summary>
/// メンテナンスホスト（docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 2.1・3.3、5.1③）。明示の実認証モードで、起動時に未適用のmigrationが
/// あるときだけ立てる最小のWebホスト。通常のサービス登録（認証・業務API・ワーカー）をせず、既存の認証パイプラインも読み込まない（5.2）。
/// 画面は汎用の固定文1枚（QMIG9）、<c>/api/**</c> は 503 <c>{"reason":"maintenance"}</c>、<c>/health/ready</c> は 503 <c>{"status":"migration-*"}</c>。
/// 自動適用が成功したら止めて、同じプロセスで通常起動へ進む。保留・失敗・拒否は lease を持ったまま生存する（プロセスを落とさない）。
/// 特権管理者・全体管理者にだけ、保留画面とWebからの実行API（PR⑤。<see cref="MaintenanceAdmin"/>。W2の最小の認証）を出す。それ以外の人には汎用画面のまま。
/// 生存を始めたら起動ログへ一回限りのコードを出し（<c>maintenanceCode</c>）、コードを知る人にも同じ画面・APIを出す。その間、管理者以外の画面はコードの入力欄を持つ固定の画面。
/// 製品の Program.cs と合成の検査ホスト（tests/Sem.Hosting.Checks の MigrationStartupHost.cs・MigrationWebHost.cs）が同じソースを使う。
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

    /// <summary>/health/ready に出す固定語（migration-*）。保留画面の実行（<see cref="MaintenanceAdmin"/>）が適用中・失敗などへ書き換える。</summary>
    internal sealed class State(string status) { public volatile string Status = status; }

    /// <summary>
    /// 起動時の判定・自動適用・メンテナンスホストの生存までを行う。戻り値が真なら通常起動へ進む（未適用なし、または自動適用に成功）。
    /// 偽なら終わる：起動を拒否した（<c>SEM_PRODUCT_STARTUP_REJECTED</c>・終了コード1。従来と同じ）か、メンテナンスホストが停止要求で止まった（終了コード0）。
    /// </summary>
    /// <param name="stop">検査用：in-process の検査がホストを止める口（製品は渡さない。停止要求は SIGTERM など通常の経路）。</param>
    /// <param name="maintenanceCode">起動ログの一回限りコードの経路を出す（製品は <c>SEM_SETUP_WEB=disabled</c> でなければ真）。</param>
    public static async Task<bool> RunStartupAsync(string[] args, MigrationStartup startup, Func<string?, object> version, TextWriter error, CancellationToken stop = default, bool maintenanceCode = false)
    {
        var plan = await startup.PlanAsync();
        if (plan.Path == MigrationStartupPath.Normal) return true;
        if (plan.Path == MigrationStartupPath.Rejected) return Reject(error);

        var state = new State(plan.Status!);
        var admin = OperatingSystem.IsLinux() ? new MaintenanceAdmin(startup, state, maintenanceCode ? error : null) : null;
        WebApplication app;
        try { app = Build(args, state, version, admin); await app.StartAsync(); }
        catch (Exception) { admin?.Dispose(); return Reject(error); }
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        using var stopping = stop.Register(lifetime.StopApplication);
        IDisposable? lease = null;
        try {
            var after = await startup.ApplyAsync();
            if (after.Path == MigrationStartupPath.Normal) {
                // 適用済み（または最新）：メンテナンスホストを止め、同じプロセスで通常起動へ進む。
                // 適用中に停止要求（SIGTERM など）を受けていたら、適用は確定させたまま通常起動へは進まずに終わる（次の起動は最新として通常起動）。
                var requested = lifetime.ApplicationStopping.IsCancellationRequested;
                await app.StopAsync();
                return !requested;
            }
            if (after.Path == MigrationStartupPath.Rejected) { await app.StopAsync(); return Reject(error); }
            state.Status = after.Status!;
            // 保留画面の判定（読み取り専用）は lease を持つ前に読む（自分の lease があると判定は busy になる）。
            if (admin is not null) await admin.PrepareAsync();
            // 保留・失敗・拒否：lease を持ったまま生存する（再起動の繰り返しで起動時保全を積み上げない。運用者コマンドは busy になる）。
            lease = startup.TryHoldLease();
            if (lease is null) { await app.StopAsync(); return Reject(error); }
            if (admin is null) { await app.WaitForShutdownAsync(); return false; }
            // 以後の lease は保留画面の実行が持つ（Webからの適用の間だけ手放し、失敗したら持ち直す）。
            admin.Hold(lease, lifetime); lease = null;
            admin.StartCode(); // SEM_MAINTENANCE_CODE（コードを含む唯一の行）。起動時の判定・自動適用の間は出さない。
            var shutdown = app.WaitForShutdownAsync();
            if (await Task.WhenAny(shutdown, admin.Applied) == admin.Applied) {
                // Webからの適用に成功：メンテナンスホストを止め、同じプロセスで通常起動へ進む（自動適用の成功と同じ経路。設計 4.4）。
                var requested = lifetime.ApplicationStopping.IsCancellationRequested;
                await app.StopAsync();
                return !requested;
            }
            // 停止要求：実行中の適用は打ち切らずに終わるのを待つ（確定前の中断は次の起動で interrupted として扱われる）。
            await admin.DrainAsync();
            if (admin.LeaseLost) return Reject(error);
            return false;
        } finally {
            lease?.Dispose();
            admin?.Dispose();
            await app.DisposeAsync();
        }
    }

    static bool Reject(TextWriter error)
    {
        error.WriteLine("SEM_PRODUCT_STARTUP_REJECTED"); Environment.ExitCode = 1; return false;
    }

    static WebApplication Build(string[] args, State state, Func<string?, object> version, MaintenanceAdmin? admin)
    {
        var builder = WebApplication.CreateBuilder(args);
        // 配置URL・DB／鍵パスを起動ログや例外へ出さない（製品の実認証モードと同じ）。
        builder.Logging.ClearProviders();
        admin?.AddServices(builder.Services);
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
        // 特権管理者・全体管理者だけの保留画面と実行API（PR⑤）。管理者以外・平文HTTPでは存在を示さない（APIは404、画面は下の汎用画面）。
        admin?.Map(app);
        // それ以外は全て 503（どのメソッドも）。通常APIは固定のJSON、画面は汎用の固定文1枚。
        app.MapFallback("{*path}", async (HttpContext c) => {
            if (admin is not null && (HttpMethods.IsGet(c.Request.Method) || HttpMethods.IsHead(c.Request.Method)) && !c.Request.Path.StartsWithSegments("/api")
                && (await admin.TryScreenAsync(c) || await admin.TryCodeScreenAsync(c))) return;
            c.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            c.Response.Headers.RetryAfter = RetryAfterSeconds;
            if (c.Request.Path.StartsWithSegments("/api") || !(HttpMethods.IsGet(c.Request.Method) || HttpMethods.IsHead(c.Request.Method))) {
                await c.Response.WriteAsJsonAsync(new { reason = "maintenance" });
                return;
            }
            c.Response.ContentType = "text/html; charset=utf-8";
            // 保留の固定語は、画面の準備（判定・lease・コードの発行）より先に出る。その間に開いた画面は自分で読み直す（適用中は付けない）。
            if (admin is { Ready: false } && state.Status != MigrationStartup.Applying) c.Response.Headers["Refresh"] = "3";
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
