using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>管理者向け通知の種類1つ。<c>Kind</c> は受信箱（<c>Messages</c>）へ書く通知種別（<see cref="InboxNotifications.AddAsync"/> の <c>kind</c>）と同じ語。</summary>
public sealed record AdminNotificationKind(string Kind, string Label, string Description);

/// <summary>
/// 管理者向け通知（承認の依頼など）の種類の一覧（唯一の置き場）。<b>種類を足すとき</b>：ここへ1行足し、通知を作る業務の <see cref="InboxNotifications.AddAsync"/> の直後に
/// <see cref="AdminNotificationPlanner.AdmitAsync"/> を同じ <c>kind</c>・業務Idで呼ぶ（受信箱の通知と配信が1対1になる）。設定画面・API・送信は一覧から自動で対応する。
/// 受信箱は常に届く。ここで選べるのは、受信箱に加えて<b>メール</b>・<b>Push</b>でも受け取るか。既定は 受信箱のみ＋Push（メールは受け取らない。メールは本人が選んだときだけ）。
/// </summary>
public static class AdminNotificationKinds
{
    public const string InvitationRequested = "InvitationRequested", /* 招待依頼の発生元の定数と同じ値（検査で一致を確かめる） */ AccountDeletionRequest = "account-deletion-request", AccountRecoveryRequest = "account-recovery-request";
    /// <summary>行が無い種類の既定。Push は端末を登録した管理者だけに届く（端末の登録が本人の同意）。メールは選ばない限り送らない。</summary>
    public const bool DefaultMail = false, DefaultPush = true;

    public static readonly IReadOnlyList<AdminNotificationKind> All =
    [
        new(InvitationRequested, "招待リンクの依頼", "利用者から招待リンクの発行が依頼されたとき。"),
        new(AccountDeletionRequest, "アカウント削除の申請", "利用者がアカウントの削除を申請したとき（理由を確認して承認・却下します）。"),
        new(AccountRecoveryRequest, "アカウント復旧の申請", "利用者が削除済みアカウントの履歴の引き継ぎ（復旧）を申請したとき（説明を確認して承認・却下します）。"),
    ];

    /// <summary>参加者が自分の登録を取り消したとき、そのイベントの担当管理者へ届く通知（QSR1=B）。宛先は全体管理者ではなく<b>担当管理者</b>なので、全体管理者向けの設定画面（<see cref="All"/>）には並べない。
    /// 受け取り方法は既定（Pushのみ。端末を登録した人だけ）で固定。送信時の再確認も「全体管理者」でなく「いずれかのイベントの担当管理者」で行う。</summary>
    public const string SelfRelease = "self-release";
    public static bool IsEventAdminKind(string kind) => string.Equals(kind, SelfRelease, StringComparison.Ordinal);

    public static bool IsKnown(string kind) => IsEventAdminKind(kind) || All.Any(k => string.Equals(k.Kind, kind, StringComparison.Ordinal));
    /// <summary>設定画面で選べる種類（全体管理者向け）だけ。</summary>
    public static bool IsScreenKind(string kind) => All.Any(k => string.Equals(k.Kind, kind, StringComparison.Ordinal));
}

/// <summary>
/// 管理者向け通知のメール・Push配信の受付。通知を作る業務のトランザクションの中だけで呼ぶ（<see cref="InboxNotifications.AddAsync"/> の直後。同じコミット。失敗すれば全体が巻き戻る）。
/// 受信箱の通知Id（<see cref="InboxNotifications.Id"/>）と経路（Mail／Push）で1行。宛先ごとに、本人の選択（行が無ければ既定）が有効な経路だけ作る：
/// メールは有効・メール確認済みでアドレスのある管理者、Push は端末を1台以上登録している管理者。サービス全体のPush可否（VAPID）・端末の現況は送信直前に確認する。
/// 同じ通知の再受付（冪等な再送）は既にある行を作り直さない。件名・本文・宛先・端末は保存しない。
/// </summary>
public static class AdminNotificationPlanner
{
    public const long MailWindowSeconds = 24 * 3600, PushWindowSeconds = 600;
    public const string Mail = "Mail", Push = "Push";

    /// <summary>管理者が、その種類で各経路を受け取るか（行が無ければ既定）。</summary>
    public static (bool Mail, bool Push) Effective(AdminNotificationPreference? row) => row is null ? (AdminNotificationKinds.DefaultMail, AdminNotificationKinds.DefaultPush) : (row.MailEnabled, row.PushEnabled);

    internal static bool UsableAddress(string? email) => !string.IsNullOrWhiteSpace(email) && !email.Any(char.IsControl) && !email.Any(char.IsWhiteSpace);

    public static async Task AdmitAsync(ApplicationDbContext db, string kind, string businessId, IReadOnlyCollection<string> recipients, long now, CancellationToken ct)
    {
        if (!AdminNotificationKinds.IsKnown(kind)) throw new InvalidOperationException("kind");
        var ids = recipients.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return;
        var prefs = await db.AdminNotificationPreferences.AsNoTracking().Where(p => p.Kind == kind && ids.Contains(p.UserId)).ToDictionaryAsync(p => p.UserId, StringComparer.Ordinal, ct);
        var mailable = (await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id) && (u.IsAdmin || AdminNotificationKinds.IsEventAdminKind(kind)) && u.Enabled && u.EmailConfirmed && u.Email != null).Select(u => new { u.Id, u.Email }).ToListAsync(ct))
            .Where(u => UsableAddress(u.Email)).Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        var withDevice = (await db.PushDevices.AsNoTracking().Where(d => ids.Contains(d.UserId)).Select(d => d.UserId).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var messageIds = ids.ToDictionary(u => u, u => InboxNotifications.Id(kind, businessId, u), StringComparer.Ordinal);
        var keys = messageIds.Values.ToArray();
        var existing = (await db.AdminNotificationDeliveries.AsNoTracking().Where(d => keys.Contains(d.MessageId)).Select(d => d.MessageId + "|" + d.Channel).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var added = 0;
        foreach (var userId in ids.Order(StringComparer.Ordinal))
        {
            var (mail, push) = Effective(prefs.GetValueOrDefault(userId));
            var messageId = messageIds[userId];
            if (mail && mailable.Contains(userId) && !existing.Contains(messageId + "|" + Mail)) { db.AdminNotificationDeliveries.Add(Row(messageId, Mail, userId, kind, now, MailWindowSeconds)); added++; }
            if (push && withDevice.Contains(userId) && !existing.Contains(messageId + "|" + Push)) { db.AdminNotificationDeliveries.Add(Row(messageId, Push, userId, kind, now, PushWindowSeconds)); added++; }
        }
        if (added > 0 && await db.SaveChangesAsync(ct) != added) throw new InvalidOperationException("delivery");
        db.ChangeTracker.Clear();
    }

    static AdminNotificationDelivery Row(string messageId, string channel, string userId, string kind, long now, long window) =>
        new() { MessageId = messageId, Channel = channel, UserId = userId, Kind = kind, Due = now, Expires = now + window, Status = "Pending" };
}
