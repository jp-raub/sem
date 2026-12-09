namespace Sem.Hosting;

/// <summary>起動の進み方（PR③）。Normal＝通常起動、Rejected＝従来どおり <c>SEM_PRODUCT_STARTUP_REJECTED</c> で終了、Maintenance＝メンテナンスホストで生存。</summary>
public enum MigrationStartupPath { Normal, Rejected, Maintenance }

/// <summary>起動時の判定・適用の結果。<see cref="Status"/>は Maintenance のとき <c>/health/ready</c> に出す固定語（設計 3.3）。</summary>
public sealed record MigrationStartupPlan(MigrationStartupPath Path, string? Status = null)
{
    public static readonly MigrationStartupPlan Normal = new(MigrationStartupPath.Normal);
    public static readonly MigrationStartupPlan Rejected = new(MigrationStartupPath.Rejected);
}

/// <summary>
/// 起動統合（docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 2.1・3.3・3.4、5.1③）。明示の実認証モードの起動時だけ使う（demoでは呼ばない）。
/// <see cref="PlanAsync"/>は読み取り専用の判定（<see cref="MigrationApplier.AssessAsync"/>）から進み方を決め、<see cref="ApplyAsync"/>は自動の経路
/// （<see cref="MigrationTrigger.Auto"/>）で <see cref="MigrationApplier.RunAsync"/> を呼ぶ。自動で適用するのは台帳で未適用分が全て <c>auto</c> のときだけ
/// （製品の台帳は QMIG2 で全件 manual なので、現在は常に保留）。保留（held）・失敗（failed）・拒否（refused）はメンテナンスホストとして生存する。
/// 配置そのものの誤り（リンク・DBが無い）と稼働中（busy）は従来どおり起動を拒否する（<c>SEM_PRODUCT_STARTUP_REJECTED</c>）。
/// </summary>
public sealed class MigrationStartup(ProductSettings product, BackupSettings? backup, MigrationApplierOptions? options = null)
{
    public const string Applying = "migration-applying";
    public const string Held = "migration-held";
    public const string Failed = "migration-failed";
    public const string Refused = "migration-refused";

    /// <summary>配置（メンテナンスホストの W2 認証〔PR⑤〕が公開Origin・鍵・DBの場所に使う）。</summary>
    public ProductSettings Product => product;

    /// <summary>検査用：分類台帳の差し替え（製品は埋め込みの台帳だけ）。</summary>
    internal MigrationLedger? LedgerOverride { get; set; }
    /// <summary>検査用：適用コアの段階ごとの口（<see cref="MigrationApplier.StageHook"/>）。適用中のメンテナンス表示を観測するために遅らせる用途。</summary>
    internal Func<string, Task>? StageHook { get; set; }

    // 配置そのものの誤りは従来どおり起動を拒否する（メンテナンスホストへ進まない）。migrationの履歴・整合性による拒否はメンテナンスホストで生存する。
    static bool LayoutError(string? reason) => reason is "symlink" or "database-missing" or "unsupported-platform";

    /// <summary>読み取り専用の判定から起動の進み方を決める。何も書かない。Linux以外は従来どおり通常起動（起動時検証 <c>ProductStorage.OpenAsync</c> に任せる）。</summary>
    public async Task<MigrationStartupPlan> PlanAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux()) return MigrationStartupPlan.Normal;
        MigrationAssessment a;
        try { a = await Applier().AssessAsync(ct); }
        catch (Exception e) when (e is not OperationCanceledException) { return MigrationStartupPlan.Rejected; }
        return a.Decision switch {
            "up-to-date" => MigrationStartupPlan.Normal,
            "auto" => new(MigrationStartupPath.Maintenance, Applying),
            "held" => new(MigrationStartupPath.Maintenance, Held),
            "refused" when !LayoutError(a.Reason) => new(MigrationStartupPath.Maintenance, Refused),
            _ => MigrationStartupPlan.Rejected, // busy・配置の誤り
        };
    }

    /// <summary>
    /// 自動の経路で判定から適用までを行う（保留・拒否でも状態ファイルと標準エラーの固定語1行を残し、中断の痕跡があれば退避の戻しだけを行う）。
    /// 適用済み（applied・partial）・最新なら通常起動へ進む。
    /// </summary>
    public async Task<MigrationStartupPlan> ApplyAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux()) return MigrationStartupPlan.Normal;
        MigrationResult r;
        try { r = await Applier().RunAsync(MigrationTrigger.Auto, null, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { return new(MigrationStartupPath.Maintenance, Failed); }
        return r.State switch {
            "applied" or "partial" or "up-to-date" => MigrationStartupPlan.Normal,
            "held" => new(MigrationStartupPath.Maintenance, Held),
            "failed" => new(MigrationStartupPath.Maintenance, Failed),
            "refused" when !LayoutError(r.Reason) => new(MigrationStartupPath.Maintenance, Refused),
            _ => MigrationStartupPlan.Rejected, // busy・配置の誤り
        };
    }

    /// <summary>メンテナンスホストの生存中に保持する lease（<c>sem.runtime.lock</c>）。他が保持していれば null（busy）。
    /// 保持中は運用者コマンド（<c>apply-migrations</c> など）が busy になり、アプリを止めてから実行する作法と一致する。</summary>
    public IDisposable? TryHoldLease()
    {
        try { return StorageLease.Acquire(Path.GetDirectoryName(product.Database)!); }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or PlatformNotSupportedException) { return null; }
    }

    /// <summary>Web の保留画面・実行API（PR⑤。<see cref="MigrationWeb"/>）が同じ配置・同じ検査用の差し替えで適用コアを使うための口。</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    internal MigrationApplier Applier() => new(product, backup, options) { LedgerOverride = LedgerOverride, StageHook = StageHook };
}
