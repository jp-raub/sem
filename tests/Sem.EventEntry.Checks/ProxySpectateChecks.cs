#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;
using static ReleaseChecks;

/// <summary>
/// 管理者による代理の観覧申込み（POST /api/ui/events/{id}/proxy/spectators。QNT44=B）の検査。実HTTP経路・合成DB・偽の時計。
/// 権限（全体管理者・担当管理者・担当外・一般・未認証）、対象者の条件、冪等、演奏者／申込み済み／キャンセル待ち済み／人数上限／キャンセル待ち、
/// 監査・操作記録、本人宛の受信箱（確定／キャンセル待ちの受付）、既存の管理者による解除で取り消せることを確かめる。
/// </summary>
static class ProxySpectateChecks
{
    const string Reason = "PSREASON-SENTINEL-71b2";
    static string PPath(string id) => $"/api/ui/events/{id}/proxy/spectators";
    static Task<Resp> PSpec(Client c, string e, Seed subject, string phase, string? op = null, string reason = Reason) =>
        c.Post(PPath(e), new Dictionary<string, object?> { ["operationId"] = op ?? Op(), ["subjectId"] = subject.Id, ["phaseId"] = e + ":" + phase, ["reason"] = reason });
    static string Code(Resp r) { try { return r.Json().GetProperty("code").GetString() ?? ""; } catch { return ""; } }

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        Unlimit(h);
        h.App.Services.GetRequiredService<IOptions<EventAdminOptions>>().Value.ProxyRegisterUserPermitLimit = 1_000_000;
        var admin = await h.SeedUser("psadm", "合成 全体管理者", admin: true);
        var mgr = await h.SeedUser("psmgr", "合成 担当管理者"); var other = await h.SeedUser("psother", "合成 別イベントの担当"); var plain = await h.SeedUser("psplain", "合成 一般");
        var sa = await h.SeedUser("pssa", "合成 対象アルファ"); var sb = await h.SeedUser("pssb", "合成 対象ブラボー"); var sc = await h.SeedUser("pssc", "合成 対象チャーリー");
        var perf = await h.SeedUser("psperf", "合成 演奏者"); var disabled = await h.SeedUser("psdis", "合成 停止中");
        await h.Db(async d => { (await d.Users.SingleAsync(u => u.Id == disabled.Id)).Enabled = false; await d.SaveChangesAsync(); });
        const string E = "ps1", EC = "ps-cap", EW = "ps-wait", EO = "ps-other", EH = "ps-hidden";
        await SeedEvent(h, E, active: "c0", admins: mgr);
        await SeedEvent(h, EC, capacity: 1, active: "cu", songs: 3, slotDefs: ["gt"], admins: mgr);
        await SeedEvent(h, EW, capacity: 1, active: "cu", songs: 3, slotDefs: ["gt"], admins: mgr);
        await SeedEvent(h, EO, active: "c0", admins: other);
        await SeedEvent(h, EH, active: "hidden", admins: mgr);
        await h.Db(async d => { await d.SessionEvents.Where(x => x.Id == EW).ExecuteUpdateAsync(u => u.SetProperty(x => x.WaitlistEnabled, true)); });
        var anon = h.NewClient();
        var (a, _) = await h.Login(admin); var (m, _) = await h.Login(mgr); var (o, _) = await h.Login(other); var (g, _) = await h.Login(plain);
        foreach (var x in new[] { a, m, o, g }) await x.Csrf();

        // ---- 認証・権限 ----
        Check((await PSpec(anon, E, sa, "c0")).Code == 401, "未認証は401");
        Check((await PSpec(g, E, sa, "c0")).Code == 404 && (await PSpec(o, E, sa, "c0")).Code == 404 && (await PSpec(m, "no-such-event", sa, "c0")).Code == 404, "一般・担当外・存在しないイベントは同じ404");
        Check(await h.Db(d => d.EventSpectators.CountAsync()) == 0, "拒否では何も書かない");

        // ---- 担当管理者が申し込む（確定）。監査・操作記録・本人の受信箱 ----
        var op1 = Op();
        var r1 = await PSpec(m, E, sa, "c0", op1);
        var keys = string.Join(",", r1.Json().EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Check(r1.Code == 200 && keys == "operationId,subjectId,waitlisted" && !r1.Json().GetProperty("waitlisted").GetBoolean() && !r1.Body.Contains(Reason) && !r1.Body.Contains("合成"), "担当管理者の代理申込みは200（固定キー・理由や名前を返さない）");
        var row = await h.Db(d => d.EventSpectators.AsNoTracking().SingleAsync(x => x.EventId == E && x.UserId == sa.Id));
        Check(row.RegisteredBy == mgr.Id, "観覧者として加わる（登録者＝操作した管理者）");
        var ops = await h.Db(d => d.RegistrationOperations.AsNoTracking().Where(x => x.EventId == E && x.Kind == "Spectate").ToListAsync());
        var audits = await h.Db(d => d.Audits.AsNoTracking().Where(x => x.Action == EventEntryService.ProxySpectatorAction).ToListAsync());
        Check(ops.Count == 1 && ops[0].ActorId == mgr.Id && ops[0].SubjectId == sa.Id && ops[0].Reason == Reason && audits.Count == 1 && audits[0].ActorId == mgr.Id && audits[0].EntityId == E
            && !(audits[0].Detail ?? "").Contains("合成") && !(audits[0].Detail ?? "").Contains(sa.Id), "操作記録（操作者・対象者・理由）と監査（操作者・理由だけ。対象者の名前・IDなし）");
        var inbox = await h.Db(d => d.Messages.AsNoTracking().Where(x => x.UserId == sa.Id).ToListAsync());
        Check(inbox.Count == 1 && inbox[0].Title.Contains("観覧が確定しました"), "本人の受信箱へ「観覧が確定しました」を1通");
        Check(await h.Db(d => d.RegistrationMailItems.AsNoTracking().CountAsync(x => x.EventId == E && x.UserId == sa.Id && x.Kind == "SpectatorConfirmed" && x.Status == "Pending")) == 1, "「観覧が確定しました」のメールの送信待ち（集約の入口）も、同じコミットで1件積まれる");
        // 冪等：同じ操作番号・同じ内容は200で重複しない。別内容は409 operationId。
        var again = await PSpec(m, E, sa, "c0", op1);
        Check(again.Code == 200 && await h.Db(d => d.EventSpectators.CountAsync(x => x.EventId == E)) == 1 && await h.Db(d => d.Messages.CountAsync(x => x.UserId == sa.Id)) == 1, "同じ操作番号の再送は200で、重複して申し込まない・通知しない");
        var diff = await PSpec(m, E, sb, "c0", op1);
        Check(diff.Code == 409 && Code(diff) == "operationId", "同じ操作番号で別の対象者は409 operationId");

        // ---- 規則：申込み済み・演奏者・対象者・フェーズ ----
        Check((await PSpec(m, E, sa, "c0")).Code == 409 && Code(await PSpec(m, E, sa, "c0")) == "already", "観覧申込み済みは409 already");
        await Assign(h, Sl(E, "s1", "gt"), perf, E + ":c0");
        Check(Code(await PSpec(m, E, perf, "c0")) == "performer", "演奏者は観覧へ切り替えられない（409 performer）");
        Check((await PSpec(m, E, mgr, "c0")).Code == 400 && (await PSpec(a, E, disabled, "c0")).Code == 400 && (await PSpec(m, E, new Seed("nobody-user", "nobody"), "c0")).Code == 400, "本人・停止中・不明な対象者は400（区別しない）");
        var wrongPhase = await m.Post(PPath(E), new Dictionary<string, object?> { ["operationId"] = Op(), ["subjectId"] = sb.Id, ["phaseId"] = E + ":hidden", ["reason"] = Reason });
        Check(wrongPhase.Code == 409 && Code(wrongPhase) == "phaseChanged", "画面が見ていたフェーズと違えば409 phaseChanged");
        Check((await PSpec(m, EH, sb, "hidden")).Code == 409 && Code(await PSpec(m, EH, sb, "hidden")) == "phaseClosed", "受付中でないフェーズは409 phaseClosed");
        Check((await m.Send(HttpMethod.Post, PPath(E), "{\"operationId\":\"" + Op() + "\",\"subjectId\":\"x\",\"phaseId\":\"y\",\"reason\":\"r\",\"extra\":1}")).Code == 400, "余分な項目は400");
        Check((await PSpec(m, E, sb, "c0", reason: "  ")).Code == 400, "理由が空は400");

        // ---- 人数上限とキャンセル待ち ----
        Check((await PSpec(a, EC, sa, "cu")).Code == 200, "全体管理者も代理申込みできる（人数上限の1人目）");
        var cap = await PSpec(m, EC, sb, "cu");
        Check(cap.Code == 409 && Code(cap) == "capacity" && await h.Db(d => d.EventSpectators.CountAsync(x => x.EventId == EC)) == 1, "人数上限に達していて待ちを受け入れないイベントは409 capacity");
        Check((await PSpec(m, EW, sa, "cu")).Code == 200, "（前提）キャンセル待ちありのイベントの上限に達する");
        var wait = await PSpec(m, EW, sb, "cu");
        var waitRow = await h.Db(d => d.EventSpectatorWaits.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == EW && x.UserId == sb.Id));
        Check(wait.Code == 200 && wait.Json().GetProperty("waitlisted").GetBoolean() && waitRow is not null && waitRow.RegisteredBy == mgr.Id, "上限に達していてキャンセル待ちを受け入れるなら、キャンセル待ちに並ぶ（waitlisted=true）");
        Check((await h.Db(d => d.Messages.AsNoTracking().Where(x => x.UserId == sb.Id).ToListAsync())).Any(x => x.Title.Contains("キャンセル待ちを受け付けました")), "本人の受信箱へ「キャンセル待ちを受け付けました」");
        Check(Code(await PSpec(m, EW, sb, "cu")) == "waiting", "キャンセル待ち済みは409 waiting");

        // ---- 取り消しは既存の管理者による解除（観覧申込みの削除）。解除の通知も届く ----
        var rel = await ReleaseChecks.Rel(m, E, [ReleaseChecks.B("合成の理由", null, sa)]);
        Check(rel.Code == 200 && await h.Db(d => d.EventSpectators.CountAsync(x => x.EventId == E && x.UserId == sa.Id)) == 0
            && (await h.Db(d => d.Messages.AsNoTracking().Where(x => x.UserId == sa.Id).ToListAsync())).Any(x => x.Title.Contains("観覧を取り消しました")), "管理者が観覧申込みを取り消すと、本人の受信箱へ「観覧を取り消しました」");
    }
}
