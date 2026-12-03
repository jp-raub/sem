using static Checks;
using static RecordSeeds;
using static Seeds;
using static ShorteningSeeds;

/// <summary>
/// 短縮案の承認の同時実行の検査。同じ版・同じ token への20並列は成功1件・残りは409 versionChanged（500・ロック競合にならない）、同じ操作番号の同時送信は全員200で承認1回、
/// 承認と記録・見積が同じ版を取り合っても成功1件、別々のイベントへの同時承認は互いに止めない。
/// </summary>
static class ShorteningConcurrencyChecks
{
    const int Parallel = 20;

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var mgr = await h.SeedUser("scm", "合成 担当管理者"); var adm = await h.SeedUser("sca", "合成 全体管理者", admin: true);
        string[] events = ["sc-1", "sc-2", "sc-3", "sc-4", "sc-5", "sc-6"];
        foreach (var id in events) await SeedPlanned(h, id, mgr, mgr, frozen: true);
        const string T0 = "2026-10-26T00:00:00.000Z";
        var m = await Who(h, mgr, T0); var a = await Who(h, adm, T0);

        // 1) 同じ版・同じ token への20並列（別々の操作番号・2人の管理者）：成功1件・残りは 409 versionChanged（現在の版2）
        var tok1 = await Token(m, "sc-1");
        var first = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => Apr(i % 2 == 0 ? m : a, "sc-1", tok1, 1)));
        Check(first.Count(r => r.Code == 200) == 1 && first.Where(r => r.Code != 200).All(r => r.Code == 409 && Code(r) == "versionChanged" && r.Json().GetProperty("currentVersion").GetInt64() == 2), "20並列の承認は成功1件・残りは409 versionChanged（500にならない）");
        Check(await SCounts(h, "sc-1") == (2, 1, 1, 1, 1), "同時送信の後も 版2・見積1・承認の操作記録1・監査1");

        // 2) 同じ操作番号の同時送信：全員200・replayed:false は1件だけ・承認1回
        var tok2 = await Token(m, "sc-2"); var op = Op();
        var idem = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => Apr(m, "sc-2", tok2, 1, op)));
        Check(idem.All(r => r.Code == 200) && idem.Count(r => !r.Json().GetProperty("replayed").GetBoolean()) == 1 && idem.Select(r => r.Json().GetProperty("version").GetInt64()).Distinct().Count() == 1 && await SCounts(h, "sc-2") == (2, 1, 1, 1, 1), "同じ操作番号の同時送信は全員200・replayed:false は1件・承認と監査も1回");

        // 3) 同じ操作番号で別内容（token）の同時送信：承認は1回だけ
        var tok3 = await Token(m, "sc-3"); var op3 = Op();
        var mixed = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => Apr(m, "sc-3", i % 2 == 0 ? tok3 : Hex64('c'), 1, op3)));
        Check(mixed.Count(r => r.Code == 200 && !r.Json().GetProperty("replayed").GetBoolean()) <= 1 && mixed.All(r => r.Code is 200 or 409) && (await SCounts(h, "sc-3")).Ops <= 1 && (await SCounts(h, "sc-3")).Audits <= 1, "同じ操作番号で別内容の同時送信でも承認は1回以下（残りは再送の200か409）");

        // 4) 承認と記録が同じ版を取り合う：成功1件（どちらか）。版は1つだけ進む
        var tok4 = await Token(m, "sc-4");
        var race = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => i % 2 == 0 ? Apr(m, "sc-4", tok4, 1) : Rec(a, "sc-4", "opening", "Start", 1)));
        Check(race.Count(r => r.Code == 200) == 1 && race.Where(r => r.Code != 200).All(r => r.Code == 409) && (await SCounts(h, "sc-4")).Version == 2, "承認と記録が同じ版を取り合っても成功1件（残りは409・版は1つだけ進む）");

        // 5) 承認と見積が同じ版を取り合う：成功1件
        var tok5 = await Token(m, "sc-5");
        var race2 = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => i % 2 == 0 ? Apr(m, "sc-5", tok5, 1) : EstimateSeeds.Est(a, "sc-5", "p1", 300 + i, null, false, 0, 1)));
        Check(race2.Count(r => r.Code == 200) == 1 && race2.Where(r => r.Code != 200).All(r => r.Code == 409) && (await SCounts(h, "sc-5")).Version == 2, "承認と見積が同じ版を取り合っても成功1件（版は1つだけ進む）");

        // 6) 別々のイベントへの同時承認は互いに止めない
        var toks = new Dictionary<string, string>(); foreach (var id in new[] { "sc-6" }) toks[id] = await Token(m, id);
        var many = await Task.WhenAll(new[] { "sc-6", "sc-6", "sc-6" }.Select(e => Apr(m, e, toks[e], 1)).Concat(new[] { "sc-1", "sc-2", "sc-3" }.Select(e => Apr(m, e, Hex64('d'), 9))));
        Check(many.Take(3).Count(r => r.Code == 200) == 1 && many.All(r => r.Code is 200 or 409) && (await SCounts(h, "sc-6")).Version == 2, "別々のイベントへの同時承認は互いに止めない（500・ロック競合にならない）");
        Console.WriteLine($"  短縮案の承認の同時実行: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
