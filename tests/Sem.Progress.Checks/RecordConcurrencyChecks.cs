using Microsoft.EntityFrameworkCore;
using static Checks;
using static RecordSeeds;
using static Seeds;

/// <summary>
/// 当日進行の記録の同時実行の検査。同じ次の操作への20並列は成功1件・残りは409（500・ロック競合にならない）、同じ操作番号の同時送信は全員200で記録1件、
/// 連鎖（2点）も並列で1回だけ、別々のイベントへの同時記録は互いに止めない。
/// </summary>
static class RecordConcurrencyChecks
{
    const int Parallel = 20;

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var mgr = await h.SeedUser("rcm", "合成 担当管理者"); var adm = await h.SeedUser("rca", "合成 全体管理者", admin: true);
        string[] events = ["rc-1", "rc-2", "rc-3", "rc-4", "rc-5"];
        foreach (var id in events) await SeedEvent(h, id, admins: [mgr]);
        const string T0 = "2026-10-26T00:00:00.000Z";
        var m = await Who(h, mgr, T0); var a = await Who(h, adm, T0);
        string[] Codes(Resp[] rs) => rs.Where(r => r.Code != 200).Select(r => r.Code + ":" + Code(r)).Distinct().ToArray();

        // 1) 初回（状態なし）への20並列（別々の操作番号・2人の管理者）：成功1件・残りは 409 versionChanged（現在の版1）
        var first = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => Rec(i % 2 == 0 ? m : a, "rc-1", "opening", "Start", 0)));
        Check(first.Count(r => r.Code == 200) == 1 && first.Where(r => r.Code != 200).All(r => r.Code == 409 && Code(r) == "versionChanged" && r.Json().GetProperty("currentVersion").GetInt64() == 1), "初回の記録への20並列は成功1件・残りは409 versionChanged（500にならない）");
        Check(await Counts(h, "rc-1") == (1, 1, 1, 1, 1), "同時送信の後も 状態1（版1）・実績1・操作記録1・監査1");

        // 2) 現在の版での20並列（連鎖の2点）：成功1件・実績は2点増えるだけ
        var chain = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => Rec(i % 2 == 0 ? m : a, "rc-1", "opening", "End", 1)));
        Check(chain.Count(r => r.Code == 200) == 1 && Codes(chain).All(c => c.StartsWith("409:")) && await Counts(h, "rc-1") == (2, 3, 2, 2, 1), "連鎖の20並列も成功1件・実績は2点だけ増える（版2）");

        // 3) 同じ操作番号の同時送信：全員200・replayed:false は1件だけ・記録1件
        var op = Op();
        var idem = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => Rec(m, "rc-2", "opening", "Start", 0, op)));
        Check(idem.All(r => r.Code == 200) && idem.Count(r => !r.Json().GetProperty("replayed").GetBoolean()) == 1 && idem.Select(r => string.Join(",", Marks(r))).Distinct().Count() == 1 && await Counts(h, "rc-2") == (1, 1, 1, 1, 1), "同じ操作番号の同時送信は全員200・replayed:false は1件・記録と監査も1件");

        // 4) 同じ操作番号で別内容の同時送信：どちらか一方だけが成立し、他は 409
        var op4 = Op();
        var mixed = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => Rec(m, "rc-3", "opening", i % 2 == 0 ? "Start" : "End", 0, op4)));
        Check(mixed.Count(r => r.Code == 200 && !r.Json().GetProperty("replayed").GetBoolean()) == 1 && mixed.All(r => r.Code is 200 or 409) && await Counts(h, "rc-3") == (1, 1, 1, 1, 1), "同じ操作番号で別内容の同時送信は記録1件（残りは再送の200か409）");

        // 5) 別々のイベントへの同時記録は互いに止めない
        var many = await Task.WhenAll(new[] { "rc-4", "rc-5", "rc-2", "rc-3" }.SelectMany(e => Enumerable.Range(0, 3).Select(_ => Rec(m, e, "opening", "End", 1))));
        Check(many.All(r => r.Code is 200 or 409) && (await Counts(h, "rc-4")).Marks == 0 && (await Counts(h, "rc-2")).Version == 2 && (await Counts(h, "rc-3")).Version == 2, "別々のイベントへの同時記録は互いに止めない（500・ロック競合にならない。状態のないイベントは versionChanged）");
        var five = await Task.WhenAll(new[] { "rc-4", "rc-5" }.Select(e => Rec(m, e, "opening", "Start", 0)));
        Check(five.All(r => r.Code == 200) && (await Counts(h, "rc-4")).Version == 1 && (await Counts(h, "rc-5")).Version == 1, "別々のイベントの初回記録は同時でも各1件");
        Console.WriteLine($"  当日進行の記録の同時実行: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
