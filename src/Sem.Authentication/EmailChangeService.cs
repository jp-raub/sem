using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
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

/// <summary>メール変更手続きの現在の段階。stageは reauthentication（再認証待ち）／email（新アドレスでの確認待ち）。</summary>
public sealed record EmailChangeView(string Id, string Stage, DateTimeOffset ExpiresAt);
/// <summary>変更の開始（再認証用options）。Optionsは標準Identityが作ったJSONをそのまま渡す。</summary>
public sealed record EmailChangeStart(string Id, string Options, DateTimeOffset ExpiresAt);
public sealed record EmailChangeReauthenticated(EmailChangeView Change, bool MailAccepted);

/// <summary>
/// メールアドレス変更のドメイン処理。暗号検証は<see cref="IPasskeyReauthentication"/>に委ね、独自実装を持たない。
/// 状態遷移は<c>EmailChangeOperations</c>の条件付きUPDATE（1行でなければ拒否）で行い、複数の書込みを伴う操作はBEGIN IMMEDIATEで直列化する。
/// トークン・challenge・アドレスは平文保存しない（用途接頭辞付きSHA-256。新アドレスの復元用だけDataProtectionで保護）。
/// 新アドレスの存否は<c>begin</c>では見ず、再認証後に確認し、使用中でも応答を同じにする（宛先へだけリンク無しの通知を送る）。
/// 監査（Audits）・アウトボックス（EmailChangeMail）はこのPRでは使わない。
/// </summary>
public sealed class EmailChangeService(
    ApplicationDbContext db,
    IPasskeyReauthentication reauthentication,
    ILookupNormalizer normalizer,
    IDataProtectionProvider protection,
    AuthenticationSettings settings,
    TimeProvider clock,
    IOptions<EmailChangeOptions> options,
    ILogger<EmailChangeService> logger,
    ISemEmailSender? mail = null,
    IAuthMailTemplates? templates = null,
    IAccountSecurityNotifier? securityNotice = null)
{
    public const string TokenPurpose = "email-change-token:";
    const string OriginalPurpose = "email-change-original:";
    const string TargetPurpose = "email-change-target:";
    const string ChallengePurpose = "email-change-reauth-challenge:";
    const int MaxRetained = 20;

    readonly IDataProtector targetProtector = protection.CreateProtector("SEM.EmailChange.Target.v1");

    /// <summary>メール送信が実際に使える配置か。未設定（Disabled・未登録）なら変更を始めない。</summary>
    public bool MailAvailable => SemMail.IsAvailable(mail);

    EmailChangeOptions Options => options.Value;
    long Now => clock.GetUtcNow().ToUnixTimeSeconds();
    static string Hash(string purpose, string value) => AuthenticationSession.Hash(purpose + value);
    static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    static DateTimeOffset At(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix);
    /// <summary>全ユーザー横断の一意制約から他人の変更先の存在が漏れないよう、本人IDを混ぜる。</summary>
    static string TargetHash(string userId, string normalized) => Hash(TargetPurpose, userId + ":" + normalized);

    sealed record Owner(string Id, string Email, string NormalizedEmail);
    static string OriginalHash(Owner o) => Hash(OriginalPurpose, o.NormalizedEmail);

    // ---- 共通 ------------------------------------------------------------------------------

    /// <summary>有効・メール確認済み・stampが一致する本人。外れたらnull（理由は区別しない）。</summary>
    async Task<Owner?> LoadOwnerAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var u = await db.Users.AsNoTracking().Where(x => x.Id == s.UserId)
            .Select(x => new { x.Id, x.Email, x.NormalizedEmail, x.Enabled, x.EmailConfirmed, x.SecurityStamp }).SingleOrDefaultAsync(ct);
        if (u is not { Enabled: true, EmailConfirmed: true } || u.SecurityStamp != s.Stamp || string.IsNullOrEmpty(u.Email) || string.IsNullOrEmpty(u.NormalizedEmail)) return null;
        return new Owner(u.Id, u.Email, u.NormalizedEmail);
    }

    /// <summary>このセッション・stampの、まだ有効な変更手続き（取消・完了・無効化・期限切れを除く）。</summary>
    IQueryable<EmailChangeOperation> Active(AccountPasskeySession s, long now) =>
        db.EmailChangeOperations.Where(o => o.UserId == s.UserId && o.SessionHash == s.SessionHash && o.Status == "Pending" &&
            o.ExpiresAt > now && o.SecurityStamp == s.Stamp);

    static EmailChangeView View(EmailChangeOperation o) => new(o.Id, o.ReauthenticatedAt is null ? "reauthentication" : "email", At(o.ExpiresAt));

    static List<long> Recent(string json, long now, TimeSpan window)
    {
        long[] times;
        try { times = JsonSerializer.Deserialize<long[]>(json) ?? []; } catch (JsonException) { times = []; }
        var from = now - (long)window.TotalSeconds;
        return times.Where(t => t > from).Order().TakeLast(MaxRetained).ToList();
    }
    bool Exhausted(string json, long now) => Recent(json, now, Options.FailureWindow).Count >= Options.MaxFailures;
    static string Append(List<long> recent, long now) => JsonSerializer.Serialize(recent.Append(now).TakeLast(MaxRetained));
    bool CanSend(EmailChangeRateState r, long now)
    {
        var times = Recent(r.SendTimes, now, Options.SendWindow);
        return times.Count < Options.MaxSends && (times.Count == 0 || times[^1] + (long)Options.SendInterval.TotalSeconds <= now);
    }

    async Task<EmailChangeRateState> RateAsync(string userId, CancellationToken ct)
    {
        var rate = await db.EmailChangeRateStates.SingleOrDefaultAsync(r => r.UserId == userId, ct);
        if (rate is null) { rate = new EmailChangeRateState { UserId = userId }; db.EmailChangeRateStates.Add(rate); }
        return rate;
    }

    Task<int> CancelAsync(IQueryable<EmailChangeOperation> rows, string status, CancellationToken ct) =>
        rows.ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, status).SetProperty(o => o.TokenHash, (string?)null).SetProperty(o => o.ChallengeHash, (string?)null)
            .SetProperty(o => o.TargetEmailHash, (string?)null).SetProperty(o => o.ProtectedTargetEmail, "").SetProperty(o => o.RowVersion, o => o.RowVersion + 1), ct);

    Task<bool> InUseByOthersAsync(string userId, string normalized, CancellationToken ct) =>
        db.Users.AnyAsync(u => u.Id != userId && (u.NormalizedEmail == normalized || u.NormalizedUserName == normalized), ct);

    // ---- state -----------------------------------------------------------------------------

    public async Task<EmailChangeView?> GetStateAsync(AccountPasskeySession s, CancellationToken ct)
    {
        if (await LoadOwnerAsync(s, ct) is not { } owner) return null;
        var row = await Active(s, Now).AsNoTracking().SingleOrDefaultAsync(ct);
        return row is null || row.OriginalEmailHash != OriginalHash(owner) ? null : View(row);
    }

    // ---- 1. begin --------------------------------------------------------------------------

    /// <summary>
    /// 旧い手続きを同じトランザクションで削除（UserIdが一意のため）→新しいIdで保存し、本人の鍵だけを許可したassertion optionsを返す。
    /// 新アドレスの存否はここでは見ない。メール送信が使えない配置ではDBを変えない。
    /// </summary>
    public async Task<AccountPasskeyOutcome<EmailChangeStart>> BeginAsync(AccountPasskeySession s, string rawEmail, CancellationToken ct)
    {
        if (!MailAvailable) return new(AccountPasskeyStatus.MailUnavailable);
        var email = rawEmail.Trim();
        if (!JoinService.ValidEmail(email)) return new(AccountPasskeyStatus.Rejected);
        var normalized = normalizer.NormalizeEmail(email);
        if (string.IsNullOrEmpty(normalized)) return new(AccountPasskeyStatus.Rejected);
        if (await LoadOwnerAsync(s, ct) is not { } owner0) return new(AccountPasskeyStatus.Rejected);
        if (normalized == owner0.NormalizedEmail) return new(AccountPasskeyStatus.Rejected);
        var rate0 = await db.EmailChangeRateStates.AsNoTracking().SingleOrDefaultAsync(r => r.UserId == s.UserId, ct);
        if (rate0 is not null && (Exhausted(rate0.PasskeyFailures, Now) || Exhausted(rate0.VerificationFailures, Now) || !CanSend(rate0, Now)))
            return new(AccountPasskeyStatus.Throttled);

        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == s.UserId, ct);
        var optionsJson = await reauthentication.CreateOptionsAsync(user);
        var challengeHash = Hash(ChallengePurpose, AccountPasskeyService.ChallengeOf(optionsJson));
        var protectedTarget = targetProtector.Protect(email);

        return await WriteAsync<AccountPasskeyOutcome<EmailChangeStart>>(async () =>
        {
            var now = Now;
            if (await LoadOwnerAsync(s, ct) is not { } owner || owner.NormalizedEmail != owner0.NormalizedEmail) return (new(AccountPasskeyStatus.Rejected), false);
            var rate = await RateAsync(s.UserId, ct);
            if (Exhausted(rate.PasskeyFailures, now) || Exhausted(rate.VerificationFailures, now) || !CanSend(rate, now)) return (new(AccountPasskeyStatus.Throttled), false);
            // UserIdが一意のため、旧い手続きは新しいIdで入れ直す（旧トークン・旧challengeは行ごと消える）。
            await db.EmailChangeOperations.Where(o => o.UserId == s.UserId).ExecuteDeleteAsync(ct);
            var expires = now + (long)Options.ChallengeLifetime.TotalSeconds;
            var row = new EmailChangeOperation
            {
                UserId = s.UserId, OriginalEmailHash = OriginalHash(owner), TargetEmailHash = TargetHash(s.UserId, normalized), ProtectedTargetEmail = protectedTarget,
                SecurityStamp = s.Stamp, SessionHash = s.SessionHash, ChallengeHash = challengeHash, ChallengeExpiresAt = expires,
                CreatedAt = now, ExpiresAt = expires, Status = "Pending"
            };
            db.EmailChangeOperations.Add(row);
            await db.SaveChangesAsync(ct);
            return (new(AccountPasskeyStatus.Ok, new EmailChangeStart(row.Id, optionsJson, At(expires))), true);
        }, ct);
    }

    // ---- 2. reauth -------------------------------------------------------------------------

    /// <summary>
    /// challengeを一回限りで消費→assertionを検証（本人一致・UV）→確認期限を「今＋15分」に1回だけ固定し、
    /// 新アドレスが空いていればトークン、使用中ならトークン無し（確認できない）で保存してコミット→送信。
    /// 検証に失敗した手続きは取り消し、失敗回数をユーザー別に数える。送信が失敗しても手続きは残り、再送できる。
    /// </summary>
    public async Task<AccountPasskeyOutcome<EmailChangeReauthenticated>> ReauthenticateAsync(AccountPasskeySession s, string id, string credential, CancellationToken ct)
    {
        if (!MailAvailable) return new(AccountPasskeyStatus.MailUnavailable);
        if (!AccountPasskeyService.TryReadChallenge(credential, out var challenge)) return new(AccountPasskeyStatus.Rejected);
        var now = Now; var challengeHash = Hash(ChallengePurpose, challenge);
        var rate0 = await db.EmailChangeRateStates.AsNoTracking().SingleOrDefaultAsync(r => r.UserId == s.UserId, ct);
        if (rate0 is not null && Exhausted(rate0.PasskeyFailures, now)) return new(AccountPasskeyStatus.Throttled);
        var consumed = await db.EmailChangeOperations.Where(o => o.Id == id && o.UserId == s.UserId && o.SessionHash == s.SessionHash && o.Status == "Pending" &&
                o.ReauthenticatedAt == null && o.ChallengeHash == challengeHash && o.ChallengeExpiresAt > now && o.ExpiresAt > now && o.SecurityStamp == s.Stamp)
            .ExecuteUpdateAsync(u => u.SetProperty(o => o.ChallengeHash, (string?)null).SetProperty(o => o.RowVersion, o => o.RowVersion + 1), ct);
        if (consumed != 1) return new(AccountPasskeyStatus.Rejected);

        PasskeyReauthenticationResult verified;
        try { verified = await reauthentication.VerifyAsync(credential); }
        catch (Exception e) when (e is InvalidOperationException or JsonException or FormatException or ArgumentException)
        {
            await FailReauthAsync(s, id, ct);
            return new(AccountPasskeyStatus.Rejected);
        }
        if (!verified.Succeeded || !verified.UserVerified || verified.UserId != s.UserId)
        {
            await FailReauthAsync(s, id, ct);
            return new(AccountPasskeyStatus.Rejected);
        }

        var dispatch = await DispatchAsync(s, id, firstSend: true, ct);
        if (dispatch.Status != AccountPasskeyStatus.Ok) return new(dispatch.Status);
        var accepted = await SendDispatchAsync(dispatch, ct);
        return new(AccountPasskeyStatus.Ok, new EmailChangeReauthenticated(dispatch.View!, accepted));
    }

    /// <summary>失敗を記録（ユーザー別・操作の作り直しでリセットしない）し、手続きを取り消す。</summary>
    async Task FailReauthAsync(AccountPasskeySession s, string id, CancellationToken ct) =>
        await WriteAsync(async () =>
        {
            var now = Now;
            var rate = await RateAsync(s.UserId, ct);
            rate.PasskeyFailures = Append(Recent(rate.PasskeyFailures, now, Options.FailureWindow), now);
            rate.RowVersion = checked(rate.RowVersion + 1);
            await db.SaveChangesAsync(ct);
            await CancelAsync(db.EmailChangeOperations.Where(o => o.Id == id && o.UserId == s.UserId && o.SessionHash == s.SessionHash && o.Status == "Pending"), "Cancelled", ct);
            return (0, true);
        }, ct);

    // ---- 3. resend -------------------------------------------------------------------------

    /// <summary>確認前だけ。旧トークンを無効にして新トークンを送る。<b>ExpiresAtは変えない</b>（再送で確認期限を延ばせない）。回数・間隔に上限。</summary>
    public async Task<AccountPasskeyOutcome<EmailChangeReauthenticated>> ResendAsync(AccountPasskeySession s, string id, CancellationToken ct)
    {
        if (!MailAvailable) return new(AccountPasskeyStatus.MailUnavailable);
        var dispatch = await DispatchAsync(s, id, firstSend: false, ct);
        if (dispatch.Status != AccountPasskeyStatus.Ok) return new(dispatch.Status);
        var accepted = await SendDispatchAsync(dispatch, ct);
        return new(AccountPasskeyStatus.Ok, new EmailChangeReauthenticated(dispatch.View!, accepted));
    }

    // reauth成功後の初回送信と再送の共通処理。新アドレスの使用中確認・トークン採番・送信回数の記録を1つのIMMEDIATEトランザクションで行う。
    sealed record Dispatch(AccountPasskeyStatus Status, EmailChangeView? View = null, string? Address = null, string? Token = null, string? OperationId = null, long SentAt = 0);

    async Task<Dispatch> DispatchAsync(AccountPasskeySession s, string id, bool firstSend, CancellationToken ct) =>
        await WriteAsync<Dispatch>(async () =>
        {
            var now = Now;
            if (await LoadOwnerAsync(s, ct) is not { } owner) return (new(AccountPasskeyStatus.Rejected), false);
            var row = await Active(s, now).AsNoTracking().SingleOrDefaultAsync(o => o.Id == id, ct);
            if (row is null || row.OriginalEmailHash != OriginalHash(owner)) return (new(AccountPasskeyStatus.Rejected), false); // メール変更で失効
            // 初回: 再認証済みでなく、challengeは消費済み。再送: 再認証済み。
            if (firstSend ? row.ReauthenticatedAt is not null || row.ChallengeHash is not null : row.ReauthenticatedAt is null) return (new(AccountPasskeyStatus.Rejected), false);
            var rate = await RateAsync(s.UserId, ct);
            if (!CanSend(rate, now)) return (new(AccountPasskeyStatus.Throttled), false);
            string address;
            try { address = targetProtector.Unprotect(row.ProtectedTargetEmail); }
            catch (CryptographicException) { return (new(AccountPasskeyStatus.Rejected), false); }
            var normalized = normalizer.NormalizeEmail(address);
            if (string.IsNullOrEmpty(normalized)) return (new(AccountPasskeyStatus.Rejected), false);
            // 使用中でも応答は同じ。トークンは作らず（確認できない）、宛先へは通知だけ送る。
            var token = await InUseByOthersAsync(s.UserId, normalized, ct) ? null : NewToken();
            var expires = firstSend ? now + (long)Options.ConfirmationLifetime.TotalSeconds : row.ExpiresAt;
            var tokenHash = token is null ? null : Hash(TokenPurpose, token);
            var target = db.EmailChangeOperations.Where(o => o.Id == id && o.UserId == s.UserId && o.SessionHash == s.SessionHash && o.Status == "Pending" &&
                o.ExpiresAt > now && o.SecurityStamp == s.Stamp && o.RowVersion == row.RowVersion);
            target = firstSend ? target.Where(o => o.ReauthenticatedAt == null) : target.Where(o => o.ReauthenticatedAt != null);
            var reauthenticatedAt = firstSend ? (long?)now : row.ReauthenticatedAt;
            var changed = await target.ExecuteUpdateAsync(u => u.SetProperty(o => o.ReauthenticatedAt, reauthenticatedAt).SetProperty(o => o.ExpiresAt, expires)
                .SetProperty(o => o.TokenHash, tokenHash).SetProperty(o => o.LastSentAt, (long?)now).SetProperty(o => o.RowVersion, o => o.RowVersion + 1), ct);
            if (changed != 1) return (new(AccountPasskeyStatus.Rejected), false);
            rate.SendTimes = Append(Recent(rate.SendTimes, now, Options.SendWindow), now);
            rate.RowVersion = checked(rate.RowVersion + 1);
            await db.SaveChangesAsync(ct);
            var saved = await db.EmailChangeOperations.AsNoTracking().SingleAsync(o => o.Id == id, ct);
            return (new(AccountPasskeyStatus.Ok, View(saved), address, token, id, now), true);
        }, ct);

    async Task<bool> SendDispatchAsync(Dispatch d, CancellationToken ct) =>
        d.Token is not null
            ? await SendNoticeAsync(d.Address!, SemMessageId.For("email-change-verify", Hash(TokenPurpose, d.Token)), AuthMailKinds.EmailChangeVerify, "SEM メールアドレス変更の確認",
                VerifyBody(settings.PublicOrigin + "/#/account/email?change=" + d.Token), ct, AuthMailComposer.LinkValues(settings.PublicOrigin + "/#/account/email?change=" + d.Token, "15分"))
            : await SendNoticeAsync(d.Address!, SemMessageId.For("email-change-unavailable", d.OperationId + ":" + d.SentAt), AuthMailKinds.EmailChangeUnavailable, "SEM メールアドレス変更について", UnavailableBody(), ct);

    // ---- 4. confirm ------------------------------------------------------------------------

    /// <summary>
    /// <b>利用者のボタン操作でだけ呼ぶ</b>（リンクを開いただけで消費しない＝プリフェッチで失効しない）。
    /// 1つのIMMEDIATEトランザクションで、手続きの完了印（条件付きUPDATE）・重複の再確認・AspNetUsersの更新・
    /// パスキー追加／削除証明の無効化・現在のセッションの失効を行う。どこかで失敗したら全体を巻き戻す。
    /// 確認の失敗はユーザー別に数え、上限で手続きを無効にする。
    /// </summary>
    public async Task<AccountPasskeyOutcome<bool>> ConfirmAsync(AccountPasskeySession s, string token, CancellationToken ct)
    {
        var hash = Hash(TokenPurpose, token);
        Owner? completedOwner = null; string? operationId = null;
        var result = await WriteAsync<AccountPasskeyStatus>(async () =>
        {
            try
            {
                var now = Now;
                if (await LoadOwnerAsync(s, ct) is not { } owner) return (AccountPasskeyStatus.Rejected, false);
                var rate = await RateAsync(s.UserId, ct);
                if (Exhausted(rate.VerificationFailures, now)) return (AccountPasskeyStatus.Throttled, false);
                var row = await Active(s, now).AsNoTracking().SingleOrDefaultAsync(o => o.TokenHash == hash && o.ReauthenticatedAt != null, ct);
                if (row is null || row.OriginalEmailHash != OriginalHash(owner))
                {
                    var failures = Recent(rate.VerificationFailures, now, Options.FailureWindow);
                    rate.VerificationFailures = Append(failures, now);
                    rate.RowVersion = checked(rate.RowVersion + 1);
                    await db.SaveChangesAsync(ct);
                    if (failures.Count + 1 >= Options.MaxFailures)
                        await CancelAsync(db.EmailChangeOperations.Where(o => o.UserId == s.UserId && o.Status == "Pending"), "Invalidated", ct);
                    return (AccountPasskeyStatus.Rejected, true); // 失敗の記録だけを確定する
                }
                string address;
                try { address = targetProtector.Unprotect(row.ProtectedTargetEmail); }
                catch (CryptographicException) { return (AccountPasskeyStatus.Rejected, false); }
                var normalized = normalizer.NormalizeEmail(address);
                if (string.IsNullOrEmpty(normalized)) return (AccountPasskeyStatus.Rejected, false);

                // ① 完了印。トークン・challenge・変更先は同時に消す。1行でなければ全体拒否。
                var marked = await db.EmailChangeOperations.Where(o => o.Id == row.Id && o.UserId == s.UserId && o.TokenHash == hash && o.Status == "Pending" && o.ExpiresAt > now &&
                        o.SessionHash == s.SessionHash && o.SecurityStamp == s.Stamp && o.RowVersion == row.RowVersion)
                    .ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, "Completed").SetProperty(o => o.TokenHash, (string?)null).SetProperty(o => o.ChallengeHash, (string?)null)
                        .SetProperty(o => o.TargetEmailHash, (string?)null).SetProperty(o => o.ProtectedTargetEmail, "").SetProperty(o => o.RowVersion, o => o.RowVersion + 1), ct);
                if (marked != 1) return (AccountPasskeyStatus.Rejected, false);
                // ② 他ユーザーとの重複の再確認（確認までの間に使われた場合）。
                if (await InUseByOthersAsync(s.UserId, normalized, ct)) return (AccountPasskeyStatus.Rejected, false);
                // ③ ユーザー本体。内部ユーザーIDは変えない。stamp・旧アドレスが変わっていれば0行。
                var oldNormalized = owner.NormalizedEmail; var stamp = row.SecurityStamp;
                var updated = await db.Users.Where(u => u.Id == s.UserId && u.SecurityStamp == stamp && u.NormalizedEmail == oldNormalized)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.UserName, address).SetProperty(x => x.NormalizedUserName, normalized)
                        .SetProperty(x => x.Email, address).SetProperty(x => x.NormalizedEmail, normalized).SetProperty(x => x.EmailConfirmed, true)
                        .SetProperty(x => x.SecurityStamp, Guid.NewGuid().ToString("N")).SetProperty(x => x.ConcurrencyStamp, Guid.NewGuid().ToString("N")), ct);
                if (updated != 1) return (AccountPasskeyStatus.Rejected, false);
                // ④ 進行中のパスキー追加を無効にする（旧アドレスで始めた手続きを新アドレスへ持ち越さない）。
                await db.PasskeyAdditions.Where(a => a.UserId == s.UserId && !a.Cancelled && a.CompletedAt == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.Cancelled, true).SetProperty(a => a.EmailTokenHash, (string?)null)
                        .SetProperty(a => a.CreationChallengeHash, (string?)null).SetProperty(a => a.ReauthenticationChallengeHash, (string?)null), ct);
                // ⑤ 未消費の削除証明を消費済みにする。
                await db.PasskeyDeletionProofs.Where(p => p.UserId == s.UserId && p.ConsumedAt == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(p => p.ConsumedAt, (long?)now).SetProperty(p => p.ChallengeHash, (string?)null), ct);
                // ⑥ 現在のセッションを失効（stampの更新と合わせて、全セッションが使えなくなる＝新しいアドレスでログインし直す）。
                db.RevokedAuthSessions.Add(new RevokedAuthSession { TokenHash = s.SessionHash, UserId = s.UserId, RevokedAt = clock.GetUtcNow().ToString("O") });
                await db.SaveChangesAsync(ct);
                completedOwner = owner; operationId = row.Id;
                return (AccountPasskeyStatus.Ok, true);
            }
            // 一意制約違反（UserNameIndex）・途中の書込み失敗は全体を巻き戻す。理由は区別せず、例外本文（宛先等）は記録しない。
            catch (Exception e) when (e is DbUpdateException or SqliteException) { return (AccountPasskeyStatus.Rejected, false); }
        }, ct);
        if (result != AccountPasskeyStatus.Ok || completedOwner is null) return new(result);

        // 旧アドレスへの通知（リンク無し・新アドレスは書かない）。配送失敗でも確定は取り消さない。コミット後の直接送信で、再送の仕組みは無い。
        await SendNoticeAsync(completedOwner.Email, SemMessageId.For("email-change-notice", operationId!), AuthMailKinds.EmailChanged, "SEM メールアドレスが変更されました", ChangedBody(), ct);
        if (securityNotice is not null)
        {
            try { await securityNotice.NotifyAsync(completedOwner.Id, AccountSecurityNoticeKinds.EmailChanged, operationId!, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning("SEM_ACCOUNT_NOTICE outcome=Exception type={Type}", e.GetType().Name); }
        }
        return new(AccountPasskeyStatus.Ok, true);
    }

    // ---- 5. cancel -------------------------------------------------------------------------

    /// <summary>本人とセッションが一致するときだけ取り消す（1行でなければNotFound＝存在の手がかりを出さない）。</summary>
    public async Task<AccountPasskeyStatus> CancelAsync(AccountPasskeySession s, string id, CancellationToken ct) =>
        await CancelAsync(db.EmailChangeOperations.Where(o => o.Id == id && o.UserId == s.UserId && o.SessionHash == s.SessionHash && o.Status == "Pending"), "Cancelled", ct) == 1
            ? AccountPasskeyStatus.Ok : AccountPasskeyStatus.NotFound;

    // ---- メール ----------------------------------------------------------------------------

    static string VerifyBody(string link) =>
        "SEM のアカウントのメールアドレスをこのアドレスへ変更する操作を受け付けました。\n\n次のリンクを開き、画面の案内に従って変更を完了してください。\n" +
        link + "\n\nこのリンクは確認の操作を始めてから15分以内に限り有効です。心当たりがない場合は、このメールを破棄してください。\n";

    static string UnavailableBody() =>
        "SEM のアカウントのメールアドレスをこのアドレスへ変更する操作が行われましたが、このアドレスへは変更できません。\n\n心当たりがない場合は、このメールを破棄してください。\n";

    static string ChangedBody() =>
        "SEM のアカウントのメールアドレスが変更されました。以後、ログインには新しいメールアドレスを使用してください。\n\n心当たりがない場合は、管理者へ連絡してください。\n";

    /// <summary>本人宛の知らせ（リンクなし）。保存された編集文面があればそれで、無ければ現行の文面で送る。</summary>
    async Task<bool> SendNoticeAsync(string recipient, string messageId, string kindId, string subject, string body, CancellationToken ct, IReadOnlyDictionary<string, string>? values = null)
    {
        if (mail is null) return false;
        var (s, b) = await AuthMailComposer.ComposeAsync(templates, kindId, values ?? AuthMailComposer.NoValues, subject, body, ct);
        return await SendAsync(recipient, messageId, s, b, ct);
    }

    /// <summary>送信はコミット後。失敗しても業務を取り消さず、結果の種別だけを記録する（宛先・本文・トークンは出さない）。</summary>
    async Task<bool> SendAsync(string recipient, string messageId, string subject, string body, CancellationToken ct)
    {
        if (mail is null) return false;
        try
        {
            var outcome = await mail.SendAsync(new OutgoingEmail(messageId, recipient, subject, body), ct);
            if (outcome != EmailSendOutcome.Accepted) logger.LogInformation("SEM_EMAIL_CHANGE_MAIL outcome={Outcome}", outcome);
            return outcome == EmailSendOutcome.Accepted;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("SEM_EMAIL_CHANGE_MAIL outcome=Exception type={Type}", e.GetType().Name);
            return false;
        }
    }

    // ---- IMMEDIATE トランザクション ------------------------------------------------------------
    // AccountPasskeyServiceと同じ流儀（BEGIN IMMEDIATEで書込みを直列化）。共通化はせず複製している（既存の静的検査が当該サービス内の記述を見るため）。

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
