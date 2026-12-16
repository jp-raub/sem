using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;
using static SchedulerChecks;

/// <summary>
/// 開催・準備・開始のメール配信（<c>EventMailDeliveries</c>。T64-2）の検査。FakeClock・偽の <see cref="ISemEmailSender"/>（<c>FakeMailSender</c>）・偽のPush送信器・一時SQLiteだけ（実SMTP・実メール・実Pushへは接続しない）。
/// 宛先＝管理者のルールがON（開始は曲ごとの本人の指定）かつ本人のイベント設定で該当のメールがON かつ 有効・メール確認済みの利用者。行がない人・既存イベントには送らない（メール既定OFF）。
/// 重複送信の防止（Id・一意索引）、送信直前の再確認、再試行・期限切れ・Message-IDの一定、本文の個人情報の最小化、保持日数による削除、Push・登録解除メール・ダイジェストの不変を確認する。
/// </summary>
static class EventMailChecks
{
    public static async Task RunAsync()
    {
        await OpeningRecipientsAsync();
        await DuplicateAsync();
        await PreparationAsync();
        await StartAsync();
        await RechecksAsync();
        await OutcomesAsync();
        await RetentionAsync();
        await UnaffectedAsync();
    }

    static Task Setting(Env e, string eventId, U u, bool mailOpening = false, bool mailPreparation = false, bool mailPartStart = false, bool pushOpening = true) => e.Db(async d =>
    {
        d.Set<EventNotificationSetting>().Add(new EventNotificationSetting { EventId = eventId, UserId = u.Id, PushOpening = pushOpening, PushPreparation = true, PushPartStart = false, MailOpening = mailOpening, MailPreparation = mailPreparation, MailPartStart = mailPartStart, Version = 1, ChangedAt = 1 });
        await d.SaveChangesAsync();
    });

    static Task<List<EventMailDelivery>> Mails(Env e) => e.Db(d => d.Set<EventMailDelivery>().AsNoTracking().OrderBy(x => x.Id).ToListAsync());
    static string Email(U u) => u.Id[2..] + "@example.invalid";
    static Task<int> Cycle(Env e, FakeMailSender m) => Run(e, e.NewWorker(mail: m));

    // ---- 開催：ON・OFF・行なし・未確認メール・無効利用者。管理者のルールがOFFの間は何も作らない ----
    static async Task OpeningRecipientsAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "emo", T("10:00:00"), T("09:00:00"), 1);
        var on = await Spectator(e, "emo", "on"); var off = await Spectator(e, "emo", "off"); var none = await Spectator(e, "emo", "none");
        var unconfirmed = await Spectator(e, "emo", "unconf"); var disabled = await Spectator(e, "emo", "disabled"); var prepOnly = await Spectator(e, "emo", "preponly");
        await Setting(e, "emo", on.User, mailOpening: true); await Setting(e, "emo", off.User, mailOpening: false); await Setting(e, "emo", unconfirmed.User, mailOpening: true); await Setting(e, "emo", disabled.User, mailOpening: true);
        await Setting(e, "emo", prepOnly.User, mailOpening: false, mailPreparation: true);
        await e.Db(d => d.Users.Where(u => u.Id == unconfirmed.User.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, false)));
        await e.Db(d => d.Users.Where(u => u.Id == disabled.User.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Enabled, false)));
        var mail = new FakeMailSender();
        At(e, "07:00:00");
        await Cycle(e, mail);
        Check(mail.Count == 0 && (await Mails(e)).Count == 0 && e.Sender.Count == 0, "管理者のルールがOFF（行なし）なら、本人のメールがONでも配信を作らず送らない");
        await Rule(e, "emo", "OpeningReminder", true); At(e, "00:00:00"); await Cycle(e, mail);
        At(e, "07:00:00"); await Cycle(e, mail);
        var rows = await Mails(e);
        Check(rows.Count == 1 && rows[0].UserId == on.User.Id && rows[0].Status == "Sent" && rows[0].Kind == "OpeningReminder" && rows[0].EntryId == "opening" && rows[0].SentAt == e.Clock.Unix && rows[0].Attempts == 1 && rows[0].Claim is null && rows[0].Error is null,
            "ルールON：メールがONの人だけに1行（OFF・行なし・未確認メール・無効な利用者・準備だけONの人へは作らない）・Sent");
        Check(mail.Count == 1 && mail.Calls.Single().To == Email(on.User) && rows[0].Expires == U(T("08:00:00")) && rows[0].RuleVersion == 1 && rows[0].SourceFingerprint.Length == 64, "送信先は本人の確認済みアドレス。期限は期日＋60分");
        // Push は T64-1 までの規則のまま：Push宛先は 有効・メール確認済み・端末あり・Push設定OFFでない人（on・off・none・preponly の4人）
        Check(e.Sender.Count == 4 && (await Deliveries(e, "emo")).Count == 4, "Pushの宛先判定は変わらない（メール設定とは独立）");
        Check(await e.Db(d => d.Set<EventNotificationSetting>().CountAsync()) == 5, "判定は設定の行を作らない");
    }

    // ---- 重複送信の防止 ----
    static async Task DuplicateAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "emd", T("10:00:00"), T("09:00:00"), 1);
        var a = await Spectator(e, "emd", "a"); await Setting(e, "emd", a.User, mailOpening: true);
        await Rule(e, "emd", "OpeningReminder", true);
        var mail = new FakeMailSender();
        At(e, "00:00:00"); await Cycle(e, mail); At(e, "07:00:00"); await Cycle(e, mail);
        At(e, "07:10:00"); await Cycle(e, mail); await Cycle(e, mail); At(e, "07:50:00"); await Cycle(e, mail);
        Check(mail.Count == 1 && (await Mails(e)).Count == 1, "同じ人・同じ通知は、周期を重ねても一度だけ");
        var two = new[] { e.NewWorker(mail: mail), e.NewWorker(mail: mail) };
        await Task.WhenAll(two.Select(w => w.RunOnceAsync(CancellationToken.None)));
        Check(mail.Count == 1, "別ワーカーが同時に動いても送らない（受理済み）");
        var row = (await Mails(e)).Single();
        Check(row.Id == NotificationScheduler.MailDeliveryId("emd", "opening", a.User.Id), "Id は (EventId, EntryId, UserId) から決まる");
        var dup = false;
        try { await e.Db(async d => { d.Set<EventMailDelivery>().Add(new EventMailDelivery { Id = "other-id", EventId = "emd", EntryId = "opening", Kind = "OpeningReminder", UserId = a.User.Id, SourceFingerprint = "f", RuleVersion = 1, Due = 1, Expires = 2, Status = "Pending" }); await d.SaveChangesAsync(); }); }
        catch (DbUpdateException) { dup = true; }
        Check(dup, "同じ (EventId, EntryId, UserId) の別Idの行は一意索引が拒否する");
        // 同じ周期を未送信のまま繰り返しても行は増えない（NotConfigured のまま）
        await using var e2 = await Env.StartAsync();
        await SeedEventAsync(e2, "emd2", T("10:00:00"), T("09:00:00"), 1);
        var b = await Spectator(e2, "emd2", "b"); await Setting(e2, "emd2", b.User, mailOpening: true); await Rule(e2, "emd2", "OpeningReminder", true);
        var nc = new FakeMailSender { Behavior = _ => EmailSendOutcome.NotConfigured };
        At(e2, "00:00:00"); await Cycle(e2, nc); At(e2, "07:00:00"); await Cycle(e2, nc); At(e2, "07:00:30"); await Cycle(e2, nc);
        Check((await Mails(e2)).Count == 1 && (await Mails(e2)).Single().Status == "Pending", "未送信（SMTP未設定）のまま周期を重ねても行は増えない");
    }

    // ---- 準備：その曲の演奏登録者のうち本人の準備メールがONの人 ----
    static async Task PreparationAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "emp", T("10:00:00"), null, 2);
        var a = await Performer(e, "emp", 1, "a"); var b = await Performer(e, "emp", 1, "b"); var c = await Performer(e, "emp", 2, "c");
        await Setting(e, "emp", a.User, mailPreparation: true); await Setting(e, "emp", b.User, mailPreparation: false); await Setting(e, "emp", c.User, mailPreparation: true);
        await Rule(e, "emp", "SongPreparation", true);
        var mail = new FakeMailSender();
        At(e, "00:00:00"); await Cycle(e, mail); At(e, "09:50:00"); await Cycle(e, mail);
        var row = (await Mails(e)).Single();
        Check(row.UserId == a.User.Id && row.EntryId == "prep:emp:t1" && row.Kind == "SongPreparation" && row.Status == "Sent" && row.Expires == row.Due + 600 && mail.Count == 1 && mail.Calls.Single().To == Email(a.User),
            "1曲目の準備メールは、その曲の演奏登録者でメールがONの本人だけ（OFFの同じ曲の人・別の曲の人へは送らない）");
        var body = mail.Calls.Single();
        Check(body.Subject.Contains("合成の予約イベント") && body.Body.Contains("曲1") && body.Body.Contains("19:10（日本時間）") && body.Body.Contains("2026年10月26日") && body.Body.Contains("通知設定でいつでもオフにできます"), "本文：イベント名・曲名・開始予定（日本時間）・オフにする案内");
        Check(!body.Body.Contains(Email(b.User)) && !body.Body.Contains(Email(c.User)) && !body.Body.Contains(Email(a.User)) && !body.Body.Contains("u-") && !body.Body.Contains("emp") && !body.Body.Contains("http") && !body.Body.Contains("合成 "),
            "本文・件名に他の人のメール・自分のメール・氏名・内部ID・URLを入れない");
        At(e, "10:10:05"); await RecordStart(e, "emp", "emp:t1"); await Cycle(e, mail);
        var all = await Mails(e);
        Check(all.Count == 2 && all.Single(x => x.EntryId == "prep:emp:t2").UserId == c.User.Id && mail.Count == 2, "1曲目の実開始の記録で2曲目の準備メール（演奏登録者のcへ）");
    }

    // ---- 開始：曲ごとの本人の指定があるときだけ。さらにメールの開始設定がONの人 ----
    static async Task StartAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "ems", T("10:00:00"), null, 2);
        var a = await e.SeedUser("a"); var b = await e.SeedUser("b"); var c = await e.SeedUser("c"); var d = await e.SeedUser("d");
        foreach (var u in new[] { a, b, c, d }) await e.AddDevice(u);
        await Setting(e, "ems", a, mailPartStart: true); await Setting(e, "ems", b, mailPartStart: false); await Setting(e, "ems", c, mailPartStart: true); // d は行なし
        At(e, "09:00:00");
        foreach (var u in new[] { a, b, d })
            using (var scope = e.Provider.CreateScope())
                Check((await new StartNotificationService(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), e.Clock)
                    .SaveAsync(new AccountPasskeySession(u.Id, "pref-" + u.Id, u.Stamp), "ems", "ems:t1", true, CancellationToken.None)).Status == StartPreferenceStatus.Ok, "（開始）曲ごとの開始通知をONにする");
        var mail = new FakeMailSender();
        At(e, "10:03:05"); await RecordStart(e, "ems", "ems:t1"); await Cycle(e, mail);
        var rows = await Mails(e);
        Check(rows.Count == 1 && rows[0].UserId == a.Id && rows[0].Kind == "PartStart" && rows[0].EntryId == "start:ems:t1" && rows[0].Status == "Sent" && rows[0].Expires == rows[0].Due + 300 && mail.Count == 1 && mail.Calls.Single().To == Email(a),
            "開始メール：曲ごとの指定ありかつメールの開始がONのaだけ（bはメールOFF・cは曲ごとの指定なし・dは設定の行なし）");
        var m = mail.Calls.Single();
        Check(m.Subject.Contains("演奏が始まりました") && m.Body.Contains("曲1") && m.Body.Contains("19:03（日本時間）") && !m.Body.Contains(Email(b)) && !m.Body.Contains("u-") && !m.Body.Contains("ems"), "開始メールの本文：曲名・開始時刻（日本時間）・他の情報を含まない");
        Check(e.Sender.Count == 3, "Pushの開始通知は従来どおり曲ごとの指定の3人（a・b・d）");
        await Cycle(e, mail); At(e, "10:03:30"); await Cycle(e, mail);
        Check(mail.Count == 1 && (await Mails(e)).Count == 1, "繰り返しても一度だけ");
    }

    // ---- 送信直前の再確認：待機中に条件が変わったら送らない ----
    static async Task<(Env E, U A, FakeMailSender Mail)> PendingOne(string id)
    {
        var e = await Env.StartAsync();
        await SeedEventAsync(e, id, T("10:00:00"), T("09:00:00"), 1);
        var a = await Spectator(e, id, "a"); await Setting(e, id, a.User, mailOpening: true); await Rule(e, id, "OpeningReminder", true);
        var mail = new FakeMailSender { Behavior = _ => EmailSendOutcome.NotConfigured };
        At(e, "00:00:00"); await Cycle(e, mail); At(e, "07:00:00"); await Cycle(e, mail);
        Check((await Mails(e)).Single().Status == "Pending", "（再確認）SMTP未設定で Pending");
        mail.Calls.Clear(); mail.Behavior = _ => EmailSendOutcome.Accepted; // 以降の送信だけを数える
        return (e, a.User, mail);
    }

    static async Task Expect(Env e, FakeMailSender mail, string reason, string label)
    {
        var before = mail.Count;
        At(e, "07:01:01"); await Cycle(e, mail);
        var row = (await Mails(e)).Single();
        Check(row.Status == "Cancelled" && row.Error == reason && row.SentAt is null && row.Claim is null && mail.Count == before, label);
    }

    static async Task RechecksAsync()
    {
        { var (e, a, m) = await PendingOne("emr1"); await using var _ = e; await e.Sql("UPDATE \"EventNotificationSettings\" SET \"MailOpening\"=0 WHERE \"UserId\"={0}", a.Id); await Expect(e, m, "Recipient", "待機中に本人がメールをOFFにしたら送らない"); }
        { var (e, a, m) = await PendingOne("emr2"); await using var _ = e; await e.Db(d => d.Users.Where(u => u.Id == a.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, false))); await Expect(e, m, "User", "メール未確認になったら送らない"); }
        { var (e, a, m) = await PendingOne("emr3"); await using var _ = e; await e.Db(d => d.Users.Where(u => u.Id == a.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Enabled, false))); await Expect(e, m, "User", "無効な利用者へは送らない"); }
        { var (e, a, m) = await PendingOne("emr4"); await using var _ = e; await e.Db(d => d.Users.Where(u => u.Id == a.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, (string?)null))); await Expect(e, m, "User", "メールアドレスが無くなったら送らない"); }
        { var (e, a, m) = await PendingOne("emr5"); await using var _ = e; await e.Sql("DELETE FROM \"EventSpectators\" WHERE \"UserId\"={0}", a.Id); await Expect(e, m, "Recipient", "受信対象でなくなったら送らない"); }
        { var (e, _, m) = await PendingOne("emr6"); await using var _ = e; await Rule(e, "emr6", "OpeningReminder", false); await Expect(e, m, "Changed", "管理者がルールをOFFにしたら送らない（配信は取消される）"); }
        { var (e, _, m) = await PendingOne("emr7"); await using var _ = e; await e.Sql("UPDATE \"Phases\" SET \"DeletedAt\"='2026-01-01T00:00:00Z' WHERE \"Id\"='emr7:open'"); await Expect(e, m, "NotVisible", "イベントが本人に見えなくなったら送らない"); }
        {
            var (e, a, m) = await PendingOne("emr8"); await using var _ = e;
            await e.Db(d => d.Users.Where(u => u.Id == a.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, "changed@example.invalid")));
            At(e, "07:01:01"); await Cycle(e, m);
            Check(m.Calls.Single().To == "changed@example.invalid" && (await Mails(e)).Single().Status == "Sent", "宛先は送信時点の確認済みアドレス（保存したアドレスではない）");
        }
        {
            var (e, a, m) = await PendingOne("emr9"); await using var _ = e;
            await e.Sql("DELETE FROM \"EventNotificationSettings\" WHERE \"UserId\"={0}", a.Id); // 行が無い＝メール既定OFF
            await Expect(e, m, "Recipient", "設定の行が無くなったら（既定OFF）送らない");
        }
        {
            var (e, a, m) = await PendingOne("emra"); await using var _ = e;
            await e.Sql("UPDATE \"EventNotificationSettings\" SET \"MailOpening\"=0 WHERE \"UserId\"={0}", a.Id);
            At(e, "07:01:01"); await Cycle(e, m); await e.Sql("UPDATE \"EventNotificationSettings\" SET \"MailOpening\"=1 WHERE \"UserId\"={0}", a.Id); At(e, "07:20:00"); await Cycle(e, m);
            Check(m.Count == 0 && (await Mails(e)).Single().Status == "Cancelled", "取消した配信は、同じ予定のままONへ戻しても再び送らない（Push と同じ。二重送信を避ける）");
        }
    }

    // ---- 再試行・期限切れ・永続失敗・Message-ID ----
    static async Task OutcomesAsync()
    {
        { // Transient：1分後に再試行し、Message-ID は同じ
            var (e, _, m) = await PendingOne("emo1"); await using var _ = e;
            m.Behavior = _ => EmailSendOutcome.TransientFailure;
            At(e, "07:01:00"); await Cycle(e, m);
            var row = (await Mails(e)).Single();
            Check(row.Status == "Pending" && row.Error == "Transient" && row.Due == e.Clock.Unix + 60 && row.Attempts == 1 && m.Count == 1, "一時的な失敗は1分後に再試行（試行を消費）");
            m.Behavior = _ => EmailSendOutcome.Accepted; At(e, "07:01:30"); await Cycle(e, m); Check(m.Count == 1, "再試行の時刻の前は送らない");
            At(e, "07:02:00"); await Cycle(e, m);
            row = (await Mails(e)).Single();
            Check(row.Status == "Sent" && row.Attempts == 2 && m.Count == 2 && m.Calls.Select(c => c.MessageId).Distinct().Count() == 1, "再試行で受理されたら Sent。Message-ID は再試行でも同じ");
        }
        { // 試行の上限
            var (e, _, m) = await PendingOne("emo2"); await using var _ = e;
            m.Behavior = _ => EmailSendOutcome.TransientFailure;
            for (var i = 0; i < 12; i++) { At(e, "07:" + (1 + i * 3).ToString("00") + ":00"); await Cycle(e, m); }
            var row = (await Mails(e)).Single();
            Check(row.Status is "Failed" or "Cancelled" && row.Error is "RetryLimit" or "RetryWindow" && m.Count <= NotificationWorker.MaxAttempts && row.SentAt is null, "再試行は上限（5回）か期限で打ち切る");
        }
        { // Permanent
            var (e, _, m) = await PendingOne("emo3"); await using var _ = e;
            m.Behavior = _ => EmailSendOutcome.PermanentFailure; At(e, "07:01:00"); await Cycle(e, m);
            var row = (await Mails(e)).Single();
            Check(row.Status == "Failed" && row.Error == "Permanent" && m.Count == 1, "永続的な失敗は Failed（再試行しない）");
            m.Behavior = _ => EmailSendOutcome.Accepted; At(e, "07:30:00"); await Cycle(e, m); Check(m.Count == 1, "失敗した配信は再送しない");
        }
        { // 未設定は成功にならず、期限で Cancelled
            var (e, _, m) = await PendingOne("emo4"); await using var _ = e;
            m.Behavior = _ => EmailSendOutcome.NotConfigured;
            At(e, "07:01:00"); await Cycle(e, m);
            var row = (await Mails(e)).Single();
            Check(row.Status == "Pending" && row.Error == "NotConfigured" && row.Attempts == 0 && row.SentAt is null, "SMTP未設定は成功にならず、試行も消費しない");
            At(e, "08:00:00"); await Cycle(e, m);
            row = (await Mails(e)).Single();
            Check(row.Status == "Cancelled" && row.Error == "Expired" && row.SentAt is null, "期限（期日＋60分）を過ぎたら送らず Cancelled（Expired）");
        }
        { // 送信器が例外を投げたら一時的な失敗
            var (e, _, m) = await PendingOne("emo5"); await using var _ = e;
            m.Behavior = _ => throw new InvalidOperationException("synthetic");
            At(e, "07:01:00"); await Cycle(e, m);
            var row = (await Mails(e)).Single();
            Check(row.Status == "Pending" && row.Error == "Transient" && row.Error != "synthetic", "送信器の例外は一時的な失敗として扱い、内容を保存しない");
        }
        { // 既定の送信器なし（DisabledEmailSender）は NotConfigured
            var (e, _, _) = await PendingOne("emo6"); await using var _ = e;
            At(e, "07:01:00"); await Run(e); // mail なし
            var row = (await Mails(e)).Single();
            Check(row.Status == "Pending" && row.Error == "NotConfigured", "メール送信器が無い配置では成功にならず Pending のまま");
        }
    }

    // ---- 保持日数による削除：完了状態かつ期限超過だけ ----
    static async Task RetentionAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "emt", T("10:00:00"), null, 1);
        var u = await e.SeedUser("a");
        string Row(string id, string status, long expires) => $"INSERT INTO \"EventMailDeliveries\" (\"Id\",\"EventId\",\"EntryId\",\"Kind\",\"UserId\",\"SourceFingerprint\",\"RuleVersion\",\"Due\",\"Expires\",\"Status\",\"Attempts\",\"Claim\",\"LeaseUntil\",\"SentAt\",\"Error\") VALUES ('{id}','emt','{id}','OpeningReminder','{u.Id}','f',1,1,{expires},'{status}',0,{(status == "Sending" ? "'c'" : "NULL")},{(status == "Sending" ? "9999" : "NULL")},{(status == "Sent" ? "1" : "NULL")},NULL)";
        foreach (var (id, status, expires) in new[] { ("s1", "Sent", 100L), ("c1", "Cancelled", 100L), ("f1", "Failed", 100L), ("p1", "Pending", 1000L), ("g1", "Sending", 1000L), ("s2", "Sent", 1000L) }) await e.Sql(Row(id, status, expires));
        await e.Sql("INSERT OR REPLACE INTO \"ServiceSettings\" (\"Id\",\"Name\",\"Description\",\"RowVersion\",\"DeliveryRetentionDays\") VALUES (1,'合成','',1,0)"); // 0＝残さない（期限が現在以前の完了を消す）
        e.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(500);
        await e.NewWorker().RunOnceAsync(CancellationToken.None);
        Check((await Mails(e)).Count == 3, "完了状態（Sent／Cancelled／Failed）かつ期限超過の3件だけ削除する");
        Check((await Mails(e)).Select(x => x.Id).Order().SequenceEqual(new[] { "g1", "p1", "s2" }), "未送信（Pending）・送信中（Sending）・期限内の行は消さない（期限内なので保持日数0でも残る）");
    }

    // ---- 既存の配信は変えない：メール設定の行がなければ新しい配信は何も作らない ----
    static async Task UnaffectedAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "emu", T("10:00:00"), T("09:00:00"), 2);
        var a = await Spectator(e, "emu", "a"); var p = await Performer(e, "emu", 1, "p");
        await Rule(e, "emu", "OpeningReminder", true); await Rule(e, "emu", "SongPreparation", true);
        var mail = new FakeMailSender { IncludeDigest = true };
        At(e, "00:00:00"); await Cycle(e, mail); At(e, "07:00:00"); await Cycle(e, mail); At(e, "09:50:00"); await Cycle(e, mail);
        Check(mail.Count == 0 && (await Mails(e)).Count == 0, "既存のイベント・利用者（設定の行なし）にはメールを送らず、配信の行も作らない（メール既定OFF）");
        Check(e.Sender.Count >= 3 && (await Deliveries(e, "emu")).All(x => x.Status == "Accepted"), "Pushの配信は従来どおり送られる");
        Check(await e.Db(async d => await d.BusinessNotifications.CountAsync() + await d.DailyDigestMails.CountAsync()) == 0, "登録・解除メール・日次ダイジェストの表には何も作らない");
    }
}
