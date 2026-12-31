using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// 管理者向け日次ダイジェスト（WP25 PR⑪）の検査：作成（08:00 JST 前は作らない・1日1通・並列でも重複なし・遡及しない）、集計（成功分だけ・権限内のイベントだけ・0件は送らない）、
/// 送信直前の再確認、SMTP未設定は成功にならない、再試行・上限、Message-ID一定、個人情報が本文・保存列・ログへ出ない。偽の <see cref="ISemEmailSender"/>（<c>FakeMailSender</c>）・合成DB・FakeClockだけ（実SMTP・実メールへは接続しない）。
/// 比較は実行ごとに変わるIDの順序に依存させない（Idで並べてから比べる）。
/// </summary>
static class DailyDigestChecks
{
    const string Sentinel = "DDPIISENTINEL-9c2e", Day = "2026-10-25", SongSentinel = "DDSONGSENTINEL-5a1f";
    static readonly DateTimeOffset At0759 = DateTimeOffset.Parse("2026-10-25T22:59:00Z"); // 2026-10-26 07:59 JST
    static readonly DateTimeOffset At0800 = DateTimeOffset.Parse("2026-10-25T23:00:00Z"); // 2026-10-26 08:00 JST

    public static async Task RunAsync()
    {
        await ComposeAsync();
        await PushAsync();
        await TimingAsync();
        await TallyAsync();
        await ConcurrencyAsync();
        await RechecksAsync();
        await NotConfiguredAsync();
        await RetryAsync();
        await LeaseAsync();
        await PrivacyAsync();
    }

    static Task<int> Run(Env e, NotificationWorker w) => w.RunOnceAsync(CancellationToken.None);
    static Task<List<DailyDigestMail>> Mails(Env e) => e.Db(d => d.DailyDigestMails.AsNoTracking().ToListAsync()).ContinueWith(t => t.Result.OrderBy(m => m.Id, StringComparer.Ordinal).ToList());
    static int To(FakeMailSender m, U u) => m.Calls.Count(c => c.To == u.Id[2..] + "@example.invalid"); // 利用者宛に送信器へ渡した回数（NotConfigured の試みも含む）
    static async Task<DailyDigestMail> Mail(Env e, string user) => (await Mails(e)).Single(m => m.UserId == user);

    /// <summary>操作記録（Register／Release／Spectate）を JST の日時で積む。</summary>
    static async Task Op(Env e, string eventId, string kind, string jst, U subject, string? id = null)
    {
        await e.Db(async d =>
        {
            d.RegistrationOperations.Add(new RegistrationOperation
            {
                Id = id ?? "op:" + Guid.NewGuid().ToString("N"), EventId = eventId, ActorId = kind == "Release" ? e.Admin.Id : subject.Id, SubjectId = subject.Id, PhaseId = eventId + ":view", Kind = kind, Reason = "",
                At = ProfileQrService.Format(DateTimeOffset.Parse(jst + "+09:00")), RequestHash = "h", ResultJson = "[]"
            });
            await d.SaveChangesAsync();
        });
    }

    static async Task SeedEvent2(Env e, string id, string title)
    {
        await e.Db(async d =>
        {
            d.SessionEvents.Add(new SessionEvent
            {
                Id = id, Title = title, Location = "合成会場", Icon = "🎵", ScheduledDate = "2026-10-25T00:00:00Z", PhaseKind = "Hidden", ImportHistoryKnown = true, CreatedAt = "2026-01-01T00:00:00.000Z", RowVersion = 1, DefaultPrepSeconds = 600, RoundStarts = false,
                Phases = [new() { Id = id + ":hidden", EventId = id, Kind = "Hidden", Name = "hidden", SortOrder = 0 }, new() { Id = id + ":view", EventId = id, Kind = "View", Name = "view", SortOrder = 1 }]
            });
            await d.SaveChangesAsync();
        });
    }

    static Task GrantAdmin(Env e, string eventId, U user) => e.Db(async d => { d.Set<EventAdmin>().Add(new EventAdmin { EventId = eventId, UserId = user.Id, GrantedAt = "2026-01-01T00:00:00.000Z" }); await d.SaveChangesAsync(); });

    // ---- プッシュ（QNT41＝A）：種類ごとの設定でプッシュをオンにした人だけ。メールは従来どおり全員 ----
    static async Task PushAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedUser("pa"); await GrantAdmin(e, Env.EventId, a);
        var b = await e.SeedUser("pb"); await GrantAdmin(e, Env.EventId, b);
        await Op(e, Env.EventId, "Register", "2026-10-25T12:00:00", await e.SeedUser("pp"));
        await e.Db(async d =>
        {
            d.PushDevices.Add(new PushDevice { Id = "dg-d1", UserId = a.Id, Endpoint = "https://push.invalid/dg", P256dh = "k", Auth = "a" });
            d.PushDevices.Add(new PushDevice { Id = "dg-d2", UserId = b.Id, Endpoint = "https://push.invalid/dg2", P256dh = "k", Auth = "a" });
            d.UserNotificationKindSettings.Add(new UserNotificationKindSetting { UserId = a.Id, Kind = "daily-digest", MailEnabled = true, PushEnabled = true, Version = 1, ChangedAt = 1 }); // aだけがプッシュをオン（bは行なし＝メールだけ）
            await d.SaveChangesAsync();
        });
        var mail = new FakeMailSender { IncludeDigest = true }; var w = e.NewWorker(mail: mail);
        e.Clock.Now = At0800; await Run(e, w);
        var rows = await e.Db(d => d.NoticeDeliveries.AsNoTracking().Where(r => r.Kind == "daily-digest").ToListAsync());
        Check(rows.Count == 1 && rows[0].UserId == a.Id && rows[0].Channel == NoticeDeliveryPlanner.Push, "プッシュはオンにした人だけ（メールの行は作らない）");
        Check(await e.Db(d => d.Messages.AsNoTracking().CountAsync(m => m.Title == "日次ダイジェストができました" && m.UserId == a.Id)) == 1 && await e.Db(d => d.Messages.AsNoTracking().CountAsync(m => m.Title == "日次ダイジェストができました" && m.UserId == b.Id)) == 0, "受信箱にも固定の知らせを載せる（オンにした人だけ）");
        Check((await Mails(e)).Count == 3 && (await Mails(e)).Any(m => m.UserId == b.Id), "メールは従来どおり、行のない人（既定）にも届く");
        Check(!rows.Any(r => r.Kind != "daily-digest") && !(await e.Db(d => d.Messages.AsNoTracking().Where(m => m.Title == "日次ダイジェストができました").Select(m => m.Title + m.Body).ToListAsync())).Any(t => t.Contains("合成")), "プッシュ・受信箱に件数・イベント名を載せない");
        e.Clock.Advance(TimeSpan.FromHours(2)); await Run(e, w);
        Check(await e.Db(d => d.NoticeDeliveries.CountAsync(r => r.Kind == "daily-digest")) == 1, "同じ日の以後の周期では増えない");
    }

    // ---- 文面 ----
    static async Task ComposeAsync()
    {
        var lines = new List<DailyDigestPlanner.Line> { new("e1", "合成イベント", 2, 1), new("e2", "別の合成イベント", 0, 3) };
        var m = DailyDigestComposer.Compose("dd:2026-10-25:u", Day, "to@example.invalid", lines);
        Check(m.Subject == "【SEM】日次ダイジェスト：10月25日の演奏登録・解除" && m.Recipient == "to@example.invalid" && m.MessageId == SemMessageId.For("sem-daily-digest", "dd:2026-10-25:u"), "件名・宛先・Message-ID（送信行のIdから一定）");
        Check(m.TextBody.Contains("2026年10月25日（日）（日本時間）") && m.TextBody.Contains("■ 合成イベント\n  登録 2件・解除 1件") && m.TextBody.Contains("■ 別の合成イベント\n  登録 0件・解除 3件") && m.TextBody.Contains("合計：登録 2件・解除 4件") && m.TextBody.Contains("成功した操作だけ"), "本文：対象日・イベントごとの件数・合計");
        Check(!m.TextBody.Contains("http") && !m.TextBody.Contains("@"), "本文にURL・メールアドレスを含めない");
        Check(DailyDigestComposer.Compose("dd:2026-10-25:u", Day, "to@example.invalid", lines).MessageId == m.MessageId, "同じ入力は同じMessage-ID");
        Check(DailyDigestPlanner.DueOf(Day) == DateTimeOffset.Parse("2026-10-25T23:00:00Z").ToUnixTimeSeconds() && DailyDigestPlanner.DeadlineOf(Day) == DateTimeOffset.Parse("2026-10-26T15:00:00Z").ToUnixTimeSeconds(), "送信予定＝翌日08:00 JST・期限＝翌々日00:00 JST");
        Check(DailyDigestPlanner.TargetDay(At0759) is null && DailyDigestPlanner.TargetDay(At0800) == Day && DailyDigestPlanner.TargetDay(DateTimeOffset.Parse("2026-10-26T14:59:59Z")) == Day && DailyDigestPlanner.TargetDay(DateTimeOffset.Parse("2026-10-26T15:00:00Z")) is null, "対象日は送信日の08:00〜24:00 JSTだけ");
        // 送信時刻は全体管理者が変えられる（ServiceSettings.DailyDigestHourJst。T50）。9時なら送信予定は翌日09:00 JST、08:00台は作らない。
        Check(DailyDigestPlanner.DueOf(Day, 9) == DateTimeOffset.Parse("2026-10-26T00:00:00Z").ToUnixTimeSeconds() && DailyDigestPlanner.TargetDay(At0800, 9) is null && DailyDigestPlanner.TargetDay(DateTimeOffset.Parse("2026-10-26T00:00:00Z"), 9) == Day, "送信時刻を9時にすると、送信予定は翌日09:00 JST・08時台は対象日を作らない");
        Check(DailyDigestPlanner.TargetDay(DateTimeOffset.Parse("2026-10-26T13:59:59Z"), 23) is null && DailyDigestPlanner.TargetDay(DateTimeOffset.Parse("2026-10-26T14:00:00Z"), 23) == Day, "送信時刻を23時にすると、23時台だけが対象日を作れる");
        // 送信時刻は分まで選べる（DailyDigestMinuteJst）。8:30なら送信予定は翌日08:30 JST、08:29までは作らない。
        Check(DailyDigestPlanner.DueOf(Day, 8, 30) == DateTimeOffset.Parse("2026-10-25T23:30:00Z").ToUnixTimeSeconds() && DailyDigestPlanner.TargetDay(DateTimeOffset.Parse("2026-10-25T23:29:59Z"), 8, 30) is null && DailyDigestPlanner.TargetDay(DateTimeOffset.Parse("2026-10-25T23:30:00Z"), 8, 30) == Day, "送信時刻を8:30にすると、送信予定は翌日08:30 JST・08:29までは対象日を作らない");
    }

    // ---- 作成：08:00 JST 前は作らない・以後1日1通・遡及しない ----
    static async Task TimingAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedUser("ta"); await GrantAdmin(e, Env.EventId, a);
        await Op(e, Env.EventId, "Register", "2026-10-25T12:00:00", await e.SeedUser("tp"));
        var mail = new FakeMailSender { IncludeDigest = true }; var w = e.NewWorker(mail: mail);
        e.Clock.Now = At0759; await Run(e, w);
        Check(await e.Db(d => d.DailyDigestRuns.CountAsync()) == 0 && await e.Db(d => d.DailyDigestMails.CountAsync()) == 0 && mail.Count == 0, "08:00 JST 前は Run も Mail も作らない・送らない");
        e.Clock.Now = At0800; await Run(e, w);
        var mails = await Mails(e);
        Check(await e.Db(d => d.DailyDigestRuns.CountAsync()) == 1 && mails.Select(m => m.UserId).SequenceEqual(new[] { a.Id, e.Admin.Id }.Order(StringComparer.Ordinal)) && mails.All(m => m.Day == Day && m.Status == "Sent" && m.SentAt == e.Clock.Unix && m.Due == DailyDigestPlanner.DueOf(Day)), "08:00 JST ちょうどで作り、全体管理者と担当管理者へ1通ずつ送る");
        Check(mail.Count == 2 && mail.Calls.Select(c => c.To).Order().SequenceEqual(new[] { "admin@example.invalid", "ta@example.invalid" }), "宛先は管理者本人のメールだけ");
        e.Clock.Advance(TimeSpan.FromHours(10)); await Run(e, w); await Run(e, w);
        Check(mail.Count == 2 && await e.Db(d => d.DailyDigestRuns.CountAsync()) == 1, "同じ日の以後の周期では増えない（1日1通）");
        // 翌日（JST 2026-10-27 09:00）：前日（10-26）分だけ作る。0件なので Run だけで Mail なし（過去の10-24などは作らない）
        e.Clock.Now = DateTimeOffset.Parse("2026-10-27T00:00:00Z"); await Run(e, w);
        var runs = await e.Db(d => d.DailyDigestRuns.AsNoTracking().Select(r => r.Day).ToListAsync());
        Check(runs.Order().SequenceEqual(new[] { "2026-10-25", "2026-10-26" }) && mail.Count == 2, "翌日は前日分の Run だけを足す（0件なので送らない・過去は作らない）");
    }

    static async Task NoRetroAsync()
    {
        await using var e = await Env.StartAsync();
        await Op(e, Env.EventId, "Register", "2026-10-25T12:00:00", await e.SeedUser("rp"));
        var mail = new FakeMailSender { IncludeDigest = true }; var w = e.NewWorker(mail: mail);
        e.Clock.Now = DateTimeOffset.Parse("2026-10-30T01:00:00Z"); await Run(e, w); // 初回稼働が数日後でも、前日（10-29）分だけ
        Check((await e.Db(d => d.DailyDigestRuns.Select(r => r.Day).ToListAsync())).SequenceEqual(new[] { "2026-10-29" }) && mail.Count == 0, "初回稼働が遅れても過去の日（10-25など）の分は作らない・一斉送信しない");
    }

    // ---- 集計：成功分だけ・権限内のイベントだけ・0件は送らない ----
    static async Task TallyAsync()
    {
        await NoRetroAsync();
        await using var e = await Env.StartAsync();
        await SeedEvent2(e, "ev2", "二つ目の合成イベント"); await SeedEvent2(e, "ev3", "三つ目の合成イベント");
        var a1 = await e.SeedUser("a1"); var a2 = await e.SeedUser("a2"); var a3 = await e.SeedUser("a3"); var plain = await e.SeedUser("pl"); var p = await e.SeedUser("pp");
        await GrantAdmin(e, Env.EventId, a1); await GrantAdmin(e, "ev2", a2); await GrantAdmin(e, "ev3", a3);
        await Op(e, Env.EventId, "Register", "2026-10-25T00:00:00", p); await Op(e, Env.EventId, "Register", "2026-10-25T23:59:59", p); await Op(e, Env.EventId, "Release", "2026-10-25T10:00:00", p);
        await Op(e, "ev2", "Register", "2026-10-25T09:00:00", p);
        await Op(e, Env.EventId, "Register", "2026-10-24T23:59:59", p); await Op(e, Env.EventId, "Register", "2026-10-26T00:00:00", p); // 前日・翌日（境界の外）
        await Op(e, Env.EventId, "Spectate", "2026-10-25T10:00:00", p); // 観覧は数えない
        var mail = new FakeMailSender { IncludeDigest = true }; var w = e.NewWorker(mail: mail);
        e.Clock.Now = At0800; await Run(e, w);
        var calls = mail.Calls.ToDictionary(c => c.To);
        Check(calls.Keys.Order().SequenceEqual(new[] { "a1@example.invalid", "a2@example.invalid", "admin@example.invalid" }), "宛先＝全体管理者と、件数のあるイベントの担当管理者だけ（件数0のイベントの担当 a3・一般の利用者へは送らない）");
        var all = calls["admin@example.invalid"].Body; var b1 = calls["a1@example.invalid"].Body; var b2 = calls["a2@example.invalid"].Body;
        Check(all.Contains("■ 合成イベント\n  登録 2件・解除 1件") && all.Contains("■ 二つ目の合成イベント\n  登録 1件・解除 0件") && all.Contains("合計：登録 3件・解除 1件"), "全体管理者：全イベントの確定分（日の境界の内側・Spectate除外）");
        Check(b1.Contains("■ 合成イベント\n  登録 2件・解除 1件") && !b1.Contains("二つ目") && b1.Contains("合計：登録 2件・解除 1件"), "担当管理者 a1：担当イベントだけ（他イベントを含めない）");
        Check(b2.Contains("■ 二つ目の合成イベント\n  登録 1件・解除 0件") && !b2.Contains("■ 合成イベント") && b2.Contains("合計：登録 1件・解除 0件"), "担当管理者 a2：担当イベントだけ");
        var mails = await Mails(e);
        Check(mails.Count == 3 && mails.All(m => m.Status == "Sent") && !mails.Any(m => m.UserId == a3.Id || m.UserId == plain.Id), "送信行も同じ宛先だけ（0件・非管理者には作らない）");
        // 件数0の日：Run は作るが Mail は作らない
        await using var z = await Env.StartAsync(); var mz = new FakeMailSender { IncludeDigest = true }; z.Clock.Now = At0800; await Run(z, z.NewWorker(mail: mz));
        Check(await z.Db(d => d.DailyDigestRuns.CountAsync()) == 1 && await z.Db(d => d.DailyDigestMails.CountAsync()) == 0 && mz.Count == 0, "対象日に成功した登録・解除が0件なら Run だけ・誰にも送らない");
        // Day×UserId は一意
        try { await e.Db(async d => { d.DailyDigestMails.Add(new DailyDigestMail { Id = "dup", Day = Day, UserId = e.Admin.Id, Due = 1 }); await d.SaveChangesAsync(); }); Check(false, "Day×UserId の重複は拒否される"); }
        catch (DbUpdateException) { Check(true, "Day×UserId の重複はDBが拒否する"); }
    }

    // ---- 並列：複数ワーカーが同時に動いても Run 1・Mail 1通ずつ・送信も1回 ----
    static async Task ConcurrencyAsync()
    {
        for (var round = 0; round < 3; round++)
        {
            await using var e = await Env.StartAsync();
            var a = await e.SeedUser("ca"); await GrantAdmin(e, Env.EventId, a);
            await Op(e, Env.EventId, "Register", "2026-10-25T12:00:00", await e.SeedUser("cp"));
            var mail = new FakeMailSender { IncludeDigest = true, Hook = _ => Task.Delay(30) };
            e.Clock.Now = At0800;
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Run(e, e.NewWorker(mail: mail))));
            Check(await e.Db(d => d.DailyDigestRuns.CountAsync()) == 1 && (await Mails(e)).Count == 2 && mail.Count == 2 && mail.Calls.Select(c => c.MessageId).Distinct().Count() == 2 && (await Mails(e)).All(m => m.Status == "Sent" && m.Attempts == 1), $"4ワーカー同時でも Run 1・Mail 各1通・送信も各1回（{round + 1}回目）");
        }
    }

    /// <summary>NotConfigured の送信器で Pending の行を作る（作成後に条件を変えるための準備）。</summary>
    static async Task<(Env E, FakeMailSender Mail, NotificationWorker W, U Admin)> Pending(string tag = "x")
    {
        var e = await Env.StartAsync();
        var a = await e.SeedUser("pa" + tag); await GrantAdmin(e, Env.EventId, a);
        await Op(e, Env.EventId, "Register", "2026-10-25T12:00:00", await e.SeedUser("pb" + tag));
        var mail = new FakeMailSender { IncludeDigest = true, Behavior = _ => EmailSendOutcome.NotConfigured }; var w = e.NewWorker(mail: mail);
        e.Clock.Now = At0800; await Run(e, w);
        Check((await Mail(e, a.Id)).Status == "Pending" && (await Mail(e, a.Id)).Attempts == 0, "（前提）Pending の行ができた");
        mail.Behavior = _ => EmailSendOutcome.Accepted; e.Clock.Advance(TimeSpan.FromSeconds(61));
        return (e, mail, w, a);
    }

    // ---- 送信直前の再確認：権限喪失・無効・メール未確認・メール変更・件数の消失・期限 ----
    static async Task RechecksAsync()
    {
        var cases = new (string Name, Func<Env, U, Task> Change, string Status, string Reason)[]
        {
            ("無効化", (e, u) => e.Sql("UPDATE \"AspNetUsers\" SET \"Enabled\"=0 WHERE \"Id\"={0}", u.Id), "Cancelled", "User"),
            ("メール未確認", (e, u) => e.Sql("UPDATE \"AspNetUsers\" SET \"EmailConfirmed\"=0 WHERE \"Id\"={0}", u.Id), "Cancelled", "User"),
            ("メールなし", (e, u) => e.Sql("UPDATE \"AspNetUsers\" SET \"Email\"=NULL WHERE \"Id\"={0}", u.Id), "Cancelled", "User"),
            ("担当管理者の権限喪失", (e, u) => e.Sql("DELETE FROM \"EventAdmins\" WHERE \"UserId\"={0}", u.Id), "Cancelled", "Role"),
            ("日次ダイジェストのオプトアウト（スキップ＝Cancelled。送った扱いにしない）", (e, u) => e.Sql("INSERT INTO \"UserNotificationPreferences\" (\"UserId\",\"ManualPushOptedOut\",\"DailyDigestOptedOut\",\"Version\",\"ChangedAt\") VALUES ({0},0,1,1,0)", u.Id), "Cancelled", "OptedOut"),
            ("対象の操作記録が無くなる（0件）", (e, _) => e.Sql("DELETE FROM \"RegistrationOperations\""), "Cancelled", "Empty"),
            ("担当外へ（別イベントの担当へ付け替え）", async (e, u) => { await SeedEvent2(e, "ev9", "別"); await e.Sql("UPDATE \"EventAdmins\" SET \"EventId\"='ev9' WHERE \"UserId\"={0}", u.Id); }, "Cancelled", "Empty"),
        };
        foreach (var c in cases)
        {
            var (e, mail, w, a) = await Pending(c.Name.GetHashCode().ToString("x"));
            await using var _ = e;
            var before = To(mail, a); await c.Change(e, a); await Run(e, w);
            var m = await Mail(e, a.Id);
            Check(m.Status == c.Status && m.Error == c.Reason && m.SentAt is null && m.Claim is null && To(mail, a) == before, $"{c.Name}：送らない（{c.Status}／{c.Reason}）");
        }
        {   // 任意通知Pushだけのオプトアウトは日次ダイジェストを止めない（別の項目）
            var (e, mail, w, a) = await Pending("op"); await using var _ = e; var before = To(mail, a);
            await e.Sql("INSERT INTO \"UserNotificationPreferences\" (\"UserId\",\"ManualPushOptedOut\",\"DailyDigestOptedOut\",\"Version\",\"ChangedAt\") VALUES ({0},1,0,1,0)", a.Id); await Run(e, w);
            Check((await Mail(e, a.Id)).Status == "Sent" && To(mail, a) == before + 1, "任意通知Pushだけのオプトアウトでも日次ダイジェストは送る");
        }
        {   // オプトアウトした管理者だけ送らず、他の管理者の分は送る
            var (e, mail, w, a) = await Pending("oo"); await using var _ = e; var beforeAdmin = To(mail, e.Admin);
            await e.Sql("INSERT INTO \"UserNotificationPreferences\" (\"UserId\",\"ManualPushOptedOut\",\"DailyDigestOptedOut\",\"Version\",\"ChangedAt\") VALUES ({0},0,1,1,0)", e.Admin.Id); await Run(e, w);
            Check((await Mail(e, e.Admin.Id)) is { Status: "Cancelled", Error: "OptedOut", SentAt: null } && (await Mail(e, a.Id)).Status == "Sent" && To(mail, e.Admin) == beforeAdmin, "オプトアウトした管理者へは送らず（OptedOut）、していない管理者へは送る");
        }
        {   // 全体管理者→一般に降格しても担当でなければ送らない／担当管理者でもあれば送る
            var (e, mail, w, a) = await Pending("dm"); await using var _ = e;
            await e.Sql("UPDATE \"AspNetUsers\" SET \"IsAdmin\"=0 WHERE \"Id\"={0}", e.Admin.Id); await Run(e, w);
            Check((await Mail(e, e.Admin.Id)) is { Status: "Cancelled", Error: "Role" } && (await Mail(e, a.Id)).Status == "Sent" && To(mail, a) == 2, "全体管理者の権限喪失は送らない（Role）。担当管理者の分は送る");
        }
        {   // メール変更：確認済みの新しいメールへだけ送る（旧メールへ送らない）。未確認になれば送らない
            var (e, mail, w, a) = await Pending("em"); await using var _ = e;
            await e.Sql("UPDATE \"AspNetUsers\" SET \"Email\"='new@example.invalid' WHERE \"Id\"={0}", a.Id); await Run(e, w);
            Check((await Mail(e, a.Id)).Status == "Sent" && mail.Calls.Select(c => c.To).Contains("new@example.invalid") && mail.Calls.Count(c => c.To.StartsWith("paem")) == 1, "宛先メールを変更済み（確認済み）なら新しい宛先だけへ送る（旧メールへは送らない）");
        }
        {   // 期限：送信日の24:00 JST を過ぎたら Failed＝Expired（送らない）
            var (e, mail, w, a) = await Pending("ex"); await using var _ = e; var before = To(mail, a);
            e.Clock.Now = DateTimeOffset.Parse("2026-10-26T15:00:00Z"); await Run(e, w);
            Check((await Mail(e, a.Id)) is { Status: "Failed", Error: "Expired", SentAt: null } && To(mail, a) == before, "送信日を過ぎたら送らない（Failed／Expired）");
        }
    }

    // ---- SMTP未設定は成功にならない：Pending のまま・試行を消費せず・期限で Failed ----
    static async Task NotConfiguredAsync()
    {
        foreach (var variant in new[] { "disabled", "none", "fake" })
        {
            await using var e = await Env.StartAsync();
            var a = await e.SeedUser("nc"); await GrantAdmin(e, Env.EventId, a);
            await Op(e, Env.EventId, "Register", "2026-10-25T12:00:00", await e.SeedUser("np"));
            var fake = new FakeMailSender { IncludeDigest = true, Behavior = _ => EmailSendOutcome.NotConfigured };
            var w = variant switch { "disabled" => e.NewWorker(mail: new DisabledEmailSender()), "none" => e.NewWorker(), _ => e.NewWorker(mail: fake) };
            e.Clock.Now = At0800; await Run(e, w);
            var m = await Mail(e, a.Id);
            Check(m.Status == "Pending" && m.Attempts == 0 && m.Error == "NotConfigured" && m.Due == e.Clock.Unix + 60 && m.SentAt is null && m.Claim is null, variant + "：NotConfigured は成功にしない（Pending・試行0・1分後）");
            for (var i = 0; i < 10; i++) { e.Clock.Advance(TimeSpan.FromMinutes(1)); await Run(e, w); }
            m = await Mail(e, a.Id);
            Check(m.Status == "Pending" && m.Attempts == 0 && m.SentAt is null, variant + "：未設定の間は何度周期が来ても Pending（Sent にならない）");
            e.Clock.Now = DateTimeOffset.Parse("2026-10-26T15:00:00Z"); await Run(e, w);
            m = await Mail(e, a.Id);
            Check(m.Status == "Failed" && m.Error == "Expired" && m.SentAt is null && !await e.Db(d => d.DailyDigestMails.AnyAsync(x => x.Status == "Sent")), variant + "：期限（送信日の終わり）で Failed＝Expired（遅れて送らない）");
        }
    }

    // ---- 再試行：Transient はバックオフ（1・5・15・60分）で5回まで・Message-ID一定／Permanent／例外／期限内に収まらない再試行 ----
    static async Task RetryAsync()
    {
        {
            await using var e = await Env.StartAsync();
            var a = await e.SeedUser("re"); await GrantAdmin(e, Env.EventId, a);
            await Op(e, Env.EventId, "Register", "2026-10-25T12:00:00", await e.SeedUser("rf"));
            var mail = new FakeMailSender { IncludeDigest = true, Behavior = _ => EmailSendOutcome.TransientFailure }; var w = e.NewWorker(mail: mail);
            e.Clock.Now = At0800;
            var waits = new[] { 60, 300, 900, 3600 };
            for (var i = 0; i < 4; i++)
            {
                await Run(e, w);
                var m = await Mail(e, a.Id);
                Check(m.Status == "Pending" && m.Attempts == i + 1 && m.Error == "Transient" && m.Due == e.Clock.Unix + waits[i] && m.SentAt is null, $"Transient {i + 1}回目：試行を消費しバックオフ（{waits[i]}秒後）");
                await Run(e, w); Check((await Mail(e, a.Id)).Attempts == i + 1, "期日前は再送しない");
                e.Clock.Advance(TimeSpan.FromSeconds(waits[i]));
            }
            await Run(e, w);
            var last = await Mail(e, a.Id);
            Check(last.Status == "Failed" && last.Error == "RetryLimit" && last.Attempts == 5 && last.SentAt is null, "5回で Failed＝RetryLimit（上限）");
            var mine = mail.Calls.Where(c => c.To == "re@example.invalid").ToList();
            Check(mine.Count == 5 && mine.Select(c => c.MessageId).Distinct().Count() == 1 && mine.Select(c => c.Body).Distinct().Count() == 1 && mine[0].MessageId == SemMessageId.For("sem-daily-digest", DailyDigestPlanner.MailId(Day, a.Id)), "再試行でも Message-ID・本文は同じ（送信行のIdから一定）");
            await Run(e, w); Check(mail.Calls.Count(c => c.To == "re@example.invalid") == 5, "Failed は再送しない");
        }
        foreach (var (name, behavior) in new (string, Func<OutgoingEmail, EmailSendOutcome>)[] { ("Permanent", _ => EmailSendOutcome.PermanentFailure), ("例外", _ => throw new InvalidOperationException(Sentinel)) })
        {
            await using var e = await Env.StartAsync();
            var a = await e.SeedUser("rg"); await GrantAdmin(e, Env.EventId, a);
            await Op(e, Env.EventId, "Register", "2026-10-25T12:00:00", await e.SeedUser("rh"));
            var mail = new FakeMailSender { IncludeDigest = true, Behavior = behavior }; var w = e.NewWorker(mail: mail);
            e.Clock.Now = At0800; await Run(e, w);
            var m = await Mail(e, a.Id);
            if (name == "Permanent") Check(m.Status == "Failed" && m.Error == "Permanent" && m.Attempts == 1, "Permanent は打切り（再試行しない）");
            else Check(m.Status == "Pending" && m.Error == "Transient" && !e.Logs.Text.Contains(Sentinel) && !(m.Error ?? "").Contains(Sentinel), "送信器の例外は Transient として扱い、内容を保存・ログへ出さない");
        }
        {   // 次の再試行が期限（送信日の終わり）を超えるなら Failed＝RetryWindow
            var (e, mail, w, a) = await Pending("rw"); await using var _ = e;
            mail.Behavior = _ => EmailSendOutcome.TransientFailure; e.Clock.Now = DateTimeOffset.Parse("2026-10-26T14:59:30Z"); await Run(e, w);
            Check((await Mail(e, a.Id)) is { Status: "Failed", Error: "RetryWindow" }, "再試行の予定が期限を超えるなら打ち切る（RetryWindow）");
        }
    }

    // ---- lease：Sending のまま止まった行は期限後に再送／上限で Failed／claim が違えば上書きしない ----
    static async Task LeaseAsync()
    {
        {
            var (e, mail, w, a) = await Pending("ls"); await using var _ = e;
            await e.Sql("UPDATE \"DailyDigestMails\" SET \"Status\"='Sending', \"Claim\"='other', \"LeaseUntil\"={0}, \"Attempts\"=1 WHERE \"UserId\"={1}", e.Clock.Unix + 100, a.Id);
            await Run(e, w); Check((await Mail(e, a.Id)).Status == "Sending" && To(mail, a) == 1, "lease中の行は他のワーカーのもの（触らない）");
            e.Clock.Advance(TimeSpan.FromSeconds(101)); await Run(e, w);
            Check((await Mail(e, a.Id)) is { Status: "Sent", Attempts: 2 } && To(mail, a) == 2, "lease切れは Pending へ戻して再送する（Attempts＋1）");
        }
        {
            var (e, mail, w, a) = await Pending("lt"); await using var _ = e;
            await e.Sql("UPDATE \"DailyDigestMails\" SET \"Status\"='Sending', \"Claim\"='other', \"LeaseUntil\"={0}, \"Attempts\"=5 WHERE \"UserId\"={1}", e.Clock.Unix - 1, a.Id);
            await Run(e, w); Check((await Mail(e, a.Id)) is { Status: "Failed", Error: "RetryLimit" } && To(mail, a) == 1, "試行が上限のlease切れは Failed＝RetryLimit（送らない）");
        }
    }

    // ---- 個人情報：本文・保存列・ログへ氏名・メール・曲名を出さない ----
    static async Task PrivacyAsync()
    {
        await using var e = await Env.StartAsync();
        var a = await e.SeedUser("qa"); await GrantAdmin(e, Env.EventId, a);
        var p = await e.SeedUser("qp");
        await e.Sql("UPDATE \"AspNetUsers\" SET \"DisplayName\"={0} WHERE \"Id\" IN ({1},{2})", Sentinel, p.Id, a.Id);
        await e.Db(async d => { d.RegistrationOperations.Add(new RegistrationOperation { Id = "op:pii", EventId = Env.EventId, ActorId = p.Id, SubjectId = p.Id, PhaseId = Env.EventId + ":view", Kind = "Register", Reason = SongSentinel, At = ProfileQrService.Format(DateTimeOffset.Parse("2026-10-25T12:00:00+09:00")), RequestHash = "h", ResultJson = "[{\"song\":\"" + SongSentinel + "\"}]" }); await d.SaveChangesAsync(); });
        var mail = new FakeMailSender { IncludeDigest = true }; var w = e.NewWorker(mail: mail);
        e.Clock.Now = At0800; await Run(e, w);
        Check(mail.Count == 2, "（前提）2通送った");
        foreach (var c in mail.Calls)
        {
            Check(!c.Body.Contains(Sentinel) && !c.Subject.Contains(Sentinel) && !c.Body.Contains(SongSentinel) && !c.Body.Contains("example.invalid") && !c.Body.Contains("@") && !c.Body.Contains("http") && !c.Body.Contains("qp"), "本文・件名に氏名・曲名・理由・メール・URLを含めない");
        }
        var stored = await e.Db(async d => string.Join("\n", (await d.DailyDigestMails.AsNoTracking().ToListAsync()).Select(x => string.Join("|", x.Id.Replace("u-", ""), x.Day, x.Status, x.Error, x.Claim)).Concat(await d.DailyDigestRuns.AsNoTracking().Select(r => r.Day).ToListAsync()).Concat(await d.Audits.AsNoTracking().Select(x => x.Action).ToListAsync())));
        foreach (var needle in new[] { "example.invalid", Sentinel, SongSentinel, "合成イベント" }) Check(!stored.Contains(needle) && !e.Logs.Text.Contains(needle), "保存列・監査・ログへ宛先・氏名・曲名・イベント名を出さない: " + needle);
        Check(!await e.Db(d => d.Audits.AnyAsync()), "ダイジェストは監査行を増やさない");
        Check(!(await e.Db(d => d.DailyDigestMails.AsNoTracking().ToListAsync())).Any(m => m.Id.Contains("example")), "送信行のIdに宛先メールを含めない");
    }
}
