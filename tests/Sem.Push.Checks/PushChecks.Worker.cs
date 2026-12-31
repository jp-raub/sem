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
        Check(expected.Contains("addEventListener('push'") && expected.Contains("addEventListener('notificationclick'") && expected.Contains("SEMからの通知があります") && expected.Contains("openWindow(dest)") && expected.Contains("'/#/admin/approvals' + (ADMIN_REF.test(ref)"),
            "push と notificationclick だけを扱い、固定の汎用文言を表示して / を開く（管理者向けの通知だけ /#/admin/approvals）");
        foreach (var forbidden in new[] { "'fetch'", "fetch(", "caches", "importScripts", "localStorage", "indexedDB", "console.", "XMLHttpRequest", "WebSocket", "skipWaiting", "'sync'", "'message'" })
            Check(!expected.Contains(forbidden), "Service Workerはキャッシュ・fetch・通信・保存・ログを持たない: " + forbidden);
        // T71 PR②：本文は event.data.json() の1か所だけで読み（try の中）、text・arrayBuffer・blob は使わない。形の判定の詳細は scripts/push-worker-checks.cjs。
        var code = System.Text.RegularExpressions.Regex.Replace(expected, "//.*", "");
        Check(System.Text.RegularExpressions.Regex.Matches(code, "event\\.data").Count == 1 && code.Contains("event.data.json()") && !code.Contains("payload"), "本文の読み取りは event.data.json() の1か所だけ");
        Check(code.IndexOf("try {", StringComparison.Ordinal) is var t and >= 0 && t < code.IndexOf("event.data.json()", StringComparison.Ordinal) && code.IndexOf("event.data.json()", StringComparison.Ordinal) < code.IndexOf("catch", StringComparison.Ordinal), "event.data.json() は try の中（失敗は固定文へ戻る）");
        Check(code.Contains("'sem-push'") && code.Contains("'sem-push-test'") && code.Contains("MAX_TITLE = 40") && code.Contains("MAX_BODY = 120") && code.Contains("message.v !== 1") && code.Contains("openWindow(dest)") && code.Contains("ADMIN_TAG = 'sem-push-admin'") && code.Contains("ADMIN_REF = /^(deletion|recovery|invitation|selfRelease|partException)"), "既定の固定文・テスト用の別tag・件名40／本文120文字・v＝1・クリックは常に / ");

        // ---- 他の経路：GET以外・.js拡張子つきは配らない ----
        var post = await h.NewClient().Send(HttpMethod.Post, "/push-worker", "{}");
        Check(post.Code == 405, "POST は 405");
        var js = await anon.Get("/push-worker.js");
        Check(js.Code == 404, "/push-worker.js（拡張子つき）は配らない");
        var other = await anon.Get("/sem-push/");
        Check(other.Code == 404, "scope /sem-push/ にはページが無い");
    }
}
