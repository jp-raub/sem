using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public sealed record ApprovalHistoryRow(string Id, string At, string Applicant, string Summary, string Reviewer, string Result);
public sealed record ApprovalHistoryDetail(ApprovalHistoryRow Row, string Kind, string RequestedAt, string? EventTitle, string? ApplicantReason, bool ApplicantReasonErased, string? DecisionReason);
public sealed record ApprovalHistoryResult(EventAdminAssignStatus Status, ApprovalHistoryRow[]? Rows = null, bool Truncated = false, string? Next = null, string? RecordedSince = null);
public sealed record ApprovalHistoryDetailResult(EventAdminAssignStatus Status, ApprovalHistoryDetail? Detail = null);

/// <summary>
/// 全体管理者向けの「監査履歴」（サービス管理の履歴）：全体管理者や担当管理者が承認・否認した申請の履歴（<c>ApprovalRecords</c>）を、判断の新しい順に読み取る。読取専用。
/// 列は 時刻（判断した時刻）・申請者・申請事項・確認者・承認／否認。詳細は申請事項の種類・申請日時・イベント名（イベントの申請のみ）・申請理由・承認／否認の理由。
/// この履歴は <c>ApprovalRecords</c> の導入以降の判断だけを持つ（それ以前の判断は残っていない）。応答の <c>recordedSince</c> は最初の記録の時刻で、画面が「それ以前は記録なし」と示すために使う。
/// 申請者・確認者が削除済みアカウントのときは表示名を出さず「削除済みユーザー」とし、申請者の削除で消えた申請理由は <c>applicantReasonErased</c> で示す。メール・内部IDは返さない。
/// </summary>
public static class ApprovalHistoryReader
{
    public const int Max = 100;
    const int ScanBatch = 500;

    static string At(long seconds)
    {
        try { return DateTimeOffset.FromUnixTimeSeconds(seconds).ToUniversalTime().ToString("O"); }
        catch (ArgumentOutOfRangeException) { return DateTimeOffset.UnixEpoch.ToString("O"); }
    }

    static string Kind(string kind) => kind switch
    {
        "AccountDeletion" => "アカウントの削除",
        "AccountRecovery" => "削除済みアカウントの履歴の引き継ぎ",
        "InvitationRequest" => "招待リンクの依頼",
        "SelfRelease" => "登録の取り消し",
        "PartException" => "兼務の例外",
        _ => "その他の申請",
    };

    sealed record Raw(string Id, string Kind, string? EventId, string ApplicantId, string ReviewerId, string Result, long RequestedAt, long DecidedAt, string Summary, string? ApplicantReason, string? DecisionReason, long Row);

    public static async Task<ApprovalHistoryResult> ReadAsync(ApplicationDbContext db, AccountPasskeySession s, GlobalAuditQuery query, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var auth = await GlobalAuditReader.AuthorizeAsync(db, s, ct);
            if (auth != EventAdminAssignStatus.Ok) return new(auth);
            var limit = query.Limit ?? Max;
            var hasCursor = query.BeforeAt is null ? 0 : 1; var curAt = query.BeforeAt ?? 0; var curRow = query.BeforeRow ?? 0;
            var hasFrom = query.From is null ? 0 : 1; var from = query.From ?? 0;
            var hasTo = query.ToExclusive is null ? 0 : 1; var to = query.ToExclusive ?? 0;
            var hasResult = query.Result is null ? 0 : 1; var result = query.Result ?? "";
            var needsNames = query.Actor is not null || query.Reviewer is not null || query.Summary is not null;
            var batchSize = needsNames ? ScanBatch : limit + 1;
            var rows = new List<ApprovalHistoryRow>(); string? next = null; var truncated = false; var scanned = 0;
            while (true)
            {
                var found = await db.Database.SqlQuery<Raw>($"""
                    SELECT r."Id" AS "Id", r."Kind" AS "Kind", r."EventId" AS "EventId", r."ApplicantId" AS "ApplicantId", r."ReviewerId" AS "ReviewerId", r."Result" AS "Result",
                           r."RequestedAt" AS "RequestedAt", r."DecidedAt" AS "DecidedAt", r."Summary" AS "Summary", r."ApplicantReason" AS "ApplicantReason", r."DecisionReason" AS "DecisionReason", r.rowid AS "Row"
                    FROM "ApprovalRecords" AS r
                    WHERE ({hasFrom} = 0 OR r."DecidedAt" >= {from})
                      AND ({hasTo} = 0 OR r."DecidedAt" < {to})
                      AND ({hasResult} = 0 OR r."Result" = {result})
                      AND ({hasCursor} = 0 OR r."DecidedAt" < {curAt} OR (r."DecidedAt" = {curAt} AND r.rowid < {curRow}))
                    ORDER BY r."DecidedAt" DESC, r.rowid DESC
                    LIMIT {batchSize}
                    """).ToListAsync(ct);
                if (found.Count == 0) break;
                var people = await PeopleAsync(db, found, ct);
                for (var i = 0; i < found.Count; i++)
                {
                    scanned++;
                    var row = RowOf(found[i], people);
                    if (!GlobalAuditQuery.Has(row.Applicant, query.Actor) || !GlobalAuditQuery.Has(row.Reviewer, query.Reviewer) || !GlobalAuditQuery.Has(row.Summary, query.Summary)) continue;
                    if (rows.Count == limit) { truncated = true; break; }
                    rows.Add(row); next = found[i].DecidedAt + "." + found[i].Row;
                }
                if (truncated) break;
                hasCursor = 1; curAt = found[^1].DecidedAt; curRow = found[^1].Row;
                if (found.Count < batchSize) { next = null; break; }
                if (scanned >= GlobalAuditReader.ScanCap) { truncated = true; next = curAt + "." + curRow; break; }
            }
            if (!truncated) next = null;
            var since = await db.ApprovalRecords.AsNoTracking().MinAsync(r => (long?)r.DecidedAt, ct);
            await snapshot.CommitAsync(ct);
            return new(EventAdminAssignStatus.Ok, rows.ToArray(), truncated, next, since is { } t ? At(t) : null);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { return new(EventAdminAssignStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public static async Task<ApprovalHistoryDetailResult> ReadDetailAsync(ApplicationDbContext db, AccountPasskeySession s, string id, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var auth = await GlobalAuditReader.AuthorizeAsync(db, s, ct);
            if (auth != EventAdminAssignStatus.Ok) return new(auth);
            var r = await db.ApprovalRecords.AsNoTracking().Where(x => x.Id == id).SingleOrDefaultAsync(ct);
            if (r is null) return new(EventAdminAssignStatus.NotFound);
            var raw = new Raw(r.Id, r.Kind, r.EventId, r.ApplicantId, r.ReviewerId, r.Result, r.RequestedAt, r.DecidedAt, r.Summary, r.ApplicantReason, r.DecisionReason, 0);
            var people = await PeopleAsync(db, [raw], ct);
            var title = r.EventId is null ? null : await db.SessionEvents.AsNoTracking().Where(e => e.Id == r.EventId).Select(e => e.Title).SingleOrDefaultAsync(ct);
            var erased = people.Deleted.Contains(r.ApplicantId);
            var detail = new ApprovalHistoryDetail(RowOf(raw, people), Kind(r.Kind), At(r.RequestedAt), title is null ? null : AuditDetailText.Name(title, "イベント"),
                erased ? null : r.ApplicantReason, erased, erased ? null : r.DecisionReason);
            await snapshot.CommitAsync(ct);
            return new(EventAdminAssignStatus.Ok, detail);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { return new(EventAdminAssignStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    sealed record People(Dictionary<string, string> Names, HashSet<string> Deleted);

    static async Task<People> PeopleAsync(ApplicationDbContext db, IReadOnlyCollection<Raw> found, CancellationToken ct)
    {
        var ids = found.SelectMany(f => new[] { f.ApplicantId, f.ReviewerId }).Distinct(StringComparer.Ordinal).ToArray();
        var names = (await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName }).ToListAsync(ct)).ToDictionary(u => u.Id, u => u.DisplayName, StringComparer.Ordinal);
        var deleted = (await db.DeletedAccounts.AsNoTracking().Where(d => ids.Contains(d.UserId)).Select(d => d.UserId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        return new(names, deleted);
    }

    static ApprovalHistoryRow RowOf(Raw f, People p)
    {
        string Person(string id) => p.Deleted.Contains(id) ? GlobalAuditReader.DeletedUser
            : p.Names.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n) ? AuditDetailText.Name(n, EventAuditReader.UnknownUser) : EventAuditReader.UnknownUser;
        return new(f.Id, At(f.DecidedAt), Person(f.ApplicantId), f.Summary, Person(f.ReviewerId), f.Result);
    }
}

public static class ApprovalHistoryEndpoints
{
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "監査履歴を閲覧する権限がありません。";
    const string Failed = "監査履歴を読み込めませんでした。時間をおいて再度お試しください。";

    public static void MapSemApprovalHistory(this WebApplication app)
    {
        app.MapGet("/api/ui/admin/approval-history", async (HttpContext c, ApplicationDbContext db) =>
        {
            try { await Read(c, db); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapGet("/api/ui/admin/approval-history/{id}", async (HttpContext c, ApplicationDbContext db, string id) =>
        {
            try { await ReadDetail(c, db, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
    }

    static object RowOf(ApprovalHistoryRow x) => new { id = x.Id, at = x.At, applicant = x.Applicant, summary = x.Summary, reviewer = x.Reviewer, result = x.Result };

    static async Task<bool> Reject(HttpContext c, EventAdminAssignStatus status)
    {
        switch (status)
        {
            case EventAdminAssignStatus.Ok: return false;
            case EventAdminAssignStatus.Unauthorized: await JsonPostBoundary.WriteError(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventAdminAssignStatus.NotFound: await JsonPostBoundary.WriteError(c, StatusCodes.Status404NotFound, NotFound); return true;
            default: await JsonPostBoundary.WriteError(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static async Task Read(HttpContext c, ApplicationDbContext db)
    {
        c.Response.Headers.CacheControl = "no-store";
        var parsed = GlobalAuditReader.ParseQuery(c.Request.Query, c.Request.QueryString.Value, approvals: true);
        if (parsed is null) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "絞り込みの指定が正しくありません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await ApprovalHistoryReader.ReadAsync(db, session, parsed, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(new { rows = r.Rows!.Select(RowOf), truncated = r.Truncated, next = r.Next, recordedSince = r.RecordedSince }, c.RequestAborted);
    }

    static async Task ReadDetail(HttpContext c, ApplicationDbContext db, string id)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await ApprovalHistoryReader.ReadDetailAsync(db, session, id, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        var d = r.Detail!;
        await c.Response.WriteAsJsonAsync(new
        {
            row = RowOf(d.Row), kind = d.Kind, requestedAt = d.RequestedAt, eventTitle = d.EventTitle,
            applicantReason = d.ApplicantReason, applicantReasonErased = d.ApplicantReasonErased, decisionReason = d.DecisionReason
        }, c.RequestAborted);
    }
}
