using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// サービス設定を、自動バックアップ（<c>settings-*</c>）の時点へ戻す手順（全体管理者だけ。権限は呼び出し側で確認済み）。
/// 実行は、①保管を探して整合（印・チェックサム・形式）を確認 → ②<b>戻す前の今の状態</b>を保管（同じ内容なら作らない。作れなければ戻さない＝戻す操作を取り消せるようにするため）→
/// ③1つのトランザクションで適用（<see cref="ServiceSettingsRestorer"/>）→ ④自動バックアップの合図と監査（結果の固定語と件数だけ。設定の値・名前は書かない）。
/// 試算（<c>dryRun</c>）は①と③の件数だけで、何も書かない（トランザクションを取り消す）。
/// </summary>
public sealed class ServiceSettingsRestoreService(IServiceProvider services, TimeProvider clock, ApplicationDbContext db)
{
    public const string AuditAction = "ServiceSettingsRestored", AuditEntity = "service-settings";

    public async Task<ServiceSettingsRestoreResult> RunAsync(AccountPasskeySession session, string id, bool dryRun, CancellationToken ct)
    {
        if (services.GetService<BackupSettings>() is not { } backup || services.GetService<ProductSettings>() is not { } product || !OperatingSystem.IsLinux())
            return new("disabled", []);
        var (content, migrations, stage) = await Task.Run(() => ServiceSettingsRestorer.Load(backup.Directory, id), ct);
        if (content is null || migrations is null) return new(stage, []);
        var now = clock.GetUtcNow();
        if (!dryRun)
        {
            var safety = await WriterFor(product, backup).RunAsync(ct);
            if (safety.Stage is not ("ok" or "unchanged")) return new(safety.Stage == "busy" ? "busy" : "backup", []);
        }
        var result = await Task.Run(() => ServiceSettingsRestorer.Apply(product.Database, content, migrations, session.UserId, now, dryRun), ct);
        if (dryRun || result.Stage != "ok") return result;
        services.GetService<ServiceSettingsBackupTrigger>()?.Notify(); // 戻した後の状態も保管する（同じ内容なら作られない）
        try
        {
            var restoredState = AuditState.Build(("戻した時点のバックアップ", id), ("戻した項目数", result.Total));
            db.Audits.Add(new Audit { Id = "ssr:" + Guid.NewGuid().ToString("N"), ActorId = session.UserId, Action = AuditAction, EntityId = AuditEntity, At = now.ToUnixTimeSeconds(), Detail = result.Total + "件", AfterState = restoredState });
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception e) when (e is Microsoft.EntityFrameworkCore.DbUpdateException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) { } // 戻した結果は変えない（記録の失敗の詳細は出さない）
        finally { db.ChangeTracker.Clear(); }
        return result;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    static ServiceSettingsBackupWriter WriterFor(ProductSettings product, BackupSettings backup) => new(product, backup);
}
