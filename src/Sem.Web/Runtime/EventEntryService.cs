using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum EventEntryStatus { Ok, Unauthorized, NotFound, Conflict, Unprocessable, Failed }

/// <summary>検証済みの演奏登録入力。<c>SlotIds</c> は要求の並びのまま（重複なし）。</summary>
public sealed record EventEntryInput(string OperationId, string PhaseId, string[] SlotIds);

public sealed record EventEntrySlotResult(string SlotId, string Status);

/// <summary>
/// 登録の結果。<c>Code</c> は409の固定語（operationId／phaseChanged／phaseClosed／pickLimit／compatibility／capacity）。
/// 付随値は該当するコードのときだけ入る（現在のフェーズID・曲数・兼務違反の曲ID）。
/// </summary>
public sealed record EventEntryResult(EventEntryStatus Status, EventEntrySlotResult[]? Results = null, int OwnPhaseSongs = 0, int MaxPicks = 0, bool SpectatorConverted = false,
    string? Code = null, string? CurrentPhaseId = null, int? CurrentSongs = null, int? RequestedSongs = null, string[]? SongIds = null);

public sealed class EventEntryInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>演奏登録の入力検査（WP15 PR①）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。</summary>
public static class EventEntryRules
{
    public const int SlotMax = 100, IdMax = 128;
    static readonly string[] Fields = ["operationId", "phaseId", "slotIds"];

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

    // 孤立サロゲートの文字列は GetString が例外になるため、項目別の拒否（null）へ写す。
    static string? Text(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.String) return null;
        try { return e.GetString(); } catch (InvalidOperationException) { return null; }
    }

    public static EventEntryInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new EventEntryInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new EventEntryInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;

        var op = P("operationId");
        if (Text(op) is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new EventEntryInputException("operationId");
        var phase = P("phaseId");
        if (Text(phase) is not { Length: >= 1 and <= IdMax } phaseText || !Clean(phaseText))
            throw new EventEntryInputException("phaseId");
        var ids = P("slotIds");
        if (ids.ValueKind != JsonValueKind.Array) throw new EventEntryInputException("slotIds");
        var length = ids.GetArrayLength();
        if (length is < 1 or > SlotMax) throw new EventEntryInputException("count");
        var slots = new List<string>();
        foreach (var e in ids.EnumerateArray())
        {
            if (Text(e) is not { Length: >= 1 and <= IdMax } s || !Clean(s)) throw new EventEntryInputException("slotIds");
            slots.Add(s);
        }
        if (slots.Distinct(StringComparer.Ordinal).Count() != slots.Count) throw new EventEntryInputException("slotIds");
        return new EventEntryInput(opGuid.ToString("D"), phaseText, slots.ToArray());
    }
}

/// <summary>
/// 通常セッションの本人による演奏登録（WP15 PR①。空き枠を複数選んで一括登録）。権限は毎回DBで確認し、claimを信用しない。
/// 登録は BEGIN IMMEDIATE の1トランザクション：本人の再確認 → イベント・閲覧権限 → 冪等照合 → フェーズ照合 → 枠の分類 → 兼務 → 人数上限 → 曲数上限 →
/// <c>SongParts</c> の条件付き更新（<c>AssignedUserId IS NULL</c>・行数確認）→ 観覧の解除 → 参加状態 → 操作記録 → Audits → コミット。途中失敗は全体を巻き戻す。
/// 曲数超過・兼務違反・人数上限は全件拒否（何も書かない）。他者が先に確保した枠・既に本人の枠・存在しない枠は項目別の結果として部分成功にする。
/// 解除・変更は作らない（本人の自己解除APIは無い。管理者の解除はWP16）。通知（BusinessNotifications）は書かない。
/// 冪等性（migrationなし）：<c>RegistrationOperations.Id = "reg:" + H(actor|eventId|operationId)</c>・<c>RequestHash = H(phaseId＋ソート済みslotIds)</c>。
/// 全件拒否・成功0件は記録しない（再送しても同じ判定を再度行うだけで、何も書かない）。
/// </summary>
public sealed class EventEntryService(ApplicationDbContext db, TimeProvider clock)
{
    public const string RegisteredAction = "SongPartRegistered", ConvertedAction = "SpectatorConverted";
    const string KeyPrefix = "reg:", Registered = "registered", Taken = "taken", Already = "already", Unavailable = "unavailable";

    sealed class Abort(EventEntryResult result) : Exception { public EventEntryResult Result { get; } = result; }

    static readonly JsonSerializerOptions ResultOptions = new(JsonSerializerDefaults.Web); // [{slotId,status}]

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    static string RequestHash(EventEntryInput i) => H(i.PhaseId + "\n" + string.Join("\n", i.SlotIds.Order(StringComparer.Ordinal)));

    // 通常セッションの再確認と、対象イベントの閲覧権限。不明・Hidden非管理者は同じNotFound。
    async Task<(EventEntryStatus Status, SessionEvent? Event, EventPhase? Phase, bool Manage)> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, DateTimeOffset now, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (EventEntryStatus.Unauthorized, null, null, false);
        var e = await db.SessionEvents.AsNoTracking().Include(x => x.Phases).Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
        var phase = e is null ? null : EventListReader.Effective(e, now);
        var manage = e is not null && (user.IsAdmin || e.Admins.Any(x => x.UserId == s.UserId));
        if (e is null || phase is null || EventListReader.Instant(e.ScheduledDate) is null || phase.Kind == "Hidden" && !manage) return (EventEntryStatus.NotFound, null, null, false);
        return (EventEntryStatus.Ok, e, phase, manage);
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<EventEntryStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, _, _, _) = await AuthorizeCoreAsync(s, eventId, clock.GetUtcNow(), ct);
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventEntryStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventEntryResult> RegisterAsync(AccountPasskeySession s, string eventId, EventEntryInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、判定と更新の間に他の登録が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await RegisterCoreAsync(s, eventId, input, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or JsonException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(EventEntryStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    sealed record SlotRow(string Id, string SongId, string PartDefinitionId, string? AssignedUserId, string? PhaseId);

    async Task<EventEntryResult> RegisterCoreAsync(AccountPasskeySession s, string eventId, EventEntryInput input, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        // 1・2 本人・イベント・閲覧権限の再確認
        var (status, e, phase, _) = await AuthorizeCoreAsync(s, eventId, now, ct);
        if (status != EventEntryStatus.Ok) throw new Abort(new(status));
        if (!EventDetailReader.StoredEventValid(e!)) throw new Abort(new(EventEntryStatus.Unprocessable));
        var me = s.UserId;

        // 3 冪等：同じ（本人, イベント, operationId）の記録があれば、要求の内容が一致するときだけ保存済みの行別結果を返す（集計値は現在値）。
        var key = KeyPrefix + H(me + "|" + eventId + "|" + input.OperationId);
        var hash = RequestHash(input);
        var previous = await db.RegistrationOperations.AsNoTracking().Where(o => o.Id == key).SingleOrDefaultAsync(ct);
        if (previous is not null)
        {
            if (previous.RequestHash != hash || previous.EventId != eventId || previous.ActorId != me || previous.Kind != "Register") throw new Abort(new(EventEntryStatus.Conflict, Code: "operationId"));
            var stored = JsonSerializer.Deserialize<EventEntrySlotResult[]>(previous.ResultJson, ResultOptions) ?? throw new Abort(new(EventEntryStatus.Failed));
            var opPhase = await db.Phases.AsNoTracking().Where(p => p.EventId == eventId && p.Id == previous.PhaseId).Select(p => new { p.MaxPicks }).SingleOrDefaultAsync(ct);
            var upper = key + "$"; // '#'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
            var replayConverted = await db.Audits.AsNoTracking().AnyAsync(a => a.Id.CompareTo(key + "#") >= 0 && a.Id.CompareTo(upper) < 0 && a.Action == ConvertedAction, ct);
            var songs = await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && x.AssignedUserId == me && x.PhaseId == previous.PhaseId &&
                db.Songs.Any(g => g.Id == x.SongId && g.EventId == eventId && g.DeletedAt == null) &&
                db.EventPartDefinitions.Any(d => d.Id == x.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null)).Select(x => x.SongId).Distinct().CountAsync(ct);
            return new(EventEntryStatus.Ok, stored, songs, opPhase?.MaxPicks ?? 0, replayConverted);
        }

        // 4 フェーズ照合：画面が見ていた有効フェーズと現在の有効フェーズが違えば全件拒否。登録できるのはCustomで枠数が0でないときだけ。
        if (phase!.Id != input.PhaseId) throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseChanged", CurrentPhaseId: phase.Id));
        if (phase.Kind != "Custom" || phase.MaxPicks == 0) throw new Abort(new(EventEntryStatus.Conflict, Code: "phaseClosed"));

        // 保存データの整合（EventDetailReader と同じ基準）：曲とタイムパートが一対一であること・タイムテーブルが計算できること。
        var songRows = await db.Songs.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).ToArrayAsync(ct);
        var timeParts = await db.TimeParts.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).ToArrayAsync(ct);
        if (timeParts.Count(x => x.Kind == "Song") != songRows.Length || timeParts.Where(x => x.Kind == "Song").Select(x => x.SongId).Distinct().Count() != songRows.Length) throw new Abort(new(EventEntryStatus.Unprocessable));
        try { TimetableCalculator.Calculate(e!, timeParts, songRows); } catch (ValidationException) { throw new Abort(new(EventEntryStatus.Unprocessable)); }
        var songIds = songRows.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var definitions = await db.EventPartDefinitions.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).ToDictionaryAsync(x => x.Id, x => x.Category, StringComparer.Ordinal, ct);

        // 5 枠の分類。削除されていない曲・定義の枠だけが候補。他者保有=taken・本人=already・存在しない／他イベント／削除済み=unavailable。
        var requested = (await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && input.SlotIds.Contains(x.Id))
            .Select(x => new SlotRow(x.Id, x.SongId, x.PartDefinitionId, x.AssignedUserId, x.PhaseId)).ToListAsync(ct)).ToDictionary(x => x.Id, StringComparer.Ordinal);
        var own = (await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && x.AssignedUserId == me)
            .Select(x => new SlotRow(x.Id, x.SongId, x.PartDefinitionId, x.AssignedUserId, x.PhaseId)).ToListAsync(ct))
            .Where(x => songIds.Contains(x.SongId) && definitions.ContainsKey(x.PartDefinitionId)).ToList();
        var outcome = new Dictionary<string, string>(StringComparer.Ordinal);
        var candidates = new List<SlotRow>();
        foreach (var id in input.SlotIds)
        {
            if (!requested.TryGetValue(id, out var slot) || !songIds.Contains(slot.SongId) || !definitions.ContainsKey(slot.PartDefinitionId)) outcome[id] = Unavailable;
            else if (slot.AssignedUserId == me) outcome[id] = Already;
            else if (slot.AssignedUserId is not null) outcome[id] = Taken;
            else candidates.Add(slot);
        }

        // 6 兼務：曲ごとに、本人の既存枠（全フェーズ）と登録できる候補の合計が1枠、または声（Sing）1＋楽器（Play）1だけを許す。違反があれば全件拒否。
        var violations = candidates.Select(x => x.SongId).Distinct(StringComparer.Ordinal).Where(song =>
        {
            var categories = own.Where(x => x.SongId == song).Concat(candidates.Where(x => x.SongId == song)).Select(x => definitions[x.PartDefinitionId]).ToArray();
            return !(categories.Length == 1 || categories.Length == 2 && categories.Count(c => c == "Sing") == 1 && categories.Count(c => c == "Play") == 1);
        }).Order(StringComparer.Ordinal).ToArray();
        if (violations.Length > 0) throw new Abort(new(EventEntryStatus.Conflict, Code: "compatibility", SongIds: violations));

        // 7 人数上限：演奏者でも観覧者でもない本人が新たに加わる場合だけ。演奏＋観覧のユニーク人数で数える（観覧→演奏の切替では増えない）。
        var spectator = await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == me, ct);
        if (candidates.Count > 0 && own.Count == 0 && !spectator && e!.Capacity is { } capacity)
        {
            var performers = await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && x.AssignedUserId != null &&
                db.Songs.Any(g => g.Id == x.SongId && g.EventId == eventId && g.DeletedAt == null) &&
                db.EventPartDefinitions.Any(d => d.Id == x.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null)).Select(x => x.AssignedUserId!).Distinct().ToListAsync(ct);
            var people = performers.Union(await db.EventSpectators.AsNoTracking().Where(x => x.EventId == eventId).Select(x => x.UserId).ToListAsync(ct), StringComparer.Ordinal).Count();
            if (people >= capacity) throw new Abort(new(EventEntryStatus.Conflict, Code: "capacity"));
        }

        // 8 曲数上限：現在有効なフェーズの、保存済みの曲＋今回登録できる曲（兼務は1曲）のユニーク数。-1は無制限。
        var saved = own.Where(x => x.PhaseId == phase.Id).Select(x => x.SongId).ToHashSet(StringComparer.Ordinal);
        var added = candidates.Select(x => x.SongId).Where(x => !saved.Contains(x)).ToHashSet(StringComparer.Ordinal);
        if (phase.MaxPicks >= 0 && saved.Count + added.Count > phase.MaxPicks)
            throw new Abort(new(EventEntryStatus.Conflict, Code: "pickLimit", MaxPicks: phase.MaxPicks, CurrentSongs: saved.Count, RequestedSongs: added.Count));
        EventEntryResult Done(bool converted) => new(EventEntryStatus.Ok, input.SlotIds.Select(id => new EventEntrySlotResult(id, outcome[id])).ToArray(),
            saved.Count + candidates.Where(x => outcome[x.Id] == Registered).Select(x => x.SongId).Where(x => !saved.Contains(x)).Distinct(StringComparer.Ordinal).Count(), phase.MaxPicks, converted);

        // 9 候補が無ければ何も書かない（操作記録・監査も無し）。
        if (candidates.Count == 0) return Done(false);

        // 10 条件付き更新（AssignedUserId IS NULL）。行数が1でなければ他者が先に確保した枠（taken）。
        foreach (var slot in candidates.OrderBy(x => x.Id, StringComparer.Ordinal))
        {
            var rows = await db.SongParts.Where(x => x.Id == slot.Id && x.EventId == eventId && x.AssignedUserId == null)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.AssignedUserId, me).SetProperty(x => x.PhaseId, phase.Id).SetProperty(x => x.RowVersion, x => x.RowVersion + 1), ct);
            outcome[slot.Id] = rows == 1 ? Registered : Taken;
        }
        var succeeded = candidates.Where(x => outcome[x.Id] == Registered).OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
        if (succeeded.Length == 0) return Done(false); // 成功0件は書込み・操作記録・監査なし

        // 11 観覧の解除（観覧→演奏の切替）
        var converted = await db.EventSpectators.Where(x => x.EventId == eventId && x.UserId == me).ExecuteDeleteAsync(ct) > 0;

        // 12 参加状態（行版を進める。無ければ作る）
        if (await db.EventParticipantStates.Where(x => x.EventId == eventId && x.UserId == me).ExecuteUpdateAsync(u => u.SetProperty(x => x.RowVersion, x => x.RowVersion + 1), ct) == 0)
        {
            db.EventParticipantStates.Add(new EventParticipantState { EventId = eventId, UserId = me, RowVersion = 1 });
            if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventEntryStatus.Failed));
            db.ChangeTracker.Clear();
        }

        // 13・14 操作記録（行別結果だけ）と監査（操作の事実だけ。内容・名前・パート名は書かない）。同じコミット。
        var results = input.SlotIds.Select(id => new EventEntrySlotResult(id, outcome[id])).ToArray();
        db.RegistrationOperations.Add(new RegistrationOperation
        {
            Id = key, EventId = eventId, ActorId = me, SubjectId = me, PhaseId = phase.Id, Kind = "Register", Reason = "",
            At = ProfileQrService.Format(now), RequestHash = hash, ResultJson = JsonSerializer.Serialize(results, ResultOptions)
        });
        var at = now.ToUnixTimeSeconds();
        var n = 0;
        foreach (var slot in succeeded) db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = me, Action = RegisteredAction, EntityId = slot.SongId, At = at });
        if (converted) db.Audits.Add(new Audit { Id = key + "#" + n++, ActorId = me, Action = ConvertedAction, EntityId = eventId, At = at });
        if (await db.SaveChangesAsync(ct) != 1 + n) throw new Abort(new(EventEntryStatus.Failed));
        db.ChangeTracker.Clear();
        return Done(converted);
    }
}
