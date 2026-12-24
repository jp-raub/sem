using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>プロフィール画像APIの調整値（暫定値）。画像は文面より厳しい流量制限にする。</summary>
public sealed class ProfileImageOptions
{
    public int IpPermitLimit { get; set; } = 30;
    public int UserPermitLimit { get; set; } = 10;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
    /// <summary>同時に変換できる数（全体）。超えると429。</summary>
    public int MaxConcurrentConversions { get; set; } = 2;
    /// <summary>出力PNGの上限。既定・上限とも1MiB（保存表のCHECK制約と同じ）。検査では小さくして上限超過の拒否を確認する。</summary>
    public int MaxOutputBytes { get; set; } = ProfileImageProcessor.MaxOutputBytes;
}

/// <summary>同時変換数のゲート（全体で共有）。待たずに、空きが無ければ拒否する。</summary>
public sealed class ProfileImageGate(IOptions<ProfileImageOptions> options)
{
    readonly SemaphoreSlim slots = new(Math.Max(1, options.Value.MaxConcurrentConversions), Math.Max(1, options.Value.MaxConcurrentConversions));
    public bool TryEnter() => slots.Wait(0);
    public void Exit() => slots.Release();
}

/// <summary>
/// 本人プロフィール画像の保存・削除API（WP06 PR②）。実認証モード（<c>MapSemProfiles</c>）だけに登録され、demoには存在しない。
/// 対象は常に通常セッション（Application）の本人の行だけで、IDを受け取らない。画面（ProductUI）は含めない（PR③）。
/// </summary>
public static class ProfileImageEndpoints
{
    public const string Policy = "sem-profile-image";
    public const string Route = "/api/ui/profile/image";
    public const string VersionHeader = "X-Sem-Expected-Image-Version";
    public const string OperationHeader = "X-Sem-Operation-Id";
    internal const string Throttled = "時間をおいてお試しください。";
    internal const string Busy = "画像の変換が混み合っています。時間をおいてお試しください。";
    internal const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string Conflict = "プロフィール画像は他の操作で更新されています。最新の内容を確認してください。";
    const string InvalidInput = "入力内容を確認してください。";
    static readonly Regex OperationIdPattern = new("^[A-Za-z0-9._:-]{1,64}\\z", RegexOptions.CultureInvariant);
    static readonly Regex VersionPattern = new("^[0-9]{1,16}\\z", RegexOptions.CultureInvariant);

    public static IServiceCollection AddSemProfileImage(this IServiceCollection services)
    {
        services.AddOptions<ProfileImageOptions>();
        services.AddScoped<ProfileImageService>();
        services.AddSingleton<ProfileImageGate>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var limits = c.RequestServices.GetRequiredService<IOptions<ProfileImageOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|profile-image",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.IpPermitLimit, Window = limits.Window, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemProfileImage(this WebApplication app)
    {
        app.MapPost(Route, async (HttpContext c, ProfileImageService service, ProfileImageGate gate, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Handle(c, antiforgery, settings, service, gate, delete: false); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        app.MapDelete(Route, async (HttpContext c, ProfileImageService service, ProfileImageGate gate, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Handle(c, antiforgery, settings, service, gate, delete: true); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
    }

    internal static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    internal static async Task Invalid(HttpContext c, int status, string code)
    {
        c.Response.StatusCode = status;
        await c.Response.WriteAsJsonAsync(new { error = InvalidInput, code }, c.RequestAborted);
    }

    static bool IsRawImageContentType(string? value) =>
        MediaTypeHeaderValue.TryParse(value, out var t) && t.Parameters.Count == 0 &&
        (string.Equals(t.MediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
         t.MediaType is { } m && m.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && m.Length > 6 && m.IndexOfAny(['/', '*'], 6) < 0);

    /// <summary>境界検査：JsonPostBoundary と同じ順序（クエリ・本文の形・Content-Type／Encoding・Origin完全一致・X-CSRF-TOKEN＋Antiforgery）。本文はまだ読まない。</summary>
    internal static async Task<bool> Boundary(HttpContext c, IAntiforgery antiforgery, AuthenticationSettings settings, bool delete)
    {
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return false; }
        var request = c.Request;
        if (delete)
        {
            if (request.ContentLength is > 0 || request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return false; }
        }
        else
        {
            if (request.ContentLength is not long length) { await Error(c, StatusCodes.Status411LengthRequired, "Content-Lengthを指定してください。"); return false; }
            if (length > ProfileImageProcessor.MaxInputBytes) { await Error(c, StatusCodes.Status413PayloadTooLarge, "画像が大きすぎます。"); return false; }
            if (!IsRawImageContentType(request.ContentType)) { await Error(c, StatusCodes.Status415UnsupportedMediaType, "画像のバイト列（application/octet-stream または image/*）で送信してください。"); return false; }
        }
        var encoding = request.Headers["Content-Encoding"];
        if (encoding.Count > 1 || encoding.Count == 1 && !string.Equals(encoding[0]?.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
        { await Error(c, StatusCodes.Status415UnsupportedMediaType, "圧縮されたリクエスト本文は使用できません。"); return false; }
        if (!string.Equals(request.Headers.Origin.ToString(), settings.PublicOrigin, StringComparison.Ordinal))
        { await Error(c, StatusCodes.Status403Forbidden, "この送信元からの操作は許可されていません。"); return false; }
        if (!request.Headers.TryGetValue("X-CSRF-TOKEN", out var csrf) || csrf.Count != 1 || string.IsNullOrWhiteSpace(csrf[0]))
        { await Error(c, StatusCodes.Status400BadRequest, "ページを再読み込みしてください。"); return false; }
        try { await antiforgery.ValidateRequestAsync(c); }
        catch (AntiforgeryValidationException) { await Error(c, StatusCodes.Status400BadRequest, "ページを再読み込みしてください。"); return false; }
        return true;
    }

    static bool TryHeaders(HttpContext c, out long expected)
    {
        expected = 0;
        var op = c.Request.Headers[OperationHeader];
        if (op.Count != 1 || op[0] is not { } id || !OperationIdPattern.IsMatch(id)) return false;
        var version = c.Request.Headers[VersionHeader];
        if (version.Count == 0) return true; // 無い＝0（画像が無い状態）
        return version.Count == 1 && version[0] is { } text && VersionPattern.IsMatch(text) && long.TryParse(text, out expected) && expected <= 1L << 53;
    }

    static async Task Handle(HttpContext c, IAntiforgery antiforgery, AuthenticationSettings settings, ProfileImageService service, ProfileImageGate gate, bool delete)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (!await Boundary(c, antiforgery, settings, delete)) return;
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var options = c.RequestServices.GetRequiredService<IOptions<ProfileImageOptions>>().Value;
        if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("profile-image:" + session.UserId,
                c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), options.UserPermitLimit, options.Window))
        { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        if (!TryHeaders(c, out var expected))
        {
            var op = c.Request.Headers[OperationHeader];
            await Invalid(c, StatusCodes.Status400BadRequest, op.Count == 1 && op[0] is { } id && OperationIdPattern.IsMatch(id) ? "expectedVersion" : "operationId");
            return;
        }

        ProfileImageResult result;
        if (delete) result = await service.DeleteAsync(session, expected, c.RequestAborted);
        else
        {
            var length = (int)c.Request.ContentLength!.Value;
            if (length < 12) { await Invalid(c, StatusCodes.Status400BadRequest, "decode"); return; }
            var sizeFeature = c.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = length;
            var input = new byte[length];
            try { await c.Request.Body.ReadExactlyAsync(input, c.RequestAborted); }
            catch (Exception e) when (e is EndOfStreamException or IOException or BadHttpRequestException) { await Invalid(c, StatusCodes.Status400BadRequest, "body"); return; }
            ProfileImageOutput output;
            try
            {
                ProfileImageProcessor.Inspect(input); // 形式・寸法・画素数。変換より前に、ゲートを使わずに拒否する。
                if (!gate.TryEnter()) { await Error(c, StatusCodes.Status429TooManyRequests, Busy); return; }
                try { output = await Task.Run(() => ProfileImageProcessor.Convert(input, Math.Min(options.MaxOutputBytes, ProfileImageProcessor.MaxOutputBytes))); }
                finally { gate.Exit(); }
            }
            catch (ProfileImageException e) { await Invalid(c, e.Status, e.Code); return; }
            result = await service.SaveAsync(session, expected, output, c.RequestAborted);
        }
        switch (result.Status)
        {
            case ProfileImageStatus.Ok:
                await c.Response.WriteAsJsonAsync(delete ? new { imageVersion = result.Version, width = 0, height = 0 } : new { imageVersion = result.Version, width = result.Width, height = result.Height }, c.RequestAborted);
                break;
            case ProfileImageStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, "ログインしてください。"); break;
            case ProfileImageStatus.Conflict:
                c.Response.StatusCode = StatusCodes.Status409Conflict;
                await c.Response.WriteAsJsonAsync(new { error = Conflict, currentVersion = result.CurrentVersion }, c.RequestAborted);
                break;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
        }
    }
}
