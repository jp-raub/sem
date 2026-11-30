using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Hosting;
using Sem.Web.Data;
using Sem.Web.Runtime;

// 本人側の復旧（WP05 PR④a）のブラウザー検査用。合成利用者（メール確認済み・有効）だけを置く。この型は検査専用projectにだけ置き、製品assemblyへは含めない。
// 登録済みの鍵は、検査が仮想認証器で作って保存する（/fixture/account-passkey/create。パスキー追加の検査と同じ入口）。
// 管理者起点の復旧の開始は、検査が管理者としてログインし、実際の /api/admin/recovery/begin→start を呼ぶ（ここでは行わない）。
// ホスト緊急復旧の準備は、運用者コマンド（Sem.Hosting.HostOperator）が内部で呼ぶ HostEmergencyOperator.IssueAsync を直接呼ぶ（Prepare）。
public static class RecoveryFixture
{
    // 場面ごとに利用者を分け、ユーザー別の状態（鍵・復旧行・失敗回数・レート制限）が干渉しないようにする。
    public static readonly string[] Targets = ["main", "nouv", "nouv2", "expire", "grant", "tamperemail", "tamperstamp", "other", "edge", "layout"];
    public static readonly string[] HostTargets = ["main", "expire", "reissue", "stale"];
    public const string AdminId = "rc-admin";
    public static string TargetId(string key) => "rc-user-" + key;
    public static string HostId(string key) => "rc-host-" + key;
    public static string EmailOfId(string id) => id + "@example.invalid";
    public static bool Known(string id) => id == AdminId || Targets.Any(k => TargetId(k) == id) || HostTargets.Any(k => HostId(k) == id);

    public static async Task Seed(UserManager<ApplicationUser> users, ApplicationDbContext db)
    {
        async Task Create(string id, string name, bool admin, bool bootstrap)
        {
            var created = await users.CreateAsync(new ApplicationUser
            {
                Id = id, UserName = EmailOfId(id), Email = EmailOfId(id), EmailConfirmed = true, Enabled = true, IsAdmin = admin, Bootstrap = bootstrap, DisplayName = name
            });
            if (!created.Succeeded) throw new InvalidOperationException("合成ユーザー作成失敗");
        }
        // 管理者起点：全体管理者（鍵を1本持ち通常ログインできる）と、対象の一般利用者。
        await Create(AdminId, "合成 復旧管理者", admin: true, bootstrap: false);
        foreach (var key in Targets) await Create(TargetId(key), "合成 復旧対象 " + key, admin: false, bootstrap: false);
        // ホスト緊急復旧：特権アカウント（Bootstrap=1・全体管理者）。
        foreach (var key in HostTargets) await Create(HostId(key), "合成 特権 " + key, admin: true, bootstrap: true);
        // 業務データが復旧後も保持されることの確認用（招待。対象が所有・発行者）。
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var id in Targets.Select(TargetId).Concat(HostTargets.Select(HostId)))
            db.Invitations.Add(new Invitation { Id = "rc-inv-" + id, OwnerId = id, IssuerId = id, Limit = 3, Uses = 0, Created = now - 60, Expires = now + 86400, TokenHash = AuthenticationSession.Hash("rc-inv-" + id), ProtectedToken = "PROTECTED_TOKEN_SENTINEL", Purpose = "合成の招待" });
        await db.SaveChangesAsync();
    }

    // 時間を、時計を進めずに検査用の操作で過ぎたことにする。link＝復旧リンク全体の期限、grant＝確認後の登録猶予。
    public static async Task Expire(ApplicationDbContext db, string userId, string what)
    {
        var rows = db.PasskeyRecoveryOperations.Where(o => o.UserId == userId && (o.Status == "Pending" || o.Status == "HostPrepared" || o.Status == "EmailConfirmed"));
        if (what == "grant") await rows.ExecuteUpdateAsync(s => s.SetProperty(o => o.GrantExpiresAt, 1L));
        else await rows.ExecuteUpdateAsync(s => s.SetProperty(o => o.ExpiresAt, 1L));
    }

    // 開始後に、保存済みメールの変更（EmailHashの不一致）・SecurityStampの更新を起こす（確認は拒否されるべき）。
    public static async Task Tamper(ApplicationDbContext db, string userId, string what)
    {
        if (what == "email")
        {
            var address = $"{userId}-moved@example.invalid";
            await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, address).SetProperty(u => u.NormalizedEmail, address.ToUpperInvariant()));
        }
        else await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, Guid.NewGuid().ToString("N")));
    }

    // ホスト緊急復旧の準備（HostPrepared行の作成）。運用者コマンドが呼ぶ HostEmergencyOperator.IssueAsync と同じ処理。アカウントは何も壊さない。
    // コマンド本体（保全スナップショット・StorageLease・SMTP）は使わないため、BackupIdは合成の固定値、メールは記録用送信器へ送る。
    public static async Task<object> Prepare(ApplicationDbContext db, ISemEmailSender mail, string publicOrigin, string userId, bool reissue, CancellationToken ct)
    {
        var backup = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-recovery-fixture-backup")));
        var issued = await new HostEmergencyOperator(db, TimeProvider.System, new HostEmergencyRecoveryOptions()).IssueAsync(userId, "検査のためのホスト緊急復旧", backup, reissue, ct);
        var sent = false;
        if (issued.Token is not null && issued.OperationId is not null && issued.Address is not null)
        {
            var link = publicOrigin + "/#/account/recovery?token=" + issued.Token;
            sent = await mail.SendAsync(new OutgoingEmail(SemMessageId.For("passkey-recovery-host", issued.OperationId + ":" + issued.RowVersion), issued.Address,
                "SEM パスキーの緊急復旧について（合成）", "サーバーの運用者が緊急復旧を準備しました（検査用の合成メール）。\n" + link + "\n"), ct) == EmailSendOutcome.Accepted;
        }
        return new { result = issued.Result.ToString(), mailAccepted = sent };
    }

    // 利用者の状態（トークン・ハッシュ・メールの平文は返さない。stampは変化を比べるための短いダイジェストだけ）。
    public static async Task<object?> State(ApplicationDbContext db, UserManager<ApplicationUser> users, string userId)
    {
        var user = await users.FindByIdAsync(userId);
        if (user is null) return null;
        var operations = await db.PasskeyRecoveryOperations.AsNoTracking().Where(o => o.UserId == userId).ToListAsync();
        var audits = await db.PasskeyRecoveryAudits.AsNoTracking().Where(a => a.TargetUserId == userId).OrderBy(a => a.At).ToListAsync();
        var stamp = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(user.SecurityStamp ?? ""))).Substring(0, 12);
        return new
        {
            id = user.Id, displayName = user.DisplayName, enabled = user.Enabled, emailConfirmed = user.EmailConfirmed, isAdmin = user.IsAdmin, bootstrap = user.Bootstrap,
            emailMatches = string.Equals(user.Email, EmailOfId(user.Id), StringComparison.OrdinalIgnoreCase), stamp,
            passkeys = (await users.GetPasskeysAsync(user)).Count,
            invitations = await db.Invitations.AsNoTracking().CountAsync(i => i.OwnerId == userId),
            operations = operations.Select(o => new { status = o.Status, mode = o.RecoveryMode, hasToken = o.TokenHash != null, hasGrant = o.GrantHash != null, disabledForRecovery = o.DisabledForRecovery, expiresAt = o.ExpiresAt }),
            audits = audits.Select(a => new { action = a.Action, actorType = a.ActorType })
        };
    }
}
