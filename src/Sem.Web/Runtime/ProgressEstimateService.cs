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

public enum ProgressEstimateStatus { Ok, Unauthorized, NotFound, Invalid, BadRequest, Conflict, Failed }

/// <summary><c>Replayed</c> は同じ操作番号の再送で元の結果を返したとき true。</summary>
public sealed record ProgressEstimateOutcome(long Version, bool Replayed);
/// <summary><c>Code</c>：409は notEventDay／versionChanged／partChanged／partLocked／operationId、400は durationSeconds／prepSeconds／minSeconds／range。versionChanged では CurrentVersion を付ける。</summary>
public sealed record ProgressEstimateResult(ProgressEstimateStatus Status, ProgressEstimateOutcome? Outcome = null, string? Code = null, long CurrentVersion = 0);
/// <summary>当日見積の入力。<c>Prep</c>／<c>Duration</c> は null（曲の準備＝計画のまま）を含む。</summary>
public sealed record ProgressEstimateInput(string PartId, int? Prep, int? Duration, bool Allow, int MinSeconds);

/// <summary>
/// 管理者による当日見積の保存（WP20 PR③）。<c>ProgressEstimates</c> と当日（Live）の <c>EventShorteningPolicies</c> を書く経路はこのサービスだけ。
/// 曲は準備（<c>PrepSeconds</c>。null＝計画のまま、0＝準備なし）だけを見積り、演奏（<c>DurationSeconds</c>）は常にnullで保存し短縮も許可しない（AllowDuration=false）。進行は所要時間だけで、短縮可否は所要時間（AllowDuration）に対応する。
/// 権限は記録と同型（全体管理者または担当管理者・毎回DB確認。非担当・不明は同じNotFound）。
/// BEGIN IMMEDIATE の1トランザクション：権限再確認 → 冪等（<c>"pre:"+H(操作者|イベント|operationId)</c>）→ 当初計画の取得（不能は422）→ 409 notEventDay → 409 versionChanged →
/// 409 partChanged（凍結計画にない行）→ 409 partLocked（開場・終了済み・演奏開始済みの曲）→ 400（型依存：durationSeconds／prepSeconds／minSeconds）→ 400 range（連鎖が計算不能）→
/// 初回は当初計画を PlanJson へ凍結して版1でINSERT（以降は条件付きUPDATEで行数1を確認）＋見積のupsert＋短縮方針のupsert＋操作記録＋監査（種類だけ）→ 同じコミット。
/// 当初計画（PlanJson）は書き換えない。ログ・例外へ内容を渡さない。
/// </summary>
public sealed class ProgressEstimateService(ApplicationDbContext db, TimeProvider clock)
{
    public const string SavedAction = "ProgressEstimateSaved";
    public const string KindEstimate = "Estimate";
    const string KeyPrefix = "pre:";

    sealed class Abort(ProgressEstimateResult result) : Exception { public ProgressEstimateResult Result { get; } = result; }
    sealed record Stored(long Version);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static Abort Conflict(string code, long current = 0) => new(new(ProgressEstimateStatus.Conflict, Code: code, CurrentVersion: current));
    static Abort Bad(string code) => new(new(ProgressEstimateStatus.BadRequest, Code: code));
    static string Num(int? v) => v is null ? "n" : v.Value.ToString(CultureInfo.InvariantCulture);

    async Task<ProgressEstimateStatus> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return ProgressEstimateStatus.Unauthorized;
        var e = await db.SessionEvents.AsNoTracking().Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is null || !user.IsAdmin && !e.Admins.Any(x => x.UserId == s.UserId)) return ProgressEstimateStatus.NotFound;
        return ProgressEstimateStatus.Ok;
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<ProgressEstimateStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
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
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return ProgressEstimateStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<ProgressEstimateResult> SaveAsync(AccountPasskeySession s, string eventId, string operationId, long expectedVersion, ProgressEstimateInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、判定と書込みの間に他の操作が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await SaveCoreAsync(s, eventId, operationId, expectedVersion, input, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or JsonException or OverflowException or ArgumentOutOfRangeException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(ProgressEstimateStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<ProgressEstimateResult> SaveCoreAsync(AccountPasskeySession s, string eventId, string operationId, long expectedVersion, ProgressEstimateInput input, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var status = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != ProgressEstimateStatus.Ok) throw new Abort(new(status));
        var me = s.UserId;

        // 冪等：同じ（操作者, イベント, operationId）の操作があれば、同じ内容のときだけ元の結果を返す（別内容は409 operationId）。
        var operationKey = KeyPrefix + H(me + "|" + eventId + "|" + operationId);
        var fingerprint = AuthenticationSession.Hash(string.Join("|", "estimate", input.PartId, Num(input.Prep), Num(input.Duration), input.Allow ? "1" : "0", input.MinSeconds.ToString(CultureInfo.InvariantCulture), expectedVersion.ToString(CultureInfo.InvariantCulture)));
        var previous = await db.ProgressOperations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == operationKey, ct);
        if (previous is not null)
        {
            if (previous.Fingerprint != fingerprint || previous.EventId != eventId || previous.ActorId != me || previous.Kind != KindEstimate) throw Conflict("operationId");
            var stored = JsonSerializer.Deserialize<Stored>(previous.ResultJson, Json);
            if (stored is null) throw new Abort(new(ProgressEstimateStatus.Failed));
            return new(ProgressEstimateStatus.Ok, new(stored.Version, true));
        }

        var e = await db.SessionEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is null) throw new Abort(new(ProgressEstimateStatus.NotFound));
        var state = await db.EventProgressStates.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == eventId, ct);
        var plan = await ProgressPlanSource.LoadAsync(db, e, state, ct);
        if (plan is null) throw new Abort(new(ProgressEstimateStatus.Invalid));
        if (!ProgressCalculator.IsEventDay(e.ScheduledDate, now)) throw Conflict("notEventDay");
        var current = state?.RowVersion ?? 0;
        if (current != expectedVersion) throw Conflict("versionChanged", current);

        var marks = await db.ProgressMarks.AsNoTracking().Where(x => x.EventId == eventId).ToArrayAsync(ct);
        var estimates = await db.ProgressEstimates.AsNoTracking().Where(x => x.EventId == eventId).ToArrayAsync(ct);
        ProgressRowState[] rows;
        try { rows = ProgressCalculator.Calculate(plan, marks, estimates); }
        catch (Exception x) when (x is OverflowException or ArgumentOutOfRangeException) { throw new Abort(new(ProgressEstimateStatus.Invalid)); }
        var row = rows.FirstOrDefault(r => r.Plan.Id == input.PartId);
        if (row is null) throw Conflict("partChanged"); // 凍結した当初計画にない行
        if (!row.Estimable) throw Conflict("partLocked"); // 開場・終了済み・演奏開始済みの曲

        // 型依存の入力検査（曲は演奏の長さを見積れない／進行は準備を持たない）。
        var song = row.Plan.Kind == "Song";
        if (song && input.Duration is not null) throw Bad("durationSeconds");
        if (!song && input.Prep is not null) throw Bad("prepSeconds");
        if (!song && input.Duration is null) throw Bad("durationSeconds");
        var value = song ? input.Prep ?? row.Plan.PrepSeconds!.Value : input.Duration!.Value; // 曲の準備が null（計画のまま）のときは凍結計画の実効の準備秒
        if (input.Allow && input.MinSeconds > value) throw Bad("minSeconds");
        var min = input.Allow ? input.MinSeconds : value;

        // 連鎖が計算不能（日時の範囲外）になる見積は受け付けない。
        var applied = estimates.Where(x => x.PartId != input.PartId).Append(new ProgressEstimate { EventId = eventId, PartId = input.PartId, PrepSeconds = song ? input.Prep : null, DurationSeconds = song ? null : input.Duration }).ToArray();
        try { ProgressCalculator.Calculate(plan, marks, applied); }
        catch (Exception x) when (x is OverflowException or ArgumentOutOfRangeException) { throw Bad("range"); }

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
        db.ProgressOperations.Add(new ProgressOperation { Id = operationKey, EventId = eventId, ActorId = me, Kind = KindEstimate, At = stamp, Fingerprint = fingerprint, ResultJson = JsonSerializer.Serialize(new Stored(nextVersion), Json) });

        // 見積のupsert：曲は準備だけ（DurationSeconds は常にnull）、進行は所要時間だけ。
        var estimate = await db.ProgressEstimates.SingleOrDefaultAsync(x => x.EventId == eventId && x.PartId == input.PartId, ct);
        if (estimate is null) db.ProgressEstimates.Add(new ProgressEstimate { EventId = eventId, PartId = input.PartId, PrepSeconds = song ? input.Prep : null, DurationSeconds = song ? null : input.Duration });
        else { estimate.PrepSeconds = song ? input.Prep : null; estimate.DurationSeconds = song ? null : input.Duration; }

        // 当日（Live）の短縮方針のupsert：曲は準備だけ許可し（AllowDuration=false）、進行は所要時間だけ許可する。許可しないときの最短＝見積値。
        var policy = await db.EventShorteningPolicies.SingleOrDefaultAsync(x => x.EventId == eventId && x.PartId == input.PartId && x.Scope == "Live", ct);
        policy ??= db.EventShorteningPolicies.Add(new EventShorteningPolicy { EventId = eventId, PartId = input.PartId, Scope = "Live", MinPrepSeconds = song ? min : 0, MinDurationSeconds = song ? row.LengthSeconds : min }).Entity;
        if (song) { policy.AllowPrep = input.Allow; policy.MinPrepSeconds = min; policy.AllowDuration = false; }
        else { policy.AllowDuration = input.Allow; policy.MinDurationSeconds = min; policy.AllowPrep = false; }

        // 監査：保存の事実だけ（EntityIdはイベントID）。部品・秒数・短縮可否は書かない。同じコミット。
        db.Audits.Add(new Audit { ActorId = me, Action = SavedAction, EntityId = eventId, At = now.ToUnixTimeSeconds() });
        var expectedWrites = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expectedWrites) throw new Abort(new(ProgressEstimateStatus.Failed));
        db.ChangeTracker.Clear();
        return new(ProgressEstimateStatus.Ok, new(nextVersion, false));
    }
}
