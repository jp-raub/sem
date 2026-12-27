using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>
/// サービス全体のPush配信の状態（GET /api/ui/admin/push-service。読取専用）の検査。切り替えのスイッチ（POST）は無く、VAPID設定の有無（送信器の種類）だけで決まる。
/// 実HTTP経路・合成DB。実Push・実鍵には触れない。
/// </summary>
static class PushServiceStatusChecks
{
    const string Route = "/api/ui/admin/push-service", OldRoute = "/api/ui/admin/manual-push";

    public static async Task RunAsync()
    {
        await using var h = await Harness.StartAsync();
        var admin = await RoleChecks.Admin(h, "ps-admin"); var general = await h.SeedUser("ps-general");
        var anon = h.NewClient();
        var (ca, _) = await h.Login(admin); var (cg, _) = await h.Login(general);

        var before = await RoleChecks.All(h);
        Check((await anon.Get(Route)).Code == 401, "未認証は401");
        Check((await cg.Get(Route)).Code == 404, "全体管理者以外は404（非公開方針）");
        Check((await ca.Get(Route + "?x=1")).Code == 400, "クエリ文字列は400");

        // VAPID未設定（送信器が DisabledPushSender）：無効。
        var off = await ca.Get(Route);
        Check(off.Code == 200 && off.Headers.Contains("no-store") && off.Json().EnumerateObject().Select(p => p.Name).SequenceEqual(["enabled"]) && !off.Json().GetProperty("enabled").GetBoolean(), "VAPID未設定は {enabled:false}（キーは enabled だけ。鍵・設定値・Epochは返さない）");
        // VAPID設定あり（送信器が有効）：有効。
        h.PushConfigured = true;
        var on = await ca.Get(Route);
        Check(on.Code == 200 && on.Json().GetProperty("enabled").GetBoolean(), "VAPID設定ありは {enabled:true}");
        h.PushConfigured = false;

        // 切り替えのAPIは無い（旧経路・POSTは存在しない）。
        Check((await ca.Get(OldRoute)).Code == 404 && (await ca.Post(Route, new Dictionary<string, object?> { ["enabled"] = true })).Code is 404 or 405, "切り替えのAPI（旧 manual-push・POST）は無い");
        Check(RoleChecks.Changed(before, await RoleChecks.All(h)) == "", "読取は何も書かない（全テーブルの指紋が不変）");
        Check(!PushAvailability.IsConfigured(null) && !PushAvailability.IsConfigured(new DisabledPushSender()) && PushAvailability.IsConfigured(new AcceptingPushSender()), "送信器なし・DisabledPushSender は無効、それ以外は有効");
    }
}
