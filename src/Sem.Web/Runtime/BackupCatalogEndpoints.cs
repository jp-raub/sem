using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// バックアップ管理の「バックアップ一覧」（<c>GET /api/ui/admin/backup-catalog</c>）と削除（<c>POST /api/ui/admin/backup-catalog/delete</c>）。全体管理者だけ。実認証モードだけに登録される。
/// 一覧＝{state（disabled／unavailable／ready）, items[{id, reason（auto／manual／pre-restore／pre-migrate／settings）, at, valid, bytes}], truncated}（新しい順・最大200件）。名前・パス・中身は返さない。
/// 削除の本文は <c>{id, confirm:"削除"}</c> だけ（元に戻せない操作のため確認の語の入力が必要）。復旧の予約が有効なとき・保存先の使用中は409（消さない）。実行は監査（種類・取得時刻・実行者）に残す。
/// </summary>
public static class BackupCatalogEndpoints
{
    public const string Route = "/api/ui/admin/backup-catalog", ConfirmWord = "削除";
    const string Throttled = "時間をおいてお試しください。", NotAdmin = "バックアップの一覧を扱えるのは全体管理者だけです。", Failed = "バックアップの一覧を読み込めませんでした。時間をおいて再度お試しください。";
    static readonly Dictionary<string, string> Labels = new() { ["auto"] = "日次の自動", ["manual"] = "手動", ["pre-restore"] = "復旧前の退避", ["pre-migrate"] = "migration適用前", ["settings"] = "サービス設定の自動保管" };

    public static void MapSemBackupCatalog(this WebApplication app)
    {
        app.MapGet(Route, async (HttpContext c, BackupManualStore store) =>
        {
            try { await Read(c, store); } catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.BackupStatePolicy);
        app.MapPost(Route + "/delete", async (HttpContext c, BackupManualStore store, BackupCatalogService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Delete(c, store, service, antiforgery, settings); } catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task<AccountPasskeySession?> AdminAsync(HttpContext c, BackupManualStore store, string kind)
    {
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return null;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("backup-catalog-" + kind + ":" + session.UserId,
                c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.BackupManualUserPermitLimit, o.Window))
        { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return null; }
        var (status, isAdmin) = await store.AuthorizeWithRoleAsync(session, c.RequestAborted);
        switch (status)
        {
            case EventAdminStatus.Ok when isAdmin: return session;
            case EventAdminStatus.Ok:
            case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); return null;
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, "ログインしてください。"); return null;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return null;
        }
    }

    static async Task Read(HttpContext c, BackupManualStore store)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        if (await AdminAsync(c, store, "read") is null) return;
        if (c.RequestServices.GetService<BackupSettings>() is not { } backup)
        { await c.Response.WriteAsJsonAsync(new { state = "disabled", items = Array.Empty<object>(), truncated = false }, c.RequestAborted); return; }
        var view = OperatingSystem.IsLinux() ? await Task.Run(() => BackupCatalog.List(backup.Directory), c.RequestAborted) : null;
        if (view is null) { await c.Response.WriteAsJsonAsync(new { state = "unavailable", items = Array.Empty<object>(), truncated = false }, c.RequestAborted); return; }
        await c.Response.WriteAsJsonAsync(new { state = "ready", items = view.Items.Select(i => new { id = i.Id, reason = i.Reason, at = i.At, valid = i.Valid, bytes = i.Bytes }).ToArray(), truncated = view.Truncated }, c.RequestAborted);
    }

    static async Task Delete(HttpContext c, BackupManualStore store, BackupCatalogService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, AuthenticationSettings settings)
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
            var session = await AdminAsync(c, store, "delete");
            if (session is null) return;
            var root = document.RootElement; string? id = null;
            var ok = root.ValueKind == System.Text.Json.JsonValueKind.Object && root.EnumerateObject().Count() == 2
                && root.TryGetProperty("id", out var i) && i.ValueKind == System.Text.Json.JsonValueKind.String && (id = i.GetString()) is { Length: 32 }
                && root.TryGetProperty("confirm", out var cf) && cf.ValueKind == System.Text.Json.JsonValueKind.String && cf.GetString() == ConfirmWord;
            if (!ok) { await Error(c, StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput); return; }
            var r = await service.DeleteAsync(session, id!, Labels, c.RequestAborted);
            switch (r)
            {
                case "ok": await c.Response.WriteAsJsonAsync(new { deleted = true }, c.RequestAborted); return;
                case "not-found": await Error(c, StatusCodes.Status404NotFound, "このバックアップは見つかりません。一覧を読み込み直してください。"); return;
                case "reserved": await Error(c, StatusCodes.Status409Conflict, "サービス全体の復旧が予約されているため、消せません。予約を取り消してからやり直してください。"); return;
                case "busy": await Error(c, StatusCodes.Status409Conflict, "ほかのバックアップまたは復旧が進んでいます。少し待ってやり直してください。"); return;
                case "disabled": await Error(c, StatusCodes.Status409Conflict, "バックアップ先が設定されていないため、消せません。"); return;
                default: await Error(c, StatusCodes.Status500InternalServerError, "バックアップを消せませんでした。一覧を読み込み直して確認してください。"); return;
            }
        }
    }
}

/// <summary>削除の手順：復旧の予約が有効なら消さない → 消す（保存先のロックの下）→ 監査（種類・取得時刻（JST）・実行者。名前・パスは書かない）。</summary>
public sealed class BackupCatalogService(IServiceProvider services, TimeProvider clock, ApplicationDbContext db)
{
    public const string AuditAction = "BackupDeleted";

    public async Task<string> DeleteAsync(AccountPasskeySession session, string id, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
    {
        if (services.GetService<BackupSettings>() is not { } backup || services.GetService<ProductSettings>() is not { } product || !OperatingSystem.IsLinux()) return "disabled";
        var now = clock.GetUtcNow();
        if (RestoreReservation.Read(product, backup, now, out _) == ReservationState.Valid) return "reserved";
        var result = await Task.Run(() => BackupCatalog.Delete(backup.Directory, id), ct);
        if (result.Stage != "ok") return result.Stage;
        try
        {
            var at = DateTimeOffset.FromUnixTimeSeconds(result.At).ToOffset(TimeSpan.FromHours(9)).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            db.Audits.Add(new Audit { Id = "bkd:" + Guid.NewGuid().ToString("N"), ActorId = session.UserId, Action = AuditAction, EntityId = "backup", At = now.ToUnixTimeSeconds(), Detail = (labels.GetValueOrDefault(result.Reason ?? "", "バックアップ")) + "（取得 " + at + " JST）を削除" });
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception e) when (e is Microsoft.EntityFrameworkCore.DbUpdateException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) { } // 消した結果は変えない（記録の失敗の詳細は出さない）
        finally { db.ChangeTracker.Clear(); }
        return "ok";
    }
}
