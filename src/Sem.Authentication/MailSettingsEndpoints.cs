using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sem.Authentication.Mail;
namespace Sem.Authentication;

/// <summary>項目別の固定コードだけを持つ入力検査の失敗（入力値は含めない）。</summary>
public sealed class MailSettingsInputException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>
/// 入力検査（MAIL-SETTINGS-WEB-DESIGN 3.1）。各操作の項目はちょうどその組だけ（余分・重複・欠落・型違いは拒否）。値は応答・例外へ入れない。
/// ホストは253字以下・ASCIIのDNS名（<c>Uri.CheckHostName</c> がDns）でIPリテラルを拒否、ポートは 587／465／2525、接続方式は starttls／ssl（平文は選べない）、
/// ユーザー名は空＝認証なし・256字以下・制御文字／行区切りなし、パスワードは書込み専用で空＝引き継ぐ・1〜1024字・制御文字なし（前後の空白も値として保つ）、
/// 差出人アドレスは表示名なしのアドレス、差出人名は1〜64字・改行／制御文字なし（ヘッダー注入の拒否。送信器と同じ規則）。Reply-To は持たない（QMAIL7）。
/// </summary>
public static class MailSettingsRules
{
    public const int MaxCredentialLength = 50_000;
    static readonly int[] Ports = [587, 465, 2525];

    static JsonProperty[] Exactly(JsonElement root, params string[] fields)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new MailSettingsInputException("body");
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length ||
            !fields.All(f => properties.Any(p => p.Name == f))) throw new MailSettingsInputException("body");
        return properties;
    }

    static JsonElement P(JsonProperty[] properties, string name) => properties.Single(p => p.Name == name).Value;

    static string Text(JsonProperty[] properties, string name, int max, bool allowEmpty = false, bool trim = true)
    {
        var e = P(properties, name);
        if (e.ValueKind != JsonValueKind.String || e.GetString() is not { } raw) throw new MailSettingsInputException(name);
        var value = trim ? raw.Trim() : raw;
        if (!allowEmpty && value.Length == 0 || value.Length > max || value.Any(Unsafe)) throw new MailSettingsInputException(name);
        return value;
    }

    static bool Unsafe(char c) => char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    static string Guid36(JsonProperty[] properties, string name)
    {
        var e = P(properties, name);
        if (e.ValueKind != JsonValueKind.String || e.GetString() is not { Length: 36 } text || !Guid.TryParseExact(text, "D", out var guid) || guid == Guid.Empty)
            throw new MailSettingsInputException(name);
        return guid.ToString("D");
    }

    static long Epoch(JsonProperty[] properties)
    {
        var e = P(properties, "expectedEpoch");
        if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt64(out var v) || v is < 0 or > (1L << 53)) throw new MailSettingsInputException("expectedEpoch");
        return v;
    }

    public static MailSettingsPurpose ParsePurpose(JsonElement root)
    {
        var p = Exactly(root, "purpose");
        return Text(p, "purpose", 16) switch
        {
            "draft" => MailSettingsPurpose.Draft,
            "activate" => MailSettingsPurpose.Activate,
            "rollback" => MailSettingsPurpose.Rollback,
            _ => throw new MailSettingsInputException("purpose")
        };
    }

    /// <param name="setup">初期設定の限定セッション（再認証なし）。<c>credential</c> の項目を持たない組だけを受ける（あれば <c>body</c>）。</param>
    public static MailSettingsDraftInput ParseDraft(JsonElement root, bool setup = false)
    {
        var p = setup ? Exactly(root, "operationId", "host", "port", "security", "username", "password", "fromAddress", "fromDisplayName")
            : Exactly(root, "operationId", "credential", "host", "port", "security", "username", "password", "fromAddress", "fromDisplayName");
        var operationId = Guid36(p, "operationId");
        var credential = setup ? "" : Text(p, "credential", MaxCredentialLength);
        var x = Server(p);
        return new(operationId, credential, x.Host, x.Port, x.Security, x.Username, x.Password, x.FromAddress, x.FromDisplayName);
    }

    /// <summary>
    /// 初回設定（初期化待ちホスト）の③の入力（FIRST-SETUP-MAIL-FIRST-DESIGN 4.2）。規則は <see cref="ParseDraft"/> と同じで、違いは
    /// <c>operationId</c> が32桁の16進、宛先 <c>recipient</c> を持つこと、引き継ぐ有効設定が無いのでユーザー名ありのパスワード空欄は拒否すること。
    /// </summary>
    public static (string OperationId, SetupMailInput Input) ParseFirstSetup(JsonElement root)
    {
        var p = Exactly(root, "operationId", "host", "port", "security", "username", "password", "fromAddress", "fromDisplayName", "recipient");
        var id = P(p, "operationId");
        if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: 32 } operationId || !operationId.All(char.IsAsciiHexDigitLower))
            throw new MailSettingsInputException("operationId");
        var x = Server(p);
        if (x.Username is not null && x.Password is null) throw new MailSettingsInputException("password");
        var recipient = Text(p, "recipient", 254);
        if (!ConfiguredEmailSender.ValidAddress(recipient)) throw new MailSettingsInputException("recipient");
        return (operationId, new(x.Host, x.Port, x.Security, x.Username, x.Password, x.FromAddress, x.FromDisplayName, recipient));
    }

    // 接続と差出人の項目（管理画面の候補と初回設定で同じ規則）。
    static (string Host, int Port, MailSecurity Security, string? Username, string? Password, string FromAddress, string FromDisplayName) Server(JsonProperty[] p)
    {
        var host = Text(p, "host", 253).ToLowerInvariant();
        if (!ValidHost(host)) throw new MailSettingsInputException("host");
        var portElement = P(p, "port");
        if (portElement.ValueKind != JsonValueKind.Number || !portElement.TryGetInt32(out var port) || !Ports.Contains(port)) throw new MailSettingsInputException("port");
        var security = Text(p, "security", 16) switch
        {
            "starttls" => MailSecurity.StartTls,
            "ssl" => MailSecurity.SslOnConnect,
            _ => throw new MailSettingsInputException("security")
        };
        var username = Text(p, "username", 256, allowEmpty: true);
        var password = Text(p, "password", 1024, allowEmpty: true, trim: false);
        if (username.Length == 0 && password.Length > 0) throw new MailSettingsInputException("password"); // 認証なしでパスワードだけは受けない
        var from = Text(p, "fromAddress", 254);
        if (!ConfiguredEmailSender.ValidAddress(from)) throw new MailSettingsInputException("fromAddress");
        var name = Text(p, "fromDisplayName", 64);
        if (!ConfiguredEmailSender.ValidDisplayName(name)) throw new MailSettingsInputException("fromDisplayName");
        return (host, port, security, username.Length == 0 ? null : username, password.Length == 0 ? null : password, from, name);
    }

    /// <summary>ASCIIのDNS名だけ（IDNは punycode で入力する）。IPリテラル（IPv4・IPv6・数値だけのラベル列）は拒否する（設計 3.1・7.1）。</summary>
    public static bool ValidHost(string host)
    {
        if (host.Length is 0 or > 253 || host.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))) return false;
        if (Uri.CheckHostName(host) != UriHostNameType.Dns || System.Net.IPAddress.TryParse(host, out _)) return false;
        var labels = host.Split('.');
        if (labels.Any(l => l.Length is 0 or > 63 || l.StartsWith('-') || l.EndsWith('-'))) return false;
        return !labels[^1].All(char.IsAsciiDigit); // 最上位ラベルが数字だけ＝IPv4の省略形などは拒否
    }

    public static MailSettingsTestInput ParseTest(JsonElement root)
    {
        var p = Exactly(root, "operationId", "revisionId");
        return new(Guid36(p, "operationId"), Guid36(p, "revisionId"));
    }

    public static MailSettingsVerifyInput ParseVerify(JsonElement root)
    {
        var p = Exactly(root, "revisionId", "token");
        var token = Text(p, "token", 128);
        if (token.Length != 43 || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) throw new MailSettingsInputException("token");
        return new(Guid36(p, "revisionId"), token);
    }

    public static MailSettingsSwitchInput ParseActivate(JsonElement root, bool setup = false)
    {
        if (setup)
        {
            var q = Exactly(root, "operationId", "revisionId", "expectedEpoch");
            return new(Guid36(q, "operationId"), "", Guid36(q, "revisionId"), Epoch(q));
        }
        var p = Exactly(root, "operationId", "credential", "revisionId", "expectedEpoch");
        return new(Guid36(p, "operationId"), Text(p, "credential", MaxCredentialLength), Guid36(p, "revisionId"), Epoch(p));
    }

    public static MailSettingsSwitchInput ParseRollback(JsonElement root)
    {
        var p = Exactly(root, "operationId", "credential", "expectedEpoch");
        return new(Guid36(p, "operationId"), Text(p, "credential", MaxCredentialLength), null, Epoch(p));
    }
}

/// <summary>
/// メール送信設定のHTTP境界（<c>/api/admin/mail-settings/{action}</c>。MAIL-SETTINGS-WEB-DESIGN 10章③。画面は④）。実認証モード（<c>MapSemNativeAuthentication</c>）だけに登録され、demoには存在しない。
/// <c>state</c>（GET）・<c>reauth-options</c>・<c>draft</c>・<c>test-send</c>・<c>verify</c>・<c>activate</c>・<c>rollback</c>（POST）。
/// 状態を変える要求は <see cref="JsonPostBoundary"/>（POST限定・本文上限・Content-Type・Origin完全一致・X-CSRF-TOKEN＋Antiforgery・厳格JSON）を通す。
/// 未認証は401、限定セッション（登録用・復旧用・初期設定用Cookie）は403、全体管理者以外は404（非公開方針。権限は入力検査より先に確認）。
/// <b>例外（10章⑤・QMAIL1 案A・設計4.2）</b>：運用者の端末へ表示したリンクから始めた初期設定用の限定セッションは、メール送信設定が無い（環境変数も DB の有効設定も無い）間だけ、
/// 初回設定の <c>state</c>・<c>draft</c>・<c>test-send</c>・<c>verify</c>・<c>activate</c> を使える（再認証なし＝本文に <c>credential</c> を持たない）。<c>reauth-options</c>・<c>rollback</c>、
/// メールで届いたリンクの限定セッション、登録用・復旧用Cookie、設定済みの配置では従来どおり403。
/// 応答は no-store。パスワードは返さず（有無だけ）、エラーは固定文と項目別の固定コードだけ。診断ログは段階・理由の固定語だけ。
/// </summary>
public static class MailSettingsEndpoints
{
    public const string Route = "/api/admin/mail-settings/{action}";
    public const int SmallBodyLimit = 1024, LargeBodyLimit = 64 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string LimitedForbidden = "この操作は通常のログインで行ってください。";
    const string NotFound = "見つかりません。";
    const string Throttled = "時間をおいてお試しください。";
    const string Rejected = "操作を完了できませんでした。最初からやり直してください。";
    const string VersionConflict = "設定は他の操作で更新されています。開き直して最新の状態を確認してください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。開き直して最新の状態を確認してください。";
    const string StateConflict = "この候補は切り替えできる状態ではありません。テスト送信と確認をやり直してください。";

    static readonly string[] Actions = ["state", "reauth-options", "draft", "test-send", "verify", "activate", "rollback"];
    /// <summary>初期設定（端末表示）の限定セッションに許す操作。巻き戻し・再認証の発行は含めない。</summary>
    static readonly string[] SetupActions = ["state", "draft", "test-send", "verify", "activate"];
    const string SetupItem = "sem.mail-settings.setup";
    static bool InSetup(HttpContext c) => c.Items.ContainsKey(SetupItem);

    public static async Task Handle(HttpContext context, AuthenticationSettings settings, IAntiforgery antiforgery)
    {
        var action = context.Request.RouteValues["action"]?.ToString();
        context.Response.Headers.CacheControl = "no-store";
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Sem.MailSettingsBoundary");
        var diagnosticId = Guid.NewGuid().ToString("N");
        context.Response.Headers["X-SEM-MailSettings-Diagnostic"] = diagnosticId;
        // ホスト・ユーザー名・パスワード・アドレス・トークン・credential・例外本文を記録しない。
        void Diagnose(string stage, string reason) =>
            logger.LogInformation(new EventId(4330, "MailSettingsBoundary"),
                "SEM_MAIL_SETTINGS_BOUNDARY action={Action} stage={Stage} reason={Reason} diagnostic={DiagnosticId}", action, stage, reason, diagnosticId);

        if (action is null || !Actions.Contains(action)) { await JsonPostBoundary.WriteError(context, StatusCodes.Status404NotFound, "操作が見つかりません。"); return; }
        if (context.Request.QueryString.HasValue) { await JsonPostBoundary.WriteError(context, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        var service = context.RequestServices.GetRequiredService<MailSettingsService>();
        var ct = context.RequestAborted;
        if (action == "state")
        {
            if (!HttpMethods.IsGet(context.Request.Method))
            {
                context.Response.Headers.Allow = "GET";
                await JsonPostBoundary.WriteError(context, StatusCodes.Status405MethodNotAllowed, "この操作ではGETを使用してください。");
                return;
            }
            if (context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
            {
                await JsonPostBoundary.WriteError(context, StatusCodes.Status400BadRequest, "本文は使用できません。");
                return;
            }
            var s0 = await SessionAsync(context, Diagnose, service);
            if (s0 is null) return;
            await context.Response.WriteAsJsonAsync(StateBody(await service.ReadAsync(s0, ct)), ct);
            return;
        }

        var bodyLimit = action is "draft" or "activate" or "rollback" ? LargeBodyLimit : SmallBodyLimit;
        using var document = await JsonPostBoundary.ReadAsync(context, settings, antiforgery, bodyLimit, Diagnose);
        if (document is null) return;
        var session = await SessionAsync(context, Diagnose, service);
        if (session is null) return;
        var root = document.RootElement;
        try
        {
            switch (action)
            {
                case "reauth-options":
                {
                    var r = await service.ReauthOptionsAsync(session, MailSettingsRules.ParsePurpose(root), ct);
                    if (!await Fail(context, r.Status, r.Code, Diagnose)) return;
                    await context.Response.WriteAsJsonAsync(new { options = ParseOptions(r.Value.Options), expiresAt = r.Value.ExpiresAt }, ct);
                    break;
                }
                case "draft":
                {
                    var r = await service.SaveDraftAsync(session, MailSettingsRules.ParseDraft(root, InSetup(context)), ct);
                    if (!await Fail(context, r.Status, r.Code, Diagnose)) return;
                    await context.Response.WriteAsJsonAsync(new { candidate = RevisionBody(r.Value!) }, ct);
                    break;
                }
                case "test-send":
                {
                    var input = MailSettingsRules.ParseTest(root);
                    if (!SendAllowed(context, session)) { Diagnose("rejected", "send-throttled"); await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }
                    var r = await service.TestSendAsync(session, input, ct);
                    if (!await Fail(context, r.Status, r.Code, Diagnose)) return;
                    Diagnose("test-send", r.Value!.Result);
                    await context.Response.WriteAsJsonAsync(new { result = r.Value.Result, recipient = r.Value.Recipient, expiresAt = r.Value.ExpiresAt }, ct);
                    break;
                }
                case "verify":
                {
                    var input = MailSettingsRules.ParseVerify(root);
                    if (!Limiter(context).Verifications.TryEnter(session.UserId, Clock(context), Options(context).VerifyUserLimit))
                    { Diagnose("rejected", "verify-throttled"); await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }
                    var r = await service.VerifyAsync(session, input, ct);
                    if (!await Fail(context, r.Status, r.Code, Diagnose)) return;
                    await context.Response.WriteAsJsonAsync(new { candidate = RevisionBody(r.Value!) }, ct);
                    break;
                }
                case "activate":
                {
                    var r = await service.ActivateAsync(session, MailSettingsRules.ParseActivate(root, InSetup(context)), ct);
                    if (!await Fail(context, r.Status, r.Code, Diagnose)) return;
                    await context.Response.WriteAsJsonAsync(StateBody(r.Value!), ct);
                    break;
                }
                default: // rollback
                {
                    var r = await service.RollbackAsync(session, MailSettingsRules.ParseRollback(root), ct);
                    if (!await Fail(context, r.Status, r.Code, Diagnose)) return;
                    await context.Response.WriteAsJsonAsync(StateBody(r.Value!), ct);
                    break;
                }
            }
        }
        catch (MailSettingsInputException e)
        {
            Diagnose("rejected", "invalid-" + e.Code);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code = e.Code }, ct);
            return;
        }
        Diagnose("completed", "ok");
    }

    static TimeProvider ClockOf(HttpContext c) => c.RequestServices.GetRequiredService<TimeProvider>();
    static DateTimeOffset Clock(HttpContext c) => ClockOf(c).GetUtcNow();
    static MailSettingsOptions Options(HttpContext c) => c.RequestServices.GetRequiredService<IOptions<MailSettingsOptions>>().Value;
    static MailSettingsLimiter Limiter(HttpContext c) => c.RequestServices.GetRequiredService<MailSettingsLimiter>();

    /// <summary>テスト送信は利用者別とIP別の両方で数える（踏み台・ポートスキャナー化の抑止）。</summary>
    static bool SendAllowed(HttpContext c, AccountPasskeySession s)
    {
        var o = Options(c); var now = Clock(c); var limiter = Limiter(c);
        var ip = c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return limiter.Sends.TryEnter("user|" + s.UserId, now, o.TestSendUserLimit) && limiter.Sends.TryEnter("ip|" + ip, now, o.TestSendIpLimit);
    }

    /// <summary>通常セッション→利用者別の上限→全体管理者の順に確認。外れたら応答を書いて null（401／403／429／404）。
    /// 通常セッションが無く、初期設定（端末表示）の限定セッションがあれば、例外の条件（<see cref="MailSettingsService.AuthorizeSetupAsync"/>）と操作の範囲を確かめ、外れたら403。</summary>
    static async Task<AccountPasskeySession?> SessionAsync(HttpContext c, Action<string, string> diagnose, MailSettingsService service)
    {
        var session = await AccountPasskeyEndpoints.SessionAsync(c);
        if (session is null && await PrivilegedSetupEndpoints.ClaimsAsync(c) is { } claims)
        {
            var action = c.Request.RouteValues["action"]?.ToString();
            if (!SetupActions.Contains(action) || await service.ForSetup(claims).AuthorizeSetupAsync(c.RequestAborted) != MailSettingsStatus.Ok)
            {
                diagnose("rejected", "setup-session-out-of-scope");
                await JsonPostBoundary.WriteError(c, StatusCodes.Status403Forbidden, LimitedForbidden);
                return null;
            }
            if (!Limiter(c).Requests.TryEnter(claims.UserId, Clock(c), Options(c).UserPermitLimit))
            {
                diagnose("rejected", "throttled");
                await JsonPostBoundary.WriteError(c, StatusCodes.Status429TooManyRequests, Throttled);
                return null;
            }
            c.Items[SetupItem] = true;
            diagnose("accepted", "setup-session");
            // 再認証のchallengeは使わないため、セッションのハッシュは限定セッションのnonceから作る（他の通常セッションと衝突しない用途接頭辞つき）。
            return new AccountPasskeySession(claims.UserId, AuthenticationSession.Hash("mail-settings-setup:" + claims.Nonce), claims.Stamp);
        }
        if (session is null)
        {
            var limited = await LimitedSession.PresentAsync(c);
            diagnose("rejected", limited ? "limited-session" : "no-session");
            await JsonPostBoundary.WriteError(c, limited ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized, limited ? LimitedForbidden : Unauthenticated);
            return null;
        }
        if (!Limiter(c).Requests.TryEnter(session.UserId, Clock(c), Options(c).UserPermitLimit))
        {
            diagnose("rejected", "throttled");
            await JsonPostBoundary.WriteError(c, StatusCodes.Status429TooManyRequests, Throttled);
            return null;
        }
        var status = await service.AuthorizeAsync(session, c.RequestAborted);
        if (status == MailSettingsStatus.Ok) return session;
        await Fail(c, status, null, diagnose);
        return null;
    }

    /// <summary>Ok以外は応答を書いてfalse。固定文と固定コードだけ（入力・ホスト・SMTP応答を含めない）。</summary>
    static async Task<bool> Fail(HttpContext c, MailSettingsStatus status, string? code, Action<string, string> diagnose)
    {
        if (status == MailSettingsStatus.Ok) return true;
        diagnose("rejected", status + (code is null ? "" : "-" + code));
        var (http, message) = status switch
        {
            MailSettingsStatus.Unauthorized => (StatusCodes.Status401Unauthorized, Unauthenticated),
            MailSettingsStatus.Forbidden when InSetup(c) => (StatusCodes.Status403Forbidden, LimitedForbidden), // 初期設定の例外が途中で外れた（設定済みになった等）
            MailSettingsStatus.Forbidden => (StatusCodes.Status404NotFound, NotFound),
            MailSettingsStatus.Throttled => (StatusCodes.Status429TooManyRequests, Throttled),
            MailSettingsStatus.Invalid => (StatusCodes.Status400BadRequest, JsonPostBoundary.InvalidInput),
            MailSettingsStatus.Conflict => (StatusCodes.Status409Conflict,
                code == "expectedEpoch" ? VersionConflict : code == "operationId" ? OperationConflict : StateConflict),
            _ => (StatusCodes.Status400BadRequest, Rejected)
        };
        c.Response.StatusCode = http;
        if (code is null) await c.Response.WriteAsJsonAsync(new { error = message }, c.RequestAborted);
        else await c.Response.WriteAsJsonAsync(new { error = message, code }, c.RequestAborted);
        return false;
    }

    static object StateBody(MailSettingsView v) => new
    {
        status = v.Status, epoch = v.Epoch, environmentConfigured = v.EnvironmentConfigured,
        active = v.Active is null ? null : RevisionBody(v.Active), previous = v.Previous is null ? null : RevisionBody(v.Previous),
        candidate = v.Candidate is null ? null : new
        {
            revision = RevisionBody(v.Candidate.Revision), verificationPending = v.Candidate.VerificationPending,
            verificationExpiresAt = v.Candidate.VerificationExpiresAt, activatableUntil = v.Candidate.ActivatableUntil
        },
        changedAt = v.ChangedAt, changedBy = v.ChangedBy, operatorAddress = v.OperatorAddress
    };

    static object RevisionBody(MailSettingsRevisionView r) => new
    {
        id = r.Id, state = r.State, host = r.Host, port = r.Port, security = r.Security, username = r.Username, passwordSet = r.PasswordSet,
        fromAddress = r.FromAddress, fromDisplayName = r.FromDisplayName, createdAt = r.CreatedAt, verifiedAt = r.VerifiedAt
    };

    // Identityが作ったoptions JSONを再エンコードせずにそのまま入れ子へ渡す。
    static JsonElement ParseOptions(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
