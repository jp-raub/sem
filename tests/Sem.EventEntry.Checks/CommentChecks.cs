#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;

/// <summary>
/// コメントのみの投稿API（POST /api/ui/events/{id}/comments。WP17 PR③）の検査。実HTTP経路・合成DB・偽の時計。
/// ログイン済みで閲覧できる本人が、フェーズ・参加の有無を問わず、期限内（日本時間の開催日の終わりまで。管理者は期限なし）にコメントだけを投稿する。同時実行は ConcurrencyChecks.cs。
/// </summary>
static class CommentChecks
{
    const string Note = "SENTINEL-COMMENTONLY-BODY-4c8a";

    internal static string CPath(string id) => $"/api/ui/events/{id}/comments";

    internal static Task<Resp> Cmt(Client c, string e, string comment, string? op = null) =>
        c.Post(CPath(e), new Dictionary<string, object?> { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["comment"] = comment });

    static Task<Resp> CRaw(Client c, string e, string json) => c.Send(HttpMethod.Post, CPath(e), json);

    static string Keys(Resp r) => string.Join(",", r.Json().EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

    static Task<List<EventComment>> Comments(Harness h, string e) => h.Db(async d => await d.EventComments.AsNoTracking().Where(x => x.EventId == e).OrderBy(x => x.Id).ToListAsync());

    static Task<List<CommentOperation>> Ops(Harness h) => h.Db(async d => await d.CommentOperations.AsNoTracking().ToListAsync());

    /// <summary>コメント・操作記録・監査・登録に関わる行の指紋。</summary>
    internal static async Task<string> CState(Harness h) => await AnswerChecks.AState(h) + JsonSerializer.Serialize(await h.Db(async d => await d.CommentOperations.AsNoTracking().OrderBy(x => x.Id).ToListAsync()));

    /// <summary>枠・観覧・参加状態・登録操作の指紋（コメントのみの投稿が触れてはならない行）。</summary>
    static async Task<string> Participation(Harness h) => await h.Db(async d => JsonSerializer.Serialize(new object[]
    {
        await d.SongParts.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, x.AssignedUserId, x.PhaseId, x.RowVersion }).ToListAsync(),
        await d.EventSpectators.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.UserId).ToListAsync(),
        await d.EventParticipantStates.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.UserId).ToListAsync(),
        await d.RegistrationOperations.AsNoTracking().OrderBy(x => x.Id).ToListAsync()
    }));

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        var ua = await h.SeedUser("cm-a", "合成 アルファ"); var ub = await h.SeedUser("cm-b", "合成 ブラボー"); var uc = await h.SeedUser("cm-c", "合成 チャーリー");
        var uev = await h.SeedUser("cm-ev", "合成 担当管理者"); var uadm = await h.SeedUser("cm-adm", "合成 全体管理者", admin: true);
        const string E = "cm1", EH = "cm-h", EV = "cm-v";
        await SeedEvent(h, E, active: "cu", admins: uev);
        await SeedEvent(h, EH, active: "hidden");
        await SeedEvent(h, EV, active: "view", admins: uev);
        var anon = h.NewClient();
        var (a, _) = await h.Login(ua); var (b, _) = await h.Login(ub); var (c, _) = await h.Login(uc); var (ev, _) = await h.Login(uev); var (adm, _) = await h.Login(uadm);
        foreach (var x in new[] { a, b, c, ev, adm }) await x.Csrf();

        async Task Wipe() { await AnswerChecks.Wipe(h); await h.Db(async d => await d.CommentOperations.ExecuteDeleteAsync()); }

        // ---- 認証・権限（入力検査より先） ----
        var s0 = await CState(h);
        var anonR = await Cmt(anon, E, "コメントです");
        Check(anonR.Code == 401 && NoStore(anonR) && (await CRaw(anon, "nonexistent", "{}")).Code == 401, "未認証は401・no-store（入力検査・存在確認より先）");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{ua.Id}"); limited.ResetCsrf();
            Check((await Cmt(limited, E, "コメントです")).Code == 403 && (await CRaw(limited, E, "{}")).Code == 403, "限定Cookie(" + kind + ")は403");
        }
        var dis = await h.SeedUser("cm-dis"); var (cd, _) = await h.Login(dis);
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false; await d.SaveChangesAsync(); });
        Check((await Cmt(cd, E, "コメントです")).Code == 401, "停止中の利用者は401");
        var unknown = await Cmt(a, "nonexistent", "コメントです"); var hidden = await Cmt(c, EH, "コメントです");
        var unknownBad = await CRaw(a, "nonexistent", "{}"); var hiddenBad = await CRaw(c, EH, "{}");
        Check(unknown.Code == 404 && hidden.Code == 404 && unknown.Body == hidden.Body && unknown.Headers == hidden.Headers && NoStore(unknown) &&
              unknownBad.Code == 404 && hiddenBad.Code == 404 && unknownBad.Body == unknown.Body, "不明なイベントとHidden非管理者は同じ本文・ヘッダーの404（入力検査より先）");
        Check(s0 == await CState(h), "権限エラーでは何も書かない");

        // ---- 境界・入力検査（400） ----
        var op = Guid.NewGuid().ToString();
        Check((await a.Send(HttpMethod.Post, CPath(E) + "?x=1", $"{{\"operationId\":\"{op}\",\"comment\":\"abc\"}}")).Code == 400, "クエリ文字列は400");
        Check((await a.Send(HttpMethod.Post, CPath(E), "{}", origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await a.Send(HttpMethod.Post, CPath(E), "{}", contentType: "text/plain")).Code == 415, "application/json以外は415");
        string In(string raw) { var r = CRaw(a, E, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        string Body(string? opv = null, string? comment = "\"abc\"") => "{" + $"\"operationId\":{opv ?? "\"" + op + "\""}" + (comment is null ? "" : ",\"comment\":" + comment) + "}";
        Check(In("not json") == "400:body" && In("[]") == "400:body" && In("{}") == "400:body", "JSONでない・オブジェクトでない・空は400 body");
        Check(In(Body(comment: null)) == "400:body" && In("{\"comment\":\"abc\"}") == "400:body", "comment・operationId の欠落は400 body");
        Check(In(Body().Replace("}", ",\"extra\":1}")) == "400:body" && In(Body().Replace("}", ",\"phaseId\":\"x\"}")) == "400:body" && In(Body().Replace("}", ",\"answers\":{}}")) == "400:body", "余分な項目（phaseId・answers 含む）は400 body");
        Check(In(Body().Replace("{\"operationId\"", "{\"comment\":\"abc\",\"operationId\"")) == "400:body", "重複項目は400 body");
        foreach (var opv in new[] { "\"abc\"", "\"" + Guid.Empty + "\"", "123", "\"" + Guid.NewGuid().ToString("N") + "\"", "null" })
            Check(In(Body(opv)) == "400:operationId", "operationId不正は400 operationId");
        foreach (var cm in new[] { "5", "null", "\"\"", "\"ab\"", "\"   a  \"", "\"     \"", "\"\\n\\t \\r\"", "\"" + new string('あ', 2001) + "\"", "\"a\\u0001bcd\"", "\"\\ud800abc\"", "\"" + new string('a', 2001) + "\"", "\"😀😀\"" })
            Check(In(Body(comment: cm)) == "400:comment", "comment不正は400 comment " + cm[..Math.Min(8, cm.Length)]);
        Check(s0 == await CState(h), "入力不正では何も書かない");

        // ---- コードポイント数（絵文字は1文字）：境界の3と2000は通る ----
        var emoji3 = await Cmt(a, E, "😀😀😀");
        var emoji2000 = await Cmt(a, E, string.Concat(Enumerable.Repeat("😀", 2000)));
        var ascii2000 = await Cmt(a, E, new string('a', 2000));
        var padded = await Cmt(a, E, "  abc \n");
        Check(emoji3.Code == 200 && emoji2000.Code == 200 && ascii2000.Code == 200 && padded.Code == 200, "trim後3〜2000コードポイントは通る（絵文字は1文字、UTF-16では4000でも可）");
        var stored = await Comments(h, E);
        Check(stored.Count == 4 && stored.Any(x => x.Body == "abc") && stored.Any(x => x.Body == "😀😀😀"), "本文はtrimされて保存される");
        await Wipe();

        // ---- 成功（参加していない人。Customフェーズ） ----
        var op1 = Guid.NewGuid().ToString();
        var ok = await Cmt(a, E, "  " + Note + "  ", op1);
        var j = ok.Json();
        Check(ok.Code == 200 && NoStore(ok) && Keys(ok) == "operationId,status" && j.GetProperty("status").GetString() == "posted" && j.GetProperty("operationId").GetString() == op1, "非参加者のコメント投稿が200（応答は operationId と status の2項目だけ）");
        Check(!ok.Body.Contains(Note) && !ok.Body.Contains(ua.Id) && !ok.Body.Contains("アルファ") && !ok.Body.Contains("example.invalid"), "応答に本文・名前・ID・メールを含めない");
        var comments = await Comments(h, E);
        Check(comments.Count == 1 && comments[0].Body == Note && comments[0].UserId == ua.Id && comments[0].EventId == E, "コメントはtrim済みで本人の投稿として保存される");
        var ops = await Ops(h);
        Check(ops.Count == 1 && ops[0].Id.StartsWith("cmt:") && ops[0].Kind == "Post" && ops[0].ActorId == ua.Id && ops[0].EventId == E && ops[0].CommentId == comments[0].Id && ops[0].RequestHash.Length == 64 && ops[0].RequestHash.All(Uri.IsHexDigit), "操作記録は Kind=Post・本人・イベント・CommentId・64桁のハッシュ");
        var audits = await h.Db(async d => await d.Audits.AsNoTracking().ToListAsync());
        Check(audits.Count == 1 && audits[0].Action == "CommentCreated" && audits[0].EntityId == E && audits[0].ActorId == ua.Id && audits[0].Id.StartsWith("cmt:"), "監査は CommentCreated だけ（EntityId=イベントID）");
        var dump = JsonSerializer.Serialize(audits) + JsonSerializer.Serialize(ops);
        Check(!dump.Contains(Note) && !dump.Contains("アルファ"), "監査・操作記録に本文・名前を含めない");
        Check(await h.Db(async d => await d.RegistrationOperations.CountAsync() + await d.BusinessNotifications.CountAsync() + await d.EventQuestionAnswers.CountAsync() + await d.EventSpectators.CountAsync() + await d.EventParticipantStates.CountAsync() + await d.SongParts.CountAsync(x => x.AssignedUserId != null)) == 0, "枠・観覧・参加状態・回答・通知は書かない");
        var detail = await b.Get($"/api/ui/events/{E}");
        var listed = detail.Json().GetProperty("comments").EnumerateArray().ToList();
        Check(detail.Code == 200 && listed.Count == 1 && listed[0].GetProperty("body").GetString() == Note && listed[0].GetProperty("displayName").GetString() == "合成 アルファ", "保存直後のGETで comments に反映される");
        Check(!h.Logs.Text.Contains(Note) && !h.Logs.Text.Contains("example.invalid"), "ログへ本文・メールを出さない");

        // ---- 冪等 ----
        var beforeReplay = await CState(h);
        var replay = await Cmt(a, E, "  " + Note + "  ", op1);
        Check(replay.Code == 200 && Keys(replay) == "operationId,status" && replay.Json().GetProperty("operationId").GetString() == op1 && beforeReplay == await CState(h), "同じ操作番号・同じ内容（trim前の空白違いも同じ）の再送は同じ200で、何も書かない");
        var reuse = await Cmt(a, E, "別の内容のコメント", op1);
        Check(reuse.Code == 409 && Code(reuse) == "operationId" && NoStore(reuse) && beforeReplay == await CState(h), "別内容の同じ操作番号は409 operationId で何も書かない");
        var reuseOther = await Cmt(b, E, "  " + Note + "  ", op1);
        Check(reuseOther.Code == 200 && (await Comments(h, E)).Count == 2 && (await Ops(h)).Count == 2, "他の利用者の同じ操作番号は別の操作として投稿される");
        // コメントを直接削除してから同じ要求を再送しても作り直さない
        await h.Db(async d => await d.EventComments.Where(x => x.UserId == ua.Id).ExecuteDeleteAsync());
        var afterDelete = await CState(h);
        var again = await Cmt(a, E, "  " + Note + "  ", op1);
        Check(again.Code == 200 && afterDelete == await CState(h) && !(await Comments(h, E)).Any(x => x.UserId == ua.Id), "コメントが後で削除されていても、同じ内容の再送は元の200を返して作り直さない");
        // 期限を過ぎた後の再送も元の200
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "2026-10-25T14:59:59.000Z")));
        Check((await Cmt(a, E, "  " + Note + "  ", op1)).Code == 200 && afterDelete == await CState(h), "期限後の同じ内容の再送も元の200（何も書かない）");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "2026-12-01T10:00:00.000Z")));
        await Wipe();

        // ---- フェーズ・参加の有無を問わない ----
        foreach (var phase in new[] { "view", "c0", "p1", "hidden" })
        {
            await Activate(h, E, phase);
            var who = phase == "hidden" ? ev : a;
            var r = await Cmt(who, E, "フェーズ " + phase + " のコメント");
            Check(r.Code == 200, "有効フェーズが " + phase + " でも投稿できる" + (phase == "hidden" ? "（担当管理者）" : ""));
        }
        await Activate(h, E, "cu");
        var viewEv = await Cmt(c, EV, "観覧前のコメント");
        Check(viewEv.Code == 200 && (await Comments(h, EV)).Count == 1, "Viewフェーズのイベントでも非参加者が投稿できる");
        await Wipe();
        var perf = await Reg(a, E, "cu", [Sl(E, "s1", "gt")]); var spec = await SpectatorChecks.Spec(b, E, "cu");
        var regState = await Participation(h);
        Check(perf.Code == 200 && spec.Code == 200 && (await Cmt(a, E, "演奏者のコメント")).Code == 200 && (await Cmt(b, E, "観覧者のコメント")).Code == 200 && (await Cmt(c, E, "非参加者のコメント")).Code == 200, "演奏者・観覧者・非参加者のどれでも投稿できる");
        Check((await Comments(h, E)).Count == 3 && regState == await Participation(h), "投稿は枠・観覧・参加状態の版・登録操作を変えない");
        await AnswerChecks.Wipe(h); await h.Db(async d => await d.CommentOperations.ExecuteDeleteAsync());
        await h.Db(async d => { await d.Audits.ExecuteDeleteAsync(); await d.EventSpectators.ExecuteDeleteAsync(); await d.EventParticipantStates.ExecuteDeleteAsync(); });

        // ---- コメントの期限：日本時間の開催日の終わりまで。全体・担当管理者は例外 ----
        // 偽の時計は 2026-10-26T00:00Z（日本時間 2026-10-26 09:00）。
        async Task Scheduled(string e, string iso) => await h.Db(async d => await d.SessionEvents.Where(x => x.Id == e).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, iso)));
        await Scheduled(E, "2026-10-25T15:00:00.000Z"); // 日本時間 10-26 00:00（今日の始まり）
        Check((await Cmt(a, E, "期限内のコメント")).Code == 200, "日本時間の開催日が今日ならコメントできる");
        await Wipe();
        await Scheduled(E, "2026-10-26T14:59:59.000Z"); // 日本時間 10-26 23:59:59
        Check((await Cmt(a, E, "期限内のコメント")).Code == 200, "日本時間の開催日の終わり（23:59:59）まではコメントできる");
        await Wipe();
        await Scheduled(E, "2026-10-25T14:59:59.000Z"); // 日本時間 10-25 23:59:59（昨日の終わり）
        s0 = await CState(h);
        var late = await Cmt(a, E, "期限後のコメント");
        Check(late.Code == 409 && Code(late) == "commentClosed" && NoStore(late) && !late.Body.Contains("期限後のコメント") && s0 == await CState(h), "日本時間の開催日の翌日からは409 commentClosed で何も書かない");
        var lateAdm = await Cmt(adm, E, "全体管理者の期限後コメント"); var lateEv = await Cmt(ev, E, "担当管理者の期限後コメント");
        Check(lateAdm.Code == 200 && lateEv.Code == 200, "全体管理者・担当管理者は期限後も投稿できる");
        await Scheduled(E, "2026-12-01T10:00:00.000Z");
        await Wipe();
        await Scheduled("cm-h", "2026-10-25T14:59:59.000Z");
        await Activate(h, "cm-h", "cu");
        var notMine = await Cmt(ev, "cm-h", "担当外のイベントの期限後");
        Check(notMine.Code == 409 && Code(notMine) == "commentClosed", "担当管理者でも担当外のイベントは期限に従う");
        await Wipe();

        // ---- 途中失敗は全体を巻き戻す ----
        foreach (var (trigger, table, when) in new[] { ("fail_cm_cm", "EventComments", "1=1"), ("fail_cm_op", "CommentOperations", "1=1"), ("fail_cm_aud", "Audits", "NEW.Action = 'CommentCreated'") })
        {
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE INSERT ON {table} WHEN {when} BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
            var snapshot = await CState(h);
            var failed = await Cmt(a, E, Note);
            Check(failed.Code == 500 && NoStore(failed) && !failed.Body.Contains("forced") && !failed.Body.Contains(table) && !failed.Body.Contains(Note) && snapshot == await CState(h), "途中失敗（" + trigger + "）は500（詳細なし）で、コメント・操作記録・監査を全体で巻き戻す");
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
        }
        Check((await Cmt(a, E, Note)).Code == 200, "（後始末）失敗の原因を除けば投稿できる");
        await Wipe();

        // ---- 保存データを判定できない場合は422 ----
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E)).OpensAt = "2027-01-01T00:00:00.000Z"; await d.SaveChangesAsync(); });
        s0 = await CState(h);
        var bad = await Cmt(a, E, Note);
        Check(bad.Code == 422 && NoStore(bad) && !bad.Body.Contains(Note) && s0 == await CState(h), "保存済みデータが判定不能なら422で何も書かない");
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E)).OpensAt = null; await d.SaveChangesAsync(); });

        // ---- 本文上限：32KiB。2000文字（日本語）が収まり、超過は413 ----
        var maxBody = JsonSerializer.Serialize(new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["comment"] = new string('あ', 2000) });
        Check((await CRaw(a, E, maxBody)).Code == 200, "日本語2000文字のコメントは本文上限に収まる");
        var huge = JsonSerializer.Serialize(new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString(), ["comment"] = new string('a', EventEntryEndpoints.CommentBodyLimit) });
        var tooBig = await CRaw(a, E, huge);
        Check(tooBig.Code == 413 && NoStore(tooBig), "本文が32KiBを超えると413");
        await Wipe();

        // ---- 流量（ユーザー別） ----
        await using (var limited = await Harness.StartAsync(o => o.CommentUserPermitLimit = 2))
        {
            var u = await limited.SeedUser("cm-lim"); var v = await limited.SeedUser("cm-lim2");
            await SeedEvent(limited, "cm-l", active: "cu");
            var (lc, _) = await limited.Login(u); var (lc2, _) = await limited.Login(v);
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await Cmt(lc, "cm-l", "流量の検査コメント"); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 200 && codes.Skip(2).All(x => x == 429) && NoStore(last!), "ユーザー別の流量制限（3回目から429・no-store）");
            Check((await Cmt(lc2, "cm-l", "他の利用者のコメント")).Code == 200 && await limited.Db(async d => await d.EventComments.CountAsync()) == 3, "制限は他の利用者へ及ばず、429の要求は何も書かない");
        }
        Check(!h.Logs.Text.Contains("example.invalid") && !h.Logs.Text.Contains(Note), "コメントのみの投稿の検査でもログへメール・本文を出さない");
    }
}
