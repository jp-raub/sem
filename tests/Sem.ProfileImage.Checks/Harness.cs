using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;

// 検査用の偽の時計。
sealed class FakeClock : TimeProvider
{
    public DateTimeOffset Now = DateTimeOffset.Parse("2026-10-26T00:00:00Z");
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan span) => Now += span;
}

sealed class CaptureLogs : ILoggerProvider
{
    public readonly ConcurrentQueue<string> Lines = new();
    public ILogger CreateLogger(string category) => new L(this);
    public void Dispose() { }
    public string Text => string.Join("\n", Lines);
    sealed class L(CaptureLogs o) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> f) =>
            o.Lines.Enqueue(f(state, e) + (e is null ? "" : "\n" + e));
    }
}

sealed record Resp(HttpStatusCode Status, string Body)
{
    public int Code => (int)Status;
    public JsonElement Json() => JsonDocument.Parse(Body).RootElement;
}

sealed record Seed(string Id, string Tag);

/// <summary>合成データだけの一時SQLite＋loopback HTTPSホスト。製品の MapSemNativeAuthentication／MapSemProfiles をそのまま通す。</summary>
sealed class Harness : IAsyncDisposable
{
    public string Dir = "", Origin = "";
    public int Port;
    public WebApplication App = null!;
    public readonly FakeClock Clock = new();
    public readonly CaptureLogs Logs = new();
    public string CertHash = "";
    public string DbPath => Path.Combine(Dir, "profile-image.db");

    public static async Task<Harness> StartAsync(Action<ProfileImageOptions>? options = null, Action<ProfileEditOptions>? editOptions = null)
    {
        var h = new Harness { Dir = Path.Combine(Path.GetTempPath(), "sem-profile-image-checks-" + Guid.NewGuid().ToString("N")) };
        Directory.CreateDirectory(h.Dir);
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        h.Port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        h.Origin = $"https://localhost:{h.Port}";
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); request.CertificateExtensions.Add(san.Build());
        var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(2));
        var certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
        h.CertHash = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = h.Dir });
        builder.Logging.ClearProviders(); builder.Logging.SetMinimumLevel(LogLevel.Trace); builder.Logging.AddProvider(h.Logs);
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, h.Port, l => l.UseHttps(certificate)));
        builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite("Data Source=" + h.DbPath));
        builder.Services.AddSemNativeAuthentication(new AuthenticationSettings(h.Origin, Path.Combine(h.Dir, "keys")));
        builder.Services.AddSingleton<TimeProvider>(h.Clock);
        builder.Services.AddSemEventReads();
        builder.Services.AddSemProfileEdit();
        builder.Services.Configure<ProfileEditOptions>(o => { o.IpPermitLimit = 100000; o.UserPermitLimit = 100000; editOptions?.Invoke(o); });
        builder.Services.Configure<ProfileImageOptions>(o => { o.IpPermitLimit = 100000; o.UserPermitLimit = 100000; o.MaxConcurrentConversions = 8; options?.Invoke(o); });
        h.App = builder.Build();
        using (var scope = h.App.Services.CreateScope())
            await SqliteStorageInitializer.InitializeAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        h.App.UseSemNativeAuthentication();
        h.App.MapSemNativeAuthentication();
        h.App.MapSemProfiles();
        h.App.MapGet("/test/csrf", (HttpContext c, IAntiforgery a) => Results.Json(new { token = a.GetAndStoreTokens(c).RequestToken }));
        // 検査専用: 合成ユーザーへ通常セッションを発行する（ログインと同じ SignInWithClaimsAsync・session claim）。
        h.App.MapGet("/test/login/{userId}", async (string userId, UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signin) =>
        {
            var user = await users.FindByIdAsync(userId);
            var session = AuthenticationSession.NewSession();
            await signin.SignInWithClaimsAsync(user!, false, [new Claim(AuthenticationSession.SessionClaim, session)]);
            return Results.Json(new { session });
        });
        // 検査専用: 限定Cookie（登録用・復旧用・初期設定用の別スキーム）だけを持つ状態を作る。
        h.App.MapGet("/test/limited-cookie/{scheme}/{userId}", async (HttpContext c, string scheme, string userId) =>
        {
            var name = scheme switch { "enrollment" => ApplicationJoinEndpoints.EnrollmentScheme, "recovery" => PasskeyRecoveryCompletionEndpoints.RecoveryScheme, _ => PrivilegedSetupEndpoints.SetupScheme };
            await c.SignInAsync(name, new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], name)));
            return Results.Ok();
        });
        await h.App.StartAsync();
        return h;
    }

    public async Task<T> Db<T>(Func<ApplicationDbContext, Task<T>> body)
    {
        using var scope = App.Services.CreateScope();
        return await body(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }
    public Task Db(Func<ApplicationDbContext, Task> body) => Db<int>(async d => { await body(d); return 0; });

    public async Task<Seed> SeedUser(string tag, bool profileRow = true, string displayName = "")
    {
        var id = Guid.NewGuid().ToString(); var email = $"profile-image-{tag}@example.invalid";
        await Db(async d =>
        {
            d.Users.Add(new ApplicationUser
            {
                Id = id, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(),
                EmailConfirmed = true, Enabled = true, DisplayName = displayName.Length == 0 ? "合成 " + tag : displayName,
                SecurityStamp = Guid.NewGuid().ToString("N"), ConcurrencyStamp = Guid.NewGuid().ToString("N")
            });
            if (profileRow) d.UserProfiles.Add(new UserProfile { UserId = id, Reading = "ごうせい", CallName = "さんぷる", Icon = "🎸", SocialJson = "[]", RowVersion = 1 });
            await d.SaveChangesAsync();
        });
        return new Seed(id, tag);
    }

    public async Task<(Client Client, string Session)> Login(Seed user)
    {
        var c = NewClient();
        var r = await c.Get($"/test/login/{user.Id}");
        if (r.Code != 200) throw new Exception("検査失敗: ログイン準備 " + r.Code);
        c.ResetCsrf(); // CSRFトークンはログイン中の利用者へ束縛されるため、ログイン後に取り直す
        return (c, r.Json().GetProperty("session").GetString()!);
    }

    public Client NewClient() => new(this);

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync(); await App.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}

sealed class Client
{
    readonly Harness h; public readonly HttpClient Http; string? csrf;
    public Client(Harness harness)
    {
        h = harness;
        var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true, AllowAutoRedirect = false };
        // 自己署名証明書は固定のハッシュだけを許可する（検証の無効化ではない）。
        handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert?.GetCertHashString(HashAlgorithmName.SHA256) == h.CertHash;
        Http = new HttpClient(handler) { BaseAddress = new Uri(h.Origin) };
    }
    public void ResetCsrf() => csrf = null;
    public async Task<string> Csrf()
    {
        if (csrf is not null) return csrf;
        using var doc = JsonDocument.Parse(await Http.GetStringAsync("/test/csrf"));
        return csrf = doc.RootElement.GetProperty("token").GetString()!;
    }
    public async Task<Resp> Send(HttpMethod method, string path, string? body = null, string? origin = null, bool csrfHeader = true,
        string contentType = "application/json", bool sendOrigin = true, string? csrfOverride = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (sendOrigin) request.Headers.TryAddWithoutValidation("Origin", origin ?? h.Origin);
        if (csrfHeader) request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrfOverride ?? await Csrf());
        if (body is not null) request.Content = new StringContent(body, new UTF8Encoding(false), contentType);
        var response = await Http.SendAsync(request);
        return new Resp(response.StatusCode, await response.Content.ReadAsStringAsync());
    }
    public record Raw(HttpStatusCode Status, byte[] Body, string ContentType)
    {
        public int Code => (int)Status;
        public string Text => Encoding.UTF8.GetString(Body);
        public JsonElement Json() => JsonDocument.Parse(Body).RootElement;
    }
    /// <summary>画像のバイト列をそのまま送る（multipartではない）。<paramref name="chunked"/> はContent-Lengthを付けない。</summary>
    public async Task<Raw> SendRaw(HttpMethod method, string path, byte[]? body, string? contentType = "application/octet-stream", long? version = null, string? operation = "op",
        string? origin = null, bool sendOrigin = true, bool csrfHeader = true, string? csrfOverride = null, bool chunked = false, Action<HttpRequestMessage>? tweak = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (sendOrigin) request.Headers.TryAddWithoutValidation("Origin", origin ?? h.Origin);
        if (csrfHeader) request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrfOverride ?? await Csrf());
        if (version is not null) request.Headers.TryAddWithoutValidation("X-Sem-Expected-Image-Version", version.Value.ToString());
        if (operation is not null) request.Headers.TryAddWithoutValidation("X-Sem-Operation-Id", operation);
        if (body is not null)
        {
            request.Content = chunked ? new StreamContent(new MemoryStream(body)) : new ByteArrayContent(body);
            if (contentType is not null) request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            if (chunked) request.Headers.TransferEncodingChunked = true;
        }
        tweak?.Invoke(request);
        var response = await Http.SendAsync(request);
        return new Raw(response.StatusCode, await response.Content.ReadAsByteArrayAsync(), response.Content.Headers.ContentType?.MediaType ?? "");
    }
    public Task<Raw> Upload(byte[] image, long? version = null, string? contentType = "application/octet-stream", string? operation = "op") =>
        SendRaw(HttpMethod.Post, "/api/ui/profile/image", image, contentType, version, operation);
    public Task<Raw> Delete(long? version = null, string? operation = "op") =>
        SendRaw(HttpMethod.Delete, "/api/ui/profile/image", null, null, version, operation);
    public async Task<Raw> GetRaw(string path)
    {
        var response = await Http.GetAsync(path);
        return new Raw(response.StatusCode, await response.Content.ReadAsByteArrayAsync(), response.Content.Headers.ContentType?.MediaType ?? "");
    }
    public Task<Resp> Post(string path, object body) => Send(HttpMethod.Post, path, JsonSerializer.Serialize(body));
    public Task<Resp> Get(string path) => Send(HttpMethod.Get, path, sendOrigin: false, csrfHeader: false);
}
