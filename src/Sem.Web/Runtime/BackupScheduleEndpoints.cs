using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 日次バックアップの実行時刻設定のAPI（PR3。UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// <c>GET /api/ui/admin/backup-schedule</c>＝{timeOfDayMinutesJst, version, isDefault, updatedAt, defaultTimeOfDayMinutesJst}、
/// <c>POST /api/ui/admin/backup-schedule</c>＝{operationId, expectedVersion, timeOfDayMinutesJst} → 同じ形。
/// 全体管理者だけ（担当管理者・一般は403、未認証は401、限定セッションは403）。権限は入力検査（400）より先に確認する。応答へ入力値・変更者を出さない。
/// </summary>
public static class BackupScheduleEndpoints
{
    public const string Route = "/api/ui/admin/backup-schedule";
    public const int BodyLimit = 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotAdmin = "バックアップの時刻を変更できるのは全体管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string VersionConflict = "バックアップの時刻は他の操作で更新されています。開き直して最新の内容を確認してください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。開き直して最新の内容を確認してください。";

    public static void MapSemBackupSchedule(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, BackupScheduleService service) =>
        {
            try { await Read(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost(Route, async (HttpContext c, BackupScheduleService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, service, antiforgery, settings); }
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
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("backup-schedule-" + kind + ":" + s.UserId,
            c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.BackupScheduleUserPermitLimit, o.Window);
    }

    static object Body(BackupScheduleView v) => new
    {
        timeOfDayMinutesJst = v.TimeOfDayMinutesJst,
        version = v.Version,
        isDefault = v.Version == 0,
        updatedAt = v.UpdatedAt,
        defaultTimeOfDayMinutesJst = BackupScheduleRules.DefaultMinutes
    };

    static async Task Read(HttpContext c, BackupScheduleService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        if (!UserAllowed(c, session, "read")) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.ReadViewAsync(session, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(Body(r.View!), c.RequestAborted);
    }

    static async Task Save(HttpContext c, BackupScheduleService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            if (!UserAllowed(c, session, "save")) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限を確認する（非管理者へ項目の検査結果を返さない）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, c.RequestAborted))) return;
            BackupScheduleInput input;
            try { input = BackupScheduleRules.Parse(document.RootElement); }
            catch (BackupScheduleInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.SaveAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok:
                    await c.Response.WriteAsJsonAsync(Body(r.View!), c.RequestAborted);
                    break;
                case EventAdminStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = r.Code == "operationId" ? OperationConflict : VersionConflict, code = r.Code }, c.RequestAborted);
                    break;
                default: await Reject(c, r.Status); break;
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
