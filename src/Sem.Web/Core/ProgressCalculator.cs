using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sem.Web.Runtime;
namespace Sem.Web.Core;

/// <summary>当日進行の「当初計画」の1行（凍結形式）。時刻はすべてUTCのミリ秒表記。PrepSeconds＝計画時点の実効の準備秒（曲のみ）、PrepInput＝曲自身の準備秒の設定（null＝イベント既定）。</summary>
public sealed record ProgressPlanRow(string Id, string Kind, string Title, string Artist, string Icon, string? SongId, string? PrepStart, string Start, string End, int LengthSeconds, int? PrepSeconds, int? PrepInput);

/// <summary>当初計画。進行開始前は現在のタイムテーブルから作り、最初の書込みで <c>EventProgressStates.PlanJson</c> へ凍結する（凍結は後続のPR）。凍結後はこの形式だけを読む。</summary>
public sealed record ProgressPlan(int V, string ScheduledDate, bool RoundStarts, int DefaultPrepSeconds, string? PlannedEndAt, ProgressPlanRow[] Rows)
{
    public const int Version = 1;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    /// <summary>保存された PlanJson を厳格に読む。形式・種類・時刻・秒数・重複・並びが不正なら null（呼び出し側は422にする）。</summary>
    public static ProgressPlan? Parse(string json)
    {
        try
        {
            var p = JsonSerializer.Deserialize<ProgressPlan>(json, Json);
            return p is not null && p.Valid() ? p : null;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException) { return null; }
    }

    /// <summary>現在のタイムテーブルから当初計画を作る（読取専用。何も保存しない）。</summary>
    public static ProgressPlan FromTimetable(SessionEvent e, CalculatedTimetable table, IReadOnlyDictionary<string, Song> songs) => new(Version, ProgressCalculator.Format(TimetableCalculator.Instant(e.ScheduledDate)), e.RoundStarts, e.DefaultPrepSeconds,
        e.PlannedEndAt is null ? null : ProgressCalculator.Format(TimetableCalculator.Instant(e.PlannedEndAt)),
        table.Rows.Select(r => new ProgressPlanRow(r.Id, r.Kind, r.Title, r.Artist, r.Icon, r.SongId, r.PrepStart is { } ps ? ProgressCalculator.Format(ps) : null, ProgressCalculator.Format(r.Start), ProgressCalculator.Format(r.End), r.LengthSeconds, r.ConfiguredPrepSeconds,
            r.SongId is not null && songs.TryGetValue(r.SongId, out var s) ? s.PrepSeconds : null)).ToArray());

    bool Valid()
    {
        if (V != Version || Rows is null || ProgressCalculator.Parse(ScheduledDate) is null || DefaultPrepSeconds < 0 || PlannedEndAt is not null && ProgressCalculator.Parse(PlannedEndAt) is null) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset? last = null;
        for (var i = 0; i < Rows.Length; i++)
        {
            var r = Rows[i];
            if (r is null || string.IsNullOrEmpty(r.Id) || r.Id.Length > 128 || !ids.Add(r.Id) || r.Title is null || r.Artist is null || r.Icon is null || r.LengthSeconds < 0) return false;
            if (r.Kind is not ("Opening" or "Song" or "Transition") || r.Kind == "Opening" && i != 0) return false;
            if (ProgressCalculator.Parse(r.Start) is not { } start || ProgressCalculator.Parse(r.End) is not { } end || end < start) return false;
            if (r.Kind == "Song")
            {
                if (r.SongId is null || r.PrepStart is null || ProgressCalculator.Parse(r.PrepStart) is not { } prep || prep > start || r.PrepSeconds is null or < 0 || r.PrepInput is < 0) return false;
                if (last is { } before && prep < before) return false;
            }
            else
            {
                if (r.SongId is not null || r.PrepStart is not null || r.PrepSeconds is not null || r.PrepInput is not null) return false;
                if (last is { } before && start < before) return false;
            }
            last = end;
        }
        return true;
    }
}

/// <summary>1点（PrepStart／Start／End）の当初・最新・実績。</summary>
public sealed record ProgressPointState(string Point, DateTimeOffset Original, DateTimeOffset Latest, DateTimeOffset? Actual);

/// <summary>1行の進行状態。Status＝waiting／prep／performing（曲）／running（進行・開場）／done。</summary>
public sealed record ProgressRowState(ProgressPlanRow Plan, string Status, ProgressPointState[] Points, int? PrepSeconds, int LengthSeconds, int? PrepInput)
{
    public ProgressPointState? Point(string name) => Points.FirstOrDefault(p => p.Point == name);
    /// <summary>当日見積を受けられる行（開場・終了済み・演奏開始済みの曲は不可）。</summary>
    public bool Estimable => Plan.Kind switch { "Song" => Point("Start")!.Actual is null, "Transition" => Status != "done", _ => false };
}

/// <summary>次の操作。Also＝同時刻で記録される連鎖の2点目（準備なしの曲の準備開始、または終了に続く次行の最初の点）。</summary>
public sealed record ProgressNextAction(string PartId, string Point, string Label, string? AlsoPartId, string? AlsoPoint);

public sealed record ProgressHealth(long DeltaMilliseconds)
{
    public bool Behind => DeltaMilliseconds > 0;
}

/// <summary>
/// 当日進行の計算（WP20）。読取専用の純粋計算で、保存形式（当初計画・実績・見積）だけを入力にする。時刻は呼び出し側が渡す（TimeProviderのみ）。
/// 最新予定は、実績のある点はその時刻、ない点は直前の最新終了から連鎖して求める（早まれば後続も繰り上がる。曲は RoundStarts のとき分単位に切り上げ）。
/// 見積は曲の準備（PrepSeconds、null＝計画のまま、0＝準備なし）と進行の所要時間（DurationSeconds）だけを読み、演奏の長さは変えない。
/// </summary>
public static class ProgressCalculator
{
    public static readonly TimeSpan Jst = TimeSpan.FromHours(9);
    public const string Pattern = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static string Format(DateTimeOffset value) => value.UtcDateTime.ToString(Pattern, CultureInfo.InvariantCulture);
    public static DateTimeOffset? Parse(string? value) => EventListReader.Instant(value)?.ToUniversalTime();

    static DateTimeOffset Ceil(DateTimeOffset v) { var r = v.UtcTicks % TimeSpan.TicksPerMinute; return new(r == 0 ? v.UtcTicks : checked(v.UtcTicks + TimeSpan.TicksPerMinute - r), TimeSpan.Zero); }

    /// <summary>操作期間（eventDay）＝開催日（JST）の0:00から翌日（JST）の終わりまで。</summary>
    public static bool IsEventDay(string scheduledDate, DateTimeOffset now)
    {
        if (Parse(scheduledDate) is not { } at) return false;
        var local = at.ToOffset(Jst);
        var start = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, Jst);
        return now >= start && now < start.AddDays(2);
    }

    /// <summary>計算が日時の範囲を超えるときは <see cref="OverflowException"/>／<see cref="ArgumentOutOfRangeException"/>（呼び出し側は422にする）。</summary>
    public static ProgressRowState[] Calculate(ProgressPlan plan, IEnumerable<ProgressMark> marks, IEnumerable<ProgressEstimate> estimates)
    {
        var mark = new Dictionary<(string, string), DateTimeOffset?>();
        foreach (var m in marks.Where(m => m.Point is "PrepStart" or "Start" or "End")) mark.TryAdd((m.PartId, m.Point), Parse(m.At));
        var estimate = estimates.ToDictionary(x => x.PartId, StringComparer.Ordinal);
        DateTimeOffset? Actual(string id, string point) => mark.TryGetValue((id, point), out var v) ? v : null;
        var rows = new List<ProgressRowState>();
        DateTimeOffset? cursor = null;
        foreach (var r in plan.Rows)
        {
            estimate.TryGetValue(r.Id, out var e);
            var song = r.Kind == "Song";
            var prep = song ? e?.PrepSeconds ?? r.PrepSeconds!.Value : (int?)null;
            var length = r.Kind == "Transition" ? e?.DurationSeconds ?? r.LengthSeconds : r.LengthSeconds;
            var origStart = Parse(r.Start)!.Value; var origEnd = Parse(r.End)!.Value; var origPrep = song ? Parse(r.PrepStart) : null;
            var begin = r.Kind == "Opening" ? origStart : cursor ?? origPrep ?? origStart;
            var aPrep = song ? Actual(r.Id, "PrepStart") : null; var aStart = Actual(r.Id, "Start"); var aEnd = Actual(r.Id, "End");
            DateTimeOffset? p = song ? aPrep ?? (plan.RoundStarts ? Ceil(begin) : begin) : null;
            var predicted = song ? p!.Value.AddSeconds(prep!.Value) : begin;
            var start = aStart ?? (song && plan.RoundStarts ? Ceil(predicted) : predicted);
            var end = aEnd ?? start.AddSeconds(length);
            cursor = end;
            var points = new List<ProgressPointState>();
            if (song) points.Add(new("PrepStart", origPrep!.Value, p!.Value, aPrep));
            points.Add(new("Start", origStart, start, aStart)); points.Add(new("End", origEnd, end, aEnd));
            var status = aEnd is not null ? "done" : aStart is not null ? song ? "performing" : "running" : aPrep is not null ? "prep" : "waiting";
            rows.Add(new(r, status, [.. points], prep, length, song ? e?.PrepSeconds ?? r.PrepInput : null));
        }
        return [.. rows];
    }

    /// <summary>次の操作＝最初の未完了行の、未記録の最初の点。準備開始が未記録で最新の準備が0秒の曲は、演奏開始を次の操作とし準備開始を同時に記録する。終了には次の行の最初の点が続く。</summary>
    public static ProgressNextAction? Next(ProgressRowState[] rows)
    {
        var i = Array.FindIndex(rows, r => r.Status != "done");
        if (i < 0) return null;
        var r = rows[i]; var id = r.Plan.Id; var song = r.Plan.Kind == "Song";
        var point = r.Points.First(x => x.Actual is null).Point;
        if (point == "PrepStart" && r.PrepSeconds == 0) return new(id, "Start", "演奏開始", id, "PrepStart");
        if (point == "PrepStart") return new(id, point, "準備開始", null, null);
        if (point == "Start") return new(id, point, song ? "演奏開始" : "開始", null, null);
        if (i + 1 >= rows.Length) return new(id, point, "終了（イベント完了）", null, null);
        var n = rows[i + 1]; var nextSong = n.Plan.Kind == "Song";
        return new(id, point, "終了＋" + n.Plan.Title + (nextSong ? "の準備開始" : "の開始"), n.Plan.Id, nextSong ? "PrepStart" : "Start");
    }

    /// <summary>当初計画との比較だけで遅れを表す（短縮案の効果は含めない）。</summary>
    public static ProgressHealth Health(ProgressRowState[] rows, DateTimeOffset now)
    {
        var i = Array.FindIndex(rows, r => r.Status != "done");
        if (i < 0) return new(rows.Length == 0 ? 0 : Ms(rows[^1].Point("End")!.Latest - rows[^1].Point("End")!.Original));
        var r = rows[i]; var prep = r.Point("PrepStart"); var start = r.Point("Start")!; var end = r.Point("End")!;
        if (start.Actual is { } s) return new(Math.Max(Ms(s - start.Original), Ms(now - end.Original)));
        if (prep?.Actual is { } ps) return new(Math.Max(Ms(ps - prep.Original), Ms(now - start.Original)));
        return new(Math.Max(0, Ms(now - (prep?.Original ?? start.Original))));
    }

    static long Ms(TimeSpan span) => span.Ticks / TimeSpan.TicksPerMillisecond;
}
