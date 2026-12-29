using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum EventTimetableStatus { Ok, Unauthorized, NotFound, Unprocessable, Conflict, Invalid, Failed }

/// <summary>基本設定の検証済み入力。<c>PlannedEndAt</c> は検証済みの時刻（null＝未設定）。</summary>
public sealed record TimetableSettingsInput(DateTimeOffset? PlannedEndAt, int DefaultPrepSeconds, bool RoundStarts, string ClockFormat, string DurationFormat, string SongIcon);

/// <summary>
/// 行1件の検証済み入力。既存は <c>Id</c>、新規は <c>Key</c>（どちらか一方）。曲は <c>Seconds</c>＝演奏時間・<c>PrepSeconds</c>（null＝イベントの既定を継承）・<c>Icon</c>（null＝イベントの既定）・
/// <c>Parts</c>＝ONにするパート定義ID。進行は <c>Seconds</c>＝所要時間（<c>Artist</c>・<c>PrepSeconds</c>・<c>Icon</c>・<c>Parts</c> は使わない）。
/// </summary>
public sealed record TimetableRowInput(string? Id, string? Key, string Kind, string Title, string Artist, int Seconds, int? PrepSeconds, string? Icon, string[] Parts);

/// <summary>取込（WP21 PR②）の指定。<c>Keys</c> は本文の新規行（<c>key</c>）のうち取込由来の行のkey。省略時は null（従来どおりの保存）。</summary>
public sealed record TimetableImportInput(string[] Keys);

/// <summary>登録者がいる曲の削除に付ける理由つきの解除（<c>Reason</c> はtrim済み1〜500コードポイント）。<c>Slots</c> は「画面が見ていた登録者」の枠ID→ユーザーID。</summary>
public sealed record TimetableRelease(string Reason, ReleaseSlot[] Slots);

/// <summary><c>Releases</c> は削除する曲の行ID→理由つきの解除（省略時は null＝従来どおり、登録者がいる曲の削除は409）。</summary>
public sealed record EventTimetableSaveInput(string OperationId, string ExpectedVersion, TimetableSettingsInput Settings, TimetableRowInput[] Rows, string[] Deleted, TimetableImportInput? Import = null,
    IReadOnlyDictionary<string, TimetableRelease>? Releases = null);

public sealed record TimetablePartState(string Id, string DefinitionId, bool Registered);
public sealed record TimetableRowState(string Id, string Kind, string Title, string Artist, int Seconds, int? PrepSeconds, string? Icon, TimetablePartState[] Parts);
public sealed record TimetableDefinitionState(string Id, string Name, string Category);
public sealed record TimetableSettingsState(string? PlannedEndAt, int DefaultPrepSeconds, string ClockFormat, string DurationFormat, bool RoundStarts, string SongIcon);
public sealed record EventTimetableState(string ScheduledDate, string? OpensAt, TimetableSettingsState Settings, TimetableRowState[] Rows, TimetableDefinitionState[] Definitions,
    CalculatedTimetable Calculated, string Version);
public sealed record EventTimetableResult(EventTimetableStatus Status, EventTimetableState? State = null, string? CurrentVersion = null, string? Code = null, string? Reason = null);

public sealed class EventTimetableInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// タイムテーブル保存の入力検査（WP12 PR①）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 数値の上限（秒0〜86400・行300・文字200）は暫定値。曲名・アーティスト・進行名の長さは既存の列制約（<c>CK_Songs_Title</c>／<c>CK_Songs_Artist</c>／<c>CK_TimeParts_Kind</c> の200字）に合わせる。
/// </summary>
public static class EventTimetableEditRules
{
    public const int RowsMax = 300, TextMax = 200, SecondsMax = 86400, IdMax = 128, PartsMax = 64;
    static readonly string[] Fields = ["operationId", "expectedVersion", "settings", "rows", "deleted"];
    static readonly string[] ImportFields = ["keys"];
    public const int ReleaseSlotsMax = 100; // 解除する枠の合計（解除APIの対象上限と同じ）
    static readonly string[] SettingsFields = ["plannedEndAt", "defaultPrepSeconds", "clockFormat", "durationFormat", "roundStarts", "songIcon"];
    static readonly string[] SongFields = ["kind", "title", "artist", "performanceSeconds", "prepSeconds", "icon", "parts"];
    static readonly string[] TransitionFields = ["kind", "title", "durationSeconds"];
    static readonly DateTimeOffset Earliest = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), Latest = new(2101, 1, 1, 0, 0, 0, TimeSpan.Zero);
    static readonly Regex Hex64 = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex KeyPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // 孤立サロゲートはSQLiteのUTF-8保存で壊れるため拒否する。制御文字（改行・タブ含む）も拒否する。
    internal static bool Clean(string s)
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

    static string Id(JsonElement e, string code)
    {
        if (e.ValueKind != JsonValueKind.String || e.GetString() is not { Length: >= 1 and <= IdMax } s || !Clean(s)) throw new EventTimetableInputException(code);
        return s;
    }

    static string Text(JsonElement e, int min, string code)
    {
        if (e.ValueKind != JsonValueKind.String) throw new EventTimetableInputException(code);
        var text = e.GetString()!.Trim();
        if (text.Length < min || text.Length > TextMax || !Clean(text)) throw new EventTimetableInputException(code);
        return text;
    }

    static int Seconds(JsonElement e, int min, string code)
    {
        if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt32(out var v) || v < min || v > SecondsMax) throw new EventTimetableInputException(code);
        return v;
    }

    static Dictionary<string, JsonElement> Exact(JsonElement e, IEnumerable<string> names, string code)
    {
        if (e.ValueKind != JsonValueKind.Object) throw new EventTimetableInputException(code);
        var properties = e.EnumerateObject().ToArray();
        var expected = names.ToArray();
        if (properties.Length != expected.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != expected.Length ||
            !expected.All(n => properties.Any(p => p.Name == n))) throw new EventTimetableInputException(code);
        return properties.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
    }

    static TimetableSettingsInput Settings(JsonElement e)
    {
        var f = Exact(e, SettingsFields, "settings");
        DateTimeOffset? end = null;
        if (f["plannedEndAt"].ValueKind != JsonValueKind.Null)
        {
            // 明示offset付きだけを受ける（EventListReader.Instant と同じ形式）。2000〜2100年（UTC）に限る。
            if (f["plannedEndAt"].ValueKind != JsonValueKind.String || EventListReader.Instant(f["plannedEndAt"].GetString()) is not { } t || t.ToUniversalTime() < Earliest || t.ToUniversalTime() >= Latest)
                throw new EventTimetableInputException("settings");
            end = t;
        }
        var prep = Seconds(f["defaultPrepSeconds"], 0, "settings");
        if (f["clockFormat"].ValueKind != JsonValueKind.String || f["clockFormat"].GetString() is not ("seconds" or "minutes")) throw new EventTimetableInputException("settings");
        if (f["durationFormat"].ValueKind != JsonValueKind.String || f["durationFormat"].GetString() is not ("units" or "colon")) throw new EventTimetableInputException("settings");
        if (f["roundStarts"].ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new EventTimetableInputException("settings");
        if (f["songIcon"].ValueKind != JsonValueKind.String || f["songIcon"].GetString() is not { } icon || !TimetableCalculator.Icons.Contains(icon)) throw new EventTimetableInputException("settings");
        return new(end, prep, f["roundStarts"].GetBoolean(), f["clockFormat"].GetString()!, f["durationFormat"].GetString()!, icon);
    }

    static TimetableRowInput Row(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) throw new EventTimetableInputException("rows");
        var all = item.EnumerateObject().ToArray();
        if (all.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != all.Length || all.Count(p => p.Name is "id" or "key") != 1 || all.All(p => p.Name != "kind")) throw new EventTimetableInputException("rows");
        var kindElement = all.Single(p => p.Name == "kind").Value;
        if (kindElement.ValueKind != JsonValueKind.String || kindElement.GetString() is not ("Song" or "Transition")) throw new EventTimetableInputException("rows");
        var kind = kindElement.GetString()!;
        string? id = null, key = null;
        var idProp = all.Single(p => p.Name is "id" or "key");
        if (idProp.Name == "id") id = Id(idProp.Value, "rows");
        else
        {
            if (idProp.Value.ValueKind != JsonValueKind.String || idProp.Value.GetString() is not { } k || !KeyPattern.IsMatch(k)) throw new EventTimetableInputException("rows");
            key = k;
        }
        var expected = kind == "Song" ? SongFields : TransitionFields;
        var rest = all.Where(p => p.Name is not ("id" or "key")).ToArray();
        if (rest.Length != expected.Length || !expected.All(n => rest.Any(p => p.Name == n))) throw new EventTimetableInputException("rows");
        var f = rest.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        if (kind == "Transition")
            return new(id, key, kind, Text(f["title"], 1, "title"), "", Seconds(f["durationSeconds"], 0, "duration"), null, null, []);
        var title = Text(f["title"], 1, "title");
        var artist = Text(f["artist"], 0, "artist");
        var performance = Seconds(f["performanceSeconds"], 1, "performance");
        int? prep = f["prepSeconds"].ValueKind == JsonValueKind.Null ? null : Seconds(f["prepSeconds"], 0, "prep");
        string? icon = null;
        if (f["icon"].ValueKind != JsonValueKind.Null)
        {
            if (f["icon"].ValueKind != JsonValueKind.String || f["icon"].GetString() is not { } i || !TimetableCalculator.Icons.Contains(i)) throw new EventTimetableInputException("icon");
            icon = i;
        }
        var partsElement = f["parts"];
        if (partsElement.ValueKind != JsonValueKind.Array || partsElement.GetArrayLength() is < 1 or > PartsMax) throw new EventTimetableInputException("parts");
        var parts = partsElement.EnumerateArray().Select(x => Id(x, "parts")).ToArray();
        if (parts.Distinct(StringComparer.Ordinal).Count() != parts.Length) throw new EventTimetableInputException("parts");
        return new(id, key, kind, title, artist, performance, prep, icon, parts);
    }

    static TimetableImportInput ImportInput(JsonElement e)
    {
        var f = Exact(e, ImportFields, "import");
        if (f["keys"].ValueKind != JsonValueKind.Array || f["keys"].GetArrayLength() > 2 * RowsMax) throw new EventTimetableInputException("import");
        var keys = f["keys"].EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String && x.GetString() is { } k && KeyPattern.IsMatch(k) ? k : throw new EventTimetableInputException("import")).ToArray();
        return new(keys);
    }

    // 省略可能な releases：{"<削除する行ID>": {"reason": "...", "slots": {"<枠ID>": "<画面が見ていた登録者ID>"}}}。深さは根・releases・項目・slots の4（共通の入力境界の上限）。
    // 項目は1〜20曲・枠は合計1〜100件。削除する行（deleted）との対応はここで検査する。
    static IReadOnlyDictionary<string, TimetableRelease> Releases(JsonElement e, string[] deleted)
    {
        if (e.ValueKind != JsonValueKind.Object) throw new EventTimetableInputException("releases");
        var result = new Dictionary<string, TimetableRelease>(StringComparer.Ordinal);
        var slotSeen = new HashSet<string>(StringComparer.Ordinal);
        var total = 0;
        foreach (var entry in e.EnumerateObject())
        {
            var rowId = entry.Name;
            if (rowId.Length is < 1 or > IdMax || !Clean(rowId) || !deleted.Contains(rowId, StringComparer.Ordinal) || !result.TryAdd(rowId, null!)) throw new EventTimetableInputException("releases");
            var f = Exact(entry.Value, ["reason", "slots"], "releases");
            if (EventReleaseRules.Text(f["reason"]) is not { } raw || !EventReleaseRules.CleanText(raw)) throw new EventTimetableInputException("releases");
            var reason = raw.Trim();
            var points = reason.EnumerateRunes().Count();
            if (points < 1 || points > EventReleaseRules.ReasonMax) throw new EventTimetableInputException("releases");
            if (f["slots"].ValueKind != JsonValueKind.Object) throw new EventTimetableInputException("releases");
            var slots = new List<ReleaseSlot>();
            foreach (var slot in f["slots"].EnumerateObject())
            {
                if (slot.Name.Length is < 1 or > IdMax || !Clean(slot.Name) || !slotSeen.Add(slot.Name)) throw new EventTimetableInputException("releases");
                if (EventReleaseRules.Text(slot.Value) is not { Length: >= 1 and <= IdMax } userId || !Clean(userId)) throw new EventTimetableInputException("releases");
                slots.Add(new ReleaseSlot(slot.Name, userId));
            }
            total += slots.Count;
            if (slots.Count < 1 || total > ReleaseSlotsMax) throw new EventTimetableInputException("releases");
            result[rowId] = new TimetableRelease(reason, slots.ToArray());
        }
        if (result.Count < 1 || result.Count > 20) throw new EventTimetableInputException("releases");
        return result;
    }

    public static EventTimetableSaveInput Parse(JsonElement root)
    {
        // 省略可能な import（WP21 PR②）と releases。ある場合だけ項目に加えて形を検査する（件数・重複・本文との対応はサービスが資格の後で検査する）。
        var hasImport = root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Any(p => p.Name == "import");
        var hasReleases = root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Any(p => p.Name == "releases");
        var names = new List<string>(Fields);
        if (hasImport) names.Add("import");
        if (hasReleases) names.Add("releases");
        var f = Exact(root, names, "body");
        var import = hasImport ? ImportInput(f["import"]) : null;
        var op = f["operationId"];
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new EventTimetableInputException("operationId");
        var version = f["expectedVersion"];
        if (version.ValueKind != JsonValueKind.String || version.GetString() is not { } versionText || !Hex64.IsMatch(versionText)) throw new EventTimetableInputException("expectedVersion");
        var settings = Settings(f["settings"]);
        var rowsElement = f["rows"];
        if (rowsElement.ValueKind != JsonValueKind.Array || rowsElement.GetArrayLength() > RowsMax) throw new EventTimetableInputException("rows");
        var rows = rowsElement.EnumerateArray().Select(Row).ToArray();
        if (rows.Where(r => r.Id is not null).Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != rows.Count(r => r.Id is not null) ||
            rows.Where(r => r.Key is not null).Select(r => r.Key).Distinct(StringComparer.Ordinal).Count() != rows.Count(r => r.Key is not null)) throw new EventTimetableInputException("duplicate");
        var deletedElement = f["deleted"];
        if (deletedElement.ValueKind != JsonValueKind.Array || deletedElement.GetArrayLength() > RowsMax) throw new EventTimetableInputException("deleted");
        var deleted = deletedElement.EnumerateArray().Select(x => Id(x, "deleted")).ToArray();
        if (deleted.Distinct(StringComparer.Ordinal).Count() != deleted.Length) throw new EventTimetableInputException("duplicate");
        var releases = hasReleases ? Releases(f["releases"], deleted) : null;
        return new(opGuid.ToString("D"), versionText, settings, rows, deleted, import, releases);
    }
}

/// <summary>
/// 担当管理者（または全体管理者）によるタイムテーブルの編集（WP12 PR①）。権限は毎回DBで確認し、claimを信用しない。
/// 連鎖計算は <see cref="TimetableCalculator.Calculate"/> を再利用する（複製しない）。保存するのは入力値だけで、計算結果（開始・終了時刻）は保存しない。
/// 準備秒が null の曲は計算のたびにその時点の <c>DefaultPrepSeconds</c> を継承し、0は「準備なし」。開場行は <c>OpensAt</c> から作る読取専用の先頭行で、保存しない。
/// BEGIN IMMEDIATE の1トランザクション：セッション再確認 → 権限の再確認（非担当・不明は区別しない）→ 冪等照合 → 保存済みの検査（422）→
/// タイムテーブル専用の内容版の照合（409）→ 入力の検査（400。反映後の状態を <c>Calculate</c> にかける）→ 登録済みの保護（409）→ 反映（行数確認）→ Audits → コミット。途中失敗は全体を巻き戻す。
/// 行の削除は <c>DeletedAt</c> による論理削除だけ。登録者がいる曲は、理由つきの解除（<c>releases</c>。<see cref="EventReleaseService.ApplyAsync"/> を共有）で当該曲の全パート枠を解除してから削除する（登録者の集合が画面と違えば全件拒否の409 <c>assignmentChanged</c>、<c>releases</c> が無ければ従来どおり 409 <c>registered-song</c>）。<c>SongParts</c> には <c>DeletedAt</c> が無いため、OFFにした未登録の枠だけを <c>AssignedUserId IS NULL</c> 条件付きで物理削除する。
/// 内容版はイベントの概要の版（<c>SessionEvents</c> の行版）を使わず、動かさない。割当（<c>AssignedUserId</c>・<c>PhaseId</c>）は版に含めない（登録のたびに編集が衝突しないように）。
/// 冪等性（migrationなし）：<c>Audits.Id = "evt:" + H(actor|eventId|operationId) + ":" + H(要求の正規形)</c>（複数行は接尾辞 <c>#n</c>。最長でも70字程度）。
/// </summary>
public sealed class EventTimetableEditService(ApplicationDbContext db, TimeProvider clock, IDataProtectionProvider protection)
{
    public const string SettingsAction = "TimetableSettingsUpdated", AddedAction = "TimePartAdded", EditedAction = "TimePartEdited", MovedAction = "TimePartMoved",
        DeletedAction = "TimePartDeleted", PartsAction = "SongPartsChanged", ImportedAction = "TimePartsImported";
    const string KeyPrefix = "evt:";

    sealed class Abort(EventTimetableResult result) : Exception { public EventTimetableResult Result { get; } = result; }

    sealed record Stored(TimePart[] Parts, Song[] Songs, SongPart[] Slots, EventPartDefinition[] Definitions);

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static string Utc(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    /// <summary>タイムテーブル専用の内容版：基本設定6列＋削除されていない行と曲の入力値＋<c>SongParts</c> の（id, songId, definitionId）のSHA-256（hex）。割当は含めない。</summary>
    public static string Version(SessionEvent e, IEnumerable<TimePart> parts, IEnumerable<Song> songs, IEnumerable<SongPart> slots) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new object?[]
        {
            new object?[] { e.DefaultPrepSeconds, e.RoundStarts, e.ClockFormat, e.DurationFormat, e.SongIcon, e.PlannedEndAt },
            parts.Where(p => p.DeletedAt is null).OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => new object?[] { p.Id, p.Kind, p.SongId, p.Name, p.DurationSeconds, p.Icon, p.SortOrder }),
            songs.Where(s => s.DeletedAt is null).OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => new object?[] { s.Id, s.Title, s.Artist, s.PerformanceSeconds, s.PrepSeconds }),
            slots.OrderBy(x => x.Id, StringComparer.Ordinal).Select(x => new object?[] { x.Id, x.SongId, x.PartDefinitionId })
        }))));

    // import があるときだけ末尾に取込keysを加える（無い要求の正規形・保存済みの冪等記録は従来のまま）。
    static string Canonical(EventTimetableSaveInput i) => JsonSerializer.Serialize(new object?[]
    {
        i.ExpectedVersion,
        new object?[] { i.Settings.PlannedEndAt?.UtcTicks, i.Settings.DefaultPrepSeconds, i.Settings.RoundStarts, i.Settings.ClockFormat, i.Settings.DurationFormat, i.Settings.SongIcon },
        i.Rows.Select(r => new object?[] { r.Id, r.Key, r.Kind, r.Title, r.Artist, r.Seconds, r.PrepSeconds, r.Icon, r.Parts.Order(StringComparer.Ordinal).ToArray() }), // 並びが保存後の順序になる
        i.Deleted.Order(StringComparer.Ordinal).ToArray()
    }.Concat(i.Import is null ? [] : [new object?[] { "import", i.Import.Keys.Order(StringComparer.Ordinal).ToArray() }])
     .Concat(i.Releases is null ? [] : [new object?[] { "releases", i.Releases.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new object?[] { x.Key, x.Value.Reason, x.Value.Slots.OrderBy(y => y.SlotId, StringComparer.Ordinal).Select(y => new[] { y.SlotId, y.UserId }).ToArray() }).ToArray() }]).ToArray());

    // 通常セッションの再確認と、対象イベントへの権限（全体管理者または担当管理者）。非担当・不明は同じNotFound。
    async Task<(EventTimetableStatus Status, SessionEvent? Event)> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (EventTimetableStatus.Unauthorized, null);
        var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Include(x => x.Phases).Include(x => x.Admins).SingleOrDefaultAsync(ct);
        if (e is null || !user.IsAdmin && !e.Admins.Any(a => a.UserId == s.UserId)) return (EventTimetableStatus.NotFound, null);
        return (EventTimetableStatus.Ok, e);
    }

    async Task<Stored> LoadAsync(string eventId, CancellationToken ct)
    {
        var songs = await db.Songs.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).ToArrayAsync(ct);
        var parts = await db.TimeParts.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).ToArrayAsync(ct);
        var songIds = songs.Select(x => x.Id).ToArray();
        var slots = await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && songIds.Contains(x.SongId)).OrderBy(x => x.Id).ToArrayAsync(ct);
        var definitions = await db.EventPartDefinitions.AsNoTracking().Where(x => x.EventId == eventId).OrderBy(x => x.SortOrder).ThenBy(x => x.Id).ToArrayAsync(ct);
        return new(parts, songs, slots, definitions);
    }

    // 保存済みの状態が読取側（EventDetailReader）で判定できないものは、このAPIでは直さない（422）。
    static bool Readable(SessionEvent e, Stored s, DateTimeOffset now)
    {
        if (EventListReader.Effective(e, now) is null || EventListReader.Instant(e.ScheduledDate) is not { } scheduled) return false;
        if (e.DefaultPrepSeconds < 0 || e.ClockFormat is not ("seconds" or "minutes") || e.DurationFormat is not ("units" or "colon") || !TimetableCalculator.Icons.Contains(e.SongIcon)) return false;
        if (e.OpensAt is not null && (EventListReader.Instant(e.OpensAt) is not { } opening || opening > scheduled)) return false;
        if (e.PlannedEndAt is not null && (EventListReader.Instant(e.PlannedEndAt) is not { } end || end < scheduled)) return false;
        var songParts = s.Parts.Where(x => x.Kind == "Song").ToArray();
        return songParts.Length == s.Songs.Length && songParts.Select(x => x.SongId).Distinct().Count() == s.Songs.Length;
    }

    static IOrderedEnumerable<TimePart> Ordered(IEnumerable<TimePart> parts) => parts.OrderBy(p => p.SortOrder).ThenBy(p => p.Id);

    static EventTimetableState Build(SessionEvent e, Stored s)
    {
        var calculated = TimetableCalculator.Calculate(e, s.Parts, s.Songs); // ValidationException は呼び出し側で422
        var songs = s.Songs.ToDictionary(x => x.Id);
        var activeDefinitions = s.Definitions.Where(d => d.DeletedAt is null).Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var rows = Ordered(s.Parts).Select(p =>
        {
            if (p.Kind != "Song") return new TimetableRowState(p.Id, p.Kind, p.Name, "", p.DurationSeconds, null, null, []);
            var song = songs[p.SongId!];
            var parts = s.Slots.Where(x => x.SongId == song.Id && activeDefinitions.Contains(x.PartDefinitionId)).Select(x => new TimetablePartState(x.Id, x.PartDefinitionId, x.AssignedUserId is not null)).ToArray();
            return new TimetableRowState(p.Id, p.Kind, song.Title, song.Artist, song.PerformanceSeconds, song.PrepSeconds, p.Icon, parts);
        }).ToArray();
        string? Time(string? v) => v is null ? null : EventListReader.Instant(v) is { } t ? Utc(t) : null;
        var definitions = s.Definitions.Where(d => d.DeletedAt is null).Select(d => new TimetableDefinitionState(d.Id, d.Name, d.Category)).ToArray();
        var settings = new TimetableSettingsState(Time(e.PlannedEndAt), e.DefaultPrepSeconds, e.ClockFormat, e.DurationFormat, e.RoundStarts, e.SongIcon);
        return new(Utc(EventListReader.Instant(e.ScheduledDate)!.Value), Time(e.OpensAt), settings, rows, definitions, calculated, Version(e, s.Parts, s.Songs, s.Slots));
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<EventTimetableStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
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
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventTimetableStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventTimetableResult> ReadAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, e) = await AuthorizeCoreAsync(s, eventId, ct);
            if (status != EventTimetableStatus.Ok) return new(status);
            var stored = await LoadAsync(eventId, ct);
            if (!Readable(e!, stored, clock.GetUtcNow())) return new(EventTimetableStatus.Unprocessable);
            EventTimetableState state;
            try { state = Build(e!, stored); }
            catch (ValidationException) { return new(EventTimetableStatus.Unprocessable); }
            await snapshot.CommitAsync(ct);
            return new(EventTimetableStatus.Ok, state);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventTimetableStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventTimetableResult> SaveAsync(AccountPasskeySession s, string eventId, EventTimetableSaveInput input, CancellationToken ct)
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
                return new(EventTimetableStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    // 日時は、保存済みの原文が同じ時刻を表すならそのまま残す（秒・ミリ秒・offset表記の喪失を防ぐ）。違うときだけ固定幅のミリ秒UTCで保存する。
    static string? KeepOrFormat(string? stored, DateTimeOffset? value) =>
        value is not { } v ? null : stored is not null && EventListReader.Instant(stored) is { } t && t == v ? stored : ProfileQrService.Format(v);

    static Abort Invalid(string code) => new(new(EventTimetableStatus.Invalid, Code: code));
    static Abort Conflict(string code, string? current = null) => new(new(EventTimetableStatus.Conflict, CurrentVersion: current, Code: code));

    // 反映後の並びで、もとの相対順序を保っている最長の列（LIS）に入らない行を「移動した行」とする（削除・新規は数えない）。
    /// <summary>Detail：行の種類（曲／進行）ごとの追加・編集・削除の件数と、並べ替え・パート設定・基本設定の有無だけ。曲名・進行名・アーティスト・時間は入れない。</summary>
    static string? ChangeDetail(bool settingsChanged, IEnumerable<TimePart> added, IEnumerable<TimePart> deleted, IEnumerable<TimePart> edited, bool moved, int partChanges, int imported = 0, int released = 0)
    {
        var parts = new List<string>();
        if (imported > 0) parts.Add("取込" + imported + "件"); // 取り込んだ行の件数だけ（内容は入れない）
        foreach (var (kind, label) in new[] { ("Song", "曲"), ("Transition", "進行") })
        {
            var counts = new List<string>();
            var a = added.Count(p => p.Kind == kind); var e = edited.Count(p => p.Kind == kind); var d = deleted.Count(p => p.Kind == kind);
            if (a > 0) counts.Add("追加" + a);
            if (e > 0) counts.Add("編集" + e);
            if (d > 0) counts.Add("削除" + d);
            if (counts.Count > 0) parts.Add(label + " " + string.Join("・", counts));
        }
        if (released > 0) parts.Add("登録解除" + released + "枠"); // 登録者がいる曲の削除に伴う枠の解除（件数だけ。理由・氏名は入れない）
        if (moved) parts.Add("並べ替え");
        if (partChanges > 0) parts.Add("パートON/OFF変更" + partChanges + "曲");
        if (settingsChanged) parts.Add("基本設定変更");
        return parts.Count == 0 ? null : AuditDetailText.Summary(parts.ToArray());
    }

    static HashSet<string> Moved(IReadOnlyList<string> oldOrder, IReadOnlyList<string> newOrder)
    {
        var rank = oldOrder.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i, StringComparer.Ordinal);
        var seq = newOrder.Select(id => rank[id]).ToArray();
        var length = new int[seq.Length]; var previous = new int[seq.Length];
        var best = -1;
        for (var i = 0; i < seq.Length; i++)
        {
            length[i] = 1; previous[i] = -1;
            for (var j = 0; j < i; j++) if (seq[j] < seq[i] && length[j] + 1 > length[i]) { length[i] = length[j] + 1; previous[i] = j; }
            if (best < 0 || length[i] > length[best]) best = i;
        }
        var keep = new HashSet<int>();
        for (var i = best; i >= 0; i = previous[i]) keep.Add(i);
        return newOrder.Where((_, i) => !keep.Contains(i)).ToHashSet(StringComparer.Ordinal);
    }

    async Task<EventTimetableResult> SaveCoreAsync(AccountPasskeySession s, string eventId, EventTimetableSaveInput input, CancellationToken ct)
    {
        var (status, e) = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != EventTimetableStatus.Ok) throw new Abort(new(status));
        var now = clock.GetUtcNow();

        // 冪等再送：同じ（操作者, イベント, operationId）の記録があれば、要求の正規形が一致するときだけ現在の状態を返す。
        var prefix = KeyPrefix + H(s.UserId + "|" + eventId + "|" + input.OperationId) + ":";
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).ToListAsync(ct);
        previous = previous.Where(a => a.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        var stored = await LoadAsync(eventId, ct);
        if (previous.Count > 0)
        {
            if (!previous.Any(a => a == key || a.StartsWith(key + "#", StringComparison.Ordinal))) throw new Abort(new(EventTimetableStatus.Conflict, Code: "operationId"));
            try { return new(EventTimetableStatus.Ok, Build(e!, stored)); }
            catch (ValidationException) { throw new Abort(new(EventTimetableStatus.Unprocessable)); }
        }

        // ---- 当初計画の保護（WP20 PR⑤）：進行状態の行がある（記録・見積・承認が始まった）後はタイムテーブルを保存しない。冪等の再送より後・版の照合より先。
        // 行数・内容によらず常に拒否し、応答へ内容を含めない（BEGIN IMMEDIATE のトランザクション内で判定するので、記録との同時実行も直列化される）。
        if (await db.EventProgressStates.AsNoTracking().AnyAsync(x => x.EventId == eventId, ct)) throw Conflict("progressStarted");

        // ---- 取込資格（WP21 PR②）：import がある保存だけ。進行の開始より後・422／版の照合より先。BEGIN IMMEDIATE の中で判定するので、フェーズ変更などの書込みと直列化される。
        if (input.Import is not null && await EventImportEligibility.CheckAsync(db, e!, now, ct) is { } importReason)
            throw new Abort(new(EventTimetableStatus.Conflict, Code: "importNotAllowed", Reason: importReason));

        // ---- 保存済みの状態の検査（422）と版の照合（409）
        if (!Readable(e!, stored, now)) throw new Abort(new(EventTimetableStatus.Unprocessable));
        try { TimetableCalculator.Calculate(e!, stored.Parts, stored.Songs); }
        catch (ValidationException) { throw new Abort(new(EventTimetableStatus.Unprocessable)); }
        var currentVersion = Version(e!, stored.Parts, stored.Songs, stored.Slots);
        if (currentVersion != input.ExpectedVersion) throw Conflict("timetableVersion", currentVersion);

        // ---- 取込行の検査（400 import／import-duplicate）。keys は1〜300個・重複なし・本文の新規行のkeyだけ。取込行はPR①の規則（書式）と下の保存検査の両方を通す。
        if (input.Import is { } import)
        {
            var newKeys = input.Rows.Where(r => r.Key is not null).Select(r => r.Key!).ToHashSet(StringComparer.Ordinal);
            if (import.Keys.Length is < 1 or > EventTimetableEditRules.RowsMax || import.Keys.Distinct(StringComparer.Ordinal).Count() != import.Keys.Length ||
                import.Keys.Any(k => !newKeys.Contains(k))) throw Invalid("import");
            var importKeys = import.Keys.ToHashSet(StringComparer.Ordinal);
            var importRows = input.Rows.Where(r => r.Key is not null && importKeys.Contains(r.Key)).ToArray();
            if (importRows.Any(r => !EventTimetableImportRules.CleanText(r.Title) || !EventTimetableImportRules.CleanText(r.Artist) ||
                    r.Seconds < (r.Kind == "Song" ? 1 : 0) || r.Seconds > EventTimetableImportRules.SecondsMax || r.PrepSeconds is > EventTimetableImportRules.SecondsMax ||
                    r.Parts.Length > EventTimetableImportRules.PartsMax || r.Kind == "Transition" && (r.Artist.Length > 0 || r.PrepSeconds is not null || r.Parts.Length > 0)))
                throw Invalid("import");
            // 重複：残す既存行（反映後の値）と、他の取込行。曲＝曲名＋アーティスト、進行＝名前。
            string DupKey(TimetableRowInput r) => r.Kind == "Song" ? "Song:" + r.Title + "\0" + r.Artist : "Transition:" + r.Title;
            var seen = new HashSet<string>(input.Rows.Where(r => r.Id is not null).Select(DupKey), StringComparer.Ordinal);
            foreach (var r in importRows) if (!seen.Add(DupKey(r))) throw Invalid("import-duplicate");
        }

        // ---- 入力の検査（保存済みの状態との突き合わせ）。拒否では何も書かない。
        var scheduled = EventListReader.Instant(e!.ScheduledDate)!.Value;
        var settingsIn = input.Settings;
        if (settingsIn.PlannedEndAt is { } plannedEnd && plannedEnd < scheduled) throw Invalid("settings"); // 終了予定は開始以降（詳細読取が422にならないように）
        var live = stored.Parts.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var deletedSet = input.Deleted.ToHashSet(StringComparer.Ordinal);
        if (input.Deleted.Any(d => !live.ContainsKey(d))) throw Invalid("deleted"); // 不明・削除済み・他イベントの行は削除できない
        var existingInput = input.Rows.Where(r => r.Id is not null).ToDictionary(r => r.Id!, StringComparer.Ordinal);
        var newInput = input.Rows.Where(r => r.Key is not null).ToList();
        if (existingInput.Keys.Any(id => !live.ContainsKey(id) || deletedSet.Contains(id)) ||
            live.Keys.Any(id => !deletedSet.Contains(id) && !existingInput.ContainsKey(id))) throw Invalid("rows"); // 全件一覧の不一致（漏れ・不明・削除との重複）
        if (input.Rows.Length > EventTimetableEditRules.RowsMax) throw Invalid("rows");
        if (existingInput.Any(x => live[x.Key].Kind != x.Value.Kind)) throw Invalid("rows"); // 行の種類は変えられない
        var activeDefinitions = stored.Definitions.Where(d => d.DeletedAt is null).Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        if (input.Rows.Any(r => r.Parts.Any(p => !activeDefinitions.Contains(p)))) throw Invalid("parts"); // 不明・他イベント・削除済みの定義

        var songs = stored.Songs.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var slotsBySong = stored.Slots.GroupBy(x => x.SongId).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var oldOrder = Ordered(stored.Parts).Select(p => p.Id).Where(id => !deletedSet.Contains(id)).ToArray();
        var newOrderExisting = input.Rows.Where(r => r.Id is not null).Select(r => r.Id!).ToArray();
        var moved = Moved(oldOrder, newOrderExisting);
        var renumber = newInput.Count > 0 || input.Deleted.Length > 0 || moved.Count > 0;

        // 反映後の行（メモリ上）。新しいIDはサーバー生成。
        var newParts = new List<TimePart>(); var newSongs = new List<Song>(); var newSlots = new List<SongPart>();
        var editedParts = new List<(TimePart Stored, TimePart Next, Song? StoredSong, Song? NextSong)>();
        var projectedParts = new List<TimePart>(); var projectedSongs = new List<Song>();
        for (var i = 0; i < input.Rows.Length; i++)
        {
            var r = input.Rows[i];
            if (r.Id is null)
            {
                var partId = Guid.NewGuid().ToString(); var songId = r.Kind == "Song" ? Guid.NewGuid().ToString() : null;
                var part = new TimePart { Id = partId, EventId = eventId, Kind = r.Kind, SongId = songId, Name = r.Kind == "Song" ? "" : r.Title, DurationSeconds = r.Kind == "Song" ? 0 : r.Seconds, Icon = r.Icon, SortOrder = i };
                newParts.Add(part); projectedParts.Add(part);
                if (songId is not null)
                {
                    var song = new Song { Id = songId, EventId = eventId, Title = r.Title, Artist = r.Artist, PerformanceSeconds = r.Seconds, PrepSeconds = r.PrepSeconds, SortOrder = i };
                    newSongs.Add(song); projectedSongs.Add(song);
                    newSlots.AddRange(r.Parts.Select(d => new SongPart { Id = Guid.NewGuid().ToString(), EventId = eventId, SongId = songId, PartDefinitionId = d }));
                }
                continue;
            }
            var p = live[r.Id];
            var sort = renumber ? i : p.SortOrder;
            var nextPart = new TimePart { Id = p.Id, EventId = p.EventId, Kind = p.Kind, SongId = p.SongId, Name = p.Name, DurationSeconds = p.DurationSeconds, Icon = p.Icon, SortOrder = sort };
            Song? storedSong = null, nextSong = null;
            if (p.Kind == "Song")
            {
                storedSong = songs[p.SongId!];
                nextPart.Icon = r.Icon;
                nextSong = new Song { Id = storedSong.Id, EventId = storedSong.EventId, Title = r.Title, Artist = r.Artist, PerformanceSeconds = r.Seconds, PrepSeconds = r.PrepSeconds, SortOrder = renumber ? i : storedSong.SortOrder };
                projectedSongs.Add(nextSong);
            }
            else { nextPart.Name = r.Title; nextPart.DurationSeconds = r.Seconds; }
            projectedParts.Add(nextPart);
            editedParts.Add((p, nextPart, storedSong, nextSong));
        }
        var shadow = new SessionEvent
        {
            Id = e.Id, ScheduledDate = e.ScheduledDate, OpensAt = e.OpensAt, DefaultPrepSeconds = settingsIn.DefaultPrepSeconds, RoundStarts = settingsIn.RoundStarts,
            ClockFormat = settingsIn.ClockFormat, DurationFormat = settingsIn.DurationFormat, SongIcon = settingsIn.SongIcon, PlannedEndAt = KeepOrFormat(e.PlannedEndAt, settingsIn.PlannedEndAt)
        };
        try { TimetableCalculator.Calculate(shadow, projectedParts, projectedSongs); } // 反映後の状態が計算できなければ拒否（終了予定の超過＝overrun は拒否しない）
        catch (ValidationException) { throw Invalid("timetable"); }

        // ---- 登録済みの保護（409）：登録者がいる曲は、理由つきの解除（releases）が付いているときだけ削除できる。登録者がいるパートはOFFにできない。
        // releases は削除する曲（種類が曲）だけに付けられる。登録者の集合が画面（releases の枠と登録者）と少しでも違えば全件拒否（409 assignmentChanged）。
        var releases = input.Releases ?? new Dictionary<string, TimetableRelease>();
        if (releases.Keys.Any(id => live[id].Kind != "Song")) throw Invalid("releases");
        var releaseBatches = new List<ReleaseBatch>();
        foreach (var id in input.Deleted)
        {
            if (live[id].Kind != "Song") continue;
            var assigned = (slotsBySong.GetValueOrDefault(live[id].SongId!) ?? []).Where(x => x.AssignedUserId is not null).ToArray();
            if (!releases.TryGetValue(id, out var release))
            {
                if (assigned.Length > 0) throw Conflict("registered-song");
                continue;
            }
            if (assigned.Any(x => !activeDefinitions.Contains(x.PartDefinitionId))) throw Conflict("assignmentChanged"); // 削除済みの定義を指す枠の登録者は画面に出ない＝画面と一致できない
            if (assigned.Length != release.Slots.Length || release.Slots.Any(x => assigned.All(y => y.Id != x.SlotId || y.AssignedUserId != x.UserId))) throw Conflict("assignmentChanged");
            releaseBatches.Add(new ReleaseBatch(release.Reason, release.Slots, []));
        }
        var partChanges = new List<(TimePart Part, string SongId, SongPart[] Remove, string[] Add)>();
        foreach (var (p, _, storedSong, _) in editedParts)
        {
            if (storedSong is null) continue;
            var wanted = existingInput[p.Id].Parts.ToHashSet(StringComparer.Ordinal);
            var slots = slotsBySong.GetValueOrDefault(storedSong.Id) ?? [];
            var remove = slots.Where(x => activeDefinitions.Contains(x.PartDefinitionId) && !wanted.Contains(x.PartDefinitionId)).ToArray(); // 削除済みの定義を指す枠はそのまま残す
            var add = wanted.Where(d => slots.All(x => x.PartDefinitionId != d)).OrderBy(d => d, StringComparer.Ordinal).ToArray(); // 既に枠があるONは何も変えない（重複枠も統合しない）
            if (remove.Any(x => x.AssignedUserId is not null)) throw Conflict("registered-part");
            if (remove.Length > 0 || add.Length > 0) partChanges.Add((p, storedSong.Id, remove, add));
        }

        // ---- 反映。更新は全て条件付きで、行数を確認する。イベントの行版は更新しない。
        var plannedStored = KeepOrFormat(e.PlannedEndAt, settingsIn.PlannedEndAt);
        // 操作履歴の状態データ（基本設定）。値は設定値だけ。
        var settingsBefore = AuditState.Build(("準備時間の既定（秒）", e.DefaultPrepSeconds), ("開始時刻の丸め", e.RoundStarts), ("時計の形式", e.ClockFormat), ("時間の形式", e.DurationFormat), ("曲のアイコン", e.SongIcon), ("終了予定", e.PlannedEndAt));
        var settingsAfter = AuditState.Build(("準備時間の既定（秒）", settingsIn.DefaultPrepSeconds), ("開始時刻の丸め", settingsIn.RoundStarts), ("時計の形式", settingsIn.ClockFormat), ("時間の形式", settingsIn.DurationFormat), ("曲のアイコン", settingsIn.SongIcon), ("終了予定", plannedStored));
        var settingsChanged = e.DefaultPrepSeconds != settingsIn.DefaultPrepSeconds || e.RoundStarts != settingsIn.RoundStarts || e.ClockFormat != settingsIn.ClockFormat ||
            e.DurationFormat != settingsIn.DurationFormat || e.SongIcon != settingsIn.SongIcon || e.PlannedEndAt != plannedStored;
        if (settingsChanged &&
            await db.SessionEvents.Where(x => x.Id == eventId).ExecuteUpdateAsync(u => u.SetProperty(x => x.DefaultPrepSeconds, settingsIn.DefaultPrepSeconds)
                .SetProperty(x => x.RoundStarts, settingsIn.RoundStarts).SetProperty(x => x.ClockFormat, settingsIn.ClockFormat)
                .SetProperty(x => x.DurationFormat, settingsIn.DurationFormat).SetProperty(x => x.SongIcon, settingsIn.SongIcon).SetProperty(x => x.PlannedEndAt, plannedStored), ct) != 1)
            throw new Abort(new(EventTimetableStatus.Failed));

        // 登録者がいる曲の削除：先に当該曲の全パート枠を解除する（解除と同じ条件付き更新・操作記録・解除メール・参加状態・監査。共有の <see cref="EventReleaseService.ApplyAsync"/>）。
        // 解除に失敗（行数不一致など）すれば全体を巻き戻す。操作記録の接頭辞はこの保存の操作番号から決まり、同じ要求の再送は上の冪等照合で先に返る。
        var releasedSlots = 0;
        if (releaseBatches.Count > 0)
        {
            var phase = EventListReader.Effective(e, now);
            if (phase is null) throw new Abort(new(EventTimetableStatus.Unprocessable));
            var releaseInput = new EventReleaseInput(input.OperationId, releaseBatches.ToArray());
            var slotOutcome = releaseBatches.SelectMany(b => b.Slots).ToDictionary(x => x.SlotId, _ => "released", StringComparer.Ordinal);
            var songOf = stored.Slots.Where(x => slotOutcome.ContainsKey(x.Id)).ToDictionary(x => x.Id, x => x.SongId, StringComparer.Ordinal);
            var applied = await EventReleaseService.ApplyAsync(db, protection, e, phase, s.UserId, EventReleaseService.Prefix(s.UserId, eventId, "timetable:" + input.OperationId), H(Canonical(input)), now,
                releaseInput, slotOutcome, new Dictionary<string, string>(StringComparer.Ordinal), songOf, "曲の削除に伴う枠の解除", ct);
            if (applied.Status == EventReleaseStatus.Conflict) throw Conflict("assignmentChanged");
            if (applied.Status != EventReleaseStatus.Ok) throw new Abort(new(EventTimetableStatus.Failed));
            releasedSlots = slotOutcome.Count;
        }

        var deletedAt = ProfileQrService.Format(now);
        foreach (var id in input.Deleted)
        {
            var p = live[id];
            if (await db.TimeParts.Where(x => x.Id == id && x.EventId == eventId && x.DeletedAt == null).ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, deletedAt), ct) != 1)
                throw new Abort(new(EventTimetableStatus.Failed));
            if (p.SongId is not null && await db.Songs.Where(x => x.Id == p.SongId && x.EventId == eventId && x.DeletedAt == null).ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, deletedAt), ct) != 1)
                throw new Abort(new(EventTimetableStatus.Failed));
        }

        var edited = new List<string>();
        foreach (var (p, next, storedSong, nextSong) in editedParts)
        {
            var contentChanged = storedSong is null
                ? next.Name != p.Name || next.DurationSeconds != p.DurationSeconds
                : next.Icon != p.Icon || nextSong!.Title != storedSong.Title || nextSong.Artist != storedSong.Artist || nextSong.PerformanceSeconds != storedSong.PerformanceSeconds || nextSong.PrepSeconds != storedSong.PrepSeconds;
            if (contentChanged) edited.Add(p.Id);
            if (contentChanged || next.SortOrder != p.SortOrder)
                if (await db.TimeParts.Where(x => x.Id == p.Id && x.EventId == eventId && x.DeletedAt == null)
                        .ExecuteUpdateAsync(u => u.SetProperty(x => x.Name, next.Name).SetProperty(x => x.DurationSeconds, next.DurationSeconds).SetProperty(x => x.Icon, next.Icon).SetProperty(x => x.SortOrder, next.SortOrder), ct) != 1)
                    throw new Abort(new(EventTimetableStatus.Failed));
            if (storedSong is not null && nextSong is not null &&
                (nextSong.Title != storedSong.Title || nextSong.Artist != storedSong.Artist || nextSong.PerformanceSeconds != storedSong.PerformanceSeconds || nextSong.PrepSeconds != storedSong.PrepSeconds || nextSong.SortOrder != storedSong.SortOrder) &&
                await db.Songs.Where(x => x.Id == storedSong.Id && x.EventId == eventId && x.DeletedAt == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.Title, nextSong.Title).SetProperty(x => x.Artist, nextSong.Artist).SetProperty(x => x.PerformanceSeconds, nextSong.PerformanceSeconds)
                        .SetProperty(x => x.PrepSeconds, nextSong.PrepSeconds).SetProperty(x => x.SortOrder, nextSong.SortOrder), ct) != 1)
                throw new Abort(new(EventTimetableStatus.Failed));
        }

        // パートのON/OFF：OFFは未登録の枠だけを AssignedUserId IS NULL 条件付きで削除し、消せた行数が想定と違えば409。
        foreach (var (part, songId, remove, add) in partChanges)
        {
            foreach (var slot in remove)
                if (await db.SongParts.Where(x => x.Id == slot.Id && x.EventId == eventId && x.SongId == songId && x.AssignedUserId == null).ExecuteDeleteAsync(ct) != 1)
                    throw Conflict("registered-part");
            newSlots.AddRange(add.Select(d => new SongPart { Id = Guid.NewGuid().ToString(), EventId = eventId, SongId = songId, PartDefinitionId = d }));
        }
        var added = newSongs.Count + newParts.Count + newSlots.Count;
        if (added > 0)
        {
            db.Songs.AddRange(newSongs); db.TimeParts.AddRange(newParts); db.SongParts.AddRange(newSlots);
            if (await db.SaveChangesAsync(ct) != added) throw new Abort(new(EventTimetableStatus.Failed));
            db.ChangeTracker.Clear();
        }

        // ---- 監査：操作の事実（イベントIDまたは行ID）と、先頭の行にだけサーバーが組み立てた件数・種別の要約（Detail。N04）。曲名・進行名・時間は書かない。同じコミット。変更が無い保存は書かない。
        var actions = new List<(string Action, string EntityId)>();
        // 進行の部分（曲・進行・休憩など）の状態：名前・種別・時間。追加は操作前なし、削除は操作後なし。
        static string? PartState(TimePart p) => AuditState.Build(("名前", p.Name), ("種別", p.Kind), ("時間（秒）", p.DurationSeconds), ("アイコン", p.Icon));
        var beforeOf = new Dictionary<string, string?>(StringComparer.Ordinal); var afterOf = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var x in editedParts) { beforeOf[x.Stored.Id] = PartState(x.Stored); afterOf[x.Stored.Id] = PartState(x.Next); }
        foreach (var p in newParts) afterOf[p.Id] = PartState(p);
        foreach (var id in input.Deleted) beforeOf[id] = PartState(live[id]);
        if (settingsChanged) actions.Add((SettingsAction, eventId));
        actions.AddRange(newParts.Select(p => (AddedAction, p.Id)));
        actions.AddRange(edited.Select(id => (EditedAction, id)));
        actions.AddRange(input.Rows.Where(r => r.Id is not null && moved.Contains(r.Id)).Select(r => (MovedAction, r.Id!)));
        actions.AddRange(input.Deleted.Select(id => (DeletedAction, id)));
        actions.AddRange(partChanges.Select(c => (PartsAction, c.Part.Id)));
        if (input.Import is not null) actions.Add((ImportedAction, eventId)); // 取込の事実。件数は先頭行のDetailへ（内容は書かない）
        var at = now.ToUnixTimeSeconds();
        var detail = ChangeDetail(settingsChanged, newParts, input.Deleted.Select(id => live[id]), editedParts.Where(x => edited.Contains(x.Stored.Id)).Select(x => x.Stored), moved.Count > 0, partChanges.Count, input.Import?.Keys.Length ?? 0, releasedSlots);
        for (var i = 0; i < actions.Count; i++)
        {
            var stateless = actions[i].Action is MovedAction or PartsAction or ImportedAction; // 並べ替え・パート変更・取込は状態データなし
            var isSettings = actions[i].Action == SettingsAction;
            var stateBefore = isSettings ? settingsBefore : stateless ? null : beforeOf.GetValueOrDefault(actions[i].EntityId);
            var stateAfter = isSettings ? settingsAfter : stateless ? null : afterOf.GetValueOrDefault(actions[i].EntityId);
            db.Audits.Add(new Audit { Id = i == 0 ? key : key + "#" + i, ActorId = s.UserId, Action = actions[i].Action, EntityId = actions[i].EntityId, Detail = i == 0 ? detail : null, BeforeState = stateBefore, AfterState = stateAfter, At = at });
        }
        if (actions.Count > 0 && await db.SaveChangesAsync(ct) != actions.Count) throw new Abort(new(EventTimetableStatus.Failed));
        db.ChangeTracker.Clear();

        var saved = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Include(x => x.Phases).SingleAsync(ct);
        try { return new(EventTimetableStatus.Ok, Build(saved, await LoadAsync(eventId, ct))); }
        catch (ValidationException) { throw new Abort(new(EventTimetableStatus.Failed)); }
    }
}
