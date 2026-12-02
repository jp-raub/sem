using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 全体管理者によるサイト共通のプロフィール設問の管理API（WP13 PR③）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。
/// 権限は入力検査（400）より先に確認する（一般利用者・担当管理者は403。イベントという資源が無いため404統一は対象外）。
/// 新しい設問のIDはサーバーが生成する（新規は <c>id:null</c>）。回答の値は一切返さない（<c>hasAnswers</c> の有無だけ）。
/// </summary>
public static class ProfileQuestionEditEndpoints
{
    public const int BodyLimit = 32 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string NotAdmin = "プロフィール設問を管理できるのは全体管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "保存できませんでした。時間をおいて再度お試しください。";
    const string VersionConflict = "プロフィール設問は他の操作で更新されています。最新の内容を読み込み直して確認してください。";
    const string AnsweredConflict = "回答がある設問は削除できません。使用停止にして、新しい設問を追加してください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。設問の内容を確認してから開き直してください。";

    public static void MapSemProfileQuestions(this WebApplication app)
    {
        app.MapGet("/api/ui/profile-questions/editor", async (HttpContext c, ProfileQuestionEditService service) =>
        {
            try { await Editor(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventDetailEndpoints.ReadPolicy);
        app.MapPost("/api/ui/profile-questions", async (HttpContext c, ProfileQuestionEditService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Save(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static async Task<bool> Reject(HttpContext c, ProfileQuestionStatus status)
    {
        switch (status)
        {
            case ProfileQuestionStatus.Ok: return false;
            case ProfileQuestionStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case ProfileQuestionStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static object Dto(ProfileQuestionState s) => new
    {
        profileQuestionVersion = s.Version,
        questions = s.Questions.Select(q => new { id = q.Id, text = q.Text, type = q.Type, enabled = q.Enabled, hasAnswers = q.HasAnswers })
    };

    static async Task Editor(HttpContext c, ProfileQuestionEditService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var r = await service.ReadAsync(session, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(Dto(r.State!), c.RequestAborted);
    }

    static async Task Save(HttpContext c, ProfileQuestionEditService service, IAntiforgery antiforgery, AuthenticationSettings settings)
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
            if (!c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("profile-question-save:" + session.UserId,
                    c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.ProfileQuestionSaveUserPermitLimit, o.Window))
            { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限を確認する（非管理者へ項目の検査結果を返さない）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, c.RequestAborted))) return;
            ProfileQuestionSaveInput input;
            try { input = ProfileQuestionEditRules.Parse(document.RootElement); }
            catch (ProfileQuestionInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; } // 変換できない文字列（孤立サロゲート等）
            var r = await service.SaveAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case ProfileQuestionStatus.Ok: await c.Response.WriteAsJsonAsync(Dto(r.State!), c.RequestAborted); break;
                case ProfileQuestionStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(r.Code switch
                    {
                        "operationId" => new { error = OperationConflict, code = (string?)r.Code, currentVersion = (string?)null },
                        "questionAnswered" => new { error = AnsweredConflict, code = (string?)r.Code, currentVersion = (string?)null },
                        _ => new { error = VersionConflict, code = (string?)r.Code, currentVersion = r.CurrentVersion }
                    }, c.RequestAborted);
                    break;
                case ProfileQuestionStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
                default: await Reject(c, r.Status); break;
            }
        }
    }

    /// <summary>項目別の固定コードだけを返す。入力値・例外本文は含めない。</summary>
    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }
}
