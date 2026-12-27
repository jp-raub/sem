using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// 送信記録の保持日数による削除（<c>NotificationWorker.Retention.cs</c>）の検査：-1は消さない／行なしは90日／0でも未完了・期限内・Unknown・送信中は残る／各表の判定時刻（境界）／
/// 削除後に予約・開始通知・日次ダイジェストの周期を回しても行が作り直されず再送されない／消してはいけない表が残る／1回あたり500件／1時間間隔／外部キー違反なし。
/// 合成DB・FakeClock・偽の送信器だけ（実Push・実メールへは接続しない）。ワーカーは <c>RunOnceAsync</c> を直接呼ぶ。
/// </summary>
static class RetentionChecks
{
    const long Day = 86400;

    public static async Task RunAsync()
    {
        await DaysAsync();
        await EventPushAsync();
        await ManualPushAsync();
        await MailAsync();
        await DigestAsync();
        await LimitAndIntervalAsync();
        await NoRecreateScheduledAsync();
        await NoRecreateStartAsync();
        await NoRecreateDigestAsync();
    }

    static Task<int> Run(NotificationWorker w) => w.RunOnceAsync(CancellationToken.None);
    static Task SetDays(Env e, int? days) => days is null ? e.Sql("DELETE FROM \"ServiceSettings\"") : e.Sql("INSERT OR REPLACE INTO \"ServiceSettings\" (\"Id\",\"Name\",\"Description\",\"RowVersion\",\"DeliveryRetentionDays\") VALUES (1,'合成','',1,{0})", days.Value);

    static EventPushDelivery Ev(string id, string status, long expires, string userId = "u-admin") => new()
    {
        Id = id, EventId = Env.EventId, EntryId = id, Kind = "OpeningReminder", UserId = userId, DeviceId = "d-" + id, DeviceFingerprint = "f", SourceFingerprint = "s", RuleVersion = 1, Due = expires - 60, Expires = expires, Status = status,
        Attempts = status is "Pending" ? 0 : 1, Claim = status == "Sending" ? "c" : null, LeaseUntil = status == "Sending" ? expires + 1_000_000 : null, AcceptedAt = status == "Accepted" ? expires - 30 : null
    };

    static Task Add(Env e, params EventPushDelivery[] rows) => e.Db(async d => { d.AddRange(rows); await d.SaveChangesAsync(); });
    static Task<List<string>> EvIds(Env e) => e.Db(d => d.Set<EventPushDelivery>().AsNoTracking().Select(x => x.Id).OrderBy(x => x).ToListAsync());
    static string Join(IEnumerable<string> ids) => string.Join(",", ids.Order(StringComparer.Ordinal));

    static async Task<int> ForeignKeyViolations(Env e) => await e.Db(async d =>
    {
        var c = d.Database.GetDbConnection(); await c.OpenAsync();
        try { using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA foreign_key_check"; using var r = await cmd.ExecuteReaderAsync(); var n = 0; while (await r.ReadAsync()) n++; return n; }
        finally { await c.CloseAsync(); }
    });

    // ---- 日数の解決：-1は何もしない／行なしは90日／0は残さない（期限超過の完了だけ） ----
    static async Task DaysAsync()
    {
        await using var e = await Env.StartAsync();
        var now = e.Clock.Unix;
        await Add(e, Ev("old", "Accepted", now - 400 * Day), Ev("d91", "Failed", now - 91 * Day), Ev("d89", "Cancelled", now - 89 * Day));
        await SetDays(e, -1);
        await Run(e.NewWorker());
        Check(Join(await EvIds(e)) == "d89,d91,old", "-1（無制限）は何も消さない");

        await SetDays(e, null);
        Check(await e.Db(d => d.Set<ServiceSettings>().CountAsync()) == 0, "（準備）設定の行が無い");
        await Run(e.NewWorker());
        Check(Join(await EvIds(e)) == "d89", "設定の行が無ければ90日：90日を超えた完了だけ消え、89日前は残る");

        await SetDays(e, 0);
        await Add(e, Ev("exact", "Accepted", now), Ev("later", "Accepted", now + 1), Ev("pend", "Pending", now + 100), Ev("send", "Sending", now - 5 * Day));
        await Run(e.NewWorker());
        Check(Join(await EvIds(e)) == "later,pend,send", "0は残さない：期限が現在以前の完了（d89・exact）は消え、期限内の完了・Pending・送信中（Sending）は残る");
        Check(await ForeignKeyViolations(e) == 0, "外部キー違反なし");
    }

    // ---- 開催通知・準備通知・開始通知（EventPushDeliveries）の状態と境界 ----
    static async Task EventPushAsync()
    {
        await using var e = await Env.StartAsync();
        var now = e.Clock.Unix; var cutoff = now - 7 * Day;
        await SetDays(e, 7);
        await Add(e, Ev("acc", "Accepted", cutoff), Ev("fail", "Failed", cutoff - 1), Ev("can", "Cancelled", cutoff - 100), Ev("acc-in", "Accepted", cutoff + 1), Ev("send", "Sending", cutoff - 100));
        await Run(e.NewWorker());
        Check(Join(await EvIds(e)) == "acc-in,send", "完了（Accepted／Failed／Cancelled）かつ Expires <= now-7日 だけ消す（境界は含む）。1秒内側・送信中は残る");
    }

    // ---- 任意通知のPush（ManualNotificationPushDeliveries）と、消してはいけない表 ----
    static async Task ManualPushAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedAttendee("a"); await e.AddDevice(a.User); await e.AddDevice(a.User); await e.AddDevice(a.User);
       
        var sent = await e.Send("保持日数の検査", pushMode: ManualNotificationRules.ModeForced, forceReason: "合成の理由");
        Check(sent.Status == ManualNotificationStatus.Ok, "（準備）強制の任意通知を送る：" + sent.Status);
        var rows = await e.Deliveries();
        Check(rows.Count == 4, "（準備）端末4台ぶんの配信行：" + rows.Count);
        var now = e.Clock.Unix;
        await e.Sql("UPDATE \"ManualNotificationPushDeliveries\" SET \"State\"='Accepted',\"ProviderAcceptedAt\"={1},\"ExpiresAt\"={1} WHERE \"Id\"={0}", rows[0].Id, now - 10);
        await e.Sql("UPDATE \"ManualNotificationPushDeliveries\" SET \"State\"='Suppressed',\"ExpiresAt\"={1} WHERE \"Id\"={0}", rows[1].Id, now - 10);
        await e.Sql("UPDATE \"ManualNotificationPushDeliveries\" SET \"State\"='Unknown',\"ExpiresAt\"={1} WHERE \"Id\"={0}", rows[2].Id, now - 10);
        await e.Sql("UPDATE \"ManualNotificationPushDeliveries\" SET \"DueAt\"={1} WHERE \"Id\"={0}", rows[3].Id, now + 100000); // Pending のまま（期限内）
        await e.Sql("INSERT INTO \"ManualNotificationPushActivations\" (\"Id\",\"Enabled\",\"Epoch\") VALUES (1,1,1)"); // 旧・全体スイッチの行（廃止後は使わないが、保持日数の削除でも消さない）
        async Task<string> Counts() => string.Join("/", await e.Db(async d => new[]
        {
            await d.Set<ManualNotificationOperation>().CountAsync(), await d.Set<ManualNotificationRecipient>().CountAsync(), await d.Set<ManualNotificationPushAdmission>().CountAsync(), await d.Set<ManualNotificationPushPreparation>().CountAsync(),
            await d.Set<ManualNotificationPushActivation>().CountAsync(), await d.Audits.CountAsync(), await d.Set<ManualNotificationOperation>().CountAsync(o => o.ForceReason != null)
        }.Select(n => n.ToString())));
        var before = await Counts();
        Check(before.Split('/').All(n => n != "0"), "（準備）残すべき表に行がある：" + before);
        await SetDays(e, 0);
        await Run(e.NewWorker());
        var left = (await e.Deliveries()).Select(d => d.Id).Order(StringComparer.Ordinal).ToList();
        Check(left.SequenceEqual(new[] { rows[2].Id, rows[3].Id }.Order(StringComparer.Ordinal)), "完了（Accepted／Suppressed）かつ期限超過だけ消え、Unknown と Pending（期限内）は残る");
        Check(await Counts() == before, "操作・受信者・受付・準備・全体設定・監査・強制理由は消さない");
        Check(await ForeignKeyViolations(e) == 0, "外部キー違反なし");
    }

    // ---- 登録・解除メール（BusinessNotifications）：Due + 24時間 <= cutoff ----
    static async Task MailAsync()
    {
        await using var e = await Env.StartAsync();
        var now = e.Clock.Unix;
        async Task Seed(string id, string status, long due)
        {
            await e.Db(async d =>
            {
                d.RegistrationOperations.Add(new RegistrationOperation { Id = id, EventId = Env.EventId, ActorId = e.Admin.Id, SubjectId = e.Admin.Id, PhaseId = Env.EventId + ":view", Kind = "Register", Reason = "", At = "2026-10-25T00:00:00.000Z", RequestHash = "h", ResultJson = "[]" });
                d.BusinessNotifications.Add(new BusinessNotification
                {
                    Id = id, EventId = Env.EventId, UserId = e.Admin.Id, Kind = "Register", CreatedAt = "2026-10-25T00:00:00.000Z", ProtectedPayload = "x", Due = due, Status = status,
                    Claim = status == "Sending" ? "c" : null, LeaseUntil = status == "Sending" ? now + 1_000_000 : null, SentAt = status == "Sent" ? due : null
                });
                await d.SaveChangesAsync();
            });
        }
        var limit = now - Day - Day; // 保持1日：cutoff = now-1日。Due + 24時間 <= cutoff ⇔ Due <= now-2日
        await Seed("m-sent", "Sent", limit); await Seed("m-fail", "Failed", limit - 5); await Seed("m-can", "Cancelled", limit - 5);
        await Seed("m-in", "Sent", limit + 1); await Seed("m-send", "Sending", limit - 5); await Seed("m-pend", "Pending", now + 100000);
        await SetDays(e, 1);
        await Run(e.NewWorker());
        var ids = await e.Db(d => d.BusinessNotifications.AsNoTracking().Select(x => x.Id).OrderBy(x => x).ToListAsync());
        Check(Join(ids) == "m-in,m-pend,m-send", "完了かつ Due + 24時間 <= cutoff だけ消す（境界は含む）。1秒内側・送信中・Pending は残る");
        Check(await e.Db(d => d.RegistrationOperations.CountAsync()) == 6 && await ForeignKeyViolations(e) == 0, "登録・解除の操作記録は消さない・外部キー違反なし");
    }

    // ---- 日次ダイジェスト（DailyDigestMails）：DeadlineOf(Day) <= cutoff。DailyDigestRuns は残す ----
    static async Task DigestAsync()
    {
        await using var e = await Env.StartAsync();
        var users = new List<U>(); foreach (var t in new[] { "s", "f", "c", "x", "p", "k" }) users.Add(await e.SeedUser("dg" + t));
        var now = e.Clock.Unix; // 2026-10-26 00:00Z ＝ JST 09:00
        async Task Seed(string day, U u, string status)
        {
            await e.Db(async d =>
            {
                if (!await d.DailyDigestRuns.AnyAsync(r => r.Day == day)) d.DailyDigestRuns.Add(new DailyDigestRun { Day = day, CreatedAt = 1 });
                d.DailyDigestMails.Add(new DailyDigestMail
                {
                    Id = DailyDigestPlanner.MailId(day, u.Id), Day = day, UserId = u.Id, Due = status == "Pending" ? now + 1_000_000 : DailyDigestPlanner.DueOf(day), Status = status, Attempts = status == "Pending" ? 0 : 1,
                    Claim = status == "Sending" ? "c" : null, LeaseUntil = status == "Sending" ? now + 1_000_000 : null, SentAt = status == "Sent" ? now : null
                });
                await d.SaveChangesAsync();
            });
        }
        await Seed("2026-10-24", users[0], "Sent"); await Seed("2026-10-24", users[1], "Failed"); await Seed("2026-10-24", users[2], "Cancelled");
        await Seed("2026-10-24", users[3], "Sending"); await Seed("2026-10-24", users[4], "Pending");
        await Seed("2026-10-25", users[5], "Sent"); // 期限＝2026-10-27 00:00 JST（まだ先）
        Check(DailyDigestPlanner.DeadlineOf("2026-10-24") == DateTimeOffset.Parse("2026-10-25T15:00:00Z").ToUnixTimeSeconds(), "（準備）2026-10-24 の期限は 2026-10-26 00:00 JST");
        await SetDays(e, 0);
        e.Clock.Now = DateTimeOffset.Parse("2026-10-25T14:59:59Z"); // 期限の1秒前
        await Run(e.NewWorker());
        Check(await e.Db(d => d.DailyDigestMails.CountAsync()) == 6, "期限（翌々日 00:00 JST）の1秒前は消さない");
        e.Clock.Now = DateTimeOffset.Parse("2026-10-25T15:00:00Z"); // 期限ちょうど（JST 00:00。作成の時間帯外）
        await Run(e.NewWorker());
        var ids = await e.Db(d => d.DailyDigestMails.AsNoTracking().Select(x => x.Day + "|" + x.Status).OrderBy(x => x).ToListAsync());
        Check(Join(ids) == "2026-10-24|Pending,2026-10-24|Sending,2026-10-25|Sent", "期限ちょうどで完了（Sent／Failed／Cancelled）だけ消え、送信中・Pending・期限前の日は残る：" + Join(ids));
        Check(await e.Db(d => d.DailyDigestRuns.CountAsync()) == 2 && await ForeignKeyViolations(e) == 0, "DailyDigestRuns は消さない・外部キー違反なし");
    }

    // ---- 1回あたり500件・1時間間隔 ----
    static async Task LimitAndIntervalAsync()
    {
        await using var e = await Env.StartAsync();
        var now = e.Clock.Unix;
        await SetDays(e, 1);
        await Add(e, Enumerable.Range(0, 1200).Select(i => Ev("bulk" + i.ToString("D4"), "Accepted", now - 10 * Day)).ToArray());
        var w = e.NewWorker();
        await Run(w);
        Check((await EvIds(e)).Count == 700, "1回あたり各表500件まで（1200→700）");
        await Run(w); e.Clock.Advance(TimeSpan.FromSeconds(3599)); await Run(w);
        Check((await EvIds(e)).Count == 700, "前回から1時間未満（同時刻・3599秒後）は動かない");
        e.Clock.Advance(TimeSpan.FromSeconds(1)); await Run(w);
        Check((await EvIds(e)).Count == 200, "ちょうど1時間後に動く（700→200）");
        e.Clock.Advance(TimeSpan.FromHours(1)); await Run(w);
        Check((await EvIds(e)).Count == 0, "残りも次回に消える（200→0）");
        await Add(e, Ev("late", "Accepted", e.Clock.Unix - 10 * Day));
        await Run(w);
        Check((await EvIds(e)).Count == 1, "別のワーカーでなくても、1時間たつまで再び動かない");
        await Run(e.NewWorker());
        Check((await EvIds(e)).Count == 0, "再起動（新しいワーカー）後は最初の周期で動く");
    }

    // ---- 削除後に予約（開催通知）の周期を回しても作り直さず・再送しない ----
    static async Task NoRecreateScheduledAsync()
    {
        await using var e = await Env.StartAsync();
        await SchedulerChecks.SeedEventAsync(e, "evk", SchedulerChecks.T("10:00:00"), SchedulerChecks.T("09:00:00"), 1);
        var u = await e.SeedUser("a"); await e.Sql("INSERT INTO \"EventSpectators\" (\"EventId\",\"UserId\",\"RegisteredAt\",\"RegisteredBy\") VALUES ('evk',{0},'2026-01-01T00:00:00.000Z',{0})", u.Id); await e.AddDevice(u);
        using (var scope = e.Provider.CreateScope())
            Check((await new EventPushRuleService(scope.ServiceProvider.GetRequiredService<Sem.Web.Data.ApplicationDbContext>(), e.Clock).SaveAsync(new Sem.Authentication.AccountPasskeySession(e.Admin.Id, e.AdminSession, e.Admin.Stamp), "evk", "OpeningReminder", true, 0, CancellationToken.None)).Status == EventPushRuleStatus.Ok, "（準備）開催通知をONにする");
        SchedulerChecks.At(e, "07:00:00");
        Check(await SchedulerChecks.Run(e) == 1 && e.Sender.Count == 1 && (await SchedulerChecks.Deliveries(e)).Single().Status == "Accepted", "（準備）期日に1台へ送り、Accepted になる");
        await SetDays(e, 0);
        SchedulerChecks.At(e, "08:00:00"); // 期限（期日＋60分）ちょうど
        await SchedulerChecks.Run(e);
        Check((await SchedulerChecks.Deliveries(e)).Count == 0, "保持日数0：期限が過ぎた受理済みの配信行を消す");
        foreach (var t in new[] { "08:00:30", "08:30:00", "09:00:00", "11:00:00" })
        {
            SchedulerChecks.At(e, t); Check(await SchedulerChecks.Run(e, e.NewWorker()) == 0, "削除後の周期は何も送らない（" + t + "）");
        }
        Check((await SchedulerChecks.Deliveries(e)).Count == 0 && e.Sender.Count == 1, "削除した配信行は作り直されず、再送もされない");
        Check(await e.Db(d => d.Set<NotificationReservation>().CountAsync()) == 1 && await e.Db(d => d.Set<NotificationScheduleState>().CountAsync()) == 1, "予約・予定の状態は消さない");
    }

    // ---- 削除後に開始通知の周期を回しても作り直さず・再送しない ----
    static async Task NoRecreateStartAsync()
    {
        await using var e = await Env.StartAsync();
        await SchedulerChecks.SeedEventAsync(e, "evt", SchedulerChecks.T("10:00:00"), null, 2);
        var u = await e.SeedUser("b"); await e.AddDevice(u);
        using (var scope = e.Provider.CreateScope())
            Check((await new StartNotificationService(scope.ServiceProvider.GetRequiredService<Sem.Web.Data.ApplicationDbContext>(), e.Clock).SaveAsync(new Sem.Authentication.AccountPasskeySession(u.Id, "pref-" + u.Id, u.Stamp), "evt", "evt:t1", true, CancellationToken.None)).Status == StartPreferenceStatus.Ok, "（準備）本人が開始通知をONにする");
        SchedulerChecks.At(e, "10:00:05"); await SchedulerChecks.RecordStart(e, "evt", "evt:t1");
        Check(await SchedulerChecks.Run(e) == 1 && e.Sender.Count == 1, "（準備）実開始を記録すると1台へ送る");
        await SetDays(e, 0);
        SchedulerChecks.At(e, "10:05:05"); // 期限（実開始＋5分）ちょうど
        await SchedulerChecks.Run(e);
        Check((await SchedulerChecks.Deliveries(e)).Count == 0, "保持日数0：期限が過ぎた開始通知の配信行を消す");
        foreach (var t in new[] { "10:05:30", "10:30:00", "12:00:00" })
        {
            SchedulerChecks.At(e, t); Check(await SchedulerChecks.Run(e, e.NewWorker()) == 0, "削除後の周期は何も送らない（" + t + "）");
        }
        Check((await SchedulerChecks.Deliveries(e)).Count == 0 && e.Sender.Count == 1, "開始通知の行は作り直されず、再送もされない");
        Check(await e.Db(d => d.Set<PartStartPreference>().CountAsync()) == 1, "本人の開始通知の設定は消さない");
    }

    // ---- 削除後に日次ダイジェストの周期を回しても作り直さず・再送しない ----
    static async Task NoRecreateDigestAsync()
    {
        await using var e = await Env.StartAsync();
        var mail = new FakeMailSender { IncludeDigest = true };
        var subject = await e.SeedUser("sub");
        await e.Db(async d =>
        {
            d.RegistrationOperations.Add(new RegistrationOperation { Id = "op:dg", EventId = Env.EventId, ActorId = subject.Id, SubjectId = subject.Id, PhaseId = Env.EventId + ":view", Kind = "Register", Reason = "", At = ProfileQrService.Format(DateTimeOffset.Parse("2026-10-25T12:00:00+09:00")), RequestHash = "h", ResultJson = "[]" });
            await d.SaveChangesAsync();
        });
        e.Clock.Now = DateTimeOffset.Parse("2026-10-25T23:00:00Z"); // 2026-10-26 08:00 JST
        await e.NewWorker(mail: mail).RunOnceAsync(CancellationToken.None);
        Check(await e.Db(d => d.DailyDigestMails.CountAsync(m => m.Day == "2026-10-25" && m.Status == "Sent")) == 1 && mail.Count == 1, "（準備）対象日のダイジェストを作って送る");
        await SetDays(e, 0);
        e.Clock.Now = DateTimeOffset.Parse("2026-10-26T15:00:00Z"); // 期限（翌々日 00:00 JST）ちょうど
        await e.NewWorker(mail: mail).RunOnceAsync(CancellationToken.None);
        Check(await e.Db(d => d.DailyDigestMails.CountAsync(m => m.Day == "2026-10-25")) == 0, "保持日数0：期限が過ぎた送信行を消す");
        foreach (var t in new[] { "2026-10-26T23:00:00Z", "2026-10-27T00:00:00Z", "2026-10-27T08:00:00Z", "2026-10-28T00:00:00Z" })
        {
            e.Clock.Now = DateTimeOffset.Parse(t); await e.NewWorker(mail: mail).RunOnceAsync(CancellationToken.None);
        }
        Check(await e.Db(d => d.DailyDigestMails.CountAsync(m => m.Day == "2026-10-25")) == 0 && mail.Count == 1, "削除した日の送信行は作り直されず、再送もされない");
        Check(await e.Db(d => d.DailyDigestRuns.CountAsync(r => r.Day == "2026-10-25")) == 1 && await e.Db(d => d.RegistrationOperations.CountAsync()) == 1 && await ForeignKeyViolations(e) == 0, "DailyDigestRuns・操作記録は残る・外部キー違反なし");
    }
}
