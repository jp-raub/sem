using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum ProxySubjectStatus { Ok, Unauthorized, NotFound, Invalid, Unprocessable, Failed }

public sealed record ProxyCandidate(string UserId, string DisplayName, string Participation);
public sealed record ProxySlot(string SlotId, string SongId, string PartName);
/// <summary><c>Value</c> は未回答なら空文字。<c>UpdatedAt</c> は <c>EventQuestionAnswers.UpdatedAt</c> の保存値そのまま（回答の行が無ければ空文字。代理の回答更新の <c>expectedAt</c> と同じ値）。</summary>
public sealed record ProxyQuestion(string Id, string Text, string Type, bool Required, string Value, string UpdatedAt);
public sealed record ProxySubjectState(string UserId, string DisplayName, string SelfState, string PhaseId, int OwnPhaseSongs, int MaxPicks, ProxySlot[] Slots, ProxyQuestion[] Questions);
public sealed record ProxySubjectResult(ProxySubjectStatus Status, ProxyCandidate[]? Candidates = null, ProxySubjectState? State = null, bool HasMore = false);

/// <summary>代理登録の対象者の検索・現状読取の入力検査（PR②）。余分・欠落・型違いは固定語で拒否し、入力値は応答・ログへ含めない。</summary>
public sealed class ProxySubjectInputException(string code) : Exception(code) { public string Code { get; } = code; }

public static class ProxySubjectRules
{
    public const int QueryMin = 2, QueryMax = 50, IdMax = 128;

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

    // 1項目だけのオブジェクトから文字列を取り出す。構造違いは body、型違い・孤立サロゲートは項目別のコード。
    static string Single(JsonElement root, string name, string code)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new ProxySubjectInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != 1 || properties[0].Name != name) throw new ProxySubjectInputException("body");
        var e = properties[0].Value;
        if (e.ValueKind != JsonValueKind.String) throw new ProxySubjectInputException(code);
        try { return e.GetString()!; } catch (InvalidOperationException) { throw new ProxySubjectInputException(code); }
    }

    /// <summary>検索の本文 <c>{query}</c>。trim後2〜50字・制御文字不可。</summary>
    public static string ParseQuery(JsonElement root)
    {
        var text = Single(root, "query", "query");
        if (!Clean(text)) throw new ProxySubjectInputException("query"); // trim前に制御文字（改行を含む）を拒否する
        text = text.Trim();
        if (text.Length is < QueryMin or > QueryMax) throw new ProxySubjectInputException("query");
        return text;
    }

    public const int OffsetMax = 100000;

    /// <summary>一覧の本文 <c>{offset}</c>。0〜<see cref="OffsetMax"/>の整数（それ以外は <c>offset</c>）。</summary>
    public static int ParseOffset(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new ProxySubjectInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != 1 || properties[0].Name != "offset") throw new ProxySubjectInputException("body");
        var e = properties[0].Value;
        if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt32(out var n) || n < 0 || n > OffsetMax) throw new ProxySubjectInputException("offset");
        return n;
    }

    /// <summary>現状読取の本文 <c>{userId}</c>。1〜128字・制御文字不可（形式不正は <c>subjectId</c>）。</summary>
    public static string ParseSubject(JsonElement root)
    {
        var text = Single(root, "userId", "subjectId");
        if (text.Length is < 1 or > IdMax || !Clean(text)) throw new ProxySubjectInputException("subjectId");
        return text;
    }
}

/// <summary>
/// 管理者による代理登録の対象者の検索と現状読取（代理登録の設計書 6.3 PR②。<b>読み取りのみ</b>。登録・回答・参加状態・通知には書かない）。
/// 権限は毎回DBで確認する：通常セッション（有効・メール確認済み・SecurityStamp・失効）かつ全体管理者または当該イベントの担当管理者。非担当・不明イベントは同じNotFound。
/// 対象者は有効（Enabled）かつメール確認済みの利用者で、操作者本人は対象にできない（設計書Q8の既定）。不明・停止中・未確認・本人は区別せず Invalid（400 subjectId）。
/// 検索（書込みなし）：表示名の部分一致または正規化メールの完全一致で最大10件。メールは選択も返却もしない（メールで見つかったかを区別させない）。
/// 現状読取は BEGIN IMMEDIATE の1トランザクション（回答を返すので閲覧の監査を書く）：セッション・権限の再確認 → 対象者の再確認 → 読取 → 閲覧の監査（<c>ProxySubjectViewed</c>）→ コミット。
/// 監査の書込みに失敗したら回答を返さない。同じ管理者・同じイベント・同じ対象者の10分以内の再取得は監査行を増やさない。監査にはメール・利用者ID・回答値を書かず、対象者の表示名だけ。
/// </summary>
public sealed class ProxySubjectService(ApplicationDbContext db, TimeProvider clock, ILookupNormalizer normalizer)
{
    public const string ViewedAction = "ProxySubjectViewed";
    public const int CandidateMax = 10, QuestionMax = 50, ValueMax = 2000;
    public static readonly TimeSpan DedupeWindow = TimeSpan.FromMinutes(10);
    const string KeyPrefix = "pxv:";

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static string LikeEscape(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    // 通常セッションの再確認と、対象イベントへの権限（全体管理者または担当管理者）。非担当・不明は同じNotFound。
    async Task<ProxySubjectStatus> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return ProxySubjectStatus.Unauthorized;
        var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Select(x => new { x.Id, Admin = x.Admins.Any(a => a.UserId == s.UserId) }).SingleOrDefaultAsync(ct);
        if (e is null || !user.IsAdmin && !e.Admin) return ProxySubjectStatus.NotFound;
        return ProxySubjectStatus.Ok;
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。読取ではトランザクション内で再度確認する。</summary>
    public async Task<ProxySubjectStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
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
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return ProxySubjectStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    // 当該イベントで有効な枠（削除済みの曲・パート定義の枠を除く）。詳細の読取と同じ基準。
    IQueryable<SongPart> ActiveSlots(string eventId) =>
        db.SongParts.AsNoTracking().Where(p => p.EventId == eventId && p.AssignedUserId != null &&
            db.Songs.Any(x => x.Id == p.SongId && x.EventId == eventId && x.DeletedAt == null) &&
            db.EventPartDefinitions.Any(d => d.Id == p.PartDefinitionId && d.EventId == eventId && d.DeletedAt == null));

    /// <summary>候補検索（書込みなし）。操作者本人を除く有効・メール確認済みの利用者を最大10件。メールは選択も返却もしない。</summary>
    public async Task<ProxySubjectResult> SearchAsync(AccountPasskeySession s, string eventId, string query, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var status = await AuthorizeCoreAsync(s, eventId, ct);
            if (status != ProxySubjectStatus.Ok) return new(status);
            var pattern = "%" + LikeEscape(query) + "%";
            var normalized = normalizer.NormalizeEmail(query);
            var found = await db.Users.AsNoTracking()
                .Where(u => u.Enabled && u.EmailConfirmed && u.Id != s.UserId && (EF.Functions.Like(u.DisplayName, pattern, "\\") || u.NormalizedEmail == normalized))
                .OrderBy(u => u.DisplayName).ThenBy(u => u.Id)
                .Select(u => new { u.Id, u.DisplayName }).Take(CandidateMax).ToListAsync(ct);
            var ids = found.Select(x => x.Id).ToArray();
            var performers = (await ActiveSlots(eventId).Where(p => ids.Contains(p.AssignedUserId!)).Select(p => p.AssignedUserId!).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            var spectators = (await db.EventSpectators.AsNoTracking().Where(x => x.EventId == eventId && ids.Contains(x.UserId)).Select(x => x.UserId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            await snapshot.CommitAsync(ct);
            return new(ProxySubjectStatus.Ok, Candidates: found.Select(x => new ProxyCandidate(x.Id, x.DisplayName,
                performers.Contains(x.Id) ? "performer" : spectators.Contains(x.Id) ? "spectator" : "none")).ToArray());
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(ProxySubjectStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>入力が空のときの一覧（書込みなし）。検索と同じ対象（操作者本人を除く有効・メール確認済み）を表示名順に <see cref="CandidateMax"/> 件ずつ返し、続きがあれば HasMore。</summary>
    public async Task<ProxySubjectResult> ListAsync(AccountPasskeySession s, string eventId, int offset, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var status = await AuthorizeCoreAsync(s, eventId, ct);
            if (status != ProxySubjectStatus.Ok) return new(status);
            var page = await db.Users.AsNoTracking()
                .Where(u => u.Enabled && u.EmailConfirmed && u.Id != s.UserId)
                .OrderBy(u => u.DisplayName).ThenBy(u => u.Id)
                .Select(u => new { u.Id, u.DisplayName }).Skip(offset).Take(CandidateMax + 1).ToListAsync(ct);
            var found = page.Take(CandidateMax).ToList();
            var ids = found.Select(x => x.Id).ToArray();
            var performers = (await ActiveSlots(eventId).Where(p => ids.Contains(p.AssignedUserId!)).Select(p => p.AssignedUserId!).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            var spectators = (await db.EventSpectators.AsNoTracking().Where(x => x.EventId == eventId && ids.Contains(x.UserId)).Select(x => x.UserId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            await snapshot.CommitAsync(ct);
            return new(ProxySubjectStatus.Ok, Candidates: found.Select(x => new ProxyCandidate(x.Id, x.DisplayName,
                performers.Contains(x.Id) ? "performer" : spectators.Contains(x.Id) ? "spectator" : "none")).ToArray(), HasMore: page.Count > CandidateMax);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(ProxySubjectStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>対象者の現状読取。回答を返すため、閲覧の監査を同じトランザクションで書く（書けなければ返さない）。</summary>
    public async Task<ProxySubjectResult> ReadAsync(AccountPasskeySession s, string eventId, string subjectId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。読取でも監査行を書くため、書込み側を直列化し、10分デデュープの判定と書込みの間に他の閲覧が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await ReadCoreAsync(s, eventId, subjectId, ct);
                if (result.Status != ProxySubjectStatus.Ok) { await transaction.RollbackAsync(ct); return result; }
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。回答は返さない。
                await transaction.RollbackAsync(ct);
                return new(ProxySubjectStatus.Failed);
            }
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(ProxySubjectStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<ProxySubjectResult> ReadCoreAsync(AccountPasskeySession s, string eventId, string subjectId, CancellationToken ct)
    {
        var status = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != ProxySubjectStatus.Ok) return new(status);
        // 対象者の再確認：有効・メール確認済み・操作者本人でない。不明・停止中・未確認・本人は区別しない。
        var subject = subjectId == s.UserId ? null : await db.Users.AsNoTracking().Where(u => u.Id == subjectId && u.Enabled && u.EmailConfirmed)
            .Select(u => new { u.Id, u.DisplayName }).SingleOrDefaultAsync(ct);
        if (subject is null) return new(ProxySubjectStatus.Invalid);

        var now = clock.GetUtcNow();
        var e = await db.SessionEvents.AsNoTracking().Include(x => x.Phases).SingleAsync(x => x.Id == eventId, ct);
        var phase = EventListReader.Effective(e, now);
        if (phase is null) return new(ProxySubjectStatus.Unprocessable);

        var slotRows = await (from p in ActiveSlots(eventId).Where(p => p.AssignedUserId == subjectId)
                              join d in db.EventPartDefinitions.AsNoTracking() on p.PartDefinitionId equals d.Id
                              orderby p.Id
                              select new { p.Id, p.SongId, p.PhaseId, d.Name }).ToListAsync(ct);
        var isSpectator = slotRows.Count == 0 && await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == eventId && x.UserId == subjectId, ct);
        var selfState = slotRows.Count > 0 ? "performer" : isSpectator ? "spectator" : "none";
        var ownPhaseSongs = slotRows.Where(x => x.PhaseId == phase.Id).Select(x => x.SongId).Distinct().Count();

        var questions = await EventEntryQuestions.Active(db, eventId).OrderBy(q => q.SortOrder).ThenBy(q => q.Id)
            .Select(q => new { q.Id, q.Text, q.Type, q.Required }).ToListAsync(ct);
        if (questions.Count > QuestionMax) return new(ProxySubjectStatus.Unprocessable);
        var qids = questions.Select(q => q.Id).ToArray();
        var answers = await db.EventQuestionAnswers.AsNoTracking().Where(a => a.UserId == subjectId && qids.Contains(a.QuestionId))
            .Select(a => new { a.QuestionId, a.Value, a.UpdatedAt }).ToDictionaryAsync(a => a.QuestionId, StringComparer.Ordinal, ct);
        if (answers.Values.Any(a => (a.Value?.Length ?? 0) > ValueMax)) return new(ProxySubjectStatus.Unprocessable);
        var list = questions.Select(q => answers.TryGetValue(q.Id, out var a)
            ? new ProxyQuestion(q.Id, q.Text, q.Type, q.Required, a.Value ?? "", a.UpdatedAt)
            : new ProxyQuestion(q.Id, q.Text, q.Type, q.Required, "", "")).ToArray();

        // ---- 閲覧の監査。同じ管理者・同じイベント・同じ対象者で10分以内なら増やさない（Idの範囲検索で主キー索引を使う）。
        var at = now.ToUnixTimeSeconds();
        var prefix = KeyPrefix + H(s.UserId + "|" + eventId + "|" + subjectId) + ":";
        var lower = prefix + (at - (long)DedupeWindow.TotalSeconds + 1).ToString("D12", CultureInfo.InvariantCulture);
        var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索。
        var recent = (await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(lower) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).Take(1).ToListAsync(ct))
            .Any(id => id.StartsWith(prefix, StringComparison.Ordinal));
        if (!recent)
        {
            db.Audits.Add(new Audit
            {
                Id = prefix + at.ToString("D12", CultureInfo.InvariantCulture), ActorId = s.UserId, Action = ViewedAction, EntityId = eventId, At = at,
                Detail = AuditDetailText.Summary("代理操作のため回答を閲覧：対象＝" + AuditDetailText.Name(subject.DisplayName, "（表示名なし）"))
            });
            if (await db.SaveChangesAsync(ct) != 1) throw new InvalidOperationException();
            db.ChangeTracker.Clear();
        }
        return new(ProxySubjectStatus.Ok, State: new ProxySubjectState(subject.Id, AuditDetailText.Name(subject.DisplayName, ""), selfState, phase.Id, ownPhaseSongs, phase.MaxPicks,
            slotRows.Select(x => new ProxySlot(x.Id, x.SongId, x.Name)).ToArray(), list));
    }
}
