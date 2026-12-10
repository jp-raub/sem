using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
namespace Sem.Authentication;

public enum MailSettingsStatus { Ok, Unauthorized, Forbidden, Rejected, Invalid, Conflict, Throttled }
public sealed record MailSettingsOutcome<T>(MailSettingsStatus Status, T? Value = default, string? Code = null);

/// <summary>再認証の用途。候補の保存・切り替え・巻き戻しの直前にだけ要求する（QMAIL3）。</summary>
public enum MailSettingsPurpose { Draft, Activate, Rollback }

/// <summary>検査済みの候補入力。パスワードは平文のため <see cref="ToString"/> で伏せ、保存前に保護する。</summary>
public sealed record MailSettingsDraftInput(string OperationId, string Credential, string Host, int Port, MailSecurity Security, string? Username, string? Password, string FromAddress, string FromDisplayName)
{
    public override string ToString() => "MailSettingsDraftInput(redacted)";
}
public sealed record MailSettingsTestInput(string OperationId, string RevisionId);
public sealed record MailSettingsVerifyInput(string RevisionId, string Token);
public sealed record MailSettingsSwitchInput(string OperationId, string Credential, string? RevisionId, long ExpectedEpoch);

/// <summary>改訂の表示。パスワードは有無だけ、ユーザー名は末尾4字以外を伏せる。ホストは全体管理者へ表示する（QMAIL12。ログ・監査には出さない）。</summary>
public sealed record MailSettingsRevisionView(string Id, string State, string Host, int Port, string Security, string? Username, bool PasswordSet,
    string FromAddress, string FromDisplayName, DateTimeOffset CreatedAt, DateTimeOffset? VerifiedAt);
public sealed record MailSettingsCandidateView(MailSettingsRevisionView Revision, bool VerificationPending, DateTimeOffset? VerificationExpiresAt, DateTimeOffset? ActivatableUntil);
public sealed record MailSettingsView(string Status, long Epoch, bool EnvironmentConfigured, MailSettingsRevisionView? Active, MailSettingsRevisionView? Previous,
    MailSettingsCandidateView? Candidate, DateTimeOffset? ChangedAt, string? ChangedBy, string OperatorAddress);
public sealed record MailSettingsTestView(string Result, string Recipient, DateTimeOffset? ExpiresAt);

/// <summary>
/// メール送信設定の変更（MAIL-SETTINGS-WEB-DESIGN 4・5・9章、10章③）。全体管理者（<c>IsAdmin</c>。特権アカウントを含む）だけ・毎回DBで確認する。
/// 流れ：候補の保存（Draft。再認証）→テスト送信（操作者本人のアドレスへ検証リンク）→検証（同じ操作者がログインしてボタン操作。Verified）→切り替え（再認証・
/// 検証から30分以内・<c>expectedEpoch</c> 条件付き）／巻き戻し（再認証・<c>expectedEpoch</c>・再検証なし。QMAIL10）。
/// 書込みは BEGIN IMMEDIATE の1トランザクションで、権限の再確認・冪等照合・状態の照合・本体・監査を同じコミットにする（途中失敗は全体を巻き戻す）。
/// 冪等（migrationなし）：<c>Audits.Id = "msa:" + H(操作者|operationId)</c>。同じキーがあれば、同じ要求なら現在の状態を返し、違えば409。
/// 再認証の challenge と検証トークンは <c>EmailTickets</c> にハッシュだけを置く（用途接頭辞・一回限り）。パスワードは Data Protection（<see cref="ConfiguredEmailSender.ProtectionPurpose"/>）で保護したBLOBだけを保存し、
/// 応答・監査・ログ・例外へ出さない。監査は固定語の Action・改訂ID・項目名と結果コードだけ（ホスト・ユーザー名・アドレス・パスワードは書かない）。
/// <para>初期設定の例外（10章⑤・QMAIL1 案A・設計4.2）：<see cref="ForSetup"/> で、運用者の端末へ表示したリンクから始めた初期設定用の限定セッションを操作者にする。
/// 許すのは「メール送信設定が無い（環境変数も DB の有効設定も無い）間の初回設定」だけ＝状態の読取・候補保存・テスト送信・検証・切替で、巻き戻し・再認証の発行は不可（呼び出し側で403）。
/// 特権アカウントはまだパスキーを持たないため再認証は求めず（運用者が端末で受けたリンクと限定セッションが本人確認）、テスト送信の宛先は特権アカウント自身のアドレス、
/// 切替は本人が検証した候補だけ。権限は書込みのトランザクション内でも毎回確かめ、有効設定ができた時点で例外は無効になる。</para>
/// </summary>
public sealed class MailSettingsService(
    ApplicationDbContext db,
    IPasskeyReauthentication reauthentication,
    IDataProtectionProvider protection,
    AuthenticationSettings settings,
    TimeProvider clock,
    IOptions<MailSettingsOptions> options,
    IServiceProvider services)
{
    public const string DraftAction = "mail-settings.draft", TestSentAction = "mail-settings.test-sent", VerifiedAction = "mail-settings.verified",
        ActivatedAction = "mail-settings.activated", RolledBackAction = "mail-settings.rolled-back";
    /// <summary>検証トークンの用途接頭辞（設計3.2）。改訂IDを含めてハッシュする。</summary>
    public const string VerifyPurpose = "mail-settings-verify:";
    const string ReauthPurpose = "mail-settings-reauth:";
    const string IdempotencyPrefix = "msa:", ReauthTicketPrefix = "msr:", VerifyTicketPrefix = "msv:";
    const int MaxOutstandingChallenges = 10;

    readonly IDataProtector protector = protection.CreateProtector(ConfiguredEmailSender.ProtectionPurpose);
    PrivilegedSetupClaims? setup;
    bool SetupMode => setup is not null;

    /// <summary>この要求の操作者を、初期設定（端末表示）の限定セッションにする（スコープ＝1要求の中だけ）。権限は <see cref="AuthorizeSetupAsync"/> と各書込みで確かめる。</summary>
    internal MailSettingsService ForSetup(PrivilegedSetupClaims claims) { setup = claims; return this; }
    MailSettingsOptions Options => options.Value;
    long Now => clock.GetUtcNow().ToUnixTimeSeconds();
    static string Hash(string purpose, string value) => AuthenticationSession.Hash(purpose + value);
    static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    static DateTimeOffset At(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix);
    static string IdempotencyKey(string actor, string operationId) => IdempotencyPrefix + AuthenticationSession.Hash(actor + "|" + operationId);
    static string ReauthHash(MailSettingsPurpose purpose, string sessionHash, string challenge) => Hash(ReauthPurpose, purpose + ":" + sessionHash + ":" + challenge);
    static string VerifyHash(string revisionId, string token) => Hash(VerifyPurpose, revisionId + ":" + token);
    public static string SecurityName(int security) => security == 1 ? "ssl" : "starttls";

    // ---- 権限 ------------------------------------------------------------------------------

    /// <summary>有効・メール確認済み・stamp一致の全体管理者か（毎回DB）。外れたら Forbidden（呼び出し側が404にする）。</summary>
    public async Task<MailSettingsStatus> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return MailSettingsStatus.Unauthorized;
        return user.IsAdmin ? MailSettingsStatus.Ok : MailSettingsStatus.Forbidden;
    }

    Task<bool> IsAdminAsync(AccountPasskeySession s, CancellationToken ct) => SetupMode ? SetupAllowedAsync(ct) :
        db.Users.AnyAsync(u => u.Id == s.UserId && u.IsAdmin && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp, ct);

    /// <summary>初期設定の例外が今も成り立つか：端末表示から始めた限定セッションが有効（グラント・stamp・待機中・未初期化）で、環境変数の設定も DB の有効設定も無い。</summary>
    async Task<bool> SetupAllowedAsync(CancellationToken ct)
    {
        if (setup is null || services.GetService<MailSettings>() is not null) return false;
        var view = await services.GetRequiredService<PrivilegedSetupService>().ValidateAsync(setup, ct);
        if (view is not { Terminal: true } || view.UserId != setup.UserId) return false;
        return !await db.MailSettingsStates.AsNoTracking().AnyAsync(x => x.Id == 1 && x.ActiveRevisionId != null, ct);
    }

    /// <summary>初期設定の限定セッションでの入口の確認。外れたら Forbidden（呼び出し側が403にする）。</summary>
    internal async Task<MailSettingsStatus> AuthorizeSetupAsync(CancellationToken ct) => await SetupAllowedAsync(ct) ? MailSettingsStatus.Ok : MailSettingsStatus.Forbidden;

    /// <summary>
    /// 端末表示から始めた初期設定の完了条件（<see cref="PrivilegedSetupService"/> が同じトランザクションで呼ぶ）：DB の有効設定があり、その改訂を当の特権アカウントが検証した
    /// （＝テスト送信が特権アカウント自身のアドレスへ届いたことを本人が確認した）。環境変数の設定はこの条件を満たさない。
    /// </summary>
    public static Task<bool> VerifiedBySetupUserAsync(ApplicationDbContext db, string userId, CancellationToken ct) =>
        db.MailSettingsStates.AsNoTracking().Where(x => x.Id == 1 && x.ActiveRevisionId != null)
            .Join(db.MailSettingsRevisions.AsNoTracking(), x => x.ActiveRevisionId, r => r.Id, (x, r) => r)
            .AnyAsync(r => r.State == "Verified" && r.VerifiedAt != null && r.VerifiedBy == userId, ct);

    // ---- 読取 ------------------------------------------------------------------------------

    public async Task<MailSettingsView> ReadAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var now = Now;
        var state = await db.MailSettingsStates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
        var ids = new[] { state?.ActiveRevisionId, state?.PreviousRevisionId }.OfType<string>().ToArray();
        var pinned = await db.MailSettingsRevisions.AsNoTracking().Where(r => ids.Contains(r.Id)).ToListAsync(ct);
        var candidate = await CandidateQuery(state).AsNoTracking().OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).FirstOrDefaultAsync(ct);
        MailSettingsCandidateView? candidateView = null;
        if (candidate is not null)
        {
            var ticket = await db.EmailTickets.AsNoTracking().Where(t => t.Id == VerifyTicketPrefix + candidate.Id && t.UserId == s.UserId && !t.Used && t.Expires > now)
                .Select(t => new { t.Expires }).SingleOrDefaultAsync(ct);
            candidateView = new(View(candidate), candidate.State == "Draft" && ticket is not null, ticket is null ? null : At(ticket.Expires),
                candidate.State == "Verified" && candidate.VerifiedAt is long v ? At(v + (long)Options.ActivationWindow.TotalSeconds) : null);
        }
        var changedBy = state is null ? null : await db.Users.AsNoTracking().Where(u => u.Id == state.ChangedBy).Select(u => u.DisplayName).SingleOrDefaultAsync(ct);
        var email = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId).Select(u => u.Email).SingleOrDefaultAsync(ct);
        var env = services.GetService<MailSettings>() is not null;
        var active = pinned.SingleOrDefault(r => r.Id == state?.ActiveRevisionId);
        var previous = pinned.SingleOrDefault(r => r.Id == state?.PreviousRevisionId);
        return new(active is not null ? "active" : env ? "env" : "unset", state?.Epoch ?? 0, env,
            active is null ? null : View(active), previous is null ? null : View(previous), candidateView,
            state is null ? null : At(state.ChangedAt), changedBy, MaskAddress(email));
    }

    /// <summary>候補＝有効・直前のどちらでもない Draft／Verified の改訂（新しい候補の保存で古い候補は Superseded になるため、通常は0〜1件）。</summary>
    IQueryable<MailSettingsRevision> CandidateQuery(MailSettingsState? state)
    {
        var active = state?.ActiveRevisionId; var previous = state?.PreviousRevisionId;
        return db.MailSettingsRevisions.Where(r => (r.State == "Draft" || r.State == "Verified") && r.Id != active && r.Id != previous);
    }

    static MailSettingsRevisionView View(MailSettingsRevision r) => new(r.Id, r.State switch { "Draft" => "draft", "Verified" => "verified", _ => "superseded" },
        r.Host, r.Port, SecurityName(r.Security), MaskUsername(r.Username), r.ProtectedPassword is not null, r.FromAddress, r.FromDisplayName,
        At(r.CreatedAt), r.VerifiedAt is long v ? At(v) : null);

    /// <summary>ユーザー名は末尾4字以外を伏せる（4字以下は全て伏せる）。長さは出さない。</summary>
    public static string? MaskUsername(string? username) =>
        username is null ? null : username.Length <= 4 ? "****" : "****" + username[^4..];

    /// <summary>操作者本人のアドレスを伏せた表示（先頭1字＋ドメイン）。</summary>
    public static string MaskAddress(string? email)
    {
        if (string.IsNullOrEmpty(email)) return "";
        var at = email.LastIndexOf('@');
        return at <= 0 ? "***" : email[..1] + "***" + email[at..];
    }

    // ---- 再認証のoptions -----------------------------------------------------------------------

    /// <summary>本人の鍵だけを許可したUV必須のassertion optionsを発行し、challengeを用途・セッションに束縛して保存する（一回限り・5分）。</summary>
    public async Task<MailSettingsOutcome<(string Options, DateTimeOffset ExpiresAt)>> ReauthOptionsAsync(AccountPasskeySession s, MailSettingsPurpose purpose, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == s.UserId, ct);
        var optionsJson = await reauthentication.CreateOptionsAsync(user);
        var hash = ReauthHash(purpose, s.SessionHash, AccountPasskeyService.ChallengeOf(optionsJson));
        return await WriteAsync<MailSettingsOutcome<(string, DateTimeOffset)>>(async () =>
        {
            var now = Now;
            if (!await IsAdminAsync(s, ct)) return (new(MailSettingsStatus.Forbidden), false);
            await db.EmailTickets.Where(t => t.UserId == s.UserId && t.Id.StartsWith(ReauthTicketPrefix) && (t.Expires <= now || t.Used)).ExecuteDeleteAsync(ct);
            if (await db.EmailTickets.CountAsync(t => t.UserId == s.UserId && t.Id.StartsWith(ReauthTicketPrefix), ct) >= MaxOutstandingChallenges)
                return (new(MailSettingsStatus.Throttled), false);
            var expires = now + (long)Options.ChallengeLifetime.TotalSeconds;
            db.EmailTickets.Add(new EmailTicket { Id = ReauthTicketPrefix + Guid.NewGuid().ToString("N"), UserId = s.UserId, Hash = hash, Expires = expires });
            await db.SaveChangesAsync(ct);
            return (new(MailSettingsStatus.Ok, (optionsJson, At(expires))), true);
        }, ct);
    }

    /// <summary>challengeを一回限りで消費→assertionを検証（本人一致・UV必須）。どこかで外れたら false（理由は区別しない）。</summary>
    async Task<bool> ConsumeReauthAsync(AccountPasskeySession s, MailSettingsPurpose purpose, string credential, CancellationToken ct)
    {
        if (!AccountPasskeyService.TryReadChallenge(credential, out var challenge)) return false;
        var now = Now; var hash = ReauthHash(purpose, s.SessionHash, challenge);
        var consumed = await db.EmailTickets.Where(t => t.Hash == hash && t.UserId == s.UserId && t.Id.StartsWith(ReauthTicketPrefix) && !t.Used && t.Expires > now)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true), ct);
        if (consumed != 1) return false;
        PasskeyReauthenticationResult verified;
        try { verified = await reauthentication.VerifyAsync(credential); }
        catch (Exception e) when (e is InvalidOperationException or JsonException or FormatException or ArgumentException) { return false; }
        return verified.Succeeded && verified.UserVerified && verified.UserId == s.UserId;
    }

    // ---- 冪等 ------------------------------------------------------------------------------

    sealed record Prior(string Action, string EntityId, string? Detail);

    // キーは操作者のIDを含むハッシュのため、他人の operationId とは衝突しない。操作者が違う行（理論上の衝突）は不一致として409にする。
    async Task<Prior?> PriorAsync(string key, string actor, CancellationToken ct) =>
        await db.Audits.AsNoTracking().Where(a => a.Id == key).Select(a => a.ActorId == actor ? new Prior(a.Action, a.EntityId, a.Detail) : new Prior("", "", null)).SingleOrDefaultAsync(ct);

    // ---- 1. 候補の保存 ------------------------------------------------------------------------

    public async Task<MailSettingsOutcome<MailSettingsRevisionView>> SaveDraftAsync(AccountPasskeySession s, MailSettingsDraftInput input, CancellationToken ct)
    {
        var key = IdempotencyKey(s.UserId, input.OperationId);
        if (await PriorAsync(key, s.UserId, ct) is { } prior0) return await ReplayDraftAsync(prior0, input, ct);
        // 初期設定の限定セッションはまだパスキーを持たないため再認証を求めない（入口と書込みのトランザクション内で例外の条件を確かめる）。
        if (!SetupMode && !await ConsumeReauthAsync(s, MailSettingsPurpose.Draft, input.Credential, ct)) return new(MailSettingsStatus.Rejected, Code: "reauthentication");

        byte[]? protectedPassword = null;
        if (input.Password is not null)
        {
            var plain = Encoding.UTF8.GetBytes(input.Password);
            try { protectedPassword = protector.Protect(plain); } finally { CryptographicOperations.ZeroMemory(plain); }
        }
        return await WriteAsync<MailSettingsOutcome<MailSettingsRevisionView>>(async () =>
        {
            var now = Now;
            if (!await IsAdminAsync(s, ct)) return (new(MailSettingsStatus.Forbidden), false);
            if (await PriorAsync(key, s.UserId, ct) is { } prior) return (await ReplayDraftAsync(prior, input, ct), false);
            var state = await db.MailSettingsStates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
            var active = state?.ActiveRevisionId is null ? null : await db.MailSettingsRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.Id == state.ActiveRevisionId, ct);
            var password = protectedPassword;
            if (input.Username is not null && password is null)
            {
                // パスワード空欄は「有効な改訂から引き継ぐ」。保護済みの値を複製し、平文へ戻さない。
                if (active?.ProtectedPassword is null) return (new(MailSettingsStatus.Invalid, Code: "password"), false);
                password = active.ProtectedPassword.ToArray();
            }
            // 古い候補（有効・直前以外の Draft／Verified）は無効にし、その検証リンクも消す。
            var activeId = state?.ActiveRevisionId; var previousId = state?.PreviousRevisionId;
            await db.MailSettingsRevisions.Where(r => (r.State == "Draft" || r.State == "Verified") && r.Id != activeId && r.Id != previousId)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, "Superseded").SetProperty(r => r.RowVersion, r => r.RowVersion + 1), ct);
            await db.EmailTickets.Where(t => t.Id.StartsWith(VerifyTicketPrefix)).ExecuteDeleteAsync(ct);
            var revision = new MailSettingsRevision
            {
                Host = input.Host, Port = input.Port, Security = input.Security == MailSecurity.SslOnConnect ? 1 : 0,
                Username = input.Username, ProtectedPassword = input.Username is null ? null : password,
                FromAddress = input.FromAddress, FromDisplayName = input.FromDisplayName,
                CreatedAt = now, CreatedBy = s.UserId, State = "Draft", RowVersion = 1
            };
            db.MailSettingsRevisions.Add(revision);
            db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = DraftAction, EntityId = revision.Id, At = now,
                Detail = "候補の保存：変更項目=" + ChangedFields(active, input) });
            await db.SaveChangesAsync(ct);
            return (new(MailSettingsStatus.Ok, View(revision)), true);
        }, ct);
    }

    /// <summary>有効な改訂と比べて変わった項目名だけ（値は書かない）。</summary>
    static string ChangedFields(MailSettingsRevision? active, MailSettingsDraftInput i)
    {
        var fields = new List<string>();
        if (active is null || active.Host != i.Host) fields.Add("host");
        if (active is null || active.Port != i.Port) fields.Add("port");
        if (active is null || active.Security != (i.Security == MailSecurity.SslOnConnect ? 1 : 0)) fields.Add("security");
        if (active is null || active.Username != i.Username) fields.Add("username");
        if (i.Password is not null) fields.Add("password");
        if (active is null || active.FromAddress != i.FromAddress) fields.Add("fromAddress");
        if (active is null || active.FromDisplayName != i.FromDisplayName) fields.Add("fromDisplayName");
        return fields.Count == 0 ? "なし" : string.Join(",", fields);
    }

    /// <summary>同じ operationId の再送。保存済みの改訂と項目が一致すれば成功として同じ改訂を返し、違えば409（operationId）。</summary>
    async Task<MailSettingsOutcome<MailSettingsRevisionView>> ReplayDraftAsync(Prior prior, MailSettingsDraftInput i, CancellationToken ct)
    {
        if (prior.Action != DraftAction) return new(MailSettingsStatus.Conflict, Code: "operationId");
        var r = await db.MailSettingsRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == prior.EntityId, ct);
        if (r is null || r.Host != i.Host || r.Port != i.Port || r.Security != (i.Security == MailSecurity.SslOnConnect ? 1 : 0) || r.Username != i.Username ||
            r.FromAddress != i.FromAddress || r.FromDisplayName != i.FromDisplayName || i.Password is not null && !SamePassword(r.ProtectedPassword, i.Password))
            return new(MailSettingsStatus.Conflict, Code: "operationId");
        return new(MailSettingsStatus.Ok, View(r));
    }

    bool SamePassword(byte[]? stored, string candidate)
    {
        if (stored is null) return false;
        byte[] plain;
        try { plain = protector.Unprotect(stored); } catch (CryptographicException) { return false; }
        var given = Encoding.UTF8.GetBytes(candidate);
        try { return CryptographicOperations.FixedTimeEquals(plain, given); }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(given); }
    }

    // ---- 2. テスト送信 -------------------------------------------------------------------------

    /// <summary>
    /// 候補（Draft）の設定で、<b>操作者本人のアドレスだけ</b>へ検証リンクを1通送る（QMAIL4）。トークンは改訂ごとに1つ（再送で前のリンクは無効）・30分・一回限り。
    /// 送信はコミット後の直接送信で、結果は固定の結果コードだけを返す（SMTP応答本文・ホストは返さない）。失敗したらリンクは無効にする。有効設定は変えない。
    /// </summary>
    public async Task<MailSettingsOutcome<MailSettingsTestView>> TestSendAsync(AccountPasskeySession s, MailSettingsTestInput input, CancellationToken ct)
    {
        var key = IdempotencyKey(s.UserId, input.OperationId);
        var email = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId).Select(u => u.Email).SingleOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(email)) return new(MailSettingsStatus.Rejected);
        if (await PriorAsync(key, s.UserId, ct) is { } prior0) return ReplayTest(prior0, input, email);

        var token = NewToken();
        var hash = VerifyHash(input.RevisionId, token);
        MailSettingsRevision? revision = null; long expires = 0;
        var written = await WriteAsync<MailSettingsOutcome<MailSettingsTestView>?>(async () =>
        {
            var now = Now;
            if (!await IsAdminAsync(s, ct)) return (new(MailSettingsStatus.Forbidden), false);
            if (await PriorAsync(key, s.UserId, ct) is { } prior) return (ReplayTest(prior, input, email), false);
            revision = await db.MailSettingsRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.Id == input.RevisionId && r.State == "Draft", ct);
            if (revision is null) return (new(MailSettingsStatus.Conflict, Code: "not-candidate"), false);
            expires = now + (long)Options.VerificationLifetime.TotalSeconds;
            await db.EmailTickets.Where(t => t.Id == VerifyTicketPrefix + input.RevisionId).ExecuteDeleteAsync(ct);
            db.EmailTickets.Add(new EmailTicket { Id = VerifyTicketPrefix + input.RevisionId, UserId = s.UserId, Hash = hash, Expires = expires });
            db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = TestSentAction, EntityId = input.RevisionId, At = now, Detail = "テスト送信：結果=sending" });
            await db.SaveChangesAsync(ct);
            return (null, true);
        }, ct);
        if (written is not null) return written;

        var result = await ProbeAsync(revision!, email, input.RevisionId, token, ct);
        var code = MailProbe.Code(result);
        await db.Audits.Where(a => a.Id == key).ExecuteUpdateAsync(u => u.SetProperty(a => a.Detail, "テスト送信：結果=" + code), CancellationToken.None);
        if (result != MailProbeResult.Accepted)
            await db.EmailTickets.Where(t => t.Id == VerifyTicketPrefix + input.RevisionId && t.Hash == hash).ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true), CancellationToken.None);
        return new(MailSettingsStatus.Ok, new(code, MaskAddress(email), result == MailProbeResult.Accepted ? At(expires) : null));
    }

    MailSettingsOutcome<MailSettingsTestView> ReplayTest(Prior prior, MailSettingsTestInput i, string email)
    {
        if (prior.Action != TestSentAction || prior.EntityId != i.RevisionId) return new(MailSettingsStatus.Conflict, Code: "operationId");
        var code = prior.Detail?.Split('=', 2).ElementAtOrDefault(1) ?? "sending";
        return new(MailSettingsStatus.Ok, new(code, MaskAddress(email), null));
    }

    async Task<MailProbeResult> ProbeAsync(MailSettingsRevision r, string recipient, string revisionId, string token, CancellationToken ct)
    {
        string? password = null;
        if (r.ProtectedPassword is not null)
        {
            byte[] plain;
            try { plain = protector.Unprotect(r.ProtectedPassword); }
            catch (CryptographicException) { return MailProbeResult.AuthFailed; } // 鍵の喪失・改ざん：資格情報を使えない（成功扱いにしない）
            try { password = new UTF8Encoding(false, true).GetString(plain); }
            catch (DecoderFallbackException) { return MailProbeResult.AuthFailed; }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        var target = new MailProbeTarget(r.Host, r.Port, r.Security == 1 ? MailSecurity.SslOnConnect : MailSecurity.StartTls, r.Username, password, r.FromAddress, r.FromDisplayName);
        // 初期設定では、確認は初期設定の画面（同じブラウザーの限定セッション）で行う。
        var link = settings.PublicOrigin + (SetupMode ? "/#/account/setup?revision=" : "/#/admin/mail?revision=") + revisionId + "&verify=" + token;
        var mail = new OutgoingEmail(SemMessageId.For("mail-settings-verify", VerifyHash(revisionId, token)), recipient, "SEM メール送信設定の確認", SetupMode ? SetupVerifyBody(link) : VerifyBody(link));
        return await MailProbe.SendAsync(target, mail, Options.TestSendTimeout, services.GetService<MailProbeOverride>(), ct);
    }

    static string VerifyBody(string link) =>
        "SEM のメール送信設定（候補）でテスト送信しました。\n\n" +
        "このメールが届いたことを確認するため、送信を操作した管理者のアカウントでログインした状態で次のリンクを開き、画面のボタンで確認してください。\n" +
        link + "\n\nこのリンクは送信から30分以内に限り、1回だけ有効です。心当たりがない場合は、このメールを破棄してください。\n";

    static string SetupVerifyBody(string link) =>
        "SEM の初期設定で、メール送信設定（候補）のテスト送信をしました。\n\n" +
        "このメールが届いたことを確認するため、初期設定を進めているブラウザーで次のリンクを開き、画面のボタンで確認してください。\n" +
        link + "\n\nこのリンクは送信から30分以内に限り、1回だけ有効です。心当たりがない場合は、このメールを破棄してください。\n";

    // ---- 3. 検証 ---------------------------------------------------------------------------

    /// <summary><b>ボタン操作でだけ呼ぶ</b>（リンクを開いただけでは消費しない）。テスト送信した本人・期限内・一回限り・候補が Draft のままのときだけ Verified にする。</summary>
    public async Task<MailSettingsOutcome<MailSettingsRevisionView>> VerifyAsync(AccountPasskeySession s, MailSettingsVerifyInput input, CancellationToken ct)
    {
        var hash = VerifyHash(input.RevisionId, input.Token);
        return await WriteAsync<MailSettingsOutcome<MailSettingsRevisionView>>(async () =>
        {
            var now = Now;
            if (!await IsAdminAsync(s, ct)) return (new(MailSettingsStatus.Forbidden), false);
            var used = await db.EmailTickets.Where(t => t.Id == VerifyTicketPrefix + input.RevisionId && t.Hash == hash && t.UserId == s.UserId && !t.Used && t.Expires > now)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true), ct);
            if (used != 1) return (new(MailSettingsStatus.Rejected, Code: "verification"), false);
            var changed = await db.MailSettingsRevisions.Where(r => r.Id == input.RevisionId && r.State == "Draft" && r.VerifiedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, "Verified").SetProperty(r => r.VerifiedAt, (long?)now).SetProperty(r => r.VerifiedBy, s.UserId)
                    .SetProperty(r => r.RowVersion, r => r.RowVersion + 1), ct);
            if (changed != 1) return (new(MailSettingsStatus.Rejected, Code: "verification"), false);
            db.Audits.Add(new Audit { ActorId = s.UserId, Action = VerifiedAction, EntityId = input.RevisionId, At = now, Detail = "検証：結果=verified" });
            await db.SaveChangesAsync(ct);
            var r = await db.MailSettingsRevisions.AsNoTracking().SingleAsync(x => x.Id == input.RevisionId, ct);
            return (new(MailSettingsStatus.Ok, View(r)), true);
        }, ct);
    }

    // ---- 4. 切り替え・5. 巻き戻し -----------------------------------------------------------------

    /// <summary>検証済み（検証から30分以内）の候補だけを有効にする。<c>expectedEpoch</c> が違えば409で何も変えない。旧の有効は直前へ、旧の直前は Superseded。</summary>
    public Task<MailSettingsOutcome<MailSettingsView>> ActivateAsync(AccountPasskeySession s, MailSettingsSwitchInput input, CancellationToken ct) =>
        SwitchAsync(s, input, MailSettingsPurpose.Activate, ct);

    /// <summary>有効と直前を入れ替える（再検証なし・再認証は要する。QMAIL10）。<c>expectedEpoch</c> 条件付き。</summary>
    public Task<MailSettingsOutcome<MailSettingsView>> RollbackAsync(AccountPasskeySession s, MailSettingsSwitchInput input, CancellationToken ct) =>
        SwitchAsync(s, input, MailSettingsPurpose.Rollback, ct);

    async Task<MailSettingsOutcome<MailSettingsView>> SwitchAsync(AccountPasskeySession s, MailSettingsSwitchInput input, MailSettingsPurpose purpose, CancellationToken ct)
    {
        var action = purpose == MailSettingsPurpose.Activate ? ActivatedAction : RolledBackAction;
        var key = IdempotencyKey(s.UserId, input.OperationId);
        if (SetupMode && purpose != MailSettingsPurpose.Activate) return new(MailSettingsStatus.Forbidden); // 初期設定で許すのは初回の切替だけ（巻き戻しは不可）
        if (await PriorAsync(key, s.UserId, ct) is { } prior0) return await ReplaySwitchAsync(s, prior0, action, input, ct);
        if (!SetupMode && !await ConsumeReauthAsync(s, purpose, input.Credential, ct)) return new(MailSettingsStatus.Rejected, Code: "reauthentication");

        var outcome = await WriteAsync<MailSettingsOutcome<MailSettingsView>?>(async () =>
        {
            var now = Now;
            if (!await IsAdminAsync(s, ct)) return (new(MailSettingsStatus.Forbidden), false);
            if (await PriorAsync(key, s.UserId, ct) is { } prior) return (await ReplaySwitchAsync(s, prior, action, input, ct), false); // 同じ operationId の同時要求
            var state = await db.MailSettingsStates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
            if ((state?.Epoch ?? 0) != input.ExpectedEpoch) return (new(MailSettingsStatus.Conflict, Code: "expectedEpoch"), false);
            string newActive; string? newPrevious; string? dropped = null;
            if (purpose == MailSettingsPurpose.Activate)
            {
                var r = await db.MailSettingsRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == input.RevisionId, ct);
                if (r is null || r.Id == state?.ActiveRevisionId || r.State != "Verified" || r.VerifiedAt is null) return (new(MailSettingsStatus.Conflict, Code: "not-verified"), false);
                if (SetupMode && r.VerifiedBy != s.UserId) return (new(MailSettingsStatus.Conflict, Code: "not-verified"), false); // 初期設定では特権アカウント自身が検証した候補だけ
                if (r.VerifiedAt.Value + (long)Options.ActivationWindow.TotalSeconds <= now) return (new(MailSettingsStatus.Conflict, Code: "verification-expired"), false);
                newActive = r.Id; newPrevious = state?.ActiveRevisionId;
                if (state?.PreviousRevisionId is { } old && old != r.Id) dropped = old;
            }
            else
            {
                if (state?.PreviousRevisionId is null || state.ActiveRevisionId is null) return (new(MailSettingsStatus.Conflict, Code: "no-previous"), false);
                var previous = await db.MailSettingsRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == state.PreviousRevisionId, ct);
                if (previous?.VerifiedAt is null || previous.State == "Draft") return (new(MailSettingsStatus.Conflict, Code: "not-verified"), false);
                newActive = previous.Id; newPrevious = state.ActiveRevisionId;
            }
            if (state is null)
                db.MailSettingsStates.Add(new MailSettingsState { Id = 1, ActiveRevisionId = newActive, PreviousRevisionId = null, Epoch = 1, ChangedAt = now, ChangedBy = s.UserId });
            else
            {
                var expected = input.ExpectedEpoch;
                var changed = await db.MailSettingsStates.Where(x => x.Id == 1 && x.Epoch == expected)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.ActiveRevisionId, newActive).SetProperty(x => x.PreviousRevisionId, newPrevious)
                        .SetProperty(x => x.Epoch, x => x.Epoch + 1).SetProperty(x => x.ChangedAt, now).SetProperty(x => x.ChangedBy, s.UserId), ct);
                if (changed != 1) return (new(MailSettingsStatus.Conflict, Code: "expectedEpoch"), false);
            }
            if (dropped is not null)
                await db.MailSettingsRevisions.Where(r => r.Id == dropped && r.State != "Superseded")
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, "Superseded").SetProperty(r => r.RowVersion, r => r.RowVersion + 1), ct);
            db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = action, EntityId = newActive, At = now,
                Detail = (purpose == MailSettingsPurpose.Activate ? "切替" : "巻き戻し") + "：結果=ok" });
            await db.SaveChangesAsync(ct);
            return (null, true);
        }, ct);
        return outcome ?? new(MailSettingsStatus.Ok, await ReadAsync(s, ct));
    }

    async Task<MailSettingsOutcome<MailSettingsView>> ReplaySwitchAsync(AccountPasskeySession s, Prior prior, string action, MailSettingsSwitchInput i, CancellationToken ct)
    {
        if (prior.Action != action || action == ActivatedAction && prior.EntityId != i.RevisionId) return new(MailSettingsStatus.Conflict, Code: "operationId");
        return new(MailSettingsStatus.Ok, await ReadAsync(s, ct));
    }

    // ---- IMMEDIATE トランザクション ------------------------------------------------------------
    // EmailChangeService・AccountPasskeyService と同じ流儀（BEGIN IMMEDIATEで書込みを直列化）。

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

/// <summary>固定窓の回数制限（メモリ上・有界・窓は1種類）。再起動で消えてよい（上限が緩むだけ）。窓の違う数えは別インスタンスにする。</summary>
internal sealed class MailSettingsWindow(TimeSpan window, int capacity = 4096)
{
    readonly object gate = new();
    readonly Dictionary<string, (DateTimeOffset Start, int Count)> windows = [];
    public bool TryEnter(string key, DateTimeOffset now, int limit)
    {
        lock (gate)
        {
            foreach (var k in windows.Where(e => e.Value.Start + window <= now).Select(e => e.Key).ToArray()) windows.Remove(k);
            if (!windows.TryGetValue(key, out var current))
            {
                if (windows.Count >= capacity) return false;
                windows[key] = (now, 1);
                return true;
            }
            if (current.Count >= limit) return false;
            windows[key] = (current.Start, current.Count + 1);
            return true;
        }
    }
}

/// <summary>メール送信設定APIの回数制限（要求・テスト送信・検証）。シングルトン。</summary>
internal sealed class MailSettingsLimiter(IOptions<MailSettingsOptions> options)
{
    public readonly MailSettingsWindow Requests = new(options.Value.Window);
    public readonly MailSettingsWindow Sends = new(options.Value.TestSendWindow);
    public readonly MailSettingsWindow Verifications = new(options.Value.VerifyWindow);
}
