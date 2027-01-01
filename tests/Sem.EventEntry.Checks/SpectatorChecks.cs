#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;

/// <summary>
/// 観覧申込みAPI（POST /api/ui/events/{id}/spectator。WP16 PR①）の検査。実HTTP経路・合成DB・偽の時計。
/// 同時実行（最後の人数枠・同一本人・同じ操作番号）は ConcurrencyChecks.cs。
/// </summary>
static class SpectatorChecks
{
    const string Secret = "SENTINEL-SPECTATE-ANSWER-3e8a", Note = "SENTINEL-SPECTATE-COMMENT-71c4";

    internal static string SPath(string id) => $"/api/ui/events/{id}/spectator";

    internal static Task<Resp> Spec(Client c, string e, string phase, Dictionary<string, object?>? answers = null, string? comment = null, string? op = null)
    {
        var body = new Dictionary<string, object?> { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["phaseId"] = e + ":" + phase, ["answers"] = answers ?? new Dictionary<string, object?>() };
        if (comment is not null) body["comment"] = comment;
        return c.Post(SPath(e), body);
    }

    static Task<Resp> SRaw(Client c, string e, string json) => c.Send(HttpMethod.Post, SPath(e), json);

    static string Keys(Resp r) => string.Join(",", r.Json().EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        var ua = await h.SeedUser("sp-a", "合成 アルファ"); var ub = await h.SeedUser("sp-b", "合成 ブラボー"); var uc = await h.SeedUser("sp-c", "合成 チャーリー");
        var uadm = await h.SeedUser("sp-adm", "合成 全体管理者", admin: true);
        const string E = "sp1", EH = "sp-h", EQ = "sp-q", EC = "sp-cap";
        await SeedEvent(h, E, active: "c0");  // 曲数上限0（演奏登録は受け付けないが、観覧は受け付ける）
        await SeedEvent(h, EH, active: "hidden");
        await SeedEvent(h, EQ, active: "cu");
        await SeedEvent(h, EC, capacity: 1, active: "cu", songs: 3, slotDefs: ["gt"]);
        var q1 = EQ + ":q1"; var q2 = EQ + ":q2";
        await h.Db(async d =>
        {
            EventQuestion Q(string n, string type, bool required, bool disabled = false) =>
                new() { Id = EQ + ":" + n, EventId = EQ, Text = "合成の設問 " + n, Type = type, Required = required, Disabled = disabled, SortOrder = int.Parse(n[1..]) };
            d.EventQuestions.AddRange(Q("q1", "YesNo", true), Q("q2", "Text", false), Q("q3", "Text", false, disabled: true));
            await d.SaveChangesAsync();
        });
        var anon = h.NewClient();
        var (a, _) = await h.Login(ua); var (b, _) = await h.Login(ub); var (c, _) = await h.Login(uc); var (adm, _) = await h.Login(uadm);
        foreach (var x in new[] { a, b, c, adm }) await x.Csrf();

        // ---- 認証・権限（入力検査より先） ----
        var s0 = await AnswerChecks.AState(h);
        var anonR = await Spec(anon, E, "c0");
        Check(anonR.Code == 401 && NoStore(anonR) && (await SRaw(anon, "nonexistent", "{}")).Code == 401, "未認証は401・no-store（入力検査・存在確認より先）");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{ua.Id}"); limited.ResetCsrf();
            Check((await Spec(limited, E, "c0")).Code == 403 && (await SRaw(limited, E, "{}")).Code == 403, "限定Cookie(" + kind + ")は403");
        }
        var dis = await h.SeedUser("sp-dis"); var (cd, _) = await h.Login(dis);
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false; await d.SaveChangesAsync(); });
        Check((await Spec(cd, E, "c0")).Code == 401, "停止中の利用者は401");
        var unknown = await Spec(a, "nonexistent", "c0"); var hidden = await Spec(a, EH, "hidden");
        var unknownBad = await SRaw(a, "nonexistent", "{}"); var hiddenBad = await SRaw(a, EH, "{}");
        Check(unknown.Code == 404 && hidden.Code == 404 && unknown.Body == hidden.Body && unknown.Headers == hidden.Headers && NoStore(unknown) &&
              unknownBad.Code == 404 && hiddenBad.Code == 404 && unknownBad.Body == unknown.Body, "不明なイベントとHidden非管理者は同じ本文・ヘッダーの404（入力検査より先）");
        var hidAdm = await Spec(adm, EH, "hidden");
        Check(hidAdm.Code == 409 && Code(hidAdm) == "phaseClosed", "全体管理者はHiddenでも404にならない（受付なしの409）");
        Check(s0 == await AnswerChecks.AState(h), "権限エラーでは何も書かない");

        // ---- 境界・入力検査（400） ----
        var op = Guid.NewGuid().ToString();
        Check((await a.Send(HttpMethod.Post, SPath(E) + "?x=1", $"{{\"operationId\":\"{op}\",\"phaseId\":\"x\",\"answers\":{{}}}}")).Code == 400, "クエリ文字列は400");
        Check((await a.Send(HttpMethod.Post, SPath(E), "{}", origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await a.Send(HttpMethod.Post, SPath(E), "{}", contentType: "text/plain")).Code == 415, "application/json以外は415");
        string In(string raw) { var r = SRaw(a, E, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        string Body(string? opv = null, string phase = "\"sp1:c0\"", string? answers = "{}", string? comment = null) =>
            "{" + $"\"operationId\":{opv ?? "\"" + op + "\""}," + $"\"phaseId\":{phase}" + (answers is null ? "" : ",\"answers\":" + answers) + (comment is null ? "" : ",\"comment\":" + comment) + "}";
        Check(In("not json") == "400:body" && In("[]") == "400:body" && In("{}") == "400:body", "JSONでない・オブジェクトでない・空は400 body");
        Check(In(Body(answers: null)) == "400:body", "answers の欠落は400 body（必須。設問が無くても {} を送る）");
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

        // ---- 成功（MaxPicks=0のカスタムフェーズ。回答・コメントなし） ----
        var op1 = Guid.NewGuid().ToString();
        var ok = await Spec(a, E, "c0", op: op1);
        var j = ok.Json();
        Check(ok.Code == 200 && NoStore(ok) && Keys(ok) == "answersSaved,commentPosted,operationId,status" && j.GetProperty("status").GetString() == "registered" &&
              j.GetProperty("operationId").GetString() == op1 && j.GetProperty("answersSaved").GetInt32() == 0 && !j.GetProperty("commentPosted").GetBoolean(), "MaxPicks=0のカスタムフェーズで観覧申込みが200（応答は固定の4項目）");
        Check(!ok.Body.Contains(ua.Id) && !ok.Body.Contains("アルファ") && !ok.Body.Contains("example.invalid"), "応答に名前・ID・メールを含めない");
        var sp = await h.Db(async d => await d.EventSpectators.AsNoTracking().Where(x => x.EventId == E).ToListAsync());
        var opRow = await h.Db(async d => await d.RegistrationOperations.AsNoTracking().SingleAsync());
        var audits = await h.Db(async d => await d.Audits.AsNoTracking().ToListAsync());
        var ps = await h.Db(async d => await d.EventParticipantStates.AsNoTracking().SingleAsync(x => x.EventId == E));
        Check(sp.Count == 1 && sp[0].UserId == ua.Id && sp[0].RegisteredBy == ua.Id, "EventSpectators へ本人の1行だけ追加する");
        Check(opRow.Kind == "Spectate" && opRow.Reason == "" && opRow.ResultJson == "[]" && opRow.ActorId == ua.Id && opRow.SubjectId == ua.Id && opRow.EventId == E && opRow.PhaseId == E + ":c0" && opRow.Id.StartsWith("spe:"), "操作記録は Kind=Spectate・Reason空・結果空配列");
        Check(audits.Count == 1 && audits[0].Action == EventEntryService.SpectatorAction && audits[0].EntityId == E && audits[0].ActorId == ua.Id && ps.UserId == ua.Id && ps.RowVersion == 1, "監査は SpectatorRegistered（EntityId=イベントID）1件・参加状態の版を進める");
        Check(await h.Db(async d => await d.BusinessNotifications.CountAsync()) == 0 && await h.Db(async d => await d.SongParts.CountAsync(x => x.AssignedUserId != null)) == 0, "通知は書かず、演奏の枠も変えない");
        var detail = await a.Get($"/api/ui/events/{E}");
        Check(detail.Code == 200 && detail.Json().GetProperty("selfState").GetString() == "spectator", "詳細の本人の状態が spectator になる");

        // ---- 冪等・再申込み ----
        var before = await AnswerChecks.AState(h);
        var replay = await Spec(a, E, "c0", op: op1);
        Check(replay.Code == 200 && Keys(replay) == "answersSaved,commentPosted,operationId,status" && before == await AnswerChecks.AState(h), "同じ操作番号・同じ内容の再送は同じ200で、何も書かない");
        var reuse = await Spec(a, E, "c0", comment: "別の内容のコメント", op: op1);
        var reuseOther = await Spec(b, E, "c0", op: op1);
        Check(reuse.Code == 409 && Code(reuse) == "operationId" && reuseOther.Code == 200, "別内容の同じ操作番号は409 operationId（他の利用者の同じ番号は別の操作）");
        await h.Db(async d => await d.EventSpectators.Where(x => x.UserId == ub.Id).ExecuteDeleteAsync());
        await h.Db(async d => { await d.RegistrationMailItems.Where(x => x.UserId == ub.Id).ExecuteDeleteAsync(); await d.RegistrationOperations.Where(x => x.ActorId == ub.Id).ExecuteDeleteAsync(); await d.Audits.Where(x => x.ActorId == ub.Id).ExecuteDeleteAsync(); await d.EventParticipantStates.Where(x => x.UserId == ub.Id).ExecuteDeleteAsync(); });
        before = await AnswerChecks.AState(h);
        var again = await Spec(a, E, "c0");
        Check(again.Code == 409 && Code(again) == "already" && NoStore(again) && before == await AnswerChecks.AState(h), "申込み済みの再申込み（新しい操作番号）は409 already で何も書かない");
        await AnswerChecks.Wipe(h);

        // ---- フェーズ ----
        var wrong = await c.Post(SPath(E), new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["phaseId"] = E + ":cu", ["answers"] = new { } });
        Check(wrong.Code == 409 && Code(wrong) == "phaseChanged" && wrong.Json().GetProperty("currentPhaseId").GetString() == E + ":c0", "有効フェーズと違えば409 phaseChanged（現在のフェーズIDを返す）");
        await Activate(h, E, "view");
        var closed = await Spec(c, E, "view");
        Check(closed.Code == 409 && Code(closed) == "phaseClosed" && closed.Json().GetProperty("error").GetString()!.Contains("観覧"), "Custom以外のフェーズは409 phaseClosed（観覧の文言）");
        await Activate(h, E, "c1");
        Check((await Spec(c, E, "c1")).Code == 200, "曲数上限のあるカスタムフェーズでも観覧できる");
        await AnswerChecks.Wipe(h);

        // ---- 演奏者は409 performer（演奏→観覧の切替は不可）。観覧→演奏の切替は登録APIが行う ----
        await Activate(h, E, "cu");
        Check((await Reg(b, E, "cu", [Sl(E, "s1", "gt")])).Code == 200, "（準備）演奏者になる");
        before = await AnswerChecks.AState(h);
        var perf = await Spec(b, E, "cu");
        Check(perf.Code == 409 && Code(perf) == "performer" && before == await AnswerChecks.AState(h), "演奏者は409 performer で何も書かない");
        Check((await Spec(c, E, "cu")).Code == 200, "（準備）観覧者になる");
        var conv = await Reg(c, E, "cu", [Sl(E, "s2", "gt")]);
        Check(conv.Code == 200 && conv.Json().GetProperty("spectatorConverted").GetBoolean() && await h.Db(async d => await d.EventSpectators.CountAsync(x => x.UserId == uc.Id)) == 0, "観覧→演奏は登録APIが行い、観覧が解除される");
        await AnswerChecks.Wipe(h);

        // ---- 回答・コメント（登録と共通の検査・保存） ----
        s0 = await AnswerChecks.AState(h);
        var noReq = await Spec(a, EQ, "cu");
        Check(noReq.Code == 400 && Code(noReq) == "answers", "必須の設問が空なら400 answers");
        Check(Code(await Spec(a, EQ, "cu", new() { [q1] = "MAYBE" })) == "answers" && Code(await Spec(a, EQ, "cu", new() { [q1] = "YES", [EQ + ":q3"] = "x" })) == "answers" && Code(await Spec(a, EQ, "cu", new() { [q1] = "YES", [EQ + ":zz"] = "x" })) == "answers", "YES/NO以外・使用停止・未知の設問は400 answers");
        Check(s0 == await AnswerChecks.AState(h), "回答の不備では何も書かない");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == EQ).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "2026-10-25T14:59:59.000Z")));
        var late = await Spec(a, EQ, "cu", new() { [q1] = "YES" }, Note);
        Check(late.Code == 409 && Code(late) == "commentClosed" && s0 == await AnswerChecks.AState(h), "コメント期限後は409 commentClosed で何も書かない");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == EQ).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "2026-12-01T10:00:00.000Z")));
        var full = await Spec(a, EQ, "cu", new() { [q1] = "YES", [q2] = "  " + Secret + "  " }, "  " + Note + "  ");
        var answers = await h.Db(async d => await d.EventQuestionAnswers.AsNoTracking().Where(x => x.UserId == ua.Id).OrderBy(x => x.QuestionId).ToListAsync());
        var comments = await h.Db(async d => await d.EventComments.AsNoTracking().Where(x => x.EventId == EQ).ToListAsync());
        var qAudits = await h.Db(async d => await d.Audits.AsNoTracking().Select(x => x.Action).OrderBy(x => x).ToListAsync());
        Check(full.Code == 200 && full.Json().GetProperty("answersSaved").GetInt32() == 2 && full.Json().GetProperty("commentPosted").GetBoolean() && !full.Body.Contains(Secret) && !full.Body.Contains(Note), "回答とコメントを載せた観覧申込みは200（本文は返さない）");
        Check(answers.Count == 2 && answers[0].Value == "YES" && answers[1].Value == Secret && comments.Count == 1 && comments[0].Body == Note && comments[0].UserId == ua.Id, "回答はtrim済みで保存され、コメントは本人の投稿になる");
        Check(string.Join(",", qAudits) == "CommentCreated,EventAnswersUpdated,SpectatorRegistered" && !JsonSerializer.Serialize(await h.Db(async d => await d.Audits.AsNoTracking().ToListAsync())).Contains(Secret), "監査は事実（種類）だけで、回答・コメント本文を含まない");
        Check(!h.Logs.Text.Contains(Secret) && !h.Logs.Text.Contains(Note) && !h.Logs.Text.Contains("example.invalid"), "ログへ回答・コメント・メールを出さない");
        await AnswerChecks.Wipe(h);

        // ---- 人数上限（演奏＋観覧のユニーク人数） ----
        await h.Db(async d => { d.EventSpectators.Add(new EventSpectator { EventId = EC, UserId = ub.Id, RegisteredAt = "2026-10-26T00:00:00.000Z", RegisteredBy = ub.Id }); await d.SaveChangesAsync(); });
        before = await AnswerChecks.AState(h);
        var cap = await Spec(a, EC, "cu");
        Check(cap.Code == 409 && Code(cap) == "capacity" && before == await AnswerChecks.AState(h), "人数上限に達していれば409 capacity で何も書かない");
        await AnswerChecks.Wipe(h);

        // ---- 途中失敗は全体を巻き戻す ----
        foreach (var (trigger, table, when) in new[] { ("fail_sp_aud", "Audits", "NEW.Action = 'SpectatorRegistered'"), ("fail_sp_cm", "EventComments", "1=1"), ("fail_sp_op", "RegistrationOperations", "NEW.Kind = 'Spectate'"), ("fail_sp_row", "EventSpectators", "1=1") })
        {
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE INSERT ON {table} WHEN {when} BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
            before = await AnswerChecks.AState(h);
            var failed = await Spec(a, EQ, "cu", new() { [q1] = "YES", [q2] = Secret }, Note);
            Check(failed.Code == 500 && NoStore(failed) && !failed.Body.Contains("forced") && !failed.Body.Contains(table) && !failed.Body.Contains(Secret) && before == await AnswerChecks.AState(h), "途中失敗（" + table + "）は500（詳細なし）で、観覧・回答・コメントを全体で巻き戻す");
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        Check((await Spec(a, EQ, "cu", new() { [q1] = "YES" })).Code == 200, "（後始末）失敗の原因を除けば申し込める");
        await AnswerChecks.Wipe(h);

        // ---- 保存データを判定できない場合は422 ----
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E)).OpensAt = "2027-01-01T00:00:00.000Z"; await d.SaveChangesAsync(); });
        before = await AnswerChecks.AState(h);
        var bad = await Spec(a, E, "c1");
        Check(bad.Code == 422 && NoStore(bad) && before == await AnswerChecks.AState(h), "保存済みデータが判定不能なら422で何も書かない");
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E)).OpensAt = null; await d.SaveChangesAsync(); });

        // ---- 流量（ユーザー別） ----
        await using (var limited = await Harness.StartAsync(o => o.SpectateUserPermitLimit = 2))
        {
            var u = await limited.SeedUser("sp-lim"); var v = await limited.SeedUser("sp-lim2");
            await SeedEvent(limited, "sp-l", active: "c0");
            var (lc, _) = await limited.Login(u); var (lc2, _) = await limited.Login(v);
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await Spec(lc, "sp-l", "c0"); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 409 && codes.Skip(2).All(x => x == 429) && NoStore(last!), "ユーザー別の流量制限（3回目から429・no-store）");
            Check((await Spec(lc2, "sp-l", "c0")).Code == 200 && await limited.Db(async d => await d.RegistrationOperations.CountAsync()) == 2, "制限は他の利用者へ及ばず、429の要求は何も書かない");
        }
        Check(!h.Logs.Text.Contains("example.invalid"), "観覧申込みの検査でもログへメールを出さない");
    }
}
