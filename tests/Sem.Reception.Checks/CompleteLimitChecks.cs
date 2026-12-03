using Microsoft.EntityFrameworkCore;
using static Checks;
using static Seeds;

/// <summary>
/// 受付完了の流量制限の検査。ユーザー別（既定30回/分）・IP別（既定240回/分）。429はno-storeで何も書かない。時計は同日内（偽の時計）だけ進める。
/// </summary>
static class CompleteLimitChecks
{
    public static async Task RunAsync()
    {
        const string E = "cl1";
        await using (var h = await Harness.StartAsync(o => o.CompleteUserPermitLimit = 3))
        {
            var m1 = await h.SeedUser("clm1"); var m2 = await h.SeedUser("clm2"); var ps = new List<Seed>();
            for (var i = 0; i < 6; i++) ps.Add(await h.SeedUser("clp" + i));
            await SeedEvent(h, E, admins: [m1, m2]);
            foreach (var p in ps) await Spectate(h, E, p);
            var (c1, _) = await h.Login(m1); var (c2, _) = await h.Login(m2); await c1.Csrf(); await c2.Csrf();
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await CompleteSeeds.Manual(c1, E, ps[i], 0); codes.Add(last.Code); }
            Check(codes.Take(3).All(x => x == 200) && codes[3] == 429 && NoStore(last!), "ユーザー別の受付完了制限（4回目から429・no-store）");
            Check(await h.Db(async d => await d.EventReceptions.CountAsync()) == 3 && await h.Db(async d => await d.Audits.CountAsync(x => x.Action == "ReceptionCompleted")) == 3, "429の要求は何も書かない");
            Check((await CompleteSeeds.Manual(c2, E, ps[3], 0)).Code == 200, "他の管理者は影響されない");
            h.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await CompleteSeeds.Manual(c1, E, ps[3], 0)).Code == 409 && (await CompleteSeeds.Manual(c1, E, ps[4], 0)).Code == 200, "窓が過ぎれば再び操作できる");
        }
        await using (var h = await Harness.StartAsync(o => o.CompleteIpPermitLimit = 2))
        {
            var m1 = await h.SeedUser("cim1"); var ps = new List<Seed>();
            for (var i = 0; i < 3; i++) ps.Add(await h.SeedUser("cip" + i));
            await SeedEvent(h, E, admins: m1);
            foreach (var p in ps) await Spectate(h, E, p);
            var (c1, _) = await h.Login(m1); await c1.Csrf();
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 3; i++) { last = await CompleteSeeds.Manual(c1, E, ps[i], 0); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 200 && codes[2] == 429 && NoStore(last!), "IP別の受付完了制限（3回目から429）");
            Check(await h.Db(async d => await d.EventReceptions.CountAsync()) == 2, "IP制限の429は何も書かない");
        }
    }
}
