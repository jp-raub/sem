using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;
using static EntryChecks;
using static ReleaseChecks;

/// <summary>
/// 操作→受信箱→メールの「通し」の検査。実HTTP経路で操作し、そのあとに製品の <see cref="NotificationWorker"/> を1回回して、
/// 偽の送信器へ実際に1通届くことまで確かめる。積む側（BusinessMailChecks）と送る側（Sem.Notification.Checks）を別々に見るだけだと、
/// 「積んだが保存していない」（観覧・取り消し申請の受付メールが送られなかった不具合）のような継ぎ目の欠けを見逃すため。合成データ・偽の送信器だけ。
/// </summary>
static class DeliveryThroughChecks
{
    sealed class MailSink : ISemEmailSender
    {
        public readonly ConcurrentQueue<(string To, string Subject, string Body)> Calls = new();
        public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken ct) { Calls.Enqueue((mail.Recipient, mail.Subject, mail.TextBody)); return Task.FromResult(EmailSendOutcome.Accepted); }
    }

    sealed class PushSink : IPushSender
    {
        public Task<PushSendResult> SendAsync(PushTarget target, CancellationToken ct) => Task.FromResult(new PushSendResult(PushSendOutcome.Accepted));
    }

    static string Mail(Seed s) => $"event-admin-{s.Tag}@example.invalid";

    /// <summary>集約の待ち（5分・最大10分）を過ぎるまで時計を進め、ワーカーを1回回す。</summary>
    static async Task Flush(Harness h, NotificationWorker w)
    {
        h.Clock.Advance(TimeSpan.FromMinutes(11));
        await w.RunOnceAsync(CancellationToken.None);
    }

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync(o => { o.SelfReleaseUserPermitLimit = 100000; o.IpPermitLimit = 100000; });
        Unlimit(h);
        var sink = new MailSink();
        var worker = new NotificationWorker(h.App.Services.GetRequiredService<IServiceScopeFactory>(), h.Clock, new PushSink(), sink);
        var admin = await h.SeedUser("dtadm", "合成 全体管理者", admin: true);
        var reg = await h.SeedUser("dtreg", "合成 登録者"); var spec = await h.SeedUser("dtspec", "合成 観覧者"); var prox = await h.SeedUser("dtprox", "合成 代理の対象");
        const string E = "dt1";
        await SeedEvent(h, E, active: "cu", songs: 3, slotDefs: ["gt"]);
        await SelfReleaseChecks.Allow(h, E);
        var (a, _) = await h.Login(admin); var (r, _) = await h.Login(reg); var (s, _) = await h.Login(spec);
        foreach (var x in new[] { a, r, s }) await x.Csrf();
        var title = "合成の登録 " + E;

        // 演奏登録 → 参加が確定したメールが、登録者だけへ1通
        Check((await Reg(r, E, "cu", [Sl(E, "s1", "gt")])).Code == 200, "（通し）演奏登録が成功する");
        await Flush(h, worker);
        var calls = sink.Calls.ToArray();
        Check(calls.Length == 1 && calls[0].To == Mail(reg) && calls[0].Body.Contains(title), "（通し）演奏登録：登録者へ確定のメールが実際に1通送られる");
        Check(await h.Db(d => d.Messages.AsNoTracking().CountAsync(x => x.UserId == reg.Id)) == 1, "（通し）演奏登録：受信箱にも1通");

        // 観覧の申込み（本人）→ 観覧が確定したメール
        Check((await SpectatorChecks.Spec(s, E, "cu")).Code == 200, "（通し）観覧の申込みが成功する");
        await Flush(h, worker);
        calls = sink.Calls.ToArray();
        Check(calls.Length == 2 && calls[1].To == Mail(spec) && calls[1].Subject.Contains("観覧が確定しました"), "（通し）観覧の申込み：観覧者へ確定のメールが実際に1通送られる");

        // 管理者による代理の観覧の申込み → 対象者へ
        var pr = await a.Post($"/api/ui/events/{E}/proxy/spectators", new Dictionary<string, object?> { ["operationId"] = Op(), ["subjectId"] = prox.Id, ["phaseId"] = E + ":cu", ["reason"] = "合成の理由です" });
        Check(pr.Code == 200, "（通し）代理の観覧の申込みが成功する");
        await Flush(h, worker);
        calls = sink.Calls.ToArray();
        Check(calls.Length == 3 && calls[2].To == Mail(prox) && calls[2].Subject.Contains("観覧が確定しました"), "（通し）代理の観覧：対象者へ確定のメールが実際に1通送られる");

        // 本人による取り消しの申請 → 受付のメール
        var rel = await r.Post($"/api/ui/events/{E}/my-releases", new Dictionary<string, object?> { ["operationId"] = Op(), ["phaseId"] = E + ":cu", ["slotIds"] = new[] { Sl(E, "s1", "gt") }, ["spectator"] = false, ["reason"] = "合成の理由です" });
        Check(rel.Code == 200, "（通し）取り消しの申請が成功する");
        await Flush(h, worker);
        calls = sink.Calls.ToArray();
        var mine = calls.Skip(3).Where(c => c.To == Mail(reg)).ToArray();
        Check(mine.Length == 1 && mine[0].Subject.Contains("参加の取り消しを申請しました") && mine[0].Body.Contains(title), "（通し）取り消しの申請：申請者へ受付のメールが実際に1通送られる");
        Check(calls.Skip(3).Count(c => c.To == Mail(admin) && c.Subject.Contains("承認が必要な項目があります")) == 1, "（通し）取り消しの申請：管理者へ「承認が必要な項目があります」が1通");

        // もう一度回しても増えない（二重送信なし）
        var total = sink.Calls.Count; await worker.RunOnceAsync(CancellationToken.None);
        Check(sink.Calls.Count == total, "（通し）続けて回しても増えない");
        Console.WriteLine("操作→受信箱→メールの通し（演奏登録・観覧・代理の観覧・取り消しの申請）の検査: 成功");
    }
}
