using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum EventReleaseStatus { Ok, Unauthorized, NotFound, Conflict, Unprocessable, Failed }

public sealed record ReleaseSlot(string SlotId, string UserId);
/// <summary>解除の1まとまり。<c>Reason</c> はtrim済み（1〜500コードポイント）。<c>Slots</c> の <c>UserId</c> は「画面が見ていた登録者」（要求では <c>{"枠ID":"登録者ID"}</c>）で、現在の登録者と違えば全件拒否する。</summary>
public sealed record ReleaseBatch(string Reason, ReleaseSlot[] Slots, string[] Spectators);
public sealed record EventReleaseInput(string OperationId, ReleaseBatch[] Batches);

/// <summary>項目別の結果。<c>Kind</c> は slot／spectator、<c>Status</c> は released／removed／already。</summary>
public sealed record EventReleaseItem(string Kind, string? SlotId, string? UserId, string Status);
public sealed record EventReleaseResult(EventReleaseStatus Status, EventReleaseItem[]? Items = null, string? Code = null, string[]? SlotIds = null)
{
    public int Released => Items?.Count(x => x.Status == "released") ?? 0;
    public int Removed => Items?.Count(x => x.Status == "removed") ?? 0;
}

public sealed class EventReleaseInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>管理者による解除の入力検査（WP16 PR③）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。</summary>
public static class EventReleaseRules
{
    public const int BatchMax = 20, TargetMax = 100, IdMax = 128, ReasonMax = 500;

    // ID用：制御文字（改行・タブ含む）と孤立サロゲートを拒否する。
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

    // 理由用：改行・タブは許し、それ以外の制御文字と孤立サロゲートを拒否する。
    internal static bool CleanText(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsControl(c) && c is not ('\n' or '\r' or '\t')) return false;
            if (char.IsHighSurrogate(c)) { if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false; i++; }
            else if (char.IsLowSurrogate(c)) return false;
        }
        return true;
    }

    // 孤立サロゲートの文字列は GetString が例外になるため、項目別の拒否（null）へ写す。
    internal static string? Text(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.String) return null;
        try { return e.GetString(); } catch (InvalidOperationException) { return null; }
    }

    // 余分・重複・欠落のない固定項目のオブジェクトか。
    static JsonProperty[]? Exact(JsonElement e, params string[] names)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        try
        {
            var properties = e.EnumerateObject().ToArray();
            if (properties.Length != names.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != names.Length || !names.All(n => properties.Any(p => p.Name == n))) return null;
            return properties;
        }
        catch (InvalidOperationException) { return null; } // 孤立サロゲートの項目名
    }

    static JsonElement P(JsonProperty[] properties, string name) => properties.Single(p => p.Name == name).Value;

    public static EventReleaseInput Parse(JsonElement root)
    {
        var top = Exact(root, "operationId", "batches") ?? throw new EventReleaseInputException("body");
        if (Text(P(top, "operationId")) is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new EventReleaseInputException("operationId");
        var list = P(top, "batches");
        if (list.ValueKind != JsonValueKind.Array) throw new EventReleaseInputException("batches");
        if (list.GetArrayLength() is < 1 or > BatchMax) throw new EventReleaseInputException("count");

        var batches = new List<ReleaseBatch>();
        var slotSeen = new HashSet<string>(StringComparer.Ordinal);
        var spectatorSeen = new HashSet<string>(StringComparer.Ordinal);
        var targets = 0;
        foreach (var item in list.EnumerateArray())
        {
            var b = Exact(item, "reason", "slots", "spectators") ?? throw new EventReleaseInputException("batches");
            if (Text(P(b, "reason")) is not { } rawReason || !CleanText(rawReason)) throw new EventReleaseInputException("reason");
            var reason = rawReason.Trim();
            var points = reason.EnumerateRunes().Count();
            if (points < 1 || points > ReasonMax) throw new EventReleaseInputException("reason");

            // slots は {"<slotId>": "<userId>"} の対象表（枠ID → 画面が見ていた登録者）。共通の入力境界（JsonPostBoundary）の最大深さ4（根・batches・batch・slots）に収めるため、配列の中のオブジェクトにしない。
            var slotsElement = P(b, "slots"); var spectatorsElement = P(b, "spectators");
            if (slotsElement.ValueKind != JsonValueKind.Object || spectatorsElement.ValueKind != JsonValueKind.Array) throw new EventReleaseInputException("batches");
            var slotEntries = new List<(string Id, JsonElement Value)>();
            try { foreach (var entry in slotsElement.EnumerateObject()) slotEntries.Add((entry.Name, entry.Value)); }
            catch (InvalidOperationException) { throw new EventReleaseInputException("slotId"); } // 孤立サロゲートの枠ID
            if (slotEntries.Count + spectatorsElement.GetArrayLength() is < 1 or > TargetMax) throw new EventReleaseInputException("count");
            var slots = new List<ReleaseSlot>();
            foreach (var (slotId, value) in slotEntries)
            {
                if (slotId.Length is < 1 or > IdMax || !Clean(slotId) || !slotSeen.Add(slotId)) throw new EventReleaseInputException("slotId");
                if (Text(value) is not { Length: >= 1 and <= IdMax } userId || !Clean(userId)) throw new EventReleaseInputException("userId");
                slots.Add(new ReleaseSlot(slotId, userId));
            }
            var spectators = new List<string>();
            foreach (var s in spectatorsElement.EnumerateArray())
            {
                if (Text(s) is not { Length: >= 1 and <= IdMax } userId || !Clean(userId) || !spectatorSeen.Add(userId)) throw new EventReleaseInputException("userId");
                spectators.Add(userId);
            }
            targets += slots.Count + spectators.Count;
            if (targets > TargetMax) throw new EventReleaseInputException("count");
            batches.Add(new ReleaseBatch(reason, slots.ToArray(), spectators.ToArray()));
        }
        return new EventReleaseInput(opGuid.ToString("D"), batches.ToArray());
    }
}

/// <summary>
/// 担当管理者（または全体管理者）による演奏枠の解除と観覧申込みの削除（WP16 PR③）。権限は毎回DBで確認し、claimを信用しない。
/// 解除は BEGIN IMMEDIATE の1トランザクション：操作者の再確認 → 担当／全体管理者の再確認（非担当・不明は区別しない）→ 保存データの確認 → 冪等照合 →
/// 対象照合（存在しない・他イベント・削除済み・登録者が画面と違う枠があれば全件拒否）→ <c>SongParts</c> の条件付き更新（<c>AssignedUserId == 画面の登録者</c>・行数確認）→
/// 観覧の条件付き削除 → 参加状態 → 操作記録 → Audits → コミット。途中失敗は全体を巻き戻す。
/// 既に空いた枠・既にない観覧は項目別 <c>already</c> で、書込みなし。フェーズの制限・人数上限の判定は無い（解除は常にできる）。解除メール（BusinessNotifications。WP25 PR⑩）は、実際に枠を解除した対象者の操作（Kind=Release）ごとに、操作記録と同じトランザクションで1通積む（<see cref="BusinessMailOutbox"/>。観覧の削除・already・全件拒否は積まない。理由は保護したpayloadにだけ入れる）。
/// 冪等性（migrationなし）：<c>RegistrationOperations.Id = "rel:" + H(操作者|イベント|operationId) + "/" + n</c>（(まとまり, 対象者, 種類)ごとに1行・行0に全項目の結果）。
/// 変更が1件も無い要求は記録しない。監査には操作の事実（曲ID・イベントID）と、Detail＝対象の区別（枠の解除／観覧申込みの削除）と理由（100字まで）だけを書き、対象者の名前・メールは書かない。
/// </summary>
public sealed class EventReleaseService(ApplicationDbContext db, TimeProvider clock, IDataProtectionProvider protection)
{
    public const string ReleasedAction = "SongPartReleased", RemovedAction = "SpectatorRemoved";
    const string KeyPrefix = "rel:", Released = "released", Removed = "removed", Already = "already";

    sealed class Abort(EventReleaseResult result) : Exception { public EventReleaseResult Result { get; } = result; }

    static readonly JsonSerializerOptions ResultOptions = new(JsonSerializerDefaults.Web);

    /// <summary>操作記録・監査のキーの接頭辞（操作者・イベント・操作番号から決まる）。</summary>
    internal static string Prefix(string me, string eventId, string operationId) => KeyPrefix + H(me + "|" + eventId + "|" + operationId);

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    // 順序を保った要求の正規形（同じ操作番号の別内容は409 operationId）。
    static string RequestHash(EventReleaseInput i) =>
        H(JsonSerializer.Serialize(i.Batches.Select(b => new object[] { b.Reason, b.Slots.Select(s => new[] { s.SlotId, s.UserId }).ToArray(), b.Spectators })));

    // 通常セッションの再確認と、対象イベントの管理権限（全体管理者または担当管理者）。非担当・不明は同じNotFound。Hiddenでも管理者は対象にできる。
    async Task<(EventReleaseStatus Status, SessionEvent? Event, EventPhase? Phase)> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, DateTimeOffset now, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (EventReleaseStatus.Unauthorized, null, null);
        var e = await db.SessionEvents.AsNoTracking().Include(x => x.Phases).Include(x => x.Admins).SingleOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is null || !user.IsAdmin && !e.Admins.Any(x => x.UserId == s.UserId)) return (EventReleaseStatus.NotFound, null, null);
        return (EventReleaseStatus.Ok, e, EventListReader.Effective(e, now));
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<EventReleaseStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, _, _) = await AuthorizeCoreAsync(s, eventId, clock.GetUtcNow(), ct);
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventReleaseStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventReleaseResult> ReleaseAsync(AccountPasskeySession s, string eventId, EventReleaseInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、判定と更新の間に他の登録・解除が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await ReleaseCoreAsync(s, eventId, input, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException or JsonException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(EventReleaseStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    sealed record SlotRow(string Id, string SongId, string PartDefinitionId, string? AssignedUserId);

    // 要求順（まとまりごとに 枠 → 観覧者）の項目別結果。
    static EventReleaseItem[] Ordered(EventReleaseInput input, Dictionary<string, string> slotOutcome, Dictionary<string, string> spectatorOutcome) =>
        input.Batches.SelectMany(b => b.Slots.Select(x => new EventReleaseItem("slot", x.SlotId, null, slotOutcome[x.SlotId]))
            .Concat(b.Spectators.Select(u => new EventReleaseItem("spectator", null, u, spectatorOutcome[u])))).ToArray();

    async Task<EventReleaseResult> ReleaseCoreAsync(AccountPasskeySession s, string eventId, EventReleaseInput input, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        // 1・2 操作者・イベント・管理権限の再確認と、保存データの確認
        var (status, e, phase) = await AuthorizeCoreAsync(s, eventId, now, ct);
        if (status != EventReleaseStatus.Ok) throw new Abort(new(status));
        if (!EventDetailReader.StoredEventValid(e!) || phase is null) throw new Abort(new(EventReleaseStatus.Unprocessable));
        var me = s.UserId;

        // 3 冪等：同じ（操作者, イベント, operationId）の記録があれば、内容が一致するときだけ保存済みの結果を返す。
        var prefix = Prefix(me, eventId, input.OperationId);
        var hash = RequestHash(input);
        var lower = prefix + "/"; var upper = prefix + "0"; // '/'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.RegistrationOperations.AsNoTracking().Where(o => o.Id.CompareTo(lower) >= 0 && o.Id.CompareTo(upper) < 0).ToListAsync(ct);
        previous = previous.Where(o => o.Id.StartsWith(lower, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            if (previous.Any(o => o.RequestHash != hash || o.EventId != eventId || o.ActorId != me || o.Kind is not ("Release" or "RemoveSpectator")) ||
                previous.SingleOrDefault(o => o.Id == lower + "0") is not { } first) throw new Abort(new(EventReleaseStatus.Conflict, Code: "operationId"));
            var stored = JsonSerializer.Deserialize<EventReleaseItem[]>(first.ResultJson, ResultOptions);
            if (stored is null || stored.Length == 0) throw new Abort(new(EventReleaseStatus.Failed));
            return new(EventReleaseStatus.Ok, stored);
        }

        // 4 対象照合。枠：存在しない・他イベント・削除済みの曲／定義・登録者が画面と違う別人は全件拒否。空いている枠は already。
        var slotIds = input.Batches.SelectMany(b => b.Slots).Select(x => x.SlotId).ToArray();
        var songIds = (await db.Songs.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).Select(x => x.Id).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var definitionIds = (await db.EventPartDefinitions.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).Select(x => x.Id).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var rows = (await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && slotIds.Contains(x.Id))
            .Select(x => new SlotRow(x.Id, x.SongId, x.PartDefinitionId, x.AssignedUserId)).ToListAsync(ct)).ToDictionary(x => x.Id, StringComparer.Ordinal);
        var slotOutcome = new Dictionary<string, string>(StringComparer.Ordinal);
        var rejected = new List<string>();
        foreach (var slot in input.Batches.SelectMany(b => b.Slots))
        {
            if (!rows.TryGetValue(slot.SlotId, out var row) || !songIds.Contains(row.SongId) || !definitionIds.Contains(row.PartDefinitionId)) rejected.Add(slot.SlotId);
            else if (row.AssignedUserId is null) slotOutcome[slot.SlotId] = Already;
            else if (row.AssignedUserId != slot.UserId) rejected.Add(slot.SlotId);
            else slotOutcome[slot.SlotId] = Released;
        }
        if (rejected.Count > 0) throw new Abort(new(EventReleaseStatus.Conflict, Code: "assignmentChanged", SlotIds: rejected.Order(StringComparer.Ordinal).ToArray()));

        var spectatorIds = input.Batches.SelectMany(b => b.Spectators).ToArray();
        var present = (await db.EventSpectators.AsNoTracking().Where(x => x.EventId == eventId && spectatorIds.Contains(x.UserId)).Select(x => x.UserId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var spectatorOutcome = spectatorIds.ToDictionary(u => u, u => present.Contains(u) ? Removed : Already, StringComparer.Ordinal);

        // 5 変更が無ければ何も書かない（操作記録・監査も無し）。
        if (!slotOutcome.Values.Contains(Released) && !spectatorOutcome.Values.Contains(Removed)) return new(EventReleaseStatus.Ok, Ordered(input, slotOutcome, spectatorOutcome));

        var songOf = rows.ToDictionary(x => x.Key, x => x.Value.SongId, StringComparer.Ordinal);
        var applied = await ApplyAsync(db, protection, e!, phase, me, prefix, hash, now, input, slotOutcome, spectatorOutcome, songOf, "枠の解除", ct);
        if (applied.Status != EventReleaseStatus.Ok) throw new Abort(applied); // 書込み済みの分も含めて全体を巻き戻す
        return applied;
    }

    /// <summary>解除の書込み部（枠の条件付き更新→観覧の削除→操作記録→解除メール→参加状態→監査→保存）。呼び出し側のBEGIN IMMEDIATEのトランザクション内で、対象照合（登録者が画面と一致）を済ませた後に呼ぶ。
    /// 管理者による解除API（<see cref="ReleaseAsync"/>）と、登録者がいる曲の理由付き削除（タイムテーブル保存）が共有する。失敗の結果は呼び出し側が全体を巻き戻す。
    /// <paramref name="prefix"/> は <see cref="Prefix"/> で作る操作記録・監査のキー。<paramref name="slotLabel"/> は監査Detailの先頭（サーバー組立の固定語）。<paramref name="mail"/> が偽なら解除メールを積まない（本人による取り消し：本人の操作なので宛てない）。</summary>
    internal static async Task<EventReleaseResult> ApplyAsync(ApplicationDbContext db, IDataProtectionProvider protection, SessionEvent e, EventPhase phase, string me, string prefix, string hash, DateTimeOffset now,
        EventReleaseInput input, Dictionary<string, string> slotOutcome, Dictionary<string, string> spectatorOutcome, Dictionary<string, string> songOf, string slotLabel, CancellationToken ct, bool mail = true, string? actorSessionHash = null)
    {
        var eventId = e.Id;
        // 6 枠の条件付き更新（AssignedUserId == 画面の登録者）。行数が1でなければ全体を巻き戻す。
        var ownerOf = input.Batches.SelectMany(b => b.Slots).ToDictionary(x => x.SlotId, x => x.UserId, StringComparer.Ordinal);
        foreach (var slotId in slotOutcome.Where(x => x.Value == Released).Select(x => x.Key).Order(StringComparer.Ordinal).ToArray())
        {
            var expected = ownerOf[slotId];
            var count = await db.SongParts.Where(x => x.Id == slotId && x.EventId == eventId && x.AssignedUserId == expected)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.AssignedUserId, (string?)null).SetProperty(x => x.PhaseId, (string?)null).SetProperty(x => x.RowVersion, x => x.RowVersion + 1), ct);
            if (count != 1) return new(EventReleaseStatus.Conflict, Code: "assignmentChanged", SlotIds: [slotId]);
        }

        // 7 観覧の条件付き削除。行数0は already（書込みなし）。
        foreach (var userId in spectatorOutcome.Where(x => x.Value == Removed).Select(x => x.Key).Order(StringComparer.Ordinal).ToArray())
            if (await db.EventSpectators.Where(x => x.EventId == eventId && x.UserId == userId).ExecuteDeleteAsync(ct) != 1) spectatorOutcome[userId] = Already;

        // 8 操作記録（(まとまり, 対象者, 種類)ごとに1行。行0に全項目の結果）。実際に変更した対象者だけ。
        var items = Ordered(input, slotOutcome, spectatorOutcome);
        var resultJson = JsonSerializer.Serialize(items, ResultOptions);
        var stamp = ProfileQrService.Format(now);
        var at = now.ToUnixTimeSeconds();
        var n = 0;
        var changed = new List<string>();
        var mails = new List<(string OperationId, string Subject, string Reason, string[] Slots)>();
        var spectatorNotices = new List<(string OperationId, string Subject)>();
        void Add(string kind, string subject, string reason, string[]? slots = null)
        {
            db.RegistrationOperations.Add(new RegistrationOperation
            {
                Id = prefix + "/" + n, EventId = eventId, ActorId = me, SubjectId = subject, PhaseId = phase.Id, Kind = kind, Reason = reason, At = stamp,
                RequestHash = hash, ResultJson = n == 0 ? resultJson : "[]"
            });
            if (mail && kind == "Release") mails.Add((prefix + "/" + n, subject, reason, slots ?? []));
            if (mail && kind == "RemoveSpectator") spectatorNotices.Add((prefix + "/" + n, subject));
            n++;
            changed.Add(subject);
        }
        foreach (var batch in input.Batches)
        {
            foreach (var group in batch.Slots.Where(x => slotOutcome[x.SlotId] == Released).GroupBy(x => x.UserId, StringComparer.Ordinal)) Add("Release", group.Key, batch.Reason, group.Select(x => x.SlotId).ToArray());
            foreach (var userId in batch.Spectators.Where(u => spectatorOutcome[u] == Removed)) Add("RemoveSpectator", userId, batch.Reason);
        }

        // 8b 解除メール（本人宛。対象者が有効・メール確認済みのときだけ。同じコミット）
        var protector = protection.CreateProtector(BusinessMailOutbox.ProtectorPurpose);
        foreach (var (operationId, subject, reason, slots) in mails)
        {
            await BusinessMailOutbox.AddAsync(db, protector, e, BusinessMailOutbox.Release, operationId, subject, reason, now, ct, slotIds: slots);
            await RegistrationNotices.AddAsync(db, eventId, e.Title, true, operationId, subject, slots, now.ToUnixTimeSeconds(), null, ct); // 受信箱とPush（解除は管理者の操作なので端末の除外はなし）
        }

        // 8c 観覧の取り消しの受信箱とPush（本人の操作のときだけ、操作した端末を除く。管理者の操作は本人の全端末へ）
        foreach (var (operationId, subject) in spectatorNotices)
            await RegistrationNotices.AddSimpleAsync(db, RegistrationNotices.SpectatorReleasedKind, e.Title, operationId, subject, now.ToUnixTimeSeconds(), subject == me ? actorSessionHash : null, ct);

        // 9 参加状態（対象者ごとに行版を進める。無ければ作る）。
        foreach (var userId in changed.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            if (await db.EventParticipantStates.Where(x => x.EventId == eventId && x.UserId == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.RowVersion, x => x.RowVersion + 1), ct) == 0)
                db.EventParticipantStates.Add(new EventParticipantState { EventId = eventId, UserId = userId, RowVersion = 1 });

        // 10 監査（操作の事実と、Detail＝対象の区別と理由だけ。理由は制御文字を除き100字まで。対象者の名前・メール・内部ID・パート名は書かない）。同じコミット。
        var slotNote = new Dictionary<string, string>(StringComparer.Ordinal); var spectatorNote = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var batch in input.Batches)
        {
            var cleaned = AuditDetailText.Reason(batch.Reason);
            foreach (var x in batch.Slots) slotNote.TryAdd(x.SlotId, AuditDetailText.Summary(slotLabel + "：理由＝" + cleaned));
            foreach (var u in batch.Spectators) spectatorNote.TryAdd(u, AuditDetailText.Summary("観覧申込みの削除：理由＝" + cleaned));
        }
        var a = 0;
        foreach (var slotId in slotOutcome.Where(x => x.Value == Released).Select(x => x.Key).Order(StringComparer.Ordinal))
            db.Audits.Add(new Audit { Id = prefix + "#" + a++, ActorId = me, Action = ReleasedAction, EntityId = songOf[slotId], Detail = slotNote[slotId], At = at });
        foreach (var userId in spectatorOutcome.Where(x => x.Value == Removed).Select(x => x.Key).Order(StringComparer.Ordinal))
            db.Audits.Add(new Audit { Id = prefix + "#" + a++, ActorId = me, Action = RemovedAction, EntityId = eventId, Detail = spectatorNote[userId], At = at });
        var expectedWrites = db.ChangeTracker.Entries().Count(x => x.State != EntityState.Unchanged);
        if (await db.SaveChangesAsync(ct) != expectedWrites) return new(EventReleaseStatus.Failed);
        db.ChangeTracker.Clear();
        // 枠が空いたので、観覧のキャンセル待ちを先着順に繰り上げる（同じトランザクション）。
        await EventWaitlistService.PromoteAsync(db, eventId, now, ct);
        db.ChangeTracker.Clear();
        return new(EventReleaseStatus.Ok, items);
    }
}
