using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using static Checks;
using static RecordSeeds;
using static Seeds;

/// <summary>
/// 当初計画の保護（WP20 PR⑤）の検査。進行状態の行（記録・見積・承認の最初の書込みで作られる）が存在する後は、
/// タイムテーブル保存と、概要保存のうち開始日時・開場日時を変える保存を 409 progressStarted で拒否する（他の項目の概要保存は従来どおり）。
/// 判定は版の照合より先・冪等の再送の照合より後で、固定の日本語文言だけを返す。記録との同時実行はBEGIN IMMEDIATEで直列化される。
/// </summary>
static class ProtectChecks
{
    const string Sentinel = "SENTINEL-PROTECT-77e1";
    const string T0 = "2026-10-26T00:00:00.000Z";
    const string Later = "2026-10-26T11:00:00.000Z";
    static string TPath(string e) => $"/api/ui/events/{e}/timetable";
    static string OPath(string e) => $"/api/ui/events/{e}/overview";

    static async Task<JsonElement> Editor(Client c, string e)
    {
        var r = await c.Get(TPath(e) + "/editor");
        if (r.Code != 200) throw new Exception("検査失敗: タイムテーブルの編集用読取 " + r.Code);
        return r.Json();
    }

    /// <summary>編集用読取をそのまま保存の形へ戻す。mcSeconds を指定すると転換（MC）の時間だけを変える。</summary>
    static Dictionary<string, object?> TtBody(JsonElement ed, string? op = null, int? mcSeconds = null, string? version = null)
    {
        var s = ed.GetProperty("settings");
        var rows = ed.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("kind").GetString() == "Song"
            ? new Dictionary<string, object?>
            {
                ["id"] = r.GetProperty("id").GetString(), ["kind"] = "Song", ["title"] = r.GetProperty("title").GetString(), ["artist"] = r.GetProperty("artist").GetString(),
                ["performanceSeconds"] = r.GetProperty("performanceSeconds").GetInt32(),
                ["prepSeconds"] = r.GetProperty("prepSeconds").ValueKind == JsonValueKind.Null ? null : r.GetProperty("prepSeconds").GetInt32(),
                ["icon"] = r.GetProperty("icon").GetString(),
                ["parts"] = r.GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("definitionId").GetString()!).Distinct().ToArray()
            }
            : new Dictionary<string, object?>
            {
                ["id"] = r.GetProperty("id").GetString(), ["kind"] = "Transition", ["title"] = r.GetProperty("title").GetString(),
                ["durationSeconds"] = mcSeconds ?? r.GetProperty("durationSeconds").GetInt32()
            }).ToList<object>();
        return new()
        {
            ["operationId"] = op ?? Op(), ["expectedVersion"] = version ?? ed.GetProperty("timetableVersion").GetString(),
            ["settings"] = new Dictionary<string, object?>
            {
                ["plannedEndAt"] = s.GetProperty("plannedEndAt").GetString(), ["defaultPrepSeconds"] = s.GetProperty("defaultPrepSeconds").GetInt32(), ["clockFormat"] = s.GetProperty("clockFormat").GetString(),
                ["durationFormat"] = s.GetProperty("durationFormat").GetString(), ["roundStarts"] = s.GetProperty("roundStarts").GetBoolean(), ["songIcon"] = s.GetProperty("songIcon").GetString()
            },
            ["rows"] = rows, ["deleted"] = Array.Empty<string>()
        };
    }

    /// <summary>DBの現在の概要を保存の形へ戻す。opens が "keep" なら開場は変えない（null は解除）。</summary>
    static async Task<Dictionary<string, object?>> OvBody(Harness h, string e, string? title = null, string? scheduled = null, string? opens = "keep", long? version = null) => await h.Db(async d =>
    {
        var x = await d.SessionEvents.AsNoTracking().SingleAsync(v => v.Id == e);
        return new Dictionary<string, object?>
        {
            ["expectedVersion"] = version ?? x.RowVersion, ["expectedThemeVersion"] = 0, ["title"] = title ?? x.Title, ["scheduledDate"] = scheduled ?? x.ScheduledDate,
            ["opensAt"] = opens == "keep" ? x.OpensAt : opens, ["location"] = x.Location, ["locationUrl"] = x.LocationUrl, ["icon"] = x.Icon, ["capacity"] = x.Capacity,
            ["descriptionFormat"] = x.DescriptionFormat, ["description"] = x.Description, ["announcementMessage"] = x.AnnouncementMessage, ["themeId"] = null, ["mode"] = null, ["selfReleaseAllowed"] = x.SelfReleaseAllowed, ["waitlistEnabled"] = x.WaitlistEnabled, ["waitlistDeadline"] = null
        };
    });

    /// <summary>タイムテーブル（行・曲・パート）とイベント本体の指紋。</summary>
    static async Task<string> Fp(Harness h, string e) => await h.Db(async d => JsonSerializer.Serialize(new object[]
    {
        await d.TimeParts.AsNoTracking().Where(x => x.EventId == e).OrderBy(x => x.Id).ToListAsync(), await d.Songs.AsNoTracking().Where(x => x.EventId == e).OrderBy(x => x.Id).ToListAsync(),
        await d.SongParts.AsNoTracking().Where(x => x.EventId == e).OrderBy(x => x.Id).ToListAsync(), await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == e)
    }));
    static string Err(Resp r) => r.Json().GetProperty("error").GetString()!;
    static string? CodeOf(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString() : null;
    static bool Started(Resp r) => r.Code == 409 && CodeOf(r) == "progressStarted" && Err(r).Length > 0 &&
        (!r.Json().TryGetProperty("currentVersion", out var cv) || cv.ValueKind == JsonValueKind.Null) && !r.Json().TryGetProperty("currentThemeVersion", out _);

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var mgr = await h.SeedUser("pxm", "合成 担当管理者"); var adm = await h.SeedUser("pxa", "合成 全体管理者", admin: true);
        foreach (var id in new[] { "px-1", "px-2", "px-3", "px-4", "px-5", "px-6", "px-7", "px-8", "px-9", "px-10" }) await SeedEvent(h, id, admins: [mgr]);
        var m = await Who(h, mgr, T0); var a = await Who(h, adm, T0);

        // 1) 進行開始前は従来どおり保存できる（タイムテーブル・概要の開始／開場の変更）
        var ok = await m.Post(TPath("px-1"), TtBody(await Editor(m, "px-1"), mcSeconds: 150));
        Check(ok.Code == 200 && (await Editor(m, "px-1")).GetProperty("rows").EnumerateArray().Any(r => r.GetProperty("kind").GetString() == "Transition" && r.GetProperty("durationSeconds").GetInt32() == 150), "進行開始前のタイムテーブル保存は従来どおり200で反映される");
        var ov = await m.Post(OPath("px-1"), await OvBody(h, "px-1", scheduled: Later, opens: "2026-10-26T08:30:00.000Z"));
        Check(ov.Code == 200 && ov.Json().GetProperty("opensAt").GetString()!.StartsWith("2026-10-26T08:30:00"), "進行開始前の概要の開始・開場の変更は200");

        // 2) 進行開始（最初の記録＝当初計画の凍結）→ タイムテーブル保存は常に409 progressStarted
        Check((await Rec(m, "px-1", "opening", "Start", 0)).Code == 200, "（前提）最初の記録で進行状態ができる");
        var fp = await Fp(h, "px-1"); var state = await State(h);
        var ed = await Editor(m, "px-1");
        var rejected = await m.Post(TPath("px-1"), TtBody(ed, mcSeconds: 200));
        Check(Started(rejected), "進行開始後のタイムテーブル保存は409 progressStarted（固定文言・現在の版を返さない）");
        var same = await m.Post(TPath("px-1"), TtBody(ed)); // 内容が変わらない保存でも拒否
        var stale = await m.Post(TPath("px-1"), TtBody(ed, mcSeconds: 200, version: new string('0', 64))); // 版が古くても progressStarted が先
        var byAdmin = await a.Post(TPath("px-1"), TtBody(ed, mcSeconds: 210));
        Check(Started(same) && Started(stale) && Started(byAdmin), "内容が同じ保存・版が古い保存・全体管理者の保存も409 progressStarted（行数・内容・版によらない）");
        Check(Err(rejected) == Err(same) && Err(same) == Err(stale) && !rejected.Body.Contains("合成") && !rejected.Body.Contains("px-1"), "拒否の応答は固定の日本語文言だけで、内容・IDを含まない");
        Check(await Fp(h, "px-1") == fp && await State(h) == state, "拒否ではタイムテーブル・概要・進行・監査のどの行も変わらない");
        var added = TtBody(ed);
        added["rows"] = ((List<object>)added["rows"]!).Append(new Dictionary<string, object?> { ["key"] = "k1", ["kind"] = "Transition", ["title"] = Sentinel, ["durationSeconds"] = 30 }).ToList();
        var addRes = await m.Post(TPath("px-1"), added);
        Check(Started(addRes) && !addRes.Body.Contains(Sentinel) && await Fp(h, "px-1") == fp && await State(h) == state, "行を追加する保存も409 progressStarted（内容を漏らさず何も書かない）");

        // 3) 概要：開始・開場を変える保存は409、他の項目は開始後も保存できる
        var ovStart = await m.Post(OPath("px-1"), await OvBody(h, "px-1", scheduled: "2026-10-26T12:00:00.000Z"));
        var ovOpen = await m.Post(OPath("px-1"), await OvBody(h, "px-1", opens: "2026-10-26T08:00:00.000Z"));
        var ovOpenNull = await m.Post(OPath("px-1"), await OvBody(h, "px-1", opens: null));
        var ovStale = await m.Post(OPath("px-1"), await OvBody(h, "px-1", scheduled: "2026-10-26T12:00:00.000Z", version: 99));
        Check(new[] { ovStart, ovOpen, ovOpenNull, ovStale }.All(Started), "進行開始後の概要の開始・開場の変更（開場の解除・版が古い場合を含む）は409 progressStarted");
        Check(Err(ovStart) == Err(ovOpen) && !ovStart.Body.Contains("合成") && await State(h) == state && await Fp(h, "px-1") == fp, "概要の拒否も固定文言で、何も書かない");
        var ovTitle = await m.Post(OPath("px-1"), await OvBody(h, "px-1", title: "合成の進行 変更後の題名"));
        Check(ovTitle.Code == 200 && ovTitle.Json().GetProperty("title").GetString() == "合成の進行 変更後の題名", "進行開始後も、開始・開場を変えない概要の保存（題名）は200");
        var stale2 = await m.Post(OPath("px-1"), await OvBody(h, "px-1", title: "別の題名", version: 99));
        Check(stale2.Code == 409 && CodeOf(stale2) is null && stale2.Json().TryGetProperty("currentVersion", out _), "開始・開場を変えない保存の版違いは従来の409（currentVersion付き・progressStartedではない）");

        // 4) 冪等：進行開始前に成功した保存の再送は、開始後も元の結果を返し続ける。別内容は拒否
        var opT = Op();
        var bodyT = TtBody(await Editor(m, "px-2"), opT, mcSeconds: 160);
        var first = await m.Post(TPath("px-2"), bodyT);
        var bodyO = await OvBody(h, "px-2", scheduled: Later);
        var firstO = await m.Post(OPath("px-2"), bodyO);
        Check(first.Code == 200 && firstO.Code == 200, "（前提）px-2 は進行開始前に保存できる");
        Check((await Rec(m, "px-2", "opening", "Start", 0)).Code == 200, "（前提）px-2 の進行開始");
        var fp2 = await Fp(h, "px-2"); var st2 = await State(h);
        var replayT = await m.Post(TPath("px-2"), bodyT); var replayO = await m.Post(OPath("px-2"), bodyO);
        Check(replayT.Code == 200 && replayT.Json().GetProperty("timetableVersion").GetString() == first.Json().GetProperty("timetableVersion").GetString(), "進行開始後でも、同じ操作番号・同じ内容のタイムテーブル再送は元の結果（200）");
        Check(replayO.Code == 200 && replayO.Json().GetProperty("version").GetInt64() == firstO.Json().GetProperty("version").GetInt64(), "進行開始後でも、同じ内容の概要の再送（開始日時の変更を含む）は元の結果（200）");
        var diffT = await m.Post(TPath("px-2"), TtBody(await Editor(m, "px-2"), opT, mcSeconds: 170));
        Check(diffT.Code == 409 && CodeOf(diffT) == "operationId" && await Fp(h, "px-2") == fp2 && await State(h) == st2, "同じ操作番号で別内容は従来どおり409 operationId（何も書かない）");
        Check(Started(await m.Post(TPath("px-2"), TtBody(await Editor(m, "px-2"), mcSeconds: 170))), "新しい操作番号の保存は409 progressStarted");

        // 5) 見積・承認など記録以外の経路で進行状態ができた場合も同じ（状態の行の存在だけで判定する）。他のイベントには影響しない
        await Freeze(h, "px-3", mgr);
        Check(Started(await m.Post(TPath("px-3"), TtBody(await Editor(m, "px-3")))) && Started(await m.Post(OPath("px-3"), await OvBody(h, "px-3", scheduled: Later))), "進行状態の行があれば保存は409 progressStarted");
        Check((await m.Post(TPath("px-4"), TtBody(await Editor(m, "px-4"), mcSeconds: 130))).Code == 200 && (await m.Post(OPath("px-4"), await OvBody(h, "px-4", scheduled: Later))).Code == 200, "進行が始まっていない別のイベントの保存は影響を受けない");

        // 6) 並列：進行開始後の20並列は全て409でDBが変わらない
        var fp3 = await Fp(h, "px-1"); var st3 = await State(h); var ed3 = await Editor(m, "px-1");
        var ovBurst = await OvBody(h, "px-1", scheduled: "2026-10-26T13:00:00.000Z");
        var burst = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => i % 2 == 0 ? m.Post(TPath("px-1"), TtBody(ed3, mcSeconds: 100 + i)) : a.Post(OPath("px-1"), ovBurst)));
        Check(burst.All(Started) && await Fp(h, "px-1") == fp3 && await State(h) == st3, "進行開始後の20並列（タイムテーブル・概要）は全て409 progressStarted でDBは変わらない");

        // 7) 並列：記録と保存の同時実行は直列化され、凍結した当初計画は保存済みの内容と必ず一致する（凍結後に保存が割り込まない）
        var raced = 0; var saved = 0;
        foreach (var e in new[] { "px-5", "px-6", "px-7", "px-8", "px-9", "px-10" })
        {
            var overview = e is "px-9" or "px-10";
            var body = overview ? (object)await OvBody(h, e, scheduled: Later) : TtBody(await Editor(m, e), mcSeconds: 180);
            var rs = await Task.WhenAll(Rec(m, e, "opening", "Start", 0), (overview ? a : m).Post(overview ? OPath(e) : TPath(e), body));
            var frozen = await h.Db(async d => (await d.EventProgressStates.AsNoTracking().SingleAsync(x => x.EventId == e)).PlanJson);
            Check(rs[0].Code == 200 && (rs[1].Code == 200 || Started(rs[1])), $"記録と保存の同時実行（{e}）：記録は成功し、保存は成功か409 progressStarted のどちらか（500にならない）");
            Check(frozen == (await PlanOf(h, e)).Serialize(), $"記録と保存の同時実行（{e}）：凍結した当初計画は保存済みの内容と一致する");
            var after = overview ? await m.Post(OPath(e), await OvBody(h, e, scheduled: "2026-10-26T12:30:00.000Z")) : await m.Post(TPath(e), TtBody(await Editor(m, e), mcSeconds: 240));
            Check(Started(after), $"記録の後の保存は必ず409 progressStarted（{e}）");
            raced++; if (rs[1].Code == 200) saved++;
        }
        Console.WriteLine($"  当初計画の保護: 同時実行{raced}組（保存が先に成立 {saved}／拒否 {raced - saved}）");
        Check(!h.Logs.Text.Contains(Sentinel), "ログに内容（入力値）が出ない");
        Console.WriteLine($"  当初計画の保護: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
