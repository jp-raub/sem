using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum EventAdminStatus { Ok, Unauthorized, Forbidden, Conflict, Invalid, Failed }

public sealed record AddedPartInput(string Name, string Category);
/// <summary>検証・正規化済みの作成入力。日時は固定幅のUTC文字列、文字列はtrim済み。</summary>
public sealed record EventCreationInput(string OperationId, string Title, string ScheduledDate, string? OpensAt, string Location,
    long PresetVersion, string[] PresetIds, AddedPartInput[] AddedParts);
public sealed record PresetChoice(string Id, string Name, string Category);
public sealed record EventCreationEditor(long Version, PresetChoice[] Presets);
public sealed record EventCreationEditorResult(EventAdminStatus Status, EventCreationEditor? Editor = null);
public sealed record EventCreationResult(EventAdminStatus Status, string? EventId = null, string? Code = null);

public sealed class EventCreationInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// イベント作成の入力検査（WP09 PR①）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 長さの上限（題名・場所200字、パート名40字、パート合計50件）は暫定値。場所は空文字を許す（採用mockの作成モーダルに場所の入力欄が無いため）。
/// </summary>
public static class EventCreationRules
{
    public const int TitleMax = 200, LocationMax = 200, PartNameMax = 40, PartsMax = 50;
    static readonly string[] Fields = ["operationId", "title", "scheduledDate", "opensAt", "location", "presetVersion", "presetIds", "addedParts"];
    static readonly DateTimeOffset Earliest = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), Latest = new(2101, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>パート名の正規化（保存済みの <c>NormalizedName</c> と同じ大文字化）。</summary>
    public static string Normalize(string name) => name.ToUpperInvariant();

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

    static string Text(JsonElement e, string code, int min, int max)
    {
        if (e.ValueKind != JsonValueKind.String) throw new EventCreationInputException(code);
        var s = e.GetString()!.Trim();
        if (s.Length < min || s.Length > max || !Clean(s)) throw new EventCreationInputException(code);
        return s;
    }

    static DateTimeOffset Instant(JsonElement e, string code)
    {
        if (e.ValueKind != JsonValueKind.String) throw new EventCreationInputException(code);
        // 明示offset付きだけを受ける（EventListReader.Instant と同じ形式）。2000〜2100年（UTC）に限る。
        var t = EventListReader.Instant(e.GetString());
        if (t is not { } v || v < Earliest || v >= Latest) throw new EventCreationInputException(code);
        return v;
    }

    public static EventCreationInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new EventCreationInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new EventCreationInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;

        var op = P("operationId");
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new EventCreationInputException("operationId");
        var title = Text(P("title"), "title", 1, TitleMax);
        var scheduled = Instant(P("scheduledDate"), "scheduledDate");
        DateTimeOffset? opens = P("opensAt").ValueKind == JsonValueKind.Null ? null : Instant(P("opensAt"), "opensAt");
        if (opens is { } o && o > scheduled) throw new EventCreationInputException("opensAt");
        // 場所：採用mockの作成モーダルには場所の入力欄が無く（概要編集で後から入力する）、空文字を許す。入力があれば200字まで。
        var location = Text(P("location"), "location", 0, LocationMax);
        var version = P("presetVersion");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var presetVersion) || presetVersion is < 0 or > (1L << 53))
            throw new EventCreationInputException("presetVersion");

        var ids = P("presetIds");
        if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() > PartsMax) throw new EventCreationInputException("presetIds");
        var presetIds = new List<string>();
        foreach (var id in ids.EnumerateArray())
        {
            if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: >= 1 and <= 64 } s || !Clean(s)) throw new EventCreationInputException("presetIds");
            presetIds.Add(s);
        }
        if (presetIds.Distinct(StringComparer.Ordinal).Count() != presetIds.Count) throw new EventCreationInputException("presetIds");

        var added = P("addedParts");
        if (added.ValueKind != JsonValueKind.Array || added.GetArrayLength() > PartsMax) throw new EventCreationInputException("addedParts");
        var addedParts = new List<AddedPartInput>();
        foreach (var part in added.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object) throw new EventCreationInputException("addedParts");
            var fields = part.EnumerateObject().ToArray();
            if (fields.Length != 2 || fields.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != 2 || !fields.Any(f => f.Name == "name") || !fields.Any(f => f.Name == "category"))
                throw new EventCreationInputException("addedParts");
            var nameElement = fields.Single(f => f.Name == "name").Value; var categoryElement = fields.Single(f => f.Name == "category").Value;
            if (nameElement.ValueKind != JsonValueKind.String || categoryElement.ValueKind != JsonValueKind.String) throw new EventCreationInputException("addedParts");
            var name = nameElement.GetString()!.Trim();
            // mockのsafeName：1〜40文字で < > & 引用符 | 改行を含まない。
            if (name.Length is < 1 or > PartNameMax || !Clean(name) || name.IndexOfAny(['<', '>', '&', '"', '\'', '|', '\r', '\n']) >= 0) throw new EventCreationInputException("addedParts");
            var category = categoryElement.GetString();
            if (category is not ("Sing" or "Play")) throw new EventCreationInputException("addedParts");
            addedParts.Add(new AddedPartInput(name, category));
        }
        if (addedParts.Select(p => Normalize(p.Name)).Distinct(StringComparer.Ordinal).Count() != addedParts.Count) throw new EventCreationInputException("addedParts");
        if (presetIds.Count + addedParts.Count > PartsMax) throw new EventCreationInputException("addedParts");

        return new EventCreationInput(opGuid.ToString("D"), title, ProfileQrService.Format(scheduled), opens is { } ov ? ProfileQrService.Format(ov) : null, location,
            presetVersion, presetIds.ToArray(), addedParts.ToArray());
    }
}

/// <summary>
/// 全体管理者によるイベント作成（WP09 PR①）。権限は毎回DBの <c>Users.IsAdmin</c> で確認し、claimを信用しない。
/// 作成は BEGIN IMMEDIATE の1トランザクション：セッション再確認 → 全体管理者の再確認 → 冪等再送の照合 → プリセット版照合 →
/// <c>SessionEvents</c>・<c>Phases</c>（Hidden・View）・<c>EventPartDefinitions</c>・<c>Audits</c> を同じコミットで追加（途中失敗は全体を巻き戻す）。
/// イベントIDはサーバーが生成し、クライアントの指定を受けない。担当管理者・テーマ・ヘッダー画像・各種状態行は作らない。
/// 冪等性（migrationなし）：<c>Audits.Id = "evc:" + H(actor|operationId) + ":" + H(要求の正規形)</c>。同じ接頭辞が既にあれば、
/// 正規形も一致なら元のイベントIDを返し（再送）、違えば409。Auditsへ題名・場所は書かない。
/// </summary>
public sealed class EventCreationService(ApplicationDbContext db, TimeProvider clock)
{
    public const string AuditAction = "EventCreated";
    const string KeyPrefix = "evc:";

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static string OperationPrefix(string actor, string operationId) => KeyPrefix + H(actor + "|" + operationId) + ":";
    /// <summary>要求の正規形（プリセットは集合として扱うため整列、追加パートは順序・正規化名で固定）。</summary>
    static string Canonical(EventCreationInput i) => JsonSerializer.Serialize(new object?[]
    {
        i.Title, i.ScheduledDate, i.OpensAt, i.Location, i.PresetVersion, i.PresetIds.Order(StringComparer.Ordinal).ToArray(),
        i.AddedParts.Select(p => new[] { EventCreationRules.Normalize(p.Name), p.Name, p.Category }).ToArray()
    });

    sealed class Abort(EventCreationResult result) : Exception { public EventCreationResult Result { get; } = result; }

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
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventCreationEditorResult> EditorAsync(AccountPasskeySession s, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var status = await AuthorizeCoreAsync(s, ct);
            if (status != EventAdminStatus.Ok) return new(status);
            // 版とプリセットを同じsnapshotから読む。
            var version = await db.PartPresetStates.AsNoTracking().Where(x => x.Id == 1).Select(x => (long?)x.RowVersion).SingleOrDefaultAsync(ct) ?? 0;
            var presets = (await db.PartPresets.AsNoTracking().Where(p => p.DeletedAt == null).OrderBy(p => p.SortOrder).ThenBy(p => p.Id).ToListAsync(ct))
                .Select(p => new PresetChoice(p.Id, p.Name, p.Category)).ToArray();
            await snapshot.CommitAsync(ct);
            return new(EventAdminStatus.Ok, new EventCreationEditor(version, presets));
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventAdminStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventCreationResult> CreateAsync(AccountPasskeySession s, EventCreationInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、冪等照合・版照合と追加の間に他の作成が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await CreateCoreAsync(s, input, ct);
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

    async Task<EventCreationResult> CreateCoreAsync(AccountPasskeySession s, EventCreationInput input, CancellationToken ct)
    {
        var auth = await AuthorizeCoreAsync(s, ct);
        if (auth != EventAdminStatus.Ok) throw new Abort(new(auth));

        // 冪等再送：同じ（操作者, operationId）の記録があれば、要求の正規形が一致するときだけ元のイベントIDを返す。
        var prefix = OperationPrefix(s.UserId, input.OperationId);
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => new { a.Id, a.EntityId }).ToListAsync(ct);
        previous = previous.Where(a => a.Id.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            if (previous.Any(a => a.Id == key)) return new(EventAdminStatus.Ok, previous.First(a => a.Id == key).EntityId);
            throw new Abort(new(EventAdminStatus.Conflict, Code: "operationId"));
        }

        var version = await db.PartPresetStates.AsNoTracking().Where(x => x.Id == 1).Select(x => (long?)x.RowVersion).SingleOrDefaultAsync(ct) ?? 0;
        if (version != input.PresetVersion) throw new Abort(new(EventAdminStatus.Conflict, Code: "presetVersion"));
        var active = await db.PartPresets.AsNoTracking().Where(p => p.DeletedAt == null).ToListAsync(ct);
        var chosen = new List<PartPreset>();
        foreach (var id in input.PresetIds)
        {
            var preset = active.SingleOrDefault(p => p.Id == id);
            if (preset is null) throw new Abort(new(EventAdminStatus.Invalid, Code: "presetIds"));
            chosen.Add(preset);
        }
        chosen = chosen.OrderBy(p => p.SortOrder).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        // コピー元と追加パートの正規化名の重複はイベントごとの一意索引に違反するため、保存前に拒否する。
        var names = chosen.Select(p => p.NormalizedName).Concat(input.AddedParts.Select(p => EventCreationRules.Normalize(p.Name))).ToArray();
        if (names.Length != names.Distinct(StringComparer.Ordinal).Count() || names.Length > EventCreationRules.PartsMax) throw new Abort(new(EventAdminStatus.Invalid, Code: "addedParts"));

        // イベントプリセット（フェーズ・タイムテーブル・設問）：同じトランザクションの現在値をコピーする。作成後のプリセット変更は、このイベントへ波及しない。
        var presetContent = await EventPresetService.LoadAsync(db, ct);
        var timetablePreset = presetContent.Timetable;
        var now = clock.GetUtcNow();
        var eventId = Guid.NewGuid().ToString();
        var created = new SessionEvent
        {
            Id = eventId, Title = input.Title, Location = input.Location, ScheduledDate = input.ScheduledDate, OpensAt = input.OpensAt,
            DefaultPrepSeconds = timetablePreset.DefaultPrepSeconds, RoundStarts = timetablePreset.RoundStarts, ClockFormat = timetablePreset.ClockFormat,
            DurationFormat = timetablePreset.DurationFormat, SongIcon = timetablePreset.SongIcon,
            PhaseKind = "Hidden", ManualPhaseOverride = false, ImportHistoryKnown = true, HasEverRegistrationPhase = false,
            CreatedAt = ProfileQrService.Format(now), RowVersion = 1,
            Phases =
            [
                new EventPhase { Id = eventId + ":hidden", EventId = eventId, Kind = "Hidden", Name = "非表示", MaxPicks = 0, IsActive = true, SortOrder = 0 },
                new EventPhase { Id = eventId + ":view", EventId = eventId, Kind = "View", Name = "閲覧", MaxPicks = 0, IsActive = false, SortOrder = 1 },
                .. presetContent.Phases.Select((p, i) => new EventPhase { Id = eventId + ":" + Guid.NewGuid().ToString("N"), EventId = eventId, Kind = "Custom", Name = p.Name, MaxPicks = p.MaxPicks, IsActive = false, SortOrder = 2 + i })
            ]
        };
        db.SessionEvents.Add(created);
        db.EventPhaseNotices.Add(EventPhaseNotices.ForNew(eventId, now.ToUnixTimeSeconds())); // フェーズの変更通知の基準（非表示・未公開）。ワーカーが見る前に公開しても「公開」が抜けない
        var order = 0;
        foreach (var p in chosen)
            db.EventPartDefinitions.Add(new EventPartDefinition { Id = Guid.NewGuid().ToString(), EventId = eventId, SourcePresetId = p.Id, Name = p.Name, NormalizedName = p.NormalizedName, Category = p.Category, SortOrder = order++ });
        foreach (var p in input.AddedParts)
            db.EventPartDefinitions.Add(new EventPartDefinition { Id = Guid.NewGuid().ToString(), EventId = eventId, SourcePresetId = null, Name = p.Name, NormalizedName = EventCreationRules.Normalize(p.Name), Category = p.Category, SortOrder = order++ });
        // 監査：作成したという事実と、Detail＝タイトル（制御文字を除き40字）だけ（N04。場所・日付・パート名は書かない）。IDは冪等キーを兼ねる。同じコミット。
        var createdState = AuditState.Build(("イベント名", input.Title), ("開催日", input.ScheduledDate), ("演奏パート数", chosen.Count() + input.AddedParts.Length));
        db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = AuditAction, EntityId = eventId, Detail = AuditDetailText.Summary("イベント作成：" + AuditDetailText.Name(input.Title)), At = now.ToUnixTimeSeconds(), AfterState = createdState });
        // 通知の既定のコピー（T65）：作成時点で有効・メール確認済みの全員へ、本人の既定（行がなければ組込みの既定）を、このイベントの「あなたへの通知」の行として同じ保存で足す。
        // 新方式のイベント＝行が1つ以上あるイベント。作成者（有効・メール確認済みの全体管理者）が必ず含まれるので、新しいイベントには必ず1行以上できる。作成済みのイベントには行を作らない。
        var recipients = await db.Users.AsNoTracking().Where(u => u.Enabled && u.EmailConfirmed).Select(u => u.Id).ToListAsync(ct);
        var defaults = (await db.Set<UserEventNotificationDefault>().AsNoTracking().ToListAsync(ct)).ToDictionary(d => d.UserId, NotificationSettingsService.Flags);
        var copiedAt = now.ToUnixTimeSeconds();
        foreach (var userId in recipients)
            db.Set<EventNotificationSetting>().Add(NotificationSettingsService.New(eventId, userId, defaults.TryGetValue(userId, out var f) ? f : NotificationDefaults.Value, copiedAt));
        var questionOrder = 0;
        foreach (var q in presetContent.Questions)
            db.EventQuestions.Add(new EventQuestion { Id = Guid.NewGuid().ToString(), EventId = eventId, Text = q.Text, Type = q.Type, Required = q.Required, Disabled = false, Public = q.Public, PublicText = q.PublicText, SortOrder = questionOrder++ });
        var checkinCopied = await CheckinItemService.CopyPresetAsync(db, eventId, ct); // チェックイン項目の既定値の複写（作成後のプリセットの変更は作成済みのイベントへ及ばない）
        var expected = 2 + created.Phases.Count + order + questionOrder + 1 + recipients.Count + checkinCopied;
        if (await db.SaveChangesAsync(ct) != expected) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        return new(EventAdminStatus.Ok, eventId);
    }
}
