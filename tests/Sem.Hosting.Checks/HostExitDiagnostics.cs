// 初期化待ちホストが起動の途中で終了したとき、原因を追える固定語だけを返す（SEM_SETUP_* ／ SEM_PRODUCT_STARTUP_REJECTED の行・タスクの状態・例外の型）。
// コード・トークン・パスは含めない（コードの行 SEM_SETUP_CODE は出さない）。
static class HostExitDiagnostics
{
    public static string Describe(Task<bool> task, StringWriter err)
    {
        var state = task.IsFaulted ? "faulted:" + task.Exception!.GetBaseException().GetType().Name
            : task.IsCanceled ? "canceled"
            : "result=" + task.Result + " exitCode=" + Environment.ExitCode;
        var lines = err.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x.StartsWith("SEM_SETUP_", StringComparison.Ordinal) && !x.StartsWith("SEM_SETUP_CODE", StringComparison.Ordinal) || x == "SEM_PRODUCT_STARTUP_REJECTED"
                || x.Contains("address already in use", StringComparison.OrdinalIgnoreCase) || x.Contains("Failed to bind", StringComparison.OrdinalIgnoreCase))
            .TakeLast(6);
        return state + "; " + string.Join(" | ", lines);
    }
}
