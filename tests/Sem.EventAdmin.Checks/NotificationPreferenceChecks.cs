#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 本人の通知オプトアウトの保存API（POST /api/ui/notification-preferences）と読取（GET /api/ui/notifications の manualPush／dailyDigest）の検査。
/// 実HTTP経路・合成DB・偽の時計。テーブル全体の指紋（RoleChecks.All）で変更された表を特定する。配信への反映は tests/Sem.Notification.Checks（WorkerChecks／DailyDigestChecks）。
/// </summary>
static class NotificationPreferenceChecks
{
    const string Route = "/api/ui/notification-preferences", Read = "/api/ui/notifications";
    const string Sentinel = "SENTINEL-NOTIFICATION-PREFERENCE-9b21";
    const string Prefs = "UserNotificationPreferences";

    static Dictionary<string, object?> Req(long expected, bool push, bool digest) =>
        new() { ["expectedVersion"] = expected, ["manualPushOptedOut"] = push, ["dailyDigestOptedOut"] = digest };
    static string Raw(string expected, string push, string digest) => "{\"expectedVersion\":" + expected + ",\"manualPushOptedOut\":" + push + ",\"dailyDigestOptedOut\":" + digest + "}";
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static string Tables(params string[] names) => string.Join(",", names.OrderBy(x => x));
    // 読取の manualPush／dailyDigest を "push:version/digest" で表す（dailyDigest が null なら "-"）。
    static async Task<string> Seen(Client c)
    {
        var j = (await c.Get(Read)).Json();
        var dd = j.GetProperty("dailyDigest");
        return $"{j.GetProperty("manualPush").GetProperty("optedOut").GetBoolean()}:{j.GetProperty("manualPush").GetProperty("version").GetInt64()}/{(dd.ValueKind == JsonValueKind.Null ? "-" : dd.GetProperty("optedOut").GetBoolean().ToString())}";
    }

    public static async Task RunAsync()
    {
        await RunMainAsync();
        await RunMailAsync();
        await RunRollbackAsync();
        await RunLimitsAsync();
    }

    static async Task RunMainAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "np-admin"); var general = await h.SeedUser("np-general"); var manager = await h.SeedUser("np-manager");
        var anon = h.NewClient();
        var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general); var (cm, _) = await h.Login(manager);
        // 担当管理者（全体管理者ではない）を用意する。
        var presets = (await ca.Get("/api/ui/event-creation/editor")).Json();
        var created = await ca.Post("/api/ui/events", new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = "通知オプトアウト検査イベント", ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        Check(created.Code == 200, "（前提）イベントの作成");
        var eventId = created.Json().GetProperty("id").GetString()!;
        await h.Db(async d => { d.EventAdmins.Add(new EventAdmin { EventId = eventId, UserId = manager.Id, GrantedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });

        // ---- 認可：未認証401・限定Cookie403・失効/停止/Stamp変更401。拒否では何も書かない -------------------------------------------
        var revokedSeed = await h.SeedUser("np-revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        var stamped = await h.SeedUser("np-stamp"); var (stampedClient, _) = await h.Login(stamped);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamped.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        var disabled = await h.SeedUser("np-disabled"); var (disabledClient, _) = await h.Login(disabled);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == disabled.Id); u.Enabled = false; await d.SaveChangesAsync(); });
        var snapshot = await RoleChecks.All(h);
        Check((await anon.Post(Route, Req(0, true, false))).Code == 401, "未認証は401");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{general.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            limited.ResetCsrf();
            Check((await limited.Post(Route, Req(0, true, false))).Code == 403, $"限定Cookie（{scheme}）は403");
        }
        Check((await revoked.Post(Route, Req(0, true, false))).Code == 401, "失効後は401");
        Check((await stampedClient.Post(Route, Req(0, true, false))).Code == 401, "SecurityStamp変更後は401");
        Check((await disabledClient.Post(Route, Req(0, true, false))).Code == 401, "停止中の利用者は401");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では何も書かない");
        Check((await anon.Get(Read)).Code == 401, "読取も未認証は401");

        // ---- 読取：行なしは両方受け取る（版0）。dailyDigest は全体管理者・担当管理者だけ（一般は null）------------------------------------
        var r0 = await cg.Get(Read);
        Check(r0.Code == 200 && r0.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["actorId", "dailyDigest", "events", "manualMail", "manualPush", "selected", "siteName"]) && !r0.Json().GetProperty("manualMail").GetBoolean() &&
              r0.Json().GetProperty("manualPush").EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["optedOut", "version"]), "読取のキーに manualPush{optedOut,version}・dailyDigest を含む");
        Check(await Seen(cg) == "False:0/-" && await Seen(ca) == "False:0/False" && await Seen(cm) == "False:0/False", "行なしは両方受け取る（版0）。一般は dailyDigest=null、全体管理者・担当管理者は表示対象");

        // ---- 入力検査：拒否では何も書かない・入力を応答へ反映しない -------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var bad400 = new (string Label, Resp R, string Expect)[]
        {
            ("expectedVersionが負", await cg.Send(HttpMethod.Post, Route, Raw("-1", "true", "false")), "expectedVersion"), ("expectedVersionが小数", await cg.Send(HttpMethod.Post, Route, Raw("0.5", "true", "false")), "expectedVersion"),
            ("expectedVersionが文字列", await cg.Send(HttpMethod.Post, Route, Raw("\"0\"", "true", "false")), "expectedVersion"), ("expectedVersionが上限超", await cg.Send(HttpMethod.Post, Route, Raw("9007199254740993", "true", "false")), "expectedVersion"),
            ("manualPushOptedOutが文字列", await cg.Send(HttpMethod.Post, Route, Raw("0", "\"true\"", "false")), "manualPushOptedOut"), ("manualPushOptedOutが数値", await cg.Send(HttpMethod.Post, Route, Raw("0", "1", "false")), "manualPushOptedOut"),
            ("dailyDigestOptedOutがnull", await cg.Send(HttpMethod.Post, Route, Raw("0", "true", "null")), "dailyDigestOptedOut"),
            ("余分な項目", await cg.Send(HttpMethod.Post, Route, "{\"expectedVersion\":0,\"manualPushOptedOut\":true,\"dailyDigestOptedOut\":false,\"x\":\"" + Sentinel + "\"}"), "body"),
            ("項目の欠落", await cg.Send(HttpMethod.Post, Route, "{\"expectedVersion\":0,\"manualPushOptedOut\":true}"), "body"),
            ("重複した項目", await cg.Send(HttpMethod.Post, Route, "{\"expectedVersion\":0,\"manualPushOptedOut\":true,\"manualPushOptedOut\":false,\"dailyDigestOptedOut\":false}"), "body"),
            ("本文が配列", await cg.Send(HttpMethod.Post, Route, "[]"), "body"), ("本文がJSONでない", await cg.Send(HttpMethod.Post, Route, "{"), "body")
        };
        foreach (var (label, r, expect) in bad400) Check(r.Code == 400 && Code(r) == expect, $"{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        Check(bad400.All(x => !x.R.Body.Contains(Sentinel)), "400の応答へ入力値を出さない");
        Check((await cg.Send(HttpMethod.Post, Route + "?x=1", "{}")).Code == 400, "クエリ文字列は400");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "入力の拒否では何も書かない");

        // ---- 行なしの初回作成（expectedVersion=0 → 版1）。監査は kind + self だけ -----------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var first = await cg.Post(Route, Req(0, true, false));
        Check(first.Code == 200 && first.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase) &&
              first.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["dailyDigest", "manualMail", "manualPush"]) && !first.Json().GetProperty("manualMail").GetBoolean() && first.Json().GetProperty("manualPush").GetProperty("optedOut").GetBoolean() &&
              first.Json().GetProperty("manualPush").GetProperty("version").GetInt64() == 1 && first.Json().GetProperty("dailyDigest").ValueKind == JsonValueKind.Null, "行なしの初回作成は版1・no-store。一般の dailyDigest は null");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Tables("Audits", Prefs), "初回作成で変わる表は監査と本人の設定行だけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        var audit = await h.Db(d => d.Audits.AsNoTracking().SingleAsync(a => a.Action == NotificationPreferenceService.ChangedAction));
        Check(audit.ActorId == general.Id && audit.EntityId == "self" && audit.Id.StartsWith("unp:") && !audit.Id.Contains(general.Id), "監査は kind と self だけ（設定値・個人情報なし）");
        var row = await h.Db(d => d.Set<UserNotificationPreference>().AsNoTracking().SingleAsync(p => p.UserId == general.Id));
        Check(row.ManualPushOptedOut && !row.DailyDigestOptedOut && row.Version == 1 && row.ChangedAt == h.Clock.Now.ToUnixTimeSeconds(), "保存値・版・変更時刻（TimeProvider）");
        Check(await Seen(cg) == "True:1/-", "読取へ反映（版1）");

        // ---- 競合：期待版が違えば409 version・何も書かない。成功の再送（同じ期待版）も409（現在の版へ追随）------------------------------------
        snapshot = await RoleChecks.All(h);
        var stale = await cg.Post(Route, Req(0, false, false)); var ahead = await cg.Post(Route, Req(5, false, false));
        Check(stale.Code == 409 && Code(stale) == "version" && ahead.Code == 409 && Code(ahead) == "version" && !stale.Body.Contains("optedOut") && !stale.Body.Contains("version\":1"), "古い版・先の版は409 version（現在値は返さない）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "" && await Seen(cg) == "True:1/-", "競合では何も書かない");

        // ---- 更新：版+1。同じ値でも版を進める。他人の行は変えない ------------------------------------------------------------------
        var second = await cg.Post(Route, Req(1, false, false));
        Check(second.Code == 200 && !second.Json().GetProperty("manualPush").GetProperty("optedOut").GetBoolean() && second.Json().GetProperty("manualPush").GetProperty("version").GetInt64() == 2 && await Seen(cg) == "False:2/-", "更新は版+1（受け取りへ戻せる）");
        Check(await h.Db(d => d.Set<UserNotificationPreference>().CountAsync()) == 1 && await Seen(ca) == "False:0/False", "他の利用者の行は作られず・変わらない");

        // ---- 日次ダイジェスト：全体管理者・担当管理者は変更できる。一般が送った値は保存されない（保存済みの値を保つ）-------------------------------
        var adminSave = await ca.Post(Route, Req(0, false, true));
        Check(adminSave.Code == 200 && adminSave.Json().GetProperty("dailyDigest").GetProperty("optedOut").GetBoolean() && await Seen(ca) == "False:1/True", "全体管理者は日次ダイジェストをオプトアウトできる（任意通知Pushは別項目）");
        var managerSave = await cm.Post(Route, Req(0, true, true));
        Check(managerSave.Code == 200 && await Seen(cm) == "True:1/True", "担当管理者も日次ダイジェストをオプトアウトできる");
        var generalDigest = await cg.Post(Route, Req(2, false, true));
        var generalRow = await h.Db(d => d.Set<UserNotificationPreference>().AsNoTracking().SingleAsync(p => p.UserId == general.Id));
        Check(generalDigest.Code == 200 && generalDigest.Json().GetProperty("dailyDigest").ValueKind == JsonValueKind.Null && !generalRow.DailyDigestOptedOut && generalRow.Version == 3, "一般が送った日次ダイジェストの値は保存しない（応答にも出さない）");
        // 降格後は項目を出さないが、保存済みの値は保つ。
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == admin.Id); u.IsAdmin = false; await d.SaveChangesAsync(); });
        Check(await Seen(ca) == "False:1/-", "降格後は dailyDigest を出さない");
        var demotedSave = await ca.Post(Route, Req(1, true, false));
        var demotedRow = await h.Db(d => d.Set<UserNotificationPreference>().AsNoTracking().SingleAsync(p => p.UserId == admin.Id));
        Check(demotedSave.Code == 200 && demotedRow.DailyDigestOptedOut && demotedRow.ManualPushOptedOut, "降格後の保存は日次ダイジェストの保存済みの値を保ち、任意通知Pushだけ更新する");

        // ---- 並列：同じ期待版の同時保存は1つだけ成功（他は409）------------------------------------------------------------------------
        var racer = await h.SeedUser("np-racer"); var (cr, _) = await h.Login(racer);
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => cr.Post(Route, Req(0, i % 2 == 0, false))));
        Check(results.Count(x => x.Code == 200) == 1 && results.Count(x => x.Code == 409) == 5 && await h.Db(d => d.Set<UserNotificationPreference>().CountAsync(p => p.UserId == racer.Id)) == 1, "同じ期待版の同時保存は1つだけ成功し、他は409（行は1つ）。実際：" + string.Join(",", results.Select(x => x.Code)));
        Check(!h.Logs.Text.Contains(Sentinel), "ログへ入力値を出さない");
    }

    // 途中失敗の巻き戻し（トリガー注入）。行なし（INSERT）と行あり（UPDATE）。
    // ---- T58 PR-2：任意通知メールの受け取り（manualMail。既定 false・任意の4項目目・省略は据え置き）--------------------------------------
    static string RawMail(string expected, string mail) => "{\"expectedVersion\":" + expected + ",\"manualPushOptedOut\":false,\"dailyDigestOptedOut\":false,\"manualMail\":" + mail + "}";
    static Dictionary<string, object?> ReqMail(long expected, bool push, bool digest, bool mail) { var d = Req(expected, push, digest); d["manualMail"] = mail; return d; }
    static async Task<bool> MailRead(Client c) => (await c.Get(Read)).Json().GetProperty("manualMail").GetBoolean();
    static async Task<bool?> MailRow(Harness h, string userId) =>
        (await h.Db(d => d.Set<UserNotificationPreference>().AsNoTracking().Where(p => p.UserId == userId).Select(p => (bool?)p.ManualMailOptedIn).SingleOrDefaultAsync()));

    static async Task RunMailAsync()
    {
        await using var h = await Harness.StartAsync();
        var a = await h.SeedUser("nm-a"); var b = await h.SeedUser("nm-b");
        var (ca, _) = await h.Login(a); var (cb, _) = await h.Login(b);

        // 既定：行なしは false。読取に出る。
        Check(!await MailRead(ca) && await MailRow(h, a.Id) is null, "（メール）行なしの既定は manualMail=false");
        // 旧形式（3項目）の初回保存：行が作られ、ManualMailOptedIn は false のまま。
        var legacy = await ca.Post(Route, Req(0, true, false));
        Check(legacy.Code == 200 && !legacy.Json().GetProperty("manualMail").GetBoolean() && await MailRow(h, a.Id) == false && !await MailRead(ca), "（メール）旧形式の初回保存は manualMail=false（既定オフ）");

        // 保存して true（版+1・応答と読取に反映）。
        var on = await ca.Post(Route, ReqMail(1, true, false, true));
        Check(on.Code == 200 && on.Json().GetProperty("manualMail").GetBoolean() && on.Json().GetProperty("manualPush").GetProperty("version").GetInt64() == 2 && await MailRow(h, a.Id) == true && await MailRead(ca), "（メール）manualMail:true を保存でき、版+1・読取へ反映");

        // 旧形式（3項目だけ）で保存しても manualMail は変わらない（Push側は変わる）。
        var legacy2 = await ca.Post(Route, Req(2, false, false));
        var row = await h.Db(d => d.Set<UserNotificationPreference>().AsNoTracking().SingleAsync(p => p.UserId == a.Id));
        Check(legacy2.Code == 200 && legacy2.Json().GetProperty("manualMail").GetBoolean() && row.ManualMailOptedIn && !row.ManualPushOptedOut && row.Version == 3 && await MailRead(ca), "（メール）旧形式（3項目）の保存は manualMail を変えない（省略＝据え置き）");

        // 明示の false で戻せる。他の項目を同時に変えても独立。
        var off = await ca.Post(Route, ReqMail(3, true, false, false));
        Check(off.Code == 200 && !off.Json().GetProperty("manualMail").GetBoolean() && await MailRow(h, a.Id) == false && !await MailRead(ca), "（メール）manualMail:false で戻せる");
        // メールを true にしても Push・日次の値は保存した値のまま。
        var push = await h.Db(d => d.Set<UserNotificationPreference>().AsNoTracking().Where(p => p.UserId == a.Id).Select(p => p.ManualPushOptedOut).SingleAsync());
        Check(push, "（メール）manualMail の保存は Push の値と独立");

        // 不正な型は400（何も書かない）。
        var snapshot = await RoleChecks.All(h);
        var bad = new (string Label, Resp R)[]
        {
            ("文字列", await ca.Send(HttpMethod.Post, Route, RawMail("4", "\"true\""))), ("数値", await ca.Send(HttpMethod.Post, Route, RawMail("4", "1"))),
            ("null", await ca.Send(HttpMethod.Post, Route, RawMail("4", "null"))), ("オブジェクト", await ca.Send(HttpMethod.Post, Route, RawMail("4", "{}"))),
            ("重複", await ca.Send(HttpMethod.Post, Route, "{\"expectedVersion\":4,\"manualPushOptedOut\":false,\"dailyDigestOptedOut\":false,\"manualMail\":true,\"manualMail\":false}")),
            ("大文字小文字違い", await ca.Send(HttpMethod.Post, Route, "{\"expectedVersion\":4,\"manualPushOptedOut\":false,\"dailyDigestOptedOut\":false,\"ManualMail\":true}"))
        };
        foreach (var (label, r) in bad) Check(r.Code == 400 && (Code(r) == "manualMail" || Code(r) == "body"), $"（メール）manualMail が{label}は400。実際：{r.Code} {Code(r)}");
        Check(bad.Take(4).All(x => Code(x.R) == "manualMail") && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "（メール）型違いは code=manualMail・何も書かない");

        // 他人の設定に触れない。b は行なし→ b 自身の保存だけ b の行を作る。
        Check(await MailRow(h, b.Id) is null && !await MailRead(cb), "（メール）他人（b）の行・読取は a の保存の影響を受けない");
        var bOn = await cb.Post(Route, ReqMail(0, false, false, true));
        Check(bOn.Code == 200 && await MailRow(h, b.Id) == true && await MailRow(h, a.Id) == false && !await MailRead(ca) && await MailRead(cb), "（メール）b の保存は b の行だけ（a は false のまま）");

        // 版の競合：古い版は409・manualMail は変わらない。
        snapshot = await RoleChecks.All(h);
        var stale = await ca.Post(Route, ReqMail(0, false, false, true));
        Check(stale.Code == 409 && Code(stale) == "version" && await MailRow(h, a.Id) == false && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "（メール）古い版は409 version・manualMail を書かない");

        // 監査は既存と同じ（種別と self だけ。設定値を含めない）。
        var audits = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == NotificationPreferenceService.ChangedAction).ToListAsync());
        Check(audits.Count == 5 && audits.All(x => x.EntityId == "self" && x.Id.StartsWith("unp:")), "（メール）監査は保存ごとに1件・kind と self だけ");
    }

    static async Task RunRollbackAsync()
    {
        await using var h = await Harness.StartAsync();
        var user = await h.SeedUser("npr-user"); var (c, _) = await h.Login(user);
        async Task Trigger(string table, string kind, string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE {kind} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));
        foreach (var (table, kind, name) in new[] { ("Audits", "INSERT", "np_fail_audit_insert"), (Prefs, "INSERT", "np_fail_pref_insert") })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, kind, name);
            var failed = await c.Post(Route, Req(0, true, false));
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", $"行なしで{table}の{kind}が失敗すると500で全テーブル不変");
            Check(!failed.Body.Contains("synthetic-failure") && failed.Json().GetProperty("error").GetString() == "保存できませんでした。時間をおいて再度お試しください。", "失敗の応答は固定文言で、例外本文を出さない");
            await Drop(name);
        }
        Check((await c.Post(Route, Req(0, true, false))).Code == 200, "失敗は記録を残さず、同じ操作を保存し直せる");
        foreach (var (table, kind, name) in new[] { (Prefs, "UPDATE", "np_fail_pref_update"), ("Audits", "INSERT", "np_fail_audit_insert2") })
        {
            var before = await RoleChecks.All(h);
            await Trigger(table, kind, name);
            var failed = await c.Post(Route, Req(1, false, false));
            Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", $"行ありで{table}の{kind}が失敗すると500で全テーブル不変（更新済みの設定行も巻き戻す）");
            await Drop(name);
        }
        Check((await c.Post(Route, Req(1, false, false))).Json().GetProperty("manualPush").GetProperty("version").GetInt64() == 2, "失敗後に同じ版で保存し直せる（版は1つしか進まない）");
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.NotificationPreferenceUserPermitLimit = 3))
        {
            var a = await limited.SeedUser("npl-a"); var b = await limited.SeedUser("npl-b");
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Post(Route, Req(i, i % 2 == 0, false))).Code);
            Check(codes.Take(3).All(x => x == 200) && codes.Skip(3).All(x => x == 429), "ユーザー別の流量制限（上限を超えると429）。実際：" + string.Join(",", codes));
            Check((await c2.Post(Route, Req(0, true, false))).Code == 200, "別の利用者の枠は独立");
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Post(Route, Req(3, true, false))).Code == 200, "窓が過ぎれば再び通る");
            Check(new EventAdminOptions().NotificationPreferenceUserPermitLimit == 30 && new EventAdminOptions().Window == TimeSpan.FromMinutes(1), "既定は30回/分（暫定値）");
        }
        await using (var limited = await Harness.StartAsync(o => o.IpPermitLimit = 3))
        {
            var a = await limited.SeedUser("npl-ip"); var (c, _) = await limited.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 4; i++) codes.Add((await c.Post(Route, Req(i, i % 2 == 0, false))).Code);
            Check(codes[0] == 200 && codes.Count(x => x == 429) >= 1, "IP別の流量制限（既存の sem-event-admin）。実際：" + string.Join(",", codes));
        }
    }
}
