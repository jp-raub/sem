#pragma warning disable EF1002 // 表名・利用者IDは検査用の固定値
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// 観覧の確定・キャンセル待ち・観覧の取り消し・参加の取り消し申請の受付のメール（RegistrationMailItems。QNT32〜35）の検査：5分待って1通、最後の操作から延びて最初から10分が上限、
/// 観覧の確定→取り消しは打ち消し合って送らない、BusinessNotifications の登録・解除と同じグループは1通（二重に送らない・抜けない）、メールをオフにした人へは送らない、
/// アカウントの消去が止まらない、2回呼んでも増えない。合成データ・偽の送信器だけ。
/// </summary>
static class ItemMailChecks
{
    public static async Task RunAsync()
    {
        await SingleAsync();
        await NetAsync();
        await FoldAsync();
        await DueAsync();
        await MailOffAsync();
        await ErasureAsync();
    }

    static IDataProtector Protector(Env e) => e.Provider.GetRequiredService<IDataProtectionProvider>().CreateProtector(BusinessMailOutbox.ProtectorPurpose);
    static string To(U u) => u.Id[2..] + "@example.invalid";

    static async Task Item(Env e, U user, string kind)
    {
        e.Clock.Advance(TimeSpan.FromMilliseconds(1)); // 同時刻の操作は順序が定まらないので1ミリ秒ずつ進める
        await e.Db(async d =>
        {
            var ev = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == Env.EventId);
            await RegistrationNotices.AddSimpleAsync(d, Protector(e), ev, kind, "it-" + Guid.NewGuid().ToString("N"), null, user.Id, e.Clock.Now, null, CancellationToken.None);
            await d.SaveChangesAsync();
        });
    }

    static Task<List<RegistrationMailItem>> Items(Env e, U u) => e.Db(d => d.RegistrationMailItems.AsNoTracking().Where(x => x.UserId == u.Id).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync());
    static Task Run(NotificationWorker w) => w.RunOnceAsync(CancellationToken.None);

    static async Task SingleAsync()
    {
        await using var e = await Env.StartAsync();
        var u = await e.SeedUser("im-a"); var t0 = e.Clock.Unix;
        var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
        await Item(e, u, RegistrationMailItems.SpectatorConfirmed);
        e.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(t0 + 299); await Run(w);
        Check(mail.Count == 0, "観覧の確定：5分たつ前は送らない");
        e.Clock.Advance(TimeSpan.FromSeconds(2)); await Run(w);
        Check(mail.Count == 1 && mail.Calls.Single().To == To(u) && mail.Calls.Single().Subject.Contains("観覧が確定しました") && mail.Calls.Single().Body.Contains("合成イベント") && !mail.Calls.Single().Body.Contains("http"), "5分後に1通（件名・本文にイベント名。URLなし）");
        var rows = await Items(e, u);
        Check(rows.Count == 1 && rows[0].Status == "Sent" && rows[0].SentAt is not null && rows[0].Claim is null, "送った行は Sent");
        await Run(w); await Run(w);
        Check(mail.Count == 1, "もう一度回しても増えない");
        Check(!await e.Db(d => d.NoticeDeliveries.AnyAsync(x => x.UserId == u.Id && x.Channel == "Mail")), "配信キュー（NoticeDeliveries）にはメールの行を作らない（二重に送らない）");
    }

    static async Task NetAsync()
    {
        await using var e = await Env.StartAsync();
        var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
        var u1 = await e.SeedUser("im-n1"); var u2 = await e.SeedUser("im-n2"); var u3 = await e.SeedUser("im-n3"); var u4 = await e.SeedUser("im-n4");
        await Item(e, u1, RegistrationMailItems.SpectatorConfirmed); await Item(e, u1, RegistrationMailItems.SpectatorReleased);   // 確定→取り消し：元に戻った
        await Item(e, u2, RegistrationMailItems.SpectatorReleased); await Item(e, u2, RegistrationMailItems.SpectatorConfirmed);   // 取り消し→確定：元に戻った
        await Item(e, u3, RegistrationMailItems.SpectatorWaiting); await Item(e, u3, RegistrationMailItems.SpectatorConfirmed);    // キャンセル待ち→確定：最後の状態だけ
        await Item(e, u4, RegistrationMailItems.SpectatorConfirmed); await Item(e, u4, RegistrationMailItems.ReleaseRequested); await Item(e, u4, RegistrationMailItems.ReleaseRequested); // 申請は最後の1件
        e.Clock.Advance(TimeSpan.FromMinutes(6)); await Run(w);
        Check(mail.Calls.Count(c => c.To == To(u1)) == 0 && (await Items(e, u1)).All(r => r.Status == "Cancelled"), "確定→取り消しは打ち消し合い、送らない");
        Check(mail.Calls.Count(c => c.To == To(u2)) == 0 && (await Items(e, u2)).All(r => r.Status == "Cancelled"), "取り消し→確定も打ち消し合い、送らない");
        var m3 = mail.Calls.Where(c => c.To == To(u3)).ToList();
        Check(m3.Count == 1 && m3[0].Subject.Contains("観覧が確定しました") && (await Items(e, u3)).Count(r => r.Status == "Sent") == 1, "キャンセル待ち→確定は、最後の状態（確定）の1通だけ");
        var m4 = mail.Calls.Where(c => c.To == To(u4)).ToList();
        Check(m4.Count == 1 && (await Items(e, u4)).Count(r => r.Status == "Sent") == 1 && (await Items(e, u4)).Count(r => r.Status == "Cancelled" && r.Error == "Merged") == 2, "観覧の確定と取り消し申請の受付（2回）は1通にまとまる");
        Check(m4[0].Subject.Contains("申し込み内容の変更のお知らせ") && m4[0].Body.Contains("観覧が確定しました") && m4[0].Body.Contains("参加の取り消し"), "1通に両方の要点がある");
    }

    static async Task FoldAsync()
    {
        await using var e = await Env.StartAsync();
        var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
        var u1 = await e.SeedUser("im-f1"); var u2 = await e.SeedUser("im-f2");
        // 参加の登録（BusinessNotifications）と観覧の確定・取り消し申請の受付：1通（登録が残す1通。末尾に要点）。
        var reg = await BusinessMailAggregationChecks.Op(e, u1, "Register", ["s1"]);
        await Item(e, u1, RegistrationMailItems.SpectatorConfirmed); await Item(e, u1, RegistrationMailItems.ReleaseRequested);
        // 解除と観覧の確定・登録：1通。
        var rel = await BusinessMailAggregationChecks.Op(e, u2, "Release", ["s1"]); var reg2 = await BusinessMailAggregationChecks.Op(e, u2, "Register", ["s2"]);
        await Item(e, u2, RegistrationMailItems.SpectatorWaiting);
        e.Clock.Advance(TimeSpan.FromMinutes(6)); await Run(w);
        var m1 = mail.Calls.Where(c => c.To == To(u1)).ToList();
        Check(m1.Count == 1 && m1[0].Subject.Contains("申し込み内容の変更のお知らせ") && m1[0].Body.Contains("演奏登録を受け付けました") && m1[0].Body.Contains("観覧が確定しました") && m1[0].Body.Contains("参加の取り消しを申請しました"), "登録＋観覧の確定＋取り消し申請の受付は、1通（件名は「申し込み内容の変更のお知らせ」。本文で登録・観覧・申請を並べる）");
        Check((await e.Db(d => d.BusinessNotifications.AsNoTracking().SingleAsync(x => x.Id == reg))).Status == "Sent" && (await Items(e, u1)).All(r => r.Status == "Cancelled" && r.Error == "Merged"), "登録の行だけ Sent、観覧・申請の行は Merged で取り消し（二重に送らない・抜けない）");
        var m2 = mail.Calls.Where(c => c.To == To(u2)).ToList();
        Check(m2.Count == 1 && m2[0].Body.Contains("演奏登録を解除しました") && m2[0].Body.Contains("キャンセル待ち"), "解除＋登録＋キャンセル待ちも1通（解除とキャンセル待ちの要点が末尾）");
        var allBn = await e.Db(d => d.BusinessNotifications.AsNoTracking().Where(x => x.UserId == u2.Id).ToListAsync());
        Check(allBn.Count(x => x.Status == "Sent") == 1 && allBn.Count(x => x.Status == "Cancelled") == 1 && (await Items(e, u2)).Single().Status == "Cancelled", "送った行は1つだけ、ほかは取り消し");
        await Run(w); await Run(w);
        Check(mail.Count == 2, "もう一度回しても増えない（2人で計2通）");
    }

    static async Task DueAsync()
    {
        await using var e = await Env.StartAsync();
        var u = await e.SeedUser("im-d"); var t0 = e.Clock.Unix;
        await Item(e, u, RegistrationMailItems.SpectatorConfirmed);
        Check((await Items(e, u))[0].Due == t0 + 300 + 0, "最初の操作の送信予定は5分後（1ミリ秒分は秒に出ない）");
        e.Clock.Advance(TimeSpan.FromSeconds(200)); await Item(e, u, RegistrationMailItems.ReleaseRequested);
        var rows = await Items(e, u);
        Check(rows.All(r => r.Due == t0 + 500), "続けて操作すると最後の操作から5分へ延びる（送信待ちの行すべて）");
        e.Clock.Advance(TimeSpan.FromSeconds(200)); await Item(e, u, RegistrationMailItems.SpectatorReleased);
        Check((await Items(e, u)).All(r => r.Due == t0 + 600), "最初の操作から10分を上限にする");
        // BusinessNotifications の送信待ちとも同じ予定へ揃う。
        var u2 = await e.SeedUser("im-d2"); var t1 = e.Clock.Unix;
        var reg = await BusinessMailAggregationChecks.Op(e, u2, "Register", ["s1"]);
        e.Clock.Advance(TimeSpan.FromSeconds(100)); await Item(e, u2, RegistrationMailItems.SpectatorConfirmed);
        Check((await e.Db(d => d.BusinessNotifications.AsNoTracking().SingleAsync(x => x.Id == reg))).Due == t1 + 400 && (await Items(e, u2))[0].Due == t1 + 400, "登録の送信待ちと観覧の送信待ちが同じ予定に揃う");
    }

    static async Task MailOffAsync()
    {
        await using var e = await Env.StartAsync();
        var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
        var u = await e.SeedUser("im-o"); await e.AddDevice(u, "im-o-dev");
        await e.Db(async d => { d.UserNotificationKindSettings.Add(new UserNotificationKindSetting { UserId = u.Id, Kind = "registration", MailEnabled = false, PushEnabled = true, Version = 1, ChangedAt = 1 }); await d.SaveChangesAsync(); });
        await Item(e, u, RegistrationMailItems.SpectatorConfirmed);
        e.Clock.Advance(TimeSpan.FromMinutes(6)); await Run(w);
        var rows = await Items(e, u);
        Check(mail.Count == 0 && rows.Single() is { Status: "Cancelled", Error: "MailOff" }, "メールをオフにしている人（端末あり）へは送らない（送る時点の設定）");
    }

    static async Task ErasureAsync()
    {
        await using var e = await Env.StartAsync();
        var u = await e.SeedUser("im-e");
        await Item(e, u, RegistrationMailItems.SpectatorConfirmed); await Item(e, u, RegistrationMailItems.ReleaseRequested);
        Check((await Items(e, u)).Count == 2, "（準備）送信待ちが残っている");
        // アカウントの消去（AccountErasure の実行順のSQL）が、送信待ちの外部キー（Restrict）で止まらず、本人の行が消える。
        var ok = true;
        try
        {
            await e.Db(async d =>
            {
                foreach (var s in AccountErasure.Statements(u.Id))
                    await d.Database.ExecuteSqlRawAsync(s.Sql, s.Parameters.Select(p => new SqliteParameter(p.Name, p.Value)).ToArray());
            });
        }
        catch (Exception ex) when (ex is DbUpdateException or SqliteException) { ok = false; }
        Check(ok && (await Items(e, u)).Count == 0, "送信待ちが残る人のアカウント消去が止まらず、その行も消える");
    }
}
