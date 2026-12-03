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

public enum ProgressShorteningStatus { Ok, Unauthorized, NotFound, Invalid, BadRequest, Conflict, Failed }

/// <summary><c>Replayed</c> は同じ操作番号の再送で元の結果を返したとき true。</summary>
public sealed record ProgressShorteningOutcome(long Version, ShorteningCut[] Cuts, long RemainingSeconds, bool Replayed);
/// <summary><c>Code</c>：409は notEventDay／versionChanged／proposalChanged／noCuts／operationId。versionChanged では CurrentVersion を付ける。</summary>
public sealed record ProgressShorteningResult(ProgressShorteningStatus Status, ProgressShorteningOutcome? Outcome = null, string? Code = null, long CurrentVersion = 0);

/// <summary>
/// 管理者による短縮案の承認（WP20 PR④）。短縮案を適用して <c>ProgressEstimates</c> を更新し、<c>ShorteningOperations</c>（Kind=Approve）を書く経路はこのサービスだけ。
/// 権限は見積と同型（全体管理者または担当管理者・毎回DB確認。非担当・不明は同じNotFound）。
/// BEGIN IMMEDIATE の1トランザクション：権限再確認 → 冪等（<c>"sha:"+H(操作者|イベント|operationId)</c>）→ 当初計画の取得（不能は422）→ 409 notEventDay → 409 versionChanged →
/// 短縮案の再計算（保存済みの当初計画・実績・見積・当日方針から。クライアントの削減量は受け取らない）→ トークン不一致は409 proposalChanged → 削る枠なしは409 noCuts →
/// 削る枠を見積へ反映（準備＝PrepSeconds の明示秒、進行＝DurationSeconds。曲の演奏は書かない）＋初回は当初計画を PlanJson へ凍結して版1でINSERT（以降は条件付きUPDATEで行数1を確認）＋操作記録＋監査（種類だけ）→ 同じコミット。
/// 当初計画（PlanJson）・実績・短縮方針は書き換えない。承認後も health（当初計画との比較）は変わらない（将来の回復で遅れを隠さない）。ログ・例外へ内容を渡さない。
/// </summary>
public sealed class ProgressShorteningService(ApplicationDbContext db, TimeProvider clock)
{
    public const string ApprovedAction = "ShorteningApproved";
    public const string KindApprove = "Approve";
    const string KeyPrefix = "sha:";

    sealed class Abort(ProgressShorteningResult result) : Exception { public ProgressShorteningResult Result { get; } = result; }
    sealed record Stored(long Version, long RemainingSeconds, ShorteningCut[] Cuts);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static Abort Conflict(string code, long current = 0) => new(new(ProgressShorteningStatus.Conflict, Code: code, CurrentVersion: current));

    async Task<ProgressShorteningStatus> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return ProgressShorteningStatus.Unauthorized;
        var e = await db.SessionEvents.AsNoTracking().Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is null || !user.IsAdmin && !e.Admins.Any(x => x.UserId == s.UserId)) return ProgressShorteningStatus.NotFound;
        return ProgressShorteningStatus.Ok;
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<ProgressShorteningStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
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
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return ProgressShorteningStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<ProgressShorteningResult> ApproveAsync(AccountPasskeySession s, string eventId, string operationId, long expectedVersion, string proposalToken, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、判定と書込みの間に他の操作が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await ApproveCoreAsync(s, eventId, operationId, expectedVersion, proposalToken, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or JsonException or OverflowException or ArgumentOutOfRangeException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(ProgressShorteningStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<ProgressShorteningResult> ApproveCoreAsync(AccountPasskeySession s, string eventId, string operationId, long expectedVersion, string proposalToken, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var status = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != ProgressShorteningStatus.Ok) throw new Abort(new(status));
        var me = s.UserId;

        // 冪等：同じ（操作者, イベント, operationId）の承認があれば、同じ内容のときだけ元の結果を返す（別内容は409 operationId）。
        var operationKey = KeyPrefix + H(me + "|" + eventId + "|" + operationId);
        var fingerprint = AuthenticationSession.Hash(string.Join("|", "approve", expectedVersion.ToString(CultureInfo.InvariantCulture), proposalToken));
        var previous = await db.ShorteningOperations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == operationKey, ct);
        if (previous is not null)
        {
            if (previous.Fingerprint != fingerprint || previous.EventId != eventId || previous.ActorId != me || previous.Kind != KindApprove) throw Conflict("operationId");
            var stored = JsonSerializer.Deserialize<Stored>(previous.ResultJson, Json);
            if (stored is null) throw new Abort(new(ProgressShorteningStatus.Failed));
            return new(ProgressShorteningStatus.Ok, new(stored.Version, stored.Cuts, stored.RemainingSeconds, true));
        }

        var e = await db.SessionEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is null) throw new Abort(new(ProgressShorteningStatus.NotFound));
        var state = await db.EventProgressStates.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == eventId, ct);
        var plan = await ProgressPlanSource.LoadAsync(db, e, state, ct);
        if (plan is null) throw new Abort(new(ProgressShorteningStatus.Invalid));
        if (!ProgressCalculator.IsEventDay(e.ScheduledDate, now)) throw Conflict("notEventDay");
        var current = state?.RowVersion ?? 0;
        if (current != expectedVersion) throw Conflict("versionChanged", current);

        // 短縮案をトランザクション内で再計算し、承認の対象（トークン）と一致するときだけ適用する。
        var marks = await db.ProgressMarks.AsNoTracking().Where(x => x.EventId == eventId).ToArrayAsync(ct);
        var estimates = await db.ProgressEstimates.AsNoTracking().Where(x => x.EventId == eventId).ToArrayAsync(ct);
        var policies = await db.EventShorteningPolicies.AsNoTracking().Where(x => x.EventId == eventId && x.Scope == "Live").ToArrayAsync(ct);
        ShorteningProposal proposal;
        try { proposal = ShorteningCalculator.Build(eventId, current, plan, marks, estimates, policies); }
        catch (Exception x) when (x is OverflowException or ArgumentOutOfRangeException) { throw new Abort(new(ProgressShorteningStatus.Invalid)); }
        if (!string.Equals(proposal.Token, proposalToken, StringComparison.Ordinal)) throw Conflict("proposalChanged");
        if (proposal.Cuts.Length == 0) throw Conflict("noCuts");

        var stamp = ProgressCalculator.Format(now);
        // 進行状態：行なしは当初計画を凍結して版1で作成、あれば RowVersion == expected の条件付きUPDATE（行数1を確認）。既存の PlanJson は書き換えない。
        var nextVersion = expectedVersion + 1;
        if (state is null) db.EventProgressStates.Add(new EventProgressState { EventId = eventId, RowVersion = nextVersion, SourceVersion = e.RowVersion, PlanJson = plan.Serialize(), CreatedAt = stamp });
        else
        {
            var updated = await db.EventProgressStates.Where(x => x.EventId == eventId && x.RowVersion == expectedVersion)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.RowVersion, x => x.RowVersion + 1), ct);
            if (updated != 1) throw Conflict("versionChanged", current);
        }

        // 削る枠を見積へ反映：曲は準備（PrepSeconds の明示秒）、進行は所要時間（DurationSeconds）。曲の演奏（DurationSeconds）は書かない。
        var tracked = await db.ProgressEstimates.Where(x => x.EventId == eventId).ToDictionaryAsync(x => x.PartId, StringComparer.Ordinal, ct);
        foreach (var cut in proposal.Cuts)
        {
            var prep = cut.Field == "prep";
            if (!tracked.TryGetValue(cut.PartId, out var estimate)) { estimate = db.ProgressEstimates.Add(new ProgressEstimate { EventId = eventId, PartId = cut.PartId }).Entity; tracked[cut.PartId] = estimate; }
            if (prep) estimate.PrepSeconds = cut.AfterSeconds; else estimate.DurationSeconds = cut.AfterSeconds;
        }
        db.ShorteningOperations.Add(new ShorteningOperation { Id = operationKey, EventId = eventId, ActorId = me, Kind = KindApprove, At = stamp, Fingerprint = fingerprint, ResultJson = JsonSerializer.Serialize(new Stored(nextVersion, proposal.RemainingSeconds, proposal.Cuts), Json) });

        // 監査：承認の事実だけ（EntityIdはイベントID）。部品・秒数・操作番号・トークンは書かない。同じコミット。
        db.Audits.Add(new Audit { ActorId = me, Action = ApprovedAction, EntityId = eventId, At = now.ToUnixTimeSeconds() });
        var expectedWrites = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expectedWrites) throw new Abort(new(ProgressShorteningStatus.Failed));
        db.ChangeTracker.Clear();
        return new(ProgressShorteningStatus.Ok, new(nextVersion, proposal.Cuts, proposal.RemainingSeconds, false));
    }
}
