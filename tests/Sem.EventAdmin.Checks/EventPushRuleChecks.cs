#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 管理ルール（開催通知・準備通知）の保存API（WP25 PR⑥。サーバーのみ・UI未接続）の検査。
/// 実HTTP経路・合成DB・偽の時計。テーブル全体の指紋（RoleChecks.All）で、変更された表を厳密に特定する。
/// </summary>
static class EventPushRuleChecks
{
    const string E1 = "pr-e1", E2 = "pr-e2";
    static string Url(string e, string kind) => $"/api/ui/events/{e}/notifications/rules/{kind}";
    static Dictionary<string, object?> Body(bool enabled, long version) => new() { ["enabled"] = enabled, ["expectedVersion"] = version };
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";

    static async Task SeedEvent(Harness h, string id, params Seed[] admins) => await h.Db(async d =>
    {
        d.SessionEvents.Add(new SessionEvent
        {
            Id = id, Title = "合成イベント " + id, Location = "合成会場", Icon = "🎵", Description = "合成", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
            ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
            Phases = [new EventPhase { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }, new EventPhase { Id = id + ":view", EventId = id, Kind = "View", Name = "閲覧", MaxPicks = 0, IsActive = false, SortOrder = 1 }],
            Admins = admins.Select(a => new EventAdmin { EventId = id, UserId = a.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }).ToList()
        });
        await d.SaveChangesAsync();
    });

    static Task<EventPushRule?> Rule(Harness h, string e, string kind) => h.Db(d => d.Set<EventPushRule>().AsNoTracking().SingleOrDefaultAsync(r => r.EventId == e && r.Kind == kind));
    static Task<List<Audit>> Evr(Harness h) => h.Db(d => d.Audits.AsNoTracking().Where(a => a.Id.StartsWith("evr:")).ToListAsync());

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunLeadAsync();
        await RunRollbackAsync();
        await RunLimitsAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.PushRuleSaveUserPermitLimit = 100000; });
        var admin = await RoleChecks.Admin(h, "pr-admin"); var manager = await h.SeedUser("pr-manager"); var manager2 = await h.SeedUser("pr-manager2"); var general = await h.SeedUser("pr-general");
        await SeedEvent(h, E1, manager); await SeedEvent(h, E2, manager2);
        var anon = h.NewClient(); var (ca, _) = await h.Login(admin); var (cm, _) = await h.Login(manager); var (cm2, _) = await h.Login(manager2); var (cg, _) = await h.Login(general);
        var Opening = "OpeningReminder"; var Preparation = "SongPreparation";

        // ---- 認可：未認証401・一般／他イベントの担当／不明イベント／未知のkindは同じ404（本文・ヘッダーも同一）・失効／停止／未確認／Stamp変更は401・権限剥奪は404 ----------
        var ok = Body(true, 0);
        Check((await anon.Post(Url(E1, "opening"), ok)).Code == 401, "未認証は401");
        var g = await cg.Post(Url(E1, "opening"), ok); var m2 = await cm2.Post(Url(E1, "opening"), ok); var unknown = await cm.Post(Url("no-such-event", "opening"), ok); var badKind = await cm.Post(Url(E1, "unknown"), ok);
        var longId = await cm.Post(Url(new string('x', 129), "opening"), ok);
        Check(g.Code == 404 && m2.Code == 404 && unknown.Code == 404 && badKind.Code == 404 && longId.Code == 404 && new[] { m2, unknown, badKind, longId }.All(x => x.Body == g.Body && x.Headers == g.Headers) && g.Headers.Contains("no-store"),
            "一般・他イベントの担当管理者・不明イベント・未知のkind・長すぎるIDは同じ404（本文・ヘッダー同一・no-store）");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient(); await limited.Get($"/test/limited-cookie/{scheme}/{admin.Id}"); limited.ResetCsrf();
            Check((await limited.Post(Url(E1, "opening"), ok)).Code == 403, $"限定Cookie（{scheme}）は管理者でも403");
        }
        var revokedSeed = await h.SeedUser("pr-rv"); await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = revokedSeed.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var (revoked, session) = await h.Login(revokedSeed);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(session), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await revoked.Post(Url(E1, "opening"), ok)).Code == 401, "失効後は401");
        foreach (var (tag, change) in new (string, Action<ApplicationUser>)[] { ("stamp", u => u.SecurityStamp = "changed"), ("disabled", u => u.Enabled = false), ("unconfirmed", u => u.EmailConfirmed = false) })
        {
            var seed = await h.SeedUser("pr-" + tag); await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = seed.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
            var (client, _) = await h.Login(seed);
            await h.Db(async d => { change(await d.Users.SingleAsync(x => x.Id == seed.Id)); await d.SaveChangesAsync(); });
            Check((await client.Post(Url(E1, "opening"), ok)).Code == 401, $"{tag}は401");
        }
        var demoted = await RoleChecks.Admin(h, "pr-demoted"); var (dc, _) = await h.Login(demoted);
        await h.Db(async d => { (await d.Users.SingleAsync(x => x.Id == demoted.Id)).IsAdmin = false; await d.SaveChangesAsync(); });
        Check((await dc.Post(Url(E1, "opening"), ok)).Code == 404, "権限を外された全体管理者は次の要求から404（claimを信用せずDBで確認）");
        var removed = await h.SeedUser("pr-removed"); await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = E1, UserId = removed.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        var (rc, _) = await h.Login(removed);
        Check((await rc.Post(Url(E1, "opening"), Body(false, 0))).Code == 200, "担当管理者は通る");
        await h.Db(async d => { d.EventAdmins.Remove(await d.EventAdmins.SingleAsync(x => x.UserId == removed.Id)); await d.SaveChangesAsync(); });
        Check((await rc.Post(Url(E1, "opening"), Body(false, 0))).Code == 404, "担当を外された管理者は次の要求から404");
        var snapshot = await RoleChecks.All(h);
        Check((await cg.Post(Url(E1, "opening"), ok)).Code == 404 && (await anon.Post(Url(E1, "opening"), ok)).Code == 401 && (await cm2.Post(Url(E1, "preparation"), ok)).Code == 404 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では何も書かない");
        Check((await cg.Post(Url(E1, "opening"), new Dictionary<string, object?> { ["x"] = 1 })).Code == 404 && (await anon.Send(HttpMethod.Post, Url(E1, "opening"), "{")).Code is 400 or 401, "権限なしは入力検査（400）より先に404");

        // ---- 入力：過不足・型違い・重複・負数・小数・巨大値は400で何も書かない ---------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        foreach (var bad in new[] { "{}", "{\"enabled\":true}", "{\"expectedVersion\":0}", "{\"enabled\":true,\"expectedVersion\":0,\"x\":1}", "{\"enabled\":\"true\",\"expectedVersion\":0}", "{\"enabled\":1,\"expectedVersion\":0}",
                     "{\"enabled\":true,\"expectedVersion\":\"0\"}", "{\"enabled\":true,\"expectedVersion\":-1}", "{\"enabled\":true,\"expectedVersion\":0.5}", "{\"enabled\":true,\"expectedVersion\":1e3}", "{\"enabled\":true,\"expectedVersion\":99999999999999999999}",
                     "{\"enabled\":true,\"expectedVersion\":null}", "{\"enabled\":true,\"enabled\":false}", "{\"enabled\":true,\"expectedVersion\":0,\"expectedVersion\":0}", "[]", "null", "\"a\"", "{" })
            Check((await cm.Send(HttpMethod.Post, Url(E1, "opening"), bad)).Code == 400, "不正な本文は400：" + bad);
        Check((await cm.Send(HttpMethod.Post, Url(E1, "opening") + "?x=1", JsonSerializer.Serialize(ok))).Code == 400, "クエリ文字列は400");
        Check((await cm.Send(HttpMethod.Post, Url(E1, "opening"), JsonSerializer.Serialize(ok), csrfHeader: false)).Code == 400 && (await cm.Send(HttpMethod.Post, Url(E1, "opening"), JsonSerializer.Serialize(ok), origin: "https://evil.invalid")).Code == 403 &&
              (await cm.Send(HttpMethod.Post, Url(E1, "opening"), JsonSerializer.Serialize(ok), contentType: "text/plain")).Code == 415 && (await cm.Send(HttpMethod.Post, Url(E1, "opening"), new string('x', EventPushRuleEndpoints.BodyLimit + 1))).Code == 413, "CSRF・Origin・Content-Type・本文上限（1KiB）の境界");
        Check((await cm.Send(HttpMethod.Get, Url(E1, "opening"), sendOrigin: false, csrfHeader: false)).Code == 405 && (await cm.Send(HttpMethod.Put, Url(E1, "opening"), JsonSerializer.Serialize(ok))).Code == 405, "POST以外は405");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "不正な入力・境界で拒否された要求は何も書かない");

        // ---- 読取：既存の通知設定の読取が rules[].version を返す（行なし＝未設定・OFF・版0） -----------------------------------------------------
        // 読取APIは「見える」イベントだけ。Hiddenは担当・全体管理者に見える。
        var read0 = await cm.Get($"/api/ui/events/{E1}/notifications");
        Check(read0.Code == 200, "（前提）通知設定の読取が200。実際：" + read0.Code + " " + read0.Body);
        var rules0 = read0.Json().GetProperty("selected").GetProperty("rules");
        Check(read0.Code == 200 && rules0.GetArrayLength() == 2 && rules0.EnumerateArray().All(r => r.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["configured", "enabled", "kind", "leadMinutes", "version"]) && !r.GetProperty("configured").GetBoolean() && !r.GetProperty("enabled").GetBoolean() && r.GetProperty("version").GetInt64() == 0),
            "新規ルールはOFF・未設定・版0（行なし）。実際：" + read0.Body);

        // ---- 初回OFF：行は作らない（版0のまま・何も書かない） ----------------------------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var off0 = await cm.Post(Url(E1, "opening"), Body(false, 0));
        Check(off0.Code == 200 && off0.Headers.Contains("no-store") && off0.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["enabled", "version"]) && !off0.Json().GetProperty("enabled").GetBoolean() && off0.Json().GetProperty("version").GetInt64() == 0 &&
              RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "" && await Rule(h, E1, Opening) is null, "行なし＋OFF＋期待版0は何も書かない（版0・行を作らない）");
        Check((await cm.Post(Url(E1, "opening"), Body(false, 5))).Code == 409 && (await cm.Post(Url(E1, "opening"), Body(true, 1))).Code == 409 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "行なしで期待版が0以外は409（何も書かない）");

        // ---- 初回ON：INSERT（版1・Armed設定）。変わる表は EventPushRules と Audits だけ -----------------------------------------------------------------
        h.Clock.Advance(TimeSpan.FromSeconds(5)); var t1 = h.Clock.Now.ToUnixTimeSeconds();
        snapshot = await RoleChecks.All(h);
        var on1 = await cm.Post(Url(E1, "opening"), Body(true, 0));
        var r1 = await Rule(h, E1, Opening);
        Check(on1.Code == 200 && on1.Json().GetProperty("enabled").GetBoolean() && on1.Json().GetProperty("version").GetInt64() == 1, "初回ONは200（版1）。実際：" + on1.Body);
        Check(r1 is { Enabled: true, Version: 1, ArmedAt: var a1, ArmedProgressVersion: 0, ChangedAt: var c1 } && a1 == t1 && c1 == t1, "ONでArmed（現在時刻・進行版0＝進行の行なし）を設定する");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits,EventPushRules", "初回ONで変わる表は EventPushRules と Audits だけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        var audits = await Evr(h);
        Check(audits.All(a => AuditState.Parse(a.AfterState)?.Any(k => k.Key == "有効" && k.Value == "はい") == true), "プッシュ通知ルールの監査に操作後の状態データが残る");
        Check(audits.Count == 1 && audits[0].Action == "EventPushRuleEnabled" && audits[0].EntityId == E1 && audits[0].ActorId == manager.Id && audits[0].At == t1 && audits[0].Id.StartsWith("evr:") && audits[0].Id.Length == 36, "監査は種別（有効化）・イベントID・操作者・時刻だけ（Id＝evr: + 32桁）");
        Check((await Rule(h, E1, Preparation)) is null && (await Rule(h, E2, Opening)) is null && (await Rule(h, E2, Preparation)) is null, "他kind・他イベントへ波及しない");
        var read1 = (await cm.Get($"/api/ui/events/{E1}/notifications")).Json().GetProperty("selected").GetProperty("rules");
        Check(read1[0].GetProperty("kind").GetString() == Opening && read1[0].GetProperty("configured").GetBoolean() && read1[0].GetProperty("enabled").GetBoolean() && read1[0].GetProperty("version").GetInt64() == 1 && !read1[1].GetProperty("configured").GetBoolean() && read1[1].GetProperty("version").GetInt64() == 0, "読取は保存済みの有効・版1／他kindは未設定");

        // ---- 冪等：同一内容の再送は二重に更新しない（版・監査・ChangedAt・Armedが不変） -----------------------------------------------------------------------
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        snapshot = await RoleChecks.All(h);
        var replay = await cm.Post(Url(E1, "opening"), Body(true, 0));
        Check(replay.Code == 200 && replay.Json().GetProperty("version").GetInt64() == 1 && replay.Json().GetProperty("enabled").GetBoolean() && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ内容（期待版0・ON）の再送は200で何も書かない");
        var same = await cm.Post(Url(E1, "opening"), Body(true, 1));
        Check(same.Code == 200 && same.Json().GetProperty("version").GetInt64() == 1 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "現在版で同値（ON→ON）は200で何も書かない（Armedを更新しない）");
        // 別の操作者の同じ再送は成功扱いにしない（他人の操作を自分のものとして扱わない）。
        var otherReplay = await ca.Post(Url(E1, "opening"), Body(true, 0));
        Check(otherReplay.Code == 409 && Code(otherReplay) == "version" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "別の操作者による期待版0の再送は409（何も書かない）");

        // ---- OFF：条件付きUPDATE（版2・Armed解除）。変わる表は EventPushRules と Audits だけ ---------------------------------------------------------------
        h.Clock.Advance(TimeSpan.FromSeconds(10)); var t2 = h.Clock.Now.ToUnixTimeSeconds();
        snapshot = await RoleChecks.All(h);
        var off1 = await cm.Post(Url(E1, "opening"), Body(false, 1));
        var r2 = await Rule(h, E1, Opening);
        Check(off1.Code == 200 && !off1.Json().GetProperty("enabled").GetBoolean() && off1.Json().GetProperty("version").GetInt64() == 2, "OFFは200（版2）。実際：" + off1.Body);
        Check(r2 is { Enabled: false, Version: 2, ArmedAt: null, ArmedProgressVersion: null } && r2.ChangedAt == t2, "OFFでArmed 2列をnullに戻し、ChangedAtを更新する");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits,EventPushRules", "OFFで変わる表は EventPushRules と Audits だけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        audits = await Evr(h);
        Check(audits.Count == 2 && audits.Count(a => a.Action == "EventPushRuleDisabled" && a.EntityId == E1 && a.ActorId == manager.Id) == 1 && audits.Select(a => a.Id).Distinct().Count() == 2, "OFFの監査（無効化）が1件増える");
        snapshot = await RoleChecks.All(h);
        var replayOff = await cm.Post(Url(E1, "opening"), Body(false, 1));
        Check(replayOff.Code == 200 && replayOff.Json().GetProperty("version").GetInt64() == 2 && !replayOff.Json().GetProperty("enabled").GetBoolean() && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "OFFの再送（期待版1）も200で何も書かない");
        Check((await cm.Post(Url(E1, "opening"), Body(true, 1))).Code == 409 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "版1のままON（古い期待版・値違い）は409で何も書かない");

        // ---- version競合：古い版・先の版は409（何も書かない・入力を返さない） ---------------------------------------------------------------------------------
        var stale = await cm.Post(Url(E1, "opening"), Body(true, 0)); var future = await cm.Post(Url(E1, "opening"), Body(true, 7));
        Check(stale.Code == 409 && future.Code == 409 && Code(stale) == "version" && Code(future) == "version" && stale.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["code", "error"]) && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "古い版・未来の版は409（固定文・code=version・何も書かない）");

        // ---- 再ON：現在版で条件付きUPDATE（版3・Armedを現在時刻・進行版へ）。進行の行があればその RowVersion を記録 ---------------------------------------------------------
        await h.Db(async d => { d.EventProgressStates.Add(new EventProgressState { EventId = E1, RowVersion = 7, SourceVersion = 1, PlanJson = "{}", CreatedAt = "2026-10-25T00:00:00.000Z" }); await d.SaveChangesAsync(); });
        h.Clock.Advance(TimeSpan.FromSeconds(60)); var t3 = h.Clock.Now.ToUnixTimeSeconds();
        var on3 = await cm.Post(Url(E1, "opening"), Body(true, 2));
        var r3 = await Rule(h, E1, Opening);
        Check(on3.Code == 200 && on3.Json().GetProperty("version").GetInt64() == 3 && r3 is { Enabled: true, Version: 3, ArmedProgressVersion: 7 } && r3.ArmedAt == t3 && r3.ArmedAt > t1, "再ONは版3・ArmedAtは再ON時刻（有効化前の予定を遡及しない）・ArmedProgressVersionは進行のRowVersion");
        Check((await Evr(h)).Count == 3, "監査は遷移ごとに1件（計3件）");

        // ---- 他kind・他イベントは独立（preparationはopeningと別の版・別の行） -----------------------------------------------------------------------------
        var prep = await cm.Post(Url(E1, "preparation"), Body(true, 0));
        var rp = await Rule(h, E1, Preparation); var ro = await Rule(h, E1, Opening);
        Check(prep.Code == 200 && rp is { Enabled: true, Version: 1 } && ro is { Enabled: true, Version: 3 }, "preparationは別の行（版1）・openingは不変（版3）");
        var e2On = await ca.Post(Url(E2, "opening"), Body(true, 0));
        Check(e2On.Code == 200 && (await Rule(h, E2, Opening)) is { Version: 1 } && (await Rule(h, E2, Preparation)) is null && (await Rule(h, E1, Opening)) is { Version: 3 }, "全体管理者は担当外でも設定でき、他イベント・他kindへ波及しない");
        Check((await cm.Post(Url(E2, "opening"), Body(false, 1))).Code == 404 && (await Rule(h, E2, Opening)) is { Enabled: true, Version: 1 }, "担当外のイベントのルールは変更できない（404・不変）");
        var readAll = (await cm.Get($"/api/ui/events/{E1}/notifications")).Json().GetProperty("selected").GetProperty("rules");
        Check(readAll[0].GetProperty("version").GetInt64() == 3 && readAll[1].GetProperty("kind").GetString() == Preparation && readAll[1].GetProperty("version").GetInt64() == 1 && readAll[1].GetProperty("enabled").GetBoolean(), "読取のversionが保存と一致する");

        // ---- 並列：同じ（行なし）状態へ同時にON → 1件だけ作成・他は冪等または409。同じ行へ別内容を同時に → 版が+1ずつ ------------------------------------------------------
        var sameParallel = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => cm2.Post(Url(E2, "preparation"), Body(true, 0))));
        Check(sameParallel.All(r => r.Code == 200 && r.Json().GetProperty("version").GetInt64() == 1) && (await Rule(h, E2, Preparation)) is { Version: 1, Enabled: true } && (await Evr(h)).Count(a => a.EntityId == E2 && a.Action == "EventPushRuleEnabled") == 2, "同一内容の並列（同じ操作者）は全件200・版1・監査は増えない（E2のOFF→ON 2件のみ）。実際：" + string.Join(",", sameParallel.Select(r => r.Code)));
        var mixed = await Task.WhenAll(new[] { cm2, ca }.SelectMany(c => Enumerable.Range(0, 4).Select(_ => c.Post(Url(E2, "preparation"), Body(false, 1)))));
        var finalRule = await Rule(h, E2, Preparation);
        Check(mixed.Count(r => r.Code == 200) >= 1 && mixed.All(r => r.Code is 200 or 409) && finalRule is { Enabled: false, Version: 2, ArmedAt: null }, "別の操作者の同時OFFは1回だけ更新（版は+1だけ）で、残りは冪等200または409。実際：" + string.Join(",", mixed.Select(r => r.Code)));
        Check((await Evr(h)).Count(a => a.EntityId == E2 && a.Action == "EventPushRuleDisabled") == 1, "同時OFFの監査は1件");

        // ---- Tx内の権限再確認：エンドポイントを通さずサービスを直接呼んでも、権限を失った操作者は何も書けない ---------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        using (var scope = h.App.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<EventPushRuleService>();
            string Stamp(string id) => h.Db(d => d.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.SecurityStamp!).SingleAsync()).GetAwaiter().GetResult();
            var gen = await service.SaveAsync(new AccountPasskeySession(general.Id, "pr-s", Stamp(general.Id)), E1, Preparation, false, 1, CancellationToken.None);
            var wrongEvent = await service.SaveAsync(new AccountPasskeySession(manager2.Id, "pr-s", Stamp(manager2.Id)), E1, Preparation, false, 1, CancellationToken.None);
            var staleStamp = await service.SaveAsync(new AccountPasskeySession(manager.Id, "pr-s", "stale-stamp"), E1, Preparation, false, 1, CancellationToken.None);
            var noEvent = await service.SaveAsync(new AccountPasskeySession(manager.Id, "pr-s", Stamp(manager.Id)), "no-such-event", Preparation, false, 0, CancellationToken.None);
            Check(gen.Status == EventPushRuleStatus.NotFound && wrongEvent.Status == EventPushRuleStatus.NotFound && staleStamp.Status == EventPushRuleStatus.Unauthorized && noEvent.Status == EventPushRuleStatus.NotFound, "サービス直接：一般・他イベントの担当・不明イベントはNotFound、古いStampはUnauthorized");
            Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "サービス直接の拒否では何も書かない");
        }
        Check(EventPushRuleService.KindOf("opening") == Opening && EventPushRuleService.KindOf("preparation") == Preparation && EventPushRuleService.KindOf("OpeningReminder") is null && EventPushRuleService.KindOf("Opening") is null && EventPushRuleService.KindOf("") is null, "経路名は opening／preparation だけ（内部の種別名は受けない）");

        // ---- 監査の内容：余分な情報（メール・入力値・版・kind）を出さず、イベント監査ログには種別名だけが出る ---------------------------------------------------------------
        var allAudits = await Evr(h);
        Check(allAudits.All(a => a.Action is "EventPushRuleEnabled" or "EventPushRuleDisabled" && (a.EntityId == E1 || a.EntityId == E2) && !a.Id.Contains("pr-") && !a.EntityId.Contains("@")), "監査は種別とイベントIDだけ（Idは不透明なハッシュ）");
        var auditView = await cm.Get($"/api/ui/events/{E1}/audit");
        Check(auditView.Code == 200 && auditView.Body.Contains("管理ルールの通知を有効化") && auditView.Body.Contains("管理ルールの通知を無効化") && !auditView.Body.Contains("その他の操作") && !auditView.Body.Contains("@"), "イベント監査ログに日本語の種別名が出る（その他の操作にならない）");
        Check(!h.Logs.Text.Contains("expectedVersion") && !h.Logs.Text.Contains("synthetic-failure"), "ログへ要求本文・例外本文を出さない（EFの内部ログのクエリ式は対象外）");
        Check(!(on1.Body + off1.Body + stale.Body + g.Body).Contains(E1), "応答へイベントID・入力を返さない");
    }

    static Dictionary<string, object?> LeadBody(bool enabled, long version, object? lead) => new() { ["enabled"] = enabled, ["expectedVersion"] = version, ["leadMinutes"] = lead };

    // 通知の何分前（QNT8）：leadMinutes は任意。範囲外・型違いは400、行なしOFFでは保存せず、ONの行でだけ版つきで変える。有効化の時刻は変えない。
    static async Task RunLeadAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.PushRuleSaveUserPermitLimit = 100000; });
        var manager = await h.SeedUser("prl-manager"); await SeedEvent(h, E1, manager); var (c, _) = await h.Login(manager);
        var Opening = "OpeningReminder";
        var snapshot = await RoleChecks.All(h);
        foreach (var bad in new object?[] { 0, 1441, -5, 1.5, "30", true })
            Check((await c.Post(Url(E1, "opening"), LeadBody(true, 0, bad))).Code == 400, "leadMinutes が範囲外・型違い（" + (bad?.ToString() ?? "null") + "）は400");
        Check((await c.Post(Url(E1, "opening"), new Dictionary<string, object?> { ["enabled"] = true, ["expectedVersion"] = 0, ["leadMinutes"] = 30, ["extra"] = 1 })).Code == 400 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "余分な項目は400で何も書かない");
        var offLead = await c.Post(Url(E1, "opening"), LeadBody(false, 0, 30));
        Check(offLead.Code == 200 && await Rule(h, E1, Opening) is null && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "行なし＋OFFは何分前を送っても行を作らない");
        h.Clock.Advance(TimeSpan.FromSeconds(5)); var t1 = h.Clock.Now.ToUnixTimeSeconds();
        var on = await c.Post(Url(E1, "opening"), LeadBody(true, 0, 45));
        var r1 = await Rule(h, E1, Opening);
        Check(on.Code == 200 && on.Json().GetProperty("leadMinutes").GetInt32() == 45 && on.Json().GetProperty("version").GetInt64() == 1 && r1 is { LeadMinutes: 45, Version: 1, ArmedAt: var a1 } && a1 == t1, "ONと同時に何分前（45）を保存し、応答にも返す。実際：" + on.Body);
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        snapshot = await RoleChecks.All(h);
        var same = await c.Post(Url(E1, "opening"), LeadBody(true, 1, 45));
        Check(same.Code == 200 && same.Json().GetProperty("version").GetInt64() == 1 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ何分前の再送は何も書かない");
        var change = await c.Post(Url(E1, "opening"), LeadBody(true, 1, 90));
        var r2 = await Rule(h, E1, Opening);
        Check(change.Code == 200 && change.Json().GetProperty("version").GetInt64() == 2 && r2 is { LeadMinutes: 90, Version: 2, Enabled: true, ArmedAt: var a2, ArmedProgressVersion: 0 } && a2 == t1, "何分前だけの変更は版を進めるが、有効化の時刻（ArmedAt）・進行の版は変えない");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits,EventPushRules" && (await Evr(h)).Count(a => a.Action == EventPushRuleService.LeadChangedAction) == 1, "変わる表は EventPushRules と Audits だけ。監査は「何分前の変更」1件");
        var stale = await c.Post(Url(E1, "opening"), LeadBody(true, 1, 10));
        Check(stale.Code == 409 && (await Rule(h, E1, Opening))!.LeadMinutes == 90, "古い期待版の変更は409で何も変えない");
        var legacy = await c.Post(Url(E1, "opening"), Body(true, 2));
        Check(legacy.Code == 200 && legacy.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["enabled", "version"]) && (await Rule(h, E1, Opening))!.LeadMinutes == 90, "何分前を送らない従来の要求は、応答の形も保存済みの何分前も変えない");
        var off = await c.Post(Url(E1, "opening"), Body(false, 2));
        var r3 = await Rule(h, E1, Opening);
        Check(off.Code == 200 && r3 is { Enabled: false, ArmedAt: null, LeadMinutes: 90, Version: 3 }, "OFFにしても何分前は残る（ONへ戻したとき同じ値で再開）");
        // 何分前を空にして既定へ戻す（leadMinutes:null）。版を進め、同じ要求の再送は何も書かない。
        var reset = await c.Post(Url(E1, "opening"), LeadBody(false, 3, null));
        var r4 = await Rule(h, E1, Opening);
        Check(reset.Code == 200 && reset.Json().GetProperty("leadMinutes").ValueKind == System.Text.Json.JsonValueKind.Null && reset.Json().GetProperty("version").GetInt64() == 4 && r4 is { Enabled: false, LeadMinutes: null, Version: 4 }, "leadMinutes:null で何分前を既定（NULL）へ戻し、版を進める。実際：" + reset.Body);
        snapshot = await RoleChecks.All(h);
        var resetAgain = await c.Post(Url(E1, "opening"), LeadBody(false, 3, null));
        Check(resetAgain.Code == 200 && resetAgain.Json().GetProperty("version").GetInt64() == 4 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "既定へ戻す要求の再送は何も書かない");
    }

    // Tx失敗：監査・ルールのINSERT／UPDATEが失敗すると、500で全テーブル不変（巻き戻し）。同じ入力で送り直せる。
    static async Task RunRollbackAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.PushRuleSaveUserPermitLimit = 100000; });
        var manager = await h.SeedUser("prr-manager"); await SeedEvent(h, E1, manager); var (c, _) = await h.Login(manager);
        async Task Trigger(string table, string name, string when) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE {when} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));
        foreach (var (table, name) in new[] { ("Audits", "r_fail_audit"), ("EventPushRules", "r_fail_rule") })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, name, "INSERT");
            var failed = await c.Post(Url(E1, "opening"), Body(true, 0));
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "" && !failed.Body.Contains("synthetic-failure") && failed.Json().GetProperty("error").GetString() == "保存できませんでした。時間をおいて再度お試しください。", $"{table}のINSERTが失敗すると500で全テーブル不変・固定文言。実際：{failed.Code}");
            await Drop(name);
        }
        var on = await c.Post(Url(E1, "opening"), Body(true, 0));
        Check(on.Code == 200 && on.Json().GetProperty("version").GetInt64() == 1, "失敗は記録を残さず、同じ内容で送り直せる");
        // UPDATE後に監査のINSERTが失敗 → ルールの更新も巻き戻る（監査は後に書く）。
        var beforeOff = await RoleChecks.All(h);
        await Trigger("Audits", "r_fail_audit2", "INSERT");
        var failedOff = await c.Post(Url(E1, "opening"), Body(false, 1));
        Check(failedOff.Code == 500 && RoleChecks.Changed(beforeOff, await RoleChecks.All(h)) == "" && (await Rule(h, E1, "OpeningReminder")) is { Enabled: true, Version: 1, ArmedAt: not null }, "UPDATEの後で監査が失敗しても、ルールの更新ごと巻き戻る（版1・ON・Armed維持）");
        await Drop("r_fail_audit2");
        await Trigger("EventPushRules", "r_fail_upd", "UPDATE");
        var failedUpd = await c.Post(Url(E1, "opening"), Body(false, 1));
        Check(failedUpd.Code == 500 && RoleChecks.Changed(beforeOff, await RoleChecks.All(h)) == "", "UPDATEが失敗すると500で全テーブル不変");
        await Drop("r_fail_upd");
        var off = await c.Post(Url(E1, "opening"), Body(false, 1));
        Check(off.Code == 200 && off.Json().GetProperty("version").GetInt64() == 2, "失敗後も同じ内容で送り直せる");
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => { o.PushRuleSaveUserPermitLimit = 4; }))
        {
            var a = await RoleChecks.Admin(limited, "prl-a"); var b = await RoleChecks.Admin(limited, "prl-b"); await SeedEvent(limited, E1);
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var codes = new List<int>();
            for (var i = 0; i < 6; i++) codes.Add((await c.Post(Url(E1, "opening"), Body(i % 2 == 0, i))).Code);
            Check(codes.Take(4).All(x => x == 200) && codes.Skip(4).All(x => x == 429), "ユーザー別の流量制限（4回/分の設定で5回目から429）。実際：" + string.Join(",", codes));
            Check((await c2.Post(Url(E1, "preparation"), Body(true, 0))).Code == 200, "別の利用者の枠は独立");
            var throttled = await c.Post(Url(E1, "opening"), Body(true, 0));
            Check(throttled.Code == 429 && !throttled.Body.Contains(E1), "429の応答は入力を返さない");
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Post(Url(E1, "opening"), Body(true, 4))).Code == 200, "窓が過ぎれば再び通る");
            Check(new EventAdminOptions().PushRuleSaveUserPermitLimit == 30 && new EventAdminOptions().Window == TimeSpan.FromMinutes(1), "既定は30回/分");
        }
        await using (var limited = await Harness.StartAsync(o => { o.IpPermitLimit = 3; o.PushRuleSaveUserPermitLimit = 100000; }))
        {
            var a = await RoleChecks.Admin(limited, "prl-ip"); await SeedEvent(limited, E1); var (c, _) = await limited.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Url(E1, "opening"), Body(false, 0))).Code);
            Check(codes[0] == 200 && codes.Count(x => x == 429) >= 1, "IP別の流量制限（既存の sem-event-admin）。実際：" + string.Join(",", codes));
        }
    }
}
