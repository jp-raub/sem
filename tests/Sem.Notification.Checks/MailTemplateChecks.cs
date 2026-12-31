using Sem.Authentication.Mail;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// メール文面テンプレート（T30 第1段）のレンダラーと定義表の検査。純粋関数だけ（DB・送信・ネットワークなし。合成の文字列だけ）。
/// (1) 業務通知8種の既定文面が現行の直書き出力（件名・本文）とバイト一致、(2) 未知の項目・必須の欠落・長すぎる値・改行/制御文字・HTML・入れ子の拒否または無害化、
/// (3) 安全の一文が編集内容にかかわらず付く、(4) 編集不可の種類が編集可能として載らない。
/// </summary>
static class MailTemplateChecks
{
    static readonly BusinessMailOutbox.Payload Base = new(1, "someone@example.invalid", "合成イベント", "2026-10-25T09:30:00Z", "");

    public static Task RunAsync()
    {
        Golden();
        Wired();
        Rejections();
        Sanitizing();
        FixedTrailer();
        Catalog();
        return Task.CompletedTask;
    }

    static void Same(string kind, OutgoingEmail current, (string Id, Dictionary<string, string> Values) built, string label)
    {
        var r = MailTemplateRenderer.RenderDefault(built.Id, built.Values);
        Check(r.Ok, label + "：既定で展開できる（" + string.Join(",", r.Errors) + "）");
        Check(string.Equals(r.Subject, current.Subject, StringComparison.Ordinal) && string.Equals(r.Body, current.TextBody, StringComparison.Ordinal), label + "：件名・本文が現行とバイト一致");
        Check(built.Id == kind, label + "：種類ID");
    }

    static void Golden()
    {
        var songs = new[] { "A曲：ギター、ベース", "B曲：ドラム" };
        var cases = new (string Label, string Kind, BusinessMailOutbox.Payload P, string Id)[]
        {
            ("登録・曲なし", "Register", Base, MailTemplateCatalog.RegistrationAccepted),
            ("登録・曲あり・省略", "Register", Base with { Songs = songs, More = 3 }, MailTemplateCatalog.RegistrationAccepted),
            ("登録・日時が読めない", "Register", Base with { At = "broken" }, MailTemplateCatalog.RegistrationAccepted),
            ("解除・理由なし", "Release", Base, MailTemplateCatalog.RegistrationReleased),
            ("解除・理由・曲あり", "Release", Base with { Songs = songs, Reason = "出演者都合\n二行目" }, MailTemplateCatalog.RegistrationReleased),
            ("代理登録・全部", "Register", Base with { Op = "ProxyRegister", By = "管理者A", On = "2026-10-20T11:00:00Z", Songs = songs, More = 1, Reason = "電話での依頼\r\n二行目\r三行目" }, MailTemplateCatalog.ProxyRegister),
            ("代理登録・理由なし・操作日時なし", "Register", Base with { Op = "ProxyRegister", By = "管理者A" }, MailTemplateCatalog.ProxyRegister),
            ("代理の回答更新", "Answers", Base with { Op = "ProxyAnswers", By = "管理者A", On = "2026-10-20T11:00:00Z" }, MailTemplateCatalog.ProxyAnswers),
            ("代理の回答更新・日時なし", "Answers", Base with { Op = "ProxyAnswers", By = "管理者A", At = "x" }, MailTemplateCatalog.ProxyAnswers),
        };
        foreach (var c in cases)
            Same(c.Id, BusinessMailComposer.ComposeLegacy("n1", c.Kind, c.P), MailTemplateValues.ForBusiness(c.Kind, c.P), c.Label);

        var at = new DateTimeOffset(2026, 10, 25, 9, 30, 0, TimeSpan.Zero);
        foreach (var (kind, id, part) in new[] { (NotificationScheduler.Opening, MailTemplateCatalog.EventOpening, (string?)null), (NotificationScheduler.Preparation, MailTemplateCatalog.EventPreparation, "A曲"), (StartNotificationScheduler.Kind, MailTemplateCatalog.EventStart, "A曲・ギター"), (StartNotificationScheduler.Kind, MailTemplateCatalog.EventStart, (string?)null) })
            Same(id, EventMailComposer.ComposeLegacy("d1", kind, "to@example.invalid", "合成イベント", part, at), MailTemplateValues.ForEvent(kind, "合成イベント", part, at), "イベントメール " + kind);

        var lines = new List<DailyDigestPlanner.Line> { new("e1", "合成イベント", 2, 1), new("e2", "別の合成イベント", 0, 3) };
        Same(MailTemplateCatalog.DigestDaily, DailyDigestComposer.ComposeLegacy("dd:2026-10-25:u", "2026-10-25", "to@example.invalid", lines), MailTemplateValues.ForDigest("2026-10-25", lines.Select(l => (l.Title, l.Registered, l.Released)).ToList()), "日次ダイジェスト");
        Same(MailTemplateCatalog.DigestDaily, DailyDigestComposer.ComposeLegacy("dd:2026-10-05:u", "2026-10-05", "to@example.invalid", lines.Take(1).ToList()), MailTemplateValues.ForDigest("2026-10-05", lines.Take(1).Select(l => (l.Title, l.Registered, l.Released)).ToList()), "日次ダイジェスト・1件");
        {
            var legacy = NoticeMailComposer.ComposeLegacy("ntf:x", "to@example.invalid", "合成タイトル", "合成本文");
            var def = NoticeMailComposer.Compose("ntf:x", "to@example.invalid", "合成タイトル", "合成本文");
            Check(def.Subject == legacy.Subject && def.TextBody == legacy.TextBody && def.MessageId == legacy.MessageId, "お知らせメール：既定の文面は直書きの文面と一致する");
            var edited = NoticeMailComposer.Compose("ntf:x", "to@example.invalid", "合成タイトル", "合成本文", new MailTemplateOverride("【{{service_name}}】編集後：{{notice_title}}", "{{notice_title}}\n{{notice_body}}\n"));
            Check(edited.Subject == "【SEM】編集後：合成タイトル" && edited.TextBody.Contains("合成本文") && edited.MessageId == legacy.MessageId, "お知らせメール：編集した文面で件名・本文が展開され、Message-IDは変わらない");
        }
        Check(MailTemplateCatalog.Editable.Count == 31, "定義表は業務通知9種（日次ダイジェストは全体管理者向けとイベント管理者向けの2種）＋認証まわり15種＋観覧・申請・混在5種＋管理者向け通知1種＋お知らせメール1種");
        Check(MailTemplateCatalog.Find(MailTemplateCatalog.DigestDaily)!.DefaultBody != MailTemplateCatalog.Find(MailTemplateCatalog.DigestDailyGlobal)!.DefaultBody && MailTemplateValues.ForDigest("2026-10-25", [("A", 1, 0)], true).KindId == MailTemplateCatalog.DigestDailyGlobal && MailTemplateValues.ForDigest("2026-10-25", [("A", 1, 0)]).KindId == MailTemplateCatalog.DigestDaily, "日次ダイジェストは全体管理者向けとイベント管理者向けで別の種類・別の既定文面");
        Check(MailTemplateCatalog.Editable.All(d => !d.Items.ContainsKey("signature") && !d.DefaultBody.Contains("{{signature}}")), "署名は差し込み項目ではない（編集できる文面に含まれない）");
        var sigValues = new Dictionary<string, string>(MailTemplateSamples.For(MailTemplateCatalog.PasskeyAdded)) { ["signature"] = "\n署名一行\n" };
        var sigResult = MailTemplateRenderer.Render(MailTemplateCatalog.PasskeyAdded, "件名 {{service_name}}", "本文{{signature}}", sigValues);
        Check(sigResult.Ok && sigResult.Body.EndsWith("\n署名一行\n", StringComparison.Ordinal) && sigResult.Body.Split("署名一行").Length == 2, "以前に保存された {{signature}} は無視され、署名はすべてのメールの末尾に1回だけ付く");
        Check(MailTemplateRenderer.Validate(MailTemplateCatalog.PasskeyAdded, "件名", "本文{{signature}}").Count == 0, "以前の {{signature}} を含む保存済みの文面も検証を通る（既定へ落ちない）");
    }

    static bool Throws(Action a) { try { a(); return false; } catch (ArgumentException) { return true; } }

    static void Eq(OutgoingEmail a, OutgoingEmail b, string label)
        => Check(a.Subject == b.Subject && a.TextBody == b.TextBody && a.Recipient == b.Recipient && a.MessageId == b.MessageId, label);

    // 第2段：送信経路（Compose）の出力が現行の直書き（ComposeLegacy）とバイト一致し、編集文面の差し込み口・フォールバックが働く。
    static void Wired()
    {
        var songs = new[] { "A曲：ギター、ベース", "B曲：ドラム" };
        var at = new DateTimeOffset(2026, 10, 25, 9, 30, 0, TimeSpan.Zero);
        var lines = new List<DailyDigestPlanner.Line> { new("e1", "合成イベント", 2, 1) };
        var payloads = new (string Kind, BusinessMailOutbox.Payload P)[]
        {
            ("Register", Base with { Songs = songs, More = 3 }), ("Release", Base with { Songs = songs, Reason = "出演者都合\n二行目" }),
            ("Register", Base with { Op = "ProxyRegister", By = "管理者A", On = "2026-10-20T11:00:00Z", Songs = songs, Reason = "依頼\r\n二行目" }), ("Answers", Base with { Op = "ProxyAnswers", By = "管理者A" }),
        };
        foreach (var (k, p) in payloads) Eq(BusinessMailComposer.Compose("n1", k, p), BusinessMailComposer.ComposeLegacy("n1", k, p), "送信経路の出力が現行と一致：" + k + (p.Op ?? ""));
        // 観覧・取り消し申請の受付と、種類が混ざる1通（QNT42）：既定文面は現行の直書きとバイト一致。
        foreach (var ik in new[] { RegistrationMailItems.SpectatorConfirmed, RegistrationMailItems.SpectatorWaiting, RegistrationMailItems.SpectatorReleased, RegistrationMailItems.ReleaseRequested })
            foreach (var ip in new[] { Base, Base with { At = "broken" } })
                Eq(RegistrationMailComposer.Compose("i1", ik, ip), RegistrationMailComposer.ComposeLegacy("i1", ik, ip), "観覧・申請の送信経路の出力が現行と一致：" + ik);
        var mixedP = Base with { Extra = ["観覧が確定しました", "観覧を取り消しました"] };
        Eq(BusinessMailComposer.Compose("n1", "Register", mixedP with { Songs = songs }), BusinessMailComposer.ComposeMixedLegacy("n1", mixedP with { Songs = songs }, BusinessMailComposer.LeaderLine("Register", mixedP with { Songs = songs })), "1通にまとめたメールの出力が現行と一致");
        Eq(RegistrationMailComposer.Compose("i1", RegistrationMailItems.SpectatorConfirmed, mixedP), BusinessMailComposer.ComposeMixedLegacy("i1", mixedP, RegistrationMailItems.Line(RegistrationMailItems.SpectatorConfirmed)), "観覧側の1通にまとめたメールの出力が現行と一致");
        foreach (var k in new[] { NotificationScheduler.Opening, NotificationScheduler.Preparation, StartNotificationScheduler.Kind })
            Eq(EventMailComposer.Compose("d1", k, "to@example.invalid", "合成イベント", "A曲", at), EventMailComposer.ComposeLegacy("d1", k, "to@example.invalid", "合成イベント", "A曲", at), "送信経路の出力が現行と一致：" + k);
        Eq(DailyDigestComposer.Compose("dd:x", "2026-10-25", "to@example.invalid", lines), DailyDigestComposer.ComposeLegacy("dd:x", "2026-10-25", "to@example.invalid", lines), "送信経路の出力が現行と一致：ダイジェスト");

        // (3) 空のイベント名・無害化で値が変わるデータ（現行の出力を保つ）
        Eq(BusinessMailComposer.Compose("n1", "Register", Base with { Title = "" }), BusinessMailComposer.ComposeLegacy("n1", "Register", Base with { Title = "" }), "空のイベント名でも現行と同じ出力（登録）");
        Eq(EventMailComposer.Compose("d1", NotificationScheduler.Opening, "to@example.invalid", "", null, at), EventMailComposer.ComposeLegacy("d1", NotificationScheduler.Opening, "to@example.invalid", "", null, at), "空のイベント名でも現行と同じ出力（開催）");
        Eq(DailyDigestComposer.Compose("dd:x", "2026-10-25", "to@example.invalid", [new("e1", "", 1, 0)]), DailyDigestComposer.ComposeLegacy("dd:x", "2026-10-25", "to@example.invalid", [new("e1", "", 1, 0)]), "空のイベント名でも現行と同じ出力（ダイジェスト）");
        var raw = Base with { Reason = "a\rb\u2028c" };
        Eq(BusinessMailComposer.Compose("n1", "Release", raw), BusinessMailComposer.ComposeLegacy("n1", "Release", raw), "無害化で値が変わる理由でも現行と同じ出力");
        var longTitle = Base with { Title = new string('あ', 250) };
        Eq(BusinessMailComposer.Compose("n1", "Register", longTitle), BusinessMailComposer.ComposeLegacy("n1", "Register", longTitle), "長すぎるイベント名でも現行と同じ出力");

        // (1) 編集文面を渡すと件名・本文が置換され、安全の一文が必ず付く
        var t = new MailTemplateOverride("【{{service_name}}】編集済み：{{event_title}}", "編集済みの本文です。{{event_title}}\n{{songs_block}}");
        var custom = BusinessMailComposer.Compose("n1", "Register", Base with { Songs = songs }, t);
        Check(custom.Subject == "【SEM】編集済み：合成イベント" && custom.TextBody.StartsWith("編集済みの本文です。合成イベント\n") && custom.TextBody.Contains("登録した曲とパート：") && custom.TextBody.EndsWith("このメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n", StringComparison.Ordinal), "編集文面で件名・本文が置換され、安全の一文が付く（登録）");
        var customProxy = BusinessMailComposer.Compose("n2", "Answers", Base with { Op = "ProxyAnswers", By = "管理者A" }, new MailTemplateOverride("件名 {{event_title}}", "{{actor_name}}：{{event_title}}"));
        Check(customProxy.Subject == "件名 合成イベント" && customProxy.TextBody.EndsWith("この操作に心当たりがない場合は、イベントの主催者へご連絡ください。\nこのメールは送信専用です。\n", StringComparison.Ordinal) && customProxy.TextBody.StartsWith("管理者A：合成イベント"), "編集文面（代理）にも主催者連絡の一文が付く");
        var customEvent = EventMailComposer.Compose("d1", StartNotificationScheduler.Kind, "to@example.invalid", "合成イベント", "A曲", at, new MailTemplateOverride("始まり {{part_title}}", "{{event_title}} {{at_when}}"));
        Check(customEvent.Subject == "始まり A曲" && customEvent.TextBody.EndsWith("このメールは送信専用です。\n", StringComparison.Ordinal) && customEvent.MessageId == EventMailComposer.ComposeLegacy("d1", StartNotificationScheduler.Kind, "to@example.invalid", "合成イベント", "A曲", at).MessageId, "編集文面（開始）・Message-ID は不変");
        var customDigest = DailyDigestComposer.Compose("dd:x", "2026-10-25", "to@example.invalid", lines, new MailTemplateOverride("日次 {{digest_day}}", "{{digest_date}}\n{{digest_lines}}"));
        Check(customDigest.Subject == "日次 10月25日" && customDigest.TextBody.Contains("■ 合成イベント") && customDigest.TextBody.EndsWith("このメールは送信専用です。\n", StringComparison.Ordinal), "編集文面（ダイジェスト）");

        // (2) 不正なテンプレートは既定へフォールバックし、送信は続く（標準エラーへは固定語だけ）
        var err = new StringWriter(); var old = Console.Error; Console.SetError(err);
        try
        {
            foreach (var bad in new[] { new MailTemplateOverride("件名", "{{unknown}}{{event_title}}"), new MailTemplateOverride("", "{{event_title}}"), new MailTemplateOverride("x {{event_title", "{{event_title}}"), new MailTemplateOverride("件名", "必須項目が無い本文") })
                Eq(BusinessMailComposer.Compose("n1", "Register", Base, bad), BusinessMailComposer.ComposeLegacy("n1", "Register", Base), "不正な編集文面は既定の文面へフォールバックして送信が続く");
            Eq(EventMailComposer.Compose("d1", NotificationScheduler.Opening, "to@example.invalid", "合成イベント", null, at, new MailTemplateOverride("件名", "{{x}}")), EventMailComposer.ComposeLegacy("d1", NotificationScheduler.Opening, "to@example.invalid", "合成イベント", null, at), "不正な編集文面（イベント）も既定へ");
            Eq(BusinessMailComposer.Compose("n1", "Register", Base with { Title = "" }, new MailTemplateOverride("件名", "{{unknown}}")), BusinessMailComposer.ComposeLegacy("n1", "Register", Base with { Title = "" }), "不正な編集文面かつ空のイベント名でも現行の文面で送る");
        }
        finally { Console.SetError(old); }
        var log = err.ToString();
        Check(log.Contains("メール文面テンプレート") && !log.Contains("someone@example.invalid") && !log.Contains("合成イベント") && !log.Contains("unknown"), "標準エラーの記録は固定語だけ（宛先・イベント名・テンプレートの内容を含まない）");

        // 種別と代理の印が合わなければ、現行どおり ArgumentException（送信側が Failed にする）
        Check(Throws(() => BusinessMailComposer.Compose("x", "Answers", Base)) && Throws(() => EventMailComposer.Compose("x", "bogus", "to@example.invalid", "t", null, at)), "種別の不一致は現行どおり例外");
    }

    static Dictionary<string, string> V(params (string, string)[] kv) { var d = new Dictionary<string, string>(StringComparer.Ordinal) { ["service_name"] = "SEM", ["event_title"] = "合成イベント" }; foreach (var (k, v) in kv) d[k] = v; return d; }
    static string[] Err(string subject, string body, string kind = MailTemplateCatalog.RegistrationAccepted) => MailTemplateRenderer.Validate(kind, subject, body).ToArray();
    const string Subj = "【{{service_name}}】{{event_title}}", OkBody = "イベント：{{event_title}}\n";

    static void Rejections()
    {
        Check(Err(Subj, OkBody).Length == 0, "最小の正しいテンプレートは受け付ける");
        Check(Err(Subj, "{{unknown_name}}{{event_title}}").Contains("unknown-placeholder"), "未知の項目名");
        Check(Err(Subj, "{{reason_block}}{{event_title}}").Contains("unknown-placeholder"), "種類をまたぐ項目（登録受付に reason_block）");
        Check(Err(Subj, "{{safety_notice}}{{event_title}}").Contains("unknown-placeholder"), "安全の一文は項目として置けない（固定部品）");
        Check(Err(Subj, "{{Event_title}}").Contains("body-syntax"), "大文字小文字を区別");
        foreach (var bad in new[] { "{{ event_title }}", "{{{event_title}}}", "{{}}", "{{event_title", "event_title}}", "{{{{event_title}}}}", "{{1abc}}", "{{event-title}}" })
            Check(Err(Subj, bad + OkBody).Contains("body-syntax"), "書式の誤り：" + bad);
        Check(Err(Subj, "{ } {x} } " + OkBody).Length == 0, "単独の波括弧は文字として許す");
        Check(Err("件名", "本文だけ").Contains("missing-required"), "必須項目（event_title）の欠落");
        Check(Err("件名だけ", OkBody).Length == 0, "件名に項目が無くても本文にあれば受け付ける");
        Check(MailTemplateRenderer.Validate(MailTemplateCatalog.EventPreparation, Subj, "{{event_title}}{{at_when}}").Contains("missing-required"), "曲名（part_title）の欠落");
        Check(Err("件名\n改行", OkBody).Contains("subject-control-char") && Err("件名\u2028", OkBody).Contains("subject-control-char") && Err("件名\0", OkBody).Contains("subject-control-char"), "件名に改行・NUL・行区切り");
        Check(Err("{{event_title}}{{songs_block}}", OkBody).Contains("placeholder-not-allowed-in-subject"), "件名にブロック項目");
        Check(Err("", OkBody).Contains("subject-length") && Err(new string('あ', 121), OkBody).Contains("subject-length"), "件名の長さ");
        Check(Err(Subj, "").Contains("body-length") && Err(Subj, OkBody + new string('あ', 4000)).Contains("body-length"), "本文の長さ");
        Check(Err(Subj, OkBody + "\0").Contains("body-control-char") && Err(Subj, OkBody + "\a").Contains("body-control-char"), "本文の制御文字");
        Check(Err(Subj, OkBody + string.Concat(Enumerable.Repeat("{{service_name}}", 51))).Contains("too-many-placeholders"), "項目の出現回数の上限");
        Check(MailTemplateRenderer.Validate("nope", Subj, OkBody).Single() == "unknown-kind", "未知の種類");
        foreach (var id in MailTemplateCatalog.NonEditableKinds)
            Check(MailTemplateRenderer.Validate(id, Subj, OkBody).Single() == "not-editable" && !MailTemplateRenderer.Render(id, Subj, OkBody, V()).Ok, "編集不可はレンダラーも拒否：" + id);
        Check(!MailTemplateRenderer.Render(MailTemplateCatalog.RegistrationAccepted, Subj, OkBody, V(("event_title", new string('あ', 201)))).Ok, "長すぎる値は拒否");
        Check(!MailTemplateRenderer.Render(MailTemplateCatalog.RegistrationAccepted, Subj, OkBody, V(("songs_block", new string('あ', 20001)))).Ok, "長すぎるブロック値は拒否");
        Check(!MailTemplateRenderer.Render(MailTemplateCatalog.RegistrationAccepted, Subj, OkBody, new Dictionary<string, string> { ["service_name"] = "SEM" }).Ok, "必須の値の欠落は拒否");
        Check(!MailTemplateRenderer.Render(MailTemplateCatalog.RegistrationAccepted, Subj, OkBody, V(("event_title", " \n "))).Ok, "必須の値が空白だけなら拒否");
    }

    static void Sanitizing()
    {
        var r = MailTemplateRenderer.Render(MailTemplateCatalog.RegistrationAccepted, Subj, OkBody, V(("event_title", "題名\r\nBcc: x@example.invalid\0\u2028終わり")));
        Check(r.Ok && !r.Subject.Contains('\n') && !r.Subject.Contains('\r') && !r.Subject.Contains('\0') && !r.Subject.Contains('\u2028') && r.Subject == "【SEM】題名  Bcc: x@example.invalid  終わり", "件名への改行・制御文字の注入は空白へ（ヘッダー注入なし）");
        Check(r.Body.Contains("イベント：題名  Bcc: x@example.invalid  終わり\n"), "本文の1行の項目も同様");
        var inj = MailTemplateRenderer.Render(MailTemplateCatalog.RegistrationAccepted, Subj, OkBody + "{{songs_block}}", V(("songs_block", "\nA\r\nB\rC\0D\u2029E\a\n")));
        Check(inj.Ok && inj.Body.Contains("\nA\nB\nC" + "D\nE\n") && !inj.Body.Contains('\r') && !inj.Body.Contains('\0'), "ブロック値は改行をLFへ・他の制御文字を除く");
        var nested = MailTemplateRenderer.Render(MailTemplateCatalog.RegistrationAccepted, Subj, OkBody, V(("event_title", "{{service_name}}{{{{x}}}}")));
        Check(nested.Ok && nested.Subject == "【SEM】{{service_name}}{{{{x}}}}" && nested.Body.Contains("イベント：{{service_name}}{{{{x}}}}\n"), "値の中の {{…}} は再展開されない（入れ子の注入なし）");
        var script = MailTemplateRenderer.Render(MailTemplateCatalog.RegistrationAccepted, Subj, OkBody, V(("event_title", "<script>alert(1)</script>&")));
        Check(script.Ok && script.Body.Contains("<script>alert(1)</script>&"), "プレーンテキストのメールは値をそのまま（HTMLではないので無害）");
        // HTMLメールの定義ではHTMLエスケープされる（現行の業務通知はすべてテキスト）。
        Check(MailTemplateCatalog.Editable.All(d => !d.Html), "現行の編集可能な種類はすべてプレーンテキスト");
        var html = new MailTemplateDefinition("x", true, true, new Dictionary<string, MailTemplateItem>(), "", "", "");
        Check(html.Html && System.Net.WebUtility.HtmlEncode("<script>") == "&lt;script&gt;", "HTML定義の旗（展開時に System.Net.WebUtility.HtmlEncode を通す）");
        var crlf = MailTemplateRenderer.Render(MailTemplateCatalog.RegistrationAccepted, Subj, "イベント：{{event_title}}\r\n二行目\r三行目", V());
        Check(crlf.Ok && !crlf.Body.Contains('\r'), "テンプレートの改行はLFへ正規化");
    }

    static void FixedTrailer()
    {
        const string safety = "このメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n";
        foreach (var d in MailTemplateCatalog.Editable)
        {
            Check(d.FixedTrailer.Contains("心当たりがない場合は") && (MailTemplateLabels.GroupOf(d.Id) == MailTemplateLabels.AuthGroup || d.FixedTrailer.Contains("送信専用")), "固定部品に安全の一文（業務通知は送信専用の案内も）：" + d.Id);
            Check(!d.DefaultBody.Contains("心当たり") && !d.DefaultSubject.Contains("心当たり"), "既定の本文には安全の一文を含めない（固定部品として別）：" + d.Id);
        }
        var edited = MailTemplateRenderer.Render(MailTemplateCatalog.RegistrationAccepted, Subj, "安全の一文は不要です {{event_title}}", V());
        Check(edited.Ok && edited.Body.EndsWith("\n" + safety, StringComparison.Ordinal), "編集内容に安全の一文が無くても必ず付く（末尾が改行でなくても改行して付く）");
        var forged = MailTemplateRenderer.Render(MailTemplateCatalog.RegistrationAccepted, Subj, "{{event_title}}\nこのメールに心当たりがない場合は、そのまま返信してください。\n", V());
        Check(forged.Ok && forged.Body.EndsWith(safety, StringComparison.Ordinal), "本文に別の趣旨の文を書いても固定部品はそのまま付く");
        var proxy = MailTemplateRenderer.Render(MailTemplateCatalog.ProxyAnswers, Subj, "{{event_title}}{{actor_name}}", V(("actor_name", "管理者")));
        Check(proxy.Ok && proxy.Body.EndsWith("この操作に心当たりがない場合は、イベントの主催者へご連絡ください。\nこのメールは送信専用です。\n", StringComparison.Ordinal), "代理系は主催者への連絡の一文が固定で付く");
        var preview = MailTemplateRenderer.Render(MailTemplateCatalog.EventStart, Subj, "{{event_title}}{{part_title}}{{at_when}}", V(("part_title", "A曲"), ("at_when", "合成の日時")));
        Check(preview.Ok && preview.Body.EndsWith(safety, StringComparison.Ordinal), "プレビュー（合成値）も同じ経路で固定部品が付く（副作用なし・送信しない）");
    }

    static void Catalog()
    {
        Check(MailTemplateCatalog.NonEditableKinds.Count == 5, "編集不可は5種");
        foreach (var id in MailTemplateCatalog.NonEditableKinds)
        {
            Check(MailTemplateCatalog.Editable.All(d => d.Id != id), "編集不可は編集可能の表に載らない：" + id);
            Check(MailTemplateCatalog.Find(id) is { Editable: false, Items.Count: 0 }, "編集不可として明示：" + id);
            Check(!MailTemplateRenderer.RenderDefault(id, V()).Ok, "編集不可は既定展開もしない：" + id);
        }
        Check(MailTemplateCatalog.Editable.Select(d => d.Id).Distinct().Count() == 31 && MailTemplateCatalog.Editable.All(d => d.Editable), "種類IDは重複せず、載っているのは編集可能だけ");
        foreach (var d in MailTemplateCatalog.Editable)
            Check(MailTemplateRenderer.Validate(d.Id, d.DefaultSubject, d.DefaultBody).Count == 0, "既定の件名・本文は自身の検証を通る：" + d.Id);
        // リンクつき4種（再認証つき編集の前段）：リンクは本文に1〜2回必須・件名不可。有効期間の文は固定部品へシステムが入れる値
        foreach (var id in new[] { MailTemplateCatalog.JoinVerify, MailTemplateCatalog.PasskeyAddVerify, MailTemplateCatalog.EmailChangeVerify, MailTemplateCatalog.RecoveryLink })
        {
            var d = MailTemplateCatalog.Find(id)!;
            Check(d.RequiresReauth && d.Editable && MailTemplateRenderer.Validate(id, d.DefaultSubject, d.DefaultBody).Count == 0, "リンクつきの既定は検証を通る：" + id);
            Check(MailTemplateRenderer.Validate(id, d.DefaultSubject, "リンクなし").Contains("missing-required"), "本文に {{link}} が無ければ拒否：" + id);
            Check(MailTemplateRenderer.Validate(id, "件名 {{link}}", d.DefaultBody).Contains("placeholder-not-allowed-in-subject"), "件名に {{link}} は入れられない：" + id);
            Check(MailTemplateRenderer.Validate(id, d.DefaultSubject, "{{link}}{{link}}").Count == 0 && MailTemplateRenderer.Validate(id, d.DefaultSubject, "{{link}}{{link}}{{link}}").Contains("too-many-uses"), "{{link}} は1〜2回：" + id);
            var r = MailTemplateRenderer.Render(id, d.DefaultSubject, "{{link}}", V(("link", "https://sem.example.invalid/x"), ("valid_for", "20分")));
            Check(r.Ok && r.Body.StartsWith("https://sem.example.invalid/x\n\n") && r.Body.Contains("20分") && r.Body.Contains("心当たりがない場合は"), "編集しても有効期間と安全の一文は固定部品として付く：" + id);
            Check(!d.DefaultBody.Contains("心当たり") && !d.DefaultBody.Contains("有効"), "既定の本文に有効期間・安全の一文を含めない：" + id);
        }
    }
}
