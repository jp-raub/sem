using Microsoft.AspNetCore.Antiforgery;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// アカウント復旧のAPI。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。境界・セッション・流量は <see cref="AccountDeletionEndpoints"/> と同じ。
/// 本人：<c>GET /api/ui/account/recovery</c>（状態・申請できない理由）・<c>POST .../request</c>（<c>{"key","explanation"}</c>）・<c>POST .../cancel</c>。
/// 全体管理者：<c>GET /api/ui/administration/account-recoveries</c>（確認待ち。説明つき）・<c>POST .../{id}/decision</c>（<c>{"decision":"approve"|"reject"}</c>）。
/// 応答に復旧キー・ハッシュ・メール・削除済みアカウントのIDを出さない（管理者への一覧は表示名と削除日時だけ）。
/// </summary>
public static class AccountRecoveryEndpoints
{
    const string Unauthenticated = "ログインしてください。";
    const string NotAdmin = "アカウント復旧の判断ができるのは全体管理者だけです。";
    const string Failed = "処理できませんでした。時間をおいて再度お試しください。";

    public static void MapSemAccountRecovery(this WebApplication app)
    {
        app.MapGet("/api/ui/account/recovery", async (HttpContext c, AccountRecoveryService service) =>
        {
            try { await AccountDeletionEndpoints.Guard(c, "account-recovery:", async (s) =>
            {
                var r = await service.GetStateAsync(s, c.RequestAborted);
                if (r.Status != AccountDeletionStatus.Ok) { await Fail(c, r.Status); return; }
                await c.Response.WriteAsJsonAsync(r.Value, c.RequestAborted);
            }, withBody: false, antiforgery: null, settings: null); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/account/recovery/request", async (HttpContext c, AccountRecoveryService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await AccountDeletionEndpoints.Guard(c, "account-recovery:", async (s, root) =>
            {
                if (!AccountDeletionEndpoints.Fields(root, ["key", "explanation"], out var f)) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "入力を確認してください。"); return; }
                var r = await service.RequestAsync(s, f[0], f[1], c.RequestAborted);
                if (r.Status != AccountDeletionStatus.Ok) { await Fail(c, r.Status); return; }
                await c.Response.WriteAsJsonAsync(r.Value, c.RequestAborted);
            }, withBody: true, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/account/recovery/cancel", async (HttpContext c, AccountRecoveryService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await AccountDeletionEndpoints.Guard(c, "account-recovery:", async (s, root) =>
            {
                if (!AccountDeletionEndpoints.Fields(root, [], out _)) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "入力を確認してください。"); return; }
                var r = await service.CancelAsync(s, c.RequestAborted);
                if (r != AccountDeletionStatus.Ok) { await Fail(c, r); return; }
                await c.Response.WriteAsJsonAsync(new { state = "none" }, c.RequestAborted);
            }, withBody: true, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapGet("/api/ui/administration/account-recoveries", async (HttpContext c, AccountRecoveryService service) =>
        {
            try { await AccountDeletionEndpoints.Guard(c, "account-recovery-admin:", async (s) =>
            {
                var r = await service.ListAsync(s, c.RequestAborted);
                if (r.Status != AccountDeletionStatus.Ok) { await Fail(c, r.Status); return; }
                await c.Response.WriteAsJsonAsync(new { requests = r.Value }, c.RequestAborted);
            }, withBody: false, antiforgery: null, settings: null); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost("/api/ui/administration/account-recoveries/{id}/decision", async (HttpContext c, string id, AccountRecoveryService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await AccountDeletionEndpoints.Guard(c, "account-recovery-admin:", async (s, root) =>
            {
                var auth = await service.AuthorizeAdminAsync(s, c.RequestAborted); // 入力の検査（400）より先に権限（401／403）を確認する
                if (auth != AccountDeletionStatus.Ok) { await Fail(c, auth); return; }
                if (!AccountDeletionEndpoints.DecisionFields(root, out var decision, out var decisionReason) || decision is not ("approve" or "reject") || !Guid.TryParseExact(id, "D", out _)) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "入力を確認してください。"); return; }
                var r = await service.DecideAsync(s, id, decision == "approve", c.RequestAborted, decisionReason);
                if (r != AccountDeletionStatus.Ok) { await Fail(c, r); return; }
                await c.Response.WriteAsJsonAsync(new { id, status = decision == "approve" ? "Approved" : "Rejected" }, c.RequestAborted);
            }, withBody: true, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Fail(HttpContext c, AccountDeletionStatus status)
    {
        var admin = c.Request.Path.StartsWithSegments("/api/ui/administration");
        return status switch
        {
            AccountDeletionStatus.Unauthorized => JsonPostBoundary.WriteError(c, StatusCodes.Status401Unauthorized, Unauthenticated),
            AccountDeletionStatus.Forbidden => JsonPostBoundary.WriteError(c, StatusCodes.Status403Forbidden, admin ? NotAdmin : "復旧を申請できる条件を満たしていません。登録から1週間以内で、イベントへの参加登録などがないアカウントだけが申請できます。"),
            AccountDeletionStatus.NotFound => JsonPostBoundary.WriteError(c, StatusCodes.Status404NotFound, admin ? "対象の申請が見つかりません。開き直して最新の内容を確認してください。" : "復旧キーが見つからないか、すでに使われています。キーを確認してください。"),
            AccountDeletionStatus.Conflict => JsonPostBoundary.WriteError(c, StatusCodes.Status409Conflict, admin ? "対象の状態が変わったため、承認できません（期限・参加登録・キーの使用済みなど）。開き直して最新の内容を確認してください。" : "すでに確認待ちの申請があります。"),
            AccountDeletionStatus.Invalid => JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "復旧キーの形式と、説明（3〜500字）を確認してください。"),
            _ => JsonPostBoundary.WriteError(c, StatusCodes.Status500InternalServerError, Failed),
        };
    }
}
