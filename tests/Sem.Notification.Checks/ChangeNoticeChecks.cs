using Microsoft.EntityFrameworkCore;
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
}
