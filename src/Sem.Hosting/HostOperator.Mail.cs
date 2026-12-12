using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Data;
namespace Sem.Hosting;

public static partial class HostOperator
{
    // 運用者コマンド（setup-privileged・緊急復旧）のメール設定の読み先（MAIL-SETTINGS-WEB-DESIGN 6章・10章②）：
    // 製品と同じく「DBの有効設定→無ければ環境変数 SEM_MAIL_*」。どちらも無ければ従来どおり mail-not-configured で拒否する。

    // ストレージを開く前の確認（保全スナップショットを作らない）。環境変数があれば従来どおり。無ければDBの状態表だけを読み取り専用で見る。
    // DB無し・表無し（未適用migration）・読めない＝有効設定なし（従来どおり mail-not-configured）。値は読まず、出力もしない。
    internal static async Task<bool> MailMaybeConfiguredAsync(ProductSettings product, CancellationToken ct)
    {
        if (product.Mail is not null) return true;
        if (!File.Exists(product.Database)) return false;
        try
        {
            await using var connection = new SqliteConnection(ProductStorage.ConnectionString(product.Database, SqliteOpenMode.ReadOnly));
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM \"MailSettingsState\" WHERE \"Id\" = 1 AND \"ActiveRevisionId\" IS NOT NULL";
            return await command.ExecuteScalarAsync(ct) is not null;
        }
        catch (SqliteException) { return false; }
    }

    // ストレージを開いた後の送信器。製品と同じ鍵リング（アプリ名・保存先。鍵は作らない）とDBで ConfiguredEmailSender を作る。
    internal static ServiceProvider OperatorMailServices(ProductSettings product)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(product.Database)));
        services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
        services.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName)
            .PersistKeysToFileSystem(new DirectoryInfo(product.Authentication.KeysDirectory)).DisableAutomaticKeyGeneration();
        return services.BuildServiceProvider();
    }

    // DBの有効設定と環境変数の両方があればDBを使い、固定語を1行だけ出す（値は出さない）。検査の差し込み口は解決済みの送信器を受け取って差し替える。
    internal static async Task<ISemEmailSender> OperatorMailAsync(ServiceProvider services, ProductSettings product, HostOperatorEnvironment? hooks, TextWriter error, CancellationToken ct)
    {
        var configured = new ConfiguredEmailSender(services, product.Mail);
        if (product.Mail is not null && await configured.DatabaseActiveAsync(ct)) error.WriteLine(ConfiguredEmailSender.EnvironmentIgnoredNotice);
        return hooks?.MailFactory?.Invoke(configured) ?? configured;
    }
}
