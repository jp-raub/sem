using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum MessageReadStatus { Ok, Unauthorized, NotFound, Failed }

/// <summary>既読保存の結果。<c>Unread</c>は同じトランザクション内で数えた本人の全件未読数（本文・件名は持たない）。</summary>
public sealed record MessageReadResult(MessageReadStatus Status, int Unread = 0);

/// <summary>
/// 本人宛メッセージの既読保存（WP08-B）。対象は常に通常セッションの本人宛の行だけで、他人のID・存在しないIDは区別せず NotFound。
/// BEGIN IMMEDIATE の1トランザクション：通常セッション再確認 → 条件付きUPDATE（<c>UserId = 本人 AND ReadAt IS NULL</c>、1行確認）→
/// 0行なら本人宛の存在確認で「既に既読（冪等・最初の既読時刻を保持）」と「他人宛・不存在」を分ける → 本人の全件未読数を数える。
/// ReadAt は Created と同じ Unix 秒（<see cref="TimeProvider"/>）。未読へ戻す操作・一括既読は持たない。
/// 既読は個人の閲覧状態で認証・個人情報ではないため、監査テーブル・ログへは書かない。
/// </summary>
public sealed class MessageReadEditService(ApplicationDbContext db, TimeProvider clock)
{
    async Task<bool> SessionValidAsync(AccountPasskeySession s, CancellationToken ct) =>
        await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct) &&
        !await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct);

    sealed class Abort(MessageReadResult result) : Exception { public MessageReadResult Result { get; } = result; }

    public async Task<MessageReadResult> MarkReadAsync(AccountPasskeySession s, string id, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await CoreAsync(s, id, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(MessageReadStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<MessageReadResult> CoreAsync(AccountPasskeySession s, string id, CancellationToken ct)
    {
        if (!await SessionValidAsync(s, ct)) throw new Abort(new(MessageReadStatus.Unauthorized));
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var rows = await db.Messages.Where(m => m.Id == id && m.UserId == s.UserId && m.ReadAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.ReadAt, (long?)now), ct);
        if (rows > 1) throw new Abort(new(MessageReadStatus.Failed));
        // 0行：本人宛で既読済み（冪等・時刻は上書きしない）か、他人宛・不存在（同じNotFound）。
        if (rows == 0 && !await db.Messages.AsNoTracking().AnyAsync(m => m.Id == id && m.UserId == s.UserId, ct))
            throw new Abort(new(MessageReadStatus.NotFound));
        var unread = await db.Messages.AsNoTracking().CountAsync(m => m.UserId == s.UserId && m.ReadAt == null, ct);
        return new(MessageReadStatus.Ok, unread);
    }
}
