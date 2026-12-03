using static Checks;
using static ShorteningSeeds;
using static Seeds;

/// <summary>短縮案の承認の流量制限の検査。ユーザー別（既定10回/分）・IP別（既定120回/分）。429はno-storeで何も書かない。</summary>
static class ShorteningLimitChecks
{
    public static async Task RunAsync()
    {
        const string T0 = "2026-10-26T00:00:00.000Z";
        Check(new Sem.Web.Runtime.ProgressShorteningOptions() is { UserPermitLimit: 10, IpPermitLimit: 120 }, "既定の流量はユーザー別10回/分・IP別120回/分");
        Harness.ShorteningOptions = o => o.UserPermitLimit = 3;
        try
        {
            await using var h = await Harness.StartAsync();
            var m1 = await h.SeedUser("slm1"); var m2 = await h.SeedUser("slm2");
            await SeedPlanned(h, "sl-1", m1, m1, frozen: true); await SeedPlanned(h, "sl-2", m2, m2, frozen: true);
            var c1 = await Who(h, m1, T0); var c2 = await Who(h, m2, T0);
            var tok1 = await Token(c1, "sl-1"); var tok2 = await Token(c2, "sl-2");
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await Apr(c1, "sl-1", tok1, 1); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 409 && codes[2] == 409 && codes[3] == 429 && NoStore(last!), "ユーザー別の承認制限（4回目から429・no-store）");
            Check(await SCounts(h, "sl-1") == (2, 1, 1, 1, 1), "429の要求は何も書かない");
            Check((await Apr(c2, "sl-2", tok2, 1)).Code == 200, "他の管理者は影響されない");
            h.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await Apr(c1, "sl-1", tok1, 1)).Code == 409, "窓が過ぎれば再び操作できる（429でない）");
        }
        finally { Harness.ShorteningOptions = null; }
        Harness.ShorteningOptions = o => { o.UserPermitLimit = 100000; o.IpPermitLimit = 2; };
        try
        {
            await using var h = await Harness.StartAsync();
            var m1 = await h.SeedUser("sli1");
            await SeedPlanned(h, "si-1", m1, m1, frozen: true);
            var c1 = await Who(h, m1, T0);
            var tok = await Token(c1, "si-1");
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 3; i++) { last = await Apr(c1, "si-1", tok, 1); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 409 && codes[2] == 429 && NoStore(last!), "IP別の承認制限（3回目から429）");
            Check(await SCounts(h, "si-1") == (2, 1, 1, 1, 1), "IP制限の429は何も書かない");
        }
        finally { Harness.ShorteningOptions = null; }
    }
}
