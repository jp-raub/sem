using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using static Checks;

/// <summary>当日進行検査の合成データと共通の補助。イベント・曲・パート・進行状態・実績・見積は直接DBへ投入する（記録・見積のAPIは後続のPR）。</summary>
static class Seeds
{
    // 日本時間 2026-10-26 19:00 開始・18:00 開場。偽の時計の初期値（2026-10-26T00:00Z＝日本時間 09:00）は開催日。
    internal const string Date = "2026-10-26T10:00:00.000Z";
    internal const string Opens = "2026-10-26T09:00:00.000Z";

    internal static string Path(string e) => $"/api/ui/events/{e}/progress";
    internal static bool NoStore(Resp r) => r.Headers.Contains("Cache-Control:no-store");
    internal static DateTimeOffset At(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime();
    internal static string[] Keys(JsonElement e) => e.EnumerateObject().Select(p => p.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray();
    internal static string Joined(params string[] keys) => string.Join(",", keys.OrderBy(x => x, StringComparer.Ordinal));
    internal static bool Same(JsonElement e, params string[] keys) => Keys(e).SequenceEqual(keys.OrderBy(x => x, StringComparer.Ordinal));

    /// <summary>合成イベント（既定のタイムライン）。開場 09:00Z〜10:00Z、s1（準備600秒＝既定）10:00〜10:10→演奏270秒→10:14:30、MC（進行120秒）→10:16:30、
    /// s2（準備0秒）→10:21:00、s3（準備60秒）10:21:00→10:22:00→演奏→10:26:30。RoundStarts=false。active でフェーズ（hidden／view／cu）を指定。</summary>
    internal static async Task SeedEvent(Harness h, string id, string date = Date, string? opens = Opens, string active = "cu", bool roundStarts = false, params Seed[] admins)
    {
        await h.Db(async d =>
        {
            EventPhase Ph(string n, string kind, int max, int sort) => new() { Id = id + ":" + n, EventId = id, Kind = kind, Name = n, MaxPicks = max, IsActive = n == active, SortOrder = sort };
            d.SessionEvents.Add(new SessionEvent
            {
                Id = id, Title = "合成の進行 " + id, Location = "合成会場", Icon = "🎵", Description = "合成の概要", DescriptionFormat = "text", AnnouncementMessage = "",
                ScheduledDate = date, OpensAt = opens, PhaseKind = "Hidden", ManualPhaseOverride = true, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
                DefaultPrepSeconds = 600, RoundStarts = roundStarts,
                Phases = [Ph("hidden", "Hidden", 0, 0), Ph("view", "View", 0, 1), Ph("cu", "Custom", -1, 2)],
                Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
            });
            await d.SaveChangesAsync();
            d.EventPartDefinitions.Add(new EventPartDefinition { Id = id + ":vo", EventId = id, Name = "ボーカル", NormalizedName = "ボーカル", Category = "Sing", SortOrder = 0 });
            await d.SaveChangesAsync();
            d.Songs.AddRange(
                new Song { Id = id + ":s1", EventId = id, Title = "合成の曲1", Artist = "合成の歌手1", PerformanceSeconds = 270, SortOrder = 1 },
                new Song { Id = id + ":s2", EventId = id, Title = "合成の曲2", Artist = "合成の歌手2", PerformanceSeconds = 270, PrepSeconds = 0, SortOrder = 2 },
                new Song { Id = id + ":s3", EventId = id, Title = "合成の曲3", Artist = "合成の歌手3", PerformanceSeconds = 270, PrepSeconds = 60, SortOrder = 3 },
                new Song { Id = id + ":sx", EventId = id, Title = "削除済みの曲", Artist = "", PerformanceSeconds = 100, SortOrder = 99, DeletedAt = "2026-02-01T00:00:00.000Z" });
            await d.SaveChangesAsync();
            d.TimeParts.AddRange(
                new TimePart { Id = id + ":p1", EventId = id, Kind = "Song", SongId = id + ":s1", SortOrder = 1 },
                new TimePart { Id = id + ":mc", EventId = id, Kind = "Transition", Name = "合成のMC", DurationSeconds = 120, SortOrder = 2 },
                new TimePart { Id = id + ":p2", EventId = id, Kind = "Song", SongId = id + ":s2", SortOrder = 3 },
                new TimePart { Id = id + ":p3", EventId = id, Kind = "Song", SongId = id + ":s3", SortOrder = 4 },
                new TimePart { Id = id + ":px", EventId = id, Kind = "Song", SongId = id + ":sx", SortOrder = 99, DeletedAt = "2026-02-01T00:00:00.000Z" });
            await d.SaveChangesAsync();
            foreach (var s in new[] { "s1", "s2", "s3" }) d.SongParts.Add(new SongPart { Id = id + ":" + s + "-vo", EventId = id, SongId = id + ":" + s, PartDefinitionId = id + ":vo" });
            await d.SaveChangesAsync();
        });
    }

    internal static Task Assign(Harness h, string e, string song, Seed user) => h.Db(async d =>
        await d.SongParts.Where(x => x.Id == e + ":" + song + "-vo").ExecuteUpdateAsync(u => u.SetProperty(x => x.AssignedUserId, user.Id).SetProperty(x => x.PhaseId, e + ":cu").SetProperty(x => x.RowVersion, x => x.RowVersion + 1)));

    /// <summary>現在のタイムテーブルから当初計画を作る（製品の読取と同じ計算）。</summary>
    internal static Task<ProgressPlan> PlanOf(Harness h, string e) => h.Db(async d =>
    {
        var ev = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == e);
        var parts = await d.TimeParts.AsNoTracking().Where(x => x.EventId == e && x.DeletedAt == null).ToArrayAsync();
        var songs = await d.Songs.AsNoTracking().Where(x => x.EventId == e && x.DeletedAt == null).ToArrayAsync();
        return ProgressPlan.FromTimetable(ev, TimetableCalculator.Calculate(ev, parts, songs), songs.ToDictionary(x => x.Id));
    });

    /// <summary>進行状態（当初計画を凍結）と実績・見積を直接投入する。操作記録（FK）は1件にまとめる。</summary>
    internal static async Task Freeze(Harness h, string e, Seed actor, long version = 1, string? planJson = null, (string Part, string Point, string At)[]? marks = null, (string Part, int? Prep, int? Duration)[]? estimates = null)
    {
        var plan = planJson ?? (await PlanOf(h, e)).Serialize();
        await h.Db(async d =>
        {
            d.EventProgressStates.Add(new EventProgressState { EventId = e, RowVersion = version, SourceVersion = 1, PlanJson = plan, CreatedAt = "2026-10-26T00:00:00.000Z" });
            await d.SaveChangesAsync();
            d.ProgressOperations.Add(new ProgressOperation { Id = "prr:" + e, EventId = e, ActorId = actor.Id, Kind = "Record", At = "2026-10-26T00:00:00.000Z", Fingerprint = "f", ResultJson = "{}" });
            await d.SaveChangesAsync();
            foreach (var m in marks ?? []) d.ProgressMarks.Add(new ProgressMark { EventId = e, PartId = m.Part == "opening" ? m.Part : e + ":" + m.Part, Point = m.Point, At = m.At, ActorId = actor.Id, OperationId = "prr:" + e });
            foreach (var x in estimates ?? []) d.ProgressEstimates.Add(new ProgressEstimate { EventId = e, PartId = e + ":" + x.Part, PrepSeconds = x.Prep, DurationSeconds = x.Duration });
            await d.SaveChangesAsync();
        });
    }

    /// <summary>進行に関わる行（状態・実績・見積・操作記録・方針・監査・通知）の指紋。書込みが無いことの検査にだけ使う。</summary>
    internal static async Task<string> State(Harness h) => await h.Db(async d => JsonSerializer.Serialize(new object[]
    {
        await d.EventProgressStates.AsNoTracking().OrderBy(x => x.EventId).ToListAsync(),
        await d.ProgressMarks.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.PartId).ThenBy(x => x.Point).ToListAsync(),
        await d.ProgressEstimates.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.PartId).ToListAsync(),
        await d.ProgressOperations.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.EventShorteningPolicies.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.PartId).ThenBy(x => x.Scope).ToListAsync(),
        await d.ShorteningOperations.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.SessionEvents.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.Audits.AsNoTracking().OrderBy(x => x.Id).ToListAsync()
    }));

    /// <summary>偽の時計を now にしてから、そのユーザーでログインした新しいクライアントを返す。</summary>
    internal static async Task<Client> Who(Harness h, Seed user, string now)
    {
        h.Clock.Now = At(now);
        var (c, _) = await h.Login(user);
        await c.Csrf();
        return c;
    }
}
