using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static Seeds;

/// <summary>
/// 受付コード（8桁の数字。QRQ23）の検査。実HTTP経路・合成DB・偽の時計。コードは本人の発行・状態取得の応答にだけ出て、管理者の読取りはQRと同じ受付QRの行を引く。
/// コードはトークンから導き、DBにはハッシュだけを置く。再発行で旧コードは無効。別イベントのコード・当てずっぽうは区別のない404（code:"qr"）で、無効な試行は数えて429にする。
/// </summary>
static class CheckinCodeChecks
{
    static string ShortCode(Resp r) => r.Json().GetProperty("code").GetString()!;
    static Task<Resp> ReadCode(Client c, string e, string op, string code) => c.Post(ReadSeeds.ReadPath(e), new { operationId = op, code });

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using (var h = await Harness.StartAsync())
        {
            var pa = await h.SeedUser("cca", "合成 演奏者"); var pb = await h.SeedUser("ccb", "合成 演奏者B"); var oth = await h.SeedUser("cco", "合成 別イベントの演奏者");
            var mgr = await h.SeedUser("ccm", "合成 担当管理者"); var mgr2 = await h.SeedUser("ccm2", "合成 別イベント担当");
            const string E = "cc1", E2 = "cc2";
            await SeedEvent(h, E, admins: mgr); await SeedEvent(h, E2, admins: mgr2);
            await Assign(h, E, "s1", "vo", pa); await Assign(h, E, "s2", "gt", pb); await Assign(h, E2, "s1", "gt", oth);
            var (a, _) = await h.Login(pa); var (b, _) = await h.Login(pb); var (o, _) = await h.Login(oth); var (m, _) = await h.Login(mgr); var (m2, _) = await h.Login(mgr2);
            foreach (var x in new[] { a, b, o, m, m2 }) await x.Csrf();

            // ---- 発行・状態：コードは8桁の数字で、トークンとは別。本人のGETと発行のPOSTにだけ出る -------------------------
            var ia = await Issue(a, E, 0); var ib = await Issue(b, E, 0); var io = await Issue(o, E2, 0);
            var codeA = ShortCode(ia); var tokenA = TokenOf(ia);
            Check(ia.Code == 200 && Regex.IsMatch(codeA, "^[0-9]{8}$") && Regex.IsMatch(ShortCode(ib), "^[0-9]{8}$") && codeA != ShortCode(ib) && !tokenA.Contains(codeA), "発行の応答に8桁の受付コードが出る（人ごとに別・トークンとは別）");
            var ga = await a.Get(Path(E));
            Check(ga.Code == 200 && ShortCode(ga) == codeA && ga.Json().GetProperty("displayable").GetBoolean(), "状態の取得でも同じコードを返す（読むだけで書かない）");
            var rowA = await h.Db(async d => await d.EventParticipantQrs.AsNoTracking().SingleAsync(x => x.EventId == E && x.UserId == pa.Id));
            Check(rowA.ShortCodeHash is { Length: 64 } && rowA.ShortCodeHash != codeA && !rowA.ShortCodeHash.Contains(codeA) && rowA.TokenHash != rowA.ShortCodeHash, "DBにはコードのハッシュ（64桁）だけで、コードの平文は無い");
            Check(!(await m.Get(Path(E))).Body.Contains(codeA) && (await m.Get(Path(E))).Code == 404, "管理者（非参加者）は本人の状態を取れず、コードも見えない");

            // ---- 管理者の読取り：コードでもQRと同じ読取りとして記録する ---------------------------------------------------------
            var before = await ReadSeeds.Reception(h);
            var op1 = ReadSeeds.Op(); var rc = await ReadCode(m, E, op1, codeA); var cj = rc.Json();
            Check(rc.Code == 200 && NoStore(rc) && cj.GetProperty("participant").GetProperty("displayName").GetString() == "合成 演奏者" && cj.GetProperty("reception").GetProperty("state").GetString() == "none" &&
                  !rc.Body.Contains(codeA) && !rc.Body.Contains(tokenA), "管理者が受付コードで読み取ると、参加者を返す（コード・トークンは応答に出ない）");
            Check(await h.Db(async d => await d.EventQrReads.CountAsync(x => x.EventId == E && x.UserId == pa.Id)) == 1 && before == await ReadSeeds.Reception(h), "読取りを1件記録するだけで、受付状態は変わらない");
            var replay = await ReadCode(m, E, op1, codeA);
            Check(replay.Code == 200 && replay.Json().GetProperty("readId").GetString() == cj.GetProperty("readId").GetString() && await h.Db(async d => await d.EventQrReads.CountAsync()) == 1, "同じ操作番号・同じコードの再送は二重に記録しない");
            var diffOp = await m.Post(ReadSeeds.ReadPath(E), new { operationId = op1, token = tokenA });
            Check(diffOp.Code == 409 && diffOp.Json().GetProperty("code").GetString() == "operationId", "同じ操作番号でQR（別の形）を送ると409（コードとトークンは別の要求）");
            Check((await ReadSeeds.Read(m, E, ReadSeeds.Op(), tokenA)).Code == 200, "QR（トークン）での読取りも従来どおり通る");

            // ---- 形式・無効：当てずっぽうは区別のない404、形式違いは400（記録・数えない） -----------------------------------
            var wrong = new[] { "00000000", "99999999", codeA.Substring(0, 7) + (codeA[7] == '0' ? "1" : "0") };
            var wrongs = new List<Resp>(); foreach (var w in wrong) wrongs.Add(await ReadCode(m, E, ReadSeeds.Op(), w));
            Check(wrongs.All(r => r.Code == 404 && r.Json().GetProperty("code").GetString() == "qr" && r.Body == wrongs[0].Body), "違うコードは、すべて同じ本文の404（code:qr）。有効なコードかどうかは分からない");
            var bad = new[] { "123", "1234567", "123456789", "abcdefgh", "1234 5678", "１２３４５６７８", "" };
            var bads = new List<Resp>(); foreach (var w in bad) bads.Add(await ReadCode(m, E, ReadSeeds.Op(), w));
            Check(bads.All(r => r.Code == 400 && r.Json().GetProperty("code").GetString() == "code"), "8桁の半角数字以外（桁違い・文字・空白・全角）は400（サーバーは空白を取らない。画面が整える）");
            Check((await m.Post(ReadSeeds.ReadPath(E), new { operationId = ReadSeeds.Op(), code = codeA, token = tokenA })).Code == 400 && (await m.Post(ReadSeeds.ReadPath(E), new { operationId = ReadSeeds.Op() })).Code == 400, "コードとトークンの両方・どちらも無いときは400");
            Check(await h.Db(async d => await d.EventQrReads.CountAsync()) == 2, "無効・形式違いは記録しない");
            Check((await ReadCode(m2, E, ReadSeeds.Op(), codeA)).Code == 404 && (await ReadCode(m2, E, ReadSeeds.Op(), codeA)).Json().GetProperty("error").GetString() == "イベントがないか、受付する権限がありません。", "担当でない管理者は、コードが合っていても同じ404（権限を先に確かめる）");
            Check((await ReadCode(m2, E2, ReadSeeds.Op(), codeA)).Code == 404 && (await ReadCode(m2, E2, ReadSeeds.Op(), ShortCode(io))).Code == 200, "別イベントでは、このイベントのコードは使えない（コードはイベントごと）");

            // ---- 再発行：旧コードは無効、新コードは有効。導入前に発行した行（コードなし）はQRだけ -----------------------------
            var re = await Issue(a, E, 1); var codeA2 = ShortCode(re);
            Check(re.Code == 200 && codeA2 != codeA && (await ReadCode(m, E, ReadSeeds.Op(), codeA)).Code == 404 && (await ReadCode(m, E, ReadSeeds.Op(), codeA2)).Code == 200, "再発行すると旧コードは使えなくなり、新しいコードが使える");
            await h.Db(async d => { await d.EventParticipantQrs.Where(x => x.EventId == E && x.UserId == pb.Id).ExecuteUpdateAsync(u => u.SetProperty(q => q.ShortCodeHash, (string?)null)); });
            var legacy = await b.Get(Path(E));
            Check(legacy.Code == 200 && legacy.Json().GetProperty("code").ValueKind == JsonValueKind.Null && legacy.Json().GetProperty("displayable").GetBoolean() && (await ReadSeeds.Read(m, E, ReadSeeds.Op(), TokenOf(ib))).Code == 200, "コード導入前の行（ハッシュなし）はコードnull。QRでの読取りは通る");
            Check((await ReadCode(m, E, ReadSeeds.Op(), ShortCode(ib))).Code == 404, "ハッシュのない行は、コードでは読めない");
            // 一意：同じイベントで同じコードのハッシュは2行に持てない
            var dup = false;
            var hashA = await h.Db(async d => await d.EventParticipantQrs.AsNoTracking().Where(x => x.EventId == E && x.UserId == pa.Id).Select(x => x.ShortCodeHash).SingleAsync());
            try { await h.Db(async d => { await d.EventParticipantQrs.Where(x => x.EventId == E && x.UserId == pb.Id).ExecuteUpdateAsync(u => u.SetProperty(q => q.ShortCodeHash, hashA)); }); }
            catch (Exception e) when (e is DbUpdateException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) { dup = true; }
            Check(dup, "同じイベントで同じコードのハッシュを2人に持たせようとすると、一意索引が拒む");
        }
        // ---- 当てずっぽうの対策：管理者ごとの無効な試行は20回／10分の既定。コードは、イベント全体でも数える（管理者別の3倍） -----------
        await using (var h = await Harness.StartAsync(o => o.InvalidReadPermitLimit = 2))
        {
            var pa = await h.SeedUser("gca"); var m1 = await h.SeedUser("gm1"); var m2 = await h.SeedUser("gm2"); var m3 = await h.SeedUser("gm3");
            const string E = "cg1";
            await SeedEvent(h, E, admins: [m1, m2, m3]); await Assign(h, E, "s1", "vo", pa);
            var (a, _) = await h.Login(pa); var (c1, _) = await h.Login(m1); var (c2, _) = await h.Login(m2); var (c3, _) = await h.Login(m3);
            foreach (var x in new[] { a, c1, c2, c3 }) await x.Csrf();
            var good = ShortCode(await Issue(a, E, 0));
            var codes = new List<int>();
            for (var i = 0; i < 3; i++) codes.Add((await ReadCode(c1, E, ReadSeeds.Op(), "00000000")).Code);
            Check(codes[0] == 404 && codes[1] == 404 && codes[2] == 429, "無効なコードは管理者ごとに数え、上限（この検査では2回）を超えると429");
            Check((await ReadCode(c1, E, ReadSeeds.Op(), good)).Code == 200, "枠が尽きても、有効なコードの読取りは通る（受付を止めない）");
            var other = new List<int>();
            for (var i = 0; i < 6; i++) other.Add((await ReadCode(i % 2 == 0 ? c2 : c3, E, ReadSeeds.Op(), "11111111")).Code);
            Check(other.Contains(429), "管理者を替えても、イベント全体の無効なコードが上限（管理者別の3倍＝6回）を超えると429");
        }
        Console.WriteLine($"受付コードAPI: 成功（{watch.Elapsed.TotalSeconds:0.0}秒）");
    }
}
