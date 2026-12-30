using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum ProfileQuestionStatus { Ok, Unauthorized, Forbidden, Conflict, Invalid, Failed }

/// <summary>設問1件の検証済み入力。既存は <c>Id</c>、新規は null（IDはサーバーが生成する）。</summary>
public sealed record ProfileQuestionInput(string? Id, string Text, string Type, bool Enabled);

/// <summary>検証済みの設問保存入力。<c>Questions</c> は全件（並び順＝配列順）、<c>Deleted</c> は明示した削除対象。</summary>
public sealed record ProfileQuestionSaveInput(string OperationId, string ExpectedVersion, ProfileQuestionInput[] Questions, string[] Deleted);

public sealed record ProfileQuestionItem(string Id, string Text, string Type, bool Enabled, bool HasAnswers);
public sealed record ProfileQuestionState(ProfileQuestionItem[] Questions, string Version);
public sealed record ProfileQuestionResult(ProfileQuestionStatus Status, ProfileQuestionState? State = null, string? CurrentVersion = null, string? Code = null);

public sealed class ProfileQuestionInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// プロフィール設問保存の入力検査（WP13 PR③）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 質問文は trim 後1〜200字（保存モデルのCHECKと同じ）、生きている設問は50件までは暫定値。重複した質問文は拒否しない（暫定）。
/// 「必須」は保存モデルにもmockにも列が無いので作らない。
/// </summary>
public static class ProfileQuestionEditRules
{
    public const int TextMax = 200, CountMax = 50, DeletedMax = 200, IdMax = 128;
    static readonly string[] Fields = ["operationId", "expectedVersion", "questions", "deleted"];
    static readonly string[] ItemFields = ["id", "text", "type", "enabled"];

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

    static string Id(JsonElement e, string code)
    {
        if (e.ValueKind != JsonValueKind.String || e.GetString() is not { Length: >= 1 and <= IdMax } s || !Clean(s)) throw new ProfileQuestionInputException(code);
        return s;
    }

    public static ProfileQuestionSaveInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new ProfileQuestionInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new ProfileQuestionInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;

        var op = P("operationId");
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new ProfileQuestionInputException("operationId");
        var version = P("expectedVersion");
        if (version.ValueKind != JsonValueKind.String || version.GetString() is not { Length: 64 } versionText || !versionText.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new ProfileQuestionInputException("expectedVersion");

        var questions = P("questions");
        if (questions.ValueKind != JsonValueKind.Array) throw new ProfileQuestionInputException("questions");
        if (questions.GetArrayLength() > CountMax) throw new ProfileQuestionInputException("count");
        var items = new List<ProfileQuestionInput>();
        foreach (var item in questions.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new ProfileQuestionInputException("questions");
            var fields = item.EnumerateObject().ToArray();
            if (fields.Length != ItemFields.Length || fields.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != ItemFields.Length ||
                !ItemFields.All(f => fields.Any(x => x.Name == f))) throw new ProfileQuestionInputException("questions");
            JsonElement F(string name) => fields.Single(f => f.Name == name).Value;
            var idElement = F("id");
            var id = idElement.ValueKind == JsonValueKind.Null ? null : Id(idElement, "questionId");
            var textElement = F("text");
            if (textElement.ValueKind != JsonValueKind.String) throw new ProfileQuestionInputException("text");
            var text = textElement.GetString()!.Trim();
            if (text.Length is < 1 or > TextMax || !Clean(text)) throw new ProfileQuestionInputException("text");
            var typeElement = F("type");
            if (typeElement.ValueKind != JsonValueKind.String || typeElement.GetString() is not ("YesNo" or "Text")) throw new ProfileQuestionInputException("type");
            var enabledElement = F("enabled");
            if (enabledElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ProfileQuestionInputException("enabled");
            items.Add(new ProfileQuestionInput(id, text, typeElement.GetString()!, enabledElement.GetBoolean()));
        }
        if (items.Where(i => i.Id is not null).Select(i => i.Id).Distinct(StringComparer.Ordinal).Count() != items.Count(i => i.Id is not null)) throw new ProfileQuestionInputException("questionId");

        var deletedElement = P("deleted");
        if (deletedElement.ValueKind != JsonValueKind.Array || deletedElement.GetArrayLength() > DeletedMax) throw new ProfileQuestionInputException("deleted");
        var deleted = deletedElement.EnumerateArray().Select(x => Id(x, "deleted")).ToArray();
        if (deleted.Distinct(StringComparer.Ordinal).Count() != deleted.Length) throw new ProfileQuestionInputException("deleted");
        if (deleted.Any(d => items.Any(i => i.Id == d))) throw new ProfileQuestionInputException("questionId"); // 残す設問と削除対象の両方に挙げられている

        return new ProfileQuestionSaveInput(opGuid.ToString("D"), versionText, items.ToArray(), deleted);
    }
}

/// <summary>
/// 全体管理者によるサイト共通のプロフィール設問の管理（WP13 PR③）。権限は毎回DBの <c>Users.IsAdmin</c> で確認し、claimを信用しない。
/// BEGIN IMMEDIATE の1トランザクション：セッション再確認 → 全体管理者の再確認 → 冪等照合 → 内容版の照合（409）→
/// 設問IDの突き合わせ（400）→ 回答の参照確認（409）→ 反映（行数確認）→ Audits → コミット。途中失敗は全体を巻き戻す。
/// 回答（<c>ProfileAnswers</c>）には一切書かず、値も読まない（存在の判定は <c>QuestionId</c> 列だけ）。停止・改名・並べ替えでも回答は残る。
/// <c>ProfileQuestions</c> に <c>DeletedAt</c> が無いので、削除は回答の行が1件も無い設問だけを物理削除する（外部キーのRestrictが最後の防壁）。
/// 版：全行（Id・Text・Type・Enabled・SortOrder・RowVersion）の正規形のSHA-256。変わった行だけ <c>RowVersion</c> を+1する（改名A→B→Aでも版が戻らない）。
/// 本人の回答保存は設問の行に書かないので、この版を動かさない。
/// 冪等性（migrationなし）：<c>Audits.Id = "evf:" + H(actor|operationId) + ":" + H(要求の正規形)</c>（複数行は接尾辞 <c>#n</c>）。
/// </summary>
public sealed class ProfileQuestionEditService(ApplicationDbContext db, TimeProvider clock)
{
    public const string UpdatedAction = "ProfileQuestionUpdated", EnabledAction = "ProfileQuestionEnabledChanged", MovedAction = "ProfileQuestionMoved", DeletedAction = "ProfileQuestionDeleted";
    const string KeyPrefix = "evf:";

    sealed class Abort(ProfileQuestionResult result) : Exception { public ProfileQuestionResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    /// <summary>内容版：全行（ID順）の正規形のSHA-256（hex）。</summary>
    public static string Version(IEnumerable<ProfileQuestion> rows) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            rows.OrderBy(q => q.Id, StringComparer.Ordinal).Select(q => new object?[] { q.Id, q.Text, q.Type, q.Enabled, q.SortOrder, q.RowVersion })))));

    static string Canonical(ProfileQuestionSaveInput i) => JsonSerializer.Serialize(new object?[]
    {
        i.ExpectedVersion,
        i.Questions.Select(q => new object?[] { q.Id, q.Text, q.Type, q.Enabled }), // 並びも要求の内容
        i.Deleted.Order(StringComparer.Ordinal).ToArray()
    });

    // 通常セッションの再確認（Enabled・メール確認・SecurityStamp・失効）と、現在のDBの全体管理者権限。
    async Task<ProfileQuestionStatus> AuthorizeCoreAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return ProfileQuestionStatus.Unauthorized;
        return user.IsAdmin ? ProfileQuestionStatus.Ok : ProfileQuestionStatus.Forbidden;
    }

    // 回答の行が1件以上ある設問のId。値（Value）は選択しない。
    async Task<HashSet<string>> AnsweredAsync(string[] questionIds, CancellationToken ct) =>
        (await db.ProfileAnswers.AsNoTracking().Where(a => questionIds.Contains(a.QuestionId)).Select(a => a.QuestionId).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

    async Task<ProfileQuestionState> StateAsync(CancellationToken ct)
    {
        var rows = await db.ProfileQuestions.AsNoTracking().ToListAsync(ct);
        var ordered = rows.OrderBy(q => q.SortOrder).ThenBy(q => q.Id, StringComparer.Ordinal).ToArray();
        var answered = await AnsweredAsync(ordered.Select(q => q.Id).ToArray(), ct);
        return new(ordered.Select(q => new ProfileQuestionItem(q.Id, q.Text, q.Type, q.Enabled, answered.Contains(q.Id))).ToArray(), Version(rows));
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／403の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<ProfileQuestionStatus> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct)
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
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return ProfileQuestionStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<ProfileQuestionResult> ReadAsync(AccountPasskeySession s, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var status = await AuthorizeCoreAsync(s, ct);
            if (status != ProfileQuestionStatus.Ok) return new(status);
            var state = await StateAsync(ct);
            await snapshot.CommitAsync(ct);
            return new(ProfileQuestionStatus.Ok, state);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(ProfileQuestionStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<ProfileQuestionResult> SaveAsync(AccountPasskeySession s, ProfileQuestionSaveInput input, CancellationToken ct)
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
                return new(ProfileQuestionStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<ProfileQuestionResult> SaveCoreAsync(AccountPasskeySession s, ProfileQuestionSaveInput input, CancellationToken ct)
    {
        var auth = await AuthorizeCoreAsync(s, ct);
        if (auth != ProfileQuestionStatus.Ok) throw new Abort(new(auth));
        var now = clock.GetUtcNow();

        // 冪等再送：同じ（操作者, operationId）の記録があれば、要求の正規形が一致するときだけ現在の状態を返す。
        var prefix = KeyPrefix + H(s.UserId + "|" + input.OperationId) + ":";
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).ToListAsync(ct);
        previous = previous.Where(a => a.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            if (previous.Any(a => a == key || a.StartsWith(key + "#", StringComparison.Ordinal))) return new(ProfileQuestionStatus.Ok, await StateAsync(ct));
            throw new Abort(new(ProfileQuestionStatus.Conflict, Code: "operationId"));
        }

        var rows = await db.ProfileQuestions.AsNoTracking().ToListAsync(ct);
        var currentVersion = Version(rows);
        if (currentVersion != input.ExpectedVersion) throw new Abort(new(ProfileQuestionStatus.Conflict, CurrentVersion: currentVersion, Code: "profileQuestionVersion"));

        // ---- 設問IDの突き合わせ。不明のID・全件一覧の不一致（消し忘れ＝削除にしない）は400。
        var live = rows.ToDictionary(q => q.Id, StringComparer.Ordinal);
        var deletedSet = input.Deleted.ToHashSet(StringComparer.Ordinal);
        var existingInput = input.Questions.Where(q => q.Id is not null).ToList();
        if (input.Deleted.Any(d => !live.ContainsKey(d)) || existingInput.Any(q => !live.ContainsKey(q.Id!)) ||
            live.Keys.Any(id => !deletedSet.Contains(id) && existingInput.All(q => q.Id != id)))
            throw new Abort(new(ProfileQuestionStatus.Invalid, Code: "questionId"));
        if (existingInput.Any(q => live[q.Id!].Type != q.Type)) throw new Abort(new(ProfileQuestionStatus.Invalid, Code: "type")); // 作成後に形式（種類）は変えない

        // ---- 回答の保護。回答の行が1件以上ある設問は削除しない。
        if (input.Deleted.Length > 0 && (await AnsweredAsync(input.Deleted, ct)).Count > 0) throw new Abort(new(ProfileQuestionStatus.Conflict, Code: "questionAnswered"));

        // ---- 反映後の姿。並び順は配列順（0..n-1）。生き残る既存行の相対順が変わらず新規も無ければ、SortOrder は書き換えない。
        var storedOrder = live.Values.Where(q => !deletedSet.Contains(q.Id)).OrderBy(q => q.SortOrder).ThenBy(q => q.Id, StringComparer.Ordinal).Select(q => q.Id).ToArray();
        var orderChanged = !storedOrder.SequenceEqual(existingInput.Select(q => q.Id!), StringComparer.Ordinal);
        var created = new List<ProfileQuestion>();
        var edits = new List<(ProfileQuestion Stored, ProfileQuestionInput Next, int Sort)>();
        var actions = new List<(string Action, string EntityId)>();
        int stopped = 0, resumed = 0; var renames = new List<(string Old, string New)>();
        var renumber = orderChanged || input.Questions.Any(q => q.Id is null);
        for (var i = 0; i < input.Questions.Length; i++)
        {
            var q = input.Questions[i];
            if (q.Id is null)
            {
                var row = new ProfileQuestion { Id = Guid.NewGuid().ToString(), Text = q.Text, Type = q.Type, Enabled = q.Enabled, SortOrder = i, RowVersion = 0 };
                created.Add(row);
                actions.Add((UpdatedAction, row.Id));
                if (!q.Enabled) { actions.Add((EnabledAction, row.Id)); stopped++; }
                continue;
            }
            var stored = live[q.Id];
            var sort = renumber ? i : stored.SortOrder;
            if (stored.Text == q.Text && stored.Enabled == q.Enabled && stored.SortOrder == sort) continue;
            edits.Add((stored, q, sort));
            if (stored.Text != q.Text) { actions.Add((UpdatedAction, stored.Id)); renames.Add((stored.Text, q.Text)); }
            if (stored.Enabled != q.Enabled) { actions.Add((EnabledAction, stored.Id)); if (q.Enabled) resumed++; else stopped++; }
        }
        actions.AddRange(input.Deleted.Select(id => (DeletedAction, id)));
        if (orderChanged) actions.Add((MovedAction, "site"));
        if (edits.Count == 0 && created.Count == 0 && input.Deleted.Length == 0) return new(ProfileQuestionStatus.Ok, await StateAsync(ct)); // 変更なし：版も監査も書かない

        // ---- 反映。削除は回答が無いことを条件に含め（二重の防御）、行数を確認する。回答テーブルには書かない。
        foreach (var id in input.Deleted)
        {
            var count = await db.ProfileQuestions.Where(q => q.Id == id && !db.ProfileAnswers.Any(a => a.QuestionId == id)).ExecuteDeleteAsync(ct);
            if (count != 1) throw new Abort(new(ProfileQuestionStatus.Failed));
        }
        foreach (var (stored, next, sort) in edits)
        {
            // 変わった行だけ RowVersion を+1する。読んだ時点の RowVersion も更新条件に含める。
            var count = await db.ProfileQuestions.Where(q => q.Id == stored.Id && q.RowVersion == stored.RowVersion)
                .ExecuteUpdateAsync(u => u.SetProperty(q => q.Text, next.Text).SetProperty(q => q.Enabled, next.Enabled).SetProperty(q => q.SortOrder, sort)
                    .SetProperty(q => q.RowVersion, stored.RowVersion + 1), ct);
            if (count != 1) throw new Abort(new(ProfileQuestionStatus.Failed));
        }
        if (created.Count > 0)
        {
            db.ProfileQuestions.AddRange(created);
            if (await db.SaveChangesAsync(ct) != created.Count) throw new Abort(new(ProfileQuestionStatus.Failed));
            db.ChangeTracker.Clear();
        }

        // ---- 監査：操作の事実（設問IDまたは site）と、先頭の行にだけサーバーが組み立てた要約（Detail。N04）。同じコミット。
        // 要約＝追加・改名・使用停止・再開・削除の件数と並べ替えの有無、改名は旧→新の設問文（各40字）だけ。追加・削除した設問文・回答は書かない。
        var counts = new List<string>();
        if (created.Count > 0) counts.Add("追加" + created.Count);
        if (renames.Count > 0) counts.Add("改名" + renames.Count);
        if (stopped > 0) counts.Add("使用停止" + stopped);
        if (resumed > 0) counts.Add("再開" + resumed);
        if (input.Deleted.Length > 0) counts.Add("削除" + input.Deleted.Length);
        var summary = new List<string>();
        if (counts.Count > 0) summary.Add("プロフィール設問 " + string.Join("・", counts));
        if (orderChanged) summary.Add("並べ替え");
        summary.AddRange(renames.Select(x => "改名：" + AuditDetailText.Name(x.Old) + " → " + AuditDetailText.Name(x.New)));
        var detail = summary.Count == 0 ? null : AuditDetailText.Summary(summary.ToArray());
        var at = now.ToUnixTimeSeconds();
        // 操作履歴の状態データ：設問文・種類・使用中（回答は入れない）。追加は操作前なし、削除は操作後なし。
        static string? QState(string text, string type, bool enabled) => AuditState.Build(("設問文", text), ("種類", type), ("使用", enabled ? "使用中" : "停止中"));
        var beforeOf = edits.ToDictionary(x => x.Stored.Id, x => QState(x.Stored.Text, x.Stored.Type, x.Stored.Enabled), StringComparer.Ordinal);
        var afterOf = edits.ToDictionary(x => x.Stored.Id, x => QState(x.Next.Text, x.Next.Type, x.Next.Enabled), StringComparer.Ordinal);
        foreach (var c in created) afterOf[c.Id] = QState(c.Text, c.Type, c.Enabled);
        foreach (var d in input.Deleted) beforeOf[d] = QState(live[d].Text, live[d].Type, live[d].Enabled);
        for (var i = 0; i < actions.Count; i++)
            db.Audits.Add(new Audit { Id = i == 0 ? key : key + "#" + i, ActorId = s.UserId, Action = actions[i].Action, EntityId = actions[i].EntityId, Detail = i == 0 ? detail : null,
                BeforeState = beforeOf.GetValueOrDefault(actions[i].EntityId), AfterState = afterOf.GetValueOrDefault(actions[i].EntityId), At = at });
        if (await db.SaveChangesAsync(ct) != actions.Count) throw new Abort(new(ProfileQuestionStatus.Failed));
        db.ChangeTracker.Clear();

        return new(ProfileQuestionStatus.Ok, await StateAsync(ct));
    }
}
