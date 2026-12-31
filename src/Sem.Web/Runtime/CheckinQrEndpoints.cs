using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>受付QR APIの調整値（暫定値）。発行はユーザー別5回/10分、状態取得はIP別60回/分。</summary>
public sealed class CheckinQrOptions
{
    public int IssueUserPermitLimit { get; set; } = 5;
    public TimeSpan IssueWindow { get; set; } = TimeSpan.FromMinutes(10);
    public int IssueIpPermitLimit { get; set; } = 20;
    public int ReadIpPermitLimit { get; set; } = 60;
    public TimeSpan ReadWindow { get; set; } = TimeSpan.FromMinutes(1);
    // QR読取の記録（PR②）：ユーザー別60回/分、無効読取は別枠20回/10分、IP別240回/分。
    public int ReadUserPermitLimit { get; set; } = 60;
    public int RecordIpPermitLimit { get; set; } = 240;
    public TimeSpan RecordWindow { get; set; } = TimeSpan.FromMinutes(1);
    public int InvalidReadPermitLimit { get; set; } = 20;
    public TimeSpan InvalidReadWindow { get; set; } = TimeSpan.FromMinutes(10);
    // 受付完了（PR③）：ユーザー別30回/分、IP別240回/分。
    public int CompleteUserPermitLimit { get; set; } = 30;
    public int CompleteIpPermitLimit { get; set; } = 240;
    public TimeSpan CompleteWindow { get; set; } = TimeSpan.FromMinutes(1);
    // 受付取消（PR④）：ユーザー別30回/分、IP別240回/分。
    public int CancelUserPermitLimit { get; set; } = 30;
    public int CancelIpPermitLimit { get; set; } = 240;
    public TimeSpan CancelWindow { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 参加者本人の受付QR API（WP19 PR①）。実認証モード（<c>MapSemEventDetail</c> 経由）だけに登録され、demoには存在しない。画面（ProductUI）は含めない。
/// 対象イベントはURLのID。不明・非担当・非参加者・Hidden非管理者は区別せず同じ本文の404。入力検査（400）より先に権限を確認する。
/// 応答のトークン平文（url・qrSvg）は本人のGET／POSTだけ。エラーは固定語のcodeだけで、入力値・例外本文・SQLは返さずログにも出さない。トークンはURLのクエリ・Cookieに置かない。
/// </summary>
public static class CheckinQrEndpoints
{
    public const string ReadPolicy = "sem-checkin-qr-read";
    public const string IssuePolicy = "sem-checkin-qr-issue";
    public const string Route = "/api/ui/events/{id}/checkin-qr";
    public const int BodyLimit = 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotFound = "イベントが見つかりません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "受付QRを処理できませんでした。時間をおいて再度お試しください。";
    const string Expired = "受付QRの有効期限を過ぎています。";
    const string VersionChanged = "受付QRは他の操作で更新されています。最新の状態を確認してください。";

    public static IServiceCollection AddSemCheckinQr(this IServiceCollection services)
    {
        services.AddOptions<CheckinQrOptions>();
        services.AddScoped<CheckinQrService>();
        services.AddSemCheckinRead();
        services.AddSemReceptionComplete();
        services.AddSemReceptionCancel();
        static string Ip(HttpContext c) => c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        services.AddRateLimiter(o =>
        {
            o.AddPolicy(ReadPolicy, c =>
            {
                var l = c.RequestServices.GetRequiredService<IOptions<CheckinQrOptions>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter(Ip(c) + "|checkin-qr-read", _ => new FixedWindowRateLimiterOptions { PermitLimit = l.ReadIpPermitLimit, Window = l.ReadWindow, QueueLimit = 0 });
            });
            o.AddPolicy(IssuePolicy, c =>
            {
                var l = c.RequestServices.GetRequiredService<IOptions<CheckinQrOptions>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter(Ip(c) + "|checkin-qr-issue", _ => new FixedWindowRateLimiterOptions { PermitLimit = l.IssueIpPermitLimit, Window = l.IssueWindow, QueueLimit = 0 });
            });
        });
        return services;
    }

    public static void MapSemCheckinQr(this WebApplication app)
    {
        // サービスはリクエスト内で解決する（登録を持たないホストでも起動時の束縛を要求しない）。
        app.MapGet(Route, async (HttpContext c, string id) =>
        {
            try { await State(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(ReadPolicy);
        app.MapPost(Route, async (HttpContext c, string id) =>
        {
            try { await Issue(c, id); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(IssuePolicy);
        app.MapSemCheckinRead(); // 管理者のQR読取の記録（PR②）
        app.MapSemReceptionComplete(); // 管理者の受付完了（PR③）
        app.MapSemReceptionCancel(); // 管理者の受付取消（PR④）
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task Invalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    /// <summary>権限・状態の判定結果を応答へ変換する。true なら応答済み。</summary>
    static async Task<bool> Reject(HttpContext c, CheckinQrStatus status)
    {
        switch (status)
        {
            case CheckinQrStatus.Ok: return false;
            case CheckinQrStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case CheckinQrStatus.NotFound: await Error(c, StatusCodes.Status404NotFound, NotFound); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    // 公開オリジンは配置設定から取る（要求のHostヘッダーは使わない）。トークンはフラグメントへ置き、サーバーへ送られない。
    static string UrlOf(AuthenticationSettings settings, string token) => settings.PublicOrigin + "/#/checkin?token=" + token;

    static async Task State(HttpContext c, string id)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await c.RequestServices.GetRequiredService<CheckinQrService>().ReadAsync(session, id, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        var s = r.State!;
        var body = new Dictionary<string, object?>
        {
            ["issued"] = s.Issued, ["version"] = s.Version, ["expiresAt"] = s.ExpiresAt, ["expired"] = s.Expired, ["displayable"] = s.Displayable,
            ["reception"] = s.Received ? "received" : "none"
        };
        if (s.Displayable && s.Token is not null)
        {
            var url = UrlOf(c.RequestServices.GetRequiredService<AuthenticationSettings>(), s.Token);
            body["url"] = url;
            body["qrSvg"] = ProfileQrSvg.Create(url, "受付QR");
            body["code"] = s.Code; // 受付コード（8桁）。導入前に発行したQRは null
        }
        await c.Response.WriteAsJsonAsync(body, c.RequestAborted);
    }

    static async Task Issue(HttpContext c, string id)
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
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("checkin-qr-issue:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.IssueUserPermitLimit, o.IssueWindow))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var service = c.RequestServices.GetRequiredService<CheckinQrService>();
            // 入力の検査より先に権限と対象を確認する（非担当・不明・非参加者は同じ404）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, id, c.RequestAborted))) return;
            // 期待する項目は expectedVersion だけ（余分な項目は拒否）。未発行＝0。
            var root = document.RootElement;
            JsonElement v;
            try
            {
                var props = root.ValueKind == JsonValueKind.Object ? root.EnumerateObject().ToArray() : [];
                if (props.Length != 1 || props[0].Name != "expectedVersion") { await Invalid(c, "body"); return; }
                v = props[0].Value;
            }
            catch (InvalidOperationException) { await Invalid(c, "body"); return; } // 孤立サロゲートの項目名
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) { await Invalid(c, "expectedVersion"); return; }
            var r = await service.IssueAsync(session, id, expected, c.RequestAborted);
            switch (r.Status)
            {
                case CheckinQrStatus.Ok:
                    var url = UrlOf(settings, r.Token);
                    await c.Response.WriteAsJsonAsync(new { version = r.Version, expiresAt = r.ExpiresAt, url, qrSvg = ProfileQrSvg.Create(url, "受付QR"), code = r.ShortCode }, c.RequestAborted);
                    break;
                case CheckinQrStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    if (r.Code == "expired") await c.Response.WriteAsJsonAsync(new { error = Expired, code = r.Code }, c.RequestAborted);
                    else await c.Response.WriteAsJsonAsync(new { error = VersionChanged, code = r.Code, currentVersion = r.CurrentVersion }, c.RequestAborted);
                    break;
                default: await Reject(c, r.Status); break;
            }
        }
    }
}
