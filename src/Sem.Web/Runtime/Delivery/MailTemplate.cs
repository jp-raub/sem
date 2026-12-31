using System.Globalization;
using System.Text;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// メール文面テンプレート（T30 第1段）のレンダラーと、メール種類ごとの定義表。純粋関数だけ（保存・API・画面・送信経路への接続は無い）。
/// 設計：docs/runtime/MAIL-TEMPLATE-PLACEHOLDERS.ja.md。記法は <c>{{name}}</c>（<c>[a-z][a-z0-9_]{0,31}</c>）の単純置換を1回だけ（値の中の <c>{{…}}</c> は再展開しない。条件分岐・繰り返し・関数なし）。
/// 許可リストに無い名前・書式の誤り・必須項目の欠落・長さ超過は拒否する。値は項目ごとに無害化する（1行の項目は制御文字・改行を空白へ。ブロックの項目は改行以外の制御文字を除き CR／U+2028／U+2029 を LF へ）。
/// 安全の一文（<see cref="MailTemplateDefinition.FixedTrailer"/>）は編集できる本文とは別の固定部品で、検証・プレビュー・展開のどれでも常に本文の末尾へ付く（Q34=A。テンプレートの記述では消せない・変えられない）。
/// </summary>
public static class MailTemplateRenderer
{
    public const int SubjectTemplateMax = 120, BodyTemplateMax = 4000, PlaceholderMax = 50, LineValueMax = 200, BlockValueMax = 20000, SubjectMax = 400, BodyMax = 24000;

    public sealed record Result(bool Ok, string Subject, string Body, IReadOnlyList<string> Errors);

    /// <summary>署名は差し込み項目ではなく、すべてのメールの末尾へ必ず付く。以前に保存された文面に残る <c>{{signature}}</c> は、二重にならないよう取り除いて扱う（検証・展開・表示・保存のどれでも）。</summary>
    public static string StripSignature(string template) => template.Replace("{{signature}}", "", StringComparison.Ordinal);

    /// <summary>テンプレート（件名・本文）だけを検証する。誤りの原因コードを返す（入力の文字は返さない）。空＝受け付けられる。</summary>
    public static IReadOnlyList<string> Validate(string kindId, string subjectTemplate, string bodyTemplate)
    {
        var errors = new List<string>();
        var def = MailTemplateCatalog.Find(kindId);
        if (def is null) return ["unknown-kind"];
        if (!def.Editable) return ["not-editable"];
        subjectTemplate = StripSignature(subjectTemplate ?? ""); bodyTemplate = StripSignature(bodyTemplate ?? "");
        if (subjectTemplate.Length is 0 or > SubjectTemplateMax) errors.Add("subject-length");
        if (subjectTemplate.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')) errors.Add("subject-control-char");
        if (bodyTemplate.Length is 0 or > BodyTemplateMax) errors.Add("body-length");
        if (bodyTemplate.Any(c => (char.IsControl(c) && c is not ('\n' or '\r' or '\t')) || c is '\u2028' or '\u2029')) errors.Add("body-control-char");
        var found = new HashSet<string>(StringComparer.Ordinal);
        var uses = new Dictionary<string, int>(StringComparer.Ordinal);
        var count = 0;
        foreach (var (text, isSubject) in new[] { (subjectTemplate, true), (bodyTemplate, false) })
        {
            if (!Scan(text, out var names)) { errors.Add(isSubject ? "subject-syntax" : "body-syntax"); continue; }
            foreach (var n in names)
            {
                count++;
                if (!def.Items.TryGetValue(n, out var item)) { errors.Add("unknown-placeholder"); continue; }
                if (isSubject && !item.SubjectOk) errors.Add("placeholder-not-allowed-in-subject");
                found.Add(n);
                uses[n] = uses.GetValueOrDefault(n) + 1;
            }
        }
        foreach (var (name, item) in def.Items) if (item.MaxUses > 0 && uses.GetValueOrDefault(name) > item.MaxUses) errors.Add("too-many-uses");
        if (count > PlaceholderMax) errors.Add("too-many-placeholders");
        foreach (var (name, item) in def.Items) if (item.Required && !found.Contains(name)) errors.Add("missing-required");
        return errors.Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>展開する。検証→置換→（HTMLメールなら値をHTMLエスケープ）→固定部品の付加→展開後の再検証。プレビュー（合成値）も同じ経路で副作用なし。</summary>
    public static Result Render(string kindId, string subjectTemplate, string bodyTemplate, IReadOnlyDictionary<string, string> values)
    {
        var errors = Validate(kindId, subjectTemplate, bodyTemplate);
        if (errors.Count > 0) return Fail(errors);
        subjectTemplate = StripSignature(subjectTemplate); bodyTemplate = StripSignature(bodyTemplate);
        var def = MailTemplateCatalog.Find(kindId)!;
        var clean = new Dictionary<string, string>(StringComparer.Ordinal);
        var bad = new List<string>();
        foreach (var (name, item) in def.Items)
        {
            if (!values.TryGetValue(name, out var raw)) { if (item.Required) bad.Add("missing-value"); clean[name] = ""; continue; }
            var v = item.Block ? CleanBlock(raw) : CleanLine(raw);
            if (v.Length > (item.Block ? BlockValueMax : LineValueMax)) { bad.Add("value-too-long"); continue; }
            if (item.Required && v.Length == 0) { bad.Add("missing-value"); continue; }
            clean[name] = def.Html ? System.Net.WebUtility.HtmlEncode(v) : v;
        }
        if (bad.Count > 0) return Fail(bad.Distinct(StringComparer.Ordinal).ToArray());
        var subject = Expand(subjectTemplate, clean);
        var body = Expand(bodyTemplate.Replace("\r\n", "\n").Replace('\r', '\n'), clean);
        if (body.Length > 0 && !body.EndsWith('\n')) body += "\n";
        body += Expand(def.FixedTrailer, clean); // 安全の一文（編集不可）。有効期間などシステムが入れる値だけを差し込める
        if (values.TryGetValue("signature", out var signature)) body += def.Html ? System.Net.WebUtility.HtmlEncode(CleanBlock(signature)) : CleanBlock(signature); // 署名（全体の共通項目）。すべてのメールの最後へ必ず付く（空なら何も付かない）
        var after = new List<string>();
        if (subject.Length is 0 or > SubjectMax || subject.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')) after.Add("subject-result-invalid");
        if (body.Length > BodyMax) after.Add("body-result-too-long");
        return after.Count > 0 ? Fail(after) : new Result(true, subject, body, []);
    }

    /// <summary>既定の件名・本文で展開する（現行の直書き文面と同一出力であることを検査で確かめる）。</summary>
    public static Result RenderDefault(string kindId, IReadOnlyDictionary<string, string> values)
        => MailTemplateCatalog.Find(kindId) is { Editable: true } d ? Render(kindId, d.DefaultSubject, d.DefaultBody, values) : Fail(["not-editable"]);

    static Result Fail(IReadOnlyList<string> errors) => new(false, "", "", errors);

    internal static string CleanLine(string v) => string.Concat(v.Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c)).Trim();

    internal static string CleanBlock(string v) => string.Concat(v.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\u2028', '\n').Replace('\u2029', '\n').Where(c => c == '\n' || !char.IsControl(c)));

    // 1回だけの置換。値は走査しない（値の中の {{…}} は再展開されない）。検証済みの文字列だけが入る。
    static string Expand(string template, Dictionary<string, string> values)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < template.Length; i++)
        {
            if (template[i] == '{' && i + 1 < template.Length && template[i + 1] == '{')
            {
                var end = template.IndexOf("}}", i + 2, StringComparison.Ordinal);
                sb.Append(values[template[(i + 2)..end]]);
                i = end + 1;
            }
            else sb.Append(template[i]);
        }
        return sb.ToString();
    }

    // 書式の検査。「{{name}}」の完全な形だけを許す。{{{x}}}・{{ x }}・{{}}・閉じない {{・単独の }} は誤り。単独の { または } は文字として許す。
    static bool Scan(string t, out List<string> names)
    {
        names = [];
        for (var i = 0; i < t.Length; i++)
        {
            if (t[i] == '{' && i + 1 < t.Length && t[i + 1] == '{')
            {
                var j = i + 2;
                if (j >= t.Length || t[j] is < 'a' or > 'z') return false;
                var start = j;
                while (j < t.Length && (t[j] is >= 'a' and <= 'z' || t[j] is >= '0' and <= '9' || t[j] == '_')) j++;
                if (j - start > 32 || j + 1 >= t.Length || t[j] != '}' || t[j + 1] != '}') return false;
                names.Add(t[start..j]);
                i = j + 1;
            }
            else if (t[i] == '}' && i + 1 < t.Length && t[i + 1] == '}') return false;
        }
        return true;
    }
}

/// <summary>差し込み項目1つの定義。<c>Block</c>＝省略可能な複数行の部分（コード側が改行込みで返す。空なら空文字）。</summary>
public sealed record MailTemplateItem(bool SubjectOk, bool Required, bool Block = false, int MaxUses = 0);

/// <summary>メール種類の定義。<c>Editable=false</c> は編集不可（コード固定の文言のまま。テンプレート機構を通さない）。<c>FixedTrailer</c>＝必須かつ文言変更不可の固定部品（安全の一文＋送信専用の案内）。</summary>
public sealed record MailTemplateDefinition(string Id, bool Editable, bool Html, IReadOnlyDictionary<string, MailTemplateItem> Items, string DefaultSubject, string DefaultBody, string FixedTrailer, bool RequiresReauth = false);

/// <summary>メール種類の定義表（業務通知8種＋認証まわりのリンクなし6種。設計書の分類の編集不可5種は編集不可として明示）。リンクつき4種は再認証つきの次段で追加する。</summary>
public static class MailTemplateCatalog
{
    public const string RegistrationAccepted = "registration.accepted", RegistrationReleased = "registration.released", ProxyRegister = "proxy.register", ProxyAnswers = "proxy.answers",
        DigestDaily = "digest.daily", DigestDailyGlobal = "digest.daily.global", EventOpening = "event.opening", EventPreparation = "event.preparation", EventStart = "event.start", AdminNotice = "admin.notice", UserNotice = "notice.user",
        SpectatorConfirmed = "spectator.confirmed", SpectatorWaiting = "spectator.waiting", SpectatorReleased = "spectator.released", ReleaseRequested = "release.requested", RegistrationMixed = "registration.mixed";

    /// <summary>認証まわりの通知（リンクなしの本人宛の知らせ）6種。リンクつき4種（join.verify・passkey.add.verify・email.change.verify・recovery.link）は再認証つきの次段で追加する。</summary>
    public const string JoinNotice = "join.notice", PasskeyAdded = "passkey.added", PasskeyDeleted = "passkey.deleted",
        EmailChangeUnavailable = "email.change.unavailable", EmailChanged = "email.changed", RecoveryCompleted = "recovery.completed", JoinCompleted = "join.completed";

    /// <summary>認証まわりのリンクつき4種（T30 ⑤ 段階B）。文面の編集には再認証を要する（Q33=A）。編集には再認証つきの保存（<c>credential</c>）を要し、画面の一覧には <see cref="ListReauthKinds"/> が true になるまで出さない。</summary>
    public const string JoinVerify = "join.verify", PasskeyAddVerify = "passkey.add.verify", EmailChangeVerify = "email.change.verify", RecoveryLink = "recovery.link", PasskeyDeleteVerify = "passkey.delete.verify";

    /// <summary>アカウント削除まわりの本人宛3種（受付・承認と復旧キー・完了）。</summary>
    public const string AccountDeletionRequested = "account.deletion.requested", AccountDeletionApproved = "account.deletion.approved", AccountDeletionCompleted = "account.deletion.completed";

    /// <summary>リンクつき4種を一覧（編集画面）に出すか。再認証つきの保存API・画面（段階B）が入ったので true。</summary>
    public const bool ListReauthKinds = true;

    /// <summary>APIで編集できる種類か（編集可能な種類。再認証を要する種類は、保存に再認証の資格情報を要する）。</summary>
    public static bool UserEditable(MailTemplateDefinition? d) => d is { Editable: true };

    /// <summary>編集不可の5種（設計書2章。メール送信設定が未完・DBが空・ホスト運用者のCLIから送るため、DBのテンプレートに依存しない）。</summary>
    public static readonly IReadOnlyList<string> NonEditableKinds = ["setup.guide", "recovery.emergency", "setup.mailprobe", "mailsettings.verify", "mailsettings.verify.setup"];

    const string Intro = "{{service_name}}（Session Event Manager）です。\n\n";
    const string Safety = "このメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n";
    const string ProxySafety = "この操作に心当たりがない場合は、イベントの主催者へご連絡ください。\nこのメールは送信専用です。\n";

    static MailTemplateItem Line(bool subjectOk = false, bool required = false) => new(subjectOk, required);
    static MailTemplateItem Block() => new(false, false, true);
    static MailTemplateItem LinkItem() => new(false, true, false, MaxUses: 2); // 本文に1〜2回必須・件名には入れられない

    static Dictionary<string, MailTemplateItem> Common() => new(StringComparer.Ordinal) { ["service_name"] = Line(subjectOk: true) }; // 署名は差し込み項目ではない。すべてのメールの末尾へ必ず付く（レンダラーが付加する）

    static MailTemplateDefinition Def(string id, Dictionary<string, MailTemplateItem> extra, string subject, string body, string trailer)
    {
        foreach (var (k, v) in Common()) extra.TryAdd(k, v);
        return new MailTemplateDefinition(id, true, false, extra, subject, body, trailer); // 署名はレンダラーが末尾へ付ける。既定では空（出力は現行と同じ）
    }

    // リンクつきの認証メール。有効期間の文はシステムが入れる値（{{valid_for}}）で、安全の一文と同じ固定部品に入れる（テンプレートの記述では消せず、実際の期限と食い違わない）。
    static MailTemplateDefinition Link(string id, string subject, string body, string trailer)
        => Auth(id, Items(("link", LinkItem()), ("valid_for", Line())), subject, body, trailer) with { RequiresReauth = true };

    static Dictionary<string, MailTemplateItem> Items(params (string Name, MailTemplateItem Item)[] items) => items.ToDictionary(x => x.Name, x => x.Item, StringComparer.Ordinal);

    static readonly MailTemplateItem EventTitle = Line(subjectOk: true, required: true);

    // 認証の知らせは「SEM（Session Event Manager）です。」の導入と送信専用の案内を持たない（現行の文面と同じ）。安全の一文は種類ごとの固定部品（先頭に空行）。
    static MailTemplateDefinition Auth(string id, Dictionary<string, MailTemplateItem> extra, string subject, string body, string trailer) => Def(id, extra, subject, body, "\n" + trailer);

    static readonly IReadOnlyList<MailTemplateDefinition> Definitions =
    [
        Def(RegistrationAccepted, Items(("event_title", EventTitle), ("event_when_line", Block()), ("songs_block", Block())),
            "【{{service_name}}】演奏登録を受け付けました：{{event_title}}",
            Intro + "次のイベントへの演奏登録を受け付けました。\n\nイベント：{{event_title}}\n{{event_when_line}}{{songs_block}}\n現在の登録状況は {{service_name}} のイベントページで確認できます。\n", Safety),
        Def(RegistrationReleased, Items(("event_title", EventTitle), ("event_when_line", Block()), ("songs_block", Block()), ("reason_block", Block())),
            "【{{service_name}}】演奏登録を解除しました：{{event_title}}",
            Intro + "次のイベントの演奏登録が解除されました。\n\nイベント：{{event_title}}\n{{event_when_line}}{{songs_block}}{{reason_block}}\n現在の登録状況は {{service_name}} のイベントページで確認できます。\n", Safety),
        Def(ProxyRegister, Items(("event_title", EventTitle), ("actor_name", Line(required: true)), ("kind_label", Line()), ("event_when_line", Block()), ("done_line", Block()), ("songs_block", Block()), ("reason_block", Block())),
            "【{{service_name}}】管理者があなたの演奏登録を行いました：{{event_title}}",
            Intro + "{{actor_name}} さん（管理者）が、あなたの代わりに演奏登録を行いました。\n\n種類：{{kind_label}}\nイベント：{{event_title}}\n{{event_when_line}}{{done_line}}{{songs_block}}{{reason_block}}\n現在の登録状況は {{service_name}} のイベントページで確認できます。\n", ProxySafety),
        Def(ProxyAnswers, Items(("event_title", EventTitle), ("actor_name", Line(required: true)), ("kind_label", Line()), ("event_when_line", Block()), ("done_line", Block())),
            "【{{service_name}}】管理者があなたの回答を更新しました：{{event_title}}",
            Intro + "{{actor_name}} さん（管理者）が、あなたの代わりに設問への回答を更新しました。\n\n種類：{{kind_label}}\nイベント：{{event_title}}\n{{event_when_line}}{{done_line}}\n回答の内容は {{service_name}} のイベントページで確認できます。\n", ProxySafety),
        // 設計書は digest_date を件名（M月d日）・本文（yyyy年M月d日（曜））の両用としたが、整形が違うため件名用に digest_day を分けた（食い違い）。
        Def(DigestDaily, Items(("digest_date", Line(required: true)), ("digest_day", Line(subjectOk: true)), ("digest_lines", new MailTemplateItem(false, true, true)), ("digest_total", Line())),
            "【{{service_name}}】日次ダイジェスト：{{digest_day}}の演奏登録・解除",
            Intro + "{{digest_date}}（日本時間）に確定した演奏登録・解除の件数です。成功した操作だけを数えています。\n\n{{digest_lines}}\n合計：{{digest_total}}\n\n詳しくは {{service_name}} のイベントページで確認できます。\n", Safety),
        // 全体管理者向け（すべてのイベントの件数）。イベント管理者向け（DigestDaily）とは文面を別に持つ。
        Def(DigestDailyGlobal, Items(("digest_date", Line(required: true)), ("digest_day", Line(subjectOk: true)), ("digest_lines", new MailTemplateItem(false, true, true)), ("digest_total", Line())),
            "【{{service_name}}】日次ダイジェスト（全体）：{{digest_day}}の演奏登録・解除",
            Intro + "{{digest_date}}（日本時間）に、サービス全体（すべてのイベント）で確定した演奏登録・解除の件数です。成功した操作だけを数えています。\n\n{{digest_lines}}\n合計：{{digest_total}}\n\n詳しくは {{service_name}} のイベントページで確認できます。\n", Safety),
        Def(EventOpening, Items(("event_title", EventTitle), ("at_label", Line()), ("at_when", Line(required: true))),
            "【{{service_name}}】まもなく開催です：{{event_title}}",
            Intro + "次のイベントの開催が近づいています。\n\nイベント：{{event_title}}\n{{at_label}}{{at_when}}\n\n詳しくは {{service_name}} のイベントページで確認できます。\nこの通知のメールは、{{service_name}} の通知設定でいつでもオフにできます。\n", Safety),
        Def(EventPreparation, Items(("event_title", EventTitle), ("part_title", Line(subjectOk: true, required: true)), ("at_label", Line()), ("at_when", Line(required: true))),
            "【{{service_name}}】演奏の準備をお願いします：{{event_title}}",
            Intro + "あなたが演奏登録している曲の準備の時間が近づいています。\n\nイベント：{{event_title}}\n曲：{{part_title}}\n{{at_label}}{{at_when}}\n\n詳しくは {{service_name}} のイベントページで確認できます。\nこの通知のメールは、{{service_name}} の通知設定でいつでもオフにできます。\n", Safety),
        Def(EventStart, Items(("event_title", EventTitle), ("part_title", Line(subjectOk: true, required: true)), ("at_label", Line()), ("at_when", Line(required: true))),
            "【{{service_name}}】演奏が始まりました：{{event_title}}",
            Intro + "あなたが通知を希望した曲・パートが始まりました。\n\nイベント：{{event_title}}\n曲・パート：{{part_title}}\n{{at_label}}{{at_when}}\n\n詳しくは {{service_name}} のイベントページで確認できます。\nこの通知のメールは、{{service_name}} の通知設定でいつでもオフにできます。\n", Safety),
        // 管理者向け通知（承認の依頼など）のメール。件名・本文の中身（notice_title・notice_body）はサーバーの固定文（利用者の入力・メール・トークンを含まない）。
        Def(AdminNotice, Items(("notice_title", Line(subjectOk: true, required: true)), ("notice_body", new MailTemplateItem(false, true, true))),
            "【{{service_name}}】{{notice_title}}",
            Intro + "管理者向けのお知らせです。\n\n{{notice_title}}\n{{notice_body}}\n\n詳しくは {{service_name}} のメッセージ（受信箱）で確認できます。\nこの通知のメールは、サービス管理の「管理者向け通知の設定」でいつでもオフにできます。\n", Safety),
        // 受信箱の通知のメール（日時・会場の変更、繰り上げ、公開・フェーズの変更、チェックインなど）。件名・本文の中身（notice_title・notice_body）はサーバーの固定文。
        Def(UserNotice, Items(("notice_title", Line(subjectOk: true, required: true)), ("notice_body", new MailTemplateItem(false, true, true))),
            "【{{service_name}}】{{notice_title}}",
            Intro + "{{notice_title}}\n\n{{notice_body}}\n\n詳しくは {{service_name}} のメッセージ（受信箱）で確認できます。\nこの通知のメールは、マイアカウントの通知設定でいつでもオフにできます。\n", Safety),
        // 認証まわりの通知（T30 ⑤・リンクなし6種）。既定の件名・本文は現行の直書きと同一出力（サービス名が既定の「SEM」のとき）。
        Auth(JoinNotice, Items(("site_url", Line())),
            "{{service_name}} 登録済みのメールアドレスで登録が試みられました",
            "このメールアドレスは {{service_name}} にすでに登録されています。\n\n登録のお手続きが試みられましたが、新しいアカウントは作成していません。ご自身の操作であれば、次のアドレスからパスキーでログインしてください。\n{{site_url}}\n",
            "心当たりがない場合は、何もする必要はありません。\n"),
        Auth(PasskeyAdded, Items(),
            "{{service_name}} パスキーが追加されました",
            "{{service_name}} のアカウントにパスキーが追加されました。\n",
            "心当たりがない場合は、ログイン後にアカウントのパスキー一覧を確認し、管理者へ連絡してください。\n"),
        Auth(PasskeyDeleted, Items(),
            "{{service_name}} パスキーが削除されました",
            "{{service_name}} のアカウントからパスキーが削除されました。\n",
            "心当たりがない場合は、ログイン後にアカウントのパスキー一覧を確認し、管理者へ連絡してください。\n"),
        Auth(EmailChangeUnavailable, Items(),
            "{{service_name}} メールアドレス変更について",
            "{{service_name}} のアカウントのメールアドレスをこのアドレスへ変更する操作が行われましたが、このアドレスへは変更できません。\n",
            "心当たりがない場合は、このメールを破棄してください。\n"),
        Auth(EmailChanged, Items(),
            "{{service_name}} メールアドレスが変更されました",
            "{{service_name}} のアカウントのメールアドレスが変更されました。以後、ログインには新しいメールアドレスを使用してください。\n",
            "心当たりがない場合は、管理者へ連絡してください。\n"),
        Auth(RecoveryCompleted, Items(),
            "{{service_name}} パスキーの復旧が完了しました",
            "{{service_name}} のアカウントのパスキーの復旧が完了し、新しいパスキーが登録されました。以降は新しいパスキーでログインできます。\n",
            "心当たりがない場合は、すぐに管理者へ連絡してください。\n"),
        Auth(JoinCompleted, Items(),
            "{{service_name}} アカウントの登録が完了しました",
            "{{service_name}} のアカウントの登録が完了しました。以降は、登録したパスキーでログインできます。\n",
            "心当たりがない場合は、管理者へ連絡してください。\n"),
        // 観覧・取り消し申請の受付（QNT42＝A）。現行の直書きと同一出力。
        Def(SpectatorConfirmed, Items(("event_title", EventTitle), ("event_when_line", Block())),
            "【{{service_name}}】観覧が確定しました：{{event_title}}",
            Intro + "次のイベントの観覧が確定しました。\n\nイベント：{{event_title}}\n{{event_when_line}}\n現在の状況は {{service_name}} のイベントページで確認できます。\n", Safety),
        Def(SpectatorWaiting, Items(("event_title", EventTitle), ("event_when_line", Block())),
            "【{{service_name}}】キャンセル待ちを受け付けました：{{event_title}}",
            Intro + "次のイベントの観覧のキャンセル待ちを受け付けました。\n\nイベント：{{event_title}}\n{{event_when_line}}\n現在の状況は {{service_name}} のイベントページで確認できます。\n", Safety),
        Def(SpectatorReleased, Items(("event_title", EventTitle), ("event_when_line", Block())),
            "【{{service_name}}】観覧を取り消しました：{{event_title}}",
            Intro + "次のイベントの観覧を取り消しました。\n\nイベント：{{event_title}}\n{{event_when_line}}\n現在の状況は {{service_name}} のイベントページで確認できます。\n", Safety),
        Def(ReleaseRequested, Items(("event_title", EventTitle), ("event_when_line", Block())),
            "【{{service_name}}】参加の取り消しを申請しました：{{event_title}}",
            Intro + "次のイベントの参加の取り消しの申請を受け付けました。管理者の承認をお待ちください。\n\nイベント：{{event_title}}\n{{event_when_line}}\n現在の状況は {{service_name}} のイベントページで確認できます。\n", Safety),
        // 種類が混ざる1通（QNT32〜35）。編集できるのは件名と前後の文だけ。変更の内容の並び（{{changes_block}}）はシステムが入れる必須の値。
        Def(RegistrationMixed, Items(("event_title", EventTitle), ("event_when_line", Block()), ("changes_block", new MailTemplateItem(false, true, true))),
            "【{{service_name}}】申し込み内容の変更のお知らせ：{{event_title}}",
            Intro + "次のイベントの申し込み内容に、次の変更がありました。\n\nイベント：{{event_title}}\n{{event_when_line}}\n変更の内容：\n{{changes_block}}\n現在の状況は {{service_name}} のイベントページで確認できます。\n", Safety),
        // リンクつき4種（T30 ⑤ 段階B）。既定は現行の直書きと同一出力。
        Link(JoinVerify, "{{service_name}} メールアドレスの確認",
            "{{service_name}} への登録を受け付けました。\n\n次のリンクを開き、画面の案内に従ってメールアドレスの確認とパスキーの登録を進めてください。\n{{link}}\n",
            "このリンクは発行から{{valid_for}}で無効になります。心当たりがない場合は、このメールを破棄してください。\n"),
        Link(PasskeyAddVerify, "{{service_name}} パスキー追加の確認",
            "{{service_name}} のアカウントへパスキーを追加する操作を受け付けました。\n\n次のリンクを開き、画面の案内に従ってメールアドレスの確認を完了してください。\n{{link}}\n",
            "このリンクは追加の操作を始めてから{{valid_for}}以内に限り有効です。心当たりがない場合は、このメールを破棄してください。\n"),
        Link(EmailChangeVerify, "{{service_name}} メールアドレス変更の確認",
            "{{service_name}} のアカウントのメールアドレスをこのアドレスへ変更する操作を受け付けました。\n\n次のリンクを開き、画面の案内に従って変更を完了してください。\n{{link}}\n",
            "このリンクは確認の操作を始めてから{{valid_for}}以内に限り有効です。心当たりがない場合は、このメールを破棄してください。\n"),
        Link(RecoveryLink, "{{service_name}} パスキーの復旧について",
            "{{service_name}} のアカウントのパスキーの復旧が開始されました。これまでのパスキーは無効になり、アカウントは一時的に停止されています。\n\n次のリンクを開き、画面の案内に従って新しいパスキーを登録してください。\n{{link}}\n",
            "このリンクは復旧の開始から{{valid_for}}以内に限り有効です。心当たりがない場合は、リンクを開かずに管理者へ連絡してください。\n"),
        Link(PasskeyDeleteVerify, "{{service_name}} パスキー削除の確認",
            "{{service_name}} のアカウントからパスキーを削除する操作を受け付けました。\n\n次のリンクを開き、メールアドレスの確認を完了してください。その後、元の画面へ戻ってパスキーでの本人確認に進みます。\n{{link}}\n",
            "このリンクは削除の操作を始めてから{{valid_for}}以内に限り有効です。心当たりがない場合は、このメールを破棄してください（パスキーは削除されません）。\n"),
        // アカウント削除の3種。現行の直書きと同一出力（安全の一文は固定部品）。復旧キーは承認のメールにだけ入る必須の値。
        Auth(AccountDeletionRequested, Items(("display_name", Line())),
            "{{service_name}} アカウント削除の申請を受け付けました",
            "{{display_name}} さん\n\n{{service_name}} のアカウントの削除の申請を受け付けました。管理者が内容を確認し、承認または却下します。\n\n承認されると、アカウントは削除され、その旨と復旧キーをメールでお知らせします。却下された場合や、取り下げた場合は、アカウントはそのまま使えます。\n", "心当たりがない場合は、すぐにログインして申請を取り下げ、管理者へ連絡してください。\n"),
        Auth(AccountDeletionApproved, Items(("display_name", Line()), ("recovery_key", Line(required: true))),
            "{{service_name}} アカウント削除のお知らせと復旧キー",
            "{{display_name}} さん\n\n{{service_name}} のアカウントの削除が承認されました。アカウントのメールアドレス・パスキー・プロフィールなどは削除されます（表示名と、参加登録などの履歴は残ります）。\n\n復旧キー：{{recovery_key}}\n\nこのキーは、削除前のアカウントの履歴を新しいアカウントへ引き継ぐ復旧の申請に使います。キーはこのメールにだけ記載しています。再発行できませんので、大切に保管してください。キーを知る人は誰でも復旧を申請できるため、他の人へ見せないでください。\n復旧を申請できるのは、新しいアカウントの登録から1週間以内で、イベントへの参加登録などをしていない間だけです。\n", "心当たりがない場合は、すぐに管理者へ連絡してください。\n"),
        Auth(AccountDeletionCompleted, Items(("display_name", Line())),
            "{{service_name}} アカウントの削除が完了しました",
            "{{display_name}} さん\n\n{{service_name}} のアカウントの削除が完了しました。メールアドレス・パスキー・プロフィールなどは消去されています。\n\nこのメールに復旧キーは書かれていません（キーは、削除の承認をお知らせしたメールにだけ記載しています）。\n", "心当たりがない場合は、管理者へお問い合わせください。\n"),
    ];

    /// <summary>編集可能な種類の定義表（編集不可の5種は載らない）。</summary>
    public static IReadOnlyList<MailTemplateDefinition> Editable => Definitions.Where(d => d.Editable && (!d.RequiresReauth || ListReauthKinds)).ToArray();

    public static MailTemplateDefinition? Find(string id)
        => Definitions.FirstOrDefault(d => d.Id == id) ?? (NonEditableKinds.Contains(id) ? new MailTemplateDefinition(id, false, false, new Dictionary<string, MailTemplateItem>(), "", "", "") : null);
}

/// <summary>送信データ（現行の組み立ての入力）から差し込み値を作る。送信経路（第2段）が <see cref="MailTemplateComposition"/> 経由で使う本番の接続口。</summary>
public static class MailTemplateValues
{
    const string Default = "SEM";

    public static (string KindId, Dictionary<string, string> Values) ForBusiness(string kind, BusinessMailOutbox.Payload p)
    {
        var values = Base(p.Title);
        if (kind == BusinessMailOutbox.Register && p.Op == BusinessMailOutbox.ProxyRegister) return (MailTemplateCatalog.ProxyRegister, Proxy(values, p, "代理による演奏登録", "登録した曲とパート："));
        if (kind == BusinessMailOutbox.Answers && p.Op == BusinessMailOutbox.ProxyAnswers) return (MailTemplateCatalog.ProxyAnswers, Proxy(values, p, "代理による回答の更新", null));
        if (p.Op is not null || kind == BusinessMailOutbox.Answers) throw new ArgumentException("kind");
        var release = kind == BusinessMailOutbox.Release;
        if (When(p.At) is { } when) values["event_when_line"] = "開催日時：" + when + "\n";
        values["songs_block"] = Songs(p, release ? "解除された曲とパート：" : "登録した曲とパート：");
        if (release && p.Reason.Length > 0) values["reason_block"] = "\n解除の理由：\n" + p.Reason + "\n";
        return (release ? MailTemplateCatalog.RegistrationReleased : MailTemplateCatalog.RegistrationAccepted, values);
    }

    /// <summary>観覧・取り消し申請の受付の差し込み値（QNT42）。種類IDは1通にまとめたもの（<c>Extra</c> あり）なら <see cref="MailTemplateCatalog.RegistrationMixed"/>。</summary>
    public static (string KindId, Dictionary<string, string> Values) ForItem(string kind, BusinessMailOutbox.Payload p, string? leaderLine = null)
    {
        var values = Base(p.Title);
        if (When(p.At) is { } when) values["event_when_line"] = "開催日時：" + when + "\n";
        if (p.Extra is { Length: > 0 })
        {
            var sb = new StringBuilder("・").Append(leaderLine).Append('\n');
            foreach (var line in p.Extra) sb.Append('・').Append(line).Append('\n');
            values["changes_block"] = sb.ToString();
            return (MailTemplateCatalog.RegistrationMixed, values);
        }
        var id = kind switch
        {
            RegistrationMailItems.SpectatorConfirmed => MailTemplateCatalog.SpectatorConfirmed,
            RegistrationMailItems.SpectatorWaiting => MailTemplateCatalog.SpectatorWaiting,
            RegistrationMailItems.SpectatorReleased => MailTemplateCatalog.SpectatorReleased,
            RegistrationMailItems.ReleaseRequested => MailTemplateCatalog.ReleaseRequested,
            _ => throw new ArgumentException("kind")
        };
        return (id, values);
    }

    /// <summary>登録・解除の通知を1通にまとめたものか（<c>Extra</c> あり）。文面の種類IDを決めるために使う。</summary>
    public static string BusinessKindId(string kind, BusinessMailOutbox.Payload p) => p.Extra is { Length: > 0 } ? MailTemplateCatalog.RegistrationMixed : ForBusiness(kind, p).KindId;

    static Dictionary<string, string> Proxy(Dictionary<string, string> values, BusinessMailOutbox.Payload p, string kindLabel, string? songsHeading)
    {
        values["actor_name"] = p.By ?? "";
        values["kind_label"] = kindLabel;
        if (When(p.At) is { } when) values["event_when_line"] = "開催日時：" + when + "\n";
        if (p.On is not null && When(p.On) is { } done) values["done_line"] = "操作日時：" + done + "\n";
        if (songsHeading is not null) values["songs_block"] = Songs(p, songsHeading);
        if (songsHeading is not null && p.Reason.Length > 0) values["reason_block"] = "\n管理者が入力した理由：\n" + p.Reason.Replace("\r\n", "\n").Replace('\r', '\n') + "\n";
        return values;
    }

    public static (string KindId, Dictionary<string, string> Values) ForEvent(string kind, string eventTitle, string? partTitle, DateTimeOffset at)
    {
        var values = Base(BusinessMailOutbox.Clean(eventTitle));
        values["at_when"] = Jst(at);
        string id;
        switch (kind)
        {
            case NotificationScheduler.Opening: id = MailTemplateCatalog.EventOpening; values["at_label"] = "開催日時："; break;
            case NotificationScheduler.Preparation: id = MailTemplateCatalog.EventPreparation; values["at_label"] = "開始予定："; values["part_title"] = AuditDetailText.Name(partTitle, "（名称なし）"); break;
            case StartNotificationScheduler.Kind: id = MailTemplateCatalog.EventStart; values["at_label"] = "開始時刻："; values["part_title"] = AuditDetailText.Name(partTitle, "（名称なし）"); break;
            default: throw new ArgumentException("kind");
        }
        return (id, values);
    }

    /// <summary>管理者向け通知のメール。件名・本文は受信箱の通知（固定文）をそのまま差し込む。</summary>
    /// <summary>受信箱の通知のメール。件名・本文は受信箱の通知（サーバーの固定文）をそのまま差し込む。</summary>
    public static (string KindId, Dictionary<string, string> Values) ForNotice(string title, string body) =>
        (MailTemplateCatalog.UserNotice, new(StringComparer.Ordinal) { ["service_name"] = Default, ["notice_title"] = title, ["notice_body"] = body });

    public static (string KindId, Dictionary<string, string> Values) ForAdminNotice(string title, string body) =>
        (MailTemplateCatalog.AdminNotice, new(StringComparer.Ordinal) { ["service_name"] = Default, ["notice_title"] = title, ["notice_body"] = body });

    public static (string KindId, Dictionary<string, string> Values) ForDigest(string day, IReadOnlyList<(string Title, int Registered, int Released)> lines, bool global = false)
    {
        var date = DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        foreach (var l in lines) sb.Append("■ ").Append(l.Title).Append("\n  登録 ").Append(l.Registered).Append("件・解除 ").Append(l.Released).Append("件\n");
        return (global ? MailTemplateCatalog.DigestDailyGlobal : MailTemplateCatalog.DigestDaily, new(StringComparer.Ordinal)
        {
            ["service_name"] = Default,
            ["digest_date"] = date.ToString("yyyy年M月d日", CultureInfo.InvariantCulture) + "（" + "日月火水木金土"[(int)date.DayOfWeek] + "）",
            ["digest_day"] = date.ToString("M月d日", CultureInfo.InvariantCulture),
            ["digest_lines"] = sb.ToString(),
            ["digest_total"] = "登録 " + lines.Sum(l => l.Registered) + "件・解除 " + lines.Sum(l => l.Released) + "件"
        });
    }

    static Dictionary<string, string> Base(string title) => new(StringComparer.Ordinal) { ["service_name"] = Default, ["event_title"] = title };

    static string Songs(BusinessMailOutbox.Payload p, string heading)
    {
        if (p.Songs is not { Length: > 0 }) return "";
        var sb = new StringBuilder("\n").Append(heading).Append('\n');
        foreach (var line in p.Songs) sb.Append(line).Append('\n');
        if (p.More > 0) sb.Append("ほか").Append(p.More.ToString(CultureInfo.InvariantCulture)).Append("曲は省略しました。\n");
        return sb.ToString();
    }

    static string? When(string at) => EventListReader.Instant(at) is { } i ? Jst(i) : null;

    static string Jst(DateTimeOffset at)
    {
        var jst = at.ToOffset(TimeSpan.FromHours(9));
        return jst.ToString("yyyy年M月d日", CultureInfo.InvariantCulture) + "（" + "日月火水木金土"[(int)jst.DayOfWeek] + "）" + jst.ToString("HH:mm", CultureInfo.InvariantCulture) + "（日本時間）";
    }
}

/// <summary>送信経路へ渡す編集文面（件名・本文のテンプレート）。保存表 <c>MailTemplates</c> から <see cref="MailTemplateStore"/> が読む。null＝既定文面。</summary>
public sealed record MailTemplateOverride(string Subject, string Body);

/// <summary>
/// 送信経路とレンダラーの接続（T30 第2段）。件名・本文を作る。次の順に安全側へ倒し、どの場合も送信は止めない。
/// (1) 編集文面があればそれを展開（安全の一文は常に付く）、(2) 展開できない・編集文面が無ければ既定文面、(3) 既定文面でも展開できない（空のイベント名・値の長さ超過・無害化で値が変わる等）ときは現行の直書き文面（<paramref name="legacy"/>）。
/// 既定文面は「値が無害化で変わらない」ときだけレンダラーを通す（変わるなら現行の直書き出力を保つため退避）。記録は固定語だけ（理由・個人情報・メールアドレスは出さない）。
/// </summary>
public static class MailTemplateComposition
{
    public static (string Subject, string Body) Build(string kindId, IReadOnlyDictionary<string, string> values, MailTemplateOverride? template, Func<(string Subject, string Body)> legacy, MailTemplateCommon? common = null)
    {
        if (common is not null) // 共通項目（サービス名・署名）は全文面へ同じ規則で差し込む（値は項目の無害化を通る）。既定の共通項目なら値は現行と同じ
        {
            var merged = new Dictionary<string, string>(values, StringComparer.Ordinal) { ["service_name"] = common.ServiceName, ["signature"] = common.SignatureBlock };
            values = merged;
        }
        if (template is not null)
        {
            if (TryRender(kindId, values, template, out var custom)) return custom;
            Console.Error.WriteLine("メール文面テンプレート：編集文面を展開できないため既定の文面で送ります（" + kindId + "）");
        }
        if (TryRender(kindId, values, null, out var normal)) return normal;
        if (template is null) Console.Error.WriteLine("メール文面テンプレート：既定の文面を展開できないため現行の文面で送ります（" + kindId + "）");
        return legacy();
    }

    static bool TryRender(string kindId, IReadOnlyDictionary<string, string> values, MailTemplateOverride? template, out (string Subject, string Body) result)
    {
        result = default;
        try
        {
            if (template is null && !Unaltered(kindId, values)) return false;
            var r = template is null ? MailTemplateRenderer.RenderDefault(kindId, values) : MailTemplateRenderer.Render(kindId, template.Subject, template.Body, values);
            if (!r.Ok) return false;
            result = (r.Subject, r.Body);
            return true;
        }
        catch (Exception) { return false; } // 想定外でも送信を止めない（理由は記録しない）
    }

    // 既定文面は現行の直書きと同一出力でなければならない。値がレンダラーの無害化・長さ制限で変わるなら、現行の出力を保つため直書きへ退避する。
    static bool Unaltered(string kindId, IReadOnlyDictionary<string, string> values)
    {
        var def = MailTemplateCatalog.Find(kindId);
        if (def is null) return false;
        foreach (var (name, v) in values)
        {
            if (!def.Items.TryGetValue(name, out var item)) continue;
            var clean = item.Block ? MailTemplateRenderer.CleanBlock(v) : MailTemplateRenderer.CleanLine(v);
            if (!string.Equals(clean, v, StringComparison.Ordinal)) return false;
            if (v.Length > (item.Block ? MailTemplateRenderer.BlockValueMax : MailTemplateRenderer.LineValueMax)) return false;
        }
        return true;
    }
}
