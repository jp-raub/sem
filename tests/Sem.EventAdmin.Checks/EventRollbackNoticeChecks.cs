using System.Collections.Concurrent;
using System.Text.Json;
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
/// ロールバック後の強制通知（T57 PR⑤。設計 EVENT-ROLLBACK-EXECUTE-DESIGN 8章・EVENT-BACKUP-ROLLBACK-DESIGN 9・10章）の、実行API経由の検査。
/// 実HTTP経路・合成データ・一時SQLite・偽の時計・偽のPush送信器・偽のメール送信器だけ（実メール・実Pushへは接続しない）。
/// 確かめること：宛先（影響ユーザーのうち有効かつメール確認済みだけ。無効・未確認は Skipped）／実行と同じトランザクションで受信箱・強制Push・メールの行ができること／
/// Push配信が無効（VAPID未設定）・オプトアウト中でも送ること（Q26=B）／本文に理由・操作者名・他人の情報が入らないこと／知らせの作成だけが失敗しても実行は成功のまま状態が残り何も作られないこと／
/// 実行そのものが失敗したら知らせも残らないこと（EventRollbackChecks の段階注入に「notice-done」を含める）／再送で二重に作らないこと。送信側の再試行・期限・保持日数削除は tests/Sem.Notification.Checks（RollbackNoticeChecks）。
/// </summary>
static partial class EventRollbackChecks
{
    sealed class CapturePush : IPushSender
    {
        public readonly ConcurrentQueue<string> Endpoints = new();
        public Task<PushSendResult> SendAsync(PushTarget target, CancellationToken ct) { Endpoints.Enqueue(target.Endpoint); return Task.FromResult(new PushSendResult(PushSendOutcome.Accepted)); }
    }

    sealed class CaptureMail : ISemEmailSender
    {
        public readonly ConcurrentQueue<OutgoingEmail> Mails = new();
        public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken ct) { Mails.Enqueue(mail); return Task.FromResult(EmailSendOutcome.Accepted); }
    }

    static async Task AddDevice(Ctx x, Seed u, string tag)
    {
        var stamp = await x.H.Db(d => d.Users.AsNoTracking().Where(y => y.Id == u.Id).Select(y => y.SecurityStamp).SingleAsync());
        await x.H.Db(async d => { d.PushDevices.Add(new PushDevice { Id = "d-" + tag, UserId = u.Id, Endpoint = "https://fcm.googleapis.com/fcm/send/rb-" + tag, P256dh = "x", Auth = "y", SecurityStamp = stamp, SessionHash = "s-" + tag }); await d.SaveChangesAsync(); });
    }

    static async Task<string[]> Counts(Harness h) => await h.Db(async d => new[]
    {
        (await d.Messages.CountAsync()).ToString(), (await d.Set<ManualNotificationOperation>().CountAsync()).ToString(), (await d.Set<ManualNotificationRecipient>().CountAsync()).ToString(),
        (await d.Set<ManualNotificationPushPreparation>().CountAsync()).ToString(), (await d.Set<ManualNotificationPushDelivery>().CountAsync()).ToString(), (await d.Set<EventRollbackMail>().CountAsync()).ToString()
    });

    static async Task RunNoticeAsync()
    {
        await RunNoticeMainAsync();
        await RunNoticeFailureAsync();
        await RunNoticeFkAsync();
        await RunNoticeHiddenAsync();
        await RunNoticeRequeueAsync();
    }

    // 外部キー違反の扱い（M3）：知らせの表に「実行前から在る」違反があっても知らせは成功する（今回増えた違反だけを失敗にする）。
    // 今回の知らせで違反が増えたら（DBトリガーで作る）、知らせだけを SAVEPOINT へ巻き戻し、実行は成功のまま（Unconnected・行は残らない）。
    static async Task RunNoticeFkAsync()
    {
        var x = await Start(o => o.EventRollbackReauthFailureLimit = 100000);
        var oldErr = Console.Error; var err = new StringWriter(); Console.SetError(err);
        try
        {
            var h = x.H;
            await Apply(x, false);
            var snapA = await TakeSnapshot(x, E1);

            // (1) 実行前から在る違反（知らせの表 EventRollbackMails に、親の無い行。FK検査をOFFにして作る）。知らせは成功する。
            await Apply(x, true);
            await h.Db(async d =>
            {
                var cn = d.Database.GetDbConnection(); await cn.OpenAsync();
                try
                {
                    foreach (var sql in new[] { "PRAGMA foreign_keys=OFF", "INSERT INTO EventRollbackMails (Id,OperationId,EventId,UserId,ChangedAt,Due,Expires,Status,Attempts) VALUES ('aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa','erb:9999999999999999999999999999999999999999999999999999999999999999','gone-event','gone-user',1,1,2,'Pending',0)", "PRAGMA foreign_keys=ON" })
                    { using var cmd = cn.CreateCommand(); cmd.CommandText = sql; await cmd.ExecuteNonQueryAsync(); }
                }
                finally { await cn.CloseAsync(); }
            });
            h.Clock.Advance(TimeSpan.FromSeconds(2));
            var pv = await Preview(x, E1, snapA);
            var r = await Rb(x, x.Ca, x.Admin, E1, pv);
            Check(r.Code == 200 && r.Json().GetProperty("rollback").GetProperty("notification").GetProperty("state").GetString() == "queued",
                "知らせの表に実行前からの外部キー違反があっても、知らせは作られる（queued）。実際：" + r.Code + " " + r.Body);
            Check((await Counts(h))[5] != "0", "（範囲外の既存の不整合があっても）知らせの行が残る");

            // (2) 今回の知らせで違反が増える（メール行の挿入直後に、その行の EventId を存在しない値へ書き換えるトリガー）。知らせだけが巻き戻り、実行は成功のまま。
            var countsBefore = await Counts(h);
            await Apply(x, true);
            await Sql(h, "CREATE TRIGGER rb_fk_break AFTER INSERT ON EventRollbackMails WHEN NEW.Id <> 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa' BEGIN UPDATE EventRollbackMails SET EventId='gone-event' WHERE Id=NEW.Id; END");
            h.Clock.Advance(TimeSpan.FromSeconds(2));
            var pv2 = await Preview(x, E1, snapA);
            var stateBefore = Load(h.DbPath, E1);
            var r2 = await Rb(x, x.Ca, x.Admin, E1, pv2);
            Check(r2.Code == 200 && r2.Json().GetProperty("state").GetString() == "completed" && r2.Json().GetProperty("rollback").GetProperty("notification").GetProperty("state").GetString() == "not-connected",
                "知らせで外部キー違反が増えたら、知らせだけを巻き戻し、実行は成功（not-connected）。実際：" + r2.Code + " " + r2.Body);
            AssertRestored(h, EventSnapshotStore.Find(x.Root, E1, snapA)!.FilePath, E1, stateBefore, "外部キー違反の後");
            var counts = await Counts(h);
            Check(counts.SequenceEqual(countsBefore), "今回の知らせの行は1つも残らない（SAVEPOINTで巻き戻した）。実際：" + string.Join("/", counts) + " 前：" + string.Join("/", countsBefore));
            Check(err.ToString().Contains("SEM_EVENT_ROLLBACK_NOTICE_FAILED"), "標準エラーには固定語を出す");
        }
        finally { Console.SetError(oldErr); await Stop(x); }
    }

    // Q36=A：公開前（Hidden）のスナップショットへ戻した結果、イベントが一般の参加者に見えなくなっても、影響を受けた人（管理者以外）へ受信箱・メール・強制Pushが届く。
    static async Task RunNoticeHiddenAsync()
    {
        var x = await Start(o => o.EventRollbackReauthFailureLimit = 100000);
        try
        {
            var h = x.H;
            await Apply(x, false);
            var snapA = await TakeSnapshot(x, E1); // 合成イベントは Hidden だけ（誰にも見えない）。そのまま戻す
            await Apply(x, true);
            await AddDevice(x, x.U[0], "h1"); await AddDevice(x, x.U[3], "h4");
            h.Clock.Advance(TimeSpan.FromSeconds(2));
            var pv = await Preview(x, E1, snapA);
            var r = await Rb(x, x.Ca, x.Admin, E1, pv);
            Check(r.Code == 200 && r.Json().GetProperty("rollback").GetProperty("notification").GetProperty("state").GetString() == "queued", "（前提）知らせは queued。実際：" + r.Code + " " + r.Body);
            var users = await h.Db(d => d.EventRollbackAffectedUsers.AsNoTracking().Where(a => a.NoticeState == "Queued").Select(a => a.UserId).ToListAsync());
            Check(users.Count >= 2 && !users.Contains(x.Admin.Id), "（前提）宛先は管理者以外の影響ユーザー");
            var push = new CapturePush(); var mail = new CaptureMail();
            h.Clock.Advance(TimeSpan.FromSeconds(5));
            await new NotificationWorker(h.App.Services.GetRequiredService<IServiceScopeFactory>(), h.Clock, push, mail).RunOnceAsync(CancellationToken.None);
            var inbox = await h.Db(d => d.Messages.AsNoTracking().Where(m => m.Title == EventRollbackNotice.Subject).Select(m => m.UserId).ToListAsync());
            Check(inbox.Count == users.Count, "Hidden へ戻しても受信箱は宛先全員へ届く");
            var mails = await h.Db(d => d.Set<EventRollbackMail>().AsNoTracking().ToListAsync());
            Check(mails.Count == users.Count && mails.All(m => m.Status == "Sent") && mail.Mails.Count == users.Count, "Hidden へ戻しても、メールは宛先全員へ送る（Cancelled／NotVisible にならない）。実際：" + string.Join(",", mails.Select(m => m.Status + "/" + m.Error)));
            var ds = await h.Db(d => d.Set<ManualNotificationPushDelivery>().AsNoTracking().ToListAsync());
            Check(ds.Count == 2 && ds.All(d => d.State == "Accepted") && push.Endpoints.Count == 2, "Hidden へ戻しても、強制Pushは端末へ送る（Suppressed／NotVisible にならない）。実際：" + string.Join(",", ds.Select(d => d.State + "/" + d.Reason)));
        }
        finally { await Stop(x); }
    }

    // M2：知らせの再積み。実行は成功したが知らせを積めなかった（Unconnected）操作は、同じ operationId の再送で、保存済みの影響者一覧から積み直す。
    // 失敗する間は Unconnected のまま・二重に積まない・Unconnected 以外では何もしない・権限のない人／別イベントでは何もしない。再認証は求めない（再送は消費しない）。
    static async Task RunNoticeRequeueAsync()
    {
        var x = await Start(o => o.EventRollbackReauthFailureLimit = 100000);
        var oldErr = Console.Error; Console.SetError(new StringWriter());
        try
        {
            var h = x.H;
            await Apply(x, false);
            await Sql(h, $"INSERT INTO Phases (Id,EventId,Kind,Name,MaxPicks,IsActive,SortOrder) VALUES ({Q(E1 + ":view")},{Q(E1)},'View','閲覧',0,0,9)");
            var snapA = await TakeSnapshot(x, E1);
            await Apply(x, true);
            await AddDevice(x, x.U[0], "q1");
            await h.Db(async d => { await d.Users.Where(u => u.Id == x.U[2].Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Enabled, false)); });
            h.Clock.Advance(TimeSpan.FromSeconds(2));
            var pv = await Preview(x, E1, snapA);
            var opId = Op();
            x.Hook.OnStage = s => s == "notice" ? throw new InvalidOperationException("注入した失敗") : Task.CompletedTask;
            var r = await Rb(x, x.Ca, x.Admin, E1, pv, op: opId);
            Check(r.Code == 200 && r.Json().GetProperty("rollback").GetProperty("notification").GetProperty("state").GetString() == "not-connected", "（前提）知らせが積めず not-connected。実際：" + r.Code + " " + r.Body);
            var pendingBefore = await h.Db(d => d.EventRollbackAffectedUsers.AsNoTracking().CountAsync(a => a.NoticeState == "Pending"));
            string[] zero = ["0", "0", "0", "0", "0", "0"];
            Check((await Counts(h)).SequenceEqual(zero), "（前提）知らせの行は無い");
            string StateOf() => h.Db(d => d.EventRollbackOperations.AsNoTracking().Select(o => o.NotificationState).SingleAsync()).GetAwaiter().GetResult();

            // (1) まだ積めない（注入が続く）：再送しても Unconnected のまま・行は増えない。
            var again = await Rb(x, x.Ca, x.Admin, E1, pv, op: opId, withOptions: false);
            Check(again.Code == 200 && again.Json().GetProperty("replayed").GetBoolean() && again.Json().GetProperty("rollback").GetProperty("notification").GetProperty("state").GetString() == "not-connected" && (await Counts(h)).SequenceEqual(zero) && StateOf() == "Unconnected",
                "積み直しも失敗する間は not-connected のまま、行は1つも残らない。実際：" + again.Code + " " + again.Body);
            Check(await h.Db(d => d.EventRollbackAffectedUsers.AsNoTracking().CountAsync(a => a.NoticeState == "Pending")) == pendingBefore, "失敗した積み直しは影響者の状態を変えない");

            // (2) 権限のない人（担当でも全体管理者でもない）・別イベントでは何もしない。
            var noAuth = await Rb(x, x.Co, x.Other, E1, pv, op: opId, withOptions: false);
            Check(noAuth.Code != 200 && StateOf() == "Unconnected" && (await Counts(h)).SequenceEqual(zero), "権限のない人の再送では何も積まない。実際：" + noAuth.Code);
            x.Hook.OnStage = null;
            var noAuth2 = await Rb(x, x.Co, x.Other, E1, pv, op: opId, withOptions: false);
            Check(noAuth2.Code != 200 && StateOf() == "Unconnected" && (await Counts(h)).SequenceEqual(zero), "（注入なしでも）権限のない人の再送では積まない。実際：" + noAuth2.Code);
            var otherEvent = await Rb(x, x.Ca, x.Admin, E2, pv, op: opId, withOptions: false);
            Check(otherEvent.Code != 200 && StateOf() == "Unconnected" && (await Counts(h)).SequenceEqual(zero), "別イベントのURLに同じ operationId を送っても積まない（別の操作として扱われ、E1 の操作は変わらない）。実際：" + otherEvent.Code);
            var otherBody = await Rb(x, x.Ca, x.Admin, E1, pv, op: opId, reason: "別の理由", withOptions: false);
            Check(otherBody.Code != 200 && StateOf() == "Unconnected" && (await Counts(h)).SequenceEqual(zero), "内容の違う再送（operationId の衝突）では積まない。実際：" + otherBody.Code);

            // (3) 積める：同じ内容の再送で積み直す（再認証なし）。有効な1人（U1）と、メール確認済みの人だけ。
            var expected = await h.Db(d => d.EventRollbackAffectedUsers.AsNoTracking().Where(a => a.NoticeState == "Pending").Select(a => a.UserId).ToListAsync());
            Check(expected.Count >= 2, "（前提）Pending は2人以上");
            var ok = await Rb(x, x.Ca, x.Admin, E1, pv, op: opId, withOptions: false);
            Check(ok.Code == 200 && ok.Json().GetProperty("replayed").GetBoolean() && ok.Json().GetProperty("rollback").GetProperty("notification").GetProperty("state").GetString() == "queued", "同じ内容の再送で知らせを積み直す（queued）。実際：" + ok.Code + " " + ok.Body);
            var n = expected.Count.ToString();
            var counts = await Counts(h);
            Check(counts.SequenceEqual([n, "1", n, n, "1", n]) && StateOf() == "Queued", "受信箱・操作・宛先・準備・メールが宛先数、配信（端末1台）が1。実際：" + string.Join("/", counts));
            Check(await h.Db(d => d.EventRollbackAffectedUsers.AsNoTracking().CountAsync(a => a.NoticeState == "Queued")) == expected.Count && await h.Db(d => d.EventRollbackAffectedUsers.AsNoTracking().CountAsync(a => a.NoticeState == "Pending")) == 0, "宛先は Queued、Pending は残らない");
            var mails = await h.Db(d => d.Set<EventRollbackMail>().AsNoTracking().ToListAsync());
            var op = await h.Db(d => d.EventRollbackOperations.AsNoTracking().SingleAsync());
            var queuedAt = h.Clock.GetUtcNow().ToUnixTimeSeconds();
            Check(mails.All(m => m.ChangedAt == op.AcceptedAt && m.Due == queuedAt && m.Expires == queuedAt + 24 * 3600 && m.Status == "Pending"), "メールの期限は積み直した時刻から24時間（本文の日時は元の実行の時刻）");
            Check((await h.Db(d => d.Set<ManualNotificationOperation>().AsNoTracking().SingleAsync())).Body.Contains(EventRollbackNotice.Jst(op.AcceptedAt)), "本文の変更日時は元の実行の時刻");

            // (4) Unconnected 以外では何もしない（二重送信しない）：もう一度再送しても行は増えない。
            var third = await Rb(x, x.Ca, x.Admin, E1, pv, op: opId, withOptions: false);
            Check(third.Code == 200 && third.Json().GetProperty("rollback").GetProperty("notification").GetProperty("state").GetString() == "queued" && (await Counts(h)).SequenceEqual(counts), "Queued の再送では何も積まない（二重送信なし）");

            // 送信：積み直した知らせも送られる（Push1台・メール）。
            var push = new CapturePush(); var mail = new CaptureMail();
            h.Clock.Advance(TimeSpan.FromSeconds(5));
            await new NotificationWorker(h.App.Services.GetRequiredService<IServiceScopeFactory>(), h.Clock, push, mail).RunOnceAsync(CancellationToken.None);
            Check(push.Endpoints.Count == 1 && mail.Mails.Count == expected.Count, "積み直した知らせも送信される。Push " + push.Endpoints.Count + " メール " + mail.Mails.Count);
        }
        finally { Console.SetError(oldErr); x.Hook.OnStage = null; await Stop(x); }
    }

    // 宛先・強制・本文・送信。影響ユーザー4人（U1＝追加・U4＝削除・U3＝観覧の追加・U7＝観覧の削除）のうち、U3 は無効・U7 はメール未確認にして Skipped にする。
    static async Task RunNoticeMainAsync()
    {
        var x = await Start(o => o.EventRollbackReauthFailureLimit = 100000);
        try
        {
            var h = x.H;
            await Apply(x, false);
            // 合成イベントは Hidden だけでフェーズが不正（誰にも見えない）。製品と同じ Hidden＋View の2フェーズにする（スナップショットの前に入れる＝戻した後も残る）。
            await Sql(h, $"INSERT INTO Phases (Id,EventId,Kind,Name,MaxPicks,IsActive,SortOrder) VALUES ({Q(E1 + ":view")},{Q(E1)},'View','閲覧',0,0,9)");
            var snapA = await TakeSnapshot(x, E1);
            await Apply(x, true);
            await h.Db(async d => { await d.Users.Where(u => u.Id == x.U[2].Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Enabled, false)); await d.Users.Where(u => u.Id == x.U[6].Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, false)); });
            // U1（追加・オプトアウト中）・U4（削除）の端末。Push配信は無効（VAPID未設定）のまま。
            await AddDevice(x, x.U[0], "u1"); await AddDevice(x, x.U[3], "u4");
            await h.Db(async d => { d.Set<UserNotificationPreference>().Add(new UserNotificationPreference { UserId = x.U[0].Id, ManualPushOptedOut = true, DailyDigestOptedOut = false, Version = 1, ChangedAt = 1 }); await d.SaveChangesAsync(); });
            Check(await h.Db(d => d.Set<ManualNotificationPushActivation>().CountAsync()) == 0, "（前提）Push配信は無効（VAPID未設定）で、旧・全体スイッチの行も無い");
            h.Clock.Advance(TimeSpan.FromSeconds(2));
            var pv = await Preview(x, E1, snapA);
            Check(pv.Users.Length == 4, "（前提）影響ユーザーは4人（無効・メール未確認の人も一覧には出る）");
            var before = await Counts(h);
            Check(before.All(n => n == "0"), "（前提）知らせの行は無い");

            var opId = Op();
            var ok = await Rb(x, x.Ca, x.Admin, E1, pv, op: opId);
            Check(ok.Code == 200 && ok.Json().GetProperty("rollback").GetProperty("notification").GetProperty("state").GetString() == "queued", "知らせは queued（積んだ。送信済みではない）。実際：" + ok.Code + " " + ok.Body);
            await Sql(h, $"UPDATE SessionEvents SET ScheduledDate='2026-10-01T00:00:00Z' WHERE Id={Q(E1)}"); // 送信時点で一般の利用者にも見える（View）状態にする
            var op = await h.Db(d => d.EventRollbackOperations.AsNoTracking().SingleAsync());
            var users = await h.Db(d => d.EventRollbackAffectedUsers.AsNoTracking().ToListAsync());
            Check(op.NotificationState == "Queued" && users.Count == 4, "操作記録の NotificationState＝Queued");
            string Notice(Seed s) => users.Single(a => a.UserId == s.Id).NoticeState;
            Check(Notice(x.U[0]) == "Queued" && Notice(x.U[3]) == "Queued" && Notice(x.U[2]) == "Skipped" && Notice(x.U[6]) == "Skipped" && users.Single(a => a.UserId == x.U[2].Id).UserStatus == "disabled",
                "宛先：有効かつメール確認済みの2人は Queued、無効・メール未確認の2人は Skipped（送らない）");

            // 受信箱：Queued の2人だけ。本文は全員共通で、オプトアウトを無視して送っている旨を明記し、理由・操作者名・他人の情報・内部IDを含まない。
            var messages = await h.Db(d => d.Messages.AsNoTracking().Where(m => m.Title == EventRollbackNotice.Subject).ToListAsync());
            Check(messages.Count == 2 && messages.Select(m => m.UserId).Order(StringComparer.Ordinal).SequenceEqual(new[] { x.U[0].Id, x.U[3].Id }.Order(StringComparer.Ordinal)), "受信箱は Queued の2人だけに作る（Skipped の人・影響のない人へは作らない）");
            var allSeeds = new[] { x.Admin, x.Manager, x.Other, x.General }.Concat(x.U).ToArray();
            var names = new[] { "全体 太郎", "担当 花子", "利用者一", "利用者二", "利用者三", "利用者四", "利用者五", "利用者六", "利用者七" };
            bool Clean(string t) => !t.Contains(Sentinel) && !t.Contains("検査の理由") && !t.Contains("理由：") && allSeeds.All(s => !t.Contains(s.Id)) && names.All(n => !t.Contains(n)) && !t.Contains("@") && !t.Contains("http") && !t.Contains("erb:") && !t.Contains("mrb:") && !t.Contains(snapA);
            Check(messages.All(m => m.Body.Contains(EventRollbackNotice.OptOutNotice) && m.Body.Contains("元のタイトル") && m.Body.Contains("参加登録") && m.Body.Contains("（日本時間）") && Clean(m.Body) && Clean(m.Title)), "受信箱の本文：参加登録が変更された旨・イベント名・日時・オプトアウトを無視して送っている旨。理由・操作者名・他人の情報・内部IDなし");

            // Push：知らせ専用の強制。Admission を作らず、オプトアウト中の U1 の端末にも配信行を作る。
            var mrbOps = await h.Db(d => d.Set<ManualNotificationOperation>().AsNoTracking().ToListAsync());
            Check(mrbOps.Count == 1 && mrbOps[0].Id.StartsWith("mrb:") && mrbOps[0].PushMode == "Forced" && mrbOps[0].ForceReason == "ロールバック" && mrbOps[0].RecipientCount == 2 && mrbOps[0].ActorId == x.Admin.Id && Clean(mrbOps[0].Body + mrbOps[0].Subject),
                "強制Pushの操作行：mrb:・Forced・固定語の理由・宛先2人（理由・操作者名を本文に出さない）");
            var deliveries = await h.Db(d => d.Set<ManualNotificationPushDelivery>().AsNoTracking().ToListAsync());
            Check(deliveries.Count == 2 && deliveries.All(d => d.State == "Pending" && d.ExpiresAt == d.DueAt + ManualPushPlanner.AdmissionSeconds) && await h.Db(d => d.Set<ManualNotificationPushAdmission>().CountAsync()) == 0,
                "Push配信が無効（VAPID未設定）でも・オプトアウト中でも、端末2台ぶんの配信行ができる（Admission は使わない）");
            // メール：Queued の2人だけ。宛先・本文は保存しない。
            var mails = await h.Db(d => d.Set<EventRollbackMail>().AsNoTracking().OrderBy(m => m.UserId).ToListAsync());
            Check(mails.Count == 2 && mails.All(m => m.OperationId == op.Id && m.EventId == E1 && m.Status == "Pending" && m.Attempts == 0 && m.ChangedAt == op.AcceptedAt && m.Due == op.AcceptedAt && m.Expires == op.AcceptedAt + 24 * 3600 && m.Claim is null) &&
                  mails.Select(m => m.UserId).Order(StringComparer.Ordinal).SequenceEqual(new[] { x.U[0].Id, x.U[3].Id }.Order(StringComparer.Ordinal)), "メール配信行：Queued の2人だけ・Pending・期限は実行から24時間");

            // 送信：偽の送信器へ。Push は2台、メールは2通（送信時点の確認済みアドレス）。
            var push = new CapturePush(); var mail = new CaptureMail();
            h.Clock.Advance(TimeSpan.FromSeconds(5));
            await new NotificationWorker(h.App.Services.GetRequiredService<IServiceScopeFactory>(), h.Clock, push, mail).RunOnceAsync(CancellationToken.None);
            Check(push.Endpoints.Count == 2 && (await h.Db(d => d.Set<ManualNotificationPushDelivery>().AsNoTracking().ToListAsync())).All(d => d.State == "Accepted"), "全体スイッチOFF・オプトアウト中でも強制Pushを送った（Q26=B）。実際：" + push.Endpoints.Count + " " + string.Join(",", (await h.Db(d => d.Set<ManualNotificationPushDelivery>().AsNoTracking().ToListAsync())).Select(d => d.State + "/" + d.Reason)));
            var emails = await h.Db(d => d.Users.AsNoTracking().Where(u => u.Id == x.U[0].Id || u.Id == x.U[3].Id).Select(u => u.Email!).ToListAsync());
            Check(mail.Mails.Count == 2 && mail.Mails.Select(m => m.Recipient).Order().SequenceEqual(emails.Order()), "メールは Queued の2人の確認済みアドレスへ2通");
            Check(mail.Mails.All(m => m.TextBody.Contains(EventRollbackNotice.OptOutNotice) && m.TextBody.Contains("元のタイトル") && m.Subject.Contains("参加登録が変更されました") &&
                  !m.TextBody.Contains(Sentinel) && !m.TextBody.Contains("理由") && names.All(n => !m.TextBody.Contains(n) && !m.Subject.Contains(n)) && allSeeds.All(s => !m.TextBody.Contains(s.Id)) && !m.TextBody.Contains("http") && !m.TextBody.Contains("erb:")), "メール本文：オプトアウトを無視した旨を明記。理由・操作者名・他人の情報・内部IDなし");
            var done = await h.Db(d => d.Set<EventRollbackMail>().AsNoTracking().ToListAsync());
            Check(done.All(m => m.Status == "Sent" && m.SentAt is not null && m.Attempts == 1), "メール配信行は Sent・試行1回");
            await new NotificationWorker(h.App.Services.GetRequiredService<IServiceScopeFactory>(), h.Clock, push, mail).RunOnceAsync(CancellationToken.None);
            Check(push.Endpoints.Count == 2 && mail.Mails.Count == 2, "次の周期でも再び送らない（重複送信なし）");

            // 再送（同じ operationId・同じ内容）：知らせを二重に作らず、同じ状態を返す。
            var afterCounts = await Counts(h);
            var replay = await Rb(x, x.Ca, x.Admin, E1, pv, op: opId, withOptions: false);
            Check(replay.Code == 200 && replay.Json().GetProperty("replayed").GetBoolean() && replay.Json().GetProperty("rollback").GetProperty("notification").GetProperty("state").GetString() == "queued" && (await Counts(h)).SequenceEqual(afterCounts),
                "再送は保存済みの状態（queued）を返し、知らせの行を増やさない");
            Check(afterCounts.SequenceEqual(["2", "1", "2", "2", "2", "2"]), "知らせの行の件数：受信箱2・操作1・宛先2・準備2・配信2・メール2。実際：" + string.Join("/", afterCounts));
        }
        finally { await Stop(x); }
    }

    // 知らせの作成だけが失敗：実行は成功のまま（200）。NotificationState＝Unconnected・NoticeState＝Pending が残り、知らせの行は1つも残らない（SAVEPOINTで巻き戻す）。実行が失敗すれば知らせも残らない（段階注入）。
    static async Task RunNoticeFailureAsync()
    {
        var x = await Start(o => o.EventRollbackReauthFailureLimit = 100000);
        var oldErr = Console.Error; var err = new StringWriter(); Console.SetError(err);
        try
        {
            var h = x.H;
            await Apply(x, false);
            var snapA = await TakeSnapshot(x, E1);
            foreach (var stage in new[] { "notice", "notice-written" })
            {
                await Apply(x, true);
                h.Clock.Advance(TimeSpan.FromSeconds(2));
                var pv = await Preview(x, E1, snapA);
                var opsBefore = await OpCount(h); var stateBefore = Load(h.DbPath, E1);
                x.Hook.OnStage = s => s == stage ? throw new InvalidOperationException("注入した失敗 " + stage) : Task.CompletedTask;
                var r = await Rb(x, x.Ca, x.Admin, E1, pv);
                x.Hook.OnStage = null;
                Check(r.Code == 200 && r.Json().GetProperty("state").GetString() == "completed" && !r.Body.Contains("注入した失敗") && r.Json().GetProperty("rollback").GetProperty("notification").GetProperty("state").GetString() == "not-connected",
                    $"段階 {stage} で知らせの作成だけが失敗しても、実行は成功（200）。通知は not-connected（送られていない）。実際：{r.Code} {r.Body}");
                AssertRestored(h, EventSnapshotStore.Find(x.Root, E1, snapA)!.FilePath, E1, stateBefore, "知らせの失敗後");
                var op = await h.Db(d => d.EventRollbackOperations.AsNoTracking().OrderByDescending(o => o.AcceptedAt).ThenBy(o => o.Id).ToListAsync());
                var last = op.Single(o => o.Id.StartsWith("erb:") && !opsKnown.Contains(o.Id));
                opsKnown.Add(last.Id);
                var users = await h.Db(d => d.EventRollbackAffectedUsers.AsNoTracking().Where(a => a.OperationId == last.Id).ToListAsync());
                Check(await OpCount(h) == opsBefore + 1 && last.NotificationState == "Unconnected" && users.Count == 4 && users.All(a => a.NoticeState == "Pending"), "状態が残る：NotificationState＝Unconnected・NoticeState＝Pending（送られていないことが分かる）");
                Check((await Counts(h)).All(n => n == "0"), "受信箱・Push・メールの行は1つも残らない（SAVEPOINTで巻き戻した）。実際：" + string.Join("/", await Counts(h)));
                Check(await h.Db(d => d.Audits.CountAsync(a => a.Action == "EventRolledBack" && a.Id == last.Id)) == 1, "実行の監査は残る（実行は成功）");
            }
            Check(err.ToString().Split('\n').Count(l => l.StartsWith("SEM_EVENT_ROLLBACK_NOTICE_FAILED")) == 2 && !err.ToString().Contains("注入した") && !err.ToString().Contains(Sentinel), "標準エラーには固定語（SEM_EVENT_ROLLBACK_NOTICE_FAILED）だけを1行ずつ出す");
        }
        finally { Console.SetError(oldErr); await Stop(x); }
    }

    static readonly HashSet<string> opsKnown = [];
}
