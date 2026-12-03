using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>受付完了の流量制限の入れ物（ユーザー別）。</summary>
public sealed class ReceptionCompleteGuard
{
    public AccountPasskeyUserLimiter Users { get; } = new();
}

/// <summary>
/// 管理者による受付完了API（WP19 PR③。QR・手動共通）：<c>POST /api/ui/events/{id}/receptions</c>。実認証モード（<c>MapSemCheckinQr</c> 経由）だけに登録され、demoには存在しない。UIは含めない。
/// 入力は <c>{operationId, userId, method:"QR"|"Manual", readId|null, expectedVersion, identityConfirmed:true, note}</c> の7項目だけ。判定順は 401／403 → ユーザー別流量（429）→ 権限（非担当・不明は同じ404）→ 形式（400）→ 受付完了。
/// 業務上の競合はすべて409の固定語 code（operationId／notParticipant／alreadyReceived／versionChanged／readMismatch／qrReissued／readExpired）。メモは応答・ログ・エラーへ出さない（応答にも返さない）。
/// </summary>
public static class ReceptionCompleteEndpoints
{
    public const string Policy = "sem-reception-complete";
    public const string Route = "/api/ui/events/{id}/receptions";
    public const int BodyLimit = 4096;
    public const int NoteMax = 500;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントがないか、受付する権限がありません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "受付を完了できませんでした。時間をおいて再度お試しください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。操作をやり直してください。";
    const string NotParticipant = "このイベントの参加者ではありません。";
    const string AlreadyReceived = "すでに受付済みです。";
    const string VersionChanged = "受付の状態が他の操作で更新されています。最新の状態を確認してください。";
    const string ReadMismatch = "QRの読取がこの参加者のものではありません。読み取り直してください。";
    const string QrReissued = "QRが再発行されています。新しいQRを読み取ってください。";
    const string ReadExpired = "QRの読取から時間が経っています。読み取り直してください。";

    public static IServiceCollection AddSemReceptionComplete(this IServiceCollection services)
    {
        services.AddSingleton<ReceptionCompleteGuard>();
        services.AddScoped<ReceptionCompleteService>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var l = c.RequestServices.GetRequiredService<IOptions<CheckinQrOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|reception-complete",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = l.CompleteIpPermitLimit, Window = l.CompleteWindow, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemReceptionComplete(this WebApplication app)
    {
        app.MapPost(Route, async (HttpContext c, string id) =>
        {
            try { await Complete(c, id); }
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

    /// <summary>メモ：trim後0〜500コードポイント。改行・タブ・CRは可、他の制御文字は不可（孤立サロゲートは <see cref="Text"/> で弾く）。</summary>
    internal static string? NoteOf(string raw)
    {
        var trimmed = raw.Trim();
        var count = 0;
        foreach (var rune in trimmed.EnumerateRunes())
        {
            if (rune.Value is not ('\n' or '\r' or '\t') && Rune.IsControl(rune)) return null;
            if (++count > NoteMax) return null;
        }
        return trimmed;
    }

    static async Task Complete(HttpContext c, string id)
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
            if (!c.RequestServices.GetRequiredService<ReceptionCompleteGuard>().Users.TryEnter("reception-complete:" + session.UserId, clock.GetUtcNow(), o.CompleteUserPermitLimit, o.CompleteWindow))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var service = c.RequestServices.GetRequiredService<ReceptionCompleteService>();
            // 入力の検査より先に権限と対象を確認する（非担当・不明は同じ404）。書込みでは同じトランザクション内で再確認する。
            var authorized = await service.AuthorizeAsync(session, id, c.RequestAborted);
            if (authorized == ReceptionCompleteStatus.Unauthorized) { await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
            if (authorized == ReceptionCompleteStatus.NotFound) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            if (authorized != ReceptionCompleteStatus.Ok) { await Error(c, StatusCodes.Status500InternalServerError, Failed); return; }

            // 期待する項目は7つだけ（余分・重複・欠落は拒否）。
            var root = document.RootElement;
            var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            try
            {
                if (root.ValueKind != JsonValueKind.Object) { await Invalid(c, "body"); return; }
                foreach (var p in root.EnumerateObject()) if (!map.TryAdd(p.Name, p.Value)) { await Invalid(c, "body"); return; }
            }
            catch (InvalidOperationException) { await Invalid(c, "body"); return; } // 孤立サロゲートの項目名
            string[] names = ["operationId", "userId", "method", "readId", "expectedVersion", "identityConfirmed", "note"];
            if (map.Count != names.Length || names.Any(n => !map.ContainsKey(n))) { await Invalid(c, "body"); return; }

            if (Text(map["operationId"]) is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var opGuid) || opGuid == Guid.Empty) { await Invalid(c, "operationId"); return; }
            if (Text(map["userId"]) is not { Length: >= 1 and <= 64 } userId || userId.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch))) { await Invalid(c, "userId"); return; }
            var method = Text(map["method"]);
            if (method is not ("QR" or "Manual")) { await Invalid(c, "method"); return; }
            string? readId = null;
            var readElement = map["readId"];
            if (method == "QR")
            {
                if (Text(readElement) is not { Length: 36 } rt || !Guid.TryParseExact(rt, "D", out var rg) || rg == Guid.Empty) { await Invalid(c, "readId"); return; }
                readId = rg.ToString("D");
            }
            else if (readElement.ValueKind != JsonValueKind.Null) { await Invalid(c, "readId"); return; }
            var ev = map["expectedVersion"];
            if (ev.ValueKind != JsonValueKind.Number || !ev.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) { await Invalid(c, "expectedVersion"); return; }
            if (map["identityConfirmed"].ValueKind != JsonValueKind.True) { await Invalid(c, "identityConfirmed"); return; }
            if (Text(map["note"]) is not { } rawNote || NoteOf(rawNote) is not { } note) { await Invalid(c, "note"); return; }
            var operationId = opGuid.ToString("D");

            var r = await service.CompleteAsync(session, id, operationId, userId, method, readId, expected, note, c.RequestAborted);
            switch (r.Status)
            {
                case ReceptionCompleteStatus.Ok:
                    var x = r.Outcome!;
                    await c.Response.WriteAsJsonAsync(new { operationId, receptionId = x.ReceptionId, userId = x.UserId, method = x.Method, at = x.At, version = x.Version, replayed = x.Replayed }, c.RequestAborted);
                    break;
                case ReceptionCompleteStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    switch (r.Code)
                    {
                        case "alreadyReceived":
                            await c.Response.WriteAsJsonAsync(new { error = AlreadyReceived, code = r.Code, at = r.At, method = r.Method, actorDisplayName = r.ActorDisplayName }, c.RequestAborted);
                            break;
                        case "versionChanged":
                            await c.Response.WriteAsJsonAsync(new { error = VersionChanged, code = r.Code, currentVersion = r.CurrentVersion }, c.RequestAborted);
                            break;
                        default:
                            var message = r.Code switch { "operationId" => OperationConflict, "notParticipant" => NotParticipant, "readMismatch" => ReadMismatch, "qrReissued" => QrReissued, "readExpired" => ReadExpired, _ => Failed };
                            await c.Response.WriteAsJsonAsync(new { error = message, code = r.Code }, c.RequestAborted);
                            break;
                    }
                    break;
                case ReceptionCompleteStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case ReceptionCompleteStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }
}
