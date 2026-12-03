using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using static Checks;
using static Seeds;

/// <summary>
/// 受付QRの同時実行の検査。Task.WhenAll で同じ本人の同時発行・同時再発行を流し、BEGIN IMMEDIATE＋条件付き更新で整合が保たれることを確かめる。
/// 判定は結果の件数ではなく不変条件（成功は1件・DBのハッシュは成功した応答のトークンだけ・旧ハッシュは残らない・監査は成功分だけ）で行う。
/// </summary>
static class QrConcurrencyChecks
{
    const int Parallel = 20, Rounds = 4;

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var pa = await h.SeedUser("ca", "合成 演奏者A"); var pb = await h.SeedUser("cb", "合成 演奏者B"); var sp = await h.SeedUser("cs", "合成 観覧者");
        const string E = "rc1";
        await SeedEvent(h, E);
        await Assign(h, E, "s1", "gt", pa); await Assign(h, E, "s2", "gt", pb); await Spectate(h, E, sp);
        var (ca, _) = await h.Login(pa); var (cb, _) = await h.Login(pb); var (cs, _) = await h.Login(sp);
        foreach (var x in new[] { ca, cb, cs }) await x.Csrf(); // 同時要求の前にCSRFトークンを取っておく
        var seenTokens = new List<string>();

        for (var k = 1; k <= Rounds; k++)
        {
            await h.Db(async d => { await d.EventParticipantQrs.ExecuteDeleteAsync(); await d.Audits.ExecuteDeleteAsync(); });

            // 1. 未発行の本人が同時に初回発行：成功は1件・版1。残りは 409 versionChanged（現在の版1）
            var first = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => Issue(ca, E, 0)));
            var won = first.Where(r => r.Code == 200).ToArray(); var lost = first.Where(r => r.Code != 200).ToArray();
            var row = await h.Db(async d => await d.EventParticipantQrs.AsNoTracking().SingleAsync(x => x.UserId == pa.Id));
            Check(won.Length == 1 && lost.All(r => r.Code == 409 && Code(r) == "versionChanged" && r.Json().GetProperty("currentVersion").GetInt64() == 1), $"同時の初回発行は成功1件・残りは409 versionChanged（{k}回目）");
            Check(row.RowVersion == 1 && row.TokenHash == AuthenticationSession.Hash("event-checkin-qr:" + TokenOf(won[0])) && await h.Db(async d => await d.Audits.CountAsync(x => x.Action == "CheckinQrIssued")) == 1, $"DBのハッシュは成功した応答のトークンだけ・監査は1行（{k}回目）");
            seenTokens.Add(TokenOf(won[0]));

            // 2. 同時再発行（同じ版1を期待）：成功は1件・版2。DBのハッシュは勝った応答のトークンで、旧ハッシュは残らない
            var oldHash = row.TokenHash;
            var second = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => Issue(ca, E, 1)));
            won = second.Where(r => r.Code == 200).ToArray(); lost = second.Where(r => r.Code != 200).ToArray();
            row = await h.Db(async d => await d.EventParticipantQrs.AsNoTracking().SingleAsync(x => x.UserId == pa.Id));
            Check(won.Length == 1 && won[0].Json().GetProperty("version").GetInt64() == 2 && lost.All(r => r.Code == 409 && Code(r) == "versionChanged" && r.Json().GetProperty("currentVersion").GetInt64() == 2), $"同時の再発行は成功1件・残りは409 versionChanged（{k}回目）");
            Check(row.RowVersion == 2 && row.TokenHash == AuthenticationSession.Hash("event-checkin-qr:" + TokenOf(won[0])) && row.TokenHash != oldHash && !await h.Db(async d => await d.EventParticipantQrs.AnyAsync(x => x.TokenHash == oldHash)), $"再発行後は旧ハッシュが残らず、勝った応答のトークンだけが有効（{k}回目）");
            Check(await h.Db(async d => await d.Audits.CountAsync(x => x.Action == "CheckinQrIssued")) == 2, $"監査は成功した発行の数だけ（{k}回目）");
            var shown = TokenOf(won[0]); seenTokens.Add(shown);
            Check((await ca.Get(Path(E))).Json().GetProperty("url").GetString()!.EndsWith("token=" + shown), $"同時実行の後のGETは勝ったQRを返す（{k}回目）");

            // 3. 再発行（版2を期待）と読み取りを同時に：読み取りは常に200・表示可（版とQRが対応した整合状態）。再発行は1件だけ成功
            var mixed = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => i % 2 == 0 ? Issue(ca, E, 2) : ca.Get(Path(E))));
            var reads = mixed.Where((_, i) => i % 2 == 1).ToArray(); var issues = mixed.Where((_, i) => i % 2 == 0).ToArray();
            Check(reads.All(r => r.Code == 200 && r.Json().GetProperty("displayable").GetBoolean()) && issues.Count(r => r.Code == 200) == 1 && issues.Count(r => r.Code == 409) == 4, $"再発行と読み取りの同時実行でも読み取りは200・表示可（{k}回目）");
            seenTokens.Add(TokenOf(issues.Single(r => r.Code == 200)));

            // 4. 別々の本人（演奏者A・B・観覧者）が同時に発行：互いに干渉せず全員成功し、別々のトークン
            await h.Db(async d => { await d.EventParticipantQrs.ExecuteDeleteAsync(); await d.Audits.ExecuteDeleteAsync(); });
            var each = await Task.WhenAll(new[] { ca, cb, cs }.SelectMany(c => Enumerable.Range(0, 5).Select(_ => Issue(c, E, 0))));
            var groups = new[] { each[..5], each[5..10], each[10..] };
            var tokens = groups.Select(g => TokenOf(g.Single(r => r.Code == 200))).ToArray();
            Check(groups.All(g => g.Count(r => r.Code == 200) == 1) && tokens.Distinct().Count() == 3 && await h.Db(async d => await d.EventParticipantQrs.CountAsync()) == 3 && await h.Db(async d => await d.Audits.CountAsync()) == 3, $"別々の本人の同時発行は互いに干渉しない（各1件成功・別のトークン）（{k}回目）");
            seenTokens.AddRange(tokens);
        }
        Check(seenTokens.Distinct().Count() == seenTokens.Count, "同時実行を通じて同じトークンは再利用されない");
        Console.WriteLine($"  受付QRの同時実行: {Rounds}回×{Parallel}並列（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
