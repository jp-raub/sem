// 認可の既定拒否（テスト高速化 手順4）：製品が登録する /api/ui/** の全エンドポイントを列挙し、
// ①未ログインは必ず401（新しいエンドポイントも自動で対象。例外は PublicAllowlist に理由つきで列挙）
// ②一般の参加者は管理系（/api/ui/admin/**・/api/ui/administration/**）に入れない（403／404）
// ③どの要求も5xxにならない
// を、実HTTP（Origin・CSRF・Cookie）で確かめる。合成データ・一時SQLiteのみ。製品の登録手順（src/Sem.Web/Program.cs）と同じ MapSem* を登録する。
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Microsoft.AspNetCore.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;

var checks = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception("検査失敗: " + label); checks++; }

// 未ログインでも開けるエンドポイント（理由つき）。ここに無いものは未ログインで401でなければ失敗する。
var publicAllowlist = new Dictionary<string, string>
{
};

// 本文・Content-Typeの形式検査が認証より先に走るもの（未ログインには形式エラー400/415を返し、情報は返さない）。許可する状態コードを固定する。
var shapeFirst = new Dictionary<string, HttpStatusCode[]>
{
    ["POST /api/ui/profile-qr/resolve"] = new[] { HttpStatusCode.BadRequest },
    ["DELETE /api/ui/profile/image"] = new[] { HttpStatusCode.BadRequest },
    ["POST /api/ui/profile/image"] = new[] { HttpStatusCode.UnsupportedMediaType },
    ["DELETE /api/ui/events/{id}/header"] = new[] { HttpStatusCode.BadRequest }, // ヘッダー画像（プロフィール画像と同じ境界検査が先）
    ["PUT /api/ui/events/{id}/header"] = new[] { HttpStatusCode.UnsupportedMediaType },
};

var dir = Path.Combine(Path.GetTempPath(), "sem-authorization-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
var origin = $"https://localhost:{port}";
using var rsa = RSA.Create(2048);
var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); request.CertificateExtensions.Add(san.Build());
var certificate = X509CertificateLoader.LoadPkcs12(request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(2)).Export(X509ContentType.Pfx), null);
var certHash = certificate.GetCertHashString(HashAlgorithmName.SHA256);
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port, l => l.UseHttps(certificate)));
builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite("Data Source=" + Path.Combine(dir, "authorization.db")));
builder.Services.AddSemNativeAuthentication(new AuthenticationSettings(origin, Path.Combine(dir, "keys")));
builder.Services.AddSemMail();
builder.Services.AddSemEventReads();
builder.Services.AddSemProfileEdit();
// 認可の判定を見る検査なので、IPごとの回数制限（429）で判定が隠れないよう、全Optionsの「…PermitLimit」を十分大きくする。
foreach (var t in AppDomain.CurrentDomain.GetAssemblies().Concat(typeof(Program).Assembly.GetReferencedAssemblies().Select(System.Reflection.Assembly.Load)).Distinct()
    .Where(a => a.GetName().Name!.StartsWith("Sem.")).SelectMany(a => a.GetTypes())
    .Where(t => t.IsClass && !t.IsAbstract && t.Name.EndsWith("Options") && t.GetConstructor(Type.EmptyTypes) is not null
        && t.GetProperties().Any(p => p.PropertyType == typeof(int) && p.CanWrite && p.Name.EndsWith("PermitLimit"))))
    typeof(LimitRelaxer).GetMethod(nameof(LimitRelaxer.Relax))!.MakeGenericMethod(t).Invoke(null, new object[] { builder.Services });
var app = builder.Build();
try
{
    using (var scope = app.Services.CreateScope())
        await SqliteStorageInitializer.InitializeAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    // src/Sem.Web/Program.cs の実認証モードと同じ登録（増やしたときはここへも足す。静的検査が一致を確認する）。
    app.UseSemNativeAuthentication();
    app.MapSemNativeAuthentication();
    app.MapSemEventList();
    app.MapSemEventDetail();
    app.MapSemProfiles();
    app.MapSemAccount();
    app.MapSemEventOverview();
    app.MapSemAppearance();
    app.MapSemMessages();
    app.MapSemInvitations();
    app.MapSemInvitationAdministration();
    app.MapSemAdminUsers();
    app.MapSemNotifications();
    app.MapGet("/test/csrf", (HttpContext c, IAntiforgery a) => Results.Json(new { token = a.GetAndStoreTokens(c).RequestToken }));
    app.MapGet("/test/login/{userId}", async (string userId, UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signin) =>
    {
        var user = await users.FindByIdAsync(userId);
        await signin.SignInWithClaimsAsync(user!, false, [new Claim(AuthenticationSession.SessionClaim, AuthenticationSession.NewSession())]);
        return Results.Ok();
    });
    await app.StartAsync();

    async Task SeedUser(string id, bool admin)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var email = $"{id}@example.invalid";
        db.Users.Add(new ApplicationUser
        {
            Id = id, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = true, Enabled = true, IsAdmin = admin, DisplayName = "合成 " + id,
            SecurityStamp = Guid.NewGuid().ToString("N"), ConcurrencyStamp = Guid.NewGuid().ToString("N")
        });
        await db.SaveChangesAsync();
    }
    await SeedUser("participant", false);
    await SeedUser("administrator", true);

    HttpClient NewClient()
    {
        var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true, AllowAutoRedirect = false };
        handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert?.GetCertHashString(HashAlgorithmName.SHA256) == certHash;
        return new HttpClient(handler) { BaseAddress = new Uri(origin) };
    }
    async Task<HttpClient> Login(string userId)
    {
        var c = NewClient();
        var r = await c.GetAsync($"/test/login/{userId}");
        Check(r.IsSuccessStatusCode, "検査用ログイン " + userId);
        return c;
    }
    async Task<HttpStatusCode> Call(HttpClient c, string method, string path)
    {
        using var message = new HttpRequestMessage(new HttpMethod(method), path);
        if (method != "GET")
        {
            using var doc = JsonDocument.Parse(await c.GetStringAsync("/test/csrf"));
            message.Headers.TryAddWithoutValidation("Origin", origin);
            message.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", doc.RootElement.GetProperty("token").GetString()!);
            message.Content = new StringContent("{}", new UTF8Encoding(false), "application/json");
        }
        using var response = await c.SendAsync(message);
        return response.StatusCode;
    }
    string Fill(string pattern) => System.Text.RegularExpressions.Regex.Replace(pattern, @"\{[^}]*\}", m => m.Value.Contains(":int") ? "1" : "x");

    var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
        .Where(e => e.RoutePattern.RawText!.StartsWith("/api/ui/", StringComparison.Ordinal))
        .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"]).Select(m => (Method: m, Pattern: e.RoutePattern.RawText!)))
        .Distinct().OrderBy(e => e.Pattern, StringComparer.Ordinal).ThenBy(e => e.Method, StringComparer.Ordinal).ToList();
    if (Environment.GetEnvironmentVariable("SEM_LIST_ROUTES") == "1") foreach (var e in app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().Where(e => !e.RoutePattern.RawText!.StartsWith("/api/ui/", StringComparison.Ordinal))) Console.WriteLine("ROUTE " + string.Join(",", e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"]) + " " + e.RoutePattern.RawText);
    Check(endpoints.Count >= 80, $"製品の /api/ui/** を列挙できる（{endpoints.Count}本）");

    var anonymous = NewClient();
    var participant = await Login("participant");
    var administrator = await Login("administrator");
    var failures = new List<string>();
    foreach (var (method, pattern) in endpoints)
    {
        var path = Fill(pattern);
        var anon = await Call(anonymous, method, path);
        if (publicAllowlist.ContainsKey(method + " " + pattern)) { checks++; }
        else if (shapeFirst.TryGetValue(method + " " + pattern, out var shapes) && shapes.Contains(anon)) { checks++; }
        else if (anon != HttpStatusCode.Unauthorized) failures.Add($"未ログイン {method} {pattern} → {(int)anon}（401が必要。公開なら PublicAllowlist へ理由つきで追加）");
        else checks++;
        var part = await Call(participant, method, path);
        if ((int)part >= 500) failures.Add($"参加者 {method} {pattern} → {(int)part}（5xx）");
        else checks++;
        if (pattern.StartsWith("/api/ui/admin/", StringComparison.Ordinal) || pattern.StartsWith("/api/ui/administration/", StringComparison.Ordinal))
        {
            if (part is not (HttpStatusCode.Forbidden or HttpStatusCode.NotFound)) failures.Add($"参加者 {method} {pattern} → {(int)part}（管理系は403か404が必要）");
            else checks++;
        }
        var adm = await Call(administrator, method, path);
        if ((int)adm >= 500) failures.Add($"全体管理者 {method} {pattern} → {(int)adm}（5xx）");
        else checks++;
    }
    foreach (var f in failures) Console.WriteLine("  不一致: " + f);
    Check(failures.Count == 0, $"認可の既定拒否（不一致 {failures.Count}件）");

    // ---- /api/ui/** の外（認証・アカウント・管理の {action} 系）：未ログイン／参加者の拒否 ----
    // 本文なしのGETと、CSRF・Origin つきの空JSON POST を、既知の動作名＋未知の動作名へ送る。
    var actionRoutes = new (string Prefix, string[] Actions, bool NeedsLogin, bool AdminOnly)[]
    {
        ("/api/account/passkeys/", ["state", "add-begin", "add-reauth", "add-resend", "add-confirm", "add-options", "add-complete", "add-cancel", "delete-begin", "delete-reauth", "delete-confirm", "delete-complete", "rename", "zzz"], true, false),
        ("/api/account/email/", ["state", "begin", "reauth", "resend", "confirm", "cancel", "zzz"], true, false),
        ("/api/admin/recovery/", ["state", "begin", "start", "resend-begin", "resend", "zzz"], true, true),
        ("/api/admin/mail-settings/", ["state", "pending", "reauth-options", "submit", "resend", "approve", "cancel", "zzz"], true, true),
        ("/api/auth/", ["login-options", "login", "logout", "passkey-options", "zzz"], false, false),
        ("/api/join/", ["status", "start", "confirm", "passkey-options", "complete", "zzz"], false, false),
        ("/api/recovery/", ["status", "confirm", "passkey-options", "complete", "zzz"], false, false),
        ("/api/setup/", ["status", "confirm", "passkey-options", "complete", "zzz"], false, false),
    };
    var actionFailures = new List<string>();
    foreach (var (prefix, actions, needsLogin, adminOnly) in actionRoutes)
        foreach (var action in actions)
            foreach (var method in new[] { "GET", "POST" })
            {
                var path = prefix + action;
                var anon = await Call(anonymous, method, path);
                var part = await Call(participant, method, path);
                if (Environment.GetEnvironmentVariable("SEM_LIST_ROUTES") == "1") Console.WriteLine($"ACTION {method} {path} anon={(int)anon} participant={(int)part}");
                if ((int)anon >= 500) actionFailures.Add($"未ログイン {method} {path} → {(int)anon}（5xx）");
                else if (needsLogin && anon is not (HttpStatusCode.Unauthorized or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound)) actionFailures.Add($"未ログイン {method} {path} → {(int)anon}（ログインが要る経路は401（別メソッド405・未知の動作404は可）が必要）");
                else checks++;
                if ((int)part >= 500 && !(method == "POST" && path == "/api/account/passkeys/add-begin" && part == HttpStatusCode.ServiceUnavailable /* この検査のホストはメール未設定：固定の503（MailUnavailable） */)) actionFailures.Add($"参加者 {method} {path} → {(int)part}（5xx）");
                else if (adminOnly && (int)part is >= 200 and < 300) actionFailures.Add($"参加者 {method} {path} → {(int)part}（管理系は成功してはいけない）");
                else checks++;
            }

    // 管理系の POST は、本文の形式検査が権限判定より先に走る（形式不正は400）。形式の整った本文では、未ログインは401・参加者は401/403/404でなければならない。
    var wellFormed = new (string Path, string Body)[]
    {
        ("/api/admin/recovery/begin", "{\"targetId\":\"administrator\",\"reason\":\"合成\"}"),
        ("/api/admin/recovery/start", "{\"challengeId\":\"x\",\"targetId\":\"administrator\",\"reason\":\"合成\",\"credential\":\"{}\",\"confirm\":true}"),
        ("/api/admin/recovery/resend-begin", "{\"operationId\":\"x\"}"),
        ("/api/admin/recovery/resend", "{\"operationId\":\"x\",\"challengeId\":\"x\",\"credential\":\"{}\"}"),
        ("/api/admin/recovery/cancel", "{\"operationId\":\"x\"}"),
        ("/api/admin/mail-settings/reauth-options", "{\"purpose\":\"submit\"}"),
        ("/api/admin/mail-settings/submit", "{}"),
        ("/api/admin/mail-settings/resend", "{}"),
        ("/api/admin/mail-settings/approve", "{}"),
    };
    async Task<HttpStatusCode> PostBody(HttpClient c, string path, string body)
    {
        using var doc = JsonDocument.Parse(await c.GetStringAsync("/test/csrf"));
        using var message = new HttpRequestMessage(HttpMethod.Post, path);
        message.Headers.TryAddWithoutValidation("Origin", origin);
        message.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", doc.RootElement.GetProperty("token").GetString()!);
        message.Content = new StringContent(body, new UTF8Encoding(false), "application/json");
        using var response = await c.SendAsync(message);
        return response.StatusCode;
    }
    foreach (var (path, body) in wellFormed)
    {
        var anon = await PostBody(anonymous, path, body);
        var part = await PostBody(participant, path, body);
        if (Environment.GetEnvironmentVariable("SEM_LIST_ROUTES") == "1") Console.WriteLine($"WELLFORMED {path} anon={(int)anon} participant={(int)part}");
        if (anon != HttpStatusCode.Unauthorized) actionFailures.Add($"未ログイン POST {path}（整った本文）→ {(int)anon}（401が必要）"); else checks++;
        if (part is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.BadRequest)) actionFailures.Add($"参加者 POST {path}（整った本文）→ {(int)part}"); else checks++;
        var adm = await PostBody(administrator, path, body);
        if ((int)adm >= 500 && adm != HttpStatusCode.ServiceUnavailable /* メール未設定の固定503 */) actionFailures.Add($"全体管理者 POST {path}（整った本文）→ {(int)adm}（5xx）"); else checks++;
    }
    foreach (var f in actionFailures) Console.WriteLine("  不一致: " + f);
    Check(actionFailures.Count == 0, $"/api/ui/** 外の動作名系の認可（不一致 {actionFailures.Count}件）");
    Console.WriteLine($"認可の既定拒否 {endpoints.Count}エンドポイント・{checks}検査: 成功（合成データ・一時SQLiteのみ）");
}
finally
{
    await app.StopAsync(); await app.DisposeAsync();
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try { Directory.Delete(dir, true); } catch (IOException) { }
}


static class LimitRelaxer
{
    public static void Relax<T>(IServiceCollection services) where T : class
        => services.Configure<T>(o => { foreach (var p in typeof(T).GetProperties().Where(x => x.PropertyType == typeof(int) && x.CanWrite && x.Name.EndsWith("PermitLimit"))) p.SetValue(o, 100000); });
}
