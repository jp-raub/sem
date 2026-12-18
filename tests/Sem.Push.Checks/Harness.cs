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

sealed record Resp(HttpStatusCode Status, string Body, string Headers = "")
{
    public int Code => (int)Status;
    public JsonElement Json() => JsonDocument.Parse(Body).RootElement;
}

sealed record Seed(string Id, string Tag);

/// <summary>合成データだけの一時SQLite＋loopback HTTPSホスト。製品の MapSemNativeAuthentication／MapSemEventList（一覧・作成。MapSemPush を含む）をそのまま通す。</summary>
sealed class Harness : IAsyncDisposable
{
    public string Dir = "", Origin = "";
    public int Port;
    public WebApplication App = null!;
    public readonly FakeClock Clock = new();
    public readonly CaptureLogs Logs = new();
    public string CertHash = "";
    public string DbPath => Path.Combine(Dir, "push.db");

    public static async Task<Harness> StartAsync(Action<EventAdminOptions>? options = null, string? vapidKey = null, bool productReadLimit = false, Sem.Web.Runtime.PushDelivery.IPushSender? sender = null)
    {
        var h = new Harness { Dir = Path.Combine(Path.GetTempPath(), "sem-push-checks-" + Guid.NewGuid().ToString("N")) };
        Directory.CreateDirectory(h.Dir);
        // 製品の ContentRoot/ProductUI と同じ相対位置へ、リポジトリの push-worker.js を置く（/push-worker の配信検査用。製品はビルド時に ProductUI をコピーする）。
        var source = WorkerSource();
        Directory.CreateDirectory(Path.Combine(h.Dir, "ProductUI"));
        File.Copy(source, Path.Combine(h.Dir, "ProductUI", "push-worker.js"));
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
        if (sender is not null) builder.Services.AddSingleton(sender); // 端末別テスト送信（T71 PR-T3a）の偽の送信器。実Pushへは送らない
        builder.Configuration["SEM_PUSH_VAPID_PUBLIC_KEY"] = vapidKey; // 合成の公開鍵（実行ごとに生成）。null＝未設定（環境変数も隠す）
        // 読取用の流量制限（製品は固定窓180/分・AddSemEventReads）。多数の読取を行う検査のため既定では同じ政策名の緩い制限に置き換え、productReadLimit のときだけ製品の制限を使う。
        if (productReadLimit) builder.Services.AddSemEventReads();
        else builder.Services.AddRateLimiter(o => o.AddPolicy(EventDetailEndpoints.ReadPolicy, c =>
            System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 1_000_000, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })));
        builder.Services.AddSemProfileEdit(); // 製品と同じ登録経路（イベント作成もここから登録される）
        builder.Services.Configure<EventAdminOptions>(o => { o.PushUnregisterUserPermitLimit = 100000; o.PushReleaseUserPermitLimit = 100000; }); // WP24 PR②（以降の Configure が上書きできるよう先に置く）
        builder.Services.Configure<EventAdminOptions>(o => { o.IpPermitLimit = 100000; o.CreateUserPermitLimit = 100000; o.EditorUserPermitLimit = 100000; o.OverviewSaveUserPermitLimit = 100000; o.PhaseSaveUserPermitLimit = 100000; o.PartPresetSaveUserPermitLimit = 100000; o.TimetableSaveUserPermitLimit = 100000; o.QuestionSaveUserPermitLimit = 100000; o.ProfileQuestionSaveUserPermitLimit = 100000; o.AdminAssignUserPermitLimit = 100000; o.AdminCandidateUserPermitLimit = 100000; o.TimetableImportUserPermitLimit = 100000; o.AdminRoleUserPermitLimit = 100000; o.SiteSettingsUserPermitLimit = 100000; o.MailTemplateSaveUserPermitLimit = 100000; o.ThemeSaveUserPermitLimit = 100000; o.InvitationRequestUserPermitLimit = 100000; o.InvitationDecisionUserPermitLimit = 100000; o.InvitationDirectUserPermitLimit = 100000; o.InvitationRevokeUserPermitLimit = 100000; o.InvitationLinkUserPermitLimit = 100000; o.PushRegisterUserPermitLimit = 100000; o.PushStatusUserPermitLimit = 100000; options?.Invoke(o); });
        h.App = builder.Build();
        using (var scope = h.App.Services.CreateScope())
            await SqliteStorageInitializer.InitializeAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        h.App.UseSemNativeAuthentication();
        h.App.MapSemNativeAuthentication();
        h.App.MapSemEventList();
        h.App.MapSemNotifications(); // 通知の読取（開始通知の保存結果と可視判定の確認用。製品と同じ登録）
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

    public static string WorkerSource()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Sem.Web", "ProductUI", "push-worker.js");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("push-worker.js が見つかりません");
    }

    public async Task<T> Db<T>(Func<ApplicationDbContext, Task<T>> body)
    {
        using var scope = App.Services.CreateScope();
        return await body(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }
    public Task Db(Func<ApplicationDbContext, Task> body) => Db<int>(async d => { await body(d); return 0; });

    public async Task<Seed> SeedUser(string tag, string displayName = "", bool admin = false)
    {
        var id = Guid.NewGuid().ToString(); var email = $"push-{tag}@example.invalid";
        await Db(async d =>
        {
            d.Users.Add(new ApplicationUser
            {
                Id = id, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(),
                EmailConfirmed = true, Enabled = true, IsAdmin = admin, DisplayName = displayName.Length == 0 ? "合成 " + tag : displayName,
                SecurityStamp = Guid.NewGuid().ToString("N"), ConcurrencyStamp = Guid.NewGuid().ToString("N")
            });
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
    // 並列送信の最初の1回で /test/csrf が同時に何本も走ると、サーバーが別々のCookieトークンを発行し、Cookieは最後の1つだけが残る。
    // 先に取ったリクエストトークンはCookieと対にならず、AntiforgeryValidationException（製品の応答は400 body）になる。取得は直列にして1回だけにする。
    readonly SemaphoreSlim csrfGate = new(1, 1);
    public async Task<string> Csrf()
    {
        if (csrf is not null) return csrf;
        await csrfGate.WaitAsync();
        try
        {
            if (csrf is not null) return csrf;
            using var doc = JsonDocument.Parse(await Http.GetStringAsync("/test/csrf"));
            return csrf = doc.RootElement.GetProperty("token").GetString()!;
        }
        finally { csrfGate.Release(); }
    }
    public async Task<Resp> Send(HttpMethod method, string path, string? body = null, string? origin = null, bool csrfHeader = true,
        string contentType = "application/json", bool sendOrigin = true, string? csrfOverride = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (sendOrigin) request.Headers.TryAddWithoutValidation("Origin", origin ?? h.Origin);
        if (csrfHeader) request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrfOverride ?? await Csrf());
        if (body is not null) request.Content = new StringContent(body, new UTF8Encoding(false), contentType);
        var response = await Http.SendAsync(request);
        // 応答ヘッダー（Date・Set-Cookie 以外）を並べた文字列。404の同一性（本文・ヘッダー）の検査に使う。
        var headers = string.Join("\n", response.Headers.Concat(response.Content.Headers).Where(x => x.Key is not ("Date" or "Set-Cookie"))
            .OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + ":" + string.Join(",", x.Value)));
        return new Resp(response.StatusCode, await response.Content.ReadAsStringAsync(), headers);
    }
    public Task<Resp> Post(string path, object body) => Send(HttpMethod.Post, path, JsonSerializer.Serialize(body));
    public Task<Resp> Get(string path) => Send(HttpMethod.Get, path, sendOrigin: false, csrfHeader: false);
}
