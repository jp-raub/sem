using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 全体管理者によるイベントプリセット（フェーズ・タイムテーブル・イベント設問）の読取と保存。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// 読取は3区画を1回で返す。保存は区画ごと（<c>/phases</c>・<c>/timetable</c>・<c>/questions</c>）で、版は区画ごと。
/// 権限は入力検査（400）より先に確認する（一般利用者・担当管理者は403）。
/// </summary>
public static class EventPresetEndpoints
{
    public const int BodyLimit = 96 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotAdmin = "イベントプリセットを管理できるのは全体管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string VersionConflict = "このプリセットは他の操作で更新されています。開き直して最新の内容を確認してください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。プリセットの内容を確認してから開き直してください。";

    public static void MapSemEventPresets(this WebApplication app)
    {
        app.MapGet("/api/ui/event-presets", async (HttpContext c, EventPresetService service) =>
        {
            try { await Read(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/event-presets/{section}", async (HttpContext c, string section, EventPresetService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, section, service, antiforgery, settings); }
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

    static bool UserAllowed(HttpContext c, AccountPasskeySession s, string kind, int limit)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-preset-" + kind + ":" + s.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), limit, o.Window);
    }

    static object Shape(EventPresetContent r) => new
    {
        phases = new { version = r.PhaseVersion, items = r.Phases.Select(p => new { name = p.Name, maxPicks = p.MaxPicks }) },
        timetable = new { version = r.TimetableVersion, settings = new { defaultPrepSeconds = r.Timetable.DefaultPrepSeconds, roundStarts = r.Timetable.RoundStarts, clockFormat = r.Timetable.ClockFormat, durationFormat = r.Timetable.DurationFormat, songIcon = r.Timetable.SongIcon } },
        questions = new { version = r.QuestionVersion, items = r.Questions.Select(q => new { text = q.Text, type = q.Type, required = q.Required, @public = q.Public, publicText = q.PublicText }) }
    };

    static async Task Read(HttpContext c, EventPresetService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!UserAllowed(c, session, "read", o.EditorUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.ReadAsync(session, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(Shape(r.Content!), c.RequestAborted);
    }

    static async Task Save(HttpContext c, string route, EventPresetService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            // 未ログインを先に401にするため、区画名の検査はログイン確認の後（未知の区画は404）。
            var section = EventPresetRules.SectionOf(route);
            if (section is null) { await Error(c, StatusCodes.Status404NotFound, "見つかりません。"); return; }
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!UserAllowed(c, session, "save", o.EventPresetSaveUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限を確認する（非管理者へ項目の検査結果を返さない）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, c.RequestAborted))) return;
            EventPresetSaveInput input;
            try { input = EventPresetRules.Parse(section, document.RootElement); }
            catch (EventPresetInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.SaveAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok: await c.Response.WriteAsJsonAsync(Shape(r.Content!), c.RequestAborted); break;
                case EventAdminStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(r.Code == "operationId"
                        ? new { error = OperationConflict, code = (string?)r.Code, currentVersion = (long?)null }
                        : new { error = VersionConflict, code = (string?)r.Code, currentVersion = r.CurrentVersion }, c.RequestAborted);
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
