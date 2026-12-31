using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>検証済みの通知オプトアウト保存の入力。</summary>
public sealed record NotificationPreferenceInput(long ExpectedVersion, bool ManualPushOptedOut, bool DailyDigestOptedOut, bool? ManualMailOptedIn = null);
/// <summary>保存後の本人の設定。<c>ManualMailOptedIn</c> は任意通知メールの受け取り（T58 Q41=A。既定 false）。<c>DailyDigestOptedOut</c> は日次ダイジェストの受信対象（全体管理者・担当管理者）だけ。対象外は null（値は保持するが表示しない）。</summary>
public sealed record NotificationPreferenceView(bool ManualPushOptedOut, bool? DailyDigestOptedOut, long Version, bool ManualMailOptedIn);
public sealed record NotificationPreferenceResult(EventAdminStatus Status, NotificationPreferenceView? View = null, string? Code = null);

public sealed class NotificationPreferenceInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>入力検査。項目は expectedVersion・manualPushOptedOut・dailyDigestOptedOut の3つが必須、manualMail（bool。T58 Q41=A）が任意の4つ目（省略＝受け取り設定は変えない＝旧形式の互換。null・型違いは400）。余分・重複・欠落・型違いは固定語で拒否し、入力値は応答へ含めない。</summary>
public static class NotificationPreferenceRules
{
    static readonly string[] Fields = ["expectedVersion", "manualPushOptedOut", "dailyDigestOptedOut"];
    const string MailField = "manualMail";

    public static NotificationPreferenceInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new NotificationPreferenceInputException("body");
        var properties = root.EnumerateObject().ToArray();
        var hasMail = properties.Any(p => p.Name == MailField);
        var expectedCount = Fields.Length + (hasMail ? 1 : 0);
        if (properties.Length != expectedCount || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != expectedCount ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new NotificationPreferenceInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var version = P("expectedVersion");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) throw new NotificationPreferenceInputException("expectedVersion");
        var push = P("manualPushOptedOut");
        if (push.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new NotificationPreferenceInputException("manualPushOptedOut");
        var digest = P("dailyDigestOptedOut");
        if (digest.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new NotificationPreferenceInputException("dailyDigestOptedOut");
        bool? mail = null;
        if (hasMail)
        {
            var m = P(MailField);
            if (m.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new NotificationPreferenceInputException(MailField);
            mail = m.ValueKind == JsonValueKind.True;
        }
        return new NotificationPreferenceInput(expected, push.ValueKind == JsonValueKind.True, digest.ValueKind == JsonValueKind.True, mail);
    }
}

/// <summary>
/// 本人の通知オプトアウト（<c>UserNotificationPreferences</c>。任意通知のPush・日次ダイジェスト）の保存。通常セッションの本人だけ（毎回DBで確認）。行が無い＝両方受け取る（Version 0）。
/// 変更は BEGIN IMMEDIATE の1トランザクション：通常セッションの再確認 → 版の照合（期待版≠現在版なら409 version）→ 行なしは INSERT（期待版0→Version 1）／行ありは
/// <c>UPDATE ... WHERE UserId = 本人 AND Version = 期待版</c> の行数確認（Version+1）→ 監査（種別 <c>NotificationPreferencesChanged</c> と EntityId=<c>self</c> だけ）→ コミット。途中失敗は全体を巻き戻す。
/// 3つの項目（Push・日次ダイジェスト・メール）は同じ Version で管理する。日次ダイジェストは受信対象（全体管理者・担当管理者）だけが変更でき、対象外の利用者が送った値は無視して保存済みの値を保つ（対象外へ項目を見せない）。
/// </summary>
public sealed class NotificationPreferenceService(ApplicationDbContext db, TimeProvider clock)
{
    public const string ChangedAction = "NotificationPreferencesChanged", AuditEntity = "self", KeyPrefix = "unp:";

    sealed class Abort(NotificationPreferenceResult result) : Exception { public NotificationPreferenceResult Result { get; } = result; }

    /// <summary>日次ダイジェストの受信対象か（全体管理者、または担当管理者。送信直前の再確認・読取と同じ規則）。</summary>
    /// <summary>種類ごとの設定（日次ダイジェスト）から、従来の「受け取らない」だけを書き写す（行がなければ作る。版は進めない）。呼び出し側のトランザクションの中で使う。</summary>
    internal static async Task<bool> SetDigestOptOutAsync(ApplicationDbContext db, string userId, bool optOut, long now, CancellationToken ct)
    {
        if (!await db.Set<UserNotificationPreference>().AsNoTracking().AnyAsync(p => p.UserId == userId, ct))
        {
            db.Set<UserNotificationPreference>().Add(new UserNotificationPreference { UserId = userId, ManualPushOptedOut = false, DailyDigestOptedOut = optOut, Version = 1, ChangedAt = now });
            var saved = await db.SaveChangesAsync(ct) == 1; db.ChangeTracker.Clear(); return saved;
        }
        await db.Set<UserNotificationPreference>().Where(p => p.UserId == userId).ExecuteUpdateAsync(u => u.SetProperty(p => p.DailyDigestOptedOut, optOut).SetProperty(p => p.ChangedAt, now), ct);
        return true;
    }

    public static async Task<bool> DigestEligibleAsync(ApplicationDbContext db, string userId, bool isAdmin, CancellationToken ct) =>
        isAdmin || await db.Set<EventAdmin>().AsNoTracking().AnyAsync(a => a.UserId == userId, ct);

    public async Task<NotificationPreferenceResult> SaveAsync(AccountPasskeySession s, NotificationPreferenceInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、版の照合と更新の間に他の変更が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await CoreAsync(s, input, ct);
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

    async Task<NotificationPreferenceResult> CoreAsync(AccountPasskeySession s, NotificationPreferenceInput input, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) throw new Abort(new(EventAdminStatus.Unauthorized));
        var eligible = await DigestEligibleAsync(db, s.UserId, user.IsAdmin, ct);

        var current = await db.Set<UserNotificationPreference>().AsNoTracking().Where(p => p.UserId == s.UserId).Select(p => new { p.DailyDigestOptedOut, p.ManualMailOptedIn, p.Version }).SingleOrDefaultAsync(ct);
        var currentVersion = current?.Version ?? 0;
        if (currentVersion != input.ExpectedVersion) throw new Abort(new(EventAdminStatus.Conflict, Code: "version")); // 現在値は返さない（再読込を促す）
        var digest = eligible ? input.DailyDigestOptedOut : current?.DailyDigestOptedOut ?? false;
        var mail = input.ManualMailOptedIn ?? current?.ManualMailOptedIn ?? false; // 省略は据え置き（行なしは false）
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var next = currentVersion + 1;
        if (current is null)
            db.Set<UserNotificationPreference>().Add(new UserNotificationPreference { UserId = s.UserId, ManualPushOptedOut = input.ManualPushOptedOut, DailyDigestOptedOut = digest, ManualMailOptedIn = mail, Version = next, ChangedAt = now });
        else
        {
            var push = input.ManualPushOptedOut; var expected = currentVersion; var userId = s.UserId;
            var rows = await db.Set<UserNotificationPreference>().Where(p => p.UserId == userId && p.Version == expected)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.ManualPushOptedOut, push).SetProperty(p => p.DailyDigestOptedOut, digest).SetProperty(p => p.ManualMailOptedIn, mail).SetProperty(p => p.Version, next).SetProperty(p => p.ChangedAt, now), ct);
            if (rows != 1) throw new Abort(new(EventAdminStatus.Conflict, Code: "version"));
        }
        // 監査は操作の事実だけ（種別と self のみ。設定値・個人情報は含めない）。
        db.Audits.Add(new Audit { Id = KeyPrefix + Guid.NewGuid().ToString("N"), ActorId = s.UserId, Action = ChangedAction, EntityId = AuditEntity, At = now });
        var expectedWrites = current is null ? 2 : 1;
        if (await db.SaveChangesAsync(ct) != expectedWrites) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventAdminStatus.Ok, new(input.ManualPushOptedOut, eligible ? digest : null, next, mail));
    }
}
