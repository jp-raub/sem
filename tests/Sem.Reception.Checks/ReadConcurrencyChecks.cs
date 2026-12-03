using Microsoft.EntityFrameworkCore;
using static Checks;
using static Seeds;

/// <summary>
/// QR読取の記録の同時実行の検査。同じ操作番号の同時送信は読取1件・全員が同じ readId、別々の操作番号は件数どおり記録され、
/// 読取と同時の再発行があっても「読取は記録された版のQRだけ」「記録されなかった読取は404」という整合が保たれる。
/// </summary>
static class ReadConcurrencyChecks
{
    const int Parallel = 20;

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var pa = await h.SeedUser("xa", "合成 演奏者"); var mgr = await h.SeedUser("xm", "合成 担当管理者");
        const string E = "rx1";
        await SeedEvent(h, E, admins: mgr); await Assign(h, E, "s1", "gt", pa);
        var (a, _) = await h.Login(pa); var (m, _) = await h.Login(mgr);
        await a.Csrf(); await m.Csrf();
        var token = await ReadSeeds.Tok(a, E);

        // 同じ操作番号の同時送信：読取1件・全員200で同じ readId
        var op = ReadSeeds.Op();
        var same = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => ReadSeeds.Read(m, E, op, token)));
        var ids = same.Where(r => r.Code == 200).Select(r => r.Json().GetProperty("readId").GetString()).Distinct().ToArray();
        Check(same.All(r => r.Code == 200) && ids.Length == 1 && await h.Db(async d => await d.EventQrReads.CountAsync()) == 1 && await h.Db(async d => await d.EventQrOperations.CountAsync(x => x.Kind == "Read")) == 1 &&
              await h.Db(async d => await d.Audits.CountAsync(x => x.Action == "CheckinQrRead")) == 1, "同じ操作番号の同時送信は読取1件・監査1行・全員が同じ readId");

        // 別々の操作番号の同時送信：件数どおり記録される（受付状態は変わらない）
        var receptionBefore = await ReadSeeds.Reception(h);
        var many = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => ReadSeeds.Read(m, E, ReadSeeds.Op(), token)));
        Check(many.All(r => r.Code == 200) && many.Select(r => r.Json().GetProperty("readId").GetString()).Distinct().Count() == Parallel &&
              await h.Db(async d => await d.EventQrReads.CountAsync()) == 1 + Parallel && receptionBefore == await ReadSeeds.Reception(h), "別々の操作番号は同時でも全件記録され、受付状態は変わらない");

        // 読取と再発行の同時実行：成功した読取の行はすべて、その時点で有効だったQR（版1）。旧トークンは再発行の完了後に必ず404
        var reads = Enumerable.Range(0, Parallel).Select(_ => ReadSeeds.Read(m, E, ReadSeeds.Op(), token)).ToArray();
        var reissue = Issue(a, E, 1);
        var raced = await Task.WhenAll(reads); var reissued = await reissue;
        Check(raced.All(r => r.Code is 200 or 404) && reissued.Code == 200, "読取と再発行の同時実行は 200／404 だけ（500にならない）・再発行は成功");
        Check((await h.Db(async d => await d.EventParticipantQrs.AsNoTracking().SingleAsync())).RowVersion == 2, "同時の再発行は成功する（版2）");
        var after = await ReadSeeds.Read(m, E, ReadSeeds.Op(), token);
        Check(after.Code == 404 && Code(after) == "qr", "再発行の完了後、旧トークンの読取は404 code:qr");
        Check(await h.Db(async d => await d.EventQrReads.CountAsync(x => x.TokenVersion == 1)) == 1 + Parallel + raced.Count(r => r.Code == 200), "競合した読取も、成功分だけが版1で記録される（失敗は記録されない）");
        Console.WriteLine($"  QR読取の同時実行: {Checks.Count}検査まで（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
