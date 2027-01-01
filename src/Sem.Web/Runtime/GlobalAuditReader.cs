using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>操作履歴の1行（5W：時刻・操作者・操作項目1〔システム／イベント〕・操作項目2〔設定項目／イベント名〕・操作内容）。<c>Id</c> は詳細の取得に使う（<c>Audits.Id</c>）。</summary>
public sealed record GlobalAuditRow(string Id, string At, string ActorDisplayName, string Scope, string Item, string ActionLabel, string EventTitle, string EntityKind, string EntityLabel, string? Detail, bool StateRecorded);
/// <summary>履歴の問合せ。<c>Limit</c> は1回に返す件数（<see cref="GlobalAuditReader.Limits"/> のどれか。省略は <see cref="GlobalAuditReader.Max"/>）。
/// 列の絞り込み（<c>Actor</c>・<c>Item</c>・<c>ActionText</c>・<c>Reviewer</c>・<c>Summary</c> は表示名・表示文への部分一致で大小無視、<c>Scope</c>・<c>Result</c> は完全一致）は、すべて AND。</summary>
public sealed record GlobalAuditQuery(long? BeforeAt = null, long? BeforeRow = null, long? From = null, long? ToExclusive = null, int? Limit = null,
    string? Actor = null, string? Scope = null, string? Item = null, string? ActionText = null, string? Reviewer = null, string? Summary = null, string? Result = null)
{
    public bool HasColumnFilter => Actor is not null || Scope is not null || Item is not null || ActionText is not null || Reviewer is not null || Summary is not null || Result is not null;
    public static bool Has(string value, string? needle) => needle is null || value.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
public sealed record GlobalAuditResult(EventAdminAssignStatus Status, GlobalAuditRow[]? Rows = null, bool Truncated = false, string? Next = null);
public sealed record GlobalAuditState(string Key, string Value);
/// <summary>操作の詳細。<c>Before</c>／<c>After</c> は項目名と値の組。<c>StateRecorded</c> が false なら状態データそのものが無い（導入前、または状態データをまだ残さない操作）。</summary>
public sealed record GlobalAuditDetail(GlobalAuditRow Row, bool StateRecorded, GlobalAuditState[]? Before, GlobalAuditState[]? After);
public sealed record GlobalAuditDetailResult(EventAdminAssignStatus Status, GlobalAuditDetail? Detail = null);

/// <summary>
/// 全体管理者向けの「操作履歴」（サービス管理の履歴）。<c>Audits</c> の新しい順に、イベントをまたいで読み取る（読取専用）。1ページ <see cref="Max"/> 件で、続きは <c>before</c>（「秒.行番号」）で取得する。
/// 操作名・変更内容の整形は <see cref="EventAuditReader"/> と同じ（<c>CleanDetail</c>）。システムの操作は <see cref="OperationHistoryCatalog"/> で設定項目と操作内容を決める。
/// 権限は毎回DBで確認する（通常セッション・有効・メール確認済み・SecurityStamp一致・失効なし、かつ全体管理者）。担当管理者でも全体管理者でない場合は、存在を明かさず NotFound を返す。
/// 応答にメール・秘密値は含めない。操作者が削除済みアカウントのときは表示名を出さず「削除済みユーザー」とする。
/// </summary>
public static class GlobalAuditReader
{
    sealed record AuditRaw(string Id, long At, long Row, string ActorId, string Action, string EntityId, string? Detail, long Recorded);

    public const int Max = 200;
    /// <summary>画面で選べる1回の件数。</summary>
    public static readonly int[] Limits = [20, 50, 100, 200];
    /// <summary>列の絞り込みがあるとき、1回の要求で調べる記録の上限（超えたら「続きを検索」の目印を返す）。</summary>
    public const int ScanCap = 5000;
    const int ScanBatch = 500;
    public const string DeletedUser = "削除済みユーザー";
    /// <summary>起動時の自動適用が監査へ書く操作者（Sem.Hosting の自動適用の操作者と同じ値。Web から適用コアを参照しない決まりのため値で持ち、検査で一致を確かめる）。</summary>
    public const string AutoMigrationActorId = "host-migration";

    static string Short(string s) => s.Length <= 40 ? s : s[..40] + "…";

    static string At(long seconds)
    {
        try { return DateTimeOffset.FromUnixTimeSeconds(seconds).ToUniversalTime().ToString("O"); }
        catch (ArgumentOutOfRangeException) { return DateTimeOffset.UnixEpoch.ToString("O"); }
    }

    static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    /// <summary>許す問合せは <c>before</c>（「秒.行番号」の数字だけ）・<c>from</c>／<c>to</c>（日本時間の日付 yyyy-MM-dd。to はその日を含む）だけ。重複・未知の名前・形式違い・from＞to は null。</summary>
    public static GlobalAuditQuery? ParseQuery(IQueryCollection q, string? raw, bool approvals = false)
    {
        if (string.IsNullOrEmpty(raw)) return new();
        if (raw.Length > 900) return null;
        long? bat = null, brow = null, from = null, to = null; int? limit = null;
        string? actor = null, scope = null, item = null, action = null, reviewer = null, summary = null, result = null;
        static string? Text(string x) => x.Length is 0 or > 50 || x.Any(ch => char.IsControl(ch) || char.GetUnicodeCategory(ch) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator) || x.Trim().Length == 0 ? null : x.Trim();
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
                        if (!DateOnly.TryParseExact(x, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) || d.Year < 2000 || d.Year > 2100) return null;
                        var start = new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), Jst).ToUnixTimeSeconds();
                        if (k == "from") from = start; else to = start + 86400;
                        break;
                    }
                case "limit":
                    if (!int.TryParse(x, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) || !Limits.Contains(n)) return null;
                    limit = n; break;
                case "actor" when !approvals: if ((actor = Text(x)) is null) return null; break;
                case "applicant" when approvals: if ((actor = Text(x)) is null) return null; break;
                case "scope" when !approvals: if (x is not ("システム" or "イベント")) return null; scope = x; break;
                case "item" when !approvals: if ((item = Text(x)) is null) return null; break;
                case "action" when !approvals: if ((action = Text(x)) is null) return null; break;
                case "reviewer" when approvals: if ((reviewer = Text(x)) is null) return null; break;
                case "summary" when approvals: if ((summary = Text(x)) is null) return null; break;
                case "result" when approvals: if (x is not ("Approved" or "Rejected")) return null; result = x; break;
                default: return null;
            }
        }
        if (from is not null && to is not null && from >= to) return null;
        return new(bat, brow, from, to, limit, actor, scope, item, action, reviewer, summary, result);
    }

    /// <summary>通常セッションの再確認と全体管理者の確認（読取専用スナップショットの中）。</summary>
    internal static async Task<EventAdminAssignStatus> AuthorizeAsync(ApplicationDbContext db, AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return EventAdminAssignStatus.Unauthorized;
        return user.IsAdmin ? EventAdminAssignStatus.Ok : EventAdminAssignStatus.NotFound;
    }

    public static async Task<GlobalAuditResult> ReadAsync(ApplicationDbContext db, AccountPasskeySession s, GlobalAuditQuery query, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var auth = await AuthorizeAsync(db, s, ct);
            if (auth != EventAdminAssignStatus.Ok) return new(auth);

            // 並びは「At の降順 → rowid の降順」（EventAuditReader と同じ理由。この1本だけ生SQL。値はパラメーター）。続きは (At, rowid) の組で切る。
            // 列の絞り込み（操作者・操作項目・操作内容は、表示に使う名前・ラベルへの一致）は、1行ずつ組み立てた表示値で判定する。足りるまで古い方へ進み、
            // 調べた記録が ScanCap を超えたら、そこまでで返して「続き」の目印を付ける。
            var limit = query.Limit ?? Max;
            var hasCursor = query.BeforeAt is null ? 0 : 1; var curAt = query.BeforeAt ?? 0; var curRow = query.BeforeRow ?? 0;
            var hasFrom = query.From is null ? 0 : 1; var from = query.From ?? 0;
            var hasTo = query.ToExclusive is null ? 0 : 1; var to = query.ToExclusive ?? 0;
            var batchSize = query.HasColumnFilter ? ScanBatch : limit + 1;
            var rows = new List<GlobalAuditRow>(); string? next = null; var truncated = false; var scanned = 0;
            while (true)
            {
                var found = await db.Database.SqlQuery<AuditRaw>($"""
                    SELECT a."Id" AS "Id", a."At" AS "At", a.rowid AS "Row", a."ActorId" AS "ActorId", a."Action" AS "Action", a."EntityId" AS "EntityId", a."Detail" AS "Detail",
                           CASE WHEN a."BeforeState" IS NOT NULL OR a."AfterState" IS NOT NULL THEN 1 ELSE 0 END AS "Recorded"
                    FROM "Audits" AS a
                    WHERE ({hasFrom} = 0 OR a."At" >= {from})
                      AND ({hasTo} = 0 OR a."At" < {to})
                      AND ({hasCursor} = 0 OR a."At" < {curAt} OR (a."At" = {curAt} AND a.rowid < {curRow}))
                    ORDER BY a."At" DESC, a.rowid DESC
                    LIMIT {batchSize}
                    """).ToListAsync(ct);
                if (found.Count == 0) break;
                var built = await BuildRowsAsync(db, found, ct);
                for (var i = 0; i < built.Length; i++)
                {
                    scanned++;
                    if (!Matches(built[i], query)) continue;
                    if (rows.Count == limit) { truncated = true; break; }
                    rows.Add(built[i]); next = found[i].At + "." + found[i].Row;
                }
                if (truncated) break; // next は最後に返した行
                hasCursor = 1; curAt = found[^1].At; curRow = found[^1].Row;
                if (found.Count < batchSize) { next = null; break; }
                if (scanned >= ScanCap) { truncated = true; next = curAt + "." + curRow; break; }
            }
            if (!truncated) next = null;
            await snapshot.CommitAsync(ct);
            return new(EventAdminAssignStatus.Ok, rows.ToArray(), truncated, next);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { return new(EventAdminAssignStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>1件の詳細：行の5Wに加えて、操作前・操作後の状態データ（無ければ null）。IDの形式は呼び出し側（エンドポイント）で検査する。</summary>
    public static async Task<GlobalAuditDetailResult> ReadDetailAsync(ApplicationDbContext db, AccountPasskeySession s, string id, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var auth = await AuthorizeAsync(db, s, ct);
            if (auth != EventAdminAssignStatus.Ok) return new(auth);
            var found = await db.Database.SqlQuery<AuditRaw>($"""
                SELECT a."Id" AS "Id", a."At" AS "At", a.rowid AS "Row", a."ActorId" AS "ActorId", a."Action" AS "Action", a."EntityId" AS "EntityId", a."Detail" AS "Detail",
                       CASE WHEN a."BeforeState" IS NOT NULL OR a."AfterState" IS NOT NULL THEN 1 ELSE 0 END AS "Recorded"
                FROM "Audits" AS a
                WHERE a."Id" = {id}
                LIMIT 1
                """).ToListAsync(ct);
            if (found.Count == 0) return new(EventAdminAssignStatus.NotFound);
            var states = await db.Audits.AsNoTracking().Where(a => a.Id == id).Select(a => new { a.BeforeState, a.AfterState }).SingleAsync(ct);
            var row = (await BuildRowsAsync(db, found, ct))[0];
            var before = AuditState.Parse(states.BeforeState)?.Select(x => new GlobalAuditState(x.Key, x.Value)).ToArray();
            var after = AuditState.Parse(states.AfterState)?.Select(x => new GlobalAuditState(x.Key, x.Value)).ToArray();
            await snapshot.CommitAsync(ct);
            return new(EventAdminAssignStatus.Ok, new(row, found[0].Recorded == 1, before, after));
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { return new(EventAdminAssignStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    static bool Matches(GlobalAuditRow row, GlobalAuditQuery q) =>
        (q.Scope is null || row.Scope == q.Scope) && GlobalAuditQuery.Has(row.ActorDisplayName, q.Actor) && GlobalAuditQuery.Has(row.Item, q.Item) && GlobalAuditQuery.Has(row.ActionLabel, q.ActionText);

    static async Task<GlobalAuditRow[]> BuildRowsAsync(ApplicationDbContext db, List<AuditRaw> found, CancellationToken ct)
    {
        var ids = found.Select(f => f.EntityId).Distinct(StringComparer.Ordinal).ToArray();
        var events = await db.SessionEvents.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.Title }).ToListAsync(ct);
        var phases = await db.Phases.AsNoTracking().Where(p => ids.Contains(p.Id)).Select(p => new { p.Id, p.EventId, p.Name, p.DeletedAt }).ToListAsync(ct);
        var parts = await db.TimeParts.AsNoTracking().Where(p => ids.Contains(p.Id)).Select(p => new { p.Id, p.EventId, p.Name, p.DeletedAt }).ToListAsync(ct);
        var songs = await db.Songs.AsNoTracking().Where(p => ids.Contains(p.Id)).Select(p => new { p.Id, p.EventId, Name = p.Title, p.DeletedAt }).ToListAsync(ct);
        var questions = await db.EventQuestions.AsNoTracking().Where(p => ids.Contains(p.Id)).Select(p => new { p.Id, p.EventId, Name = p.Text, p.DeletedAt }).ToListAsync(ct);
        // 担当管理者の割当は EntityId が「<eventId>/<userId>」。
        var assigned = found.Select(f => (Id: f.EntityId, Slash: f.EntityId.IndexOf('/'))).Where(x => x.Slash > 0).Select(x => (EventId: x.Id[..x.Slash], UserId: x.Id[(x.Slash + 1)..])).ToArray();
        var eventIds = events.Select(e => e.Id).Concat(phases.Select(p => p.EventId)).Concat(parts.Select(p => p.EventId)).Concat(songs.Select(p => p.EventId))
            .Concat(questions.Select(p => p.EventId)).Concat(assigned.Select(a => a.EventId)).Distinct(StringComparer.Ordinal).ToArray();
        var titles = (await db.SessionEvents.AsNoTracking().Where(x => eventIds.Contains(x.Id)).Select(x => new { x.Id, x.Title }).ToListAsync(ct))
            .ToDictionary(x => x.Id, x => x.Title, StringComparer.Ordinal);
        var actorIds = found.Select(f => f.ActorId).Concat(assigned.Select(a => a.UserId)).Distinct(StringComparer.Ordinal).ToArray();
        var names = (await db.Users.AsNoTracking().Where(u => actorIds.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName }).ToListAsync(ct))
            .ToDictionary(u => u.Id, u => u.DisplayName, StringComparer.Ordinal);
        var deleted = (await db.DeletedAccounts.AsNoTracking().Where(d => actorIds.Contains(d.UserId)).Select(d => d.UserId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        // サーバー側（起動時・保守・運用者）の操作者は利用者ではないため、固定の名前で示す。
        static string? HostActor(string id) => id switch
        {
            AutoMigrationActorId => "サーバー（起動時の自動更新）",
            Sem.Authentication.HostEmergencyRecovery.ActorId => "運用者（サーバーでの操作）",
            Sem.Hosting.MigrationWeb.CodeActorId => "保守コードでの操作",
            _ => null,
        };
        string Person(string id) => HostActor(id) is { } host ? host : deleted.Contains(id) ? DeletedUser : names.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n) ? Short(n) : EventAuditReader.UnknownUser;
        string Title(string? eventId) => eventId is not null && titles.TryGetValue(eventId, out var t) && !string.IsNullOrWhiteSpace(t) ? Short(t) : "";

            (string EventTitle, string Kind, string Label) Entity(string entityId)
            {
                if (entityId.StartsWith("invitation:", StringComparison.Ordinal)) return ("", "招待", "招待からの登録");
                if (entityId == "setup:privileged") return ("", "初期設定", "特権アカウント");
                if (entityId.StartsWith("event-preset:", StringComparison.Ordinal)) return ("", "イベントプリセット", entityId["event-preset:".Length..] switch { "phase" => "フェーズ", "timetable" => "タイムテーブル", "question" => "イベント設問", "checkin" => "チェックイン項目", _ => "イベントプリセット" });
                if (entityId.StartsWith(NoticeQuestionService.EntityPrefix, StringComparison.Ordinal)) return ("", "通知の設問セット", "設問セット");
                if (entityId == "mail-template:common") return ("", "メール文面", "共通項目（サービス名・署名）");
                if (entityId.StartsWith("mail-template:", StringComparison.Ordinal)) return ("", "メール文面", MailTemplateLabels.Kind(entityId["mail-template:".Length..]));
                if (events.FirstOrDefault(x => x.Id == entityId) is { } ev) return (Title(ev.Id), "イベント", Title(ev.Id) is { Length: > 0 } t ? t : "イベント");
                var slash = entityId.IndexOf('/');
                if (slash > 0 && titles.ContainsKey(entityId[..slash])) return (Title(entityId[..slash]), "担当管理者", Person(entityId[(slash + 1)..]));
                if (phases.FirstOrDefault(p => p.Id == entityId) is { } ph) return (Title(ph.EventId), "フェーズ", ph.DeletedAt is null ? Short(ph.Name) : EventAuditReader.DeletedLabel + "のフェーズ");
                if (parts.FirstOrDefault(p => p.Id == entityId) is { } tp) return (Title(tp.EventId), "タイムパート", tp.DeletedAt is null ? Short(tp.Name) : EventAuditReader.DeletedLabel + "のタイムパート");
                if (songs.FirstOrDefault(p => p.Id == entityId) is { } so) return (Title(so.EventId), "曲", so.DeletedAt is null ? Short(so.Name) : EventAuditReader.DeletedLabel + "の曲");
                if (questions.FirstOrDefault(p => p.Id == entityId) is { } q) return (Title(q.EventId), "設問", q.DeletedAt is null ? Short(q.Name) : EventAuditReader.DeletedLabel + "の設問");
                return ("", "その他", EventAuditReader.DeletedLabel);
            }


        return found.Select(f =>
        {
            var (title, kind, label) = Entity(f.EntityId);
            string scope, item, actionLabel;
            if (OperationHistoryCatalog.SystemOperation(f.Action) is { } sys)
            {
                scope = "システム"; actionLabel = sys.Label;
                // 設定項目に、対象の名前（メール文面の種類・プリセットの種類など）が分かるときは添える。
                item = kind is "メール文面" or "イベントプリセット" && label.Length > 0 && label != EventAuditReader.DeletedLabel ? sys.Item + "：" + label : sys.Item;
            }
            else if (title.Length > 0) { scope = "イベント"; item = title; actionLabel = EventAuditReader.ActionLabel(f.Action); }
            else { scope = "システム"; item = OperationHistoryCatalog.Other; actionLabel = EventAuditReader.ActionLabel(f.Action); }
            return new GlobalAuditRow(f.Id, At(f.At), Person(f.ActorId), scope, item, actionLabel, title, kind, label, EventAuditReader.CleanDetail(f.Detail), f.Recorded == 1);
        }).ToArray();
    }
}

public static class GlobalAuditEndpoints
{
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "操作履歴を閲覧する権限がありません。";
    const string Failed = "操作履歴を読み込めませんでした。時間をおいて再度お試しください。";

    public static void MapSemGlobalAudit(this WebApplication app)
    {
        app.MapGet("/api/ui/admin/audit", async (HttpContext c, ApplicationDbContext db) =>
        {
            try { await Read(c, db); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapGet("/api/ui/admin/audit/{id}", async (HttpContext c, ApplicationDbContext db, string id) =>
        {
            try { await ReadDetail(c, db, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
    }

    static object RowOf(GlobalAuditRow x) => new
    {
        id = x.Id, at = x.At, actorDisplayName = x.ActorDisplayName, scope = x.Scope, item = x.Item, action = x.ActionLabel,
        eventTitle = x.EventTitle, entityKind = x.EntityKind, entityLabel = x.EntityLabel, detail = x.Detail, stateRecorded = x.StateRecorded
    };

    static async Task<bool> Reject(HttpContext c, EventAdminAssignStatus status)
    {
        switch (status)
        {
            case EventAdminAssignStatus.Ok: return false;
            case EventAdminAssignStatus.Unauthorized: await JsonPostBoundary.WriteError(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventAdminAssignStatus.NotFound: await JsonPostBoundary.WriteError(c, StatusCodes.Status404NotFound, NotFound); return true;
            default: await JsonPostBoundary.WriteError(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static async Task Read(HttpContext c, ApplicationDbContext db)
    {
        c.Response.Headers.CacheControl = "no-store";
        var parsed = GlobalAuditReader.ParseQuery(c.Request.Query, c.Request.QueryString.Value);
        if (parsed is null) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "絞り込みの指定が正しくありません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await GlobalAuditReader.ReadAsync(db, session, parsed, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(new { rows = r.Rows!.Select(RowOf), truncated = r.Truncated, next = r.Next }, c.RequestAborted);
    }

    static async Task ReadDetail(HttpContext c, ApplicationDbContext db, string id)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        if (id.Length is 0 or > 200 || id.Any(ch => ch < 0x20 || ch > 0x7e)) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "操作の指定が正しくありません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await GlobalAuditReader.ReadDetailAsync(db, session, id, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        var d = r.Detail!;
        await c.Response.WriteAsJsonAsync(new
        {
            row = RowOf(d.Row), stateRecorded = d.StateRecorded,
            before = d.Before?.Select(x => new { key = x.Key, value = x.Value }), after = d.After?.Select(x => new { key = x.Key, value = x.Value })
        }, c.RequestAborted);
    }
}
