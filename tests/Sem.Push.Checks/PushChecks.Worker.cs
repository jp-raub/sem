using static Checks;

/// <summary>
/// Push用のService Worker配信（WP24 PR④）：<c>GET /push-worker</c>。認証不要・固定の静的ファイル・秘密を含まない。
/// Content-Type・nosniff・Service-Worker-Allowed・no-cache、本文がリポジトリの ProductUI/push-worker.js と一致すること、Service Workerとして許されない処理を含まないことを検査する。
/// </summary>
static partial class PushChecks
{
    public static async Task RunWorkerAsync()
    {
        await using var h = await Harness.StartAsync(vapidKey: ValidVapid());
        var anon = h.NewClient(); // Cookieなし。認証不要で配る
        var r = await anon.Get("/push-worker");
        var expected = await File.ReadAllTextAsync(Harness.WorkerSource());
        var headers = r.Headers.Split('\n').Select(x => x.Split(':', 2)).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1], StringComparer.OrdinalIgnoreCase);
        Check(r.Code == 200 && r.Body == expected, "認証なしで /push-worker が200で、本文は ProductUI/push-worker.js と一致");
        Check(headers["Content-Type"] == "text/javascript; charset=utf-8", "Content-Type は text/javascript（Service Workerとして実行できる）");
        Check(headers["X-Content-Type-Options"] == "nosniff", "nosniff");
        Check(headers["Service-Worker-Allowed"] == "/sem-push/", "Service-Worker-Allowed は scope /sem-push/ だけ");
        Check(headers["Cache-Control"] == "no-cache", "no-cache（ブラウザーが常に更新確認できる）");
        Check(!headers.ContainsKey("Set-Cookie"), "Cookieを設定しない");

        // ---- 内容：最小（pushで固定文言・notificationclickで/を開く）。キャッシュ・fetch横取り・通信・保存・秘密を持たない ----
        Check(expected.Contains("addEventListener('push'") && expected.Contains("addEventListener('notificationclick'") && expected.Contains("SEMからの通知があります") && expected.Contains("openWindow('/')"),
            "push と notificationclick だけを扱い、固定の汎用文言を表示して / を開く");
        foreach (var forbidden in new[] { "'fetch'", "fetch(", "caches", "importScripts", "localStorage", "indexedDB", "console.", "event.data", "XMLHttpRequest", "WebSocket", "skipWaiting", "'sync'", "'message'" })
            Check(!expected.Contains(forbidden), "Service Workerはキャッシュ・fetch・通信・保存・payload解釈・ログを持たない: " + forbidden);

        // ---- 他の経路：GET以外・.js拡張子つきは配らない ----
        var post = await h.NewClient().Send(HttpMethod.Post, "/push-worker", "{}");
        Check(post.Code == 405, "POST は 405");
        var js = await anon.Get("/push-worker.js");
        Check(js.Code == 404, "/push-worker.js（拡張子つき）は配らない");
        var other = await anon.Get("/sem-push/");
        Check(other.Code == 404, "scope /sem-push/ にはページが無い");
    }
}
