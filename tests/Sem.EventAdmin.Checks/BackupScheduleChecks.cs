#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 日次バックアップの実行時刻設定API（GET／POST /api/ui/admin/backup-schedule。設計書4章・13章-5。サーバーのみ・UI未接続）の検査。
/// 実HTTP経路・合成DB・偽の時計。テーブル全体の指紋（RoleChecks.All）で、変更された表を特定する。実バックアップ・実DBには触れない。
/// </summary>
static class BackupScheduleChecks
{
    const string Route = "/api/ui/admin/backup-schedule";
    const string Sentinel = "SENTINEL-BACKUP-SCHEDULE-8c41";
    const string Table = "BackupSchedules";

    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static Dictionary<string, object?> Req(long expected, int minutes, string? op = null) =>
        new() { ["operationId"] = op ?? Guid.NewGuid().ToString(), ["expectedVersion"] = expected, ["timeOfDayMinutesJst"] = minutes };
    static string Raw(string op, string expected, string minutes) => "{\"operationId\":\"" + op + "\",\"expectedVersion\":" + expected + ",\"timeOfDayMinutesJst\":" + minutes + "}";
    static string Tables(params string[] names) => string.Join(",", names.OrderBy(x => x));
    static string View(Resp r) => $"{r.Json().GetProperty("timeOfDayMinutesJst").GetInt32()}:{r.Json().GetProperty("version").GetInt64()}";

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunRollbackAsync();
        await RunLimitsAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "bs-admin"); var admin2 = await RoleChecks.Admin(h, "bs-admin2");
        var general = await h.SeedUser("bs-general"); var manager = await h.SeedUser("bs-manager");
        var anon = h.NewClient();
        var (ca, _) = await h.Login(admin); var (cb, _) = await h.Login(admin2); var (cg, _) = await h.Login(general); var (cm, _) = await h.Login(manager);
        var presets = (await ca.Get("/api/ui/event-creation/editor")).Json();
        var created = await ca.Post("/api/ui/events", new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "バックアップ時刻検査イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        Check(created.Code == 200, "（前提）イベントの作成");
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = created.Json().GetProperty("id").GetString()!, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });

        // ---- 認可：未認証401・限定Cookie403・失効/停止/Stamp変更401・一般/担当管理者/降格後は403。拒否では何も書かない ------------------
        Check((await anon.Get(Route)).Code == 401 && (await anon.Post(Route, Req(0, 210))).Code == 401, "未認証は読取・変更とも401");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{admin.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            limited.ResetCsrf();
            Check((await limited.Get(Route)).Code == 403 && (await limited.Post(Route, Req(0, 210))).Code == 403, $"限定Cookie（{scheme}）は読取・変更とも403");
        }
        var revokedSeed = await RoleChecks.Admin(h, "bs-revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = Sem.Authentication.AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        Check((await revoked.Get(Route)).Code == 401 && (await revoked.Post(Route, Req(0, 210))).Code == 401, "失効後は401");
        var stamped = await RoleChecks.Admin(h, "bs-stamp"); var (stampedClient, _) = await h.Login(stamped);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamped.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        Check((await stampedClient.Get(Route)).Code == 401 && (await stampedClient.Post(Route, Req(0, 210))).Code == 401, "SecurityStamp変更後は401");
        var disabled = await RoleChecks.Admin(h, "bs-disabled"); var (disabledClient, _) = await h.Login(disabled);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == disabled.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        Check((await disabledClient.Get(Route)).Code == 401 && (await disabledClient.Post(Route, Req(0, 210))).Code == 401, "停止中の利用者は401");
        var demoted = await RoleChecks.Admin(h, "bs-demoted"); var (demotedClient, _) = await h.Login(demoted);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == demoted.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        var snapshot = await RoleChecks.All(h);
        var forbidden = new List<Resp>();
        foreach (var (who, c) in new[] { ("一般", cg), ("担当管理者", cm), ("降格後", demotedClient) })
        {
            var g = await c.Get(Route); var p = await c.Post(Route, Req(0, 210));
            var bad = await c.Post(Route, new { bad = 1 }); var empty = await c.Send(HttpMethod.Post, Route, "{}");
            Check(g.Code == 403 && p.Code == 403 && bad.Code == 403 && empty.Code == 403, $"{who}は読取・変更とも403（入力検査の結果（400）を返さない）。実際：{g.Code},{p.Code},{bad.Code},{empty.Code}");
            forbidden.AddRange([g, p, bad, empty]);
        }
        Check(forbidden.All(x => x.Body == forbidden[0].Body) && !forbidden.Any(x => x.Body.Contains("timeOfDay") || x.Body.Contains("version")), "403の本文は同一で、設定値を含まない");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では何も書かない");

        // ---- 読取：行なしは既定の03:30（210分）・版0・isDefault ----------------------------------------------------------------------
        var r0 = await ca.Get(Route);
        Check(r0.Code == 200 && View(r0) == "210:0" && r0.Json().GetProperty("isDefault").GetBoolean() && r0.Json().GetProperty("updatedAt").ValueKind == JsonValueKind.Null &&
              r0.Json().GetProperty("defaultTimeOfDayMinutesJst").GetInt32() == 210 && BackupScheduleRules.DefaultMinutes == 210,
              "行なしは 03:30 JST（210分）・版0・isDefault・updatedAt=null");
        Check(r0.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["defaultTimeOfDayMinutesJst", "isDefault", "timeOfDayMinutesJst", "updatedAt", "version"]), "応答のキーは固定（変更者・利用者IDを含まない）");
        Check((await ca.Get(Route + "?x=1")).Code == 400 && (await ca.Get(Route)).Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase), "GETのクエリ文字列は400・応答はno-store");

        // ---- 入力検査：時刻の範囲・形式。拒否では何も書かない・入力を応答へ反映しない -----------------------------------------------------
        snapshot = await RoleChecks.All(h);
        string Op() => Guid.NewGuid().ToString();
        var bad400 = new (string Label, Resp R, string Expect)[]
        {
            ("時刻が-1", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "0", "-1")), "timeOfDayMinutesJst"), ("時刻が1440", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "0", "1440")), "timeOfDayMinutesJst"),
            ("時刻が小数", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "0", "210.5")), "timeOfDayMinutesJst"), ("時刻が小数表記の整数値", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "0", "210.0")), "timeOfDayMinutesJst"),
            ("時刻が指数表記", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "0", "2e2")), "timeOfDayMinutesJst"), ("時刻が文字列", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "0", "\"03:30\"")), "timeOfDayMinutesJst"),
            ("時刻が数字の文字列", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "0", "\"210\"")), "timeOfDayMinutesJst"), ("時刻が真偽値", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "0", "true")), "timeOfDayMinutesJst"),
            ("時刻がnull", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "0", "null")), "timeOfDayMinutesJst"), ("時刻が桁あふれ", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "0", "99999999999999999999")), "timeOfDayMinutesJst"),
            ("時刻が配列", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "0", "[210]")), "timeOfDayMinutesJst"),
            ("operationIdが不正", await ca.Post(Route, Req(0, 210, "not-a-guid-" + Sentinel)), "operationId"), ("operationIdが空GUID", await ca.Post(Route, Req(0, 210, Guid.Empty.ToString())), "operationId"),
            ("operationIdが数値", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":1,\"expectedVersion\":0,\"timeOfDayMinutesJst\":210}"), "operationId"),
            ("expectedVersionが負", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "-1", "210")), "expectedVersion"), ("expectedVersionが小数", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "0.5", "210")), "expectedVersion"),
            ("expectedVersionが文字列", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "\"0\"", "210")), "expectedVersion"), ("expectedVersionが上限超", await ca.Send(HttpMethod.Post, Route, Raw(Op(), "9007199254740993", "210")), "expectedVersion"),
            ("余分な項目", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":\"" + Op() + "\",\"expectedVersion\":0,\"timeOfDayMinutesJst\":210,\"x\":\"" + Sentinel + "\"}"), "body"),
            ("時刻の欠落", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":\"" + Op() + "\",\"expectedVersion\":0}"), "body"),
            ("別名の項目（hour・minute）", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":\"" + Op() + "\",\"expectedVersion\":0,\"hour\":3,\"minute\":30}"), "body"),
            ("重複した項目", await ca.Send(HttpMethod.Post, Route, "{\"operationId\":\"" + Op() + "\",\"expectedVersion\":0,\"timeOfDayMinutesJst\":210,\"timeOfDayMinutesJst\":211}"), "body"),
            ("本文が配列", await ca.Send(HttpMethod.Post, Route, "[]"), "body"), ("本文がJSONでない", await ca.Send(HttpMethod.Post, Route, "{"), "body")
        };
        foreach (var (label, r, expect) in bad400) Check(r.Code == 400 && Code(r) == expect, $"{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        Check(bad400.All(x => !x.R.Body.Contains(Sentinel) && !x.R.Body.Contains("not-a-guid") && x.R.Json().EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["code", "error"])), "400の応答は固定語だけで入力値を出さない");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "入力の拒否では何も書かない");

        // ---- 範囲の両端（0:00 と 23:59）・行なし→版1・更新→版2 ----------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var opFirst = Op();
        var first = await ca.Post(Route, Req(0, 0, opFirst));
        Check(first.Code == 200 && View(first) == "0:1" && !first.Json().GetProperty("isDefault").GetBoolean() && first.Json().GetProperty("updatedAt").GetInt64() == h.Clock.Now.ToUnixTimeSeconds(),
            "行なし→00:00 は版1（isDefault=false・updatedAt は保存時刻）。実際：" + first.Body);
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Tables("Audits", Table), "初回保存で変わる表は BackupSchedules と Audits だけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        Check(View(await cb.Get(Route)) == "0:1", "読取は保存後の値（別の管理者にも同じ）");
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        snapshot = await RoleChecks.All(h);
        var second = await cb.Post(Route, Req(1, 1439));
        Check(second.Code == 200 && View(second) == "1439:2" && second.Json().GetProperty("updatedAt").GetInt64() == h.Clock.Now.ToUnixTimeSeconds() && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Tables("Audits", Table),
            "00:00→23:59 は版2（別の管理者でも可。updatedAt が進む）");
        var set415 = await ca.Post(Route, Req(2, 4 * 60 + 15));
        Check(set415.Code == 200 && View(set415) == "255:3" && View(await ca.Get(Route)) == "255:3", "04:15（255分）へ。版3");
        var row = await h.Db(d => d.BackupSchedules.AsNoTracking().ToListAsync());
        Check(row.Count == 1 && row[0].Id == 1 && row[0].TimeOfDayMinutesJst == 255 && row[0].Version == 3 && row[0].UpdatedBy == admin.Id && row[0].UpdatedAt == h.Clock.Now.ToUnixTimeSeconds(), "表は Id=1 の1行・最後の変更者と時刻を保持（利用者IDは表だけ）");

        // ---- 版の競合：不一致は409 version（現在値を返さない・何も書かない）------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var stale = await ca.Post(Route, Req(2, 100)); var ahead = await ca.Post(Route, Req(9, 100)); var zero = await ca.Post(Route, Req(0, 100));
        Check(stale.Code == 409 && Code(stale) == "version" && ahead.Code == 409 && Code(ahead) == "version" && zero.Code == 409 && Code(zero) == "version", "expectedVersion の不一致（古い・先・行ありでの0）は409 version");
        Check(stale.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["code", "error"]) && !stale.Body.Contains("255") && !stale.Body.Contains("timeOfDay"), "409は現在値を返さない（再読込を促す）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "409では何も書かない（監査も残さない）");

        // ---- 冪等：同じ操作者・同じ内容の再送は現在の状態。内容違い・別操作者は409 operationId -----------------------------------------
        var opIdem = Op();
        var firstIdem = await ca.Post(Route, Req(3, 300, opIdem));
        Check(firstIdem.Code == 200 && View(firstIdem) == "300:4", "（前提）05:00（300分）へ。版4");
        snapshot = await RoleChecks.All(h);
        var replay = await ca.Post(Route, Req(3, 300, opIdem));
        Check(replay.Code == 200 && replay.Body == firstIdem.Body && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "同じ操作番号・同じ内容の再送は同じ結果で何も書かない（版は進まない）");
        var later = await cb.Post(Route, Req(4, 330));
        Check(later.Code == 200 && View(later) == "330:5", "（前提）別の管理者が版5へ");
        snapshot = await RoleChecks.All(h);
        var replayLater = await ca.Post(Route, Req(3, 300, opIdem));
        Check(replayLater.Code == 200 && View(replayLater) == "330:5" && View(await ca.Get(Route)) == "330:5" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "後で他の変更があっても再送は再適用せず、何も書かない（現在の状態を返す）");
        var diffTime = await ca.Post(Route, Req(3, 301, opIdem)); var diffVersion = await ca.Post(Route, Req(5, 300, opIdem)); var otherActor = await cb.Post(Route, Req(3, 300, opIdem));
        Check(diffTime.Code == 409 && Code(diffTime) == "operationId" && diffVersion.Code == 409 && Code(diffVersion) == "operationId", "同じ操作者の同じ操作番号で内容違いは409 operationId");
        // 冪等の照合は操作者ごと（サイト設定と同じ）。別の管理者の同じ操作番号は別の操作で、版が古ければ通常どおり409 version（他人の操作を再送として扱わない・保存済みの結果を渡さない）。
        Check(otherActor.Code == 409 && Code(otherActor) == "version" && !otherActor.Body.Contains(admin.Id) && !otherActor.Body.Contains(opIdem) && !diffTime.Body.Contains(opIdem) && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "別操作者の同じ操作番号は再送として扱わず（409 version）、何も書かず、操作者・操作番号を返さない");

        // ---- 並列：同じ expectedVersion の同時実行は片方だけ成功 -----------------------------------------------------------------------
        var verBefore = (await ca.Get(Route)).Json().GetProperty("version").GetInt64();
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? ca : cb).Post(Route, Req(verBefore, 600 + i))));
        var after = (await ca.Get(Route)).Json();
        Check(results.Count(r => r.Code == 200) == 1 && results.Count(r => r.Code == 409 && Code(r) == "version") == 19 && after.GetProperty("version").GetInt64() == verBefore + 1,
            "20並列（同じ expectedVersion）で成功1件・残り19件は409 version・版は+1だけ。実際：" + string.Join(",", results.Select(r => r.Code)));
        var winner = results.Single(r => r.Code == 200).Json().GetProperty("timeOfDayMinutesJst").GetInt32();
        Check(after.GetProperty("timeOfDayMinutesJst").GetInt32() == winner, "保存された時刻は成功した1件のもの");
        var sameOp = Op(); var verNow = after.GetProperty("version").GetInt64();
        var results2 = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => (i % 2 == 0 ? ca : cb).Post(Route, Req(verNow, 700, sameOp))));
        Check(results2.Count(r => r.Code == 200) == 5 && results2.Count(r => r.Code == 409 && Code(r) == "version") == 5 && (await ca.Get(Route)).Json().GetProperty("version").GetInt64() == verNow + 1,
            "同じ操作番号の並列は、同じ操作者の再送だけ成功（5件）・別操作者は別の操作として版の競合409 version・版は+1だけ。実際：" + string.Join(",", results2.Select(r => r.Code)));

        // ---- 監査：BackupScheduleChanged・EntityId=backup・Detail は時刻の前後だけ -------------------------------------------------------
        var audits = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == "BackupScheduleChanged").OrderBy(x => x.At).ThenBy(x => x.Detail).ToListAsync());
        Check(audits.All(x => AuditState.Parse(x.BeforeState)?.Count == 1 && AuditState.Parse(x.AfterState)?.Count == 1), "自動バックアップ時刻の前後が状態データに残る");
        var versionNow = (await ca.Get(Route)).Json().GetProperty("version").GetInt64();
        Check(audits.Count == versionNow && audits.All(x => x.EntityId == "backup" && x.Id.StartsWith("bks:") && x.Detail is { Length: > 0 and <= 1000 } && x.Detail.EndsWith("（JST）") && x.ActorId is not "" && x.Id.Length <= 100),
            "監査は版の数（保存の成功ごと）だけ・EntityId=backup・Id は bks:。実際：" + audits.Count + "/" + versionNow);
        Check(audits.Any(x => x.Detail == "03:30→00:00（JST）" && x.ActorId == admin.Id) && audits.Any(x => x.Detail == "00:00→23:59（JST）" && x.ActorId == admin2.Id) && audits.Any(x => x.Detail == "23:59→04:15（JST）") && audits.Any(x => x.Detail == "04:15→05:00（JST）"),
            "Detail は「前→後（JST）」（行なしの前は既定の03:30）。操作者は ActorId に残る。実際：" + string.Join(" / ", audits.Select(x => x.Detail)));
        var auditText = string.Join("\n", audits.Select(x => x.Detail + "|" + x.EntityId));
        Check(!auditText.Contains(Sentinel) && !auditText.Contains(admin.Id) && !auditText.Contains(admin.Id[..Math.Min(8, admin.Id.Length)] + "@") && !auditText.Contains("@") && !auditText.Contains(opIdem), "Detail に利用者ID・メール・操作番号を含めない");
        var apiAudit = await ca.Get($"/api/ui/events/{created.Json().GetProperty("id").GetString()}/audit");
        Check(apiAudit.Code == 200 && !apiAudit.Body.Contains("BackupScheduleChanged"), "イベント別の監査ログには混ざらない（EntityId がイベントではない）");
        // 同値の保存（後が前と同じ）：保存は成功し版が進み、Detail は同じ時刻の前後
        var curr = (await ca.Get(Route)).Json();
        var sameValue = await ca.Post(Route, Req(curr.GetProperty("version").GetInt64(), curr.GetProperty("timeOfDayMinutesJst").GetInt32()));
        Check(sameValue.Code == 200 && Ver(sameValue) == curr.GetProperty("version").GetInt64() + 1, "同じ時刻の保存も成功する（版が進み、監査を残す）");

        // ---- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method・no-store・ログ -------------------------------------------------
        var (cd, _) = await h.Login(admin);
        string Json() => JsonSerializer.Serialize(Req(cd.Get(Route).GetAwaiter().GetResult().Json().GetProperty("version").GetInt64(), 120));
        snapshot = await RoleChecks.All(h);
        Check((await cd.Send(HttpMethod.Post, Route, Json(), csrfHeader: false)).Code == 400, "CSRFヘッダー無しは400");
        Check((await cd.Send(HttpMethod.Post, Route, Json(), csrfOverride: "bad-token")).Code == 400, "不正なCSRFトークンは400");
        Check((await cd.Send(HttpMethod.Post, Route, Json(), origin: "https://evil.invalid")).Code == 403, "別Originは403");
        Check((await cd.Send(HttpMethod.Post, Route, Json(), sendOrigin: false)).Code == 403, "Origin無しは403");
        Check((await cd.Send(HttpMethod.Post, Route + "?x=1", Json())).Code == 400, "クエリ文字列は400");
        Check((await cd.Send(HttpMethod.Post, Route, Json(), contentType: "text/plain")).Code == 415, "Content-Typeがjsonでなければ415");
        Check(BackupScheduleEndpoints.BodyLimit == 1024 && (await cd.Send(HttpMethod.Post, Route, new string('x', BackupScheduleEndpoints.BodyLimit + 1))).Code == 413, "本文上限（1KiB）超は413");
        Check((await cd.Send(HttpMethod.Put, Route, Json())).Code == 405 && (await cd.Send(HttpMethod.Delete, Route, sendOrigin: true)).Code == 405, "許可されないmethodは405");
        Check((await cd.Http.PostAsync(Route, null)).Headers.CacheControl?.NoStore == true, "応答はno-store（拒否応答も）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "境界での拒否では何も書かない");
        var logOp = Op(); var logCur = (await ca.Get(Route)).Json();
        Check((await ca.Post(Route, Req(logCur.GetProperty("version").GetInt64(), 90, logOp))).Code == 200, "（前提）ログ確認用の変更");
        Check(!h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("synthetic-failure") && !h.Logs.Text.Contains(logOp) && !h.Logs.Text.Contains(opIdem), "ログへ入力値（操作番号・値）を出さない");

        // demoに存在しないこと（登録は MapSemEventCreation 経由だけ・Program.cs に現れない）は静的検査（scripts/authentication-source-checks.py）で確認する。
    }

    static long Ver(Resp r) => r.Json().GetProperty("version").GetInt64();

    // 途中失敗の巻き戻し（トリガー注入）。行なし（INSERT）と行あり（UPDATE）。
    static async Task RunRollbackAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "bsr-admin"); var (c, _) = await h.Login(admin);
        async Task Trigger(string table, string kind, string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE {kind} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));

        foreach (var (table, kind, name) in new[] { ("Audits", "INSERT", "bs_fail_audit_insert"), (Table, "INSERT", "bs_fail_sched_insert") })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, kind, name);
            var failed = await c.Post(Route, Req(0, 100));
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", $"行なしで{table}の{kind}が失敗すると500で全テーブル不変");
            Check(!failed.Body.Contains("synthetic-failure") && failed.Json().GetProperty("error").GetString() == "保存できませんでした。時間をおいて再度お試しください。", "失敗の応答は固定文言で、例外本文を出さない");
            await Drop(name);
        }
        Check(View(await c.Post(Route, Req(0, 100))) == "100:1", "失敗は記録を残さず、同じ操作を保存し直せる");
        foreach (var (table, kind, name) in new[] { (Table, "UPDATE", "bs_fail_sched_update"), ("Audits", "INSERT", "bs_fail_audit_insert2") })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, kind, name);
            var failed = await c.Post(Route, Req(1, 200));
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", $"行ありで{table}の{kind}が失敗すると500で全テーブル不変（更新済みの時刻も巻き戻す）");
            await Drop(name);
        }
        var ok = await c.Post(Route, Req(1, 200));
        Check(ok.Code == 200 && View(ok) == "200:2", "失敗後に同じ版で保存し直せる（版は1つしか進まない）");
        // DBが壊れた値を持っていても（CHECKを迂回して書かれた範囲外の値）、読取は500にせず検査で落とさない…ではなく、CHECKが書込みを拒否することを確認する。
        var badWrite = await h.Db(async d => { try { await d.Database.ExecuteSqlRawAsync("UPDATE BackupSchedules SET TimeOfDayMinutesJst=1440 WHERE Id=1"); return false; } catch (Exception) { return true; } });
        Check(badWrite && View(await c.Get(Route)) == "200:2", "DBのCHECK制約が範囲外の時刻の書込みを拒否する（APIの検査と二重）");
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.BackupScheduleUserPermitLimit = 3))
        {
            var a = await RoleChecks.Admin(limited, "bsl-a"); var b = await RoleChecks.Admin(limited, "bsl-b");
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Route, Req(i, 100 + i))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の流量制限（変更。上限を超えると429）。実際：" + string.Join(",", codes));
            Check((await c2.Post(Route, Req(3, 50))).Code == 200, "別の利用者の枠は独立");
            var reads = new List<int>();
            for (var i = 0; i < 5; i++) reads.Add((await c2.Get(Route)).Code);
            Check(reads.Take(3).All(x => x == 200) && reads.Skip(3).All(x => x == 429), "読取にもユーザー別の流量制限（変更とは別の枠）。実際：" + string.Join(",", reads));
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Post(Route, Req(4, 10))).Code == 200, "窓が過ぎれば再び通る");
            Check(new EventAdminOptions().BackupScheduleUserPermitLimit == 30 && new EventAdminOptions().Window == TimeSpan.FromMinutes(1), "既定は30回/分（暫定値）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 3))
        {
            var a = await RoleChecks.Admin(limited, "bsl-ip"); var (c, _) = await limited.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Route, Req(i, 100 + i))).Code);
            Check(codes[0] == 200 && codes.Count(x => x == 429) >= 1, "IP別の流量制限（既存の sem-event-admin）。実際：" + string.Join(",", codes));
        }
    }
}
