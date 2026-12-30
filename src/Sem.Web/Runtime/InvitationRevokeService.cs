using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>検証済みの緊急失効の入力。<c>Id</c> は招待のID、理由は正規化済み（1〜500字）。</summary>
public sealed record InvitationRevokeInput(string OperationId, string Id, string Reason);
public sealed record RevokedInvitationView(string Id, string State, string RevokedAt);
/// <summary>失効の結果。<c>Invalid</c> は招待が存在しない（Code=notFound）。</summary>
public sealed record InvitationRevokeResult(EventAdminStatus Status, RevokedInvitationView? Invitation = null, string? Code = null);

/// <summary>緊急失効の入力検査（WP23 PR③）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。</summary>
public static class InvitationRevokeRules
{
    static readonly string[] Fields = ["operationId", "reason"];

    public static InvitationRevokeInput Parse(string invitationId, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvitationRequestInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new InvitationRequestInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var op = P("operationId");
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new InvitationRequestInputException("operationId");
        return new InvitationRevokeInput(opGuid.ToString("D"), invitationId, InvitationRequestRules.Text(P("reason"), "reason", allowEmpty: false));
    }
}

/// <summary>
/// 招待の緊急失効（WP23 PR③。UIは未接続）。全体管理者だけ（毎回DBで確認し、claimを信用しない）。
/// BEGIN IMMEDIATE の1トランザクション：操作者の再確認 → 冪等照合 → <c>UPDATE Invitations SET Disabled=1, RevokedBy, RevokedAt, RevocationReason, ProtectedToken=''
/// WHERE Id=? AND Disabled=0 AND RevokedAt IS NULL</c> の行数確認（1でなければ、存在しない＝notFound／失効済み＝alreadyRevoked）→ 監査1行 → コミット。
/// <c>TokenHash</c> は残す（失効済みトークンは不明トークンと同じ扱いになる）。期限切れ・満員・旧記録のリンクも失効できる。
/// 緊急失効は新規登録だけを拒否する。書くのは <c>Invitations</c> の該当1行と <c>Audits</c> の1行だけで、既存ユーザー（SecurityStamp・Enabled・InvitationId）、
/// パスキー、セッションの失効記録、確認チケット、プロフィール等は一切書かない。
/// 冪等性（migrationなし）：<c>Audits.Id = "ivr:" + H(actor|operationId) + ":" + H(要求の正規形＝招待ID・理由)</c>（EntityId＝招待ID）。
/// 同じ操作番号・同じ内容の再送は現在の状態を200で返し、内容違いは409 operationId。
/// 監査種別は InvitationEmergencyRevoked で、種別とIDだけ（理由は書かない）。通知は書かない（WP25）。
/// </summary>
public sealed class InvitationRevokeService(ApplicationDbContext db, TimeProvider clock)
{
    public const string AuditAction = "InvitationEmergencyRevoked", StateDisabled = "Disabled";
    const string KeyPrefix = "ivr:";
    const int SqliteConstraintUnique = 2067; // SQLITE_CONSTRAINT_UNIQUE

    sealed class Abort(InvitationRevokeResult result) : Exception { public InvitationRevokeResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static string Iso(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("O");
    static string Canonical(InvitationRevokeInput i) => JsonSerializer.Serialize(new object[] { i.Id, i.Reason });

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

    public async Task<InvitationRevokeResult> RevokeAsync(AccountPasskeySession s, InvitationRevokeInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、失効と他の書込みの間に割り込ませない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await CoreAsync(s, input, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (DbUpdateException e) when (e.InnerException is SqliteException { SqliteExtendedErrorCode: SqliteConstraintUnique })
            {
                // 同じ冪等キーの監査が同時に入った場合など。全体を巻き戻して競合として返す。
                await transaction.RollbackAsync(ct);
                return new(EventAdminStatus.Conflict, Code: "operationId");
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

    async Task<InvitationRevokeResult> CoreAsync(AccountPasskeySession s, InvitationRevokeInput input, CancellationToken ct)
    {
        var auth = await AuthorizeCoreAsync(s, ct);
        if (auth != EventAdminStatus.Ok) throw new Abort(new(auth));

        // 冪等再送：同じ（操作者, operationId）の記録があれば、要求の正規形が一致するときだけ現在の状態を返す。
        var prefix = KeyPrefix + H(s.UserId + "|" + input.OperationId) + ":";
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => new { a.Id, a.EntityId }).ToListAsync(ct);
        previous = previous.Where(a => a.Id.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            var same = previous.FirstOrDefault(a => a.Id == key);
            if (same is null) throw new Abort(new(EventAdminStatus.Conflict, Code: "operationId"));
            var row = await db.Invitations.AsNoTracking().Where(i => i.Id == same.EntityId && i.Disabled && i.RevokedAt != null)
                .Select(i => new { i.Id, i.RevokedAt }).SingleOrDefaultAsync(ct);
            if (row is null) throw new Abort(new(EventAdminStatus.Failed));
            return new(EventAdminStatus.Ok, new RevokedInvitationView(row.Id, StateDisabled, Iso(row.RevokedAt!.Value)));
        }

        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var id = input.Id; var actor = s.UserId; var reason = input.Reason;
        // 失効済みの競合は、未失効を条件にした更新の行数で確定する。TokenHash は残し、保護済みトークンだけ消す。
        var changed = await db.Invitations.Where(i => i.Id == id && !i.Disabled && i.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.Disabled, true).SetProperty(i => i.RevokedBy, actor).SetProperty(i => i.RevokedAt, (long?)now)
                .SetProperty(i => i.RevocationReason, reason).SetProperty(i => i.ProtectedToken, ""), ct);
        if (changed != 1)
        {
            var exists = await db.Invitations.AsNoTracking().AnyAsync(i => i.Id == id, ct);
            throw new Abort(exists ? new(EventAdminStatus.Conflict, Code: "alreadyRevoked") : new(EventAdminStatus.Invalid, Code: "notFound"));
        }
        // ---- 監査：種別とIDだけ（理由は書かない）。同じコミット。
        var revokeBefore = AuditState.Build(("状態", "有効"));
        var revokeAfter = AuditState.Build(("状態", "無効（取り消し済み）"));
        db.Audits.Add(new Audit { Id = key, ActorId = actor, Action = AuditAction, EntityId = id, At = now, BeforeState = revokeBefore, AfterState = revokeAfter });
        if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventAdminStatus.Ok, new RevokedInvitationView(id, StateDisabled, Iso(now)));
    }
}
