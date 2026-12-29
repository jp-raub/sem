using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>承認待ちボックスの1件。<c>Kind</c> は <c>deletion</c>（アカウント削除）・<c>recovery</c>（履歴の引き継ぎ）・<c>invitation</c>（招待リンクの依頼）・<c>selfRelease</c>（本人による登録の取り消しの申請。全イベント分）。判断は各業務の既存APIで行う。</summary>
public sealed record AdminApprovalItem(string Kind, string Id, string RequesterName, string Text, string RequestedAt, string? DeletedDisplayName, string? DeletedAt, bool? Eligible, int? Count, int? Days, string? EventId = null, string? EventTitle = null, string? What = null);

/// <summary>
/// 管理者の承認待ちボックスのAPI（読み取りだけ）。実認証モードだけに登録され、demoには存在しない。全体管理者だけ（権限は既存の削除サービスの確認を使う）。
/// <c>GET /api/ui/administration/approvals</c>：3種類の確認待ちを申請の古い順に1か所へ並べる（理由・説明は利用者の入力。画面はtextContentだけで表示する）。
/// <c>GET /api/ui/administration/approvals/count</c>：件数だけ（メニューの表示用）。承認・却下は既存の判断API（削除・復旧・招待）を使い、ここでは行わない。
/// </summary>
public static class AdminApprovalEndpoints
{
    public const string Route = "/api/ui/administration/approvals";
    const int Max = 100;
    static string Iso(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("O");

    public static void MapSemAdminApprovals(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, AccountDeletionService deletion, AccountRecoveryService recovery, ApplicationDbContext db) =>
        {
            try { await AccountDeletionEndpoints.Guard(c, "admin-approvals:", async s =>
            {
                var d = await deletion.ListAsync(s, c.RequestAborted);
                if (d.Status != AccountDeletionStatus.Ok) { await Fail(c, d.Status); return; }
                var r = await recovery.ListAsync(s, c.RequestAborted);
                if (r.Status != AccountDeletionStatus.Ok) { await Fail(c, r.Status); return; }
                var inv = await (from q in db.InvitationRequests.AsNoTracking()
                                 join u in db.Users.AsNoTracking() on q.UserId equals u.Id
                                 where q.Status == "Pending"
                                 orderby q.Created, q.Id
                                 select new { q.Id, u.DisplayName, q.Reason, q.Created, q.Count, q.Days }).Take(Max).ToListAsync(c.RequestAborted);
                var sr = await (from q in db.SelfReleaseRequests.AsNoTracking()
                                join u in db.Users.AsNoTracking() on q.UserId equals u.Id
                                join e in db.SessionEvents.AsNoTracking() on q.EventId equals e.Id
                                where q.Status == "Pending"
                                orderby q.CreatedAt, q.Id
                                select new { q.Id, q.EventId, e.Title, q.Target, q.Reason, q.CreatedAt, u.DisplayName }).Take(Max).ToListAsync(c.RequestAborted);
                var slotIds = sr.Where(x => x.Target != EventEntryService.SelfReleaseTargetSpectator).Select(x => x.Target).ToArray();
                var parts = await (from p in db.SongParts.AsNoTracking().Where(x => slotIds.Contains(x.Id))
                                   join sg in db.Songs.AsNoTracking() on p.SongId equals sg.Id
                                   join pd in db.EventPartDefinitions.AsNoTracking() on p.PartDefinitionId equals pd.Id
                                   select new { p.Id, Label = sg.Title + "：" + pd.Name }).ToDictionaryAsync(x => x.Id, x => x.Label, StringComparer.Ordinal, c.RequestAborted);
                var items = new List<AdminApprovalItem>();
                items.AddRange(sr.Select(x => new AdminApprovalItem("selfRelease", x.Id, x.DisplayName, x.Reason, Iso(x.CreatedAt), null, null, null, null, null, x.EventId, x.Title,
                    x.Target == EventEntryService.SelfReleaseTargetSpectator ? "観覧の申込み" : parts.GetValueOrDefault(x.Target, "演奏パート"))));
                items.AddRange(d.Value!.Select(x => new AdminApprovalItem("deletion", x.Id, x.DisplayName, x.Reason, x.RequestedAt, null, null, null, null, null)));
                items.AddRange(r.Value!.Select(x => new AdminApprovalItem("recovery", x.Id, x.DisplayName, x.Explanation, x.RequestedAt, x.DeletedDisplayName, x.DeletedAt, x.Eligible, null, null)));
                items.AddRange(inv.Select(x => new AdminApprovalItem("invitation", x.Id, x.DisplayName, x.Reason, Iso(x.Created), null, null, null, x.Count, x.Days)));
                var sorted = items.OrderBy(i => DateTimeOffset.Parse(i.RequestedAt)).ThenBy(i => i.Kind, StringComparer.Ordinal).ThenBy(i => i.Id, StringComparer.Ordinal).ToArray();
                await c.Response.WriteAsJsonAsync(new { items = sorted }, c.RequestAborted);
            }, withBody: false, antiforgery: null, settings: null); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapGet(Route + "/count", async (HttpContext c, AccountDeletionService deletion, ApplicationDbContext db) =>
        {
            try { await AccountDeletionEndpoints.Guard(c, "admin-approvals:", async s =>
            {
                var auth = await deletion.AuthorizeAdminAsync(s, c.RequestAborted);
                if (auth != AccountDeletionStatus.Ok) { await Fail(c, auth); return; }
                // 一覧と同じく、種類ごとに100件までで数える（一覧の件数と食い違わせない）。
                var n = Math.Min(await db.AccountDeletionRequests.AsNoTracking().CountAsync(q => q.Status == "Pending", c.RequestAborted), Max)
                    + Math.Min(await db.AccountRecoveryRequests.AsNoTracking().CountAsync(q => q.Status == "Pending", c.RequestAborted), Max)
                    + Math.Min(await db.InvitationRequests.AsNoTracking().CountAsync(q => q.Status == "Pending", c.RequestAborted), Max)
                    + Math.Min(await (from q in db.SelfReleaseRequests.AsNoTracking() join e in db.SessionEvents.AsNoTracking() on q.EventId equals e.Id where q.Status == "Pending" select q.Id).CountAsync(c.RequestAborted), Max);
                await c.Response.WriteAsJsonAsync(new { count = n }, c.RequestAborted);
            }, withBody: false, antiforgery: null, settings: null); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Fail(HttpContext c, AccountDeletionStatus status) => status switch
    {
        AccountDeletionStatus.Unauthorized => JsonPostBoundary.WriteError(c, StatusCodes.Status401Unauthorized, "ログインしてください。"),
        AccountDeletionStatus.Forbidden => JsonPostBoundary.WriteError(c, StatusCodes.Status403Forbidden, "承認待ちを見られるのは全体管理者だけです。"),
        _ => JsonPostBoundary.WriteError(c, StatusCodes.Status500InternalServerError, "処理できませんでした。時間をおいて再度お試しください。")
    };
}
