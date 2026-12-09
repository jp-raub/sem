using System.Globalization;
namespace Sem.Hosting;

/// <summary>
/// 検査用の差し込み口（<c>apply-migrations</c>）。製品の<c>Program.cs</c>は渡さない（既定は root 拒否・埋め込みの分類台帳・失敗注入なし）。
/// 分類台帳の差し替えと失敗注入は <c>internal</c>（Sem.Hosting の検査だけが使う）。
/// </summary>
public sealed record ApplyMigrationsHooks(bool? TreatAsRoot = null, long? FreeSpaceMarginBytes = null)
{
    internal MigrationLedger? Ledger { get; init; }
    internal Func<string, Task>? StageHook { get; init; }
}

public static partial class HostOperator
{
    /// <summary>
    /// 既存DBへの migration の適用（<c>apply-migrations --check</c>／<c>--confirm</c>。docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 4.2 の W4・5.1 の④）。
    /// 引数の解釈と結果→固定語の対応だけを持つ（処理は<see cref="MigrationApplier"/>）。
    /// <c>--check</c>は読み取り専用の判定で、DB・鍵・保存先・状態ファイルへ何も書かない（lockも作らない）。
    /// <c>--confirm</c>は運用者（人）の明示の指示として、方針上の保留（<c>manual</c>・前回の失敗・中断など、<see cref="MigrationApplier.HumanCanOverride"/>）を越えて適用する。
    /// 拒否（未知の履歴・ダウングレード・整合性破損など）と物理的な前提の保留（バックアップ先未設定・容量など）はどちらでも適用しない。稼働中（lease を他が保持）は <c>busy</c>。
    /// 出力は固定語・migration ID・件数・バックアップ名だけで、パス・環境変数の値・例外本文・利用者情報を出さない。
    /// 終了コード：0=成功（<c>--check</c>：最新、または <c>--confirm</c> で適用できる／<c>--confirm</c>：適用した、または最新）、
    /// 1=拒否・保留・busy・失敗（何も確定していない。確定前の失敗は退避から巻き戻し済み。<c>rollback=incomplete</c>のときは人の判断を待つ）、2=適用は確定したが後片付けが未完。
    /// </summary>
    static async Task<int> ApplyMigrationsAsync(ProductSettings product, Func<string, string?> env, string[] args, TextWriter output, TextWriter error, HostOperatorEnvironment? hooks, CancellationToken ct)
    {
        int Rejected(string reason) { error.WriteLine("SEM_HOST_OPERATOR_REJECTED reason=" + reason); return 1; }
        string mode;
        if (args is ["--check"]) mode = "check";
        else if (args is ["--confirm"]) mode = "confirm";
        else return Rejected("usage");
        BackupSettings? backup;
        try { backup = BackupSettings.Load(env, product); }
        catch (InvalidOperationException) { return Rejected("configuration"); }
        if (!OperatingSystem.IsLinux()) return Rejected("unsupported-platform");
        var h = hooks?.ApplyMigrations;
        // 適用前バックアップは app と同じ UID で作る（root で作ると稼働中のアプリが読めない）。restore-backup と同じく root 実行は拒否する。
        if (h?.TreatAsRoot ?? (Environment.IsPrivilegedProcess || Environment.UserName == "root")) return Rejected("root-not-allowed");
        var options = new MigrationApplierOptions(hooks?.Clock, error, RefuseRoot: h?.TreatAsRoot is null,
            FreeSpaceMarginBytes: h?.FreeSpaceMarginBytes ?? 64L * 1024 * 1024);
        var applier = new MigrationApplier(product, backup, options) { LedgerOverride = h?.Ledger, StageHook = h?.StageHook };
        return mode == "check" ? await CheckMigrationsAsync(applier, h?.Ledger, output, error, ct) : await ConfirmMigrationsAsync(applier, output, error, ct);
    }

    const string ApplyPrefix = "command=" + ApplyMigrationsCommand;

    static string Count(int n) => n.ToString(CultureInfo.InvariantCulture);

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    static async Task<int> CheckMigrationsAsync(MigrationApplier applier, MigrationLedger? ledgerOverride, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var a = await applier.AssessAsync(ct);
        // 未適用の ID と台帳の区分（台帳に無い・読めない ID は unlisted）。ID は migration の固定名で、パス・利用者情報ではない。
        Dictionary<string, string> classes;
        try { classes = (ledgerOverride ?? MigrationLedger.LoadEmbedded()).Migrations.GroupBy(m => m.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Class, StringComparer.Ordinal); }
        catch (InvalidOperationException) { classes = new(StringComparer.Ordinal); }
        foreach (var id in a.Pending) output.WriteLine("SEM_APPLY_MIGRATIONS_PENDING id=" + id + " class=" + classes.GetValueOrDefault(id, "unlisted"));

        var reason = a.Reason is null ? "" : " reason=" + a.Reason;
        var summary = $"{ApplyPrefix} mode=check result={a.Decision}{reason} pending={Count(a.Pending.Count)} authSafe={(a.AuthSafe ? "yes" : "no")} staging={Count(a.Staging)}";
        switch (a.Decision)
        {
            case "up-to-date":
                output.WriteLine($"SEM_HOST_OPERATOR_OK {summary} next=none"); return 0;
            case "auto":
                output.WriteLine($"SEM_HOST_OPERATOR_OK {summary} next=confirm"); return 0;
            case "held" when MigrationApplier.HumanCanOverride(a.Reason!):
                // 方針上の保留：運用者の --confirm で越えて適用できる。
                output.WriteLine($"SEM_HOST_OPERATOR_OK {summary} next=confirm"); return 0;
            case "busy":
                error.WriteLine($"SEM_HOST_OPERATOR_REJECTED {ApplyPrefix} mode=check result=busy reason=busy"); return 1;
            default:
                // 拒否・物理的な前提の保留：--confirm でも適用しない。
                error.WriteLine($"SEM_HOST_OPERATOR_REJECTED {summary}"); return 1;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    static async Task<int> ConfirmMigrationsAsync(MigrationApplier applier, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var r = await applier.RunAsync(MigrationTrigger.Cli, null, ct);
        switch (r.State)
        {
            case "applied":
                output.WriteLine($"SEM_HOST_OPERATOR_OK {ApplyPrefix} mode=confirm result=applied count={Count(r.Applied)} backup={r.Backup} runId={r.RunId}");
                // 戻すときは旧イメージで適用前バックアップを復元する（自動ダウングレードはしない）。
                output.WriteLine($"SEM_HOST_OPERATOR_NOTICE {ApplyPrefix} rollback=restore-backup-with-previous-image backup={r.Backup}");
                return 0;
            case "up-to-date":
                output.WriteLine($"SEM_HOST_OPERATOR_OK {ApplyPrefix} mode=confirm result=up-to-date count=0"); return 0;
            case "partial": // 適用は確定済み。作業領域の後片付けだけが未完。
                error.WriteLine($"SEM_HOST_OPERATOR_PARTIAL {ApplyPrefix} result=applied count={Count(r.Applied)} backup={r.Backup} runId={r.RunId} cleanup=incomplete next=remove-work-directory");
                return 2;
            case "failed":
                error.WriteLine($"SEM_HOST_OPERATOR_FAILED {ApplyPrefix} stage={r.Stage} rollback={(r.RollbackComplete ? "complete" : "incomplete")}" + (r.Backup is null ? "" : " backup=" + r.Backup));
                return 1;
            case "busy":
                error.WriteLine($"SEM_HOST_OPERATOR_REJECTED {ApplyPrefix} mode=confirm result=busy reason=busy"); return 1;
            default: // held（物理的な前提）・refused
                error.WriteLine($"SEM_HOST_OPERATOR_REJECTED {ApplyPrefix} mode=confirm result={r.State} reason={r.Reason ?? "unknown"} pending={Count(r.Pending)}");
                return 1;
        }
    }
}
