using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum ReceptionCancelStatus { Ok, Unauthorized, NotFound, Conflict, Failed }

/// <summary>受付取消の結果。<c>Cancelled</c> が false のときは取消済み（何も書かない）。<c>Version</c> は取消後（または現在）の受付状態の版。</summary>
public sealed record ReceptionCancelOutcome(string ReceptionId, bool Cancelled, long Version);
/// <summary><c>Code</c> は operationId／receptionChanged／versionChanged。versionChanged では CurrentVersion を付ける。</summary>
public sealed record ReceptionCancelResult(ReceptionCancelStatus Status, ReceptionCancelOutcome? Outcome = null, string? Code = null, long CurrentVersion = 0);

/// <summary>
/// 管理者による受付取消（WP19 PR④）。受付行は<b>削除せず</b>、<c>CancelledAt／CancelledBy</c> だけを条件付きUPDATEで入れる（読取も削除しない）。理由は受け取らず保存しない。
/// <c>EventReceptions</c>・<c>EventReceptionStates</c>・<c>ReceptionOperations</c> を書く経路は受付完了サービスとこのサービスだけ。
/// 権限は受付完了と同型（全体管理者または担当管理者・毎回DB確認。非担当・不明は同じNotFound）。
/// BEGIN IMMEDIATE の1トランザクション：権限再確認 → 冪等（<c>"rcc:"+H(操作者|イベント|operationId)</c>・<c>RequestHash</c>＝内容のSHA-256。同内容は元の結果、別内容は409 operationId）→
/// 受付がこのイベントに無ければ409 receptionChanged → 取消済みなら200 already（何も書かない）→ 版違いは409 versionChanged →
/// <c>CancelledAt IS NULL</c> 条件のUPDATE（行数1を確認）→ 受付状態の版+1（条件付きUPDATE）→ 操作記録（Kind=Cancel）＋監査（種類だけ）→ 同じコミット。
/// </summary>
public sealed class ReceptionCancelService(ApplicationDbContext db, TimeProvider clock)
{
    public const string CancelledAction = "ReceptionCancelled";
    public const string KindCancel = "Cancel";
    const string KeyPrefix = "rcc:";

    sealed class Abort(ReceptionCancelResult result) : Exception { public ReceptionCancelResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    // 通常セッションの再確認と、対象イベントの管理権限（全体管理者または担当管理者）。非担当・不明は同じNotFound。Hiddenでも管理者は対象にできる。
    async Task<ReceptionCancelStatus> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return ReceptionCancelStatus.Unauthorized;
        var e = await db.SessionEvents.AsNoTracking().Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is null || !user.IsAdmin && !e.Admins.Any(x => x.UserId == s.UserId)) return ReceptionCancelStatus.NotFound;
        return ReceptionCancelStatus.Ok;
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<ReceptionCancelStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var status = await AuthorizeCoreAsync(s, eventId, ct);
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return ReceptionCancelStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<ReceptionCancelResult> CancelAsync(AccountPasskeySession s, string eventId, string operationId, string receptionId, long expectedVersion, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、判定と更新の間に他の取消・受付が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await CancelCoreAsync(s, eventId, operationId, receptionId, expectedVersion, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or JsonException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(ReceptionCancelStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<ReceptionCancelResult> CancelCoreAsync(AccountPasskeySession s, string eventId, string operationId, string receptionId, long expectedVersion, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var status = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != ReceptionCancelStatus.Ok) throw new Abort(new(status));
        var me = s.UserId;

        // 冪等：同じ（操作者, イベント, operationId）の記録があれば、同じ内容のときだけ元の結果を返す（別内容は409 operationId）。
        var operationKey = KeyPrefix + H(me + "|" + eventId + "|" + operationId);
        var requestHash = AuthenticationSession.Hash(string.Join("|", "cancel", receptionId, expectedVersion.ToString(CultureInfo.InvariantCulture)));
        var previous = await db.ReceptionOperations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == operationKey, ct);
        if (previous is not null)
        {
            if (previous.RequestHash != requestHash || previous.EventId != eventId || previous.ActorId != me || previous.Kind != KindCancel || previous.ReceptionId != receptionId)
                throw new Abort(new(ReceptionCancelStatus.Conflict, Code: "operationId"));
            return new(ReceptionCancelStatus.Ok, new(receptionId, true, expectedVersion + 1));
        }

        // 受付がこのイベントに無い（他イベントの受付ID・存在しないID）は区別せず receptionChanged。
        var reception = await db.EventReceptions.AsNoTracking().Where(r => r.Id == receptionId && r.EventId == eventId)
            .Select(r => new { r.UserId, r.CancelledAt }).SingleOrDefaultAsync(ct);
        if (reception is null) throw new Abort(new(ReceptionCancelStatus.Conflict, Code: "receptionChanged"));

        // 受付状態の版（行なし＝0）。
        var current = await db.EventReceptionStates.AsNoTracking().Where(x => x.EventId == eventId && x.UserId == reception.UserId).Select(x => (long?)x.RowVersion).SingleOrDefaultAsync(ct);

        // 取消済み：何も書かず現在の版を返す（同時の取消に負けた側もここへ来る）。
        if (reception.CancelledAt is not null) return new(ReceptionCancelStatus.Ok, new(receptionId, false, current ?? 0));

        if ((current ?? 0) != expectedVersion) throw new Abort(new(ReceptionCancelStatus.Conflict, Code: "versionChanged", CurrentVersion: current ?? 0));

        var stamp = ProfileQrService.Format(now);
        var updated = await db.EventReceptions.Where(r => r.Id == receptionId && r.EventId == eventId && r.CancelledAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.CancelledAt, stamp).SetProperty(r => r.CancelledBy, me), ct);
        if (updated != 1) throw new Abort(new(ReceptionCancelStatus.Failed));

        // 受付状態：行なしは版1で作成、あれば RowVersion == expected の条件付きUPDATE（行数1を確認）。
        var nextVersion = expectedVersion + 1;
        if (current is null) db.EventReceptionStates.Add(new EventReceptionState { EventId = eventId, UserId = reception.UserId, RowVersion = nextVersion });
        else
        {
            var rows = await db.EventReceptionStates.Where(x => x.EventId == eventId && x.UserId == reception.UserId && x.RowVersion == expectedVersion)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.RowVersion, x => x.RowVersion + 1), ct);
            if (rows != 1) throw new Abort(new(ReceptionCancelStatus.Conflict, Code: "versionChanged", CurrentVersion: current.Value));
        }
        db.ReceptionOperations.Add(new ReceptionOperation { Id = operationKey, EventId = eventId, ActorId = me, RequestHash = requestHash, ReceptionId = receptionId, Kind = KindCancel, At = stamp });
        // 監査：受付取消の事実だけ（EntityIdはイベントID）。参加者・氏名・メモ・トークンは書かない。同じコミット。
        db.Audits.Add(new Audit { ActorId = me, Action = CancelledAction, EntityId = eventId, At = now.ToUnixTimeSeconds() });
        var expectedWrites = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expectedWrites) throw new Abort(new(ReceptionCancelStatus.Failed));
        db.ChangeTracker.Clear();
        return new(ReceptionCancelStatus.Ok, new(receptionId, true, nextVersion));
    }
}
