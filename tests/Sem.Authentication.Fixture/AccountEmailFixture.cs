using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Data;

// アカウントのメールアドレス変更（WP04 PR②）のブラウザー検査用。合成利用者（メール確認済み・有効）だけを置く。
// 登録済みの鍵は、検査が仮想認証器で作って保存する（/fixture/account-passkey/create。パスキー追加の検査と同じ入口）。
// この型は検査専用projectにだけ置き、製品assemblyへは含めない。
public static class AccountEmailFixture
{
    // 検査の場面ごとに利用者を分け、ユーザー別の状態（失敗回数・送信回数・手続き・レート制限）が干渉しないようにする。
    public static readonly string[] Users = ["main", "nouv", "gate", "reuse", "expire", "resend", "taken", "free", "open", "other", "ui", "layout", "passkey"];
    // 「使用中のアドレス」の持ち主。鍵は持たない。変更先として使われているアドレスを再現するためだけに置く。
    public const string HolderId = "ae-holder";
    public static string Id(string key) => "ae-" + key;
    public static string Email(string key) => $"ae-{key}@example.invalid";
    public static string EmailOfId(string id) => id + "@example.invalid";
    public static string Holder => HolderId + "@example.invalid";
    public static bool Known(string id) => Users.Any(k => Id(k) == id);

    public static async Task Seed(UserManager<ApplicationUser> users)
    {
        foreach (var key in Users)
        {
            var created = await users.CreateAsync(new ApplicationUser
            {
                Id = Id(key), UserName = Email(key), Email = Email(key), EmailConfirmed = true, Enabled = true, IsAdmin = false, DisplayName = "合成 変更者 " + key
            });
            if (!created.Succeeded) throw new InvalidOperationException("合成ユーザー作成失敗");
        }
        var holder = await users.CreateAsync(new ApplicationUser
        {
            Id = HolderId, UserName = Holder, Email = Holder, EmailConfirmed = true, Enabled = true, IsAdmin = false, DisplayName = "合成 使用中アドレスの持ち主"
        });
        if (!holder.Succeeded) throw new InvalidOperationException("合成ユーザー作成失敗");
    }

    // 暫定値の時間を、時計を進めずに検査用の操作で過ぎたことにする。link＝確認期限、challenge＝再認証の猶予。
    public static async Task Expire(ApplicationDbContext db, string userId, string what)
    {
        var rows = db.EmailChangeOperations.Where(o => o.UserId == userId && o.Status == "Pending");
        if (what == "challenge") await rows.ExecuteUpdateAsync(s => s.SetProperty(o => o.ChallengeExpiresAt, 1L));
        else await rows.ExecuteUpdateAsync(s => s.SetProperty(o => o.ExpiresAt, 1L));
    }

    // 内部ユーザーID・現在のアドレス・鍵の数・手続きの状態（トークン・ハッシュ・宛先の平文は返さない）。
    public static async Task<object?> State(ApplicationDbContext db, UserManager<ApplicationUser> users, string userId)
    {
        var user = await users.FindByIdAsync(userId);
        if (user is null) return null;
        var operations = await db.EmailChangeOperations.AsNoTracking().Where(o => o.UserId == userId).ToListAsync();
        var additions = await db.PasskeyAdditions.AsNoTracking().Where(a => a.UserId == userId).ToListAsync();
        return new
        {
            id = user.Id, email = user.Email, userName = user.UserName, emailConfirmed = user.EmailConfirmed,
            passkeys = (await users.GetPasskeysAsync(user)).Count,
            operations = operations.Select(o => new { status = o.Status, reauthenticated = o.ReauthenticatedAt != null, hasToken = o.TokenHash != null, expiresAt = o.ExpiresAt }),
            additions = additions.Select(a => new { cancelled = a.Cancelled, completed = a.CompletedAt != null })
        };
    }
}
