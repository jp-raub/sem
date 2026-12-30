using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 管理者の任意通知API（WP25 PR③。受信箱のみ・Pushなし・UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// <c>POST /api/ui/events/{id}/notifications/manual/preview</c>（宛先人数だけ）、<c>POST /api/ui/events/{id}/notifications/manual</c>（送信）、<c>GET /api/ui/events/{id}/notifications/manual</c>（送信履歴）。
/// 全体管理者または担当管理者だけ。非担当・不明は区別せず同じ本文の404。順序：クエリ → 境界（CSRF・Origin・本文）→ セッション → 流量 → 権限（DB）→ 入力 → 書込み。
/// 応答は no-store。宛先の個人情報・メール・操作者は返さない。エラーは固定文と固定コードだけで、入力値（件名・本文）・例外本文・SQLは返さずログにも出さない。
/// </summary>
public static class ManualNotificationEndpoints
{
    public const int BodyLimit = 32 * 1024;
    public const string Route = "/api/ui/events/{id}/notifications/manual";
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、通知を送る権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "処理できませんでした。時間をおいて再度お試しください。";
    const string NoRecipients = "通知を送れる参加登録者がいません。";
    const string RequestConflict = "この送信番号は別の内容で使用済みです。開き直して最新の内容を確認してください。";
    const string RecipientLimit = "宛先が多すぎるため、一度に送れません。";
    const string ForceLimited = "強制送信は24時間に3回までです。時間をおいてお試しください。";

    public static void MapSemManualNotifications(this WebApplication app)
    {
        app.MapPost(Route + "/preview", async (HttpContext c, string id, ManualNotificationService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Write(c, id, service, antiforgery, settings, "manual-notification-preview:", static o => o.ManualNotificationPreviewUserPermitLimit, preview: true); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost(Route, async (HttpContext c, string id, ManualNotificationService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Write(c, id, service, antiforgery, settings, "manual-notification:", static o => o.ManualNotificationUserPermitLimit, preview: false); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapGet(Route + "/audience", async (HttpContext c, string id, ManualNotificationService service) =>
        {
            try { await AudienceOptions(c, id, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapGet(Route, async (HttpContext c, string id, ManualNotificationService service) =>
        {
            try { await History(c, id, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    static bool UserAllowed(HttpContext c, AccountPasskeySession s, string key, Func<EventAdminOptions, int> limit)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter(key + s.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), limit(o), o.Window);
    }

    /// <summary>権限・状態の判定結果を応答へ変換する。true なら応答済み。</summary>
    static async Task<bool> Reject(HttpContext c, ManualNotificationResult r)
    {
        switch (r.Status)
        {
            case ManualNotificationStatus.Ok: return false;
            case ManualNotificationStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case ManualNotificationStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            case ManualNotificationStatus.NoRecipients:
                c.Response.StatusCode = StatusCodes.Status400BadRequest;
                await c.Response.WriteAsJsonAsync(new { error = NoRecipients, code = "noRecipients" }, c.RequestAborted);
                return true;
            case ManualNotificationStatus.Conflict:
                c.Response.StatusCode = StatusCodes.Status409Conflict;
                await c.Response.WriteAsJsonAsync(new { error = r.Code == "recipientLimit" ? RecipientLimit : r.Code == "questionSet" ? "設問セットを使えません（削除された、または設問がありません）。開き直して選び直してください。" : r.Code == "audience" ? "送付先の条件を使えません（全体管理者だけの条件、または以前の通知が見つかりません）。条件を選び直してください。" : RequestConflict, code = r.Code }, c.RequestAborted);
                return true;
            case ManualNotificationStatus.ForceLimited:
                c.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await c.Response.WriteAsJsonAsync(new { error = ForceLimited, code = "forceLimit" }, c.RequestAborted);
                return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static async Task Write(HttpContext c, string id, ManualNotificationService service, IAntiforgery antiforgery, AuthenticationSettings settings, string limiterKey, Func<EventAdminOptions, int> limit, bool preview)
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
            if (!UserAllowed(c, session, limiterKey, limit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。書込みでは同じトランザクション内で再確認する。
            var status = await service.AuthorizeAsync(session, id, c.RequestAborted);
            if (await Reject(c, new(status))) return;
            if (preview)
            {
                ManualAudience? audience;
                try { audience = ManualNotificationRules.ParsePreview(document.RootElement); }
                catch (ManualNotificationInputException e) { await WriteInvalid(c, e.Code); return; }
                var p = await service.PreviewAsync(session, id, audience, c.RequestAborted);
                if (await Reject(c, p)) return;
                await c.Response.WriteAsJsonAsync(new { recipientCount = p.RecipientCount, recipientMax = InboxNotifications.ManualRecipientMax }, c.RequestAborted);
                return;
            }
            ManualNotificationInput input;
            try { input = ManualNotificationRules.ParseSend(document.RootElement); }
            catch (ManualNotificationInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.SendAsync(session, id, input, c.RequestAborted);
            if (await Reject(c, r)) return;
            await c.Response.WriteAsJsonAsync(new { id = r.Sent!.Id, recipientCount = r.Sent.RecipientCount, sentAt = r.Sent.SentAt, pushMode = r.Sent.PushMode, pushAdmitted = r.Sent.PushAdmitted, mail = r.Sent.Mail }, c.RequestAborted);
        }
    }

    /// <summary>送付先の条件の選択肢：パート・以前の要確認通知・宛先にできる人（名前つき。担当管理者と全体管理者だけが見られる）。全体管理者にはイベント外の全登録ユーザーも返す。</summary>
    static async Task AudienceOptions(HttpContext c, string id, ManualNotificationService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        if (!UserAllowed(c, session, "manual-notification-history:", static o => o.ManualNotificationHistoryUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.AudienceOptionsAsync(session, id, c.RequestAborted);
        if (await Reject(c, new(r.Status))) return;
        var o = r.Options!;
        await c.Response.WriteAsJsonAsync(new
        {
            parts = o.Parts.Select(x => new { id = x.Id, name = x.Name }),
            operations = o.Operations.Select(x => new { id = x.Id, title = x.Title, sentAt = x.SentAt, confirm = x.Confirm, recipientCount = x.RecipientCount }),
            people = o.People.Select(x => new { id = x.Id, displayName = x.Name, role = x.Role }),
            canAll = o.CanAll,
            allUsers = o.AllUsers?.Select(x => new { id = x.Id, displayName = x.Name }),
            truncated = o.Truncated
        }, c.RequestAborted);
    }

    static async Task History(HttpContext c, string id, ManualNotificationService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        if (!UserAllowed(c, session, "manual-notification-history:", static o => o.ManualNotificationHistoryUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.HistoryAsync(session, id, c.RequestAborted);
        if (await Reject(c, r)) return;
        await c.Response.WriteAsJsonAsync(new
        {
            notifications = r.History!.Select(x => new { id = x.Id, title = x.Title, body = x.Body, recipientCount = x.RecipientCount, sentAt = x.SentAt, pushMode = x.PushMode, pushAdmitted = x.PushAdmitted, mail = x.Mail, confirm = x.Confirm, confirmedCount = x.ConfirmedCount }),
            truncated = r.Truncated
        }, c.RequestAborted);
    }
}
