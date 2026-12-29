using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sem.Web.Data;
namespace Sem.Authentication;

public static class AuthenticationPipeline
{
    public const string ProtectionApplicationName = "SEM.ExternalTest";
    public const string LoginPolicy = "sem-native-login";
    /// <summary>メールなしoptions（passkey-options）専用。csrf・login・メール指定optionsの区画（LoginPolicy）とは数えない。</summary>
    public const string DiscoverableLoginPolicy = "sem-native-login-discoverable";
    public const string JoinPolicy = "sem-join";
    public const string AccountPasskeyPolicy = "sem-account-passkey";
    public const string AccountEmailPolicy = "sem-account-email";
    public const string AdminRecoveryPolicy = "sem-admin-recovery";
    public const string RecoveryPolicy = "sem-recovery";
    public const string SetupPolicy = "sem-setup";
    public const string AdminMailSettingsPolicy = "sem-admin-mail-settings";
    public static IServiceCollection AddSemNativeAuthentication(this IServiceCollection services, AuthenticationSettings settings)
    {
        services.AddSingleton(settings);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<LoginAttemptStore>();
        services.AddSingleton<LoginDecoy>();
        services.AddOptions<DiscoverableLoginOptions>();
        // 招待登録。暗号検証は標準Identity（IdentityPasskeyEnrollment）が既定。検査用の固定実装は製品へ登録しない。
        services.AddOptions<JoinOptions>();
        services.AddSingleton<EnrollmentAttemptStore>();
        services.AddSingleton<JoinNoticeThrottle>();
        services.AddScoped<JoinService>();
        services.AddScoped<IPasskeyEnrollment, IdentityPasskeyEnrollment>();
        // アカウントのパスキー追加・削除。作成は上のIPasskeyEnrollment、assertionはIPasskeyReauthenticationの既定（標準Identity）を使う。
        services.AddOptions<PasskeyAdditionOptions>();
        services.AddSingleton<PasskeyAdditionResendThrottle>();
        services.AddSingleton<AccountPasskeyUserLimiter>();
        services.AddScoped<AccountPasskeyService>();
        services.AddScoped<IPasskeyReauthentication, IdentityPasskeyReauthentication>();
        // メールアドレス変更。assertionはIPasskeyReauthenticationの既定（標準Identity）を再利用する。調整値はPasskeyAdditionOptionsと共有しない。
        services.AddOptions<EmailChangeOptions>();
        services.AddScoped<EmailChangeService>();
        // 管理者が始めるパスキー復旧（WP05 PR①）。assertionはIPasskeyReauthenticationの既定（標準Identity）を再利用する。調整値は他フローと共有しない。
        services.AddOptions<PasskeyRecoveryOptions>();
        services.AddScoped<PasskeyRecoveryService>();
        // 本人が復旧を完了する側（WP05 PR②）。作成の暗号検証は上のIPasskeyEnrollment（既定は標準Identity）を再利用する。
        // ホスト運用者起点の緊急復旧（WP05 PR③b）の本人完了。復旧行の作成（HostPrepared）は運用者コマンド（Sem.Hosting）だけで、ここは発行済みトークンの消費だけ。
        services.AddOptions<HostEmergencyRecoveryOptions>();
        services.AddScoped<PasskeyRecoveryCompletionService>();
        // ホスト運用者が発行した確認トークンを消費するだけの特権初期設定（WP05 PR③a）。作成・発行は運用者コマンド（Sem.Hosting）だけで、ここには無い。
        services.AddOptions<PrivilegedSetupOptions>();
        services.AddScoped<PrivilegedSetupService>();
        // メール送信設定API（MAIL-SETTINGS-WEB-DESIGN 10章③）。全体管理者だけ・再認証はIPasskeyReauthenticationの既定（標準Identity）を再利用する。
        // テスト送信の接続先の検査用差し込み口は製品では登録しない（tests だけ）。調整値は他フローと共有しない。
        services.AddOptions<MailSettingsOptions>();
        services.AddSingleton<MailSettingsLimiter>();
        services.AddScoped<MailSettingsService>();
        // 対象に束縛するパスキー再認証（T57 PR③a。EVENT-ROLLBACK-EXECUTE-DESIGN 3.4）。assertionはIPasskeyReauthenticationの既定（標準Identity）を再利用する。保存は EmailTickets（接頭辞 arq:）。調整値は他フローと共有しない。
        services.AddOptions<BoundActionReauthenticationOptions>();
        services.AddScoped<BoundActionReauthentication>();
        services.AddDataProtection().SetApplicationName(ProtectionApplicationName)
            .PersistKeysToFileSystem(new DirectoryInfo(settings.KeysDirectory));
        services.Configure<ForwardedHeadersOptions>(o => TrustedProxyList.Apply(o, settings));
        services.AddAuthentication(o => {
            o.DefaultScheme = IdentityConstants.ApplicationScheme;
            o.DefaultSignInScheme = IdentityConstants.ExternalScheme;
        }).AddIdentityCookies();
        // 登録用の限定セッション。既定スキーム（Application）ではないため、業務APIの認証には現れない。
        services.AddAuthentication().AddCookie(ApplicationJoinEndpoints.EnrollmentScheme, _ => { });
        services.AddOptions<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(ApplicationJoinEndpoints.EnrollmentScheme)
            .Configure<IOptions<JoinOptions>>((o, join) => ApplicationJoinEndpoints.ConfigureEnrollmentCookie(o, join.Value));
        // 復旧用の限定セッション（メール確認後の短時間だけ）。これも既定スキームではなく、業務API・/api/auth/sessionには現れない。
        services.AddAuthentication().AddCookie(PasskeyRecoveryCompletionEndpoints.RecoveryScheme, _ => { });
        services.AddOptions<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(PasskeyRecoveryCompletionEndpoints.RecoveryScheme)
            .Configure<IOptions<PasskeyRecoveryOptions>>((o, recovery) => PasskeyRecoveryCompletionEndpoints.ConfigureRecoveryCookie(o, recovery.Value));
        // 特権初期設定の限定セッション（確認後の短時間だけ）。これも既定スキームではない。
        services.AddAuthentication().AddCookie(PrivilegedSetupEndpoints.SetupScheme, _ => { });
        services.AddOptions<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(PrivilegedSetupEndpoints.SetupScheme)
            .Configure<IOptions<PrivilegedSetupOptions>>((o, setup) => PrivilegedSetupEndpoints.ConfigureSetupCookie(o, setup.Value));
        services.AddIdentityCore<ApplicationUser>(o => {
            o.SignIn.RequireConfirmedAccount = true;
            o.User.RequireUniqueEmail = true;
            o.Stores.SchemaVersion = IdentitySchemaVersions.Version3;
        }).AddEntityFrameworkStores<ApplicationDbContext>().AddSignInManager()
          .AddDefaultTokenProviders().AddUserConfirmation<ActiveUserConfirmation>();
        services.Configure<IdentityPasskeyOptions>(o => {
            o.ServerDomain = settings.RelyingPartyId;
            o.UserVerificationRequirement = "required";
            // 新規に作る鍵は常にdiscoverable（メールなしログインのため）。招待登録・パスキー追加・復旧・特権初期設定の
            // 全経路がこの標準設定を共有する。既存の鍵には影響しない。
            o.ResidentKeyRequirement = "required";
        });
        services.ConfigureApplicationCookie(o => {
            o.Cookie.Name = "__Host-SEM-Auth";
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.HttpOnly = true; o.Cookie.Path = "/"; o.Cookie.SameSite = SameSiteMode.Lax;
            o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
            o.Events.OnValidatePrincipal = async c => {
                var db = c.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
                var options = c.HttpContext.RequestServices.GetRequiredService<IOptions<IdentityOptions>>().Value;
                if (c.Principal is null || !await AuthenticationSession.ValidAsync(db, c.Principal, options, c.HttpContext.RequestAborted)) {
                    c.RejectPrincipal();
                    await c.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
                    return;
                }
                await SecurityStampValidator.ValidatePrincipalAsync(c);
            };
        });
        services.AddOptions<SecurityStampValidatorOptions>().Configure<IOptions<IdentityOptions>>((o, identity) =>
            o.OnRefreshingPrincipal = c => {
                AuthenticationSession.PreserveBinding(c.CurrentPrincipal, c.NewPrincipal, identity.Value);
                return Task.CompletedTask;
            });
        services.AddAntiforgery(o => {
            o.HeaderName = "X-CSRF-TOKEN"; o.Cookie.Name = "__Host-SEM-CSRF";
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always; o.Cookie.HttpOnly = true; o.Cookie.Path = "/";
        });
        services.AddRateLimiter(o => {
            o.RejectionStatusCode = 429;
            o.AddPolicy(LoginPolicy, c => RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions {
                PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
            }));
            // メールなしoptionsは誰でも発行できるため、IP別で厳しめにし、LoginPolicyの枠を食い合わない（値は仮決定）。
            o.AddPolicy(DiscoverableLoginPolicy, c => {
                var discoverable = c.RequestServices.GetRequiredService<IOptions<DiscoverableLoginOptions>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|login-discoverable", _ => new FixedWindowRateLimiterOptions {
                    PermitLimit = discoverable.IpPermitLimit, Window = discoverable.Window, QueueLimit = 0
                });
            });
            // 招待登録はIP別。startだけ厳しく（メール送信を伴う）、他は通常の操作回数。
            o.AddPolicy(JoinPolicy, c => {
                var join = c.RequestServices.GetRequiredService<IOptions<JoinOptions>>().Value;
                var ip = c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var start = c.Request.Path.Value?.EndsWith("/start", StringComparison.Ordinal) == true;
                return RateLimitPartition.GetFixedWindowLimiter(ip + (start ? "|join-start" : "|join"), _ => new FixedWindowRateLimiterOptions {
                    PermitLimit = start ? join.StartPermitLimit : join.ActionPermitLimit,
                    Window = start ? join.StartWindow : join.ActionWindow, QueueLimit = 0
                });
            });
            // アカウントのパスキー操作はIP別（ユーザー別は認証後にAccountPasskeyEndpoints内で数える。ミドルウェアは認証より前に評価されるため）。
            o.AddPolicy(AccountPasskeyPolicy, c => {
                var passkeys = c.RequestServices.GetRequiredService<IOptions<PasskeyAdditionOptions>>().Value;
                var ip = c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(ip + "|account-passkey", _ => new FixedWindowRateLimiterOptions {
                    PermitLimit = passkeys.IpPermitLimit, Window = passkeys.Window, QueueLimit = 0
                });
            });
            // メールアドレス変更もIP別（ユーザー別は認証後にEmailChangeEndpoints内で数える）。
            o.AddPolicy(AccountEmailPolicy, c => {
                var email = c.RequestServices.GetRequiredService<IOptions<EmailChangeOptions>>().Value;
                var ip = c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(ip + "|account-email", _ => new FixedWindowRateLimiterOptions {
                    PermitLimit = email.IpPermitLimit, Window = email.Window, QueueLimit = 0
                });
            });
            // 管理者の復旧操作もIP別（ユーザー別は認証後にPasskeyRecoveryEndpoints内で数える）。
            o.AddPolicy(AdminRecoveryPolicy, c => {
                var recovery = c.RequestServices.GetRequiredService<IOptions<PasskeyRecoveryOptions>>().Value;
                var ip = c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(ip + "|admin-recovery", _ => new FixedWindowRateLimiterOptions {
                    PermitLimit = recovery.IpPermitLimit, Window = recovery.Window, QueueLimit = 0
                });
            });
            // 本人側の復旧API。IP別（復旧操作別は限定Cookieの確認後にPasskeyRecoveryCompletionEndpoints内で数える）。
            o.AddPolicy(RecoveryPolicy, c => {
                var recovery = c.RequestServices.GetRequiredService<IOptions<PasskeyRecoveryOptions>>().Value;
                var ip = c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(ip + "|recovery", _ => new FixedWindowRateLimiterOptions {
                    PermitLimit = recovery.SelfIpPermitLimit, Window = recovery.Window, QueueLimit = 0
                });
            });
            // 特権初期設定の公開API。IP別（特権アカウント別は限定Cookieの確認後にPrivilegedSetupEndpoints内で数える）。
            o.AddPolicy(SetupPolicy, c => {
                var setup = c.RequestServices.GetRequiredService<IOptions<PrivilegedSetupOptions>>().Value;
                var ip = c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(ip + "|setup", _ => new FixedWindowRateLimiterOptions {
                    PermitLimit = setup.IpPermitLimit, Window = setup.Window, QueueLimit = 0
                });
            });
            // メール送信設定API。IP別（利用者別・テスト送信の回数は認証後にMailSettingsEndpoints内で数える）。
            o.AddPolicy(AdminMailSettingsPolicy, c => {
                var mail = c.RequestServices.GetRequiredService<IOptions<MailSettingsOptions>>().Value;
                var ip = c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(ip + "|admin-mail-settings", _ => new FixedWindowRateLimiterOptions {
                    PermitLimit = mail.IpPermitLimit, Window = mail.Window, QueueLimit = 0
                });
            });
        });
        services.AddAuthorization();
        return services;
    }
    public static IApplicationBuilder UseSemNativeAuthentication(this IApplicationBuilder app)
    {
        app.UseForwardedHeaders();
        app.Use(async (c, next) => {
            c.Response.Headers.CacheControl = "no-store";
            c.Response.Headers.Pragma = "no-cache";
            c.Response.Headers["Referrer-Policy"] = "no-referrer";
            c.Response.Headers["X-Content-Type-Options"] = "nosniff";
            // sem-cdの内部稼働確認（bridge IPへの平文HTTP）用に、固定JSONだけを返す2パスのGET／HEADに限りHTTPS・Host検査を免除する。他は全て下の厳密検査。
            if (IsPlainHttpHealthProbe(c.Request)) { await next(); return; }
            var settings = c.RequestServices.GetRequiredService<AuthenticationSettings>();
            // プロキシ未指定時に転送ヘッダーを信頼しない。実効Hostとportも検証。
            if (!c.Request.IsHttps || !string.Equals("https://" + c.Request.Host.ToUriComponent(), settings.PublicOrigin, StringComparison.OrdinalIgnoreCase)) {
                c.Response.StatusCode = 400; return;
            }
            await next();
        });
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        return app;
    }
    // /health/live・/health/ready の完全一致（大文字小文字・末尾スラッシュ・PathBase付きは対象外）かつGET／HEADだけ。ルーティングと同じRequest.Pathで比較する。
    internal static bool IsPlainHttpHealthProbe(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) && !request.PathBase.HasValue
        && (string.Equals(request.Path.Value, "/health/live", StringComparison.Ordinal) || string.Equals(request.Path.Value, "/health/ready", StringComparison.Ordinal));
    public static IEndpointRouteBuilder MapSemNativeAuthentication(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/auth/csrf", (HttpContext c, IAntiforgery csrf) => {
            if (c.Request.QueryString.HasValue) return Results.BadRequest();
            return Results.Json(new {token = csrf.GetAndStoreTokens(c).RequestToken});
        }).RequireRateLimiting(LoginPolicy);
        // 具体的なルートが {action} より優先される。メールなしoptionsだけ別の流量区画。
        endpoints.Map("/api/auth/" + ApplicationLoginEndpoints.DiscoverableAction, async (HttpContext c, UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signin, IAntiforgery csrf, AuthenticationSettings settings) => {
            try { await ApplicationLoginEndpoints.Handle(c, users, signin, csrf, settings, ApplicationLoginEndpoints.DiscoverableAction); }
            catch (Exception error) when (error is ValidationException or JsonException or AntiforgeryValidationException or UnauthorizedAccessException) {
                c.Response.StatusCode = error is UnauthorizedAccessException ? 401 : 400;
                await c.Response.WriteAsJsonAsync(new {error="ログインできませんでした。ページを再読み込みしてお試しください。"}, c.RequestAborted);
            }
        }).RequireRateLimiting(DiscoverableLoginPolicy);
        endpoints.Map("/api/auth/{action}", async (HttpContext c, UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signin, IAntiforgery csrf, AuthenticationSettings settings) => {
            try { await ApplicationLoginEndpoints.Handle(c, users, signin, csrf, settings); }
            catch (Exception error) when (error is ValidationException or JsonException or AntiforgeryValidationException or UnauthorizedAccessException) {
                c.Response.StatusCode = error is UnauthorizedAccessException ? 401 : 400;
                await c.Response.WriteAsJsonAsync(new {error="ログインできませんでした。ページを再読み込みしてお試しください。"}, c.RequestAborted);
            }
        }).RequireRateLimiting(LoginPolicy);
        endpoints.Map("/api/join/{action}", async (HttpContext c, IAntiforgery csrf, AuthenticationSettings settings) => {
            try { await ApplicationJoinEndpoints.Handle(c, settings, csrf); }
            catch (Exception error) when (error is ValidationException or JsonException or AntiforgeryValidationException) {
                c.Response.StatusCode = 400;
                // ValidationExceptionの文言は固定文だけ（入力値を含めない）。
                await c.Response.WriteAsJsonAsync(new {error = error is ValidationException ? error.Message : "入力を確認し、ページを再読み込みしてお試しください。"}, c.RequestAborted);
            }
        }).RequireRateLimiting(JoinPolicy);
        endpoints.Map("/api/account/passkeys/{action}", async (HttpContext c, IAntiforgery csrf, AuthenticationSettings settings) => {
            try { await AccountPasskeyEndpoints.Handle(c, settings, csrf); }
            catch (Exception error) when (error is ValidationException or JsonException or AntiforgeryValidationException) {
                c.Response.StatusCode = 400;
                // ValidationExceptionの文言は固定文だけ（入力値を含めない）。
                await c.Response.WriteAsJsonAsync(new {error = error is ValidationException ? error.Message : "入力を確認し、ページを再読み込みしてお試しください。"}, c.RequestAborted);
            }
        }).RequireRateLimiting(AccountPasskeyPolicy);
        endpoints.Map("/api/account/email/{action}", async (HttpContext c, IAntiforgery csrf, AuthenticationSettings settings) => {
            try { await EmailChangeEndpoints.Handle(c, settings, csrf); }
            catch (Exception error) when (error is ValidationException or JsonException or AntiforgeryValidationException) {
                c.Response.StatusCode = 400;
                // ValidationExceptionの文言は固定文だけ（入力値を含めない）。
                await c.Response.WriteAsJsonAsync(new {error = error is ValidationException ? error.Message : "入力を確認し、ページを再読み込みしてお試しください。"}, c.RequestAborted);
            }
        }).RequireRateLimiting(AccountEmailPolicy);
        endpoints.Map("/api/admin/recovery/{action}", async (HttpContext c, IAntiforgery csrf, AuthenticationSettings settings) => {
            try { await PasskeyRecoveryEndpoints.Handle(c, settings, csrf); }
            catch (Exception error) when (error is ValidationException or JsonException or AntiforgeryValidationException) {
                c.Response.StatusCode = 400;
                // ValidationExceptionの文言は固定文だけ（入力値を含めない）。
                await c.Response.WriteAsJsonAsync(new {error = error is ValidationException ? error.Message : "入力を確認し、ページを再読み込みしてお試しください。"}, c.RequestAborted);
            }
        }).RequireRateLimiting(AdminRecoveryPolicy);
        // 本人が復旧を完了する側（WP05 PR②）。限定Cookie（SEM.Recovery）だけを見る。ログインCookieは発行しない。
        endpoints.Map("/api/recovery/{action}", async (HttpContext c, IAntiforgery csrf, AuthenticationSettings settings) => {
            try { await PasskeyRecoveryCompletionEndpoints.Handle(c, settings, csrf); }
            catch (Exception error) when (error is ValidationException or JsonException or AntiforgeryValidationException) {
                c.Response.StatusCode = 400;
                // ValidationExceptionの文言は固定文だけ（入力値を含めない）。
                await c.Response.WriteAsJsonAsync(new {error = error is ValidationException ? error.Message : "入力を確認し、ページを再読み込みしてお試しください。"}, c.RequestAborted);
            }
        }).RequireRateLimiting(RecoveryPolicy);
        // ホスト運用者が発行した確認トークンを消費するだけの特権初期設定（WP05 PR③a）。status・confirm・passkey-options・completeだけ。作成・発行の経路ではない。
        endpoints.Map("/api/setup/{action}", async (HttpContext c, IAntiforgery csrf, AuthenticationSettings settings) => {
            try { await PrivilegedSetupEndpoints.Handle(c, settings, csrf); }
            catch (Exception error) when (error is ValidationException or JsonException or AntiforgeryValidationException) {
                c.Response.StatusCode = 400;
                // ValidationExceptionの文言は固定文だけ（入力値を含めない）。
                await c.Response.WriteAsJsonAsync(new {error = error is ValidationException ? error.Message : "入力を確認し、ページを再読み込みしてお試しください。"}, c.RequestAborted);
            }
        }).RequireRateLimiting(SetupPolicy);
        // メール送信設定（MAIL-SETTINGS-WEB-DESIGN 10章③）。全体管理者だけ（他は404）・候補保存／切替／巻き戻しは再認証（UV）必須。
        endpoints.Map(MailSettingsEndpoints.Route, async (HttpContext c, IAntiforgery csrf, AuthenticationSettings settings) => {
            try { await MailSettingsEndpoints.Handle(c, settings, csrf); }
            catch (Exception error) when (error is ValidationException or JsonException or AntiforgeryValidationException) {
                c.Response.StatusCode = 400;
                // ValidationExceptionの文言は固定文だけ（入力値を含めない）。
                await c.Response.WriteAsJsonAsync(new {error = error is ValidationException ? error.Message : "入力を確認し、ページを再読み込みしてお試しください。"}, c.RequestAborted);
            }
        }).RequireRateLimiting(AdminMailSettingsPolicy);
        endpoints.MapGet("/api/auth/session", async (HttpContext c, ApplicationDbContext db, IOptions<IdentityOptions> options) => {
            if (c.Request.QueryString.HasValue) return Results.BadRequest();
            if (!await AuthenticationSession.ValidAsync(db, c.User, options.Value, c.RequestAborted)) return Results.Unauthorized();
            var id = AuthenticationSession.SingleClaim(c.User, options.Value.ClaimsIdentity.UserIdClaimType)!;
            return Results.Json(await db.Users.AsNoTracking().Where(u => u.Id == id)
                .Select(u => new {u.Id, u.DisplayName, u.IsAdmin, ManagesEvents = db.EventAdmins.Any(a => a.UserId == u.Id)}).SingleAsync(c.RequestAborted));
        });
        return endpoints;
    }
    sealed class ActiveUserConfirmation : IUserConfirmation<ApplicationUser>
    {
        public Task<bool> IsConfirmedAsync(UserManager<ApplicationUser> manager, ApplicationUser user) => Task.FromResult(user.Enabled && user.EmailConfirmed);
    }
}
