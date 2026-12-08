using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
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
using Sem.Web.Runtime;

// 合成の記録用メール送信器。実SMTPへは出さない。
sealed class RecordingMail : ISemEmailSender
{
    public readonly ConcurrentQueue<(string To, string Subject, string Body, string MessageId)> Sent = new();
    public EmailSendOutcome Outcome = EmailSendOutcome.Accepted;
    public bool Throw;
    public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken ct)
    {
        Sent.Enqueue((mail.Recipient, mail.Subject, mail.TextBody, mail.MessageId));
        // 例外本文へ宛先を入れて、ログへ漏れないことを確かめる。
        if (Throw) throw new InvalidOperationException("SMTP failed for " + mail.Recipient + " " + mail.TextBody);
        return Task.FromResult(Outcome);
    }
    public (string To, string Subject, string Body, string MessageId)[] All => Sent.ToArray();
    public string TokenOf((string To, string Subject, string Body, string MessageId) m) => Regex.Match(m.Body, @"token=([A-Za-z0-9_\-]+)").Groups[1].Value;
}

// 検査用の固定結果。実暗号検証は行わない（Identity標準APIを呼ぶ実装が製品の既定。後続PR②のCDP仮想認証器で実検証する）。
sealed class FixedPasskeys : IPasskeyEnrollment
{
    readonly ConcurrentDictionary<string, PasskeyUserEntity> issued = new();
    public bool Reject, NotUserVerified, WrongUser;
    public Task<string> CreateOptionsAsync(PasskeyUserEntity user)
    {
        var challenge = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        issued[challenge] = user;
        return Task.FromResult(JsonSerializer.Serialize(new { challenge, rp = new { id = "localhost" }, user = new { id = user.Id }, authenticatorSelection = new { residentKey = "required", requireResidentKey = true, userVerification = "required" } }));
    }
    public Task<PasskeyAttestationResult> VerifyAsync(string credentialJson)
    {
        using var doc = JsonDocument.Parse(credentialJson);
        var id = doc.RootElement.GetProperty("id").GetString()!;
        var challenge = JoinCredential.Challenge(credentialJson);
        if (Reject || !issued.TryGetValue(challenge, out var user)) return Task.FromResult(PasskeyAttestationResult.Fail(new PasskeyException("synthetic")));
        var info = new UserPasskeyInfo(Encoding.UTF8.GetBytes(id), [1, 2, 3], DateTimeOffset.UtcNow, 0, [], !NotUserVerified, true, false, [], []);
        return Task.FromResult(PasskeyAttestationResult.Success(info, WrongUser ? new PasskeyUserEntity { Id = "someone-else", Name = user.Name, DisplayName = user.DisplayName } : user));
    }
}

static class JoinCredential
{
    public static string Make(string optionsJson, string id)
    {
        using var o = JsonDocument.Parse(optionsJson);
        return MakeWithChallenge(o.RootElement.GetProperty("challenge").GetString()!, id);
    }
    public static string MakeWithChallenge(string challenge, string id)
    {
        var client = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "webauthn.create", challenge, origin = "https://localhost" })));
        return JsonSerializer.Serialize(new { id, rawId = id, type = "public-key", response = new { clientDataJSON = client, attestationObject = "AA" } });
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
    public DateTimeOffset Now = DateTimeOffset.UtcNow; // Cookie自体の期限は実時刻で判定される。進めるのは行の期限確認のため。
    public override DateTimeOffset GetUtcNow() => Now;
    public long Unix => Now.ToUnixTimeSeconds();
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

sealed class Harness : IAsyncDisposable
{
    public string Dir = "", Origin = "";
    public int Port;
    public WebApplication App = null!;
    public readonly FakeClock Clock = new();
    public readonly RecordingMail Mail = new();
    public readonly FixedPasskeys Passkeys = new();
    public readonly CaptureLogs Logs = new();
    public string CertHash = "";

    public static async Task<Harness> StartAsync(Action<JoinOptions>? options = null, MailMode mail = MailMode.Recording)
    {
        var h = new Harness { Dir = Path.Combine(Path.GetTempPath(), "sem-join-checks-" + Guid.NewGuid().ToString("N")) };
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
        builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite("Data Source=" + Path.Combine(h.Dir, "join.db")));
        builder.Services.AddSemNativeAuthentication(new AuthenticationSettings(h.Origin, Path.Combine(h.Dir, "keys")));
        builder.Services.Configure<JoinOptions>(o => { o.StartPermitLimit = 100000; o.ActionPermitLimit = 100000; options?.Invoke(o); });
        builder.Services.AddSingleton<TimeProvider>(h.Clock);
        if (mail == MailMode.Recording) builder.Services.AddSingleton<ISemEmailSender>(h.Mail);
        else if (mail == MailMode.Disabled) builder.Services.AddSemMail(null);
        builder.Services.AddScoped<IPasskeyEnrollment>(_ => h.Passkeys); // 検査ホストだけ固定結果へ差し替える
        h.App = builder.Build();
        using (var scope = h.App.Services.CreateScope())
            await SqliteStorageInitializer.InitializeAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        h.App.UseSemNativeAuthentication();
        h.App.MapSemNativeAuthentication();
        h.App.MapGet("/test/csrf", (HttpContext c, IAntiforgery a) => Results.Json(new { token = a.GetAndStoreTokens(c).RequestToken }));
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

    public async Task<string> SeedInvite(string token, int limit = 1, int uses = 0, long? expires = null, bool disabled = false, long? revokedAt = null)
    {
        var id = Guid.NewGuid().ToString();
        await Db(async d =>
        {
            d.Invitations.Add(new Invitation { Id = id, TokenHash = AuthenticationSession.Hash(token), OwnerId = "owner", IssuerId = "owner", Limit = limit, Uses = uses, Created = Clock.Unix, Expires = expires ?? Clock.Unix + 86400, Disabled = disabled, RevokedAt = revokedAt });
            await d.SaveChangesAsync();
        });
        return id;
    }

    public Client NewClient() => new(this);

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
    public async Task<string> Csrf()
    {
        if (csrf is not null) return csrf;
        using var doc = JsonDocument.Parse(await Http.GetStringAsync("/test/csrf"));
        return csrf = doc.RootElement.GetProperty("token").GetString()!;
    }
    public async Task<Resp> Send(HttpMethod method, string path, string? body = null, string? origin = null, bool csrfHeader = true,
        string contentType = "application/json", bool sendOrigin = true)
    {
        using var request = new HttpRequestMessage(method, path);
        if (sendOrigin) request.Headers.TryAddWithoutValidation("Origin", origin ?? h.Origin);
        if (csrfHeader) request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", await Csrf());
        if (body is not null) request.Content = new StringContent(body, new UTF8Encoding(false), contentType);
        var response = await Http.SendAsync(request);
        return new Resp(response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }
    public Task<Resp> Post(string path, object body) => Send(HttpMethod.Post, path, JsonSerializer.Serialize(body));
    public Task<Resp> Get(string path) => Send(HttpMethod.Get, path, sendOrigin: false, csrfHeader: false);
}

static class T
{
    public const string Sentinel = "join-sentinel-9f3a";
    public static string Email(string tag) => $"{Sentinel}-{tag}@example.invalid";
    public static string Hash(string v) => AuthenticationSession.Hash(v);
}
