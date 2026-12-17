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
/// 本人の開始通知（PartStart）のPush配信（WP25 PR⑨）の検査。FakeClock・偽の送信器・一時SQLiteだけ（実Push・実endpointへは送らない）。
/// 設定は製品の <see cref="StartNotificationService"/>（本人のセッション）で保存し、実開始は進行の記録（<c>ProgressMarks</c> の Start）を直接作る。配信は <see cref="NotificationWorker.RunOnceAsync"/> の周期で作られ・送られる。
/// 時刻の基準：時計の初期値は 2026-10-26T00:00:00Z。検査用イベントの開始は同日10:00（曲は <c>{id}:t1</c>〜）。
/// </summary>
static class StartDeliveryChecks
{
    public static async Task RunAsync()
    {
        await OffAsync();
        await OnAfterAsync();
        await RetroactiveAsync();
        await CancelAsync();
        await RecipientAsync();
        await RechecksAsync();
        await ExpiryAsync();
        await ConcurrencyAsync();
        await DeterministicAsync();
        await LeakAsync();
        await ScheduleReconcileKeepsStartAsync();
    }

    static async Task<(U User, string DeviceId, string Endpoint)> Member(Env e, string tag)
    {
        var u = await e.SeedUser(tag);
        var (id, endpoint) = await e.AddDevice(u);
        return (u, id, endpoint);
    }

    static async Task<StartPreferenceResult> Pref(Env e, U u, string eventId, string partId, bool on)
    {
        using var scope = e.Provider.CreateScope();
        return await new StartNotificationService(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), e.Clock)
            .SaveAsync(new AccountPasskeySession(u.Id, "pref-" + u.Id, u.Stamp), eventId, partId, on, CancellationToken.None);
    }

    static async Task On(Env e, U u, string eventId, string partId) => Check((await Pref(e, u, eventId, partId, true)).Status == StartPreferenceStatus.Ok, "（準備）本人が開始通知をONにする");

    static async Task Hide(Env e, string eventId)
    {
        await e.Sql("UPDATE \"Phases\" SET \"IsActive\"=CASE WHEN \"Kind\"='Hidden' THEN 1 ELSE 0 END WHERE \"EventId\"={0}", eventId);
        await e.Sql("UPDATE \"SessionEvents\" SET \"ManualPhaseOverride\"=1 WHERE \"Id\"={0}", eventId);
    }

    static Task<List<EventPushDelivery>> Starts(Env e) => e.Db(d => d.Set<EventPushDelivery>().AsNoTracking().Where(x => x.Kind == "PartStart").OrderBy(x => x.Id).ToListAsync());

    // ---- 既定OFF：何も作らない ----
    static async Task OffAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evo", T("10:00:00"), null, 2);
        await Member(e, "a");
        At(e, "10:00:05"); await RecordStart(e, "evo", "evo:t1");
        Check(await Run(e) == 0 && (await Deliveries(e)).Count == 0 && e.Sender.Count == 0, "設定が無い（既定OFF）なら、実開始があっても配信を作らず送らない");
        var u = await e.SeedUser("b"); await e.AddDevice(u);
        Check((await Pref(e, u, "evo", "evo:t2", false)).Version == 0 && await e.Db(d => d.Set<PartStartPreference>().CountAsync()) == 0, "OFFの保存では行を作らない");
        At(e, "10:00:20"); await Run(e);
        Check((await Deliveries(e)).Count == 0 && e.Sender.Count == 0, "OFFのままなら何も作らない");
        Check(StartNotificationScheduler.WindowSeconds == 300 && StartNotificationScheduler.Kind == "PartStart", "開始通知の期限は5分");
    }

    // ---- ON後の実開始だけ送る。実開始前（予定のみ）は送らない ----
    static async Task OnAfterAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evs", T("10:00:00"), null, 3);
        var a = await Member(e, "a");
        At(e, "09:00:00"); await On(e, a.User, "evs", "evs:t1"); await On(e, a.User, "evs", "evs:t2");
        var pref = await e.Db(d => d.Set<PartStartPreference>().AsNoTracking().SingleAsync(p => p.PartId == "evs:t1"));
        Check(pref.Enabled && pref.Version == 1 && pref.ArmedAt == U(T("09:00:00")) && pref.ArmedProgressVersion is null, "ONにした時点（ArmedAt）が記録される（進行がまだ無いのでnull）");
        At(e, "09:59:59"); Check(await Run(e) == 0, "実開始の前（予定の前）は送らない");
        At(e, "10:03:00"); Check(await Run(e) == 0 && (await Deliveries(e)).Count == 0 && e.Sender.Count == 0, "予定の時刻を過ぎても、実開始の記録が無ければ送らない（起点は予定ではなく実開始）");

        At(e, "10:03:05"); await RecordStart(e, "evs", "evs:t1");
        Check(await Run(e) == 1, "ON後に実開始が記録されたら、本人の端末へ送る");
        var row = (await Starts(e)).Single();
        Check(row.Kind == "PartStart" && row.EntryId == "evs:t1".Insert(0, "start:") && row.EventId == "evs" && row.UserId == a.User.Id && row.DeviceId == a.DeviceId && row.Status == "Accepted" && row.AcceptedAt == e.Clock.Unix && row.Attempts == 1 &&
            row.RuleVersion == 1 && row.Due == U(T("10:03:05")) && row.Expires == row.Due + 300 && row.Claim is null && row.LeaseUntil is null && row.Error is null &&
            row.Id == NotificationScheduler.DeliveryId("evs", row.EntryId, a.User.Id, a.DeviceId) && row.SourceFingerprint == StartNotificationScheduler.Fingerprint("evs", "evs:t1", a.User.Id, U(T("10:03:05"))), "配信：Kind=PartStart・本人の端末・Due＝実開始・期限＝実開始＋5分・決定的なId・指紋");
        Check(e.Sender.Count == 1 && e.Sender.Calls.Single().Endpoint == a.Endpoint && e.Sender.Calls.Single().Ttl is > 0 and <= 300 && e.Sender.Calls.Single().Urgency == "normal", "送信先は本人の端末だけ・payloadなし・TTLは期限内");
        At(e, "10:03:35"); await Run(e); At(e, "10:05:00"); await Run(e);
        Check(e.Sender.Count == 1 && (await Starts(e)).Count == 1, "繰り返し照合しても再送・重複しない");
        Check((await Starts(e)).All(x => x.EntryId != "start:evs:t2") && !await e.Db(d => d.Set<NotificationReservation>().AnyAsync()) && await e.Db(d => d.Audits.CountAsync()) == 0, "ONにしたが実開始のない曲（2曲目）へは送らない。予約表・監査は使わない");
        At(e, "10:07:05"); await RecordStart(e, "evs", "evs:t2");
        Check(await Run(e) == 1 && (await Starts(e)).Count == 2 && e.Sender.Count == 2, "別のパートの実開始は、そのパートをONにした分だけ送る");
        Check((await Starts(e)).All(x => x.EntryId != "start:evs:t3"), "ONにしていないパート（3曲目）は対象外");
    }

    // ---- ONにする前の実開始は遡及しない ----
    static async Task RetroactiveAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evr", T("10:00:00"), null, 3);
        var a = await Member(e, "a"); var b = await Member(e, "b"); var c = await Member(e, "c");
        At(e, "10:00:00"); await RecordStart(e, "evr", "evr:t1"); // ONにする前に1曲目が始まっていた（進行の版1）
        At(e, "10:01:00");
        foreach (var u in new[] { a, b, c }) { await On(e, u.User, "evr", "evr:t1"); await On(e, u.User, "evr", "evr:t2"); }
        var armed = await e.Db(d => d.Set<PartStartPreference>().AsNoTracking().SingleAsync(p => p.UserId == a.User.Id && p.PartId == "evr:t1"));
        Check(armed.ArmedAt == U(T("10:01:00")) && armed.ArmedProgressVersion == 1, "ONにした時点の時刻と進行の版が記録される");
        // 片方の条件だけで止まることを確かめる（もう片方を外した設定にする）。
        await e.Sql("UPDATE \"PartStartPreferences\" SET \"ArmedProgressVersion\"=0 WHERE \"UserId\"={0} AND \"PartId\"='evr:t1'", b.User.Id); // 時刻だけが止める
        await e.Sql("UPDATE \"PartStartPreferences\" SET \"ArmedAt\"=0 WHERE \"UserId\"={0} AND \"PartId\"='evr:t1'", c.User.Id); // 進行の版だけが止める
        At(e, "10:01:30");
        Check(await Run(e) == 0 && (await Deliveries(e)).Count == 0 && e.Sender.Count == 0, "ON前の実開始は遡及して送らない（時刻・進行の版のどちらの条件でも止まる）");
        await e.Sql("UPDATE \"PartStartPreferences\" SET \"Enabled\"=0 WHERE \"PartId\"='evr:t1'"); // 以後は2曲目だけを見る
        At(e, "10:02:00"); await RecordStart(e, "evr", "evr:t2");
        Check(await Run(e) == 3, "ON後の実開始（2曲目）は送る");
        var rows = await Starts(e);
        Check(rows.Count == 3 && rows.All(x => x.EntryId == "start:evr:t2" && x.Status == "Accepted") && rows.Select(x => x.UserId).Order().SequenceEqual(new[] { a.User.Id, b.User.Id, c.User.Id }.Order()), "1曲目（ON前に開始済み）は送られず、2曲目だけ各自の端末へ");
        // OFF→再ON：再ONの時点より前の実開始は遡及しない。
        await using var f = await Env.StartAsync();
        await SeedEventAsync(f, "evt", T("10:00:00"), null, 2);
        var g = await Member(f, "g");
        At(f, "09:00:00"); await On(f, g.User, "evt", "evt:t1"); Check((await Pref(f, g.User, "evt", "evt:t1", false)).Version == 2, "OFFにする（版2）");
        At(f, "10:00:30"); await RecordStart(f, "evt", "evt:t1"); await Run(f);
        Check((await Deliveries(f)).Count == 0 && f.Sender.Count == 0, "OFFの間の実開始は送らない");
        At(f, "10:01:00"); await On(f, g.User, "evt", "evt:t1"); await Run(f);
        Check((await Deliveries(f)).Count == 0 && f.Sender.Count == 0, "再ONしても、OFFの間に起きた実開始は遡及しない");
    }

    // ---- OFF・パート削除・実開始の変更で、未送信の配信を取消す ----
    static async Task<(Env Env, (U User, string DeviceId, string Endpoint) A, int Calls)> PendingOne(string eventId = "evk", int songs = 3)
    {
        var e = await Env.StartAsync();
        await SeedEventAsync(e, eventId, T("10:00:00"), null, songs);
        var a = await Member(e, "a");
        At(e, "09:00:00"); await On(e, a.User, eventId, eventId + ":t1");
        At(e, "10:00:05"); e.Sender.Behavior = _ => PushSendOutcome.NotConfigured;
        await RecordStart(e, eventId, eventId + ":t1"); await Run(e);
        var row = (await Starts(e)).Single();
        Check(row.Status == "Pending" && row.Attempts == 0 && row.Error == "NotConfigured" && row.AcceptedAt is null, "（準備）送信設定が無く Pending（成功にしない）");
        e.Sender.Behavior = _ => PushSendOutcome.Accepted;
        return (e, a, e.Sender.Count);
    }

    static async Task ExpectCancelled(Env e, int calls, string error, string label)
    {
        At(e, "10:01:10"); await Run(e);
        var row = (await Starts(e)).Single();
        Check(row.Status == "Cancelled" && row.Error == error && row.AcceptedAt is null && row.Claim is null && e.Sender.Count == calls, label);
    }

    static async Task CancelAsync()
    {
        {
            var (e, a, calls) = await PendingOne(); await using var _ = e;
            At(e, "10:00:30"); Check((await Pref(e, a.User, "evk", "evk:t1", false)).Version == 2, "本人がOFFにする");
            await ExpectCancelled(e, calls, "Changed", "OFFにしたら未送信の配信は取消す（送らない）");
            At(e, "10:02:00"); await On(e, a.User, "evk", "evk:t1"); await Run(e); At(e, "10:03:00"); await Run(e);
            Check((await Starts(e)).Single().Status == "Cancelled" && e.Sender.Count == calls, "再ONしても取消した配信は復活しない（遡及しない）");
        }
        {
            var (e, _, calls) = await PendingOne(); await using var _ = e;
            await e.Sql("UPDATE \"TimeParts\" SET \"DeletedAt\"='2026-10-26T10:00:30Z' WHERE \"Id\"='evk:t1'");
            await e.Sql("UPDATE \"Songs\" SET \"DeletedAt\"='2026-10-26T10:00:30Z' WHERE \"Id\"='evk:s1'");
            await e.Sql("UPDATE \"SessionEvents\" SET \"RowVersion\"=2 WHERE \"Id\"='evk'");
            await ExpectCancelled(e, calls, "Changed", "パートが無くなったら未送信の配信は取消す");
        }
        {
            var (e, _, calls) = await PendingOne(); await using var _ = e;
            await e.Sql("UPDATE \"ProgressMarks\" SET \"At\"='2026-10-26T10:00:40.000Z' WHERE \"PartId\"='evk:t1'"); // 実開始の記録が変わった
            var old = (await Starts(e)).Single();
            At(e, "10:01:10"); await Run(e);
            var revived = (await Starts(e)).Single();
            Check(revived.Status == "Accepted" && revived.Due == U(T("10:00:40")) && revived.Expires == revived.Due + 300 && revived.SourceFingerprint != old.SourceFingerprint && e.Sender.Count == calls + 1 && revived.Id == old.Id,
                "実開始の記録が変わったら古い配信は取消し、新しい記録（期限内）で同じ行を新しい指紋で再び使って1回だけ送る");
            At(e, "10:01:40"); await Run(e);
            Check(e.Sender.Count == calls + 1 && (await Starts(e)).Count == 1, "再照合しても再送しない");
        }
    }

    // ---- 受信者は本人だけ ----
    static async Task RecipientAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evp", T("10:00:00"), null, 3);
        var a = await Member(e, "a"); var a2 = await e.AddDevice(a.User); var b = await Member(e, "b"); var c = await Member(e, "c"); var d = await Member(e, "d");
        await e.SeedUser("nodevice");
        At(e, "09:00:00");
        await On(e, a.User, "evp", "evp:t1"); await On(e, c.User, "evp", "evp:t2");
        await Pref(e, d.User, "evp", "evp:t1", false); // 明示的なOFF（行なし）
        var nd = await e.Db(d2 => d2.Users.AsNoTracking().SingleAsync(u => u.Id == "u-nodevice")); await On(e, new U(nd.Id, nd.SecurityStamp!), "evp", "evp:t1"); // 端末の無い人はONでも送り先なし
        At(e, "10:00:05"); await RecordStart(e, "evp", "evp:t1");
        Check(await Run(e) == 2, "ONにした本人の端末（2台）にだけ送る");
        var rows = await Starts(e);
        Check(rows.Count == 2 && rows.All(x => x.UserId == a.User.Id) && rows.Select(x => x.DeviceId).Order().SequenceEqual(new[] { a.DeviceId, a2.Id }.Order()), "配信は本人の端末だけ（他人・端末なしの人へは作らない）");
        Check(e.Sender.Calls.Select(x => x.Endpoint).Order().SequenceEqual(new[] { a.Endpoint, a2.Endpoint }.Order()) && e.Sender.Calls.All(x => x.Endpoint != b.Endpoint && x.Endpoint != c.Endpoint && x.Endpoint != d.Endpoint), "他人（設定なし・別パートだけ・OFF）の端末へは送らない");
        Check(await e.Db(x => x.Set<PartStartPreference>().AsNoTracking().CountAsync(p => p.UserId == c.User.Id && p.PartId == "evp:t2" && p.Enabled && p.Version == 1)) == 1, "他人の設定の行は変えない");
        // 端末の持ち主が違う配信は送らない。
        var (e2, a3, calls) = await PendingOne("evq"); await using var _ = e2;
        var other = await e2.SeedUser("other"); await e2.AddDevice(other);
        await e2.Sql("UPDATE \"PushDevices\" SET \"UserId\"={0} WHERE \"Id\"={1}", other.Id, a3.DeviceId);
        await ExpectCancelled(e2, calls, "DeviceChanged", "端末の持ち主が本人でなければ送らない");
    }

    // ---- 送信直前の再確認：満たさなければ送らず Cancelled ----
    static async Task RechecksAsync()
    {
        {
            var (e, a, calls) = await PendingOne(); await using var _ = e;
            await e.Db(d => d.Users.Where(u => u.Id == a.User.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Enabled, false)));
            await ExpectCancelled(e, calls, "User", "利用者が停止していれば送らない");
        }
        {
            var (e, a, calls) = await PendingOne(); await using var _ = e;
            await e.Db(d => d.Users.Where(u => u.Id == a.User.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, false)));
            await ExpectCancelled(e, calls, "User", "メール未確認なら送らない");
        }
        {
            var (e, a, calls) = await PendingOne(); await using var _ = e;
            await e.Db(d => d.Users.Where(u => u.Id == a.User.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, "changed-stamp")));
            await ExpectCancelled(e, calls, "Stamp", "SecurityStampが変われば端末へ送らない");
        }
        {
            var (e, a, calls) = await PendingOne(); await using var _ = e;
            await e.Sql("INSERT INTO \"RevokedAuthSessions\" (\"TokenHash\",\"UserId\",\"RevokedAt\") SELECT \"SessionHash\", \"UserId\", '2026-01-01T00:00:00Z' FROM \"PushDevices\" WHERE \"Id\"={0}", a.DeviceId);
            await ExpectCancelled(e, calls, "Session", "セッションが失効していれば送らない");
        }
        {
            var (e, _, calls) = await PendingOne(); await using var _ = e;
            await Hide(e, "evk"); // 手動でHiddenにする（開始後でも一般の利用者には見えない）
            await ExpectCancelled(e, calls, "NotVisible", "イベントが本人に見えなくなれば送らない");
        }
        {
            var (e, a, calls) = await PendingOne(); await using var _ = e;
            await e.Sql("DELETE FROM \"PushDevices\" WHERE \"Id\"={0}", a.DeviceId);
            await ExpectCancelled(e, calls, "NoDevice", "端末が削除されていれば送らない");
        }
        {
            var (e, a, calls) = await PendingOne(); await using var _ = e;
            await e.Sql("UPDATE \"PushDevices\" SET \"Endpoint\"='https://fcm.googleapis.com/fcm/send/synthetic-replaced' WHERE \"Id\"={0}", a.DeviceId);
            await ExpectCancelled(e, calls, "DeviceChanged", "端末のendpointが差し替わっていれば送らない");
        }
        // 照合（展開側）が止まっていても、送信直前の再確認だけで止まる：曲の1つを削除済みにしてタイムテーブルを計算不能にし、照合を空振りさせる。
        {
            var (e, a, calls) = await PendingOne(); await using var _ = e;
            await e.Sql("UPDATE \"Songs\" SET \"DeletedAt\"='2026-10-26T10:00:30Z' WHERE \"Id\"='evk:s3'");
            await e.Sql("UPDATE \"PartStartPreferences\" SET \"Enabled\"=0, \"Version\"=2, \"ArmedAt\"=NULL, \"ArmedProgressVersion\"=NULL WHERE \"UserId\"={0}", a.User.Id);
            await ExpectCancelled(e, calls, "Preference", "本人の設定がOFFなら（照合を介さなくても）送信直前に止める");
        }
        {
            var (e, a, calls) = await PendingOne(); await using var _ = e;
            await e.Sql("UPDATE \"Songs\" SET \"DeletedAt\"='2026-10-26T10:00:30Z' WHERE \"Id\"='evk:s3'");
            await e.Sql("UPDATE \"PartStartPreferences\" SET \"Version\"=7 WHERE \"UserId\"={0}", a.User.Id);
            await ExpectCancelled(e, calls, "Preference", "設定の版（Version）が配信と違えば（照合を介さなくても）送らない");
        }
        {
            var (e, _, calls) = await PendingOne(); await using var _ = e;
            await e.Sql("UPDATE \"Songs\" SET \"DeletedAt\"='2026-10-26T10:00:30Z' WHERE \"Id\"='evk:s3'");
            await ExpectCancelled(e, calls, "Part", "タイムテーブルを読めない（パートを確認できない）なら送らない");
        }
        {
            var (e, a, calls) = await PendingOne(); await using var _ = e;
            await e.Sql("UPDATE \"Songs\" SET \"DeletedAt\"='2026-10-26T10:00:30Z' WHERE \"Id\"='evk:s3'");
            await e.Sql("UPDATE \"PartStartPreferences\" SET \"ArmedAt\"={0} WHERE \"UserId\"={1}", U(T("10:00:06")), a.User.Id); // ONにした時点より前の実開始になった
            await ExpectCancelled(e, calls, "Changed", "ON前の実開始になる設定は（照合を介さなくても）送信直前に止める");
        }
        {
            // 照合の時点で見えない人には、そもそも配信を作らない。
            await using var e = await Env.StartAsync();
            await SeedEventAsync(e, "evh", T("10:00:00"), null, 2); var a = await Member(e, "a");
            At(e, "09:00:00"); await On(e, a.User, "evh", "evh:t1");
            await Hide(e, "evh");
            At(e, "10:00:05"); await RecordStart(e, "evh", "evh:t1"); await Run(e);
            Check((await Deliveries(e)).Count == 0 && e.Sender.Count == 0, "イベントが本人に見えないなら配信を作らない");
        }
    }

    // ---- 期限・送信設定なし ----
    static async Task ExpiryAsync()
    {
        {
            // 送信設定が無いまま期限（実開始＋5分）を過ぎれば Cancelled（遅れて送らない）。成功にはならない。
            var (e, _, _) = await PendingOne(); await using var _ = e;
            e.Sender.Behavior = _ => PushSendOutcome.NotConfigured;
            for (var i = 1; i <= 4; i++) { e.Clock.Advance(TimeSpan.FromSeconds(60)); await Run(e); }
            var still = (await Starts(e)).Single();
            Check(still.Status == "Pending" && still.Attempts == 0 && still.AcceptedAt is null, "期限内の NotConfigured は試行を消費せず Pending のまま");
            At(e, "10:05:06"); await Run(e);
            var row = (await Starts(e)).Single();
            Check(row.Status == "Cancelled" && row.Error == "Expired" && row.AcceptedAt is null && row.Attempts == 0, "期限（実開始＋5分）を過ぎた配信は Cancelled（Expired）");
            var before = e.Sender.Count;
            e.Sender.Behavior = _ => PushSendOutcome.Accepted; At(e, "10:06:00"); await Run(e);
            Check((await Starts(e)).Single().Status == "Cancelled" && e.Sender.Count == before, "期限後は送らない（受理にならない）");
        }
        {
            // 期限を過ぎてから照合が動いても、新しく配信を作らない。
            await using var e = await Env.StartAsync();
            await SeedEventAsync(e, "evl", T("10:00:00"), null, 2); var a = await Member(e, "a");
            At(e, "09:00:00"); await On(e, a.User, "evl", "evl:t1");
            At(e, "10:00:05"); await RecordStart(e, "evl", "evl:t1");
            At(e, "10:05:06"); Check(await Run(e) == 0 && (await Deliveries(e)).Count == 0 && e.Sender.Count == 0, "実開始から5分を過ぎてから動いたら、遅れて送らない（配信を作らない）");
        }
        {
            // 全体の送信ゲート：DisabledPushSender（VAPID未設定）の間は成功扱いにしない。
            await using var e = await Env.StartAsync();
            await SeedEventAsync(e, "evg", T("10:00:00"), null, 2); var a = await Member(e, "a");
            At(e, "09:00:00"); await On(e, a.User, "evg", "evg:t1");
            At(e, "10:00:05"); await RecordStart(e, "evg", "evg:t1");
            var w = e.NewWorker(new DisabledPushSender());
            await Run(e, w); At(e, "10:01:10"); await Run(e, w);
            var row = (await Starts(e)).Single();
            Check(row.Status == "Pending" && row.Error == "NotConfigured" && row.AcceptedAt is null && row.Attempts == 0 && e.Sender.Count == 0, "送信設定が無い（DisabledPushSender）間は Accepted にしない");
        }
        {
            var (e, _, _) = await PendingOne(); await using var _ = e;
            e.Sender.Behavior = _ => PushSendOutcome.Transient; At(e, "10:01:10"); await Run(e);
            var t1 = (await Starts(e)).Single();
            Check(t1.Status == "Pending" && t1.Attempts == 1 && t1.Error == "Transient" && t1.Due == e.Clock.Unix + 60, "Transient：1回目は1分後");
            e.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(t1.Due); await Run(e);
            var t2 = (await Starts(e)).Single();
            Check(t2.Status == "Cancelled" && t2.Error == "RetryWindow" && t2.AcceptedAt is null, "2回目の次の予定（5分後）が期限以後なので打ち切り（Cancelled・RetryWindow）");
        }
        {
            var (e, a, _) = await PendingOne(); await using var _ = e;
            e.Sender.Behavior = _ => PushSendOutcome.Gone; At(e, "10:01:10"); await Run(e);
            Check((await Starts(e)).Single() is { Status: "Failed", Error: "Gone" } && !await e.Db(d => d.PushDevices.AnyAsync(x => x.Id == a.DeviceId)), "Gone：Failed＋端末行を削除");
        }
    }

    // ---- 並列ワーカーでも1端末1回 ----
    static async Task ConcurrencyAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evw", T("10:00:00"), null, 2);
        At(e, "09:00:00");
        for (var i = 0; i < 3; i++) { var m = await Member(e, "s" + i); await e.AddDevice(m.User); await On(e, m.User, "evw", "evw:t1"); }
        At(e, "10:00:05"); await RecordStart(e, "evw", "evw:t1");
        var workers = Enumerable.Range(0, 4).Select(_ => e.NewWorker()).ToArray();
        var done = await Task.WhenAll(workers.Select(w => w.RunOnceAsync(CancellationToken.None)));
        var rows = await Starts(e);
        Check(rows.Count == 6 && rows.Select(x => x.Id).Distinct().Count() == 6 && rows.All(x => x.Status == "Accepted") && done.Sum() == 6, "4つのワーカーが同時に動いても配信は6件（端末ごと1行）・各1回だけ受理");
        Check(e.Sender.Count == 6 && e.Sender.Calls.Select(c => c.Endpoint).Distinct().Count() == 6, "各端末へ1回だけ送る");
        await Task.WhenAll(workers.Select(w => w.RunOnceAsync(CancellationToken.None)));
        Check((await Starts(e)).Count == 6 && e.Sender.Count == 6, "再度同時に動かしても増えない");
    }

    // ---- 決定的：同じ入力は同じ配信（端末のIdは実行ごとに変わるため、Idに依らない内容で並べて比較する） ----
    static async Task DeterministicAsync()
    {
        static async Task<string> Snapshot()
        {
            await using var e = await Env.StartAsync();
            await SeedEventAsync(e, "evz", T("10:00:00"), null, 3);
            var a = await Member(e, "a"); await e.AddDevice(a.User); var b = await Member(e, "b");
            At(e, "09:00:00"); await On(e, a.User, "evz", "evz:t1"); await On(e, a.User, "evz", "evz:t2"); await On(e, b.User, "evz", "evz:t1");
            At(e, "10:00:05"); await RecordStart(e, "evz", "evz:t1"); await Run(e);
            At(e, "10:05:00"); await RecordStart(e, "evz", "evz:t2"); await Run(e);
            var rows = await Starts(e);
            Check(rows.All(x => x.Id == NotificationScheduler.DeliveryId(x.EventId, x.EntryId, x.UserId, x.DeviceId)), "（確認）配信のIdは (EventId, EntryId, UserId, DeviceId) から決まる");
            return string.Join("\n", rows.Select(x => string.Join("|", x.EventId, x.EntryId, x.Kind, x.UserId, x.Status, x.Due, x.Expires, x.SourceFingerprint, x.RuleVersion, x.Attempts)).OrderBy(x => x, StringComparer.Ordinal));
        }
        var first = await Snapshot(); var second = await Snapshot();
        Check(first == second && first.Split('\n').Length == 5 && first.Length > 200, "同じ入力から同じ配信（指紋・期限・版を含む）になる");
    }

    // ---- 秘密・endpointを監査・ログ・保存列へ出さない ----
    static async Task LeakAsync()
    {
        var (e, a, _) = await PendingOne("evl2"); await using var _ = e;
        At(e, "10:01:10"); await Run(e);
        var tokens = new[] { "fcm.googleapis.com", "synthetic-", "vapid", "BEGIN PRIVATE", a.Endpoint };
        var stored = await e.Db(async d =>
            string.Join("\n", (await d.Audits.AsNoTracking().Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId).ToListAsync())
                .Concat((await d.Set<EventPushDelivery>().AsNoTracking().ToListAsync()).Select(x => string.Join("|", x.Id, x.EventId, x.EntryId, x.Kind, x.UserId, x.DeviceId, x.DeviceFingerprint, x.SourceFingerprint, x.Status, x.Claim, x.Error)))
                .Concat((await d.Set<PartStartPreference>().AsNoTracking().ToListAsync()).Select(x => string.Join("|", x.EventId, x.UserId, x.PartId, x.Enabled, x.Version)))));
        Check((await Starts(e)).Single().Status == "Accepted" && stored.Length > 0, "（準備）受理まで進んだ");
        Check(tokens.All(t => !stored.Contains(t, StringComparison.OrdinalIgnoreCase)), "監査・配信・設定に endpoint・鍵・vapid が出ない");
        Check(tokens.All(t => !e.Logs.Text.Contains(t, StringComparison.OrdinalIgnoreCase)), "ログ（EFを含む全カテゴリ）に endpoint・鍵が出ない");
        Check(await e.Db(d => d.Audits.CountAsync()) == 0, "開始通知の配信は監査行を増やさない");
    }

    // ---- 開催・準備のルールが有効でも、予約と照合する取消（NotificationScheduler）は曲開始（PartStart）のPushを取り消さない（T65 PR-0）----
    static async Task ScheduleReconcileKeepsStartAsync()
    {
        var (e, a, _) = await PendingOne("evq"); await using var _ = e;
        // 開催・準備のルールを有効にする（予約は開始通知の行に対応しない＝以前はここで「食い違い」と判定された）。
        At(e, "10:00:30");
        await Rule(e, "evq", "OpeningReminder", true); await Rule(e, "evq", "SongPreparation", true);
        // 開催・準備のPush（予約が無い＝食い違い）を直接積み、従来どおり取り消されることも確かめる。
        await e.Db(async d =>
        {
            foreach (var kind in new[] { "OpeningReminder", "SongPreparation" })
                d.Set<EventPushDelivery>().Add(new EventPushDelivery { Id = "stale-" + kind, EventId = "evq", EntryId = "gone:" + kind, Kind = kind, UserId = a.User.Id, DeviceId = a.DeviceId, DeviceFingerprint = "df", SourceFingerprint = "sf", RuleVersion = 1, Due = e.Clock.Unix, Expires = e.Clock.Unix + 600, Status = "Pending" });
            await d.SaveChangesAsync();
        });
        e.Sender.Behavior = _ => PushSendOutcome.NotConfigured;
        await Run(e);
        var start = (await Starts(e)).Single();
        Check(start.Status == "Pending" && start.Error != "Changed", "開催・準備のルールが有効でも、曲開始のPushのPendingは取り消されない");
        var all = await Deliveries(e, "evq");
        Check(all.Where(x => x.Id.StartsWith("stale-")).All(x => x.Status == "Cancelled" && x.Error == "Changed") && all.Count(x => x.Id.StartsWith("stale-")) == 2, "予約と食い違う開催・準備のPushは従来どおり Cancelled（Changed）");
        await Run(e);
        Check((await Starts(e)).Single().Status == "Pending", "次の周期でも曲開始のPushは Pending のまま");
        e.Sender.Behavior = _ => PushSendOutcome.Accepted; At(e, "10:01:10"); await Run(e);
        Check((await Starts(e)).Single().Status == "Accepted", "送信設定が戻れば曲開始のPushは受理される（取り消されていない）");
    }
}
