using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime.PushDelivery;
namespace Sem.Web.Runtime;

/// <summary>メール文面（業務通知8種・認証まわりの通知）の画面用の名前。コード定数（migrationなし）。</summary>
public static class MailTemplateLabels
{
    public const string Group = "business", AuthGroup = "authentication";

    public static string GroupOf(string id) => AuthKinds.Contains(id) ? AuthGroup : Group;

    /// <summary>通知内容の設定の画面で「管理者向け」に出す種類（管理者へ送るメール）。それ以外は「ユーザー向け」。</summary>
    public static string AudienceOf(string id) => AdminKinds.Contains(id) ? "admin" : "user";

    static readonly HashSet<string> AdminKinds = [MailTemplateCatalog.AdminNotice, MailTemplateCatalog.DigestDaily, MailTemplateCatalog.DigestDailyGlobal];

    /// <summary>一覧に出す「送信されるタイミング」（画面用の固定の説明）。</summary>
    public static string Timing(string id) => Timings.GetValueOrDefault(id, "");

    static readonly Dictionary<string, string> Timings = new(StringComparer.Ordinal)
    {
        [MailTemplateCatalog.RegistrationAccepted] = "演奏登録（曲・パートの申し込み）が受け付けられたとき",
        [MailTemplateCatalog.RegistrationReleased] = "演奏登録が解除されたとき（本人・管理者のどちらの操作でも）",
        [MailTemplateCatalog.ProxyRegister] = "管理者が、本人の代わりに演奏登録を行ったとき",
        [MailTemplateCatalog.ProxyAnswers] = "管理者が、本人の代わりに設問の回答を更新したとき",
        [MailTemplateCatalog.DigestDaily] = "毎日、設定した送信時刻に、担当するイベントの演奏登録・解除の件数をまとめて（イベント管理者へ）",
        [MailTemplateCatalog.DigestDailyGlobal] = "毎日、設定した送信時刻に、すべてのイベントの演奏登録・解除の件数をまとめて（全体管理者へ）",
        [MailTemplateCatalog.EventOpening] = "イベントの開催が近づいたとき",
        [MailTemplateCatalog.EventPreparation] = "演奏する曲の準備の時間が近づいたとき",
        [MailTemplateCatalog.EventStart] = "通知を希望した曲・パートが始まったとき",
        [MailTemplateCatalog.UserNotice] = "日時・会場の変更、繰り上げ、公開・フェーズの変更、チェックインなど、受信箱に届く通知がメールでも届くとき",
        [MailTemplateCatalog.AdminNotice] = "承認の依頼など、管理者に確認を求める通知が発生したとき",
        [MailTemplateCatalog.JoinNotice] = "登録済みのメールアドレスで、新しい登録が試みられたとき",
        [MailTemplateCatalog.PasskeyAdded] = "アカウントにパスキーが追加されたとき",
        [MailTemplateCatalog.PasskeyDeleted] = "アカウントからパスキーが削除されたとき",
        [MailTemplateCatalog.EmailChangeUnavailable] = "変更先に指定されたメールアドレスへは変更できないとき",
        [MailTemplateCatalog.EmailChanged] = "メールアドレスの変更が完了したとき",
        [MailTemplateCatalog.RecoveryCompleted] = "パスキーの復旧が完了したとき",
        [MailTemplateCatalog.JoinCompleted] = "招待からのアカウントの登録が完了したとき",
        [MailTemplateCatalog.JoinVerify] = "招待リンクから登録を始め、メールアドレスの確認が必要なとき",
        [MailTemplateCatalog.PasskeyAddVerify] = "パスキーの追加で、メールアドレスの確認が必要なとき",
        [MailTemplateCatalog.EmailChangeVerify] = "メールアドレスの変更で、新しいアドレスの確認が必要なとき",
        [MailTemplateCatalog.RecoveryLink] = "パスキーの復旧が始まり、復旧用のリンクを送るとき",
        [MailTemplateCatalog.SpectatorConfirmed] = "観覧が確定したとき（まとめて送る場合を除く）",
        [MailTemplateCatalog.SpectatorWaiting] = "観覧のキャンセル待ちを受け付けたとき（まとめて送る場合を除く）",
        [MailTemplateCatalog.SpectatorReleased] = "観覧を取り消したとき（まとめて送る場合を除く）",
        [MailTemplateCatalog.ReleaseRequested] = "参加の取り消しを申請したとき（まとめて送る場合を除く）",
        [MailTemplateCatalog.RegistrationMixed] = "続けた申し込み・取り消しなど、種類が混ざる操作を1通にまとめて送るとき（件名と前後の文だけ編集できます）",
        [MailTemplateCatalog.PasskeyDeleteVerify] = "パスキーの削除で、メールアドレスの確認が必要なとき",
        [MailTemplateCatalog.AccountDeletionRequested] = "アカウントの削除を申請したとき（受付のお知らせ）",
        [MailTemplateCatalog.AccountDeletionApproved] = "アカウントの削除が承認されたとき（復旧キーつき）",
        [MailTemplateCatalog.AccountDeletionCompleted] = "アカウントの削除が完了したとき"
    };

    static readonly HashSet<string> AuthKinds = [MailTemplateCatalog.JoinVerify, MailTemplateCatalog.PasskeyAddVerify, MailTemplateCatalog.EmailChangeVerify, MailTemplateCatalog.RecoveryLink, MailTemplateCatalog.JoinNotice, MailTemplateCatalog.PasskeyAdded, MailTemplateCatalog.PasskeyDeleted, MailTemplateCatalog.EmailChangeUnavailable, MailTemplateCatalog.EmailChanged, MailTemplateCatalog.RecoveryCompleted, MailTemplateCatalog.JoinCompleted, MailTemplateCatalog.PasskeyDeleteVerify, MailTemplateCatalog.AccountDeletionRequested, MailTemplateCatalog.AccountDeletionApproved, MailTemplateCatalog.AccountDeletionCompleted];

    static readonly Dictionary<string, string> Kinds = new(StringComparer.Ordinal)
    {
        [MailTemplateCatalog.RegistrationAccepted] = "演奏登録の受付", [MailTemplateCatalog.RegistrationReleased] = "演奏登録の解除",
        [MailTemplateCatalog.ProxyRegister] = "代理による演奏登録", [MailTemplateCatalog.ProxyAnswers] = "代理による回答の更新",
        [MailTemplateCatalog.DigestDaily] = "日次ダイジェスト（イベント管理者向け）", [MailTemplateCatalog.DigestDailyGlobal] = "日次ダイジェスト（全体管理者向け）", [MailTemplateCatalog.EventOpening] = "開催通知",
        [MailTemplateCatalog.EventPreparation] = "準備通知", [MailTemplateCatalog.EventStart] = "開始通知", [MailTemplateCatalog.AdminNotice] = "管理者向け通知", [MailTemplateCatalog.UserNotice] = "お知らせメール（受信箱の通知）",
        [MailTemplateCatalog.JoinNotice] = "登録済みアドレスでの登録通知", [MailTemplateCatalog.PasskeyAdded] = "パスキー追加の通知", [MailTemplateCatalog.PasskeyDeleted] = "パスキー削除の通知",
        [MailTemplateCatalog.EmailChangeUnavailable] = "メール変更不可の通知", [MailTemplateCatalog.EmailChanged] = "メール変更完了の通知", [MailTemplateCatalog.RecoveryCompleted] = "パスキー復旧完了の通知", [MailTemplateCatalog.JoinCompleted] = "登録完了の通知",
        [MailTemplateCatalog.JoinVerify] = "登録のメール確認", [MailTemplateCatalog.PasskeyAddVerify] = "パスキー追加の確認", [MailTemplateCatalog.EmailChangeVerify] = "メール変更の確認", [MailTemplateCatalog.RecoveryLink] = "パスキー復旧の案内", [MailTemplateCatalog.PasskeyDeleteVerify] = "パスキー削除の確認",
        [MailTemplateCatalog.SpectatorConfirmed] = "観覧の確定", [MailTemplateCatalog.SpectatorWaiting] = "観覧のキャンセル待ちの受付", [MailTemplateCatalog.SpectatorReleased] = "観覧の取り消し", [MailTemplateCatalog.ReleaseRequested] = "参加の取り消し申請の受付", [MailTemplateCatalog.RegistrationMixed] = "申し込み内容の変更（まとめて1通）",
        [MailTemplateCatalog.AccountDeletionRequested] = "アカウント削除の受付", [MailTemplateCatalog.AccountDeletionApproved] = "アカウント削除の承認と復旧キー", [MailTemplateCatalog.AccountDeletionCompleted] = "アカウント削除の完了"
    };

    static readonly Dictionary<string, string> Items = new(StringComparer.Ordinal)
    {
        ["service_name"] = "サービス名", ["event_title"] = "イベント名", ["event_when_line"] = "開催日時の行", ["songs_block"] = "曲とパートの一覧",
        ["reason_block"] = "理由", ["actor_name"] = "操作した管理者の名前", ["kind_label"] = "操作の種類", ["done_line"] = "操作日時の行", ["part_title"] = "曲・パート名",
        ["at_label"] = "日時の見出し", ["at_when"] = "日時", ["digest_date"] = "対象日（年月日・曜日）", ["digest_day"] = "対象日（月日）", ["digest_lines"] = "イベントごとの件数",
        ["digest_total"] = "合計", ["notice_title"] = "通知の題名", ["notice_body"] = "通知の本文", ["site_url"] = "ログイン画面のアドレス", ["display_name"] = "宛名（表示名）", ["changes_block"] = "変更の内容の一覧", ["recovery_key"] = "復旧キー", ["link"] = "確認のリンク", ["valid_for"] = "リンクの有効期間"
    };

    public static string Kind(string id) => Kinds.GetValueOrDefault(id, "メール文面");
    public static string Item(string name) => Items.GetValueOrDefault(name, name);
}

/// <summary>保存時の試し展開・見本表示に使う合成の見本値（実在の利用者・イベントのデータは使わない）。</summary>
public static class MailTemplateSamples
{
    static readonly Dictionary<string, string> Values = new(StringComparer.Ordinal)
    {
        ["service_name"] = "SEM", ["event_title"] = "秋のセッション", ["event_when_line"] = "開催日時：2026年11月3日（火）19:00（日本時間）\n",
        ["songs_block"] = "\n登録した曲とパート：\n・見本の曲／ギター\n", ["reason_block"] = "\n解除の理由：\n見本の理由\n", ["actor_name"] = "見本の管理者",
        ["kind_label"] = "代理による演奏登録", ["done_line"] = "操作日時：2026年11月1日（日）12:00（日本時間）\n", ["part_title"] = "見本の曲", ["at_label"] = "開催日時：",
        ["at_when"] = "2026年11月3日（火）19:00（日本時間）", ["digest_date"] = "2026年11月1日（日）", ["digest_day"] = "11月1日",
        ["digest_lines"] = "■ 秋のセッション\n  登録 2件・解除 1件\n", ["digest_total"] = "登録 2件・解除 1件", ["notice_title"] = "招待リンクの依頼が届きました", ["notice_body"] = "招待リンクの依頼が届いています。招待管理画面で内容を確認し、許可または見送りを判断してください。", ["site_url"] = "https://sem.example.invalid/", ["link"] = "https://sem.example.invalid/#/example", ["valid_for"] = "15分"
    };

    public static Dictionary<string, string> For(string kindId)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (MailTemplateCatalog.Find(kindId) is { } def)
            foreach (var name in def.Items.Keys) result[name] = Values.GetValueOrDefault(name, "見本");
        return result;
    }
}

public sealed class MailTemplateInputException(string code) : Exception(code) { public string Code { get; } = code; }

public sealed record MailTemplateSaveInput(string OperationId, long ExpectedVersion, string Subject, string Body);
public sealed record MailTemplateResetInput(string OperationId, long ExpectedVersion);
public sealed record MailTemplateReauthInput(string OperationId, long ExpectedVersion, string ContentHash);
public sealed record MailTemplateCommonInput(string OperationId, long ExpectedVersion, string ServiceName, string Signature);

/// <summary>1種類の現在の文面（行なし・NULLは既定）。<c>Valid</c>＝保存済みの文面が今のカタログで検証を通るか。</summary>
public sealed record MailTemplateKindView(MailTemplateDefinition Definition, bool Customized, long Version, long? UpdatedAt, bool Valid, string Subject, string Body);
public sealed record MailTemplateCommonView(string ServiceName, string Signature, long Version, long? UpdatedAt);
public sealed record MailTemplateList(IReadOnlyList<MailTemplateKindView> Items, MailTemplateCommonView Common);
public sealed record MailTemplateResult<T>(EventAdminStatus Status, T? View = default, string? Code = null, long CurrentVersion = 0, bool Replayed = false);

/// <summary>
/// メール文面の保存API（T30 ③-3）の入力検査。余分・重複・欠落・型違いは固定語 <c>body</c>。入力値は応答・ログへ含めない。
/// テンプレートは <see cref="MailTemplateRenderer.Validate"/> と合成見本値での試し展開を通し、URL（Q38=A）は保存時に拒否する。
/// </summary>
public static class MailTemplateEditRules
{
    public const int ServiceNameMax = 30, SignatureMax = 200;
    public const string UrlError = "url-not-allowed";
    static readonly string[] SaveFields = ["operationId", "expectedVersion", "subject", "body"], ResetFields = ["operationId", "expectedVersion"],
        CommonFields = ["operationId", "expectedVersion", "serviceName", "signature"],
        SaveWithCredentialFields = ["operationId", "expectedVersion", "subject", "body", "credential"], ReauthFields = ["operationId", "expectedVersion", "contentHash"];

    // http(s)／ftp／file／javascript／vbscript／data／mailto／blob の「名前:」、"://" を含む形、"www."、パスつきのホスト名（example.com/…）。大文字小文字・全角・ゼロ幅文字・空白の挿入は正規化して見る。
    static readonly Regex Scheme = new(@"(?<![a-z0-9])(https?|ftps?|sftp|file|javascript|vbscript|data|mailto|blob)\s*:", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly Regex Www = new(@"(?<![a-z0-9])www\s*\.", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly Regex HostPath = new(@"(?<![a-z0-9@._-])[a-z0-9][a-z0-9-]*(\.[a-z0-9-]+)*\.[a-z]{2,}/", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>URL（リンクになり得る記述）を含むか。</summary>
    public static bool ContainsUrl(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormKC))
        {
            var category = char.GetUnicodeCategory(c);
            if (category is UnicodeCategory.Format or UnicodeCategory.Control && c is not ('\n' or '\r' or '\t')) continue; // ゼロ幅文字などの挿入で回避させない
            sb.Append(char.ToLowerInvariant(c));
        }
        var s = sb.ToString();
        return s.Contains("://", StringComparison.Ordinal) || Scheme.IsMatch(s) || Www.IsMatch(s) || HostPath.IsMatch(s);
    }

    /// <summary>テンプレートの検査（原因コードの配列。空＝保存できる）。<paramref name="body"/> は LF 正規化済みであること。</summary>
    public static IReadOnlyList<string> CheckTemplate(string kindId, string subject, string body)
    {
        var errors = MailTemplateRenderer.Validate(kindId, subject, body).ToList();
        if (ContainsUrl(subject) || ContainsUrl(body)) errors.Add(UrlError);
        if (errors.Count == 0)
        {
            var r = MailTemplateRenderer.Render(kindId, subject, body, MailTemplateSamples.For(kindId));
            if (!r.Ok) errors.AddRange(r.Errors);
        }
        return errors.Distinct(StringComparer.Ordinal).ToArray();
    }

    public static string NormalizeLf(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n');

    static JsonProperty[] Properties(JsonElement root, string[] fields)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new MailTemplateInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length || !fields.All(f => properties.Any(p => p.Name == f)))
            throw new MailTemplateInputException("body");
        return properties;
    }

    static (string Op, long Expected) Header(JsonProperty[] properties)
    {
        var op = properties.Single(p => p.Name == "operationId").Value;
        if (op.ValueKind != JsonValueKind.String || op.GetString() is not { Length: 36 } opText || !Guid.TryParseExact(opText, "D", out var guid) || guid == Guid.Empty) throw new MailTemplateInputException("operationId");
        var version = properties.Single(p => p.Name == "expectedVersion").Value;
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) throw new MailTemplateInputException("expectedVersion");
        return (guid.ToString("D"), expected);
    }

    static string Text(JsonProperty[] properties, string name, string code)
    {
        var value = properties.Single(p => p.Name == name).Value;
        if (value.ValueKind != JsonValueKind.String) throw new MailTemplateInputException(code);
        try { return value.GetString()!; }
        catch (InvalidOperationException) { throw new MailTemplateInputException("body"); } // 変換できない文字列（孤立サロゲート等）
    }

    /// <summary>形だけの検査（テンプレートの中身は <see cref="CheckTemplate"/>）。本文は LF に正規化する。</summary>
    public static MailTemplateSaveInput ParseSave(JsonElement root)
    {
        var p = Properties(root, SaveFields);
        var (op, expected) = Header(p);
        return new(op, expected, Text(p, "subject", "body"), NormalizeLf(Text(p, "body", "body")));
    }

    public const int CredentialMax = 20_000;

    /// <summary>再認証つき（リンクつき認証メール）の保存の形検査。本文は <c>{operationId, expectedVersion, subject, body, credential}</c> のちょうど5項目。</summary>
    public static (MailTemplateSaveInput Input, string Credential) ParseSaveWithCredential(JsonElement root)
    {
        var p = Properties(root, SaveWithCredentialFields);
        var (op, expected) = Header(p);
        var credential = Text(p, "credential", "credential");
        if (credential.Length is 0 or > CredentialMax) throw new MailTemplateInputException("credential");
        return (new(op, expected, Text(p, "subject", "body"), NormalizeLf(Text(p, "body", "body"))), credential);
    }

    /// <summary>再認証のoptions発行の形検査。本文は <c>{operationId, expectedVersion, contentHash}</c>（contentHash＝小文字16進64字）。</summary>
    public static MailTemplateReauthInput ParseReauth(JsonElement root)
    {
        var p = Properties(root, ReauthFields);
        var (op, expected) = Header(p);
        var hash = Text(p, "contentHash", "contentHash");
        if (hash.Length != 64 || !hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) throw new MailTemplateInputException("contentHash");
        return new(op, expected, hash);
    }

    /// <summary>
    /// 文面（件名・本文）の内容ハッシュ＝SHA-256(UTF-8(件名 + NUL + 本文（LF）))の小文字16進。再認証の束縛へ入れ、再認証のあとで文面をすり替えられないようにする。
    /// 件名・本文は制御文字（NUL含む）を検証で拒否するため区切りは曖昧にならない。ブラウザー側は同じ式で作る（JSON直列化の違いによる食い違いを避ける）。
    /// </summary>
    public static string ContentHash(string subject, string body) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(subject + "\0" + body)));

    /// <summary>再認証の束縛。サーバーは保存要求の本文から <paramref name="contentHash"/> を作り直す。</summary>
    public static string ReauthBinding(string kindId, long expectedVersion, string operationId, string contentHash)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new object[] { "mail-template/v1", kindId, expectedVersion, operationId, contentHash }))));

    public static MailTemplateResetInput ParseReset(JsonElement root)
    {
        var (op, expected) = Header(Properties(root, ResetFields));
        return new(op, expected);
    }

    public static MailTemplateCommonInput ParseCommon(JsonElement root)
    {
        var p = Properties(root, CommonFields);
        var (op, expected) = Header(p);
        var name = Text(p, "serviceName", "serviceName").Trim();
        var signature = NormalizeLf(Text(p, "signature", "signature"));
        // 送信側（MailTemplateCommon.From）の規則と同じ：外れた値は送信時に既定へ戻されるため、保存の時点で拒否する。
        if (name.Length is 0 or > ServiceNameMax || !SiteSettingsEditRules.Clean(name) || name.Contains("{{", StringComparison.Ordinal) || name.Contains("}}", StringComparison.Ordinal) || ContainsUrl(name)) throw new MailTemplateInputException("serviceName");
        if (signature.Length > SignatureMax || signature.Any(c => (char.IsControl(c) && c != '\n') || c is '\u2028' or '\u2029') || signature.Contains("{{", StringComparison.Ordinal) || signature.Contains("}}", StringComparison.Ordinal) || ContainsUrl(signature))
            throw new MailTemplateInputException("signature");
        return new(op, expected, name, signature);
    }
}

/// <summary>
/// 全体管理者によるメール文面（<c>MailTemplates</c>）と共通項目（<c>MailTemplateSettings</c>）の読取・保存・既定へ戻す（T30 ③-3。UIは未接続）。
/// この2表を書く経路はこのサービスだけ。権限は毎回DBで確認し、書込みは BEGIN IMMEDIATE の1トランザクション：操作者の再確認 → 冪等照合（<c>mtp:</c>）→ 版の照合 → 版つき条件付きUPDATE（行数確認）／INSERT → 監査 → コミット。
/// 「既定に戻す」は行を消さず件名・本文を NULL にして版を+1する（ABA対策）。変化が無いときは何も書かず監査もしない。
/// 監査は操作の事実と短い要約（種類・版・文字数・内容のSHA-256先頭12字）だけで、件名・本文・署名・サービス名の文字は書かない。
/// </summary>
public sealed class MailTemplateEditService(ApplicationDbContext db, TimeProvider clock)
{
    public const string UpdatedAction = "MailTemplateUpdated", ResetAction = "MailTemplateReset", CommonUpdatedAction = "MailTemplateSettingsUpdated", CommonResetAction = "MailTemplateSettingsReset",
        EntityPrefix = "mail-template:", CommonEntity = "mail-template:common";
    const string KeyPrefix = "mtp:";

    sealed class Abort(EventAdminStatus status, string? code = null, long currentVersion = 0) : Exception { public EventAdminStatus Status { get; } = status; public string? Code { get; } = code; public long CurrentVersion { get; } = currentVersion; }

    static string H(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
    static string Short(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..12];

    async Task<EventAdminStatus> AdminCoreAsync(AccountPasskeySession s, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == s.UserId && u.Enabled && u.EmailConfirmed && u.SecurityStamp == s.Stamp)
            .Select(u => new { u.IsAdmin }).SingleOrDefaultAsync(ct);
        if (user is null || await db.RevokedAuthSessions.AsNoTracking().AnyAsync(r => r.TokenHash == s.SessionHash, ct)) return EventAdminStatus.Unauthorized;
        return user.IsAdmin ? EventAdminStatus.Ok : EventAdminStatus.Forbidden;
    }

    static MailTemplateKindView KindView(MailTemplateDefinition def, string? subject, string? body, long? version, long? updatedAt)
    {
        var customized = subject is not null && body is not null;
        if (customized) { subject = MailTemplateRenderer.StripSignature(subject!); body = MailTemplateRenderer.StripSignature(body!); } // 以前の {{signature}} は、署名が全メール末尾へ必ず付くようになったため表示しない（二重にしない）
        var valid = !customized || MailTemplateRenderer.Validate(def.Id, subject!, body!).Count == 0;
        return new(def, customized, version ?? 0, updatedAt, valid, customized ? subject! : def.DefaultSubject, customized ? body! : def.DefaultBody);
    }

    async Task<MailTemplateKindView> KindAsync(MailTemplateDefinition def, CancellationToken ct)
    {
        var row = await db.MailTemplates.AsNoTracking().Where(x => x.KindId == def.Id).Select(x => new { x.SubjectTemplate, x.BodyTemplate, x.Version, x.UpdatedAt }).SingleOrDefaultAsync(ct);
        return row is null ? KindView(def, null, null, null, null) : KindView(def, row.SubjectTemplate, row.BodyTemplate, row.Version, row.UpdatedAt);
    }

    async Task<MailTemplateCommonView> CommonViewAsync(CancellationToken ct)
    {
        var row = await db.MailTemplateSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => new { x.ServiceName, x.Signature, x.Version, x.UpdatedAt }).SingleOrDefaultAsync(ct);
        return row is null ? new("SEM", "", 0, null) : new(row.ServiceName, row.Signature, row.Version, row.UpdatedAt);
    }

    async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> body, T failed, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await using var scope = await db.Database.UseTransactionAsync(snapshot, ct);
            var result = await body(ct);
            await snapshot.CommitAsync(ct);
            return result;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return failed; }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>入力検査の前に呼ぶ権限確認（401／403の優先のため）。</summary>
    public Task<EventAdminStatus> AuthorizeAsync(AccountPasskeySession s, CancellationToken ct) => ReadAsync(c => AdminCoreAsync(s, c), EventAdminStatus.Failed, ct);

    public Task<MailTemplateResult<MailTemplateList>> ListAsync(AccountPasskeySession s, CancellationToken ct) => ReadAsync(async c =>
    {
        var auth = await AdminCoreAsync(s, c);
        if (auth != EventAdminStatus.Ok) return new MailTemplateResult<MailTemplateList>(auth);
        var rows = (await db.MailTemplates.AsNoTracking().Select(x => new { x.KindId, x.SubjectTemplate, x.BodyTemplate, x.Version, x.UpdatedAt }).ToListAsync(c)).ToDictionary(x => x.KindId, StringComparer.Ordinal);
        var items = MailTemplateCatalog.Editable.Select(d => rows.TryGetValue(d.Id, out var r) ? KindView(d, r.SubjectTemplate, r.BodyTemplate, r.Version, r.UpdatedAt) : KindView(d, null, null, null, null)).ToArray();
        return new(EventAdminStatus.Ok, new MailTemplateList(items, await CommonViewAsync(c)));
    }, new MailTemplateResult<MailTemplateList>(EventAdminStatus.Failed), ct);

    public Task<MailTemplateResult<MailTemplateKindView>> GetAsync(AccountPasskeySession s, MailTemplateDefinition def, CancellationToken ct) => ReadAsync(async c =>
    {
        var auth = await AdminCoreAsync(s, c);
        return auth != EventAdminStatus.Ok ? new MailTemplateResult<MailTemplateKindView>(auth) : new(EventAdminStatus.Ok, await KindAsync(def, c));
    }, new MailTemplateResult<MailTemplateKindView>(EventAdminStatus.Failed), ct);

    public Task<MailTemplateResult<MailTemplateKindView>> SaveAsync(AccountPasskeySession s, MailTemplateDefinition def, MailTemplateSaveInput input, CancellationToken ct)
        => TxAsync(s, input.OperationId, JsonSerializer.Serialize(new object[] { "save", def.Id, input.ExpectedVersion, input.Subject, input.Body }), () => KindAsync(def, ct),
            async key =>
            {
                var curRow = await db.MailTemplates.AsNoTracking().Where(x => x.KindId == def.Id).Select(x => new { x.Version, x.SubjectTemplate, x.BodyTemplate }).SingleOrDefaultAsync(ct);
                var cur = curRow is null ? (long?)null : curRow.Version;
                if ((cur ?? 0) != input.ExpectedVersion) throw new Abort(EventAdminStatus.Conflict, "version", cur ?? 0);
                var now = clock.GetUtcNow().ToUnixTimeSeconds();
                var writes = 1;
                if (cur is null)
                {
                    db.MailTemplates.Add(new MailTemplate { KindId = def.Id, SubjectTemplate = MailTemplateRenderer.StripSignature(input.Subject), BodyTemplate = MailTemplateRenderer.StripSignature(input.Body), Version = 1, UpdatedAt = now, UpdatedBy = s.UserId });
                    writes++;
                }
                else
                {
                    var expected = input.ExpectedVersion; var next = expected + 1; var subject = MailTemplateRenderer.StripSignature(input.Subject); var body = MailTemplateRenderer.StripSignature(input.Body); var user = s.UserId;
                    var changed = await db.MailTemplates.Where(x => x.KindId == def.Id && x.Version == expected)
                        .ExecuteUpdateAsync(u => u.SetProperty(x => x.SubjectTemplate, subject).SetProperty(x => x.BodyTemplate, body).SetProperty(x => x.Version, next).SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.UpdatedBy, user), ct);
                    if (changed != 1) throw new Abort(EventAdminStatus.Conflict, "version", await db.MailTemplates.AsNoTracking().Where(x => x.KindId == def.Id).Select(x => x.Version).SingleOrDefaultAsync(ct));
                }
                var detail = "種類：" + MailTemplateLabels.Kind(def.Id) + "／版 " + (cur ?? 0) + "→" + (input.ExpectedVersion + 1) + "／件名 " + input.Subject.Length + "字・本文 " + input.Body.Length + "字／内容 " + Short(JsonSerializer.Serialize(new[] { input.Subject, input.Body }));
                // 操作前後の状態データ（操作履歴の詳細用）。文面は Detail へは入れず、この2つの変数だけが保存する。
                var beforeState = AuditState.Build(("件名", curRow?.SubjectTemplate ?? DefaultText), ("本文", curRow?.BodyTemplate ?? DefaultText));
                var afterState = AuditState.Build(("件名", MailTemplateRenderer.StripSignature(input.Subject)), ("本文", MailTemplateRenderer.StripSignature(input.Body)));
                db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = UpdatedAction, EntityId = EntityPrefix + def.Id, Detail = detail, At = now, BeforeState = beforeState, AfterState = afterState });
                if (await db.SaveChangesAsync(ct) != writes) throw new Abort(EventAdminStatus.Failed);
            }, ct);

    const string DefaultText = "（既定の文面）";

    public const string ReauthFailedCode = "reauthentication", ReauthLockedCode = "reauth-locked";

    /// <summary>
    /// 再認証つきの保存（リンクつき認証メール。Q33=A）。順序は「冪等照合（同じ操作番号の記録があれば再認証を消費せず、保存済みの結果／操作番号の衝突を返す）→ 失敗ロック → 再認証の消費
    /// （束縛は種類・版・操作番号・文面のハッシュから作り直す）→ 通常の保存（BEGIN IMMEDIATE）」。消費は署名カウンターをDBへ書くため、書込みトランザクションを開く前に行う。
    /// 失敗は理由を区別せず <see cref="ReauthFailedCode"/>（失敗を数え、上限でロック）。
    /// </summary>
    public async Task<MailTemplateResult<MailTemplateKindView>> SaveWithReauthAsync(AccountPasskeySession s, MailTemplateDefinition def, MailTemplateSaveInput input, string credential,
        BoundActionReauthentication reauthentication, MailTemplateReauthLock gate, CancellationToken ct)
    {
        if (await HasOperationAsync(s, input.OperationId, ct)) return await SaveAsync(s, def, input, ct);
        var now = clock.GetUtcNow();
        if (gate.IsLocked(s.UserId, now)) return new(EventAdminStatus.Failed, Code: ReauthLockedCode);
        var binding = MailTemplateEditRules.ReauthBinding(def.Id, input.ExpectedVersion, input.OperationId, MailTemplateEditRules.ContentHash(input.Subject, input.Body));
        bool ok;
        try { ok = await reauthentication.ConsumeAsync(s, BoundActionReauthentication.MailTemplatePurpose, binding, credential, ct); }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { return new(EventAdminStatus.Failed); }
        if (!ok) { gate.RecordFailure(s.UserId, clock.GetUtcNow()); return new(EventAdminStatus.Failed, Code: ReauthFailedCode); }
        return await SaveAsync(s, def, input, ct);
    }

    /// <summary>再認証のoptions発行。権限は書込みトランザクション内でも再確認する。</summary>
    public async Task<(EventAdminStatus Status, string? Code, string? OptionsJson, DateTimeOffset ExpiresAt)> ReauthOptionsAsync(AccountPasskeySession s, MailTemplateDefinition def, MailTemplateReauthInput input,
        BoundActionReauthentication reauthentication, MailTemplateReauthLock gate, CancellationToken ct)
    {
        var auth = await AuthorizeAsync(s, ct);
        if (auth != EventAdminStatus.Ok) return (auth, null, null, default);
        if (gate.IsLocked(s.UserId, clock.GetUtcNow())) return (EventAdminStatus.Failed, ReauthLockedCode, null, default);
        try
        {
            var issued = await reauthentication.IssueAsync(s, BoundActionReauthentication.MailTemplatePurpose, MailTemplateEditRules.ReauthBinding(def.Id, input.ExpectedVersion, input.OperationId, input.ContentHash), ct,
                async c => await AdminCoreAsync(s, c) == EventAdminStatus.Ok);
            return issued.Status switch
            {
                BoundReauthStatus.Ok => (EventAdminStatus.Ok, null, issued.OptionsJson, issued.ExpiresAt),
                BoundReauthStatus.Throttled => (EventAdminStatus.Failed, "throttled", null, default),
                _ => (EventAdminStatus.Unauthorized, null, null, default)
            };
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException or JsonException) { return (EventAdminStatus.Failed, null, null, default); }
    }

    // 同じ（操作者, 操作番号）の保存記録（監査 mtp:）があるか。あれば再認証を消費しない（再送・操作番号の衝突は通常の保存が判定する）。
    async Task<bool> HasOperationAsync(AccountPasskeySession s, string operationId, CancellationToken ct) => await ReadAsync(async c =>
    {
        var prefix = KeyPrefix + H(s.UserId + "|" + operationId) + ":";
        var upper = prefix[..^1] + ";";
        var ids = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).ToListAsync(c);
        return ids.Any(a => a.StartsWith(prefix, StringComparison.Ordinal));
    }, false, ct);

    public Task<MailTemplateResult<MailTemplateKindView>> ResetAsync(AccountPasskeySession s, MailTemplateDefinition def, MailTemplateResetInput input, CancellationToken ct)
        => TxAsync(s, input.OperationId, JsonSerializer.Serialize(new object[] { "reset", def.Id, input.ExpectedVersion }), () => KindAsync(def, ct),
            async key =>
            {
                var row = await db.MailTemplates.AsNoTracking().Where(x => x.KindId == def.Id).Select(x => new { x.Version, Custom = x.SubjectTemplate != null && x.BodyTemplate != null, x.SubjectTemplate, x.BodyTemplate }).SingleOrDefaultAsync(ct);
                if ((row?.Version ?? 0) != input.ExpectedVersion) throw new Abort(EventAdminStatus.Conflict, "version", row?.Version ?? 0);
                if (row is not { Custom: true }) return; // 変化が無い：何も書かず監査もしない
                var now = clock.GetUtcNow().ToUnixTimeSeconds();
                var expected = input.ExpectedVersion; var next = expected + 1; var user = s.UserId;
                var changed = await db.MailTemplates.Where(x => x.KindId == def.Id && x.Version == expected)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.SubjectTemplate, (string?)null).SetProperty(x => x.BodyTemplate, (string?)null).SetProperty(x => x.Version, next).SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.UpdatedBy, user), ct);
                if (changed != 1) throw new Abort(EventAdminStatus.Conflict, "version", await db.MailTemplates.AsNoTracking().Where(x => x.KindId == def.Id).Select(x => x.Version).SingleOrDefaultAsync(ct));
                var beforeState = AuditState.Build(("件名", row.SubjectTemplate ?? DefaultText), ("本文", row.BodyTemplate ?? DefaultText));
                var afterState = AuditState.Build(("件名", DefaultText), ("本文", DefaultText));
                db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = ResetAction, EntityId = EntityPrefix + def.Id, Detail = "種類：" + MailTemplateLabels.Kind(def.Id) + "／版 " + expected + "→" + next + "／既定に戻した", At = now, BeforeState = beforeState, AfterState = afterState });
                if (await db.SaveChangesAsync(ct) != 1) throw new Abort(EventAdminStatus.Failed);
            }, ct);

    public Task<MailTemplateResult<MailTemplateCommonView>> SaveCommonAsync(AccountPasskeySession s, MailTemplateCommonInput input, CancellationToken ct)
        => TxAsync(s, input.OperationId, JsonSerializer.Serialize(new object[] { "common", input.ExpectedVersion, input.ServiceName, input.Signature }), () => CommonViewAsync(ct),
            async key =>
            {
                var curRow = await db.MailTemplateSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => new { x.Version, x.ServiceName, x.Signature }).SingleOrDefaultAsync(ct);
                var cur = curRow is null ? (long?)null : curRow.Version;
                if ((cur ?? 0) != input.ExpectedVersion) throw new Abort(EventAdminStatus.Conflict, "version", cur ?? 0);
                var now = clock.GetUtcNow().ToUnixTimeSeconds();
                var writes = 1;
                if (cur is null)
                {
                    db.MailTemplateSettings.Add(new MailTemplateSettings { Id = 1, ServiceName = input.ServiceName, Signature = input.Signature, Version = 1, UpdatedAt = now, UpdatedBy = s.UserId });
                    writes++;
                }
                else
                {
                    var expected = input.ExpectedVersion; var next = expected + 1; var name = input.ServiceName; var signature = input.Signature; var user = s.UserId;
                    var changed = await db.MailTemplateSettings.Where(x => x.Id == 1 && x.Version == expected)
                        .ExecuteUpdateAsync(u => u.SetProperty(x => x.ServiceName, name).SetProperty(x => x.Signature, signature).SetProperty(x => x.Version, next).SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.UpdatedBy, user), ct);
                    if (changed != 1) throw new Abort(EventAdminStatus.Conflict, "version", await db.MailTemplateSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => x.Version).SingleOrDefaultAsync(ct));
                }
                var detail = "共通項目／版 " + (cur ?? 0) + "→" + (input.ExpectedVersion + 1) + "／サービス名 " + input.ServiceName.Length + "字・署名 " + input.Signature.Length + "字／内容 " + Short(JsonSerializer.Serialize(new[] { input.ServiceName, input.Signature }));
                var beforeState = curRow is null ? null : AuditState.Build(("サービス名", curRow.ServiceName), ("署名", curRow.Signature));
                var afterState = AuditState.Build(("サービス名", input.ServiceName), ("署名", input.Signature));
                db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = CommonUpdatedAction, EntityId = CommonEntity, Detail = detail, At = now, BeforeState = beforeState, AfterState = afterState });
                if (await db.SaveChangesAsync(ct) != writes) throw new Abort(EventAdminStatus.Failed);
            }, ct);

    public Task<MailTemplateResult<MailTemplateCommonView>> ResetCommonAsync(AccountPasskeySession s, MailTemplateResetInput input, CancellationToken ct)
        => TxAsync(s, input.OperationId, JsonSerializer.Serialize(new object[] { "common-reset", input.ExpectedVersion }), () => CommonViewAsync(ct),
            async key =>
            {
                var row = await db.MailTemplateSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => new { x.Version, x.ServiceName, x.Signature }).SingleOrDefaultAsync(ct);
                if ((row?.Version ?? 0) != input.ExpectedVersion) throw new Abort(EventAdminStatus.Conflict, "version", row?.Version ?? 0);
                if (row is null || row.ServiceName == "SEM" && row.Signature.Length == 0) return; // 変化が無い：何も書かず監査もしない
                var now = clock.GetUtcNow().ToUnixTimeSeconds();
                var expected = input.ExpectedVersion; var next = expected + 1; var user = s.UserId;
                var changed = await db.MailTemplateSettings.Where(x => x.Id == 1 && x.Version == expected)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.ServiceName, "SEM").SetProperty(x => x.Signature, "").SetProperty(x => x.Version, next).SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.UpdatedBy, user), ct);
                if (changed != 1) throw new Abort(EventAdminStatus.Conflict, "version", await db.MailTemplateSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => x.Version).SingleOrDefaultAsync(ct));
                var beforeState = AuditState.Build(("サービス名", row.ServiceName), ("署名", row.Signature));
                var afterState = AuditState.Build(("サービス名", "SEM"), ("署名", ""));
                db.Audits.Add(new Audit { Id = key, ActorId = s.UserId, Action = CommonResetAction, EntityId = CommonEntity, Detail = "共通項目／版 " + expected + "→" + next + "／既定に戻した", At = now, BeforeState = beforeState, AfterState = afterState });
                if (await db.SaveChangesAsync(ct) != 1) throw new Abort(EventAdminStatus.Failed);
            }, ct);

    async Task<MailTemplateResult<T>> TxAsync<T>(AccountPasskeySession s, string operationId, string canonical, Func<Task<T>> view, Func<string, Task> write, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // deferred:false = BEGIN IMMEDIATE。書込み側を直列化し、版の照合と更新の間に他の保存が割り込まない。
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            await using var scope = await db.Database.UseTransactionAsync(transaction, ct);
            try
            {
                var auth = await AdminCoreAsync(s, ct);
                if (auth != EventAdminStatus.Ok) throw new Abort(auth);
                // 冪等再送：同じ（操作者, operationId）の記録があれば、要求の正規形が一致するときだけ現在の状態を返す。
                var prefix = KeyPrefix + H(s.UserId + "|" + operationId) + ":";
                var key = prefix + H(canonical);
                var upper = prefix[..^1] + ";"; // ':'の次の文字。BINARY照合の範囲検索で主キー索引を使う。
                var previous = await db.Audits.AsNoTracking().Where(a => a.Id.CompareTo(prefix) >= 0 && a.Id.CompareTo(upper) < 0).Select(a => a.Id).ToListAsync(ct);
                previous = previous.Where(a => a.StartsWith(prefix, StringComparison.Ordinal)).ToList();
                bool replayed = false;
                if (previous.Count > 0)
                {
                    if (!previous.Contains(key)) throw new Abort(EventAdminStatus.Conflict, "operationId");
                    replayed = true;
                }
                else
                {
                    await write(key);
                    db.ChangeTracker.Clear();
                }
                var result = new MailTemplateResult<T>(EventAdminStatus.Ok, await view(), Replayed: replayed);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Abort abort) { await transaction.RollbackAsync(ct); return new(abort.Status, Code: abort.Code, CurrentVersion: abort.CurrentVersion); }
            catch (Exception e) when (e is DbUpdateException or SqliteException or InvalidOperationException)
            {
                // 失敗の詳細（SQL・値）は返さず記録もしない。全体を巻き戻す。
                await transaction.RollbackAsync(ct);
                return new(EventAdminStatus.Failed);
            }
        }
        finally { db.ChangeTracker.Clear(); await db.Database.CloseConnectionAsync(); }
    }
}
