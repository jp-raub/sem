using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using static Checks;

/// <summary>受付QR検査の合成データと共通の補助。イベント・曲・枠・参加者は直接DBへ投入する（登録APIは別の検査）。</summary>
static class Seeds
{
    internal const string DefaultDate = "2026-12-01T10:00:00.000Z"; // 日本時間 2026-12-01 19:00 → 受付QRの期限は 2026-12-01T14:59:59.999Z

    internal static string Path(string e) => $"/api/ui/events/{e}/checkin-qr";
    internal static bool NoStore(Resp r) => r.Headers.Contains("Cache-Control:no-store");
    internal static string Code(Resp r) { try { return r.Json().TryGetProperty("code", out var c) ? c.GetString()! : ""; } catch (JsonException) { return "(本文なし)"; } }
    internal static Task<Resp> Issue(Client c, string e, long expected) => c.Post(Path(e), new { expectedVersion = expected });
    internal static Task<Resp> IssueRaw(Client c, string e, string json) => c.Send(HttpMethod.Post, Path(e), json);
    internal static string TokenOf(Resp r) => r.Json().GetProperty("url").GetString()!.Split("token=")[1];
    internal static string Slot(string e, string song, string def) => e + ":" + song + "-" + def;

    /// <summary>合成イベント。フェーズ hidden／view／cu（無制限）。active で有効フェーズを手動指定。曲 s1..s3（各 vo／gt の枠）と、削除済みの曲 sx。枠は空（登録は Assign で）。</summary>
    internal static async Task SeedEvent(Harness h, string id, string date = DefaultDate, string active = "cu", params Seed[] admins)
    {
        await h.Db(async d =>
        {
            EventPhase Ph(string n, string kind, int max, int sort) => new() { Id = id + ":" + n, EventId = id, Kind = kind, Name = n, MaxPicks = max, IsActive = n == active, SortOrder = sort };
            d.SessionEvents.Add(new SessionEvent
            {
                Id = id, Title = "合成の受付 " + id, Location = "合成会場", Icon = "🎵", Description = "合成の概要", DescriptionFormat = "text", AnnouncementMessage = "",
                ScheduledDate = date, PhaseKind = "Hidden", ManualPhaseOverride = true, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
                DefaultPrepSeconds = 600, RoundStarts = false,
                Phases = [Ph("hidden", "Hidden", 0, 0), Ph("view", "View", 0, 1), Ph("cu", "Custom", -1, 2)],
                Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
            });
            await d.SaveChangesAsync();
            d.EventPartDefinitions.AddRange(
                new EventPartDefinition { Id = id + ":vo", EventId = id, Name = "ボーカル", NormalizedName = "ボーカル", Category = "Sing", SortOrder = 0 },
                new EventPartDefinition { Id = id + ":gt", EventId = id, Name = "ギター", NormalizedName = "ギター", Category = "Play", SortOrder = 1 });
            await d.SaveChangesAsync();
            for (var i = 1; i <= 3; i++) d.Songs.Add(new Song { Id = id + ":s" + i, EventId = id, Title = "合成の曲" + i, Artist = "合成の歌手", PerformanceSeconds = 270, SortOrder = i });
            d.Songs.Add(new Song { Id = id + ":sx", EventId = id, Title = "削除済みの曲", Artist = "", PerformanceSeconds = 100, SortOrder = 99, DeletedAt = "2026-02-01T00:00:00.000Z" });
            await d.SaveChangesAsync();
            for (var i = 1; i <= 3; i++) d.TimeParts.Add(new TimePart { Id = id + ":p" + i, EventId = id, Kind = "Song", SongId = id + ":s" + i, SortOrder = i });
            d.TimeParts.Add(new TimePart { Id = id + ":px", EventId = id, Kind = "Song", SongId = id + ":sx", SortOrder = 99, DeletedAt = "2026-02-01T00:00:00.000Z" });
            await d.SaveChangesAsync();
            foreach (var song in new[] { "s1", "s2", "s3", "sx" })
                foreach (var def in new[] { "vo", "gt" })
                    d.SongParts.Add(new SongPart { Id = Slot(id, song, def), EventId = id, SongId = id + ":" + song, PartDefinitionId = id + ":" + def });
            await d.SaveChangesAsync();
        });
    }

    internal static Task Assign(Harness h, string e, string song, string def, Seed user) => h.Db(async d =>
        await d.SongParts.Where(x => x.Id == Slot(e, song, def)).ExecuteUpdateAsync(u => u.SetProperty(x => x.AssignedUserId, user.Id).SetProperty(x => x.PhaseId, e + ":cu").SetProperty(x => x.RowVersion, x => x.RowVersion + 1)));

    internal static Task Spectate(Harness h, string e, Seed user) => h.Db(async d =>
    {
        d.EventSpectators.Add(new EventSpectator { EventId = e, UserId = user.Id, RegisteredAt = "2026-10-26T00:00:00.000Z", RegisteredBy = user.Id });
        await d.SaveChangesAsync();
    });

    /// <summary>受付QRに関わる行（QR・読取・受付・操作記録・監査）の指紋。トークン・ハッシュを含む（書込みが無いことの検査にだけ使い、出力しない）。</summary>
    internal static async Task<string> State(Harness h) => await h.Db(async d => JsonSerializer.Serialize(new object[]
    {
        await d.EventParticipantQrs.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.UserId).ToListAsync(),
        await d.EventQrReads.AsNoTracking().ToListAsync(),
        await d.EventReceptions.AsNoTracking().ToListAsync(),
        await d.EventReceptionStates.AsNoTracking().ToListAsync(),
        await d.ReceptionOperations.AsNoTracking().ToListAsync(),
        await d.EventQrOperations.AsNoTracking().ToListAsync(),
        await d.Audits.AsNoTracking().OrderBy(x => x.Id).ToListAsync()
    }));

    /// <summary>DBファイル（とWAL）のバイト列。トークン平文が残っていないことの検査に使う。</summary>
    internal static byte[] DbBytes(Harness h)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var all = new List<byte>();
        foreach (var path in new[] { h.DbPath, h.DbPath + "-wal", h.DbPath + "-journal" })
        {
            if (!File.Exists(path)) continue;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream(); fs.CopyTo(ms); all.AddRange(ms.ToArray());
        }
        return [.. all];
    }

    internal static bool Contains(byte[] haystack, string needle) => haystack.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(needle)) >= 0;
}
