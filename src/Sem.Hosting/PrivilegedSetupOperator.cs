using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Core;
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

/// <summary>初回設定の③で受信を確認したメール設定（FIRST-SETUP-MAIL-FIRST-DESIGN 4.3）。パスワードは製品の鍵で保護した値だけ。</summary>
public sealed record SetupMailActivation(string Host, int Port, MailSecurity Security, string? Username, byte[]? ProtectedPassword, string FromAddress, string FromDisplayName)
{
    public override string ToString() => "SetupMailActivation(redacted)";
}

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
    /// 初期化待ちホスト（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.4・5章）からの発行（メールのリンク）。<paramref name="terminal"/> とは併用できない（<see cref="ArgumentException"/>）。
    /// 再発行は、旧版の Web 発行（<see cref="PrivilegedSetupService.WebTicketPrefix"/>）以外の有効な確認トークン・限定セッション
    /// （CLI・メールのリンク、確認後のグラント）が残っていれば <see cref="PrivilegedSetupIssueResult.PendingExists"/> で拒否する（それらを Web から無効にしない。起動判定の再開規則と同じ条件）。
    /// </param>
    /// <param name="mail">
    /// 受信を確認済みのメール設定。あれば、発行と<b>同じトランザクション</b>で作成する利用者を作成者・検証者にして有効化する（どれか1つでも失敗すれば全部巻き戻す）。
    /// </param>
    /// <param name="serviceName">初回設定で決めたサービス名（<see cref="ServiceNameRules"/> を通した値）。あれば同じトランザクションで <c>ServiceSettings</c> へ保存する。null（CLI）は何もしない。</param>
    public async Task<PrivilegedSetupIssue> IssueAsync(string email, string displayName, bool reissue, CancellationToken ct, bool terminal = false, bool web = false, SetupMailActivation? mail = null, string? serviceName = null)
    {
        if (terminal && web) throw new ArgumentException("Web からの端末表示の発行はできません。", nameof(terminal));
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
                    if (terminal && await db.EmailTickets.AnyAsync(t => t.UserId == user.Id && t.Expires > now &&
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
                    Id = terminal ? PrivilegedSetupService.TerminalTicketPrefix + Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString(),
                    UserId = user.Id, Hash = PrivilegedSetupService.TokenHash(token), Expires = expires
                };
                db.EmailTickets.Add(ticket);
                await db.SaveChangesAsync(ct);
                if (mail is not null)
                {
                    await ActivateMailAsync(mail, user.Id, now, ct);
                    await db.SaveChangesAsync(ct);
                }
                if (serviceName is not null) await SaveServiceNameAsync(serviceName, user.Id, now, ct);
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

    // 呼び出し側のトランザクション内。共通設定（サイトの設定）の「サービス名」と同じ行。監査は操作の事実だけ（名前は書かない）。
    async Task SaveServiceNameAsync(string name, string userId, long now, CancellationToken ct)
    {
        var row = await db.ServiceSettings.SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (row?.Name == name) return;
        if (row is null) db.ServiceSettings.Add(new ServiceSettings { Id = 1, Name = name, RowVersion = 1 });
        else { row.Name = name; row.RowVersion++; }
        db.Audits.Add(new Audit { ActorId = userId, Action = "SiteSettingsUpdated", EntityId = "site", At = now, Detail = "初回設定：サービス名を決めた" });
        await db.SaveChangesAsync(ct);
    }

    // 呼び出し側のトランザクション内。以前の改訂（有効・直前・候補）は全て Superseded にし、直前を空にする
    // （確認し直す前の設定へ「直前へ戻す」で戻れないようにする）。監査は固定語と変更項目名だけ。
    async Task ActivateMailAsync(SetupMailActivation mail, string userId, long now, CancellationToken ct)
    {
        var state = await db.MailSettingsStates.SingleOrDefaultAsync(s => s.Id == 1, ct);
        var activeId = state?.ActiveRevisionId;
        var old = activeId is null ? null : await db.MailSettingsRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.Id == activeId, ct);
        await db.MailSettingsRevisions.Where(r => r.State != "Superseded")
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, "Superseded").SetProperty(r => r.RowVersion, r => r.RowVersion + 1), ct);
        var security = mail.Security == MailSecurity.SslOnConnect ? 1 : 0;
        var revision = new MailSettingsRevision
        {
            Host = mail.Host, Port = mail.Port, Security = security, Username = mail.Username, ProtectedPassword = mail.ProtectedPassword,
            FromAddress = mail.FromAddress, FromDisplayName = mail.FromDisplayName,
            CreatedAt = now, CreatedBy = userId, VerifiedAt = now, VerifiedBy = userId, State = "Verified", RowVersion = 1
        };
        db.MailSettingsRevisions.Add(revision);
        if (state is null) db.MailSettingsStates.Add(state = new MailSettingsState { Id = 1, Epoch = 1 });
        else state.Epoch++;
        state.ActiveRevisionId = revision.Id; state.PreviousRevisionId = null; state.ChangedAt = now; state.ChangedBy = userId;
        var changed = new (string Name, bool Changed)[]
        {
            ("host", old?.Host != mail.Host), ("port", old?.Port != mail.Port), ("security", old?.Security != security), ("username", old is null || old.Username != mail.Username),
            ("password", mail.ProtectedPassword is not null), ("fromAddress", old?.FromAddress != mail.FromAddress), ("fromDisplayName", old?.FromDisplayName != mail.FromDisplayName),
        }.Where(f => f.Changed).Select(f => f.Name).ToArray();
        db.Audits.Add(new Audit
        {
            ActorId = userId, Action = MailSettingsService.ActivatedAction, EntityId = revision.Id, At = now,
            Detail = "初回設定の切替：変更項目=" + (changed.Length == 0 ? "なし" : string.Join(",", changed))
        });
    }
}
