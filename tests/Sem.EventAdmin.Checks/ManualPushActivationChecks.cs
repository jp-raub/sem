#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// 任意通知のPush全体スイッチAPI（GET／POST /api/ui/admin/manual-push。WP25 PR⑩。サーバーのみ・UI未接続）の検査。
/// 実HTTP経路・合成DB・偽の時計。テーブル全体の指紋（RoleChecks.All）で、変更された表を特定する。実Push・実鍵には触れない。
/// </summary>
static class ManualPushActivationChecks
{
    const string Route = "/api/ui/admin/manual-push", Create = "/api/ui/events", CreationEditor = "/api/ui/event-creation/editor";
    const string Sentinel = "SENTINEL-MANUAL-PUSH-ACTIVATION-5d3a";
    const string Activations = "ManualNotificationPushActivations", Operations = "ManualNotificationPushActivationOperations";

    sealed class SentinelSender : IPushSender
    {
        public Task<PushSendResult> SendAsync(PushTarget target, CancellationToken cancellationToken) => Task.FromResult(new PushSendResult(PushSendOutcome.NotConfigured));
        public override string ToString() => Sentinel;
    }

    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static Dictionary<string, object?> Req(long expected, bool enabled, string? op = null) =>
        new() { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["expectedEpoch"] = expected, ["enabled"] = enabled };
    static string Raw(string op, string expected, string enabled) => "{\"operationId\":\"" + op + "\",\"expectedEpoch\":" + expected + ",\"enabled\":" + enabled + "}";
    static string Tables(params string[] names) => string.Join(",", names.OrderBy(x => x));
    static string View(Resp r) => $"{r.Json().GetProperty("enabled").GetBoolean()}:{r.Json().GetProperty("epoch").GetInt64()}";

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunSenderAsync();
        await RunRollbackAsync();
        await RunLimitsAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "mp-admin"); var admin2 = await RoleChecks.Admin(h, "mp-admin2");
        var general = await h.SeedUser("mp-general"); var manager = await h.SeedUser("mp-manager");
        var anon = h.NewClient();
        var (ca, _) = await h.Login(admin); var (cb, _) = await h.Login(admin2); var (cg, _) = await h.Login(general); var (cm, _) = await h.Login(manager);

        // 担当管理者（イベントの担当であっても全体管理者ではない）を用意する。
        var presets = (await ca.Get(CreationEditor)).Json();
        var created = await ca.Post(Create, new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "Push全体スイッチ検査イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        Check(created.Code == 200, "（前提）イベントの作成");
        var eventId = created.Json().GetProperty("id").GetString()!;
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = eventId, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });

        // ---- 認可：未認証401・限定Cookie403・失効/停止/Stamp変更401・一般/担当管理者/降格後は404。拒否では何も書かない ------------------
        var snapshot = await RoleChecks.All(h);
        Check((await anon.Get(Route)).Code == 401 && (await anon.Post(Route, Req(0, true))).Code == 401, "未認証は読取・変更とも401");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{admin.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            limited.ResetCsrf();
            Check((await limited.Get(Route)).Code == 403 && (await limited.Post(Route, Req(0, true))).Code == 403, $"限定Cookie（{scheme}）は読取・変更とも403");
        }
        var revokedSeed = await RoleChecks.Admin(h, "mp-revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await revoked.Get(Route)).Code == 401 && (await revoked.Post(Route, Req(0, true))).Code == 401, "失効後は401");
        var stamped = await RoleChecks.Admin(h, "mp-stamp"); var (stampedClient, _) = await h.Login(stamped);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamped.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        Check((await stampedClient.Get(Route)).Code == 401 && (await stampedClient.Post(Route, Req(0, true))).Code == 401, "SecurityStamp変更後は401");
        var disabled = await RoleChecks.Admin(h, "mp-disabled"); var (disabledClient, _) = await h.Login(disabled);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == disabled.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await disabledClient.Get(Route)).Code == 401 && (await disabledClient.Post(Route, Req(0, true))).Code == 401, "停止中の利用者は401");
        var demoted = await RoleChecks.Admin(h, "mp-demoted"); var (demotedClient, _) = await h.Login(demoted);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        snapshot = await RoleChecks.All(h);
        var notFound = new List<Resp>();
        foreach (var (who, c) in new[] { ("一般", cg), ("担当管理者", cm), ("降格後", demotedClient) })
        {
            var g = await c.Get(Route); var p = await c.Post(Route, Req(0, true));
            var bad = await c.Post(Route, new { bad = 1 }); var empty = await c.Send(HttpMethod.Post, Route, "{}");
            Check(g.Code == 404 && p.Code == 404 && bad.Code == 404 && empty.Code == 404, $"{who}は読取・変更とも404（入力検査の結果（400）を返さない）。実際：{g.Code},{p.Code},{bad.Code},{empty.Code}");
            notFound.AddRange([g, p, bad, empty]);
        }
        Check(notFound.All(x => x.Body == notFound[0].Body) && !notFound.Any(x => x.Body.Contains("enabled") || x.Body.Contains("epoch") || x.Body.Contains("senderConfigured")), "404の本文は同一で、状態を含まない");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では何も書かない");

        // ---- 読取：行なしはOFF・epoch 0。キーはenabled・epoch・senderConfigured だけ（送信器なし＝false）-----------------------------------
        var r0 = await ca.Get(Route);
        Check(r0.Code == 200 && View(r0) == "False:0" && r0.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["enabled", "epoch", "senderConfigured"]) &&
              !r0.Json().GetProperty("senderConfigured").GetBoolean(), "行なしは enabled=false・epoch=0・senderConfigured=false（キーは3つだけ）");
        Check((await ca.Get(Route + "?x=1")).Code == 400 && (await ca.Get(Route)).Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "GETのクエリ文字列は400・応答はno-store");

        // ---- 入力検査：拒否では何も書かない・入力を応答へ反映しない -------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var op = () => Guid.NewGuid().ToString();
        var bad400 = new (string Label, Resp R, string Expect)[]
        {
            ("operationIdが不正", await ca.Post(Route, Req(0, true, "not-a-guid-" + Sentinel)), "operationId"), ("operationIdが空GUID", await ca.Post(Route, Req(0, true, Guid.Empty.ToString())), "operationId"),
            ("operationIdが数値", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":1,\"expectedEpoch\":0,\"enabled\":true}"), "operationId"),
            ("expectedEpochが負", await ca.Send(HttpMethod.Post, Route, Raw(op(), "-1", "true")), "expectedEpoch"), ("expectedEpochが小数", await ca.Send(HttpMethod.Post, Route, Raw(op(), "0.5", "true")), "expectedEpoch"),
            ("expectedEpochが文字列", await ca.Send(HttpMethod.Post, Route, Raw(op(), "\"0\"", "true")), "expectedEpoch"), ("expectedEpochが上限超", await ca.Send(HttpMethod.Post, Route, Raw(op(), "9007199254740993", "true")), "expectedEpoch"),
            ("enabledが文字列", await ca.Send(HttpMethod.Post, Route, Raw(op(), "0", "\"true\"")), "enabled"), ("enabledが数値", await ca.Send(HttpMethod.Post, Route, Raw(op(), "0", "1")), "enabled"),
            ("enabledがnull", await ca.Send(HttpMethod.Post, Route, Raw(op(), "0", "null")), "enabled"),
            ("余分な項目", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":\"" + op() + "\",\"expectedEpoch\":0,\"enabled\":true,\"x\":\"" + Sentinel + "\"}"), "body"),
            ("項目の欠落", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":\"" + op() + "\",\"enabled\":true}"), "body"),
            ("重複した項目", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":\"" + op() + "\",\"expectedEpoch\":0,\"enabled\":true,\"enabled\":false}"), "body"),
            ("本文が配列", await ca.Send(HttpMethod.Post, Route, "[]"), "body"), ("本文がJSONでない", await ca.Send(HttpMethod.Post, Route, "{"), "body")
        };
        foreach (var (label, r, expect) in bad400) Check(r.Code == 400 && Code(r) == expect, $"{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        Check(bad400.All(x => !x.R.Body.Contains(Sentinel) && !x.R.Body.Contains("not-a-guid")), "400の応答へ入力値を出さない");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "入力の拒否では何も書かない");

        // ---- 遷移：行なし→ON(1)→OFF(2)→ON(3)。変わる表を限定 ------------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var opOn1 = op();
        var on1 = await ca.Post(Route, Req(0, true, opOn1));
        Check(on1.Code == 200 && View(on1) == "True:1" && on1.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["enabled", "epoch"]), "行なし→ON は epoch 1（キーは enabled・epoch だけ）。実際：" + on1.Body);
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Tables("Audits", Activations, Operations), "ONの遷移で変わる表は Activation・操作行・Audits だけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        Check(View(await ca.Get(Route)) == "True:1" && View(await cb.Get(Route)) == "True:1", "読取は保存後の値（別の管理者にも同じ）");
        snapshot = await RoleChecks.All(h);
        var off2 = await cb.Post(Route, Req(1, false));
        Check(off2.Code == 200 && View(off2) == "False:2" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Tables("Audits", Activations, Operations), "ON→OFF は epoch 2（別の管理者でも可）");
        var on3 = await ca.Post(Route, Req(2, true));
        Check(on3.Code == 200 && View(on3) == "True:3", "OFF→再ON は新しい epoch 3（遡及させないため再利用しない）");
        Check(View(await ca.Get(Route)) == "True:3", "読取は epoch 3");
        var rowCheck = await h.Db(async d => (await d.Set<ManualNotificationPushActivation>().AsNoTracking().ToListAsync(), await d.Set<ManualNotificationPushActivationOperation>().AsNoTracking().OrderBy(o => o.At).ThenBy(o => o.ResultEpoch).ToListAsync()));
        Check(rowCheck.Item1.Count == 1 && rowCheck.Item1[0].Id == 1 && rowCheck.Item1[0].Enabled && rowCheck.Item1[0].Epoch == 3 && rowCheck.Item2.Count == 3 && rowCheck.Item2.All(o => o.Changed && o.ResultEpoch == o.ExpectedEpoch + 1), "Activation は Id=1 の1行（epoch 3）・操作行は3件（Changed=1・ResultEpoch=Expected+1）");

        // ---- 同値：書かない（Changed=0）。操作行だけ保存する。OFFでの行なし相当も確認するため別DBで後述 -----------------------------------
        snapshot = await RoleChecks.All(h);
        var opSame = op();
        var same = await ca.Post(Route, Req(3, true, opSame));
        Check(same.Code == 200 && View(same) == "True:3" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Operations, "同じ値（ON→ON）は Activation・監査を書かず操作行だけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        var sameRow = await h.Db(d => d.Set<ManualNotificationPushActivationOperation>().AsNoTracking().SingleAsync(o => o.Id == opSame));
        Check(!sameRow.Changed && sameRow.ExpectedEpoch == 3 && sameRow.ResultEpoch == 3 && sameRow.Enabled && sameRow.ActorId == admin.Id, "同値の操作行は Changed=0・ResultEpoch=ExpectedEpoch");
        Check(View(await ca.Get(Route)) == "True:3", "同値の要求で epoch は進まない");

        // ---- Epoch：不一致は409 version（現在値を返さない・何も書かない）--------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var stale = await ca.Post(Route, Req(2, false));
        var ahead = await ca.Post(Route, Req(9, false));
        Check(stale.Code == 409 && Code(stale) == "version" && ahead.Code == 409 && Code(ahead) == "version", "expectedEpoch の不一致（古い・先）は409 version");
        Check(stale.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["code", "error"]) && !stale.Body.Contains("\"epoch\"") && !stale.Body.Contains('3'), "409は現在値を返さない（再読込を促す）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "409では何も書かない（操作行も残さない）");

        // ---- 冪等：同じ操作者・同じ内容の再送は保存済みの結果。内容違い・別操作者は409 operationId ------------------------------------------
        var opIdem = op();
        var first = await ca.Post(Route, Req(3, false, opIdem));
        Check(first.Code == 200 && View(first) == "False:4", "（前提）ON→OFF（epoch 4）");
        snapshot = await RoleChecks.All(h);
        var replay = await ca.Post(Route, Req(3, false, opIdem));
        Check(replay.Code == 200 && replay.Body == first.Body && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号・同じ内容の再送は同じ結果で何も書かない");
        var later = await cb.Post(Route, Req(4, true)); // 他の管理者が更に変更した後でも、再送は保存済みの結果
        Check(later.Code == 200 && View(later) == "True:5", "（前提）別の管理者が epoch 5 へ");
        snapshot = await RoleChecks.All(h);
        var replayLater = await ca.Post(Route, Req(3, false, opIdem));
        Check(replayLater.Code == 200 && replayLater.Body == first.Body && View(await ca.Get(Route)) == "True:5", "再送は再適用せず保存済みの結果（現在の状態を変えない）");
        var diffEnabled = await ca.Post(Route, Req(3, true, opIdem)); var diffEpoch = await ca.Post(Route, Req(5, false, opIdem));
        var otherActor = await cb.Post(Route, Req(3, false, opIdem));
        Check(diffEnabled.Code == 409 && Code(diffEnabled) == "operationId" && diffEpoch.Code == 409 && Code(diffEpoch) == "operationId" && otherActor.Code == 409 && Code(otherActor) == "operationId",
            "同じ操作番号で内容違い・別操作者は409 operationId");
        Check(!otherActor.Body.Contains(admin.Id) && !otherActor.Body.Contains(opIdem) && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "409 operationId は何も書かず、操作者・操作番号を返さない");
        // 同じ（同値）操作の再送：Changed=0 の操作行も保存済みの結果を返す
        var sameReplay = await ca.Post(Route, Req(3, true, opSame));
        Check(sameReplay.Code == 200 && View(sameReplay) == "True:3", "同値の操作の再送も保存済みの結果（現在値とは無関係）");

        // ---- 並列：同じ expectedEpoch の同時実行は片方だけ成功 -----------------------------------------------------------------------
        var epochBefore = (await ca.Get(Route)).Json().GetProperty("epoch").GetInt64();
        var enabledBefore = (await ca.Get(Route)).Json().GetProperty("enabled").GetBoolean();
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? ca : cb).Post(Route, Req(epochBefore, !enabledBefore))));
        var after = await ca.Get(Route);
        Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 409 && Code(r) == "version") == 19 && after.Json().GetProperty("epoch").GetInt64() == epochBefore + 1 && after.Json().GetProperty("enabled").GetBoolean() == !enabledBefore,
            "20並列（同じ expectedEpoch）で成功1件・残り19件は409 version・epoch は+1だけ。実際：" + string.Join(",", results.Select(r => r.Code)));
        var sameOp = op();
        var epochNow = after.Json().GetProperty("epoch").GetInt64(); var enabledNow = after.Json().GetProperty("enabled").GetBoolean();
        var results2 = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => (i % 2 == 0 ? ca : cb).Post(Route, Req(epochNow, !enabledNow, sameOp))));
        Check(results2.Count(r => r.Code == 200) == 5 && results2.Count(r => r.Code == 409 && Code(r) == "operationId") == 5 && (await ca.Get(Route)).Json().GetProperty("epoch").GetInt64() == epochNow + 1,
            "同じ操作番号の並列は、同じ操作者の再送だけ成功（5件）・別操作者は409 operationId・epoch は+1だけ。実際：" + string.Join(",", results2.Select(r => r.Code)));

        // ---- 監査：変更があった遷移だけ・kind と site だけ ---------------------------------------------------------------------------
        var audits = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Id.StartsWith("mpa:")).ToListAsync());
        var changedOps = await h.Db(d => d.Set<ManualNotificationPushActivationOperation>().AsNoTracking().CountAsync(o => o.Changed));
        var auditText = string.Join("\n", audits.Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId + "|" + x.At));
        Check(audits.Count == changedOps && audits.All(x => x.Action is "ManualPushActivationEnabled" or "ManualPushActivationDisabled" && x.EntityId == "site") &&
              audits.Any(x => x.Action == "ManualPushActivationEnabled") && audits.Any(x => x.Action == "ManualPushActivationDisabled") && !auditText.Contains(Sentinel), "監査は変更があった遷移の数だけ（Enabled／Disabled・EntityId=site）で、同値の要求は残さない");
        Check((await h.Db(d => d.Audits.AsNoTracking().CountAsync(a => a.Action == "ManualPushActivationEnabled" || a.Action == "ManualPushActivationDisabled"))) == audits.Count, "監査のActionは上記2種類だけ");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method・no-store・ログ ----------------------------------------------
        var (cd, _) = await h.Login(admin);
        string Json() => JsonSerializer.Serialize(Req((cd.Get(Route).GetAwaiter().GetResult()).Json().GetProperty("epoch").GetInt64(), true));
        snapshot = await RoleChecks.All(h);
        Check((await cd.Send(HttpMethod.Post, Route, Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await cd.Send(HttpMethod.Post, Route, Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await cd.Send(HttpMethod.Post, Route, Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await cd.Send(HttpMethod.Post, Route, Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await cd.Send(HttpMethod.Post, Route + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await cd.Send(HttpMethod.Post, Route, Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check(ManualPushActivationEndpoints.BodyLimit == 1024 && (await cd.Send(HttpMethod.Post, Route, new string('x', ManualPushActivationEndpoints.BodyLimit + 1))).Code == 413, "本文上限（1KiB）超は413");
        Check((await cd.Send(HttpMethod.Put, Route, Json())).Code == 405 && (await cd.Send(HttpMethod.Delete, Route, sendOrigin: true)).Code == 405, "許可されないmethodは405");
        Check((await cd.Http.PostAsync(Route, null)).Headers.CacheControl?.NoStore == true, "応答はno-store（拒否応答も）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "境界での拒否では何も書かない");
        var logOp = op();
        var cur = (await ca.Get(Route)).Json();
        Check((await ca.Post(Route, Req(cur.GetProperty("epoch").GetInt64(), !cur.GetProperty("enabled").GetBoolean(), logOp))).Code == 200, "（前提）ログ確認用の変更");
        Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("synthetic-failure") && !h.Logs.Text.Contains(logOp) && !h.Logs.Text.Contains(opIdem), "ログへ入力値（操作番号・値）を出さない");

        // ---- 行なしでOFF要求：Activation を作らない（Changed=0・epoch 0）-------------------------------------------------------------------
        await using var h2 = await Harness.StartAsync();
        var a2 = await RoleChecks.Admin(h2, "mp-empty"); var (c2, _) = await h2.Login(a2);
        var before2 = await RoleChecks.All(h2);
        var offEmpty = await c2.Post(Route, Req(0, false));
        Check(offEmpty.Code == 200 && View(offEmpty) == "False:0" && RoleChecks.Changed(before2, await RoleChecks.All(h2)) == Operations, "行なしでOFF要求は Activation を作らず（epoch 0）操作行だけ。実際：" + RoleChecks.Changed(before2, await RoleChecks.All(h2)));
        Check(await h2.Db(d => d.Set<ManualNotificationPushActivation>().AsNoTracking().CountAsync()) == 0 && View(await c2.Get(Route)) == "False:0", "行は作られず読取は OFF・epoch 0");
        Check((await c2.Post(Route, Req(1, true))).Code == 409 && View(await c2.Post(Route, Req(0, true))) == "True:1", "行なしでは expectedEpoch 1 は409、0なら ON（epoch 1）");

        // demoに存在しないこと（登録は MapSemEventCreation 経由だけ・Program.cs に現れない）は静的検査（scripts/authentication-source-checks.py）で確認する。
    }

    // senderConfigured：送信器の有無だけを返し、設定値・鍵を返さない。
    static async Task RunSenderAsync()
    {
        await using (var none = await Harness.StartAsync(services: s => s.AddSingleton<IPushSender>(new DisabledPushSender())))
        {
            var a = await RoleChecks.Admin(none, "mps-disabled"); var (c, _) = await none.Login(a);
            var r = await c.Get(Route);
            Check(r.Code == 200 && !r.Json().GetProperty("senderConfigured").GetBoolean(), "DisabledPushSender なら senderConfigured=false");
        }
        await using var h = await Harness.StartAsync(services: s => s.AddSingleton<IPushSender>(new SentinelSender()));
        var admin = await RoleChecks.Admin(h, "mps-admin"); var (ca, _) = await h.Login(admin);
        var snapshot = await RoleChecks.All(h);
        var ok = await ca.Get(Route);
        Check(ok.Code == 200 && ok.Json().GetProperty("senderConfigured").GetBoolean() && ok.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["enabled", "epoch", "senderConfigured"]) &&
              !ok.Body.Contains(Sentinel) && ok.Json().GetProperty("senderConfigured").ValueKind == JsonValueKind.True, "有効な送信器なら senderConfigured=true（真偽だけ。送信器の中身・設定値を返さない）");
        var set = await ca.Post(Route, Req(0, true));
        Check(set.Code == 200 && !set.Body.Contains("senderConfigured") && !set.Body.Contains(Sentinel), "POSTの応答に senderConfigured・送信器の値を含めない");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Tables("Audits", Activations, Operations), "GETは何も書かない（変わった表は上のPOSTだけ）");
        Check(!h.Logs.Text.Contains(Sentinel), "ログへ送信器の値を出さない");
    }

    // 途中失敗の巻き戻し（トリガー注入）。行なし（INSERT）と行あり（UPDATE）、同値（操作行だけ）。
    static async Task RunRollbackAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "mpr-admin"); var (c, _) = await h.Login(admin);
        async Task Trigger(string table, string kind, string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE {kind} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));

        foreach (var (table, kind, name) in new[] { ("Audits", "INSERT", "mp_fail_audit_insert"), (Activations, "INSERT", "mp_fail_act_insert"), (Operations, "INSERT", "mp_fail_op_insert") })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, kind, name);
            var failed = await c.Post(Route, Req(0, true));
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", $"行なしで{table}の{kind}が失敗すると500で全テーブル不変");
            Check(!failed.Body.Contains("synthetic-failure") && failed.Json().GetProperty("error").GetString() == "保存できませんでした。時間をおいて再度お試しください。", "失敗の応答は固定文言で、例外本文を出さない");
            await Drop(name);
        }
        Check(View(await c.Post(Route, Req(0, true))) == "True:1", "失敗は記録を残さず、同じ操作を保存し直せる");
        foreach (var (table, kind, name) in new[] { (Activations, "UPDATE", "mp_fail_act_update"), (Operations, "INSERT", "mp_fail_op_insert2"), ("Audits", "INSERT", "mp_fail_audit_insert2") })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, kind, name);
            var failed = await c.Post(Route, Req(1, false));
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", $"行ありで{table}の{kind}が失敗すると500で全テーブル不変（更新済みの Activation も巻き戻す）");
            await Drop(name);
        }
        var okOff = await c.Post(Route, Req(1, false));
        Check(okOff.Code == 200 && View(okOff) == "False:2", "失敗後に同じ epoch で保存し直せる（epoch は1つしか進まない）");
        await Trigger(Operations, "INSERT", "mp_fail_op_same");
        var beforeSame = await RoleChecks.All(h);
        var failedSame = await c.Post(Route, Req(2, false));
        Check(failedSame.Code == 500 && RoleChecks.Changed(beforeSame, await RoleChecks.All(h)) == "", "同値の要求でも操作行の失敗は500で全テーブル不変");
        await Drop("mp_fail_op_same");
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.ManualPushActivationUserPermitLimit = 3))
        {
            var a = await RoleChecks.Admin(limited, "mpl-a"); var b = await RoleChecks.Admin(limited, "mpl-b");
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Route, Req(i, i % 2 == 0))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の流量制限（変更。上限を超えると429）。実際：" + string.Join(",", codes));
            Check((await c2.Post(Route, Req(3, false))).Code == 200, "別の利用者の枠は独立");
            var reads = new List<int>();
            for (var i = 0; i < 5; i++) reads.Add((await c2.Get(Route)).Code);
            Check(reads.Take(3).All(x => x == 200) && reads.Skip(3).All(x => x == 429), "読取にもユーザー別の流量制限（変更とは別の枠）。実際：" + string.Join(",", reads));
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Post(Route, Req(4, true))).Code == 200, "窓が過ぎれば再び通る");
            Check(new EventAdminOptions().ManualPushActivationUserPermitLimit == 30 && new EventAdminOptions().Window == TimeSpan.FromMinutes(1), "既定は30回/分（暫定値）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 3))
        {
            var a = await RoleChecks.Admin(limited, "mpl-ip"); var (c, _) = await limited.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Route, Req(i, i % 2 == 0))).Code);
            Check(codes[0] == 200 && codes.Count(x => x == 429) >= 1, "IP別の流量制限（既存の sem-event-admin）。実際：" + string.Join(",", codes));
        }
    }
}
