using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum EventAdminAssignStatus { Ok, Unauthorized, NotFound, Conflict, Invalid, Failed }

/// <summary>検証済みの担当管理者の割当入力。<c>UserIds</c> は保存後の担当管理者の全件（全置換。空＝0人）。</summary>
public sealed record EventAdminAssignInput(string OperationId, string ExpectedVersion, string[] UserIds);

public sealed record AssignedAdmin(string UserId, string DisplayName);
/// <summary><c>CanManage</c>：この操作者が保存後もこのイベントを管理できるか（全体管理者、または保存後も担当管理者）。</summary>
public sealed record EventAdminAssignState(AssignedAdmin[] Admins, string AdminVersion, bool CanManage);
public sealed record EventAdminCandidate(string UserId, string DisplayName);
public sealed record EventAdminAssignResult(EventAdminAssignStatus Status, EventAdminAssignState? State = null, string? CurrentVersion = null, string? Code = null, EventAdminCandidate[]? Candidates = null);

public sealed class EventAdminAssignInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// 担当管理者の割当の入力検査（WP14 PR①）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// </summary>
public static class EventAdminAssignRules
{
    public const int CountMax = 20, IdMax = 128, QueryMin = 2, QueryMax = 50;
    static readonly string[] Fields = ["operationId", "expectedVersion", "userIds"];

    // 孤立サロゲートはSQLiteのUTF-8保存で壊れるため拒否する。制御文字（改行・タブ含む）も拒否する。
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

    public static EventAdminAssignInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new EventAdminAssignInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new EventAdminAssignInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;

        var op = P("operationId");
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new EventAdminAssignInputException("operationId");
        var version = P("expectedVersion");
        if (version.ValueKind != JsonValueKind.String || version.GetString() is not { Length: 64 } versionText || !versionText.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new EventAdminAssignInputException("expectedVersion");
        var ids = P("userIds");
        if (ids.ValueKind != JsonValueKind.Array) throw new EventAdminAssignInputException("userIds");
        if (ids.GetArrayLength() > CountMax) throw new EventAdminAssignInputException("count");
        var users = new List<string>();
        foreach (var e in ids.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.String || e.GetString() is not { Length: >= 1 and <= IdMax } s || !Clean(s)) throw new EventAdminAssignInputException("userIds");
            users.Add(s);
        }
        if (users.Distinct(StringComparer.Ordinal).Count() != users.Count) throw new EventAdminAssignInputException("userIds");
        return new EventAdminAssignInput(opGuid.ToString("D"), versionText, users.ToArray());
    }

    /// <summary>候補検索の本文 <c>{query}</c>。trim後2〜50字・制御文字不可。</summary>
    public static string ParseQuery(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new EventAdminAssignInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != 1 || properties[0].Name != "query") throw new EventAdminAssignInputException("body");
        var e = properties[0].Value;
        if (e.ValueKind != JsonValueKind.String) throw new EventAdminAssignInputException("query");
        var text = e.GetString()!;
        if (!Clean(text)) throw new EventAdminAssignInputException("query"); // trim前に制御文字（改行を含む）を拒否する
        text = text.Trim();
        if (text.Length is < QueryMin or > QueryMax) throw new EventAdminAssignInputException("query");
        return text;
    }
}

/// <summary>
/// 担当管理者（または全体管理者）によるイベントの担当管理者の割当（WP14 PR①）。権限は毎回DBで確認し、claimを信用しない。
/// 保存は BEGIN IMMEDIATE の1トランザクション：セッション再確認 → 担当／全体管理者の再確認（非担当・不明は区別しない）→ 冪等照合 → 担当一覧の内容版の照合（409）→
/// 追加対象の検査（有効かつメール確認済みだけ。外れ・不明は区別せず400）→ 差分のINSERT／DELETE（行数確認）→ Audits → コミット。途中失敗は全体を巻き戻す。
/// 全置換だが差分だけを書く（変更が無ければ版も監査も書かない）。自己解除と0人を許可する（全体管理者は常に管理できる）。
/// 概要・フェーズ・タイムテーブル・設問・回答には触れない。メールは応答にも監査にも出さず、表示名は監査の Detail にだけ（40字まで）書く。
/// 冪等性（migrationなし）：<c>Audits.Id = "eva:" + H(actor|eventId|operationId) + ":" + H(要求の正規形)</c>（複数行は接尾辞 <c>#n</c>）。
/// </summary>
public sealed class EventAdminAssignService(ApplicationDbContext db, TimeProvider clock, ILookupNormalizer normalizer)
{
    public const string GrantedAction = "EventAdminGranted", RevokedAction = "EventAdminRevoked";
    public const int CandidateMax = 10;
    const string KeyPrefix = "eva:";

    sealed class Abort(EventAdminAssignResult result) : Exception { public EventAdminAssignResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    /// <summary>担当一覧の内容版：そのイベントの EventAdmins 全行（UserId順）の <c>UserId|GrantedAt</c> のSHA-256（hex）。</summary>
    public static string AdminVersion(IEnumerable<EventAdmin> rows) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", rows.OrderBy(a => a.UserId, StringComparer.Ordinal).Select(a => a.UserId + "|" + a.GrantedAt)))));

    static string Canonical(EventAdminAssignInput i) => JsonSerializer.Serialize(new object?[] { i.ExpectedVersion, i.UserIds.Order(StringComparer.Ordinal).ToArray() }); // 全置換の集合（並びは内容でない）

    // 通常セッションの再確認と、対象イベントへの権限（全体管理者または担当管理者）。非担当・不明は同じNotFound。
    async Task<(EventAdminAssignStatus Status, bool IsAdmin)> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (EventAdminAssignStatus.Unauthorized, false);
        var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Select(x => new { x.Id, Admin = x.Admins.Any(a => a.UserId == s.UserId) }).SingleOrDefaultAsync(ct);
        if (e is null || !user.IsAdmin && !e.Admin) return (EventAdminAssignStatus.NotFound, false);
        return (EventAdminAssignStatus.Ok, user.IsAdmin);
    }

    async Task<EventAdminAssignState> StateAsync(string eventId, string selfId, bool isAdmin, CancellationToken ct)
    {
        var rows = await db.EventAdmins.AsNoTracking().Where(a => a.EventId == eventId).ToListAsync(ct);
        var ids = rows.Select(r => r.UserId).ToArray();
        var names = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName }).ToListAsync(ct);
        var admins = rows.Select(r => new AssignedAdmin(r.UserId, names.FirstOrDefault(n => n.Id == r.UserId)?.DisplayName ?? ""))
            .OrderBy(a => a.DisplayName, StringComparer.Ordinal).ThenBy(a => a.UserId, StringComparer.Ordinal).ToArray();
        return new(admins, AdminVersion(rows), isAdmin || ids.Contains(selfId, StringComparer.Ordinal));
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<EventAdminAssignStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, _) = await AuthorizeCoreAsync(s, eventId, ct);
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventAdminAssignStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventAdminAssignResult> ReadAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, isAdmin) = await AuthorizeCoreAsync(s, eventId, ct);
            if (status != EventAdminAssignStatus.Ok) return new(status);
            var state = await StateAsync(eventId, s.UserId, isAdmin, ct);
            await snapshot.CommitAsync(ct);
            return new(EventAdminAssignStatus.Ok, state);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventAdminAssignStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    static string LikeEscape(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>
    /// 候補検索（書込みなし）。有効・メール確認済み・当該イベントで未担当の利用者を、表示名の部分一致（ASCIIは大文字小文字を区別しない）または
    /// 正規化後のメールの完全一致で最大10件。メールは選択も返却もしない（メールで見つかったかを区別させない）。
    /// </summary>
    public async Task<EventAdminAssignResult> CandidatesAsync(AccountPasskeySession s, string eventId, string query, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, _) = await AuthorizeCoreAsync(s, eventId, ct);
            if (status != EventAdminAssignStatus.Ok) return new(status);
            var pattern = "%" + LikeEscape(query) + "%";
            var normalized = normalizer.NormalizeEmail(query);
            var found = await db.Users.AsNoTracking()
                .Where(u => u.Enabled && u.EmailConfirmed && !db.EventAdmins.Any(a => a.EventId == eventId && a.UserId == u.Id) &&
                            (EF.Functions.Like(u.DisplayName, pattern, "\\") || u.NormalizedEmail == normalized))
                .OrderBy(u => u.DisplayName).ThenBy(u => u.Id)
                .Select(u => new EventAdminCandidate(u.Id, u.DisplayName)).Take(CandidateMax).ToListAsync(ct);
            await snapshot.CommitAsync(ct);
            return new(EventAdminAssignStatus.Ok, Candidates: found.ToArray());
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventAdminAssignStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventAdminAssignResult> SaveAsync(AccountPasskeySession s, string eventId, EventAdminAssignInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、版の照合と更新の間に他の保存が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await SaveCoreAsync(s, eventId, input, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(EventAdminAssignStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<EventAdminAssignResult> SaveCoreAsync(AccountPasskeySession s, string eventId, EventAdminAssignInput input, CancellationToken ct)
    {
        var (status, isAdmin) = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != EventAdminAssignStatus.Ok) throw new Abort(new(status));
        var now = clock.GetUtcNow();

        // 冪等再送：同じ（操作者, イベント, operationId）の記録があれば、要求の正規形が一致するときだけ現在の状態を返す。
        var prefix = KeyPrefix + H(s.UserId + "|" + eventId + "|" + input.OperationId) + ":";
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).ToListAsync(ct);
        previous = previous.Where(a => a.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            if (previous.Any(a => a == key || a.StartsWith(key + "#", StringComparison.Ordinal))) return new(EventAdminAssignStatus.Ok, await StateAsync(eventId, s.UserId, isAdmin, ct));
            throw new Abort(new(EventAdminAssignStatus.Conflict, Code: "operationId"));
        }

        var rows = await db.EventAdmins.AsNoTracking().Where(a => a.EventId == eventId).ToListAsync(ct);
        var currentVersion = AdminVersion(rows);
        if (currentVersion != input.ExpectedVersion) throw new Abort(new(EventAdminAssignStatus.Conflict, CurrentVersion: currentVersion, Code: "adminVersion"));

        var existing = rows.Select(r => r.UserId).ToHashSet(StringComparer.Ordinal);
        var desired = input.UserIds.ToHashSet(StringComparer.Ordinal);
        var toAdd = desired.Where(u => !existing.Contains(u)).Order(StringComparer.Ordinal).ToArray();
        var toRemove = existing.Where(u => !desired.Contains(u)).Order(StringComparer.Ordinal).ToArray();
        if (toAdd.Length == 0 && toRemove.Length == 0) return new(EventAdminAssignStatus.Ok, await StateAsync(eventId, s.UserId, isAdmin, ct)); // 変更なし：版も監査も書かない

        // ---- 追加できるのは有効かつメール確認済みの利用者だけ。外れ・不明は区別せず400。解除は状態を問わない。
        if (toAdd.Length > 0)
        {
            var eligible = await db.Users.AsNoTracking().Where(u => toAdd.Contains(u.Id) && u.Enabled && u.EmailConfirmed).Select(u => u.Id).ToListAsync(ct);
            if (eligible.Count != toAdd.Length) throw new Abort(new(EventAdminAssignStatus.Invalid, Code: "userId"));
        }

        // ---- 反映（差分だけ）。削除は行数を確認する。
        foreach (var id in toRemove)
        {
            var count = await db.EventAdmins.Where(a => a.EventId == eventId && a.UserId == id).ExecuteDeleteAsync(ct);
            if (count != 1) throw new Abort(new(EventAdminAssignStatus.Failed));
        }
        if (toAdd.Length > 0)
        {
            var grantedAt = ProfileQrService.Format(now);
            db.EventAdmins.AddRange(toAdd.Select(id => new EventAdmin { EventId = eventId, UserId = id, GrantedAt = grantedAt }));
            if (await db.SaveChangesAsync(ct) != toAdd.Length) throw new Abort(new(EventAdminAssignStatus.Failed));
            db.ChangeTracker.Clear();
        }

        // ---- 監査：操作の事実（<イベントID>/<利用者ID>）と、サーバーが組み立てた短い要約（Detail。N04）。同じコミット。
        // Detail は「追加：表示名」「解除：表示名」（自己解除は「（自己解除）」付き）だけ。メール・利用者ID・内部IDは入れない。
        var at = now.ToUnixTimeSeconds();
        var touched = toAdd.Concat(toRemove).ToArray();
        var nameRows = await db.Users.AsNoTracking().Where(u => touched.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName }).ToListAsync(ct);
        string Who(string id) => AuditDetailText.Name(nameRows.FirstOrDefault(n => n.Id == id)?.DisplayName, "（表示名なし）");
        var actions = toAdd.Select(id => (Action: GrantedAction, Id: id, Detail: AuditDetailText.Summary("追加：" + Who(id))))
            .Concat(toRemove.Select(id => (Action: RevokedAction, Id: id, Detail: AuditDetailText.Summary("解除：" + Who(id) + (id == s.UserId ? "（自己解除）" : "")))))
            .ToArray();
        for (var i = 0; i < actions.Length; i++)
        {
            var granted = actions[i].Action == GrantedAction;
            var was = AuditState.Build(("担当管理者", granted ? "なし" : "あり"));
            var after = AuditState.Build(("担当管理者", granted ? "あり" : "なし"));
            db.Audits.Add(new Audit { Id = i == 0 ? key : key + "#" + i, ActorId = s.UserId, Action = actions[i].Action, EntityId = eventId + "/" + actions[i].Id, Detail = actions[i].Detail, BeforeState = was, AfterState = after, At = at });
        }
        if (await db.SaveChangesAsync(ct) != actions.Length) throw new Abort(new(EventAdminAssignStatus.Failed));
        db.ChangeTracker.Clear();

        return new(EventAdminAssignStatus.Ok, await StateAsync(eventId, s.UserId, isAdmin, ct));
    }
}
