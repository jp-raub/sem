using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// 管理者向け通知のメール・Push配信（<c>AdminNotificationPlanner</c> の受付・<c>NotificationWorker.AdminNotice.cs</c> の送信・設定サービス・保持日数削除）の検査。
/// 招待依頼（<see cref="InvitationRequestService"/>）を実際の発生元として使い、偽の <see cref="ISemEmailSender"/>・偽のPush送信器・偽の時計・一時SQLiteだけで確かめる
/// （実SMTP・実VAPID・実端末へは接続しない）。
/// </summary>
static class AdminNoticeChecks
{
    const string ReasonSentinel = "ANREASON-5b7e";

    public static async Task RunAsync()
    {
        await AdmissionAsync();
        await SendAsync();
        await DeletionLinkAsync();
        await EventAdminKindAsync();
        await SendTimeRecheckAsync();
        await ResultsAsync();
        await ServiceAsync();
        await TemplateAsync();
        await RetentionAsync();
    }

    static Task<List<AdminNotificationDelivery>> Rows(Env e) => e.Db(d => d.Set<AdminNotificationDelivery>().AsNoTracking().OrderBy(x => x.UserId).ThenBy(x => x.Channel).ToListAsync());
    static Task<int> Cycle(Env e, FakeMailSender m, FakeSender? p = null) => e.NewWorker(p ?? e.Sender, m).RunOnceAsync(CancellationToken.None);
    static AccountPasskeySession Session(U u) => new(u.Id, "sess-" + u.Id, u.Stamp);

    /// <summary>依頼者（管理者ではない）が招待依頼を出す。受付はこの送信Txの中で行われる。</summary>
    static async Task<string> Request(Env e, U requester)
    {
        using var scope = e.Provider.CreateScope();
        var service = new InvitationRequestService(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), e.Clock);
        var r = await service.SubmitAsync(Session(requester), new InvitationRequestInput(Guid.NewGuid().ToString("D"), ReasonSentinel, 1, 1), CancellationToken.None);
        Check(r.Status == EventAdminStatus.Ok && r.View is not null, "招待依頼が受け付けられる（発生元）");
        return r.View!.Id;
    }

    // 端末のない管理者はメールが必須になる（QNT12）。送信の検査で対象外にしたい管理者は、メール未確認にして宛先から外す。
    static Task NoMail(Env e, U u) => e.Sql("UPDATE AspNetUsers SET EmailConfirmed = 0 WHERE Id = {0}", u.Id);

    static async Task SetPref(Env e, U u, bool mail, bool push) => await e.Sql("INSERT OR REPLACE INTO \"AdminNotificationPreferences\" (\"UserId\",\"Kind\",\"MailEnabled\",\"PushEnabled\",\"Version\",\"ChangedAt\") VALUES ({0},{1},{2},{3},1,0)", u.Id, AdminNotificationKinds.ApprovalRequired, mail ? 1 : 0, push ? 1 : 0);

    // ---- 受付：既定は Push のみ（端末がある管理者だけ）。メールは本人が有効にした人だけ ----
    static async Task AdmissionAsync()
    {
        await using var e = await Env.StartAsync();
        var req = await e.SeedUser("req");
        var a2 = await e.SeedUser("adm2", admin: true); var a3 = await e.SeedUser("adm3", admin: true);
        await e.AddDevice(e.Admin); await e.AddDevice(a3); // a2 は端末なし
        await SetPref(e, a3, mail: true, push: true);
        var id = await Request(e, req);
        Check(AdminNotificationKinds.InvitationRequested == InvitationRequestService.NotificationKind, "種類の値は発生元の定数と一致する");
        var rows = await Rows(e);
        Check(rows.Count == 4, "既定：端末のある管理者へ Push、メールを有効にした管理者へ Mail、端末のない管理者はメールが必須（a3 は両方、admin は Push、a2 は端末なしなので Mail）。実際：" + rows.Count);
        Check(rows.Count(r => r.Channel == "Push") == 2 && rows.Count(r => r.Channel == "Mail") == 2 && rows.Where(r => r.Channel == "Mail").Select(r => r.UserId).Order().SequenceEqual(new[] { a2.Id, a3.Id }.Order()), "Mail は a3（本人の選択）と a2（端末がないのでメール必須）");
        var now = e.Clock.Unix;
        Check(rows.All(r => r.Status == "Pending" && r.Attempts == 0 && r.Claim is null && r.Due == now && r.Kind == AdminNotificationKinds.InvitationRequested), "行は Pending・期日＝受付時刻");
        Check(rows.Where(r => r.Channel == "Mail").All(r => r.Expires == now + AdminNotificationPlanner.MailWindowSeconds) && rows.Where(r => r.Channel == "Push").All(r => r.Expires == now + AdminNotificationPlanner.PushWindowSeconds), "期限：メール24時間・Push10分");
        var inbox = await e.Db(d => d.Messages.AsNoTracking().CountAsync(m => m.Title.Length > 0));
        Check(inbox >= 3, "受信箱へは設定に関わらず全管理者へ届く");
        // 二重に受け付けても行は増えない（冪等）
        await e.Db(d => AdminNotificationPlanner.AdmitAsync(d, AdminNotificationKinds.InvitationRequested, id, [e.Admin.Id, a2.Id, a3.Id], now, CancellationToken.None));
        Check((await Rows(e)).Count == 4, "同じ通知の二重受付で行は増えない");
        // 両方オフを選んでいても、端末がある管理者には既定の Push で届く（少なくとも1つは必須。QNT2）
        var req2 = await e.SeedUser("req2"); await SetPref(e, a3, false, false);
        await Request(e, req2);
        Check((await Rows(e)).Count(r => r.UserId == a3.Id) == 3 && (await Rows(e)).Count(r => r.UserId == a3.Id && r.Channel == "Mail") == 1 && (await Rows(e)).Count == 7, "両方オフの管理者にも既定の Push で届く（メールは新しく作らない）");
    }

    // ---- 担当管理者向けの種類（参加者の取り消し。全体管理者ではない担当管理者へ届く） ----
    static string Msg(string business, string user) => "ntf:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(AdminNotificationKinds.SelfRelease + "|" + business + "|" + user)))[..60];

    static async Task EventAdminKindAsync()
    {
        await using var e = await Env.StartAsync();
        var mgr = await e.SeedUser("evadm"); var other = await e.SeedUser("noadm"); await e.AddDevice(mgr); await e.AddDevice(other);
        await e.Db(async d => { d.SessionEvents.Add(new SessionEvent { Id = "ev-ntf-1", Title = "合成のイベント", ScheduledDate = "2026-12-01T10:00:00.000Z", CreatedAt = "2026-01-01T00:00:00.000Z", Admins = [new EventAdmin { EventId = "ev-ntf-1", UserId = mgr.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }] }); await d.SaveChangesAsync(); });
        var now = e.Clock.Unix;
        await e.Db(async d =>
        {
            d.Messages.Add(new Message { Id = Msg("b1", mgr.Id), UserId = mgr.Id, Title = "参加者が登録を取り消しました", Body = "本文", Created = now }); await d.SaveChangesAsync();
            await AdminNotificationPlanner.AdmitAsync(d, AdminNotificationKinds.SelfRelease, "b1", [mgr.Id], now, CancellationToken.None);
        });
        var rows = await Rows(e);
        Check(rows.Count == 1 && rows[0].UserId == mgr.Id && rows[0].Channel == "Push" && rows[0].Kind == AdminNotificationKinds.SelfRelease, "担当管理者（全体管理者ではない）へ Push の配信行を作る");
        Check(!AdminNotificationKinds.IsScreenKind(AdminNotificationKinds.SelfRelease) && AdminNotificationKinds.IsKnown(AdminNotificationKinds.SelfRelease), "この種類は全体管理者向けの設定画面には並べない");
        await Cycle(e, new FakeMailSender());
        Check((await Rows(e)).Single().Status == "Sent" && e.Sender.Count == 1, "送信時の再確認を通り、Push が送られる");
        // 端末のない担当管理者は、Push を使えない間はメールが必須（QNT25・QNT12）。メール・Push に載る文面は固定で、申請の内容（名前・イベント名・理由）を含めない（QNT24）。
        var noDevice = await e.SeedUser("evadm2");
        await e.Db(async d => { d.SessionEvents.Add(new SessionEvent { Id = "ev-ntf-2", Title = "秘密のイベント名", ScheduledDate = "2026-12-01T10:00:00.000Z", CreatedAt = "2026-01-01T00:00:00.000Z", Admins = [new EventAdmin { EventId = "ev-ntf-2", UserId = noDevice.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }] }); await d.SaveChangesAsync(); });
        await e.Db(async d =>
        {
            d.Messages.Add(new Message { Id = Msg("b3", noDevice.Id), UserId = noDevice.Id, Title = "申請者の名前さんが取り消しを申請", Body = "秘密のイベント名・理由", Created = now }); await d.SaveChangesAsync();
            await AdminNotificationPlanner.AdmitAsync(d, AdminNotificationKinds.SelfRelease, "b3", [noDevice.Id], now, CancellationToken.None);
        });
        Check((await Rows(e)).Where(r => r.UserId == noDevice.Id).Select(r => r.Channel).SequenceEqual(["Mail"]), "端末のない担当管理者へはメールの配信行を作る（Push は使えない）");
        var fixedMail = new FakeMailSender(); await Cycle(e, fixedMail);
        var fixedText = fixedMail.Calls.Select(c => c.Subject + c.Body).FirstOrDefault() ?? "";
        Check(fixedMail.Count == 1 && fixedText.Contains(AdminNotificationKinds.NoticeTitle) && !fixedText.Contains("申請者の名前") && !fixedText.Contains("秘密のイベント名") && !fixedText.Contains("理由"), "メールは固定の文面（種類名と案内）で、申請者名・イベント名・理由を含めない");
        await e.Db(async d => { d.Messages.Add(new Message { Id = Msg("b2", other.Id), UserId = other.Id, Title = "参加者が登録を取り消しました", Body = "本文", Created = now }); await d.SaveChangesAsync(); });
        await e.Db(d => AdminNotificationPlanner.AdmitAsync(d, AdminNotificationKinds.SelfRelease, "b2", [other.Id], now, CancellationToken.None));
        await Cycle(e, new FakeMailSender());
        Check((await Rows(e)).Where(r => r.UserId == other.Id).All(r => r.Status == "Cancelled" && r.Error == "User") && e.Sender.Count == 1, "担当でも全体管理者でもない人へは送らない");
    }

    // ---- 送信：固定文・秘匿 ----
    static async Task SendAsync()
    {
        await using var e = await Env.StartAsync();
        var req = await e.SeedUser("req"); var a3 = await e.SeedUser("adm3", admin: true);
        await e.AddDevice(a3); await SetPref(e, a3, mail: true, push: true); await NoMail(e, e.Admin);
        var requestId = await Request(e, req);
        var mail = new FakeMailSender(); var contents = new List<string>();
        var n = await Cycle(e, mail);
        var rows = await Rows(e);
        Check(n == 2 && rows.Where(r => r.UserId == a3.Id).All(r => r.Status == "Sent" && r.SentAt is not null && r.Error is null), "メールとPushが Sent になる");
        Check(mail.Count == 1 && mail.Calls.Single().To == "adm3@example.invalid" && mail.Calls.Single().Subject.StartsWith("【SEM】", StringComparison.Ordinal), "メールは本人の確認済みアドレスへ、固定の件名");
        var text = mail.Calls.Single().Subject + mail.Calls.Single().Body;
        Check(!text.Contains(ReasonSentinel) && !text.Contains("req@example.invalid"), "メールに依頼の理由・依頼者のメールを含めない");
        Check(mail.Calls.Single().Body.TrimEnd().EndsWith("https://sem.example/#/admin/approvals/invitation/" + requestId, StringComparison.Ordinal), "実際の送信：メールの末尾に、その招待依頼のモーダルを開くリンクが付く");
        Check(e.Sender.Count == 1 && e.Sender.Calls.Single().Ttl <= 600, "Push は1台へ、TTLは10分以内");
        var again = await Cycle(e, mail);
        Check(again == 0 && mail.Count == 1 && e.Sender.Count == 1, "完了した行は二重に送らない");
        Check(!e.Logs.Text.Contains("adm3@example.invalid") && !e.Logs.Text.Contains("fcm.googleapis.com") && !e.Logs.Text.Contains(ReasonSentinel), "ログに宛先・endpoint・理由を出さない");
    }

    // ---- 削除・復旧の承認依頼でも、メールの末尾に該当申請のリンクが付く ----
    static async Task DeletionLinkAsync()
    {
        await using var e = await Env.StartAsync();
        var req = await e.SeedUser("delreq"); var a3 = await e.SeedUser("adm3", admin: true); await e.Sql("INSERT OR REPLACE INTO \"AdminNotificationPreferences\" (\"UserId\",\"Kind\",\"MailEnabled\",\"PushEnabled\",\"Version\",\"ChangedAt\") VALUES ({0},{1},1,0,1,0)", a3.Id, AdminNotificationKinds.ApprovalRequired);
        var rid = Guid.NewGuid().ToString(); var now = e.Clock.Unix;
        await e.Db(async d =>
        {
            d.AccountDeletionRequests.Add(new AccountDeletionRequest { Id = rid, UserId = req.Id, Reason = "合成の理由", Status = "Pending", CreatedAt = now });
            d.Messages.Add(new Message { Id = "ntf:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(AdminNotificationKinds.AccountDeletionRequest + "|" + rid + "|" + a3.Id)))[..60], UserId = a3.Id, Title = "アカウント削除の申請があります", Body = "本文", Created = now });
            await d.SaveChangesAsync();
            await AdminNotificationPlanner.AdmitAsync(d, AdminNotificationKinds.AccountDeletionRequest, rid, [a3.Id], now, CancellationToken.None);
        });
        var mail = new FakeMailSender(); await Cycle(e, mail);
        Check(mail.Count == 1 && mail.Calls.Single().Body.TrimEnd().EndsWith("https://sem.example/#/admin/approvals/deletion/" + rid, StringComparison.Ordinal), "アカウント削除の承認依頼のメール：末尾にその申請のモーダルを開くリンクが付く");
    }

    // ---- 送信直前の再確認 ----
    static async Task SendTimeRecheckAsync()
    {
        var mail = new FakeMailSender();
        // 受付後に本人が設定をオフ
        await using (var e = await Env.StartAsync())
        {
            var req = await e.SeedUser("req"); var a = await e.SeedUser("adm3", admin: true); await NoMail(e, e.Admin); await e.AddDevice(a); await SetPref(e, a, true, true);
            await Request(e, req);
            await SetPref(e, a, true, false); // Push だけオフ（どちらもオフにしても既定の Push に戻るため、一方だけをオフにする。QNT2）
            await Cycle(e, mail);
            var rows = (await Rows(e)).Where(r => r.UserId == a.Id).ToList();
            Check(rows.Where(r => r.Channel == "Push").All(r => r.Status == "Cancelled" && r.Error == "OptedOut") && rows.Count(r => r.Channel == "Push") == 1 && e.Sender.Count == 0 && mail.Count == 1, "送信前に Push をオフにすると Push は送らず Cancelled（OptedOut）。オンのままのメールは送る");
            mail.Calls.Clear();
        }
        // 管理者でなくなった
        await using (var e = await Env.StartAsync())
        {
            var req = await e.SeedUser("req"); var a = await e.SeedUser("adm3", admin: true); await NoMail(e, e.Admin); await e.AddDevice(a); await SetPref(e, a, true, true);
            await Request(e, req);
            await e.Sql("UPDATE \"AspNetUsers\" SET \"IsAdmin\"=0 WHERE \"Id\"={0}", a.Id);
            await Cycle(e, mail);
            Check((await Rows(e)).Where(r => r.UserId == a.Id).All(r => r.Status == "Cancelled" && r.Error == "User") && mail.Count == 0 && e.Sender.Count == 0, "管理者でなくなった人へは送らない");
        }
        // 期限切れ（25時間後）
        await using (var e = await Env.StartAsync())
        {
            var req = await e.SeedUser("req"); var a = await e.SeedUser("adm3", admin: true); await NoMail(e, e.Admin); await SetPref(e, a, true, false);
            await Request(e, req);
            e.Clock.Advance(TimeSpan.FromHours(25));
            await Cycle(e, mail);
            Check((await Rows(e)).All(r => r.Status == "Cancelled" && r.Error == "Expired") && mail.Count == 0, "期限（24時間）を過ぎた行は送らず Cancelled（Expired）");
        }
        // 端末の SecurityStamp が変わった（再認証済みでない端末へは送らない）
        await using (var e = await Env.StartAsync())
        {
            var req = await e.SeedUser("req"); var a = await e.SeedUser("adm3", admin: true); await NoMail(e, e.Admin); await e.AddDevice(a);
            await Request(e, req);
            await e.Sql("UPDATE \"AspNetUsers\" SET \"SecurityStamp\"='changed' WHERE \"Id\"={0}", a.Id);
            await Cycle(e, mail);
            Check((await Rows(e)).Single(r => r.UserId == a.Id).Error == "NoDevice" && e.Sender.Count == 0, "端末が現在の SecurityStamp と一致しなければ送らない");
        }
    }

    // ---- 結果：NotConfigured／Transient／Permanent／Gone ----
    static async Task ResultsAsync()
    {
        async Task<(Env e, U a)> Make(bool mailOn)
        {
            var e = await Env.StartAsync(); var req = await e.SeedUser("req"); var a = await e.SeedUser("adm3", admin: true); await NoMail(e, e.Admin);
            if (mailOn) await SetPref(e, a, true, false); else await e.AddDevice(a);
            await Request(e, req); return (e, a);
        }
        var (e1, a1) = await Make(true);
        await using (e1)
        {
            var m = new FakeMailSender { Behavior = _ => EmailSendOutcome.NotConfigured };
            await Cycle(e1, m);
            var r = (await Rows(e1)).Single();
            Check(r.Status == "Pending" && r.Attempts == 0 && r.Error == "NotConfigured" && r.Due > e1.Clock.Unix, "メール未設定：Pending のまま、試行を消費せず後へ（成功にしない）");
            m.Behavior = _ => EmailSendOutcome.TransientFailure; e1.Clock.Advance(TimeSpan.FromSeconds(61));
            await Cycle(e1, m);
            r = (await Rows(e1)).Single();
            Check(r.Status == "Pending" && r.Attempts == 1 && r.Error == "Transient" && r.Due >= e1.Clock.Unix + 60, "一時的な失敗：Pending・試行1・約1分後");
            m.Behavior = _ => EmailSendOutcome.PermanentFailure; e1.Clock.Advance(TimeSpan.FromMinutes(2));
            await Cycle(e1, m);
            r = (await Rows(e1)).Single();
            Check(r.Status == "Failed" && r.Error == "Permanent", "恒久的な失敗：Failed（Permanent）");
        }
        var (e2, a2) = await Make(false);
        await using (e2)
        {
            e2.Sender.Behavior = _ => PushSendOutcome.Gone;
            await Cycle(e2, new FakeMailSender());
            var r = (await Rows(e2)).Single();
            Check(r.Status == "Failed" && r.Error == "Gone", "Push の購読が失効：Failed（Gone）");
            Check(await e2.Db(d => d.PushDevices.CountAsync(x => x.UserId == a2.Id)) == 0 && await e2.Db(d => d.Audits.CountAsync(x => x.Action == "PushDeviceGone")) == 1, "失効した端末を削除し、監査を1件残す");
        }
    }

    // ---- 設定サービス ----
    static async Task ServiceAsync()
    {
        await using var e = await Env.StartAsync();
        var plain = await e.SeedUser("plain");
        async Task<T> With<T>(Func<AdminNotificationService, Task<T>> f) { using var s = e.Provider.CreateScope(); return await f(new AdminNotificationService(s.ServiceProvider.GetRequiredService<ApplicationDbContext>(), e.Clock, new FakeMailSender(), e.Sender)); }
        var ct = CancellationToken.None; var kind = AdminNotificationKinds.ApprovalRequired;
        var read = await With(s => s.ReadAsync(Session(e.Admin), ct));
        var item = read.View!.Items.Single(i => i.Kind == kind);
        Check(read.Status == AdminNotificationStatus.Ok && item.Version == 0 && item.IsDefault && !item.Mail && item.Push && read.View.Items.Count == AdminNotificationKinds.All.Count, "未設定：版0・既定（メールなし・Pushあり）");
        Check((await With(s => s.ReadAsync(Session(plain), ct))).Status == AdminNotificationStatus.Forbidden, "管理者でない利用者は 403");
        Check((await With(s => s.ReadAsync(new AccountPasskeySession(e.Admin.Id, "sess-x", "wrong-stamp"), ct))).Status == AdminNotificationStatus.Unauthorized, "SecurityStamp 不一致は 401");
        var save = await With(s => s.SaveAsync(Session(e.Admin), [new(kind, true, false, 0)], ct));
        item = save.View!.Items.Single(i => i.Kind == kind);
        Check(save.Status == AdminNotificationStatus.Ok && item.Mail && !item.Push && item.Version == 1 && !item.IsDefault, "保存で版1・値が反映される");
        var same = await With(s => s.SaveAsync(Session(e.Admin), [new(kind, true, false, 1)], ct));
        Check(same.Status == AdminNotificationStatus.Ok && same.View!.Items.Single(i => i.Kind == kind).Version == 1, "同じ値の保存は版を上げない");
        Check((await With(s => s.SaveAsync(Session(e.Admin), [new(kind, false, true, 0)], ct))).Status == AdminNotificationStatus.Conflict, "古い版での保存は 409");
        Check((await With(s => s.SaveAsync(Session(e.Admin), [new(kind, false, false, 1)], ct))).Status == AdminNotificationStatus.Invalid && !AdminNotificationKinds.IsScreenKind(AdminNotificationKinds.InvitationRequested) && read.View.Items.Count == 1, "どちらも選ばない保存は 400（少なくとも1つは必須）。旧3種類は設定の種類ではない（1つにまとめた）");
        Check((await With(s => s.SaveAsync(Session(e.Admin), [new("no-such-kind", true, true, 0)], ct))).Status == AdminNotificationStatus.Invalid, "未知の種類は 400");
        Check((await With(s => s.SaveAsync(Session(plain), [new(kind, true, true, 0)], ct))).Status == AdminNotificationStatus.Forbidden, "管理者でない人は保存できない");
        var audits = await e.Db(d => d.Audits.AsNoTracking().Where(a => a.Action == AdminNotificationService.ChangedAction).ToListAsync());
        Check(audits.Count == 1 && audits[0].EntityId == "self" && audits[0].ActorId == e.Admin.Id, "変更の監査は1件（同じ値・失敗は残さない）");
        Check(!audits.Any(a => (a.Detail ?? "").Contains(kind) || (a.Detail ?? "").Contains("true")), "監査に選択内容を書かない");
        Check(AuditState.Parse(audits[0].BeforeState) is { Count: > 0 } && AuditState.Parse(audits[0].AfterState) is { Count: > 0 }, "管理者向け通知の監査に操作前後の状態データが残る");
    }

    // ---- 文面の編集（admin.notice）----
    static async Task TemplateAsync()
    {
        var legacy = AdminNoticeMailComposer.ComposeLegacy("ntf:x", "to@example.invalid", "合成タイトル", "合成本文");
        var def = AdminNoticeMailComposer.Compose("ntf:x", "to@example.invalid", "合成タイトル", "合成本文", null, null);
        Check(def.Subject == legacy.Subject && def.TextBody == legacy.TextBody && def.MessageId == legacy.MessageId, "既定の文面は従来の固定文と一致する");
        // 承認依頼の通知から、承認待ちボックスの該当申請のモーダルを開くリンク（メール）と参照（Push）。
        const string rid = "b2222222-2222-2222-2222-222222222222";
        var linked = AdminApprovalLink.Append(def, "https://sem.example", "deletion/" + rid);
        Check(linked.TextBody.StartsWith(def.TextBody.TrimEnd('\n'), StringComparison.Ordinal) && linked.TextBody.TrimEnd().EndsWith("https://sem.example/#/admin/approvals/deletion/" + rid, StringComparison.Ordinal) && linked.MessageId == def.MessageId && linked.Subject == def.Subject, "承認依頼のメール：本文の末尾に、公開オリジン＋固定の道筋＋参照だけのリンクを添える");
        var settingsForms = new[] { "https://sem.example", "https://sem.example:8443", "https://sem.example/", "https://SEM.example:443" }.Select(o => new Sem.Authentication.AuthenticationSettings(o, Path.Combine(Path.GetTempPath(), "k")).PublicOrigin).ToArray();
        Check(settingsForms.All(o => AdminApprovalLink.Url(o, "deletion/" + rid) is { } u && u.EndsWith("/#/admin/approvals/deletion/" + rid, StringComparison.Ordinal)), "設定の公開オリジンの書式（ポート・末尾のスラッシュ・大文字）によらず、正規化された値からリンクを作れる");
        Check(AdminApprovalLink.Append(def, null, "deletion/" + rid).TextBody.TrimEnd().EndsWith("メニューの「承認待ちボックス」から開けます。", StringComparison.Ordinal) && !AdminApprovalLink.Append(def, "http://sem.example", "deletion/" + rid).TextBody.Contains("http") && AdminApprovalLink.Append(def, "https://sem.example/", null).TextBody.TrimEnd().EndsWith("から開けます。", StringComparison.Ordinal), "オリジンが使えない（無い・https でない・末尾スラッシュ）ときはリンクを作らず、メニューから開く案内の1行だけを添える");
        Check(AdminApprovalLink.Append(def, "https://sem.example", null).TextBody.TrimEnd().EndsWith("一覧を開く（要ログイン）：https://sem.example/#/admin/approvals", StringComparison.Ordinal), "参照が解決できない（処理済みなど）ときは、承認待ちボックスの一覧のリンクを添える");
        var sigCommon = MailTemplateCommon.From("合成バンド", "運営事務局");
        var composedSig = AdminNoticeMailComposer.Compose("sig-1", "to@example.invalid", "題", "本文", null, sigCommon);
        var linkedSig = AdminApprovalLink.Append(composedSig, "https://sem.example", "deletion/" + rid, sigCommon);
        Check(linkedSig.TextBody.EndsWith("\n運営事務局\n", StringComparison.Ordinal) && linkedSig.TextBody.Split("https://sem.example/#/admin/approvals/deletion/" + rid).Length == 2
            && linkedSig.TextBody.IndexOf("https://sem.example", StringComparison.Ordinal) < linkedSig.TextBody.IndexOf("運営事務局", StringComparison.Ordinal) && !linkedSig.TextBody.Contains("\n\n\n"), "署名つきでも、承認待ちのリンクは1回だけ入り、署名の直前に置かれて、署名がメールの最後に残る");
        Check(new[] { "deletion/x", "recovery/" + rid, "invitation/" + rid, "selfRelease/srr:0123456789abcdef0123456789abcdef" }.All(AdminApprovalLink.IsRef) && AdminApprovalLink.Url("https://sem.example", "selfRelease/srr:0123456789abcdef0123456789abcdef") == "https://sem.example/#/admin/approvals/selfRelease/srr:0123456789abcdef0123456789abcdef" && new[] { "", "other/x", "deletion/", "deletion/a b", "deletion/../x", "https://evil.example/", "deletion/" + new string('a', 65), "deletion/x\n" }.All(r => !AdminApprovalLink.IsRef(r)), "参照は deletion／recovery／invitation と英数・ハイフンのIdだけ");
        var pushed = System.Text.Encoding.UTF8.GetString(PushMessageContent.ForKind("admin:invitation/" + rid)!);
        Check(pushed.Contains("\"ref\":\"invitation/" + rid + "\"") && !pushed.Contains("http"), "管理者向けのPush本文は、検証済みの ref だけを添える（URLは載せない）");
        Check(!System.Text.Encoding.UTF8.GetString(PushMessageContent.ForKind("admin:https://evil.example/")!).Contains("ref") && !System.Text.Encoding.UTF8.GetString(PushMessageContent.ForKind("admin")!).Contains("ref"), "形の違う ref・ref なしの管理者向けPushは、従来の固定文のまま");
        await using var e = await Env.StartAsync();
        var req = await e.SeedUser("req"); var a = await e.SeedUser("adm3", admin: true); await NoMail(e, e.Admin); await SetPref(e, a, true, false);
        await e.Sql("INSERT OR REPLACE INTO \"MailTemplates\" (\"KindId\",\"SubjectTemplate\",\"BodyTemplate\",\"Version\",\"UpdatedAt\",\"UpdatedBy\") VALUES ({0},{1},{2},1,0,{3})", MailTemplateCatalog.AdminNotice, "編集済み {{notice_title}}", "編集済み本文：{{notice_body}}", e.Admin.Id);
        await Request(e, req);
        var mail = new FakeMailSender(); await Cycle(e, mail);
        var call = mail.Calls.Single();
        Check(call.Subject.StartsWith("編集済み ", StringComparison.Ordinal) && call.Body.Contains("編集済み本文："), "編集した文面が送信に反映される");
    }

    // ---- 保持日数削除 ----
    static async Task RetentionAsync()
    {
        await using var e = await Env.StartAsync();
        var req = await e.SeedUser("req"); var a = await e.SeedUser("adm3", admin: true); await NoMail(e, e.Admin); await SetPref(e, a, true, true); await e.AddDevice(a);
        await Request(e, req);
        await Cycle(e, new FakeMailSender());
        var far = e.Clock.Unix + 100 * 86400L;
        await e.Sql("INSERT OR REPLACE INTO \"ServiceSettings\" (\"Id\",\"Name\",\"Description\",\"RowVersion\",\"DeliveryRetentionDays\") VALUES (1,'合成','',1,0)");
        e.Clock.Advance(TimeSpan.FromSeconds(far - e.Clock.Unix));
        await Cycle(e, new FakeMailSender());
        Check((await Rows(e)).Count == 0, "完了して期限を過ぎた行は保持日数で削除される");
    }
}
