using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>権限変更1件の検証済み入力。<c>Expected</c> は画面が見ていた全体管理者かどうか、<c>IsAdmin</c> は変更後の値（常に異なる）。</summary>
public sealed record AdminRoleChange(string UserId, bool Expected, bool IsAdmin);
public sealed record AdminRoleInput(string OperationId, AdminRoleChange[] Changes);
public sealed record AdminRoleUser(string Id, bool IsAdmin);
public sealed record AdminRoleResult(EventAdminStatus Status, AdminRoleUser[]? Users = null, string? Code = null);

public sealed class AdminRoleInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// 権限変更の入力検査（WP22 PR①）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 件数1〜100は暫定値（1画面で扱える利用者数の目安）。
/// </summary>
public static class AdminRoleEditRules
{
    public const int ChangesMax = 100, IdMax = 128;
    static readonly string[] Fields = ["operationId", "changes"];
    static readonly string[] ItemFields = ["userId", "expectedIsAdmin", "isAdmin"];

    static bool Clean(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsControl(c)) return false;
            if (char.IsHighSurrogate(c)) { if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false; i++; }
            else if (char.IsLowSurrogate(c)) return false;
        }
        return true;
    }

    public static AdminRoleInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new AdminRoleInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new AdminRoleInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;

        var op = P("operationId");
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new AdminRoleInputException("operationId");
        var changes = P("changes");
        if (changes.ValueKind != JsonValueKind.Array || changes.GetArrayLength() is < 1 or > ChangesMax) throw new AdminRoleInputException("changes");
        var items = new List<AdminRoleChange>();
        foreach (var item in changes.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new AdminRoleInputException("changes");
            var fields = item.EnumerateObject().ToArray();
            if (fields.Length != ItemFields.Length || fields.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != ItemFields.Length || !ItemFields.All(f => fields.Any(x => x.Name == f)))
                throw new AdminRoleInputException("changes");
            JsonElement F(string name) => fields.Single(f => f.Name == name).Value;
            var id = F("userId");
            if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: >= 1 and <= IdMax } userId || !Clean(userId)) throw new AdminRoleInputException("userId");
            var expected = F("expectedIsAdmin"); var target = F("isAdmin");
            if (expected.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || target.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new AdminRoleInputException("changes");
            if (expected.GetBoolean() == target.GetBoolean()) throw new AdminRoleInputException("changes"); // 変更でない項目は送らない
            items.Add(new AdminRoleChange(userId, expected.GetBoolean(), target.GetBoolean()));
        }
        if (items.Select(i => i.UserId).Distinct(StringComparer.Ordinal).Count() != items.Count) throw new AdminRoleInputException("userId");
        return new AdminRoleInput(opGuid.ToString("D"), items.ToArray());
    }
}

/// <summary>
/// 全体管理者による全体管理権限（<c>AspNetUsers.IsAdmin</c>）の付与・解除（WP22 PR①。UIは未接続）。<c>IsAdmin</c> を false に書く経路はこのサービスだけ。
/// 権限は毎回DBで確認し、claimを信用しない。BEGIN IMMEDIATE の1トランザクション：操作者の再確認 → 冪等照合 → 対象の読込と期待値照合（roleChanged）→
/// 特権アカウント（<c>Bootstrap</c>）の拒否（privileged）→ 付与資格（notEligible）→ 使える全体管理者が0人になる保存の拒否（lastAdmin）→
/// 行ごとの条件付きUPDATE（<c>Id</c>・<c>IsAdmin = 期待値</c>・<c>Bootstrap = 0</c>）と行数確認 → Audits → コミット。途中失敗は全体を巻き戻す。
/// 書くのは <c>IsAdmin</c> と <c>ConcurrencyStamp</c> だけ。<c>Bootstrap</c>・<c>SecurityStamp</c>（既存セッションを失効させない。権限は毎回DB確認のため降格は次の要求から即時に効く）には書かない。
/// 冪等性（migrationなし）：<c>Audits.Id = "adr:" + H(actor|operationId) + ":" + H(要求の正規形)</c>（複数行は接尾辞 <c>#n</c>）。要求の正規形は利用者IDの順で並べ、送信順に依存しない。
/// 監査は対象の利用者IDと付与／解除の事実だけ（名前・メール・理由は書かない）。
/// </summary>
public sealed class AdminRoleEditService(ApplicationDbContext db, TimeProvider clock)
{
    public const string GrantedAction = "AdminRoleGranted", RevokedAction = "AdminRoleRevoked";
    const string KeyPrefix = "adr:";

    sealed class Abort(AdminRoleResult result) : Exception { public AdminRoleResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    static string Canonical(AdminRoleInput i) => JsonSerializer.Serialize(i.Changes.OrderBy(c => c.UserId, StringComparer.Ordinal).Select(c => new object[] { c.UserId, c.Expected, c.IsAdmin }).ToArray());

    // 通常セッションの再確認（Enabled・メール確認・SecurityStamp・失効）と、現在のDBの全体管理者権限。
    async Task<EventAdminStatus> AuthorizeCoreAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return EventAdminStatus.Unauthorized;
        return user.IsAdmin ? EventAdminStatus.Ok : EventAdminStatus.Forbidden;
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／403の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<EventAdminStatus> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var status = await AuthorizeCoreAsync(s, ct);
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventAdminStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<AdminRoleResult> SaveAsync(AccountPasskeySession s, AdminRoleInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、期待値の照合と更新の間に他の権限変更が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await SaveCoreAsync(s, input, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(EventAdminStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<AdminRoleResult> CurrentAsync(AdminRoleInput input, CancellationToken ct)
    {
        var ids = input.Changes.Select(c => c.UserId).ToArray();
        var rows = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new AdminRoleUser(u.Id, u.IsAdmin)).ToListAsync(ct);
        var byId = rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
        return new(EventAdminStatus.Ok, ids.Where(byId.ContainsKey).Select(id => byId[id]).ToArray());
    }

    async Task<AdminRoleResult> SaveCoreAsync(AccountPasskeySession s, AdminRoleInput input, CancellationToken ct)
    {
        var auth = await AuthorizeCoreAsync(s, ct);
        if (auth != EventAdminStatus.Ok) throw new Abort(new(auth));

        // 冪等再送：同じ（操作者, operationId）の記録があれば、要求の正規形が一致するときだけ現在の状態を返す。
        var prefix = KeyPrefix + H(s.UserId + "|" + input.OperationId) + ":";
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).ToListAsync(ct);
        previous = previous.Where(a => a.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            if (previous.Any(a => a == key || a.StartsWith(key + "#", StringComparison.Ordinal))) return await CurrentAsync(input, ct);
            throw new Abort(new(EventAdminStatus.Conflict, Code: "operationId"));
        }

        // ---- 対象の読込と期待値の照合。存在しない・期待値と違う対象が1件でもあれば全体を拒否（roleChanged）。
        var ids = input.Changes.Select(c => c.UserId).ToArray();
        var rows = (await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.IsAdmin, u.Bootstrap, u.Enabled, u.EmailConfirmed }).ToListAsync(ct)).ToDictionary(u => u.Id, StringComparer.Ordinal);
        if (input.Changes.Any(c => !rows.TryGetValue(c.UserId, out var u) || u.IsAdmin != c.Expected)) throw new Abort(new(EventAdminStatus.Conflict, Code: "roleChanged"));
        // 特権アカウント（Bootstrap）の権限は、付与も解除もこのAPIでは変えない。
        if (input.Changes.Any(c => rows[c.UserId].Bootstrap)) throw new Abort(new(EventAdminStatus.Conflict, Code: "privileged"));
        // 付与資格：有効・メール確認済み・進行中の復旧がない（表示用の canRecover の判定と同じ「進行中」）。
        var grantIds = input.Changes.Where(c => c.IsAdmin).Select(c => c.UserId).ToArray();
        if (grantIds.Length > 0)
        {
            if (grantIds.Any(id => !rows[id].Enabled || !rows[id].EmailConfirmed)) throw new Abort(new(EventAdminStatus.Conflict, Code: "notEligible"));
            var nowSeconds = clock.GetUtcNow().ToUnixTimeSeconds();
            if (await db.PasskeyRecoveryOperations.AsNoTracking().AnyAsync(o => grantIds.Contains(o.UserId) &&
                    (o.Status == "HostPrepared" || o.Status == "EmailConfirmed" || o.Status == "Pending" && o.ExpiresAt > nowSeconds), ct))
                throw new Abort(new(EventAdminStatus.Conflict, Code: "notEligible"));
        }
        // 使える全体管理者（IsAdmin かつ有効かつメール確認済み）が、変更後に1人未満になる保存は拒否する（自己降格も同じ規則で守る）。
        var others = await db.Users.AsNoTracking().CountAsync(u => u.IsAdmin && u.Enabled && u.EmailConfirmed && !ids.Contains(u.Id), ct);
        var afterTargets = input.Changes.Count(c => c.IsAdmin && rows[c.UserId].Enabled && rows[c.UserId].EmailConfirmed);
        if (others + afterTargets < 1) throw new Abort(new(EventAdminStatus.Conflict, Code: "lastAdmin"));

        // ---- 反映：1行ずつ条件付きUPDATE。行数が1でなければ原因を再判定して全体を巻き戻す。
        foreach (var c in input.Changes)
        {
            var expected = c.Expected; var target = c.IsAdmin; var userId = c.UserId;
            var changed = await db.Users.Where(u => u.Id == userId && u.IsAdmin == expected && !u.Bootstrap)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.IsAdmin, target).SetProperty(x => x.ConcurrencyStamp, Guid.NewGuid().ToString("N")), ct);
            if (changed == 1) continue;
            var now = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.IsAdmin, u.Bootstrap }).SingleOrDefaultAsync(ct);
            if (now is null || now.IsAdmin != expected) throw new Abort(new(EventAdminStatus.Conflict, Code: "roleChanged"));
            if (now.Bootstrap) throw new Abort(new(EventAdminStatus.Conflict, Code: "privileged"));
            throw new Abort(new(EventAdminStatus.Failed));
        }

        // ---- 監査：操作の事実（対象の利用者ID）だけ。名前・メール・理由は書かない。同じコミット。
        var at = clock.GetUtcNow().ToUnixTimeSeconds();
        for (var i = 0; i < input.Changes.Length; i++)
        {
            // 状態データは権限の有無だけ（名前・メールは入れない。対象は利用者ID）。
            var was = AuditState.Build(("全体管理者の権限", input.Changes[i].IsAdmin ? "なし" : "あり"));
            var after = AuditState.Build(("全体管理者の権限", input.Changes[i].IsAdmin ? "あり" : "なし"));
            db.Audits.Add(new Audit { Id = i == 0 ? key : key + "#" + i, ActorId = s.UserId, Action = input.Changes[i].IsAdmin ? GrantedAction : RevokedAction, EntityId = input.Changes[i].UserId, BeforeState = was, AfterState = after, At = at });
        }
        if (await db.SaveChangesAsync(ct) != input.Changes.Length) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        return await CurrentAsync(input, ct);
    }
}
