using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>プリセット1件の検証済み入力。<c>Id</c> が null なら新規（IDはサーバーが生成）。名前はtrim済み。</summary>
public sealed record PartPresetInput(string? Id, string Name, string Category);
/// <summary>検証済みのプリセット保存入力。<c>Presets</c> の順序がそのまま表示順で、配列に無い既存のプリセットは削除（論理削除）扱い。</summary>
public sealed record PartPresetSaveInput(string OperationId, long Version, PartPresetInput[] Presets);
public sealed record PartPresetResult(EventAdminStatus Status, long Version = 0, PresetChoice[]? Presets = null, string? Code = null, long? CurrentVersion = null);

public sealed class PartPresetInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// プリセット保存の入力検査（WP11 PR①）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 名前40字（採用mockのsafeNameと保存モデルのCHECKに合わせる）・50件は暫定値（イベント作成エディターの上限と同じ）。0件は許す。
/// </summary>
public static class PartPresetEditRules
{
    public const int NameMax = 40, PresetsMax = 50, IdMax = 64;
    static readonly string[] Fields = ["operationId", "version", "presets"];
    static readonly string[] ItemFields = ["id", "name", "category"];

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

    public static PartPresetSaveInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new PartPresetInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new PartPresetInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;

        var op = P("operationId");
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new PartPresetInputException("operationId");
        var versionElement = P("version");
        if (versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt64(out var version) || version is < 0 or > (1L << 53)) throw new PartPresetInputException("version");

        var presets = P("presets");
        if (presets.ValueKind != JsonValueKind.Array) throw new PartPresetInputException("body");
        if (presets.GetArrayLength() > PresetsMax) throw new PartPresetInputException("count");
        var items = new List<PartPresetInput>();
        foreach (var item in presets.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new PartPresetInputException("body");
            var fields = item.EnumerateObject().ToArray();
            if (fields.Length != ItemFields.Length || fields.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != ItemFields.Length || !ItemFields.All(f => fields.Any(x => x.Name == f)))
                throw new PartPresetInputException("body");
            JsonElement F(string name) => fields.Single(f => f.Name == name).Value;
            string? id = null;
            var idElement = F("id");
            if (idElement.ValueKind != JsonValueKind.Null)
            {
                if (idElement.ValueKind != JsonValueKind.String || idElement.GetString() is not { Length: >= 1 and <= IdMax } s || !Clean(s)) throw new PartPresetInputException("presetId");
                id = s;
            }
            var nameElement = F("name");
            if (nameElement.ValueKind != JsonValueKind.String) throw new PartPresetInputException("name");
            var name = nameElement.GetString()!.Trim();
            // mockのsafeName：1〜40文字で < > & 引用符 | 改行を含まない。
            if (name.Length is < 1 or > NameMax || !Clean(name) || name.IndexOfAny(['<', '>', '&', '"', '\'', '|', '\r', '\n']) >= 0) throw new PartPresetInputException("name");
            var categoryElement = F("category");
            if (categoryElement.ValueKind != JsonValueKind.String || categoryElement.GetString() is not ("Sing" or "Play")) throw new PartPresetInputException("category");
            items.Add(new PartPresetInput(id, name, categoryElement.GetString()!));
        }
        var ids = items.Where(i => i.Id is not null).Select(i => i.Id).ToArray();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) throw new PartPresetInputException("presetId");
        if (items.Select(i => EventCreationRules.Normalize(i.Name)).Distinct(StringComparer.Ordinal).Count() != items.Count) throw new PartPresetInputException("duplicate");
        return new PartPresetSaveInput(opGuid.ToString("D"), version, items.ToArray());
    }
}

/// <summary>
/// 全体管理者によるパートのプリセット管理（WP11 PR①）。追加・改名・分類変更・削除（論理削除）・並び替えを、配列1つの一括保存で行う。
/// 権限は毎回DBの <c>Users.IsAdmin</c> で確認し、claimを信用しない。
/// BEGIN IMMEDIATE の1トランザクション：セッション再確認 → 全体管理者の再確認 → 冪等照合 → 版（<c>PartPresetState.RowVersion</c>）照合（409）→
/// 保存済みとの突き合わせ（不明・削除済みのIDは400）→ 反映（行数確認）→ <b>実際に変更があったときだけ</b> 版を+1 → Audits → コミット。途中失敗は全体を巻き戻す。
/// 反映順は、名前の部分一意索引（<c>DeletedAt IS NULL</c> の <c>NormalizedName</c>）を一時的にも破らないよう
/// ①削除 → ②改名する行の <c>NormalizedName</c> を一時値（<c>~tmp:</c>＋Id。大文字化した名前は小文字の <c>t</c> を含まないので実名と衝突しない）へ → ③最終値へ → ④新規追加。
/// <c>SessionEvents</c>・<c>EventPartDefinitions</c>・<c>SongParts</c> には書かない（コピー済みの定義へは波及しない。<c>SourcePresetId</c> にFKは無い）。
/// 冪等性（migrationなし）：<c>Audits.Id = "evs:" + H(actor|operationId) + ":" + H(要求の正規形)</c>（複数行は接尾辞 <c>#n</c>）。
/// 変更が無い保存は版も監査も書かない（そのため同じoperationIdの再利用は検出されない）。
/// </summary>
public sealed class PartPresetEditService(ApplicationDbContext db, TimeProvider clock)
{
    public const string UpdatedAction = "PartPresetUpdated", MovedAction = "PartPresetMoved", DeletedAction = "PartPresetDeleted";
    const string KeyPrefix = "evs:";

    sealed class Abort(PartPresetResult result) : Exception { public PartPresetResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    /// <summary>要求の正規形（配列の順序＝表示順なので順序を保つ。名前は正規化名と原文の両方）。</summary>
    static string Canonical(PartPresetSaveInput i) => JsonSerializer.Serialize(new object?[]
    {
        i.Version, i.Presets.Select(p => new[] { p.Id, EventCreationRules.Normalize(p.Name), p.Name, p.Category }).ToArray()
    });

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
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventAdminStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<PartPresetResult> SaveAsync(AccountPasskeySession s, PartPresetSaveInput input, CancellationToken ct)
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

    async Task<long> VersionAsync(CancellationToken ct) =>
        await db.PartPresetStates.AsNoTracking().Where(x => x.Id == 1).Select(x => (long?)x.RowVersion).SingleOrDefaultAsync(ct) ?? 0;

    async Task<PartPresetResult> CurrentAsync(CancellationToken ct)
    {
        var presets = (await db.PartPresets.AsNoTracking().Where(p => p.DeletedAt == null).ToListAsync(ct))
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Id, StringComparer.Ordinal).Select(p => new PresetChoice(p.Id, p.Name, p.Category)).ToArray();
        return new(EventAdminStatus.Ok, await VersionAsync(ct), presets);
    }

    async Task<PartPresetResult> SaveCoreAsync(AccountPasskeySession s, PartPresetSaveInput input, CancellationToken ct)
    {
        var auth = await AuthorizeCoreAsync(s, ct);
        if (auth != EventAdminStatus.Ok) throw new Abort(new(auth));

        // 冪等再送：同じ（操作者, operationId）の記録があれば、要求の正規形が一致するときだけ現在の状態を返す。
        var prefix = KeyPrefix + H(s.UserId + "|" + input.OperationId) + ":";
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).ToListAsync(ct);
        previous = previous.Where(a => a.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            if (previous.Any(a => a == key || a.StartsWith(key + "#", StringComparison.Ordinal))) return await CurrentAsync(ct);
            throw new Abort(new(EventAdminStatus.Conflict, Code: "operationId"));
        }

        var currentVersion = await VersionAsync(ct);
        if (currentVersion != input.Version) throw new Abort(new(EventAdminStatus.Conflict, Code: "presetVersion", CurrentVersion: currentVersion));

        // ---- 保存済みとの突き合わせ。不明・削除済みのIDは400。拒否では何も書かない。
        var stored = (await db.PartPresets.AsNoTracking().Where(p => p.DeletedAt == null).ToListAsync(ct))
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        var byId = stored.ToDictionary(p => p.Id, StringComparer.Ordinal);
        if (input.Presets.Any(p => p.Id is not null && !byId.ContainsKey(p.Id))) throw new Abort(new(EventAdminStatus.Invalid, Code: "presetId"));
        if (input.Presets.Length > PartPresetEditRules.PresetsMax) throw new Abort(new(EventAdminStatus.Invalid, Code: "count"));

        // ---- 差分。変更の種類ごとに行を集める。
        var keptIds = input.Presets.Where(p => p.Id is not null).Select(p => p.Id!).ToHashSet(StringComparer.Ordinal);
        var deleted = stored.Where(p => !keptIds.Contains(p.Id)).ToList();
        var added = input.Presets.Select((p, index) => (Input: p, Index: index)).Where(x => x.Input.Id is null).ToList();
        var edited = new List<(PartPreset Stored, PartPresetInput Input, int Index)>(); // 名前（原文）または分類が変わる行
        var renormalized = new List<PartPreset>(); // NormalizedName が変わる行（一時値を経由する）
        for (var index = 0; index < input.Presets.Length; index++)
        {
            var p = input.Presets[index];
            if (p.Id is null) continue;
            var row = byId[p.Id];
            if (row.Name != p.Name || row.Category != p.Category) edited.Add((row, p, index));
            if (row.NormalizedName != EventCreationRules.Normalize(p.Name)) renormalized.Add(row);
        }
        // 並び替え：残る既存行どうしの相対順が変わったか（追加・削除による絶対値のずれは並び替えではない）。
        var keptStoredOrder = stored.Where(p => keptIds.Contains(p.Id)).Select(p => p.Id);
        var keptInputOrder = input.Presets.Where(p => p.Id is not null).Select(p => p.Id!);
        var moved = !keptStoredOrder.SequenceEqual(keptInputOrder, StringComparer.Ordinal);
        var changed = deleted.Count > 0 || added.Count > 0 || edited.Count > 0 || moved;
        if (!changed) return await CurrentAsync(ct); // 変更なしの保存は版も監査も動かさず200（冪等）

        // ---- 反映。①削除 → ②改名する行を一時値へ → ③最終値へ → ④新規。
        var now = clock.GetUtcNow();
        var deletedAt = ProfileQrService.Format(now);
        foreach (var p in deleted)
        {
            var rows = await db.PartPresets.Where(x => x.Id == p.Id && x.DeletedAt == null).ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, deletedAt), ct);
            if (rows != 1) throw new Abort(new(EventAdminStatus.Failed));
        }
        foreach (var p in renormalized)
        {
            var temporary = "~tmp:" + p.Id;
            var rows = await db.PartPresets.Where(x => x.Id == p.Id && x.DeletedAt == null).ExecuteUpdateAsync(u => u.SetProperty(x => x.NormalizedName, temporary), ct);
            if (rows != 1) throw new Abort(new(EventAdminStatus.Failed));
        }
        for (var index = 0; index < input.Presets.Length; index++)
        {
            var p = input.Presets[index];
            if (p.Id is null) continue;
            var row = byId[p.Id];
            var normalized = EventCreationRules.Normalize(p.Name);
            if (row.Name == p.Name && row.NormalizedName == normalized && row.Category == p.Category && row.SortOrder == index) continue;
            var position = index;
            var rows = await db.PartPresets.Where(x => x.Id == p.Id && x.DeletedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Name, p.Name).SetProperty(x => x.NormalizedName, normalized).SetProperty(x => x.Category, p.Category).SetProperty(x => x.SortOrder, position), ct);
            if (rows != 1) throw new Abort(new(EventAdminStatus.Failed));
        }
        var createdIds = new List<string>();
        var createdInputs = new Dictionary<string, PartPresetInput>(StringComparer.Ordinal);
        foreach (var (p, index) in added)
        {
            var id = Guid.NewGuid().ToString();
            createdIds.Add(id); createdInputs[id] = p;
            db.PartPresets.Add(new PartPreset { Id = id, Name = p.Name, NormalizedName = EventCreationRules.Normalize(p.Name), Category = p.Category, SortOrder = index });
        }
        if (createdIds.Count > 0)
        {
            if (await db.SaveChangesAsync(ct) != createdIds.Count) throw new Abort(new(EventAdminStatus.Failed));
            db.ChangeTracker.Clear();
        }

        // ---- 版：実際に変更があったときだけ+1。行が無い（想定外）ときは作る。
        if (await db.PartPresetStates.AnyAsync(x => x.Id == 1, ct))
        {
            if (await db.PartPresetStates.Where(x => x.Id == 1 && x.RowVersion == input.Version).ExecuteUpdateAsync(u => u.SetProperty(x => x.RowVersion, input.Version + 1), ct) != 1)
                throw new Abort(new(EventAdminStatus.Failed));
        }
        else
        {
            db.PartPresetStates.Add(new PartPresetState { Id = 1, RowVersion = input.Version + 1 });
            if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventAdminStatus.Failed));
            db.ChangeTracker.Clear();
        }

        // ---- 監査：操作の事実（プリセットIDまたは site）と、先頭の行にだけサーバーが組み立てた要約（Detail。N04）。同じコミット。
        // 要約＝追加・改名・分類変更・削除の件数と並べ替えの有無、改名は旧→新の名称（各40字）だけ。追加・削除した名称は書かない。
        var counts = new List<string>();
        if (createdIds.Count > 0) counts.Add("追加" + createdIds.Count);
        var renames = edited.Where(x => x.Stored.Name != x.Input.Name).ToList();
        if (renames.Count > 0) counts.Add("改名" + renames.Count);
        var categoryChanges = edited.Count(x => x.Stored.Category != x.Input.Category);
        if (categoryChanges > 0) counts.Add("分類変更" + categoryChanges);
        if (deleted.Count > 0) counts.Add("削除" + deleted.Count);
        var summary = new List<string>();
        if (counts.Count > 0) summary.Add("プリセット " + string.Join("・", counts));
        if (moved) summary.Add("並べ替え");
        summary.AddRange(renames.Select(x => "改名：" + AuditDetailText.Name(x.Stored.Name) + " → " + AuditDetailText.Name(x.Input.Name)));
        var detail = summary.Count == 0 ? null : AuditDetailText.Summary(summary.ToArray());
        var actions = new List<(string Action, string EntityId)>();
        actions.AddRange(createdIds.Select(id => (UpdatedAction, id)));
        actions.AddRange(edited.Select(x => (UpdatedAction, x.Stored.Id)));
        actions.AddRange(deleted.Select(p => (DeletedAction, p.Id)));
        if (moved) actions.Add((MovedAction, "site"));
        var at = now.ToUnixTimeSeconds();
        var editedById = edited.ToDictionary(x => x.Stored.Id, StringComparer.Ordinal);
        var deletedById = deleted.ToDictionary(x => x.Id, StringComparer.Ordinal);
        for (var i = 0; i < actions.Count; i++)
        {
            var entity = actions[i].EntityId;
            string? stateBefore = null, stateAfter = null;
            if (createdInputs.TryGetValue(entity, out var made)) stateAfter = AuditState.Build(("名称", made.Name), ("分類", made.Category));
            else if (editedById.TryGetValue(entity, out var changedRow))
            {
                stateBefore = AuditState.Build(("名称", changedRow.Stored.Name), ("分類", changedRow.Stored.Category));
                stateAfter = AuditState.Build(("名称", changedRow.Input.Name), ("分類", changedRow.Input.Category));
            }
            else if (deletedById.TryGetValue(entity, out var gone)) stateBefore = AuditState.Build(("名称", gone.Name), ("分類", gone.Category));
            db.Audits.Add(new Audit { Id = i == 0 ? key : key + "#" + i, ActorId = s.UserId, Action = actions[i].Action, EntityId = entity, Detail = i == 0 ? detail : null, At = at, BeforeState = stateBefore, AfterState = stateAfter });
        }
        if (await db.SaveChangesAsync(ct) != actions.Count) throw new Abort(new(EventAdminStatus.Failed));
        db.ChangeTracker.Clear();
        return await CurrentAsync(ct);
    }
}
