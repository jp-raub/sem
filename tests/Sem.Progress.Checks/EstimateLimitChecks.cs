using static Checks;
using static EstimateSeeds;
using static Seeds;

/// <summary>当日見積の流量制限の検査。ユーザー別（既定30回/分）・IP別（既定240回/分）。429はno-storeで何も書かない。</summary>
static class EstimateLimitChecks
{
    public static async Task RunAsync()
    {
        const string T0 = "2026-10-26T00:00:00.000Z";
        Harness.EstimateOptions = o => o.UserPermitLimit = 3;
        try
        {
            await using var h = await Harness.StartAsync();
            var m1 = await h.SeedUser("elm1"); var m2 = await h.SeedUser("elm2");
            await SeedEvent(h, "el-1", admins: [m1]); await SeedEvent(h, "el-2", admins: [m2]);
            var c1 = await Who(h, m1, T0); var c2 = await Who(h, m2, T0);
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await Est(c1, "el-1", "p1", 100, null, false, 0, i == 0 ? 0 : 5); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 409 && codes[2] == 409 && codes[3] == 429 && NoStore(last!), "ユーザー別の見積制限（4回目から429・no-store）");
            Check(await ECounts(h, "el-1") == (1, 1, 1, 1, 1, 1), "429の要求は何も書かない");
            Check((await Est(c2, "el-2", "p1", 100, null, false, 0, 0)).Code == 200, "他の管理者は影響されない");
            h.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await Est(c1, "el-1", "p1", 100, null, false, 0, 5)).Code == 409, "窓が過ぎれば再び操作できる（429でない）");
        }
        finally { Harness.EstimateOptions = null; }
        Harness.EstimateOptions = o => { o.UserPermitLimit = 100000; o.IpPermitLimit = 2; };
        try
        {
            await using var h = await Harness.StartAsync();
            var m1 = await h.SeedUser("eim1");
            await SeedEvent(h, "ei-1", admins: [m1]);
            var c1 = await Who(h, m1, T0);
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 3; i++) { last = await Est(c1, "ei-1", "p1", 100, null, false, 0, i == 0 ? 0 : 5); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 409 && codes[2] == 429 && NoStore(last!), "IP別の見積制限（3回目から429）");
            Check(await ECounts(h, "ei-1") == (1, 1, 1, 1, 1, 1), "IP制限の429は何も書かない");
        }
        finally { Harness.EstimateOptions = null; }
    }
}
