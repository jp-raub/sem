using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using static Checks;
using static Seeds;

/// <summary>
/// 受付完了の同時実行の検査。QRと手動の同時送信は成功1件・残りは alreadyReceived、同じ読取・同じ操作番号・古い版の同時送信も整合し、
/// 別々の参加者への同時の受付は互いに止めず（500・ロック競合にならず）、受付と同時の再発行は「受付できた読取はその時点で有効なQRだけ」が保たれる。
/// </summary>
static class CompleteConcurrencyChecks
{
    const int Parallel = 20;

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var users = new List<Seed>();
        for (var i = 0; i < 10; i++) users.Add(await h.SeedUser("cx" + i, "合成 演奏者" + i));
        var pa = users[0]; var pb = users[1]; var pc = users[2]; var pd = users[3];
        var mgr = await h.SeedUser("cxm", "合成 担当管理者"); var adm = await h.SeedUser("cxadm", "合成 全体管理者", admin: true);
        const string E = "cx1";
        await SeedEvent(h, E, admins: mgr);
        foreach (var u in users) await Spectate(h, E, u); // 全員を観覧者にする（枠の取り合いを避ける）
        var clients = new Dictionary<string, Client>();
        foreach (var u in users) { var (cl, _) = await h.Login(u); await cl.Csrf(); clients[u.Id] = cl; }
        var (m, _) = await h.Login(mgr); var (ad, _) = await h.Login(adm); await m.Csrf(); await ad.Csrf();

        // 1) QRと手動の同時送信：成功1件・残りは alreadyReceived（20並列）
        var tA = await ReadSeeds.Tok(clients[pa.Id], E);
        var readA = await CompleteSeeds.Scan(m, E, tA);
        var mix = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => i % 2 == 0
            ? CompleteSeeds.Qr(i % 4 == 0 ? m : ad, E, pa, readA, 0)
            : CompleteSeeds.Manual(i % 4 == 1 ? m : ad, E, pa, 0)));
        Check(mix.Count(r => r.Code == 200) == 1 && mix.Where(r => r.Code != 200).All(r => r.Code == 409 && Code(r) == "alreadyReceived"), "QRと手動の同時送信（20並列）は成功1件・残りは409 alreadyReceived（500にならない）");
        Check(await h.Db(async d => await d.EventReceptions.CountAsync(x => x.UserId == pa.Id && x.CancelledAt == null)) == 1 && await h.Db(async d => await d.EventReceptions.CountAsync()) == 1 &&
              (await h.Db(async d => await d.EventReceptionStates.AsNoTracking().SingleAsync())).RowVersion == 1 && await h.Db(async d => await d.ReceptionOperations.CountAsync()) == 1 &&
              await h.Db(async d => await d.Audits.CountAsync(x => x.Action == "ReceptionCompleted")) == 1, "同時送信の後も受付1件・受付状態版1・操作記録1・監査1");

        // 2) 同じ読取での同時完了（別々の操作番号）：成功1件
        var tB = await ReadSeeds.Tok(clients[pb.Id], E); var readB = await CompleteSeeds.Scan(m, E, tB);
        var same = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => CompleteSeeds.Qr(m, E, pb, readB, 0)));
        Check(same.Count(r => r.Code == 200) == 1 && same.Where(r => r.Code != 200).All(r => r.Code == 409 && Code(r) == "alreadyReceived") && await h.Db(async d => await d.EventReceptions.CountAsync(x => x.ReadId == readB)) == 1, "同じreadIdでの同時完了は成功1件");

        // 3) 同じ操作番号の同時送信：全員200で同じ receptionId・replayed:false は1件だけ
        var op = CompleteSeeds.Op();
        var idem = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => CompleteSeeds.Manual(m, E, pc, 0, "同時のメモ", op)));
        var ids = idem.Where(r => r.Code == 200).Select(r => r.Json().GetProperty("receptionId").GetString()).Distinct().ToArray();
        Check(idem.All(r => r.Code == 200) && ids.Length == 1 && idem.Count(r => !r.Json().GetProperty("replayed").GetBoolean()) == 1 && await h.Db(async d => await d.EventReceptions.CountAsync(x => x.UserId == pc.Id)) == 1 &&
              await h.Db(async d => await d.Audits.CountAsync(x => x.Action == "ReceptionCompleted")) == 3, "同じ操作番号の同時送信は全員200・受付1件・replayed:false は1件だけ・監査も1行");

        // 4) 古い版の同時送信：現在の版より古い期待版は全件 409 versionChanged（何も書かない）。現在の版で同時に送れば成功1件
        await h.Db(async d => { d.EventReceptionStates.Add(new EventReceptionState { EventId = E, UserId = pd.Id, RowVersion = 2 }); await d.SaveChangesAsync(); });
        var before = await CompleteSeeds.Completion(h);
        var stale = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => CompleteSeeds.Manual(m, E, pd, 1)));
        Check(stale.All(r => r.Code == 409 && Code(r) == "versionChanged" && r.Json().GetProperty("currentVersion").GetInt64() == 2) && before == await CompleteSeeds.Completion(h), "同時の古い版は全件 409 versionChanged（currentVersion付き）・何も書かない");
        var fresh = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => CompleteSeeds.Manual(m, E, pd, 2)));
        Check(fresh.Count(r => r.Code == 200) == 1 && fresh.Where(r => r.Code != 200).All(r => r.Code == 409 && Code(r) == "alreadyReceived") &&
              (await h.Db(async d => await d.EventReceptionStates.AsNoTracking().SingleAsync(x => x.UserId == pd.Id))).RowVersion == 3, "現在の版での同時送信は成功1件・版は2→3（条件付きUPDATEは1回だけ）");

        // 5) 別々の参加者への同時の受付は互いに止めない（各参加者に3並列）
        var rest = users.Skip(4).ToArray();
        var many = await Task.WhenAll(rest.SelectMany(u => Enumerable.Range(0, 3).Select(_ => CompleteSeeds.Manual(m, E, u, 0))));
        Check(many.Count(r => r.Code == 200) == rest.Length && many.Where(r => r.Code != 200).All(r => r.Code == 409 && Code(r) == "alreadyReceived") && await h.Db(async d => await d.EventReceptions.CountAsync()) == 4 + rest.Length,
              "別々の参加者への同時の受付は各1件（500・ロック競合にならない）");

        // 6) 受付と同時の再発行：受付できた場合も、できなかった場合も整合する
        var pe = await h.SeedUser("cxe", "合成 競合の演奏者"); await Spectate(h, E, pe); var (ce, _) = await h.Login(pe); await ce.Csrf();
        var tE = await ReadSeeds.Tok(ce, E); var readE = await CompleteSeeds.Scan(m, E, tE);
        var completeTask = CompleteSeeds.Qr(m, E, pe, readE, 0); var reissueTask = Issue(ce, E, 1);
        var cr = await completeTask; var rr = await reissueTask;
        var qrNow = (await h.Db(async d => await d.EventParticipantQrs.AsNoTracking().SingleAsync(x => x.UserId == pe.Id))).RowVersion;
        Check(rr.Code == 200 && qrNow == 2 && (cr.Code == 200 || cr.Code == 409 && Code(cr) == "qrReissued"), "受付と再発行の同時実行は 受付200／再発行の後は qrReissued のどちらか（再発行は成功）");
        var current = await h.Db(async d => await d.EventReceptionStates.AsNoTracking().Where(x => x.UserId == pe.Id).Select(x => x.RowVersion).SingleOrDefaultAsync());
        var after = await CompleteSeeds.Qr(m, E, pe, readE, current);
        Check(after.Code == 409 && Code(after) is "qrReissued" or "alreadyReceived", "再発行の完了後は、旧読取で完了できない");
        Console.WriteLine($"  受付完了の同時実行: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
