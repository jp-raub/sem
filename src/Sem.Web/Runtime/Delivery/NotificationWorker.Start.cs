using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 本人の開始通知（Kind=PartStart。WP25 PR⑨）の送信直前の再確認。claim／lease／確定は <c>NotificationWorker.Scheduled.cs</c> と共通で、再確認だけが異なる（予約・ルールではなく、本人の設定と実開始の記録で判定する）。
/// 満たさなければ送らず Cancelled：期限内・本人の設定がまだONで Version（配信の RuleVersion）が一致・利用者が有効かつメール確認済み・<see cref="NotificationReader.IsVisible"/>・ON後の実開始（実開始の時刻 ≥ ArmedAt・進行の版 &gt; ArmedProgressVersion）が記録済みで指紋が一致・パートが現在もタイムテーブルにある・
/// 端末が存在し束縛の指紋一致・SecurityStamp一致・セッション失効なし。読むのは本人の設定の行と、そのパートの記録だけ（他人の設定は読まない）。
/// </summary>
public sealed partial class NotificationWorker
{
    static async Task<Verdict> VerifyStartAsync(ApplicationDbContext db, EventPushDelivery row, DateTimeOffset now, CancellationToken ct)
    {
        if (!row.EntryId.StartsWith(StartNotificationScheduler.EntryPrefix, StringComparison.Ordinal)) return new(Cancelled, StartNotificationScheduler.Changed);
        var partId = row.EntryId[StartNotificationScheduler.EntryPrefix.Length..];
        var pref = await db.Set<PartStartPreference>().AsNoTracking().Where(p => p.EventId == row.EventId && p.UserId == row.UserId && p.PartId == partId)
            .Select(p => new { p.Enabled, p.Version, p.ArmedAt, p.ArmedProgressVersion }).SingleOrDefaultAsync(ct);
        if (pref is not { Enabled: true } || pref.Version != row.RuleVersion || pref.ArmedAt is null) return new(Cancelled, "Preference");
        var user = await db.Users.AsNoTracking().Where(u => u.Id == row.UserId).Select(u => new { u.Enabled, u.EmailConfirmed, u.SecurityStamp, u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || !user.Enabled || !user.EmailConfirmed) return new(Cancelled, "User");
        var ev = await db.SessionEvents.AsNoTracking().Include(e => e.Phases).Include(e => e.Admins).SingleOrDefaultAsync(e => e.Id == row.EventId, ct);
        if (ev is null || !NotificationReader.IsVisible(ev, row.UserId, user.IsAdmin, now)) return new(Cancelled, "NotVisible");
        var progress = await db.EventProgressStates.AsNoTracking().Where(p => p.EventId == row.EventId).Select(p => (long?)p.RowVersion).SingleOrDefaultAsync(ct);
        var mark = await db.ProgressMarks.AsNoTracking().Where(m => m.EventId == row.EventId && m.PartId == partId && m.Point == "Start").Select(m => m.At).SingleOrDefaultAsync(ct);
        if (ProgressCalculator.Parse(mark)?.ToUnixTimeSeconds() is not { } actual || progress is not { } version || version <= (pref.ArmedProgressVersion ?? 0) || actual < pref.ArmedAt ||
            StartNotificationScheduler.Fingerprint(row.EventId, partId, row.UserId, actual) != row.SourceFingerprint) return new(Cancelled, StartNotificationScheduler.Changed); // ON前の実開始・記録の変更は送らない
        CalculatedTimetable? table;
        try { table = await NotificationReader.LoadTimetableAsync(db, ev, ct); }
        catch (System.ComponentModel.DataAnnotations.ValidationException) { table = null; }
        if (table is null || !table.Rows.Any(r => r.Id == partId)) return new(Cancelled, "Part");
        var device = await db.PushDevices.AsNoTracking().Where(d => d.Id == row.DeviceId).Select(d => new { d.Id, d.UserId, d.Endpoint, d.SecurityStamp, d.SessionHash, d.P256dh, d.Auth }).SingleOrDefaultAsync(ct);
        if (device is null) return new(Cancelled, "NoDevice");
        if (device.UserId != row.UserId || ManualPushPlanner.Fingerprint(device.Id, device.Endpoint, device.SecurityStamp, device.SessionHash) != row.DeviceFingerprint) return new(Cancelled, "DeviceChanged");
        if (device.SecurityStamp is null || device.SecurityStamp != user.SecurityStamp) return new(Cancelled, "Stamp");
        if (device.SessionHash is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == device.SessionHash, ct)) return new(Cancelled, "Session");
        return new(null, "Send", device.Endpoint, MessageOf(row.Kind), new SealedKeys(device.P256dh, device.Auth));
    }
}
