using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using CookieHeaderValue = Microsoft.Net.Http.Headers.CookieHeaderValue;
using Sem.Authentication;
using Sem.Hosting;

namespace Sem.Web.Runtime;

/// <summary>
/// 保留時の Web を、起動ログの一回限りコードで使う経路（docs/runtime/MIGRATION-UPDATE-FLOW-REDESIGN.ja.md 4章。接続の契約は docs/runtime/MIGRATION-WEB-CONNECTION.ja.md）。
/// ログインしていなくても、サーバーの起動ログを読める人が保留画面と実行API（このイメージに入っている未適用分の適用だけ）を使える。
/// コード・期限・試行制限・再発行・限定セッションは初回設定と同じ <see cref="FirstSetupGate"/>（行の名前だけ <c>SEM_MAINTENANCE_CODE</c>）。
/// <list type="bullet">
/// <item><c>POST /api/maintenance/code</c>：<c>{"code":…}</c>。成功 204＋Cookie、失敗 400 <c>invalid-code</c>、429 <c>rate-limited</c>。
/// 製品の鍵で Cookie を守れなければ 503（コードを消費しない）。</item>
/// <item><c>POST /api/maintenance/code/renew</c>：<c>{}</c>。常に 202（発行したか・抑止したかを区別しない）。</item>
/// </list>
/// どちらも HTTPS かつ公開Originの Host だけ（それ以外と、経路が無効・準備前は 404）。セッションの確認は<b>DBを読まない</b>
/// （認証の表が変わる未適用分があっても使える）。Cookie の値は製品の Data Protection 鍵で守り、セッションそのものはプロセス内にだけ持つ（再起動で消える）。
/// </summary>
internal sealed partial class MaintenanceAdmin
{
    public const string CodeRoute = "/api/maintenance/code";
    public const string RenewCodeRoute = "/api/maintenance/code/renew";
    public const string CodeCookie = "__Host-SEM-Maintenance";
    public const string CodeLineName = "SEM_MAINTENANCE_CODE";
    public const string CodeScriptRoute = "/assets/maintenance-view.js";

    // null＝コードの経路なし（SEM_SETUP_WEB=disabled、または検査が指定しない）。
    readonly FirstSetupGate? codes = codeLog is null ? null : new FirstSetupGate(TimeProvider.System, codeLog, CodeLineName);
    IDataProtector? codeProtector;
    bool codeStarted;

    /// <summary>最初のコードを起動ログへ出す。保留・失敗・拒否で生存を始めた後（<see cref="Hold"/> の後）に1回だけ。</summary>
    public void StartCode()
    {
        lock (gate) {
            if (codes is null || !ready || codeStarted) return;
            codes.Start();
            codeStarted = true;
        }
    }

    /// <summary>
    /// 管理者でない要求の画面。コードの経路がある保留中で、公開Originの HTTPS なら、コードの入力欄を持つ画面（またはそのスクリプト）を返して真。
    /// それ以外は偽（呼び出し側が汎用画面を返す）。画面は固定で、状態・理由・未適用の名前を持たない。
    /// </summary>
    public async Task<bool> TryCodeScreenAsync(HttpContext c)
    {
        bool open;
        lock (gate) open = codeStarted;
        if (!open || !SameOrigin(c.Request)) return false;
        return await SendScreenAsync(c, c.Request.Path.Equals(CodeScriptRoute, StringComparison.Ordinal) ? "maintenance-view.js" : "maintenance.html");
    }

    void MapCode(WebApplication app)
    {
        if (codes is not null) codeProtector = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("Sem.Maintenance.CodeSession");
        app.MapPost(CodeRoute, Guard(VerifyCodeAsync));
        app.MapPost(RenewCodeRoute, Guard(RenewCodeAsync));
    }

    async Task VerifyCodeAsync(HttpContext c)
    {
        if (await CodeBodyAsync(c, ["code"]) is not { } values) return;
        // 適用中に、確認できた本人（実行者でない）が送ったコードは確かめない（使用済みのコードを「誤り」と表示しない）。それ以外の応答は変えない。
        if (state.Status == MigrationStartup.Applying && (await CheckAsync(c)).Item1 == Access.Busy) { await Code(c, StatusCodes.Status409Conflict, "busy"); return; }
        // 先に製品の鍵が使えることを確かめる（使えないのにコードだけ消費しない。例外は Guard が 503 maintenance にする）。
        codeProtector!.Protect("probe");
        var ip = c.Connection.RemoteIpAddress; // 流量計算だけに使う接続元（信頼プロキシ1段を適用した後）。ログ・応答へ出さない。
        var client = ip is null ? "-" : (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
        switch (codes!.Verify(values["code"], client, out var session)) {
            case FirstSetupVerify.Accepted:
                c.Response.Cookies.Append(CodeCookie, codeProtector!.Protect(session!), new CookieOptions {
                    Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true,
                });
                c.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            case FirstSetupVerify.RateLimited: await Code(c, StatusCodes.Status429TooManyRequests, "rate-limited"); return;
            default: await Code(c, StatusCodes.Status400BadRequest, "invalid-code"); return;
        }
    }

    // 新しいコードの発行（未認証で押せる）。発行したか・抑止したかを応答で区別しない（常に 202）。
    async Task RenewCodeAsync(HttpContext c)
    {
        if (await CodeBodyAsync(c, []) is null) return;
        codes!.Renew();
        c.Response.StatusCode = StatusCodes.Status202Accepted;
    }

    // POST の境界（初回設定と同じ順）：公開Originの HTTPS・経路が有効・準備済みでなければ 404 → 本文上限（413）・JSON限定・圧縮拒否（415）
    // → Origin完全一致（403）→ クエリ（400）→ 厳格JSON（項目名が names と完全一致・全て文字列・重複なし。400 input）。応答を書いたら null。
    // セッション前なので CSRF トークンは持てない（Origin完全一致・JSON限定・SameSite=Strict で守る）。
    async Task<Dictionary<string, string>?> CodeBodyAsync(HttpContext c, string[] names)
    {
        bool open;
        lock (gate) open = codeStarted;
        if (!open || !SameOrigin(c.Request)) { await NotFound(c); return null; }
        if (c.Request.ContentLength is long length && length > BodyLimit) { await Code(c, StatusCodes.Status413PayloadTooLarge, "input"); return null; }
        if (!JsonContentType(c.Request.ContentType)) { await Code(c, StatusCodes.Status415UnsupportedMediaType, "input"); return null; }
        var encoding = c.Request.Headers.ContentEncoding;
        if (encoding.Count > 1 || encoding.Count == 1 && !string.Equals(encoding[0]?.Trim(), "identity", StringComparison.OrdinalIgnoreCase)) { await Code(c, StatusCodes.Status415UnsupportedMediaType, "input"); return null; }
        if (!string.Equals(c.Request.Headers.Origin.ToString(), product.Authentication.PublicOrigin, StringComparison.Ordinal)) { await Code(c, StatusCodes.Status403Forbidden, "origin"); return null; }
        if (c.Request.QueryString.HasValue) { await Code(c, StatusCodes.Status400BadRequest, "input"); return null; }
        var size = c.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (size is { IsReadOnly: false }) size.MaxRequestBodySize = BodyLimit;
        try {
            var body = await ReadBodyAsync(c.Request, c.RequestAborted);
            if (body is null) { await Code(c, StatusCodes.Status413PayloadTooLarge, "input"); return null; }
            using var doc = JsonDocument.Parse(StrictUtf8.GetString(body), new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 2 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            var props = doc.RootElement.EnumerateObject().ToArray();
            if (props.Length != names.Length || props.Any(p => p.Value.ValueKind != JsonValueKind.String) ||
                !props.Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(names.Order(StringComparer.Ordinal), StringComparer.Ordinal)) throw new JsonException();
            return props.ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        } catch (Exception e) when (e is JsonException or DecoderFallbackException or ArgumentException) { await Code(c, StatusCodes.Status400BadRequest, "input"); return null; }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge) { await Code(c, StatusCodes.Status413PayloadTooLarge, "input"); return null; }
    }

    // コードのセッションの確認（DBを読まない）。通ったら c.User をこのセッションの識別にする（Antiforgery をセッションに束縛するため）。
    (Access, Admin?) CheckCode(HttpContext c)
    {
        // 同じ名前の Cookie が2つ以上ある要求は使わない。Request.Cookies は同じ名前をまとめてしまうので、ヘッダーから数える。
        if (codes is null || codeProtector is null || !SameOrigin(c.Request)
            || !CookieHeaderValue.TryParseList(c.Request.Headers.Cookie, out var sent) || sent.Count(x => x.Name.Equals(CodeCookie, StringComparison.OrdinalIgnoreCase)) != 1
            || c.Request.Cookies[CodeCookie] is not { Length: > 0 and <= 512 } raw) return (Access.None, null);
        string session;
        try { session = codeProtector.Unprotect(raw); }
        catch (Exception e) when (e is CryptographicException or InvalidOperationException) { return (Access.None, null); } // 改ざん・鍵リングを読めない
        if (codes.Access(session) != FirstSetupAccess.Verified) return (Access.None, null);
        var hash = AuthenticationSession.Hash(session);
        c.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, MigrationWeb.CodeActorId + ":" + hash)], "MaintenanceCode"));
        return (Access.Admin, new(MigrationWeb.CodeActorId, hash, ByCode: true));
    }
}
