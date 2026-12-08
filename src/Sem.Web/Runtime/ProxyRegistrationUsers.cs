using Microsoft.EntityFrameworkCore;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 代理登録（代理登録の設計書 PR③）で、対象者の適格性の再確認と、監査・通知に使う表示名の取得だけを担う。<see cref="EventEntryService"/> が名前・メールを選択しない方針（登録コアはIDだけで動く）を保つため、ここへ分ける。
/// 返す値は表示名だけで、メールは返さない。対象者の名前は <see cref="AuditDetailText.Name"/> で整形済み（制御文字除去・40字）。
/// </summary>
internal static class ProxyRegistrationUsers
{
    /// <summary>対象者が有効・メール確認済み・メールありなら整形済みの表示名、そうでなければ null（不明・停止中・未確認・メールなしは区別しない）。</summary>
    public static async Task<string?> SubjectNameAsync(ApplicationDbContext db, string subjectId, CancellationToken ct)
    {
        var target = await db.Users.AsNoTracking().Where(u => u.Id == subjectId && u.Enabled && u.EmailConfirmed && u.Email != null && u.Email != "")
            .Select(u => new { u.DisplayName }).SingleOrDefaultAsync(ct);
        return target is null ? null : AuditDetailText.Name(target.DisplayName, "（表示名なし）");
    }

    /// <summary>操作した管理者の表示名（本人宛メールの変更者名。積込み時の値で固定される）。</summary>
    public static async Task<string> ActorNameAsync(ApplicationDbContext db, string actorId, CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.Id == actorId).Select(u => u.DisplayName).SingleAsync(ct);
}
