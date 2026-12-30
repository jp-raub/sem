using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 申込み・解除メールの集約（QNT32〜35。メールだけ。受信箱とPushは操作ごと）。<see cref="BusinessMailOutbox"/> が積んだ送信待ちの行は、同じイベント・本人・グループ（本人／代理）の最後の操作から5分
/// （最初の操作から10分を上限）たってから送る予定（Due）になる。期日が来た行を送る直前に、<see cref="RunAsync"/> が同じグループの行を1通にまとめる：
/// 枠（<c>SlotIds</c>）ごとに、グループ内の最初の操作と最後の操作が同じ種類ならその種類（登録／解除）を残し、違えば打ち消し合ったものとして載せない（最後の状態だけ。QNT34）。
/// 残った登録と解除は、それぞれ最後の行（残す行）の本文を書き換えて送る（登録と解除が両方残るときは2通）。残さない行は <c>Cancelled</c>（<c>Merged</c>）、載せる内容がなくなった行は <c>Cancelled</c>（<c>NoNet</c>）。
/// 回答の更新（代理）は最後の1件だけ残す。枠を持たない古い行は集約せず、そのまま送る。BEGIN IMMEDIATE の1トランザクションで、同じ処理を2回呼んでも結果は変わらない。
/// </summary>
public static class BusinessMailAggregation
{
    const string Pending = "Pending", Cancelled = "Cancelled";

    /// <summary>
    /// 新しい通知の送信予定（Unix秒）を決める。同じイベント・本人・グループで送信待ち（Pending）の通知があれば、その予定も同じ時刻へ延ばす（最後の操作から5分。最初の操作から10分を上限）。
    /// 呼び出し側のトランザクション内で呼ぶ。送信待ちの本文は保護されているため、グループは復号して判定する（通常は0〜数件）。
    /// </summary>
    internal static async Task<long> ExtendGroupAsync(ApplicationDbContext db, IDataProtector protector, string eventId, string userId, bool proxyGroup, long nowUnix, CancellationToken ct)
    {
        var pending = await db.BusinessNotifications.AsNoTracking().Where(d => d.EventId == eventId && d.UserId == userId && d.Status == "Pending").ToListAsync(ct);
        var mine = pending.Where(d => BusinessMailOutbox.Open(protector, d.ProtectedPayload) is { } p && BusinessMailOutbox.IsProxyGroup(d.Kind, p) == proxyGroup).ToList();
        var first = mine.Count == 0 ? nowUnix : Math.Min(nowUnix, mine.Min(d => BusinessMailOutbox.CreatedUnix(d.CreatedAt)));
        var due = Math.Min(nowUnix + BusinessMailOutbox.AggregateWaitSeconds, first + BusinessMailOutbox.AggregateCapSeconds);
        if (mine.Count > 0)
        {
            var ids = mine.Select(d => d.Id).ToArray();
            await db.BusinessNotifications.Where(d => ids.Contains(d.Id) && d.Status == "Pending").ExecuteUpdateAsync(u => u.SetProperty(d => d.Due, due), ct);
        }
        return due;
    }

    public static async Task<int> RunAsync(IServiceScopeFactory scopes, TimeProvider clock, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var protector = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector(BusinessMailOutbox.ProtectorPurpose);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var keys = await db.BusinessNotifications.AsNoTracking().Where(d => d.Status == Pending && d.Due <= now).Select(d => new { d.EventId, d.UserId }).Distinct().Take(100).ToListAsync(ct);
        var merged = 0;
        foreach (var key in keys)
        {
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
                await using var tx = await db.Database.UseTransactionAsync(transaction, ct);
                try { merged += await MergeAsync(db, protector, key.EventId, key.UserId, now, ct); await transaction.CommitAsync(ct); }
                catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException) { await transaction.RollbackAsync(ct); }
            }
            finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
        }
        return merged;
    }

    sealed record Item(BusinessNotification Row, BusinessMailOutbox.Payload Payload);

    static async Task<int> MergeAsync(ApplicationDbContext db, IDataProtector protector, string eventId, string userId, long now, CancellationToken ct)
    {
        var rows = await db.BusinessNotifications.AsNoTracking().Where(d => d.EventId == eventId && d.UserId == userId && d.Status == Pending && d.Due <= now).ToListAsync(ct);
        var items = rows.Select(r => BusinessMailOutbox.Open(protector, r.ProtectedPayload) is { } p ? new Item(r, p) : null).OfType<Item>()
            .OrderBy(i => i.Row.CreatedAt, StringComparer.Ordinal).ThenBy(i => i.Row.Id, StringComparer.Ordinal).ToList();
        var changed = 0;
        foreach (var group in items.GroupBy(i => BusinessMailOutbox.IsProxyGroup(i.Row.Kind, i.Payload)))
        {
            var list = group.ToList();
            // 本人の操作の分は、送る時点の設定（実効値。QNT35）でメールがオフなら送らない。作成時でなく送る時点で決めるのは、
            // 「申込み（オン）→設定をオフ→解除」のとき、解除が載らず「確定した」メールだけが届いて実際の状態と食い違うのを避けるため（QNT34：最後の状態だけを載せる）。
            // 代理の操作は本人確認の通知を必須にしているので対象外。端末がない間はオフにしていてもメールが必須（実効値）。
            if (!group.Key && !(await NoticeDeliveryPlanner.WantedAsync(db, "registration", userId, ct)).Mail)
            {
                foreach (var i in list) changed += await CancelAsync(db, i.Row.Id, "MailOff", ct);
                continue;
            }
            if (list.Count < 2) continue;
            // 回答の更新：最後の1件だけ。
            var answers = list.Where(i => i.Row.Kind == BusinessMailOutbox.Answers).ToList();
            for (var n = 0; n < answers.Count - 1; n++) changed += await CancelAsync(db, answers[n].Row.Id, "Merged", ct);
            // 登録・解除：枠を持つ行だけを正味で比べる。
            var netable = list.Where(i => i.Row.Kind is BusinessMailOutbox.Register or BusinessMailOutbox.Release && i.Payload.SlotIds is { Length: > 0 }).ToList();
            if (netable.Count < 2) continue;
            var firstKind = new Dictionary<string, string>(StringComparer.Ordinal); var lastKind = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var i in netable)
                foreach (var slot in i.Payload.SlotIds!) { firstKind.TryAdd(slot, i.Row.Kind); lastKind[slot] = i.Row.Kind; }
            string[] Net(string kind) => firstKind.Where(kv => kv.Value == kind && lastKind[kv.Key] == kind).Select(kv => kv.Key).Order(StringComparer.Ordinal).ToArray();
            foreach (var kind in new[] { BusinessMailOutbox.Register, BusinessMailOutbox.Release })
            {
                var ofKind = netable.Where(i => i.Row.Kind == kind).ToList();
                if (ofKind.Count == 0) continue;
                var leader = ofKind[^1]; var net = Net(kind);
                foreach (var other in netable.Where(i => i.Row.Kind != kind || i != leader).Where(i => i.Row.Kind == kind)) changed += await CancelAsync(db, other.Row.Id, "Merged", ct);
                if (net.Length == 0) { changed += await CancelAsync(db, leader.Row.Id, "NoNet", ct); continue; }
                if (net.SequenceEqual(leader.Payload.SlotIds!.Order(StringComparer.Ordinal), StringComparer.Ordinal)) continue; // 本文は変わらない
                var (songs, more) = await BusinessMailOutbox.SongLinesAsync(db, eventId, net, ct);
                var next = leader.Payload with { Songs = songs, More = more, SlotIds = net };
                var protectedPayload = protector.Protect(JsonSerializer.Serialize(next));
                changed += await db.BusinessNotifications.Where(d => d.Id == leader.Row.Id && d.Status == Pending).ExecuteUpdateAsync(u => u.SetProperty(d => d.ProtectedPayload, protectedPayload), ct);
            }
        }
        return changed;
    }

    static Task<int> CancelAsync(ApplicationDbContext db, string id, string reason, CancellationToken ct) =>
        db.BusinessNotifications.Where(d => d.Id == id && d.Status == Pending).ExecuteUpdateAsync(u => u.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, reason), ct);
}
