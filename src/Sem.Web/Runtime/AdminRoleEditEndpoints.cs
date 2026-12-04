using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 全体管理者による全体管理権限の付与・解除API（WP22 PR①。UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// 権限は入力検査（400）より先に確認する（一般利用者・担当管理者は403。資源がイベントでないため404統一は対象外）。応答へ入力値・名前・メール・対象IDを出さない。
/// </summary>
public static class AdminRoleEditEndpoints
{
    public const int BodyLimit = 16 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotAdmin = "権限を変更できるのは全体管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string RoleChanged = "対象の権限が他の操作で更新されています。開き直して最新の内容を確認してください。";
    const string Privileged = "特権アカウントの権限は変更できません。";
    const string NotEligible = "有効でメール確認済み、かつ復旧中でないアカウントだけを全体管理者にできます。";
    const string LastAdmin = "使える全体管理者がいなくなるため保存できません。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。開き直して最新の内容を確認してください。";

    public static void MapSemAdminRoles(this WebApplication app) =>
        app.MapPost("/api/ui/admin/users/roles", async (HttpContext c, AdminRoleEditService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);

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

    static string Message(string? code) => code switch
    {
        "operationId" => OperationConflict, "privileged" => Privileged, "notEligible" => NotEligible, "lastAdmin" => LastAdmin, _ => RoleChanged
    };

    static async Task Save(HttpContext c, AdminRoleEditService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("admin-role-save:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.AdminRoleUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限を確認する（非管理者へ項目の検査結果を返さない）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, c.RequestAborted))) return;
            AdminRoleInput input;
            try { input = AdminRoleEditRules.Parse(document.RootElement); }
            catch (AdminRoleInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; } // 変換できない文字列（孤立サロゲート等）
            var r = await service.SaveAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok:
                    await c.Response.WriteAsJsonAsync(new { users = r.Users!.Select(u => new { id = u.Id, isAdmin = u.IsAdmin }) }, c.RequestAborted);
                    break;
                case EventAdminStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = Message(r.Code), code = r.Code }, c.RequestAborted);
                    break;
                case EventAdminStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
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
