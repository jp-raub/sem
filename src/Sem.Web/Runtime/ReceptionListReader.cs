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
public sealed record ReceptionListView(ReceptionParticipant[] Participants, ReceptionReadRow[] Reads, ReceptionHistoryRow[] History);
public sealed record ReceptionListResult(ReceptionListStatus Status, ReceptionListView? View = null);

/// <summary>
/// 管理者向けの受付一覧・履歴の読取（WP19 PR⑤）。全体管理者または担当管理者だけ（毎回DBで確認し、claimを信用しない）。非担当・不明は区別せずNotFound。
/// 読取専用（BEGIN DEFERRED の1スナップショット）で、何も書かない。受付QR本体の表（トークンのハッシュ・保護済みトークン）は読まず、メールも選択しない。
/// 受付メモは管理者のこの応答にだけ載る。reads／history は新しい順に最大 <see cref="Limit"/> 件。
/// </summary>
public sealed class ReceptionListReader(ApplicationDbContext db)
{
    public const int Limit = 200;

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
            var receptions = await db.EventReceptions.AsNoTracking().Where(x => x.EventId == eventId).Select(x => new { x.Id, x.UserId, x.At, x.ActorId, x.Method, x.Note, x.CancelledAt, x.CancelledBy }).ToListAsync(ct);
            // 読取は新しい順に上限だけ取る（保存形式は書込み側が揃える固定のUTC表記。同時刻はID順）。念のため時刻の実値で並べ直す。
            var reads = (await db.EventQrReads.AsNoTracking().Where(x => x.EventId == eventId).OrderByDescending(x => x.At).ThenByDescending(x => x.Id).Take(Limit)
                    .Select(x => new { x.Id, x.UserId, x.ActorId, x.At }).ToListAsync(ct))
                .OrderByDescending(x => Ticks(x.At)).ThenByDescending(x => x.Id, StringComparer.Ordinal).ToList();
            var lastReads = new Dictionary<string, (string At, string Actor)>(StringComparer.Ordinal);
            foreach (var userId in people)
            {
                var last = await db.EventQrReads.AsNoTracking().Where(x => x.EventId == eventId && x.UserId == userId).OrderByDescending(x => x.At).ThenByDescending(x => x.Id)
                    .Select(x => new { x.At, x.ActorId }).FirstOrDefaultAsync(ct);
                if (last is not null) lastReads[userId] = (last.At, last.ActorId);
            }

            var history = receptions.OrderByDescending(x => Ticks(x.At)).ThenByDescending(x => x.Id, StringComparer.Ordinal).Take(Limit).ToList();
            var ids = people.Concat(reads.SelectMany(x => new[] { x.UserId, x.ActorId })).Concat(receptions.Select(x => x.ActorId)).Concat(history.Where(x => x.CancelledBy is not null).Select(x => x.CancelledBy!))
                .Concat(lastReads.Values.Select(x => x.Actor)).Distinct(StringComparer.Ordinal).ToArray();
            var names = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName }).ToDictionaryAsync(u => u.Id, u => u.DisplayName, StringComparer.Ordinal, ct);
            var readings = await db.UserProfiles.AsNoTracking().Where(p => people.Contains(p.UserId)).Select(p => new { p.UserId, p.Reading }).ToDictionaryAsync(p => p.UserId, p => p.Reading, StringComparer.Ordinal, ct);
            string Name(string id) => names.GetValueOrDefault(id, "不明");

            var rows = people.Select(userId =>
            {
                var active = receptions.Where(x => x.UserId == userId && x.CancelledAt is null).OrderByDescending(x => Ticks(x.At)).ThenByDescending(x => x.Id, StringComparer.Ordinal).FirstOrDefault();
                var version = versions.GetValueOrDefault(userId);
                var info = active is null ? new ReceptionInfo("none", version, null, null, null, null, null)
                    : new ReceptionInfo("received", version, active.Id, Utc(active.At), Name(active.ActorId), active.Method, active.Note);
                return new ReceptionParticipant(userId, Name(userId), readings.GetValueOrDefault(userId, ""), performers.Contains(userId) ? "performer" : "spectator", info,
                    lastReads.TryGetValue(userId, out var l) ? new ReceptionLastRead(Utc(l.At), Name(l.Actor)) : null);
            }).OrderBy(x => x.Reading.Length > 0 ? x.Reading : x.DisplayName, StringComparer.Ordinal).ThenBy(x => x.DisplayName, StringComparer.Ordinal).ThenBy(x => x.UserId, StringComparer.Ordinal).ToArray();

            await snapshot.CommitAsync(ct);
            return new(ReceptionListStatus.Ok, new ReceptionListView(rows,
                reads.Select(x => new ReceptionReadRow(Utc(x.At), Name(x.UserId), Name(x.ActorId))).ToArray(),
                history.Select(x => new ReceptionHistoryRow(x.Id, x.UserId, Utc(x.At), Name(x.ActorId), x.Method, x.CancelledAt is null ? null : Utc(x.CancelledAt), x.CancelledBy is null ? null : Name(x.CancelledBy))).ToArray()));
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(ReceptionListStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    static long Ticks(string at) => EventListReader.Instant(at)?.UtcTicks ?? long.MinValue;
    static string Utc(string at) => EventListReader.Instant(at)?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") ?? at;
}
