using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Data;
using Sem.Web.Runtime;

// 保留時の Web（PR⑤）の検査用の部品と合成ホスト。合成の一時ディレクトリ・合成DB・合成鍵だけを扱い、実DB・鍵・volumeには触れない。
// `Sem.Hosting.Checks.dll --migration-web-host <mode>`（SEM_MIGRATION_STARTUP_DIRECTORY に合成の一時ディレクトリ）を scripts/migration-web-browser.cjs が起動する。
// layout：前版まで適用した合成DB＋合成鍵・起動時保全先・バックアップ先に合成の利用者（全体管理者・特権管理者・一般）を入れ、
//   それぞれのログインCookie（製品と同じ鍵・同じ Identity のCookie形式）を cookies.json（0600）へ書いて終わる。
// host：製品と同じメンテナンスホスト（MaintenanceHost.cs・MaintenanceAdmin.cs を同じソースでコンパイル）を製品の台帳（全件 manual）で起動する（信頼プロキシ 127.0.0.1）。
//   ディレクトリに auth-unsafe があれば、最後の1件を authSafe=false にした台帳でコードの経路を有効にする（管理者の画面からコードで進む検査）。
//   検査側の合図（ディレクトリ内のファイル）で、適用前バックアップの直後に待つ（hold-backup）・検証で失敗する（fail-verify）。成功したら同じプロセス・同じURLで最小の通常ホストへ進む。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static class MigrationWebHost
{
    const string Marker = "sem-migration-web-synthetic-v1";
    public const string Origin = "https://localhost:19876";
    static readonly UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static async Task<int> RunAsync(string mode, string[] args)
    {
        var directory = Environment.GetEnvironmentVariable("SEM_MIGRATION_STARTUP_DIRECTORY") ?? throw new InvalidOperationException("合成領域を指定してください");
        if (!Path.IsPathFullyQualified(directory)) throw new InvalidOperationException("絶対パスの合成領域だけを指定してください");
        var data = Path.Combine(directory, "data");
        var product = new ProductSettings(Path.Combine(data, "sem.sqlite"), Path.Combine(directory, "startup"), new AuthenticationSettings(Origin, Path.Combine(data, "keys"), [IPAddress.Loopback]));
        var backup = new BackupSettings(Path.Combine(directory, "backup"));
        if (mode == "layout") {
            if (Directory.Exists(directory)) throw new InvalidOperationException("新規の合成領域だけを指定してください");
            foreach (var d in new[] { directory, data, product.Authentication.KeysDirectory, product.BackupDirectory, backup.Directory }) Directory.CreateDirectory(d, Dir700);
            File.WriteAllText(Path.Combine(directory, "synthetic-migration-web.marker"), Marker);
            await SeedAsync(product);
            var now = DateTimeOffset.UtcNow;
            var cookies = new Dictionary<string, string> {
                ["admin"] = Mint(product.Authentication.KeysDirectory, "synthetic-admin", "synthetic-admin-stamp", "session-admin", now),
                ["privileged"] = Mint(product.Authentication.KeysDirectory, "synthetic-privileged", "synthetic-privileged-stamp", "session-privileged", now),
                ["general"] = Mint(product.Authentication.KeysDirectory, "synthetic-general", "synthetic-general-stamp", "session-general", now),
            };
            var file = Path.Combine(directory, "cookies.json");
            using (var output = new FileStream(file, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
                JsonSerializer.Serialize(output, cookies);
            return 0;
        }
        if (mode != "host") throw new InvalidOperationException("未知の検査モード");
        if (!File.Exists(Path.Combine(directory, "synthetic-migration-web.marker")) || File.ReadAllText(Path.Combine(directory, "synthetic-migration-web.marker")) != Marker)
            throw new InvalidOperationException("明示作成済みの合成領域だけを指定してください");
        var authUnsafe = File.Exists(Path.Combine(directory, "auth-unsafe"));
        var embedded = MigrationLedger.LoadEmbedded().Migrations;
        var startup = new MigrationStartup(product, backup, new MigrationApplierOptions(RefuseRoot: false)) {
            LedgerOverride = authUnsafe ? new MigrationLedger(embedded.Select((m, i) => i == embedded.Count - 1 ? m with { AuthSafe = false } : m).ToList()) : null,
            StageHook = async stage => {
                if (stage == "backup") {
                    for (var n = 0; n < 600 && File.Exists(Path.Combine(directory, "hold-backup")); n++) await Task.Delay(100);
                }
                if (stage == "verify" && File.Exists(Path.Combine(directory, "fail-verify"))) throw new InvalidOperationException("synthetic failure");
            },
        };
        if (!await MaintenanceHost.RunStartupAsync(args, startup, p => new { schema = 1, application = "SEM", channel = "development", probe = p }, Console.Error, maintenanceCode: authUnsafe)) return Environment.ExitCode;
        var builder = WebApplication.CreateBuilder(args); builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapGet("/health/live", () => Results.Json(new { status = "live" }));
        app.MapGet("/health/ready", () => Results.Json(new { status = "fixture-normal" }));
        app.MapGet("/", () => Results.Content("<!doctype html><html lang=\"ja\"><head><meta charset=\"utf-8\"><title>通常 — SEM</title></head><body><h1>通常の画面（合成）</h1></body></html>", "text/html; charset=utf-8"));
        await app.RunAsync();
        return 0;
    }

    // 前版まで適用した合成DBに、全体管理者・特権管理者・一般の合成利用者を入れる。
    static async Task SeedAsync(ProductSettings product)
    {
        var services = new ServiceCollection(); services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(product.Database, SqliteOpenMode.ReadWriteCreate)));
        services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
        await using (var provider = services.BuildServiceProvider()) {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var known = db.Database.GetMigrations().ToArray();
            await db.GetService<IMigrator>().MigrateAsync(known[^2]);
            db.Users.Add(new() { Id = "synthetic-admin", UserName = "admin@example.invalid", Email = "admin@example.invalid", EmailConfirmed = true, SecurityStamp = "synthetic-admin-stamp", DisplayName = "合成管理者", Enabled = true, IsAdmin = true });
            db.Users.Add(new() { Id = "synthetic-privileged", UserName = "privileged@example.invalid", Email = "privileged@example.invalid", EmailConfirmed = true, SecurityStamp = "synthetic-privileged-stamp", DisplayName = "合成特権", Enabled = true, Bootstrap = true });
            db.Users.Add(new() { Id = "synthetic-general", UserName = "general@example.invalid", Email = "general@example.invalid", EmailConfirmed = true, SecurityStamp = "synthetic-general-stamp", DisplayName = "合成一般", Enabled = true });
            await db.SaveChangesAsync();
        }
        var keys = new ServiceCollection();
        keys.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(product.Authentication.KeysDirectory));
        using (var sp = keys.BuildServiceProvider()) sp.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture").Protect("synthetic-only");
        SqliteConnection.ClearAllPools();
    }

    /// <summary>
    /// 合成の利用者のログインCookie（<c>__Host-SEM-Auth</c> の値）を、製品と同じ鍵リング・同じスキーム名（Identity.Application）の Cookie 認証の
    /// チケット形式で作る。クレームは Identity の既定の種類（利用者ID・SecurityStamp）と製品のセッションクレーム（ログイン時と同じ形）。
    /// </summary>
    public static string Mint(string keysDirectory, string userId, string stamp, string session, DateTimeOffset now, TimeSpan? life = null)
    {
        var services = new ServiceCollection(); services.AddLogging();
        services.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(keysDirectory)).DisableAutomaticKeyGeneration();
        services.AddAuthentication().AddCookie(IdentityConstants.ApplicationScheme);
        using var sp = services.BuildServiceProvider();
        var options = sp.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        var claims = new IdentityOptions().ClaimsIdentity;
        var identity = new ClaimsIdentity(IdentityConstants.ApplicationScheme, claims.UserNameClaimType, claims.RoleClaimType);
        identity.AddClaim(new(claims.UserIdClaimType, userId));
        identity.AddClaim(new(claims.SecurityStampClaimType, stamp));
        identity.AddClaim(new(AuthenticationSession.SessionClaim, session));
        var properties = new AuthenticationProperties { IssuedUtc = now, ExpiresUtc = now + (life ?? TimeSpan.FromHours(2)) };
        return options.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(identity), properties, IdentityConstants.ApplicationScheme));
    }
}
