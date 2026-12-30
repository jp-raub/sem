using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>検証済みのバックアップ時刻設定の保存入力。</summary>
public sealed record BackupScheduleInput(string OperationId, long ExpectedVersion, int TimeOfDayMinutesJst);
/// <summary>版0＝行なし（既定の03:30 JST）。<c>UpdatedAt</c> は行があるときだけ（UNIX秒）。</summary>
public sealed record BackupScheduleView(int TimeOfDayMinutesJst, long Version, long? UpdatedAt);
public sealed record BackupScheduleResult(EventAdminStatus Status, BackupScheduleView? View = null, string? Code = null);

public sealed class BackupScheduleInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// 入力検査（日次バックアップ設計書4.2）。項目は operationId・expectedVersion・timeOfDayMinutesJst のちょうど3つ。
/// 時刻は JST の0時からの分（0〜1439の整数）。範囲外・小数・指数表記・文字列・欠落・余分・重複は固定語で拒否し、入力値は応答へ含めない。
/// </summary>
public static class BackupScheduleRules
{
    public const int DefaultMinutes = 3 * 60 + 30, MaxMinutes = 24 * 60 - 1;
    static readonly string[] Fields = ["operationId", "expectedVersion", "timeOfDayMinutesJst"];

    /// <summary>「03:30」形式（JST）。監査の変更内容と画面の表示で使う。</summary>
    public static string Format(int minutes) => (minutes / 60).ToString("00") + ":" + (minutes % 60).ToString("00");

    public static BackupScheduleInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new BackupScheduleInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new BackupScheduleInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var op = P("operationId");
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } text || !Guid.TryParseExact(text, "D", out var guid) || guid == Guid.Empty)
            throw new BackupScheduleInputException("operationId");
        var version = P("expectedVersion");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) throw new BackupScheduleInputException("expectedVersion");
        var time = P("timeOfDayMinutesJst");
        if (time.ValueKind != JsonValueKind.Number || !time.TryGetInt32(out var minutes) || minutes is < 0 or > MaxMinutes) throw new BackupScheduleInputException("timeOfDayMinutesJst");
        return new BackupScheduleInput(guid.ToString("D"), expected, minutes);
    }
}

/// <summary>
/// 全体管理者による日次バックアップの実行時刻（<c>BackupSchedules</c> の唯一の行 Id=1）の読取と保存（PR3。UIは未接続）。<c>BackupSchedules</c> を書く経路はこのサービスだけ。
/// 行が無い状態は既定の 03:30 JST・版0（読めないときの既定も呼び出し側＝将来の自動実行が同じ値を使う）。権限は毎回DBで確認する。
/// 保存は BEGIN IMMEDIATE の1トランザクション：全体管理者の再確認 → 冪等照合 → 版の照合 →
/// 行なしは版1でINSERT（<c>expectedVersion = 0</c> のときだけ）、あれば <c>UPDATE ... WHERE Version = 期待値</c> の行数確認で版+1 → Audits → コミット。途中失敗は全体を巻き戻す。
/// 冪等性：<c>Audits.Id = "bks:" + H(actor|operationId) + ":" + H(要求の正規形)</c>（サイト設定と同じ型）。同じ操作者・同じ操作番号・同じ内容の再送は現在の状態を200で返し、内容違いは409 operationId。
/// 監査は <c>BackupScheduleChanged</c>（EntityId=<c>backup</c>）。変更内容は「03:30→04:15（JST）」の時刻の前後だけ（時刻は秘密・個人情報ではない）。操作番号・利用者は書かない。
/// </summary>
public sealed class BackupScheduleService(ApplicationDbContext db, TimeProvider clock)
{
    public const string AuditAction = "BackupScheduleChanged", AuditEntity = "backup", KeyPrefix = "bks:";

    sealed class Abort(BackupScheduleResult result) : Exception { public BackupScheduleResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static string Canonical(BackupScheduleInput i) => JsonSerializer.Serialize(new object[] { i.ExpectedVersion, i.TimeOfDayMinutesJst });

    async Task<EventAdminStatus> AdminCoreAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return EventAdminStatus.Unauthorized;
        return user.IsAdmin ? EventAdminStatus.Ok : EventAdminStatus.Forbidden;
    }

    async Task<BackupScheduleView> ViewAsync(CancellationToken ct)
    {
        var row = await db.BackupSchedules.AsNoTracking().Where(x => x.Id == 1).Select(x => new { x.TimeOfDayMinutesJst, x.Version, x.UpdatedAt }).SingleOrDefaultAsync(ct);
        return row is null ? new(BackupScheduleRules.DefaultMinutes, 0, null) : new(row.TimeOfDayMinutesJst, row.Version, row.UpdatedAt);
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

    /// <summary>入力検査の前に呼ぶ権限確認（401／403の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public Task<EventAdminStatus> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct) => ReadAsync(c => AdminCoreAsync(s, c), EventAdminStatus.Failed, ct);

    /// <summary>全体管理者だけの読取。権限と値を同じスナップショットで読む。</summary>
    public Task<BackupScheduleResult> ReadViewAsync(AccountPasskeySession s, CancellationToken ct) => ReadAsync(async c =>
    {
        var auth = await AdminCoreAsync(s, c);
        return auth != EventAdminStatus.Ok ? new BackupScheduleResult(auth) : new(EventAdminStatus.Ok, await ViewAsync(c));
    }, new BackupScheduleResult(EventAdminStatus.Failed), ct);

    public async Task<BackupScheduleResult> SaveAsync(AccountPasskeySession s, BackupScheduleInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、版の照合と更新の間に他の保存が割り込まない。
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

    async Task<BackupScheduleResult> SaveCoreAsync(AccountPasskeySession s, BackupScheduleInput input, CancellationToken ct)
    {
        var auth = await AdminCoreAsync(s, ct);
        if (auth != EventAdminStatus.Ok) throw new Abort(new(auth));

        // 冪等再送：同じ（操作者, operationId）の記録があれば、要求の正規形が一致するときだけ現在の状態を返す。
        var prefix = KeyPrefix + H(s.UserId + "|" + input.OperationId) + ":";
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).ToListAsync(ct);
        previous = previous.Where(a => a.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            if (previous.Contains(key)) return new(EventAdminStatus.Ok, await ViewAsync(ct));
            throw new Abort(new(EventAdminStatus.Conflict, Code: "operationId"));
        }

        var row = await db.BackupSchedules.AsNoTracking().Where(x => x.Id == 1).Select(x => new { x.TimeOfDayMinutesJst, x.Version }).SingleOrDefaultAsync(ct);
        var currentVersion = row?.Version ?? 0;
        var currentMinutes = row?.TimeOfDayMinutesJst ?? BackupScheduleRules.DefaultMinutes;
        if (currentVersion != input.ExpectedVersion) throw new Abort(new(EventAdminStatus.Conflict, Code: "version")); // 現在値は返さない（再読込を促す）

        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var minutes = input.TimeOfDayMinutesJst; var expected = input.ExpectedVersion; var next = expected + 1; var actor = s.UserId;
        if (row is null)
            db.BackupSchedules.Add(new BackupSchedule { Id = 1, TimeOfDayMinutesJst = minutes, Version = 1, UpdatedAt = now, UpdatedBy = actor });
        else
        {
            var changed = await db.BackupSchedules.Where(x => x.Id == 1 && x.Version == expected)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.TimeOfDayMinutesJst, minutes).SetProperty(x => x.Version, next).SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.UpdatedBy, actor), ct);
            if (changed != 1) throw new Abort(new(EventAdminStatus.Conflict, Code: "version"));
        }

        // ---- 監査：時刻の前後だけ（同じコミット）。
        var stateBefore = AuditState.Build(("自動バックアップの時刻（JST）", BackupScheduleRules.Format(currentMinutes)));
        var stateAfter = AuditState.Build(("自動バックアップの時刻（JST）", BackupScheduleRules.Format(minutes)));
        db.Audits.Add(new Audit
        {
            Id = key, ActorId = actor, Action = AuditAction, EntityId = AuditEntity, At = now, BeforeState = stateBefore, AfterState = stateAfter,
            Detail = BackupScheduleRules.Format(currentMinutes) + "→" + BackupScheduleRules.Format(minutes) + "（JST）"
        });
        if (await db.SaveChangesAsync(ct) != (row is null ? 2 : 1)) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventAdminStatus.Ok, await ViewAsync(ct));
    }
}
