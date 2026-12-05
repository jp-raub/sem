#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;

/// <summary>
/// 回答だけの更新API（POST /api/ui/events/{id}/answers。WP17 PR①）の検査。実HTTP経路・合成DB・偽の時計。
/// 参加者（演奏者または観覧者）が、枠・参加状態を変えずに設問への回答（とコメント）だけを保存する。同時実行は ConcurrencyChecks.cs。
/// </summary>
static class AnswerOnlyChecks
{
    const string Secret = "SENTINEL-ANSWERONLY-ANSWER-5b1d", Note = "SENTINEL-ANSWERONLY-COMMENT-92e7";

    internal static string APath(string id) => $"/api/ui/events/{id}/answers";

    internal static Task<Resp> Ans(Client c, string e, string phase, Dictionary<string, object?>? answers = null, string? comment = null, string? op = null)
    {
        var body = new Dictionary<string, object?> { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["phaseId"] = e + ":" + phase, ["answers"] = answers ?? new Dictionary<string, object?>() };
        if (comment is not null) body["comment"] = comment;
        return c.Post(APath(e), body);
    }

    static Task<Resp> ARaw(Client c, string e, string json) => c.Send(HttpMethod.Post, APath(e), json);

    static string Keys(Resp r) => string.Join(",", r.Json().EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

    /// <summary>参加状態・枠・観覧の指紋（回答だけの更新が触れてはならない行）。</summary>
    static async Task<string> Participation(Harness h) => await h.Db(async d => JsonSerializer.Serialize(new object[]
    {
        await d.SongParts.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, x.AssignedUserId, x.PhaseId, x.RowVersion }).ToListAsync(),
        await d.EventSpectators.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.UserId).ToListAsync(),
        await d.EventParticipantStates.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.UserId).ToListAsync()
    }));

    static Task<Dictionary<string, string?>> Mine(Harness h, string user) =>
        h.Db(async d => await d.EventQuestionAnswers.AsNoTracking().Where(x => x.UserId == user).ToDictionaryAsync(x => x.QuestionId, x => x.Value, StringComparer.Ordinal));

    static Task<List<RegistrationOperation>> AnsOps(Harness h) => h.Db(async d => await d.RegistrationOperations.AsNoTracking().Where(x => x.Kind == "Answers").ToListAsync());

    static Task<List<string>> AnsAudits(Harness h) =>
        h.Db(async d => await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("ans:")).Select(x => x.Action).OrderBy(x => x).ToListAsync());

    static async Task<int> Answered(Client c, string e, string question)
    {
        var detail = await c.Get($"/api/ui/events/{e}");
        return detail.Json().GetProperty("publicAnswers").EnumerateArray().Single(x => x.GetProperty("id").GetString() == question).GetProperty("answeredCount").GetInt32();
    }

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        var ua = await h.SeedUser("ao-a", "合成 アルファ"); var ub = await h.SeedUser("ao-b", "合成 ブラボー"); var uc = await h.SeedUser("ao-c", "合成 チャーリー");
        var ud = await h.SeedUser("ao-d", "合成 デルタ"); var ue = await h.SeedUser("ao-e", "合成 エコー"); var uadm = await h.SeedUser("ao-adm", "合成 全体管理者", admin: true);
        const string E = "ao1", EH = "ao-h", EC = "ao-cap";
        await SeedEvent(h, E, active: "cu");
        await SeedEvent(h, EH, active: "hidden");
        await SeedEvent(h, EC, capacity: 1, active: "cu", songs: 2, slotDefs: ["gt"]);
        var q1 = E + ":q1"; var q2 = E + ":q2"; var q3 = E + ":q3";
        await h.Db(async d =>
        {
            EventQuestion Q(string n, string type, bool required, bool disabled = false) =>
                new() { Id = E + ":" + n, EventId = E, Text = "合成の設問 " + n, Type = type, Required = required, Public = !disabled, PublicText = type == "Text" && !disabled, Disabled = disabled, SortOrder = int.Parse(n[1..]) };
            d.EventQuestions.AddRange(Q("q1", "YesNo", true), Q("q2", "Text", false), Q("q3", "Text", false, disabled: true));
            await d.SaveChangesAsync();
        });
        var anon = h.NewClient();
        var (a, _) = await h.Login(ua); var (b, _) = await h.Login(ub); var (c, _) = await h.Login(uc); var (dl, _) = await h.Login(ud); var (ec, _) = await h.Login(ue); var (adm, _) = await h.Login(uadm);
        foreach (var x in new[] { a, b, c, dl, ec, adm }) await x.Csrf();

        // 参加者の準備：a=演奏者（cu）、b=観覧者。c・adm=非参加者。回答・コメント・登録を初期化して作り直す。
        async Task Setup()
        {
            await AnswerChecks.Wipe(h);
            Check((await Reg(a, E, "cu", [Sl(E, "s1", "gt")])).Code == 200 && (await SpectatorChecks.Spec(b, E, "cu", new() { [q1] = "NO" })).Code == 200, "（準備）a=演奏者・b=観覧者");
            await h.Db(async d => await d.EventQuestionAnswers.ExecuteDeleteAsync());
        }

        // ---- 認証・権限（入力検査より先） ----
        await Setup();
        var s0 = await AnswerChecks.AState(h);
        var anonR = await Ans(anon, E, "cu");
        Check(anonR.Code == 401 && NoStore(anonR) && (await ARaw(anon, "nonexistent", "{}")).Code == 401, "未認証は401・no-store（入力検査・存在確認より先）");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{ua.Id}"); limited.ResetCsrf();
            Check((await Ans(limited, E, "cu")).Code == 403 && (await ARaw(limited, E, "{}")).Code == 403, "限定Cookie(" + kind + ")は403");
        }
        var dis = await h.SeedUser("ao-dis"); var (cd, _) = await h.Login(dis);
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false; await d.SaveChangesAsync(); });
        Check((await Ans(cd, E, "cu")).Code == 401, "停止中の利用者は401");
        var unknown = await Ans(a, "nonexistent", "cu"); var hidden = await Ans(c, EH, "hidden");
        var unknownBad = await ARaw(a, "nonexistent", "{}"); var hiddenBad = await ARaw(c, EH, "{}");
        Check(unknown.Code == 404 && hidden.Code == 404 && unknown.Body == hidden.Body && unknown.Headers == hidden.Headers && NoStore(unknown) &&
              unknownBad.Code == 404 && hiddenBad.Code == 404 && unknownBad.Body == unknown.Body, "不明なイベントとHidden非管理者は同じ本文・ヘッダーの404（入力検査より先）");
        var hidAdm = await Ans(adm, EH, "hidden");
        Check(hidAdm.Code == 409 && Code(hidAdm) == "phaseClosed", "全体管理者はHiddenでも404にならない（受付なしの409）");
        Check(s0 == await AnswerChecks.AState(h), "権限エラーでは何も書かない");

        // ---- 境界・入力検査（400） ----
        var op = Guid.NewGuid().ToString();
        Check((await a.Send(HttpMethod.Post, APath(E) + "?x=1", $"{{\"operationId\":\"{op}\",\"phaseId\":\"x\",\"answers\":{{}}}}")).Code == 400, "クエリ文字列は400");
        Check((await a.Send(HttpMethod.Post, APath(E), "{}", origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await a.Send(HttpMethod.Post, APath(E), "{}", contentType: "text/plain")).Code == 415, "application/json以外は415");
        string In(string raw) { var r = ARaw(a, E, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        string Body(string? opv = null, string phase = "\"ao1:cu\"", string? answers = "{}", string? comment = null) =>
            "{" + $"\"operationId\":{opv ?? "\"" + op + "\""}," + $"\"phaseId\":{phase}" + (answers is null ? "" : ",\"answers\":" + answers) + (comment is null ? "" : ",\"comment\":" + comment) + "}";
        Check(In("not json") == "400:body" && In("[]") == "400:body" && In("{}") == "400:body", "JSONでない・オブジェクトでない・空は400 body");
        Check(In(Body(answers: null)) == "400:body", "answers の欠落は400 body（必須。送らない設問があるときも {} を送る）");
        Check(In(Body().Replace("}}", "},\"extra\":1}")) == "400:body" && In(Body().Replace("\"answers\"", "\"slotIds\"")) == "400:body", "余分な項目は400 body");
        Check(In(Body().Replace("{\"operationId\"", "{\"phaseId\":\"x\",\"operationId\"")) == "400:body", "重複項目は400 body");
        foreach (var opv in new[] { "\"abc\"", "\"" + Guid.Empty + "\"", "123", "\"" + Guid.NewGuid().ToString("N") + "\"", "null" })
            Check(In(Body(opv)) == "400:operationId", "operationId不正は400 operationId");
        foreach (var ph in new[] { "\"\"", "\"" + new string('p', 129) + "\"", "\"a\\u0001b\"", "5", "\"\\ud800\"", "null" })
            Check(In(Body(phase: ph)) == "400:phaseId", "phaseId不正は400 phaseId");
        foreach (var an in new[] { "[]", "null", "\"x\"", "{\"a\":1}", "{\"a\":null}", "{\"a\":\"\\u0001\"}", "{\"a\":\"\\ud800\"}", "{\"\":\"x\"}", "{\"a\":\"" + new string('x', 2001) + "\"}", "{\"a\":\"x\",\"a\":\"y\"}" })
            Check(In(Body(answers: an)) == "400:answers", "answers不正は400 answers " + an[..Math.Min(8, an.Length)]);
        Check(In(Body(answers: "{" + string.Join(",", Enumerable.Range(0, 51).Select(i => $"\"k{i}\":\"v\"")) + "}")) == "400:answers", "answers 51件は400 answers");
        foreach (var cm in new[] { "5", "null", "\"ab\"", "\"   a  \"", "\"" + new string('あ', 2001) + "\"", "\"a\\u0001bcd\"", "\"\\ud800abc\"" })
            Check(In(Body(comment: cm)) == "400:comment", "comment不正は400 comment " + cm[..Math.Min(8, cm.Length)]);
        Check(s0 == await AnswerChecks.AState(h), "入力不正では何も書かない");

        // ---- 成功（演奏者 a。回答とコメント） ----
        var before = await Participation(h);
        var mailsBefore = await h.Db(async d => JsonSerializer.Serialize(await d.BusinessNotifications.AsNoTracking().OrderBy(x => x.Id).ToListAsync())); // 登録時に積んだ登録メール（回答だけの更新では変わらない）
        var answeredBefore = await Answered(a, E, q1);
        var op1 = Guid.NewGuid().ToString();
        var ok = await Ans(a, E, "cu", new() { [q1] = "YES", [q2] = "  " + Secret + "  " }, "  " + Note + "  ", op1);
        var j = ok.Json();
        Check(ok.Code == 200 && NoStore(ok) && Keys(ok) == "answersSaved,commentPosted,operationId,status" && j.GetProperty("status").GetString() == "updated" &&
              j.GetProperty("operationId").GetString() == op1 && j.GetProperty("answersSaved").GetInt32() == 2 && j.GetProperty("commentPosted").GetBoolean(), "演奏者の回答とコメントの更新が200（応答は固定の4項目）");
        Check(!ok.Body.Contains(Secret) && !ok.Body.Contains(Note) && !ok.Body.Contains(ua.Id) && !ok.Body.Contains("アルファ") && !ok.Body.Contains("example.invalid"), "応答に回答・コメント本文・名前・ID・メールを含めない");
        var mine = await Mine(h, ua.Id);
        var comments = await h.Db(async d => await d.EventComments.AsNoTracking().Where(x => x.EventId == E).ToListAsync());
        Check(mine.Count == 2 && mine[q1] == "YES" && mine[q2] == Secret && comments.Count == 1 && comments[0].Body == Note && comments[0].UserId == ua.Id, "回答はtrim済みで保存され、コメントは本人の投稿になる");
        var ops = await AnsOps(h);
        Check(ops.Count == 1 && ops[0].Id.StartsWith("ans:") && ops[0].Reason == "" && ops[0].ResultJson == "[]" && ops[0].ActorId == ua.Id && ops[0].SubjectId == ua.Id && ops[0].EventId == E && ops[0].PhaseId == E + ":cu" && ops[0].RequestHash.Length == 32, "操作記録は Kind=Answers・Reason空・結果空配列・現在のフェーズID");
        Check(string.Join(",", await AnsAudits(h)) == "CommentCreated,EventAnswersUpdated" && (await h.Db(async d => await d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("ans:")).ToListAsync())).All(x => x.EntityId == E && x.ActorId == ua.Id), "監査は EventAnswersUpdated と CommentCreated だけ（EntityId=イベントID）");
        var auditJson = JsonSerializer.Serialize(await h.Db(async d => await d.Audits.AsNoTracking().ToListAsync())) + JsonSerializer.Serialize(await h.Db(async d => await d.RegistrationOperations.AsNoTracking().ToListAsync()));
        Check(!auditJson.Contains(Secret) && !auditJson.Contains(Note) && !auditJson.Contains(q1) && !auditJson.Contains(q2), "監査・操作記録に回答・コメント本文・設問IDを含めない");
        Check(before == await Participation(h) && mailsBefore == await h.Db(async d => JsonSerializer.Serialize(await d.BusinessNotifications.AsNoTracking().OrderBy(x => x.Id).ToListAsync())), "枠・観覧・参加状態の版は変えず、通知（登録メール）も増やさない・変えない");
        var detail = await a.Get($"/api/ui/events/{E}");
        Check(detail.Json().GetProperty("selfState").GetString() == "performer" && detail.Json().GetProperty("ownAnswers").GetProperty(q1).GetString() == "YES" && detail.Json().GetProperty("comments").GetArrayLength() == 1, "詳細の本人の状態は変わらず、保存した回答とコメントが読める");
        Check(await Answered(a, E, q1) == answeredBefore + 1, "保存直後のGETで公開集計（回答数）が変わる");
        Check(!h.Logs.Text.Contains(Secret) && !h.Logs.Text.Contains(Note) && !h.Logs.Text.Contains("example.invalid"), "ログへ回答・コメント・メールを出さない");

        // ---- 値の意味：上書き・クリア・送らない設問は現状維持・必須は保存済みでも満たす ----
        var upd = await Ans(a, E, "cu", new() { [q1] = "NO" });
        mine = await Mine(h, ua.Id);
        Check(upd.Code == 200 && upd.Json().GetProperty("answersSaved").GetInt32() == 1 && !upd.Json().GetProperty("commentPosted").GetBoolean() && mine[q1] == "NO" && mine[q2] == Secret, "送った設問だけを上書きし、送らない設問は現状維持（コメントなしは投稿しない）");
        Check(await Answered(a, E, q1) == answeredBefore + 1 && (await a.Get($"/api/ui/events/{E}")).Json().GetProperty("ownAnswers").GetProperty(q1).GetString() == "NO", "回答の上書き後もGETの集計が一致する");
        var onlyOptional = await Ans(a, E, "cu", new() { [q2] = "" });
        mine = await Mine(h, ua.Id);
        Check(onlyOptional.Code == 200 && mine[q2] is null && mine[q1] == "NO", "任意の設問を空文字で送ると回答が消え、送らない必須設問は保存済みの回答で満たされる");
        Check(Code(await Ans(a, E, "cu", new() { [q1] = "" })) == "answers" && (await Mine(h, ua.Id))[q1] == "NO", "必須の設問を空文字で送ると400 answers（回答は消えない）");
        Check((await Ans(a, E, "cu")).Code == 200 && (await Ans(a, E, "cu", [])).Code == 200, "answers が {} でも保存済みの必須回答があれば200");
        var bAns = await Ans(b, E, "cu", new() { [q1] = "YES" }, null);
        Check(bAns.Code == 200 && (await Mine(h, ub.Id))[q1] == "YES" && (await Mine(h, ua.Id))[q1] == "NO", "観覧者も更新できる（他の人の回答は変わらない）");

        // ---- 冪等 ----
        var beforeAll = await AnswerChecks.AState(h);
        var replay = await Ans(a, E, "cu", new() { [q1] = "YES", [q2] = "  " + Secret + "  " }, "  " + Note + "  ", op1);
        Check(replay.Code == 200 && Keys(replay) == "answersSaved,commentPosted,operationId,status" && replay.Json().GetProperty("answersSaved").GetInt32() == 2 && beforeAll == await AnswerChecks.AState(h), "同じ操作番号・同じ内容の再送は同じ200で、何も書かない（回答が後で変わっていても戻さない）");
        var reuse = await Ans(a, E, "cu", new() { [q1] = "NO" }, op: op1);
        var reuseOther = await Ans(b, E, "cu", new() { [q1] = "YES", [q2] = "  " + Secret + "  " }, "  " + Note + "  ", op1);
        Check(reuse.Code == 409 && Code(reuse) == "operationId" && reuseOther.Code == 200 && beforeAll != await AnswerChecks.AState(h), "別内容の同じ操作番号は409 operationId（他の利用者の同じ番号は別の操作）");
        var opsBefore = (await AnsOps(h)).Count;
        var audBefore = (await AnsAudits(h)).Count;
        var same = await Ans(a, E, "cu", new() { [q1] = "NO" });
        Check(same.Code == 200 && (await AnsOps(h)).Count == opsBefore + 1 && (await AnsAudits(h)).Count == audBefore, "値が変わらなくても操作記録は書く（回答の監査は書かない）");

        // ---- フェーズ ----
        await Setup();
        s0 = await AnswerChecks.AState(h);
        var wrong = await Ans(a, E, "c1", new() { [q1] = "YES" });
        Check(wrong.Code == 409 && Code(wrong) == "phaseChanged" && wrong.Json().GetProperty("currentPhaseId").GetString() == E + ":cu" && s0 == await AnswerChecks.AState(h), "有効フェーズと違えば409 phaseChanged（現在のフェーズIDを返す）");
        await Activate(h, E, "view");
        var closed = await Ans(a, E, "view", new() { [q1] = "YES" });
        var closedAdm = await Ans(adm, E, "view", new() { [q1] = "YES" });
        Check(closed.Code == 409 && Code(closed) == "phaseClosed" && closedAdm.Code == 409 && Code(closedAdm) == "phaseClosed" && s0 == await AnswerChecks.AState(h), "Custom以外のフェーズは参加者も管理者も409 phaseClosed で何も書かない");
        await Activate(h, E, "c0");
        var zero = await Ans(a, E, "c0", new() { [q1] = "YES" }, Note);
        Check(zero.Code == 200 && (await Mine(h, ua.Id))[q1] == "YES", "曲数上限0（MaxPicks=0）のカスタムフェーズでも更新できる");
        await Activate(h, E, "p1");
        Check((await Ans(b, E, "p1", new() { [q1] = "YES" })).Code == 200, "曲数上限に達していても更新できる（観覧者）");
        await Activate(h, E, "cu");

        // ---- 参加者でなければ409 notParticipant（回答・コメントの検査より後） ----
        await Setup();
        await ReleaseChecks.Assign(h, Sl(E, "sx", "gt"), ud, E + ":cu"); // 削除された曲の枠だけ持つ人は参加者ではない
        await ReleaseChecks.Assign(h, Sl(E, "s1", "dx"), uc, E + ":cu"); // 削除された定義の枠だけ持つ人も参加者ではない
        before = await AnswerChecks.AState(h);
        foreach (var (who, name) in new[] { (ec, "非参加者"), (adm, "全体管理者"), (dl, "削除された曲の枠だけの人"), (c, "削除された定義の枠だけの人") })
        {
            var np = await Ans(who, E, "cu", new() { [q1] = "YES" }, Note);
            Check(np.Code == 409 && Code(np) == "notParticipant" && NoStore(np) && !np.Body.Contains(Note) && before == await AnswerChecks.AState(h), name + "は409 notParticipant で何も書かない");
        }
        Check(Code(await Ans(ec, E, "cu")) == "answers" && Code(await Ans(ec, E, "cu", new() { [q1] = "YES", [q3] = "x" })) == "answers", "検査の順序：非参加者でも回答の不備は先に400 answers");
        Check((await Ans(a, E, "cu", new() { [q1] = "YES" })).Code == 200, "（確認）参加者は同じ内容で更新できる");

        // ---- 回答・コメントの検査（登録と共通） ----
        await Setup();
        s0 = await AnswerChecks.AState(h);
        Check(Code(await Ans(a, E, "cu")) == "answers", "必須の設問が未回答なら400 answers");
        Check(Code(await Ans(a, E, "cu", new() { [q1] = "MAYBE" })) == "answers" && Code(await Ans(a, E, "cu", new() { [q1] = "YES", [q3] = "x" })) == "answers" && Code(await Ans(a, E, "cu", new() { [q1] = "YES", [E + ":zz"] = "x" })) == "answers" &&
              Code(await Ans(a, E, "cu", new() { [q1] = "YES", [EC + ":q1"] = "x" })) == "answers", "YES/NO以外・使用停止・未知・他イベントの設問は400 answers");
        Check(s0 == await AnswerChecks.AState(h), "回答の不備では何も書かない");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "2026-10-25T14:59:59.000Z")));
        var late = await Ans(a, E, "cu", new() { [q1] = "YES" }, Note);
        var lateNpAdm = await Ans(adm, E, "cu", new() { [q1] = "YES" }, Note);
        Check(late.Code == 409 && Code(late) == "commentClosed" && lateNpAdm.Code == 409 && Code(lateNpAdm) == "notParticipant" && s0 == await AnswerChecks.AState(h), "コメント期限後は409 commentClosed で何も書かない（管理者は期限の例外のため参加者の判定へ進む）");
        Check((await Ans(a, E, "cu", new() { [q1] = "YES" })).Code == 200, "回答だけの更新はコメント期限を過ぎても可能");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "2026-12-01T10:00:00.000Z")));
        await Setup();
        await h.Db(async d => { d.EventSpectators.Add(new EventSpectator { EventId = E, UserId = uadm.Id, RegisteredAt = "2026-10-26T00:00:00.000Z", RegisteredBy = uadm.Id }); await d.SaveChangesAsync(); });
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "2026-10-25T14:59:59.000Z")));
        var admLate = await Ans(adm, E, "cu", new() { [q1] = "YES" }, Note);
        Check(admLate.Code == 200 && admLate.Json().GetProperty("commentPosted").GetBoolean(), "全体管理者（観覧者）はコメント期限後も投稿できる");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "2026-12-01T10:00:00.000Z")));

        // ---- 人数上限は問わない ----
        await h.Db(async d =>
        {
            d.EventQuestions.Add(new EventQuestion { Id = EC + ":q1", EventId = EC, Text = "合成の設問", Type = "Text", Required = false, SortOrder = 1 });
            d.EventSpectators.Add(new EventSpectator { EventId = EC, UserId = ub.Id, RegisteredAt = "2026-10-26T00:00:00.000Z", RegisteredBy = ub.Id });
            await d.SaveChangesAsync();
        });
        await ReleaseChecks.Assign(h, Sl(EC, "s1", "gt"), ua, EC + ":cu");
        Check((await Ans(b, EC, "cu", new() { [EC + ":q1"] = "上限超過の観覧者" })).Code == 200, "人数上限を超えている参加者（観覧者）も更新できる");

        // ---- 途中失敗は全体を巻き戻す ----
        foreach (var (trigger, table, when) in new[] { ("fail_ao_aud", "Audits", "NEW.Action = 'EventAnswersUpdated'"), ("fail_ao_cm", "EventComments", "1=1"), ("fail_ao_op", "RegistrationOperations", "NEW.Kind = 'Answers'"), ("fail_ao_ans", "EventQuestionAnswers", "1=1"), ("fail_ao_cma", "Audits", "NEW.Action = 'CommentCreated'") })
        {
            await Setup();
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE INSERT ON {table} WHEN {when} BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
            before = await AnswerChecks.AState(h);
            var failed = await Ans(a, E, "cu", new() { [q1] = "YES", [q2] = Secret }, Note);
            Check(failed.Code == 500 && NoStore(failed) && !failed.Body.Contains("forced") && !failed.Body.Contains(table) && !failed.Body.Contains(Secret) && before == await AnswerChecks.AState(h), "途中失敗（" + trigger + "）は500（詳細なし）で、回答・コメント・監査・操作記録を全体で巻き戻す");
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        Check((await Ans(a, E, "cu", new() { [q1] = "YES" })).Code == 200, "（後始末）失敗の原因を除けば更新できる");

        // ---- 保存データを判定できない場合は422 ----
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E)).OpensAt = "2027-01-01T00:00:00.000Z"; await d.SaveChangesAsync(); });
        before = await AnswerChecks.AState(h);
        var bad = await Ans(a, E, "cu", new() { [q1] = "YES" });
        Check(bad.Code == 422 && NoStore(bad) && before == await AnswerChecks.AState(h), "保存済みデータが判定不能なら422で何も書かない");
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E)).OpensAt = null; await d.SaveChangesAsync(); });

        // ---- 本文上限：50件×2000文字（日本語）が収まり、超過は413 ----
        const string EB = "ao-big";
        await SeedEvent(h, EB, active: "cu");
        await h.Db(async d =>
        {
            for (var i = 0; i < 50; i++) d.EventQuestions.Add(new EventQuestion { Id = EB + ":q" + i.ToString("D2"), EventId = EB, Text = "合成の設問", Type = "Text", Required = false, SortOrder = i });
            await d.SaveChangesAsync();
        });
        Check((await Reg(a, EB, "cu", [Sl(EB, "s1", "gt")])).Code == 200, "（準備）本文上限の検査用に演奏者になる");
        var big = Enumerable.Range(0, 50).ToDictionary(i => EB + ":q" + i.ToString("D2"), i => (object?)new string('あ', 2000));
        var bigJson = JsonSerializer.Serialize(new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["phaseId"] = EB + ":cu", ["answers"] = big, ["comment"] = new string('あ', 2000) },
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }); // ブラウザーのJSON.stringifyと同じ（非ASCIIをそのままUTF-8で送る）
        var bigBytes = System.Text.Encoding.UTF8.GetByteCount(bigJson);
        var bigR = await ARaw(a, EB, bigJson);
        Check(bigBytes > 300_000 && bigBytes < EventEntryEndpoints.BodyLimit && bigR.Code == 200 && bigR.Json().GetProperty("answersSaved").GetInt32() == 50, "50件×2000文字の回答と最大のコメントを同じ要求で受け付ける（約" + bigBytes / 1024 + "KiB。上限未満）");
        var tooBig = await ARaw(a, EB, $"{{\"operationId\":\"{Guid.NewGuid()}\",\"phaseId\":\"{EB}:cu\",\"answers\":{{\"{new string('x', EventEntryEndpoints.BodyLimit)}\":\"x\"}}}}");
        Check(tooBig.Code == 413 && NoStore(tooBig), "本文が上限（BodyLimit）を超えれば413");

        // ---- 流量（ユーザー別） ----
        await using (var limited = await Harness.StartAsync(o => o.AnswersUserPermitLimit = 2))
        {
            var u = await limited.SeedUser("ao-lim"); var v = await limited.SeedUser("ao-lim2");
            await SeedEvent(limited, "ao-l", active: "cu");
            var (lc, _) = await limited.Login(u); var (lc2, _) = await limited.Login(v);
            Check((await Reg(lc, "ao-l", "cu", [Sl("ao-l", "s1", "gt")])).Code == 200 && (await Reg(lc2, "ao-l", "cu", [Sl("ao-l", "s2", "gt")])).Code == 200, "（準備）演奏者になる");
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await Ans(lc, "ao-l", "cu"); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 200 && codes.Skip(2).All(x => x == 429) && NoStore(last!), "ユーザー別の流量制限（3回目から429・no-store）");
            Check((await Ans(lc2, "ao-l", "cu")).Code == 200 && await limited.Db(async d => await d.RegistrationOperations.CountAsync(x => x.Kind == "Answers")) == 3, "制限は他の利用者へ及ばず、429の要求は何も書かない");
        }
        Check(!h.Logs.Text.Contains("example.invalid") && !h.Logs.Text.Contains(Secret) && !h.Logs.Text.Contains(Note), "回答だけの更新の検査でもログへメール・回答・コメントを出さない");
    }
}
