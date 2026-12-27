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
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sem.Web.Runtime.PushDelivery;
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

/// <summary>合成データだけの一時SQLite＋loopback HTTPSホスト。製品の MapSemNativeAuthentication／MapSemEventList（一覧・作成）／MapSemEventDetail／MapSemEventOverview をそのまま通す。</summary>
sealed class Harness : IAsyncDisposable
{
    public string Dir = "", Origin = "";
    public int Port;
    public WebApplication App = null!;
    public readonly FakeClock Clock = new();
    public readonly CaptureLogs Logs = new();
    public string CertHash = "";
    /// <summary>サービス全体のPush配信が有効か（VAPID設定あり）。既定は無効（送信器は <see cref="DisabledPushSender"/>）。true にすると以降の任意通知はPushを受け付ける。</summary>
    public bool PushConfigured;
    public string DbPath => Path.Combine(Dir, "event-admin.db");

    public static async Task<Harness> StartAsync(Action<EventAdminOptions>? options = null, bool productReadLimit = false, Action<IServiceCollection>? services = null)
    {
        var h = new Harness { Dir = Path.Combine(Path.GetTempPath(), "sem-event-admin-checks-" + Guid.NewGuid().ToString("N")) };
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
        // 読取用の流量制限（製品は固定窓180/分・AddSemEventReads）。多数の読取を行う検査のため既定では同じ政策名の緩い制限に置き換え、productReadLimit のときだけ製品の制限を使う。
        if (productReadLimit) builder.Services.AddSemEventReads();
        else builder.Services.AddRateLimiter(o => o.AddPolicy(EventDetailEndpoints.ReadPolicy, c =>
            System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 1_000_000, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })));
        services?.Invoke(builder.Services);
        builder.Services.TryAddScoped<IPushSender>(_ => h.PushConfigured ? new AcceptingPushSender() : new DisabledPushSender());
        builder.Services.AddSemProfileEdit(); // 製品と同じ登録経路（イベント作成もここから登録される）
        builder.Services.Configure<EventAdminOptions>(o => { o.IpPermitLimit = 100000; o.CreateUserPermitLimit = 100000; o.EditorUserPermitLimit = 100000; o.OverviewSaveUserPermitLimit = 100000; o.PhaseSaveUserPermitLimit = 100000; o.PartPresetSaveUserPermitLimit = 100000; o.TimetableSaveUserPermitLimit = 100000; o.QuestionSaveUserPermitLimit = 100000; o.AnswerListUserPermitLimit = 100000;o.ProfileQuestionSaveUserPermitLimit = 100000; o.AdminAssignUserPermitLimit = 100000; o.AdminCandidateUserPermitLimit = 100000; o.ProxySearchUserPermitLimit = 100000; o.ProxySubjectUserPermitLimit = 100000; o.TimetableImportUserPermitLimit = 100000; o.AdminRoleUserPermitLimit = 100000; o.SiteSettingsUserPermitLimit = 100000; o.MailTemplateSaveUserPermitLimit = 100000; o.ThemeSaveUserPermitLimit = 100000; o.InvitationRequestUserPermitLimit = 100000; o.InvitationDecisionUserPermitLimit = 100000; o.InvitationDirectUserPermitLimit = 100000; o.InvitationRevokeUserPermitLimit = 100000; o.InvitationLinkUserPermitLimit = 100000; o.PushServiceReadUserPermitLimit = 100000; o.BackupScheduleUserPermitLimit = 100000; o.BackupManualUserPermitLimit = 100000; o.EventSnapshotReadUserPermitLimit = 100000; o.EventSnapshotManualUserPermitLimit = 100000; o.EventRollbackPreviewUserPermitLimit = 100000; o.EventRollbackReauthUserPermitLimit = 100000; o.EventRollbackRunUserPermitLimit = 100000; options?.Invoke(o); });
        h.App = builder.Build();
        using (var scope = h.App.Services.CreateScope())
            await SqliteStorageInitializer.InitializeAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        h.App.UseSemNativeAuthentication();
        h.App.MapSemNativeAuthentication();
        h.App.MapSemEventList();
        h.App.MapSemEventDetail();
        h.App.MapSemEventOverview();
        h.App.MapSemInvitationAdministration(); // 管理者の招待一覧（応答に秘密値が出ないことの検査に使う）
        h.App.MapSemMessages(); // 受信箱の読取（招待通知がMessageReader経由で宛先本人だけに読めることの検査に使う）
        h.App.MapSemNotifications(); // 通知設定の読取（管理ルールの rules[].version が保存と一致することの検査に使う）
        h.App.MapSemProfileEdit(); // 本人の回答保存（POST /api/ui/profile/text）。設問管理が本人の保存と干渉しないことの検査に使う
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

    public async Task<Seed> SeedUser(string tag, string displayName = "", bool admin = false)
    {
        var id = Guid.NewGuid().ToString(); var email = $"event-admin-{tag}@example.invalid";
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
    /// <summary>画像などのバイト列を送る（Content-Lengthつき）。<paramref name="body"/> が null なら本文なし（DELETE用）。</summary>
    public async Task<Resp> SendBytes(HttpMethod method, string path, byte[]? body, string contentType = "application/octet-stream", bool sendOrigin = true, bool csrfHeader = true)
    {
        using var request = new HttpRequestMessage(method, path);
        if (sendOrigin) request.Headers.TryAddWithoutValidation("Origin", h.Origin);
        if (csrfHeader) request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", await Csrf());
        if (body is not null) { request.Content = new ByteArrayContent(body); request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType); }
        var response = await Http.SendAsync(request);
        var headers = string.Join("\n", response.Headers.Concat(response.Content.Headers).Where(x => x.Key is not ("Date" or "Set-Cookie"))
            .OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + ":" + string.Join(",", x.Value)));
        return new Resp(response.StatusCode, await response.Content.ReadAsStringAsync(), headers);
    }
    public Task<Resp> Post(string path, object body) => Send(HttpMethod.Post, path, JsonSerializer.Serialize(body));
    public Task<Resp> Get(string path) => Send(HttpMethod.Get, path, sendOrigin: false, csrfHeader: false);
}

/// <summary>VAPID設定がある状態を表す偽の送信器（実Pushサービスへは接続しない。この検査ホストにはワーカーが無く、送信は呼ばれない）。</summary>
sealed class AcceptingPushSender : IPushSender
{
    public Task<PushSendResult> SendAsync(PushTarget target, CancellationToken cancellationToken) => Task.FromResult(new PushSendResult(PushSendOutcome.Accepted));
}
