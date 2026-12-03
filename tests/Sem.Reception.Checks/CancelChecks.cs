using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using static Checks;
using static Seeds;

/// <summary>受付取消API（POST /api/ui/events/{id}/receptions/cancel。WP19 PR④）の補助。受付の作成・読取の記録は PR②③ の API で行う（実HTTP経路）。</summary>
static class CancelSeeds
{
    internal static string Path(string e) => $"/api/ui/events/{e}/receptions/cancel";
    internal static string Op() => Guid.NewGuid().ToString("D");

    internal static Task<Resp> Cancel(Client c, string e, string receptionId, long expected, string? op = null) =>
        c.Post(Path(e), new Dictionary<string, object?> { ["operationId"] = op ?? Op(), ["receptionId"] = receptionId, ["expectedVersion"] = expected });
    internal static Task<Resp> Raw(Client c, string e, string json) => c.Send(HttpMethod.Post, Path(e), json);

    /// <summary>手動受付を完了して receptionId を返す（PR③のAPI）。</summary>
    internal static async Task<string> Receive(Client c, string e, Seed who, long expected, string note = "")
    {
        var r = await CompleteSeeds.Manual(c, e, who, expected, note);
        if (r.Code != 200) throw new Exception("検査失敗: 受付の準備 " + r.Code);
        return r.Json().GetProperty("receptionId").GetString()!;
    }

    internal static async Task<string> ReceiveQr(Client c, string e, Seed who, string readId, long expected)
    {
        var r = await CompleteSeeds.Qr(c, e, who, readId, expected);
        if (r.Code != 200) throw new Exception("検査失敗: QR受付の準備 " + r.Code);
        return r.Json().GetProperty("receptionId").GetString()!;
    }

    /// <summary>取消に関わる行（受付・受付状態・操作記録・取消の監査・読取）の指紋。</summary>
    internal static async Task<string> Cancellation(Harness h) => await h.Db(async d => JsonSerializer.Serialize(new object[]
    {
        await d.EventReceptions.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.EventReceptionStates.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.UserId).ToListAsync(),
        await d.ReceptionOperations.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.EventQrReads.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.Audits.AsNoTracking().OrderBy(x => x.Id).ToListAsync()
    }));

    internal static async Task<string> Reads(Harness h) => await h.Db(async d => JsonSerializer.Serialize(await d.EventQrReads.AsNoTracking().OrderBy(x => x.Id).ToListAsync()));
}

/// <summary>
/// 受付取消API（WP19 PR④）の検査。実HTTP経路・合成DB・偽の時計。権限（同一404）・入力境界・冪等・取消済み（already）・各409・行と読取が残ること・
/// 取消後の再受付・一覧／履歴（PR⑤）への反映・強制失敗の全体巻戻し・メモ／トークンの非漏洩を確かめる。同時実行は CancelConcurrencyChecks.cs、流量制限は CancelLimitChecks.cs。
/// </summary>
static class CancelChecks
{
    const string Secret = "合成取消メモ秘匿-KQ4M";

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var pa = await h.SeedUser("xa", "合成 演奏者A"); var pb = await h.SeedUser("xb", "合成 演奏者B"); var pc = await h.SeedUser("xc", "合成 演奏者C"); var oth = await h.SeedUser("xo", "合成 別イベントの演奏者");
        var admin = await h.SeedUser("xadm", "合成 全体管理者", admin: true); var mgr = await h.SeedUser("xmgr", "合成 担当管理者"); var mgr2 = await h.SeedUser("xmgr2", "合成 別イベント担当"); var demo = await h.SeedUser("xdemo", "合成 担当を外される管理者");
        var np = await h.SeedUser("xnp", "合成 一般利用者");
        const string E = "cn1", E2 = "cn2";
        await SeedEvent(h, E, admins: [mgr, demo]); await SeedEvent(h, E2, admins: mgr2);
        await Assign(h, E, "s1", "gt", pa); await Assign(h, E, "s1", "vo", pb); await Assign(h, E, "s2", "gt", pc); await Assign(h, E2, "s1", "gt", oth);
        var anon = h.NewClient();
        var (a, _) = await h.Login(pa); var (b, _) = await h.Login(pb); var (n, _) = await h.Login(np); var (adm, _) = await h.Login(admin); var (mg, _) = await h.Login(mgr); var (mg2, _) = await h.Login(mgr2); var (dm, _) = await h.Login(demo);
        foreach (var x in new[] { a, b, n, adm, mg, mg2, dm }) await x.Csrf();
        var tokens = new List<string>(); var others = new List<string>();
        string T(string t) { tokens.Add(t); return t; }
        var tB = T(await ReadSeeds.Tok(b, E));
        var recA = await CancelSeeds.Receive(mg, E, pa, 0, Secret); var recC = await CancelSeeds.Receive(mg, E, pc, 0); var recO = await CancelSeeds.Receive(mg2, E2, oth, 0);
        var readB = await CompleteSeeds.Scan(mg, E, tB); var recB = await CancelSeeds.ReceiveQr(mg, E, pb, readB, 0);
        var s0 = await CancelSeeds.Cancellation(h);

        // ---- 認証（入力検査・存在確認より先） ------------------------------------------------------------------------
        var r401 = await CancelSeeds.Cancel(anon, E, recA, 1);
        Check(r401.Code == 401 && NoStore(r401) && (await CancelSeeds.Raw(anon, E, "{}")).Code == 401 && (await CancelSeeds.Cancel(anon, "nonexistent", recA, 1)).Code == 401, "未認証は401・no-store（入力検査・存在確認より先）");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{mgr.Id}"); limited.ResetCsrf();
            Check((await CancelSeeds.Cancel(limited, E, recA, 1)).Code == 403 && (await CancelSeeds.Raw(limited, E, "{}")).Code == 403, "限定Cookie(" + kind + ")は403（入力検査より先）");
        }
        var dis = await h.SeedUser("xdis", admin: true); var stampU = await h.SeedUser("xstamp", admin: true); var rev = await h.SeedUser("xrev", admin: true); var unc = await h.SeedUser("xunc", admin: true);
        var (cd, _) = await h.Login(dis); var (cs, _) = await h.Login(stampU); var (cr, rvSession) = await h.Login(rev); var (cu, _) = await h.Login(unc);
        await h.Db(async d =>
        {
            (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false;
            (await d.Users.SingleAsync(u => u.Id == unc.Id)).EmailConfirmed = false;
            (await d.Users.SingleAsync(u => u.Id == stampU.Id)).SecurityStamp = Guid.NewGuid().ToString("N");
            d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(rvSession), UserId = rev.Id, RevokedAt = "2026-10-26T00:00:00Z" });
            await d.SaveChangesAsync();
        });
        foreach (var (cl, label) in new[] { (cd, "停止中"), (cu, "メール未確認"), (cs, "SecurityStamp不一致"), (cr, "失効セッション") })
            Check((await CancelSeeds.Cancel(cl, E, recA, 1)).Code == 401, label + "の全体管理者は401");
        Check(s0 == await CancelSeeds.Cancellation(h), "認証エラーでは何も書かない");

        // ---- 権限：非担当・不明は区別できない同じ404 --------------------------------------------------------------------
        await h.Db(async d => await d.EventAdmins.Where(x => x.EventId == E && x.UserId == demo.Id).ExecuteDeleteAsync());
        var denied = new List<(string Label, Resp Good, Resp Bad)>();
        async Task Deny(string label, Client cl, string e) => denied.Add((label, await CancelSeeds.Cancel(cl, e, recA, 1), await CancelSeeds.Raw(cl, e, "{}")));
        await Deny("本人（非管理者の演奏者）", a, E); await Deny("一般利用者", n, E); await Deny("別イベントの担当管理者", mg2, E); await Deny("担当を外された管理者", dm, E);
        await Deny("不明なイベント（全体管理者）", adm, "nonexistent"); await Deny("長すぎるID（全体管理者）", adm, new string('x', 300)); await Deny("不明なイベント（担当管理者）", mg, "nonexistent");
        foreach (var x in denied)
        {
            Check(x.Good.Code == 404 && x.Bad.Code == 404 && NoStore(x.Good) && !x.Good.Body.Contains("\"code\""), x.Label + "は404（有効な本文・不正な本文とも・codeなし）");
            Check(x.Good.Body == denied[0].Good.Body && x.Bad.Body == denied[0].Good.Body && x.Good.Headers == denied[0].Good.Headers && x.Bad.Headers == denied[0].Good.Headers, x.Label + "の404は本文・ヘッダーが他と同一");
            others.Add(x.Good.Body);
        }
        Check(s0 == await CancelSeeds.Cancellation(h), "権限エラーでは何も書かない");

        // ---- 境界・入力検査（権限のある管理者） -------------------------------------------------------------------------
        string Body(string? op = null, string? rc = null, string ev = "1") => "{\"operationId\":\"" + (op ?? CancelSeeds.Op()) + "\",\"receptionId\":" + (rc ?? "\"" + recA + "\"") + ",\"expectedVersion\":" + ev + "}";
        var good = Body();
        Check((await mg.Send(HttpMethod.Post, CancelSeeds.Path(E) + "?x=1", good)).Code == 400, "クエリ文字列は400");
        Check((await mg.Send(HttpMethod.Put, CancelSeeds.Path(E), good)).Code is 404 or 405 && (await mg.Send(HttpMethod.Delete, CancelSeeds.Path(E), good)).Code is 404 or 405 && (await mg.Get(CancelSeeds.Path(E))).Code is 404 or 405, "GET・PUT・DELETEは受け付けない（受付行の削除経路がない）");
        Check((await mg.Send(HttpMethod.Post, CancelSeeds.Path(E), good, origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await mg.Send(HttpMethod.Post, CancelSeeds.Path(E), good, csrfHeader: false)).Code == 400, "CSRFなしは400");
        Check((await mg.Send(HttpMethod.Post, CancelSeeds.Path(E), good, contentType: "text/plain")).Code == 415, "application/json以外は415");
        var big = await CancelSeeds.Raw(mg, E, "{\"x\":\"" + new string('a', Sem.Web.Runtime.ReceptionCancelEndpoints.BodyLimit) + "\"}");
        Check(big.Code == 413 && NoStore(big), "本文が上限（1KiB）を超えれば413");
        string In(string raw) { var r = CancelSeeds.Raw(mg, E, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        var op = CancelSeeds.Op();
        foreach (var raw in new[] { "not json", "[]", "null", "{}", "\"x\"", good.Replace(",\"expectedVersion\":1", ""), good.Replace("\"expectedVersion\":1", "\"expectedVersion\":1,\"reason\":\"理由\""), good.Replace("\"expectedVersion\":1", "\"expectedVersion\":1,\"expectedVersion\":1"), "{\"\\ud800\":1}" })
            Check(In(raw) == "400:body", "余分（理由など）・欠落・重複・オブジェクト以外は400 body " + raw[..Math.Min(40, raw.Length)]);
        foreach (var v in new[] { "\"\"", "\"abc\"", "\"" + new string('a', 37) + "\"", "\"00000000-0000-0000-0000-000000000000\"", "\"" + op.Replace("-", "") + "\"", "1", "null", "true", "[]", "{}" })
            Check(In(Body(op: "x").Replace("\"x\"", v)) == "400:operationId", "operationId不正は400 " + v);
        foreach (var v in new[] { "\"\"", "\"abc\"", "\"" + new string('a', 37) + "\"", "\"00000000-0000-0000-0000-000000000000\"", "\"" + recA.Replace("-", "") + "\"", "1", "null", "true", "[]", "{}", "\"\\ud800\"" })
            Check(In(Body(rc: v)) == "400:receptionId", "receptionId不正は400 " + v);
        foreach (var v in new[] { "-1", "1.5", "\"1\"", "null", "true", "[]", "9007199254740993", "1e3x" })
            Check(In(Body(ev: v)) == "400:expectedVersion" || In(Body(ev: v)) == "400:body", "expectedVersion不正は400 " + v);
        Check(s0 == await CancelSeeds.Cancellation(h), "入力エラー（400）では何も書かない");

        // ---- 競合：receptionChanged／versionChanged（取消の前） ----------------------------------------------------------
        var rcOther = await CancelSeeds.Cancel(mg, E, recO, 1);   // 他イベントの受付
        var rcUnknown = await CancelSeeds.Cancel(mg, E, Guid.NewGuid().ToString("D"), 1); // 存在しない受付
        var rcAdmin = await CancelSeeds.Cancel(adm, E, recO, 1);  // 全体管理者でも他イベントの受付は取消せない
        foreach (var (label, resp) in new[] { ("他イベントの受付ID", rcOther), ("存在しない受付ID", rcUnknown), ("全体管理者が他イベントの受付ID", rcAdmin) })
        {
            Check(resp.Code == 409 && NoStore(resp) && Code(resp) == "receptionChanged" && resp.Body == rcOther.Body && !resp.Body.Contains(recO), label + "は409 receptionChanged（本文は同一・IDを含まない）");
            others.Add(resp.Body);
        }
        Check(s0 == await CancelSeeds.Cancellation(h) && !(await h.Db(async d => await d.EventReceptions.AnyAsync(x => x.Id == recO && x.CancelledAt != null))), "receptionChangedでは何も書かない（他イベントの受付も取消されない）");
        var vc0 = await CancelSeeds.Cancel(mg, E, recC, 0); var vc7 = await CancelSeeds.Cancel(mg, E, recC, 7);
        Check(vc0.Code == 409 && vc7.Code == 409 && Code(vc0) == "versionChanged" && NoStore(vc0) && vc0.Json().GetProperty("currentVersion").GetInt64() == 1 && vc7.Json().GetProperty("currentVersion").GetInt64() == 1 && s0 == await CancelSeeds.Cancellation(h), "版違いは409 versionChanged（currentVersion付き）・何も書かない");
        others.Add(vc0.Body);

        // ---- 取消の成功（手動の受付） -----------------------------------------------------------------------------------
        var before = await h.Db(async d => await d.EventReceptions.AsNoTracking().SingleAsync(x => x.Id == recA));
        var op1 = CancelSeeds.Op();
        var ok = await CancelSeeds.Cancel(mg, E, recA, 1, op1); var j = ok.Json();
        Check(ok.Code == 200 && NoStore(ok) && j.GetProperty("operationId").GetString() == op1 && j.GetProperty("receptionId").GetString() == recA && j.GetProperty("status").GetString() == "cancelled" && j.GetProperty("version").GetInt64() == 2, "担当管理者の取消は200・status:cancelled・版2");
        Check(!ok.Body.Contains(Secret) && !ok.Body.Contains("note") && !ok.Body.Contains("@") && !ok.Body.Contains("reason"), "応答にメモ・メール・理由を含まない");
        var after = await h.Db(async d => await d.EventReceptions.AsNoTracking().SingleAsync(x => x.Id == recA));
        Check(before.CancelledAt is null && before.CancelledBy is null && after.CancelledAt == "2026-10-26T00:00:00.000Z" && after.CancelledBy == mgr.Id, "EventReceptions：CancelledAt（時刻）とCancelledBy（取消した管理者）だけが入る");
        Check(after.Id == before.Id && after.EventId == before.EventId && after.UserId == before.UserId && after.At == before.At && after.ActorId == before.ActorId && after.Method == before.Method && after.Note == before.Note && after.ReadId == before.ReadId, "CancelledAt／CancelledBy以外の列（参加者・受付時刻・受付者・方法・メモ・読取）は変わらない");
        Check((await h.Db(async d => await d.EventReceptionStates.AsNoTracking().SingleAsync(x => x.UserId == pa.Id))).RowVersion == 2, "EventReceptionStates：版+1（条件付きUPDATE）");
        var opRow = await h.Db(async d => await d.ReceptionOperations.AsNoTracking().SingleAsync(x => x.Kind == "Cancel"));
        Check(opRow.Id.StartsWith("rcc:") && opRow.EventId == E && opRow.ActorId == mgr.Id && opRow.ReceptionId == recA && opRow.RequestHash.Length == 64 && !opRow.Id.Contains(op1) && opRow.At == after.CancelledAt, "ReceptionOperations：Kind=Cancel・接頭辞 rcc:・受付行への参照・操作番号は平文で持たない");
        var audit = await h.Db(async d => await d.Audits.AsNoTracking().SingleAsync(x => x.Action == "ReceptionCancelled"));
        Check(audit.ActorId == mgr.Id && audit.EntityId == E, "監査は種類・操作者・イベントIDだけ（同じコミット）");
        Check(await h.Db(async d => await d.BusinessNotifications.CountAsync()) == 0, "通知は書かない");
        Check(await h.Db(async d => await d.EventReceptions.CountAsync()) == 4 && await h.Db(async d => await d.EventQrReads.CountAsync()) == 1, "取消しても受付行は削除されず、読取（EventQrReads）も残る");

        // 冪等：同じ内容は元の結果、別内容は409 operationId、操作番号は操作者ごと
        var afterOk = await CancelSeeds.Cancellation(h);
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        var again = await CancelSeeds.Cancel(mg, E, recA, 1, op1); var aj = again.Json();
        Check(again.Code == 200 && aj.GetProperty("status").GetString() == "cancelled" && aj.GetProperty("version").GetInt64() == 2 && aj.GetProperty("receptionId").GetString() == recA && afterOk == await CancelSeeds.Cancellation(h), "同じ内容の再送は元の結果（cancelled・版2）を返し、何も書かない");
        foreach (var (label, resp) in new[] { ("受付ID違い", await CancelSeeds.Cancel(mg, E, recC, 1, op1)), ("版違い", await CancelSeeds.Cancel(mg, E, recA, 2, op1)) })
        {
            Check(resp.Code == 409 && NoStore(resp) && Code(resp) == "operationId" && afterOk == await CancelSeeds.Cancellation(h), "同じ操作番号の別内容（" + label + "）は409 operationId・何も書かない");
            others.Add(resp.Body);
        }
        var otherActor = await CancelSeeds.Cancel(adm, E, recA, 1, op1);
        Check(otherActor.Code == 200 && otherActor.Json().GetProperty("status").GetString() == "already" && afterOk == await CancelSeeds.Cancellation(h), "操作番号は操作者ごと（他の管理者の同じ番号は別の操作として判定され、取消済みなら already）");

        // 取消済み：200 already（何も書かない）。判定は版照合より先
        var already = await CancelSeeds.Cancel(adm, E, recA, 99); var ij = already.Json();
        Check(already.Code == 200 && NoStore(already) && ij.GetProperty("status").GetString() == "already" && ij.GetProperty("version").GetInt64() == 2 && ij.GetProperty("receptionId").GetString() == recA && afterOk == await CancelSeeds.Cancellation(h),
              "取消済みの再取消は200 status:already（現在の版）・何も書かない・版違いでも already が先");
        Check((await CancelSeeds.Cancel(mg, E, recA, 0)).Json().GetProperty("status").GetString() == "already" && afterOk == await CancelSeeds.Cancellation(h), "取消済みは何度でも already（操作記録・監査を増やさない）");

        // ---- 取消後の再受付（本物のAPI）：新しい行で受付できる（一意制約が許す） ---------------------------------------------
        var stale = await CompleteSeeds.Manual(mg, E, pa, 1);
        Check(stale.Code == 409 && Code(stale) == "versionChanged" && stale.Json().GetProperty("currentVersion").GetInt64() == 2, "取消後の古い版での再受付は409 versionChanged");
        var again2 = await CompleteSeeds.Manual(mg, E, pa, 2, "再受付のメモ");
        Check(again2.Code == 200 && again2.Json().GetProperty("version").GetInt64() == 3 && again2.Json().GetProperty("receptionId").GetString() != recA, "取消後の再受付は新しい行（版+1）");
        var recA2 = again2.Json().GetProperty("receptionId").GetString()!;
        Check(await h.Db(async d => await d.EventReceptions.CountAsync(x => x.UserId == pa.Id)) == 2 && await h.Db(async d => await d.EventReceptions.CountAsync(x => x.UserId == pa.Id && x.CancelledAt == null)) == 1, "取消済みの行は残り、有効な受付は新しい1件（同じ参加者が2行になる）");
        var afterRe = await CancelSeeds.Cancellation(h);
        var oldAgain = await CancelSeeds.Cancel(mg, E, recA, 3);
        Check(oldAgain.Code == 200 && oldAgain.Json().GetProperty("status").GetString() == "already" && oldAgain.Json().GetProperty("version").GetInt64() == 3 && afterRe == await CancelSeeds.Cancellation(h), "古い（取消済み）行の取消は already で、新しい受付は取消されない");

        // ---- QRで受付した行の取消：読取も行も残る ----------------------------------------------------------------------
        var readsBefore = await CancelSeeds.Reads(h);
        var qc = await CancelSeeds.Cancel(adm, E, recB, 1);
        Check(qc.Code == 200 && qc.Json().GetProperty("status").GetString() == "cancelled" && qc.Json().GetProperty("version").GetInt64() == 2, "全体管理者はQRで受付した行も取消せる（担当でなくてよい）");
        var recBRow = await h.Db(async d => await d.EventReceptions.AsNoTracking().SingleAsync(x => x.Id == recB));
        Check(recBRow.CancelledBy == admin.Id && recBRow.CancelledAt is not null && recBRow.ReadId == readB && recBRow.Method == "QR" && readsBefore == await CancelSeeds.Reads(h), "取消後もQR受付の行（ReadId）と読取（EventQrReads）はそのまま残る");
        var reuse = await CompleteSeeds.Qr(mg, E, pb, readB, 2);
        Check(reuse.Code == 409 && Code(reuse) == "readMismatch", "取消後に使用済みの読取では再受付できない（読み取り直す）");
        var readB2 = await CompleteSeeds.Scan(mg, E, tB);
        var qre = await CompleteSeeds.Qr(mg, E, pb, readB2, 2);
        Check(qre.Code == 200 && qre.Json().GetProperty("version").GetInt64() == 3 && await h.Db(async d => await d.EventReceptions.CountAsync(x => x.UserId == pb.Id)) == 2 && await h.Db(async d => await d.EventQrReads.CountAsync(x => x.UserId == pb.Id)) == 2, "読み取り直せばQRで再受付でき、受付行は2行・読取も2件残る");

        // ---- 監査ログの表示名・受付一覧と履歴（PR⑤）への反映 ----------------------------------------------------------
        var recA2Cancel = await CancelSeeds.Cancel(mg, E, recA2, 3);
        Check(recA2Cancel.Code == 200 && recA2Cancel.Json().GetProperty("version").GetInt64() == 4, "再受付した行も取消せる（版4）");
        var auditView = await adm.Get($"/api/ui/events/{E}/audit");
        var rows = auditView.Json().GetProperty("rows").EnumerateArray().ToArray();
        Check(auditView.Code == 200 && rows.Any(r => r.GetProperty("action").GetString() == "受付取消") && !rows.Any(r => r.GetProperty("action").GetString() == "その他の操作"), "監査ログの表示名は「受付取消」");
        others.Add(auditView.Body);
        var list = await adm.Get($"/api/ui/events/{E}/receptions");
        var lj = list.Json();
        var people = lj.GetProperty("participants").EnumerateArray().ToDictionary(x => x.GetProperty("userId").GetString()!);
        string St(Seed u) => people[u.Id].GetProperty("reception").GetProperty("state").GetString()!;
        Check(list.Code == 200 && St(pa) == "none" && St(pb) == "received" && St(pc) == "received" && people[pa.Id].GetProperty("reception").GetProperty("version").GetInt64() == 4, "一覧（PR⑤）：取消した参加者は none（版4）・再受付した参加者は received・取消していない参加者は received のまま");
        Check(people[pb.Id].GetProperty("reception").GetProperty("receptionId").GetString() == qre.Json().GetProperty("receptionId").GetString(), "一覧：再受付した参加者の受付は新しい行");
        var hist = lj.GetProperty("history").EnumerateArray().ToArray();
        var hA = hist.Where(x => x.GetProperty("userId").GetString() == pa.Id).ToArray(); var hB = hist.Where(x => x.GetProperty("userId").GetString() == pb.Id).ToArray();
        Check(hA.Length == 2 && hA.All(x => x.GetProperty("cancelledAt").ValueKind == JsonValueKind.String) && hA.Select(x => x.GetProperty("cancelledByDisplayName").GetString()).OrderBy(x => x).SequenceEqual(new[] { "合成 担当管理者", "合成 担当管理者" }) &&
              hB.Length == 2 && hB.Count(x => x.GetProperty("cancelledAt").ValueKind == JsonValueKind.String) == 1 && hB.Single(x => x.GetProperty("cancelledAt").ValueKind == JsonValueKind.String).GetProperty("cancelledByDisplayName").GetString() == "合成 全体管理者" &&
              hist.Single(x => x.GetProperty("receptionId").GetString() == recC).GetProperty("cancelledAt").ValueKind == JsonValueKind.Null,
              "履歴（PR⑤）：取消済みの行は cancelledAt／cancelledByDisplayName 付きで残り、未取消の行は null");
        Check(!list.Body.Contains("@") && !list.Body.Contains("TokenHash") && !list.Body.Contains("ProtectedToken"), "一覧に秘密は出ない");
        others.Add(list.Body);

        // ---- 強制失敗は全体を巻き戻す（受付行の更新後に失敗しても取消は戻る） ------------------------------------------------
        var beforeFail = await State(h);
        async Task<Resp> Trigger(string sql, string name)
        {
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync(sql));
            var resp = await CancelSeeds.Cancel(adm, E, recC, 1);
#pragma warning disable EF1003 // 検査用の固定名のトリガーだけ（利用者入力ではない）
            await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER " + name + ";"));
#pragma warning restore EF1003
            return resp;
        }
        var f1 = await Trigger("CREATE TRIGGER fail_cancel_state BEFORE UPDATE ON EventReceptionStates BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", "fail_cancel_state");
        Check(f1.Code == 500 && NoStore(f1) && !f1.Body.Contains("forced") && !f1.Body.Contains("EventReceptionStates") && beforeFail == await State(h), "受付状態の更新失敗は500（詳細なし）で、受付行の取消も含めて全体を巻き戻す");
        var f2 = await Trigger("CREATE TRIGGER fail_cancel_op BEFORE INSERT ON ReceptionOperations WHEN NEW.Kind = 'Cancel' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", "fail_cancel_op");
        Check(f2.Code == 500 && beforeFail == await State(h), "操作記録の書込み失敗でも全体を巻き戻す");
        var f3 = await Trigger("CREATE TRIGGER fail_cancel_audit BEFORE INSERT ON Audits WHEN NEW.Action = 'ReceptionCancelled' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;", "fail_cancel_audit");
        Check(f3.Code == 500 && !f3.Body.Contains("Audits") && beforeFail == await State(h), "監査の書込み失敗でも全体を巻き戻す");
        others.Add(f1.Body); others.Add(f3.Body);
        var recovered = await CancelSeeds.Cancel(adm, E, recC, 1);
        Check(recovered.Code == 200 && recovered.Json().GetProperty("status").GetString() == "cancelled" && recovered.Json().GetProperty("version").GetInt64() == 2, "原因が消えれば成功する");

        // ---- メモ・トークンの漏れ --------------------------------------------------------------------------------------
        var bodies = string.Join("\n", others);
        var tablesDump = CompleteSeeds.OtherTables(h);
        Check(!tablesDump.Contains(Secret) && !h.Logs.Text.Contains(Secret) && !bodies.Contains(Secret), "メモは EventReceptions.Note 以外のすべての表・ログ・取消の応答にない");
        Check(await h.Db(async d => await d.EventReceptions.AnyAsync(x => x.Id == recA && x.Note == Secret)), "取消してもメモは受付行にそのまま残る（取消は読み書きしない）");
        var auditsDump = JsonSerializer.Serialize(await h.Db(async d => await d.Audits.AsNoTracking().ToListAsync())) + JsonSerializer.Serialize(await h.Db(async d => await d.ReceptionOperations.AsNoTracking().ToListAsync()));
        Check(!auditsDump.Contains(Secret) && !auditsDump.Contains("再受付のメモ") && !auditsDump.Contains("理由"), "Audits・操作記録にメモ・理由がない");
        var hashes = tokens.Select(t => AuthenticationSession.Hash("event-checkin-qr:" + t)).ToList();
        var bytes = DbBytes(h);
        Check(tokens.All(t => !h.Logs.Text.Contains(t) && !bodies.Contains(t) && !Contains(bytes, t) && !tablesDump.Contains(t)) && hashes.All(x => !h.Logs.Text.Contains(x) && !bodies.Contains(x) && !auditsDump.Contains(x)), "トークン平文は DBファイル・ログ・応答にない（ハッシュも Audits・操作記録・ログ・応答にない）");
        Console.WriteLine($"  受付取消API: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
