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
/// 本人の通知の既定（GET／POST /api/ui/notification-defaults）と、イベントごとの設定の遅延コピー・「デフォルトに戻す」（<see cref="NotificationSettingsService"/>）の検査（T64-1）。
/// 実HTTP経路・合成DB・偽の時計。テーブル全体の指紋（RoleChecks.All）で変更された表を特定する。Push宛先判定への反映は tests/Sem.Notification.Checks（NotificationSettingsDeliveryChecks）。
/// </summary>
static class NotificationSettingsChecks
{
    const string Route = "/api/ui/notification-defaults", Sentinel = "SENTINEL-NOTIFICATION-DEFAULTS-71c4";
    const string Defaults = "UserEventNotificationDefaults", Settings = "EventNotificationSettings";

    static Dictionary<string, object?> Req(long expected, bool po, bool pp, bool ps, bool mo, bool mp, bool ms) =>
        new() { ["expectedVersion"] = expected, ["pushOpening"] = po, ["pushPreparation"] = pp, ["pushPartStart"] = ps, ["mailOpening"] = mo, ["mailPreparation"] = mp, ["mailPartStart"] = ms };
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static string Tables(params string[] names) => string.Join(",", names.OrderBy(x => x));
    static readonly string[] Keys = ["mailOpening", "mailPartStart", "mailPreparation", "pushOpening", "pushPartStart", "pushPreparation", "version"];
    // 応答を "pushO,pushP,pushS,mailO,mailP,mailS/version" で表す。
    static string Seen(Resp r)
    {
        var j = r.Json();
        bool B(string n) => j.GetProperty(n).GetBoolean();
        return $"{(B("pushOpening") ? 1 : 0)}{(B("pushPreparation") ? 1 : 0)}{(B("pushPartStart") ? 1 : 0)}{(B("mailOpening") ? 1 : 0)}{(B("mailPreparation") ? 1 : 0)}{(B("mailPartStart") ? 1 : 0)}/{j.GetProperty("version").GetInt64()}";
    }
    static string Raw(string body) => body;

    public static async Task RunAsync()
    {
        await RunApiAsync();
        await RunEventAsync();
        await RunTabApiAsync();
        await RunRollbackAsync();
        await RunLimitsAsync();
    }

    static async Task RunApiAsync()
    {
        await using var h = await Harness.StartAsync();
        var a = await h.SeedUser("ns-a"); var b = await h.SeedUser("ns-b");
        var anon = h.NewClient(); var (ca, _) = await h.Login(a); var (cb, _) = await h.Login(b);
        var revokedSeed = await h.SeedUser("ns-revoked"); var (revoked, revokedSession) = await h.Login(revokedSeed);
        await h.Db(async d => { d.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = AuthenticationSession.Hash(revokedSession), UserId = revokedSeed.Id, RevokedAt = "2026-10-26T00:00:00Z" }); await d.SaveChangesAsync(); });
        var stamped = await h.SeedUser("ns-stamp"); var (stampedClient, _) = await h.Login(stamped);
        await h.Db(async d => { var u = await d.Users.SingleAsync(x => x.Id == stamped.Id); u.SecurityStamp = "changed"; await d.SaveChangesAsync(); });
        var snapshot = await RoleChecks.All(h);

        // ---- 認可：未認証401・限定Cookie403・失効/Stamp変更401。拒否では何も書かない ----
        Check((await anon.Get(Route)).Code == 401 && (await anon.Post(Route, Req(0, true, true, false, false, false, false))).Code == 401, "未認証は読取も保存も401");
        foreach (var scheme in new[] { "enrollment", "recovery", "setup" })
        {
            var limited = h.NewClient();
            Check((await limited.Get($"/test/limited-cookie/{scheme}/{a.Id}")).Code == 200, "（前提）限定Cookie " + scheme);
            limited.ResetCsrf();
            Check((await limited.Get(Route)).Code == 403 && (await limited.Post(Route, Req(0, true, true, false, false, false, false))).Code == 403, $"限定Cookie（{scheme}）は403");
        }
        Check((await revoked.Get(Route)).Code == 401 && (await revoked.Post(Route, Req(0, true, true, false, false, false, false))).Code == 401, "失効後は401");
        Check((await stampedClient.Get(Route)).Code == 401 && (await stampedClient.Post(Route, Req(0, true, true, false, false, false, false))).Code == 401, "SecurityStamp変更後は401");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可の拒否では何も書かない");

        // ---- 読取：行なしは既定値（Push＝開催ON・準備ON・開始OFF／メール＝すべてOFF）・版0。行は作らない ----
        var r0 = await ca.Get(Route);
        Check(r0.Code == 200 && r0.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase) && r0.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(Keys) && Seen(r0) == "110000/0", "行なしは既定値（Push＝開催ON・準備ON・開始OFF／メール＝3種類ともOFF）・版0。キーは固定");
        Check(NotificationDefaults.Value == new NotificationFlags(true, true, false, false, false, false), "既定値はコードの1か所（NotificationDefaults）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "読取は何も書かない（行を作らない）");
        Check((await ca.Get(Route + "?x=1")).Code == 400, "読取のクエリ文字列は400");

        // ---- 入力検査：拒否では何も書かない・入力を応答へ反映しない ----
        string Body(string version, string po = "true", string pp = "true", string ps = "false", string mo = "false", string mp = "false", string ms = "false") =>
            "{\"expectedVersion\":" + version + ",\"pushOpening\":" + po + ",\"pushPreparation\":" + pp + ",\"pushPartStart\":" + ps + ",\"mailOpening\":" + mo + ",\"mailPreparation\":" + mp + ",\"mailPartStart\":" + ms + "}";
        var bad = new (string Label, Resp R, string Expect)[]
        {
            ("expectedVersionが負", await ca.Send(HttpMethod.Post, Route, Body("-1")), "expectedVersion"), ("expectedVersionが小数", await ca.Send(HttpMethod.Post, Route, Body("0.5")), "expectedVersion"),
            ("expectedVersionが文字列", await ca.Send(HttpMethod.Post, Route, Body("\"0\"")), "expectedVersion"), ("expectedVersionが上限超", await ca.Send(HttpMethod.Post, Route, Body("9007199254740993")), "expectedVersion"),
            ("pushOpeningが文字列", await ca.Send(HttpMethod.Post, Route, Body("0", po: "\"true\"")), "pushOpening"), ("mailPartStartが数値", await ca.Send(HttpMethod.Post, Route, Body("0", ms: "1")), "mailPartStart"),
            ("mailOpeningがnull", await ca.Send(HttpMethod.Post, Route, Body("0", mo: "null")), "mailOpening"),
            ("余分な項目", await ca.Send(HttpMethod.Post, Route, Body("0").TrimEnd('}') + ",\"x\":\"" + Sentinel + "\"}"), "body"),
            ("項目の欠落", await ca.Send(HttpMethod.Post, Route, "{\"expectedVersion\":0,\"pushOpening\":true}"), "body"),
            ("重複した項目", await ca.Send(HttpMethod.Post, Route, Body("0").TrimEnd('}') + ",\"pushOpening\":false}"), "body"),
            ("本文が配列", await ca.Send(HttpMethod.Post, Route, "[]"), "body"), ("本文がJSONでない", await ca.Send(HttpMethod.Post, Route, "{"), "body")
        };
        foreach (var (label, r, expect) in bad) Check(r.Code == 400 && Code(r) == expect, $"{label}は400 {expect}。実際：{r.Code} {Code(r)}");
        Check(bad.All(x => !x.R.Body.Contains(Sentinel)), "400の応答へ入力値を出さない");
        Check((await ca.Send(HttpMethod.Post, Route + "?x=1", "{}")).Code == 400, "保存のクエリ文字列は400");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "入力の拒否では何も書かない");

        // ---- 行なしの初回作成（期待版0 → 版1）。変わる表は既定の表だけ（監査は作らない） ----
        var first = await ca.Post(Route, Req(0, false, true, true, true, false, true));
        Check(first.Code == 200 && first.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase) && first.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(Keys) && Seen(first) == "011101/1", "初回作成は版1・応答は保存値だけ");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Defaults, "初回作成で変わる表は本人の既定の行だけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        var row = await h.Db(d => d.Set<UserEventNotificationDefault>().AsNoTracking().SingleAsync(x => x.UserId == a.Id));
        Check(!row.PushOpening && row.PushPreparation && row.PushPartStart && row.MailOpening && !row.MailPreparation && row.MailPartStart && row.Version == 1 && row.ChangedAt == h.Clock.Now.ToUnixTimeSeconds(), "保存値・版・変更時刻（TimeProvider）");
        Check(Seen(await ca.Get(Route)) == "011101/1", "読取へ反映（版1）");

        // ---- 競合：期待版が違えば409 version・何も書かない ----
        snapshot = await RoleChecks.All(h);
        var stale = await ca.Post(Route, Req(0, true, true, false, false, false, false)); var ahead = await ca.Post(Route, Req(5, true, true, false, false, false, false));
        Check(stale.Code == 409 && Code(stale) == "version" && ahead.Code == 409 && Code(ahead) == "version" && !stale.Body.Contains("pushOpening") && !stale.Body.Contains("version\":1"), "古い版・先の版は409 version（現在値は返さない）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "" && Seen(await ca.Get(Route)) == "011101/1", "競合では何も書かない");

        // ---- 更新：版+1。同じ値でも版を進める。他人の行は変えず、他人の設定を読めない ----
        var second = await ca.Post(Route, Req(1, true, true, false, false, false, false));
        Check(second.Code == 200 && Seen(second) == "110000/2" && Seen(await ca.Get(Route)) == "110000/2", "更新は版+1");
        var same = await ca.Post(Route, Req(2, true, true, false, false, false, false));
        Check(Seen(same) == "110000/3", "同じ値でも版は進む");
        Check(Seen(await cb.Get(Route)) == "110000/0" && await h.Db(d => d.Set<UserEventNotificationDefault>().CountAsync()) == 1, "別の利用者は自分の既定（行なし＝既定値・版0）を読み、他人の行は見えず作られない");
        var bSave = await cb.Post(Route, Req(0, false, false, true, true, true, true));
        Check(Seen(bSave) == "001111/1" && Seen(await ca.Get(Route)) == "110000/3" && await h.Db(d => d.Set<UserEventNotificationDefault>().CountAsync()) == 2, "別の利用者の保存は自分の行だけ（本人の行は変わらない）");
        Check(!first.Body.Contains(a.Id) && !bSave.Body.Contains(b.Id) && !bSave.Body.Contains(a.Id), "応答に利用者IDを含めない");

        // ---- 並列：同じ期待版の同時保存は1つだけ成功（他は409） ----
        var racer = await h.SeedUser("ns-racer"); var (cr, _) = await h.Login(racer);
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => cr.Post(Route, Req(0, i % 2 == 0, true, false, false, false, false))));
        Check(results.Count(x => x.Code == 200) == 1 && results.Count(x => x.Code == 409) == 5 && await h.Db(d => d.Set<UserEventNotificationDefault>().CountAsync(p => p.UserId == racer.Id)) == 1, "同じ期待版の同時保存は1つだけ成功し、行は1つだけ");
        Check(!h.Logs.Text.Contains(Sentinel), "ログへ入力値を出さない");
    }

    static async Task<string> CreateEvent(Harness h, Client admin, string title)
    {
        var presets = (await admin.Get("/api/ui/event-creation/editor")).Json();
        var created = await admin.Post("/api/ui/events", new Dictionary<string, object?>
        {
            ["operationId"] = Guid.NewGuid().ToString(), ["title"] = title, ["scheduledDate"] = "2026-12-20T19:00:00+09:00", ["opensAt"] = null, ["location"] = "合成会場",
            ["presetVersion"] = presets.GetProperty("version").GetInt64(), ["presetIds"] = Array.Empty<string>(), ["addedParts"] = Array.Empty<object>()
        });
        Check(created.Code == 200, "（前提）イベントの作成");
        return created.Json().GetProperty("id").GetString()!;
    }

    static async Task<(AccountPasskeySession Session, NotificationSettingsService Service, IServiceScope Scope)> ServiceFor(Harness h, Seed u)
    {
        var scope = h.App.Services.CreateScope();
        var stamp = await h.Db(d => d.Users.AsNoTracking().Where(x => x.Id == u.Id).Select(x => x.SecurityStamp!).SingleAsync());
        return (new AccountPasskeySession(u.Id, "ns-" + u.Id, stamp), new NotificationSettingsService(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), h.Clock), scope);
    }

    // イベントごとの設定：遅延コピー・デフォルトに戻す・他人の設定・見えないイベント。
    static async Task RunEventAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "nse-admin"); var general = await h.SeedUser("nse-general"); var other = await h.SeedUser("nse-other");
        var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general); var (co, _) = await h.Login(other);
        var eventId = await CreateEvent(h, ca, "通知設定検査イベント");
        // 作成時のコピー（T65）で全員分の行ができるので、この節（遅延コピー・戻す）の前提に合わせ、新方式の印（行が1つ以上）として管理者の行だけ残す。
        await h.Db(d => d.Database.ExecuteSqlRawAsync("DELETE FROM EventNotificationSettings WHERE EventId={0} AND UserId <> {1}", eventId, admin.Id));
        var (gs, gsvc, gscope) = await ServiceFor(h, general); using var _g = gscope;
        var (os, osvc, oscope) = await ServiceFor(h, other); using var _o = oscope;

        // ---- 見えないイベント（Hidden）・存在しないイベントは区別せず NotFound。行は作らない ----
        var snapshot = await RoleChecks.All(h);
        Check((await gsvc.ReadEventAsync(gs, eventId, default)).Status == NotificationSettingsStatus.NotFound && (await gsvc.ReadEventAsync(gs, "no-such-event", default)).Status == NotificationSettingsStatus.NotFound &&
              (await gsvc.ResetEventSettingAsync(gs, eventId, 0, default)).Status == NotificationSettingsStatus.NotFound, "本人に見えないイベント・存在しないイベントは NotFound（区別しない）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "NotFound では何も書かない");
        // 認可：SecurityStamp が違うセッションは Unauthorized。行は作らない。
        var bad = new AccountPasskeySession(general.Id, "ns-bad", "wrong-stamp");
        Check((await gsvc.ReadEventAsync(bad, eventId, default)).Status == NotificationSettingsStatus.Unauthorized && (await gsvc.SaveDefaultsAsync(bad, new(0, NotificationDefaults.Value), default)).Status == NotificationSettingsStatus.Unauthorized &&
              (await gsvc.GetDefaultsAsync(bad, default)).Status == NotificationSettingsStatus.Unauthorized && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "認可に通らないセッションは Unauthorized で何も書かない");

        // 一般の利用者へ見えるようにする（手動フェーズ上書き＝View）。
        await h.Db(async d =>
        {
            foreach (var p in await d.Set<EventPhase>().Where(x => x.EventId == eventId).ToListAsync()) p.IsActive = p.Kind == "View";
            (await d.SessionEvents.SingleAsync(x => x.Id == eventId)).ManualPhaseOverride = true;
            await d.SaveChangesAsync();
        });

        // ---- 読取は書かない：行がなければ本人の現在の既定を返す（版0・本人の行なし）。行は「戻す（期待版0）」か保存で初めて作る（T65 PR-3。遅延コピーは廃止） ----
        snapshot = await RoleChecks.All(h);
        var read0 = await gsvc.ReadEventAsync(gs, eventId, default);
        Check(read0.Status == NotificationSettingsStatus.Ok && !read0.State!.Legacy && !read0.State.FromEvent && read0.State.Setting.Flags == NotificationDefaults.Value && read0.State.Setting.Version == 0 && read0.State.Defaults.Version == 0 &&
              !read0.State.RuleOpening && !read0.State.RulePreparation && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "読取は何も書かない（行なしは本人の現在の既定・版0・管理者ルールはOFF）");
        var lazy = await gsvc.ResetEventSettingAsync(gs, eventId, 0, default);
        var now = h.Clock.Now.ToUnixTimeSeconds();
        Check(lazy.Status == NotificationSettingsStatus.Ok && lazy.View!.Flags == NotificationDefaults.Value && lazy.View.Version == 1 && lazy.View.CopiedFromDefaultAt == now, "行なしで期待版0の「戻す」は既定をコピーして行を作る（版1・コピー時刻）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Settings, "行を作ったとき変わる表はイベント設定の行だけ（本人の既定の行は作らない）。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        var again = await gsvc.ReadEventAsync(gs, eventId, default);
        Check(again.State!.FromEvent && again.State.Setting.Version == 1 && again.State.Setting.CopiedFromDefaultAt == now && again.State.ChangedAt == now && await h.Db(d => d.Set<EventNotificationSetting>().CountAsync()) == 2, "作成後の読取は同じ行を返し、増やさない（管理者の行＋本人の行）");

        // ---- 既定を変えても、作成済みの（コピー済みの）設定は変わらない。あとから読む別の利用者は、その時点の既定をコピーする ----
        var changed = await cg.Post(Route, Req(0, false, false, true, true, true, true));
        Check(changed.Code == 200 && Seen(changed) == "001111/1", "本人の既定を変更する");
        var kept = await gsvc.ReadEventAsync(gs, eventId, default);
        Check(kept.State!.Setting.Flags == NotificationDefaults.Value && kept.State.Setting.Version == 1 && kept.State.Defaults.Flags == new NotificationFlags(false, false, true, true, true, true) && kept.State.Defaults.Version == 1, "既定の変更はコピー済みのイベント設定に影響しない");
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        var otherFirst = await osvc.ResetEventSettingAsync(os, eventId, 0, default);
        Check(otherFirst.View!.Flags == NotificationDefaults.Value && otherFirst.View.Version == 1 && otherFirst.View.CopiedFromDefaultAt == h.Clock.Now.ToUnixTimeSeconds() && await h.Db(d => d.Set<EventNotificationSetting>().CountAsync()) == 3, "別の利用者は自分の既定（行なし＝既定値）をコピーする。他人の既定は使わない");
        // 他人の設定は読み書きできない（行はキー＝セッションの利用者だけ。生成された行を確認）。
        var rows = await h.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().OrderBy(x => x.UserId).ToListAsync());
        Check(rows.Count == 3 && rows.Select(x => x.UserId).Order().SequenceEqual(new[] { admin.Id, general.Id, other.Id }.Order()) && rows.All(x => x.EventId == eventId), "行は本人×イベントごとに別（互いの行は変えない）");

        // ---- デフォルトに戻す：現在の既定で上書き。期待版の照合・Version+1・コピー時刻の更新 ----
        snapshot = await RoleChecks.All(h);
        var stale = await gsvc.ResetEventSettingAsync(gs, eventId, 0, default); var ahead = await gsvc.ResetEventSettingAsync(gs, eventId, 9, default);
        Check(stale.Status == NotificationSettingsStatus.Conflict && stale.Code == "version" && ahead.Status == NotificationSettingsStatus.Conflict && ahead.View is null && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "期待版が違えば Conflict（version）で何も書かない（現在値は返さない）");
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var reset = await gsvc.ResetEventSettingAsync(gs, eventId, 1, default);
        var resetRow = await h.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.EventId == eventId && x.UserId == general.Id));
        Check(reset.Status == NotificationSettingsStatus.Ok && reset.View!.Flags == new NotificationFlags(false, false, true, true, true, true) && reset.View.Version == 2 && reset.View.CopiedFromDefaultAt == h.Clock.Now.ToUnixTimeSeconds() &&
              resetRow.Version == 2 && !resetRow.PushOpening && resetRow.MailPartStart && resetRow.ChangedAt == h.Clock.Now.ToUnixTimeSeconds() && resetRow.CopiedFromDefaultAt == resetRow.ChangedAt, "デフォルトに戻す：現在の既定（変更後）で上書き・版+1・コピー時刻を更新");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Settings, "戻すで変わる表はイベント設定の行だけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        var otherRow = await h.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.EventId == eventId && x.UserId == other.Id));
        Check(otherRow.Version == 1 && otherRow.PushOpening && otherRow.PushPreparation, "他の利用者の行は変わらない");
        // 利用者の個別の変更（直接書換え）のあとでも、戻すと既定に揃う。
        await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE EventNotificationSettings SET PushOpening=1, MailOpening=0, Version=7 WHERE UserId={0}", general.Id));
        Check((await gsvc.ResetEventSettingAsync(gs, eventId, 6, default)).Status == NotificationSettingsStatus.Conflict && (await gsvc.ResetEventSettingAsync(gs, eventId, 7, default)).View!.Version == 8 &&
              (await gsvc.ReadEventAsync(gs, eventId, default)).State!.Setting.Flags == new NotificationFlags(false, false, true, true, true, true), "個別に変えた設定も、戻すと現在の既定に揃う（版は照合して+1）");

        // ---- 行なしの利用者が「戻す」：期待版0のときだけ。遅延コピーと同じ結果 ----
        var third = await h.SeedUser("nse-third"); var (ts, tsvc, tscope) = await ServiceFor(h, third); using var _t = tscope;
        Check((await tsvc.ResetEventSettingAsync(ts, eventId, 1, default)).Status == NotificationSettingsStatus.Conflict && await h.Db(d => d.Set<EventNotificationSetting>().CountAsync(x => x.UserId == third.Id)) == 0, "行なしで期待版が0でなければ Conflict（行は作らない）");
        var thirdReset = await tsvc.ResetEventSettingAsync(ts, eventId, 0, default);
        Check(thirdReset.Status == NotificationSettingsStatus.Ok && thirdReset.View!.Version == 1 && thirdReset.View.Flags == NotificationDefaults.Value, "行なしで期待版0の「戻す」は既定をコピーして行を作る");

        // ---- 管理者（全体管理者）は Hidden のイベントでも自分の設定を持てる。本人以外の行は作らない ----
        var adminSetting = await (await ServiceFor(h, admin)).Service.ReadEventAsync(new AccountPasskeySession(admin.Id, "ns-admin", await h.Db(d => d.Users.Where(x => x.Id == admin.Id).Select(x => x.SecurityStamp!).SingleAsync())), eventId, default);
        Check(adminSetting.Status == NotificationSettingsStatus.Ok && await h.Db(d => d.Set<EventNotificationSetting>().CountAsync(x => x.UserId == admin.Id)) == 1, "全体管理者の設定も本人の行だけ");

        // ---- 従来のイベント（行が1つもない）には、読取・「戻す」でも行を作らない（T65。作成済みのイベントは今の動作のまま） ----
        var legacyId = await CreateEvent(h, ca, "従来イベント");
        await h.Db(d => d.Database.ExecuteSqlRawAsync("DELETE FROM EventNotificationSettings WHERE EventId={0}", legacyId));
        await h.Db(async d =>
        {
            foreach (var p in await d.Set<EventPhase>().Where(x => x.EventId == legacyId).ToListAsync()) p.IsActive = p.Kind == "View";
            (await d.SessionEvents.SingleAsync(x => x.Id == legacyId)).ManualPhaseOverride = true;
            await d.SaveChangesAsync();
        });
        var legacyBefore = await RoleChecks.All(h);
        var legacyGet = await gsvc.ReadEventAsync(gs, legacyId, default); var legacyReset = await gsvc.ResetEventSettingAsync(gs, legacyId, 0, default);
        Check(legacyGet.Status == NotificationSettingsStatus.Ok && legacyGet.State!.Legacy && legacyReset.Status == NotificationSettingsStatus.Conflict && legacyReset.Code == "legacy" &&
              RoleChecks.Changed(legacyBefore, await RoleChecks.All(h)) == "" && await h.Db(d => d.Set<EventNotificationSetting>().CountAsync(x => x.EventId == legacyId)) == 0, "従来のイベント（行が1つもない）は、読取が legacy・「戻す」が Conflict／legacy で、行を作らない");
    }

    // イベントごとの設定のHTTP API（T65 PR-3）：読取は書かない・保存・デフォルトに戻す・従来のイベント・認可・形。
    static async Task RunTabApiAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "nst-admin"); var general = await h.SeedUser("nst-general");
        var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general); var anon = h.NewClient();
        var eventId = await CreateEvent(h, ca, "タブAPI検査イベント");
        var late = await h.SeedUser("nst-late"); var (cl, _) = await h.Login(late); // 作成後に登録を終えた人（行なし）
        string P(string id) => $"/api/ui/events/{id}/notification-settings";
        var Full = new[] { "changedAt", "copiedFromDefaultAt", "defaults", "mailOpening", "mailPartStart", "mailPreparation", "mode", "partStartScope", "pushOpening", "pushPartStart", "pushPreparation", "rules", "source", "version" };

        Check((await anon.Get(P(eventId))).Code == 401 && (await anon.Post(P(eventId), Req(0, true, true, false, false, false, false))).Code == 401 && (await anon.Post(P(eventId) + "/reset", new Dictionary<string, object?> { ["expectedVersion"] = 0 })).Code == 401, "未認証は読取・保存・戻すとも401");
        // 見えない（Hidden）イベントは一般の利用者に404、存在しないIDと同じ。管理者には見える。
        var hidden = await cg.Get(P(eventId)); var missing = await cg.Get(P("no-such-event")); var longId = await cg.Get(P(new string('x', 101)));
        Check(hidden.Code == 404 && missing.Code == 404 && longId.Code == 404 && hidden.Body == missing.Body && (await ca.Get(P(eventId))).Code == 200, "見えない・存在しない・長すぎるIDは区別しない404（管理者には見える）");
        await h.Db(async d =>
        {
            foreach (var p in await d.Set<EventPhase>().Where(x => x.EventId == eventId).ToListAsync()) p.IsActive = p.Kind == "View";
            (await d.SessionEvents.SingleAsync(x => x.Id == eventId)).ManualPhaseOverride = true;
            await d.SaveChangesAsync();
        });

        // ---- 読取：作成時のコピー（行あり）と、作成後に登録した人（行なし＝本人の現在の既定） ----
        var snapshot = await RoleChecks.All(h);
        var g1 = await cg.Get(P(eventId)); var l1 = await cl.Get(P(eventId));
        Check(g1.Code == 200 && l1.Code == 200 && g1.Json().EnumerateObject().Select(x => x.Name).Order().SequenceEqual(Full) && g1.Json().GetProperty("mode").GetString() == "event" && g1.Json().GetProperty("source").GetString() == "event" && g1.Json().GetProperty("version").GetInt64() == 1 &&
              g1.Json().GetProperty("copiedFromDefaultAt").ValueKind == JsonValueKind.String && g1.Json().GetProperty("defaults").EnumerateObject().Select(x => x.Name).Order().SequenceEqual(Keys) && g1.Json().GetProperty("rules").EnumerateObject().Select(x => x.Name).Order().SequenceEqual(["opening", "preparation"]), "作成時にコピーされた人は source=event・版1・応答の鍵は固定集合");
        Check(l1.Json().GetProperty("source").GetString() == "default" && l1.Json().GetProperty("version").GetInt64() == 0 && l1.Json().GetProperty("copiedFromDefaultAt").ValueKind == JsonValueKind.Null && l1.Json().GetProperty("changedAt").ValueKind == JsonValueKind.Null && Seen(l1) == "110000/0", "作成後に登録した人は source=default・版0（本人の現在の既定）");
        Check(g1.Headers.Contains("no-store", StringComparison.OrdinalIgnoreCase) && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "読取は no-store で何も書かない");
        Check((await cg.Get(P(eventId) + "?x=1")).Code == 400 && (await cg.Send(HttpMethod.Get, P(eventId), "{}", sendOrigin: false, csrfHeader: false)).Code == 400, "読取はクエリ・本文を拒否");

        // ---- 保存：版の照合・期待版0で行を作る・応答は保存後の値 ----
        var save = await cl.Post(P(eventId), Req(0, false, true, false, true, false, false));
        var lrow = await h.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.EventId == eventId && x.UserId == late.Id));
        Check(save.Code == 200 && Seen(save) == "010100/1" && save.Json().GetProperty("source").GetString() == "event" && lrow.Version == 1 && lrow.CopiedFromDefaultAt is null && lrow.MailOpening && !lrow.PushOpening, "行なしの人の期待版0の保存は行を作る（版1・コピー時刻なし）");
        var stale = await cl.Post(P(eventId), Req(0, true, true, false, false, false, false));
        Check(stale.Code == 409 && Code(stale) == "version" && !stale.Body.Contains("pushOpening"), "期待版の不一致は409 version（現在値を返さない）");
        var next = await cl.Post(P(eventId), Req(1, true, true, true, true, true, true));
        Check(next.Code == 200 && Seen(next) == "111111/2" && (await h.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.EventId == eventId && x.UserId == late.Id))).CopiedFromDefaultAt is null, "行ありの保存は版+1・コピー時刻は変えない");
        var gOther = await cg.Get(P(eventId));
        Check(Seen(gOther) == "110000/1", "他の人の設定は変わらない");
        Check((await cl.Post(P(eventId), new Dictionary<string, object?> { ["expectedVersion"] = 2, ["pushOpening"] = true })).Code == 400 && (await cl.Post(P(eventId), Req(2, true, true, true, true, true, true).Concat(new[] { new KeyValuePair<string, object?>("userId", "x") }).ToDictionary(x => x.Key, x => x.Value))).Code == 400, "項目の過不足・他人を指す項目は400");

        // ---- デフォルトに戻す：現在の既定で上書き。期待版の照合 ----
        var defaults = await cl.Post("/api/ui/notification-defaults", Req(0, false, false, true, false, false, false));
        var resetStale = await cl.Post(P(eventId) + "/reset", new Dictionary<string, object?> { ["expectedVersion"] = 1 });
        var reset = await cl.Post(P(eventId) + "/reset", new Dictionary<string, object?> { ["expectedVersion"] = 2 });
        Check(defaults.Code == 200 && resetStale.Code == 409 && Code(resetStale) == "version" && reset.Code == 200 && Seen(reset) == "001000/3" && reset.Json().GetProperty("copiedFromDefaultAt").ValueKind == JsonValueKind.String, "「戻す」は現在の既定で上書きし、版を照合する（版+1・コピー時刻を更新）");
        Check((await cl.Post(P(eventId) + "/reset", new Dictionary<string, object?> { ["expectedVersion"] = 3, ["x"] = 1 })).Code == 400 && (await cl.Post(P(eventId) + "/reset", new Dictionary<string, object?>())).Code == 400, "「戻す」の本文は expectedVersion だけ");

        // ---- 曲の開始通知の範囲（T66）：応答の partStartScope・省略は変えない・All への切替は基準を記録・不正は400・「戻す」は曲単位へ ----
        Dictionary<string, object?> Scoped(long version, object? scope, bool omit = false) { var d = Req(version, true, true, false, false, false, false).ToDictionary(x => x.Key, x => x.Value); if (!omit) d["partStartScope"] = scope; return d; }
        var sc0 = await cl.Post(P(eventId), Scoped(3, null, omit: true));
        Check(sc0.Code == 200 && sc0.Json().GetProperty("partStartScope").GetString() == "PerSong" && Seen(sc0).EndsWith("/4"), "範囲を省略した保存は範囲を変えない（応答は PerSong）");
        var scBad = new object?[] { "Some", "", "all", null, 1, true }.Select(async v => (await cl.Post(P(eventId), Scoped(4, v))).Code);
        Check((await Task.WhenAll(scBad)).All(code => code == 400) && (await cl.Post(P(eventId), Scoped(4, "All").Concat(new[] { new KeyValuePair<string, object?>("x", 1) }).ToDictionary(x => x.Key, x => x.Value))).Code == 400, "不正な範囲（未知の語・空・大文字違い・null・数値・真偽）と余分な項目は400");
        Check((await h.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.EventId == eventId && x.UserId == late.Id))).Version == 4, "400の保存は行を変えない");
        var scAll = await cl.Post(P(eventId), Scoped(4, "All"));
        var allRow = await h.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.EventId == eventId && x.UserId == late.Id));
        Check(scAll.Code == 200 && scAll.Json().GetProperty("partStartScope").GetString() == "All" && allRow.PartStartScope == "All" && allRow.PartStartScopeArmedAt > 0 && allRow.PartStartScopeArmedProgressVersion == 0 && allRow.Version == 5, "All へ切り替えると、切替時刻・進行の版を記録する（版+1）");
        var scSame = await cl.Post(P(eventId), Scoped(5, "All"));
        var sameRow = await h.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.EventId == eventId && x.UserId == late.Id));
        Check(scSame.Code == 200 && sameRow.PartStartScopeArmedAt == allRow.PartStartScopeArmedAt && sameRow.Version == 6, "同じ範囲の再保存は切替時刻を動かさない");
        var scOmit = await cl.Post(P(eventId), Scoped(6, null, omit: true));
        Check(scOmit.Code == 200 && scOmit.Json().GetProperty("partStartScope").GetString() == "All", "省略した保存は All のまま");
        var scBack = await cl.Post(P(eventId), Scoped(7, "PerSong"));
        var backRow = await h.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.EventId == eventId && x.UserId == late.Id));
        Check(scBack.Code == 200 && backRow.PartStartScope == "PerSong" && backRow.PartStartScopeArmedAt is null && backRow.PartStartScopeArmedProgressVersion is null, "曲単位へ戻すと基準を消す");
        await cl.Post(P(eventId), Scoped(8, "All"));
        var scReset = await cl.Post(P(eventId) + "/reset", new Dictionary<string, object?> { ["expectedVersion"] = 9 });
        Check(scReset.Code == 200 && scReset.Json().GetProperty("partStartScope").GetString() == "PerSong" && scReset.Json().GetProperty("version").GetInt64() == 10, "「デフォルトに戻す」は範囲も曲単位へ戻す");
        // 以降の検査は版3を前提にしないため、行を版3へ戻す。
        await h.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE EventNotificationSettings SET Version=3 WHERE EventId={0} AND UserId={1}", eventId, late.Id));

        // ---- 従来のイベント（行が1つもない）：読取は mode だけ・書込みは409 legacy・行を作らない ----
        await h.Db(d => d.Database.ExecuteSqlRawAsync("DELETE FROM EventNotificationSettings WHERE EventId={0}", eventId));
        snapshot = await RoleChecks.All(h);
        var legacy = await cg.Get(P(eventId)); var legacySave = await cg.Post(P(eventId), Req(0, true, true, false, false, false, false)); var legacyReset = await cg.Post(P(eventId) + "/reset", new Dictionary<string, object?> { ["expectedVersion"] = 0 });
        Check(legacy.Code == 200 && legacy.Json().EnumerateObject().Select(x => x.Name).SequenceEqual(["mode"]) && legacy.Json().GetProperty("mode").GetString() == "legacy" && legacySave.Code == 409 && Code(legacySave) == "legacy" && legacyReset.Code == 409 && Code(legacyReset) == "legacy" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "従来のイベントは読取が mode=legacy だけ・書込みは409 legacy・行を作らない");

        // ---- 管理者のルール（rules）：管理者が有効にしたルールを本人にも示す ----
        await h.Db(d => d.Database.ExecuteSqlRawAsync("INSERT INTO EventNotificationSettings (EventId, UserId, PushOpening, PushPreparation, PushPartStart, MailOpening, MailPreparation, MailPartStart, Version, ChangedAt) VALUES ({0}, {1}, 1, 1, 0, 0, 0, 0, 1, 1)", eventId, general.Id));
        await h.Db(d => d.Database.ExecuteSqlRawAsync("INSERT INTO EventPushRules (EventId, Kind, Enabled, Version, ArmedAt, ArmedProgressVersion, ChangedAt) VALUES ({0}, 'OpeningReminder', 1, 1, 1, 0, 1)", eventId));
        var ruled = (await cg.Get(P(eventId))).Json().GetProperty("rules");
        Check(ruled.GetProperty("opening").GetBoolean() && !ruled.GetProperty("preparation").GetBoolean(), "管理者のルールの ON／OFF を返す");
        Check(!h.Logs.Text.Contains("SENTINEL"), "ログへ入力値を出さない");
    }

    // 途中失敗の巻き戻し（トリガー注入）。
    static async Task RunRollbackAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "nsr-admin"); var (ca, _) = await h.Login(admin);
        var user = await h.SeedUser("nsr-user"); var (c, _) = await h.Login(user);
        var eventId = await CreateEvent(h, ca, "巻き戻し検査イベント");
        // 作成時のコピー（T65）の行のうち、新方式の印として別の利用者の行だけ残す（この節は管理者・本人の行がない状態から遅延コピーを失敗させる）。
        await h.Db(d => d.Database.ExecuteSqlRawAsync("DELETE FROM EventNotificationSettings WHERE EventId={0} AND UserId <> {1}", eventId, user.Id));
        var (s, svc, scope) = await ServiceFor(h, admin); using var _s = scope;
        async Task Trigger(string table, string kind, string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {name} BEFORE {kind} ON {table} BEGIN SELECT RAISE(ABORT,'synthetic-failure'); END;"));
        async Task Drop(string name) => await h.Db(d => d.Database.ExecuteSqlRawAsync($"DROP TRIGGER {name};"));
        var before = await RoleChecks.All(h);
        await Trigger(Defaults, "INSERT", "ns_fail_default_insert");
        var failed = await c.Post(Route, Req(0, true, true, false, false, false, false));
        Check(failed.Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "" && !failed.Body.Contains("synthetic-failure") && failed.Json().GetProperty("error").GetString() == "保存できませんでした。時間をおいて再度お試しください。", "既定の保存の失敗は500・固定文言で全テーブル不変");
        await Drop("ns_fail_default_insert");
        Check((await c.Post(Route, Req(0, true, true, false, false, false, false))).Code == 200, "失敗は記録を残さず、同じ操作を保存し直せる");
        before = await RoleChecks.All(h);
        await Trigger(Defaults, "UPDATE", "ns_fail_default_update");
        Check((await c.Post(Route, Req(1, false, true, false, false, false, false))).Code == 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", "既定の更新の失敗は500で全テーブル不変");
        await Drop("ns_fail_default_update");
        await Trigger(Settings, "INSERT", "ns_fail_setting_insert");
        Check((await svc.SaveEventAsync(s, eventId, new(0, NotificationDefaults.Value), default)).Status == NotificationSettingsStatus.Failed && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", "保存（行なし）の失敗は Failed で行を残さない");
        Check((await svc.ResetEventSettingAsync(s, eventId, 0, default)).Status == NotificationSettingsStatus.Failed && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", "戻す（行なし）の失敗は Failed で行を残さない");
        await Drop("ns_fail_setting_insert");
        Check((await svc.SaveEventAsync(s, eventId, new(0, NotificationDefaults.Value), default)).View!.Version == 1, "失敗後に同じ操作をやり直せる");
        await Trigger(Settings, "UPDATE", "ns_fail_setting_update");
        before = await RoleChecks.All(h);
        Check((await svc.ResetEventSettingAsync(s, eventId, 1, default)).Status == NotificationSettingsStatus.Failed && RoleChecks.Changed(before, await RoleChecks.All(h)) == "", "戻す（行あり）の失敗は Failed で全テーブル不変");
        await Drop("ns_fail_setting_update");
    }

    static async Task RunLimitsAsync()
    {
        await using (var limited = await Harness.StartAsync(o => o.NotificationDefaultsUserPermitLimit = 3))
        {
            var a = await limited.SeedUser("nsl-a"); var b = await limited.SeedUser("nsl-b");
            var (c, _) = await limited.Login(a); var (c2, _) = await limited.Login(b);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add(i % 2 == 0 ? (await c.Get(Route)).Code : (await c.Post(Route, Req(0, true, true, false, false, false, false))).Code);
            Check(codes.Take(3).All(x => x is 200 or 409) && codes.Skip(3).All(x => x == 429), "ユーザー別の流量制限（読取・保存で共通の枠。上限を超えると429）。実際：" + string.Join(",", codes));
            Check((await c2.Get(Route)).Code == 200, "別の利用者の枠は独立");
            limited.Clock.Advance(TimeSpan.FromMinutes(2));
            Check((await c.Get(Route)).Code == 200, "窓が過ぎれば再び通る");
            Check(new EventAdminOptions().NotificationDefaultsUserPermitLimit == 30, "既定は30回/分（暫定値）");
        }
        // イベントごとの設定（T65 PR-3）：読取・保存・戻すで共通の利用者別の枠。
        await using (var limited = await Harness.StartAsync(o => o.NotificationEventSettingsUserPermitLimit = 3))
        {
            var a = await limited.SeedUser("nsl-e-a"); var (c, _) = await limited.Login(a);
            var codes = new List<int>();
            for (var i = 0; i < 5; i++) codes.Add((await c.Get("/api/ui/events/no-such/notification-settings")).Code);
            Check(codes.Take(3).All(x => x == 404) && codes.Skip(3).All(x => x == 429), "イベントごとの設定も利用者別の流量制限（上限を超えると429）。実際：" + string.Join(",", codes));
            Check(new EventAdminOptions().NotificationEventSettingsUserPermitLimit == 30, "既定は30回/分（暫定値）");
        }
    }
}
