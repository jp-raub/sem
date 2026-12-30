using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// 開催通知・準備通知の予約の照合と配信（WP25 PR⑧）の検査。FakeClock・偽の送信器・一時SQLiteだけ（実Push・実endpointへは送らない）。
/// 予約は <see cref="NotificationWorker.RunOnceAsync"/> の周期で作られ、ルールは製品の <see cref="EventPushRuleService"/> で保存する。
/// 時刻の基準：時計の初期値は 2026-10-26T00:00:00Z。検査用イベントの開始は同日10:00（開場あり＝09:00）。
/// </summary>
static class SchedulerChecks
{
    public static async Task RunAsync()
    {
        await OffAsync();
        await OpeningAsync();
        await OpeningBasisAsync();
        await LeadAsync();
        await RetroactiveAsync();
        await RuleOffAsync();
        await RescheduleAsync();
        await PreparationAsync();
        await PreArmAsync();
        await PartRemovedAsync();
        await RechecksAsync();
        await OutcomesAsync();
        await ConcurrencyAsync();
        await DeterministicAsync();
        await LeakAsync();
    }

    internal static long U(string iso) => DateTimeOffset.Parse(iso).ToUnixTimeSeconds();
    internal static string T(string hhmmss) => "2026-10-26T" + hhmmss + "Z";
    internal static void At(Env e, string hhmmss) => e.Clock.Now = DateTimeOffset.Parse(T(hhmmss));
    internal static Task<int> Run(Env e, NotificationWorker? w = null) => (w ?? e.NewWorker()).RunOnceAsync(CancellationToken.None);

    /// <summary>Hidden／View＋（visible のとき）募集中の Custom フェーズ（開始前でも一般の利用者に見える）。曲は SortOrder 順に <c>{id}:t{n}</c>（行Id）。</summary>
    internal static async Task SeedEventAsync(Env e, string id, string scheduled, string? opens, int songs, bool visible = true)
    {
        await e.Db(async d =>
        {
            var phases = new List<EventPhase> { new() { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "hidden", SortOrder = 0 }, new() { Id = id + ":view", EventId = id, Kind = "View", Name = "view", SortOrder = 1 } };
            if (visible) phases.Add(new() { Id = id + ":open", EventId = id, Kind = "Custom", Name = "募集", SortOrder = 2, ActivateAt = "2026-10-01T00:00:00Z", MaxPicks = 0 });
            d.SessionEvents.Add(new SessionEvent
            {
                Id = id, Title = "合成の予約イベント", Location = "合成会場", Icon = "🎵", ScheduledDate = scheduled, OpensAt = opens, PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true,
                CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1, DefaultPrepSeconds = 600, RoundStarts = false, Phases = phases
            });
            d.EventPartDefinitions.Add(new EventPartDefinition { Id = id + ":def", EventId = id, Name = "Vo", NormalizedName = "vo", Category = "Sing" });
            await d.SaveChangesAsync();
            for (var i = 1; i <= songs; i++)
            {
                d.Songs.Add(new Song { Id = $"{id}:s{i}", EventId = id, Title = "曲" + i, Artist = "合成", PerformanceSeconds = 300, SortOrder = i });
                d.TimeParts.Add(new TimePart { Id = $"{id}:t{i}", EventId = id, Kind = "Song", SongId = $"{id}:s{i}", Name = "", DurationSeconds = 0, SortOrder = i });
            }
            await d.SaveChangesAsync();
        });
    }

    internal static async Task<(U User, string DeviceId, string Endpoint)> Spectator(Env e, string eventId, string tag, bool device = true)
    {
        var u = await e.SeedUser(tag);
        await e.Db(async d => { d.EventSpectators.Add(new EventSpectator { EventId = eventId, UserId = u.Id, RegisteredAt = "2026-01-01T00:00:00.000Z", RegisteredBy = u.Id }); await d.SaveChangesAsync(); });
        if (!device) return (u, "", "");
        var (id, endpoint) = await e.AddDevice(u);
        return (u, id, endpoint);
    }

    internal static async Task<(U User, string DeviceId, string Endpoint)> Performer(Env e, string eventId, int song, string tag)
    {
        var u = await e.SeedUser(tag);
        await e.Db(async d => { d.SongParts.Add(new SongPart { Id = $"{eventId}:sp{song}-{tag}", EventId = eventId, SongId = $"{eventId}:s{song}", PartDefinitionId = eventId + ":def", AssignedUserId = u.Id, PhaseId = eventId + ":view" }); await d.SaveChangesAsync(); });
        var (id, endpoint) = await e.AddDevice(u);
        return (u, id, endpoint);
    }

    internal static async Task<EventPushRuleResult> Rule(Env e, string eventId, string kind, bool on, int? lead = null)
    {
        using var scope = e.Provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var current = await db.Set<EventPushRule>().AsNoTracking().Where(r => r.EventId == eventId && r.Kind == kind).Select(r => (long?)r.Version).SingleOrDefaultAsync() ?? 0;
        return await new EventPushRuleService(db, e.Clock).SaveAsync(new AccountPasskeySession(e.Admin.Id, e.AdminSession, e.Admin.Stamp), eventId, kind, on, current, CancellationToken.None, lead);
    }

    /// <summary>実開始の記録（進行の行・操作・記録を直接作る。時刻は時計の現在）。</summary>
    internal static Task RecordStart(Env e, string eventId, string partId) => e.Db(async d =>
    {
        var state = await d.EventProgressStates.SingleOrDefaultAsync(x => x.EventId == eventId);
        var next = (state?.RowVersion ?? 0) + 1;
        if (state is null) d.EventProgressStates.Add(new EventProgressState { EventId = eventId, RowVersion = next, SourceVersion = 1, PlanJson = "{}", CreatedAt = ProgressCalculator.Format(e.Clock.Now) });
        else state.RowVersion = next;
        var op = Guid.NewGuid().ToString();
        d.ProgressOperations.Add(new ProgressOperation { Id = op, EventId = eventId, ActorId = e.Admin.Id, Kind = "Record", At = ProgressCalculator.Format(e.Clock.Now), Fingerprint = "f" + next, ResultJson = "{}" });
        d.ProgressMarks.Add(new ProgressMark { EventId = eventId, PartId = partId, Point = "Start", At = ProgressCalculator.Format(e.Clock.Now), ActorId = e.Admin.Id, OperationId = op });
        await d.SaveChangesAsync();
    });

    static Task<List<NotificationReservation>> Reservations(Env e, string eventId) => e.Db(d => d.Set<NotificationReservation>().AsNoTracking().Where(r => r.EventId == eventId).OrderBy(r => r.Id).ToListAsync());
    internal static Task<List<EventPushDelivery>> Deliveries(Env e, string? eventId = null) => e.Db(d => d.Set<EventPushDelivery>().AsNoTracking().Where(x => eventId == null || x.EventId == eventId).OrderBy(x => x.Id).ToListAsync());
    static async Task<NotificationReservation> Reservation(Env e, string eventId, string id) => (await Reservations(e, eventId)).Single(r => r.Id == id);
    static Task<int> Tables(Env e) => e.Db(async d => await d.Set<NotificationScheduleState>().CountAsync() + await d.Set<NotificationReservation>().CountAsync() + await d.Set<EventPushDelivery>().CountAsync());

    // ---- OFF（既定）：ルールが無い・OFFのときは何も作らず、何も送らない ----
    static async Task OffAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evo", T("10:00:00"), T("09:00:00"), 2);
        await Spectator(e, "evo", "a");
        At(e, "07:00:00");
        Check(await Run(e) == 0 && await Tables(e) == 0 && e.Sender.Count == 0, "ルールが無い（新規ルールはOFF）なら、開催・準備の予約も配信も作らない");
        Check((await Rule(e, "evo", "OpeningReminder", false)).Status == EventPushRuleStatus.Ok && (await Rule(e, "evo", "SongPreparation", false)).Version == 0, "OFFの保存では行を作らない");
        Check(await Run(e) == 0 && await Tables(e) == 0, "OFFのままなら時間が経っても何も作らない");
        Check(await e.Db(d => d.Set<ManualNotificationPushActivation>().CountAsync()) == 0, "任意通知の全体設定（Activation）の行は無い（開催・準備通知はこれに依らない）");
        Check(NotificationScheduler.OpeningLeadSeconds == 7200 && NotificationScheduler.PreparationLeadSeconds == 600, "開催通知＝120分前・準備通知（直前なし）＝準備開始の10分前");
    }

    // ---- 開催通知：開場の120分前。Planned→Due・受信対象の展開・送信・再送なし ----
    static async Task OpeningAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evs", T("10:00:00"), T("09:00:00"), 2);
        var a = await Spectator(e, "evs", "a"); var nodev = await Spectator(e, "evs", "nodev", device: false);
        var p1 = await Performer(e, "evs", 1, "p1"); var p2 = await Performer(e, "evs", 2, "p2");
        var outsider = await e.SeedUser("out"); await e.AddDevice(outsider); // 参加登録なし
        Check((await Rule(e, "evs", "OpeningReminder", true)).Version == 1, "開催通知をONにする");
        At(e, "00:00:00");
        Check(await Run(e) == 0, "予約の照合では送らない（Planned）");
        var r = await Reservation(e, "evs", "opening");
        Check(r.Kind == "OpeningReminder" && r.State == "Planned" && r.Basis == "OpensAt" && r.ReferenceAt == U(T("09:00:00")) && r.DueAt == U(T("07:00:00")) && r.PartId is null && r.PreviousPartId is null && r.Version == 1 && r.CancelReason is null,
            "開催通知の予約：開場（09:00）の120分前（07:00）・Planned・版1");
        var state = await e.Db(d => d.Set<NotificationScheduleState>().AsNoTracking().SingleAsync());
        Check(state.EventId == "evs" && state.Version == 1 && state.Fingerprint.Length == 64, "予定の状態が1行できる");
        await Run(e);
        Check((await Reservation(e, "evs", "opening")).Version == 1 && (await e.Db(d => d.Set<NotificationScheduleState>().AsNoTracking().SingleAsync())).Version == 1 && await Count(e) == 0, "同じ入力で再照合しても変わらない（版・行数）");
        At(e, "06:59:59"); await Run(e);
        Check((await Reservation(e, "evs", "opening")).State == "Planned" && await Count(e) == 0, "期日の1秒前は Planned のまま・配信なし");

        At(e, "07:00:00");
        Check(await Run(e) == 3, "期日に Due になり、受信対象（演奏登録者2人＋観覧者1人。端末なし・登録外は対象外）の端末3台へ送る");
        var due = await Reservation(e, "evs", "opening");
        Check(due.State == "Due" && due.Version == 2, "予約は Due（版2）");
        var rows = await Deliveries(e);
        Check(rows.Count == 3 && rows.All(x => x.Status == "Accepted" && x.AcceptedAt == e.Clock.Unix && x.Attempts == 1 && x.Kind == "OpeningReminder" && x.EntryId == "opening" && x.EventId == "evs" && x.RuleVersion == 1 &&
            x.Due == due.DueAt && x.Expires == U(T("08:00:00")) && x.SourceFingerprint == NotificationScheduler.Fingerprint(due) && x.Claim is null && x.LeaseUntil is null && x.Error is null), "配信：端末ごとに1行・Accepted・期限＝期日＋60分（開場以前）・予約の指紋");
        Check(rows.Select(x => x.UserId).Distinct().Order().SequenceEqual(new[] { a.User.Id, p1.User.Id, p2.User.Id }.Order()) && !rows.Any(x => x.UserId == nodev.User.Id || x.UserId == outsider.Id), "宛先は参加登録者のうち端末のある人だけ");
        Check(e.Sender.Count == 3 && e.Sender.Calls.All(c => c.Ttl is > 0 and <= 600 && c.Urgency == "normal") && e.Sender.Calls.Select(c => c.Endpoint).Order().SequenceEqual(new[] { a.Endpoint, p1.Endpoint, p2.Endpoint }.Order()), "送信先は3端末・payloadなしの固定の送信（TTL上限600秒）");
        At(e, "07:30:00"); Check(await Run(e) == 0 && e.Sender.Count == 3 && (await Deliveries(e)).Count == 3, "受理済みは再送しない・重複して作らない");
        At(e, "09:00:00"); await Run(e);
        var started = await Reservation(e, "evs", "opening");
        Check(started.State == "Cancelled" && started.CancelReason == "TargetStarted" && (await Deliveries(e)).All(x => x.Status == "Accepted"), "開場になれば予約は Cancelled（TargetStarted）。受理済みの配信は変えない");
    }

    static Task<int> Count(Env e) => e.Db(d => d.Set<EventPushDelivery>().CountAsync());

    // ---- 開場がなければ開始の120分前 ----
    static async Task OpeningBasisAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evn", T("10:00:00"), null, 1);
        await Rule(e, "evn", "OpeningReminder", true);
        await Run(e);
        var r = await Reservation(e, "evn", "opening");
        Check(r.Basis == "Start" && r.ReferenceAt == U(T("10:00:00")) && r.DueAt == U(T("08:00:00")) && r.State == "Planned", "開場日時がなければ開始（10:00）の120分前（08:00）");
    }

    // ---- 何分前をイベントごとに変える（QNT8）。NULL＝既定（開催120分前・準備10分前）。変えると予約の期日が再計算される ----
    static async Task LeadAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evl", T("10:00:00"), null, 1);
        await Rule(e, "evl", "OpeningReminder", true, 30);
        await Rule(e, "evl", "SongPreparation", true, 3);
        At(e, "00:00:00"); await Run(e);
        var o = await Reservation(e, "evl", "opening");
        Check(o.DueAt == U(T("09:30:00")) && o.ReferenceAt == U(T("10:00:00")), "開催通知はイベントの設定（30分前）で期日を決める（09:30）");
        var p = await Reservation(e, "evl", "prep:evl:t1");
        Check(p.ReferenceAt is not null && p.DueAt == p.ReferenceAt - 180, "準備通知はイベントの設定（3分前）で期日を決める");
        await Rule(e, "evl", "OpeningReminder", true, 60); await Run(e);
        Check((await Reservation(e, "evl", "opening")).DueAt == U(T("09:00:00")), "何分前を変えると、予約の期日が新しい値で再計算される（09:00）");
        var rule = await e.Db(d => d.Set<EventPushRule>().AsNoTracking().SingleAsync(x => x.EventId == "evl" && x.Kind == "OpeningReminder"));
        Check(rule.LeadMinutes == 60 && rule.ArmedAt is not null, "何分前の変更は有効化の時刻を変えない");
        await e.Db(d => d.Database.ExecuteSqlRawAsync("UPDATE EventPushRules SET LeadMinutes = 0 WHERE EventId = 'evl' AND Kind = 'OpeningReminder'")); await Run(e);
        Check((await Reservation(e, "evl", "opening")).DueAt == U(T("08:00:00")), "範囲外の値（0）が保存されていても既定の120分前に戻す（08:00）");
    }

    // ---- 有効化前を遡及しない ----
    static async Task RetroactiveAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evr", T("10:00:00"), T("09:00:00"), 1);
        await Spectator(e, "evr", "a");
        At(e, "08:00:00"); // 期日（07:00）を過ぎてからONにする
        await Rule(e, "evr", "OpeningReminder", true);
        Check(await Run(e) == 0 && await Tables(e) == 0 && e.Sender.Count == 0, "ONにする前に期日を過ぎた予定は予約も送信も作らない");
        At(e, "08:30:00"); await Run(e);
        Check(await Tables(e) == 0 && e.Sender.Count == 0, "時間が経っても遡及して送らない");
        // ONにした後の予定変更（開場を11:00へ）は対象：新しい期日（09:00）はONの後。
        await e.Sql("UPDATE \"SessionEvents\" SET \"OpensAt\"={0}, \"ScheduledDate\"={1}, \"RowVersion\"=2 WHERE \"Id\"='evr'", T("11:00:00"), T("12:00:00"));
        await Run(e);
        var r = await Reservation(e, "evr", "opening");
        Check(r.State == "Planned" && r.DueAt == U(T("09:00:00")) && r.ReferenceAt == U(T("11:00:00")), "ON後に変わった予定は予約になる（開場11:00→09:00）");
        At(e, "09:00:00"); await Run(e);
        Check(e.Sender.Count == 1 && (await Deliveries(e)).Single().Status == "Accepted", "ON後の予定だけ送る");
    }

    // ---- ルールOFFで予約・未送信の配信を取消す。再ONでも遡及しない ----
    static async Task RuleOffAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evc", T("10:00:00"), T("09:00:00"), 1);
        await Spectator(e, "evc", "a");
        await Rule(e, "evc", "OpeningReminder", true); At(e, "00:00:00"); await Run(e);
        await Rule(e, "evc", "OpeningReminder", false); await Run(e);
        var off = await Reservation(e, "evc", "opening");
        Check(off.State == "Cancelled" && off.CancelReason == "PartRemoved" && off.Version == 2, "ルールをOFFにすると予約は Cancelled");
        At(e, "00:10:00"); await Rule(e, "evc", "OpeningReminder", true); await Run(e);
        var on = await Reservation(e, "evc", "opening");
        Check(on.State == "Planned" && on.CancelReason is null && on.Version == 3, "再ON（期日の前）なら同じ予約が Planned へ戻る");

        At(e, "07:00:00"); e.Sender.Behavior = _ => PushSendOutcome.NotConfigured; await Run(e);
        var pending = (await Deliveries(e)).Single();
        Check(pending.Status == "Pending" && pending.Attempts == 0 && pending.Error == "NotConfigured" && pending.Due == e.Clock.Unix + 60, "送信設定が無い間（NotConfigured）は成功にせず、試行を消費せず1分後へ");
        var before = e.Sender.Count;
        At(e, "07:00:30"); await Rule(e, "evc", "OpeningReminder", false); await Run(e);
        var cancelled = (await Deliveries(e)).Single();
        Check(cancelled.Status == "Cancelled" && cancelled.Error == "Changed" && cancelled.AcceptedAt is null && (await Reservation(e, "evc", "opening")).State == "Cancelled" && e.Sender.Count == before, "ルールをOFFにすると未送信の配信も Cancelled（送らない）");
        At(e, "07:05:00"); e.Sender.Behavior = _ => PushSendOutcome.Accepted; await Rule(e, "evc", "OpeningReminder", true); await Run(e);
        At(e, "07:10:00"); await Run(e);
        Check((await Reservation(e, "evc", "opening")).State == "Cancelled" && (await Deliveries(e)).Single().Status == "Cancelled" && e.Sender.Count == before, "再ON（期日を過ぎた後）でも、過ぎた予定は遡及して送らない");
    }

    // ---- 予定の変更：再計算・古い予約と未送信の配信の取消・受理済みは再送しない ----
    static async Task RescheduleAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evx", T("10:00:00"), T("09:00:00"), 1);
        await Spectator(e, "evx", "a"); await Spectator(e, "evx", "b");
        await Rule(e, "evx", "OpeningReminder", true); At(e, "00:00:00"); await Run(e);
        var v1 = await Reservation(e, "evx", "opening");
        At(e, "07:00:00"); e.Sender.Behavior = _ => PushSendOutcome.NotConfigured; await Run(e);
        Check((await Deliveries(e)).Count == 2 && (await Deliveries(e)).All(x => x.Status == "Pending"), "Due で未送信（送信設定なし）の配信が2件");
        var oldFingerprint = (await Deliveries(e)).First().SourceFingerprint;

        await e.Sql("UPDATE \"SessionEvents\" SET \"OpensAt\"={0}, \"RowVersion\"=2 WHERE \"Id\"='evx'", T("09:30:00")); // 開場を30分遅らせる
        At(e, "07:00:30"); e.Sender.Behavior = _ => PushSendOutcome.Accepted; var calls = e.Sender.Count; await Run(e);
        var moved = await Reservation(e, "evx", "opening");
        Check(moved.State == "Planned" && moved.ReferenceAt == U(T("09:30:00")) && moved.DueAt == U(T("07:30:00")) && moved.Version > v1.Version + 1, "予定が変われば再計算（新しい期日07:30・Planned）");
        Check((await Deliveries(e)).All(x => x.Status == "Cancelled" && x.Error == "Changed") && e.Sender.Count == calls, "古い予定の未送信の配信は取消す（送らない）");
        At(e, "07:30:00"); await Run(e);
        var rows = await Deliveries(e); var current = await Reservation(e, "evx", "opening");
        Check(rows.Count == 2 && rows.All(x => x.Status == "Accepted" && x.SourceFingerprint == NotificationScheduler.Fingerprint(current) && x.SourceFingerprint != oldFingerprint) && e.Sender.Count == calls + 2, "新しい期日に、同じ行を再び使って1回だけ送る（行は増えない）");
        var accepted = e.Sender.Count;
        await e.Sql("UPDATE \"SessionEvents\" SET \"OpensAt\"={0}, \"RowVersion\"=3 WHERE \"Id\"='evx'", T("09:45:00"));
        At(e, "07:31:00"); await Run(e);
        Check((await Reservation(e, "evx", "opening")).State == "Planned", "送信後に予定が変わると予約は再び Planned");
        At(e, "07:45:00"); await Run(e);
        Check(e.Sender.Count == accepted && (await Deliveries(e)).Count == 2 && (await Deliveries(e)).All(x => x.Status == "Accepted"), "受理済みの端末へは、予定が変わっても再送しない");
    }

    // ---- 準備通知：直前パートの実開始（記録）が起点。直前が無ければ準備開始の10分前 ----
    static async Task PreparationAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evp", T("10:00:00"), null, 3);
        var p1 = await Performer(e, "evp", 1, "p1"); var p2 = await Performer(e, "evp", 2, "p2"); var p3 = await Performer(e, "evp", 3, "p3");
        await Spectator(e, "evp", "watcher");
        await Rule(e, "evp", "SongPreparation", true); At(e, "00:00:00"); await Run(e);
        var rs = await Reservations(e, "evp");
        var t1 = rs.Single(r => r.Id == "prep:evp:t1"); var t2 = rs.Single(r => r.Id == "prep:evp:t2"); var t3 = rs.Single(r => r.Id == "prep:evp:t3");
        Check(rs.Count == 3 && rs.All(r => r.Kind == "SongPreparation"), "曲ごとに準備通知の予約が1つ（開催通知のルールがOFFなら開催通知の予約は無い）");
        Check(t1.State == "Planned" && t1.Basis == "PrepStart" && t1.PreviousPartId is null && t1.PartId == "evp:t1" && t1.ReferenceAt == U(T("10:00:00")) && t1.DueAt == U(T("09:50:00")), "直前パートが無い曲：準備開始（10:00）の10分前（09:50）");
        Check(t2.State == "WaitingActual" && t2.Basis == "PreviousStart" && t2.PreviousPartId == "evp:t1" && t2.ReferenceAt is null && t2.DueAt is null, "直前パートがある曲：直前の実開始の記録を待つ（WaitingActual）");
        Check(t3.State == "WaitingActual" && t3.PreviousPartId == "evp:t2", "3曲目は2曲目の実開始を待つ");

        At(e, "09:49:59"); Check(await Run(e) == 0, "期日の前は送らない");
        At(e, "09:50:00"); Check(await Run(e) == 1, "1曲目は準備開始の10分前に、その曲の演奏登録者だけへ送る");
        var d1 = (await Deliveries(e)).Single();
        Check(d1.UserId == p1.User.Id && d1.EntryId == "prep:evp:t1" && d1.Kind == "SongPreparation" && d1.Status == "Accepted" && d1.Expires == d1.Due + 600 && e.Sender.Calls.Single().Endpoint == p1.Endpoint, "宛先は1曲目の演奏登録者だけ（観覧者・他の曲の演奏者へは送らない）・期限＝期日＋10分");

        At(e, "10:10:05"); await RecordStart(e, "evp", "evp:t1"); // 1曲目の実開始
        Check(await Run(e) == 1, "1曲目の実開始の記録で、2曲目の準備通知が Due になり送る");
        var after = await Reservations(e, "evp");
        var due2 = after.Single(r => r.Id == "prep:evp:t2");
        Check(due2.State == "Due" && due2.ReferenceAt == U(T("10:10:05")) && due2.DueAt == U(T("10:10:05")), "起点は実開始の記録の時刻");
        Check(after.Single(r => r.Id == "prep:evp:t1").State == "Cancelled" && after.Single(r => r.Id == "prep:evp:t1").CancelReason == "TargetStarted" && after.Single(r => r.Id == "prep:evp:t3").State == "WaitingActual", "始まった曲の予約は Cancelled（TargetStarted）・3曲目は待ち続ける");
        var d2 = (await Deliveries(e)).Single(x => x.EntryId == "prep:evp:t2");
        Check(d2.UserId == p2.User.Id && d2.Status == "Accepted" && e.Sender.Count == 2, "2曲目の演奏登録者へ送る");
        At(e, "10:25:03"); await RecordStart(e, "evp", "evp:t2"); await Run(e);
        Check((await Deliveries(e)).Single(x => x.EntryId == "prep:evp:t3").UserId == p3.User.Id && e.Sender.Count == 3, "2曲目の実開始で3曲目の準備通知");
        await Run(e); At(e, "10:30:00"); await Run(e);
        Check(e.Sender.Count == 3 && (await Deliveries(e)).Count == 3, "繰り返し照合しても重複して送らない");
    }

    // ---- 有効化前の実績を起点にしない ----
    static async Task PreArmAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evq", T("10:00:00"), null, 3);
        await Performer(e, "evq", 1, "p1"); await Performer(e, "evq", 2, "p2"); var p3 = await Performer(e, "evq", 3, "p3");
        At(e, "10:10:00"); await RecordStart(e, "evq", "evq:t1"); // ルールをONにする前に1曲目が始まっていた
        At(e, "10:12:00"); await Rule(e, "evq", "SongPreparation", true);
        Check(await Run(e) == 0 && e.Sender.Count == 0, "有効化前の実開始を起点にした準備通知は送らない");
        var rs = await Reservations(e, "evq");
        Check(rs.Count == 1 && rs.Single().Id == "prep:evq:t3" && rs.Single().State == "WaitingActual", "有効化前の実績を起点にする2曲目・始まった1曲目の予約は作らない（3曲目だけ待つ）");
        At(e, "10:26:00"); await RecordStart(e, "evq", "evq:t2");
        Check(await Run(e) == 1 && (await Deliveries(e)).Single().UserId == p3.User.Id, "有効化後の実開始は対象（3曲目）");
        // 実開始の記録前に対象自身が始まった場合は予約しない（取消）
        await using var f = await Env.StartAsync();
        await SeedEventAsync(f, "evt", T("10:00:00"), null, 2); await Performer(f, "evt", 2, "p2");
        At(f, "00:00:00"); await Rule(f, "evt", "SongPreparation", true); await Run(f);
        Check((await Reservation(f, "evt", "prep:evt:t2")).State == "WaitingActual", "2曲目は待機");
        At(f, "10:30:00"); await RecordStart(f, "evt", "evt:t2"); await Run(f);
        Check((await Reservation(f, "evt", "prep:evt:t2")) is { State: "Cancelled", CancelReason: "TargetStarted" } && f.Sender.Count == 0, "直前の実開始が無いまま対象が始まったら取消（送らない）");
    }

    // ---- パートの削除・順序変更で再計算 ----
    static async Task PartRemovedAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evd", T("10:00:00"), null, 3);
        await Performer(e, "evd", 2, "p2");
        await Rule(e, "evd", "SongPreparation", true); At(e, "00:00:00"); await Run(e);
        var before = (await Reservation(e, "evd", "prep:evd:t3"));
        Check(before.PreviousPartId == "evd:t2", "3曲目の直前は2曲目");
        await e.Sql("UPDATE \"Songs\" SET \"DeletedAt\"='2026-10-26T00:01:00Z' WHERE \"Id\"='evd:s2'");
        await e.Sql("UPDATE \"TimeParts\" SET \"DeletedAt\"='2026-10-26T00:01:00Z' WHERE \"Id\"='evd:t2'");
        await e.Sql("UPDATE \"SessionEvents\" SET \"RowVersion\"=2 WHERE \"Id\"='evd'");
        At(e, "00:02:00"); await Run(e);
        var rs = await Reservations(e, "evd");
        Check(rs.Single(r => r.Id == "prep:evd:t2") is { State: "Cancelled", CancelReason: "PartRemoved" }, "削除されたパートの予約は Cancelled（PartRemoved）");
        var t3 = rs.Single(r => r.Id == "prep:evd:t3");
        Check(t3.State == "WaitingActual" && t3.PreviousPartId == "evd:t1" && t3.Version == before.Version + 1, "3曲目は新しい直前（1曲目）を起点に再計算（版+1）");
        await Run(e); Check((await Reservation(e, "evd", "prep:evd:t3")).Version == t3.Version, "再照合しても版は変わらない");
    }

    // ---- 送信直前の再確認：満たさなければ送らず Cancelled ----
    internal static async Task<(Env Env, (U User, string DeviceId, string Endpoint) A, int Calls)> PendingOne(string eventId = "evk")
    {
        var e = await Env.StartAsync();
        await SeedEventAsync(e, eventId, T("10:00:00"), T("09:00:00"), 1);
        var a = await Spectator(e, eventId, "a");
        await Rule(e, eventId, "OpeningReminder", true); At(e, "00:00:00"); await Run(e);
        At(e, "07:00:00"); e.Sender.Behavior = _ => PushSendOutcome.NotConfigured; await Run(e);
        Check((await Deliveries(e)).Single().Status == "Pending", "（準備）送信設定が無く Pending");
        e.Sender.Behavior = _ => PushSendOutcome.Accepted;
        return (e, a, e.Sender.Count);
    }

    internal static async Task ExpectCancelled(Env e, int calls, string error, string label)
    {
        At(e, "07:01:01"); await Run(e);
        var row = (await Deliveries(e)).Single();
        Check(row.Status == "Cancelled" && row.Error == error && row.AcceptedAt is null && row.Claim is null && e.Sender.Count == calls, label);
    }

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
            await e.Sql("UPDATE \"Phases\" SET \"DeletedAt\"='2026-01-01T00:00:00Z' WHERE \"Id\"='evk:open'"); // 募集フェーズを外す＝Hidden（一般の利用者には見えない）
            await ExpectCancelled(e, calls, "NotVisible", "イベントが本人に見えなくなれば送らない");
        }
        {
            var (e, a, calls) = await PendingOne(); await using var _ = e;
            await e.Sql("DELETE FROM \"EventSpectators\" WHERE \"UserId\"={0}", a.User.Id);
            await ExpectCancelled(e, calls, "Recipient", "受信対象でなくなれば送らない");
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
        {
            var (e, _, calls) = await PendingOne(); await using var _ = e;
            await e.Sql("UPDATE \"EventPushDeliveries\" SET \"RuleVersion\"=99"); // ルールの版が食い違う配信
            await ExpectCancelled(e, calls, "Changed", "ルールの版が違う配信は取消す");
        }
        {
            // 期限：送信設定が無いまま期限（08:00）を過ぎれば Cancelled（遅れて送らない）。成功にはならない。
            var (e, _, calls) = await PendingOne(); await using var _ = e;
            e.Sender.Behavior = _ => PushSendOutcome.NotConfigured;
            for (var i = 1; i <= 20; i++) { e.Clock.Advance(TimeSpan.FromSeconds(60)); await Run(e); }
            e.Clock.Now = DateTimeOffset.Parse(T("08:00:01")); await Run(e);
            var row = (await Deliveries(e)).Single();
            Check(row.Status == "Cancelled" && row.Error == "Expired" && row.AcceptedAt is null && row.Attempts == 0, "期限（期日＋60分）を過ぎた配信は Cancelled（Expired）。NotConfigured の間は試行を消費しない");
            e.Sender.Behavior = _ => PushSendOutcome.Accepted; At(e, "08:30:00"); await Run(e);
            Check(e.Sender.Calls.All(c => true) && (await Deliveries(e)).Single().Status == "Cancelled", "期限後は送らない（受理にならない）");
        }
        {
            // 全体の送信ゲート：DisabledPushSender（VAPID未設定）の間は成功扱いにしない。
            await using var e = await Env.StartAsync();
            await SeedEventAsync(e, "evg", T("10:00:00"), T("09:00:00"), 1); await Spectator(e, "evg", "a");
            await Rule(e, "evg", "OpeningReminder", true); At(e, "07:00:00");
            var disabled = new DisabledPushSender();
            var w = e.NewWorker(disabled);
            await Run(e, w); At(e, "07:01:00"); await Run(e, w);
            var row = (await Deliveries(e)).Single();
            Check(row.Status == "Pending" && row.Error == "NotConfigured" && row.AcceptedAt is null && row.Attempts == 0 && e.Sender.Count == 0, "送信設定が無い（DisabledPushSender）間は Accepted にしない");
        }
    }

    // ---- 結果ごとの遷移（任意通知と同じ分類・バックオフ） ----
    static async Task OutcomesAsync()
    {
        {
            var (e, a, _) = await PendingOne("evh"); await using var _ = e;
            // PendingOne は NotConfigured の後。以降は Transient を繰り返す。
            e.Sender.Behavior = _ => PushSendOutcome.Transient;
            var row = (await Deliveries(e)).Single();
            e.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(row.Due); await Run(e);
            var t1 = (await Deliveries(e)).Single();
            Check(t1.Status == "Pending" && t1.Attempts == 1 && t1.Error == "Transient" && t1.Due == e.Clock.Unix + 60, "Transient：1回目は1分後");
            e.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(t1.Due); await Run(e);
            var t2 = (await Deliveries(e)).Single(); Check(t2.Attempts == 2 && t2.Due == e.Clock.Unix + 300, "2回目は5分後");
            e.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(t2.Due); await Run(e);
            var t3 = (await Deliveries(e)).Single(); Check(t3.Attempts == 3 && t3.Due == e.Clock.Unix + 900, "3回目は15分後");
            e.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(t3.Due); await Run(e);
            var t4 = (await Deliveries(e)).Single();
            Check(t4.Status == "Cancelled" && t4.Error == "RetryWindow" && t4.Attempts == 4 && t4.AcceptedAt is null, "4回目の失敗：次の予定（60分後）が期限以後なので打ち切り（Cancelled・RetryWindow）");
        }
        {
            var (e, _, _) = await PendingOne("evi"); await using var _ = e;
            e.Sender.Behavior = _ => PushSendOutcome.Permanent; At(e, "07:01:01"); await Run(e);
            var row = (await Deliveries(e)).Single();
            Check(row.Status == "Failed" && row.Error == "Permanent" && row.Attempts == 1, "Permanent：Failed（再試行しない）");
        }
        {
            var (e, a, _) = await PendingOne("evj"); await using var _ = e;
            e.Sender.Behavior = _ => PushSendOutcome.Gone; At(e, "07:01:01"); await Run(e);
            var row = (await Deliveries(e)).Single();
            Check(row.Status == "Failed" && row.Error == "Gone" && !await e.Db(d => d.PushDevices.AnyAsync(x => x.Id == a.DeviceId)), "Gone：Failed＋端末行を削除");
            var audit = await e.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == NotificationWorker.AuditGone).ToListAsync());
            Check(audit.Count == 1 && audit[0].EntityId == a.DeviceId && audit[0].ActorId == a.User.Id, "監査 PushDeviceGone は端末Idだけ");
        }
        {
            // 送信器が例外を投げても Transient として扱う
            var (e, _, _) = await PendingOne("evm"); await using var _ = e;
            e.Sender.Hook = _ => throw new InvalidOperationException("synthetic failure");
            At(e, "07:01:01"); await Run(e);
            var row = (await Deliveries(e)).Single();
            Check(row.Status == "Pending" && row.Error == "Transient" && row.Attempts == 1, "送信器の想定外の例外は再試行できる失敗として扱う");
        }
    }

    // ---- 並列ワーカーでも予約・配信は重複しない ----
    static async Task ConcurrencyAsync()
    {
        await using var e = await Env.StartAsync();
        await SeedEventAsync(e, "evw", T("10:00:00"), T("09:00:00"), 2);
        for (var i = 0; i < 5; i++) { var s = await Spectator(e, "evw", "s" + i); await e.AddDevice(s.User); }
        await Rule(e, "evw", "OpeningReminder", true); await Rule(e, "evw", "SongPreparation", true);
        At(e, "00:00:00"); await Run(e);
        At(e, "07:00:00");
        var workers = Enumerable.Range(0, 4).Select(_ => e.NewWorker()).ToArray();
        var done = await Task.WhenAll(workers.Select(w => w.RunOnceAsync(CancellationToken.None)));
        var rows = await Deliveries(e);
        Check(rows.Count == 10 && rows.Select(x => x.Id).Distinct().Count() == 10 && rows.All(x => x.Status == "Accepted") && done.Sum() == 10, "4つのワーカーが同時に動いても配信は10件（端末ごと1行）・各1回だけ受理");
        Check(e.Sender.Count == 10 && e.Sender.Calls.Select(c => c.Endpoint).Distinct().Count() == 10, "各端末へ1回だけ送る");
        var rs = await Reservations(e, "evw");
        Check(rs.Count == 3 && await e.Db(d => d.Set<NotificationScheduleState>().CountAsync()) == 1 && rs.Single(r => r.Id == "opening").Version == 2, "予約3件（開催1＋準備2）・予定の状態1行・版が重複して進まない");
        await Task.WhenAll(workers.Select(w => w.RunOnceAsync(CancellationToken.None)));
        Check((await Deliveries(e)).Count == 10 && e.Sender.Count == 10, "再度同時に動かしても増えない");
    }

    // ---- 決定的：同じ入力は同じ予約・同じ指紋 ----
    static async Task DeterministicAsync()
    {
        static async Task<string> Snapshot()
        {
            await using var e = await Env.StartAsync();
            await SeedEventAsync(e, "evz", T("10:00:00"), T("09:00:00"), 3);
            await Spectator(e, "evz", "a"); await Performer(e, "evz", 1, "p1");
            await Rule(e, "evz", "OpeningReminder", true); await Rule(e, "evz", "SongPreparation", true);
            At(e, "00:00:00"); await Run(e); At(e, "07:00:00"); await Run(e); At(e, "09:50:00"); await Run(e);
            var rs = await Reservations(e, "evz");
            var ds = await Deliveries(e);
            return string.Join("\n", rs.Select(r => string.Join("|", r.Id, r.Kind, r.PartId, r.Basis, r.PreviousPartId, r.ReferenceAt, r.DueAt, r.State, r.CancelReason, r.Version)))
                + "\n" + string.Join("\n", ds.Select(x => string.Join("|", x.EntryId, x.Kind, x.Status, x.Due, x.Expires, x.SourceFingerprint, x.RuleVersion)).OrderBy(x => x, StringComparer.Ordinal));
        }
        var first = await Snapshot(); var second = await Snapshot();
        Check(first == second && first.Length > 100, "同じ入力から同じ予約・同じ配信（指紋を含む。端末のIdは実行ごとに異なるため行の内容で並べて比較）になる");
    }

    // ---- 秘密・endpointを監査・ログ・保存列へ出さない ----
    static async Task LeakAsync()
    {
        var (e, a, _) = await PendingOne("evl"); await using var _ = e;
        e.Sender.Behavior = _ => PushSendOutcome.Accepted; At(e, "07:01:01"); await Run(e);
        var tokens = new[] { "fcm.googleapis.com", "synthetic-", "vapid", "BEGIN PRIVATE", a.Endpoint };
        var stored = await e.Db(async d =>
            string.Join("\n", (await d.Audits.AsNoTracking().Select(x => x.Id + "|" + x.ActorId + "|" + x.Action + "|" + x.EntityId).ToListAsync())
                .Concat((await d.Set<EventPushDelivery>().AsNoTracking().ToListAsync()).Select(x => string.Join("|", x.Id, x.EventId, x.EntryId, x.Kind, x.UserId, x.DeviceId, x.DeviceFingerprint, x.SourceFingerprint, x.Status, x.Claim, x.Error)))
                .Concat((await d.Set<NotificationReservation>().AsNoTracking().ToListAsync()).Select(x => string.Join("|", x.EventId, x.Id, x.Kind, x.PartId, x.Basis, x.PreviousPartId, x.State, x.CancelReason)))
                .Concat((await d.Set<NotificationScheduleState>().AsNoTracking().ToListAsync()).Select(x => x.EventId + "|" + x.Fingerprint))));
        Check((await Deliveries(e)).Single().Status == "Accepted" && stored.Length > 0, "（準備）受理まで進んだ");
        Check(tokens.All(t => !stored.Contains(t, StringComparison.OrdinalIgnoreCase)), "監査・配信・予約・予定の状態に endpoint・鍵・vapid が出ない");
        Check(tokens.All(t => !e.Logs.Text.Contains(t, StringComparison.OrdinalIgnoreCase)), "ログ（EFを含む全カテゴリ）に endpoint・鍵が出ない");
        Check(await e.Db(d => d.Audits.CountAsync(x => x.Action.StartsWith("Notification") || x.Action.StartsWith("EventPushDelivery"))) == 0, "予約・配信は監査行を増やさない");
    }
}
