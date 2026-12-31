using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum EventImportStatus { Ok, Unauthorized, NotFound, Invalid, Unprocessable, Conflict, Failed }

/// <summary>追加する行（検証済み）。曲は <c>Seconds</c>＝演奏時間・<c>PrepSeconds</c>（null＝既定を継承）・<c>Parts</c>＝パート定義ID。進行は <c>Seconds</c>＝所要時間。</summary>
public sealed record ImportAdd(string Kind, string Title, string Artist, int Seconds, int? PrepSeconds, string[] Parts);

/// <summary>プレビューの1行。<c>Status</c>＝add／skip-existing／skip-assignee／error、<c>Code</c>＝エラーの固定語（エラー行だけ）。</summary>
public sealed record ImportPreviewRow(int Line, string? Kind, string? Title, string Status, string? Code, ImportAdd? Add);

public sealed record ImportPreview(string TimetableVersion, ImportPreviewRow[] Rows, int Add, int Skip, int Error, bool Applicable);

public sealed record EventImportResult(EventImportStatus Status, ImportPreview? Preview = null, string? Code = null, string? Reason = null);

/// <summary>
/// 取込資格（WP21）。取込は「受付に入る前（操作履歴なし）」のイベントだけに許す。公開後でも可（QTT14）。PR②（反映）で再利用するため、サービスから切り離した共通の判定にしている。
/// 履歴の判定（<c>history</c>＝永久不可）を先に行い、残りで有効フェーズが Hidden でなければ <c>phase</c>（Hiddenへ戻せば可）。どの条件に当たったかの詳細は返さない。
/// 呼び出し側は <c>e.Phases</c> に削除済みを含めて読み込むこと（削除済みのカスタムフェーズも履歴として数える）。
/// </summary>
public static class EventImportEligibility
{
    public const string Phase = "phase", History = "history";

    /// <summary>取込できるなら null。できないなら <c>history</c> または <c>phase</c>。</summary>
    public static async Task<string?> CheckAsync(ApplicationDbContext db, SessionEvent e, DateTimeOffset now, CancellationToken ct)
    {
        if (!e.ImportHistoryKnown || e.HasEverRegistrationPhase) return History;
        var custom = e.Phases.Where(p => p.Kind == "Custom").ToArray();
        foreach (var p in custom)
        {
            // 削除済みを含め、有効化の時刻に達したことがあるカスタムフェーズは履歴。時刻を読めないものは安全側（履歴）に倒す。
            if (p.ActivateAt is null) continue;
            if (EventListReader.Instant(p.ActivateAt) is not { } at) return History;
            if (at > now) continue;
            if (p.DeactivateAt is null || EventListReader.Instant(p.DeactivateAt) is not { } off || off > at) return History;
        }
        var id = e.Id;
        var customIds = custom.Select(p => p.Id).ToArray();
        if (customIds.Length > 0 && await db.Audits.AsNoTracking().AnyAsync(a => a.Action == EventPhaseEditService.ActivatedAction && customIds.Contains(a.EntityId), ct)) return History;
        if (await db.SongParts.AsNoTracking().AnyAsync(x => x.EventId == id && x.AssignedUserId != null, ct) ||
            await db.EventSpectators.AsNoTracking().AnyAsync(x => x.EventId == id, ct) ||
            await db.RegistrationOperations.AsNoTracking().AnyAsync(x => x.EventId == id, ct) ||
            await db.EventParticipantStates.AsNoTracking().AnyAsync(x => x.EventId == id, ct) ||
            await db.EventQuestionAnswers.AsNoTracking().AnyAsync(a => db.EventQuestions.Any(q => q.Id == a.QuestionId && q.EventId == id), ct) ||
            await db.EventParticipantQrs.AsNoTracking().AnyAsync(x => x.EventId == id, ct) ||
            await db.EventQrReads.AsNoTracking().AnyAsync(x => x.EventId == id, ct) ||
            await db.EventQrOperations.AsNoTracking().AnyAsync(x => x.EventId == id, ct) ||
            await db.EventReceptions.AsNoTracking().AnyAsync(x => x.EventId == id, ct) ||
            await db.EventReceptionStates.AsNoTracking().AnyAsync(x => x.EventId == id, ct) ||
            await db.ReceptionOperations.AsNoTracking().AnyAsync(x => x.EventId == id, ct)) return History;
        // 公開後でも、受付に入る前（上の履歴の判定に当たらない）なら取り込める（QTT14）。有効フェーズが非表示かどうかは問わない。
        return EventListReader.Effective(e, now) is null ? Phase : null; // 判定できない状態（有効フェーズが無い等）は安全側で断る
    }
}

/// <summary>CSVの解析（WP21 PR①）。1回の走査で、引用符・セル内改行・CRLF/LF・BOMを扱う。入力値はエラーへ含めず、固定語と行番号だけを返す。</summary>
public static class EventTimetableImportRules
{
    public const int CsvBytesMax = 1024 * 1024, DataRowsMax = 300, ColumnsMax = 20, CellMax = 1000, TextMax = 200, SecondsMax = 86400, PartsMax = 64;
    static readonly Regex Duration = new(@"\A([0-9]{1,6}):([0-5][0-9])(?::([0-5][0-9]))?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex AssigneeHeader = new("Assigned|Assignee|UserId|UserToken|担当者", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    static readonly string[] Required = ["Kind", "Title", "Duration"];

    public sealed record Record(int Line, string[] Cells);
    public sealed record Parsed(string[] Header, Record[] Rows);

    /// <summary>本文の大きさ（UTF-8で1MiB）と文字（NUL・U+FFFD・孤立サロゲート）の検査。失敗は <c>size</c>／<c>encoding</c>。</summary>
    public static void CheckText(string csv)
    {
        if (Encoding.UTF8.GetByteCount(csv) > CsvBytesMax) throw new EventTimetableInputException("size");
        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (c is '\0' or '�') throw new EventTimetableInputException("encoding");
            if (char.IsHighSurrogate(c)) { if (i + 1 >= csv.Length || !char.IsLowSurrogate(csv[i + 1])) throw new EventTimetableInputException("encoding"); i++; }
            else if (char.IsLowSurrogate(c)) throw new EventTimetableInputException("encoding");
        }
    }

    /// <summary>1回の走査で全レコードへ分ける。引用符の不正は <c>csv</c>、ヘッダーの不備は <c>header</c>、上限超過・データ行なしは <c>rows</c>。</summary>
    public static Parsed Parse(string csv)
    {
        if (csv.Length > 0 && csv[0] == '﻿') csv = csv[1..];
        var records = new List<Record>();
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false; var afterQuote = false; var started = false; var line = 1; var recordLine = 1;
        void EndCell()
        {
            if (cell.Length > CellMax) throw new EventTimetableInputException("rows");
            cells.Add(cell.ToString()); cell.Clear(); quoted = false; afterQuote = false; started = false;
            if (cells.Count > ColumnsMax) throw new EventTimetableInputException("rows");
        }
        void EndRecord()
        {
            EndCell();
            if (cells.Any(x => x.Trim().Length > 0))
            {
                records.Add(new Record(recordLine, cells.ToArray()));
                if (records.Count > DataRowsMax + 1) throw new EventTimetableInputException("rows");
            }
            cells.Clear();
        }
        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < csv.Length && csv[i + 1] == '"') { cell.Append('"'); i++; }
                    else { quoted = false; afterQuote = true; }
                }
                else
                {
                    if (c == '\r') { if (i + 1 < csv.Length && csv[i + 1] == '\n') i++; line++; cell.Append('\n'); }
                    else { if (c == '\n') line++; cell.Append(c); }
                    if (cell.Length > CellMax + 1) throw new EventTimetableInputException("rows");
                }
                continue;
            }
            if (c == ',') { EndCell(); continue; }
            if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n') i++;
                EndRecord(); line++; recordLine = line; continue;
            }
            if (afterQuote) throw new EventTimetableInputException("csv"); // 閉じ引用符の直後は区切りか行末だけ
            if (c == '"')
            {
                if (started) throw new EventTimetableInputException("csv"); // セルの途中の引用符
                quoted = true; started = true; continue;
            }
            started = true; cell.Append(c);
        }
        if (quoted) throw new EventTimetableInputException("csv");
        if (cells.Count > 0 || cell.Length > 0 || started || afterQuote) EndRecord();
        if (records.Count == 0) throw new EventTimetableInputException("header");
        var header = records[0].Cells.Select(x => x.Trim()).ToArray();
        if (Required.Any(r => !header.Contains(r, StringComparer.Ordinal)) || header.Distinct(StringComparer.Ordinal).Count() != header.Length) throw new EventTimetableInputException("header");
        if (records.Count < 2) throw new EventTimetableInputException("rows");
        return new(header, records.Skip(1).ToArray());
    }

    /// <summary><c>m:ss</c>／<c>h:mm:ss</c>。範囲外・書式違いは null。</summary>
    public static int? Seconds(string value, int min)
    {
        var m = Duration.Match(value.Trim());
        if (!m.Success) return null;
        var first = long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var second = long.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        var total = m.Groups[3].Success ? first * 3600 + second * 60 + long.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture) : first * 60 + second;
        return total < min || total > SecondsMax ? null : (int)total;
    }

    internal static bool CleanText(string s) => EventTimetableEditRules.Clean(s) && !s.Contains('�');

    /// <summary>解析済みの行を、既存の行・パート定義と突き合わせて判定する。DBへは書かない。</summary>
    public static ImportPreview Plan(Parsed parsed, string version, int existingRows, HashSet<string> existingKeys, ILookup<string, string> definitionsByName)
    {
        var header = parsed.Header;
        var index = header.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => x.i, StringComparer.Ordinal);
        var assigneeColumns = header.Select((h, i) => (h, i)).Where(x => AssigneeHeader.IsMatch(x.h)).Select(x => x.i).ToArray();
        string Cell(string[] cells, string name) => index.TryGetValue(name, out var i) ? cells[i].Trim() : "";
        var keys = new HashSet<string>(existingKeys, StringComparer.Ordinal);
        var rows = new List<ImportPreviewRow>();
        foreach (var record in parsed.Rows)
        {
            var cells = record.Cells;
            ImportPreviewRow Error(string code, string? kind = null, string? title = null) => new(record.Line, kind, title, "error", code, null);
            if (cells.Length != header.Length) { rows.Add(Error("columns")); continue; }
            var kind = Cell(cells, "Kind");
            if (kind is not ("Song" or "Transition")) { rows.Add(Error("kind")); continue; }
            var title = Cell(cells, "Title");
            if (title.Length < 1 || title.Length > TextMax || !CleanText(title)) { rows.Add(Error("title", kind)); continue; }
            var song = kind == "Song";
            var artist = song ? Cell(cells, "Artist") : "";
            if (artist.Length > TextMax || !CleanText(artist)) { rows.Add(Error("artist", kind, title)); continue; }
            var seconds = Seconds(Cell(cells, "Duration"), song ? 1 : 0);
            if (seconds is null) { rows.Add(Error("duration", kind, title)); continue; }
            if (assigneeColumns.Any(i => cells[i].Trim().Length > 0)) { rows.Add(new(record.Line, kind, title, "skip-assignee", null, null)); continue; }
            var key = song ? "Song:" + title + "\0" + artist : "Transition:" + title;
            if (keys.Contains(key)) { rows.Add(new(record.Line, kind, title, "skip-existing", null, null)); continue; }
            if (!song)
            {
                keys.Add(key);
                rows.Add(new(record.Line, kind, title, "add", null, new ImportAdd(kind, title, "", seconds.Value, null, [])));
                continue;
            }
            var prepText = Cell(cells, "Prep");
            int? prep = null;
            if (prepText.Length > 0) { prep = Seconds(prepText, 0); if (prep is null) { rows.Add(Error("prep", kind, title)); continue; } }
            var names = Cell(cells, "Parts").Split('|').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
            var ids = new List<string>();
            var valid = names.Length is >= 1 and <= PartsMax;
            foreach (var name in names)
            {
                if (!valid) break;
                var matches = definitionsByName[name].ToArray();
                if (matches.Length != 1 || ids.Contains(matches[0], StringComparer.Ordinal)) valid = false; else ids.Add(matches[0]);
            }
            if (!valid) { rows.Add(Error("parts", kind, title)); continue; }
            keys.Add(key);
            rows.Add(new(record.Line, kind, title, "add", null, new ImportAdd(kind, title, artist, seconds.Value, prep, ids.ToArray())));
        }
        var add = rows.Count(r => r.Status == "add"); var error = rows.Count(r => r.Status == "error");
        return new(version, rows.ToArray(), add, rows.Count - add - error, error, error == 0 && add >= 1 && existingRows + add <= EventTimetableEditRules.RowsMax);
    }
}

/// <summary>
/// タイムテーブル取込のプレビュー（WP21 PR①）。DBへは一切書かない（読取専用の1スナップショット）。外向きの通信はしない（URL取込は対象外）。
/// 順序：セッション・権限（非担当・不明は同じ NotFound）→ 当日進行の開始（409 progressStarted）→ 取込資格（409 importNotAllowed）→ CSVの解析・判定。
/// 入力値・CSVの内容・行の値は例外・Audits・ログへ出さない（固定語と行番号だけ）。
/// </summary>
public sealed class EventTimetableImportService(ApplicationDbContext db, TimeProvider clock)
{
    async Task<(EventImportStatus Status, SessionEvent? Event)> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (EventImportStatus.Unauthorized, null);
        var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Include(x => x.Phases).Include(x => x.Admins).SingleOrDefaultAsync(ct);
        if (e is null || !user.IsAdmin && !e.Admins.Any(a => a.UserId == s.UserId)) return (EventImportStatus.NotFound, null);
        return (EventImportStatus.Ok, e);
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404の優先のため）。</summary>
    public async Task<EventImportStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, _) = await AuthorizeCoreAsync(s, eventId, ct);
            await snapshot.CommitAsync(ct);
            return status;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventImportStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>外向き通信の前に呼ぶ確認（T42）：権限・進行開始・取込資格だけ。スナップショットは取得の前に閉じる（通信中にDBを掴まない）。</summary>
    public async Task<EventImportResult> PreflightAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, e) = await AuthorizeCoreAsync(s, eventId, ct);
            if (status != EventImportStatus.Ok) return new(status);
            if (await db.EventProgressStates.AsNoTracking().AnyAsync(x => x.EventId == eventId, ct)) return new(EventImportStatus.Conflict, Code: "progressStarted");
            if (await EventImportEligibility.CheckAsync(db, e!, clock.GetUtcNow(), ct) is { } reason) return new(EventImportStatus.Conflict, Code: "importNotAllowed", Reason: reason);
            await snapshot.CommitAsync(ct);
            return new(EventImportStatus.Ok);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventImportStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventImportResult> PreviewAsync(AccountPasskeySession s, string eventId, string csv, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var (status, e) = await AuthorizeCoreAsync(s, eventId, ct);
            if (status != EventImportStatus.Ok) return new(status);
            if (await db.EventProgressStates.AsNoTracking().AnyAsync(x => x.EventId == eventId, ct)) return new(EventImportStatus.Conflict, Code: "progressStarted");
            if (await EventImportEligibility.CheckAsync(db, e!, clock.GetUtcNow(), ct) is { } reason) return new(EventImportStatus.Conflict, Code: "importNotAllowed", Reason: reason);
            EventTimetableImportRules.Parsed parsed;
            try { parsed = EventTimetableImportRules.Parse(csv); }
            catch (EventTimetableInputException ex) { return new(EventImportStatus.Invalid, Code: ex.Code); }
            var songs = await db.Songs.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).ToArrayAsync(ct);
            var parts = await db.TimeParts.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).ToArrayAsync(ct);
            var songIds = songs.Select(x => x.Id).ToArray();
            var slots = await db.SongParts.AsNoTracking().Where(x => x.EventId == eventId && songIds.Contains(x.SongId)).OrderBy(x => x.Id).ToArrayAsync(ct);
            var definitions = await db.EventPartDefinitions.AsNoTracking().Where(x => x.EventId == eventId && x.DeletedAt == null).ToArrayAsync(ct);
            // 保存済みの曲と時間枠が対応していない状態は、このAPIでは直さない（422。タイムテーブル保存と同じ考え方）。
            var songParts = parts.Where(x => x.Kind == "Song").ToArray();
            if (songParts.Length != songs.Length || songParts.Select(x => x.SongId).Distinct().Count() != songs.Length) return new(EventImportStatus.Unprocessable);
            var existing = new HashSet<string>(StringComparer.Ordinal);
            foreach (var song in songs) existing.Add("Song:" + song.Title.Trim() + "\0" + song.Artist.Trim());
            foreach (var part in parts.Where(x => x.Kind != "Song")) existing.Add("Transition:" + part.Name.Trim());
            var preview = EventTimetableImportRules.Plan(parsed, EventTimetableEditService.Version(e!, parts, songs, slots), parts.Length, existing,
                definitions.ToLookup(d => d.Name.Trim(), d => d.Id, StringComparer.Ordinal));
            await snapshot.CommitAsync(ct);
            return new(EventImportStatus.Ok, preview);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventImportStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }
}
