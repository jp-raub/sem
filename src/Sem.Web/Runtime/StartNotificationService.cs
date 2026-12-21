using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum StartPreferenceStatus { Ok, Unauthorized, NotFound, Failed }

/// <summary>開始通知の保存結果。<c>Version</c> は行が無い（OFFが既定値のまま）なら 0。</summary>
public sealed record StartPreferenceResult(StartPreferenceStatus Status, bool Enabled = false, long Version = 0);

/// <summary>一括設定の結果。<c>Parts</c> は設定後の各曲（Kind=Song の行）のON/OFF。</summary>
public sealed record StartBulkResult(StartPreferenceStatus Status, IReadOnlyList<KeyValuePair<string, bool>>? Parts = null);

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

        return await UpsertAsync(s.UserId, eventId, partId, enabled, now.ToUnixTimeSeconds(), ct);
    }

    /// <summary>本人×パートの1行を書く（BEGIN IMMEDIATE の中で呼ぶ）。個別の保存と一括設定で共通。</summary>
    async Task<StartPreferenceResult> UpsertAsync(string userId, string eventId, string partId, bool enabled, long unix, CancellationToken ct)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var row = await db.Set<PartStartPreference>().AsNoTracking().Where(p => p.EventId == eventId && p.UserId == userId && p.PartId == partId)
                .Select(p => new { p.Enabled, p.Version }).SingleOrDefaultAsync(ct);
            if (row is null)
            {
                if (!enabled) return new(StartPreferenceStatus.Ok, false, 0); // OFFが既定値。行は作らない。
                db.Set<PartStartPreference>().Add(new PartStartPreference { EventId = eventId, UserId = userId, PartId = partId, Enabled = true, Version = 1, ChangedAt = unix, ArmedAt = unix, ArmedProgressVersion = await ProgressVersionAsync(eventId, ct) });
                try { await db.SaveChangesAsync(ct); db.ChangeTracker.Clear(); return new(StartPreferenceStatus.Ok, true, 1); }
                catch (DbUpdateException) { db.ChangeTracker.Clear(); continue; } // 同じ主キーが先に作られた（書込みは直列化されるため通常は起きない）。読み直す。
            }
            if (row.Enabled == enabled) return new(StartPreferenceStatus.Ok, enabled, row.Version);
            var old = row.Version;
            var progress = enabled ? await ProgressVersionAsync(eventId, ct) : null;
            var updated = await db.Set<PartStartPreference>().Where(p => p.EventId == eventId && p.UserId == userId && p.PartId == partId && p.Version == old)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Enabled, enabled).SetProperty(p => p.Version, old + 1).SetProperty(p => p.ChangedAt, unix)
                    .SetProperty(p => p.ArmedAt, enabled ? unix : (long?)null).SetProperty(p => p.ArmedProgressVersion, progress), ct);
            if (updated == 1) return new(StartPreferenceStatus.Ok, enabled, old + 1);
            if (updated > 1) throw new Abort(new(StartPreferenceStatus.Failed));
        }
        throw new Abort(new(StartPreferenceStatus.Failed)); // 競合が解消しない場合は変更せず失敗（固定語の500）
    }

    public const string ModeAll = "All", ModeMine = "Mine";

    /// <summary>
    /// 一括設定（T66）：「全曲」＝現在のタイムテーブルの全曲（Kind=Song）をON／「自分が演奏者」＝本人が演奏者として割り当てられた曲だけON・ほかの曲はOFF（見学登録だけの曲は含めない）。
    /// 状態（範囲）は保存せず、各曲の設定（<c>PartStartPreferences</c>）をその場で書き換えるだけ。ONにした曲はその時刻を基準にし、それより前に始まった曲は通知しない（曲ごとのONと同じ扱い）。
    /// 全曲を1つのトランザクションで書き、1曲でも失敗すれば全体を巻き戻す。曲以外の行は変えない。
    /// </summary>
    public async Task<StartBulkResult> SaveBulkAsync(AccountPasskeySession s, string eventId, string mode, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var actor = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
                if (actor is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) throw new Abort(new(StartPreferenceStatus.Unauthorized));
                var now = clock.GetUtcNow();
                var e = await db.SessionEvents.AsNoTracking().Include(x => x.Phases).Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
                if (e is null || !NotificationReader.IsVisible(e, s.UserId, actor.IsAdmin, now)) throw new Abort(new(StartPreferenceStatus.NotFound));
                var timetable = await NotificationReader.LoadTimetableAsync(db, e, ct);
                if (timetable is null) throw new Abort(new(StartPreferenceStatus.NotFound));
                var songs = timetable.Rows.Where(r => r.Kind == "Song").Select(r => r.Id).ToArray();
                var mine = mode == ModeMine
                    ? (await db.Set<TimePart>().AsNoTracking().Where(t => t.EventId == eventId && t.Kind == "Song" && t.DeletedAt == null && songs.Contains(t.Id) &&
                        db.Set<SongPart>().Any(sp => sp.EventId == eventId && sp.SongId == t.SongId && sp.AssignedUserId == s.UserId)).Select(t => t.Id).ToListAsync(ct)).ToHashSet()
                    : null;
                var unix = now.ToUnixTimeSeconds();
                var parts = new List<KeyValuePair<string, bool>>(songs.Length);
                foreach (var id in songs)
                {
                    var want = mine is null || mine.Contains(id);
                    var r = await UpsertAsync(s.UserId, eventId, id, want, unix, ct);
                    if (r.Status != StartPreferenceStatus.Ok) throw new Abort(new(r.Status));
                    parts.Add(new(id, r.Enabled));
                }
                await transaction.CommitAsync(ct);
                return new(StartPreferenceStatus.Ok, parts);
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return new(abort.Result.Status); }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or System.ComponentModel.DataAnnotations.ValidationException)
            {
                await transaction.RollbackAsync(ct);
                return new(StartPreferenceStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    // 進行の行が無いイベントはnull（まだ進行が始まっていない）。
    async Task<long?> ProgressVersionAsync(string eventId, CancellationToken ct) =>
        await db.EventProgressStates.AsNoTracking().Where(p => p.EventId == eventId).Select(p => (long?)p.RowVersion).SingleOrDefaultAsync(ct);
}
