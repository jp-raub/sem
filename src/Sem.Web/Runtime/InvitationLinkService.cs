using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 招待リンクの表示結果（WP23 PR④）。<c>Invalid</c> は Code＝<c>id</c>（不正なID）または <c>notFound</c>（存在しない／本人APIで所有者でない）。
/// <c>Conflict</c> は有効でない（Code＝<c>invitationNotUsable</c>）。復号不可は Status＝Failed・Code＝<c>undecryptable</c>。
/// <c>Token</c> は呼び出し側が応答の本文だけに使い、ログ・監査・例外メッセージへ出さない。
/// </summary>
public sealed record InvitationLinkResult(EventAdminStatus Status, string? Token = null, string? Code = null);

/// <summary>
/// 招待リンクの表示（WP23 PR④。UIは未接続）。読取専用：<c>Invitations</c> を含めDBを一切書かない（監査も書かない）。
/// 1つの読取スナップショット内で、権限（毎回DBで確認。claimを信用しない）→ ID検査 → 行の取得 → 状態確認 → 復号を行う。
/// 本人API（<c>admin=false</c>）は <c>OwnerId</c> が自分の行だけ、管理者API（<c>admin=true</c>）は全体管理者だけが全ての行を対象とする。
/// 有効（Disabled＝0・RevokedAt＝null・Expires＞現在・Uses＜Limit・保護済みトークンあり）のときだけトークンを返す。
/// 復号は目的別Data Protection（<see cref="InvitationIssueService.ProtectorPurpose"/>）で行い、結果のハッシュが保存済みの <c>TokenHash</c> と一致するときだけ返す
/// （鍵の入れ替え・別用途の暗号文・行の取り違えは表示不可として扱い、別の値は推測しない）。時刻は <see cref="TimeProvider"/> だけを使う。
/// </summary>
public sealed class InvitationLinkService(ApplicationDbContext db, TimeProvider clock, IDataProtectionProvider protection)
{
    public const string NotUsable = "invitationNotUsable", Undecryptable = "undecryptable", NotFoundCode = "notFound", IdCode = "id";

    public async Task<InvitationLinkResult> ReadAsync(AccountPasskeySession s, string rawId, bool admin, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
                .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
            if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return new(EventAdminStatus.Unauthorized);
            if (admin && !user.IsAdmin) return new(EventAdminStatus.Forbidden);
            if (rawId is not { Length: 36 } || !Guid.TryParseExact(rawId, "D", out var guid) || guid == Guid.Empty) return new(EventAdminStatus.Invalid, Code: IdCode);
            var id = guid.ToString("D"); var actor = s.UserId;
            var row = await db.Invitations.AsNoTracking().Where(i => i.Id == id && (admin || i.OwnerId == actor))
                .Select(i => new { i.TokenHash, i.ProtectedToken, i.Limit, i.Uses, i.Expires, i.Disabled, i.RevokedAt }).SingleOrDefaultAsync(ct);
            if (row is null) return new(EventAdminStatus.Invalid, Code: NotFoundCode);
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            var usable = !row.Disabled && row.RevokedAt is null && row.Expires > now && row.Uses < row.Limit && row.ProtectedToken.Length > 0;
            if (!usable) return new(EventAdminStatus.Conflict, Code: NotUsable);
            var token = Unprotect(protection.CreateProtector(InvitationIssueService.ProtectorPurpose), row.ProtectedToken, row.TokenHash);
            await snapshot.CommitAsync(ct);
            return token is null ? new(EventAdminStatus.Failed, Code: Undecryptable) : new(EventAdminStatus.Ok, token);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventAdminStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    static string? Unprotect(IDataProtector protector, string protectedToken, string hash)
    {
        try
        {
            var token = protector.Unprotect(protectedToken);
            return token.Length == 43 && token.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_') &&
                string.Equals(AuthenticationSession.Hash(token), hash, StringComparison.Ordinal) ? token : null;
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException) { return null; }
    }
}
