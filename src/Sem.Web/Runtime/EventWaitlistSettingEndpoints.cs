using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

public enum EventWaitlistSettingStatus { Ok, Unauthorized, NotFound, Conflict, Failed }
public sealed record EventWaitlistSettingInput(bool Enabled, DateTimeOffset? Deadline);
public sealed record EventWaitlistSettingResult(EventWaitlistSettingStatus Status, bool Enabled = false, DateTimeOffset? Deadline = null, bool Custom = false, bool Changed = false, string? Code = null);

/// <summary>
/// 観覧のキャンセル待ちの設定（イベントごと）。<c>SessionEvents.WaitlistEnabled</c>（既定 false）と <c>WaitlistDeadline</c>（null＝開催日の7日前の終日・日本時間）。
/// 権限は概要の保存と同じ（通常セッションを毎回DBで再確認し、全体管理者または担当管理者。非担当・不明は区別しない NotFound）。
/// 値の指定で、同じ値の再送は何も書かない（冪等）。版（RowVersion）は変えない（概要の編集中の版照合と競合させない）。
/// キャンセル待ちが残っている間は受け入れを止められない（409 waitlistExists）。変更時は BEGIN IMMEDIATE の1トランザクションで更新・監査・（期限の延長で空きがあれば）繰り上げを書く。
/// </summary>
public sealed class EventWaitlistSettingService(ApplicationDbContext db, TimeProvider clock)
{
    public const string AuditAction = "EventWaitlistSettingChanged";
    sealed class Abort(EventWaitlistSettingResult result) : Exception { public EventWaitlistSettingResult Result { get; } = result; }

    async Task<(EventWaitlistSettingStatus Status, SessionEvent? Event)> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp).Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (EventWaitlistSettingStatus.Unauthorized, null);
        var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId).Include(x => x.Admins).SingleOrDefaultAsync(ct);
        if (e is null || !user.IsAdmin && !e.Admins.Any(a => a.UserId == s.UserId)) return (EventWaitlistSettingStatus.NotFound, null);
        return (EventWaitlistSettingStatus.Ok, e);
    }

    public async Task<EventWaitlistSettingStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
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
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventWaitlistSettingStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventWaitlistSettingResult> SaveAsync(AccountPasskeySession s, string eventId, EventWaitlistSettingInput input, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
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
                await transaction.RollbackAsync(ct);
                return new(EventWaitlistSettingStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    static EventWaitlistSettingResult Result(string scheduledDate, bool enabled, string? deadline, bool changed) =>
        new(EventWaitlistSettingStatus.Ok, enabled, EventWaitlistService.Deadline(scheduledDate, deadline), deadline is not null, changed);

    static string Label(bool enabled, string? deadline) => enabled ? (deadline is null ? "受け入れる（期限は既定）" : "受け入れる（期限を指定）") : "受け入れない";

    async Task<EventWaitlistSettingResult> SaveCoreAsync(AccountPasskeySession s, string eventId, EventWaitlistSettingInput input, CancellationToken ct)
    {
        var (status, e) = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != EventWaitlistSettingStatus.Ok) throw new Abort(new(status));
        var now = clock.GetUtcNow();
        var next = input.Deadline is { } d ? ProfileQrService.Format(d) : null;
        if (e!.WaitlistEnabled == input.Enabled && (EventListReader.Instant(e.WaitlistDeadline ?? "") == input.Deadline && (e.WaitlistDeadline is null) == (input.Deadline is null)))
            return Result(e.ScheduledDate, e.WaitlistEnabled, e.WaitlistDeadline, false);
        if (!input.Enabled && e.WaitlistEnabled && await db.EventSpectatorWaits.AsNoTracking().AnyAsync(x => x.EventId == eventId, ct))
            throw new Abort(new(EventWaitlistSettingStatus.Conflict, Code: "waitlistExists"));
        var rows = await db.SessionEvents.Where(x => x.Id == eventId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.WaitlistEnabled, input.Enabled).SetProperty(x => x.WaitlistDeadline, next), ct);
        if (rows != 1) throw new Abort(new(EventWaitlistSettingStatus.Failed));
        var stateBefore = AuditState.Build(("観覧のキャンセル待ち", Label(e.WaitlistEnabled, e.WaitlistDeadline)), ("受付の期限", e.WaitlistDeadline));
        var stateAfter = AuditState.Build(("観覧のキャンセル待ち", Label(input.Enabled, next)), ("受付の期限", next));
        db.Audits.Add(new Audit { ActorId = s.UserId, Action = AuditAction, EntityId = eventId, At = now.ToUnixTimeSeconds(),
            Detail = "観覧のキャンセル待ち：" + Label(e.WaitlistEnabled, e.WaitlistDeadline) + " → " + Label(input.Enabled, next), BeforeState = stateBefore, AfterState = stateAfter });
        if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventWaitlistSettingStatus.Failed));
        db.ChangeTracker.Clear();
        await EventWaitlistService.PromoteAsync(db, eventId, now, ct); // 期限の延長で再び繰り上げられるようになる場合
        db.ChangeTracker.Clear();
        return Result(e.ScheduledDate, input.Enabled, next, true);
    }
}

/// <summary>
/// <c>POST /api/ui/events/{id}/waitlist-setting</c>：本文は <c>{"enabled": bool, "deadline": ISO日時|null}</c> だけ。応答は <c>{enabled, deadline, custom, changed}</c>（deadline は実効の期限）。
/// 順序は本人の取り消し設定API（<see cref="EventSelfReleaseSettingEndpoints"/>）と同じ。
/// </summary>
public static class EventWaitlistSettingEndpoints
{
    public const int BodyLimit = 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、設定を変更する権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string Exists = "キャンセル待ちの人がいる間は、受け入れを止められません。先に参加状況を更新してください。";

    public static void MapSemEventWaitlistSetting(this WebApplication app) =>
        app.MapPost("/api/ui/events/{id}/waitlist-setting", async (HttpContext c, string id, EventWaitlistSettingService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, id, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task WriteInvalid(HttpContext c)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code = "body" }, c.RequestAborted);
    }

    static bool TryParse(JsonElement root, out EventWaitlistSettingInput input)
    {
        input = new(false, null);
        if (root.ValueKind != JsonValueKind.Object) return false;
        var p = root.EnumerateObject().ToArray();
        if (p.Length != 2 || p.Select(x => x.Name).Distinct().Count() != 2) return false;
        var en = p.SingleOrDefault(x => x.Name == "enabled"); var dl = p.SingleOrDefault(x => x.Name == "deadline");
        if (en.Name is null || dl.Name is null || en.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        DateTimeOffset? deadline = null;
        if (dl.Value.ValueKind == JsonValueKind.String)
        {
            var text = dl.Value.GetString()!;
            if (text.Length > 40 || EventListReader.Instant(text) is not { } t) return false;
            deadline = t;
        }
        else if (dl.Value.ValueKind != JsonValueKind.Null) return false;
        input = new(en.Value.GetBoolean(), deadline);
        return true;
    }

    static async Task<bool> Reject(HttpContext c, EventWaitlistSettingStatus status)
    {
        switch (status)
        {
            case EventWaitlistSettingStatus.Ok: return false;
            case EventWaitlistSettingStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventWaitlistSettingStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            case EventWaitlistSettingStatus.Conflict: c.Response.StatusCode = StatusCodes.Status409Conflict; await c.Response.WriteAsJsonAsync(new { error = Exists, code = "waitlistExists" }, c.RequestAborted); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static async Task Save(HttpContext c, string id, EventWaitlistSettingService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException) { await WriteInvalid(c); return; }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-waitlist-setting:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.SelfReleaseSettingUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
            if (!TryParse(document.RootElement, out var input)) { await WriteInvalid(c); return; }
            var r = await service.SaveAsync(session, id, input, c.RequestAborted);
            if (await Reject(c, r.Status)) return;
            await c.Response.WriteAsJsonAsync(new { enabled = r.Enabled, deadline = r.Deadline?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), custom = r.Custom, changed = r.Changed }, c.RequestAborted);
        }
    }
}
