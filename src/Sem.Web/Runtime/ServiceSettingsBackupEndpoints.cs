using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Hosting;
namespace Sem.Web.Runtime;

/// <summary>
/// サービス設定の自動バックアップの一覧（<c>GET /api/ui/admin/service-settings-backups</c>。全体管理者だけ。実認証モード〔<c>MapSemEventCreation</c> 経由〕だけに登録され、demoには存在しない）。一覧は読み取り専用。
/// 応答＝{state（disabled／unavailable／ready）, retentionDays（7）, items[{id（戻す対象の指定。名前の乱数部）, at（UNIX秒・UTC）, verified, bytes}]（新しい順・最大200件）, truncated}。
/// 名前・パス・中身（設定の値）・例外本文は返さない。権限は毎回DBで確認する（担当管理者・一般は403、未認証は401）。
/// </summary>
public static class ServiceSettingsBackupEndpoints
{
    public const string Route = "/api/ui/admin/service-settings-backups";
    const string Unauthenticated = "ログインしてください。";
    const string NotAdmin = "サービス設定のバックアップを見られるのは全体管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "サービス設定のバックアップの一覧を読み込めませんでした。時間をおいて再度お試しください。";

    public static void MapSemServiceSettingsBackups(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, BackupManualStore store) =>
        {
            try { await Read(c, store); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.BackupStatePolicy);
        // 保管の時点へ戻す：試算（何も変えない）と実行。全体管理者だけ。
        app.MapGet(Route + "/{id}/preview", async (HttpContext c, string id, ServiceSettingsRestoreService service) =>
        {
            try { await Preview(c, id, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.BackupStatePolicy);
        app.MapPost(Route + "/restore", async (HttpContext c, ServiceSettingsRestoreService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Restore(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task Read(HttpContext c, BackupManualStore store)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("service-settings-backup-read:" + session.UserId,
                c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.BackupManualUserPermitLimit, o.Window))
        { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var (status, isAdmin) = await store.AuthorizeWithRoleAsync(session, c.RequestAborted);
        switch (status)
        {
            case EventAdminStatus.Ok when isAdmin: break;
            case EventAdminStatus.Ok:
            case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); return;
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return;
        }
        var days = BackupRetention.ServiceSettingsDays;
        if (c.RequestServices.GetService<BackupSettings>() is not { } settings)
        { await c.Response.WriteAsJsonAsync(new { state = "disabled", retentionDays = days, items = Array.Empty<object>(), truncated = false }, c.RequestAborted); return; }
        var read = await Task.Run(() => ServiceSettingsBackupList.Read(settings.Directory), c.RequestAborted);
        if (read is not { } v)
        { await c.Response.WriteAsJsonAsync(new { state = "unavailable", retentionDays = days, items = Array.Empty<object>(), truncated = false }, c.RequestAborted); return; }
        await c.Response.WriteAsJsonAsync(new { state = "ready", retentionDays = days, items = v.Items.Select(i => new { id = i.Id, at = i.At, verified = i.Verified, bytes = i.Bytes }).ToArray(), truncated = v.Truncated }, c.RequestAborted);
    }

    const string Throttled2 = Throttled;
    const string RestoreFailed = "設定を戻せませんでした。何も変更していません。時間をおいて再度お試しください。";
    static readonly Dictionary<string, (int Status, string Message)> RestoreErrors = new()
    {
        ["not-found"] = (404, "この保管は見つかりません。一覧を読み込み直してください。"),
        ["unverified"] = (409, "この保管は作成途中のため、戻せません。"),
        ["checksum"] = (409, "この保管は内容を確認できないため、戻せません。"),
        ["schema"] = (409, "この保管は、いまの設定の形と合わないため戻せません（設定の項目が追加・削除・変更された可能性があります）。"),
        ["migrations"] = (409, "この保管のあとにサービスの版が変わったため、戻せません（設定の形が異なる可能性があります）。"),
        ["busy"] = (409, "ほかのバックアップまたは保存が進んでいます。少し待ってやり直してください。"),
        ["backup"] = (409, "戻す前の状態を保管できなかったため、戻しませんでした。何も変更していません。"),
        ["disabled"] = (409, "バックアップ先が設定されていないため、戻せません。"),
        ["failed"] = (500, RestoreFailed),
    };

    static async Task<(AccountPasskeySession? Session, bool Done)> AdminAsync(HttpContext c, BackupManualStore store, string kind)
    {
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return (null, true);
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("service-settings-backup-" + kind + ":" + session.UserId,
                c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.BackupManualUserPermitLimit, o.Window))
        { await Error(c, StatusCodes.Status429TooManyRequests, Throttled2); return (null, true); }
        var (status, isAdmin) = await store.AuthorizeWithRoleAsync(session, c.RequestAborted);
        switch (status)
        {
            case EventAdminStatus.Ok when isAdmin: return (session, false);
            case EventAdminStatus.Ok:
            case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, "サービス設定を戻せるのは全体管理者だけです。"); return (null, true);
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return (null, true);
            default: await Error(c, StatusCodes.Status500InternalServerError, RestoreFailed); return (null, true);
        }
    }

    static object Tables(ServiceSettingsRestoreResult r) =>
        r.Tables.Select(t => new { table = ServiceSettingsRestorer.Labels.First(l => l.Table == t.Table).Label, changed = t.Changed }).ToArray();

    static async Task Preview(HttpContext c, string id, ServiceSettingsRestoreService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        var (session, done) = await AdminAsync(c, c.RequestServices.GetRequiredService<BackupManualStore>(), "preview");
        if (done) return;
        var r = await service.RunAsync(session!, id, dryRun: true, c.RequestAborted);
        if (r.Stage != "ok") { var (status, message) = RestoreErrors.GetValueOrDefault(r.Stage, (500, RestoreFailed)); await Error(c, status, message); return; }
        await c.Response.WriteAsJsonAsync(new { tables = Tables(r), kept = r.Kept ?? [], total = r.Total, notRestored = ServiceSettingsRestorer.NotRestored }, c.RequestAborted);
    }

    static async Task Restore(HttpContext c, ServiceSettingsRestoreService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        System.Text.Json.JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, 1024, static (_, _) => { }); }
        catch (Exception e) when (e is System.Text.Json.JsonException or System.ComponentModel.DataAnnotations.ValidationException or Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException)
        { await Error(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput); return; }
        if (document is null) return;
        using (document)
        {
            var (session, done) = await AdminAsync(c, c.RequestServices.GetRequiredService<BackupManualStore>(), "restore");
            if (done) return;
            var root = document.RootElement; string? id = null; var ok = root.ValueKind == System.Text.Json.JsonValueKind.Object && root.EnumerateObject().Count() == 2;
            if (ok) ok = root.TryGetProperty("id", out var i) && i.ValueKind == System.Text.Json.JsonValueKind.String && (id = i.GetString()) is { Length: 32 }
                && root.TryGetProperty("confirm", out var cf) && cf.ValueKind == System.Text.Json.JsonValueKind.String && cf.GetString() == ServiceSettingsRestorer.ConfirmWord;
            if (!ok) { await Error(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput); return; }
            var r = await service.RunAsync(session!, id!, dryRun: false, c.RequestAborted);
            if (r.Stage != "ok") { var (status, message) = RestoreErrors.GetValueOrDefault(r.Stage, (500, RestoreFailed)); await Error(c, status, message); return; }
            await c.Response.WriteAsJsonAsync(new { restored = true, tables = Tables(r), kept = r.Kept ?? [], total = r.Total, notRestored = ServiceSettingsRestorer.NotRestored }, c.RequestAborted);
        }
    }
}
