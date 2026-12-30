using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>検証済みのサイト設定保存の入力。名前・説明は前後の空白を除いた値。</summary>
public sealed record SiteSettingsInput(string OperationId, long ExpectedVersion, string Name, string Description, int? DeliveryRetentionDays = null, int? DailyDigestHourJst = null, int? DailyDigestMinuteJst = null);
public sealed record SiteSettingsView(string Name, string Description, long Version, int DeliveryRetentionDays = SiteSettingsEditService.DefaultRetentionDays, int DailyDigestHourJst = SiteSettingsEditService.DefaultDigestHour, int DailyDigestMinuteJst = 0);
public sealed record SiteSettingsResult(EventAdminStatus Status, SiteSettingsView? View = null, string? Code = null, long CurrentVersion = 0);

public sealed class SiteSettingsInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// サイト設定（サイト名・説明）の入力検査（WP22 PR③）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 名前は前後の空白を除いて1〜60字、説明は同0〜80字（暫定値。文字数はUnicodeの1文字を1とする）。制御文字・書式文字・孤立サロゲートは不可。
/// </summary>
public static class SiteSettingsEditRules
{
    public const int NameMax = 60, DescriptionMax = 80;
    static readonly string[] Fields = ["operationId", "expectedVersion", "name", "description"];
    const string RetentionField = "deliveryRetentionDays", DigestHourField = "dailyDigestHourJst", DigestMinuteField = "dailyDigestMinuteJst";

    internal static bool Clean(string s)
    {
        for (var i = 0; i < s.Length;)
        {
            if (Rune.DecodeFromUtf16(s.AsSpan(i), out var rune, out var consumed) != System.Buffers.OperationStatus.Done) return false;
            if (Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format or
                System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator or
                System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned) return false;
            i += consumed;
        }
        return true;
    }

    internal static int Length(string s) => s.EnumerateRunes().Count();

    public static SiteSettingsInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new SiteSettingsInputException("body");
        var properties = root.EnumerateObject().ToArray();
        // 送信記録の保持日数は任意項目（無い旧本文は現在値を保つ）。
        var hasRetention = properties.Any(p => p.Name == RetentionField);
        // 日次ダイジェストの送信時刻（JSTの0〜23時）も任意項目（無い本文は現在値を保つ）。
        var hasDigestHour = properties.Any(p => p.Name == DigestHourField);
        // 分（0〜59）も任意項目。分だけを送ることはできない（時とセット）。
        var hasDigestMinute = properties.Any(p => p.Name == DigestMinuteField);
        if (hasDigestMinute && !hasDigestHour) throw new SiteSettingsInputException("body");
        var expectedCount = Fields.Length + (hasRetention ? 1 : 0) + (hasDigestHour ? 1 : 0) + (hasDigestMinute ? 1 : 0);
        if (properties.Length != expectedCount || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != expectedCount ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new SiteSettingsInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;

        var op = P("operationId");
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new SiteSettingsInputException("operationId");
        var version = P("expectedVersion");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) throw new SiteSettingsInputException("expectedVersion");
        var name = P("name");
        if (name.ValueKind != JsonValueKind.String) throw new SiteSettingsInputException("name");
        var description = P("description");
        if (description.ValueKind != JsonValueKind.String) throw new SiteSettingsInputException("description");
        string nameText, descriptionText;
        try { nameText = name.GetString()!; descriptionText = description.GetString()!; }
        catch (InvalidOperationException) { throw new SiteSettingsInputException("body"); } // 変換できない文字列（孤立サロゲート等）
        if (!Clean(nameText)) throw new SiteSettingsInputException("name");
        if (!Clean(descriptionText)) throw new SiteSettingsInputException("description");
        nameText = nameText.Trim(); descriptionText = descriptionText.Trim();
        if (nameText.Length == 0 || Length(nameText) > NameMax) throw new SiteSettingsInputException("name");
        if (Length(descriptionText) > DescriptionMax) throw new SiteSettingsInputException("description");
        int? retention = null;
        if (hasRetention)
        {
            // 整数の -1〜int.MaxValue（-1＝無制限、0＝残さない）。小数・指数表記・文字列・nullは不可。
            var days = P(RetentionField);
            if (days.ValueKind != JsonValueKind.Number || !days.TryGetInt32(out var d) || d < -1) throw new SiteSettingsInputException(RetentionField);
            retention = d;
        }
        int? digestHour = null;
        if (hasDigestHour)
        {
            // 整数の 0〜23。小数・指数表記・文字列・nullは不可。
            var hour = P(DigestHourField);
            if (hour.ValueKind != JsonValueKind.Number || !hour.TryGetInt32(out var h) || h is < 0 or > 23) throw new SiteSettingsInputException(DigestHourField);
            digestHour = h;
        }
        int? digestMinute = null;
        if (hasDigestMinute)
        {
            var minute = P(DigestMinuteField);
            if (minute.ValueKind != JsonValueKind.Number || !minute.TryGetInt32(out var m) || m is < 0 or > 59) throw new SiteSettingsInputException(DigestMinuteField);
            digestMinute = m;
        }
        return new SiteSettingsInput(opGuid.ToString("D"), expected, nameText, descriptionText, retention, digestHour, digestMinute);
    }
}

/// <summary>
/// 全体管理者によるサイト設定（<c>ServiceSettings</c> の唯一の行）の読取と保存（WP22 PR③。UIは未接続）。<c>ServiceSettings</c> を書く経路はこのサービスだけで、<c>SiteStates</c> には書かない。
/// 権限は毎回DBで確認する。保存は BEGIN IMMEDIATE の1トランザクション：操作者の全体管理者を再確認 → 冪等照合 → 版の照合 →
/// 行なしは版1でINSERT（<c>expectedVersion = 0</c> のときだけ）、あれば <c>UPDATE ... WHERE RowVersion = 期待値</c> の行数確認で版+1 → Audits → コミット。途中失敗は全体を巻き戻す。
/// 冪等性（migrationなし）：<c>Audits.Id = "sst:" + H(actor|operationId) + ":" + H(要求の正規形)</c>。同じ操作番号・同じ内容の再送は現在の状態を200で返し、内容違いは409 operationId。
/// 監査は操作の事実（<c>SiteSettingsUpdated</c>・EntityId=<c>site</c>）だけで、名前・説明は書かない。
/// 行がないときの名前は、既存の読取と同じ <c>SiteStates</c> → "SESSION ROOM" の順で解決する（説明は空、版0）。
/// </summary>
public sealed class SiteSettingsEditService(ApplicationDbContext db, TimeProvider clock)
{
    public const string AuditAction = "SiteSettingsUpdated", RetentionAuditAction = "DeliveryRetentionChanged", DigestHourAuditAction = "DailyDigestHourChanged", AuditEntity = "site", DefaultName = "SESSION ROOM";
    public const int DefaultRetentionDays = 90, DefaultDigestHour = 8;
    const string KeyPrefix = "sst:", RetentionKeyPrefix = "ssr:", DigestHourKeyPrefix = "ssh:";

    sealed class Abort(SiteSettingsResult result) : Exception { public SiteSettingsResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    // 保持日数の項目が無い旧本文は従来の正規形のまま（既存の記録と再送が一致する）。ある本文は値を含める。
    static string Canonical(SiteSettingsInput i) => i.DailyDigestMinuteJst is { } m
        ? JsonSerializer.Serialize(new object?[] { i.ExpectedVersion, i.Name, i.Description, i.DeliveryRetentionDays, i.DailyDigestHourJst, m })
        : i.DailyDigestHourJst is { } h
        ? JsonSerializer.Serialize(new object?[] { i.ExpectedVersion, i.Name, i.Description, i.DeliveryRetentionDays, h })
        : i.DeliveryRetentionDays is { } d
            ? JsonSerializer.Serialize(new object[] { i.ExpectedVersion, i.Name, i.Description, d })
            : JsonSerializer.Serialize(new object[] { i.ExpectedVersion, i.Name, i.Description });

    // 通常セッションの再確認（Enabled・メール確認・SecurityStamp・失効）。全体管理者かどうかは Admin に返す。
    async Task<(EventAdminStatus Status, bool Admin)> SessionCoreAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (EventAdminStatus.Unauthorized, false);
        return (EventAdminStatus.Ok, user.IsAdmin);
    }

    async Task<EventAdminStatus> AdminCoreAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var (status, admin) = await SessionCoreAsync(s, ct);
        return status != EventAdminStatus.Ok ? status : admin ? EventAdminStatus.Ok : EventAdminStatus.Forbidden;
    }

    async Task<SiteSettingsView> ViewAsync(CancellationToken ct)
    {
        var row = await db.ServiceSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => new { x.Name, x.Description, x.RowVersion, x.DeliveryRetentionDays, x.DailyDigestHourJst, x.DailyDigestMinuteJst }).SingleOrDefaultAsync(ct);
        if (row is not null) return new(row.Name, row.Description, row.RowVersion, row.DeliveryRetentionDays, row.DailyDigestHourJst, row.DailyDigestMinuteJst);
        var legacy = await db.SiteStates.AsNoTracking().Where(x => x.Id == 1).Select(x => x.Name).SingleOrDefaultAsync(ct);
        return new(legacy ?? DefaultName, "", 0, DefaultRetentionDays, DefaultDigestHour);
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

    /// <summary>編集用の読取（全体管理者だけ）。権限と値を同じスナップショットで読む。</summary>
    public Task<SiteSettingsResult> EditorAsync(AccountPasskeySession s, CancellationToken ct) => ReadAsync(async c =>
    {
        var auth = await AdminCoreAsync(s, c);
        return auth != EventAdminStatus.Ok ? new SiteSettingsResult(auth) : new(EventAdminStatus.Ok, await ViewAsync(c));
    }, new SiteSettingsResult(EventAdminStatus.Failed), ct);

    /// <summary>通常の認証済みセッションなら誰でも読める公開用の読取（名前・説明のみ。版は応答へ出さない）。</summary>
    public Task<SiteSettingsResult> PublicAsync(AccountPasskeySession s, CancellationToken ct) => ReadAsync(async c =>
    {
        var (status, _) = await SessionCoreAsync(s, c);
        return status != EventAdminStatus.Ok ? new SiteSettingsResult(status) : new(EventAdminStatus.Ok, await ViewAsync(c));
    }, new SiteSettingsResult(EventAdminStatus.Failed), ct);

    public async Task<SiteSettingsResult> SaveAsync(AccountPasskeySession s, SiteSettingsInput input, CancellationToken ct)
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

    async Task<SiteSettingsResult> SaveCoreAsync(AccountPasskeySession s, SiteSettingsInput input, CancellationToken ct)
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

        var row = await db.ServiceSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => new { x.RowVersion, x.DeliveryRetentionDays, x.DailyDigestHourJst, x.DailyDigestMinuteJst, x.Name, x.Description }).SingleOrDefaultAsync(ct);
        long? current = row?.RowVersion;
        var currentVersion = current ?? 0;
        var currentDays = row?.DeliveryRetentionDays ?? DefaultRetentionDays;
        var days = input.DeliveryRetentionDays ?? currentDays; // 項目が無い旧本文は現在値を保つ
        var retentionChanged = days != currentDays;
        var currentHour = row?.DailyDigestHourJst ?? DefaultDigestHour;
        var hour = input.DailyDigestHourJst ?? currentHour; // 項目が無い本文は現在値を保つ
        var currentMinute = row?.DailyDigestMinuteJst ?? 0;
        var minute = input.DailyDigestMinuteJst ?? currentMinute; // 項目が無い本文は現在値を保つ
        var hourChanged = hour != currentHour || minute != currentMinute;
        if (currentVersion != input.ExpectedVersion) throw new Abort(new(EventAdminStatus.Conflict, Code: "siteVersion", CurrentVersion: currentVersion));

        var expected = input.ExpectedVersion; var name = input.Name; var description = input.Description;
        var expectedWrites = 1 + (retentionChanged ? 1 : 0) + (hourChanged ? 1 : 0);
        if (current is null)
        {
            db.ServiceSettings.Add(new ServiceSettings { Id = 1, Name = name, Description = description, RowVersion = 1, DeliveryRetentionDays = days, DailyDigestHourJst = hour, DailyDigestMinuteJst = minute });
            expectedWrites++;
        }
        else
        {
            var next = expected + 1;
            var changed = await db.ServiceSettings.Where(x => x.Id == 1 && x.RowVersion == expected)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Name, name).SetProperty(x => x.Description, description).SetProperty(x => x.DeliveryRetentionDays, days).SetProperty(x => x.DailyDigestHourJst, hour).SetProperty(x => x.DailyDigestMinuteJst, minute).SetProperty(x => x.RowVersion, next), ct);
            if (changed != 1)
                throw new Abort(new(EventAdminStatus.Conflict, Code: "siteVersion", CurrentVersion: await db.ServiceSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => x.RowVersion).SingleOrDefaultAsync(ct)));
        }

        // ---- 監査：Detail は操作の事実だけ（名前・説明・理由は書かない）。操作前後の状態データ（操作履歴の詳細）には、管理者が設定するサイト名・説明と2つの設定値を書く。同じコミット。
        var before = row is null ? null : AuditState.Build(("サイト名", row.Name), ("サイトの説明", row.Description), ("配信記録の保持日数", row.DeliveryRetentionDays), ("日次ダイジェストの送信時刻（JST）", $"{row.DailyDigestHourJst:00}:{row.DailyDigestMinuteJst:00}"));
        var after = AuditState.Build(("サイト名", name), ("サイトの説明", description), ("配信記録の保持日数", days), ("日次ダイジェストの送信時刻（JST）", $"{hour:00}:{minute:00}"));
        db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = AuditAction, EntityId = AuditEntity, At = clock.GetUtcNow().ToUnixTimeSeconds(), BeforeState = before, AfterState = after });
        // 保持日数が変わったときだけ、同じコミットで別の監査を足す（値そのものは書かない）。Idは冪等照合の範囲（sst:）の外。
        if (retentionChanged)
            db.Audits.Add(new Audit { Id = RetentionKeyPrefix + key[KeyPrefix.Length..], ActorId = s.UserId, Action = RetentionAuditAction, EntityId = AuditEntity, At = clock.GetUtcNow().ToUnixTimeSeconds() });
        // 日次ダイジェストの送信時刻が変わったときだけ、同じコミットで別の監査を足す（値そのものは書かない）。
        if (hourChanged)
            db.Audits.Add(new Audit { Id = DigestHourKeyPrefix + key[KeyPrefix.Length..], ActorId = s.UserId, Action = DigestHourAuditAction, EntityId = AuditEntity, At = clock.GetUtcNow().ToUnixTimeSeconds() });
        if (await db.SaveChangesAsync(ct) != expectedWrites) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventAdminStatus.Ok, await ViewAsync(ct));
    }
}
