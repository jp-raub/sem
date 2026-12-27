using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Sem.Hosting;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>自動バックアップを1件実行する部品（PR4）。製品では <see cref="BackupRunner"/> を自動の名前形式で呼ぶ <see cref="BackupRunnerAutoExecutor"/>。</summary>
public interface IBackupAutoExecutor
{
    Task<BackupOutcome> RunAutoAsync(CancellationToken ct);
}

/// <summary>自動実行の実行部。作成の規則・検証・<c>backup.lock</c>・保持・状態ファイル・標準エラーは <see cref="BackupRunner"/> のもの。</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class BackupRunnerAutoExecutor(BackupRunner runner) : IBackupAutoExecutor
{
    public Task<BackupOutcome> RunAutoAsync(CancellationToken ct) => runner.RunAsync(BackupKind.Auto, ct);
}

/// <summary>判定の周期（60秒）・起動後の猶予（5分）・失敗後の再試行間隔（30分）。検査では短くできる。時計・タイマーは <see cref="TimeProvider"/> から取る。</summary>
public sealed record BackupWorkerOptions(TimeSpan? Period = null, TimeSpan? StartupDelay = null, TimeSpan? RetryInterval = null, TextWriter? Error = null);

/// <summary>1周期の判定結果（検査用の固定語）。</summary>
public static class BackupWorkerResult
{
    public const string StartupWait = "startup-wait", RetryWait = "retry-wait", NotDue = "not-due", Done = "done", Ok = "ok", Busy = "busy", Cancelled = "cancelled", Failed = "failed";
}

/// <summary>
/// 日次バックアップの自動実行（PR4。設計書3・4.4・9章）。アプリ内のホステッドサービスで、<see cref="PeriodicTimer"/>（<see cref="TimeProvider"/>）で60秒ごとに判定する。
/// 判定：「その JST 日付の検証済みの自動バックアップ（<c>auto-&lt;JST日付&gt;-…</c>）が保存先に無い」かつ「JST の現在時刻が指定時刻以降」なら <see cref="IBackupAutoExecutor"/> を1回呼ぶ。
/// 指定時刻は毎周期 <c>BackupSchedules</c>（Id=1）から読み直す（行なし・読めない・範囲外は既定の 03:30 JST）。当日分の有無は保存先の実体で見るので、再起動をまたいでも1日1件で、時計が巻き戻っても同じ日に重ねて作らない。
/// 取りこぼし：停止していて過ぎた時刻は、起動から5分後以降の最初の周期で、当日分が無ければ作る。過去の日付へは遡らない（名前の日付は作成時の JST 日付）。
/// 失敗（<c>busy</c>・<c>cancelled</c> 以外）：同じ日の再試行は30分あける。<c>failed-attempts-limit</c>（残骸が上限）は人の確認が要るので、翌 JST 日まで待つ。時計が巻き戻ったときは待ちを巻き戻り後から数え直す。
/// <c>busy</c>（<c>backup.lock</c> を他が保持）は失敗ではない：何も作られていないので次の周期で判定し直す。
/// 通知は作らない。失敗は <see cref="BackupRunner"/> が状態ファイルと標準エラー1行（固定語）へ残す。実行部が例外を返した場合も固定語1行だけ（例外本文・パスは出さない）。
/// ワーカーの例外でアプリを落とさない（周期ごとに握りつぶして次へ）。停止は <see cref="CancellationToken"/> で安全に終わる。
/// </summary>
public sealed class BackupWorker : BackgroundService
{
    public static readonly TimeSpan DefaultPeriod = TimeSpan.FromSeconds(60), DefaultStartupDelay = TimeSpan.FromMinutes(5), DefaultRetryInterval = TimeSpan.FromMinutes(30);
    static readonly TimeSpan Jst = TimeSpan.FromHours(9); // JST固定（夏時間なし。コンテナのTZに依存しない）

    readonly IServiceScopeFactory scopes;
    readonly TimeProvider clock;
    readonly BackupSettings settings;
    readonly IBackupAutoExecutor executor;
    readonly TimeSpan period, startupDelay, retryInterval;
    readonly TextWriter error;
    DateTimeOffset startedAt, failedAt;
    TimeSpan retryWait;
    bool failing;

    public BackupWorker(IServiceScopeFactory scopes, TimeProvider clock, BackupSettings settings, IBackupAutoExecutor executor, BackupWorkerOptions? options = null)
    {
        this.scopes = scopes; this.clock = clock; this.settings = settings; this.executor = executor;
        period = options?.Period ?? DefaultPeriod; startupDelay = options?.StartupDelay ?? DefaultStartupDelay; retryInterval = options?.RetryInterval ?? DefaultRetryInterval;
        error = options?.Error ?? Console.Error;
        startedAt = clock.GetUtcNow();
    }

    /// <summary>連続して失敗した回数（<c>busy</c>・<c>cancelled</c> は数えない。成功で0）。検査・診断用。</summary>
    public int ConsecutiveFailures { get; private set; }
    /// <summary>ループが判定を終えた回数（検査で周期を1つずつ進めるため）。</summary>
    public long Ticks => Interlocked.Read(ref ticks);
    long ticks;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(period, clock);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception) { /* 次の周期でやり直す。例外の内容（パス・SQL・値）は出さない。 */ }
                finally { Interlocked.Increment(ref ticks); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// <summary>1周期の判定（と、必要なら1回の実行）。戻り値は <see cref="BackupWorkerResult"/> の固定語。</summary>
    public async Task<string> RunOnceAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        if (now < startedAt) startedAt = now; // 時計の巻き戻り：猶予を巻き戻り後から数え直す
        if (now - startedAt < startupDelay) return BackupWorkerResult.StartupWait;
        if (failing)
        {
            if (now < failedAt) failedAt = now; // 時計の巻き戻り：失敗後の待ちを巻き戻り後から数え直す（連続実行にならない）
            if (now - failedAt < retryWait) return BackupWorkerResult.RetryWait;
        }

        var jst = now.ToOffset(Jst);
        var scheduled = await ReadScheduleMinutesAsync(ct);
        if (jst.Hour * 60 + jst.Minute < scheduled) return BackupWorkerResult.NotDue;
        var date = jst.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (HasVerifiedAuto(date)) return BackupWorkerResult.Done;

        BackupOutcome outcome;
        try { outcome = await executor.RunAutoAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // 実行部の想定外の例外。本文・パスは出さず、固定語1行だけ（BackupRunner 自身の失敗は BackupRunner が書く）。
            try { error.WriteLine("SEM_BACKUP_FAILED kind=auto stage=failed"); } catch (IOException) { }
            outcome = new BackupOutcome(false, "failed", null, 0, 0);
        }
        if (outcome.Succeeded && outcome.Stage == "ok") { failing = false; ConsecutiveFailures = 0; return BackupWorkerResult.Ok; }
        if (outcome.Stage == "busy") return BackupWorkerResult.Busy;
        if (outcome.Stage == "cancelled") return BackupWorkerResult.Cancelled;
        ConsecutiveFailures++;
        failing = true; failedAt = now;
        // 残骸が上限なら人の確認が要る：翌 JST 日の0時まで待つ（同じ日に何度も呼ばない）。それ以外は一定時間あけて再試行。
        retryWait = outcome.Stage == "failed-attempts-limit" ? jst.Date.AddDays(1) - jst.DateTime : retryInterval;
        return BackupWorkerResult.Failed;
    }

    // 毎周期、DBから読み直す。行なし・読めない・範囲外は既定（03:30 JST）。取消だけは伝える。
    async Task<int> ReadScheduleMinutesAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var minutes = await db.BackupSchedules.AsNoTracking().Where(s => s.Id == 1).Select(s => (int?)s.TimeOfDayMinutesJst).SingleOrDefaultAsync(ct);
            return minutes is >= 0 and <= BackupScheduleRules.MaxMinutes ? minutes.Value : BackupScheduleRules.DefaultMinutes;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return BackupScheduleRules.DefaultMinutes; }
    }

    // その JST 日付の検証済みの自動バックアップが保存先にあるか（名前形式・リンクでない・verified.json）。手動は数えない。
    bool HasVerifiedAuto(string date)
    {
        try
        {
            var prefix = "auto-" + date + "-";
            return Directory.EnumerateDirectories(settings.Directory).Any(d =>
                Path.GetFileName(d) is { } name && name.StartsWith(prefix, StringComparison.Ordinal) && BackupNames.Auto.IsMatch(name) && new DirectoryInfo(d).LinkTarget is null && BackupRetention.IsVerified(d));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } // 読めなければ実行側が unavailable を返す
    }
}

public static class BackupServiceCollectionExtensions
{
    /// <summary>
    /// 実認証モードだけで呼ぶ（<c>Program.cs</c>。demoでは呼ばない）。<c>SEM_BACKUP_DIRECTORY</c> が未設定（<paramref name="backup"/> が null）なら何も登録しない＝自動実行なし・手動APIは <c>disabled</c>。
    /// 設定ありなら、同じ <see cref="BackupRunner"/> から手動の実行部（<see cref="BackupRunnerExecutor"/>）と自動の実行部、<see cref="BackupWorker"/> を登録する。Linux以外では登録しない。
    /// </summary>
    public static IServiceCollection AddSemBackup(this IServiceCollection services, ProductSettings product, BackupSettings? backup, BackupRunnerOptions? runnerOptions = null, BackupWorkerOptions? workerOptions = null)
    {
        if (backup is null || !OperatingSystem.IsLinux()) return services;
        return Register(services, product, backup, runnerOptions, workerOptions);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    static IServiceCollection Register(IServiceCollection services, ProductSettings product, BackupSettings backup, BackupRunnerOptions? runnerOptions, BackupWorkerOptions? workerOptions)
    {
        services.AddSingleton(backup);
        services.AddSingleton(product); // サービス全体の復旧（予約の保護・復元前の検査）が配置を読む
        services.AddSingleton(new BackupRunner(product, backup, runnerOptions));
        services.AddSingleton<IBackupManualExecutor>(sp => new BackupRunnerExecutor(sp.GetRequiredService<BackupRunner>()));
        services.AddSingleton<IBackupAutoExecutor>(sp => new BackupRunnerAutoExecutor(sp.GetRequiredService<BackupRunner>()));
        // サービス設定の自動バックアップ（設定を編集・保存したとき）。DBへの書込み文を見る口（ServiceSettingsChangeInterceptor）は Program.cs のDbContext登録が拾う。
        services.AddSingleton<ServiceSettingsBackupTrigger>();
        services.AddSingleton<ServiceSettingsChangeInterceptor>();
        services.AddSingleton(sp => new ServiceSettingsBackupWriter(product, backup, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IHostedService>(sp => new ServiceSettingsBackupWorker(sp.GetRequiredService<ServiceSettingsBackupTrigger>(), sp.GetRequiredService<ServiceSettingsBackupWriter>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IHostedService>(sp => new BackupWorker(sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<TimeProvider>(), backup, sp.GetRequiredService<IBackupAutoExecutor>(), workerOptions));
        return services;
    }
}
