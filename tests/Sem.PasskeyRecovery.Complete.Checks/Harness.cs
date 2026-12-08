using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Data;

// 合成の記録用メール送信器。実SMTPへは出さない。
sealed class RecordingMail : ISemEmailSender
{
    public readonly ConcurrentQueue<(string To, string Subject, string Body, string MessageId)> Sent = new();
    public EmailSendOutcome Outcome = EmailSendOutcome.Accepted;
    public bool Throw;
    public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken ct)
    {
        Sent.Enqueue((mail.Recipient, mail.Subject, mail.TextBody, mail.MessageId));
        // 例外本文へ宛先・本文を入れて、ログへ漏れないことを確かめる。
        if (Throw) throw new InvalidOperationException("SMTP failed for " + mail.Recipient + " " + mail.TextBody);
        return Task.FromResult(Outcome);
    }
    public (string To, string Subject, string Body, string MessageId)[] All => Sent.ToArray();
    public static string TokenOf((string To, string Subject, string Body, string MessageId) m) => Regex.Match(m.Body, @"token=([A-Za-z0-9_\-]+)").Groups[1].Value;
}

// 検査用の固定結果（assertion）。本人の鍵だけを許可したoptionsを作り、発行したchallengeだけを成功にする。
sealed class FixedReauth(Harness h) : IPasskeyReauthentication
{
    readonly ConcurrentDictionary<string, string> issued = new();
    public async Task<string> CreateOptionsAsync(ApplicationUser user)
    {
        var challenge = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        issued[challenge] = user.Id;
        var ids = await h.KeyCredentialIds(user.Id);
        return JsonSerializer.Serialize(new { challenge, rpId = "localhost", userVerification = "required", allowCredentials = ids.Select(i => new { type = "public-key", id = i }) });
    }
    public Task<PasskeyReauthenticationResult> VerifyAsync(string credentialJson)
    {
        using var doc = JsonDocument.Parse(credentialJson);
        var id = doc.RootElement.GetProperty("id").GetString()!;
        var challenge = Cred.Challenge(credentialJson);
        if (!issued.TryGetValue(challenge, out var userId)) return Task.FromResult(new PasskeyReauthenticationResult(false, null, false, null));
        return Task.FromResult(new PasskeyReauthenticationResult(true, userId, true, Encoding.UTF8.GetBytes(id)));
    }
}

// 検査用の固定結果（attestation）。発行したchallengeだけを成功にし、UV・UserEntityを制御できる。実暗号検証は行わない。
sealed class FixedEnrollment : IPasskeyEnrollment
{
    readonly ConcurrentDictionary<string, PasskeyUserEntity> issued = new();
    public bool Reject, NotUserVerified, WrongUser;
    public Task<string> CreateOptionsAsync(PasskeyUserEntity user)
    {
        var challenge = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        issued[challenge] = user;
        return Task.FromResult(JsonSerializer.Serialize(new { challenge, rp = new { id = "localhost" }, user = new { id = user.Id }, authenticatorSelection = new { residentKey = "required", requireResidentKey = true, userVerification = "required" }, excludeCredentials = Array.Empty<object>() }));
    }
    public Task<PasskeyAttestationResult> VerifyAsync(string credentialJson)
    {
        using var doc = JsonDocument.Parse(credentialJson);
        var id = doc.RootElement.GetProperty("id").GetString()!;
        var challenge = Cred.Challenge(credentialJson);
        if (Reject || !issued.TryGetValue(challenge, out var user)) return Task.FromResult(PasskeyAttestationResult.Fail(new PasskeyException("synthetic")));
        var info = new UserPasskeyInfo(Encoding.UTF8.GetBytes(id), [1, 2, 3], DateTimeOffset.UtcNow, 0, [], !NotUserVerified, true, false, [], []);
        return Task.FromResult(PasskeyAttestationResult.Success(info, WrongUser ? new PasskeyUserEntity { Id = "someone-else", Name = user.Name, DisplayName = user.DisplayName } : user));
    }
}

static class Cred
{
    public static string Attestation(string optionsJson, string id) => Make(optionsJson, id, "webauthn.create");
    public static string Assertion(string optionsJson, string id) => Make(optionsJson, id, "webauthn.get");
    static string Make(string optionsJson, string id, string type)
    {
        using var o = JsonDocument.Parse(optionsJson);
        var challenge = o.RootElement.GetProperty("challenge").GetString()!;
        var client = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type, challenge, origin = "https://localhost" })));
        return JsonSerializer.Serialize(new { id, rawId = id, type = "public-key", response = new { clientDataJSON = client, attestationObject = "AA", authenticatorData = "AA", signature = "AA" } });
    }
    public static string Challenge(string credentialJson)
    {
        using var outer = JsonDocument.Parse(credentialJson);
        var client = WebEncoders.Base64UrlDecode(outer.RootElement.GetProperty("response").GetProperty("clientDataJSON").GetString()!);
        using var inner = JsonDocument.Parse(client);
        return inner.RootElement.GetProperty("challenge").GetString()!;
    }
}

sealed class FakeClock : TimeProvider
{
    public DateTimeOffset Now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
    public long Unix => Now.ToUnixTimeSeconds();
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

enum MailMode { Recording, Disabled, Missing }

sealed record Seed(string Id, string Email, string Tag, int Keys)
{
    public string Key(int i) => $"cred-{Tag}-{i}";
}

sealed class Harness : IAsyncDisposable
{
    public string Dir = "", Origin = "";
    public int Port;
    public WebApplication App = null!;
    public readonly FakeClock Clock = new();
    public readonly RecordingMail Mail = new();
    public FixedReauth Reauth = null!;
    public readonly FixedEnrollment Enroll = new();
    public readonly CaptureLogs Logs = new();
    public string CertHash = "";

    public static async Task<Harness> StartAsync(Action<PasskeyRecoveryOptions>? options = null, MailMode mail = MailMode.Recording)
    {
        var h = new Harness { Dir = Path.Combine(Path.GetTempPath(), "sem-passkey-recovery-complete-checks-" + Guid.NewGuid().ToString("N")) };
        h.Reauth = new FixedReauth(h);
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
        builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite("Data Source=" + Path.Combine(h.Dir, "passkey-recovery-complete.db")));
        builder.Services.AddSemNativeAuthentication(new AuthenticationSettings(h.Origin, Path.Combine(h.Dir, "keys")));
        builder.Services.Configure<PasskeyRecoveryOptions>(o => { o.IpPermitLimit = 100000; o.UserPermitLimit = 100000; o.SelfIpPermitLimit = 100000; o.SelfUserPermitLimit = 100000; options?.Invoke(o); });
        builder.Services.AddSingleton<TimeProvider>(h.Clock);
        if (mail == MailMode.Recording) builder.Services.AddSingleton<ISemEmailSender>(h.Mail);
        else if (mail == MailMode.Disabled) builder.Services.AddSemMail(null);
        // 検査ホストだけ固定結果へ差し替える（製品assemblyには固定実装を含めない）。
        builder.Services.AddScoped<IPasskeyReauthentication>(_ => h.Reauth);
        builder.Services.AddScoped<IPasskeyEnrollment>(_ => h.Enroll);
        h.App = builder.Build();
        using (var scope = h.App.Services.CreateScope())
            await SqliteStorageInitializer.InitializeAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        h.App.UseSemNativeAuthentication();
        h.App.MapSemNativeAuthentication();
        h.App.MapGet("/test/csrf", (HttpContext c, IAntiforgery a) => Results.Json(new { token = a.GetAndStoreTokens(c).RequestToken }));
        // 検査専用: 合成ユーザーへ通常セッションを発行する（ログインと同じ SignInWithClaimsAsync・session claim）。
        h.App.MapGet("/test/login/{userId}", async (string userId, UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signin) =>
        {
            var user = await users.FindByIdAsync(userId);
            var session = AuthenticationSession.NewSession();
            await signin.SignInWithClaimsAsync(user!, false, [new Claim(AuthenticationSession.SessionClaim, session)]);
            return Results.Json(new { session });
        });
        // 検査専用: 登録用Cookie（別スキーム）だけを持つ状態を作る。
        h.App.MapGet("/test/enrollment-cookie/{userId}", async (HttpContext c, string userId) =>
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, userId), new Claim(ApplicationJoinEndpoints.NonceClaim, "n"), new Claim(ApplicationJoinEndpoints.StampClaim, "s")], ApplicationJoinEndpoints.EnrollmentScheme));
            await c.SignInAsync(ApplicationJoinEndpoints.EnrollmentScheme, principal);
            return Results.Ok();
        });
        h.App.MapGet("/test/default-scheme", async (Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider p) =>
            Results.Json(new { auth = (await p.GetDefaultAuthenticateSchemeAsync())?.Name, signin = (await p.GetDefaultSignInSchemeAsync())?.Name, challenge = (await p.GetDefaultChallengeSchemeAsync())?.Name }));
        h.App.MapGet("/test/business", () => Results.Ok()).RequireAuthorization();
        await h.App.StartAsync();
        return h;
    }

    public async Task<T> Db<T>(Func<ApplicationDbContext, Task<T>> body)
    {
        using var scope = App.Services.CreateScope();
        return await body(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }
    public Task Db(Func<ApplicationDbContext, Task> body) => Db<int>(async d => { await body(d); return 0; });

    public Task<string[]> KeyCredentialIds(string userId) =>
        Db(async d => (await d.UserPasskeys.AsNoTracking().Where(p => p.UserId == userId).Select(p => p.CredentialId).ToListAsync()).Select(WebEncoders.Base64UrlEncode).ToArray());

    /// <summary>有効・メール確認済みの合成ユーザーと、名前付きの鍵を<paramref name="keys"/>本作る。</summary>
    public async Task<Seed> SeedUser(string tag, int keys = 2, bool admin = false, bool bootstrap = false, bool enabled = true, bool emailConfirmed = true)
    {
        var id = Guid.NewGuid().ToString(); var email = T.Email(tag);
        await Db(async d =>
        {
            d.Users.Add(new ApplicationUser
            {
                Id = id, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(),
                EmailConfirmed = emailConfirmed, Enabled = enabled, IsAdmin = admin, Bootstrap = bootstrap, DisplayName = "合成 " + tag,
                SecurityStamp = Guid.NewGuid().ToString("N"), ConcurrencyStamp = Guid.NewGuid().ToString("N")
            });
            await d.SaveChangesAsync();
        });
        var seed = new Seed(id, email, tag, keys);
        using var scope = App.Services.CreateScope();
        var store = (IUserPasskeyStore<ApplicationUser>)scope.ServiceProvider.GetRequiredService<IUserStore<ApplicationUser>>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        for (var i = 1; i <= keys; i++)
        {
            var info = new UserPasskeyInfo(Encoding.UTF8.GetBytes(seed.Key(i)), [1, 2, 3], Clock.Now.AddSeconds(i), 0, [], true, true, false, [], []) { Name = $"鍵{i}" };
            await store.AddOrUpdatePasskeyAsync(new ApplicationUser { Id = id }, info, default);
            await db.SaveChangesAsync();
        }
        return seed;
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

    /// <summary>メール送信先ドメインを例外なくexample.invalidへ限定した新アドレス。</summary>
    public static string NewAddress(string tag) => $"{T.Sentinel}-new-{tag}@example.invalid";

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync(); await App.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}

sealed record Resp(HttpStatusCode Status, string Body, HttpResponseMessage Raw)
{
    public int Code => (int)Status;
    public JsonElement Json() => JsonDocument.Parse(Body).RootElement;
}

sealed class Client
{
    readonly Harness h; public readonly CookieContainer Jar = new(); public readonly HttpClient Http; string? csrf;
    public Client(Harness harness)
    {
        h = harness;
        var handler = new HttpClientHandler { CookieContainer = Jar, UseCookies = true, AllowAutoRedirect = false };
        // 自己署名証明書は固定のハッシュだけを許可する（検証の無効化ではない）。
        handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert?.GetCertHashString(HashAlgorithmName.SHA256) == h.CertHash;
        Http = new HttpClient(handler) { BaseAddress = new Uri(h.Origin) };
    }
    public bool HasCookie(string name) => Jar.GetCookies(new Uri(h.Origin)).Cast<Cookie>().Any(c => c.Name == name);
    public void ResetCsrf() => csrf = null;
    /// <summary>同じCookieを持つ別のクライアント（同時送信の検査用）。</summary>
    public Client Clone()
    {
        var c = new Client(h);
        foreach (Cookie cookie in Jar.GetCookies(new Uri(h.Origin))) c.Jar.Add(new Uri(h.Origin), new Cookie(cookie.Name, cookie.Value, "/", cookie.Domain));
        return c;
    }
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
        return new Resp(response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }
    public Task<Resp> Post(string path, object body) => Send(HttpMethod.Post, path, JsonSerializer.Serialize(body));
    public Task<Resp> Get(string path) => Send(HttpMethod.Get, path, sendOrigin: false, csrfHeader: false);
}

static class T
{
    public const string Sentinel = "recoverycomplete-sentinel-3b9e";
    public static string Email(string tag) => $"{Sentinel}-{tag}@example.invalid";
    public static string Hash(string v) => AuthenticationSession.Hash(v);
    public const string Base = "/api/admin/recovery/";
    public const string R = "/api/recovery/";
}
