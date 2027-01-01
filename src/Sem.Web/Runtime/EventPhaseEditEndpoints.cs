using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 担当管理者（または全体管理者）によるフェーズ管理API（WP10 PR①）。実認証モード（<c>MapSemEventOverview</c> 経由）だけに登録され、demoには存在しない。
/// 対象イベントはURLのIDで、非担当・不明は区別せず同じ本文の404。入力検査（400）より先に権限を確認するため、権限の無い利用者へ項目の検査結果は返さない。
/// 新しいフェーズのIDはサーバーが生成し、クライアントから受けない（新規は <c>key</c> で指す）。
/// </summary>
public static class EventPhaseEditEndpoints
{
    public const int BodyLimit = 64 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、フェーズを編集する権限がありません。";
    const string Unprocessable = "保存済みのフェーズを確認できないため保存できません。管理者へ確認してください。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string VersionConflict = "フェーズは他の操作で更新されています。最新の内容を読み込み直して確認してください。";
    const string ActiveConflict = "有効なフェーズは削除できません。先に有効なフェーズを切り替えてください。";
    const string PublishedConflict = "一度公開したイベントは、非表示に戻せません（取り消せるのは全体管理者だけです）。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。フェーズの内容を確認してから開き直してください。";

    public static void MapSemEventPhases(this WebApplication app)
    {
        app.MapGet("/api/ui/events/{id}/phases/editor", async (HttpContext c, string id, EventPhaseEditService service) =>
        {
            try { await Editor(c, id, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost("/api/ui/events/{id}/phases", async (HttpContext c, string id, EventPhaseEditService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    /// <summary>権限・状態の判定結果を応答へ変換する。true なら応答済み。</summary>
    static async Task<bool> Reject(HttpContext c, EventPhaseStatus status)
    {
        switch (status)
        {
            case EventPhaseStatus.Ok: return false;
            case EventPhaseStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventPhaseStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            case EventPhaseStatus.Unprocessable: await Error(c, StatusCodes.Status422UnprocessableEntity, Unprocessable); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static object Dto(EventPhaseState s, bool canUnpublish) => new
    {
        phases = s.Phases.Select(p => new { id = p.Id, kind = p.Kind, name = p.Name, maxPicks = p.MaxPicks, activateAt = p.ActivateAt, deactivateAt = p.DeactivateAt, sortOrder = p.SortOrder }),
        mode = s.Mode, activeId = s.ActiveId, effectiveId = s.EffectiveId, phaseVersion = s.PhaseVersion, canUnpublish, viewAfterRecruitment = s.ViewAfterRecruitment
    };

    static async Task Editor(HttpContext c, string id, EventPhaseEditService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await service.ReadAsync(session, id, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(Dto(r.State!, await service.IsGlobalAdminAsync(session.UserId, c.RequestAborted)), c.RequestAborted);
    }

    static async Task Save(HttpContext c, string id, EventPhaseEditService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-phase-save:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.PhaseSaveUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
            EventPhaseSaveInput input;
            try { input = EventPhaseEditRules.Parse(document.RootElement); }
            catch (EventPhaseInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; } // 変換できない文字列（孤立サロゲート等）
            var r = await service.SaveAsync(session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventPhaseStatus.Ok: await c.Response.WriteAsJsonAsync(Dto(r.State!, await service.IsGlobalAdminAsync(session.UserId, c.RequestAborted)), c.RequestAborted); break;
                case EventPhaseStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(r.Code switch
                    {
                        "operationId" => new { error = OperationConflict, code = (string?)r.Code, currentVersion = (string?)null },
                        "active-phase" => new { error = ActiveConflict, code = (string?)r.Code, currentVersion = (string?)null },
                        "publishedAdminOnly" => new { error = "公開の取り消しは、全体管理者だけができます。", code = (string?)r.Code, currentVersion = (string?)null },
                        "published" => new { error = PublishedConflict, code = (string?)r.Code, currentVersion = (string?)null },
                        _ => new { error = VersionConflict, code = (string?)r.Code, currentVersion = r.CurrentVersion }
                    }, c.RequestAborted);
                    break;
                case EventPhaseStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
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
