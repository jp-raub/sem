#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 任意通知の「通知ごとのPush指定」と「強制送信」（pushMode／forceReason）の作成API・受付（Planner）の検査。
/// 実HTTP経路・合成DB・偽の時計。送信直前の優先表（Worker）は tests/Sem.Notification.Checks/WorkerChecks.cs の ManualPushModeAsync。
/// </summary>
static class ManualPushModeChecks
{
    const string E1 = "pm-e1";
    const string Reason = "SENTINEL-FORCE-REASON-7d2f 緊急の変更連絡";
    static string Url(string e) => $"/api/ui/events/{e}/notifications/manual";
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static Dictionary<string, object?> Body(string title, string? id = null, string? mode = null, string? reason = null)
    {
        var d = new Dictionary<string, object?> { ["title"] = title, ["body"] = "本文", ["requestId"] = id ?? Guid.NewGuid().ToString() };
        if (mode is not null) d["pushMode"] = mode;
        if (reason is not null) d["forceReason"] = reason;
        return d;
    }
    static string Tables(params string[] names) => string.Join(",", names.OrderBy(x => x));

    static async Task Device(Harness h, Seed u, string tag) => await h.Db(async d =>
    {
        var stamp = (await d.Users.AsNoTracking().SingleAsync(x => x.Id == u.Id)).SecurityStamp;
        d.PushDevices.Add(new PushDevice { Id = "pmd-" + tag, UserId = u.Id, Endpoint = "https://fcm.googleapis.com/fcm/send/pm-" + tag, P256dh = "x", Auth = "y", SecurityStamp = stamp, SessionHash = "pms-" + tag });
        await d.SaveChangesAsync();
    });

    static async Task<ManualNotificationOperation> Op(Harness h, Resp r) { var id = r.Json().GetProperty("id").GetString()!; return await h.Db(d => d.Set<ManualNotificationOperation>().AsNoTracking().SingleAsync(o => o.Id == id)); }
    static async Task<string> Outcome(Harness h, Resp r, Seed u)
    {
        var id = r.Json().GetProperty("id").GetString()!;
        return await h.Db(async d =>
        {
            var rid = (await d.Set<ManualNotificationRecipient>().AsNoTracking().SingleAsync(x => x.OperationId == id && x.UserId == u.Id)).Id;
            return (await d.Set<ManualNotificationPushPreparation>().AsNoTracking().SingleAsync(p => p.RecipientId == rid)).Outcome;
        });
    }
    static Task<int> Deliveries(Harness h, string operationId) => h.Db(d => d.Set<ManualNotificationPushDelivery>().AsNoTracking().CountAsync(x => d.Set<ManualNotificationRecipient>().Any(r => r.Id == x.RecipientId && r.OperationId == operationId)));

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.ManualNotificationUserPermitLimit = 100000; o.ManualNotificationPreviewUserPermitLimit = 100000; o.ManualNotificationHistoryUserPermitLimit = 100000; });
        var admin = await RoleChecks.Admin(h, "pm-admin"); var manager = await h.SeedUser("pm-manager"); var general = await h.SeedUser("pm-general");
        var optedOut = await h.SeedUser("pm-optout"); var normal = await h.SeedUser("pm-normal"); var noDevice = await h.SeedUser("pm-nodevice");
        await h.Db(async d =>
        {
            d.SessionEvents.Add(new SessionEvent
            {
                Id = E1, Title = "合成イベント", Location = "合成会場", Icon = "🎵", Description = "合成", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
                ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
                Phases = [new EventPhase { Id = E1 + ":hidden", EventId = E1, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
                Admins = [new EventAdmin { EventId = E1, UserId = manager.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }]
            });
            foreach (var u in new[] { optedOut, normal, noDevice }) d.EventSpectators.Add(new EventSpectator { EventId = E1, UserId = u.Id, RegisteredAt = "2026-01-01T00:00:00.000Z", RegisteredBy = u.Id });
            await d.SaveChangesAsync();
        });
        await Device(h, optedOut, "o"); await Device(h, normal, "n");
        await h.Db(d => d.Database.ExecuteSqlRawAsync("INSERT INTO \"UserNotificationPreferences\" (\"UserId\",\"ManualPushOptedOut\",\"DailyDigestOptedOut\",\"Version\",\"ChangedAt\") VALUES ({0},1,0,1,0)", optedOut.Id));
        var (cm, _) = await h.Login(manager); var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general);

        // ---- 全体スイッチがOFF（行なし）：どの指定でも受信箱へは届き、Push受付は作らない ---------------------------------------------------
        var offSwitch = await cm.Post(Url(E1), Body("スイッチOFF", mode: "on"));
        Check(offSwitch.Code == 200 && !offSwitch.Json().GetProperty("pushAdmitted").GetBoolean() && offSwitch.Json().GetProperty("pushMode").GetString() == "on" && await h.Db(d => d.Set<ManualNotificationPushAdmission>().CountAsync()) == 0, "全体スイッチOFFでは on でも Admission を作らない（pushAdmitted=false）");
        var offForced = await ca.Post(Url(E1), Body("スイッチOFFで強制", mode: "force", reason: "スイッチOFFの確認"));
        Check(offForced.Code == 200 && !offForced.Json().GetProperty("pushAdmitted").GetBoolean() && await h.Db(d => d.Set<ManualNotificationPushAdmission>().CountAsync()) == 0 && await h.Db(d => d.Messages.CountAsync()) == 6,
            "全体スイッチOFFでは force でも Push は受け付けない（受信箱へは届く）。強制は優先順位の最上位ではない");
        await h.Db(async d => { d.Set<ManualNotificationPushActivation>().Add(new ManualNotificationPushActivation { Id = 1, Enabled = true, Epoch = 1 }); await d.SaveChangesAsync(); });

        // ---- pushMode 省略＝on（旧3項目の本文）。オプトアウトは尊重される ------------------------------------------------------------------
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        var legacyId = Guid.NewGuid().ToString();
        var legacy = await cm.Post(Url(E1), Body("省略", legacyId));
        var legacyOp = await Op(h, legacy);
        Check(legacy.Code == 200 && legacy.Json().GetProperty("pushMode").GetString() == "on" && legacy.Json().GetProperty("pushAdmitted").GetBoolean() && legacyOp.PushMode == "On" && legacyOp.ForceReason is null, "pushMode 省略は on（保存は On・理由なし・Push受付あり）");
        Check(await Outcome(h, legacy, optedOut) == "OptedOut" && await Outcome(h, legacy, normal) == "Prepared" && await Outcome(h, legacy, noDevice) == "NoDevice" && await Deliveries(h, legacyOp.Id) == 1, "on：オプトアウトの人は OptedOut（端末0）・端末ありは Prepared・端末なしは NoDevice");
        var explicitOn = await cm.Post(Url(E1), Body("省略", legacyId, mode: "on"));
        Check(explicitOn.Code == 200 && explicitOn.Json().GetProperty("id").GetString() == legacyOp.Id, "冪等：旧3項目で送った requestId を pushMode:on 付きで再送しても同じ結果（旧形式と互換）");
        var legacyAgain = await cm.Post(Url(E1), Body("省略", legacyId));
        Check(legacyAgain.Code == 200 && legacyAgain.Json().GetProperty("id").GetString() == legacyOp.Id && await h.Db(d => d.Set<ManualNotificationOperation>().CountAsync(o => o.Subject == "省略")) == 1, "旧3項目の再送も同じ結果で、操作行は増えない");

        // ---- off：受信箱へは届き、Admission・Preparation・Delivery は作らない ------------------------------------------------------------------
        var snapshot = await RoleChecks.All(h);
        var admissionsBefore = await h.Db(d => d.Set<ManualNotificationPushAdmission>().CountAsync());
        var off = await cm.Post(Url(E1), Body("オフ", mode: "off"));
        var offOp = await Op(h, off);
        Check(off.Code == 200 && off.Json().GetProperty("pushMode").GetString() == "off" && !off.Json().GetProperty("pushAdmitted").GetBoolean() && offOp.PushMode == "Off" && offOp.ForceReason is null, "off：保存は Off・理由なし・pushAdmitted=false");
        Check(await h.Db(d => d.Set<ManualNotificationPushAdmission>().CountAsync()) == admissionsBefore && await Deliveries(h, offOp.Id) == 0 && await h.Db(d => d.Messages.CountAsync(m => m.Title == "オフ")) == 3, "off：Push受付・端末は作らず、受信箱（3人）へは従来どおり届く");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Tables("Audits", "ManualNotificationOperations", "ManualNotificationRecipients", "Messages"), "off が書く表は従来と同じ（Audits／Operations／Recipients／Messages）");

        // ---- 入力検査：pushMode・forceReason。入力値は応答へ反映しない -----------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        foreach (var (label, bodyJson, code) in new (string, string, string)[]
        {
            ("force に理由なし", """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","pushMode":"force"}""", "forceReason"),
            ("force の理由が空", """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","pushMode":"force","forceReason":""}""", "forceReason"),
            ("force の理由が空白だけ", """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","pushMode":"force","forceReason":"  　 "}""", "forceReason"),
            ("force の理由が201字", "{\"title\":\"t\",\"body\":\"b\",\"requestId\":\"11111111-1111-1111-1111-111111111111\",\"pushMode\":\"force\",\"forceReason\":\"" + new string('あ', 201) + "\"}", "forceReason"),
            ("force の理由が文字列でない", """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","pushMode":"force","forceReason":1}""", "forceReason"),
            ("force の理由に改行", "{\"title\":\"t\",\"body\":\"b\",\"requestId\":\"11111111-1111-1111-1111-111111111111\",\"pushMode\":\"force\",\"forceReason\":\"a\\nb\"}", "forceReason"),
            ("pushMode が未知の語", """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","pushMode":"FORCE","forceReason":"x"}""", "pushMode"),
            ("pushMode が文字列でない", """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","pushMode":1}""", "pushMode"),
            ("pushMode が null", """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","pushMode":null}""", "pushMode"),
            ("on に理由を付ける", """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","pushMode":"on","forceReason":"x"}""", "body"),
            ("off に理由を付ける", """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","pushMode":"off","forceReason":"x"}""", "body"),
            ("pushMode なしで理由だけ", """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","forceReason":"x"}""", "body"),
            ("pushMode が重複", """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","pushMode":"on","pushMode":"off"}""", "body"),
            ("未知の項目", """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","pushMode":"on","x":1}""", "body")
        })
        {
            var r = await cm.Send(HttpMethod.Post, Url(E1), bodyJson);
            Check(r.Code == 400 && Code(r) == code, $"{label}は400（{code}）。実際：{r.Code} {r.Body}");
        }
        var echo = await cm.Send(HttpMethod.Post, Url(E1), "{\"title\":\"t\",\"body\":\"b\",\"requestId\":\"11111111-1111-1111-1111-111111111111\",\"pushMode\":\"force\",\"forceReason\":\"" + Reason + new string('あ', 201) + "\"}");
        Check(echo.Code == 400 && !echo.Body.Contains("SENTINEL") && !h.Logs.Text.Contains("SENTINEL"), "エラー応答・ログへ入力（理由）を反映しない");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "入力検査の失敗では何も書かない");

        // ---- 権限：一般は404（入力検査より先）。担当管理者・全体管理者は強制できる -------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var denied = await cg.Post(Url(E1), Body("一般", mode: "force", reason: "権限なし"));
        Check(denied.Code == 404 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "権限のない利用者の強制は404で何も書かない");

        // ---- force：理由の保存（trim）・オプトアウト無視・監査に理由なし ---------------------------------------------------------------------
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        snapshot = await RoleChecks.All(h);
        var forceId = Guid.NewGuid().ToString();
        var forced = await cm.Post(Url(E1), Body("強制", forceId, "force", "  " + Reason + "  "));
        var forcedOp = await Op(h, forced);
        Check(forced.Code == 200 && forced.Json().GetProperty("pushMode").GetString() == "force" && forced.Json().GetProperty("pushAdmitted").GetBoolean() && forcedOp.PushMode == "Forced" && forcedOp.ForceReason == Reason, "force：保存は Forced・理由は前後の空白を除いて保存");
        Check(!forced.Body.Contains("SENTINEL") && !forced.Body.Contains(Reason), "応答へ理由を返さない");
        Check(await Outcome(h, forced, optedOut) == "Prepared" && await Outcome(h, forced, normal) == "Prepared" && await Outcome(h, forced, noDevice) == "NoDevice" && await Deliveries(h, forcedOp.Id) == 2, "force：オプトアウトしていても端末があれば Prepared（Delivery あり）。端末なしは NoDevice（送れない正常な結果）");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Tables("Audits", "ManualNotificationOperations", "ManualNotificationPushAdmissions", "ManualNotificationPushDeliveries", "ManualNotificationPushPreparations", "ManualNotificationRecipients", "Messages"),
            "force が書く表は従来の表＋Push受付の3表だけ。実際：" + RoleChecks.Changed(snapshot, await RoleChecks.All(h)));
        var allAudits = string.Join("\n", (await h.Db(d => d.Audits.AsNoTracking().ToListAsync())).Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId));
        Check(!allAudits.Contains("SENTINEL") && !allAudits.Contains(Reason) && !allAudits.Contains("緊急の変更連絡") && await h.Db(d => d.Audits.CountAsync(a => a.Action == "ManualNotificationSent" && a.EntityId == E1)) >= 5, "監査には理由を入れない（種別とイベントIDだけ）");

        // ---- 冪等：同じ内容は保存済みの結果。理由違い・指定違いは409。再送はPushを増やさない --------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        var replay = await cm.Post(Url(E1), Body("強制", forceId, "force", Reason));
        Check(replay.Code == 200 && replay.Json().GetProperty("id").GetString() == forcedOp.Id && replay.Json().GetProperty("pushMode").GetString() == "force" && replay.Json().GetProperty("pushAdmitted").GetBoolean() && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "強制の再送は保存済みの結果（何も書かない）");
        var otherReason = await cm.Post(Url(E1), Body("強制", forceId, "force", "別の理由"));
        var otherMode = await cm.Post(Url(E1), Body("強制", forceId, "on"));
        var otherOff = await cm.Post(Url(E1), Body("強制", forceId, "off"));
        Check(otherReason.Code == 409 && Code(otherReason) == "requestId" && otherMode.Code == 409 && otherOff.Code == 409 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "理由違い・指定違いの同じ requestId は409 requestId（何も書かない）");

        // ---- 管理者（全体）も強制でき、200字の理由は通る。流量制限は管理者ごと -----------------------------------------------------------------
        var adminForced = await ca.Post(Url(E1), Body("管理者の強制", mode: "force", reason: new string('い', 200)));
        Check(adminForced.Code == 200 && (await Op(h, adminForced)).ForceReason!.Length == 200, "全体管理者も強制できる（200字の理由は通る）");

        // ---- 24時間3回：担当管理者の2回目・3回目は通り、4回目は429（forceLimit）。再送・off／on は数えない -----------------------------------------
        h.Clock.Advance(TimeSpan.FromHours(1));
        var second = await cm.Post(Url(E1), Body("強制2", mode: "force", reason: "2回目"));
        var third = await cm.Post(Url(E1), Body("強制3", mode: "force", reason: "3回目"));
        Check(second.Code == 200 && third.Code == 200, "同じ管理者の2回目・3回目の強制は通る");
        snapshot = await RoleChecks.All(h);
        var fourth = await cm.Post(Url(E1), Body("強制4", mode: "force", reason: "4回目の理由SENTINEL"));
        Check(fourth.Code == 429 && Code(fourth) == "forceLimit" && !fourth.Body.Contains("SENTINEL") && fourth.Headers.Contains("no-store") && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "4回目は429 forceLimit（入力を返さず何も書かない）");
        var replayAtLimit = await cm.Post(Url(E1), Body("強制", forceId, "force", Reason));
        Check(replayAtLimit.Code == 200 && replayAtLimit.Json().GetProperty("id").GetString() == forcedOp.Id, "上限に達していても、保存済みの強制の再送は結果を返す");
        Check((await cm.Post(Url(E1), Body("上限中のオン", mode: "on"))).Code == 200 && (await cm.Post(Url(E1), Body("上限中のオフ", mode: "off"))).Code == 200 && (await cm.Post(Url(E1), Body("上限中の省略"))).Code == 200, "上限中でも off／on／省略は送れる");
        var adminAgain = await ca.Post(Url(E1), Body("管理者の強制2", mode: "force", reason: "別の管理者の枠"));
        Check(adminAgain.Code == 200, "上限は管理者ごと（別の管理者の枠は独立）");
        h.Clock.Advance(TimeSpan.FromHours(22));
        Check((await cm.Post(Url(E1), Body("強制5", mode: "force", reason: "窓の内側"))).Code == 429, "最初の強制から24時間が過ぎる前（23時間後）はまだ429");
        h.Clock.Advance(TimeSpan.FromHours(2));
        Check((await cm.Post(Url(E1), Body("強制6", mode: "force", reason: "窓が過ぎた"))).Code == 200, "24時間が過ぎれば再び強制できる");

        // ---- 履歴：pushMode と pushAdmitted（理由は返さない） ------------------------------------------------------------------------------------------
        var history = await cm.Get(Url(E1));
        var items = history.Json().GetProperty("notifications").EnumerateArray().ToList();
        string Mode(string title) => items.First(i => i.GetProperty("title").GetString() == title).GetProperty("pushMode").GetString()!;
        bool Admitted(string title) => items.First(i => i.GetProperty("title").GetString() == title).GetProperty("pushAdmitted").GetBoolean();
        Check(history.Code == 200 && Mode("強制") == "force" && Admitted("強制") && Mode("オフ") == "off" && !Admitted("オフ") && Mode("省略") == "on" && Admitted("省略") && Mode("スイッチOFF") == "on" && !Admitted("スイッチOFF") && Mode("スイッチOFFで強制") == "force" && !Admitted("スイッチOFFで強制"),
            "履歴に pushMode（off／on／force）と pushAdmitted が出る。実際：" + history.Body[..Math.Min(400, history.Body.Length)]);
        Check(!history.Body.Contains("SENTINEL") && !history.Body.Contains("forceReason") && !history.Body.Contains("緊急の変更連絡"), "履歴へ強制の理由を出さない");
        Check(await h.Db(d => d.Set<ManualNotificationOperation>().CountAsync(o => o.PushMode == "Forced" && o.ForceReason == null)) == 0 && await h.Db(d => d.Set<ManualNotificationOperation>().CountAsync(o => o.PushMode != "Forced" && o.ForceReason != null)) == 0, "保存の不変条件：Forced ⇒ 理由あり、それ以外 ⇒ 理由なし");
    }
}
