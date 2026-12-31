using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>検証済みの判断入力。<c>Id</c> は招待依頼のID、コメントは正規化済み（空可）。</summary>
public sealed record InvitationDecisionInput(string OperationId, string Id, bool Approve, string Comment);
/// <summary>検証済みの直接発行の入力。目的は正規化済み（1〜500字）。</summary>
public sealed record InvitationDirectInput(string OperationId, string Purpose, int Count, int Days);
public sealed record DecidedRequestView(string Id, string Status, string DecidedAt);
public sealed record IssuedInvitationView(string Id, int Limit, int Uses, string CreatedAt, string ExpiresAt);
/// <summary>判断・直接発行の結果。招待リンクのトークンは含めない（表示は後続の専用APIだけ）。<c>Invalid</c> は依頼が存在しない（Code=notFound）。</summary>
public sealed record InvitationIssueResult(EventAdminStatus Status, DecidedRequestView? Request = null, IssuedInvitationView? Invitation = null, string? Code = null);

/// <summary>判断・直接発行の入力検査（WP23 PR②）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。</summary>
public static class InvitationIssueRules
{
    static readonly string[] DecisionFields = ["operationId", "decision", "comment"];
    static readonly string[] DirectFields = ["operationId", "purpose", "count", "days"];

    static (JsonProperty[] Properties, string OperationId) Open(JsonElement root, string[] fields)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvitationRequestInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length ||
            !fields.All(f => properties.Any(p => p.Name == f))) throw new InvitationRequestInputException("body");
        var op = properties.Single(p => p.Name == "operationId").Value;
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new InvitationRequestInputException("operationId");
        return (properties, opGuid.ToString("D"));
    }

    /// <summary>経路の依頼ID。GUIDの標準形（36字）だけ。</summary>
    public static string ParseId(string? id)
    {
        if (id is not { Length: 36 } || !Guid.TryParseExact(id, "D", out var guid) || guid == Guid.Empty) throw new InvitationRequestInputException("id");
        return guid.ToString("D");
    }

    public static InvitationDecisionInput ParseDecision(string requestId, JsonElement root)
    {
        var (properties, operationId) = Open(root, DecisionFields);
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var decision = P("decision");
        if (decision.ValueKind != JsonValueKind.String) throw new InvitationRequestInputException("decision");
        string? text;
        try { text = decision.GetString(); }
        catch (InvalidOperationException) { throw new InvitationRequestInputException("body"); }
        if (text is not ("Approved" or "Rejected")) throw new InvitationRequestInputException("decision");
        var comment = InvitationRequestRules.Text(P("comment"), "comment", allowEmpty: true);
        return new InvitationDecisionInput(operationId, requestId, text == "Approved", comment);
    }

    public static InvitationDirectInput ParseDirect(JsonElement root)
    {
        var (properties, operationId) = Open(root, DirectFields);
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var purpose = InvitationRequestRules.Text(P("purpose"), "purpose", allowEmpty: false);
        var count = P("count");
        if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var countValue) || countValue is < 1 or > InvitationRequestRules.CountMax) throw new InvitationRequestInputException("count");
        var days = P("days");
        if (days.ValueKind != JsonValueKind.Number || !days.TryGetInt32(out var daysValue) || daysValue is < 1 or > InvitationRequestRules.DaysMax) throw new InvitationRequestInputException("days");
        return new InvitationDirectInput(operationId, purpose, countValue, daysValue);
    }
}

/// <summary>
/// 招待依頼の判断（許可・拒否）と直接発行（WP23 PR②。UIは未接続）。<c>Invitations</c> を作る経路はこのサービスだけ（失効は後続の別サービス）。
/// 全体管理者だけ（毎回DBで確認し、claimを信用しない）。BEGIN IMMEDIATE の1トランザクション：操作者の再確認 → 冪等照合 → 依頼の読込と検査 →
/// <c>UPDATE ... WHERE Status = 'Pending'</c> の行数確認（1でなければ requestDecided）→ （許可のみ）招待1行 → 監査 → コミット。途中失敗・一意索引違反は全体を巻き戻す。
/// 判断の検査順：存在（notFound）→ 判断済み（requestDecided）→ （許可のみ）保存済みの人数・日数が範囲外（requestInvalid）→ 依頼者が停止中／メール未確認（requesterInactive）。拒否は招待を作らない。
/// 招待：トークンは32バイト乱数のBase64Url。<c>TokenHash = AuthenticationSession.Hash(token)</c>（登録開始 <c>JoinService</c> が照合する形式）、
/// <c>ProtectedToken</c> は目的別Data Protection（<see cref="ProtectorPurpose"/>）で保護した値。トークンは応答・監査・ログへ出さない。有効期限＝作成時刻＋日数×86400秒、人数＝<c>Limit</c>。
/// 冪等性（migrationなし）：判断は <c>Audits.Id = "ivd:" + H(actor|operationId) + ":" + H(要求の正規形)</c>（EntityId＝依頼ID）、直接発行は <c>"ivi:"</c>（EntityId＝招待ID）。
/// 同じ操作番号・同じ内容の再送は現在の状態を200で返し（再作成しない）、内容違いは409 operationId。
/// 監査種別は InvitationRequestApproved／InvitationRequestRejected／InvitationDirectIssued で、種別とIDだけ（コメント・目的・理由は書かない）。通知は書かない（WP25）。
/// </summary>
public sealed class InvitationIssueService(ApplicationDbContext db, TimeProvider clock, IDataProtectionProvider protection)
{
    public const string ProtectorPurpose = "SEM.Invitation.Link.v1";
    public const string ApprovedAction = "InvitationRequestApproved", RejectedAction = "InvitationRequestRejected", DirectAction = "InvitationDirectIssued";
    public const string SourceRequest = "Request", SourceDirect = "Direct";
    const string DecisionPrefix = "ivd:", DirectPrefix = "ivi:";
    // 判断結果の受信箱通知（WP25 PR①）。固定文言（コメント・トークン・リンクは含めない）。
    public const string DecisionNotificationKind = "InvitationDecided";
    public const string ApprovedNotificationTitle = "招待リンクの依頼が許可されました";
    public const string ApprovedNotificationBody = "招待リンクの依頼が許可されました。発行された招待リンクは招待の画面（#/invitations）で確認できます。";
    public const string RejectedNotificationTitle = "招待リンクの依頼は見送りとなりました";
    public const string RejectedNotificationBody = "招待リンクの依頼は見送りとなりました。結果は招待の画面（#/invitations）で確認できます。";
    const int SqliteConstraintUnique = 2067; // SQLITE_CONSTRAINT_UNIQUE

    sealed class Abort(InvitationIssueResult result) : Exception { public InvitationIssueResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static string Iso(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("O");
    static string Canonical(InvitationDecisionInput i) => JsonSerializer.Serialize(new object[] { i.Id, i.Approve ? "Approved" : "Rejected", i.Comment });
    static string Canonical(InvitationDirectInput i) => JsonSerializer.Serialize(new object[] { i.Purpose, i.Count, i.Days });
    static IssuedInvitationView ViewOf(string id, int limit, int uses, long created, long expires) => new(id, limit, uses, Iso(created), Iso(expires));

    // 通常セッションの再確認（Enabled・メール確認・SecurityStamp・失効）と、現在のDBの全体管理者権限。
    async Task<EventAdminStatus> AuthorizeCoreAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return EventAdminStatus.Unauthorized;
        return user.IsAdmin ? EventAdminStatus.Ok : EventAdminStatus.Forbidden;
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／403の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<EventAdminStatus> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var status = await AuthorizeCoreAsync(s, ct);
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventAdminStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public Task<InvitationIssueResult> DecideAsync(AccountPasskeySession s, InvitationDecisionInput input, CancellationToken ct) =>
        WriteAsync(() => DecideCoreAsync(s, input, ct), ct);

    public Task<InvitationIssueResult> IssueDirectAsync(AccountPasskeySession s, InvitationDirectInput input, CancellationToken ct) =>
        WriteAsync(() => DirectCoreAsync(s, input, ct), ct);

    async Task<InvitationIssueResult> WriteAsync(Func<Task<InvitationIssueResult>> core, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、判断済みの確認と更新の間に他の判断が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await core();
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (DbUpdateException e) when (e.InnerException is SqliteException { SqliteExtendedErrorCode: SqliteConstraintUnique })
            {
                // 1依頼1リンクの一意索引（RequestId）などへの違反。全体を巻き戻して競合として返す。
                await transaction.RollbackAsync(ct);
                return new(EventAdminStatus.Conflict, Code: "requestDecided");
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(EventAdminStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    // 招待のトークン。DBへ書くのはハッシュと保護済みの値だけで、平文はこのメソッドの外へ出さない。
    (string Hash, string Protected) NewToken()
    {
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        return (AuthenticationSession.Hash(token), protection.CreateProtector(ProtectorPurpose).Protect(token));
    }

    async Task<InvitationIssueResult> DecideCoreAsync(AccountPasskeySession s, InvitationDecisionInput input, CancellationToken ct)
    {
        var auth = await AuthorizeCoreAsync(s, ct);
        if (auth != EventAdminStatus.Ok) throw new Abort(new(auth));

        // 冪等再送：同じ（操作者, operationId）の記録があれば、要求の正規形が一致するときだけ現在の状態を返す。
        var prefix = DecisionPrefix + H(s.UserId + "|" + input.OperationId) + ":";
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => new { a.Id, a.EntityId }).ToListAsync(ct);
        previous = previous.Where(a => a.Id.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            var same = previous.FirstOrDefault(a => a.Id == key);
            if (same is null) throw new Abort(new(EventAdminStatus.Conflict, Code: "operationId"));
            var current = await ViewAsync(same.EntityId, ct);
            return current ?? throw new Abort(new(EventAdminStatus.Failed));
        }

        var request = await db.InvitationRequests.AsNoTracking().Where(r => r.Id == input.Id)
            .Select(r => new { r.UserId, r.Status, r.Count, r.Days, r.Reason, r.Created }).SingleOrDefaultAsync(ct);
        if (request is null) throw new Abort(new(EventAdminStatus.Invalid, Code: "notFound"));
        if (request.Status != InvitationRequestService.StatusPending) throw new Abort(new(EventAdminStatus.Conflict, Code: "requestDecided"));
        if (input.Approve)
        {
            if (request.Count is < 1 or > InvitationRequestRules.CountMax || request.Days is < 1 or > InvitationRequestRules.DaysMax)
                throw new Abort(new(EventAdminStatus.Conflict, Code: "requestInvalid"));
            if (!await db.Users.AsNoTracking().AnyAsync(u => u.Id == request.UserId && u.Enabled && u.EmailConfirmed, ct))
                throw new Abort(new(EventAdminStatus.Conflict, Code: "requesterInactive"));
        }

        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var status = input.Approve ? "Approved" : "Rejected";
        var comment = input.Comment.Length == 0 ? null : input.Comment;
        var requestId = input.Id;
        var pending = InvitationRequestService.StatusPending;
        // 判断済みの競合は、Pendingを条件にした更新の行数で確定する（読込と更新の間に他の判断が入っても二重にならない）。
        var changed = await db.InvitationRequests.Where(r => r.Id == requestId && r.Status == pending)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, status).SetProperty(r => r.DecidedBy, s.UserId)
                .SetProperty(r => r.DecidedAt, now).SetProperty(r => r.DecisionComment, comment), ct);
        if (changed != 1) throw new Abort(new(EventAdminStatus.Conflict, Code: "requestDecided"));

        IssuedInvitationView? issued = null;
        if (input.Approve)
        {
            var token = NewToken();
            var expires = now + request.Days * 86400L;
            var invitation = new Invitation
            {
                TokenHash = token.Hash, ProtectedToken = token.Protected, OwnerId = request.UserId, IssuerId = s.UserId, RequestId = requestId,
                Limit = request.Count, Uses = 0, Expires = expires, Created = now, IssuanceSource = SourceRequest
            };
            db.Invitations.Add(invitation);
            issued = ViewOf(invitation.Id, invitation.Limit, 0, now, expires);
        }
        // ---- 監査：種別とIDだけ（コメント・理由は書かない）。同じコミット。
        db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = input.Approve ? ApprovedAction : RejectedAction, EntityId = requestId, At = now });
        ApprovalRecordWriter.Add(db, ApprovalRecordWriter.InvitationRequest, requestId, null, request.UserId, s.UserId, input.Approve, request.Created, now,
            "招待リンクの発行（" + request.Count + "人・" + request.Days + "日）", request.Reason, comment);
        if (await db.SaveChangesAsync(ct) != (input.Approve ? 3 : 2)) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        // ---- 受信箱通知：依頼者へ1件（Pending条件の更新が1行だった場合だけここへ来る）。無効・未確認の依頼者は対象外にするだけで、判断は成功させる。同じトランザクション。
        var requester = await db.Users.AsNoTracking().Where(u => u.Id == request.UserId && u.Enabled && u.EmailConfirmed
            && !db.UserServiceNoticeOptOuts.Any(o => o.UserId == u.Id && o.Kind == ServiceNoticeKinds.InvitationDecided)).Select(u => u.Id).ToListAsync(ct); // 本人がオフにした種類（招待の依頼の結果）は送らない。判断は成功させる
        await InboxNotifications.AddAsync(db, DecisionNotificationKind, requestId, requester,
            input.Approve ? ApprovedNotificationTitle : RejectedNotificationTitle, input.Approve ? ApprovedNotificationBody : RejectedNotificationBody, now, ct);
        db.ChangeTracker.Clear();
        return new(EventAdminStatus.Ok, new DecidedRequestView(requestId, status, Iso(now)), issued is null ? null : new(issued.Id, issued.Limit, issued.Uses, issued.CreatedAt, issued.ExpiresAt));
    }

    // 判断済みの依頼の現在の状態（再送の応答）。
    async Task<InvitationIssueResult?> ViewAsync(string requestId, CancellationToken ct)
    {
        var row = await db.InvitationRequests.AsNoTracking().Where(r => r.Id == requestId).Select(r => new { r.Id, r.Status, r.DecidedAt }).SingleOrDefaultAsync(ct);
        if (row is null || row.DecidedAt is not { } decided) return null;
        var invitation = await db.Invitations.AsNoTracking().Where(i => i.RequestId == requestId)
            .Select(i => new { i.Id, i.Limit, i.Uses, i.Created, i.Expires }).SingleOrDefaultAsync(ct);
        return new(EventAdminStatus.Ok, new DecidedRequestView(row.Id, row.Status, Iso(decided)),
            invitation is null ? null : ViewOf(invitation.Id, invitation.Limit, invitation.Uses, invitation.Created, invitation.Expires));
    }

    async Task<InvitationIssueResult> DirectCoreAsync(AccountPasskeySession s, InvitationDirectInput input, CancellationToken ct)
    {
        var auth = await AuthorizeCoreAsync(s, ct);
        if (auth != EventAdminStatus.Ok) throw new Abort(new(auth));

        var prefix = DirectPrefix + H(s.UserId + "|" + input.OperationId) + ":";
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";";
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => new { a.Id, a.EntityId }).ToListAsync(ct);
        previous = previous.Where(a => a.Id.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            var same = previous.FirstOrDefault(a => a.Id == key);
            if (same is null) throw new Abort(new(EventAdminStatus.Conflict, Code: "operationId"));
            var row = await db.Invitations.AsNoTracking().Where(i => i.Id == same.EntityId && i.IssuerId == s.UserId && i.IssuanceSource == SourceDirect)
                .Select(i => new { i.Id, i.Limit, i.Uses, i.Created, i.Expires }).SingleOrDefaultAsync(ct);
            if (row is null) throw new Abort(new(EventAdminStatus.Failed));
            return new(EventAdminStatus.Ok, Invitation: ViewOf(row.Id, row.Limit, row.Uses, row.Created, row.Expires));
        }

        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var expires = now + input.Days * 86400L;
        var token = NewToken();
        var invitation = new Invitation
        {
            TokenHash = token.Hash, ProtectedToken = token.Protected, OwnerId = s.UserId, IssuerId = s.UserId, RequestId = null,
            Limit = input.Count, Uses = 0, Expires = expires, Created = now, Purpose = input.Purpose, IssuanceSource = SourceDirect
        };
        db.Invitations.Add(invitation);
        var directAfter = AuditState.Build(("状態", "有効"), ("使える回数", input.Count), ("有効日数", input.Days));
        db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = DirectAction, EntityId = invitation.Id, At = now, AfterState = directAfter });
        if (await db.SaveChangesAsync(ct) != 2) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventAdminStatus.Ok, Invitation: ViewOf(invitation.Id, input.Count, 0, now, expires));
    }
}
