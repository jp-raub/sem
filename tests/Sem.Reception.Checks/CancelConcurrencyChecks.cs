using Microsoft.EntityFrameworkCore;
using static Checks;
using static Seeds;

/// <summary>
/// 受付取消の同時実行の検査。同じ受付への20並列の取消は成功（cancelled）1件・残りは already、同じ操作番号の同時送信は全員 cancelled で記録1件、
/// 取消と再受付の同時実行は整合し（有効な受付は高々1件・版は取消と受付の回数だけ）、別々の受付への同時の取消は互いに止めない。
/// </summary>
static class CancelConcurrencyChecks
{
    const int Parallel = 20;

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var users = new List<Seed>();
        for (var i = 0; i < 10; i++) users.Add(await h.SeedUser("nx" + i, "合成 演奏者" + i));
        var mgr = await h.SeedUser("nxm", "合成 担当管理者"); var adm = await h.SeedUser("nxadm", "合成 全体管理者", admin: true);
        const string E = "cnx1";
        await SeedEvent(h, E, admins: mgr);
        foreach (var u in users) await Spectate(h, E, u);
        var (m, _) = await h.Login(mgr); var (ad, _) = await h.Login(adm); await m.Csrf(); await ad.Csrf();
        Client Pick(int i) => i % 2 == 0 ? m : ad;

        // 1) 同じ受付への20並列の取消（別々の操作番号）：成功1件・残りは already
        var rec0 = await CancelSeeds.Receive(m, E, users[0], 0);
        var s0 = await CancelSeeds.Cancellation(h);
        var race = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => CancelSeeds.Cancel(Pick(i), E, rec0, 1)));
        var statuses = race.Select(r => r.Code == 200 ? r.Json().GetProperty("status").GetString() : "http" + r.Code).ToArray();
        Check(statuses.Count(x => x == "cancelled") == 1 && statuses.Count(x => x == "already") == Parallel - 1 && race.All(r => r.Code == 200 && r.Json().GetProperty("version").GetInt64() == 2), "同じ受付への20並列の取消は cancelled 1件・残りは already（500にならない・版は全員2）");
        Check(await h.Db(async d => await d.EventReceptions.CountAsync()) == 1 && await h.Db(async d => await d.EventReceptions.CountAsync(x => x.CancelledAt != null)) == 1 &&
              (await h.Db(async d => await d.EventReceptionStates.AsNoTracking().SingleAsync())).RowVersion == 2 && await h.Db(async d => await d.ReceptionOperations.CountAsync(x => x.Kind == "Cancel")) == 1 &&
              await h.Db(async d => await d.Audits.CountAsync(x => x.Action == "ReceptionCancelled")) == 1, "同時取消の後も受付行1件（取消済み）・受付状態は版2（+1は1回だけ）・取消の操作記録1・監査1");
        _ = s0;

        // 2) 同じ操作番号の同時送信：全員200で cancelled（元の結果）・操作記録は1件
        var rec1 = await CancelSeeds.Receive(m, E, users[1], 0);
        var op = CancelSeeds.Op();
        var idem = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => CancelSeeds.Cancel(m, E, rec1, 1, op)));
        Check(idem.All(r => r.Code == 200 && r.Json().GetProperty("status").GetString() == "cancelled" && r.Json().GetProperty("version").GetInt64() == 2) && await h.Db(async d => await d.ReceptionOperations.CountAsync(x => x.Kind == "Cancel")) == 2 &&
              await h.Db(async d => await d.Audits.CountAsync(x => x.Action == "ReceptionCancelled")) == 2, "同じ操作番号の同時送信は全員200・cancelled（元の結果）・操作記録と監査は1件だけ");

        // 3) 古い版の同時送信：全件 409 versionChanged（何も書かない）
        var rec2 = await CancelSeeds.Receive(m, E, users[2], 0);
        var before = await CancelSeeds.Cancellation(h);
        var stale = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => CancelSeeds.Cancel(m, E, rec2, 0)));
        Check(stale.All(r => r.Code == 409 && Code(r) == "versionChanged" && r.Json().GetProperty("currentVersion").GetInt64() == 1) && before == await CancelSeeds.Cancellation(h), "同時の古い版は全件 409 versionChanged（currentVersion付き）・何も書かない");

        // 4) 別々の受付への同時の取消は互いに止めない（各受付に3並列）
        var recs = new List<(Seed U, string Rec)>();
        foreach (var u in users.Skip(3).Take(5)) recs.Add((u, await CancelSeeds.Receive(m, E, u, 0)));
        var many = await Task.WhenAll(recs.SelectMany(x => Enumerable.Range(0, 3).Select(i => CancelSeeds.Cancel(Pick(i), E, x.Rec, 1))));
        Check(many.All(r => r.Code == 200) && many.Count(r => r.Json().GetProperty("status").GetString() == "cancelled") == recs.Count && await h.Db(async d => await d.EventReceptions.CountAsync(x => x.CancelledAt != null)) == 2 + recs.Count,
              "別々の受付への同時の取消は各1件だけ cancelled（500・ロック競合にならない）");

        // 5) 取消と再受付の同時実行（受付済みの行に対する取消と、同じ版での受付）：取消が先なら受付は versionChanged、後なら alreadyReceived。どちらでも整合する
        var rec3 = await CancelSeeds.Receive(m, E, users[8], 0);
        var mixed = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => i % 2 == 0 ? CancelSeeds.Cancel(Pick(i), E, rec3, 1) : CompleteSeeds.Manual(Pick(i), E, users[8], 1)));
        var cancels = mixed.Where((_, i) => i % 2 == 0).ToArray(); var receives = mixed.Where((_, i) => i % 2 == 1).ToArray();
        Check(cancels.All(r => r.Code == 200) && cancels.Count(r => r.Json().GetProperty("status").GetString() == "cancelled") == 1 &&
              receives.All(r => r.Code == 409 && Code(r) is "alreadyReceived" or "versionChanged"), "取消と同じ版での受付の同時実行は、取消が1件成功・受付は全件409（alreadyReceived／versionChanged）で500にならない");
        Check(await h.Db(async d => await d.EventReceptions.CountAsync(x => x.UserId == users[8].Id)) == 1 && (await h.Db(async d => await d.EventReceptionStates.AsNoTracking().SingleAsync(x => x.UserId == users[8].Id))).RowVersion == 2, "同時実行の後も受付行1件（取消済み）・版2");

        // 6) 取消済みの旧行への取消と、新しい受付の同時実行：旧行の取消は常に already で、新しい受付は取消されない
        var mixed2 = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => i % 2 == 0 ? CancelSeeds.Cancel(Pick(i), E, rec3, 2) : CompleteSeeds.Manual(Pick(i), E, users[8], 2)));
        var c2 = mixed2.Where((_, i) => i % 2 == 0).ToArray(); var r2 = mixed2.Where((_, i) => i % 2 == 1).ToArray();
        Check(c2.All(r => r.Code == 200 && r.Json().GetProperty("status").GetString() == "already") && r2.Count(r => r.Code == 200) == 1 && r2.Where(r => r.Code != 200).All(r => r.Code == 409 && Code(r) == "alreadyReceived"), "旧行の取消（already）と新しい受付の同時実行：受付は成功1件・旧行の取消は常に already");
        Check(await h.Db(async d => await d.EventReceptions.CountAsync(x => x.UserId == users[8].Id)) == 2 && await h.Db(async d => await d.EventReceptions.CountAsync(x => x.UserId == users[8].Id && x.CancelledAt == null)) == 1 &&
              (await h.Db(async d => await d.EventReceptionStates.AsNoTracking().SingleAsync(x => x.UserId == users[8].Id))).RowVersion == 3, "新しい受付は取消されず、受付行は2行・有効1件・版3");

        // 7) 同じ参加者の取消→再受付→取消の同時の連打でも、有効な受付は高々1件
        var rec4 = await CancelSeeds.Receive(m, E, users[9], 0);
        var cancelOne = await CancelSeeds.Cancel(m, E, rec4, 1);
        var stormTasks = new List<Task<Resp>>();
        for (var i = 0; i < Parallel; i++) stormTasks.Add(i % 2 == 0 ? CancelSeeds.Cancel(Pick(i), E, rec4, 2) : CompleteSeeds.Manual(Pick(i), E, users[9], 2));
        await Task.WhenAll(stormTasks);
        Check(cancelOne.Code == 200 && stormTasks.All(t => t.Result.Code is 200 or 409) && await h.Db(async d => await d.EventReceptions.CountAsync(x => x.UserId == users[9].Id && x.CancelledAt == null)) <= 1, "取消と受付の連打でも500にならず、有効な受付は高々1件");
        Console.WriteLine($"  受付取消の同時実行: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
