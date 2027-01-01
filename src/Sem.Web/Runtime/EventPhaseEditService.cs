using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum EventPhaseStatus { Ok, Unauthorized, NotFound, Unprocessable, Conflict, Invalid, Failed }

/// <summary>カスタムフェーズ1件の検証済み入力。既存は <c>Id</c>、新規は <c>Key</c>（どちらか一方）。日時は検証済みの時刻（null＝未設定）。</summary>
public sealed record PhaseCustomInput(string? Id, string? Key, string Name, int MaxPicks, DateTimeOffset? ActivateAt, DateTimeOffset? DeactivateAt);

/// <summary>検証済みのフェーズ保存入力。<c>Mode</c> は auto／manual。manual のときだけ <c>ActivePhaseId</c>／<c>ActivePhaseKey</c> のどちらか一方を持つ。</summary>
public sealed record EventPhaseSaveInput(string OperationId, string ExpectedVersion, string Mode, string? ActivePhaseId, string? ActivePhaseKey,
    PhaseCustomInput[] Custom, string[] Deleted, bool Unpublish = false, bool? ViewAfterRecruitment = null);

public sealed record PhaseItem(string Id, string Kind, string Name, int MaxPicks, string? ActivateAt, string? DeactivateAt, int SortOrder);
public sealed record EventPhaseState(PhaseItem[] Phases, string Mode, string? ActiveId, string? EffectiveId, string PhaseVersion, bool ViewAfterRecruitment = false);
public sealed record EventPhaseResult(EventPhaseStatus Status, EventPhaseState? State = null, string? CurrentVersion = null, string? Code = null);

public sealed class EventPhaseInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// フェーズ保存の入力検査（WP10 PR①）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 名前100字・MaxPicks（-1または0〜999）・カスタム50件は暫定値。日時は明示offset付きで、有効化日時＜無効化日時。
/// </summary>
public static class EventPhaseEditRules
{
    public const int NameMax = 100, CustomMax = 50, MaxPicksMax = 999, DeletedMax = 200, IdMax = 128;
    static readonly string[] Fields = ["operationId", "expectedVersion", "mode", "activePhaseId", "activePhaseKey", "custom", "deleted"];
    static readonly string[] CustomFields = ["name", "maxPicks", "activateAt", "deactivateAt"];
    static readonly DateTimeOffset Earliest = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), Latest = new(2101, 1, 1, 0, 0, 0, TimeSpan.Zero);
    static readonly Regex Hex64 = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex KeyPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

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

    /// <summary>ミリ秒未満を切り捨てた時刻（保存は固定幅のミリ秒UTC。期間の前後はこの値で判定する）。</summary>
    public static DateTimeOffset Truncate(DateTimeOffset t) => new(t.UtcTicks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond, TimeSpan.Zero);

    static string Id(JsonElement e, string code)
    {
        if (e.ValueKind != JsonValueKind.String || e.GetString() is not { Length: >= 1 and <= IdMax } s || !Clean(s)) throw new EventPhaseInputException(code);
        return s;
    }

    static DateTimeOffset? Instant(JsonElement e, string code)
    {
        if (e.ValueKind == JsonValueKind.Null) return null;
        if (e.ValueKind != JsonValueKind.String) throw new EventPhaseInputException(code);
        // 明示offset付きだけを受ける（EventListReader.Instant と同じ形式）。2000〜2100年（UTC）に限る。
        var t = EventListReader.Instant(e.GetString());
        if (t is not { } v || v < Earliest || v >= Latest) throw new EventPhaseInputException(code);
        return v;
    }

    public static EventPhaseSaveInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new EventPhaseInputException("body");
        var properties = root.EnumerateObject().ToArray();
        // 任意の項目 unpublish（公開の取り消し。全体管理者だけが使える）は、あるときだけ真偽値で受ける。
        var hasUnpublish = properties.Any(p => p.Name == "unpublish");
        // 任意の項目 viewAfterRecruitment（募集の期間が終わったあとの表示。true＝閲覧のみへ、false＝直前のフェーズを維持。QTT12）。無ければ変えない。
        var hasView = properties.Any(p => p.Name == "viewAfterRecruitment");
        var count = Fields.Length + (hasUnpublish ? 1 : 0) + (hasView ? 1 : 0);
        if (properties.Length != count || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != count ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new EventPhaseInputException("body");
        var unpublish = false;
        if (hasUnpublish)
        {
            var u = properties.Single(p => p.Name == "unpublish").Value;
            if (u.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new EventPhaseInputException("body");
            unpublish = u.GetBoolean();
        }
        bool? viewAfter = null;
        if (hasView)
        {
            var v = properties.Single(p => p.Name == "viewAfterRecruitment").Value;
            if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new EventPhaseInputException("body");
            viewAfter = v.GetBoolean();
        }
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;

        var op = P("operationId");
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new EventPhaseInputException("operationId");
        var version = P("expectedVersion");
        if (version.ValueKind != JsonValueKind.String || version.GetString() is not { } versionText || !Hex64.IsMatch(versionText)) throw new EventPhaseInputException("expectedVersion");
        var mode = P("mode");
        if (mode.ValueKind != JsonValueKind.String || mode.GetString() is not ("auto" or "manual")) throw new EventPhaseInputException("mode");
        var manual = mode.GetString() == "manual";

        var idElement = P("activePhaseId"); var keyElement = P("activePhaseKey");
        string? activeId = null, activeKey = null;
        if (idElement.ValueKind != JsonValueKind.Null) activeId = Id(idElement, "activePhaseId");
        if (keyElement.ValueKind != JsonValueKind.Null)
        {
            if (keyElement.ValueKind != JsonValueKind.String || keyElement.GetString() is not { } k || !KeyPattern.IsMatch(k)) throw new EventPhaseInputException("activePhaseKey");
            activeKey = k;
        }
        // auto は有効フェーズを指定しない。manual はどちらか一方だけ。
        if (!manual && (activeId is not null || activeKey is not null) || manual && (activeId is null) == (activeKey is null)) throw new EventPhaseInputException("activePhaseId");

        var custom = P("custom");
        if (custom.ValueKind != JsonValueKind.Array || custom.GetArrayLength() > CustomMax) throw new EventPhaseInputException("custom");
        var items = new List<PhaseCustomInput>();
        foreach (var item in custom.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new EventPhaseInputException("custom");
            var fields = item.EnumerateObject().ToArray();
            if (fields.Length != 5 || fields.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != 5 || !CustomFields.All(f => fields.Any(x => x.Name == f)) ||
                fields.Count(f => f.Name is "id" or "key") != 1) throw new EventPhaseInputException("custom");
            JsonElement F(string name) => fields.Single(f => f.Name == name).Value;
            string? id = null, key = null;
            if (fields.Any(f => f.Name == "id")) id = Id(F("id"), "customId");
            else
            {
                var k = F("key");
                if (k.ValueKind != JsonValueKind.String || k.GetString() is not { } keyText || !KeyPattern.IsMatch(keyText)) throw new EventPhaseInputException("customKey");
                key = keyText;
            }
            var nameElement = F("name");
            if (nameElement.ValueKind != JsonValueKind.String) throw new EventPhaseInputException("customName");
            var name = nameElement.GetString()!.Trim();
            if (name.Length is < 1 or > NameMax || !Clean(name)) throw new EventPhaseInputException("customName");
            var picks = F("maxPicks");
            if (picks.ValueKind != JsonValueKind.Number || !picks.TryGetInt32(out var maxPicks) || maxPicks is < -1 or > MaxPicksMax) throw new EventPhaseInputException("customMaxPicks");
            var activate = Instant(F("activateAt"), "customActivateAt");
            var deactivate = Instant(F("deactivateAt"), "customDeactivateAt");
            if (activate is { } a && deactivate is { } d && Truncate(d) <= Truncate(a)) throw new EventPhaseInputException("customPeriod");
            items.Add(new PhaseCustomInput(id, key, name, maxPicks, activate, deactivate));
        }
        if (items.Where(i => i.Id is not null).Select(i => i.Id).Distinct(StringComparer.Ordinal).Count() != items.Count(i => i.Id is not null) ||
            items.Where(i => i.Key is not null).Select(i => i.Key).Distinct(StringComparer.Ordinal).Count() != items.Count(i => i.Key is not null)) throw new EventPhaseInputException("custom");

        var deletedElement = P("deleted");
        if (deletedElement.ValueKind != JsonValueKind.Array || deletedElement.GetArrayLength() > DeletedMax) throw new EventPhaseInputException("deleted");
        var deleted = deletedElement.EnumerateArray().Select(x => Id(x, "deleted")).ToArray();
        if (deleted.Distinct(StringComparer.Ordinal).Count() != deleted.Length) throw new EventPhaseInputException("deleted");

        return new EventPhaseSaveInput(opGuid.ToString("D"), versionText, mode.GetString()!, activeId, activeKey, items.ToArray(), deleted, unpublish, viewAfter);
    }
}

/// <summary>
/// 担当管理者（または全体管理者）によるフェーズの保存（WP10 PR①）。権限は毎回DBで確認し、claimを信用しない。
/// 判定規則は <see cref="EventListReader.Effective"/> を再利用する（複製しない）：手動上書きは <c>IsActive</c> の1行、自動判定は読み取り時刻で計算。
/// BEGIN IMMEDIATE の1トランザクション：セッション再確認 → 担当／全体管理者の再確認（非担当・不明は区別しない）→ 冪等照合 → 保存済みの検査（422）→
/// フェーズ専用の内容版の照合（409）→ 入力の検査 → 反映（行数確認）→ <c>ManualPhaseOverride</c>・<c>IsActive</c>（有効行はちょうど1つ）・<c>PhaseKind</c>・
/// <c>HasEverRegistrationPhase</c> → Audits → コミット。途中失敗は全体を巻き戻す。
/// イベント本体の概要の版（WP09の概要保存の競合判定）は動かさない。削除は <c>DeletedAt</c> による論理削除だけで、有効な行の削除は409。
/// 冪等性（migrationなし）：<c>Audits.Id = "evp:" + H(actor|eventId|operationId) + ":" + H(要求の正規形)</c>（複数行は接尾辞 <c>#n</c>）。
/// </summary>
public sealed class EventPhaseEditService(ApplicationDbContext db, TimeProvider clock)
{
    public const string ActivatedAction = "PhaseActivated", EditedAction = "PhaseEdited", DeletedAction = "PhaseDeleted", AutoAction = "PhaseAutoEvaluated";
    const string KeyPrefix = "evp:";

    sealed class Abort(EventPhaseResult result) : Exception { public EventPhaseResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static string Utc(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    /// <summary>フェーズ専用の内容版：手動上書きと全 <c>Phases</c> 行（削除済み含む・ID順）の正規形のSHA-256（hex）。</summary>
    public static string PhaseVersion(bool manual, IEnumerable<EventPhase> phases, bool viewAfterRecruitment = false) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new object?[]
        {
            manual, viewAfterRecruitment,
            phases.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => new object?[] { p.Id, p.Kind, p.Name, p.MaxPicks, p.ActivateAt, p.DeactivateAt, p.IsActive, p.SortOrder, p.DeletedAt })
        }))));

    static string Canonical(EventPhaseSaveInput i) => JsonSerializer.Serialize(new object?[]
    {
        i.ExpectedVersion, i.Mode, i.ActivePhaseId, i.ActivePhaseKey,
        i.Custom.Where(c => c.Id is not null).OrderBy(c => c.Id, StringComparer.Ordinal).Select(c => new object?[] { c.Id, c.Name, c.MaxPicks, c.ActivateAt?.UtcTicks, c.DeactivateAt?.UtcTicks }),
        i.Custom.Where(c => c.Key is not null).Select(c => new object?[] { c.Key, c.Name, c.MaxPicks, c.ActivateAt?.UtcTicks, c.DeactivateAt?.UtcTicks }), // 新規は並びが末尾の順序になる
        i.Deleted.Order(StringComparer.Ordinal).ToArray(), i.Unpublish, i.ViewAfterRecruitment
    });

    const int DetailNameMax = 40, DetailMax = 1000;

    /// <summary>Detail 用の名称：制御・書式・行／段落区切りを除き、前後の空白を除いて最大40字（サロゲート対を割らない）。空は「（無題）」。</summary>
    static string? PhaseState(EventPhase p) =>
        AuditState.Build(("名称", p.Name), ("選択数の上限", p.MaxPicks), ("開始", p.ActivateAt), ("終了", p.DeactivateAt));

    static string DetailName(string? name)
    {
        var sb = new StringBuilder();
        foreach (var r in (name ?? "").EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(r);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse or UnicodeCategory.Surrogate) continue;
            sb.Append(r.ToString());
        }
        var clean = sb.ToString().Trim();
        if (clean.Length == 0) return "（無題）";
        var elements = new List<string>();
        var en = StringInfo.GetTextElementEnumerator(clean);
        while (en.MoveNext() && elements.Count < DetailNameMax + 1) elements.Add((string)en.Current);
        return elements.Count <= DetailNameMax ? clean : string.Concat(elements.Take(DetailNameMax)) + "…";
    }

    /// <summary>変更が複数あれば「；」区切り。全体を1000字以内に収め、超過分は「…ほかN件」。</summary>
    static string Summary(params string[] parts)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < parts.Length; i++)
        {
            var piece = (i == 0 ? "" : "；") + parts[i];
            var tail = "；…ほか" + (parts.Length - i) + "件";
            if (sb.Length + piece.Length + (i < parts.Length - 1 ? tail.Length : 0) > DetailMax)
            {
                if (i == 0) return parts[0][..(DetailMax - 1)] + "…";
                return sb + "；…ほか" + (parts.Length - i) + "件";
            }
            sb.Append(piece);
        }
        return sb.ToString();
    }

    // 通常セッションの再確認と、対象イベントへの権限（全体管理者または担当管理者）。非担当・不明は同じNotFound。
    async Task<(EventPhaseStatus Status, SessionEvent? Event)> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (EventPhaseStatus.Unauthorized, null);
        var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Include(x => x.Phases).Include(x => x.Admins).SingleOrDefaultAsync(ct);
        if (e is null || !user.IsAdmin && !e.Admins.Any(a => a.UserId == s.UserId)) return (EventPhaseStatus.NotFound, null);
        return (EventPhaseStatus.Ok, e);
    }

    // 保存済みのフェーズ・開始日時が読取側で判定できない状態は、このAPIでは直さない（読取側は422）。
    static bool Consistent(SessionEvent e, DateTimeOffset now) => EventListReader.Effective(e, now) is not null && EventListReader.Instant(e.ScheduledDate) is not null;

    /// <summary>全体管理者か（公開の取り消しの操作を画面に出すかの判定。権限そのものは保存のたびにDBで確認する）。</summary>
    public async Task<bool> IsGlobalAdminAsync(string userId, CancellationToken ct) => await db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.IsAdmin && u.Enabled, ct);

    static EventPhaseState State(SessionEvent e, DateTimeOffset now)
    {
        var live = e.Phases.Where(p => p.DeletedAt is null).OrderBy(p => p.SortOrder).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray();
        string? Time(string? v) => v is null ? null : EventListReader.Instant(v) is { } t ? Utc(t) : null;
        var items = live.Select(p => new PhaseItem(p.Id, p.Kind, p.Name, p.MaxPicks, Time(p.ActivateAt), Time(p.DeactivateAt), p.SortOrder)).ToArray();
        return new(items, e.ManualPhaseOverride ? "manual" : "auto", e.ManualPhaseOverride ? live.SingleOrDefault(p => p.IsActive)?.Id : null,
            EventListReader.Effective(e, now)?.Id, PhaseVersion(e.ManualPhaseOverride, e.Phases, e.ViewAfterRecruitment), e.ViewAfterRecruitment);
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<EventPhaseStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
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
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventPhaseStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventPhaseResult> ReadAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, e) = await AuthorizeCoreAsync(s, eventId, ct);
            if (status != EventPhaseStatus.Ok) return new(status);
            var now = clock.GetUtcNow();
            if (!Consistent(e!, now)) return new(EventPhaseStatus.Unprocessable);
            var state = State(e!, now);
            await snapshot.CommitAsync(ct);
            return new(EventPhaseStatus.Ok, state);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventPhaseStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventPhaseResult> SaveAsync(AccountPasskeySession s, string eventId, EventPhaseSaveInput input, CancellationToken ct)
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
                return new(EventPhaseStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    // 日時は、保存済みの原文が同じ時刻を表すならそのまま残す（秒・ミリ秒・offset表記の喪失を防ぐ）。違うときだけ固定幅のUTCで保存する。
    static string? KeepOrFormat(string? stored, DateTimeOffset? value) =>
        value is not { } v ? null : stored is not null && EventListReader.Instant(stored) is { } t && t == v ? stored : ProfileQrService.Format(v);

    async Task<EventPhaseResult> SaveCoreAsync(AccountPasskeySession s, string eventId, EventPhaseSaveInput input, CancellationToken ct)
    {
        var (status, e) = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != EventPhaseStatus.Ok) throw new Abort(new(status));
        var now = clock.GetUtcNow();

        // 冪等再送：同じ（操作者, イベント, operationId）の記録があれば、要求の正規形が一致するときだけ現在の状態を返す。
        var prefix = KeyPrefix + H(s.UserId + "|" + eventId + "|" + input.OperationId) + ":";
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).ToListAsync(ct);
        previous = previous.Where(a => a.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            if (previous.Any(a => a == key || a.StartsWith(key + "#", StringComparison.Ordinal))) return new(EventPhaseStatus.Ok, State(e!, now));
            throw new Abort(new(EventPhaseStatus.Conflict, Code: "operationId"));
        }

        var savedEffective = EventListReader.Effective(e!, now);
        if (savedEffective is null || EventListReader.Instant(e!.ScheduledDate) is null) throw new Abort(new(EventPhaseStatus.Unprocessable));
        var currentVersion = PhaseVersion(e.ManualPhaseOverride, e.Phases, e.ViewAfterRecruitment);
        if (currentVersion != input.ExpectedVersion) throw new Abort(new(EventPhaseStatus.Conflict, CurrentVersion: currentVersion, Code: "phaseVersion"));

        // ---- 入力の検査（保存済みの状態との突き合わせ）。拒否では何も書かない。
        var live = e.Phases.Where(p => p.DeletedAt is null).ToList();
        var liveCustom = live.Where(p => p.Kind == "Custom").ToDictionary(p => p.Id, StringComparer.Ordinal);
        var deletedSet = input.Deleted.ToHashSet(StringComparer.Ordinal);
        if (input.Deleted.Any(d => !liveCustom.ContainsKey(d))) throw new Abort(new(EventPhaseStatus.Invalid, Code: "deleted")); // 固定フェーズ・不明・削除済みは削除できない
        var existingInput = input.Custom.Where(c => c.Id is not null).ToDictionary(c => c.Id!, StringComparer.Ordinal);
        var newInput = input.Custom.Where(c => c.Key is not null).ToList();
        if (existingInput.Keys.Any(id => !liveCustom.ContainsKey(id) || deletedSet.Contains(id)) ||
            liveCustom.Keys.Any(id => !deletedSet.Contains(id) && !existingInput.ContainsKey(id))) throw new Abort(new(EventPhaseStatus.Invalid, Code: "custom")); // 全件一覧の不一致（漏れ・不明・削除との重複）
        if (existingInput.Count + newInput.Count > EventPhaseEditRules.CustomMax) throw new Abort(new(EventPhaseStatus.Invalid, Code: "custom"));

        var manual = input.Mode == "manual";
        var maxSort = e.Phases.Count == 0 ? -1 : e.Phases.Max(p => p.SortOrder);
        var created = newInput.Select((c, i) => new EventPhase
        {
            Id = eventId + ":" + Guid.NewGuid().ToString("N"), EventId = eventId, Kind = "Custom", Name = c.Name, MaxPicks = c.MaxPicks,
            ActivateAt = KeepOrFormat(null, c.ActivateAt), DeactivateAt = KeepOrFormat(null, c.DeactivateAt), IsActive = false, SortOrder = maxSort + 1 + i
        }).ToList();
        string? activeId = null;
        if (manual)
        {
            if (input.ActivePhaseKey is not null)
            {
                var index = newInput.FindIndex(c => c.Key == input.ActivePhaseKey);
                if (index < 0) throw new Abort(new(EventPhaseStatus.Invalid, Code: "activePhaseKey"));
                activeId = created[index].Id;
            }
            else if (live.Any(p => p.Id == input.ActivePhaseId)) activeId = input.ActivePhaseId;
            else throw new Abort(new(EventPhaseStatus.Invalid, Code: "activePhaseId"));
            if (deletedSet.Contains(activeId!)) throw new Abort(new(EventPhaseStatus.Conflict, Code: "active-phase"));
        }
        if (deletedSet.Contains(savedEffective.Id)) throw new Abort(new(EventPhaseStatus.Conflict, Code: "active-phase")); // 今有効な行は削除しない

        // 反映後の行（メモリ上）。既存は編集を適用、削除対象はまだ残して「削除しない状態」での有効フェーズも確かめる。
        var edits = new List<(EventPhase Stored, EventPhase Next)>();
        var projected = new List<EventPhase>();
        foreach (var p in live)
        {
            var next = new EventPhase { Id = p.Id, EventId = p.EventId, Kind = p.Kind, Name = p.Name, MaxPicks = p.MaxPicks, ActivateAt = p.ActivateAt, DeactivateAt = p.DeactivateAt, IsActive = false, SortOrder = p.SortOrder };
            if (existingInput.TryGetValue(p.Id, out var c))
            {
                next.Name = c.Name; next.MaxPicks = c.MaxPicks;
                next.ActivateAt = KeepOrFormat(p.ActivateAt, c.ActivateAt); next.DeactivateAt = KeepOrFormat(p.DeactivateAt, c.DeactivateAt);
                if (next.Name != p.Name || next.MaxPicks != p.MaxPicks || next.ActivateAt != p.ActivateAt || next.DeactivateAt != p.DeactivateAt) edits.Add((p, next));
            }
            projected.Add(next);
        }
        projected.AddRange(created.Select(p => new EventPhase { Id = p.Id, EventId = p.EventId, Kind = p.Kind, Name = p.Name, MaxPicks = p.MaxPicks, ActivateAt = p.ActivateAt, DeactivateAt = p.DeactivateAt, SortOrder = p.SortOrder }));
        foreach (var p in projected) p.IsActive = manual && p.Id == activeId;
        var viewNew = input.ViewAfterRecruitment ?? e.ViewAfterRecruitment;
        SessionEvent Shadow(IEnumerable<EventPhase> phases) => new() { Id = e.Id, ScheduledDate = e.ScheduledDate, ManualPhaseOverride = manual, ViewAfterRecruitment = viewNew, Phases = phases.ToList() };
        var beforeDeletion = EventListReader.Effective(Shadow(projected), now);
        if (beforeDeletion is null) throw new Abort(new(EventPhaseStatus.Invalid, Code: "custom"));
        if (deletedSet.Contains(beforeDeletion.Id)) throw new Abort(new(EventPhaseStatus.Conflict, Code: "active-phase")); // 保存後に有効になる行は削除しない
        var remaining = projected.Where(p => !deletedSet.Contains(p.Id)).ToList();
        var effective = EventListReader.Effective(Shadow(remaining), now);
        if (effective is null) throw new Abort(new(EventPhaseStatus.Failed));
        // 有効行はちょうど1つ：手動は選んだ行、自動は反映後の判定結果（保存時点のキャッシュ）。
        foreach (var p in remaining) p.IsActive = p.Id == effective.Id;
        var effectiveKind = effective.Kind;
        // 一度公開（有効なフェーズが非表示以外）したイベントは、非表示へ戻さない（手動で非表示を有効にする・自動判定へ戻した結果が非表示になる、のどちらも断る）。何も書かない。
        // 取り消せるのは全体管理者が「公開を取り消す」を明示したときだけ（QTT11。担当管理者は不可）。
        var returnsToHidden = savedEffective.Kind != "Hidden" && effective.Kind == "Hidden";
        if (returnsToHidden)
        {
            var global = input.Unpublish && manual && await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.IsAdmin, ct);
            if (!global) throw new Abort(new(EventPhaseStatus.Conflict, CurrentVersion: currentVersion, Code: input.Unpublish ? "publishedAdminOnly" : "published"));
        }
        var hasRegistration = effective.Kind == "Custom" && effective.MaxPicks != 0;

        // ---- 反映。IsActive の部分一意索引のため、先に全行の有効を外してから最後に1行だけ立てる。
        await db.Phases.Where(p => p.EventId == eventId && p.IsActive).ExecuteUpdateAsync(u => u.SetProperty(p => p.IsActive, false), ct);
        var deletedAt = ProfileQrService.Format(now);
        foreach (var id in input.Deleted)
        {
            var rows = await db.Phases.Where(p => p.Id == id && p.EventId == eventId && p.Kind == "Custom" && p.DeletedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.DeletedAt, deletedAt).SetProperty(p => p.IsActive, false), ct);
            if (rows != 1) throw new Abort(new(EventPhaseStatus.Failed));
        }
        foreach (var (stored, next) in edits)
        {
            var rows = await db.Phases.Where(p => p.Id == stored.Id && p.EventId == eventId && p.Kind == "Custom" && p.DeletedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Name, next.Name).SetProperty(p => p.MaxPicks, next.MaxPicks)
                    .SetProperty(p => p.ActivateAt, next.ActivateAt).SetProperty(p => p.DeactivateAt, next.DeactivateAt), ct);
            if (rows != 1) throw new Abort(new(EventPhaseStatus.Failed));
        }
        if (created.Count > 0)
        {
            db.Phases.AddRange(created);
            if (await db.SaveChangesAsync(ct) != created.Count) throw new Abort(new(EventPhaseStatus.Failed));
            db.ChangeTracker.Clear();
        }
        if (await db.Phases.Where(p => p.Id == effective.Id && p.EventId == eventId && p.DeletedAt == null).ExecuteUpdateAsync(u => u.SetProperty(p => p.IsActive, true), ct) != 1)
            throw new Abort(new(EventPhaseStatus.Failed));
        var phaseKind = effectiveKind == "Hidden" ? "Hidden" : "View";
        var everRegistration = e.HasEverRegistrationPhase || hasRegistration; // 一度trueになったらfalseへ戻さない
        // イベント本体は手動上書き・可視性のキャッシュ・参加登録の履歴だけを書く。概要の版（WP09の競合判定）には触れない。
        if (await db.SessionEvents.Where(x => x.Id == eventId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.ManualPhaseOverride, manual).SetProperty(x => x.PhaseKind, phaseKind).SetProperty(x => x.HasEverRegistrationPhase, everRegistration).SetProperty(x => x.ViewAfterRecruitment, viewNew), ct) != 1)
            throw new Abort(new(EventPhaseStatus.Failed));

        // ---- 監査：操作の事実（フェーズIDまたはイベントID）と、サーバーが組み立てた短い要約（Detail。N04）。同じコミット。
        // Detail はフェーズ名（公開名称）・モード・旧→新だけ。日時・上限・メール・自由入力の本文・内部IDは入れない。
        var actions = new List<(string Action, string EntityId, string Detail, string? Before, string? After)>();
        actions.AddRange(created.Select(p => (EditedAction, p.Id, Summary("カスタム追加：" + DetailName(p.Name)), (string?)null, PhaseState(p))));
        actions.AddRange(edits.Select(x => (EditedAction, x.Stored.Id, Summary(x.Stored.Name != x.Next.Name
            ? "カスタム名称変更：" + DetailName(x.Stored.Name) + " → " + DetailName(x.Next.Name)
            : "カスタム編集：" + DetailName(x.Next.Name)), PhaseState(x.Stored), PhaseState(x.Next))));
        actions.AddRange(input.Deleted.Select(id => (DeletedAction, id, Summary("カスタム削除：" + DetailName(liveCustom[id].Name)), PhaseState(liveCustom[id]), (string?)null)));
        if (manual && (!e.ManualPhaseOverride || savedEffective.Id != activeId))
        {
            var parts = new List<string>();
            if (!e.ManualPhaseOverride) parts.Add("モード：自動判定 → 手動");
            parts.Add("有効フェーズ：" + DetailName(savedEffective.Name) + " → " + DetailName(projected.First(p => p.Id == activeId).Name));
            if (returnsToHidden) parts.Add("公開の取り消し（全体管理者）");
            actions.Add((ActivatedAction, activeId!, Summary(parts.ToArray()),
                AuditState.Build(("モード", e.ManualPhaseOverride ? "手動" : "自動判定"), ("有効フェーズ", savedEffective.Name)),
                AuditState.Build(("モード", "手動"), ("有効フェーズ", projected.First(p => p.Id == activeId).Name))));
        }
        else if (!manual && e.ManualPhaseOverride)
            actions.Add((AutoAction, eventId, Summary("モード：手動 → 自動判定", "有効フェーズ：" + DetailName(savedEffective.Name) + " → " + DetailName(effective.Name)),
                AuditState.Build(("モード", "手動"), ("有効フェーズ", savedEffective.Name)), AuditState.Build(("モード", "自動判定"), ("有効フェーズ", effective.Name))));
        if (viewNew != e.ViewAfterRecruitment)
        {
            string Label(bool v) => v ? "閲覧のみへ切り替える" : "直前のフェーズを維持";
            actions.Add((EditedAction, eventId, Summary("募集終了後の表示：" + Label(e.ViewAfterRecruitment) + " → " + Label(viewNew)),
                AuditState.Build(("募集終了後の表示", Label(e.ViewAfterRecruitment))), AuditState.Build(("募集終了後の表示", Label(viewNew)))));
        }
        var at = now.ToUnixTimeSeconds();
        for (var i = 0; i < actions.Count; i++)
            db.Audits.Add(new Audit { Id = i == 0 ? key : key + "#" + i, ActorId = s.UserId, Action = actions[i].Action, EntityId = actions[i].EntityId, Detail = actions[i].Detail, BeforeState = actions[i].Before, AfterState = actions[i].After, At = at });
        if (actions.Count > 0 && await db.SaveChangesAsync(ct) != actions.Count) throw new Abort(new(EventPhaseStatus.Failed));
        db.ChangeTracker.Clear();

        var saved = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Include(x => x.Phases).SingleAsync(ct);
        return new(EventPhaseStatus.Ok, State(saved, now));
    }
}
