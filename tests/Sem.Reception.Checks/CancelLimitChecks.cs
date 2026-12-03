using Microsoft.EntityFrameworkCore;
using static Checks;
using static Seeds;

/// <summary>
/// 受付取消の流量制限の検査。ユーザー別（既定30回/分）・IP別（既定240回/分）。429はno-storeで何も書かない。時計は同日内（偽の時計）だけ進める。
/// </summary>
static class CancelLimitChecks
{
    public static async Task RunAsync()
    {
        const string E = "nl1";
        await using (var h = await Harness.StartAsync(o => o.CancelUserPermitLimit = 3))
        {
            var m1 = await h.SeedUser("nlm1"); var m2 = await h.SeedUser("nlm2"); var ps = new List<Seed>();
            for (var i = 0; i < 6; i++) ps.Add(await h.SeedUser("nlp" + i));
            await SeedEvent(h, E, admins: [m1, m2]);
            foreach (var p in ps) await Spectate(h, E, p);
            var (c1, _) = await h.Login(m1); var (c2, _) = await h.Login(m2); await c1.Csrf(); await c2.Csrf();
            var recs = new List<string>();
            foreach (var p in ps) recs.Add(await CancelSeeds.Receive(c2, E, p, 0));
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await CancelSeeds.Cancel(c1, E, recs[i], 1); codes.Add(last.Code); }
            Check(codes.Take(3).All(x => x == 200) && codes[3] == 429 && NoStore(last!), "ユーザー別の受付取消制限（4回目から429・no-store）");
            Check(await h.Db(async d => await d.EventReceptions.CountAsync(x => x.CancelledAt != null)) == 3 && await h.Db(async d => await d.Audits.CountAsync(x => x.Action == "ReceptionCancelled")) == 3, "429の要求は何も書かない");
            Check((await CancelSeeds.Cancel(c2, E, recs[3], 1)).Code == 200, "他の管理者は影響されない");
            h.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await CancelSeeds.Cancel(c1, E, recs[4], 1)).Code == 200, "窓が過ぎれば再び操作できる");
        }
        await using (var h = await Harness.StartAsync(o => o.CancelIpPermitLimit = 2))
        {
            var m1 = await h.SeedUser("nim1"); var ps = new List<Seed>();
            for (var i = 0; i < 3; i++) ps.Add(await h.SeedUser("nip" + i));
            await SeedEvent(h, E, admins: m1);
            foreach (var p in ps) await Spectate(h, E, p);
            var (c1, _) = await h.Login(m1); await c1.Csrf();
            var recs = new List<string>();
            foreach (var p in ps) recs.Add(await CancelSeeds.Receive(c1, E, p, 0));
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 3; i++) { last = await CancelSeeds.Cancel(c1, E, recs[i], 1); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 200 && codes[2] == 429 && NoStore(last!), "IP別の受付取消制限（3回目から429）");
            Check(await h.Db(async d => await d.EventReceptions.CountAsync(x => x.CancelledAt != null)) == 2, "IP制限の429は何も書かない");
        }
    }
}
