using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum MessageDeleteStatus { Ok, Unauthorized, NotFound, Busy, Failed }

/// <summary>削除の結果。<c>Unread</c>は同じトランザクション内で数えた本人の全件未読数（本文・件名は持たない）。</summary>
public sealed record MessageDeleteResult(MessageDeleteStatus Status, int Unread = 0);

/// <summary>
/// 本人宛メッセージの削除（通知の要件・QNT23の訂正：受信箱の通知は、本人が削除しない限り無期限に残す）。既読保存（<see cref="MessageReadEditService"/>）とは別のサービス。
/// 対象は常に通常セッションの本人宛の行だけで、他人のID・存在しないIDは区別せず NotFound。BEGIN IMMEDIATE の1トランザクション：セッション再確認 → 本人宛の存在確認 →
/// 管理者向けの通知で、メール・Push の配信が未完了（Pending／Sending）のものは、送信が受信箱の件名・本文を読むため削除させず Busy → 本人宛の1行だけ削除 → 本人の全件未読数。
/// 削除は個人の閲覧状態の整理で、認証・個人情報の変更ではないため、監査テーブル・ログへは書かない。件名・本文は読まない。
/// </summary>
public sealed class MessageDeleteService(ApplicationDbContext db)
{
    sealed class Abort(MessageDeleteResult result) : Exception { public MessageDeleteResult Result { get; } = result; }

    async Task<bool> SessionValidAsync(AccountPasskeySession s, CancellationToken ct) =>
        await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct) &&
        !await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct);

    public async Task<MessageDeleteResult> DeleteAsync(AccountPasskeySession s, string id, CancellationToken ct)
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
                await transaction.RollbackAsync(ct); // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                return new(MessageDeleteStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<MessageDeleteResult> CoreAsync(AccountPasskeySession s, string id, CancellationToken ct)
    {
        if (!await SessionValidAsync(s, ct)) throw new Abort(new(MessageDeleteStatus.Unauthorized));
        if (!await db.Messages.AsNoTracking().AnyAsync(m => m.Id == id && m.UserId == s.UserId, ct)) throw new Abort(new(MessageDeleteStatus.NotFound));
        if (await db.Set<AdminNotificationDelivery>().AsNoTracking().AnyAsync(d => d.MessageId == id && d.UserId == s.UserId && (d.Status == "Pending" || d.Status == "Sending"), ct) ||
            await db.Set<NoticeDelivery>().AsNoTracking().AnyAsync(d => d.MessageId == id && d.UserId == s.UserId && (d.Status == "Pending" || d.Status == "Sending"), ct))
            throw new Abort(new(MessageDeleteStatus.Busy));
        if (await db.Messages.Where(m => m.Id == id && m.UserId == s.UserId).ExecuteDeleteAsync(ct) != 1) throw new Abort(new(MessageDeleteStatus.Failed));
        var unread = await db.Messages.AsNoTracking().CountAsync(m => m.UserId == s.UserId && m.ReadAt == null, ct);
        return new(MessageDeleteStatus.Ok, unread);
    }
}
