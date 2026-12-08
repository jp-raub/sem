using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 保管一覧の読取API（<c>GET /api/ui/admin/backups</c>。画面は未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。GETだけで、削除・復元・更新の経路は無い。
/// 応答＝{state（disabled／unavailable／ready）, items[{kind（auto／manual）, at（UNIX秒）, verified, bytes}], truncated, lastAuto（null または {result, at, bytes, seconds}）, consecutiveFailures}。
/// 全体管理者にだけ <c>nextAuto</c>＝{at, timeOfDayMinutesJst, todayDone} を足す（時刻設定は全体管理者だけの権限のため。担当管理者の応答にはキーごと含めない）。
/// 権限は手動実行と同じ（全体管理者、またはいずれかのイベントの担当管理者。一般は403・未認証は401・限定セッションは403）。毎回DBで確認する。
/// ファイル名・パス・例外本文・利用者・内部の詳細は返さない。
/// </summary>
public static class BackupListEndpoints
{
    public const string Route = "/api/ui/admin/backups";
    const string Unauthenticated = "ログインしてください。";
    const string NotAdmin = "バックアップの一覧を見られるのは管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "バックアップの一覧を読み込めませんでした。時間をおいて再度お試しください。";

    public static void MapSemBackupList(this WebApplication app) =>
        app.MapGet(Route, async (HttpContext c, BackupManualStore store, BackupListService list) =>
        {
            try { await Read(c, store, list); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.BackupStatePolicy);

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task Read(HttpContext c, BackupManualStore store, BackupListService list)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("backup-list-read:" + session.UserId,
                c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.BackupManualUserPermitLimit, o.Window))
        { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var (status, isAdmin) = await store.AuthorizeWithRoleAsync(session, c.RequestAborted);
        switch (status)
        {
            case EventAdminStatus.Ok: break;
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return;
            case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); return;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return;
        }
        BackupListView view;
        try { view = await list.ReadAsync(isAdmin, c.RequestAborted); }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or IOException) { await Error(c, StatusCodes.Status500InternalServerError, Failed); return; }
        var items = view.Items.Select(i => new { kind = i.Kind, at = i.At, verified = i.Verified, bytes = i.Bytes }).ToArray();
        var last = view.LastAuto is null ? null : new { result = view.LastAuto.Result, at = view.LastAuto.At, bytes = view.LastAuto.Bytes, seconds = view.LastAuto.Seconds };
        if (view.NextAuto is { } n)
            await c.Response.WriteAsJsonAsync(new { state = view.State, items, truncated = view.Truncated, lastAuto = last, consecutiveFailures = view.ConsecutiveFailures, nextAuto = new { at = n.At, timeOfDayMinutesJst = n.TimeOfDayMinutesJst, todayDone = n.TodayDone } }, c.RequestAborted);
        else
            await c.Response.WriteAsJsonAsync(new { state = view.State, items, truncated = view.Truncated, lastAuto = last, consecutiveFailures = view.ConsecutiveFailures }, c.RequestAborted);
    }
}
