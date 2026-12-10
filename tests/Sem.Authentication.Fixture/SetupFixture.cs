using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Hosting;
using Sem.Web.Data;
using Sem.Web.Runtime;

// 特権初期設定の確認リンクを開く画面（WP05 PR④c）のブラウザー検査用。この型は検査専用projectにだけ置き、製品assemblyへは含めない。
// 初期状態は「まだ初期設定されていない環境」：利用者は0人（管理者・特権アカウント・通常ログインできる利用者なし）、SiteStatesの行なし（Initialized=0相当。運用者の発行で Id=1・Initialized=0 が作られる）。
// 特権アカウントの作成・確認トークンの発行は、運用者コマンド（Sem.Hosting.HostOperator）が内部で呼ぶ PrivilegedSetupOperator.IssueAsync を直接呼ぶ（Issue）。
// 実際の運用者コマンドはアプリ停止・StorageLease・保全スナップショット・SMTPが要るため、ブラウザー検査からは呼べない。公開API（/api/setup/*）には作成・発行の経路が無いことも検査で確認する。
public static class SetupFixture
{
    public static string EmailOf(string key) => $"sx-{key}@example.invalid";

    // 運用者の発行（setup-privileged）。コマンド本体（保全スナップショット・StorageLease・SMTP）は使わず、メールは記録用送信器へ送る。
    public static async Task<object> Issue(ApplicationDbContext db, ISemEmailSender mail, string publicOrigin, string email, string displayName, bool reissue, CancellationToken ct)
    {
        var issued = await new PrivilegedSetupOperator(db, TimeProvider.System, new PrivilegedSetupOptions()).IssueAsync(email, displayName, reissue, ct);
        var sent = false;
        if (issued.Token is not null && issued.TicketId is not null)
        {
            var link = publicOrigin + "/#/account/setup?token=" + issued.Token;
            sent = await mail.SendAsync(new OutgoingEmail(SemMessageId.For("privileged-setup", issued.TicketId), email,
                "SEM 初期設定の確認について（合成）", "サーバーの運用者が初期設定を始めました（検査用の合成メール）。\n" + link + "\n"), ct) == EmailSendOutcome.Accepted;
        }
        return new { result = issued.Result.ToString(), mailAccepted = sent, userId = issued.UserId };
    }

    // 端末表示の発行（setup-privileged --link-to-terminal の模擬）。メールは送らず、端末に表示されるリンクを返す。
    public static async Task<object> IssueTerminal(ApplicationDbContext db, string publicOrigin, string email, string displayName, bool reissue, CancellationToken ct)
    {
        var issued = await new PrivilegedSetupOperator(db, TimeProvider.System, new PrivilegedSetupOptions()).IssueAsync(email, displayName, reissue, ct, terminal: true);
        return new { result = issued.Result.ToString(), link = issued.Token is null ? null : publicOrigin + "/#/account/setup?mode=terminal&token=" + issued.Token, userId = issued.UserId };
    }

    // 時間を、時計を進めずに過ぎたことにする。link＝未使用の確認トークン、grant＝確認後の未使用グラント（どちらも未使用の行を対象にする）。
    public static async Task Expire(ApplicationDbContext db) =>
        await db.EmailTickets.Where(t => !t.Used).ExecuteUpdateAsync(s => s.SetProperty(t => t.Expires, 1L));

    // 他用途のトークン（招待登録・復旧・パスキー追加・メール変更・自分自身のグラント）を、待機中の特権アカウント宛に作る。生のトークンを返す（検査が確認画面へ流用する）。
    public static async Task<string?> ForeignToken(ApplicationDbContext db, string purpose)
    {
        var prefix = purpose switch
        {
            "join-email" => JoinService.EmailPurpose,
            "enrollment" => JoinService.EnrollmentPurpose,
            "recovery" => PasskeyRecoveryService.TokenPurpose,
            "passkey-add" => AccountPasskeyService.EmailTokenPurpose,
            "email-change" => EmailChangeService.TokenPurpose,
            "grant" => PrivilegedSetupService.GrantPurpose,
            _ => null
        };
        var user = await db.Users.AsNoTracking().Where(u => u.Bootstrap).Select(u => u.Id).FirstOrDefaultAsync();
        if (prefix is null || user is null) return null;
        var raw = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        db.EmailTickets.Add(new EmailTicket { UserId = user, Hash = AuthenticationSession.Hash(prefix + raw), Expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600 });
        await db.SaveChangesAsync();
        return raw;
    }

    // 既存の通常利用者（有効・メール確認済み・鍵なし）。同じメールで特権アカウントを作れない（昇格しない）ことの検査用。
    public static async Task SeedUser(UserManager<ApplicationUser> users, string key)
    {
        var created = await users.CreateAsync(new ApplicationUser { Id = "sx-" + key, UserName = EmailOf(key), Email = EmailOf(key), EmailConfirmed = true, Enabled = true, DisplayName = "合成 既存利用者" });
        if (!created.Succeeded) throw new InvalidOperationException("合成ユーザー作成失敗");
    }

    // 全体の状態（トークン・ハッシュ・メールの平文は返さない。stampは変化を比べるための短いダイジェストだけ）。
    public static async Task<object> State(ApplicationDbContext db, UserManager<ApplicationUser> users)
    {
        var site = await db.SiteStates.AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1);
        var all = await db.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync();
        var rows = new List<object>();
        foreach (var u in all)
        {
            var stamp = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(u.SecurityStamp ?? ""))).Substring(0, 12);
            rows.Add(new { id = u.Id, displayName = u.DisplayName, enabled = u.Enabled, emailConfirmed = u.EmailConfirmed, isAdmin = u.IsAdmin, bootstrap = u.Bootstrap, passkeys = (await users.GetPasskeysAsync(u)).Count, stamp });
        }
        var tickets = await db.EmailTickets.AsNoTracking().ToListAsync();
        return new
        {
            site = site is null ? null : new { initialized = site.Initialized, pending = site.PendingAdminId != null, pendingUntil = site.PendingUntil },
            users = rows,
            admins = all.Count(u => u.IsAdmin), privileged = all.Count(u => u.Bootstrap),
            tickets = new { unused = tickets.Count(t => !t.Used), used = tickets.Count(t => t.Used) }
        };
    }
}
