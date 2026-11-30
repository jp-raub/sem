using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Data;
using Sem.Web.Runtime;

public static class JoinFixture
{
    // 平文の招待コードは検査だけが知る合成値。DBにはログインと同じSHA-256ハッシュだけを置く。
    public static readonly (string Code, int Limit, int Uses, long ExpiresOffset, bool Disabled)[] Invitations =
    [
        ("join-ok-main", 3, 0, 86400, false),      // 正常系・ログイン再確認
        ("join-ok-nouv", 3, 0, 86400, false),      // UV無しの仮想認証器
        ("join-ok-reuse", 3, 0, 86400, false),     // 確認リンクの二重使用
        ("join-ok-expire", 3, 0, 86400, false),    // 確認リンクの期限切れ
        ("join-ok-cap1", 1, 0, 86400, false),      // 容量1に2人が到達
        ("join-ok-misc", 5, 0, 86400, false),      // 入力検査・同一応答
        ("join-expired", 3, 0, -3600, false),
        ("join-full", 2, 2, 86400, false),
        ("join-disabled", 3, 0, 86400, true),
    ];

    public static async Task Seed(ApplicationDbContext db)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var (code, limit, uses, offset, disabled) in Invitations)
            db.Invitations.Add(new Invitation
            {
                Id = "fixture-" + code, OwnerId = "synthetic-user", IssuerId = "synthetic-user", Limit = limit, Uses = uses,
                Created = now - 60, Expires = now + offset, Disabled = disabled,
                TokenHash = AuthenticationSession.Hash(code), ProtectedToken = "PROTECTED_TOKEN_SENTINEL", Purpose = "合成の招待"
            });
        await db.SaveChangesAsync();
    }

    // 確認トークンの期限切れを作る（時計を進めずに、保存済みの期限だけを過去へ）。
    public static async Task ExpireTickets(ApplicationDbContext db, string email)
    {
        var id = await db.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync();
        await db.EmailTickets.Where(t => t.UserId == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Expires, 1L));
    }
}
