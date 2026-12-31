#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>担当管理者（または全体管理者）によるタイムテーブル編集API（GET .../timetable/editor・POST .../timetable。WP12 PR①）の検査。実HTTP経路・合成DB・偽の時計。</summary>
static class TimetableChecks
{
    const string Sentinel = "SENTINEL-TIMETABLE-SAVE-5c1f";
    const string Registrant = "SENTINEL-REGISTRANT-NAME-9a3b";
    // 開始：UTC 2031-01-02T04:00:30.123（秒・ミリ秒を持つ）
    const string StoredStart = "2031-01-02T13:00:30.123+09:00";
    static readonly string Zero = new('0', 64);

    static string Path(string id) => $"/api/ui/events/{id}/timetable";
    static string EditorPath(string id) => $"/api/ui/events/{id}/timetable/editor";
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";

    /// <summary>既知のID以外の evt: の監査で、Detail があるものの Detail（N04）。</summary>
    static async Task<List<string>> NewDetails(Harness h, HashSet<string> known) =>
        (await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evt:") && x.Detail != null).ToListAsync())).Where(x => !known.Contains(x.Id)).Select(x => x.Detail!).ToList();

    static async Task<Dictionary<string, long>> Counts(Harness h) => await h.Db(async d =>
    {
        var names = await d.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name").ToListAsync();
        var result = new Dictionary<string, long>();
        foreach (var n in names) result[n] = await d.Database.SqlQueryRaw<long>($"SELECT COUNT(*) AS Value FROM \"{n}\"").SingleAsync();
        return result;
    });
    static string Diff(Dictionary<string, long> a, Dictionary<string, long> b) =>
        string.Join(",", a.Keys.Where(k => k is not ("AspNetUsers" or "RevokedAuthSessions") && a[k] != b[k]).OrderBy(k => k).Select(k => $"{k}:{b[k] - a[k]:+0;-0}"));

    // タイムテーブル保存が書いてよい行：基本設定6列、TimeParts・Songs（削除済み含む）・SongParts。
    static async Task<string> Tt(Harness h, string id) => await h.Db(async d =>
    {
        var e = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == id);
        return JsonSerializer.Serialize(new object?[]
        {
            e.DefaultPrepSeconds, e.RoundStarts, e.ClockFormat, e.DurationFormat, e.SongIcon, e.PlannedEndAt,
            await d.TimeParts.AsNoTracking().Where(x => x.EventId == id).OrderBy(x => x.Id).ToListAsync(),
            await d.Songs.AsNoTracking().Where(x => x.EventId == id).OrderBy(x => x.Id).ToListAsync(),
            await d.SongParts.AsNoTracking().Where(x => x.EventId == id).OrderBy(x => x.Id).ToListAsync()
        });
    });
    // 保存が触れてはならない行（概要・行版・フェーズ・配色・担当・画像・観覧者・定義）の指紋。
    static async Task<string> Other(Harness h, string id) => await h.Db(async d =>
    {
        var e = await d.SessionEvents.AsNoTracking().Include(x => x.Phases).SingleAsync(x => x.Id == id);
        return JsonSerializer.Serialize(new object?[]
        {
            e.Title, e.ScheduledDate, e.OpensAt, e.Location, e.LocationUrl, e.Icon, e.Capacity, e.DescriptionFormat, e.Description, e.AnnouncementMessage, e.RowVersion,
            e.ImportHistoryKnown, e.CreatedAt, e.ManualPhaseOverride, e.PhaseKind, e.HasEverRegistrationPhase,
            e.Phases.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => new object?[] { p.Id, p.Kind, p.Name, p.MaxPicks, p.ActivateAt, p.DeactivateAt, p.IsActive, p.SortOrder, p.DeletedAt }),
            await d.EventPartDefinitions.AsNoTracking().Where(x => x.EventId == id).OrderBy(x => x.Id).ToListAsync(),
            await d.EventThemePreferences.AsNoTracking().Where(t => t.EventId == id).Select(t => new { t.ThemeId, t.Mode, t.RowVersion }).ToListAsync(),
            await d.EventAdmins.AsNoTracking().Where(a => a.EventId == id).OrderBy(a => a.UserId).Select(a => new { a.UserId, a.GrantedAt }).ToListAsync(),
            await d.EventHeaderImages.AsNoTracking().Where(i => i.EventId == id).Select(i => new { Len = i.Data.Length, i.Width, i.Height }).ToListAsync(),
            await d.EventSpectators.AsNoTracking().Where(s => s.EventId == id).OrderBy(s => s.UserId).Select(s => new { s.UserId, s.RegisteredAt, s.RegisteredBy }).ToListAsync(),
        });
    });

    static string D(string e, string n) => e + ":" + n;
    static string P1(string e) => e + ":p1";
    static string P2(string e) => e + ":p2";

    // 定義：d1=ボーカル（Sing）・d2=ギター・d3=ドラム・dx=削除済み。曲：s1(270秒・準備null)・進行t1(90秒)・s2(200秒・準備0)。s1のスロット：d1（登録済み）・d2×2（未登録・重複）・dx（未登録・削除済み定義）。s2：d2。
    static async Task SeedEvent(Harness h, string id, string start, string? opensAt, Seed? registrant, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = "合成のタイムテーブル " + id, Location = "合成会場", Icon = "🎵", Description = "合成の概要本文", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
            ScheduledDate = start, OpensAt = opensAt, PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 7,
            DefaultPrepSeconds = 600, RoundStarts = false,
            Phases =
            [
                new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 },
                new EventPhase { Id = id + ":view", EventId = id, Kind = "View", Name = "閲覧", MaxPicks = 0, IsActive = false, SortOrder = 1 }
            ],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
        EventPartDefinition Def(string n, string name, string cat, int sort, bool deleted = false) =>
            new() { Id = id + ":" + n, EventId = id, Name = name, NormalizedName = name.ToUpperInvariant(), Category = cat, SortOrder = sort, DeletedAt = deleted ? "2026-02-01T00:00:00.000Z" : null };
        d.EventPartDefinitions.AddRange(Def("d1", "ボーカル", "Sing", 0), Def("d2", "ギター", "Play", 1), Def("d3", "ドラム", "Play", 2), Def("dx", "削除済み", "Play", 3, true));
        await d.SaveChangesAsync();
        d.Songs.AddRange(new Song { Id = id + ":s1", EventId = id, Title = "合成の曲1", Artist = "合成の歌手1", PerformanceSeconds = 270, PrepSeconds = null, SortOrder = 0 },
            new Song { Id = id + ":s2", EventId = id, Title = "合成の曲2", Artist = "", PerformanceSeconds = 200, PrepSeconds = 0, SortOrder = 2 });
        await d.SaveChangesAsync();
        d.TimeParts.AddRange(new TimePart { Id = P1(id), EventId = id, Kind = "Song", SongId = id + ":s1", Icon = "💿", SortOrder = 0 },
            new TimePart { Id = id + ":t1", EventId = id, Kind = "Transition", Name = "合成の転換", DurationSeconds = 90, SortOrder = 1 },
            new TimePart { Id = P2(id), EventId = id, Kind = "Song", SongId = id + ":s2", SortOrder = 2 });
        await d.SaveChangesAsync();
        d.SongParts.AddRange(
            new SongPart { Id = id + ":sp-s1-d1", EventId = id, SongId = id + ":s1", PartDefinitionId = id + ":d1", AssignedUserId = registrant?.Id, PhaseId = registrant is null ? null : id + ":view" },
            new SongPart { Id = id + ":sp-s1-d2a", EventId = id, SongId = id + ":s1", PartDefinitionId = id + ":d2" },
            new SongPart { Id = id + ":sp-s1-d2b", EventId = id, SongId = id + ":s1", PartDefinitionId = id + ":d2" },
            new SongPart { Id = id + ":sp-s1-dx", EventId = id, SongId = id + ":s1", PartDefinitionId = id + ":dx" },
            new SongPart { Id = id + ":sp-s2-d2", EventId = id, SongId = id + ":s2", PartDefinitionId = id + ":d2" });
        await d.SaveChangesAsync();
    });

    static Dictionary<string, object?> Song(string? id, string? key, string title, string artist, int sec, int? prep, string? icon, params string[] parts)
    {
        var d = new Dictionary<string, object?>();
        if (id is not null) d["id"] = id;
        if (key is not null) d["key"] = key;
        d["kind"] = "Song"; d["title"] = title; d["artist"] = artist; d["performanceSeconds"] = sec; d["prepSeconds"] = prep; d["icon"] = icon; d["parts"] = parts;
        return d;
    }
    static Dictionary<string, object?> Tr(string? id, string? key, string title, int sec)
    {
        var d = new Dictionary<string, object?>();
        if (id is not null) d["id"] = id;
        if (key is not null) d["key"] = key;
        d["kind"] = "Transition"; d["title"] = title; d["durationSeconds"] = sec;
        return d;
    }
    static Dictionary<string, object?> Set(int prep = 600, bool round = false, string clock = "seconds", string duration = "units", string icon = "🎵", string? end = null) => new()
    {
        ["plannedEndAt"] = end, ["defaultPrepSeconds"] = prep, ["clockFormat"] = clock, ["durationFormat"] = duration, ["roundStarts"] = round, ["songIcon"] = icon
    };
    static Dictionary<string, object?> Req(string version, Dictionary<string, object?> settings, IEnumerable<object> rows, IEnumerable<string>? deleted = null, string? op = null) => new()
    {
        ["operationId"] = op ?? Guid.NewGuid().ToString(), ["expectedVersion"] = version, ["settings"] = settings, ["rows"] = rows.ToArray(), ["deleted"] = (deleted ?? []).ToArray()
    };

    static async Task<JsonElement> Ed(Client c, string id)
    {
        var r = await c.Get(EditorPath(id));
        if (r.Code != 200) throw new Exception("検査失敗: タイムテーブルの編集用読取 " + r.Code + " " + r.Body);
        return r.Json();
    }
    static string Ver(JsonElement ed) => ed.GetProperty("timetableVersion").GetString()!;
    // 編集用読取の設定を、そのまま保存の形へ戻す。
    static Dictionary<string, object?> SetOf(JsonElement ed)
    {
        var s = ed.GetProperty("settings");
        return new()
        {
            ["plannedEndAt"] = s.GetProperty("plannedEndAt").GetString(), ["defaultPrepSeconds"] = s.GetProperty("defaultPrepSeconds").GetInt32(), ["clockFormat"] = s.GetProperty("clockFormat").GetString(),
            ["durationFormat"] = s.GetProperty("durationFormat").GetString(), ["roundStarts"] = s.GetProperty("roundStarts").GetBoolean(), ["songIcon"] = s.GetProperty("songIcon").GetString()
        };
    }
    // 編集用読取の行を、そのまま全件一覧の形へ戻す（既存は id で指す）。
    static List<object> Rows(JsonElement ed) => ed.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("kind").GetString() == "Song"
        ? (object)Song(r.GetProperty("id").GetString(), null, r.GetProperty("title").GetString()!, r.GetProperty("artist").GetString()!, r.GetProperty("performanceSeconds").GetInt32(),
            r.GetProperty("prepSeconds").ValueKind == JsonValueKind.Null ? null : r.GetProperty("prepSeconds").GetInt32(), r.GetProperty("icon").GetString(),
            r.GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("definitionId").GetString()!).Distinct().ToArray())
        : Tr(r.GetProperty("id").GetString(), null, r.GetProperty("title").GetString()!, r.GetProperty("durationSeconds").GetInt32())).ToList();
    static string IdOf(object row) => ((Dictionary<string, object?>)row)["id"]!.ToString()!;
    static Dictionary<string, object?> Clone(object o) => new((Dictionary<string, object?>)o);
    static List<object> Edit(List<object> rows, int index, Action<Dictionary<string, object?>> change) { var c = rows.ToList(); var d = Clone(c[index]); change(d); c[index] = d; return c; }
    static Dictionary<string, object?> Echo(JsonElement ed, string? op = null) => Req(Ver(ed), SetOf(ed), Rows(ed), null, op);

    static DateTimeOffset T(string s) => DateTimeOffset.Parse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
    static JsonElement Tl(JsonElement ed, string id) => ed.GetProperty("timetable").EnumerateArray().Single(r => r.GetProperty("id").GetString() == id);
    static DateTimeOffset At(JsonElement row, string name) => T(row.GetProperty(name).GetString()!);

    // ---- 登録者がいる曲の理由付き削除（releases）。別イベント（E7）で、保存の連鎖（解除→論理削除）と全件拒否・冪等・監査・解除メールを検査する。 -------------------------
    const string ReleaseReason = "SENTINEL-DELETE-REASON-5d2f";
    static Dictionary<string, object?> WithRelease(Dictionary<string, object?> body, string rowId, string reason, Dictionary<string, string> slots)
    {
        body["releases"] = new Dictionary<string, object?> { [rowId] = new Dictionary<string, object?> { ["reason"] = reason, ["slots"] = slots } };
        return body;
    }

    static async Task ReleaseDeleteAsync(Harness h, Client m, Seed registrant, Seed registrant2)
    {
        const string E7 = "tt-e7-release";
        await SeedEvent(h, E7, StoredStart, null, registrant, await h.SeedUser("tt-e7-manager"));
        var other7 = await h.SeedUser("tt-e7-admin", admin: true); var (a7, _) = await h.Login(other7);
        var slot = E7 + ":sp-s1-d1"; var s1 = P1(E7);
        var ed = await Ed(a7, E7);
        Dictionary<string, object?> Del(JsonElement e, string? op = null) => Req(Ver(e), SetOf(e), Rows(e).Skip(1), [s1], op);
        var good = new Dictionary<string, string> { [slot] = registrant.Id };
        var c0 = await Counts(h); var tt0 = await Tt(h, E7); var known = (await h.Db(d => d.Audits.AsNoTracking().Select(x => x.Id).ToListAsync())).ToHashSet();

        // 形（400 releases）：削除に含まれない行・曲以外の行・理由の空／501字／不正・枠なし・余分な項目・不正な枠ID
        var other = await a7.Post(Path(E7), WithRelease(Req(Ver(ed), SetOf(ed), Rows(ed).Skip(1), [s1]), P2(E7), "理由", good));
        Check(other.Code == 400 && Code(other) == "releases", "releases の行が deleted にない→400（releases）");
        var tr = await a7.Post(Path(E7), WithRelease(Req(Ver(ed), SetOf(ed), [Rows(ed)[0], Rows(ed)[2]], [E7 + ":t1"]), E7 + ":t1", "理由", good));
        Check(tr.Code == 400 && Code(tr) == "releases", "進行行への releases は400");
        Check(Code(await a7.Post(Path(E7), WithRelease(Del(ed), s1, "   ", good))) == "releases" && Code(await a7.Post(Path(E7), WithRelease(Del(ed), s1, new string('あ', 501), good))) == "releases" &&
              Code(await a7.Post(Path(E7), WithRelease(Del(ed), s1, "a\u0000b", good))) == "releases" && Code(await a7.Post(Path(E7), WithRelease(Del(ed), s1, "理由", []))) == "releases" &&
              Code(await a7.Post(Path(E7), WithRelease(Del(ed), s1, "理由", new() { [""] = registrant.Id }))) == "releases", "理由が空・501字・制御文字、枠が空、不正な枠IDは400（releases）");
        var extra = Del(ed); extra["releases"] = new Dictionary<string, object?> { [s1] = new Dictionary<string, object?> { ["reason"] = "理由", ["slots"] = good, ["extra"] = 1 } };
        Check(Code(await a7.Post(Path(E7), extra)) == "releases" && Code(await a7.Post(Path(E7), WithRelease(Del(ed), s1, "理由", new() { [slot] = 5.ToString() + new string('x', 200) }))) == "releases", "余分な項目・長すぎる登録者IDは400（releases）");
        Check(Diff(c0, await Counts(h)) == "" && tt0 == await Tt(h, E7), "形の拒否では何も書かない");

        // 登録者が画面と違う（別人・集合の過不足）→全件拒否の409 assignmentChanged（理由も登録者も返さない）
        var wrong = await a7.Post(Path(E7), WithRelease(Del(ed), s1, ReleaseReason, new() { [slot] = registrant2.Id }));
        Check(wrong.Code == 409 && Code(wrong) == "assignmentChanged" && Diff(c0, await Counts(h)) == "" && tt0 == await Tt(h, E7) && !wrong.Body.Contains(ReleaseReason) && !wrong.Body.Contains(registrant.Id) && !wrong.Body.Contains(registrant2.Id), "登録者が画面と違うと409（assignmentChanged）で何も書かず、理由・登録者を返さない");
        var spare = E7 + ":sp-s1-d2a";
        await h.Db(async d => { var x = await d.SongParts.SingleAsync(y => y.Id == spare); x.AssignedUserId = registrant2.Id; x.PhaseId = E7 + ":view"; x.RowVersion += 1; await d.SaveChangesAsync(); });
        c0 = await Counts(h); tt0 = await Tt(h, E7);
        var partial = await a7.Post(Path(E7), WithRelease(Del(ed), s1, ReleaseReason, good));
        Check(partial.Code == 409 && Code(partial) == "assignmentChanged" && Diff(c0, await Counts(h)) == "" && tt0 == await Tt(h, E7), "画面が見ていない登録者が増えていれば全件拒否の409（他の登録者を黙って解除しない）");
        var noRelease = await a7.Post(Path(E7), Del(ed));
        Check(noRelease.Code == 409 && Code(noRelease) == "registered-song" && Diff(c0, await Counts(h)) == "", "releases が無ければ従来どおり409（registered-song）");
        await h.Db(async d => { var x = await d.SongParts.SingleAsync(y => y.Id == spare); x.AssignedUserId = null; x.PhaseId = null; x.RowVersion += 1; await d.SaveChangesAsync(); });
        // 登録者がいない曲に releases を付けると、画面（登録者あり）と違うので409
        var empty = await a7.Post(Path(E7), WithRelease(Req(Ver(ed), SetOf(ed), [Rows(ed)[0], Rows(ed)[1]], [P2(E7)]), P2(E7), "理由", new() { [E7 + ":sp-s2-d2"] = registrant.Id }));
        Check(empty.Code == 409 && Code(empty) == "assignmentChanged", "登録者がいない曲への releases（画面の見ていた登録者と違う）は409");

        // 成功：当該曲の全パート枠を解除→曲を論理削除。解除メール・操作記録・監査・参加状態。
        c0 = await Counts(h); known = (await h.Db(d => d.Audits.AsNoTracking().Select(x => x.Id).ToListAsync())).ToHashSet();
        var op = Guid.NewGuid().ToString();
        var ok = await a7.Post(Path(E7), WithRelease(Del(ed, op), s1, ReleaseReason, good));
        Check(ok.Code == 200 && ok.Json().GetProperty("rows").GetArrayLength() == 2 && !ok.Body.Contains(ReleaseReason) && !ok.Body.Contains(registrant.Id) && !ok.Body.Contains(Registrant), "理由つきの削除は200（応答に理由・登録者を含まない） " + ok.Body);
        await h.Db(async d =>
        {
            Check((await d.SongParts.AsNoTracking().SingleAsync(x => x.Id == slot)) is { AssignedUserId: null, PhaseId: null, RowVersion: > 0 }, "当該曲の登録済みの枠が解除される（登録者・フェーズが空）");
            Check((await d.Songs.AsNoTracking().SingleAsync(x => x.Id == E7 + ":s1")).DeletedAt is not null && (await d.TimeParts.AsNoTracking().SingleAsync(x => x.Id == s1)).DeletedAt is not null, "曲と行が論理削除される");
            var ops = await d.RegistrationOperations.AsNoTracking().Where(x => x.EventId == E7).ToListAsync();
            Check(ops.Count == 1 && ops[0] is { Kind: "Release" } o && o.SubjectId == registrant.Id && o.Reason == ReleaseReason && o.Id.StartsWith("rel:"), "解除の操作記録は1件（Kind=Release・対象者・理由）");
            var mails = await d.BusinessNotifications.AsNoTracking().Where(x => x.EventId == E7).ToListAsync();
            Check(mails.Count == 1 && mails[0].Kind == "Release" && mails[0].UserId == registrant.Id && mails[0].Status == "Pending" && mails[0].Id == ops[0].Id && !mails[0].ProtectedPayload.Contains(ReleaseReason), "解除した本人へ1通だけ積む（理由は保護したpayloadの中だけ）");
            var audits = (await d.Audits.AsNoTracking().ToListAsync()).Where(x => !known.Contains(x.Id)).ToList();
            var released = audits.Where(x => x.Action == "SongPartReleased").ToList();
            Check(released.Count == 1 && released[0].EntityId == E7 + ":s1" && released[0].Detail!.StartsWith("曲の削除に伴う枠の解除：理由＝") && released[0].Id.StartsWith("rel:") && !released[0].Detail!.Contains(registrant.Id) && !released[0].Detail!.Contains(Registrant), "監査：SongPartReleased（曲ID）。Detailは固定語＋理由（100字まで）で、氏名・IDを含まない");
            var first = audits.Single(x => x.Action == "TimePartDeleted");
            Check(first.EntityId == s1 && first.Detail is not null && first.Detail.Contains("曲 削除1") && first.Detail.Contains("登録解除1枠") && !first.Detail.Contains(ReleaseReason), "タイムテーブルの監査Detailは件数（削除1・登録解除1枠）だけで理由を含まない：" + first.Detail);
            Check(audits.Count == 2, "監査は削除1行＋解除1行");
            Check((await d.EventParticipantStates.AsNoTracking().SingleAsync(x => x.EventId == E7 && x.UserId == registrant.Id)).RowVersion >= 1, "参加状態の行版が進む");
        });
        // 冪等：同じ操作番号・同じ内容の再送は200で何も増えない。別内容は409 operationId。
        var c1 = await Counts(h);
        var replay = await a7.Post(Path(E7), WithRelease(Del(ed, op), s1, ReleaseReason, good));
        Check(replay.Code == 200 && Diff(c1, await Counts(h)) == "", "同じ操作番号・同じ内容の再送は200で、二重に解除・記録しない");
        var diff = await a7.Post(Path(E7), WithRelease(Del(ed, op), s1, ReleaseReason + "別", good));
        Check(diff.Code == 409 && Code(diff) == "operationId" && Diff(c1, await Counts(h)) == "", "同じ操作番号で内容が違えば409（operationId）");

        // 認可：担当管理者でも全体管理者でもなければ404（入力検査より先）／進行状態があれば409 progressStarted
        var (g7, _) = await h.Login(await h.SeedUser("tt-e7-general"));
        Check((await g7.Post(Path(E7), WithRelease(Del(ed), s1, "理由", good))).Code == 404, "権限の無い利用者は404");
        await SeedEvent(h, "tt-e8-release", StoredStart, null, registrant, other7);
        var ed8 = await Ed(a7, "tt-e8-release");
        await h.Db(async d => { d.EventProgressStates.Add(new EventProgressState { EventId = "tt-e8-release", CreatedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var c8 = await Counts(h);
        var started = await a7.Post(Path("tt-e8-release"), WithRelease(Req(Ver(ed8), SetOf(ed8), Rows(ed8).Skip(1), [P1("tt-e8-release")]), P1("tt-e8-release"), "理由", new() { ["tt-e8-release:sp-s1-d1"] = registrant.Id }));
        Check(started.Code == 409 && Code(started) == "progressStarted" && Diff(c8, await Counts(h)) == "", "進行状態があれば理由つきの削除も409（progressStarted）で何も書かない");
    }

    public static async Task RunAsync(Harness h)
    {
        var baseNow = h.Clock.Now;
        var admin = await h.SeedUser("tt-admin", admin: true);
        var manager = await h.SeedUser("tt-manager");
        var other = await h.SeedUser("tt-other");
        var general = await h.SeedUser("tt-general");
        var registrant = await h.SeedUser("tt-registrant", Registrant);
        var registrant2 = await h.SeedUser("tt-registrant2", Registrant + "2");
        const string E1 = "tt-e1", E2 = "tt-e2", E3 = "tt-e3-broken", E4 = "tt-e4-open", E5 = "tt-e5-many", E6 = "tt-e6-overflow";
        await SeedEvent(h, E1, StoredStart, null, registrant, manager);
        await SeedEvent(h, E2, StoredStart, null, null, other);
        var anon = h.NewClient();
        var (m, _) = await h.Login(manager);
        var (a, _) = await h.Login(admin);
        var (o, _) = await h.Login(other);
        var (g, _) = await h.Login(general);

        // ---- 認証・権限 ----------------------------------------------------------------------------------
        var before = await Counts(h); var tt0 = await Tt(h, E1); var oth0 = await Other(h, E1);
        Check((await anon.Post(Path(E1), Req(Zero, Set(), []))).Code == 401 && (await anon.Get(EditorPath(E1))).Code == 401, "未認証の保存・編集用読取は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{manager.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await limited.Post(Path(E1), Req(Zero, Set(), []))).Code == 403 && (await limited.Get(EditorPath(E1))).Code == 403, "限定Cookie(" + kind + ")の保存・読取は403（担当管理者のIDでも）");
        }
        var rvSeed = await h.SeedUser("tt-revoked", admin: true); var (rv, rvSession) = await h.Login(rvSeed);
        Check((await rv.Get(EditorPath(E1))).Code == 200, "（前提）通常セッションの全体管理者は読める");
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(rvSession), UserId = rvSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await rv.Post(Path(E1), Req(Zero, Set(), []))).Code == 401 && (await rv.Get(EditorPath(E1))).Code == 401, "失効後は保存・読取とも401");
        var stamp = await h.SeedUser("tt-stamp", admin: true); var (stampClient, _) = await h.Login(stamp);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamp.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        Check((await stampClient.Post(Path(E1), Req(Zero, Set(), []))).Code == 401, "SecurityStamp変更後は401");
        var suspendedAdmin = await h.SeedUser("tt-suspended-admin", admin: true); var (sac, _) = await h.Login(suspendedAdmin);
        Check((await sac.Get(EditorPath(E1))).Code == 200, "（前提）全体管理者は読める");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == suspendedAdmin.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await sac.Post(Path(E1), Req(Zero, Set(), []))).Code == 401 && (await sac.Get(EditorPath(E1))).Code == 401, "停止中の全体管理者は401");
        var suspended = await h.SeedUser("tt-suspended");
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = suspended.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var (sc, _) = await h.Login(suspended);
        Check((await sc.Get(EditorPath(E1))).Code == 200, "（前提）担当管理者は読める");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == suspended.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await sc.Post(Path(E1), Req(Zero, Set(), []))).Code == 401 && (await sc.Get(EditorPath(E1))).Code == 401, "停止中の担当管理者は401");
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins.Where(x => x.UserId == suspended.Id)); await d.SaveChangesAsync(); });

        // 非担当（他イベントの管理者・一般利用者・権限の外れた全体管理者）と不明IDは区別せず同じ404。入力検査（400）の結果も返さない。
        var demoted = await h.SeedUser("tt-demoted", admin: true); var (dc, _) = await h.Login(demoted);
        Check((await dc.Get(EditorPath(E1))).Code == 200, "（前提）全体管理者は担当なしでも読める");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        var bad = Req("x", Set(), []); bad["settings"] = "neon";
        var notFound = new[] { await o.Post(Path(E1), Req(Zero, Set(), [])), await g.Post(Path(E1), Req(Zero, Set(), [])), await m.Post(Path("missing-event"), Req(Zero, Set(), [])), await dc.Post(Path(E1), Req(Zero, Set(), [])),
            await o.Post(Path(E1), bad), await g.Post(Path(E1), new { }), await o.Get(EditorPath(E1)), await g.Get(EditorPath(E1)), await m.Get(EditorPath("missing-event")), await dc.Get(EditorPath(E1)),
            await m.Post(Path(E2), Req(Zero, Set(), [])), await m.Get(EditorPath(E2)) };
        Check(notFound.All(r => r.Code == 404) && notFound.Select(r => r.Body).Distinct().Count() == 1, "他イベントの管理者・一般利用者・権限の外れた管理者・不明ID・担当外のイベントは同じ404（本文も同一）。検査結果の400も返さない");
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = other.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        Check((await o.Post(Path(E1), bad)).Code == 400, "担当に加わると検査結果（400）を返す");
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins.Where(x => x.UserId == other.Id && x.EventId == E1)); await d.SaveChangesAsync(); });
        Check((await o.Post(Path(E1), Req(Zero, Set(), []))).Code == 404 && (await o.Get(EditorPath(E1))).Code == 404, "担当を外すと（古いセッションでも）即時に404");
        Check(Diff(before, await Counts(h)) == "" && tt0 == await Tt(h, E1) && oth0 == await Other(h, E1), "拒否された要求では何も書かない");

        // ---- 編集用読取 ---------------------------------------------------------------------------------
        var ed = await Ed(m, E1);
        Check(ed.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["definitions", "endsAt", "opensAt", "overrunSeconds", "rows", "scheduledDate", "settings", "timetable", "timetableVersion"]), "編集用読取の項目 " + string.Join(",", ed.EnumerateObject().Select(p => p.Name)));
        Check(System.Text.RegularExpressions.Regex.IsMatch(Ver(ed), "^[0-9a-f]{64}$") && ed.GetProperty("rows").GetArrayLength() == 3 && ed.GetProperty("definitions").GetArrayLength() == 3, "版は64桁hex・行3件・ONにできる定義は削除済みを除く3件");
        var r0 = ed.GetProperty("rows")[0]; var r1 = ed.GetProperty("rows")[1];
        Check(r0.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["artist", "icon", "id", "kind", "parts", "performanceSeconds", "prepSeconds", "title"]) &&
              r1.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["durationSeconds", "id", "kind", "title"]), "行の項目（曲／進行）");
        Check(r0.GetProperty("prepSeconds").ValueKind == JsonValueKind.Null && r0.GetProperty("icon").GetString() == "💿" && ed.GetProperty("rows")[2].GetProperty("prepSeconds").GetInt32() == 0 && ed.GetProperty("rows")[2].GetProperty("icon").ValueKind == JsonValueKind.Null, "準備null（継承）と0、行ごとのアイコン（nullは既定）を区別して返す");
        var s1Parts = r0.GetProperty("parts").EnumerateArray().ToArray();
        Check(s1Parts.Length == 3 && s1Parts.Count(p => p.GetProperty("registered").GetBoolean()) == 1 && s1Parts.All(p => p.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["definitionId", "id", "registered"])), "パートは（id・definitionId・registered）だけで、削除済みの定義の枠は出さない");
        Check(!ed.ToString().Contains(registrant.Id) && !ed.ToString().Contains(Registrant), "登録者のID・名前を返さない");
        Check((await m.Http.GetAsync(EditorPath(E1))).Headers.CacheControl?.NoStore == true, "編集用読取はno-store");
        Check((await m.Get(EditorPath(E1) + "?x=1")).Code == 400 && (await m.Send(HttpMethod.Get, EditorPath(E1), "x", sendOrigin: false, csrfHeader: false)).Code == 400, "編集用読取はクエリ・本文を400で拒否");
        Check((await m.Send(HttpMethod.Post, EditorPath(E1), "{}")).Code is 404 or 405, "編集用読取へのPOSTは通らない");

        // ---- 連鎖計算（開始基準・秒・ミリ秒）：手計算の値と、既存の詳細読取との一致 -----------------------------------------
        // 繰り上げOFF・開始 04:00:30.123Z・既定の準備600秒。曲1（準備null→600）：準備開始04:00:30.123→開始04:10:30.123→終了04:15:00.123。進行90秒→04:16:30.123。曲2（準備0）：開始04:16:30.123→04:19:50.123。
        var s1 = Tl(ed, P1(E1)); var tr = Tl(ed, E1 + ":t1"); var s2 = Tl(ed, P2(E1));
        Check(At(s1, "prepStart") == T("2031-01-02T04:00:30.123Z") && At(s1, "start") == T("2031-01-02T04:10:30.123Z") && At(s1, "end") == T("2031-01-02T04:15:00.123Z") && s1.GetProperty("prepSeconds").GetInt32() == 600 && s1.GetProperty("icon").GetString() == "💿", "曲1：開始基準・準備null＝既定600秒・秒とミリ秒を保つ");
        Check(At(tr, "start") == T("2031-01-02T04:15:00.123Z") && At(tr, "end") == T("2031-01-02T04:16:30.123Z") && tr.GetProperty("prepStart").ValueKind == JsonValueKind.Null, "進行：直前の終了から連鎖");
        Check(At(s2, "start") == T("2031-01-02T04:16:30.123Z") && At(s2, "end") == T("2031-01-02T04:19:50.123Z") && s2.GetProperty("prepSeconds").GetInt32() == 0 && s2.GetProperty("icon").GetString() == "🎵", "曲2：明示0は準備なし・アイコンnullは既定の🎵");
        Check(At(ed.GetProperty("timetable").EnumerateArray().Last(), "end") == T(ed.GetProperty("endsAt").GetString()!) && ed.GetProperty("overrunSeconds").GetInt64() == 0 && ed.GetProperty("settings").GetProperty("plannedEndAt").ValueKind == JsonValueKind.Null, "終了予定なしはoverrun 0");
        var detail = await m.Get($"/api/ui/events/{E1}");
        Check(detail.Code == 200, "（前提）既存の詳細読取は200 " + detail.Code);
        var dRows = detail.Json().GetProperty("timetable").GetProperty("rows").EnumerateArray().ToArray();
        var eRows = ed.GetProperty("timetable").EnumerateArray().ToArray();
        Check(dRows.Length == eRows.Length && dRows.Zip(eRows).All(x => At(x.First, "start") == At(x.Second, "start") && At(x.First, "end") == At(x.Second, "end") && x.First.GetProperty("id").GetString() == x.Second.GetProperty("id").GetString() &&
              x.First.GetProperty("lengthSeconds").GetInt32() == x.Second.GetProperty("lengthSeconds").GetInt32()), "サーバー計算が既存の詳細読取（TimetableCalculator）と全行で一致");

        // ---- 何も変えない保存：書かない・版も変わらない ---------------------------------------------------------------
        var c0 = await Counts(h); tt0 = await Tt(h, E1); oth0 = await Other(h, E1);
        var echo = await m.Post(Path(E1), Echo(ed));
        Check(echo.Code == 200 && Ver(echo.Json()) == Ver(ed) && Diff(c0, await Counts(h)) == "" && tt0 == await Tt(h, E1) && oth0 == await Other(h, E1), "編集用読取の値をそのまま返す保存は何も書かない（既存の重複枠・削除済み定義の枠も不変・版もAuditsも不変）");

        // ---- 基本設定：繰り上げ・秒・準備の継承（要件F05） -------------------------------------------------------------
        // 繰り上げON：曲1の準備開始＝04:01:00、開始＝04:11:00（→分切り上げ済み）、終了04:15:30。進行→04:17:00。曲2：準備開始04:17:00・開始04:17:00・終了04:20:20。
        var round = await m.Post(Path(E1), Req(Ver(ed), Set(round: true), Rows(ed)));
        Check(round.Code == 200, "繰り上げONの保存は200 " + round.Body);
        var rj = round.Json();
        Check(At(Tl(rj, P1(E1)), "prepStart") == T("2031-01-02T04:01:00Z") && At(Tl(rj, P1(E1)), "start") == T("2031-01-02T04:11:00Z") && At(Tl(rj, P1(E1)), "end") == T("2031-01-02T04:15:30Z") &&
              At(Tl(rj, E1 + ":t1"), "end") == T("2031-01-02T04:17:00Z") && At(Tl(rj, P2(E1)), "start") == T("2031-01-02T04:17:00Z") && At(Tl(rj, P2(E1)), "end") == T("2031-01-02T04:20:20Z"), "繰り上げONは曲の準備開始と演奏開始だけ次の分へ（進行は繰り上げない）");
        Check(await h.Db(async d => (await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)) is { RoundStarts: true, DefaultPrepSeconds: 600, ScheduledDate: StoredStart }), "保存は入力値だけ（開始日時は変えない・計算結果は保存しない）");
        // 既定の準備を変えると、継承している曲（準備null）が追従し、0の曲は動かない。
        var pre = await m.Post(Path(E1), Req(Ver(rj), Set(prep: 120), Rows(rj)));
        var pj = pre.Json();
        Check(pre.Code == 200 && Tl(pj, P1(E1)).GetProperty("prepSeconds").GetInt32() == 120 && At(Tl(pj, P1(E1)), "start") == T("2031-01-02T04:02:30.123Z") && Tl(pj, P2(E1)).GetProperty("prepSeconds").GetInt32() == 0 &&
              At(Tl(pj, P2(E1)), "start") == At(Tl(pj, E1 + ":t1"), "end"), "既定の準備時間を変えると準備nullの曲が追従し、0の曲は動かない（保存は入力値のみ）");
        Check(await h.Db(async d => (await d.Songs.AsNoTracking().SingleAsync(x => x.Id == D(E1, "s1"))).PrepSeconds is null && (await d.Songs.AsNoTracking().SingleAsync(x => x.Id == D(E1, "s2"))).PrepSeconds == 0), "DBには準備null／0のまま（継承結果を書き込まない）");
        // 準備を明示値にする・nullへ戻す。
        var explicitPrep = await m.Post(Path(E1), Req(Ver(pj), SetOf(pj), Edit(Rows(pj), 0, x => x["prepSeconds"] = 61)));
        Check(explicitPrep.Code == 200 && Tl(explicitPrep.Json(), P1(E1)).GetProperty("prepSeconds").GetInt32() == 61 && At(Tl(explicitPrep.Json(), P1(E1)), "start") - At(Tl(explicitPrep.Json(), P1(E1)), "prepStart") == TimeSpan.FromSeconds(61), "準備を秒単位の明示値にできる（61秒）");
        var backNull = await m.Post(Path(E1), Req(Ver(explicitPrep.Json()), SetOf(pj), Edit(Rows(explicitPrep.Json()), 0, x => x["prepSeconds"] = null)));
        Check(backNull.Code == 200 && backNull.Json().GetProperty("rows")[0].GetProperty("prepSeconds").ValueKind == JsonValueKind.Null && Tl(backNull.Json(), P1(E1)).GetProperty("prepSeconds").GetInt32() == 120, "準備をnullへ戻すと再び既定（120秒）を継承する");
        // 準備0と明示0の区別：継承の曲を0にすると既定に関わらず準備なし。
        var zeroPrep = await m.Post(Path(E1), Req(Ver(backNull.Json()), SetOf(backNull.Json()), Edit(Rows(backNull.Json()), 0, x => x["prepSeconds"] = 0)));
        Check(zeroPrep.Code == 200 && Tl(zeroPrep.Json(), P1(E1)).GetProperty("prepSeconds").GetInt32() == 0 && await h.Db(async d => (await d.Songs.AsNoTracking().SingleAsync(x => x.Id == D(E1, "s1"))).PrepSeconds == 0), "準備0は「準備なし」（nullの継承と区別して保存）");
        // 元に戻す。
        var restore = await m.Post(Path(E1), Req(Ver(zeroPrep.Json()), Set(), Edit(Rows(zeroPrep.Json()), 0, x => x["prepSeconds"] = null)));
        Check(restore.Code == 200 && (await Ed(m, E1)).GetProperty("settings").GetProperty("defaultPrepSeconds").GetInt32() == 600, "（後始末）既定600・繰り上げOFF・準備nullへ戻す");
        Check(await h.Db(async d => (await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)).RowVersion == 7), "ここまでの保存でSessionEvent.RowVersion（概要の版）は動かない");

        // ---- 表示形式・アイコン・終了予定・overrun --------------------------------------------------------------------
        ed = await Ed(m, E1);
        var disp = await m.Post(Path(E1), Req(Ver(ed), Set(clock: "minutes", duration: "colon", icon: "🎤"), Rows(ed)));
        Check(disp.Code == 200 && Tl(disp.Json(), P2(E1)).GetProperty("icon").GetString() == "🎤" && Tl(disp.Json(), P1(E1)).GetProperty("icon").GetString() == "💿" && disp.Json().GetProperty("settings").GetProperty("clockFormat").GetString() == "minutes", "時刻・所要時間表示・既定アイコンを保存。行ごとのアイコンが既定に優先");
        // 終了予定（秒・ミリ秒つき・offsetつき）を保存し、同じ時刻の再送では原文のまま残る。終了超過でも保存は止まらない。
        const string PlannedOriginal = "2031-01-02T13:10:00.456+09:00"; // = 04:10:00.456Z（終了04:19:50.123Zより前＝超過）
        var withEnd = await m.Post(Path(E1), Req(Ver(disp.Json()), Set(clock: "minutes", duration: "colon", icon: "🎤", end: PlannedOriginal), Rows(disp.Json())));
        Check(withEnd.Code == 200 && withEnd.Json().GetProperty("overrunSeconds").GetInt64() == (long)Math.Ceiling((T("2031-01-02T04:19:50.123Z") - T("2031-01-02T04:10:00.456Z")).TotalSeconds) &&
              withEnd.Json().GetProperty("overrunSeconds").GetInt64() > 0, "終了予定を超えても保存は止まらず、overrunSecondsを返す");
        Check(await h.Db(async d => (await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)).PlannedEndAt == "2031-01-02T04:10:00.456Z"), "終了予定は固定幅のミリ秒UTCで保存（秒・ミリ秒を丸めない）");
        var again = await m.Post(Path(E1), Req(Ver(withEnd.Json()), SetOf(withEnd.Json()), Rows(withEnd.Json())));
        Check(again.Code == 200 && Ver(again.Json()) == Ver(withEnd.Json()) && withEnd.Json().GetProperty("settings").GetProperty("plannedEndAt").GetString() == T("2031-01-02T04:10:00.456Z").ToString("O"), "編集用読取どおりの値を返す保存は何も変えない");
        await h.Db(async d => { var e = await d.SessionEvents.SingleAsync(x => x.Id == E1); e.PlannedEndAt = "2031-01-02T13:10:00.456+09:00"; await d.SaveChangesAsync(); });
        var keepRaw = await m.Post(Path(E1), Req(Ver(await Ed(m, E1)), SetOf(await Ed(m, E1)), Rows(await Ed(m, E1))));
        Check(keepRaw.Code == 200 && await h.Db(async d => (await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)).PlannedEndAt == "2031-01-02T13:10:00.456+09:00"), "変更が無ければ保存済みの原文（offset表記）のまま残す");
        var clearEnd = await m.Post(Path(E1), Req(Ver(await Ed(m, E1)), Set(clock: "minutes", duration: "colon", icon: "🎤"), Rows(await Ed(m, E1))));
        Check(clearEnd.Code == 200 && clearEnd.Json().GetProperty("overrunSeconds").GetInt64() == 0 && clearEnd.Json().GetProperty("settings").GetProperty("plannedEndAt").ValueKind == JsonValueKind.Null, "終了予定をnullへ戻せる");
        var restoreSettings = await m.Post(Path(E1), Req(Ver(clearEnd.Json()), Set(), Rows(clearEnd.Json())));
        Check(restoreSettings.Code == 200, "（後始末）基本設定を戻す");

        // ---- 行の追加（key）・編集・並べ替え・削除（論理削除）と Audits --------------------------------------------------
        ed = await Ed(m, E1);
        var rowsNow = Rows(ed); c0 = await Counts(h); oth0 = await Other(h, E1);
        var auditsBefore = (await h.Db(d => d.Audits.AsNoTracking().Select(x => x.Id).ToListAsync())).ToHashSet();
        var added = await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), [.. rowsNow, Song(null, "n1", "  新しい曲  ", "新しい歌手", 301, 5, "🎤", D(E1, "d1"), D(E1, "d3")), Tr(null, "n2", "追加の進行", 45)]));
        Check(added.Code == 200 && added.Json().GetProperty("rows").GetArrayLength() == 5, "曲と進行の追加は200 " + added.Body);
        var aj = added.Json(); var newSong = aj.GetProperty("rows")[3]; var newTr = aj.GetProperty("rows")[4];
        Check(newSong.GetProperty("title").GetString() == "新しい曲" && newSong.GetProperty("id").GetString() != "n1" && Guid.TryParse(newSong.GetProperty("id").GetString(), out _) && newSong.GetProperty("parts").GetArrayLength() == 2 &&
              newSong.GetProperty("performanceSeconds").GetInt32() == 301 && newSong.GetProperty("prepSeconds").GetInt32() == 5 && newTr.GetProperty("durationSeconds").GetInt32() == 45, "新しい行のIDはサーバー生成（keyは使わない）・trim・秒を保持・パートはON指定の定義ごとに1枠");
        Check(Diff(c0, await Counts(h)) == "Audits:+2,SongParts:+2,Songs:+1,TimeParts:+2" && oth0 == await Other(h, E1), "増えた表は Audits・SongParts・Songs・TimeParts だけ。概要・行版・フェーズ・定義・配色は不変");
        await h.Db(async d =>
        {
            var tp = await d.TimeParts.AsNoTracking().Where(x => x.EventId == E1 && x.DeletedAt == null).OrderBy(x => x.SortOrder).ToListAsync();
            Check(tp.Count == 5 && tp.Select(x => x.SortOrder).SequenceEqual([0, 1, 2, 3, 4]) && tp.All(x => x.Kind != "Opening") && tp[4].Icon is null && tp[4].Kind == "Transition" && tp[3].Icon == "🎤", "並びはSortOrder 0から。進行のIconはnull（DB制約）・開場行は保存しない");
            var song = await d.Songs.AsNoTracking().SingleAsync(x => x.Title == "新しい曲");
            Check(song.SortOrder == 3 && song.Artist == "新しい歌手" && tp[3].SongId == song.Id, "曲と時間枠は1対1・曲のSortOrderも同期");
            var audits = (await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evt:")).OrderBy(x => x.Id).ToListAsync()).Where(x => !auditsBefore.Contains(x.Id)).ToList();
            Check(audits.Count == 2 && audits.All(x => x.Action == "TimePartAdded" && x.ActorId == manager.Id && x.At == h.Clock.Now.ToUnixTimeSeconds()) && audits.All(x => x.Id.Length is 69 or 71 && x.Id.StartsWith("evt:") && x.Id[36] == ':'), "Audits.Idは evt:+32桁+:+32桁（複数行は#n）で、Actionは TimePartAdded");
            Check(audits.All(x => AuditState.Parse(x.AfterState) is { Count: > 0 }), "タイムテーブルの追加の監査に操作後の状態データが残る");
            // Audits.Id・EntityId にはランダムな16進（ハッシュ・GUID）が入るため、"301" の単純な部分一致は約5%で偶然に当たる。
            // 16進の文字に挟まれていない単独の "301"（＝入力した演奏時間そのもの）だけを内容の混入とみなす。
            var auditJson = JsonSerializer.Serialize(audits);
            Check(!auditJson.Contains("新しい") && !System.Text.RegularExpressions.Regex.IsMatch(auditJson, "(?<![0-9a-fA-F])301(?![0-9a-fA-F])"), "監査に曲名・時間などの内容を書かない");
            Check(audits.Count(x => x.Detail is not null) == 1 && audits.Single(x => x.Detail is not null).Detail == "曲 追加1；進行 追加1" && audits.Select(x => x.Detail).All(x => x is null || x.Length <= 1000), "Detail（N04）は先頭の1行だけで、行の種類ごとの件数のみ（曲名・秒数を含まない）：" + string.Join("|", audits.Select(x => x.Detail)));
        });
        // 編集（曲名・アーティスト・演奏時間・アイコン）と、パートのON/OFF（未登録の枠のみ）。
        ed = aj; rowsNow = Rows(ed); c0 = await Counts(h);
        var newSongPartId = newSong.GetProperty("id").GetString()!; // 行ID（TimePartのID）
        var newSongId = await h.Db(async d => (await d.TimeParts.AsNoTracking().SingleAsync(x => x.Id == newSongPartId)).SongId!);
        var edit = await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), Edit(Edit(rowsNow, 3, x => { x["title"] = "改題"; x["performanceSeconds"] = 59; x["icon"] = null; x["parts"] = new[] { D(E1, "d3") }; }), 4, x => { x["title"] = "改題の進行"; x["durationSeconds"] = 0; })));
        Check(edit.Code == 200 && edit.Json().GetProperty("rows")[3].GetProperty("title").GetString() == "改題" && edit.Json().GetProperty("rows")[3].GetProperty("parts").GetArrayLength() == 1 && edit.Json().GetProperty("rows")[4].GetProperty("durationSeconds").GetInt32() == 0, "曲・進行の編集とパートOFF（未登録）は200");
        Check(Diff(c0, await Counts(h)) == "Audits:+3,SongParts:-1" && await h.Db(async d => await d.SongParts.CountAsync(x => x.SongId == newSongId) == 1 && await d.TimeParts.CountAsync(x => x.EventId == E1 && x.DeletedAt == null) == 5), "編集の監査は Edited×2＋SongPartsChanged（SongPartsは1枠だけ削除） " + Diff(c0, await Counts(h)));
        Check((await NewDetails(h, auditsBefore)).Where(x => x.StartsWith("曲 編集", StringComparison.Ordinal)).SequenceEqual(["曲 編集1；進行 編集1；パートON/OFF変更1曲"]), "編集のDetailは件数・種別だけ（曲 編集1；進行 編集1；パートON/OFF変更1曲。改題などの値を含まない）");
        // 並べ替え：進行n2を先頭へ。移動した行だけにMovedの監査（削除・新規・玉突きは数えない）。
        ed = edit.Json(); rowsNow = Rows(ed); c0 = await Counts(h);
        var moveOrder = new List<object> { rowsNow[4], rowsNow[0], rowsNow[1], rowsNow[2], rowsNow[3] };
        var moved = await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), moveOrder));
        Check(moved.Code == 200 && moved.Json().GetProperty("rows")[0].GetProperty("title").GetString() == "改題の進行" && moved.Json().GetProperty("timetable")[0].GetProperty("id").GetString() == IdOf(rowsNow[4]), "並べ替えは200・計算結果も新しい並び");
        Check(Diff(c0, await Counts(h)) == "Audits:+1" && await h.Db(async d => (await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evt:")).OrderByDescending(x => x.Id).ToListAsync()).Count(x => x.Action == "TimePartMoved") == 1) && await h.Db(async d => (await d.TimeParts.AsNoTracking().Where(x => x.EventId == E1 && x.DeletedAt == null).OrderBy(x => x.SortOrder).Select(x => x.SortOrder).ToListAsync()).SequenceEqual([0, 1, 2, 3, 4])), "移動した行だけにTimePartMoved（1件）・SortOrderは0から振り直し");
        Check((await NewDetails(h, auditsBefore)).Count(x => x == "並べ替え") == 1, "並べ替えのDetailは「並べ替え」だけ");
        Check(await h.Db(async d => (await d.Songs.AsNoTracking().Where(x => x.EventId == E1 && x.DeletedAt == null).ToListAsync()).All(s => d.TimeParts.Any(t => t.SongId == s.Id && t.SortOrder == s.SortOrder))), "並べ替え後、曲のSortOrderも時間枠と一致");
        var movedTimes = moved.Json().GetProperty("timetable").EnumerateArray().Select(x => At(x, "start")).ToArray();
        Check(movedTimes.Zip(movedTimes.Skip(1)).All(p => p.First <= p.Second) && At(moved.Json().GetProperty("timetable")[0], "start") == T("2031-01-02T04:00:30.123Z"), "並べ替え後の連鎖計算（先頭は開始時刻から）");
        // 削除：論理削除だけ（物理削除しない・IDは再利用しない）。
        ed = moved.Json(); rowsNow = Rows(ed); c0 = await Counts(h);
        var trId = IdOf(rowsNow[0]);
        var delIds = new[] { trId, newSongPartId, D(E1, "t1") };
        var delRows = rowsNow.Where(x => !delIds.Contains(IdOf(x))).ToList();
        var tpBeforeDelete = await h.Db(d => d.TimeParts.CountAsync(x => x.EventId == E1));
        var deleted = await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), delRows, delIds));
        Check(deleted.Code == 200 && deleted.Json().GetProperty("rows").GetArrayLength() == 2, "削除（未登録の曲・進行）は200 " + deleted.Body);
        Check(Diff(c0, await Counts(h)) == "Audits:+3" && await h.Db(d => d.TimeParts.CountAsync(x => x.EventId == E1)) == tpBeforeDelete && await h.Db(async d => (await d.TimeParts.AsNoTracking().Where(x => x.EventId == E1 && x.DeletedAt != null).CountAsync()) == 3 &&
              (await d.Songs.AsNoTracking().SingleAsync(x => x.Id == newSongId)).DeletedAt is not null && (await d.TimeParts.AsNoTracking().Where(x => x.EventId == E1 && x.DeletedAt == null).OrderBy(x => x.SortOrder).Select(x => x.SortOrder).ToListAsync()).SequenceEqual([0, 1])), "削除は論理削除だけ（行は残る・DeletedAtが入る）・残りのSortOrderを0から振り直す");
        Check(await h.Db(async d => (await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evt:") && x.Action == "TimePartDeleted").Select(x => x.EntityId).ToListAsync()).Order().SequenceEqual(new[] { trId, newSongPartId, D(E1, "t1") }.Order())), "削除の監査は行ID（TimePartDeleted）");
        var delKinds = await h.Db(d => d.TimeParts.AsNoTracking().Where(x => delIds.Contains(x.Id)).Select(x => x.Kind).ToListAsync());
        var delExpected = string.Join("；", new[] { ("曲", delKinds.Count(x => x == "Song")), ("進行", delKinds.Count(x => x == "Transition")) }.Where(x => x.Item2 > 0).Select(x => x.Item1 + " 削除" + x.Item2));
        Check((await NewDetails(h, auditsBefore)).Contains(delExpected) && delExpected.Length > 0, "削除のDetailは種別ごとの件数だけ：" + delExpected);
        // IDは再利用しない：新しい曲を追加すると別のID。
        var again2 = await m.Post(Path(E1), Req(Ver(deleted.Json()), SetOf(deleted.Json()), [.. Rows(deleted.Json()), Song(null, "r1", "再追加", "", 100, null, null, D(E1, "d1"))]));
        Check(again2.Code == 200 && again2.Json().GetProperty("rows")[2].GetProperty("id").GetString() != newSongPartId && await h.Db(async d => await d.TimeParts.CountAsync(x => x.Id == newSongPartId) == 1), "削除済みの行IDを再利用しない");
        // 進行の追加で元の並びへ戻す（後続の検査のため進行t1を再作成して曲の間へ）。
        var rebuilt = await m.Post(Path(E1), Req(Ver(again2.Json()), SetOf(again2.Json()), [Rows(again2.Json())[0], Tr(null, "t", "合成の転換", 90), Rows(again2.Json())[1], Rows(again2.Json())[2]], null));
        Check(rebuilt.Code == 200, "（後始末）進行を再作成 " + rebuilt.Body);
        var remove3 = await m.Post(Path(E1), Req(Ver(rebuilt.Json()), SetOf(rebuilt.Json()), Rows(rebuilt.Json()).Take(3), [IdOf(Rows(rebuilt.Json())[3])]));
        Check(remove3.Code == 200 && remove3.Json().GetProperty("rows").GetArrayLength() == 3, "（後始末）追加分を削除");

        // ---- 既存枠の保護（パートON/OFF・登録済みの曲） -----------------------------------------------------------------
        ed = await Ed(m, E1); c0 = await Counts(h); tt0 = await Tt(h, E1);
        var s1Id = ed.GetProperty("rows")[0].GetProperty("id").GetString()!;
        Check(s1Id == P1(E1) && ed.GetProperty("rows")[0].GetProperty("parts").GetArrayLength() == 3, "（前提）曲1は登録済み1・未登録の重複2");
        // 登録済みのパートのOFF → 409
        var offRegistered = await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), Edit(Rows(ed), 0, x => x["parts"] = new[] { D(E1, "d2") })));
        Check(offRegistered.Code == 409 && Code(offRegistered) == "registered-part" && offRegistered.Json().GetProperty("currentVersion").ValueKind == JsonValueKind.Null && Diff(c0, await Counts(h)) == "" && tt0 == await Tt(h, E1), "登録済みのパートのOFFは409（registered-part）で何も書かない");
        // 登録済みの曲の削除 → 409
        var delRegistered = await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), Rows(ed).Skip(1), [s1Id]));
        Check(delRegistered.Code == 409 && Code(delRegistered) == "registered-song" && Diff(c0, await Counts(h)) == "" && tt0 == await Tt(h, E1), "登録者がいる曲の削除は409（registered-song）で何も書かない");
        Check(!offRegistered.Body.Contains(registrant.Id) && !offRegistered.Body.Contains(Registrant) && !delRegistered.Body.Contains(Registrant), "409応答に登録者の情報を出さない");
        await ReleaseDeleteAsync(h, m, registrant, registrant2); c0 = await Counts(h); // 別イベントの検査分を基準へ含める
        // 重複枠を統合しない（ONのまま・既存の枠あり→何も変えない）／未登録のパートだけOFFにすると、同種の重複枠は両方消え、登録済み・削除済み定義の枠は残る。
        var offD2 = await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), Edit(Rows(ed), 0, x => x["parts"] = new[] { D(E1, "d1") })));
        Check(offD2.Code == 200 && offD2.Json().GetProperty("rows")[0].GetProperty("parts").GetArrayLength() == 1 && Diff(c0, await Counts(h)) == "Audits:+1,SongParts:-2", "未登録のパートのOFFは同種の未登録枠だけを削除（200）");
        await h.Db(async d =>
        {
            var left = await d.SongParts.AsNoTracking().Where(x => x.SongId == D(E1, "s1")).OrderBy(x => x.Id).ToListAsync();
            Check(left.Count == 2 && left.Any(x => x.PartDefinitionId == D(E1, "d1") && x.AssignedUserId == registrant.Id && x.PhaseId == E1 + ":view") && left.Any(x => x.PartDefinitionId == D(E1, "dx")), "登録済みの枠と、削除済みの定義を指す既存の枠はそのまま残る");
            Check((await d.Audits.AsNoTracking().SingleAsync(x => x.Action == "SongPartsChanged" && x.EntityId == s1Id)).Id.StartsWith("evt:"), "パート変更の監査は SongPartsChanged（行ID）");
        });
        // ONにする（既存の枠なし→1枠を作る）。ONのまま既に枠がある→何も変えない。
        ed = offD2.Json(); c0 = await Counts(h);
        var onD2 = await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), Edit(Rows(ed), 0, x => x["parts"] = new[] { D(E1, "d1"), D(E1, "d2") })));
        Check(onD2.Code == 200 && onD2.Json().GetProperty("rows")[0].GetProperty("parts").GetArrayLength() == 2 && Diff(c0, await Counts(h)) == "Audits:+1,SongParts:+1", "ONにすると定義ごとに1枠を作る");
        ed = onD2.Json(); c0 = await Counts(h);
        var onAgain = await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), Edit(Rows(ed), 0, x => x["parts"] = new[] { D(E1, "d2"), D(E1, "d1") })));
        Check(onAgain.Code == 200 && Diff(c0, await Counts(h)) == "" && Ver(onAgain.Json()) == Ver(ed), "ONのまま（順序違い）は何も変えない");
        // 削除済みの定義・他イベントの定義・未登録の定義は400。登録の無い曲を0パートにはできない。
        Check((await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), Edit(Rows(ed), 0, x => x["parts"] = new[] { D(E1, "d1"), D(E1, "dx") })))).Code == 400, "削除済みの定義を指定すると400");
        var badParts = await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), Edit(Rows(ed), 0, x => x["parts"] = new[] { D(E2, "d1") })));
        Check(badParts.Code == 400 && Code(badParts) == "parts", "他イベントの定義IDは400（parts）");
        Check(Code(await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), Edit(Rows(ed), 0, x => x["parts"] = Array.Empty<string>())))) == "parts" && Code(await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), Edit(Rows(ed), 0, x => x["parts"] = new[] { D(E1, "d1"), D(E1, "d1") })))) == "parts", "曲に0パート・同じ定義の重複は400（parts）");
        Check(Code(await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), Edit(Rows(ed), 0, x => x["parts"] = new[] { "missing-definition" })))) == "parts", "不明な定義IDは400（parts）");

        // ---- 版：登録の変化では動かない／競合は409 ---------------------------------------------------------------------
        ed = await Ed(m, E1); var vBefore = Ver(ed); oth0 = await Other(h, E1);
        await h.Db(async d =>
        {
            var slot = await d.SongParts.SingleAsync(x => x.SongId == D(E1, "s2") && x.PartDefinitionId == D(E1, "d2"));
            slot.AssignedUserId = registrant2.Id; slot.PhaseId = E1 + ":view"; slot.RowVersion += 1; await d.SaveChangesAsync();
        });
        var edAfterReg = await Ed(m, E1);
        Check(Ver(edAfterReg) == vBefore && await Other(h, E1) == oth0 && edAfterReg.GetProperty("rows")[2].GetProperty("parts")[0].GetProperty("registered").GetBoolean(), "登録が変わっても timetableVersion は変わらず、概要・行版も不変（registered表示だけ変わる）");
        var staleOff = await m.Post(Path(E1), Req(vBefore, SetOf(ed), Edit(Rows(ed), 2, x => x["parts"] = new[] { D(E1, "d1") })));
        Check(staleOff.Code == 409 && Code(staleOff) == "registered-part", "古い画面から、登録が入った枠のOFFは保存時の確認で409（registered-part）");
        await h.Db(async d =>
        {
            var slot = await d.SongParts.SingleAsync(x => x.SongId == D(E1, "s2") && x.PartDefinitionId == D(E1, "d2"));
            slot.AssignedUserId = null; slot.PhaseId = null; slot.RowVersion += 1; await d.SaveChangesAsync();
        });
        var change = await m.Post(Path(E1), Req(vBefore, SetOf(ed), Edit(Rows(ed), 2, x => x["title"] = "版の確認")));
        Check(change.Code == 200 && Ver(change.Json()) != vBefore, "内容を変えると版が変わる");
        var stale = await m.Post(Path(E1), Req(vBefore, SetOf(ed), Edit(Rows(ed), 2, x => x["title"] = Sentinel)));
        Check(stale.Code == 409 && Code(stale) == "timetableVersion" && stale.Json().GetProperty("currentVersion").GetString() == Ver(change.Json()) && !stale.Body.Contains(Sentinel), "古い版での保存は409（currentVersion付き・入力値を返さない）");
        Check((await Ed(a, E1)).GetProperty("rows")[2].GetProperty("title").GetString() == "版の確認", "競合した保存は何も書かない（最後の保存が黙って勝たない）");
        // 概要の保存・フェーズ保存は timetableVersion を動かさない（逆も然り：RowVersionは上がらない）。
        var edO = await Ed(m, E1); var rowVersionBefore = await h.Db(async d => (await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)).RowVersion);
        await h.Db(async d => { var e = await d.SessionEvents.SingleAsync(x => x.Id == E1); e.Title = "概要の書換え"; e.RowVersion += 1; await d.SaveChangesAsync(); });
        Check(Ver(await Ed(m, E1)) == Ver(edO), "概要（題名・行版）の変更では timetableVersion が動かない");
        var titleSave = await m.Post(Path(E1), Req(Ver(edO), SetOf(edO), Edit(Rows(edO), 2, x => x["title"] = "曲2")));
        Check(titleSave.Code == 200 && await h.Db(async d => (await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)).RowVersion == rowVersionBefore + 1), "タイムテーブル保存は概要の行版を動かさない（概要側の+1のままで、この保存では上がらない）");
        await h.Db(async d => { var e = await d.SessionEvents.SingleAsync(x => x.Id == E1); e.Title = "合成のタイムテーブル " + E1; e.RowVersion = 7; await d.SaveChangesAsync(); });

        // ---- 冪等・Audits ---------------------------------------------------------------------------------------------
        ed = await Ed(m, E1); c0 = await Counts(h);
        var op = Guid.NewGuid().ToString();
        var idemBody = Req(Ver(ed), Set(prep: 300), Edit(Edit(Rows(ed), 0, x => x["title"] = "冪等の確認"), 1, x => x["durationSeconds"] = 91), null, op);
        var knownAudits = (await h.Db(d => d.Audits.AsNoTracking().Select(x => x.Id).ToListAsync())).ToHashSet();
        var first = await m.Post(Path(E1), idemBody);
        var afterFirst = await Counts(h);
        Check(first.Code == 200 && Diff(c0, afterFirst) == "Audits:+3", "（前提）複数行の保存は成功（設定・編集×2）");
        var retry = await m.Post(Path(E1), idemBody);
        Check(retry.Code == 200 && retry.Body == first.Body && Diff(afterFirst, await Counts(h)) == "", "同じoperationIdと内容の再送は200で現在の状態を返し、何も書かない");
        var diffBody = Req(Ver(ed), Set(prep: 301), Rows(ed), null, op);
        var conflictOp = await m.Post(Path(E1), diffBody);
        Check(conflictOp.Code == 409 && Code(conflictOp) == "operationId" && Diff(afterFirst, await Counts(h)) == "", "同じoperationIdで内容違いは409（operationId）");
        var idemAudits = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evt:")).ToListAsync());
        var ours = idemAudits.Where(x => !knownAudits.Contains(x.Id)).ToList();
        Check(ours.Count == 3 && ours.Select(x => x.Id).Distinct().Count() == 3 && ours.Count(x => x.Id.Contains('#')) == 2 && ours.Single(x => x.Action == "TimetableSettingsUpdated").EntityId == E1 && ours.Count(x => x.Action == "TimePartEdited") == 2, "Audits.Idは接尾辞で一意・設定はイベントID・編集は行ID");
        Check(!JsonSerializer.Serialize(idemAudits).Contains("冪等"), "監査に内容を書かない");
        Check(ours.Count(x => x.Detail is not null) == 1 && ours.Single(x => x.Detail is not null).Detail!.Contains("基本設定変更") && ours.Single(x => x.Detail is not null).Detail!.Contains("編集") && ours.All(x => x.Detail is null || !x.Detail.Contains("冪等")) && ours.Single(x => x.Detail is not null).Id == ours.Single(x => x.Action == "TimetableSettingsUpdated").Id,
            "冪等の保存のDetailは先頭の1行だけ（編集件数・基本設定変更）。再送・内容違い409でDetailは増えない：" + ours.Single(x => x.Detail is not null).Detail);
        // 他の操作者・他のイベントの同じoperationIdは別。
        var opAdmin = await a.Post(Path(E1), Req(Ver(first.Json()), Set(prep: 300), Rows(first.Json()), null, op));
        Check(opAdmin.Code == 200 && Ver(opAdmin.Json()) == Ver(first.Json()), "別の操作者の同じoperationIdは別の操作（変更なしで200）");
        await m.Post(Path(E1), Req(Ver(first.Json()), Set(), Edit(Edit(Rows(first.Json()), 0, x => x["title"] = "合成の曲1"), 1, x => x["durationSeconds"] = 90)));

        // ---- 原子性（トリガー注入）：先に書いた更新も全体を巻き戻す --------------------------------------------------------
        ed = await Ed(m, E1);
        var rbRows = Rows(ed);
        var rbBody = () => Req(Ver(ed), Set(prep: 17, round: true), [Edit(rbRows, 0, x => { x["title"] = Sentinel; x["parts"] = new[] { D(E1, "d1"), D(E1, "d3") }; })[0], rbRows[1], Edit(rbRows, 2, x => x["title"] = Sentinel + "2")[2],
            Song(null, "rb", Sentinel + "-new", "", 77, null, null, D(E1, "d1")), Tr(null, "rbt", Sentinel + "-tr", 5)]);
        // 曲1のd2を落としてd3を足し、設定・編集・新規（曲・進行）・並びをまとめて書く要求。
        foreach (var (table, kind, trigger) in new[] { ("Audits", "INSERT", "tt_fail_audit"), ("SessionEvents", "UPDATE", "tt_fail_event"), ("Songs", "INSERT", "tt_fail_sins"), ("Songs", "UPDATE", "tt_fail_supd"), ("TimeParts", "INSERT", "tt_fail_pins"),
                     ("TimeParts", "UPDATE", "tt_fail_pupd"), ("SongParts", "INSERT", "tt_fail_spins"), ("SongParts", "DELETE", "tt_fail_spdel") })
        {
            var rb = await Counts(h); var fp = await Tt(h, E1); var other0 = await Other(h, E1);
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE {kind} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
            var failed = await m.Post(Path(E1), rbBody());
            Check(failed.Code == 500 && Diff(rb, await Counts(h)) == "" && fp == await Tt(h, E1) && other0 == await Other(h, E1), $"{table}の{kind}の失敗は500で全表とも不変（全体を巻き戻す）");
            Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains(Sentinel), "失敗の応答に例外本文・入力値を出さない");
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        var okAfterFail = await m.Post(Path(E1), rbBody());
        Check(okAfterFail.Code == 200, "失敗は記録を残さず、同じ版から保存し直せる " + okAfterFail.Body);
        {
            var cur = await Ed(m, E1);
            var cr = Rows(cur);
            Check((await m.Post(Path(E1), Req(Ver(cur), Set(), [Edit(cr, 0, x => x["title"] = "合成の曲1")[0], cr[1], Edit(cr, 2, x => x["title"] = "曲2")[2]], [IdOf(cr[3]), IdOf(cr[4])]))).Code == 200, "（後始末）追加分を削除して設定・題名を戻す");
        }

        // ---- 同時保存（複数ラウンド）：同じ版から同時に出した要求は1件だけ成功 --------------------------------------------------
        for (var roundNo = 0; roundNo < 4; roundNo++)
        {
            ed = await Ed(m, E1); var cr = await Counts(h);
            var reqs = Enumerable.Range(0, 6).Select(i => (i % 2 == 0 ? m : a).Post(Path(E1), Req(Ver(ed), SetOf(ed), Edit(Rows(ed), 0, x => x["title"] = $"同時{roundNo}-{i}"))));
            var results = await Task.WhenAll(reqs);
            Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 409) == 5, $"同時保存（{roundNo + 1}回目）は成功1件・競合5件（最後の保存が黙って勝たない）");
            Check(Diff(cr, await Counts(h)) == "Audits:+1", "同時保存の監査は成功した1件分だけ");
            Check(Ver(results.Single(r => r.Code == 200).Json()) == Ver(await Ed(m, E1)), "成功応答は保存後の状態");
        }
        await m.Post(Path(E1), Req(Ver(await Ed(m, E1)), Set(), Edit(Rows(await Ed(m, E1)), 0, x => x["title"] = "合成の曲1")));

        // ---- 入力の検査（400）。固定コードだけで、入力値を返さない ---------------------------------------------------------
        ed = await Ed(m, E1); var cb = await Counts(h); tt0 = await Tt(h, E1);
        var rows0 = Rows(ed); var v0 = Ver(ed); var set0 = SetOf(ed);
        async Task<string> C(Dictionary<string, object?> body) { var r = await m.Post(Path(E1), body); Check(r.Code == 400 && !r.Body.Contains(Sentinel), "400は入力値を返さない"); return Code(r); }
        Dictionary<string, object?> WithSet(Action<Dictionary<string, object?>> f) { var s = new Dictionary<string, object?>(set0); f(s); return Req(v0, s, rows0); }
        Dictionary<string, object?> WithRow(int i, Action<Dictionary<string, object?>> f) => Req(v0, set0, Edit(rows0, i, f));
        Dictionary<string, object?> WithTop(Action<Dictionary<string, object?>> f) { var b = Req(v0, set0, rows0); f(b); return b; }
        // トップレベル
        Check(await C(WithTop(b => b["extra"] = 1)) == "body" && await C(WithTop(b => b.Remove("deleted"))) == "body" && await C(WithTop(b => b["operationId"] = "not-a-guid")) == "operationId" &&
              await C(WithTop(b => b["expectedVersion"] = "ABC")) == "expectedVersion" && await C(WithTop(b => b["rows"] = "x")) == "rows" && await C(WithTop(b => b["deleted"] = "x")) == "deleted", "トップレベルの余分・欠落・型違い・operationId・版の形式は400");
        Check((await m.Send(HttpMethod.Post, Path(E1), "[]")).Code == 400 && (await m.Send(HttpMethod.Post, Path(E1), "{")).Code == 400, "オブジェクト以外・壊れたJSONは400");
        // 基本設定
        Check(await C(WithSet(s => s["extra"] = 1)) == "settings" && await C(WithSet(s => s.Remove("songIcon"))) == "settings" && await C(WithSet(s => s["defaultPrepSeconds"] = -1)) == "settings" && await C(WithSet(s => s["defaultPrepSeconds"] = 86401)) == "settings" &&
              await C(WithSet(s => s["defaultPrepSeconds"] = 1.5)) == "settings" && await C(WithSet(s => s["clockFormat"] = "hours")) == "settings" && await C(WithSet(s => s["durationFormat"] = "x")) == "settings" && await C(WithSet(s => s["roundStarts"] = "true")) == "settings" &&
              await C(WithSet(s => s["songIcon"] = "🎸")) == "settings" && await C(WithSet(s => s["plannedEndAt"] = "2031-01-02T13:10:00")) == "settings" && await C(WithSet(s => s["plannedEndAt"] = 5)) == "settings" &&
              await C(WithSet(s => s["plannedEndAt"] = "2031-01-02T04:00:30.122Z")) == "settings" && await C(WithSet(s => s["plannedEndAt"] = "1999-12-31T00:00:00Z")) == "settings", "基本設定の余分・欠落・範囲外・形式違い・開始より前の終了予定は400（settings）");
        Check((await m.Post(Path(E1), WithSet(s => { s["defaultPrepSeconds"] = 86400; s["plannedEndAt"] = "2031-01-02T04:00:30.123Z"; }))).Code == 200, "境界値：既定の準備86400秒・終了予定＝開始ちょうどは受け付ける");
        await m.Post(Path(E1), Req(Ver(await Ed(m, E1)), set0, rows0));
        ed = await Ed(m, E1); v0 = Ver(ed); rows0 = Rows(ed); set0 = SetOf(ed);
        // 行
        Check(await C(WithRow(0, r => r.Remove("prepSeconds"))) == "rows" && await C(WithRow(0, r => r["extra"] = 1)) == "rows" && await C(WithRow(0, r => r["key"] = "k")) == "rows" && await C(WithRow(0, r => r.Remove("id"))) == "rows" &&
              await C(WithRow(0, r => r["kind"] = "Opening")) == "rows" && await C(WithRow(1, r => r["icon"] = "🎵")) == "rows" && await C(WithRow(0, r => r.Remove("icon"))) == "rows" && await C(WithRow(0, r => r.Remove("artist"))) == "rows", "行の余分・欠落（prepSeconds の省略を含む）・kind違い・id/key両方は400（rows）");
        Check(await C(WithRow(0, r => r["title"] = "")) == "title" && await C(WithRow(0, r => r["title"] = "   ")) == "title" && await C(WithRow(0, r => r["title"] = new string('あ', 201))) == "title" && await C(WithRow(0, r => r["title"] = "a\nb")) == "title" &&
              await C(WithRow(0, r => r["title"] = "a\u0000b")) == "title" && await C(WithRow(0, r => r["title"] = 5)) == "title" && await C(WithRow(1, r => r["title"] = "")) == "title", "曲名・進行名の空・201字・制御文字・型違いは400（title）");
        Check(await C(WithRow(0, r => r["artist"] = new string('a', 201))) == "artist" && await C(WithRow(0, r => r["artist"] = "a\tb")) == "artist", "アーティストの201字・制御文字は400（artist）");
        Check((await m.Send(HttpMethod.Post, Path(E1), System.Text.Json.JsonSerializer.Serialize(WithRow(0, r => r["title"] = "X")).Replace("\"X\"", "\"\\ud800\""))).Code == 400, "孤立サロゲートは400");
        Check(await C(WithRow(0, r => r["performanceSeconds"] = 0)) == "performance" && await C(WithRow(0, r => r["performanceSeconds"] = 86401)) == "performance" && await C(WithRow(0, r => r["performanceSeconds"] = 1.5)) == "performance" && await C(WithRow(0, r => r["performanceSeconds"] = "5")) == "performance" &&
              await C(WithRow(0, r => r["prepSeconds"] = -1)) == "prep" && await C(WithRow(0, r => r["prepSeconds"] = 86401)) == "prep" && await C(WithRow(0, r => r["prepSeconds"] = "5")) == "prep" &&
              await C(WithRow(1, r => r["durationSeconds"] = -1)) == "duration" && await C(WithRow(1, r => r["durationSeconds"] = 86401)) == "duration" && await C(WithRow(0, r => r["icon"] = "🎸")) == "icon", "秒・アイコンの範囲外・型違いは400（performance／prep／duration／icon）");
        Check(await C(WithRow(0, r => r["id"] = "missing-row")) == "rows" && await C(WithRow(0, r => r["id"] = E2 + ":p1")) == "rows" && await C(WithRow(0, r => r["id"] = "opening")) == "rows", "不明な行ID・他イベントの行ID・開場行は400（rows）");
        Check(await C(Req(v0, set0, rows0.Skip(1))) == "rows" && await C(Req(v0, set0, rows0, [P1(E1)])) == "rows" && await C(Req(v0, set0, rows0.Take(1), [P2(E1)])) == "rows" && await C(Req(v0, set0, rows0, ["missing-row"])) == "deleted" &&
              await C(Req(v0, set0, rows0.Skip(1), [E2 + ":p1"])) == "deleted", "全件一覧の漏れ・削除との重複・不明／他イベントの削除IDは400（rows／deleted）");
        Check(await C(Req(v0, set0, [.. rows0, rows0[0]])) == "duplicate" && await C(Req(v0, set0, [.. rows0, Tr(null, "k", "a", 1), Tr(null, "k", "b", 1)])) == "duplicate" && await C(Req(v0, set0, rows0.Skip(1), [P1(E1), P1(E1)])) == "duplicate", "行ID・keyの重複・deletedの重複は400（duplicate）");
        var kindChange = await m.Post(Path(E1), Req(v0, set0, Edit(rows0, 1, r => { r.Remove("durationSeconds"); r["kind"] = "Song"; r["artist"] = ""; r["performanceSeconds"] = 5; r["prepSeconds"] = null; r["icon"] = null; r["parts"] = new[] { D(E1, "d1") }; r["title"] = "種類変更"; })));
        Check(kindChange.Code == 400 && Code(kindChange) == "rows", "既存行の種類（曲／進行）の変更は400（rows）");
        Check(await C(Req(v0, set0, [.. rows0, Tr(null, "bad key", "a", 1)])) == "rows", "keyの形式違い（空白を含む）は400");
        // 境界値は受け付ける（曲名200字・アーティスト200字／空・演奏時間1と86400・準備0と86400・進行0と86400）。
        var edges = await m.Post(Path(E1), Req(v0, set0, [.. rows0, Song(null, "e1", new string('あ', 200), new string('a', 200), 1, 0, null, D(E1, "d1")), Song(null, "e2", "最大", "", 86400, 86400, null, D(E1, "d2")), Tr(null, "e3", new string('進', 200), 0), Tr(null, "e4", "最大の進行", 86400)]));
        Check(edges.Code == 200, "境界値（曲名・アーティスト200字／演奏1・86400秒／準備0・86400秒／進行0・86400秒）は受け付ける " + edges.Body);
        if (edges.Code == 200)
        {
            var back = Rows(edges.Json());
            var undo = await m.Post(Path(E1), Req(Ver(edges.Json()), set0, back.Take(3), back.Skip(3).Select(x => ((Dictionary<string, object?>)x)["id"]!.ToString()!)));
            Check(undo.Code == 200, "（後始末）境界値の行を削除");
        }
        var artistEmpty = await m.Post(Path(E1), Req(Ver(await Ed(m, E1)), SetOf(await Ed(m, E1)), Edit(Rows(await Ed(m, E1)), 0, r => r["artist"] = "")));
        Check(artistEmpty.Code == 200 && artistEmpty.Json().GetProperty("rows")[0].GetProperty("artist").GetString() == "", "アーティストは空でもよい（既存の列制約）");
        await m.Post(Path(E1), Req(Ver(artistEmpty.Json()), SetOf(artistEmpty.Json()), Edit(Rows(artistEmpty.Json()), 0, r => r["artist"] = "合成の歌手1")));
        Check(await Other(h, E1) == oth0, "検査の間も概要・フェーズ・定義は不変");

        // ---- 反映後の連鎖計算ができない場合は400（timetable）：日時の範囲を超える -------------------------------------------
        await SeedEvent(h, E6, "9999-12-31T23:00:00Z", null, null, manager);
        var ed6 = await Ed(m, E6);
        var cOver = await Counts(h); var ttOver = await Tt(h, E6);
        var overflow = await m.Post(Path(E6), Req(Ver(ed6), SetOf(ed6), [.. Rows(ed6), Tr(null, "big", "巨大", 86400)]));
        Check(overflow.Code == 400 && Code(overflow) == "timetable" && Diff(cOver, await Counts(h)) == "" && ttOver == await Tt(h, E6), "保存済みは計算できても、反映後に計算可能な範囲を超えれば400（timetable）で何も書かない");

        // ---- 開場行（読取専用の先頭行）・開場後の連鎖 ----------------------------------------------------------------------
        await SeedEvent(h, E4, "2031-01-02T23:50:00Z", "2031-01-02T23:00:00Z", null, manager);
        var ed4 = await Ed(m, E4);
        var open = ed4.GetProperty("timetable")[0];
        Check(open.GetProperty("kind").GetString() == "Opening" && open.GetProperty("id").GetString() == "opening" && At(open, "start") == T("2031-01-02T23:00:00Z") && At(open, "end") == T("2031-01-02T23:50:00Z") && ed4.GetProperty("rows").EnumerateArray().All(r => r.GetProperty("kind").GetString() != "Opening") && ed4.GetProperty("opensAt").GetString() == T("2031-01-02T23:00:00Z").ToString("O"), "開場行は開場から開始までの読取専用の先頭行で、編集用の行には含まない");
        // 日付跨ぎ：曲1の準備600秒→開始 2031-01-03T00:00:00Z。
        Check(At(Tl(ed4, P1(E4)), "start") == T("2031-01-03T00:00:00Z") && At(Tl(ed4, P1(E4)), "end") == T("2031-01-03T00:04:30Z") && At(Tl(ed4, P2(E4)), "end") == T("2031-01-03T00:09:20Z"), "日付を跨いでも連鎖する（秒を失わない）");
        var cOpen = await Counts(h);
        var e4Echo = await m.Post(Path(E4), Echo(ed4));
        Check(e4Echo.Code == 200 && Diff(cOpen, await Counts(h)) == "" && await h.Db(async d => !await d.TimeParts.AnyAsync(x => x.EventId == E4 && x.Id == "opening")), "開場行を保存しない（何も書かない）");
        var e4Detail = await m.Get($"/api/ui/events/{E4}");
        Check(e4Detail.Code == 200 && e4Detail.Json().GetProperty("timetable").GetProperty("rows").EnumerateArray().Zip(ed4.GetProperty("timetable").EnumerateArray()).All(x => At(x.First, "start") == At(x.Second, "start") && At(x.First, "end") == At(x.Second, "end")), "開場つきでも詳細読取と全行一致");

        // ---- 保存済みの状態が計算できない場合は422 ----------------------------------------------------------------------
        await SeedEvent(h, E3, StoredStart, null, null, manager);
        await h.Db(async d => { var s = await d.Songs.SingleAsync(x => x.Id == D(E3, "s1")); s.DeletedAt = "2026-03-01T00:00:00.000Z"; await d.SaveChangesAsync(); }); // 曲が削除済みなのに時間枠が生きている（参照不整合）
        var cBroken = await Counts(h); var ttBroken = await Tt(h, E3);
        Check((await m.Get(EditorPath(E3))).Code == 422 && (await m.Post(Path(E3), Req(Zero, Set(), []))).Code == 422, "保存済みで計算できない（曲と時間枠の不整合）イベントは保存・読取とも422");
        Check(Diff(cBroken, await Counts(h)) == "" && ttBroken == await Tt(h, E3), "422では何も書かない");
        // 終了予定が開始より前の保存済み（詳細読取が422になる状態）も422。
        await SeedEvent(h, E5, StoredStart, null, null, manager);
        await h.Db(async d => { var e = await d.SessionEvents.SingleAsync(x => x.Id == E5); e.PlannedEndAt = "2031-01-01T00:00:00.000Z"; await d.SaveChangesAsync(); });
        Check((await m.Get(EditorPath(E5))).Code == 422 && (await m.Post(Path(E5), Req(Zero, Set(), []))).Code == 422, "終了予定が開始より前の保存済み状態は422");

        // ---- 行数の上限（合計300） ---------------------------------------------------------------------------------------
        await h.Db(async d => { d.SongParts.RemoveRange(d.SongParts.Where(x => x.EventId == E5)); d.TimeParts.RemoveRange(d.TimeParts.Where(x => x.EventId == E5)); await d.SaveChangesAsync(); d.Songs.RemoveRange(d.Songs.Where(x => x.EventId == E5)); await d.SaveChangesAsync(); var e = await d.SessionEvents.SingleAsync(x => x.Id == E5); e.PlannedEndAt = null; await d.SaveChangesAsync(); });
        var ed5 = await Ed(m, E5);
        var many = await m.Post(Path(E5), Req(Ver(ed5), SetOf(ed5), Enumerable.Range(0, 300).Select(i => i % 3 == 0 ? (object)Tr(null, "k" + i, "進行" + i, 1) : Song(null, "k" + i, "曲" + i, "", 1, 0, null, E5 + ":d1"))));
        Check(many.Code == 200 && many.Json().GetProperty("rows").GetArrayLength() == 300, "合計300行までは保存できる " + many.Code);
        var tooMany = await m.Post(Path(E5), Req(Ver(many.Json()), SetOf(many.Json()), [.. Rows(many.Json()), Tr(null, "x", "301行目", 1)]));
        Check(tooMany.Code == 400 && Code(tooMany) == "rows" && await h.Db(async d => await d.TimeParts.CountAsync(x => x.EventId == E5 && x.DeletedAt == null) == 300), "301行は400（rows）で何も書かない");
        Check(many.Json().GetProperty("timetable").GetArrayLength() == 300 && many.Json().GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetString()).Distinct().Count() == 300, "300行の連鎖計算・IDは全て別");
        // 全行を削除（論理）してもよい。
        var wipe = await m.Post(Path(E5), Req(Ver(many.Json()), SetOf(many.Json()), [], Rows(many.Json()).Select(x => ((Dictionary<string, object?>)x)["id"]!.ToString()!)));
        Check(wipe.Code == 200 && wipe.Json().GetProperty("rows").GetArrayLength() == 0 && await h.Db(async d => await d.TimeParts.CountAsync(x => x.EventId == E5) == 300), "全行を削除しても論理削除（300行は残る）");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method ---------------------------------------------------
        ed = await Ed(m, E1); var cb2 = await Counts(h); var tb = await Tt(h, E1);
        string Json() => JsonSerializer.Serialize(Req(Ver(ed), Set(prep: 1), Rows(ed)));
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await m.Send(HttpMethod.Post, Path(E1) + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check((await m.Send(HttpMethod.Post, Path(E1), new string('x', EventTimetableEditEndpoints.BodyLimit + 1))).Code == 413, "本文上限（256KB）超は413");
        Check((await m.Send(HttpMethod.Get, Path(E1), sendOrigin: false, csrfHeader: false)).Code == 405 && (await m.Send(HttpMethod.Put, Path(E1), Json())).Code == 405, "POST以外は405");
        Check(Diff(cb2, await Counts(h)) == "" && tb == await Tt(h, E1), "境界で拒否された要求は何も書かない");
        Check((await m.Http.PostAsync(Path(E1), null)).Headers.CacheControl?.NoStore == true, "保存応答はno-store（拒否応答も）");

        // ---- ログ・応答・監査に入力値を出さない／最後まで不変の確認 ---------------------------------------------------------------
        ed = await Ed(m, E1);
        var sentinelOk = await m.Post(Path(E1), Req(Ver(ed), SetOf(ed), [.. Rows(ed), Song(null, "sn", Sentinel, Sentinel + "-a", 123, 4, null, D(E1, "d1"))]));
        Check(sentinelOk.Code == 200, "（前提）成功");
        foreach (var needle in new[] { Sentinel, "冪等の確認", "版の確認" }) Check(!h.Logs.Text.Contains(needle), "ログへ入力値を出さない");
        Check(!await h.Db(d => d.Audits.AnyAsync(x => x.Id.Contains(Sentinel) || x.EntityId.Contains(Sentinel) || x.Action.Contains(Sentinel) || x.ActorId.Contains(Sentinel))), "監査へ入力値を書かない");
        var allDetails = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evt:") && x.Detail != null).Select(x => x.Detail!).ToListAsync());
        Check(allDetails.Count > 0 && allDetails.All(x => !x.Contains(Sentinel) && !x.Contains("改題") && !x.Contains("新しい") && !x.Contains("冪等") && !x.Contains("合成") && !x.Contains('@') && x.Length <= 1000), "Detail（N04）へ曲名・進行名・アーティスト・メールを書かない");
        var auditApi = await m.Get($"/api/ui/events/{E1}/audit");
        var apiDetails = auditApi.Json().GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("detail").GetString()).Where(x => x is not null).ToList();
        Check(auditApi.Code == 200 && apiDetails.Any(x => x == "並べ替え") && apiDetails.Any(x => x!.StartsWith("曲 追加", StringComparison.Ordinal)) && apiDetails.All(x => !x!.Contains(Sentinel)), "GET /audit は detail に件数・種別の要約を返す（detail に曲名は出ない。曲名は現在の名称としてエンティティ欄だけに出る）");
        Check(await h.Db(d => d.Audits.Where(x => x.Id.StartsWith("evt:")).AllAsync(x => x.Action == "TimetableSettingsUpdated" || x.Action == "TimePartAdded" || x.Action == "TimePartEdited" || x.Action == "TimePartMoved" || x.Action == "TimePartDeleted" || x.Action == "SongPartsChanged")), "タイムテーブル保存の監査はこの6種のActionだけ");
        Check(await h.Db(async d => await d.EventAdmins.CountAsync(x => x.EventId == E1) == 1 && await d.EventHeaderImages.CountAsync(x => x.EventId == E1) == 0), "担当管理者・ヘッダー画像は増減しない");
        Check(await h.Db(async d => (await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1)).RowVersion == 7), "最後までタイムテーブル保存は概要の行版を進めない");
        var finalDetail = await m.Get($"/api/ui/events/{E1}");
        Check(finalDetail.Code == 200 && (await g.Get($"/api/ui/events/{E1}")).Code == 404, "保存後も既存の詳細読取は422にならない（非公開は一般利用者に見えない）");
        Check(await h.Db(async d => await d.SongParts.CountAsync(x => x.AssignedUserId != null && x.EventId == E1) == 1), "登録者の割当は保存で変わらない");
        Check(await h.Db(async d => await d.Audits.AnyAsync(x => x.Id.StartsWith("evt:") && x.Id.Length > 120) == false), "Audits.Idは長くならない");
        h.Clock.Now = baseNow;
    }

    public static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.TimetableSaveUserPermitLimit = 3))
        {
            var mgr = await limited.SeedUser("tt-limit"); await SeedEvent(limited, "lim-e", StoredStart, null, null, mgr);
            var (c, _) = await limited.Login(mgr);
            var ed = await Ed(c, "lim-e");
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Path("lim-e"), Echo(ed))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の保存の流量制限（4回目から429）");
            Check((await c.Get(EditorPath("lim-e"))).Code == 200, "保存の制限は編集用読取を巻き込まない");
        }
        await using (var limited = await Harness.StartAsync(productReadLimit: true))
        {
            var mgr = await limited.SeedUser("tt-readlimit"); await SeedEvent(limited, "lim-e", StoredStart, null, null, mgr);
            var (c, _) = await limited.Login(mgr);
            var codes = new List<int>();
            for (var i = 0; i < 183; i++) codes.Add((await c.Get(EditorPath("lim-e"))).Code);
            Check(codes.Take(180).All(x => x == 200) && codes.Skip(180).All(x => x == 429), "編集用読取は製品の読取用の流量制限（固定窓180/分。181回目から429）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 2))
        {
            var mgr = await limited.SeedUser("tt-iplimit"); await SeedEvent(limited, "lim-e", StoredStart, null, null, mgr);
            var (c, _) = await limited.Login(mgr);
            var ed = await Ed(c, "lim-e");
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Path("lim-e"), Echo(ed))).Code);
            Check(codes.Take(2).All(x => x == 200) && codes.Skip(2).All(x => x == 429), "IP別の保存の流量制限（3回目から429）");
        }
    }
}
