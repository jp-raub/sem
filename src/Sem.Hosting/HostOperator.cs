using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Data;
namespace Sem.Hosting;

/// <summary>検査用の差し込み口（時計・メール送信器・初期化の失敗注入）。製品の<c>Program.cs</c>は渡さない（既定は実時計と実SMTP）。
/// <c>MailFactory</c>は解決済みの送信器（DBの有効設定→環境変数の<see cref="ConfiguredEmailSender"/>）を受け取り、差し替えた送信器を返す。</summary>
public sealed record HostOperatorEnvironment(TimeProvider? Clock = null, Func<ISemEmailSender, ISemEmailSender>? MailFactory = null, StorageInitHooks? InitStorage = null, RestoreBackupHooks? RestoreBackup = null, ApplyMigrationsHooks? ApplyMigrations = null);

/// <summary>
/// ホスト運用者のコマンド（<c>--host-operator &lt;command&gt; …</c>。WP05 PR③a）。<b>Webホストへは決して進まない</b>（<c>Program.cs</c>は結果の終了コードで終わる）。
/// 認可は「アプリ停止＋DB・鍵のvolumeを操作できる権限」だけ（仮判断）：<see cref="ProductStorage.OpenAsync"/>は起動中のアプリが持つ<see cref="StorageLease"/>が取れないと失敗するため、
/// 運用者はまずアプリを止める。DBが無い・未適用migrationがある配置は拒否し、<b>このファイルはDBを新規作成する経路を持たない</b>。デモ配置（<see cref="ProductSettings.Load"/>がnull）では拒否。
/// 出力は固定のコード・ID・保全スナップショットのIDだけで、メール・トークン・パス・例外本文を出さない。
/// コマンドは<c>setup-privileged</c>（特権アカウントの初期設定。PR③a）、<c>emergency-recovery</c>（緊急復旧の準備。PR③b。<c>HostOperator.Emergency.cs</c>）、<c>init-storage</c>（新規インストールの初期化。<c>HostOperator.InitStorage.cs</c>）、<c>restore-backup</c>（バックアップからの復元 第1段階。<c>HostOperator.RestoreBackup.cs</c>。処理は<see cref="BackupRestorer"/>）、<c>apply-migrations</c>（既存DBへの migration の適用。<c>HostOperator.ApplyMigrations.cs</c>。処理は適用コア）。
/// DBを新規作成するのは<c>init-storage</c>だけ（空の配置のみ。処理は<see cref="ProductStorageInitializer"/>）で、他のコマンドはDB無しを拒否する。
/// 終了コード：0=成功、1=拒否・失敗（何も確定していない）、2=作成済みだが確認メールの送信に失敗（<c>--reissue</c>で再発行する）。
/// </summary>
public static partial class HostOperator
{
    public const string SetupCommand = "setup-privileged";
    public const string EmergencyCommand = "emergency-recovery";
    public const string InitStorageCommand = "init-storage";
    public const string RestoreBackupCommand = "restore-backup";
    public const string ApplyMigrationsCommand = "apply-migrations";

    public static async Task<int> RunAsync(string[] args, Func<string, string?> env, TextWriter output, TextWriter error,
        HostOperatorEnvironment? hooks = null, CancellationToken ct = default)
    {
        int Rejected(string reason) { error.WriteLine("SEM_HOST_OPERATOR_REJECTED reason=" + reason); return 1; }
        try
        {
            if (args.Length == 0 || args[0] is not (SetupCommand or EmergencyCommand or InitStorageCommand or RestoreBackupCommand or ApplyMigrationsCommand)) return Rejected("usage");
            ProductSettings? product;
            try { product = ProductSettings.Load(env); }
            catch (InvalidOperationException) { return Rejected("configuration"); }
            if (product is null) return Rejected("demo"); // デモ配置では動かない
            if (args[0] == InitStorageCommand) return await InitStorageAsync(product, args[1..], output, error, hooks, ct); // 新規インストールの初期化（メール設定は要らない）
            if (args[0] == RestoreBackupCommand) return await RestoreBackupAsync(product, env, args[1..], output, error, hooks, ct); // 復元 第1段階（メール設定は要らない）
            if (args[0] == ApplyMigrationsCommand) return await ApplyMigrationsAsync(product, env, args[1..], output, error, hooks, ct); // 既存DBへの migration の適用（メール設定は要らない）
            if (args[0] == EmergencyCommand) return await EmergencyAsync(product, args[1..], output, error, hooks, ct); // ホスト運用者限定の緊急復旧（PR③b）
            if (!TryParse(args[1..], out var email, out var name, out var confirm, out var reissue)) return Rejected("usage");
            if (!confirm) return Rejected("confirm-required");
            if (!JoinService.ValidEmail(email) || name.Length is < 1 or > 60 || name.Any(char.IsControl)) return Rejected("invalid-input");
            if (product.Mail is null && !await MailMaybeConfiguredAsync(product, ct)) return Rejected("mail-not-configured"); // 確認メールを送れない配置では作らない（DBの有効設定→環境変数。HostOperator.Mail.cs）
            email = email.ToLowerInvariant();

            ProductStorage storage;
            try { storage = await ProductStorage.OpenAsync(product, ct); }
            catch (InvalidOperationException) { return Rejected("storage-not-ready"); } // DB無し・未適用migration・アプリ起動中（lease）など。新規作成はしない
            using (storage)
            {
                var clock = hooks?.Clock ?? TimeProvider.System;
                PrivilegedSetupIssue issued;
                // モデルは製品ホストと同じIdentityスキーマ版（パスキー表を含む）で作る。
                var services = new ServiceCollection();
                services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(product.Database)));
                services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
                await using (var provider = services.BuildServiceProvider())
                {
                    await using var scope = provider.CreateAsyncScope();
                    issued = await new PrivilegedSetupOperator(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), clock, new PrivilegedSetupOptions()).IssueAsync(email, name, reissue, ct);
                }
                var reason = issued.Result switch
                {
                    PrivilegedSetupIssueResult.AlreadyInitialized => "already-initialized",
                    PrivilegedSetupIssueResult.AdminExists => "admin-exists",
                    PrivilegedSetupIssueResult.PendingExists => "pending-exists",
                    PrivilegedSetupIssueResult.NoPending => "no-pending",
                    PrivilegedSetupIssueResult.EmailInUse => "email-in-use",
                    PrivilegedSetupIssueResult.Inconsistent => "inconsistent-state",
                    _ => null
                };
                if (reason is not null) return Rejected(reason);
                if (issued.Result == PrivilegedSetupIssueResult.Failed || issued.Token is null || issued.UserId is null || issued.TicketId is null)
                {
                    error.WriteLine("SEM_HOST_OPERATOR_FAILED stage=transaction snapshot=" + storage.SnapshotId); return 1;
                }
                var created = issued.Result == PrivilegedSetupIssueResult.Created ? "created" : "reissued";
                // 送信はコミット後。リンクは設定済みOriginだけから作る（要求のHostは使わない）。失敗しても作成済みの状態は取り消さない。
                var sent = false;
                try
                {
                    await using var mailServices = OperatorMailServices(product);
                    var sender = await OperatorMailAsync(mailServices, product, hooks, error, ct);
                    var link = product.Authentication.PublicOrigin + "/#/account/setup?token=" + issued.Token;
                    sent = await sender.SendAsync(new OutgoingEmail(SemMessageId.For("privileged-setup", issued.TicketId), email, "SEM 初期設定のご案内", Body(link)), ct) == EmailSendOutcome.Accepted;
                }
                catch (Exception e) when (e is not OperationCanceledException) { sent = false; }
                if (!sent)
                {
                    error.WriteLine($"SEM_HOST_OPERATOR_PARTIAL command={SetupCommand} result={created} mail=failed userId={issued.UserId} snapshot={storage.SnapshotId} next=reissue");
                    return 2;
                }
                output.WriteLine($"SEM_HOST_OPERATOR_OK command={SetupCommand} result={created} mail=sent userId={issued.UserId} snapshot={storage.SnapshotId}");
                return 0;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            error.WriteLine("SEM_HOST_OPERATOR_FAILED stage=unexpected type=" + e.GetType().Name); // 例外の型名だけ。例外本文（メール・パス・トークン）は出さない
            return 1;
        }
    }

    // 未知・重複・値欠落の引数は拒否する。値は出力へ反映しない。
    static bool TryParse(string[] args, out string email, out string name, out bool confirm, out bool reissue)
    {
        string? e = null, n = null; confirm = false; reissue = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--email" when e is null && i + 1 < args.Length: e = args[++i].Trim(); break;
                case "--display-name" when n is null && i + 1 < args.Length: n = args[++i].Trim(); break;
                case "--confirm" when !confirm: confirm = true; break;
                case "--reissue" when !reissue: reissue = true; break;
                default: email = name = ""; return false;
            }
        }
        email = e ?? ""; name = n ?? "";
        return e is not null && n is not null;
    }

    static string Body(string link) =>
        "SEM の初期設定（最初の管理者の登録）をご案内します。\n\n次のリンクを開き、画面の案内に従ってメールアドレスの確認と最初のパスキーの登録を進めてください。\n" +
        link + "\n\nこのリンクは発行から1時間で無効になります。心当たりがない場合は、このメールを破棄してください。\n";
}
