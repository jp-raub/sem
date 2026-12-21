using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;
using static SchedulerChecks;

/// <summary>
/// 本人のイベントごとの通知設定（<c>EventNotificationSettings</c>。T64-1）の、開催通知・準備通知のPush宛先判定への反映の検査。FakeClock・偽の送信器・一時SQLiteだけ。
/// 規則：管理者のルール（EventPushRule）がONで、かつ本人の行が無いか該当のPushがON。行が無い利用者・イベントは現在の動作のまま（行は作らない）。開始通知は曲ごとの本人の設定を優先し、イベント単位の PushPartStart では変わらない。
/// 設定の読み書き・遅延コピー・デフォルトに戻すは tests/Sem.EventAdmin.Checks（NotificationSettingsChecks）。
/// </summary>
static class NotificationSettingsDeliveryChecks
{
    public static async Task RunAsync()
    {
        await OpeningAsync();
        await PreparationAsync();
        await RuleGateAsync();
        await RecheckAsync();
        await StartPriorityAsync();
        await DefaultFollowAsync();
    }

    static Task Setting(Env e, string eventId, U u, bool pushOpening, bool pushPreparation, bool pushPartStart = false) => e.Db(async d =>
    {
        d.Set<EventNotificationSetting>().Add(new EventNotificationSetting { EventId = eventId, UserId = u.Id, PushOpening = pushOpening, PushPreparation = pushPreparation, PushPartStart = pushPartStart, Version = 1, ChangedAt = 1 });
        await d.SaveChangesAsync();
    });

    static Task<int> Settings(Env e) => e.Db(d => d.Set<EventNotificationSetting>().CountAsync());

    // ---- 開催通知：開催のPushをOFFにした人には送らない。ONの人・行のない人には従来どおり送る ----
    static async Task OpeningAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evn", T("10:00:00"), T("09:00:00"), 2);
        var off = await Spectator(e, "evn", "off"); var on = await Spectator(e, "evn", "on"); var none = await Spectator(e, "evn", "none"); var prepOff = await Spectator(e, "evn", "prepoff");
        await Setting(e, "evn", off.User, pushOpening: false, pushPreparation: true);
        await Setting(e, "evn", on.User, pushOpening: true, pushPreparation: false);
        await Setting(e, "evn", prepOff.User, pushOpening: true, pushPreparation: false, pushPartStart: true); // 準備OFFでも開催には影響しない
        await Rule(e, "evn", "OpeningReminder", true); At(e, "00:00:00"); await Run(e);
        At(e, "07:00:00");
        Check(await Run(e) == 3, "開催通知：開催のPushをOFFにした人（1人）を除く3人へ送る");
        var rows = await Deliveries(e, "evn");
        Check(rows.Count == 3 && rows.All(x => x.Status == "Accepted" && x.Kind == "OpeningReminder") &&
              rows.Select(x => x.UserId).Order().SequenceEqual(new[] { on.User.Id, none.User.Id, prepOff.User.Id }.Order()) && !rows.Any(x => x.UserId == off.User.Id) &&
              !e.Sender.Calls.Any(c => c.Endpoint == off.Endpoint), "宛先は設定の行がない人・開催がONの人・準備だけOFFの人。開催OFFの人へは配信行も送信もない");
        Check(await Settings(e) == 3, "判定は設定の行を作らない（行のない人の行は増えない）");
    }

    // ---- 準備通知：準備のPushをOFFにした人には送らない。開催のOFFは影響しない ----
    static async Task PreparationAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evq", T("10:00:00"), null, 2);
        var off = await Performer(e, "evq", 1, "off"); var other = await Performer(e, "evq", 2, "other");
        await Setting(e, "evq", off.User, pushOpening: true, pushPreparation: false);
        await Setting(e, "evq", other.User, pushOpening: false, pushPreparation: true); // 開催OFFでも準備には影響しない
        await Rule(e, "evq", "SongPreparation", true); At(e, "00:00:00"); await Run(e);
        At(e, "09:50:00");
        Check(await Run(e) == 0 && (await Deliveries(e, "evq")).Count == 0 && e.Sender.Count == 0, "準備のPushをOFFにした人の曲（1曲目）には、準備通知を作らず送らない");
        At(e, "10:10:05"); await RecordStart(e, "evq", "evq:t1");
        Check(await Run(e) == 1 && (await Deliveries(e, "evq")).Single().UserId == other.User.Id && e.Sender.Calls.Single().Endpoint == other.Endpoint, "2曲目は（開催だけOFFの）本人へ従来どおり送る");
    }

    // ---- 管理者のルールの内側：ルールがOFFなら、利用者がONでも送らない。ルールONでも利用者のONは送る範囲を広げない ----
    static async Task RuleGateAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evg", T("10:00:00"), T("09:00:00"), 1);
        var a = await Spectator(e, "evg", "a");
        await Setting(e, "evg", a.User, pushOpening: true, pushPreparation: true, pushPartStart: true);
        At(e, "07:00:00");
        Check(await Run(e) == 0 && (await Deliveries(e)).Count == 0 && e.Sender.Count == 0, "管理者のルールがOFF（行なし）なら、本人の設定がONでも送らない");
        Check((await Rule(e, "evg", "OpeningReminder", true)).Version == 1, "（準備）ルールをONにする");
        At(e, "07:00:00"); await Run(e);
        Check((await Deliveries(e)).Count == 1 && e.Sender.Count == 1, "ルールがONなら、本人がONの人へ送る");
    }

    // ---- 送信直前の再確認：待機中に本人がOFFにしたら送らない（Recipient）。ONへの変更・行の追加は影響しない ----
    static async Task RecheckAsync()
    {
        var (e, a, calls) = await PendingOne("evh"); await using var _ = e;
        await Setting(e, "evh", a.User, pushOpening: false, pushPreparation: true);
        await ExpectCancelled(e, calls, "Recipient", "待機中に本人が開催のPushをOFFにしたら送らない");
        var (e2, a2, calls2) = await PendingOne("evi"); await using var _2 = e2;
        await Setting(e2, "evi", a2.User, pushOpening: true, pushPreparation: false);
        At(e2, "07:01:01"); await Run(e2);
        Check((await Deliveries(e2)).Single().Status == "Accepted" && e2.Sender.Count == calls2 + 1, "待機中に行ができても該当のPushがONなら送る");
    }

    // ---- 開始通知：曲ごとの本人の設定が優先。イベント単位の PushPartStart はOFFでも曲ごとのONは送り、設定がなくても従来どおり ----
    static async Task StartPriorityAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evt", T("10:00:00"), null, 2);
        var a = await e.SeedUser("a"); await e.AddDevice(a); var b = await e.SeedUser("b"); await e.AddDevice(b);
        await Setting(e, "evt", a, pushOpening: true, pushPreparation: true, pushPartStart: false); // イベント単位の開始はOFF
        await Setting(e, "evt", b, pushOpening: true, pushPreparation: true, pushPartStart: true);  // イベント単位の開始はON（曲ごとの指定がなければ何も送らない）
        At(e, "09:00:00");
        using (var scope = e.Provider.CreateScope())
            Check((await new StartNotificationService(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), e.Clock)
                .SaveAsync(new AccountPasskeySession(a.Id, "pref-" + a.Id, a.Stamp), "evt", "evt:t1", true, CancellationToken.None)).Status == StartPreferenceStatus.Ok, "（準備）aが1曲目の開始通知をONにする");
        At(e, "10:03:05"); await RecordStart(e, "evt", "evt:t1");
        Check(await Run(e) == 1 && (await Deliveries(e)).Single(x => x.Kind == "PartStart").UserId == a.Id && e.Sender.Count == 1, "曲ごとのONが優先：イベント単位の開始がOFFでも曲ごとにONなら送り、イベント単位がONだけの人（曲ごとの指定なし）へは送らない");
    }

    // ---- Q39=A：新方式のイベントで本人の行がない人は、本人の現在の既定に従う（従来のイベントは今までどおり） ----
    static async Task DefaultFollowAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evd", T("10:00:00"), T("09:00:00"), 1);
        var withRow = await Spectator(e, "evd", "row"); var noRowDefaultOff = await Spectator(e, "evd", "doff"); var noRowDefaultMail = await Spectator(e, "evd", "dmail"); var noRowBuiltIn = await Spectator(e, "evd", "built");
        // 従来のイベント（行が1つもない）：Push は除かず、メールは送らない。本人の既定は見ない。
        await e.Db(async d =>
        {
            d.Set<UserEventNotificationDefault>().Add(new UserEventNotificationDefault { UserId = noRowDefaultOff.User.Id, PushOpening = false, PushPreparation = true, MailOpening = false, Version = 1, ChangedAt = 1 });
            d.Set<UserEventNotificationDefault>().Add(new UserEventNotificationDefault { UserId = noRowDefaultMail.User.Id, PushOpening = true, PushPreparation = true, MailOpening = true, Version = 1, ChangedAt = 1 });
            await d.SaveChangesAsync();
        });
        var legacyPush = await e.Db(d => NotificationScheduler.RecipientsAsync(d, "evd", "OpeningReminder", null, default));
        var legacyMail = await e.Db(d => NotificationScheduler.MailRecipientsAsync(d, "evd", "OpeningReminder", null, default));
        Check(legacyPush.Count == 4 && legacyMail.Count == 0, "従来のイベント：Push は4人とも除かず、メールは送らない（本人の既定は見ない）");
        // 新方式にする（誰か1人の行を作る）。
        await Setting(e, "evd", withRow.User, pushOpening: true, pushPreparation: true);
        var push = await e.Db(d => NotificationScheduler.RecipientsAsync(d, "evd", "OpeningReminder", null, default));
        var mail = await e.Db(d => NotificationScheduler.MailRecipientsAsync(d, "evd", "OpeningReminder", null, default));
        Check(push.Count == 3 && !push.Contains(noRowDefaultOff.User.Id) && push.Contains(withRow.User.Id) && push.Contains(noRowDefaultMail.User.Id) && push.Contains(noRowBuiltIn.User.Id),
            "新方式：行のない人は本人の現在の既定に従う（既定で開催PushがOFFの人は除く。既定なしの人は組込みの既定でON）");
        Check(mail.Count == 1 && mail[0] == noRowDefaultMail.User.Id, "新方式：メールは、行のない人でも本人の既定でメール開催がONの人だけへ送る（行ありでメールOFFの人・既定なしの人へは送らない）");
        Check(await Settings(e) == 1, "判定は設定の行を作らない");
    }
}
