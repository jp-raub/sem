using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// タイムテーブル取込のプレビューAPI（WP21 PR①）。<c>MapSemEventTimetable</c>（実認証モードだけ）から登録され、demoには存在しない。
/// DBへは書かず、外向きの通信もしない。権限は担当管理者または全体管理者で、非担当・不明は区別せず同じ本文の404（入力検査・資格の判定より先）。
/// 入力値・CSVの内容・行の値はエラー文・監査・ログへ出さない（固定語と行番号だけ）。
/// </summary>
public static class EventTimetableImportEndpoints
{
    public const int BodyLimit = 2 * 1024 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、タイムテーブルを取り込む権限がありません。";
    const string Unprocessable = "保存済みのタイムテーブルを確認できないため取り込めません。管理者へ確認してください。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "確認できませんでした。時間をおいて再度お試しください。";
    const string ProgressStarted = "当日進行が始まっているため、タイムテーブルは取り込めません。";
    const string NotAllowedPhase = "取り込めるのは非表示のフェーズのときだけです。フェーズを非表示へ戻してからお試しください。";
    const string NotAllowedHistory = "このイベントは、参加受付や登録などの履歴があるため取り込めません。";

    public static void MapSemEventTimetableImport(this WebApplication app)
    {
        app.MapPost("/api/ui/events/{id}/timetable/import/preview", async (HttpContext c, string id, EventTimetableImportService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Preview(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/events/{id}/timetable/import/sheet-preview", async (HttpContext c, string id, EventTimetableImportService service, IPublicSheetFetcher fetcher, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await SheetPreview(c, id, service, fetcher, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapGet("/api/ui/events/{id}/timetable/import/options", async (HttpContext c, string id, EventTimetableImportService service) =>
        {
            try { await Options(c, id, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    static object Dto(ImportPreview p) => new
    {
        timetableVersion = p.TimetableVersion,
        rows = p.Rows.Select(r => new
        {
            line = r.Line, kind = r.Kind, title = r.Title, status = r.Status, code = r.Code,
            add = r.Add is null ? null : r.Add.Kind == "Song"
                ? (object)new { kind = r.Add.Kind, title = r.Add.Title, artist = r.Add.Artist, performanceSeconds = r.Add.Seconds, prepSeconds = r.Add.PrepSeconds, parts = r.Add.Parts }
                : new { kind = r.Add.Kind, title = r.Add.Title, durationSeconds = r.Add.Seconds }
        }),
        summary = new { add = p.Add, skip = p.Skip, error = p.Error },
        applicable = p.Applicable
    };

    const string SheetDisabled = "公開Spreadsheetの取込は、このサービスでは有効になっていません。CSVを貼り付けてください。";
    const string SheetNotPublic = "Spreadsheetを取得できませんでした。「リンクを知っている全員が閲覧可」に設定されているか確認してください。";
    const string SheetTooLarge = "Spreadsheetが大きすぎます（1MiB以下にしてください）。";
    const string SheetUnreachable = "Spreadsheetへ接続できませんでした。時間をおいて再度お試しください。";
    const string SheetNotCsv = "Spreadsheetの内容をCSVとして読み取れませんでした。";

    /// <summary>公開Spreadsheet URL（T42）。流れ：権限(404)→URL形式(400 url)→無効設定(409 sheetUnavailable)→進行・資格(409)→取得(502 sheetFetch)→CSVと同じ検査・解析。DBは書かず、取得先はIDとgidだけから組み立てる。</summary>
    static async Task SheetPreview(HttpContext c, string id, EventTimetableImportService service, IPublicSheetFetcher fetcher, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, 8 * 1024, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException) { await WriteInvalid(c, "body"); return; }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-timetable-sheet-import:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.SheetImportUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            switch (await service.AuthorizeAsync(session, id, c.RequestAborted))
            {
                case EventImportStatus.Ok: break;
                case EventImportStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return;
                case EventImportStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return;
            }
            string url;
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().ToArray() is not [{ Name: "url", Value.ValueKind: JsonValueKind.String } p]) { await WriteInvalid(c, "body"); return; }
            url = p.Value.GetString()!;
            if (!PublicSheetUrl.TryParse(url, out var sheetId, out var gid)) { await WriteInvalid(c, "url"); return; }
            if (!o.SheetImportEnabled)
            {
                c.Response.StatusCode = StatusCodes.Status409Conflict;
                await c.Response.WriteAsJsonAsync(new { error = SheetDisabled, code = "sheetUnavailable", reason = (string?)null }, c.RequestAborted);
                return;
            }
            var pre = await service.PreflightAsync(session, id, c.RequestAborted);
            if (pre.Status != EventImportStatus.Ok) { await WriteStatus(c, pre); return; }
            var fetched = await fetcher.FetchAsync(sheetId, gid, c.RequestAborted);
            if (fetched.Csv is null)
            {
                c.Response.StatusCode = StatusCodes.Status502BadGateway;
                var reason = fetched.Reason;
                await c.Response.WriteAsJsonAsync(new
                {
                    error = reason switch { SheetFetchResult.NotPublic => SheetNotPublic, SheetFetchResult.TooLarge => SheetTooLarge, SheetFetchResult.NotCsv => SheetNotCsv, _ => SheetUnreachable },
                    code = "sheetFetch", reason = reason is SheetFetchResult.NotPublic or SheetFetchResult.TooLarge or SheetFetchResult.NotCsv ? reason : SheetFetchResult.Unreachable
                }, c.RequestAborted);
                return;
            }
            try { EventTimetableImportRules.CheckText(fetched.Csv); }
            catch (EventTimetableInputException e) { await WriteInvalid(c, e.Code); return; }
            await WriteStatus(c, await service.PreviewAsync(session, id, fetched.Csv, c.RequestAborted));
        }
    }

    static async Task WriteStatus(HttpContext c, EventImportResult r)
    {
        switch (r.Status)
        {
            case EventImportStatus.Ok:
                if (r.Preview is null) await Error(c, StatusCodes.Status500InternalServerError, Failed);
                else await c.Response.WriteAsJsonAsync(Dto(r.Preview), c.RequestAborted);
                break;
            case EventImportStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
            case EventImportStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
            case EventImportStatus.Unprocessable: await Error(c, StatusCodes.Status422UnprocessableEntity, Unprocessable); break;
            case EventImportStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
            case EventImportStatus.Conflict:
                c.Response.StatusCode = StatusCodes.Status409Conflict;
                await c.Response.WriteAsJsonAsync(r.Code == "progressStarted"
                    ? new { error = ProgressStarted, code = "progressStarted", reason = (string?)null }
                    : new { error = r.Reason == EventImportEligibility.Phase ? NotAllowedPhase : NotAllowedHistory, code = "importNotAllowed", reason = r.Reason }, c.RequestAborted);
                break;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
        }
    }

    static async Task Preview(HttpContext c, string id, EventTimetableImportService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-timetable-import:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.TimetableImportUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。
            switch (await service.AuthorizeAsync(session, id, c.RequestAborted))
            {
                case EventImportStatus.Ok: break;
                case EventImportStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return;
                case EventImportStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return;
            }
            string csv;
            try
            {
                csv = ReadCsv(document.RootElement);
                EventTimetableImportRules.CheckText(csv);
            }
            catch (EventTimetableInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "encoding"); return; } // 変換できない文字列（孤立サロゲート等）
            var r = await service.PreviewAsync(session, id, csv, c.RequestAborted);
            switch (r.Status)
            {
                case EventImportStatus.Ok: await c.Response.WriteAsJsonAsync(Dto(r.Preview!), c.RequestAborted); break;
                case EventImportStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case EventImportStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
                case EventImportStatus.Unprocessable: await Error(c, StatusCodes.Status422UnprocessableEntity, Unprocessable); break;
                case EventImportStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
                case EventImportStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(r.Code == "progressStarted"
                        ? new { error = ProgressStarted, code = "progressStarted", reason = (string?)null }
                        : new { error = r.Reason == EventImportEligibility.Phase ? NotAllowedPhase : NotAllowedHistory, code = "importNotAllowed", reason = r.Reason }, c.RequestAborted);
                    break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }

    /// <summary>本文は <c>{"csv": 文字列}</c> だけ（余分な項目・型違いは <c>body</c>）。</summary>
    static string ReadCsv(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new EventTimetableInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != 1 || properties[0].Name != "csv" || properties[0].Value.ValueKind != JsonValueKind.String) throw new EventTimetableInputException("body");
        return properties[0].Value.GetString()!;
    }

    /// <summary>取込モーダルが公開Spreadsheet URLの欄を出すかを決めるための読取（QRQ17＝A）。権限(401/404)だけを見て、取得口の有効／無効（運用者の設定）だけを返す。DBは書かず、Googleへは接続しない。</summary>
    static async Task Options(HttpContext c, string id, EventTimetableImportService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        switch (await service.AuthorizeAsync(session, id, c.RequestAborted))
        {
            case EventImportStatus.Ok: break;
            case EventImportStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return;
            case EventImportStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return;
        }
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        await c.Response.WriteAsJsonAsync(new { sheetImportEnabled = o.SheetImportEnabled }, c.RequestAborted);
    }
}
