using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public sealed record GlobalAuditRow(string At, string ActorDisplayName, string EventTitle, string EntityKind, string EntityLabel, string Action, string? Detail);
public sealed record GlobalAuditResult(EventAdminAssignStatus Status, GlobalAuditRow[]? Rows = null, bool Truncated = false);

/// <summary>
/// 全体管理者向けの全体の監査履歴（T63）。<c>Audits</c> の新しい順に最大 <see cref="Max"/> 件を、イベントをまたいで読み取る。読取専用で、保存モデルは変えない。
/// 操作名・変更内容の整形は <see cref="EventAuditReader"/> と同じ（<c>ActionLabel</c>／<c>CleanDetail</c>）。権限は毎回DBで確認する（通常セッション・有効・メール確認済み・SecurityStamp一致・失効なし、かつ全体管理者）。
/// 担当管理者でも全体管理者でない場合は、存在を明かさず NotFound を返す。応答にメール・秘密値は含めない。
/// </summary>
public static class GlobalAuditReader
{
    sealed record AuditRaw(long At, string ActorId, string Action, string EntityId, string? Detail);

    public const int Max = 200;

    static string Short(string s) => s.Length <= 40 ? s : s[..40] + "…";

    static string At(long seconds)
    {
        try { return DateTimeOffset.FromUnixTimeSeconds(seconds).ToUniversalTime().ToString("O"); }
        catch (ArgumentOutOfRangeException) { return DateTimeOffset.UnixEpoch.ToString("O"); }
    }

    public static async Task<GlobalAuditResult> ReadAsync(ApplicationDbContext db, AccountPasskeySession s, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
                .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
            if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return new(EventAdminAssignStatus.Unauthorized);
            if (!user.IsAdmin) return new(EventAdminAssignStatus.NotFound);

            // 並びは「At の降順 → rowid の降順」（EventAuditReader と同じ理由。この1本だけ生SQL。値はパラメーター）。
            var found = await db.Database.SqlQuery<AuditRaw>($"""
                SELECT a."At" AS "At", a."ActorId" AS "ActorId", a."Action" AS "Action", a."EntityId" AS "EntityId", a."Detail" AS "Detail"
                FROM "Audits" AS a
                ORDER BY a."At" DESC, a.rowid DESC
                LIMIT {Max + 1}
                """).ToListAsync(ct);
            var truncated = found.Count > Max;
            if (truncated) found.RemoveAt(Max);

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
            string Person(string id) => names.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n) ? Short(n) : EventAuditReader.UnknownUser;
            string Title(string? eventId) => eventId is not null && titles.TryGetValue(eventId, out var t) && !string.IsNullOrWhiteSpace(t) ? Short(t) : "";

            (string EventTitle, string Kind, string Label) Entity(string entityId)
            {
                if (entityId.StartsWith("invitation:", StringComparison.Ordinal)) return ("", "招待", "招待からの登録");
                if (entityId == "setup:privileged") return ("", "初期設定", "特権アカウント");
                if (entityId.StartsWith("event-preset:", StringComparison.Ordinal)) return ("", "イベントプリセット", entityId["event-preset:".Length..] switch { "phase" => "フェーズ", "timetable" => "タイムテーブル", "question" => "イベント設問", "checkin" => "チェックイン項目", _ => "イベントプリセット" });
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

            var rows = found.Select(f => { var (title, kind, label) = Entity(f.EntityId); return new GlobalAuditRow(At(f.At), Person(f.ActorId), title, kind, label, EventAuditReader.ActionLabel(f.Action), EventAuditReader.CleanDetail(f.Detail)); }).ToArray();
            await snapshot.CommitAsync(ct);
            return new(EventAdminAssignStatus.Ok, rows, truncated);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { return new(EventAdminAssignStatus.Failed); }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }
}

public static class GlobalAuditEndpoints
{
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "全体の監査履歴を閲覧する権限がありません。";
    const string Failed = "監査履歴を読み込めませんでした。時間をおいて再度お試しください。";

    public static void MapSemGlobalAudit(this WebApplication app) =>
        app.MapGet("/api/ui/admin/audit", async (HttpContext c, ApplicationDbContext db) =>
        {
            try { await Read(c, db); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);

    static async Task Read(HttpContext c, ApplicationDbContext db)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await GlobalAuditReader.ReadAsync(db, session, c.RequestAborted);
        switch (r.Status)
        {
            case EventAdminAssignStatus.Ok:
                await c.Response.WriteAsJsonAsync(new
                {
                    rows = r.Rows!.Select(x => new { at = x.At, actorDisplayName = x.ActorDisplayName, eventTitle = x.EventTitle, entityKind = x.EntityKind, entityLabel = x.EntityLabel, action = x.Action, detail = x.Detail }),
                    truncated = r.Truncated
                }, c.RequestAborted);
                break;
            case EventAdminAssignStatus.Unauthorized: await JsonPostBoundary.WriteError(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
            case EventAdminAssignStatus.NotFound: await JsonPostBoundary.WriteError(c, StatusCodes.Status404NotFound, NotFound); break;
            default: await JsonPostBoundary.WriteError(c, StatusCodes.Status500InternalServerError, Failed); break;
        }
    }
}
