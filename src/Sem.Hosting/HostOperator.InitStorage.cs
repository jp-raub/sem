namespace Sem.Hosting;

public static partial class HostOperator
{
    /// <summary>
    /// 新規インストールの初期化（<c>init-storage --confirm</c>。前提検査だけなら<c>--check</c>）。引数の解釈と結果→固定語の対応だけを持つ（処理は<see cref="ProductStorageInitializer"/>）。
    /// 出力は固定語・件数・スナップショットID・段階名だけで、パス・環境変数の値・例外本文を出さない。
    /// </summary>
    static async Task<int> InitStorageAsync(ProductSettings product, string[] args, TextWriter output, TextWriter error, HostOperatorEnvironment? hooks, CancellationToken ct)
    {
        int Rejected(string reason) { error.WriteLine("SEM_HOST_OPERATOR_REJECTED reason=" + reason); return 1; }
        bool confirm = false, check = false;
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "--confirm" when !confirm: confirm = true; break;
                case "--check" when !check: check = true; break;
                default: return Rejected("usage"); // 未知・重複・値付き引数（値は出力に出さない）
            }
        }
        if (confirm && check) return Rejected("usage");
        if (!confirm && !check) return Rejected("confirm-required");

        var result = await ProductStorageInitializer.InitializeAsync(product, hooks?.InitStorage, check, ct);
        var command = "command=" + InitStorageCommand;
        switch (result.Outcome)
        {
            case StorageInitOutcome.ReadyToInitialize:
                output.WriteLine($"SEM_HOST_OPERATOR_OK {command} result=ready-to-initialize");
                return 0;
            case StorageInitOutcome.Initialized:
                output.WriteLine($"SEM_HOST_OPERATOR_OK {command} result=initialized migrations={result.Migrations} keys=1 snapshot={result.SnapshotId}");
                return 0;
            case StorageInitOutcome.Rejected:
                return Rejected(result.Reason!);
            case StorageInitOutcome.Failed:
                error.WriteLine($"SEM_HOST_OPERATOR_FAILED {command} stage={result.Stage} rollback={(result.RollbackComplete ? "complete" : "incomplete")}");
                return 1;
            default: // Partial：配置は確定済み。事後検証または後片付けが失敗した。
                error.WriteLine($"SEM_HOST_OPERATOR_PARTIAL {command} result=initialized" + (result.VerifyFailed ? " verify=failed" : "") + (result.CleanupIncomplete ? " cleanup=incomplete" : "") + " next=check-startup");
                return 2;
        }
    }
}
