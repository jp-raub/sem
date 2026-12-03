using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 担当管理者（または全体管理者）による演奏枠の解除・観覧申込みの削除API（WP16 PR③）。実認証モード（<c>MapSemEventOverview</c> 経由）だけに登録され、demoには存在しない。
/// 対象イベントはURLのIDで、非担当・不明は区別せず同じ本文の404。入力検査（400）より先に権限を確認するため、権限の無い利用者へ項目の検査結果は返さない。
/// 応答には名前・メール・理由を含めない（項目別の結果と件数だけ）。エラーは固定語のcodeだけで、入力値・例外本文・SQLは返さずログにも出さない。
/// </summary>
public static class EventReleaseEndpoints
{
    public const int BodyLimit = 32 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、登録を解除する権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "解除できませんでした。時間をおいて再度お試しください。";
    const string Unprocessable = "保存済みデータを表示できません。管理者へ確認してください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。イベントを開き直して確認してください。";
    const string AssignmentChanged = "登録の状況が変わっています。最新の内容を読み込み直して確認してください。";

    public static void MapSemEventRelease(this WebApplication app)
    {
        app.MapPost("/api/ui/events/{id}/releases", async (HttpContext c, string id, EventReleaseService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Release(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    /// <summary>権限・状態の判定結果を応答へ変換する。true なら応答済み。</summary>
    static async Task<bool> Reject(HttpContext c, EventReleaseStatus status)
    {
        switch (status)
        {
            case EventReleaseStatus.Ok: return false;
            case EventReleaseStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventReleaseStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            case EventReleaseStatus.Unprocessable: await Error(c, StatusCodes.Status422UnprocessableEntity, Unprocessable); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static bool UserAllowed(HttpContext c, AccountPasskeySession s)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-release:" + s.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.ReleaseUserPermitLimit, o.Window);
    }

    static async Task Release(HttpContext c, string id, EventReleaseService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            if (!UserAllowed(c, session)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
            EventReleaseInput input;
            try { input = EventReleaseRules.Parse(document.RootElement); }
            catch (EventReleaseInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; } // 変換できない文字列（孤立サロゲート等）
            var r = await service.ReleaseAsync(session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventReleaseStatus.Ok:
                    await c.Response.WriteAsJsonAsync(new
                    {
                        operationId = input.OperationId,
                        results = r.Items!.Select(x => x.Kind == "slot"
                            ? (object)new { kind = x.Kind, slotId = x.SlotId, status = x.Status }
                            : new { kind = x.Kind, userId = x.UserId, status = x.Status }),
                        released = r.Released,
                        removed = r.Removed
                    }, c.RequestAborted);
                    break;
                case EventReleaseStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    if (r.Code == "operationId") await c.Response.WriteAsJsonAsync(new { error = OperationConflict, code = r.Code }, c.RequestAborted);
                    else await c.Response.WriteAsJsonAsync(new { error = AssignmentChanged, code = r.Code, slotIds = r.SlotIds }, c.RequestAborted);
                    break;
                default: await Reject(c, r.Status); break;
            }
        }
    }
}
