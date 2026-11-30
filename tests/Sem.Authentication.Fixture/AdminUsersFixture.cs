using Microsoft.AspNetCore.Identity;
using Sem.Web.Data;

// サービス管理のアカウント表（WP05 PR④b）のブラウザー検査用。合成利用者だけを置く。この型は検査専用projectにだけ置き、製品assemblyへは含めない。
// 復旧の開始は、検査が管理者として画面を操作し、実際の /api/admin/recovery/* で行う。進行中の復旧がある利用者は、その操作で作る（ここでは作らない）。
// 最終ログインの記録の列は存在しないため、最終ログイン「記録あり」の利用者は作れない（表示は常に「不明」）。
// 表示名は、他の利用者より後ろに並ぶ「合成〜 一括」を一括の行に使い（ページ送りの検査用）、それ以外は「合成 …」にする（空白は〜より前）。
public static class AdminUsersFixture
{
    public const string AdminId = "au-admin", PeerId = "au-peer", EventAdminId = "au-event", PlainId = "au-plain", PrivilegedId = "au-priv", DisabledId = "au-disabled", UnconfirmedId = "au-unconfirmed", EvilId = "au-evil";
    // 場面ごとに対象を分け、ユーザー別の状態（鍵・復旧行・レート制限）が干渉しないようにする。
    public static readonly string[] Targets = ["main", "nouv", "resend", "cancel", "complete", "layout"];
    public const int Bulk = 105;
    public static string TargetId(string key) => "au-user-" + key;
    public static string EmailOfId(string id) => id + "@example.invalid";
    public static string BulkId(int n) => $"au-bulk-{n:000}";
    public static bool Known(string id) => id is AdminId or PeerId or EventAdminId or PlainId or PrivilegedId or DisabledId or UnconfirmedId or EvilId || Targets.Any(k => TargetId(k) == id);

    public static async Task Seed(UserManager<ApplicationUser> users, ApplicationDbContext db)
    {
        async Task Create(string id, string name, bool admin = false, bool bootstrap = false, bool enabled = true, bool confirmed = true)
        {
            var created = await users.CreateAsync(new ApplicationUser
            {
                Id = id, UserName = EmailOfId(id), Email = EmailOfId(id), EmailConfirmed = confirmed, Enabled = enabled, IsAdmin = admin, Bootstrap = bootstrap, DisplayName = name
            });
            if (!created.Succeeded) throw new InvalidOperationException("合成ユーザー作成失敗");
        }
        await Create(AdminId, "合成 管理者", admin: true);
        await Create(PeerId, "合成 全体管理者B", admin: true);
        await Create(EventAdminId, "合成 イベント管理者");
        await Create(PlainId, "合成 一般利用者");
        await Create(PrivilegedId, "合成 特権", admin: true, bootstrap: true);
        await Create(DisabledId, "合成 停止中");
        await Create(UnconfirmedId, "合成 メール未確認", confirmed: false);
        await Create(EvilId, "合成 <img src=x onerror=alert(1)> \"evil\"");
        foreach (var key in Targets) await Create(TargetId(key), "合成 対象 " + key);
        for (var n = 1; n <= Bulk; n++) await Create(BulkId(n), $"合成〜 一括 {n:000}");
        // 停止（管理者・別理由）の利用者は、復旧の再開始の対象ではない（DisabledForRecoveryの行が無い）。
        var disabled = (await users.FindByIdAsync(DisabledId))!;
        disabled.Enabled = false; await users.UpdateAsync(disabled);
        // イベント管理者のタグ（EventAdmins）。
        var managed = EventListFixture.Event("au-managed", "2030-01-01T13:00:00+09:00", "Hidden");
        managed.Title = "合成の管理イベント";
        managed.Admins = [new() { EventId = "au-managed", UserId = EventAdminId }];
        db.SessionEvents.Add(managed);
        await db.SaveChangesAsync();
    }
}
