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

/// <summary>復旧用の限定Cookieのclaim。stampは停止中ユーザーのSecurityStamp（開始時に固定。変わったら無効）。</summary>
public sealed record RecoveryClaims(string UserId, string OperationId, string Nonce, string Stamp);
public sealed record RecoveryView(string UserId, string UserName, string DisplayName, DateTimeOffset ExpiresAt);
public sealed record RecoveryConfirmation(RecoveryClaims Claims, DateTimeOffset ExpiresAt);

/// <summary>
/// 本人が復旧を完了するドメイン処理（WP05 PR②）。メール確認（トークンの一回限り消費）→限定セッション→新しいキーの登録で再有効化、の順。
/// 暗号検証（WebAuthnの署名・challenge・Origin・RP）は<see cref="IPasskeyEnrollment"/>（既定は標準Identity）に委ね、独自実装を持たない。
/// 確認は<b>保存済みの同一メール</b>の再確認だけで、別のメールアドレスは受け付けない。
/// ホスト運用者起点（<c>HostEmergency</c>／<c>HostPrepared</c>。WP05 PR③b）の行は、運用者コマンドが発行したトークンの消費だけをここで扱う（行の作成は運用者コマンドだけ）。
/// 緊急復旧は<b>本人が確認した時点</b>で初めて、旧キー全削除・停止・各種失効を<b>同じトランザクション</b>で行う（運用者が実行しただけではアカウントに何も起きない）。
/// 完了は<b>1つのBEGIN IMMEDIATEトランザクション</b>で、challenge・グラントの一回限りの消費／再有効化／新しいキーの保存／操作の完了／監査を行い、
/// 1つでも条件（行数）に合わなければ全体を巻き戻す。完了してもログインCookieは発行しない（利用者は新しいキーで通常どおりログインする）。
/// 監査は<c>PasskeyRecoveryAudits</c>に書く。完了は操作の履歴（<c>Audits</c>）へも1行書く（開始・取消は <c>PasskeyRecoveryService</c>）。
/// </summary>
public sealed class PasskeyRecoveryCompletionService(
    ApplicationDbContext db,
    IUserStore<ApplicationUser> userStore,
    TimeProvider clock,
    IOptions<PasskeyRecoveryOptions> options,
    IOptions<HostEmergencyRecoveryOptions> hostOptions,
    ILogger<PasskeyRecoveryCompletionService> logger,
    ISemEmailSender? mail = null,
    IAuthMailTemplates? templates = null)
{
    public const string GrantPurpose = "passkey-recovery-grant:";
    public const string CreationPurpose = "passkey-recovery-creation:";
    public const string SelfPurpose = "RecoveryUser";
    public const string DefaultKeyName = "復旧後のパスキー";
    const int MaxRetained = 20;

    PasskeyRecoveryOptions Options => options.Value;
    long Now => clock.GetUtcNow().ToUnixTimeSeconds();
    static string Hash(string purpose, string value) => AuthenticationSession.Hash(purpose + value);
    static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    static DateTimeOffset At(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix);
    public static string CreationHash(string challenge) => Hash(CreationPurpose, challenge);

    sealed record Snapshot(PasskeyRecoveryOperation Op, string UserName, string DisplayName, string Email);

    /// <summary>
    /// 操作行とユーザーの整合を確認する（confirm・status・options・completeで共通）。外れたらnull（理由は区別しない）。
    /// 管理者起点（またはホスト運用者起点）・停止中・メール確認済み・stampが操作の記録と一致・<b>保存済みメールが開始時と同じ</b>、であること。
    /// 管理者起点は特権アカウント（Bootstrap）でないこと。ホスト運用者起点の<b>確認前（HostPrepared）</b>はアカウントを何も変えていないため、
    /// 「有効＝この復旧がまだ停止していない」（初回）か「停止中＝この復旧が前回の確認で停止した」（再発行）のどちらかだけを許す。
    /// </summary>
    async Task<Snapshot?> LoadAsync(PasskeyRecoveryOperation? op, long now, string expectedStatus, CancellationToken ct)
    {
        var host = op is { RecoveryMode: HostEmergencyRecovery.Mode, ActorType: HostEmergencyRecovery.ActorType };
        if (op is null || (op.RecoveryMode != "Administrator" && !host) || op.Status != expectedStatus || op.ExpiresAt <= now) return null;
        // ホスト運用者起点はHostPrepared→EmailConfirmedだけ。管理者起点にHostPreparedは無い（行の状態が食い違っていれば拒否）。
        if (host ? expectedStatus is not (HostEmergencyRecovery.PreparedStatus or "EmailConfirmed") : expectedStatus == HostEmergencyRecovery.PreparedStatus) return null;
        var preparing = host && expectedStatus == HostEmergencyRecovery.PreparedStatus;
        if (!preparing && !op.DisabledForRecovery) return null;
        var u = await db.Users.AsNoTracking().Where(x => x.Id == op.UserId)
            .Select(x => new { x.UserName, x.DisplayName, x.Email, x.NormalizedEmail, x.Enabled, x.EmailConfirmed, x.Bootstrap, x.SecurityStamp }).SingleOrDefaultAsync(ct);
        if (u is null || (preparing ? u.Enabled == op.DisabledForRecovery : u.Enabled) || !u.EmailConfirmed || (u.Bootstrap && !host) || string.IsNullOrEmpty(u.Email) || string.IsNullOrEmpty(u.NormalizedEmail) || u.UserName is null ||
            string.IsNullOrEmpty(u.SecurityStamp) || u.SecurityStamp != op.SecurityStamp ||
            Hash(PasskeyRecoveryService.OriginalPurpose, u.NormalizedEmail) != op.EmailHash) return null;
        return new Snapshot(op, u.UserName, u.DisplayName, u.Email);
    }

    // ---- 1. confirm ------------------------------------------------------------------------

    /// <summary>
    /// 復旧リンクのトークンを<b>一回限り</b>で消費し、短期のグラントを作る。利用者のボタン操作でだけ呼ぶこと
    /// （リンクを開いただけ・statusでは消費しない＝メールのプリフェッチで失効しない）。
    /// 失敗の理由（誤り・期限切れ・使用済み・別操作・別フローのトークン・ホスト運用者起点・メール変更・stamp更新）は区別しない。
    /// トークンで操作を特定できた失敗だけ、その操作の失敗として永続して数える（上限でExpired）。
    /// </summary>
    public async Task<RecoveryConfirmation?> ConfirmAsync(string token, CancellationToken ct)
    {
        token = token.Trim();
        if (token.Length is < 1 or > 128 || token.Any(char.IsControl)) return null;
        var tokenHash = Hash(PasskeyRecoveryService.TokenPurpose, token);
        string? failedOperation = null, failedUser = null;
        var confirmation = await WriteAsync<RecoveryConfirmation?>(async () =>
        {
            try
            {
                var now = Now;
                var op = await db.PasskeyRecoveryOperations.AsNoTracking().SingleOrDefaultAsync(o => o.TokenHash == tokenHash, ct);
                if (op is null) return (null, false);
                if (op.Status == HostEmergencyRecovery.PreparedStatus && op.RecoveryMode == HostEmergencyRecovery.Mode) return await ConfirmHostPreparedAsync(op, tokenHash, now, ct);
                if (op.Status == "Pending" && op.RecoveryMode == "Administrator") { failedOperation = op.Id; failedUser = op.UserId; } // 失敗なら数える（成功なら下で外す）
                var snap = await LoadAsync(op, now, "Pending", ct);
                if (snap is null || op.AdminId is null) return (null, false);

                // ① トークンの一回限りの消費（条件付きUPDATE）。グラントは確認時刻から短期、ただし復旧リンクの全体期限を超えない。
                var nonce = NewToken();
                var grantExpires = Math.Min(op.ExpiresAt, now + (long)Options.GrantLifetime.TotalSeconds);
                var changed = await db.PasskeyRecoveryOperations.Where(o => o.Id == op.Id && o.TokenHash == tokenHash && o.Status == "Pending" && o.ExpiresAt > now &&
                        o.DisabledForRecovery && o.RecoveryMode == "Administrator" && o.RowVersion == op.RowVersion)
                    .ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, "EmailConfirmed").SetProperty(o => o.TokenHash, (string?)null)
                        .SetProperty(o => o.GrantHash, (string?)Hash(GrantPurpose, nonce)).SetProperty(o => o.CreationChallengeHash, (string?)null)
                        .SetProperty(o => o.EmailVerifiedAt, (long?)now).SetProperty(o => o.GrantExpiresAt, (long?)grantExpires)
                        .SetProperty(o => o.RowVersion, op.RowVersion + 1), ct);
                if (changed != 1) return (null, false);
                // ② 監査（同じトランザクション。トークン・nonce・stampは記録しない）。
                // 監査のActorのCHECKが「管理者」か「ホスト運用者」だけのため、管理者起点はこの復旧を始めた管理者の操作の続きとして記録する（移行を作らない方針）。
                db.PasskeyRecoveryAudits.Add(Audit(op, "RecoveryEmailConfirmed", now));
                // 確認に成功した時点で新しい試行を始める（再開始前の本人側の失敗を持ち越さない）。
                var rate = await db.PasskeyRecoveryRateStates.SingleOrDefaultAsync(r => r.UserId == op.UserId && r.Purpose == SelfPurpose, ct);
                if (rate is not null) { rate.ProofFailures = "[]"; rate.EmailFailures = "[]"; rate.RowVersion = checked(rate.RowVersion + 1); }
                await db.SaveChangesAsync(ct);
                failedOperation = null; failedUser = null;
                return (new RecoveryConfirmation(new RecoveryClaims(op.UserId, op.Id, nonce, snap.Op.SecurityStamp), At(grantExpires)), true);
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException) { return (null, false); }
        }, ct);
        if (confirmation is null && failedOperation is not null) await RecordFailureAsync(failedOperation, failedUser!, email: true, ct);
        return confirmation;
    }

    /// <summary>
    /// ホスト運用者起点（<c>HostPrepared</c>）のトークンを<b>一回限り</b>で消費し、<b>同じトランザクション</b>でアカウントを失効させる。
    /// 旧キーの全削除・停止（<c>Enabled=0</c>・新しいstamp。現在のstampの一致を条件にする）・パスキー追加／削除証明／メール変更の失効・Push紐付けの削除・
    /// 監査（<c>RecoveryHostReset</c>・<c>RecoveryEmailConfirmed</c>）・グラント発行。メール（保存済みの同一アドレス）が変わっている・stampが更新されている場合は何も変えず拒否する。
    /// <c>IsAdmin</c>・<c>Bootstrap</c>・役割・業務データには触れない。途中で1つでも失敗すれば呼び出し元が全体を巻き戻す。
    /// </summary>
    async Task<(RecoveryConfirmation?, bool)> ConfirmHostPreparedAsync(PasskeyRecoveryOperation op, string tokenHash, long now, CancellationToken ct)
    {
        var snap = await LoadAsync(op, now, HostEmergencyRecovery.PreparedStatus, ct);
        if (snap is null || op.BackupId is null) return (null, false);
        var nonce = NewToken();
        var newStamp = Guid.NewGuid().ToString("N");
        var grantExpires = Math.Min(op.ExpiresAt, now + (long)hostOptions.Value.GrantLifetime.TotalSeconds);
        // ① トークンの一回限りの消費（条件付きUPDATE）。以降は停止中の復旧として扱う（DisabledForRecovery）。
        var changed = await db.PasskeyRecoveryOperations.Where(o => o.Id == op.Id && o.TokenHash == tokenHash && o.Status == HostEmergencyRecovery.PreparedStatus && o.ExpiresAt > now &&
                o.RecoveryMode == HostEmergencyRecovery.Mode && o.RowVersion == op.RowVersion)
            .ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, "EmailConfirmed").SetProperty(o => o.TokenHash, (string?)null)
                .SetProperty(o => o.GrantHash, (string?)Hash(GrantPurpose, nonce)).SetProperty(o => o.CreationChallengeHash, (string?)null)
                .SetProperty(o => o.EmailVerifiedAt, (long?)now).SetProperty(o => o.GrantExpiresAt, (long?)grantExpires)
                .SetProperty(o => o.DisabledForRecovery, true).SetProperty(o => o.SecurityStamp, newStamp)
                .SetProperty(o => o.RowVersion, op.RowVersion + 1), ct);
        if (changed != 1) return (null, false);
        // ② 停止。現在のstampの一致（準備後の変更を検知）とメール確認済みを条件に、新しいstampで既存セッション・限定Cookieを失効する。
        var wasEnabled = !op.DisabledForRecovery;
        var disabled = await db.Users.Where(u => u.Id == op.UserId && u.SecurityStamp == op.SecurityStamp && u.EmailConfirmed && u.Enabled == wasEnabled)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Enabled, false).SetProperty(x => x.SecurityStamp, newStamp)
                .SetProperty(x => x.ConcurrencyStamp, Guid.NewGuid().ToString("N")), ct);
        if (disabled != 1) return (null, false);
        // ③ 旧キーをすべて削除（無効化する列が無く、残すと完了後に旧キーが再び使えるため）。
        await db.UserPasskeys.Where(p => p.UserId == op.UserId).ExecuteDeleteAsync(ct);
        // ④ 進行中の他フローの失効（パスキー追加・削除証明・メール変更）。PasskeyRecoveryService（管理者起点の開始）と同じ内容。
        await db.PasskeyAdditions.Where(a => a.UserId == op.UserId && !a.Cancelled && a.CompletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Cancelled, true).SetProperty(a => a.EmailTokenHash, (string?)null)
                .SetProperty(a => a.CreationChallengeHash, (string?)null).SetProperty(a => a.ReauthenticationChallengeHash, (string?)null), ct);
        await db.PasskeyDeletionProofs.Where(p => p.UserId == op.UserId && p.ConsumedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.ConsumedAt, (long?)now).SetProperty(p => p.ChallengeHash, (string?)null), ct);
        await db.EmailChangeOperations.Where(o => o.UserId == op.UserId && o.Status == "Pending")
            .ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, "Invalidated").SetProperty(o => o.TokenHash, (string?)null).SetProperty(o => o.ChallengeHash, (string?)null)
                .SetProperty(o => o.TargetEmailHash, (string?)null).SetProperty(o => o.ProtectedTargetEmail, "").SetProperty(o => o.RowVersion, o => o.RowVersion + 1), ct);
        // ⑤ 旧ユーザーへのPush紐付けの失効。
        await db.PushDevices.Where(d => d.UserId == op.UserId).ExecuteDeleteAsync(ct);
        // ⑥ 監査（同じトランザクション。トークン・nonce・stampは記録しない）。
        db.PasskeyRecoveryAudits.Add(Audit(op, "RecoveryHostReset", now));
        db.PasskeyRecoveryAudits.Add(Audit(op, "RecoveryEmailConfirmed", now));
        // 確認に成功した時点で新しい試行を始める（準備前の本人側の失敗を持ち越さない）。
        var rate = await db.PasskeyRecoveryRateStates.SingleOrDefaultAsync(r => r.UserId == op.UserId && r.Purpose == SelfPurpose, ct);
        if (rate is not null) { rate.ProofFailures = "[]"; rate.EmailFailures = "[]"; rate.RowVersion = checked(rate.RowVersion + 1); }
        await db.SaveChangesAsync(ct);
        return (new RecoveryConfirmation(new RecoveryClaims(op.UserId, op.Id, nonce, newStamp), At(grantExpires)), true);
    }

    /// <summary>監査行。管理者起点は始めた管理者の操作の続き、ホスト運用者起点は運用者（<c>BackupId</c>＝運用者コマンドが作った保全スナップショット）として記録する。</summary>
    static PasskeyRecoveryAudit Audit(PasskeyRecoveryOperation op, string action, long now) =>
        op.RecoveryMode == HostEmergencyRecovery.Mode
            ? new PasskeyRecoveryAudit { OperationId = op.Id, AdminId = null, ActorType = HostEmergencyRecovery.ActorType, ActorId = op.ActorId, BackupId = op.BackupId, TargetUserId = op.UserId, Action = action, Reason = op.Reason, At = now }
            : new PasskeyRecoveryAudit { OperationId = op.Id, AdminId = op.AdminId, ActorType = "Administrator", ActorId = op.AdminId ?? "", BackupId = null, TargetUserId = op.UserId, Action = action, Reason = op.Reason, At = now };

    // ---- 2. 限定セッションの検証（status・options・complete 共通）----------------------------------

    /// <summary>グラント・操作・ユーザー状態・stamp・保存済みメールを毎回DBで確認する。1つでも外れたらnull（理由は区別しない）。</summary>
    public async Task<RecoveryView?> ValidateAsync(RecoveryClaims c, CancellationToken ct)
    {
        var now = Now;
        var op = await db.PasskeyRecoveryOperations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == c.OperationId && o.UserId == c.UserId, ct);
        if (op is null || op.GrantHash != Hash(GrantPurpose, c.Nonce) || op.GrantExpiresAt is not { } grantExpires || grantExpires <= now) return null;
        var snap = await LoadAsync(op, now, "EmailConfirmed", ct);
        if (snap is null || snap.Op.SecurityStamp != c.Stamp) return null;
        return new RecoveryView(c.UserId, snap.UserName, snap.DisplayName, At(Math.Min(grantExpires, op.ExpiresAt)));
    }

    // ---- 3. passkey-options ----------------------------------------------------------------

    /// <summary>
    /// 作成optionsのchallengeのハッシュを操作行へ保存する（グラントが有効なときだけ。一回限り・最新の1件だけ有効）。
    /// 0行（グラント失効・取消など）ならfalse。
    /// </summary>
    public async Task<bool> StoreCreationChallengeAsync(RecoveryClaims c, string challenge, CancellationToken ct)
    {
        var now = Now; var grant = Hash(GrantPurpose, c.Nonce); var hash = CreationHash(challenge);
        return await db.PasskeyRecoveryOperations.Where(o => o.Id == c.OperationId && o.UserId == c.UserId && o.Status == "EmailConfirmed" && o.GrantHash == grant &&
                o.GrantExpiresAt > now && o.ExpiresAt > now && o.DisabledForRecovery && (o.RecoveryMode == "Administrator" || o.RecoveryMode == HostEmergencyRecovery.Mode))
            .ExecuteUpdateAsync(u => u.SetProperty(o => o.CreationChallengeHash, (string?)hash).SetProperty(o => o.RowVersion, o => o.RowVersion + 1), ct) == 1;
    }

    // ---- 4. complete -----------------------------------------------------------------------

    /// <summary>
    /// challenge・グラントの一回限りの消費／再有効化／新しいキーの保存／操作の完了／監査を1つのIMMEDIATEトランザクションで行う。
    /// どれか1つでも0行・衝突なら全体を巻き戻す（同時に完了しても成功は1件だけ）。成功後に完了通知（リンク無し・保存済みアドレスのみ）を直接送信する。
    /// </summary>
    public async Task<bool> CompleteAsync(RecoveryClaims c, string challenge, UserPasskeyInfo passkey, CancellationToken ct)
    {
        string? address = null;
        var ok = await WriteAsync(async () =>
        {
            try
            {
                var now = Now;
                var op = await db.PasskeyRecoveryOperations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == c.OperationId && o.UserId == c.UserId, ct);
                if (op is null || op.GrantHash != Hash(GrantPurpose, c.Nonce) || op.CreationChallengeHash != CreationHash(challenge)) return (false, false);
                var snap = await LoadAsync(op, now, "EmailConfirmed", ct); // 確認後のメール変更・stamp更新を検知
                var host = op.RecoveryMode == HostEmergencyRecovery.Mode;
                if (snap is null || snap.Op.SecurityStamp != c.Stamp || (!host && op.AdminId is null)) return (false, false);
                // ① challengeとグラントの一回限りの消費、操作の完了、トークン・グラント・challengeのハッシュの消去（条件付きUPDATE）。
                var done = await db.PasskeyRecoveryOperations.Where(o => o.Id == op.Id && o.UserId == c.UserId && o.Status == "EmailConfirmed" && o.GrantHash == op.GrantHash &&
                        o.GrantExpiresAt > now && o.ExpiresAt > now && o.CreationChallengeHash == op.CreationChallengeHash && o.DisabledForRecovery &&
                        (o.RecoveryMode == "Administrator" || o.RecoveryMode == HostEmergencyRecovery.Mode) && o.RowVersion == op.RowVersion)
                    .ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, "Completed").SetProperty(o => o.DisabledForRecovery, false)
                        .SetProperty(o => o.TokenHash, (string?)null).SetProperty(o => o.GrantHash, (string?)null).SetProperty(o => o.CreationChallengeHash, (string?)null)
                        .SetProperty(o => o.RowVersion, op.RowVersion + 1), ct);
                if (done != 1) return (false, false);
                // ② 既存のCredential IDを上書きしない（標準ストアのAddOrUpdateは同IDを別ユーザーへ付け替え得るため）。旧キーは開始時に削除済みで、残っていれば拒否。
                var credentialId = passkey.CredentialId;
                if (await db.UserPasskeys.AnyAsync(p => p.CredentialId == credentialId || p.UserId == c.UserId, ct)) return (false, false);
                if (userStore is not IUserPasskeyStore<ApplicationUser> passkeys) return (false, false);
                // ③ 再有効化。新しいstampで、残る限定Cookie・旧セッションを無効にする。メールは保存済みのまま（EmailConfirmed=1）。
                var newStamp = Guid.NewGuid().ToString("N");
                if (await db.Users.Where(u => u.Id == c.UserId && !u.Enabled && u.EmailConfirmed && (host || !u.Bootstrap) && u.SecurityStamp == c.Stamp)
                        .ExecuteUpdateAsync(u => u.SetProperty(x => x.Enabled, true).SetProperty(x => x.SecurityStamp, newStamp)
                            .SetProperty(x => x.ConcurrencyStamp, Guid.NewGuid().ToString("N")), ct) != 1) return (false, false);
                // ④ 新しいキーを標準ストア経由で保存。
                passkey.Name = DefaultKeyName;
                await passkeys.AddOrUpdatePasskeyAsync(new ApplicationUser { Id = c.UserId }, passkey, ct);
                // ⑤ 本人側の失敗の記録を消す（完了した操作の持ち越しをしない）。
                var rate = await db.PasskeyRecoveryRateStates.SingleOrDefaultAsync(r => r.UserId == c.UserId && r.Purpose == SelfPurpose, ct);
                if (rate is not null) { rate.ProofFailures = "[]"; rate.EmailFailures = "[]"; rate.RowVersion = checked(rate.RowVersion + 1); }
                // ⑥ 監査（同じトランザクション。トークン・資格情報・stampは記録しない）。
                db.PasskeyRecoveryAudits.Add(Audit(op, "RecoveryCompleted", now));
                db.Audits.Add(new Audit
                {
                    ActorId = c.UserId, Action = PasskeyRecoveryService.CompletedAuditAction, EntityId = "recovery:" + op.Id, At = now,
                    Detail = "パスキー復旧の完了（新しいパスキーを登録し、アカウントを再開）"
                });
                await db.SaveChangesAsync(ct);
                address = snap.Email;
                return (true, true);
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException) { return (false, false); } // 例外本文（Credential ID等）は記録しない。全体を巻き戻す。
        }, ct);
        if (!ok || address is null) return false;
        await SendNoticeAsync(address, SemMessageId.For("passkey-recovery-completed", c.OperationId), "SEM パスキーの復旧が完了しました", CompletedBody(), ct);
        return true;
    }

    // ---- 失敗の永続 ------------------------------------------------------------------------

    static List<long> Recent(string json, long now, TimeSpan window)
    {
        long[] times;
        try { times = JsonSerializer.Deserialize<long[]>(json) ?? []; } catch (JsonException) { times = []; }
        var from = now - (long)window.TotalSeconds;
        return times.Where(t => t > from).Order().TakeLast(MaxRetained).ToList();
    }

    /// <summary>
    /// 本人側の失敗を永続して数える（巻き戻したトランザクションとは別に書く）。窓の中で上限に達したら、
    /// 進行中（Pending・EmailConfirmed）の操作をExpiredにしてトークン・グラント・challengeを消す。<b>アカウントは無効のまま</b>（管理者が再開始する）。
    /// </summary>
    public async Task RecordFailureAsync(string operationId, string userId, bool email, CancellationToken ct) =>
        await WriteAsync(async () =>
        {
            try
            {
                var now = Now;
                var rate = await db.PasskeyRecoveryRateStates.SingleOrDefaultAsync(r => r.UserId == userId && r.Purpose == SelfPurpose, ct);
                if (rate is null) { rate = new PasskeyRecoveryRateState { UserId = userId, Purpose = SelfPurpose }; db.PasskeyRecoveryRateStates.Add(rate); }
                var column = Recent(email ? rate.EmailFailures : rate.ProofFailures, now, Options.UserFailureWindow);
                var next = JsonSerializer.Serialize(column.Append(now).TakeLast(MaxRetained));
                if (email) rate.EmailFailures = next; else rate.ProofFailures = next;
                rate.RowVersion = checked(rate.RowVersion + 1);
                await db.SaveChangesAsync(ct);
                var total = Recent(rate.EmailFailures, now, Options.UserFailureWindow).Count + Recent(rate.ProofFailures, now, Options.UserFailureWindow).Count;
                if (total >= Options.MaxUserFailures)
                    await db.PasskeyRecoveryOperations.Where(o => o.Id == operationId && o.UserId == userId && (o.Status == "Pending" || o.Status == "EmailConfirmed"))
                        .ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, "Expired").SetProperty(o => o.TokenHash, (string?)null).SetProperty(o => o.GrantHash, (string?)null)
                            .SetProperty(o => o.CreationChallengeHash, (string?)null).SetProperty(o => o.RowVersion, o => o.RowVersion + 1), ct);
                return (0, true);
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException) { return (0, false); }
        }, ct);

    // ---- メール ----------------------------------------------------------------------------

    // リンクは入れない。管理者の名前・理由・IDも出さない。宛先は保存済みアドレスだけ。
    static string CompletedBody() =>
        "SEM のアカウントのパスキーの復旧が完了し、新しいパスキーが登録されました。以降は新しいパスキーでログインできます。\n\n" +
        "心当たりがない場合は、すぐに管理者へ連絡してください。\n";

    /// <summary>本人宛の知らせ（リンクなし）。保存された編集文面があればそれで、無ければ現行の文面で送る。</summary>
    async Task SendNoticeAsync(string recipient, string messageId, string subject, string body, CancellationToken ct)
    {
        if (!SemMail.IsAvailable(mail)) return;
        var (s, b) = await AuthMailComposer.ComposeAsync(templates, AuthMailKinds.RecoveryCompleted, AuthMailComposer.NoValues, subject, body, ct);
        await SendAsync(recipient, messageId, s, b, ct);
    }

    /// <summary>送信はコミット後。失敗しても確定を取り消さず、結果の種別だけを記録する（宛先・本文・トークンは出さない）。</summary>
    async Task SendAsync(string recipient, string messageId, string subject, string body, CancellationToken ct)
    {
        if (!SemMail.IsAvailable(mail)) return;
        try
        {
            var outcome = await mail.SendAsync(new OutgoingEmail(messageId, recipient, subject, body), ct);
            if (outcome != EmailSendOutcome.Accepted) logger.LogInformation("SEM_PASSKEY_RECOVERY_COMPLETE_MAIL outcome={Outcome}", outcome);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("SEM_PASSKEY_RECOVERY_COMPLETE_MAIL outcome=Exception type={Type}", e.GetType().Name);
        }
    }

    // ---- IMMEDIATE トランザクション ------------------------------------------------------------
    // PasskeyRecoveryService・JoinServiceと同じ流儀（BEGIN IMMEDIATEで書込みを直列化）。共通化はせず複製している
    // （既存の静的検査が各サービス内の記述を見るため）。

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
