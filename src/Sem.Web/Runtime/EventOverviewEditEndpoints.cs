using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 担当管理者（または全体管理者）によるイベント概要の保存API（WP09 PR②）。実認証モード（<c>MapSemEventOverview</c> 経由）だけに登録され、demoには存在しない。
/// 対象イベントはURLのIDで、非担当・不明は区別せず404。入力検査（400）より先に権限を確認するため、権限の無い利用者へ項目の検査結果は返さない。
/// 現在の保存値と版は既存の編集用読取（<c>GET /api/ui/events/{id}/overview/editor</c> の version・themeVersion）が返す。
/// </summary>
public static class EventOverviewEditEndpoints
{
    // 概要10万字（UTF-8で最大約400KB、JSONのエスケープを含めても収まる）＋他の項目。
    public const int BodyLimit = 768 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string Forbidden = "この操作はこのログイン状態では使用できません。";
    const string NotFound = "イベントがないか、概要を編集する権限がありません。";
    const string Unprocessable = "保存済みのイベントを確認できないため保存できません。管理者へ確認してください。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string ProgressStarted = "当日進行が始まっているため、開始日時・開場日時は変更できません。";
    const string Conflict = "概要は他の操作で更新されています。最新の内容を読み込み直して確認してください。";

    public static void MapSemEventOverviewEdit(this WebApplication app) =>
        app.MapPost("/api/ui/events/{id}/overview", async (HttpContext c, string id, EventOverviewEditService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    /// <summary>権限の判定結果を応答へ変換する。true なら応答済み。</summary>
    static async Task<bool> Reject(HttpContext c, EventOverviewSaveStatus status)
    {
        switch (status)
        {
            case EventOverviewSaveStatus.Ok: return false;
            case EventOverviewSaveStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventOverviewSaveStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, Forbidden); return true;
            case EventOverviewSaveStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            case EventOverviewSaveStatus.Unprocessable: await Error(c, StatusCodes.Status422UnprocessableEntity, Unprocessable); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static async Task Save(HttpContext c, string id, EventOverviewEditService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-overview-save:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.OverviewSaveUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404。権限の無い利用者へ項目の検査結果を返さない）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
            EventOverviewSaveInput input;
            try { input = EventOverviewEditRules.Parse(document.RootElement); }
            catch (EventOverviewInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; } // 変換できない文字列（孤立サロゲート等）
            var r = await service.SaveAsync(session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventOverviewSaveStatus.Ok:
                    var s = r.Saved!;
                    await c.Response.WriteAsJsonAsync(new
                    {
                        version = s.Version, themeVersion = s.ThemeVersion, title = s.Title, scheduledDate = s.ScheduledDate, opensAt = s.OpensAt, location = s.Location,
                        locationUrl = s.LocationUrl, icon = s.Icon, capacity = s.Capacity, descriptionFormat = s.DescriptionFormat, description = s.Description,
                        announcementMessage = s.AnnouncementMessage, themeId = s.ThemeId, mode = s.Mode, selfReleaseAllowed = s.SelfReleaseAllowed, waitlistEnabled = s.WaitlistEnabled, waitlistDeadline = s.WaitlistDeadline
                    }, c.RequestAborted);
                    break;
                case EventOverviewSaveStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    if (r.Code == "progressStarted") { await c.Response.WriteAsJsonAsync(new { error = ProgressStarted, code = r.Code }, c.RequestAborted); break; }
                    await c.Response.WriteAsJsonAsync(new { error = Conflict, currentVersion = r.CurrentVersion, currentThemeVersion = r.CurrentThemeVersion }, c.RequestAborted);
                    break;
                case EventOverviewSaveStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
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
