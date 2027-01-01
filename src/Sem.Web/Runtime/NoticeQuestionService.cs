using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum NoticeQuestionStatus { Ok, Unauthorized, NotFound, Forbidden, Invalid, Failed }

public sealed record NoticeQuestionInput(string Text, string Type, bool Required);
/// <summary>設問セットの保存入力。<c>Id</c> が null なら新規作成。</summary>
public sealed record NoticeQuestionSetInput(string? Id, string Name, bool Shared, NoticeQuestionInput[] Questions);
public sealed record NoticeQuestionItem(string Id, string Text, string Type, bool Required);
/// <summary>CanEdit は呼び出した本人が編集・削除できるか。Mine は本人が作ったセットか。</summary>
public sealed record NoticeQuestionSetView(string Id, string Name, bool Shared, bool Mine, bool CanEdit, NoticeQuestionItem[] Questions);
public sealed record NoticeAnswerInput(string QuestionId, string Value);
public sealed record NoticeAnswerResult(NoticeQuestionStatus Status, NoticeQuestionSetView[]? Sets = null, NoticeQuestionSetView? Set = null, int Unread = 0, string? ConfirmedAt = null, string? Code = null);

public sealed class NoticeQuestionInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// 設問セットと回答の入力検査。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 設問文は trim 後1〜200字・種類はイベント設問と同じ YesNo／Text・1セット50問まで・セット名は1〜80字。回答は YesNo が "YES"／"NO"／""、Text が2000字まで。
/// </summary>
public static class NoticeQuestionRules
{
    public const int NameMax = 80, TextMax = 200, CountMax = 50, AnswerMax = 2000, SetMax = 200;
    static readonly string[] SetFields = ["id", "name", "shared", "questions"], ItemFields = ["text", "type", "required"];

    static JsonProperty[] Exact(JsonElement e, string[] fields, string code)
    {
        if (e.ValueKind != JsonValueKind.Object) throw new NoticeQuestionInputException(code);
        JsonProperty[] p;
        try { p = e.EnumerateObject().ToArray(); } catch (InvalidOperationException) { throw new NoticeQuestionInputException(code); }
        if (p.Length != fields.Length || p.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length || !fields.All(f => p.Any(x => x.Name == f))) throw new NoticeQuestionInputException(code);
        return p;
    }

    static string Str(JsonElement e, string code, int max)
    {
        if (e.ValueKind != JsonValueKind.String) throw new NoticeQuestionInputException(code);
        string s;
        try { s = e.GetString()!; } catch (InvalidOperationException) { throw new NoticeQuestionInputException(code); }
        if (!SiteSettingsEditRules.Clean(s)) throw new NoticeQuestionInputException(code);
        s = s.Trim();
        var n = s.EnumerateRunes().Count();
        if (n < 1 || n > max) throw new NoticeQuestionInputException(code);
        return s;
    }

    static bool Flag(JsonElement e, string code) => e.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw new NoticeQuestionInputException(code) };

    public static NoticeQuestionSetInput ParseSet(JsonElement root)
    {
        var p = Exact(root, SetFields, "body");
        JsonElement P(string n) => p.Single(x => x.Name == n).Value;
        var idEl = P("id");
        string? id = idEl.ValueKind == JsonValueKind.Null ? null : idEl.ValueKind == JsonValueKind.String && idEl.GetString() is { Length: >= 1 and <= 128 } s ? s : throw new NoticeQuestionInputException("id");
        var name = Str(P("name"), "name", NameMax);
        var shared = Flag(P("shared"), "shared");
        var qs = P("questions");
        if (qs.ValueKind != JsonValueKind.Array) throw new NoticeQuestionInputException("questions");
        if (qs.GetArrayLength() > CountMax) throw new NoticeQuestionInputException("count");
        var items = new List<NoticeQuestionInput>();
        foreach (var q in qs.EnumerateArray())
        {
            var f = Exact(q, ItemFields, "questions");
            JsonElement F(string n) => f.Single(x => x.Name == n).Value;
            var type = F("type").ValueKind == JsonValueKind.String ? F("type").GetString() : null;
            if (type is not ("YesNo" or "Text")) throw new NoticeQuestionInputException("type");
            items.Add(new(Str(F("text"), "text", TextMax), type, Flag(F("required"), "required")));
        }
        return new(id, name, shared, items.ToArray());
    }

    public static NoticeAnswerInput[] ParseAnswers(JsonElement root)
    {
        var p = Exact(root, ["answers"], "body");
        var arr = p[0].Value;
        if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() > CountMax) throw new NoticeQuestionInputException("answers");
        var list = new List<NoticeAnswerInput>();
        foreach (var a in arr.EnumerateArray())
        {
            var f = Exact(a, ["questionId", "value"], "answers");
            var qid = f.Single(x => x.Name == "questionId").Value;
            var v = f.Single(x => x.Name == "value").Value;
            if (qid.ValueKind != JsonValueKind.String || qid.GetString() is not { Length: >= 1 and <= 128 } id) throw new NoticeQuestionInputException("answers");
            if (v.ValueKind != JsonValueKind.String) throw new NoticeQuestionInputException("answers");
            string value;
            try { value = v.GetString()!; } catch (InvalidOperationException) { throw new NoticeQuestionInputException("answers"); }
            if (!(value.Replace("\r\n", "\n").Split('\n')).All(SiteSettingsEditRules.Clean) || value.EnumerateRunes().Count() > AnswerMax) throw new NoticeQuestionInputException("answers");
            list.Add(new(id, value.Replace("\r\n", "\n").Trim()));
        }
        if (list.Select(x => x.QuestionId).Distinct(StringComparer.Ordinal).Count() != list.Count) throw new NoticeQuestionInputException("answers");
        return list.ToArray();
    }
}

/// <summary>
/// 要確認通知の設問セットと回答（確認方法 Question）。設問セットは通知作成者（全体管理者またはいずれかのイベントの担当管理者）が作り使い回す。
/// 共有・編集の権限は <see cref="CanView"/>・<see cref="CanEdit"/> の2か所だけで決める（共有の範囲の変更はここだけ直す）。現在の規則：共有セットは通知作成者の全員が見て使える。編集・削除は作成者と全体管理者だけ。共有しないセットは作成者だけ。
/// 回答は本人宛の通知の設問だけ。保存は全件置換ではなく送られた設問の分だけ上書きし、必須の設問がすべて埋まったとき確認済み（最初の時刻を保持）。送信後も直せる。
/// </summary>
public sealed class NoticeQuestionService(ApplicationDbContext db, TimeProvider clock)
{
    public const string CreatedAction = "NoticeQuestionSetCreated", UpdatedAction = "NoticeQuestionSetUpdated", DeletedAction = "NoticeQuestionSetDeleted", EntityPrefix = "notice-question-set:";
    public const int MaxRecipientAnswers = 1000;
    sealed class Abort(NoticeAnswerResult result) : Exception { public NoticeAnswerResult Result { get; } = result; }

    static string Iso(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("O");
    public static bool CanView(NoticeQuestionSet set, string userId) => set.OwnerId == userId || set.Shared;
    public static bool CanEdit(NoticeQuestionSet set, string userId, bool isAdmin) => set.OwnerId == userId || isAdmin;

    async Task<(bool Valid, bool IsAdmin, bool Creator)> ActorAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (false, false, false);
        var creator = user.IsAdmin || await db.Set<EventAdmin>().AsNoTracking().AnyAsync(a => a.UserId == s.UserId, ct);
        return (true, user.IsAdmin, creator);
    }

    async Task<T> InTransactionAsync<T>(bool write, Func<Task<T>> body, Func<NoticeQuestionStatus, T> fail, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var tx = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: !write);
            await using var scope = await db.Database.UseTransactionAsync(tx, ct);
            try { var r = await body(); await tx.CommitAsync(ct); return r; }
            catch (Abort a) when (a.Result is T t) { await tx.RollbackAsync(ct); return t; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException) { await tx.RollbackAsync(ct); return fail(NoticeQuestionStatus.Failed); }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    NoticeQuestionSetView View(NoticeQuestionSet set, IEnumerable<NoticeQuestion> questions, string userId, bool isAdmin) =>
        new(set.Id, set.Name, set.Shared, set.OwnerId == userId, CanEdit(set, userId, isAdmin),
            questions.Where(q => q.SetId == set.Id).OrderBy(q => q.SortOrder).Select(q => new NoticeQuestionItem(q.Id, q.Text, q.Type, q.Required)).ToArray());

    /// <summary>見られるセット（自分のセットと共有セット）。削除済みは除く。</summary>
    public Task<NoticeAnswerResult> ListSetsAsync(AccountPasskeySession s, CancellationToken ct) => InTransactionAsync(false, async () =>
    {
        var (valid, isAdmin, creator) = await ActorAsync(s, ct);
        if (!valid) return new NoticeAnswerResult(NoticeQuestionStatus.Unauthorized);
        if (!creator) return new NoticeAnswerResult(NoticeQuestionStatus.Forbidden);
        var sets = await db.NoticeQuestionSets.AsNoTracking().Where(x => x.DeletedAt == null && (x.OwnerId == s.UserId || x.Shared)).OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.Id).Take(NoticeQuestionRules.SetMax).ToListAsync(ct);
        var ids = sets.Select(x => x.Id).ToArray();
        var qs = await db.NoticeQuestions.AsNoTracking().Where(q => ids.Contains(q.SetId)).ToListAsync(ct);
        return new NoticeAnswerResult(NoticeQuestionStatus.Ok, Sets: sets.Select(x => View(x, qs, s.UserId, isAdmin)).ToArray());
    }, st => new NoticeAnswerResult(st), ct);

    /// <summary>作成・更新（設問は全件置換）。更新は編集できるセットだけ（他人の共有セットは Forbidden、見えないセットは NotFound）。</summary>
    public Task<NoticeAnswerResult> SaveSetAsync(AccountPasskeySession s, NoticeQuestionSetInput input, CancellationToken ct) => InTransactionAsync(true, async () =>
    {
        var (valid, isAdmin, creator) = await ActorAsync(s, ct);
        if (!valid) return new NoticeAnswerResult(NoticeQuestionStatus.Unauthorized);
        if (!creator) return new NoticeAnswerResult(NoticeQuestionStatus.Forbidden);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        NoticeQuestionSet set;
        if (input.Id is null)
        {
            if (await db.NoticeQuestionSets.CountAsync(x => x.OwnerId == s.UserId && x.DeletedAt == null, ct) >= NoticeQuestionRules.SetMax) return new NoticeAnswerResult(NoticeQuestionStatus.Invalid, Code: "setLimit");
            set = new NoticeQuestionSet { Id = Guid.NewGuid().ToString(), OwnerId = s.UserId, Name = input.Name, Shared = input.Shared, CreatedAt = now, UpdatedAt = now };
            db.NoticeQuestionSets.Add(set);
        }
        else
        {
            set = await db.NoticeQuestionSets.SingleOrDefaultAsync(x => x.Id == input.Id && x.DeletedAt == null, ct) ?? new NoticeQuestionSet();
            if (set.Id == "" || !CanView(set, s.UserId)) return new NoticeAnswerResult(NoticeQuestionStatus.NotFound);
            if (!CanEdit(set, s.UserId, isAdmin)) return new NoticeAnswerResult(NoticeQuestionStatus.Forbidden);
            set.Name = input.Name; set.Shared = input.Shared; set.UpdatedAt = now;
            await db.NoticeQuestions.Where(q => q.SetId == set.Id).ExecuteDeleteAsync(ct);
        }
        var questions = input.Questions.Select((q, i) => new NoticeQuestion { Id = Guid.NewGuid().ToString(), SetId = set.Id, Text = q.Text, Type = q.Type, Required = q.Required, SortOrder = i }).ToArray();
        db.NoticeQuestions.AddRange(questions);
        // 操作履歴：だれが・どのセットを・どうしたか（設問の本文は書かない）。セットはイベントに属さず、作成者のものか共有のもの（サービス全体）なので、システムの操作として残す。
        db.Audits.Add(new Audit { Id = Guid.NewGuid().ToString(), ActorId = s.UserId, Action = input.Id is null ? CreatedAction : UpdatedAction, EntityId = EntityPrefix + set.Id, At = now,
            Detail = $"設問セット「{AuditDetailText.Name(set.Name)}」を" + (input.Id is null ? "作成" : "変更") + $"（設問{questions.Length}件・共有：{(set.Shared ? "する" : "しない")}）" });
        await db.SaveChangesAsync(ct);
        return new NoticeAnswerResult(NoticeQuestionStatus.Ok, Set: View(set, questions, s.UserId, isAdmin));
    }, st => new NoticeAnswerResult(st), ct);

    public Task<NoticeAnswerResult> DeleteSetAsync(AccountPasskeySession s, string id, CancellationToken ct) => InTransactionAsync(true, async () =>
    {
        var (valid, isAdmin, creator) = await ActorAsync(s, ct);
        if (!valid) return new NoticeAnswerResult(NoticeQuestionStatus.Unauthorized);
        if (!creator) return new NoticeAnswerResult(NoticeQuestionStatus.Forbidden);
        var set = await db.NoticeQuestionSets.SingleOrDefaultAsync(x => x.Id == id && x.DeletedAt == null, ct);
        if (set is null || !CanView(set, s.UserId)) return new NoticeAnswerResult(NoticeQuestionStatus.NotFound);
        if (!CanEdit(set, s.UserId, isAdmin)) return new NoticeAnswerResult(NoticeQuestionStatus.Forbidden);
        set.DeletedAt = clock.GetUtcNow().ToUnixTimeSeconds();
        db.Audits.Add(new Audit { Id = Guid.NewGuid().ToString(), ActorId = s.UserId, Action = DeletedAction, EntityId = EntityPrefix + set.Id, At = set.DeletedAt.Value,
            Detail = $"設問セット「{AuditDetailText.Name(set.Name)}」を削除" });
        await db.SaveChangesAsync(ct);
        return new NoticeAnswerResult(NoticeQuestionStatus.Ok);
    }, st => new NoticeAnswerResult(st), ct);

    /// <summary>送信（<see cref="ManualNotificationService"/>）から、同じトランザクション内で呼ぶ。セットを見られなければ null。操作の設問へ写した行を追加する（保存は呼び出し側）。</summary>
    internal static async Task<bool> SnapshotAsync(ApplicationDbContext db, string actorId, string setId, string operationId, CancellationToken ct)
    {
        var set = await db.NoticeQuestionSets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == setId && x.DeletedAt == null, ct);
        if (set is null || !CanView(set, actorId)) return false;
        var qs = await db.NoticeQuestions.AsNoTracking().Where(q => q.SetId == setId).OrderBy(q => q.SortOrder).ToListAsync(ct);
        if (qs.Count == 0) return false;
        for (var i = 0; i < qs.Count; i++)
            db.NoticeOperationQuestions.Add(new NoticeOperationQuestion
            {
                Id = "noq:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operationId + "|" + i)))[..32],
                OperationId = operationId, Text = qs[i].Text, Type = qs[i].Type, Required = qs[i].Required, SortOrder = i
            });
        return true;
    }

    /// <summary>本人宛の通知の設問と、本人の現在の回答（読取用）。Question の通知でなければ空。</summary>
    internal static async Task<(NoticeQuestionItem[] Questions, Dictionary<string, string> Answers)> ForMessageAsync(ApplicationDbContext db, string messageId, string userId, CancellationToken ct)
    {
        var op = await db.Set<ManualNotificationRecipient>().AsNoTracking().Where(r => r.Id == messageId && r.UserId == userId)
            .Join(db.Set<ManualNotificationOperation>().AsNoTracking(), r => r.OperationId, o => o.Id, (r, o) => new { o.Id, o.ConfirmMode }).SingleOrDefaultAsync(ct);
        if (op is null || op.ConfirmMode != ManualNotificationRules.ConfirmQuestion) return ([], []);
        var qs = await db.NoticeOperationQuestions.AsNoTracking().Where(q => q.OperationId == op.Id).OrderBy(q => q.SortOrder).ToListAsync(ct);
        var ids = qs.Select(q => q.Id).ToArray();
        var answers = await db.NoticeAnswers.AsNoTracking().Where(a => a.UserId == userId && ids.Contains(a.QuestionId)).ToListAsync(ct);
        return (qs.Select(q => new NoticeQuestionItem(q.Id, q.Text, q.Type, q.Required)).ToArray(), answers.ToDictionary(a => a.QuestionId, a => a.Value ?? "", StringComparer.Ordinal));
    }

    public sealed record AnswerRow(string UserId, string? DisplayName, string? ConfirmedAt, Dictionary<string, string> Answers);
    public sealed record AnswerSheet(NoticeQuestionItem[] Questions, AnswerRow[] Recipients, int ConfirmedCount);
    public sealed record AnswerSheetResult(NoticeQuestionStatus Status, AnswerSheet? Sheet = null);

    /// <summary>通知ごとの回答の一覧（管理者向け）。見られるのは、その通知を送った本人と全体管理者だけ。宛先ごとに確認済みの時刻と回答を返す（未回答の宛先も含む。抽出条件はここへ足す）。</summary>
    public async Task<AnswerSheetResult> SheetAsync(AccountPasskeySession s, string eventId, string operationId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var tx = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(tx, ct);
            var (valid, isAdmin, creator) = await ActorAsync(s, ct);
            if (!valid) return new(NoticeQuestionStatus.Unauthorized);
            var op = await db.Set<ManualNotificationOperation>().AsNoTracking().Where(o => o.Id == operationId && o.EventId == eventId).Select(o => new { o.ActorId, o.ConfirmMode }).SingleOrDefaultAsync(ct);
            if (!creator || op is null || op.ConfirmMode != ManualNotificationRules.ConfirmQuestion || op.ActorId != s.UserId && !isAdmin) return new(NoticeQuestionStatus.NotFound);
            var qs = await db.NoticeOperationQuestions.AsNoTracking().Where(q => q.OperationId == operationId).OrderBy(q => q.SortOrder).ToListAsync(ct);
            var qids = qs.Select(q => q.Id).ToArray();
            var recipients = await db.Set<ManualNotificationRecipient>().AsNoTracking().Where(r => r.OperationId == operationId).OrderBy(r => r.UserId).Take(MaxRecipientAnswers).ToListAsync(ct);
            var users = recipients.Select(r => r.UserId).ToArray();
            var names = await db.Users.AsNoTracking().Where(u => users.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName }).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
            var answers = (await db.NoticeAnswers.AsNoTracking().Where(a => qids.Contains(a.QuestionId)).ToListAsync(ct)).GroupBy(a => a.UserId).ToDictionary(g => g.Key, g => g.ToDictionary(a => a.QuestionId, a => a.Value ?? "", StringComparer.Ordinal));
            await tx.CommitAsync(ct);
            var rows = recipients.Select(r => new AnswerRow(r.UserId, names.GetValueOrDefault(r.UserId), r.ConfirmedAt is long t ? Iso(t) : null, answers.GetValueOrDefault(r.UserId) ?? [])).ToArray();
            return new(NoticeQuestionStatus.Ok, new AnswerSheet(qs.Select(q => new NoticeQuestionItem(q.Id, q.Text, q.Type, q.Required)).ToArray(), rows, rows.Count(r => r.ConfirmedAt is not null)));
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(NoticeQuestionStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>回答の保存（本人宛の Question 通知だけ）。送られた設問の分を上書きし、必須がすべて埋まれば確認済み（最初の時刻を保持）。既読は本文を開いたときの既読保存（MessageReadEditService）が付ける。</summary>
    public Task<NoticeAnswerResult> AnswerAsync(AccountPasskeySession s, string messageId, NoticeAnswerInput[] answers, CancellationToken ct) => InTransactionAsync(true, async () =>
    {
        var user = await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct) &&
                   !await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct);
        if (!user) return new NoticeAnswerResult(NoticeQuestionStatus.Unauthorized);
        var op = await db.Set<ManualNotificationRecipient>().AsNoTracking().Where(r => r.Id == messageId && r.UserId == s.UserId)
            .Join(db.Set<ManualNotificationOperation>().AsNoTracking(), r => r.OperationId, o => o.Id, (r, o) => new { o.Id, o.ConfirmMode }).SingleOrDefaultAsync(ct);
        if (op is null) return new NoticeAnswerResult(NoticeQuestionStatus.NotFound);
        if (op.ConfirmMode != ManualNotificationRules.ConfirmQuestion) return new NoticeAnswerResult(NoticeQuestionStatus.Invalid, Code: "notQuestion");
        var qs = await db.NoticeOperationQuestions.AsNoTracking().Where(q => q.OperationId == op.Id).ToListAsync(ct);
        var byId = qs.ToDictionary(q => q.Id, StringComparer.Ordinal);
        if (answers.Any(a => !byId.ContainsKey(a.QuestionId) || byId[a.QuestionId].Type == "YesNo" && a.Value is not ("" or "YES" or "NO"))) return new NoticeAnswerResult(NoticeQuestionStatus.Invalid, Code: "answers");
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var existing = await db.NoticeAnswers.Where(a => a.UserId == s.UserId && byId.Keys.Contains(a.QuestionId)).ToListAsync(ct);
        foreach (var a in answers)
        {
            var row = existing.SingleOrDefault(x => x.QuestionId == a.QuestionId);
            if (row is null) { row = new NoticeAnswer { QuestionId = a.QuestionId, UserId = s.UserId }; db.NoticeAnswers.Add(row); existing.Add(row); }
            row.Value = a.Value; row.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        var filled = existing.Where(x => !string.IsNullOrEmpty(x.Value)).Select(x => x.QuestionId).ToHashSet(StringComparer.Ordinal);
        if (!qs.Where(q => q.Required).All(q => filled.Contains(q.Id))) return new NoticeAnswerResult(NoticeQuestionStatus.Invalid, Code: "required");
        await db.Set<ManualNotificationRecipient>().Where(r => r.Id == messageId && r.UserId == s.UserId && r.ConfirmedAt == null).ExecuteUpdateAsync(u => u.SetProperty(r => r.ConfirmedAt, (long?)now), ct);
        var confirmedAt = await db.Set<ManualNotificationRecipient>().AsNoTracking().Where(r => r.Id == messageId).Select(r => r.ConfirmedAt).SingleAsync(ct);
        var unread = await db.Messages.AsNoTracking().CountAsync(m => m.UserId == s.UserId && m.ReadAt == null, ct);
        return new NoticeAnswerResult(NoticeQuestionStatus.Ok, Unread: unread, ConfirmedAt: Iso(confirmedAt!.Value));
    }, st => new NoticeAnswerResult(st), ct);
}
