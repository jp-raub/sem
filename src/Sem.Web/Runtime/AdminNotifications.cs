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

    /// <summary>受け取り方法の設定の種類（通知の決定QNT24）。招待の依頼・アカウント削除の申請・アカウント復旧の申請・登録の取り消しの申請を、設定では1つの「承認が必要な項目がある」にまとめる。
    /// 受信箱の通知と配信の行は発生元の種類のまま（申請1件につき1通）。受け取り方法の行（<c>AdminNotificationPreferences</c>）だけがこの種類で保存される。</summary>
    public const string ApprovalRequired = "approval-required";
    /// <summary>メール・Pushに載せる固定の文面（QNT24）。種類名と承認待ちボックスへの案内だけで、申請者名・理由・イベント名は載せない。</summary>
    public const string NoticeTitle = "承認が必要な項目があります", NoticeBody = "承認待ちボックスに、確認が必要な項目があります。サインインして確認してください。";

    public static readonly IReadOnlyList<AdminNotificationKind> All =
    [
        new(ApprovalRequired, "承認が必要な項目がある", "招待リンクの依頼・アカウント削除の申請・アカウント復旧の申請・登録の取り消しの申請・兼務の例外の申請など、承認または却下が必要な項目が届いたとき（申請1件ごとに1通。メール・Pushには種類名と承認待ちボックスの案内だけを載せます）。"),
    ];

    /// <summary>通知（受信箱・配信）の発生元の種類から、受け取り方法を保存する種類へ。承認が必要な項目はすべて <see cref="ApprovalRequired"/>。</summary>
    public static string PreferenceKind(string kind) => IsKnown(kind) ? ApprovalRequired : kind;

    /// <summary>参加者が自分の登録を取り消したとき、そのイベントの担当管理者へ届く通知（QSR1=B）。宛先は全体管理者ではなく<b>担当管理者</b>なので、全体管理者向けの設定画面（<see cref="All"/>）には並べない。
    /// 受け取り方法は既定（Pushのみ。端末を登録した人だけ）で固定。送信時の再確認も「全体管理者」でなく「いずれかのイベントの担当管理者」で行う。</summary>
    public const string SelfRelease = "self-release";
    /// <summary>兼務の例外の申請（QRQ19）。宛先・受け取り方法は <see cref="SelfRelease"/> と同じ（担当管理者も受け取る）。</summary>
    public const string PartException = "part-exception";
    public static bool IsEventAdminKind(string kind) => kind is SelfRelease or PartException;

    /// <summary>通知（受信箱・配信）の発生元の種類（5つ）。受け取り方法を保存する種類（<see cref="ApprovalRequired"/>）は含まない。</summary>
    public static readonly IReadOnlyList<string> SourceKinds = [InvitationRequested, AccountDeletionRequest, AccountRecoveryRequest, SelfRelease, PartException];
    public static bool IsKnown(string kind) => SourceKinds.Any(k => string.Equals(k, kind, StringComparison.Ordinal));
    /// <summary>設定画面で選べる種類（全体管理者向け）だけ。</summary>
    public static bool IsScreenKind(string kind) => string.Equals(kind, ApprovalRequired, StringComparison.Ordinal);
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

    /// <summary>実際に使う受け取り方法（QNT2・QNT12・QNT25）：どちらも選んでいなければ既定（Push）にし、Pushを使えない（端末がない）間はメールを必須にする。保存した選択は変えない（端末を登録すれば元の選択に戻る）。</summary>
    public static (bool Mail, bool Push) Resolve(AdminNotificationPreference? row, bool hasDevice)
    {
        var (mail, push) = Effective(row);
        if (!mail && !push) push = AdminNotificationKinds.DefaultPush;
        if (!hasDevice) mail = true;
        return (mail, push);
    }

    internal static bool UsableAddress(string? email) => !string.IsNullOrWhiteSpace(email) && !email.Any(char.IsControl) && !email.Any(char.IsWhiteSpace);

    public static async Task AdmitAsync(ApplicationDbContext db, string kind, string businessId, IReadOnlyCollection<string> recipients, long now, CancellationToken ct)
    {
        if (!AdminNotificationKinds.IsKnown(kind)) throw new InvalidOperationException("kind");
        var ids = recipients.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return;
        var prefKind = AdminNotificationKinds.PreferenceKind(kind);
        var prefs = await db.AdminNotificationPreferences.AsNoTracking().Where(p => p.Kind == prefKind && ids.Contains(p.UserId)).ToDictionaryAsync(p => p.UserId, StringComparer.Ordinal, ct);
        var mailable = (await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id) && (u.IsAdmin || AdminNotificationKinds.IsEventAdminKind(kind)) && u.Enabled && u.EmailConfirmed && u.Email != null).Select(u => new { u.Id, u.Email }).ToListAsync(ct))
            .Where(u => UsableAddress(u.Email)).Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        var withDevice = (await db.PushDevices.AsNoTracking().Where(d => ids.Contains(d.UserId)).Select(d => d.UserId).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var messageIds = ids.ToDictionary(u => u, u => InboxNotifications.Id(kind, businessId, u), StringComparer.Ordinal);
        var keys = messageIds.Values.ToArray();
        var existing = (await db.AdminNotificationDeliveries.AsNoTracking().Where(d => keys.Contains(d.MessageId)).Select(d => d.MessageId + "|" + d.Channel).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var added = 0;
        foreach (var userId in ids.Order(StringComparer.Ordinal))
        {
            var (mail, push) = Resolve(prefs.GetValueOrDefault(userId), withDevice.Contains(userId));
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
