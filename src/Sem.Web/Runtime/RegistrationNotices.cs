using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 参加の確定・解除の通知（QNT14・33）：操作ごとに受信箱へ1通（集約しない）と、Push（本人の種類ごとの設定がオンで端末のある人。<see cref="NoticeDeliveryPlanner"/>）を同じトランザクションで積む。
/// 本人が自分の操作でした場合だけ、操作したログインセッションに結びつく端末へはPushを送らない（<paramref name="excludeSessionHash"/>。QNT33）。メールは <see cref="BusinessMailOutbox"/>（別に集約）。
/// 本文は曲名・パート名を載せる受信箱の通知。Pushは固定文だけ。
/// </summary>
public static class RegistrationNotices
{
    public const string ConfirmedKind = "RegistrationConfirmed", ReleasedKind = "RegistrationReleased", SettingKind = "registration",
        SpectatorConfirmedKind = "SpectatorConfirmed", SpectatorWaitingKind = "SpectatorWaiting", SpectatorReleasedKind = "SpectatorReleased", ReleaseRequestedKind = "ReleaseRequested", ProxyAnswersKind = "ProxyAnswers";

    /// <summary>
    /// 観覧の確定・キャンセル待ちの受付・観覧の取り消し・参加の取り消し申請の受付（QNT33）：操作ごとに受信箱へ1通と、Push（設定は参加の確定・解除と同じ <see cref="SettingKind"/>）。
    /// 曲の一覧がないので本文は固定の1行（イベント名つき）。メールは <see cref="RegistrationMailItems"/>（集約の送信待ち）へ積み、<see cref="BusinessMailAggregation"/> が1通にまとめて送る。
    /// </summary>
    /// <summary>題名に付けるイベント名（「」つき・制御文字を除き80字まで）。ほかの通知の題名と同じ形にそろえる。</summary>
    public static string QuotedTitle(string eventTitle)
    {
        var t = BusinessMailOutbox.Clean(eventTitle);
        if (t.Length > 80) t = t[..80];
        return "「" + t + "」";
    }

    public static async Task AddSimpleAsync(ApplicationDbContext db, Microsoft.AspNetCore.DataProtection.IDataProtector protector, SessionEvent e, string kind, string operationId, string? operationRecordId, string userId, DateTimeOffset nowAt, string? excludeSessionHash, CancellationToken ct)
    {
        var now = nowAt.ToUnixTimeSeconds(); // 受信箱・Pushは秒。メールの送信待ちは操作の順序を保つため、ミリ秒のまま渡す。
        var eventTitle = e.Title;
        var title = BusinessMailOutbox.Clean(eventTitle);
        if (title.Length > 80) title = title[..80];
        var head = kind switch
        {
            SpectatorConfirmedKind => "「" + title + "」の観覧が確定しました",
            SpectatorWaitingKind => "「" + title + "」のキャンセル待ちを受け付けました",
            SpectatorReleasedKind => "「" + title + "」の観覧を取り消しました",
            ReleaseRequestedKind => "「" + title + "」の参加の取り消しを申請しました。管理者の承認をお待ちください",
            _ => throw new InvalidOperationException("kind")
        };
        await InboxNotifications.AddAsync(db, kind, operationId, [userId], head, head, now, ct);
        await NoticeDeliveryPlanner.AdmitAsync(db, SettingKind, kind, operationId, [userId], now, excludeSessionHash, ct);
        // メール：集約の対象（QNT32〜35）。送信待ちへ積み、同じイベント・本人の送信待ちと1通にまとめて送る。メールをオフにしている人へは、送る時点で取り消す。
        await RegistrationMailItems.AddAsync(db, protector, e, kind, operationId, operationRecordId, userId, nowAt, ct);
    }

    /// <summary>
    /// 管理者による代理の回答更新（Notion 9。QNT14：すべての通知を受信箱へ）：本人の受信箱へ1通と、Push（設定は参加の確定・解除と同じ <see cref="SettingKind"/>）。メールは別に積む（<see cref="BusinessMailOutbox"/>）。
    /// 本文は固定の1行（イベント名・変更者の表示名つき。メールと同じ範囲）。回答の値・理由は載せない。操作したのは管理者なので、本人の端末は除かない。
    /// </summary>
    public static async Task AddProxyAnswersAsync(ApplicationDbContext db, string eventTitle, string actorName, string operationId, string userId, long now, CancellationToken ct)
    {
        var title = BusinessMailOutbox.Clean(eventTitle);
        if (title.Length > 80) title = title[..80];
        var head = "「" + title + "」の設問への回答が、管理者（" + BusinessMailOutbox.Clean(actorName) + "）により更新されました";
        await InboxNotifications.AddAsync(db, ProxyAnswersKind, operationId, [userId], head, head, now, ct);
        await NoticeDeliveryPlanner.AdmitAsync(db, SettingKind, ProxyAnswersKind, operationId, [userId], now, null, ct);
    }

    public static async Task AddAsync(ApplicationDbContext db, string eventId, string eventTitle, bool released, string operationId, string userId, IReadOnlyCollection<string> slotIds, long now, string? excludeSessionHash, CancellationToken ct)
    {
        var (lines, more) = await BusinessMailOutbox.SongLinesAsync(db, eventId, slotIds, ct);
        var title = BusinessMailOutbox.Clean(eventTitle);
        if (title.Length > 80) title = title[..80];
        var head = released ? "「" + title + "」の参加が解除されました" : "「" + title + "」の参加が確定しました";
        var body = lines is { Length: > 0 } ? string.Join("\n", lines) + (more > 0 ? "\nほか" + more + "曲" : "") : head;
        var kind = released ? ReleasedKind : ConfirmedKind;
        await InboxNotifications.AddAsync(db, kind, operationId, [userId], head, body, now, ct);
        await NoticeDeliveryPlanner.AdmitAsync(db, SettingKind, kind, operationId, [userId], now, excludeSessionHash, ct);
    }
}
