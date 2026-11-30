using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Data;

// アカウントのパスキー追加・削除（WP03 PR②）のブラウザー検査用。合成利用者（メール確認済み・有効）だけを置く。
// 登録済みの鍵は、検査が仮想認証器で作って保存する（/fixture/account-passkey/create）。この型は検査専用projectにだけ置く。
public static class AccountPasskeyFixture
{
    // 検査の場面ごとに利用者を分け、ユーザー別の状態（鍵の数・追加手続き・レート制限）が干渉しないようにする。
    public static readonly string[] Users = ["main", "nouv", "gate", "reuse", "expire", "resend", "delete", "misc", "ui", "stale"];
    public static string Id(string key) => "ap-" + key;
    public static string Email(string key) => $"ap-{key}@example.invalid";
    public static string EmailOfId(string id) => id + "@example.invalid";
    public static bool Known(string id) => Users.Any(k => Id(k) == id);

    public static async Task Seed(UserManager<ApplicationUser> users)
    {
        foreach (var key in Users)
        {
            var created = await users.CreateAsync(new ApplicationUser
            {
                Id = Id(key), UserName = Email(key), Email = Email(key), EmailConfirmed = true, Enabled = true, IsAdmin = false, DisplayName = "合成 追加者 " + key
            });
            if (!created.Succeeded) throw new InvalidOperationException("合成ユーザー作成失敗");
        }
    }

    // 暫定値の時間を、時計を進めずに検査用の操作で過ぎたことにする。link＝手続き全体の期限、registration＝作成できる時間。
    public static async Task Expire(ApplicationDbContext db, string userId, string what)
    {
        var rows = db.PasskeyAdditions.Where(a => a.UserId == userId && !a.Cancelled && a.CompletedAt == null);
        if (what == "registration") await rows.ExecuteUpdateAsync(s => s.SetProperty(a => a.RegistrationUntil, 1L));
        else await rows.ExecuteUpdateAsync(s => s.SetProperty(a => a.Expires, 1L));
    }

    public static async Task<object> State(ApplicationDbContext db, UserManager<ApplicationUser> users, string userId)
    {
        var user = (await users.FindByIdAsync(userId))!;
        var additions = await db.PasskeyAdditions.AsNoTracking().Where(a => a.UserId == userId).OrderBy(a => a.Created).ToListAsync();
        return new
        {
            passkeys = (await users.GetPasskeysAsync(user)).Count,
            additions = additions.Select(a => new
            {
                cancelled = a.Cancelled, completed = a.CompletedAt != null, reauthenticated = a.ReauthenticatedAt != null,
                emailVerified = a.EmailVerifiedAt != null, expires = a.Expires, registrationUntil = a.RegistrationUntil
            })
        };
    }
}
