namespace Sem.Hosting;

public static partial class HostOperator
{
    /// <summary>
    /// 復元 第1段階（<c>restore-backup --list</c>／<c>--check &lt;名前&gt;</c>／<c>--confirm &lt;名前&gt;</c>）。引数の解釈と結果→固定語の対応だけを持つ（処理は<see cref="BackupRestorer"/>）。
    /// <c>--confirm</c>が無ければ何も書き換えない。出力は固定語・名前・件数・段階名だけで、パス・環境変数の値・例外本文・利用者情報を出さない。
    /// 終了コード：0=成功、1=拒否・失敗（確定前の失敗は退避から巻き戻し済み。<c>rollback=incomplete</c>のときは人の判断を待つ）、2=復元は確定したが後片付けが未完。
    /// </summary>
    static async Task<int> RestoreBackupAsync(ProductSettings product, Func<string, string?> env, string[] args, TextWriter output, TextWriter error, HostOperatorEnvironment? hooks, CancellationToken ct)
    {
        int Rejected(string reason) { error.WriteLine("SEM_HOST_OPERATOR_REJECTED reason=" + reason); return 1; }
        if (!TryParseRestore(args, out var mode, out var name)) return Rejected("usage");
        BackupSettings? backup;
        try { backup = BackupSettings.Load(env, product); }
        catch (InvalidOperationException) { return Rejected("configuration"); }
        return await RestoreBackupCoreAsync(product, backup, mode, name, output, error, hooks, ct);
    }

    internal static async Task<int> RestoreBackupCoreAsync(ProductSettings product, BackupSettings? backup, string mode, string name, TextWriter output, TextWriter error, HostOperatorEnvironment? hooks, CancellationToken ct)
    {
        int Rejected(string reason) { error.WriteLine("SEM_HOST_OPERATOR_REJECTED reason=" + reason); return 1; }
        if (backup is null) return Rejected("backup-not-configured"); // 保存先が明示されていない配置では復元しない
        if (!OperatingSystem.IsLinux()) return Rejected("unsupported-platform");
        var command = "command=" + RestoreBackupCommand;
        var restoreHooks = hooks?.RestoreBackup;
        switch (mode)
        {
            case "list":
            {
                var r = BackupRestorer.List(product, backup, restoreHooks);
                if (r.Outcome == RestoreOutcome.Rejected) return Rejected(r.Reason!);
                output.WriteLine($"SEM_HOST_OPERATOR_OK {command} mode=list result=listed count={r.Items!.Count} unverified={r.Unverified}");
                foreach (var item in r.Items) output.WriteLine($"SEM_RESTORE_BACKUP_ITEM name={item.Name} kind={item.Kind} created={item.CreatedAtUtc} migrations={item.Migrations}");
                return 0;
            }
            case "check":
            {
                var r = await BackupRestorer.CheckAsync(product, backup, name, restoreHooks, ct);
                if (r.Outcome == RestoreOutcome.Rejected) return Rejected(r.Reason!);
                output.WriteLine($"SEM_HOST_OPERATOR_OK {command} mode=check result=restorable name={r.Name} kind={r.Kind} migrations={r.Migrations} files={r.Files}");
                return 0;
            }
            default:
            {
                var r = await BackupRestorer.ConfirmAsync(product, backup, name, restoreHooks, hooks?.Clock, ct);
                switch (r.Outcome)
                {
                    case RestoreOutcome.Rejected:
                        return Rejected(r.Reason!);
                    case RestoreOutcome.Failed:
                        error.WriteLine($"SEM_HOST_OPERATOR_FAILED {command} stage={r.Stage}" + (r.Reason is null ? "" : " detail=" + r.Reason) +
                            $" rollback={(r.RollbackComplete ? "complete" : "incomplete")}" + (r.PreRestore is null ? "" : " preRestore=" + r.PreRestore) + (r.Work is null ? "" : " work=" + r.Work));
                        return 1;
                    case RestoreOutcome.Partial: // 復元は確定済み。作業領域の後片付けだけが未完。
                        error.WriteLine($"SEM_HOST_OPERATOR_PARTIAL {command} result=restored name={r.Name} preRestore={r.PreRestore} cleanup=incomplete work={r.Work} next=remove-work-directory");
                        return 2;
                    default:
                        output.WriteLine($"SEM_HOST_OPERATOR_OK {command} mode=confirm result=restored name={r.Name} preRestore={r.PreRestore} snapshot={r.SnapshotId} sessions=revoked users={r.Users} deliveries=suppressed count={r.Suppressed}");
                        // バックアップ以降の変更は消えている。戻ってしまう安全情報と時刻設定を、復元後の確認事項として必ず示す。
                        output.WriteLine($"SEM_HOST_OPERATOR_NOTICE {command} reverted=revoked-sessions,permissions,passkeys,invitations,backup-schedule next=review");
                        if (r.Erased > 0) output.WriteLine($"SEM_HOST_OPERATOR_NOTICE {command} deleted-accounts=reapplied count={r.Erased}");
                        return 0;
                }
            }
        }
    }

    // 未知・重複・値欠落の引数は拒否する。名前は出力へ反映しない（形式の検査は処理側）。--list・--check・--confirm はちょうど1つ。
    static bool TryParseRestore(string[] args, out string mode, out string name)
    {
        mode = ""; name = "";
        if (args.Length == 1 && args[0] == "--list") { mode = "list"; return true; }
        if (args.Length == 2 && args[0] is "--check" or "--confirm" && !args[1].StartsWith("--", StringComparison.Ordinal)) { mode = args[0] == "--check" ? "check" : "confirm"; name = args[1]; return true; }
        return false;
    }
}
