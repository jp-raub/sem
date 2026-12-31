using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// アカウント保護の完了通知（パスキーの追加・削除、メールアドレスの変更。QNT14）を受信箱とPushへ出す検査：
/// 受信箱に固定文が1通・Pushの配信行は端末ありかつ設定がオフでない本人だけ・メールの配信行は作らない（メールは認証サービスが送る）・
/// 同じ操作の再呼び出しで増えない・Push送信まで進む・設定をオフにしたら出さない・未知の種類は拒否。合成データ・一時SQLiteだけ。
/// </summary>
static class AccountSecurityNoticeChecks
{
    public static async Task RunAsync()
    {
        await using var e = await Env.StartAsync();
        var notifier = new AccountSecurityNotifier(e.Provider.GetRequiredService<IServiceScopeFactory>(), e.Clock);
        var u = await e.SeedUser("sa"); await e.AddDevice(u, "nsa");
        var off = await e.SeedUser("sb"); await e.AddDevice(off, "nsb");
        var noDevice = await e.SeedUser("sc");
        await e.Db(async d =>
        {
            d.UserNotificationKindSettings.Add(new UserNotificationKindSetting { UserId = off.Id, Kind = "passkey-added", MailEnabled = true, PushEnabled = false, LeadMinutes = null, Version = 1, ChangedAt = 1 });
            await d.SaveChangesAsync();
        });

        foreach (var kind in AccountSecurityNoticeKinds.All) Check(NotificationKindRules.Find(kind) is { MailForced: true, Category: NotificationCategory.Account }, "種類の設定に載る・メールは強制：" + kind);

        await notifier.NotifyAsync(u.Id, AccountSecurityNoticeKinds.PasskeyAdded, "op-1", CancellationToken.None);
        await notifier.NotifyAsync(u.Id, AccountSecurityNoticeKinds.PasskeyAdded, "op-1", CancellationToken.None); // 再呼び出し
        await notifier.NotifyAsync(off.Id, AccountSecurityNoticeKinds.PasskeyAdded, "op-2", CancellationToken.None);
        await notifier.NotifyAsync(noDevice.Id, AccountSecurityNoticeKinds.PasskeyAdded, "op-3", CancellationToken.None);
        await notifier.NotifyAsync(u.Id, AccountSecurityNoticeKinds.PasskeyDeleted, "op-4", CancellationToken.None);
        await notifier.NotifyAsync(u.Id, AccountSecurityNoticeKinds.EmailChanged, "op-5", CancellationToken.None);

        var messages = await e.Db(d => d.Messages.AsNoTracking().Where(m => m.Id.StartsWith("ntf:")).ToListAsync());
        Check(messages.Count == 5 && messages.Count(m => m.UserId == u.Id) == 3 && messages.Count(m => m.UserId == off.Id) == 1 && messages.Count(m => m.UserId == noDevice.Id) == 1, "受信箱は本人ごとに通知の数だけ（再呼び出しでは増えない）");
        Check(messages.All(m => !m.Body.Contains('@') && !m.Body.Contains("http") && m.Title.Length > 0), "文面は固定文で、メール・リンクを含まない");
        Check(messages.Any(m => m.Title == "パスキーが追加されました") && messages.Any(m => m.Title == "パスキーが削除されました") && messages.Any(m => m.Title == "メールアドレスが変更されました"), "3種類の件名");

        var rows = await e.Db(d => d.NoticeDeliveries.AsNoTracking().ToListAsync());
        Check(rows.All(r => r.Channel == "Push"), "メールの配信行は作らない（メールは認証サービスが直接送る）");
        Check(rows.Count == 3 && rows.Count(r => r.UserId == u.Id && r.Kind == "passkey-added") == 1 && rows.Count(r => r.UserId == u.Id && r.Kind == "passkey-deleted") == 1 && rows.Count(r => r.UserId == u.Id && r.Kind == "email-changed") == 1, "Pushの配信行は端末ありの本人の3通だけ（設定オフ・端末なしは作らない）");

        var worker = e.NewWorker();
        await worker.RunOnceAsync(CancellationToken.None);
        var after = await e.Db(d => d.NoticeDeliveries.AsNoTracking().ToListAsync());
        Check(after.All(r => r.Status == "Sent") && e.Sender.Count == 3, "Pushまで送られる");

        var threw = false;
        try { await notifier.NotifyAsync(u.Id, "registration", "op-x", CancellationToken.None); } catch (ArgumentException) { threw = true; }
        Check(threw, "未知の種類は拒否");
    }
}
