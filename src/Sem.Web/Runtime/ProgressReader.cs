using System.ComponentModel.DataAnnotations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum ProgressStatus { Ok, Unauthorized, NotFound, Invalid, Failed }
public sealed record ProgressCurrent(string PartId, string Kind, string Title, string Phase, string Target, string TargetKind);
public sealed record ProgressNextRow(string PartId, string Kind, string Title, string? PrepStart, string Start, string End);
public sealed record ProgressMine(string PartId, string Title, string PrepStart, string Start);
public sealed record ProgressPointView(string Point, string Original, string Latest, string? Actual);
public sealed record ProgressShorten(bool Allow, int MinSeconds);
public sealed record ProgressManagerRow(string PartId, string Kind, string Title, string Artist, string Icon, string Status, int? PrepSeconds, int LengthSeconds, int? PrepInput, ProgressPointView[] Points, ProgressShorten? Shorten, bool Estimable);
public sealed record ProgressManagerView(ProgressManagerRow[] Rows, ProgressNextAction? NextAction, bool CanRecord, string? Target);
public sealed record ProgressBody(bool Started, long Version, long DeltaMilliseconds, bool Behind, ProgressCurrent? Current, ProgressNextRow? Next, ProgressMine[] Mine, ProgressManagerView? Manager);
public sealed record ProgressView(bool Manager, string ServerNow, bool EventDay, ProgressBody? Body);
public sealed record ProgressResult(ProgressStatus Status, ProgressView? View = null);

/// <summary>
/// 当日進行の読取（WP20 PR①。<c>GET /api/ui/events/{id}/progress</c>）。通常セッションの本人だけ（毎回DBで確認し、claimを信用しない）。
/// 見えるイベント（Hiddenは管理者だけ）なら、全体管理者・担当管理者は管理者投影、それ以外は参加者投影。不明・見えない・不正は区別せずNotFound。
/// 読取専用（BEGIN DEFERRED の1スナップショット）で、何も書かない（進行状態も作らない）。時刻は TimeProvider だけ。
/// 当初計画は、進行状態がなければ現在のタイムテーブルから計算し、あれば凍結済みの PlanJson だけを使う。参加者名・メール・回答・受付メモは読まない。
/// </summary>
public sealed class ProgressReader(ApplicationDbContext db, TimeProvider clock)
{
    public async Task<ProgressResult> ReadAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var now = clock.GetUtcNow().ToUniversalTime();
            var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
            if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return new(ProgressStatus.Unauthorized);
            var e = await db.SessionEvents.AsNoTracking().Include(x => x.Phases).Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
            var phase = e is null ? null : EventListReader.Effective(e, now);
            var manage = e is not null && (user.IsAdmin || e.Admins.Any(x => x.UserId == s.UserId));
            if (e is null || phase is null || ProgressCalculator.Parse(e.ScheduledDate) is null || phase.Kind == "Hidden" && !manage) return new(ProgressStatus.NotFound);
            var nowText = ProgressCalculator.Format(now);
            if (!ProgressCalculator.IsEventDay(e.ScheduledDate, now)) { await snapshot.CommitAsync(ct); return new(ProgressStatus.Ok, new(manage, nowText, false, null)); }

            var state = await db.EventProgressStates.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == eventId, ct);
            var songs = await db.Songs.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).ToArrayAsync(ct);
            ProgressPlan? plan;
            if (state is not null) plan = ProgressPlan.Parse(state.PlanJson);
            else
            {
                var parts = await db.TimeParts.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).ToArrayAsync(ct);
                plan = null;
                if (EventDetailReader.StoredEventValid(e) && parts.Count(x => x.Kind == "Song") == songs.Length && parts.Where(x => x.Kind == "Song").Select(x => x.SongId).Distinct().Count() == songs.Length)
                {
                    try { plan = ProgressPlan.FromTimetable(e, TimetableCalculator.Calculate(e, parts, songs), songs.ToDictionary(x => x.Id, StringComparer.Ordinal)); }
                    catch (ValidationException) { }
                }
            }
            if (plan is null || ProgressPlan.Parse(plan.Serialize()) is null) return new(ProgressStatus.Invalid);

            var marks = await db.ProgressMarks.AsNoTracking().Where(x => x.EventId == eventId).ToArrayAsync(ct);
            var estimates = await db.ProgressEstimates.AsNoTracking().Where(x => x.EventId == eventId).ToArrayAsync(ct);
            var policies = manage ? await db.EventShorteningPolicies.AsNoTracking().Where(x => x.EventId == eventId && x.Scope == "Live").ToArrayAsync(ct) : [];
            var mySongs = (await db.SongParts.AsNoTracking().Where(p => p.EventId == eventId && p.AssignedUserId == s.UserId &&
                    db.EventPartDefinitions.Any(d => d.Id == p.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null)).Select(p => p.SongId).ToArrayAsync(ct)).ToHashSet(StringComparer.Ordinal);

            ProgressRowState[] rows;
            try { rows = ProgressCalculator.Calculate(plan, marks, estimates); }
            catch (Exception x) when (x is OverflowException or ArgumentOutOfRangeException) { return new(ProgressStatus.Invalid); }
            var next = ProgressCalculator.Next(rows);
            var health = ProgressCalculator.Health(rows, now);
            var current = rows.FirstOrDefault(r => r.Status != "done");
            var following = current is null ? null : rows.Skip(Array.IndexOf(rows, current) + 1).FirstOrDefault();
            static string T(DateTimeOffset v) => ProgressCalculator.Format(v);

            ProgressCurrent? cur = null;
            if (current is not null && next is not null)
            {
                var targetPoint = current.Point(next.Point)!;
                cur = new(current.Plan.Id, Kind(current.Plan.Kind), current.Plan.Title, current.Status, T(targetPoint.Latest), next.Point);
            }
            var nxt = following is null ? null : new ProgressNextRow(following.Plan.Id, Kind(following.Plan.Kind), following.Plan.Title, following.Point("PrepStart") is { } fp ? T(fp.Latest) : null, T(following.Point("Start")!.Latest), T(following.Point("End")!.Latest));
            var mine = rows.Where(r => r.Plan.Kind == "Song" && r.Plan.SongId is not null && mySongs.Contains(r.Plan.SongId))
                .Select(r => new ProgressMine(r.Plan.Id, r.Plan.Title, T(r.Point("PrepStart")!.Latest), T(r.Point("Start")!.Latest))).ToArray();

            ProgressManagerView? manager = null;
            if (manage)
            {
                var policy = policies.ToDictionary(x => x.PartId, StringComparer.Ordinal);
                ProgressShorten? Shorten(ProgressRowState r) => r.Plan.Kind == "Opening" || !policy.TryGetValue(r.Plan.Id, out var p) ? null :
                    r.Plan.Kind == "Song" ? new(p.AllowPrep, p.MinPrepSeconds) : new(p.AllowDuration, p.MinDurationSeconds);
                var target = plan.PlannedEndAt ?? (plan.Rows.Length == 0 ? null : plan.Rows[^1].End);
                manager = new(rows.Select(r => new ProgressManagerRow(r.Plan.Id, Kind(r.Plan.Kind), r.Plan.Title, r.Plan.Artist, r.Plan.Icon, r.Status, r.PrepSeconds, r.LengthSeconds, r.PrepInput,
                        r.Points.Select(p => new ProgressPointView(p.Point, T(p.Original), T(p.Latest), p.Actual is { } a ? T(a) : null)).ToArray(), Shorten(r), r.Estimable)).ToArray(), next, next is not null, target);
            }
            await snapshot.CommitAsync(ct);
            return new(ProgressStatus.Ok, new(manage, nowText, true, new(marks.Length > 0, state?.RowVersion ?? 0, health.DeltaMilliseconds, health.Behind, cur, nxt, mine, manager)));
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(ProgressStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    static string Kind(string kind) => kind switch { "Opening" => "opening", "Song" => "song", _ => "transition" };
}
