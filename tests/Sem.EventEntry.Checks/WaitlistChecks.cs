using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Core;
using Sem.Web.Runtime;
using static Checks;
using static EntryChecks;

/// <summary>
/// 観覧のキャンセル待ち（上限に達した観覧申込み。SpectatorChecks と同じ実HTTP経路・合成DB・偽の時計）。
/// 申込み→待ち・再送の冪等・待ちの重複・受け入れない設定は従来どおり capacity・先着順の繰り上げ（管理者の解除・本人の取り下げ・上限の引き上げ）・受信箱の通知・
/// 期限（既定は開催の7日前の終日。過ぎると申込みも繰り上げも止まる）・設定API（権限・入力・待ちがいる間の受け入れ停止の拒否）・詳細の順番表示。
/// </summary>
static class WaitlistChecks
{
    static string WPath(string id) => $"/api/ui/events/{id}/waitlist-setting";
    static Task<Resp> Setting(Client c, string e, bool enabled, string? deadline = null) => c.Post(WPath(e), new Dictionary<string, object?> { ["enabled"] = enabled, ["deadline"] = deadline });

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        ReleaseChecks.Unlimit(h);
        var ua = await h.SeedUser("wl-a", "合成 アルファ"); var ub = await h.SeedUser("wl-b", "合成 ブラボー"); var uc = await h.SeedUser("wl-c", "合成 チャーリー");
        var ud = await h.SeedUser("wl-d", "合成 デルタ"); var ue = await h.SeedUser("wl-e", "合成 エコー");
        var uadm = await h.SeedUser("wl-adm", "合成 全体管理者", admin: true);
        const string E = "wl1", EO = "wl-off";
        await SeedEvent(h, E, capacity: 2, active: "c0");
        await SeedEvent(h, EO, capacity: 1, active: "c0");
        await h.Db(async d => { await d.SessionEvents.Where(x => x.Id == E).ExecuteUpdateAsync(u => u.SetProperty(x => x.WaitlistEnabled, true)); });
        var (a, _) = await h.Login(ua); var (b, _) = await h.Login(ub); var (c, _) = await h.Login(uc); var (d, _) = await h.Login(ud); var (e5, _) = await h.Login(ue); var (adm, _) = await h.Login(uadm);
        foreach (var x in new[] { a, b, c, d, e5, adm }) await x.Csrf();

        // ---- 上限内は観覧、超えるとキャンセル待ち ----
        Check((await SpectatorChecks.Spec(a, E, "c0")).Json().GetProperty("status").GetString() == "registered" && (await SpectatorChecks.Spec(b, E, "c0")).Json().GetProperty("status").GetString() == "registered", "上限内の観覧申込みは registered");
        var opC = Guid.NewGuid().ToString();
        var rc = await SpectatorChecks.Spec(c, E, "c0", op: opC);
        Check(rc.Code == 200 && rc.Json().GetProperty("status").GetString() == "waitlisted", "上限を超えた観覧申込みは waitlisted（200）");
        var rd = await SpectatorChecks.Spec(d, E, "c0");
        Check(rd.Code == 200 && rd.Json().GetProperty("status").GetString() == "waitlisted", "2人目の待ちも waitlisted");
        var waits = await h.Db(async x => await x.EventSpectatorWaits.AsNoTracking().Where(w => w.EventId == E).OrderBy(w => w.Sequence).ToListAsync());
        Check(waits.Count == 2 && waits[0].UserId == uc.Id && waits[1].UserId == ud.Id && waits[0].Sequence == 1 && waits[1].Sequence == 2, "待ちは先着順（Sequence 1,2）で保存される");
        Check(await h.Db(async x => await x.EventSpectators.AsNoTracking().CountAsync(s => s.EventId == E)) == 2, "待ちの人は EventSpectators に入らない");
        var replay = await SpectatorChecks.Spec(c, E, "c0", op: opC);
        Check(replay.Code == 200 && replay.Json().GetProperty("status").GetString() == "waitlisted" && await h.Db(async x => await x.EventSpectatorWaits.CountAsync(w => w.EventId == E)) == 2, "同じ操作番号の再送は waitlisted のまま・行は増えない");
        var again = await SpectatorChecks.Spec(c, E, "c0");
        Check(again.Code == 409 && Code(again) == "waiting", "待ち中の再申込みは409 waiting");

        // ---- 受け入れない設定は従来どおり capacity ----
        await SpectatorChecks.Spec(a, EO, "c0");
        var off = await SpectatorChecks.Spec(b, EO, "c0");
        Check(off.Code == 409 && Code(off) == "capacity" && await h.Db(async x => await x.EventSpectatorWaits.CountAsync(w => w.EventId == EO)) == 0, "受け入れない設定のイベントは capacity（待ちに入らない）");

        // ---- 詳細の順番 ----
        var det = (await c.Get($"/api/ui/events/{E}")).Json().GetProperty("waitlist");
        Check(det.GetProperty("enabled").GetBoolean() && det.GetProperty("open").GetBoolean() && det.GetProperty("position").GetInt32() == 1 && det.GetProperty("waiters").ValueKind == JsonValueKind.Null, "本人には順番だけ返し、待ちの一覧は返さない");
        var detAdm = (await adm.Get($"/api/ui/events/{E}")).Json().GetProperty("waitlist");
        Check(detAdm.GetProperty("count").GetInt32() == 2 && detAdm.GetProperty("waiters").GetArrayLength() == 2 && detAdm.GetProperty("waiters")[0].GetProperty("displayName").GetString() == "合成 チャーリー", "管理者には待ちの人の一覧（先着順）");
        Check((await e5.Get($"/api/ui/events/{E}")).Json().GetProperty("waitlist").GetProperty("position").ValueKind == JsonValueKind.Null, "並んでいない人の順番は null");

        // ---- 先着の観覧者を管理者が解除すると、先頭が繰り上がる ----
        var rel = await ReleaseChecks.Rel(adm, E, [ReleaseChecks.B("検査", null, ua)]);
        Check(rel.Code == 200, "管理者の解除が成功する");
        Check(await h.Db(async x => await x.EventSpectators.AnyAsync(s => s.EventId == E && s.UserId == uc.Id)) && !await h.Db(async x => await x.EventSpectators.AnyAsync(s => s.EventId == E && s.UserId == ud.Id)), "先頭（先着）だけが観覧へ繰り上がる");
        Check((await h.Db(async x => await x.EventSpectatorWaits.Where(w => w.EventId == E).Select(w => w.UserId).ToListAsync())).SequenceEqual([ud.Id]), "繰り上がった人の待ちの行は消える");
        var allMsgs = await h.Db(async x => await x.Messages.AsNoTracking().Where(m => m.UserId == uc.Id).ToListAsync());
        Check(allMsgs.Count(m => m.Title.Contains("キャンセル待ちを受け付け")) == 1, "キャンセル待ちの申込みで、受付の通知が1件");
        var msgs = allMsgs.Where(m => m.Title.Contains("繰り上がり")).ToList();
        Check(msgs.Count == 1 && !msgs[0].Body.Contains(uc.Id), "繰り上がった人の受信箱へ通知が1件");
        Check(await h.Db(async x => await x.Audits.AnyAsync(au => au.Action == EventWaitlistService.PromotedAction && au.EntityId == E)), "繰り上げは監査に残る");
        Check(await h.Db(async x => await x.EventParticipantStates.AnyAsync(p => p.EventId == E && p.UserId == uc.Id)), "参加状態の行が作られる");

        // ---- 上限を引き上げると繰り上がる ----
        await h.Db(async x => { await x.SessionEvents.Where(s => s.Id == E).ExecuteUpdateAsync(u => u.SetProperty(s => s.Capacity, 3)); });
        var promoted = await h.Db(async x => await EventWaitlistService.PromoteAsync(x, E, h.Clock.GetUtcNow(), CancellationToken.None));
        Check(promoted == 1 && await h.Db(async x => await x.EventSpectators.AnyAsync(s => s.EventId == E && s.UserId == ud.Id)) && await h.Db(async x => await x.EventSpectatorWaits.CountAsync(w => w.EventId == E)) == 0, "上限の引き上げで待ちが繰り上がる");

        // ---- 取り下げ ----
        Check((await SpectatorChecks.Spec(e5, E, "c0")).Json().GetProperty("status").GetString() == "waitlisted", "上限3人（b・c・d）に達しているので待ち");
        var f = await h.SeedUser("wl-f", "合成 フォックス"); var (cf, _) = await h.Login(f); await cf.Csrf();
        Check((await SpectatorChecks.Spec(cf, E, "c0")).Json().GetProperty("status").GetString() == "waitlisted", "2人目の待ちも waitlisted（取り下げ用）");
        var cancel = await cf.Post($"/api/ui/events/{E}/my-waitlist-cancel", new { });
        Check(cancel.Code == 200 && cancel.Json().GetProperty("status").GetString() == "cancelled" && (await cf.Post($"/api/ui/events/{E}/my-waitlist-cancel", new { })).Json().GetProperty("status").GetString() == "already", "取り下げは cancelled、2回目は already（冪等）");
        Check((await cf.Send(HttpMethod.Post, $"/api/ui/events/{E}/my-waitlist-cancel", "{\"x\":1}")).Code == 400, "本文に項目があれば400");

        // ---- 設定API ----
        Check((await Setting(a, E, true)).Code == 404 && (await Setting(h.NewClient(), E, true)).Code == 401, "管理者でなければ404、未認証は401");
        Check((await adm.Send(HttpMethod.Post, WPath(E), "{\"enabled\":true}")).Code == 400 && (await adm.Send(HttpMethod.Post, WPath(E), "{\"enabled\":true,\"deadline\":\"x\"}")).Code == 400, "項目の不足・不正な日時は400");
        var s1 = await Setting(adm, EO, true, "2026-11-20T00:00:00Z");
        Check(s1.Code == 200 && s1.Json().GetProperty("changed").GetBoolean() && s1.Json().GetProperty("custom").GetBoolean() && (await Setting(adm, EO, true, "2026-11-20T00:00:00Z")).Json().GetProperty("changed").GetBoolean() == false, "設定の保存と、同じ値の再送（changed=false）");
        Check(await h.Db(async x => await x.Audits.AnyAsync(au => au.Action == EventWaitlistSettingService.AuditAction && au.EntityId == EO)), "設定の変更は監査に残る");
        Check(await h.Db(async x => await x.Audits.AnyAsync(au => au.Action == EventWaitlistSettingService.AuditAction && au.EntityId == EO && au.BeforeState != null && au.AfterState != null)), "キャンセル待ち設定の監査に操作前後の状態データが残る");
        await SpectatorChecks.Spec(b, EO, "c0");
        var block = await Setting(adm, EO, false);
        Check(block.Code == 409 && Code(block) == "waitlistExists", "待ちの人がいる間は受け入れを止められない（409 waitlistExists）");


        // ---- 概要の上限の増減（待ちがいる間は減らせず、増やすと繰り上がる）。期限切れで待ちが残った状態を直接作る ----
        const string EV = "wl-ov";
        await SeedEvent(h, EV, capacity: 3, active: "c0", admins: [uadm]);
        await h.Db(async x =>
        {
            await x.SessionEvents.Where(s2 => s2.Id == EV).ExecuteUpdateAsync(u => u.SetProperty(s2 => s2.WaitlistEnabled, true));
            x.EventSpectators.AddRange(new EventSpectator { EventId = EV, UserId = ua.Id, RegisteredAt = "2026-10-01T00:00:00.000Z", RegisteredBy = ua.Id }, new EventSpectator { EventId = EV, UserId = ub.Id, RegisteredAt = "2026-10-01T00:00:00.000Z", RegisteredBy = ub.Id });
            x.EventSpectatorWaits.Add(new EventSpectatorWait { EventId = EV, UserId = uc.Id, Sequence = 1, RegisteredAt = "2026-10-01T00:00:00.000Z", RegisteredBy = uc.Id });
            await x.SaveChangesAsync();
        });
        var ed = await adm.Get($"/api/ui/events/{EV}/overview/editor");
        Dictionary<string, object?> Ov(int? capacity) => new()
        {
            ["expectedVersion"] = ed.Json().GetProperty("version").GetInt64(), ["expectedThemeVersion"] = ed.Json().GetProperty("themeVersion").GetInt64(), ["title"] = "概要", ["scheduledDate"] = ed.Json().GetProperty("scheduledDate").GetString(), ["opensAt"] = null,
            ["location"] = "会場", ["locationUrl"] = "", ["icon"] = "🎸", ["capacity"] = capacity, ["descriptionFormat"] = "text", ["description"] = "d", ["announcementMessage"] = "", ["themeId"] = null, ["mode"] = null, ["selfReleaseAllowed"] = false, ["waitlistEnabled"] = true, ["waitlistDeadline"] = null
        };
        var dec = await adm.Post($"/api/ui/events/{EV}/overview", Ov(2));
        Check(dec.Code == 400 && Code(dec) == "capacityWaitlist", "待ちがいる間は上限を減らせない（400 capacityWaitlist）");
        var inc = await adm.Post($"/api/ui/events/{EV}/overview", Ov(4));
        Check(inc.Code == 200 && await h.Db(async x => await x.EventSpectators.AnyAsync(s2 => s2.EventId == EV && s2.UserId == uc.Id)) && await h.Db(async x => await x.EventSpectatorWaits.CountAsync(w => w.EventId == EV)) == 0, "上限を増やすと、同じ保存で待ちが繰り上がる");
        Check(await h.Db(async x => await x.Messages.CountAsync(m => m.UserId == uc.Id && m.Title.Contains("繰り上がり"))) >= 1, "概要の保存による繰り上げも受信箱へ通知する");

        // ---- 期限（既定＝開催の7日前の終日・日本時間） ----
        await h.Db(async x => { await x.SessionEvents.Where(s => s.Id == EO).ExecuteUpdateAsync(u => u.SetProperty(s => s.WaitlistDeadline, (string?)null)); });
        var dl = EventWaitlistService.Deadline("2026-12-01T10:00:00.000Z", null);
        Check(dl == DateTimeOffset.Parse("2026-11-24T23:59:59.999+09:00"), "既定の期限は開催日（日本時間）の7日前の23:59:59.999");
        h.Clock.Now = DateTimeOffset.Parse("2026-11-25T00:00:00+09:00");
        var ug = await h.SeedUser("wl-g", "合成 ゴルフ"); var (cg, _) = await h.Login(ug); await cg.Csrf();
        var closed = await SpectatorChecks.Spec(cg, EO, "c0");
        Check(closed.Code == 409 && Code(closed) == "waitlistClosed", "期限後の申込みは409 waitlistClosed");
        await h.Db(async x => { await x.SessionEvents.Where(s => s.Id == EO).ExecuteUpdateAsync(u => u.SetProperty(s => s.Capacity, 5)); });
        Check(await h.Db(async x => await EventWaitlistService.PromoteAsync(x, EO, h.Clock.GetUtcNow(), CancellationToken.None)) == 0, "期限後は空きがあっても繰り上げない");
    }
}
