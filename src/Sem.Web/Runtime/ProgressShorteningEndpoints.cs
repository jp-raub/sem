using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>短縮案の承認API（書込み）の調整値（暫定値）。ユーザー別10回/分、IP別120回/分。</summary>
public sealed class ProgressShorteningOptions
{
    public int IpPermitLimit { get; set; } = 120;
    public int UserPermitLimit { get; set; } = 10;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 管理者による短縮案の承認API（WP20 PR④）：<c>POST /api/ui/events/{id}/progress/shortening/approve</c>。実認証モード（<c>MapSemProgress</c> 経由）だけに登録され、demoには存在しない。UIは含めない。
/// 入力は <c>{operationId, expectedVersion, proposalToken}</c> だけ（本文1KiB。削減量・時刻は受け取らず、承認の時点でサーバーが再計算する）。
/// 判定順は 401／403 → ユーザー別流量（429）→ 権限（非担当・不明は同じ404）→ 形式（400）→ 承認（409 の固定語 code：operationId／notEventDay／versionChanged／proposalChanged／noCuts、保存データ不正は422）。
/// 応答・エラー・ログに内容（例外・SQL）を出さない。
/// </summary>
public static class ProgressShorteningEndpoints
{
    public const string Policy = "sem-progress-shortening";
    public const string Route = "/api/ui/events/{id}/progress/shortening/approve";
    public const int BodyLimit = 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、短縮案を承認する権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Invalid422 = "保存済みのタイムテーブルから進行を計算できません。管理者へ確認してください。";
    const string Failed = "短縮案を承認できませんでした。時間をおいて再度お試しください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。操作をやり直してください。";
    const string NotEventDay = "短縮案を承認できる期間ではありません。";
    const string VersionChanged = "進行の状態が他の操作で更新されています。最新の状態を確認してください。";
    const string ProposalChanged = "短縮案が更新されています。最新の案を確認してください。";
    const string NoCuts = "削れる枠がありません。最新の状態を確認してください。";

    public static IServiceCollection AddSemProgressShortening(this IServiceCollection services)
    {
        services.AddOptions<ProgressShorteningOptions>();
        services.AddScoped<ProgressShorteningService>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var l = c.RequestServices.GetRequiredService<IOptions<ProgressShorteningOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|progress-shortening", _ => new FixedWindowRateLimiterOptions { PermitLimit = l.IpPermitLimit, Window = l.Window, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemProgressShortening(this WebApplication app) =>
        app.MapPost(Route, async (HttpContext c, string id) =>
        {
            try { await Approve(c, id); }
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

    static bool Hex64(string value) => value.Length == 64 && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    static async Task Approve(HttpContext c, string id)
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
            var o = c.RequestServices.GetRequiredService<IOptions<ProgressShorteningOptions>>().Value;
            var clock = c.RequestServices.GetRequiredService<TimeProvider>();
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("progress-shortening:" + session.UserId, clock.GetUtcNow(), o.UserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var service = c.RequestServices.GetRequiredService<ProgressShorteningService>();
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。書込みでは同じトランザクション内で再確認する。
            var eventId = id.Length is < 1 or > 128 ? "" : id;
            var authorized = await service.AuthorizeAsync(session, eventId, c.RequestAborted);
            if (authorized == ProgressShorteningStatus.Unauthorized) { await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
            if (authorized == ProgressShorteningStatus.NotFound) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            if (authorized != ProgressShorteningStatus.Ok) { await Error(c, StatusCodes.Status500InternalServerError, Failed); return; }

            // 期待する項目は3つだけ（余分・重複・欠落は拒否）。時刻・削減量の項目は受け取らない。
            string[] names = ["operationId", "expectedVersion", "proposalToken"];
            var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            try
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object) { await Invalid(c, "body"); return; }
                foreach (var p in document.RootElement.EnumerateObject()) if (!map.TryAdd(p.Name, p.Value)) { await Invalid(c, "body"); return; }
            }
            catch (InvalidOperationException) { await Invalid(c, "body"); return; } // 孤立サロゲートの項目名
            if (map.Count != names.Length || !names.All(map.ContainsKey)) { await Invalid(c, "body"); return; }
            if (Text(map["operationId"]) is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty) { await Invalid(c, "operationId"); return; }
            var ev = map["expectedVersion"];
            if (ev.ValueKind != JsonValueKind.Number || !ev.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) { await Invalid(c, "expectedVersion"); return; }
            if (Text(map["proposalToken"]) is not { } token || !Hex64(token)) { await Invalid(c, "proposalToken"); return; }
            var operationId = opGuid.ToString("D");

            var r = await service.ApproveAsync(session, eventId, operationId, expected, token, c.RequestAborted);
            switch (r.Status)
            {
                case ProgressShorteningStatus.Ok:
                    var x = r.Outcome!;
                    await c.Response.WriteAsJsonAsync(new
                    {
                        operationId, version = x.Version, remainingSeconds = x.RemainingSeconds, replayed = x.Replayed,
                        cuts = x.Cuts.Select(k => new { partId = k.PartId, title = k.Title, field = k.Field, beforeSeconds = k.BeforeSeconds, afterSeconds = k.AfterSeconds })
                    }, c.RequestAborted);
                    break;
                case ProgressShorteningStatus.BadRequest: await Invalid(c, r.Code ?? "body"); break;
                case ProgressShorteningStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    if (r.Code == "versionChanged") await c.Response.WriteAsJsonAsync(new { error = VersionChanged, code = r.Code, currentVersion = r.CurrentVersion }, c.RequestAborted);
                    else
                    {
                        var message = r.Code switch { "operationId" => OperationConflict, "notEventDay" => NotEventDay, "proposalChanged" => ProposalChanged, "noCuts" => NoCuts, _ => Failed };
                        await c.Response.WriteAsJsonAsync(new { error = message, code = r.Code }, c.RequestAborted);
                    }
                    break;
                case ProgressShorteningStatus.Invalid: await Error(c, StatusCodes.Status422UnprocessableEntity, Invalid422); break;
                case ProgressShorteningStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case ProgressShorteningStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }
}
