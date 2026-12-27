using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
using Sem.Web.Runtime.PushDelivery;
namespace Sem.Web.Runtime;

/// <summary>
/// サービス全体のPush配信が有効かどうか（読取専用）。切り替えのスイッチは無く、送信器が有効（VAPID設定が揃っている＝<see cref="DisabledPushSender"/> でない）かどうかだけで決まる。
/// 全体管理者だけが読める（毎回DBで確認。非管理者は呼び出し側が404にする）。鍵・設定値は返さない。
/// </summary>
public sealed class PushServiceStatusService(ApplicationDbContext db)
{
    public async Task<EventAdminStatus> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
                .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
            var status = user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct) ? EventAdminStatus.Unauthorized
                : user.IsAdmin ? EventAdminStatus.Ok : EventAdminStatus.Forbidden;
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventAdminStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }
}
