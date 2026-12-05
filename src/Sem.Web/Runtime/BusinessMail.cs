using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// 登録・解除メール（本人への連絡。WP25 PR⑩）の outbox。<c>BusinessNotifications</c>（<c>Id</c>＝<c>RegistrationOperation.Id</c> の1:1）を積む経路はここだけ。
/// 呼び出し側（<see cref="EventEntryService"/>／<see cref="EventReleaseService"/>）の BEGIN IMMEDIATE のトランザクション内で、操作記録と同じ <c>SaveChanges</c> に載せる（確定しなければ消える）。
/// 積むのは「実際に状態が変わった本人の登録（Register）・解除（Release）」だけ（冪等な再送・already・全件拒否・観覧の申込み／削除は積まない）。宛先は有効かつメール確認済みの本人だけ。
/// 宛先・イベント名・開催日時・解除理由は Data Protection（<see cref="ProtectorPurpose"/>）で保護した <c>ProtectedPayload</c> にだけ置き、DB列・監査・ログへ平文で出さない。
/// 送信は <c>NotificationWorker</c>（<c>NotificationWorker.Mail.cs</c>）。
/// </summary>
public static class BusinessMailOutbox
{
    public const string ProtectorPurpose = "SEM.BusinessMail.v1", Register = "Register", Release = "Release";

    /// <summary>保護して保存する素材。件名・本文は送信時に固定文言から組み立てる（<see cref="BusinessMailComposer"/>）。</summary>
    public sealed record Payload(int V, string To, string Title, string At, string Reason);

    /// <summary>
    /// 通知を1件、コンテキストへ追加する（保存は呼び出し側の <c>SaveChanges</c>）。宛先が無効・メール未確認・メールなしなら何も積まず false。
    /// </summary>
    public static async Task<bool> AddAsync(ApplicationDbContext db, IDataProtector protector, SessionEvent e, string kind, string operationId, string userId, string reason, DateTimeOffset now, CancellationToken ct)
    {
        var email = await db.Users.AsNoTracking().Where(u => u.Id == userId && u.Enabled && u.EmailConfirmed && u.Email != null).Select(u => u.Email).SingleOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(email) || email.Any(char.IsControl)) return false;
        var payload = new Payload(1, email, Clean(e.Title), e.ScheduledDate, kind == Release ? reason : "");
        db.BusinessNotifications.Add(new BusinessNotification
        {
            Id = operationId, EventId = e.Id, UserId = userId, Kind = kind, CreatedAt = ProfileQrService.Format(now), Due = now.ToUnixTimeSeconds(), Status = "Pending",
            ProtectedPayload = protector.Protect(JsonSerializer.Serialize(payload))
        });
        return true;
    }

    /// <summary>件名へ入るため、制御文字（改行を含む）を空白へ置き換える。</summary>
    public static string Clean(string value) => string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c)).Trim();

    /// <summary>復号。壊れている・形が違うときは null（内容は例外へ出さない）。</summary>
    public static Payload? Open(IDataProtector protector, string protectedPayload)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(protector.Unprotect(protectedPayload));
            return payload is { V: 1 } && !string.IsNullOrWhiteSpace(payload.To) && payload.Title is not null && payload.At is not null && payload.Reason is not null ? payload : null;
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or JsonException or ArgumentException) { return null; }
    }
}

/// <summary>登録・解除メールの文面。固定の日本語文言＋イベント名＋開催日時（日本時間）＋（解除は理由）だけ。氏名・他の利用者・URLは含めない。</summary>
public static class BusinessMailComposer
{
    public const string MessagePurpose = "sem-business-mail";

    public static OutgoingEmail Compose(string notificationId, string kind, BusinessMailOutbox.Payload p)
    {
        var release = kind == BusinessMailOutbox.Release;
        var subject = release ? $"【SEM】演奏登録を解除しました：{p.Title}" : $"【SEM】演奏登録を受け付けました：{p.Title}";
        var body = new StringBuilder();
        body.Append("SEM（Session Event Manager）です。\n\n")
            .Append(release ? "次のイベントの演奏登録が解除されました。\n\n" : "次のイベントへの演奏登録を受け付けました。\n\n")
            .Append("イベント：").Append(p.Title).Append('\n');
        if (When(p.At) is { } when) body.Append("開催日時：").Append(when).Append('\n');
        if (release && p.Reason.Length > 0) body.Append("\n解除の理由：\n").Append(p.Reason).Append('\n');
        body.Append("\n現在の登録状況は SEM のイベントページで確認できます。\nこのメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n");
        return new OutgoingEmail(SemMessageId.For(MessagePurpose, notificationId), p.To, subject, body.ToString());
    }

    static string? When(string at)
    {
        if (EventListReader.Instant(at) is not { } instant) return null;
        var jst = instant.ToOffset(TimeSpan.FromHours(9));
        return jst.ToString("yyyy年M月d日", CultureInfo.InvariantCulture) + "（" + "日月火水木金土"[(int)jst.DayOfWeek] + "）" + jst.ToString("HH:mm", CultureInfo.InvariantCulture) + "（日本時間）";
    }
}
