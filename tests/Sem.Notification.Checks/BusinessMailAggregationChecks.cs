#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// 申込み・解除メールの集約（QNT32〜35）の検査：送信予定（最後の操作から5分・最初から10分が上限）、枠ごとの正味（最後の状態だけ。打ち消し合えば送らない）、
/// グループ（本人／代理）・利用者の分離、回答の更新は最後の1件だけ、登録と解除が両方残れば2通、2回呼んでも結果は同じ。合成データ・偽の送信器だけ。
/// </summary>
static class BusinessMailAggregationChecks
{
    public static async Task RunAsync()
    {
        await DueAsync();
        await NetAsync();
        await GroupsAsync();
    }

    static IDataProtector Protector(Env e) => e.Provider.GetRequiredService<IDataProtectionProvider>().CreateProtector(BusinessMailOutbox.ProtectorPurpose);

    static async Task<string> Op(Env e, U user, string kind, string[] slots, string? proxyBy = null)
    {
        e.Clock.Advance(TimeSpan.FromMilliseconds(1)); // 同時刻の操作は順序が定まらないので1ミリ秒ずつ進める
        var id = (kind == "Release" ? "rel:" : kind == "Answers" ? "ans:" : "reg:") + Guid.NewGuid().ToString("N");
        await e.Db(async d =>
        {
            d.RegistrationOperations.Add(new RegistrationOperation
            {
                Id = id, EventId = Env.EventId, ActorId = kind == "Register" && proxyBy is null ? user.Id : e.Admin.Id, SubjectId = user.Id, PhaseId = Env.EventId + ":view", Kind = kind, Reason = kind == "Release" ? "合成の理由" : "",
                At = ProfileQrService.Format(e.Clock.Now), RequestHash = "h", ResultJson = "[]"
            });
            await d.SaveChangesAsync();
            var ev = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == Env.EventId);
            Check(await BusinessMailOutbox.AddAsync(d, Protector(e), ev, kind, id, user.Id, kind == "Release" ? "合成の理由" : proxyBy is null ? "" : "代理の理由", e.Clock.Now, CancellationToken.None, proxyBy: proxyBy, slotIds: slots.Length == 0 ? null : slots), "（前提）通知を積めた");
            await d.SaveChangesAsync();
        });
        return id;
    }

    static Task<BusinessNotification> Row(Env e, string id) => e.Db(d => d.BusinessNotifications.AsNoTracking().SingleAsync(x => x.Id == id));
    static Task Run(NotificationWorker w) => w.RunOnceAsync(CancellationToken.None);

    static async Task DueAsync()
    {
        await using var e = await Env.StartAsync();
        var u = await e.SeedUser("ag-due"); var t0 = e.Clock.Unix;
        var a = await Op(e, u, "Register", ["s1"]);
        Check((await Row(e, a)).Due == t0 + 300, "最初の操作の送信予定は5分後");
        e.Clock.Advance(TimeSpan.FromSeconds(200));
        var b = await Op(e, u, "Register", ["s2"]);
        Check((await Row(e, a)).Due == t0 + 500 && (await Row(e, b)).Due == t0 + 500, "続けて操作すると、最後の操作から5分へ延びる（送信待ちの行すべて）");
        e.Clock.Advance(TimeSpan.FromSeconds(200));
        var c = await Op(e, u, "Register", ["s3"]);
        Check((await Row(e, a)).Due == t0 + 600 && (await Row(e, b)).Due == t0 + 600 && (await Row(e, c)).Due == t0 + 600, "最初の操作から10分を上限にする");
        var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
        e.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(t0 + 599); await Run(w);
        Check(mail.Count == 0, "予定の前は送らない");
        e.Clock.Advance(TimeSpan.FromSeconds(1)); await Run(w);
        Check(mail.Count == 1, "3件の操作が1通にまとまる");
        var rows = await e.Db(d => d.BusinessNotifications.AsNoTracking().OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync());
        Check(rows.Count(x => x.Status == "Sent") == 1 && rows.Count(x => x.Status == "Cancelled" && x.Error == "Merged") == 2, "残すのは最後の1行、ほかはまとめた印（Merged）で取り消す");
        var sent = rows.Single(x => x.Status == "Sent");
        Check(sent.Id == c && BusinessMailOutbox.Open(Protector(e), sent.ProtectedPayload) is { SlotIds: ["s1", "s2", "s3"] }, "残した行の本文は3つの枠を載せる");
        await Run(w); await Run(w);
        Check(mail.Count == 1, "もう一度回しても増えない");
    }

    static async Task NetAsync()
    {
        await using var e = await Env.StartAsync();
        var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
        // 登録A・B → Aを解除：Bの登録だけ。
        var u1 = await e.SeedUser("ag-n1");
        var r1 = await Op(e, u1, "Register", ["A", "B"]); var l1 = await Op(e, u1, "Release", ["A"]);
        // 登録A → 解除A：打ち消し合う。
        var u2 = await e.SeedUser("ag-n2");
        var r2 = await Op(e, u2, "Register", ["A"]); var l2 = await Op(e, u2, "Release", ["A"]);
        // 解除X → 登録Y：解除と登録が両方残る（2通）。
        var u3 = await e.SeedUser("ag-n3");
        var l3 = await Op(e, u3, "Release", ["X"]); var r3 = await Op(e, u3, "Register", ["Y"]);
        // 解除A → 登録A：元に戻った。
        var u4 = await e.SeedUser("ag-n4");
        var l4 = await Op(e, u4, "Release", ["A"]); var r4 = await Op(e, u4, "Register", ["A"]);
        e.Clock.Advance(TimeSpan.FromMinutes(6)); await Run(w);
        string To(U u) => u.Id[2..] + "@example.invalid";
        Check(mail.Calls.Count(c => c.To == To(u1)) == 1 && (await Row(e, r1)).Status == "Sent" && (await Row(e, l1)).Status == "Cancelled", "登録A・B→Aを解除：登録の1通だけ（解除は載せない）");
        Check(BusinessMailOutbox.Open(Protector(e), (await Row(e, r1)).ProtectedPayload) is { SlotIds: ["B"] }, "本文はBだけ");
        Check(mail.Calls.Count(c => c.To == To(u2)) == 0 && (await Row(e, r2)).Status == "Cancelled" && (await Row(e, l2)).Status == "Cancelled", "登録→解除は打ち消し合い、送らない");
        Check(mail.Calls.Count(c => c.To == To(u3)) == 2 && (await Row(e, l3)).Status == "Sent" && (await Row(e, r3)).Status == "Sent", "解除と登録が両方残れば2通");
        Check(mail.Calls.Count(c => c.To == To(u4)) == 0 && (await Row(e, l4)).Status == "Cancelled" && (await Row(e, r4)).Status == "Cancelled", "解除→登録も打ち消し合い、送らない");
    }

    static async Task GroupsAsync()
    {
        await using var e = await Env.StartAsync();
        var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
        var ua = await e.SeedUser("ag-g1"); var ub = await e.SeedUser("ag-g2"); var uc = await e.SeedUser("ag-g3");
        // 本人の登録と代理の登録は別グループ（まとめない）。
        await Op(e, ua, "Register", ["A"]); await Op(e, ua, "Register", ["B"], proxyBy: "合成 代理管理者");
        // 別の利用者はまとめない。
        await Op(e, ub, "Register", ["A"]); await Op(e, uc, "Register", ["A"]);
        // 回答の更新（代理）：3件のうち最後の1件だけ。
        var a1 = await Op(e, ub, "Answers", [], proxyBy: "合成 代理管理者"); var a2 = await Op(e, ub, "Answers", [], proxyBy: "合成 代理管理者"); var a3 = await Op(e, ub, "Answers", [], proxyBy: "合成 代理管理者");
        e.Clock.Advance(TimeSpan.FromMinutes(6)); await Run(w);
        string To(U u) => u.Id[2..] + "@example.invalid";
        Check(mail.Calls.Count(c => c.To == To(ua)) == 2, "本人の登録と代理の登録は2通（別グループ）");
        Check(mail.Calls.Count(c => c.To == To(uc)) == 1 && mail.Calls.Count(c => c.To == To(ub)) == 2, "別の利用者はまとめない。回答の更新は最後の1件だけ（登録1通＋回答1通）");
        Check((await Row(e, a1)).Status == "Cancelled" && (await Row(e, a2)).Status == "Cancelled" && (await Row(e, a3)).Status == "Sent", "回答の更新は古い2件を取り消し、最後の1件を送る");
    }
}
