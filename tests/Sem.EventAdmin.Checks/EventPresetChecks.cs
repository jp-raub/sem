using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>全体管理者によるイベントプリセット（フェーズ・タイムテーブル・設問。GET /api/ui/event-presets・POST /api/ui/event-presets/{区画}）の検査。実HTTP経路・合成DB。</summary>
static class EventPresetChecks
{
    const string Base = "/api/ui/event-presets", Create = "/api/ui/events", Editor = "/api/ui/event-creation/editor";

    static Dictionary<string, object?> Phase(string name, int picks) => new() { ["name"] = name, ["maxPicks"] = picks };
    static Dictionary<string, object?> Question(string text, string type = "YesNo", bool required = false, bool pub = false, bool publicText = false) =>
        new() { ["text"] = text, ["type"] = type, ["required"] = required, ["public"] = pub, ["publicText"] = publicText };
    static Dictionary<string, object?> Timetable(int prep = 600, bool round = true, string clock = "seconds", string duration = "units", string icon = "🎵") =>
        new() { ["defaultPrepSeconds"] = prep, ["roundStarts"] = round, ["clockFormat"] = clock, ["durationFormat"] = duration, ["songIcon"] = icon };
    static Dictionary<string, object?> Req(string field, object payload, long version, string? op = null) =>
        new() { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["version"] = version, [field] = payload };
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static long Version(Resp r, string section) => r.Json().GetProperty(section).GetProperty("version").GetInt64();

    static async Task<string> NewEvent(Client a, string title)
    {
        var editor = (await a.Get(Editor)).Json();
        var r = await a.Post(Create, new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = title, ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = editor.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        Check(r.Code == 200, "（前提）イベント作成 " + title);
        return r.Json().GetProperty("id").GetString()!;
    }

    public static async Task RunAsync(Harness h)
    {
        var admin = await h.SeedUser("ep-admin", admin: true);
        var general = await h.SeedUser("ep-general");
        var anon = h.NewClient();
        var (a, _) = await h.Login(admin);
        var (g, _) = await h.Login(general);

        // ---- 認証・権限（入力検査より先）
        Check((await anon.Get(Base)).Code == 401 && (await anon.Post(Base + "/phases", Req("items", new object[0], 0))).Code == 401, "未認証の読取・保存は401");
        Check((await g.Get(Base)).Code == 403, "一般利用者の読取は403");
        Check((await g.Post(Base + "/phases", Req("items", new object[0], 0))).Code == 403 && (await g.Send(HttpMethod.Post, Base + "/questions", "{}")).Code == 403, "一般利用者は保存も403（入力検査の結果を返さない）");
        Check((await a.Post(Base + "/unknown", Req("items", new object[0], 0))).Code == 404, "未知の区画は404");

        // ---- 初期（行なし＝版0・既定）
        var first = await a.Get(Base);
        Check(first.Code == 200 && Version(first, "phases") == 0 && Version(first, "timetable") == 0 && Version(first, "questions") == 0, "初期は3区画とも版0");
        var tt0 = first.Json().GetProperty("timetable").GetProperty("settings");
        Check(tt0.GetProperty("defaultPrepSeconds").GetInt32() == 600 && tt0.GetProperty("roundStarts").GetBoolean() && tt0.GetProperty("clockFormat").GetString() == "seconds"
            && tt0.GetProperty("durationFormat").GetString() == "units" && tt0.GetProperty("songIcon").GetString() == "🎵", "初期のタイムテーブルは組込みの既定");
        Check(first.Json().GetProperty("phases").GetProperty("items").GetArrayLength() == 0 && first.Json().GetProperty("questions").GetProperty("items").GetArrayLength() == 0, "初期のフェーズ・設問は0件");

        // ---- 既定どおりの保存は変更なし（版も監査も動かさない）
        var auditsBefore = await h.Db(d => d.Audits.CountAsync(x => x.Action == "EventPresetUpdated"));
        var noop = await a.Post(Base + "/timetable", Req("settings", Timetable(), 0));
        Check(noop.Code == 200 && Version(noop, "timetable") == 0 && await h.Db(d => d.Audits.CountAsync(x => x.Action == "EventPresetUpdated")) == auditsBefore, "既定と同じ内容の保存は版0のまま・監査なし");
        Check((await a.Post(Base + "/phases", Req("items", new object[0], 0))).Code == 200 && await h.Db(d => d.EventPresetSections.CountAsync()) == 0, "0件の保存も行を作らない");

        // ---- 検証（400。固定コードだけ）
        string Bad(string section, string field, object payload, long v = 0) => Code(a.Post(Base + "/" + section, Req(field, payload, v)).Result);
        Check(Bad("phases", "items", new object[] { Phase("", 1) }) == "name" && Bad("phases", "items", new object[] { Phase(new string('あ', 101), 1) }) == "name", "フェーズ名は1〜100字");
        Check(Bad("phases", "items", new object[] { Phase("a\nb", 1) }) == "name", "フェーズ名の制御文字は拒否");
        Check(Bad("phases", "items", new object[] { Phase("受付", 1000) }) == "maxPicks" && Bad("phases", "items", new object[] { Phase("受付", -2) }) == "maxPicks", "参加枠は-1または0〜999");
        Check(Bad("phases", "items", new object[] { Phase("受付", 1), Phase("受付", 2) }) == "duplicate", "フェーズ名の重複は拒否");
        Check(Bad("phases", "items", Enumerable.Range(0, 51).Select(i => (object)Phase("P" + i, 1)).ToArray()) == "count", "フェーズは50件まで");
        Check(Bad("questions", "items", new object[] { Question("") }) == "text" && Bad("questions", "items", new object[] { Question(new string('あ', 201)) }) == "text", "設問文は1〜200字");
        Check(Bad("questions", "items", new object[] { Question("参加しますか", "Choice") }) == "type", "設問の種類はYesNo・Text");
        Check(Bad("questions", "items", new object[] { Question("参加", "YesNo", pub: true, publicText: true) }) == "publicText" && Bad("questions", "items", new object[] { Question("参加", "YesNo", pub: false, publicText: true) }) == "publicText", "本文公開は種類Textのときだけ（集計の公開とは別。QRQ15）");
        Check(Bad("timetable", "settings", Timetable(prep: -1)) == "defaultPrepSeconds" && Bad("timetable", "settings", Timetable(prep: 86401)) == "defaultPrepSeconds", "準備秒は0〜86400");
        Check(Bad("timetable", "settings", Timetable(clock: "hours")) == "clockFormat" && Bad("timetable", "settings", Timetable(duration: "x")) == "durationFormat" && Bad("timetable", "settings", Timetable(icon: "🔥")) == "songIcon", "時計・所要時間の形式・アイコンは許可された値だけ");
        Check(Code(await a.Post(Base + "/phases", new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["version"] = 0, ["items"] = new object[0], ["extra"] = 1 })) == "body", "余分な項目は拒否");
        Check(Code(await a.Post(Base + "/phases", Req("items", new object[0], 0, "not-a-guid"))) == "operationId", "operationIdはGUID");
        Check(await h.Db(d => d.EventPresetSections.CountAsync()) == 0, "拒否された要求では何も書かない");

        // ---- 保存と版
        var existing = await NewEvent(a, "既存イベント（プリセット設定前）");
        var phases = new object[] { Phase("参加受付", 2), Phase("追加募集", -1) };
        var op = Guid.NewGuid().ToString();
        var s1 = await a.Post(Base + "/phases", Req("items", phases, 0, op));
        Check(s1.Code == 200 && Version(s1, "phases") == 1 && s1.Json().GetProperty("phases").GetProperty("items").GetArrayLength() == 2, "フェーズの保存は版1");
        Check(Version(s1, "timetable") == 0 && Version(s1, "questions") == 0, "ほかの区画の版は動かない");
        var again = await a.Post(Base + "/phases", Req("items", phases, 0, op));
        Check(again.Code == 200 && Version(again, "phases") == 1 && await h.Db(d => d.Audits.CountAsync(x => x.Action == "EventPresetUpdated")) == auditsBefore + 1, "同じoperationIdの再送は冪等（版・監査とも増えない）");
        Check((await a.Post(Base + "/phases", Req("items", new object[] { Phase("別の内容", 1) }, 0, op))).Code == 409, "同じoperationIdで内容が違えば409");
        var stale = await a.Post(Base + "/phases", Req("items", new object[] { Phase("別の内容", 1) }, 0));
        Check(stale.Code == 409 && Code(stale) == "presetVersion" && stale.Json().GetProperty("currentVersion").GetInt64() == 1, "古い版での保存は409（現在の版つき）");
        var s2 = await a.Post(Base + "/phases", Req("items", new object[] { Phase("追加募集", -1), Phase("参加受付", 2) }, 1));
        Check(s2.Code == 200 && Version(s2, "phases") == 2 && s2.Json().GetProperty("phases").GetProperty("items")[0].GetProperty("name").GetString() == "追加募集", "並べ替えも保存でき、版+1");

        var q = await a.Post(Base + "/questions", Req("items", new object[] { Question("参加しますか", required: true, pub: true), Question("備考", "Text", pub: true, publicText: true) }, 0));
        Check(q.Code == 200 && Version(q, "questions") == 1, "設問の保存は版1");
        var t = await a.Post(Base + "/timetable", Req("settings", Timetable(300, false, "minutes", "colon", "🎤"), 0));
        Check(t.Code == 200 && Version(t, "timetable") == 1 && t.Json().GetProperty("timetable").GetProperty("settings").GetProperty("songIcon").GetString() == "🎤", "タイムテーブルの保存は版1");

        // ---- 監査（区画と件数だけ。名称・設問文は書かない）
        var audits = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == "EventPresetUpdated").ToListAsync());
        Check(audits.Count == auditsBefore + 4 && audits.All(x => x.ActorId == admin.Id && x.EntityId.StartsWith("event-preset:") && x.Id.StartsWith("evp:")), "監査は保存ごとに1行（操作者・区画つき）");
        Check(audits.All(x => x.Detail is not null && !x.Detail.Contains("参加受付") && !x.Detail.Contains("参加しますか") && !x.Detail.Contains("備考")), "監査の要約に名称・設問文を書かない");
        Check((await h.Db(d => d.Audits.AsNoTracking().Where(x => x.EntityId == "event-preset:phase").Select(x => x.Detail).FirstAsync()))!.Contains("フェーズ2件"), "監査の要約は件数");
        Check(audits.All(x => AuditState.Parse(x.AfterState)?.Any(k => k.Key == "区画") == true && AuditState.Parse(x.BeforeState)?.Any(k => k.Key == "区画") == true), "イベントプリセットの監査に操作前後の状態データが残る");

        // ---- 作成済みのイベントは変わらない
        await h.Db(async d =>
        {
            Check(await d.Phases.CountAsync(p => p.EventId == existing) == 2 && await d.EventQuestions.CountAsync(x => x.EventId == existing) == 0, "プリセット保存後も既存イベントのフェーズ・設問は変わらない");
            var e = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == existing);
            Check(e is { DefaultPrepSeconds: 600, RoundStarts: true, ClockFormat: "seconds", DurationFormat: "units", SongIcon: "🎵" }, "既存イベントのタイムテーブル設定は変わらない");
        });

        // ---- 新規作成でコピーされる
        var fresh = await NewEvent(a, "プリセット後のイベント");
        await h.Db(async d =>
        {
            var e = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == fresh);
            Check(e is { DefaultPrepSeconds: 300, RoundStarts: false, ClockFormat: "minutes", DurationFormat: "colon", SongIcon: "🎤", PhaseKind: "Hidden" }, "タイムテーブル設定がコピーされ、有効なフェーズは非表示のまま");
            var ph = (await d.Phases.AsNoTracking().Where(p => p.EventId == fresh).ToListAsync()).OrderBy(p => p.SortOrder).ToList();
            Check(ph.Count == 4 && ph[0].Kind == "Hidden" && ph[0].IsActive && ph[1].Kind == "View" && !ph[1].IsActive, "既定の2フェーズは先頭のまま");
            Check(ph[2] is { Kind: "Custom", Name: "追加募集", MaxPicks: -1, IsActive: false } && ph[3] is { Kind: "Custom", Name: "参加受付", MaxPicks: 2, IsActive: false } && ph.Count(p => p.IsActive) == 1, "プリセットのフェーズが並び順どおりカスタムとして足される（有効は非表示の1つだけ）");
            var qs = (await d.EventQuestions.AsNoTracking().Where(x => x.EventId == fresh).ToListAsync()).OrderBy(x => x.SortOrder).ToList();
            Check(qs.Count == 2 && qs[0] is { Text: "参加しますか", Type: "YesNo", Required: true, Disabled: false, Public: true, PublicText: false } && qs[1] is { Text: "備考", Type: "Text", Public: true, PublicText: true, Disabled: false }, "プリセットの設問がコピーされる（使用中）");
            Check(qs.All(x => x.DeletedAt is null) && qs.Select(x => x.Id).Distinct().Count() == 2, "設問IDはイベントごとに新規");
        });
        // 作成後にプリセットを変えても、作成済みのイベントは変わらない
        await a.Post(Base + "/questions", Req("items", new object[] { Question("変更後") }, 1));
        Check(await h.Db(d => d.EventQuestions.CountAsync(x => x.EventId == fresh && x.Text == "参加しますか")) == 1 && await h.Db(d => d.EventQuestions.CountAsync(x => x.EventId == fresh)) == 2, "作成後のプリセット変更は作成済みイベントへ波及しない");
    }
}
