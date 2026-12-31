using Sem.Web.Runtime.PushDelivery;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Hosting;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum AccountDeletionStatus { Ok, Unauthorized, Forbidden, NotFound, Conflict, Invalid, MailUnavailable, HasUpcoming, Failed }

public sealed record AccountDeletionState(string State, string? RequestId, string? RequestedAt, bool CanRequest, string? Blocked);
public sealed record AccountDeletionPending(string Id, string UserId, string DisplayName, string Reason, string RequestedAt);
public sealed record AccountDeletionResult<T>(AccountDeletionStatus Status, T? Value = default);

/// <summary>
/// アカウントの削除（本人の申請→全体管理者の承認→表示名以外の個人情報の消去）。
/// <list type="bullet">
/// <item>申請は本人だけ。全体管理者・特権アカウントは申請できない（先に権限を外す）。確認待ちは1人1件。申請と判断は監査（<c>Audits</c>）へ残し、全体管理者の受信箱へ通知する。</item>
/// <item>承認は全体管理者だけ。承認前に、復旧キーを本人の登録メールへ送る（メールを使えない・受理されないときは承認できない＝何も消さない）。キー本体は保存せず、SHA-256だけを <c>DeletedAccounts</c> へ置く。</item>
/// <item>承認時は1トランザクションで、<see cref="Erased"/> の表から本人の行を消し、<c>AspNetUsers</c> の行は表示名以外（メール・ログイン名・認証・有効・権限）を消去して残す。
/// 履歴（参加登録・受付・操作の記録など。消さない外部キー列の一覧は検査側 <c>Sem.AccountDeletion.Checks</c> が持つ）は同じ利用者IDのまま残り、表示名で表示される。</item>
/// <item>全FK列（<c>AspNetUsers</c> を参照する列）は <see cref="Erased"/> か、残す列（検査側の一覧）のどちらかに分類する。分類漏れは検査（<c>Sem.AccountDeletion.Checks</c>）が落とす。</item>
/// </list>
/// </summary>
public sealed class AccountDeletionService(ApplicationDbContext db, TimeProvider clock, ISemEmailSender? mail = null, IDataProtectionProvider? protection = null, Sem.Authentication.Mail.IAuthMailTemplates? templates = null)
{
    public const string RequestedAction = "AccountDeletionRequested", ApprovedAction = "AccountDeleted", RejectedAction = "AccountDeletionRejected", CancelledAction = "AccountDeletionCancelled";
    public const int ReasonMin = 3, ReasonMax = 500, ListMax = 100;
    public const string KeyPurpose = "account-recovery-key:";

    /// <summary>本人の行を消す表と列。定義は復旧での再消去と共有する（<see cref="AccountErasure.Erased"/>）。</summary>
    public static readonly (string Table, string Column)[] Erased = AccountErasure.Erased;

    long Now => clock.GetUtcNow().ToUnixTimeSeconds();
    static string Iso(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("O");
    public static string KeyHash(string normalizedKey) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(KeyPurpose + normalizedKey)));

    const string KeyAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // 0・O・1・I を除く32字
    /// <summary>復旧キーを作る（20字＝100ビット）。表示形式は <c>SEM-XXXXX-XXXXX-XXXXX-XXXXX</c>。</summary>
    public static string NewKey()
    {
        var chars = RandomNumberGenerator.GetItems<char>(KeyAlphabet, 20);
        var s = new string(chars);
        return $"SEM-{s[..5]}-{s[5..10]}-{s[10..15]}-{s[15..]}";
    }
    /// <summary>入力されたキーを比較用に正規化する（大文字化・区切り除去・先頭の SEM を除く）。形式が違えばnull。</summary>
    public static string? NormalizeKey(string? raw)
    {
        if (raw is null || raw.Length > 64) return null;
        var s = new string(raw.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
        if (s.StartsWith("SEM", StringComparison.Ordinal)) s = s[3..];
        return s.Length == 20 && s.All(KeyAlphabet.Contains) ? s : null;
    }

    sealed record Actor(string Id, bool IsAdmin, bool Bootstrap, string DisplayName, string? Email);

    async Task<Actor?> ActorAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var u = await db.Users.AsNoTracking().Where(x => x.Id == s.UserId && x.Enabled && x.EmailConfirmed && x.SecurityStamp == s.Stamp)
            .Select(x => new Actor(x.Id, x.IsAdmin, x.Bootstrap, x.DisplayName, x.Email)).SingleOrDefaultAsync(ct);
        if (u is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return null;
        if (await db.DeletedAccounts.AsNoTracking().AnyAsync(d => d.UserId == s.UserId, ct)) return null;
        return u;
    }

    static string? BlockedReason(Actor a) => a.Bootstrap ? "特権アカウントは削除できません。" : a.IsAdmin ? "全体管理者のアカウントは削除できません。先に全体管理者の権限を外してください。" : null;

    static readonly TimeSpan Jst = TimeSpan.FromHours(9);
    /// <summary>未開催＝開催日の24時（翌日0時。日本時間）をまだ過ぎていない。日時を読めないイベントは、消さない側（未開催）として扱う。</summary>
    bool NotFinished(string? scheduledDate)
    {
        var at = EventListReader.Instant(scheduledDate);
        if (at is null) return true;
        var local = at.Value.ToOffset(Jst);
        var end = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, Jst).AddDays(1);
        return clock.GetUtcNow() < end;
    }

    /// <summary>未開催のイベントで、演奏の枠（曲のパート）に登録している件数と、観覧だけの登録のイベントID。削除された曲・パートは数えない。</summary>
    async Task<(string[] PartTitles, string[] SpectatorEventIds)> UpcomingAsync(string userId, CancellationToken ct)
    {
        var parts = await (from p in db.SongParts.AsNoTracking()
                           join s in db.Songs.AsNoTracking() on p.SongId equals s.Id
                           join d in db.EventPartDefinitions.AsNoTracking() on p.PartDefinitionId equals d.Id
                           join e in db.SessionEvents.AsNoTracking() on p.EventId equals e.Id
                           where p.AssignedUserId == userId && s.EventId == p.EventId && s.DeletedAt == null && d.EventId == p.EventId && d.DeletedAt == null
                           select new { e.Id, e.Title, e.ScheduledDate }).ToListAsync(ct);
        var titles = parts.Where(x => NotFinished(x.ScheduledDate)).Select(x => x.Title).Distinct().Take(3).ToArray();
        var spectators = await (from sp in db.EventSpectators.AsNoTracking()
                                join e in db.SessionEvents.AsNoTracking() on sp.EventId equals e.Id
                                where sp.UserId == userId
                                select new { e.Id, e.ScheduledDate }).ToListAsync(ct);
        return (titles, spectators.Where(x => NotFinished(x.ScheduledDate)).Select(x => x.Id).ToArray());
    }

    async Task<string?> UpcomingBlockAsync(string userId, CancellationToken ct)
    {
        var (titles, _) = await UpcomingAsync(userId, ct);
        return titles.Length == 0 ? null
            : "未開催のイベントへの参加登録があるため、削除を申請できません（" + string.Join("、", titles) + "）。先にイベントの参加登録をすべてキャンセルしてから、削除を申請してください。観覧だけの登録は妨げになりません（削除時に、未開催のイベントの観覧はキャンセルとして扱われます）。";
    }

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

    public async Task<AccountDeletionResult<AccountDeletionState>> GetStateAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var a = await ActorAsync(s, ct);
        if (a is null) return new(AccountDeletionStatus.Unauthorized);
        var pending = await db.AccountDeletionRequests.AsNoTracking().Where(r => r.UserId == a.Id && r.Status == "Pending").Select(r => new { r.Id, r.CreatedAt }).SingleOrDefaultAsync(ct);
        var blocked = BlockedReason(a) ?? (pending is null ? await UpcomingBlockAsync(a.Id, ct) : null);
        return new(AccountDeletionStatus.Ok, pending is null
            ? new AccountDeletionState("none", null, null, blocked is null, blocked)
            : new AccountDeletionState("pending", pending.Id, Iso(pending.CreatedAt), false, null));
    }

    public async Task<AccountDeletionResult<AccountDeletionState>> RequestAsync(AccountPasskeySession s, string reason, CancellationToken ct)
    {
        reason = reason.Trim();
        if (reason.Length is < ReasonMin or > ReasonMax || reason.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) return new(AccountDeletionStatus.Invalid);
        Actor? requester = null;
        AccountDeletionResult<AccountDeletionState> outcome;
        try
        {
            outcome = await WriteAsync(async () =>
            {
                var a = await ActorAsync(s, ct);
                if (a is null) return (new AccountDeletionResult<AccountDeletionState>(AccountDeletionStatus.Unauthorized), false);
                if (BlockedReason(a) is not null) return (new AccountDeletionResult<AccountDeletionState>(AccountDeletionStatus.Forbidden), false);
                if (await UpcomingBlockAsync(a.Id, ct) is { } upcoming) return (new AccountDeletionResult<AccountDeletionState>(AccountDeletionStatus.HasUpcoming, new AccountDeletionState("none", null, null, false, upcoming)), false);
                if (await db.AccountDeletionRequests.AnyAsync(r => r.UserId == a.Id && r.Status == "Pending", ct)) return (new AccountDeletionResult<AccountDeletionState>(AccountDeletionStatus.Conflict), false);
                var now = Now;
                var request = new AccountDeletionRequest { Id = Guid.NewGuid().ToString(), UserId = a.Id, Reason = reason, Status = "Pending", CreatedAt = now };
                db.AccountDeletionRequests.Add(request);
                db.Audits.Add(new Audit { Id = "adr:" + request.Id, ActorId = a.Id, Action = RequestedAction, EntityId = a.Id, At = now, Detail = "アカウント削除の申請" });
                await db.SaveChangesAsync(ct);
                var admins = await db.Users.AsNoTracking().Where(u => u.IsAdmin && u.Enabled).Select(u => u.Id).ToListAsync(ct);
                await InboxNotifications.AddAsync(db, "account-deletion-request", request.Id, admins, "アカウント削除の申請があります",
                    $"{a.DisplayName} さんがアカウントの削除を申請しました。メニューの「承認待ちボックス」で、理由を確認して承認または却下してください。", now, ct);
                await AdminNotificationPlanner.AdmitAsync(db, AdminNotificationKinds.AccountDeletionRequest, request.Id, admins, now, ct); // 管理者が選んだ受け取り方法（メール・Push）
                requester = a;
                return (new AccountDeletionResult<AccountDeletionState>(AccountDeletionStatus.Ok, new AccountDeletionState("pending", request.Id, Iso(now), false, null)), true);
            }, ct);
        }
        catch (DbUpdateException) { return new(AccountDeletionStatus.Conflict); }
        // QNT22：申請の受付を本人へメールで知らせる。送信はコミット後で、失敗しても申請は取り消さない（理由は載せない）。
        if (outcome.Status == AccountDeletionStatus.Ok && requester is { Email: { Length: > 0 } to } && SemMail.IsAvailable(mail))
            await SendReceiptAsync(to, outcome.Value!.RequestId!, requester.DisplayName, ct);
        return outcome;
    }

    async Task SendReceiptAsync(string recipient, string requestId, string displayName, CancellationToken ct)
    {
        var body = $"{displayName} さん\n\nSEM のアカウントの削除の申請を受け付けました。管理者が内容を確認し、承認または却下します。\n\n" +
                   "承認されると、アカウントは削除され、その旨と復旧キーをメールでお知らせします。却下された場合や、取り下げた場合は、アカウントはそのまま使えます。\n\n心当たりがない場合は、すぐにログインして申請を取り下げ、管理者へ連絡してください。\n";
        try
        {
            var (subject, text) = await Sem.Authentication.Mail.AuthMailComposer.ComposeAsync(templates, MailTemplateCatalog.AccountDeletionRequested, Name(displayName), "SEM アカウント削除の申請を受け付けました", body, ct);
            await mail!.SendAsync(new OutgoingEmail(SemMessageId.For("account-deletion-requested", requestId), recipient, subject, text), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException) { /* 受付の知らせが送れなくても申請は残す */ }
    }

    public async Task<AccountDeletionStatus> CancelAsync(AccountPasskeySession s, CancellationToken ct) =>
        await WriteAsync(async () =>
        {
            var a = await ActorAsync(s, ct);
            if (a is null) return (AccountDeletionStatus.Unauthorized, false);
            var now = Now;
            var changed = await db.AccountDeletionRequests.Where(r => r.UserId == a.Id && r.Status == "Pending")
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Cancelled").SetProperty(r => r.Reason, "").SetProperty(r => r.DecidedAt, now), ct);
            if (changed != 1) return (AccountDeletionStatus.NotFound, false);
            db.Audits.Add(new Audit { Id = Guid.NewGuid().ToString(), ActorId = a.Id, Action = CancelledAction, EntityId = a.Id, At = now, Detail = "アカウント削除の申請を本人が取り消し" });
            await db.SaveChangesAsync(ct);
            return (AccountDeletionStatus.Ok, true);
        }, ct);

    // ---- 全体管理者 -----------------------------------------------------------------------------

    public async Task<AccountDeletionStatus> AuthorizeAdminAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var a = await ActorAsync(s, ct);
        return a is null ? AccountDeletionStatus.Unauthorized : a.IsAdmin ? AccountDeletionStatus.Ok : AccountDeletionStatus.Forbidden;
    }

    public async Task<AccountDeletionResult<AccountDeletionPending[]>> ListAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var auth = await AuthorizeAdminAsync(s, ct);
        if (auth != AccountDeletionStatus.Ok) return new(auth);
        var rows = await (from r in db.AccountDeletionRequests.AsNoTracking()
                          join u in db.Users.AsNoTracking() on r.UserId equals u.Id
                          where r.Status == "Pending"
                          orderby r.CreatedAt, r.Id
                          select new { r.Id, r.UserId, u.DisplayName, r.Reason, r.CreatedAt }).Take(ListMax).ToListAsync(ct);
        return new(AccountDeletionStatus.Ok, rows.Select(r => new AccountDeletionPending(r.Id, r.UserId, r.DisplayName, r.Reason, Iso(r.CreatedAt))).ToArray());
    }

    /// <summary>却下または承認。承認は復旧キーのメールが受理されてから消去する（受理されなければ何も変えない）。</summary>
    public async Task<AccountDeletionStatus> DecideAsync(AccountPasskeySession s, string requestId, bool approve, CancellationToken ct, string? decisionReason = null)
    {
        var auth = await AuthorizeAdminAsync(s, ct);
        if (auth != AccountDeletionStatus.Ok) return auth;
        var request = await db.AccountDeletionRequests.AsNoTracking().Where(r => r.Id == requestId && r.Status == "Pending").Select(r => new { r.Id, r.UserId, r.Reason, r.CreatedAt }).SingleOrDefaultAsync(ct);
        if (request is null) return AccountDeletionStatus.NotFound;
        if (request.UserId == s.UserId) return AccountDeletionStatus.Forbidden;

        string? key = null, toEmail = null, toName = null;
        if (approve)
        {
            var target = await db.Users.AsNoTracking().Where(u => u.Id == request.UserId).Select(u => new { u.Email, u.IsAdmin, u.Bootstrap, u.DisplayName }).SingleOrDefaultAsync(ct);
            if (target is null) return AccountDeletionStatus.NotFound;
            if (target.IsAdmin || target.Bootstrap) return AccountDeletionStatus.Conflict;
            if (await UpcomingBlockAsync(request.UserId, ct) is not null) return AccountDeletionStatus.HasUpcoming; // 申請後に参加登録が増えた場合（キーのメールを送る前に止める）
            if (!SemMail.IsAvailable(mail) || string.IsNullOrEmpty(target.Email)) return AccountDeletionStatus.MailUnavailable;
            key = NewKey(); toEmail = target.Email; toName = target.DisplayName;
            if (!await SendKeyAsync(target.Email, request.Id, key, target.DisplayName, ct)) return AccountDeletionStatus.MailUnavailable;
        }

        try
        {
            return await WriteAsync(async () =>
            {
                var admin = await ActorAsync(s, ct);
                if (admin is not { IsAdmin: true }) return (admin is null ? AccountDeletionStatus.Unauthorized : AccountDeletionStatus.Forbidden, false);
                var now = Now;
                var changed = await db.AccountDeletionRequests.Where(r => r.Id == request.Id && r.Status == "Pending")
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, approve ? "Approved" : "Rejected").SetProperty(r => r.Reason, "").SetProperty(r => r.DecidedAt, now).SetProperty(r => r.DecidedBy, admin.Id), ct);
                if (changed != 1) return (AccountDeletionStatus.NotFound, false);
                if (!approve)
                {
                    db.Audits.Add(new Audit { Id = Guid.NewGuid().ToString(), ActorId = admin.Id, Action = RejectedAction, EntityId = request.UserId, At = now, Detail = "アカウント削除の申請を却下" });
                    ApprovalRecordWriter.Add(db, ApprovalRecordWriter.AccountDeletion, request.Id, null, request.UserId, admin.Id, false, request.CreatedAt, now, "アカウントの削除", request.Reason, decisionReason);
                    await db.SaveChangesAsync(ct);
                    await InboxNotifications.AddAsync(db, "account-deletion-rejected", request.Id, [request.UserId], "アカウント削除の申請は承認されませんでした",
                        "アカウントの削除は行われていません。心当たりがない場合や詳しい事情は、管理者へお問い合わせください。", now, ct);
                    return (AccountDeletionStatus.Ok, true);
                }
                var target = await db.Users.AsNoTracking().Where(u => u.Id == request.UserId).Select(u => new { u.IsAdmin, u.Bootstrap }).SingleOrDefaultAsync(ct);
                if (target is null || target.IsAdmin || target.Bootstrap) return (AccountDeletionStatus.Conflict, false);
                var (upcomingParts, upcomingSpectators) = await UpcomingAsync(request.UserId, ct); // 書込みの直前にもう一度（メールを送ったあとの追加登録）
                if (upcomingParts.Length > 0) return (AccountDeletionStatus.HasUpcoming, false);
                foreach (var eventId in upcomingSpectators) // 観覧のみは妨げにせず、未開催のイベントの観覧はキャンセルとして扱う（開催済みの観覧は履歴として残す）
                    await db.EventSpectators.Where(x => x.EventId == eventId && x.UserId == request.UserId).ExecuteDeleteAsync(ct);
                // 本人のキャンセル待ちは先に消す（消さずに繰り上げると、削除するアカウントが観覧へ繰り上がる）。そのあと、空いた枠へ先着のキャンセル待ちを繰り上げる（同じトランザクション）。
                await db.EventSpectatorWaits.Where(x => x.UserId == request.UserId).ExecuteDeleteAsync(ct);
                foreach (var eventId in upcomingSpectators)
                    await EventWaitlistService.PromoteAsync(db, eventId, clock.GetUtcNow(), ct);
                db.ChangeTracker.Clear();
                // QNT21：消去でメールアドレスが無くなるため、完了メールの宛先と表示名を暗号化して一時保存する（送信または7日で消す）。
                if (protection is not null && toEmail is not null)
                    db.AccountDeletionMails.Add(AccountDeletionMailer.Stash(protection, request.Id, toEmail, toName ?? "", now));
                db.DeletedAccounts.Add(new DeletedAccount { UserId = request.UserId, DeletedAt = now, RecoveryKeyHash = KeyHash(NormalizeKey(key)!), RequestId = request.Id });
                db.Audits.Add(new Audit { Id = Guid.NewGuid().ToString(), ActorId = admin.Id, Action = ApprovedAction, EntityId = request.UserId, At = now, Detail = "アカウント削除を承認し、個人情報を消去" });
                ApprovalRecordWriter.Add(db, ApprovalRecordWriter.AccountDeletion, request.Id, null, request.UserId, admin.Id, true, request.CreatedAt, now, "アカウントの削除", request.Reason, decisionReason); // 申請者の理由は、直後の消去（EraseAsync）で消える
                await db.SaveChangesAsync(ct);
                await EraseAsync(request.UserId, ct);
                return (AccountDeletionStatus.Ok, true);
            }, ct);
        }
        catch (Exception e) when (e is DbUpdateException or SqliteException) { return AccountDeletionStatus.Failed; }
    }

    // 消去のSQLは Sem.Hosting の AccountErasure と共有する（表名・列名は固定の定数だけで、利用者の入力は含まない。値はパラメーター）。
#pragma warning disable EF1002, EF1003
    async Task EraseAsync(string userId, CancellationToken ct)
    {
        foreach (var statement in AccountErasure.Statements(userId))
            await db.Database.ExecuteSqlRawAsync(statement.Sql, statement.Parameters.Select(p => (object)new SqliteParameter(p.Name, p.Value)).ToArray(), ct);
    }
#pragma warning restore EF1002, EF1003

    static Dictionary<string, string> Name(string displayName) => new(StringComparer.Ordinal) { ["display_name"] = displayName };

    async Task<bool> SendKeyAsync(string recipient, string requestId, string key, string displayName, CancellationToken ct)
    {
        var body = $"{displayName} さん\n\nSEM のアカウントの削除が承認されました。アカウントのメールアドレス・パスキー・プロフィールなどは削除されます（表示名と、参加登録などの履歴は残ります）。\n\n" +
                   $"復旧キー：{key}\n\nこのキーは、削除前のアカウントの履歴を新しいアカウントへ引き継ぐ復旧の申請に使います。キーはこのメールにだけ記載しています。再発行できませんので、大切に保管してください。キーを知る人は誰でも復旧を申請できるため、他の人へ見せないでください。\n" +
                   "復旧を申請できるのは、新しいアカウントの登録から1週間以内で、イベントへの参加登録などをしていない間だけです。\n\n心当たりがない場合は、すぐに管理者へ連絡してください。\n";
        try
        {
            var values = new Dictionary<string, string>(Name(displayName), StringComparer.Ordinal) { ["recovery_key"] = key };
            var (subject, text) = await Sem.Authentication.Mail.AuthMailComposer.ComposeAsync(templates, MailTemplateCatalog.AccountDeletionApproved, values, "SEM アカウント削除のお知らせと復旧キー", body, ct);
            var outcome = await mail!.SendAsync(new OutgoingEmail(SemMessageId.For("account-deleted", requestId), recipient, subject, text), ct);
            return outcome == EmailSendOutcome.Accepted;
        }
        catch (Exception e) when (e is not OperationCanceledException) { return false; }
    }
}
