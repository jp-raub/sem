using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum EventOverviewSaveStatus { Ok, Unauthorized, Forbidden, NotFound, Unprocessable, Conflict, Invalid, Failed }

/// <summary>検証済みの概要保存入力。日時は検証済みの時刻（保存時に原文を保つかどうかをサービスが決める）、文字列はtrim済み（概要・お知らせは原文のまま）。</summary>
public sealed record EventOverviewSaveInput(long ExpectedVersion, long ExpectedThemeVersion, string Title, DateTimeOffset ScheduledDate, DateTimeOffset? OpensAt,
    string Location, string LocationUrl, string Icon, int? Capacity, string DescriptionFormat, string Description, string AnnouncementMessage, string? ThemeId, int? Mode, bool SelfReleaseAllowed, bool WaitlistEnabled, DateTimeOffset? WaitlistDeadline);

/// <summary>保存後（再送の場合は保存済み）の値。日時は読取DTOと同じ明示UTC、modeは編集DTOと同じ文字列（nullは継承）。</summary>
public sealed record EventOverviewSaved(long Version, long ThemeVersion, string Title, string ScheduledDate, string? OpensAt, string Location, string LocationUrl,
    string Icon, int? Capacity, string DescriptionFormat, string Description, string AnnouncementMessage, string? ThemeId, string? Mode, bool SelfReleaseAllowed, bool WaitlistEnabled, string? WaitlistDeadline);

public sealed record EventOverviewSaveResult(EventOverviewSaveStatus Status, EventOverviewSaved? Saved = null, long CurrentVersion = 0, long CurrentThemeVersion = 0, string? Code = null);

public sealed class EventOverviewInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// イベント概要保存の入力検査（WP09 PR②）。余分・重複・欠落・型違いの項目は固定語で拒否し、入力値は応答・ログへ含めない。
/// 文字数の上限（題名・場所200字、アイコン20字、概要10万字、お知らせ2000字）は暫定値。
/// </summary>
public static class EventOverviewEditRules
{
    public const int TitleMax = 200, LocationMax = 200, IconMax = 20, DescriptionMax = 100_000, AnnouncementMax = 2000, CapacityMax = 1_000_000;
    static readonly string[] Fields = ["expectedVersion", "expectedThemeVersion", "title", "scheduledDate", "opensAt", "location", "locationUrl", "icon", "capacity",
        "descriptionFormat", "description", "announcementMessage", "themeId", "mode", "selfReleaseAllowed", "waitlistEnabled", "waitlistDeadline"];
    static readonly DateTimeOffset Earliest = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), Latest = new(2101, 1, 1, 0, 0, 0, TimeSpan.Zero);
    // ThemeCatalogEntries.Id のCHECK制約と同じ形（AppearanceEditRules と同じ）。
    static readonly Regex ThemeIdPattern = new("^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>孤立サロゲート・制御文字を拒否する。<paramref name="multiline"/> のときだけ改行（CR・LF）とタブを許す。</summary>
    static bool Clean(string s, bool multiline)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsControl(c) && !(multiline && c is '\n' or '\r' or '\t')) return false;
            if (char.IsHighSurrogate(c)) { if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false; i++; }
            else if (char.IsLowSurrogate(c)) return false;
        }
        return true;
    }

    static string Text(JsonElement e, string code, int min, int max, bool trim = true, bool multiline = false)
    {
        if (e.ValueKind != JsonValueKind.String) throw new EventOverviewInputException(code);
        var s = e.GetString()!; if (trim) s = s.Trim();
        if (s.Length < min || s.Length > max || !Clean(s, multiline)) throw new EventOverviewInputException(code);
        return s;
    }

    static DateTimeOffset Instant(JsonElement e, string code)
    {
        if (e.ValueKind != JsonValueKind.String) throw new EventOverviewInputException(code);
        // 明示offset付きだけを受ける（EventListReader.Instant と同じ形式）。2000〜2100年（UTC）に限る。
        var t = EventListReader.Instant(e.GetString());
        if (t is not { } v || v < Earliest || v >= Latest) throw new EventOverviewInputException(code);
        return v;
    }

    static long Version(JsonElement e, string code)
    {
        if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt64(out var v) || v is < 0 or > (1L << 53)) throw new EventOverviewInputException(code);
        return v;
    }

    public static string? ModeName(int? mode) => mode switch { null => null, 0 => "system", 1 => "light", 2 => "dark", _ => throw new InvalidOperationException() };

    public static EventOverviewSaveInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new EventOverviewInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
            !Fields.All(f => properties.Any(p => p.Name == f))) throw new EventOverviewInputException("body");
        JsonElement P(string name) => properties.Single(p => p.Name == name).Value;

        var expected = Version(P("expectedVersion"), "expectedVersion");
        var expectedTheme = Version(P("expectedThemeVersion"), "expectedThemeVersion");
        var title = Text(P("title"), "title", 1, TitleMax);
        var scheduled = Instant(P("scheduledDate"), "scheduledDate");
        DateTimeOffset? opens = P("opensAt").ValueKind == JsonValueKind.Null ? null : Instant(P("opensAt"), "opensAt");
        if (opens is { } o && o > scheduled) throw new EventOverviewInputException("opensAt");
        var location = Text(P("location"), "location", 0, LocationMax);
        var urlElement = P("locationUrl");
        if (urlElement.ValueKind != JsonValueKind.String) throw new EventOverviewInputException("locationUrl");
        string locationUrl;
        try
        {
            var raw = urlElement.GetString()!;
            // 検証後に trim 済みの値を保存する（EventLocationLink.Validate が制御文字を拒否し、空は許す）。
            locationUrl = EventLocationLink.Validate(raw);
            if (!Clean(locationUrl, false)) throw new EventOverviewInputException("locationUrl");
        }
        catch (ValidationException) { throw new EventOverviewInputException("locationUrl"); }
        var icon = Text(P("icon"), "icon", 0, IconMax);
        int? capacity = null;
        var cap = P("capacity");
        if (cap.ValueKind == JsonValueKind.Number)
        {
            if (!cap.TryGetInt32(out var n) || n < 0 || n > CapacityMax) throw new EventOverviewInputException("capacity");
            capacity = n;
        }
        else if (cap.ValueKind != JsonValueKind.Null) throw new EventOverviewInputException("capacity");
        var format = P("descriptionFormat");
        if (format.ValueKind != JsonValueKind.String || format.GetString() is not ("text" or "markdown" or "html")) throw new EventOverviewInputException("descriptionFormat");
        var description = Text(P("description"), "description", 0, DescriptionMax, trim: false, multiline: true);
        var announcement = Text(P("announcementMessage"), "announcementMessage", 0, AnnouncementMax, trim: false, multiline: true);

        string? themeId = null;
        var theme = P("themeId");
        if (theme.ValueKind == JsonValueKind.String)
        {
            themeId = theme.GetString();
            if (themeId is null || themeId.Length is < 1 or > 64 || !ThemeIdPattern.IsMatch(themeId)) throw new EventOverviewInputException("themeId");
        }
        else if (theme.ValueKind != JsonValueKind.Null) throw new EventOverviewInputException("themeId");
        int? mode = null;
        var m = P("mode");
        if (m.ValueKind == JsonValueKind.String)
            mode = m.GetString() switch { "system" => 0, "light" => 1, "dark" => 2, _ => throw new EventOverviewInputException("mode") };
        else if (m.ValueKind != JsonValueKind.Null) throw new EventOverviewInputException("mode");

        // 本人による登録の取り消しの許可（イベントごと。既定は許可しない）。真偽値だけを受ける。
        var allowed = P("selfReleaseAllowed");
        if (allowed.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new EventOverviewInputException("selfReleaseAllowed");

        // 観覧のキャンセル待ち（イベントごと）：受け入れの有無（真偽値）と、受付の期限（日時の文字列。null＝開催日の7日前の終日まで）。
        var wl = P("waitlistEnabled");
        if (wl.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new EventOverviewInputException("waitlistEnabled");
        DateTimeOffset? wlDeadline = null;
        var wd = P("waitlistDeadline");
        if (wd.ValueKind == JsonValueKind.String)
        {
            var text = wd.GetString()!;
            if (text.Length > 40 || EventListReader.Instant(text) is not { } wt) throw new EventOverviewInputException("waitlistDeadline");
            wlDeadline = wt;
        }
        else if (wd.ValueKind != JsonValueKind.Null) throw new EventOverviewInputException("waitlistDeadline");

        return new EventOverviewSaveInput(expected, expectedTheme, title, scheduled, opens, location, locationUrl, icon, capacity, format.GetString()!, description, announcement, themeId, mode, allowed.ValueKind == JsonValueKind.True, wl.ValueKind == JsonValueKind.True, wlDeadline);
    }
}

/// <summary>
/// 担当管理者（または全体管理者）によるイベント概要の保存（WP09 PR②）。権限は毎回DBで確認し、claimを信用しない。
/// BEGIN IMMEDIATE の1トランザクション：セッション再確認 → 担当／全体管理者の再確認（非担当・不明は区別しない）→ テーマ存在確認 →
/// 再送の照合 → 版照合（概要・配色の両方）→ 現在の状態の検査（PlannedEndAt・参加人数）→ 条件付きUPDATE（1行確認）→ 配色の追加／更新 → Audits。
/// 変えるのは <c>SessionEvents</c> の概要の列（RowVersionは毎回+1）と <c>EventThemePreferences</c>（値が変わるときだけ）、<c>Audits</c>（Detailは変更項目名の要約だけ）だけで、
/// ヘッダー画像・担当管理者・フェーズ・参加者・パート、<c>ManualPhaseOverride</c>・<c>PhaseKind</c>は変えない。途中失敗は全体を巻き戻す。
/// </summary>
public sealed class EventOverviewEditService(ApplicationDbContext db, TimeProvider clock)
{
    public const string AuditAction = "EventOverviewSaved";

    sealed class Abort(EventOverviewSaveResult result) : Exception { public EventOverviewSaveResult Result { get; } = result; }

    static string Utc(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    // 通常セッションの再確認と、対象イベントへの権限（全体管理者または担当管理者）。非担当・不明は同じNotFound。
    internal async Task<(EventOverviewSaveStatus Status, SessionEvent? Event)> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (EventOverviewSaveStatus.Unauthorized, null);
        var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Include(x => x.Phases).Include(x => x.Admins).SingleOrDefaultAsync(ct);
        if (e is null || !user.IsAdmin && !e.Admins.Any(a => a.UserId == s.UserId)) return (EventOverviewSaveStatus.NotFound, null);
        // 保存済みのフェーズ・開始日時が読取側で表示できない状態は保存を進めない（読取側は422）。
        if (EventListReader.Effective(e, clock.GetUtcNow()) is null || EventListReader.Instant(e.ScheduledDate) is null) return (EventOverviewSaveStatus.Unprocessable, null);
        return (EventOverviewSaveStatus.Ok, e);
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／403／404の優先のため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<EventOverviewSaveStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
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
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventOverviewSaveStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventOverviewSaveResult> SaveAsync(AccountPasskeySession s, string eventId, EventOverviewSaveInput input, CancellationToken ct)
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
                return new(EventOverviewSaveStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    // 日時は、保存済みの原文が同じ時刻を表すならそのまま残す（秒・ミリ秒・offset表記の喪失を防ぐ）。違うときだけ固定幅のUTCで保存する。
    static string KeepOrFormat(string? stored, DateTimeOffset value) =>
        stored is not null && EventListReader.Instant(stored) is { } t && t == value ? stored : ProfileQrService.Format(value);

    static bool SameInstant(string? stored, DateTimeOffset? value) =>
        stored is null ? value is null : value is { } v && (EventListReader.Instant(stored) == v || stored == ProfileQrService.Format(v));

    static bool SameContent(SessionEvent e, EventOverviewSaveInput i) =>
        e.Title == i.Title && e.Location == i.Location && e.LocationUrl == i.LocationUrl && e.Icon == i.Icon && e.Capacity == i.Capacity &&
        e.DescriptionFormat == i.DescriptionFormat && e.Description == i.Description && e.AnnouncementMessage == i.AnnouncementMessage && e.SelfReleaseAllowed == i.SelfReleaseAllowed && e.WaitlistEnabled == i.WaitlistEnabled && SameInstant(e.WaitlistDeadline, i.WaitlistDeadline) &&
        SameInstant(e.ScheduledDate, i.ScheduledDate) && SameInstant(e.OpensAt, i.OpensAt);

    /// <summary>操作履歴の状態データ。概要の設定値（管理者が編集した本文・URLを含む）。個人情報・秘密値は含まない。</summary>
    static string? OverviewState(string title, string? scheduled, string? opens, string location, string locationUrl, string icon, int? capacity, string format, string description,
        string announcement, string? themeId, int? mode, bool selfRelease, bool waitlist, string? waitlistDeadline) =>
        AuditState.Build(("タイトル", title), ("開催日", scheduled), ("開場日時", opens), ("場所", location), ("場所URL", locationUrl), ("アイコン", icon), ("定員", capacity),
            ("概要の形式", format), ("概要本文", description), ("お知らせ", announcement), ("配色", themeId ?? "（継承）"), ("配色モード", mode is null ? "（継承）" : mode.ToString()),
            ("本人による登録の取り消し", selfRelease ? "許可する" : "許可しない"), ("観覧のキャンセル待ち", waitlist ? "受け入れる" : "受け入れない"), ("キャンセル待ちの締切", waitlistDeadline));

    /// <summary>Detail：変更された項目名だけ（例「概要変更：タイトル・開催日」「配色変更」）。変更が無ければ null。概要本文・URL・お知らせの値は入れない。</summary>
    static string? ChangeDetail(SessionEvent e, EventOverviewSaveInput i, EventThemePreference? theme)
    {
        var names = new List<string>();
        if (e.Title != i.Title) names.Add("タイトル");
        if (!SameInstant(e.ScheduledDate, i.ScheduledDate)) names.Add("開催日");
        if (!SameInstant(e.OpensAt, i.OpensAt)) names.Add("開場日時");
        if (e.Location != i.Location) names.Add("場所");
        if (e.LocationUrl != i.LocationUrl) names.Add("場所URL");
        if (e.Icon != i.Icon) names.Add("アイコン");
        if (e.Capacity != i.Capacity) names.Add("定員");
        if (e.DescriptionFormat != i.DescriptionFormat) names.Add("概要の形式");
        if (e.Description != i.Description) names.Add("概要本文");
        if (e.AnnouncementMessage != i.AnnouncementMessage) names.Add("お知らせ");
        if (e.SelfReleaseAllowed != i.SelfReleaseAllowed) names.Add("本人による登録の取り消し");
        if (e.WaitlistEnabled != i.WaitlistEnabled || !SameInstant(e.WaitlistDeadline, i.WaitlistDeadline)) names.Add("観覧のキャンセル待ち");
        var parts = new List<string>();
        if (names.Count > 0) parts.Add("概要変更：" + string.Join("・", names));
        if (e.Title != i.Title) parts.Add("タイトル：" + AuditDetailText.Name(e.Title) + " → " + AuditDetailText.Name(i.Title));
        if (theme?.ThemeId != i.ThemeId || theme?.Mode != i.Mode) parts.Add("配色変更");
        return parts.Count == 0 ? null : AuditDetailText.Summary(parts.ToArray());
    }

    static EventOverviewSaved Saved(SessionEvent e, long version, long themeVersion, string? themeId, int? mode) =>
        new(version, themeVersion, e.Title, Utc(EventListReader.Instant(e.ScheduledDate)!.Value), e.OpensAt is null ? null : Utc(EventListReader.Instant(e.OpensAt)!.Value),
            e.Location, e.LocationUrl, e.Icon, e.Capacity, e.DescriptionFormat, e.Description, e.AnnouncementMessage, themeId, EventOverviewEditRules.ModeName(mode), e.SelfReleaseAllowed, e.WaitlistEnabled,
            e.WaitlistDeadline is null ? null : Utc(EventListReader.Instant(e.WaitlistDeadline) ?? DateTimeOffset.UnixEpoch));

    // 参加人数の下限：現在の演奏参加者（有効な曲・パート定義の担当）と観覧者のユニーク人数。EventOverviewReader と同じ数え方。
    Task<int> ParticipantCountAsync(string id, CancellationToken ct) =>
        db.SongParts.AsNoTracking().Where(p => p.EventId == id && p.AssignedUserId != null && db.Songs.Any(s => s.Id == p.SongId && s.EventId == id && s.DeletedAt == null) &&
            db.EventPartDefinitions.Any(d => d.Id == p.PartDefinitionId && d.EventId == id && d.DeletedAt == null)).Select(p => p.AssignedUserId!)
            .Union(db.EventSpectators.AsNoTracking().Where(p => p.EventId == id).Select(p => p.UserId)).CountAsync(ct);

    async Task<EventOverviewSaveResult> SaveCoreAsync(AccountPasskeySession s, string eventId, EventOverviewSaveInput input, CancellationToken ct)
    {
        var (status, e) = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != EventOverviewSaveStatus.Ok) throw new Abort(new(status));
        if (input.ThemeId is not null && !await db.ThemeCatalogEntries.AsNoTracking().AnyAsync(t => t.Id == input.ThemeId, ct))
            throw new Abort(new(EventOverviewSaveStatus.Invalid, Code: "themeId"));
        var theme = await db.EventThemePreferences.AsNoTracking().SingleOrDefaultAsync(t => t.EventId == eventId, ct);
        var themeVersion = theme?.RowVersion ?? 0;
        var next = input.ExpectedVersion + 1;

        var versionMismatch = e!.RowVersion != input.ExpectedVersion || themeVersion != input.ExpectedThemeVersion;
        if (versionMismatch)
        {
            // 再送：概要の版が期待値+1で内容が一致し、配色も（変更なしの据え置き、または+1済みで）一致するときだけ、書かずに同じ結果を返す。
            var themeSame = theme is null ? input.ThemeId is null && input.Mode is null : theme.ThemeId == input.ThemeId && theme.Mode == input.Mode;
            var themeVersionOk = themeVersion == input.ExpectedThemeVersion || themeVersion == input.ExpectedThemeVersion + 1;
            if (e.RowVersion == next && SameContent(e, input) && themeSame && themeVersionOk)
                return new(EventOverviewSaveStatus.Ok, Saved(e, e.RowVersion, themeVersion, theme?.ThemeId, theme?.Mode));
        }

        // 当初計画の保護（WP20 PR⑤）：進行状態の行がある（記録・見積・承認が始まった）後は、開始日時・開場日時を変える保存だけを拒否する（他の項目は保存できる）。
        // 冪等の再送より後・版の照合より先。BEGIN IMMEDIATE のトランザクション内で判定するので、記録との同時実行も直列化される。内容は応答へ含めない。
        if (!(SameInstant(e.ScheduledDate, input.ScheduledDate) && SameInstant(e.OpensAt, input.OpensAt)) &&
            await db.EventProgressStates.AsNoTracking().AnyAsync(x => x.EventId == eventId, ct))
            throw new Abort(new(EventOverviewSaveStatus.Conflict, CurrentVersion: e.RowVersion, CurrentThemeVersion: themeVersion, Code: "progressStarted"));

        if (versionMismatch) throw new Abort(new(EventOverviewSaveStatus.Conflict, CurrentVersion: e.RowVersion, CurrentThemeVersion: themeVersion));

        // 現在の状態に依存する検査（版が一致したときだけ）。
        if (e.PlannedEndAt is not null && EventListReader.Instant(e.PlannedEndAt) is { } plannedEnd && input.ScheduledDate > plannedEnd)
            throw new Abort(new(EventOverviewSaveStatus.Invalid, Code: "scheduledDate"));
        // 一度公開したイベントは、開催日の変更で非表示に戻さない（QNT40）。公開済みで、新しい開催日だと非表示になる変更は断る。
        if (!SameInstant(e.ScheduledDate, input.ScheduledDate) && EventListReader.Effective(e, clock.GetUtcNow()) is { Kind: not "Hidden" } &&
            EventListReader.Effective(new SessionEvent { Id = e.Id, ScheduledDate = ProfileQrService.Format(input.ScheduledDate), PlannedEndAt = e.PlannedEndAt, ManualPhaseOverride = e.ManualPhaseOverride, Phases = e.Phases.ToList() }, clock.GetUtcNow()) is { Kind: "Hidden" })
            throw new Abort(new(EventOverviewSaveStatus.Invalid, Code: "scheduledDatePublished"));
        if (input.Capacity is { } capacity && capacity < await ParticipantCountAsync(eventId, ct))
            throw new Abort(new(EventOverviewSaveStatus.Invalid, Code: "capacity"));
        // 上限を減らす（または上限なしから上限を設ける）ときは、キャンセル待ちが残っていれば拒否する（先に繰り上げ・取り下げを済ませる）。
        if (input.Capacity is { } lowered && (e.Capacity is null || lowered < e.Capacity) && await db.EventSpectatorWaits.AsNoTracking().AnyAsync(x => x.EventId == eventId, ct))
            throw new Abort(new(EventOverviewSaveStatus.Invalid, Code: "capacityWaitlist"));
        // キャンセル待ちの受け入れを止めるときは、待っている人がいれば拒否する（先に繰り上げ・取り下げを済ませる）。
        if (e.WaitlistEnabled && !input.WaitlistEnabled && await db.EventSpectatorWaits.AsNoTracking().AnyAsync(x => x.EventId == eventId, ct))
            throw new Abort(new(EventOverviewSaveStatus.Invalid, Code: "waitlistExists"));

        var scheduled = KeepOrFormat(e.ScheduledDate, input.ScheduledDate);
        var opens = input.OpensAt is { } o ? KeepOrFormat(e.OpensAt, o) : null;
        var wlNext = input.WaitlistDeadline is { } wdl ? KeepOrFormat(e.WaitlistDeadline, wdl) : null;
        var rows = await db.SessionEvents.Where(x => x.Id == eventId && x.RowVersion == input.ExpectedVersion).ExecuteUpdateAsync(u => u
            .SetProperty(x => x.Title, input.Title).SetProperty(x => x.ScheduledDate, scheduled).SetProperty(x => x.OpensAt, opens)
            .SetProperty(x => x.Location, input.Location).SetProperty(x => x.LocationUrl, input.LocationUrl).SetProperty(x => x.Icon, input.Icon)
            .SetProperty(x => x.Capacity, input.Capacity).SetProperty(x => x.DescriptionFormat, input.DescriptionFormat)
            .SetProperty(x => x.Description, input.Description).SetProperty(x => x.AnnouncementMessage, input.AnnouncementMessage).SetProperty(x => x.SelfReleaseAllowed, input.SelfReleaseAllowed)
            .SetProperty(x => x.WaitlistEnabled, input.WaitlistEnabled).SetProperty(x => x.WaitlistDeadline, wlNext)
            .SetProperty(x => x.RowVersion, next), ct);
        if (rows != 1) throw new Abort(new(EventOverviewSaveStatus.Conflict, CurrentVersion: e.RowVersion, CurrentThemeVersion: themeVersion));

        // 配色（イベント層）：行が無く値も継承（null,null）なら作らない。値が変わるときだけ追加（版1）または条件付き更新（版+1）。
        var newThemeVersion = themeVersion;
        if (theme is null)
        {
            if (input.ThemeId is not null || input.Mode is not null)
            {
                db.EventThemePreferences.Add(new EventThemePreference { EventId = eventId, ThemeId = input.ThemeId, Mode = input.Mode, RowVersion = 1 });
                if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventOverviewSaveStatus.Failed));
                db.ChangeTracker.Clear();
                newThemeVersion = 1;
            }
        }
        else if (theme.ThemeId != input.ThemeId || theme.Mode != input.Mode)
        {
            newThemeVersion = themeVersion + 1;
            var themeRows = await db.EventThemePreferences.Where(t => t.EventId == eventId && t.RowVersion == input.ExpectedThemeVersion)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.ThemeId, input.ThemeId).SetProperty(t => t.Mode, input.Mode).SetProperty(t => t.RowVersion, newThemeVersion), ct);
            if (themeRows != 1) throw new Abort(new(EventOverviewSaveStatus.Conflict, CurrentVersion: e.RowVersion, CurrentThemeVersion: themeVersion));
        }

        // 監査：保存したという事実と、サーバーが組み立てた変更項目名の要約（Detail。N04）。同じコミット。値（本文・URL）は書かず、タイトルだけ旧→新を各40字で書く。
        var stateBefore = OverviewState(e.Title, e.ScheduledDate, e.OpensAt, e.Location, e.LocationUrl, e.Icon, e.Capacity, e.DescriptionFormat, e.Description, e.AnnouncementMessage, theme?.ThemeId, theme?.Mode, e.SelfReleaseAllowed, e.WaitlistEnabled, e.WaitlistDeadline);
        var stateAfter = OverviewState(input.Title, ProfileQrService.Format(input.ScheduledDate), input.OpensAt is { } oa ? ProfileQrService.Format(oa) : null, input.Location, input.LocationUrl, input.Icon, input.Capacity, input.DescriptionFormat, input.Description, input.AnnouncementMessage, input.ThemeId, input.Mode, input.SelfReleaseAllowed, input.WaitlistEnabled, input.WaitlistDeadline is { } wd ? ProfileQrService.Format(wd) : null);
        db.Audits.Add(new Audit { ActorId = s.UserId, Action = AuditAction, EntityId = eventId, Detail = ChangeDetail(e, input, theme), BeforeState = stateBefore, AfterState = stateAfter, At = clock.GetUtcNow().ToUnixTimeSeconds() });
        var auditRows = 1;
        // 本人による登録の取り消しの許可が変わるときは、従来の設定変更と同じ監査（EventSelfReleaseSettingChanged）も残す。
        if (e.SelfReleaseAllowed != input.SelfReleaseAllowed)
        {
            db.Audits.Add(new Audit { ActorId = s.UserId, Action = EventSelfReleaseSettingService.AuditAction, EntityId = eventId,
                Detail = "本人による登録の取り消し：" + (e.SelfReleaseAllowed ? "許可する → 許可しない" : "許可しない → 許可する"), At = clock.GetUtcNow().ToUnixTimeSeconds() });
            auditRows++;
        }
        // 観覧のキャンセル待ちの設定が変わるときは、従来の設定変更と同じ監査（EventWaitlistSettingChanged）も残す。
        var wlChanged = e.WaitlistEnabled != input.WaitlistEnabled || !SameInstant(e.WaitlistDeadline, input.WaitlistDeadline);
        if (wlChanged)
        {
            db.Audits.Add(new Audit { ActorId = s.UserId, Action = EventWaitlistSettingService.AuditAction, EntityId = eventId,
                Detail = "観覧のキャンセル待ち：" + (e.WaitlistEnabled ? "受け入れる" : "受け入れない") + " → " + (input.WaitlistEnabled ? "受け入れる" : "受け入れない"), At = clock.GetUtcNow().ToUnixTimeSeconds() });
            auditRows++;
        }
        // 開催日・開場日時・会場が変わったら、日時・会場の変更通知の送信待ちを記録する（最後の変更から10分後に1通。EventChangeNotices）。
        if (!SameInstant(e.ScheduledDate, input.ScheduledDate) || !SameInstant(e.OpensAt, input.OpensAt) || e.Location != input.Location)
            auditRows += await EventChangeNotices.RecordAsync(db, eventId, e.ScheduledDate, e.OpensAt, e.Location, clock.GetUtcNow().ToUnixTimeSeconds(), ct);
        if (await db.SaveChangesAsync(ct) != auditRows) throw new Abort(new(EventOverviewSaveStatus.Failed));
        db.ChangeTracker.Clear();
        // 上限を増やした（または上限なしにした）ので、観覧のキャンセル待ちを先着順に繰り上げる（同じトランザクション）。
        if (e.Capacity != input.Capacity || wlChanged) { await EventWaitlistService.PromoteAsync(db, eventId, clock.GetUtcNow(), ct); db.ChangeTracker.Clear(); }

        e.Title = input.Title; e.ScheduledDate = scheduled; e.OpensAt = opens; e.Location = input.Location; e.LocationUrl = input.LocationUrl; e.Icon = input.Icon;
        e.Capacity = input.Capacity; e.DescriptionFormat = input.DescriptionFormat; e.Description = input.Description; e.AnnouncementMessage = input.AnnouncementMessage; e.SelfReleaseAllowed = input.SelfReleaseAllowed; e.WaitlistEnabled = input.WaitlistEnabled; e.WaitlistDeadline = wlNext;
        return new(EventOverviewSaveStatus.Ok, Saved(e, next, newThemeVersion, input.ThemeId, input.Mode));
    }
}
