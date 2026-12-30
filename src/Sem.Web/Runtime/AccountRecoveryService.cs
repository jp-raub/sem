using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public sealed record AccountRecoveryState(string State, string? RequestId, string? RequestedAt, bool CanRequest, string? Blocked, string? Deadline);
public sealed record AccountRecoveryPending(string Id, string UserId, string DisplayName, string DeletedDisplayName, string DeletedAt, string Explanation, string RequestedAt, string? RegisteredAt, bool Eligible);

/// <summary>
/// 削除済みアカウントの復旧（履歴を新しいアカウントへ引き継ぐ）。
/// <list type="bullet">
/// <item>申請できるのは本人（新しいアカウント）だけ。条件：登録の完了（監査 <c>JoinCompleted</c>）から1週間以内で、イベントへの参加登録・受付・回答・コメントがまだないこと。登録の完了を確認できないアカウントは申請できない。
/// 削除済みアカウントは本人が入力する復旧キー（<see cref="AccountDeletionService.NormalizeKey"/>）で特定する。キー本体は保存しない。見つからない・すでに復旧済みは同じ応答（キーの存在を教えない）。</item>
/// <item>承認は全体管理者だけ（自分の申請は承認できない）。申請の説明を読んで判断する。承認時にもう一度、条件・キーの未使用・新旧の利用者の状態を確認する。</item>
/// <item>承認すると1トランザクションで、<see cref="Reassigned"/> の列を削除済みの利用者IDから新しい利用者IDへ付け替える。メール・パスキー・プロフィール・設定は戻さない（削除時に消去済み）。
/// 削除済みの行（<c>AspNetUsers</c>）は残し、<c>DeletedAccounts</c> に復旧の時刻と先を記録する。監査（<c>Audits</c>）の記録は書き換えない。
/// 付け替えが一意制約などで失敗したら全体を巻き戻す。</item>
/// <item>申請・判断は監査へ固定文だけで残し（キー・説明・メールは含めない）、判断すると説明を空へ消去する。</item>
/// </list>
/// </summary>
public sealed class AccountRecoveryService(ApplicationDbContext db, TimeProvider clock)
{
    public const string RequestedAction = "AccountRecoveryRequested", ApprovedAction = "AccountRecovered", RejectedAction = "AccountRecoveryRejected", CancelledAction = "AccountRecoveryCancelled";
    public const int ExplanationMin = 3, ExplanationMax = 500, ListMax = 100;
    public const long WindowSeconds = 7 * 24 * 3600;
    const string JoinCompletedAction = "JoinCompleted";

    /// <summary>復旧で付け替える履歴の列（削除済みの利用者ID→新しい利用者ID）。残す列の一覧（<c>Sem.AccountDeletion.Checks</c>）のうち、利用者の履歴にあたるもの。</summary>
    public static readonly (string Table, string Column)[] Reassigned =
    [
        ("EventParticipantStates", "UserId"), ("EventSpectators", "UserId"), ("EventSpectators", "RegisteredBy"), ("SongParts", "AssignedUserId"),
        ("EventReceptionStates", "UserId"), ("EventReceptions", "UserId"), ("EventReceptions", "ActorId"), ("EventReceptions", "CancelledBy"),
        ("EventQrReads", "UserId"), ("EventQrReads", "ActorId"), ("EventQrOperations", "ActorId"), ("ReceptionOperations", "ActorId"),
        ("CommentOperations", "ActorId"), ("RegistrationOperations", "ActorId"), ("RegistrationOperations", "SubjectId"),
        ("ProgressMarks", "ActorId"), ("ProgressOperations", "ActorId"), ("ShorteningOperations", "ActorId"),
        ("ManualNotificationOperations", "ActorId"), ("ManualNotificationRecipients", "UserId"), ("ManualNotificationPushActivationOperations", "ActorId"),
        ("EventRollbackOperations", "ActorId"), ("EventRollbackAffectedUsers", "UserId"), ("EventRollbackMails", "UserId"),
        ("EventImportOperations", "ActorId"), ("NoticeQuestionSets", "OwnerId"),
    ];

    /// <summary>参加済みとみなす列（新しいアカウントにあれば復旧できない）。</summary>
    static readonly (string Table, string Column)[] Participation =
    [
        ("EventParticipantStates", "UserId"), ("EventSpectators", "UserId"), ("SongParts", "AssignedUserId"), ("EventReceptionStates", "UserId"),
        ("EventReceptions", "UserId"), ("EventQuestionAnswers", "UserId"), ("EventComments", "UserId"),
    ];

    long Now => clock.GetUtcNow().ToUnixTimeSeconds();
    static string Iso(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("O");

    sealed record Actor(string Id, bool IsAdmin, string DisplayName);

    async Task<Actor?> ActorAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var u = await db.Users.AsNoTracking().Where(x => x.Id == s.UserId && x.Enabled && x.EmailConfirmed && x.SecurityStamp == s.Stamp)
            .Select(x => new Actor(x.Id, x.IsAdmin, x.DisplayName)).SingleOrDefaultAsync(ct);
        if (u is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return null;
        if (await db.DeletedAccounts.AsNoTracking().AnyAsync(d => d.UserId == s.UserId, ct)) return null;
        return u;
    }

    async Task<long?> RegisteredAtAsync(string userId, CancellationToken ct) =>
        await db.Audits.AsNoTracking().Where(a => a.ActorId == userId && a.Action == JoinCompletedAction).MinAsync(a => (long?)a.At, ct);

    /// <summary>復旧を申請できない理由（できるならnull）。登録の完了から1週間以内・参加登録前。</summary>
    async Task<(string? Reason, long? RegisteredAt)> BlockedAsync(string userId, CancellationToken ct)
    {
        var at = await RegisteredAtAsync(userId, ct);
        if (at is null) return ("このアカウントは登録日時を確認できないため、復旧を申請できません。", null);
        if (Now - at.Value > WindowSeconds) return ("復旧を申請できるのは、アカウントの登録から1週間以内です。期限を過ぎています。", at);
        foreach (var (table, column) in Participation)
            if (await HasRowAsync(table, column, userId, ct)) return ("イベントへの参加登録などがあるため、復旧を申請できません。", at);
        return (null, at);
    }

#pragma warning disable EF1002, EF1003 // 表名・列名は上の定数配列だけ。値はパラメーター。
    async Task<bool> HasRowAsync(string table, string column, string userId, CancellationToken ct) =>
        await db.Database.SqlQueryRaw<long>("SELECT EXISTS(SELECT 1 FROM \"" + table + "\" WHERE \"" + column + "\" = @id) AS \"Value\"", new SqliteParameter("@id", userId)).SingleAsync(ct) == 1;

    async Task ReassignAsync(string from, string to, CancellationToken ct)
    {
        foreach (var (table, column) in Reassigned)
            await db.Database.ExecuteSqlRawAsync("UPDATE \"" + table + "\" SET \"" + column + "\" = @to WHERE \"" + column + "\" = @from",
                [new SqliteParameter("@to", to), new SqliteParameter("@from", from)], ct);
    }
#pragma warning restore EF1002, EF1003

    async Task<T> WriteAsync<T>(Func<Task<(T Result, bool Commit)>> body, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            await using var transaction = connection.BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            var (result, commit) = await body();
            if (commit) await transaction.CommitAsync(ct); else await transaction.RollbackAsync(ct);
            return result;
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    // ---- 本人 -----------------------------------------------------------------------------------

    public async Task<AccountDeletionResult<AccountRecoveryState>> GetStateAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var a = await ActorAsync(s, ct);
        if (a is null) return new(AccountDeletionStatus.Unauthorized);
        var pending = await db.AccountRecoveryRequests.AsNoTracking().Where(r => r.UserId == a.Id && r.Status == "Pending").Select(r => new { r.Id, r.CreatedAt }).SingleOrDefaultAsync(ct);
        if (pending is not null) return new(AccountDeletionStatus.Ok, new AccountRecoveryState("pending", pending.Id, Iso(pending.CreatedAt), false, null, null));
        var (reason, at) = await BlockedAsync(a.Id, ct);
        return new(AccountDeletionStatus.Ok, new AccountRecoveryState("none", null, null, reason is null, reason, at is null ? null : Iso(at.Value + WindowSeconds)));
    }

    public async Task<AccountDeletionResult<AccountRecoveryState>> RequestAsync(AccountPasskeySession s, string key, string explanation, CancellationToken ct)
    {
        explanation = explanation.Trim();
        var normalized = AccountDeletionService.NormalizeKey(key);
        if (normalized is null || explanation.Length is < ExplanationMin or > ExplanationMax || explanation.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) return new(AccountDeletionStatus.Invalid);
        var hash = AccountDeletionService.KeyHash(normalized);
        try
        {
            return await WriteAsync(async () =>
            {
                var a = await ActorAsync(s, ct);
                if (a is null) return (new AccountDeletionResult<AccountRecoveryState>(AccountDeletionStatus.Unauthorized), false);
                if (await db.AccountRecoveryRequests.AnyAsync(r => r.UserId == a.Id && r.Status == "Pending", ct)) return (new AccountDeletionResult<AccountRecoveryState>(AccountDeletionStatus.Conflict), false);
                if ((await BlockedAsync(a.Id, ct)).Reason is not null) return (new AccountDeletionResult<AccountRecoveryState>(AccountDeletionStatus.Forbidden), false);
                var deleted = await db.DeletedAccounts.AsNoTracking().Where(d => d.RecoveryKeyHash == hash && d.RecoveredAt == null).Select(d => d.UserId).SingleOrDefaultAsync(ct);
                if (deleted is null) return (new AccountDeletionResult<AccountRecoveryState>(AccountDeletionStatus.NotFound), false);
                if (await db.AccountRecoveryRequests.AnyAsync(r => r.DeletedUserId == deleted && r.Status == "Pending", ct)) return (new AccountDeletionResult<AccountRecoveryState>(AccountDeletionStatus.NotFound), false);
                var now = Now;
                var request = new AccountRecoveryRequest { Id = Guid.NewGuid().ToString(), UserId = a.Id, DeletedUserId = deleted, Explanation = explanation, Status = "Pending", CreatedAt = now };
                db.AccountRecoveryRequests.Add(request);
                db.Audits.Add(new Audit { Id = "arr:" + request.Id, ActorId = a.Id, Action = RequestedAction, EntityId = a.Id, At = now, Detail = "アカウント復旧の申請" });
                await db.SaveChangesAsync(ct);
                var admins = await db.Users.AsNoTracking().Where(u => u.IsAdmin && u.Enabled).Select(u => u.Id).ToListAsync(ct);
                await InboxNotifications.AddAsync(db, "account-recovery-request", request.Id, admins, "アカウント復旧の申請があります",
                    $"{a.DisplayName} さんが削除済みアカウントの履歴の引き継ぎ（復旧）を申請しました。メニューの「承認待ちボックス」で、説明を確認して承認または却下してください。", now, ct);
                await AdminNotificationPlanner.AdmitAsync(db, AdminNotificationKinds.AccountRecoveryRequest, request.Id, admins, now, ct); // 管理者が選んだ受け取り方法（メール・Push）。受信箱は上で常に届く
                return (new AccountDeletionResult<AccountRecoveryState>(AccountDeletionStatus.Ok, new AccountRecoveryState("pending", request.Id, Iso(now), false, null, null)), true);
            }, ct);
        }
        catch (DbUpdateException) { return new(AccountDeletionStatus.Conflict); }
    }

    public async Task<AccountDeletionStatus> CancelAsync(AccountPasskeySession s, CancellationToken ct) =>
        await WriteAsync(async () =>
        {
            var a = await ActorAsync(s, ct);
            if (a is null) return (AccountDeletionStatus.Unauthorized, false);
            var now = Now;
            var changed = await db.AccountRecoveryRequests.Where(r => r.UserId == a.Id && r.Status == "Pending")
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Cancelled").SetProperty(r => r.Explanation, "").SetProperty(r => r.DecidedAt, now), ct);
            if (changed != 1) return (AccountDeletionStatus.NotFound, false);
            db.Audits.Add(new Audit { Id = Guid.NewGuid().ToString(), ActorId = a.Id, Action = CancelledAction, EntityId = a.Id, At = now, Detail = "アカウント復旧の申請を本人が取り消し" });
            await db.SaveChangesAsync(ct);
            return (AccountDeletionStatus.Ok, true);
        }, ct);

    // ---- 全体管理者 -----------------------------------------------------------------------------

    public async Task<AccountDeletionStatus> AuthorizeAdminAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var a = await ActorAsync(s, ct);
        return a is null ? AccountDeletionStatus.Unauthorized : a.IsAdmin ? AccountDeletionStatus.Ok : AccountDeletionStatus.Forbidden;
    }

    public async Task<AccountDeletionResult<AccountRecoveryPending[]>> ListAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var auth = await AuthorizeAdminAsync(s, ct);
        if (auth != AccountDeletionStatus.Ok) return new(auth);
        var rows = await (from r in db.AccountRecoveryRequests.AsNoTracking()
                          join u in db.Users.AsNoTracking() on r.UserId equals u.Id
                          join o in db.Users.AsNoTracking() on r.DeletedUserId equals o.Id
                          join d in db.DeletedAccounts.AsNoTracking() on r.DeletedUserId equals d.UserId
                          where r.Status == "Pending"
                          orderby r.CreatedAt, r.Id
                          select new { r.Id, r.UserId, u.DisplayName, Old = o.DisplayName, d.DeletedAt, r.Explanation, r.CreatedAt }).Take(ListMax).ToListAsync(ct);
        var list = new List<AccountRecoveryPending>();
        foreach (var r in rows)
        {
            var (reason, at) = await BlockedAsync(r.UserId, ct); // 画面で「条件を満たさない」を示す（承認時にも再確認する）
            list.Add(new(r.Id, r.UserId, r.DisplayName, r.Old, Iso(r.DeletedAt), r.Explanation, Iso(r.CreatedAt), at is null ? null : Iso(at.Value), reason is null));
        }
        return new(AccountDeletionStatus.Ok, [.. list]);
    }

    public async Task<AccountDeletionStatus> DecideAsync(AccountPasskeySession s, string requestId, bool approve, CancellationToken ct, string? decisionReason = null)
    {
        var auth = await AuthorizeAdminAsync(s, ct);
        if (auth != AccountDeletionStatus.Ok) return auth;
        var request = await db.AccountRecoveryRequests.AsNoTracking().Where(r => r.Id == requestId && r.Status == "Pending").Select(r => new { r.Id, r.UserId, r.DeletedUserId, r.Explanation, r.CreatedAt }).SingleOrDefaultAsync(ct);
        if (request is null) return AccountDeletionStatus.NotFound;
        if (request.UserId == s.UserId) return AccountDeletionStatus.Forbidden;
        try
        {
            return await WriteAsync(async () =>
            {
                var admin = await ActorAsync(s, ct);
                if (admin is not { IsAdmin: true }) return (admin is null ? AccountDeletionStatus.Unauthorized : AccountDeletionStatus.Forbidden, false);
                var now = Now;
                if (approve)
                {
                    var target = await db.Users.AsNoTracking().Where(u => u.Id == request.UserId && u.Enabled).Select(u => u.Id).SingleOrDefaultAsync(ct);
                    var key = await db.DeletedAccounts.AsNoTracking().Where(d => d.UserId == request.DeletedUserId && d.RecoveredAt == null).Select(d => d.UserId).SingleOrDefaultAsync(ct);
                    if (target is null || key is null || await db.DeletedAccounts.AnyAsync(d => d.UserId == request.UserId, ct)) return (AccountDeletionStatus.Conflict, false);
                    if ((await BlockedAsync(request.UserId, ct)).Reason is not null) return (AccountDeletionStatus.Conflict, false);
                }
                var changed = await db.AccountRecoveryRequests.Where(r => r.Id == request.Id && r.Status == "Pending")
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, approve ? "Approved" : "Rejected").SetProperty(r => r.Explanation, "").SetProperty(r => r.DecidedAt, now).SetProperty(r => r.DecidedBy, admin.Id), ct);
                if (changed != 1) return (AccountDeletionStatus.NotFound, false);
                if (!approve)
                {
                    db.Audits.Add(new Audit { Id = Guid.NewGuid().ToString(), ActorId = admin.Id, Action = RejectedAction, EntityId = request.UserId, At = now, Detail = "アカウント復旧の申請を却下" });
                    ApprovalRecordWriter.Add(db, ApprovalRecordWriter.AccountRecovery, request.Id, null, request.UserId, admin.Id, false, request.CreatedAt, now, "削除済みアカウントの履歴の引き継ぎ", request.Explanation, decisionReason);
                    await db.SaveChangesAsync(ct);
                    await InboxNotifications.AddAsync(db, "account-recovery-rejected", request.Id, [request.UserId], "アカウント復旧の申請は承認されませんでした",
                        "履歴の引き継ぎは行われていません。詳しい事情は、管理者へお問い合わせください。", now, ct);
                    return (AccountDeletionStatus.Ok, true);
                }
                await ReassignAsync(request.DeletedUserId, request.UserId, ct);
                var marked = await db.DeletedAccounts.Where(d => d.UserId == request.DeletedUserId && d.RecoveredAt == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(d => d.RecoveredAt, now).SetProperty(d => d.RecoveredToUserId, request.UserId), ct);
                if (marked != 1) return (AccountDeletionStatus.Conflict, false);
                db.Audits.Add(new Audit { Id = Guid.NewGuid().ToString(), ActorId = admin.Id, Action = ApprovedAction, EntityId = request.UserId, At = now, Detail = "アカウント復旧を承認し、削除済みアカウントの履歴を引き継ぎ" });
                ApprovalRecordWriter.Add(db, ApprovalRecordWriter.AccountRecovery, request.Id, null, request.UserId, admin.Id, true, request.CreatedAt, now, "削除済みアカウントの履歴の引き継ぎ", request.Explanation, decisionReason);
                await db.SaveChangesAsync(ct);
                await InboxNotifications.AddAsync(db, "account-recovered", request.Id, [request.UserId], "アカウントの復旧が承認されました",
                    "削除前のアカウントの履歴（参加登録・受付などの記録）を、このアカウントへ引き継ぎました。メールアドレス・パスキー・プロフィール・各種設定は引き継がれません。", now, ct);
                return (AccountDeletionStatus.Ok, true);
            }, ct);
        }
        catch (Exception e) when (e is DbUpdateException or SqliteException) { return AccountDeletionStatus.Failed; }
    }
}
