using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using static Checks;

/// <summary>検査用の実行部（合成）。呼ばれるたびに結果を決め、成功なら保存先に検証済みの自動コピー（空の合成）を作る。実バックアップは行わない。</summary>
sealed class FakeAutoExecutor(string root, TimeProvider clock) : IBackupAutoExecutor
{
    public int Calls;
    public Func<int, CancellationToken, Task<BackupOutcome>>? Handler;
    public async Task<BackupOutcome> RunAutoAsync(CancellationToken ct)
    {
        var n = Interlocked.Increment(ref Calls);
        if (Handler is not null) return await Handler(n, ct);
        return Create();
    }
    public BackupOutcome Create()
    {
        var name = BackupNames.Create(BackupKind.Auto, clock.GetUtcNow());
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "verified.json"), "{\"schema\":1,\"files\":[]}");
        return new(true, "ok", name, 1, 0.01);
    }
    public static BackupOutcome Fail(string stage) => new(false, stage, null, 0, 0.01);
}

/// <summary>手動で進める時計。<see cref="PeriodicTimer"/> に使え、<see cref="Advance"/> が期限の来たタイマーを順に鳴らす（実時間は待たない）。</summary>
sealed class ManualTimeProvider : TimeProvider
{
    readonly object gate = new();
    readonly List<ManualTimer> timers = [];
    DateTimeOffset now;
    public ManualTimeProvider(DateTimeOffset start) => now = start;
    public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
    public int TimerCount { get { lock (gate) return timers.Count; } }
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var t = new ManualTimer(this, callback, state);
        lock (gate) { timers.Add(t); }
        t.Change(dueTime, period);
        return t;
    }
    public void Advance(TimeSpan span)
    {
        var target = GetUtcNow() + span;
        while (true)
        {
            ManualTimer? next; DateTimeOffset at;
            lock (gate)
            {
                next = timers.Where(t => t.Due is not null && t.Due <= target).OrderBy(t => t.Due).FirstOrDefault();
                if (next is null) { now = target; return; }
                at = next.Due!.Value; if (at > now) now = at;
                next.Due = next.Period > TimeSpan.Zero ? at + next.Period : null;
            }
            next.Fire();
        }
    }
    public void Rewind(TimeSpan span) { lock (gate) now -= span; foreach (var t in timers.ToArray()) t.Reanchor(this); }
    sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due; public TimeSpan Period;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.gate) { Period = period; Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner.now + dueTime; }
            return true;
        }
        public void Reanchor(ManualTimeProvider p) { lock (p.gate) { if (Due is not null && Period > TimeSpan.Zero) Due = p.now + Period; } }
        public void Fire() => callback(state);
        public void Dispose() { lock (owner.gate) { Due = null; owner.timers.Remove(this); } }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

/// <summary>
/// 日次バックアップの自動実行（<see cref="BackupWorker"/>。設計書3・4.4・9・13章-4・7・10・11、PR4）の検査。合成データ・一時ディレクトリ・偽の時計だけ。
/// 判定は <c>RunOnceAsync</c> を時計を進めて直接呼び（実時間は待たない）、周期のループ・停止・登録は手動の時計と DI で見る。実 <see cref="BackupRunner"/> は合成DB・合成鍵だけ。
/// </summary>
static class BackupWorkerChecks
{
    const string Sentinel = "SENTINEL-BACKUP-WORKER-9b31";
    static DateTimeOffset Jst(string local) => DateTimeOffset.Parse(local + "+09:00");
    static readonly TimeSpan NoDelay = TimeSpan.Zero;

    static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-backup-worker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return root;
    }
    static string[] Autos(string root) => Directory.GetDirectories(root).Select(Path.GetFileName).Cast<string>().Where(n => n.StartsWith("auto-")).Order().ToArray();
    static async Task SetSchedule(Harness h, string userId, int minutes) => await h.Db(async d =>
    {
        var row = await d.BackupSchedules.SingleOrDefaultAsync();
        if (row is null) d.BackupSchedules.Add(new BackupSchedule { Id = 1, TimeOfDayMinutesJst = minutes, Version = 1, UpdatedAt = 1, UpdatedBy = userId });
        else { row.TimeOfDayMinutesJst = minutes; row.Version++; }
        await d.SaveChangesAsync();
    });

    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsLinux()) return;
        await RunDecisionAsync();
        await RunFailureAsync();
        await RunLoopAsync();
        await RunRegistrationAsync();
        await RunRealRunnerAsync();
    }

    // ---- 時刻到達・既定時刻・設定の再読込・取りこぼし・日付の境・時計の巻き戻り ---------------------------------------------------------------
    static async Task RunDecisionAsync()
    {
        var root = NewRoot();
        try
        {
            await using var h = await Harness.StartAsync();
            var user = await h.SeedUser("bw-user");
            var scopes = h.App.Services.GetRequiredService<IServiceScopeFactory>();
            var clock = new FakeClock { Now = Jst("2026-12-09T03:00:00") };
            var exec = new FakeAutoExecutor(root, clock);
            var err = new StringWriter();
            var w = new BackupWorker(scopes, clock, new BackupSettings(root), exec, new BackupWorkerOptions(StartupDelay: NoDelay, Error: err));
            Check(Backup.Default == 210 && BackupScheduleRules.DefaultMinutes == 210, "（前提）既定は03:30 JST（210分）");

            // 既定 03:30（行なし）：03:29 は未到達、03:30 で1件、同日の以後は作らない
            clock.Now = Jst("2026-12-09T03:29:59");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.NotDue && exec.Calls == 0, "行なし：03:29:59 は既定時刻の前なので作らない");
            clock.Now = Jst("2026-12-09T03:30:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Ok && exec.Calls == 1 && Autos(root).Length == 1 && Autos(root)[0].StartsWith("auto-20261209-"), "行なし：03:30 JST ちょうどで自動を1件（名前は JST 日付）");
            clock.Now = Jst("2026-12-09T03:31:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Done && exec.Calls == 1, "同じ JST 日の2回目は作らない（1日1件）");
            clock.Now = Jst("2026-12-09T23:59:59");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Done && exec.Calls == 1, "同日の遅い時刻でも作らない");

            // 日付の境：JST 日付で判定する（UTC の日付ではない）
            clock.Now = Jst("2026-12-10T03:29:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.NotDue && exec.Calls == 1, "翌日 03:29 は未到達（UTC では前日の18:29）");
            clock.Now = Jst("2026-12-10T03:30:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Ok && exec.Calls == 2 && Autos(root).Length == 2, "翌日 03:30 で次の1件");

            // 設定変更の再読込（毎周期DBから）：作成済みの日に時刻を変えても同日は作らない
            await SetSchedule(h, user.Id, 4 * 60 + 15);
            clock.Now = Jst("2026-12-10T04:20:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Done && exec.Calls == 2, "03:30 に作成済みの日に 04:15 へ変更：その日は作らない");
            clock.Now = Jst("2026-12-11T04:14:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.NotDue && exec.Calls == 2, "翌日は新しい時刻（04:15）から：04:14 は未到達");
            clock.Now = Jst("2026-12-11T04:15:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Ok && exec.Calls == 3, "翌日 04:15 で作る（再起動なしで新しい時刻）");

            // 指定時刻の前に、より早い時刻へ変更：次の周期で当日分を作る。遅い時刻への変更は待つ
            clock.Now = Jst("2026-12-12T02:30:00");
            await SetSchedule(h, user.Id, 23 * 60);
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.NotDue && exec.Calls == 3, "23:00 指定：02:30 は未到達");
            await SetSchedule(h, user.Id, 2 * 60);
            clock.Now = Jst("2026-12-12T02:31:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Ok && exec.Calls == 4, "02:00 へ変更（現在 02:31・当日分なし）：次の周期で当日分を作る");
            await SetSchedule(h, user.Id, 23 * 60);
            clock.Now = Jst("2026-12-12T22:59:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.NotDue && exec.Calls == 4, "作成済みの日に 23:00 へ変更：22:59 は未到達");
            clock.Now = Jst("2026-12-12T23:30:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Done && exec.Calls == 4, "作成済みの日に 23:00 へ変更：23:00 を過ぎても、その日は作らない（1日1件）");

            // 23:59 指定：00:01 に起動しても前日分は作らず、当日は 23:59 以降
            await SetSchedule(h, user.Id, 23 * 60 + 59);
            clock.Now = Jst("2026-12-13T00:01:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.NotDue && exec.Calls == 4, "23:59 指定で 00:01：前日分は作らない");
            clock.Now = Jst("2026-12-13T23:59:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Ok && exec.Calls == 5 && Autos(root).Length == 5, "当日 23:59 で作る");

            // 手動は当日分に数えない：手動コピーがあっても自動を作る
            clock.Now = Jst("2026-12-14T23:59:30"); // 日付が変わった当日（23:59 指定）
            var manual = Path.Combine(root, BackupNames.Create(BackupKind.Manual, clock.Now));
            Directory.CreateDirectory(manual); File.WriteAllText(Path.Combine(manual, "verified.json"), "{\"schema\":1,\"files\":[]}");
            // 未検証の自動（残骸）も当日分には数えない
            var remnant = Path.Combine(root, BackupNames.Create(BackupKind.Auto, clock.Now)); Directory.CreateDirectory(remnant);
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Ok && exec.Calls == 6, "当日の手動・未検証の自動（残骸）があっても、検証済みの自動が無ければ作る");

            // 時計の巻き戻り：作成済みの日へ戻っても、当日分の実体があるので重ねて作らない
            var before = exec.Calls;
            clock.Now = Jst("2026-12-14T23:59:40"); await w.RunOnceAsync(default);
            clock.Now = Jst("2026-12-14T21:00:00"); var rewound = await w.RunOnceAsync(default);
            clock.Now = Jst("2026-12-14T23:59:50"); var again = await w.RunOnceAsync(default);
            Check(exec.Calls == before && rewound == BackupWorkerResult.NotDue && again == BackupWorkerResult.Done, "時計が数時間巻き戻っても、戻った後に進めても、同じ日に連続して作らない");
            clock.Now = Jst("2026-12-12T23:59:50"); // 3日巻き戻る（その日は作成済み）
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Done && exec.Calls == before, "作成済みの過去日へ巻き戻っても作らない");

            // 設定が読めない（DBが使えない）：既定の 03:30 を使い、例外にしない
            var broken = new BackupWorker(new ThrowingScopeFactory(), clock, new BackupSettings(root), exec, new BackupWorkerOptions(StartupDelay: NoDelay, Error: err));
            clock.Now = Jst("2026-12-15T03:29:00");
            Check(await broken.RunOnceAsync(default) == BackupWorkerResult.NotDue, "設定が読めないときは既定 03:30：03:29 は未到達");
            clock.Now = Jst("2026-12-15T03:30:00");
            Check(await broken.RunOnceAsync(default) == BackupWorkerResult.Ok, "設定が読めないときは既定 03:30 で作る");
            Check(err.ToString() == "", "ここまでの正常な動作では標準エラーへ何も書かない");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }

        // 起動後の猶予（取りこぼしの追いつき）：起動から5分後以降の最初の周期で、当日分が無ければ作る。過去の日付へは遡らない
        var root2 = NewRoot();
        try
        {
            await using var h = await Harness.StartAsync();
            var scopes = h.App.Services.GetRequiredService<IServiceScopeFactory>();
            var clock = new FakeClock { Now = Jst("2026-12-09T10:00:00") }; // 03:30 を過ぎてから起動（停止中に時刻が過ぎた）
            var exec = new FakeAutoExecutor(root2, clock);
            Directory.CreateDirectory(Path.Combine(root2, "auto-20261208-20261207T183000000-" + new string('a', 32))); // 前日分は未検証の残骸（遡って作らない）
            var w = new BackupWorker(scopes, clock, new BackupSettings(root2), exec, new BackupWorkerOptions(Error: TextWriter.Null));
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.StartupWait, "起動直後は作らない（起動時保全と負荷を重ねない）");
            clock.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.StartupWait && exec.Calls == 0, "起動から5分未満はまだ作らない");
            clock.Advance(TimeSpan.FromSeconds(1));
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Ok && exec.Calls == 1, "起動から5分後の最初の周期で当日分を作る（取りこぼしの追いつき）");
            Check(Directory.GetDirectories(root2).Count(d => Path.GetFileName(d).StartsWith("auto-20261209-")) == 1 && exec.Calls == 1, "作るのは当日1件だけ（前日分へは遡らない）");

            // 起動直後に時計が巻き戻っても、猶予を巻き戻り後から数え直す（永久に待たない）
            var clock2 = new FakeClock { Now = Jst("2026-12-10T10:00:00") };
            var exec2 = new FakeAutoExecutor(root2, clock2);
            var w2 = new BackupWorker(scopes, clock2, new BackupSettings(root2), exec2, new BackupWorkerOptions(Error: TextWriter.Null));
            clock2.Now = Jst("2026-12-10T09:00:00");
            Check(await w2.RunOnceAsync(default) == BackupWorkerResult.StartupWait, "起動後に巻き戻った：猶予を数え直す");
            clock2.Now = Jst("2026-12-10T09:05:00");
            Check(await w2.RunOnceAsync(default) == BackupWorkerResult.Ok && exec2.Calls == 1, "数え直した5分後に作る");
        }
        finally { try { Directory.Delete(root2, true); } catch (IOException) { } }
    }

    sealed class ThrowingScopeFactory : IServiceScopeFactory { public IServiceScope CreateScope() => throw new InvalidOperationException(Sentinel + "-/tmp/secret.db"); }
    static class Backup { public const int Default = BackupScheduleRules.DefaultMinutes; }

    // ---- busy・失敗の連続・failed-attempts-limit・例外・キャンセル --------------------------------------------------------------------------------
    static async Task RunFailureAsync()
    {
        var root = NewRoot();
        try
        {
            await using var h = await Harness.StartAsync();
            var scopes = h.App.Services.GetRequiredService<IServiceScopeFactory>();
            var clock = new FakeClock { Now = Jst("2026-12-09T03:30:00") };
            var exec = new FakeAutoExecutor(root, clock);
            var err = new StringWriter();
            var w = new BackupWorker(scopes, clock, new BackupSettings(root), exec, new BackupWorkerOptions(StartupDelay: NoDelay, Error: err));

            // busy（backup.lock を他が保持）は失敗ではない：毎周期判定し直し、失敗の連続・待ちに数えない
            exec.Handler = (_, _) => Task.FromResult(FakeAutoExecutor.Fail("busy"));
            for (var i = 0; i < 3; i++) { Check(await w.RunOnceAsync(default) == BackupWorkerResult.Busy, "busy は busy として返る（" + i + "）"); clock.Advance(TimeSpan.FromMinutes(1)); }
            Check(exec.Calls == 3 && w.ConsecutiveFailures == 0 && err.ToString() == "", "busy は失敗に数えず、次の周期で再判定し、標準エラーへ書かない");
            exec.Handler = null;
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Ok && exec.Calls == 4 && w.ConsecutiveFailures == 0, "busy が解けた次の周期で作る");

            // 失敗の連続：同じ日の再試行は30分あけ、成功で連続回数が0に戻る
            clock.Now = Jst("2026-12-10T03:30:00");
            exec.Handler = (_, _) => Task.FromResult(FakeAutoExecutor.Fail("verify"));
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Failed && w.ConsecutiveFailures == 1 && exec.Calls == 5, "失敗（verify）：連続1");
            for (var i = 0; i < 29; i++) { clock.Advance(TimeSpan.FromMinutes(1)); Check(await w.RunOnceAsync(default) == BackupWorkerResult.RetryWait, "失敗直後は待つ（" + i + "分後）"); }
            Check(exec.Calls == 5, "30分未満は再試行しない（残骸を毎分増やさない）");
            clock.Advance(TimeSpan.FromMinutes(1));
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Failed && w.ConsecutiveFailures == 2 && exec.Calls == 6, "30分後に再試行し、また失敗：連続2");
            exec.Handler = null;
            clock.Advance(TimeSpan.FromMinutes(30));
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Ok && w.ConsecutiveFailures == 0 && exec.Calls == 7, "成功すれば連続回数は0に戻る");

            // 失敗後に時計が巻き戻っても、待ちを巻き戻り後から数え直す（連続実行にならない）
            clock.Now = Jst("2026-12-11T03:30:00");
            exec.Handler = (_, _) => Task.FromResult(FakeAutoExecutor.Fail("copy"));
            await w.RunOnceAsync(default); var calls = exec.Calls;
            clock.Now = Jst("2026-12-11T03:10:00"); // 20分巻き戻る（失敗の時刻より前）
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.RetryWait && exec.Calls == calls, "失敗後の巻き戻りで直ちに再実行しない（待ちを巻き戻り後から数え直す）");
            clock.Now = Jst("2026-12-11T03:35:00"); // 失敗時刻（03:30）からは5分だが、巻き戻り後（03:10）からは25分
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.RetryWait && exec.Calls == calls, "巻き戻り後から30分たつまで再実行しない");
            clock.Now = Jst("2026-12-11T03:41:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Failed && exec.Calls == calls + 1, "巻き戻り後から30分たてば再試行できる");

            // failed-attempts-limit：同じ日は再実行せず、翌 JST 日の指定時刻以降に判定し直す
            clock.Now = Jst("2026-12-12T03:30:00");
            exec.Handler = (_, _) => Task.FromResult(FakeAutoExecutor.Fail("failed-attempts-limit"));
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Failed, "残骸が上限：失敗として扱う");
            calls = exec.Calls;
            clock.Now = Jst("2026-12-12T23:59:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.RetryWait && exec.Calls == calls, "残骸が上限の日は、30分たっても同じ日に再実行しない");
            clock.Now = Jst("2026-12-13T00:00:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.NotDue && exec.Calls == calls, "翌日0時から判定を再開する（03:30 までは未到達）");
            clock.Now = Jst("2026-12-13T03:30:00"); exec.Handler = null;
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Ok && exec.Calls == calls + 1, "翌日の指定時刻に作る");

            // 実行部の想定外の例外：握りつぶして失敗扱い。標準エラーは固定語1行だけ（例外本文・パスなし）、ワーカーは落ちない
            clock.Now = Jst("2026-12-14T03:30:00");
            exec.Handler = (_, _) => throw new IOException(Sentinel + " /tmp/secret/database.sqlite");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Failed && w.ConsecutiveFailures == 1, "実行部の例外は失敗扱いで握りつぶす");
            var line = err.ToString();
            Check(line == "SEM_BACKUP_FAILED kind=auto stage=failed" + Environment.NewLine, "標準エラーは固定語1行だけ。実際：" + line);
            Check(!line.Contains(Sentinel) && !line.Contains("/tmp") && !line.Contains("sqlite"), "例外本文・パスを出さない");

            // 取消：停止要求は例外（OperationCanceledException）で伝え、失敗にも待ちにも数えない
            exec.Handler = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return FakeAutoExecutor.Fail("failed"); };
            clock.Advance(TimeSpan.FromMinutes(31));
            var failuresBefore = w.ConsecutiveFailures;
            using var cts = new CancellationTokenSource();
            var running = w.RunOnceAsync(cts.Token);
            cts.Cancel();
            var cancelled = false;
            try { await running; } catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled && w.ConsecutiveFailures == failuresBefore, "実行中の取消は OperationCanceledException で終わり、失敗に数えない");
            Check(await ThrowsCancelAsync(() => w.RunOnceAsync(new CancellationToken(true))), "取消済みなら何も始めない");

            // 実行部が cancelled（BackupRunner の停止）を返しても失敗に数えない
            exec.Handler = (_, _) => Task.FromResult(FakeAutoExecutor.Fail("cancelled"));
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Cancelled && w.ConsecutiveFailures == failuresBefore, "cancelled の結果は失敗に数えない");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    static async Task<bool> ThrowsCancelAsync(Func<Task> f) { try { await f(); return false; } catch (OperationCanceledException) { return true; } }

    // ---- 周期のループ（60秒ごと・手動の時計）・停止 -----------------------------------------------------------------------------------------------
    static async Task RunLoopAsync()
    {
        var root = NewRoot();
        try
        {
            await using var h = await Harness.StartAsync();
            var scopes = h.App.Services.GetRequiredService<IServiceScopeFactory>();
            var time = new ManualTimeProvider(Jst("2026-12-09T03:20:00"));
            var exec = new FakeAutoExecutor(root, time);
            var w = new BackupWorker(scopes, time, new BackupSettings(root), exec, new BackupWorkerOptions(Error: TextWriter.Null));
            await w.StartAsync(default); await WaitAsync(() => time.TimerCount == 1, "ループがタイマーを作る");

            async Task Minute() { var t = w.Ticks; time.Advance(TimeSpan.FromMinutes(1)); await WaitAsync(() => w.Ticks > t, "周期が進む"); }
            for (var i = 0; i < 4; i++) await Minute();   // 03:24（起動から4分）
            Check(exec.Calls == 0 && w.Ticks == 4, "60秒ごとに判定する（4周期で4回。猶予5分・指定時刻の前なので作らない）");
            for (var i = 0; i < 5; i++) await Minute();   // 03:29
            Check(exec.Calls == 0, "03:29 までは作らない");
            await Minute();                                // 03:30
            Check(exec.Calls == 1 && Autos(root).Length == 1, "03:30 の周期で1件作る");
            for (var i = 0; i < 5; i++) await Minute();
            Check(exec.Calls == 1, "以後の周期では同日に作らない");

            // 停止：待機中でもキャンセルで安全に終わる
            await w.StopAsync(default);
            Check(w.ExecuteTask is { IsCompletedSuccessfully: true }, "停止（キャンセル）でループは例外なく終わる");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }

        // 実行中の停止：実行部がキャンセルを受け取り、ワーカーは落ちずに終わる（標準エラーも書かない）
        var root2 = NewRoot();
        try
        {
            await using var h = await Harness.StartAsync();
            var scopes = h.App.Services.GetRequiredService<IServiceScopeFactory>();
            var time = new ManualTimeProvider(Jst("2026-12-09T03:30:00"));
            var exec = new FakeAutoExecutor(root2, time);
            var started = new TaskCompletionSource(); var sawCancel = new TaskCompletionSource<bool>();
            exec.Handler = async (_, ct) => { started.TrySetResult(); try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { sawCancel.TrySetResult(true); throw; } return FakeAutoExecutor.Fail("failed"); };
            var err = new StringWriter();
            var w = new BackupWorker(scopes, time, new BackupSettings(root2), exec, new BackupWorkerOptions(StartupDelay: NoDelay, Error: err));
            await w.StartAsync(default); await WaitAsync(() => time.TimerCount == 1, "ループがタイマーを作る");
            time.Advance(TimeSpan.FromMinutes(1));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await w.StopAsync(default);
            Check(await sawCancel.Task.WaitAsync(TimeSpan.FromSeconds(30)) && w.ExecuteTask is { IsCompletedSuccessfully: true } && err.ToString() == "" && w.ConsecutiveFailures == 0, "実行中の停止：実行部へキャンセルが届き、例外なく終わり、失敗に数えず、標準エラーに書かない");
        }
        finally { try { Directory.Delete(root2, true); } catch (IOException) { } }

        // 周期の途中で例外（想定外）が出てもループは続く
        var root3 = NewRoot();
        try
        {
            await using var h = await Harness.StartAsync();
            var scopes = h.App.Services.GetRequiredService<IServiceScopeFactory>();
            var time = new ManualTimeProvider(Jst("2026-12-09T03:30:00"));
            var exec = new FakeAutoExecutor(root3, time) { Handler = (_, _) => throw new InvalidOperationException(Sentinel) };
            var w = new BackupWorker(scopes, time, new BackupSettings(root3), exec, new BackupWorkerOptions(StartupDelay: NoDelay, Error: TextWriter.Null));
            await w.StartAsync(default); await WaitAsync(() => time.TimerCount == 1, "ループがタイマーを作る");
            for (var i = 0; i < 3; i++) { var t = w.Ticks; time.Advance(TimeSpan.FromMinutes(1)); await WaitAsync(() => w.Ticks > t, "周期が進む"); }
            Check(exec.Calls == 1 && w.ExecuteTask is { IsCompleted: false }, "実行部が例外を投げても、ループは生きていて（落ちず）、30分は再試行しない");
            for (var i = 0; i < 27; i++) { var t = w.Ticks; time.Advance(TimeSpan.FromMinutes(1)); await WaitAsync(() => w.Ticks > t, "周期が進む"); }
            Check(exec.Calls == 1, "失敗（最初の周期）から30分未満は再試行しない");
            { var t = w.Ticks; time.Advance(TimeSpan.FromMinutes(1)); await WaitAsync(() => w.Ticks > t, "周期が進む"); }
            Check(exec.Calls == 2 && w.ExecuteTask is { IsCompleted: false }, "30分後に再試行し、再び例外でもループは生きている");
            await w.StopAsync(default);
        }
        finally { try { Directory.Delete(root3, true); } catch (IOException) { } }
    }

    static async Task WaitAsync(Func<bool> done, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!done()) { if (DateTime.UtcNow > deadline) throw new Exception("検査失敗: 待機が終わらない（" + what + "）"); await Task.Delay(5); }
    }

    // ---- 登録条件（未設定／demo／実認証）と、手動APIが登録で動くこと -----------------------------------------------------------------------------
    static async Task RunRegistrationAsync()
    {
        var dir = NewRoot(); var data = Path.Combine(Path.GetTempPath(), "sem-backup-worker-data-" + Guid.NewGuid().ToString("N"));
        try
        {
            var auth = new AuthenticationSettings("https://localhost:5001", Path.Combine(data, "keys"));
            var product = new ProductSettings(Path.Combine(data, "sem.db"), Path.Combine(data, "startup-backup"), auth);

            // 未設定：何も登録しない（自動実行なし・手動は disabled）
            Check(BackupSettings.Load(_ => null, product) is null, "SEM_BACKUP_DIRECTORY 未設定なら設定は null");
            var none = new ServiceCollection(); none.AddSemBackup(product, null);
            Check(none.Count == 0, "未設定：何も登録しない（ホステッドサービス・実行部なし）");

            // demo（実認証の設定なし）：設定があれば混在として拒否（登録以前に起動を止める）。設定なしなら product が null で呼ばれない
            var mixed = ThrowsFixed(() => BackupSettings.Load(n => n == BackupSettings.VariableName ? dir : null, null));
            Check(mixed == "SEM_PRODUCT_MIXED_CONFIGURATION", "demo（実認証の設定なし）で保存先が設定されていれば混在として拒否。実際：" + mixed);
            var programText = File.ReadAllText(FindFile("src/Sem.Web/Program.cs"));
            Check(programText.IndexOf("BackupSettings.Load", StringComparison.Ordinal) is var load and > 0 && load > programText.IndexOf("ProductSettings.Load", StringComparison.Ordinal)
                && programText.IndexOf("AddSemBackup", StringComparison.Ordinal) > programText.IndexOf("if (product is not null) {", StringComparison.Ordinal) && programText.IndexOf("AddSemBackup", StringComparison.Ordinal) < programText.IndexOf("var app = builder.Build();", StringComparison.Ordinal),
                "Program.cs：ProductSettings.Load の直後に BackupSettings.Load、登録は実認証モードのブロックの中だけ（demoでは呼ばれない）");

            // 実認証・設定あり：自動の実行部・手動の実行部・ホステッドサービスが同じ BackupRunner から登録される
            var settings = BackupSettings.Load(n => n == BackupSettings.VariableName ? dir : null, product)!;
            var services = new ServiceCollection(); services.AddSingleton(TimeProvider.System); services.AddScoped<ApplicationDbContext>(_ => null!);
            services.AddSemBackup(product, settings, new BackupRunnerOptions(Error: TextWriter.Null, RefuseRoot: false));
            await using var sp = services.BuildServiceProvider();
            Check(sp.GetServices<IHostedService>().OfType<BackupWorker>().Count() == 1 && sp.GetService<IBackupManualExecutor>() is BackupRunnerExecutor && sp.GetService<IBackupAutoExecutor>() is BackupRunnerAutoExecutor
                && ReferenceEquals(sp.GetRequiredService<BackupRunner>(), sp.GetRequiredService<BackupRunner>()), "設定あり：ワーカー1つ・手動の実行部・自動の実行部・BackupRunner が登録される");
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }

        // 手動APIが、登録（AddSemBackup）だけで disabled でなくなる（実 BackupRunner・合成DB・合成鍵）。ワーカーも同じホストで登録される（周期は実時間60秒なので検査中には動かない）
        var root = NewRoot();
        try
        {
            var holder = new Harness?[1];
            await using var h = await Harness.StartAsync(services: s =>
            {
                s.AddSingleton<BackupSettings>(new BackupSettings(root));
                s.AddSingleton<ProductSettings>(sp => { var hh = holder[0]!; return new ProductSettings(hh.DbPath, Path.Combine(hh.Dir, "startup-backup"), sp.GetRequiredService<AuthenticationSettings>()); });
                s.AddSingleton<IBackupManualExecutor>(sp => new BackupRunnerExecutor(new BackupRunner(sp.GetRequiredService<ProductSettings>(), sp.GetRequiredService<BackupSettings>(), new BackupRunnerOptions(Error: TextWriter.Null, RefuseRoot: false))));
            });
            holder[0] = h;
            var admin = await RoleChecks.Admin(h, "bw-admin"); var (ca, _) = await h.Login(admin);
            var status = await ca.Get("/api/ui/admin/backup-runs");
            Check(status.Code == 200 && status.Json().GetProperty("state").GetString() == "idle", "実行部が登録されていれば手動APIは disabled でなく idle。実際：" + status.Body);
            var run = await ca.Post("/api/ui/admin/backup-runs", new Dictionary<string, object?> { ["operationId"] = Guid.NewGuid().ToString() });
            Check(run.Code == 200 && run.Json().GetProperty("result").GetString() == "ok" && Directory.GetDirectories(root).Count(d => BackupNames.Manual.IsMatch(Path.GetFileName(d))) == 1, "登録された実行部で手動バックアップが検証済みで1件できる。実際：" + run.Body);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } try { Directory.Delete(data, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    static string ThrowsFixed(Action f) { try { f(); return ""; } catch (InvalidOperationException e) { return e.Message; } }
    static string FindFile(string relative)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent) if (File.Exists(Path.Combine(d.FullName, relative))) return Path.Combine(d.FullName, relative);
        throw new FileNotFoundException(relative);
    }

    // ---- 実 BackupRunner（合成DB・合成鍵）と組み合わせた自動実行・failed-attempts-limit -------------------------------------------------------------
    static async Task RunRealRunnerAsync()
    {
        var root = NewRoot();
        try
        {
            var holder = new Harness?[1];
            await using var h = await Harness.StartAsync();
            holder[0] = h;
            var scopes = h.App.Services.GetRequiredService<IServiceScopeFactory>();
            var product = new ProductSettings(h.DbPath, Path.Combine(h.Dir, "startup-backup"), h.App.Services.GetRequiredService<AuthenticationSettings>());
            var settings = new BackupSettings(root);
            var clock = new FakeClock { Now = Jst("2026-12-09T03:30:00") };
            var err = new StringWriter();
            var runner = new BackupRunner(product, settings, new BackupRunnerOptions(Clock: clock, Error: err, RefuseRoot: false));
            var w = new BackupWorker(scopes, clock, settings, new BackupRunnerAutoExecutor(runner), new BackupWorkerOptions(StartupDelay: NoDelay, Error: err));

            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Ok && Autos(root).Length == 1 && Autos(root)[0].StartsWith("auto-20261209-"), "実 BackupRunner：自動の名前形式で検証済みのコピーが1件できる");
            var name = Autos(root)[0];
            using (var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, name, "verified.json"))))
                Check(doc.RootElement.GetProperty("kind").GetString() == "auto" && doc.RootElement.GetProperty("migrations").GetArrayLength() > 0, "verified.json は kind=auto・migration記録あり");
            using (var st = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "backup-status.json"))))
                Check(st.RootElement.GetProperty("lastAuto").GetProperty("result").GetString() == "ok" && st.RootElement.GetProperty("lastAuto").GetProperty("name").GetString() == name && st.RootElement.GetProperty("consecutiveFailures").GetInt32() == 0, "状態ファイル（lastAuto＝ok）");
            clock.Now = Jst("2026-12-09T12:00:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Done && Autos(root).Length == 1, "同日は作らない");

            // backup.lock を他が保持：busy（失敗に数えず、何も作らず、標準エラーも書かない）
            clock.Now = Jst("2026-12-10T03:30:00");
            using (var held = new FileStream(Path.Combine(root, "backup.lock"), new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None }))
            {
                Check(await w.RunOnceAsync(default) == BackupWorkerResult.Busy && Autos(root).Length == 1 && w.ConsecutiveFailures == 0 && err.ToString() == "", "backup.lock を他が保持：busy（何も作らず、失敗に数えず、標準エラーなし）");
            }
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Ok && Autos(root).Length == 2, "lock が解けた次の周期で作る");

            // 残骸3件：failed-attempts-limit。作らず、状態に記録し、標準エラーは固定語1行、翌日まで再実行しない
            for (var i = 0; i < 3; i++) Directory.CreateDirectory(Path.Combine(root, "manual-20261209T0000000" + i.ToString("00") + "-" + new string((char)('a' + i), 32)));
            clock.Now = Jst("2026-12-11T03:30:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Failed && Autos(root).Length == 2, "残骸が3件：自動は作らない（failed-attempts-limit）");
            Check(err.ToString() == "SEM_BACKUP_FAILED kind=auto stage=failed-attempts-limit" + Environment.NewLine && !err.ToString().Contains(root), "標準エラーは固定語1行だけ（パスなし）。実際：" + err);
            using (var st = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "backup-status.json"))))
                Check(st.RootElement.GetProperty("lastAuto").GetProperty("result").GetString() == "failed-attempts-limit" && st.RootElement.GetProperty("consecutiveFailures").GetInt32() == 1 && st.RootElement.GetProperty("remnants").GetInt32() == 3, "状態：failed-attempts-limit・連続失敗1・残骸3");
            clock.Now = Jst("2026-12-11T20:00:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.RetryWait, "同じ日は再実行しない");
            // 人が残骸を消せば、翌日の指定時刻に再開する
            foreach (var d in Directory.GetDirectories(root).Where(d => !BackupRetention.IsVerified(d))) Directory.Delete(d, true);
            clock.Now = Jst("2026-12-12T03:30:00");
            Check(await w.RunOnceAsync(default) == BackupWorkerResult.Ok && Autos(root).Length == 3, "残骸を消した後は翌日の指定時刻に再開する");

            // 作成中のキャンセル：残骸になり成功と数えない（BackupRunner の cancelled）
            clock.Now = Jst("2026-12-13T03:30:00");
            using var cts = new CancellationTokenSource(); cts.Cancel();
            Check(await ThrowsCancelAsync(() => w.RunOnceAsync(cts.Token)), "停止要求済みなら何も始めない");
            var before = Autos(root).Length;
            Check(before == 3 && !File.ReadAllText(Path.Combine(root, "backup-status.json")).Contains(Sentinel), "取消で何も作らず、状態に番兵なし");
            Check(!err.ToString().Contains("Exception") && !err.ToString().Contains(h.DbPath), "標準エラーに例外・DBパスなし");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
