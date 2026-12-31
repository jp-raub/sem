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
        // 観覧・取り消し申請の受付（RegistrationMailItems）は本人のグループだけ。送信待ちの宛先・本文は復号せず、時刻だけで見る。
        var items = proxyGroup ? [] : await db.RegistrationMailItems.AsNoTracking().Where(d => d.EventId == eventId && d.UserId == userId && d.Status == "Pending").ToListAsync(ct);
        var created = mine.Select(d => BusinessMailOutbox.CreatedUnix(d.CreatedAt)).Concat(items.Select(d => BusinessMailOutbox.CreatedUnix(d.CreatedAt))).ToList();
        var first = created.Count == 0 ? nowUnix : Math.Min(nowUnix, created.Min());
        var due = Math.Min(nowUnix + BusinessMailOutbox.AggregateWaitSeconds, first + BusinessMailOutbox.AggregateCapSeconds);
        if (mine.Count > 0)
        {
            var ids = mine.Select(d => d.Id).ToArray();
            await db.BusinessNotifications.Where(d => ids.Contains(d.Id) && d.Status == "Pending").ExecuteUpdateAsync(u => u.SetProperty(d => d.Due, due), ct);
        }
        if (items.Count > 0)
        {
            var ids = items.Select(d => d.Id).ToArray();
            await db.RegistrationMailItems.Where(d => ids.Contains(d.Id) && d.Status == "Pending").ExecuteUpdateAsync(u => u.SetProperty(d => d.Due, due), ct);
        }
        return due;
    }

    public static async Task<int> RunAsync(IServiceScopeFactory scopes, TimeProvider clock, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var protector = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector(BusinessMailOutbox.ProtectorPurpose);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var keys = (await db.BusinessNotifications.AsNoTracking().Where(d => d.Status == Pending && d.Due <= now).Select(d => new { d.EventId, d.UserId }).Distinct().Take(100).ToListAsync(ct))
            .Concat(await db.RegistrationMailItems.AsNoTracking().Where(d => d.Status == Pending && d.Due <= now).Select(d => new { d.EventId, d.UserId }).Distinct().Take(100).ToListAsync(ct)).Distinct().ToList();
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
        return changed + await FoldItemsAsync(db, protector, eventId, userId, now, ct);
    }

    // 観覧・取り消し申請の受付（RegistrationMailItems）を、BusinessNotifications に残った送信待ちと合わせて1通にする（QNT32〜35。決定：グループは1通）。
    // 観覧の状態は最初と最後だけを比べ（最初が確定／キャンセル待ち＝以前は「なし」、最初が取り消し＝以前は「あり」）、同じなら打ち消し合ったものとして送らない（QNT34）。取り消し申請の受付は最後の1件だけ残す。
    // 残ったもの（本人グループの BusinessNotifications の登録・解除と、本表）は、残す1通（登録＞解除＞最後の本表の行）の本文の末尾へ要点を足し、ほかは Merged で取り消す。
    static async Task<int> FoldItemsAsync(ApplicationDbContext db, IDataProtector protector, string eventId, string userId, long now, CancellationToken ct)
    {
        var items = await db.RegistrationMailItems.AsNoTracking().Where(d => d.EventId == eventId && d.UserId == userId && d.Status == Pending && d.Due <= now)
            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).ToListAsync(ct);
        var changed = 0;
        if (items.Count > 0 && !(await NoticeDeliveryPlanner.WantedAsync(db, "registration", userId, ct)).Mail) // 送る時点の設定（QNT35）
        {
            foreach (var i in items) changed += await CancelItemAsync(db, i.Id, "MailOff", ct);
            return changed;
        }
        var kept = new List<RegistrationMailItem>();
        var spectator = items.Where(i => i.Kind != RegistrationMailItems.ReleaseRequested).ToList();
        if (spectator.Count > 0)
        {
            static string Before(string kind) => kind == RegistrationMailItems.SpectatorReleased ? "in" : "none";
            static string After(string kind) => kind switch { RegistrationMailItems.SpectatorConfirmed => "in", RegistrationMailItems.SpectatorWaiting => "wait", _ => "none" };
            var net = Before(spectator[0].Kind) != After(spectator[^1].Kind);
            foreach (var i in spectator.Take(spectator.Count - 1)) changed += await CancelItemAsync(db, i.Id, "Merged", ct);
            if (net) kept.Add(spectator[^1]); else changed += await CancelItemAsync(db, spectator[^1].Id, "NoNet", ct);
        }
        var requests = items.Where(i => i.Kind == RegistrationMailItems.ReleaseRequested).ToList();
        if (requests.Count > 0)
        {
            foreach (var i in requests.Take(requests.Count - 1)) changed += await CancelItemAsync(db, i.Id, "Merged", ct);
            kept.Add(requests[^1]);
        }
        var business = (await db.BusinessNotifications.AsNoTracking().Where(d => d.EventId == eventId && d.UserId == userId && d.Status == Pending && d.Due <= now
                && (d.Kind == BusinessMailOutbox.Register || d.Kind == BusinessMailOutbox.Release)).OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).ToListAsync(ct))
            .Select(r => BusinessMailOutbox.Open(protector, r.ProtectedPayload) is { } p && !BusinessMailOutbox.IsProxyGroup(r.Kind, p) ? new Item(r, p) : null).OfType<Item>().ToList();
        if (business.Count + kept.Count < 2) return changed;
        var lines = new List<string>();
        string Songs(Item i) => i.Payload.Songs is { Length: > 0 } s ? "：" + string.Join(" / ", s) : "";
        var leaderBusiness = business.LastOrDefault(i => i.Row.Kind == BusinessMailOutbox.Register) ?? business.LastOrDefault();
        RegistrationMailItem? leaderItem = leaderBusiness is null ? kept[^1] : null;
        foreach (var i in business.Where(i => i != leaderBusiness))
        {
            lines.Add(Cut((i.Row.Kind == BusinessMailOutbox.Release ? "演奏登録を解除しました" : "演奏登録を受け付けました") + Songs(i)));
            changed += await CancelAsync(db, i.Row.Id, "Merged", ct);
        }
        foreach (var i in kept.Where(i => i != leaderItem))
        {
            lines.Add(RegistrationMailItems.Line(i.Kind));
            changed += await CancelItemAsync(db, i.Id, "Merged", ct);
        }
        if (lines.Count == 0) return changed;
        var extra = lines.Take(20).ToArray();
        if (leaderBusiness is not null)
        {
            var next = protector.Protect(JsonSerializer.Serialize(leaderBusiness.Payload with { Extra = extra }));
            changed += await db.BusinessNotifications.Where(d => d.Id == leaderBusiness.Row.Id && d.Status == Pending).ExecuteUpdateAsync(u => u.SetProperty(d => d.ProtectedPayload, next), ct);
        }
        else if (BusinessMailOutbox.Open(protector, leaderItem!.ProtectedPayload) is { } payload)
        {
            var next = protector.Protect(JsonSerializer.Serialize(payload with { Extra = extra }));
            changed += await db.RegistrationMailItems.Where(d => d.Id == leaderItem.Id && d.Status == Pending).ExecuteUpdateAsync(u => u.SetProperty(d => d.ProtectedPayload, next), ct);
        }
        return changed;
    }

    static string Cut(string line) => line.Length <= 280 ? line : line[..280];

    static Task<int> CancelItemAsync(ApplicationDbContext db, string id, string reason, CancellationToken ct) =>
        db.RegistrationMailItems.Where(d => d.Id == id && d.Status == Pending).ExecuteUpdateAsync(u => u.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, reason), ct);

    static Task<int> CancelAsync(ApplicationDbContext db, string id, string reason, CancellationToken ct) =>
        db.BusinessNotifications.Where(d => d.Id == id && d.Status == Pending).ExecuteUpdateAsync(u => u.SetProperty(d => d.Status, Cancelled).SetProperty(d => d.Error, reason), ct);
}
