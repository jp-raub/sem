using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>
/// 端末別のテスト送信API（T40 PR-2・T71 PR-T3a）。実認証モード（<c>MapSemEventCreation</c> 経由）だけに登録され、demoには存在しない。通常セッションの本人が、自分の端末1つへだけ送る。
/// <c>POST /api/ui/push/devices/test</c>＝{operationId:32桁の小文字16進, id:端末Id}。200 {result: accepted|gone|retry|failed|not-configured|sending}。
/// 400（code＝body／operationId／id）・401・409（code＝device／inactive／operationId）・429（code＝throttled／cooldown）・500（固定語）。
/// 境界は既存の Push 登録系と同じ（クエリ → 4KiB・Origin・CSRF → セッション → ユーザー別の流量 → 入力検査）。パスキー再認証は求めない（確定回答 Q67＝A）。
/// 本文は常にサーバーの固定文（<see cref="PushMessageContent.Test"/>）。応答・監査・ログへ endpoint・鍵・平文・暗号文を出さない。
/// </summary>
public static class PushDeviceTestEndpoints
{
    const string Unauthenticated = "ログインしてください。";
    const string Failed = "処理できませんでした。時間をおいて再度お試しください。";
    const string NotFound = "この端末へは送れません。一覧を読み直してください。";
    const string Inactive = "この端末のログインは終了しているため、通知は届きません。";
    const string OperationMismatch = "この操作Idは別の端末へのテスト送信に使われています。";
    const string Cooldown = "同じ端末へは1分に1回だけ送れます。少し待ってからお試しください。";
    const string Throttled = "テスト送信の上限に達しました。時間をおいてお試しください。";

    public static void MapSemPushDeviceTest(this WebApplication app) =>
        app.MapPost("/api/ui/push/devices/test", async (HttpContext c, PushDeviceTestService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Test(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(EventCreationEndpoints.Policy);

    static bool IsOperationId(string text) => text.Length == 32 && text.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    // {"operationId":"<32桁の小文字16進>","id":"<端末Id（小文字・ハイフン付きのGuid）>"} だけ。
    static (string OperationId, string Id) Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new PushDeviceInputException("body");
        var props = root.EnumerateObject().ToArray();
        if (props.Length != 2 || props.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != 2 || !props.All(p => p.Name is "operationId" or "id")) throw new PushDeviceInputException("body");
        string Text(string name, string code)
        {
            var e = props.Single(p => p.Name == name).Value;
            if (e.ValueKind != JsonValueKind.String) throw new PushDeviceInputException(code);
            try { return e.GetString()!; }
            catch (InvalidOperationException) { throw new PushDeviceInputException("body"); }
        }
        var operationId = Text("operationId", "operationId"); var id = Text("id", "id");
        if (!IsOperationId(operationId)) throw new PushDeviceInputException("operationId");
        if (!Guid.TryParseExact(id, "D", out var guid) || guid.ToString() != id) throw new PushDeviceInputException("id");
        return (operationId, id);
    }

    static Task Test(HttpContext c, PushDeviceTestService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        PushEndpoints.Post(c, antiforgery, settings, "device-test", static o => o.PushDeviceTestUserPermitLimit, Parse, async (session, input) =>
        {
            var r = await service.SendAsync(session, input.OperationId, input.Id, c.RequestAborted);
            switch (r.Status)
            {
                case PushTestStatus.Ok: await c.Response.WriteAsJsonAsync(new { result = r.Result }, c.RequestAborted); break;
                case PushTestStatus.Unauthorized: await PushEndpoints.Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case PushTestStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = r.Code switch { "device" => NotFound, "inactive" => Inactive, _ => OperationMismatch }, code = r.Code }, c.RequestAborted);
                    break;
                case PushTestStatus.Throttled:
                    c.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    await c.Response.WriteAsJsonAsync(new { error = r.Code == "cooldown" ? Cooldown : Throttled, code = r.Code }, c.RequestAborted);
                    break;
                default: await PushEndpoints.Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        });
}
