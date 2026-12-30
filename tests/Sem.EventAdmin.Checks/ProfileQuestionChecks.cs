#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>全体管理者によるサイト共通のプロフィール設問API（GET /api/ui/profile-questions/editor・POST /api/ui/profile-questions。WP13 PR③）の検査。実HTTP経路・合成DB・偽の時計。</summary>
static class ProfileQuestionChecks
{
    // 文字を含む固定トークン（数字だけの文字列を部分一致で探さない）。
    const string Sentinel = "SENTINEL-PROFILEQ-SAVE-ZZ", AnswerSentinel = "SENTINEL-PROFILEA-VALUE-ZZ";
    const string Path = "/api/ui/profile-questions", EditorPath = "/api/ui/profile-questions/editor";
    static readonly string Zero = new('0', 64);
    static int opSeq;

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

    // 設問行すべて（RowVersion含む）の指紋。
    static async Task<string> QFp(Harness h) => await h.Db(async d =>
        JsonSerializer.Serialize((await d.ProfileQuestions.AsNoTracking().ToListAsync()).OrderBy(q => q.Id, StringComparer.Ordinal).Select(q => new object?[] { q.Id, q.Text, q.Type, q.Enabled, q.SortOrder, q.RowVersion })));
    // 回答の行すべて（値・更新日時を含む）の指紋。設問管理は一切書き換えてはならない。
    static async Task<string> AnsFp(Harness h) => await h.Db(async d =>
        JsonSerializer.Serialize((await d.ProfileAnswers.AsNoTracking().ToListAsync()).OrderBy(a => a.QuestionId, StringComparer.Ordinal).ThenBy(a => a.UserId, StringComparer.Ordinal)
            .Select(a => new object?[] { a.QuestionId, a.UserId, a.Value, a.UpdatedAt })));
    static async Task<long> AuditCount(Harness h) => await h.Db(d => d.Audits.LongCountAsync(x => x.Id.StartsWith("evf:")));

    static Dictionary<string, object?> Q(string? id, string text, string type = "Text", bool enabled = true) => new() { ["id"] = id, ["text"] = text, ["type"] = type, ["enabled"] = enabled };
    static Dictionary<string, object?> Req(string version, IEnumerable<object>? questions = null, IEnumerable<string>? deleted = null, string? op = null) => new()
    {
        ["operationId"] = op ?? Guid.NewGuid().ToString(), ["expectedVersion"] = version, ["questions"] = (questions ?? []).ToArray(), ["deleted"] = (deleted ?? []).ToArray()
    };

    static async Task<JsonElement> Ed(Client c)
    {
        var r = await c.Get(EditorPath);
        if (r.Code != 200) throw new Exception("検査失敗: プロフィール設問の編集用読取 " + r.Code + " " + r.Body);
        return r.Json();
    }
    static string Ver(JsonElement ed) => ed.GetProperty("profileQuestionVersion").GetString()!;
    static string IdOf(JsonElement ed, string text) => ed.GetProperty("questions").EnumerateArray().Single(q => q.GetProperty("text").GetString() == text).GetProperty("id").GetString()!;
    static string[] Texts(JsonElement ed) => ed.GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("text").GetString()!).ToArray();
    static List<Dictionary<string, object?>> Ex(JsonElement ed) => ed.GetProperty("questions").EnumerateArray()
        .Select(q => Q(q.GetProperty("id").GetString(), q.GetProperty("text").GetString()!, q.GetProperty("type").GetString()!, q.GetProperty("enabled").GetBoolean())).ToList();
    static List<object> With(List<Dictionary<string, object?>> list, string id, Action<Dictionary<string, object?>> change)
    {
        foreach (var q in list.Where(x => (string?)x["id"] == id)) change(q);
        return list.Cast<object>().ToList();
    }
    static async Task<long> RowVer(Harness h, string id) => await h.Db(d => d.ProfileQuestions.AsNoTracking().Where(q => q.Id == id).Select(q => q.RowVersion).SingleAsync());

    // 本人の回答保存（既存の POST /api/ui/profile/text）。版は保存済みのプロフィール行から取る。
    static async Task<Resp> SelfSave(Harness h, Client c, Seed user, params (string Id, string Value)[] answers)
    {
        var version = await h.Db(async d => await d.UserProfiles.AsNoTracking().Where(p => p.UserId == user.Id).Select(p => (long?)p.RowVersion).SingleOrDefaultAsync() ?? 0);
        return await c.Post("/api/ui/profile/text", new Dictionary<string, object?>
        {
            ["operationId"] = "pq-op-" + (++opSeq), ["expectedVersion"] = version, ["displayName"] = "合成 " + user.Tag, ["reading"] = "ごうせい", ["callName"] = "ごうせい", ["icon"] = "🎸",
            ["social"] = Array.Empty<object>(), ["answers"] = answers.Select(a => (object)new { id = a.Id, value = a.Value }).ToArray()
        });
    }
    static async Task<string[]> PublicIds(Harness h, string userId) => await h.Db(async d => (await ProfilePublicProjection.LoadAsync(d, userId, CancellationToken.None))!.Answers.Select(a => a.Id).ToArray());

    public static async Task RunAsync(Harness h)
    {
        await h.Db(async d => { d.ProfileQuestions.RemoveRange(d.ProfileQuestions); await d.SaveChangesAsync(); }); // 他の検査の残りが無い状態から始める（回答は無い）
        var admin = await h.SeedUser("pq-admin", admin: true);
        var manager = await h.SeedUser("pq-manager");
        var general = await h.SeedUser("pq-general");
        var u1 = await h.SeedUser("pq-answer1"); var u2 = await h.SeedUser("pq-answer2");
        await h.Db(async d => { d.SessionEvents.Add(new SessionEvent { Id = "pq-e", Title = "合成", Location = "合成会場", Icon = "🎵", ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
            Phases = [new EventPhase { Id = "pq-e:hidden", EventId = "pq-e", Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
            Admins = [new EventAdmin { EventId = "pq-e", UserId = manager.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }] }); await d.SaveChangesAsync(); });
        var anon = h.NewClient();
        var (a, _) = await h.Login(admin);
        var (m, _) = await h.Login(manager);
        var (g, _) = await h.Login(general);
        var (c1, _) = await h.Login(u1); var (c2, _) = await h.Login(u2);

        // ---- 認証・権限 ----------------------------------------------------------------------------------
        var before = await Counts(h); var qfp0 = await QFp(h);
        Check((await anon.Post(Path, Req(Zero))).Code == 401 && (await anon.Get(EditorPath)).Code == 401, "未認証の保存・編集用読取は401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{admin.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await limited.Post(Path, Req(Zero))).Code == 403 && (await limited.Get(EditorPath)).Code == 403, "限定Cookie(" + kind + ")の保存・読取は403（全体管理者のIDでも）");
        }
        var rvSeed = await h.SeedUser("pq-revoked", admin: true); var (rv, rvSession) = await h.Login(rvSeed);
        Check((await rv.Get(EditorPath)).Code == 200, "（前提）通常セッションの全体管理者は読める");
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(rvSession), UserId = rvSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await rv.Post(Path, Req(Zero))).Code == 401 && (await rv.Get(EditorPath)).Code == 401, "失効後は保存・読取とも401");
        var suspended = await h.SeedUser("pq-suspended", admin: true); var (sc, _) = await h.Login(suspended);
        Check((await sc.Get(EditorPath)).Code == 200, "（前提）全体管理者は読める");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == suspended.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await sc.Post(Path, Req(Zero))).Code == 401 && (await sc.Get(EditorPath)).Code == 401, "停止中の全体管理者は401");
        var stamped = await h.SeedUser("pq-stamp", admin: true); var (stc, _) = await h.Login(stamped);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamped.Id); u.SecurityStamp = Guid.NewGuid().ToString("N"); await d.SaveChangesAsync(); });
        Check((await stc.Post(Path, Req(Zero))).Code == 401 && (await stc.Get(EditorPath)).Code == 401, "SecurityStamp不一致は401");
        var demoted = await h.SeedUser("pq-demoted", admin: true); var (dc, _) = await h.Login(demoted);
        Check((await dc.Get(EditorPath)).Code == 200, "（前提）全体管理者は読める（降格前）");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        var bad = Req("x"); bad["questions"] = "x";
        var forbidden = new[] { await m.Post(Path, Req(Zero)), await g.Post(Path, Req(Zero)), await dc.Post(Path, Req(Zero)), await m.Post(Path, bad), await g.Post(Path, new { }),
            await m.Get(EditorPath), await g.Get(EditorPath), await dc.Get(EditorPath) };
        Check(forbidden.All(r => r.Code == 403) && forbidden.Select(r => r.Body).Distinct().Count() <= 2, "一般利用者・担当管理者・降格された管理者は403（検査結果の400を返さない）");
        Check(Diff(before, await Counts(h)) == "" && qfp0 == await QFp(h), "拒否された要求では何も書かない");

        // ---- 編集用読取 -----------------------------------------------------------------------------------
        var ed0 = await Ed(a);
        Check(ed0.GetProperty("questions").GetArrayLength() == 0 && Ver(ed0).Length == 64, "空の状態の編集用読取（0件・版はhex64）");
        Check((await a.Get(EditorPath)).Body.Contains("profileQuestionVersion"), "編集用読取の形");
        Check((await a.Get(EditorPath + "?x=1")).Code == 400 && (await a.Send(HttpMethod.Get, EditorPath, "x", sendOrigin: false, csrfHeader: false)).Code == 400, "編集用読取はクエリ・本文を400で拒否");
        Check((await a.Get(EditorPath)).Code == 200 && (await a.Http.GetAsync(EditorPath)).Headers.CacheControl?.NoStore == true, "編集用読取はno-store");

        // ---- 検証（400） ----------------------------------------------------------------------------------
        var v0 = Ver(ed0);
        var cb = await Counts(h);
        string pair = "😀";
        async Task Bad(string label, string code, Dictionary<string, object?> body) { var r = await a.Post(Path, body); Check(r.Code == 400 && Code(r) == code, $"{label}は400 {code}（実際 {r.Code} {Code(r)}）"); }
        await Bad("質問文が空", "text", Req(v0, [Q(null, "")]));
        await Bad("質問文が空白だけ", "text", Req(v0, [Q(null, " 　 ")]));
        await Bad("質問文201字", "text", Req(v0, [Q(null, new string('あ', 201))]));
        await Bad("質問文に改行", "text", Req(v0, [Q(null, "a\nb")]));
        await Bad("質問文にタブ", "text", Req(v0, [Q(null, "a\tb")]));
        await Bad("質問文に制御文字", "text", Req(v0, [Q(null, "a\u0007b")]));
        await Bad("質問文が文字列でない", "text", Req(v0, [new Dictionary<string, object?> { ["id"] = null, ["text"] = 5, ["type"] = "Text", ["enabled"] = true }]));
        await Bad("種類が不明", "type", Req(v0, [Q(null, "x", "Choice")]));
        await Bad("enabledが真偽でない", "enabled", Req(v0, [new Dictionary<string, object?> { ["id"] = null, ["text"] = "x", ["type"] = "Text", ["enabled"] = "true" }]));
        await Bad("51件", "count", Req(v0, Enumerable.Range(0, 51).Select(i => (object)Q(null, "設問" + i))));
        await Bad("不明なID（questions）", "questionId", Req(v0, [Q("no-such-question", "x")]));
        await Bad("不明なID（deleted）", "questionId", Req(v0, null, ["no-such-question"]));
        await Bad("operationIdが不正", "operationId", Req(v0, null, null, "not-a-guid"));
        await Bad("expectedVersionが不正", "expectedVersion", Req("ABC"));
        var extra = Req(v0); extra["extra"] = 1; await Bad("余分なトップ項目", "body", extra);
        var missing = Req(v0); missing.Remove("deleted"); await Bad("項目の欠落", "body", missing);
        var notArray = Req(v0); notArray["questions"] = "x"; await Bad("questionsが配列でない", "questions", notArray);
        await Bad("設問に余分な項目", "questions", Req(v0, [new Dictionary<string, object?> { ["id"] = null, ["text"] = "x", ["type"] = "Text", ["enabled"] = true, ["required"] = false }]));
        await Bad("設問の項目の欠落", "questions", Req(v0, [new Dictionary<string, object?> { ["id"] = null, ["text"] = "x", ["type"] = "Text" }]));
        Check((await a.Send(HttpMethod.Post, Path, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":\"" + v0 + "\",\"questions\":[],\"deleted\":[]}")).Code == 400, "トップ項目の重複キーは400");
        Check((await a.Send(HttpMethod.Post, Path, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":\"" + v0 + "\",\"questions\":[{\"id\":null,\"id\":null,\"text\":\"x\",\"type\":\"Text\",\"enabled\":true}],\"deleted\":[]}")).Code == 400, "設問内の重複キーは400");
        var lone = await a.Send(HttpMethod.Post, Path, "{\"operationId\":\"" + Guid.NewGuid() + "\",\"expectedVersion\":\"" + v0 + "\",\"questions\":[{\"id\":null,\"text\":\"a\\ud800b\",\"type\":\"Text\",\"enabled\":true}],\"deleted\":[]}");
        Check(lone.Code == 400, "孤立サロゲートは400");
        Check((await a.Send(HttpMethod.Post, Path, "[]")).Code == 400 && (await a.Send(HttpMethod.Post, Path, "not json")).Code == 400, "本文が非オブジェクト・不正JSONは400");
        Check(Diff(cb, await Counts(h)) == "", "400では何も書かない");
        // 境界値の成功：200字・絵文字（サロゲートペア）・前後の空白はtrim
        var edge = await a.Post(Path, Req(v0, [Q(null, "  " + new string('あ', 200) + "  "), Q(null, pair + "好きな楽器", "YesNo"), Q(null, "好きな楽器")]));
        Check(edge.Code == 200 && edge.Json().GetProperty("questions").GetArrayLength() == 3, "200字・絵文字・重複した質問文は保存できる");
        Check(edge.Json().GetProperty("questions")[0].GetProperty("text").GetString()!.Length == 200, "質問文は前後をtrimして保存");
        var edgeList = Ex(edge.Json());
        Check((await a.Post(Path, Req(Ver(edge.Json()), Enumerable.Range(0, 50).Select(i => (object)Q(null, "設問" + i)), edgeList.Select(q => (string)q["id"]!)))).Code == 200, "ちょうど50件は保存できる（既存3件は明示削除）");
        var ed50 = await Ed(a);
        Check(ed50.GetProperty("questions").GetArrayLength() == 50, "50件");
        var clear = await a.Post(Path, Req(Ver(ed50), null, Ex(ed50).Select(q => (string)q["id"]!)));
        Check(clear.Code == 200 && clear.Json().GetProperty("questions").GetArrayLength() == 0, "0件へ（全削除）できる");

        // ---- 追加・並び順・監査 ---------------------------------------------------------------------------
        var v = Ver(clear.Json());
        var a0 = await AuditCount(h);
        var created = await a.Post(Path, Req(v, [Q(null, "好きな楽器は？"), Q(null, "経験あり？", "YesNo"), Q(null, "ひとこと", "Text", false)]));
        Check(created.Code == 200, "新規3件の追加は200 " + created.Body);
        var cj = created.Json();
        Check(Texts(cj).SequenceEqual(["好きな楽器は？", "経験あり？", "ひとこと"]), "配列順が並び順");
        Check(cj.GetProperty("questions").EnumerateArray().All(q => Guid.TryParse(q.GetProperty("id").GetString(), out _) && !q.GetProperty("hasAnswers").GetBoolean()), "IDはサーバー生成のGUID・回答なし");
        Check(Ver(cj) != v && Ver(cj) == Ver(await Ed(a)), "版が変わり、編集用読取と一致");
        var rows = await h.Db(d => d.ProfileQuestions.AsNoTracking().OrderBy(q => q.SortOrder).ToListAsync());
        Check(rows.Select(r => r.SortOrder).SequenceEqual([0, 1, 2]) && rows.All(r => r.RowVersion == 0) && !rows[2].Enabled, "SortOrderは0..n-1・新規のRowVersionは0・停止で追加できる");
        Check(await h.Db(async d => await d.Audits.CountAsync(x => x.Id.StartsWith("evf:") && x.Action == "ProfileQuestionUpdated") >= 3 && await d.Audits.AnyAsync(x => x.Id.StartsWith("evf:") && x.Action == "ProfileQuestionEnabledChanged")), "追加の監査（ProfileQuestionUpdated）と停止の監査");
        var qText = IdOf(cj, "好きな楽器は？"); var qYes = IdOf(cj, "経験あり？"); var qOff = IdOf(cj, "ひとこと");

        // ---- 本人の回答（既存API）：設問管理の版を動かさない ----------------------------------------------------
        v = Ver(cj);
        var qfpSelf = await QFp(h);
        var s1 = await SelfSave(h, c1, u1, (qText, AnswerSentinel), (qYes, "YES"));
        Check(s1.Code == 200, "（前提）本人の回答保存は200 " + s1.Body);
        var s2 = await SelfSave(h, c2, u2, (qYes, "NO"));
        Check(s2.Code == 200, "（前提）2人目の回答保存は200");
        Check(Ver(await Ed(a)) == v && qfpSelf == await QFp(h), "本人の回答保存で設問の行・版は変わらない（管理者側の409を誘発しない）");
        var edAns = await Ed(a);
        var hasAns = edAns.GetProperty("questions").EnumerateArray().ToDictionary(q => q.GetProperty("id").GetString()!, q => q.GetProperty("hasAnswers").GetBoolean());
        Check(hasAns[qText] && hasAns[qYes] && !hasAns[qOff], "hasAnswers：回答の行がある設問だけtrue");
        Check(!(await a.Get(EditorPath)).Body.Contains(AnswerSentinel) && !(await a.Get(EditorPath)).Body.Contains("YES"), "編集用読取に回答の値を出さない");
        var ansBefore = await AnsFp(h);
        Check((await PublicIds(h, u1.Id)).SequenceEqual([qText, qYes]), "（前提）公開側は有効な設問だけ（停止中は出ない）");

        // ---- 回答の保護：回答がある設問の削除は409 ----------------------------------------------------------
        var ex = Ex(edAns);
        var fp = await QFp(h); var cnt = await Counts(h);
        var delAnswered = await a.Post(Path, Req(v, ex.Where(q => (string?)q["id"] != qText).Cast<object>(), [qText]));
        Check(delAnswered.Code == 409 && Code(delAnswered) == "questionAnswered", "回答がある設問の削除は409 questionAnswered");
        Check(fp == await QFp(h) && Diff(cnt, await Counts(h)) == "" && ansBefore == await AnsFp(h), "409では設問・監査・回答とも不変");
        var delMixed = await a.Post(Path, Req(v, ex.Where(q => (string?)q["id"] != qText && (string?)q["id"] != qOff).Cast<object>(), [qText, qOff]));
        Check(delMixed.Code == 409 && await h.Db(d => d.ProfileQuestions.AnyAsync(q => q.Id == qOff)), "回答の無い設問を同時に削除しても、1件でも回答があれば全体を拒否");
        // 回答が無ければ物理削除
        var delFree = await a.Post(Path, Req(v, ex.Where(q => (string?)q["id"] != qOff).Cast<object>(), [qOff]));
        Check(delFree.Code == 200 && !Texts(delFree.Json()).Contains("ひとこと"), "回答の無い設問は削除できる");
        Check(!await h.Db(d => d.ProfileQuestions.AnyAsync(q => q.Id == qOff)), "回答が無い設問は物理削除（行が残らない）");
        Check(await h.Db(d => d.Audits.AnyAsync(x => x.Action == "ProfileQuestionDeleted" && x.EntityId == qOff)), "削除の監査 ProfileQuestionDeleted（EntityId＝設問ID）");
        Check(await h.Db(async d => { var a = await d.Audits.AsNoTracking().FirstAsync(x => x.Action == "ProfileQuestionDeleted" && x.EntityId == qOff); return AuditState.Parse(a.BeforeState)?.Any(k => k.Key == "設問文") == true && a.AfterState is null; }), "削除の状態データは操作前だけ（操作後なし）");
        Check(ansBefore == await AnsFp(h), "削除でも回答は不変");
        cj = delFree.Json(); v = Ver(cj);
        var revive = await a.Post(Path, Req(v, [.. Ex(cj), Q(qOff, "復活")]));
        Check(revive.Code == 400 && Code(revive) == "questionId", "削除済みIDの復活は400 questionId");
        // 消し忘れ・両方指定
        ex = Ex(cj);
        var omit = await a.Post(Path, Req(v, ex.Where(q => (string?)q["id"] != qYes).Cast<object>()));
        Check(omit.Code == 400 && Code(omit) == "questionId", "questions にも deleted にも無い既存IDは400 questionId（消し忘れを削除にしない）");
        var both = await a.Post(Path, Req(v, ex.Cast<object>(), [qYes]));
        Check(both.Code == 400 && Code(both) == "questionId", "questions と deleted の両方にある既存IDは400");
        var dup = await a.Post(Path, Req(v, [.. ex, ex[0]]));
        Check(dup.Code == 400 && Code(dup) == "questionId", "同じIDの重複は400");
        var dupDel = await a.Post(Path, Req(v, ex.Where(q => (string?)q["id"] != qYes).Cast<object>(), [qYes, qYes]));
        Check(dupDel.Code == 400 && Code(dupDel) == "deleted", "deleted内の重複は400");
        var fpInvalid = await QFp(h);
        var typeChange = await a.Post(Path, Req(v, With(ex, qText, q => q["type"] = "YesNo")));
        Check(typeChange.Code == 400 && Code(typeChange) == "type", "既存の設問の種類変更は400 type");
        Check(fpInvalid == await QFp(h) && ansBefore == await AnsFp(h), "検証失敗では設問・回答が不変");

        // ---- 停止・改名・並べ替え：回答は不変、公開側・本人の保存から隠れ、再開で戻る -----------------------------------
        ex = Ex(cj);
        var edits0 = await Counts(h);
        var off = await a.Post(Path, Req(v, With(ex, qYes, q => q["enabled"] = false)));
        Check(off.Code == 200 && ansBefore == await AnsFp(h), "停止は200・回答は不変");
        Check(Diff(edits0, await Counts(h)) == "Audits:+1" && await h.Db(d => d.Audits.AnyAsync(x => x.Action == "ProfileQuestionEnabledChanged" && x.EntityId == qYes)), "停止の監査はProfileQuestionEnabledChangedの1件");
        Check((await PublicIds(h, u1.Id)).SequenceEqual([qText]) && (await PublicIds(h, u2.Id)).SequenceEqual([qText]), "停止すると公開側（ProfilePublicProjection）から隠れる");
        var selfOff = await SelfSave(h, c1, u1, (qText, "別の回答"), (qYes, "NO"));
        Check(selfOff.Code == 200 && selfOff.Json().GetProperty("skippedQuestions").EnumerateArray().Select(x => x.GetString()).SequenceEqual([qYes]), "停止中の設問への本人の保存は無視されskippedQuestionsに載る");
        Check(await h.Db(async d => (await d.ProfileAnswers.AsNoTracking().SingleAsync(x => x.UserId == u1.Id && x.QuestionId == qYes)).Value) == "YES", "停止中の設問の保存済みの回答には触れない");
        var edOff = await Ed(a); v = Ver(edOff); ansBefore = await AnsFp(h);
        var on = await a.Post(Path, Req(v, With(Ex(edOff), qYes, q => q["enabled"] = true)));
        Check(on.Code == 200 && ansBefore == await AnsFp(h), "再開は200・回答は不変");
        Check((await PublicIds(h, u1.Id)).SequenceEqual([qText, qYes]) && (await PublicIds(h, u2.Id)).SequenceEqual([qText, qYes]), "再開すると公開側に戻る（回答もそのまま）");
        // 改名・並べ替え
        v = Ver(on.Json()); ex = Ex(on.Json());
        var renamed = await a.Post(Path, Req(v, With(ex, qText, q => q["text"] = "好きな楽器は何？")));
        Check(renamed.Code == 200 && Texts(renamed.Json()).Contains("好きな楽器は何？") && ansBefore == await AnsFp(h), "改名しても回答は残る");
        Check(await h.Db(d => d.Audits.AnyAsync(x => x.Action == "ProfileQuestionUpdated" && x.EntityId == qText)), "改名の監査 ProfileQuestionUpdated");
        Check(await h.Db(async d => { var a = await d.Audits.AsNoTracking().FirstAsync(x => x.Action == "ProfileQuestionUpdated" && x.EntityId == qText && x.BeforeState != null); var b = AuditState.Parse(a.BeforeState); var n = AuditState.Parse(a.AfterState); return b is not null && n is not null && b.First(k => k.Key == "設問文").Value != n.First(k => k.Key == "設問文").Value; }), "改名の状態データは設問文の変更前後");
        v = Ver(renamed.Json()); ex = Ex(renamed.Json()); ex.Reverse();
        var movedBefore = await Counts(h);
        var moved = await a.Post(Path, Req(v, ex.Cast<object>()));
        Check(moved.Code == 200 && Texts(moved.Json()).SequenceEqual(["経験あり？", "好きな楽器は何？"]) && ansBefore == await AnsFp(h), "並べ替えても回答は残る");
        Check(Diff(movedBefore, await Counts(h)) == "Audits:+1" && await h.Db(d => d.Audits.AnyAsync(x => x.Action == "ProfileQuestionMoved" && x.EntityId == "site")), "並べ替えの監査 ProfileQuestionMoved（EntityId＝site）");
        Check((await PublicIds(h, u1.Id)).SequenceEqual([qYes, qText]), "公開側にも並び順が反映される");

        // ---- 版：RowVersion・変更なしの保存・競合 ----------------------------------------------------------------
        v = Ver(moved.Json()); ex = Ex(moved.Json());
        var noop0 = await Counts(h); var noopFp = await QFp(h);
        var noop = await a.Post(Path, Req(v, ex.Cast<object>()));
        Check(noop.Code == 200 && Ver(noop.Json()) == v && Diff(noop0, await Counts(h)) == "" && noopFp == await QFp(h), "変更なしの保存は200で版も監査も動かない");
        var stale = await a.Post(Path, Req(Zero, ex.Cast<object>()));
        Check(stale.Code == 409 && Code(stale) == "profileQuestionVersion" && stale.Json().GetProperty("currentVersion").GetString() == v, "古い版は409 profileQuestionVersion＋currentVersion");
        Check(noopFp == await QFp(h) && Diff(noop0, await Counts(h)) == "", "409では何も書かない");
        // 改名A→B→A：版が元に戻らない（変わった行のRowVersionが+1される）
        var rv0 = await RowVer(h, qYes); var verA = v;
        var toB = await a.Post(Path, Req(verA, With(ex, qYes, q => q["text"] = "経験あり（B）")));
        var toA = await a.Post(Path, Req(Ver(toB.Json()), With(Ex(toB.Json()), qYes, q => q["text"] = "経験あり？")));
        Check(toB.Code == 200 && toA.Code == 200 && await RowVer(h, qYes) == rv0 + 2, "改名A→B→Aで、変わった行のRowVersionが+2される");
        Check(Ver(toA.Json()) != verA && Texts(toA.Json()).SequenceEqual(["経験あり？", "好きな楽器は何？"]), "内容が元に戻っても版は元に戻らない（A→B→Aを検出できる）");
        var staleAfter = await a.Post(Path, Req(verA, ex.Cast<object>()));
        Check(staleAfter.Code == 409 && Code(staleAfter) == "profileQuestionVersion", "A→B→A後に古い版Aで保存すると409");
        // 変わった行だけ+1
        v = Ver(toA.Json()); ex = Ex(toA.Json());
        var rvT = await RowVer(h, qText); var rvY = await RowVer(h, qYes);
        var oneRename = await a.Post(Path, Req(v, With(ex, qText, q => q["text"] = "好きな楽器は何ですか")));
        Check(oneRename.Code == 200 && await RowVer(h, qText) == rvT + 1 && await RowVer(h, qYes) == rvY, "変わった行だけRowVersionが+1される");
        Check(ansBefore == await AnsFp(h), "ここまでの版・改名で回答は不変");
        Check((await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == "ProfileQuestionUpdated" && x.Detail != null).Select(x => x.Detail!).ToListAsync())).Count(t => t == "プロフィール設問 改名1；改名：好きな楽器は何？ → 好きな楽器は何ですか") == 1, "改名のDetailは件数と旧→新の設問文だけ（回答は書かない）");

        // ---- 冪等 -----------------------------------------------------------------------------------------
        var ed = await Ed(a); v = Ver(ed); ex = Ex(ed);
        var op = Guid.NewGuid().ToString();
        var body1 = Req(v, With(ex, qYes, q => q["text"] = "冪等の確認"), null, op);
        var first = await a.Post(Path, body1); var aud1 = await AuditCount(h);
        var replay = await a.Post(Path, body1);
        Check(first.Code == 200 && replay.Code == 200 && Ver(replay.Json()) == Ver(first.Json()) && await AuditCount(h) == aud1, "同じ要求の再送は200（版も監査も増えない）");
        var other = await a.Post(Path, Req(Ver(first.Json()), With(Ex(first.Json()), qYes, q => q["text"] = "別の内容"), null, op));
        Check(other.Code == 409 && Code(other) == "operationId", "同じoperationIdで内容違いは409 operationId");
        Check(!(await Ed(a)).GetProperty("questions").EnumerateArray().Any(q => q.GetProperty("text").GetString() == "別の内容"), "operationId衝突では書かない");
        Check(await h.Db(d => d.Audits.Where(x => x.Id.StartsWith("evf:")).AllAsync(x => x.Id.Length < 120 && x.Id.Substring(0, 4) == "evf:")), "Audit.Idは evf: 接頭辞・短い固定長（複数行は接尾辞）");

        // ---- 同時保存（複数ラウンド）：同じ版から同時に出した要求は1件だけ成功 ----------------------------------------------
        for (var round = 0; round < 4; round++)
        {
            var edNow = await Ed(a); var vr = Ver(edNow); var cr = await Counts(h);
            var target = edNow.GetProperty("questions")[0].GetProperty("id").GetString()!;
            var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => a.Post(Path, Req(vr, With(Ex(edNow), target, q => q["text"] = $"同時{round}-{i}")))));
            Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 409) == 5, $"同時保存（{round + 1}回目）は成功1件・競合5件");
            Check(Diff(cr, await Counts(h)) == "Audits:+1", "同時保存の監査は成功した1件分だけ");
            Check(Ver(results.Single(r => r.Code == 200).Json()) == Ver(await Ed(a)), "成功応答は保存後の状態");
        }

        // ---- 途中失敗の巻き戻し（トリガー注入） -----------------------------------------------------------------
        var tmp = await a.Post(Path, Req(Ver(await Ed(a)), [.. Ex(await Ed(a)), Q(null, "削除用")]));
        var edRb = tmp.Json(); var delId = IdOf(edRb, "削除用"); var rbVer = Ver(edRb);
        object RbBody() => Req(rbVer, [.. Ex(edRb).Where(q => (string?)q["id"] != delId).Select(q => (object)new Dictionary<string, object?>(q) { ["text"] = Sentinel + q["id"] }), Q(null, Sentinel + "-new")], [delId]);
        foreach (var (table, kind, trigger) in new[] { ("Audits", "INSERT", "pq_fail_audit"), ("ProfileQuestions", "INSERT", "pq_fail_ins"), ("ProfileQuestions", "UPDATE", "pq_fail_upd"), ("ProfileQuestions", "DELETE", "pq_fail_del") })
        {
            var rb = await Counts(h); var fpRb = await QFp(h); var ansRb = await AnsFp(h);
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE {kind} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
            var failed = await a.Post(Path, RbBody());
            Check(failed.Code == 500 && Diff(rb, await Counts(h)) == "" && fpRb == await QFp(h) && ansRb == await AnsFp(h), $"{table}の{kind}の失敗は500で設問・監査・回答とも不変（全体を巻き戻す）");
            Check(!failed.Body.Contains("synthetic-failure") && !failed.Body.Contains(Sentinel), "失敗の応答に例外本文・入力値を出さない");
            await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        var okAfterFail = await a.Post(Path, RbBody());
        Check(okAfterFail.Code == 200 && Texts(okAfterFail.Json()).Contains(Sentinel + "-new") && !Texts(okAfterFail.Json()).Contains("削除用"), "失敗は記録を残さず、同じ版から保存し直せる");
        cj = okAfterFail.Json(); v = Ver(cj);

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method ---------------------------------------
        var cbb = await Counts(h); var rb0 = await QFp(h);
        string Json() => JsonSerializer.Serialize(Req(v, Ex(cj).Cast<object>()));
        Check((await a.Send(HttpMethod.Post, Path, Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await a.Send(HttpMethod.Post, Path, Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await a.Send(HttpMethod.Post, Path, Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await a.Send(HttpMethod.Post, Path, Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await a.Send(HttpMethod.Post, Path + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await a.Send(HttpMethod.Post, Path, Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check((await a.Send(HttpMethod.Post, Path, new string('x', ProfileQuestionEditEndpoints.BodyLimit + 1))).Code == 413, "本文上限（32KiB）超は413");
        Check((await a.Send(HttpMethod.Get, Path, sendOrigin: false, csrfHeader: false)).Code == 405 && (await a.Send(HttpMethod.Put, Path, Json())).Code == 405, "POST以外は405");
        Check(Diff(cbb, await Counts(h)) == "" && rb0 == await QFp(h), "境界で拒否された要求は何も書かない");
        Check((await a.Http.PostAsync(Path, null)).Headers.CacheControl?.NoStore == true, "保存応答はno-store（拒否応答も）");

        // ---- ログ・応答・監査に質問文・回答の値を出さない／最後まで不変の確認 ------------------------------------------------
        var edLast = await Ed(a);
        var sentinelOk = await a.Post(Path, Req(Ver(edLast), [.. Ex(edLast), Q(null, Sentinel)]));
        Check(sentinelOk.Code == 200, "（前提）成功");
        foreach (var needle in new[] { Sentinel, "好きな楽器は", AnswerSentinel, "別の回答" }) Check(!h.Logs.Text.Contains(needle), "ログへ質問文・回答の値を出さない");
        Check(!await h.Db(d => d.Audits.AnyAsync(x => x.Id.Contains(Sentinel) || x.EntityId.Contains(Sentinel) || x.Action.Contains(Sentinel) || x.ActorId.Contains(Sentinel))), "監査へ質問文を書かない");
        Check(await h.Db(d => d.Audits.Where(x => x.Id.StartsWith("evf:")).AllAsync(x => x.Action == "ProfileQuestionUpdated" || x.Action == "ProfileQuestionEnabledChanged" || x.Action == "ProfileQuestionMoved" || x.Action == "ProfileQuestionDeleted")), "設問保存の監査はこの4種のActionだけ");
        Check(!sentinelOk.Body.Contains(AnswerSentinel) && !(await a.Get(EditorPath)).Body.Contains(AnswerSentinel), "保存・読取の応答に回答の値を出さない");
        Check(await h.Db(async d => await d.ProfileAnswers.CountAsync() == 3 && (await d.ProfileAnswers.AsNoTracking().SingleAsync(x => x.UserId == u1.Id && x.QuestionId == qText)).Value == "別の回答"), "最後まで回答の行は本人の保存だけで変わる（管理操作では増減しない）");
    }

    public static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.ProfileQuestionSaveUserPermitLimit = 3))
        {
            var adm = await limited.SeedUser("pq-limit", admin: true);
            var (c, _) = await limited.Login(adm);
            var v = Ver(await Ed(c));
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Path, Req(v))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の保存の流量制限（4回目から429）");
            Check((await c.Get(EditorPath)).Code == 200, "保存の制限は編集用読取を巻き込まない");
        }
        await using (var limited = await Harness.StartAsync(productReadLimit: true))
        {
            var adm = await limited.SeedUser("pq-readlimit", admin: true);
            var (c, _) = await limited.Login(adm);
            var codes = new List<int>();
            for (var i = 0; i < 183; i++) codes.Add((await c.Get(EditorPath)).Code);
            Check(codes.Take(180).All(x => x == 200) && codes.Skip(180).All(x => x == 429), "編集用読取は製品の読取用の流量制限（固定窓180/分。181回目から429）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 2))
        {
            var adm = await limited.SeedUser("pq-iplimit", admin: true);
            var (c, _) = await limited.Login(adm);
            var v = Ver(await Ed(c));
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Path, Req(v))).Code);
            Check(codes.Take(2).All(x => x == 200) && codes.Skip(2).All(x => x == 429), "IP別の保存の流量制限（3回目から429）");
        }
    }
}
