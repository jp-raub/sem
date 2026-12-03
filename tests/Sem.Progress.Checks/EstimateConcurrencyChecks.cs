using Microsoft.EntityFrameworkCore;
using static Checks;
using static EstimateSeeds;
using static RecordSeeds;
using static Seeds;

/// <summary>
/// 当日見積の同時実行の検査。同じ版への20並列は成功1件・残りは409 versionChanged（500・ロック競合にならない）、同じ操作番号の同時送信は全員200で保存1回、
/// 見積と記録が同じ版を取り合っても成功1件、別々のイベントへの同時保存は互いに止めない。
/// </summary>
static class EstimateConcurrencyChecks
{
    const int Parallel = 20;

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var mgr = await h.SeedUser("ecm", "合成 担当管理者"); var adm = await h.SeedUser("eca", "合成 全体管理者", admin: true);
        string[] events = ["ec-1", "ec-2", "ec-3", "ec-4", "ec-5"];
        foreach (var id in events) await SeedEvent(h, id, admins: [mgr]);
        const string T0 = "2026-10-26T00:00:00.000Z";
        var m = await Who(h, mgr, T0); var a = await Who(h, adm, T0);

        // 1) 初回（状態なし）への20並列（別々の操作番号・部品・2人の管理者）：成功1件・残りは 409 versionChanged（現在の版1）
        string[] parts = ["p1", "p2", "p3", "mc"];
        var first = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => { var part = parts[i % 4]; return part == "mc" ? Est(i % 2 == 0 ? m : a, "ec-1", part, null, 60 + i, false, 0, 0) : Est(i % 2 == 0 ? m : a, "ec-1", part, 100 + i, null, false, 0, 0); }));
        Check(first.Count(r => r.Code == 200) == 1 && first.Where(r => r.Code != 200).All(r => r.Code == 409 && Code(r) == "versionChanged" && r.Json().GetProperty("currentVersion").GetInt64() == 1), "初回の見積への20並列は成功1件・残りは409 versionChanged（500にならない）");
        Check(await ECounts(h, "ec-1") == (1, 1, 1, 1, 1, 1), "同時送信の後も 状態1（版1）・見積1・方針1・操作記録1・監査1");

        // 2) 現在の版での20並列（同じ部品）：成功1件
        var same = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => Est(i % 2 == 0 ? m : a, "ec-1", "p1", 200 + i, null, false, 0, 1)));
        Check(same.Count(r => r.Code == 200) == 1 && same.Where(r => r.Code != 200).All(r => r.Code == 409 && Code(r) == "versionChanged") && (await ECounts(h, "ec-1")).Version == 2, "同じ版・同じ部品の20並列も成功1件（版2）");

        // 3) 同じ操作番号の同時送信：全員200・replayed:false は1件だけ・保存1回
        var op = Op();
        var idem = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => Est(m, "ec-2", "p1", 300, null, true, 100, 0, op)));
        Check(idem.All(r => r.Code == 200) && idem.Count(r => !r.Json().GetProperty("replayed").GetBoolean()) == 1 && idem.Select(r => r.Json().GetProperty("version").GetInt64()).Distinct().Count() == 1 && await ECounts(h, "ec-2") == (1, 1, 1, 1, 1, 1), "同じ操作番号の同時送信は全員200・replayed:false は1件・保存と監査も1回");

        // 4) 同じ操作番号で別内容の同時送信：どちらか一方だけが成立し、他は 409 operationId か再送の200
        var op4 = Op();
        var mixed = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => Est(m, "ec-3", "p1", i % 2 == 0 ? 300 : 301, null, false, 0, 0, op4)));
        Check(mixed.Count(r => r.Code == 200 && !r.Json().GetProperty("replayed").GetBoolean()) == 1 && mixed.All(r => r.Code is 200 or 409) && await ECounts(h, "ec-3") == (1, 1, 1, 1, 1, 1), "同じ操作番号で別内容の同時送信は保存1回（残りは再送の200か409）");

        // 5) 見積と記録が同じ版を取り合う：成功1件（どちらか）。版は1つだけ進む
        var race = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => i % 2 == 0 ? Est(m, "ec-4", "p1", 100 + i, null, false, 0, 0) : Rec(a, "ec-4", "opening", "Start", 0)));
        Check(race.Count(r => r.Code == 200) == 1 && race.Where(r => r.Code != 200).All(r => r.Code == 409) && (await ECounts(h, "ec-4")).Version == 1, "見積と記録が同じ版を取り合っても成功1件（残りは409・版は1つだけ進む）");

        // 6) 別々のイベントへの同時保存は互いに止めない
        var many = await Task.WhenAll(new[] { "ec-1", "ec-2", "ec-3", "ec-5" }.SelectMany(e => Enumerable.Range(0, 3).Select(_ => Est(m, e, "p2", 60, null, false, 0, 9))));
        Check(many.All(r => r.Code == 409) && (await ECounts(h, "ec-5")).States == 0, "別々のイベントへの同時保存は互いに止めない（500・ロック競合にならない）");
        var five = await Task.WhenAll(new[] { "ec-5" }.Concat(new[] { "ec-5" }).Select(e => Est(m, e, "p1", 60, null, false, 0, 0)));
        Check(five.Count(r => r.Code == 200) == 1 && (await ECounts(h, "ec-5")).Version == 1, "同じイベントの初回の同時保存は1件");
        Console.WriteLine($"  当日見積の同時実行: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
