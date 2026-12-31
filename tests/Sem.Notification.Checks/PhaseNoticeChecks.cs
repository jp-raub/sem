using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// フェーズの変更通知（QNT37・38）の検査：適用直後に既存イベントから通知が出ない（行が無い＝現在の状態を黙って記録）、非表示・下書きは送らない、
/// 作成直後のイベントを送信側が見る前に公開しても「公開」が抜けない、募集開始が公開より優先、募集終了、手動の切り替えは10分で1通にまとめ元に戻したら送らない、
/// 自動の切り替えはその周期に送る、再実行・再起動しても二重に送らない、宛先は有効でメール確認済みの全登録ユーザー（管理者を含む）。合成データ・一時SQLiteだけ。
/// </summary>
static class PhaseNoticeChecks
{
    const string Start = "2026-10-26T12:00:00Z";

    public static async Task RunAsync()
    {
        DecideRules();
        await ExistingEventsSilentAsync();
        await NewEventPublishedBeforeFirstLookAsync();
        await RegistrationPriorityAndCloseAsync();
        await ManualDebounceAsync();
        await ManualBatchedAndAutoImmediateAsync();
    }

    static void DecideRules()
    {
        const string H = EventPhaseNotices.ClassHidden, R = EventPhaseNotices.ClassRegistration, O = EventPhaseNotices.ClassOther;
        Check(EventPhaseNotices.Decide(H, "h", R, "r", false) == EventPhaseNotices.RegistrationOpen, "（種類）非表示→募集：未公開でも募集開始が優先");
        Check(EventPhaseNotices.Decide(O, "v", R, "r", true) == EventPhaseNotices.RegistrationOpen, "（種類）閲覧→募集＝募集開始");
        Check(EventPhaseNotices.Decide(R, "r", O, "v", true) == EventPhaseNotices.RegistrationClosed, "（種類）募集→閲覧＝募集終了");
        Check(EventPhaseNotices.Decide(R, "r", H, "h", true) is null, "（種類）現在が非表示なら送らない");
        Check(EventPhaseNotices.Decide(H, "h", O, "v", false) == EventPhaseNotices.Published, "（種類）未公開の非表示→見える＝公開");
        Check(EventPhaseNotices.Decide(H, "h", O, "v", true) == EventPhaseNotices.PhaseChange, "（種類）公開済みの非表示→見える＝フェーズの変更（公開は1回だけ）");
        Check(EventPhaseNotices.Decide(R, "r1", R, "r2", true) == EventPhaseNotices.PhaseChange, "（種類）募集→別の募集＝フェーズの変更");
        Check(EventPhaseNotices.Decide(O, "v", O, "v", true) is null, "（種類）変わらなければ送らない");
    }

    static string Iso(DateTimeOffset t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    /// <summary>Hidden・View・募集（回数制限あり）の3フェーズのイベント。手動なら activeId を有効にする。notice=true なら作成時と同じ行（非表示・未公開）も足す。</summary>
    static Task SeedPhaseEvent(Env e, string id, string scheduled, DateTimeOffset? regFrom, DateTimeOffset? regTo, bool manual = false, string? active = null, bool notice = false) =>
        e.Db(async d =>
        {
            d.SessionEvents.Add(new SessionEvent
            {
                Id = id, Title = "合成" + id, Location = "会場", Icon = "🎵", ScheduledDate = scheduled, PhaseKind = "Hidden", ManualPhaseOverride = manual, ImportHistoryKnown = true,
                CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1, DefaultPrepSeconds = 600, RoundStarts = false,
                Phases =
                [
                    new() { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "非表示", SortOrder = 0, IsActive = manual ? active is null or "hidden" : true },
                    new() { Id = id + ":view", EventId = id, Kind = "View", Name = "閲覧", SortOrder = 1, IsActive = manual && active == "view" },
                    new() { Id = id + ":reg", EventId = id, Kind = "Custom", Name = "募集", MaxPicks = 3, SortOrder = 2, IsActive = manual && active == "reg",
                        ActivateAt = regFrom is { } f ? Iso(f) : null, DeactivateAt = regTo is { } t ? Iso(t) : null }
                ]
            });
            if (notice) d.EventPhaseNotices.Add(EventPhaseNotices.ForNew(id, e.Clock.Unix));
            await d.SaveChangesAsync();
        });

    static async Task SetActive(Env e, string id, string active)
    {
        await e.Sql("UPDATE Phases SET IsActive=0 WHERE EventId={0}", id);
        await e.Sql("UPDATE Phases SET IsActive=1 WHERE Id={0}", id + ":" + active);
    }

    static Task<List<Message>> Msgs(Env e, string title) => e.Db(d => d.Messages.AsNoTracking().Where(m => m.Title.Contains(title)).OrderBy(m => m.UserId).ToListAsync());
    static Task<int> AllMsgs(Env e) => e.Db(d => d.Messages.CountAsync());

    static async Task ExistingEventsSilentAsync()
    {
        await using var e = await Env.StartAsync();
        var now = e.Clock.Now;
        // 適用前から存在したイベント：公開済み（閲覧）・非表示・募集中。どれも行が無い。
        await SeedPhaseEvent(e, "pubd", Iso(now.AddDays(-1)), null, null);
        await SeedPhaseEvent(e, "draft", Iso(now.AddDays(10)), null, null);
        await SeedPhaseEvent(e, "openr", Iso(now.AddDays(10)), now.AddHours(-1), now.AddHours(5));
        var worker = e.NewWorker();
        await worker.RunOnceAsync(CancellationToken.None);
        Check(await AllMsgs(e) == 0, "（適用直後）既存イベントの状態を記録するだけで、通知は1件も出ない");
        var rows = await e.Db(d => d.EventPhaseNotices.AsNoTracking().ToListAsync());
        Check(rows.Count == 4, "（適用直後）行が無かったイベント（合成の共通イベントを含む4件）に行を作る");
        Check(rows.Single(r => r.EventId == "pubd").Published && !rows.Single(r => r.EventId == "draft").Published && rows.Single(r => r.EventId == "openr") is { Published: true, ObservedClass: "Registration" }, "（適用直後）公開済みか・区分を現在の状態から記録");
        await worker.RunOnceAsync(CancellationToken.None); e.Clock.Advance(TimeSpan.FromMinutes(30)); await worker.RunOnceAsync(CancellationToken.None);
        Check(await AllMsgs(e) == 0, "（適用直後）その後も、状態が変わらなければ通知は出ない");
        Check(await Msgs(e, "合成draft") is { Count: 0 }, "（下書き）非表示のままのイベントは送らない");
    }

    static async Task NewEventPublishedBeforeFirstLookAsync()
    {
        await using var e = await Env.StartAsync();
        var now = e.Clock.Now; var worker = e.NewWorker();
        var off = await e.SeedUser("off"); var unconfirmed = await e.SeedUser("unc");
        await e.Db(async d => { (await d.Users.SingleAsync(u => u.Id == off.Id)).Enabled = false; (await d.Users.SingleAsync(u => u.Id == unconfirmed.Id)).EmailConfirmed = false; await d.SaveChangesAsync(); });
        var pushUser = await e.SeedUser("push"); await e.AddDevice(pushUser);
        await SeedPhaseEvent(e, "newev", Iso(now.AddHours(2)), null, null, notice: true); // 作成時と同じ行つき。送信側はまだ見ていない
        e.Clock.Advance(TimeSpan.FromHours(3)); // 開始時刻を過ぎる＝自動で閲覧へ（公開）
        await worker.RunOnceAsync(CancellationToken.None);
        var m = await Msgs(e, "合成newev");
        var users = await e.Db(d => d.Users.AsNoTracking().Where(u => u.Enabled && u.EmailConfirmed).Select(u => u.Id).ToListAsync());
        Check(m.Count == users.Count && m.Select(x => x.UserId).Order(StringComparer.Ordinal).SequenceEqual(users.Order(StringComparer.Ordinal)) && m.All(x => x.Title.Contains("公開")), "（⑤）送信側が見る前に公開しても、公開の通知が全登録ユーザーへ届く");
        Check(m.Any(x => x.UserId == e.Admin.Id) && !m.Any(x => x.UserId == off.Id || x.UserId == unconfirmed.Id), "（宛先）管理者を含み、無効・メール未確認の人には送らない");
        Check(!m.Any(x => x.Body.Contains("@") || x.Body.Contains("http")), "（本文）メール・URLを載せない");
        var push = await e.Db(d => d.NoticeDeliveries.AsNoTracking().Where(x => x.Kind == "event-published").ToListAsync());
        Check(push.Any(x => x.UserId == pushUser.Id && x.Channel == "Push") && !push.Any(x => x.UserId == pushUser.Id && x.Channel == "Mail"), "（配信）端末のある人はPush初期オン・メールなし");
        // 二重送信なし：同じ周期の再実行・新しいワーカー（再起動）・時間が進んでも増えない。
        var before = await AllMsgs(e);
        await worker.RunOnceAsync(CancellationToken.None); await e.NewWorker().RunOnceAsync(CancellationToken.None);
        e.Clock.Advance(TimeSpan.FromHours(1)); await e.NewWorker().RunOnceAsync(CancellationToken.None);
        Check(await AllMsgs(e) == before, "（再起動）再実行・別のワーカーでも二重に送らない");
        Check(await e.Db(d => d.EventPhaseNotices.AsNoTracking().SingleAsync(n => n.EventId == "newev")) is { Published: true, ObservedClass: "Other" }, "（状態）公開済みになる");
    }

    static async Task RegistrationPriorityAndCloseAsync()
    {
        await using var e = await Env.StartAsync();
        var now = e.Clock.Now; var worker = e.NewWorker();
        // 開始は2時間半後。募集は1時間後から3時間後まで（終わると開始を過ぎているので閲覧へ）。作成直後の行（非表示・未公開）つき。
        await SeedPhaseEvent(e, "reg", Iso(now.AddHours(2).AddMinutes(30)), now.AddHours(1), now.AddHours(3), notice: true);
        await worker.RunOnceAsync(CancellationToken.None);
        Check((await Msgs(e, "合成reg")).Count == 0, "（募集）募集の前は送らない（非表示のまま）");
        e.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1)); await worker.RunOnceAsync(CancellationToken.None);
        var open = await Msgs(e, "合成reg");
        Check(open.Count == await e.Db(d => d.Users.CountAsync(u => u.Enabled && u.EmailConfirmed)) && open.All(x => x.Title.Contains("募集が始まりました")), "（優先）公開と募集開始が同時なら、募集開始の1通だけ");
        e.Clock.Advance(TimeSpan.FromHours(2)); await worker.RunOnceAsync(CancellationToken.None);
        var all = await Msgs(e, "合成reg");
        Check(all.Count(x => x.Title.Contains("募集が終わりました")) == open.Count && all.Count == open.Count * 2, "（募集終了）募集が終わったら1通");
        Check(await e.Db(d => d.EventPhaseNotices.AsNoTracking().SingleAsync(n => n.EventId == "reg")) is { Published: true, ObservedClass: "Other", PendingAt: null }, "（状態）閲覧へ移って記録される");
    }

    static async Task ManualDebounceAsync()
    {
        await using var e = await Env.StartAsync();
        var now = e.Clock.Now; var worker = e.NewWorker();
        await SeedPhaseEvent(e, "man", Iso(now.AddDays(1)), null, null, manual: true, active: "view", notice: false);
        await worker.RunOnceAsync(CancellationToken.None); // 記録（閲覧・公開済み）
        Check((await Msgs(e, "合成man")).Count == 0 && await e.Db(d => d.EventPhaseNotices.AsNoTracking().SingleAsync(n => n.EventId == "man")) is { ObservedClass: "Other", Published: true }, "（手動）最初は記録だけ");
        await SetActive(e, "man", "reg"); await worker.RunOnceAsync(CancellationToken.None);
        Check((await Msgs(e, "合成man")).Count == 0 && (await e.Db(d => d.EventPhaseNotices.AsNoTracking().SingleAsync(n => n.EventId == "man"))).PendingAt is not null, "（手動）切り替えた直後は送らず待つ");
        e.Clock.Advance(TimeSpan.FromSeconds(300)); await SetActive(e, "man", "view"); await worker.RunOnceAsync(CancellationToken.None); // 元に戻した
        e.Clock.Advance(TimeSpan.FromSeconds(EventPhaseNotices.DelaySeconds - 1)); await worker.RunOnceAsync(CancellationToken.None);
        Check((await Msgs(e, "合成man")).Count == 0, "（手動）最後の切り替えから10分たつ前は送らない（待ちは延びる）");
        e.Clock.Advance(TimeSpan.FromSeconds(1)); await worker.RunOnceAsync(CancellationToken.None);
        Check((await Msgs(e, "合成man")).Count == 0 && (await e.Db(d => d.EventPhaseNotices.AsNoTracking().SingleAsync(n => n.EventId == "man"))).PendingAt is null, "（手動）元に戻したら送らず、待ちを消す");
    }

    static async Task ManualBatchedAndAutoImmediateAsync()
    {
        await using var e = await Env.StartAsync();
        var now = e.Clock.Now; var worker = e.NewWorker();
        await SeedPhaseEvent(e, "mb", Iso(now.AddDays(1)), null, null, manual: true, active: "view");
        await worker.RunOnceAsync(CancellationToken.None);
        await SetActive(e, "mb", "reg"); await worker.RunOnceAsync(CancellationToken.None);
        e.Clock.Advance(TimeSpan.FromSeconds(100)); await SetActive(e, "mb", "hidden"); await worker.RunOnceAsync(CancellationToken.None);
        e.Clock.Advance(TimeSpan.FromSeconds(100)); await SetActive(e, "mb", "reg"); await worker.RunOnceAsync(CancellationToken.None);
        e.Clock.Advance(TimeSpan.FromSeconds(EventPhaseNotices.DelaySeconds)); await worker.RunOnceAsync(CancellationToken.None);
        var m = await Msgs(e, "合成mb");
        var users = await e.Db(d => d.Users.CountAsync(u => u.Enabled && u.EmailConfirmed));
        Check(m.Count == users && m.All(x => x.Title.Contains("募集が始まりました")), "（手動）続けた切り替えは最後から10分で1通にまとめる（閲覧→募集＝募集開始）");
        await worker.RunOnceAsync(CancellationToken.None); await e.NewWorker().RunOnceAsync(CancellationToken.None);
        Check((await Msgs(e, "合成mb")).Count == users, "（手動）まとめた通知も再実行・再起動で増えない");
        // 自動の切り替えはまとめず、見つけた周期にすぐ送る。
        await SeedPhaseEvent(e, "au", Iso(now.AddHours(20)), e.Clock.Now.AddHours(1), e.Clock.Now.AddHours(2));
        await worker.RunOnceAsync(CancellationToken.None); // 非表示として記録
        e.Clock.Advance(TimeSpan.FromMinutes(61)); await worker.RunOnceAsync(CancellationToken.None);
        Check((await Msgs(e, "合成au")).Count == users && (await Msgs(e, "合成au")).All(x => x.Title.Contains("募集が始まりました")), "（自動）募集が始まったら、10分待たずにその周期に送る");
        e.Clock.Advance(TimeSpan.FromMinutes(60)); await worker.RunOnceAsync(CancellationToken.None); // 募集が終わる＝非表示へ（送らない）
        Check((await Msgs(e, "合成au")).Count == users, "（自動）非表示へ戻るだけなら送らない");
    }
}
