using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sem.Web.Data;
using Sem.Web.Runtime;
namespace Sem.Authentication;

/// <summary>特権初期設定の限定Cookieのclaim。stampは未有効の特権アカウントのSecurityStamp（運用者の再発行・有効化で変わり、古いCookieを無効にする）。</summary>
public sealed record PrivilegedSetupClaims(string UserId, string Nonce, string Stamp);
/// <summary>
/// 限定セッションの表示。<paramref name="Terminal"/>＝運用者の端末へ表示したリンク（メール未設定のときだけの例外。QMAIL1）から始めた初期設定。
/// <paramref name="Stage"/>：<c>mail-pending</c>（端末表示の初期設定で、まだ本人が到達を確認したメール送信設定が有効になっていない）／<c>passkey-pending</c>。
/// </summary>
public sealed record PrivilegedSetupView(string UserId, string UserName, string DisplayName, DateTimeOffset ExpiresAt, bool Terminal = false, string Stage = PrivilegedSetupService.PasskeyStage);
public sealed record PrivilegedSetupConfirmation(PrivilegedSetupClaims Claims, DateTimeOffset ExpiresAt);

/// <summary>
/// ホスト運用者が発行した確認トークンを<b>消費するだけ</b>の公開API側のドメイン処理（WP05 PR③a）。
/// 特権アカウントの作成・確認トークンの発行は、この型にもHTTPにも無い（運用者コマンド＝<c>Sem.Hosting</c>だけ。HTTPのコードは<c>Sem.Hosting</c>を参照できない）。
/// 暗号検証（WebAuthnの署名・challenge・Origin・RP）は<see cref="IPasskeyEnrollment"/>（既定は標準Identity）に委ね、独自実装を持たない。
/// 確認は<b>1つのIMMEDIATEトランザクション</b>、完了も<b>1つのIMMEDIATEトランザクション</b>で、どれか1つでも条件（行数）に合わなければ全体を巻き戻す。
/// 確認トークンは<c>EmailTickets</c>（用途接頭辞付きSHA-256大文字16進のハッシュだけを保存）。
/// </summary>
public sealed class PrivilegedSetupService(
    ApplicationDbContext db,
    IUserStore<ApplicationUser> userStore,
    TimeProvider clock,
    IOptions<PrivilegedSetupOptions> options)
{
    /// <summary>運用者が発行する確認トークンの用途接頭辞（他フローのトークンと取り違えない）。</summary>
    public const string TokenPurpose = "privileged-setup-email:";
    /// <summary>確認後の限定セッション（グラント）の用途接頭辞。</summary>
    public const string GrantPurpose = "privileged-setup-grant:";
    public const string DefaultKeyName = "最初のパスキー";
    /// <summary>
    /// 運用者の端末へ表示したリンク（<c>setup-privileged --link-to-terminal</c>）の確認トークンの行ID接頭辞。トークン自体は同じ用途接頭辞のハッシュだけを保存する。
    /// 確認後のグラントは <see cref="TerminalGrantPrefix"/> の行になり、この限定セッションだけが「メール未設定の間の初回のメール送信設定」を許される（MAIL-SETTINGS-WEB-DESIGN 4.1 案A・4.2）。
    /// </summary>
    public const string TerminalTicketPrefix = "pst:", TerminalGrantPrefix = "pstg:";
    /// <summary>
    /// 初期化待ちホスト（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.4・5章。メール未設定の配置）が検証済み限定セッションのブラウザーへ1回だけ渡した確認トークンの行ID接頭辞。
    /// 起動ログの一回限りのコードの検証が「端末表示を見た」ことの代わりになるので、確認後は端末表示と同じく <see cref="TerminalGrantPrefix"/> のグラント（メール送信設定の初回設定を許す）になる。
    /// この接頭辞だけが残る待機中は、次の起動で「再開待ち」（段階B）と判定される（ブラウザーのメモリだけにあったトークンは失われ得るため）。
    /// </summary>
    public const string WebTicketPrefix = "psw:";
    public const string MailStage = "mail-pending", PasskeyStage = "passkey-pending";

    long Now => clock.GetUtcNow().ToUnixTimeSeconds();
    static string Hash(string purpose, string value) => AuthenticationSession.Hash(purpose + value);
    static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    static DateTimeOffset At(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix);
    public static string TokenHash(string token) => Hash(TokenPurpose, token);

    sealed record Pending(string UserName, string DisplayName, string Stamp);

    /// <summary>
    /// 初期設定が進行中で、特権アカウントが「未有効・未確認・鍵なし」のままで、他に管理者・特権アカウントがいないこと。
    /// 外れたらnull（理由は区別しない）。confirm・status・options・completeで共通。
    /// </summary>
    async Task<Pending?> LoadAsync(string userId, long now, CancellationToken ct)
    {
        var site = await db.SiteStates.AsNoTracking().Where(s => s.Id == 1).Select(s => new { s.Initialized, s.PendingAdminId, s.PendingUntil }).SingleOrDefaultAsync(ct);
        if (site is null || site.Initialized || site.PendingAdminId != userId || site.PendingUntil <= now) return null;
        var u = await db.Users.AsNoTracking().Where(x => x.Id == userId)
            .Select(x => new { x.UserName, x.DisplayName, x.Enabled, x.EmailConfirmed, x.IsAdmin, x.Bootstrap, x.SecurityStamp }).SingleOrDefaultAsync(ct);
        if (u is null || !u.Bootstrap || u.IsAdmin || u.Enabled || u.EmailConfirmed || string.IsNullOrEmpty(u.SecurityStamp) || u.UserName is null) return null;
        if (await db.UserPasskeys.AnyAsync(p => p.UserId == userId, ct)) return null;
        if (await db.Users.AnyAsync(x => x.Id != userId && (x.IsAdmin || x.Bootstrap), ct)) return null; // 同時に2つの特権アカウントを作れない
        return new Pending(u.UserName, u.DisplayName, u.SecurityStamp);
    }

    // ---- 1. confirm ------------------------------------------------------------------------

    /// <summary>
    /// 運用者が発行した確認トークンを<b>一回限り</b>で消費し、短期のグラント（限定セッション用の行）を作る。利用者のボタン操作でだけ呼ぶこと
    /// （リンクを開いただけ・statusでは消費しない）。誤り・期限切れ・使用済み・他用途のトークン・状態不一致を区別せず、いずれもnull。
    /// </summary>
    public Task<PrivilegedSetupConfirmation?> ConfirmAsync(string token, CancellationToken ct)
    {
        token = token.Trim();
        if (token.Length is < 1 or > 128 || token.Any(char.IsControl)) return Task.FromResult<PrivilegedSetupConfirmation?>(null);
        return WriteAsync<PrivilegedSetupConfirmation?>(async () =>
        {
            try
            {
                var now = Now; var hash = Hash(TokenPurpose, token);
                // ① 条件付きUPDATEで一回限りの消費。
                if (await db.EmailTickets.Where(t => t.Hash == hash && !t.Used && t.Expires > now)
                        .ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true), ct) != 1) return (null, false);
                var ticket = await db.EmailTickets.AsNoTracking().Where(t => t.Hash == hash).Select(t => new { t.UserId, t.Id }).SingleAsync(ct);
                var userId = ticket.UserId;
                var pending = await LoadAsync(userId, now, ct);
                if (pending is null) return (null, false); // 状態が合わなければ消費も取り消す（巻き戻し）
                var site = await db.SiteStates.AsNoTracking().Where(s => s.Id == 1).Select(s => s.PendingUntil).SingleAsync(ct);
                var nonce = NewToken();
                // 端末表示のリンク（またはWeb初期設定でブラウザーへ渡したトークン）から確認した場合だけ、グラントを端末表示の行（メール送信設定の初回設定を許す）にする。どちらかはDBの行IDだけで決め、要求の入力では決めない。
                var terminal = ticket.Id.StartsWith(TerminalTicketPrefix, StringComparison.Ordinal) || ticket.Id.StartsWith(WebTicketPrefix, StringComparison.Ordinal);
                var lifetime = terminal ? options.Value.TerminalGrantLifetime : options.Value.GrantLifetime;
                var expires = Math.Min(site, now + (long)lifetime.TotalSeconds);
                db.EmailTickets.Add(new EmailTicket { Id = terminal ? TerminalGrantPrefix + Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString(), UserId = userId, Hash = Hash(GrantPurpose, nonce), Expires = expires });
                await db.SaveChangesAsync(ct);
                return (new PrivilegedSetupConfirmation(new PrivilegedSetupClaims(userId, nonce, pending.Stamp), At(expires)), true);
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException) { return (null, false); }
        }, ct);
    }

    // ---- 2. 限定セッションの検証（status・options・complete 共通）-----------------------------------

    public async Task<PrivilegedSetupView?> ValidateAsync(PrivilegedSetupClaims c, CancellationToken ct)
    {
        var now = Now; var hash = Hash(GrantPurpose, c.Nonce);
        var grant = await db.EmailTickets.AsNoTracking().Where(t => t.Hash == hash && t.UserId == c.UserId && !t.Used && t.Expires > now)
            .Select(t => new { t.Id, t.Expires }).SingleOrDefaultAsync(ct);
        if (grant is null) return null;
        var pending = await LoadAsync(c.UserId, now, ct);
        if (pending is null || pending.Stamp != c.Stamp) return null;
        // 端末表示から始めた初期設定は、本人（この特権アカウント）が到達を確認したメール送信設定が有効になるまで、最初のキー登録へ進めない（設計4.1：メール検証が完了するまで有効化しない）。
        var terminal = grant.Id.StartsWith(TerminalGrantPrefix, StringComparison.Ordinal);
        var stage = terminal && !await MailSettingsService.VerifiedBySetupUserAsync(db, c.UserId, ct) ? MailStage : PasskeyStage;
        return new PrivilegedSetupView(c.UserId, pending.UserName, pending.DisplayName, At(grant.Expires), terminal, stage);
    }

    // ---- 3. complete -----------------------------------------------------------------------

    /// <summary>
    /// グラントの一回限りの消費／キー保存／<c>SiteStates</c>の初期化完了／特権アカウントの有効化（<c>IsAdmin=1</c>・<c>Enabled=1</c>・<c>EmailConfirmed=1</c>。<c>Bootstrap</c>は1のまま）を
    /// 1つのIMMEDIATEトランザクションで行う。どれか1つでも0行・衝突なら全体を巻き戻す（<c>Initialized</c>も元に戻る）。同時に完了しても成功は1件だけ。
    /// ログインCookieは発行しない（本人は新しいキーで通常どおりログインする）。
    /// </summary>
    /// <summary>監査の操作名・対象・変更内容（固定文）。</summary>
    public const string CompletedAction = "PrivilegedSetupCompleted", CompletedEntity = "setup:privileged",
        CompletedDetail = "特権アカウントの初期設定を完了（メール確認・最初のパスキー登録・有効化・初期化の完了）";

    public Task<bool> CompleteAsync(PrivilegedSetupClaims c, UserPasskeyInfo passkey, CancellationToken ct) =>
        WriteAsync(async () =>
        {
            try
            {
                // 端末表示から始めた初期設定は、本人が到達を確認したメール送信設定が有効になっていなければ完了しない（同じトランザクション内で確認）。
                if (await ValidateAsync(c, ct) is not { Stage: PasskeyStage }) return (false, false);
                var now = Now; var hash = Hash(GrantPurpose, c.Nonce);
                // ① グラントの一回限りの消費。
                if (await db.EmailTickets.Where(t => t.Hash == hash && t.UserId == c.UserId && !t.Used && t.Expires > now)
                        .ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true), ct) != 1) return (false, false);
                // ② 既存のCredential IDを上書きしない（標準ストアのAddOrUpdateは同IDを別ユーザーへ付け替え得るため）。鍵が既にあれば拒否。
                var credentialId = passkey.CredentialId;
                if (await db.UserPasskeys.AnyAsync(p => p.CredentialId == credentialId || p.UserId == c.UserId, ct)) return (false, false);
                if (userStore is not IUserPasskeyStore<ApplicationUser> passkeys) return (false, false);
                // ③ 初期化の完了（一回限りの原子的保証）。同時に待機状態をクリアする。1行でなければ全体を巻き戻す。
                if (await db.SiteStates.Where(s => s.Id == 1 && !s.Initialized && s.PendingAdminId == c.UserId && s.PendingUntil > now)
                        .ExecuteUpdateAsync(u => u.SetProperty(s => s.Initialized, true).SetProperty(s => s.PendingAdminId, (string?)null)
                            .SetProperty(s => s.PendingUntil, 0L), ct) != 1) return (false, false);
                // ④ 特権アカウントの有効化。新しいstampで残る限定Cookieを無効にする。他に管理者・特権アカウントがいれば拒否。
                if (await db.Users.AnyAsync(x => x.Id != c.UserId && (x.IsAdmin || x.Bootstrap), ct)) return (false, false);
                var newStamp = Guid.NewGuid().ToString("N");
                if (await db.Users.Where(u => u.Id == c.UserId && u.Bootstrap && !u.IsAdmin && !u.Enabled && !u.EmailConfirmed && u.SecurityStamp == c.Stamp)
                        .ExecuteUpdateAsync(u => u.SetProperty(x => x.IsAdmin, true).SetProperty(x => x.Enabled, true).SetProperty(x => x.EmailConfirmed, true)
                            .SetProperty(x => x.SecurityStamp, newStamp).SetProperty(x => x.ConcurrencyStamp, Guid.NewGuid().ToString("N")), ct) != 1) return (false, false);
                // ⑤ 最初のキーを標準ストア経由で保存。
                passkey.Name = DefaultKeyName;
                await passkeys.AddOrUpdatePasskeyAsync(new ApplicationUser { Id = c.UserId }, passkey, ct);
                // ⑥ 監査（QN04＝A。同じトランザクション。操作者は特権アカウント本人。メール・表示名・グラント・資格情報は書かない）
                db.Audits.Add(new Audit { ActorId = c.UserId, Action = CompletedAction, EntityId = CompletedEntity, At = now, Detail = CompletedDetail });
                await db.SaveChangesAsync(ct);
                return (true, true);
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException) { return (false, false); } // 例外本文（Credential ID等）は記録しない。全体を巻き戻す。
        }, ct);

    // ---- IMMEDIATE トランザクション ------------------------------------------------------------
    // JoinService・PasskeyRecoveryCompletionServiceと同じ流儀（BEGIN IMMEDIATEで書込みを直列化）。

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
