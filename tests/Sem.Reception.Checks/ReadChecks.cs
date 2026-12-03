using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using static Checks;
using static Seeds;

/// <summary>読取の記録API（POST /api/ui/events/{id}/checkin/reads。WP19 PR②）の補助。受付QRの発行は PR① の API で行う（実HTTP経路）。</summary>
static class ReadSeeds
{
    internal static string ReadPath(string e) => $"/api/ui/events/{e}/checkin/reads";
    internal static string Op() => Guid.NewGuid().ToString("D");
    internal static string RandomToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    internal static Task<Resp> Read(Client c, string e, string op, string token) => c.Post(ReadPath(e), new { operationId = op, token });
    internal static Task<Resp> ReadRaw(Client c, string e, string json) => c.Send(HttpMethod.Post, ReadPath(e), json);
    internal static async Task<string> Tok(Client c, string e) => TokenOf(await Issue(c, e, 0));

    /// <summary>読取・受付状態に関わる行の指紋（読取が受付状態を変えないことの検査に使う）。</summary>
    internal static async Task<string> Reception(Harness h) => await h.Db(async d => JsonSerializer.Serialize(new object[]
    {
        await d.EventParticipantQrs.AsNoTracking().OrderBy(x => x.EventId).ThenBy(x => x.UserId).ToListAsync(),
        await d.EventReceptions.AsNoTracking().ToListAsync(),
        await d.EventReceptionStates.AsNoTracking().ToListAsync(),
        await d.ReceptionOperations.AsNoTracking().ToListAsync()
    }));

    /// <summary>読取の記録に関わる行（読取・読取の操作記録・読取の監査）の指紋。</summary>
    internal static async Task<string> Reads(Harness h) => await h.Db(async d => JsonSerializer.Serialize(new object[]
    {
        await d.EventQrReads.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        await d.EventQrOperations.AsNoTracking().Where(x => x.Kind == "Read").OrderBy(x => x.Id).ToListAsync(),
        await d.Audits.AsNoTracking().Where(x => x.Action == "CheckinQrRead").OrderBy(x => x.Id).ToListAsync()
    }));
}

/// <summary>
/// QR読取の記録API（WP19 PR②）の検査。実HTTP経路・合成DB・偽の時計。読取だけを記録し受付状態を変えないこと、無効なQRはすべて同じ404（code:"qr"）で記録されないこと、
/// トークン平文・ハッシュが応答・Audits・ログ・DBバイト列（平文のみ）に出ないことを確かめる。同時実行は ReadConcurrencyChecks.cs、流量制限は ReadLimitChecks.cs。
/// </summary>
static class ReadChecks
{
    const string QrInvalidMessage = "このイベントの有効な参加者QRではありません";

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var pa = await h.SeedUser("ra", "合成 演奏者"); var sp = await h.SeedUser("rs", "合成 観覧者"); var np = await h.SeedUser("rn", "合成 非参加者");
        var admin = await h.SeedUser("radm", "合成 全体管理者", admin: true); var mgr = await h.SeedUser("rmgr", "合成 担当管理者"); var mgr2 = await h.SeedUser("rmgr2", "合成 別イベント担当");
        var pb = await h.SeedUser("rb", "合成 演奏者B"); var oth = await h.SeedUser("roth", "合成 別イベントの演奏者"); var demo = await h.SeedUser("rdemo", "合成 担当を外される管理者");
        const string E = "rr1", E2 = "rr2", EH = "rr-h";
        await SeedEvent(h, E, admins: [mgr, demo]); await SeedEvent(h, E2, admins: mgr2); await SeedEvent(h, EH, active: "hidden", admins: mgr);
        // 演奏者：s1にボーカル・ギター（パート並びは定義順）、s2にギター。削除済みの曲 sx への登録は表示しない。
        await Assign(h, E, "s1", "gt", pa); await Assign(h, E, "s1", "vo", pa); await Assign(h, E, "s2", "gt", pa); await Assign(h, E, "sx", "vo", pa);
        await Spectate(h, E, sp); await Assign(h, E, "s3", "vo", pb); await Assign(h, E2, "s1", "gt", oth); await Assign(h, EH, "s2", "gt", mgr);
        await h.Db(async d =>
        {
            d.UserProfiles.Add(new UserProfile { UserId = pa.Id, Reading = "ごうせい えんそうしゃ", RowVersion = 1 });
            await d.SaveChangesAsync();
        });
        var anon = h.NewClient();
        var (a, _) = await h.Login(pa); var (s, _) = await h.Login(sp); var (n, _) = await h.Login(np); var (adm, _) = await h.Login(admin); var (mg, _) = await h.Login(mgr);
        var (mg2, _) = await h.Login(mgr2); var (b, _) = await h.Login(pb); var (o, _) = await h.Login(oth); var (dm, _) = await h.Login(demo);
        foreach (var x in new[] { a, s, n, adm, mg, mg2, b, o, dm }) await x.Csrf();
        var tokens = new List<string>();   // 発行した全トークン（平文）
        var others = new List<string>();   // 読取の成功応答以外の本文
        string T(string t) { tokens.Add(t); return t; }
        var tA = T(await ReadSeeds.Tok(a, E)); var tS = T(await ReadSeeds.Tok(s, E)); var tB = T(await ReadSeeds.Tok(b, E)); var tO = T(await ReadSeeds.Tok(o, E2));
        var tAh = T(await ReadSeeds.Tok(mg, EH)); // 非公開イベントの担当管理者である演奏者

        // ---- 認証（入力検査・存在確認より先） ------------------------------------------------------------------------
        var s0 = await State(h);
        var r401 = await ReadSeeds.Read(anon, E, ReadSeeds.Op(), tA);
        Check(r401.Code == 401 && NoStore(r401) && (await ReadSeeds.ReadRaw(anon, E, "{}")).Code == 401 && (await ReadSeeds.Read(anon, "nonexistent", ReadSeeds.Op(), tA)).Code == 401, "未認証は401・no-store（入力検査・存在確認より先）");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{mgr.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await ReadSeeds.Read(limited, E, ReadSeeds.Op(), tA)).Code == 403 && (await ReadSeeds.ReadRaw(limited, E, "{}")).Code == 403, "限定Cookie(" + kind + ")は403（入力検査より先）");
        }
        var dis = await h.SeedUser("rdis", admin: true); var unc = await h.SeedUser("runc", admin: true); var stamp = await h.SeedUser("rstamp", admin: true); var rev = await h.SeedUser("rrev", admin: true);
        var (cd, _) = await h.Login(dis); var (cu, _) = await h.Login(unc); var (cs, _) = await h.Login(stamp); var (cr, rvSession) = await h.Login(rev);
        await h.Db(async d =>
        {
            (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false;
            (await d.Users.SingleAsync(u => u.Id == unc.Id)).EmailConfirmed = false;
            (await d.Users.SingleAsync(u => u.Id == stamp.Id)).SecurityStamp = Guid.NewGuid().ToString("N");
            d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(rvSession), UserId = rev.Id, RevokedAt = "2026-10-26T00:00:00Z" });
            await d.SaveChangesAsync();
        });
        foreach (var (cl, label) in new[] { (cd, "停止中"), (cu, "メール未確認"), (cs, "SecurityStamp不一致"), (cr, "失効セッション") })
            Check((await ReadSeeds.Read(cl, E, ReadSeeds.Op(), tA)).Code == 401, label + "の全体管理者は401");
        Check(s0 == await State(h), "認証エラーでは何も書かない");

        // ---- 権限：非担当・不明は区別できない同じ404（入力検査の結果も返さない）。管理者でない参加者本人も読取できない -------------------
        await h.Db(async d => await d.EventAdmins.Where(x => x.EventId == E && x.UserId == demo.Id).ExecuteDeleteAsync()); // 担当を外された管理者
        var denied = new List<(string Label, Resp Good, Resp Bad)>();
        async Task Deny(string label, Client c, string e) => denied.Add((label, await ReadSeeds.Read(c, e, ReadSeeds.Op(), tA), await ReadSeeds.ReadRaw(c, e, "{}")));
        await Deny("本人（非管理者の演奏者）", a, E); await Deny("非参加者の一般利用者", n, E); await Deny("別イベントの担当管理者", mg2, E); await Deny("担当を外された管理者", dm, E);
        await Deny("不明なイベント（全体管理者）", adm, "nonexistent"); await Deny("長すぎるID（全体管理者）", adm, new string('x', 300)); await Deny("不明なイベント（担当管理者）", mg, "nonexistent");
        foreach (var d in denied)
        {
            Check(d.Good.Code == 404 && d.Bad.Code == 404 && NoStore(d.Good) && !d.Good.Body.Contains("\"code\""), d.Label + "は404（有効な本文・不正な本文とも・codeなし）");
            Check(d.Good.Body == denied[0].Good.Body && d.Bad.Body == denied[0].Good.Body && d.Good.Headers == denied[0].Good.Headers && d.Bad.Headers == denied[0].Good.Headers, d.Label + "の404は本文・ヘッダーが他と同一");
            others.Add(d.Good.Body);
        }
        Check(s0 == await State(h), "権限エラーでは何も書かない");
        var hiddenRead = await ReadSeeds.Read(mg, EH, ReadSeeds.Op(), tAh);
        Check(hiddenRead.Code == 200 && hiddenRead.Json().GetProperty("participant").GetProperty("userId").GetString() == mgr.Id, "Hiddenでも担当管理者は読取できる");
        await h.Db(async d => { await d.EventQrReads.ExecuteDeleteAsync(); await d.EventQrOperations.Where(x => x.Kind == "Read").ExecuteDeleteAsync(); await d.Audits.Where(x => x.Action == "CheckinQrRead").ExecuteDeleteAsync(); });

        // ---- 境界・入力検査（権限のある管理者） -------------------------------------------------------------------------
        var s1 = await State(h);
        Check((await mg.Send(HttpMethod.Post, ReadSeeds.ReadPath(E) + "?x=1", "{}")).Code == 400, "クエリ文字列は400");
        Check((await mg.Send(HttpMethod.Get, ReadSeeds.ReadPath(E), null, sendOrigin: false, csrfHeader: false)).Code is 404 or 405 && (await mg.Send(HttpMethod.Put, ReadSeeds.ReadPath(E), "{}")).Code is 404 or 405, "POST以外は受け付けない");
        var good = "{\"operationId\":\"" + ReadSeeds.Op() + "\",\"token\":\"" + tA + "\"}";
        Check((await mg.Send(HttpMethod.Post, ReadSeeds.ReadPath(E), good, origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await mg.Send(HttpMethod.Post, ReadSeeds.ReadPath(E), good, csrfHeader: false)).Code == 400, "CSRFなしは400");
        Check((await mg.Send(HttpMethod.Post, ReadSeeds.ReadPath(E), good, contentType: "text/plain")).Code == 415, "application/json以外は415");
        var big = await ReadSeeds.ReadRaw(mg, E, "{\"operationId\":\"" + ReadSeeds.Op() + "\",\"token\":\"" + tA + "\",\"x\":\"" + new string('a', Sem.Web.Runtime.CheckinReadEndpoints.BodyLimit) + "\"}");
        Check(big.Code == 413 && NoStore(big), "本文が上限（1KiB）を超えれば413");
        string In(string raw) { var r = ReadSeeds.ReadRaw(mg, E, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        string op = ReadSeeds.Op();
        foreach (var raw in new[] { "not json", "[]", "null", "{}", "\"x\"", "{\"operationId\":\"" + op + "\"}", "{\"token\":\"" + tA + "\"}", "{\"operationId\":\"" + op + "\",\"token\":\"" + tA + "\",\"x\":1}",
                     "{\"operationId\":\"" + op + "\",\"operationId\":\"" + op + "\"}", "{\"\\ud800\":1,\"token\":\"" + tA + "\"}" })
            Check(In(raw) == "400:body", "余分・欠落・重複・オブジェクト以外は400 body " + raw);
        foreach (var v in new[] { "\"\"", "\"abc\"", "\"" + new string('a', 37) + "\"", "\"00000000-0000-0000-0000-000000000000\"", "\"" + op.Replace("-", "") + "\"", "\"" + op.ToUpperInvariant() + "x\"", "1", "null", "true", "[]", "{}" })
            Check(In("{\"operationId\":" + v + ",\"token\":\"" + tA + "\"}") == "400:operationId", "operationId不正は400 " + v);
        foreach (var v in new[] { "\"\"", "\"" + tA[..42] + "\"", "\"" + tA + "A\"", "\"" + tA[..42] + "+\"", "\"" + tA[..42] + " \"", "\"" + tA[..42] + "=\"", "\"" + tA[..42] + "é\"", "\"" + tA[..42] + "\\ud800\"", "1", "null", "true", "[]", "{}" })
            Check(In("{\"operationId\":\"" + op + "\",\"token\":" + v + "}") == "400:token", "token形式不正は400 token " + v);
        Check(s1 == await State(h), "入力エラー（400）では何も書かない・無効読取の枠も消費しない");

        // ---- 有効な読取：記録だけ（受付状態は書かない） ---------------------------------------------------------------------
        var before = await ReadSeeds.Reception(h);
        var op1 = ReadSeeds.Op();
        var ok = await ReadSeeds.Read(mg, E, op1, tA); var j = ok.Json();
        var p = j.GetProperty("participant"); var rc = j.GetProperty("reception");
        Check(ok.Code == 200 && NoStore(ok) && j.GetProperty("operationId").GetString() == op1 && Guid.TryParseExact(j.GetProperty("readId").GetString(), "D", out _) && j.GetProperty("readAt").GetString() == "2026-10-26T00:00:00.000Z" &&
              j.GetProperty("actorDisplayName").GetString() == "合成 担当管理者", "担当管理者の読取は200・readId・readAt・操作者の表示名");
        Check(p.GetProperty("userId").GetString() == pa.Id && p.GetProperty("displayName").GetString() == "合成 演奏者" && p.GetProperty("reading").GetString() == "ごうせい えんそうしゃ" && !p.GetProperty("spectatorOnly").GetBoolean(), "参加者の表示名・読み・演奏者");
        var songs = p.GetProperty("songs").EnumerateArray().Select(x => x.GetProperty("title").GetString() + "=" + string.Join("/", x.GetProperty("parts").EnumerateArray().Select(y => y.GetString()))).ToArray();
        Check(songs.SequenceEqual(["合成の曲1=ボーカル/ギター", "合成の曲2=ギター"]), "曲とパートを並び順で表示する（削除済みの曲は出さない）: " + string.Join(",", songs));
        Check(rc.GetProperty("state").GetString() == "none" && rc.GetProperty("version").GetInt64() == 0 && rc.GetProperty("at").ValueKind == JsonValueKind.Null && rc.GetProperty("method").ValueKind == JsonValueKind.Null, "未受付は state:none・版0");
        Check(!ok.Body.Contains("@") && !ok.Body.Contains("example.invalid") && !ok.Body.Contains(tA) && !ok.Body.Contains(AuthenticationSession.Hash("event-checkin-qr:" + tA)) && !ok.Body.Contains("email", StringComparison.OrdinalIgnoreCase) && !ok.Body.Contains("token", StringComparison.OrdinalIgnoreCase), "応答にメール・トークン・ハッシュを含まない");
        var readRow = await h.Db(async d => await d.EventQrReads.AsNoTracking().SingleAsync());
        Check(readRow.Id == j.GetProperty("readId").GetString() && readRow.EventId == E && readRow.UserId == pa.Id && readRow.ActorId == mgr.Id && readRow.TokenVersion == 1 && readRow.At == "2026-10-26T00:00:00.000Z", "EventQrReads：読取時の版・参加者・操作者・時刻");
        var opRow = await h.Db(async d => await d.EventQrOperations.AsNoTracking().SingleAsync(x => x.Kind == "Read"));
        Check(opRow.Id.StartsWith("qrr:") && opRow.EventId == E && opRow.ActorId == mgr.Id && opRow.RequestHash.Length == 64 && JsonDocument.Parse(opRow.ResultJson).RootElement.GetProperty("readId").GetString() == readRow.Id && !opRow.Id.Contains(op1), "EventQrOperations：Kind=Read・接頭辞 qrr:・結果は readId だけ・操作番号は平文で持たない");
        var audit = await h.Db(async d => await d.Audits.AsNoTracking().SingleAsync(x => x.Action == "CheckinQrRead"));
        Check(audit.ActorId == mgr.Id && audit.EntityId == E, "監査は種類・操作者・イベントIDだけ（同じコミット）");
        Check(before == await ReadSeeds.Reception(h), "読取は受付状態（QR・受付・受付状態・受付操作）を一切変えない");
        Check(await h.Db(async d => await d.BusinessNotifications.CountAsync()) == 0, "通知は書かない");

        // 全体管理者は担当でなくても読取できる。観覧者は spectatorOnly
        var sr = await ReadSeeds.Read(adm, E, ReadSeeds.Op(), tS); var sj = sr.Json().GetProperty("participant");
        Check(sr.Code == 200 && sj.GetProperty("spectatorOnly").GetBoolean() && sj.GetProperty("songs").GetArrayLength() == 0 && sj.GetProperty("userId").GetString() == sp.Id && sr.Json().GetProperty("actorDisplayName").GetString() == "合成 全体管理者", "全体管理者の読取・観覧者は spectatorOnly:true・曲なし");

        // 受付済みの表示（読むだけ）
        await h.Db(async d =>
        {
            d.EventReceptions.Add(new EventReception { Id = "rcp-1", EventId = E, UserId = pb.Id, At = "2026-10-26T01:00:00.000Z", ActorId = admin.Id, Method = "Manual", Note = "合成のメモ" });
            d.EventReceptions.Add(new EventReception { Id = "rcp-0", EventId = E, UserId = pb.Id, At = "2026-10-26T00:30:00.000Z", ActorId = mgr.Id, Method = "Manual", Note = "", CancelledAt = "2026-10-26T00:40:00.000Z", CancelledBy = mgr.Id });
            d.EventReceptionStates.Add(new EventReceptionState { EventId = E, UserId = pb.Id, RowVersion = 3 });
            await d.SaveChangesAsync();
        });
        var receivedBefore = await ReadSeeds.Reception(h);
        var rb = await ReadSeeds.Read(mg, E, ReadSeeds.Op(), tB); var rbj = rb.Json().GetProperty("reception");
        Check(rb.Code == 200 && rbj.GetProperty("state").GetString() == "received" && rbj.GetProperty("version").GetInt64() == 3 && rbj.GetProperty("at").GetString() == "2026-10-26T01:00:00.000Z" &&
              rbj.GetProperty("actorDisplayName").GetString() == "合成 全体管理者" && rbj.GetProperty("method").GetString() == "Manual" && !rb.Body.Contains("合成のメモ"), "受付済みは received・版・時刻・受付した管理者・方法（メモは返さない）");
        Check(receivedBefore == await ReadSeeds.Reception(h), "受付済みの参加者を読んでも受付状態は変わらない（二重受付の判定はPR③）");
        await h.Db(async d => { await d.EventReceptions.ExecuteDeleteAsync(); await d.EventReceptionStates.ExecuteDeleteAsync(); });

        // ---- 冪等 -------------------------------------------------------------------------------------------------
        var readsBefore = await ReadSeeds.Reads(h);
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        var again = await ReadSeeds.Read(mg, E, op1, tA);
        Check(again.Code == 200 && again.Json().GetProperty("readId").GetString() == readRow.Id && again.Json().GetProperty("readAt").GetString() == "2026-10-26T00:00:00.000Z" && readsBefore == await ReadSeeds.Reads(h), "同じ内容の再送は元の readId・元の readAt を返し、何も書かない");
        var differ = await ReadSeeds.Read(mg, E, op1, tS);
        Check(differ.Code == 409 && NoStore(differ) && Code(differ) == "operationId" && !differ.Body.Contains(tS) && readsBefore == await ReadSeeds.Reads(h), "同じ操作番号の別内容は409 operationId・何も書かない");
        others.Add(differ.Body);
        var other = await ReadSeeds.Read(mg, E, ReadSeeds.Op(), tA);
        Check(other.Code == 200 && other.Json().GetProperty("readId").GetString() != readRow.Id && other.Json().GetProperty("readAt").GetString() == "2026-10-26T00:05:00.000Z", "別の操作番号は新しい読取として記録する");
        var sameOpOtherActor = await ReadSeeds.Read(adm, E, op1, tA);
        Check(sameOpOtherActor.Code == 200 && sameOpOtherActor.Json().GetProperty("readId").GetString() != readRow.Id, "操作番号は操作者ごと（他の管理者の同じ番号は別の操作）");
        h.Clock.Now = DateTimeOffset.Parse("2026-10-26T00:00:00Z");
        await h.Db(async d => { await d.EventQrReads.ExecuteDeleteAsync(); await d.EventQrOperations.Where(x => x.Kind == "Read").ExecuteDeleteAsync(); await d.Audits.Where(x => x.Action == "CheckinQrRead").ExecuteDeleteAsync(); });

        // ---- 無効なQR：すべて同じ404（code:"qr"）・記録しない・別イベントの404（codeなし）とは区別できる -----------------------------------
        var invalid = new List<(string Label, Resp R)>();
        async Task Inv(string label, Client c, string e, string t) => invalid.Add((label, await ReadSeeds.Read(c, e, ReadSeeds.Op(), t)));
        await Inv("行なし（形式は正しい乱数）", mg, E, ReadSeeds.RandomToken());
        await Inv("別イベントのQR", mg, E, tO);
        await Inv("別イベントのQR（全体管理者）", adm, E, tO);
        // 本人無効（停止・メール未確認）
        var tBadUser = T(TokenOf(await Issue(b, E, 1))); // pb の現行トークン（再発行）
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == pb.Id)).Enabled = false; await d.SaveChangesAsync(); });
        await Inv("本人が停止中", mg, E, tBadUser);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == pb.Id); u.Enabled = true; u.EmailConfirmed = false; await d.SaveChangesAsync(); });
        await Inv("本人のメール未確認", mg, E, tBadUser);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == pb.Id); u.EmailConfirmed = true; await d.SaveChangesAsync(); });
        // 非参加者（観覧を取り消し）・削除された曲だけ
        await h.Db(async d => await d.EventSpectators.Where(x => x.EventId == E && x.UserId == sp.Id).ExecuteDeleteAsync());
        await Inv("参加を解除した本人", mg, E, tS);
        await h.Db(async d => await d.Songs.Where(x => x.Id == E + ":s3").ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, "2026-02-01T00:00:00.000Z")));
        await Inv("演奏の曲が削除され参加者でなくなった本人", mg, E, tBadUser);
        await h.Db(async d => await d.Songs.Where(x => x.Id == E + ":s3").ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, (string?)null)));
        // 再発行後の旧QR
        var tReissued = TokenOf(await Issue(a, E, 1)); T(tReissued);
        await Inv("再発行後の旧QR", mg, E, tA);
        // 期限切れ（開催日JSTの23:59:59.999の1ミリ秒後）。時計は同日内だけ進める（セッションは偽の時計に従う）。
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "2026-10-26T10:00:00.000Z")));
        h.Clock.Now = DateTimeOffset.Parse("2026-10-26T14:59:59.999Z").AddMilliseconds(1);
        await Inv("期限切れ（1ミリ秒後）", mg, E, tReissued);
        await Inv("期限切れ（全体管理者）", adm, E, tReissued);
        var atEdge = await ReadSeeds.Read(mg, E, ReadSeeds.Op(), tReissued);
        h.Clock.Now = DateTimeOffset.Parse("2026-10-26T14:59:59.999Z");
        var onEdge = await ReadSeeds.Read(mg, E, ReadSeeds.Op(), tReissued);
        Check(atEdge.Code == 404 && onEdge.Code == 200, "期限ちょうど（23:59:59.999 JST）は有効・1ミリ秒後は無効");
        h.Clock.Now = DateTimeOffset.Parse("2026-10-26T00:00:00Z");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, DefaultDate)));
        await h.Db(async d => { await d.EventQrReads.ExecuteDeleteAsync(); await d.EventQrOperations.Where(x => x.Kind == "Read").ExecuteDeleteAsync(); await d.Audits.Where(x => x.Action == "CheckinQrRead").ExecuteDeleteAsync(); });
        foreach (var (label, r) in invalid)
        {
            Check(r.Code == 404 && NoStore(r) && Code(r) == "qr" && r.Json().GetProperty("error").GetString() == QrInvalidMessage, label + "は404 code:\"qr\"");
            // 期限切れの検査は偽の時計を15時間進めるため、認証Cookieの更新ヘッダー（Cache-Control等）が付く。本文は同一、ヘッダーは時計を進めていない無効QRどうしで同一。
            Check(r.Body == invalid[0].R.Body && (label.StartsWith("期限切れ") || r.Headers == invalid[0].R.Headers), label + "の404は本文・ヘッダーが他の無効QRと同一");
            Check(r.Body != denied[0].Good.Body, label + "はイベントの404（codeなし）と区別できる");
            others.Add(r.Body);
        }
        Check(invalid.Count >= 10, "無効QRの種類（行なし・別イベント・本人無効・非参加者・期限切れ・旧版）を網羅した");
        var recorded = await h.Db(async d => await d.EventQrReads.CountAsync() + await d.EventQrOperations.CountAsync(x => x.Kind == "Read") + await d.Audits.CountAsync(x => x.Action == "CheckinQrRead"));
        Check(recorded == 0, "無効な読取は EventQrReads・EventQrOperations・Audits のどれにも記録されない");
        // 無効な操作番号を使い回しても、有効なQRなら通常どおり記録される（無効読取の操作番号は消費されない）
        var reuse = ReadSeeds.Op();
        Check((await ReadSeeds.Read(mg, E, reuse, ReadSeeds.RandomToken())).Code == 404 && (await ReadSeeds.Read(mg, E, reuse, tReissued)).Code == 200, "無効読取は操作番号を消費しない");
        // 再発行で旧QRの読取記録は消えず、読取時の版は現在の版（2）
        Check((await h.Db(async d => await d.EventQrReads.AsNoTracking().SingleAsync())).TokenVersion == 2, "再発行後のQRの読取は現在の版（2）を TokenVersion に記録する");

        // ---- 監査ログの表示名 ---------------------------------------------------------------------------------------
        var auditView = await adm.Get($"/api/ui/events/{E}/audit");
        var rows = auditView.Json().GetProperty("rows").EnumerateArray().ToArray();
        Check(auditView.Code == 200 && rows.Any(r => r.GetProperty("action").GetString() == "受付QR読取") && !rows.Any(r => r.GetProperty("action").GetString() == "その他の操作"), "監査ログの表示名は「受付QR読取」");
        others.Add(auditView.Body);

        // ---- 強制失敗は全体を巻き戻す ------------------------------------------------------------------------------------
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_read_audit BEFORE INSERT ON Audits WHEN NEW.Action = 'CheckinQrRead' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var beforeFail = await State(h);
        var failed = await ReadSeeds.Read(mg, E, ReadSeeds.Op(), tReissued);
        Check(failed.Code == 500 && NoStore(failed) && !failed.Body.Contains("forced") && !failed.Body.Contains("Audits") && beforeFail == await State(h), "監査の書込み失敗は500（詳細なし）で、読取・操作記録も含めて全体を巻き戻す");
        others.Add(failed.Body);
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_read_audit;"));
        Check((await ReadSeeds.Read(mg, E, ReadSeeds.Op(), tReissued)).Code == 200, "原因が消えれば成功する");

        // ---- トークン平文・ハッシュの漏れ ------------------------------------------------------------------------------
        var dump = JsonSerializer.Serialize(await h.Db(async d => await d.Audits.AsNoTracking().ToListAsync())) + JsonSerializer.Serialize(await h.Db(async d => await d.EventQrOperations.AsNoTracking().ToListAsync())) +
                   JsonSerializer.Serialize(await h.Db(async d => await d.EventQrReads.AsNoTracking().ToListAsync())) + JsonSerializer.Serialize(await h.Db(async d => await d.ReceptionOperations.AsNoTracking().ToListAsync()));
        var allHashes = tokens.Where(t => t.Length == 43).Select(t => AuthenticationSession.Hash("event-checkin-qr:" + t)).ToList();
        var bytes = DbBytes(h);
        Check(tokens.Where(t => t.Length == 43).All(t => !dump.Contains(t) && !h.Logs.Text.Contains(t) && !others.Any(x => x.Contains(t)) && !Contains(bytes, t)), "トークン平文は Audits・操作記録・読取・ログ・エラー応答・DBファイルのバイト列にない");
        Check(allHashes.All(x => !dump.Contains(x) && !h.Logs.Text.Contains(x) && !others.Any(y => y.Contains(x))), "トークンのハッシュも Audits・操作記録・読取・ログ・エラー応答にない");
        Console.WriteLine($"  QR読取の記録: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
