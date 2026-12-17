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
public enum MailSettingsPurpose { Draft, Activate, Rollback, Submit, Approve }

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
/// <summary>承認の入力（T61）。<c>Reason</c> は検査済み（1〜500字）。初期設定の限定セッションは固定文 <see cref="MailSettingsService.SetupReason"/>。</summary>
public sealed record MailSettingsApproveInput(string OperationId, string Credential, string RevisionId, string Token, string Reason, long ExpectedEpoch);
/// <summary><c>submit</c>・<c>resend</c> の結果。<c>Stage</c> は <c>check</c>（接続確認）／<c>send</c>（確認メールの送信）、<c>Result</c> は固定の結果コード。</summary>
public sealed record MailSettingsSubmitView(string RevisionId, string Stage, string Result, string Recipient, DateTimeOffset? ExpiresAt);
/// <summary>承認前の変更内容の要約（Q49）。パスワード・ユーザー名は含めない。</summary>
public sealed record MailSettingsSummaryView(string Host, int Port, string Security, string FromAddress, string FromDisplayName);
/// <summary>承認待ち。<c>State</c> は <c>awaiting</c>／<c>expired</c>／<c>other</c>（他の管理者の分。値・IDを持たない）。</summary>
public sealed record MailSettingsPendingView(string State, string? RevisionId, DateTimeOffset? ExpiresAt, MailSettingsSummaryView? Summary);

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
        ActivatedAction = "mail-settings.activated", RolledBackAction = "mail-settings.rolled-back",
        SubmittedAction = "mail-settings.submitted", ResentAction = "mail-settings.resent", ApprovedAction = "mail-settings.approved";
    /// <summary>初期設定（端末表示の限定セッション）の承認の理由（固定文。Q46）。</summary>
    public const string SetupReason = "初期設定";
    /// <summary>変更承認トークンの用途接頭辞（T61）。旧の <see cref="VerifyPurpose"/> とは別で、旧リンクは承認に使えない。</summary>
    public const string ApprovePurpose = "mail-settings-approve:";
    /// <summary>検証トークンの用途接頭辞（設計3.2）。改訂IDを含めてハッシュする。</summary>
    public const string VerifyPurpose = "mail-settings-verify:";
    const string ReauthPurpose = "mail-settings-reauth:";
    const string IdempotencyPrefix = "msa:", ReauthTicketPrefix = "msr:", VerifyTicketPrefix = "msv:", ApproveTicketPrefix = "msp:";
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
    static string ApproveHash(string revisionId, string token) => Hash(ApprovePurpose, revisionId + ":" + token);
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
            var password = InheritPassword(active, input, protectedPassword);
            if (input.Username is not null && password is null) return (new(MailSettingsStatus.Invalid, Code: "password"), false);
            // 古い候補（有効・直前以外の Draft／Verified）は無効にし、旧（msv:）・新（msp:）どちらの確認リンクも消す（12章 2点目）。
            await SupersedeCandidatesAsync(state, ct);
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

    /// <summary>
    /// パスワード空欄の引き継ぎ（12章 1点目）：host・port・暗号化方式・username の<b>すべて</b>が有効な改訂と同じときだけ、保護済みの値を複製する（平文へ戻さない）。
    /// 1つでも違えば引き継がない（null＝呼び出し側が <c>password</c> の入力エラーにする）。新旧どちらの保存経路にも適用する（既存のパスワードを別ホストへ送らせない）。
    /// </summary>
    static byte[]? InheritPassword(MailSettingsRevision? active, MailSettingsDraftInput input, byte[]? given)
    {
        if (given is not null || input.Username is null) return given;
        if (active?.ProtectedPassword is null || active.Host != input.Host || active.Port != input.Port ||
            active.Security != (input.Security == MailSecurity.SslOnConnect ? 1 : 0) || !string.Equals(active.Username, input.Username, StringComparison.Ordinal)) return null;
        return active.ProtectedPassword.ToArray();
    }

    /// <summary>古い候補（有効・直前以外の Draft／Verified）を Superseded にし、旧（<c>msv:</c>）・新（<c>msp:</c>）の確認リンクの行をすべて消す。新旧どちらの保存でも同じ。</summary>
    async Task SupersedeCandidatesAsync(MailSettingsState? state, CancellationToken ct)
    {
        var activeId = state?.ActiveRevisionId; var previousId = state?.PreviousRevisionId;
        await db.MailSettingsRevisions.Where(r => (r.State == "Draft" || r.State == "Verified") && r.Id != activeId && r.Id != previousId)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, "Superseded").SetProperty(r => r.RowVersion, r => r.RowVersion + 1), ct);
        await db.EmailTickets.Where(t => t.Id.StartsWith(VerifyTicketPrefix) || t.Id.StartsWith(ApproveTicketPrefix)).ExecuteDeleteAsync(ct);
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
        if (!SameInput(r, i)) return new(MailSettingsStatus.Conflict, Code: "operationId");
        return new(MailSettingsStatus.Ok, View(r!));
    }

    bool SameInput(MailSettingsRevision? r, MailSettingsDraftInput i) =>
        r is not null && r.Host == i.Host && r.Port == i.Port && r.Security == (i.Security == MailSecurity.SslOnConnect ? 1 : 0) && r.Username == i.Username &&
        r.FromAddress == i.FromAddress && r.FromDisplayName == i.FromDisplayName && (i.Password is null || SamePassword(r.ProtectedPassword, i.Password));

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
            if (revision is null || await IsNewFlowAsync(revision.Id, ct)) return (new(MailSettingsStatus.Conflict, Code: "not-candidate"), false); // 新しい流れの候補は旧操作で扱えない（理由の記録を回避させない）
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

    /// <summary>改訂の保護済みパスワードを復号して接続先を作る。復号できない（鍵の喪失・改ざん）なら null＝資格情報を使えない（成功扱いにしない）。</summary>
    MailProbeTarget? TargetOf(MailSettingsRevision r)
    {
        string? password = null;
        if (r.ProtectedPassword is not null)
        {
            byte[] plain;
            try { plain = protector.Unprotect(r.ProtectedPassword); }
            catch (CryptographicException) { return null; }
            try { password = new UTF8Encoding(false, true).GetString(plain); }
            catch (DecoderFallbackException) { return null; }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        return new MailProbeTarget(r.Host, r.Port, r.Security == 1 ? MailSecurity.SslOnConnect : MailSecurity.StartTls, r.Username, password, r.FromAddress, r.FromDisplayName);
    }

    async Task<MailProbeResult> ProbeAsync(MailSettingsRevision r, string recipient, string revisionId, string token, CancellationToken ct)
    {
        if (TargetOf(r) is not { } target) return MailProbeResult.AuthFailed;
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
                if (r is null || r.Id == state?.ActiveRevisionId || r.State != "Verified" || r.VerifiedAt is null || await IsNewFlowAsync(r.Id, ct)) return (new(MailSettingsStatus.Conflict, Code: "not-verified"), false);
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

    // ---- 6. 新しい流れ（T61 PR-1）：保存→接続確認→確認メール（変更承認URL）→承認＝有効化 --------------------------------

    /// <summary>この改訂が新しい流れ（<c>submit</c>・<c>resend</c>・<c>approve</c>）で扱われたか（監査の Action で判定。migrationなし）。旧の test-send／activate は扱えない。</summary>
    Task<bool> IsNewFlowAsync(string revisionId, CancellationToken ct) =>
        db.Audits.AsNoTracking().AnyAsync(a => a.EntityId == revisionId && (a.Action == SubmittedAction || a.Action == ResentAction || a.Action == ApprovedAction), ct);

    /// <summary>候補（有効・直前以外の Draft）のうち最新が <paramref name="revisionId"/> か。承認・トークン発行の直前に同じトランザクション内で確かめる。</summary>
    async Task<bool> IsLatestDraftAsync(MailSettingsState? state, string revisionId, CancellationToken ct)
    {
        var latest = await CandidateQuery(state).AsNoTracking().Where(r => r.State == "Draft").OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Select(r => r.Id).FirstOrDefaultAsync(ct);
        return latest == revisionId;
    }

    /// <summary>
    /// 保存して、接続を確認し、確認メールを送る（PR-1の実行単位。設計書2.8）。順序：
    /// ①流量制限（呼び出し側）→②再認証の消費（初期設定は不要）→③<b>トランザクション1</b>：改訂を Draft で追加・古い候補と旧新の確認リンクを無効化・冪等の監査行（<c>msa:</c>）を「段階=check；結果=checking」で作る
    /// →④接続確認（接続・TLS・ログイン。メールは送らない。<see cref="MailEndpointGuard"/> を通す）→失敗ならトークンを作らず結果コードを返す→
    /// ⑤<b>トランザクション2</b>：Draft・最新の候補・作成者本人をもう一度確かめてトークン（<c>msp:</c>）を作る→⑥確認メールを候補の設定で操作者本人へ送る→失敗ならトークンを使用済みにする。有効設定（<c>MailSettingsState</c>）は変えない。
    /// </summary>
    public async Task<MailSettingsOutcome<MailSettingsSubmitView>> SubmitAsync(AccountPasskeySession s, MailSettingsDraftInput input, CancellationToken ct)
    {
        var key = IdempotencyKey(s.UserId, input.OperationId);
        var email = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId).Select(u => u.Email).SingleOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(email)) return new(MailSettingsStatus.Rejected);
        if (await PriorAsync(key, s.UserId, ct) is { } prior0) return await ReplaySubmitAsync(prior0, input, email, ct);
        if (!SetupMode && !await ConsumeReauthAsync(s, MailSettingsPurpose.Submit, input.Credential, ct)) return new(MailSettingsStatus.Rejected, Code: "reauthentication");

        byte[]? protectedPassword = null;
        if (input.Password is not null)
        {
            var plain = Encoding.UTF8.GetBytes(input.Password);
            try { protectedPassword = protector.Protect(plain); } finally { CryptographicOperations.ZeroMemory(plain); }
        }
        MailSettingsRevision? revision = null;
        var written = await WriteAsync<MailSettingsOutcome<MailSettingsSubmitView>?>(async () =>
        {
            var now = Now;
            if (!await IsAdminAsync(s, ct)) return (new(MailSettingsStatus.Forbidden), false);
            if (await PriorAsync(key, s.UserId, ct) is { } prior) return (await ReplaySubmitAsync(prior, input, email, ct), false);
            var state = await db.MailSettingsStates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
            var active = state?.ActiveRevisionId is null ? null : await db.MailSettingsRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.Id == state.ActiveRevisionId, ct);
            var password = InheritPassword(active, input, protectedPassword);
            if (input.Username is not null && password is null) return (new(MailSettingsStatus.Invalid, Code: "password"), false);
            await SupersedeCandidatesAsync(state, ct);
            revision = new MailSettingsRevision
            {
                Host = input.Host, Port = input.Port, Security = input.Security == MailSecurity.SslOnConnect ? 1 : 0,
                Username = input.Username, ProtectedPassword = input.Username is null ? null : password,
                FromAddress = input.FromAddress, FromDisplayName = input.FromDisplayName,
                CreatedAt = now, CreatedBy = s.UserId, State = "Draft", RowVersion = 1
            };
            db.MailSettingsRevisions.Add(revision);
            var detail = "保存：変更項目=" + ChangedFields(active, input) + "；段階=check；結果=checking";
            db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = SubmittedAction, EntityId = revision.Id, At = now, Detail = detail });
            await db.SaveChangesAsync(ct);
            return (null, true);
        }, ct);
        if (written is not null) return written;
        return await CheckAndSendAsync(s, revision!, email, key, ct);
    }

    /// <summary>
    /// 同じ候補（Draft）について、接続確認からやり直して新しいトークンで確認メールを送る（前のリンクは無効）。<b>保存した本人（<c>CreatedBy</c>）だけ</b>（他の管理者の候補は <c>not-candidate</c>）。
    /// 再認証は求めない（保存時に済み・宛先は本人だけ）。流量制限は呼び出し側（<c>submit</c> と合計）。
    /// </summary>
    public async Task<MailSettingsOutcome<MailSettingsSubmitView>> ResendAsync(AccountPasskeySession s, MailSettingsTestInput input, CancellationToken ct)
    {
        var key = IdempotencyKey(s.UserId, input.OperationId);
        var email = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId).Select(u => u.Email).SingleOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(email)) return new(MailSettingsStatus.Rejected);
        if (await PriorAsync(key, s.UserId, ct) is { } prior0) return await ReplayResendAsync(prior0, input, email, ct);
        MailSettingsRevision? revision = null;
        var written = await WriteAsync<MailSettingsOutcome<MailSettingsSubmitView>?>(async () =>
        {
            var now = Now;
            if (!await IsAdminAsync(s, ct)) return (new(MailSettingsStatus.Forbidden), false);
            if (await PriorAsync(key, s.UserId, ct) is { } prior) return (await ReplayResendAsync(prior, input, email, ct), false);
            var state = await db.MailSettingsStates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
            revision = await db.MailSettingsRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.Id == input.RevisionId && r.State == "Draft" && r.CreatedBy == s.UserId, ct);
            if (revision is null || !await IsLatestDraftAsync(state, revision.Id, ct)) return (new(MailSettingsStatus.Conflict, Code: "not-candidate"), false);
            await db.EmailTickets.Where(t => t.Id == ApproveTicketPrefix + revision.Id).ExecuteDeleteAsync(ct); // 前のリンクを無効にする
            db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = ResentAction, EntityId = revision.Id, At = now, Detail = "再送：段階=check；結果=checking" });
            await db.SaveChangesAsync(ct);
            return (null, true);
        }, ct);
        if (written is not null) return written;
        return await CheckAndSendAsync(s, revision!, email, key, ct);
    }

    async Task<MailSettingsOutcome<MailSettingsSubmitView>> CheckAndSendAsync(AccountPasskeySession s, MailSettingsRevision revision, string email, string key, CancellationToken ct)
    {
        var mask = MaskAddress(email);
        var probe = services.GetService<MailProbeOverride>();
        // 接続確認（メールは送らない）。トークンはまだ作らない＝確認中・失敗時は承認できない。
        var target = TargetOf(revision);
        var check = target is null ? MailProbeResult.AuthFailed : await MailProbe.CheckAsync(target, Options.TestSendTimeout, probe, ct);
        if (check != MailProbeResult.Accepted)
        {
            await SetOutcomeAsync(key, "check", MailProbe.Code(check));
            return new(MailSettingsStatus.Ok, new(revision.Id, "check", MailProbe.Code(check), mask, null));
        }

        // トークンを作る時点：候補がまだ Draft・最新・保存した本人のものかを、同じトランザクション内で確かめる。
        var token = NewToken(); var hash = ApproveHash(revision.Id, token); long expires = 0;
        var gate = await WriteAsync<MailSettingsOutcome<MailSettingsSubmitView>?>(async () =>
        {
            var now = Now;
            if (!await IsAdminAsync(s, ct)) return (new(MailSettingsStatus.Forbidden), false);
            var state = await db.MailSettingsStates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
            var current = await db.MailSettingsRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.Id == revision.Id && r.State == "Draft" && r.CreatedBy == s.UserId, ct);
            if (current is null || !await IsLatestDraftAsync(state, current.Id, ct)) return (new(MailSettingsStatus.Conflict, Code: "not-candidate"), false);
            expires = now + (long)Options.ApprovalLifetime.TotalSeconds;
            await db.EmailTickets.Where(t => t.Id == ApproveTicketPrefix + revision.Id).ExecuteDeleteAsync(ct);
            db.EmailTickets.Add(new EmailTicket { Id = ApproveTicketPrefix + revision.Id, UserId = s.UserId, Hash = hash, Expires = expires });
            await db.SaveChangesAsync(ct);
            return (null, true);
        }, ct);
        if (gate is not null) return gate;
        await SetOutcomeAsync(key, "send", "sending");

        var link = settings.PublicOrigin + (SetupMode ? "/#/account/setup?revision=" : "/#/admin/mail?revision=") + revision.Id + "&approve=" + token;
        var mail = new OutgoingEmail(SemMessageId.For("mail-settings-approve", hash), email, "SEM メール送信設定の変更承認", ApproveBody(link, SetupMode));
        var sent = await MailProbe.SendAsync(target!, mail, Options.TestSendTimeout, probe, ct);
        var code = MailProbe.Code(sent);
        await SetOutcomeAsync(key, "send", code);
        if (sent != MailProbeResult.Accepted)
            await db.EmailTickets.Where(t => t.Id == ApproveTicketPrefix + revision.Id && t.Hash == hash).ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true), CancellationToken.None);
        return new(MailSettingsStatus.Ok, new(revision.Id, "send", code, mask, sent == MailProbeResult.Accepted ? At(expires) : null));
    }

    /// <summary>冪等用の監査行（<c>msa:</c>）の Detail の末尾（段階・結果コード）を更新する。再送（同じ operationId）はこの値を返し、接続確認・送信を繰り返さない。</summary>
    async Task SetOutcomeAsync(string key, string stage, string result)
    {
        var detail = await db.Audits.AsNoTracking().Where(a => a.Id == key).Select(a => a.Detail).SingleOrDefaultAsync(CancellationToken.None);
        if (detail is null) return;
        var head = detail.Contains("；段階=") ? detail[..detail.IndexOf("；段階=", StringComparison.Ordinal)] : detail;
        var next = head + "；段階=" + stage + "；結果=" + result;
        await db.Audits.Where(a => a.Id == key).ExecuteUpdateAsync(u => u.SetProperty(a => a.Detail, next), CancellationToken.None);
    }

    async Task<MailSettingsOutcome<MailSettingsSubmitView>> OutcomeOfAsync(string revisionId, string? detail, string email, CancellationToken ct)
    {
        string stage = "check", result = "checking";
        foreach (var part in (detail ?? "").Split('；'))
        {
            if (part.StartsWith("段階=", StringComparison.Ordinal)) stage = part[3..];
            else if (part.StartsWith("結果=", StringComparison.Ordinal)) result = part[3..];
        }
        var now = Now;
        var expires = result == "accepted"
            ? await db.EmailTickets.AsNoTracking().Where(t => t.Id == ApproveTicketPrefix + revisionId && !t.Used && t.Expires > now).Select(t => (long?)t.Expires).SingleOrDefaultAsync(ct)
            : null;
        return new(MailSettingsStatus.Ok, new(revisionId, stage, result, MaskAddress(email), expires is long e ? At(e) : null));
    }

    async Task<MailSettingsOutcome<MailSettingsSubmitView>> ReplaySubmitAsync(Prior prior, MailSettingsDraftInput i, string email, CancellationToken ct)
    {
        if (prior.Action != SubmittedAction) return new(MailSettingsStatus.Conflict, Code: "operationId");
        var r = await db.MailSettingsRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == prior.EntityId, ct);
        if (!SameInput(r, i)) return new(MailSettingsStatus.Conflict, Code: "operationId");
        return await OutcomeOfAsync(prior.EntityId, prior.Detail, email, ct);
    }

    async Task<MailSettingsOutcome<MailSettingsSubmitView>> ReplayResendAsync(Prior prior, MailSettingsTestInput i, string email, CancellationToken ct) =>
        prior.Action != ResentAction || prior.EntityId != i.RevisionId ? new(MailSettingsStatus.Conflict, Code: "operationId") : await OutcomeOfAsync(prior.EntityId, prior.Detail, email, ct);

    static string ApproveBody(string link, bool setup) =>
        (setup ? "SEM の初期設定で、メール送信設定（候補）の変更承認を依頼しました。\n\n初期設定を進めているブラウザーで次のリンクを開き、画面のボタンで承認してください。\n"
               : "SEM のメール送信設定（候補）の変更承認を依頼しました。接続の確認は済んでいます。\n\n変更を依頼した管理者のアカウントでログインした状態で次のリンクを開き、画面で理由を入力して承認すると、メール送信設定が切り替わります。リンクを開くだけでは何も変わりません。\n") +
        link + "\n\nこのリンクは送信から30分以内に限り、1回だけ有効です。心当たりがない場合は、このメールを破棄してください。\n";

    /// <summary>
    /// 変更の承認＝有効化（1トランザクション。T61）。再認証（初期設定は不要）→<c>BEGIN IMMEDIATE</c> 内で：権限・冪等・<c>expectedEpoch</c>・承認トークンの消費（保存した本人・期限内・一回限り）・
    /// 候補が <c>State=Draft</c> かつ最新・保存した本人のものであること→改訂を Verified・状態表の切替（Epoch+1。旧の有効は直前へ、旧の直前は Superseded）→監査 <c>mail-settings.approved</c>（変更項目と理由）。
    /// どこかで外れたら全体を巻き戻す（トークンの消費も戻り、期限内なら同じリンクで承認し直せる）。
    /// </summary>
    public async Task<MailSettingsOutcome<MailSettingsView>> ApproveAsync(AccountPasskeySession s, MailSettingsApproveInput input, CancellationToken ct)
    {
        var key = IdempotencyKey(s.UserId, input.OperationId);
        if (await PriorAsync(key, s.UserId, ct) is { } prior0) return await ReplayApproveAsync(s, prior0, input, ct);
        if (!SetupMode && !await ConsumeReauthAsync(s, MailSettingsPurpose.Approve, input.Credential, ct)) return new(MailSettingsStatus.Rejected, Code: "reauthentication");
        var reason = SetupMode ? SetupReason : input.Reason; // 検査済み（MailSettingsRules.ParseApprove）。初期設定は固定文
        var hash = ApproveHash(input.RevisionId, input.Token);

        var outcome = await WriteAsync<MailSettingsOutcome<MailSettingsView>?>(async () =>
        {
            var now = Now;
            if (!await IsAdminAsync(s, ct)) return (new(MailSettingsStatus.Forbidden), false);
            if (await PriorAsync(key, s.UserId, ct) is { } prior) return (await ReplayApproveAsync(s, prior, input, ct), false);
            var state = await db.MailSettingsStates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
            if ((state?.Epoch ?? 0) != input.ExpectedEpoch) return (new(MailSettingsStatus.Conflict, Code: "expectedEpoch"), false);
            // 一回限り：Used=0→1 の条件付き更新が1行のときだけ続行（同時承認は1件だけ通る）。トランザクションごと巻き戻れば消費も戻る。
            var used = await db.EmailTickets.Where(t => t.Id == ApproveTicketPrefix + input.RevisionId && t.Hash == hash && t.UserId == s.UserId && !t.Used && t.Expires > now)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true), ct);
            if (used != 1) return (new(MailSettingsStatus.Rejected, Code: "approval"), false);
            var r = await db.MailSettingsRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == input.RevisionId, ct);
            if (r is null || r.State != "Draft" || r.CreatedBy != s.UserId || r.Id == state?.ActiveRevisionId || r.Id == state?.PreviousRevisionId || !await IsLatestDraftAsync(state, r.Id, ct))
                return (new(MailSettingsStatus.Conflict, Code: "not-candidate"), false);
            var active = state?.ActiveRevisionId is null ? null : await db.MailSettingsRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == state.ActiveRevisionId, ct);
            var changed = await db.MailSettingsRevisions.Where(x => x.Id == r.Id && x.State == "Draft" && x.VerifiedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.State, "Verified").SetProperty(x => x.VerifiedAt, (long?)now).SetProperty(x => x.VerifiedBy, s.UserId)
                    .SetProperty(x => x.RowVersion, x => x.RowVersion + 1), ct);
            if (changed != 1) return (new(MailSettingsStatus.Conflict, Code: "not-candidate"), false);
            string? dropped = state?.PreviousRevisionId is { } old && old != r.Id ? old : null;
            if (state is null)
                db.MailSettingsStates.Add(new MailSettingsState { Id = 1, ActiveRevisionId = r.Id, PreviousRevisionId = null, Epoch = 1, ChangedAt = now, ChangedBy = s.UserId });
            else
            {
                var expected = input.ExpectedEpoch; var previousId = state.ActiveRevisionId;
                var moved = await db.MailSettingsStates.Where(x => x.Id == 1 && x.Epoch == expected)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.ActiveRevisionId, r.Id).SetProperty(x => x.PreviousRevisionId, previousId)
                        .SetProperty(x => x.Epoch, x => x.Epoch + 1).SetProperty(x => x.ChangedAt, now).SetProperty(x => x.ChangedBy, s.UserId), ct);
                if (moved != 1) return (new(MailSettingsStatus.Conflict, Code: "expectedEpoch"), false);
            }
            if (dropped is not null)
                await db.MailSettingsRevisions.Where(x => x.Id == dropped && x.State != "Superseded")
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.State, "Superseded").SetProperty(x => x.RowVersion, x => x.RowVersion + 1), ct);
            var detail = "承認：変更項目=" + ChangedFields(active, r) + "；理由=" + MailSettingsRules.AuditReason(reason);
            db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = ApprovedAction, EntityId = r.Id, At = now, Detail = detail });
            await db.SaveChangesAsync(ct);
            return (null, true);
        }, ct);
        return outcome ?? new(MailSettingsStatus.Ok, await ReadAsync(s, ct));
    }

    async Task<MailSettingsOutcome<MailSettingsView>> ReplayApproveAsync(AccountPasskeySession s, Prior prior, MailSettingsApproveInput i, CancellationToken ct) =>
        prior.Action != ApprovedAction || prior.EntityId != i.RevisionId ? new(MailSettingsStatus.Conflict, Code: "operationId") : new(MailSettingsStatus.Ok, await ReadAsync(s, ct));

    /// <summary>承認した改訂と有効な改訂の変更項目名だけ（値は書かない）。パスワードは保護済みの値が違うときだけ（引き継ぎは同じバイト列）。</summary>
    static string ChangedFields(MailSettingsRevision? active, MailSettingsRevision r)
    {
        var fields = new List<string>();
        if (active is null || active.Host != r.Host) fields.Add("host");
        if (active is null || active.Port != r.Port) fields.Add("port");
        if (active is null || active.Security != r.Security) fields.Add("security");
        if (active is null || active.Username != r.Username) fields.Add("username");
        if (r.ProtectedPassword is not null && (active?.ProtectedPassword is null || !active.ProtectedPassword.SequenceEqual(r.ProtectedPassword))) fields.Add("password");
        if (active is null || active.FromAddress != r.FromAddress) fields.Add("fromAddress");
        if (active is null || active.FromDisplayName != r.FromDisplayName) fields.Add("fromDisplayName");
        return fields.Count == 0 ? "なし" : string.Join(",", fields);
    }

    /// <summary>
    /// 承認待ちの状態（T61）。最新の候補（Draft）について：保存した本人には <c>awaiting</c>（有効な承認リンクあり）／<c>expired</c>（期限切れ）と、変更内容の要約（Q49。パスワード・ユーザー名は含めない）。
    /// 他の管理者の承認待ちは <c>other</c> だけ（値・IDを返さない）。接続確認・送信に失敗した候補（有効なリンクが無い）は null。
    /// </summary>
    public async Task<MailSettingsPendingView?> ReadPendingAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var now = Now;
        var state = await db.MailSettingsStates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
        var candidate = await CandidateQuery(state).AsNoTracking().Where(r => r.State == "Draft").OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).FirstOrDefaultAsync(ct);
        if (candidate is null) return null;
        var ticket = await db.EmailTickets.AsNoTracking().Where(t => t.Id == ApproveTicketPrefix + candidate.Id && !t.Used).Select(t => new { t.Expires }).SingleOrDefaultAsync(ct);
        if (ticket is null) return null;
        if (candidate.CreatedBy != s.UserId) return ticket.Expires > now ? new("other", null, null, null) : null;
        return new(ticket.Expires > now ? "awaiting" : "expired", candidate.Id, At(ticket.Expires),
            new(candidate.Host, candidate.Port, SecurityName(candidate.Security), candidate.FromAddress, candidate.FromDisplayName));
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
