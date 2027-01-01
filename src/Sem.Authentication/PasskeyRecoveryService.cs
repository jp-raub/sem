using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sem.Authentication.Mail;
using Sem.Web.Data;
using Sem.Web.Runtime;
namespace Sem.Authentication;

public enum RecoveryStatus { Ok, Rejected, Forbidden, NotFound, Throttled, MailUnavailable }

/// <summary>失敗の理由は区別しない（Rejected）。対象の存否・資格の手がかりを返さない。</summary>
public sealed record RecoveryOutcome<T>(RecoveryStatus Status, T? Value = default)
{
    public bool Ok => Status == RecoveryStatus.Ok;
}

/// <summary>管理者の再認証の開始。Optionsは標準Identityが作ったassertion options JSONをそのまま渡す。</summary>
public sealed record RecoveryChallengeStart(string ChallengeId, string Options, DateTimeOffset ExpiresAt);
/// <summary>復旧手続きの最小投影。トークン・ハッシュ・メール・理由は含めない。</summary>
public sealed record RecoveryOperationView(string Id, string TargetUserId, string Mode, string Status, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, bool EmailConfirmed);
public sealed record RecoveryDispatched(RecoveryOperationView Operation, bool MailAccepted);

/// <summary>
/// 管理者が始めるパスキー復旧のドメイン処理（WP05 PR①。本人側の完了・ホスト運用者の緊急復旧・画面は含めない）。
/// 暗号検証は<see cref="IPasskeyReauthentication"/>に委ね、独自実装を持たない。
/// 開始は、ユーザーの停止・旧キーの削除・進行中の他フローの失効・復旧行・送信回数・監査を<b>1つのBEGIN IMMEDIATEトランザクション</b>で行い、
/// 1つでも条件に合わなければ全体を巻き戻す。トークン・challenge・アドレスは平文保存しない（用途接頭辞付きSHA-256）。
/// 監査は<c>PasskeyRecoveryAudits</c>だけに書き（汎用の<c>Audits</c>は使わない）。送信worker用のメール表は使わず直接送信する。
/// </summary>
public sealed class PasskeyRecoveryService(
    ApplicationDbContext db,
    IPasskeyReauthentication reauthentication,
    AuthenticationSettings settings,
    TimeProvider clock,
    IOptions<PasskeyRecoveryOptions> options,
    ILogger<PasskeyRecoveryService> logger,
    ISemEmailSender? mail = null,
    IAuthMailTemplates? templates = null)
{
    public const string TokenPurpose = "passkey-recovery-email:";
    public const string OriginalPurpose = "passkey-recovery-original:";
    public const string ChallengePurpose = "passkey-recovery-admin-challenge:";
    public const string ContextPurpose = "passkey-recovery-context:";
    public const string RecoveryPurpose = "Recovery";
    public const string AdminProofPurpose = "AdminProof";
    public const int MinReasonLength = 3, MaxReasonLength = 500;
    const int MaxRetained = 20;

    /// <summary>メール送信が実際に使える配置か。未設定（Disabled・未登録）なら復旧を始めない。</summary>
    public bool MailAvailable => SemMail.IsAvailable(mail);

    PasskeyRecoveryOptions Options => options.Value;
    long Now => clock.GetUtcNow().ToUnixTimeSeconds();
    static string Hash(string purpose, string value) => AuthenticationSession.Hash(purpose + value);
    static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    static DateTimeOffset At(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix);
    static string OriginalHash(string normalizedEmail) => Hash(OriginalPurpose, normalizedEmail);
    /// <summary>対象と理由に束縛する。start時に同じ対象・理由でなければchallengeを使えない。</summary>
    static string StartContext(string targetId, string reason) => Hash(ContextPurpose, "start\n" + targetId + "\n" + reason);
    static string ResendContext(string operationId, string targetId) => Hash(ContextPurpose, "resend\n" + operationId + "\n" + targetId);

    /// <summary>trim後に3〜500文字（SQLiteのlength()に合わせてコードポイント数）。範囲外はnull。</summary>
    public static string? NormalizeReason(string raw)
    {
        var reason = raw.Trim();
        if (reason.Any(char.IsControl)) return null;
        var length = reason.EnumerateRunes().Count();
        return length is >= MinReasonLength and <= MaxReasonLength ? reason : null;
    }

    // ---- 共通 ------------------------------------------------------------------------------

    /// <summary>呼び出し者が全体管理者（IsAdmin）で、有効・メール確認済み・stampが一致するか。毎回DBで確認する。</summary>
    async Task<bool> IsAdminAsync(AccountPasskeySession s, CancellationToken ct) =>
        await db.Users.AsNoTracking().AnyAsync(u => u.Id == s.UserId && u.IsAdmin && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct);

    sealed record Target(string Id, string Email, string NormalizedEmail, string Stamp, bool Enabled, PasskeyRecoveryOperation? Op);

    /// <summary>
    /// 復旧の対象にできる利用者。次を<b>すべて</b>満たす場合だけ（満たさなければ理由を区別せずnull）。
    /// 存在する／自分自身でない／特権アカウント（Bootstrap）でない／メール確認済み／進行中の復旧が無い／
    /// 有効（Enabled）であるか、<b>この復旧が停止した</b>管理者起点の行（DisabledForRecovery）が取消・期限切れ・無効化で終わっている（再開始）。
    /// 管理者などが別の理由で停止したアカウントは再開始できない。
    /// </summary>
    async Task<Target?> LoadTargetAsync(string adminId, string targetId, long now, CancellationToken ct)
    {
        if (targetId == adminId) return null;
        var u = await db.Users.AsNoTracking().Where(x => x.Id == targetId)
            .Select(x => new { x.Id, x.Email, x.NormalizedEmail, x.Enabled, x.EmailConfirmed, x.Bootstrap, x.SecurityStamp }).SingleOrDefaultAsync(ct);
        if (u is null || u.Bootstrap || !u.EmailConfirmed || string.IsNullOrEmpty(u.Email) || string.IsNullOrEmpty(u.NormalizedEmail) || string.IsNullOrEmpty(u.SecurityStamp)) return null;
        var op = await db.PasskeyRecoveryOperations.AsNoTracking().SingleOrDefaultAsync(o => o.UserId == targetId, ct);
        if (op is not null && (op.Status is "HostPrepared" or "EmailConfirmed" || op.Status == "Pending" && op.ExpiresAt > now)) return null; // 進行中
        if (!u.Enabled)
        {
            var restartable = op is { DisabledForRecovery: true, RecoveryMode: "Administrator" } && (op.Status is "Cancelled" or "Expired" or "Invalidated" || op.Status == "Pending");
            if (!restartable) return null;
        }
        return new Target(u.Id, u.Email, u.NormalizedEmail, u.SecurityStamp, u.Enabled, op);
    }

    static List<long> Recent(string json, long now, TimeSpan window)
    {
        long[] times;
        try { times = JsonSerializer.Deserialize<long[]>(json) ?? []; } catch (JsonException) { times = []; }
        var from = now - (long)window.TotalSeconds;
        return times.Where(t => t > from).Order().TakeLast(MaxRetained).ToList();
    }
    static string Append(List<long> recent, long now) => JsonSerializer.Serialize(recent.Append(now).TakeLast(MaxRetained));
    bool Exhausted(string json, long now) => Recent(json, now, Options.FailureWindow).Count >= Options.MaxFailures;
    bool CanSend(PasskeyRecoveryRateState r, long now)
    {
        var times = Recent(r.SendTimes, now, Options.SendWindow);
        return times.Count < Options.MaxSends && (times.Count == 0 || times[^1] + (long)Options.SendInterval.TotalSeconds <= now);
    }

    async Task<PasskeyRecoveryRateState> RateAsync(string userId, string purpose, CancellationToken ct)
    {
        var rate = await db.PasskeyRecoveryRateStates.SingleOrDefaultAsync(r => r.UserId == userId && r.Purpose == purpose, ct);
        if (rate is null) { rate = new PasskeyRecoveryRateState { UserId = userId, Purpose = purpose }; db.PasskeyRecoveryRateStates.Add(rate); }
        return rate;
    }

    async Task<bool> ProofExhaustedAsync(string adminId, long now, CancellationToken ct)
    {
        var rate = await db.PasskeyRecoveryRateStates.AsNoTracking().SingleOrDefaultAsync(r => r.UserId == adminId && r.Purpose == AdminProofPurpose, ct);
        return rate is not null && Exhausted(rate.ProofFailures, now);
    }

    /// <summary>管理者の再認証の失敗を数える（管理者別・操作の作り直しでリセットしない）。</summary>
    async Task FailProofAsync(string adminId, CancellationToken ct) =>
        await WriteAsync(async () =>
        {
            var now = Now;
            var rate = await RateAsync(adminId, AdminProofPurpose, ct);
            rate.ProofFailures = Append(Recent(rate.ProofFailures, now, Options.FailureWindow), now);
            rate.RowVersion = checked(rate.RowVersion + 1);
            await db.SaveChangesAsync(ct);
            return (0, true);
        }, ct);

    /// <summary>challengeを一回限りで消費する（条件付きUPDATE）。消費した時刻を返し、1行でなければnull。</summary>
    async Task<long?> ConsumeChallengeAsync(AccountPasskeySession s, string challengeId, string targetId, string contextHash, string challengeHash, CancellationToken ct)
    {
        var now = Now;
        var changed = await db.PasskeyRecoveryAdminChallenges.Where(c => c.Id == challengeId && c.AdminId == s.UserId && c.TargetUserId == targetId &&
                c.SessionHash == s.SessionHash && c.ContextHash == contextHash && c.ChallengeHash == challengeHash && c.UsedAt == null && c.ExpiresAt > now)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.UsedAt, (long?)now), ct);
        return changed == 1 ? now : null;
    }

    /// <summary>assertionを標準Identityの境界で検証する。管理者本人・UV必須を満たさなければfalse。</summary>
    async Task<bool> VerifyAdminAsync(string credential, string adminId)
    {
        try
        {
            var verified = await reauthentication.VerifyAsync(credential);
            return verified.Succeeded && verified.UserVerified && verified.UserId == adminId;
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException or FormatException or ArgumentException) { return false; }
    }

    // ---- state -----------------------------------------------------------------------------

    /// <summary>管理者向けの復旧状況。最小投影だけ（トークン・ハッシュ・メール・理由は返さない）。管理者でなければnull。</summary>
    public async Task<IReadOnlyList<RecoveryOperationView>?> GetStateAsync(AccountPasskeySession s, CancellationToken ct)
    {
        if (!await IsAdminAsync(s, ct)) return null;
        var now = Now;
        var rows = await db.PasskeyRecoveryOperations.AsNoTracking().OrderByDescending(o => o.CreatedAt).Take(100)
            .Select(o => new { o.Id, o.UserId, o.RecoveryMode, o.Status, o.CreatedAt, o.ExpiresAt, o.EmailVerifiedAt }).ToListAsync(ct);
        return rows.Select(o => new RecoveryOperationView(o.Id, o.UserId, o.RecoveryMode, o.Status == "Pending" && o.ExpiresAt <= now ? "Expired" : o.Status,
            At(o.CreatedAt), At(o.ExpiresAt), o.EmailVerifiedAt is not null)).ToList();
    }

    // ---- 1. begin（管理者の再認証の開始）----------------------------------------------------

    /// <summary>
    /// 管理者<b>本人のキーだけ</b>を許可したassertion options（UV必須）を返し、challengeを対象と理由に束縛して保存する。
    /// メール送信が使えない配置ではDBを変えない。対象が資格を満たさなければ理由を区別せずRejected。
    /// </summary>
    public async Task<RecoveryOutcome<RecoveryChallengeStart>> BeginAsync(AccountPasskeySession s, string targetId, string rawReason, CancellationToken ct)
    {
        if (!MailAvailable) return new(RecoveryStatus.MailUnavailable);
        if (!await IsAdminAsync(s, ct)) return new(RecoveryStatus.Forbidden);
        if (NormalizeReason(rawReason) is not { } reason) return new(RecoveryStatus.Rejected);
        if (await ProofExhaustedAsync(s.UserId, Now, ct)) return new(RecoveryStatus.Throttled);
        if (await LoadTargetAsync(s.UserId, targetId, Now, ct) is null) return new(RecoveryStatus.Rejected);
        return await IssueChallengeAsync(s, targetId, StartContext(targetId, reason), ct, async () => await LoadTargetAsync(s.UserId, targetId, Now, ct) is not null);
    }

    /// <summary>再送用の再認証の開始。復旧中の対象は有効でないため、操作Idに束縛する（Pendingで期限内の管理者起点のものだけ）。</summary>
    public async Task<RecoveryOutcome<RecoveryChallengeStart>> ResendBeginAsync(AccountPasskeySession s, string operationId, CancellationToken ct)
    {
        if (!MailAvailable) return new(RecoveryStatus.MailUnavailable);
        if (!await IsAdminAsync(s, ct)) return new(RecoveryStatus.Forbidden);
        if (await ProofExhaustedAsync(s.UserId, Now, ct)) return new(RecoveryStatus.Throttled);
        var now = Now;
        var op = await ActiveOperationAsync(operationId, now, ct);
        if (op is null) return new(RecoveryStatus.Rejected);
        return await IssueChallengeAsync(s, op.UserId, ResendContext(op.Id, op.UserId), ct, async () => await ActiveOperationAsync(operationId, Now, ct) is not null);
    }

    Task<PasskeyRecoveryOperation?> ActiveOperationAsync(string operationId, long now, CancellationToken ct) =>
        db.PasskeyRecoveryOperations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == operationId && o.RecoveryMode == "Administrator" && o.Status == "Pending" &&
            o.ExpiresAt > now && o.DisabledForRecovery, ct);

    async Task<RecoveryOutcome<RecoveryChallengeStart>> IssueChallengeAsync(AccountPasskeySession s, string targetId, string contextHash, CancellationToken ct, Func<Task<bool>> stillEligible)
    {
        var admin = await db.Users.AsNoTracking().SingleAsync(u => u.Id == s.UserId, ct);
        var optionsJson = await reauthentication.CreateOptionsAsync(admin);
        var challengeHash = Hash(ChallengePurpose, AccountPasskeyService.ChallengeOf(optionsJson));
        return await WriteAsync<RecoveryOutcome<RecoveryChallengeStart>>(async () =>
        {
            var now = Now;
            if (!await IsAdminAsync(s, ct) || !await stillEligible()) return (new(RecoveryStatus.Rejected), false);
            // 同じ管理者・対象・セッションの未使用challengeと期限切れ行は片付ける（常に最新の1件だけが使える）。
            await db.PasskeyRecoveryAdminChallenges.Where(c => c.AdminId == s.UserId && (c.ExpiresAt <= now || c.TargetUserId == targetId && c.SessionHash == s.SessionHash && c.UsedAt == null))
                .ExecuteDeleteAsync(ct);
            var row = new PasskeyRecoveryAdminChallenge
            {
                AdminId = s.UserId, TargetUserId = targetId, SessionHash = s.SessionHash, ContextHash = contextHash, ChallengeHash = challengeHash,
                CreatedAt = now, ExpiresAt = now + (long)Options.ChallengeLifetime.TotalSeconds
            };
            db.PasskeyRecoveryAdminChallenges.Add(row);
            await db.SaveChangesAsync(ct);
            return (new(RecoveryStatus.Ok, new RecoveryChallengeStart(row.Id, optionsJson, At(row.ExpiresAt))), true);
        }, ct);
    }

    // ---- 2. start --------------------------------------------------------------------------

    /// <summary>
    /// challengeの一回限りの消費→管理者のassertion検証（本人一致・UV）→1つのIMMEDIATEトランザクションで全ての失効と復旧行・監査を確定→コミット後に復旧リンクを直接送信。
    /// 同じ対象への同時開始は、最初のトランザクションが対象を停止するため、後続は対象の資格を満たさず拒否される（成功は1件だけ）。
    /// 進行中（Pending・期限内）の復旧があれば拒否する（入れ替えない）。取消・期限切れ・無効化で終わった管理者起点の行だけ再開始できる。
    /// </summary>
    public async Task<RecoveryOutcome<RecoveryDispatched>> StartAsync(AccountPasskeySession s, string challengeId, string targetId, string rawReason, string credential, CancellationToken ct)
    {
        if (!MailAvailable) return new(RecoveryStatus.MailUnavailable);
        if (!await IsAdminAsync(s, ct)) return new(RecoveryStatus.Forbidden);
        if (NormalizeReason(rawReason) is not { } reason) return new(RecoveryStatus.Rejected);
        if (!AccountPasskeyService.TryReadChallenge(credential, out var challenge)) return new(RecoveryStatus.Rejected);
        if (await ProofExhaustedAsync(s.UserId, Now, ct)) return new(RecoveryStatus.Throttled);

        var consumedAt = await ConsumeChallengeAsync(s, challengeId, targetId, StartContext(targetId, reason), Hash(ChallengePurpose, challenge), ct);
        if (consumedAt is null) { await FailProofAsync(s.UserId, ct); return new(RecoveryStatus.Rejected); }
        if (!await VerifyAdminAsync(credential, s.UserId)) { await FailProofAsync(s.UserId, ct); return new(RecoveryStatus.Rejected); }

        string? token = null, address = null, operationId = null; long rowVersion = 0;
        RecoveryOperationView? view = null;
        var status = await WriteAsync<RecoveryStatus>(async () =>
        {
            try
            {
                var now = Now;
                if (!await IsAdminAsync(s, ct)) return (RecoveryStatus.Rejected, false);
                // ① challengeが（この要求で）消費済みであること。
                if (!await db.PasskeyRecoveryAdminChallenges.AnyAsync(c => c.Id == challengeId && c.UsedAt == consumedAt, ct)) return (RecoveryStatus.Rejected, false);
                if (await LoadTargetAsync(s.UserId, targetId, now, ct) is not { } t) return (RecoveryStatus.Rejected, false);
                var rate = await RateAsync(t.Id, RecoveryPurpose, ct);
                if (!CanSend(rate, now)) return (RecoveryStatus.Throttled, false);

                // ② ユーザーの停止。メール確認済みのまま（保存済みアドレスを保持）。stampの一致を条件に、新しいstampで既存セッションを失効する。
                var newStamp = Guid.NewGuid().ToString("N");
                var disabled = await db.Users.Where(u => u.Id == t.Id && u.SecurityStamp == t.Stamp && u.Enabled == t.Enabled && u.EmailConfirmed && !u.Bootstrap)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.Enabled, false).SetProperty(x => x.SecurityStamp, newStamp)
                        .SetProperty(x => x.ConcurrencyStamp, Guid.NewGuid().ToString("N")), ct);
                if (disabled != 1) return (RecoveryStatus.Rejected, false);
                // ③ 旧キーをすべて削除（無効化する列が無く、残すと完了後に旧キーが再び使えるため）。
                await db.UserPasskeys.Where(p => p.UserId == t.Id).ExecuteDeleteAsync(ct);
                // ④ 進行中の他フローの失効（メール変更・パスキー追加・削除証明）。EmailChangeServiceと同じ流儀。
                await db.PasskeyAdditions.Where(a => a.UserId == t.Id && !a.Cancelled && a.CompletedAt == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.Cancelled, true).SetProperty(a => a.EmailTokenHash, (string?)null)
                        .SetProperty(a => a.CreationChallengeHash, (string?)null).SetProperty(a => a.ReauthenticationChallengeHash, (string?)null), ct);
                await db.PasskeyDeletionProofs.Where(p => p.UserId == t.Id && p.ConsumedAt == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(p => p.ConsumedAt, (long?)now).SetProperty(p => p.ChallengeHash, (string?)null), ct);
                await db.EmailChangeOperations.Where(o => o.UserId == t.Id && o.Status == "Pending")
                    .ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, "Invalidated").SetProperty(o => o.TokenHash, (string?)null).SetProperty(o => o.ChallengeHash, (string?)null)
                        .SetProperty(o => o.TargetEmailHash, (string?)null).SetProperty(o => o.ProtectedTargetEmail, "").SetProperty(o => o.RowVersion, o => o.RowVersion + 1), ct);
                // ⑤ 旧ユーザーへのPush紐付けの失効。
                await db.PushDevices.Where(d => d.UserId == t.Id).ExecuteDeleteAsync(ct);

                // ⑥ 復旧行（利用者ごとに1行。再開始は同じ行を更新し、監査の参照（OperationId）を保つ）。
                token = NewToken();
                var tokenHash = Hash(TokenPurpose, token);
                var expires = now + (long)Options.RecoveryLifetime.TotalSeconds;
                var emailHash = OriginalHash(t.NormalizedEmail);
                string id;
                if (t.Op is null)
                {
                    var row = new PasskeyRecoveryOperation
                    {
                        UserId = t.Id, AdminId = s.UserId, RecoveryMode = "Administrator", ActorType = "Administrator", ActorId = s.UserId, BackupId = null, Reason = reason,
                        Status = "Pending", EmailHash = emailHash, SecurityStamp = newStamp, TokenHash = tokenHash, CreatedAt = now, ExpiresAt = expires, LastSentAt = now,
                        DisabledForRecovery = true, RowVersion = 1
                    };
                    db.PasskeyRecoveryOperations.Add(row);
                    id = row.Id; rowVersion = row.RowVersion;
                }
                else
                {
                    var old = t.Op; id = old.Id; rowVersion = old.RowVersion + 1;
                    var next = rowVersion;
                    var updated = await db.PasskeyRecoveryOperations.Where(o => o.Id == old.Id && o.RowVersion == old.RowVersion && o.Status == old.Status)
                        .ExecuteUpdateAsync(u => u.SetProperty(o => o.AdminId, (string?)s.UserId).SetProperty(o => o.RecoveryMode, "Administrator").SetProperty(o => o.ActorType, "Administrator")
                            .SetProperty(o => o.ActorId, s.UserId).SetProperty(o => o.BackupId, (string?)null).SetProperty(o => o.Reason, reason).SetProperty(o => o.Status, "Pending")
                            .SetProperty(o => o.EmailHash, emailHash).SetProperty(o => o.SecurityStamp, newStamp).SetProperty(o => o.TokenHash, (string?)tokenHash)
                            .SetProperty(o => o.GrantHash, (string?)null).SetProperty(o => o.CreationChallengeHash, (string?)null).SetProperty(o => o.CreatedAt, now)
                            .SetProperty(o => o.ExpiresAt, expires).SetProperty(o => o.EmailVerifiedAt, (long?)null).SetProperty(o => o.GrantExpiresAt, (long?)null)
                            .SetProperty(o => o.LastSentAt, (long?)now).SetProperty(o => o.DisabledForRecovery, true).SetProperty(o => o.RowVersion, next), ct);
                    if (updated != 1) return (RecoveryStatus.Rejected, false);
                }
                // ⑦ 送信回数・⑧ 監査（同じトランザクション。トークン・資格情報・stampは記録しない）。
                rate.SendTimes = Append(Recent(rate.SendTimes, now, Options.SendWindow), now);
                rate.RowVersion = checked(rate.RowVersion + 1);
                db.PasskeyRecoveryAudits.Add(new PasskeyRecoveryAudit
                {
                    OperationId = id, AdminId = s.UserId, ActorType = "Administrator", ActorId = s.UserId, BackupId = null, TargetUserId = t.Id,
                    Action = "RecoveryStarted", Reason = reason, At = now
                });
                // 操作の履歴（Audits）へも1行。理由・メール・トークンは入れない（復旧専用の記録には従来どおり理由を残す）。
                db.Audits.Add(new Audit
                {
                    ActorId = s.UserId, Action = StartedAuditAction, EntityId = "recovery:" + id, At = now,
                    Detail = "パスキー復旧の開始（対象：" + t.Id + "。対象のアカウントは復旧が終わるまで停止）"
                });
                await db.SaveChangesAsync(ct);
                operationId = id; address = t.Email;
                view = new RecoveryOperationView(id, t.Id, "Administrator", "Pending", At(now), At(expires), false);
                return (RecoveryStatus.Ok, true);
            }
            // 一意制約違反・途中の書込み失敗は全体を巻き戻す。理由は区別せず、例外本文（宛先・資格情報等）は記録しない。
            catch (Exception e) when (e is DbUpdateException or SqliteException) { return (RecoveryStatus.Rejected, false); }
        }, ct);
        if (status != RecoveryStatus.Ok || view is null) return new(status);

        // 送信はコミット後の直接送信。配送失敗でも確定は取り消さない（管理者は再送できる）。開始した事実は復旧リンクのメール自体で兼ねる。
        var accepted = await SendLinkAsync(address!, SemMessageId.For("passkey-recovery", operationId + ":" + rowVersion), token!, ct);
        return new(RecoveryStatus.Ok, new RecoveryDispatched(view, accepted));
    }

    // ---- 3. resend -------------------------------------------------------------------------

    /// <summary>
    /// 管理者の再認証をやり直したうえで、トークンだけを入れ替える（旧リンクは無効）。<b>ExpiresAtは変えない</b>（再送で期限を延ばせない）。
    /// 送信回数・最短間隔に上限。メール確認前（Pending）の期限内だけ。
    /// </summary>
    public async Task<RecoveryOutcome<RecoveryDispatched>> ResendAsync(AccountPasskeySession s, string operationId, string challengeId, string credential, CancellationToken ct)
    {
        if (!MailAvailable) return new(RecoveryStatus.MailUnavailable);
        if (!await IsAdminAsync(s, ct)) return new(RecoveryStatus.Forbidden);
        if (!AccountPasskeyService.TryReadChallenge(credential, out var challenge)) return new(RecoveryStatus.Rejected);
        if (await ProofExhaustedAsync(s.UserId, Now, ct)) return new(RecoveryStatus.Throttled);
        var op0 = await ActiveOperationAsync(operationId, Now, ct);
        if (op0 is null) return new(RecoveryStatus.Rejected);

        var consumedAt = await ConsumeChallengeAsync(s, challengeId, op0.UserId, ResendContext(op0.Id, op0.UserId), Hash(ChallengePurpose, challenge), ct);
        if (consumedAt is null) { await FailProofAsync(s.UserId, ct); return new(RecoveryStatus.Rejected); }
        if (!await VerifyAdminAsync(credential, s.UserId)) { await FailProofAsync(s.UserId, ct); return new(RecoveryStatus.Rejected); }

        string? token = null, address = null; long rowVersion = 0, sentAt = 0;
        RecoveryOperationView? view = null;
        var status = await WriteAsync<RecoveryStatus>(async () =>
        {
            try
            {
                var now = Now;
                if (!await IsAdminAsync(s, ct)) return (RecoveryStatus.Rejected, false);
                if (!await db.PasskeyRecoveryAdminChallenges.AnyAsync(c => c.Id == challengeId && c.UsedAt == consumedAt, ct)) return (RecoveryStatus.Rejected, false);
                var op = await ActiveOperationAsync(operationId, now, ct);
                if (op is null) return (RecoveryStatus.Rejected, false);
                // 対象は停止中・メール確認済みのまま・保存済みアドレスが開始時と同じであること。
                var u = await db.Users.AsNoTracking().Where(x => x.Id == op.UserId && !x.Enabled && x.EmailConfirmed && !x.Bootstrap)
                    .Select(x => new { x.Email, x.NormalizedEmail }).SingleOrDefaultAsync(ct);
                if (u is null || string.IsNullOrEmpty(u.Email) || string.IsNullOrEmpty(u.NormalizedEmail) || OriginalHash(u.NormalizedEmail) != op.EmailHash) return (RecoveryStatus.Rejected, false);
                var rate = await RateAsync(op.UserId, RecoveryPurpose, ct);
                if (!CanSend(rate, now)) return (RecoveryStatus.Throttled, false);

                token = NewToken();
                var tokenHash = Hash(TokenPurpose, token);
                var next = op.RowVersion + 1;
                var changed = await db.PasskeyRecoveryOperations.Where(o => o.Id == op.Id && o.RowVersion == op.RowVersion && o.Status == "Pending" && o.ExpiresAt > now)
                    .ExecuteUpdateAsync(x => x.SetProperty(o => o.TokenHash, (string?)tokenHash).SetProperty(o => o.LastSentAt, (long?)now).SetProperty(o => o.RowVersion, next), ct);
                if (changed != 1) return (RecoveryStatus.Rejected, false);
                rate.SendTimes = Append(Recent(rate.SendTimes, now, Options.SendWindow), now);
                rate.RowVersion = checked(rate.RowVersion + 1);
                db.PasskeyRecoveryAudits.Add(new PasskeyRecoveryAudit
                {
                    OperationId = op.Id, AdminId = s.UserId, ActorType = "Administrator", ActorId = s.UserId, BackupId = null, TargetUserId = op.UserId,
                    Action = "RecoveryMailResent", Reason = op.Reason, At = now
                });
                await db.SaveChangesAsync(ct);
                address = u.Email; rowVersion = next; sentAt = now;
                view = new RecoveryOperationView(op.Id, op.UserId, "Administrator", "Pending", At(op.CreatedAt), At(op.ExpiresAt), false);
                return (RecoveryStatus.Ok, true);
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException) { return (RecoveryStatus.Rejected, false); }
        }, ct);
        if (status != RecoveryStatus.Ok || view is null) return new(status);

        var accepted = await SendLinkAsync(address!, SemMessageId.For("passkey-recovery-resend", operationId + ":" + rowVersion + ":" + sentAt), token!, ct);
        return new(RecoveryStatus.Ok, new RecoveryDispatched(view, accepted));
    }

    // ---- 4. cancel -------------------------------------------------------------------------

    /// <summary>
    /// 全体管理者がPendingの管理者起点の復旧を取り消す。<b>取り消しても失効済みの旧キーは戻らず、アカウントは停止のまま</b>
    /// （再有効化は本人の復旧完了だけ。管理者は取消後に再開始できる）。トークンは消す。
    /// 取消は操作の履歴（<c>Audits</c>）へ <c>PasskeyRecoveryCancelled</c> として、取消の更新と同じトランザクションで1行書く（QRQ20＝A。migrationなし。<c>PasskeyRecoveryAudits.Action</c>のCHECKには足さない）。
    /// 行にはパスキー・トークン・メール・復旧の理由を入れず、対象の利用者IDと復旧の操作IDだけを持つ。
    /// </summary>
    public async Task<RecoveryStatus> CancelAsync(AccountPasskeySession s, string operationId, CancellationToken ct)
    {
        if (!await IsAdminAsync(s, ct)) return RecoveryStatus.Forbidden;
        return await WriteAsync(async () =>
        {
            var target = await db.PasskeyRecoveryOperations.AsNoTracking()
                .Where(o => o.Id == operationId && o.RecoveryMode == "Administrator" && o.Status == "Pending").Select(o => o.UserId).FirstOrDefaultAsync(ct);
            if (target is null) return (RecoveryStatus.NotFound, false);
            var changed = await db.PasskeyRecoveryOperations.Where(o => o.Id == operationId && o.RecoveryMode == "Administrator" && o.Status == "Pending")
                .ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, "Cancelled").SetProperty(o => o.TokenHash, (string?)null).SetProperty(o => o.GrantHash, (string?)null)
                    .SetProperty(o => o.CreationChallengeHash, (string?)null).SetProperty(o => o.RowVersion, o => o.RowVersion + 1), ct);
            if (changed != 1) return (RecoveryStatus.NotFound, false);
            db.Audits.Add(new Audit
            {
                ActorId = s.UserId, Action = CancelledAuditAction, EntityId = "recovery:" + operationId, At = clock.GetUtcNow().ToUnixTimeSeconds(),
                Detail = "パスキー復旧の取り消し（対象：" + target + "。取り消してもアカウントは停止のまま）"
            });
            await db.SaveChangesAsync(ct);
            return (RecoveryStatus.Ok, true);
        }, ct);
    }

    /// <summary>操作の履歴（Audits）へ書く取消の操作名。Sem.Web の OperationHistoryCatalog が表示名を持つ。</summary>
    public const string CancelledAuditAction = "PasskeyRecoveryCancelled";

    /// <summary>復旧の開始（管理者の操作）と完了（本人の操作）も操作の履歴へ書く。完了は <see cref="PasskeyRecoveryCompletionService"/> が書く。</summary>
    public const string StartedAuditAction = "PasskeyRecoveryStarted";
    public const string CompletedAuditAction = "PasskeyRecoveryCompleted";

    // ---- メール ----------------------------------------------------------------------------

    /// <summary>リンクは設定済みOriginだけから作る（要求のHostヘッダーは使わない）。</summary>
    string RecoveryLink(string token) => settings.PublicOrigin + "/#/account/recovery?token=" + token;

    // 管理者の名前・理由は本文に出さない。
    string LinkBody(string link) =>
        "SEM のアカウントのパスキーの復旧が開始されました。これまでのパスキーは無効になり、アカウントは一時的に停止されています。\n\n" +
        "次のリンクを開き、画面の案内に従って新しいパスキーを登録してください。\n" + link +
        "\n\nこのリンクは復旧の開始から" + (int)Options.RecoveryLifetime.TotalMinutes + "分以内に限り有効です。心当たりがない場合は、リンクを開かずに管理者へ連絡してください。\n";

    /// <summary>復旧リンクのメール。保存された編集文面があればそれで、無ければ現行の文面で送る。</summary>
    async Task<bool> SendLinkAsync(string recipient, string messageId, string token, CancellationToken ct)
    {
        if (mail is null) return false;
        var link = RecoveryLink(token);
        var (subject, body) = await AuthMailComposer.ComposeAsync(templates, AuthMailKinds.RecoveryLink,
            AuthMailComposer.LinkValues(link, (int)Options.RecoveryLifetime.TotalMinutes + "分"), "SEM パスキーの復旧について", LinkBody(link), ct);
        return await SendAsync(recipient, messageId, subject, body, ct);
    }

    /// <summary>送信はコミット後。失敗しても確定を取り消さず、結果の種別だけを記録する（宛先・本文・トークンは出さない）。</summary>
    async Task<bool> SendAsync(string recipient, string messageId, string subject, string body, CancellationToken ct)
    {
        if (mail is null) return false;
        try
        {
            var outcome = await mail.SendAsync(new OutgoingEmail(messageId, recipient, subject, body), ct);
            if (outcome != EmailSendOutcome.Accepted) logger.LogInformation("SEM_PASSKEY_RECOVERY_MAIL outcome={Outcome}", outcome);
            return outcome == EmailSendOutcome.Accepted;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("SEM_PASSKEY_RECOVERY_MAIL outcome=Exception type={Type}", e.GetType().Name);
            return false;
        }
    }

    // ---- IMMEDIATE トランザクション ------------------------------------------------------------
    // EmailChangeServiceと同じ流儀（BEGIN IMMEDIATEで書込みを直列化）。共通化はせず複製している
    // （既存の静的検査が各サービス内の記述を見るため。共通化は別PRで静的検査と合わせて行う）。

    async Task<T> WriteAsync<T>(Func<Task<(T Result, bool Commit)>> body, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            await using var transaction = connection.BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            var (result, commit) = await body();
            if (commit) await transaction.CommitAsync(ct); else await transaction.RollbackAsync(ct);
            return result;
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.CloseConnectionAsync();
        }
    }
}
