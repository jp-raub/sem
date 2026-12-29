using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
using Sem.Web.Runtime.PushDelivery;
namespace Sem.Web.Runtime;

/// <summary>
/// メール文面（業務通知8種）と共通項目（サービス名・署名）のAPI（T30 ③-3。UIは未接続）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// 全体管理者だけ（一般・担当管理者・限定セッションは403、未ログインは401）。書込みは POST だけ（共通のPOST境界）で、応答は常に no-store。
/// 判定の順序：クエリ→400／POST境界（本文）→400／セッション→401・403／利用者別流量→429／権限→403／種類ID→404／入力→400／処理。
/// 応答へ入力のエコー（保存・取得の結果としての現在の文面は除く）・メールアドレス・利用者ID・例外本文を出さない。プレビューAPIとテスト送信APIは別PR／作らない。
/// </summary>
public static class MailTemplateEditEndpoints
{
    public const int BodyLimit = 32 * 1024;
    const string Prefix = "/api/ui/admin/mail-templates";
    const string Unauthenticated = "ログインしてください。";
    const string NotAdmin = "メール文面を変更できるのは全体管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string NotFound = "対象のメール文面が見つかりません。";
    const string VersionConflict = "メール文面は他の操作で更新されています。開き直して最新の内容を確認してください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。開き直して最新の内容を確認してください。";
    const string TemplateInvalid = "メール文面を確認してください。";
    const string ReauthFailed = "パスキーの再認証を確認できませんでした。もう一度お試しください。";

    public static void MapSemMailTemplates(this WebApplication app)
    {
        app.MapGet(Prefix, async (HttpContext c, MailTemplateEditService service) =>
        {
            try { await List(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapGet(Prefix + "/{kindId}", async (HttpContext c, MailTemplateEditService service, string kindId) =>
        {
            try { await Get(c, service, kindId); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        // 共通項目（リテラルのルートは {kindId} より優先される）。
        app.MapPost(Prefix + "/common", async (HttpContext c, MailTemplateEditService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Write(c, service, antiforgery, settings, null, Operation.CommonSave); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost(Prefix + "/common/reset", async (HttpContext c, MailTemplateEditService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Write(c, service, antiforgery, settings, null, Operation.CommonReset); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost(Prefix + "/{kindId}", async (HttpContext c, MailTemplateEditService service, IAntiforgery antiforgery, AuthenticationSettings settings, string kindId) =>
        {
            try { await Write(c, service, antiforgery, settings, kindId, Operation.Save); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost(Prefix + "/{kindId}/reauth-options", async (HttpContext c, MailTemplateEditService service, IAntiforgery antiforgery, AuthenticationSettings settings, string kindId) =>
        {
            try { await ReauthOptions(c, service, antiforgery, settings, kindId); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
        app.MapPost(Prefix + "/{kindId}/reset", async (HttpContext c, MailTemplateEditService service, IAntiforgery antiforgery, AuthenticationSettings settings, string kindId) =>
        {
            try { await Write(c, service, antiforgery, settings, kindId, Operation.Reset); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    enum Operation { Save, Reset, CommonSave, CommonReset }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task<bool> Reject(HttpContext c, EventAdminStatus status)
    {
        switch (status)
        {
            case EventAdminStatus.Ok: return false;
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static object Kind(MailTemplateKindView v, bool? replayed = null)
    {
        var items = v.Definition.Items.Select(i => new { name = i.Key, label = MailTemplateLabels.Item(i.Key), required = i.Value.Required, subjectOk = i.Value.SubjectOk, block = i.Value.Block }).ToArray();
        var limits = new { subject = MailTemplateRenderer.SubjectTemplateMax, body = MailTemplateRenderer.BodyTemplateMax, placeholders = MailTemplateRenderer.PlaceholderMax };
        var body = new Dictionary<string, object?>
        {
            ["kindId"] = v.Definition.Id, ["label"] = MailTemplateLabels.Kind(v.Definition.Id), ["group"] = MailTemplateLabels.GroupOf(v.Definition.Id), ["audience"] = MailTemplateLabels.AudienceOf(v.Definition.Id), ["timing"] = MailTemplateLabels.Timing(v.Definition.Id), ["version"] = v.Version, ["customized"] = v.Customized,
            ["updatedAt"] = v.UpdatedAt, ["valid"] = v.Valid, ["subject"] = v.Subject, ["body"] = v.Body, ["defaultSubject"] = v.Definition.DefaultSubject, ["defaultBody"] = v.Definition.DefaultBody,
            ["fixedTrailer"] = v.Definition.FixedTrailer, ["requiresReauth"] = v.Definition.RequiresReauth, ["items"] = items, ["limits"] = limits
        };
        if (replayed is { } r) body["replayed"] = r;
        return body;
    }

    static object Common(MailTemplateCommonView v, bool? replayed = null)
    {
        var body = new Dictionary<string, object?> { ["serviceName"] = v.ServiceName, ["signature"] = v.Signature, ["version"] = v.Version };
        if (replayed is { } r) { body["updatedAt"] = v.UpdatedAt; body["replayed"] = r; }
        return body;
    }

    static async Task List(HttpContext c, MailTemplateEditService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (await Preflight(c)) return;
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await service.ListAsync(session, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        var items = r.View!.Items.Select(v => new { kindId = v.Definition.Id, label = MailTemplateLabels.Kind(v.Definition.Id), group = MailTemplateLabels.GroupOf(v.Definition.Id), audience = MailTemplateLabels.AudienceOf(v.Definition.Id), timing = MailTemplateLabels.Timing(v.Definition.Id), customized = v.Customized, version = v.Version, updatedAt = v.UpdatedAt, valid = v.Valid }).ToArray();
        await c.Response.WriteAsJsonAsync(new { items, common = Common(r.View.Common) }, c.RequestAborted);
    }

    static async Task Get(HttpContext c, MailTemplateEditService service, string kindId)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (await Preflight(c)) return;
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        if (await Reject(c, await service.AuthorizeAsync(session, c.RequestAborted))) return;
        if (MailTemplateCatalog.Find(kindId) is not { } def || !MailTemplateCatalog.UserEditable(def)) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
        var r = await service.GetAsync(session, def, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(Kind(r.View!), c.RequestAborted);
    }

    static async Task ReauthOptions(HttpContext c, MailTemplateEditService service, IAntiforgery antiforgery, AuthenticationSettings settings, string kindId)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException) { await WriteInvalid(c, "body"); return; }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            var now = c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("mail-template-reauth:" + session.UserId, now, o.MailTemplateReauthUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限を確認する（非管理者へ検査の結果を返さない）。再認証を要しない種類は404。
            if (await Reject(c, await service.AuthorizeAsync(session, c.RequestAborted))) return;
            var def = MailTemplateCatalog.Find(kindId);
            if (def is not { Editable: true, RequiresReauth: true }) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            MailTemplateReauthInput input;
            try { input = MailTemplateEditRules.ParseReauth(document.RootElement); }
            catch (MailTemplateInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; }
            var r = await service.ReauthOptionsAsync(session, def, input, c.RequestServices.GetRequiredService<BoundActionReauthentication>(), c.RequestServices.GetRequiredService<MailTemplateReauthLock>(), c.RequestAborted);
            if (r.Status == EventAdminStatus.Ok)
            {
                using var parsed = JsonDocument.Parse(r.OptionsJson!);
                await c.Response.WriteAsJsonAsync(new { options = parsed.RootElement.Clone(), expiresAt = r.ExpiresAt }, c.RequestAborted);
            }
            else if (r.Code == MailTemplateEditService.ReauthLockedCode) { c.Response.StatusCode = StatusCodes.Status429TooManyRequests; await c.Response.WriteAsJsonAsync(new { error = Throttled, code = MailTemplateEditService.ReauthLockedCode }, c.RequestAborted); }
            else if (r.Code == "throttled") await Error(c, StatusCodes.Status429TooManyRequests, Throttled);
            else await Reject(c, r.Status);
        }
    }

    static async Task<bool> Preflight(HttpContext c)
    {
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return true; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return true; }
        return false;
    }

    static async Task Write(HttpContext c, MailTemplateEditService service, IAntiforgery antiforgery, AuthenticationSettings settings, string? kindId, Operation operation)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException)
        {
            await WriteInvalid(c, "body");
            return;
        }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("mail-template-save:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.MailTemplateSaveUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限を確認する（非管理者へ検査の結果を返さない）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, c.RequestAborted))) return;
            MailTemplateDefinition? def = null;
            if (operation is Operation.Save or Operation.Reset)
            {
                def = MailTemplateCatalog.Find(kindId ?? "");
                if (!MailTemplateCatalog.UserEditable(def)) { await Error(c, StatusCodes.Status404NotFound, NotFound); return; }
            }
            var ct = c.RequestAborted;
            try
            {
                switch (operation)
                {
                    case Operation.Save:
                    {
                        // リンクつき認証メールは再認証の資格情報つき（Q33=A）。それ以外へ credential を付けると余分な項目として400。
                        string? credential = null; MailTemplateSaveInput input;
                        if (def!.RequiresReauth) (input, credential) = MailTemplateEditRules.ParseSaveWithCredential(document.RootElement);
                        else input = MailTemplateEditRules.ParseSave(document.RootElement);
                        var errors = MailTemplateEditRules.CheckTemplate(def.Id, input.Subject, input.Body);
                        if (errors.Count > 0) { await WriteTemplateInvalid(c, errors); return; }
                        var r = credential is null
                            ? await service.SaveAsync(session, def, input, ct)
                            : await service.SaveWithReauthAsync(session, def, input, credential, c.RequestServices.GetRequiredService<BoundActionReauthentication>(), c.RequestServices.GetRequiredService<MailTemplateReauthLock>(), ct);
                        if (r.Code == MailTemplateEditService.ReauthLockedCode) { c.Response.StatusCode = StatusCodes.Status429TooManyRequests; await c.Response.WriteAsJsonAsync(new { error = Throttled, code = MailTemplateEditService.ReauthLockedCode }, ct); return; }
                        if (r.Code == MailTemplateEditService.ReauthFailedCode) { c.Response.StatusCode = StatusCodes.Status400BadRequest; await c.Response.WriteAsJsonAsync(new { error = ReauthFailed, code = MailTemplateEditService.ReauthFailedCode }, ct); return; }
                        await Finish(c, r.Status, r.Code, r.CurrentVersion, () => Kind(r.View!, r.Replayed));
                        break;
                    }
                    case Operation.Reset:
                    {
                        var r = await service.ResetAsync(session, def!, MailTemplateEditRules.ParseReset(document.RootElement), ct);
                        await Finish(c, r.Status, r.Code, r.CurrentVersion, () => Kind(r.View!, r.Replayed));
                        break;
                    }
                    case Operation.CommonSave:
                    {
                        var r = await service.SaveCommonAsync(session, MailTemplateEditRules.ParseCommon(document.RootElement), ct);
                        await Finish(c, r.Status, r.Code, r.CurrentVersion, () => Common(r.View!, r.Replayed));
                        break;
                    }
                    default:
                    {
                        var r = await service.ResetCommonAsync(session, MailTemplateEditRules.ParseReset(document.RootElement), ct);
                        await Finish(c, r.Status, r.Code, r.CurrentVersion, () => Common(r.View!, r.Replayed));
                        break;
                    }
                }
            }
            catch (MailTemplateInputException e) { await WriteInvalid(c, e.Code); }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); }
        }
    }

    static async Task Finish(HttpContext c, EventAdminStatus status, string? code, long currentVersion, Func<object> ok)
    {
        switch (status)
        {
            case EventAdminStatus.Ok: await c.Response.WriteAsJsonAsync(ok(), c.RequestAborted); break;
            case EventAdminStatus.Conflict:
                c.Response.StatusCode = StatusCodes.Status409Conflict;
                await c.Response.WriteAsJsonAsync(code == "operationId"
                    ? new { error = OperationConflict, code = (string?)code, currentVersion = (long?)null }
                    : new { error = VersionConflict, code = (string?)"version", currentVersion = (long?)currentVersion }, c.RequestAborted);
                break;
            default: await Reject(c, status); break;
        }
    }

    /// <summary>項目別の固定コードだけを返す。入力値・例外本文は含めない。</summary>
    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }

    static async Task WriteTemplateInvalid(HttpContext c, IReadOnlyList<string> errors)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = TemplateInvalid, code = "template", errors }, c.RequestAborted);
    }
}
