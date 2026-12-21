using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 本人の開始通知（パートごとON/OFF）の保存API（WP24 PR③。UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// <c>POST /api/ui/events/{id}/notifications/starts/{rowId}</c>（rowId＝現在のタイムテーブルの行ID）：本文は <c>{"enabled":true|false}</c> だけ（過不足・型違い・重複は400）。通常セッション（未認証401・用途限定403）の本人だけ。
/// 順序：クエリ → 境界（1KiB・Origin・CSRF）→ セッション → ユーザー別の流量 → 入力検査 → 保存（トランザクション内で再確認）。応答は <c>{enabled, version}</c> だけ。
/// 見えないイベント・不存在・時刻表にないパート・長すぎるIDは区別せず同一の404。Push購読の有無は条件にしない。実Pushの送信はしない。
/// </summary>
public static class StartNotificationEndpoints
{
    public const int BodyLimit = 1024;
    const string Unauthenticated = "ログインしてください。";
    const string Throttled = "時間をおいてお試しください。";
    const string NotFound = "通知の対象が見つかりません。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";

    public static void MapSemStartNotifications(this WebApplication app)
    {
        app.MapPost("/api/ui/events/{id}/notifications/starts/{rowId}", async (HttpContext c, string id, string rowId, StartNotificationService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, id, rowId, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        // 一括設定（T66）：本文は {"mode":"All"|"Mine"} だけ。各曲の設定をその場で書き換える（状態は保存しない）。
        app.MapPost("/api/ui/events/{id}/notifications/starts", async (HttpContext c, string id, StartNotificationService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await SaveBulk(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static bool TryParseMode(JsonElement root, out string mode)
    {
        mode = "";
        if (root.ValueKind != JsonValueKind.Object) return false;
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != 1 || properties[0].Name != "mode" || properties[0].Value.ValueKind != JsonValueKind.String) return false;
        var v = properties[0].Value.GetString();
        if (v is not (StartNotificationService.ModeAll or StartNotificationService.ModeMine)) return false;
        mode = v;
        return true;
    }

    static async Task SaveBulk(HttpContext c, string id, StartNotificationService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException)
        {
            await Error(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput);
            return;
        }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            if (!UserAllowed(c, session)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            if (!TryParseMode(document.RootElement, out var mode)) { await Error(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput); return; }
            if (id.Length is < 1 or > StartNotificationService.EventIdMax) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            var r = await service.SaveBulkAsync(session, id, mode, c.RequestAborted);
            switch (r.Status)
            {
                case StartPreferenceStatus.Ok: await c.Response.WriteAsJsonAsync(new { mode, parts = r.Parts!.Select(p => new { id = p.Key, enabled = p.Value }) }, c.RequestAborted); break;
                case StartPreferenceStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case StartPreferenceStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static bool UserAllowed(HttpContext c, AccountPasskeySession s)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("push-start:" + s.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.PushStartSaveUserPermitLimit, o.Window);
    }

    // {enabled: bool} だけ。他の項目・重複・型違い（文字列"true"・数値など）は拒否する。
    static bool TryParse(JsonElement root, out bool enabled)
    {
        enabled = false;
        if (root.ValueKind != JsonValueKind.Object) return false;
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != 1 || properties[0].Name != "enabled" || properties[0].Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        enabled = properties[0].Value.GetBoolean();
        return true;
    }

    static async Task Save(HttpContext c, string id, string partId, StartNotificationService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException)
        {
            await Error(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput);
            return;
        }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            if (!UserAllowed(c, session)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            if (!TryParse(document.RootElement, out var enabled)) { await Error(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput); return; }
            // 保存できない長さのIDは存在しないIDと同じ404（形式を区別して見せない。PartIdは保存側のCHECK 1〜100に合わせる）。
            if (id.Length is < 1 or > StartNotificationService.EventIdMax || partId.Length is < 1 or > StartNotificationService.PartIdMax) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            var r = await service.SaveAsync(session, id, partId, enabled, c.RequestAborted);
            switch (r.Status)
            {
                case StartPreferenceStatus.Ok: await c.Response.WriteAsJsonAsync(new { enabled = r.Enabled, version = r.Version }, c.RequestAborted); break;
                case StartPreferenceStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case StartPreferenceStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }
}
