using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 手動バックアップのAPI（PR5。UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// <c>GET /api/ui/admin/backup-runs</c>＝{state（disabled／idle／running）, cooldownRemainingSeconds, lastManual（null または {result, at, name, bytes, seconds}）}、
/// <c>POST /api/ui/admin/backup-runs</c>＝{operationId} → 200 completed（ok）／202 running／409 busy／429 cooldown／503 disabled・unavailable／500 failed。
/// 全体管理者、またはいずれかのイベントの担当管理者（一般は403、未認証は401、限定セッションは403）。削除APIは無い。権限は入力検査（400）より先に確認する。
/// 応答・監査は固定語・時刻・バイト数・所要秒・手動の名前形式の名前だけで、パス・例外本文・利用者・操作番号を含めない。成功（ok）は検証済みのときだけ。
/// </summary>
public static class BackupManualEndpoints
{
    public const string Route = "/api/ui/admin/backup-runs";
    public const int BodyLimit = 512;
    const string Unauthenticated = "ログインしてください。";
    const string NotAdmin = "手動でバックアップを取れるのは管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "バックアップを作成できませんでした。時間をおいて再度お試しください。";
    const string Busy = "別のバックアップを実行中です。終わってから再度お試しください。";
    const string Cooldown = "前回の手動バックアップから10分たってから実行できます。";
    const string Disabled = "バックアップ先が設定されていません。";
    const string Unavailable = "バックアップ先を使用できません。";

    public static void MapSemBackupManual(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, BackupManualStore store, BackupManualCoordinator coordinator) =>
        {
            try { await Read(c, store, coordinator); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.BackupStatePolicy);
        app.MapPost(Route, async (HttpContext c, BackupManualStore store, BackupManualCoordinator coordinator, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Run(c, store, coordinator, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task<bool> Reject(HttpContext c, EventAdminStatus status)
    {
        switch (status)
        {
            case EventAdminStatus.Ok: return false;
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static bool UserAllowed(HttpContext c, AccountPasskeySession s, string kind)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("backup-manual-" + kind + ":" + s.UserId,
            c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.BackupManualUserPermitLimit, o.Window);
    }

    static object LastBody(BackupManualRun? r) => r is null ? null! : new { result = r.Result, at = r.At, name = r.Name, bytes = r.Bytes, seconds = r.Seconds };

    static async Task Read(HttpContext c, BackupManualStore store, BackupManualCoordinator coordinator)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        if (!UserAllowed(c, session, "read")) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        if (await Reject(c, await store.AuthorizeAsync(session, c.RequestAborted))) return;
        BackupManualStatus status;
        try { status = await coordinator.StatusAsync(store, c.RequestAborted); }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) { await Error(c, StatusCodes.Status500InternalServerError, Failed); return; }
        await c.Response.WriteAsJsonAsync(new { state = status.State, cooldownRemainingSeconds = status.CooldownRemainingSeconds, lastManual = LastBody(status.LastManual) }, c.RequestAborted);
    }

    static async Task Run(HttpContext c, BackupManualStore store, BackupManualCoordinator coordinator, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            if (!UserAllowed(c, session, "run")) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限を確認する（非管理者へ項目の検査結果を返さない）。
            if (await Reject(c, await store.AuthorizeAsync(session, c.RequestAborted))) return;
            BackupManualInput input;
            try { input = BackupManualRules.Parse(document.RootElement); }
            catch (BackupManualInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await coordinator.RequestAsync(store, session.UserId, input, c.RequestAborted);
            switch (r.Kind)
            {
                case BackupManualKind.Completed when r.Run is { Result: "ok" } run:
                    await c.Response.WriteAsJsonAsync(new { state = "completed", result = run.Result, at = run.At, name = run.Name, bytes = run.Bytes, seconds = run.Seconds }, c.RequestAborted);
                    break;
                case BackupManualKind.Completed:
                    // 失敗を成功として返さない。固定語（段階）だけ。
                    await Write(c, r.Run!.Result == "unavailable" ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status500InternalServerError,
                        new { error = r.Run.Result == "unavailable" ? Unavailable : Failed, code = r.Run.Result, state = "failed", result = r.Run.Result, at = r.Run.At });
                    break;
                case BackupManualKind.Running:
                    await Write(c, StatusCodes.Status202Accepted, new { state = "running" });
                    break;
                case BackupManualKind.Busy: await Write(c, StatusCodes.Status409Conflict, new { error = Busy, code = "busy" }); break;
                case BackupManualKind.Cooldown: await Write(c, StatusCodes.Status429TooManyRequests, new { error = Cooldown, code = "cooldown", retryAfterSeconds = r.RetryAfterSeconds }); break;
                case BackupManualKind.Disabled: await Write(c, StatusCodes.Status503ServiceUnavailable, new { error = Disabled, code = "disabled" }); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }

    static async Task Write(HttpContext c, int status, object body)
    {
        c.Response.StatusCode = status;
        await c.Response.WriteAsJsonAsync(body, c.RequestAborted);
    }

    /// <summary>項目別の固定コードだけを返す。入力値・例外本文は含めない。</summary>
    static Task WriteInvalid(HttpContext c, string code) => Write(c, StatusCodes.Status400BadRequest, new { error = JsonPostBoundary.InvalidInput, code });
}
