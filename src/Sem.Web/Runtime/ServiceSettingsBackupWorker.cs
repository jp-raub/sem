using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Sem.Hosting;
namespace Sem.Web.Runtime;

/// <summary>
/// サービス設定が書き換わった合図の受け口。合図は何度来てもまとめる：最後の合図から <see cref="Quiet"/> 経つか、最初の合図から <see cref="MaxWait"/> 経ったら1回だけ取る
/// （続けて何項目も保存しても1件。保存の途中の状態を取らないための待ちでもある）。
/// </summary>
public sealed class ServiceSettingsBackupTrigger(TimeProvider clock)
{
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(5), MaxWait = TimeSpan.FromSeconds(30);
    readonly object gate = new();
    DateTimeOffset? first, last;

    public void Notify()
    {
        var now = clock.GetUtcNow();
        lock (gate) { first ??= now; last = now; }
    }

    /// <summary>取り始めてよければ true にして、待ちを空にする。</summary>
    public bool TryTake()
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            if (first is null || last is null) return false;
            if (now < first) { first = now; last = now; return false; } // 時計の巻き戻り：数え直す
            if (now - last < Quiet && now - first < MaxWait) return false;
            first = last = null; return true;
        }
    }

    public bool Pending { get { lock (gate) return first is not null; } }
}

/// <summary>
/// DBへの書込み文（EFの保存でも <c>ExecuteUpdate</c>／<c>ExecuteDelete</c> でも同じ）を見て、サービス設定の表への変更なら <see cref="ServiceSettingsBackupTrigger"/> に合図する。
/// 呼び出し側の各保存の処理は変えない（入口が増えても漏れない）。コミット前に呼ばれることがあるが、実際に取るのは数秒後で、読むのはコミット済みの内容だけ。
/// 取り消された変更の合図は、内容が前回と同じなら <c>unchanged</c> になり、コピーは増えない。
/// </summary>
public sealed class ServiceSettingsChangeInterceptor(ServiceSettingsBackupTrigger trigger) : DbCommandInterceptor
{
    void Inspect(DbCommand command, int? rows)
    {
        if (rows is <= 0) return; // 何も変えなかった（版の食い違いなど）
        try { if (ServiceSettingsBackupCatalog.ChangeStatement.IsMatch(command.CommandText)) trigger.Notify(); }
        catch (Exception) { } // 合図の失敗で、利用者の保存を失敗にしない
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result) { Inspect(command, result); return result; }
    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default) { Inspect(command, result); return new(result); }
    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result) { Inspect(command, null); return result; }
    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default) { Inspect(command, null); return new(result); }
}

/// <summary>判定の周期（1秒）・見回しの間隔（1時間）・失敗後の再試行の上限（3回）。検査では短くできる。</summary>
public sealed record ServiceSettingsBackupWorkerOptions(TimeSpan? Period = null, TimeSpan? SweepInterval = null, int MaxRetries = 3, TextWriter? Error = null);

/// <summary>
/// サービス管理の設定を編集・保存したときの自動バックアップ（<see cref="ServiceSettingsBackupWriter"/>）の実行。<see cref="ServiceSettingsBackupTrigger"/> の合図を待ち、まとめて1回取る。
/// 失敗は固定語1行だけ標準エラーへ（<c>SEM_SETTINGS_BACKUP_FAILED stage=…</c>。パス・例外本文は出さない）。<c>busy</c>（他のバックアップが保存先を使用中）は失敗ではなく、少し待ってやり直す。
/// 失敗しても利用者の保存は成功のまま。1時間ごとに、変更が無くても期限切れ（7日超）の整理だけは行う。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class ServiceSettingsBackupWorker : BackgroundService
{
    readonly ServiceSettingsBackupTrigger trigger;
    readonly ServiceSettingsBackupWriter writer;
    readonly TimeProvider clock;
    readonly TimeSpan period, sweepInterval;
    readonly int maxRetries;
    readonly TextWriter error;
    DateTimeOffset? lastSweep;
    int attempts;

    public ServiceSettingsBackupWorker(ServiceSettingsBackupTrigger trigger, ServiceSettingsBackupWriter writer, TimeProvider clock, ServiceSettingsBackupWorkerOptions? options = null)
    {
        this.trigger = trigger; this.writer = writer; this.clock = clock;
        period = options?.Period ?? TimeSpan.FromSeconds(1); sweepInterval = options?.SweepInterval ?? TimeSpan.FromHours(1);
        maxRetries = options?.MaxRetries ?? 3; error = options?.Error ?? Console.Error;
    }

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
                catch (Exception) { /* 次の周期でやり直す */ }
                finally { Interlocked.Increment(ref ticks); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// <summary>1周期の判定。取ったときは結果の固定語、取らなかったときは <c>idle</c>／<c>sweep</c>。</summary>
    public async Task<string> RunOnceAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (trigger.TryTake())
        {
            var o = await writer.RunAsync(ct);
            if (o.Stage is "ok" or "unchanged") { attempts = 0; return o.Stage; }
            if (o.Stage == "cancelled") return o.Stage;
            if (o.Stage != "busy" || ++attempts > maxRetries) { try { error.WriteLine("SEM_SETTINGS_BACKUP_FAILED stage=" + o.Stage); } catch (IOException) { } }
            if (attempts <= maxRetries) trigger.Notify(); // 少し待ってやり直す
            else attempts = 0;
            return o.Stage;
        }
        var now = clock.GetUtcNow();
        if (lastSweep is null || now < lastSweep || now - lastSweep >= sweepInterval)
        {
            lastSweep = now;
            await writer.SweepAsync(ct);
            return "sweep";
        }
        return "idle";
    }
}
