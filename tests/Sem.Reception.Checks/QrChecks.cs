using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static Seeds;

/// <summary>
/// 受付QRの発行・再発行・本人状態API（GET／POST /api/ui/events/{id}/checkin-qr。WP19 PR①）の検査。実HTTP経路・合成DB・偽の時計。
/// 同時再発行は QrConcurrencyChecks.cs、流量制限は QrLimitChecks.cs。トークン平文は本人のGET／POST応答だけに出ることを、応答・監査・ログ・DBバイト列で確かめる。
/// </summary>
static class QrChecks
{
    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var pa = await h.SeedUser("pa", "合成 演奏者"); var sp = await h.SeedUser("sp", "合成 観覧者"); var np = await h.SeedUser("np", "合成 非参加者");
        var admin = await h.SeedUser("adm", "合成 全体管理者", admin: true); var mgr = await h.SeedUser("mgr", "合成 担当管理者");
        var gone = await h.SeedUser("gone", "合成 削除済み曲だけの演奏者"); var oth = await h.SeedUser("oth", "合成 別イベントの演奏者"); var pb = await h.SeedUser("pb", "合成 演奏者B");
        const string E = "rq1", E2 = "rq2", EH = "rq-h";
        await SeedEvent(h, E, admins: mgr); await SeedEvent(h, E2); await SeedEvent(h, EH, active: "hidden", admins: mgr);
        await Assign(h, E, "s1", "gt", pa); await Spectate(h, E, sp); await Assign(h, E, "sx", "gt", gone); await Assign(h, E2, "s1", "gt", oth); await Assign(h, E, "s2", "vo", pb);
        await Assign(h, EH, "s1", "gt", pa); await Assign(h, EH, "s2", "gt", mgr); // 非公開イベント：演奏者（非管理者）と、担当管理者である演奏者
        var anon = h.NewClient();
        var (a, _) = await h.Login(pa); var (s, _) = await h.Login(sp); var (n, _) = await h.Login(np); var (adm, _) = await h.Login(admin); var (mg, _) = await h.Login(mgr);
        var (g, _) = await h.Login(gone); var (o, _) = await h.Login(oth); var (b, _) = await h.Login(pb);
        foreach (var x in new[] { a, s, n, adm, mg, g, o, b }) await x.Csrf();
        var secrets = new List<string>(); // 発行された全トークン（平文）。本人の応答以外へ出ないことを最後に確かめる
        var others = new List<string>();  // 本人のGET／POST以外の応答本文

        // ---- 認証（入力検査・存在確認より先） ------------------------------------------------------------------------
        var s0 = await State(h);
        var anonGet = await anon.Get(Path(E)); var anonPost = await Issue(anon, E, 0);
        Check(anonGet.Code == 401 && NoStore(anonGet) && anonPost.Code == 401 && NoStore(anonPost), "未認証はGET・POSTとも401・no-store");
        Check((await IssueRaw(anon, E, "{}")).Code == 401 && (await anon.Get(Path("nonexistent"))).Code == 401 && (await Issue(anon, "nonexistent", 0)).Code == 401, "未認証は入力検査・存在確認より先に401");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{kind}/{pa.Id}")).Code == 200, "限定Cookie準備 " + kind);
            limited.ResetCsrf();
            Check((await limited.Get(Path(E))).Code == 403 && (await Issue(limited, E, 0)).Code == 403 && (await IssueRaw(limited, E, "{}")).Code == 403, "限定Cookie(" + kind + ")はGET・POSTとも403（入力検査より先）");
        }
        var dis = await h.SeedUser("dis"); var unc = await h.SeedUser("unc"); var stamp = await h.SeedUser("stamp"); var rev = await h.SeedUser("rev");
        foreach (var u in new[] { dis, unc, stamp, rev }) await Spectate(h, E, u);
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
            Check((await cl.Get(Path(E))).Code == 401 && (await Issue(cl, E, 0)).Code == 401, label + "（参加者でも）はGET・POSTとも401");
        Check(s0 == await State(h), "認証エラーでは何も書かない");

        // ---- 非担当・不明・非参加者・Hidden非管理者は区別できない同じ404（入力検査の結果も返さない） ------------------------------
        var longId = new string('x', 300);
        var denied = new List<(string Label, Resp Get, Resp Post, Resp PostBad)>();
        async Task Deny(string label, Client c, string e) => denied.Add((label, await c.Get(Path(e)), await Issue(c, e, 0), await IssueRaw(c, e, "{}")));
        await Deny("非参加者", n, E); await Deny("全体管理者（非参加者）", adm, E); await Deny("担当管理者（非参加者）", mg, E); await Deny("不明なイベント", a, "nonexistent");
        await Deny("削除済みの曲だけの演奏者", g, E); await Deny("別イベントの演奏者", o, E); await Deny("Hidden非管理者の演奏者", a, EH); await Deny("長すぎるID", a, longId);
        foreach (var d in denied)
        {
            Check(d.Get.Code == 404 && d.Post.Code == 404 && d.PostBad.Code == 404 && NoStore(d.Get) && NoStore(d.Post), d.Label + "は404（GET・POST・不正な本文のPOSTとも）");
            Check(d.Get.Body == denied[0].Get.Body && d.Post.Body == denied[0].Get.Body && d.PostBad.Body == denied[0].Get.Body && d.Get.Headers == denied[0].Get.Headers && d.Post.Headers == denied[0].Get.Headers, d.Label + "の404は本文・ヘッダーが他と同一");
            others.Add(d.Get.Body);
        }
        Check(s0 == await State(h), "権限エラーでは何も書かない");
        var hiddenAdmin = await mg.Get(Path(EH));
        Check(hiddenAdmin.Code == 200 && hiddenAdmin.Json().GetProperty("issued").GetBoolean() == false, "Hiddenでも管理者である演奏者は対象（200）");

        // ---- 境界・入力検査 -----------------------------------------------------------------------------------------
        Check((await a.Get(Path(E) + "?x=1")).Code == 400 && (await a.Send(HttpMethod.Post, Path(E) + "?x=1", "{\"expectedVersion\":0}")).Code == 400, "クエリ文字列は400");
        Check((await a.Send(HttpMethod.Get, Path(E), "x", sendOrigin: false, csrfHeader: false)).Code == 400, "GETの本文は400");
        Check((await a.Send(HttpMethod.Put, Path(E), "{}")).Code is 404 or 405 && (await a.Send(HttpMethod.Delete, Path(E), null)).Code is 404 or 405, "GET・POST以外は受け付けない");
        Check((await a.Send(HttpMethod.Post, Path(E), "{\"expectedVersion\":0}", origin: "https://evil.example")).Code == 403, "Origin不一致は403");
        Check((await a.Send(HttpMethod.Post, Path(E), "{\"expectedVersion\":0}", csrfHeader: false)).Code == 400, "CSRFなしは400");
        Check((await a.Send(HttpMethod.Post, Path(E), "{\"expectedVersion\":0}", contentType: "text/plain")).Code == 415, "application/json以外は415");
        var big = await IssueRaw(a, E, "{\"expectedVersion\":0,\"x\":\"" + new string('a', Sem.Web.Runtime.CheckinQrEndpoints.BodyLimit) + "\"}");
        Check(big.Code == 413 && NoStore(big), "本文が上限（1KiB）を超えれば413");
        string In(string raw) { var r = IssueRaw(a, E, raw).GetAwaiter().GetResult(); return r.Code + ":" + Code(r) + (NoStore(r) ? "" : ":cache"); }
        Check(In("not json") == "400:body" && In("[]") == "400:body" && In("null") == "400:body" && In("{}") == "400:body" && In("\"x\"") == "400:body", "JSONでない・オブジェクト以外・空は400 body");
        foreach (var raw in new[] { "{\"expectedVersion\":0,\"x\":1}", "{\"x\":0}", "{\"expectedVersion\":0,\"expectedVersion\":0}", "{\"\\ud800\":0}" })
            Check(In(raw) == "400:body", "余分・別名・重複・孤立サロゲートの項目は400 body " + raw + " => " + In(raw));
        foreach (var v in new[] { "\"0\"", "null", "true", "1.5", "-1", "9007199254740993", "1e400", "[]", "{}", "0.0e0x" })
            Check(In("{\"expectedVersion\":" + v + "}") is "400:expectedVersion" or "400:body", "expectedVersion不正は400 " + v);
        Check(s0 == await State(h), "入力エラーでは何も書かない");

        // ---- 未発行の状態 ---------------------------------------------------------------------------------------------
        var g0 = await a.Get(Path(E)); var j0 = g0.Json();
        Check(g0.Code == 200 && NoStore(g0) && !j0.GetProperty("issued").GetBoolean() && j0.GetProperty("version").GetInt64() == 0 && !j0.GetProperty("expired").GetBoolean() && !j0.GetProperty("displayable").GetBoolean() &&
              j0.GetProperty("reception").GetString() == "none" && j0.GetProperty("expiresAt").GetString() == "2026-12-01T14:59:59.999Z" && !j0.TryGetProperty("url", out _) && !j0.TryGetProperty("qrSvg", out _), "未発行：issued=false・版0・期限は開催日（日本時間）の終わり・url／qrSvgなし");

        // ---- 初回発行 ------------------------------------------------------------------------------------------------
        var i1 = await Issue(a, E, 0); var ij = i1.Json();
        Check(i1.Code == 200 && NoStore(i1) && ij.GetProperty("version").GetInt64() == 1 && ij.GetProperty("expiresAt").GetString() == "2026-12-01T14:59:59.999Z", "初回発行は200・版1・期限");
        var t1 = TokenOf(i1); secrets.Add(t1);
        var url1 = ij.GetProperty("url").GetString()!; var svg1 = ij.GetProperty("qrSvg").GetString()!;
        Check(url1 == h.Origin + "/#/checkin?token=" + t1 && t1.Length == 43 && System.Text.RegularExpressions.Regex.IsMatch(t1, "^[A-Za-z0-9_-]{43}$"), "URLは公開オリジンのフラグメント（Hostヘッダーを使わない）・トークンは43文字のBase64Url");
        Check(svg1.StartsWith("<svg ") && svg1.Contains("受付QR") && !svg1.Contains("プロフィールQR") && !svg1.Contains("<script") && !svg1.Contains("href") && !svg1.Contains(t1), "QRはサーバー生成の固定構造SVG（スクリプト・リンクなし・トークンの文字列を含まない）");
        var row1 = await h.Db(async d => await d.EventParticipantQrs.AsNoTracking().SingleAsync(x => x.EventId == E && x.UserId == pa.Id));
        Check(row1.RowVersion == 1 && row1.TokenHash == AuthenticationSession.Hash("event-checkin-qr:" + t1) && row1.TokenHash.Length == 64 && row1.TokenHash != AuthenticationSession.Hash("profile-qr:" + t1), "DBはevent-checkin-qr:接頭辞のSHA-256（64桁）だけで、プロフィールQRの接頭辞とは別");
        Check(row1.ProtectedToken.Length > 0 && !row1.ProtectedToken.Contains(t1) && row1.ProtectedToken != t1, "ProtectedTokenは保護済み（平文でない）");
        var audits1 = await h.Db(async d => await d.Audits.AsNoTracking().ToListAsync());
        Check(audits1.Count == 1 && audits1[0].Action == "CheckinQrIssued" && audits1[0].EntityId == E && audits1[0].ActorId == pa.Id, "監査は種類・本人・イベントIDだけを1行（同じコミット）");
        var gi = await a.Get(Path(E)); var gj = gi.Json();
        Check(gi.Code == 200 && gj.GetProperty("issued").GetBoolean() && gj.GetProperty("version").GetInt64() == 1 && gj.GetProperty("displayable").GetBoolean() && gj.GetProperty("url").GetString() == url1 && gj.GetProperty("qrSvg").GetString() == svg1 && gj.GetProperty("reception").GetString() == "none", "発行後のGETは同じQRを再表示する");
        Check((await a.Get(Path(E))).Body == gi.Body, "GETは冪等（読むだけで何も変わらない）");

        // 観覧者も発行できる。他人・他イベントの行へ影響しない
        var si = await Issue(s, E, 0); var ts = TokenOf(si); secrets.Add(ts);
        Check(si.Code == 200 && si.Json().GetProperty("version").GetInt64() == 1 && ts != t1, "観覧者も発行できる（別のトークン・版1）");
        var gs = await s.Get(Path(E));
        Check(gs.Json().GetProperty("url").GetString() == h.Origin + "/#/checkin?token=" + ts && !gs.Body.Contains(t1), "本人のGETは自分のQRだけ");
        Check((await h.Db(async d => await d.EventParticipantQrs.AsNoTracking().SingleAsync(x => x.EventId == E && x.UserId == pa.Id))).TokenHash == row1.TokenHash, "他人の発行は自分の行を変えない");

        // ---- 版違い（409） ------------------------------------------------------------------------------------------
        var sv = await State(h);
        foreach (var wrong in new long[] { 0, 2, 7 })
        {
            var r = await Issue(a, E, wrong);
            Check(r.Code == 409 && NoStore(r) && Code(r) == "versionChanged" && r.Json().GetProperty("currentVersion").GetInt64() == 1 && !r.Body.Contains(t1), "版違い(" + wrong + ")は409 versionChanged＋現在の版");
            others.Add(r.Body);
        }
        Check(sv == await State(h), "版違いでは何も書かない（旧QRは有効のまま）");
        var unissuedWrong = await Issue(b, E, 1);
        Check(unissuedWrong.Code == 409 && unissuedWrong.Json().GetProperty("currentVersion").GetInt64() == 0, "未発行で版1を期待すれば409（現在の版0）");

        // ---- 再発行：旧ハッシュは無効になる ---------------------------------------------------------------------------------
        var i2 = await Issue(a, E, 1); var t2 = TokenOf(i2); secrets.Add(t2);
        Check(i2.Code == 200 && i2.Json().GetProperty("version").GetInt64() == 2 && t2 != t1, "再発行は版2・新しいトークン");
        var row2 = await h.Db(async d => await d.EventParticipantQrs.AsNoTracking().SingleAsync(x => x.EventId == E && x.UserId == pa.Id));
        var oldHash = AuthenticationSession.Hash("event-checkin-qr:" + t1);
        Check(row2.RowVersion == 2 && row2.TokenHash == AuthenticationSession.Hash("event-checkin-qr:" + t2) && row2.TokenHash != row1.TokenHash && row2.ProtectedToken != row1.ProtectedToken, "再発行でハッシュと保護済みトークンを置換し版+1");
        Check(await h.Db(async d => await d.EventParticipantQrs.AnyAsync(x => x.TokenHash == oldHash)) == false && !Contains(DbBytes(h), t1), "旧ハッシュはDBに残らない（旧QRは即無効）・旧トークンの平文もDBにない");
        Check((await a.Get(Path(E))).Json().GetProperty("url").GetString() == h.Origin + "/#/checkin?token=" + t2 && (await h.Db(async d => await d.Audits.CountAsync(x => x.Action == "CheckinQrIssued"))) == 3, "GETは新しいQR・発行ごとに監査1行");
        Check((await Issue(a, E, 1)).Code == 409, "旧い版での再発行は409");

        // ---- 受付状態の表示（読むだけ。本PRは書かない） ----------------------------------------------------------------------
        await h.Db(async d =>
        {
            d.EventReceptions.Add(new EventReception { Id = "rc-1", EventId = E, UserId = pa.Id, At = "2026-12-01T09:00:00.000Z", ActorId = admin.Id, Method = "Manual", Note = "" });
            d.EventReceptions.Add(new EventReception { Id = "rc-0", EventId = E, UserId = sp.Id, At = "2026-12-01T09:00:00.000Z", ActorId = admin.Id, Method = "Manual", Note = "", CancelledAt = "2026-12-01T09:30:00.000Z", CancelledBy = admin.Id });
            await d.SaveChangesAsync();
        });
        Check((await a.Get(Path(E))).Json().GetProperty("reception").GetString() == "received" && (await s.Get(Path(E))).Json().GetProperty("reception").GetString() == "none" && (await b.Get(Path(E))).Json().GetProperty("reception").GetString() == "none", "受付済みは received、取消済み・未受付は none");
        await h.Db(async d => await d.EventReceptions.ExecuteDeleteAsync());

        // ---- 復号不可（鍵の喪失・改ざん）は表示不可（displayable:false）。再発行で回復する ---------------------------------------------
        var protector = h.App.Services.GetRequiredService<IDataProtectionProvider>();
        async Task SetProtected(string value) => await h.Db(async d => await d.EventParticipantQrs.Where(x => x.EventId == E && x.UserId == pa.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.ProtectedToken, value)));
        var wrongPurpose = protector.CreateProtector("other-purpose").Protect(t2);
        var wrongToken = protector.CreateProtector(CheckinQrService.ProtectorPurpose).Protect(t1); // 正しい目的・別のトークン（ハッシュ不一致）
        var notBase64 = "!!!not-protected!!!";
        foreach (var (value, label) in new[] { (wrongPurpose, "別の目的の暗号文"), (wrongToken, "ハッシュが一致しないトークン"), (notBase64, "暗号文でない値"), ("", "空") })
        {
            await SetProtected(value);
            var r = await a.Get(Path(E)); var rj = r.Json();
            Check(r.Code == 200 && rj.GetProperty("issued").GetBoolean() && rj.GetProperty("version").GetInt64() == 2 && !rj.GetProperty("displayable").GetBoolean() && !rj.TryGetProperty("url", out _) && !rj.TryGetProperty("qrSvg", out _) && !r.Body.Contains(t1) && !r.Body.Contains(t2), "復号不可（" + label + "）は displayable:false・url／qrSvgなし・500にしない");
        }
        var i3 = await Issue(a, E, 2); var t3 = TokenOf(i3); secrets.Add(t3);
        Check(i3.Code == 200 && i3.Json().GetProperty("version").GetInt64() == 3 && (await a.Get(Path(E))).Json().GetProperty("displayable").GetBoolean(), "復号不可でも再発行で回復する（版+1）");

        // ---- 参加の解除後は404（QRの行は残っても使えない） ---------------------------------------------------------------
        await h.Db(async d => await d.EventSpectators.Where(x => x.EventId == E && x.UserId == sp.Id).ExecuteDeleteAsync());
        var removedGet = await s.Get(Path(E)); var removedPost = await Issue(s, E, 1);
        Check(removedGet.Code == 404 && removedPost.Code == 404 && removedGet.Body == denied[0].Get.Body && removedPost.Body == denied[0].Get.Body && removedGet.Headers == denied[0].Get.Headers, "観覧を取り消した本人は404（同じ本文）");
        await Assign(h, E, "s3", "vo", sp);
        Check((await s.Get(Path(E))).Json().GetProperty("version").GetInt64() == 1, "参加に戻れば前の発行状態のまま");
        await h.Db(async d => await d.Songs.Where(x => x.Id == E + ":s3").ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, "2026-02-01T00:00:00.000Z")));
        Check((await s.Get(Path(E))).Code == 404 && (await Issue(s, E, 1)).Code == 404, "演奏の曲が削除されれば参加者でなくなり404");
        await h.Db(async d => await d.Songs.Where(x => x.Id == E + ":s3").ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, (string?)null)));

        // ---- 期限（開催日の日本時間23:59:59.999まで） --------------------------------------------------------------------
        // セッションの有効期間は偽の時計に従うため、時計は同日内（15時間）だけ進める。開催日が本日（JST）のイベントで期限の境界を確かめる。
        const string EX = "rq-exp";
        await SeedEvent(h, EX, date: "2026-10-26T10:00:00.000Z"); await Spectate(h, EX, pa); await Spectate(h, EX, sp);
        var ex1 = await Issue(a, EX, 0); secrets.Add(TokenOf(ex1));
        Check(ex1.Code == 200 && ex1.Json().GetProperty("expiresAt").GetString() == "2026-10-26T14:59:59.999Z", "開催日（JST）の終わりまで有効");
        var edge = DateTimeOffset.Parse("2026-10-26T14:59:59.999Z");
        h.Clock.Now = edge;
        var atEdge = await a.Get(Path(EX));
        Check(atEdge.Code == 200 && atEdge.Json().GetProperty("expired").GetBoolean() == false && atEdge.Json().GetProperty("displayable").GetBoolean() && (await Issue(a, EX, 1)).Code == 200, "期限ちょうど（23:59:59.999 JST）は有効：表示でき、再発行もできる");
        h.Clock.Now = edge.AddMilliseconds(1);
        var afterEdge = await a.Get(Path(EX)); var aj = afterEdge.Json();
        Check(afterEdge.Code == 200 && aj.GetProperty("expired").GetBoolean() && !aj.GetProperty("displayable").GetBoolean() && aj.GetProperty("issued").GetBoolean() && !aj.TryGetProperty("url", out _), "期限の1ミリ秒後は expired:true・表示しない");
        var sExp = await State(h);
        var exp1 = await Issue(a, EX, 2); var exp2 = await Issue(a, EX, 0); var exp3 = await Issue(s, EX, 0);
        Check(exp1.Code == 409 && Code(exp1) == "expired" && exp2.Code == 409 && Code(exp2) == "expired" && exp3.Code == 409 && Code(exp3) == "expired" && NoStore(exp1) && sExp == await State(h), "期限後の発行・再発行は409 expired（版違いより先）・何も書かない");
        h.Clock.Now = DateTimeOffset.Parse("2026-10-26T00:00:00Z");
        // 日本時間の日付境界：UTCでは前日でも日本時間の翌日になる開催時刻
        await SeedEvent(h, "rq-jst", date: "2026-12-01T16:00:00.000Z"); await SeedEvent(h, "rq-off", date: "2026-12-01T23:30:00+09:00");
        await Spectate(h, "rq-jst", pa); await Spectate(h, "rq-off", pa);
        Check((await a.Get(Path("rq-jst"))).Json().GetProperty("expiresAt").GetString() == "2026-12-02T14:59:59.999Z" && (await a.Get(Path("rq-off"))).Json().GetProperty("expiresAt").GetString() == "2026-12-01T14:59:59.999Z", "期限は開催日（日本時間）の終わり（UTC表記・オフセット付きの開催日時も同じ）");
        await h.Db(async d => await d.SessionEvents.Where(x => x.Id == "rq-off").ExecuteUpdateAsync(u => u.SetProperty(x => x.ScheduledDate, "not-a-date")));
        Check((await a.Get(Path("rq-off"))).Code == 404 && (await Issue(a, "rq-off", 0)).Code == 404, "開催日時が読めないイベントは404");

        // ---- 監査ログの表示名 ---------------------------------------------------------------------------------------
        var auditView = await adm.Get($"/api/ui/events/{E}/audit");
        var rows = auditView.Json().GetProperty("rows").EnumerateArray().ToArray();
        Check(auditView.Code == 200 && rows.Any(r => r.GetProperty("action").GetString() == "受付QR発行") && !rows.Any(r => r.GetProperty("action").GetString() == "その他の操作") && !secrets.Any(auditView.Body.Contains), "監査ログの表示名は「受付QR発行」（トークンを含まない）");
        others.Add(auditView.Body);

        // ---- 強制失敗は全体を巻き戻す ------------------------------------------------------------------------------------
        h.Clock.Now = DateTimeOffset.Parse("2026-10-26T00:00:00Z");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_qr_audit BEFORE INSERT ON Audits WHEN NEW.Action = 'CheckinQrIssued' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var before = await State(h); var failedUpdate = await Issue(a, E, 3); var failedInsert = await Issue(b, E, 0);
        Check(failedUpdate.Code == 500 && failedInsert.Code == 500 && NoStore(failedUpdate) && !failedUpdate.Body.Contains("forced") && !failedUpdate.Body.Contains("Audits") && !failedInsert.Body.Contains("forced") && before == await State(h), "監査の書込み失敗は500（詳細なし）で、再発行の更新も初回の追加も全体を巻き戻す");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_qr_audit;"));
        var healed = await Issue(a, E, 3); secrets.Add(TokenOf(healed));
        Check(healed.Code == 200 && healed.Json().GetProperty("version").GetInt64() == 4, "原因が消えれば同じ版で成功する（巻戻しで版は進んでいない）");
        var tb = TokenOf(await Issue(b, E, 0)); secrets.Add(tb);

        // ---- トークン平文の漏れ（本人のGET／POST以外へ出ない） --------------------------------------------------------------
        var dump = JsonSerializer.Serialize(await h.Db(async d => await d.Audits.AsNoTracking().ToListAsync())) + JsonSerializer.Serialize(await h.Db(async d => await d.EventQrOperations.AsNoTracking().ToListAsync()));
        var allHashes = await h.Db(async d => await d.EventParticipantQrs.AsNoTracking().Select(x => x.TokenHash).ToListAsync());
        var bytes = DbBytes(h);
        var liveTokens = await Task.WhenAll(new[] { a, s, b }.Select(async c => (await c.Get(Path(E))).Json().TryGetProperty("url", out var u) ? u.GetString()!.Split("token=")[1] : ""));
        Check(secrets.All(t => !dump.Contains(t) && !h.Logs.Text.Contains(t) && !others.Any(x => x.Contains(t))), "トークン平文は Audits・操作記録・ログ・本人以外の応答（404／409／監査ログ）に出ない");
        Check(secrets.All(t => !Contains(bytes, t)) && secrets.Count >= 7, "トークン平文はDBファイルのバイト列にない（旧トークンも）");
        Check(allHashes.Count >= 3 && allHashes.All(x => !dump.Contains(x) && !others.Any(y => y.Contains(x)) && !h.Logs.Text.Contains(x)) && liveTokens.All(t => t.Length == 43) && liveTokens.Distinct().Count() == 3, "ハッシュも Audits・ログ・他の応答に出ない／各本人のQRは別々");
        Console.WriteLine($"  受付QR発行・再発行・本人状態: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
