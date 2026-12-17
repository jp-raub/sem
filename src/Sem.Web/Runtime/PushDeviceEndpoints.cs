using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 本人の購読端末の管理API（T40 PR-1）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。通常セッション（用途限定セッションは403）の本人だけ。
/// <c>GET /api/ui/push/devices</c>＝{limit, devices:[{id,current,service,registeredAt,active}]}（本人の行だけ。管理者でも他人の端末は見えない）。
/// <c>POST /api/ui/push/devices/remove</c>＝{id}。本人の行 Id だけを削除。存在しない・他人・既に消えた Id でも同一の {state:"unbound"}（存在を区別させない）。
/// <c>POST /api/ui/push/devices/remove-others</c>＝{}。現在のセッション以外の本人の行をすべて削除し {removed:件数}。
/// 順序・境界は既存の Push 登録系（<see cref="PushEndpoints"/>）と同じ：クエリ → 境界（4KiB・Origin・CSRF）→ セッション → ユーザー別の流量 → 入力検査 → 書込み。
/// 応答・監査・ログへ endpoint・鍵・SessionHash を出さない（エラーは固定語と code だけ）。パスキー再認証は求めない（確定回答 Q67＝A）。
/// 既存の PushEndpoints.cs の固定構成（MapPost 4本）を変えないため、別ファイルに置く。
/// </summary>
public static class PushDeviceEndpoints
{
    const string Unauthenticated = "ログインしてください。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "処理できませんでした。時間をおいて再度お試しください。";

    public static void MapSemPushDevices(this WebApplication app)
    {
        app.MapGet("/api/ui/push/devices", async (HttpContext c, PushDeviceService service) =>
        {
            try { await List(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/push/devices/remove", async (HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Remove(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/push/devices/remove-others", async (HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await RemoveOthers(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static async Task List(HttpContext c, PushDeviceService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await PushEndpoints.Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await PushEndpoints.Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        if (!PushEndpoints.UserAllowed(c, session, "devices", static o => o.PushDeviceListUserPermitLimit)) { await PushEndpoints.Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.ListAsync(session, c.RequestAborted);
        switch (r.Status)
        {
            case EventAdminStatus.Ok:
                await c.Response.WriteAsJsonAsync(new
                {
                    limit = PushDeviceService.DeviceLimit,
                    devices = r.Devices!.Select(d => new { id = d.Id, current = d.Current, service = d.Service, registeredAt = d.RegisteredAt, active = d.Active })
                }, c.RequestAborted);
                break;
            case EventAdminStatus.Unauthorized: await PushEndpoints.Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
            default: await PushEndpoints.Error(c, StatusCodes.Status500InternalServerError, Failed); break;
        }
    }

    // {"id":"<端末Id>"} だけ。端末Idは製品が発行する形（小文字・ハイフン付きのGuid）だけを受け付ける。
    static string ParseId(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new PushDeviceInputException("body");
        string? id = null; var seen = 0;
        foreach (var p in root.EnumerateObject())
        {
            seen++;
            if (p.Name != "id" || seen > 1) throw new PushDeviceInputException("body");
            if (p.Value.ValueKind != JsonValueKind.String) throw new PushDeviceInputException("id");
            id = p.Value.GetString();
        }
        if (id is null) throw new PushDeviceInputException("body");
        if (!Guid.TryParseExact(id, "D", out var guid) || guid.ToString() != id) throw new PushDeviceInputException("id");
        return id;
    }

    // 本文は {} だけ（項目なし）。
    static bool ParseEmpty(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any()) throw new PushDeviceInputException("body");
        return true;
    }

    static Task Remove(HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        PushEndpoints.Post(c, antiforgery, settings, "device-remove", static o => o.PushDeviceRemoveUserPermitLimit, ParseId, async (session, id) =>
        {
            switch (await service.RemoveByIdAsync(session, id, c.RequestAborted))
            {
                case EventAdminStatus.Ok: await c.Response.WriteAsJsonAsync(new { state = "unbound" }, c.RequestAborted); break;
                case EventAdminStatus.Unauthorized: await PushEndpoints.Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                default: await PushEndpoints.Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        });

    static Task RemoveOthers(HttpContext c, PushDeviceService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        PushEndpoints.Post(c, antiforgery, settings, "device-remove-others", static o => o.PushDeviceRemoveOthersUserPermitLimit, ParseEmpty, async (session, _) =>
        {
            var r = await service.RemoveOthersAsync(session, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok: await c.Response.WriteAsJsonAsync(new { removed = r.Removed }, c.RequestAborted); break;
                case EventAdminStatus.Unauthorized: await PushEndpoints.Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                default: await PushEndpoints.Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        });
}
