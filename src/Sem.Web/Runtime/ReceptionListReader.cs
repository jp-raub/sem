using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum ReceptionListStatus { Ok, Unauthorized, NotFound, Failed }
public sealed record ReceptionInfo(string State, long Version, string? ReceptionId, string? At, string? ActorDisplayName, string? Method, string? Note);
public sealed record ReceptionLastRead(string At, string ActorDisplayName);
public sealed record ReceptionParticipant(string UserId, string DisplayName, string Reading, string Entry, ReceptionInfo Reception, ReceptionLastRead? LastRead);
public sealed record ReceptionReadRow(string At, string DisplayName, string ActorDisplayName);
public sealed record ReceptionHistoryRow(string ReceptionId, string UserId, string At, string ActorDisplayName, string Method, string? CancelledAt, string? CancelledByDisplayName);
public sealed record ReceptionListView(ReceptionParticipant[] Participants, ReceptionReadRow[] Reads, ReceptionHistoryRow[] History, string? ReadsNext = null, string? HistoryNext = null);
/// <summary>履歴の続き（読取り or 受付完了・取消）の1ページ。Next は次のページの起点（無ければ末尾）。</summary>
public sealed record ReceptionLogPage(ReceptionReadRow[] Reads, ReceptionHistoryRow[] History, string? Next);
public sealed record ReceptionLogResult(ReceptionListStatus Status, ReceptionLogPage? Page = null);
public sealed record ReceptionListResult(ReceptionListStatus Status, ReceptionListView? View = null);

/// <summary>
/// 管理者向けの受付一覧・履歴の読取（WP19 PR⑤）。全体管理者または担当管理者だけ（毎回DBで確認し、claimを信用しない）。非担当・不明は区別せずNotFound。
/// 読取専用（BEGIN DEFERRED の1スナップショット）で、何も書かない。受付QR本体の表（トークンのハッシュ・保護済みトークン）は読まず、メールも選択しない。
/// 受付メモは管理者のこの応答にだけ載る。reads／history は新しい順に先頭の <see cref="Limit"/> 件で、続きがあるときは readsNext／historyNext（起点）を返し、続きは <see cref="ReadLogAsync"/> が同じ件数ずつ返す。
/// </summary>
public sealed class ReceptionListReader(ApplicationDbContext db)
{
    public const int Limit = 200;
    // 生SQLの取得結果（列名＝プロパティ名）。RowId は挿入順（SQLiteの rowid）で、同時刻の行の並びの二次キーにだけ使い、応答へは出さない。トークン・ハッシュ・メールは選ばない。
    sealed record ReceptionRaw(long RowId, string Id, string UserId, string At, string ActorId, string Method, string Note, string? CancelledAt, string? CancelledBy);
    sealed record ReadRaw(long RowId, string Id, string UserId, string ActorId, string At);
    sealed record LastReadRaw(string At, string ActorId);

    /// <summary>入力検査・流量制限の前に呼ぶ権限確認（401／404の優先のため）。一覧の本体は読まない。</summary>
    public async Task<ReceptionListStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct) => (await ReadCoreAsync(s, eventId, false, ct)).Status;

    public Task<ReceptionListResult> ReadAsync(AccountPasskeySession s, string eventId, CancellationToken ct) => ReadCoreAsync(s, eventId, true, ct);

    async Task<ReceptionListResult> ReadCoreAsync(AccountPasskeySession s, string eventId, bool full, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
            if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return new(ReceptionListStatus.Unauthorized);
            var e = await db.SessionEvents.AsNoTracking().Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
            if (e is null || !user.IsAdmin && !e.Admins.Any(x => x.UserId == s.UserId)) return new(ReceptionListStatus.NotFound);
            if (!full) { await snapshot.CommitAsync(ct); return new(ReceptionListStatus.Ok); }

            // 現在の参加者＝削除されていない曲・パート定義の演奏登録者、または観覧者。
            var performers = (await db.SongParts.AsNoTracking().Where(p => p.EventId == eventId && p.AssignedUserId != null &&
                    db.Songs.Any(x => x.Id == p.SongId && x.EventId == eventId && x.DeletedAt == null) &&
                    db.EventPartDefinitions.Any(d => d.Id == p.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null))
                .Select(p => p.AssignedUserId!).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            var spectators = await db.EventSpectators.AsNoTracking().Where(x => x.EventId == eventId).Select(x => x.UserId).ToListAsync(ct);
            var people = performers.Concat(spectators).Distinct(StringComparer.Ordinal).ToArray();

            var versions = await db.EventReceptionStates.AsNoTracking().Where(x => x.EventId == eventId).ToDictionaryAsync(x => x.UserId, x => x.RowVersion, StringComparer.Ordinal, ct);
            // 並びは「At の降順 → rowid の降順」（同じ時刻なら後に書かれた行が先）。At は書込み側が揃える固定のUTC表記（ミリ秒まで）の文字列で Id はランダムのため、Id では決定的な順序にならない。
            // LINQ では rowid を並べ替えに使えないため生SQL（値はすべて補間文字列のパラメーター。LIKE・文字列連結は使わない。保存モデル・migrationは変えない）。
            // 将来のプロバイダー切替（PostgreSQL等）では、ここを挿入順の列（identity／sequence）での並びへ置き換える（docs/ui/RECEPTION-CONNECTION.ja.md）。
            var receptions = await db.Database.SqlQuery<ReceptionRaw>($"""
                SELECT r.rowid AS "RowId", r."Id" AS "Id", r."UserId" AS "UserId", r."At" AS "At", r."ActorId" AS "ActorId", r."Method" AS "Method", r."Note" AS "Note", r."CancelledAt" AS "CancelledAt", r."CancelledBy" AS "CancelledBy"
                FROM "EventReceptions" AS r
                WHERE r."EventId" = {eventId}
                """).ToListAsync(ct);
            // 読取は新しい順に上限だけ取る。念のため時刻の実値で並べ直す（同値は rowid 降順）。
            var limit = Limit;
            var reads = (await db.Database.SqlQuery<ReadRaw>($"""
                    SELECT q.rowid AS "RowId", q."Id" AS "Id", q."UserId" AS "UserId", q."ActorId" AS "ActorId", q."At" AS "At"
                    FROM "EventQrReads" AS q
                    WHERE q."EventId" = {eventId}
                    ORDER BY q."At" DESC, q.rowid DESC
                    LIMIT {limit + 1}
                    """).ToListAsync(ct))
                .OrderByDescending(x => Ticks(x.At)).ThenByDescending(x => x.RowId).ToList();
            string? readsNext = null;
            if (reads.Count > Limit) { reads = reads.Take(Limit).ToList(); readsNext = Cursor(reads[^1].At, reads[^1].RowId); }
            var lastReads = new Dictionary<string, (string At, string Actor)>(StringComparer.Ordinal);
            foreach (var userId in people)
            {
                var last = (await db.Database.SqlQuery<LastReadRaw>($"""
                    SELECT q."At" AS "At", q."ActorId" AS "ActorId"
                    FROM "EventQrReads" AS q
                    WHERE q."EventId" = {eventId} AND q."UserId" = {userId}
                    ORDER BY q."At" DESC, q.rowid DESC
                    LIMIT 1
                    """).ToListAsync(ct)).FirstOrDefault();
                if (last is not null) lastReads[userId] = (last.At, last.ActorId);
            }

            var historyAll = receptions.OrderByDescending(x => Ticks(x.At)).ThenByDescending(x => x.RowId).ToList();
            var history = historyAll.Take(Limit).ToList();
            var historyNext = historyAll.Count > Limit ? Cursor(history[^1].At, history[^1].RowId) : null;
            var ids = people.Concat(reads.SelectMany(x => new[] { x.UserId, x.ActorId })).Concat(receptions.Select(x => x.ActorId)).Concat(history.Where(x => x.CancelledBy is not null).Select(x => x.CancelledBy!))
                .Concat(lastReads.Values.Select(x => x.Actor)).Distinct(StringComparer.Ordinal).ToArray();
            var names = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName }).ToDictionaryAsync(u => u.Id, u => u.DisplayName, StringComparer.Ordinal, ct);
            var readings = await db.UserProfiles.AsNoTracking().Where(p => people.Contains(p.UserId)).Select(p => new { p.UserId, p.Reading }).ToDictionaryAsync(p => p.UserId, p => p.Reading, StringComparer.Ordinal, ct);
            string Name(string id) => names.GetValueOrDefault(id, "不明");

            var rows = people.Select(userId =>
            {
                var active = receptions.Where(x => x.UserId == userId && x.CancelledAt is null).OrderByDescending(x => Ticks(x.At)).ThenByDescending(x => x.RowId).FirstOrDefault();
                var version = versions.GetValueOrDefault(userId);
                var info = active is null ? new ReceptionInfo("none", version, null, null, null, null, null)
                    : new ReceptionInfo("received", version, active.Id, Utc(active.At), Name(active.ActorId), active.Method, active.Note);
                return new ReceptionParticipant(userId, Name(userId), readings.GetValueOrDefault(userId, ""), performers.Contains(userId) ? "performer" : "spectator", info,
                    lastReads.TryGetValue(userId, out var l) ? new ReceptionLastRead(Utc(l.At), Name(l.Actor)) : null);
            }).OrderBy(x => x.Reading.Length > 0 ? x.Reading : x.DisplayName, StringComparer.Ordinal).ThenBy(x => x.DisplayName, StringComparer.Ordinal).ThenBy(x => x.UserId, StringComparer.Ordinal).ToArray();

            await snapshot.CommitAsync(ct);
            return new(ReceptionListStatus.Ok, new ReceptionListView(rows,
                reads.Select(x => new ReceptionReadRow(Utc(x.At), Name(x.UserId), Name(x.ActorId))).ToArray(),
                history.Select(x => new ReceptionHistoryRow(x.Id, x.UserId, Utc(x.At), Name(x.ActorId), x.Method, x.CancelledAt is null ? null : Utc(x.CancelledAt), x.CancelledBy is null ? null : Name(x.CancelledBy))).ToArray(), readsNext, historyNext));
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(ReceptionListStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }


    // ---- 履歴の続き（読取り／受付完了・取消）：起点（Cursor）より古い行を、新しい順に Limit 件。権限・流量の扱いは一覧と同じ（毎回DBで確認）。 ----
    public const string KindReads = "reads", KindHistory = "history";
    static readonly System.Text.RegularExpressions.Regex CursorShape = new(@"^[0-9TZ:.\-]{10,40}\|[0-9]{1,18}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    public static bool CursorValid(string? c) => c is null || c.Length <= 80 && CursorShape.IsMatch(c);
    static string Cursor(string at, long row) => at + "|" + row.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public async Task<ReceptionLogResult> ReadLogAsync(AccountPasskeySession s, string eventId, string kind, string? cursor, CancellationToken ct)
    {
        if (kind is not (KindReads or KindHistory) || !CursorValid(cursor)) return new(ReceptionListStatus.Failed);
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
            if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return new(ReceptionListStatus.Unauthorized);
            var e = await db.SessionEvents.AsNoTracking().Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
            if (e is null || !user.IsAdmin && !e.Admins.Any(x => x.UserId == s.UserId)) return new(ReceptionListStatus.NotFound);
            var has = cursor is null ? 0 : 1;
            var cut = cursor?.Split('|')[0] ?? "";
            var row = cursor is null ? 0L : long.Parse(cursor.Split('|')[1], System.Globalization.CultureInfo.InvariantCulture);
            var take = Limit + 1;
            ReceptionReadRow[] reads = [];
            ReceptionHistoryRow[] history = [];
            string? next = null;
            if (kind == KindReads)
            {
                var raws = await db.Database.SqlQuery<ReadRaw>($"""
                    SELECT q.rowid AS "RowId", q."Id" AS "Id", q."UserId" AS "UserId", q."ActorId" AS "ActorId", q."At" AS "At"
                    FROM "EventQrReads" AS q
                    WHERE q."EventId" = {eventId} AND ({has} = 0 OR q."At" < {cut} OR (q."At" = {cut} AND q.rowid < {row}))
                    ORDER BY q."At" DESC, q.rowid DESC
                    LIMIT {take}
                    """).ToListAsync(ct);
                if (raws.Count > Limit) { raws = raws.Take(Limit).ToList(); next = Cursor(raws[^1].At, raws[^1].RowId); }
                var names = await Names(raws.SelectMany(x => new[] { x.UserId, x.ActorId }), ct);
                reads = raws.Select(x => new ReceptionReadRow(Utc(x.At), names.GetValueOrDefault(x.UserId, "不明"), names.GetValueOrDefault(x.ActorId, "不明"))).ToArray();
            }
            else
            {
                var raws = await db.Database.SqlQuery<ReceptionRaw>($"""
                    SELECT r.rowid AS "RowId", r."Id" AS "Id", r."UserId" AS "UserId", r."At" AS "At", r."ActorId" AS "ActorId", r."Method" AS "Method", r."Note" AS "Note", r."CancelledAt" AS "CancelledAt", r."CancelledBy" AS "CancelledBy"
                    FROM "EventReceptions" AS r
                    WHERE r."EventId" = {eventId} AND ({has} = 0 OR r."At" < {cut} OR (r."At" = {cut} AND r.rowid < {row}))
                    ORDER BY r."At" DESC, r.rowid DESC
                    LIMIT {take}
                    """).ToListAsync(ct);
                if (raws.Count > Limit) { raws = raws.Take(Limit).ToList(); next = Cursor(raws[^1].At, raws[^1].RowId); }
                var names = await Names(raws.SelectMany(x => new[] { x.UserId, x.ActorId, x.CancelledBy ?? x.ActorId }), ct);
                string Name(string id) => names.GetValueOrDefault(id, "不明");
                history = raws.Select(x => new ReceptionHistoryRow(x.Id, x.UserId, Utc(x.At), Name(x.ActorId), x.Method, x.CancelledAt is null ? null : Utc(x.CancelledAt), x.CancelledBy is null ? null : Name(x.CancelledBy))).ToArray();
            }
            await snapshot.CommitAsync(ct);
            return new(ReceptionListStatus.Ok, new ReceptionLogPage(reads, history, next));
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException or FormatException or OverflowException) { return new(ReceptionListStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<Dictionary<string, string>> Names(IEnumerable<string> ids, CancellationToken ct)
    {
        var all = ids.Distinct(StringComparer.Ordinal).ToArray();
        return await db.Users.AsNoTracking().Where(u => all.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName }).ToDictionaryAsync(u => u.Id, u => u.DisplayName, StringComparer.Ordinal, ct);
    }

    static long Ticks(string at) => EventListReader.Instant(at)?.UtcTicks ?? long.MinValue;
    static string Utc(string at) => EventListReader.Instant(at)?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") ?? at;
}
