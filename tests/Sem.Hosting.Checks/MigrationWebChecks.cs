using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Runtime;

// 保留時の Web（PR⑤：保留画面と実行API）の検査。docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 4章・5.1⑤、docs/runtime/MIGRATION-WEB-CONNECTION.ja.md。
// 製品と同じメンテナンスホスト（MaintenanceHost.cs・MaintenanceAdmin.cs を同じソースでコンパイル）を in-process で起動し、合成の配置・合成の利用者・
// 製品と同じ形式の合成ログインCookieで、HTTPの境界（W2の管理者確認・Origin・CSRF・冪等・202・状態・失敗・再試行・上限）を確かめる。
// HTTPS は製品の配置と同じ「信頼プロキシ（127.0.0.1）の X-Forwarded-Proto」で表す。実DB・鍵・volume・実認証器には触れない。
static partial class MigrationApplierChecks
{
    const string WebOrigin = "https://localhost:19879";

    sealed record Resp(int Status, string Body, HttpResponseHeaders Headers, HttpContentHeaders? Content)
    {
        public JsonElement Json => JsonDocument.Parse(Body).RootElement;
        public string? Code => Body.StartsWith('{') && Json.TryGetProperty("code", out var c) ? c.GetString() : null;
        public string? SetCookie(string name) => Headers.TryGetValues("Set-Cookie", out var v) ? v.FirstOrDefault(x => x.StartsWith(name + "=", StringComparison.Ordinal))?.Split(';')[0] : null;
    }

    sealed class WebHostRun : IAsyncDisposable
    {
        public readonly CancellationTokenSource Stop = new();
        public Task<bool> Run = Task.FromResult(false);
        public int Port;
        public readonly HttpClient Http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        public readonly List<string> Bodies = [];

        public async Task<Resp> Send(HttpMethod method, string path, string? auth = null, string? body = null, bool https = true, string? host = null,
            string? origin = WebOrigin, string? csrf = null, string? csrfCookie = null, string contentType = "application/json", string forwardedFor = "127.0.0.1", string? codeCookie = null)
        {
            using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{Port}{path}");
            request.Headers.Host = host ?? "localhost:19879";
            if (https) { request.Headers.Add("X-Forwarded-Proto", "https"); request.Headers.Add("X-Forwarded-For", forwardedFor); }
            var cookies = new List<string>();
            if (auth is not null) cookies.Add(MaintenanceAdmin.AuthCookie + "=" + auth);
            if (csrfCookie is not null) cookies.Add(csrfCookie);
            if (codeCookie is not null) cookies.Add(codeCookie);
            if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies));
            if (origin is not null && method == HttpMethod.Post) request.Headers.Add("Origin", origin);
            if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, MediaTypeHeaderValue.Parse(contentType));
            using var response = await Http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Bodies.Add(text);
            return new((int)response.StatusCode, text, response.Headers, response.Content.Headers);
        }

        public async ValueTask DisposeAsync()
        {
            Stop.Cancel();
            try { await Run.WaitAsync(TimeSpan.FromSeconds(60)); } catch (Exception) { }
            Http.Dispose();
        }
    }

    static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    // 信頼プロキシ 127.0.0.1 を持つ配置（製品の実認証モードの配置と同じ形）。
    static ProductSettings WebProduct(Layout l) => new(l.Db, l.Startup, new AuthenticationSettings(WebOrigin, l.Keys, [IPAddress.Loopback]));

    static MigrationStartup WebStartup(Layout l, MigrationLedger? ledger = null, bool withBackup = true, Func<string, Task>? hook = null, TextWriter? err = null) =>
        new(WebProduct(l), withBackup ? new BackupSettings(l.Bk) : null,
            new MigrationApplierOptions(null, err ?? l.Err, RefuseRoot: false, FreeSpaceMarginBytes: 1024 * 1024)) { LedgerOverride = ledger, StageHook = hook };

    // code＝起動ログの一回限りコードの経路を有効にする（製品の maintenanceCode）。log＝ホストの標準エラー。
    static async Task<WebHostRun> LaunchWeb(MigrationStartup startup, bool code = false, TextWriter? log = null)
    {
        var h = new WebHostRun { Port = FreePort() };
        h.Run = Task.Run(() => MaintenanceHost.RunStartupAsync(["--urls", $"http://127.0.0.1:{h.Port}"], startup, p => new { schema = 1, probe = p }, log ?? TextWriter.Null, h.Stop.Token, maintenanceCode: code));
        for (var n = 0; n < 200; n++) {
            if (h.Run.IsCompleted) throw new Exception("migration web: ホストが起動しません");
            try { if ((await h.Send(HttpMethod.Get, "/health/live", https: false)).Status == 200) break; } catch (HttpRequestException) { }
            await Task.Delay(50);
        }
        return h;
    }

    static async Task<WebHostRun> StartWeb(MigrationStartup startup, string admin, bool code = false, TextWriter? log = null)
    {
        var h = await LaunchWeb(startup, code, log);
        // 起動時の自動の経路・保留画面の判定が終わり、lease を持って生存を始めるまで待つ（それまでは blocked unavailable）。
        for (var n = 0; n < 400; n++) {
            var r = await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, admin);
            if (r.Status == 200 && r.Json.GetProperty("blocked").GetString() != "unavailable") { h.Bodies.Clear(); return h; }
            await Task.Delay(150);
        }
        throw new Exception("migration web: 保留画面の準備が終わりません");
    }

    // 合成の利用者：テンプレートの synthetic（一般）を写して、全体管理者・特権管理者・停止中の管理者を足す。
    static void AddWebUsers(Layout l)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = l.Db, Pooling = false }.ToString()); c.Open();
        var columns = new List<string>();
        using (var cmd = c.CreateCommand()) { cmd.CommandText = "SELECT name FROM pragma_table_info('AspNetUsers');"; using var r = cmd.ExecuteReader(); while (r.Read()) columns.Add(r.GetString(0)); }
        foreach (var (id, admin, bootstrap, enabled) in new[] { ("web-admin", 1, 0, 1), ("web-privileged", 0, 1, 1), ("web-disabled", 1, 0, 0) }) {
            var select = columns.Select(col => col switch {
                "Id" => "$id", "UserName" or "Email" => "$id || '@example.invalid'", "NormalizedUserName" or "NormalizedEmail" => "NULL",
                "IsAdmin" => "$admin", "Bootstrap" => "$bootstrap", "Enabled" => "$enabled", "SecurityStamp" => "$id || '-stamp'", _ => "\"" + col + "\"",
            });
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"INSERT INTO AspNetUsers ({string.Join(", ", columns.Select(x => "\"" + x + "\""))}) SELECT {string.Join(", ", select)} FROM AspNetUsers WHERE Id = 'synthetic';";
            cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$admin", admin); cmd.Parameters.AddWithValue("$bootstrap", bootstrap); cmd.Parameters.AddWithValue("$enabled", enabled);
            cmd.ExecuteNonQuery();
        }
    }

    static string Cookie(Layout l, string id, string? stamp = null, string session = "web-session", TimeSpan? life = null, DateTimeOffset? at = null) =>
        MigrationWebHost.Mint(l.Keys, id, stamp ?? id + "-stamp", session + "-" + id, at ?? DateTimeOffset.UtcNow, life);

    static async Task<(string Token, string Cookie)> Csrf(WebHostRun h, string? auth, string? codeCookie = null)
    {
        var r = await h.Send(HttpMethod.Get, MaintenanceAdmin.CsrfRoute, auth, codeCookie: codeCookie);
        Check(r.Status == 200 && r.Json.GetProperty("token").GetString() is { Length: > 0 } && r.SetCookie(MaintenanceAdmin.CsrfCookie) is not null, "Web：管理者は CSRF トークンを得る");
        return (r.Json.GetProperty("token").GetString()!, r.SetCookie(MaintenanceAdmin.CsrfCookie)!);
    }

    static string RunBody(string op, string digest, string confirm) => JsonSerializer.Serialize(new { operationId = op, pendingDigest = digest, confirm });
    static string Op() => Guid.NewGuid().ToString("N");

    static async Task<Resp> Post(WebHostRun h, string? auth, string body, (string Token, string Cookie) csrf, string? codeCookie = null) =>
        await h.Send(HttpMethod.Post, MaintenanceAdmin.RunsRoute, auth, body, csrf: csrf.Token, csrfCookie: csrf.Cookie, codeCookie: codeCookie);

    static async Task<JsonElement> Status(WebHostRun h, string? auth, string? codeCookie = null)
    {
        var r = await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, auth, codeCookie: codeCookie);
        Check(r.Status == 200, "Web：管理者の状態取得は200");
        return r.Json;
    }

    static async Task<JsonElement> Until(WebHostRun h, string? auth, Func<JsonElement, bool> done, string label, string? codeCookie = null)
    {
        // 管理者ごとの読取の流量（1分120回）に収まる間隔で読む（画面は2秒ごと）。
        for (var n = 0; n < 200; n++) {
            var r = await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, auth, codeCookie: codeCookie);
            if (r.Status == 200 && done(r.Json)) return r.Json;
            await Task.Delay(300);
        }
        throw new Exception("migration web: 待ち上限 " + label);
    }

    // 成功の直後（ホストが止まるまでの短い間）に、実行した本人が run.state=applied を読める。
    static async Task<bool> SeesApplied(WebHostRun h, string? auth, string? codeCookie = null)
    {
        for (var n = 0; n < 300 && !h.Run.IsCompleted; n++) {
            try {
                var r = await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, auth, codeCookie: codeCookie);
                if (r.Status == 200 && r.Json.GetProperty("run") is { ValueKind: JsonValueKind.Object } run && Str(run, "state") == "applied") return true;
            } catch (HttpRequestException) { break; }
            await Task.Delay(200);
        }
        return false;
    }

    static string Str(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? "" : e.GetProperty(name).ToString();

    static void WebNoLeak(WebHostRun h, Layout l, string label) =>
        Check(h.Bodies.All(t => !t.Contains(Sentinel) && !t.Contains(l.Dir) && !t.Contains(Root) && !t.Contains("example.invalid") && !t.Contains("-stamp") && !t.Contains("Exception") && !t.Contains("SELECT")), label + "：応答にパス・利用者情報・例外本文なし");

    static async Task WebExecution()
    {
        var start = checks;
        var pendingId = Known[^1];
        var digest = MigrationWeb.Digest([pendingId]);
        var word = MaintenanceAdmin.ConfirmWord(1);
        Check(word == "1件を適用する", "Web：確認語は件数と「適用する」");

        // 1. 保留（製品の台帳＝manual）：権限・境界・失敗の注入・再試行・成功で通常起動へ。
        {
            var l = New("web-held"); AddWebUsers(l);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var fail = true; var seen = new List<string>();
            var startup = WebStartup(l, hook: async s => {
                seen.Add(s);
                if (s == "backup") await gate.Task;
                if (s == "verify" && fail) { fail = false; throw new InvalidOperationException(Sentinel + " " + l.Db); }
            });
            await using var h = await StartWeb(startup, Cookie(l, "web-admin"));
            string admin = Cookie(l, "web-admin"), privileged = Cookie(l, "web-privileged"), general = Cookie(l, "synthetic", "synthetic-stamp"),
                disabled = Cookie(l, "web-disabled"), stale = Cookie(l, "web-admin", "old-stamp"), expired = Cookie(l, "web-admin", at: DateTimeOffset.UtcNow.AddHours(-3), life: TimeSpan.FromHours(1)),
                revoked = Cookie(l, "web-admin", session: "web-revoked"), unknown = Cookie(l, "web-nobody");
            Exec(l.Db, $"INSERT INTO RevokedAuthSessions (TokenHash, UserId, RevokedAt) VALUES ('{AuthenticationSession.Hash("web-revoked-web-admin")}', 'web-admin', '2026-12-09T00:00:00Z');");
            var before = Original(l);
            var ready = await h.Send(HttpMethod.Get, "/health/ready", https: false);
            Check(ready.Status == 503 && ready.Body == "{\"status\":\"migration-held\"}", "Web：保留中の /health/ready は 503 migration-held（従来どおり）");

            // 権限：管理者以外・確かめられない要求は 404（存在を示さない）。
            foreach (var (label, auth, https, host) in new (string, string?, bool, string?)[] {
                ("未ログイン", null, true, null), ("一般", general, true, null), ("停止中の管理者", disabled, true, null), ("SecurityStampの不一致", stale, true, null),
                ("期限切れのCookie", expired, true, null), ("失効したセッション", revoked, true, null), ("存在しない利用者", unknown, true, null),
                ("改ざんしたCookie", admin[..^4] + "AAAA", true, null), ("平文HTTP", admin, false, null), ("別のHost", admin, true, "evil.example:19879") }) {
                var r = await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, auth, https: https, host: host);
                Check(r.Status == 404 && r.Body.Length == 0, "Web：" + label + "の状態取得は 404（本文なし）");
                var csrf = await h.Send(HttpMethod.Get, MaintenanceAdmin.CsrfRoute, auth, https: https, host: host);
                Check(csrf.Status == 404 && csrf.SetCookie(MaintenanceAdmin.CsrfCookie) is null, "Web：" + label + "には CSRF トークンを出さない");
                var page = await h.Send(HttpMethod.Get, "/", auth, https: https, host: host);
                Check(page.Status == 503 && page.Body == MaintenanceHost.Page && !page.Body.Contains("<script"), "Web：" + label + "の画面は汎用メンテナンス画面のまま");
                var script = await h.Send(HttpMethod.Get, MaintenanceAdmin.ScriptRoute, auth, https: https, host: host);
                Check(script.Status == 503 && script.Body == MaintenanceHost.Page, "Web：" + label + "には保留画面のスクリプトも出さない");
            }
            Check((await h.Send(HttpMethod.Post, MaintenanceAdmin.RunsRoute, general, RunBody(Op(), digest, word))).Status == 404, "Web：一般の実行要求は 404");
            Check((await h.Send(HttpMethod.Post, MaintenanceAdmin.RunsRoute, null, RunBody(Op(), digest, word))).Status == 404, "Web：未ログインの実行要求は 404");

            // 管理者（全体管理者・特権管理者）：保留画面・状態。
            var page2 = await h.Send(HttpMethod.Get, "/", admin);
            Check(page2.Status == 503 && page2.Body.Contains("<script src=\"/assets/migration-view.js\"></script>") && page2.Body.Contains("データベースの更新が保留されています")
                && page2.Headers.TryGetValues("Content-Security-Policy", out var csp) && csp.Single().Contains("script-src 'self'") && !csp.Single().Contains("unsafe-eval"), "Web：管理者には保留画面（同じ出所のスクリプトだけ）");
            var js = await h.Send(HttpMethod.Get, MaintenanceAdmin.ScriptRoute, admin);
            Check(js.Status == 200 && js.Content?.ContentType?.MediaType == "text/javascript" && js.Body.Contains("/api/maintenance/migrations/runs") && !js.Body.Contains("innerHTML"), "Web：管理者には保留画面のスクリプト");
            var v = await Status(h, admin);
            Check(Str(v, "state") == "held" && Str(v, "reason") == "manual" && v.GetProperty("pending").GetArrayLength() == 1 && Str(v.GetProperty("pending")[0], "id") == pendingId
                && Str(v.GetProperty("pending")[0], "class") == "manual" && Str(v, "pendingDigest") == digest && Str(v, "confirmWord") == word && v.GetProperty("runnable").GetBoolean()
                && Str(v, "blocked") == "" && v.GetProperty("attempts").GetInt32() == 0 && v.GetProperty("attemptLimit").GetInt32() == 2 && Str(v, "run") == "", "Web：管理者の状態（held・manual・未適用ID・digest・確認語・実行可）");
            Check(Str(await Status(h, privileged), "state") == "held", "Web：特権管理者（Bootstrap）も状態を読める");
            Check((await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute + "?x=1", admin)).Code == "input", "Web：状態取得のクエリは 400");

            // POST の境界（Origin・管理者・CSRF・本文）。
            var csrf1 = await Csrf(h, admin);
            Check((await h.Send(HttpMethod.Post, MaintenanceAdmin.RunsRoute, admin, RunBody(Op(), digest, word), origin: "https://evil.example", csrf: csrf1.Token, csrfCookie: csrf1.Cookie)) is { Status: 403, Code: "origin" }, "Web：Origin 不一致は 403");
            Check((await h.Send(HttpMethod.Post, MaintenanceAdmin.RunsRoute, admin, RunBody(Op(), digest, word), origin: null, csrf: csrf1.Token, csrfCookie: csrf1.Cookie)) is { Status: 403, Code: "origin" }, "Web：Origin なしは 403");
            Check((await h.Send(HttpMethod.Post, MaintenanceAdmin.RunsRoute, admin, RunBody(Op(), digest, word))) is { Status: 400, Code: "csrf" }, "Web：CSRF ヘッダーなしは 400");
            Check((await h.Send(HttpMethod.Post, MaintenanceAdmin.RunsRoute, admin, RunBody(Op(), digest, word), csrf: "forged", csrfCookie: csrf1.Cookie)) is { Status: 400, Code: "csrf" }, "Web：偽の CSRF トークンは 400");
            Check((await h.Send(HttpMethod.Post, MaintenanceAdmin.RunsRoute, privileged, RunBody(Op(), digest, word), csrf: csrf1.Token, csrfCookie: csrf1.Cookie)) is { Status: 400, Code: "csrf" }, "Web：他の利用者の CSRF トークンは 400");
            Check((await h.Send(HttpMethod.Post, MaintenanceAdmin.RunsRoute, admin, RunBody(Op(), digest, word), csrf: csrf1.Token, csrfCookie: csrf1.Cookie, contentType: "text/plain")).Status == 415, "Web：JSON 以外は 415");
            Check((await Post(h, admin, "{\"operationId\":\"" + Op() + "\",\"pendingDigest\":\"" + digest + "\",\"confirm\":\"" + new string('x', 2000) + "\"}", csrf1)).Status == 413, "Web：本文上限超えは 413");
            foreach (var bad in new[] { "[]", "{}", RunBody("not-hex", digest, word), RunBody(Op(), "abc", word), RunBody(Op(), digest, ""), "{\"operationId\":\"" + Op() + "\",\"pendingDigest\":\"" + digest + "\",\"confirm\":\"" + word + "\",\"extra\":\"x\"}", "{\"operationId\":1,\"pendingDigest\":\"" + digest + "\",\"confirm\":\"" + word + "\"}", "{bad" })
                Check((await Post(h, admin, bad, csrf1)) is { Status: 400, Code: "input" }, "Web：形式違いの本文は 400 input");
            Check((await Post(h, admin, RunBody(Op(), new string('0', 64), word), csrf1)) is { Status: 409, Code: "stale" }, "Web：表示と違う未適用一覧は 409 stale");
            Check((await Post(h, admin, RunBody(Op(), digest, "適用する"), csrf1)) is { Status: 400, Code: "confirm" }, "Web：確認語の不一致は 400 confirm");
            Check(Original(l) == before && PreMigrates(l).Length == 0, "Web：受け付けなかった要求は何も変えない");

            // 受付（202）・再送（200 同じ runId）・実行中の別要求（409 busy）・適用中の公開面。
            var op1 = Op();
            var accepted = await Post(h, admin, RunBody(op1, digest, "１件を適用する"), csrf1);
            Check(accepted.Status == 202 && Str(accepted.Json, "state") == "queued" && Str(accepted.Json, "runId").Length == 32, "Web：受付は 202 queued（確認語は全角数字も同じ）");
            var run1 = Str(accepted.Json, "runId");
            var resend = await Post(h, admin, RunBody(op1, digest, word), csrf1);
            Check(resend.Status == 200 && Str(resend.Json, "runId") == run1, "Web：同じ operationId の再送は 200・同じ runId（二重に実行しない）");
            Check((await Post(h, admin, RunBody(Op(), digest, word), csrf1)) is { Status: 409, Code: "busy" }, "Web：実行中の別の operationId は 409 busy");
            var during = await Until(h, admin, j => Str(j, "state") == "applying" && Str(j.GetProperty("run"), "state") == "running" && Str(j.GetProperty("run"), "stage") == "backup", "適用中");
            Check(!during.GetProperty("runnable").GetBoolean() && Str(during.GetProperty("run"), "runId") == run1, "Web：適用中は実行不可・段階（backup）を返す");
            Check((await h.Send(HttpMethod.Get, "/health/ready", https: false)).Body == "{\"status\":\"migration-applying\"}", "Web：適用中の /health/ready は migration-applying");
            Check((await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, privileged)) is { Status: 503 } p503 && p503.Body == "{\"reason\":\"maintenance\"}", "Web：適用中はDBを読まず、受け付けた管理者以外の要求は 503 maintenance");
            Check((await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute)).Status == 404, "Web：適用中も未ログインは 404");
            Check(WebStartup(l).TryHoldLease() is null, "Web：適用中は lease を適用コアが持つ（他は取れない）");

            // 失敗（検証で注入）：原DBは不変・失敗の段階・適用前バックアップ・lease を持ち直す・再試行できる。
            gate.TrySetResult();
            var failed = await Until(h, admin, j => Str(j.GetProperty("run"), "state") == "failed", "失敗");
            Check(Str(failed, "state") == "failed" && Str(failed.GetProperty("run"), "stage") == "verify" && Str(failed.GetProperty("run"), "backup").StartsWith("pre-migrate-", StringComparison.Ordinal)
                && failed.GetProperty("attempts").GetInt32() == 1 && failed.GetProperty("runnable").GetBoolean() && Str(failed, "reason") == "previous-failed", "Web：失敗は段階 verify・適用前バックアップ名・試行1回・再実行可（previous-failed）");
            Check(Original(l) == before && PreMigrates(l).Length == 1 && StatusField(l, "state") == "failed" && StatusField(l, "trigger") == "web" && StatusField(l, "operationId") == op1 && StatusField(l, "runId") == run1, "Web：失敗しても原DB・鍵は不変、状態ファイルに web・operationId・runId");
            Check((await h.Send(HttpMethod.Get, "/health/ready", https: false)).Body == "{\"status\":\"migration-failed\"}", "Web：失敗後の /health/ready は migration-failed");
            Check(WebStartup(l).TryHoldLease() is null, "Web：失敗後はメンテナンスホストが lease を持ち直す");
            Check((await Post(h, admin, RunBody(op1, digest, word), csrf1)) is { Status: 200 } again && Str(again.Json, "runId") == run1 && Str(again.Json, "state") == "failed", "Web：失敗後の同じ operationId は同じ実行（failed）を返す");

            // 再試行（新しい operationId）→成功→同じプロセスで通常起動へ（RunStartupAsync が true で戻る）。
            gate = new(TaskCreationOptions.RunContinuationsAsynchronously); gate.TrySetResult();
            var csrf2 = await Csrf(h, admin); var op2 = Op();
            var retry = await Post(h, admin, RunBody(op2, digest, word), csrf2);
            Check(retry.Status == 202, "Web：失敗後の再試行は新しい operationId で 202");
            var run2 = Str(retry.Json, "runId");
            Check(await SeesApplied(h, admin), "Web：成功の直後、実行した管理者は run.state=applied を読める");
            Check(await h.Run.WaitAsync(TimeSpan.FromSeconds(60)), "Web：適用に成功したらメンテナンスホストを止め、通常起動へ進む（true）");
            Check(Applied(l.Db).SequenceEqual(Known) && PreMigrates(l).Length == 2 && StatusField(l, "state") == "applied" && StatusField(l, "trigger") == "web"
                && StatusField(l, "runId") == run2 && StatusField(l, "operationId") == op2 && StatusField(l, "attempts") == "0", "Web：適用済み・適用前バックアップ2件・状態 applied（web・runId・operationId・試行0）");
            Check(Scalar(l.Db, "SELECT COUNT(*) FROM Audits WHERE Action='MigrationApplied' AND ActorId='web-admin' AND Detail LIKE '%trigger=web'") == 1, "Web：監査の ActorId は実行した管理者・trigger=web");
            Check(Scalar(l.Db, "SELECT COUNT(*) FROM Audits WHERE Action='SyntheticBefore'") == 1, "Web：既存行を保つ");
            Check(seen.Count(s => s == "backup") == 2 && seen.Contains("post-verify"), "Web：2回とも適用コアの段階を通る");
            using (var storage = await ProductStorage.OpenAsync(l.Product)) Check(true, "Web：適用後は通常起動の起動時検証を通る");
            WebNoLeak(h, l, "Web 保留"); NoLeak(l, "Web 保留");
        }

        // 2. 試行回数の上限（QMIG8：失敗後のWeb再実行は2回まで。attempts が2を超えたら CLI だけ）。
        {
            var l = New("web-attempts"); AddWebUsers(l);
            File.WriteAllText(Path.Combine(l.Data, MigrationApplier.StatusFileName), "{\"schema\":1,\"state\":\"failed\",\"stage\":\"apply\",\"reason\":null,\"pending\":[\"" + pendingId + "\"],\"attempts\":3,\"rollback\":\"rolled-back\",\"trigger\":\"web\"}");
            var admin = Cookie(l, "web-admin"); await using var h = await StartWeb(WebStartup(l), admin);
            var v = await Status(h, admin);
            Check(Str(v, "reason") == "previous-failed" && Str(v, "blocked") == "attempts" && !v.GetProperty("runnable").GetBoolean() && v.GetProperty("attempts").GetInt32() == 3, "Web：試行3回（上限2回を超えた）は blocked attempts・実行不可");
            Check((await Post(h, admin, RunBody(Op(), digest, word), await Csrf(h, admin))) is { Status: 409, Code: "attempts" } && PreMigrates(l).Length == 0, "Web：上限を超えた実行要求は 409 attempts（何も作らない）");
        }
        {
            var l = New("web-attempts-2"); AddWebUsers(l);
            File.WriteAllText(Path.Combine(l.Data, MigrationApplier.StatusFileName), "{\"schema\":1,\"state\":\"failed\",\"stage\":\"apply\",\"reason\":null,\"pending\":[\"" + pendingId + "\"],\"attempts\":2,\"rollback\":\"rolled-back\",\"trigger\":\"web\"}");
            var admin = Cookie(l, "web-admin"); await using var h = await StartWeb(WebStartup(l), admin);
            var v = await Status(h, admin);
            Check(Str(v, "blocked") == "" && v.GetProperty("runnable").GetBoolean(), "Web：試行2回（失敗後の再実行1回目の後）はまだ実行できる");
        }

        // 3. 人が越えられない保留（QMIG10：バックアップ先未設定）：Web実行不可・CLIの案内。流量（管理者ごと）。
        {
            var l = New("web-nobackup"); AddWebUsers(l);
            var admin = Cookie(l, "web-admin"); await using var h = await StartWeb(WebStartup(l, withBackup: false), admin); var privileged = Cookie(l, "web-privileged");
            var v = await Status(h, admin);
            Check(Str(v, "state") == "held" && Str(v, "reason") == "backup-not-configured" && Str(v, "blocked") == "precondition" && !v.GetProperty("runnable").GetBoolean(), "Web：バックアップ先未設定は blocked precondition・実行不可");
            var csrf = await Csrf(h, admin);
            Check((await Post(h, admin, RunBody(Op(), digest, word), csrf)) is { Status: 409, Code: "blocked" }, "Web：バックアップ先未設定の実行要求は 409 blocked");
            var pc = await Csrf(h, privileged); var codes = new List<int>();
            for (var n = 0; n < MaintenanceAdmin.WritePermit + 1; n++) codes.Add((await Post(h, privileged, RunBody(Op(), digest, word), pc)).Status);
            Check(codes.Take(MaintenanceAdmin.WritePermit - 1).All(c => c == 409) && codes[^1] == 429, "Web：管理者ごとの書込みの流量（1分20回）を超えたら 429");
            Check((await Post(h, admin, RunBody(Op(), digest, word), csrf)).Status == 409, "Web：流量は管理者ごと（他の管理者は影響を受けない）");
            WebNoLeak(h, l, "Web 保存先なし");
        }

        // 4. 認証に使う表・列へ触れる未適用分（authSafe=false）：Web実行不可（W2で確かめられない）。
        {
            var l = New("web-authunsafe"); AddWebUsers(l);
            var ledger = new MigrationLedger(Embedded.Migrations.Select((m, i) => i == Embedded.Migrations.Count - 1 ? m with { AuthSafe = false } : m).ToList());
            var admin = Cookie(l, "web-admin"); await using var h = await StartWeb(WebStartup(l, ledger), admin);
            var v = await Status(h, admin);
            Check(Str(v, "blocked") == "auth-unsafe" && !v.GetProperty("runnable").GetBoolean(), "Web：authSafe=false は blocked auth-unsafe");
            Check((await Post(h, admin, RunBody(Op(), digest, word), await Csrf(h, admin))) is { Status: 409, Code: "blocked" }, "Web：authSafe=false の実行要求は 409 blocked");
        }

        // 5. 拒否（ダウングレード）：Web実行は出さない。
        {
            var l = New("web-refused", full: true); AddWebUsers(l);
            Exec(l.Db, "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('29991231000000_SyntheticFuture', '10.0.0');");
            var admin = Cookie(l, "web-admin"); await using var h = await StartWeb(WebStartup(l), admin);
            Check((await h.Send(HttpMethod.Get, "/health/ready", https: false)).Body == "{\"status\":\"migration-refused\"}", "Web：拒否は migration-refused");
            var v = await Status(h, admin);
            Check(Str(v, "state") == "refused" && Str(v, "reason") == "downgrade" && Str(v, "blocked") == "refused" && !v.GetProperty("runnable").GetBoolean(), "Web：拒否は blocked refused・実行不可");
            Check((await Post(h, admin, RunBody(Op(), MigrationWeb.Digest([]), "0件を適用する"), await Csrf(h, admin))) is { Status: 409, Code: "state" }, "Web：拒否の実行要求は 409 state");
        }

        // 6. 他が保存先の lock を持つ（CLI・バックアップの実行中）：実行は busy で終わり、保留へ戻る（何も変えない）。
        {
            var l = New("web-busy"); AddWebUsers(l); var before = Original(l);
            var admin = Cookie(l, "web-admin"); await using var h = await StartWeb(WebStartup(l), admin);
            using (var held = BackupRunner.TryLock(Path.GetFullPath(l.Bk))) {
                Check(held is not null, "Web：検査が保存先の lock を持つ");
                Check((await Post(h, admin, RunBody(Op(), digest, word), await Csrf(h, admin))).Status == 202, "Web：受付は 202");
                var v = await Until(h, admin, j => Str(j.GetProperty("run"), "state") == "busy", "busy");
                Check(Str(v, "state") == "held" && v.GetProperty("runnable").GetBoolean() && Original(l) == before && PreMigrates(l).Length == 0, "Web：lock を他が持てば busy で終わり、保留へ戻る（何も変えない）");
            }
            Check(WebStartup(l).TryHoldLease() is null, "Web：busy の後もメンテナンスホストが lease を持つ");
        }
        Console.WriteLine($"保留時のWeb（保留画面と実行API） {checks - start}検査: 成功（合成DB／鍵／Cookieのみ）");
    }
}
