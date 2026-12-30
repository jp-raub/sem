#pragma warning disable EF1002 // 表名・列名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 任意通知のメール送付（T58 PR-3）の受付の検査：入力 <c>mail</c>（省略可・真偽だけ）・冪等の正規形（省略＝従来と同一）・受付（Admission・配信行）・応答と履歴の形が変わらないこと・
/// 巻き戻し・強制の流量・監査・書く表の限定・秘密が応答・ログに出ないこと。実HTTP経路・合成DB・偽の時計。送信（ワーカー・文面・再試行）は tests/Sem.Notification.Checks/ManualMailChecks.cs。
/// </summary>
static class ManualNotificationMailChecks
{
    const string E1 = "mm-e1";
    const string Sentinel = "SENTINEL-MAIL-BODY-5b1d", Reason = "SENTINEL-MAIL-REASON-83cc";
    static string Url(string e) => $"/api/ui/events/{e}/notifications/manual";
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";
    static string Tables(params string[] names) => string.Join(",", names.OrderBy(x => x));
    static Dictionary<string, object?> Body(string title, string? id = null, object? mail = null, string? mode = null, string? reason = null, string body = "本文")
    {
        var d = new Dictionary<string, object?> { ["title"] = title, ["body"] = body, ["requestId"] = id ?? Guid.NewGuid().ToString() };
        if (mail is not null) d["mail"] = mail;
        if (mode is not null) d["pushMode"] = mode;
        if (reason is not null) d["forceReason"] = reason;
        return d;
    }
    static Task<int> Admissions(Harness h) => h.Db(d => d.Set<ManualNotificationMailAdmission>().CountAsync());
    static Task<int> MailRows(Harness h) => h.Db(d => d.Set<ManualNotificationMailDelivery>().CountAsync());

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.ManualNotificationUserPermitLimit = 100000; o.ManualNotificationPreviewUserPermitLimit = 100000; o.ManualNotificationHistoryUserPermitLimit = 100000; });
        var admin = await RoleChecks.Admin(h, "mm-admin"); var manager = await h.SeedUser("mm-manager"); var general = await h.SeedUser("mm-general");
        var optedIn = await h.SeedUser("mm-in"); var notIn = await h.SeedUser("mm-notin");
        await h.Db(async d =>
        {
            d.SessionEvents.Add(new SessionEvent
            {
                Id = E1, Title = "合成イベント", Location = "合成会場", Icon = "🎵", Description = "合成", DescriptionFormat = "text", AnnouncementMessage = "合成のお知らせ",
                ScheduledDate = "2031-01-02T13:00:30.123+09:00", PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1,
                Phases = [new EventPhase { Id = E1 + ":hidden", EventId = E1, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 }],
                Admins = [new EventAdmin { EventId = E1, UserId = manager.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }]
            });
            foreach (var u in new[] { optedIn, notIn }) d.EventSpectators.Add(new EventSpectator { EventId = E1, UserId = u.Id, RegisteredAt = "2026-01-01T00:00:00.000Z", RegisteredBy = u.Id });
            await d.SaveChangesAsync();
        });
        await h.Db(d => d.Database.ExecuteSqlRawAsync("INSERT INTO \"UserNotificationPreferences\" (\"UserId\",\"ManualPushOptedOut\",\"DailyDigestOptedOut\",\"ManualMailOptedIn\",\"Version\",\"ChangedAt\") VALUES ({0},0,0,1,1,0)", optedIn.Id));
        var (cm, _) = await h.Login(manager); var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general);

        // ---- 旧形式（mail なし）：従来と同じ結果。メールの行は作らない ------------------------------------------------------------------
        var snapshot = await RoleChecks.All(h);
        var legacyId = Guid.NewGuid().ToString();
        var legacy = await cm.Post(Url(E1), Body("旧形式", legacyId));
        Check(legacy.Code == 200 && await Admissions(h) == 0 && await MailRows(h) == 0 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Tables("Audits", "ManualNotificationOperations", "ManualNotificationRecipients", "Messages"), "mail なしの送信は、メールの表を書かない（従来と同じ表だけ）");
        var legacyKeys = string.Join(",", legacy.Json().EnumerateObject().Select(p => p.Name).Order());
        Check(legacyKeys == "id,mail,pushAdmitted,pushMode,recipientCount,sentAt" && !legacy.Json().GetProperty("mail").GetBoolean(), "応答に mail（メールを受け付けたか）を足した（T58 PR-4）。旧形式（mail なし）は false。実際：" + legacyKeys);
        var legacyAgain = await cm.Post(Url(E1), Body("旧形式", legacyId, mail: false));
        Check(legacyAgain.Code == 200 && legacyAgain.Json().GetProperty("id").GetString() == legacy.Json().GetProperty("id").GetString(), "mail:false は省略と同じ正規形（旧キーの再送が409にならず、同じ結果）");

        // ---- 入力検査：mail は真偽だけ ------------------------------------------------------------------------------------------
        snapshot = await RoleChecks.All(h);
        foreach (var (label, value) in new (string, string)[] { ("文字列", "\"true\""), ("null", "null"), ("数値", "1"), ("配列", "[true]"), ("オブジェクト", "{}"), ("0", "0") })
        {
            var r = await cm.Send(HttpMethod.Post, Url(E1), "{\"title\":\"t\",\"body\":\"b\",\"requestId\":\"11111111-1111-1111-1111-111111111111\",\"mail\":" + value + "}");
            Check(r.Code == 400 && Code(r) == "mail", $"mail が{label}なら400（mail）。実際：{r.Code} {r.Body}");
        }
        var dupField = await cm.Send(HttpMethod.Post, Url(E1), """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","mail":true,"mail":false}""");
        Check(dupField.Code == 400 && Code(dupField) == "body", "mail の重複は400（body）");
        var unknown = await cm.Send(HttpMethod.Post, Url(E1), """{"title":"t","body":"b","requestId":"11111111-1111-1111-1111-111111111111","mail":true,"mails":true}""");
        Check(unknown.Code == 400 && Code(unknown) == "body" && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "未知の項目は400（body）。入力検査の失敗では何も書かない");
        var denied = await cg.Post(Url(E1), Body("一般", mail: true));
        Check(denied.Code == 404 && RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == "", "権限のない利用者の mail:true は404で何も書かない");

        // ---- mail:true：受付（Admission＋受け取りが有効な人だけの配信行）。書く表を限定 ---------------------------------------------------
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        snapshot = await RoleChecks.All(h);
        var id = Guid.NewGuid().ToString();
        var on = await cm.Post(Url(E1), Body("メール", id, mail: true, body: Sentinel));
        var opId = on.Json().GetProperty("id").GetString()!;
        Check(on.Code == 200 && string.Join(",", on.Json().EnumerateObject().Select(p => p.Name).Order()) == legacyKeys && on.Json().GetProperty("recipientCount").GetInt32() == 2, "mail:true でも応答の形・宛先人数（受信箱の宛先）は同じ");
        Check(RoleChecks.Changed(snapshot, await RoleChecks.All(h)) == Tables("Audits", "ManualNotificationMailAdmissions", "ManualNotificationMailDeliveries", "ManualNotificationOperations", "ManualNotificationRecipients", "Messages"), "mail:true が書く表は従来の表＋メールの2表だけ（Push・他の通知の表は書かない）");
        Check(on.Json().GetProperty("mail").GetBoolean(), "mail:true の応答は mail:true（メールを受け付けた）");
        var adm = await h.Db(d => d.Set<ManualNotificationMailAdmission>().AsNoTracking().SingleAsync());
        var rows = await h.Db(d => d.Set<ManualNotificationMailDelivery>().AsNoTracking().ToListAsync());
        var optedRecipient = await h.Db(d => d.Set<ManualNotificationRecipient>().AsNoTracking().SingleAsync(r => r.OperationId == opId && r.UserId == optedIn.Id));
        Check(adm.OperationId == opId && adm.Mode == "On" && adm.ExpiresAt == adm.AcceptedAt + 24 * 3600 && rows.Count == 1 && rows[0].RecipientId == optedRecipient.Id && rows[0].Status == "Pending", "Admission（On・24時間）と、受け取りを有効にしている人だけの配信行（Pending）");
        var audit = await h.Db(d => d.Audits.AsNoTracking().Where(a => a.Action == ManualNotificationService.SentAction).OrderByDescending(a => a.At).ToListAsync());
        Check(audit.All(a => a.EntityId == E1) && audit.Count == 2, "監査は従来どおり種別とイベントIDだけ（mail を書かない）");

        // 冪等：同じ内容の再送は保存済みの結果。mail だけ違う再送は409（mail が増えても受付を作らない）。
        var again = await cm.Post(Url(E1), Body("メール", id, mail: true, body: Sentinel));
        Check(again.Json().GetProperty("mail").GetBoolean(), "冪等の再送でも mail は保存済みの結果（true）");
        Check(again.Code == 200 && again.Json().GetProperty("id").GetString() == opId && await Admissions(h) == 1 && await MailRows(h) == 1, "同じ内容の再送は同じ結果で、Admission・配信行は増えない");
        var flip = await cm.Post(Url(E1), Body("メール", id, mail: false, body: Sentinel));
        var flipOn = await cm.Post(Url(E1), Body("旧形式", legacyId, mail: true));
        Check(flip.Code == 409 && Code(flip) == "requestId" && flipOn.Code == 409 && Code(flipOn) == "requestId" && await Admissions(h) == 1 && await MailRows(h) == 1, "mail だけ違う再送は409（requestId）で何も増えない");
        var par = Body("並列", mail: true);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => cm.Post(Url(E1), par)));
        Check(results.All(r => r.Code == 200 && r.Json().GetProperty("id").GetString() == results[0].Json().GetProperty("id").GetString()) && await Admissions(h) == 2 && await MailRows(h) == 2, "並行の同じ送信でも Admission・配信行は1回分だけ");

        // ---- pushMode との組み合わせ・強制：Admission の Mode ---------------------------------------------------------------------
        var off = await cm.Post(Url(E1), Body("メールだけ", mail: true, mode: "off"));
        var offAdm = await h.Db(d => d.Set<ManualNotificationMailAdmission>().AsNoTracking().SingleAsync(a => a.OperationId == off.Json().GetProperty("id").GetString()!));
        Check(off.Code == 200 && offAdm.Mode == "On" && off.Json().GetProperty("pushMode").GetString() == "off" && await h.Db(d => d.Set<ManualNotificationPushAdmission>().CountAsync()) == 0, "pushMode off＋mail:true：メールだけ受け付け、Push の受付は作らない");
        var forcedBefore = await MailRows(h);
        var forced = await ca.Post(Url(E1), Body("強制", mail: true, mode: "force", reason: Reason));
        var forcedAdm = await h.Db(d => d.Set<ManualNotificationMailAdmission>().AsNoTracking().SingleAsync(a => a.OperationId == forced.Json().GetProperty("id").GetString()!));
        Check(forced.Code == 200 && forced.Json().GetProperty("pushMode").GetString() == "force" && forcedAdm.Mode == "On" && await MailRows(h) == forcedBefore + 1 && await h.Db(d => d.Set<ManualNotificationMailAdmission>().CountAsync(a => a.Mode != "On")) == 0, "force＋mail:true：Push だけが強制で、メールは受け取りを有効にした1人にだけ（Admission は On。Forced を作らない）");
        var forcedNoMail = await ca.Post(Url(E1), Body("強制のみ", mode: "force", reason: Reason));
        Check(forcedNoMail.Code == 200 && await Admissions(h) == 4 && await MailRows(h) == forcedBefore + 1, "強制Pushだけ（mail なし）はメールの行を作らない");

        // ---- 強制の流量（24時間に3回）は mail の有無・メールだけの送信で変わらない ----------------------------------------------------------
        var limitOne = await ca.Post(Url(E1), Body("強制3", mail: true, mode: "force", reason: Reason));
        var limitTwo = await ca.Post(Url(E1), Body("強制4", mail: true, mode: "force", reason: Reason));
        Check(limitOne.Code == 200 && limitTwo.Code == 429 && Code(limitTwo) == "forceLimit", "強制は mail の有無に関わらず24時間3回まで（4回目は429 forceLimit）。実際：" + limitTwo.Code);
        var mailOnlyMany = true;
        for (var i = 0; i < 5; i++) mailOnlyMany &= (await ca.Post(Url(E1), Body("メール" + i, mail: true))).Code == 200;
        Check(mailOnlyMany, "強制でないメール送信は強制の回数を消費しない（5回続けて成功）");

        // ---- 履歴・プレビューの形は変えない ----------------------------------------------------------------------------------------------
        var history = await cm.Get(Url(E1));
        var hk = string.Join(",", history.Json().GetProperty("notifications").EnumerateArray().First().EnumerateObject().Select(p => p.Name).Order());
        Check(history.Code == 200 && hk == "body,confirm,confirmedCount,id,mail,pushAdmitted,pushMode,recipientCount,sentAt,title", "履歴の各行に mail を足した（T58 PR-4）。実際：" + hk);
        var histItems = history.Json().GetProperty("notifications").EnumerateArray().ToArray();
        bool MailOf(string opId2) => histItems.First(i => i.GetProperty("id").GetString() == opId2).GetProperty("mail").GetBoolean();
        Check(MailOf(opId) && !MailOf(legacy.Json().GetProperty("id").GetString()!), "履歴の mail は、メールを受け付けた操作だけ true");
        var preview = await cm.Post(Url(E1) + "/preview", new Dictionary<string, object?>());
        Check(preview.Code == 200 && string.Join(",", preview.Json().EnumerateObject().Select(p => p.Name).Order()) == "recipientCount,recipientMax" && preview.Json().GetProperty("recipientCount").GetInt32() == 2, "プレビューの形・人数（受け取りの有無に関わらない宛先全員）は変えない");

        // ---- 秘密：宛先・本文・理由が応答・ログに出ない -------------------------------------------------------------------------------------
        var all = string.Join("\n", new[] { on.Body, again.Body, forced.Body, history.Body, preview.Body });
        Check(!all.Contains("example.invalid") && !all.Contains(Reason) && !h.Logs.Text.Contains(Reason) && !h.Logs.Text.Contains(Sentinel) && !h.Logs.Text.Contains("example.invalid"), "応答・ログへ宛先メール・強制の理由・本文を出さない（本文は履歴の本人の管理者向け表示を除く）");

        // ---- 巻き戻し：受付の途中で失敗したら、受信箱・Push・メールのどれも残らない ----------------------------------------------------------
        var before = await RoleChecks.All(h);
        await h.Db(d => d.Database.ExecuteSqlRawAsync("CREATE TRIGGER mm_fail BEFORE INSERT ON \"ManualNotificationMailDeliveries\" BEGIN SELECT RAISE(ABORT, 'synthetic'); END"));
        var failed = await cm.Post(Url(E1), Body("失敗", mail: true));
        await h.Db(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER mm_fail"));
        Check(failed.Code >= 500 && RoleChecks.Changed(before, await RoleChecks.All(h)) == "" && !failed.Body.Contains("synthetic"), "メールの受付に失敗したら全体を巻き戻す（受信箱・操作・Admission・監査のどれも残らない）。実際：" + failed.Code);
    }
}
