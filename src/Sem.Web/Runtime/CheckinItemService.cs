using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum CheckinItemStatus { Ok, Unauthorized, Forbidden, NotFound, Conflict, Invalid, Failed }

/// <summary>項目1件の検証済み入力。既存は <c>Id</c>、新規は null（IDはサーバーが生成する）。</summary>
public sealed record CheckinItemInput(string? Id, string Text);
public sealed record CheckinItemSaveInput(string ExpectedVersion, CheckinItemInput[] Items);
public sealed record CheckinItem(string Id, string Text);
public sealed record CheckinItemState(CheckinItem[] Items, string Version);
public sealed record CheckinItemResult(CheckinItemStatus Status, CheckinItemState? State = null, string? CurrentVersion = null, string? Code = null);

public sealed record CheckinConfirmationState(CheckinItem[] Items, string ItemsHash, bool Requested, bool Received, bool Confirmed, string? ConfirmedAt);
public sealed record CheckinConfirmationResult(CheckinItemStatus Status, CheckinConfirmationState? State = null, string? Code = null);
public sealed record CheckinConfirmationRow(string UserId, string ConfirmedAt, bool Current);
public sealed record CheckinConfirmationListResult(CheckinItemStatus Status, CheckinItem[]? Items = null, string? ItemsHash = null, CheckinConfirmationRow[]? Rows = null);

public sealed class CheckinItemInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// チェックイン項目の保存入力の検査。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 文言は trim 後1〜200字（保存モデルのCHECKと同じ。制御文字・孤立サロゲートは拒否）。項目は30件まで（暫定値）。
/// </summary>
public static class CheckinItemRules
{
    public const int TextMax = 200, CountMax = 30, IdMax = 128;
    static readonly string[] Fields = ["expectedVersion", "items"];
    static readonly string[] ItemFields = ["id", "text"];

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

    public static CheckinItemSaveInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new CheckinItemInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new CheckinItemInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
        var version = P("expectedVersion");
        if (version.ValueKind != JsonValueKind.String || version.GetString() is not { Length: 64 } versionText || !versionText.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new CheckinItemInputException("expectedVersion");
        var items = P("items");
        if (items.ValueKind != JsonValueKind.Array) throw new CheckinItemInputException("items");
        if (items.GetArrayLength() > CountMax) throw new CheckinItemInputException("count");
        var list = new List<CheckinItemInput>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new CheckinItemInputException("items");
            var fields = item.EnumerateObject().ToArray();
            if (fields.Length != ItemFields.Length || fields.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != ItemFields.Length ||
                !ItemFields.All(f => fields.Any(x => x.Name == f))) throw new CheckinItemInputException("items");
            JsonElement F(string name) => fields.Single(f => f.Name == name).Value;
            var idElement = F("id");
            string? id = null;
            if (idElement.ValueKind != JsonValueKind.Null)
            {
                if (idElement.ValueKind != JsonValueKind.String || idElement.GetString() is not { Length: >= 1 and <= IdMax } s || !Clean(s)) throw new CheckinItemInputException("itemId");
                id = s;
            }
            var textElement = F("text");
            if (textElement.ValueKind != JsonValueKind.String) throw new CheckinItemInputException("text");
            var text = textElement.GetString()!.Trim();
            if (text.Length is < 1 or > TextMax || !Clean(text)) throw new CheckinItemInputException("text");
            list.Add(new CheckinItemInput(id, text));
        }
        if (list.Where(i => i.Id is not null).Select(i => i.Id).Distinct(StringComparer.Ordinal).Count() != list.Count(i => i.Id is not null)) throw new CheckinItemInputException("itemId");
        return new CheckinItemSaveInput(versionText, list.ToArray());
    }

    /// <summary>項目の内容版：並び順どおりの（ID・文言）の正規形のSHA-256（hex）。確認の記録も、確認した時点のこの値を持つ。</summary>
    public static string Version(IEnumerable<CheckinItem> ordered) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(ordered.Select(i => new[] { i.Id, i.Text })))));
}

/// <summary>
/// チェックイン項目（受付時に参加者へ示す確認・対応事項）の編集・既定値・本人の確認（受付の接続書⑪）。
/// 編集はイベントの担当管理者または全体管理者、既定値は全体管理者だけ。権限は毎回DBで確認し、claimを信用しない。
/// 保存は BEGIN IMMEDIATE の1トランザクション：権限の再確認 → 内容版の照合（409）→ ID突き合わせ（400）→ 全件置換（行数確認）→ 監査 → コミット。
/// 本人の確認は受付の完了とは別の表（<c>EventCheckinConfirmations</c>）に記録するだけで、未確認でも受付は止めない。
/// 確認の有無は、確認時点の項目の内容版が今の内容版と同じときだけ「確認済み」とする（管理者が項目を変えたら、再び未確認）。
/// 「確認が済むまで受付を待たせる」へ変えるときは、受付完了（<c>ReceptionCompleteService</c>）が <see cref="ConfirmedAsync"/> を呼ぶだけでよい。
/// </summary>
public sealed class CheckinItemService(ApplicationDbContext db, TimeProvider clock)
{
    public const string UpdatedAction = "CheckinItemsUpdated", ConfirmedAction = "CheckinItemsConfirmed", PresetEntity = "event-preset:checkin";

    sealed class Abort(CheckinItemResult result) : Exception { public CheckinItemResult Result { get; } = result; }

    public static CheckinItem[] ToItems(IEnumerable<EventCheckinItem> rows) =>
        rows.OrderBy(r => r.SortOrder).ThenBy(r => r.Id, StringComparer.Ordinal).Select(r => new CheckinItem(r.Id, r.Text)).ToArray();

    // 通常セッションの再確認。全体管理者かどうかも返す。
    async Task<(bool Ok, bool IsAdmin)> SessionAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (false, false);
        return (true, user.IsAdmin);
    }

    // イベントの担当管理者または全体管理者。非担当・不明は同じNotFound。
    async Task<CheckinItemStatus> AuthorizeEventAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var (ok, isAdmin) = await SessionAsync(s, ct);
        if (!ok) return CheckinItemStatus.Unauthorized;
        var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Select(x => new { Admin = x.Admins.Any(a => a.UserId == s.UserId) }).SingleOrDefaultAsync(ct);
        return e is null || !isAdmin && !e.Admin ? CheckinItemStatus.NotFound : CheckinItemStatus.Ok;
    }

    async Task<CheckinItemStatus> AuthorizePresetAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var (ok, isAdmin) = await SessionAsync(s, ct);
        return !ok ? CheckinItemStatus.Unauthorized : isAdmin ? CheckinItemStatus.Ok : CheckinItemStatus.Forbidden;
    }

    async Task<CheckinItem[]> EventItemsAsync(string eventId, CancellationToken ct) =>
        ToItems(await db.EventCheckinItems.AsNoTracking().Where(i => i.EventId == eventId).ToListAsync(ct));

    async Task<CheckinItem[]> PresetItemsAsync(CancellationToken ct) =>
        (await db.CheckinItemPresets.AsNoTracking().ToListAsync(ct)).OrderBy(r => r.SortOrder).ThenBy(r => r.Id, StringComparer.Ordinal).Select(r => new CheckinItem(r.Id, r.Text)).ToArray();

    static CheckinItemState State(CheckinItem[] items) => new(items, CheckinItemRules.Version(items));

    // 読み取り用の共通枠（共有ロック相当の読み取りトランザクション）。
    async Task<T> ReadScopeAsync<T>(Func<Task<T>> body, Func<T> failed)
    {
        await db.Database.OpenConnectionAsync(default);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot);
            var result = await body();
            await snapshot.CommitAsync();
            return result;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return failed(); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public Task<CheckinItemStatus> AuthorizeEventOnlyAsync(AccountPasskeySession s, string eventId, CancellationToken ct) =>
        ReadScopeAsync(() => AuthorizeEventAsync(s, eventId, ct), () => CheckinItemStatus.Failed);

    public Task<CheckinItemStatus> AuthorizePresetOnlyAsync(AccountPasskeySession s, CancellationToken ct) =>
        ReadScopeAsync(() => AuthorizePresetAsync(s, ct), () => CheckinItemStatus.Failed);

    public Task<CheckinItemResult> ReadEventAsync(AccountPasskeySession s, string eventId, CancellationToken ct) =>
        ReadScopeAsync(async () =>
        {
            var status = await AuthorizeEventAsync(s, eventId, ct);
            return status != CheckinItemStatus.Ok ? new CheckinItemResult(status) : new(CheckinItemStatus.Ok, State(await EventItemsAsync(eventId, ct)));
        }, () => new CheckinItemResult(CheckinItemStatus.Failed));

    public Task<CheckinItemResult> ReadPresetAsync(AccountPasskeySession s, CancellationToken ct) =>
        ReadScopeAsync(async () =>
        {
            var status = await AuthorizePresetAsync(s, ct);
            return status != CheckinItemStatus.Ok ? new CheckinItemResult(status) : new(CheckinItemStatus.Ok, State(await PresetItemsAsync(ct)));
        }, () => new CheckinItemResult(CheckinItemStatus.Failed));

    public Task<CheckinItemResult> SaveEventAsync(AccountPasskeySession s, string eventId, CheckinItemSaveInput input, CancellationToken ct) =>
        WriteAsync(async () =>
        {
            var status = await AuthorizeEventAsync(s, eventId, ct);
            if (status != CheckinItemStatus.Ok) throw new Abort(new(status));
            var stored = await db.EventCheckinItems.AsNoTracking().Where(i => i.EventId == eventId).ToListAsync(ct);
            var current = ToItems(stored);
            Verify(current, input);
            var (added, edited, removed, moved) = Diff(current, input);
            if (added + edited + removed == 0 && !moved) return new CheckinItemResult(CheckinItemStatus.Ok, State(current)); // 変更なし：版も監査も書かない
            var keep = input.Items.Where(i => i.Id is not null).Select(i => i.Id!).ToHashSet(StringComparer.Ordinal);
            foreach (var row in stored.Where(r => !keep.Contains(r.Id)))
                if (await db.EventCheckinItems.Where(i => i.Id == row.Id && i.EventId == eventId).ExecuteDeleteAsync(ct) != 1) throw new Abort(new(CheckinItemStatus.Failed));
            for (var n = 0; n < input.Items.Length; n++)
            {
                var item = input.Items[n];
                if (item.Id is null) { db.EventCheckinItems.Add(new EventCheckinItem { Id = Guid.NewGuid().ToString(), EventId = eventId, Text = item.Text, SortOrder = n }); continue; }
                var sort = n; var text = item.Text;
                if (await db.EventCheckinItems.Where(i => i.Id == item.Id && i.EventId == eventId).ExecuteUpdateAsync(u => u.SetProperty(i => i.Text, text).SetProperty(i => i.SortOrder, sort), ct) != 1) throw new Abort(new(CheckinItemStatus.Failed));
            }
            db.Audits.Add(Audit(s, eventId, added, edited, removed, moved));
            var expected = input.Items.Count(i => i.Id is null) + 1;
            if (await db.SaveChangesAsync(ct) != expected) throw new Abort(new(CheckinItemStatus.Failed));
            db.ChangeTracker.Clear();
            return new CheckinItemResult(CheckinItemStatus.Ok, State(await EventItemsAsync(eventId, ct)));
        });

    public Task<CheckinItemResult> SavePresetAsync(AccountPasskeySession s, CheckinItemSaveInput input, CancellationToken ct) =>
        WriteAsync(async () =>
        {
            var status = await AuthorizePresetAsync(s, ct);
            if (status != CheckinItemStatus.Ok) throw new Abort(new(status));
            var stored = await db.CheckinItemPresets.AsNoTracking().ToListAsync(ct);
            var current = stored.OrderBy(r => r.SortOrder).ThenBy(r => r.Id, StringComparer.Ordinal).Select(r => new CheckinItem(r.Id, r.Text)).ToArray();
            Verify(current, input);
            var (added, edited, removed, moved) = Diff(current, input);
            if (added + edited + removed == 0 && !moved) return new CheckinItemResult(CheckinItemStatus.Ok, State(current));
            var keep = input.Items.Where(i => i.Id is not null).Select(i => i.Id!).ToHashSet(StringComparer.Ordinal);
            foreach (var row in stored.Where(r => !keep.Contains(r.Id)))
                if (await db.CheckinItemPresets.Where(i => i.Id == row.Id).ExecuteDeleteAsync(ct) != 1) throw new Abort(new(CheckinItemStatus.Failed));
            for (var n = 0; n < input.Items.Length; n++)
            {
                var item = input.Items[n];
                if (item.Id is null) { db.CheckinItemPresets.Add(new CheckinItemPreset { Id = Guid.NewGuid().ToString(), Text = item.Text, SortOrder = n }); continue; }
                var sort = n; var text = item.Text;
                if (await db.CheckinItemPresets.Where(i => i.Id == item.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.Text, text).SetProperty(i => i.SortOrder, sort), ct) != 1) throw new Abort(new(CheckinItemStatus.Failed));
            }
            db.Audits.Add(Audit(s, PresetEntity, added, edited, removed, moved, EventPresetService.UpdatedAction, "イベントプリセット：チェックイン項目"));
            var expected = input.Items.Count(i => i.Id is null) + 1;
            if (await db.SaveChangesAsync(ct) != expected) throw new Abort(new(CheckinItemStatus.Failed));
            db.ChangeTracker.Clear();
            return new CheckinItemResult(CheckinItemStatus.Ok, State(await PresetItemsAsync(ct)));
        });

    // 内容版の照合（409）とID突き合わせ（不明・重複・消し忘れは400。全件一覧が必須なので、載せなかった既存項目は削除として扱う）。
    static void Verify(CheckinItem[] current, CheckinItemSaveInput input)
    {
        var version = CheckinItemRules.Version(current);
        if (version != input.ExpectedVersion) throw new Abort(new(CheckinItemStatus.Conflict, CurrentVersion: version, Code: "itemVersion"));
        var known = current.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        if (input.Items.Any(i => i.Id is not null && !known.Contains(i.Id))) throw new Abort(new(CheckinItemStatus.Invalid, Code: "itemId"));
    }

    static (int Added, int Edited, int Removed, bool Moved) Diff(CheckinItem[] current, CheckinItemSaveInput input)
    {
        var byId = current.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var added = input.Items.Count(i => i.Id is null);
        var edited = input.Items.Count(i => i.Id is not null && byId[i.Id].Text != i.Text);
        var keep = input.Items.Where(i => i.Id is not null).Select(i => i.Id!).ToHashSet(StringComparer.Ordinal);
        var removed = current.Count(i => !keep.Contains(i.Id));
        var survivors = current.Where(i => keep.Contains(i.Id)).Select(i => i.Id).ToArray();
        var moved = !survivors.SequenceEqual(input.Items.Where(i => i.Id is not null).Select(i => i.Id!), StringComparer.Ordinal);
        return (added, edited, removed, moved);
    }

    // 監査：操作の事実（イベントIDまたは区画）と、サーバーが組み立てた件数・種別の要約（項目の文言は書かない）。同じコミット。
    Audit Audit(AccountPasskeySession s, string entityId, int added, int edited, int removed, bool moved, string action = UpdatedAction, string label = "チェックイン項目")
    {
        var counts = new List<string>();
        if (added > 0) counts.Add("追加" + added);
        if (edited > 0) counts.Add("編集" + edited);
        if (removed > 0) counts.Add("削除" + removed);
        if (moved) counts.Add("並べ替え");
        return new Audit { ActorId = s.UserId, Action = action, EntityId = entityId, Detail = AuditDetailText.Summary(label + " " + string.Join("・", counts)), At = clock.GetUtcNow().ToUnixTimeSeconds() };
    }

    async Task<CheckinItemResult> WriteAsync(Func<Task<CheckinItemResult>> body)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false); // BEGIN IMMEDIATE：書込み側を直列化する
            await using var scope = await db.Database.UseTransactionAsync(transaction);
            try
            {
                var result = await body();
                await transaction.CommitAsync();
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                await transaction.RollbackAsync(); // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                return new(CheckinItemStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>新規イベントへ、既定の項目を複写する（イベント作成と同じトランザクションから呼ぶ。追加した行数を返す）。</summary>
    public static async Task<int> CopyPresetAsync(ApplicationDbContext db, string eventId, CancellationToken ct)
    {
        var rows = (await db.CheckinItemPresets.AsNoTracking().ToListAsync(ct)).OrderBy(r => r.SortOrder).ThenBy(r => r.Id, StringComparer.Ordinal).ToArray();
        for (var n = 0; n < rows.Length; n++) db.EventCheckinItems.Add(new EventCheckinItem { Id = Guid.NewGuid().ToString(), EventId = eventId, Text = rows[n].Text, SortOrder = n });
        return rows.Length;
    }

    // ---- 参加者本人の確認 ----

    // 通常セッションの再確認と、対象イベントの現在の参加者（演奏登録者または観覧者）であること。不明・非参加者は同じNotFound。
    async Task<CheckinItemStatus> AuthorizeParticipantAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var (ok, _) = await SessionAsync(s, ct);
        if (!ok) return CheckinItemStatus.Unauthorized;
        var me = s.UserId;
        if (!await db.SessionEvents.AsNoTracking().AnyAsync(x => x.Id == eventId, ct)) return CheckinItemStatus.NotFound;
        var participant = await db.SongParts.AsNoTracking().AnyAsync(p => p.EventId == eventId && p.AssignedUserId == me &&
                              db.Songs.Any(x => x.Id == p.SongId && x.EventId == eventId && x.DeletedAt == null) &&
                              db.EventPartDefinitions.Any(d => d.Id == p.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null), ct) ||
                          await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == me, ct);
        return participant ? CheckinItemStatus.Ok : CheckinItemStatus.NotFound;
    }

    // 管理者が受付QRを読み取った、または受付が完了している（取消済みは除く）＝本人へ確認を促す段階。
    async Task<(bool Requested, bool Received)> RequestedAsync(string eventId, string userId, CancellationToken ct)
    {
        var received = await db.EventReceptions.AsNoTracking().AnyAsync(r => r.EventId == eventId && r.UserId == userId && r.CancelledAt == null, ct);
        var read = received || await db.EventQrReads.AsNoTracking().AnyAsync(r => r.EventId == eventId && r.UserId == userId, ct);
        return (read, received);
    }

    async Task<CheckinConfirmationState> ConfirmationStateAsync(string eventId, string userId, CancellationToken ct)
    {
        var items = await EventItemsAsync(eventId, ct);
        var hash = CheckinItemRules.Version(items);
        var (requested, received) = await RequestedAsync(eventId, userId, ct);
        var row = await db.EventCheckinConfirmations.AsNoTracking().Where(c => c.EventId == eventId && c.UserId == userId).SingleOrDefaultAsync(ct);
        var confirmed = row is not null && row.ItemsHash == hash;
        return new(items, hash, requested, received, confirmed, confirmed ? row!.ConfirmedAt : null);
    }

    /// <summary>項目が無い、または本人が今の項目を確認済みか（受付完了が「確認まで待つ」へ変わるときの判定用。今は呼ばれない）。</summary>
    public async Task<bool> ConfirmedAsync(string eventId, string userId, CancellationToken ct)
    {
        var state = await ConfirmationStateAsync(eventId, userId, ct);
        return state.Items.Length == 0 || state.Confirmed;
    }

    public Task<CheckinItemStatus> AuthorizeParticipantOnlyAsync(AccountPasskeySession s, string eventId, CancellationToken ct) =>
        ReadScopeAsync(() => AuthorizeParticipantAsync(s, eventId, ct), () => CheckinItemStatus.Failed);

    public Task<CheckinConfirmationResult> ReadConfirmationAsync(AccountPasskeySession s, string eventId, CancellationToken ct) =>
        ReadScopeAsync(async () =>
        {
            var status = await AuthorizeParticipantAsync(s, eventId, ct);
            return status != CheckinItemStatus.Ok ? new CheckinConfirmationResult(status) : new(CheckinItemStatus.Ok, await ConfirmationStateAsync(eventId, s.UserId, ct));
        }, () => new CheckinConfirmationResult(CheckinItemStatus.Failed));

    /// <summary>本人の確認を記録する。読取（または受付）がまだ無ければ409（notRequested）、項目が変わっていれば409（itemsChanged）。</summary>
    public async Task<CheckinConfirmationResult> ConfirmAsync(AccountPasskeySession s, string eventId, string itemsHash, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var status = await AuthorizeParticipantAsync(s, eventId, ct);
                if (status != CheckinItemStatus.Ok) { await transaction.RollbackAsync(ct); return new(status); }
                var state = await ConfirmationStateAsync(eventId, s.UserId, ct);
                if (state.Items.Length == 0) { await transaction.RollbackAsync(ct); return new(CheckinItemStatus.Conflict, Code: "noItems"); }
                if (!state.Requested) { await transaction.RollbackAsync(ct); return new(CheckinItemStatus.Conflict, Code: "notRequested"); }
                if (state.ItemsHash != itemsHash) { await transaction.RollbackAsync(ct); return new(CheckinItemStatus.Conflict, state, "itemsChanged"); }
                if (state.Confirmed) { await transaction.RollbackAsync(ct); return new(CheckinItemStatus.Ok, state); } // 確認済み：何も書かない
                var now = ProfileQrService.Format(clock.GetUtcNow());
                var user = s.UserId;
                var updated = await db.EventCheckinConfirmations.Where(c => c.EventId == eventId && c.UserId == user)
                    .ExecuteUpdateAsync(u => u.SetProperty(c => c.ConfirmedAt, now).SetProperty(c => c.ItemsHash, itemsHash), ct);
                if (updated == 0) db.EventCheckinConfirmations.Add(new EventCheckinConfirmation { EventId = eventId, UserId = user, ConfirmedAt = now, ItemsHash = itemsHash });
                // 監査：確認した事実だけ（EntityIdはイベントID）。項目の文言は書かない。
                db.Audits.Add(new Audit { ActorId = user, Action = ConfirmedAction, EntityId = eventId, At = clock.GetUtcNow().ToUnixTimeSeconds() });
                if (await db.SaveChangesAsync(ct) != (updated == 0 ? 2 : 1)) { await transaction.RollbackAsync(ct); return new(CheckinItemStatus.Failed); }
                db.ChangeTracker.Clear();
                var after = await ConfirmationStateAsync(eventId, user, ct);
                await transaction.CommitAsync(ct);
                return new(CheckinItemStatus.Ok, after);
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                await transaction.RollbackAsync(ct);
                return new(CheckinItemStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>管理者向け：項目と、本人の確認の一覧（今の項目に対して確認済みかどうかの印つき）。値はユーザーIDと時刻だけ。</summary>
    public Task<CheckinConfirmationListResult> ListConfirmationsAsync(AccountPasskeySession s, string eventId, CancellationToken ct) =>
        ReadScopeAsync(async () =>
        {
            var status = await AuthorizeEventAsync(s, eventId, ct);
            if (status != CheckinItemStatus.Ok) return new CheckinConfirmationListResult(status);
            var items = await EventItemsAsync(eventId, ct);
            var hash = CheckinItemRules.Version(items);
            var rows = await db.EventCheckinConfirmations.AsNoTracking().Where(c => c.EventId == eventId).ToListAsync(ct);
            return new CheckinConfirmationListResult(CheckinItemStatus.Ok, items, hash,
                rows.OrderBy(r => r.UserId, StringComparer.Ordinal).Select(r => new CheckinConfirmationRow(r.UserId, r.ConfirmedAt, r.ItemsHash == hash)).ToArray());
        }, () => new CheckinConfirmationListResult(CheckinItemStatus.Failed));
}
