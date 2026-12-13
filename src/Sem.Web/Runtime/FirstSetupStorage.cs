using Microsoft.AspNetCore.Http;
using Sem.Hosting;

namespace Sem.Web.Runtime;

/// <summary>
/// 初回設定のWeb化 PR③④（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.2③④⑤・3.3・3.4・4.4・5章）：初期化待ちホストの作成操作（DB・鍵の作成と初期管理者の作成）の状態と lease の受け渡し。
/// <list type="bullet">
/// <item>DB・鍵の作成（PR③）は段階A（<c>storage</c>）のときだけ受け付ける。段階B（<c>admin</c>）・作成後・停止状態では 409 <c>state</c>（作成操作を受け付けない）。</item>
/// <item>初期管理者の作成（PR④）は段階B（<c>admin</c>。段階Aで DB・鍵を作った後を含む）のときだけ受け付ける。それ以外は 409 <c>state</c>。</item>
/// <item>実行は単一：作成中に来た同じ <c>operationId</c> は同じ結果を待って返し、別の <c>operationId</c> は 409 <c>busy</c>（二重クリック・再送で2回作らない）。
/// 最終的な一回限りは初期化器の <c>database-present</c>（DBを上書きしない）、特権アカウント作成の BEGIN IMMEDIATE＋存在確認と lease が保証する。</item>
/// <item>順序：自分の lease を手放す→<see cref="FirstSetupStartup.CreateStorageAsync"/>／<see cref="FirstSetupStartup.CreateAdminAsync"/>（CLI と同じ処理。自分で lease を取り直す）
/// →lease を持ち直す。手放した間に CLI が先に lease を取った場合は <c>busy</c> で何も作らず②へ戻る。</item>
/// <item>DB・鍵の結果：<c>Initialized</c>＝段階B（<c>admin</c>）へ。<c>Rejected</c>＝何も作っていない（②へ。<c>database-present</c> なら初期化待ちを終え、同じプロセスで次の起動判定へ進む
/// ＝migration 判定→段階Bか通常起動）。<c>Failed</c>＋巻き戻し完了＝②へ戻り、Webからの再試行は2回まで（QSETUP7。3回目の失敗で停止状態）。<c>Failed</c>＋巻き戻し不完全・
/// <c>Partial</c>（確定後の検証・後片付けの失敗）・想定外の例外＝⑥停止状態（<c>stopped</c>。Webからは何もしない。CLI・手動確認へ）。</item>
/// <item>管理者の結果：確認メールを送った（<c>mail-sent</c>）・メール未設定でトークンをブラウザーへ渡す（<c>handoff</c>。トークンは最初の応答の1回だけ）＝初期化待ちを終え、
/// 同じプロセスで通常起動へ渡す（⑤。以後は既存の <c>/api/setup/*</c> で確認→〔メール設定〕→UV必須のパスキー登録→complete で <c>Initialized=1</c>）。
/// 送信失敗（<c>mail-failed</c>）・拒否・想定外は②（<c>admin</c>）へ戻る（再試行は再発行）。初期化済み・管理者ありは拒否し、初期化待ちを終えて次の起動判定へ進む。</item>
/// <item>③（<see cref="FirstSetupMail"/>）で確認済みのメール設定は、管理者の作成と一緒に有効化する。確認メールを送れたら③の保持を捨て、失敗なら残して再試行できる。</item>
/// <item>出力は固定語だけ：標準エラーへ <c>SEM_SETUP_STORAGE result=…</c>／<c>SEM_SETUP_ADMIN result=…</c> を1行。応答も固定語・数だけで、パス・例外本文・メールアドレス・表示名を出さない
/// （トークンを含むのは、メール未設定の配置で作成した要求への応答本文の1回だけ）。</item>
/// </list>
/// </summary>
internal sealed class FirstSetupStorage(FirstSetupStartup startup, FirstSetupStage stage, IDisposable? lease, TextWriter log, FirstSetupMail mail) : IAsyncDisposable
{
    /// <summary>確定前の失敗（巻き戻し完了）の後に Web から再試行できる回数（QSETUP7。QMIG8 と同じ）。</summary>
    public const int RetryLimit = 2;
    enum Phase { Storage, Applying, Failed, Stopped, Admin, MailSent, HandOff, Ended }

    /// <summary>応答（状態コードと固定語だけの本文）。</summary>
    public sealed record Reply(int Status, object Body);

    readonly object gate = new();
    Phase phase = stage == FirstSetupStage.Storage ? Phase.Storage : Phase.Admin;
    Phase resume = Phase.Storage; // 作成が拒否（何も作っていない）されたときに戻る段階
    IDisposable? held = lease;
    int failures;
    string? step;
    string? operationId;
    bool currentAdmin; // 実行中・直前の作成が管理者の作成か（同じ operationId の照合は同じ種類の操作だけ）
    Task<Reply>? current;
    string? rejected;
    bool handedOff;
    string? token; // メール未設定の配置で作成したトークン（最初の応答で1回だけ渡し、渡したら消す）
    readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>初期化待ちを終えたら完了する。完了後、ホストを止めて <see cref="Rejected"/>（起動拒否）か次の起動判定・通常起動（<see cref="HandedOff"/>）へ進む。</summary>
    public Task Finished => finished.Task;

    /// <summary>初期化待ちを終えて起動を拒否する理由（作成後に lease を持ち直せない＝<c>busy</c>）。null なら次の起動判定へ進む。</summary>
    public string? Rejected { get { lock (gate) return rejected; } }

    /// <summary>初期管理者を作成し、通常起動へ渡す（⑤）。</summary>
    public bool HandedOff { get { lock (gate) return handedOff; } }

    /// <summary>③（メール設定の保存）を受け付ける段階か（段階B）。</summary>
    public bool AcceptsMail { get { lock (gate) return phase == Phase.Admin; } }

    /// <summary>作成（②④）の実行中か。</summary>
    public bool Applying { get { lock (gate) return phase == Phase.Applying; } }

    /// <summary>限定セッションを持つ要求へ返す状態（<c>GET /api/first-setup/state</c>）。</summary>
    public object State()
    {
        lock (gate) return phase switch {
            Phase.Storage => new { stage = "storage" },
            Phase.Applying => new { stage = "applying" },
            Phase.Failed => new { stage = "failed", step, retryLeft = RetryLeft() },
            Phase.Admin => new { stage = "admin" },
            Phase.MailSent => new { stage = "mail-sent" },
            Phase.HandOff => new { stage = "handoff" },
            _ => (object)new { stage = "stopped" },
        };
    }

    /// <summary><c>/health/ready</c> の 503 の固定語（設計 3.2）。</summary>
    public string Ready
    {
        get {
            lock (gate) return phase switch {
                Phase.Applying or Phase.MailSent or Phase.HandOff or Phase.Ended => "setup-applying",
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
            if (current is not null && !currentAdmin && string.Equals(operationId, id, StringComparison.Ordinal)) return current;
            if (phase == Phase.Applying) return Task.FromResult(new Reply(StatusCodes.Status409Conflict, new { code = "busy" }));
            if (phase is not (Phase.Storage or Phase.Failed)) return Task.FromResult(new Reply(StatusCodes.Status409Conflict, new { code = "state" }));
            resume = phase;
            phase = Phase.Applying;
            operationId = id; currentAdmin = false;
            return current = Task.Run(ExecuteAsync);
        }
    }

    /// <summary>
    /// 初期管理者の作成の受付（PR④。境界を通り、入力の形式を確かめた後に呼ぶ）。同じ <c>operationId</c> は同じ結果（トークンは最初に受け取った応答だけ）、
    /// 作成中の別の <c>operationId</c> は 409 <c>busy</c>、段階B（<c>admin</c>）以外は 409 <c>state</c>。作成は要求から切り離して実行する。
    /// </summary>
    public async Task<Reply> StartAdminAsync(string id, string email, string displayName)
    {
        Task<Reply> run;
        lock (gate) {
            if (current is not null && currentAdmin && string.Equals(operationId, id, StringComparison.Ordinal)) run = current;
            else if (phase == Phase.Applying) return new(StatusCodes.Status409Conflict, new { code = "busy" });
            else if (phase != Phase.Admin) return new(StatusCodes.Status409Conflict, new { code = "state" });
            else {
                resume = Phase.Admin;
                phase = Phase.Applying;
                operationId = id; currentAdmin = true;
                run = current = Task.Run(() => ExecuteAdminAsync(email, displayName));
            }
        }
        var reply = await run;
        // トークンは1回だけ：最初にこの結果を受け取った応答だけが本文に含める（同じ operationId の再送・同時の要求には含めない）。
        if (reply.Body is BrowserBody) {
            lock (gate) {
                var once = token; token = null;
                return once is null ? new(reply.Status, new { stage = "handoff", mail = "browser" }) : new(reply.Status, new { stage = "handoff", mail = "browser", token = once });
            }
        }
        return reply;
    }

    sealed class BrowserBody;

    async Task<Reply> ExecuteAdminAsync(string email, string displayName)
    {
        lock (gate) { held?.Dispose(); held = null; }
        // ③で受信を確認した設定があれば、作成と同じトランザクションで有効化する。
        var activation = mail.Verified;
        FirstSetupAdminResult r;
        try { r = await startup.CreateAdminAsync(email, displayName, log, CancellationToken.None, activation); }
        catch (Exception) { r = new(FirstSetupAdminOutcome.Failed, "unexpected"); }
        var reissued = r.Reissued ? " reissued=yes" : "";
        switch (r.Outcome) {
            case FirstSetupAdminOutcome.MailSent:
                mail.Clear();
                lock (gate) {
                    log.WriteLine("SEM_SETUP_ADMIN result=pending mail=sent" + reissued);
                    phase = Phase.MailSent; Proceed(handoff: true);
                    return new(StatusCodes.Status200OK, new { stage = "mail-sent", mail = "sent" });
                }
            case FirstSetupAdminOutcome.Browser:
                lock (gate) {
                    log.WriteLine("SEM_SETUP_ADMIN result=pending mail=browser" + reissued);
                    phase = Phase.HandOff; token = r.Token; Proceed(handoff: true);
                    return new(StatusCodes.Status200OK, new BrowserBody());
                }
        }
        // 作成しなかった・送れなかった：lease を持ち直して②（admin）へ戻る。持ち直せない＝他のプロセスが同じ配置を使っている：生存を続けず起動を拒否して終わる。
        var again = startup.TryHoldLease(FirstSetupStage.Admin);
        lock (gate) {
            held = again;
            phase = Phase.Admin;
            switch (r.Outcome) {
                case FirstSetupAdminOutcome.MailFailed:
                    log.WriteLine("SEM_SETUP_ADMIN result=pending mail=failed" + reissued);
                    if (again is null) End("busy");
                    return new(StatusCodes.Status502BadGateway, new { code = "mail-failed" });
                case FirstSetupAdminOutcome.Rejected when r.Reason == "invalid-input":
                    if (again is null) End("busy");
                    return new(StatusCodes.Status400BadRequest, new { code = "invalid-input" });
                case FirstSetupAdminOutcome.Rejected or FirstSetupAdminOutcome.Busy:
                    var reason = Word(r.Reason);
                    log.WriteLine("SEM_SETUP_ADMIN result=rejected reason=" + reason);
                    if (again is null) End("busy");
                    // 既に初期化済み・管理者あり：Web 経路を閉じ、初期化待ちを終えて次の起動判定へ進む（通常起動。初期化待ちホストは立たない）。
                    else if (reason is "already-initialized" or "admin-exists") { phase = Phase.Ended; held?.Dispose(); held = null; Proceed(handoff: false); }
                    return new(StatusCodes.Status409Conflict, new { code = reason });
                default:
                    log.WriteLine("SEM_SETUP_ADMIN result=failed");
                    if (again is null) End("busy");
                    return new(StatusCodes.Status500InternalServerError, new { code = "failed" });
            }
        }
    }

    static string Word(string? reason) =>
        reason is { Length: > 0 and <= 40 } r && r.All(ch => ch is (>= 'a' and <= 'z') or '-') ? r : "failed";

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
                    // 何も作っていない。database-present（CLI などで既に初期化済み）は初期化待ちを終え、同じプロセスで次の起動判定へ進む（migration 判定→段階Bか通常起動）。
                    // それ以外（busy など）は②へ戻る（失敗として数えない）。
                    if (reason == "database-present") { phase = Phase.Ended; held?.Dispose(); held = null; Proceed(handoff: false); } else phase = resume;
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

    // 初期化待ちを終えて起動を拒否する（ロック内）。ホストの停止と拒否の行は FirstSetupHost が行う。
    void End(string reason)
    {
        phase = Phase.Ended; rejected = reason;
        finished.TrySetResult();
    }

    // 初期化待ちを終えて次の起動判定・通常起動へ進む（ロック内）。応答は FirstSetupHost がホストを止める前に返し終える（停止は処理中の要求を待つ）。
    void Proceed(bool handoff)
    {
        handedOff = handoff;
        finished.TrySetResult();
    }

    static string Num(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>作成中なら終わるまで待ち（途中で止めない）、lease を手放す。</summary>
    public async ValueTask DisposeAsync()
    {
        Task? running;
        lock (gate) running = current;
        if (running is not null) { try { await running; } catch (Exception) { } }
        lock (gate) { held?.Dispose(); held = null; token = null; }
    }
}
