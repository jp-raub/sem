using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public sealed record EventAuditRow(string At, string ActorDisplayName, string EntityKind, string EntityLabel, string Action, string? Detail, string Category);
public sealed record EventAuditActor(string Key, string DisplayName);
/// <summary>絞り込みとページ送り（T56 PR-3）。<c>BeforeAt／BeforeRow</c>＝前のページの最後の行（それより古い行を返す）。<c>From／ToExclusive</c>＝UNIX秒（日本時間の日付の境界）。<c>ActorKey</c>＝<see cref="EventAuditReader.ActorKey"/> の値。</summary>
public sealed record EventAuditQuery(long? BeforeAt = null, long? BeforeRow = null, long? From = null, long? ToExclusive = null, string? ActorKey = null);
public sealed record EventAuditResult(EventAdminAssignStatus Status, EventAuditRow[]? Rows = null, bool Truncated = false, string? Next = null, EventAuditActor[]? Actors = null);

/// <summary>
/// イベント監査ログの閲覧（WP14 PR③）。読取専用で、書込み・版・冪等性は無い。実認証モード（<c>MapSemEventOverview</c> 経由）だけに登録され、demoには存在しない。
/// 対象は <c>Audits</c> のうち EntityId が、当該イベントのID・<c>&lt;eventId&gt;/…</c>（担当管理者の割当）・当該イベントのフェーズ／タイムパート／曲／設問のID（論理削除済みを含む）に一致する行。
/// 前方一致は LIKE を使わず順序比較（BINARY照合の <c>[eventId/, eventId0)</c>）で行う（ワイルドカード・大文字小文字の混入が構造的に無い）。他の値は全てパラメーター／相関副問い合わせで、IDの列挙もしない。
/// 応答は日時・操作者の現在の表示名・種別・現在の名称・操作名・変更内容（<c>Audits.Detail</c>。サーバーが組み立てた短い要約だけで、書込みは各サービスが後続PRで1サービスずつ行う。未記録・既存行はnull）だけ。メールアドレス・EntityId・操作者IDは返さない。<c>Detail</c> は読取時にも制御文字・書式文字を除き1000字までに切り詰め、空になればnullにする。
/// 権限は毎回DBで確認する（通常セッション・有効・メール確認済み・SecurityStamp一致・失効なし、かつ全体管理者または担当管理者。非担当・不明は区別しない）。
/// </summary>
public static class EventAuditReader
{
    sealed record AuditRaw(long At, long Row, string ActorId, string Action, string EntityId, string? Detail);
    sealed record ActorRaw(string ActorId);

    public const int Max = 100, DetailMax = 1000;
    public const string UnknownUser = "不明なユーザー", DeletedLabel = "削除済み", OtherAction = "その他の操作";

    // コード上に実在する Audits.Action（各 *Service の定数）と日本語ラベル。未知は「その他の操作」。
    static readonly Dictionary<string, string> ActionLabels = new(StringComparer.Ordinal)
    {
        [EventCreationService.AuditAction] = "イベント作成",
        [EventPresetService.UpdatedAction] = "イベントプリセット変更",
        [EventOverviewEditService.AuditAction] = "イベント概要変更",
        [EventHeaderImageService.SavedAction] = "ヘッダー画像の設定",
        [EventHeaderImageService.DeletedAction] = "ヘッダー画像の削除",
        [EventSelfReleaseSettingService.AuditAction] = "本人による取り消しの設定変更",
        [EventTimetableEditService.SettingsAction] = "タイムテーブル設定",
        [EventTimetableEditService.AddedAction] = "タイムパート追加",
        [EventTimetableEditService.EditedAction] = "タイムパート編集",
        [EventTimetableEditService.MovedAction] = "タイムパート並び替え",
        [EventTimetableEditService.DeletedAction] = "タイムパート削除",
        [EventTimetableEditService.PartsAction] = "曲の演奏パート変更",
        [EventTimetableEditService.ImportedAction] = "タイムパート取込",
        [EventPhaseEditService.ActivatedAction] = "有効フェーズ変更",
        [EventPhaseEditService.EditedAction] = "フェーズ編集",
        [EventPhaseEditService.DeletedAction] = "フェーズ削除",
        [EventPhaseEditService.AutoAction] = "フェーズ自動判定",
        [EventQuestionEditService.UpdatedAction] = "イベント設問変更",
        [EventQuestionEditService.EnabledAction] = "設問使用状態変更",
        [EventQuestionEditService.MovedAction] = "イベント設問並び替え",
        [EventQuestionEditService.DeletedAction] = "イベント設問削除",
        [EventQuestionEditService.VisibilityAction] = "設問集計公開変更",
        [EventQuestionEditService.BodyVisibilityAction] = "設問本文公開変更",
        [CheckinItemService.UpdatedAction] = "チェックイン項目変更",
        [CheckinItemService.ConfirmedAction] = "チェックイン項目の確認",
        [EventAnswerListService.ViewedAction] = "回答一覧の閲覧",
        [EventAdminAssignService.GrantedAction] = "イベント管理者追加",
        [EventAdminAssignService.RevokedAction] = "イベント管理者解除",
        [ProxySubjectService.ViewedAction] = "代理操作での回答閲覧",
        [EventReleaseService.ReleasedAction] = "演奏登録の解除",
        [EventReleaseService.RemovedAction] = "観覧申込みの削除",
        [ManualNotificationService.SentAction] = "任意通知の送信",
        [EventPushRuleService.EnabledAction] = "管理ルールの通知を有効化",
        [EventPushRuleService.DisabledAction] = "管理ルールの通知を無効化",
        [EventPushRuleService.LeadChangedAction] = "管理ルールの通知の「何分前」を変更",
        [CheckinQrService.IssuedAction] = "受付QR発行",
        [CheckinReadService.ReadAction] = "受付QR読取",
        [ReceptionCompleteService.CompletedAction] = "受付完了",
        [ReceptionCancelService.CancelledAction] = "受付取消",
        [ProgressRecordService.RecordedAction] = "進行の記録",
        [EventSnapshotService.RolledBackAction] = "イベントのロールバック",
        [ProgressEstimateService.SavedAction] = "当日見積の保存",
        [ProgressShorteningService.ApprovedAction] = "短縮案の承認",
        [EventEntryService.RegisteredAction] = "演奏登録",
        [EventEntryService.ConvertedAction] = "観覧から演奏へ変更",
        [EventEntryService.ProxyRegisteredAction] = "代理による演奏登録",
        [EventEntryService.ProxyConvertedAction] = "代理による観覧から演奏への変更",
        [EventEntryService.ProxyAnswersAction] = "代理による設問回答の更新",
        [EventEntryService.AnswersAction] = "設問への回答",
        [EventEntryService.CommentAction] = "コメント投稿",
        [EventEntryService.CommentDeletedAction] = "コメント削除",
        [EventEntryService.CommentOwnDeletedAction] = "コメント削除（本人）",
        [EventEntryService.SpectatorAction] = "観覧申込み",
        [EventEntryService.ProxySpectatorAction] = "代理による観覧申込み",
        [EventWaitlistService.WaitRegisteredAction] = "観覧のキャンセル待ち申込み", [EventWaitlistService.WaitCancelledAction] = "観覧のキャンセル待ちの取り下げ", [EventWaitlistService.PromotedAction] = "観覧のキャンセル待ちから繰り上げ", [EventWaitlistSettingService.AuditAction] = "キャンセル待ちの設定変更",
        [EventSnapshotService.TakenAction] = "スナップショットの取得",
        // サイト設定（全体の監査履歴で表示する。サイト設定サービスの定数と同じ文字列。サービスは直接参照しない）
        ["SiteSettingsUpdated"] = "サイト設定の変更",
        ["DeliveryRetentionChanged"] = "送信記録の保持日数の変更",
        ["DailyDigestHourChanged"] = "日次ダイジェストの送信時刻の変更",
        // 認証・初期設定（QN04＝A。サービスの定数と同じ文字列）
        ["JoinCompleted"] = "招待からの登録の完了",
        ["PrivilegedSetupCompleted"] = "特権アカウントの初期設定の完了",
        // メール文面（メール文面サービスの定数と同じ文字列。サービスは直接参照しない）
        ["MailTemplateUpdated"] = "メール文面の変更",
        ["MailTemplateReset"] = "メール文面を既定に戻す",
        ["MailTemplateSettingsUpdated"] = "メール文面の共通項目の変更",
        ["MailTemplateSettingsReset"] = "メール文面の共通項目を既定に戻す",
    };

    public static string ActionLabel(string action) => ActionLabels.GetValueOrDefault(action, OtherAction);

    // 画面の絞り込み用の分類（T56 PR-2）。固定語の7つだけ。ActionLabels に無い操作・未知の操作は「その他」。
    public const string CategorySettings = "設定の変更", CategoryEntry = "参加登録・回答", CategoryView = "閲覧", CategoryDay = "受付・当日進行", CategoryNotify = "通知", CategoryBackup = "バックアップ・ロールバック", CategoryOther = "その他";
    public static readonly string[] Categories = [CategorySettings, CategoryEntry, CategoryView, CategoryDay, CategoryNotify, CategoryBackup, CategoryOther];
    static readonly Dictionary<string, string> ActionCategories = new(StringComparer.Ordinal)
    {
        [EventCreationService.AuditAction] = CategorySettings, [EventPresetService.UpdatedAction] = CategorySettings, [EventOverviewEditService.AuditAction] = CategorySettings, [EventHeaderImageService.SavedAction] = CategorySettings, [EventHeaderImageService.DeletedAction] = CategorySettings, [EventSelfReleaseSettingService.AuditAction] = CategorySettings,
        [EventTimetableEditService.SettingsAction] = CategorySettings, [EventTimetableEditService.AddedAction] = CategorySettings, [EventTimetableEditService.EditedAction] = CategorySettings,
        [EventTimetableEditService.MovedAction] = CategorySettings, [EventTimetableEditService.DeletedAction] = CategorySettings, [EventTimetableEditService.PartsAction] = CategorySettings,
        [EventTimetableEditService.ImportedAction] = CategorySettings, [EventPhaseEditService.ActivatedAction] = CategorySettings, [EventPhaseEditService.EditedAction] = CategorySettings,
        [EventPhaseEditService.DeletedAction] = CategorySettings, [EventPhaseEditService.AutoAction] = CategorySettings, [EventQuestionEditService.UpdatedAction] = CategorySettings,
        [EventQuestionEditService.EnabledAction] = CategorySettings, [EventQuestionEditService.MovedAction] = CategorySettings, [EventQuestionEditService.DeletedAction] = CategorySettings,
        [EventQuestionEditService.VisibilityAction] = CategorySettings, [EventQuestionEditService.BodyVisibilityAction] = CategorySettings,
        [CheckinItemService.UpdatedAction] = CategorySettings, [CheckinItemService.ConfirmedAction] = CategoryDay,
        [EventAdminAssignService.GrantedAction] = CategorySettings, [EventAdminAssignService.RevokedAction] = CategorySettings,
        [EventAnswerListService.ViewedAction] = CategoryView, [ProxySubjectService.ViewedAction] = CategoryView,
        [EventReleaseService.ReleasedAction] = CategoryEntry, [EventReleaseService.RemovedAction] = CategoryEntry,
        [EventEntryService.RegisteredAction] = CategoryEntry, [EventEntryService.ConvertedAction] = CategoryEntry, [EventEntryService.ProxyRegisteredAction] = CategoryEntry,
        [EventEntryService.ProxyConvertedAction] = CategoryEntry, [EventEntryService.ProxyAnswersAction] = CategoryEntry, [EventEntryService.AnswersAction] = CategoryEntry,
        [EventEntryService.CommentAction] = CategoryEntry, [EventEntryService.CommentDeletedAction] = CategoryEntry, [EventEntryService.CommentOwnDeletedAction] = CategoryEntry,
        [EventEntryService.SpectatorAction] = CategoryEntry,
        [EventEntryService.ProxySpectatorAction] = CategoryEntry,
        [EventWaitlistService.WaitRegisteredAction] = CategoryEntry, [EventWaitlistService.WaitCancelledAction] = CategoryEntry, [EventWaitlistService.PromotedAction] = CategoryEntry, [EventWaitlistSettingService.AuditAction] = CategorySettings,
        [CheckinQrService.IssuedAction] = CategoryDay, [CheckinReadService.ReadAction] = CategoryDay, [ReceptionCompleteService.CompletedAction] = CategoryDay, [ReceptionCancelService.CancelledAction] = CategoryDay,
        [ProgressRecordService.RecordedAction] = CategoryDay, [ProgressEstimateService.SavedAction] = CategoryDay, [ProgressShorteningService.ApprovedAction] = CategoryDay,
        [ManualNotificationService.SentAction] = CategoryNotify, [EventPushRuleService.EnabledAction] = CategoryNotify, [EventPushRuleService.DisabledAction] = CategoryNotify, [EventPushRuleService.LeadChangedAction] = CategoryNotify,
        [EventSnapshotService.TakenAction] = CategoryBackup, [EventSnapshotService.RolledBackAction] = CategoryBackup,
    };
    public static string ActionCategory(string action) => ActionCategories.GetValueOrDefault(action, CategoryOther);

    static string At(long seconds)
    {
        try { return DateTimeOffset.FromUnixTimeSeconds(seconds).ToUniversalTime().ToString("O"); }
        catch (ArgumentOutOfRangeException) { return DateTimeOffset.UnixEpoch.ToString("O"); }
    }

    /// <summary>Detail の読取時の防御（保存側のCHECKに加える）。制御・書式（双方向制御を含む）・行／段落区切りと対になっていないサロゲートを除き、前後の空白を除いて1000字（UTF-16単位。サロゲート対を割らない）までにする。空になればnull。</summary>
    public static string? CleanDetail(string? detail)
    {
        if (string.IsNullOrEmpty(detail)) return null;
        var sb = new System.Text.StringBuilder(Math.Min(detail.Length, DetailMax + 1));
        for (var i = 0; i < detail.Length; i++)
        {
            var ch = detail[i];
            if (char.IsHighSurrogate(ch) && i + 1 < detail.Length && char.IsLowSurrogate(detail[i + 1])) { sb.Append(ch).Append(detail[++i]); continue; }
            if (char.IsSurrogate(ch)) continue;
            var cat = char.GetUnicodeCategory(ch);
            if (cat is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator) continue;
            sb.Append(ch);
        }
        var t = sb.ToString().Trim();
        if (t.Length > DetailMax) { var n = DetailMax; if (char.IsHighSurrogate(t[n - 1])) n--; t = t[..n].TrimEnd(); }
        return t.Length == 0 ? null : t;
    }

    static string Short(string s) => s.Length <= 40 ? s : s[..40] + "…";

    /// <summary>操作者を画面へ渡すときの不透明な鍵（内部IDを返さない。イベントごとに異なる）。</summary>
    public static string ActorKey(string eventId, string actorId)
        => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"event-audit-actor/{eventId}/{actorId}")))[..16];

    public static async Task<EventAuditResult> ReadAsync(ApplicationDbContext db, AccountPasskeySession s, string eventId, CancellationToken ct, EventAuditQuery? query = null)
    {
        query ??= new();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
                .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
            if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return new(EventAdminAssignStatus.Unauthorized);
            var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Select(x => new { x.Title, Admin = x.Admins.Any(a => a.UserId == s.UserId) }).SingleOrDefaultAsync(ct);
            if (e is null || !user.IsAdmin && !e.Admin) return new(EventAdminAssignStatus.NotFound);

            var prefix = eventId + "/"; var upper = eventId + "0"; // '/'(0x2F) の次の文字は '0'(0x30)
            // 並びは「At の降順 → rowid の降順」（同じ秒なら後に書かれた行が先）。Audits.At は秒精度で Id はランダム／ハッシュのため、Id では決定的な順序にならない。
            // LINQ では rowid を並べ替えに使えないため、この1本だけ生SQL（値はすべてパラメーター。LIKEは使わない。保存モデル・migrationは変えない）。
            // 将来のプロバイダー切替（PostgreSQL等）では、ここを挿入順の列（identity／sequence）での並びへ置き換える（docs/ui/EVENT-AUDIT-CONNECTION.ja.md）。
            // 操作者の候補（このイベントの記録に現れる人。新しい順に最大200）。鍵は不透明で、絞り込みの照合にも使う。
            var actorRows = await db.Database.SqlQuery<ActorRaw>($"""
                SELECT a."ActorId" AS "ActorId"
                FROM "Audits" AS a
                WHERE a."EntityId" = {eventId} OR (a."EntityId" >= {prefix} AND a."EntityId" < {upper})
                   OR EXISTS (SELECT 1 FROM "Phases" p WHERE p."EventId" = {eventId} AND p."Id" = a."EntityId")
                   OR EXISTS (SELECT 1 FROM "TimeParts" p WHERE p."EventId" = {eventId} AND p."Id" = a."EntityId")
                   OR EXISTS (SELECT 1 FROM "Songs" p WHERE p."EventId" = {eventId} AND p."Id" = a."EntityId")
                   OR EXISTS (SELECT 1 FROM "EventQuestions" p WHERE p."EventId" = {eventId} AND p."Id" = a."EntityId")
                GROUP BY a."ActorId"
                ORDER BY MAX(a."At") DESC, a."ActorId"
                LIMIT 200
                """).ToListAsync(ct);
            var actorIdByKey = actorRows.ToDictionary(a => ActorKey(eventId, a.ActorId), a => a.ActorId, StringComparer.Ordinal);
            var hasActor = query.ActorKey is null ? 0 : 1;
            var filterActorId = query.ActorKey is not null && actorIdByKey.TryGetValue(query.ActorKey, out var fid) ? fid : "";
            var hasCursor = query.BeforeAt is null ? 0 : 1; var curAt = query.BeforeAt ?? 0; var curRow = query.BeforeRow ?? 0;
            var hasFrom = query.From is null ? 0 : 1; var from = query.From ?? 0;
            var hasTo = query.ToExclusive is null ? 0 : 1; var to = query.ToExclusive ?? 0;
            var found = hasActor == 1 && filterActorId.Length == 0 ? new List<AuditRaw>() : await db.Database.SqlQuery<AuditRaw>($"""
                SELECT a."At" AS "At", a.rowid AS "Row", a."ActorId" AS "ActorId", a."Action" AS "Action", a."EntityId" AS "EntityId", a."Detail" AS "Detail"
                FROM "Audits" AS a
                WHERE (a."EntityId" = {eventId} OR (a."EntityId" >= {prefix} AND a."EntityId" < {upper})
                   OR EXISTS (SELECT 1 FROM "Phases" p WHERE p."EventId" = {eventId} AND p."Id" = a."EntityId")
                   OR EXISTS (SELECT 1 FROM "TimeParts" p WHERE p."EventId" = {eventId} AND p."Id" = a."EntityId")
                   OR EXISTS (SELECT 1 FROM "Songs" p WHERE p."EventId" = {eventId} AND p."Id" = a."EntityId")
                   OR EXISTS (SELECT 1 FROM "EventQuestions" p WHERE p."EventId" = {eventId} AND p."Id" = a."EntityId"))
                  AND ({hasActor} = 0 OR a."ActorId" = {filterActorId})
                  AND ({hasFrom} = 0 OR a."At" >= {from})
                  AND ({hasTo} = 0 OR a."At" < {to})
                  AND ({hasCursor} = 0 OR a."At" < {curAt} OR (a."At" = {curAt} AND a.rowid < {curRow}))
                ORDER BY a."At" DESC, a.rowid DESC
                LIMIT {Max + 1}
                """).ToListAsync(ct);
            var truncated = found.Count > Max;
            if (truncated) found.RemoveAt(Max);
            var next = truncated ? found[^1].At + "." + found[^1].Row : null;

            // 種別・名称の解決（このイベントの行だけを、必要なIDで引く）。
            var ids = found.Select(f => f.EntityId).Distinct(StringComparer.Ordinal).ToArray();
            var phases = await db.Phases.AsNoTracking().Where(p => p.EventId == eventId && ids.Contains(p.Id)).Select(p => new { p.Id, p.Name, p.DeletedAt }).ToListAsync(ct);
            var parts = await db.TimeParts.AsNoTracking().Where(p => p.EventId == eventId && ids.Contains(p.Id)).Select(p => new { p.Id, p.Name, p.SongId, p.DeletedAt }).ToListAsync(ct);
            // 曲のタイムパートは Name が空（曲名は Songs.Title）。名称が空のときは曲名で補う（空のまま「タイムパート：」と出さない）。
            var partSongIds = parts.Where(p => string.IsNullOrWhiteSpace(p.Name) && p.SongId is not null).Select(p => p.SongId!).Distinct(StringComparer.Ordinal).ToArray();
            var partSongTitles = partSongIds.Length == 0 ? new Dictionary<string, string>() : await db.Songs.AsNoTracking().Where(x => x.EventId == eventId && partSongIds.Contains(x.Id)).Select(x => new { x.Id, x.Title }).ToDictionaryAsync(x => x.Id, x => x.Title, StringComparer.Ordinal, ct);
            var songs = await db.Songs.AsNoTracking().Where(p => p.EventId == eventId && ids.Contains(p.Id)).Select(p => new { p.Id, Name = p.Title, p.DeletedAt }).ToListAsync(ct);
            var questions = await db.EventQuestions.AsNoTracking().Where(p => p.EventId == eventId && ids.Contains(p.Id)).Select(p => new { p.Id, Name = p.Text, p.DeletedAt }).ToListAsync(ct);
            var assigned = found.Where(f => f.EntityId.StartsWith(prefix, StringComparison.Ordinal)).Select(f => f.EntityId[prefix.Length..]).Distinct(StringComparer.Ordinal).ToArray();
            var actorIds = found.Select(f => f.ActorId).Concat(actorRows.Select(a => a.ActorId)).Concat(assigned).Distinct(StringComparer.Ordinal).ToArray();
            var names = (await db.Users.AsNoTracking().Where(u => actorIds.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName }).ToListAsync(ct))
                .ToDictionary(u => u.Id, u => u.DisplayName, StringComparer.Ordinal);
            string Person(string id) => names.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n) ? Short(n) : UnknownUser;

            (string Kind, string Label) Entity(string entityId)
            {
                if (entityId == eventId) return ("イベント", string.IsNullOrWhiteSpace(e.Title) ? "イベント" : Short(e.Title));
                if (entityId.StartsWith(prefix, StringComparison.Ordinal)) return ("担当管理者", Person(entityId[prefix.Length..]));
                if (phases.FirstOrDefault(p => p.Id == entityId) is { } ph) return ("フェーズ", ph.DeletedAt is null ? Short(ph.Name) : DeletedLabel + "のフェーズ");
                if (parts.FirstOrDefault(p => p.Id == entityId) is { } tp) return ("タイムパート", tp.DeletedAt is null ? Short(!string.IsNullOrWhiteSpace(tp.Name) ? tp.Name : tp.SongId is not null && partSongTitles.TryGetValue(tp.SongId, out var st) ? st : "") : DeletedLabel + "のタイムパート");
                if (songs.FirstOrDefault(p => p.Id == entityId) is { } so) return ("曲", so.DeletedAt is null ? Short(so.Name) : DeletedLabel + "の曲");
                if (questions.FirstOrDefault(p => p.Id == entityId) is { } q) return ("設問", q.DeletedAt is null ? Short(q.Name) : DeletedLabel + "の設問");
                return ("その他", DeletedLabel);
            }

            var rows = found.Select(f => { var (kind, label) = Entity(f.EntityId); return new EventAuditRow(At(f.At), Person(f.ActorId), kind, label, ActionLabel(f.Action), CleanDetail(f.Detail), ActionCategory(f.Action)); }).ToArray();
            await snapshot.CommitAsync(ct);
            var actors = actorRows.Select(a => new EventAuditActor(ActorKey(eventId, a.ActorId), Person(a.ActorId))).ToArray();
            return new(EventAdminAssignStatus.Ok, rows, truncated, next, actors);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { return new(EventAdminAssignStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }
}

/// <summary>イベント監査ログ閲覧のエンドポイント（GET のみ・本文／クエリ不可・no-store）。非担当・不明は区別せず同じ本文の404。</summary>
public static class EventAuditEndpoints
{
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、監査ログを閲覧する権限がありません。";
    const string Failed = "監査ログを読み込めませんでした。時間をおいて再度お試しください。";

    public static void MapSemEventAudit(this WebApplication app) =>
        app.MapGet("/api/ui/events/{id}/audit", async (HttpContext c, string id, ApplicationDbContext db) =>
        {
            try { await Read(c, id, db); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);

    static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    /// <summary>許す問合せは <c>before</c>（前のページの続き。「秒.行番号」の数字だけ）・<c>from</c>／<c>to</c>（日本時間の日付 yyyy-MM-dd。to はその日を含む）・<c>actor</c>（候補の鍵。16桁の小文字16進）の4つだけ。重複・未知の名前・形式違い・from＞to・範囲外は null（400）。</summary>
    public static EventAuditQuery? ParseQuery(IQueryCollection q, string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return new();
        if (raw.Length > 200) return null;
        long? bat = null, brow = null, from = null, to = null; string? actor = null;
        foreach (var (k, v) in q)
        {
            if (v.Count != 1 || v[0] is not { } x) return null;
            switch (k)
            {
                case "before":
                    {
                        var parts = x.Split('.');
                        if (parts.Length != 2 || parts.Any(t => t.Length is 0 or > 18 || !t.All(char.IsAsciiDigit)) || !long.TryParse(parts[0], out var a) || !long.TryParse(parts[1], out var r)) return null;
                        bat = a; brow = r; break;
                    }
                case "from":
                case "to":
                    {
                        if (!DateOnly.TryParseExact(x, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) || d.Year < 2000 || d.Year > 2200) return null;
                        var start = new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), Jst).ToUnixTimeSeconds();
                        if (k == "from") from = start; else to = start + 86400;
                        break;
                    }
                case "actor":
                    if (x.Length != 16 || !x.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f')) return null;
                    actor = x; break;
                default: return null;
            }
        }
        if (from is not null && to is not null && from >= to) return null;
        return new(bat, brow, from, to, actor);
    }

    static async Task Read(HttpContext c, string id, ApplicationDbContext db)
    {
        c.Response.Headers.CacheControl = "no-store";
        var parsed = ParseQuery(c.Request.Query, c.Request.QueryString.Value);
        if (parsed is null) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "絞り込みの指定が正しくありません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await EventAuditReader.ReadAsync(db, session, id, c.RequestAborted, parsed);
        switch (r.Status)
        {
            case EventAdminAssignStatus.Ok:
                await c.Response.WriteAsJsonAsync(new
                {
                    rows = r.Rows!.Select(x => new { at = x.At, actorDisplayName = x.ActorDisplayName, entityKind = x.EntityKind, entityLabel = x.EntityLabel, action = x.Action, detail = x.Detail, category = x.Category }),
                    truncated = r.Truncated,
                    next = r.Next,
                    actors = r.Actors!.Select(a => new { key = a.Key, displayName = a.DisplayName })
                }, c.RequestAborted);
                break;
            case EventAdminAssignStatus.Unauthorized: await JsonPostBoundary.WriteError(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
            case EventAdminAssignStatus.NotFound: await JsonPostBoundary.WriteError(c, StatusCodes.Status404NotFound, NotFound); break;
            default: await JsonPostBoundary.WriteError(c, StatusCodes.Status500InternalServerError, Failed); break;
        }
    }
}
