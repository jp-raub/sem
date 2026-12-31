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

public enum EventSelfReleaseSettingStatus { Ok, Unauthorized, NotFound, Failed }
public sealed record EventSelfReleaseSettingResult(EventSelfReleaseSettingStatus Status, bool Allowed = false, bool Changed = false);

/// <summary>
/// 本人による登録の取り消し（<c>POST /api/ui/events/{id}/my-releases</c>）を、このイベントで許可するかの設定（オーナー決定：イベントごとに管理者がOK/NGを設定し、OKのイベントだけ本人が取り消せる）。
/// 値は <c>SessionEvents.SelfReleaseAllowed</c>（既定 false＝許可しない。採用mockの「登録後のキャンセルは運営へご相談ください」と同じ扱い）。
/// 権限は概要の保存と同じ（通常セッションを毎回DBで再確認し、全体管理者または担当管理者。非担当・不明は区別しない NotFound）。
/// 契約は「値の指定」（<c>{allowed}</c>）で、同じ値の再送は何も書かずに同じ結果を返す（冪等。操作番号は不要）。版（<c>RowVersion</c>）は変えない：
/// 概要の編集中の版照合と競合させないため（この列は概要の保存では書かず、概要の保存もこの列を書かない）。
/// 値が変わるときだけ、BEGIN IMMEDIATE の1トランザクションで条件付きUPDATE（1行確認）と監査（<see cref="AuditAction"/>。Detailは変更前→後）を書く。途中失敗は全体を巻き戻す。
/// </summary>
public sealed class EventSelfReleaseSettingService(ApplicationDbContext db, TimeProvider clock)
{
    public const string AuditAction = "EventSelfReleaseSettingChanged";

    sealed class Abort(EventSelfReleaseSettingResult result) : Exception { public EventSelfReleaseSettingResult Result { get; } = result; }

    public static string Label(bool allowed) => allowed ? "許可する" : "許可しない";

    async Task<(EventSelfReleaseSettingStatus Status, bool Current)> AuthorizeCoreAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (EventSelfReleaseSettingStatus.Unauthorized, false);
        var e = await db.SessionEvents.AsNoTracking().Where(x => x.Id == eventId)
            .Select(x => new { x.SelfReleaseAllowed, Managed = x.Admins.Any(a => a.UserId == s.UserId) }).SingleOrDefaultAsync(ct);
        if (e is null || !user.IsAdmin && !e.Managed) return (EventSelfReleaseSettingStatus.NotFound, false);
        return (EventSelfReleaseSettingStatus.Ok, e.SelfReleaseAllowed);
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／404を400より先に返すため）。書込みでは再度トランザクション内で確認する。</summary>
    public async Task<EventSelfReleaseSettingStatus> AuthorizeAsync(AccountPasskeySession s, string eventId, CancellationToken ct)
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
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return EventSelfReleaseSettingStatus.Failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    public async Task<EventSelfReleaseSettingResult> SaveAsync(AccountPasskeySession s, string eventId, bool allowed, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。現在値の確認と更新の間に他の保存が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var result = await SaveCoreAsync(s, eventId, allowed, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                await transaction.RollbackAsync(ct);
                return new(EventSelfReleaseSettingStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    async Task<EventSelfReleaseSettingResult> SaveCoreAsync(AccountPasskeySession s, string eventId, bool allowed, CancellationToken ct)
    {
        var (status, current) = await AuthorizeCoreAsync(s, eventId, ct);
        if (status != EventSelfReleaseSettingStatus.Ok) throw new Abort(new(status));
        // 既に同じ値なら何も書かない（監査も無し）。結果不明の再送・他の管理者が先に同じ値へ変えた場合も同じ結果。
        if (current == allowed) return new(EventSelfReleaseSettingStatus.Ok, allowed, Changed: false);
        var rows = await db.SessionEvents.Where(x => x.Id == eventId && x.SelfReleaseAllowed == current)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.SelfReleaseAllowed, allowed), ct);
        if (rows != 1) throw new Abort(new(EventSelfReleaseSettingStatus.Failed));
        var stateBefore = AuditState.Build(("本人による登録の取り消し", Label(current)));
        var stateAfter = AuditState.Build(("本人による登録の取り消し", Label(allowed)));
        db.Audits.Add(new Audit
        {
            ActorId = s.UserId, Action = AuditAction, EntityId = eventId, At = clock.GetUtcNow().ToUnixTimeSeconds(),
            Detail = "本人による登録の取り消し：" + Label(current) + " → " + Label(allowed), BeforeState = stateBefore, AfterState = stateAfter
        });
        if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(EventSelfReleaseSettingStatus.Failed));
        return new(EventSelfReleaseSettingStatus.Ok, allowed, Changed: true);
    }
}

/// <summary>
/// 本人による登録の取り消しの許可設定API。実認証モード（<c>MapSemEventOverview</c> 経由）だけに登録され、demoには存在しない。
/// <c>POST /api/ui/events/{id}/self-release-setting</c>：本文は <c>{"allowed": true|false}</c> だけ（過不足・型違い・重複は400 body）。応答は <c>{allowed, changed}</c> だけ。
/// 順序：クエリ → 境界（1KiB・Origin・CSRF・JSON）→ セッション（401・限定Cookieは403）→ ユーザー別の流量（429）→ 権限（非担当・不明は同じ404。入力検査より先）→ 入力検査（400）→ 保存。
/// IP別の流量は他の管理APIと同じ <c>sem-event-admin</c>。<c>Cache-Control: no-store</c>。
/// </summary>
public static class EventSelfReleaseSettingEndpoints
{
    public const int BodyLimit = 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、設定を変更する権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";

    public static void MapSemEventSelfReleaseSetting(this WebApplication app) =>
        app.MapPost("/api/ui/events/{id}/self-release-setting", async (HttpContext c, string id, EventSelfReleaseSettingService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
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

    // {allowed: bool} だけ。他の項目・重複・型違い（文字列"true"・数値など）は拒否する。
    static bool TryParse(JsonElement root, out bool allowed)
    {
        allowed = false;
        if (root.ValueKind != JsonValueKind.Object) return false;
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != 1 || properties[0].Name != "allowed" || properties[0].Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        allowed = properties[0].Value.GetBoolean();
        return true;
    }

    static async Task<bool> Reject(HttpContext c, EventSelfReleaseSettingStatus status)
    {
        switch (status)
        {
            case EventSelfReleaseSettingStatus.Ok: return false;
            case EventSelfReleaseSettingStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventSelfReleaseSettingStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static async Task Save(HttpContext c, string id, EventSelfReleaseSettingService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-self-release-setting:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.SelfReleaseSettingUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
            if (!TryParse(document.RootElement, out var allowed)) { await WriteInvalid(c); return; }
            var r = await service.SaveAsync(session, id, allowed, c.RequestAborted);
            if (await Reject(c, r.Status)) return;
            await c.Response.WriteAsJsonAsync(new { allowed = r.Allowed, changed = r.Changed }, c.RequestAborted);
        }
    }
}
