using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication.Mail;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// メール文面テンプレート（T30 ③-2）の送信側の読み出しの検査。合成の一時SQLite・偽の送信器だけ（実メール・実DBへは触れない）。
/// 表へは検査が直接行を入れる（書く経路はまだ製品に無い）。CHECK制約が止める壊れた行は、同じ接続で一時的に制約を外して入れる。
/// 確かめること：行なし・件名本文NULL＝既定（現行と完全一致）／有効な編集文面が3経路で使われる／片方NULL・検証を通らない・件名の改行などは既定へ落ちる／
/// 設定行なし・あり（サービス名・署名）・壊れた設定／表が読めなくても送信は止まらない／他の種類・編集不可・未知の種類へ影響しない／キャッシュしない。
/// </summary>
static class MailTemplateStoreChecks
{
    const string Sentinel = "SYNTHETIC-TEMPLATE-SENTINEL";
    static readonly DateTimeOffset At = new(2026, 10, 25, 9, 30, 0, TimeSpan.Zero);
    static readonly BusinessMailOutbox.Payload Base = new(1, "someone@example.invalid", "合成イベント", "2026-10-25T09:30:00Z", "");

    public static async Task RunAsync()
    {
        await DefaultsAsync();
        await EditedAsync();
        await BrokenRowsAsync();
        await CommonAsync();
        await UnreadableAsync();
        await WorkerAsync();
        PureCommon();
    }

    static Task PutTemplate(Env e, string kind, string? subject, string? body, bool ignoreChecks = false) => PutRaw(e, "INSERT OR REPLACE INTO \"MailTemplates\" (\"KindId\",\"SubjectTemplate\",\"BodyTemplate\",\"Version\",\"UpdatedAt\",\"UpdatedBy\") VALUES ({0},{1},{2},1,0,{3})", ignoreChecks, kind, subject!, body!, e.Admin.Id);
    static Task PutSettings(Env e, string name, string signature, bool ignoreChecks = false) => PutRaw(e, "INSERT OR REPLACE INTO \"MailTemplateSettings\" (\"Id\",\"ServiceName\",\"Signature\",\"Version\",\"UpdatedAt\",\"UpdatedBy\") VALUES (1,{0},{1},1,0,{2})", ignoreChecks, name, signature, e.Admin.Id);

    // CHECK制約が止める壊れた行（片方だけ NULL・改行入りの件名・長すぎるサービス名など）を、同じ接続で一時的に制約を外して入れる。
    static Task PutRaw(Env e, string sql, bool ignoreChecks, params object[] args) => e.Db(async d =>
    {
        await d.Database.OpenConnectionAsync();
        if (ignoreChecks) await d.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints = 1");
        await d.Database.ExecuteSqlRawAsync(sql, args);
        if (ignoreChecks) await d.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints = 0");
    });

    static void Eq(OutgoingEmail a, OutgoingEmail b, string label) => Check(a.Subject == b.Subject && a.TextBody == b.TextBody && a.Recipient == b.Recipient && a.MessageId == b.MessageId, label);

    // 業務・開催／準備／開始・ダイジェストの8種を、表を読んで組み立てる（ワーカーと同じ読み出し→Compose）。
    static async Task<List<(string Label, string KindId, OutgoingEmail Mail, OutgoingEmail Legacy)>> ComposeAllAsync(Env e)
    {
        var lines = new List<DailyDigestPlanner.Line> { new("e1", "合成イベント", 2, 1) };
        var songs = new[] { "A曲：ギター、ベース" };
        var result = new List<(string, string, OutgoingEmail, OutgoingEmail)>();
        async Task Add(string label, string kindId, Func<MailTemplateOverride?, MailTemplateCommon?, OutgoingEmail> compose, OutgoingEmail legacy)
        {
            var (t, c) = await e.Db(d => MailTemplateStore.LoadAsync(d, kindId, CancellationToken.None));
            result.Add((label, kindId, compose(t, c), legacy));
        }
        foreach (var (k, p) in new (string, BusinessMailOutbox.Payload)[]
        {
            ("Register", Base with { Songs = songs }), ("Release", Base with { Songs = songs, Reason = "理由" }),
            ("Register", Base with { Op = "ProxyRegister", By = "管理者A", On = "2026-10-20T11:00:00Z", Songs = songs }), ("Answers", Base with { Op = "ProxyAnswers", By = "管理者A" }),
        })
            await Add("業務 " + k + (p.Op ?? ""), MailTemplateValues.ForBusiness(k, p).KindId, (t, c) => BusinessMailComposer.Compose("n1", k, p, t, c), BusinessMailComposer.ComposeLegacy("n1", k, p));
        foreach (var k in new[] { NotificationScheduler.Opening, NotificationScheduler.Preparation, StartNotificationScheduler.Kind })
            await Add("イベント " + k, MailTemplateValues.ForEvent(k, "合成イベント", "A曲", At).KindId, (t, c) => EventMailComposer.Compose("d1", k, "to@example.invalid", "合成イベント", "A曲", At, t, c), EventMailComposer.ComposeLegacy("d1", k, "to@example.invalid", "合成イベント", "A曲", At));
        await Add("ダイジェスト", MailTemplateCatalog.DigestDaily, (t, c) => DailyDigestComposer.Compose("dd:x", "2026-10-25", "to@example.invalid", lines, t, c), DailyDigestComposer.ComposeLegacy("dd:x", "2026-10-25", "to@example.invalid", lines));
        return result;
    }

    // 行なし・設定行なし・（既定に戻した）件名本文NULLのどれでも、8種の出力が現行（ComposeLegacy）と1文字も違わない。
    static async Task DefaultsAsync()
    {
        await using var e = await Env.StartAsync();
        var all = await ComposeAllAsync(e);
        Check(all.Count == 8, "（前提）業務通知8種を確かめる");
        foreach (var (label, _, mail, legacy) in all) Eq(mail, legacy, "行なし：既定の文面で現行と一致：" + label);
        foreach (var (_, kind, _, _) in all.DistinctBy(x => x.KindId)) await PutTemplate(e, kind, null, null);
        foreach (var (label, _, mail, legacy) in await ComposeAllAsync(e)) Eq(mail, legacy, "件名・本文NULL（既定に戻した）：現行と一致：" + label);
        Check(await e.Db(d => MailTemplateStore.FindAsync(d, MailTemplateCatalog.RegistrationAccepted, CancellationToken.None)) is null, "NULL の行は編集文面なし");
        // 既定の共通項目（SEM・署名なし）を明示した行も出力は不変
        await PutSettings(e, "SEM", "");
        foreach (var (label, _, mail, legacy) in await ComposeAllAsync(e)) Eq(mail, legacy, "設定行が既定値：現行と一致：" + label);
    }

    // 有効な編集文面が、業務・開催／準備／開始・ダイジェストの各経路で使われる。他の種類へは影響しない。キャッシュしない。
    static async Task EditedAsync()
    {
        await using var e = await Env.StartAsync();
        await PutTemplate(e, MailTemplateCatalog.RegistrationReleased, "解除 {{event_title}}", "編集済み解除：{{event_title}}\n{{songs_block}}");
        await PutTemplate(e, MailTemplateCatalog.EventStart, "始まり {{part_title}}", "{{event_title}} {{at_when}}");
        await PutTemplate(e, MailTemplateCatalog.DigestDaily, "日次 {{digest_day}}", "{{digest_date}}\n{{digest_lines}}");
        var all = await ComposeAllAsync(e);
        foreach (var (label, kind, mail, legacy) in all)
        {
            var edited = kind is MailTemplateCatalog.RegistrationReleased or MailTemplateCatalog.EventStart or MailTemplateCatalog.DigestDaily;
            if (edited) Check(mail.Subject != legacy.Subject && mail.TextBody.EndsWith("このメールは送信専用です。\n", StringComparison.Ordinal), "編集文面が使われ、安全の一文が付く：" + label);
            else Eq(mail, legacy, "編集していない種類は影響を受けない：" + label);
        }
        Check(all.Single(x => x.KindId == MailTemplateCatalog.RegistrationReleased).Mail.Subject == "解除 合成イベント" && all.Single(x => x.KindId == MailTemplateCatalog.EventStart).Mail.Subject == "始まり A曲" && all.Single(x => x.KindId == MailTemplateCatalog.DigestDaily).Mail.Subject == "日次 10月25日", "件名が編集どおり（業務・開始・ダイジェスト）");
        Check(all.Single(x => x.KindId == MailTemplateCatalog.RegistrationReleased).Mail.TextBody.StartsWith("編集済み解除：合成イベント\n"), "本文が編集どおり");
        // キャッシュしない：保存直後の次の送信に新しい版が使われる
        await PutTemplate(e, MailTemplateCatalog.RegistrationReleased, "解除2 {{event_title}}", "第2版：{{event_title}}");
        var second = (await ComposeAllAsync(e)).Single(x => x.KindId == MailTemplateCatalog.RegistrationReleased).Mail;
        Check(second.Subject == "解除2 合成イベント" && second.TextBody.StartsWith("第2版："), "キャッシュしない（次の送信に新しい版）");
        await PutTemplate(e, MailTemplateCatalog.RegistrationReleased, null, null);
        Eq((await ComposeAllAsync(e)).Single(x => x.KindId == MailTemplateCatalog.RegistrationReleased).Mail, BusinessMailComposer.ComposeLegacy("n1", "Release", Base with { Songs = ["A曲：ギター、ベース"], Reason = "理由" }), "既定に戻すと次の送信から既定");
        // 読み出しは読み取り専用：行を書き換えない
        Check(await e.Db(d => d.MailTemplates.CountAsync()) == 3 && await e.Db(d => d.MailTemplateSettings.CountAsync()) == 0, "読み出しは行を増やさない");
    }

    // 片方NULL・検証を通らない・件名の改行・編集不可／未知の種類の行は、既定へ落ちる（送信は止まらない）。
    static async Task BrokenRowsAsync()
    {
        await using var e = await Env.StartAsync();
        var half = false;
        try { await PutTemplate(e, MailTemplateCatalog.RegistrationAccepted, "件名 {{event_title}}", null); } catch (Exception) { half = true; }
        Check(half && await e.Db(d => d.MailTemplates.CountAsync()) == 0, "（前提）CHECK が片方だけ NULL の行を止める");
        foreach (var (label, s, b) in new (string, string?, string?)[]
        {
            ("件名だけ NULL", null, "本文 {{event_title}}"), ("本文だけ NULL", "件名 {{event_title}}", null),
            ("必須項目の欠落", "件名", "必須が無い本文"), ("未知の項目", "件名 {{unknown}}", "{{event_title}}"), ("書式の誤り", "x {{event_title", "{{event_title}}"),
            ("件名に改行", "件名\r\nBcc: x@example.invalid {{event_title}}", "{{event_title}}"), ("件名の行区切り", "件名\u2028{{event_title}}", "{{event_title}}"), ("本文の制御文字", "件名 {{event_title}}", "本文\0{{event_title}}"),
        })
        {
            await using var e2 = await Env.StartAsync();
            await PutTemplate(e2, MailTemplateCatalog.RegistrationAccepted, s, b, ignoreChecks: true);
            var err2 = new StringWriter(); var old2 = Console.Error; Console.SetError(err2);
            OutgoingEmail mail;
            try { var (t, c) = await e2.Db(d => MailTemplateStore.LoadAsync(d, MailTemplateCatalog.RegistrationAccepted, CancellationToken.None)); mail = BusinessMailComposer.Compose("n1", "Register", Base, t, c); }
            finally { Console.SetError(old2); }
            Eq(mail, BusinessMailComposer.ComposeLegacy("n1", "Register", Base), "壊れた行は既定の文面へ落ちる：" + label);
            Check(!mail.Subject.Contains('\n') && !mail.Subject.Contains('\r') && !mail.Subject.Contains("Bcc"), "件名へ改行・ヘッダーが入らない：" + label);
            var log = err2.ToString();
            Check(!log.Contains("someone@example.invalid") && !log.Contains("合成イベント") && !log.Contains("Bcc") && !log.Contains("unknown"), "記録に宛先・値・文面を出さない：" + label);
        }
        // 編集不可・未知の種類の行は無視される
        await using var e3 = await Env.StartAsync();
        foreach (var id in MailTemplateCatalog.NonEditableKinds.Append("no.such.kind")) await PutTemplate(e3, id, "件名 {{event_title}}", "本文 {{event_title}}");
        foreach (var id in MailTemplateCatalog.NonEditableKinds.Append("no.such.kind")) Check(await e3.Db(d => MailTemplateStore.FindAsync(d, id, CancellationToken.None)) is null, "編集不可・未知の種類の行は無視する：" + id);
        foreach (var (label, _, mail, legacy) in await ComposeAllAsync(e3)) Eq(mail, legacy, "無関係な行は8種に影響しない：" + label);
    }

    // 共通項目（サービス名・署名）：設定ありで全文面へ差し込む。署名が空なら空行を増やさない。壊れた値は項目ごとに既定へ。
    static async Task CommonAsync()
    {
        await using var e = await Env.StartAsync();
        await PutSettings(e, "合成バンド", "運営事務局\n連絡は主催者まで");
        foreach (var (label, _, mail, legacy) in await ComposeAllAsync(e))
        {
            Check(mail.Subject.StartsWith("【合成バンド】") && !mail.Subject.Contains("SEM") && mail.TextBody.StartsWith("合成バンド（Session Event Manager）です。") && mail.TextBody.Contains("運営事務局\n連絡は主催者まで\n"), "サービス名・署名が全文面へ入る：" + label);
            Check(mail.TextBody.EndsWith("このメールは送信専用です。\n", StringComparison.Ordinal) && legacy.TextBody.Contains("心当たり") == mail.TextBody.Contains("心当たり"), "安全の一文は常に末尾：" + label);
            Check(!mail.TextBody.Contains("\n\n\n"), "署名で余分な空行が増えない：" + label);
        }
        // 署名だけ空：サービス名だけ変わり、空行は増えない（既定の文面との差はサービス名だけ）
        await PutSettings(e, "合成バンド", "");
        foreach (var (label, _, mail, legacy) in await ComposeAllAsync(e)) Check(mail.Subject == legacy.Subject.Replace("SEM", "合成バンド") && mail.TextBody == legacy.TextBody.Replace("SEM", "合成バンド"), "署名が空ならサービス名の置換だけ（空行なし）：" + label);
        // 編集文面にも共通項目が入る（{{signature}} は本文の任意の位置）
        await PutSettings(e, "合成バンド", "署名一行");
        await PutTemplate(e, MailTemplateCatalog.RegistrationAccepted, "【{{service_name}}】編集 {{event_title}}", "{{service_name}}です。{{event_title}}{{signature}}");
        var custom = (await ComposeAllAsync(e)).First(x => x.KindId == MailTemplateCatalog.RegistrationAccepted).Mail;
        Check(custom.Subject == "【合成バンド】編集 合成イベント" && custom.TextBody.StartsWith("合成バンドです。合成イベント\n署名一行\n") && custom.TextBody.EndsWith("このメールは送信専用です。\n", StringComparison.Ordinal), "編集文面にも共通項目が入る");
        // 壊れた設定（CHECK を外して入れた値）は項目ごとに既定へ。件名へ改行が入らない
        foreach (var (label, name, sig) in new (string, string, string)[]
        {
            ("サービス名に改行", "合成\r\nBcc: x@example.invalid", ""), ("サービス名が長すぎる", new string('あ', 31), ""), ("サービス名が空白だけ", "   ", ""), ("サービス名の行区切り", "合成\u2028名", ""),
            ("署名に制御文字", "合成バンド", "署名\0"), ("署名が長すぎる", "合成バンド", new string('あ', 201)), ("署名に {{", "合成バンド", "{{event_title}}"),
        })
        {
            await using var e2 = await Env.StartAsync();
            await PutSettings(e2, name, sig, ignoreChecks: true);
            foreach (var (l, _, mail, legacy) in await ComposeAllAsync(e2))
            {
                Check(!mail.Subject.Contains('\n') && !mail.Subject.Contains('\r') && !mail.Subject.Contains("Bcc") && !mail.TextBody.Contains("Bcc") && !mail.TextBody.Contains('\0'), "壊れた設定でも改行・制御文字・ヘッダーが入らない：" + label + " " + l);
                if (label.StartsWith("サービス名")) Check(mail.Subject == legacy.Subject && mail.TextBody == legacy.TextBody, "壊れたサービス名は SEM へ戻る：" + label + " " + l);
                else Check(!mail.TextBody.Contains("event_title") && !mail.TextBody.Contains('\0') && mail.Subject == legacy.Subject.Replace("SEM", "合成バンド"), "壊れた署名は空へ戻る（サービス名は生きる）：" + label + " " + l);
            }
        }
    }

    // 表が読めない（表が無い等）ときも既定で組み立てて送る。記録は固定語と種類IDだけ。読み取り専用のため例外を外へ出さない。
    static async Task UnreadableAsync()
    {
        await using var e = await Env.StartAsync();
        await e.Sql("DROP TABLE \"MailTemplates\""); await e.Sql("DROP TABLE \"MailTemplateSettings\"");
        var err = new StringWriter(); var old = Console.Error; Console.SetError(err);
        List<(string Label, string KindId, OutgoingEmail Mail, OutgoingEmail Legacy)> all;
        try { all = await ComposeAllAsync(e); } finally { Console.SetError(old); }
        foreach (var (label, _, mail, legacy) in all) Eq(mail, legacy, "表が読めなくても既定の文面で組み立てる：" + label);
        var log = err.ToString();
        Check(log.Contains("メール文面テンプレート") && !log.Contains("someone@example.invalid") && !log.Contains("合成イベント") && !log.Contains("MailTemplate\"") && !log.Contains("SqliteException") && !log.Contains("no such table"), "記録は固定語と種類IDだけ（例外の詳細・値を出さない）");
        // 取消しは握りつぶさない
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var cancelled = false;
        try { await e.Db(d => MailTemplateStore.LoadAsync(d, MailTemplateCatalog.RegistrationAccepted, cts.Token)); } catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "キャンセルは既定へ倒さず伝える");
    }

    // ワーカー（NotificationWorker.RunOnceAsync）を通して、保存した文面・共通項目で偽の送信器へ届く。表が壊れていても送信は成功する。
    static async Task WorkerAsync()
    {
        await using var e = await Env.StartAsync();
        var mail = new FakeMailSender(); var w = e.NewWorker(mail: mail);
        var u = await e.SeedUser("tpl");
        await PutSettings(e, "合成バンド", "運営事務局");
        await PutTemplate(e, MailTemplateCatalog.RegistrationAccepted, "【{{service_name}}】受付 {{event_title}}", "受付：{{event_title}}{{signature}}");
        var id1 = await Seed(e, u);
        Check(await w.RunOnceAsync(CancellationToken.None) == 1 && mail.Count == 1, "保存した文面で送られる（1通）");
        var sent = mail.Calls.Single();
        Check(sent.Subject == "【合成バンド】受付 合成イベント" && sent.Body.StartsWith("受付：合成イベント\n運営事務局\n") && sent.Body.EndsWith("このメールは送信専用です。\n", StringComparison.Ordinal) && sent.To == "tpl@example.invalid", "ワーカー経路で編集文面・共通項目が使われ、本人宛・安全の一文つき");
        Check((await e.Db(d => d.BusinessNotifications.AsNoTracking().SingleAsync(x => x.Id == id1))).Status == "Sent", "Sent になる");
        // 保存直後の次の送信に新しい版（キャッシュなし）
        await PutTemplate(e, MailTemplateCatalog.RegistrationAccepted, "【{{service_name}}】第2版 {{event_title}}", "第2版：{{event_title}}");
        var u2 = await e.SeedUser("tpl2"); await Seed(e, u2);
        await w.RunOnceAsync(CancellationToken.None);
        Check(mail.Calls.Count == 2 && mail.Calls.Last().Subject == "【合成バンド】第2版 合成イベント", "次の送信に新しい版が使われる");
        // 検証を通らない保存文面でも送信は成功し、既定の文面（共通項目は反映）になる。保存列・ログへ文面を出さない
        await PutTemplate(e, MailTemplateCatalog.RegistrationAccepted, "件名 {{unknown}}", Sentinel + "{{event_title}}", ignoreChecks: true);
        var u3 = await e.SeedUser("tpl3"); var id3 = await Seed(e, u3);
        var err = new StringWriter(); var old = Console.Error; Console.SetError(err);
        try { await w.RunOnceAsync(CancellationToken.None); } finally { Console.SetError(old); }
        var last = mail.Calls.Last();
        Check(last.To == "tpl3@example.invalid" && last.Subject == "【合成バンド】演奏登録を受け付けました：合成イベント" && !last.Body.Contains(Sentinel) && (await e.Db(d => d.BusinessNotifications.AsNoTracking().SingleAsync(x => x.Id == id3))).Status == "Sent", "壊れた保存文面でも既定の文面で送信は成功する");
        Check(!err.ToString().Contains(Sentinel) && !e.Logs.Text.Contains(Sentinel) && !err.ToString().Contains("example.invalid"), "文面・宛先をログへ出さない");
        // 表が読めなくても送信は成功する
        await e.Sql("DROP TABLE \"MailTemplates\""); await e.Sql("DROP TABLE \"MailTemplateSettings\"");
        var u4 = await e.SeedUser("tpl4"); var id4 = await Seed(e, u4);
        var err2 = new StringWriter(); Console.SetError(err2);
        try { await w.RunOnceAsync(CancellationToken.None); } finally { Console.SetError(old); }
        Check(mail.Calls.Last().To == "tpl4@example.invalid" && mail.Calls.Last().Subject == "【SEM】演奏登録を受け付けました：合成イベント" && (await e.Db(d => d.BusinessNotifications.AsNoTracking().SingleAsync(x => x.Id == id4))).Status == "Sent", "表が読めなくても既定の文面で送信は成功する");
    }

    static async Task<string> Seed(Env e, U user)
    {
        var id = "reg:" + Guid.NewGuid().ToString("N");
        await e.Db(async d =>
        {
            d.RegistrationOperations.Add(new RegistrationOperation
            {
                Id = id, EventId = Env.EventId, ActorId = user.Id, SubjectId = user.Id, PhaseId = Env.EventId + ":view", Kind = "Register", Reason = "",
                At = ProfileQrService.Format(e.Clock.Now), RequestHash = "h", ResultJson = "[]"
            });
            await d.SaveChangesAsync();
            var ev = await d.SessionEvents.AsNoTracking().SingleAsync(x => x.Id == Env.EventId);
            var protector = e.Provider.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>().CreateProtector(BusinessMailOutbox.ProtectorPurpose);
            Check(await BusinessMailOutbox.AddAsync(d, protector, ev, "Register", id, user.Id, "", e.Clock.Now, CancellationToken.None), "（前提）通知を積めた");
            await d.SaveChangesAsync();
        });
        return id;
    }

    // 共通項目の正規化（純粋）。
    static void PureCommon()
    {
        Check(MailTemplateCommon.From("合成", "署名").ServiceName == "合成" && MailTemplateCommon.From("  合成  ", "").ServiceName == "合成", "前後の空白は除く");
        Check(MailTemplateCommon.From(null, null) == MailTemplateCommon.Default && MailTemplateCommon.Default.SignatureBlock == "", "null は既定・署名が空ならブロックも空");
        Check(MailTemplateCommon.From("a", "x\r\ny\rz").Signature == "x\ny\nz", "署名の改行は LF へ");
        Check(MailTemplateCommon.From("a", "署名").SignatureBlock == "\n署名\n", "署名ブロックは前後に改行");
        Check(MailTemplateCommon.From(new string('a', 30), new string('b', 200)) is { ServiceName.Length: 30, Signature.Length: 200 }, "上限ちょうどは受け付ける");
    }
}
