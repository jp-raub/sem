#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;

/// <summary>
/// 本人によるコメント削除API（POST /api/ui/events/{id}/my-comment-deletions。WP17 PR⑦）の検査。実HTTP経路・合成DB・偽の時計。
/// 本人は自分のコメントだけを削除でき、他人のコメントは消えない（already）。権限は演奏登録・コメント投稿と同じ閲覧権限（不明・Hidden非管理者は同じ404）。
/// </summary>
static class OwnCommentDeleteChecks
{
    const string Note = "SENTINEL-OWN-COMMENT-DELETE-BODY-4c7a";

    static string OPath(string id) => $"/api/ui/events/{id}/my-comment-deletions";

    static Task<Resp> Own(Client c, string e, string commentId, string? op = null) =>
        c.Post(OPath(e), new Dictionary<string, object?> { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["commentId"] = commentId });

    static Task<Resp> ORaw(Client c, string e, string json) => c.Send(HttpMethod.Post, OPath(e), json);

    static string Keys(Resp r) => string.Join(",", r.Json().EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

    static string Status(Resp r) => r.Json().GetProperty("status").GetString() ?? "";

    static Task<List<string>> CommentIds(Harness h, string e) => h.Db(async d => await d.EventComments.AsNoTracking().Where(x => x.EventId == e).OrderBy(x => x.Id).Select(x => x.Id).ToListAsync());

    static Task<List<CommentOperation>> Ops(Harness h) => h.Db(async d => await d.CommentOperations.AsNoTracking().OrderBy(x => x.Id).ToListAsync());

    static async Task Wipe(Harness h)
    {
        await AnswerChecks.Wipe(h);
        await h.Db(async d => await d.CommentOperations.ExecuteDeleteAsync());
    }

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.OwnCommentDeleteUserPermitLimit = 1000; o.IpPermitLimit = 100000; });
        var ua = await h.SeedUser("oc-a", "合成 アルファ"); var ub = await h.SeedUser("oc-b", "合成 ブラボー"); var uev = await h.SeedUser("oc-ev", "合成 担当管理者");
        const string E = "oc1", E2 = "oc2", EH = "oc-h";
        await SeedEvent(h, E, active: "cu", admins: uev);
        await SeedEvent(h, E2, active: "cu");
        await SeedEvent(h, EH, active: "hidden", admins: uev);
        var anon = h.NewClient();
        var (a, _) = await h.Login(ua); var (b, _) = await h.Login(ub); var (ev, _) = await h.Login(uev);
        foreach (var x in new[] { a, b, ev }) await x.Csrf();
        var mine = await CommentDeleteChecks.SeedComment(h, E, ua, Note); var theirs = await CommentDeleteChecks.SeedComment(h, E, ub, "他人のコメント");
        await CommentDeleteChecks.SeedComment(h, E2, ua, "別イベントの自分のコメント");

        // ---- 認証・権限（入力検査より先） ----
        var s0 = await CommentChecks.CState(h);
        var anonR = await Own(anon, E, mine);
        Check(anonR.Code == 401 && NoStore(anonR) && (await ORaw(anon, "nonexistent", "{}")).Code == 401, "未認証は401・no-store");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{ua.Id}"); limited.ResetCsrf();
            Check((await Own(limited, E, mine)).Code == 403 && (await ORaw(limited, E, "{}")).Code == 403, "限定Cookie(" + kind + ")は403");
        }
        var unknown = await Own(a, "nonexistent", mine); var unknownBad = await ORaw(a, "nonexistent", "{}"); var hiddenPlain = await Own(a, EH, mine); var hiddenBad = await ORaw(a, EH, "{}");
        Check(unknown.Code == 404 && unknownBad.Code == 404 && hiddenPlain.Code == 404 && hiddenBad.Code == 404 && unknown.Body == hiddenPlain.Body && unknown.Body == unknownBad.Body && unknown.Body == hiddenBad.Body && NoStore(unknown), "不明なイベント・Hiddenを見られない利用者は同じ404（入力検査より先）");
        Check(s0 == await CommentChecks.CState(h) && (await CommentIds(h, E)).Count == 2, "権限エラーでは何も書かず、コメントも消えない");

        // ---- 境界・入力検査（400） ----
        var op = Guid.NewGuid().ToString();
        Check((await a.Send(HttpMethod.Post, OPath(E) + "?x=1", $"{{\"operationId\":\"{op}\",\"commentId\":\"{mine}\"}}")).Code == 400, "クエリ文字列は400");
        Check((await a.Send(HttpMethod.Post, OPath(E), "{}", origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await a.Send(HttpMethod.Post, OPath(E), "{}", contentType: "text/plain")).Code == 415, "application/json以外は415");
        string In(string raw) { var r = ORaw(a, E, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        Check(In("not json") == "400:body" && In("{}") == "400:body" && In($"{{\"commentId\":\"{mine}\"}}") == "400:body" && In($"{{\"operationId\":\"{op}\"}}") == "400:body", "JSONでない・空・項目の欠落は400 body");
        Check(In($"{{\"operationId\":\"{op}\",\"commentId\":\"{mine}\",\"body\":\"x\"}}") == "400:body", "余分な項目（本文など）は400 body");
        Check(In($"{{\"operationId\":\"abc\",\"commentId\":\"{mine}\"}}") == "400:operationId" && In($"{{\"operationId\":\"{op}\",\"commentId\":\"abc\"}}") == "400:commentId" && In($"{{\"operationId\":\"{op}\",\"commentId\":\"{Guid.Empty}\"}}") == "400:commentId", "operationId・commentId不正は項目別の400");
        Check(s0 == await CommentChecks.CState(h), "入力不正では何も書かない");

        // ---- 成功：本人（一般利用者）が自分のコメントを削除 ----
        var op1 = Guid.NewGuid().ToString();
        var ok = await Own(a, E, mine, op1);
        Check(ok.Code == 200 && NoStore(ok) && Keys(ok) == "operationId,status" && Status(ok) == "deleted" && ok.Json().GetProperty("operationId").GetString() == op1, "本人の削除が200 deleted（応答は operationId と status の2項目だけ）");
        Check(!ok.Body.Contains(Note) && !ok.Body.Contains(mine) && !ok.Body.Contains(ua.Id) && !ok.Body.Contains("アルファ"), "応答に本文・名前・コメントID・利用者IDを含めない");
        Check((await CommentIds(h, E)).SequenceEqual([theirs]) && (await CommentIds(h, E2)).Count == 1, "指定した自分のコメントだけが物理削除され、他人・他イベントのコメントは残る");
        var ops = await Ops(h);
        Check(ops.Count == 1 && ops[0].Id.StartsWith("cmo:") && ops[0].Kind == "Delete" && ops[0].ActorId == ua.Id && ops[0].EventId == E && ops[0].CommentId == mine && ops[0].RequestHash.Length == 64 && ops[0].RequestHash.All(Uri.IsHexDigit), "操作記録は Kind=Delete・cmo:・操作者・イベント・CommentId・64桁のハッシュ");
        var audits = await h.Db(async d => await d.Audits.AsNoTracking().ToListAsync());
        Check(audits.Count == 1 && audits[0].Action == "CommentOwnDeleted" && audits[0].EntityId == E && audits[0].ActorId == ua.Id && audits[0].Id.StartsWith("cmo:"), "監査は CommentOwnDeleted だけ（EntityId=イベントID）");
        Check(audits[0].Detail == "本人によるコメント1件の削除", "監査のDetailはサーバー組立の固定語彙だけ（本文・名前を書かない）");
        var dump = JsonSerializer.Serialize(audits) + JsonSerializer.Serialize(ops);
        Check(!dump.Contains(Note) && !dump.Contains("アルファ") && !dump.Contains("ブラボー") && !JsonSerializer.Serialize(audits).Contains(mine), "監査に本文・名前・コメントIDを含めず、操作記録にも本文・名前を残さない");
        Check(await h.Db(async d => await d.BusinessNotifications.CountAsync() + await d.RegistrationOperations.CountAsync() + await d.EventParticipantStates.CountAsync()) == 0, "通知・登録操作・参加状態は書かない");
        Check(EventAuditReader.ActionLabel("CommentOwnDeleted") == "コメント削除（本人）", "監査の表示名は「コメント削除（本人）」");
        var detail = await b.Get($"/api/ui/events/{E}");
        var listed = detail.Json().GetProperty("comments").EnumerateArray().ToList();
        Check(detail.Code == 200 && listed.Count == 1 && listed[0].GetProperty("id").GetString() == theirs && listed[0].GetProperty("isOwn").GetBoolean(), "削除直後のGETで comments から消え、ブラボー自身の画面では自分のコメントが isOwn=true");
        Check((await a.Get($"/api/ui/events/{E}")).Json().GetProperty("comments").EnumerateArray().All(x => !x.GetProperty("isOwn").GetBoolean()), "アルファの画面では他人のコメントは isOwn=false");
        Check(!h.Logs.Text.Contains(Note) && !h.Logs.Text.Contains("example.invalid") && !h.Logs.Text.Contains(mine), "ログへ本文・メール・コメントIDを出さない");

        // ---- 詳細の isOwn ----
        var mine2 = await CommentDeleteChecks.SeedComment(h, E, ua, "二つ目の自分のコメント");
        var d2 = (await a.Get($"/api/ui/events/{E}")).Json().GetProperty("comments").EnumerateArray().ToDictionary(x => x.GetProperty("id").GetString()!, x => x.GetProperty("isOwn").GetBoolean());
        Check(d2.Count == 2 && d2[mine2] && !d2[theirs], "詳細の comments[].isOwn は本人のコメントだけ true");

        // ---- 冪等 ----
        var beforeReplay = await CommentChecks.CState(h);
        var replay = await Own(a, E, mine, op1);
        Check(replay.Code == 200 && Status(replay) == "deleted" && beforeReplay == await CommentChecks.CState(h), "同じ操作番号・同じ内容の再送は同じ200（deleted）で、何も書かない");
        var reuse = await Own(a, E, mine2, op1);
        Check(reuse.Code == 409 && Code(reuse) == "operationId" && NoStore(reuse) && beforeReplay == await CommentChecks.CState(h) && (await CommentIds(h, E)).Contains(mine2), "別内容の同じ操作番号は409 operationId で何も書かず、コメントも消えない");
        var reuseOther = await Own(b, E, theirs, op1);
        Check(reuseOther.Code == 200 && Status(reuseOther) == "deleted" && (await Ops(h)).Count == 2 && !(await CommentIds(h, E)).Contains(theirs), "他の操作者の同じ操作番号は別の操作として扱われる（ブラボーが自分のコメントを削除）");
        await Wipe(h);

        // ---- 他人のコメント・存在しない・削除済み・他イベントは already（何も書かず、消さない） ----
        var mineA = await CommentDeleteChecks.SeedComment(h, E, ua); var bB = await CommentDeleteChecks.SeedComment(h, E, ub, "ブラボーのコメント"); var e2B = await CommentDeleteChecks.SeedComment(h, E2, ub, "別イベントのブラボー");
        s0 = await CommentChecks.CState(h);
        var other = await Own(a, E, bB); var missing = await Own(a, E, Guid.NewGuid().ToString()); var otherEvent = await Own(b, E, e2B);
        Check(new[] { other, missing, otherEvent }.All(r => r.Code == 200 && Keys(r) == "operationId,status" && Status(r) == "already"), "他人のコメント・存在しない・他イベントのコメントは200 already");
        Check(other.Body.Replace(other.Json().GetProperty("operationId").GetString()!, "") == missing.Body.Replace(missing.Json().GetProperty("operationId").GetString()!, ""), "他人のコメントと存在しないコメントを応答で区別しない");
        Check(s0 == await CommentChecks.CState(h) && (await CommentIds(h, E)).Contains(bB) && (await CommentIds(h, E2)).Contains(e2B), "already では何も書かず（操作記録・監査なし）、他人・他イベントのコメントは消えない");
        Check(Status(await Own(ev, E, mineA)) == "already" && (await CommentIds(h, E)).Contains(mineA), "管理者でもこのAPIでは他人のコメントを消さない（管理者削除は別API）");
        var upper = await Own(a, E, mineA.ToUpperInvariant());
        Check(Status(upper) == "deleted" && !(await CommentIds(h, E)).Contains(mineA), "大文字のGUIDも同じコメントとして扱う");
        Check(Status(await Own(a, E, mineA)) == "already", "削除済みは200 already");
        await Wipe(h);

        // ---- 管理者削除との共存 ----
        var both = await CommentDeleteChecks.SeedComment(h, E, ua);
        Check(Status(await Own(a, E, both)) == "deleted" && Status(await CommentDeleteChecks.Del(ev, E, both)) == "already", "本人が削除した後の管理者削除は already");
        await Wipe(h);

        // ---- 削除後に投稿の再送をしても作り直さない ----
        var opP = Guid.NewGuid().ToString();
        Check((await CommentChecks.Cmt(a, E, "再送の検査コメント", opP)).Code == 200, "（準備）コメントを投稿する");
        var posted = (await CommentIds(h, E)).Single();
        Check(Status(await Own(a, E, posted)) == "deleted", "（準備）本人が削除する");
        var afterDelete = await CommentChecks.CState(h);
        Check((await CommentChecks.Cmt(a, E, "再送の検査コメント", opP)).Code == 200 && (await CommentIds(h, E)).Count == 0 && afterDelete == await CommentChecks.CState(h), "削除後に投稿を再送しても、元の200を返してコメントを作り直さない");
        await Wipe(h);

        // ---- フェーズ・期限の制限なし ----
        foreach (var phase in new[] { "view", "c0", "p1" })
        {
            await Activate(h, E, phase);
            var cid = await CommentDeleteChecks.SeedComment(h, E, ua);
            Check(Status(await Own(a, E, cid)) == "deleted", "有効フェーズが " + phase + " でも本人は削除できる");
        }
        await Activate(h, E, "cu");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "2026-10-01T10:00:00.000Z")));
        Check(Status(await Own(a, E, await CommentDeleteChecks.SeedComment(h, E, ua))) == "deleted", "開催日を過ぎていても本人は削除できる（コメントの期限は見ない）");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "2026-12-01T10:00:00.000Z")));
        var hid = await CommentDeleteChecks.SeedComment(h, EH, ua);
        Check((await Own(a, EH, hid)).Code == 404 && (await CommentIds(h, EH)).Contains(hid) && Status(await Own(ev, EH, await CommentDeleteChecks.SeedComment(h, EH, uev))) == "deleted", "Hiddenのイベントは閲覧できない本人は404（管理者は自分のコメントを削除できる）");
        await Wipe(h);

        // ---- 途中失敗は全体を巻き戻す ----
        foreach (var (trigger, table, timing, when) in new[] { ("fail_oc_cm", "EventComments", "DELETE", "1=1"), ("fail_oc_op", "CommentOperations", "INSERT", "1=1"), ("fail_oc_aud", "Audits", "INSERT", "NEW.Action = 'CommentOwnDeleted'") })
        {
            var target = await CommentDeleteChecks.SeedComment(h, E, ua);
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE {timing} ON {table} WHEN {when} BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
            var snapshot = await CommentChecks.CState(h);
            var failed = await Own(a, E, target);
            Check(failed.Code == 500 && NoStore(failed) && !failed.Body.Contains("forced") && !failed.Body.Contains(table) && snapshot == await CommentChecks.CState(h) && (await CommentIds(h, E)).Contains(target),
                "途中失敗（" + trigger + "）は500（詳細なし）で、コメント削除・操作記録・監査を全体で巻き戻す");
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
            Check(Status(await Own(a, E, target)) == "deleted", "（後始末）失敗の原因を除けば削除できる");
        }
        await Wipe(h);

        // ---- 保存データを判定できない場合は422 ----
        var keep = await CommentDeleteChecks.SeedComment(h, E, ua);
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E)).OpensAt = "2027-01-01T00:00:00.000Z"; await d.SaveChangesAsync(); });
        s0 = await CommentChecks.CState(h);
        var bad = await Own(a, E, keep);
        Check(bad.Code == 422 && NoStore(bad) && s0 == await CommentChecks.CState(h) && (await CommentIds(h, E)).Contains(keep), "保存済みデータが判定不能なら422で何も書かない");
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E)).OpensAt = null; await d.SaveChangesAsync(); });
        await Wipe(h);

        // ---- 本文上限：4KiB ----
        var huge = $"{{\"operationId\":\"{Guid.NewGuid()}\",\"commentId\":\"{Guid.NewGuid()}\",\"x\":\"{new string('a', EventEntryEndpoints.CommentDeleteBodyLimit)}\"}}";
        var tooBig = await ORaw(a, E, huge);
        Check(tooBig.Code == 413 && NoStore(tooBig), "本文が4KiBを超えると413");

        // ---- 同時実行：同じ操作番号の並列は1回だけ書く／本人と管理者の同時削除は矛盾しない ----
        var cc = await CommentDeleteChecks.SeedComment(h, E, ua);
        var opC = Guid.NewGuid().ToString();
        var same = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Own(a, E, cc, opC)));
        Check(same.All(r => r.Code == 200 && Status(r) == "deleted") && (await Ops(h)).Count == 1 && (await h.Db(async d => await d.Audits.CountAsync())) == 1 && (await CommentIds(h, E)).Count == 0, "同じ操作番号の10並列は全て deleted で、1回だけ書く");
        await Wipe(h);
        var cd = await CommentDeleteChecks.SeedComment(h, E, ua);
        var mixed = await Task.WhenAll(Own(a, E, cd), CommentDeleteChecks.Del(ev, E, cd));
        Check(mixed.All(r => r.Code == 200) && mixed.Count(r => Status(r) == "deleted") == 1 && mixed.Count(r => Status(r) == "already") == 1 && (await Ops(h)).Count == 1, "本人と管理者の同時削除は deleted と already が1件ずつ（二重に書かない）");
        await Wipe(h);

        // ---- 流量（ユーザー別） ----
        await using (var limited = await Harness.StartAsync(o => o.OwnCommentDeleteUserPermitLimit = 2))
        {
            var u = await limited.SeedUser("oc-lim"); var v = await limited.SeedUser("oc-lim2");
            await SeedEvent(limited, "oc-l", active: "cu");
            var (lc, _) = await limited.Login(u); var (lc2, _) = await limited.Login(v);
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await Own(lc, "oc-l", Guid.NewGuid().ToString()); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 200 && codes.Skip(2).All(x => x == 429) && NoStore(last!), "ユーザー別の流量制限（3回目から429・no-store）");
            var target = await CommentDeleteChecks.SeedComment(limited, "oc-l", u);
            Check((await Own(lc, "oc-l", target)).Code == 429 && (await limited.Db(async d => await d.EventComments.CountAsync())) == 1, "429の要求は何も消さない");
            Check(Status(await Own(lc2, "oc-l", target)) == "already", "制限は他の利用者へ及ばない（他人のコメントは消えない）");
        }
        // ---- 投稿から10分（QRQ14）：10分ちょうどまでは本人が削除でき、1秒過ぎると409 commentDeleteExpired。管理者は期限なし ----
        await Wipe(h);
        var fresh = await CommentDeleteChecks.SeedComment(h, E, ua, createdAt: h.Clock.Now.AddMinutes(-10).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"));
        var stale = await CommentDeleteChecks.SeedComment(h, E, ua, createdAt: h.Clock.Now.AddMinutes(-10).AddSeconds(-1).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"));
        var before10 = await CommentChecks.CState(h);
        var tooLate = await Own(a, E, stale);
        Check(tooLate.Code == 409 && Code(tooLate) == "commentDeleteExpired" && NoStore(tooLate) && !tooLate.Body.Contains(stale) && before10 == await CommentChecks.CState(h) && (await CommentIds(h, E)).Contains(stale), "投稿から10分を過ぎた本人の削除は409 commentDeleteExpired。何も書かず、コメントは残る");
        var onTime = await Own(a, E, fresh);
        Check(onTime.Code == 200 && Status(onTime) == "deleted" && !(await CommentIds(h, E)).Contains(fresh), "投稿からちょうど10分までは、本人が削除できる");
        var byAdmin = await CommentDeleteChecks.Del(ev, E, stale);
        Check(byAdmin.Code == 200 && Status(byAdmin) == "deleted" && !(await CommentIds(h, E)).Contains(stale), "10分を過ぎたコメントも、管理者は削除できる（期限なし）");
        var staleOp = Guid.NewGuid().ToString(); var fresh2 = await CommentDeleteChecks.SeedComment(h, E, ua);
        Check(Status(await Own(a, E, fresh2, staleOp)) == "deleted", "再送の準備：10分以内の削除は成功する");
        h.Clock.Advance(TimeSpan.FromMinutes(11));
        Check(Status(await Own(a, E, fresh2, staleOp)) == "deleted", "同じ操作番号の再送は、10分を過ぎても保存済みの成功を返す");
        await Wipe(h);
        Check(!h.Logs.Text.Contains("example.invalid") && !h.Logs.Text.Contains(Note), "本人によるコメント削除の検査でもログへメール・本文を出さない");
    }
}
