#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;

/// <summary>
/// 演奏登録に同じ要求で回答（設問への回答）とコメントを載せる検査（WP15 PR②）。回答・コメントは登録が1件以上成功したときだけ、同じトランザクションで保存される。
/// 全件拒否・成功0件・入力不正・途中失敗では何も書かない。冪等は RegistrationOperations の RequestHash に内容を含めて守る。
/// </summary>
static class AnswerChecks
{
    const string Secret = "SENTINEL-ANSWER-9d2f", Note = "SENTINEL-COMMENT-4b7a";

    static string Dq(string e, string n) => e + ":" + n;

    static Task<Resp> RegX(Client c, string e, string phase, string[] slots, Dictionary<string, object?>? answers = null, string? comment = null, string? op = null)
    {
        var body = new Dictionary<string, object?> { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["phaseId"] = e + ":" + phase, ["slotIds"] = slots };
        if (answers is not null) body["answers"] = answers;
        if (comment is not null) body["comment"] = comment;
        return c.Post(Path(e), body);
    }

    static async Task SeedQuestions(Harness h, string e) => await h.Db(async d =>
    {
        EventQuestion Q(string n, string type, bool required, bool disabled = false, bool deleted = false) =>
            new() { Id = Dq(e, n), EventId = e, Text = "合成の設問 " + n, Type = type, Required = required, Disabled = disabled, SortOrder = int.Parse(n[1..]), DeletedAt = deleted ? "2026-02-01T00:00:00.000Z" : null };
        d.EventQuestions.AddRange(Q("q1", "YesNo", true), Q("q2", "Text", false), Q("q3", "Text", false, disabled: true), Q("q4", "YesNo", false, deleted: true));
        await d.SaveChangesAsync();
    });

    /// <summary>登録・回答・コメント・監査・観覧・参加状態の指紋（書込みが無いことの検査）。</summary>
    internal static async Task<string> AState(Harness h) => await State(h) + JsonSerializer.Serialize(new object[]
    {
        await h.Db(async d => await d.EventQuestionAnswers.AsNoTracking().OrderBy(x => x.QuestionId).ThenBy(x => x.UserId).ToListAsync()),
        await h.Db(async d => await d.EventComments.AsNoTracking().OrderBy(x => x.Id).ToListAsync()),
        await h.Db(async d => await d.CommentOperations.AsNoTracking().CountAsync())
    });

    internal static async Task Wipe(Harness h)
    {
        await Reset(h);
        await h.Db(async d => { await d.EventQuestionAnswers.ExecuteDeleteAsync(); await d.EventComments.ExecuteDeleteAsync(); });
    }

    static Task<List<EventQuestionAnswer>> Answers(Harness h, string user) => h.Db(async d => await d.EventQuestionAnswers.AsNoTracking().Where(x => x.UserId == user).OrderBy(x => x.QuestionId).ToListAsync());
    static Task<List<EventComment>> Comments(Harness h, string e) => h.Db(async d => await d.EventComments.AsNoTracking().Where(x => x.EventId == e).OrderBy(x => x.Id).ToListAsync());
    static Task<int> AuditCount(Harness h, string action) => h.Db(async d => await d.Audits.AsNoTracking().CountAsync(x => x.Action == action));

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        var ua = await h.SeedUser("an-a", "合成 アルファ"); var ub = await h.SeedUser("an-b", "合成 ブラボー"); var uadm = await h.SeedUser("an-adm", "合成 全体管理者", admin: true);
        const string E = "an1", E0 = "an0", EC = "an-cap";
        await SeedEvent(h, E); await SeedQuestions(h, E);
        await SeedEvent(h, E0); // 設問なし
        var (a, _) = await h.Login(ua); var (b, _) = await h.Login(ub); var (adm, _) = await h.Login(uadm);
        foreach (var x in new[] { a, b, adm }) await x.Csrf();
        var q1 = Dq(E, "q1"); var q2 = Dq(E, "q2");
        Dictionary<string, object?> A(string yn, string? text = null) { var m = new Dictionary<string, object?> { [q1] = yn }; if (text is not null) m[q2] = text; return m; }

        // ---- 後方互換：回答・コメントが無い要求は従来どおり（設問があっても回答・コメントは書かない） -----------------------------------
        var plain = await RegX(a, E, "cu", [Sl(E, "s1", "gt")]);
        Check(plain.Code == 200 && string.Join(",", plain.Json().EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)) == "maxPicks,operationId,ownPhaseSongs,registered,results,spectatorConverted" &&
              (await Answers(h, ua.Id)).Count == 0 && (await Comments(h, E)).Count == 0 && await AuditCount(h, EventEntryService.AnswersAction) == 0 && await AuditCount(h, EventEntryService.CommentAction) == 0,
              "回答・コメントの項目が無い要求は従来どおり（応答の項目も増えず、何も書かない）");
        await Wipe(h);

        // ---- 成功：回答とコメントが登録と同じ要求で保存される ------------------------------------------------------------------
        var op1 = Guid.NewGuid().ToString();
        var ok = await RegX(a, E, "cu", [Sl(E, "s1", "gt"), Sl(E, "s2", "vo")], A("YES", "  " + Secret + "\n二行目  "), "  " + Note + "  ", op1);
        var j = ok.Json();
        Check(ok.Code == 200 && NoStore(ok) && j.GetProperty("registered").GetInt32() == 2 && j.GetProperty("answersSaved").GetInt32() == 2 && j.GetProperty("commentPosted").GetBoolean() &&
              string.Join(",", j.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)) == "answersSaved,commentPosted,maxPicks,operationId,ownPhaseSongs,registered,results,spectatorConverted",
              "回答とコメントを載せた登録は200。応答には件数と投稿の有無だけを足す");
        Check(!ok.Body.Contains(Secret) && !ok.Body.Contains(Note), "応答に回答本文・コメント本文を含めない");
        var saved = await Answers(h, ua.Id);
        Check(saved.Count == 2 && saved.Single(x => x.QuestionId == q1).Value == "YES" && saved.Single(x => x.QuestionId == q2).Value == Secret + "\n二行目" && saved.All(x => x.UpdatedAt.EndsWith("Z")), "回答は本人の行として保存（trim・改行は保持）");
        var cm = await Comments(h, E);
        Check(cm.Count == 1 && cm[0].Body == Note && cm[0].UserId == ua.Id && cm[0].EventId == E, "コメントはtrimして保存（本人・イベント）");
        var audits = await h.Db(async d => await d.Audits.AsNoTracking().OrderBy(x => x.Id).ToListAsync());
        Check(audits.Count(x => x.Action == "SongPartRegistered") == 2 && audits.Count(x => x.Action == EventEntryService.AnswersAction && x.EntityId == E) == 1 && audits.Count(x => x.Action == EventEntryService.CommentAction && x.EntityId == E) == 1 && audits.Count == 4,
              "監査は事実（種類）だけ：登録2件＋回答1行＋コメント1行");
        var dump = JsonSerializer.Serialize(audits) + JsonSerializer.Serialize(await h.Db(async d => await d.RegistrationOperations.AsNoTracking().ToListAsync())) + JsonSerializer.Serialize(await h.Db(async d => await d.CommentOperations.AsNoTracking().ToListAsync()));
        Check(!dump.Contains(Secret) && !dump.Contains(Note) && !dump.Contains("二行目"), "監査・操作記録へ回答本文・コメント本文を書かない");
        Check(EventAuditReader.ActionLabel("EventAnswersUpdated") == "設問への回答" && EventAuditReader.ActionLabel("CommentCreated") == "コメント投稿", "監査ログ閲覧の表示名（回答・コメント）");
        var detail = await a.Get($"/api/ui/events/{E}");
        Check(detail.Code == 200 && detail.Json().GetProperty("comments").EnumerateArray().Any(x => x.GetProperty("body").GetString() == Note && x.GetProperty("displayName").GetString() == "合成 アルファ"), "保存したコメントは詳細の読取に出る（表示名は読取側の既存規則）");

        // ---- 冪等：同じ内容の再送は元の結果。別内容は409 operationId。書込みは増えない ------------------------------------------------
        var snap = await AState(h);
        var replay = await RegX(a, E, "cu", [Sl(E, "s2", "vo"), Sl(E, "s1", "gt")], A("YES", "  " + Secret + "\n二行目  "), Note, op1);
        Check(replay.Code == 200 && replay.Json().GetProperty("answersSaved").GetInt32() == 2 && replay.Json().GetProperty("commentPosted").GetBoolean() && replay.Json().GetProperty("registered").GetInt32() == 2 && snap == await AState(h),
              "同じ内容の再送（スロット順・前後の空白が違っても同じ内容）は元の結果で、何も増えない");
        foreach (var (label, answers, comment) in new (string, Dictionary<string, object?>?, string?)[]
        {
            ("回答の値が違う", A("NO", Secret + "\n二行目"), Note), ("回答が無い", null, Note), ("コメントが無い", A("YES", Secret + "\n二行目"), null), ("コメントが違う", A("YES", Secret + "\n二行目"), Note + "x"),
            ("回答の設問が違う", new() { [q1] = "YES" }, Note)
        })
        {
            var conflict = await RegX(a, E, "cu", [Sl(E, "s1", "gt"), Sl(E, "s2", "vo")], answers, comment, op1);
            Check(conflict.Code == 409 && Code(conflict) == "operationId" && snap == await AState(h), "同じ操作番号で別内容は409 operationId・何も書かない（" + label + "）");
        }
        var legacyOp = Guid.NewGuid().ToString();
        Check((await RegX(a, E, "cu", [Sl(E, "s3", "gt")], op: legacyOp)).Code == 200, "（準備）回答なしで登録");
        Check(Code(await RegX(a, E, "cu", [Sl(E, "s3", "gt")], A("YES"), op: legacyOp)) == "operationId", "回答なしで登録済みの操作番号に回答を足した要求は別内容（409）");
        Check((await RegX(a, E, "cu", [Sl(E, "s3", "gt")], op: legacyOp)).Code == 200, "回答なしの再送はPR①と同じく成立する");
        Check((await RegX(b, E, "cu", [Sl(E, "s1", "gt"), Sl(E, "s2", "vo")], A("NO"), op: op1)).Code == 200, "操作番号は本人ごとに独立");
        await Wipe(h);

        // ---- 全件拒否・成功0件は何も書かない ---------------------------------------------------------------------------------------
        Check((await RegX(b, E, "cu", [Sl(E, "s1", "gt")])).Code == 200, "（準備）他の人が先に確保");
        var seed = await AState(h);
        var zero = await RegX(a, E, "cu", [Sl(E, "s1", "gt"), E + ":nope"], A("YES", Secret), Note);
        Check(zero.Code == 200 && zero.Json().GetProperty("registered").GetInt32() == 0 && zero.Json().GetProperty("answersSaved").GetInt32() == 0 && !zero.Json().GetProperty("commentPosted").GetBoolean() && seed == await AState(h),
              "成功0件（taken・unavailableだけ）は200で、回答・コメントを書かない（応答も保存なしを示す）");
        var already = await RegX(b, E, "cu", [Sl(E, "s1", "gt")], A("YES", Secret), Note);
        Check(already.Code == 200 && St(already)[0] == "already" && seed == await AState(h), "既に本人の枠だけの要求も成功0件で、回答・コメントを書かない（回答だけの更新は別の機能）");
        await Activate(h, E, "c1");
        var over = await RegX(a, E, "c1", [Sl(E, "s1", "vo"), Sl(E, "s2", "vo"), Sl(E, "s3", "vo")], A("YES", Secret), Note);
        Check(over.Code == 409 && Code(over) == "pickLimit" && seed == await AState(h), "曲数超過の全件拒否は回答・コメントも書かない");
        var comp = await RegX(a, E, "c1", [Sl(E, "s2", "gt"), Sl(E, "s2", "dr")], A("YES", Secret), Note);
        Check(comp.Code == 409 && Code(comp) == "compatibility" && seed == await AState(h), "兼務違反の全件拒否は回答・コメントも書かない");
        var stale = await RegX(a, E, "cu", [Sl(E, "s2", "gt")], A("YES", Secret), Note);
        Check(stale.Code == 409 && Code(stale) == "phaseChanged" && seed == await AState(h), "フェーズ不一致の全件拒否は回答・コメントも書かない");
        await Activate(h, E, "c0");
        var closed = await RegX(a, E, "c0", [Sl(E, "s2", "gt")], A("YES", Secret), Note);
        Check(closed.Code == 409 && Code(closed) == "phaseClosed" && seed == await AState(h), "受付なしの全件拒否は回答・コメントも書かない");
        await Activate(h, E, "cu");
        await SeedEvent(h, EC, capacity: 1, songs: 2, slotDefs: ["gt"]); await SeedQuestions(h, EC);
        Check((await RegX(b, EC, "cu", [Sl(EC, "s1", "gt")])).Code == 200, "（準備）人数上限の1人目");
        seed = await AState(h);
        var cap = await RegX(a, EC, "cu", [Sl(EC, "s2", "gt")], new() { [Dq(EC, "q1")] = "YES" }, Note);
        Check(cap.Code == 409 && Code(cap) == "capacity" && seed == await AState(h), "人数上限の全件拒否は回答・コメントも書かない");
        await Wipe(h);

        // ---- 入力検査（400・何も書かない）。検査は権限の後・保存の前 --------------------------------------------------------------------
        seed = await AState(h);
        async Task Bad(string label, string code, Dictionary<string, object?>? answers, string? comment, string[]? slots = null)
        {
            var r = await RegX(a, E, "cu", slots ?? [Sl(E, "s1", "gt")], answers, comment);
            Check(r.Code == 400 && Code(r) == code && NoStore(r) && !r.Body.Contains(Secret) && seed == await AState(h), $"400 {code}・何も書かない：{label}");
        }
        await Bad("存在しない設問ID", "answers", new() { [q1] = "YES", [Dq(E, "zz")] = "x" }, null);
        await Bad("他イベントの設問ID", "answers", new() { [q1] = "YES", [Dq(EC, "q1")] = "YES" }, null);
        await Bad("使用停止の設問", "answers", new() { [q1] = "YES", [Dq(E, "q3")] = "x" }, null);
        await Bad("削除済みの設問", "answers", new() { [q1] = "YES", [Dq(E, "q4")] = "YES" }, null);
        await Bad("YES/NO以外", "answers", new() { [q1] = "MAYBE" }, null);
        await Bad("YES/NOの小文字", "answers", new() { [q1] = "yes" }, null);
        await Bad("必須が空（answersが空）", "answers", new(), null);
        await Bad("必須が空白だけ", "answers", new() { [q1] = "   ", [q2] = "x" }, null);
        await Bad("必須の設問が無い", "answers", new() { [q2] = "x" }, null);
        await Bad("2001文字の回答", "answers", A("YES", new string('あ', 2001)), null);
        await Bad("制御文字", "answers", A("YES", "a\u0001b"), null);
        await Bad("NULL文字", "answers", A("YES", "a\u0000b"), null);
        await Bad("数値の値", "answers", new() { [q1] = 1 }, null);
        await Bad("nullの値", "answers", new() { [q1] = null }, null);
        await Bad("コメントが2文字", "comment", A("YES"), "あい");
        await Bad("コメントが空白だけ", "comment", A("YES"), "   \n  ");
        await Bad("絵文字2つ（2コードポイント）", "comment", A("YES"), "😀😀");
        await Bad("2001文字のコメント", "comment", A("YES"), new string('あ', 2001));
        await Bad("コメントの制御文字", "comment", A("YES"), "あいう\u0007");
        await Bad("コメントだけ不正（回答なし）", "comment", null, "あ");
        async Task BadRaw(string label, string code, string tail)
        {
            var r = await Raw(a, E, $"{{\"operationId\":\"{Guid.NewGuid()}\",\"phaseId\":\"{E}:cu\",\"slotIds\":[\"{Sl(E, "s1", "gt")}\"],{tail}}}");
            Check(r.Code == 400 && Code(r) == code && seed == await AState(h), $"400 {code}・何も書かない（生のJSON）：{label}");
        }
        await BadRaw("answersが配列", "answers", "\"answers\":[]");
        await BadRaw("answersが文字列", "answers", "\"answers\":\"x\"");
        await BadRaw("answersがnull", "answers", "\"answers\":null");
        await BadRaw("孤立サロゲートの回答", "answers", $"\"answers\":{{\"{q1}\":\"\\ud800\"}}");
        await BadRaw("孤立サロゲートの設問ID", "answers", "\"answers\":{\"\\udc00\":\"YES\"}");
        await BadRaw("重複した設問ID", "answers", $"\"answers\":{{\"{q1}\":\"YES\",\"{q1}\":\"NO\"}}");
        await BadRaw("空の設問ID", "answers", "\"answers\":{\"\":\"YES\"}");
        await BadRaw("129文字の設問ID", "answers", $"\"answers\":{{\"{new string('x', 129)}\":\"YES\"}}");
        await BadRaw("51件", "answers", "\"answers\":{" + string.Join(",", Enumerable.Range(0, 51).Select(i => $"\"k{i}\":\"x\"")) + "}");
        await BadRaw("commentが数値", "comment", "\"comment\":123");
        await BadRaw("commentがnull", "comment", "\"comment\":null");
        await BadRaw("孤立サロゲートのコメント", "comment", "\"comment\":\"あいう\\ud800\"");
        await BadRaw("余分な項目", "body", "\"extra\":1");
        await BadRaw("commentの重複", "body", "\"comment\":\"あいう\",\"comment\":\"えおか\"");
        var onlyBad = await RegX(a, E, "cu", [Sl(E, "s1", "gt")], A("YES"), "あいう");
        Check(onlyBad.Code == 200, "ちょうど3文字のコメントは受け付ける（境界）");
        await Wipe(h);
        var emoji = await RegX(a, E, "cu", [Sl(E, "s1", "gt")], A("YES"), "😀😀😀");
        Check(emoji.Code == 200 && (await Comments(h, E)).Single().Body == "😀😀😀", "絵文字3つ（3コードポイント）は受け付ける（UTF-16では6単位）");
        await Wipe(h);
        var edge = await RegX(a, E, "cu", [Sl(E, "s1", "gt")], A("YES", new string('あ', 2000)), new string('い', 2000));
        Check(edge.Code == 200 && (await Answers(h, ua.Id)).Single(x => x.QuestionId == q2).Value!.Length == 2000 && (await Comments(h, E)).Single().Body.Length == 2000, "回答・コメントはちょうど2000文字まで受け付ける");
        await Wipe(h);

        // 権限は入力検査より先（未認証は401・不明なイベントは404）
        var anon = h.NewClient();
        Check((await RegX(anon, E, "cu", [Sl(E, "s1", "gt")], new() { [q1] = "MAYBE" }, "あ")).Code == 401 && (await RegX(a, "nonexistent", "cu", [Sl(E, "s1", "gt")], new() { [q1] = "MAYBE" }, "あ")).Code == 404, "権限・存在確認は回答・コメントの検査より先");

        // ---- 設問なしのイベント：回答は空のオブジェクトだけ許す。コメントだけの登録 ----------------------------------------------------------------
        var noQ = await RegX(a, E0, "cu", [Sl(E0, "s1", "gt")], new(), "設問なしのコメント");
        Check(noQ.Code == 200 && noQ.Json().GetProperty("answersSaved").GetInt32() == 0 && (await Comments(h, E0)).Count == 1 && (await Answers(h, ua.Id)).Count == 0 && await AuditCount(h, EventEntryService.AnswersAction) == 0 && await AuditCount(h, EventEntryService.CommentAction) == 1,
              "設問なしのイベントはコメントだけ保存（回答の監査は書かない）");
        Check(Code(await RegX(a, E0, "cu", [Sl(E0, "s2", "gt")], new() { [q1] = "YES" })) == "answers", "設問なしのイベントへの回答は400（他イベントの設問ID）");
        await Wipe(h);

        // ---- 更新・クリア・必須の保存済み判定 ---------------------------------------------------------------------------------------
        Check((await RegX(a, E, "cu", [Sl(E, "s1", "gt")], A("YES", "初回"))).Code == 200, "（準備）初回の登録と回答");
        var first = (await Answers(h, ua.Id)).ToDictionary(x => x.QuestionId, x => x.UpdatedAt);
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        var again = await RegX(a, E, "cu", [Sl(E, "s2", "gt")], new() { [q2] = "更新" });
        var rows2 = (await Answers(h, ua.Id)).ToDictionary(x => x.QuestionId);
        Check(again.Code == 200 && rows2[q1].Value == "YES" && rows2[q1].UpdatedAt == first[q1] && rows2[q2].Value == "更新" && rows2[q2].UpdatedAt != first[q2], "必須の設問は保存済みの回答で満たせる（送らなかった設問の回答は変えない）。変えた設問だけ更新時刻が進む");
        var audit1 = await AuditCount(h, EventEntryService.AnswersAction);
        var same = await RegX(a, E, "cu", [Sl(E, "s3", "gt")], A("YES", "更新"));
        Check(same.Code == 200 && same.Json().GetProperty("answersSaved").GetInt32() == 2 && await AuditCount(h, EventEntryService.AnswersAction) == audit1, "値が変わらない回答は監査を増やさない（応答の件数は要求の件数）");
        var cleared = await RegX(a, E, "cu", [Sl(E, "s4", "gt")], A("NO", ""));
        var rows3 = (await Answers(h, ua.Id)).ToDictionary(x => x.QuestionId);
        Check(cleared.Code == 200 && rows3[q1].Value == "NO" && rows3[q2].Value is null, "任意の設問は空文字でクリア（NULL）・YES/NOは更新できる");
        Check(Code(await RegX(a, E, "cu", [Sl(E, "s5", "gt")], A(""))) == "answers" && (await Answers(h, ua.Id)).Single(x => x.QuestionId == q1).Value == "NO", "必須の設問は空にできない（400・既存の回答は残る）");
        await Wipe(h);

        // ---- コメントの期限：日本時間の開催日の終わりまで。管理者は例外 ----------------------------------------------------------------------
        // 偽の時計は 2026-10-26T00:00Z（日本時間 2026-10-26 09:00）。開催日時を動かして、日本時間の日付の境界を検査する。
        async Task Scheduled(string iso) => await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, iso)));
        await Scheduled("2026-10-25T15:00:00.000Z"); // 日本時間 10-26 00:00（今日の始まり）
        Check((await RegX(a, E, "cu", [Sl(E, "s1", "gt")], A("YES"), "期限内のコメント")).Code == 200, "日本時間の開催日が今日ならコメントできる");
        await Wipe(h);
        await Scheduled("2026-10-25T14:59:59.000Z"); // 日本時間 10-25 23:59:59（昨日の終わり）
        seed = await AState(h);
        var late = await RegX(a, E, "cu", [Sl(E, "s1", "gt")], A("YES", Secret), "期限後のコメント");
        Check(late.Code == 409 && Code(late) == "commentClosed" && NoStore(late) && seed == await AState(h), "日本時間の開催日の翌日からのコメントは409 commentClosed。登録・回答も含めて全体を書かない");
        var lateOk = await RegX(a, E, "cu", [Sl(E, "s1", "gt")], A("YES", "回答だけ"));
        Check(lateOk.Code == 200 && (await Comments(h, E)).Count == 0 && (await Answers(h, ua.Id)).Count == 2, "期限後でもコメントなしの登録・回答は成立する");
        var lateAdmin = await RegX(adm, E, "cu", [Sl(E, "s2", "gt")], A("NO"), "管理者の期限例外");
        Check(lateAdmin.Code == 200 && lateAdmin.Json().GetProperty("commentPosted").GetBoolean() && (await Comments(h, E)).Count == 1, "全体管理者は期限後もコメントできる");
        await Scheduled("2026-12-01T10:00:00.000Z");
        await Wipe(h);

        // ---- 途中失敗は登録・回答・コメントを全体で巻き戻す --------------------------------------------------------------------------------
        foreach (var (trigger, table, when) in new[] { ("fail_cm", "EventComments", "1=1"), ("fail_ans", "EventQuestionAnswers", "1=1"), ("fail_aud", "Audits", "NEW.Action = 'CommentCreated'") })
        {
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE INSERT ON {table} WHEN {when} BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
            seed = await AState(h);
            var failed = await RegX(a, E, "cu", [Sl(E, "s1", "gt"), Sl(E, "s2", "gt")], A("YES", Secret), Note);
            Check(failed.Code == 500 && NoStore(failed) && !failed.Body.Contains("forced") && !failed.Body.Contains(Secret) && !failed.Body.Contains(Note) && seed == await AState(h), "途中失敗（" + table + "）は500（詳細なし）で、登録・回答・コメントを全体で巻き戻す");
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        Check((await RegX(a, E, "cu", [Sl(E, "s1", "gt")], A("YES"), Note)).Code == 200, "（後始末）失敗の原因を除けば登録できる");
        await Wipe(h);

        // ---- 最大の要求（50件×2000文字の回答＋コメント）が本文上限に収まり、保存される --------------------------------------------------------
        const string EB = "an-big";
        await SeedEvent(h, EB, songs: 2);
        await h.Db(async d =>
        {
            d.EventQuestions.AddRange(Enumerable.Range(1, 50).Select(i => new EventQuestion { Id = Dq(EB, "t" + i), EventId = EB, Text = "合成の長文 " + i, Type = "Text", Required = i == 1, SortOrder = i }));
            await d.SaveChangesAsync();
        });
        var big = Enumerable.Range(1, 50).ToDictionary(i => Dq(EB, "t" + i), i => (object?)new string('あ', 2000));
        var bigJson = JsonSerializer.Serialize(new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["phaseId"] = EB + ":cu", ["slotIds"] = new[] { Sl(EB, "s1", "gt") }, ["answers"] = big, ["comment"] = new string('い', 2000) },
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var bytes = System.Text.Encoding.UTF8.GetByteCount(bigJson);
        var bigR = await Raw(a, EB, bigJson);
        Check(bytes < EventEntryEndpoints.BodyLimit && bigR.Code == 200 && bigR.Json().GetProperty("answersSaved").GetInt32() == 50 && (await Answers(h, ua.Id)).Count == 50 && (await Comments(h, EB)).Count == 1,
              $"最大の要求（{bytes / 1024}KiB）は本文上限（{EventEntryEndpoints.BodyLimit / 1024}KiB）に収まり、全件保存される");
        var tooBig = await Raw(a, EB, bigJson.Replace("\"comment\":\"", "\"comment\":\"" + new string('x', EventEntryEndpoints.BodyLimit)));
        Check(tooBig.Code == 413, "本文上限を超えれば413");
        await Wipe(h);

        // ---- 同時実行 -------------------------------------------------------------------------------------------------------------------
        // 1. 同じ操作番号・同じ内容を5本同時に送る：登録・回答・コメントは1回だけ。全て同じ結果
        var op2 = Guid.NewGuid().ToString();
        var cr = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => RegX(a, E, "cu", [Sl(E, "s1", "gt"), Sl(E, "s2", "gt")], A("YES", "並行"), "並行のコメント", op2)));
        Check(cr.All(r => r.Code == 200 && r.Json().GetProperty("registered").GetInt32() == 2 && St(r).All(s => s == "registered")) && (await Comments(h, E)).Count == 1 && (await Answers(h, ua.Id)).Count == 2 && await AuditCount(h, EventEntryService.CommentAction) == 1,
              "同じ操作・同じ内容の並行送信は1回だけ書かれ、全て同じ結果");
        await Wipe(h);
        // 2. 同じ操作番号で内容が違う2本：片方だけが成立し、もう片方は409。コメントは1件
        var op3 = Guid.NewGuid().ToString();
        var mixed = await Task.WhenAll(RegX(a, E, "cu", [Sl(E, "s1", "gt")], A("YES"), "コメントその一", op3), RegX(a, E, "cu", [Sl(E, "s1", "gt")], A("YES"), "コメントその二", op3));
        var comments = await Comments(h, E);
        Check(mixed.Count(r => r.Code == 200) == 1 && mixed.Count(r => r.Code == 409 && Code(r) == "operationId") == 1 && comments.Count == 1 && comments[0].Body == (mixed[0].Code == 200 ? "コメントその一" : "コメントその二"), "同じ操作番号の別内容の並行送信は1つだけ成立し、保存されるコメントは成立した側");
        await Wipe(h);
        // 3. 同じ枠を2人が回答つきで同時に取る：勝者の回答・コメントだけが書かれる
        for (var k = 1; k <= 10; k++)
        {
            var slot = Sl(E, "s" + (k % 5 + 1), k % 2 == 0 ? "gt" : "dr");
            await Wipe(h);
            var rs = await Task.WhenAll(RegX(a, E, "cu", [slot], A("YES", "A" + k), "Aのコメント" + k), RegX(b, E, "cu", [slot], A("NO", "B" + k), "Bのコメント" + k));
            var winner = rs.Select((r, i) => (r, i)).Single(x => x.r.Code == 200 && St(x.r)[0] == "registered").i;
            var loser = 1 - winner; var winId = winner == 0 ? ua.Id : ub.Id; var loseId = loser == 0 ? ua.Id : ub.Id;
            var cs = await Comments(h, E);
            Check(St(rs[loser])[0] == "taken" && !rs[loser].Json().GetProperty("commentPosted").GetBoolean() && cs.Count == 1 && cs[0].UserId == winId && (await Answers(h, winId)).Count == 2 && (await Answers(h, loseId)).Count == 0,
                  $"同じ枠の同時登録：勝者の回答・コメントだけが書かれ、敗者は何も書かない（{k}回目）");
        }
    }
}
