using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
using Sem.Web.Runtime;
namespace Sem.Hosting;

public enum HostEmergencyIssueResult
{
    /// <summary>復旧行（HostPrepared）と確認トークンを新しく作った。</summary>
    Prepared,
    /// <summary>進行中の緊急復旧を置き換え、確認トークンを再発行した（旧トークンは無効）。</summary>
    Reissued,
    NotFound, NotEligible, PendingExists, AdminRecoveryInProgress, NoPending, Failed
}

public sealed record HostEmergencyIssue(HostEmergencyIssueResult Result, string? OperationId = null, string? Address = null, string? Token = null, long RowVersion = 0);

/// <summary>
/// ホスト運用者の緊急復旧の<b>準備</b>（<c>HostEmergency</c>／<c>HostPrepared</c>の行の作成。WP05 PR③b）。<b>ホスト運用者のコマンド（<see cref="HostOperator"/>）だけが呼ぶ。</b>
/// HTTPの経路ではない：<c>Sem.Authentication</c>は<c>Sem.Hosting</c>を参照できず、公開APIは発行済みのトークンを消費することしかできない。
/// <b>この段階ではアカウントを何も壊さない</b>（旧キー・<c>Enabled</c>・stamp・セッション・パスキー追加・メール変更・Pushはそのまま）。
/// 失効は、メールを受け取れる本人が確認した時点（公開APIの<c>confirm</c>）で同じトランザクションにより行う。
/// 1つのBEGIN IMMEDIATEトランザクションで、復旧行・監査（<c>RecoveryHostPrepared</c>）を確定し、途中で失敗すれば全体を巻き戻す。
/// </summary>
public sealed class HostEmergencyOperator(ApplicationDbContext db, TimeProvider clock, HostEmergencyRecoveryOptions options)
{
    public async Task<HostEmergencyIssue> IssueAsync(string targetUserId, string reason, string backupId, bool reissue, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            await using var transaction = connection.BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var now = clock.GetUtcNow().ToUnixTimeSeconds();
                var u = await db.Users.AsNoTracking().Where(x => x.Id == targetUserId)
                    .Select(x => new { x.Id, x.Email, x.NormalizedEmail, x.Enabled, x.EmailConfirmed, x.IsAdmin, x.Bootstrap, x.SecurityStamp }).SingleOrDefaultAsync(ct);
                if (u is null) return await Reject(HostEmergencyIssueResult.NotFound);
                var op = await db.PasskeyRecoveryOperations.AsNoTracking().SingleOrDefaultAsync(o => o.UserId == targetUserId, ct);

                // 進行中の判定（期限切れでも自動では置き換えない）。管理者起点の進行中は、運用者の再発行でも置き換えない（先に取消・期限切れ・完了させる）。
                var hostRow = op is { RecoveryMode: HostEmergencyRecovery.Mode };
                if (op is not null && !hostRow && op.Status is "Pending" or "EmailConfirmed" or "HostPrepared") return await Reject(HostEmergencyIssueResult.AdminRecoveryInProgress);
                var inProgress = hostRow && op!.Status != "Completed";
                if (inProgress && !reissue) return await Reject(HostEmergencyIssueResult.PendingExists);
                if (!inProgress && reissue) return await Reject(HostEmergencyIssueResult.NoPending);

                // 対象：有効な特権アカウント、または「使える全体管理者が1人だけ」のときのその管理者。
                // 再発行で、前回の確認が停止したまま完了していない（停止中）アカウントは、使える全体管理者が他にいないことを条件に続けられる。
                var usableAdmins = await db.Users.AsNoTracking().CountAsync(x => x.IsAdmin && x.Enabled && x.EmailConfirmed, ct);
                var hasEmail = !string.IsNullOrEmpty(u.Email) && !string.IsNullOrEmpty(u.NormalizedEmail) && !string.IsNullOrEmpty(u.SecurityStamp);
                var restart = inProgress && op!.DisabledForRecovery && !u.Enabled;
                var eligible = hasEmail && u.EmailConfirmed && u.IsAdmin &&
                    ((u.Enabled && (u.Bootstrap || usableAdmins == 1)) || (restart && (u.Bootstrap || usableAdmins == 0)));
                if (!eligible) return await Reject(HostEmergencyIssueResult.NotEligible);

                var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
                var expires = now + (long)options.LinkLifetime.TotalSeconds;
                var emailHash = HostEmergencyRecovery.OriginalEmailHash(u.NormalizedEmail!);
                var tokenHash = HostEmergencyRecovery.TokenHash(token);
                string id; long rowVersion;
                if (op is null)
                {
                    var row = new PasskeyRecoveryOperation
                    {
                        UserId = u.Id, AdminId = null, RecoveryMode = HostEmergencyRecovery.Mode, ActorType = HostEmergencyRecovery.ActorType, ActorId = HostEmergencyRecovery.ActorId,
                        BackupId = backupId, Reason = reason, Status = HostEmergencyRecovery.PreparedStatus, EmailHash = emailHash, SecurityStamp = u.SecurityStamp!, TokenHash = tokenHash,
                        CreatedAt = now, ExpiresAt = expires, LastSentAt = now, DisabledForRecovery = !u.Enabled, RowVersion = 1
                    };
                    db.PasskeyRecoveryOperations.Add(row);
                    id = row.Id; rowVersion = row.RowVersion;
                }
                else
                {
                    // 利用者ごとに復旧行は1行。完了済み・取消済み等の行と進行中の緊急復旧は、同じ行を更新して監査の参照（OperationId）を保つ。旧トークンはここで無効になる。
                    id = op.Id; rowVersion = op.RowVersion + 1;
                    var next = rowVersion; var disabledForRecovery = !u.Enabled; var stamp = u.SecurityStamp!;
                    var updated = await db.PasskeyRecoveryOperations.Where(o => o.Id == op.Id && o.RowVersion == op.RowVersion && o.Status == op.Status)
                        .ExecuteUpdateAsync(x => x.SetProperty(o => o.AdminId, (string?)null).SetProperty(o => o.RecoveryMode, HostEmergencyRecovery.Mode).SetProperty(o => o.ActorType, HostEmergencyRecovery.ActorType)
                            .SetProperty(o => o.ActorId, HostEmergencyRecovery.ActorId).SetProperty(o => o.BackupId, (string?)backupId).SetProperty(o => o.Reason, reason)
                            .SetProperty(o => o.Status, HostEmergencyRecovery.PreparedStatus).SetProperty(o => o.EmailHash, emailHash).SetProperty(o => o.SecurityStamp, stamp)
                            .SetProperty(o => o.TokenHash, (string?)tokenHash).SetProperty(o => o.GrantHash, (string?)null).SetProperty(o => o.CreationChallengeHash, (string?)null)
                            .SetProperty(o => o.CreatedAt, now).SetProperty(o => o.ExpiresAt, expires).SetProperty(o => o.EmailVerifiedAt, (long?)null).SetProperty(o => o.GrantExpiresAt, (long?)null)
                            .SetProperty(o => o.LastSentAt, (long?)now).SetProperty(o => o.DisabledForRecovery, disabledForRecovery).SetProperty(o => o.RowVersion, next), ct);
                    if (updated != 1) return await Reject(HostEmergencyIssueResult.Failed);
                }
                // 監査（同じトランザクション。トークン・メール・stampは記録しない）。
                db.PasskeyRecoveryAudits.Add(new PasskeyRecoveryAudit
                {
                    OperationId = id, AdminId = null, ActorType = HostEmergencyRecovery.ActorType, ActorId = HostEmergencyRecovery.ActorId, BackupId = backupId,
                    TargetUserId = u.Id, Action = "RecoveryHostPrepared", Reason = reason, At = now
                });
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new HostEmergencyIssue(reissue ? HostEmergencyIssueResult.Reissued : HostEmergencyIssueResult.Prepared, id, u.Email, token, rowVersion);
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException)
            {
                // 途中失敗は全体を巻き戻す（コミット前にトランザクションが破棄される）。例外本文（メール等）は出さない。
                return new HostEmergencyIssue(HostEmergencyIssueResult.Failed);
            }
            async Task<HostEmergencyIssue> Reject(HostEmergencyIssueResult reason)
            {
                await transaction.RollbackAsync(ct);
                return new HostEmergencyIssue(reason);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.CloseConnectionAsync();
        }
    }
}
