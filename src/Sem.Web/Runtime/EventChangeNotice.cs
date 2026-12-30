using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 日時・会場の変更通知（QNT27・29・30・31）。概要の保存（<see cref="EventOverviewEditService"/>）が、開催日・開場日時・会場の変更を同じトランザクションで <c>EventChangeNotices</c>（イベントごとに最大1行）へ記録する。
/// 行は最初の変更の直前の値（Base*）と最後に変えた時刻（LastChangedAt）を持ち、続けて直しても変更前は最初の値のまま、時刻だけが進む。
/// 最後の変更から <see cref="DelaySeconds"/>（10分）たつと <see cref="RunAsync"/> が1通にまとめて送る：現在値が変更前と同じ（元に戻した）なら送らずに行だけ消す。
/// 宛先は参加が確定している参加者（<c>Participations</c>）と観覧者（<c>EventSpectators</c>）だけ（キャンセル待ち・管理者には送らない）。本文に変更前後の日時・会場を載せる（日本時間）。
/// 送るのは受信箱（<c>Messages</c>）だけで、メール・Pushは種類ごとの設定（QNT36）へ接続してから足す。メールアドレス・個人情報は載せない。時刻は <see cref="TimeProvider"/> だけ。
/// </summary>
public static class EventChangeNotices
{
    public const int DelaySeconds = 600, BatchMax = 20;
    public const string Kind = "EventChange";
    static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    /// <summary>変更を記録する（呼び出し側のトランザクション内）。行が無ければ追加して 1、あれば時刻だけ更新して 0 を返す（<c>SaveChanges</c> が数える行数）。</summary>
    public static async Task<int> RecordAsync(ApplicationDbContext db, string eventId, string baseDate, string? baseOpens, string baseLocation, long nowUnix, CancellationToken ct)
    {
        if (await db.EventChangeNotices.AnyAsync(n => n.EventId == eventId, ct))
        {
            await db.EventChangeNotices.Where(n => n.EventId == eventId).ExecuteUpdateAsync(u => u.SetProperty(n => n.LastChangedAt, nowUnix), ct);
            return 0;
        }
        db.EventChangeNotices.Add(new EventChangeNotice { EventId = eventId, BaseScheduledDate = baseDate, BaseOpensAt = baseOpens, BaseLocation = baseLocation, LastChangedAt = nowUnix });
        return 1;
    }

    static bool Same(string? a, string? b) => (EventListReader.Instant(a), EventListReader.Instant(b)) is ({ } x, { } y) ? x == y : a == b;

    static string Day(string? value)
    {
        if (EventListReader.Instant(value) is not { } t) return "未設定";
        var j = t.ToOffset(Jst);
        return j.ToString("yyyy年M月d日", CultureInfo.InvariantCulture) + "（" + "日月火水木金土"[(int)j.DayOfWeek] + "）" + j.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    static string Place(string value) => value.Length == 0 ? "未設定" : value;

    /// <summary>件名・本文（固定の日本語＋イベント名＋変更前後の日時・会場）。変わった項目だけを載せる。</summary>
    public static (string Title, string Body) Compose(string eventTitle, EventChangeNotice before, SessionEvent now)
    {
        var lines = new List<string>();
        if (!Same(before.BaseScheduledDate, now.ScheduledDate)) lines.Add("開催日時：" + Day(before.BaseScheduledDate) + " → " + Day(now.ScheduledDate));
        if (!Same(before.BaseOpensAt, now.OpensAt)) lines.Add("開場日時：" + Day(before.BaseOpensAt) + " → " + Day(now.OpensAt));
        if (before.BaseLocation != now.Location) lines.Add("会場：" + Place(before.BaseLocation) + " → " + Place(now.Location));
        var name = eventTitle.Length > 100 ? eventTitle[..100] : eventTitle;
        return ("「" + name + "」の日時・会場が変更されました", "参加しているイベントの内容が変更されました。\n" + string.Join("\n", lines) + "\n詳しくはイベントページで確認してください。");
    }

    /// <summary>1周期の処理。期限が来た行ごとに1トランザクション（BEGIN IMMEDIATE）で、比較→受信箱へ追加→行の削除。戻り値は処理した行数。</summary>
    public static async Task<int> RunAsync(IServiceScopeFactory scopes, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        List<string> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            due = await db.EventChangeNotices.AsNoTracking().Where(n => n.LastChangedAt <= now - DelaySeconds).OrderBy(n => n.LastChangedAt).Select(n => n.EventId).Take(BatchMax).ToListAsync(ct);
        }
        var done = 0;
        foreach (var eventId in due)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
                await using var tx = await db.Database.UseTransactionAsync(transaction, ct);
                try { if (await CoreAsync(db, eventId, now, ct)) done++; await transaction.CommitAsync(ct); }
                catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException) { await transaction.RollbackAsync(ct); }
            }
            finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
        }
        return done;
    }

    static async Task<bool> CoreAsync(ApplicationDbContext db, string eventId, long now, CancellationToken ct)
    {
        var row = await db.EventChangeNotices.AsNoTracking().SingleOrDefaultAsync(n => n.EventId == eventId, ct);
        if (row is null || row.LastChangedAt > now - DelaySeconds) return false; // 待たされている間に別ワーカーが送った／さらに変更された
        var e = await db.SessionEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is not null && (!Same(row.BaseScheduledDate, e.ScheduledDate) || !Same(row.BaseOpensAt, e.OpensAt) || row.BaseLocation != e.Location))
        {
            var users = await db.Participations.AsNoTracking().Where(p => p.EventId == eventId).Select(p => p.UserId)
                .Union(db.EventSpectators.AsNoTracking().Where(s => s.EventId == eventId).Select(s => s.UserId)).ToListAsync(ct);
            var recipients = await db.Users.AsNoTracking().Where(u => u.Enabled && users.Contains(u.Id)).Select(u => u.Id).ToListAsync(ct);
            var (title, body) = Compose(e.Title, row, e);
            for (var i = 0; i < recipients.Count; i += InboxNotifications.RecipientMax)
            {
                var chunk = recipients.Skip(i).Take(InboxNotifications.RecipientMax).ToList();
                await InboxNotifications.AddAsync(db, Kind, eventId + ":" + row.LastChangedAt, chunk, title, body, now, ct);
                await NoticeDeliveryPlanner.AdmitAsync(db, "event-change", Kind, eventId + ":" + row.LastChangedAt, chunk, now, null, ct); // Push（本人の種類ごとの設定がオンの人・端末のある人だけ）
            }
        }
        await db.EventChangeNotices.Where(n => n.EventId == eventId && n.LastChangedAt == row.LastChangedAt).ExecuteDeleteAsync(ct);
        return true;
    }
}
