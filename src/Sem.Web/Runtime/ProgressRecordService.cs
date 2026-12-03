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

public enum ProgressRecordStatus { Ok, Unauthorized, NotFound, Invalid, Conflict, Failed }

/// <summary>記録された1点（時刻はサーバーが決めた yyyy-MM-ddTHH:mm:ss.fffZ）。連鎖で同時に記録される2点目も含む。</summary>
public sealed record ProgressRecordedMark(string PartId, string Point, string At);
/// <summary><c>Replayed</c> は同じ操作番号の再送で元の結果を返したとき true。</summary>
public sealed record ProgressRecordOutcome(long Version, ProgressRecordedMark[] Marks, bool Replayed);
/// <summary><c>Code</c> は operationId／notEventDay／versionChanged／stateChanged／timeReversed。versionChanged では CurrentVersion を付ける。</summary>
public sealed record ProgressRecordResult(ProgressRecordStatus Status, ProgressRecordOutcome? Outcome = null, string? Code = null, long CurrentVersion = 0);

/// <summary>
/// 管理者による当日進行の記録（WP20 PR②）。<c>EventProgressStates</c>・<c>ProgressMarks</c>・<c>ProgressOperations</c> を書く経路はこのサービスだけ（見積・承認は後続のPR）。実績は追加だけで、更新・削除はしない（誤記録の取消・訂正は提供しない）。
/// 権限は受付完了と同型（全体管理者または担当管理者・毎回DB確認。非担当・不明は同じNotFound）。
/// BEGIN IMMEDIATE の1トランザクション：権限再確認 → 冪等（<c>"prr:"+H(操作者|イベント|operationId)</c>・同内容は元の結果を replayed、別内容は409 operationId）→
/// 当初計画の取得（不能は422）→ 操作期間（409 notEventDay）→ 進行状態の版（409 versionChanged）→ 次の操作との一致（409 stateChanged）→ 時刻の逆行（409 timeReversed）→
/// 実績の追加（連鎖は同一時刻の2点）＋進行状態（初回は当初計画を PlanJson へ凍結して版1でINSERT、以降は条件付きUPDATEで行数1を確認）＋操作記録＋監査（種類だけ）→ 同じコミット。
/// 時刻は TimeProvider だけ（入力に時刻はない）。予定を過ぎても実績を自動生成しない。ログ・例外へ内容を渡さない。
/// </summary>
public sealed class ProgressRecordService(ApplicationDbContext db, TimeProvider clock)
{
    public const string RecordedAction = "ProgressRecorded";
    public const string KindRecord = "Record";
    const string KeyPrefix = "prr:";

    sealed class Abort(ProgressRecordResult result) : Exception { public ProgressRecordResult Result { get; } = result; }
    sealed record Stored(long Version, ProgressRecordedMark[] Marks);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static Abort Conflict(string code, long current = 0) => new(new(ProgressRecordStatus.Conflict, Code: code, CurrentVersion: current));

    async Task<ProgressRecordStatus> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return ProgressRecordStatus.Unauthorized;
        var e = await db.SessionEvents.AsNoTracking().Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is null || !user.IsAdmin && !e.Admins.Any(x => x.UserId == s.UserId)) return ProgressRecordStatus.NotFound;
        return ProgressRecordStatus.Ok;
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<ProgressRecordStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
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
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return ProgressRecordStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<ProgressRecordResult> RecordAsync(AccountPasskeySession s, string eventId, string operationId, long expectedVersion, string partId, string point, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、判定と追加の間に他の記録が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await RecordCoreAsync(s, eventId, operationId, expectedVersion, partId, point, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException { InnerException: SqliteException { SqliteExtendedErrorCode: 2067 or 1555 } })
            {
                // 実績の主キー違反＝同じ点がすでに記録されている。全体を巻き戻して stateChanged。
                await transaction.RollbackAsync(ct);
                return new(ProgressRecordStatus.Conflict, Code: "stateChanged");
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or JsonException or OverflowException or ArgumentOutOfRangeException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(ProgressRecordStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<ProgressRecordResult> RecordCoreAsync(AccountPasskeySession s, string eventId, string operationId, long expectedVersion, string partId, string point, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var status = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != ProgressRecordStatus.Ok) throw new Abort(new(status));
        var me = s.UserId;

        // 冪等：同じ（操作者, イベント, operationId）の記録があれば、同じ内容のときだけ元の結果を返す（別内容は409 operationId）。
        var operationKey = KeyPrefix + H(me + "|" + eventId + "|" + operationId);
        var fingerprint = AuthenticationSession.Hash(string.Join("|", "record", partId, point, expectedVersion.ToString(CultureInfo.InvariantCulture)));
        var previous = await db.ProgressOperations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == operationKey, ct);
        if (previous is not null)
        {
            if (previous.Fingerprint != fingerprint || previous.EventId != eventId || previous.ActorId != me || previous.Kind != KindRecord) throw Conflict("operationId");
            var stored = JsonSerializer.Deserialize<Stored>(previous.ResultJson, Json);
            if (stored?.Marks is null) throw new Abort(new(ProgressRecordStatus.Failed));
            return new(ProgressRecordStatus.Ok, new(stored.Version, stored.Marks, true));
        }

        var e = await db.SessionEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is null) throw new Abort(new(ProgressRecordStatus.NotFound));
        var state = await db.EventProgressStates.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == eventId, ct);
        var plan = await ProgressPlanSource.LoadAsync(db, e, state, ct);
        if (plan is null) throw new Abort(new(ProgressRecordStatus.Invalid));
        if (!ProgressCalculator.IsEventDay(e.ScheduledDate, now)) throw Conflict("notEventDay");
        var current = state?.RowVersion ?? 0;
        if (current != expectedVersion) throw Conflict("versionChanged", current);

        var marks = await db.ProgressMarks.AsNoTracking().Where(x => x.EventId == eventId).ToArrayAsync(ct);
        var estimates = await db.ProgressEstimates.AsNoTracking().Where(x => x.EventId == eventId).ToArrayAsync(ct);
        ProgressRowState[] rows;
        try { rows = ProgressCalculator.Calculate(plan, marks, estimates); }
        catch (Exception x) when (x is OverflowException or ArgumentOutOfRangeException) { throw new Abort(new(ProgressRecordStatus.Invalid)); }
        var next = ProgressCalculator.Next(rows);
        if (next is null || next.PartId != partId || next.Point != point) throw Conflict("stateChanged");

        // 時刻の逆行：サーバー時刻（ミリ秒）が既存の実績の最大時刻より前なら拒否（同時刻は可）。実績は書き換えない。
        var stamp = ProgressCalculator.Format(now);
        var at = ProgressCalculator.Parse(stamp)!.Value;
        foreach (var m in marks)
        {
            if (ProgressCalculator.Parse(m.At) is not { } existing) throw new Abort(new(ProgressRecordStatus.Invalid));
            if (at < existing) throw Conflict("timeReversed");
        }

        var recorded = new List<ProgressRecordedMark> { new(next.PartId, next.Point, stamp) };
        if (next.AlsoPartId is not null) recorded.Add(new(next.AlsoPartId, next.AlsoPoint!, stamp));

        // 進行状態：行なしは当初計画を凍結して版1で作成、あれば RowVersion == expected の条件付きUPDATE（行数1を確認）。
        var nextVersion = expectedVersion + 1;
        if (state is null) db.EventProgressStates.Add(new EventProgressState { EventId = eventId, RowVersion = nextVersion, SourceVersion = e.RowVersion, PlanJson = plan.Serialize(), CreatedAt = stamp });
        else
        {
            var updated = await db.EventProgressStates.Where(x => x.EventId == eventId && x.RowVersion == expectedVersion)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.RowVersion, x => x.RowVersion + 1), ct);
            if (updated != 1) throw Conflict("versionChanged", current);
        }
        var resultJson = JsonSerializer.Serialize(new Stored(nextVersion, [.. recorded]), Json);
        db.ProgressOperations.Add(new ProgressOperation { Id = operationKey, EventId = eventId, ActorId = me, Kind = KindRecord, At = stamp, Fingerprint = fingerprint, ResultJson = resultJson });
        foreach (var m in recorded) db.ProgressMarks.Add(new ProgressMark { EventId = eventId, PartId = m.PartId, Point = m.Point, At = m.At, ActorId = me, OperationId = operationKey });
        // 監査：記録の事実だけ（EntityIdはイベントID）。部品・点・時刻は書かない。同じコミット。
        db.Audits.Add(new Audit { ActorId = me, Action = RecordedAction, EntityId = eventId, At = now.ToUnixTimeSeconds() });
        var expectedWrites = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expectedWrites) throw new Abort(new(ProgressRecordStatus.Failed));
        db.ChangeTracker.Clear();
        return new(ProgressRecordStatus.Ok, new(nextVersion, [.. recorded], false));
    }
}
