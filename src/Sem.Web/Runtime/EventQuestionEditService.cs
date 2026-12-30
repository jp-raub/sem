using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum EventQuestionStatus { Ok, Unauthorized, NotFound, Conflict, Invalid, Failed }

/// <summary>設問1件の検証済み入力。既存は <c>Id</c>、新規は null（IDはサーバーが生成する）。</summary>
public sealed record QuestionInput(string? Id, string Text, string Type, bool Required, bool Disabled, bool Public, bool PublicText);

/// <summary>検証済みの設問保存入力。<c>Questions</c> は全件（並び順＝配列順）、<c>Deleted</c> は明示した削除対象。</summary>
public sealed record EventQuestionSaveInput(string OperationId, string ExpectedVersion, QuestionInput[] Questions, string[] Deleted);

public sealed record QuestionItem(string Id, string Text, string Type, bool Required, bool Disabled, bool Public, bool PublicText, bool HasAnswers);
public sealed record EventQuestionState(QuestionItem[] Questions, string QuestionVersion);
public sealed record EventQuestionResult(EventQuestionStatus Status, EventQuestionState? State = null, string? CurrentVersion = null, string? Code = null);

public sealed class EventQuestionInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// 設問保存の入力検査（WP13 PR①）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 質問文は trim 後1〜200字（保存モデルのCHECKと同じ）、生きている設問は50件までは暫定値。
/// </summary>
public static class EventQuestionEditRules
{
    public const int TextMax = 200, CountMax = 50, DeletedMax = 200, IdMax = 128;
    static readonly string[] Fields = ["operationId", "expectedVersion", "questions", "deleted"];
    static readonly string[] ItemFields = ["id", "text", "type", "required", "disabled", "public", "publicText"];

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
        if (e.ValueKind != JsonValueKind.String || e.GetString() is not { Length: >= 1 and <= IdMax } s || !Clean(s)) throw new EventQuestionInputException(code);
        return s;
    }

    static bool Flag(JsonElement e, string code) =>
        e.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw new EventQuestionInputException(code) };

    public static EventQuestionSaveInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new EventQuestionInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new EventQuestionInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;

        var op = P("operationId");
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty)
            throw new EventQuestionInputException("operationId");
        var version = P("expectedVersion");
        if (version.ValueKind != JsonValueKind.String || version.GetString() is not { Length: 64 } versionText || !versionText.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new EventQuestionInputException("expectedVersion");

        var questions = P("questions");
        if (questions.ValueKind != JsonValueKind.Array) throw new EventQuestionInputException("questions");
        if (questions.GetArrayLength() > CountMax) throw new EventQuestionInputException("count");
        var items = new List<QuestionInput>();
        foreach (var item in questions.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new EventQuestionInputException("questions");
            var fields = item.EnumerateObject().ToArray();
            if (fields.Length != ItemFields.Length || fields.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != ItemFields.Length ||
                !ItemFields.All(f => fields.Any(x => x.Name == f))) throw new EventQuestionInputException("questions");
            JsonElement F(string name) => fields.Single(f => f.Name == name).Value;
            var idElement = F("id");
            var id = idElement.ValueKind == JsonValueKind.Null ? null : Id(idElement, "questionId");
            var textElement = F("text");
            if (textElement.ValueKind != JsonValueKind.String) throw new EventQuestionInputException("text");
            var text = textElement.GetString()!.Trim();
            if (text.Length is < 1 or > TextMax || !Clean(text)) throw new EventQuestionInputException("text");
            var typeElement = F("type");
            if (typeElement.ValueKind != JsonValueKind.String || typeElement.GetString() is not ("YesNo" or "Text")) throw new EventQuestionInputException("type");
            var type = typeElement.GetString()!;
            var required = Flag(F("required"), "required");
            var disabled = Flag(F("disabled"), "disabled");
            var isPublic = Flag(F("public"), "public");
            var publicText = Flag(F("publicText"), "publicText");
            // 保存モデルのCHECK（PublicText=0 OR (Type='Text' AND Public=1)）と同じ条件。
            if (publicText && !(type == "Text" && isPublic)) throw new EventQuestionInputException("publicText");
            items.Add(new QuestionInput(id, text, type, required, disabled, isPublic, publicText));
        }
        if (items.Where(i => i.Id is not null).Select(i => i.Id).Distinct(StringComparer.Ordinal).Count() != items.Count(i => i.Id is not null)) throw new EventQuestionInputException("questionId");

        var deletedElement = P("deleted");
        if (deletedElement.ValueKind != JsonValueKind.Array || deletedElement.GetArrayLength() > DeletedMax) throw new EventQuestionInputException("deleted");
        var deleted = deletedElement.EnumerateArray().Select(x => Id(x, "deleted")).ToArray();
        if (deleted.Distinct(StringComparer.Ordinal).Count() != deleted.Length) throw new EventQuestionInputException("deleted");
        if (deleted.Any(d => items.Any(i => i.Id == d))) throw new EventQuestionInputException("questionId"); // 残す設問と削除対象の両方に挙げられている

        return new EventQuestionSaveInput(opGuid.ToString("D"), versionText, items.ToArray(), deleted);
    }
}

/// <summary>
/// 担当管理者（または全体管理者）によるイベント設問の保存（WP13 PR①）。権限は毎回DBで確認し、claimを信用しない。
/// BEGIN IMMEDIATE の1トランザクション：セッション再確認 → 担当／全体管理者の再確認（非担当・不明は区別しない）→ 冪等照合 → 設問専用の内容版の照合（409）→
/// 設問IDの突き合わせ（400）→ 回答の参照確認（409）→ 反映（行数確認）→ Audits → コミット。途中失敗は全体を巻き戻す。
/// 回答（<c>EventQuestionAnswers</c>）には一切書かない。停止・改名・公開設定の変更でも回答は残り、削除は回答の行が1件も無い設問だけを <c>DeletedAt</c> で論理削除する。
/// 回答の値は読まない（存在の判定は <c>QuestionId</c> 列だけ）。概要の版（<c>SessionEvent.RowVersion</c>）・フェーズ・タイムテーブル・担当管理者には触れない。
/// 冪等性（migrationなし）：<c>Audits.Id = "evq:" + H(actor|eventId|operationId) + ":" + H(要求の正規形)</c>（複数行は接尾辞 <c>#n</c>）。
/// </summary>
public sealed class EventQuestionEditService(ApplicationDbContext db, TimeProvider clock)
{
    public const string UpdatedAction = "EventQuestionUpdated", EnabledAction = "EventQuestionEnabledChanged", MovedAction = "EventQuestionMoved",
        DeletedAction = "EventQuestionDeleted", VisibilityAction = "EventQuestionVisibilityChanged", BodyVisibilityAction = "EventQuestionBodyVisibilityChanged";
    const string KeyPrefix = "evq:";

    sealed class Abort(EventQuestionResult result) : Exception { public EventQuestionResult Result { get; } = result; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    /// <summary>設問専用の内容版：そのイベントの全行（削除済み含む・ID順）の正規形のSHA-256（hex）。</summary>
    public static string QuestionVersion(IEnumerable<EventQuestion> rows) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            rows.OrderBy(q => q.Id, StringComparer.Ordinal).Select(q => new object?[] { q.Id, q.Text, q.Type, q.Required, q.Disabled, q.Public, q.PublicText, q.SortOrder, q.DeletedAt })))));

    static string Canonical(EventQuestionSaveInput i) => JsonSerializer.Serialize(new object?[]
    {
        i.ExpectedVersion,
        i.Questions.Select(q => new object?[] { q.Id, q.Text, q.Type, q.Required, q.Disabled, q.Public, q.PublicText }), // 並びも要求の内容
        i.Deleted.Order(StringComparer.Ordinal).ToArray()
    });

    // 通常セッションの再確認と、対象イベントへの権限（全体管理者または担当管理者）。非担当・不明は同じNotFound。
    async Task<EventQuestionStatus> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return EventQuestionStatus.Unauthorized;
        var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Select(x => new { x.Id, Admin = x.Admins.Any(a => a.UserId == s.UserId) }).SingleOrDefaultAsync(ct);
        if (e is null || !user.IsAdmin && !e.Admin) return EventQuestionStatus.NotFound;
        return EventQuestionStatus.Ok;
    }

    // 回答の行が1件以上ある設問のId。値（Value）は選択しない（nullの行も「回答の行」に含める）。
    async Task<HashSet<string>> AnsweredAsync(string[] questionIds, CancellationToken ct) =>
        (await db.EventQuestionAnswers.AsNoTracking().Where(a => questionIds.Contains(a.QuestionId)).Select(a => a.QuestionId).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

    async Task<EventQuestionState> StateAsync(string eventId, CancellationToken ct)
    {
        var rows = await db.EventQuestions.AsNoTracking().Where(q => q.EventId == eventId).ToListAsync(ct);
        var live = rows.Where(q => q.DeletedAt is null).OrderBy(q => q.SortOrder).ThenBy(q => q.Id, StringComparer.Ordinal).ToArray();
        var answered = await AnsweredAsync(live.Select(q => q.Id).ToArray(), ct);
        return new(live.Select(q => new QuestionItem(q.Id, q.Text, q.Type, q.Required, q.Disabled, q.Public, q.PublicText, answered.Contains(q.Id))).ToArray(), QuestionVersion(rows));
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<EventQuestionStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var status = await AuthorizeCoreAsync(s, eventId, ct);
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventQuestionStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventQuestionResult> ReadAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var status = await AuthorizeCoreAsync(s, eventId, ct);
            if (status != EventQuestionStatus.Ok) return new(status);
            var state = await StateAsync(eventId, ct);
            await snapshot.CommitAsync(ct);
            return new(EventQuestionStatus.Ok, state);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventQuestionStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventQuestionResult> SaveAsync(AccountPasskeySession s, string eventId, EventQuestionSaveInput input, CancellationToken ct)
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
                return new(EventQuestionStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<EventQuestionResult> SaveCoreAsync(AccountPasskeySession s, string eventId, EventQuestionSaveInput input, CancellationToken ct)
    {
        var status = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != EventQuestionStatus.Ok) throw new Abort(new(status));
        var now = clock.GetUtcNow();

        // 冪等再送：同じ（操作者, イベント, operationId）の記録があれば、要求の正規形が一致するときだけ現在の状態を返す。
        var prefix = KeyPrefix + H(s.UserId + "|" + eventId + "|" + input.OperationId) + ":";
        var key = prefix + H(Canonical(input));
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
        var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).ToListAsync(ct);
        previous = previous.Where(a => a.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (previous.Count > 0)
        {
            if (previous.Any(a => a == key || a.StartsWith(key + "#", StringComparison.Ordinal))) return new(EventQuestionStatus.Ok, await StateAsync(eventId, ct));
            throw new Abort(new(EventQuestionStatus.Conflict, Code: "operationId"));
        }

        var rows = await db.EventQuestions.AsNoTracking().Where(q => q.EventId == eventId).ToListAsync(ct);
        var currentVersion = QuestionVersion(rows);
        if (currentVersion != input.ExpectedVersion) throw new Abort(new(EventQuestionStatus.Conflict, CurrentVersion: currentVersion, Code: "questionVersion"));

        // ---- 設問IDの突き合わせ。不明・他イベントのID・削除済みIDの復活・全件一覧の不一致（消し忘れ＝削除にしない）は400。
        var live = rows.Where(q => q.DeletedAt is null).ToDictionary(q => q.Id, StringComparer.Ordinal);
        var deletedSet = input.Deleted.ToHashSet(StringComparer.Ordinal);
        var existingInput = input.Questions.Where(q => q.Id is not null).ToList();
        if (input.Deleted.Any(d => !live.ContainsKey(d)) || existingInput.Any(q => !live.ContainsKey(q.Id!)) ||
            live.Keys.Any(id => !deletedSet.Contains(id) && existingInput.All(q => q.Id != id)))
            throw new Abort(new(EventQuestionStatus.Invalid, Code: "questionId"));
        if (existingInput.Any(q => live[q.Id!].Type != q.Type)) throw new Abort(new(EventQuestionStatus.Invalid, Code: "type")); // 作成後に形式（種類）は変えない

        // ---- 回答の保護。回答の行が1件以上ある設問は削除しない。
        if (input.Deleted.Length > 0 && (await AnsweredAsync(input.Deleted, ct)).Count > 0) throw new Abort(new(EventQuestionStatus.Conflict, Code: "questionAnswered"));

        // ---- 反映後の姿。並び順は配列順（0..n-1）。生き残る既存行の相対順が変わらず新規も無ければ、SortOrder は書き換えない。
        var storedOrder = live.Values.Where(q => !deletedSet.Contains(q.Id)).OrderBy(q => q.SortOrder).ThenBy(q => q.Id, StringComparer.Ordinal).Select(q => q.Id).ToArray();
        var orderChanged = !storedOrder.SequenceEqual(existingInput.Select(q => q.Id!), StringComparer.Ordinal);
        var created = new List<EventQuestion>();
        var edits = new List<(EventQuestion Stored, QuestionInput Next, int Sort)>();
        var actions = new List<(string Action, string EntityId)>();
        int stopped = 0, resumed = 0, visibilityChanged = 0, textEdited = 0;
        var renumber = orderChanged || input.Questions.Any(q => q.Id is null);
        for (var i = 0; i < input.Questions.Length; i++)
        {
            var q = input.Questions[i];
            if (q.Id is null)
            {
                var row = new EventQuestion
                {
                    Id = Guid.NewGuid().ToString(), EventId = eventId, Text = q.Text, Type = q.Type, Required = q.Required, Disabled = q.Disabled,
                    Public = q.Public, PublicText = q.PublicText, SortOrder = i, DeletedAt = null
                };
                created.Add(row);
                actions.Add((UpdatedAction, row.Id));
                if (q.Disabled) actions.Add((EnabledAction, row.Id));
                if (q.Public) actions.Add((VisibilityAction, row.Id));
                if (q.PublicText) actions.Add((BodyVisibilityAction, row.Id));
                continue;
            }
            var stored = live[q.Id];
            var sort = renumber ? i : stored.SortOrder;
            var changed = stored.Text != q.Text || stored.Required != q.Required || stored.Disabled != q.Disabled || stored.Public != q.Public || stored.PublicText != q.PublicText || stored.SortOrder != sort;
            if (!changed) continue;
            edits.Add((stored, q, sort));
            if (stored.Text != q.Text || stored.Required != q.Required) { actions.Add((UpdatedAction, stored.Id)); textEdited++; }
            if (stored.Disabled != q.Disabled) { actions.Add((EnabledAction, stored.Id)); if (q.Disabled) stopped++; else resumed++; }
            if (stored.Public != q.Public || stored.PublicText != q.PublicText) visibilityChanged++;
            if (stored.Public != q.Public) actions.Add((VisibilityAction, stored.Id));
            if (stored.PublicText != q.PublicText) actions.Add((BodyVisibilityAction, stored.Id));
        }
        actions.AddRange(input.Deleted.Select(id => (DeletedAction, id)));
        if (orderChanged) actions.Add((MovedAction, eventId));
        if (edits.Count == 0 && created.Count == 0 && input.Deleted.Length == 0) return new(EventQuestionStatus.Ok, await StateAsync(eventId, ct)); // 変更なし：版も監査も書かない

        // ---- 反映。削除は回答が無いことを条件に含め（二重の防御）、行数を確認する。回答テーブルには書かない。
        var deletedAt = ProfileQrService.Format(now);
        foreach (var id in input.Deleted)
        {
            var count = await db.EventQuestions.Where(q => q.Id == id && q.EventId == eventId && q.DeletedAt == null && !db.EventQuestionAnswers.Any(a => a.QuestionId == id))
                .ExecuteUpdateAsync(u => u.SetProperty(q => q.DeletedAt, deletedAt), ct);
            if (count != 1) throw new Abort(new(EventQuestionStatus.Failed));
        }
        foreach (var (stored, next, sort) in edits)
        {
            var count = await db.EventQuestions.Where(q => q.Id == stored.Id && q.EventId == eventId && q.DeletedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(q => q.Text, next.Text).SetProperty(q => q.Required, next.Required).SetProperty(q => q.Disabled, next.Disabled)
                    .SetProperty(q => q.Public, next.Public).SetProperty(q => q.PublicText, next.PublicText).SetProperty(q => q.SortOrder, sort), ct);
            if (count != 1) throw new Abort(new(EventQuestionStatus.Failed));
        }
        if (created.Count > 0)
        {
            db.EventQuestions.AddRange(created);
            if (await db.SaveChangesAsync(ct) != created.Count) throw new Abort(new(EventQuestionStatus.Failed));
            db.ChangeTracker.Clear();
        }

        // ---- 監査：操作の事実（設問IDまたはイベントID）と、先頭の行にだけサーバーが組み立てた件数・種別の要約（Detail。N04）。設問本文・選択肢の値は書かない。同じコミット。
        var at = now.ToUnixTimeSeconds();
        var counts = new List<string>();
        if (created.Count > 0) counts.Add("追加" + created.Count);
        if (textEdited > 0) counts.Add("編集" + textEdited);
        if (stopped > 0) counts.Add("使用停止" + stopped);
        if (resumed > 0) counts.Add("再開" + resumed);
        if (visibilityChanged > 0) counts.Add("公開設定変更" + visibilityChanged);
        if (input.Deleted.Length > 0) counts.Add("削除" + input.Deleted.Length);
        var summary = new List<string>();
        if (counts.Count > 0) summary.Add("設問 " + string.Join("・", counts));
        if (orderChanged) summary.Add("並べ替え");
        var detail = summary.Count == 0 ? null : AuditDetailText.Summary(summary.ToArray());
        // 操作履歴の状態データ：設問文・必須・使用・公開（回答は入れない）。追加は操作前なし、削除は操作後なし。
        static string? QState(string text, bool required, bool disabled, bool isPublic, bool publicText) =>
            AuditState.Build(("設問文", text), ("必須", required ? "必須" : "任意"), ("使用", disabled ? "停止中" : "使用中"), ("公開", isPublic ? "公開する" : "公開しない"), ("公開時に本文も出す", publicText ? "出す" : "出さない"));
        var beforeOf = edits.ToDictionary(x => x.Stored.Id, x => QState(x.Stored.Text, x.Stored.Required, x.Stored.Disabled, x.Stored.Public, x.Stored.PublicText), StringComparer.Ordinal);
        var afterOf = edits.ToDictionary(x => x.Stored.Id, x => QState(x.Next.Text, x.Next.Required, x.Next.Disabled, x.Next.Public, x.Next.PublicText), StringComparer.Ordinal);
        foreach (var c in created) afterOf[c.Id] = QState(c.Text, c.Required, c.Disabled, c.Public, c.PublicText);
        foreach (var d in input.Deleted) beforeOf[d] = QState(live[d].Text, live[d].Required, live[d].Disabled, live[d].Public, live[d].PublicText);
        for (var i = 0; i < actions.Count; i++)
        {
            var stateBefore = beforeOf.GetValueOrDefault(actions[i].EntityId);
            var stateAfter = afterOf.GetValueOrDefault(actions[i].EntityId);
            db.Audits.Add(new Audit { Id = i == 0 ? key : key + "#" + i, ActorId = s.UserId, Action = actions[i].Action, EntityId = actions[i].EntityId, Detail = i == 0 ? detail : null, BeforeState = stateBefore, AfterState = stateAfter, At = at });
        }
        if (actions.Count > 0 && await db.SaveChangesAsync(ct) != actions.Count) throw new Abort(new(EventQuestionStatus.Failed));
        db.ChangeTracker.Clear();

        return new(EventQuestionStatus.Ok, await StateAsync(eventId, ct));
    }
}
