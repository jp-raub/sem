using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
namespace Sem.Authentication;

/// <summary>
/// 管理者が始めるパスキー復旧のHTTP境界（<c>/api/admin/recovery/{action}</c>）。実認証モードだけに登録され、demoには存在しない。
/// 通常セッション（Application）を<see cref="AuthenticationSession.ValidAsync"/>（<see cref="AccountPasskeyEndpoints.SessionAsync"/>経由）で<b>毎回</b>確認し、
/// 全体管理者（IsAdmin）かどうかはサービスが毎回DBで確認する。登録用Cookie・復旧用スキーム・将来のスキームでは入れない。
/// 本人側の完了API・ホスト運用者の緊急復旧・画面・ProductUIは含めない。
/// </summary>
public static class PasskeyRecoveryEndpoints
{
    public const int SmallBodyLimit = 4 * 1024, LargeBodyLimit = 64 * 1024, MaxCredentialLength = 50_000, MaxReasonInput = 1000;
    const string Unauthenticated = "ログインしてください。";
    const string Forbidden = "この操作を行う権限がありません。";
    const string Rejected = "操作を完了できませんでした。最初からやり直してください。";
    const string NotFound = "対象が見つかりません。";
    const string Throttled = "時間をおいてお試しください。";
    const string MailUnavailable = "現在メールを送信できないため、復旧を始められません。";

    static readonly string[] Actions = ["state", "begin", "start", "resend-begin", "resend", "cancel"];

    public static async Task Handle(HttpContext context, AuthenticationSettings settings, IAntiforgery antiforgery)
    {
        var action = context.Request.RouteValues["action"]?.ToString();
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Sem.PasskeyRecoveryBoundary");
        var diagnosticId = Guid.NewGuid().ToString("N");
        context.Response.Headers["X-SEM-PasskeyRecovery-Diagnostic"] = diagnosticId;
        // 宛先・トークン・Cookie・credential・Credential ID・理由・例外本文等の秘密値を記録しない。
        void Diagnose(string stage, string reason) =>
            logger.LogInformation(new EventId(4323, "PasskeyRecoveryBoundary"),
                "SEM_PASSKEY_RECOVERY_BOUNDARY action={Action} stage={Stage} reason={Reason} diagnostic={DiagnosticId}", action, stage, reason, diagnosticId);

        if (action is null || !Actions.Contains(action))
        {
            await JsonPostBoundary.WriteError(context, StatusCodes.Status404NotFound, "操作が見つかりません。");
            return;
        }
        if (context.Request.QueryString.HasValue)
        {
            await JsonPostBoundary.WriteError(context, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。");
            return;
        }
        var service = context.RequestServices.GetRequiredService<PasskeyRecoveryService>();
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
            var s0 = await AccountPasskeyEndpoints.SessionAsync(context);
            if (s0 is null) { Diagnose("state-rejected", "no-session"); await JsonPostBoundary.WriteError(context, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
            if (!UserAllowed(context, s0)) { await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }
            var state = await service.GetStateAsync(s0, context.RequestAborted);
            if (state is null) { Diagnose("state-rejected", "forbidden"); await JsonPostBoundary.WriteError(context, StatusCodes.Status403Forbidden, Forbidden); return; }
            await context.Response.WriteAsJsonAsync(new { operations = state.Select(View) }, context.RequestAborted);
            return;
        }

        var bodyLimit = action is "start" or "resend" ? LargeBodyLimit : SmallBodyLimit;
        using var document = await JsonPostBoundary.ReadAsync(context, settings, antiforgery, bodyLimit, Diagnose);
        if (document is null) return;
        var session = await AccountPasskeyEndpoints.SessionAsync(context);
        if (session is null) { Diagnose("rejected", "no-session"); await JsonPostBoundary.WriteError(context, StatusCodes.Status401Unauthorized, Unauthenticated); return; }
        if (!UserAllowed(context, session)) { Diagnose("rejected", "throttled"); await JsonPostBoundary.WriteError(context, StatusCodes.Status429TooManyRequests, Throttled); return; }

        var ct = context.RequestAborted;
        var root = document.RootElement;
        switch (action)
        {
            case "begin":
            {
                var f = ReadFields(root, ["targetId", "reason"], [64, MaxReasonInput], confirm: false);
                var r = await service.BeginAsync(session, f[0], f[1], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { challengeId = r.Value!.ChallengeId, options = ParseOptions(r.Value.Options), expiresAt = r.Value.ExpiresAt }, ct);
                break;
            }
            case "start":
            {
                var f = ReadFields(root, ["challengeId", "targetId", "reason", "credential"], [64, 64, MaxReasonInput, MaxCredentialLength], confirm: true);
                var r = await service.StartAsync(session, f[0], f[1], f[2], f[3], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { operation = View(r.Value!.Operation), mailAccepted = r.Value.MailAccepted }, ct);
                break;
            }
            case "resend-begin":
            {
                var f = ReadFields(root, ["operationId"], [64], confirm: false);
                var r = await service.ResendBeginAsync(session, f[0], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { challengeId = r.Value!.ChallengeId, options = ParseOptions(r.Value.Options), expiresAt = r.Value.ExpiresAt }, ct);
                break;
            }
            case "resend":
            {
                var f = ReadFields(root, ["operationId", "challengeId", "credential"], [64, 64, MaxCredentialLength], confirm: false);
                var r = await service.ResendAsync(session, f[0], f[1], f[2], ct);
                if (!await Fail(context, r.Status, Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { operation = View(r.Value!.Operation), mailAccepted = r.Value.MailAccepted }, ct);
                break;
            }
            default: // cancel
            {
                var f = ReadFields(root, ["operationId"], [64], confirm: false);
                if (!await Fail(context, await service.CancelAsync(session, f[0], ct), Diagnose)) return;
                await context.Response.WriteAsJsonAsync(new { message = "復旧を取り消しました。失効済みの旧パスキーは戻らず、アカウントは停止のままです。" }, ct);
                break;
            }
        }
        Diagnose("completed", "ok");
    }

    static object View(RecoveryOperationView o) => new { id = o.Id, targetId = o.TargetUserId, mode = o.Mode, status = o.Status, createdAt = o.CreatedAt, expiresAt = o.ExpiresAt, emailConfirmed = o.EmailConfirmed };

    /// <summary>
    /// 期待する文字列項目（と、<paramref name="confirm"/>のとき真偽値<c>confirm:true</c>）だけを、重複なく受け取る。余分な項目・型違い・制御文字は拒否。
    /// 文字列の検査は<see cref="JsonPostBoundary.ReadStrings"/>と同じ（trim・空文字拒否・長さ上限・制御文字拒否）。
    /// </summary>
    static string[] ReadFields(JsonElement root, string[] names, int[] maxLengths, bool confirm)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new ValidationException(JsonPostBoundary.InvalidInput);
        var total = names.Length + (confirm ? 1 : 0);
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != total || properties.Select(p => p.Name).Distinct().Count() != total) throw new ValidationException(JsonPostBoundary.InvalidInput);
        if (confirm && !properties.Any(p => p.Name == "confirm" && p.Value.ValueKind == JsonValueKind.True)) throw new ValidationException(JsonPostBoundary.InvalidInput);
        var values = new string[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            var property = properties.SingleOrDefault(p => p.Name == names[i]);
            if (property.Value.ValueKind != JsonValueKind.String) throw new ValidationException(JsonPostBoundary.InvalidInput);
            var value = property.Value.GetString()?.Trim();
            if (string.IsNullOrEmpty(value) || value.Length > maxLengths[i] || value.Any(char.IsControl)) throw new ValidationException(JsonPostBoundary.InvalidInput);
            values[i] = value;
        }
        return values;
    }

    // Identityが作ったoptions JSONを再エンコードせずにそのまま入れ子へ渡す。
    static JsonElement ParseOptions(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>Ok以外は応答を書いてfalse。失敗の理由は固定文だけ（入力・トークン・宛先・対象の有無を含めない）。</summary>
    static async Task<bool> Fail(HttpContext context, RecoveryStatus status, Action<string, string> diagnose)
    {
        if (status == RecoveryStatus.Ok) return true;
        diagnose("rejected", status.ToString());
        var (code, message) = status switch
        {
            RecoveryStatus.Forbidden => (StatusCodes.Status403Forbidden, Forbidden),
            RecoveryStatus.NotFound => (StatusCodes.Status404NotFound, NotFound),
            RecoveryStatus.Throttled => (StatusCodes.Status429TooManyRequests, Throttled),
            RecoveryStatus.MailUnavailable => (StatusCodes.Status503ServiceUnavailable, MailUnavailable),
            _ => (StatusCodes.Status400BadRequest, Rejected)
        };
        await JsonPostBoundary.WriteError(context, code, message);
        return false;
    }

    static bool UserAllowed(HttpContext context, AccountPasskeySession session)
    {
        var o = context.RequestServices.GetRequiredService<IOptions<PasskeyRecoveryOptions>>().Value;
        return context.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>()
            .TryEnter("passkey-recovery|" + session.UserId, context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), o.UserPermitLimit, o.Window);
    }
}
