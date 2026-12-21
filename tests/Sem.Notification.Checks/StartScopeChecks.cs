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
/// 曲の開始通知の範囲「全曲一括」（PartStartScope=All。T66 PR-1）の配信の検査。FakeClock・偽の送信器・一時SQLiteだけ。
/// 設定は製品の <see cref="NotificationSettingsService"/>（本人のセッション）で保存し、実開始は進行の記録を直接作る。
/// 確かめること：All の人は本人が担当する曲だけが対象（曲ごとの指定は見ない）・切替より後の実開始だけ（遡及しない）・送る方法は本人の開始設定（Push／メール）・
/// 担当でない人・開始設定がOFFの人へは送らない・全曲一括の間は曲ごとの指定を選べない（OFFにするのは通る）・曲単位へ戻すと従来どおり。
/// </summary>
static class StartScopeChecks
{
    public static async Task RunAsync()
    {
        await PushAsync();
        await MailAsync();
        await RecheckAsync();
    }

    static async Task<NotificationSettingsResult> Save(Env e, U u, string eventId, long expected, NotificationFlags f, string? scope)
    {
        using var scope0 = e.Provider.CreateScope();
        return await new NotificationSettingsService(scope0.ServiceProvider.GetRequiredService<ApplicationDbContext>(), e.Clock)
            .SaveEventAsync(new AccountPasskeySession(u.Id, "scope-" + u.Id, u.Stamp), eventId, new(expected, f, scope), CancellationToken.None);
    }

    static Task Marker(Env e, string eventId, U u) => e.Db(async d =>
    {
        d.Set<EventNotificationSetting>().Add(new EventNotificationSetting { EventId = eventId, UserId = u.Id, PushOpening = true, PushPreparation = true, Version = 1, ChangedAt = 1 }); // 新方式のイベントにする目印の行
        await d.SaveChangesAsync();
    });

    static async Task<StartPreferenceResult> Pref(Env e, U u, string eventId, string partId, bool on)
    {
        using var scope = e.Provider.CreateScope();
        return await new StartNotificationService(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), e.Clock)
            .SaveAsync(new AccountPasskeySession(u.Id, "pref-" + u.Id, u.Stamp), eventId, partId, on, CancellationToken.None);
    }

    static Task<List<EventPushDelivery>> Starts(Env e) => e.Db(d => d.Set<EventPushDelivery>().AsNoTracking().Where(x => x.Kind == "PartStart").OrderBy(x => x.Id).ToListAsync());
    static Task<List<EventMailDelivery>> Mails(Env e) => e.Db(d => d.Set<EventMailDelivery>().AsNoTracking().Where(x => x.Kind == "PartStart").OrderBy(x => x.Id).ToListAsync());
    static readonly NotificationFlags PushOn = new(true, true, true, false, false, false), PushOff = new(true, true, false, false, false, false), MailOn = new(true, true, false, false, false, true);

    // ---- Push ----
    static async Task PushAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "esa", T("10:00:00"), null, 4);
        var a = await Performer(e, "esa", 1, "a");   // 全曲一括（Push ON）。1曲目の担当
        var b = await Performer(e, "esa", 2, "b");   // 曲単位（従来）。2曲目の担当で、2曲目を曲ごとにON
        var c = await Spectator(e, "esa", "c");      // 全曲一括だが担当なし
        var f = await Performer(e, "esa", 3, "f");   // 全曲一括だが Push の開始設定がOFF
        var marker = await e.SeedUser("m"); await Marker(e, "esa", marker);
        At(e, "08:00:00");
        Check((await Pref(e, a.User, "esa", "esa:t4", true)).Status == StartPreferenceStatus.Ok, "（準備）aは先に4曲目を曲ごとにONにしておく");
        At(e, "09:00:00");
        Check((await Pref(e, b.User, "esa", "esa:t2", true)).Status == StartPreferenceStatus.Ok, "（準備）bは2曲目を曲ごとにON（曲単位）");
        foreach (var (u, flags) in new[] { (a.User, PushOn), (c.User, PushOn), (f.User, PushOff) })
            Check((await Save(e, u, "esa", 0, flags, PartStartScopes.All)).Status == NotificationSettingsStatus.Ok, "（準備）全曲一括へ切り替える");
        var row = await e.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.UserId == a.User.Id));
        Check(row.PartStartScope == "All" && row.PartStartScopeArmedAt == U(T("09:00:00")) && row.PartStartScopeArmedProgressVersion == 0 && row.Version == 1, "全曲一括の切替時刻・進行の版（記録なしは0）が保存される");

        At(e, "10:03:05"); await RecordStart(e, "esa", "esa:t1");
        Check(await Run(e) == 1, "全曲一括のaは、担当の1曲目の実開始で送る（曲ごとの指定なしでも）");
        var starts = await Starts(e);
        Check(starts.Count == 1 && starts[0].UserId == a.User.Id && starts[0].EntryId == "start:esa:t1" && starts[0].RuleVersion == U(T("09:00:00")) && starts[0].Status == "Accepted" && starts[0].Due == U(T("10:03:05")) && starts[0].Expires == starts[0].Due + 300 &&
              starts[0].SourceFingerprint == StartNotificationScheduler.Fingerprint("esa", "esa:t1", a.User.Id, U(T("10:03:05"))), "配信：RuleVersion＝切替時刻・Due＝実開始・期限＝実開始＋5分・指紋は従来と同じ式");
        Check(e.Sender.Count == 1 && e.Sender.Calls.Single().Endpoint == a.Endpoint, "送信先は本人の端末だけ（担当のないc・Pushの開始設定がOFFのfへは送らない）");

        At(e, "10:08:00"); await RecordStart(e, "esa", "esa:t4");
        Check(await Run(e) == 0 && (await Starts(e)).Count == 1, "全曲一括の間は、曲ごとの指定（4曲目）を見ない。担当でない曲は送らない");
        At(e, "10:12:00"); await RecordStart(e, "esa", "esa:t2");
        Check(await Run(e) == 1 && (await Starts(e)).Count == 2 && (await Starts(e)).Any(x => x.UserId == b.User.Id && x.EntryId == "start:esa:t2" && x.RuleVersion == 1), "曲単位のbは、従来どおり曲ごとの指定の曲だけ送る（RuleVersion＝指定の版）");
        At(e, "10:16:00"); await RecordStart(e, "esa", "esa:t3");
        Check(await Run(e) == 0 && (await Starts(e)).Count == 2, "Pushの開始設定がOFFのfは、全曲一括でも担当曲のPushを送らない");
        At(e, "10:30:00"); Check(await Run(e) == 0 && e.Sender.Count == 2, "繰り返し照合しても再送・重複しない");

        // 全曲一括の間は曲ごとの指定を選べない。OFFにするのは通る。
        var on = await Pref(e, a.User, "esa", "esa:t1", true);
        Check(on.Status == StartPreferenceStatus.ScopeAll && await e.Db(d => d.Set<PartStartPreference>().CountAsync(p => p.UserId == a.User.Id && p.PartId == "esa:t1")) == 0, "全曲一括の間は、曲ごとの指定をONにできない（ScopeAll・行を作らない）");
        Check((await Pref(e, a.User, "esa", "esa:t4", false)).Status == StartPreferenceStatus.Ok, "OFFにする操作は全曲一括でも通る");

        // 切替より前の実開始は遡及しない（別イベント）。
        await SeedEventAsync(e, "esb", T("10:00:00"), null, 2);
        var d1 = await Performer(e, "esb", 1, "d"); await Marker(e, "esb", marker);
        At(e, "10:40:00"); await RecordStart(e, "esb", "esb:t1");
        At(e, "10:41:00"); Check((await Save(e, d1.User, "esb", 0, PushOn, PartStartScopes.All)).Status == NotificationSettingsStatus.Ok, "（準備）実開始の後に全曲一括へ切り替える");
        Check(await Run(e) == 0 && (await Starts(e)).All(x => x.EventId != "esb"), "切替より前の実開始は通知しない（遡及しない）");
        At(e, "10:50:00"); await RecordStart(e, "esb", "esb:t2");
        Check(await Run(e) == 0, "担当でない曲（2曲目）の実開始は通知しない");
    }

    // ---- メール ----
    static async Task MailAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "esm", T("10:00:00"), null, 3);
        var a = await Performer(e, "esm", 1, "a");  // 全曲一括・メールの開始がON
        var b = await Performer(e, "esm", 2, "b");  // 全曲一括・メールの開始がOFF（Pushの開始がON）
        var marker = await e.SeedUser("m"); await Marker(e, "esm", marker);
        At(e, "09:00:00");
        Check((await Save(e, a.User, "esm", 0, MailOn, PartStartScopes.All)).Status == NotificationSettingsStatus.Ok && (await Save(e, b.User, "esm", 0, PushOn, PartStartScopes.All)).Status == NotificationSettingsStatus.Ok, "（準備）全曲一括へ切り替える");
        var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
        At(e, "10:03:05"); await RecordStart(e, "esm", "esm:t1"); await Run(e, w);
        var rows = await Mails(e);
        Check(rows.Count == 1 && rows[0].UserId == a.User.Id && rows[0].EntryId == "start:esm:t1" && rows[0].Status == "Sent" && rows[0].RuleVersion == U(T("09:00:00")) && mail.Count == 1 && mail.Calls.Single().To == a.User.Id[2..] + "@example.invalid", "開始メール：全曲一括でメールの開始がONのaへ、担当曲の実開始で送る");
        At(e, "10:08:05"); await RecordStart(e, "esm", "esm:t2"); await Run(e, w);
        Check((await Mails(e)).Count == 1 && mail.Count == 1, "メールの開始がOFFのbへはメールを送らない（Pushの開始設定は別）");
        Check((await Starts(e)).Any(x => x.UserId == b.User.Id && x.EntryId == "start:esm:t2") && !(await Starts(e)).Any(x => x.UserId == a.User.Id), "bのPushは全曲一括のPushの開始設定で送り、aは（Pushの開始がOFFなので）Pushを送らない");
        await Run(e, w); At(e, "10:08:30"); await Run(e, w);
        Check(mail.Count == 1 && (await Mails(e)).Count == 1, "繰り返しても一度だけ");
    }

    // ---- 送信直前の再確認：切替を戻す・開始設定を切る ----
    static async Task RecheckAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "esr", T("10:00:00"), null, 2);
        var a = await Performer(e, "esr", 1, "a");
        var marker = await e.SeedUser("m"); await Marker(e, "esr", marker);
        At(e, "09:00:00");
        Check((await Save(e, a.User, "esr", 0, PushOn, PartStartScopes.All)).Status == NotificationSettingsStatus.Ok, "（準備）全曲一括");
        // 実開始の直後に、周期の前で本人が曲単位へ戻す（曲ごとの指定は無い）：送らない。
        At(e, "10:03:05"); await RecordStart(e, "esr", "esr:t1");
        Check((await Save(e, a.User, "esr", 1, PushOn, PartStartScopes.PerSong)).Status == NotificationSettingsStatus.Ok, "（準備）実開始の後に曲単位へ戻す");
        var row = await e.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.UserId == a.User.Id));
        Check(row.PartStartScope == "PerSong" && row.PartStartScopeArmedAt is null && row.PartStartScopeArmedProgressVersion is null, "曲単位へ戻すと基準（切替時刻・進行の版）を消す");
        Check(await Run(e) == 0 && e.Sender.Count == 0 && (await Starts(e)).Count == 0, "曲単位へ戻した後は、全曲一括の通知を送らない（曲ごとの指定が無いため）");
        // 同じ範囲の再保存は基準を動かさない。
        At(e, "11:00:00");
        Check((await Save(e, a.User, "esr", 2, PushOn, PartStartScopes.All)).Status == NotificationSettingsStatus.Ok, "（準備）再び全曲一括");
        var armed = (await e.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.UserId == a.User.Id))).PartStartScopeArmedAt;
        At(e, "11:30:00");
        Check((await Save(e, a.User, "esr", 3, PushOff, null)).Status == NotificationSettingsStatus.Ok && (await e.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.UserId == a.User.Id))) is { PartStartScope: "All" } r2 && r2.PartStartScopeArmedAt == armed, "範囲を省略した保存は範囲と基準を変えない");
        Check((await Save(e, a.User, "esr", 4, PushOn, PartStartScopes.All)).Status == NotificationSettingsStatus.Ok && (await e.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.UserId == a.User.Id))).PartStartScopeArmedAt == armed, "同じ範囲の再保存は基準（切替時刻）を動かさない");
        // 「デフォルトに戻す」は曲単位へ戻す。
        using (var scope = e.Provider.CreateScope())
            Check((await new NotificationSettingsService(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), e.Clock).ResetEventSettingAsync(new AccountPasskeySession(a.User.Id, "scope-" + a.User.Id, a.User.Stamp), "esr", 5, CancellationToken.None)).Status == NotificationSettingsStatus.Ok, "（準備）デフォルトに戻す");
        Check((await e.Db(d => d.Set<EventNotificationSetting>().AsNoTracking().SingleAsync(x => x.UserId == a.User.Id))) is { PartStartScope: "PerSong", PartStartScopeArmedAt: null }, "「デフォルトに戻す」は範囲も曲単位へ戻す");
    }
}
