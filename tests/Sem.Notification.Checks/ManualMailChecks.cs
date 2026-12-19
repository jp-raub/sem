using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// 任意通知のメール（T58 PR-3。受付 <see cref="ManualMailPlanner"/>・送信 <c>NotificationWorker.ManualMail.cs</c>・文面・保持日数削除）の検査。
/// 製品の <see cref="ManualNotificationService"/> で送り（受付は送信Txの中）、偽の <see cref="ISemEmailSender"/>・偽の時計・一時SQLiteだけで送信側を確かめる（実SMTP・実メール・実Pushへは接続しない）。
/// 入力の形・冪等キー・受付の巻き戻しは tests/Sem.EventAdmin.Checks（ManualNotificationMailChecks）で確かめる。
/// </summary>
static class ManualMailChecks
{
    const string Sentinel = "MMSENTINEL-9c2e", ReasonSentinel = "MMREASON-71aa";
    const long Window = 24 * 3600;

    public static async Task RunAsync()
    {
        await AdmissionAsync();
        await SendTimeRecheckAsync();
        await ForcedAsync();
        await ResultsAsync();
        await NoDoubleSendAsync();
        await SecretsAsync();
        await OtherChannelsAsync();
        await RetentionAsync();
    }

    static Task<List<ManualNotificationMailDelivery>> Rows(Env e) => e.Db(d => d.Set<ManualNotificationMailDelivery>().AsNoTracking().OrderBy(x => x.RecipientId).ToListAsync());
    static Task<List<ManualNotificationMailAdmission>> Admissions(Env e) => e.Db(d => d.Set<ManualNotificationMailAdmission>().AsNoTracking().ToListAsync());
    static Task<int> Cycle(Env e, FakeMailSender m) => e.NewWorker(mail: m).RunOnceAsync(CancellationToken.None);
    // 受信箱のメッセージId（宛先行のId）と同じ値：InboxNotifications.Id と同じ導出（"ntf:" + SHA-256(種別|操作Id|利用者Id) の先頭60字）。
    static string RecipientId(string operationId, U u) => "ntf:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ManualNotificationService.NotificationKind + "|" + operationId + "|" + u.Id)))[..60];
    static string OpId(ManualNotificationResult r) => r.Sent!.Id;
    static string Addr(U u) => u.Id[2..] + "@example.invalid";

    // ---- 受付：受け取りが有効な人だけに行を作る ----
    static async Task AdmissionAsync()
    {
        await using var e = await Env.StartAsync();
        var a = (await e.SeedAttendee("a", device: false)).User; var b = (await e.SeedAttendee("b", device: false)).User; var c = (await e.SeedAttendee("c", device: false)).User;
        var dup = (await e.SeedAttendee("dup", device: false)).User;
        await e.MailOptIn(a); await e.MailOptIn(dup); await e.MailOptIn(c);
        await e.Db(async d => { d.Set<UserNotificationPreference>().Add(new UserNotificationPreference { UserId = "u-b", ManualMailOptedIn = false, Version = 1 }); await d.SaveChangesAsync(); }); // 明示的にオフ
        await e.Sql("UPDATE \"AspNetUsers\" SET \"Enabled\"=0 WHERE \"Id\"={0}", c.Id); // 受付の時点で無効＝宛先に入らない
        // 同じ人を観覧者と演奏者の両方で登録しても、宛先は1人1行。
        var r0 = await e.Send(mail: false);
        Check(r0.Status == ManualNotificationStatus.Ok && (await Rows(e)).Count == 0 && (await Admissions(e)).Count == 0, "mail が false（省略）ならメールの Admission も配信行も作らない（従来と同じ）");
        var r = await e.Send(mail: true);
        var rows = await Rows(e); var adm = await Admissions(e);
        Check(r.Status == ManualNotificationStatus.Ok && adm.Count == 1 && adm[0].OperationId == OpId(r) && adm[0].Mode == "On" && adm[0].ExpiresAt == adm[0].AcceptedAt + Window, "mail:true で Admission を1行（Mode＝On・期限＝受付から24時間）");
        Check(rows.Select(x => x.RecipientId).Order().SequenceEqual(new[] { RecipientId(OpId(r), a), RecipientId(OpId(r), dup) }.Order()), "配信行は、受け取りを有効にしている有効な宛先だけ（オフの人・行なしの人・無効の人には作らない）");
        Check(rows.All(x => x.Status == "Pending" && x.Attempts == 0 && x.Due == adm[0].AcceptedAt && x.Expires == adm[0].ExpiresAt && x.Claim is null), "配信行は Pending・期日＝受付・期限＝Admission と同じ");
        Check(r.RecipientCount == 3 && r.Sent!.PushMode == "on", "応答の形・宛先人数（受信箱の宛先）はメールの有無で変わらない");
        var inbox = await e.Db(d => d.Messages.AsNoTracking().CountAsync());
        Check(inbox == 3 + 3, "受信箱へは受け取り設定に関わらず全員へ配信（mail:false の分も含めて 3+3）。実際：" + inbox);
        // 受け取る人が0人でも Admission は作る（配信行は0）。
        await e.MailOptIn(a, false); await e.MailOptIn(dup, false);
        var r2 = await e.Send(mail: true);
        Check(r2.Status == ManualNotificationStatus.Ok && (await Admissions(e)).Count == 2 && (await Rows(e)).Count == 2, "受け取る人が0人でも Admission は作り、配信行は作らない（失敗にしない）");
        // 強制送付（pushMode=force）はメールに効かない（強制のメールは T59）：受け取りを有効にした人だけに行を作り、Admission は On のまま。
        var before = (await Rows(e)).Count;
        var r3 = await e.Send(pushMode: ManualNotificationRules.ModeForced, forceReason: ReasonSentinel, mail: true);
        var forcedRows = (await Rows(e)).Where(x => x.RecipientId.Length > 0).ToList();
        Check((await Admissions(e)).Single(x => x.OperationId == OpId(r3)).Mode == "On" && forcedRows.Count == before && (await Admissions(e)).All(x => x.Mode == "On"), "強制送付＋mail:true：Admission は On のまま。受け取りを有効にした人がいなければ配信行は作らない（強制でも増えない）");
        // pushMode off でもメールだけは作れる（旧形式の「受信箱のみ」と組み合わせても矛盾しない）。
        await e.MailOptIn(a);
        var r4 = await e.Send(pushMode: ManualNotificationRules.ModeOff, mail: true);
        Check(r4.Status == ManualNotificationStatus.Ok && (await Rows(e)).Count(x => x.RecipientId == RecipientId(OpId(r4), a)) == 1 && (await e.Deliveries()).Count == 0, "Push を off にしてもメールは受け付ける（Push の行は作らない）");
        // 受付の主キーで同じ宛先へ二重に行を作れない。
        var twice = false;
        try { await e.Db(async d => { d.Set<ManualNotificationMailDelivery>().Add(new ManualNotificationMailDelivery { RecipientId = RecipientId(OpId(r4), a), Due = 1, Expires = 2 }); await d.SaveChangesAsync(); }); }
        catch (DbUpdateException) { twice = true; }
        Check(twice, "配信行の主キー（宛先ID）で、同じ宛先へ二重に行を作れない");
    }

    // ---- 送信直前の再確認 ----
    static async Task SendTimeRecheckAsync()
    {
        await using var e = await Env.StartAsync();
        var ok = (await e.SeedAttendee("ok", device: false)).User; var out1 = (await e.SeedAttendee("out", device: false)).User; var dis = (await e.SeedAttendee("dis", device: false)).User;
        var unc = (await e.SeedAttendee("unc", device: false)).User; var nomail = (await e.SeedAttendee("nomail", device: false)).User;
        foreach (var u in new[] { ok, out1, dis, unc, nomail }) await e.MailOptIn(u);
        var r = await e.Send(mail: true);
        var op = OpId(r);
        Check((await Rows(e)).Count == 5, "前提：5人に配信行");
        await e.MailOptIn(out1, false);                                                                 // 受付後に受け取りを無効にした
        await e.Sql("UPDATE \"AspNetUsers\" SET \"Enabled\"=0 WHERE \"Id\"={0}", dis.Id);               // 停止
        await e.Sql("UPDATE \"AspNetUsers\" SET \"EmailConfirmed\"=0 WHERE \"Id\"={0}", unc.Id);        // メール未確認
        await e.Sql("UPDATE \"AspNetUsers\" SET \"Email\"=NULL WHERE \"Id\"={0}", nomail.Id);           // アドレスなし
        await e.Sql("UPDATE \"AspNetUsers\" SET \"Email\"={0} WHERE \"Id\"={1}", "new-ok@example.invalid", ok.Id); // 送信時点のアドレスへ
        var m = new FakeMailSender();
        await Cycle(e, m);
        var rows = (await Rows(e)).ToDictionary(x => x.RecipientId);
        Check(m.Count == 1 && m.Calls.Single().To == "new-ok@example.invalid" && rows[RecipientId(op, ok)] is { Status: "Sent", Attempts: 1, Claim: null } , "送るのは送信時点でも有効な人だけ。宛先は送信時点の確認済みアドレス");
        Check(rows[RecipientId(op, out1)] is { Status: "Cancelled", Error: "OptedOut" }, "受付後に受け取りを無効にした人へは送らない（Cancelled）");
        Check(rows[RecipientId(op, dis)] is { Status: "Cancelled", Error: "User" } && rows[RecipientId(op, unc)] is { Status: "Cancelled", Error: "User" } && rows[RecipientId(op, nomail)] is { Status: "Cancelled", Error: "User" }, "停止・メール未確認・アドレスなしの人へは送らない（Cancelled・User）");
        // 見えなくなったイベント（一般の利用者に非公開）。
        var v = (await e.SeedAttendee("v", device: false)).User; await e.MailOptIn(v);
        var r2 = await e.Send(mail: true);
        await e.Sql("UPDATE \"SessionEvents\" SET \"ScheduledDate\"={0} WHERE \"Id\"={1}", "2031-01-01T00:00:00Z", Env.EventId);
        var m2 = new FakeMailSender();
        await Cycle(e, m2);
        var row2 = (await Rows(e)).Single(x => x.RecipientId == RecipientId(OpId(r2), v));
        Check(m2.Count == 0 && row2 is { Status: "Cancelled", Error: "NotVisible" }, "利用者に見えなくなったイベントのお知らせは送らず Cancelled（NotVisible）");
        // 受信箱の行・操作行が消えた（宛先行がない）場合は送らない。外部キーで消せないので、別の操作Idを装った行は作れないことも確認する。
        var dropped = false;
        try { await e.Sql("DELETE FROM \"ManualNotificationRecipients\" WHERE \"Id\"={0}", RecipientId(OpId(r2), v)); }
        catch (Microsoft.Data.Sqlite.SqliteException) { dropped = true; }
        Check(dropped, "配信行がある宛先行は外部キー（Restrict）で消せない");
    }

    // ---- 強制送付（pushMode=force）はメールに効かない（強制のメールと Q44=A の適用は T59） ----
    static async Task ForcedAsync()
    {
        await using var e = await Env.StartAsync();
        var no = (await e.SeedAttendee("no", device: false)).User; var yes = (await e.SeedAttendee("yes", device: false)).User;
        await e.MailOptIn(yes);
        var evAdmin = await e.SeedEventAdmin("eva");
        var r = await e.Send(pushMode: ManualNotificationRules.ModeForced, forceReason: ReasonSentinel, mail: true, actor: evAdmin, body: "連絡の本文");
        var rows0 = await Rows(e);
        Check(rows0.Count == 1 && rows0[0].RecipientId == RecipientId(OpId(r), yes) && (await Admissions(e)).Single().Mode == "On", "force＋mail:true：メールは受け取りを有効にした人（1人）だけに受け付ける。Admission は On");
        var m = new FakeMailSender();
        await Cycle(e, m);
        Check(m.Count == 1 && m.Calls.Single().To == Addr(yes), "受け取りを有効にしていない人（no）へは、強制送付でもメールを送らない");
        var body = m.Calls.Single().Body;
        Check(body.Contains("設定はいつでも変えられます") && !body.Contains("強制") && !body.Contains(ReasonSentinel) && !m.Calls.Single().Subject.Contains(ReasonSentinel), "本文に強制の注記・強制の理由を出さない（通常の説明のまま）");
        // 受付後に受け取りを無効にすれば、強制でも送らない。
        var r2 = await e.Send(pushMode: ManualNotificationRules.ModeForced, forceReason: ReasonSentinel, mail: true, actor: evAdmin);
        await e.MailOptIn(yes, false);
        var m2 = new FakeMailSender();
        await Cycle(e, m2);
        Check(m2.Count == 0 && (await Rows(e)).Single(x => x.RecipientId == RecipientId(OpId(r2), yes)) is { Status: "Cancelled", Error: "OptedOut" }, "強制でも、送信時点で受け取りを無効にした人へは送らない");
        // Forced の Admission が（手で）作られても、送信しない（このPRでは作る経路が無い。来ても安全側）。
        await e.MailOptIn(yes);
        var r4 = await e.Send(mail: true);
        await e.Sql("UPDATE \"ManualNotificationMailAdmissions\" SET \"Mode\"='Forced' WHERE \"OperationId\"={0}", OpId(r4));
        var m4 = new FakeMailSender();
        await Cycle(e, m4);
        Check(m4.Count == 0 && (await Rows(e)).Single(x => x.RecipientId == RecipientId(OpId(r4), yes)) is { Status: "Cancelled", Error: "Recipient" }, "Mode が On 以外の Admission の行は送らない（Forced を扱う経路は T59）");
    }

    // ---- 結果：再試行・期限・恒久失敗・未設定・lease切れ ----
    static async Task ResultsAsync()
    {
        await using var e = await Env.StartAsync();
        var a = (await e.SeedAttendee("a", device: false)).User; await e.MailOptIn(a);
        var r = await e.Send(mail: true);
        var id = RecipientId(OpId(r), a);
        var m = new FakeMailSender { Behavior = _ => EmailSendOutcome.TransientFailure };
        await Cycle(e, m);
        var row = (await Rows(e)).Single();
        Check(row.Status == "Pending" && row.Error == "Transient" && row.Attempts == 1 && row.Due == e.Clock.Unix + 60 && row.Claim is null, "一時的な失敗は Pending に戻し、60秒後へ（試行1回）");
        await Cycle(e, m);
        Check(m.Count == 1, "期日が来るまで再送しない");
        foreach (var (i, backoff) in new[] { 300, 900, 3600 }.Select((b, i) => (i, b)))
        {
            e.Clock.Advance(TimeSpan.FromSeconds((await Rows(e)).Single().Due - e.Clock.Unix));
            await Cycle(e, m);
            row = (await Rows(e)).Single();
            Check(row.Status == "Pending" && row.Attempts == i + 2 && row.Due == e.Clock.Unix + backoff, $"再試行 {i + 2} 回目の後は {backoff} 秒後へ（1／5／15／60分）");
        }
        e.Clock.Advance(TimeSpan.FromSeconds(row.Due - e.Clock.Unix));
        await Cycle(e, m);
        row = (await Rows(e)).Single();
        Check(row is { Status: "Failed", Error: "RetryLimit", Attempts: 5 } && m.Count == 5 && m.Calls.Select(x => x.MessageId).Distinct().Count() == 1, "試行5回で Failed（RetryLimit）。Message-ID は再試行でも同じ");
        e.Clock.Advance(TimeSpan.FromHours(2)); await Cycle(e, m);
        Check(m.Count == 5, "Failed の行は再び送らない");

        // 恒久失敗
        var p = (await e.SeedAttendee("p", device: false)).User; await e.MailOptIn(p);
        var rp = await e.Send(mail: true);
        var perm = new FakeMailSender { Behavior = x => x.Recipient == Addr(p) ? EmailSendOutcome.PermanentFailure : EmailSendOutcome.Accepted };
        await Cycle(e, perm);
        Check((await Rows(e)).Single(x => x.RecipientId == RecipientId(OpId(rp), p)) is { Status: "Failed", Error: "Permanent" }, "恒久失敗は Failed（Permanent）。再送しない");

        // 未設定（送信器なし）：成功にせず、試行を消費せず、期限で Cancelled（Expired）。
        var n = (await e.SeedAttendee("n", device: false)).User; await e.MailOptIn(n);
        var rn = await e.Send(mail: true);
        await e.NewWorker(mail: null).RunOnceAsync(CancellationToken.None);
        var nid = RecipientId(OpId(rn), n);
        Check((await Rows(e)).Single(x => x.RecipientId == nid) is { Status: "Pending", Error: "NotConfigured", Attempts: 0, SentAt: null }, "SMTP未設定は Pending のまま（NotConfigured）。試行を消費せず、送信済みにしない");
        e.Clock.Advance(TimeSpan.FromSeconds(Window + 1));
        var late = new FakeMailSender();
        await Cycle(e, late);
        Check(late.Count == 0 && (await Rows(e)).Single(x => x.RecipientId == nid) is { Status: "Cancelled", Error: "Expired", SentAt: null }, "期限（受付から24時間）を過ぎたら送らず Cancelled（Expired）");

        // 例外は Transient。内容は記録しない。lease切れの Sending は回復して送られる。
        var l = (await e.SeedAttendee("l", device: false)).User; await e.MailOptIn(l);
        var rl = await e.Send(mail: true);
        var lid = RecipientId(OpId(rl), l);
        await e.Sql("UPDATE \"ManualNotificationMailDeliveries\" SET \"Status\"='Sending', \"Claim\"='c', \"LeaseUntil\"={0}, \"Attempts\"=1 WHERE \"RecipientId\"={1}", e.Clock.Unix - 1, lid);
        var again = new FakeMailSender();
        await Cycle(e, again);
        Check(again.Calls.Count(x => x.To == Addr(l)) == 1 && (await Rows(e)).Single(x => x.RecipientId == lid) is { Status: "Sent", Attempts: 2 }, "lease切れの Sending は回復して送られる");
        var boom = (await e.SeedAttendee("boom", device: false)).User; await e.MailOptIn(boom);
        var rb = await e.Send(mail: true, body: Sentinel);
        var thrower = new FakeMailSender { Behavior = _ => throw new InvalidOperationException(Sentinel + " " + Addr(boom)) };
        await Cycle(e, thrower);
        var br = (await Rows(e)).Single(x => x.RecipientId == RecipientId(OpId(rb), boom));
        Check(br is { Status: "Pending", Error: "Transient" } && !e.Logs.Text.Contains(Sentinel) && !(br.Error ?? "").Contains(Sentinel), "送信器の例外は Transient として扱い、内容は保存・ログへ出さない");
        _ = id;
    }

    // ---- 二重送信しない ----
    static async Task NoDoubleSendAsync()
    {
        await using var e = await Env.StartAsync();
        var a = (await e.SeedAttendee("a", device: false)).User; var b = (await e.SeedAttendee("b", device: false)).User;
        await e.MailOptIn(a); await e.MailOptIn(b);
        var req = Guid.NewGuid().ToString("D");
        var r1 = await e.Send(requestId: req, mail: true);
        var r2 = await e.Send(requestId: req, mail: true);
        Check(r1.Status == ManualNotificationStatus.Ok && r2.Status == ManualNotificationStatus.Ok && OpId(r1) == OpId(r2) && (await Rows(e)).Count == 2 && (await Admissions(e)).Count == 1, "同じ requestId の再送は保存済みの結果を返し、Admission・配信行を増やさない");
        var conflict = await e.Send(requestId: req, mail: false);
        Check(conflict.Status == ManualNotificationStatus.Conflict && conflict.Code == "requestId" && (await Rows(e)).Count == 2, "mail だけ違う再送は 409 requestId（行を増やさない）");
        var m = new FakeMailSender();
        await Cycle(e, m); await Cycle(e, m);
        await Task.WhenAll(new[] { e.NewWorker(mail: m), e.NewWorker(mail: m), e.NewWorker(mail: m) }.Select(w => w.RunOnceAsync(CancellationToken.None)));
        await e.Send(requestId: req, mail: true); await Cycle(e, m);
        Check(m.Count == 2 && m.Calls.Select(x => x.MessageId).Distinct().Count() == 2, "周期の重なり・同時のワーカー・再送を経ても、宛先ごとに一度だけ送る（Message-ID は宛先ごとに別）");
        // 送信中（結果待ち）に別ワーカーが同じ行を取らない。
        var c = (await e.SeedAttendee("c", device: false)).User; await e.MailOptIn(c);
        await e.Send(mail: true);
        var gate = new TaskCompletionSource(); var entered = new TaskCompletionSource();
        var slow = new FakeMailSender { Hook = async _ => { entered.TrySetResult(); await gate.Task; } };
        var first = e.NewWorker(mail: slow).RunOnceAsync(CancellationToken.None);
        await entered.Task;
        var other = new FakeMailSender();
        await Cycle(e, other);
        gate.SetResult(); await first;
        Check(other.Count == 0 && slow.Count == 3 && (await Rows(e)).Count(x => x.Status == "Sent") == 5, "別のワーカーは送信中（claim済み）の行を取らず、二重に送らない");
    }

    // ---- 秘密（宛先・本文）が応答・監査・保存列・ログに出ない／文面 ----
    static async Task SecretsAsync()
    {
        await using var e = await Env.StartAsync();
        var a = (await e.SeedAttendee("sec", device: false)).User; await e.MailOptIn(a);
        var r = await e.Send(title: "件名" + Sentinel, mail: true, body: "本文 " + Sentinel + " https://example.invalid/x", pushMode: ManualNotificationRules.ModeForced, forceReason: ReasonSentinel);
        var m = new FakeMailSender();
        await Cycle(e, m);
        var call = m.Calls.Single();
        Check(!call.Body.Contains("強制") && call.Subject == "【SEM】件名" + Sentinel && call.Body.Contains("本文 " + Sentinel) && call.Body.Contains("合成イベント") && call.To == Addr(a), "件名・本文（Q43=A）・イベント名が載る");
        Check(!call.Body.Contains(ReasonSentinel) && !call.Body.Contains(e.Admin.Id) && !call.Body.Contains("合成 admin") && !call.Body.Contains(OpId(r)) && !call.Body.Contains("mno:") && !call.Body.Contains(a.Id) && !call.Body.Contains("合成 sec") && !call.Subject.Contains(ReasonSentinel), "強制の理由・操作者・内部ID・宛先本人の氏名・IDは文面に含めない");
        Check(!call.Body.Replace("https://example.invalid/x", "").Contains("http"), "固定文にURL（SEMのアドレス）を含めない（管理者が書いた本文のURLだけがそのまま残る）");
        var stored = await e.Db(async d =>
        {
            var rows = await d.Set<ManualNotificationMailDelivery>().AsNoTracking().ToListAsync();
            var adm = await d.Set<ManualNotificationMailAdmission>().AsNoTracking().ToListAsync();
            var audits = await d.Audits.AsNoTracking().ToListAsync();
            return string.Join("\n", rows.Select(x => $"{x.RecipientId}|{x.Due}|{x.Expires}|{x.Status}|{x.Attempts}|{x.Claim}|{x.LeaseUntil}|{x.SentAt}|{x.Error}"))
                + "\n" + string.Join("\n", adm.Select(x => $"{x.OperationId}|{x.Mode}|{x.AcceptedAt}|{x.ExpiresAt}"))
                + "\n" + string.Join("\n", audits.Select(x => $"{x.Id}|{x.ActorId}|{x.Action}|{x.EntityId}"));
        });
        foreach (var needle in new[] { "example.invalid", Sentinel, ReasonSentinel, "合成イベント" })
            Check(!stored.Contains(needle) && !e.Logs.Text.Contains(needle), "配信行・Admission・監査・ログへ宛先・件名・本文・理由・イベント名を出さない: " + needle);
        Check(r.Sent!.Mail && !System.Text.Json.JsonSerializer.Serialize(r.Sent).Contains("example.invalid") && System.Text.Json.JsonSerializer.Serialize(r.Sent).Split('"').Count(x => x.Contains("ail", StringComparison.OrdinalIgnoreCase)) == 1, "送信の結果（応答の元）のメール情報は mail（受け付けたか）の真偽だけで、宛先・人数を含めない（T58 PR-4）");
        // 文面の直接検査：件名に制御文字があれば例外（送信時は Failed＝Payload になる）。
        var threw = false;
        try { ManualNotificationMailComposer.Compose("x", "to@example.invalid", "t", "a\nb", "body"); } catch (ArgumentException) { threw = true; }
        Check(threw, "件名に改行があれば文面を作らない（ヘッダー注入の防止）");
        Check(ManualNotificationMailComposer.Compose("x", "to@example.invalid", "t", "s", "b").MessageId == ManualNotificationMailComposer.Compose("x", "to@example.invalid", "t", "s", "b").MessageId, "Message-ID は配信行のIdだけで決まる（再試行・文面の違いで変わらない）");
    }

    // ---- 他の通知経路（Push・業務メール・開始通知・ロールバックの知らせ）への非影響 ----
    static async Task OtherChannelsAsync()
    {
        await using var e = await Env.StartAsync();
        await e.ActivationOn();
        var (a, _, _) = await e.SeedAttendee("a");
        var (b, _, _) = await e.SeedAttendee("b");
        await e.MailOptIn(a);
        var withMail = await e.Send(mail: true);
        var noMail = await e.Send(mail: false);
        var all = await e.Deliveries();
        var recipients = await e.Db(d => d.Set<ManualNotificationRecipient>().AsNoTracking().ToListAsync());
        int PushCount(string op) => all.Count(x => recipients.Any(r => r.Id == x.RecipientId && r.OperationId == op));
        Check(PushCount(OpId(withMail)) == 2 && PushCount(OpId(noMail)) == 2, "mail の有無で Push の配信行は変わらない（どちらも宛先2人×端末1台）");
        var m = new FakeMailSender();
        await e.NewWorker(sender: e.Sender, mail: m).RunOnceAsync(CancellationToken.None);
        Check(e.Sender.Count == 4 && (await e.Deliveries()).All(x => x.State == "Accepted"), "Push はメールとは独立に全て送られる（メール経路の追加で変わらない）");
        Check(m.Count == 1 && m.Calls.Single().To == Addr(a), "メールは mail:true の操作で受け取りを有効にした人だけ（Push のオプトアウトとは独立）");
        // Push をオプトアウトした人も、メールを有効にしていればメールは届く（独立）。
        await e.OptOut(b); await e.MailOptIn(b);
        await e.Send(mail: true);
        var m2 = new FakeMailSender();
        await Cycle(e, m2);
        Check(m2.Calls.Select(x => x.To).Order().SequenceEqual(new[] { Addr(a), Addr(b) }.Order()), "Push のオプトアウトはメールに影響しない（逆も同じ）");
        // 他の配信表は触らない。
        var others = await e.Db(async d => (await d.Set<EventPushDelivery>().CountAsync(), await d.Set<EventMailDelivery>().CountAsync(), await d.Set<EventRollbackMail>().CountAsync(), await d.BusinessNotifications.CountAsync()));
        Check(others == (0, 0, 0, 0), "開催・準備・開始の配信・ロールバックの知らせ・業務メールの行を作らない");
    }

    // ---- 保持日数による削除 ----
    static async Task RetentionAsync()
    {
        await using var e = await Env.StartAsync();
        var users = new List<U>();
        for (var i = 0; i < 6; i++) { var u = (await e.SeedAttendee("r" + i, device: false)).User; await e.MailOptIn(u); users.Add(u); }
        var r = await e.Send(mail: true);
        var op = OpId(r);
        var now = e.Clock.Unix;
        string[] states = ["Sent", "Cancelled", "Failed", "Pending", "Sending", "Sent"];
        for (var i = 0; i < 6; i++)
        {
            var expires = i >= 3 ? now + 1000 : now - 100; // 完了3件だけ期限切れ。Pending・Sending・期限内の Sent は期限内
            await e.Sql("UPDATE \"ManualNotificationMailDeliveries\" SET \"Status\"={0}, \"Expires\"={1}, \"Claim\"={2}, \"LeaseUntil\"={3}, \"SentAt\"={4} WHERE \"RecipientId\"={5}",
                states[i], expires, states[i] == "Sending" ? "c" : null!, states[i] == "Sending" ? now + 100 : null!, states[i] == "Sent" ? now : null!, RecipientId(op, users[i]));
        }
        await e.Sql("UPDATE \"ManualNotificationMailDeliveries\" SET \"Due\"={0}", now + 5000); // どれも期日前（この周期で送られない）
        await e.Sql("INSERT OR REPLACE INTO \"ServiceSettings\" (\"Id\",\"Name\",\"Description\",\"RowVersion\",\"DeliveryRetentionDays\") VALUES (1,'合成','',1,0)");
        await Cycle(e, new FakeMailSender()); // 周期の最後に保持日数削除（0日＝期限を過ぎた完了行を残さない）
        var left = (await Rows(e)).Select(x => x.Status).Order().ToArray();
        Check(left.SequenceEqual(new[] { "Pending", "Sending", "Sent" }), "完了状態（Sent／Cancelled／Failed）かつ期限超過の行だけを削除し、Pending・Sending・期限内は残す");
        var kept = await e.Db(async d => (await d.Set<ManualNotificationMailAdmission>().CountAsync(), await d.Set<ManualNotificationOperation>().CountAsync(), await d.Set<ManualNotificationRecipient>().CountAsync(), await d.Messages.CountAsync()));
        Check(kept == (1, 1, 6, 6), "Admission・操作行・宛先行・受信箱は消さない");
        // 保持日数の設定（0日＝残さない・-1＝無制限）を通した周期の削除。
        await e.Sql("UPDATE \"ManualNotificationMailDeliveries\" SET \"Status\"='Sent', \"Claim\"=NULL, \"LeaseUntil\"=NULL, \"SentAt\"={0}, \"Expires\"={1}", now, now - 1);
        await e.Sql("UPDATE \"ServiceSettings\" SET \"DeliveryRetentionDays\"=-1 WHERE \"Id\"=1");
        await Cycle(e, new FakeMailSender());
        var unlimited = (await Rows(e)).Count;
        Check(unlimited == 3, "保持日数が無制限（-1）なら周期でも削除しない");
        await e.Sql("UPDATE \"ServiceSettings\" SET \"DeliveryRetentionDays\"=0 WHERE \"Id\"=1");
        await e.NewWorker(mail: new FakeMailSender()).RunOnceAsync(CancellationToken.None);
        Check((await Rows(e)).Count == 0, "保持日数0なら、周期の最後に完了済みの行を削除する");
    }
}
