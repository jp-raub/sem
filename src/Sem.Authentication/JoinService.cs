using System.ComponentModel.DataAnnotations;
using System.Net.Mail;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
namespace Sem.Authentication;

/// <summary>
/// 招待登録の調整値。いずれも正本で未確定の<b>暫定値</b>（旧実装の値を踏襲）。確定時はここだけを変える。
/// </summary>
public sealed class JoinOptions
{
    /// <summary>メール確認トークンの有効期間（暫定: 1時間）。</summary>
    public TimeSpan EmailTicketLifetime { get; set; } = TimeSpan.FromHours(1);
    /// <summary>メール確認後の登録用セッションの有効期間（暫定: 20分）。延長しない。</summary>
    public TimeSpan EnrollmentLifetime { get; set; } = TimeSpan.FromMinutes(20);
    /// <summary>同一ユーザーへ有効期間内に発行できる確認チケット数（暫定: 3）。超える開始は同一応答のまま送信しない。</summary>
    public int MaxTicketsPerUser { get; set; } = 3;
    /// <summary>登録済みアドレス宛の通知メールを同じ利用者へ送る最短間隔（暫定: 1時間）。</summary>
    public TimeSpan NoticeInterval { get; set; } = TimeSpan.FromHours(1);
    /// <summary>startのIP別上限（暫定: 10分あたり10回）。</summary>
    public int StartPermitLimit { get; set; } = 10;
    public TimeSpan StartWindow { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>start以外のIP別上限（暫定: 1分あたり60回）。</summary>
    public int ActionPermitLimit { get; set; } = 60;
    public TimeSpan ActionWindow { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// パスキー作成の暗号検証の境界。既定は標準Identityを呼ぶ<see cref="IdentityPasskeyEnrollment"/>。
/// 検査用の固定結果実装はtestsだけに置く（製品へ登録しない）。
/// </summary>
public interface IPasskeyEnrollment
{
    /// <summary>navigator.credentials.createへ渡すoptions JSON（challenge・RP・UV必須を含む）。</summary>
    Task<string> CreateOptionsAsync(PasskeyUserEntity user);
    /// <summary>attestation（challenge・Origin・RP・署名・UV）の検証。</summary>
    Task<PasskeyAttestationResult> VerifyAsync(string credentialJson);
}

/// <summary>標準のIdentityパスキーAPIだけを呼ぶ。独自の暗号検証を持たない。</summary>
public sealed class IdentityPasskeyEnrollment(SignInManager<ApplicationUser> signin) : IPasskeyEnrollment
{
    public Task<string> CreateOptionsAsync(PasskeyUserEntity user) => signin.MakePasskeyCreationOptionsAsync(user);
    public Task<PasskeyAttestationResult> VerifyAsync(string credentialJson) => signin.PerformPasskeyAttestationAsync(credentialJson);
}

/// <summary>登録済みアドレス宛の通知メールの連打を抑える。メモリ上・有界。再起動で消えてよい（上限は緩和側のみ）。</summary>
public sealed class JoinNoticeThrottle
{
    const int Capacity = 4096;
    readonly object gate = new();
    readonly Dictionary<string, DateTimeOffset> until = [];
    public bool TryEnter(string userId, DateTimeOffset now, TimeSpan interval)
    {
        lock (gate)
        {
            foreach (var key in until.Where(e => e.Value <= now).Select(e => e.Key).ToArray()) until.Remove(key);
            if (until.ContainsKey(userId) || until.Count >= Capacity) return false;
            until[userId] = now + interval;
            return true;
        }
    }
}

public enum JoinStartResult { Accepted, MailUnavailable, InvalidInput, InvalidInvitation }
/// <summary>登録用Cookieのclaim。stampはユーザーのSecurityStamp（再startや有効化で変わり、古いCookieを無効にする）。</summary>
public sealed record JoinEnrollmentClaims(string UserId, string Nonce, string Stamp);
public sealed record JoinEnrollmentView(string UserId, string UserName, string DisplayName, DateTimeOffset ExpiresAt);
public sealed record JoinConfirmation(JoinEnrollmentClaims Claims, DateTimeOffset ExpiresAt);

/// <summary>
/// 招待登録のドメイン処理。メール確認→登録用セッション→パスキー登録で有効化、の順で進める。
/// 人数（Uses）は完了時の1トランザクションだけで消費する。トークンは平文保存せずSHA-256大文字16進で保存し、
/// 用途の接頭辞で取り違えを防ぐ。書込みはIMMEDIATEトランザクションで直列化する。
/// </summary>
public sealed class JoinService(
    ApplicationDbContext db,
    ILookupNormalizer normalizer,
    IUserStore<ApplicationUser> userStore,
    AuthenticationSettings settings,
    TimeProvider clock,
    IOptions<JoinOptions> options,
    JoinNoticeThrottle throttle,
    ILogger<JoinService> logger,
    ISemEmailSender? mail = null,
    IAuthMailTemplates? templates = null)
{
    public const string EmailPurpose = "join-email:";
    public const string EnrollmentPurpose = "join-enroll:";
    const int MaxNameLength = 60, MaxReadingLength = 100, MaxEmailLength = 254, MaxInviteLength = 128;

    /// <summary>メール送信が実際に使える配置か。未設定（Disabled・未登録）なら開始しない。</summary>
    public bool MailAvailable => SemMail.IsAvailable(mail);

    long Now => clock.GetUtcNow().ToUnixTimeSeconds();
    static string Hash(string purpose, string token) => AuthenticationSession.Hash(purpose + token);
    static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    static bool Usable(Invitation? i, long now) =>
        i is { Disabled: false, RevokedAt: null } && i.Limit > 0 && i.Expires > now && i.Uses < i.Limit;

    // ---- 1. start --------------------------------------------------------------------------

    /// <summary>
    /// 招待確認→登録途中ユーザーの作成または再利用→確認チケット発行。人数は消費しない。
    /// 成功・登録済み・再送抑制のいずれも<see cref="JoinStartResult.Accepted"/>で同一に見せる。
    /// </summary>
    public async Task<JoinStartResult> StartAsync(string invite, string name, string reading, string email, CancellationToken ct)
    {
        if (!MailAvailable) return JoinStartResult.MailUnavailable;
        invite = invite.Trim(); name = name.Trim(); reading = reading.Trim(); email = email.Trim().ToLowerInvariant();
        if (invite.Length is < 1 or > MaxInviteLength || invite.Any(char.IsControl) ||
            name.Length is < 1 or > MaxNameLength || name.Any(char.IsControl) ||
            reading.Length is < 1 or > MaxReadingLength || reading.Any(char.IsControl) ||
            !ValidEmail(email))
            return JoinStartResult.InvalidInput;

        OutgoingEmail? outgoing = null;
        string? verifyId = null, verifyLink = null; // 確認メールも、コミット後に文面を作る
        string? noticeId = null; // 登録済みアドレス宛の通知は、コミット後に文面を作る（保存済みの編集文面を読むため）
        JoinStartResult result;
        try { result = await StartCoreAsync(); }
        catch (DbUpdateException) { return JoinStartResult.Accepted; } // 同時開始の一意制約競合など。何も作らず同一応答。

        async Task<JoinStartResult> StartCoreAsync() => await WriteAsync(async () =>
        {
            var now = Now;
            var inviteHash = AuthenticationSession.Hash(invite);
            var invitation = await db.Invitations.AsNoTracking().SingleOrDefaultAsync(i => i.TokenHash == inviteHash, ct);
            if (!Usable(invitation, now)) return (JoinStartResult.InvalidInvitation, false);

            var normalized = normalizer.NormalizeEmail(email)!;
            var candidates = await db.Users.Where(u => u.NormalizedEmail == normalized || u.NormalizedUserName == normalized).ToListAsync(ct);
            if (candidates.Any(u => u.Enabled && u.EmailConfirmed))
            {
                // 登録済みのアドレス。何も作らず、本人宛に通知だけ送る（同一応答のため呼び出し側へは違いを出さない）。
                var owner = candidates.First(u => u.Enabled && u.EmailConfirmed);
                if (throttle.TryEnter(owner.Id, clock.GetUtcNow(), options.Value.NoticeInterval))
                    noticeId = SemMessageId.For("join-notice", Guid.NewGuid().ToString("N"));
                return (JoinStartResult.Accepted, false);
            }

            ApplicationUser user;
            if (candidates.Count == 0)
            {
                user = new ApplicationUser
                {
                    UserName = email, NormalizedUserName = normalized, Email = email, NormalizedEmail = normalized,
                    EmailConfirmed = false, Enabled = false, IsAdmin = false, Bootstrap = false,
                    DisplayName = name, InvitationId = invitation!.Id,
                    SecurityStamp = Guid.NewGuid().ToString("N"), ConcurrencyStamp = Guid.NewGuid().ToString("N")
                };
                db.Users.Add(user);
            }
            else if (candidates.Count == 1 && await IsRegistrationInProgressAsync(candidates[0], ct))
            {
                user = candidates[0];
                var issued = await db.EmailTickets.CountAsync(t => t.UserId == user.Id && t.Expires > now, ct);
                if (issued >= options.Value.MaxTicketsPerUser) return (JoinStartResult.Accepted, false);
                user.DisplayName = name; user.InvitationId = invitation!.Id;
                user.SecurityStamp = Guid.NewGuid().ToString("N"); user.ConcurrencyStamp = Guid.NewGuid().ToString("N");
                // 旧チケットと旧登録用セッションをすべて失効し、期限切れ行を掃除する。
                await db.EmailTickets.Where(t => t.UserId == user.Id && !t.Used).ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true), ct);
                await db.EmailTickets.Where(t => t.UserId == user.Id && t.Expires <= now).ExecuteDeleteAsync(ct);
            }
            else return (JoinStartResult.Accepted, false); // 停止中・初期管理者・パスキー保有など。何も変えず同一応答。

            // 読み方は完了時まで保持する場所が他に無いため、プロフィール行へ置く。
            var profile = await db.UserProfiles.SingleOrDefaultAsync(p => p.UserId == user.Id, ct);
            if (profile is null) db.UserProfiles.Add(new UserProfile { UserId = user.Id, Reading = reading, RowVersion = 1 });
            else { profile.Reading = reading; profile.RowVersion++; }

            var token = NewToken();
            var ticket = new EmailTicket { UserId = user.Id, Hash = Hash(EmailPurpose, token), Expires = now + (long)options.Value.EmailTicketLifetime.TotalSeconds };
            db.EmailTickets.Add(ticket);
            await db.SaveChangesAsync(ct);
            verifyId = SemMessageId.For("join-verify", ticket.Id);
            verifyLink = settings.PublicOrigin + "/#/account/enrollment?token=" + token;
            return (JoinStartResult.Accepted, true);
        }, ct);

        if (noticeId is not null && mail is not null)
        {
            var (subject, body) = await AuthMailComposer.ComposeAsync(templates, AuthMailKinds.JoinNotice,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["site_url"] = settings.PublicOrigin + "/" }, "SEM 登録済みのメールアドレスで登録が試みられました", NoticeBody(), ct);
            outgoing = new OutgoingEmail(noticeId, email, subject, body);
        }

        if (verifyId is not null && verifyLink is not null && mail is not null)
        {
            var (subject, body) = await AuthMailComposer.ComposeAsync(templates, AuthMailKinds.JoinVerify, AuthMailComposer.LinkValues(verifyLink, "1時間"),
                "SEM メールアドレスの確認", VerifyBody(verifyLink), ct);
            outgoing = new OutgoingEmail(verifyId, email, subject, body);
        }

        // 送信はコミット後。失敗しても登録途中の状態は取り消さない（利用者は時間をおいて再試行できる）。
        if (outgoing is not null && mail is not null)
        {
            try
            {
                var outcome = await mail.SendAsync(outgoing, ct);
                if (outcome != EmailSendOutcome.Accepted)
                    logger.LogInformation("SEM_JOIN_MAIL outcome={Outcome}", outcome); // 宛先・本文・トークンは出さない
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("SEM_JOIN_MAIL outcome=Exception type={Type}", e.GetType().Name);
            }
        }
        return result;
    }

    /// <summary>メール形式の検査（運用者コマンドと共有するため公開）。</summary>
    public static bool ValidEmail(string email) =>
        email.Length <= MaxEmailLength && email.Length > 0 && !email.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) &&
        new EmailAddressAttribute().IsValid(email) && MailAddress.TryCreate(email, out var a) && a.Address == email &&
        a.Host.Contains('.'); // ドットの無いホスト名（社内向け表記）は公開メールとして扱わない

    // 登録途中ユーザー: 無効・メール未確認・パスキー0件・初期管理者でない。
    async Task<bool> IsRegistrationInProgressAsync(ApplicationUser u, CancellationToken ct) =>
        !u.Enabled && !u.EmailConfirmed && !u.Bootstrap && !await db.UserPasskeys.AnyAsync(p => p.UserId == u.Id, ct);

    static string VerifyBody(string link) =>
        "SEM への登録を受け付けました。\n\n次のリンクを開き、画面の案内に従ってメールアドレスの確認とパスキーの登録を進めてください。\n" +
        link + "\n\nこのリンクは発行から1時間で無効になります。心当たりがない場合は、このメールを破棄してください。\n";

    string NoticeBody() =>
        "このメールアドレスは SEM にすでに登録されています。\n\n登録のお手続きが試みられましたが、新しいアカウントは作成していません。" +
        "ご自身の操作であれば、次のアドレスからパスキーでログインしてください。\n" + settings.PublicOrigin + "/\n\n" +
        "心当たりがない場合は、何もする必要はありません。\n";

    // ---- 2. confirm ------------------------------------------------------------------------

    /// <summary>
    /// 確認トークンを一回限りで消費し、登録用セッション行を作る。利用者のボタン操作でだけ呼ぶこと
    /// （リンクを開いただけで消費しない＝メールのプリフェッチで失効しない）。失敗の理由は区別しない。
    /// </summary>
    public Task<JoinConfirmation?> ConfirmAsync(string token, CancellationToken ct)
    {
        token = token.Trim();
        if (token.Length is < 1 or > 128 || token.Any(char.IsControl)) return Task.FromResult<JoinConfirmation?>(null);
        return WriteAsync<JoinConfirmation?>(async () =>
        {
            var now = Now; var hash = Hash(EmailPurpose, token);
            var changed = await db.EmailTickets.Where(t => t.Hash == hash && !t.Used && t.Expires > now)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true), ct);
            if (changed != 1) return (null, false);
            var userId = await db.EmailTickets.AsNoTracking().Where(t => t.Hash == hash).Select(t => t.UserId).SingleAsync(ct);
            var user = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.Id, u.Enabled, u.EmailConfirmed, u.Bootstrap, u.InvitationId, u.SecurityStamp }).SingleOrDefaultAsync(ct);
            if (user is null || user.Enabled || user.EmailConfirmed || user.Bootstrap || user.SecurityStamp is null ||
                await db.UserPasskeys.AnyAsync(p => p.UserId == userId, ct)) return (null, false);
            // 確認の時点で招待をもう一度確認する（失効・満員なら確認を消費しない）。
            var invitation = user.InvitationId is null ? null : await db.Invitations.AsNoTracking().SingleOrDefaultAsync(i => i.Id == user.InvitationId, ct);
            if (!Usable(invitation, now)) return (null, false);
            var nonce = NewToken();
            var expires = now + (long)options.Value.EnrollmentLifetime.TotalSeconds;
            db.EmailTickets.Add(new EmailTicket { UserId = userId, Hash = Hash(EnrollmentPurpose, nonce), Expires = expires });
            await db.SaveChangesAsync(ct);
            return (new JoinConfirmation(new JoinEnrollmentClaims(userId, nonce, user.SecurityStamp), DateTimeOffset.FromUnixTimeSeconds(expires)), true);
        }, ct);
    }

    // ---- 3. 登録用セッションの検証（status・options・complete 共通）-----------------------------

    /// <summary>
    /// 登録用セッションの行・ユーザー状態・stamp・招待を毎回確認する。1つでも外れたらnull（理由は区別しない）。
    /// <paramref name="checkInvitation"/> を false にすると招待の使用可否（満員・期限・失効）だけを省く。
    /// complete の入口専用：満員・失効の最終判定はIMMEDIATEトランザクション内（CompleteAsync）に任せ、
    /// 並行完了の敗者が到着順で401にも400にもならず、常に400（一様な拒否）になるようにする。
    /// </summary>
    public async Task<JoinEnrollmentView?> ValidateAsync(JoinEnrollmentClaims c, CancellationToken ct, bool checkInvitation = true)
    {
        var now = Now; var hash = Hash(EnrollmentPurpose, c.Nonce);
        var expires = await db.EmailTickets.AsNoTracking().Where(t => t.Hash == hash && t.UserId == c.UserId && !t.Used && t.Expires > now)
            .Select(t => (long?)t.Expires).SingleOrDefaultAsync(ct);
        if (expires is null) return null;
        var user = await db.Users.AsNoTracking().Where(u => u.Id == c.UserId)
            .Select(u => new { u.Id, u.UserName, u.DisplayName, u.Enabled, u.EmailConfirmed, u.Bootstrap, u.InvitationId, u.SecurityStamp }).SingleOrDefaultAsync(ct);
        if (user is null || user.Enabled || user.EmailConfirmed || user.Bootstrap || user.SecurityStamp != c.Stamp || user.UserName is null ||
            await db.UserPasskeys.AnyAsync(p => p.UserId == c.UserId, ct)) return null;
        if (checkInvitation)
        {
            var invitation = user.InvitationId is null ? null : await db.Invitations.AsNoTracking().SingleOrDefaultAsync(i => i.Id == user.InvitationId, ct);
            if (!Usable(invitation, now)) return null;
        }
        return new JoinEnrollmentView(user.Id, user.UserName, user.DisplayName, DateTimeOffset.FromUnixTimeSeconds(expires.Value));
    }

    // ---- 4. complete -----------------------------------------------------------------------

    /// <summary>
    /// 有効化・人数消費・パスキー保存を1つのIMMEDIATEトランザクションで行う。
    /// 条件付きUPDATEが1行でも0行ならすべて巻き戻す（容量1の招待へ同時に完了しても成功は1件だけ）。
    /// </summary>
    /// <summary>監査の操作名・対象・変更内容（固定文。画面側の同じ文字列は <c>EventAuditReader</c> の表）。</summary>
    public const string CompletedAction = "JoinCompleted", CompletedEntityPrefix = "invitation:",
        CompletedDetail = "招待からの登録を完了（メール確認・パスキー登録・有効化・招待の人数を1人分消費）";

    public async Task<bool> CompleteAsync(JoinEnrollmentClaims c, UserPasskeyInfo passkey, CancellationToken ct)
    {
        if (!await CompleteCoreAsync(c, passkey, ct)) return false;
        await SendCompletedNoticeAsync(c.UserId, ct); // コミット後。送れなくても完了は取り消さない（アカウント新規登録の完了。メールのみ・強制）
        return true;
    }

    /// <summary>登録の完了を本人へ知らせる（リンクなし）。送信の成否は完了に影響させず、宛先・本文は記録しない。</summary>
    async Task SendCompletedNoticeAsync(string userId, CancellationToken ct)
    {
        if (mail is null) return;
        try
        {
            var email = await db.Users.AsNoTracking().Where(u => u.Id == userId && u.Enabled && u.EmailConfirmed).Select(u => u.Email).SingleOrDefaultAsync(ct);
            if (string.IsNullOrEmpty(email)) return;
            var (subject, body) = await AuthMailComposer.ComposeAsync(templates, AuthMailKinds.JoinCompleted, AuthMailComposer.NoValues,
                "SEM アカウントの登録が完了しました", "SEM のアカウントの登録が完了しました。以降は、登録したパスキーでログインできます。\n\n心当たりがない場合は、管理者へ連絡してください。\n", ct);
            await mail.SendAsync(new OutgoingEmail(SemMessageId.For("join-completed", userId), email, subject, body), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException) { /* 完了は確定済み。種別も出さず握りつぶす（宛先・本文を記録しない） */ }
    }

    Task<bool> CompleteCoreAsync(JoinEnrollmentClaims c, UserPasskeyInfo passkey, CancellationToken ct) =>
        WriteAsync(async () =>
        {
            try
            {
                if (await ValidateAsync(c, ct) is null) return (false, false); // 完了直前の再確認（失効・満員・stamp）
                var now = Now; var hash = Hash(EnrollmentPurpose, c.Nonce);
                // ① 登録用セッションの一回限り消費
                if (await db.EmailTickets.Where(t => t.Hash == hash && t.UserId == c.UserId && !t.Used && t.Expires > now)
                        .ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true), ct) != 1) return (false, false);
                // ② 有効化。stampも更新し、残る登録用Cookieを無効にする。
                var newStamp = Guid.NewGuid().ToString("N");
                if (await db.Users.Where(u => u.Id == c.UserId && !u.Enabled && !u.EmailConfirmed && !u.Bootstrap && u.SecurityStamp == c.Stamp)
                        .ExecuteUpdateAsync(u => u.SetProperty(x => x.Enabled, true).SetProperty(x => x.EmailConfirmed, true)
                            .SetProperty(x => x.SecurityStamp, newStamp).SetProperty(x => x.ConcurrencyStamp, Guid.NewGuid().ToString("N")), ct) != 1) return (false, false);
                // ③ 人数の消費（開始時には消費していない）
                var invitationId = await db.Users.AsNoTracking().Where(u => u.Id == c.UserId).Select(u => u.InvitationId).SingleAsync(ct);
                if (await db.Invitations.Where(i => i.Id == invitationId && !i.Disabled && i.RevokedAt == null && i.Limit > 0 && i.Expires > now && i.Uses < i.Limit)
                        .ExecuteUpdateAsync(u => u.SetProperty(i => i.Uses, i => i.Uses + 1), ct) != 1) return (false, false);
                // ④ パスキー（標準ストア経由）とプロフィール行
                if (userStore is not IUserPasskeyStore<ApplicationUser> passkeys) return (false, false);
                await passkeys.AddOrUpdatePasskeyAsync(new ApplicationUser { Id = c.UserId }, passkey, ct);
                // ⑤ 監査（QN04＝A。同じトランザクション。操作者は登録した本人、対象は招待。メール・表示名・トークン・資格情報は書かない）
                db.Audits.Add(new Audit { ActorId = c.UserId, Action = CompletedAction, EntityId = CompletedEntityPrefix + invitationId, At = now, Detail = CompletedDetail });
                if (!await db.UserProfiles.AnyAsync(p => p.UserId == c.UserId, ct))
                    db.UserProfiles.Add(new UserProfile { UserId = c.UserId, Reading = "", RowVersion = 1 });
                await db.SaveChangesAsync(ct);
                return (true, true);
            }
            catch (DbUpdateException)
            {
                return (false, false); // 例外本文（資格情報IDなど）は記録しない。全体を巻き戻す。
            }
        }, ct);

    // ---- IMMEDIATE トランザクション ------------------------------------------------------------

    async Task<T> WriteAsync<T>(Func<Task<(T Result, bool Commit)>> body, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、読んだ状態と更新の間に他の完了が割り込まない。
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
