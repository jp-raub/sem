using Microsoft.EntityFrameworkCore;
using static Checks;
using static Seeds;

/// <summary>
/// QR読取の記録の流量制限の検査。ユーザー別（既定60回/分）・無効読取は別枠（既定20回/10分）・IP別（既定240回/分）。429はno-storeで、何も書かない。
/// 時計は同日内（偽の時計）だけ進める。
/// </summary>
static class ReadLimitChecks
{
    public static async Task RunAsync()
    {
        const string E = "rl2";
        // ユーザー別（有効な読取）
        await using (var h = await Harness.StartAsync(o => o.ReadUserPermitLimit = 3))
        {
            var pa = await h.SeedUser("la"); var m1 = await h.SeedUser("lm1"); var m2 = await h.SeedUser("lm2");
            await SeedEvent(h, E, admins: [m1, m2]); await Assign(h, E, "s1", "gt", pa);
            var (a, _) = await h.Login(pa); var (c1, _) = await h.Login(m1); var (c2, _) = await h.Login(m2);
            await a.Csrf(); await c1.Csrf(); await c2.Csrf();
            var token = await ReadSeeds.Tok(a, E);
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await ReadSeeds.Read(c1, E, ReadSeeds.Op(), token); codes.Add(last.Code); }
            Check(codes.Take(3).All(x => x == 200) && codes[3] == 429 && NoStore(last!), "ユーザー別の読取制限（4回目から429・no-store）");
            Check(await h.Db(async d => await d.EventQrReads.CountAsync()) == 3 && await h.Db(async d => await d.Audits.CountAsync(x => x.Action == "CheckinQrRead")) == 3, "429の要求は何も書かない");
            Check((await ReadSeeds.Read(c2, E, ReadSeeds.Op(), token)).Code == 200, "他の管理者は影響されない");
            Check((await a.Get(Path(E))).Code == 200, "読取の制限は本人のQR状態取得に影響しない");
            h.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await ReadSeeds.Read(c1, E, ReadSeeds.Op(), token)).Code == 200, "窓が過ぎれば再び読み取れる");
        }
        // 無効な読取の別枠（有効な読取は枠を消費せず、枠が尽きても有効な読取は通る）
        await using (var h = await Harness.StartAsync(o => o.InvalidReadPermitLimit = 3))
        {
            var pa = await h.SeedUser("ia"); var m1 = await h.SeedUser("im1"); var m2 = await h.SeedUser("im2");
            await SeedEvent(h, E, admins: [m1, m2]); await Assign(h, E, "s1", "gt", pa);
            var (a, _) = await h.Login(pa); var (c1, _) = await h.Login(m1); var (c2, _) = await h.Login(m2);
            await a.Csrf(); await c1.Csrf(); await c2.Csrf();
            var token = await ReadSeeds.Tok(a, E);
            for (var i = 0; i < 5; i++) Check((await ReadSeeds.Read(c1, E, ReadSeeds.Op(), token)).Code == 200, "有効な読取は無効読取の枠を消費しない");
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 4; i++) { last = await ReadSeeds.Read(c1, E, ReadSeeds.Op(), ReadSeeds.RandomToken()); codes.Add(last.Code); }
            Check(codes.Take(3).All(x => x == 404 && true) && codes[3] == 429 && NoStore(last!), "無効読取の別枠（4回目から429・no-store）");
            Check((await ReadSeeds.Read(c1, E, ReadSeeds.Op(), token)).Code == 200, "枠が尽きても有効な読取は通る");
            Check((await ReadSeeds.Read(c2, E, ReadSeeds.Op(), ReadSeeds.RandomToken())).Code == 404, "他の管理者の無効読取は別枠");
            Check((await ReadSeeds.ReadRaw(c1, E, "{}")).Code == 400, "形式不正（400）は枠を消費しない");
            Check(await h.Db(async d => await d.EventQrReads.CountAsync()) == 6, "無効読取・429は何も記録しない");
            h.Clock.Advance(TimeSpan.FromMinutes(11));
            Check((await ReadSeeds.Read(c1, E, ReadSeeds.Op(), ReadSeeds.RandomToken())).Code == 404, "窓（10分）が過ぎれば再び404（無効読取として数え直す）");
        }
        // IP別
        await using (var h = await Harness.StartAsync(o => o.RecordIpPermitLimit = 2))
        {
            var pa = await h.SeedUser("pa"); var m1 = await h.SeedUser("pm1");
            await SeedEvent(h, E, admins: m1); await Assign(h, E, "s1", "gt", pa);
            var (a, _) = await h.Login(pa); var (c1, _) = await h.Login(m1); await a.Csrf(); await c1.Csrf();
            var token = await ReadSeeds.Tok(a, E);
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 3; i++) { last = await ReadSeeds.Read(c1, E, ReadSeeds.Op(), token); codes.Add(last.Code); }
            Check(codes[0] == 200 && codes[1] == 200 && codes[2] == 429 && NoStore(last!), "IP別の読取制限（3回目から429）");
            Check(await h.Db(async d => await d.EventQrReads.CountAsync()) == 2, "IP制限の429は何も書かない");
        }
    }
}
