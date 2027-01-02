using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Web.Data;
using Sem.Web.Runtime.PushDelivery;
namespace Sem.Web.Runtime;

public enum PushTestStatus { Ok, Unauthorized, Conflict, Throttled, Failed }
/// <summary><c>Result</c>＝accepted／gone／retry／failed／not-configured／sending（Ok のとき）。<c>Code</c>＝409：device／inactive／operationId、429：cooldown／throttled。</summary>
public sealed record PushTestResult(PushTestStatus Status, string? Code = null, string? Result = null);

/// <summary>端末別テスト送信の専用の制限器（シングルトン）。1時間の窓は他の操作の掃除に消されないよう別インスタンスで数える（既存の1分の窓の制限器へは入れない）。</summary>
public sealed class PushTestLimiter
{
    public readonly AccountPasskeyUserLimiter Hourly = new(), Cooldown = new();
}

/// <summary>
/// 端末別のテスト送信（T40 PR-2・T71 PR-T3a）。本人の端末1つへ、サーバーが作った固定文（<see cref="PushMessageContent.Test"/>）を暗号化して1回だけ送る。
/// 流れ：BEGIN IMMEDIATE でセッション再確認 → 冪等（監査 Id＝"pst:"＋SHA256(UserId|operationId)。同じ端末なら記録済みの結果・別の端末なら409 operationId）→
/// 端末行（Id と UserId の一致。無ければ409 device）→ active でなければ409 inactive → 流量（同じ端末1分に1回・本人1時間に10回）→ 鍵の復号 → 監査 PushDeviceTestSent（結果=sending）を挿入してコミット。
/// Tx の外で <see cref="IPushSender"/> を1回だけ呼び（再試行しない・TTL 60）、結果を監査の Detail へ書く。Gone は本人の行を削除する。送信後は鍵・平文の配列を必ず消す。
/// 復号できなければ送らず failed（行は消さない）。送信器の想定外の例外は retry として扱い、値は記録しない。配信表には触れない。endpoint・鍵・平文・暗号文は応答・監査・ログへ出さない。
/// </summary>
public sealed class PushDeviceTestService(ApplicationDbContext db, TimeProvider clock, PushDeviceService devices, IPushSender sender, PushTestLimiter limiter, IOptions<EventAdminOptions> options)
{
    public const string AuditTestSent = "PushDeviceTestSent";
    const string DetailPrefix = "テスト送信：結果=";
    static readonly string[] Results = ["accepted", "gone", "retry", "failed", "not-configured"];
    sealed class Abort(PushTestResult result) : Exception { public PushTestResult Result { get; } = result; }

    static string Key(string userId, string operationId) => "pst:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(userId + "|" + operationId)));

    static string Name(PushSendOutcome o) => o switch
    {
        PushSendOutcome.Accepted => "accepted", PushSendOutcome.Gone => "gone", PushSendOutcome.Transient => "retry", PushSendOutcome.NotConfigured => "not-configured", _ => "failed"
    };

    public async Task<PushTestResult> SendAsync(AccountPasskeySession s, string operationId, string deviceId, CancellationToken ct)
    {
        var key = Key(s.UserId, operationId);
        string? endpoint = null; PushSubscriptionKeys? keys = null;
        PushTestResult? done;
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                (done, endpoint, keys) = await PrepareAsync(s, key, deviceId, ct);
                if (done is not null && done.Result != "failed") { await transaction.RollbackAsync(ct); return done; }
                await transaction.CommitAsync(CancellationToken.None); // 準備は済んでいる。中断でコミットだけ外れると、鍵を消す経路から漏れる
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); keys?.Clear(); return abort.Result; }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                await transaction.RollbackAsync(ct); keys?.Clear();
                return new(PushTestStatus.Failed); // 失敗の詳細（SQL・値）は返さず記録もしない
            }
            catch (Exception) { keys?.Clear(); throw; } // 想定外の例外・要求の中断でも鍵は消す（Tx は破棄で巻き戻る）
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
        if (done is not null) return done; // 鍵を開けなかった（failed。送らない・監査へ記録済み）

        // ---- Tx の外：送信は1回だけ（再試行しない）。鍵・平文は送信のたびに作り、必ず消す。 ----
        PushSendOutcome outcome;
        var service = await ServiceName.ForMessagesAsync(db, CancellationToken.None); // 読めなければ既定（例外は出さない）
        var plaintext = PushMessageContent.Test(service);
        try
        {
            outcome = (await sender.SendAsync(new PushTarget(endpoint!, 60, "normal", new PushContent(plaintext, keys!.P256dh, keys.Auth)), CancellationToken.None)).Outcome; // 準備（監査の sending）まで済んだ送信は、要求が切れても最後まで行い結果を記録する（結果不明の retry を作らない）
        }
        catch (Exception) { outcome = PushSendOutcome.Transient; } // 想定外の例外（暗号化の PlatformNotSupportedException・要求の中断を含む）。値は記録しない
        finally { CryptographicOperations.ZeroMemory(plaintext); keys!.Clear(); }

        var result = Name(outcome);
        try
        {
            if (outcome == PushSendOutcome.Gone) await devices.RemoveGoneAsync(s, deviceId, endpoint!, CancellationToken.None);
            await db.Audits.Where(a => a.Id == key).ExecuteUpdateAsync(u => u.SetProperty(a => a.Detail, DetailPrefix + result), CancellationToken.None);
        }
        catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException) { } // 結果の記録だけが失敗（送信の結果は返す。記録は sending のまま）
        finally { db.ChangeTracker.Clear(); }
        return new(PushTestStatus.Ok, Result: result);
    }

    // BEGIN IMMEDIATE の中。戻り値の done が null なら送信へ進む（endpoint と keys が入る）。Result=failed の done は監査へ記録済みでコミットする。それ以外の done はロールバックして返す。
    async Task<(PushTestResult?, string?, PushSubscriptionKeys?)> PrepareAsync(AccountPasskeySession s, string key, string deviceId, CancellationToken ct)
    {
        var auth = await devices.SessionCoreAsync(s, ct);
        if (auth != EventAdminStatus.Ok) throw new Abort(new(PushTestStatus.Unauthorized));
        var prior = await db.Audits.AsNoTracking().Where(a => a.Id == key).Select(a => new { a.EntityId, a.Detail }).SingleOrDefaultAsync(ct);
        if (prior is not null)
        {
            if (prior.EntityId != deviceId) throw new Abort(new(PushTestStatus.Conflict, "operationId"));
            var recorded = prior.Detail is { } d && d.StartsWith(DetailPrefix, StringComparison.Ordinal) ? d[DetailPrefix.Length..] : "";
            return (new(PushTestStatus.Ok, Result: Results.Contains(recorded, StringComparer.Ordinal) ? recorded : "sending"), null, null);
        }
        var row = await db.PushDevices.AsNoTracking().SingleOrDefaultAsync(d => d.Id == deviceId && d.UserId == s.UserId, ct);
        if (row is null) throw new Abort(new(PushTestStatus.Conflict, "device")); // 他人の行と区別しない
        var active = row.SecurityStamp == s.Stamp && row.SessionHash is not null && !await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == row.SessionHash, ct);
        if (!active) throw new Abort(new(PushTestStatus.Conflict, "inactive"));
        var o = options.Value; var now = clock.GetUtcNow();
        if (!limiter.Cooldown.TryEnter(s.UserId + "|" + deviceId, now, 1, o.PushDeviceTestCooldown)) throw new Abort(new(PushTestStatus.Throttled, "cooldown"));
        if (!limiter.Hourly.TryEnter(s.UserId, now, o.PushDeviceTestHourlyLimit, o.PushDeviceTestHourlyWindow)) throw new Abort(new(PushTestStatus.Throttled, "throttled"));
        var keys = devices.OpenKeys(s.UserId, row);
        db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = AuditTestSent, EntityId = row.Id, At = now.ToUnixTimeSeconds(), Detail = DetailPrefix + (keys is null ? "failed" : "sending") });
        try { if (await db.SaveChangesAsync(ct) != 1) throw new Abort(new(PushTestStatus.Failed)); }
        catch { keys?.Clear(); throw; } // 鍵は保存に失敗した経路でも必ず消す
        return keys is null ? (new(PushTestStatus.Ok, Result: "failed"), null, null) : (null, row.Endpoint, keys);
    }
}
