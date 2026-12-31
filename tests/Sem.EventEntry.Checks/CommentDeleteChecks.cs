#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;

/// <summary>
/// 管理者によるコメント削除API（POST /api/ui/events/{id}/comment-deletions。WP17 PR⑤）の検査。実HTTP経路・合成DB・偽の時計。
/// 全体管理者または担当管理者だけが削除でき、一般利用者・非担当・不明なイベントは同じ404（入力検査より先）。同時実行は ConcurrencyChecks.cs。
/// </summary>
static class CommentDeleteChecks
{
    const string Note = "SENTINEL-COMMENT-DELETE-BODY-9e1b";

    internal static string DPath(string id) => $"/api/ui/events/{id}/comment-deletions";

    internal static Task<Resp> Del(Client c, string e, string commentId, string? op = null) =>
        c.Post(DPath(e), new Dictionary<string, object?> { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["commentId"] = commentId });

    static Task<Resp> DRaw(Client c, string e, string json) => c.Send(HttpMethod.Post, DPath(e), json);

    static string Keys(Resp r) => string.Join(",", r.Json().EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

    internal static async Task<string> SeedComment(Harness h, string e, Seed user, string body = Note, string? id = null, string? createdAt = null)
    {
        id ??= Guid.NewGuid().ToString();
        await h.Db(async d => { d.EventComments.Add(new EventComment { Id = id, EventId = e, UserId = user.Id, Body = body, CreatedAt = createdAt ?? h.Clock.Now.AddMinutes(-1).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") }); await d.SaveChangesAsync(); });
        return id;
    }

    static Task<List<string>> CommentIds(Harness h, string e) => h.Db(async d => await d.EventComments.AsNoTracking().Where(x => x.EventId == e).OrderBy(x => x.Id).Select(x => x.Id).ToListAsync());

    static Task<List<CommentOperation>> Ops(Harness h) => h.Db(async d => await d.CommentOperations.AsNoTracking().OrderBy(x => x.Id).ToListAsync());

    static async Task Wipe(Harness h)
    {
        await AnswerChecks.Wipe(h);
        await h.Db(async d => await d.CommentOperations.ExecuteDeleteAsync());
    }

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        var ua = await h.SeedUser("cd-a", "合成 アルファ"); var ub = await h.SeedUser("cd-b", "合成 ブラボー");
        var uev = await h.SeedUser("cd-ev", "合成 担当管理者"); var uoth = await h.SeedUser("cd-oth", "合成 別イベントの管理者"); var uadm = await h.SeedUser("cd-adm", "合成 全体管理者", admin: true);
        const string E = "cd1", E2 = "cd2", EH = "cd-h";
        await SeedEvent(h, E, active: "cu", admins: uev);
        await SeedEvent(h, E2, active: "cu", admins: uoth);
        await SeedEvent(h, EH, active: "hidden", admins: uev);
        var anon = h.NewClient();
        var (a, _) = await h.Login(ua); var (b, _) = await h.Login(ub); var (ev, _) = await h.Login(uev); var (oth, _) = await h.Login(uoth); var (adm, _) = await h.Login(uadm);
        foreach (var x in new[] { a, b, ev, oth, adm }) await x.Csrf();

        var c1 = await SeedComment(h, E, ua); var c2 = await SeedComment(h, E, ub, "二つ目のコメント"); var cOther = await SeedComment(h, E2, ua, "別イベントのコメント");

        // ---- 認証・権限（入力検査より先） ----
        var s0 = await CommentChecks.CState(h);
        var anonR = await Del(anon, E, c1);
        Check(anonR.Code == 401 && NoStore(anonR) && (await DRaw(anon, "nonexistent", "{}")).Code == 401, "未認証は401・no-store（入力検査・存在確認より先）");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{uev.Id}"); limited.ResetCsrf();
            Check((await Del(limited, E, c1)).Code == 403 && (await DRaw(limited, E, "{}")).Code == 403, "限定Cookie(" + kind + ")は403");
        }
        var dis = await h.SeedUser("cd-dis", admin: true); var (cdis, _) = await h.Login(dis);
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false; await d.SaveChangesAsync(); });
        Check((await Del(cdis, E, c1)).Code == 401, "停止中の利用者は（全体管理者でも）401");
        var plain = await Del(a, E, c1); var foreign = await Del(oth, E, c1); var unknown = await Del(adm, "nonexistent", c1); var plainOwner = await Del(a, E, c1);
        var plainBad = await DRaw(a, E, "{}"); var foreignBad = await DRaw(oth, E, "{\"operationId\":1}"); var unknownBad = await DRaw(adm, "nonexistent", "{}");
        Check(plain.Code == 404 && foreign.Code == 404 && unknown.Code == 404 && plain.Body == foreign.Body && plain.Body == unknown.Body && plain.Headers == foreign.Headers && plain.Headers == unknown.Headers && NoStore(plain), "一般利用者（自分のコメントでも）・別イベントの担当管理者・不明なイベントは同じ本文・ヘッダーの404");
        Check(plainOwner.Code == 404 && plainBad.Code == 404 && plainBad.Body == plain.Body && foreignBad.Code == 404 && foreignBad.Body == plain.Body && unknownBad.Code == 404 && unknownBad.Body == plain.Body, "権限の確認は入力検査（400）より先に404");
        Check(s0 == await CommentChecks.CState(h) && (await CommentIds(h, E)).Count == 2, "権限エラーでは何も書かず、コメントも消えない");

        // ---- 境界・入力検査（400） ----
        var op = Guid.NewGuid().ToString();
        Check((await ev.Send(HttpMethod.Post, DPath(E) + "?x=1", $"{{\"operationId\":\"{op}\",\"commentId\":\"{c1}\"}}")).Code == 400, "クエリ文字列は400");
        Check((await ev.Send(HttpMethod.Post, DPath(E), "{}", origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await ev.Send(HttpMethod.Post, DPath(E), "{}", contentType: "text/plain")).Code == 415, "application/json以外は415");
        string In(string raw) { var r = DRaw(ev, E, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        string Body(string? opv = null, string? cid = null) => "{" + $"\"operationId\":{opv ?? "\"" + op + "\""}" + (cid is null ? "" : ",\"commentId\":" + cid) + "}";
        Check(In("not json") == "400:body" && In("[]") == "400:body" && In("{}") == "400:body" && In("null") == "400:body", "JSONでない・オブジェクトでない・空は400 body");
        Check(In(Body()) == "400:body" && In($"{{\"commentId\":\"{c1}\"}}") == "400:body", "commentId・operationId の欠落は400 body");
        Check(In(Body(cid: "\"" + c1 + "\"").Replace("}", ",\"extra\":1}")) == "400:body" && In(Body(cid: "\"" + c1 + "\"").Replace("}", ",\"reason\":\"理由\"}")) == "400:body", "余分な項目（理由を含む）は400 body");
        Check(In(Body(cid: "\"" + c1 + "\"").Replace("{\"operationId\"", "{\"commentId\":\"" + c1 + "\",\"operationId\"")) == "400:body", "重複項目は400 body");
        foreach (var opv in new[] { "\"abc\"", "\"" + Guid.Empty + "\"", "123", "\"" + Guid.NewGuid().ToString("N") + "\"", "null", "\"\\ud800\"" })
            Check(In(Body(opv, "\"" + c1 + "\"")) == "400:operationId", "operationId不正は400 operationId");
        foreach (var cid in new[] { "\"abc\"", "\"" + Guid.Empty + "\"", "123", "\"" + Guid.NewGuid().ToString("N") + "\"", "null", "\"\"", "\"" + c1 + "x\"", "\"\\ud800\"", "[]" })
            Check(In(Body(null, cid)) == "400:commentId", "commentId不正は400 commentId " + cid[..Math.Min(8, cid.Length)]);
        Check(s0 == await CommentChecks.CState(h), "入力不正では何も書かない");

        // ---- 成功：担当管理者（Customフェーズ） ----
        var op1 = Guid.NewGuid().ToString();
        var ok = await Del(ev, E, c1, op1);
        var j = ok.Json();
        Check(ok.Code == 200 && NoStore(ok) && Keys(ok) == "operationId,status" && j.GetProperty("status").GetString() == "deleted" && j.GetProperty("operationId").GetString() == op1, "担当管理者の削除が200 deleted（応答は operationId と status の2項目だけ）");
        Check(!ok.Body.Contains(Note) && !ok.Body.Contains(c1) && !ok.Body.Contains(ua.Id) && !ok.Body.Contains("アルファ") && !ok.Body.Contains("example.invalid"), "応答に本文・名前・コメントID・利用者IDを含めない");
        Check((await CommentIds(h, E)).SequenceEqual([c2]) && (await CommentIds(h, E2)).Count == 1, "指定したコメントだけが物理削除され、他のコメントは残る");
        var ops = await Ops(h);
        Check(ops.Count == 1 && ops[0].Id.StartsWith("cmd:") && ops[0].Kind == "Delete" && ops[0].ActorId == uev.Id && ops[0].EventId == E && ops[0].CommentId == c1 && ops[0].RequestHash.Length == 64 && ops[0].RequestHash.All(Uri.IsHexDigit), "操作記録は Kind=Delete・操作者・イベント・CommentId・64桁のハッシュ");
        var audits = await h.Db(async d => await d.Audits.AsNoTracking().ToListAsync());
        Check(audits.Count == 1 && audits[0].Action == "CommentDeleted" && audits[0].EntityId == E && audits[0].ActorId == uev.Id && audits[0].Id.StartsWith("cmd:"), "監査は CommentDeleted だけ（EntityId=イベントID）");
        Check(audits[0].Detail == "コメント1件の削除", "監査のDetailは固定語彙「コメント1件の削除」だけ（理由・本文・名前は書かない）");
        var dump = JsonSerializer.Serialize(audits) + JsonSerializer.Serialize(ops);
        Check(!dump.Contains(Note) && !dump.Contains("アルファ") && !dump.Contains(ua.Id) && !JsonSerializer.Serialize(audits).Contains(c1), "監査に本文・名前・利用者ID・コメントIDを含めず、操作記録にも本文・名前を残さない");
        Check(await h.Db(async d => await d.BusinessNotifications.CountAsync() + await d.RegistrationOperations.CountAsync() + await d.EventParticipantStates.CountAsync()) == 0, "通知・登録操作・参加状態は書かない");
        var detail = await b.Get($"/api/ui/events/{E}");
        var listed = detail.Json().GetProperty("comments").EnumerateArray().Select(x => x.GetProperty("id").GetString()).ToList();
        Check(detail.Code == 200 && listed.SequenceEqual([c2]), "削除直後のGETで comments から消える");
        Check(EventAuditReader.ActionLabel("CommentDeleted") == "コメント削除", "監査の表示名は「コメント削除」");
        Check(!h.Logs.Text.Contains(Note) && !h.Logs.Text.Contains("example.invalid") && !h.Logs.Text.Contains(c1), "ログへ本文・メール・コメントIDを出さない");

        // ---- 冪等 ----
        var beforeReplay = await CommentChecks.CState(h);
        var replay = await Del(ev, E, c1, op1);
        Check(replay.Code == 200 && Keys(replay) == "operationId,status" && replay.Json().GetProperty("status").GetString() == "deleted" && replay.Json().GetProperty("operationId").GetString() == op1 && beforeReplay == await CommentChecks.CState(h), "同じ操作番号・同じ内容の再送は同じ200（deleted）で、何も書かない");
        var reuse = await Del(ev, E, c2, op1);
        Check(reuse.Code == 409 && Code(reuse) == "operationId" && NoStore(reuse) && beforeReplay == await CommentChecks.CState(h) && (await CommentIds(h, E)).Count == 1, "別内容（別のコメントID）の同じ操作番号は409 operationId で何も書かず、コメントも消えない");
        var reuseOther = await Del(adm, E, c2, op1);
        Check(reuseOther.Code == 200 && reuseOther.Json().GetProperty("status").GetString() == "deleted" && (await CommentIds(h, E)).Count == 0 && (await Ops(h)).Count == 2, "他の操作者の同じ操作番号は別の操作として扱われる（全体管理者）");

        // ---- already：存在しない・削除済み・他イベントのコメント（何も書かない） ----
        s0 = await CommentChecks.CState(h);
        var missing = await Del(ev, E, Guid.NewGuid().ToString());
        var gone = await Del(ev, E, c1);
        var otherEvent = await Del(ev, E, cOther);
        Check(missing.Code == 200 && gone.Code == 200 && otherEvent.Code == 200 && new[] { missing, gone, otherEvent }.All(r => Keys(r) == "operationId,status" && r.Json().GetProperty("status").GetString() == "already"), "存在しない・削除済み・他イベントのコメントは200 already");
        Check(s0 == await CommentChecks.CState(h) && (await CommentIds(h, E2)).SequenceEqual([cOther]), "already では何も書かず（操作記録・監査なし）、他イベントのコメントは消えない");
        var upper = await SeedComment(h, E, ua, "大文字の指定");
        var upperR = await Del(ev, E, upper.ToUpperInvariant());
        Check(upperR.Code == 200 && upperR.Json().GetProperty("status").GetString() == "deleted" && !(await CommentIds(h, E)).Contains(upper), "大文字のGUIDも同じコメントとして扱う");
        Check((await Del(adm, E2, cOther)).Json().GetProperty("status").GetString() == "deleted", "全体管理者は担当でないイベントのコメントも削除できる");
        await Wipe(h);

        // ---- 削除後に投稿の再送・同じ削除要求の再送をしても作り直さない ----
        var opP = Guid.NewGuid().ToString();
        Check((await CommentChecks.Cmt(a, E, "再送の検査コメント", opP)).Code == 200, "（準備）コメントを投稿する");
        var posted = (await CommentIds(h, E)).Single();
        Check((await Del(ev, E, posted)).Json().GetProperty("status").GetString() == "deleted", "（準備）管理者が削除する");
        var afterDelete = await CommentChecks.CState(h);
        var repost = await CommentChecks.Cmt(a, E, "再送の検査コメント", opP);
        Check(repost.Code == 200 && (await CommentIds(h, E)).Count == 0 && afterDelete == await CommentChecks.CState(h), "削除後に投稿を再送しても、元の200を返してコメントを作り直さない");
        await Wipe(h);

        // ---- フェーズ・期限の制限なし（Hidden・View・期限後・全体管理者） ----
        foreach (var phase in new[] { "view", "c0", "p1", "hidden" })
        {
            await Activate(h, E, phase);
            var cid = await SeedComment(h, E, ua);
            var r = await Del(phase == "hidden" ? ev : adm, E, cid);
            Check(r.Code == 200 && r.Json().GetProperty("status").GetString() == "deleted", "有効フェーズが " + phase + " でも削除できる");
        }
        await Activate(h, E, "cu");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "2026-10-01T10:00:00.000Z")));
        var late = await SeedComment(h, E, ua);
        Check((await Del(ev, E, late)).Json().GetProperty("status").GetString() == "deleted", "開催日を過ぎていても削除できる（コメントの期限は見ない）");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "2026-12-01T10:00:00.000Z")));
        var hid = await SeedComment(h, EH, ua);
        Check((await Del(ev, EH, hid)).Code == 200 && (await Del(adm, EH, await SeedComment(h, EH, ua))).Code == 200 && (await Del(a, EH, hid)).Code == 404, "Hiddenのイベントでも管理者は削除でき、一般利用者は404");
        await Wipe(h);

        // ---- 途中失敗は全体を巻き戻す ----
        foreach (var (trigger, table, timing, when) in new[] { ("fail_cd_cm", "EventComments", "DELETE", "1=1"), ("fail_cd_op", "CommentOperations", "INSERT", "1=1"), ("fail_cd_aud", "Audits", "INSERT", "NEW.Action = 'CommentDeleted'") })
        {
            var target = await SeedComment(h, E, ua);
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE {timing} ON {table} WHEN {when} BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
            var snapshot = await CommentChecks.CState(h);
            var failed = await Del(ev, E, target);
            Check(failed.Code == 500 && NoStore(failed) && !failed.Body.Contains("forced") && !failed.Body.Contains(table) && !failed.Body.Contains(Note) && snapshot == await CommentChecks.CState(h) && (await CommentIds(h, E)).Contains(target),
                "途中失敗（" + trigger + "）は500（詳細なし）で、コメント削除・操作記録・監査を全体で巻き戻す");
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};"));
            Check((await Del(ev, E, target)).Json().GetProperty("status").GetString() == "deleted", "（後始末）失敗の原因を除けば削除できる");
        }
        await Wipe(h);

        // ---- 保存データを判定できない場合は422 ----
        var keep = await SeedComment(h, E, ua);
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E)).OpensAt = "2027-01-01T00:00:00.000Z"; await d.SaveChangesAsync(); });
        s0 = await CommentChecks.CState(h);
        var bad = await Del(ev, E, keep);
        Check(bad.Code == 422 && NoStore(bad) && !bad.Body.Contains(Note) && s0 == await CommentChecks.CState(h) && (await CommentIds(h, E)).Contains(keep), "保存済みデータが判定不能なら422で何も書かない");
        Check((await Del(a, E, keep)).Code == 404, "判定不能なイベントでも一般利用者は同じ404（管理者かどうかを漏らさない）");
        await h.Db(async d => { (await d.SessionEvents.SingleAsync(x => x.Id == E)).OpensAt = null; await d.SaveChangesAsync(); });
        await Wipe(h);

        // ---- 本文上限：4KiB ----
        var okId = await SeedComment(h, E, ua);
        Check((await Del(ev, E, okId)).Code == 200, "通常の要求は本文上限に収まる");
        var huge = $"{{\"operationId\":\"{Guid.NewGuid()}\",\"commentId\":\"{Guid.NewGuid()}\",\"x\":\"{new string('a', EventEntryEndpoints.CommentDeleteBodyLimit)}\"}}";
        var tooBig = await DRaw(ev, E, huge);
        Check(tooBig.Code == 413 && NoStore(tooBig), "本文が4KiBを超えると413");
        await Wipe(h);

        // ---- 流量（ユーザー別） ----
        await using (var limited = await Harness.StartAsync(o => o.CommentDeleteUserPermitLimit = 2))
        {
            var u = await limited.SeedUser("cd-lim", admin: true); var v = await limited.SeedUser("cd-lim2", admin: true);
            await SeedEvent(limited, "cd-l", active: "cu");
            var (lc, _) = await limited.Login(u); var (lc2, _) = await limited.Login(v);
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await Del(lc, "cd-l", Guid.NewGuid().ToString()); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 200 && codes.Skip(2).All(x => x == 429) && NoStore(last!), "ユーザー別の流量制限（3回目から429・no-store）");
            var target = await SeedComment(limited, "cd-l", u);
            Check((await Del(lc, "cd-l", target)).Code == 429 && (await limited.Db(async d => await d.EventComments.CountAsync())) == 1, "429の要求は何も消さない");
            Check((await Del(lc2, "cd-l", target)).Json().GetProperty("status").GetString() == "deleted", "制限は他の利用者へ及ばない");
        }
        Check(!h.Logs.Text.Contains("example.invalid") && !h.Logs.Text.Contains(Note), "コメント削除の検査でもログへメール・本文を出さない");
    }
}
