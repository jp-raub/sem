using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace Sem.Web.Core;

/// <summary>短縮案の1つの削減。Field＝prep（曲の準備）／duration（進行の所要時間）。曲の演奏（Duration）は対象にしない。</summary>
public sealed record ShorteningCut(string PartId, string Title, string Field, int BeforeSeconds, int AfterSeconds);

/// <summary>短縮案。Target＝目標の終了時刻（null＝行なし）。Delay＝現在の遅れ、Absorbed＝案で吸収できる秒、Remaining＝案を適用しても残る遅れ（いずれも秒）。Token＝入力（凍結計画・実績・見積・方針・運営版）のSHA-256（64桁の16進・小文字）。</summary>
public sealed record ShorteningProposal(string Token, DateTimeOffset? Target, long DelaySeconds, long AbsorbedSeconds, long RemainingSeconds, ShorteningCut[] Cuts);

/// <summary>
/// 短縮案の計算（WP20 PR④）。読取専用の純粋計算で、保存形式（凍結した当初計画・実績・見積・当日の短縮方針・運営版）だけを入力にする。
/// 目標＝当初計画の終了予定（PlannedEndAt。なければ当初計画の最終終了）、遅れ＝最新の最終終了−目標（秒切上げ）。先頭の行から順に、
/// 開場・いずれかの点が記録済みの行・短縮を許可していない行を除き、曲は準備だけ（最短＝MinPrepSeconds）・進行は所要時間だけ（最短＝MinDurationSeconds）を削る。
/// 削減量は最短時間の範囲で、目標に収まる最大の秒数（繰上げ・分単位の切上げの段差を考慮した二分探索）。曲の演奏（Duration）は入力にも出力にも扱わない。
/// 計算が日時の範囲を超えるときは <see cref="OverflowException"/>／<see cref="ArgumentOutOfRangeException"/>。
/// </summary>
public static class ShorteningCalculator
{
    static long Delay(DateTimeOffset end, DateTimeOffset target) => Math.Max(0, (long)Math.Ceiling((end - target).TotalSeconds));

    public static ShorteningProposal Build(string eventId, long version, ProgressPlan plan, IEnumerable<ProgressMark> storedMarks, IEnumerable<ProgressEstimate> storedEstimates, IEnumerable<EventShorteningPolicy> storedPolicies)
    {
        var marks = storedMarks.ToArray();
        var estimates = storedEstimates.Select(e => new ProgressEstimate { EventId = e.EventId, PartId = e.PartId, PrepSeconds = e.PrepSeconds, DurationSeconds = e.DurationSeconds }).ToList();
        var policies = storedPolicies.Where(p => p.Scope == "Live").ToDictionary(p => p.PartId, StringComparer.Ordinal);

        var canonical = JsonSerializer.Serialize(new
        {
            algorithm = "shortening-v1", eventId, version, plan = plan.Serialize(),
            marks = marks.OrderBy(m => m.PartId, StringComparer.Ordinal).ThenBy(m => m.Point, StringComparer.Ordinal).Select(m => new { m.PartId, m.Point, m.At }).ToArray(),
            estimates = estimates.OrderBy(e => e.PartId, StringComparer.Ordinal).Select(e => new { e.PartId, e.PrepSeconds, e.DurationSeconds }).ToArray(),
            policies = policies.Values.OrderBy(p => p.PartId, StringComparer.Ordinal).Select(p => new { p.PartId, p.AllowPrep, p.MinPrepSeconds, p.AllowDuration, p.MinDurationSeconds }).ToArray()
        });
        var token = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));

        var rows = ProgressCalculator.Calculate(plan, marks, estimates);
        if (rows.Length == 0) return new(token, null, 0, 0, 0, []);
        var target = ProgressCalculator.Parse(plan.PlannedEndAt) ?? ProgressCalculator.Parse(plan.Rows[^1].End)!.Value;
        var end = rows[^1].Point("End")!.Latest;
        var initialDelay = Delay(end, target);
        var cuts = new List<ShorteningCut>();
        foreach (var row in rows)
        {
            if (end <= target) break;
            // いずれかの点が記録済みの行は、準備中のものも含めて行全体を対象外にする。
            if (row.Plan.Kind == "Opening" || row.Points.Any(p => p.Actual is not null) || !policies.TryGetValue(row.Plan.Id, out var policy)) continue;
            var song = row.Plan.Kind == "Song";
            if (!(song ? policy.AllowPrep : policy.AllowDuration)) continue;
            var before = song ? row.PrepSeconds!.Value : row.LengthSeconds;
            var minimum = song ? policy.MinPrepSeconds : policy.MinDurationSeconds;
            if (minimum >= before) continue;
            var edit = estimates.SingleOrDefault(e => e.PartId == row.Plan.Id);
            if (edit is null) { edit = new ProgressEstimate { EventId = eventId, PartId = row.Plan.Id }; estimates.Add(edit); }
            DateTimeOffset Evaluate(int seconds)
            {
                if (song) edit.PrepSeconds = seconds; else edit.DurationSeconds = seconds;
                return ProgressCalculator.Calculate(plan, marks, estimates)[^1].Point("End")!.Latest;
            }
            var after = minimum;
            if (Evaluate(minimum) <= target)
            {
                // 目標に収まる最大の秒数（削りすぎない）。分単位の切上げの段差があるため、削った秒数＝回復した秒数ではない。
                var low = minimum; var high = before;
                while (low < high)
                {
                    var middle = low + (high - low + 1L) / 2;
                    if (Evaluate((int)middle) <= target) low = (int)middle; else high = (int)middle - 1;
                }
                after = low;
            }
            end = Evaluate(after);
            if (after < before) cuts.Add(new(row.Plan.Id, row.Plan.Title, song ? "prep" : "duration", before, after));
        }
        var remaining = Delay(end, target);
        return new(token, target, initialDelay, initialDelay - remaining, remaining, [.. cuts]);
    }
}
