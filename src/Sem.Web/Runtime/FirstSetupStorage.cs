using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Sem.Hosting;

namespace Sem.Web.Runtime;

/// <summary>
/// 初回設定のWeb化 PR③（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.2③・3.3・4.4）：初期化待ちホストの「DB・鍵の作成」の状態と lease の受け渡し。
/// <list type="bullet">
/// <item>段階A（<c>storage</c>）のときだけ受け付ける。段階B（<c>admin</c>）・作成後・停止状態では 409 <c>state</c>（作成操作を受け付けない）。</item>
/// <item>実行は単一：作成中に来た同じ <c>operationId</c> は同じ結果を待って返し、別の <c>operationId</c> は 409 <c>busy</c>（二重クリック・再送で2回作らない）。
/// 最終的な一回限りは初期化器の <c>database-present</c>（DBを上書きしない）と lease が保証する。</item>
/// <item>順序：自分の lease を手放す→<see cref="FirstSetupStartup.CreateStorageAsync"/>（CLI の <c>init-storage --confirm</c> と同じ初期化器。自分で lease を取り直し前提検査をやり直す）
/// →lease を持ち直す。手放した間に CLI が先に lease を取った場合は <c>busy</c> で何も作らず②へ戻る。</item>
/// <item>結果：<c>Initialized</c>＝段階B（<c>admin</c>）へ。<c>Rejected</c>＝何も作っていない（②へ。<c>database-present</c> なら初期化待ちを終える＝再起動で段階Bか通常起動）。
/// <c>Failed</c>＋巻き戻し完了＝②へ戻り、Webからの再試行は2回まで（QSETUP7。3回目の失敗で停止状態）。<c>Failed</c>＋巻き戻し不完全・<c>Partial</c>（確定後の検証・後片付けの失敗）・
/// 想定外の例外＝⑥停止状態（<c>stopped</c>。Webからは何もしない。CLI・手動確認へ）。</item>
/// <item>出力は固定語だけ：標準エラーへ <c>SEM_SETUP_STORAGE result=…</c> を1行（段階名・件数・スナップショットID・拒否語）。応答も固定語・数だけで、パス・例外本文を出さない。</item>
/// </list>
/// </summary>
internal sealed class FirstSetupStorage(FirstSetupStartup startup, FirstSetupStage stage, IDisposable? lease, TextWriter log) : IAsyncDisposable
{
    /// <summary>確定前の失敗（巻き戻し完了）の後に Web から再試行できる回数（QSETUP7。QMIG8 と同じ）。</summary>
    public const int RetryLimit = 2;
    static readonly TimeSpan StopDelay = TimeSpan.FromSeconds(1);

    enum Phase { Storage, Applying, Failed, Stopped, Admin, Ended }

    /// <summary>応答（状態コードと固定語だけの本文）。</summary>
    public sealed record Reply(int Status, object Body);

    readonly object gate = new();
    Phase phase = stage == FirstSetupStage.Storage ? Phase.Storage : Phase.Admin;
    Phase resume = Phase.Storage; // 作成が拒否（何も作っていない）されたときに戻る段階
    IDisposable? held = lease;
    int failures;
    string? step;
    string? operationId;
    Task<Reply>? current;
    IHostApplicationLifetime? lifetime;
    string? ended;

    /// <summary>初期化待ちを終えた理由（<c>database-present</c>・<c>busy</c>）。設定されていれば、ホストの停止後に従来どおり起動を拒否する。</summary>
    public string? Ended { get { lock (gate) return ended; } }

    /// <summary>停止の口（初期化待ちを終えるとき）。</summary>
    public void Attach(IHostApplicationLifetime host) { lock (gate) lifetime = host; }

    /// <summary>限定セッションを持つ要求へ返す状態（<c>GET /api/first-setup/state</c>）。</summary>
    public object State()
    {
        lock (gate) return phase switch {
            Phase.Storage => new { stage = "storage" },
            Phase.Applying => new { stage = "applying" },
            Phase.Failed => new { stage = "failed", step, retryLeft = RetryLeft() },
            Phase.Admin => new { stage = "admin" },
            _ => (object)new { stage = "stopped" },
        };
    }

    /// <summary><c>/health/ready</c> の 503 の固定語（設計 3.2）。</summary>
    public string Ready
    {
        get {
            lock (gate) return phase switch {
                Phase.Applying => "setup-applying",
                Phase.Stopped => "setup-failed",
                _ => FirstSetupStartup.Pending,
            };
        }
    }

    int RetryLeft() => RetryLimit + 1 - failures;

    /// <summary>
    /// 作成の受付（限定セッション・CSRF・厳格JSON の境界を通った後に呼ぶ）。同じ <c>operationId</c> は同じ結果、作成中の別の <c>operationId</c> は 409 <c>busy</c>、
    /// 段階A（または再試行できる失敗）以外は 409 <c>state</c>。作成は要求から切り離して実行する（接続が切れても途中で止めない）。
    /// </summary>
    public Task<Reply> StartAsync(string id)
    {
        lock (gate) {
            if (current is not null && string.Equals(operationId, id, StringComparison.Ordinal)) return current;
            if (phase == Phase.Applying) return Task.FromResult(new Reply(StatusCodes.Status409Conflict, new { code = "busy" }));
            if (phase is not (Phase.Storage or Phase.Failed)) return Task.FromResult(new Reply(StatusCodes.Status409Conflict, new { code = "state" }));
            resume = phase;
            phase = Phase.Applying;
            operationId = id;
            return current = Task.Run(ExecuteAsync);
        }
    }

    async Task<Reply> ExecuteAsync()
    {
        // 作成の間だけ lease を手放す（初期化器が自分で取り直す。メンテナンスホストの「Web適用の間だけ手放す」と同じ作法）。
        lock (gate) { held?.Dispose(); held = null; }
        StorageInitResult? r;
        try { r = await startup.CreateStorageAsync(CancellationToken.None); }
        catch (Exception) { r = null; } // 確定の前後が分からない：安全側で停止状態（例外本文は出さない）
        // 結果にかかわらず lease を持ち直す（待機中は保持する）。持ち直せない＝他のプロセスが同じ配置を使っている。
        var again = startup.TryHoldLease(FirstSetupStage.Storage);
        lock (gate) {
            held = again;
            switch (r) {
                case null:
                    log.WriteLine("SEM_SETUP_STORAGE result=failed stage=unknown rollback=incomplete");
                    return Stop();
                case { Outcome: StorageInitOutcome.Initialized }:
                    log.WriteLine("SEM_SETUP_STORAGE result=initialized migrations=" + Num(r.Migrations) + " snapshot=" + (r.SnapshotId ?? "-"));
                    phase = Phase.Admin;
                    // 作成後に lease を持ち直せない：生存を続けず、従来どおり起動を拒否して終わる（再起動で段階Bか通常起動）。
                    if (again is null) End("busy");
                    return new(StatusCodes.Status200OK, new { stage = "admin" });
                case { Outcome: StorageInitOutcome.Rejected }:
                    var reason = r.Reason ?? "invalid-layout";
                    log.WriteLine("SEM_SETUP_STORAGE result=rejected reason=" + reason);
                    // 何も作っていない。database-present（CLI などで既に初期化済み）は初期化待ちを終える。それ以外（busy など）は②へ戻る（失敗として数えない）。
                    if (reason == "database-present") End(reason); else phase = resume;
                    return new(StatusCodes.Status409Conflict, new { code = reason });
                case { Outcome: StorageInitOutcome.Failed, RollbackComplete: true }:
                    log.WriteLine("SEM_SETUP_STORAGE result=failed stage=" + (r.Stage ?? "unknown") + " rollback=complete");
                    failures++;
                    if (RetryLeft() <= 0) return Stop(); // 再試行2回を使い切った：以後は CLI・手動確認
                    phase = Phase.Failed; step = r.Stage ?? "unknown";
                    return new(StatusCodes.Status500InternalServerError, new { stage = "failed", step, retryLeft = RetryLeft() });
                case { Outcome: StorageInitOutcome.Failed }:
                    log.WriteLine("SEM_SETUP_STORAGE result=failed stage=" + (r.Stage ?? "unknown") + " rollback=incomplete");
                    return Stop();
                case { Outcome: StorageInitOutcome.Partial }:
                    log.WriteLine("SEM_SETUP_STORAGE result=partial" + (r.VerifyFailed ? " verify=failed" : "") + (r.CleanupIncomplete ? " cleanup=incomplete" : ""));
                    return Stop();
                default:
                    log.WriteLine("SEM_SETUP_STORAGE result=failed stage=unknown rollback=incomplete");
                    return Stop();
            }
        }
    }

    // ⑥停止状態（ロック内）：Webからは何もしない。残骸の扱いは人の判断（INIT-STORAGE の手動確認）。
    Reply Stop()
    {
        phase = Phase.Stopped; step = null;
        return new(StatusCodes.Status500InternalServerError, new { stage = "stopped" });
    }

    // 初期化待ちを終える（ロック内）：応答を返し終えるだけの間を置いてホストを止める。停止後に起動拒否の行を出すのは FirstSetupHost。
    void End(string reason)
    {
        phase = Phase.Ended; ended = reason;
        var host = lifetime;
        _ = Task.Run(async () => { await Task.Delay(StopDelay); host?.StopApplication(); });
    }

    static string Num(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>作成中なら終わるまで待ち（途中で止めない）、lease を手放す。</summary>
    public async ValueTask DisposeAsync()
    {
        Task? running;
        lock (gate) running = current;
        if (running is not null) { try { await running; } catch (Exception) { } }
        lock (gate) { held?.Dispose(); held = null; }
    }
}
