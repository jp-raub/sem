using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>受付（Admission／Preparation／Delivery）・ワーカーの遷移・再確認・競合・漏えいの検査。偽の送信器・一時SQLiteだけ。</summary>
static class WorkerChecks
{
    public static async Task RunAsync()
    {
        await AdmissionAsync();
        await OptOutAsync();
        await ManualPushModeAsync();
        await RetroactiveAsync();
        await SwitchApiAsync();
        await RollbackAsync();
        await TransitionsAsync();
        await BackoffChainAsync();
        await LeaseAsync();
        await RechecksAsync();
        await ConcurrencyAsync();
        await LeakAsync();
        await LifecycleAsync();
        await FailureNoticeAsync();
    }

    static async Task<int> Count<T>(Env e) where T : class => await e.Db(d => d.Set<T>().CountAsync());

    // ---- 受付：Activation が OFF なら何も作らず、ON なら Admission・Preparation・Delivery を同じTxで作る ----
    static async Task AdmissionAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedAttendee("a"); var b = await e.SeedAttendee("b", device: false); var c = await e.SeedAttendee("c");
        var (c2, _) = await e.AddDevice(c.User); // cは2台
        var stale = await e.SeedAttendee("stale", device: false); var staleDevice = await e.AddDevice(new U(stale.User.Id, "old-stamp")); // 古いSecurityStampの端末
        var revoked = await e.SeedAttendee("rev"); await e.Sql("INSERT INTO \"RevokedAuthSessions\" (\"TokenHash\",\"UserId\",\"RevokedAt\") SELECT \"SessionHash\", \"UserId\", '2026-01-01T00:00:00Z' FROM \"PushDevices\" WHERE \"Id\"={0}", revoked.DeviceId);

        var off = await e.Send("OFFの通知");
        Check(off.Status == ManualNotificationStatus.Ok && off.RecipientCount == 5, "Activation が無い（OFF）でも受信箱の送信は成功する（宛先5人）");
        Check(await Count<ManualNotificationPushActivation>(e) == 0 && await Count<ManualNotificationPushAdmission>(e) == 0 && await Count<ManualNotificationPushPreparation>(e) == 0 && await Count<ManualNotificationPushDelivery>(e) == 0,
            "OFFのとき Activation／Admission／Preparation／Delivery を作らない");
        Check(await e.Db(d => d.Set<ManualNotificationRecipient>().AllAsync(r => r.PushState == "Pending")), "宛先の PushState は Pending のまま");

        await e.ActivationOn(epoch: 7);
        e.Clock.Advance(TimeSpan.FromSeconds(5));
        var on = await e.Send("ONの通知");
        Check(on.Status == ManualNotificationStatus.Ok, "ONで送信できる");
        var admission = await e.Db(d => d.Set<ManualNotificationPushAdmission>().AsNoTracking().SingleAsync());
        Check(admission.OperationId == on.Sent!.Id && admission.Epoch == 7 && admission.AcceptedAt == e.Clock.Unix && admission.ExpiresAt == admission.AcceptedAt + 600, "Admission：操作Id・Epoch＝現在値・受付時刻・期限＝受付＋600秒");
        var preps = await e.Db(d => d.Set<ManualNotificationPushPreparation>().AsNoTracking().ToListAsync());
        Check(preps.Count == 5 && preps.Count(p => p.Outcome == "Prepared") == 2 && preps.Count(p => p.Outcome == "NoDevice") == 3 && preps.Where(p => p.Outcome == "NoDevice").All(p => p.DeviceCount == 0), "Preparation：宛先ごとに1行（端末あり2人・なし3人）");
        var rows = await e.Deliveries();
        Check(rows.Count == 3 && rows.All(r => r.State == "Pending" && r.Attempts == 0 && r.ExpiresAt == admission.ExpiresAt && r.DueAt == admission.AcceptedAt && r.Id.Length == 64 && r.BindingFingerprint.Length == 64),
            "Delivery：端末ごと（a1台＋c2台。古いSecurityStamp・失効セッションの端末は作らない）／Pending／期限＝受付＋600");
        Check(preps.Single(p => p.RecipientId == rows.First(r => r.DeviceId == a.DeviceId).RecipientId).DeviceCount == 1 && preps.Single(p => p.RecipientId == rows.First(r => r.DeviceId == c2).RecipientId).DeviceCount == 2, "Preparation の端末数が一致");
        Check(rows.All(r => !r.Id.Contains("fcm") && !r.BindingFingerprint.Contains("fcm") && !r.Reason.Contains("fcm")), "Delivery に endpoint を複製しない（ダイジェストだけ）");
        _ = b; _ = staleDevice;

        // 同じ requestId の再送は新しい Delivery を作らない（冪等）。
        var again = await e.Send("ONの通知", requestId: null);
        Check(again.Status == ManualNotificationStatus.Ok && await Count<ManualNotificationPushAdmission>(e) == 2, "別の送信は別の Admission を作る");
        var replayId = Guid.NewGuid().ToString("D");
        var first = await e.Send("再送", replayId); var replay = await e.Send("再送", replayId);
        Check(first.Sent!.Id == replay.Sent!.Id && await Count<ManualNotificationPushAdmission>(e) == 3 && await Count<ManualNotificationPushDelivery>(e) == 9, "同じ requestId の再送は Admission・Delivery を増やさない");
    }

    // ---- オプトアウト：受付時に端末を作らず（Preparation＝OptedOut）、受信箱の宛先には影響しない。行が無い＝受け取る ----
    static async Task OptOutAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedAttendee("a"); var b = await e.SeedAttendee("b"); var c = await e.SeedAttendee("c");
        await e.Sql("INSERT INTO \"UserNotificationPreferences\" (\"UserId\",\"ManualPushOptedOut\",\"DailyDigestOptedOut\",\"Version\",\"ChangedAt\") VALUES ({0},1,0,1,0)", a.User.Id);
        await e.Sql("INSERT INTO \"UserNotificationPreferences\" (\"UserId\",\"ManualPushOptedOut\",\"DailyDigestOptedOut\",\"Version\",\"ChangedAt\") VALUES ({0},0,1,1,0)", b.User.Id);
        await e.ActivationOn();
        var sent = await e.Send("オプトアウト検査");
        Check(sent.Status == ManualNotificationStatus.Ok && sent.RecipientCount == 3, "オプトアウトしていても受信箱の宛先には含む（宛先3人）");
        var preps = await e.Db(d => d.Set<ManualNotificationPushPreparation>().AsNoTracking().ToListAsync());
        var recipient = await e.Db(d => d.Set<ManualNotificationRecipient>().AsNoTracking().ToListAsync());
        string Outcome(string userId) => preps.Single(p => p.RecipientId == recipient.Single(r => r.UserId == userId).Id).Outcome;
        Check(Outcome(a.User.Id) == "OptedOut" && Outcome(b.User.Id) == "Prepared" && Outcome(c.User.Id) == "Prepared", "任意通知Pushをオプトアウトした人は OptedOut（端末0）、日次ダイジェストだけの人・行なしの人は Prepared");
        var rows = await e.Deliveries();
        Check(rows.Count == 2 && rows.All(r => r.DeviceId != a.DeviceId), "オプトアウトした人の端末へ Delivery を作らない");
        var worker = e.NewWorker();
        await worker.RunOnceAsync(CancellationToken.None);
        Check(e.Sender.Count == 2 && !e.Sender.Calls.Any(x => x.Endpoint == a.Endpoint), "送信はオプトアウトしていない人の端末だけ");
        Check(await e.Db(d => d.Set<ManualNotificationRecipient>().AnyAsync(r => r.UserId == a.User.Id)), "オプトアウトした人の受信箱の宛先行は残る");
    }

    // ---- 通知ごとのPush指定（Off／On／Forced）と強制送信の優先表：全体スイッチ → Off → 期限 → 利用者 → オプトアウト（強制を除く）→ 端末 → 送信器 ----
    static async Task ManualPushModeAsync()
    {
        const string Reason = "合成の強制理由";
        // Off：受付自体を作らず、受信箱へは届く。何も送らない。
        {
            await using var e = await Env.StartAsync(); var a = await e.SeedAttendee("a"); await e.ActivationOn();
            var r = await e.Send("オフ", pushMode: "Off");
            Check(r.Status == ManualNotificationStatus.Ok && r.RecipientCount == 1 && r.Sent!.PushMode == "off" && !r.Sent.PushAdmitted && await Count<ManualNotificationPushAdmission>(e) == 0 && await Count<ManualNotificationPushDelivery>(e) == 0 && await e.Db(d => d.Messages.CountAsync()) == 1, "Off：Admission・Delivery を作らず、受信箱へは届く");
            Check(await e.NewWorker().RunOnceAsync(CancellationToken.None) == 0 && e.Sender.Count == 0, "Off：何も送らない");
        }
        // 受付後に Off へ変わっていても（保存値が Off）送らない（送信直前の再確認）。
        {
            await using var e = await Env.StartAsync(); await e.SeedAttendee("a"); await e.ActivationOn(); await e.Send("オンで受付");
            await e.Sql("UPDATE \"ManualNotificationOperations\" SET \"PushMode\"='Off'");
            await e.NewWorker().RunOnceAsync(CancellationToken.None);
            var r = await e.OnlyDelivery();
            Check(r.State == "Suppressed" && r.Reason == "ModeOff" && e.Sender.Count == 0, "送信直前に Push指定が Off なら Suppressed（ModeOff）");
        }
        // 強制：オプトアウトしていても端末があれば送る。強制の理由は操作行に保存され、監査へは入らない。
        {
            await using var e = await Env.StartAsync(); var a = await e.SeedAttendee("a"); var b = await e.SeedAttendee("b"); await e.OptOut(a.User); await e.ActivationOn();
            var r = await e.Send("強制", pushMode: "Forced", forceReason: Reason);
            Check(r.Status == ManualNotificationStatus.Ok && r.Sent!.PushMode == "force" && r.Sent.PushAdmitted && await e.Db(d => d.Set<ManualNotificationOperation>().SingleAsync(o => o.Id == r.Sent.Id)) is { PushMode: "Forced", ForceReason: Reason }, "強制：保存（Forced・理由）・Push受付あり");
            Check((await e.Deliveries()).Count == 2 && await e.Db(d => d.Set<ManualNotificationPushPreparation>().CountAsync(p => p.Outcome == "Prepared")) == 2, "強制：オプトアウトした人にも端末の Delivery を作る（Prepared）");
            await e.NewWorker().RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == 2 && e.Sender.Calls.Any(x => x.Endpoint == a.Endpoint) && (await e.Deliveries()).All(d => d.State == "Accepted"), "強制：オプトアウトした人の端末へも送る");
            Check(!(await e.Db(d => d.Audits.AsNoTracking().ToListAsync())).Any(x => (x.Id + x.ActorId + x.Action + x.EntityId).Contains(Reason)), "監査へ強制の理由を書かない");
        }
        // 受付後にオプトアウトした人へも、強制なら（強制した人の権限が続く限り）送る。強制でなければ送らない。
        {
            await using var e = await Env.StartAsync(); var a = await e.SeedAttendee("a"); await e.ActivationOn();
            await e.Send("強制", pushMode: "Forced", forceReason: Reason); await e.OptOut(a.User);
            await e.NewWorker().RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == 1 && (await e.OnlyDelivery()).State == "Accepted", "強制：受付後のオプトアウトも無視して送る");
        }
        // 強制した人が送信時点で権限を失っていれば、本人のオプトアウトを尊重する（担当を外された・全体管理者を外された・停止された・メール未確認）。
        foreach (var how in new[] { "担当を外された", "停止された", "メール未確認になった" })
        {
            await using var e = await Env.StartAsync(); var a = await e.SeedAttendee("a"); var mgr = await e.SeedEventAdmin("mgr"); await e.OptOut(a.User); await e.ActivationOn();
            var r = await e.Send("強制", pushMode: "Forced", forceReason: Reason, actor: mgr);
            Check(r.Status == ManualNotificationStatus.Ok && (await e.Deliveries()).Count == 1, $"（前提）{how}：担当管理者の強制は受け付けられる");
            if (how == "担当を外された") await e.Sql("DELETE FROM \"EventAdmins\" WHERE \"UserId\"={0}", mgr.Id);
            else if (how == "停止された") await e.Sql("UPDATE \"AspNetUsers\" SET \"Enabled\"=0 WHERE \"Id\"={0}", mgr.Id);
            else await e.Sql("UPDATE \"AspNetUsers\" SET \"EmailConfirmed\"=0 WHERE \"Id\"={0}", mgr.Id);
            await e.NewWorker().RunOnceAsync(CancellationToken.None);
            var d1 = await e.OnlyDelivery();
            Check(e.Sender.Count == 0 && d1.State == "Suppressed" && d1.Reason == "OptedOut", $"強制した人が{how}と、オプトアウトを尊重して送らない（Suppressed／OptedOut）");
        }
        {
            await using var e = await Env.StartAsync(); var a = await e.SeedAttendee("a"); var admin2 = await e.SeedUser("admin2", admin: true); await e.OptOut(a.User); await e.ActivationOn();
            await e.Send("強制", pushMode: "Forced", forceReason: Reason, actor: admin2);
            await e.Sql("UPDATE \"AspNetUsers\" SET \"IsAdmin\"=0 WHERE \"Id\"={0}", admin2.Id);
            await e.NewWorker().RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == 0 && (await e.OnlyDelivery()) is { State: "Suppressed", Reason: "OptedOut" }, "強制した全体管理者が降格すると、オプトアウトを尊重して送らない");
        }
        // 権限が続いていれば（別の担当管理者の変更などがあっても）送る。
        {
            await using var e = await Env.StartAsync(); var a = await e.SeedAttendee("a"); var mgr = await e.SeedEventAdmin("mgr"); await e.OptOut(a.User); await e.ActivationOn();
            await e.Send("強制", pushMode: "Forced", forceReason: Reason, actor: mgr);
            await e.NewWorker().RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == 1 && (await e.OnlyDelivery()).State == "Accepted", "強制した担当管理者の権限が続いていれば送る");
        }
        // 優先表：全体スイッチ（Epoch）が強制より先。
        {
            await using var e = await Env.StartAsync(); await e.SeedAttendee("a"); await e.ActivationOn(); await e.Send("強制", pushMode: "Forced", forceReason: Reason);
            await e.Activation(false, 2);
            await e.NewWorker().RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == 0 && (await e.OnlyDelivery()) is { State: "Suppressed", Reason: "Deactivated" }, "全体スイッチOFFは強制より優先（Suppressed／Deactivated）");
        }
        // 期限が強制より先。
        {
            await using var e = await Env.StartAsync(); var a = await e.SeedAttendee("a"); await e.OptOut(a.User); await e.ActivationOn(); await e.Send("強制", pushMode: "Forced", forceReason: Reason);
            e.Clock.Advance(TimeSpan.FromSeconds(601));
            await e.NewWorker().RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == 0 && (await e.OnlyDelivery()).State == "Expired", "期限切れは強制より優先（遅れて送らない）");
        }
        // 利用者の有効性が強制より先（停止中・メール未確認の受信者へは強制でも送らない）。
        foreach (var how in new[] { "停止", "メール未確認" })
        {
            await using var e = await Env.StartAsync(); var a = await e.SeedAttendee("a"); await e.OptOut(a.User); await e.ActivationOn(); await e.Send("強制", pushMode: "Forced", forceReason: Reason);
            await e.Sql(how == "停止" ? "UPDATE \"AspNetUsers\" SET \"Enabled\"=0 WHERE \"Id\"={0}" : "UPDATE \"AspNetUsers\" SET \"EmailConfirmed\"=0 WHERE \"Id\"={0}", a.User.Id);
            await e.NewWorker().RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == 0 && (await e.OnlyDelivery()) is { State: "Suppressed", Reason: "User" }, $"受信者が{how}なら強制でも送らない（Suppressed／User）");
        }
        // 端末：端末なし（Preparation＝NoDevice・Delivery なし）、受付後に端末が消えた（NoDevice）。強制でも送れない。
        {
            await using var e = await Env.StartAsync(); var a = await e.SeedAttendee("a", device: false); await e.OptOut(a.User); await e.ActivationOn();
            var r = await e.Send("強制", pushMode: "Forced", forceReason: Reason);
            Check(r.Status == ManualNotificationStatus.Ok && r.Sent!.PushAdmitted && await Count<ManualNotificationPushDelivery>(e) == 0 && await e.Db(d => d.Set<ManualNotificationPushPreparation>().SingleAsync()) is { Outcome: "NoDevice", DeviceCount: 0 }, "強制でも端末がなければ Delivery を作らない（NoDevice＝正常な結果。受付は成功扱いにしない）");
            Check(await e.NewWorker().RunOnceAsync(CancellationToken.None) == 0 && e.Sender.Count == 0, "端末がない利用者へは何も送られない");
        }
        {
            await using var e = await Env.StartAsync(); var a = await e.SeedAttendee("a"); await e.OptOut(a.User); await e.ActivationOn(); await e.Send("強制", pushMode: "Forced", forceReason: Reason);
            await e.Sql("DELETE FROM \"PushDevices\" WHERE \"Id\"={0}", a.DeviceId);
            await e.NewWorker().RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == 0 && (await e.OnlyDelivery()) is { State: "Suppressed", Reason: "NoDevice" }, "受付後に端末が消えたら強制でも送らない（Suppressed／NoDevice）");
        }
        // 端末の通知許可（購読の失効＝Gone）：強制でも送れず、Failed として記録する（成功扱いにしない）。VAPID未設定は NotConfigured のまま待ち、受理にしない。
        {
            await using var e = await Env.StartAsync(); var a = await e.SeedAttendee("a"); await e.OptOut(a.User); await e.ActivationOn(); await e.Send("強制", pushMode: "Forced", forceReason: Reason);
            e.Sender.Behavior = _ => PushSendOutcome.Gone;
            await e.NewWorker().RunOnceAsync(CancellationToken.None);
            Check((await e.OnlyDelivery()) is { State: "Failed", Reason: "Gone", ProviderAcceptedAt: null }, "端末の購読が失効（通知許可なし等）なら、強制でも送れず Failed（Gone）として記録する");
        }
        {
            await using var e = await Env.StartAsync(); var a = await e.SeedAttendee("a"); await e.OptOut(a.User); await e.ActivationOn(); await e.Send("強制", pushMode: "Forced", forceReason: Reason);
            e.Sender.Behavior = _ => PushSendOutcome.NotConfigured;
            await e.NewWorker().RunOnceAsync(CancellationToken.None);
            Check((await e.OnlyDelivery()) is { State: "Pending", Reason: "NotConfigured", ProviderAcceptedAt: null, Attempts: 0 }, "送信器（VAPID）が未設定なら、強制でも受理にせず NotConfigured のまま待つ");
        }
        // 強制の再送（冪等）は Admission・Delivery を増やさない。
        {
            await using var e = await Env.StartAsync(); await e.SeedAttendee("a"); await e.ActivationOn();
            var id = Guid.NewGuid().ToString("D");
            var first = await e.Send("強制", id, "Forced", Reason); var again = await e.Send("強制", id, "Forced", Reason); var other = await e.Send("強制", id, "Forced", "別の理由"); var asOn = await e.Send("強制", id);
            Check(first.Sent!.Id == again.Sent!.Id && again.Sent.PushMode == "force" && again.Sent.PushAdmitted && other.Status == ManualNotificationStatus.Conflict && asOn.Status == ManualNotificationStatus.Conflict && await Count<ManualNotificationPushAdmission>(e) == 1 && await Count<ManualNotificationPushDelivery>(e) == 1, "強制の再送は保存済みの結果（理由違い・指定違いは Conflict）で、Admission・Delivery を増やさない");
        }
    }

    // ---- ON前に送られた通知は遡及して送らない ----
    static async Task RetroactiveAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedAttendee("a");
        await e.Send("ON前");
        await e.ActivationOn();
        var worker = e.NewWorker();
        Check(await worker.RunOnceAsync(CancellationToken.None) == 0 && e.Sender.Count == 0, "ON前に送られた通知は、ONにしても送らない（Admission が無い）");
        e.Clock.Advance(TimeSpan.FromHours(1));
        await worker.RunOnceAsync(CancellationToken.None);
        Check(e.Sender.Count == 0 && await Count<ManualNotificationPushDelivery>(e) == 0, "時間が経っても送らず Delivery も作らない");
        await e.Send("ON後");
        Check(await worker.RunOnceAsync(CancellationToken.None) == 1 && e.Sender.Count == 1 && e.Sender.Calls.Single().Endpoint == a.Endpoint, "ON後の通知だけ送る");
    }

    // ---- アプリ内の全体スイッチ（ManualPushActivationService）：OFFで未送信は止まり、再ONでも止めた分は送られない ----
    static async Task SwitchApiAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedAttendee("a"); var b = await e.SeedAttendee("b");
        var on = await e.SetSwitch(true, 0);
        Check(on.Status == EventAdminStatus.Ok && on.View is { Enabled: true, Epoch: 1 }, "（前提）APIのサービスで ON（epoch 1）");
        await e.Send("止める分");
        var worker = e.NewWorker();
        Check(await Count<ManualNotificationPushAdmission>(e) == 1 && await Count<ManualNotificationPushDelivery>(e) == 2, "（前提）ON中の受付で Admission 1・Delivery 2");
        var off = await e.SetSwitch(false, 1);
        Check(off.Status == EventAdminStatus.Ok && off.View is { Enabled: false, Epoch: 2 }, "APIのサービスで OFF（epoch 2）");
        await worker.RunOnceAsync(CancellationToken.None);
        var stopped = await e.Deliveries();
        Check(e.Sender.Count == 0 && stopped.Count == 2 && stopped.All(d => d.State == "Suppressed" && d.Reason == "Deactivated" && d.Claim is null), "OFFにすると未送信の Admission は Suppressed（Deactivated）になり送られない");
        var on3 = await e.SetSwitch(true, 2);
        Check(on3.Status == EventAdminStatus.Ok && on3.View is { Enabled: true, Epoch: 3 }, "再ONは新しい epoch 3");
        e.Clock.Advance(TimeSpan.FromSeconds(30));
        await worker.RunOnceAsync(CancellationToken.None);
        var still = await e.Deliveries();
        Check(e.Sender.Count == 0 && still.All(d => d.State == "Suppressed" && d.Reason == "Deactivated"), "再ONにしても、止めた分（古い epoch の Admission）は送られない");
        await e.Send("再ON後");
        await worker.RunOnceAsync(CancellationToken.None);
        var endpoints = e.Sender.Calls.Select(c => c.Endpoint).Order(StringComparer.Ordinal).ToArray();
        Check(endpoints.Length == 2 && endpoints.SequenceEqual(new[] { a.Endpoint, b.Endpoint }.Order(StringComparer.Ordinal)), "再ON後に受け付けた通知だけが（新しい epoch で）送られる");
    }

    // ---- 受付Txのロールバックなら何も作られない ----
    static async Task RollbackAsync()
    {
        await using var e = await Env.StartAsync();
        await e.SeedAttendee("a"); await e.ActivationOn();
        await e.Sql("CREATE TRIGGER fail_delivery BEFORE INSERT ON \"ManualNotificationPushDeliveries\" BEGIN SELECT RAISE(ABORT, 'x'); END");
        var r = await e.Send("失敗する");
        Check(r.Status == ManualNotificationStatus.Failed, "Delivery の挿入失敗は送信全体の失敗");
        Check(await Count<ManualNotificationOperation>(e) == 0 && await Count<ManualNotificationRecipient>(e) == 0 && await Count<ManualNotificationPushAdmission>(e) == 0 && await Count<ManualNotificationPushPreparation>(e) == 0 &&
              await e.Db(d => d.Messages.CountAsync()) == 0 && await e.Db(d => d.Audits.CountAsync(a => a.Action == ManualNotificationService.SentAction)) == 0, "ロールバックで操作・宛先・受信箱・監査・Admission・Preparation が1つも残らない");
        Check(e.Sender.Count == 0 && await e.NewWorker().RunOnceAsync(CancellationToken.None) == 0, "何も送られない");
    }

    static async Task<(Env Env, (U User, string DeviceId, string Endpoint) A, NotificationWorker Worker)> One()
    {
        var e = await Env.StartAsync(); var a = await e.SeedAttendee("a"); await e.ActivationOn(); await e.Send();
        return (e, a, e.NewWorker());
    }

    // ---- 遷移：Accepted／NotConfigured／Transient／Permanent／Gone／送信器の例外 ----
    static async Task TransitionsAsync()
    {
        {
            var (e, a, w) = await One(); await using var _ = e;
            await w.RunOnceAsync(CancellationToken.None);
            var r = await e.OnlyDelivery();
            Check(r.State == "Accepted" && r.ProviderAcceptedAt == e.Clock.Unix && r.Attempts == 1 && r.Claim is null && r.LeaseUntil is null && e.Sender.Count == 1, "Accepted：受理時刻を記録・claim解除・1回だけ送る");
            var call = e.Sender.Calls.Single();
            Check(call.Endpoint == a.Endpoint && call.Ttl is > 0 and <= 600 && call.Urgency == "normal", "送信先・TTL（残り期限以下）・Urgency");
            e.Clock.Advance(TimeSpan.FromMinutes(5)); await w.RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == 1 && (await e.OnlyDelivery()).State == "Accepted", "Accepted は再送しない");
        }
        {
            var (e, _, w) = await One(); await using var _ = e;
            e.Sender.Behavior = _ => PushSendOutcome.NotConfigured;
            await w.RunOnceAsync(CancellationToken.None);
            var r = await e.OnlyDelivery();
            Check(r.State == "Pending" && r.Attempts == 0 && r.DueAt == e.Clock.Unix + 60 && r.Reason == "NotConfigured" && r.Claim is null && r.ProviderAcceptedAt is null, "NotConfigured：成功にしない・試行を消費しない・1分後へ");
            await w.RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == 1, "期日前は送らない");
            e.Clock.Advance(TimeSpan.FromSeconds(601)); await w.RunOnceAsync(CancellationToken.None);
            var expired = await e.OnlyDelivery();
            Check(expired.State == "Expired" && e.Sender.Count == 1, "設定が無いまま期限が来たら Expired（遅れて送らない）");
        }
        {
            var (e, _, w) = await One(); await using var _ = e;
            e.Sender.Behavior = _ => PushSendOutcome.Permanent;
            await w.RunOnceAsync(CancellationToken.None);
            var r = await e.OnlyDelivery();
            e.Clock.Advance(TimeSpan.FromSeconds(300)); await w.RunOnceAsync(CancellationToken.None);
            Check(r.State == "Failed" && r.Reason == "Permanent" && r.Attempts == 1 && e.Sender.Count == 1, "Permanent：Failed・再試行しない");
        }
        {
            var (e, a, w) = await One(); await using var _ = e;
            var other = await e.SeedAttendee("other");
            await e.Send("2通目"); // otherへもDeliveryがある
            e.Sender.Behavior = ep => ep == a.Endpoint ? PushSendOutcome.Gone : PushSendOutcome.Accepted;
            await w.RunOnceAsync(CancellationToken.None);
            var gone = (await e.Deliveries()).Where(r => r.DeviceId == a.DeviceId).ToList();
            Check(gone.All(r => r.State is "Failed" or "Suppressed") && gone.Any(r => r.State == "Failed" && r.Reason == "Gone"), "Gone：Failed（Gone）。同じ端末の他の配信は端末なしで送らない");
            Check(await e.Db(d => d.PushDevices.AnyAsync(x => x.Id == a.DeviceId)) == false && await e.Db(d => d.PushDevices.AnyAsync(x => x.Id == other.DeviceId)), "Gone：その端末行だけ削除し、他の利用者の端末は残す");
            var audit = await e.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == NotificationWorker.AuditGone).ToListAsync());
            Check(audit.Count == 1 && audit[0].EntityId == a.DeviceId && audit[0].ActorId == a.User.Id && !audit[0].Id.Contains("fcm") && !audit[0].EntityId.Contains("fcm"), "Gone：監査は端末Idだけ（endpoint・鍵なし）");
        }
        {
            var (e, _, w) = await One(); await using var _ = e;
            e.Sender.Behavior = _ => throw new InvalidOperationException("想定外");
            await w.RunOnceAsync(CancellationToken.None);
            var r = await e.OnlyDelivery();
            Check(r.State == "Pending" && r.Attempts == 1 && r.Reason == "Transient", "送信器の想定外の例外は再試行できる失敗（例外内容は記録しない）");
        }
        {
            var (e, _, w) = await One(); await using var _ = e;
            using var cts = new CancellationTokenSource();
            e.Sender.Hook = _ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); };
            try { await w.RunOnceAsync(cts.Token); } catch (OperationCanceledException) { }
            var r = await e.OnlyDelivery();
            Check(r.State == "Claimed" && r.Claim is not null, "停止（キャンセル）では確定せず claim が残り、lease切れで回復する");
        }
    }

    // ---- リトライ上限とバックオフ（1・5・15・60分。決定的な時計）。受付の期限は600秒なので、鎖の検査では Delivery の期限だけを延ばす ----
    static async Task BackoffChainAsync()
    {
        var (e, _, w) = await One(); await using var _ = e;
        await e.Sql("UPDATE \"ManualNotificationPushDeliveries\" SET \"ExpiresAt\"={0}", e.Clock.Unix + 86400);
        e.Sender.Behavior = _ => PushSendOutcome.Transient;
        long[] expected = [60, 300, 900, 3600];
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            await w.RunOnceAsync(CancellationToken.None);
            var r = await e.OnlyDelivery();
            Check(r.State == "Pending" && r.Attempts == attempt && r.DueAt == e.Clock.Unix + expected[attempt - 1] && e.Sender.Count == attempt, $"Transient {attempt}回目：{expected[attempt - 1]}秒後へ");
            e.Clock.Advance(TimeSpan.FromSeconds(expected[attempt - 1] - 1)); await w.RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == attempt, $"期日の1秒前は送らない（{attempt}）");
            e.Clock.Advance(TimeSpan.FromSeconds(1));
        }
        await w.RunOnceAsync(CancellationToken.None);
        var last = await e.OnlyDelivery();
        Check(last.State == "Failed" && last.Reason == "RetryLimit" && last.Attempts == 5 && e.Sender.Count == 5, "5回目の失敗で Failed（RetryLimit）。上限は5回");
        e.Clock.Advance(TimeSpan.FromDays(1)); await w.RunOnceAsync(CancellationToken.None);
        Check(e.Sender.Count == 5, "Failed は再送しない");

        // 受付の期限（600秒）に収まらない再試行は行わず Expired。
        var (e2, _, w2) = await One(); await using var _2 = e2;
        e2.Sender.Behavior = _ => PushSendOutcome.Transient;
        await w2.RunOnceAsync(CancellationToken.None); e2.Clock.Advance(TimeSpan.FromSeconds(60)); await w2.RunOnceAsync(CancellationToken.None); // 2回目 → 300秒後（t=360）
        e2.Clock.Advance(TimeSpan.FromSeconds(300)); await w2.RunOnceAsync(CancellationToken.None); // 3回目 → 900秒後は期限（600）を超える
        var expired = await e2.OnlyDelivery();
        Check(expired.State == "Expired" && expired.Reason == "RetryWindow" && e2.Sender.Count == 3, "再試行が期限を超えるなら Expired");
    }

    // ---- lease回復 ----
    static async Task LeaseAsync()
    {
        var (e, _, w) = await One(); await using var _ = e;
        var row = await e.OnlyDelivery();
        var now = e.Clock.Unix;
        await e.Sql("UPDATE \"ManualNotificationPushDeliveries\" SET \"State\"='Claimed', \"Claim\"='crashed', \"LeaseUntil\"={0}, \"Attempts\"=1", now + 120);
        await w.RunOnceAsync(CancellationToken.None);
        Check(e.Sender.Count == 0 && (await e.OnlyDelivery()).State == "Claimed", "lease内の Claimed には手を出さない（二重送信しない）");
        e.Clock.Advance(TimeSpan.FromSeconds(121));
        await w.RunOnceAsync(CancellationToken.None);
        var r = await e.OnlyDelivery();
        Check(e.Sender.Count == 1 && r.State == "Accepted" && r.Attempts == 2, "lease切れの Claimed は Pending へ戻り、再送される（結果不明の再送を許容。試行は積算）");

        var (e2, _, w2) = await One(); await using var _2 = e2;
        await e2.Sql("UPDATE \"ManualNotificationPushDeliveries\" SET \"State\"='Claimed', \"Claim\"='crashed', \"LeaseUntil\"={0}, \"Attempts\"=5", e2.Clock.Unix + 10);
        e2.Clock.Advance(TimeSpan.FromSeconds(11)); await w2.RunOnceAsync(CancellationToken.None);
        var limit = await e2.OnlyDelivery();
        Check(limit.State == "Failed" && limit.Reason == "RetryLimit" && e2.Sender.Count == 0, "lease切れでも試行が上限なら Failed（送らない）");

        var (e3, _, w3) = await One(); await using var _3 = e3;
        await e3.Sql("UPDATE \"ManualNotificationPushDeliveries\" SET \"State\"='Claimed', \"Claim\"='crashed', \"LeaseUntil\"={0}, \"Attempts\"=1", e3.Clock.Unix + 100);
        e3.Clock.Advance(TimeSpan.FromSeconds(601)); await w3.RunOnceAsync(CancellationToken.None);
        Check((await e3.OnlyDelivery()).State == "Expired" && e3.Sender.Count == 0, "lease切れかつ期限切れは Expired（遅れて送らない）");

        // claim が一致しない確定は何もしない（lease切れで他のワーカーへ移った後に遅れて戻った場合）。
        var (e4, _, w4) = await One(); await using var _4 = e4;
        e4.Sender.Hook = _ => e4.Sql("UPDATE \"ManualNotificationPushDeliveries\" SET \"Claim\"='other-worker'");
        await w4.RunOnceAsync(CancellationToken.None);
        var taken = await e4.OnlyDelivery();
        Check(taken.State == "Claimed" && taken.Claim == "other-worker" && taken.ProviderAcceptedAt is null, "claim が一致しない確定は行を変えない");
    }

    // ---- 送信直前の再確認：満たさなければ送らず Suppressed／Expired ----
    static async Task RechecksAsync()
    {
        async Task Case(string label, string state, string reason, Func<Env, (U User, string DeviceId, string Endpoint), Task> mutate)
        {
            var (e, a, w) = await One(); await using var _ = e;
            await mutate(e, a);
            await w.RunOnceAsync(CancellationToken.None);
            var r = (await e.Deliveries()).Single();
            Check(e.Sender.Count == 0 && r.State == state && r.Reason == reason && r.Claim is null, $"再確認で送らない：{label}（{state}／{reason}）");
        }
        {
            var (e, _, w) = await One(); await using var _ = e;
            await w.RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == 1, "対照：何も変えなければ送る");
        }
        await Case("利用者の停止", "Suppressed", "User", (e, a) => e.Sql("UPDATE \"AspNetUsers\" SET \"Enabled\"=0 WHERE \"Id\"={0}", a.User.Id));
        await Case("メール未確認", "Suppressed", "User", (e, a) => e.Sql("UPDATE \"AspNetUsers\" SET \"EmailConfirmed\"=0 WHERE \"Id\"={0}", a.User.Id));
        await Case("SecurityStampの不一致", "Suppressed", "Stamp", (e, a) => e.Sql("UPDATE \"AspNetUsers\" SET \"SecurityStamp\"='changed' WHERE \"Id\"={0}", a.User.Id));
        await Case("セッション失効", "Suppressed", "Session", (e, a) => e.Sql("INSERT INTO \"RevokedAuthSessions\" (\"TokenHash\",\"UserId\",\"RevokedAt\") SELECT \"SessionHash\", \"UserId\", '2026-01-01T00:00:00Z' FROM \"PushDevices\" WHERE \"Id\"={0}", a.DeviceId));
        await Case("イベントが見えなくなった（開始が未来＝Hidden）", "Suppressed", "NotVisible", (e, _) => e.Sql("UPDATE \"SessionEvents\" SET \"ScheduledDate\"='2030-01-01T00:00:00Z'"));
        await Case("端末の削除", "Suppressed", "NoDevice", (e, a) => e.Sql("DELETE FROM \"PushDevices\" WHERE \"Id\"={0}", a.DeviceId));
        await Case("端末のendpointの差し替え", "Suppressed", "DeviceChanged", (e, a) => e.Sql("UPDATE \"PushDevices\" SET \"Endpoint\"='https://fcm.googleapis.com/fcm/send/rebound' WHERE \"Id\"={0}", a.DeviceId));
        await Case("端末の持ち主の変更", "Suppressed", "DeviceChanged", async (e, a) => { var o = await e.SeedUser("o"); await e.Sql("UPDATE \"PushDevices\" SET \"UserId\"={0} WHERE \"Id\"={1}", o.Id, a.DeviceId); });
        await Case("任意通知Pushのオプトアウト（受付後）", "Suppressed", "OptedOut", (e, a) => e.Sql("INSERT INTO \"UserNotificationPreferences\" (\"UserId\",\"ManualPushOptedOut\",\"DailyDigestOptedOut\",\"Version\",\"ChangedAt\") VALUES ({0},1,0,1,0)", a.User.Id));
        {   // 日次ダイジェストだけのオプトアウトは任意通知Pushを止めない（別の項目）
            var (e, a, w) = await One(); await using var _ = e;
            await e.Sql("INSERT INTO \"UserNotificationPreferences\" (\"UserId\",\"ManualPushOptedOut\",\"DailyDigestOptedOut\",\"Version\",\"ChangedAt\") VALUES ({0},0,1,1,0)", a.User.Id);
            await w.RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == 1, "日次ダイジェストだけのオプトアウトでも任意通知Pushは送る");
        }
        await Case("Activation をOFF", "Suppressed", "Deactivated", (e, _) => e.Activation(false, 2));
        await Case("OFFにしてから再びON（Epochが変わる）", "Suppressed", "Deactivated", async (e, _) => { await e.Activation(false, 2); await e.Activation(true, 3); });
        await Case("期限切れ", "Expired", "Expired", (e, _) => { e.Clock.Advance(TimeSpan.FromSeconds(600)); return Task.CompletedTask; });
        await Case("Admissionの欠落（受付Txを経ない行）", "Suppressed", "Deactivated", (e, _) => e.Sql("DELETE FROM \"ManualNotificationPushAdmissions\""));
        // 管理者はHiddenでも見える（IsVisible と同じ規則）：宛先が管理者でもイベントが未来なら送れる。
        {
            var (e, a, w) = await One(); await using var _ = e;
            await e.Sql("UPDATE \"SessionEvents\" SET \"ScheduledDate\"='2030-01-01T00:00:00Z'"); await e.Sql("UPDATE \"AspNetUsers\" SET \"IsAdmin\"=1 WHERE \"Id\"={0}", a.User.Id);
            await w.RunOnceAsync(CancellationToken.None);
            Check(e.Sender.Count == 1, "Hiddenでも管理者の宛先には送る（NotificationReader.IsVisible と同じ）");
        }
    }

    // ---- 並列の二重claim防止（5反復） ----
    static async Task ConcurrencyAsync()
    {
        await using var e = await Env.StartAsync();
        const int people = 30;
        var endpoints = new List<string>();
        for (var i = 0; i < people; i++) endpoints.Add((await e.SeedAttendee("p" + i)).Endpoint);
        await e.ActivationOn();
        var workers = new[] { e.NewWorker(), e.NewWorker(), e.NewWorker() };
        for (var round = 1; round <= 5; round++)
        {
            await e.Send("並列 " + round);
            var before = e.Sender.Count;
            var counts = await Task.WhenAll(workers.Select(w => Task.Run(() => w.RunOnceAsync(CancellationToken.None))));
            Check(counts.Sum() == people && e.Sender.Count - before == people, $"並列{round}：3つのワーカーで合計 {people} 件を1回ずつだけ claim・送信する");
        }
        var perEndpoint = e.Sender.Calls.GroupBy(c => c.Endpoint).ToDictionary(g => g.Key, g => g.Count());
        Check(perEndpoint.Count == people && perEndpoint.Values.All(n => n == 5), "どの端末にも通知ごとに1回（5通で5回）だけ");
        Check((await e.Deliveries()).All(r => r.State == "Accepted" && r.Attempts == 1 && r.Claim is null), "全て Accepted・試行1回");
        // 送信件数の上限：1周期の claim は50件まで。
        await using var big = await Env.StartAsync();
        for (var i = 0; i < 60; i++) await big.SeedAttendee("q" + i);
        await big.ActivationOn(); await big.Send("多数");
        var worker = big.NewWorker();
        Check(await worker.RunOnceAsync(CancellationToken.None) == 50 && big.Sender.Count == 50, "1周期の claim は50件まで");
        Check(await worker.RunOnceAsync(CancellationToken.None) == 10 && big.Sender.Count == 60, "残りは次の周期");
    }

    // ---- 監査・ログ・保存列に endpoint・鍵が出ない ----
    static async Task LeakAsync()
    {
        var (e, a, w) = await One(); await using var _ = e;
        var b = await e.SeedAttendee("b"); await e.Send("2通目");
        e.Sender.Behavior = ep => ep == b.Endpoint ? PushSendOutcome.Gone : PushSendOutcome.Transient;
        await w.RunOnceAsync(CancellationToken.None);
        var tokens = new[] { "fcm.googleapis.com", "synthetic-", "vapid", "BEGIN PRIVATE", a.Endpoint, b.Endpoint };
        var stored = await e.Db(async d =>
            string.Join("\n", (await d.Audits.AsNoTracking().Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId).ToListAsync())
                .Concat((await d.Set<ManualNotificationPushDelivery>().AsNoTracking().ToListAsync()).Select(x => string.Join("|", x.Id, x.RecipientId, x.DeviceId, x.BindingFingerprint, x.State, x.Reason, x.Claim)))
                .Concat((await d.Set<ManualNotificationPushPreparation>().AsNoTracking().ToListAsync()).Select(x => x.RecipientId + "|" + x.Outcome))
                .Concat((await d.Set<ManualNotificationPushAdmission>().AsNoTracking().ToListAsync()).Select(x => x.OperationId))));
        Check(tokens.All(t => !stored.Contains(t, StringComparison.OrdinalIgnoreCase)), "監査・Delivery・Preparation・Admission に endpoint・鍵・vapid が出ない");
        Check(tokens.All(t => !e.Logs.Text.Contains(t, StringComparison.OrdinalIgnoreCase)), "ログ（EFを含む全カテゴリ）に endpoint・鍵が出ない");
        Check(new PushTarget(a.Endpoint, 60).ToString() == "PushTarget(redacted)" && !new PushVapidSettings("/secret/file", "mailto:a@example.invalid", "key").ToString().Contains("secret"), "PushTarget・PushVapidSettings の ToString は値を出さない");
    }

    // ---- ワーカー本体：HostedService として起動・停止できる（周期30秒の待機中でも速やかに止まる） ----
    static async Task LifecycleAsync()
    {
        await using var e = await Env.StartAsync();
        var worker = e.NewWorker();
        await worker.StartAsync(CancellationToken.None);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await worker.StopAsync(CancellationToken.None);
        Check(sw.Elapsed < TimeSpan.FromSeconds(5) && NotificationWorker.Period == 30 && NotificationWorker.ClaimMax == 50 && NotificationWorker.SendConcurrency == 20 && NotificationWorker.MaxAttempts == 5, "起動・停止できる。周期30秒・claim50・送信20並列・試行5回");
        Check(NotificationWorker.BackoffSeconds.SequenceEqual([60, 300, 900, 3600]), "バックオフは1・5・15・60分");
    }

    // ---- 周期の失敗の記録：固定語の1行だけ。続いても大量に出さず、回復したら1行 ----
    static async Task FailureNoticeAsync()
    {
        await using var e = await Env.StartAsync();
        var w = e.NewWorker();
        var original = Console.Error; var capture = new StringWriter(); Console.SetError(capture);
        try
        {
            string[] Lines() => capture.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToArray();
            w.NoteCycle(failed: false);
            Check(Lines().Length == 0, "成功だけの間は何も出さない");
            w.NoteCycle(failed: true);
            Check(Lines().SequenceEqual([NotificationWorker.FailureNotice]), "失敗の初回はすぐ固定語の1行だけ出す");
            for (var i = 0; i < 50; i++) { e.Clock.Advance(TimeSpan.FromSeconds(10)); w.NoteCycle(failed: true); } // 約8分、同じ失敗が続く
            Check(Lines().Length == 1, "同じ失敗が続く間（10分未満）は追加で出さない");
            e.Clock.Advance(TimeSpan.FromSeconds(NotificationWorker.FailureNoticeIntervalSeconds)); w.NoteCycle(failed: true);
            Check(Lines().Length == 2 && Lines()[1] == NotificationWorker.FailureNotice + " repeated=51", "10分たつと、その間の回数つきで1行だけ出す（間引いた回数を残す）");
            for (var i = 0; i < 100; i++) { e.Clock.Advance(TimeSpan.FromSeconds(30)); w.NoteCycle(failed: true); }
            Check(Lines().Length <= 2 + 100 * 30 / NotificationWorker.FailureNoticeIntervalSeconds + 1, "長く失敗が続いても行数は10分に1行までで抑える");
            var before = Lines().Length;
            w.NoteCycle(failed: false); w.NoteCycle(failed: false);
            Check(Lines().Length == before + 1 && Lines()[^1] == NotificationWorker.RecoveredNotice, "回復したら1行だけ出し、成功が続いても出さない");
            w.NoteCycle(failed: true);
            Check(Lines()[^1] == NotificationWorker.FailureNotice, "回復後の次の失敗は、またすぐ出す");
            var all = capture.ToString();
            Check(all.All(c => c < 128) && !all.Contains("Exception") && !all.Contains("SQL") && !all.Contains("@"), "出力は固定語だけ（例外名・SQL・宛先・本文を含まない）");
        }
        finally { Console.SetError(original); }

        // 実際の失敗（DBが使えない周期）でも例外は呼び出し側へ出て、周期ごとにやり直せる。
        var (e2, _, w2) = await One(); await using var _2 = e2;
        await e2.Sql("ALTER TABLE \"ManualNotificationPushDeliveries\" RENAME TO \"Moved\"");
        var threw = false; try { await w2.RunOnceAsync(CancellationToken.None); } catch { threw = true; }
        await e2.Sql("ALTER TABLE \"Moved\" RENAME TO \"ManualNotificationPushDeliveries\"");
        await w2.RunOnceAsync(CancellationToken.None);
        Check(threw && e2.Sender.Count == 1 && (await e2.OnlyDelivery()).State == "Accepted", "表が一時的に使えない周期は失敗し、直った次の周期で続きから送る（欠落しない）");
    }
}
