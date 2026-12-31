using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using static Checks;
using static Seeds;

/// <summary>受付完了API（POST /api/ui/events/{id}/receptions。WP19 PR③）の補助。受付QRの発行・読取の記録は PR①② の API で行う（実HTTP経路）。</summary>
static class CompleteSeeds
{
    internal static string CPath(string e) => $"/api/ui/events/{e}/receptions";
    internal static string Op() => Guid.NewGuid().ToString("D");

    internal static Task<Resp> Complete(Client c, string e, string op, string userId, string method, string? readId, long expected, string note = "", bool confirmed = true) =>
        c.Post(CPath(e), new Dictionary<string, object?> { ["operationId"] = op, ["userId"] = userId, ["method"] = method, ["readId"] = readId, ["expectedVersion"] = expected, ["identityConfirmed"] = confirmed, ["note"] = note });
    internal static Task<Resp> Manual(Client c, string e, Seed who, long expected, string note = "", string? op = null) => Complete(c, e, op ?? Op(), who.Id, "Manual", null, expected, note);
    internal static Task<Resp> Qr(Client c, string e, Seed who, string readId, long expected, string note = "", string? op = null) => Complete(c, e, op ?? Op(), who.Id, "QR", readId, expected, note);
    internal static Task<Resp> Raw(Client c, string e, string json) => c.Send(HttpMethod.Post, CPath(e), json);

    /// <summary>管理者がQRを読み取り（PR②のAPI）、readId を返す。</summary>
    internal static async Task<string> Scan(Client admin, string e, string token)
    {
        var r = await ReadSeeds.Read(admin, e, Op(), token);
        if (r.Code != 200) throw new Exception("検査失敗: 読取の準備 " + r.Code);
        return r.Json().GetProperty("readId").GetString()!;
    }

    /// <summary>完了に関わる行（受付・受付状態・操作記録・完了の監査）の指紋。</summary>
    internal static async Task<string> Completion(Harness h) => await h.Db(async d => JsonSerializer.Serialize(new object[]
    {
        await d.EventReceptions.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.EventReceptionStates.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.UserId).ToListAsync(),
        await d.ReceptionOperations.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.Audits.AsNoTracking().Where(x => x.Action == "ReceptionCompleted").OrderBy(x => x.Id).ToListAsync()
    }));

    /// <summary>EventReceptions 以外のすべての表の全行を文字列にしたもの（メモがほかの表に出ないことの検査用）。</summary>
    internal static string OtherTables(Harness h)
    {
        SqliteConnection.ClearAllPools();
        var sb = new StringBuilder();
        using var connection = new SqliteConnection("Data Source=" + h.DbPath + ";Mode=ReadOnly");
        connection.Open();
        var tables = new List<string>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";
            using var reader = list.ExecuteReader();
            while (reader.Read()) tables.Add(reader.GetString(0));
        }
        foreach (var table in tables.Where(t => t != "EventReceptions"))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\"";
            using var reader = command.ExecuteReader();
            while (reader.Read()) for (var i = 0; i < reader.FieldCount; i++) sb.Append(reader.IsDBNull(i) ? "" : reader.GetValue(i) is byte[] b ? Convert.ToHexString(b) : reader.GetValue(i).ToString()).Append('\u001f');
        }
        return sb.ToString();
    }
}

/// <summary>
/// 受付完了API（WP19 PR③）の検査。実HTTP経路・合成DB・偽の時計。権限（同一404）・入力境界・冪等・競合の各コード・QR時の読取検証・メモの非漏洩・強制失敗の全体巻戻し・
/// 受付一覧（PR⑤）への反映を確かめる。同時実行は CompleteConcurrencyChecks.cs、流量制限は CompleteLimitChecks.cs。
/// </summary>
static class CompleteChecks
{
    const string Secret = "合成メモ秘匿-QX7Z";

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var pa = await h.SeedUser("ca", "合成 演奏者A"); var pb = await h.SeedUser("cb", "合成 演奏者B"); var pc = await h.SeedUser("cc", "合成 演奏者C"); var pd = await h.SeedUser("cd", "合成 演奏者D");
        var sp = await h.SeedUser("cs", "合成 観覧者"); var np = await h.SeedUser("cn", "合成 非参加者"); var oth = await h.SeedUser("co", "合成 別イベントの演奏者");
        var admin = await h.SeedUser("cadm", "合成 全体管理者", admin: true); var mgr = await h.SeedUser("cmgr", "合成 担当管理者"); var mgr2 = await h.SeedUser("cmgr2", "合成 別イベント担当"); var demo = await h.SeedUser("cdemo", "合成 担当を外される管理者");
        const string E = "cr1", E2 = "cr2", EH = "cr-h";
        await SeedEvent(h, E, admins: [mgr, demo]); await SeedEvent(h, E2, admins: mgr2); await SeedEvent(h, EH, active: "hidden", admins: mgr);
        await Assign(h, E, "s1", "gt", pa); await Assign(h, E, "s1", "vo", pb); await Assign(h, E, "s2", "gt", pc); await Assign(h, E, "s3", "gt", pd); await Spectate(h, E, sp);
        await Assign(h, E2, "s1", "gt", oth); await Assign(h, EH, "s1", "gt", pa);
        var anon = h.NewClient();
        var (a, _) = await h.Login(pa); var (b, _) = await h.Login(pb); var (c, _) = await h.Login(pc); var (d4, _) = await h.Login(pd); var (s, _) = await h.Login(sp); var (n, _) = await h.Login(np);
        var (o, _) = await h.Login(oth); var (adm, _) = await h.Login(admin); var (mg, _) = await h.Login(mgr); var (mg2, _) = await h.Login(mgr2); var (dm, _) = await h.Login(demo);
        foreach (var x in new[] { a, b, c, d4, s, n, o, adm, mg, mg2, dm }) await x.Csrf();
        var tokens = new List<string>(); var others = new List<string>();
        string T(string t) { tokens.Add(t); return t; }
        var tA = T(await ReadSeeds.Tok(a, E)); var tB = T(await ReadSeeds.Tok(b, E)); var tC = T(await ReadSeeds.Tok(c, E)); var tD = T(await ReadSeeds.Tok(d4, E)); var tS = T(await ReadSeeds.Tok(s, E)); var tO = T(await ReadSeeds.Tok(o, E2));
        var s0 = await CompleteSeeds.Completion(h);

        // ---- 認証（入力検査・存在確認より先） ------------------------------------------------------------------------
        var r401 = await CompleteSeeds.Manual(anon, E, pa, 0);
        Check(r401.Code == 401 && NoStore(r401) && (await CompleteSeeds.Raw(anon, E, "{}")).Code == 401 && (await CompleteSeeds.Manual(anon, "nonexistent", pa, 0)).Code == 401, "未認証は401・no-store（入力検査・存在確認より先）");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{mgr.Id}"); limited.ResetCsrf();
            Check((await CompleteSeeds.Manual(limited, E, pa, 0)).Code == 403 && (await CompleteSeeds.Raw(limited, E, "{}")).Code == 403, "限定Cookie(" + kind + ")は403（入力検査より先）");
        }
        var dis = await h.SeedUser("cdis", admin: true); var stampU = await h.SeedUser("cstamp", admin: true); var rev = await h.SeedUser("crev", admin: true); var unc = await h.SeedUser("cunc", admin: true);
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
            Check((await CompleteSeeds.Manual(cl, E, pa, 0)).Code == 401, label + "の全体管理者は401");
        Check(s0 == await CompleteSeeds.Completion(h), "認証エラーでは何も書かない");

        // ---- 権限：非担当・不明は区別できない同じ404 --------------------------------------------------------------------
        await h.Db(async d => await d.EventAdmins.Where(x => x.EventId == E && x.UserId == demo.Id).ExecuteDeleteAsync());
        var denied = new List<(string Label, Resp Good, Resp Bad)>();
        async Task Deny(string label, Client cl, string e) => denied.Add((label, await CompleteSeeds.Manual(cl, e, pa, 0), await CompleteSeeds.Raw(cl, e, "{}")));
        await Deny("本人（非管理者の演奏者）", a, E); await Deny("非参加者の一般利用者", n, E); await Deny("別イベントの担当管理者", mg2, E); await Deny("担当を外された管理者", dm, E);
        await Deny("不明なイベント（全体管理者）", adm, "nonexistent"); await Deny("長すぎるID（全体管理者）", adm, new string('x', 300)); await Deny("不明なイベント（担当管理者）", mg, "nonexistent");
        foreach (var x in denied)
        {
            Check(x.Good.Code == 404 && x.Bad.Code == 404 && NoStore(x.Good) && !x.Good.Body.Contains("\"code\""), x.Label + "は404（有効な本文・不正な本文とも・codeなし）");
            Check(x.Good.Body == denied[0].Good.Body && x.Bad.Body == denied[0].Good.Body && x.Good.Headers == denied[0].Good.Headers && x.Bad.Headers == denied[0].Good.Headers, x.Label + "の404は本文・ヘッダーが他と同一");
            others.Add(x.Good.Body);
        }
        Check(s0 == await CompleteSeeds.Completion(h), "権限エラーでは何も書かない");

        // ---- 境界・入力検査（権限のある管理者） -------------------------------------------------------------------------
        var s1 = await State(h);
        string Body(string? op = null, string userId = "\"U\"", string method = "\"Manual\"", string readId = "null", string ev = "0", string confirmed = "true", string note = "\"\"") =>
            "{\"operationId\":\"" + (op ?? CompleteSeeds.Op()) + "\",\"userId\":" + userId.Replace("U", pa.Id) + ",\"method\":" + method + ",\"readId\":" + readId + ",\"expectedVersion\":" + ev + ",\"identityConfirmed\":" + confirmed + ",\"note\":" + note + "}";
        var good = Body();
        Check((await mg.Send(HttpMethod.Post, CompleteSeeds.CPath(E) + "?x=1", good)).Code == 400, "クエリ文字列は400");
        Check((await mg.Send(HttpMethod.Put, CompleteSeeds.CPath(E), good)).Code is 404 or 405 && (await mg.Send(HttpMethod.Delete, CompleteSeeds.CPath(E), good)).Code is 404 or 405, "PUT・DELETEは受け付けない（受付行の削除経路がない）");
        Check((await mg.Send(HttpMethod.Post, CompleteSeeds.CPath(E), good, origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await mg.Send(HttpMethod.Post, CompleteSeeds.CPath(E), good, csrfHeader: false)).Code == 400, "CSRFなしは400");
        Check((await mg.Send(HttpMethod.Post, CompleteSeeds.CPath(E), good, contentType: "text/plain")).Code == 415, "application/json以外は415");
        var big = await CompleteSeeds.Raw(mg, E, Body(note: "\"" + new string('a', Sem.Web.Runtime.ReceptionCompleteEndpoints.BodyLimit) + "\""));
        Check(big.Code == 413 && NoStore(big), "本文が上限（4KiB）を超えれば413");
        string In(string raw) { var r = CompleteSeeds.Raw(mg, E, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        var op = CompleteSeeds.Op(); var someRead = Guid.NewGuid().ToString("D");
        foreach (var raw in new[] { "not json", "[]", "null", "{}", "\"x\"", good.Replace(",\"note\":\"\"", ""), good.Replace("\"note\":\"\"", "\"note\":\"\",\"x\":1"), good.Replace("\"note\":\"\"", "\"note\":\"\",\"note\":\"\""), "{\"\\ud800\":1}" })
            Check(In(raw) == "400:body", "余分・欠落・重複・オブジェクト以外は400 body " + raw[..Math.Min(40, raw.Length)]);
        foreach (var v in new[] { "\"\"", "\"abc\"", "\"" + new string('a', 37) + "\"", "\"00000000-0000-0000-0000-000000000000\"", "\"" + op.Replace("-", "") + "\"", "1", "null", "true", "[]", "{}" })
            Check(In(Body(op: "x").Replace("\"x\"", v)) == "400:operationId", "operationId不正は400 " + v);
        foreach (var v in new[] { "\"\"", "\"" + new string('a', 65) + "\"", "\"a b\"", "\"a\\tb\"", "1", "null", "true", "[]", "{}", "\"\\ud800\"" })
            Check(In(Body(userId: v)) == "400:userId", "userId不正は400 " + v);
        foreach (var v in new[] { "\"qr\"", "\"manual\"", "\"Other\"", "\"\"", "null", "1", "true", "[]", "\"QR \"" })
            Check(In(Body(method: v, readId: v is "\"qr\"" ? "\"" + someRead + "\"" : "null")) == "400:method", "method不正は400 " + v);
        foreach (var (m, v) in new[] { ("\"QR\"", "null"), ("\"QR\"", "\"\""), ("\"QR\"", "\"abc\""), ("\"QR\"", "\"00000000-0000-0000-0000-000000000000\""), ("\"QR\"", "1"), ("\"QR\"", "\"" + someRead.Replace("-", "") + "\""),
                     ("\"Manual\"", "\"" + someRead + "\""), ("\"Manual\"", "\"\""), ("\"Manual\"", "1"), ("\"Manual\"", "true") })
            Check(In(Body(method: m, readId: v)) == "400:readId", "readId不正（QRは必須・手動はnull必須）は400 " + m + " " + v);
        foreach (var v in new[] { "-1", "1.5", "\"1\"", "null", "true", "[]", "9007199254740993", "1e3x" })
            Check(In(Body(ev: v)) == "400:expectedVersion" || In(Body(ev: v)) == "400:body", "expectedVersion不正は400 " + v);
        foreach (var v in new[] { "false", "\"true\"", "1", "null", "[]", "{}" })
            Check(In(Body(confirmed: v)) == "400:identityConfirmed", "identityConfirmedがtrue以外は400 " + v);
        var tooLong = "\"" + new string('あ', 501) + "\""; var tooLongEmoji = "\"" + string.Concat(Enumerable.Repeat("😀", 501)) + "\"";
        foreach (var v in new[] { "null", "1", "true", "[]", tooLong, tooLongEmoji, "\"\\u0000\"", "\"\\u0001x\"", "\"a\\u000bb\"", "\"a\\u007fb\"", "\"a\\u0085b\"", "\"a\\u009fb\"", "\"\\ud800\"", "\"a\\udc00\"", "\"\\ud83d\"" })
            Check(In(Body(note: v)) == "400:note", "note不正は400 " + (v.Length > 24 ? v[..24] : v));
        Check(s1 == await State(h), "入力エラー（400）では何も書かない");

        // ---- 手動の受付完了 ---------------------------------------------------------------------------------------------
        var op1 = CompleteSeeds.Op();
        var note = "  " + Secret + "\n二行目\t末尾  ";
        var ok = await CompleteSeeds.Manual(mg, E, pa, 0, note, op1); var j = ok.Json();
        Check(ok.Code == 200 && NoStore(ok) && j.GetProperty("operationId").GetString() == op1 && Guid.TryParseExact(j.GetProperty("receptionId").GetString(), "D", out _) && j.GetProperty("userId").GetString() == pa.Id &&
              j.GetProperty("method").GetString() == "Manual" && j.GetProperty("at").GetString() == "2026-10-26T00:00:00.000Z" && j.GetProperty("version").GetInt64() == 1 && !j.GetProperty("replayed").GetBoolean(), "担当管理者の手動受付は200・receptionId・方法・時刻・版1・replayed:false");
        Check(!ok.Body.Contains(Secret) && !ok.Body.Contains("note") && !ok.Body.Contains("@"), "応答にメモ・メールを含まない");
        var rec = await h.Db(async d => await d.EventReceptions.AsNoTracking().SingleAsync());
        Check(rec.Id == j.GetProperty("receptionId").GetString() && rec.EventId == E && rec.UserId == pa.Id && rec.ActorId == mgr.Id && rec.Method == "Manual" && rec.ReadId is null && rec.CancelledAt is null && rec.CancelledBy is null && rec.At == "2026-10-26T00:00:00.000Z", "EventReceptions：参加者・操作者・方法・時刻（取消なし・読取なし）");
        Check(rec.Note == Secret + "\n二行目\t末尾", "メモは前後を trim して保存する（途中の改行・タブは保持）");
        // QNT39：チェックインされた本人へだけ、受信箱に「受付が完了しました」（メモ・操作者は載せない）。プッシュ端末が無ければPush行は作らず、メールは初期オフ。
        var checkinMsgs = await h.Db(d => d.Messages.AsNoTracking().Where(m => m.Title.Contains("受付が完了しました")).ToListAsync());
        Check(checkinMsgs.Count == 1 && checkinMsgs[0].UserId == pa.Id && checkinMsgs[0].Title.Contains("受付が完了しました") && !checkinMsgs[0].Body.Contains(Secret) && !checkinMsgs[0].Body.Contains(mgr.Id), "受付完了は本人の受信箱へ1件（メモ・操作者を載せない）");
        var checkinDeliveries = await h.Db(d => d.NoticeDeliveries.AsNoTracking().Where(x => x.Kind == "checkin").ToListAsync());
        Check(checkinDeliveries.Count == 1 && checkinDeliveries[0].UserId == pa.Id && checkinDeliveries[0].Channel == "Mail", "プッシュ端末が無い本人には、初期オフのメールの代わりに必須のメール（QNT12）だけが1件（プッシュが使えるときの初期はプッシュだけ・メールなし）");
        var state = await h.Db(async d => await d.EventReceptionStates.AsNoTracking().SingleAsync());
        Check(state.EventId == E && state.UserId == pa.Id && state.RowVersion == 1, "EventReceptionStates：行なしは版1で作成");
        var opRow = await h.Db(async d => await d.ReceptionOperations.AsNoTracking().SingleAsync());
        Check(opRow.Id.StartsWith("rcp:") && opRow.Kind == "Complete" && opRow.EventId == E && opRow.ActorId == mgr.Id && opRow.ReceptionId == rec.Id && opRow.RequestHash.Length == 64 && !opRow.Id.Contains(op1) && opRow.At == rec.At, "ReceptionOperations：Kind=Complete・接頭辞 rcp:・操作番号は平文で持たない");
        var audit = await h.Db(async d => await d.Audits.AsNoTracking().SingleAsync(x => x.Action == "ReceptionCompleted"));
        Check(audit.ActorId == mgr.Id && audit.EntityId == E, "監査は種類・操作者・イベントIDだけ（同じコミット）");
        Check(await h.Db(async d => await d.BusinessNotifications.CountAsync()) == 0, "通知は書かない");

        // 冪等：同じ内容は元の結果（replayed:true・元の時刻）、別内容は409 operationId、操作番号は操作者ごと
        var afterOk = await CompleteSeeds.Completion(h);
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        var again = await CompleteSeeds.Manual(mg, E, pa, 0, note, op1); var aj = again.Json();
        Check(again.Code == 200 && aj.GetProperty("replayed").GetBoolean() && aj.GetProperty("receptionId").GetString() == rec.Id && aj.GetProperty("at").GetString() == "2026-10-26T00:00:00.000Z" &&
              aj.GetProperty("version").GetInt64() == 1 && aj.GetProperty("method").GetString() == "Manual" && afterOk == await CompleteSeeds.Completion(h), "同じ内容の再送は元の結果を replayed:true で返し、何も書かない");
        foreach (var (label, resp) in new[] { ("メモ違い", await CompleteSeeds.Manual(mg, E, pa, 0, "違うメモ", op1)), ("参加者違い", await CompleteSeeds.Manual(mg, E, pb, 0, note, op1)),
                     ("方法違い", await CompleteSeeds.Qr(mg, E, pa, someRead, 0, note, op1)), ("版違い", await CompleteSeeds.Manual(mg, E, pa, 1, note, op1)) })
        {
            Check(resp.Code == 409 && NoStore(resp) && Code(resp) == "operationId" && !resp.Body.Contains(Secret) && afterOk == await CompleteSeeds.Completion(h), "同じ操作番号の別内容（" + label + "）は409 operationId・何も書かない");
            others.Add(resp.Body);
        }
        var otherActor = await CompleteSeeds.Manual(adm, E, pa, 0, note, op1);
        Check(otherActor.Code == 409 && Code(otherActor) == "alreadyReceived", "操作番号は操作者ごと（他の管理者の同じ番号は別の操作として判定され、受付済みなら409 alreadyReceived）");
        others.Add(otherActor.Body);

        // 二重受付：受付済みの再完了は409 alreadyReceived（at・method・actorDisplayName付き）。判定は版照合より先
        var dup = await CompleteSeeds.Manual(adm, E, pa, 99);
        var dj = dup.Json();
        Check(dup.Code == 409 && NoStore(dup) && Code(dup) == "alreadyReceived" && dj.GetProperty("at").GetString() == "2026-10-26T00:00:00.000Z" && dj.GetProperty("method").GetString() == "Manual" && dj.GetProperty("actorDisplayName").GetString() == "合成 担当管理者" && !dup.Body.Contains(Secret),
              "受付済みの再完了は409 alreadyReceived（受付時刻・方法・受付した管理者）・版違いでも alreadyReceived が先");
        others.Add(dup.Body);
        Check((await CompleteSeeds.Qr(adm, E, pa, someRead, 0)).Code == 409 && afterOk == await CompleteSeeds.Completion(h), "QRでの再完了（読取が不正でも）も alreadyReceived が先・何も書かない");

        // 取消後（PR④の本物の取消APIを使う）：元の操作番号の再送は元の結果のまま、新しい操作は新しい行で再受付できる
        var cancelled = await CancelSeeds.Cancel(adm, E, rec.Id, 1);
        Check(cancelled.Code == 200 && cancelled.Json().GetProperty("status").GetString() == "cancelled" && cancelled.Json().GetProperty("version").GetInt64() == 2, "取消API（PR④）で受付を取消す（版2）");
        var replayCancelled = await CompleteSeeds.Manual(mg, E, pa, 0, note, op1);
        Check(replayCancelled.Code == 200 && replayCancelled.Json().GetProperty("replayed").GetBoolean() && replayCancelled.Json().GetProperty("receptionId").GetString() == rec.Id && replayCancelled.Json().GetProperty("at").GetString() == "2026-10-26T00:00:00.000Z",
              "後で取消されていても、同じ操作番号の再送は元の結果");
        var stale = await CompleteSeeds.Manual(mg, E, pa, 0);
        Check(stale.Code == 409 && Code(stale) == "versionChanged" && stale.Json().GetProperty("currentVersion").GetInt64() == 2, "取消後の古い版は409 versionChanged（currentVersion付き）");
        others.Add(stale.Body);
        var again2 = await CompleteSeeds.Manual(mg, E, pa, 2, "再受付のメモ");
        Check(again2.Code == 200 && again2.Json().GetProperty("version").GetInt64() == 3 && again2.Json().GetProperty("receptionId").GetString() != rec.Id && !again2.Json().GetProperty("replayed").GetBoolean(), "取消後の再受付は新しい行（版+1）");
        Check(await h.Db(async d => await d.EventReceptions.CountAsync(x => x.UserId == pa.Id)) == 2 && await h.Db(async d => await d.EventReceptions.CountAsync(x => x.UserId == pa.Id && x.CancelledAt == null)) == 1 &&
              (await h.Db(async d => await d.EventReceptionStates.AsNoTracking().SingleAsync(x => x.UserId == pa.Id))).RowVersion == 3, "取消済みの行は残り、有効な受付は1件・受付状態は版3");

        // ---- 競合の各コード --------------------------------------------------------------------------------------------
        var sv = await CompleteSeeds.Completion(h);
        var vc = await CompleteSeeds.Manual(mg, E, pb, 5); var vj = vc.Json();
        Check(vc.Code == 409 && Code(vc) == "versionChanged" && vj.GetProperty("currentVersion").GetInt64() == 0 && NoStore(vc) && sv == await CompleteSeeds.Completion(h), "受付状態がない参加者で期待版が違えば409 versionChanged（currentVersion:0）・何も書かない");
        others.Add(vc.Body);
        await h.Db(async d => { d.EventReceptionStates.Add(new EventReceptionState { EventId = E, UserId = pb.Id, RowVersion = 4 }); await d.SaveChangesAsync(); });
        var vc2 = await CompleteSeeds.Manual(mg, E, pb, 3);
        Check(vc2.Code == 409 && Code(vc2) == "versionChanged" && vc2.Json().GetProperty("currentVersion").GetInt64() == 4, "受付状態がある参加者の古い版は409 versionChanged（currentVersion:4）");
        var vok = await CompleteSeeds.Manual(adm, E, pb, 4, "全体管理者の手動受付");
        Check(vok.Code == 200 && vok.Json().GetProperty("version").GetInt64() == 5 && (await h.Db(async d => await d.EventReceptionStates.AsNoTracking().SingleAsync(x => x.UserId == pb.Id))).RowVersion == 5, "全体管理者は担当でなくても受付でき、既存の受付状態は条件付きUPDATEで版+1");
        var sv2 = await CompleteSeeds.Completion(h);
        var np1 = await CompleteSeeds.Manual(mg, E, np, 0); var np2 = await CompleteSeeds.Manual(mg, E, oth, 0); var np3 = await CompleteSeeds.Manual(mg, E, new Seed(Guid.NewGuid().ToString(), "x"), 9); var np4 = await CompleteSeeds.Qr(mg, E, np, someRead, 7);
        foreach (var (label, resp) in new[] { ("非参加者", np1), ("別イベントの参加者", np2), ("存在しない利用者（版も不正）", np3), ("非参加者のQR", np4) })
        {
            Check(resp.Code == 409 && NoStore(resp) && Code(resp) == "notParticipant" && resp.Body == np1.Body, label + "は409 notParticipant（判定は版照合より先・本文は同一）");
            others.Add(resp.Body);
        }
        Check(sv2 == await CompleteSeeds.Completion(h), "notParticipantでは何も書かない");
        await h.Db(async d => await d.EventSpectators.Where(x => x.EventId == E && x.UserId == sp.Id).ExecuteDeleteAsync());
        Check(Code(await CompleteSeeds.Manual(mg, E, sp, 0)) == "notParticipant", "観覧を取り消した参加者は notParticipant");
        await Spectate(h, E, sp);
        await h.Db(async d => await d.Songs.Where(x => x.Id == E + ":s3").ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, "2026-02-01T00:00:00.000Z")));
        Check(Code(await CompleteSeeds.Manual(mg, E, pd, 0)) == "notParticipant", "演奏の曲が削除され参加者でなくなった人は notParticipant");
        await h.Db(async d => await d.Songs.Where(x => x.Id == E + ":s3").ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, (string?)null)));
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == pd.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check(Code(await CompleteSeeds.Manual(mg, E, pd, 0)) == "notParticipant", "停止中の利用者は notParticipant");
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == pd.Id); u.Enabled = true; await d.SaveChangesAsync(); });

        // 観覧者・Hiddenイベント（担当管理者）
        var spOk = await CompleteSeeds.Manual(mg, E, sp, 0);
        Check(spOk.Code == 200 && spOk.Json().GetProperty("version").GetInt64() == 1, "観覧者も受付できる");
        var hiddenOk = await CompleteSeeds.Manual(mg, EH, pa, 0);
        Check(hiddenOk.Code == 200, "Hiddenでも担当管理者は受付できる");

        // ---- QRの受付完了 ----------------------------------------------------------------------------------------------
        var rA = await CompleteSeeds.Scan(mg, E, tA); var rB = await CompleteSeeds.Scan(mg, E, tB); var rC = await CompleteSeeds.Scan(mg, E, tC); var rD = await CompleteSeeds.Scan(mg, E, tD);
        var rO = await CompleteSeeds.Scan(mg2, E2, tO);
        // pa は上で再受付済みなので、別のイベント（Hidden）と区別するため pc・pd で確認する
        var mism = await CompleteSeeds.Qr(mg, E, pc, rB, 0); // 他人（pb）の読取
        var mism2 = await CompleteSeeds.Qr(mg, E, pc, Guid.NewGuid().ToString("D"), 0); // 存在しない読取
        var mism3 = await CompleteSeeds.Qr(mg, E, pc, rO, 0); // 別イベントの読取
        foreach (var (label, resp) in new[] { ("他人の読取", mism), ("存在しない読取", mism2), ("別イベントの読取", mism3) })
        {
            Check(resp.Code == 409 && NoStore(resp) && Code(resp) == "readMismatch" && resp.Body == mism.Body, label + "のreadIdは409 readMismatch（本文は同一）");
            others.Add(resp.Body);
        }
        var qrBefore = await CompleteSeeds.Completion(h);
        var qok = await CompleteSeeds.Qr(mg, E, pc, rC, 0, "QRのメモ", CompleteSeeds.Op());
        var qj = qok.Json();
        Check(qok.Code == 200 && qj.GetProperty("method").GetString() == "QR" && qj.GetProperty("version").GetInt64() == 1 && !qj.GetProperty("replayed").GetBoolean(), "QRの受付完了は200・method:QR・版1");
        var qrec = await h.Db(async d => await d.EventReceptions.AsNoTracking().SingleAsync(x => x.UserId == pc.Id));
        Check(qrec.Method == "QR" && qrec.ReadId == rC && qrec.Note == "QRのメモ" && qrec.ActorId == mgr.Id, "EventReceptions：Method=QR・ReadId・メモ");
        var qrOp = qok.Json().GetProperty("operationId").GetString()!;
        var qreplay = await CompleteSeeds.Qr(mg, E, pc, rC, 0, "QRのメモ", qrOp);
        Check(qreplay.Code == 200 && qreplay.Json().GetProperty("replayed").GetBoolean() && qreplay.Json().GetProperty("receptionId").GetString() == qrec.Id && qreplay.Json().GetProperty("method").GetString() == "QR", "QRの同じ内容の再送は元の結果");
        var reuse = await CompleteSeeds.Qr(mg, E, pc, rC, 1);
        Check(reuse.Code == 409 && Code(reuse) == "alreadyReceived", "受付済み後の再完了（同じreadId）は409 alreadyReceived");
        others.Add(reuse.Body);
        // 使用済みの読取は、取消後でも再利用しない（読み取り直し）
        await h.Db(async d =>
        {
            await d.EventReceptions.Where(x => x.Id == qrec.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.CancelledAt, "2026-10-26T00:20:00.000Z").SetProperty(x => x.CancelledBy, admin.Id));
            await d.EventReceptionStates.Where(x => x.EventId == E && x.UserId == pc.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.RowVersion, 2L));
        });
        var used = await CompleteSeeds.Qr(mg, E, pc, rC, 2);
        Check(used.Code == 409 && Code(used) == "readMismatch", "使用済みの読取は取消後も再利用できない（読み取り直し）");
        var rC2 = await CompleteSeeds.Scan(mg, E, tC);
        Check((await CompleteSeeds.Qr(mg, E, pc, rC2, 2)).Code == 200, "読み取り直せば再受付できる");

        // 再発行後の旧QR：読取後に本人が再発行すると完了できない
        var rDold = rD;
        Check((await Issue(d4, E, 1)).Code == 200, "本人がQRを再発行（版2）");
        var qre = await CompleteSeeds.Qr(mg, E, pd, rDold, 0, "再発行後のメモ");
        Check(qre.Code == 409 && NoStore(qre) && Code(qre) == "qrReissued" && !qre.Body.Contains("再発行後のメモ"), "再発行後の旧読取は409 qrReissued");
        others.Add(qre.Body);
        var tD2 = T(TokenOf(await Issue(d4, E, 2)));
        Check(Code(await CompleteSeeds.Qr(mg, E, pd, rDold, 0)) == "qrReissued", "再発行をもう一度しても旧読取は qrReissued");
        var rD2 = await CompleteSeeds.Scan(mg, E, tD2);
        // 読取の有効期間：30分ちょうどまで有効、1ミリ秒でも超えれば409 readExpired
        h.Clock.Advance(TimeSpan.FromMinutes(30));
        var edgeOk = await CompleteSeeds.Qr(mg, E, pd, rD2, 0);
        Check(edgeOk.Code == 200, "読取からちょうど30分は有効");
        // 別の参加者（pb は受付済みなので、受付を取消しておき別読取で確認）
        await h.Db(async d =>
        {
            await d.EventReceptions.Where(x => x.UserId == pb.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.CancelledAt, "2026-10-26T00:30:00.000Z").SetProperty(x => x.CancelledBy, admin.Id));
            await d.EventReceptionStates.Where(x => x.EventId == E && x.UserId == pb.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.RowVersion, 6L));
        });
        var rB2 = await CompleteSeeds.Scan(mg, E, tB);
        h.Clock.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromMilliseconds(1));
        var expired = await CompleteSeeds.Qr(mg, E, pb, rB2, 6, "期限切れのメモ");
        Check(expired.Code == 409 && NoStore(expired) && Code(expired) == "readExpired" && !expired.Body.Contains("期限切れのメモ"), "読取から30分を1ミリ秒でも超えれば409 readExpired");
        others.Add(expired.Body);
        var rB3 = await CompleteSeeds.Scan(mg, E, tB);
        Check((await CompleteSeeds.Qr(mg, E, pb, rB3, 6)).Code == 200, "読み取り直せば完了できる");
        // 判定順：受付済み・版違いは読取検査より先
        var order = await CompleteSeeds.Qr(mg, E, pb, Guid.NewGuid().ToString("D"), 6);
        Check(order.Code == 409 && Code(order) == "alreadyReceived", "受付済みなら読取が不正でも alreadyReceived（読取検査より先）");
        h.Clock.Now = DateTimeOffset.Parse("2026-10-26T00:00:00Z").AddHours(2);
        // 読取後に受付QRの行が無くなった場合も qrReissued
        var rA2 = await CompleteSeeds.Scan(mg, E, T(TokenOf(await Issue(a, E, 1))));
        await h.Db(async d => await d.EventReceptions.Where(x => x.UserId == pa.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.CancelledAt, "2026-10-26T02:00:00.000Z").SetProperty(x => x.CancelledBy, admin.Id)));
        await h.Db(async d => await d.EventReceptionStates.Where(x => x.EventId == E && x.UserId == pa.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.RowVersion, 4L)));
        await h.Db(async d => await d.EventParticipantQrs.Where(x => x.EventId == E && x.UserId == pa.Id).ExecuteDeleteAsync());
        Check(Code(await CompleteSeeds.Qr(mg, E, pa, rA2, 4)) == "qrReissued", "受付QRの行が無ければ qrReissued");

        // ---- 監査ログの表示名・受付一覧（PR⑤）への反映 -------------------------------------------------------------
        var auditView = await adm.Get($"/api/ui/events/{E}/audit");
        var rows = auditView.Json().GetProperty("rows").EnumerateArray().ToArray();
        Check(auditView.Code == 200 && rows.Any(r => r.GetProperty("action").GetString() == "受付完了") && !rows.Any(r => r.GetProperty("action").GetString() == "その他の操作"), "監査ログの表示名は「受付完了」");
        others.Add(auditView.Body);
        var list = await adm.Get($"/api/ui/events/{E}/receptions");
        var people = list.Json().GetProperty("participants").EnumerateArray().ToDictionary(x => x.GetProperty("userId").GetString()!);
        string St(Seed u) => people[u.Id].GetProperty("reception").GetProperty("state").GetString()!;
        Check(list.Code == 200 && St(pc) == "received" && St(sp) == "received" && St(pb) == "received" && St(pd) == "received" && St(pa) == "none", "一覧（PR⑤）：完了した参加者は received・取消後の参加者は none");
        var rcPb = people[pb.Id].GetProperty("reception"); var rcPc = people[pc.Id].GetProperty("reception");
        Check(rcPc.GetProperty("method").GetString() == "QR" && rcPc.GetProperty("actorDisplayName").GetString() == "合成 担当管理者" && rcPc.GetProperty("note").GetString() == "" && rcPb.GetProperty("method").GetString() == "QR" && rcPb.GetProperty("version").GetInt64() == 7, "一覧：方法・受付した管理者・版が反映される");
        var spNote = await CompleteSeeds.Manual(mg, E, np, 0);
        var fresh = await adm.Get($"/api/ui/events/{E}/receptions");
        var hist = fresh.Json().GetProperty("history").EnumerateArray().ToArray();
        Check(hist.Count(x => x.GetProperty("userId").GetString() == pa.Id) == 2 && hist.Count(x => x.GetProperty("userId").GetString() == pa.Id && x.GetProperty("cancelledAt").ValueKind != JsonValueKind.Null) >= 1 && spNote.Code == 409, "履歴：取消済みの行も残って並ぶ");

        // ---- 強制失敗は全体を巻き戻す（受付状態の条件付きUPDATE後に失敗しても版は戻る） -------------------------------------------
        await h.Db(async d =>
        {
            await d.EventReceptionStates.Where(x => x.EventId == E && x.UserId == pa.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.RowVersion, 4L));
            await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_complete_audit BEFORE INSERT ON Audits WHEN NEW.Action = 'ReceptionCompleted' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;");
        });
        var beforeFail = await State(h);
        var failed = await CompleteSeeds.Manual(adm, E, pa, 4, "失敗するメモ");
        Check(failed.Code == 500 && NoStore(failed) && !failed.Body.Contains("forced") && !failed.Body.Contains("Audits") && !failed.Body.Contains("失敗するメモ") && beforeFail == await State(h), "監査の書込み失敗は500（詳細なし）で、受付・受付状態（版）・操作記録も含めて全体を巻き戻す");
        others.Add(failed.Body);
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_complete_audit;"));
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_complete_op BEFORE INSERT ON ReceptionOperations BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var failed2 = await CompleteSeeds.Manual(adm, E, pa, 4, "失敗するメモ");
        Check(failed2.Code == 500 && beforeFail == await State(h), "操作記録の書込み失敗でも全体を巻き戻す");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_complete_op;"));
        var recovered = await CompleteSeeds.Manual(adm, E, pa, 4, "メモ");
        Check(recovered.Code == 200 && recovered.Json().GetProperty("version").GetInt64() == 5, "原因が消えれば成功する");

        // ---- メモ・トークンの漏れ --------------------------------------------------------------------------------------
        var noteBodies = string.Join("\n", others);
        var tablesDump = CompleteSeeds.OtherTables(h);
        var notes = new[] { Secret, "QRのメモ", "再発行後のメモ", "期限切れのメモ", "失敗するメモ", "全体管理者の手動受付", "再受付のメモ" };
        Check(notes.All(x => !tablesDump.Contains(x) && !h.Logs.Text.Contains(x) && !noteBodies.Contains(x)), "メモは EventReceptions.Note 以外のすべての表・ログ・エラー応答にない");
        Check(await h.Db(async d => await d.EventReceptions.AnyAsync(x => x.Note == Secret + "\n二行目\t末尾")), "メモは EventReceptions.Note にだけ保存されている");
        var auditsDump = JsonSerializer.Serialize(await h.Db(async d => await d.Audits.AsNoTracking().ToListAsync())) + JsonSerializer.Serialize(await h.Db(async d => await d.ReceptionOperations.AsNoTracking().ToListAsync()));
        Check(!auditsDump.Contains(Secret) && !auditsDump.Contains("二行目"), "Audits・操作記録にメモの断片もない");
        var hashes = tokens.Select(t => AuthenticationSession.Hash("event-checkin-qr:" + t)).ToList();
        var bytes = DbBytes(h);
        Check(tokens.All(t => !h.Logs.Text.Contains(t) && !noteBodies.Contains(t) && !Contains(bytes, t) && !tablesDump.Contains(t)) && hashes.All(x => !h.Logs.Text.Contains(x) && !noteBodies.Contains(x) && !auditsDump.Contains(x)), "トークン平文は DBファイル・ログ・エラー応答にない（ハッシュも Audits・操作記録・ログ・エラー応答にない）");
        Console.WriteLine($"  受付完了API: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
