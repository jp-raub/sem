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
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Data;

// 検査用の固定結果（assertion）。本人の鍵だけを許可したoptionsを作り、発行したchallengeだけを成功にする。製品assemblyには含めない。
sealed class FixedReauth(Harness h) : IPasskeyReauthentication
{
    readonly ConcurrentDictionary<string, string> issued = new();
    public bool NotUserVerified, WrongUser;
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
        if (!issued.TryGetValue(Cred.Challenge(credentialJson), out var userId)) return Task.FromResult(new PasskeyReauthenticationResult(false, null, false, null));
        return Task.FromResult(new PasskeyReauthenticationResult(true, WrongUser ? "someone-else" : userId, !NotUserVerified, Encoding.UTF8.GetBytes(id)));
    }
}

static class Cred
{
    public static string Assertion(string optionsJson, string id)
    {
        using var o = JsonDocument.Parse(optionsJson);
        var challenge = o.RootElement.GetProperty("challenge").GetString()!;
        var client = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "webauthn.get", challenge, origin = "https://localhost" })));
        return JsonSerializer.Serialize(new { id, rawId = id, type = "public-key", response = new { clientDataJSON = client, authenticatorData = "AA", signature = "AA" } });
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

sealed record Seed(string Id, string Email, string Tag)
{
    public string Key => $"cred-{Tag}-1";
}

/// <summary>
/// 合成認証ホスト（一時SQLite・使い捨て鍵・自己署名のloopback HTTPS）＋偽SMTP（loopback）。実DB・実鍵・実SMTP・実メールには触れない。
/// テスト送信の接続先は検査用の差し込み口（MailProbeOverride：internal・testsだけが登録）で、ホスト名の解決を合成の表へ写し、ループバックだけを許す。
/// 送信器は製品と同じ ConfiguredEmailSender（DBの有効設定→送信のたびにEpochを確認）を、平文の偽SMTPへ向けて使う。
/// </summary>
sealed class Harness : IAsyncDisposable
{
    public string Dir = "", Origin = "";
    public int Port;
    public WebApplication App = null!;
    public readonly FakeClock Clock = new();
    public FixedReauth Reauth = null!;
    public readonly CaptureLogs Logs = new();
    public string CertHash = "";
    public MailProbeOverride Probe = null!;
    public ConfiguredEmailSender Sender = null!;
    /// <summary>同じ偽SMTPへ向けた送信器を、環境変数の設定つきで作る（実配置に SEM_MAIL_* が残っている状態の検査用）。</summary>
    public Func<MailSettings?, ConfiguredEmailSender> Make = null!;
    /// <summary>合成のホスト名→アドレス。表に無い名前は解決できない（外部DNSへ出さない）。</summary>
    public readonly ConcurrentDictionary<string, IPAddress[]> Names = new();
    /// <summary>改訂のポート（587／465／2525）→ 偽SMTPのポート。</summary>
    public readonly ConcurrentDictionary<int, int> Ports = new();
    public int Resolutions;
    /// <summary>環境変数 SEM_MAIL_* の設定の模擬（10章⑥。合成値だけ）。true の間、状態APIは environmentConfigured を返す。</summary>
    public volatile bool EnvironmentConfigured;

    public static async Task<Harness> StartAsync(Action<MailSettingsOptions>? options = null)
    {
        var h = new Harness { Dir = Path.Combine(Path.GetTempPath(), "sem-mail-settings-checks-" + Guid.NewGuid().ToString("N")) };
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
        Task<IPAddress[]> Resolve(string host, CancellationToken _)
        {
            Interlocked.Increment(ref h.Resolutions);
            return h.Names.TryGetValue(host, out var a) ? Task.FromResult(a) : throw new SocketException((int)SocketError.HostNotFound);
        }
        int Map(int port) => h.Ports.TryGetValue(port, out var p) ? p : 1; // 未登録は到達しないポート
        h.Probe = new MailProbeOverride { AllowLoopback = true, Security = MailKit.Security.SecureSocketOptions.None, PortMap = Map, Resolve = Resolve };

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = h.Dir });
        builder.Logging.ClearProviders(); builder.Logging.SetMinimumLevel(LogLevel.Trace); builder.Logging.AddProvider(h.Logs);
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, h.Port, l => l.UseHttps(certificate)));
        builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite("Data Source=" + Path.Combine(h.Dir, "mail-settings.db")));
        builder.Services.AddSemNativeAuthentication(new AuthenticationSettings(h.Origin, Path.Combine(h.Dir, "keys")));
        builder.Services.Configure<MailSettingsOptions>(o => { o.IpPermitLimit = 100000; o.UserPermitLimit = 100000; o.TestSendUserLimit = 100000; o.TestSendIpLimit = 100000; o.VerifyUserLimit = 100000; o.TestSendTimeout = TimeSpan.FromSeconds(15); /* 並列実行のCPU負荷で5秒を超え得るため製品の既定（15秒）にする。応答なしの検査は個別に2秒へ絞る */ options?.Invoke(o); });
        builder.Services.AddSingleton<TimeProvider>(h.Clock);
        builder.Services.AddTransient(typeof(MailSettings), _ => h.EnvironmentConfigured ? new MailSettings("env-smtp.example.invalid", 587, MailSecurity.StartTls, "env-sender@example.invalid", null, null) : null!);
        // 検査ホストだけの差し込み口（製品は登録しない）。
        builder.Services.AddSingleton(h.Probe);
        builder.Services.AddSingleton<ISemEmailSender>(sp =>
        {
            h.Make = e => new ConfiguredEmailSender(sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<IDataProtectionProvider>(), e,
                new MailTransportOverride(MailKit.Security.SecureSocketOptions.None, TimeSpan.FromSeconds(15), PortMap: Map,
                    Connect: (host, port, ct) => MailEndpointGuard.ConnectAsync(host, port, Resolve, h.Probe.AllowLoopback, ct)));
            return h.Sender = h.Make(null);
        });
        builder.Services.AddScoped<IPasskeyReauthentication>(_ => h.Reauth);
        h.App = builder.Build();
        using (var scope = h.App.Services.CreateScope())
            await SqliteStorageInitializer.InitializeAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        h.App.Services.GetRequiredService<ISemEmailSender>();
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
        // 検査専用: 登録用Cookie（限定セッション）だけを持つ状態を作る。
        h.App.MapGet("/test/enrollment-cookie/{userId}", async (HttpContext c, string userId) =>
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, userId), new Claim(ApplicationJoinEndpoints.NonceClaim, "n"), new Claim(ApplicationJoinEndpoints.StampClaim, "s")], ApplicationJoinEndpoints.EnrollmentScheme));
            await c.SignInAsync(ApplicationJoinEndpoints.EnrollmentScheme, principal);
            return Results.Ok();
        });
        await h.App.StartAsync();
        return h;
    }

    public MailSettingsOptions Options => App.Services.GetRequiredService<IOptions<MailSettingsOptions>>().Value;

    public async Task<T> Db<T>(Func<ApplicationDbContext, Task<T>> body)
    {
        using var scope = App.Services.CreateScope();
        return await body(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }
    public Task Db(Func<ApplicationDbContext, Task> body) => Db<int>(async d => { await body(d); return 0; });

    public Task<string[]> KeyCredentialIds(string userId) =>
        Db(async d => (await d.UserPasskeys.AsNoTracking().Where(p => p.UserId == userId).Select(p => p.CredentialId).ToListAsync()).Select(WebEncoders.Base64UrlEncode).ToArray());

    /// <summary>有効・メール確認済みの合成ユーザー（鍵1本）。</summary>
    public async Task<Seed> SeedUser(string tag, bool admin, bool bootstrap = false)
    {
        var id = Guid.NewGuid().ToString(); var email = T.Email(tag);
        await Db(async d =>
        {
            d.Users.Add(new ApplicationUser
            {
                Id = id, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(),
                EmailConfirmed = true, Enabled = true, IsAdmin = admin, Bootstrap = bootstrap, DisplayName = "合成 " + tag,
                SecurityStamp = Guid.NewGuid().ToString("N"), ConcurrencyStamp = Guid.NewGuid().ToString("N")
            });
            await d.SaveChangesAsync();
        });
        var seed = new Seed(id, email, tag);
        using var scope = App.Services.CreateScope();
        var store = (IUserPasskeyStore<ApplicationUser>)scope.ServiceProvider.GetRequiredService<IUserStore<ApplicationUser>>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var info = new UserPasskeyInfo(Encoding.UTF8.GetBytes(seed.Key), [1, 2, 3], Clock.Now, 0, [], true, true, false, [], []) { Name = "鍵1" };
        await store.AddOrUpdatePasskeyAsync(new ApplicationUser { Id = id }, info, default);
        await db.SaveChangesAsync();
        return seed;
    }

    public async Task<Client> Login(Seed user)
    {
        var c = NewClient();
        var r = await c.Get($"/test/login/{user.Id}");
        if (r.Code != 200) throw new Exception("検査失敗: ログイン準備 " + r.Code);
        c.ResetCsrf();
        return c;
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
    public string? Str(string name) => Json().TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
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
    public void ResetCsrf() => csrf = null;
    public async Task<string> Csrf()
    {
        if (csrf is not null) return csrf;
        using var doc = JsonDocument.Parse(await Http.GetStringAsync("/test/csrf"));
        return csrf = doc.RootElement.GetProperty("token").GetString()!;
    }
    public async Task<Resp> Send(HttpMethod method, string path, string? body = null, string? origin = null, bool csrfHeader = true, bool sendOrigin = true)
    {
        using var request = new HttpRequestMessage(method, path);
        if (sendOrigin) request.Headers.TryAddWithoutValidation("Origin", origin ?? h.Origin);
        if (csrfHeader) request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", await Csrf());
        if (body is not null) request.Content = new StringContent(body, new UTF8Encoding(false), "application/json");
        var response = await Http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        T.Bodies.Add(text);
        return new Resp(response.StatusCode, text, response);
    }
    public Task<Resp> Post(string action, object body) => Send(HttpMethod.Post, T.Base + action, JsonSerializer.Serialize(body));
    public Task<Resp> Get(string path) => Send(HttpMethod.Get, path, sendOrigin: false, csrfHeader: false);
    public Task<Resp> State() => Get(T.Base + "state");
}

static class T
{
    public const string Sentinel = "mailsettings-sentinel-8c1e";
    public const string Base = "/api/admin/mail-settings/";
    public static readonly ConcurrentBag<string> Bodies = new();
    public static string Email(string tag) => $"{Sentinel}-{tag}@example.invalid";
    public static string ApproveOf(string message) => Regex.Match(message, @"approve=([A-Za-z0-9_\-]{43})").Groups[1].Value;
    public static string RevisionOf(string message) => Regex.Match(message, @"revision=([0-9a-f\-]{36})").Groups[1].Value;
}
