using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>検査用の実行部（合成）。呼び出し回数を数え、結果・待機・例外を差し替えられる。実バックアップは行わない。</summary>
sealed class FakeBackupExecutor : IBackupManualExecutor
{
    public int Calls;
    public Func<int, CancellationToken, Task<BackupOutcome>> Handler = (n, _) => Task.FromResult(Ok(n));
    public Task<BackupOutcome> RunManualAsync(CancellationToken ct) => Handler(Interlocked.Increment(ref Calls), ct);
    public static string Name(int n) => "manual-20261026T000000" + (n % 1000).ToString("000") + "-" + new string((char)('a' + n % 6), 32);
    public static BackupOutcome Ok(int n) => new(true, "ok", Name(n), 12345 + n, 0.25);
    public static BackupOutcome Fail(string stage) => new(false, stage, null, 0, 0.1);
}

/// <summary>
/// 手動バックアップAPI（GET／POST /api/ui/admin/backup-runs。設計書8章・13章-6・7・11。サーバーのみ・UI未接続）の検査。
/// 実HTTP経路・合成DB・偽の時計。実行部は合成（失敗・待機・例外の注入）と、最後に一時ディレクトリの実 <see cref="BackupRunner"/>（合成DB・合成鍵だけ）の両方。実DB・実鍵・実volumeには触れない。
/// </summary>
static class BackupManualChecks
{
    const string Route = "/api/ui/admin/backup-runs";
    const string Sentinel = "SENTINEL-BACKUP-MANUAL-5e27";
    static readonly List<string> Bodies = [];

    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static string Op() => Guid.NewGuid().ToString();
    static object Req(string? op = null) => new Dictionary<string, object?> { ["operationId"] = op ?? Op() };
    static async Task<Resp> Run(Client c, string? op = null) { var r = await c.Post(Route, Req(op)); Bodies.Add(r.Body); return r; }
    static async Task<Resp> State(Client c) { var r = await c.Get(Route); Bodies.Add(r.Body); return r; }
    static string St(Resp r) => r.Json().GetProperty("state").GetString()!;
    static async Task<Resp> WaitFor(Client c, string state)
    {
        for (var i = 0; i < 100; i++) { var r = await State(c); if (r.Code == 200 && St(r) == state) return r; await Task.Delay(50); }
        throw new Exception("検査失敗: 状態が " + state + " にならない");
    }
    static Task<List<Audit>> Audits(Harness h) => h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == "BackupManualRun").OrderBy(x => x.At).ThenBy(x => x.Id).ToListAsync());
    static void Eleven(Harness h) => h.Clock.Advance(TimeSpan.FromMinutes(11));

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunConcurrencyAsync();
        await RunManagerAsync();
        await RunDisabledAsync();
        await RunDurableAsync();
        await RunLimitsAsync();
        if (OperatingSystem.IsLinux()) await RunRealRunnerAsync();
        // すべての応答に秘密・パス・利用者IDなどが出ていないこと（各区画で集めた本文）。
        Check(Bodies.Count > 100 && Bodies.All(b => !b.Contains(Sentinel) && !b.Contains("/tmp") && !b.Contains("sem-event-admin-checks") && !b.Contains("sem-backup-manual") && !b.Contains("@") && !b.Contains("Exception") && !b.Contains("database.sqlite")),
            "全応答に例外本文・パス・メール・番兵が含まれない（" + Bodies.Count + "件）");
    }

    static async Task RunMainAsync()
    {
        var fake = new FakeBackupExecutor();
        await using var h = await Harness.StartAsync(services: s => s.AddSingleton<IBackupManualExecutor>(fake));
        var admin = await RoleChecks.Admin(h, "bm-admin"); var admin2 = await RoleChecks.Admin(h, "bm-admin2");
        var general = await h.SeedUser("bm-general"); var manager = await h.SeedUser("bm-manager");
        var anon = h.NewClient();
        var (ca, _) = await h.Login(admin); var (cb, _) = await h.Login(admin2); var (cg, _) = await h.Login(general); var (cm, _) = await h.Login(manager);
        var presets = (await ca.Get("/api/ui/event-creation/editor")).Json();
        var created = await ca.Post("/api/ui/events", new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "手動バックアップ検査イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        Check(created.Code == 200, "（前提）イベントの作成");
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = created.Json().GetProperty("id").GetString()!, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });

        // ---- 認可：未認証401・限定Cookie403・失効/停止/Stamp変更401・一般/降格後（担当なし）は403。拒否では実行も記録もしない ------------------
        Check((await anon.Get(Route)).Code == 401 && (await anon.Post(Route, Req())).Code == 401, "未認証は状態取得・実行とも401");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{admin.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            limited.ResetCsrf();
            Check((await limited.Get(Route)).Code == 403 && (await limited.Post(Route, Req())).Code == 403, $"限定Cookie（{scheme}）は状態取得・実行とも403");
        }
        var revokedSeed = await RoleChecks.Admin(h, "bm-revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await revoked.Get(Route)).Code == 401 && (await revoked.Post(Route, Req())).Code == 401, "失効後は401");
        var stamped = await RoleChecks.Admin(h, "bm-stamp"); var (stampedClient, _) = await h.Login(stamped);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamped.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        Check((await stampedClient.Get(Route)).Code == 401 && (await stampedClient.Post(Route, Req())).Code == 401, "SecurityStamp変更後は401");
        var disabled = await RoleChecks.Admin(h, "bm-disabled"); var (disabledClient, _) = await h.Login(disabled);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == disabled.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await disabledClient.Get(Route)).Code == 401 && (await disabledClient.Post(Route, Req())).Code == 401, "停止中の利用者は401");
        var demoted = await RoleChecks.Admin(h, "bm-demoted"); var (demotedClient, _) = await h.Login(demoted);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        var snapshot = await RoleChecks.All(h);
        var forbidden = new List<Resp>();
        foreach (var (who, c) in new[] { ("一般", cg), ("降格後", demotedClient) })
        {
            var g = await c.Get(Route); var p = await c.Post(Route, Req());
            var bad = await c.Post(Route, new { bad = 1 }); var empty = await c.Send(HttpMethod.Post, Route, "{}");
            Check(g.Code == 403 && p.Code == 403 && bad.Code == 403 && empty.Code == 403, $"{who}は状態取得・実行とも403（入力検査の結果（400）を返さない）。実際：{g.Code},{p.Code},{bad.Code},{empty.Code}");
            forbidden.AddRange([g, p, bad, empty]);
        }
        Check(forbidden.All(x => x.Body == forbidden[0].Body) && !forbidden.Any(x => x.Body.Contains("state") || x.Body.Contains("cooldown")), "403の本文は同一で、状態を含まない");
        Check(fake.Calls == 0 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では実行せず、何も書かない");

        // ---- 状態：最初は idle・クールダウンなし・最後の結果なし ---------------------------------------------------------------------
        var s0 = await State(ca);
        Check(s0.Code == 200 && St(s0) == "idle" && s0.Json().GetProperty("cooldownRemainingSeconds").GetInt32() == 0 && s0.Json().GetProperty("lastManual").ValueKind == JsonValueKind.Null, "初期は idle・クールダウン0・最後の結果なし。実際：" + s0.Body);
        Check(s0.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["cooldownRemainingSeconds", "lastManual", "state"]), "状態のキーは固定");
        Check((await ca.Get(Route + "?x=1")).Code == 400 && s0.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "GETのクエリ文字列は400・応答はno-store");

        // ---- 入力検査（400）：項目は operationId だけ。拒否では実行も記録もしない --------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var bad400 = new (string Label, Resp R, string Expect)[]
        {
            ("operationIdが不正", await ca.Post(Route, Req("not-a-guid-" + Sentinel)), "operationId"), ("operationIdが空GUID", await ca.Post(Route, Req(Guid.Empty.ToString())), "operationId"),
            ("operationIdが数値", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":1}"), "operationId"), ("operationIdがnull", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":null}"), "operationId"),
            ("operationIdが大文字小文字違いの形式（ブレース付き）", await ca.Post(Route, Req("{" + Op() + "}")), "operationId"),
            ("余分な項目", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":\"" + Op() + "\",\"x\":\"" + Sentinel + "\"}"), "body"),
            ("操作番号の欠落", await ca.Send(HttpMethod.Post, Route, "{}"), "body"), ("kind を指定しようとする", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":\"" + Op() + "\",\"kind\":\"auto\"}"), "body"),
            ("重複した項目", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":\"" + Op() + "\",\"operationId\":\"" + Op() + "\"}"), "body"),
            ("本文が配列", await ca.Send(HttpMethod.Post, Route, "[]"), "body"), ("本文がJSONでない", await ca.Send(HttpMethod.Post, Route, "{"), "body")
        };
        foreach (var (label, r, expect) in bad400) { Bodies.Add(r.Body); Check(r.Code == 400 && Code(r) == expect, $"{label}は400 {expect}。実際：{r.Code} {Code(r)}"); }
        Check(bad400.All(x => !x.R.Body.Contains(Sentinel) && !x.R.Body.Contains("not-a-guid") && x.R.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["code", "error"])), "400の応答は固定語だけで入力値を出さない");
        Check(fake.Calls == 0 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "入力の拒否では実行せず、何も書かない");

        // ---- 成功：200 completed ok。実行は1回・監査は結果の固定語だけ・変わる表は Audits だけ ------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var opA = Op();
        var first = await Run(ca, opA);
        var firstJson = first.Json();
        Check(first.Code == 200 && firstJson.GetProperty("state").GetString() == "completed" && firstJson.GetProperty("result").GetString() == "ok" && firstJson.GetProperty("at").GetInt64() == h.Clock.Now.ToUnixTimeSeconds() &&
              BackupNames.Manual.IsMatch(firstJson.GetProperty("name").GetString()!) && firstJson.GetProperty("bytes").GetInt64() == 12346 && firstJson.GetProperty("seconds").GetDouble() == 0.25 && fake.Calls == 1,
            "成功は200 completed・ok・手動の名前形式・実行1回。実際：" + first.Body);
        Check(firstJson.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["at", "bytes", "name", "result", "seconds", "state"]), "成功の応答のキーは固定（利用者・パス・操作番号を含まない）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits", "変わる表は Audits だけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        var audits = await Audits(h);
        Check(audits.Count == 1 && audits[0].Action == "BackupManualRun" && audits[0].EntityId == "backup" && audits[0].ActorId == admin.Id && audits[0].Detail == "ok" && audits[0].Id.StartsWith("bkm:") && audits[0].At == h.Clock.Now.ToUnixTimeSeconds(),
            "監査 BackupManualRun・EntityId=backup・Detail は結果の固定語（ok）だけ・操作者は ActorId");
        Check(!audits[0].Id.Contains(opA) && !audits[0].Detail!.Contains("manual-") && !audits[0].Detail!.Contains(admin.Id), "監査へ操作番号・名前・利用者を書かない");
        var apiAudit = await ca.Get($"/api/ui/events/{created.Json().GetProperty("id").GetString()}/audit");
        Check(apiAudit.Code == 200 && !apiAudit.Body.Contains("BackupManualRun"), "イベント別の監査ログには混ざらない（EntityId がイベントではない）");

        // ---- 状態：結果とクールダウン ----------------------------------------------------------------------------------------
        var s1 = await State(cb);
        Check(St(s1) == "idle" && s1.Json().GetProperty("cooldownRemainingSeconds").GetInt32() == 600 && s1.Json().GetProperty("lastManual").GetProperty("result").GetString() == "ok" &&
              s1.Json().GetProperty("lastManual").GetProperty("name").GetString() == firstJson.GetProperty("name").GetString(), "別の全体管理者にも同じ状態（idle・クールダウン600秒・最後の結果ok）。実際：" + s1.Body);

        // ---- クールダウン：10分以内は429（実行も記録もしない）。別の管理者・別の操作番号でも共通 -----------------------------------------------
        snapshot = await RoleChecks.All(h);
        var cool = await Run(cb);
        Check(cool.Code == 429 && Code(cool) == "cooldown" && cool.Json().GetProperty("retryAfterSeconds").GetInt32() == 600 && fake.Calls == 1 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "10分以内は429 cooldown（別の管理者でも共通）・実行せず何も書かない。実際：" + cool.Body);
        Check(cool.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["code", "error", "retryAfterSeconds"]), "429の応答のキーは固定");
        h.Clock.Advance(TimeSpan.FromSeconds(599));
        var coolEdge = await Run(ca);
        Check(coolEdge.Code == 429 && coolEdge.Json().GetProperty("retryAfterSeconds").GetInt32() == 1 && (await State(ca)).Json().GetProperty("cooldownRemainingSeconds").GetInt32() == 1, "599秒後もまだ429（残り1秒）");

        // ---- 冪等：同じ操作者・同じ操作番号の再送は再実行せず記録した結果を返す（クールダウンより先に照合）--------------------------------------------
        snapshot = await RoleChecks.All(h);
        var replay = await Run(ca, opA);
        Check(replay.Code == 200 && replay.Json().GetProperty("result").GetString() == "ok" && replay.Json().GetProperty("at").GetInt64() == firstJson.GetProperty("at").GetInt64() && fake.Calls == 1 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "",
            "同じ操作番号の再送は再実行せず記録済みの結果（クールダウン中でも）・何も書かない。実際：" + replay.Body);
        var otherActorSame = await Run(cb, opA);
        Check(otherActorSame.Code == 429 && Code(otherActorSame) == "cooldown" && fake.Calls == 1, "別の操作者の同じ操作番号は再送として扱わない（別の操作として通常の判定＝429）");

        // ---- 10分後：再び実行できる ------------------------------------------------------------------------------------------------
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = await Run(cb);
        Check(second.Code == 200 && fake.Calls == 2 && (await Audits(h)).Count == 2, "10分たつと別の管理者でも実行できる（実行2回・監査2行）");
        Check(await Run(ca, opA) is { Code: 200 } rA && rA.Json().GetProperty("at").GetInt64() == firstJson.GetProperty("at").GetInt64() && fake.Calls == 2, "古い操作番号の再送は、後で別の実行があっても最初の結果のまま（再実行しない）");

        // ---- busy：実行器が保存先の使用中（backup.lock）を返す → 409 busy。何も記録せず、クールダウンも消費しない -----------------------------------
        Eleven(h);
        fake.Handler = (_, _) => Task.FromResult(FakeBackupExecutor.Fail("busy"));
        snapshot = await RoleChecks.All(h);
        var busy = await Run(ca);
        Check(busy.Code == 409 && Code(busy) == "busy" && busy.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["code", "error"]) && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "実行器が busy なら409 busy・何も書かない。実際：" + busy.Body);
        var afterBusy = await State(ca);
        Check(St(afterBusy) == "idle" && afterBusy.Json().GetProperty("cooldownRemainingSeconds").GetInt32() == 0 && afterBusy.Json().GetProperty("lastManual").GetProperty("at").GetInt64() < h.Clock.Now.ToUnixTimeSeconds(), "busy ではクールダウンを消費せず、最後の結果も更新しない");
        fake.Handler = (n, _) => Task.FromResult(FakeBackupExecutor.Ok(n));
        var afterBusyRun = await Run(ca);
        Check(afterBusyRun.Code == 200, "busy の直後に再実行できる（クールダウンなし）");

        // ---- 失敗注入：失敗を成功にしない。固定語・監査・クールダウン ------------------------------------------------------------------
        var before = (await Audits(h)).Count;
        foreach (var stage in new[] { "copy", "verify", "mark", "space", "cancelled" })
        {
            Eleven(h);
            fake.Handler = (_, _) => Task.FromResult(FakeBackupExecutor.Fail(stage));
            snapshot = await RoleChecks.All(h);
            var f = await Run(ca);
            Check(f.Code == 500 && f.Json().GetProperty("state").GetString() == "failed" && f.Json().GetProperty("result").GetString() == stage && Code(f) == stage && !f.Body.Contains("\"ok\"") && !f.Body.Contains("completed"), $"{stage} の失敗は500 failed・固定語（成功にしない）。実際：{f.Body}");
            Check(f.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["at", "code", "error", "result", "state"]) && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "Audits", $"{stage} の失敗の応答のキーは固定・変わる表は Audits だけ");
            var st = await State(ca);
            Check(st.Json().GetProperty("lastManual").GetProperty("result").GetString() == stage && st.Json().GetProperty("lastManual").GetProperty("name").ValueKind == JsonValueKind.Null && st.Json().GetProperty("cooldownRemainingSeconds").GetInt32() == 600, $"{stage} の失敗は状態にも失敗として出る（名前なし）。失敗もクールダウンの対象");
        }
        var failedAudits = (await Audits(h)).Skip(before).ToList();
        Check(failedAudits.Select(x => x.Detail).SequenceEqual(["copy", "verify", "mark", "space", "cancelled"]), "失敗の監査も結果の固定語だけ。実際：" + string.Join(",", failedAudits.Select(x => x.Detail)));
        Eleven(h);
        fake.Handler = (_, _) => Task.FromResult(FakeBackupExecutor.Fail("unavailable"));
        var unavailable = await Run(ca);
        Check(unavailable.Code == 503 && Code(unavailable) == "unavailable" && unavailable.Json().GetProperty("state").GetString() == "failed", "保存先が使えない（unavailable）は503 failed");
        // 実行部の異常（例外本文・パス・不正な段階語・矛盾した結果）は固定語 failed へ丸め、成功へ倒さない。
        var anomalies = new (string Label, Func<int, CancellationToken, Task<BackupOutcome>> Handler)[]
        {
            ("例外", (_, _) => throw new InvalidOperationException("/var/lib/secret/" + Sentinel)),
            ("非同期の例外", async (_, _) => { await Task.Yield(); throw new IOException("/var/lib/secret/" + Sentinel); }),
            ("パスを含む段階語", (_, _) => Task.FromResult(new BackupOutcome(false, "/var/lib/secret/" + Sentinel, null, 0, 0))),
            ("失敗なのに段階語がok", (_, _) => Task.FromResult(new BackupOutcome(false, "ok", "manual-20261026T000000000-" + new string('a', 32), 1, 1))),
            ("成功なのに段階語がcopy", (_, _) => Task.FromResult(new BackupOutcome(true, "copy", null, 1, 1)))
        };
        foreach (var (label, handler) in anomalies)
        {
            Eleven(h); fake.Handler = handler;
            var r = await Run(ca);
            Check(r.Code == 500 && Code(r) == "failed" && r.Json().GetProperty("state").GetString() == "failed" && !r.Body.Contains(Sentinel) && !r.Body.Contains("secret"), $"実行部の異常（{label}）は500 failed の固定語で、本文・パスを出さない。実際：{r.Body}");
        }
        Eleven(h);
        fake.Handler = (_, _) => Task.FromResult(new BackupOutcome(true, "ok", "/var/lib/secret/" + Sentinel + "/manual-x", 7, 0.5));
        var oddName = await Run(ca);
        Check(oddName.Code == 200 && oddName.Json().GetProperty("name").ValueKind == JsonValueKind.Null && !oddName.Body.Contains(Sentinel), "手動の名前形式に一致しない名前（パス）は応答に出さない");
        var all = await Audits(h);
        Check(all.All(x => x.Detail is "ok" or "copy" or "verify" or "mark" or "space" or "cancelled" or "unavailable" or "failed") && !string.Join("|", all.Select(x => x.Detail + x.Id + x.EntityId)).Contains(Sentinel), "監査の Detail はすべて結果の固定語（秘密・パスなし）");
        Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("/var/lib/secret"), "ログへ例外本文・パスを出さない");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method・no-store ----------------------------------------------------------
        Eleven(h); fake.Handler = (n, _) => Task.FromResult(FakeBackupExecutor.Ok(n));
        var calls = fake.Calls; snapshot = await RoleChecks.All(h);
        string Json() => System.Text.Json.JsonSerializer.Serialize(Req());
        Check((await ca.Send(HttpMethod.Post, Route, Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await ca.Send(HttpMethod.Post, Route, Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await ca.Send(HttpMethod.Post, Route, Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await ca.Send(HttpMethod.Post, Route, Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await ca.Send(HttpMethod.Post, Route + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await ca.Send(HttpMethod.Post, Route, Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check(BackupManualEndpoints.BodyLimit == 512 && (await ca.Send(HttpMethod.Post, Route, new string('x', BackupManualEndpoints.BodyLimit + 1))).Code == 413, "本文上限（512B）超は413");
        Check((await ca.Send(HttpMethod.Put, Route, Json())).Code == 405 && (await ca.Send(HttpMethod.Delete, Route, sendOrigin: true)).Code == 405, "許可されないmethodは405");
        Check((await ca.Http.PostAsync(Route, null)).Headers.CacheControl?.NoStore == true, "応答はno-store（拒否応答も）");
        Check(fake.Calls == calls && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "境界での拒否では実行せず、何も書かない");
        // demoに存在しないこと（登録は MapSemEventCreation 経由だけ・Program.cs に現れない）は静的検査（scripts/authentication-source-checks.py）で確認する。
    }

    // 受付の同時実行：単一実行・合流・完了まで待たずに 202 running・結果は状態で取る。
    static async Task RunConcurrencyAsync()
    {
        var fake = new FakeBackupExecutor();
        await using var h = await Harness.StartAsync(o => o.BackupManualWait = TimeSpan.FromMilliseconds(300), services: s => s.AddSingleton<IBackupManualExecutor>(fake));
        var admin = await RoleChecks.Admin(h, "bmc-a"); var admin2 = await RoleChecks.Admin(h, "bmc-b");
        var (ca, _) = await h.Login(admin); var (cb, _) = await h.Login(admin2);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Handler = async (n, _) => { await gate.Task; return FakeBackupExecutor.Ok(n); };

        var op1 = Op();
        var snapshot = await RoleChecks.All(h);
        var running = await Run(ca, op1);
        Check(running.Code == 202 && running.Json().GetProperty("state").GetString() == "running" && running.Json().EnumerateObject().Count() == 1 && fake.Calls == 1, "完了まで待ち時間を超えると202 running（実行は続く）。実際：" + running.Body);
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "実行中は何も記録していない（結果の確定前に成功を記録しない）");
        var midState = await State(cb);
        Check(St(midState) == "running" && midState.Json().GetProperty("lastManual").ValueKind == JsonValueKind.Null, "状態取得は running・最後の結果はまだなし（成功表示しない）");
        var busy = await Run(ca); var busyOther = await Run(cb);
        Check(busy.Code == 409 && Code(busy) == "busy" && busyOther.Code == 409 && Code(busyOther) == "busy" && fake.Calls == 1, "実行中の別の操作番号は（別の管理者も）409 busy・実行は増えない");
        var joined = await Run(ca, op1);
        Check(joined.Code == 202 && fake.Calls == 1, "同じ操作者・同じ操作番号の再送は同じ実行へ合流する（二重に作らない）。実際：" + joined.Body);
        var joinedOther = await Run(cb, op1);
        Check(joinedOther.Code == 409 && Code(joinedOther) == "busy", "別の操作者の同じ操作番号は合流せず busy");
        gate.SetResult();
        var done = await WaitFor(ca, "idle");
        Check(done.Json().GetProperty("lastManual").GetProperty("result").GetString() == "ok" && done.Json().GetProperty("cooldownRemainingSeconds").GetInt32() == 600 && (await Audits(h)).Count == 1, "完了後は idle・最後の結果ok・クールダウン・監査1行");
        var replay = await Run(ca, op1);
        Check(replay.Code == 200 && replay.Json().GetProperty("result").GetString() == "ok" && fake.Calls == 1, "完了後の同じ操作番号の再送は記録した結果（再実行しない）");

        // 並列：別々の操作番号20件 → 実行は1回・残りは busy（成功または running は1件だけ）
        Eleven(h);
        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Handler = async (n, _) => { await gate2.Task; return FakeBackupExecutor.Ok(n); };
        var callsBefore = fake.Calls;
        var many = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Run(i % 2 == 0 ? ca : cb)));
        Check(fake.Calls == callsBefore + 1 && many.Count(r => r.Code is 200 or 202) == 1 && many.Count(r => r.Code == 409 && Code(r) == "busy") == 19, "20並列（別々の操作番号）で実行1回・受理1件・残り19件は409 busy。実際：" + string.Join(",", many.Select(r => r.Code)));
        gate2.SetResult(); await WaitFor(ca, "idle");

        // 並列：同じ操作番号10件 → 実行は1回・全件が同じ実行へ合流
        Eleven(h);
        var gate3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Handler = async (n, _) => { await gate3.Task; return FakeBackupExecutor.Ok(n); };
        callsBefore = fake.Calls; var same = Op();
        var group = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Run(ca, same)));
        Check(fake.Calls == callsBefore + 1 && group.All(r => r.Code is 202 or 200 or 409), "同じ操作番号の10並列で実行1回。実際：" + string.Join(",", group.Select(r => r.Code)));
        Check(group.Count(r => r.Code is 200 or 202) >= 1, "少なくとも1件は受理（200／202）");
        gate3.SetResult(); await WaitFor(ca, "idle");
        Check((await Audits(h)).Count == 3, "並列の後も監査は実行ごとに1行（3実行＝3行）。実際：" + (await Audits(h)).Count);

        // 要求の切断は実行を止めない（実行はアプリの停止だけで止まる）
        Eleven(h);
        var gate4 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken seen = default;
        fake.Handler = async (n, ct) => { seen = ct; await gate4.Task; return FakeBackupExecutor.Ok(n); };
        using var abort = new CancellationTokenSource(100);
        try { using var req = new HttpRequestMessage(HttpMethod.Post, Route) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(Req()), System.Text.Encoding.UTF8, "application/json") }; req.Headers.TryAddWithoutValidation("Origin", h.Origin); req.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", await ca.Csrf()); await ca.Http.SendAsync(req, abort.Token); }
        catch (OperationCanceledException) { }
        await Task.Delay(300);
        Check(St(await State(ca)) == "running" && !seen.IsCancellationRequested, "クライアントが切断しても実行は続き、実行へ渡す取消はアプリの停止だけ");
        gate4.SetResult(); await WaitFor(ca, "idle");
        Check((await State(ca)).Json().GetProperty("lastManual").GetProperty("result").GetString() == "ok", "切断後も結果は状態で取れる");
    }

    // 担当管理者（いずれかのイベントの担当）にも許す（利用者決定QB2）。削除APIは無い。冷却・冪等は全体で共有。
    static async Task RunManagerAsync()
    {
        var fake = new FakeBackupExecutor();
        await using var h = await Harness.StartAsync(services: s => s.AddSingleton<IBackupManualExecutor>(fake));
        var admin = await RoleChecks.Admin(h, "bmm-admin"); var manager = await h.SeedUser("bmm-manager"); var general = await h.SeedUser("bmm-general"); var off = await h.SeedUser("bmm-off");
        var (ca, _) = await h.Login(admin); var (cm, _) = await h.Login(manager); var (cg, _) = await h.Login(general); var (co, _) = await h.Login(off);
        var presets = (await ca.Get("/api/ui/event-creation/editor")).Json();
        var created = await ca.Post("/api/ui/events", new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "担当管理者の検査イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        Check(created.Code == 200, "（前提）イベントの作成");
        await h.Db(async d =>
        {
            d.EventAdmins.Add(new EventAdmin { EventId = created.Json().GetProperty("id").GetString()!, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" });
            d.EventAdmins.Add(new EventAdmin { EventId = created.Json().GetProperty("id").GetString()!, UserId = off.Id, GrantedAt = "2026-10-26T00:00:00Z" });
            await d.SaveChangesAsync();
        });
        // 担当管理者でなくなった（担当の行がない）利用者は拒否される。
        await h.Db(async d => { d.EventAdmins.RemoveRange(d.EventAdmins.Where(a => a.UserId == off.Id)); await d.SaveChangesAsync(); });
        var g = new[] { await cg.Get(Route), await cg.Post(Route, Req()), await co.Get(Route), await co.Post(Route, Req()) };
        Check(g.All(x => x.Code == 403) && fake.Calls == 0, "一般利用者・担当でなくなった利用者は403（実行しない）");
        Check((await anonGet(h)).Code == 401, "未認証は401");
        var st = await State(cm);
        Check(st.Code == 200 && St(st) == "idle", "担当管理者は状態を取得できる。実際：" + st.Body);
        var opM = Op();
        var r = await Run(cm, opM);
        Check(r.Code == 200 && r.Json().GetProperty("result").GetString() == "ok" && fake.Calls == 1, "担当管理者は手動バックアップを実行できる。実際：" + r.Body);
        var audits = await Audits(h);
        Check(audits.Count == 1 && audits[0].ActorId == manager.Id && audits[0].Detail == "ok" && audits[0].Action == "BackupManualRun" && audits[0].EntityId == "backup" && !audits[0].Id.Contains(opM), "監査 BackupManualRun に操作者IDと結果の固定語だけが残る（操作番号・名前・パスは書かない）");
        Check((await Run(ca)).Code == 429, "冷却は全体で共有（担当管理者の実行の直後は全体管理者も429）");
        Eleven(h);
        Check((await Run(cm, opM)).Code == 200 && fake.Calls == 1, "同じ操作者・同じ操作番号の再送は再実行せず記録を返す（冪等）");
        Check((await Run(ca)).Code == 200 && fake.Calls == 2 && (await Audits(h)).Count == 2, "冷却後は全体管理者も実行でき、監査は2行");
        // 削除APIは無い（権限があっても DELETE/PUT/PATCH は許可されない）。
        var del = new[] { await ca.Send(HttpMethod.Delete, Route, "{}"), await cm.Send(HttpMethod.Delete, Route, "{}"), await ca.Send(HttpMethod.Delete, Route + "/manual-x", "{}"), await ca.Send(HttpMethod.Put, Route, "{}"), await ca.Send(HttpMethod.Patch, Route, "{}") };
        foreach (var d in del) Bodies.Add(d.Body);
        Check(del.All(x => x.Code is 404 or 405) && fake.Calls == 2, "バックアップの削除・更新のAPIは存在しない（404／405）。実際：" + string.Join(",", del.Select(x => x.Code)));
    }

    static Task<Resp> anonGet(Harness h) => h.NewClient().Get(Route);

    // 保存先が未構成（実行部が未登録）：固定語 disabled。何も作らず、何も書かない。
    static async Task RunDisabledAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "bmd-admin"); var general = await h.SeedUser("bmd-general");
        var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general);
        var snapshot = await RoleChecks.All(h);
        var s = await State(ca); var r = await Run(ca);
        Check(s.Code == 200 && St(s) == "disabled" && s.Json().GetProperty("cooldownRemainingSeconds").GetInt32() == 0 && s.Json().GetProperty("lastManual").ValueKind == JsonValueKind.Null, "未構成の状態は disabled（idle と見せない）。実際：" + s.Body);
        Check(r.Code == 503 && Code(r) == "disabled" && r.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["code", "error"]), "未構成の実行は503 disabled（成功にしない）。実際：" + r.Body);
        Check((await cg.Get(Route)).Code == 403 && (await cg.Post(Route, Req())).Code == 403 && (await Run(ca, "bad")).Code == 400, "未構成でも権限（403）と入力検査（400）が先");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "未構成では何も書かない");
    }

    // 再起動をまたぐ冪等・クールダウン：状態は監査（DB）から復元する。
    static async Task RunDurableAsync()
    {
        var fake = new FakeBackupExecutor();
        await using var h = await Harness.StartAsync(services: s => s.AddSingleton<IBackupManualExecutor>(fake));
        var admin = await RoleChecks.Admin(h, "bmu-admin"); var (ca, _) = await h.Login(admin);
        var op = Op();
        var at = h.Clock.Now.ToUnixTimeSeconds() - 60;
        var id = "bkm:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(admin.Id + "|" + op)))[..32];
        await h.Db(async d => { d.Audits.Add(new Audit { Id = id, ActorId = admin.Id, Action = "BackupManualRun", EntityId = "backup", At = at, Detail = "verify" }); await d.SaveChangesAsync(); });
        var st = await State(ca);
        Check(St(st) == "idle" && st.Json().GetProperty("cooldownRemainingSeconds").GetInt32() == 540 && st.Json().GetProperty("lastManual").GetProperty("result").GetString() == "verify" && st.Json().GetProperty("lastManual").GetProperty("at").GetInt64() == at,
            "直近の記録（DB）からクールダウンと最後の結果を復元する。実際：" + st.Body);
        var cool = await Run(ca);
        Check(cool.Code == 429 && cool.Json().GetProperty("retryAfterSeconds").GetInt32() == 540 && fake.Calls == 0, "再起動後も10分以内は429（実行しない）");
        var replay = await Run(ca, op);
        Check(replay.Code == 500 && replay.Json().GetProperty("result").GetString() == "verify" && fake.Calls == 0, "記録済みの操作番号の再送は記録した結果（失敗は失敗のまま）を返し、再実行しない");
        h.Clock.Advance(TimeSpan.FromSeconds(541));
        Check((await Run(ca)).Code == 200 && fake.Calls == 1, "10分を過ぎれば実行できる");
        // 範囲外の記録（Detail が固定語でない）は failed として読む（成功に見せない）
        var op2 = Op(); Eleven(h);
        var id2 = "bkm:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(admin.Id + "|" + op2)))[..32];
        await h.Db(async d => { d.Audits.Add(new Audit { Id = id2, ActorId = admin.Id, Action = "BackupManualRun", EntityId = "backup", At = h.Clock.Now.ToUnixTimeSeconds() - 700, Detail = "unexpected-" + Sentinel }); await d.SaveChangesAsync(); });
        var odd = await Run(ca, op2);
        Check(odd.Code == 500 && Code(odd) == "failed" && !odd.Body.Contains(Sentinel), "固定語でない記録は failed として扱い、内容を出さない");
    }

    static async Task RunLimitsAsync()
    {
        var fake = new FakeBackupExecutor();
        await using (var limited = await Harness.StartAsync(o => o.BackupManualUserPermitLimit = 3, services: s => s.AddSingleton<IBackupManualExecutor>(fake)))
        {
            var a = await RoleChecks.Admin(limited, "bml-a"); var b = await RoleChecks.Admin(limited, "bml-b");
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var runs = new List<Resp>();
            for (var i = 0; i < 5; i++) runs.Add(await Run(c));
            Check(runs[0].Code == 200 && runs[1].Code == 429 && Code(runs[1]) == "cooldown" && runs[2].Code == 429 && Code(runs[2]) == "cooldown" && runs.Skip(3).All(r => r.Code == 429 && r.Body.Contains("時間をおいて")) && fake.Calls == 1,
                "ユーザー別の流量制限（実行。上限3を超えると429）。実行は1回だけ。実際：" + string.Join(",", runs.Select(r => r.Code)));
            Check((await Run(c2)).Code is 429, "別の利用者の枠は独立（この場合はクールダウンの429）");
            var reads = new List<int>();
            for (var i = 0; i < 5; i++) reads.Add((await State(c2)).Code);
            Check(reads.Take(3).All(x => x == 200) && reads.Skip(3).All(x => x == 429), "状態取得にもユーザー別の流量制限（実行とは別の枠）。実際：" + string.Join(",", reads));
            Check(new EventAdminOptions().BackupManualUserPermitLimit == 30 && new EventAdminOptions().BackupManualWait == TimeSpan.FromSeconds(5) && BackupManualRules.Cooldown == TimeSpan.FromMinutes(10), "既定は30回/分・待ち5秒・クールダウン10分（暫定値）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 3, services: s => s.AddSingleton<IBackupManualExecutor>(new FakeBackupExecutor())))
        {
            var a = await RoleChecks.Admin(limited, "bml-ip"); var (c, _) = await limited.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await Run(c)).Code);
            Check(codes[0] == 200 && codes.Count(x => x == 429) >= 1, "IP別の流量制限（既存の sem-event-admin）。実際：" + string.Join(",", codes));
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 3, services: s => s.AddSingleton<IBackupManualExecutor>(new FakeBackupExecutor())))
        {
            var a = await RoleChecks.Admin(limited, "bml-ipr"); var (c, _) = await limited.Login(a);
            var reads = new List<int>();
            for (var i = 0; i < 5; i++) reads.Add((await State(c)).Code);
            Check(reads.Take(3).All(x => x == 200) && reads.Skip(3).All(x => x == 429), "状態取得のIP別の流量制限（専用の sem-backup-state）。実際：" + string.Join(",", reads));
            Check((await Run(c)).Code != 429, "状態取得の窓を使い切っても、管理系（sem-event-admin）の窓は別（実行は429にならない）");
        }
    }

    // 実 BackupRunner（一時ディレクトリの合成DB・合成鍵）：手動の名前形式・verified.json・backup.lock の busy・保存先なし（unavailable）。
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    static async Task RunRealRunnerAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-backup-manual-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var holder = new Harness?[1];
        try
        {
            await using var h = await Harness.StartAsync(services: s => s.AddSingleton<IBackupManualExecutor>(sp =>
            {
                var hh = holder[0]!;
                var product = new ProductSettings(hh.DbPath, Path.Combine(hh.Dir, "startup-backup"), sp.GetRequiredService<AuthenticationSettings>());
                return new BackupRunnerExecutor(new BackupRunner(product, new BackupSettings(root), new BackupRunnerOptions(Error: TextWriter.Null, RefuseRoot: false)));
            }));
            holder[0] = h;
            var admin = await RoleChecks.Admin(h, "bmr-admin"); var (ca, _) = await h.Login(admin);
            string[] Snapshots() => Directory.GetDirectories(root).Select(Path.GetFileName).Cast<string>().Order().ToArray();

            var ok = await Run(ca);
            Check(ok.Code == 200 && ok.Json().GetProperty("result").GetString() == "ok" && BackupNames.Manual.IsMatch(ok.Json().GetProperty("name").GetString()!) && ok.Json().GetProperty("bytes").GetInt64() > 0,
                "実 BackupRunner：手動の名前形式で検証済みのコピーを作る。実際：" + ok.Body);
            var name = ok.Json().GetProperty("name").GetString()!;
            var marker = Path.Combine(root, name, "verified.json");
            Check(Snapshots().SequenceEqual([name]) && File.Exists(marker) && File.Exists(Path.Combine(root, name, "database.sqlite")) && Directory.Exists(Path.Combine(root, name, "keys")), "コピーが1件でき、verified.json がある");
            using (var doc = JsonDocument.Parse(File.ReadAllBytes(marker)))
                Check(doc.RootElement.GetProperty("kind").GetString() == "manual" && doc.RootElement.GetProperty("migrations").GetArrayLength() > 0 && !File.ReadAllText(marker).Contains(admin.Id), "verified.json は kind=manual・migration記録あり・作成者を含まない");
            Check((await Audits(h)).Single().Detail == "ok" && File.Exists(Path.Combine(root, "backup-status.json")), "監査（ok）と状態ファイル（lastManual）が残る");

            // backup.lock を他が保持：busy（何も作らず、記録せず、クールダウンを消費しない）
            Eleven(h);
            using (var held = new FileStream(Path.Combine(root, "backup.lock"), new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None }))
            {
                var snapshot = await RoleChecks.All(h);
                var busy = await Run(ca);
                Check(busy.Code == 409 && Code(busy) == "busy" && Snapshots().SequenceEqual([name]) && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "backup.lock を他が保持していれば409 busy・何も作らず何も書かない。実際：" + busy.Body);
            }
            var again = await Run(ca);
            Check(again.Code == 200 && Snapshots().Length == 2 && (await Audits(h)).Count == 2, "busy はクールダウンを消費しない（直後に実行でき、コピーは2件）。実際：" + again.Body);

            // 保存先が無い：unavailable（503）。成功を装わず、コピーを作らない
            Eleven(h);
            var moved = root + "-gone"; Directory.Move(root, moved);
            try
            {
                var gone = await Run(ca);
                Check(gone.Code == 503 && Code(gone) == "unavailable" && gone.Json().GetProperty("state").GetString() == "failed" && !gone.Body.Contains(root), "保存先が無ければ503 unavailable（成功にしない・パスを出さない）。実際：" + gone.Body);
            }
            finally { Directory.Move(moved, root); }
            Check((await Audits(h)).Last().Detail == "unavailable" && Snapshots().Length == 2, "unavailable も結果の固定語で記録し、コピーは増えない");
            Check(!h.Logs.Text.Contains(root), "ログへバックアップ保存先のパスを出さない");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
