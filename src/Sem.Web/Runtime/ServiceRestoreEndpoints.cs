using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>予約の後にアプリを止める口（コンテナの再起動方針で再び起動し、起動時に復旧が適用される）。検査は差し替える。</summary>
public interface IServiceRestoreShutdown
{
    /// <summary>少し待ってから、<paramref name="stillReserved"/> が真なら停止する（待つ間に取り消されたら止めない）。</summary>
    void Schedule(Func<bool> stillReserved);
}

public sealed class HostServiceRestoreShutdown(IHostApplicationLifetime lifetime) : IServiceRestoreShutdown
{
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(3);
    public void Schedule(Func<bool> stillReserved) =>
        _ = Task.Run(async () =>
        {
            await Task.Delay(Delay);
            try { if (stillReserved()) lifetime.StopApplication(); } catch (Exception) { /* 判定できなければ止めない（予約は期限で失効する） */ }
        });
}

/// <summary>
/// サービス全体の復旧のAPI（全体管理者だけ。実認証モード〔<c>MapSemEventCreation</c> 経由〕だけに登録され、demoには存在しない。設計 docs/runtime/SERVICE-RESTORE-DESIGN.ja.md）。
/// <c>GET /api/ui/admin/service-restore</c>＝{state（disabled／unavailable／ready）, candidates[{name, kind, at, migrations}], reservation（null または {name, requestedAt, expiresAt}）, last（null または {result, source, at, stage, erasedAccounts}）, preRestoreCount, preRestoreLimit}。
/// <c>POST .../reauth-options</c>（{name}）＝パスキーの再認証のoptions。<c>POST .../requests</c>（{name, confirmName, credential}）＝復旧の予約（復元元の検証→名前の入力一致→再認証→予約→アプリを止める）。
/// <c>POST .../cancel</c>（{}）＝予約の取り消し。実際の復元は次の起動時（予約は15分で失効）。応答にパス・例外本文・メール・内部の秘密値を出さない。
/// </summary>
public static class ServiceRestoreEndpoints
{
    public const string Route = "/api/ui/admin/service-restore";
    public const int BodyLimit = 64 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotAdmin = "サービス全体の復旧ができるのは全体管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "処理できませんでした。何も変更していません。時間をおいて再度お試しください。";
    const string Disabled = "バックアップ先が設定されていません。";
    const string Reserved = "すでに復旧の予約があります。取り消すか、再起動を待ってください。";
    const string Reauthentication = "パスキーの再認証を確認できませんでした。もう一度お試しください。";
    const string NotFound = "取り消せる予約がありません。";

    public static void MapSemServiceRestore(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, ServiceRestoreService service) =>
        {
            try { await Guard(c, "service-restore-read:", async (s, _) =>
            {
                var r = await service.ReadAsync(s, c.RequestAborted);
                if (r.Status != ServiceRestoreStatus.Ok) { await Fail(c, r.Status, r.Code); return; }
                var v = r.Value!;
                await c.Response.WriteAsJsonAsync(new
                {
                    state = v.State,
                    candidates = v.Candidates.Select(i => new { name = i.Name, kind = i.Kind, at = i.At, migrations = i.Migrations }).ToArray(),
                    reservation = v.Reservation is null ? null : new { name = v.Reservation.Name, requestedAt = v.Reservation.RequestedAt, expiresAt = v.Reservation.ExpiresAt },
                    last = v.Last is null ? null : new { result = v.Last.Result, source = v.Last.Source, at = v.Last.At, stage = v.Last.Stage, erasedAccounts = v.Last.Erased },
                    preRestoreCount = v.PreRestoreCount, preRestoreLimit = v.PreRestoreLimit
                }, c.RequestAborted);
            }, withBody: false, antiforgery: null, settings: null, limit: o => o.BackupManualUserPermitLimit); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.BackupStatePolicy);
        app.MapPost(Route + "/reauth-options", async (HttpContext c, ServiceRestoreService service, EventRollbackReauthLock gate, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Guard(c, "service-restore-reauth:", async (s, root) =>
            {
                var auth = await service.AuthorizeAsync(s, c.RequestAborted); // 入力の検査（400）より先に権限を確認する
                if (auth != ServiceRestoreStatus.Ok) { await Fail(c, auth, null); return; }
                if (!Fields(root, ["name"], out var f)) { await Invalid(c); return; }
                var now = c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
                var r = await service.ReauthOptionsAsync(s, f[0], () => gate.IsLocked(s.UserId, now), c.RequestAborted);
                if (r.Status != ServiceRestoreStatus.Ok) { await Fail(c, r.Status, r.Code); return; }
                using var parsed = JsonDocument.Parse(r.OptionsJson!);
                await c.Response.WriteAsJsonAsync(new { options = parsed.RootElement.Clone(), expiresAt = r.ExpiresAt }, c.RequestAborted);
            }, withBody: true, antiforgery, settings, limit: o => o.EventRollbackReauthUserPermitLimit); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost(Route + "/requests", async (HttpContext c, ServiceRestoreService service, EventRollbackReauthLock gate, IServiceRestoreShutdown shutdown, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Guard(c, "service-restore-request:", async (s, root) =>
            {
                var auth = await service.AuthorizeAsync(s, c.RequestAborted);
                if (auth != ServiceRestoreStatus.Ok) { await Fail(c, auth, null); return; }
                if (!Fields(root, ["name", "confirmName", "credential"], out var f, 50_000)) { await Invalid(c); return; }
                var clock = c.RequestServices.GetRequiredService<TimeProvider>();
                var r = await service.RequestAsync(s, f[0], f[1], f[2], () => gate.IsLocked(s.UserId, clock.GetUtcNow()), () => gate.RecordFailure(s.UserId, clock.GetUtcNow()), c.RequestAborted);
                if (r.Status != ServiceRestoreStatus.Ok) { await Fail(c, r.Status, r.Code); return; }
                var factory = c.RequestServices.GetRequiredService<IServiceScopeFactory>();
                shutdown.Schedule(() => { using var scope = factory.CreateScope(); return scope.ServiceProvider.GetRequiredService<ServiceRestoreService>().ReservationActive(); });
                await c.Response.WriteAsJsonAsync(new { state = "scheduled", reservation = new { name = r.Value!.Name, requestedAt = r.Value.RequestedAt, expiresAt = r.Value.ExpiresAt }, stopsInSeconds = (int)HostServiceRestoreShutdown.Delay.TotalSeconds }, c.RequestAborted);
            }, withBody: true, antiforgery, settings, limit: o => o.EventRollbackReauthUserPermitLimit); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost(Route + "/cancel", async (HttpContext c, ServiceRestoreService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Guard(c, "service-restore-cancel:", async (s, root) =>
            {
                var auth = await service.AuthorizeAsync(s, c.RequestAborted);
                if (auth != ServiceRestoreStatus.Ok) { await Fail(c, auth, null); return; }
                if (!Fields(root, [], out _)) { await Invalid(c); return; }
                var r = await service.CancelAsync(s, c.RequestAborted);
                if (r != ServiceRestoreStatus.Ok) { await Fail(c, r, null); return; }
                await c.Response.WriteAsJsonAsync(new { state = "cancelled" }, c.RequestAborted);
            }, withBody: true, antiforgery, settings, limit: o => o.EventRollbackReauthUserPermitLimit); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Invalid(HttpContext c) => JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput);

    // 順序：クエリ → 境界（本文・CSRF）→ セッション → 流量。権限・入力の検査は呼び出し先とサービスが行う。
    static async Task Guard(HttpContext c, string limiterPrefix, Func<AccountPasskeySession, JsonElement, Task> run, bool withBody, IAntiforgery? antiforgery, AuthenticationSettings? settings, Func<EventAdminOptions, int> limit)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document = null;
        if (withBody)
        {
            try { document = await JsonPostBoundary.ReadAsync(c, settings!, antiforgery!, BodyLimit, static (_, _) => { }); }
            catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException) { await Invalid(c); return; }
            if (document is null) return;
        }
        else if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await JsonPostBoundary.WriteError(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter(limiterPrefix + session.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), limit(o), o.Window))
            { await JsonPostBoundary.WriteError(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            await run(session, document?.RootElement ?? default);
        }
    }

    /// <summary>余分・重複・欠落・型違いの項目を拒否し、文字列の項目だけを取り出す（制御文字は拒否）。</summary>
    static bool Fields(JsonElement root, string[] names, out string[] values, int max = 200)
    {
        values = [];
        if (root.ValueKind != JsonValueKind.Object) return false;
        var props = root.EnumerateObject().ToArray();
        if (props.Length != names.Length || props.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != names.Length) return false;
        var list = new List<string>();
        foreach (var n in names)
        {
            var p = props.Where(x => x.Name == n).ToArray();
            if (p.Length != 1 || p[0].Value.ValueKind != JsonValueKind.String || p[0].Value.GetString() is not { Length: > 0 } text || text.Length > max || text.Any(char.IsControl)) return false;
            list.Add(text);
        }
        values = [.. list];
        return true;
    }

    static Task Fail(HttpContext c, ServiceRestoreStatus status, string? code) => status switch
    {
        ServiceRestoreStatus.Unauthorized => JsonPostBoundary.WriteError(c, StatusCodes.Status401Unauthorized, Unauthenticated),
        ServiceRestoreStatus.Forbidden => JsonPostBoundary.WriteError(c, StatusCodes.Status403Forbidden, NotAdmin),
        ServiceRestoreStatus.Invalid => Coded(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput, code ?? "invalid"),
        ServiceRestoreStatus.NotRestorable => Coded(c, StatusCodes.Status409Conflict, "このコピーは今のイメージでは復旧できません。何も変更していません。", code ?? "not-restorable"),
        ServiceRestoreStatus.ReauthFailed => Coded(c, StatusCodes.Status400BadRequest, Reauthentication, "reauthentication"),
        ServiceRestoreStatus.Reserved => Coded(c, StatusCodes.Status409Conflict, Reserved, "reserved"),
        ServiceRestoreStatus.Disabled => Coded(c, StatusCodes.Status503ServiceUnavailable, Disabled, "disabled"),
        ServiceRestoreStatus.Locked => Coded(c, StatusCodes.Status429TooManyRequests, Throttled, "reauth-locked"),
        ServiceRestoreStatus.Throttled => JsonPostBoundary.WriteError(c, StatusCodes.Status429TooManyRequests, Throttled),
        ServiceRestoreStatus.NotFound => JsonPostBoundary.WriteError(c, StatusCodes.Status404NotFound, NotFound),
        _ => JsonPostBoundary.WriteError(c, StatusCodes.Status500InternalServerError, Failed),
    };

    static async Task Coded(HttpContext c, int status, string message, string code)
    {
        c.Response.StatusCode = status;
        await c.Response.WriteAsJsonAsync(new { error = message, code }, c.RequestAborted);
    }
}
