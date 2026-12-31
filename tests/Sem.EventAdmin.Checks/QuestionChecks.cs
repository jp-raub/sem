#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>担当管理者（または全体管理者）によるイベント設問API（GET .../questions/editor・POST .../questions。WP13 PR①）の検査。実HTTP経路・合成DB・偽の時計。</summary>
static class QuestionChecks
{
    const string Sentinel = "SENTINEL-QUESTION-SAVE-5b1c", AnswerSentinel = "SENTINEL-ANSWER-VALUE-9f3a";
    static readonly string Zero = new('0', 64);

    static string Path(string id) => $"/api/ui/events/{id}/questions";
    static string EditorPath(string id) => $"/api/ui/events/{id}/questions/editor";
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";

    static async Task<Dictionary<string, long>> Counts(Harness h) => await h.Db(async d =>
    {
        var names = await d.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name").ToListAsync();
        var result = new Dictionary<string, long>();
        foreach (var n in names) result[n] = await d.Database.SqlQueryRaw<long>($"SELECT COUNT(*) AS Value FROM \"{n}\"").SingleAsync();
        return result;
    });
    static string Diff(Dictionary<string, long> a, Dictionary<string, long> b) =>
        string.Join(",", a.Keys.Where(k => k is not ("AspNetUsers" or "RevokedAuthSessions") && a[k] != b[k]).OrderBy(k => k).Select(k => $"{k}:{b[k] - a[k]:+0;-0}"));

    // 設問行すべて（削除済み含む）の指紋。
    static async Task<string> QFp(Harness h, string eventId) => await h.Db(async d =>
        JsonSerializer.Serialize((await d.EventQuestions.AsNoTracking().Where(q => q.EventId == eventId).ToListAsync()).OrderBy(q => q.Id, StringComparer.Ordinal)
            .Select(q => new object?[] { q.Id, q.Text, q.Type, q.Required, q.Disabled, q.Public, q.PublicText, q.SortOrder, q.DeletedAt })));
    // 回答の行すべて（値・更新日時を含む）の指紋。設問保存は一切書き換えてはならない。
    static async Task<string> AnsFp(Harness h) => await h.Db(async d =>
        JsonSerializer.Serialize((await d.EventQuestionAnswers.AsNoTracking().ToListAsync()).OrderBy(a => a.QuestionId, StringComparer.Ordinal).ThenBy(a => a.UserId, StringComparer.Ordinal)
            .Select(a => new object?[] { a.QuestionId, a.UserId, a.Value, a.UpdatedAt })));
    // 設問保存が触れてはならない行（概要・版・担当・フェーズ・配色）の指紋。
    static async Task<string> Other(Harness h, string id) => await h.Db(async d =>
    {
        var e = await d.SessionEvents.AsNoTracking().Include(x => x.Phases).SingleAsync(x => x.Id == id);
        return JsonSerializer.Serialize(new object?[]
        {
            e.Title, e.ScheduledDate, e.OpensAt, e.Location, e.LocationUrl, e.Icon, e.Capacity, e.DescriptionFormat, e.Description, e.AnnouncementMessage, e.RowVersion,
            e.ManualPhaseOverride, e.PhaseKind, e.HasEverRegistrationPhase, e.ImportHistoryKnown, e.CreatedAt, e.DefaultPrepSeconds, e.RoundStarts, e.PlannedEndAt,
            e.Phases.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => new object?[] { p.Id, p.Kind, p.Name, p.MaxPicks, p.ActivateAt, p.DeactivateAt, p.IsActive, p.SortOrder, p.DeletedAt }),
            await d.EventThemePreferences.AsNoTracking().Where(t => t.EventId == id).Select(t => new { t.ThemeId, t.Mode, t.RowVersion }).ToListAsync(),
            await d.EventAdmins.AsNoTracking().Where(a => a.EventId == id).OrderBy(a => a.UserId).Select(a => new { a.UserId, a.GrantedAt }).ToListAsync(),
        });
    });

    static async Task SeedEvent(Harness h, string id, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = "合成の設問 " + id, Location = "合成会場", Icon = "🎵", Description = "合成の概要本文", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
            ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
            Phases =
            [
                new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 },
                new EventPhase { Id = id + ":view", EventId = id, Kind = "View", Name = "閲覧", MaxPicks = 0, IsActive = false, SortOrder = 1 }
            ],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
    });

    static Dictionary<string, object?> Q(string? id, string text, string type = "YesNo", bool required = false, bool disabled = false, bool pub = false, bool publicText = false) => new()
    {
        ["id"] = id, ["text"] = text, ["type"] = type, ["required"] = required, ["disabled"] = disabled, ["public"] = pub, ["publicText"] = publicText
    };
    static Dictionary<string, object?> Req(string version, IEnumerable<object>? questions = null, IEnumerable<string>? deleted = null, string? op = null) => new()
    {
        ["operationId"] = op ?? Guid.NewGuid().ToString(), ["expectedVersion"] = version, ["questions"] = (questions ?? []).ToArray(), ["deleted"] = (deleted ?? []).ToArray()
    };

    static async Task<JsonElement> Ed(Client c, string id)
    {
        var r = await c.Get(EditorPath(id));
        if (r.Code != 200) throw new Exception("検査失敗: 設問の編集用読取 " + r.Code + " " + r.Body);
        return r.Json();
    }
    static string Ver(JsonElement ed) => ed.GetProperty("questionVersion").GetString()!;
    static string IdOf(JsonElement ed, string text) => ed.GetProperty("questions").EnumerateArray().Single(q => q.GetProperty("text").GetString() == text).GetProperty("id").GetString()!;
    static string[] Texts(JsonElement ed) => ed.GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("text").GetString()!).ToArray();
    // 編集用読取の設問を、そのまま全件一覧の形へ戻す（既存は id で指す。hasAnswers は送らない）。
    static List<Dictionary<string, object?>> Ex(JsonElement ed) => ed.GetProperty("questions").EnumerateArray().Select(q => Q(q.GetProperty("id").GetString(), q.GetProperty("text").GetString()!,
        q.GetProperty("type").GetString()!, q.GetProperty("required").GetBoolean(), q.GetProperty("disabled").GetBoolean(), q.GetProperty("public").GetBoolean(), q.GetProperty("publicText").GetBoolean())).ToList();
    static List<object> With(List<Dictionary<string, object?>> list, string id, Action<Dictionary<string, object?>> change)
    {
        foreach (var q in list.Where(x => (string?)x["id"] == id)) change(q);
        return list.Cast<object>().ToList();
    }
    static async Task<string[]> ProjectedIds(Harness h, string eventId) => await h.Db(async d => (await PublicAnswerProjection.ReadAsync(d, eventId)).Select(a => a.Id).ToArray());

    public static async Task RunAsync(Harness h)
    {
        var admin = await h.SeedUser("q-admin", admin: true);
        var manager = await h.SeedUser("q-manager");
        var other = await h.SeedUser("q-other");
        var general = await h.SeedUser("q-general");
        var u1 = await h.SeedUser("q-answer1"); var u2 = await h.SeedUser("q-answer2");
        const string E1 = "q-e1", E2 = "q-e2", EC = "q-count";
        await SeedEvent(h, E1, manager); await SeedEvent(h, E2, other); await SeedEvent(h, EC, manager);
        var anon = h.NewClient();
        var (m, _) = await h.Login(manager);
        var (a, _) = await h.Login(admin);
        var (o, _) = await h.Login(other);
        var (g, _) = await h.Login(general);

        // ---- 認証・権限 ----------------------------------------------------------------------------------
        var before = await Counts(h); var qfp0 = await QFp(h, E1); var other0 = await Other(h, E1);
        Check((await anon.Post(Path(E1), Req(Zero))).Code == 401 && (await anon.Get(EditorPath(E1))).Code == 401, "未認証の保存・編集用読取は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{manager.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await limited.Post(Path(E1), Req(Zero))).Code == 403 && (await limited.Get(EditorPath(E1))).Code == 403, "限定Cookie(" + kind + ")の保存・読取は403（担当管理者のIDでも）");
        }
        var rvSeed = await h.SeedUser("q-revoked", admin: true); var (rv, rvSession) = await h.Login(rvSeed);
        Check((await rv.Get(EditorPath(E1))).Code == 200, "（前提）通常セッションの全体管理者は読める");
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(rvSession), UserId = rvSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await rv.Post(Path(E1), Req(Zero))).Code == 401 && (await rv.Get(EditorPath(E1))).Code == 401, "失効後は保存・読取とも401");
        var suspended = await h.SeedUser("q-suspended"); await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = suspended.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var (sc, _) = await h.Login(suspended);
        Check((await sc.Get(EditorPath(E1))).Code == 200, "（前提）担当管理者は読める");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == suspended.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await sc.Post(Path(E1), Req(Zero))).Code == 401 && (await sc.Get(EditorPath(E1))).Code == 401, "停止中の担当管理者は401");
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins.Where(x => x.UserId == suspended.Id)); await d.SaveChangesAsync(); });

        var demoted = await h.SeedUser("q-demoted", admin: true); var (dc, _) = await h.Login(demoted);
        Check((await dc.Get(EditorPath(E1))).Code == 200, "（前提）全体管理者は担当なしでも読める");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        var bad = Req("x"); bad["questions"] = "x";
        var notFound = new[] { await o.Post(Path(E1), Req(Zero)), await g.Post(Path(E1), Req(Zero)), await m.Post(Path("missing-event"), Req(Zero)), await dc.Post(Path(E1), Req(Zero)),
            await o.Post(Path(E1), bad), await g.Post(Path(E1), new { }), await o.Get(EditorPath(E1)), await g.Get(EditorPath(E1)), await m.Get(EditorPath("missing-event")), await dc.Get(EditorPath(E1)) };
        Check(notFound.All(r => r.Code == 404) && notFound.Select(r => r.Body).Distinct().Count() == 1, "他イベントの管理者・一般利用者・権限の外れた管理者・不明IDは同じ404（本文も同一）。検査結果の400も返さない");
        Check(Diff(before, await Counts(h)) == "" && qfp0 == await QFp(h, E1), "拒否された要求では何も書かない");
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = other.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        Check((await o.Post(Path(E1), bad)).Code == 400, "担当に加わると検査結果（400）を返す");
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins.Where(x => x.UserId == other.Id && x.EventId == E1)); await d.SaveChangesAsync(); });
        Check((await o.Post(Path(E1), Req(Zero))).Code == 404 && (await o.Get(EditorPath(E1))).Code == 404, "担当を外すと（古いセッションでも）即時に404");
        Check((await a.Get(EditorPath(E1))).Code == 200 && (await a.Get(EditorPath(E2))).Code == 200 && (await a.Get(EditorPath(EC))).Code == 200, "全体管理者は担当でなくても全イベントを読める");

        // ---- 編集用読取 ---------------------------------------------------------------------------------
        var ed = await Ed(m, E1);
        Check(ed.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["questionVersion", "questions"]) && ed.GetProperty("questions").GetArrayLength() == 0 &&
              System.Text.RegularExpressions.Regex.IsMatch(Ver(ed), "^[0-9a-f]{64}$"), "初期は設問0件・版は64桁hex・項目は questionVersion／questions だけ");
        Check((await m.Http.GetAsync(EditorPath(E1))).Headers.CacheControl?.NoStore == true, "編集用読取はno-store");
        Check((await m.Get(EditorPath(E1) + "?x=1")).Code == 400 && (await m.Send(HttpMethod.Get, EditorPath(E1), "x", sendOrigin: false, csrfHeader: false)).Code == 400, "編集用読取はクエリ・本文を400で拒否");
        Check((await m.Send(HttpMethod.Post, EditorPath(E1), "{}")).Code is 404 or 405, "編集用読取へのPOSTは通らない");

        // ---- 正常系：作成（新規は非公開で始まる） -----------------------------------------------------------------
        var v0 = Ver(ed); var c0 = await Counts(h); var o0 = await Other(h, E1); var ans0 = await AnsFp(h);
        var create = await m.Post(Path(E1), Req(v0, [Q(null, "  出席しますか？  ", "YesNo", required: true), Q(null, "ひとこと（公開）", "Text", pub: true, publicText: true), Q(null, "メモ", "Text")]));
        Check(create.Code == 200, "作成は200 " + create.Body);
        var cj = create.Json();
        Check(Texts(cj).SequenceEqual(["出席しますか？", "ひとこと（公開）", "メモ"]), "並びは配列順・質問文はtrim");
        var qs = cj.GetProperty("questions").EnumerateArray().ToArray();
        Check(qs.All(q => q.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["disabled", "hasAnswers", "id", "public", "publicText", "required", "text", "type"])), "設問の項目（回答の値を出さない）");
        Check(qs.All(q => Guid.TryParse(q.GetProperty("id").GetString(), out _)) && qs.All(q => !q.GetProperty("hasAnswers").GetBoolean() && !q.GetProperty("disabled").GetBoolean()), "新設問のIDはサーバー生成・回答なし・使用中");
        Check(qs[0].GetProperty("public").GetBoolean() == false && qs[0].GetProperty("publicText").GetBoolean() == false && qs[2].GetProperty("public").GetBoolean() == false && qs[2].GetProperty("publicText").GetBoolean() == false, "公開を指定しない新規は集計も本文も非公開（F07）");
        var yId = IdOf(cj, "出席しますか？"); var tId = IdOf(cj, "ひとこと（公開）"); var mId = IdOf(cj, "メモ");
        Check(Diff(c0, await Counts(h)) == "Audits:+5,EventQuestions:+3" && o0 == await Other(h, E1) && ans0 == await AnsFp(h), "増えた表は Audits・EventQuestions だけ。概要・版・担当・フェーズ・回答は不変");
        await h.Db(async d =>
        {
            var rows = await d.EventQuestions.AsNoTracking().Where(q => q.EventId == E1).OrderBy(q => q.SortOrder).ToListAsync();
            Check(rows.Select(r => r.SortOrder).SequenceEqual([0, 1, 2]) && rows.All(r => r.DeletedAt is null) && rows[0].Required && !rows[0].Public && rows[1].Public && rows[1].PublicText, "SortOrderは0..n-1・保存値");
            var audits = await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evq:")).ToListAsync();
            Check(audits.Count == 5 && audits.All(x => x.ActorId == manager.Id && x.At == h.Clock.Now.ToUnixTimeSeconds()) &&
                  audits.Count(x => x.Action == "EventQuestionUpdated") == 3 && audits.Count(x => x.Action == "EventQuestionVisibilityChanged" && x.EntityId == tId) == 1 && audits.Count(x => x.Action == "EventQuestionBodyVisibilityChanged" && x.EntityId == tId) == 1, "監査は操作者・事実・設問ID・時刻だけ（追加3＋公開2）");
            Check(audits.All(x => !JsonSerializer.Serialize(x).Contains("出席") && !JsonSerializer.Serialize(x).Contains("ひとこと")) && audits.Max(x => x.Id.Length) <= 80, "監査へ質問文を書かない・Audit.Idは80字以内");
            Check(audits.Count(x => x.Detail is not null) == 1 && audits.Single(x => x.Detail is not null).Detail == "設問 追加3", "Detail（N04）は先頭の1行だけで、件数と種別のみ（設問 追加3）：" + string.Join("|", audits.Select(x => x.Detail)));
            Check(audits.Where(x => x.Action == "EventQuestionUpdated").All(x => AuditState.Parse(x.AfterState) is { Count: > 0 }), "イベント設問の保存の監査に操作後の状態データが残る");
        });
        Check(Ver(cj) != v0 && Ver(await Ed(m, E1)) == Ver(cj) && (await h.Db(d => d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1))).RowVersion == 1, "版が変わり、成功応答は編集用読取と同じ。SessionEvent.RowVersionは動かない");

        // ---- 検証（400。何も書かない） ---------------------------------------------------------------------------
        var v = Ver(cj); var ex = Ex(cj);
        var cv = await Counts(h); var qv = await QFp(h, E1);
        async Task Bad400(string label, string code, object body)
        {
            var r = await m.Post(Path(E1), body);
            Check(r.Code == 400 && Code(r) == code, $"{label} → 400 {code}（実際 {r.Code} {Code(r)}）");
        }
        async Task BadRaw(string label, string code, string raw)
        {
            var r = await m.Send(HttpMethod.Post, Path(E1), raw);
            Check(r.Code == 400 && Code(r) == code, $"{label} → 400 {code}（実際 {r.Code} {Code(r)}）");
        }
        List<object> Plus(Dictionary<string, object?> extra) => [.. ex, extra];
        await Bad400("質問文が空白だけ", "text", Req(v, Plus(Q(null, "   "))));
        await Bad400("質問文が201字", "text", Req(v, Plus(Q(null, new string('あ', 201)))));
        await Bad400("質問文に改行", "text", Req(v, Plus(Q(null, "a\nb"))));
        await Bad400("質問文にタブ", "text", Req(v, Plus(Q(null, "a\tb"))));
        await Bad400("質問文に制御文字", "text", Req(v, Plus(Q(null, "a\u0001b"))));
        await Bad400("質問文が文字列でない", "text", Req(v, Plus(new Dictionary<string, object?>(Q(null, "x")) { ["text"] = 5 })));
        var sur = JsonSerializer.Serialize(Req(v, Plus(Q(null, "SUR")))).Replace("SUR", "a\\ud800b");
        var rawSur = await m.Send(HttpMethod.Post, Path(E1), sur);
        Check(rawSur.Code == 400 && Code(rawSur) is "body" or "text", "孤立サロゲートは400");
        await Bad400("種類が不明", "type", Req(v, Plus(Q(null, "x", "Number"))));
        await Bad400("種類がnull", "type", Req(v, Plus(new Dictionary<string, object?>(Q(null, "x")) { ["type"] = null })));
        await Bad400("YesNoで本文公開", "publicText", Req(v, Plus(Q(null, "x", "YesNo", pub: true, publicText: true))));
        await Bad400("Textで集計非公開のまま本文公開", "publicText", Req(v, Plus(Q(null, "x", "Text", pub: false, publicText: true))));
        await Bad400("required が真偽でない", "required", Req(v, Plus(new Dictionary<string, object?>(Q(null, "x")) { ["required"] = "true" })));
        await Bad400("disabled が真偽でない", "disabled", Req(v, Plus(new Dictionary<string, object?>(Q(null, "x")) { ["disabled"] = 1 })));
        await Bad400("public が真偽でない", "public", Req(v, Plus(new Dictionary<string, object?>(Q(null, "x")) { ["public"] = null })));
        await Bad400("設問の項目が欠ける", "questions", Req(v, Plus(Q(null, "x").Where(kv => kv.Key != "public").ToDictionary(kv => kv.Key, kv => kv.Value))));
        await Bad400("設問に余分な項目", "questions", Req(v, Plus(new Dictionary<string, object?>(Q(null, "x")) { ["extra"] = 1 })));
        await Bad400("設問が配列でない", "questions", new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["expectedVersion"] = v, ["questions"] = "x", ["deleted"] = Array.Empty<string>() });
        await Bad400("設問の要素がオブジェクトでない", "questions", Req(v, [.. ex, "x"]));
        await BadRaw("設問に重複key", "questions", JsonSerializer.Serialize(Req(v, Plus(Q(null, "x")))).Replace("\"text\":\"x\"", "\"text\":\"x\",\"text\":\"y\""));
        await BadRaw("最上位に重複key", "body", JsonSerializer.Serialize(Req(v, ex.Cast<object>())).Replace("\"deleted\":[]", "\"deleted\":[],\"deleted\":[]"));
        await Bad400("最上位に余分な項目", "body", new Dictionary<string, object?>(Req(v, ex.Cast<object>())) { ["extra"] = 1 });
        await Bad400("最上位の項目が欠ける", "body", Req(v, ex.Cast<object>()).Where(kv => kv.Key != "deleted").ToDictionary(kv => kv.Key, kv => kv.Value));
        await Bad400("operationId が不正", "operationId", Req(v, ex.Cast<object>(), op: "not-a-guid"));
        await Bad400("operationId が空のGUID", "operationId", Req(v, ex.Cast<object>(), op: Guid.Empty.ToString()));
        await Bad400("expectedVersion が不正", "expectedVersion", Req("XYZ", ex.Cast<object>()));
        await Bad400("設問のidが文字列でない", "questionId", Req(v, [.. ex, new Dictionary<string, object?>(Q(null, "x")) { ["id"] = 7 }]));
        await Bad400("設問のidが重複", "questionId", Req(v, [.. ex, ex[0]]));
        await Bad400("存在しないid", "questionId", Req(v, [.. ex, Q("no-such-question", "x")]));
        await Bad400("deleted が配列でない", "deleted", new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["expectedVersion"] = v, ["questions"] = ex.Cast<object>().ToArray(), ["deleted"] = "x" });
        await Bad400("deleted に重複", "deleted", Req(v, ex.Skip(1).Cast<object>(), [yId, yId]));
        await Bad400("deleted に不明なid", "questionId", Req(v, ex.Cast<object>(), ["no-such-question"]));
        await Bad400("残す設問と deleted の両方にある", "questionId", Req(v, ex.Cast<object>(), [yId]));
        await Bad400("既存の設問が questions にも deleted にも無い（消し忘れを削除にしない）", "questionId", Req(v, ex.Skip(1).Cast<object>()));
        await Bad400("全件が欠けた空の一覧（全削除の暗黙）", "questionId", Req(v));
        await Bad400("既存の種類の変更（YesNo→Text）", "type", Req(v, With(Ex(cj), yId, x => x["type"] = "Text")));
        await Bad400("既存の種類の変更（Text→YesNo）", "type", Req(v, With(Ex(cj), mId, x => x["type"] = "YesNo")));
        await Bad400("既存の本文公開をTextの非公開へ（publicText規則）", "publicText", Req(v, With(Ex(cj), tId, x => x["public"] = false)));
        // 他イベントの設問ID（権限のあるイベントのIDではない）。
        var e2Edit = await a.Post(Path(E2), Req(Ver(await Ed(a, E2)), [Q(null, "他イベントの設問", "Text")]));
        var foreignId = IdOf(e2Edit.Json(), "他イベントの設問");
        await Bad400("他イベントの設問IDを questions に含める", "questionId", Req(v, [.. ex, Q(foreignId, "x", "Text")]));
        await Bad400("他イベントの設問IDを deleted に含める", "questionId", Req(v, ex.Cast<object>(), [foreignId]));
        Check(Diff(cv, await Counts(h)) is "Audits:+1,EventQuestions:+1" && qv == await QFp(h, E1) && ans0 == await AnsFp(h), "検査が拒否した要求では何も書かない（増えたのは他イベントの準備1件だけ）");
        Check((await Ed(a, E2)).GetProperty("questions").GetArrayLength() == 1 && qv == await QFp(h, E1), "他イベントの設問は他イベントにだけ見える");

        // 境界値：200字は受理・201字は拒否、50件は受理・51件は拒否。
        var edge = await m.Post(Path(E1), Req(v, [.. ex, Q(null, new string('あ', 200))]));
        Check(edge.Code == 200 && edge.Json().GetProperty("questions").GetArrayLength() == 4, "質問文200字は受理（保存モデルのCHECKと同じ）");
        var edgeId = IdOf(edge.Json(), new string('あ', 200)); v = Ver(edge.Json());
        var emoji = await m.Post(Path(E1), Req(v, [.. Ex(edge.Json()), Q(null, string.Concat(Enumerable.Repeat("🎵", 100)))]));
        Check(emoji.Code == 200, "サロゲートペアを含む質問文（100文字＝UTF-16で200）は受理");
        v = Ver(emoji.Json());
        var emojiText = string.Concat(Enumerable.Repeat("🎵", 100)); var emojiId = IdOf(emoji.Json(), emojiText);
        var remove = await m.Post(Path(E1), Req(v, Ex(emoji.Json()).Where(q => (string?)q["id"] != edgeId && (string?)q["id"] != emojiId).Cast<object>(), [edgeId, emojiId]));
        Check(remove.Code == 200 && Texts(remove.Json()).Length == 3, "後始末：境界用の2件は回答が無いので削除できる");
        cj = remove.Json(); v = Ver(cj); ex = Ex(cj);
        var ec = await Ed(m, EC);
        var fifty = await m.Post(Path(EC), Req(Ver(ec), Enumerable.Range(0, 50).Select(i => (object)Q(null, "設問" + i))));
        Check(fifty.Code == 200 && fifty.Json().GetProperty("questions").GetArrayLength() == 50 && Texts(fifty.Json()).SequenceEqual(Enumerable.Range(0, 50).Select(i => "設問" + i)), "50件は受理（並びは配列順）");
        var fiftyOne = await m.Post(Path(EC), Req(Ver(fifty.Json()), [.. Ex(fifty.Json()), Q(null, "51件目")]));
        Check(fiftyOne.Code == 400 && Code(fiftyOne) == "count", "51件は400 count");
        var zeroOut = await m.Post(Path(EC), Req(Ver(fifty.Json()), deleted: Ex(fifty.Json()).Select(q => (string)q["id"]!)));
        Check(zeroOut.Code == 200 && zeroOut.Json().GetProperty("questions").GetArrayLength() == 0, "全件を明示的に削除すれば0件にできる（回答が無い設問）");

        // ---- 更新：改名・必須・停止・公開設定・並び替え。Actionごとの監査 ----------------------------------------------------
        var lastDetails = new List<string>();
        async Task<string[]> NewActions(Func<Task<Resp>> act, Resp? expect = null)
        {
            var known = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evq:")).Select(x => x.Id).ToListAsync());
            var r = await act();
            Check(r.Code == 200, "更新は200 " + r.Body);
            v = Ver(r.Json()); ex = Ex(r.Json()); cj = r.Json();
            var fresh = (await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evq:")).ToListAsync())).Where(x => !known.Contains(x.Id)).ToList();
            lastDetails = fresh.Where(x => x.Detail is not null).Select(x => x.Detail!).ToList();
            return fresh.Select(x => x.Action + "|" + x.EntityId).Order(StringComparer.Ordinal).ToArray();
        }
        c0 = await Counts(h); o0 = await Other(h, E1);
        var act1 = await NewActions(() => m.Post(Path(E1), Req(v, With(Ex(cj), yId, x => x["text"] = "出席しますか（改）"))));
        Check(act1.SequenceEqual([$"EventQuestionUpdated|{yId}"]) && Texts(cj)[0] == "出席しますか（改）", "改名の監査は EventQuestionUpdated のみ");
        Check(lastDetails.SequenceEqual(["設問 編集1"]), "改名のDetailは件数・種別だけ（設問 編集1。質問文を含まない）：" + string.Join("|", lastDetails));
        var act2 = await NewActions(() => m.Post(Path(E1), Req(v, With(Ex(cj), mId, x => x["disabled"] = true))));
        Check(act2.SequenceEqual([$"EventQuestionEnabledChanged|{mId}"]), "使用停止の監査は EventQuestionEnabledChanged のみ");
        Check(lastDetails.SequenceEqual(["設問 使用停止1"]), "使用停止のDetail：" + string.Join("|", lastDetails));
        var act3 = await NewActions(() => m.Post(Path(E1), Req(v, With(Ex(cj), mId, x => { x["public"] = true; x["publicText"] = true; }))));
        Check(act3.SequenceEqual([$"EventQuestionBodyVisibilityChanged|{mId}", $"EventQuestionVisibilityChanged|{mId}"]), "集計の公開と本文の公開は別々の監査");
        Check(lastDetails.SequenceEqual(["設問 公開設定変更1"]), "公開設定のDetailは設問1件につき1回：" + string.Join("|", lastDetails));
        var act4 = await NewActions(() => m.Post(Path(E1), Req(v, With(Ex(cj), mId, x => x["publicText"] = false))));
        Check(act4.SequenceEqual([$"EventQuestionBodyVisibilityChanged|{mId}"]) && cj.GetProperty("questions").EnumerateArray().Single(q => q.GetProperty("id").GetString() == mId).GetProperty("public").GetBoolean(), "本文だけを非公開へ戻しても集計の公開は独立（公開のまま）");
        var act5 = await NewActions(() => m.Post(Path(E1), Req(v, With(Ex(cj), mId, x => { x["public"] = false; x["disabled"] = false; }))));
        Check(act5.SequenceEqual([$"EventQuestionEnabledChanged|{mId}", $"EventQuestionVisibilityChanged|{mId}"]), "集計を非公開へ・再開の監査");
        Check(lastDetails.SequenceEqual(["設問 再開1・公開設定変更1"]), "再開と公開設定のDetail：" + string.Join("|", lastDetails));
        var act6 = await NewActions(() => m.Post(Path(E1), Req(v, With(Ex(cj), yId, x => x["required"] = false))));
        Check(act6.SequenceEqual([$"EventQuestionUpdated|{yId}"]), "必須の変更は EventQuestionUpdated");
        var before6 = Texts(cj);
        var act7 = await NewActions(() => m.Post(Path(E1), Req(v, Ex(cj).AsEnumerable().Reverse().Cast<object>())));
        Check(act7.SequenceEqual([$"EventQuestionMoved|{E1}"]) && Texts(cj).SequenceEqual(before6.Reverse()), "並び替えは EventQuestionMoved（EntityId＝イベントID）1行・配列順がそのままSortOrder");
        Check(lastDetails.SequenceEqual(["並べ替え"]), "並べ替えのDetail：" + string.Join("|", lastDetails));
        await h.Db(async d => Check((await d.EventQuestions.AsNoTracking().Where(q => q.EventId == E1 && q.DeletedAt == null).OrderBy(q => q.SortOrder).Select(q => q.SortOrder).ToListAsync()).SequenceEqual([0, 1, 2]), "並び替え後のSortOrderは0..n-1"));
        Check(o0 == await Other(h, E1), "更新を通して概要・版・担当・フェーズは不変");

        // 変更なし：版も監査も書かない。
        c0 = await Counts(h); var fpBefore = await QFp(h, E1);
        var echo = await m.Post(Path(E1), Req(v, Ex(cj).Cast<object>()));
        Check(echo.Code == 200 && Ver(echo.Json()) == v && Diff(c0, await Counts(h)) == "" && fpBefore == await QFp(h, E1), "編集用読取の値をそのまま返す保存は何も書かない（版・Auditsとも不変）");

        // 複数の操作を1要求で：改名・新規追加・並び替え・停止。Audits.Idは接尾辞で一意。
        var multiOp = Guid.NewGuid().ToString();
        c0 = await Counts(h);
        var multiList = Ex(cj); multiList.Reverse();
        var multiBody = Req(v, With(multiList, yId, x => { x["text"] = "出席（複数更新）"; x["disabled"] = true; }).Append(Q(null, "追加した設問", "Text")), op: multiOp);
        var multi = await m.Post(Path(E1), multiBody);
        Check(multi.Code == 200 && Diff(c0, await Counts(h)).StartsWith("Audits:+"), "複数の変更を1要求で保存");
        var multiAudits = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evq:")).OrderBy(x => x.Id).ToListAsync());
        var firstIdPrefix = multiAudits.Single(x => x.Action == "EventQuestionEnabledChanged" && x.EntityId == yId).Id[..37];
        var group = multiAudits.Where(x => x.Id.StartsWith(firstIdPrefix, StringComparison.Ordinal)).ToList();
        Check(group.Count == 4 && group.Select(x => x.Id).Distinct().Count() == 4 && group.Count(x => x.Id.Contains('#')) == 3 &&
              group.Select(x => x.Action).Order(StringComparer.Ordinal).SequenceEqual(["EventQuestionEnabledChanged", "EventQuestionMoved", "EventQuestionUpdated", "EventQuestionUpdated"]), "複数行の監査（接尾辞#nで一意・改名・停止・移動・追加の4行）");
        Check(group.Count(x => x.Detail is not null) == 1 && group.Single(x => x.Detail is not null).Detail == "設問 追加1・編集1・使用停止1；並べ替え", "複数操作のDetailは先頭の1行だけ：" + string.Join("|", group.Select(x => x.Detail)));
        var newId = IdOf(multi.Json(), "追加した設問");
        cj = multi.Json(); v = Ver(cj); ex = Ex(cj);
        // 冪等：同じ内容の再送は200で何も書かない／内容違いは409 operationId。
        c0 = await Counts(h);
        var detailsBeforeRetry = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Detail != null).CountAsync());
        var retry = await m.Post(Path(E1), multiBody);
        Check(retry.Code == 200 && retry.Body == multi.Body && Diff(c0, await Counts(h)) == "" && detailsBeforeRetry == await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Detail != null).CountAsync()), "同じoperationId・同じ内容の再送は200で現在の状態を返し、何も書かない（Detailも増えない）");
        var mutated = Req(v, Ex(cj).Cast<object>(), op: multiOp);
        var conflictOp = await m.Post(Path(E1), mutated);
        Check(conflictOp.Code == 409 && Code(conflictOp) == "operationId" && Diff(c0, await Counts(h)) == "", "同じoperationIdで内容違いは409 operationId（何も書かない）");
        var otherActorOp = await a.Post(Path(E1), Req(v, Ex(cj).Cast<object>(), op: multiOp));
        Check(otherActorOp.Code == 200, "operationIdは操作者ごとに独立（他の操作者の同じ番号は衝突しない）");
        // 他の変更が入った後の再送も200（現在の状態）で、二重に反映しない。
        var edAfter = await Ed(m, E1);
        var later = await m.Post(Path(E1), Req(Ver(edAfter), With(Ex(edAfter), newId, x => x["text"] = "追加した設問（改）")));
        Check(later.Code == 200 && (await m.Post(Path(E1), multiBody)).Code == 200 && Texts(await Ed(m, E1)).Contains("追加した設問（改）"), "後続の変更があっても過去の保存の再送は200（再適用しない）");
        cj = await Ed(m, E1); v = Ver(cj); ex = Ex(cj);

        // ---- 版（内容ハッシュ）・競合・ABA ----------------------------------------------------------------------------
        var vA = v; var stale = vA;
        var toB = await m.Post(Path(E1), Req(vA, With(Ex(cj), newId, x => x["text"] = "B")));
        var vB = Ver(toB.Json());
        Check(toB.Code == 200 && vB != vA, "変更で版が変わる");
        c0 = await Counts(h); qv = await QFp(h, E1);
        var conflict = await m.Post(Path(E1), Req(stale, With(Ex(cj), newId, x => x["text"] = "C")));
        Check(conflict.Code == 409 && Code(conflict) == "questionVersion" && conflict.Json().GetProperty("currentVersion").GetString() == vB && Diff(c0, await Counts(h)) == "" && qv == await QFp(h, E1), "古い版での保存は409 questionVersion＋currentVersion（何も書かない）");
        var backToA = await m.Post(Path(E1), Req(vB, With(Ex(toB.Json()), newId, x => x["text"] = "追加した設問（改）")));
        Check(backToA.Code == 200 && Ver(backToA.Json()) == vA, "版は内容ハッシュ：A→B→Aで同じ内容へ戻れば同じ版（内容が同じなので古い版で保存しても結果は同じ）");
        // 論理削除と再作成（A→削除→A'）では、同じ文面でもIDが違うため版は戻らない。
        var delTmp = await m.Post(Path(E1), Req(vA, [.. Ex(backToA.Json()), Q(null, "一時")]));
        var tmpId = IdOf(delTmp.Json(), "一時");
        var delTmp2 = await m.Post(Path(E1), Req(Ver(delTmp.Json()), Ex(delTmp.Json()).Where(q => (string?)q["id"] != tmpId).Cast<object>(), [tmpId]));
        var recreate = await m.Post(Path(E1), Req(Ver(delTmp2.Json()), [.. Ex(delTmp2.Json()), Q(null, "一時")]));
        Check(delTmp.Code == 200 && delTmp2.Code == 200 && recreate.Code == 200 && IdOf(recreate.Json(), "一時") != tmpId, "（前提）追加→論理削除→同じ文面で再作成は別ID");
        var delTmp3 = await m.Post(Path(E1), Req(Ver(recreate.Json()), Ex(recreate.Json()).Where(q => (string)q["text"]! != "一時").Cast<object>(), [IdOf(recreate.Json(), "一時")]));
        Check(delTmp3.Code == 200 && Ver(delTmp3.Json()) != vA && Ver(delTmp2.Json()) != vA, "削除済みの行も版に含まれるため、追加と削除を繰り返した後は同じ表示でも版が戻らない（ABA）");
        cj = delTmp3.Json(); v = Ver(cj); ex = Ex(cj);
        Check((await h.Db(d => d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == E1))).RowVersion == 1 && o0 == await Other(h, E1), "設問保存は概要の版・SessionEvent.RowVersionを動かさない（概要保存と互いに409を起こさない）");

        // ---- 回答の保護 ---------------------------------------------------------------------------------------
        var now = h.Clock.Now.UtcDateTime.ToString("O");
        // 現在の設問：改名済みの出席（Y）・ひとこと（T）・メモ（M）・追加した設問（N）
        var yNow = IdOf(cj, "出席（複数更新）"); var nNow = IdOf(cj, "追加した設問（改）");
        await h.Db(async d =>
        {
            d.EventQuestionAnswers.AddRange(
                new EventQuestionAnswer { QuestionId = yNow, UserId = u1.Id, Value = null, UpdatedAt = now },        // 値がnullの行も「回答の行」
                new EventQuestionAnswer { QuestionId = tId, UserId = u1.Id, Value = AnswerSentinel, UpdatedAt = now },
                new EventQuestionAnswer { QuestionId = tId, UserId = u2.Id, Value = "別の回答", UpdatedAt = now });
            await d.SaveChangesAsync();
        });
        var edAns = await m.Get(EditorPath(E1)); var jAns = edAns.Json();
        bool Has(JsonElement j, string id) => j.GetProperty("questions").EnumerateArray().Single(q => q.GetProperty("id").GetString() == id).GetProperty("hasAnswers").GetBoolean();
        Check(Has(jAns, yNow) && Has(jAns, tId) && !Has(jAns, mId) && !Has(jAns, nNow), "hasAnswers は回答の行が1件以上（Valueがnullの行も含む）");
        Check(!edAns.Body.Contains(AnswerSentinel) && !edAns.Body.Contains("別の回答") && !edAns.Body.Contains(u1.Id), "編集用読取は回答の値・回答者を返さない");
        var ansBefore = await AnsFp(h); c0 = await Counts(h); qv = await QFp(h, E1); var ver = Ver(jAns);
        var delAnswered = await m.Post(Path(E1), Req(ver, Ex(jAns).Where(q => (string?)q["id"] != yNow).Cast<object>(), [yNow]));
        Check(delAnswered.Code == 409 && Code(delAnswered) == "questionAnswered" && Diff(c0, await Counts(h)) == "" && qv == await QFp(h, E1) && ansBefore == await AnsFp(h), "回答がある設問（値がnullの行だけでも）の削除は409 questionAnswered。何も書かない");
        Check(!delAnswered.Body.Contains(AnswerSentinel), "409の本文に回答の値を出さない");
        var delMixed = await m.Post(Path(E1), Req(ver, Ex(jAns).Where(q => (string?)q["id"] != yNow && (string?)q["id"] != nNow).Cast<object>(), [yNow, nNow]));
        Check(delMixed.Code == 409 && Code(delMixed) == "questionAnswered" && qv == await QFp(h, E1) && Diff(c0, await Counts(h)) == "", "回答のある設問を含む削除は全体が拒否される（回答の無い設問も削除されない）");
        // 停止・改名・公開設定の変更では回答が一切動かない。公開集計は停止で隠れ、再開で戻る。
        var pubOn = await m.Post(Path(E1), Req(ver, With(Ex(jAns), tId, x => { x["public"] = true; x["publicText"] = true; })));
        Check(pubOn.Code == 200 && (await ProjectedIds(h, E1)).Contains(tId), "公開した設問は既存の公開集計に出る");
        var summary = await h.Db(async d => (await PublicAnswerProjection.ReadAsync(d, E1)).Single(x => x.Id == tId));
        Check(summary.AnsweredCount == 2 && summary.PublicText, "公開集計は回答を数える（本文公開）");
        Check(ansBefore == await AnsFp(h), "公開設定の変更で回答は不変");
        var disable = await m.Post(Path(E1), Req(Ver(pubOn.Json()), With(Ex(pubOn.Json()), tId, x => x["disabled"] = true)));
        Check(disable.Code == 200 && !(await ProjectedIds(h, E1)).Contains(tId) && ansBefore == await AnsFp(h) && Has(disable.Json(), tId), "停止すると公開集計から隠れ、回答の行は残る（hasAnswersのまま）");
        var rename = await m.Post(Path(E1), Req(Ver(disable.Json()), With(Ex(disable.Json()), tId, x => { x["text"] = "ひとこと（改名後）"; x["disabled"] = false; })));
        Check(rename.Code == 200 && (await ProjectedIds(h, E1)).Contains(tId) && ansBefore == await AnsFp(h), "改名しても過去の回答は残り、再開すると公開集計へ戻る");
        var hide = await m.Post(Path(E1), Req(Ver(rename.Json()), With(Ex(rename.Json()), tId, x => { x["public"] = false; x["publicText"] = false; })));
        Check(hide.Code == 200 && !(await ProjectedIds(h, E1)).Contains(tId) && ansBefore == await AnsFp(h), "集計を非公開へ戻すと公開集計から消え、回答は不変");
        cj = hide.Json(); v = Ver(cj); ex = Ex(cj);
        // 回答の無い設問は論理削除できる（物理削除されない）。
        c0 = await Counts(h);
        var delOk = await m.Post(Path(E1), Req(v, Ex(cj).Where(q => (string?)q["id"] != nNow).Cast<object>(), [nNow]));
        Check(delOk.Code == 200 && !Texts(delOk.Json()).Contains("追加した設問（改）") && Diff(c0, await Counts(h)) == "Audits:+1", "回答の無い設問は削除でき、EventQuestionsの行は減らない（論理削除）");
        await h.Db(async d =>
        {
            var row = await d.EventQuestions.AsNoTracking().SingleAsync(q => q.Id == nNow);
            Check(row.DeletedAt is not null && row.EventId == E1, "行は DeletedAt 付きで残る");
            Check(await d.Audits.AsNoTracking().CountAsync(x => x.Action == "EventQuestionDeleted" && x.EntityId == nNow) == 1, "削除の監査 EventQuestionDeleted（EntityId＝設問ID）");
            Check((await d.Audits.AsNoTracking().SingleAsync(x => x.Action == "EventQuestionDeleted" && x.EntityId == nNow)).Detail == "設問 削除1", "削除のDetail（設問 削除1）");
        });
        Check(ansBefore == await AnsFp(h), "削除でも回答は不変");
        cj = delOk.Json(); v = Ver(cj);
        var revive = await m.Post(Path(E1), Req(v, [.. Ex(cj), Q(nNow, "復活")]));
        var reviveDel = await m.Post(Path(E1), Req(v, Ex(cj).Cast<object>(), [nNow]));
        Check(revive.Code == 400 && Code(revive) == "questionId" && reviveDel.Code == 400 && Code(reviveDel) == "questionId", "削除済みIDの復活・再削除は400 questionId");
        Check(!(await ProjectedIds(h, E1)).Contains(nNow), "削除済みの設問は公開集計に出ない");

        // ---- 同時保存（複数ラウンド）：同じ版から同時に出した要求は1件だけ成功 ----------------------------------------------------
        for (var round = 0; round < 4; round++)
        {
            var edNow = await Ed(m, E1); var vr = Ver(edNow); var cr = await Counts(h);
            var reqs = Enumerable.Range(0, 6).Select(i => (i % 2 == 0 ? m : a).Post(Path(E1), Req(vr, With(Ex(edNow), IdOf(edNow, Texts(edNow)[0]), x => x["text"] = $"同時{round}-{i}"))));
            var results = await Task.WhenAll(reqs);
            Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 409) == 5, $"同時保存（{round + 1}回目）は成功1件・競合5件（最後の保存が黙って勝たない）。実際の応答コード: {string.Join(',', results.Select(r => r.Code).OrderBy(c => c))}");
            Check(Diff(cr, await Counts(h)) == "Audits:+1", "同時保存の監査は成功した1件分だけ");
            Check(Ver(results.Single(r => r.Code == 200).Json()) == Ver(await Ed(m, E1)), "成功応答は保存後の状態");
        }

        // ---- 途中失敗の巻き戻し（トリガー注入）。先に書いた更新も全体を巻き戻す -----------------------------------------------
        var tmpQ = await m.Post(Path(E1), Req(Ver(await Ed(m, E1)), [.. Ex(await Ed(m, E1)), Q(null, "削除用")]));
        var edRb = tmpQ.Json(); var delId = IdOf(edRb, "削除用");
        var rbVer = Ver(edRb);
        object RbBody() => Req(rbVer, [.. Ex(edRb).Where(q => (string?)q["id"] != delId).Select(q => (object)new Dictionary<string, object?>(q) { ["text"] = Sentinel + q["id"] }), Q(null, Sentinel + "-new")], [delId]);
        foreach (var (table, kind, trigger) in new[] { ("Audits", "INSERT", "q_fail_audit"), ("EventQuestions", "INSERT", "q_fail_ins"), ("EventQuestions", "UPDATE", "q_fail_upd") })
        {
            var rb = await Counts(h); var fp = await QFp(h, E1); var other1 = await Other(h, E1); var ansRb = await AnsFp(h);
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE {kind} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
            var failed = await m.Post(Path(E1), RbBody());
            Check(failed.Code == 500 && Diff(rb, await Counts(h)) == "" && fp == await QFp(h, E1) && other1 == await Other(h, E1) && ansRb == await AnsFp(h), $"{table}の{kind}の失敗は500で設問・監査・回答とも不変（全体を巻き戻す）");
            Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains(Sentinel), "失敗の応答に例外本文・入力値を出さない");
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        var okAfterFail = await m.Post(Path(E1), RbBody());
        Check(okAfterFail.Code == 200 && Texts(okAfterFail.Json()).Contains(Sentinel + "-new"), "失敗は記録を残さず、同じ版から保存し直せる");
        cj = okAfterFail.Json(); v = Ver(cj); ex = Ex(cj);

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method ---------------------------------------
        var cb = await Counts(h); var rb0 = await QFp(h, E1);
        string Json() => JsonSerializer.Serialize(Req(v, Ex(cj).Cast<object>()));
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await m.Send(HttpMethod.Post, Path(E1) + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await m.Send(HttpMethod.Post, Path(E1), Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check((await m.Send(HttpMethod.Post, Path(E1), new string('x', EventQuestionEditEndpoints.BodyLimit + 1))).Code == 413, "本文上限（32KiB）超は413");
        Check((await m.Send(HttpMethod.Get, Path(E1), sendOrigin: false, csrfHeader: false)).Code == 405 && (await m.Send(HttpMethod.Put, Path(E1), Json())).Code == 405, "POST以外は405");
        Check(Diff(cb, await Counts(h)) == "" && rb0 == await QFp(h, E1), "境界で拒否された要求は何も書かない");
        Check((await m.Http.PostAsync(Path(E1), null)).Headers.CacheControl?.NoStore == true, "保存応答はno-store（拒否応答も）");

        // ---- ログ・応答・監査に質問文・回答の値を出さない／最後まで不変の確認 ------------------------------------------------
        var edLast = await Ed(m, E1);
        var sentinelOk = await m.Post(Path(E1), Req(Ver(edLast), [.. Ex(edLast), Q(null, Sentinel)]));
        Check(sentinelOk.Code == 200, "（前提）成功");
        foreach (var needle in new[] { Sentinel, "出席しますか", AnswerSentinel, "別の回答" }) Check(!h.Logs.Text.Contains(needle), "ログへ質問文・回答の値を出さない");
        Check(!await h.Db(d => d.Audits.AnyAsync(x => x.Id.Contains(Sentinel) || x.EntityId.Contains(Sentinel) || x.Action.Contains(Sentinel) || x.ActorId.Contains(Sentinel))), "監査へ質問文を書かない");
        var qDetails = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("evq:") && x.Detail != null).Select(x => x.Detail!).ToListAsync());
        Check(qDetails.Count > 0 && qDetails.All(x => x.StartsWith("設問 ", StringComparison.Ordinal) || x == "並べ替え") && qDetails.All(x => !x.Contains(Sentinel) && !x.Contains("出席") && !x.Contains("ひとこと") && !x.Contains("追加した設問") && !x.Contains('@') && x.Length <= 1000), "Detail（N04）へ設問本文・選択肢の値・メールを書かない");
        var qAudit = await m.Get($"/api/ui/events/{E1}/audit");
        Check(qAudit.Code == 200 && qAudit.Json().GetProperty("rows").EnumerateArray().Any(x => x.GetProperty("detail").GetString() == "設問 削除1") && qAudit.Json().GetProperty("rows").EnumerateArray().All(x => x.GetProperty("detail").GetString() is not { } dt || !dt.Contains(Sentinel)), "GET /audit は detail に件数・種別の要約を返す（detailに設問本文は出ない。エンティティ名は既存どおり現在の名称）");
        Check(await h.Db(d => d.Audits.Where(x => x.Id.StartsWith("evq:")).AllAsync(x => x.Action == "EventQuestionUpdated" || x.Action == "EventQuestionEnabledChanged" || x.Action == "EventQuestionMoved" ||
              x.Action == "EventQuestionDeleted" || x.Action == "EventQuestionVisibilityChanged" || x.Action == "EventQuestionBodyVisibilityChanged")), "設問保存の監査はこの6種のActionだけ");
        Check(!sentinelOk.Body.Contains(AnswerSentinel) && !(await m.Get(EditorPath(E1))).Body.Contains(AnswerSentinel), "保存・読取の応答に回答の値を出さない");
        Check(await AnsFp(h) == ansBefore, "最後まで回答の行は1件も変わらない");
        Check(await h.Db(async d => await d.EventAdmins.CountAsync(x => x.EventId == E1) == 1 && await d.EventHeaderImages.CountAsync(x => x.EventId == E1) == 0), "担当管理者・ヘッダー画像は増減しない");
        Check(o0 == await Other(h, E1), "最後まで概要・版・担当・フェーズは不変");
    }

    public static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.QuestionSaveUserPermitLimit = 3))
        {
            var mgr = await limited.SeedUser("q-limit"); await SeedEvent(limited, "lim-e", mgr);
            var (c, _) = await limited.Login(mgr);
            var v = Ver(await Ed(c, "lim-e"));
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Path("lim-e"), Req(v))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の保存の流量制限（4回目から429）");
            Check((await c.Get(EditorPath("lim-e"))).Code == 200, "保存の制限は編集用読取を巻き込まない");
        }
        await using (var limited = await Harness.StartAsync(productReadLimit: true))
        {
            var mgr = await limited.SeedUser("q-readlimit"); await SeedEvent(limited, "lim-e", mgr);
            var (c, _) = await limited.Login(mgr);
            var codes = new List<int>();
            for (var i = 0; i < 183; i++) codes.Add((await c.Get(EditorPath("lim-e"))).Code);
            Check(codes.Take(180).All(x => x == 200) && codes.Skip(180).All(x => x == 429), "編集用読取は製品の読取用の流量制限（固定窓180/分。181回目から429）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 2))
        {
            var mgr = await limited.SeedUser("q-iplimit"); await SeedEvent(limited, "lim-e", mgr);
            var (c, _) = await limited.Login(mgr);
            var v = Ver(await Ed(c, "lim-e"));
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Path("lim-e"), Req(v))).Code);
            Check(codes.Take(2).All(x => x == 200) && codes.Skip(2).All(x => x == 429), "IP別の保存の流量制限（3回目から429）");
        }
    }
}
