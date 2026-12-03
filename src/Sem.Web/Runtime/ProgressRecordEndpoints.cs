using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>当日進行の記録API（書込み）の調整値（暫定値）。ユーザー別30回/分、IP別240回/分。</summary>
public sealed class ProgressRecordOptions
{
    public int IpPermitLimit { get; set; } = 240;
    public int UserPermitLimit { get; set; } = 30;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 管理者による当日進行の記録API（WP20 PR②）：<c>POST /api/ui/events/{id}/progress/records</c>。実認証モード（<c>MapSemProgress</c> 経由）だけに登録され、demoには存在しない。UIは含めない。
/// 入力は <c>{operationId, expectedVersion, partId, point:"PrepStart"|"Start"|"End"}</c> の4項目だけ（時刻項目は受け付けず400 body。時刻はサーバーが決める）。
/// 判定順は 401／403 → ユーザー別流量（429）→ 権限（非担当・不明は同じ404）→ 形式（400）→ 記録（409 の固定語 code：operationId／notEventDay／versionChanged／stateChanged／timeReversed、保存データ不正は422）。
/// 応答・エラー・ログに内容（例外・SQL）を出さない。
/// </summary>
public static class ProgressRecordEndpoints
{
    public const string Policy = "sem-progress-record";
    public const string Route = "/api/ui/events/{id}/progress/records";
    public const int BodyLimit = 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、進行を記録する権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Invalid422 = "保存済みのタイムテーブルから進行を計算できません。管理者へ確認してください。";
    const string Failed = "進行を記録できませんでした。時間をおいて再度お試しください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。操作をやり直してください。";
    const string NotEventDay = "進行を記録できる期間ではありません。";
    const string VersionChanged = "進行の状態が他の操作で更新されています。最新の状態を確認してください。";
    const string StateChanged = "次の操作が変わっています。最新の状態を確認してください。";
    const string TimeReversed = "記録済みの時刻より前になるため記録できません。最新の状態を確認してください。";

    public static IServiceCollection AddSemProgressRecord(this IServiceCollection services)
    {
        services.AddOptions<ProgressRecordOptions>();
        services.AddScoped<ProgressRecordService>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var l = c.RequestServices.GetRequiredService<IOptions<ProgressRecordOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|progress-record", _ => new FixedWindowRateLimiterOptions { PermitLimit = l.IpPermitLimit, Window = l.Window, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemProgressRecord(this WebApplication app) =>
        app.MapPost(Route, async (HttpContext c, string id) =>
        {
            try { await Record(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);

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
            var o = c.RequestServices.GetRequiredService<IOptions<ProgressRecordOptions>>().Value;
            var clock = c.RequestServices.GetRequiredService<TimeProvider>();
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("progress-record:" + session.UserId, clock.GetUtcNow(), o.UserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var service = c.RequestServices.GetRequiredService<ProgressRecordService>();
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。書込みでは同じトランザクション内で再確認する。
            var eventId = id.Length is < 1 or > 128 ? "" : id;
            var authorized = await service.AuthorizeAsync(session, eventId, c.RequestAborted);
            if (authorized == ProgressRecordStatus.Unauthorized) { await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
            if (authorized == ProgressRecordStatus.NotFound) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            if (authorized != ProgressRecordStatus.Ok) { await Error(c, StatusCodes.Status500InternalServerError, Failed); return; }

            // 期待する項目は4つだけ（時刻項目を含む余分・重複・欠落は拒否）。
            var root = document.RootElement;
            var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            try
            {
                if (root.ValueKind != JsonValueKind.Object) { await Invalid(c, "body"); return; }
                foreach (var p in root.EnumerateObject()) if (!map.TryAdd(p.Name, p.Value)) { await Invalid(c, "body"); return; }
            }
            catch (InvalidOperationException) { await Invalid(c, "body"); return; } // 孤立サロゲートの項目名
            string[] names = ["operationId", "expectedVersion", "partId", "point"];
            if (map.Count != names.Length || names.Any(n => !map.ContainsKey(n))) { await Invalid(c, "body"); return; }

            if (Text(map["operationId"]) is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty) { await Invalid(c, "operationId"); return; }
            var ev = map["expectedVersion"];
            if (ev.ValueKind != JsonValueKind.Number || !ev.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) { await Invalid(c, "expectedVersion"); return; }
            if (Text(map["partId"]) is not { Length: >= 1 and <= 128 } partId || partId.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch))) { await Invalid(c, "partId"); return; }
            var point = Text(map["point"]);
            if (point is not ("PrepStart" or "Start" or "End")) { await Invalid(c, "point"); return; }
            var operationId = opGuid.ToString("D");

            var r = await service.RecordAsync(session, eventId, operationId, expected, partId, point, c.RequestAborted);
            switch (r.Status)
            {
                case ProgressRecordStatus.Ok:
                    var x = r.Outcome!;
                    await c.Response.WriteAsJsonAsync(new { operationId, version = x.Version, marks = x.Marks.Select(m => new { partId = m.PartId, point = m.Point, at = m.At }), replayed = x.Replayed }, c.RequestAborted);
                    break;
                case ProgressRecordStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    if (r.Code == "versionChanged") await c.Response.WriteAsJsonAsync(new { error = VersionChanged, code = r.Code, currentVersion = r.CurrentVersion }, c.RequestAborted);
                    else
                    {
                        var message = r.Code switch { "operationId" => OperationConflict, "notEventDay" => NotEventDay, "stateChanged" => StateChanged, "timeReversed" => TimeReversed, _ => Failed };
                        await c.Response.WriteAsJsonAsync(new { error = message, code = r.Code }, c.RequestAborted);
                    }
                    break;
                case ProgressRecordStatus.Invalid: await Error(c, StatusCodes.Status422UnprocessableEntity, Invalid422); break;
                case ProgressRecordStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case ProgressRecordStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }
}
