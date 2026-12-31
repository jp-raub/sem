using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum ReceptionCompleteStatus { Ok, Unauthorized, NotFound, Conflict, Failed }

/// <summary>受付完了の結果。<c>Replayed</c> は同じ操作番号の再送で元の結果を返したとき true。</summary>
public sealed record ReceptionCompleteOutcome(string ReceptionId, string UserId, string Method, string At, long Version, bool Replayed);
/// <summary>
/// <c>Code</c> は operationId／notParticipant／alreadyReceived／versionChanged／readMismatch／qrReissued／readExpired。
/// alreadyReceived では At・Method・ActorDisplayName（現在の受付）、versionChanged では CurrentVersion を付ける。
/// </summary>
public sealed record ReceptionCompleteResult(ReceptionCompleteStatus Status, ReceptionCompleteOutcome? Outcome = null, string? Code = null,
    long CurrentVersion = 0, string? At = null, string? Method = null, string? ActorDisplayName = null);

/// <summary>
/// 管理者による受付完了（WP19 PR③。QR・手動共通）。<c>EventReceptions</c>・<c>EventReceptionStates</c>・<c>ReceptionOperations</c> を書く経路はこのサービスだけ（取消はPR④）。
/// 権限は <c>CheckinReadService</c>／<c>EventReleaseService</c> と同型（全体管理者または担当管理者・毎回DB確認。非担当・不明は同じNotFound）。
/// BEGIN IMMEDIATE の1トランザクション：権限再確認 → 冪等（<c>"rcp:"+H(操作者|イベント|operationId)</c>・<c>RequestHash</c>＝内容のSHA-256。同内容は元の結果を replayed、別内容は409 operationId）→
/// 参加者（409 notParticipant）→ 受付済み（409 alreadyReceived）→ 受付状態の版（409 versionChanged）→ QR時：読取（readMismatch）・再発行（qrReissued）・読取から30分（readExpired）→
/// 受付の追加＋受付状態の条件付きUPDATE（行なしは版1で作成）＋操作記録＋監査（種類だけ）→ 同じコミット。
/// メモは <c>EventReceptions.Note</c> にだけ書く（Audits・操作記録・ログ・例外へ渡さない。操作記録にはメモを含む内容のハッシュだけ）。トークン・ハッシュは扱わない。
/// </summary>
public sealed class ReceptionCompleteService(ApplicationDbContext db, TimeProvider clock)
{
    public const string CompletedAction = "ReceptionCompleted";
    public const string KindComplete = "Complete";
    public static readonly TimeSpan ReadValidity = TimeSpan.FromMinutes(30);
    const string KeyPrefix = "rcp:";

    sealed class Abort(ReceptionCompleteResult result) : Exception { public ReceptionCompleteResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    // 通常セッションの再確認と、対象イベントの管理権限（全体管理者または担当管理者）。非担当・不明は同じNotFound。Hiddenでも管理者は対象にできる。
    async Task<ReceptionCompleteStatus> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return ReceptionCompleteStatus.Unauthorized;
        var e = await db.SessionEvents.AsNoTracking().Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is null || !user.IsAdmin && !e.Admins.Any(x => x.UserId == s.UserId)) return ReceptionCompleteStatus.NotFound;
        return ReceptionCompleteStatus.Ok;
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<ReceptionCompleteStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var status = await AuthorizeCoreAsync(s, eventId, ct);
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return ReceptionCompleteStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<ReceptionCompleteResult> CompleteAsync(AccountPasskeySession s, string eventId, string operationId, string userId, string method, string? readId, long expectedVersion, string note, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、判定と追加の間に他の受付・再発行・読取が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await CompleteCoreAsync(s, eventId, operationId, userId, method, readId, expectedVersion, note, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException { InnerException: SqliteException { SqliteExtendedErrorCode: 2067 or 1555 } })
            {
                // 一意制約違反（有効な受付は (イベント, 利用者) で一意）＝同時の受付完了に負けた。全体を巻き戻して alreadyReceived。
                await transaction.RollbackAsync(ct);
                return new(ReceptionCompleteStatus.Conflict, Code: "alreadyReceived");
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or JsonException)
            {
                // 失敗の詳細（SQL・値・メモ）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(ReceptionCompleteStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<ReceptionCompleteResult> CompleteCoreAsync(AccountPasskeySession s, string eventId, string operationId, string userId, string method, string? readId, long expectedVersion, string note, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var status = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != ReceptionCompleteStatus.Ok) throw new Abort(new(status));
        var me = s.UserId;

        // 冪等：同じ（操作者, イベント, operationId）の記録があれば、同じ内容のときだけ元の結果を返す（別内容は409 operationId）。取消後も元の結果。
        var operationKey = KeyPrefix + H(me + "|" + eventId + "|" + operationId);
        var requestHash = AuthenticationSession.Hash(string.Join("|", "complete", userId, method, readId ?? "", expectedVersion.ToString(CultureInfo.InvariantCulture), note));
        var previous = await db.ReceptionOperations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == operationKey, ct);
        if (previous is not null)
        {
            if (previous.RequestHash != requestHash || previous.EventId != eventId || previous.ActorId != me || previous.Kind != KindComplete) throw new Abort(new(ReceptionCompleteStatus.Conflict, Code: "operationId"));
            var original = await db.EventReceptions.AsNoTracking().Where(r => r.Id == previous.ReceptionId && r.EventId == eventId && r.UserId == userId).Select(r => new { r.At, r.Method }).SingleOrDefaultAsync(ct);
            if (original is null) throw new Abort(new(ReceptionCompleteStatus.Failed));
            return new(ReceptionCompleteStatus.Ok, new(previous.ReceptionId, userId, original.Method, original.At, expectedVersion + 1, true));
        }

        // 対象は現在の参加者（削除されていない曲／定義の演奏登録者、または観覧者）で、有効な利用者であること。
        var valid = await db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.Enabled && u.EmailConfirmed, ct);
        var participant = valid && (await db.SongParts.AsNoTracking().AnyAsync(p => p.EventId == eventId && p.AssignedUserId == userId &&
                              db.Songs.Any(x => x.Id == p.SongId && x.EventId == eventId && x.DeletedAt == null) &&
                              db.EventPartDefinitions.Any(d => d.Id == p.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null), ct) ||
                          await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == userId, ct));
        if (!participant) throw new Abort(new(ReceptionCompleteStatus.Conflict, Code: "notParticipant"));

        // 受付済み（取り消されていない行がある）。現在の受付の時刻・方法・受付した管理者を返す。
        var active = await db.EventReceptions.AsNoTracking().Where(r => r.EventId == eventId && r.UserId == userId && r.CancelledAt == null)
            .Select(r => new { r.At, r.Method, r.ActorId }).SingleOrDefaultAsync(ct);
        if (active is not null)
        {
            var by = await db.Users.AsNoTracking().Where(u => u.Id == active.ActorId).Select(u => u.DisplayName).SingleOrDefaultAsync(ct);
            throw new Abort(new(ReceptionCompleteStatus.Conflict, Code: "alreadyReceived", At: active.At, Method: active.Method, ActorDisplayName: by));
        }

        // 受付状態の版（行なし＝0）。
        var current = await db.EventReceptionStates.AsNoTracking().Where(x => x.EventId == eventId && x.UserId == userId).Select(x => (long?)x.RowVersion).SingleOrDefaultAsync(ct);
        if ((current ?? 0) != expectedVersion) throw new Abort(new(ReceptionCompleteStatus.Conflict, Code: "versionChanged", CurrentVersion: current ?? 0));

        if (method == "QR")
        {
            // 読取はこのイベント・この参加者のもの。読取後に再発行されていない（QR行の版が読取時の版と同じ）・読取から30分以内・未使用。
            var read = await db.EventQrReads.AsNoTracking().Where(r => r.Id == readId && r.EventId == eventId && r.UserId == userId)
                .Select(r => new { r.TokenVersion, r.At }).SingleOrDefaultAsync(ct);
            if (read is null) throw new Abort(new(ReceptionCompleteStatus.Conflict, Code: "readMismatch"));
            if (await db.EventReceptions.AsNoTracking().AnyAsync(r => r.ReadId == readId, ct)) throw new Abort(new(ReceptionCompleteStatus.Conflict, Code: "readMismatch")); // 使用済みの読取は再利用しない
            var qrVersion = await db.EventParticipantQrs.AsNoTracking().Where(q => q.EventId == eventId && q.UserId == userId).Select(q => (long?)q.RowVersion).SingleOrDefaultAsync(ct);
            if (qrVersion is null || qrVersion != read.TokenVersion) throw new Abort(new(ReceptionCompleteStatus.Conflict, Code: "qrReissued"));
            if (!DateTimeOffset.TryParse(read.At, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var readAt) || now - readAt > ReadValidity)
                throw new Abort(new(ReceptionCompleteStatus.Conflict, Code: "readExpired"));
        }

        // 受付状態：行なしは版1で作成、あれば RowVersion == expected の条件付きUPDATE（行数1を確認）。
        var nextVersion = expectedVersion + 1;
        if (current is null) db.EventReceptionStates.Add(new EventReceptionState { EventId = eventId, UserId = userId, RowVersion = nextVersion });
        else
        {
            var rows = await db.EventReceptionStates.Where(x => x.EventId == eventId && x.UserId == userId && x.RowVersion == expectedVersion)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.RowVersion, x => x.RowVersion + 1), ct);
            if (rows != 1) throw new Abort(new(ReceptionCompleteStatus.Conflict, Code: "versionChanged", CurrentVersion: current.Value));
        }
        var receptionId = Guid.NewGuid().ToString("D");
        var stamp = ProfileQrService.Format(now);
        db.EventReceptions.Add(new EventReception { Id = receptionId, EventId = eventId, UserId = userId, At = stamp, ActorId = me, Method = method, Note = note, ReadId = method == "QR" ? readId : null });
        db.ReceptionOperations.Add(new ReceptionOperation { Id = operationKey, EventId = eventId, ActorId = me, RequestHash = requestHash, ReceptionId = receptionId, Kind = KindComplete, At = stamp });
        // 監査：受付完了の事実だけ（EntityIdはイベントID）。メモ・参加者・氏名・トークンは書かない。同じコミット。
        db.Audits.Add(new Audit { ActorId = me, Action = CompletedAction, EntityId = eventId, At = now.ToUnixTimeSeconds() });
        var expectedWrites = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expectedWrites) throw new Abort(new(ReceptionCompleteStatus.Failed));
        db.ChangeTracker.Clear();
        // QNT39：チェックインされた本人へ「受付が完了しました」（受信箱＋種類ごとの設定のPush・メール）。同じトランザクション。受付を操作した端末が本人のものなら、その端末へは送らない。
        var eventTitle = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Select(x => x.Title).SingleOrDefaultAsync(ct) ?? "";
        var noticeTitle = BusinessMailOutbox.Clean(eventTitle); if (noticeTitle.Length > 80) noticeTitle = noticeTitle[..80];
        var head = "「" + noticeTitle + "」の受付が完了しました";
        await InboxNotifications.AddAsync(db, "checkin", receptionId, [userId], head, head, now.ToUnixTimeSeconds(), ct);
        await NoticeDeliveryPlanner.AdmitAsync(db, "checkin", "checkin", receptionId, [userId], now.ToUnixTimeSeconds(), userId == me ? s.SessionHash : null, ct);
        return new(ReceptionCompleteStatus.Ok, new(receptionId, userId, method, stamp, nextVersion, false));
    }
}
