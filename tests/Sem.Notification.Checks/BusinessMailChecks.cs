#pragma warning disable EF1002 // 表名は固定の検査用（利用者入力を含まない）
using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>偽のメール送信器。実SMTPへは接続しない。受け取った内容を記録する。</summary>
sealed class FakeMailSender : ISemEmailSender
{
    public Func<OutgoingEmail, EmailSendOutcome> Behavior = _ => EmailSendOutcome.Accepted;
    public Func<OutgoingEmail, Task>? Hook;
    public readonly ConcurrentQueue<(string MessageId, string To, string Subject, string Body)> Calls = new();
    public int Count => Calls.Count;
    /// <summary>日次ダイジェスト（WP25 PR⑪）も記録するか。既定は記録しない（登録・解除メールの検査の件数に混ぜない。ダイジェストの検査だけ true）。</summary>
    public bool IncludeDigest;
    public async Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken cancellationToken)
    {
        if (!IncludeDigest && mail.Subject.StartsWith("【SEM】日次ダイジェスト", StringComparison.Ordinal)) return EmailSendOutcome.Accepted;
        Calls.Enqueue((mail.MessageId, mail.Recipient, mail.Subject, mail.TextBody));
        if (Hook is not null) await Hook(mail);
        return Behavior(mail);
    }
}

/// <summary>
/// 登録・解除メール（WP25 PR⑩。送信側）の検査：<c>NotificationWorker.RunOnceAsync</c> の周期でのclaim／lease／再確認／再試行／確定、偽の <see cref="ISemEmailSender"/> と loopback の偽SMTP（実SMTP・実メールへは接続しない）。
/// 積む側（登録・解除の確定と同じトランザクション）は tests/Sem.EventEntry.Checks/BusinessMailChecks.cs。ここでは製品の <see cref="BusinessMailOutbox"/> で通知を積み、送信側だけを確かめる。
/// </summary>
static class BusinessMailChecks
{
    const int LeaseSecondsForCheck = 120; // NotificationWorker.LeaseSeconds と同じ
    const string Sentinel = "BMSENDSENTINEL-4d1b";
    static readonly TimeSpan Day = TimeSpan.FromHours(24);

    public static async Task RunAsync()
    {
        await ComposeAsync();
        await SendAsync();
        await ProxySendAsync();
        await ProxyAnswersSendAsync();
        await NotConfiguredAsync();
        await RetryAsync();
        await RechecksAsync();
        await LeaseAsync();
        await ConcurrencyAsync();
        await SmtpAsync();
        await WiringAsync();
    }

    static IDataProtector Protector(Env e) => e.Provider.GetRequiredService<IDataProtectionProvider>().CreateProtector(BusinessMailOutbox.ProtectorPurpose);

    /// <summary>操作記録（Register／Release）と通知を、製品の outbox で積む。戻り値は通知Id。</summary>
    static async Task<string> Seed(Env e, U user, string kind = "Register", string reason = "", string? id = null)
    {
        id ??= (kind == "Register" ? "reg:" : "rel:") + Guid.NewGuid().ToString("N");
        await e.Db(async d =>
        {
            d.RegistrationOperations.Add(new RegistrationOperation
            {
                Id = id, EventId = Env.EventId, ActorId = kind == "Register" ? user.Id : e.Admin.Id, SubjectId = user.Id, PhaseId = Env.EventId + ":view", Kind = kind, Reason = reason,
                At = ProfileQrService.Format(e.Clock.Now), RequestHash = "h", ResultJson = "[]"
            });
            await d.SaveChangesAsync();
            var ev = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == Env.EventId);
            Check(await BusinessMailOutbox.AddAsync(d, Protector(e), ev, kind, id, user.Id, reason, e.Clock.Now, CancellationToken.None), "（前提）通知を積めた");
            await d.SaveChangesAsync();
            await d.Database.ExecuteSqlRawAsync("UPDATE BusinessNotifications SET Due = {0} WHERE Id = {1}", e.Clock.Unix, id); // 集約の待ち（5分）を除いた、送信側の検査のための即時化
        });
        return id;
    }

    static Task<BusinessNotification> Row(Env e, string id) => e.Db(d => d.BusinessNotifications.AsNoTracking().SingleAsync(x => x.Id == id));
    static Task<int> Run(Env e, NotificationWorker w) => w.RunOnceAsync(CancellationToken.None);

    // ---- 文面：固定の日本語＋イベント名＋日時（日本時間）＋（解除は理由）だけ ----
    static async Task ComposeAsync()
    {
        var p = new BusinessMailOutbox.Payload(1, "someone@example.invalid", "合成イベント", "2026-10-25T00:00:00Z", "");
        var reg = BusinessMailComposer.Compose("reg:x", "Register", p);
        Check(reg.Subject == "【SEM】演奏登録を受け付けました：合成イベント" && reg.Recipient == "someone@example.invalid" && reg.MessageId == SemMessageId.For("sem-business-mail", "reg:x"), "登録メールの件名・宛先・Message-ID");
        Check(reg.TextBody.Contains("演奏登録を受け付けました") && reg.TextBody.Contains("イベント：合成イベント") && reg.TextBody.Contains("開催日時：2026年10月25日（日）09:00（日本時間）") && !reg.TextBody.Contains("解除"), "登録メールの本文：固定文言・イベント名・日本時間の日時（理由・解除の文言なし）");
        var rel = BusinessMailComposer.Compose("rel:x/0", "Release", p with { Reason = Sentinel + "\n二行目" });
        Check(rel.Subject == "【SEM】演奏登録を解除しました：合成イベント" && rel.TextBody.Contains("解除されました") && rel.TextBody.Contains("解除の理由：\n" + Sentinel + "\n二行目"), "解除メールの件名・本文に理由を含める");
        Check(BusinessMailComposer.Compose("rel:x/0", "Release", p).TextBody.Contains("解除の理由") == false, "理由が空なら理由の欄を出さない");
        foreach (var mail in new[] { reg, rel })
            Check(!mail.TextBody.Contains("http") && !mail.TextBody.Contains("@") && !mail.TextBody.Contains("合成 "), "本文にURL・メールアドレス・氏名を含めない（個人情報の混入を最小に）");
        Check(BusinessMailComposer.Compose("a", "Register", p with { At = "broken" }).TextBody.Contains("開催日時") == false, "日時が読めなければ日時の欄を出さない（誤った日時を出さない）");
        try { BusinessMailComposer.Compose("a", "Register", p with { Title = "a\r\nBcc: x@example.invalid" }); Check(false, "件名の改行は拒否される"); } catch (ArgumentException) { Check(true, "件名の改行（ヘッダー注入）は OutgoingEmail が拒否する"); }
        Check(BusinessMailOutbox.Clean("a\r\nb\tc ") == "a  b c", "積む時にイベント名の制御文字は空白にする");

        // 曲とパート：本文だけ（件名は変えない）。行が無ければ節を作らない
        var songs = p with { Songs = ["合成の曲1：ボーカル、ギター", "合成の曲2：ギター"] };
        var withSongs = BusinessMailComposer.Compose("reg:x", "Register", songs);
        Check(withSongs.Subject == reg.Subject && withSongs.TextBody.Contains("\n登録した曲とパート：\n合成の曲1：ボーカル、ギター\n合成の曲2：ギター\n\n現在の登録状況") && !withSongs.TextBody.Contains("省略"), "登録メール：曲ごとに1行（件名は従来どおり）");
        Check(BusinessMailComposer.Compose("rel:x/0", "Release", songs with { Reason = "理由" }).TextBody.Contains("\n解除された曲とパート：\n合成の曲1：ボーカル、ギター\n合成の曲2：ギター\n\n解除の理由：\n理由\n"), "解除メール：解除された曲とパートの節");
        Check(BusinessMailComposer.Compose("a", "Register", songs with { More = 3 }).TextBody.Contains("合成の曲2：ギター\nほか3曲は省略しました。\n"), "省略した曲数を示す");
        Check(!reg.TextBody.Contains("曲とパート") && !rel.TextBody.Contains("曲とパート"), "曲の行が無い payload は従来の本文のまま");
        Check(!BusinessMailComposer.Compose("a", "Answers", songs with { Op = "ProxyAnswers", By = "合成管理者" }).TextBody.Contains("曲とパート"), "回答更新のメールは変えない");

        await using var e = await Env.StartAsync();
        BusinessMailOutbox.Payload? Stored(string json) => BusinessMailOutbox.Open(Protector(e), Protector(e).Protect(json));
        const string old = "{\"V\":1,\"To\":\"someone@example.invalid\",\"Title\":\"t\",\"At\":\"2026-10-25T00:00:00Z\",\"Reason\":\"\"";
        Check(Stored(old + "}") is { Songs: null, More: 0 }, "曲の項目が無い積み済み payload は従来どおり読める");
        Check(Stored(old + ",\"Songs\":[\"a：b\"],\"More\":1}") is { More: 1, Songs.Length: 1 }, "曲の項目を持つ payload は読める");
        Check(Stored(old + ",\"Songs\":[\"a\\nb\"]}") is null && Stored(old + ",\"Songs\":[null]}") is null && Stored(old + ",\"More\":-1}") is null, "改行・null を含む行や負の件数は壊れた payload");
        Check(BusinessMailOutbox.Open(Protector(e), "garbage") is null, "壊れた payload は null");
    }

    // ---- 送信：Pending → Sent。1回だけ・本人宛・Message-ID・保存列へ平文を出さない ----
    static async Task SendAsync()
    {
        await using var e = await Env.StartAsync();
        var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
        var ua = await e.SeedUser("ma"); var ub = await e.SeedUser("mb");
        var r1 = await Seed(e, ua); var r2 = await Seed(e, ub, "Release", Sentinel + " 理由");
        Check(await Run(e, w) == 2 && mail.Count == 2, "Pending の2通を1周期で送る");
        var calls = mail.Calls.ToDictionary(c => c.MessageId);
        Check(calls.Count == 2 && calls[SemMessageId.For("sem-business-mail", r1)].To == "ma@example.invalid" && calls[SemMessageId.For("sem-business-mail", r2)].To == "mb@example.invalid", "宛先は積んだ本人のメールだけ（他人へ送らない）・Message-IDは通知Idから決まる");
        Check(calls[SemMessageId.For("sem-business-mail", r1)].Subject.StartsWith("【SEM】演奏登録を受け付けました") && !calls[SemMessageId.For("sem-business-mail", r1)].Body.Contains(Sentinel) &&
              calls[SemMessageId.For("sem-business-mail", r2)].Subject.StartsWith("【SEM】演奏登録を解除しました") && calls[SemMessageId.For("sem-business-mail", r2)].Body.Contains(Sentinel + " 理由"), "登録は理由なし・解除は理由つき");
        foreach (var id in new[] { r1, r2 })
        {
            var r = await Row(e, id);
            Check(r.Status == "Sent" && r.Attempts == 1 && r.SentAt == e.Clock.Unix && r.Claim is null && r.LeaseUntil is null && r.Error is null, "Sent：送信時刻を記録・claim解除・試行1回・Errorなし");
        }
        e.Clock.Advance(TimeSpan.FromHours(1));
        Check(await Run(e, w) == 0 && mail.Count == 2, "Sent は再送しない");
        var stored = await e.Db(async d => string.Join("\n", (await d.BusinessNotifications.AsNoTracking().ToListAsync()).Select(x => string.Join("|", x.Id, x.EventId, x.UserId, x.Kind, x.CreatedAt, x.Status, x.Error, x.Claim, x.ProtectedPayload)).Concat(await d.Audits.AsNoTracking().Select(a => a.Id + a.Action + a.EntityId).ToListAsync())));
        foreach (var needle in new[] { "example.invalid", Sentinel, "合成イベント", "受け付けました" }) Check(!stored.Contains(needle) && !e.Logs.Text.Contains(needle), "保存列・監査・ログへ宛先・理由・件名・本文を出さない: " + needle);
        Check(!await e.Db(d => d.Audits.AnyAsync()), "送信は監査行を増やさない");
    }

    // ---- 代理登録（Kind=Register＋payload の Op/By）：既存の再確認（Kind一致・Subject＝宛先）を通り、代理用の文面で本人へ送られる。理由の本文は出す（QPROXY2） ----
    static async Task ProxySendAsync()
    {
        await using var e = await Env.StartAsync();
        var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
        var ua = await e.SeedUser("pa");
        var id = "prg:" + Guid.NewGuid().ToString("N");
        await e.Db(async d =>
        {
            d.RegistrationOperations.Add(new RegistrationOperation
            {
                Id = id, EventId = Env.EventId, ActorId = e.Admin.Id, SubjectId = ua.Id, PhaseId = Env.EventId + ":view", Kind = "Register", Reason = Sentinel + " 代理の理由",
                At = ProfileQrService.Format(e.Clock.Now), RequestHash = "h", ResultJson = "[]"
            });
            await d.SaveChangesAsync();
            var ev = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == Env.EventId);
            Check(await BusinessMailOutbox.AddAsync(d, Protector(e), ev, "Register", id, ua.Id, Sentinel + " 代理の理由", e.Clock.Now, CancellationToken.None, proxyBy: "合成 代理管理者"), "（前提）代理登録の通知を積めた");
            await d.SaveChangesAsync();
            await d.Database.ExecuteSqlRawAsync("UPDATE BusinessNotifications SET Due = {0} WHERE Id = {1}", e.Clock.Unix, id); // 集約の待ち（5分）を除いた、送信側の検査のための即時化
        });
        var p = BusinessMailOutbox.Open(Protector(e), (await Row(e, id)).ProtectedPayload);
        Check(p is { Op: "ProxyRegister", By: "合成 代理管理者", Reason: var rsn } && rsn == Sentinel + " 代理の理由", "payload は代理の印・変更者名・管理者が入力した理由の本文を持つ");
        Check(await Run(e, w) == 1 && mail.Count == 1, "代理登録の通知も既存の再確認を通って1通送られる");
        var sent = mail.Calls.Single();
        Check(sent.To == "pa@example.invalid" && sent.MessageId == SemMessageId.For("sem-business-mail", id) && sent.Subject.StartsWith("【SEM】管理者があなたの演奏登録を行いました") &&
              sent.Body.Contains("合成 代理管理者 さん（管理者）が、あなたの代わりに演奏登録を行いました。") && sent.Body.Contains("操作日時：") && sent.Body.Contains("管理者が入力した理由：\n" + Sentinel + " 代理の理由\n") && !sent.Subject.Contains(Sentinel), "代理用の件名・本文（変更者名・操作日時・理由の本文あり）");
        Check((await Row(e, id)).Status == "Sent", "Sent になる");
        // 旧形式の payload（By・Op なし）は従来どおり読める。Op だけある・未知の Op は壊れた payload として扱う
        var protector = Protector(e);
        string Seal(string json) => protector.Protect(json);
        Check(BusinessMailOutbox.Open(protector, Seal("{\"V\":1,\"To\":\"x@example.invalid\",\"Title\":\"t\",\"At\":\"2026-10-25T00:00:00Z\",\"Reason\":\"\"}")) is { Op: null, By: null }, "旧形式の payload（By・Op なし）は読める");
        Check(BusinessMailOutbox.Open(protector, Seal("{\"V\":1,\"To\":\"x@example.invalid\",\"Title\":\"t\",\"At\":\"2026-10-25T00:00:00Z\",\"Reason\":\"\",\"Op\":\"ProxyRegister\"}")) is null, "代理の印があって変更者名が無い payload は壊れた扱い");
        Check(BusinessMailOutbox.Open(protector, Seal("{\"V\":1,\"To\":\"x@example.invalid\",\"Title\":\"t\",\"At\":\"2026-10-25T00:00:00Z\",\"Reason\":\"\",\"By\":\"b\",\"Op\":\"Unknown\"}")) is null, "未知の Op は壊れた扱い（誤った文面で送らない）");
    }

    // ---- 代理の回答更新（Kind=Answers＋payload の Op=ProxyAnswers。代理登録の設計書 PR④）：操作記録の Kind（Answers）との一致確認を通り、代理用の文面で本人へ送られる。
    // 理由・回答の値は出さない。操作記録の Kind が違えば（一致確認）送らず Cancelled。Kind と Op の組が合わない payload は送らず Failed。 ----
    static async Task ProxyAnswersSendAsync()
    {
        await using var e = await Env.StartAsync();
        var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
        var ua = await e.SeedUser("qa"); var ub = await e.SeedUser("qb"); var uc = await e.SeedUser("qc");
        async Task<string> Queue(U u, string opKind, string? by = "合成 代理管理者")
        {
            var id = "pra:" + Guid.NewGuid().ToString("N");
            await e.Db(async d =>
            {
                d.RegistrationOperations.Add(new RegistrationOperation
                {
                    Id = id, EventId = Env.EventId, ActorId = e.Admin.Id, SubjectId = u.Id, PhaseId = Env.EventId + ":view", Kind = opKind, Reason = Sentinel + " 代理の理由",
                    At = ProfileQrService.Format(e.Clock.Now), RequestHash = "h", ResultJson = "{\"changed\":1}"
                });
                await d.SaveChangesAsync();
                var ev = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == Env.EventId);
                Check(await BusinessMailOutbox.AddAsync(d, Protector(e), ev, "Answers", id, u.Id, Sentinel + " 代理の理由", e.Clock.Now, CancellationToken.None, proxyBy: by), "（前提）代理の回答更新の通知を積めた");
                await d.SaveChangesAsync();
                await d.Database.ExecuteSqlRawAsync("UPDATE BusinessNotifications SET Due = {0} WHERE Id = {1}", e.Clock.Unix, id); // 集約の待ち（5分）を除いた、送信側の検査のための即時化
            });
            return id;
        }
        var id = await Queue(ua, "Answers");
        var row = await Row(e, id);
        var p = BusinessMailOutbox.Open(Protector(e), row.ProtectedPayload);
        Check(row.Kind == "Answers" && p is { Op: "ProxyAnswers", By: "合成 代理管理者", Reason: "" } && p.On is not null, "Kind=Answers の行・payload は代理の印（ProxyAnswers）・変更者名・操作時刻を持ち、理由の本文は持たない");
        Check(await Run(e, w) == 1 && mail.Count == 1, "代理の回答更新の通知も既存の再確認（操作記録の Kind 一致・Subject＝宛先）を通って1通送られる");
        var sent = mail.Calls.Single();
        Check(sent.To == "qa@example.invalid" && sent.MessageId == SemMessageId.For("sem-business-mail", id) && sent.Subject.StartsWith("【SEM】管理者があなたの回答を更新しました：") &&
              sent.Body.Contains("合成 代理管理者 さん（管理者）が、あなたの代わりに設問への回答を更新しました。") && sent.Body.Contains("種類：代理による回答の更新") && sent.Body.Contains("操作日時：") &&
              !sent.Body.Contains(Sentinel) && !sent.Body.Contains("理由") && !sent.Body.Contains("http"), "代理の回答更新用の件名・本文（変更者名・種別・操作日時あり・理由なし）");
        Check((await Row(e, id)).Status == "Sent", "Sent になる");
        // 操作記録の Kind が通知の Kind と違う（Answers の通知に Register の操作記録）なら送らない（一致確認は壊さない）
        var mismatch = await Queue(ub, "Register");
        Check(await Run(e, w) == 1 && mail.Count == 1 && (await Row(e, mismatch)) is { Status: "Cancelled", Error: "Operation" }, "操作記録の Kind が Answers でなければ送らず Cancelled（Operation）");
        // 本人の回答更新（代理でない）では Answers の通知を積まない
        await e.Db(async d =>
        {
            var ev = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == Env.EventId);
            Check(!await BusinessMailOutbox.AddAsync(d, Protector(e), ev, "Answers", "ans:none", uc.Id, "", e.Clock.Now, CancellationToken.None) && !d.ChangeTracker.HasChanges(), "代理でない回答更新（変更者名なし）は Answers の通知を積まない");
        });
        // Kind と Op の組が合わない payload は誤った文面で送らない（Failed）
        var protector = Protector(e);
        var bad = await Queue(uc, "Answers");
        var wrong = BusinessMailOutbox.Open(protector, (await Row(e, bad)).ProtectedPayload)! with { Op = "ProxyRegister" };
        await e.Sql("UPDATE BusinessNotifications SET ProtectedPayload = {1} WHERE Id = {0}", bad, protector.Protect(System.Text.Json.JsonSerializer.Serialize(wrong)));
        Check(await Run(e, w) == 1 && mail.Count == 1 && (await Row(e, bad)) is { Status: "Failed", Error: "Payload" }, "Kind=Answers に ProxyRegister の印（組が合わない）は送らず Failed（Payload）");
        Check(BusinessMailOutbox.Open(protector, protector.Protect("{\"V\":1,\"To\":\"x@example.invalid\",\"Title\":\"t\",\"At\":\"2026-10-25T00:00:00Z\",\"Reason\":\"\",\"Op\":\"ProxyAnswers\"}")) is null, "ProxyAnswers の印があって変更者名が無い payload は壊れた扱い");
    }

    // ---- SMTP未設定（NotConfigured）は成功にしない：Pending のまま、試行を消費せず、期限で打ち切る ----
    static async Task NotConfiguredAsync()
    {
        foreach (var variant in new[] { "disabled", "none", "fake" })
        {
            await using var e = await Env.StartAsync();
            var ua = await e.SeedUser("mc"); var id = await Seed(e, ua);
            var fake = new FakeMailSender { Behavior = _ => EmailSendOutcome.NotConfigured };
            var w = variant switch { "disabled" => e.NewWorker(mail: new DisabledEmailSender()), "none" => e.NewWorker(), _ => e.NewWorker(mail: fake) }; // none＝送信器の登録なし（DisabledEmailSender と同じ）
            await Run(e, w);
            var r = await Row(e, id);
            Check(r.Status == "Pending" && r.Attempts == 0 && r.Due == e.Clock.Unix + 60 && r.Error == "NotConfigured" && r.SentAt is null && r.Claim is null, variant + "：NotConfigured は成功にしない・Pending のまま・試行を消費しない・1分後へ");
            await Run(e, w);
            Check((await Row(e, id)).Due == e.Clock.Unix + 60 && (await Row(e, id)).Attempts == 0, variant + "：期日前は何もしない");
            for (var i = 0; i < 5; i++) { e.Clock.Advance(TimeSpan.FromSeconds(61)); await Run(e, w); }
            r = await Row(e, id);
            Check(r.Status == "Pending" && r.Attempts == 0 && r.SentAt is null, variant + "：SMTP未設定の間は何度周期が来ても Pending（試行は増えず、Sent にならない）");
            e.Clock.Advance(Day); await Run(e, w);
            r = await Row(e, id);
            Check(r.Status == "Failed" && r.Error == "Expired" && r.SentAt is null && r.Claim is null && await e.Db(d => d.BusinessNotifications.CountAsync(x => x.Status == "Sent")) == 0, variant + "：作成から24時間で打ち切る（Failed＝Expired。遅れて送らず、成功にもしない）");
        }
        {   // 偽の送信器が NotConfigured を返し、設定後（Accepted）に送れる
            await using var e = await Env.StartAsync();
            var ua = await e.SeedUser("md"); var id = await Seed(e, ua);
            var mail = new FakeMailSender { Behavior = _ => EmailSendOutcome.NotConfigured }; var w = e.NewWorker(mail: mail);
            await Run(e, w); mail.Behavior = _ => EmailSendOutcome.Accepted; e.Clock.Advance(TimeSpan.FromSeconds(61)); await Run(e, w);
            Check((await Row(e, id)).Status == "Sent" && mail.Count == 2 && mail.Calls.Select(c => c.MessageId).Distinct().Count() == 1, "設定が整えば（期限内なら）送る。Message-IDは同じ");
        }
    }

    // ---- 再試行：Transient はバックオフ（1・5・15・60分）で5回まで・Message-ID一定／Permanent は打切り／送信器の例外は Transient ----
    static async Task RetryAsync()
    {
        {
            await using var e = await Env.StartAsync();
            var ua = await e.SeedUser("me"); var id = await Seed(e, ua);
            var mail = new FakeMailSender { Behavior = _ => EmailSendOutcome.TransientFailure }; var w = e.NewWorker(mail: mail);
            var waits = new[] { 60, 300, 900, 3600 };
            for (var i = 0; i < 4; i++)
            {
                await Run(e, w);
                var r = await Row(e, id);
                Check(r.Status == "Pending" && r.Attempts == i + 1 && r.Error == "Transient" && r.Due == e.Clock.Unix + waits[i] && r.Claim is null && r.SentAt is null, $"Transient {i + 1}回目：試行を消費しバックオフ（{waits[i]}秒後）へ");
                var count = mail.Count; e.Clock.Advance(TimeSpan.FromSeconds(waits[i] - 1)); await Run(e, w);
                Check(mail.Count == count, "期日前は再送しない");
                e.Clock.Advance(TimeSpan.FromSeconds(1));
            }
            await Run(e, w);
            var last = await Row(e, id);
            Check(last.Status == "Failed" && last.Attempts == 5 && last.Error == "RetryLimit" && mail.Count == 5, "試行5回で Failed（RetryLimit）");
            e.Clock.Advance(Day); await Run(e, w);
            Check(mail.Count == 5 && mail.Calls.Select(c => c.MessageId).Distinct().Count() == 1 && mail.Calls.All(c => c.MessageId == SemMessageId.For("sem-business-mail", id)) && mail.Calls.Select(c => c.Body).Distinct().Count() == 1, "再試行でも Message-ID・本文は同じ。打切り後は送らない");
        }
        {
            await using var e = await Env.StartAsync();
            var ua = await e.SeedUser("mf"); var id = await Seed(e, ua);
            var mail = new FakeMailSender { Behavior = _ => EmailSendOutcome.PermanentFailure }; var w = e.NewWorker(mail: mail);
            await Run(e, w); e.Clock.Advance(TimeSpan.FromHours(2)); await Run(e, w);
            var r = await Row(e, id);
            Check(r.Status == "Failed" && r.Error == "Permanent" && r.Attempts == 1 && mail.Count == 1 && r.SentAt is null, "Permanent：Failed・再試行しない");
        }
        {
            await using var e = await Env.StartAsync();
            var ua = await e.SeedUser("mg"); var id = await Seed(e, ua);
            var mail = new FakeMailSender { Behavior = _ => throw new InvalidOperationException("synthetic") }; var w = e.NewWorker(mail: mail);
            await Run(e, w);
            var r = await Row(e, id);
            Check(r.Status == "Pending" && r.Error == "Transient" && r.Attempts == 1 && !e.Logs.Text.Contains("synthetic"), "送信器の例外は Transient として扱い、内容は記録しない");
        }
        {
            // 送信器が受理した直後に、結果（Sent）の保存がDBの失敗（空き容量不足など）で通らない場合：結果不明として扱い、lease切れの後に同じ Message-ID で再送する。
            // 受理の重複はあり得る（at-least-once。送信側で exactly-once にはできない）が、同じ Message-ID なので受信側は重複と判別できる。失われない・無限に送り続けない。
            await using var e = await Env.StartAsync();
            var ua = await e.SeedUser("mh"); var id = await Seed(e, ua);
            var armed = false; var mail = new FakeMailSender { Behavior = _ => { if (!armed) { armed = true; e.Sql("CREATE TRIGGER fail_sent BEFORE UPDATE ON \"BusinessNotifications\" WHEN NEW.\"Status\"='Sent' BEGIN SELECT RAISE(ABORT, 'simulated disk full'); END;").GetAwaiter().GetResult(); } return EmailSendOutcome.Accepted; } };
            var w = e.NewWorker(mail: mail);
            var threw = false; try { await Run(e, w); } catch { threw = true; }
            var stuck = await Row(e, id);
            Check(threw && mail.Count == 1 && stuck.Status == "Sending" && stuck.SentAt is null && stuck.Attempts == 1, "受理後に結果を保存できないと、1通は送信済みだが記録は「送信中」のまま残る（周期の呼び出しは失敗し、次の周期でやり直す）");
            e.Clock.Advance(TimeSpan.FromSeconds(LeaseSecondsForCheck - 1)); try { await Run(e, w); } catch { }
            Check(mail.Count == 1, "lease内は再送しない（実行中の別ワーカーと二重にしない）");
            await e.Sql("DROP TRIGGER fail_sent"); e.Clock.Advance(TimeSpan.FromSeconds(2));
            await Run(e, w);
            var done = await Row(e, id);
            Check(mail.Count == 2 && done.Status == "Sent" && done.SentAt is not null && done.Attempts == 2 && mail.Calls.Select(c => c.MessageId).Distinct().Count() == 1 && mail.Calls.First().MessageId == SemMessageId.For("sem-business-mail", id), "保存の失敗が直った後、lease切れで再送され Sent になる（同じ Message-ID。受理の重複は1回だけ）");
            e.Clock.Advance(Day); await Run(e, w);
            Check(mail.Count == 2, "Sent になった後は再送しない");
        }
    }

    // ---- 送信直前の再確認：満たさなければ送らず Cancelled／Failed ----
    static async Task RechecksAsync()
    {
        async Task Case(string label, Func<Env, U, string, Task> change, string status, string error)
        {
            await using var e = await Env.StartAsync();
            var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
            var ua = await e.SeedUser("mh"); var id = await Seed(e, ua); var other = await e.SeedUser("mi"); var otherId = await Seed(e, other);
            await change(e, ua, id);
            await Run(e, w);
            var r = await Row(e, id);
            Check(r.Status == status && r.Error == error && r.SentAt is null && r.Claim is null && mail.Calls.All(c => c.To != "mh@example.invalid"), label + "：送らず " + status + "（" + error + "）");
            Check((await Row(e, otherId)).Status == "Sent" && mail.Count == (status is "Cancelled" or "Failed" ? 1 : 2), label + "：他の人の通知は影響を受けない");
        }
        await Case("利用者が停止", (e, u, _) => e.Sql("UPDATE AspNetUsers SET Enabled = 0 WHERE Id = {0}", u.Id), "Cancelled", "User");
        await Case("メール未確認", (e, u, _) => e.Sql("UPDATE AspNetUsers SET EmailConfirmed = 0 WHERE Id = {0}", u.Id), "Cancelled", "User");
        await Case("メールなし", (e, u, _) => e.Sql("UPDATE AspNetUsers SET Email = NULL WHERE Id = {0}", u.Id), "Cancelled", "User");
        await Case("宛先メールが変わった", (e, u, _) => e.Sql("UPDATE AspNetUsers SET Email = 'changed@example.invalid', NormalizedEmail = 'CHANGED@EXAMPLE.INVALID' WHERE Id = {0}", u.Id), "Cancelled", "EmailChanged");
        await Case("操作の種類が違う（取り消された）", (e, _, id) => e.Sql("UPDATE RegistrationOperations SET Kind = 'Spectate' WHERE Id = {0}", id), "Cancelled", "Operation");
        await Case("操作の対象者が違う", (e, _, id) => e.Sql("UPDATE RegistrationOperations SET SubjectId = {1} WHERE Id = {0}", id, e.Admin.Id), "Cancelled", "Operation");
        await Case("payload が壊れた", (e, _, id) => e.Sql("UPDATE BusinessNotifications SET ProtectedPayload = 'garbage' WHERE Id = {0}", id), "Failed", "Payload");
        await Case("別の用途の鍵で保護された payload", async (e, u, id) =>
        {
            var wrong = e.Provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("SEM.Other.v1").Protect("{\"V\":1,\"To\":\"mh@example.invalid\",\"Title\":\"x\",\"At\":\"x\",\"Reason\":\"\"}");
            await e.Sql("UPDATE BusinessNotifications SET ProtectedPayload = {1} WHERE Id = {0}", id, wrong);
        }, "Failed", "Payload");
        await Case("宛先に使えない値（改行）", async (e, u, id) =>
        {
            var bad = Protector(e).Protect("{\"V\":1,\"To\":\"mh@example.invalid\",\"Title\":\"a\\r\\nBcc: x\",\"At\":\"x\",\"Reason\":\"\"}");
            await e.Sql("UPDATE BusinessNotifications SET ProtectedPayload = {1} WHERE Id = {0}", id, bad);
        }, "Failed", "Payload");
        {   // 大文字小文字だけの違いは同じ宛先として送る
            await using var e = await Env.StartAsync();
            var mail = new FakeMailSender(); var ua = await e.SeedUser("mh"); var id = await Seed(e, ua);
            await e.Sql("UPDATE AspNetUsers SET Email = 'MH@Example.Invalid' WHERE Id = {0}", ua.Id);
            await Run(e, e.NewWorker(mail: mail));
            Check((await Row(e, id)).Status == "Sent" && mail.Count == 1, "宛先の大文字小文字だけの違いは同じ宛先として送る");
        }
    }

    // ---- lease：切れた Sending は Pending へ戻り再送を許容する（試行上限なら Failed）。claim が一致しない確定は何もしない ----
    static async Task LeaseAsync()
    {
        await using var e = await Env.StartAsync();
        var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
        var ua = await e.SeedUser("mk"); var ub = await e.SeedUser("ml"); var uc = await e.SeedUser("mm");
        var a = await Seed(e, ua); var b = await Seed(e, ub); var c = await Seed(e, uc);
        var now = e.Clock.Unix;
        await e.Sql("UPDATE BusinessNotifications SET Status='Sending', Claim='x', LeaseUntil={1}, Attempts=1 WHERE Id={0}", a, now - 1);
        await e.Sql("UPDATE BusinessNotifications SET Status='Sending', Claim='y', LeaseUntil={1}, Attempts=5 WHERE Id={0}", b, now - 1);
        await e.Sql("UPDATE BusinessNotifications SET Status='Sending', Claim='z', LeaseUntil={1}, Attempts=1 WHERE Id={0}", c, now + 100);
        await Run(e, w);
        var ra = await Row(e, a); var rb = await Row(e, b); var rc = await Row(e, c);
        Check(ra.Status == "Sent" && ra.Attempts == 2 && mail.Calls.Count(x => x.To == "mk@example.invalid") == 1, "lease切れ（結果不明）は Pending へ戻して再送する（受理の重複はあり得る）");
        Check(rb.Status == "Failed" && rb.Error == "RetryLimit" && rb.Claim is null && mail.Calls.All(x => x.To != "ml@example.invalid"), "lease切れで試行が上限なら Failed（送らない）");
        Check(rc.Status == "Sending" && rc.Claim == "z" && mail.Calls.All(x => x.To != "mm@example.invalid"), "lease内の Sending には触れない（他のワーカーが処理中）");
        // 送信中に lease が切れて他へ移った行は、自分の確定で上書きしない
        await using var e2 = await Env.StartAsync();
        var ud = await e2.SeedUser("mn"); var d1 = await Seed(e2, ud);
        var gate = new FakeMailSender { Hook = async _ => await e2.Sql("UPDATE BusinessNotifications SET Claim = 'other', LeaseUntil = LeaseUntil + 500 WHERE Id = {0}", d1) };
        await Run(e2, e2.NewWorker(mail: gate));
        var rd = await Row(e2, d1);
        Check(rd.Status == "Sending" && rd.Claim == "other" && rd.SentAt is null, "claim が一致しない確定は何もしない（他のワーカーの行を上書きしない）");
    }

    // ---- 並列：複数ワーカーが同時に動いても、各通知は1回だけ送る ----
    static async Task ConcurrencyAsync()
    {
        await using var e = await Env.StartAsync();
        var mail = new FakeMailSender(); var ids = new List<string>(); var users = new List<U>();
        for (var i = 0; i < 30; i++) { var u = await e.SeedUser("mp" + i); users.Add(u); ids.Add(await Seed(e, u, i % 3 == 0 ? "Release" : "Register", i % 3 == 0 ? "理由" + i : "")); }
        var workers = Enumerable.Range(0, 4).Select(_ => e.NewWorker(mail: mail)).ToArray();
        await Task.WhenAll(workers.Select(w => w.RunOnceAsync(CancellationToken.None)));
        var guard = 0;
        while (await e.Db(d => d.BusinessNotifications.AnyAsync(x => x.Status != "Sent")) && guard++ < 5) await Task.WhenAll(workers.Select(w => w.RunOnceAsync(CancellationToken.None)));
        var byId = mail.Calls.GroupBy(c => c.MessageId).ToDictionary(g => g.Key, g => g.Count());
        Check(mail.Count == 30 && byId.Count == 30 && byId.Values.All(n => n == 1) && await e.Db(d => d.BusinessNotifications.CountAsync(x => x.Status == "Sent" && x.Attempts == 1)) == 30, "4つのワーカーが同時に動いても、30通を各1回だけ送る（claimの条件付きUPDATE）");
        Check(users.All(u => mail.Calls.Count(c => c.To == u.Id[2..] + "@example.invalid") == 1) && ids.All(id => byId.ContainsKey(SemMessageId.For("sem-business-mail", id))), "各メールは本人宛の1通だけ（他人へ混ざらない）");
    }

    // ---- 製品のDI（AddSemMail＋AddSemPushDelivery）で、ワーカーが送信器（未設定なら DisabledEmailSender）を受け取って解決できる ----
    static async Task WiringAsync()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        await using var provider = new ServiceCollection().AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(config).AddSingleton<TimeProvider>(TimeProvider.System).AddSemMail().AddSemPushDelivery().BuildServiceProvider();
        Check(provider.GetRequiredService<ISemEmailSender>() is ConfiguredEmailSender { IsConfigured: false } && !SemMail.IsAvailable(provider.GetRequiredService<ISemEmailSender>()) && provider.GetRequiredService<NotificationWorker>() is not null, "SMTP未設定の配置では未設定の送信器（DisabledEmailSender と同じく NotConfigured）が登録され、ワーカーが解決できる");
    }

    // ---- loopback の偽SMTP：実際の SmtpEmailSender を通して、件名・本文・宛先・Message-ID を確かめる（実SMTP・実メールへは接続しない） ----
    static async Task SmtpAsync()
    {
        StoredMailTarget Target(int port) => new("synthetic-revision", "127.0.0.1", port, MailSecurity.StartTls, null, null, "noreply@example.invalid", "SEM 合成");
        SmtpEmailSender Sender(FakeSmtpServer s) => new(Target(s.Port), null, MailKit.Security.SecureSocketOptions.None, TimeSpan.FromSeconds(5));
        await using (var server = new FakeSmtpServer("accept"))
        {
            await using var e = await Env.StartAsync();
            var ua = await e.SeedUser("sa"); var ub = await e.SeedUser("sb");
            var reg = await Seed(e, ua); var rel = await Seed(e, ub, "Release", Sentinel + " 理由\n二行目");
            var w = e.NewWorker(mail: Sender(server));
            Check(await Run(e, w) == 2, "偽SMTPへ2通を送る");
            string[] raw; lock (server.Messages) raw = server.Messages.ToArray();
            var parsed = raw.Select(m => MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(m.Replace("\n", "\r\n"))))).ToDictionary(m => m.To.Mailboxes.Single().Address);
            Check(parsed.Count == 2 && (await Row(e, reg)).Status == "Sent" && (await Row(e, rel)).Status == "Sent", "2通とも受理され Sent");
            var pa = parsed["sa@example.invalid"]; var pb = parsed["sb@example.invalid"];
            Check(pa.Subject == "【SEM】演奏登録を受け付けました：合成イベント" && pa.From.Mailboxes.Single().Address == "noreply@example.invalid" && pa.MessageId == SemMessageId.For("sem-business-mail", reg).Trim('<', '>'), "登録メール：件名（日本語）・差出人・Message-ID");
            Check(pa.TextBody!.Contains("イベント：合成イベント") && pa.TextBody!.Contains("2026年10月25日（日）09:00（日本時間）") && !pa.TextBody!.Contains(Sentinel), "登録メール：本文にイベント名と日時（理由なし）");
            Check(pb.Subject == "【SEM】演奏登録を解除しました：合成イベント" && pb.MessageId == SemMessageId.For("sem-business-mail", rel).Trim('<', '>') && pb.TextBody!.Contains("解除の理由") && pb.TextBody!.Contains(Sentinel + " 理由") && pb.TextBody!.Contains("二行目"), "解除メール：件名・Message-ID・本文に理由");
            Check(pa.To.Mailboxes.Count() == 1 && pa.Cc.Count == 0 && pa.Bcc.Count == 0 && pb.To.Mailboxes.Count() == 1, "宛先は本人1人だけ（Cc・Bccなし）");
        }
        foreach (var (mode, status, error, attempts) in new[] { ("rcpt550", "Failed", "Permanent", 1), ("rcpt451", "Pending", "Transient", 1), ("drop", "Pending", "Transient", 1) })
        {
            await using var server = new FakeSmtpServer(mode);
            await using var e = await Env.StartAsync();
            var ua = await e.SeedUser("sc"); var id = await Seed(e, ua);
            await Run(e, e.NewWorker(mail: Sender(server)));
            var r = await Row(e, id);
            Check(r.Status == status && r.Error == error && r.Attempts == attempts && r.SentAt is null, $"SMTP {mode}：{status}（{error}）。成功にしない");
        }
        {   // 接続できない（ポートを閉じた）
            int closed; await using (var gone = new FakeSmtpServer("accept")) closed = gone.Port;
            await using var e = await Env.StartAsync();
            var ua = await e.SeedUser("sd"); var id = await Seed(e, ua);
            await Run(e, e.NewWorker(mail: new SmtpEmailSender(Target(closed), null, MailKit.Security.SecureSocketOptions.None, TimeSpan.FromSeconds(5))));
            Check((await Row(e, id)) is { Status: "Pending", Error: "Transient", SentAt: null }, "接続拒否は一時失敗（Pending・成功にしない）");
        }
    }
}
