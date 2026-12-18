using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 任意通知のメール送付の受付（T58 PR-3・docs/runtime/MANUAL-NOTIFICATION-MAIL-DESIGN.ja.md 3.3）。<see cref="ManualNotificationService"/> の送信トランザクションの中だけで呼ぶ（同じコミット。失敗すれば全体が巻き戻る）。
/// <c>mail</c> が false なら何も作らない（旧形式の送信と同じ結果）。true なら Admission（<c>Mode</c>は常に On、期限＝受付＋24時間）を1行作り、
/// 宛先のうち<b>受付時点で受け取りが有効な人</b>（本人の <c>ManualMailOptedIn</c>。Q41=A）かつ有効・メール確認済みでアドレスがある人にだけ、配信行を Pending で作る。
/// <b>強制送付（pushMode=force）はメールには効かない</b>（設計書2.1・4.1。強制のメールと Q44=A の適用は T59）：強制のときも受け取りを有効にした人だけで、Forced の Admission を作る経路は無い。
/// 該当0人でも Admission は作る。宛先メールは読むだけで保存しない（配信行は宛先ID・状態・時刻だけ）。宛先・件名・本文はログ・例外へ出さない。
/// </summary>
public static class ManualMailPlanner
{
    public const long WindowSeconds = 24 * 3600;
    public const string ModeOn = "On";

    /// <summary>アドレスとして使える値か（空白・制御文字・改行を含まない）。受付と送信直前の両方で同じ規則を使う。</summary>
    internal static bool UsableAddress(string? email) => !string.IsNullOrWhiteSpace(email) && !email.Any(char.IsControl) && !email.Any(char.IsWhiteSpace);

    internal static async Task AdmitAsync(ApplicationDbContext db, string operationId, string[] recipients, bool mail, long now, CancellationToken ct)
    {
        if (!mail) return;
        db.Set<ManualNotificationMailAdmission>().Add(new ManualNotificationMailAdmission { OperationId = operationId, Mode = ModeOn, AcceptedAt = now, ExpiresAt = now + WindowSeconds });
        if (await db.SaveChangesAsync(ct) != 1) throw new InvalidOperationException("admission");
        db.ChangeTracker.Clear();
        var users = await db.Users.AsNoTracking().Where(u => recipients.Contains(u.Id) && u.Enabled && u.EmailConfirmed && u.Email != null &&
                db.Set<UserNotificationPreference>().Any(p => p.UserId == u.Id && p.ManualMailOptedIn))
            .Select(u => new { u.Id, u.Email }).ToListAsync(ct);
        var targets = users.Where(u => UsableAddress(u.Email)).Select(u => u.Id).Order(StringComparer.Ordinal).ToArray();
        foreach (var userId in targets)
            db.Set<ManualNotificationMailDelivery>().Add(new ManualNotificationMailDelivery
            {
                RecipientId = InboxNotifications.Id(ManualNotificationService.NotificationKind, operationId, userId), Due = now, Expires = now + WindowSeconds, Status = "Pending"
            });
        if (targets.Length > 0 && await db.SaveChangesAsync(ct) != targets.Length) throw new InvalidOperationException("delivery");
        db.ChangeTracker.Clear();
    }

    /// <summary>メールを受け付けた操作（Admission がある）のId。読取だけ。PR-4（履歴・応答の <c>mail</c>）用で、PR-3 では呼び出しが無い。</summary>
    internal static async Task<HashSet<string>> AdmittedAsync(ApplicationDbContext db, string[] operationIds, CancellationToken ct) =>
        (await db.Set<ManualNotificationMailAdmission>().AsNoTracking().Where(a => operationIds.Contains(a.OperationId)).Select(a => a.OperationId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
}
