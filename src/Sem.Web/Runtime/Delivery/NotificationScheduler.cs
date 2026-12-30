using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 開催通知・準備通知の予約の照合と配信の展開（WP25 PR⑧。サーバーのみ）。<see cref="NotificationWorker.RunOnceAsync"/> の先頭で1周期ごとに呼ぶ。読み書きする表は
/// <c>NotificationScheduleStates</c>／<c>NotificationReservations</c>／<c>EventPushDeliveries</c> だけ（<c>EventPushRules</c> は読むだけ。書く経路は <see cref="EventPushRuleService"/> のみ）。
/// 対象イベント＝ルールがONのイベント、または取消されていない予約があるイベント。ルールがすべてOFFで予約も無いイベントには何も作らない（新規ルールはOFF）。
/// イベントごとに BEGIN IMMEDIATE の1トランザクション（同時に動く別ワーカーは待たされ、読み直して同じ結果＝重複しない）：
/// (1) 現在のタイムテーブル・進行の実開始から「あるべき予約」を決定的に計算（開催通知＝開場〔なければ開始〕の120分前／準備通知＝直前パートの実開始時〔記録が起点〕、直前パートが無ければ準備開始の10分前）→
/// (2) 既存の予約と差分更新（予定が変われば再計算。対象が無くなれば Cancelled。取消理由の割当：<c>TargetStarted</c>＝開催・対象パートが始まった／終了後、<c>PartRemoved</c>＝対象が無くなった〔ルールOFF・パート削除・有効化前〕）→
/// (3) 予約・ルールと食い違う Pending の配信を Cancelled → (4) Due の予約について、受信対象×有効な端末ごとの <c>EventPushDelivery</c> を（一意索引 EventId, EntryId, UserId, DeviceId で重複なく）作る。
/// <b>有効化前を遡及しない</b>：ルールの <c>ArmedAt</c> より前に送るはずだった予約・ArmedAt より前（または有効化時の進行版以前）の実開始を起点にする予約は作らない。
/// 時刻は <see cref="TimeProvider"/> だけ。例外・SQL・値はログへ出さず（このクラスはログを書かない）、失敗したイベントは次の周期でやり直す。
/// </summary>
public static class NotificationScheduler
{
    public const string Opening = "OpeningReminder", Preparation = "SongPreparation", OpeningId = "opening";
    public const string Planned = "Planned", Due = "Due", WaitingActual = "WaitingActual", Cancelled = "Cancelled", TargetStarted = "TargetStarted", PartRemoved = "PartRemoved";
    public const int OpeningLeadSeconds = 120 * 60, PreparationLeadSeconds = 10 * 60, OpeningWindowSeconds = 3600, PreparationWindowSeconds = 600, StaleSeconds = 86400, EventsPerCycle = 200;

    sealed record Plan(string Id, string Kind, string? PartId, string Basis, string? PreviousPartId, long? ReferenceAt, long? DueAt, string? SongId);

    internal static string Hex(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string PrepId(string partId) => "prep:" + partId;
    public static string DeliveryId(string eventId, string entryId, string userId, string deviceId) => Hex("epd|" + eventId + "|" + entryId + "|" + userId + "|" + deviceId);

    /// <summary>予約の内容（種別・対象・起点・時刻）の指紋。予定が変わると変わる。配信の <c>SourceFingerprint</c> と照合する。</summary>
    public static string Fingerprint(string eventId, string id, string kind, string? partId, string basis, string? previousPartId, long? referenceAt, long? dueAt) =>
        Hex(string.Join("|", "nsf", eventId, id, kind, partId, basis, previousPartId, referenceAt, dueAt));
    public static string Fingerprint(NotificationReservation r) => Fingerprint(r.EventId, r.Id, r.Kind, r.PartId, r.Basis, r.PreviousPartId, r.ReferenceAt, r.DueAt);

    /// <summary>配信の期限（Unix秒）。開催通知＝期日＋60分（開場／開始より後にはしない）、準備通知＝期日＋10分。</summary>
    public static long ExpiresAt(string kind, long dueAt, long? referenceAt) =>
        kind == Opening ? Math.Min(dueAt + OpeningWindowSeconds, referenceAt ?? long.MaxValue) : dueAt + PreparationWindowSeconds;

    /// <summary>全対象イベントを照合する（1周期）。1イベントの失敗は他へ波及させない。</summary>
    public static async Task RunAsync(IServiceScopeFactory scopes, TimeProvider clock, CancellationToken ct)
    {
        List<string> ids;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var enabled = db.Set<EventPushRule>().AsNoTracking().Where(r => r.Enabled).Select(r => r.EventId);
            var active = db.Set<NotificationReservation>().AsNoTracking().Where(r => r.State != Cancelled).Select(r => r.EventId);
            ids = await enabled.Union(active).OrderBy(x => x).Take(EventsPerCycle).ToListAsync(ct);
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
        var rules = await db.Set<EventPushRule>().AsNoTracking().Where(r => r.EventId == eventId).ToDictionaryAsync(r => r.Kind, ct);
        var existing = await db.Set<NotificationReservation>().Where(r => r.EventId == eventId).ToListAsync(ct);
        var state = await db.Set<NotificationScheduleState>().SingleOrDefaultAsync(s => s.EventId == eventId, ct);
        if (!rules.Values.Any(r => r.Enabled) && !existing.Any(r => r.State != Cancelled)) return; // OFFで予約も無い＝何も作らない
        if (EventListReader.Instant(ev.ScheduledDate) is null) return;
        var table = await NotificationReader.LoadTimetableAsync(db, ev, ct); // 計算不能は ValidationException（巻き戻して次の周期）
        if (table is null) return;

        var progress = await db.EventProgressStates.AsNoTracking().Where(p => p.EventId == eventId).Select(p => (long?)p.RowVersion).SingleOrDefaultAsync(ct);
        var starts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var m in await db.ProgressMarks.AsNoTracking().Where(m => m.EventId == eventId && m.Point == "Start").Select(m => new { m.PartId, m.At }).ToListAsync(ct))
            if (ProgressCalculator.Parse(m.At) is { } at) starts[m.PartId] = at.ToUnixTimeSeconds();

        var (desired, undesired) = Desire(ev, table, rules, starts, progress, now);
        var byId = desired.ToDictionary(p => p.Id, StringComparer.Ordinal);
        if (state is null && desired.Count == 0) return;

        // ---- 予定の状態（イベント1行）。予約の外部キーなので先に作る。
        var planFingerprint = Hex("nsp|" + string.Join(";", desired.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => Fingerprint(eventId, p.Id, p.Kind, p.PartId, p.Basis, p.PreviousPartId, p.ReferenceAt, p.DueAt))));
        if (state is null)
        {
            db.Set<NotificationScheduleState>().Add(new NotificationScheduleState { EventId = eventId, Fingerprint = planFingerprint, EventVersion = ev.RowVersion, ProgressVersion = progress ?? 0, Version = 1, ChangedAt = now });
            await db.SaveChangesAsync(ct);
        }
        else if (state.Fingerprint != planFingerprint || state.EventVersion != ev.RowVersion || state.ProgressVersion != (progress ?? 0))
        {
            state.Fingerprint = planFingerprint; state.EventVersion = ev.RowVersion; state.ProgressVersion = progress ?? 0; state.Version++; state.ChangedAt = now;
            await db.SaveChangesAsync(ct);
        }

        // ---- 予約の差分更新。同じ入力なら同じ結果（時刻だけで Planned→Due へ進む）。
        foreach (var p in desired)
        {
            var next = p.DueAt is null ? WaitingActual : p.DueAt <= now ? Due : Planned;
            var row = existing.SingleOrDefault(r => r.Id == p.Id);
            if (row is null)
            {
                var added = new NotificationReservation { EventId = eventId, Id = p.Id, Kind = p.Kind, PartId = p.PartId, Basis = p.Basis, PreviousPartId = p.PreviousPartId, ReferenceAt = p.ReferenceAt, DueAt = p.DueAt, State = next, Version = 1, ChangedAt = now };
                db.Set<NotificationReservation>().Add(added); existing.Add(added);
            }
            else if (row.Kind != p.Kind || row.PartId != p.PartId || row.Basis != p.Basis || row.PreviousPartId != p.PreviousPartId || row.ReferenceAt != p.ReferenceAt || row.DueAt != p.DueAt || row.State != next || row.CancelReason is not null)
            {
                row.Kind = p.Kind; row.PartId = p.PartId; row.Basis = p.Basis; row.PreviousPartId = p.PreviousPartId; row.ReferenceAt = p.ReferenceAt; row.DueAt = p.DueAt;
                row.State = next; row.CancelReason = null; row.Version++; row.ChangedAt = now;
            }
        }
        foreach (var row in existing.Where(r => r.State != Cancelled && !byId.ContainsKey(r.Id)))
        {
            row.State = Cancelled; row.CancelReason = undesired.GetValueOrDefault(row.Id, PartRemoved); row.Version++; row.ChangedAt = now;
        }
        await db.SaveChangesAsync(ct);
        var reservations = existing.ToDictionary(r => r.Id, StringComparer.Ordinal);

        // ---- 予約・ルールと食い違う Pending の配信を取り消す（送信中の行は送信直前の再確認で止まる。開始通知は StartNotificationScheduler が扱う）。
        var pending = await db.Set<EventPushDelivery>().AsNoTracking().Where(d => d.EventId == eventId && d.Kind != StartNotificationScheduler.Kind && d.Status == "Pending").Select(d => new { d.Id, d.EntryId, d.Kind, d.SourceFingerprint, d.RuleVersion }).ToListAsync(ct);
        var stale = pending.Where(d => !(reservations.TryGetValue(d.EntryId, out var r) && r.State == Due && r.Kind == d.Kind && Fingerprint(r) == d.SourceFingerprint &&
            rules.TryGetValue(d.Kind, out var rule) && rule.Enabled && rule.Version == d.RuleVersion)).Select(d => d.Id).ToList();
        foreach (var chunk in stale.Chunk(400))
            await db.Set<EventPushDelivery>().Where(d => chunk.Contains(d.Id) && d.Status == "Pending").ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "Cancelled").SetProperty(d => d.Error, "Changed"), ct);

        // ---- メール配信（T64-2）も同じ規則で、予約・ルールと食い違う Pending を取り消す（開始通知は StartNotificationScheduler が扱う）。
        var pendingMail = await db.Set<EventMailDelivery>().AsNoTracking().Where(d => d.EventId == eventId && d.Kind != StartNotificationScheduler.Kind && d.Status == "Pending").Select(d => new { d.Id, d.EntryId, d.Kind, d.SourceFingerprint, d.RuleVersion }).ToListAsync(ct);
        var staleMail = pendingMail.Where(d => !(reservations.TryGetValue(d.EntryId, out var r) && r.State == Due && r.Kind == d.Kind && Fingerprint(r) == d.SourceFingerprint &&
            rules.TryGetValue(d.Kind, out var rule) && rule.Enabled && rule.Version == d.RuleVersion)).Select(d => d.Id).ToList();
        foreach (var chunk in staleMail.Chunk(400))
            await db.Set<EventMailDelivery>().Where(d => chunk.Contains(d.Id) && d.Status == "Pending").ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "Cancelled").SetProperty(d => d.Error, "Changed"), ct);

        // ---- Due の予約を配信へ展開する。
        foreach (var r in existing.Where(r => r.State == Due && r.DueAt is not null && rules.TryGetValue(r.Kind, out var rule) && rule.Enabled).OrderBy(r => r.Id, StringComparer.Ordinal))
        {
            var expires = ExpiresAt(r.Kind, r.DueAt!.Value, r.ReferenceAt);
            if (now >= expires) continue; // 期限を過ぎた予約は送らない（遅れて送らない）
            await ExpandAsync(db, ev, r, rules[r.Kind].Version, expires, nowAt, ct);
            await ExpandMailAsync(db, ev, r, rules[r.Kind].Version, expires, nowAt, ct); // メール（本人の設定で該当のメールがONの人だけ。行がなければ送らない）
        }
    }

    /// <summary>イベントごとの「何分前」（<c>LeadMinutes</c>。NULL＝サービスの既定の秒数）。保存時に1〜1440分へ絞っているが、範囲外の値は既定へ戻す。</summary>
    internal static long LeadSeconds(EventPushRule rule, long defaultSeconds) => rule.LeadMinutes is >= EventPushRuleService.MinLeadMinutes and <= EventPushRuleService.MaxLeadMinutes ? rule.LeadMinutes.Value * 60L : defaultSeconds;

    // あるべき予約。ルールOFF・有効化前・始まった・終了後は予約にしない（undesired に取消理由を入れる）。
    static (List<Plan> Desired, Dictionary<string, string> Undesired) Desire(SessionEvent ev, CalculatedTimetable table, Dictionary<string, EventPushRule> rules, Dictionary<string, long> starts, long? progress, long now)
    {
        var desired = new List<Plan>(); var undesired = new Dictionary<string, string>(StringComparer.Ordinal);
        if (now >= table.End.ToUnixTimeSeconds() + StaleSeconds)
        {
            undesired[OpeningId] = TargetStarted;
            foreach (var r in table.Rows) undesired[PrepId(r.Id)] = TargetStarted;
            return (desired, undesired);
        }
        if (rules.TryGetValue(Opening, out var opening) && opening.Enabled)
        {
            var reference = (ev.OpensAt is string o ? TimetableCalculator.Instant(o) : TimetableCalculator.Instant(ev.ScheduledDate)).ToUnixTimeSeconds();
            var due = reference - LeadSeconds(opening, OpeningLeadSeconds);
            if (now >= reference) undesired[OpeningId] = TargetStarted;
            else if (due >= opening.ArmedAt) desired.Add(new(OpeningId, Opening, null, ev.OpensAt is null ? "Start" : "OpensAt", null, reference, due, null));
        }
        if (rules.TryGetValue(Preparation, out var prep) && prep.Enabled)
        {
            var armedAt = prep.ArmedAt ?? long.MaxValue;
            for (var i = 0; i < table.Rows.Length; i++)
            {
                var target = table.Rows[i];
                if (target.Kind != "Song") continue;
                var id = PrepId(target.Id);
                if (starts.ContainsKey(target.Id)) { undesired[id] = TargetStarted; continue; } // 対象はもう始まった
                var previous = table.Rows.Take(i).LastOrDefault(x => x.Kind != "Opening");
                if (previous is not null)
                {
                    if (!starts.TryGetValue(previous.Id, out var actual)) desired.Add(new(id, Preparation, target.Id, "PreviousStart", previous.Id, null, null, target.SongId)); // 実開始の記録を待つ
                    else if (progress is { } version && version > prep.ArmedProgressVersion && actual >= armedAt) desired.Add(new(id, Preparation, target.Id, "PreviousStart", previous.Id, actual, actual, target.SongId));
                    // 有効化前（または有効化時の進行版以前）の実開始は起点にしない（遡及送信しない）。
                }
                else
                {
                    var reference = (target.PrepStart ?? target.Start).ToUnixTimeSeconds();
                    var due = reference - LeadSeconds(prep, PreparationLeadSeconds);
                    if (now >= target.Start.ToUnixTimeSeconds()) undesired[id] = TargetStarted;
                    else if (due >= armedAt) desired.Add(new(id, Preparation, target.Id, "PrepStart", null, reference, due, target.SongId));
                }
            }
        }
        return (desired, undesired);
    }

    // 開催通知＝そのイベントの現在の参加登録者（演奏登録者または観覧者）、準備通知＝その曲の演奏登録者（Push・メール共通。利用者の有効性・本人の設定は呼び出し側で絞る）。
    static IQueryable<string> People(ApplicationDbContext db, string eventId, string kind, string? songId)
    {
        var performers = db.SongParts.AsNoTracking().Where(p => p.EventId == eventId && p.AssignedUserId != null && (kind == Opening || p.SongId == songId) &&
                db.Songs.Any(x => x.Id == p.SongId && x.EventId == eventId && x.DeletedAt == null) &&
                db.EventPartDefinitions.Any(d => d.Id == p.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null))
            .Select(p => p.AssignedUserId!);
        return kind == Opening ? performers.Union(db.EventSpectators.AsNoTracking().Where(x => x.EventId == eventId).Select(x => x.UserId)) : performers;
    }

    /// <summary>メールの受信対象（T64-2）：<see cref="RecipientsAsync"/> と同じ対象のうち、本人のイベントごとの設定（<c>EventNotificationSettings</c>）で該当のメール（開催＝MailOpening／準備＝MailPreparation）が<b>ON</b>の人だけ。
    /// 従来のイベント（行が1つもない）には送らない。新方式のイベントでは、本人の行、無ければ本人の現在の既定で決める（Q39=A）。有効・メール確認済みで、メールアドレスがある利用者だけ。</summary>
    public static async Task<List<string>> MailRecipientsAsync(ApplicationDbContext db, string eventId, string kind, string? songId, CancellationToken ct)
    {
        var people = People(db, eventId, kind, songId);
        var effective = await EventNotificationResolver.LoadAsync(db, eventId, ct);
        if (effective.Legacy) return []; // 従来のイベントへはメールを送らない
        var ids = await db.Users.AsNoTracking().Where(u => u.Enabled && u.EmailConfirmed && u.Email != null && u.Email != "" && people.Contains(u.Id)).Select(u => u.Id).OrderBy(x => x).ToListAsync(ct);
        return ids.Where(id => kind == Opening ? effective.For(id).MailOpening : effective.For(id).MailPreparation).ToList(); // 本人の行、無ければ本人の現在の既定（Q39=A）
    }

    public static string MailDeliveryId(string eventId, string entryId, string userId) => Hex("emd|" + eventId + "|" + entryId + "|" + userId);

    /// <summary>メール配信（<c>EventMailDeliveries</c>）の行を作る。Id は (EventId, EntryId, UserId) から決まるので、同じ人・同じ通知は一度だけ（一意索引も同じ組）。既存の行は、予定が変わって取消された未送信のものだけ新しい予定で再び Pending にする
    /// （受理済み・失敗・同じ予定で取消済みの行は触らない＝二重に送らない）。呼び出し側のトランザクション（BEGIN IMMEDIATE）の中で呼ぶ。</summary>
    internal static async Task ExpandMailRowsAsync(ApplicationDbContext db, string eventId, string entryId, string kind, IReadOnlyList<(string UserId, long Version, string Fingerprint)> targets, long due, long expires, CancellationToken ct)
    {
        if (targets.Count == 0) return;
        var rows = await db.Set<EventMailDelivery>().AsNoTracking().Where(d => d.EventId == eventId && d.EntryId == entryId).Select(d => new { d.Id, d.Status, d.SourceFingerprint }).ToDictionaryAsync(d => d.Id, StringComparer.Ordinal, ct);
        var added = 0;
        foreach (var t in targets.OrderBy(t => t.UserId, StringComparer.Ordinal))
        {
            var id = MailDeliveryId(eventId, entryId, t.UserId);
            if (rows.TryGetValue(id, out var old))
            {
                if (old.Status == "Cancelled" && old.SourceFingerprint != t.Fingerprint)
                    await db.Set<EventMailDelivery>().Where(x => x.Id == id && x.Status == "Cancelled" && x.SourceFingerprint != t.Fingerprint).ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.Status, "Pending").SetProperty(x => x.SourceFingerprint, t.Fingerprint).SetProperty(x => x.RuleVersion, t.Version)
                        .SetProperty(x => x.Due, due).SetProperty(x => x.Expires, expires).SetProperty(x => x.Attempts, 0).SetProperty(x => x.Error, (string?)null), ct);
                continue;
            }
            db.Set<EventMailDelivery>().Add(new EventMailDelivery { Id = id, EventId = eventId, EntryId = entryId, Kind = kind, UserId = t.UserId, SourceFingerprint = t.Fingerprint, RuleVersion = t.Version, Due = due, Expires = expires, Status = "Pending", Attempts = 0 });
            added++;
        }
        if (added > 0 && await db.SaveChangesAsync(ct) != added) throw new InvalidOperationException("delivery");
        db.ChangeTracker.Clear();
    }

    static async Task ExpandMailAsync(ApplicationDbContext db, SessionEvent ev, NotificationReservation r, long ruleVersion, long expires, DateTimeOffset now, CancellationToken ct)
    {
        var songId = r.PartId is null ? null : await db.TimeParts.AsNoTracking().Where(p => p.Id == r.PartId && p.EventId == ev.Id && p.DeletedAt == null).Select(p => p.SongId).SingleOrDefaultAsync(ct);
        var users = await MailRecipientsAsync(db, ev.Id, r.Kind, songId, ct);
        if (users.Count == 0) return;
        var admins = await db.Users.AsNoTracking().Where(u => users.Contains(u.Id)).Select(u => new { u.Id, u.IsAdmin }).ToDictionaryAsync(u => u.Id, u => u.IsAdmin, StringComparer.Ordinal, ct);
        var fingerprint = Fingerprint(r);
        var targets = users.Where(u => NotificationReader.IsVisible(ev, u, admins[u], now)).Select(u => (u, ruleVersion, fingerprint)).ToList();
        await ExpandMailRowsAsync(db, ev.Id, r.Id, r.Kind, targets, r.DueAt!.Value, expires, ct);
    }

    /// <summary>受信対象：開催通知＝そのイベントの現在の参加登録者（演奏登録者または観覧者）、準備通知＝その曲の演奏登録者。有効・メール確認済みの利用者だけ。本人のイベントごとの設定（<c>EventNotificationSettings</c>）で該当のPushがOFFの人は除く（従来のイベントは除かない。新方式のイベントで本人の行がなければ、本人の現在の既定で決める）。</summary>
    public static async Task<List<string>> RecipientsAsync(ApplicationDbContext db, string eventId, string kind, string? songId, CancellationToken ct)
    {
        var people = People(db, eventId, kind, songId);
        // 本人のイベントごとのPush設定（T64-1）：行があり、その種別のPushがOFFの利用者は除く（管理者のルールの内側で効く）。行がない利用者・イベントは現在の規則のまま（行は作らない）。
        var ids = await db.Users.AsNoTracking().Where(u => u.Enabled && u.EmailConfirmed && people.Contains(u.Id)).Select(u => u.Id).OrderBy(x => x).ToListAsync(ct);
        var effective = await EventNotificationResolver.LoadAsync(db, eventId, ct);
        if (effective.Legacy) return ids; // 従来のイベントは除かない
        return ids.Where(id => kind == Opening ? effective.For(id).PushOpening : effective.For(id).PushPreparation).ToList(); // 本人の行、無ければ本人の現在の既定（Q39=A）
    }

    static async Task ExpandAsync(ApplicationDbContext db, SessionEvent ev, NotificationReservation r, long ruleVersion, long expires, DateTimeOffset now, CancellationToken ct)
    {
        var fingerprint = Fingerprint(r);
        var users = await RecipientsAsync(db, ev.Id, r.Kind, r.PartId is null ? null : await db.TimeParts.AsNoTracking().Where(p => p.Id == r.PartId && p.EventId == ev.Id && p.DeletedAt == null).Select(p => p.SongId).SingleOrDefaultAsync(ct), ct);
        if (users.Count == 0) return;
        var admins = await db.Users.AsNoTracking().Where(u => users.Contains(u.Id)).Select(u => new { u.Id, u.IsAdmin }).ToDictionaryAsync(u => u.Id, u => u.IsAdmin, StringComparer.Ordinal, ct);
        var visible = users.Where(u => NotificationReader.IsVisible(ev, u, admins[u], now)).ToList();
        if (visible.Count == 0) return;
        var devices = (await db.PushDevices.AsNoTracking()
            .Where(d => visible.Contains(d.UserId) && d.SecurityStamp != null && d.SessionHash != null &&
                db.Users.Any(u => u.Id == d.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == d.SecurityStamp) &&
                !db.RevokedAuthSessions.Any(x => x.TokenHash == d.SessionHash))
            .Select(d => new { d.Id, d.UserId, d.Endpoint, d.SecurityStamp, d.SessionHash }).ToListAsync(ct))
            .OrderBy(d => d.UserId, StringComparer.Ordinal).ThenBy(d => d.Id, StringComparer.Ordinal).ToList();
        if (devices.Count == 0) return;
        var rows = await db.Set<EventPushDelivery>().AsNoTracking().Where(d => d.EventId == ev.Id && d.EntryId == r.Id).Select(d => new { d.Id, d.Status, d.SourceFingerprint }).ToDictionaryAsync(d => d.Id, StringComparer.Ordinal, ct);
        var due = r.DueAt!.Value; var added = 0;
        foreach (var d in devices)
        {
            var id = DeliveryId(ev.Id, r.Id, d.UserId, d.Id);
            var binding = ManualPushPlanner.Fingerprint(d.Id, d.Endpoint, d.SecurityStamp, d.SessionHash);
            if (rows.TryGetValue(id, out var old))
            {
                // 予定が変わって取消された未送信の行だけ、新しい予定で再び Pending にする。受理済み・失敗・同じ予定で取消済みの行は触らない（二重に送らない）。
                if (old.Status == "Cancelled" && old.SourceFingerprint != fingerprint)
                    await db.Set<EventPushDelivery>().Where(x => x.Id == id && x.Status == "Cancelled" && x.SourceFingerprint != fingerprint).ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.Status, "Pending").SetProperty(x => x.SourceFingerprint, fingerprint).SetProperty(x => x.DeviceFingerprint, binding).SetProperty(x => x.RuleVersion, ruleVersion)
                        .SetProperty(x => x.Due, due).SetProperty(x => x.Expires, expires).SetProperty(x => x.Attempts, 0).SetProperty(x => x.Error, (string?)null), ct);
                continue;
            }
            db.Set<EventPushDelivery>().Add(new EventPushDelivery
            {
                Id = id, EventId = ev.Id, EntryId = r.Id, Kind = r.Kind, UserId = d.UserId, DeviceId = d.Id, DeviceFingerprint = binding, SourceFingerprint = fingerprint,
                RuleVersion = ruleVersion, Due = due, Expires = expires, Status = "Pending", Attempts = 0
            });
            added++;
        }
        if (added > 0 && await db.SaveChangesAsync(ct) != added) throw new InvalidOperationException("delivery");
        db.ChangeTracker.Clear();
    }
}
