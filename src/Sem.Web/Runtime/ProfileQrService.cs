using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum ProfileQrStatus { Ok, Unauthorized, Conflict, Failed }
/// <summary>本人の発行状態。トークン・ハッシュは持たない（平文は保存しないので再表示できない）。</summary>
public sealed record ProfileQrState(bool Issued, string? IssuedAt, string? ExpiresAt, bool Expired, long Version);
public sealed record ProfileQrStateResult(ProfileQrStatus Status, ProfileQrState? State = null);
/// <summary>発行結果。<see cref="Token"/>の平文は発行応答の1回だけで使い、保存・記録しない。</summary>
public sealed record ProfileQrIssueResult(ProfileQrStatus Status, long Version = 0, string IssuedAt = "", string ExpiresAt = "", string Token = "", long CurrentVersion = 0);
/// <summary>未ログインへ公開する最小DTO。ID・メール・画像・登録履歴・招待・版・認証情報・停止中設問・ハッシュを含めない。</summary>
public sealed record ProfileQrPublicView(string DisplayName, string Reading, string CallName, PublicSocial[] Social, PublicProfileAnswer[] Answers, string ExpiresAt);

/// <summary>
/// プロフィールQRの発行・状態・公開解決（WP07 PR①）。<b>受付QR（WP19）とは接頭辞・表・期限を共用しない。</b>
/// 表は<c>ProfileQrCredentials</c>（利用者ごと1行）だけを使い、トークン平文は保存しない。DBへは<c>SHA-256("profile-qr:"+token)</c>の16進64文字だけを書く。
/// 発行は BEGIN IMMEDIATE の1トランザクション：通常セッション再確認 → 版照合 → 追加（版1）／条件付きUPDATE（版+1・行数1）→ 同じコミットで<c>Audits</c>へ記録。
/// 監査・ログ・例外へトークンやハッシュを渡さない。冪等再送は無い（平文を持たないため）。
/// 解決（<see cref="ResolveAsync"/>）は読み取り専用で、閲覧しても期限を延長しない。
/// </summary>
public sealed class ProfileQrService(ApplicationDbContext db, TimeProvider clock)
{
    public const string Prefix = "profile-qr:";
    public const string AuditAction = "ProfileQRLinkIssued";
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    public const int TokenLength = 43; // 32バイトのBase64Url（パディング無し）

    /// <summary>固定幅のUTC文字列。辞書順の比較が時刻順になる。</summary>
    public static string Format(DateTimeOffset value) => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    public static string HashOf(string token) => AuthenticationSession.Hash(Prefix + token);
    public static bool WellFormed(string token) => token.Length == TokenLength && token.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');
    // 有効条件：ExpiresAt > now（ちょうど期限は無効）。
    static bool Alive(string expiresAt, string now) => string.CompareOrdinal(expiresAt, now) > 0;

    sealed class Abort(ProfileQrIssueResult result) : Exception { public ProfileQrIssueResult Result { get; } = result; }

    async Task<bool> SessionValidAsync(AccountPasskeySession s, CancellationToken ct) =>
        await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct) &&
        !await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct);

    public async Task<ProfileQrStateResult> ReadAsync(AccountPasskeySession s, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            if (!await SessionValidAsync(s, ct)) return new(ProfileQrStatus.Unauthorized);
            var row = await db.ProfileQrCredentials.AsNoTracking().Where(q => q.UserId == s.UserId).Select(q => new { q.IssuedAt, q.ExpiresAt, q.RowVersion }).SingleOrDefaultAsync(ct);
            var now = Format(clock.GetUtcNow());
            var state = row is null ? new ProfileQrState(false, null, null, false, 0) : new ProfileQrState(true, row.IssuedAt, row.ExpiresAt, !Alive(row.ExpiresAt, now), row.RowVersion);
            await snapshot.CommitAsync(ct);
            return new(ProfileQrStatus.Ok, state);
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<ProfileQrIssueResult> IssueAsync(AccountPasskeySession s, long expected, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、読んだ版と更新の間に他の発行が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await IssueCoreAsync(s, expected, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(ProfileQrStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<ProfileQrIssueResult> IssueCoreAsync(AccountPasskeySession s, long expected, CancellationToken ct)
    {
        if (!await SessionValidAsync(s, ct)) throw new Abort(new(ProfileQrStatus.Unauthorized));
        var current = await db.ProfileQrCredentials.AsNoTracking().Where(q => q.UserId == s.UserId).Select(q => (long?)q.RowVersion).SingleOrDefaultAsync(ct) ?? 0;
        if (current != expected) throw new Abort(new(ProfileQrStatus.Conflict, CurrentVersion: current));

        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var hash = HashOf(token);
        var issued = clock.GetUtcNow();
        var issuedAt = Format(issued);
        var expiresAt = Format(issued + Lifetime);
        var next = expected + 1;
        if (current == 0)
        {
            db.ProfileQrCredentials.Add(new ProfileQrCredential { UserId = s.UserId, TokenHash = hash, IssuedAt = issuedAt, ExpiresAt = expiresAt, RowVersion = 1 });
            if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(ProfileQrStatus.Failed));
            db.ChangeTracker.Clear();
        }
        else
        {
            var rows = await db.ProfileQrCredentials.Where(q => q.UserId == s.UserId && q.RowVersion == expected).ExecuteUpdateAsync(u => u
                .SetProperty(q => q.TokenHash, hash).SetProperty(q => q.IssuedAt, issuedAt).SetProperty(q => q.ExpiresAt, expiresAt).SetProperty(q => q.RowVersion, next), ct);
            if (rows != 1) throw new Abort(new(ProfileQrStatus.Conflict, CurrentVersion: current));
        }
        // 監査：本人が発行したという事実だけ（ActorもEntityも本人ID）。トークン・ハッシュ・期限は書かない。同じコミット。
        db.Audits.Add(new Audit { ActorId = s.UserId, Action = AuditAction, EntityId = s.UserId, At = issued.ToUnixTimeSeconds() });
        if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(ProfileQrStatus.Failed));
        db.ChangeTracker.Clear();
        return new(ProfileQrStatus.Ok, next, issuedAt, expiresAt, token);
    }

    /// <summary>
    /// 公開解決（読み取り専用。DBを変更せず、期限も延長しない）。無効・期限切れ・停止中・メール未確認・形式不正・存在しないは、すべて null（呼び出し側が同じ404）。
    /// 処理経路を揃えるため、形式が正しければ有効・無効を問わず同じ問い合わせ列（資格情報の検索→公開文面の投影）を実行し、最後に判定だけで分ける。
    /// </summary>
    public async Task<ProfileQrPublicView?> ResolveAsync(string token, CancellationToken ct)
    {
        if (!WellFormed(token)) return null;
        var hash = HashOf(token);
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var now = Format(clock.GetUtcNow());
            var credential = await db.ProfileQrCredentials.AsNoTracking().Where(q => q.TokenHash == hash).Select(q => new { q.UserId, q.ExpiresAt }).SingleOrDefaultAsync(ct);
            var user = await db.Users.AsNoTracking().Where(u => u.Id == (credential != null ? credential.UserId : "")).Select(u => new { u.DisplayName, u.Enabled, u.EmailConfirmed }).SingleOrDefaultAsync(ct);
            var eligible = credential is not null && user is { Enabled: true, EmailConfirmed: true } && Alive(credential.ExpiresAt, now);
            var text = await ProfilePublicProjection.LoadAsync(db, credential?.UserId ?? "", ct);
            await snapshot.CommitAsync(ct);
            if (!eligible || text is null || user is null || credential is null) return null; // 保存JSONが不正な場合も、存在の有無を漏らさず同じ404
            return new(user.DisplayName, text.Reading, text.CallName, text.Social, text.Answers, credential.ExpiresAt);
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }
}
