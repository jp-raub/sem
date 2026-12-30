using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// チェックイン項目（受付時に参加者へ示す確認・対応事項）のAPI（受付の接続書⑪）。実認証モード（<c>MapSemEventOverview</c> 経由）だけに登録され、demoには存在しない。
/// <list type="bullet">
/// <item><c>GET／POST /api/ui/events/{id}/checkin-items</c>：イベントの項目の編集（担当管理者・全体管理者。非担当・不明は同じ404）。</item>
/// <item><c>GET／POST /api/ui/checkin-item-presets</c>：新規イベントの既定値（全体管理者だけ。一般・担当管理者は403）。</item>
/// <item><c>GET／POST /api/ui/events/{id}/checkin-confirmation</c>：参加者本人の確認（管理者の読取の後に促す。未確認でも受付は止めない）。</item>
/// <item><c>GET /api/ui/events/{id}/checkin-confirmations</c>：管理者向けの確認状況（ユーザーIDと時刻だけ）。</item>
/// </list>
/// 権限は入力検査（400）より先に確認する。エラーは固定語のcodeだけで、入力値・例外本文は返さない。
/// </summary>
public static class CheckinItemEndpoints
{
    public const int BodyLimit = 16 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、この操作の権限がありません。";
    const string NotAdmin = "チェックイン項目の既定値を管理できるのは全体管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "処理できませんでした。時間をおいて再度お試しください。";
    const string VersionConflict = "チェックイン項目は他の操作で更新されています。最新の内容を読み込み直して確認してください。";
    const string NotRequested = "管理者がチェックイン情報を確認したあとに、確認できます。";
    const string ItemsChanged = "チェックイン項目が更新されました。内容を読み直してください。";
    const string NoItems = "確認する項目がありません。";

    public static void MapSemCheckinItems(this WebApplication app)
    {
        app.MapGet("/api/ui/events/{id}/checkin-items", (HttpContext c, string id, CheckinItemService s) => Guard(c, () => ReadEvent(c, id, s))).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost("/api/ui/events/{id}/checkin-items", (HttpContext c, string id, CheckinItemService s, IAntiforgery a, AuthenticationSettings st) => Guard(c, () => SaveEvent(c, id, s, a, st))).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapGet("/api/ui/checkin-item-presets", (HttpContext c, CheckinItemService s) => Guard(c, () => ReadPreset(c, s))).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/checkin-item-presets", (HttpContext c, CheckinItemService s, IAntiforgery a, AuthenticationSettings st) => Guard(c, () => SavePreset(c, s, a, st))).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapGet("/api/ui/events/{id}/checkin-confirmation", (HttpContext c, string id, CheckinItemService s) => Guard(c, () => ReadConfirmation(c, id, s))).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost("/api/ui/events/{id}/checkin-confirmation", (HttpContext c, string id, CheckinItemService s, IAntiforgery a, AuthenticationSettings st) => Guard(c, () => Confirm(c, id, s, a, st))).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapGet("/api/ui/events/{id}/checkin-confirmations", (HttpContext c, string id, CheckinItemService s) => Guard(c, () => ListConfirmations(c, id, s))).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
    }

    static async Task Guard(HttpContext c, Func<Task> body)
    {
        try { await body(); }
        catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task<bool> Reject(HttpContext c, CheckinItemStatus status)
    {
        switch (status)
        {
            case CheckinItemStatus.Ok: return false;
            case CheckinItemStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case CheckinItemStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); return true;
            case CheckinItemStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static object Dto(CheckinItemState s) => new { version = s.Version, items = s.Items.Select(i => new { id = i.Id, text = i.Text }) };

    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    // 本文なしのGETの共通検査。応答済みなら false。
    static async Task<AccountPasskeySession?> ReadBoundary(HttpContext c)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return null; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return null; }
        return await ProfileEditEndpoints.Session(c);
    }

    static bool Allowed(HttpContext c, AccountPasskeySession s, string kind, int limit)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("checkin-items-" + kind + ":" + s.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), limit, o.Window);
    }

    static async Task ReadEvent(HttpContext c, string id, CheckinItemService service)
    {
        if (await ReadBoundary(c) is not { } session) return;
        var r = await service.ReadEventAsync(session, id, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(Dto(r.State!), c.RequestAborted);
    }

    static async Task ReadPreset(HttpContext c, CheckinItemService service)
    {
        if (await ReadBoundary(c) is not { } session) return;
        var r = await service.ReadPresetAsync(session, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(Dto(r.State!), c.RequestAborted);
    }

    // 保存の共通部：境界検査 → 本文 → セッション → 流量制限 → 権限 → 入力検査 → 保存。
    static async Task SaveCore(HttpContext c, IAntiforgery antiforgery, AuthenticationSettings settings, string kind,
        Func<AccountPasskeySession, Task<CheckinItemStatus>> authorize, Func<AccountPasskeySession, CheckinItemSaveInput, Task<CheckinItemResult>> save)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException) { await WriteInvalid(c, "body"); return; }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!Allowed(c, session, kind, o.QuestionSaveUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            if (await Reject(c, await authorize(session))) return;
            CheckinItemSaveInput input;
            try { input = CheckinItemRules.Parse(document.RootElement); }
            catch (CheckinItemInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; } // 変換できない文字列（孤立サロゲート等）
            var r = await save(session, input);
            switch (r.Status)
            {
                case CheckinItemStatus.Ok: await c.Response.WriteAsJsonAsync(Dto(r.State!), c.RequestAborted); break;
                case CheckinItemStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = VersionConflict, code = r.Code, currentVersion = r.CurrentVersion }, c.RequestAborted);
                    break;
                case CheckinItemStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    static Task SaveEvent(HttpContext c, string id, CheckinItemService service, IAntiforgery a, AuthenticationSettings st) =>
        SaveCore(c, a, st, "event-save", s => service.AuthorizeEventOnlyAsync(s, id, c.RequestAborted), (s, i) => service.SaveEventAsync(s, id, i, c.RequestAborted));

    static Task SavePreset(HttpContext c, CheckinItemService service, IAntiforgery a, AuthenticationSettings st) =>
        SaveCore(c, a, st, "preset-save", s => service.AuthorizePresetOnlyAsync(s, c.RequestAborted), (s, i) => service.SavePresetAsync(s, i, c.RequestAborted));

    static object ConfirmationDto(CheckinConfirmationState s) => new
    {
        items = s.Items.Select(i => new { id = i.Id, text = i.Text }), itemsHash = s.ItemsHash,
        requested = s.Requested, received = s.Received, confirmed = s.Confirmed, confirmedAt = s.ConfirmedAt
    };

    static async Task ReadConfirmation(HttpContext c, string id, CheckinItemService service)
    {
        if (await ReadBoundary(c) is not { } session) return;
        var r = await service.ReadConfirmationAsync(session, id, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(ConfirmationDto(r.State!), c.RequestAborted);
    }

    static async Task Confirm(HttpContext c, string id, CheckinItemService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, 1024, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException) { await WriteInvalid(c, "body"); return; }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!Allowed(c, session, "confirm", o.QuestionSaveUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            if (await Reject(c, await service.AuthorizeParticipantOnlyAsync(session, id, c.RequestAborted))) return;
            var root = document.RootElement;
            var props = root.ValueKind == JsonValueKind.Object ? root.EnumerateObject().ToArray() : [];
            string? hash = props.Length == 1 && props[0].Name == "itemsHash" && props[0].Value.ValueKind == JsonValueKind.String ? props[0].Value.GetString() : null;
            if (hash is not { Length: 64 } || !hash.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f')) { await WriteInvalid(c, "itemsHash"); return; }
            var r = await service.ConfirmAsync(session, id, hash, c.RequestAborted);
            switch (r.Status)
            {
                case CheckinItemStatus.Ok: await c.Response.WriteAsJsonAsync(ConfirmationDto(r.State!), c.RequestAborted); break;
                case CheckinItemStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new
                    {
                        error = r.Code switch { "notRequested" => NotRequested, "noItems" => NoItems, _ => ItemsChanged },
                        code = r.Code, state = r.Code == "itemsChanged" && r.State is not null ? ConfirmationDto(r.State) : null
                    }, c.RequestAborted);
                    break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    static async Task ListConfirmations(HttpContext c, string id, CheckinItemService service)
    {
        if (await ReadBoundary(c) is not { } session) return;
        var r = await service.ListConfirmationsAsync(session, id, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(new
        {
            itemsHash = r.ItemsHash, items = r.Items!.Select(i => new { id = i.Id, text = i.Text }),
            confirmations = r.Rows!.Select(x => new { userId = x.UserId, confirmedAt = x.ConfirmedAt, current = x.Current })
        }, c.RequestAborted);
    }
}
