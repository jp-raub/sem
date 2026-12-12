using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Data;
using Sem.Web.Runtime;
namespace Sem.Hosting;

public enum PrivilegedSetupIssueResult
{
    /// <summary>特権アカウントと確認トークンを新しく作った。</summary>
    Created,
    /// <summary>進行中の初期設定へ、確認トークンを再発行した（旧トークンは無効）。</summary>
    Reissued,
    AlreadyInitialized, AdminExists, PendingExists, NoPending, EmailInUse, Inconsistent, Failed,
    /// <summary>端末表示のリンク（またはその確認後の限定セッション）がまだ有効な間の、端末表示での再発行（2回目の表示）。何も変えない。</summary>
    TerminalLinkActive
}

public sealed record PrivilegedSetupIssue(PrivilegedSetupIssueResult Result, string? UserId = null, string? TicketId = null, string? Token = null);

/// <summary>
/// 特権アカウント（<c>Bootstrap=1</c>）の作成と、確認トークンの発行（WP05 PR③a）。<b>ホスト運用者のコマンド（<see cref="HostOperator"/>）と、
/// 初期化待ちホストの検証済み限定セッション（<see cref="FirstSetupStartup.CreateAdminAsync"/>。初回設定のWeb化 PR④）だけが呼ぶ。</b>
/// 通常ホストのHTTPの経路ではない：<c>Sem.Authentication</c>（HTTPの境界を持つ）はこのアセンブリを参照できず、公開APIは発行済みのトークンを消費することしかできない。
/// すべて<b>1つのBEGIN IMMEDIATEトランザクション</b>で、利用者・<c>SiteStates</c>の待機状態・確認トークン（<c>EmailTickets</c>にハッシュだけ）を確定する。1つでも失敗すれば全体を巻き戻す。
/// </summary>
public sealed class PrivilegedSetupOperator(ApplicationDbContext db, TimeProvider clock, PrivilegedSetupOptions options)
{
    /// <summary>新規インストールで<c>SiteStates</c>に行が無いときに作る行の名前。読み取り側の既定表示（SESSION ROOM）を変えないための値。</summary>
    public const string DefaultSiteName = "SESSION ROOM";

    /// <param name="terminal">
    /// 確認リンクを運用者の端末へ表示する発行（<c>--link-to-terminal</c>。メール未設定のときだけの例外。設定の有無・TTYの確認は呼び出し側＝<see cref="HostOperator"/>）。
    /// トークンは同じくハッシュだけを保存し、行IDに <see cref="PrivilegedSetupService.TerminalTicketPrefix"/> を付け、期限を短くする（<see cref="PrivilegedSetupOptions.TerminalTokenLifetime"/>）。
    /// 端末表示のリンクまたはその限定セッションが有効な間は、端末表示での再発行（2回目の表示）を拒否する。
    /// </param>
    /// <param name="web">
    /// 初期化待ちホスト（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.4・5章）からの発行。<paramref name="terminal"/> と併せると、トークンを検証済み限定セッションのブラウザーへ渡す経路
    /// （行ID接頭辞 <see cref="PrivilegedSetupService.WebTicketPrefix"/>。期限は端末表示と同じ）。再発行は、Web 発行（<c>psw:</c>）以外の有効な確認トークン・限定セッション
    /// （CLI・メールのリンク、確認後のグラント）が残っていれば <see cref="PrivilegedSetupIssueResult.PendingExists"/> で拒否する（それらを Web から無効にしない。起動判定の再開規則と同じ条件）。
    /// </param>
    public async Task<PrivilegedSetupIssue> IssueAsync(string email, string displayName, bool reissue, CancellationToken ct, bool terminal = false, bool web = false)
    {
        var normalized = new UpperInvariantLookupNormalizer().NormalizeEmail(email)!;
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            await using var transaction = connection.BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var now = clock.GetUtcNow().ToUnixTimeSeconds();
                var site = await db.SiteStates.SingleOrDefaultAsync(s => s.Id == 1, ct);
                if (site is { Initialized: true }) return await Reject(PrivilegedSetupIssueResult.AlreadyInitialized);
                var specials = await db.Users.AsNoTracking().Where(u => u.IsAdmin || u.Bootstrap).Select(u => new { u.Id, u.IsAdmin, u.Bootstrap }).ToListAsync(ct);
                if (specials.Any(u => u.IsAdmin)) return await Reject(PrivilegedSetupIssueResult.AdminExists);
                var bootstrap = specials.Where(u => u.Bootstrap).ToList();
                ApplicationUser user;
                if (site?.PendingAdminId is not null || bootstrap.Count > 0)
                {
                    // 進行中。再発行を明示したときだけ、同じ特権アカウントを使い回す（置き換えではなく同じ行の更新。旧トークンは無効）。
                    if (!reissue) return await Reject(PrivilegedSetupIssueResult.PendingExists);
                    if (site?.PendingAdminId is null || bootstrap.Count != 1 || bootstrap[0].Id != site.PendingAdminId) return await Reject(PrivilegedSetupIssueResult.Inconsistent);
                    user = await db.Users.SingleAsync(u => u.Id == site.PendingAdminId, ct);
                    if (user.Enabled || user.EmailConfirmed || user.IsAdmin || await db.UserPasskeys.AnyAsync(p => p.UserId == user.Id, ct))
                        return await Reject(PrivilegedSetupIssueResult.Inconsistent);
                    if (await db.Users.AnyAsync(u => u.Id != user.Id && (u.NormalizedEmail == normalized || u.NormalizedUserName == normalized), ct))
                        return await Reject(PrivilegedSetupIssueResult.EmailInUse);
                    // 端末表示は1回限り：表示済みのリンク（使用済みでも）・確認後の限定セッションが期限内なら、もう一度は表示しない。
                    // Web からの再発行（再開）：Web 発行以外の有効なリンク・グラントがあれば、そのリンク・セッションで続けられるので触れない。
                    if (web && await db.EmailTickets.AnyAsync(t => t.UserId == user.Id && !t.Used && t.Expires > now && !t.Id.StartsWith(PrivilegedSetupService.WebTicketPrefix), ct))
                        return await Reject(PrivilegedSetupIssueResult.PendingExists);
                    if (terminal && !web && await db.EmailTickets.AnyAsync(t => t.UserId == user.Id && t.Expires > now &&
                            (t.Id.StartsWith(PrivilegedSetupService.TerminalTicketPrefix) || t.Id.StartsWith(PrivilegedSetupService.TerminalGrantPrefix)), ct))
                        return await Reject(PrivilegedSetupIssueResult.TerminalLinkActive);
                    await db.EmailTickets.Where(t => t.UserId == user.Id && !t.Used).ExecuteUpdateAsync(u => u.SetProperty(t => t.Used, true), ct);
                    user.UserName = email; user.NormalizedUserName = normalized; user.Email = email; user.NormalizedEmail = normalized; user.DisplayName = displayName;
                    user.SecurityStamp = Guid.NewGuid().ToString("N"); user.ConcurrencyStamp = Guid.NewGuid().ToString("N"); // 残る限定Cookieを無効にする
                }
                else
                {
                    if (reissue) return await Reject(PrivilegedSetupIssueResult.NoPending);
                    if (await db.Users.AnyAsync(u => u.NormalizedEmail == normalized || u.NormalizedUserName == normalized, ct))
                        return await Reject(PrivilegedSetupIssueResult.EmailInUse); // 既存の利用者を特権アカウントへ乗っ取らない
                    user = new ApplicationUser
                    {
                        UserName = email, NormalizedUserName = normalized, Email = email, NormalizedEmail = normalized,
                        EmailConfirmed = false, Enabled = false, IsAdmin = false, Bootstrap = true, DisplayName = displayName,
                        SecurityStamp = Guid.NewGuid().ToString("N"), ConcurrencyStamp = Guid.NewGuid().ToString("N")
                    };
                    db.Users.Add(user);
                }
                if (site is null) { site = new SiteState { Id = 1, Name = DefaultSiteName, Initialized = false }; db.SiteStates.Add(site); }
                // 端末表示：リンクは短寿命（15分）。待機の期限はリンク＋確認後の猶予（メール送信設定とキー登録の分）。
                var expires = now + (long)(terminal ? options.TerminalTokenLifetime : options.TokenLifetime).TotalSeconds;
                site.PendingAdminId = user.Id; site.PendingUntil = terminal ? expires + (long)options.TerminalGrantLifetime.TotalSeconds : expires;
                var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
                var ticket = new EmailTicket
                {
                    Id = terminal ? (web ? PrivilegedSetupService.WebTicketPrefix : PrivilegedSetupService.TerminalTicketPrefix) + Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString(),
                    UserId = user.Id, Hash = PrivilegedSetupService.TokenHash(token), Expires = expires
                };
                db.EmailTickets.Add(ticket);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new PrivilegedSetupIssue(reissue ? PrivilegedSetupIssueResult.Reissued : PrivilegedSetupIssueResult.Created, user.Id, ticket.Id, token);
            }
            catch (Exception e) when (e is DbUpdateException or SqliteException)
            {
                // 途中失敗は全体を巻き戻す（コミット前にトランザクションが破棄される）。例外本文（メール等）は出さない。
                return new PrivilegedSetupIssue(PrivilegedSetupIssueResult.Failed);
            }
            async Task<PrivilegedSetupIssue> Reject(PrivilegedSetupIssueResult reason)
            {
                await transaction.RollbackAsync(ct);
                return new PrivilegedSetupIssue(reason);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.Database.CloseConnectionAsync();
        }
    }
}
