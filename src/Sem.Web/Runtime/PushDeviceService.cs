using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum PushRegisterOutcome { Registered, Unchanged, Rebound }
public sealed record PushRegisterResult(EventAdminStatus Status, PushRegisterOutcome Outcome = PushRegisterOutcome.Registered, string? Code = null);
public sealed record PushStatusResult(EventAdminStatus Status, bool Bound = false);
/// <summary>端末一覧の1行（T40 PR-1）。endpoint・鍵・SessionHash・SecurityStamp は持たない。</summary>
public sealed record PushDeviceListItem(string Id, bool Current, string Service, string? RegisteredAt, bool Active);
public sealed record PushDeviceListResult(EventAdminStatus Status, IReadOnlyList<PushDeviceListItem>? Devices = null);
public sealed record PushRemoveOthersResult(EventAdminStatus Status, int Removed = 0);

/// <summary>
/// Push購読の登録と状態確認（WP24 PR①。UIは未接続）。<c>PushDevices</c> を書く経路はこのサービスだけ（ログアウト・認証復旧の削除は認証側の既存経路）。
/// 実Pushの送信・サーバーからendpointへの接続はしない。購読の鍵（p256dh・auth）は目的別Data Protection（<see cref="ProtectorPurpose"/>）で暗号化して保存し、
/// 比較は復号して固定時間比較（両方を評価）。endpointは平文（一意索引）。endpoint・鍵・SessionHashは応答・監査・ログ・例外へ出さない。
/// 登録は BEGIN IMMEDIATE の1トランザクション：セッション（利用者・SecurityStamp・SessionHash）再確認 →
/// (1) 同endpointなし：同じ（UserId, SessionHash）の別行を削除して挿入（PushDeviceRegistered）
/// (2) あり・両鍵一致・同じ利用者／SecurityStamp／セッション：変更なし（監査なし）
/// (3) あり・両鍵一致・どれかが違う：旧行を削除して新Idで挿入（PushDeviceRebound）
/// (4) あり・鍵不一致：409 binding（旧行は不変。endpointだけでの移管は拒否）。復号できない旧形式の行は無効として(1)と同様に置き換える。
/// 1利用者20行まで（超過は失効行を先に削除し、なお超過なら409 limit）。一意索引違反は409（500にしない）。途中失敗は全体を巻き戻す。
/// </summary>
public sealed class PushDeviceService(ApplicationDbContext db, TimeProvider clock, IDataProtectionProvider protection)
{
    public const string ProtectorPurpose = "Sem.Push.Subscription.v1";
    public const string AuditRegistered = "PushDeviceRegistered", AuditRebound = "PushDeviceRebound",
        AuditUnregistered = "PushDeviceUnregistered", AuditReleased = "PushDeviceReleased", AuditRemoved = "PushDeviceRemoved", AuditGone = "PushDeviceGone";
    public const int DeviceLimit = 20;
    const int SqliteConstraintUnique = 2067; // SQLITE_CONSTRAINT_UNIQUE

    enum KeyState { Match, Mismatch, Invalid }
    sealed class Abort(PushRegisterResult result) : Exception { public PushRegisterResult Result { get; } = result; }

    // 通常セッションの再確認（Enabled・メール確認・SecurityStamp・失効）。
    internal async Task<EventAdminStatus> SessionCoreAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var ok = await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct);
        return !ok || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct) ? EventAdminStatus.Unauthorized : EventAdminStatus.Ok;
    }

    static bool Same(string stored, string input) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(stored), Encoding.UTF8.GetBytes(input));

    // 保存済みの暗号文を復号して入力と比較する。復号できなければ Invalid（旧形式・鍵の喪失）。両鍵を必ず評価する。
    KeyState Compare(string storedP256dh, string storedAuth, PushDeviceInput input)
    {
        try
        {
            var protector = protection.CreateProtector(ProtectorPurpose);
            var p = protector.Unprotect(storedP256dh); var a = protector.Unprotect(storedAuth);
            return Same(p, input.P256dh) & Same(a, input.Auth) ? KeyState.Match : KeyState.Mismatch;
        }
        catch (CryptographicException) { return KeyState.Invalid; }
    }

    /// <summary>読取専用。現在のセッションに紐付き両鍵が一致する行があれば true。他人の行・存在しない行・鍵不一致は区別しない。</summary>
    public async Task<PushStatusResult> StatusAsync(AccountPasskeySession s, PushDeviceInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var auth = await SessionCoreAsync(s, ct);
            if (auth != EventAdminStatus.Ok) { await snapshot.CommitAsync(ct); return new(auth); }
            var row = await db.PushDevices.AsNoTracking().Where(d => d.Endpoint == input.Endpoint)
                .Select(d => new { d.UserId, d.SecurityStamp, d.SessionHash, d.P256dh, d.Auth }).SingleOrDefaultAsync(ct);
            var bound = row is not null && row.UserId == s.UserId && row.SecurityStamp == s.Stamp && row.SessionHash == s.SessionHash &&
                Compare(row.P256dh, row.Auth, input) == KeyState.Match;
            await snapshot.CommitAsync(ct);
            return new(EventAdminStatus.Ok, bound);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventAdminStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<PushRegisterResult> RegisterAsync(AccountPasskeySession s, PushDeviceInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、既存行の確認と置換の間に他の登録が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await RegisterCoreAsync(s, input, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (DbUpdateException e) when (e.InnerException is SqliteException { SqliteExtendedErrorCode: SqliteConstraintUnique })
            {
                // endpointの一意索引への違反（想定外の競合）。全体を巻き戻して競合として返す（500にしない）。
                await transaction.RollbackAsync(ct);
                return new(EventAdminStatus.Conflict, Code: "binding");
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or CryptographicException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(EventAdminStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<PushRegisterResult> RegisterCoreAsync(AccountPasskeySession s, PushDeviceInput input, CancellationToken ct)
    {
        var auth = await SessionCoreAsync(s, ct);
        if (auth != EventAdminStatus.Ok) throw new Abort(new(auth));

        var outcome = PushRegisterOutcome.Registered;
        var removed = 0;
        var existing = await db.PushDevices.SingleOrDefaultAsync(d => d.Endpoint == input.Endpoint, ct);
        if (existing is not null)
        {
            var state = Compare(existing.P256dh, existing.Auth, input);
            if (state == KeyState.Mismatch) throw new Abort(new(EventAdminStatus.Conflict, Code: "binding")); // endpointだけでの移管は拒否。旧行は不変
            if (state == KeyState.Match)
            {
                if (existing.UserId == s.UserId && existing.SecurityStamp == s.Stamp && existing.SessionHash == s.SessionHash)
                    return new(EventAdminStatus.Ok, PushRegisterOutcome.Unchanged); // 同一状態の再送。変更なし・監査なし
                outcome = PushRegisterOutcome.Rebound;
            }
            db.PushDevices.Remove(existing); removed++;
        }
        // 同じセッションの別端末行（endpointの差し替え）は置き換える。
        var sameSession = await db.PushDevices.Where(d => d.UserId == s.UserId && d.SessionHash == s.SessionHash && d.Endpoint != input.Endpoint).ToListAsync(ct);
        db.PushDevices.RemoveRange(sameSession); removed += sameSession.Count;
        // 削除を先に確定する（同じendpointの挿入が一意索引に当たらない順序にする）。
        if (removed > 0 && await db.SaveChangesAsync(ct) != removed) throw new Abort(new(EventAdminStatus.Failed));

        // 1利用者の上限。超過時は失効行（SecurityStamp違い・セッション失効・未記録）を先に削除し、なお超過なら拒否。
        if (await db.PushDevices.CountAsync(d => d.UserId == s.UserId, ct) >= DeviceLimit)
        {
            var stale = await db.PushDevices.Where(d => d.UserId == s.UserId && (d.SecurityStamp == null || d.SecurityStamp != s.Stamp || d.SessionHash == null ||
                db.RevokedAuthSessions.Any(r => r.TokenHash == d.SessionHash))).ToListAsync(ct);
            db.PushDevices.RemoveRange(stale);
            if (stale.Count > 0 && await db.SaveChangesAsync(ct) != stale.Count) throw new Abort(new(EventAdminStatus.Failed));
            if (await db.PushDevices.CountAsync(d => d.UserId == s.UserId, ct) >= DeviceLimit) throw new Abort(new(EventAdminStatus.Conflict, Code: "limit"));
        }

        var protector = protection.CreateProtector(ProtectorPurpose);
        var id = Guid.NewGuid().ToString();
        db.PushDevices.Add(new PushDevice
        {
            Id = id, UserId = s.UserId, Endpoint = input.Endpoint, P256dh = protector.Protect(input.P256dh), Auth = protector.Protect(input.Auth),
            SecurityStamp = s.Stamp, SessionHash = s.SessionHash
        });
        // ---- 監査：操作の事実だけ（ActorId と EntityId=端末Id）。endpoint・鍵・SessionHashは書かない。同じコミット。
        db.Audits.Add(new Audit {
            Id = "psh:" + Guid.NewGuid().ToString("N"), ActorId = s.UserId, EntityId = id, At = clock.GetUtcNow().ToUnixTimeSeconds(),
            Action = outcome == PushRegisterOutcome.Rebound ? AuditRebound : AuditRegistered
        });
        if (await db.SaveChangesAsync(ct) != 2) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventAdminStatus.Ok, outcome);
    }

    /// <summary>
    /// 解除（WP24 PR②）。Endpoint・UserId・SecurityStamp・SessionHash がすべて一致する行だけを削除する（条件付き）。
    /// 0行（存在しない・他人・別セッション・SecurityStamp違い）でも成功（冪等）で、削除したかどうかは呼び出し側へ返さない。監査 PushDeviceUnregistered は削除した場合だけ。
    /// </summary>
    public Task<EventAdminStatus> UnregisterAsync(AccountPasskeySession s, string endpoint, CancellationToken ct) =>
        RemoveAsync(s, async () =>
        {
            var row = await db.PushDevices.SingleOrDefaultAsync(d => d.Endpoint == endpoint && d.UserId == s.UserId && d.SecurityStamp == s.Stamp && d.SessionHash == s.SessionHash, ct);
            if (row is null) return;
            db.PushDevices.Remove(row);
            db.Audits.Add(new Audit {
                Id = "psh:" + Guid.NewGuid().ToString("N"), ActorId = s.UserId, EntityId = row.Id, At = clock.GetUtcNow().ToUnixTimeSeconds(), Action = AuditUnregistered
            });
            if (await db.SaveChangesAsync(ct) != 2) throw new Abort(new(EventAdminStatus.Failed));
        }, ct);

    /// <summary>
    /// 切り離し（WP24 PR②）。ログイン直後にブラウザーへ残った古い購読を、前の利用者・セッションの行から外す。
    /// 保存済みの p256dh と auth の両方を復号して入力と固定時間比較し、両方一致した行だけを所有者・セッションに関係なく削除する（鍵を持っていることが証明）。
    /// 不一致・存在しない・復号できない旧形式の行は削除せず、成功と区別しない（存在を知らせない）。監査 PushDeviceReleased は削除した場合だけ。
    /// </summary>
    public Task<EventAdminStatus> ReleaseAsync(AccountPasskeySession s, PushDeviceInput input, CancellationToken ct) =>
        RemoveAsync(s, async () =>
        {
            var row = await db.PushDevices.SingleOrDefaultAsync(d => d.Endpoint == input.Endpoint, ct);
            if (row is null || Compare(row.P256dh, row.Auth, input) != KeyState.Match) return;
            db.PushDevices.Remove(row);
            db.Audits.Add(new Audit {
                Id = "psh:" + Guid.NewGuid().ToString("N"), ActorId = s.UserId, EntityId = row.Id, At = clock.GetUtcNow().ToUnixTimeSeconds(), Action = AuditReleased
            });
            if (await db.SaveChangesAsync(ct) != 2) throw new Abort(new(EventAdminStatus.Failed));
        }, ct);

    // 削除系の共通：BEGIN IMMEDIATE の1トランザクションでセッションを再確認してから core を実行。失敗は全体を巻き戻して Failed（詳細は返さない）。
    async Task<EventAdminStatus> RemoveAsync(AccountPasskeySession s, Func<Task> core, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var auth = await SessionCoreAsync(s, ct);
                if (auth != EventAdminStatus.Ok) { await transaction.RollbackAsync(ct); return auth; }
                await core();
                await transaction.CommitAsync(ct);
                return EventAdminStatus.Ok;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result.Status; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or CryptographicException)
            {
                await transaction.RollbackAsync(ct);
                return EventAdminStatus.Failed;
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    // ---- T40 PR-1：本人の購読端末の一覧・個別解除・ほかの端末の一括解除。対象は常に UserId == s.UserId の行だけ（管理者でも他人の行は見えない・触れない）。 ----

    // endpoint のホストから通知サービスの種類（3値）。endpoint 自体は返さない。許可ホスト以外（旧データ）は "unknown"。
    static string ServiceOf(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ? uri.Host switch
        {
            "fcm.googleapis.com" => "fcm", "updates.push.services.mozilla.com" => "mozilla", "web.push.apple.com" => "apple", _ => "unknown"
        } : "unknown";

    /// <summary>
    /// 本人の購読端末の一覧（読取専用）。<c>current</c>＝行の SessionHash が現セッションと一致、<c>active</c>＝SecurityStamp が現在値と一致し、セッションが失効記録に無い。
    /// 登録時刻は監査（PushDeviceRegistered／PushDeviceRebound。ActorId＝本人・EntityId＝端末Id）の最新の At。無ければ null（推測で埋めない）。
    /// 並び：current が先頭、次に登録時刻の新しい順（null は最後）、同じなら Id。
    /// </summary>
    public async Task<PushDeviceListResult> ListAsync(AccountPasskeySession s, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var auth = await SessionCoreAsync(s, ct);
            if (auth != EventAdminStatus.Ok) { await snapshot.CommitAsync(ct); return new(auth); }
            var rows = await db.PushDevices.AsNoTracking().Where(d => d.UserId == s.UserId)
                .Select(d => new { d.Id, d.Endpoint, d.SecurityStamp, d.SessionHash, Revoked = d.SessionHash != null && db.RevokedAuthSessions.Any(r => r.TokenHash == d.SessionHash) }).ToListAsync(ct);
            var ids = rows.Select(r => r.Id).ToList();
            var times = ids.Count == 0 ? [] : (await db.Audits.AsNoTracking().Where(a => a.ActorId == s.UserId && ids.Contains(a.EntityId) && (a.Action == AuditRegistered || a.Action == AuditRebound))
                .Select(a => new { a.EntityId, a.At }).ToListAsync(ct)).GroupBy(a => a.EntityId).ToDictionary(g => g.Key, g => g.Max(x => x.At));
            await snapshot.CommitAsync(ct);
            var items = rows.Select(r => (Item: new PushDeviceListItem(r.Id, r.SessionHash is not null && r.SessionHash == s.SessionHash, ServiceOf(r.Endpoint),
                    times.TryGetValue(r.Id, out var at) ? DateTimeOffset.FromUnixTimeSeconds(at).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) : null,
                    r.SecurityStamp is not null && r.SecurityStamp == s.Stamp && r.SessionHash is not null && !r.Revoked),
                At: times.TryGetValue(r.Id, out var t) ? (long?)t : null))
                .OrderByDescending(x => x.Item.Current).ThenBy(x => x.At is null).ThenByDescending(x => x.At ?? 0).ThenBy(x => x.Item.Id, StringComparer.Ordinal)
                .Select(x => x.Item).ToList();
            return new(EventAdminStatus.Ok, items);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventAdminStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>
    /// 個別解除（T40 PR-1）。条件は Id と UserId の一致だけ（失効した自分の行も消せる）。存在しない・他人・既に消えた Id でも成功（冪等）で、削除したかどうかは返さない。
    /// 監査 PushDeviceRemoved は削除した場合だけ（ActorId＝本人・EntityId＝端末Id・Detail なし）。
    /// </summary>
    public Task<EventAdminStatus> RemoveByIdAsync(AccountPasskeySession s, string id, CancellationToken ct) =>
        RemoveAsync(s, async () =>
        {
            var row = await db.PushDevices.SingleOrDefaultAsync(d => d.Id == id && d.UserId == s.UserId, ct);
            if (row is null) return;
            db.PushDevices.Remove(row);
            db.Audits.Add(new Audit {
                Id = "psh:" + Guid.NewGuid().ToString("N"), ActorId = s.UserId, EntityId = row.Id, At = clock.GetUtcNow().ToUnixTimeSeconds(), Action = AuditRemoved
            });
            if (await db.SaveChangesAsync(ct) != 2) throw new Abort(new(EventAdminStatus.Failed));
        }, ct);

    /// <summary>
    /// ほかの端末をすべて解除（T40 PR-1）。本人の行のうち SessionHash が現セッションと一致しないもの（SessionHash なしを含む）を1トランザクションで削除し、削除した行ごとに PushDeviceRemoved を残す。
    /// 現セッションの行は残す。件数は本人の行だけの数なので存在の漏えいにならない。
    /// </summary>
    public async Task<PushRemoveOthersResult> RemoveOthersAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var removed = 0;
        var status = await RemoveAsync(s, async () =>
        {
            var rows = await db.PushDevices.Where(d => d.UserId == s.UserId && (d.SessionHash == null || d.SessionHash != s.SessionHash)).ToListAsync(ct);
            if (rows.Count == 0) return;
            var at = clock.GetUtcNow().ToUnixTimeSeconds();
            db.PushDevices.RemoveRange(rows);
            foreach (var row in rows)
                db.Audits.Add(new Audit {
                    Id = "psh:" + Guid.NewGuid().ToString("N"), ActorId = s.UserId, EntityId = row.Id, At = at, Action = AuditRemoved
                });
            if (await db.SaveChangesAsync(ct) != rows.Count * 2) throw new Abort(new(EventAdminStatus.Failed));
            removed = rows.Count;
        }, ct);
        return new(status, status == EventAdminStatus.Ok ? removed : 0);
    }

    // ---- T71 PR-T3a：テスト送信のための鍵の復号と、失効（Gone）した端末行の削除。 ----

    /// <summary>
    /// 本人（<paramref name="userId"/>）の端末の行から p256dh・auth を復号して検査済みの鍵として返す（テスト送信の直前だけ。呼び出し側は使い終えたら <see cref="PushSubscriptionKeys.Clear"/>）。
    /// 他人の行・復号できない（鍵束の喪失・旧形式）・長さ違い・点が不正は null（固定の失敗。鍵の中身は出さない・端末行は消さない）。
    /// 注意：<c>Unprotect</c> が返す string は消去できない（GC まで残る）。
    /// </summary>
    internal PushSubscriptionKeys? OpenKeys(string userId, PushDevice row)
    {
        if (row.UserId != userId) return null;
        return OpenProtected(protection, row.P256dh, row.Auth);
    }

    /// <summary>
    /// 保護済みの p256dh・auth（端末行の列の値）を復号して検査済みの鍵として返す（T71 PR③b。ワーカーも送信直前に使う）。失敗は null（鍵の中身を出さない）。
    /// 本人確認は呼び出し側の責任（<see cref="OpenKeys"/> は行の持ち主を確かめる。ワーカーは配信の束縛の指紋で確かめた行だけを渡す）。
    /// </summary>
    internal static PushSubscriptionKeys? OpenProtected(IDataProtectionProvider protection, string p256dh, string auth)
    {
        byte[]? p = null, a = null;
        try
        {
            var protector = protection.CreateProtector(ProtectorPurpose);
            p = PushDeviceRules.DecodeBase64Url(protector.Unprotect(p256dh));
            a = PushDeviceRules.DecodeBase64Url(protector.Unprotect(auth));
            if (p is not null && a is not null && a.Length == PushDeviceRules.AuthLength && PushDeviceRules.IsValidP256Point(p)) return new PushSubscriptionKeys(p, a);
        }
        catch (CryptographicException) { }
        if (p is not null) CryptographicOperations.ZeroMemory(p);
        if (a is not null) CryptographicOperations.ZeroMemory(a);
        return null;
    }

    /// <summary>
    /// 送信で購読が失効（404／410）と分かった本人の端末行を削除する（ワーカーと同じく Id と endpoint の一致だけ。監査 PushDeviceGone）。セッションが無効なら何もしない。
    /// </summary>
    public Task<EventAdminStatus> RemoveGoneAsync(AccountPasskeySession s, string deviceId, string endpoint, CancellationToken ct) =>
        RemoveAsync(s, async () =>
        {
            var row = await db.PushDevices.SingleOrDefaultAsync(d => d.Id == deviceId && d.UserId == s.UserId && d.Endpoint == endpoint, ct);
            if (row is null) return;
            db.PushDevices.Remove(row);
            db.Audits.Add(new Audit {
                Id = "psg:" + Guid.NewGuid().ToString("N"), ActorId = s.UserId, EntityId = row.Id, At = clock.GetUtcNow().ToUnixTimeSeconds(), Action = AuditGone
            });
            if (await db.SaveChangesAsync(ct) != 2) throw new Abort(new(EventAdminStatus.Failed));
        }, ct);
}
