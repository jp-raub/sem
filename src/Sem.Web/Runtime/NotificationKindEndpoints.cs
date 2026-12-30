using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 種類ごとの通知設定（QNT9・36=A）の読取・保存API。実認証モード（<c>MapSemEventCreation</c> 経由）だけ。通常セッションの本人だけで、キーは常にセッションの利用者（他人の設定を指定する入力はない）。
/// <c>GET /api/ui/notification-kinds</c>：<c>{pushUsable, kinds:[{id, category, name, mail, push, mailCanChange, pushCanChange, leadMinutes, savedMail, savedPush, notice, version}]}（mail・push は実効値、savedMail・savedPush は本人が保存した値で、プッシュが使えない間も保持される）</c>（行なしは version 0）。
/// <c>POST /api/ui/notification-kinds/{id}</c>：本文は <c>{expectedVersion, mail, push, leadMinutes}</c> のちょうど4項目（leadMinutes は数値か null）。期待版が違えば409（code=version）。
/// 保存してよい組み合わせは <see cref="NotificationKindRules.IsValidToSave"/>（QNT2：どちらか1つ以上。プッシュのみの種類はメールを保存しない）。応答は更新後の1種類。入力値は反響しない。
/// </summary>
public static class NotificationKindEndpoints
{
    public const string Route = "/api/ui/notification-kinds";
    public const int BodyLimit = 512;
    const string Unauthenticated = "ログインしてください。", Throttled = "時間をおいてお試しください。", Failed = "保存できませんでした。時間をおいて再度お試しください。",
        VersionConflict = "設定は他の操作で更新されています。開き直して最新の状態を確認してください。";
    static readonly string[] Fields = ["expectedVersion", "mail", "push", "leadMinutes"];

    public static void MapSemNotificationKinds(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, NotificationKindService service) =>
        {
            try { await Read(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.NotificationReadPolicy);
        app.MapPost(Route + "/{id}", async (HttpContext c, string id, NotificationKindService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static bool UserAllowed(HttpContext c, AccountPasskeySession s)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("notification-kinds:" + s.UserId,
            c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.NotificationDefaultsUserPermitLimit, o.Window);
    }

    static string CategoryName(NotificationCategory c) => c switch { NotificationCategory.Event => "event", NotificationCategory.Registration => "registration", NotificationCategory.Account => "account", NotificationCategory.Admin => "admin", _ => "service" };

    static object Item(NotificationKindView v) => new
    {
        id = v.Info.Id, category = CategoryName(v.Info.Category), name = v.Info.Name, mail = v.Effective.Mail, push = v.Effective.Push,
        mailCanChange = v.Effective.MailCanChange, pushCanChange = v.Effective.PushCanChange, leadMinutes = v.Effective.LeadMinutes, savedMail = v.Setting.Mail, savedPush = v.Setting.Push, notice = v.Effective.Notice, version = v.Version
    };

    static async Task<bool> Fail(HttpContext c, NotificationKindResult r)
    {
        switch (r.Status)
        {
            case KindSettingStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case KindSettingStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, "見つかりません。"); return true;
            case KindSettingStatus.Invalid: c.Response.StatusCode = StatusCodes.Status400BadRequest; await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code = "setting" }, c.RequestAborted); return true;
            case KindSettingStatus.Conflict: c.Response.StatusCode = StatusCodes.Status409Conflict; await c.Response.WriteAsJsonAsync(new { error = VersionConflict, code = "version" }, c.RequestAborted); return true;
            case KindSettingStatus.Failed: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
            default: return false;
        }
    }

    static async Task Read(HttpContext c, NotificationKindService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        if (!UserAllowed(c, session)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.GetAsync(session, c.RequestAborted);
        if (await Fail(c, r)) return;
        await c.Response.WriteAsJsonAsync(new { pushUsable = r.List!.PushUsable, kinds = r.List.Kinds.Select(Item) }, c.RequestAborted);
    }

    static async Task Invalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    static async Task Save(HttpContext c, string id, NotificationKindService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException) { await Invalid(c, "body"); return; }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            if (!UserAllowed(c, session)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { await Invalid(c, "body"); return; }
            var props = root.EnumerateObject().ToArray();
            if (props.Length != Fields.Length || props.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length || !Fields.All(f => props.Any(p => p.Name == f))) { await Invalid(c, "body"); return; }
            JsonElement P(string n) => props.Single(p => p.Name == n).Value;
            if (P("expectedVersion").ValueKind != JsonValueKind.Number || !P("expectedVersion").TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) { await Invalid(c, "expectedVersion"); return; }
            if (P("mail").ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { await Invalid(c, "mail"); return; }
            if (P("push").ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { await Invalid(c, "push"); return; }
            int? lead = null;
            if (P("leadMinutes").ValueKind == JsonValueKind.Number) { if (!P("leadMinutes").TryGetInt32(out var l)) { await Invalid(c, "leadMinutes"); return; } lead = l; }
            else if (P("leadMinutes").ValueKind != JsonValueKind.Null) { await Invalid(c, "leadMinutes"); return; }
            var r = await service.SaveAsync(session, id, expected, P("mail").GetBoolean(), P("push").GetBoolean(), lead, c.RequestAborted);
            if (await Fail(c, r)) return;
            await c.Response.WriteAsJsonAsync(Item(r.Kind!), c.RequestAborted);
        }
    }
}
