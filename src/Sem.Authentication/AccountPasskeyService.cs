using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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

/// <summary>検証済みの通常セッション（Application）。ユーザー・セッション・SecurityStampへ束縛する。</summary>
public sealed record AccountPasskeySession(string UserId, string SessionHash, string Stamp);

public enum AccountPasskeyStatus { Ok, Rejected, NotFound, Conflict, Throttled, MailUnavailable, EmailUnconfirmed }

/// <summary>失敗の理由は区別しない（Rejected）。呼び出し側へ秘密や存在の手がかりを返さない。</summary>
public sealed record AccountPasskeyOutcome<T>(AccountPasskeyStatus Status, T? Value = default)
{
    public bool Ok => Status == AccountPasskeyStatus.Ok;
}

/// <summary>鍵の一覧項目。Credential IDは出さず、ユーザー別の不透明な参照（ref）だけを返す。</summary>
public sealed record AccountPasskeyKey(string Ref, string Name, DateTimeOffset CreatedAt);
/// <summary>追加手続きの状態。stageは reauthentication／email／registration。</summary>
public sealed record AccountPasskeyAddition(string Id, string Stage, DateTimeOffset ExpiresAt, DateTimeOffset? RegistrationUntil);
public sealed record AccountPasskeyState(IReadOnlyList<AccountPasskeyKey> Keys, AccountPasskeyAddition? Addition);
/// <summary>追加の開始（再認証用options）。Optionsは標準Identityが作ったJSONをそのまま渡す。</summary>
public sealed record AccountPasskeyAdditionStart(string Id, string Options, DateTimeOffset ExpiresAt);
public sealed record AccountPasskeyReauthenticated(AccountPasskeyAddition Addition, bool MailAccepted);
public sealed record AccountPasskeyDeletionStart(string ProofId, string Options, DateTimeOffset ExpiresAt, bool MailAccepted);

/// <summary>
/// アカウントのパスキー追加・削除のドメイン処理。暗号検証は<see cref="IPasskeyEnrollment"/>（作成）と
/// <see cref="IPasskeyReauthentication"/>（assertion）の境界に委ね、独自実装を持たない。
/// 状態遷移は<c>PasskeyAdditions</c>／<c>PasskeyDeletionProofs</c>の条件付きUPDATE（1行でなければ拒否）で行い、
/// 複数の書込みを伴う操作はBEGIN IMMEDIATEトランザクションで直列化する。トークンは平文保存せず、用途接頭辞付きSHA-256で保存する。
/// メールアドレスも行へは平文で置かず、用途接頭辞付きハッシュで「追加の開始時と同じアドレスか」だけを確認する。
/// 監査（Audits）はこのPRでは書かない（WP14の後続）。
/// </summary>
public sealed class AccountPasskeyService(
    ApplicationDbContext db,
    IUserStore<ApplicationUser> userStore,
    IPasskeyEnrollment enrollment,
    IPasskeyReauthentication reauthentication,
    AuthenticationSettings settings,
    TimeProvider clock,
    IOptions<PasskeyAdditionOptions> options,
    PasskeyAdditionResendThrottle resendThrottle,
    ILogger<AccountPasskeyService> logger,
    ISemEmailSender? mail = null,
    IAuthMailTemplates? templates = null,
    IAccountSecurityNotifier? securityNotice = null)
{
    public const string EmailTokenPurpose = "passkey-add-email:";
    public const string DeleteEmailTokenPurpose = "passkey-delete-email:";
    const string AddressPurpose = "passkey-add-address:";
    const string RefPurpose = "passkey-ref:";
    const string DeletePurpose = "passkey-delete:";
    const string ReauthChallengePurpose = "passkey-add-reauth-challenge:";
    const string CreationChallengePurpose = "passkey-add-creation-challenge:";
    const string DeleteChallengePurpose = "passkey-delete-challenge:";
    public const int MaxNameLength = 60;

    /// <summary>メール送信が実際に使える配置か。未設定（Disabled・未登録）なら追加を始めない。</summary>
    public bool MailAvailable => SemMail.IsAvailable(mail);

    PasskeyAdditionOptions Options => options.Value;
    long Now => clock.GetUtcNow().ToUnixTimeSeconds();
    static string Hash(string purpose, string value) => AuthenticationSession.Hash(purpose + value);
    static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    static DateTimeOffset At(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix);
    static string Encode(byte[] id) => WebEncoders.Base64UrlEncode(id);
    /// <summary>ユーザー別の不透明な参照。ユーザーIDを含めて他人の鍵と衝突・照合できないようにする。</summary>
    public static string KeyRef(string userId, byte[] credentialId) => Hash(RefPurpose, userId + ":" + Encode(credentialId));
    static string DeleteHash(string userId, byte[] credentialId) => Hash(DeletePurpose, userId + ":" + Encode(credentialId));
    IUserPasskeyStore<ApplicationUser> PasskeyStore =>
        userStore as IUserPasskeyStore<ApplicationUser> ?? throw new InvalidOperationException("Passkey store is required.");

    sealed record Owner(string Id, string? UserName, string DisplayName, string? Email, string? NormalizedEmail);
    static string AddressHash(Owner o) => Hash(AddressPurpose, o.NormalizedEmail ?? "");

    // ---- 共通 ------------------------------------------------------------------------------

    /// <summary>有効・メール確認済み・stampが一致する本人。外れたらnull（理由は区別しない）。</summary>
    async Task<Owner?> LoadOwnerAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var u = await db.Users.AsNoTracking().Where(x => x.Id == s.UserId)
            .Select(x => new { x.Id, x.UserName, x.DisplayName, x.Email, x.NormalizedEmail, x.Enabled, x.EmailConfirmed, x.SecurityStamp }).SingleOrDefaultAsync(ct);
        if (u is not { Enabled: true, EmailConfirmed: true } || u.SecurityStamp != s.Stamp || string.IsNullOrEmpty(u.Email) || string.IsNullOrEmpty(u.NormalizedEmail)) return null;
        return new Owner(u.Id, u.UserName, u.DisplayName, u.Email, u.NormalizedEmail);
    }

    /// <summary>このセッションの、まだ有効な追加手続き（取消・完了・期限切れ・stamp変更を除く）。</summary>
    IQueryable<PasskeyAddition> ActiveAdditions(AccountPasskeySession s, long now) =>
        db.PasskeyAdditions.Where(a => a.UserId == s.UserId && a.SessionHash == s.SessionHash && !a.Cancelled && a.CompletedAt == null &&
            a.Expires > now && (a.RegistrationUntil == null || a.RegistrationUntil > now) && a.SecurityStamp == s.Stamp);

    static AccountPasskeyAddition View(PasskeyAddition a) => new(a.Id,
        a.ReauthenticatedAt is null ? "reauthentication" : a.EmailVerifiedAt is null ? "email" : "registration",
        At(a.Expires), a.RegistrationUntil is long r ? At(r) : null);

    async Task<List<UserPasskeyInfo>> KeysAsync(string userId, CancellationToken ct) =>
        (await PasskeyStore.GetPasskeysAsync(new ApplicationUser { Id = userId }, ct)).OrderBy(k => k.CreatedAt).ThenBy(k => Encode(k.CredentialId), StringComparer.Ordinal).ToList();

    internal static string ChallengeOf(string optionsJson)
    {
        using var parsed = JsonDocument.Parse(optionsJson);
        return parsed.RootElement.GetProperty("challenge").GetString() ?? throw new JsonException();
    }

    internal static bool TryReadChallenge(string credential, out string challenge)
    {
        try { challenge = EnrollmentAttemptStore.ReadChallenge(credential); return challenge.Length > 0; }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
        { challenge = ""; return false; }
    }

    /// <summary>名前: NFC正規化・前後空白除去・1〜60文字。制御・書式（Cf・双方向制御）・行/段落区切り・私用・未割当・不正サロゲートは拒否。</summary>
    public static string? NormalizeName(string raw)
    {
        string name;
        try { name = raw.Normalize(NormalizationForm.FormC).Trim(); }
        catch (ArgumentException) { return null; }
        if (name.Length is < 1 or > MaxNameLength) return null;
        foreach (var rune in name.EnumerateRunes())
        {
            if (rune.Value == 0xFFFD) return null; // 不正なUTF-16
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or
                UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) return null;
        }
        return name;
    }

    // ---- state -----------------------------------------------------------------------------

    public async Task<AccountPasskeyState> GetStateAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var keys = (await KeysAsync(s.UserId, ct)).Select(k => new AccountPasskeyKey(KeyRef(s.UserId, k.CredentialId),
            string.IsNullOrWhiteSpace(k.Name) ? "パスキー" : k.Name, k.CreatedAt)).ToList();
        var row = await ActiveAdditions(s, Now).AsNoTracking().OrderByDescending(a => a.Created).FirstOrDefaultAsync(ct);
        return new AccountPasskeyState(keys, row is null ? null : View(row));
    }

    // ---- 追加 1. add-begin -----------------------------------------------------------------

    /// <summary>
    /// 同じセッションの未完了の追加を取り消し、再認証用のassertion optionsを作る。メール送信が使えない配置ではDBを変えない。
    /// </summary>
    public async Task<AccountPasskeyOutcome<AccountPasskeyAdditionStart>> BeginAddAsync(AccountPasskeySession s, CancellationToken ct)
    {
        if (!MailAvailable) return new(AccountPasskeyStatus.MailUnavailable);
        var owner = await LoadOwnerAsync(s, ct);
        if (owner is null) return new(AccountPasskeyStatus.Rejected);
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == s.UserId, ct);
        var optionsJson = await reauthentication.CreateOptionsAsync(user);
        var challengeHash = Hash(ReauthChallengePurpose, ChallengeOf(optionsJson));

        return await WriteAsync<AccountPasskeyOutcome<AccountPasskeyAdditionStart>>(async () =>
        {
            var now = Now;
            if (await LoadOwnerAsync(s, ct) is not { } current) return (new(AccountPasskeyStatus.Rejected), false);
            await db.PasskeyAdditions.Where(a => a.UserId == s.UserId && a.SessionHash == s.SessionHash && !a.Cancelled && a.CompletedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.Cancelled, true), ct);
            var expires = now + (long)Options.ChallengeLifetime.TotalSeconds;
            var row = new PasskeyAddition
            {
                UserId = s.UserId, SessionHash = s.SessionHash, Email = AddressHash(current), SecurityStamp = s.Stamp,
                ReauthenticationChallengeHash = challengeHash, Created = now, Expires = expires
            };
            db.PasskeyAdditions.Add(row);
            await db.SaveChangesAsync(ct);
            return (new(AccountPasskeyStatus.Ok, new AccountPasskeyAdditionStart(row.Id, optionsJson, At(expires))), true);
        }, ct);
    }

    // ---- 追加 2. add-reauth ----------------------------------------------------------------

    /// <summary>
    /// challengeを一回限りで消費→assertionを検証（本人一致・UV）→全体期限（15分・固定）とメールトークンを保存してコミット→送信。
    /// 検証に失敗した追加手続きは取り消す（失敗した試行を再利用させない）。送信が失敗しても手続きは残り、再送できる。
    /// </summary>
    public async Task<AccountPasskeyOutcome<AccountPasskeyReauthenticated>> ReauthenticateAsync(AccountPasskeySession s, string id, string credential, CancellationToken ct)
    {
        if (!MailAvailable) return new(AccountPasskeyStatus.MailUnavailable);
        if (!TryReadChallenge(credential, out var challenge)) return new(AccountPasskeyStatus.Rejected);
        var now = Now; var challengeHash = Hash(ReauthChallengePurpose, challenge);
        var consumed = await db.PasskeyAdditions.Where(a => a.Id == id && a.UserId == s.UserId && a.SessionHash == s.SessionHash && !a.Cancelled &&
                a.CompletedAt == null && a.ReauthenticatedAt == null && a.ReauthenticationChallengeHash == challengeHash && a.Expires > now && a.SecurityStamp == s.Stamp)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.ReauthenticationChallengeHash, (string?)null), ct);
        if (consumed != 1) return new(AccountPasskeyStatus.Rejected);

        PasskeyReauthenticationResult verified;
        try { verified = await reauthentication.VerifyAsync(credential); }
        catch (Exception e) when (e is InvalidOperationException or JsonException or FormatException or ArgumentException)
        {
            await CancelRowAsync(s, id, ct);
            return new(AccountPasskeyStatus.Rejected);
        }
        if (!verified.Succeeded || !verified.UserVerified || verified.UserId != s.UserId)
        {
            await CancelRowAsync(s, id, ct);
            return new(AccountPasskeyStatus.Rejected);
        }

        var token = NewToken(); Owner? owner = null; PasskeyAddition? saved = null;
        var status = await WriteAsync(async () =>
        {
            owner = await LoadOwnerAsync(s, ct);
            if (owner is null) return (AccountPasskeyStatus.Rejected, false);
            var current = Now;
            var row = await ActiveAdditions(s, current).AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);
            if (row is null || row.Email != AddressHash(owner)) return (AccountPasskeyStatus.Rejected, false); // メール変更で失効
            var expires = current + (long)Options.AdditionLifetime.TotalSeconds;
            var changed = await db.PasskeyAdditions.Where(a => a.Id == id && a.UserId == s.UserId && a.SessionHash == s.SessionHash && !a.Cancelled &&
                    a.CompletedAt == null && a.ReauthenticatedAt == null && a.ReauthenticationChallengeHash == null && a.Expires > current && a.SecurityStamp == s.Stamp)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.ReauthenticatedAt, (long?)current).SetProperty(a => a.Expires, expires)
                    .SetProperty(a => a.EmailTokenHash, (string?)Hash(EmailTokenPurpose, token)), ct);
            if (changed != 1) return (AccountPasskeyStatus.Rejected, false);
            saved = await db.PasskeyAdditions.AsNoTracking().SingleAsync(a => a.Id == id, ct);
            return (AccountPasskeyStatus.Ok, true);
        }, ct);
        if (status != AccountPasskeyStatus.Ok || owner is null || saved is null) return new(AccountPasskeyStatus.Rejected);
        resendThrottle.Start(id, clock.GetUtcNow(), Options.ResendInterval, At(saved.Expires));

        // 送信はコミット後。失敗しても追加手続きは取り消さない（利用者は再送できる）。
        var addLink = settings.PublicOrigin + "/#/account/passkeys?addition=" + token;
        var accepted = await SendNoticeAsync(owner.Email!, SemMessageId.For("passkey-add-verify", Hash(EmailTokenPurpose, token)), AuthMailKinds.PasskeyAddVerify,
            "SEM パスキー追加の確認", VerifyBody(addLink), ct, AuthMailComposer.LinkValues(addLink, "15分"));
        return new(AccountPasskeyStatus.Ok, new AccountPasskeyReauthenticated(View(saved), accepted));
    }

    async Task CancelRowAsync(AccountPasskeySession s, string id, CancellationToken ct) =>
        await db.PasskeyAdditions.Where(a => a.Id == id && a.UserId == s.UserId && a.SessionHash == s.SessionHash && !a.Cancelled && a.CompletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Cancelled, true), ct);

    // ---- 追加 3. add-resend ----------------------------------------------------------------

    /// <summary>メール確認前だけ。旧トークンを無効にして新トークンを送る。<b>Expiresは変えない</b>（再送で全体期限を延ばせない）。</summary>
    public async Task<AccountPasskeyOutcome<AccountPasskeyReauthenticated>> ResendAsync(AccountPasskeySession s, string id, CancellationToken ct)
    {
        if (!MailAvailable) return new(AccountPasskeyStatus.MailUnavailable);
        var now = Now;
        var existing = await ActiveAdditions(s, now).AsNoTracking().SingleOrDefaultAsync(a => a.Id == id && a.ReauthenticatedAt != null && a.EmailVerifiedAt == null, ct);
        if (existing is null) return new(AccountPasskeyStatus.Rejected);
        if (!resendThrottle.TryEnter(id, clock.GetUtcNow(), Options.ResendInterval, Options.MaxResends, At(existing.Expires)))
            return new(AccountPasskeyStatus.Throttled);

        var token = NewToken(); Owner? owner = null; PasskeyAddition? saved = null;
        var status = await WriteAsync(async () =>
        {
            owner = await LoadOwnerAsync(s, ct);
            if (owner is null) return (AccountPasskeyStatus.Rejected, false);
            var current = Now;
            var row = await ActiveAdditions(s, current).AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);
            if (row is null || row.Email != AddressHash(owner)) return (AccountPasskeyStatus.Rejected, false);
            var changed = await db.PasskeyAdditions.Where(a => a.Id == id && a.UserId == s.UserId && a.SessionHash == s.SessionHash && !a.Cancelled &&
                    a.CompletedAt == null && a.ReauthenticatedAt != null && a.EmailVerifiedAt == null && a.Expires > current && a.SecurityStamp == s.Stamp)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.EmailTokenHash, (string?)Hash(EmailTokenPurpose, token)), ct); // Expiresは更新しない
            if (changed != 1) return (AccountPasskeyStatus.Rejected, false);
            saved = await db.PasskeyAdditions.AsNoTracking().SingleAsync(a => a.Id == id, ct);
            return (AccountPasskeyStatus.Ok, true);
        }, ct);
        if (status != AccountPasskeyStatus.Ok || owner is null || saved is null) return new(AccountPasskeyStatus.Rejected);
        var addLink = settings.PublicOrigin + "/#/account/passkeys?addition=" + token;
        var accepted = await SendNoticeAsync(owner.Email!, SemMessageId.For("passkey-add-verify", Hash(EmailTokenPurpose, token)), AuthMailKinds.PasskeyAddVerify,
            "SEM パスキー追加の確認", VerifyBody(addLink), ct, AuthMailComposer.LinkValues(addLink, "15分"));
        return new(AccountPasskeyStatus.Ok, new AccountPasskeyReauthenticated(View(saved), accepted));
    }

    // ---- 追加 4. add-confirm ---------------------------------------------------------------

    /// <summary>
    /// メール確認。<b>利用者のボタン操作でだけ呼ぶ</b>（リンクを開いただけで消費しない＝プリフェッチで失効しない）。
    /// トークンのハッシュ・本人・セッション・未確認・期限内を条件に一回だけ消費し、作成可能時間を
    /// <c>min(全体期限, 確認+5分)</c>へ決める。
    /// </summary>
    public Task<AccountPasskeyOutcome<AccountPasskeyAddition>> ConfirmAsync(AccountPasskeySession s, string token, CancellationToken ct) =>
        WriteAsync<AccountPasskeyOutcome<AccountPasskeyAddition>>(async () =>
        {
            var now = Now; var hash = Hash(EmailTokenPurpose, token);
            if (await LoadOwnerAsync(s, ct) is not { } owner) return (new(AccountPasskeyStatus.Rejected), false);
            var row = await ActiveAdditions(s, now).AsNoTracking().SingleOrDefaultAsync(a => a.EmailTokenHash == hash && a.ReauthenticatedAt != null && a.EmailVerifiedAt == null, ct);
            if (row is null || row.Email != AddressHash(owner)) return (new(AccountPasskeyStatus.Rejected), false);
            var until = Math.Min(row.Expires, now + (long)Options.RegistrationWindow.TotalSeconds);
            var changed = await db.PasskeyAdditions.Where(a => a.Id == row.Id && a.EmailTokenHash == hash && a.UserId == s.UserId && a.SessionHash == s.SessionHash &&
                    !a.Cancelled && a.CompletedAt == null && a.ReauthenticatedAt != null && a.EmailVerifiedAt == null && a.Expires > now && a.SecurityStamp == s.Stamp)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.EmailVerifiedAt, (long?)now).SetProperty(a => a.RegistrationUntil, (long?)until)
                    .SetProperty(a => a.EmailTokenHash, (string?)null), ct); // トークンは一回限り
            if (changed != 1) return (new(AccountPasskeyStatus.Rejected), false);
            var saved = await db.PasskeyAdditions.AsNoTracking().SingleAsync(a => a.Id == row.Id, ct);
            return (new(AccountPasskeyStatus.Ok, View(saved)), true);
        }, ct);

    // ---- 追加 5. add-options ---------------------------------------------------------------

    /// <summary>メール確認済みで<c>RegistrationUntil</c>が未来のときだけ、作成optionsを出し、challengeのハッシュを保存する。</summary>
    public async Task<AccountPasskeyOutcome<string>> CreationOptionsAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var now = Now;
        if (await LoadOwnerAsync(s, ct) is not { } owner) return new(AccountPasskeyStatus.Rejected);
        var row = await ActiveAdditions(s, now).AsNoTracking().OrderByDescending(a => a.Created)
            .FirstOrDefaultAsync(a => a.ReauthenticatedAt != null && a.EmailVerifiedAt != null && a.RegistrationUntil != null, ct);
        if (row is null || row.Email != AddressHash(owner)) return new(AccountPasskeyStatus.Rejected);
        var optionsJson = await enrollment.CreateOptionsAsync(new PasskeyUserEntity { Id = owner.Id, Name = owner.UserName ?? owner.Email!, DisplayName = owner.DisplayName });
        var hash = Hash(CreationChallengePurpose, ChallengeOf(optionsJson));
        var changed = await db.PasskeyAdditions.Where(a => a.Id == row.Id && a.UserId == s.UserId && a.SessionHash == s.SessionHash && !a.Cancelled &&
                a.CompletedAt == null && a.EmailVerifiedAt != null && a.RegistrationUntil > now && a.SecurityStamp == s.Stamp)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.CreationChallengeHash, (string?)hash), ct);
        return changed == 1 ? new(AccountPasskeyStatus.Ok, optionsJson) : new(AccountPasskeyStatus.Rejected);
    }

    // ---- 追加 6. add-complete --------------------------------------------------------------

    /// <summary>
    /// attestationを検証（UV・UserEntity一致）→1つのIMMEDIATEトランザクションで
    /// challenge消費＋<c>CompletedAt</c>の条件付きUPDATE→stamp・メールの再確認→重複Credentialの拒否→名前付きで鍵を保存。
    /// どこかで失敗したら全体を巻き戻す。コミット後に通知メール（リンク無し）を送る。送信失敗でも追加は取り消さない。
    /// </summary>
    public async Task<AccountPasskeyOutcome<bool>> CompleteAddAsync(AccountPasskeySession s, string credential, string rawName, CancellationToken ct)
    {
        var name = NormalizeName(rawName);
        if (name is null || !TryReadChallenge(credential, out var challenge)) return new(AccountPasskeyStatus.Rejected);
        var now = Now; var challengeHash = Hash(CreationChallengePurpose, challenge);
        if (await LoadOwnerAsync(s, ct) is not { } owner0) return new(AccountPasskeyStatus.Rejected);
        var row0 = await ActiveAdditions(s, now).AsNoTracking().SingleOrDefaultAsync(a => a.CreationChallengeHash == challengeHash && a.EmailVerifiedAt != null, ct);
        if (row0 is null || row0.Email != AddressHash(owner0)) return new(AccountPasskeyStatus.Rejected);

        PasskeyAttestationResult attestation;
        try { attestation = await enrollment.VerifyAsync(credential); }
        catch (Exception e) when (e is InvalidOperationException or JsonException or FormatException or ArgumentException)
        {
            await BurnCreationChallengeAsync(row0.Id, challengeHash, ct);
            return new(AccountPasskeyStatus.Rejected);
        }
        if (!attestation.Succeeded || attestation.Passkey is null || !attestation.Passkey.IsUserVerified || attestation.UserEntity?.Id != s.UserId)
        {
            await BurnCreationChallengeAsync(row0.Id, challengeHash, ct); // 失敗した試行のchallengeは再使用させない
            return new(AccountPasskeyStatus.Rejected);
        }
        var passkey = attestation.Passkey; passkey.Name = name;

        Owner? owner = null;
        var status = await WriteAsync(async () =>
        {
            try
            {
                var current = Now;
                // ① challenge消費と完了印を同じ条件付きUPDATEで。1行でなければ拒否（同時完了・期限切れ・取消・stamp変更）。
                var changed = await db.PasskeyAdditions.Where(a => a.Id == row0.Id && a.UserId == s.UserId && a.SessionHash == s.SessionHash && !a.Cancelled &&
                        a.CompletedAt == null && a.EmailVerifiedAt != null && a.RegistrationUntil > current && a.CreationChallengeHash == challengeHash && a.SecurityStamp == s.Stamp)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.CreationChallengeHash, (string?)null).SetProperty(a => a.CompletedAt, (long?)current), ct);
                if (changed != 1) return (AccountPasskeyStatus.Rejected, false);
                // ② stamp・メールの再確認（確認後の変更を検知）
                owner = await LoadOwnerAsync(s, ct);
                if (owner is null || row0.Email != AddressHash(owner)) return (AccountPasskeyStatus.Rejected, false);
                // ③ 既存のCredentialIDを上書きしない（標準ストアのAddOrUpdateは同IDを別ユーザーへ付け替え得るため）
                var credentialId = passkey.CredentialId;
                if (await db.UserPasskeys.AnyAsync(p => p.CredentialId == credentialId, ct)) return (AccountPasskeyStatus.Rejected, false);
                // ④ 名前付きで保存（標準ストア経由）
                await PasskeyStore.AddOrUpdatePasskeyAsync(new ApplicationUser { Id = s.UserId }, passkey, ct);
                await db.SaveChangesAsync(ct);
                return (AccountPasskeyStatus.Ok, true);
            }
            catch (DbUpdateException) { return (AccountPasskeyStatus.Rejected, false); } // 例外本文（Credential ID等）は記録しない。全体を巻き戻す。
        }, ct);
        if (status != AccountPasskeyStatus.Ok || owner is null) return new(AccountPasskeyStatus.Rejected);

        await SendNoticeAsync(owner.Email!, SemMessageId.For("passkey-added", row0.Id), AuthMailKinds.PasskeyAdded, "SEM パスキーが追加されました", AddedBody(), ct);
        await NotifyInboxAsync(owner.Id, AccountSecurityNoticeKinds.PasskeyAdded, row0.Id, ct);
        return new(AccountPasskeyStatus.Ok, true);
    }

    Task BurnCreationChallengeAsync(string id, string hash, CancellationToken ct) =>
        db.PasskeyAdditions.Where(a => a.Id == id && a.CreationChallengeHash == hash)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.CreationChallengeHash, (string?)null), ct);

    // ---- 追加 7. add-cancel ----------------------------------------------------------------

    /// <summary>本人とセッションが一致するときだけ取り消す（1行でなければNotFound＝存在の手がかりを出さない）。</summary>
    public async Task<AccountPasskeyStatus> CancelAddAsync(AccountPasskeySession s, string id, CancellationToken ct)
    {
        var changed = await db.PasskeyAdditions.Where(a => a.Id == id && a.UserId == s.UserId && a.SessionHash == s.SessionHash && !a.Cancelled && a.CompletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Cancelled, true).SetProperty(a => a.EmailTokenHash, (string?)null).SetProperty(a => a.CreationChallengeHash, (string?)null), ct);
        return changed == 1 ? AccountPasskeyStatus.Ok : AccountPasskeyStatus.NotFound;
    }

    // ---- 名称変更 -----------------------------------------------------------------------------

    /// <summary>
    /// 本人のパスキーの表示名だけを変える（Credential・署名回数・作成日時は変えない）。再認証は要らない（名前は認証の根拠でないため）。
    /// 他人のref・存在しないrefは一律NotFound。名前は追加時と同じ規則（NFC・1〜60文字・制御文字不可）。
    /// </summary>
    public async Task<AccountPasskeyStatus> RenameAsync(AccountPasskeySession s, string keyRef, string rawName, CancellationToken ct)
    {
        var name = NormalizeName(rawName);
        if (name is null) return AccountPasskeyStatus.Rejected;
        if (await LoadOwnerAsync(s, ct) is null) return AccountPasskeyStatus.Rejected;
        var target = (await KeysAsync(s.UserId, ct)).FirstOrDefault(k => KeyRef(s.UserId, k.CredentialId) == keyRef);
        if (target is null) return AccountPasskeyStatus.NotFound;
        return await WriteAsync(async () =>
        {
            try
            {
                // 標準ストア経由で、同じ本人・同じCredentialIDの行の名前だけを更新する（Credentialの中身は変えない）。
                target.Name = name;
                await PasskeyStore.AddOrUpdatePasskeyAsync(new ApplicationUser { Id = s.UserId }, target, ct);
                await db.SaveChangesAsync(ct);
                return (AccountPasskeyStatus.Ok, true);
            }
            catch (DbUpdateException) { return (AccountPasskeyStatus.Rejected, false); }
        }, ct);
    }

    // ---- 削除 1. delete-begin --------------------------------------------------------------

    /// <summary>
    /// 削除用の証明行（CredentialHash・ChallengeHash・5分）と、本人の<b>任意の鍵</b>で署名できるassertion optionsを返す。
    /// 削除する鍵そのものの再認証は要求しない（紛失した鍵も消せる）。他人のref・存在しないrefは一律NotFound。
    /// </summary>
    public async Task<AccountPasskeyOutcome<AccountPasskeyDeletionStart>> BeginDeleteAsync(AccountPasskeySession s, string keyRef, CancellationToken ct)
    {
        if (!MailAvailable) return new(AccountPasskeyStatus.MailUnavailable); // メールで確認できない間は削除を始めさせない（QNT19）
        if (await LoadOwnerAsync(s, ct) is null) return new(AccountPasskeyStatus.Rejected);
        var target = (await KeysAsync(s.UserId, ct)).FirstOrDefault(k => KeyRef(s.UserId, k.CredentialId) == keyRef);
        if (target is null) return new(AccountPasskeyStatus.NotFound);
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == s.UserId, ct);
        var optionsJson = await reauthentication.CreateOptionsAsync(user);
        var challengeHash = Hash(DeleteChallengePurpose, ChallengeOf(optionsJson));
        var credentialHash = DeleteHash(s.UserId, target.CredentialId);
        var token = NewToken(); Owner? owner = null;

        var started = await WriteAsync<AccountPasskeyOutcome<AccountPasskeyDeletionStart>>(async () =>
        {
            var now = Now;
            if ((owner = await LoadOwnerAsync(s, ct)) is null) return (new(AccountPasskeyStatus.Rejected), false);
            // 同じ鍵への未消費の証明は取り消す。期限切れの証明は掃除する。別の鍵の証明は残す。
            await db.PasskeyDeletionProofs.Where(p => p.UserId == s.UserId && p.ConsumedAt == null && p.SessionHash == s.SessionHash && p.CredentialHash == credentialHash)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.ConsumedAt, (long?)now).SetProperty(p => p.ChallengeHash, (string?)null), ct);
            await db.PasskeyDeletionProofs.Where(p => p.UserId == s.UserId && p.ExpiresAt <= now).ExecuteDeleteAsync(ct);
            var expires = now + (long)Options.AdditionLifetime.TotalSeconds; // メールの確認を挟むため、追加と同じ15分
            var proof = new PasskeyDeletionProof
            {
                UserId = s.UserId, CredentialHash = credentialHash, SessionHash = s.SessionHash, SecurityStamp = s.Stamp,
                ChallengeHash = challengeHash, CreatedAt = now, ExpiresAt = expires,
                EmailTokenHash = Hash(DeleteEmailTokenPurpose, token), EmailSentAt = now
            };
            db.PasskeyDeletionProofs.Add(proof);
            await db.SaveChangesAsync(ct);
            return (new(AccountPasskeyStatus.Ok, new AccountPasskeyDeletionStart(proof.Id, optionsJson, At(expires), false)), true);
        }, ct);
        if (started.Status != AccountPasskeyStatus.Ok || owner is null) return started;
        // 送信はコミット後。失敗しても証明は残る（確認できないので削除は完了しない。もう一度始めると再送される）。
        var link = settings.PublicOrigin + "/#/account/passkeys?deletion=" + token;
        var accepted = await SendNoticeAsync(owner.Email!, SemMessageId.For("passkey-delete-verify", Hash(DeleteEmailTokenPurpose, token)), AuthMailKinds.PasskeyDeleteVerify,
            "SEM パスキー削除の確認", DeleteVerifyBody(link), ct, AuthMailComposer.LinkValues(link, "15分"));
        return new(AccountPasskeyStatus.Ok, started.Value! with { MailAccepted = accepted });
    }

    // ---- 削除 1b. delete-confirm（メールのリンク） -------------------------------------------

    /// <summary>メールのリンクのトークンで、同じログインセッションの削除の証明を「メール確認済み」にする。トークンは一回限り。</summary>
    public Task<AccountPasskeyOutcome<bool>> ConfirmDeleteAsync(AccountPasskeySession s, string token, CancellationToken ct) =>
        WriteAsync<AccountPasskeyOutcome<bool>>(async () =>
        {
            var now = Now; var hash = Hash(DeleteEmailTokenPurpose, token);
            if (await LoadOwnerAsync(s, ct) is null) return (new(AccountPasskeyStatus.Rejected), false);
            var changed = await db.PasskeyDeletionProofs.Where(p => p.EmailTokenHash == hash && p.UserId == s.UserId && p.SessionHash == s.SessionHash && p.ConsumedAt == null &&
                    p.EmailConfirmedAt == null && p.ExpiresAt > now && p.SecurityStamp == s.Stamp)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.EmailConfirmedAt, (long?)now).SetProperty(p => p.EmailTokenHash, (string?)null), ct);
            return changed == 1 ? (new(AccountPasskeyStatus.Ok, true), true) : (new(AccountPasskeyStatus.Rejected), false);
        }, ct);

    // ---- 削除 2. delete-complete -----------------------------------------------------------

    /// <summary>
    /// assertionを検証（本人一致・UV）→1つのIMMEDIATEトランザクションで証明を消費し、
    /// <c>DELETE … WHERE UserId AND CredentialId AND (SELECT COUNT(*) … WHERE UserId)&gt;1</c>。0行ならConflict（最後の鍵は削除不可）。
    /// 件数の確認と削除を同じ1文で行うため、2本の鍵を同時に削除しても成功は1件だけで、鍵が0本にならない。
    /// </summary>
    public async Task<AccountPasskeyOutcome<bool>> CompleteDeleteAsync(AccountPasskeySession s, string proofId, string credential, CancellationToken ct)
    {
        if (!TryReadChallenge(credential, out var challenge)) return new(AccountPasskeyStatus.Rejected);
        var now = Now; var challengeHash = Hash(DeleteChallengePurpose, challenge);
        var proof = await db.PasskeyDeletionProofs.AsNoTracking().SingleOrDefaultAsync(p => p.Id == proofId && p.UserId == s.UserId && p.SessionHash == s.SessionHash &&
            p.ConsumedAt == null && p.ExpiresAt > now && p.ChallengeHash == challengeHash && p.SecurityStamp == s.Stamp, ct);
        if (proof is null) return new(AccountPasskeyStatus.Rejected);
        if (proof.EmailConfirmedAt is null) return new(AccountPasskeyStatus.EmailUnconfirmed); // メールのリンクの確認がまだ。証明は残し、確認後にやり直せる

        PasskeyReauthenticationResult verified;
        try { verified = await reauthentication.VerifyAsync(credential); }
        catch (Exception e) when (e is InvalidOperationException or JsonException or FormatException or ArgumentException)
        {
            await BurnProofAsync(proofId, ct);
            return new(AccountPasskeyStatus.Rejected);
        }
        if (!verified.Succeeded || !verified.UserVerified || verified.UserId != s.UserId)
        {
            await BurnProofAsync(proofId, ct); // 失敗した試行は再使用させない
            return new(AccountPasskeyStatus.Rejected);
        }

        Owner? owner = null;
        var status = await WriteAsync(async () =>
        {
            var current = Now;
            owner = await LoadOwnerAsync(s, ct);
            if (owner is null) return (AccountPasskeyStatus.Rejected, false);
            // ① 証明の一回限り消費（challengeも同時に消す）
            var consumed = await db.PasskeyDeletionProofs.Where(p => p.Id == proofId && p.UserId == s.UserId && p.SessionHash == s.SessionHash && p.ConsumedAt == null &&
                    p.EmailConfirmedAt != null && p.ExpiresAt > current && p.ChallengeHash == challengeHash && p.SecurityStamp == s.Stamp)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.ChallengeHash, (string?)null).SetProperty(p => p.VerifiedAt, (long?)current).SetProperty(p => p.ConsumedAt, (long?)current), ct);
            if (consumed != 1) return (AccountPasskeyStatus.Rejected, false);
            // ② 対象の鍵（証明のCredentialHashと一致するもの）。すでに無ければ競合。
            var target = (await KeysAsync(s.UserId, ct)).FirstOrDefault(k => DeleteHash(s.UserId, k.CredentialId) == proof.CredentialHash);
            if (target is null) return (AccountPasskeyStatus.Conflict, true); // 消費だけ確定する
            var userId = s.UserId; var credentialId = target.CredentialId;
            // ③ 件数確認と削除を1文で。0行＝最後の鍵（または同時削除に負けた）。
            var deleted = await db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM \"AspNetUserPasskeys\" WHERE \"UserId\" = {userId} AND \"CredentialId\" = {credentialId} AND (SELECT COUNT(*) FROM \"AspNetUserPasskeys\" WHERE \"UserId\" = {userId}) > 1", ct);
            return deleted == 1 ? (AccountPasskeyStatus.Ok, true) : (AccountPasskeyStatus.Conflict, true);
        }, ct);
        if (status == AccountPasskeyStatus.Conflict) return new(AccountPasskeyStatus.Conflict);
        if (status != AccountPasskeyStatus.Ok || owner is null) return new(AccountPasskeyStatus.Rejected);
        await SendNoticeAsync(owner.Email!, SemMessageId.For("passkey-deleted", proofId), AuthMailKinds.PasskeyDeleted, "SEM パスキーが削除されました", DeletedBody(), ct);
        await NotifyInboxAsync(owner.Id, AccountSecurityNoticeKinds.PasskeyDeleted, proofId, ct);
        return new(AccountPasskeyStatus.Ok, true);
    }

    Task BurnProofAsync(string proofId, CancellationToken ct) =>
        db.PasskeyDeletionProofs.Where(p => p.Id == proofId && p.ConsumedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.ConsumedAt, (long?)Now).SetProperty(p => p.ChallengeHash, (string?)null), ct);

    // ---- メール ----------------------------------------------------------------------------

    string VerifyBody(string link) =>
        "SEM のアカウントへパスキーを追加する操作を受け付けました。\n\n次のリンクを開き、画面の案内に従ってメールアドレスの確認を完了してください。\n" +
        link + "\n\nこのリンクは追加の操作を始めてから15分以内に限り有効です。心当たりがない場合は、このメールを破棄してください。\n";

    string DeleteVerifyBody(string link) =>
        "SEM のアカウントからパスキーを削除する操作を受け付けました。\n\n次のリンクを開き、メールアドレスの確認を完了してください。その後、元の画面へ戻ってパスキーでの本人確認に進みます。\n" +
        link + "\n\nこのリンクは削除の操作を始めてから15分以内に限り有効です。心当たりがない場合は、このメールを破棄してください（パスキーは削除されません）。\n";

    string AddedBody() =>
        "SEM のアカウントにパスキーが追加されました。\n\n心当たりがない場合は、ログイン後にアカウントのパスキー一覧を確認し、管理者へ連絡してください。\n";

    string DeletedBody() =>
        "SEM のアカウントからパスキーが削除されました。\n\n心当たりがない場合は、ログイン後にアカウントのパスキー一覧を確認し、管理者へ連絡してください。\n";

    /// <summary>完了の通知を受信箱・Pushへも出す（コミット後。失敗しても確定は取り消さず、種別だけを記録する）。</summary>
    async Task NotifyInboxAsync(string userId, string kind, string operationId, CancellationToken ct)
    {
        if (securityNotice is null) return;
        try { await securityNotice.NotifyAsync(userId, kind, operationId, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning("SEM_ACCOUNT_NOTICE outcome=Exception type={Type}", e.GetType().Name); }
    }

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
            if (outcome != EmailSendOutcome.Accepted) logger.LogInformation("SEM_PASSKEY_MAIL outcome={Outcome}", outcome);
            return outcome == EmailSendOutcome.Accepted;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("SEM_PASSKEY_MAIL outcome=Exception type={Type}", e.GetType().Name);
            return false;
        }
    }

    // ---- IMMEDIATE トランザクション ------------------------------------------------------------

    async Task<T> WriteAsync<T>(Func<Task<(T Result, bool Commit)>> body, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、読んだ状態と更新の間に他の操作が割り込まない。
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
