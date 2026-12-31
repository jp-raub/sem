using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication.Mail;
using Sem.Web.Runtime;
using static Checks;

/// <summary>
/// アカウント削除の完了メール（QNT21）の検査：宛先・表示名は暗号化して保存（平文を含まない）、送信できたら行ごと消す、SMTP未設定・一時失敗は残して再試行、
/// 7日の期限で送らずに消す、復号できない行は消す、本文に復旧キー・メールアドレスを書かない。合成DB・FakeClock・偽の送信器だけ。
/// </summary>
static class AccountDeletionMailChecks
{
    const string To = "gone@example.invalid", Name = "削除した人";

    public static async Task RunAsync()
    {
        await SentAsync();
        await RetryAndExpireAsync();
        await UnreadableAsync();
    }

    static Task Stash(Env e, string requestId) => e.Db(async d =>
    {
        d.AccountDeletionMails.Add(AccountDeletionMailer.Stash(e.Provider.GetRequiredService<IDataProtectionProvider>(), requestId, To, Name, e.Clock.Unix));
        await d.SaveChangesAsync();
    });

    static async Task SentAsync()
    {
        await using var e = await Env.StartAsync();
        await Stash(e, "r1");
        var row = await e.Db(d => d.AccountDeletionMails.AsNoTracking().SingleAsync());
        Check(!row.ProtectedPayload.Contains(To) && !row.ProtectedPayload.Contains(Name) && row.Expires - row.Due == 7 * 24 * 3600, "宛先・表示名は暗号化して保存し、期限は7日");
        var mail = new FakeMailSender();
        var worker = e.NewWorker(null, mail);
        await worker.RunOnceAsync(CancellationToken.None);
        Check(mail.Count == 1 && mail.Calls.Single().To == To && mail.Calls.Single().Subject == "SEM アカウントの削除が完了しました", "完了メールを本人のアドレスへ1通送る");
        var body = mail.Calls.Single().Body;
        Check(body.Contains(Name) && !body.Contains("SEM-") && !body.Contains("http") && !body.Contains("@"), "本文に復旧キー・URL・アドレスを書かない");
        Check(await e.Db(d => d.AccountDeletionMails.CountAsync()) == 0, "送信できたら行ごと消す（暗号化した宛先を残さない）");
        await worker.RunOnceAsync(CancellationToken.None);
        Check(mail.Count == 1, "再実行しても増えない");
    }

    static async Task RetryAndExpireAsync()
    {
        await using var e = await Env.StartAsync();
        await Stash(e, "r2");
        var mail = new FakeMailSender { Behavior = _ => EmailSendOutcome.NotConfigured };
        var worker = e.NewWorker(null, mail);
        await worker.RunOnceAsync(CancellationToken.None);
        var row = await e.Db(d => d.AccountDeletionMails.AsNoTracking().SingleAsync());
        Check(row.Status == "Pending" && row.Attempts == 0 && row.Due > e.Clock.Unix, "SMTP未設定は試行を消費せず、成功にもせず残して後で再試行する");
        mail.Behavior = _ => EmailSendOutcome.TransientFailure;
        e.Clock.Advance(TimeSpan.FromMinutes(2));
        await worker.RunOnceAsync(CancellationToken.None);
        row = await e.Db(d => d.AccountDeletionMails.AsNoTracking().SingleAsync());
        Check(row.Status == "Pending" && row.Attempts == 1, "一時失敗は残して再試行する");
        mail.Behavior = _ => EmailSendOutcome.Accepted;
        e.Clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
        var before = mail.Count;
        await worker.RunOnceAsync(CancellationToken.None);
        Check(mail.Count == before && await e.Db(d => d.AccountDeletionMails.CountAsync()) == 0, "7日を過ぎたら送らずに消す");
    }

    static async Task UnreadableAsync()
    {
        await using var e = await Env.StartAsync();
        await e.Db(async d =>
        {
            d.AccountDeletionMails.Add(new AccountDeletionMail { RequestId = "r3", ProtectedPayload = "CfDJ8-not-a-valid-payload", Status = "Pending", Due = e.Clock.Unix, Expires = e.Clock.Unix + 1000 });
            await d.SaveChangesAsync();
        });
        var mail = new FakeMailSender();
        await e.NewWorker(null, mail).RunOnceAsync(CancellationToken.None);
        Check(mail.Count == 0 && await e.Db(d => d.AccountDeletionMails.CountAsync()) == 0, "復号できない行は送らずに消す");
    }
}
