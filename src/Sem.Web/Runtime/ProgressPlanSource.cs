using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 当日進行の「当初計画」の取得（WP20）。進行状態があれば凍結済みの <c>PlanJson</c> だけを厳格に読み、なければ現在のタイムテーブルから計算する（何も書かない）。
/// 読取（ProgressReader）と記録（ProgressRecordService）で同じ計算を使う。計算できない・保存データが不正なときは null（呼び出し側は422にする）。
/// </summary>
static class ProgressPlanSource
{
    public static async Task<ProgressPlan?> LoadAsync(ApplicationDbContext db, SessionEvent e, EventProgressState? state, CancellationToken ct)
    {
        ProgressPlan? plan = null;
        if (state is not null) plan = ProgressPlan.Parse(state.PlanJson);
        else
        {
            var songs = await db.Songs.AsNoTracking().Where(x => x.EventId == e.Id && x.DeletedAt == null).ToArrayAsync(ct);
            var parts = await db.TimeParts.AsNoTracking().Where(x => x.EventId == e.Id && x.DeletedAt == null).ToArrayAsync(ct);
            if (EventDetailReader.StoredEventValid(e) && parts.Count(x => x.Kind == "Song") == songs.Length && parts.Where(x => x.Kind == "Song").Select(x => x.SongId).Distinct().Count() == songs.Length)
            {
                try { plan = ProgressPlan.FromTimetable(e, TimetableCalculator.Calculate(e, parts, songs), songs.ToDictionary(x => x.Id, StringComparer.Ordinal)); }
                catch (ValidationException) { }
            }
        }
        return plan is null || ProgressPlan.Parse(plan.Serialize()) is null ? null : plan;
    }
}
