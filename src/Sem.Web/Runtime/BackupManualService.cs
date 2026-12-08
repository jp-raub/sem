using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>手動バックアップを1件実行する部品（PR5）。製品では <see cref="BackupRunner"/> を手動の名前形式で呼ぶ <see cref="BackupRunnerExecutor"/>。未登録なら機能は無効（<c>disabled</c>）。</summary>
public interface IBackupManualExecutor
{
    Task<BackupOutcome> RunManualAsync(CancellationToken ct);
}

/// <summary>PR4（<c>Program.cs</c> への登録）が <see cref="BackupRunner"/> から作る実行部。作成の規則・検証・<c>backup.lock</c>・状態ファイルは <see cref="BackupRunner"/> のもの。</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class BackupRunnerExecutor(BackupRunner runner) : IBackupManualExecutor
{
    public Task<BackupOutcome> RunManualAsync(CancellationToken ct) => runner.RunAsync(BackupKind.Manual, ct);
}

/// <summary>検証済みの要求（本文は operationId だけ）。</summary>
public sealed record BackupManualInput(string OperationId);
public sealed class BackupManualInputException(string code) : Exception(code) { public string Code { get; } = code; }

public static class BackupManualRules
{
    /// <summary>手動の受理から次の手動を受け付けない時間（設計書8.4-4。全体管理者が複数いても共通）。</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);
    /// <summary>応答・監査へ出してよい結果の固定語（<see cref="BackupOutcome.Stage"/> のうち完了したもの＋未知の失敗の <c>failed</c>）。busy は拒否で、結果としては記録しない。</summary>
    public static readonly string[] ResultWords = ["ok", "unavailable", "space", "copy", "verify", "mark", "cancelled", "failed"];

    public static BackupManualInput Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new BackupManualInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != 1 || properties[0].Name != "operationId") throw new BackupManualInputException("body");
        var op = properties[0].Value;
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } text || !Guid.TryParseExact(text, "D", out var guid) || guid == Guid.Empty)
            throw new BackupManualInputException("operationId");
        return new BackupManualInput(guid.ToString("D"));
    }
}

/// <summary>コピーが済んだ手動バックアップの結果。<see cref="Result"/> は <see cref="BackupManualRules.ResultWords"/> のどれか（<c>ok</c> は検証済みで <c>verified.json</c> まで付いたときだけ）。</summary>
public sealed record BackupManualRun(string Result, long At, string? Name, long? Bytes, double? Seconds);
public enum BackupManualKind { Completed, Running, Busy, Cooldown, Disabled, Failed }
public sealed record BackupManualResponse(BackupManualKind Kind, BackupManualRun? Run = null, int RetryAfterSeconds = 0);
public sealed record BackupManualStatus(string State, int CooldownRemainingSeconds, BackupManualRun? LastManual);

/// <summary>
/// 手動バックアップの権限確認と監査（<c>BackupManualRun</c>）の読み書き。権限は毎回DBで確認する（全体管理者、またはいずれかのイベントの担当管理者）。
/// 監査は結果の固定語だけを <c>Detail</c> に持つ：<c>Id = "bkm:" + H(操作者|operationId)</c>、<c>EntityId = backup</c>、<c>At</c> = 完了時刻。操作番号・利用者・パス・名前は書かない。
/// この監査行が冪等（同じ操作者・同じ操作番号の再送は再実行せず記録した結果を返す）とクールダウン（再起動をまたぐ）の根拠になる。
/// <c>BackupManualRun</c> を書く経路はこのサービスだけ。
/// </summary>
public sealed class BackupManualStore(ApplicationDbContext db)
{
    public const string AuditAction = "BackupManualRun", AuditEntity = "backup", KeyPrefix = "bkm:";
    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static string Key(string actor, string operationId) => KeyPrefix + H(actor + "|" + operationId);
    const string KeyUpper = "bkm;"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う（手動の記録だけを読む）。

    public async Task<EventAdminStatus> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct) => (await AuthorizeWithRoleAsync(s, ct)).Status;

    /// <summary>権限の確認と、全体管理者か（保管一覧の「次回の自動実行」を全体管理者だけに返すため）。権限の規則は <see cref="AuthorizeAsync"/> と同じ。</summary>
    public async Task<(EventAdminStatus Status, bool IsAdmin)> AuthorizeWithRoleAsync(AccountPasskeySession s, CancellationToken ct)
    {
        try
        {
            var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
                .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
            if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return (EventAdminStatus.Unauthorized, false);
            // 全体管理者、またはいずれかのイベントの担当管理者（利用者決定QB2）。バックアップの削除・復元はこのAPIに無い。
            return (user.IsAdmin || await db.EventAdmins.AsNoTracking().AnyAsync(a => a.UserId == s.UserId, ct) ? EventAdminStatus.Ok : EventAdminStatus.Forbidden, user.IsAdmin);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return (EventAdminStatus.Failed, false); }
    }

    /// <summary>同じ操作者・同じ操作番号で記録済みの結果（なければ null）。</summary>
    public async Task<BackupManualRun?> FindAsync(string actor, string operationId, CancellationToken ct)
    {
        var id = Key(actor, operationId);
        var row = await db.Audits.AsNoTracking().Where(a => a.Id == id && a.Action == AuditAction).Select(a => new { a.Detail, a.At }).SingleOrDefaultAsync(ct);
        return row is null ? null : ToRun(row.Detail, row.At);
    }

    /// <summary>直近の記録（全操作者共通）。クールダウンと再起動後の状態表示に使う。</summary>
    public async Task<BackupManualRun?> LatestAsync(CancellationToken ct)
    {
        var row = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(KeyPrefix) >= 0 && a.Id.CompareTo(KeyUpper) < 0 && a.Action == AuditAction)
            .OrderByDescending(a => a.At).Select(a => new { a.Detail, a.At }).FirstOrDefaultAsync(ct);
        return row is null ? null : ToRun(row.Detail, row.At);
    }

    static BackupManualRun ToRun(string? detail, long at) =>
        new(detail is not null && BackupManualRules.ResultWords.Contains(detail) ? detail : "failed", at, null, null, null);

    /// <summary>結果を1行記録する（バックアップのコピーより後に書くので、そのコピーには含まれない）。</summary>
    public async Task RecordAsync(string actor, string operationId, string result, long at, CancellationToken ct)
    {
        db.Audits.Add(new Audit { Id = Key(actor, operationId), ActorId = actor, Action = AuditAction, EntityId = AuditEntity, At = at, Detail = result });
        try { await db.SaveChangesAsync(ct); }
        finally { db.ChangeTracker.Clear(); }
    }
}

/// <summary>
/// 手動バックアップの受付・実行・状態（PR5）。アプリに1つだけ（単一実行）。<see cref="IBackupManualExecutor"/> が未登録なら <c>Disabled</c>（SEM_BACKUP_DIRECTORY 未設定と同じ扱い）。
/// 流れ：実行中なら（同じ操作者・同じ操作番号は同じ実行へ合流、他は <c>Busy</c>）→ 記録済みの再送なら記録を返す（再実行しない）→
/// 直近の手動から10分以内なら <c>Cooldown</c> → 実行を開始（要求の寿命に縛られず、アプリ停止だけでキャンセル）→ 完了まで <c>BackupManualWait</c> 待ち、超えたら <c>Running</c>（結果は状態取得で取る）。
/// 実行器が <c>busy</c>（<c>backup.lock</c> を他が保持）を返したときは何も作られていないので、記録せずクールダウンも消費せず <c>Busy</c>。
/// それ以外の結果（成功・失敗）は監査へ固定語で記録し、クールダウンの対象とする。失敗を成功へ変えない：<c>ok</c> は実行器が検証済みと返したときだけ。
/// 応答・監査へ出すのは固定語・時刻・バイト数・所要秒・手動の名前形式に一致する名前だけで、例外本文・パスは持たない。
/// 自動実行（PR4）とはプロセス内では別系統で、衝突は <c>backup.lock</c> が <c>busy</c> として防ぐ。
/// </summary>
public sealed class BackupManualCoordinator(IServiceProvider services, TimeProvider clock, Microsoft.Extensions.Options.IOptions<EventAdminOptions> options)
{
    sealed class Run(string actor, string operationId)
    {
        public string Actor { get; } = actor; public string OperationId { get; } = operationId;
        public TaskCompletionSource<BackupManualResponse> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly object gate = new();
    Run? current;
    DateTimeOffset? lastAccepted;
    BackupManualRun? lastManual;
    IBackupManualExecutor? Executor => services.GetService<IBackupManualExecutor>();
    public bool Enabled => Executor is not null;

    public async Task<BackupManualStatus> StatusAsync(BackupManualStore store, CancellationToken ct)
    {
        if (Executor is null) return new("disabled", 0, null);
        var latest = await store.LatestAsync(ct);
        BackupManualRun? last; DateTimeOffset? accepted; bool running;
        lock (gate) { last = lastManual; accepted = lastAccepted; running = current is not null; }
        last ??= latest;
        var from = Latest(accepted, latest is null ? null : DateTimeOffset.FromUnixTimeSeconds(latest.At));
        return new(running ? "running" : "idle", Remaining(from), last);
    }

    static DateTimeOffset? Latest(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a > b ? a : b;
    int Remaining(DateTimeOffset? from) => from is null ? 0 : (int)Math.Ceiling(Math.Max(0, (from.Value + BackupManualRules.Cooldown - clock.GetUtcNow()).TotalSeconds));

    public async Task<BackupManualResponse> RequestAsync(BackupManualStore store, string actor, BackupManualInput input, CancellationToken ct)
    {
        if (Executor is null) return new(BackupManualKind.Disabled);
        Run mine; bool joined = false;
        lock (gate)
        {
            if (current is null) current = mine = new Run(actor, input.OperationId);
            else if (current.Actor == actor && current.OperationId == input.OperationId) { mine = current; joined = true; }
            else return new(BackupManualKind.Busy);
        }
        if (joined) return await WaitAsync(mine, ct);

        DateTimeOffset? previous;
        lock (gate) previous = lastAccepted;
        try
        {
            if (await store.FindAsync(actor, input.OperationId, ct) is { } recorded) return Finish(mine, new(BackupManualKind.Completed, recorded));
            var latest = await store.LatestAsync(ct);
            var remaining = Remaining(Latest(previous, latest is null ? null : DateTimeOffset.FromUnixTimeSeconds(latest.At)));
            if (remaining > 0) return Finish(mine, new(BackupManualKind.Cooldown, RetryAfterSeconds: remaining));
            lock (gate) lastAccepted = clock.GetUtcNow();
            _ = ExecuteAsync(mine, previous);
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException or DbUpdateException)
        {
            return Finish(mine, new(BackupManualKind.Failed));
        }
        catch { Finish(mine, new(BackupManualKind.Failed)); throw; } // 要求の取消など：受付の枠を残さない
        return await WaitAsync(mine, ct);
    }

    BackupManualResponse Finish(Run run, BackupManualResponse response)
    {
        lock (gate) { if (ReferenceEquals(current, run)) current = null; }
        run.Done.TrySetResult(response);
        return response;
    }

    async Task<BackupManualResponse> WaitAsync(Run run, CancellationToken ct)
    {
        try { return await run.Done.Task.WaitAsync(options.Value.BackupManualWait, ct); }
        catch (TimeoutException) { return new(BackupManualKind.Running); }
    }

    // 要求とは独立に動く（クライアントの切断・要求のタイムアウトで止めない）。止まるのはアプリの停止だけ。
    async Task ExecuteAsync(Run run, DateTimeOffset? previous)
    {
        var response = new BackupManualResponse(BackupManualKind.Failed);
        try
        {
            BackupOutcome outcome;
            var lifetime = services.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>();
            try { outcome = await Executor!.RunManualAsync(lifetime.ApplicationStopping); }
            catch { outcome = new BackupOutcome(false, "failed", null, 0, 0); } // 例外本文は持たない
            var ok = outcome.Succeeded && outcome.Stage == "ok"; // 成功は実行器が検証済みと返したときだけ。食い違いは成功に倒さない
            var stage = ok ? "ok" : outcome.Succeeded || outcome.Stage == "ok" ? "failed" : outcome.Stage;
            if (stage == "busy")
            {
                // 他が保存先を使用中。何も作られていないので記録せず、クールダウンも消費しない。
                lock (gate) lastAccepted = previous;
                response = new(BackupManualKind.Busy);
                return;
            }
            if (!BackupManualRules.ResultWords.Contains(stage)) stage = "failed";
            var at = clock.GetUtcNow().ToUnixTimeSeconds();
            var name = ok && outcome.Name is { } n && BackupNames.Manual.IsMatch(n) ? n : null;
            var summary = new BackupManualRun(stage, at, name, ok ? Math.Max(0, outcome.Bytes) : null, ok && double.IsFinite(outcome.Seconds) ? Math.Max(0, outcome.Seconds) : null);
            lock (gate) lastManual = summary;
            response = new(BackupManualKind.Completed, summary);
            try
            {
                using var scope = services.CreateScope();
                await scope.ServiceProvider.GetRequiredService<BackupManualStore>().RecordAsync(run.Actor, run.OperationId, stage, at, CancellationToken.None);
            }
            catch { } // 結果は返す。記録の失敗の詳細は出さない
        }
        finally { Finish(run, response); }
    }
}
