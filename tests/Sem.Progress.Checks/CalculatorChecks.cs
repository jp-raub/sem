using Sem.Web.Core;
using static Checks;

/// <summary>
/// 当日進行の計算（Core/ProgressCalculator）の検査。HTTP・DBなしの純粋計算。
/// 当初計画の形式検査・最新予定の連鎖（繰上げ・分単位の切上げ・準備null／0・進行の所要時間・演奏は不変）・点ごとの実績・次の操作・health・全完了・無関係な実績の無視・eventDay境界。
/// </summary>
static class CalculatorChecks
{
    static DateTimeOffset T(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime();
    static string F(DateTimeOffset v) => ProgressCalculator.Format(v);
    static ProgressMark Mk(string part, string point, string at) => new() { EventId = "e", PartId = part, Point = point, At = at, ActorId = "a", OperationId = "o" };
    static ProgressEstimate Es(string part, int? prep, int? duration) => new() { EventId = "e", PartId = part, PrepSeconds = prep, DurationSeconds = duration };
    static ProgressPointState P(ProgressRowState[] rows, string part, string point) => rows.Single(r => r.Plan.Id == part).Point(point)!;

    // 開始 10:00:30（分単位の切上げの検査用）。s1（準備60秒・演奏270秒）→ MC（90秒）→ s2（準備0秒・演奏270秒）。開場なし。
    static (ProgressPlan Plan, ProgressRowState[] Rows) Build(bool round)
    {
        var e = new SessionEvent { Id = "e", ScheduledDate = "2026-10-26T10:00:30.000Z", RoundStarts = round, DefaultPrepSeconds = 600 };
        var songs = new[] { new Song { Id = "s1", EventId = "e", Title = "曲1", Artist = "歌手1", PerformanceSeconds = 270, PrepSeconds = 60 }, new Song { Id = "s2", EventId = "e", Title = "曲2", Artist = "歌手2", PerformanceSeconds = 270, PrepSeconds = 0 } };
        var parts = new[] { new TimePart { Id = "p1", EventId = "e", Kind = "Song", SongId = "s1", SortOrder = 1 }, new TimePart { Id = "mc", EventId = "e", Kind = "Transition", Name = "MC", DurationSeconds = 90, SortOrder = 2 }, new TimePart { Id = "p2", EventId = "e", Kind = "Song", SongId = "s2", SortOrder = 3 } };
        var plan = ProgressPlan.FromTimetable(e, TimetableCalculator.Calculate(e, parts, songs), songs.ToDictionary(x => x.Id));
        return (plan, ProgressCalculator.Calculate(plan, [], []));
    }

    public static Task RunAsync()
    {
        // ---- 当初計画の形式 --------------------------------------------------------------------------------------------------------
        var (plan, rows0) = Build(true);
        Check(ProgressPlan.Parse(plan.Serialize()) is { } rt && rt.Serialize() == plan.Serialize() && rt.Rows.Length == 3, "当初計画は直列化して厳格に読み戻せる");
        Check(rows0.Select(r => r.Plan.Start).SequenceEqual(["2026-10-26T10:02:00.000Z", "2026-10-26T10:06:30.000Z", "2026-10-26T10:08:00.000Z"]) && plan.Rows[0].PrepStart == "2026-10-26T10:01:00.000Z", "分単位の切上げは曲の準備開始と演奏開始（進行は切り上げない）");
        Check(rows0.All(r => r.Points.All(p => p.Actual is null && p.Original == p.Latest)) && rows0.All(r => r.Status == "waiting"), "実績・見積がなければ最新＝当初・全て待機");
        ProgressPlan Rw(int i, Func<ProgressPlanRow, ProgressPlanRow> f) => plan with { Rows = plan.Rows.Select((r, k) => k == i ? f(r) : r).ToArray() };
        var invalid = new Dictionary<string, string>
        {
            ["空"] = "", ["空のオブジェクト"] = "{}", ["JSONでない"] = "not-json", ["null"] = "null", ["版違い"] = (plan with { V = 2 }).Serialize(),
            ["種類不明"] = Rw(1, r => r with { Kind = "Other" }).Serialize(), ["時刻が不正"] = Rw(1, r => r with { Start = "yesterday" }).Serialize(), ["ID重複"] = Rw(1, r => r with { Id = "p1" }).Serialize(),
            ["曲の準備秒が負"] = Rw(0, r => r with { PrepSeconds = -1 }).Serialize(), ["終了が開始より前"] = Rw(1, r => r with { End = "2026-10-26T10:00:00.000Z" }).Serialize(),
            ["曲に曲IDがない"] = Rw(0, r => r with { SongId = null }).Serialize(), ["進行に準備開始"] = Rw(1, r => r with { PrepStart = r.Start }).Serialize(),
            ["曲に準備開始がない"] = Rw(0, r => r with { PrepStart = null }).Serialize(), ["開場が先頭以外"] = Rw(1, r => r with { Kind = "Opening" }).Serialize(), ["行が重なる"] = Rw(2, r => r with { PrepStart = "2026-10-26T10:00:00.000Z" }).Serialize(),
            ["所要時間が負"] = Rw(1, r => r with { LengthSeconds = -1 }).Serialize()
        };
        foreach (var (label, json) in invalid) Check(ProgressPlan.Parse(json) is null, "不正な計画は読まない：" + label);

        // ---- 繰上げ・ミリ秒保持・分単位の切上げ ------------------------------------------------------------------------------------------
        var r1 = ProgressCalculator.Calculate(plan, [Mk("p1", "PrepStart", "2026-10-26T10:00:40.500Z"), Mk("p1", "Start", "2026-10-26T10:01:41.750Z"), Mk("p1", "End", "2026-10-26T10:06:10.250Z")], []);
        Check(P(r1, "p1", "PrepStart").Latest == T("2026-10-26T10:00:40.500Z") && P(r1, "p1", "Start").Actual == T("2026-10-26T10:01:41.750Z") && F(P(r1, "p1", "Start").Latest) == "2026-10-26T10:01:41.750Z" && F(P(r1, "p1", "End").Latest) == "2026-10-26T10:06:10.250Z", "実績はミリ秒まで保持（予定の切上げの対象にならない）");
        Check(F(P(r1, "mc", "Start").Latest) == "2026-10-26T10:06:10.250Z" && F(P(r1, "mc", "End").Latest) == "2026-10-26T10:07:40.250Z", "進行は直前の最新終了から連鎖（繰上げ・切り上げない）");
        Check(F(P(r1, "p2", "PrepStart").Latest) == "2026-10-26T10:08:00.000Z" && F(P(r1, "p2", "Start").Latest) == "2026-10-26T10:08:00.000Z" && F(P(r1, "p2", "End").Latest) == "2026-10-26T10:12:30.000Z" && F(P(r1, "p2", "Start").Original) == "2026-10-26T10:08:00.000Z", "次の曲の予定は分単位に切り上げ。繰上げの段差が出る（当初は不変）");
        Check(r1[0].Status == "done" && r1[1].Status == "waiting" && ProgressCalculator.Next(r1) is { PartId: "mc", Point: "Start", Label: "開始" }, "完了した行の次の行が次の操作（進行は『開始』）");

        // ---- 見積：準備null＝計画のまま／0＝準備なし／進行の所要時間／演奏は不変 ------------------------------------------------------------------
        var r2 = ProgressCalculator.Calculate(plan, [], [Es("p1", null, 999), Es("mc", null, 30), Es("p2", 120, 1)]);
        Check(r2[0].PrepSeconds == 60 && r2[0].LengthSeconds == 270 && r2[0].PrepInput == 60 && F(P(r2, "p1", "Start").Latest) == "2026-10-26T10:02:00.000Z" && F(P(r2, "p1", "End").Latest) == "2026-10-26T10:06:30.000Z", "曲の準備null＝計画の準備秒・曲の演奏時間の見積は読まない");
        Check(r2[1].LengthSeconds == 30 && F(P(r2, "mc", "End").Latest) == "2026-10-26T10:07:00.000Z" && r2[1].PrepInput is null && r2[1].PrepSeconds is null, "進行の所要時間の見積");
        Check(r2[2].PrepSeconds == 120 && F(P(r2, "p2", "PrepStart").Latest) == "2026-10-26T10:07:00.000Z" && F(P(r2, "p2", "Start").Latest) == "2026-10-26T10:09:00.000Z" && F(P(r2, "p2", "Start").Original) == "2026-10-26T10:08:00.000Z" && r2[2].PrepInput == 120, "準備0の曲に準備120秒の見積（当初は不変）");
        var r3 = ProgressCalculator.Calculate(plan, [], [Es("p1", 0, null)]);
        Check(r3[0].PrepSeconds == 0 && F(P(r3, "p1", "PrepStart").Latest) == "2026-10-26T10:01:00.000Z" && F(P(r3, "p1", "Start").Latest) == "2026-10-26T10:01:00.000Z" && r3[0].PrepInput == 0, "見積0秒＝準備なし（準備開始と演奏開始が同時刻）");
        var n3 = ProgressCalculator.Next(r3);
        Check(n3 is { PartId: "p1", Point: "Start", Label: "演奏開始", AlsoPartId: "p1", AlsoPoint: "PrepStart" }, "準備0秒の曲で準備開始が未記録なら次の操作は演奏開始（準備開始を同時記録）");
        var n3b = ProgressCalculator.Next(ProgressCalculator.Calculate(plan, [Mk("p1", "PrepStart", "2026-10-26T10:01:00.000Z")], [Es("p1", 0, null)]));
        Check(n3b is { PartId: "p1", Point: "Start", Label: "演奏開始", AlsoPartId: null }, "準備開始が記録済みなら通常の演奏開始（連鎖なし）");

        // ---- 次の操作と health の一連 ---------------------------------------------------------------------------------------------------------
        var now = T("2026-10-26T10:00:00.000Z");
        var s0 = ProgressCalculator.Next(rows0);
        Check(s0 is { PartId: "p1", Point: "PrepStart", Label: "準備開始", AlsoPartId: null }, "最初の操作は曲の準備開始");
        var s1 = ProgressCalculator.Next(ProgressCalculator.Calculate(plan, [Mk("p1", "PrepStart", "2026-10-26T10:01:00.000Z")], []));
        var s2 = ProgressCalculator.Next(ProgressCalculator.Calculate(plan, [Mk("p1", "PrepStart", "2026-10-26T10:01:00.000Z"), Mk("p1", "Start", "2026-10-26T10:02:00.000Z")], []));
        Check(s1 is { Point: "Start", Label: "演奏開始" } && s2 is { PartId: "p1", Point: "End", Label: "終了＋MCの開始", AlsoPartId: "mc", AlsoPoint: "Start" }, "準備開始→演奏開始→終了＋次の進行の開始");
        var rm = ProgressCalculator.Calculate(plan, [Mk("p1", "PrepStart", "2026-10-26T10:01:00.000Z"), Mk("p1", "Start", "2026-10-26T10:02:00.000Z"), Mk("p1", "End", "2026-10-26T10:06:30.000Z"), Mk("mc", "Start", "2026-10-26T10:06:30.000Z"), Mk("mc", "End", "2026-10-26T10:08:00.000Z")], []);
        Check(ProgressCalculator.Next(rm) is { PartId: "p2", Point: "Start", Label: "演奏開始", AlsoPartId: "p2", AlsoPoint: "PrepStart" }, "進行の終了の次は、準備0秒の曲の演奏開始（準備開始を同時記録）");
        var rl = ProgressCalculator.Calculate(plan, [Mk("p1", "PrepStart", "2026-10-26T10:01:00.000Z"), Mk("p1", "Start", "2026-10-26T10:02:00.000Z"), Mk("p1", "End", "2026-10-26T10:06:30.000Z"), Mk("mc", "Start", "2026-10-26T10:06:30.000Z"), Mk("mc", "End", "2026-10-26T10:08:00.000Z"),
            Mk("p2", "PrepStart", "2026-10-26T10:08:00.000Z"), Mk("p2", "Start", "2026-10-26T10:08:00.000Z")], []);
        Check(ProgressCalculator.Next(rl) is { PartId: "p2", Point: "End", Label: "終了（イベント完了）", AlsoPartId: null }, "最後の行の終了は単独（イベント完了）");
        Check(ProgressCalculator.Health(rows0, now).DeltaMilliseconds == 0 && ProgressCalculator.Health(rows0, T("2026-10-26T10:01:30.000Z")).DeltaMilliseconds == 30_000 && ProgressCalculator.Health(rows0, T("2026-10-26T10:01:30.000Z")).Behind, "health：未開始は max(0, 現在−当初の最初の点)");
        Check(ProgressCalculator.Health(r1, T("2026-10-26T10:06:30.000Z")).DeltaMilliseconds == 0, "health：次の行が待機で当初の開始と同時刻なら0（繰上げ後も当初との比較）");
        var done = ProgressCalculator.Calculate(plan, [Mk("p1", "End", "2026-10-26T10:06:30.000Z"), Mk("mc", "End", "2026-10-26T10:08:00.000Z"), Mk("p2", "End", "2026-10-26T10:13:00.000Z")], []);
        Check(ProgressCalculator.Next(done) is null && done.All(r => r.Status == "done") && ProgressCalculator.Health(done, now).DeltaMilliseconds == 30_000 && F(P(done, "p2", "End").Latest) == "2026-10-26T10:13:00.000Z", "全完了：次の操作なし・healthは最終終了の当初との差");

        // ---- 無関係な実績は読まない ------------------------------------------------------------------------------------------------------------
        var rx = ProgressCalculator.Calculate(plan, [Mk("zz", "Start", "2026-10-26T10:00:00.000Z"), Mk("mc", "PrepStart", "2026-10-26T09:00:00.000Z"), Mk("p1", "Bogus", "2026-10-26T09:00:00.000Z"), Mk("p1", "Start", "not-a-time")], []);
        Check(rx.All(r => r.Status == "waiting" && r.Points.All(p => p.Actual is null)) && rx[1].Points.Length == 2, "計画にない行・進行の準備開始・不明な点・不正な時刻の実績は無視する");

        // ---- 開場つき（開場の点は2つ・開場は見積不可） --------------------------------------------------------------------------------------------
        var eo = new SessionEvent { Id = "e", ScheduledDate = "2026-10-26T10:00:00.000Z", OpensAt = "2026-10-26T09:30:00.000Z", DefaultPrepSeconds = 0 };
        var po = ProgressPlan.FromTimetable(eo, TimetableCalculator.Calculate(eo, [], []), new Dictionary<string, Song>());
        var ro = ProgressCalculator.Calculate(po, [Mk("opening", "Start", "2026-10-26T09:31:00.000Z")], []);
        Check(ro.Length == 1 && ro[0].Plan.Kind == "Opening" && ro[0].Status == "running" && !ro[0].Estimable && ProgressCalculator.Next(ro) is { Point: "End", Label: "終了（イベント完了）" } && F(ro[0].Point("End")!.Latest) == "2026-10-26T10:01:00.000Z", "開場：開始済みは進行中・見積不可・終了の最新予定は開始の実績から（所要時間は計画のまま）");
        var empty = ProgressCalculator.Calculate(ProgressPlan.FromTimetable(new SessionEvent { Id = "e", ScheduledDate = "2026-10-26T10:00:00.000Z" }, TimetableCalculator.Calculate(new SessionEvent { Id = "e", ScheduledDate = "2026-10-26T10:00:00.000Z" }, [], []), new Dictionary<string, Song>()), [], []);
        Check(empty.Length == 0 && ProgressCalculator.Next(empty) is null && ProgressCalculator.Health(empty, now).DeltaMilliseconds == 0, "行がなければ次の操作もなく遅れは0");

        // ---- eventDay（日本時間・開催日0:00〜翌日の終わり） --------------------------------------------------------------------------------------
        const string D = "2026-10-26T10:00:00.000Z";
        Check(!ProgressCalculator.IsEventDay(D, T("2026-10-25T14:59:59.999Z")) && ProgressCalculator.IsEventDay(D, T("2026-10-25T15:00:00.000Z")) && ProgressCalculator.IsEventDay(D, T("2026-10-27T14:59:59.999Z")) && !ProgressCalculator.IsEventDay(D, T("2026-10-27T15:00:00.000Z")), "eventDay の境界（ミリ秒）");
        Check(ProgressCalculator.IsEventDay("2026-10-26T15:30:00.000Z", T("2026-10-26T15:00:00.000Z")) && !ProgressCalculator.IsEventDay("2026-10-26T14:59:59.999Z", T("2026-10-27T15:00:00.000Z")) && !ProgressCalculator.IsEventDay("invalid", now), "開催日はJSTで判定する（UTCの日付ではない）・不正な日付は偽");
        Console.WriteLine($"  当日進行の計算: {Checks.Count}検査まで");
        return Task.CompletedTask;
    }
}
