using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum StartPreferenceStatus { Ok, Unauthorized, NotFound, Failed, ScopeAll }

/// <summary>開始通知の保存結果。<c>Version</c> は行が無い（OFFが既定値のまま）なら 0。</summary>
public sealed record StartPreferenceResult(StartPreferenceStatus Status, bool Enabled = false, long Version = 0);

/// <summary>
/// 本人の開始通知（パートごとON/OFF）の保存（WP24 PR③。UIは未接続）。<c>PartStartPreferences</c> を書く経路はこのサービスだけ。対象は常に通常セッションの本人の行だけで、他人の設定は読まず・変えない。
/// BEGIN IMMEDIATE の1トランザクション：通常セッション再確認 → イベントが本人に見えること（<see cref="NotificationReader.IsVisible"/>＝通知の読取と同じ判定。Hiddenで担当外・不存在は区別せず NotFound）→
/// パートが現在のタイムテーブル行にあること（なければ NotFound）→ 本人の行を読んで判定：行なし＆OFF＝何も書かない（Version 0）／行なし＆ON＝Version 1で挿入（ArmedAt＝現在、ArmedProgressVersion＝進行の RowVersion（進行の行が無ければnull））／
/// 同値＝変更なし／値違い＝<c>WHERE Version = 読んだ値</c> の条件付きUPDATE（Version+1・ChangedAt更新・ONでArmed 2列を設定・OFFでnull）。行数が1でなければ読み直して現状値で再判定する（上限3回、なお競合なら変更せず失敗）。
/// Push購読の有無は条件にしない。時刻は <see cref="TimeProvider"/> の Unix 秒。個人の状態のため監査・ログへは書かない。
/// </summary>
public sealed class StartNotificationService(ApplicationDbContext db, TimeProvider clock)
{
    public const int PartIdMax = 100, EventIdMax = 128, Attempts = 3;

    sealed class Abort(StartPreferenceResult result) : Exception { public StartPreferenceResult Result { get; } = result; }

    public async Task<StartPreferenceResult> SaveAsync(AccountPasskeySession s, string eventId, string partId, bool enabled, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await CoreAsync(s, eventId, partId, enabled, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or System.ComponentModel.DataAnnotations.ValidationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(StartPreferenceStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<StartPreferenceResult> CoreAsync(AccountPasskeySession s, string eventId, string partId, bool enabled, CancellationToken ct)
    {
        var actor = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (actor is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) throw new Abort(new(StartPreferenceStatus.Unauthorized));
        var now = clock.GetUtcNow();
        var e = await db.SessionEvents.AsNoTracking().Include(x => x.Phases).Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is null || !NotificationReader.IsVisible(e, s.UserId, actor.IsAdmin, now)) throw new Abort(new(StartPreferenceStatus.NotFound));
        var timetable = await NotificationReader.LoadTimetableAsync(db, e, ct);
        if (timetable is null || !timetable.Rows.Any(r => r.Id == partId)) throw new Abort(new(StartPreferenceStatus.NotFound));

        // 範囲「全曲一括」（T66）のイベントでは、曲ごとの指定は選べない（設定の範囲を曲単位へ戻してから）。OFFにする操作だけは通す。
        if (enabled && await db.Set<EventNotificationSetting>().AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == s.UserId && x.PartStartScope == PartStartScopes.All, ct)) throw new Abort(new(StartPreferenceStatus.ScopeAll));
        var unix = now.ToUnixTimeSeconds();
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var row = await db.Set<PartStartPreference>().AsNoTracking().Where(p => p.EventId == eventId && p.UserId == s.UserId && p.PartId == partId)
                .Select(p => new { p.Enabled, p.Version }).SingleOrDefaultAsync(ct);
            if (row is null)
            {
                if (!enabled) return new(StartPreferenceStatus.Ok, false, 0); // OFFが既定値。行は作らない。
                db.Set<PartStartPreference>().Add(new PartStartPreference { EventId = eventId, UserId = s.UserId, PartId = partId, Enabled = true, Version = 1, ChangedAt = unix, ArmedAt = unix, ArmedProgressVersion = await ProgressVersionAsync(eventId, ct) });
                try { await db.SaveChangesAsync(ct); db.ChangeTracker.Clear(); return new(StartPreferenceStatus.Ok, true, 1); }
                catch (DbUpdateException) { db.ChangeTracker.Clear(); continue; } // 同じ主キーが先に作られた（書込みは直列化されるため通常は起きない）。読み直す。
            }
            if (row.Enabled == enabled) return new(StartPreferenceStatus.Ok, enabled, row.Version);
            var old = row.Version;
            var progress = enabled ? await ProgressVersionAsync(eventId, ct) : null;
            var updated = await db.Set<PartStartPreference>().Where(p => p.EventId == eventId && p.UserId == s.UserId && p.PartId == partId && p.Version == old)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Enabled, enabled).SetProperty(p => p.Version, old + 1).SetProperty(p => p.ChangedAt, unix)
                    .SetProperty(p => p.ArmedAt, enabled ? unix : (long?)null).SetProperty(p => p.ArmedProgressVersion, progress), ct);
            if (updated == 1) return new(StartPreferenceStatus.Ok, enabled, old + 1);
            if (updated > 1) throw new Abort(new(StartPreferenceStatus.Failed));
        }
        throw new Abort(new(StartPreferenceStatus.Failed)); // 競合が解消しない場合は変更せず失敗（固定語の500）
    }

    // 進行の行が無いイベントはnull（まだ進行が始まっていない）。
    async Task<long?> ProgressVersionAsync(string eventId, CancellationToken ct) =>
        await db.EventProgressStates.AsNoTracking().Where(p => p.EventId == eventId).Select(p => (long?)p.RowVersion).SingleOrDefaultAsync(ct);
}
