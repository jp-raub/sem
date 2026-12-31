using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public sealed record PhasePresetItem(string Name, int MaxPicks);
public sealed record QuestionPresetItem(string Text, string Type, bool Required, bool Public, bool PublicText);
public sealed record TimetablePreset(int DefaultPrepSeconds, bool RoundStarts, string ClockFormat, string DurationFormat, string SongIcon);

/// <summary>3区画の現在の内容と、区画ごとの版（行なし＝版0・既定の内容）。</summary>
public sealed record EventPresetContent(
    long PhaseVersion, PhasePresetItem[] Phases,
    long TimetableVersion, TimetablePreset Timetable,
    long QuestionVersion, QuestionPresetItem[] Questions);

/// <summary>検証済みの保存入力。<c>Body</c> は区画の正規形（保存する文字列そのもの）。</summary>
public sealed record EventPresetSaveInput(string Section, string OperationId, long Version, string Body, string Summary);
public sealed record EventPresetResult(EventAdminStatus Status, EventPresetContent? Content = null, string? Code = null, long? CurrentVersion = null);

public sealed class EventPresetInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// イベントプリセット（フェーズ・タイムテーブル・イベント設問）の入力検査。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 上限は既存のイベント側の保存と同じ（フェーズ名100字・参加枠-1または0〜999・50件、設問文200字・50件、準備秒は0〜86400）。
/// </summary>
public static class EventPresetRules
{
    public const string PhaseSection = "Phase", TimetableSection = "Timetable", QuestionSection = "Question";
    public const int PhaseNameMax = 100, PhaseMax = 50, MaxPicksMax = 999, QuestionTextMax = 200, QuestionMax = 50, SecondsMax = 86400;
    public static readonly TimetablePreset DefaultTimetable = new(600, true, "seconds", "units", "🎵");
    static readonly JsonSerializerOptions Canonical = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>URLの区画名（phases・timetable・questions）から保存の区画名へ。</summary>
    public static string? SectionOf(string? route) => route switch { "phases" => PhaseSection, "timetable" => TimetableSection, "questions" => QuestionSection, _ => null };

    /// <summary>未設定の区画の正規形（保存済みの本文と同じ形）。変更なしの判定に使う。</summary>
    public static string DefaultBody(string section) => section == TimetableSection ? JsonSerializer.Serialize(DefaultTimetable, Canonical) : "{\"items\":[]}";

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

    static Dictionary<string, JsonElement> Exact(JsonElement e, string[] names, string code)
    {
        if (e.ValueKind != JsonValueKind.Object) throw new EventPresetInputException(code);
        var properties = e.EnumerateObject().ToArray();
        if (properties.Length != names.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != names.Length || !names.All(n => properties.Any(p => p.Name == n)))
            throw new EventPresetInputException(code);
        return properties.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
    }

    static bool Flag(JsonElement e, string code) => e.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw new EventPresetInputException(code) };

    public static EventPresetSaveInput Parse(string section, JsonElement root)
    {
        var field = section == TimetableSection ? "settings" : "items";
        var top = Exact(root, ["operationId", "version", field], "body");
        var op = top["operationId"];
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty) throw new EventPresetInputException("operationId");
        var versionElement = top["version"];
        if (versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt64(out var version) || version is < 0 or > (1L << 53)) throw new EventPresetInputException("version");
        var payload = top[field];
        var id = opGuid.ToString("D");
        return section switch
        {
            PhaseSection => ParsePhases(id, version, payload),
            QuestionSection => ParseQuestions(id, version, payload),
            _ => ParseTimetable(id, version, payload)
        };
    }

    static EventPresetSaveInput ParsePhases(string op, long version, JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Array) throw new EventPresetInputException("body");
        if (payload.GetArrayLength() > PhaseMax) throw new EventPresetInputException("count");
        var items = new List<PhasePresetItem>();
        foreach (var item in payload.EnumerateArray())
        {
            var f = Exact(item, ["name", "maxPicks"], "body");
            if (f["name"].ValueKind != JsonValueKind.String) throw new EventPresetInputException("name");
            var name = f["name"].GetString()!.Trim();
            if (name.Length is < 1 or > PhaseNameMax || !Clean(name)) throw new EventPresetInputException("name");
            if (f["maxPicks"].ValueKind != JsonValueKind.Number || !f["maxPicks"].TryGetInt32(out var picks) || picks is < -1 or > MaxPicksMax) throw new EventPresetInputException("maxPicks");
            items.Add(new PhasePresetItem(name, picks));
        }
        if (items.Select(i => EventCreationRules.Normalize(i.Name)).Distinct(StringComparer.Ordinal).Count() != items.Count) throw new EventPresetInputException("duplicate");
        return new(PhaseSection, op, version, JsonSerializer.Serialize(new { items }, Canonical), "フェーズ" + items.Count + "件");
    }

    static EventPresetSaveInput ParseQuestions(string op, long version, JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Array) throw new EventPresetInputException("body");
        if (payload.GetArrayLength() > QuestionMax) throw new EventPresetInputException("count");
        var items = new List<QuestionPresetItem>();
        foreach (var item in payload.EnumerateArray())
        {
            var f = Exact(item, ["text", "type", "required", "public", "publicText"], "body");
            if (f["text"].ValueKind != JsonValueKind.String) throw new EventPresetInputException("text");
            var text = f["text"].GetString()!.Trim();
            if (text.Length is < 1 or > QuestionTextMax || !Clean(text)) throw new EventPresetInputException("text");
            if (f["type"].ValueKind != JsonValueKind.String || f["type"].GetString() is not ("YesNo" or "Text")) throw new EventPresetInputException("type");
            var type = f["type"].GetString()!;
            var required = Flag(f["required"], "required");
            var isPublic = Flag(f["public"], "public");
            var publicText = Flag(f["publicText"], "publicText");
            // イベント設問の保存モデルのCHECK（PublicText=0 OR (Type='Text' AND Public=1)）と同じ条件。
            if (publicText && !(type == "Text" && isPublic)) throw new EventPresetInputException("publicText");
            items.Add(new QuestionPresetItem(text, type, required, isPublic, publicText));
        }
        return new(QuestionSection, op, version, JsonSerializer.Serialize(new { items }, Canonical), "設問" + items.Count + "件");
    }

    static EventPresetSaveInput ParseTimetable(string op, long version, JsonElement payload)
    {
        var f = Exact(payload, ["defaultPrepSeconds", "roundStarts", "clockFormat", "durationFormat", "songIcon"], "settings");
        if (f["defaultPrepSeconds"].ValueKind != JsonValueKind.Number || !f["defaultPrepSeconds"].TryGetInt32(out var prep) || prep is < 0 or > SecondsMax) throw new EventPresetInputException("defaultPrepSeconds");
        var round = Flag(f["roundStarts"], "roundStarts");
        if (f["clockFormat"].ValueKind != JsonValueKind.String || f["clockFormat"].GetString() is not ("seconds" or "minutes")) throw new EventPresetInputException("clockFormat");
        if (f["durationFormat"].ValueKind != JsonValueKind.String || f["durationFormat"].GetString() is not ("units" or "colon")) throw new EventPresetInputException("durationFormat");
        if (f["songIcon"].ValueKind != JsonValueKind.String || f["songIcon"].GetString() is not { } icon || !TimetableCalculator.Icons.Contains(icon)) throw new EventPresetInputException("songIcon");
        var settings = new TimetablePreset(prep, round, f["clockFormat"].GetString()!, f["durationFormat"].GetString()!, icon);
        return new(TimetableSection, op, version, JsonSerializer.Serialize(settings, Canonical), "タイムテーブル");
    }

    /// <summary>保存済みの本文を読む。壊れた本文は既定へ戻さず例外にする（呼び出し側が失敗として扱う）。</summary>
    public static PhasePresetItem[] ReadPhases(string? body) => body is null ? [] : JsonSerializer.Deserialize<PhaseBody>(body, Canonical)!.Items;
    public static QuestionPresetItem[] ReadQuestions(string? body) => body is null ? [] : JsonSerializer.Deserialize<QuestionBody>(body, Canonical)!.Items;
    public static TimetablePreset ReadTimetable(string? body) => body is null ? DefaultTimetable : JsonSerializer.Deserialize<TimetablePreset>(body, Canonical)!;
    sealed record PhaseBody(PhasePresetItem[] Items);
    sealed record QuestionBody(QuestionPresetItem[] Items);
}

/// <summary>
/// 全体管理者によるイベントプリセットの管理。権限は毎回DBの <c>Users.IsAdmin</c> で確認し、claimを信用しない。
/// 区画（フェーズ・タイムテーブル・設問）ごとに1行を持ち、区画単位で全置換する。版は区画ごとで、内容が変わる保存のときだけ+1する。
/// BEGIN IMMEDIATE の1トランザクション：セッション再確認 → 全体管理者の再確認 → 冪等照合 → 版照合（409）→ 反映（行数確認）→ Audits → コミット。
/// <c>SessionEvents</c>・<c>Phases</c>・<c>EventQuestions</c> には書かない（作成済みのイベントは変わらない）。
/// 冪等性：<c>Audits.Id = "evp:" + H(actor|区画|operationId) + ":" + H(区画|版|本文)</c>。変更が無い保存は版も監査も書かない。
/// </summary>
public sealed class EventPresetService(ApplicationDbContext db, TimeProvider clock)
{
    public const string UpdatedAction = "EventPresetUpdated";
    const string KeyPrefix = "evp:";

    sealed class Abort(EventPresetResult result) : Exception { public EventPresetResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    async Task<EventAdminStatus> AuthorizeCoreAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return EventAdminStatus.Unauthorized;
        return user.IsAdmin ? EventAdminStatus.Ok : EventAdminStatus.Forbidden;
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／403の優先のため）。</summary>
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

    /// <summary>3区画を同じsnapshotから読む（権限確認つき）。</summary>
    public async Task<EventPresetResult> ReadAsync(AccountPasskeySession s, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var status = await AuthorizeCoreAsync(s, ct);
            if (status != EventAdminStatus.Ok) return new(status);
            var content = await LoadAsync(db, ct);
            await snapshot.CommitAsync(ct);
            return new(EventAdminStatus.Ok, content);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException or JsonException) { return new(EventAdminStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>現在の3区画。イベント作成と同じトランザクションからも呼ぶ。</summary>
    public static async Task<EventPresetContent> LoadAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var rows = await db.EventPresetSections.AsNoTracking().ToListAsync(ct);
        var phase = rows.SingleOrDefault(r => r.Section == EventPresetRules.PhaseSection);
        var timetable = rows.SingleOrDefault(r => r.Section == EventPresetRules.TimetableSection);
        var question = rows.SingleOrDefault(r => r.Section == EventPresetRules.QuestionSection);
        return new(phase?.RowVersion ?? 0, EventPresetRules.ReadPhases(phase?.Body),
            timetable?.RowVersion ?? 0, EventPresetRules.ReadTimetable(timetable?.Body),
            question?.RowVersion ?? 0, EventPresetRules.ReadQuestions(question?.Body));
    }

    public async Task<EventPresetResult> SaveAsync(AccountPasskeySession s, EventPresetSaveInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await SaveCoreAsync(s, input, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or JsonException)
            {
                await transaction.RollbackAsync(ct);
                return new(EventAdminStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<EventPresetResult> CurrentAsync(CancellationToken ct) => new(EventAdminStatus.Ok, await LoadAsync(db, ct));

    async Task<EventPresetResult> SaveCoreAsync(AccountPasskeySession s, EventPresetSaveInput input, CancellationToken ct)
    {
        var auth = await AuthorizeCoreAsync(s, ct);
        if (auth != EventAdminStatus.Ok) throw new Abort(new(auth));

        // 冪等再送：同じ（操作者, 区画, operationId）の記録があれば、要求の正規形が一致するときだけ現在の状態を返す。
        var prefix = KeyPrefix + H(s.UserId + "|" + input.Section + "|" + input.OperationId) + ":";
        var key = prefix + H(input.Section + "|" + input.Version + "|" + input.Body);
        var upper = prefix[..^1] + ";";
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).ToListAsync(ct);
        previous = previous.Where(a => a.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            if (previous.Any(a => a == key)) return await CurrentAsync(ct);
            throw new Abort(new(EventAdminStatus.Conflict, Code: "operationId"));
        }

        var stored = await db.EventPresetSections.AsNoTracking().SingleOrDefaultAsync(x => x.Section == input.Section, ct);
        var currentVersion = stored?.RowVersion ?? 0;
        if (currentVersion != input.Version) throw new Abort(new(EventAdminStatus.Conflict, Code: "presetVersion", CurrentVersion: currentVersion));
        // 変更なし（未設定の区画へ既定と同じ内容を保存する場合を含む）の保存は版も監査も動かさず200。
        if ((stored?.Body ?? EventPresetRules.DefaultBody(input.Section)) == input.Body) return await CurrentAsync(ct);

        if (stored is null)
        {
            db.EventPresetSections.Add(new EventPresetSection { Section = input.Section, Body = input.Body, RowVersion = 1 });
            if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventAdminStatus.Failed));
            db.ChangeTracker.Clear();
        }
        else
        {
            var rows = await db.EventPresetSections.Where(x => x.Section == input.Section && x.RowVersion == input.Version)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Body, input.Body).SetProperty(x => x.RowVersion, input.Version + 1), ct);
            if (rows != 1) throw new Abort(new(EventAdminStatus.Failed));
        }

        // 監査：操作の事実（区画）と、サーバーが組み立てた件数だけの要約（名称・設問文は書かない）。IDは冪等キーを兼ねる。同じコミット。
        var stateBefore = AuditState.Build(("区画", input.Section), ("内容", stored?.Body ?? EventPresetRules.DefaultBody(input.Section)));
        var stateAfter = AuditState.Build(("区画", input.Section), ("内容", input.Body));
        db.Audits.Add(new Audit
        {
            BeforeState = stateBefore, AfterState = stateAfter,
            Id = key, ActorId = s.UserId, Action = UpdatedAction, EntityId = "event-preset:" + input.Section.ToLowerInvariant(),
            Detail = AuditDetailText.Summary("イベントプリセット：" + input.Summary), At = clock.GetUtcNow().ToUnixTimeSeconds()
        });
        if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        return await CurrentAsync(ct);
    }
}
