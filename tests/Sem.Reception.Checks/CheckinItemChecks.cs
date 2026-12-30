using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static Seeds;

/// <summary>
/// チェックイン項目（受付時に参加者へ示す確認・対応事項）のAPI（受付の接続書⑪）の検査。実HTTP経路・合成DB・偽の時計。
/// 項目の編集（担当管理者・全体管理者）、新規イベントの既定値（全体管理者だけ）、参加者本人の確認（管理者の読取の後・未確認でも受付は止めない）、管理者向けの確認状況。
/// </summary>
static class CheckinItemChecks
{
    static string ItemsPath(string e) => $"/api/ui/events/{e}/checkin-items";
    static string ConfirmPath(string e) => $"/api/ui/events/{e}/checkin-confirmation";
    static string ListPath(string e) => $"/api/ui/events/{e}/checkin-confirmations";
    const string PresetPath = "/api/ui/checkin-item-presets";
    static object[] Items(params (string? Id, string Text)[] items) => items.Select(i => (object)new { id = i.Id, text = i.Text }).ToArray();
    static Task<Resp> Save(Client c, string path, string version, params (string? Id, string Text)[] items) => c.Post(path, new { expectedVersion = version, items = Items(items) });
    static string Version(Resp r) => r.Json().GetProperty("version").GetString()!;
    static string[] Ids(Resp r) => r.Json().GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetString()!).ToArray();
    static string[] Texts(Resp r) => r.Json().GetProperty("items").EnumerateArray().Select(x => x.GetProperty("text").GetString()!).ToArray();

    public static async Task RunAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using var h = await Harness.StartAsync();
        var admin = await h.SeedUser("ciadm", "合成 全体管理者", admin: true); var mgr = await h.SeedUser("cimgr", "合成 担当管理者"); var mgr2 = await h.SeedUser("cimgr2", "合成 別イベント担当");
        var pa = await h.SeedUser("cipa", "合成 演奏者"); var sp = await h.SeedUser("cisp", "合成 観覧者"); var np = await h.SeedUser("cinp", "合成 非参加者");
        const string E = "ci1", E2 = "ci2";
        await SeedEvent(h, E, admins: mgr); await SeedEvent(h, E2, admins: mgr2);
        await Assign(h, E, "s1", "vo", pa); await Spectate(h, E, sp);
        var anon = h.NewClient();
        var (adm, _) = await h.Login(admin); var (mg, _) = await h.Login(mgr); var (mg2, _) = await h.Login(mgr2);
        var (a, _) = await h.Login(pa); var (s, _) = await h.Login(sp); var (n, _) = await h.Login(np);
        foreach (var x in new[] { adm, mg, mg2, a, s, n }) await x.Csrf();

        // ---- 認証・権限（入力検査より先）。非担当・不明は区別できない同じ404 -------------------------------------------------
        Check((await anon.Get(ItemsPath(E))).Code == 401 && (await anon.Post(ItemsPath(E), new { })).Code == 401 && (await anon.Get(PresetPath)).Code == 401 &&
              (await anon.Get(ConfirmPath(E))).Code == 401 && (await anon.Get(ListPath(E))).Code == 401, "未認証は401");
        var denied = new[] { await a.Get(ItemsPath(E)), await n.Get(ItemsPath(E)), await mg2.Get(ItemsPath(E)), await adm.Get(ItemsPath("nonexistent")),
            await a.Post(ItemsPath(E), new { }), await mg2.Post(ItemsPath(E), new { }) };
        Check(denied.All(r => r.Code == 404 && r.Body == denied[0].Body && r.Headers == denied[0].Headers), "非担当・不明・本人（非管理者）は同じ404（入力検査の結果も返さない）");
        Check((await mg.Get(PresetPath)).Code == 403 && (await a.Get(PresetPath)).Code == 403 && (await mg.Post(PresetPath, new { })).Code == 403, "既定値は全体管理者だけ（担当管理者・一般は403。入力検査より先）");
        Check((await mg2.Get(ListPath(E))).Code == 404 && (await a.Get(ListPath(E))).Code == 404, "確認状況は担当管理者・全体管理者だけ");
        Check((await a.Get(ItemsPath(E) + "?x=1")).Code == 400, "クエリ文字列は400");

        // ---- イベントの項目：読取・追加 ------------------------------------------------------------------------------------
        var r0 = await mg.Get(ItemsPath(E));
        var v0 = Version(r0);
        Check(r0.Code == 200 && NoStore(r0) && Ids(r0).Length == 0 && v0.Length == 64, "担当管理者の読取：最初は0件");
        Check((await adm.Get(ItemsPath(E))).Code == 200 && Version(await adm.Get(ItemsPath(E))) == v0, "全体管理者も読める（同じ内容版）");
        var auditBefore = await h.Db(d => d.Audits.CountAsync());
        var r1 = await Save(mg, ItemsPath(E), v0, (null, "受付で配布物を受け取る"), (null, "注意事項に同意する"), (null, "楽器の持込を申告する"));
        Check(r1.Code == 200 && Texts(r1).SequenceEqual(["受付で配布物を受け取る", "注意事項に同意する", "楽器の持込を申告する"]) && Version(r1) != v0, "追加：並び順は配列順・内容版が変わる");
        var ids1 = Ids(r1); var v1 = Version(r1);
        Check(await h.Db(async d => await d.EventCheckinItems.CountAsync(x => x.EventId == E) == 3 && await d.EventCheckinItems.CountAsync(x => x.EventId == E2) == 0), "保存は対象イベントだけ");
        Check(await h.Db(async d => await d.Audits.CountAsync()) == auditBefore + 1 &&
              await h.Db(async d => await d.Audits.CountAsync(x => x.Action == "CheckinItemsUpdated" && x.EntityId == E && x.Detail != null && x.Detail.Contains("追加3") && !x.Detail.Contains("配布物"))) == 1, "監査は1件（件数だけ。項目の文言は書かない）");

        // ---- 変更なし・編集・並べ替え・削除 ----------------------------------------------------------------------------------
        var auditN = await h.Db(d => d.Audits.CountAsync());
        var same = await Save(mg, ItemsPath(E), v1, (ids1[0], "受付で配布物を受け取る"), (ids1[1], "注意事項に同意する"), (ids1[2], "楽器の持込を申告する"));
        Check(same.Code == 200 && Version(same) == v1 && await h.Db(d => d.Audits.CountAsync()) == auditN, "変更なしは版も監査も動かさない");
        var r2 = await Save(adm, ItemsPath(E), v1, (ids1[2], "楽器の持込を申告する"), (ids1[0], "受付で配布物を受け取る（変更）"), (null, "新しい項目"));
        Check(r2.Code == 200 && Texts(r2).SequenceEqual(["楽器の持込を申告する", "受付で配布物を受け取る（変更）", "新しい項目"]) && Ids(r2)[0] == ids1[2] && Ids(r2)[1] == ids1[0] &&
              await h.Db(async d => await d.EventCheckinItems.CountAsync(x => x.EventId == E) == 3), "全体管理者の並べ替え・編集・追加・削除（載せなかった項目は削除）");
        var v2 = Version(r2);
        var conflict = await Save(mg, ItemsPath(E), v1, (null, "古い版からの保存"));
        Check(conflict.Code == 409 && Code(conflict) == "itemVersion" && conflict.Json().GetProperty("currentVersion").GetString() == v2 && Texts(await mg.Get(ItemsPath(E))).Length == 3, "古い内容版は409（currentVersion付き）。何も書かない");

        // ---- 入力検査（固定語のcodeだけ）。入力値は返さない -----------------------------------------------------------------
        var before = await h.Db(async d => (await d.EventCheckinItems.CountAsync(), await d.Audits.CountAsync()));
        var bad = new (string Label, Resp R, string Code)[]
        {
            ("余分な項目", await mg.Post(ItemsPath(E), new { expectedVersion = v2, items = Items(), extra = 1 }), "body"),
            ("版の形式", await mg.Post(ItemsPath(E), new { expectedVersion = "x", items = Items() }), "expectedVersion"),
            ("空の文言", await Save(mg, ItemsPath(E), v2, (null, "  ")), "text"),
            ("201字の文言", await Save(mg, ItemsPath(E), v2, (null, new string('あ', 201))), "text"),
            ("制御文字", await Save(mg, ItemsPath(E), v2, (null, "a\nb")), "text"),
            ("31件", await Save(mg, ItemsPath(E), v2, Enumerable.Range(0, 31).Select(i => ((string?)null, "項目" + i)).ToArray()), "count"),
            ("重複したID", await Save(mg, ItemsPath(E), v2, (ids1[0], "a"), (ids1[0], "b")), "itemId"),
            ("不明なID", await Save(mg, ItemsPath(E), v2, ("unknown", "a")), "itemId"),
            ("itemsが配列でない", await mg.Post(ItemsPath(E), new { expectedVersion = v2, items = "x" }), "items"),
        };
        foreach (var x in bad) Check(x.R.Code == 400 && Code(x.R) == x.Code && !x.R.Body.Contains("あああ"), "400 " + x.Label + "（code:" + x.Code + "）");
        Check(before == await h.Db(async d => (await d.EventCheckinItems.CountAsync(), await d.Audits.CountAsync())), "入力エラーでは何も書かない");
        var otherEvent = await adm.Get(ItemsPath(E2));
        var crossId = await Save(adm, ItemsPath(E2), Version(otherEvent), (Ids(r2)[0], "他のイベントの項目は使えない"));
        Check(crossId.Code == 400 && Code(crossId) == "itemId" && await h.Db(async d => await d.EventCheckinItems.CountAsync(x => x.EventId == E2) == 0), "他のイベントの項目IDは400（取り違えない）");

        // ---- 新規イベントの既定値 --------------------------------------------------------------------------------------------
        var p0 = await adm.Get(PresetPath);
        Check(p0.Code == 200 && Ids(p0).Length == 0, "既定値の読取（全体管理者）：最初は0件");
        var p1 = await Save(adm, PresetPath, Version(p0), (null, "既定の確認事項1"), (null, "既定の確認事項2"));
        Check(p1.Code == 200 && Texts(p1).SequenceEqual(["既定の確認事項1", "既定の確認事項2"]) &&
              await h.Db(async d => await d.Audits.CountAsync(x => x.Action == "EventPresetUpdated" && x.EntityId == "event-preset:checkin" && x.Detail != null && !x.Detail.Contains("既定の確認"))) == 1, "既定値の保存（監査は件数だけ）");
        Check((await Save(adm, PresetPath, Version(p0), (null, "古い版"))).Code == 409, "既定値も古い内容版は409");
        var copied = await h.Db(async d =>
        {
            await d.SessionEvents.AddAsync(new SessionEvent { Id = "ci-new", Title = "複写先", Location = "", Icon = "🎵", Description = "", DescriptionFormat = "text", AnnouncementMessage = "", ScheduledDate = DefaultDate, PhaseKind = "Hidden", CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1 });
            await d.SaveChangesAsync();
            var n2 = await CheckinItemService.CopyPresetAsync(d, "ci-new", default);
            await d.SaveChangesAsync();
            return (n2, await d.EventCheckinItems.Where(x => x.EventId == "ci-new").OrderBy(x => x.SortOrder).Select(x => x.Text).ToListAsync());
        });
        Check(copied.n2 == 2 && copied.Item2.SequenceEqual(["既定の確認事項1", "既定の確認事項2"]), "既定値は新規イベントへ順序どおり複写される");
        var p2 = await Save(adm, PresetPath, Version(p1), (Ids(p1)[1], "既定の確認事項2"));
        Check(p2.Code == 200 && Ids(p2).Length == 1 && await h.Db(async d => await d.EventCheckinItems.CountAsync(x => x.EventId == "ci-new") == 2), "既定値の変更は作成済みのイベントへ及ばない");

        // ---- 参加者本人の確認（管理者の読取の後。未確認でも受付は止めない） ---------------------------------------------------
        var cur = await mg.Get(ItemsPath(E)); var hash = Version(cur);
        var c0 = await a.Get(ConfirmPath(E));
        Check(c0.Code == 200 && NoStore(c0) && !c0.Json().GetProperty("requested").GetBoolean() && !c0.Json().GetProperty("confirmed").GetBoolean() &&
              c0.Json().GetProperty("itemsHash").GetString() == hash && c0.Json().GetProperty("items").GetArrayLength() == 3, "読取の前：項目は見えるが requested=false・confirmed=false");
        var early = await a.Post(ConfirmPath(E), new { itemsHash = hash });
        Check(early.Code == 409 && Code(early) == "notRequested", "管理者の読取の前の確認は409（notRequested）");
        Check((await n.Get(ConfirmPath(E))).Code == 404 && (await n.Post(ConfirmPath(E), new { itemsHash = hash })).Code == 404 && (await mg.Get(ConfirmPath(E))).Code == 404, "非参加者（担当管理者でも参加していなければ）は404");
        var tok = TokenOf(await Issue(a, E, 0));
        var read = await ReadSeeds.Read(mg, E, ReadSeeds.Op(), tok);
        Check(read.Code == 200, "管理者が受付QRを読み取る");
        var c1 = await a.Get(ConfirmPath(E));
        Check(c1.Json().GetProperty("requested").GetBoolean() && !c1.Json().GetProperty("received").GetBoolean() && !c1.Json().GetProperty("confirmed").GetBoolean(), "読取の後：requested=true（受付はまだ）");
        Check((await a.Post(ConfirmPath(E), new { itemsHash = "0".PadLeft(64, '0') })).Code == 409 && Code(await a.Post(ConfirmPath(E), new { itemsHash = "0".PadLeft(64, '0') })) == "itemsChanged", "項目が変わっていれば409（itemsChanged）");
        Check((await a.Post(ConfirmPath(E), new { itemsHash = "x" })).Code == 400 && (await a.Post(ConfirmPath(E), new { itemsHash = hash, extra = 1 })).Code == 400, "確認の入力検査（400）");

        // 未確認のまま、管理者は受付を完了できる（確認の記録は受付を止めない）
        var listBefore = await mg.Get(ListPath(E));
        Check(listBefore.Code == 200 && listBefore.Json().GetProperty("confirmations").GetArrayLength() == 0 && listBefore.Json().GetProperty("items").GetArrayLength() == 3, "確認状況：未確認の間は空（項目は3件）");
        var done = await CompleteSeeds.Manual(mg, E, pa, 0);
        Check(done.Code == 200, "未確認でも受付は完了できる（確認の記録は受付を止めない）");
        var c2 = await a.Get(ConfirmPath(E));
        Check(c2.Json().GetProperty("received").GetBoolean() && !c2.Json().GetProperty("confirmed").GetBoolean(), "受付後も、確認は未了のまま表示される");

        var auditC = await h.Db(d => d.Audits.CountAsync(x => x.Action == "CheckinItemsConfirmed"));
        var ok = await a.Post(ConfirmPath(E), new { itemsHash = hash });
        Check(ok.Code == 200 && ok.Json().GetProperty("confirmed").GetBoolean() && ok.Json().GetProperty("confirmedAt").GetString()!.Length > 0, "本人の確認：200・confirmed=true");
        Check(await h.Db(async d => await d.EventCheckinConfirmations.CountAsync(x => x.EventId == E && x.UserId == pa.Id && x.ItemsHash == hash) == 1 &&
                                    await d.Audits.CountAsync(x => x.Action == "CheckinItemsConfirmed" && x.EntityId == E && x.ActorId == pa.Id) == auditC + 1), "確認は別の表へ1行・監査1件");
        var again = await a.Post(ConfirmPath(E), new { itemsHash = hash });
        Check(again.Code == 200 && await h.Db(async d => await d.EventCheckinConfirmations.CountAsync() == 1 && await d.Audits.CountAsync(x => x.Action == "CheckinItemsConfirmed") == auditC + 1), "確認済みの再送は何も書かない");
        var list = await mg.Get(ListPath(E));
        var rows = list.Json().GetProperty("confirmations").EnumerateArray().ToArray();
        Check(rows.Length == 1 && rows[0].GetProperty("userId").GetString() == pa.Id && rows[0].GetProperty("current").GetBoolean() && !list.Body.Contains("@") && !list.Body.Contains("合成 演奏者"), "管理者向けの確認状況：ユーザーIDと時刻だけ（名前・メールは含めない）");

        // 管理者が項目を変えると、再び未確認になる
        var cur2 = await mg.Get(ItemsPath(E));
        var changed = await Save(mg, ItemsPath(E), Version(cur2), (Ids(cur2)[0], "変更後の項目"));
        Check(changed.Code == 200, "管理者が項目を変更する");
        var c3 = await a.Get(ConfirmPath(E));
        Check(!c3.Json().GetProperty("confirmed").GetBoolean() && c3.Json().GetProperty("items").GetArrayLength() == 1, "項目が変わると確認は無効（再確認が必要）");
        Check(!(await mg.Get(ListPath(E))).Json().GetProperty("confirmations")[0].GetProperty("current").GetBoolean(), "管理者向けの確認状況も current=false");
        var reok = await a.Post(ConfirmPath(E), new { itemsHash = Version(changed) });
        Check(reok.Code == 200 && reok.Json().GetProperty("confirmed").GetBoolean() && await h.Db(d => d.EventCheckinConfirmations.CountAsync()) == 1, "再確認は同じ行を更新する");

        // 観覧者（読取の前は409）と、項目が0件のイベント
        Check((await s.Post(ConfirmPath(E), new { itemsHash = Version(changed) })).Code == 409 && Code(await s.Post(ConfirmPath(E), new { itemsHash = Version(changed) })) == "notRequested", "観覧者も参加者として扱う（読取の前は409）");
        await SeedEvent(h, "ci-empty"); await Spectate(h, "ci-empty", np);
        var (n2c, _) = await h.Login(np); await n2c.Csrf();
        Check((await n2c.Get(ConfirmPath("ci-empty"))).Json().GetProperty("items").GetArrayLength() == 0 && Code(await n2c.Post(ConfirmPath("ci-empty"), new { itemsHash = Version(await adm.Get(ItemsPath("ci-empty"))) })) == "noItems", "項目が0件のイベントは確認不要（noItems）");

        // 秘密値を持ち込まない
        Check(!h.Logs.Text.Contains(tok), "ログにトークンが出ない");
        Console.WriteLine($"チェックイン項目API: 成功（{watch.Elapsed.TotalSeconds:F1}秒）");
    }
}
