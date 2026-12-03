using static Checks;
using static RecordSeeds;
using static Seeds;

/// <summary>当日進行の記録の流量制限の検査。ユーザー別（既定30回/分）・IP別（既定240回/分）。429はno-storeで何も書かない。</summary>
static class RecordLimitChecks
{
    public static async Task RunAsync()
    {
        const string T0 = "2026-10-26T00:00:00.000Z";
        Harness.RecordOptions = o => o.UserPermitLimit = 3;
        try
        {
            await using var h = await Harness.StartAsync();
            var m1 = await h.SeedUser("rlm1"); var m2 = await h.SeedUser("rlm2");
            await SeedEvent(h, "rl-1", admins: [m1]); await SeedEvent(h, "rl-2", admins: [m2]);
            var c1 = await Who(h, m1, T0); var c2 = await Who(h, m2, T0);
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await Rec(c1, "rl-1", "opening", "Start", 0); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 409 && codes[2] == 409 && codes[3] == 429 && NoStore(last!), "ユーザー別の記録制限（4回目から429・no-store）");
            Check(await Counts(h, "rl-1") == (1, 1, 1, 1, 1), "429の要求は何も書かない");
            Check((await Rec(c2, "rl-2", "opening", "Start", 0)).Code == 200, "他の管理者は影響されない");
            h.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await Rec(c1, "rl-1", "opening", "Start", 1)).Code == 409, "窓が過ぎれば再び操作できる（429でない）");
        }
        finally { Harness.RecordOptions = null; }
        Harness.RecordOptions = o => { o.UserPermitLimit = 100000; o.IpPermitLimit = 2; };
        try
        {
            await using var h = await Harness.StartAsync();
            var m1 = await h.SeedUser("rim1");
            await SeedEvent(h, "ri-1", admins: [m1]);
            var c1 = await Who(h, m1, T0);
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 3; i++) { last = await Rec(c1, "ri-1", "opening", "Start", 0); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 409 && codes[2] == 429 && NoStore(last!), "IP別の記録制限（3回目から429）");
            Check(await Counts(h, "ri-1") == (1, 1, 1, 1, 1), "IP制限の429は何も書かない");
        }
        finally { Harness.RecordOptions = null; }
    }
}
