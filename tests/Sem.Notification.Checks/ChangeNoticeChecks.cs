using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// 日時・会場の変更通知（QNT27・29・30・31）の検査：記録（最初の変更前の値を保つ・時刻だけ進む）、10分の待ち、元に戻したら送らない、宛先（確定した参加者と観覧者だけ。キャンセル待ち・管理者・無関係の人には送らない）、
/// 本文に変更前後の日時・会場（日本時間）、1回だけ（再実行しても増えない）。合成データ・一時SQLiteだけ。
/// </summary>
static class ChangeNoticeChecks
{
    public static async Task RunAsync()
    {
        await ComposeAsync();
        await TimingAndRecipientsAsync();
        await RevertedAsync();
        await ConsecutiveAsync();
        await PushAsync();
        await RegistrationPushAsync();
    }

    static async Task Change(Env e, string date, string location, string? opens = null) =>
        await e.Db(async d =>
        {
            var ev = await d.SessionEvents.SingleAsync(x => x.Id == Env.EventId);
            var n = await EventChangeNotices.RecordAsync(d, Env.EventId, ev.ScheduledDate, ev.OpensAt, ev.Location, e.Clock.Unix, CancellationToken.None);
            ev.ScheduledDate = date; ev.Location = location; ev.OpensAt = opens;
            await d.SaveChangesAsync();
        });

    static Task<List<Message>> Messages(Env e) => e.Db(d => d.Messages.AsNoTracking().Where(m => m.Id.StartsWith("ntf:")).OrderBy(m => m.UserId).ToListAsync());

    static async Task ComposeAsync()
    {
        var before = new EventChangeNotice { EventId = "x", BaseScheduledDate = "2026-10-25T00:00:00Z", BaseOpensAt = null, BaseLocation = "旧会場", LastChangedAt = 1 };
        var now = new SessionEvent { ScheduledDate = "2026-10-26T10:30:00Z", OpensAt = "2026-10-26T09:30:00Z", Location = "新会場" };
        var (t, b) = EventChangeNotices.Compose("合成イベント", before, now);
        Check(t == "「合成イベント」の日時・会場が変更されました", "件名");
        Check(b.Contains("開催日時：2026年10月25日（日）09:00 → 2026年10月26日（月）19:30") && b.Contains("開場日時：未設定 → 2026年10月26日（月）18:30") && b.Contains("会場：旧会場 → 新会場"), "本文に変更前後の日時・会場（日本時間）");
        var only = EventChangeNotices.Compose("合成イベント", before, new SessionEvent { ScheduledDate = "2026-10-25T00:00:00Z", OpensAt = null, Location = "新会場" }).Body;
        Check(!only.Contains("開催日時") && !only.Contains("開場日時") && only.Contains("会場：旧会場 → 新会場"), "変わった項目だけを載せる");
        Check(!b.Contains("@") && !b.Contains("http"), "メール・URLを載せない");
    }

    static async Task<(U P, U S, U W, U N)> SeedPeople(Env e)
    {
        var p = await e.SeedUser("cp"); var s = await e.SeedUser("cs"); var w = await e.SeedUser("cw"); var n = await e.SeedUser("cn");
        await e.Db(async d =>
        {
            d.Participations.Add(new Participation { EventId = Env.EventId, UserId = p.Id });
            d.EventSpectators.Add(new EventSpectator { EventId = Env.EventId, UserId = s.Id, RegisteredAt = "2026-01-01T00:00:00.000Z", RegisteredBy = s.Id });
            d.EventSpectatorWaits.Add(new EventSpectatorWait { EventId = Env.EventId, UserId = w.Id, Sequence = 1, RegisteredAt = "2026-01-01T00:00:00.000Z", RegisteredBy = w.Id });
            await d.SaveChangesAsync();
        });
        return (p, s, w, n);
    }

    static async Task TimingAndRecipientsAsync()
    {
        await using var e = await Env.StartAsync();
        var (p, s, w, n) = await SeedPeople(e);
        var worker = e.NewWorker();
        await Change(e, "2026-10-26T00:00:00Z", "新会場");
        Check(await e.Db(d => d.EventChangeNotices.CountAsync()) == 1, "変更を1行で記録");
        e.Clock.Advance(TimeSpan.FromSeconds(599)); await worker.RunOnceAsync(CancellationToken.None);
        Check((await Messages(e)).Count == 0 && await e.Db(d => d.EventChangeNotices.CountAsync()) == 1, "10分たつ前は送らず、行も残す");
        e.Clock.Advance(TimeSpan.FromSeconds(1)); await worker.RunOnceAsync(CancellationToken.None);
        var m = await Messages(e);
        Check(m.Select(x => x.UserId).Order(StringComparer.Ordinal).SequenceEqual(new[] { p.Id, s.Id }.Order(StringComparer.Ordinal)), "宛先は確定した参加者と観覧者だけ（キャンセル待ち・管理者・無関係の人には送らない）");
        Check(m.All(x => x.Body.Contains("会場：合成会場 → 新会場") && x.Body.Contains("開催日時：2026年10月25日（日）09:00 → 2026年10月26日（月）09:00") && x.Title.Contains("合成イベント")), "本文に変更前後");
        Check(await e.Db(d => d.EventChangeNotices.CountAsync()) == 0, "送ったら行を消す");
        await worker.RunOnceAsync(CancellationToken.None); e.Clock.Advance(TimeSpan.FromMinutes(30)); await worker.RunOnceAsync(CancellationToken.None);
        Check((await Messages(e)).Count == 2, "再実行しても増えない");
        Check(!(await Messages(e)).Any(x => x.UserId == w.Id || x.UserId == n.Id || x.UserId == e.Admin.Id), "宛先の確認（再）");
    }

    static async Task RevertedAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedPeople(e);
        var worker = e.NewWorker();
        await Change(e, "2026-10-26T00:00:00Z", "新会場");
        e.Clock.Advance(TimeSpan.FromMinutes(3));
        await Change(e, "2026-10-25T00:00:00Z", "合成会場"); // 元に戻した
        e.Clock.Advance(TimeSpan.FromMinutes(11)); await worker.RunOnceAsync(CancellationToken.None);
        Check((await Messages(e)).Count == 0 && await e.Db(d => d.EventChangeNotices.CountAsync()) == 0, "元に戻したら送らず、行だけ消す");
    }

    static async Task ConsecutiveAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedPeople(e);
        var worker = e.NewWorker();
        await Change(e, "2026-10-26T00:00:00Z", "合成会場");
        e.Clock.Advance(TimeSpan.FromMinutes(6));
        await Change(e, "2026-10-27T00:00:00Z", "別会場"); // 続けて直した：変更前は最初の値のまま、時刻だけ進む
        Check(await e.Db(d => d.EventChangeNotices.CountAsync()) == 1, "続けて直しても1行");
        e.Clock.Advance(TimeSpan.FromMinutes(6)); await worker.RunOnceAsync(CancellationToken.None);
        Check((await Messages(e)).Count == 0, "最初の変更から10分でも、最後の変更から10分たつまで送らない");
        e.Clock.Advance(TimeSpan.FromMinutes(5)); await worker.RunOnceAsync(CancellationToken.None);
        var m = await Messages(e);
        Check(m.Count == 2 && m.All(x => x.Body.Contains("開催日時：2026年10月25日（日）09:00 → 2026年10月27日（火）09:00") && x.Body.Contains("会場：合成会場 → 別会場")), "宛先ごとに1通へまとめ、変更前は最初の値");
    }

    // Push（NoticeDeliveries）：端末があり、種類ごとの設定がオフでない人にだけ配信行を作り、送信直前にも再確認する。操作した端末（ExcludeSessionHash）へは送らない。
    static async Task PushAsync()
    {
        await using var e = await Env.StartAsync();
        var (p, s, w, n) = await SeedPeople(e);
        var (devP, _) = await e.AddDevice(p, "np"); // 参加者：端末あり
        var off = await e.SeedUser("coff"); await e.AddDevice(off, "noff");
        await e.Db(async d =>
        {
            d.Participations.Add(new Participation { EventId = Env.EventId, UserId = off.Id }); // 設定でPushをオフにした参加者
            d.UserNotificationKindSettings.Add(new UserNotificationKindSetting { UserId = off.Id, Kind = "event-change", MailEnabled = true, PushEnabled = false, LeadMinutes = null, Version = 1, ChangedAt = 1 });
            await d.SaveChangesAsync();
        });
        var mailer = new FakeMailSender(); var worker = e.NewWorker(mail: mailer);
        await Change(e, "2026-10-26T00:00:00Z", "新会場");
        e.Clock.Advance(TimeSpan.FromSeconds(600)); await worker.RunOnceAsync(CancellationToken.None);
        var rows = await e.Db(d => d.NoticeDeliveries.AsNoTracking().ToListAsync());
        var pushRows = rows.Where(r => r.Channel == "Push").ToList(); var mailRows = rows.Where(r => r.Channel == "Mail").ToList();
        Check(pushRows.Count == 1 && pushRows[0].UserId == p.Id && pushRows[0].Kind == "event-change", "Pushの配信行は、端末があり設定がオフでない参加者の1人だけ（観覧者は端末なし、もう1人は設定でPushをオフ）");
        Check(pushRows[0].Status == "Sent" && e.Sender.Count == 1 && pushRows[0].Expires == pushRows[0].Due + NoticeDeliveryPlanner.PushWindowSeconds, "同じ周期で送られ、期限は10分");
        Check(mailRows.Select(r => r.UserId).Order(StringComparer.Ordinal).SequenceEqual(new[] { s.Id, off.Id }.Order(StringComparer.Ordinal)) && mailRows.All(r => r.Status == "Sent" && r.Expires == r.Due + NoticeDeliveryPlanner.MailWindowSeconds), "メールは、端末のない人（Pushが使えない間は必須）とメールをオンにした人へ送り、期限は24時間（端末があり設定が既定の人へは送らない）");
        Check(mailer.Count == 2 && mailer.Calls.All(c => c.Subject.StartsWith("【SEM】「合成イベント」") && c.Body.Contains("会場：合成会場 → 新会場") && !c.Body.Contains("http")), "メールの件名・本文は受信箱の通知と同じ（変更前後の日時・会場、リンクなし）");
        await worker.RunOnceAsync(CancellationToken.None);
        Check(e.Sender.Count == 1 && mailer.Count == 2, "再実行しても二重に送らない");

        // 送信直前の再確認：設定をオフにしたら送らない／操作した端末は除く。
        var q = await e.SeedUser("cq"); var (dq, _) = await e.AddDevice(q, "nq1"); await e.AddDevice(q, "nq2");
        await e.Db(async d =>
        {
            d.Messages.Add(new Message { Id = "ntf:ex1", UserId = q.Id, Title = "t", Body = "b", Created = e.Clock.Unix });
            d.Messages.Add(new Message { Id = "ntf:ex2", UserId = q.Id, Title = "t", Body = "b", Created = e.Clock.Unix });
            await d.SaveChangesAsync();
            d.NoticeDeliveries.Add(new NoticeDelivery { MessageId = "ntf:ex1", Channel = "Push", UserId = q.Id, Kind = "event-change", Due = e.Clock.Unix, Expires = e.Clock.Unix + 600, ExcludeSessionHash = "s-nq1" });
            await d.SaveChangesAsync();
        });
        var before = e.Sender.Count;
        await worker.RunOnceAsync(CancellationToken.None);
        var ex = e.Sender.Calls.Skip(before).Select(c => c.Endpoint).ToList();
        Check(ex.Count == 1 && ex[0].EndsWith("synthetic-nq2"), "操作した端末（ExcludeSessionHash）には送らず、ほかの端末だけへ送る");
        await e.Db(async d =>
        {
            d.NoticeDeliveries.Add(new NoticeDelivery { MessageId = "ntf:ex2", Channel = "Push", UserId = q.Id, Kind = "event-change", Due = e.Clock.Unix, Expires = e.Clock.Unix + 600 });
            d.UserNotificationKindSettings.Add(new UserNotificationKindSetting { UserId = q.Id, Kind = "event-change", MailEnabled = true, PushEnabled = false, Version = 1, ChangedAt = 1 });
            await d.SaveChangesAsync();
        });
        before = e.Sender.Count; await worker.RunOnceAsync(CancellationToken.None);
        var last = await e.Db(d => d.NoticeDeliveries.AsNoTracking().SingleAsync(x => x.MessageId == "ntf:ex2"));
        Check(e.Sender.Count == before && last.Status == "Cancelled" && last.Error == "OptedOut", "受付後に設定をオフにしたら送らない（OptedOut）");
        // 送られる端末が操作した端末だけなら NoDevice。
        var r = await e.SeedUser("cr"); await e.AddDevice(r, "nr");
        await e.Db(async d =>
        {
            d.Messages.Add(new Message { Id = "ntf:ex3", UserId = r.Id, Title = "t", Body = "b", Created = e.Clock.Unix }); await d.SaveChangesAsync();
            d.NoticeDeliveries.Add(new NoticeDelivery { MessageId = "ntf:ex3", Channel = "Push", UserId = r.Id, Kind = "event-change", Due = e.Clock.Unix, Expires = e.Clock.Unix + 600, ExcludeSessionHash = "s-nr" }); await d.SaveChangesAsync();
        });
        before = e.Sender.Count; await worker.RunOnceAsync(CancellationToken.None);
        var nd = await e.Db(d => d.NoticeDeliveries.AsNoTracking().SingleAsync(x => x.MessageId == "ntf:ex3"));
        Check(e.Sender.Count == before && nd.Status == "Cancelled" && nd.Error == "NoDevice", "操作した端末しかなければ送らない（NoDevice）");
    }

    // 参加の確定・解除（RegistrationNotices）：受信箱に操作ごと1通、Push は本人の設定がオンで端末のある人へ。本人の操作ではその端末（セッション）を除く（QNT33）。
    static async Task RegistrationPushAsync()
    {
        await using var e = await Env.StartAsync();
        var u = await e.SeedUser("rg1"); await e.AddDevice(u, "rg-a"); await e.AddDevice(u, "rg-b");
        await e.Db(async d =>
        {
            await RegistrationNotices.AddAsync(d, Env.EventId, "合成イベント", false, "op-1", u.Id, [], e.Clock.Unix, "s-rg-a", CancellationToken.None);
            await RegistrationNotices.AddAsync(d, Env.EventId, "合成イベント", true, "op-2", u.Id, [], e.Clock.Unix, null, CancellationToken.None);
        });
        var msgs = await e.Db(d => d.Messages.AsNoTracking().Where(m => m.UserId == u.Id).OrderBy(m => m.Title).ToListAsync());
        Check(msgs.Count == 2 && msgs.Any(m => m.Title.Contains("の参加が確定しました")) && msgs.Any(m => m.Title.Contains("の参加が解除されました")), "操作ごとに受信箱へ1通（確定と解除は別の通知）");
        var rows = await e.Db(d => d.NoticeDeliveries.AsNoTracking().OrderBy(x => x.MessageId).ToListAsync());
        Check(rows.Count == 2 && rows.All(r => r.Kind == "registration" && r.Channel == "Push") && rows.Count(r => r.ExcludeSessionHash == "s-rg-a") == 1, "Pushの配信行は2件。本人の操作のほうだけ操作した端末を除く");
        await e.NewWorker().RunOnceAsync(CancellationToken.None);
        var sent = e.Sender.Calls.Select(c => c.Endpoint).ToList();
        Check(sent.Count == 3 && sent.Count(x => x.EndsWith("synthetic-rg-a")) == 1 && sent.Count(x => x.EndsWith("synthetic-rg-b")) == 2, "確定は操作した端末（a）を除いて b だけ、解除は a・b の両方へ送る");
        // 参加の確定・解除のメールは業務通知の集約メールで送るため、配信キューにはメールの行を作らない。設定（QNT35）は集約・送信の時点でそのメールの可否へ効く。
        Check(!rows.Any(r => r.Channel == "Mail"), "参加の確定・解除はNoticeDeliveriesにメールの行を作らない");
        Check((await e.Db(d => NoticeDeliveryPlanner.WantedAsync(d, "registration", u.Id, CancellationToken.None))).Mail, "初期値：端末があってもメールはオン（本人の操作の結果は使える手段をすべてオン）");
        await e.Db(async d => { d.UserNotificationKindSettings.Add(new UserNotificationKindSetting { UserId = u.Id, Kind = "registration", MailEnabled = false, PushEnabled = true, Version = 1, ChangedAt = 1 }); await d.SaveChangesAsync(); });
        Check(!(await e.Db(d => NoticeDeliveryPlanner.WantedAsync(d, "registration", u.Id, CancellationToken.None))).Mail, "メールをオフにするとメールを作らない");
        var nodev = await e.SeedUser("rg2");
        await e.Db(async d => { d.UserNotificationKindSettings.Add(new UserNotificationKindSetting { UserId = nodev.Id, Kind = "registration", MailEnabled = false, PushEnabled = true, Version = 1, ChangedAt = 1 }); await d.SaveChangesAsync(); });
        Check((await e.Db(d => NoticeDeliveryPlanner.WantedAsync(d, "registration", nodev.Id, CancellationToken.None))).Mail, "端末がない間はオフにしていてもメールが必須（実効値）");
        // 観覧の確定・キャンセル待ち・観覧の取り消し・参加の取り消し申請の受付：操作ごとに受信箱へ1通とPush（本人の操作は操作した端末を除く）
        var sp = await e.SeedUser("rg3"); await e.AddDevice(sp, "sp-a"); await e.AddDevice(sp, "sp-b");
        var kinds = new[] { RegistrationNotices.SpectatorConfirmedKind, RegistrationNotices.SpectatorWaitingKind, RegistrationNotices.SpectatorReleasedKind, RegistrationNotices.ReleaseRequestedKind };
        await e.Db(async d => { var ev = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == Env.EventId); var pr0 = e.Provider.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>().CreateProtector(BusinessMailOutbox.ProtectorPurpose); var n = 0; foreach (var k in kinds) await RegistrationNotices.AddSimpleAsync(d, pr0, ev, k, "op-sp-" + n++, null, sp.Id, e.Clock.Now, n == 1 ? "s-sp-a" : null, CancellationToken.None); });
        var spMsgs = await e.Db(d => d.Messages.AsNoTracking().Where(m => m.UserId == sp.Id).Select(m => m.Title).ToListAsync());
        Check(spMsgs.Count == 4 && spMsgs.Any(t => t.Contains("観覧が確定")) && spMsgs.Any(t => t.Contains("キャンセル待ちを受け付け")) && spMsgs.Any(t => t.Contains("観覧を取り消し")) && spMsgs.Any(t => t.Contains("取り消しを申請")), "観覧・キャンセル待ち・取り消しの申請の受付は、操作ごとに受信箱へ1通");
        var spRows = await e.Db(d => d.NoticeDeliveries.AsNoTracking().Where(x => x.UserId == sp.Id).ToListAsync());
        var spPush = spRows.Where(r => r.Channel == "Push").ToList(); var spMail = spRows.Where(r => r.Channel == "Mail").ToList();
        Check(spPush.Count == 4 && spPush.All(r => r.Kind == "registration") && spPush.Count(r => r.ExcludeSessionHash == "s-sp-a") == 1, "Pushの配信行は4件。本人の操作の1件だけ操作した端末を除く");
        // 観覧・キャンセル待ち・取り消し・解除申請の受付は、集約メール（QNT32〜35）の接続まで、メールを送らない。
        Check(spMail.Count == 0, "観覧・解除申請の受付は配信キュー（NoticeDeliveries）にメールの行を作らない（メールは集約の送信待ちRegistrationMailItemsへ積む）");
        var mailer = new FakeMailSender();
        await e.NewWorker(mail: mailer).RunOnceAsync(CancellationToken.None);
        Check(mailer.Count == 0, "5分の待機の前なのでまだ送られない（集約の送信待ちから1通にまとめて送る）");
        Check(await e.Db(d => d.BusinessNotifications.CountAsync(x => x.UserId == sp.Id)) == 0, "二重送信なし：これらの通知は集約メールの保管（BusinessNotifications）には積まない（メールは配信キューの1通だけ）");
        // 繰り上げ（集約の対象外）は、同じ設定で配信キューから1通ずつ送る。メールをオフにした人には作らない。
        var pr = await e.SeedUser("rg4"); var prOff = await e.SeedUser("rg5");
        await e.Db(async d => { d.UserNotificationKindSettings.Add(new UserNotificationKindSetting { UserId = prOff.Id, Kind = "registration", MailEnabled = false, PushEnabled = true, Version = 1, ChangedAt = 1 }); await d.SaveChangesAsync(); });
        await e.AddDevice(prOff, "pr-off");
        await e.Db(async d => { foreach (var u in new[] { pr, prOff }) { await NoticeDeliveryPlanner.AdmitAsync(d, RegistrationNotices.SettingKind, EventWaitlistService.NoticeKind, "ev|1|" + u.Id, [u.Id], e.Clock.Unix, null, CancellationToken.None); } });
        var prRows = await e.Db(d => d.NoticeDeliveries.AsNoTracking().Where(x => x.UserId == pr.Id || x.UserId == prOff.Id).ToListAsync());
        Check(prRows.Count(r => r.UserId == pr.Id && r.Channel == "Mail") == 1 && !prRows.Any(r => r.UserId == prOff.Id && r.Channel == "Mail") && prRows.Any(r => r.UserId == prOff.Id && r.Channel == "Push"), "繰り上げ：メールの行は設定がオンの人だけ（オフの人はPushだけ）");
    }
}
