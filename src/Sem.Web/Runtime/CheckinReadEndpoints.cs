using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>QR読取の流量制限の入れ物。窓の長さが違う枠は、互いに掃除し合わないよう別の制限器へ分ける。</summary>
public sealed class CheckinReadGuard
{
    public AccountPasskeyUserLimiter Reads { get; } = new();
    public AccountPasskeyUserLimiter Invalid { get; } = new();
}

/// <summary>
/// 管理者によるQR読取の記録API（WP19 PR②）：<c>POST /api/ui/events/{id}/checkin/reads</c>。実認証モード（<c>MapSemCheckinQr</c> 経由）だけに登録され、demoには存在しない。UIは含めない。
/// 入力は <c>{operationId, token}</c> または <c>{operationId, code}</c>（受付コード8桁）だけ。判定順は 401／403 → ユーザー別流量（429）→ 権限（非担当・不明は同じ404）→ 形式（400）→ 記録。無効なQRは
/// すべて同じ本文の404（<c>code:"qr"</c>。イベントの404は code なし）で、無効な読取は別枠で数える（超過は429）。
/// 応答は表示名・読み・曲／パートだけで、メール・トークン・ハッシュは返さない。エラーは固定語のcodeだけで、入力値・例外・SQLはログにも出さない。
/// </summary>
public static class CheckinReadEndpoints
{
    public const string Policy = "sem-checkin-read-record";
    public const string Route = "/api/ui/events/{id}/checkin/reads";
    public const int BodyLimit = 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、受付する権限がありません。";
    const string InvalidQr = "このイベントの有効な参加者QRではありません";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "QRを読み取れませんでした。時間をおいて再度お試しください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。読み取り直してください。";

    public static IServiceCollection AddSemCheckinRead(this IServiceCollection services)
    {
        services.AddSingleton<CheckinReadGuard>();
        services.AddScoped<CheckinReadService>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var l = c.RequestServices.GetRequiredService<IOptions<CheckinQrOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|checkin-read-record",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = l.RecordIpPermitLimit, Window = l.RecordWindow, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemCheckinRead(this WebApplication app)
    {
        app.MapPost(Route, async (HttpContext c, string id) =>
        {
            try { await Record(c, id); }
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

    static async Task Record(HttpContext c, string id)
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
            var guard = c.RequestServices.GetRequiredService<CheckinReadGuard>();
            var clock = c.RequestServices.GetRequiredService<TimeProvider>();
            if (!guard.Reads.TryEnter("checkin-read:" + session.UserId, clock.GetUtcNow(), o.ReadUserPermitLimit, o.RecordWindow)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var service = c.RequestServices.GetRequiredService<CheckinReadService>();
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。書込みでは同じトランザクション内で再確認する。
            var authorized = await service.AuthorizeAsync(session, id, c.RequestAborted);
            if (authorized == CheckinReadStatus.Unauthorized) { await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
            if (authorized == CheckinReadStatus.NotFound) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            if (authorized != CheckinReadStatus.Ok) { await Error(c, StatusCodes.Status500InternalServerError, Failed); return; }

            // 期待する項目は operationId と、token（QR）か code（受付コード8桁）のどちらか1つだけ（余分・重複・欠落は拒否）。
            var root = document.RootElement;
            JsonElement opElement, credElement;
            bool isCode;
            try
            {
                var props = root.ValueKind == JsonValueKind.Object ? root.EnumerateObject().ToArray() : [];
                var names = props.Select(p => p.Name).ToArray();
                if (props.Length != 2 || names.Distinct(StringComparer.Ordinal).Count() != 2 || !names.Contains("operationId") || !(names.Contains("token") ^ names.Contains("code"))) { await Invalid(c, "body"); return; }
                isCode = names.Contains("code");
                opElement = props.Single(p => p.Name == "operationId").Value; credElement = props.Single(p => p.Name == (isCode ? "code" : "token")).Value;
            }
            catch (InvalidOperationException) { await Invalid(c, "body"); return; } // 孤立サロゲートの項目名
            if (Text(opElement) is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty) { await Invalid(c, "operationId"); return; }
            if (Text(credElement) is not { } credential || !(isCode ? CheckinQrService.WellFormedCode(credential) : CheckinQrService.WellFormed(credential))) { await Invalid(c, isCode ? "code" : "token"); return; }
            var operationId = opGuid.ToString("D");

            var r = await service.RecordAsync(session, id, operationId, credential, isCode, c.RequestAborted);
            switch (r.Status)
            {
                case CheckinReadStatus.Ok:
                    var x = r.Outcome!; var p = x.Participant; var rc = x.Reception;
                    await c.Response.WriteAsJsonAsync(new
                    {
                        operationId, readId = x.ReadId, readAt = x.ReadAt, actorDisplayName = x.ActorDisplayName,
                        participant = new { userId = p.UserId, displayName = p.DisplayName, reading = p.Reading, songs = p.Songs.Select(s => new { title = s.Title, parts = s.Parts }), spectatorOnly = p.SpectatorOnly },
                        reception = new { state = rc.State, version = rc.Version, at = rc.At, actorDisplayName = rc.ActorDisplayName, method = rc.Method }
                    }, c.RequestAborted);
                    break;
                case CheckinReadStatus.InvalidQr:
                    // 無効な読取は記録せず別枠で数える。超過したら429（20回/10分）。
                    if (!guard.Invalid.TryEnter("checkin-read-invalid:" + session.UserId, clock.GetUtcNow(), o.InvalidReadPermitLimit, o.InvalidReadWindow)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); break; }
                    // 受付コード（8桁）の当てずっぽう対策：管理者が複数いても、イベント全体で無効なコードの試行を数える（管理者別の3倍まで。超過は429）。
                    if (isCode && !guard.Invalid.TryEnter("checkin-code-invalid-event:" + id, clock.GetUtcNow(), o.InvalidReadPermitLimit * 3, o.InvalidReadWindow)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); break; }
                    c.Response.StatusCode = StatusCodes.Status404NotFound;
                    await c.Response.WriteAsJsonAsync(new { error = InvalidQr, code = "qr" }, c.RequestAborted);
                    break;
                case CheckinReadStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = OperationConflict, code = r.Code }, c.RequestAborted);
                    break;
                case CheckinReadStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case CheckinReadStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }
}
