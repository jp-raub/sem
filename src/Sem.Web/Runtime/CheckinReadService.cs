using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum CheckinReadStatus { Ok, Unauthorized, NotFound, InvalidQr, Conflict, Failed }

public sealed record CheckinReadSong(string Title, string[] Parts);
/// <summary>画面に出す参加者の表示用の情報だけ（メール・内部の鍵・トークンは含めない）。</summary>
public sealed record CheckinReadParticipant(string UserId, string DisplayName, string Reading, CheckinReadSong[] Songs, bool SpectatorOnly);
/// <summary><c>State</c> は none／received。<c>Method</c> は QR／Manual。受付が無い間は At・ActorDisplayName・Method が null。</summary>
public sealed record CheckinReadReception(string State, long Version, string? At, string? ActorDisplayName, string? Method);
public sealed record CheckinReadOutcome(string ReadId, string ReadAt, string ActorDisplayName, CheckinReadParticipant Participant, CheckinReadReception Reception);
public sealed record CheckinReadResult(CheckinReadStatus Status, CheckinReadOutcome? Outcome = null, string? Code = null);

/// <summary>
/// 管理者によるQR読取の記録（WP19 PR②）。<b>読取だけを記録し、受付状態（<c>EventReceptions</c>・<c>EventReceptionStates</c>）は書かない。</b>受付完了はPR③。
/// <c>EventQrReads</c> を書く経路はこのサービスだけ。権限は <c>EventReleaseService.AuthorizeCoreAsync</c> と同型（全体管理者または担当管理者・毎回DB確認。非担当・不明は同じNotFound）。
/// BEGIN IMMEDIATE の1トランザクション：操作者・権限の再確認 → 冪等照合 → トークンのハッシュで受付QRを検索（このイベントの行・有効な本人・現在の参加者・期限内）→
/// <c>EventQrReads</c>（読取時の版を <c>TokenVersion</c> へ）・<c>EventQrOperations</c>（Kind=Read）・<c>Audits</c>（種類だけ）→ 同じコミット。
/// 無効なQR（行なし・別イベント・本人無効・非参加者・期限切れ・旧版・再発行後）は区別せず <see cref="CheckinReadStatus.InvalidQr"/>（何も書かない）。トークンは入力のハッシュ化にだけ使い、保存・監査・ログへ渡さない。
/// 冪等性（migrationなし）：<c>EventQrOperations.Id = "qrr:" + H(操作者|イベント|operationId)</c>、<c>RequestHash = SHA-256("read|" + トークンのハッシュ)</c>、<c>ResultJson = {readId}</c>。同じ内容は元の読取を返し、別内容は Conflict operationId。
/// </summary>
public sealed class CheckinReadService(ApplicationDbContext db, TimeProvider clock)
{
    public const string ReadAction = "CheckinQrRead";
    const string KeyPrefix = "qrr:";

    sealed class Abort(CheckinReadResult result) : Exception { public CheckinReadResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    // 通常セッションの再確認と、対象イベントの管理権限（全体管理者または担当管理者）。非担当・不明は同じNotFound。Hiddenでも管理者は対象にできる。
    async Task<(CheckinReadStatus Status, SessionEvent? Event, string ActorName)> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin, u.DisplayName }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (CheckinReadStatus.Unauthorized, null, "");
        var e = await db.SessionEvents.AsNoTracking().Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is null || !user.IsAdmin && !e.Admins.Any(x => x.UserId == s.UserId)) return (CheckinReadStatus.NotFound, null, "");
        return (CheckinReadStatus.Ok, e, user.DisplayName);
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<CheckinReadStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, _, _) = await AuthorizeCoreAsync(s, eventId, ct);
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return CheckinReadStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public Task<CheckinReadResult> RecordAsync(AccountPasskeySession s, string eventId, string operationId, string token, CancellationToken ct) => RecordAsync(s, eventId, operationId, token, false, ct);

    /// <summary><paramref name="credential"/> は、QRのトークン（43文字）か、受付コード（8桁。<paramref name="isCode"/>）。どちらも同じ受付QRの行を引き、同じ読取りとして記録する。</summary>
    public async Task<CheckinReadResult> RecordAsync(AccountPasskeySession s, string eventId, string operationId, string credential, bool isCode, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、判定と追加の間に他の読取・再発行が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await RecordCoreAsync(s, eventId, operationId, credential, isCode, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or JsonException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(CheckinReadStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<CheckinReadResult> RecordCoreAsync(AccountPasskeySession s, string eventId, string operationId, string credential, bool isCode, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var (status, e, actorName) = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != CheckinReadStatus.Ok) throw new Abort(new(status));
        var me = s.UserId;
        // 資格情報のハッシュ。トークンは従来どおり（冪等の照合も同じ形）。受付コードはイベントごとに別のハッシュで、要求の形にも "code|" を足して区別する。
        var tokenHash = isCode ? CheckinQrService.HashOfCode(eventId, credential) : CheckinQrService.HashOf(credential);

        // 冪等：同じ（操作者, イベント, operationId）の記録があれば、同じQRのときだけ元の読取を返す（別内容は409 operationId）。
        var operationKey = KeyPrefix + H(me + "|" + eventId + "|" + operationId);
        var requestHash = AuthenticationSession.Hash((isCode ? "read|code|" : "read|") + tokenHash);
        var previous = await db.EventQrOperations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == operationKey, ct);
        if (previous is not null)
        {
            if (previous.RequestHash != requestHash || previous.EventId != eventId || previous.ActorId != me || previous.Kind != "Read") throw new Abort(new(CheckinReadStatus.Conflict, Code: "operationId"));
            string readId;
            using (var stored = JsonDocument.Parse(previous.ResultJson)) readId = stored.RootElement.GetProperty("readId").GetString() ?? "";
            var read = await db.EventQrReads.AsNoTracking().Where(r => r.Id == readId && r.EventId == eventId && r.ActorId == me).Select(r => new { r.UserId, r.At }).SingleOrDefaultAsync(ct);
            if (read is null) throw new Abort(new(CheckinReadStatus.Failed));
            return new(CheckinReadStatus.Ok, await OutcomeAsync(eventId, readId, read.At, actorName, read.UserId, ct));
        }

        // 受付QRの検索（このイベントの行だけ）。行なし・別イベント・旧版（再発行でハッシュが置換済み）は区別しない。
        var qr = await db.EventParticipantQrs.AsNoTracking().Where(q => q.EventId == eventId && (isCode ? q.ShortCodeHash == tokenHash : q.TokenHash == tokenHash))
            .Select(q => new { q.UserId, q.RowVersion }).SingleOrDefaultAsync(ct);
        if (qr is null || CheckinQrService.ExpiryOf(e!.ScheduledDate) is not { } expiry || now > expiry) throw new Abort(new(CheckinReadStatus.InvalidQr));
        var holder = qr.UserId;
        if (!await db.Users.AsNoTracking().AnyAsync(u => u.Id == holder && u.Enabled && u.EmailConfirmed, ct)) throw new Abort(new(CheckinReadStatus.InvalidQr));
        var participant = await db.SongParts.AsNoTracking().AnyAsync(p => p.EventId == eventId && p.AssignedUserId == holder &&
                              db.Songs.Any(x => x.Id == p.SongId && x.EventId == eventId && x.DeletedAt == null) &&
                              db.EventPartDefinitions.Any(d => d.Id == p.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null), ct) ||
                          await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == holder, ct);
        if (!participant) throw new Abort(new(CheckinReadStatus.InvalidQr));

        // 読取だけを記録する（受付状態は書かない）。TokenVersion は読取時の版（受付完了で再発行後の旧QRを弾くために使う）。
        var newReadId = Guid.NewGuid().ToString("D");
        var stamp = ProfileQrService.Format(now);
        db.EventQrReads.Add(new EventQrRead { Id = newReadId, EventId = eventId, UserId = holder, ActorId = me, TokenVersion = qr.RowVersion, At = stamp });
        db.EventQrOperations.Add(new EventQrOperation
        {
            Id = operationKey, EventId = eventId, ActorId = me, Kind = "Read", RequestHash = requestHash, ResultJson = JsonSerializer.Serialize(new { readId = newReadId })
        });
        // 監査：読取の事実だけ（EntityIdはイベントID）。トークン・ハッシュ・参加者・名前は書かない。同じコミット。
        db.Audits.Add(new Audit { ActorId = me, Action = ReadAction, EntityId = eventId, At = now.ToUnixTimeSeconds() });
        var expectedWrites = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expectedWrites) throw new Abort(new(CheckinReadStatus.Failed));
        db.ChangeTracker.Clear();
        return new(CheckinReadStatus.Ok, await OutcomeAsync(eventId, newReadId, stamp, actorName, holder, ct));
    }

    // 応答用の参加者・受付状態の表示（読むだけ。メール・トークンは選択しない）。
    async Task<CheckinReadOutcome> OutcomeAsync(string eventId, string readId, string readAt, string actorName, string userId, CancellationToken ct)
    {
        var displayName = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.DisplayName).SingleAsync(ct);
        var reading = await db.UserProfiles.AsNoTracking().Where(u => u.UserId == userId).Select(u => u.Reading).SingleOrDefaultAsync(ct) ?? "";
        var assigned = await db.SongParts.AsNoTracking().Where(p => p.EventId == eventId && p.AssignedUserId == userId).Select(p => new { p.SongId, p.PartDefinitionId }).ToListAsync(ct);
        var songRows = await db.Songs.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).Select(x => new { x.Id, x.Title, x.SortOrder }).ToListAsync(ct);
        var definitions = (await db.EventPartDefinitions.AsNoTracking().Where(d => d.EventId == eventId && d.DeletedAt == null).Select(d => new { d.Id, d.Name, d.SortOrder }).ToListAsync(ct))
            .ToDictionary(d => d.Id, StringComparer.Ordinal);
        var songs = songRows.Where(x => assigned.Any(a => a.SongId == x.Id)).OrderBy(x => x.SortOrder).ThenBy(x => x.Title, StringComparer.Ordinal)
            .Select(x => new CheckinReadSong(x.Title, assigned.Where(a => a.SongId == x.Id && definitions.ContainsKey(a.PartDefinitionId))
                .Select(a => definitions[a.PartDefinitionId]).OrderBy(d => d.SortOrder).ThenBy(d => d.Name, StringComparer.Ordinal).Select(d => d.Name).ToArray()))
            .Where(x => x.Parts.Length > 0).ToArray();
        var version = await db.EventReceptionStates.AsNoTracking().Where(x => x.EventId == eventId && x.UserId == userId).Select(x => (long?)x.RowVersion).SingleOrDefaultAsync(ct) ?? 0;
        var active = await db.EventReceptions.AsNoTracking().Where(r => r.EventId == eventId && r.UserId == userId && r.CancelledAt == null)
            .Select(r => new { r.At, r.Method, r.ActorId }).SingleOrDefaultAsync(ct);
        var actorOfReception = active is null ? null : await db.Users.AsNoTracking().Where(u => u.Id == active.ActorId).Select(u => u.DisplayName).SingleOrDefaultAsync(ct);
        var reception = active is null ? new CheckinReadReception("none", version, null, null, null) : new CheckinReadReception("received", version, active.At, actorOfReception, active.Method);
        return new(readId, readAt, actorName, new CheckinReadParticipant(userId, displayName, reading, songs, songs.Length == 0), reception);
    }
}
