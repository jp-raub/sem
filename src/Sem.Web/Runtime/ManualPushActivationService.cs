using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>検証済みの全体スイッチ変更の入力。</summary>
public sealed record ManualPushActivationInput(string OperationId, long ExpectedEpoch, bool Enabled);
public sealed record ManualPushActivationView(bool Enabled, long Epoch);
public sealed record ManualPushActivationResult(EventAdminStatus Status, ManualPushActivationView? View = null, string? Code = null);

public sealed class ManualPushActivationInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>入力検査。項目は operationId・expectedEpoch・enabled のちょうど3つ。余分・重複・欠落・型違いは固定語で拒否し、入力値は応答へ含めない。</summary>
public static class ManualPushActivationRules
{
    static readonly string[] Fields = ["operationId", "expectedEpoch", "enabled"];

    public static ManualPushActivationInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new ManualPushActivationInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new ManualPushActivationInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var op = P("operationId");
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } text || !Guid.TryParseExact(text, "D", out var guid) || guid == Guid.Empty)
            throw new ManualPushActivationInputException("operationId");
        var epoch = P("expectedEpoch");
        if (epoch.ValueKind != JsonValueKind.Number || !epoch.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) throw new ManualPushActivationInputException("expectedEpoch");
        var enabled = P("enabled");
        if (enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ManualPushActivationInputException("enabled");
        return new ManualPushActivationInput(guid.ToString("D"), expected, enabled.ValueKind == JsonValueKind.True);
    }
}

/// <summary>
/// 任意通知のPush配信の全体スイッチ（<c>ManualNotificationPushActivation</c> の唯一の行）の読取と変更。全体管理者だけ（毎回DBで確認。非管理者は呼び出し側が404にする）。
/// 行が無い状態はOFF・Epoch 0。値が変わる遷移だけ新しいEpochへ進める（行なし→ON は Epoch 1 で INSERT、行ありは <c>UPDATE ... WHERE Epoch = 期待値</c> の行数確認で Epoch+1）。
/// 同じ値の要求（行なしのOFFを含む）は Activation を書かず、操作行（<c>ManualNotificationPushActivationOperation</c>。Changed=0・ResultEpoch=ExpectedEpoch）だけを冪等のために保存する。
/// 変更は BEGIN IMMEDIATE の1トランザクション：権限の再確認 → 操作行による冪等照合 → Epochの照合 → Activation → 操作行 → 監査（変更があった遷移だけ）→ コミット。途中失敗は全体を巻き戻す。
/// 監査は種別（<c>ManualPushActivationEnabled</c>／<c>ManualPushActivationDisabled</c>）と EntityId=<c>site</c> だけ。
/// </summary>
public sealed class ManualPushActivationService(ApplicationDbContext db, TimeProvider clock)
{
    public const string EnabledAction = "ManualPushActivationEnabled", DisabledAction = "ManualPushActivationDisabled", AuditEntity = "site", KeyPrefix = "mpa:";

    sealed class Abort(ManualPushActivationResult result) : Exception { public ManualPushActivationResult Result { get; } = result; }

    async Task<EventAdminStatus> AdminCoreAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return EventAdminStatus.Unauthorized;
        return user.IsAdmin ? EventAdminStatus.Ok : EventAdminStatus.Forbidden;
    }

    async Task<ManualPushActivationView> ViewAsync(CancellationToken ct)
    {
        var row = await db.Set<ManualNotificationPushActivation>().AsNoTracking().Where(a => a.Id == 1).Select(a => new { a.Enabled, a.Epoch }).SingleOrDefaultAsync(ct);
        return row is null ? new(false, 0) : new(row.Enabled, row.Epoch);
    }

    async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> body, T failed, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var result = await body(ct);
            await snapshot.CommitAsync(ct);
            return result;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>入力検査の前に呼ぶ権限確認。変更ではトランザクション内で再度確認する。</summary>
    public Task<EventAdminStatus> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct) => ReadAsync(c => AdminCoreAsync(s, c), EventAdminStatus.Failed, ct);

    /// <summary>全体管理者だけの読取。権限と値を同じスナップショットで読む。</summary>
    public Task<ManualPushActivationResult> ReadViewAsync(AccountPasskeySession s, CancellationToken ct) => ReadAsync(async c =>
    {
        var auth = await AdminCoreAsync(s, c);
        return auth != EventAdminStatus.Ok ? new ManualPushActivationResult(auth) : new(EventAdminStatus.Ok, await ViewAsync(c));
    }, new ManualPushActivationResult(EventAdminStatus.Failed), ct);

    public async Task<ManualPushActivationResult> SetAsync(AccountPasskeySession s, ManualPushActivationInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、Epochの照合と更新の間に他の変更が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await SetCoreAsync(s, input, ct);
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

    async Task<ManualPushActivationResult> SetCoreAsync(AccountPasskeySession s, ManualPushActivationInput input, CancellationToken ct)
    {
        var auth = await AdminCoreAsync(s, ct);
        if (auth != EventAdminStatus.Ok) throw new Abort(new(auth));

        // 冪等再送：同じ操作番号の記録があれば、同じ操作者・同じ内容のときだけ保存済みの結果を返す。それ以外は409 operationId。
        var previous = await db.Set<ManualNotificationPushActivationOperation>().AsNoTracking().Where(o => o.Id == input.OperationId).SingleOrDefaultAsync(ct);
        if (previous is not null)
        {
            if (previous.ActorId == s.UserId && previous.Enabled == input.Enabled && previous.ExpectedEpoch == input.ExpectedEpoch)
                return new(EventAdminStatus.Ok, new(previous.Enabled, previous.ResultEpoch));
            throw new Abort(new(EventAdminStatus.Conflict, Code: "operationId"));
        }

        var current = await db.Set<ManualNotificationPushActivation>().AsNoTracking().Where(a => a.Id == 1).Select(a => new { a.Enabled, a.Epoch }).SingleOrDefaultAsync(ct);
        var currentEpoch = current?.Epoch ?? 0;
        if (currentEpoch != input.ExpectedEpoch) throw new Abort(new(EventAdminStatus.Conflict, Code: "version")); // 現在値は返さない（再読込を促す）
        var currentEnabled = current?.Enabled ?? false;

        var changed = currentEnabled != input.Enabled;
        var resultEpoch = currentEpoch;
        var expectedWrites = 1; // 操作行
        if (changed)
        {
            resultEpoch = currentEpoch + 1;
            if (current is null)
            {
                db.Set<ManualNotificationPushActivation>().Add(new ManualNotificationPushActivation { Id = 1, Enabled = input.Enabled, Epoch = resultEpoch });
                expectedWrites++;
            }
            else
            {
                var enabled = input.Enabled; var expected = currentEpoch; var next = resultEpoch;
                var rows = await db.Set<ManualNotificationPushActivation>().Where(a => a.Id == 1 && a.Epoch == expected)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.Enabled, enabled).SetProperty(a => a.Epoch, next), ct);
                if (rows != 1) throw new Abort(new(EventAdminStatus.Conflict, Code: "version"));
            }
        }

        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        db.Set<ManualNotificationPushActivationOperation>().Add(new ManualNotificationPushActivationOperation
        {
            Id = input.OperationId, ActorId = s.UserId, Enabled = input.Enabled, ExpectedEpoch = input.ExpectedEpoch, ResultEpoch = resultEpoch, Changed = changed, At = now
        });
        if (changed)
        {
            // 監査は操作の事実だけ（kind と site のみ）。
            db.Audits.Add(new Audit { Id = KeyPrefix + input.OperationId, ActorId = s.UserId, Action = input.Enabled ? EnabledAction : DisabledAction, EntityId = AuditEntity, At = now });
            expectedWrites++;
        }
        if (await db.SaveChangesAsync(ct) != expectedWrites) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventAdminStatus.Ok, new(input.Enabled, resultEpoch));
    }
}
