using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>当日見積API（書込み）の調整値（暫定値）。ユーザー別30回/分、IP別240回/分。</summary>
public sealed class ProgressEstimateOptions
{
    public int IpPermitLimit { get; set; } = 240;
    public int UserPermitLimit { get; set; } = 30;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 管理者による当日見積API（WP20 PR③）：<c>POST /api/ui/events/{id}/progress/estimates</c>。実認証モード（<c>MapSemProgress</c> 経由）だけに登録され、demoには存在しない。UIは含めない。
/// 入力は <c>{operationId, expectedVersion, partId, prepSeconds:int|null, durationSeconds:int|null, shorten:{allow, minSeconds}}</c> だけ（秒は0〜86400、本文1KiB）。
/// 曲は durationSeconds をnullにし（演奏は見積れない）、進行は prepSeconds をnullにして durationSeconds を必須とする（この型依存の検査は対象行を確かめた後の400）。
/// 判定順は 401／403 → ユーザー別流量（429）→ 権限（非担当・不明は同じ404）→ 形式（400）→ 見積（409 の固定語 code：operationId／notEventDay／versionChanged／partChanged／partLocked、
/// 400：durationSeconds／prepSeconds／minSeconds／range、保存データ不正は422）。応答・エラー・ログに内容（例外・SQL）を出さない。
/// </summary>
public static class ProgressEstimateEndpoints
{
    public const string Policy = "sem-progress-estimate";
    public const string Route = "/api/ui/events/{id}/progress/estimates";
    public const int BodyLimit = 1024;
    public const int MaxSeconds = 86400;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、見積を保存する権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Invalid422 = "保存済みのタイムテーブルから進行を計算できません。管理者へ確認してください。";
    const string Failed = "見積を保存できませんでした。時間をおいて再度お試しください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。操作をやり直してください。";
    const string NotEventDay = "見積を保存できる期間ではありません。";
    const string VersionChanged = "進行の状態が他の操作で更新されています。最新の状態を確認してください。";
    const string PartChanged = "対象の行が当初計画にありません。最新の状態を確認してください。";
    const string PartLocked = "開場・終了済みの行・演奏開始済みの曲は見積を変更できません。最新の状態を確認してください。";

    public static IServiceCollection AddSemProgressEstimate(this IServiceCollection services)
    {
        services.AddOptions<ProgressEstimateOptions>();
        services.AddScoped<ProgressEstimateService>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var l = c.RequestServices.GetRequiredService<IOptions<ProgressEstimateOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|progress-estimate", _ => new FixedWindowRateLimiterOptions { PermitLimit = l.IpPermitLimit, Window = l.Window, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemProgressEstimate(this WebApplication app) =>
        app.MapPost(Route, async (HttpContext c, string id) =>
        {
            try { await Save(c, id); }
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

    /// <summary>秒（整数0〜86400）。<paramref name="nullable"/> なら JSON null も許す（null は未指定の意味ではなく「計画のまま／該当なし」）。</summary>
    static bool Seconds(JsonElement e, bool nullable, out int? value)
    {
        value = null;
        if (e.ValueKind == JsonValueKind.Null) return nullable;
        if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt32(out var n) || n is < 0 or > MaxSeconds) return false;
        value = n;
        return true;
    }

    static bool Fields(JsonElement root, out Dictionary<string, JsonElement> map, params string[] names)
    {
        map = new(StringComparer.Ordinal);
        try
        {
            if (root.ValueKind != JsonValueKind.Object) return false;
            foreach (var p in root.EnumerateObject()) if (!map.TryAdd(p.Name, p.Value)) return false;
        }
        catch (InvalidOperationException) { return false; } // 孤立サロゲートの項目名
        return map.Count == names.Length && names.All(map.ContainsKey);
    }

    static async Task Save(HttpContext c, string id)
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
            var o = c.RequestServices.GetRequiredService<IOptions<ProgressEstimateOptions>>().Value;
            var clock = c.RequestServices.GetRequiredService<TimeProvider>();
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("progress-estimate:" + session.UserId, clock.GetUtcNow(), o.UserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var service = c.RequestServices.GetRequiredService<ProgressEstimateService>();
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。書込みでは同じトランザクション内で再確認する。
            var eventId = id.Length is < 1 or > 128 ? "" : id;
            var authorized = await service.AuthorizeAsync(session, eventId, c.RequestAborted);
            if (authorized == ProgressEstimateStatus.Unauthorized) { await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
            if (authorized == ProgressEstimateStatus.NotFound) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            if (authorized != ProgressEstimateStatus.Ok) { await Error(c, StatusCodes.Status500InternalServerError, Failed); return; }

            // 期待する項目は6つだけ（余分・重複・欠落は拒否）。prepSeconds／durationSeconds は必須でnullを許す。
            if (!Fields(document.RootElement, out var map, "operationId", "expectedVersion", "partId", "prepSeconds", "durationSeconds", "shorten")) { await Invalid(c, "body"); return; }
            if (Text(map["operationId"]) is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty) { await Invalid(c, "operationId"); return; }
            var ev = map["expectedVersion"];
            if (ev.ValueKind != JsonValueKind.Number || !ev.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) { await Invalid(c, "expectedVersion"); return; }
            if (Text(map["partId"]) is not { Length: >= 1 and <= 128 } partId || partId.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch))) { await Invalid(c, "partId"); return; }
            if (!Seconds(map["prepSeconds"], true, out var prep)) { await Invalid(c, "prepSeconds"); return; }
            if (!Seconds(map["durationSeconds"], true, out var duration)) { await Invalid(c, "durationSeconds"); return; }
            if (!Fields(map["shorten"], out var shorten, "allow", "minSeconds") || shorten["allow"].ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { await Invalid(c, "shorten"); return; }
            if (!Seconds(shorten["minSeconds"], false, out var min)) { await Invalid(c, "minSeconds"); return; }
            var operationId = opGuid.ToString("D");

            var r = await service.SaveAsync(session, eventId, operationId, expected, new(partId, prep, duration, shorten["allow"].GetBoolean(), min!.Value), c.RequestAborted);
            switch (r.Status)
            {
                case ProgressEstimateStatus.Ok:
                    var x = r.Outcome!;
                    await c.Response.WriteAsJsonAsync(new { operationId, version = x.Version, replayed = x.Replayed }, c.RequestAborted);
                    break;
                case ProgressEstimateStatus.BadRequest: await Invalid(c, r.Code ?? "body"); break;
                case ProgressEstimateStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    if (r.Code == "versionChanged") await c.Response.WriteAsJsonAsync(new { error = VersionChanged, code = r.Code, currentVersion = r.CurrentVersion }, c.RequestAborted);
                    else
                    {
                        var message = r.Code switch { "operationId" => OperationConflict, "notEventDay" => NotEventDay, "partChanged" => PartChanged, "partLocked" => PartLocked, _ => Failed };
                        await c.Response.WriteAsJsonAsync(new { error = message, code = r.Code }, c.RequestAborted);
                    }
                    break;
                case ProgressEstimateStatus.Invalid: await Error(c, StatusCodes.Status422UnprocessableEntity, Invalid422); break;
                case ProgressEstimateStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case ProgressEstimateStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }
}
