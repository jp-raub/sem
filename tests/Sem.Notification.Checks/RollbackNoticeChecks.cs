using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication.Mail;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// ロールバック後の参加登録変更の知らせ（T57 PR⑤）の送信側の検査：強制メール（<c>EventRollbackMails</c>）の送信・再確認・重複防止・再試行・期限切れ・保持日数削除、強制Push（全体スイッチOFFでも送る＝Q26=B・オプトアウトを無視）、
/// 受信箱・Pushの作成（<c>EventRollbackNotice</c>）、本文に理由・操作者名・他人の情報が入らないこと、<b>任意通知など他の通知の既存の抑止規則が変わらないこと</b>。
/// FakeClock・偽の <see cref="ISemEmailSender"/>・偽のPush送信器・一時SQLiteだけ（実SMTP・実メール・実Pushへは接続しない）。ワーカーは <c>RunOnceAsync</c> を直接呼ぶ。
/// 実行トランザクションとの原子性・宛先の決定（実行API経由）は tests/Sem.EventAdmin.Checks（EventRollbackNoticeChecks）で確かめる。
/// </summary>
static class RollbackNoticeChecks
{
    const long Window = 24 * 3600; // メール配信の期限＝実行から24時間
    static string Op(char c) => "erb:" + new string(c, 64);
    static string MailId(string op, string userId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("t|" + op + "|" + userId)));

    public static async Task RunAsync()
    {
        await MailRecipientsAsync();
        await MailResultsAsync();
        await MailExpiryAsync();
        await MailRetentionAsync();
        await PushForcedAsync();
        await OtherNotificationsUnchangedAsync();
    }

    static Task AddOp(Env e, string op, string actorId) => e.Sql(
        "INSERT INTO \"EventRollbackOperations\" (\"Id\",\"EventId\",\"ActorId\",\"RequestHash\",\"SnapshotId\",\"SnapshotKind\",\"SnapshotAt\",\"PreRollbackSnapshotId\",\"PreRollbackAt\",\"PreviewFingerprint\",\"Reason\",\"AffectedUsers\",\"NotificationState\",\"AcceptedAt\",\"ResultJson\") " +
        "VALUES ({0},{1},{2},{3},{4},'auto',0,{5},0,{6},'機密の理由SENTINEL-REASON',1,'Queued',{7},'{{}}')", op, Env.EventId, actorId, new string('a', 64), new string('b', 32), new string('c', 32), new string('d', 64), e.Clock.Unix);

    static Task AddMail(Env e, string op, string userId, string status = "Pending", long? due = null, long? expires = null, int attempts = 0) => e.Db(async d =>
    {
        var now = e.Clock.Unix;
        d.Set<EventRollbackMail>().Add(new EventRollbackMail
        {
            Id = MailId(op, userId), OperationId = op, EventId = Env.EventId, UserId = userId, ChangedAt = now, Due = due ?? now, Expires = expires ?? now + Window,
            Status = status, Attempts = attempts, Claim = status == "Sending" ? "c" : null, LeaseUntil = status == "Sending" ? now - 1 : null, SentAt = status == "Sent" ? now : null
        });
        await d.SaveChangesAsync();
    });

    static Task<List<EventRollbackMail>> Mails(Env e) => e.Db(d => d.Set<EventRollbackMail>().AsNoTracking().OrderBy(x => x.UserId).ToListAsync());
    static Task<int> Cycle(Env e, FakeMailSender m) => e.NewWorker(mail: m).RunOnceAsync(CancellationToken.None);
    static string Email(U u) => u.Id[2..] + "@example.invalid";

    // ---- 宛先・強制・本文 ----
    static async Task MailRecipientsAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedUser("a"); var b = await e.SeedUser("b"); var c = await e.SeedUser("c"); var d = await e.SeedUser("d"); var admin = e.Admin;
        await AddOp(e, Op('1'), admin.Id);
        foreach (var u in new[] { a, b, c, d }) await AddMail(e, Op('1'), u.Id);
        // 全体のPush・個別のメール設定・オプトアウトはすべて無い／OFF：d は任意通知のPushをオプトアウトし、イベントのメール設定もすべてOFF。
        await e.OptOut(d);
        await e.Db(async db => { db.Set<EventNotificationSetting>().Add(new EventNotificationSetting { EventId = Env.EventId, UserId = d.Id, PushOpening = false, PushPreparation = false, PushPartStart = false, MailOpening = false, MailPreparation = false, MailPartStart = false, Version = 1, ChangedAt = 1 }); await db.SaveChangesAsync(); });
        await e.Sql("UPDATE \"AspNetUsers\" SET \"Email\"={0} WHERE \"Id\"={1}", "new-a@example.invalid", a.Id); // 送信時点のアドレスへ送る（途中で変えた人にも届く）
        await e.Sql("UPDATE \"AspNetUsers\" SET \"Enabled\"=0 WHERE \"Id\"={0}", b.Id); // 送信時点で無効
        await e.Sql("UPDATE \"AspNetUsers\" SET \"EmailConfirmed\"=0 WHERE \"Id\"={0}", c.Id); // 送信時点でメール未確認
        var mail = new FakeMailSender();
        await Cycle(e, mail);
        var rows = (await Mails(e)).ToDictionary(x => x.UserId);
        Check(mail.Count == 2 && mail.Calls.Select(x => x.To).Order().SequenceEqual(new[] { "new-a@example.invalid", Email(d) }.Order()), "送るのは有効かつメール確認済みの人だけ。宛先は送信時点の確認済みアドレス");
        Check(rows[a.Id].Status == "Sent" && rows[d.Id].Status == "Sent" && rows[a.Id].SentAt == e.Clock.Unix && rows[a.Id].Attempts == 1 && rows[a.Id].Claim is null, "送った行は Sent・SentAt・試行1回・claimなし");
        Check(rows[b.Id] is { Status: "Cancelled", Error: "User" } && rows[c.Id] is { Status: "Cancelled", Error: "User" }, "無効・メール未確認の人へは送らず Cancelled（User）");
        Check(rows[d.Id].Status == "Sent", "強制：任意通知のPushをオプトアウトし、メール設定もすべてOFFの人へも送る");
        var body = mail.Calls.Select(x => x.Body + "\n" + x.Subject).ToArray();
        Check(body.All(t => t.Contains("合成イベント") && t.Contains("参加登録") && t.Contains(EventRollbackNotice.OptOutNotice) && t.Contains("管理者の操作") && t.Contains("（日本時間）")), "本文：参加登録が変更された旨・イベント名・日時・オプトアウトを無視して送っている旨");
        Check(body.All(t => !t.Contains("SENTINEL-REASON") && !t.Contains("機密") && !t.Contains("理由") && !t.Contains(admin.Id) && !t.Contains("合成 admin") && !t.Contains(a.Id) && !t.Contains(b.Id) && !t.Contains("合成 a") && !t.Contains("合成 b") &&
                                  !t.Contains("http") && !t.Contains(Op('1')) && !t.Contains("erb:") && !t.Contains("@example.invalid") && !t.Contains("mrb:")), "本文に理由・操作者名・操作者ID・他人の氏名・メール・URL・内部IDが入らない");
        Check(mail.Calls.Select(x => x.MessageId).Distinct().Count() == 2, "宛先ごとに別の Message-ID");

        // 重複送信の防止：周期を重ねても・別ワーカーが同時に動いても一度だけ。同じ (操作, 利用者) の行は二重に作れない。
        await Cycle(e, mail); await Cycle(e, mail);
        await Task.WhenAll(new[] { e.NewWorker(mail: mail), e.NewWorker(mail: mail) }.Select(w => w.RunOnceAsync(CancellationToken.None)));
        Check(mail.Count == 2, "送信済みの行は再び送らない（周期の重なり・同時のワーカーでも一度だけ）");
        var dup = false;
        try { await e.Db(async db => { db.Set<EventRollbackMail>().Add(new EventRollbackMail { Id = new string('9', 64), OperationId = Op('1'), EventId = Env.EventId, UserId = a.Id, ChangedAt = 1, Due = 1, Expires = 2 }); await db.SaveChangesAsync(); }); }
        catch (DbUpdateException) { dup = true; }
        Check(dup, "同じ (操作, 利用者) の配信行は一意索引で二重に作れない");
    }

    // ---- 結果：再試行・期限・恒久失敗・未設定・lease切れ ----
    static async Task MailResultsAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedUser("a"); var p = await e.SeedUser("p"); var n = await e.SeedUser("n"); var l = await e.SeedUser("l");
        await AddOp(e, Op('2'), e.Admin.Id);
        await AddMail(e, Op('2'), a.Id);
        var m = new FakeMailSender { Behavior = _ => EmailSendOutcome.TransientFailure };
        await Cycle(e, m);
        var r = (await Mails(e)).Single();
        Check(r.Status == "Pending" && r.Error == "Transient" && r.Attempts == 1 && r.Due == e.Clock.Unix + 60 && r.Claim is null, "一時的な失敗は Pending に戻し、60秒後へ（試行1回）");
        await Cycle(e, m);
        Check(m.Count == 1, "期日（Due）が来るまで再送しない");
        var expectedBackoff = new[] { 300, 900, 3600 };
        for (var i = 0; i < 3; i++)
        {
            e.Clock.Advance(TimeSpan.FromSeconds((await Mails(e)).Single().Due - e.Clock.Unix));
            await Cycle(e, m);
            r = (await Mails(e)).Single();
            Check(r.Status == "Pending" && r.Attempts == i + 2 && r.Due == e.Clock.Unix + expectedBackoff[i], $"再試行 {i + 2} 回目の後は {expectedBackoff[i]} 秒後へ（1／5／15／60分）");
        }
        e.Clock.Advance(TimeSpan.FromSeconds(r.Due - e.Clock.Unix));
        await Cycle(e, m);
        r = (await Mails(e)).Single();
        Check(r.Status == "Failed" && r.Error == "RetryLimit" && r.Attempts == 5 && m.Count == 5, "試行5回で Failed（RetryLimit）。それ以上は送らない");
        Check(m.Calls.Select(x => x.MessageId).Distinct().Count() == 1, "再試行でも Message-ID は同じ");
        e.Clock.Advance(TimeSpan.FromHours(2)); await Cycle(e, m);
        Check(m.Count == 5, "Failed の行は再び送らない");

        // 恒久失敗
        await AddMail(e, Op('2'), p.Id);
        var perm = new FakeMailSender { Behavior = _ => EmailSendOutcome.PermanentFailure };
        await Cycle(e, perm);
        Check((await Mails(e)).Single(x => x.UserId == p.Id) is { Status: "Failed", Error: "Permanent" }, "恒久失敗は Failed（Permanent）。再送しない");

        // 未設定（送信器なし＝DisabledEmailSender）：成功にせず、試行を消費せず、期限で Cancelled（Expired）。
        await AddMail(e, Op('2'), n.Id);
        await e.NewWorker(mail: null).RunOnceAsync(CancellationToken.None);
        var nc = (await Mails(e)).Single(x => x.UserId == n.Id);
        Check(nc.Status == "Pending" && nc.Error == "NotConfigured" && nc.Attempts == 0 && nc.SentAt is null && nc.Due == e.Clock.Unix + 60, "SMTP未設定は Pending のまま（NotConfigured）。試行を消費せず、送信済みにしない");
        e.Clock.Advance(TimeSpan.FromSeconds(Window + 1));
        var late = new FakeMailSender();
        await Cycle(e, late);
        Check(late.Count == 0 && (await Mails(e)).Single(x => x.UserId == n.Id) is { Status: "Cancelled", Error: "Expired", SentAt: null }, "期限（実行から24時間）を過ぎたら送らず Cancelled（Expired）");

        // lease切れの Sending：claim が切れて Pending に戻り、再送される（結果不明は再送を許容）。
        await AddMail(e, Op('2'), l.Id, status: "Sending", attempts: 1);
        var again = new FakeMailSender();
        await Cycle(e, again);
        Check(again.Count == 1 && (await Mails(e)).Single(x => x.UserId == l.Id) is { Status: "Sent", Attempts: 2 }, "lease切れの Sending は回復して送られる");
    }

    // ---- 送信直前の期限・表示権限 ----
    static async Task MailExpiryAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedUser("a"); var b = await e.SeedUser("b");
        await AddOp(e, Op('3'), e.Admin.Id);
        await AddMail(e, Op('3'), a.Id, due: e.Clock.Unix - 100, expires: e.Clock.Unix - 1); // 期限切れの Pending
        var m = new FakeMailSender();
        await Cycle(e, m);
        Check(m.Count == 0 && (await Mails(e)).Single() is { Status: "Cancelled", Error: "Expired" }, "期限切れの Pending は送らず Cancelled（Expired）");
        // Q36=A：非公開（開催前でフェーズが Hidden）のイベントでも、ロールバックの知らせは影響を受けた人（管理者以外）へ送る（公開前へ戻した結果も知らせる）。
        await e.Sql("UPDATE \"SessionEvents\" SET \"ScheduledDate\"={0} WHERE \"Id\"={1}", "2031-01-01T00:00:00Z", Env.EventId);
        await AddMail(e, Op('3'), b.Id);
        var hidden = new FakeMailSender();
        await Cycle(e, hidden);
        var row = (await Mails(e)).Single(x => x.UserId == b.Id);
        Check(hidden.Count == 1 && row is { Status: "Sent" }, "利用者に見えない（Hidden）イベントでも、ロールバックの知らせのメールは送る（NotVisible で落とさない）。実際：" + row.Status + "/" + row.Error);
    }

    // ---- 保持日数による削除（完了状態かつ期限超過だけ。Pending・Sending・期限内は残る。操作記録・受信箱は消さない） ----
    static async Task MailRetentionAsync()
    {
        await using var e = await Env.StartAsync();
        var u = new[] { await e.SeedUser("r1"), await e.SeedUser("r2"), await e.SeedUser("r3"), await e.SeedUser("r4"), await e.SeedUser("r5"), await e.SeedUser("r6") };
        await AddOp(e, Op('4'), e.Admin.Id);
        var now = e.Clock.Unix;
        await AddMail(e, Op('4'), u[0].Id, "Sent", expires: now - 100); await AddMail(e, Op('4'), u[1].Id, "Cancelled", expires: now - 100); await AddMail(e, Op('4'), u[2].Id, "Failed", expires: now - 100);
        await AddMail(e, Op('4'), u[3].Id, "Pending", due: now + 100000, expires: now + 100000); await AddMail(e, Op('4'), u[4].Id, "Sent", expires: now + 1000);
        await e.Db(async d => { d.Set<EventRollbackMail>().Add(new EventRollbackMail { Id = MailId(Op('4'), u[5].Id), OperationId = Op('4'), EventId = Env.EventId, UserId = u[5].Id, ChangedAt = now, Due = now + 100000, Expires = now - 100, Status = "Sending", Attempts = 1, Claim = "c", LeaseUntil = now + 100000 }); await d.SaveChangesAsync(); });
        await e.Sql("INSERT OR REPLACE INTO \"ServiceSettings\" (\"Id\",\"Name\",\"Description\",\"RowVersion\",\"DeliveryRetentionDays\") VALUES (1,'合成','',1,0)");
        await e.NewWorker(mail: new FakeMailSender()).RunOnceAsync(CancellationToken.None);
        var left = (await Mails(e)).Select(x => x.UserId).Order().ToArray();
        Check(left.SequenceEqual(new[] { u[3].Id, u[4].Id, u[5].Id }.Order()), "完了状態（Sent／Cancelled／Failed）かつ期限超過の3件だけ削除する。Pending・期限内・送信中は残る。実際：" + left.Length);
        Check(await e.Db(d => d.Set<EventRollbackOperation>().CountAsync()) == 1, "実行の操作記録は消さない");
    }

    // ---- 受信箱・強制Push（Q26=B） ----
    static async Task Notify(Env e, string op, U actor, params U[] users)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = Path.Combine(e.Dir, "n.db"), ForeignKeys = true, DefaultTimeout = 30, Pooling = false }.ToString();
        using var c = new SqliteConnection(cs); c.Open();
        using var tx = c.BeginTransaction(deferred: false);
        await EventRollbackNotice.NotifyAsync(e.Provider, c, tx, new RollbackNoticeRequest(op, Env.EventId, actor.Id, e.Clock.Unix, e.Clock.Unix - 3600, users.Select(x => x.Id).ToArray()), CancellationToken.None);
        tx.Commit();
    }

    static async Task PushForcedAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedAttendee("a"); var b = await e.SeedAttendee("b"); var c = await e.SeedAttendee("c", device: false);
        await e.OptOut(b.User); // 任意通知のPushをオプトアウト
        var actor = await e.SeedUser("plain"); // 全体管理者でも担当管理者でもない操作者（権限に関わらず送る）
        Check(await e.Db(d => d.Set<ManualNotificationPushActivation>().CountAsync()) == 0, "（前提）全体スイッチは行なし＝OFF");
        await Notify(e, Op('5'), actor, a.User, b.User, c.User);
        var opId = EventRollbackNotice.OperationIdFor(Op('5'));
        var operation = await e.Db(d => d.Set<ManualNotificationOperation>().AsNoTracking().SingleAsync());
        Check(operation.Id == opId && opId.StartsWith("mrb:") && opId.Length == 68 && operation.PushMode == "Forced" && operation.ForceReason == EventRollbackNotice.ForceReasonWord && operation.RecipientCount == 3 && operation.EventId == Env.EventId, "知らせの操作行：mrb:・強制（Forced）・固定語の理由・宛先3人");
        Check(!operation.Subject.Contains("SENTINEL") && operation.Body.Contains(EventRollbackNotice.OptOutNotice) && operation.Body.Contains("合成イベント"), "操作行の件名・本文にオプトアウト無視の明記とイベント名がある");
        var messages = await e.Db(d => d.Messages.AsNoTracking().Where(m => m.Title == EventRollbackNotice.Subject).ToListAsync());
        Check(messages.Count == 3 && messages.Select(m => m.UserId).Order().SequenceEqual(new[] { a.User.Id, b.User.Id, c.User.Id }.Order()) && messages.All(m => m.Body == operation.Body && m.Body.Contains(EventRollbackNotice.OptOutNotice)), "受信箱は宛先3人へ常に配信（オプトアウト・端末なしでも）。本文に明記");
        Check(messages.All(m => !m.Body.Contains(actor.Id) && !m.Body.Contains("合成 plain") && !m.Body.Contains("理由") && !m.Body.Contains(a.User.Id) && !m.Body.Contains("合成 a") && !m.Body.Contains("@")), "本文に操作者・他人の情報・理由が入らない");
        var preps = await e.Db(d => d.Set<ManualNotificationPushPreparation>().AsNoTracking().ToListAsync());
        var recipients = await e.Db(d => d.Set<ManualNotificationRecipient>().AsNoTracking().ToListAsync());
        string OutcomeOf(U u) => preps.Single(p => p.RecipientId == recipients.Single(r => r.UserId == u.Id).Id).Outcome;
        Check(OutcomeOf(a.User) == "Prepared" && OutcomeOf(b.User) == "Prepared" && OutcomeOf(c.User) == "NoDevice", "Push：端末のある人は Prepared（オプトアウト中でも）、端末のない人は NoDevice（送れないことが分かる）");
        Check(await e.Db(d => d.Set<ManualNotificationPushAdmission>().CountAsync()) == 0 && (await e.Deliveries()).Count == 2, "全体スイッチ（Activation・Admission）を使わずに、端末2台ぶんの配信行を作る");
        await e.NewWorker().RunOnceAsync(CancellationToken.None);
        var ds = await e.Deliveries();
        Check(e.Sender.Count == 2 && ds.All(x => x.State == "Accepted"), "全体スイッチがOFFでも、オプトアウト中でも、強制Pushを送る（Q26=B）。実際：" + e.Sender.Count + " " + string.Join(",", ds.Select(x => x.State + "/" + x.Reason)));
        Check(e.Sender.Calls.Select(x => x.Endpoint).Order().SequenceEqual(new[] { a.Endpoint, b.Endpoint }.Order()), "送った先は端末のある2人だけ");

        // Q36=A：イベントが一般の参加者に見えなくなっても（Hidden）、ロールバックの知らせの強制Pushは送る（表示権限は見ない）。
        await e.Sql("UPDATE \"SessionEvents\" SET \"ScheduledDate\"={0} WHERE \"Id\"={1}", "2031-01-01T00:00:00Z", Env.EventId);
        await e.Sql("UPDATE \"ManualNotificationPushDeliveries\" SET \"State\"='Pending',\"Attempts\"=0,\"ProviderAcceptedAt\"=NULL,\"Reason\"='Prepared',\"DueAt\"={0}", e.Clock.Unix);
        var beforeHidden = e.Sender.Count;
        await e.NewWorker().RunOnceAsync(CancellationToken.None);
        var hiddenDs = await e.Deliveries();
        Check(e.Sender.Count == beforeHidden + 2 && hiddenDs.All(x => x.State == "Accepted"), "イベントが Hidden でも、ロールバックの知らせの強制Pushは送る（NotVisible で抑止しない）。実際：" + string.Join(",", hiddenDs.Select(x => x.State + "/" + x.Reason)));
        await e.Sql("UPDATE \"SessionEvents\" SET \"ScheduledDate\"={0} WHERE \"Id\"={1}", "2026-10-25T00:00:00Z", Env.EventId);

        // 送信直前の再確認：無効になった人・期限切れ・stamp変更へは送らない（強制でも本人の安全は守る）。
        await e.Sql("UPDATE \"ManualNotificationPushDeliveries\" SET \"State\"='Pending',\"Attempts\"=0,\"ProviderAcceptedAt\"=NULL,\"DueAt\"={0}", e.Clock.Unix);
        await e.Sql("UPDATE \"AspNetUsers\" SET \"Enabled\"=0 WHERE \"Id\"={0}", a.User.Id);
        await e.Sql("UPDATE \"AspNetUsers\" SET \"SecurityStamp\"='changed' WHERE \"Id\"={0}", b.User.Id);
        var before = e.Sender.Count;
        await e.NewWorker().RunOnceAsync(CancellationToken.None);
        var re = (await e.Deliveries()).ToDictionary(x => x.DeviceId);
        Check(e.Sender.Count == before && re[a.DeviceId] is { State: "Suppressed", Reason: "User" } && re[b.DeviceId] is { State: "Suppressed", Reason: "Stamp" }, "送信時点で無効・stamp変更の人へは送らない（Suppressed）");
        await e.Sql("UPDATE \"ManualNotificationPushDeliveries\" SET \"State\"='Pending',\"Reason\"='Prepared',\"DueAt\"={0}", e.Clock.Unix);
        await e.Sql("UPDATE \"AspNetUsers\" SET \"Enabled\"=1 WHERE \"Id\"={0}", a.User.Id);
        e.Clock.Advance(TimeSpan.FromSeconds(ManualPushPlanner.AdmissionSeconds + 1));
        await e.NewWorker().RunOnceAsync(CancellationToken.None);
        Check(e.Sender.Count == before && (await e.Deliveries()).All(x => x.State == "Expired"), "受付から600秒を過ぎたら送らない（Expired）。成功にしない");
    }

    // ---- 他の通知の抑止規則は変えない ----
    static async Task OtherNotificationsUnchangedAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedAttendee("a"); var b = await e.SeedAttendee("b");
        await e.OptOut(b.User);
        // 全体スイッチOFF：任意通知（強制を含む）は従来どおり何も作らない。ロールバックの知らせだけが作る。
        var sentOff = await e.Send("任意通知", pushMode: ManualNotificationRules.ModeForced, forceReason: "合成の理由");
        Check(sentOff.Status == ManualNotificationStatus.Ok && sentOff.Sent is { PushAdmitted: false } && (await e.Deliveries()).Count == 0 && await e.Db(d => d.Set<ManualNotificationPushAdmission>().CountAsync()) == 0, "全体スイッチOFFの間、任意通知の強制Pushは従来どおり受け付けない（Admission・配信行なし）");
        await Notify(e, Op('6'), e.Admin, a.User, b.User);
        Check((await e.Deliveries()).Count == 2, "同じOFFの間でも、ロールバックの知らせのPushだけは配信行を作る");
        // 全体スイッチON→任意通知の強制を送る→OFFにする：任意通知の配信は従来どおり Suppressed（Deactivated）、ロールバックの知らせは送られる。
        var on = await e.SetSwitch(true, 0);
        Check(on.Status == EventAdminStatus.Ok, "（準備）全体スイッチをON：" + on.Status);
        var sentOn = await e.Send("任意通知2", pushMode: ManualNotificationRules.ModeForced, forceReason: "合成の理由");
        Check(sentOn.Sent is { PushAdmitted: true }, "全体スイッチONなら任意通知の強制Pushを従来どおり受け付ける");
        var off = await e.SetSwitch(false, 1);
        Check(off.Status == EventAdminStatus.Ok, "（準備）全体スイッチをOFF：" + off.Status);
        await e.NewWorker().RunOnceAsync(CancellationToken.None);
        var rollbackOp = EventRollbackNotice.OperationIdFor(Op('6'));
        var rows = await e.Db(async d => await d.Set<ManualNotificationPushDelivery>().AsNoTracking().Join(d.Set<ManualNotificationRecipient>(), x => x.RecipientId, r => r.Id, (x, r) => new { x.State, x.Reason, r.OperationId }).ToListAsync());
        Check(rows.Where(x => x.OperationId == rollbackOp).All(x => x.State == "Accepted") && rows.Count(x => x.OperationId == rollbackOp) == 2, "OFFにした後も、ロールバックの知らせのPushは送られる");
        Check(rows.Where(x => x.OperationId != rollbackOp).All(x => x is { State: "Suppressed", Reason: "Deactivated" }) && rows.Count(x => x.OperationId != rollbackOp) == 2, "任意通知のPushは従来どおり全体スイッチOFFで抑止される（Suppressed／Deactivated）");

        // 強制の回数制限（1管理者あたり24時間に3回）にも、任意通知の履歴にも、ロールバックの知らせは数えない。
        using var scope = e.Provider.CreateScope();
        var history = await new ManualNotificationService(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), e.Clock).HistoryAsync(new Sem.Authentication.AccountPasskeySession(e.Admin.Id, e.AdminSession, e.Admin.Stamp), Env.EventId, CancellationToken.None);
        Check(history.Status == ManualNotificationStatus.Ok && history.History!.Length == 2 && history.History.All(h => h.Title.StartsWith("任意通知")), "任意通知の履歴にロールバックの知らせは出ない");
        var third = await e.Send("任意通知3", pushMode: ManualNotificationRules.ModeForced, forceReason: "合成の理由");
        var fourth = await e.Send("任意通知4", pushMode: ManualNotificationRules.ModeForced, forceReason: "合成の理由");
        Check(third.Status == ManualNotificationStatus.Ok && fourth.Status == ManualNotificationStatus.ForceLimited, "強制の回数制限は任意通知の3回までのまま（ロールバックの知らせは数えない）");
    }
}
