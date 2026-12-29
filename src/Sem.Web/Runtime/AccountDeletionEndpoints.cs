using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// アカウント削除のAPI。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// 本人：<c>GET /api/ui/account/deletion</c>（状態）・<c>POST .../request</c>（申請。理由3〜500字）・<c>POST .../cancel</c>。対象は常に通常セッションの本人で、IDを受け取らない。
/// 全体管理者：<c>GET /api/ui/administration/account-deletions</c>（確認待ち。理由つき）・<c>POST .../{id}/decision</c>（<c>{"decision":"approve"|"reject"}</c>）。
/// 承認は復旧キーのメールが受理されたときだけ進む（受理されなければ409相当の案内で何も消さない）。応答にメール・復旧キー・ハッシュを出さない。
/// </summary>
public static class AccountDeletionEndpoints
{
    public const int BodyLimit = 4 * 1024;
    const int UserPermitLimit = 20;
    static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    const string Unauthenticated = "ログインしてください。";
    const string Throttled = "時間をおいてお試しください。";
    const string NotAdmin = "アカウント削除の判断ができるのは全体管理者だけです。";
    const string Blocked = "このアカウントは削除を申請できません。";
    const string Already = "すでに確認待ちの申請があります。";
    const string NotFound = "対象の申請が見つかりません。開き直して最新の内容を確認してください。";
    const string Failed = "処理できませんでした。時間をおいて再度お試しください。";
    const string MailUnavailable = "復旧キーのメールを送れないため、承認できません。メール設定を確認してください。何も変更していません。";
    const string Changed = "対象の状態が変わったため、承認できません。開き直して最新の内容を確認してください。";

    public static void MapSemAccountDeletion(this WebApplication app)
    {
        app.MapGet("/api/ui/account/deletion", async (HttpContext c, AccountDeletionService service) =>
        {
            try { await Guard(c, "account-deletion:", async (s) =>
            {
                var r = await service.GetStateAsync(s, c.RequestAborted);
                if (r.Status != AccountDeletionStatus.Ok) { await Fail(c, r.Status); return; }
                await c.Response.WriteAsJsonAsync(r.Value, c.RequestAborted);
            }, withBody: false, antiforgery: null, settings: null); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/account/deletion/request", async (HttpContext c, AccountDeletionService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Guard(c, "account-deletion:", async (s, root) =>
            {
                if (!Fields(root, ["reason"], out var f)) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "入力を確認してください。"); return; }
                var r = await service.RequestAsync(s, f[0], c.RequestAborted);
                if (r.Status == AccountDeletionStatus.HasUpcoming) { await JsonPostBoundary.WriteError(c, StatusCodes.Status409Conflict, r.Value?.Blocked ?? "未開催のイベントへの参加登録があるため、削除を申請できません。"); return; }
                if (r.Status != AccountDeletionStatus.Ok) { await Fail(c, r.Status); return; }
                await c.Response.WriteAsJsonAsync(r.Value, c.RequestAborted);
            }, withBody: true, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/account/deletion/cancel", async (HttpContext c, AccountDeletionService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Guard(c, "account-deletion:", async (s, root) =>
            {
                if (!Fields(root, [], out _)) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "入力を確認してください。"); return; }
                var r = await service.CancelAsync(s, c.RequestAborted);
                if (r != AccountDeletionStatus.Ok) { await Fail(c, r); return; }
                await c.Response.WriteAsJsonAsync(new { state = "none" }, c.RequestAborted);
            }, withBody: true, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapGet("/api/ui/administration/account-deletions", async (HttpContext c, AccountDeletionService service) =>
        {
            try { await Guard(c, "account-deletion-admin:", async (s) =>
            {
                var r = await service.ListAsync(s, c.RequestAborted);
                if (r.Status != AccountDeletionStatus.Ok) { await Fail(c, r.Status); return; }
                await c.Response.WriteAsJsonAsync(new { requests = r.Value }, c.RequestAborted);
            }, withBody: false, antiforgery: null, settings: null); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/administration/account-deletions/{id}/decision", async (HttpContext c, string id, AccountDeletionService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Guard(c, "account-deletion-admin:", async (s, root) =>
            {
                var auth = await service.AuthorizeAdminAsync(s, c.RequestAborted); // 入力の検査（400）より先に権限（401／403）を確認する
                if (auth != AccountDeletionStatus.Ok) { await Fail(c, auth); return; }
                if (!Fields(root, ["decision"], out var f) || f[0] is not ("approve" or "reject") || !Guid.TryParseExact(id, "D", out _)) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "入力を確認してください。"); return; }
                var r = await service.DecideAsync(s, id, f[0] == "approve", c.RequestAborted);
                if (r != AccountDeletionStatus.Ok) { await Fail(c, r); return; }
                await c.Response.WriteAsJsonAsync(new { id, status = f[0] == "approve" ? "Approved" : "Rejected" }, c.RequestAborted);
            }, withBody: true, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    // 順序：クエリ → 境界（本文・CSRF）→ セッション → 流量。権限・入力の検査は呼び出し先とサービスが、書込みの再確認はトランザクション内で行う。
    internal static Task Guard(HttpContext c, string limiterPrefix, Func<AccountPasskeySession, Task> get, bool withBody, IAntiforgery? antiforgery, AuthenticationSettings? settings) =>
        Guard(c, limiterPrefix, (s, _) => get(s), withBody, antiforgery, settings);

    internal static async Task Guard(HttpContext c, string limiterPrefix, Func<AccountPasskeySession, JsonElement, Task> run, bool withBody, IAntiforgery? antiforgery, AuthenticationSettings? settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document = null;
        if (withBody)
        {
            try { document = await JsonPostBoundary.ReadAsync(c, settings!, antiforgery!, BodyLimit, static (_, _) => { }); }
            catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException)
            { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "入力を確認してください。"); return; }
            if (document is null) return;
        }
        else if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter(limiterPrefix + session.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), UserPermitLimit, Window))
            { await JsonPostBoundary.WriteError(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            await run(session, document?.RootElement ?? default);
        }
    }

    /// <summary>余分・重複・欠落・型違いの項目を拒否し、文字列の項目だけを取り出す。</summary>
    internal static bool Fields(JsonElement root, string[] names, out string[] values)
    {
        values = [];
        if (root.ValueKind != JsonValueKind.Object) return false;
        var props = root.EnumerateObject().ToArray();
        if (props.Length != names.Length || props.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != names.Length) return false;
        var list = new List<string>();
        foreach (var n in names)
        {
            var p = props.Where(x => x.Name == n).ToArray();
            if (p.Length != 1 || p[0].Value.ValueKind != JsonValueKind.String || p[0].Value.GetString() is not { } text || text.Length > 2000) return false;
            list.Add(text);
        }
        values = [.. list];
        return true;
    }

    static Task Fail(HttpContext c, AccountDeletionStatus status) => status switch
    {
        AccountDeletionStatus.Unauthorized => JsonPostBoundary.WriteError(c, StatusCodes.Status401Unauthorized, Unauthenticated),
        AccountDeletionStatus.Forbidden => JsonPostBoundary.WriteError(c, StatusCodes.Status403Forbidden, c.Request.Path.StartsWithSegments("/api/ui/administration") ? NotAdmin : Blocked),
        AccountDeletionStatus.NotFound => JsonPostBoundary.WriteError(c, StatusCodes.Status404NotFound, NotFound),
        AccountDeletionStatus.Conflict => JsonPostBoundary.WriteError(c, StatusCodes.Status409Conflict, c.Request.Path.StartsWithSegments("/api/ui/administration") ? Changed : Already),
        AccountDeletionStatus.Invalid => JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "理由は3〜500字で入力してください。"),
        AccountDeletionStatus.HasUpcoming => JsonPostBoundary.WriteError(c, StatusCodes.Status409Conflict, "本人に未開催のイベントへの参加登録があるため、承認できません。本人が参加登録をすべてキャンセルするまで、却下するか確認待ちのままにしてください。何も変更していません。"),
        AccountDeletionStatus.MailUnavailable => JsonPostBoundary.WriteError(c, StatusCodes.Status409Conflict, MailUnavailable),
        _ => JsonPostBoundary.WriteError(c, StatusCodes.Status500InternalServerError, Failed),
    };
}
