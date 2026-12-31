#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;
using static ReleaseChecks;

/// <summary>
/// 登録・解除メールの outbox（WP25 PR⑩。積む側）の検査。実HTTP経路・合成DB・偽の時計。送信側（claim／再確認／再試行／偽SMTP）は tests/Sem.Notification.Checks/BusinessMailChecks.cs。
/// 登録・解除が確定したときだけ同じトランザクションで1通積む（確定しなければ積まない・再送／already／全件拒否／観覧では増えない・他人宛にならない・並列でも1通）、
/// payload は Data Protection で保護し平文を DB列・監査・ログへ出さない。
/// </summary>
static class BusinessMailChecks
{
    const string Sentinel = "BMSENTINEL-9a3c";

    static string Email(Seed s) => $"event-admin-{s.Tag}@example.invalid";
    static Task<List<BusinessNotification>> Mails(Harness h) => h.Db(d => d.BusinessNotifications.AsNoTracking().OrderBy(x => x.Id).ToListAsync());
    static BusinessMailOutbox.Payload? Open(Harness h, BusinessNotification n) =>
        BusinessMailOutbox.Open(h.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(BusinessMailOutbox.ProtectorPurpose), n.ProtectedPayload);

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        Unlimit(h);
        var pa = await h.SeedUser("bma", "合成 アルファ"); var pb = await h.SeedUser("bmb", "合成 ブラボー"); var pc = await h.SeedUser("bmc", "合成 チャーリー");
        var pn = await h.SeedUser("bmn", "合成 メールなし"); var pd = await h.SeedUser("bmd", "合成 停止予定");
        var mgrSeed = await h.SeedUser("bmm", "合成 担当管理者");
        const string E = "bm1", EW = "bm2";
        await SeedEvent(h, E, songs: 8, admins: mgrSeed);
        await SeedEvent(h, EW, admins: mgrSeed);
        await h.Db(async d => { var ev = await d.SessionEvents.SingleAsync(x => x.Id == E); ev.Title = "合成の登録\n" + Sentinel + "-title"; await d.SaveChangesAsync(); }); // 件名へ入るため改行は空白にされる
        var (a, _) = await h.Login(pa); var (b, _) = await h.Login(pb); var (c, _) = await h.Login(pc); var (n, _) = await h.Login(pn); var (m, _) = await h.Login(mgrSeed);
        foreach (var x in new[] { a, b, c, n, m }) await x.Csrf();
        var cu = E + ":cu";

        // ---- 登録：実際に枠を確保した操作だけ、操作記録と同じIdで1通 --------------------------------------------------------
        Check((await Mails(h)).Count == 0, "（前提）通知は最初は無い");
        var opA = Op();
        var r1 = await Reg(a, E, "cu", [Sl(E, "s1", "gt"), Sl(E, "s1", "vo"), Sl(E, "s2", "gt")], opA);
        Check(r1.Code == 200 && J(St(r1)) == "registered,registered,registered", "登録は成功する");
        var mails = await Mails(h);
        var opRow = await h.Db(d => d.RegistrationOperations.AsNoTracking().SingleAsync());
        Check(mails.Count == 1 && mails[0].Id == opRow.Id && mails[0].Kind == "Register" && mails[0].UserId == pa.Id && mails[0].EventId == E, "登録は操作記録と同じIdの1通（複数枠でも1通）・本人宛");
        var m0 = mails[0];
        // 受信箱（操作ごとに1通）。本人宛の「参加が確定しました」。端末がなければPushの配信行は作らない。
        var inbox = await h.Db(d => d.Messages.AsNoTracking().Where(x => x.Id.StartsWith("ntf:")).ToListAsync());
        Check(inbox.Count == 1 && inbox[0].UserId == pa.Id && inbox[0].Title.Contains("の参加が確定しました") && inbox[0].Body.Contains("合成の曲1：ボーカル、ギター"), "登録は操作ごとに受信箱へ1通（曲名・パートつき）");
        Check(await h.Db(d => d.NoticeDeliveries.CountAsync()) == 0, "端末のない人にはPushの配信行を作らない");
        Check(m0.Status == "Pending" && m0.Attempts == 0 && m0.Claim is null && m0.LeaseUntil is null && m0.SentAt is null && m0.Error is null && m0.Due == h.Clock.Now.ToUnixTimeSeconds() + BusinessMailOutbox.AggregateWaitSeconds && m0.CreatedAt == opRow.At, "積んだ直後は Pending・試行0・claimなし・期日＝確定時刻の5分後（集約の待ち。QNT32）");
        var p0 = Open(h, m0);
        Check(p0 is { V: 1 } && p0.To == Email(pa) && p0.Title == "合成の登録 " + Sentinel + "-title" && p0.At == "2026-12-01T10:00:00.000Z" && p0.Reason == "", "payload は復号でき、宛先・イベント名（改行は空白）・開催日時を持つ");
        Check(Lines(p0) == "合成の曲1：ボーカル、ギター / 合成の曲2：ギター" && p0!.More == 0, "登録の payload は曲ごとに1行（パートは要求順でなくタイムテーブルの列順）");
        Check(BusinessMailOutbox.Open(h.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("SEM.Other.v1"), m0.ProtectedPayload) is null, "別の用途（purpose）の鍵では復号できない");

        // 平文の混入なし：保存列・操作記録・監査・ログ（宛先・イベント名・理由）
        async Task NoPlain(string label, params string[] needles)
        {
            var dump = await h.Db(async d => JsonSerializer.Serialize(new object[]
            {
                (await d.BusinessNotifications.AsNoTracking().ToListAsync()).Select(x => new { x.Id, x.EventId, x.UserId, x.Kind, x.CreatedAt, x.Due, x.Status, x.Attempts, x.Claim, x.LeaseUntil, x.SentAt, x.Error, Payload = x.ProtectedPayload }),
                (await d.Audits.AsNoTracking().ToListAsync()).Select(x => new { x.Id, x.ActorId, x.Action, x.EntityId, x.At }), await d.RegistrationOperations.AsNoTracking().Select(x => new { x.Id, x.ResultJson, x.RequestHash }).ToListAsync()
            }));
            foreach (var needle in needles.Concat(["example.invalid", "合成の登録", "合成 アルファ", "合成の曲"])) Check(!dump.Contains(needle) && !h.Logs.Text.Contains(needle), label + ": 保存列・監査・ログへ平文を出さない " + needle);
            // 監査の Detail（N04）は解除の理由だけを書く（理由は Detail 以外へ出さない）。名前・宛先は Detail にも出さない。
            var details = string.Join("\n", await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Detail != null).Select(x => x.Detail!).ToListAsync()));
            foreach (var needle in new[] { "example.invalid", "合成の登録", "合成 アルファ", "合成の曲", "@" }) Check(!details.Contains(needle), label + ": 監査のDetailへ名前・メールを出さない " + needle);
            Check(!dump.Contains('@'), label + ": 保存列・監査へメールアドレス（@）を出さない"); // ログのSQLには @p0 などの仮引数名があるため、@ は保存列・監査だけで見る
        }
        await NoPlain("登録", Sentinel);

        // 冪等な再送・already・全件拒否・他者が先に確保（成功0件）では増えない
        var s1 = await State(h);
        var replay = await Reg(a, E, "cu", [Sl(E, "s1", "gt"), Sl(E, "s1", "vo"), Sl(E, "s2", "gt")], opA);
        Check(replay.Code == 200 && s1 == await State(h) && (await Mails(h)).Count == 1, "同じ操作番号の再送は何も増やさない（通知も増えない）");
        var already = await Reg(a, E, "cu", [Sl(E, "s1", "gt")]);
        Check(already.Code == 200 && J(St(already)) == "already" && s1 == await State(h), "すでに本人の枠（already）だけの登録は書込みなし・通知なし");
        var taken = await Reg(b, E, "cu", [Sl(E, "s1", "gt")]);
        Check(taken.Code == 200 && J(St(taken)) == "taken" && s1 == await State(h), "他者が先に確保した枠だけ（成功0件）は通知なし");
        var closed = await Reg(b, E, "c0", [Sl(E, "s3", "gt")]);
        Check(closed.Code == 409 && s1 == await State(h), "受付なしのフェーズ（全件拒否）は通知なし");
        Check((await Reg(b, "nonexistent", "cu", [Sl(E, "s3", "gt")])).Code == 404 && (await Reg(a, E, "cu", [])).Code == 400 && s1 == await State(h), "不明なイベント・入力不正は通知なし");

        // 本人宛だけ：別の人の登録は別の1通で、他人へは積まれない
        var opB = Op();
        Check((await Reg(b, E, "cu", [Sl(E, "s3", "gt"), Sl(E, "s1", "gt")], opB)).Code == 200, "他の利用者の登録（一部 taken）");
        mails = await Mails(h);
        Check(mails.Count == 2 && mails.Count(x => x.UserId == pa.Id) == 1 && mails.Count(x => x.UserId == pb.Id) == 1 && (await Open2(h, mails.Single(x => x.UserId == pb.Id))).To == Email(pb) && (await Open2(h, mails.Single(x => x.UserId == pa.Id))).To == Email(pa), "通知は操作した本人ごとに1通で、宛先は本人のメール（他人へ積まない）");

        // 宛先がない（メールなし）本人は積まない。登録そのものは成功する
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET Email = NULL WHERE Id = {0}", pn.Id));
        Check((await Reg(n, E, "cu", [Sl(E, "s4", "gt")])).Code == 200 && (await Mails(h)).Count == 2, "メールを持たない本人の登録は成功するが通知は積まない");

        // ---- 確定しなければ積まない（途中失敗は全体を巻き戻す） ---------------------------------------------------------------
        var snap = await State(h);
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_bm_notice BEFORE INSERT ON BusinessNotifications BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var f1 = await Reg(c, E, "cu", [Sl(E, "s5", "gt")]);
        Check(f1.Code == 500 && !f1.Body.Contains("forced") && snap == await State(h), "通知の書込みが失敗すれば登録も（枠・操作記録・監査・参加状態）巻き戻る");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_bm_notice;"));
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_bm_audit BEFORE INSERT ON Audits WHEN NEW.Action = 'SongPartRegistered' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var f2 = await Reg(c, E, "cu", [Sl(E, "s5", "gt")]);
        Check(f2.Code == 500 && snap == await State(h) && (await Mails(h)).Count == 2, "監査の書込みが失敗しても通知だけが残ることはない（巻き戻る）");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_bm_audit;"));
        Check((await Reg(c, E, "cu", [Sl(E, "s5", "gt")])).Code == 200 && (await Mails(h)).Count == 3, "（後始末）失敗の原因を除けば登録でき、通知は1通");

        // ---- 観覧の申込み・回答・コメントは対象外 -----------------------------------------------------------------------------
        var before = (await Mails(h)).Count;
        var pq = await h.SeedUser("bmq"); var (q, _) = await h.Login(pq); await q.Csrf();
        var spec = await SpectatorChecks.Spec(q, E, "cu");
        Check(spec.Code == 200 && (await Mails(h)).Count == before, "観覧の申込み（Spectate）は通知を積まない（仮判断。Kind制約により対象外）");

        // ---- 並列：同じ枠を取り合っても勝者の1通だけ・同じ操作の同時再送も1通 ------------------------------------------------------
        await Reset(h);
        var racers = new List<Seed>(); var clients = new List<Client>();
        for (var i = 0; i < 6; i++) { var s = await h.SeedUser("bmr" + i); racers.Add(s); var (cl, _) = await h.Login(s); await cl.Csrf(); clients.Add(cl); }
        var allWinners = new List<string>();
        for (var round = 0; round < 3; round++)
        {
            var slot = Sl(E, "s" + (round + 1), "dr");
            var results = await Task.WhenAll(clients.Select(cl => Reg(cl, E, "cu", [slot])));
            var winners = results.Select((r, i) => (r, i)).Where(x => x.r.Code == 200 && J(St(x.r)) == "registered").Select(x => racers[x.i].Id).ToArray();
            allWinners.AddRange(winners);
            var notified = (await Mails(h)).Where(x => x.EventId == E).Select(x => x.UserId).Order(StringComparer.Ordinal).ToArray();
            Check(winners.Length == 1 && notified.SequenceEqual(allWinners.Order(StringComparer.Ordinal)), $"同じ枠の同時登録（{round + 1}回目）：勝者の1通だけが積まれる（負けた人へは積まれない）");
        }
        await Reset(h);
        var sameOp = Op();
        var dup = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Reg(clients[0], E, "cu", [Sl(E, "s1", "gt")], sameOp)));
        Check(dup.All(r => r.Code == 200) && (await Mails(h)).Count == 1 && await h.Db(d => d.RegistrationOperations.CountAsync()) == 1, "同じ操作番号の同時再送でも通知は1通");
        await Reset(h);
        var parallel = await Task.WhenAll(clients.Select((cl, i) => Reg(cl, E, "cu", [Sl(E, "s" + (i + 1), "vo")])));
        mails = await Mails(h);
        Check(parallel.All(r => r.Code == 200) && mails.Count == 6 && mails.Select(x => x.UserId).Distinct().Count() == 6 && mails.All(x => x.Kind == "Register") && (await h.Db(d => d.RegistrationOperations.Select(o => o.Id).ToListAsync())).Order().SequenceEqual(mails.Select(x => x.Id).Order()), "別々の枠への並列登録は、本人ごとに操作記録と同じIdの1通");

        // ---- 解除：実際に枠を解除した対象者の操作（Release）だけ。理由はpayloadにだけ入る ------------------------------------------------
        await Reset(h);
        var ua = pa; var ub = pb; var uc = pc;
        var phase = cu;
        await Assign(h, Sl(E, "s1", "gt"), ua, phase); await Assign(h, Sl(E, "s1", "vo"), ua, phase); await Assign(h, Sl(E, "s2", "gt"), ua, phase); await Assign(h, Sl(E, "s3", "gt"), ub, phase);
        await Spec(h, E, uc);
        var reasonA = Sentinel + "-reasonA\n二行目 ";
        var opR = Op();
        var rel = await Rel(m, E, [B(reasonA, [(Sl(E, "s1", "gt"), ua), (Sl(E, "s1", "vo"), ua)], uc), B(Sentinel + "-reasonB", [(Sl(E, "s2", "gt"), ua), (Sl(E, "s3", "gt"), ub)])], opR);
        Check(rel.Code == 200 && rel.Json().GetProperty("released").GetInt32() == 4 && rel.Json().GetProperty("removed").GetInt32() == 1, "解除（枠4・観覧1）");
        var ops = await h.Db(d => d.RegistrationOperations.AsNoTracking().OrderBy(x => x.Id).ToListAsync());
        mails = await Mails(h);
        var releaseOps = ops.Where(o => o.Kind == "Release").ToList();
        Check(releaseOps.Count == 3 && ops.Count(o => o.Kind == "RemoveSpectator") == 1, "（前提）操作記録は Release 3行（A:ua／B:ua／B:ub）と RemoveSpectator 1行");
        Check(mails.Count == 3 && mails.Select(x => x.Id).Order(StringComparer.Ordinal).SequenceEqual(releaseOps.Select(o => o.Id).Order(StringComparer.Ordinal)) && mails.All(x => x.Kind == "Release" && x.Status == "Pending"), "解除メールは Release の操作ごとに1通（Idは操作記録と同じ）。観覧者の削除（RemoveSpectator）には積まない");
        Check(mails.All(x => releaseOps.Single(o => o.Id == x.Id).SubjectId == x.UserId) && mails.Count(x => x.UserId == ua.Id) == 2 && mails.Count(x => x.UserId == ub.Id) == 1 && mails.All(x => x.UserId != uc.Id && x.UserId != mgrSeed.Id), "宛先は解除された本人（担当管理者・観覧者へは積まない）");
        foreach (var x in mails)
        {
            var p = Open(h, x)!; var op = releaseOps.Single(o => o.Id == x.Id);
            Check(p.To == Email(x.UserId == ua.Id ? ua : ub) && p.Reason == op.Reason && p.Reason.StartsWith(Sentinel + "-reason") && p.Title == "合成の登録 " + Sentinel + "-title", "解除メールの payload は本人のメール・その操作の理由（trim済み）・イベント名");
        }
        await NoPlain("解除", Sentinel);
        Check(mails.Select(x => Lines(Open(h, x))).Order(StringComparer.Ordinal).SequenceEqual(new[] { "合成の曲1：ボーカル、ギター", "合成の曲2：ギター", "合成の曲3：ギター" }.Order(StringComparer.Ordinal)) &&
              Lines(Open(h, mails.Single(x => x.UserId == ub.Id))) == "合成の曲3：ギター", "解除の payload は、その通知の操作で解除した本人の曲・パートだけ（他人の分は混ざらない）");
        Check(!rel.Body.Contains(Sentinel) && !rel.Body.Contains("example.invalid"), "応答へ理由・メールを出さない");

        // 再送・already・全件拒否・観覧だけ・メールなしの対象者
        snap = await State(h);
        var replayRel = await Rel(m, E, [B(reasonA, [(Sl(E, "s1", "gt"), ua), (Sl(E, "s1", "vo"), ua)], uc), B(Sentinel + "-reasonB", [(Sl(E, "s2", "gt"), ua), (Sl(E, "s3", "gt"), ub)])], opR);
        Check(replayRel.Code == 200 && snap == await State(h), "同じ操作番号の再送は通知を増やさない");
        var alreadyRel = await Rel(m, E, [B("もう空き", [(Sl(E, "s1", "gt"), ua)])]);
        Check(alreadyRel.Code == 200 && J(St(alreadyRel)) == "already" && snap == await State(h), "すでに空いた枠の解除（already）は通知なし");
        await Assign(h, Sl(E, "s4", "gt"), ub, phase);
        var rejectedRel = await Rel(m, E, [B("別人", [(Sl(E, "s4", "gt"), ua)])]);
        Check(rejectedRel.Code == 409 && (await Mails(h)).Count == 3, "登録者が画面と違う枠（全件拒否）は通知なし");
        await Spec(h, E, uc);
        var onlySpec = await Rel(m, E, [B("観覧だけ", null, uc)]);
        Check(onlySpec.Code == 200 && J(St(onlySpec)) == "removed" && (await Mails(h)).Count == 3, "観覧者の削除だけの要求は通知なし");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET Enabled = 0 WHERE Id = {0}", pd.Id));
        await Assign(h, Sl(E, "s5", "gt"), pd, phase);
        Check((await Rel(m, E, [B("停止中の本人", [(Sl(E, "s5", "gt"), pd)])])).Code == 200 && (await Mails(h)).Count == 3 && (await OwnerOf(h, Sl(E, "s5", "gt"))) is null, "宛先が無効（停止中）な本人の解除は成功するが通知は積まない");

        // 確定しなければ積まない（解除）
        await Assign(h, Sl(E, "s7", "gt"), ua, phase);
        snap = await State(h);
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_bm_rel BEFORE INSERT ON BusinessNotifications BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        var fr = await Rel(m, E, [B("巻き戻し", [(Sl(E, "s7", "gt"), ua)])]);
        Check(fr.Code == 500 && !fr.Body.Contains("forced") && snap == await State(h) && (await OwnerOf(h, Sl(E, "s7", "gt"))) == ua.Id, "通知の書込みが失敗すれば解除も巻き戻る（枠は登録のまま）");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_bm_rel;"));
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_bm_rel_audit BEFORE INSERT ON Audits WHEN NEW.Action = 'SongPartReleased' BEGIN SELECT RAISE(ABORT, 'forced-failure'); END;"));
        Check((await Rel(m, E, [B("巻き戻し2", [(Sl(E, "s7", "gt"), ua)])])).Code == 500 && snap == await State(h), "監査の書込みが失敗しても通知だけが残ることはない（巻き戻る）");
        await h.Db(async d => await d.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_bm_rel_audit;"));

        // 並列の解除：同じ枠を同時に解除しても1通だけ
        await Reset(h);
        await Assign(h, Sl(E, "s1", "gt"), ua, phase);
        var rels = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Rel(m, E, [B("同時", [(Sl(E, "s1", "gt"), ua)])])));
        Check(rels.All(r => r.Code == 200) && rels.Count(r => J(St(r)) == "released") == 1 && (await Mails(h)).Count == 1 && (await Mails(h))[0].Kind == "Release", "同じ枠の同時解除は、解除できた1回だけ通知が積まれる");

        // 他のイベントの検査（EW）を巻き込まない・全通知は有効な外部キーを持つ
        Check(await h.Db(d => d.BusinessNotifications.CountAsync(x => x.EventId == EW)) == 0, "別イベントには何も積まれない");
        Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("example.invalid"), "ログへ宛先・理由を出さない（全体）");

        await SongLinesAsync(h, a, m, pa, pb, mgrSeed);
    }

    static string Lines(BusinessMailOutbox.Payload? p) => string.Join(" / ", p?.Songs ?? []);

    // ---- 曲名：パート の行：実際に変わった枠だけ・タイムテーブル順・入力値の整形・件数の上限 ----------------------------------------
    static async Task SongLinesAsync(Harness h, Client a, Client m, Seed ua, Seed ub, Seed manager)
    {
        await Reset(h);
        const string EX = "bm3", EB = "bm4";
        await SeedEvent(h, EX, songs: 3, admins: manager);
        await h.Db(async d =>
        {
            (await d.Songs.SingleAsync(x => x.Id == EX + ":s1")).Title = "悪い\r\n解除の理由：\u2028偽\u0001曲";
            (await d.Songs.SingleAsync(x => x.Id == EX + ":s2")).Title = new string('長', 100);
            (await d.EventPartDefinitions.SingleAsync(x => x.Id == EX + ":vo")).Name = "ボー\nカル";
            (await d.TimeParts.SingleAsync(x => x.Id == EX + ":p3")).SortOrder = 0; // タイムテーブル上は 曲3 → 曲1 → 曲2
            await d.SaveChangesAsync();
        });
        var cu = EX + ":cu";
        await Assign(h, Sl(EX, "s1", "gt"), ua, cu); await Assign(h, Sl(EX, "s3", "vo"), ub, cu);
        var r = await Reg(a, EX, "cu", [Sl(EX, "s2", "gt"), Sl(EX, "s1", "gt"), Sl(EX, "s3", "vo"), Sl(EX, "s3", "gt"), Sl(EX, "s1", "vo")]);
        Check(r.Code == 200 && J(St(r)) == "registered,already,taken,registered,registered", "（前提）一部は already・taken の登録");
        var songs = Open(h, (await Mails(h)).Single())!.Songs!;
        Check(songs.Length == 3 && songs[0] == "合成の曲3：ギター" && songs[1] == "悪い解除の理由：偽曲：ボーカル" && songs[2] == new string('長', 40) + "…：ギター",
            "実際に登録した枠だけ（already・taken は出さない）・タイムテーブル順・制御文字と改行を除く・長い曲名は40字＋…");

        await h.Db(async d => { await d.BusinessNotifications.ExecuteDeleteAsync(); await d.RegistrationMailItems.ExecuteDeleteAsync(); });
        var rel = await Rel(m, EX, [B("理由", [(Sl(EX, "s2", "gt"), ua), (Sl(EX, "s1", "vo"), ua), (Sl(EX, "s3", "vo"), ub)])]);
        Check(rel.Code == 200 && rel.Json().GetProperty("released").GetInt32() == 3, "（前提）2人の枠を解除");
        var released = await Mails(h);
        Check(released.Count == 2 && Lines(Open(h, released.Single(x => x.UserId == ua.Id))) == "悪い解除の理由：偽曲：ボーカル / " + new string('長', 40) + "…：ギター" &&
              Lines(Open(h, released.Single(x => x.UserId == ub.Id))) == "合成の曲3：ボーカル", "解除は解除した本人の枠だけ（残っている登録・他人の分は出さない）・タイムテーブル順");

        // 上限：曲の行は50まで、1行のパートは10まで。超えた分は件数を示す
        await SeedEvent(h, EB, songs: 60, admins: manager);
        await h.Db(async d =>
        {
            for (var i = 0; i < 9; i++)
            {
                d.EventPartDefinitions.Add(new EventPartDefinition { Id = EB + ":x" + i, EventId = EB, Name = "追加" + i, NormalizedName = "追加" + i, Category = "Play", SortOrder = 10 + i });
                d.SongParts.Add(new SongPart { Id = Sl(EB, "s1", "x" + i), EventId = EB, SongId = EB + ":s1", PartDefinitionId = EB + ":x" + i });
            }
            await d.SaveChangesAsync();
        });
        var slots = Enumerable.Range(1, 60).Select(i => Sl(EB, "s" + i, "gt")).Concat(new[] { Sl(EB, "s1", "vo"), Sl(EB, "s1", "dr") }).Concat(Enumerable.Range(0, 9).Select(i => Sl(EB, "s1", "x" + i))).ToArray();
        var big = await h.Db(async d =>
        {
            var ev = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == EB);
            var protector = h.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(BusinessMailOutbox.ProtectorPurpose);
            Check(await BusinessMailOutbox.AddAsync(d, protector, ev, BusinessMailOutbox.Register, "reg:big", ua.Id, "", h.Clock.Now, CancellationToken.None, slotIds: slots), "（前提）大きな登録の通知を積める");
            return BusinessMailOutbox.Open(protector, d.BusinessNotifications.Local.Single().ProtectedPayload); // 保存はしない（操作記録なし）
        });
        Check(big is { More: 10 } && big.Songs!.Length == 50 && big.Songs[0] == "合成の曲1：ボーカル、ギター、ドラム、追加0、追加1、追加2、追加3、追加4、追加5、追加6、ほか2件" && big.Songs[49] == "合成の曲50：ギター",
            "曲の行は50まで（残りは件数）・1行のパートは10まで（残りは「ほかN件」）");
    }

    static Task<string?> OwnerOf(Harness h, string slot) => h.Db(async d => (await d.SongParts.AsNoTracking().SingleAsync(x => x.Id == slot)).AssignedUserId);
    static Task<BusinessMailOutbox.Payload> Open2(Harness h, BusinessNotification n) => Task.FromResult(Open(h, n)!);
}
