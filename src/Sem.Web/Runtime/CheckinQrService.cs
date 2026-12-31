using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum CheckinQrStatus { Ok, Unauthorized, NotFound, Conflict, Failed }
/// <summary>本人の受付QRの状態。<see cref="Token"/> は displayable のときだけ（本人のGET応答の1回だけで使い、保存・記録しない）。</summary>
public sealed record CheckinQrState(bool Issued, long Version, string ExpiresAt, bool Expired, bool Displayable, string? Token, bool Received, string? Code = null);
public sealed record CheckinQrReadResult(CheckinQrStatus Status, CheckinQrState? State = null);
/// <summary>発行結果。<see cref="Token"/> の平文は本人の発行応答だけで使う。<see cref="Code"/> は expired／versionChanged。</summary>
public sealed record CheckinQrIssueResult(CheckinQrStatus Status, long Version = 0, string ExpiresAt = "", string Token = "", string? Code = null, long CurrentVersion = 0, string? ShortCode = null);

/// <summary>
/// 参加者本人の受付QRの状態取得・発行・再発行（WP19 PR①）。<b>プロフィールQR（WP07）とは接頭辞・表・期限を共用しない。</b>
/// 表は <c>EventParticipantQrs</c>（(イベント, 利用者)ごと1行）。DBには <c>SHA-256("event-checkin-qr:"+token)</c> の64桁と、目的別Data Protection（<see cref="ProtectorPurpose"/>）で保護したトークンだけを書く。
/// 平文は本人のGET／POST応答にだけ出し、監査・ログ・例外へ渡さない。復号できない（鍵の喪失・改ざん・ハッシュ不一致）ときは表示不可（再発行で回復）。
/// 対象は通常セッションの本人で、そのイベントの現在の参加者（削除されていない曲／定義の演奏登録者、または観覧者）だけ。非担当・不明・非参加者・Hidden非管理者は区別せず同じNotFound。
/// 発行は BEGIN IMMEDIATE の1トランザクション：本人・参加者の再確認 → 期限 → 版照合 → 追加（版1）／条件付きUPDATE（版+1・行数1）→ 同じコミットで <c>Audits</c>（種類だけ）。再発行でハッシュを置換し、旧QRは即無効。
/// 期限＝開催日（日本時間）の23:59:59.999まで。読み取り（<see cref="ReadAsync"/>）は書込みも期限の延長もしない。
/// </summary>
public sealed class CheckinQrService(ApplicationDbContext db, TimeProvider clock, IDataProtectionProvider protection)
{
    public const string Prefix = "event-checkin-qr:";
    public const string ProtectorPurpose = "SEM.EventCheckinQr.Token.v1";
    public const string IssuedAction = "CheckinQrIssued";
    public const int TokenLength = 43; // 32バイトのBase64Url（パディング無し）
    static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    readonly IDataProtector protector = protection.CreateProtector(ProtectorPurpose);

    public static string HashOf(string token) => AuthenticationSession.Hash(Prefix + token);
    public const int CodeLength = 8;
    const string CodePrefix = "event-checkin-code:";
    /// <summary>受付コード（8桁の数字）。トークンから導く（HMAC-SHA256。トークンは鍵）ので、保存はハッシュだけでよく、コードからトークンは分からない。イベントごとに別の値になる。</summary>
    public static string CodeOf(string eventId, string token)
    {
        var mac = HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token), System.Text.Encoding.UTF8.GetBytes(CodePrefix + eventId));
        return (System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(mac) % 100_000_000u).ToString("D8", System.Globalization.CultureInfo.InvariantCulture);
    }
    public static string HashOfCode(string eventId, string code) => AuthenticationSession.Hash(CodePrefix + eventId + ":" + code);
    public static bool WellFormedCode(string code) => code.Length == CodeLength && code.All(c => c is >= '0' and <= '9');
    public static bool WellFormed(string token) => token.Length == TokenLength && token.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

    /// <summary>開催日（日本時間）の23:59:59.999。開催日時が読めなければnull。</summary>
    public static DateTimeOffset? ExpiryOf(string scheduledDate)
    {
        if (EventListReader.Instant(scheduledDate) is not { } at) return null;
        try
        {
            var local = at.ToOffset(Jst);
            return new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, Jst).AddDays(1).AddMilliseconds(-1);
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    sealed class Abort(CheckinQrIssueResult result) : Exception { public CheckinQrIssueResult Result { get; } = result; }

    // 通常セッションの再確認と、対象イベントの参加者（演奏登録者または観覧者）であること。不明・Hidden非管理者・非参加者は同じNotFound。
    async Task<(CheckinQrStatus Status, SessionEvent? Event)> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, DateTimeOffset now, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (CheckinQrStatus.Unauthorized, null);
        var e = await db.SessionEvents.AsNoTracking().Include(x => x.Phases).Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
        var phase = e is null ? null : EventListReader.Effective(e, now);
        var manage = e is not null && (user.IsAdmin || e.Admins.Any(x => x.UserId == s.UserId));
        if (e is null || phase is null || ExpiryOf(e.ScheduledDate) is null || phase.Kind == "Hidden" && !manage) return (CheckinQrStatus.NotFound, null);
        var me = s.UserId;
        var participant = await db.SongParts.AsNoTracking().AnyAsync(p => p.EventId == eventId && p.AssignedUserId == me &&
                              db.Songs.Any(x => x.Id == p.SongId && x.EventId == eventId && x.DeletedAt == null) &&
                              db.EventPartDefinitions.Any(d => d.Id == p.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null), ct) ||
                          await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == me, ct);
        return participant ? (CheckinQrStatus.Ok, e) : (CheckinQrStatus.NotFound, null);
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<CheckinQrStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, _) = await AuthorizeCoreAsync(s, eventId, clock.GetUtcNow(), ct);
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return CheckinQrStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    // 保存されたトークンを復号し、保存済みハッシュと一致するときだけ返す（鍵の喪失・別用途の暗号文・行の取り違えは null＝表示不可）。
    string? Unprotect(string protectedToken, string hash)
    {
        try
        {
            var token = protector.Unprotect(protectedToken);
            return WellFormed(token) && string.Equals(HashOf(token), hash, StringComparison.Ordinal) ? token : null;
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException) { return null; }
    }

    public async Task<CheckinQrReadResult> ReadAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var now = clock.GetUtcNow();
            var (status, e) = await AuthorizeCoreAsync(s, eventId, now, ct);
            if (status != CheckinQrStatus.Ok) return new(status);
            var expiry = ExpiryOf(e!.ScheduledDate)!.Value;
            var expired = now > expiry;
            var row = await db.EventParticipantQrs.AsNoTracking().Where(q => q.EventId == eventId && q.UserId == s.UserId)
                .Select(q => new { q.RowVersion, q.TokenHash, q.ProtectedToken, q.ShortCodeHash }).SingleOrDefaultAsync(ct);
            var received = await db.EventReceptions.AsNoTracking().AnyAsync(r => r.EventId == eventId && r.UserId == s.UserId && r.CancelledAt == null, ct);
            var token = row is null || expired ? null : Unprotect(row.ProtectedToken, row.TokenHash);
            // 受付コードは、保存したハッシュと導いたコードが一致するときだけ出す（導入前に発行したQRは null＝再発行で使える）。
            var code = token is null || row!.ShortCodeHash is null ? null : CodeOf(eventId, token);
            if (code is not null && !string.Equals(HashOfCode(eventId, code), row!.ShortCodeHash, StringComparison.Ordinal)) code = null;
            await snapshot.CommitAsync(ct);
            return new(CheckinQrStatus.Ok, new(row is not null, row?.RowVersion ?? 0, ProfileQrService.Format(expiry), expired, token is not null, token, received, code));
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(CheckinQrStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<CheckinQrIssueResult> IssueAsync(AccountPasskeySession s, string eventId, long expected, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、読んだ版と更新の間に他の発行が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await IssueCoreAsync(s, eventId, expected, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or CryptographicException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(CheckinQrStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<CheckinQrIssueResult> IssueCoreAsync(AccountPasskeySession s, string eventId, long expected, CancellationToken ct)
    {
        var issued = clock.GetUtcNow();
        var (status, e) = await AuthorizeCoreAsync(s, eventId, issued, ct);
        if (status != CheckinQrStatus.Ok) throw new Abort(new(status));
        var expiry = ExpiryOf(e!.ScheduledDate)!.Value;
        if (issued > expiry) throw new Abort(new(CheckinQrStatus.Conflict, Code: "expired"));
        var current = await db.EventParticipantQrs.AsNoTracking().Where(q => q.EventId == eventId && q.UserId == s.UserId).Select(q => (long?)q.RowVersion).SingleOrDefaultAsync(ct) ?? 0;
        if (current != expected) throw new Abort(new(CheckinQrStatus.Conflict, Code: "versionChanged", CurrentVersion: current));

        // 受付コードがこのイベントの他の人と重ならないトークンを選ぶ（8桁なので、まれに重なったら引き直す）。
        string token = "", code = "", codeHash = "";
        for (var attempt = 0; ; attempt++)
        {
            if (attempt >= 8) throw new Abort(new(CheckinQrStatus.Failed));
            token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            code = CodeOf(eventId, token); codeHash = HashOfCode(eventId, code);
            if (!await db.EventParticipantQrs.AsNoTracking().AnyAsync(q => q.EventId == eventId && q.ShortCodeHash == codeHash && q.UserId != s.UserId, ct)) break;
        }
        var hash = HashOf(token);
        var protectedToken = protector.Protect(token);
        var next = expected + 1;
        if (current == 0)
            db.EventParticipantQrs.Add(new EventParticipantQr { EventId = eventId, UserId = s.UserId, RowVersion = 1, TokenHash = hash, ProtectedToken = protectedToken, ShortCodeHash = codeHash });
        else
        {
            var rows = await db.EventParticipantQrs.Where(q => q.EventId == eventId && q.UserId == s.UserId && q.RowVersion == expected).ExecuteUpdateAsync(u => u
                .SetProperty(q => q.TokenHash, hash).SetProperty(q => q.ProtectedToken, protectedToken).SetProperty(q => q.ShortCodeHash, codeHash).SetProperty(q => q.RowVersion, next), ct);
            if (rows != 1) throw new Abort(new(CheckinQrStatus.Conflict, Code: "versionChanged", CurrentVersion: current));
        }
        // 監査：本人が発行したという事実だけ（EntityIdはイベントID）。トークン・ハッシュ・期限は書かない。同じコミット。
        db.Audits.Add(new Audit { ActorId = s.UserId, Action = IssuedAction, EntityId = eventId, At = issued.ToUnixTimeSeconds() });
        var expectedWrites = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expectedWrites) throw new Abort(new(CheckinQrStatus.Failed));
        db.ChangeTracker.Clear();
        return new(CheckinQrStatus.Ok, next, ProfileQrService.Format(expiry), token, ShortCode: code);
    }
}
