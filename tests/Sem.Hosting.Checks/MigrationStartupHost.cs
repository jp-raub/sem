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
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Data;
using Sem.Web.Runtime;

// migration起動統合（PR③）の集中検査（scripts/migration-startup-browser.cjs）用の合成ホスト。`Sem.Hosting.Checks.dll --migration-startup-host <mode>`
// （SEM_MIGRATION_STARTUP_DIRECTORY に合成の一時ディレクトリ）で動き、通常の検査は走らせない。合成の一時ディレクトリだけを扱い、実DB・鍵・volumeには触れない。
// prior|full|downgrade：合成配置（前版まで／最新まで適用した合成DB＋合成鍵・起動時保全先・バックアップ先。downgrade は最新に
//   既知一覧より新しい合成の履歴行を1つ足す＝新しいイメージで適用済みのDB）を新規ディレクトリへ作って終わる。
// auto-host：製品と同じ MaintenanceHost（Runtime/MaintenanceHost.cs を同じソースでコンパイル）を、合成の台帳（最後の1件だけ auto）で起動する。
//   適用中の表示を観測できるよう、適用前バックアップの直前で検査側の合図（ディレクトリ内の release-apply）を待つ。成功したら同じプロセス・同じURLで最小の通常ホストへ進む。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static class MigrationStartupHost
{
    const string Marker = "sem-migration-startup-synthetic-v1";
    static readonly UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static async Task<int> RunAsync(string mode, string[] args)
    {
        var directory = Environment.GetEnvironmentVariable("SEM_MIGRATION_STARTUP_DIRECTORY") ?? throw new InvalidOperationException("合成領域を指定してください");
        if (!Path.IsPathFullyQualified(directory)) throw new InvalidOperationException("絶対パスの合成領域だけを指定してください");
        var data = Path.Combine(directory, "data");
        var product = new ProductSettings(Path.Combine(data, "sem.sqlite"), Path.Combine(directory, "startup"), new AuthenticationSettings("https://localhost:19876", Path.Combine(data, "keys"), []));
        var backup = new BackupSettings(Path.Combine(directory, "backup"));
        if (mode is "prior" or "full" or "downgrade") {
            if (Directory.Exists(directory)) throw new InvalidOperationException("新規の合成領域だけを指定してください");
            foreach (var d in new[] { directory, data, product.Authentication.KeysDirectory, product.BackupDirectory, backup.Directory }) Directory.CreateDirectory(d, Dir700);
            File.WriteAllText(Path.Combine(directory, "synthetic-migration.marker"), Marker);
            await SeedAsync(product, mode == "prior");
            if (mode == "downgrade") {
                using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = product.Database, Pooling = false }.ToString()); c.Open();
                using var cmd = c.CreateCommand(); cmd.CommandText = "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('29991231000000_SyntheticFuture', '10.0.0');"; cmd.ExecuteNonQuery();
            }
            return 0;
        }
        if (mode != "auto-host") throw new InvalidOperationException("未知の検査モード");
        if (!File.Exists(Path.Combine(directory, "synthetic-migration.marker")) || File.ReadAllText(Path.Combine(directory, "synthetic-migration.marker")) != Marker)
            throw new InvalidOperationException("明示作成済みの合成領域だけを指定してください");
        var ledger = MigrationLedger.LoadEmbedded();
        var synthetic = new MigrationLedger(ledger.Migrations.Select((m, i) => i == ledger.Migrations.Count - 1 ? m with { Class = "auto" } : m).ToList());
        var startup = new MigrationStartup(product, backup, new MigrationApplierOptions(RefuseRoot: false)) {
            LedgerOverride = synthetic,
            StageHook = async stage => {
                if (stage != "backup") return;
                var release = Path.Combine(directory, "release-apply");
                for (var n = 0; n < 600 && !File.Exists(release); n++) await Task.Delay(100);
            },
        };
        if (!await MaintenanceHost.RunStartupAsync(args, startup, p => new { schema = 1, application = "SEM", channel = "development", probe = p }, Console.Error)) return Environment.ExitCode;
        // 通常起動の代わりの最小ホスト（同じURLへ再び待ち受けられることを確かめる）。
        var builder = WebApplication.CreateBuilder(args); builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapGet("/health/live", () => Results.Json(new { status = "live" }));
        app.MapGet("/health/ready", () => Results.Json(new { status = "fixture-normal" }));
        await app.RunAsync();
        return 0;
    }

    static async Task SeedAsync(ProductSettings product, bool prior)
    {
        var services = new ServiceCollection(); services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(product.Database, SqliteOpenMode.ReadWriteCreate)));
        services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
        await using (var provider = services.BuildServiceProvider()) {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var known = db.Database.GetMigrations().ToArray();
            await db.GetService<IMigrator>().MigrateAsync(prior ? known[^2] : null);
            db.Users.Add(new() { Id = "synthetic-user", UserName = "synthetic@example.invalid", Email = "synthetic@example.invalid", EmailConfirmed = true, SecurityStamp = "synthetic-stamp", DisplayName = "合成管理者", Enabled = true, IsAdmin = true });
            await db.SaveChangesAsync();
        }
        var keys = new ServiceCollection();
        keys.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(product.Authentication.KeysDirectory));
        using (var sp = keys.BuildServiceProvider()) sp.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture").Protect("synthetic-only");
        SqliteConnection.ClearAllPools();
    }
}
