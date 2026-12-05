using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 受信箱通知（<c>Messages</c>）の書込み口（WP25 PR①）。Runtimeで <c>db.Messages</c> へ行を追加するのはこのファイルだけ。
/// 呼び出し側の業務確定と同じトランザクション内で呼ぶ（保存もそのトランザクション内）。失敗は呼び出し側の巻き戻しに任せ、ここでは記録も出力もしない。
/// 冪等性（migrationなし）：<c>Messages.Id = "ntf:" + SHA256hex(kind|businessId|userId)[..60]</c>（64字）。同じ種別・業務ID・宛先の通知は1件しか作らない。
/// 件名・本文は呼び出し側が固定文言で渡す（利用者の入力・メール・トークンを含めない）。例外は管理者の任意通知（WP25 PR③。<see cref="ManualNotificationService"/>）だけで、管理者が入力した件名・本文を渡す（件名80・本文2000字は呼び出し側が検査済み）。
/// 宛先の上限は既定 <see cref="RecipientMax"/>（200）。任意通知だけが <see cref="ManualRecipientMax"/>（1000）まで引き上げて呼ぶ（絶対上限。超えると例外で呼び出し側が全体を巻き戻す）。時刻は呼び出し側の <c>TimeProvider</c> 由来の Unix秒。
/// </summary>
internal static class InboxNotifications
{
    public const int RecipientMax = 200, ManualRecipientMax = 1000, TitleMax = 2000, BodyMax = 65536;

    public static string Id(string kind, string businessId, string userId) =>
        "ntf:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(kind + "|" + businessId + "|" + userId)))[..60];

    public static async Task AddAsync(ApplicationDbContext db, string kind, string businessId, IEnumerable<string> userIds, string title, string body, long nowUnix, CancellationToken ct, int maxRecipients = RecipientMax)
    {
        if (maxRecipients is < 1 or > ManualRecipientMax) throw new InvalidOperationException("recipients");
        var recipients = userIds.Distinct(StringComparer.Ordinal).ToArray();
        if (recipients.Length > maxRecipients) throw new InvalidOperationException("recipients");
        if (title.Length is 0 or > TitleMax || body.Length is 0 or > BodyMax) throw new InvalidOperationException("text");
        if (recipients.Length == 0) return;
        var ids = recipients.ToDictionary(u => Id(kind, businessId, u), u => u, StringComparer.Ordinal);
        var keys = ids.Keys.ToArray();
        var existing = (await db.Messages.AsNoTracking().Where(m => keys.Contains(m.Id)).Select(m => m.Id).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, userId) in ids)
            if (!existing.Contains(id)) db.Messages.Add(new Message { Id = id, UserId = userId, Title = title, Body = body, Created = nowUnix });
        await db.SaveChangesAsync(ct);
    }
}
