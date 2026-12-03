using Microsoft.EntityFrameworkCore;
using static Checks;
using static EntryChecks;
using static ReleaseChecks;

/// <summary>
/// 管理者による解除の同時実行の検査。Task.WhenAll で解除と登録・解除どうし・同じ操作番号を同時に流し、トランザクション＋条件付き更新で整合が保たれることを確かめる。
/// 判定は結果の件数ではなく不変条件（枠の持ち主は高々1名・解除は1回だけ書く・応答とDBの状態が一致）で行う。
/// </summary>
static class ReleaseConcurrencyChecks
{
    const int Rounds = 20;
    static string Slot(int i) => Sl("rc1", "s" + i, "gt");

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        Unlimit(h);
        var ua = await h.SeedUser("xa"); var ub = await h.SeedUser("xb"); var m1 = await h.SeedUser("xm1"); var m2 = await h.SeedUser("xm2");
        const string E = "rc1";
        await SeedEvent(h, E, songs: 4, slotDefs: ["gt"], admins: [m1, m2]);
        var (ca, _) = await h.Login(ua); var (cb, _) = await h.Login(ub); var (cm1, _) = await h.Login(m1); var (cm2, _) = await h.Login(m2);
        foreach (var x in new[] { ca, cb, cm1, cm2 }) await x.Csrf(); // 同時要求の前にCSRFトークンを取っておく
        var phase = E + ":cu";

        // 1. 解除と、同じ枠への別の人の登録を同時に：解除は必ず成功（持ち主aは解除まで不変）。bの登録は「解除前＝taken」か「解除後＝registered」のどちらか。最終の持ち主は応答と一致する。
        var afterRelease = 0;
        for (var k = 1; k <= Rounds; k++)
        {
            await ResetAll(h);
            await Assign(h, Slot(1), ua, phase);
            var rel = Rel(cm1, E, [B("同時 " + k, [(Slot(1), ua)])]);
            var reg = Reg(cb, E, "cu", [Slot(1)]);
            var rs = await Task.WhenAll(rel, reg);
            var owner = (await h.Db(async d => await d.SongParts.AsNoTracking().SingleAsync(x => x.Id == Slot(1)))).AssignedUserId;
            var registered = rs[1].Code == 200 && St(rs[1])[0] == "registered";
            var taken = rs[1].Code == 200 && St(rs[1])[0] == "taken";
            if (registered) afterRelease++;
            Check(rs[0].Code == 200 && J(St(rs[0])) == "released" && (registered ^ taken) && owner == (registered ? ub.Id : null), $"解除と登録の同時実行でも枠の持ち主は応答と一致（{k}回目）");
            var counts = await h.Db(async d => (await d.Audits.CountAsync(x => x.Action == "SongPartReleased"), await d.Audits.CountAsync(x => x.Action == "SongPartRegistered")));
            Check(counts == (1, registered ? 1 : 0), $"解除の監査は1行・登録の監査は成功したときだけ（{k}回目）");
        }
        Console.WriteLine($"  解除と登録の同時実行: 解除後に登録が成功 {afterRelease}／{Rounds}回");

        // 2. 2人の管理者が同じ枠を同時に解除：解除は1回だけ書き、もう一方は already
        for (var k = 1; k <= Rounds; k++)
        {
            await ResetAll(h);
            await Assign(h, Slot(2), ua, phase);
            var rs = await Task.WhenAll(Rel(cm1, E, [B("管理者1", [(Slot(2), ua)])]), Rel(cm2, E, [B("管理者2", [(Slot(2), ua)])]));
            var released = rs.Count(r => r.Code == 200 && St(r)[0] == "released"); var already = rs.Count(r => r.Code == 200 && St(r)[0] == "already");
            var counts = await h.Db(async d => (await d.Audits.CountAsync(), await d.RegistrationOperations.CountAsync(), (await d.SongParts.AsNoTracking().SingleAsync(x => x.Id == Slot(2))).RowVersion, (await d.EventParticipantStates.SingleAsync()).RowVersion));
            Check(released == 1 && already == 1 && counts == (1, 1, 2L, 1L), $"2人の管理者の同時解除は1回だけ書く（{k}回目）");
        }

        // 3. 同じ操作者が同じ操作番号・同じ内容を同時に送る：実体は1回だけ書かれ、全てが同じ結果
        for (var k = 1; k <= Rounds / 2; k++)
        {
            await ResetAll(h);
            await Assign(h, Slot(3), ua, phase); await Assign(h, Slot(4), ub, phase);
            var op = Op();
            var rs = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Rel(cm1, E, [B("同じ操作", [(Slot(3), ua), (Slot(4), ub)])], op)));
            var counts = await h.Db(async d => (await d.RegistrationOperations.CountAsync(), await d.Audits.CountAsync(), await d.EventParticipantStates.CountAsync(), (await d.SongParts.AsNoTracking().SingleAsync(x => x.Id == Slot(3))).RowVersion));
            Check(rs.All(r => r.Code == 200 && J(St(r)) == "released,released") && counts == (2, 2, 2, 2L), $"同じ操作番号の同時送信は1回だけ書く（{k}回目）");
        }

        // 4. 同じ枠を含む別内容・別操作番号を同時に（解除と、持ち主が違うという主張）：持ち主aの枠に対し、正しい主張は解除・誤った主張(b)は全件拒否
        for (var k = 1; k <= Rounds / 2; k++)
        {
            await ResetAll(h);
            await Assign(h, Slot(1), ua, phase);
            var rs = await Task.WhenAll(Rel(cm1, E, [B("正しい", [(Slot(1), ua)])]), Rel(cm2, E, [B("誤り", [(Slot(1), ub)])]));
            var owner = (await h.Db(async d => await d.SongParts.AsNoTracking().SingleAsync(x => x.Id == Slot(1)))).AssignedUserId;
            // 誤った主張が先なら 409 assignmentChanged、後なら（枠が空いているため）already。どちらでも解除は1回だけで、枠は空き。
            Check(rs[0].Code == 200 && St(rs[0])[0] == "released" && (rs[1].Code == 409 && Code(rs[1]) == "assignmentChanged" || rs[1].Code == 200 && St(rs[1])[0] == "already") && owner is null && await h.Db(async d => await d.Audits.CountAsync()) == 1,
                $"持ち主の主張が違う解除は書かず、正しい解除は1回だけ（{k}回目）");
        }
        Check(!h.Logs.Text.Contains("example.invalid"), "同時実行の検査でもログへメールを出さない");
        Console.WriteLine($"  解除の同時実行検査: {watch.Elapsed.TotalSeconds:F1}秒");
    }
}
