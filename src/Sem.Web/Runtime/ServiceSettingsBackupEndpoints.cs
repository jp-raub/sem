using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Hosting;
namespace Sem.Web.Runtime;

/// <summary>
/// サービス設定の自動バックアップの一覧（<c>GET /api/ui/admin/service-settings-backups</c>。全体管理者だけ。実認証モード〔<c>MapSemEventCreation</c> 経由〕だけに登録され、demoには存在しない）。読み取り専用で、削除・復元・更新の経路は無い。
/// 応答＝{state（disabled／unavailable／ready）, retentionDays（7）, items[{at（UNIX秒・UTC）, verified, bytes}]（新しい順・最大200件）, truncated}。
/// 名前・パス・中身（設定の値）・例外本文は返さない。権限は毎回DBで確認する（担当管理者・一般は403、未認証は401）。
/// </summary>
public static class ServiceSettingsBackupEndpoints
{
    public const string Route = "/api/ui/admin/service-settings-backups";
    const string Unauthenticated = "ログインしてください。";
    const string NotAdmin = "サービス設定のバックアップを見られるのは全体管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "サービス設定のバックアップの一覧を読み込めませんでした。時間をおいて再度お試しください。";

    public static void MapSemServiceSettingsBackups(this WebApplication app) =>
        app.MapGet(Route, async (HttpContext c, BackupManualStore store) =>
        {
            try { await Read(c, store); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.BackupStatePolicy);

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
        await c.Response.WriteAsJsonAsync(new { state = "ready", retentionDays = days, items = v.Items.Select(i => new { at = i.At, verified = i.Verified, bytes = i.Bytes }).ToArray(), truncated = v.Truncated }, c.RequestAborted);
    }
}
