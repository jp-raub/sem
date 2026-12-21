using System.ComponentModel.DataAnnotations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 本人の開始通知（<c>PartStartPreference</c>）の実開始のPush配信の展開（WP25 PR⑨。サーバーのみ）。<see cref="NotificationWorker.RunOnceAsync"/> の周期で <see cref="NotificationScheduler.RunAsync"/> の直後に呼ぶ。
/// 読む表は <c>PartStartPreferences</c>（ONの行だけ）・<c>ProgressMarks</c>（<c>Start</c>＝実開始の記録）・<c>EventProgressStates</c>・タイムテーブル・利用者・端末。書く表は <c>EventPushDeliveries</c> だけ（予約表は使わない。起点が実開始の記録で、予定時刻ではないため）。
/// 対象イベント＝期限内の実開始があるパートに本人がONを付けているイベント、または未送信（Pending）の開始通知があるイベント。イベントごとに BEGIN IMMEDIATE の1トランザクション（別ワーカーは待たされ、読み直して同じ結果＝重複しない）：
/// (1) 本人がONのパートのうち、実開始が記録され、<b>ONにした時点より後</b>（実開始の時刻 ≥ ArmedAt かつ 現在の進行の版 &gt; ArmedProgressVersion）のものを「あるべき通知」とする（遡及しない）→
/// (2) 設定・実開始の記録と食い違う Pending の配信（OFFにした・パートが無くなった・実開始が変わった）を Cancelled → (3) 期限内（実開始＋<see cref="WindowSeconds"/>秒）なら、<b>設定した本人だけ</b>の有効な端末ごとに <c>EventPushDelivery</c>
/// （Kind=PartStart・EntryId=<c>start:{partId}</c>・一意索引 EventId/EntryId/UserId/DeviceId・Id は決定的）を作る。送信は <see cref="NotificationWorker"/> の claim／lease／再確認／確定（NotificationWorker.Start.cs が再確認を持つ）。
/// 期限を過ぎたものは作らない（遅れて送らない）。時刻は <see cref="TimeProvider"/> だけ。ログは書かない（失敗は巻き戻して次の周期でやり直す）。
/// </summary>
public static class StartNotificationScheduler
{
    public const string Kind = "PartStart", EntryPrefix = "start:", Changed = "Changed";
    /// <summary>配信の有効期間。実開始を知らせる通知は遅れると意味を失うため短い（5分）。周期30秒・即時送信＋1分後の再試行だけが期限内に収まる（次の5分後は期限を超えるため打切り）。</summary>
    public const int WindowSeconds = 300;

    public static string EntryId(string partId) => EntryPrefix + partId;
    public static string Fingerprint(string eventId, string partId, string userId, long actualAt) => NotificationScheduler.Hex(string.Join("|", "psf", eventId, partId, userId, actualAt));

    sealed record Wanted(string UserId, string PartId, long Version, long ActualAt, bool Push = true);

    /// <summary>通知を送る基準（ON／全曲にした時刻と、そのときの進行の版）。実開始がこれより後のものだけ通知する（遡及しない）。</summary>
    internal sealed record Arm(long ArmedAt, long ArmedProgressVersion);

    /// <summary>本人がその曲を担当しているか（現在のタイムテーブルの曲の行＝TimePart の曲に、本人が割り当てられた SongPart がある）。</summary>
    internal static Task<bool> AssignedAsync(ApplicationDbContext db, string eventId, string userId, string partId, CancellationToken ct) =>
        db.Set<TimePart>().AsNoTracking().AnyAsync(t => t.EventId == eventId && t.Id == partId && t.Kind == "Song" && t.DeletedAt == null &&
            db.Set<SongPart>().Any(sp => sp.EventId == eventId && sp.SongId == t.SongId && sp.AssignedUserId == userId), ct);

    /// <summary>
    /// 本人・曲の開始通知を送ってよいかの判定と基準（送信直前の再確認〔Push・メール〕で共通）。理由は固定語。
    /// 範囲 All（全曲一括）：設定の切替時刻が配信の RuleVersion と一致し、送る方法（Push／メール）の開始設定がONで、本人がその曲を担当している。曲ごとの指定は見ない（All の間は無効）。
    /// 範囲 PerSong（従来）：曲ごとの指定がONで Version が一致。メールはさらに本人のメール開始設定がON。
    /// </summary>
    internal static async Task<(Arm? Arm, string Reason)> ArmAsync(ApplicationDbContext db, string eventId, string userId, string partId, long ruleVersion, bool mail, CancellationToken ct)
    {
        var set = await db.Set<EventNotificationSetting>().AsNoTracking().Where(x => x.EventId == eventId && x.UserId == userId)
            .Select(x => new { x.PartStartScope, x.PushPartStart, x.MailPartStart, x.PartStartScopeArmedAt, x.PartStartScopeArmedProgressVersion }).SingleOrDefaultAsync(ct);
        if (set is { PartStartScope: "All" })
        {
            if (set.PartStartScopeArmedAt is not { } at || at != ruleVersion) return (null, "Preference");
            if (!(mail ? set.MailPartStart : set.PushPartStart)) return (null, mail ? "Recipient" : "Preference");
            if (!await AssignedAsync(db, eventId, userId, partId, ct)) return (null, "Part");
            return (new(at, set.PartStartScopeArmedProgressVersion ?? 0), "");
        }
        var pref = await db.Set<PartStartPreference>().AsNoTracking().Where(p => p.EventId == eventId && p.UserId == userId && p.PartId == partId)
            .Select(p => new { p.Enabled, p.Version, p.ArmedAt, p.ArmedProgressVersion }).SingleOrDefaultAsync(ct);
        if (pref is not { Enabled: true } || pref.Version != ruleVersion || pref.ArmedAt is null) return (null, "Preference");
        if (mail && set is not { MailPartStart: true }) return (null, "Recipient");
        return (new(pref.ArmedAt.Value, pref.ArmedProgressVersion ?? 0), "");
    }

    /// <summary>全対象イベントを照合する（1周期）。1イベントの失敗は他へ波及させない。</summary>
    public static async Task RunAsync(IServiceScopeFactory scopes, TimeProvider clock, CancellationToken ct)
    {
        List<string> ids;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var cutoff = ProgressCalculator.Format(clock.GetUtcNow().AddSeconds(-WindowSeconds)); // 固定幅のISO表記なので文字列比較できる
            var started = db.Set<PartStartPreference>().AsNoTracking().Where(p => p.Enabled &&
                db.ProgressMarks.Any(m => m.EventId == p.EventId && m.PartId == p.PartId && m.Point == "Start" && m.At.CompareTo(cutoff) >= 0)).Select(p => p.EventId);
            var pending = db.Set<EventPushDelivery>().AsNoTracking().Where(d => d.Kind == Kind && d.Status == "Pending").Select(d => d.EventId);
            var pendingMail = db.Set<EventMailDelivery>().AsNoTracking().Where(d => d.Kind == Kind && d.Status == "Pending").Select(d => d.EventId); // 取消・期限切れの照合のため（T64-2）
            var startedAll = db.Set<EventNotificationSetting>().AsNoTracking().Where(x => x.PartStartScope == "All" &&
                db.ProgressMarks.Any(m => m.EventId == x.EventId && m.Point == "Start" && m.At.CompareTo(cutoff) >= 0)).Select(x => x.EventId); // 全曲一括（T66）
            ids = await started.Union(startedAll).Union(pending).Union(pendingMail).OrderBy(x => x).Take(NotificationScheduler.EventsPerCycle).ToListAsync(ct);
        }
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = scopes.CreateAsyncScope();
            await ReconcileAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), id, clock.GetUtcNow(), ct);
        }
    }

    /// <summary>1イベントの照合・展開。失敗は巻き戻して次の周期へ（値は記録しない）。</summary>
    public static async Task ReconcileAsync(ApplicationDbContext db, string eventId, DateTimeOffset now, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false); // BEGIN IMMEDIATE
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try { await CoreAsync(db, eventId, now, ct); await transaction.CommitAsync(ct); }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or ValidationException) { await transaction.RollbackAsync(ct); }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    static async Task CoreAsync(ApplicationDbContext db, string eventId, DateTimeOffset nowAt, CancellationToken ct)
    {
        var now = nowAt.ToUnixTimeSeconds();
        var ev = await db.SessionEvents.AsNoTracking().Include(e => e.Phases).Include(e => e.Admins).SingleOrDefaultAsync(e => e.Id == eventId, ct);
        if (ev is null) return;
        var table = await NotificationReader.LoadTimetableAsync(db, ev, ct); // 計算不能は ValidationException（巻き戻して次の周期）
        if (table is null) return;
        var partIds = table.Rows.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);

        var progress = await db.EventProgressStates.AsNoTracking().Where(p => p.EventId == eventId).Select(p => (long?)p.RowVersion).SingleOrDefaultAsync(ct);
        var starts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var m in await db.ProgressMarks.AsNoTracking().Where(m => m.EventId == eventId && m.Point == "Start").Select(m => new { m.PartId, m.At }).ToListAsync(ct))
            if (ProgressCalculator.Parse(m.At) is { } at) starts[m.PartId] = at.ToUnixTimeSeconds();
        var prefs = await db.Set<PartStartPreference>().AsNoTracking().Where(p => p.EventId == eventId && p.Enabled).Select(p => new { p.UserId, p.PartId, p.Version, p.ArmedAt, p.ArmedProgressVersion }).ToListAsync(ct);

        // 範囲「全曲一括」（All）の人は曲ごとの指定を見ず、本人が担当する全曲を対象にする（切替より後の実開始だけ）。送る方法は本人の開始設定（Push／メール）。
        var allSettings = await db.Set<EventNotificationSetting>().AsNoTracking().Where(x => x.EventId == eventId && x.PartStartScope == "All" && x.PartStartScopeArmedAt != null)
            .Select(x => new { x.UserId, x.PushPartStart, x.MailPartStart, ArmedAt = x.PartStartScopeArmedAt!.Value, Progress = x.PartStartScopeArmedProgressVersion ?? 0 }).ToListAsync(ct);
        var allUsers = allSettings.Select(x => x.UserId).ToHashSet(StringComparer.Ordinal);
        prefs = prefs.Where(p => !allUsers.Contains(p.UserId)).ToList();
        var wantedAll = new List<Wanted>();
        if (allSettings.Count > 0 && progress is { } pv)
        {
            var allIds = allUsers.ToList();
            var assigned = await db.Set<TimePart>().AsNoTracking().Where(t => t.EventId == eventId && t.Kind == "Song" && t.DeletedAt == null)
                .Join(db.Set<SongPart>().AsNoTracking().Where(sp => sp.EventId == eventId && sp.AssignedUserId != null && allIds.Contains(sp.AssignedUserId)), t => t.SongId, sp => sp.SongId, (t, sp) => new { PartId = t.Id, UserId = sp.AssignedUserId! }).Distinct().ToListAsync(ct);
            foreach (var st in allSettings.Where(x => x.PushPartStart || x.MailPartStart))
                foreach (var a in assigned.Where(a => a.UserId == st.UserId && partIds.Contains(a.PartId) && starts.ContainsKey(a.PartId)))
                    if (pv > st.Progress && starts[a.PartId] >= st.ArmedAt) wantedAll.Add(new Wanted(st.UserId, a.PartId, st.ArmedAt, starts[a.PartId], st.PushPartStart));
        }

        // あるべき通知：ONにした時点より後の実開始だけ（ArmedAt より前・有効化時の進行版以下は遡及しない）。
        var wanted = prefs.Where(p => partIds.Contains(p.PartId) && starts.ContainsKey(p.PartId) && p.ArmedAt is not null && progress is { } v && v > (p.ArmedProgressVersion ?? 0) && starts[p.PartId] >= p.ArmedAt)
            .Select(p => new Wanted(p.UserId, p.PartId, p.Version, starts[p.PartId])).OrderBy(w => w.PartId, StringComparer.Ordinal).ThenBy(w => w.UserId, StringComparer.Ordinal).ToList();
        wanted.AddRange(wantedAll);
        wanted = wanted.OrderBy(w => w.PartId, StringComparer.Ordinal).ThenBy(w => w.UserId, StringComparer.Ordinal).ToList();
        var byKey = wanted.Where(w => w.Push).ToDictionary(w => (w.UserId, EntryId(w.PartId)));

        // 設定・実開始と食い違う Pending を取り消す（送信中の行は送信直前の再確認で止まる）。
        var pending = await db.Set<EventPushDelivery>().AsNoTracking().Where(d => d.EventId == eventId && d.Kind == Kind && d.Status == "Pending").Select(d => new { d.Id, d.UserId, d.EntryId, d.SourceFingerprint, d.RuleVersion }).ToListAsync(ct);
        var stale = pending.Where(d => !(byKey.TryGetValue((d.UserId, d.EntryId), out var w) && w.Version == d.RuleVersion && Fingerprint(eventId, w.PartId, w.UserId, w.ActualAt) == d.SourceFingerprint)).Select(d => d.Id).ToList();
        foreach (var chunk in stale.Chunk(400))
            await db.Set<EventPushDelivery>().Where(d => chunk.Contains(d.Id) && d.Status == "Pending").ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "Cancelled").SetProperty(d => d.Error, Changed), ct);

        await ExpandMailAsync(db, ev, eventId, wanted, now, nowAt, ct);

        // 期限内の通知だけ、設定した本人の端末へ展開する。
        var live = wanted.Where(w => w.Push && now < w.ActualAt + WindowSeconds).ToList();
        if (live.Count == 0) return;
        var userIds = live.Select(w => w.UserId).Distinct().ToList();
        var users = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id) && u.Enabled && u.EmailConfirmed).Select(u => new { u.Id, u.IsAdmin }).ToListAsync(ct);
        var visible = users.Where(u => NotificationReader.IsVisible(ev, u.Id, u.IsAdmin, nowAt)).Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        if (visible.Count == 0) return;
        var devices = (await db.PushDevices.AsNoTracking()
            .Where(d => visible.Contains(d.UserId) && d.SecurityStamp != null && d.SessionHash != null &&
                db.Users.Any(u => u.Id == d.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == d.SecurityStamp) &&
                !db.RevokedAuthSessions.Any(x => x.TokenHash == d.SessionHash))
            .Select(d => new { d.Id, d.UserId, d.Endpoint, d.SecurityStamp, d.SessionHash }).ToListAsync(ct))
            .OrderBy(d => d.UserId, StringComparer.Ordinal).ThenBy(d => d.Id, StringComparer.Ordinal).ToList();
        if (devices.Count == 0) return;
        var entryIds = live.Select(w => EntryId(w.PartId)).ToList();
        var rows = await db.Set<EventPushDelivery>().AsNoTracking().Where(d => d.EventId == eventId && d.Kind == Kind && entryIds.Contains(d.EntryId)).Select(d => new { d.Id, d.Status, d.SourceFingerprint }).ToDictionaryAsync(d => d.Id, StringComparer.Ordinal, ct);
        var added = 0;
        foreach (var w in live.Where(w => visible.Contains(w.UserId)))
        {
            var fingerprint = Fingerprint(eventId, w.PartId, w.UserId, w.ActualAt);
            var entry = EntryId(w.PartId);
            var expires = w.ActualAt + WindowSeconds;
            foreach (var d in devices.Where(d => d.UserId == w.UserId))
            {
                var id = NotificationScheduler.DeliveryId(eventId, entry, w.UserId, d.Id);
                var binding = ManualPushPlanner.Fingerprint(d.Id, d.Endpoint, d.SecurityStamp, d.SessionHash);
                if (rows.TryGetValue(id, out var old))
                {
                    // 実開始の記録が変わって取消された未送信の行だけ、新しい記録で再び Pending にする。受理済み・失敗・同じ記録で取消済みの行は触らない（二重に送らない）。
                    if (old.Status == "Cancelled" && old.SourceFingerprint != fingerprint)
                        await db.Set<EventPushDelivery>().Where(x => x.Id == id && x.Status == "Cancelled" && x.SourceFingerprint != fingerprint).ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.Status, "Pending").SetProperty(x => x.SourceFingerprint, fingerprint).SetProperty(x => x.DeviceFingerprint, binding).SetProperty(x => x.RuleVersion, w.Version)
                            .SetProperty(x => x.Due, w.ActualAt).SetProperty(x => x.Expires, expires).SetProperty(x => x.Attempts, 0).SetProperty(x => x.Error, (string?)null), ct);
                    continue;
                }
                db.Set<EventPushDelivery>().Add(new EventPushDelivery
                {
                    Id = id, EventId = eventId, EntryId = entry, Kind = Kind, UserId = w.UserId, DeviceId = d.Id, DeviceFingerprint = binding, SourceFingerprint = fingerprint,
                    RuleVersion = w.Version, Due = w.ActualAt, Expires = expires, Status = "Pending", Attempts = 0
                });
                added++;
            }
        }
        if (added > 0 && await db.SaveChangesAsync(ct) != added) throw new InvalidOperationException("delivery");
        db.ChangeTracker.Clear();
    }

    // 開始通知のメール（T64-2）。曲ごとの本人の指定（PartStartPreference がON・ON後の実開始）があるときだけ、さらに本人のイベント設定でメールの開始（MailPartStart）がONの人へ送る。
    // イベント単位のメール開始設定だけでは送らない（Push の開始通知と同じく曲ごとの指定を起点にする）。行がない人には送らない。Push の端末の有無とは独立。
    static async Task ExpandMailAsync(ApplicationDbContext db, SessionEvent ev, string eventId, List<Wanted> wanted, long now, DateTimeOffset nowAt, CancellationToken ct)
    {
        var on = (await db.Set<EventNotificationSetting>().AsNoTracking().Where(x => x.EventId == eventId && x.MailPartStart).Select(x => x.UserId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var wantedMail = wanted.Where(w => on.Contains(w.UserId)).ToList();
        var byKeyMail = wantedMail.ToDictionary(w => (w.UserId, EntryId(w.PartId)));

        // 設定・実開始・本人のメール設定と食い違う Pending を取り消す（送信中の行は送信直前の再確認で止まる）。
        var pending = await db.Set<EventMailDelivery>().AsNoTracking().Where(d => d.EventId == eventId && d.Kind == Kind && d.Status == "Pending").Select(d => new { d.Id, d.UserId, d.EntryId, d.SourceFingerprint, d.RuleVersion }).ToListAsync(ct);
        var stale = pending.Where(d => !(byKeyMail.TryGetValue((d.UserId, d.EntryId), out var w) && w.Version == d.RuleVersion && Fingerprint(eventId, w.PartId, w.UserId, w.ActualAt) == d.SourceFingerprint)).Select(d => d.Id).ToList();
        foreach (var chunk in stale.Chunk(400))
            await db.Set<EventMailDelivery>().Where(d => chunk.Contains(d.Id) && d.Status == "Pending").ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "Cancelled").SetProperty(d => d.Error, Changed), ct);

        var live = wantedMail.Where(w => now < w.ActualAt + WindowSeconds).ToList();
        if (live.Count == 0) return;
        var userIds = live.Select(w => w.UserId).Distinct().ToList();
        var users = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id) && u.Enabled && u.EmailConfirmed && u.Email != null && u.Email != "").Select(u => new { u.Id, u.IsAdmin }).ToListAsync(ct);
        var visible = users.Where(u => NotificationReader.IsVisible(ev, u.Id, u.IsAdmin, nowAt)).Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var group in live.Where(w => visible.Contains(w.UserId)).GroupBy(w => w.PartId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var targets = group.Select(w => (w.UserId, w.Version, Fingerprint(eventId, w.PartId, w.UserId, w.ActualAt))).ToList();
            await NotificationScheduler.ExpandMailRowsAsync(db, eventId, EntryId(group.Key), Kind, targets, group.First().ActualAt, group.First().ActualAt + WindowSeconds, ct);
        }
    }
}
