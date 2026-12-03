using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>受付取消の流量制限の入れ物（ユーザー別）。</summary>
public sealed class ReceptionCancelGuard
{
    public AccountPasskeyUserLimiter Users { get; } = new();
}

/// <summary>
/// 管理者による受付取消API（WP19 PR④）：<c>POST /api/ui/events/{id}/receptions/cancel</c>。実認証モード（<c>MapSemCheckinQr</c> 経由）だけに登録され、demoには存在しない。UIは含めない。
/// 入力は <c>{operationId, receptionId, expectedVersion}</c> の3項目だけ（理由は受け取らず保存しない）。判定順は 401／403 → ユーザー別流量（429）→ 権限（非担当・不明は同じ404）→ 形式（400）→ 受付取消。
/// 業務上の競合は409の固定語 code（operationId／receptionChanged／versionChanged）。取消済みは200 <c>status:"already"</c>（何も書かない）。行も読取も削除しない。
/// </summary>
public static class ReceptionCancelEndpoints
{
    public const string Policy = "sem-reception-cancel";
    public const string Route = "/api/ui/events/{id}/receptions/cancel";
    public const int BodyLimit = 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、受付を取り消す権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "受付を取り消せませんでした。時間をおいて再度お試しください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。操作をやり直してください。";
    const string ReceptionChanged = "対象の受付が見つかりません。最新の状態を確認してください。";
    const string VersionChanged = "受付の状態が他の操作で更新されています。最新の状態を確認してください。";

    public static IServiceCollection AddSemReceptionCancel(this IServiceCollection services)
    {
        services.AddSingleton<ReceptionCancelGuard>();
        services.AddScoped<ReceptionCancelService>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var l = c.RequestServices.GetRequiredService<IOptions<CheckinQrOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|reception-cancel",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = l.CancelIpPermitLimit, Window = l.CancelWindow, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemReceptionCancel(this WebApplication app)
    {
        app.MapPost(Route, async (HttpContext c, string id) =>
        {
            try { await Cancel(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task Invalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    static string? Text(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.String) return null;
        try { return e.GetString(); } catch (InvalidOperationException) { return null; } // 孤立サロゲート
    }

    static async Task Cancel(HttpContext c, string id)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        var settings = c.RequestServices.GetRequiredService<AuthenticationSettings>();
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, c.RequestServices.GetRequiredService<IAntiforgery>(), BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException) { await Invalid(c, "body"); return; }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            var o = c.RequestServices.GetRequiredService<IOptions<CheckinQrOptions>>().Value;
            var clock = c.RequestServices.GetRequiredService<TimeProvider>();
            if (!c.RequestServices.GetRequiredService<ReceptionCancelGuard>().Users.TryEnter("reception-cancel:" + session.UserId, clock.GetUtcNow(), o.CancelUserPermitLimit, o.CancelWindow))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var service = c.RequestServices.GetRequiredService<ReceptionCancelService>();
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。書込みでは同じトランザクション内で再確認する。
            var authorized = await service.AuthorizeAsync(session, id, c.RequestAborted);
            if (authorized == ReceptionCancelStatus.Unauthorized) { await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
            if (authorized == ReceptionCancelStatus.NotFound) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            if (authorized != ReceptionCancelStatus.Ok) { await Error(c, StatusCodes.Status500InternalServerError, Failed); return; }

            // 期待する項目は3つだけ（余分・重複・欠落は拒否。理由などは受け取らない）。
            var root = document.RootElement;
            var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            try
            {
                if (root.ValueKind != JsonValueKind.Object) { await Invalid(c, "body"); return; }
                foreach (var p in root.EnumerateObject()) if (!map.TryAdd(p.Name, p.Value)) { await Invalid(c, "body"); return; }
            }
            catch (InvalidOperationException) { await Invalid(c, "body"); return; } // 孤立サロゲートの項目名
            string[] names = ["operationId", "receptionId", "expectedVersion"];
            if (map.Count != names.Length || names.Any(n => !map.ContainsKey(n))) { await Invalid(c, "body"); return; }

            if (Text(map["operationId"]) is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty) { await Invalid(c, "operationId"); return; }
            if (Text(map["receptionId"]) is not { Length: 36 } rcText || !Guid.TryParseExact(rcText, "D", out var rcGuid) || rcGuid == Guid.Empty) { await Invalid(c, "receptionId"); return; }
            var ev = map["expectedVersion"];
            if (ev.ValueKind != JsonValueKind.Number || !ev.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) { await Invalid(c, "expectedVersion"); return; }
            var operationId = opGuid.ToString("D"); var receptionId = rcGuid.ToString("D");

            var r = await service.CancelAsync(session, id, operationId, receptionId, expected, c.RequestAborted);
            switch (r.Status)
            {
                case ReceptionCancelStatus.Ok:
                    var x = r.Outcome!;
                    await c.Response.WriteAsJsonAsync(new { operationId, receptionId = x.ReceptionId, status = x.Cancelled ? "cancelled" : "already", version = x.Version }, c.RequestAborted);
                    break;
                case ReceptionCancelStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    if (r.Code == "versionChanged") await c.Response.WriteAsJsonAsync(new { error = VersionChanged, code = r.Code, currentVersion = r.CurrentVersion }, c.RequestAborted);
                    else await c.Response.WriteAsJsonAsync(new { error = r.Code switch { "operationId" => OperationConflict, "receptionChanged" => ReceptionChanged, _ => Failed }, code = r.Code }, c.RequestAborted);
                    break;
                case ReceptionCancelStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case ReceptionCancelStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }
}
