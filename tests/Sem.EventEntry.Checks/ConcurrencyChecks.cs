using Microsoft.EntityFrameworkCore;
using static Checks;
using static EntryChecks;

/// <summary>
/// 同時実行の検査（T03）。Task.WhenAll で別ユーザー・同一本人の要求を同時に流し、先着はトランザクション＋条件付き更新で保証されることを確かめる。
/// 判定は結果の件数ではなく不変条件（同じ枠は必ず1名・曲数上限を超えない・最終人数枠は1名・DBの割当と応答が一致）で行う。
/// </summary>
static class ConcurrencyChecks
{
    const int Rounds = 20;

    static async Task<Dictionary<string, string?>> Owners(Harness h, string e) => await h.Db(async d =>
        await d.SongParts.AsNoTracking().Where(x => x.EventId == e).ToDictionaryAsync(x => x.Id, x => x.AssignedUserId));

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        var users = new List<(Seed Seed, Client Client)>();
        foreach (var tag in new[] { "ca", "cb", "cc", "cd" })
        {
            var seed = await h.SeedUser(tag); var (cl, _) = await h.Login(seed); await cl.Csrf(); users.Add((seed, cl)); // 同時要求の前にCSRFトークンを取っておく
        }
        const string E = "cc1", EP = "cc2", EC = "cc3", EK = "cc4";
        await SeedEvent(h, E, songs: 20, slotDefs: ["gt"]);
        await SeedEvent(h, EP, songs: 3, active: "p1");
        await SeedEvent(h, EC, capacity: 1, songs: 4, slotDefs: ["gt"]);
        await SeedEvent(h, EK, capacity: 2, songs: 4, slotDefs: ["gt"]);

        // 1. 同じ枠を3人が同時に取る：必ず1名だけ（20回）
        for (var k = 1; k <= Rounds; k++)
        {
            var slot = Sl(E, "s" + k, "gt");
            var rs = await Task.WhenAll(users.Take(3).Select(u => Reg(u.Client, E, "cu", [slot])));
            var winners = rs.Select((r, i) => (r, i)).Where(x => x.r.Code == 200 && St(x.r)[0] == "registered").Select(x => x.i).ToArray();
            var losers = rs.Count(r => r.Code == 200 && St(r)[0] == "taken");
            var owner = (await Owners(h, E))[slot];
            Check(rs.All(r => r.Code == 200) && winners.Length == 1 && losers == 2 && owner == users[winners[0]].Seed.Id, $"同じ枠の同時登録は必ず1名（{k}回目）");
        }
        Check(await h.Db(async d => await d.RegistrationOperations.CountAsync() == Rounds && await d.Audits.CountAsync() == Rounds && await d.BusinessNotifications.CountAsync() == Rounds), "勝者の操作記録・監査・登録メールだけが書かれる（敗者は書かない）");
        await Reset(h);

        // 2. 重なる複数枠の一括登録：各枠は高々1名・応答のregisteredとDBの割当が一致
        for (var k = 0; k < 10; k++)
        {
            string[] a = [Sl(E, "s1", "gt"), Sl(E, "s2", "gt"), Sl(E, "s3", "gt")], b = [Sl(E, "s3", "gt"), Sl(E, "s4", "gt"), Sl(E, "s5", "gt")], c = [Sl(E, "s5", "gt"), Sl(E, "s6", "gt"), Sl(E, "s1", "gt")];
            var sets = new[] { a, b, c };
            var rs = await Task.WhenAll(sets.Select((s, i) => Reg(users[i].Client, E, "cu", s)));
            var owners = await Owners(h, E);
            var ok = rs.All(r => r.Code == 200);
            for (var i = 0; i < 3 && ok; i++)
                for (var j = 0; j < sets[i].Length; j++)
                    ok &= (St(rs[i])[j] == "registered") == (owners[sets[i][j]] == users[i].Seed.Id) && (St(rs[i])[j] is "registered" or "taken");
            var registeredSlots = rs.SelectMany((r, i) => St(r).Select((s, j) => (s, slot: sets[i][j]))).Where(x => x.s == "registered").Select(x => x.slot).ToArray();
            Check(ok && registeredSlots.Distinct().Count() == registeredSlots.Length && registeredSlots.Length == owners.Count(x => x.Value is not null), $"重なる一括登録でも各枠は1名・応答とDBが一致（{k + 1}回目）");
            await Reset(h);
        }

        // 3. 同一本人の並行要求：曲数上限（1曲）を超えない
        for (var k = 0; k < 10; k++)
        {
            var me = users[0];
            var rs = await Task.WhenAll(new[] { "s1", "s2", "s3" }.Select(s => Reg(me.Client, EP, "p1", [Sl(EP, s, "gt")])));
            var okCount = rs.Count(r => r.Code == 200 && St(r)[0] == "registered");
            var limit = rs.Count(r => r.Code == 409 && Code(r) == "pickLimit");
            var songs = await h.Db(async d => await d.SongParts.AsNoTracking().Where(x => x.EventId == EP && x.AssignedUserId == me.Seed.Id).Select(x => x.SongId).Distinct().CountAsync());
            Check(okCount == 1 && limit == 2 && songs == 1, $"同一本人の並行要求でも曲数上限を超えない（{k + 1}回目）");
            await Reset(h);
        }

        // 4. 同一本人が同じ操作番号・同じ内容を同時に送る：実体は1回だけ書かれ、全てが同じ結果
        for (var k = 0; k < 10; k++)
        {
            var me = users[1]; var op = Guid.NewGuid().ToString();
            var rs = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Reg(me.Client, E, "cu", [Sl(E, "s7", "gt"), Sl(E, "s8", "gt")], op)));
            var counts = await h.Db(async d => (await d.RegistrationOperations.CountAsync(), await d.Audits.CountAsync(), (await d.EventParticipantStates.SingleAsync()).RowVersion, await d.BusinessNotifications.CountAsync()));
            Check(rs.All(r => r.Code == 200 && J(St(r)) == "registered,registered") && counts == (1, 2, 1L, 1), $"同じ操作番号の同時送信は1回だけ書く（登録メールも1通）（{k + 1}回目）");
            await Reset(h);
        }

        // 5. 最終の人数枠：別々の枠を別々の人が同時に取る。上限1人なら必ず1名
        for (var k = 0; k < 10; k++)
        {
            var rs = await Task.WhenAll(users.Take(3).Select((u, i) => Reg(u.Client, EC, "cu", [Sl(EC, "s" + (i + 1), "gt")])));
            var okc = rs.Count(r => r.Code == 200 && St(r)[0] == "registered"); var capc = rs.Count(r => r.Code == 409 && Code(r) == "capacity");
            var people = await h.Db(async d => await d.SongParts.AsNoTracking().Where(x => x.EventId == EC && x.AssignedUserId != null).Select(x => x.AssignedUserId).Distinct().CountAsync());
            Check(okc == 1 && capc == 2 && people == 1, $"最終の人数枠の同時登録は必ず1名（{k + 1}回目）");
            await Reset(h);
        }

        // 6. 観覧者の切替は人数を増やさない：上限2・観覧1名（先頭の利用者）＋同時に切替・新規2名 → 切替は必ず成功、新規は1名だけ
        for (var k = 0; k < 10; k++)
        {
            await h.Db(async d => { d.EventSpectators.Add(new Sem.Web.Core.EventSpectator { EventId = EK, UserId = users[0].Seed.Id, RegisteredAt = "2026-10-26T00:00:00.000Z", RegisteredBy = users[0].Seed.Id }); await d.SaveChangesAsync(); });
            var rs = await Task.WhenAll(users.Take(3).Select((u, i) => Reg(u.Client, EK, "cu", [Sl(EK, "s" + (i + 1), "gt")])));
            var people = await h.Db(async d => await d.SongParts.AsNoTracking().Where(x => x.EventId == EK && x.AssignedUserId != null).Select(x => x.AssignedUserId).Distinct().CountAsync());
            var spectators = await h.Db(async d => await d.EventSpectators.CountAsync());
            Check(rs[0].Code == 200 && St(rs[0])[0] == "registered" && rs[0].Json().GetProperty("spectatorConverted").GetBoolean() &&
                  rs.Skip(1).Count(r => r.Code == 200) == 1 && rs.Skip(1).Count(r => r.Code == 409 && Code(r) == "capacity") == 1 && people == 2 && spectators == 0, $"観覧→演奏の切替は人数上限でも成功し、新規は上限まで（{k + 1}回目）");
            await Reset(h);
        }

        // 7. 観覧申込み（WP16 PR①）：最後の人数枠を観覧と登録で取り合う。上限1人なら必ず1名（演奏＋観覧のユニーク人数）
        await SeedEvent(h, "cs1", capacity: 1, songs: 4, slotDefs: ["gt"]);
        for (var k = 0; k < 10; k++)
        {
            var rs = await Task.WhenAll(SpectatorChecks.Spec(users[0].Client, "cs1", "cu"), Reg(users[1].Client, "cs1", "cu", [Sl("cs1", "s1", "gt")]), SpectatorChecks.Spec(users[2].Client, "cs1", "cu"));
            var people = await h.Db(async d => (await d.SongParts.AsNoTracking().Where(x => x.EventId == "cs1" && x.AssignedUserId != null).Select(x => x.AssignedUserId!).ToListAsync())
                .Union(await d.EventSpectators.AsNoTracking().Where(x => x.EventId == "cs1").Select(x => x.UserId).ToListAsync()).Distinct().Count());
            Check(rs.Count(r => r.Code == 200) == 1 && rs.Count(r => r.Code == 409 && Code(r) == "capacity") == 2 && people == 1, $"最後の人数枠を観覧と登録で取り合っても必ず1名（{k + 1}回目）");
            await Reset(h);
        }

        // 8. 同一本人の観覧申込みと演奏登録の同時送信：登録は必ず成功し、観覧と演奏の両立（二重状態）にならない
        for (var k = 0; k < 10; k++)
        {
            var me = users[3];
            var rs = await Task.WhenAll(SpectatorChecks.Spec(me.Client, E, "cu"), Reg(me.Client, E, "cu", [Sl(E, "s9", "gt")]));
            var performer = await h.Db(async d => await d.SongParts.AsNoTracking().AnyAsync(x => x.EventId == E && x.AssignedUserId == me.Seed.Id));
            var spectator = await h.Db(async d => await d.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == E && x.UserId == me.Seed.Id));
            Check(rs[1].Code == 200 && St(rs[1])[0] == "registered" && performer && !spectator && (rs[0].Code == 200 || rs[0].Code == 409 && Code(rs[0]) == "performer"), $"同一本人の観覧と登録の同時送信でも演奏と観覧は両立しない（{k + 1}回目）");
            await Reset(h);
        }

        // 9. 同じ操作番号・同じ内容の観覧申込みを同時に送る：実体は1回だけ書かれ、全てが同じ200
        for (var k = 0; k < 10; k++)
        {
            var me = users[1]; var op = Guid.NewGuid().ToString();
            var rs = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => SpectatorChecks.Spec(me.Client, E, "cu", op: op)));
            var counts = await h.Db(async d => (await d.RegistrationOperations.CountAsync(), await d.Audits.CountAsync(x => x.Action == "SpectatorRegistered"), await d.EventSpectators.CountAsync(), (await d.EventParticipantStates.SingleAsync()).RowVersion));
            Check(rs.All(r => r.Code == 200) && counts == (1, 1, 1, 1L), $"同じ操作番号の観覧申込みの同時送信は1回だけ書く（{k + 1}回目）");
            await Reset(h);
        }
        // 10. 回答だけの更新（WP17 PR①）：同じ操作番号・同じ内容を同時に送る。実体は1回だけ書かれ（操作記録・回答の監査・コメント各1件）、全てが同じ200
        const string EA = "ca1";
        var mgr = await h.SeedUser("cm"); var (cmgr, _) = await h.Login(mgr); await cmgr.Csrf();
        ReleaseChecks.Unlimit(h);
        await SeedEvent(h, EA, songs: 4, slotDefs: ["gt"], admins: [mgr]);
        await h.Db(async d => { d.EventQuestions.Add(new Sem.Web.Core.EventQuestion { Id = EA + ":q1", EventId = EA, Text = "合成の設問", Type = "YesNo", Required = false, Public = true, SortOrder = 1 }); await d.SaveChangesAsync(); });
        var qa = EA + ":q1";
        async Task ResetAnswers() { await ReleaseChecks.ResetAll(h); await h.Db(async d => { await d.EventQuestionAnswers.ExecuteDeleteAsync(); await d.EventComments.ExecuteDeleteAsync(); }); }
        for (var k = 0; k < 10; k++)
        {
            var me = users[0]; var op = Guid.NewGuid().ToString();
            Check((await Reg(me.Client, EA, "cu", [Sl(EA, "s1", "gt")])).Code == 200, "（準備）演奏者になる");
            var rs = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => AnswerOnlyChecks.Ans(me.Client, EA, "cu", new() { [qa] = "YES" }, "同時のコメント", op)));
            var counts = await h.Db(async d => (await d.RegistrationOperations.CountAsync(x => x.Kind == "Answers"), await d.Audits.CountAsync(x => x.Action == "EventAnswersUpdated"), await d.Audits.CountAsync(x => x.Action == "CommentCreated"),
                await d.EventComments.CountAsync(), await d.EventQuestionAnswers.CountAsync(), (await d.EventParticipantStates.SingleAsync()).RowVersion));
            Check(rs.All(r => r.Code == 200) && counts == (1, 1, 1, 1, 1, 1L), $"同じ操作番号の回答更新の同時送信は1回だけ書く（{k + 1}回目）");
            await ResetAnswers();
        }

        // 11. 回答更新と管理者による解除の同時実行：解除は必ず成功し、回答更新は「解除前＝200」か「解除後＝409 notParticipant（何も書かない）」のどちらか。参加者でなくなった人の回答は書かれない
        var sawBefore = 0;
        for (var k = 1; k <= Rounds; k++)
        {
            await ResetAnswers();
            await ReleaseChecks.Assign(h, Sl(EA, "s2", "gt"), users[1].Seed, EA + ":cu");
            var rs = await Task.WhenAll(ReleaseChecks.Rel(cmgr, EA, [ReleaseChecks.B("同時 " + k, [(Sl(EA, "s2", "gt"), users[1].Seed)])]), AnswerOnlyChecks.Ans(users[1].Client, EA, "cu", new() { [qa] = "NO" }, "同時の投稿"));
            var written = await h.Db(async d => (await d.EventQuestionAnswers.CountAsync(), await d.EventComments.CountAsync(), await d.RegistrationOperations.CountAsync(x => x.Kind == "Answers")));
            var okAns = rs[1].Code == 200; var np = rs[1].Code == 409 && Code(rs[1]) == "notParticipant";
            if (okAns) sawBefore++;
            Check(rs[0].Code == 200 && J(St(rs[0])) == "released" && (okAns ^ np) && written == (okAns ? (1, 1, 1) : (0, 0, 0)), $"回答更新と解除の同時実行でも書込みは応答と一致する（{k}回目）");
        }
        Console.WriteLine($"  回答更新と解除の同時実行: 解除前に回答更新が成功 {sawBefore}／{Rounds}回");
        // 観覧者の削除と回答更新
        for (var k = 1; k <= Rounds; k++)
        {
            await ResetAnswers();
            await ReleaseChecks.Spec(h, EA, users[2].Seed);
            var rs = await Task.WhenAll(ReleaseChecks.Rel(cmgr, EA, [ReleaseChecks.B("同時 " + k, null, users[2].Seed)]), AnswerOnlyChecks.Ans(users[2].Client, EA, "cu", new() { [qa] = "YES" }));
            var answersRows = await h.Db(async d => await d.EventQuestionAnswers.CountAsync());
            var okAns = rs[1].Code == 200; var np = rs[1].Code == 409 && Code(rs[1]) == "notParticipant";
            Check(rs[0].Code == 200 && (okAns ^ np) && answersRows == (okAns ? 1 : 0), $"観覧者の削除と回答更新の同時実行でも書込みは応答と一致する（{k}回目）");
        }

        // 12. 同一本人の演奏登録と回答更新の同時実行：どちらも成功し、参加状態の版は登録の分（+1）だけ進む
        for (var k = 0; k < 10; k++)
        {
            await ResetAnswers();
            var me = users[3];
            Check((await Reg(me.Client, EA, "cu", [Sl(EA, "s3", "gt")])).Code == 200, "（準備）演奏者になる");
            var rs = await Task.WhenAll(AnswerOnlyChecks.Ans(me.Client, EA, "cu", new() { [qa] = "YES" }), Reg(me.Client, EA, "cu", [Sl(EA, "s4", "gt")]));
            var mine = await h.Db(async d => (await d.SongParts.CountAsync(x => x.EventId == EA && x.AssignedUserId == me.Seed.Id), await d.EventQuestionAnswers.CountAsync(x => x.UserId == me.Seed.Id), (await d.EventParticipantStates.SingleAsync(x => x.UserId == me.Seed.Id)).RowVersion));
            Check(rs[0].Code == 200 && rs[1].Code == 200 && St(rs[1])[0] == "registered" && mine == (2, 1, 2L), $"登録と回答更新の同時送信は両方成功し、参加状態の版は登録の分だけ進む（{k + 1}回目）");
        }
        // 13. コメントのみの投稿（WP17 PR③）：同じ操作番号・同じ内容を20並列で送る。コメント・操作記録・監査は1件だけ、全てが同じ200
        for (var k = 0; k < 5; k++)
        {
            await ResetAnswers(); await h.Db(async d => await d.CommentOperations.ExecuteDeleteAsync());
            var me = users[0]; var op = Guid.NewGuid().ToString();
            var rs = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => CommentChecks.Cmt(me.Client, EA, "同時のコメント", op)));
            var counts = await h.Db(async d => (await d.EventComments.CountAsync(), await d.CommentOperations.CountAsync(), await d.Audits.CountAsync(x => x.Action == "CommentCreated")));
            Check(rs.All(r => r.Code == 200 && r.Json().GetProperty("status").GetString() == "posted") && counts == (1, 1, 1), $"同じ操作番号のコメント投稿の20並列は1件だけ書く（{k + 1}回目）");
        }
        // 別内容を同じ操作番号で同時に送る：書かれるのは先着の1件だけで、残りは409 operationId
        for (var k = 0; k < 5; k++)
        {
            await ResetAnswers(); await h.Db(async d => await d.CommentOperations.ExecuteDeleteAsync());
            var me = users[1]; var op = Guid.NewGuid().ToString();
            var rs = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => CommentChecks.Cmt(me.Client, EA, "同時のコメント" + (i % 2), op)));
            var bodies = await h.Db(async d => await d.EventComments.AsNoTracking().Select(x => x.Body).ToListAsync());
            Check(rs.Count(r => r.Code == 200) >= 1 && rs.All(r => r.Code == 200 || r.Code == 409 && Code(r) == "operationId") && bodies.Count == 1, $"同じ操作番号の別内容の同時送信は先着の1件だけ書く（{k + 1}回目）");
        }
        // 別々の操作番号の同時投稿は全て保存される
        await ResetAnswers(); await h.Db(async d => await d.CommentOperations.ExecuteDeleteAsync());
        var many = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => CommentChecks.Cmt(users[i % 4].Client, EA, "並列のコメント" + i)));
        Check(many.All(r => r.Code == 200) && await h.Db(async d => (await d.EventComments.CountAsync(), await d.CommentOperations.CountAsync())) == (10, 10), "別々の操作番号の同時投稿は全て1件ずつ保存される");
        // 14. 管理者によるコメント削除（WP17 PR⑤）：2人の管理者が同じコメントを同時に削除する。必ず deleted と already が1件ずつで、操作記録・監査は1件
        var adminSeed = await h.SeedUser("cadm", admin: true); var (cadm, _) = await h.Login(adminSeed); await cadm.Csrf();
        async Task ResetComments() { await ResetAnswers(); await h.Db(async d => await d.CommentOperations.ExecuteDeleteAsync()); }
        for (var k = 0; k < 10; k++)
        {
            await ResetComments();
            var target = await CommentDeleteChecks.SeedComment(h, EA, users[0].Seed);
            var rs = await Task.WhenAll(CommentDeleteChecks.Del(cmgr, EA, target), CommentDeleteChecks.Del(cadm, EA, target));
            var statuses = rs.Select(r => r.Json().GetProperty("status").GetString()).Order(StringComparer.Ordinal).ToArray();
            var counts = await h.Db(async d => (await d.EventComments.CountAsync(), await d.CommentOperations.CountAsync(x => x.Kind == "Delete"), await d.Audits.CountAsync(x => x.Action == "CommentDeleted")));
            Check(rs.All(r => r.Code == 200) && statuses.SequenceEqual(["already", "deleted"]) && counts == (0, 1, 1), $"2人の管理者の同時削除は deleted と already が1件ずつ（{k + 1}回目）");
        }
        // 同じ操作番号・同じ内容の20並列：全てが同じ200（deleted）で、操作記録・監査は1件
        for (var k = 0; k < 5; k++)
        {
            await ResetComments();
            var target = await CommentDeleteChecks.SeedComment(h, EA, users[0].Seed); var op = Guid.NewGuid().ToString();
            var rs = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => CommentDeleteChecks.Del(cmgr, EA, target, op)));
            var counts = await h.Db(async d => (await d.EventComments.CountAsync(), await d.CommentOperations.CountAsync(), await d.Audits.CountAsync(x => x.Action == "CommentDeleted")));
            Check(rs.All(r => r.Code == 200 && r.Json().GetProperty("status").GetString() == "deleted") && counts == (0, 1, 1), $"同じ操作番号のコメント削除の20並列は1回だけ書く（{k + 1}回目）");
        }
        // 別内容を同じ操作番号で同時に送る：書かれるのは先着の1件だけで、残りは409 operationId
        for (var k = 0; k < 5; k++)
        {
            await ResetComments();
            var t0 = await CommentDeleteChecks.SeedComment(h, EA, users[0].Seed); var t1 = await CommentDeleteChecks.SeedComment(h, EA, users[1].Seed); var op = Guid.NewGuid().ToString();
            var rs = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => CommentDeleteChecks.Del(cmgr, EA, i % 2 == 0 ? t0 : t1, op)));
            var left = await h.Db(async d => await d.EventComments.CountAsync());
            Check(rs.Count(r => r.Code == 200) >= 1 && rs.All(r => r.Code == 200 || r.Code == 409 && Code(r) == "operationId") && left == 1 && await h.Db(async d => await d.CommentOperations.CountAsync()) == 1, $"同じ操作番号の別内容の同時送信は先着の1件だけ消す（{k + 1}回目）");
        }
        // 削除と投稿の同時実行：投稿は必ず成功して残り、削除対象だけが消える
        for (var k = 0; k < 10; k++)
        {
            await ResetComments();
            var target = await CommentDeleteChecks.SeedComment(h, EA, users[1].Seed);
            var rs = await Task.WhenAll(CommentDeleteChecks.Del(cmgr, EA, target), CommentChecks.Cmt(users[0].Client, EA, "同時の投稿" + k), CommentChecks.Cmt(users[2].Client, EA, "同時の投稿B" + k));
            var left = await h.Db(async d => await d.EventComments.AsNoTracking().Select(x => x.Id).ToListAsync());
            Check(rs.All(r => r.Code == 200) && rs[0].Json().GetProperty("status").GetString() == "deleted" && left.Count == 2 && !left.Contains(target), $"削除と投稿の同時実行でも、投稿は残り削除対象だけが消える（{k + 1}回目）");
        }
        // 削除と投稿の再送の同時実行：コメントは作り直されない
        for (var k = 0; k < 10; k++)
        {
            await ResetComments();
            var op = Guid.NewGuid().ToString();
            Check((await CommentChecks.Cmt(users[0].Client, EA, "再送の検査", op)).Code == 200, "（準備）コメントを投稿する");
            var target = (await h.Db(async d => await d.EventComments.AsNoTracking().Select(x => x.Id).ToListAsync())).Single();
            var rs = await Task.WhenAll(CommentDeleteChecks.Del(cmgr, EA, target), CommentChecks.Cmt(users[0].Client, EA, "再送の検査", op), CommentChecks.Cmt(users[0].Client, EA, "再送の検査", op));
            Check(rs.All(r => r.Code == 200) && await h.Db(async d => (await d.EventComments.CountAsync(), await d.CommentOperations.CountAsync())) == (0, 2), $"削除と投稿の再送の同時実行でもコメントは作り直されない（{k + 1}回目）");
        }
        Check(!h.Logs.Text.Contains("example.invalid"), "同時実行の検査でもログへメールを出さない");
    }
}
