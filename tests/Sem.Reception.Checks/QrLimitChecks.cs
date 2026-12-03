using Microsoft.EntityFrameworkCore;
using static Checks;
using static Seeds;

/// <summary>受付QRの流量制限の検査。発行はユーザー別（既定5回/10分）とIP別、状態取得はIP別（既定60回/分）。429はno-storeで、何も書かない。</summary>
static class QrLimitChecks
{
    public static async Task RunAsync()
    {
        const string E = "rl1";
        // ユーザー別の発行（偽の時計で窓を進める）
        await using (var h = await Harness.StartAsync(o => o.IssueUserPermitLimit = 3))
        {
            var pa = await h.SeedUser("la"); var pb = await h.SeedUser("lb");
            await SeedEvent(h, E); await Assign(h, E, "s1", "gt", pa); await Assign(h, E, "s2", "gt", pb);
            var (a, _) = await h.Login(pa); var (b, _) = await h.Login(pb);
            await a.Csrf(); await b.Csrf();
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await Issue(a, E, i); codes.Add(last.Code); }
            Check(codes.Take(3).All(x => x == 200) && codes[3] == 429 && NoStore(last!), "ユーザー別の発行制限（4回目から429・no-store）");
            Check((await h.Db(async d => await d.EventParticipantQrs.SingleAsync(x => x.UserId == pa.Id))).RowVersion == 3 && await h.Db(async d => await d.Audits.CountAsync()) == 3, "429の要求は何も書かない");
            Check((await Issue(b, E, 0)).Code == 200, "他の本人は影響されない");
            Check((await a.Get(Path(E))).Code == 200, "発行制限は状態取得（GET）に影響しない");
            h.Clock.Advance(TimeSpan.FromMinutes(11));
            Check((await Issue(a, E, 3)).Code == 200, "窓が過ぎれば再び発行できる");
        }
        // IP別の発行
        await using (var h = await Harness.StartAsync(o => o.IssueIpPermitLimit = 2))
        {
            var pa = await h.SeedUser("ia"); await SeedEvent(h, E); await Assign(h, E, "s1", "gt", pa);
            var (a, _) = await h.Login(pa); await a.Csrf();
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 3; i++) { last = await Issue(a, E, i); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 200 && codes[2] == 429 && NoStore(last!), "IP別の発行制限（3回目から429）");
        }
        // IP別の状態取得
        await using (var h = await Harness.StartAsync(o => o.ReadIpPermitLimit = 3))
        {
            var pa = await h.SeedUser("ra"); await SeedEvent(h, E); await Assign(h, E, "s1", "gt", pa);
            var (a, _) = await h.Login(pa); await a.Csrf();
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await a.Get(Path(E))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes[3] == 429, "IP別の状態取得制限（4回目から429）");
            Check((await h.Db(async d => await d.EventParticipantQrs.CountAsync())) == 0, "状態取得は何も書かない");
        }
    }
}
