using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public sealed record AnswerListEntry(string? DisplayName, string Value, string? At, string UserId);
public sealed record AnswerListQuestion(string Text, string Type, bool Disabled, AnswerListEntry[] Answers, bool Truncated);
public sealed record AnswerListState(AnswerListQuestion[] Questions, bool Truncated);
public sealed record AnswerListResult(EventQuestionStatus Status, AnswerListState? State = null);

/// <summary>
/// 担当管理者（または全体管理者）によるイベント設問の回答一覧の閲覧（管理者のみ）。実認証モード（<c>MapSemEventOverview</c> 経由）だけに登録され、demoには存在しない。
/// 利用者の決定により、担当管理者と全体管理者には回答者の現在の表示名と回答内容を見せる。メール・内部ID（利用者ID）・認証情報は一切返さず、選択もしない。
/// BEGIN IMMEDIATE の1トランザクション（読取でも監査行を書くため）：セッション再確認 → 担当／全体管理者の再確認（非担当・不明は同じNotFound）→ 設問と回答の読取 → 閲覧の監査 → コミット。
/// 監査（<c>EventAnswersViewed</c>）は種類＋イベントIDと件数だけの固定要約を <c>Audits</c> へ書き、名前・回答は書かない。同じ管理者・同じイベントで10分以内の再取得は監査行を増やさない。
/// 監査の書込みに失敗したら回答を返さない（巻き戻して Failed）。回答テーブルには書かない。
/// </summary>
public sealed class EventAnswerListService(ApplicationDbContext db, TimeProvider clock)
{
    public const string ViewedAction = "EventAnswersViewed";
    public const int PerQuestionMax = 200, TotalMax = 1000, ValueMax = 500;
    public static readonly TimeSpan DedupeWindow = TimeSpan.FromMinutes(10);
    const string KeyPrefix = "evav:";

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    /// <summary>自由記述の回答：制御・書式（双方向制御を含む）・対にならないサロゲートを除き（改行とタブは残す）、前後の空白を除いて500字までにする（サロゲート対を割らない。超過は「…」）。空ならnull。</summary>
    public static string? CleanText(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var sb = new StringBuilder(Math.Min(value.Length, ValueMax + 8));
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsHighSurrogate(ch) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) { sb.Append(ch).Append(value[++i]); continue; }
            if (char.IsSurrogate(ch)) continue;
            if (ch is '\n' or '\t') { sb.Append(ch); continue; }
            if (ch == '\r') { if (!(i + 1 < value.Length && value[i + 1] == '\n')) sb.Append('\n'); continue; }
            var cat = char.GetUnicodeCategory(ch);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse) continue;
            sb.Append(ch);
        }
        var t = sb.ToString().Trim();
        if (t.Length == 0) return null;
        if (t.Length > ValueMax) { var n = ValueMax; if (char.IsHighSurrogate(t[n - 1])) n--; t = t[..n].TrimEnd() + "…"; }
        return t;
    }

    static string? At(string stored) =>
        DateTimeOffset.TryParse(stored, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var v) ? ProfileQrService.Format(v) : null;

    public async Task<AnswerListResult> ReadAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。読取でも監査行を書くため、書込み側を直列化し、10分デデュープの判定と書込みの間に他の閲覧が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await ReadCoreAsync(s, eventId, ct);
                if (result.Status != EventQuestionStatus.Ok) { await transaction.RollbackAsync(ct); return result; }
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。回答は返さない。
                await transaction.RollbackAsync(ct);
                return new(EventQuestionStatus.Failed);
            }
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventQuestionStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<AnswerListResult> ReadCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return new(EventQuestionStatus.Unauthorized);
        var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Select(x => new { x.Id, Admin = x.Admins.Any(a => a.UserId == s.UserId) }).SingleOrDefaultAsync(ct);
        if (e is null || !user.IsAdmin && !e.Admin) return new(EventQuestionStatus.NotFound);

        // 削除済みの設問は含めない（回答のある設問は削除できないため、削除済みの設問に回答は無い）。使用停止中の設問は含め、disabled を付ける。
        var questions = await db.EventQuestions.AsNoTracking().Where(q => q.EventId == eventId && q.DeletedAt == null && (q.Type == "YesNo" || q.Type == "Text"))
            .OrderBy(q => q.SortOrder).ThenBy(q => q.Id).Select(q => new { q.Id, q.Text, q.Type, q.Disabled }).ToListAsync(ct);
        var list = new List<AnswerListQuestion>();
        var used = 0; var anyTruncated = false;
        foreach (var q in questions)
        {
            var limit = Math.Min(PerQuestionMax, TotalMax - used);
            // 表示名・回答・更新日時・利用者ID（管理者の参加者表で本人の回答を引くため。管理者にだけ返す）を選ぶ。メール・認証情報は選択しない。
            var fetched = await (from a in db.EventQuestionAnswers.AsNoTracking()
                                 where a.QuestionId == q.Id && a.Value != null && a.Value != ""
                                 join u in db.Users.AsNoTracking() on a.UserId equals u.Id
                                 orderby a.UpdatedAt descending, a.UserId
                                 select new { u.DisplayName, u.Enabled, a.Value, a.UpdatedAt, a.UserId }).Take(limit + 1).ToListAsync(ct);
            var truncated = fetched.Count > limit;
            var entries = new List<AnswerListEntry>();
            foreach (var row in fetched.Take(limit))
            {
                string? value;
                if (q.Type == "YesNo") { var t = row.Value!.Trim(); value = t is "YES" or "NO" ? t : null; }
                else value = CleanText(row.Value);
                if (value is null) continue; // 空白だけ・形式外の値は未回答として扱う
                var name = row.Enabled ? AuditDetailText.Name(row.DisplayName, "") : "";
                entries.Add(new AnswerListEntry(name.Length == 0 ? null : name, value, At(row.UpdatedAt), row.UserId));
            }
            used += entries.Count; anyTruncated |= truncated;
            list.Add(new AnswerListQuestion(q.Text, q.Type, q.Disabled, entries.ToArray(), truncated));
        }

        // ---- 閲覧の監査。同じ管理者・同じイベントで10分以内なら増やさない（Idの範囲検索で主キー索引を使う）。
        var now = clock.GetUtcNow(); var at = now.ToUnixTimeSeconds();
        var prefix = KeyPrefix + H(s.UserId + "|" + eventId) + ":";
        var lower = prefix + (at - (long)DedupeWindow.TotalSeconds + 1).ToString("D12", CultureInfo.InvariantCulture);
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索。
        var recent = (await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(lower) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).Take(1).ToListAsync(ct))
            .Any(id => id.StartsWith(prefix, StringComparison.Ordinal));
        if (!recent)
        {
            var count = list.Sum(x => x.Answers.Length);
            db.Audits.Add(new Audit
            {
                Id = prefix + at.ToString("D12", CultureInfo.InvariantCulture), ActorId = s.UserId, Action = ViewedAction, EntityId = eventId, At = at,
                Detail = "回答一覧の閲覧（" + list.Count + "設問・" + count + "件）"
            });
            if (await db.SaveChangesAsync(ct) != 1) throw new InvalidOperationException();
            db.ChangeTracker.Clear();
        }
        return new(EventQuestionStatus.Ok, new AnswerListState(list.ToArray(), anyTruncated));
    }
}
