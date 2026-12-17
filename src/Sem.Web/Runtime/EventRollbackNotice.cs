using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime.PushDelivery;
namespace Sem.Web.Runtime;

/// <summary>
/// ロールバック後の参加登録変更の知らせ（T57 PR⑤。設計 EVENT-ROLLBACK-EXECUTE-DESIGN 8章・EVENT-BACKUP-ROLLBACK-DESIGN 9章）の、受信箱とPushの作成。
/// <see cref="EventRollbackRunner"/> が実行トランザクションの SAVEPOINT の中で呼ぶ（同じ接続・同じトランザクション。例外を投げれば知らせの行はすべて巻き戻り、実行は成功のまま残る）。
/// 受信箱は常に配信（<c>Messages</c>・Id決定的）。Push は任意通知の仕組み（<c>ManualNotificationOperation</c>・<c>Recipient</c>・<c>PushPreparation</c>・<c>PushDelivery</c>）を再利用し、
/// <b>全体スイッチ（Activation）・Epoch・Admission を見ない</b>強制（<see cref="ManualPushPlanner.AdmitRollbackAsync"/>。Q26=B）。任意通知の既存の抑止規則は変えない（操作Idが <see cref="OperationPrefix"/> で始まるものだけ）。
/// 本人への文面は全員同じ固定文＋イベント名＋日時（日本時間）＋オプトアウトを無視して送っている旨だけ。<b>理由・操作者名・他人の情報・内部IDを入れない。</b>
/// 任意通知の履歴・強制回数の制限には数えない（<see cref="ManualNotificationService"/> が <see cref="OperationPrefix"/> を除外する）。
/// </summary>
public static class EventRollbackNotice
{
    /// <summary>ロールバックの知らせの操作Idの接頭辞。任意通知の操作Id（<c>mno:</c>）と区別する。</summary>
    public const string OperationPrefix = "mrb:";
    public const string Subject = "参加登録が変更されました";
    /// <summary><c>ManualNotificationOperation.ForceReason</c> に入れる固定語（理由は入れない）。</summary>
    public const string ForceReasonWord = "ロールバック";
    /// <summary>受信箱・メール共通の固定文（Q26=B。全体スイッチOFFのときも同じ文。理由を区別して書かない）。</summary>
    public const string OptOutNotice = "通知の設定でお知らせを受け取らない（オプトアウトの）設定にしていても、参加登録が変わったため、このお知らせは送っています。";
    public const int ChunkMax = InboxNotifications.ManualRecipientMax;

    static string Hex(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>実行の操作キー（<c>erb:</c>＋64桁）から、知らせの操作Id（<c>mrb:</c>＋64桁）。</summary>
    public static string OperationIdFor(string operationKey) => OperationPrefix + operationKey[4..];

    /// <summary>日本時間の日時（秒は出さない）。</summary>
    public static string Jst(long unixSeconds)
    {
        var jst = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToOffset(TimeSpan.FromHours(9));
        return jst.ToString("yyyy年M月d日", CultureInfo.InvariantCulture) + "（" + "日月火水木金土"[(int)jst.DayOfWeek] + "）" + jst.ToString("HH:mm", CultureInfo.InvariantCulture) + "（日本時間）";
    }

    /// <summary>イベント名を本文用に整える（制御・書式文字を除き、最大40字。空なら「（名称なし）」）。</summary>
    public static string CleanTitle(string? title) => AuditDetailText.Name(title, "（名称なし）");

    /// <summary>受信箱の本文（全員共通）。</summary>
    public static string Body(string eventTitle, long changedAt) =>
        "「" + CleanTitle(eventTitle) + "」の参加登録が、管理者の操作によって変更されました。\n変更日時：" + Jst(changedAt) +
        "\n\nご自身の現在の参加登録は、SEM のイベントのページで確認できます。\n\n" + OptOutNotice;

    /// <summary>受信箱とPushを作る。呼び出し側のトランザクションの中だけで呼ぶ。失敗は例外（呼び出し側が SAVEPOINT へ戻す）。</summary>
    public static async Task NotifyAsync(IServiceProvider services, SqliteConnection connection, SqliteTransaction transaction, RollbackNoticeRequest request, CancellationToken ct)
    {
        if (request.UserIds.Count is 0 or > EventRollbackRunner.MaxUsers) throw new InvalidOperationException("recipients");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseApplicationServiceProvider(services).UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.UseTransactionAsync(transaction, ct);
        var recipients = request.UserIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var title = await db.SessionEvents.AsNoTracking().Where(e => e.Id == request.EventId).Select(e => e.Title).SingleAsync(ct);
        var operationId = OperationIdFor(request.OperationKey);
        var body = Body(title, request.AcceptedAt); // 本文の変更日時は元の実行の時刻
        var queuedAt = request.QueuedAt ?? request.AcceptedAt; // 受信箱・Pushの時刻と期限は積んだ時刻（再積みでは今）
        db.Set<ManualNotificationOperation>().Add(new ManualNotificationOperation
        {
            Id = operationId, EventId = request.EventId, ActorId = request.ActorId, RequestHash = request.OperationKey[4..], PreviewFingerprint = Hex(string.Join("\n", recipients)),
            Subject = Subject, Body = body, RecipientCount = recipients.Length, AcceptedAt = queuedAt, PushMode = ManualNotificationRules.ModeForced, ForceReason = ForceReasonWord
        });
        if (await db.SaveChangesAsync(ct) != 1) throw new InvalidOperationException("operation");
        db.ChangeTracker.Clear();
        // 受信箱（Messages。決定的Id）。1回の上限（1000）ごとに分けて積む。
        foreach (var chunk in recipients.Chunk(ChunkMax))
        {
            await InboxNotifications.AddAsync(db, ManualNotificationService.NotificationKind, operationId, chunk, Subject, body, queuedAt, ct, ChunkMax);
            db.ChangeTracker.Clear();
        }
        foreach (var userId in recipients)
            db.Set<ManualNotificationRecipient>().Add(new ManualNotificationRecipient { Id = InboxNotifications.Id(ManualNotificationService.NotificationKind, operationId, userId), OperationId = operationId, EventId = request.EventId, UserId = userId });
        if (await db.SaveChangesAsync(ct) != recipients.Length) throw new InvalidOperationException("recipients");
        db.ChangeTracker.Clear();
        // 強制Push（全体スイッチ・オプトアウトを見ない）。
        await ManualPushPlanner.AdmitRollbackAsync(db, operationId, recipients, queuedAt, ct);
    }
}
