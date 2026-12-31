using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static Seeds;

/// <summary>
/// 受付一覧・履歴の読取API（GET /api/ui/events/{id}/receptions。WP19 PR⑤）の検査。実HTTP経路・合成DB・偽の時計。
/// EventReceptions／EventQrReads には書込み経路がまだ無い（PR②〜④）ので、検査のシードで直接作る（この検査プロジェクトの合成DBだけ）。
/// 権限（401／403／同一の404）・参加者と状態の網羅・上限200と並び順・秘密（トークン・ハッシュ・メール）が出ないこと・受付メモ・流量制限を確かめる。
/// </summary>
static class ListChecks
{
    static string ListPath(string e) => $"/api/ui/events/{e}/receptions";
    static string T(int second) => DateTimeOffset.Parse("2026-12-01T01:00:00Z").AddSeconds(second).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    static EventQrRead Read(string e, string id, Seed who, Seed actor, int second) => new() { Id = id, EventId = e, UserId = who.Id, ActorId = actor.Id, TokenVersion = 1, At = T(second) };
    static EventReception Manual(string e, string id, Seed who, Seed actor, int second, string note = "", Seed? cancelledBy = null, int cancelSecond = 0) => new()
    {
        Id = id, EventId = e, UserId = who.Id, ActorId = actor.Id, At = T(second), Method = "Manual", Note = note,
        CancelledAt = cancelledBy is null ? null : T(cancelSecond), CancelledBy = cancelledBy?.Id
    };

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var adm = await h.SeedUser("ladm", "合成 全体管理者", admin: true); var mgr = await h.SeedUser("lmgr", "合成 担当管理者"); var mgr2 = await h.SeedUser("lmgr2", "合成 別イベントの担当管理者");
        var p1 = await h.SeedUser("lp1", "合成 受付済みの演奏者"); var p2 = await h.SeedUser("lp2", "合成 取消後に再受付した演奏者"); var p3 = await h.SeedUser("lp3", "合成 取消だけの演奏者");
        var p4 = await h.SeedUser("lp4", "合成 未受付の演奏者"); var s1 = await h.SeedUser("ls1", "合成 読取だけの観覧者"); var s2 = await h.SeedUser("ls2", "合成 未受付の観覧者");
        var gone = await h.SeedUser("lgone", "合成 参加を解除した人"); var del = await h.SeedUser("ldel", "合成 削除済みの曲だけの演奏者"); var np = await h.SeedUser("lnp", "合成 非参加者");
        const string E = "rl-e", E2 = "rl-e2", EH = "rl-h", EX = "rl-x";
        await SeedEvent(h, E, admins: mgr); await SeedEvent(h, E2, admins: mgr2); await SeedEvent(h, EH, active: "hidden", admins: mgr); await SeedEvent(h, EX, admins: mgr);
        await Assign(h, E, "s1", "vo", p1); await Assign(h, E, "s1", "gt", p2); await Assign(h, E, "s2", "vo", p3); await Assign(h, E, "s2", "gt", p4); await Assign(h, E, "sx", "vo", del);
        await Spectate(h, E, s1); await Spectate(h, E, s2); await Assign(h, E, "s3", "vo", mgr); // 担当管理者自身も参加者
        await Assign(h, E2, "s1", "vo", np);
        await h.Db(async d =>
        {
            // 並び順の検査用の読み仮名（空は表示名で並ぶ）
            d.UserProfiles.Add(new UserProfile { UserId = p1.Id, Reading = "あ" }); d.UserProfiles.Add(new UserProfile { UserId = p2.Id, Reading = "い" });
            // 秘密が一覧へ出ないことの検査用に、受付QRの行を作る（一覧はこの表を読まない）
            d.EventParticipantQrs.Add(new EventParticipantQr { EventId = E, UserId = p1.Id, RowVersion = 1, TokenHash = new string('A', 64), ProtectedToken = "PROTECTED-TOKEN-MARKER-0123456789" });
            // p1：QR読取（鈴木→管理者mgr）→ 受付済み（QR・メモあり）
            d.EventQrReads.Add(Read(E, "rd-p1", p1, mgr, 100));
            d.EventReceptions.Add(new EventReception { Id = "rc-p1", EventId = E, UserId = p1.Id, ActorId = mgr.Id, At = T(110), Method = "QR", ReadId = "rd-p1", Note = "メモ：受付済みの人のメモ" });
            // p2：手動で受付 → 取消（adm）→ 再受付（新しい行）。読取が2回
            d.EventQrReads.Add(Read(E, "rd-p2a", p2, mgr, 50)); d.EventQrReads.Add(Read(E, "rd-p2b", p2, adm, 300));
            d.EventReceptions.Add(Manual(E, "rc-p2-old", p2, mgr, 60, "メモ：取消された受付のメモ", cancelledBy: adm, cancelSecond: 200));
            d.EventReceptions.Add(Manual(E, "rc-p2-new", p2, adm, 310, "メモ：再受付"));
            // p3：受付して取消しただけ（状態は未受付）
            d.EventReceptions.Add(Manual(E, "rc-p3", p3, mgr, 120, "", cancelledBy: mgr, cancelSecond: 130));
            // s1：読取だけ（受付なし）
            d.EventQrReads.Add(Read(E, "rd-s1", s1, adm, 400));
            // gone：参加を解除済み（受付履歴だけ残る）
            d.EventReceptions.Add(Manual(E, "rc-gone", gone, mgr, 20));
            d.EventReceptionStates.Add(new EventReceptionState { EventId = E, UserId = p1.Id, RowVersion = 1 });
            d.EventReceptionStates.Add(new EventReceptionState { EventId = E, UserId = p2.Id, RowVersion = 3 });
            d.EventReceptionStates.Add(new EventReceptionState { EventId = E, UserId = p3.Id, RowVersion = 2 });
            // 別イベントの行は混ざらない
            d.EventReceptions.Add(Manual(E2, "rc-other", np, mgr2, 5, "メモ：別イベント"));
            await d.SaveChangesAsync();
        });
        var anon = h.NewClient();
        var (cadm, _) = await h.Login(adm); var (cmgr, _) = await h.Login(mgr); var (cmgr2, _) = await h.Login(mgr2); var (cp1, _) = await h.Login(p1); var (cnp, _) = await h.Login(np); var (cs1, _) = await h.Login(s1);
        foreach (var x in new[] { cadm, cmgr, cmgr2, cp1, cnp, cs1 }) await x.Csrf();
        var before = await State(h);

        // ---- 認証 ----------------------------------------------------------------------------------------------------
        var a401 = await anon.Get(ListPath(E)); var a401x = await anon.Get(ListPath("nonexistent"));
        Check(a401.Code == 401 && NoStore(a401) && a401x.Code == 401 && a401x.Body == a401.Body, "未認証は401・no-store（存在確認より先）");
        foreach (var kind in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            await limited.Get($"/test/limited-cookie/{kind}/{adm.Id}"); limited.ResetCsrf();
            Check((await limited.Get(ListPath(E))).Code == 403, "限定Cookie(" + kind + ")は管理者本人でも403");
        }
        var dis = await h.SeedUser("ldis", admin: true); var (cd, _) = await h.Login(dis);
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == dis.Id)).Enabled = false; await d.SaveChangesAsync(); });
        Check((await cd.Get(ListPath(E))).Code == 401, "停止中の管理者は401");

        // ---- 権限：同じ404（本文・ヘッダー） ---------------------------------------------------------------------------------
        var denied = new List<(string Label, Resp R)>
        {
            ("参加者本人（非管理者）", await cp1.Get(ListPath(E))), ("観覧者（非管理者）", await cs1.Get(ListPath(E))), ("非参加者の一般ユーザー", await cnp.Get(ListPath(E))),
            ("別イベントの担当管理者", await cmgr2.Get(ListPath(E))), ("不明なイベント（全体管理者）", await cadm.Get(ListPath("nonexistent"))), ("不明なイベント（一般）", await cp1.Get(ListPath("nonexistent"))),
            ("長すぎるID", await cadm.Get(ListPath(new string('x', 300))))
        };
        foreach (var (label, r) in denied)
            Check(r.Code == 404 && NoStore(r) && r.Body == denied[0].R.Body && r.Headers == denied[0].R.Headers, label + "は同じ404（本文・ヘッダー同一・no-store）");
        Check(denied.All(x => !x.R.Body.Contains("メモ") && !x.R.Body.Contains("合成")), "404の本文に受付メモ・氏名を含まない");
        Check(before == await State(h), "認証・権限エラーでは何も書かない");
        Check((await cadm.Get(ListPath(E) + "?x=1")).Code == 400 && (await cadm.Send(HttpMethod.Get, ListPath(E), "x", sendOrigin: false, csrfHeader: false)).Code == 400, "クエリ文字列・本文は400");
        Check((await cadm.Post(ListPath(E), new { })).Code is 404 or 405 or 400 && (await cadm.Send(HttpMethod.Put, ListPath(E), "{}")).Code is 404 or 405 or 400 && (await cadm.Send(HttpMethod.Delete, ListPath(E), null)).Code is 404 or 405 or 400, "GET以外では受け付けない（POST・PUT・DELETEは一覧を返さない）");

        // ---- 管理者（全体・担当）の応答 --------------------------------------------------------------------------------------
        var ra = await cadm.Get(ListPath(E)); var rm = await cmgr.Get(ListPath(E));
        Check(ra.Code == 200 && rm.Code == 200 && NoStore(ra) && NoStore(rm) && ra.Body == rm.Body, "全体管理者・担当管理者は同じ内容の200（no-store）");
        var rh = await cmgr.Get(ListPath(EH)); var rhA = await cadm.Get(ListPath(EH));
        Check(rh.Code == 200 && rhA.Code == 200 && rh.Json().GetProperty("participants").GetArrayLength() == 0, "Hidden（非公開）でも管理者は読め、参加者のいないイベントは空");
        var j = ra.Json();
        var people = j.GetProperty("participants").EnumerateArray().ToDictionary(x => x.GetProperty("userId").GetString()!);
        Check(people.Count == 7 && people.ContainsKey(p1.Id) && people.ContainsKey(p2.Id) && people.ContainsKey(p3.Id) && people.ContainsKey(p4.Id) && people.ContainsKey(s1.Id) && people.ContainsKey(s2.Id) && people.ContainsKey(mgr.Id), "参加者＝現在の演奏登録者と観覧者（担当管理者自身も参加していれば含む）");
        Check(!people.ContainsKey(gone.Id) && !people.ContainsKey(del.Id) && !people.ContainsKey(np.Id) && !people.ContainsKey(adm.Id), "参加を解除した人・削除済みの曲だけの人・別イベントの人・参加していない管理者は参加者に含めない");
        string St(Seed u) => people[u.Id].GetProperty("reception").GetProperty("state").GetString()!;
        Check(St(p1) == "received" && St(p2) == "received" && St(p3) == "none" && St(p4) == "none" && St(s1) == "none" && St(s2) == "none", "状態：受付済み／取消後に再受付は受付済み／取消だけは未受付／未受付／読取だけは未受付");
        var r1 = people[p1.Id].GetProperty("reception"); var r2 = people[p2.Id].GetProperty("reception"); var r3 = people[p3.Id].GetProperty("reception");
        Check(r1.GetProperty("receptionId").GetString() == "rc-p1" && r1.GetProperty("method").GetString() == "QR" && r1.GetProperty("version").GetInt64() == 1 && r1.GetProperty("at").GetString() == T(110) && r1.GetProperty("actorDisplayName").GetString() == "合成 担当管理者", "受付済み：受付ID・方法・版・時刻（UTC）・受付した管理者の表示名");
        Check(r2.GetProperty("receptionId").GetString() == "rc-p2-new" && r2.GetProperty("version").GetInt64() == 3 && r2.GetProperty("method").GetString() == "Manual" && r2.GetProperty("actorDisplayName").GetString() == "合成 全体管理者", "再受付：取消済みの行ではなく新しい行が現在の受付");
        Check(r3.GetProperty("receptionId").ValueKind == JsonValueKind.Null && r3.GetProperty("at").ValueKind == JsonValueKind.Null && r3.GetProperty("method").ValueKind == JsonValueKind.Null && r3.GetProperty("version").GetInt64() == 2 &&
              people[p4.Id].GetProperty("reception").GetProperty("version").GetInt64() == 0, "未受付：受付ID・時刻・方法はnull。版は状態行の値（行なしは0）");
        Check(people[p1.Id].GetProperty("entry").GetString() == "performer" && people[s1.Id].GetProperty("entry").GetString() == "spectator" && people[mgr.Id].GetProperty("entry").GetString() == "performer", "種別：演奏者／観覧者");
        Check(people[p1.Id].GetProperty("reading").GetString() == "あ" && people[s2.Id].GetProperty("reading").GetString() == "" && people[p1.Id].GetProperty("displayName").GetString() == "合成 受付済みの演奏者", "表示名・読み仮名（未設定は空）");
        Check(people[p2.Id].GetProperty("lastRead").GetProperty("at").GetString() == T(300) && people[p2.Id].GetProperty("lastRead").GetProperty("actorDisplayName").GetString() == "合成 全体管理者" &&
              people[s1.Id].GetProperty("lastRead").GetProperty("at").GetString() == T(400) && people[p4.Id].GetProperty("lastRead").ValueKind == JsonValueKind.Null, "最終読取：本人の最新の読取（読取のない人はnull）");
        var order = j.GetProperty("participants").EnumerateArray().Select(x => x.GetProperty("userId").GetString()!).ToArray();
        Check(order[0] == p1.Id && order[1] == p2.Id && order.Length == 7, "参加者は読み仮名（なければ表示名）順");

        // 読取・履歴
        var reads = j.GetProperty("reads").EnumerateArray().ToArray();
        Check(reads.Length == 4 && reads.Select(x => x.GetProperty("at").GetString()).SequenceEqual([T(400), T(300), T(100), T(50)]), "読取は新しい順（挿入順に依らない）");
        Check(reads[0].GetProperty("displayName").GetString() == "合成 読取だけの観覧者" && reads[0].GetProperty("actorDisplayName").GetString() == "合成 全体管理者", "読取の表示名・読取った管理者の表示名");
        var history = j.GetProperty("history").EnumerateArray().ToArray();
        Check(history.Select(x => x.GetProperty("receptionId").GetString()).SequenceEqual(["rc-p2-new", "rc-p3", "rc-p1", "rc-p2-old", "rc-gone"]), "履歴は受付時刻の新しい順（取消済み・参加解除済みの人の行を含む・別イベントの行は含まない）");
        var cancelledRow = history.Single(x => x.GetProperty("receptionId").GetString() == "rc-p2-old");
        Check(cancelledRow.GetProperty("cancelledAt").GetString() == T(200) && cancelledRow.GetProperty("cancelledByDisplayName").GetString() == "合成 全体管理者" && cancelledRow.GetProperty("actorDisplayName").GetString() == "合成 担当管理者", "取消済みは cancelledAt／cancelledByDisplayName で表す");
        var liveRow = history.Single(x => x.GetProperty("receptionId").GetString() == "rc-p1");
        Check(liveRow.GetProperty("cancelledAt").ValueKind == JsonValueKind.Null && liveRow.GetProperty("cancelledByDisplayName").ValueKind == JsonValueKind.Null && liveRow.GetProperty("method").GetString() == "QR" && liveRow.GetProperty("userId").GetString() == p1.Id, "取消されていない行は cancelledAt／cancelledByDisplayName がnull");

        // 受付メモ：管理者の応答にだけ（現在の受付のメモ。履歴には載せない。取消済みの受付のメモは出さない）
        Check(r1.GetProperty("note").GetString() == "メモ：受付済みの人のメモ" && r2.GetProperty("note").GetString() == "メモ：再受付" && r3.GetProperty("note").ValueKind == JsonValueKind.Null, "受付メモは管理者の応答の現在の受付だけに載る");
        Check(!ra.Body.Contains("取消された受付のメモ") && !ra.Body.Contains("別イベント") && history.All(x => !x.TryGetProperty("note", out _)), "取消済みの受付メモ・別イベントの行は応答に出ない（履歴にメモ項目なし）");
        Check(denied.All(x => !x.R.Body.Contains("メモ")) && !(await cp1.Get(ListPath(E))).Body.Contains("メモ"), "管理者以外の応答（404）には受付メモが出ない");

        // 秘密が出ない
        Check(!ra.Body.Contains("PROTECTED-TOKEN-MARKER") && !ra.Body.Contains(new string('A', 64)) && !ra.Body.Contains("TokenHash") && !ra.Body.Contains("ProtectedToken") && !ra.Body.Contains("token") && !ra.Body.Contains("@example.invalid") && !ra.Body.Contains("email", StringComparison.OrdinalIgnoreCase) && !ra.Body.Contains("readId"),
            "応答にトークン・ハッシュ・保護済みトークン・メール・読取IDが出ない");
        Check(!h.Logs.Text.Contains("PROTECTED-TOKEN-MARKER") && !h.Logs.Text.Contains("メモ：") && before == await State(h), "ログにメモ・トークンが出ず、一覧の読取は何も書かない（受付・読取・監査・操作記録とも不変）");

        // ---- 上限200と並び順 -----------------------------------------------------------------------------------------------
        await h.Db(async d =>
        {
            for (var i = 0; i < 250; i++)
            {
                // 挿入順を崩す（時刻の昇順にならないよう、偶数を先に入れる）
                var k = i % 2 == 0 ? i / 2 : 125 + i / 2;
                d.EventQrReads.Add(Read(EX, "xr-" + k.ToString("D3"), s1, adm, 1000 + k)); d.EventReceptions.Add(Manual(EX, "xc-" + k.ToString("D3"), s1, mgr, 1000 + k, "", cancelledBy: adm, cancelSecond: 5000 + k));
            }
            d.EventSpectators.Add(new EventSpectator { EventId = EX, UserId = s1.Id, RegisteredAt = "2026-10-26T00:00:00.000Z", RegisteredBy = s1.Id });
            await d.SaveChangesAsync();
        });
        var big = await cmgr.Get(ListPath(EX)); var bj = big.Json();
        var bigReads = bj.GetProperty("reads").EnumerateArray().Select(x => x.GetProperty("at").GetString()!).ToArray(); var bigHist = bj.GetProperty("history").EnumerateArray().Select(x => x.GetProperty("at").GetString()!).ToArray();
        Check(big.Code == 200 && bigReads.Length == 200 && bigHist.Length == 200, "reads・historyは最大200件");
        Check(bigReads[0] == T(1249) && bigReads[199] == T(1050) && bigReads.SequenceEqual(bigReads.OrderByDescending(x => x, StringComparer.Ordinal)) && bigHist[0] == T(1249) && bigHist[199] == T(1050) && bigHist.SequenceEqual(bigHist.OrderByDescending(x => x, StringComparer.Ordinal)), "上限は最も新しい200件（古い50件を切り捨て）で新しい順");
        // ---- 履歴の続き（GET …/reception-log）：先頭200件の続きを、起点（readsNext／historyNext）から同じ件数ずつ ----
        string LogPath(string e, string kind, string? cursor = null) => $"/api/ui/events/{e}/reception-log?kind={kind}" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
        var readsNext = bj.GetProperty("readsNext").GetString(); var historyNext = bj.GetProperty("historyNext").GetString();
        Check(readsNext is not null && historyNext is not null && (await cmgr.Get(ListPath(EX))).Body.Contains("\"readsNext\""), "250件あると、一覧が続きの起点（readsNext・historyNext）を返す");
        var pr = await cmgr.Get(LogPath(EX, "reads", readsNext)); var ph = await cmgr.Get(LogPath(EX, "history", historyNext));
        var pra = pr.Json().GetProperty("reads").EnumerateArray().Select(x => x.GetProperty("at").GetString()!).ToArray(); var pha = ph.Json().GetProperty("history").EnumerateArray().Select(x => x.GetProperty("at").GetString()!).ToArray();
        Check(pr.Code == 200 && ph.Code == 200 && NoStore(pr) && NoStore(ph) && pra.Length == 50 && pha.Length == 50 && pra[0] == T(1049) && pra[49] == T(1000) && pha[0] == T(1049) && pha[49] == T(1000), "続きは先頭の次から50件で、重複も欠けもない（古い順の末尾まで）");
        Check(pr.Json().GetProperty("next").ValueKind == JsonValueKind.Null && ph.Json().GetProperty("next").ValueKind == JsonValueKind.Null && !pr.Body.Contains("合成@") && !ph.Body.Contains("note"), "末尾の次は null。メールや受付メモは出ない");
        Check((await cmgr.Get(LogPath(EX, "reads"))).Json().GetProperty("reads").GetArrayLength() == 200 && (await cmgr.Get(LogPath(EX, "reads"))).Json().GetProperty("next").GetString() == readsNext, "起点なしは先頭ページで、一覧の先頭と同じ起点を返す");
        foreach (var bad in new[] { $"/api/ui/events/{EX}/reception-log", LogPath(EX, "nope"), LogPath(EX, "reads", "x"), LogPath(EX, "reads", "2026-12-01T01:00:00.000Z|1;DROP"), LogPath(EX, "reads") + "&x=1", LogPath(EX, "reads") + "&kind=history", LogPath(EX, "reads", T(10) + "|99999999999999999999") })
        { var rb = await cmgr.Get(bad); Check(rb.Code == 400 || rb.Code == 500, "不正なクエリは400（または固定語の500）で、成功にしない: " + bad); }
        Check((await anon.Get(LogPath(EX, "reads"))).Code == 401, "ログインしていなければ401");
        var nf1 = await cp1.Get(LogPath(EX, "reads")); var nf2 = await cmgr.Get(LogPath("no-such-event", "reads"));
        Check(nf1.Code == 404 && nf2.Code == 404 && nf1.Body == nf2.Body, "管理者でない人も、存在しないイベントも、同じ本文の404");
        Check(bj.GetProperty("participants")[0].GetProperty("lastRead").GetProperty("at").GetString() == T(1249), "最終読取は上限の影響を受けない最新");

        // ---- 同一時刻の並び（At 降順→rowid 降順＝後に書いた行が先）と上限200の境界 --------------------------------------------
        // EFは1回のSaveChanges内の挿入をキー順に並べ替えるため、1行ずつ保存する。Id はランダム（挿入順と無関係）。先に書いた5行は上限の外へ出る。
        const string EY = "rl-y";
        await SeedEvent(h, EY, admins: mgr);
        var oldU = await h.SeedUser("lyold", "合成 先に書いた人"); var cy = new[] { await h.SeedUser("lyc0", "合成 循環0"), await h.SeedUser("lyc1", "合成 循環1"), await h.SeedUser("lyc2", "合成 循環2") }; var cyNames = new[] { "合成 循環0", "合成 循環1", "合成 循環2" };
        await Spectate(h, EY, s1);
        var wantNames = new List<string>(); var wantIds = new List<string>();
        await h.Db(async d =>
        {
            for (var i = 0; i < 205; i++)
            {
                var holder = i < 5 ? oldU : cy[i % 3]; var rid = "yr-" + Guid.NewGuid().ToString("N"); var cid = "yc-" + Guid.NewGuid().ToString("N");
                d.EventQrReads.Add(Read(EY, rid, holder, mgr, 2000)); d.EventReceptions.Add(Manual(EY, cid, s1, mgr, 2000, "", cancelledBy: adm, cancelSecond: 5000));
                await d.SaveChangesAsync(); d.ChangeTracker.Clear();
                if (i >= 5) wantNames.Insert(0, cyNames[i % 3]); wantIds.Insert(0, cid);
            }
        });
        var same1 = (await cmgr.Get(ListPath(EY))).Json(); var same2 = (await cmgr.Get(ListPath(EY))).Json();
        string[] ReadNames(JsonElement j) => j.GetProperty("reads").EnumerateArray().Select(x => x.GetProperty("displayName").GetString()!).ToArray();
        string[] HistIds(JsonElement j) => j.GetProperty("history").EnumerateArray().Select(x => x.GetProperty("receptionId").GetString()!).ToArray();
        Check(ReadNames(same1).SequenceEqual(wantNames) && !ReadNames(same1).Contains("合成 先に書いた人"), "同一時刻の読取は後に書いた行が先（rowid降順）で、上限200の境界でも先に書いた5行が外れる");
        Check(HistIds(same1).SequenceEqual(wantIds.Take(200)) && HistIds(same1).Length == 200, "同一時刻の受付履歴は後に書いた行が先で、上限200の境界でも後の行が残る");
        Check(ReadNames(same2).SequenceEqual(ReadNames(same1)) && HistIds(same2).SequenceEqual(HistIds(same1)), "再読取でも同じ並び");

        // ---- 流量制限（ユーザー別 60回/分・IP別 120回/分） ----------------------------------------------------------------------
        var lim = await h.SeedUser("llim", admin: true); var (clim, _) = await h.Login(lim);
        var ok = 0; Resp? limited429 = null;
        for (var i = 0; i < 70; i++) { var r = await clim.Get(ListPath(E2)); if (r.Code == 200) ok++; else { limited429 = r; break; } }
        var sLimit = await State(h);
        Check(ok == 60 && limited429 is { Code: 429 } && NoStore(limited429) && !limited429.Body.Contains("合成") && sLimit == await State(h), "ユーザー別の読取制限（61回目から429・no-store・何も書かない）");
        Check((await cmgr2.Get(ListPath(E2))).Code == 200, "他の管理者は影響されない");
        h.Clock.Advance(TimeSpan.FromMinutes(2));
        Check((await clim.Get(ListPath(E2))).Code == 200, "窓が過ぎれば再び読める");

        // IP別（別ホストで上限を3にして、別々の管理者でも同じIPの4回目から429）
        Harness.ListOptions = o => o.IpPermitLimit = 3;
        try
        {
            await using var h2 = await Harness.StartAsync();
            var x1 = await h2.SeedUser("lx1", admin: true); var x2 = await h2.SeedUser("lx2", admin: true); await SeedEvent(h2, "rl-i");
            var (c1, _) = await h2.Login(x1); var (c2, _) = await h2.Login(x2);
            var codes = new List<int> { (await c1.Get(ListPath("rl-i"))).Code, (await c2.Get(ListPath("rl-i"))).Code, (await c1.Get(ListPath("rl-i"))).Code };
            var fourth = await c2.Get(ListPath("rl-i"));
            Check(codes.All(x => x == 200) && fourth.Code == 429 && NoStore(fourth), "IP別の読取制限（4回目から429・no-store）");
        }
        finally { Harness.ListOptions = null; }
        Console.WriteLine($"  受付一覧・履歴の読取API: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
