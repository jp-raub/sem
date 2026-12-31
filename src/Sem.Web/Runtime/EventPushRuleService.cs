using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum EventPushRuleStatus { Ok, Unauthorized, NotFound, Conflict, Failed }

/// <summary>管理ルールの保存結果。<c>Version</c> は行が無い（OFFが既定値のまま）なら 0。</summary>
public sealed record EventPushRuleResult(EventPushRuleStatus Status, bool Enabled = false, long Version = 0, int? LeadMinutes = null);

/// <summary>
/// 管理ルール（開催通知・準備通知）の保存（WP25 PR⑥。サーバーのみ・UIは未接続）。<c>EventPushRules</c> を書く経路はこのサービスだけ。
/// 経路名 <c>opening</c>／<c>preparation</c> を保存側の <c>OpeningReminder</c>／<c>SongPreparation</c> へ対応づける。新規ルールはOFF（行なし＝OFF）。
/// 権限：全体管理者、またはそのイベントの担当管理者（毎回DBで確認し、BEGIN IMMEDIATE のTx内で再確認。権限なし・不明イベントは区別せず NotFound）。
/// 判定（Tx内）：行なし＋期待版0＋OFF＝何も書かない（Version 0）／行なし＋期待版0＋ON＝Version 1で挿入／行なし＋期待版≠0＝競合／
/// 行あり＋期待版＝現在版：同値は変更なし、値違いは <c>WHERE Version = 読んだ値</c> の条件付きUPDATE（Version+1。行数が1でなければ失敗）／行あり＋期待版≠現在版：直前の同一操作の再送（現在版＝期待版+1・同じON/OFF・同じ操作者の監査あり）だけ成功、他は競合。
/// ONにした時刻（ArmedAt）とその時点の進行 RowVersion（ArmedProgressVersion。進行の行が無ければ0）を記録し、有効化前の予定は遡及して送らない。OFFにするとArmed 2列はnull。
/// 冪等性（migrationなし）：<c>Audits.Id = "evr:" + H(操作者|イベント|種別|新しい版|ON/OFF)</c>。同じ遷移は二重に作らない。監査は種別（有効化／無効化）とイベントIDだけ。
/// 時刻は <see cref="TimeProvider"/> の Unix 秒。Push購読の有無は条件にしない。ログへは何も出さない。
/// </summary>
public sealed class EventPushRuleService(ApplicationDbContext db, TimeProvider clock)
{
    public const string EnabledAction = "EventPushRuleEnabled", DisabledAction = "EventPushRuleDisabled", LeadChangedAction = "EventPushRuleLeadChanged";
    public const string OpeningRoute = "opening", PreparationRoute = "preparation";
    const string KeyPrefix = "evr:";
    /// <summary>「何分前」の許す範囲（分）。</summary>
    public const int MinLeadMinutes = 1, MaxLeadMinutes = 1440;

    sealed class Abort(EventPushRuleResult result) : Exception { public EventPushRuleResult Result { get; } = result; }

    /// <summary>経路名から保存側の種別へ。未知の経路名は null。</summary>
    public static string? KindOf(string route) => route switch { OpeningRoute => "OpeningReminder", PreparationRoute => "SongPreparation", _ => null };

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static string AuditKey(string actor, string eventId, string kind, long version, bool enabled) =>
        KeyPrefix + H(string.Join("|", actor, eventId, kind, version, enabled ? "1" : "0"));

    async Task<EventPushRuleStatus> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return EventPushRuleStatus.Unauthorized;
        var manages = await db.SessionEvents.AsNoTracking().Where(e => e.Id == eventId).Select(e => new { Admin = e.Admins.Any(a => a.UserId == s.UserId) }).SingleOrDefaultAsync(ct);
        return manages is null || !user.IsAdmin && !manages.Admin ? EventPushRuleStatus.NotFound : EventPushRuleStatus.Ok;
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<EventPushRuleStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var status = await AuthorizeCoreAsync(s, eventId, ct);
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventPushRuleStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <param name="resetLead">true＝何分前を空（サービスの既定）へ戻す（leadMinutes と同時には使わない）。</param>
    /// <param name="leadMinutes">何分前に送るか（1〜1440）。null＝変えない（行を新しく作るときは NULL＝サービスの既定）。OFFのまま行なしの場合は保存しない。</param>
    public async Task<EventPushRuleResult> SaveAsync(AccountPasskeySession s, string eventId, string kind, bool enabled, long expectedVersion, CancellationToken ct, int? leadMinutes = null, bool resetLead = false)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化する。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await CoreAsync(s, eventId, kind, enabled, expectedVersion, leadMinutes, resetLead, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(EventPushRuleStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<EventPushRuleResult> CoreAsync(AccountPasskeySession s, string eventId, string kind, bool enabled, long expectedVersion, int? leadMinutes, bool resetLead, CancellationToken ct)
    {
        var auth = await AuthorizeCoreAsync(s, eventId, ct);
        if (auth != EventPushRuleStatus.Ok) throw new Abort(new(auth));
        if (leadMinutes is { } lm && (lm < EventPushRuleService.MinLeadMinutes || lm > EventPushRuleService.MaxLeadMinutes)) throw new Abort(new(EventPushRuleStatus.Failed));
        var unix = clock.GetUtcNow().ToUnixTimeSeconds();
        var action = enabled ? EnabledAction : DisabledAction; // 何分前だけの変更は更新の分岐で LeadChangedAction に替える
        var row = await db.Set<EventPushRule>().AsNoTracking().Where(r => r.EventId == eventId && r.Kind == kind).Select(r => new { r.Enabled, r.Version, r.LeadMinutes }).SingleOrDefaultAsync(ct);
        if (row is null)
        {
            if (expectedVersion != 0) throw new Abort(new(EventPushRuleStatus.Conflict));
            if (!enabled) return new(EventPushRuleStatus.Ok, false, 0); // OFFが既定値。行は作らない。
            var progress = await ProgressVersionAsync(eventId, ct);
            db.Set<EventPushRule>().Add(new EventPushRule { EventId = eventId, Kind = kind, Enabled = true, Version = 1, ChangedAt = unix, ArmedAt = unix, ArmedProgressVersion = progress, LeadMinutes = leadMinutes });
            var firstAfter = AuditState.Build(("種類", kind), ("有効", true), ("何分前", leadMinutes?.ToString() ?? "既定"));
            db.Audits.Add(new Audit { Id = AuditKey(s.UserId, eventId, kind, 1, true), ActorId = s.UserId, Action = action, EntityId = eventId, At = unix, BeforeState = AuditState.Build(("種類", kind), ("有効", false)), AfterState = firstAfter });
            if (await db.SaveChangesAsync(ct) != 2) throw new Abort(new(EventPushRuleStatus.Failed));
            db.ChangeTracker.Clear();
            return new(EventPushRuleStatus.Ok, true, 1, leadMinutes);
        }
        if (expectedVersion != row.Version)
        {
            // 直前の同一操作の再送だけは成功として返す（二重に更新しない）。それ以外の版の食い違いは競合。
            var key = AuditKey(s.UserId, eventId, kind, row.Version, row.Enabled);
            if (row.Version == expectedVersion + 1 && row.Enabled == enabled && (resetLead ? row.LeadMinutes is null : leadMinutes is null || leadMinutes == row.LeadMinutes) && await db.Audits.AsNoTracking().AnyAsync(a => a.Id == key, ct))
                return new(EventPushRuleStatus.Ok, row.Enabled, row.Version, row.LeadMinutes);
            throw new Abort(new(EventPushRuleStatus.Conflict));
        }
        var newLead = resetLead ? null : leadMinutes ?? row.LeadMinutes; // resetLead＝何分前を空にして既定（NULL）へ戻す
        var leadChanged = newLead != row.LeadMinutes;
        if (row.Enabled == enabled && !leadChanged) return new(EventPushRuleStatus.Ok, enabled, row.Version, row.LeadMinutes);
        var old = row.Version;
        int updated;
        if (row.Enabled == enabled)
        {
            // 何分前だけの変更。有効化の時刻・進行の版は変えない（遡及して送らない前提を保つ）。
            updated = await db.Set<EventPushRule>().Where(r => r.EventId == eventId && r.Kind == kind && r.Version == old)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Version, old + 1).SetProperty(r => r.ChangedAt, unix).SetProperty(r => r.LeadMinutes, newLead), ct);
            action = LeadChangedAction;
        }
        else
        {
            var armed = enabled ? await ProgressVersionAsync(eventId, ct) : (long?)null;
            updated = await db.Set<EventPushRule>().Where(r => r.EventId == eventId && r.Kind == kind && r.Version == old)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Enabled, enabled).SetProperty(r => r.Version, old + 1).SetProperty(r => r.ChangedAt, unix)
                    .SetProperty(r => r.ArmedAt, enabled ? unix : (long?)null).SetProperty(r => r.ArmedProgressVersion, armed).SetProperty(r => r.LeadMinutes, newLead), ct);
        }
        if (updated == 0) throw new Abort(new(EventPushRuleStatus.Conflict));
        if (updated != 1) throw new Abort(new(EventPushRuleStatus.Failed));
        var ruleBefore = AuditState.Build(("種類", kind), ("有効", row.Enabled), ("何分前", row.LeadMinutes?.ToString() ?? "既定"));
        var ruleAfter = AuditState.Build(("種類", kind), ("有効", enabled), ("何分前", newLead?.ToString() ?? "既定"));
        db.Audits.Add(new Audit { Id = AuditKey(s.UserId, eventId, kind, old + 1, enabled), ActorId = s.UserId, Action = action, EntityId = eventId, At = unix, BeforeState = ruleBefore, AfterState = ruleAfter });
        if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventPushRuleStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventPushRuleStatus.Ok, enabled, old + 1, newLead);
    }

    // 進行の行が無いイベントは0（DBのCHECK：ONのとき ArmedProgressVersion は0以上）。
    async Task<long> ProgressVersionAsync(string eventId, CancellationToken ct) =>
        await db.EventProgressStates.AsNoTracking().Where(p => p.EventId == eventId).Select(p => (long?)p.RowVersion).SingleOrDefaultAsync(ct) ?? 0;
}
