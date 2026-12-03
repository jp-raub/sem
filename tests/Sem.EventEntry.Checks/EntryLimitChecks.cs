using Microsoft.EntityFrameworkCore;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;

/// <summary>演奏登録APIの流量制限（ユーザー別・IP別）と本文上限の検査。</summary>
static class EntryLimitChecks
{
    public static async Task RunAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.RegisterUserPermitLimit = 3))
        {
            var u = await limited.SeedUser("el-u"); var v = await limited.SeedUser("el-v");
            await SeedEvent(limited, "lim-e", songs: 5);
            var (c, _) = await limited.Login(u); var (c2, _) = await limited.Login(v);
            var codes = new List<int>(); Resp? last = null;
            for (var i = 0; i < 5; i++) { last = await Reg(c, "lim-e", "cu", [Sl("lim-e", "s" + (i + 1), "gt")]); codes.Add(last.Code); }
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429) && NoStore(last!), "ユーザー別の流量制限（4回目から429・no-store）");
            Check(await limited.Db(async d => await d.RegistrationOperations.CountAsync()) == 3, "429の要求は何も書かない");
            Check((await Reg(c2, "lim-e", "cu", [Sl("lim-e", "s1", "vo")])).Code == 200, "ユーザー別の制限は他の利用者へ及ばない");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 2))
        {
            var u = await limited.SeedUser("el-ip");
            await SeedEvent(limited, "lim-e", songs: 5);
            var (c, _) = await limited.Login(u);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await Reg(c, "lim-e", "cu", [Sl("lim-e", "s" + (i + 1), "gt")])).Code);
            Check(codes.Take(2).All(x => x == 200) && codes.Skip(2).All(x => x == 429), "IP別の流量制限（3回目から429）");
        }
        await using (var h = await Harness.StartAsync())
        {
            var u = await h.SeedUser("el-body");
            await SeedEvent(h, "lim-e", songs: 2);
            var (c, _) = await h.Login(u);
            var op = Guid.NewGuid().ToString();
            var ids = string.Join(",", Enumerable.Range(0, 100).Select(i => "\"" + i.ToString("D3") + new string('x', 125) + "\""));
            var fit = $"{{\"operationId\":\"{op}\",\"phaseId\":\"lim-e:cu\",\"slotIds\":[{ids}]}}";
            Check(System.Text.Encoding.UTF8.GetByteCount(fit) < EventEntryEndpoints.BodyLimit && (await Raw(c, "lim-e", fit)).Code == 200, "上限（100件・各128文字）は本文上限（16KB）に収まり受け付ける");
            var before = await State(h);
            var big = $"{{\"operationId\":\"{op}\",\"phaseId\":\"lim-e:cu\",\"slotIds\":[\"{new string('x', EventEntryEndpoints.BodyLimit)}\"]}}";
            var r = await Raw(c, "lim-e", big);
            Check(r.Code == 413 && NoStore(r), "本文が16KBを超えれば413");
            Check(before == await State(h), "本文上限の超過は何も書かない");
        }
    }
}
