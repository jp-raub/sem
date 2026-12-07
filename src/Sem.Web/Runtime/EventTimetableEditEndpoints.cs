using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 担当管理者（または全体管理者）によるタイムテーブル編集API（WP12 PR①）。実認証モード（<c>MapSemEventOverview</c> 経由）だけに登録され、demoには存在しない。
/// 対象イベントはURLのIDで、非担当・不明は区別せず同じ本文の404。入力検査（400）より先に権限を確認するため、権限の無い利用者へ項目の検査結果は返さない。
/// 新しい行のIDはサーバーが生成し、クライアントから受けない（新規は <c>key</c> で指す）。応答に登録者のID・名前は含めない。
/// </summary>
public static class EventTimetableEditEndpoints
{
    public const int BodyLimit = 256 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、タイムテーブルを編集する権限がありません。";
    const string Unprocessable = "保存済みのタイムテーブルを確認できないため保存できません。管理者へ確認してください。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string VersionConflict = "タイムテーブルは他の操作で更新されています。最新の内容を読み込み直して確認してください。";
    const string RegisteredPart = "登録者がいるパートはOFFにできません。先に登録を解除してください。";
    const string RegisteredSong = "登録者がいる曲は、理由を付けないと削除できません。最新の内容を読み込み直して確認してください。";
    const string AssignmentChanged = "登録の状況が画面と変わっていたため、何も削除・解除していません。最新の内容を読み込み直して確認してください。";
    const string ProgressStarted = "当日進行が始まっているため、タイムテーブルは変更できません。";
    const string NotAllowedPhase = "取り込めるのは非表示のフェーズのときだけです。フェーズを非表示へ戻してからお試しください。";
    const string NotAllowedHistory = "このイベントは、参加受付や登録などの履歴があるため取り込めません。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。タイムテーブルの内容を確認してから開き直してください。";

    public static void MapSemEventTimetable(this WebApplication app)
    {
        app.MapGet("/api/ui/events/{id}/timetable/editor", async (HttpContext c, string id, EventTimetableEditService service) =>
        {
            try { await Editor(c, id, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost("/api/ui/events/{id}/timetable", async (HttpContext c, string id, EventTimetableEditService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapSemEventTimetableImport(); // 取込のプレビュー（WP21 PR①）。同じく実認証モードだけ
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    /// <summary>権限・状態の判定結果を応答へ変換する。true なら応答済み。</summary>
    static async Task<bool> Reject(HttpContext c, EventTimetableStatus status)
    {
        switch (status)
        {
            case EventTimetableStatus.Ok: return false;
            case EventTimetableStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventTimetableStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            case EventTimetableStatus.Unprocessable: await Error(c, StatusCodes.Status422UnprocessableEntity, Unprocessable); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static string Utc(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    static object Dto(EventTimetableState s) => new
    {
        scheduledDate = s.ScheduledDate,
        opensAt = s.OpensAt,
        settings = new
        {
            plannedEndAt = s.Settings.PlannedEndAt, defaultPrepSeconds = s.Settings.DefaultPrepSeconds, clockFormat = s.Settings.ClockFormat,
            durationFormat = s.Settings.DurationFormat, roundStarts = s.Settings.RoundStarts, songIcon = s.Settings.SongIcon
        },
        rows = s.Rows.Select(r => r.Kind == "Song"
            ? (object)new { id = r.Id, kind = r.Kind, title = r.Title, artist = r.Artist, performanceSeconds = r.Seconds, prepSeconds = r.PrepSeconds, icon = r.Icon,
                parts = r.Parts.Select(p => new { id = p.Id, definitionId = p.DefinitionId, registered = p.Registered }) }
            : new { id = r.Id, kind = r.Kind, title = r.Title, durationSeconds = r.Seconds }),
        definitions = s.Definitions.Select(d => new { id = d.Id, name = d.Name, category = d.Category }),
        // サーバー計算済みの行（開場行を含む）。TimetableCalculator.Calculate の結果で、詳細読取と同じ値。
        timetable = s.Calculated.Rows.Select(r => new
        {
            id = r.Id, kind = r.Kind, title = r.Title, artist = r.Artist, icon = r.Icon, prepStart = r.PrepStart is { } p ? Utc(p) : null, start = Utc(r.Start), end = Utc(r.End),
            lengthSeconds = r.LengthSeconds, prepSeconds = r.ConfiguredPrepSeconds
        }),
        endsAt = Utc(s.Calculated.End),
        overrunSeconds = s.Calculated.OverrunSeconds,
        timetableVersion = s.Version
    };

    static async Task Editor(HttpContext c, string id, EventTimetableEditService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await service.ReadAsync(session, id, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(Dto(r.State!), c.RequestAborted);
    }

    static async Task Save(HttpContext c, string id, EventTimetableEditService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-timetable-save:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.TimetableSaveUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
            EventTimetableSaveInput input;
            try { input = EventTimetableEditRules.Parse(document.RootElement); }
            catch (EventTimetableInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; } // 変換できない文字列（孤立サロゲート等）
            var r = await service.SaveAsync(session, id, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventTimetableStatus.Ok: await c.Response.WriteAsJsonAsync(Dto(r.State!), c.RequestAborted); break;
                case EventTimetableStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    if (r.Code == "importNotAllowed")
                    {
                        await c.Response.WriteAsJsonAsync(new { error = r.Reason == EventImportEligibility.Phase ? NotAllowedPhase : NotAllowedHistory, code = "importNotAllowed", reason = r.Reason }, c.RequestAborted);
                        break;
                    }
                    await c.Response.WriteAsJsonAsync(r.Code switch
                    {
                        "operationId" => new { error = OperationConflict, code = (string?)r.Code, currentVersion = (string?)null },
                        "progressStarted" => new { error = ProgressStarted, code = (string?)r.Code, currentVersion = (string?)null },
                        "registered-part" => new { error = RegisteredPart, code = (string?)r.Code, currentVersion = (string?)null },
                        "assignmentChanged" => new { error = AssignmentChanged, code = (string?)r.Code, currentVersion = (string?)null },
                        "registered-song" => new { error = RegisteredSong, code = (string?)r.Code, currentVersion = (string?)null },
                        _ => new { error = VersionConflict, code = (string?)r.Code, currentVersion = r.CurrentVersion }
                    }, c.RequestAborted);
                    break;
                case EventTimetableStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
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
