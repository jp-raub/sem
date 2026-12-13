using System.Text.Json;
using System.Text.RegularExpressions;
using Sem.Hosting;
using Sem.Web.Runtime;

// 保留時の Web を起動ログの一回限りコードで使う経路（docs/runtime/MIGRATION-UPDATE-FLOW-REDESIGN.ja.md 4章、docs/runtime/MIGRATION-WEB-CONNECTION.ja.md）。
// MigrationWebChecks.cs と同じ in-process のメンテナンスホストを maintenanceCode: true で起動し、コードは製品と同じく標準エラーの1行から読む。
// 合成の配置・合成鍵・文書用アドレスだけを使う。コードは検査の出力へ出さない。
static partial class MigrationApplierChecks
{
    static readonly Regex MaintenanceCodeLine = new("^SEM_MAINTENANCE_CODE code=(?<c>[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}) generation=(?<g>[0-9]+) expiresInMinutes=30$", RegexOptions.CultureInvariant);
    const string WrongCode = "0000-0000-0000-0000";

    // ホストの標準エラー。書き込みは Synchronized の口を通し、読むときも同じ口で排他する。
    sealed class CodeLog
    {
        readonly StringWriter inner = new();
        public readonly TextWriter Writer;
        public CodeLog() => Writer = TextWriter.Synchronized(inner);
        public string[] Lines { get { lock (Writer) return inner.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); } }
        public (string Code, int Generation)[] Codes => Lines.Select(x => MaintenanceCodeLine.Match(x)).Where(m => m.Success)
            .Select(m => (m.Groups["c"].Value, int.Parse(m.Groups["g"].Value, System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        public async Task<string> WaitCode()
        {
            for (var n = 0; n < 400; n++) { if (Codes is { Length: > 0 } c) return c[^1].Code; await Task.Delay(50); }
            throw new Exception("migration web code: コードの行が出ません");
        }
    }

    static string CodeBody(string code) => JsonSerializer.Serialize(new { code });

    static Task<Resp> PostCode(WebHostRun h, string body, string forwardedFor = "198.51.100.1", bool https = true, string? origin = WebOrigin,
        string contentType = "application/json", string path = MaintenanceAdmin.CodeRoute) =>
        h.Send(HttpMethod.Post, path, body: body, https: https, origin: origin, contentType: contentType, forwardedFor: forwardedFor);

    static async Task<string> CodeSession(WebHostRun h, CodeLog log)
    {
        var r = await PostCode(h, CodeBody(await log.WaitCode()));
        Check(r.Status == 204 && r.SetCookie(MaintenanceAdmin.CodeCookie) is not null, "コード：正しいコードは 204＋Cookie");
        return r.SetCookie(MaintenanceAdmin.CodeCookie)!;
    }

    static async Task<(WebHostRun Host, CodeLog Log)> StartCodeWeb(Layout l, MigrationLedger? ledger = null, Func<string, Task>? hook = null)
    {
        var log = new CodeLog();
        var h = await StartWeb(WebStartup(l, ledger, hook: hook, err: log.Writer), Cookie(l, "web-admin"), code: true, log.Writer);
        await log.WaitCode();
        return (h, log);
    }

    // 応答と、コードの行以外のログに、コード・配置パス・例外が出ないこと。
    static void CodeNoLeak(WebHostRun h, CodeLog log, Layout l, string label)
    {
        WebNoLeak(h, l, label);
        var codes = log.Codes.SelectMany(c => new[] { c.Code, c.Code.Replace("-", "") }).ToArray();
        var texts = h.Bodies.Concat(log.Lines.Where(x => !MaintenanceCodeLine.IsMatch(x))).ToArray();
        Check(texts.All(t => codes.All(c => !t.Contains(c, StringComparison.OrdinalIgnoreCase))), label + "：コードはコードの行だけ");
        Check(log.Lines.All(t => !t.Contains(Sentinel) && !t.Contains(l.Dir) && !t.Contains(Root) && !t.Contains("Exception")), label + "：ログに配置パス・例外なし");
    }

    const string CodeScript = "/assets/maintenance-view.js";

    static bool Csp(Resp r, string expected) => r.Headers.TryGetValues("Content-Security-Policy", out var v) && v.Single() == expected;

    // コードの入力欄を持つ画面（誰にでも同じ）。状態・理由・未適用の名前は出さない。
    static bool CodePage(Resp r) => r.Status == 503 && Csp(r, MaintenanceAdmin.ContentSecurityPolicy) && r.Body.Contains("<script src=\"" + CodeScript + "\"></script>")
        && r.Body.Contains("autocomplete=\"one-time-code\"") && !Regex.IsMatch(r.Body, "migration|保留|manual|backup|\\d{14}_", RegexOptions.IgnoreCase);

    // 適用中の固定文（確認できた本人で、実行者でないときだけ）。状態・理由・入力欄は出さない。
    const string BusyText = "別の操作を処理中です。時間をおいて再読み込みしてください。";
    static bool BusyPage(Resp r) => r.Status == 503 && r.Body.Contains(BusyText) && !r.Body.Contains("<script") && !r.Body.Contains("<input")
        && !Regex.IsMatch(r.Body, "migration|保留|manual|backup|\\d{14}_", RegexOptions.IgnoreCase);

    static async Task<bool> Finished(WebHostRun h) => await h.Run.WaitAsync(TimeSpan.FromSeconds(60));

    static long CodeAudits(Layout l) => Scalar(l.Db, "SELECT COUNT(*) FROM Audits WHERE Action='MigrationApplied' AND ActorId='maintenance-code' AND Detail LIKE '%trigger=web'");

    static void WriteStatus(Layout l, string state) =>
        File.WriteAllText(Path.Combine(l.Data, MigrationApplier.StatusFileName), "{\"schema\":1,\"state\":\"" + state + "\",\"stage\":\"apply\",\"reason\":null,\"pending\":[\"" + Known[^1] + "\"],\"attempts\":1,\"rollback\":null,\"trigger\":\"web\"}");

    static async Task WebCode()
    {
        var start = checks;
        var digest = MigrationWeb.Digest([Known[^1]]);
        var word = MaintenanceAdmin.ConfirmWord(1);
        Check(MigrationWeb.CodeActorId == "maintenance-code" && MaintenanceAdmin.CodeLineName == "SEM_MAINTENANCE_CODE", "コード：固定の識別子と行の名前");

        // 1. 保留（製品の台帳）：ログの行・HTTP の境界・試行制限・正規化・一回限り・状態・CSRF・実行。
        {
            var l = New("code-held"); AddWebUsers(l);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (h, log) = await StartCodeWeb(l, hook: async s => { if (s == "backup") await release.Task; });
            await using var _ = h;
            var lines = log.Lines;
            var held = Array.FindIndex(lines, x => x.StartsWith("SEM_MIGRATION_HELD ", StringComparison.Ordinal));
            var issued = Array.FindIndex(lines, x => MaintenanceCodeLine.IsMatch(x));
            Check(held >= 0 && issued > held && log.Codes is [{ Generation: 1 }] && lines.Count(x => x.StartsWith("SEM_MAINTENANCE_CODE ", StringComparison.Ordinal)) == 1
                && !lines.Any(x => x.Contains("SEM_SETUP_CODE")), "CodeLine：保留の固定語の後にコードの行が1行だけ");
            var code = log.Codes[0].Code;
            var admin = Cookie(l, "web-admin"); var before = Original(l);

            // CodePageServed・CodeScriptServed・CodePageGenericWhenOff
            Check(CodePage(await h.Send(HttpMethod.Get, "/")), "CodePageServed：Cookie なしの HTTPS の画面はコードの入力欄");
            Check(CodePage(await h.Send(HttpMethod.Get, "/events/x", Cookie(l, "synthetic"))), "CodePageServed：一般の Cookie も同じ画面");
            var codeScript = await h.Send(HttpMethod.Get, CodeScript);
            Check(codeScript.Status == 200 && codeScript.Content?.ContentType?.MediaType == "text/javascript" && codeScript.Body.Contains("/api/maintenance/code"), "CodeScriptServed：画面のスクリプトは 200 text/javascript");
            foreach (var path in new[] { "/", CodeScript }) {
                Check(await h.Send(HttpMethod.Get, path, https: false) is { Status: 503 } plain && plain.Body == MaintenanceHost.Page, "CodePageGenericWhenOff：平文HTTPは汎用画面");
                Check(await h.Send(HttpMethod.Get, path, host: "evil.example:19879") is { Status: 503 } other && other.Body == MaintenanceHost.Page, "CodePageGenericWhenOff：別のHostは汎用画面");
            }

            // CodeBoundary
            Check((await PostCode(h, CodeBody(code), https: false)).Status == 404, "CodeBoundary：平文HTTPは 404");
            Check(await h.Send(HttpMethod.Post, MaintenanceAdmin.CodeRoute, body: CodeBody(code), host: "evil.example:19879") is { Status: 404 }, "CodeBoundary：別のHostは 404");
            Check(await PostCode(h, CodeBody(code), origin: "https://evil.example") is { Status: 403, Code: "origin" }, "CodeBoundary：Origin 不一致は 403 origin");
            Check(await PostCode(h, CodeBody(code), origin: null) is { Status: 403, Code: "origin" }, "CodeBoundary：Origin なしは 403 origin");
            Check(await PostCode(h, CodeBody(WrongCode)) is { Status: 400, Code: "invalid-code" }, "CodeBoundary：誤ったコードは 400 invalid-code");
            Check(await PostCode(h, CodeBody(new string('A', 2000))) is { Status: 413 }, "CodeBoundary：本文 1KiB 超は 413");
            Check((await PostCode(h, CodeBody(code), contentType: "text/plain")).Status == 415, "CodeBoundary：JSON 以外は 415");
            Check(await PostCode(h, CodeBody(code), path: MaintenanceAdmin.CodeRoute + "?x=1") is { Status: 400, Code: "input" }, "CodeBoundary：クエリは 400 input");
            foreach (var bad in new[] { "{}", "[]", "{\"code\":1}", "{\"code\":\"" + code + "\",\"x\":\"y\"}", "{bad" })
                Check(await PostCode(h, bad) is { Status: 400, Code: "input" }, "CodeBoundary：形式違いの本文は 400 input");

            // CodeRateLimitPerForwardedIp
            for (var n = 0; n < 5; n++) Check(await PostCode(h, CodeBody(WrongCode), "203.0.113.1") is { Status: 400, Code: "invalid-code" }, "CodeRateLimitPerForwardedIp：5回までは 400");
            Check(await PostCode(h, CodeBody(WrongCode), "203.0.113.1") is { Status: 429, Code: "rate-limited" }, "CodeRateLimitPerForwardedIp：6回目は 429 rate-limited");
            Check(await PostCode(h, CodeBody(WrongCode), "203.0.113.2") is { Status: 400, Code: "invalid-code" }, "CodeRateLimitPerForwardedIp：別の接続元は巻き込まない");

            // CodeAcceptsNormalizedInput
            var accepted = await PostCode(h, CodeBody(" \n" + code.ToLowerInvariant().Replace("-", "") + " \n"), "203.0.113.2");
            var setCookie = accepted.Headers.TryGetValues("Set-Cookie", out var values) ? values.Single().ToLowerInvariant() : "";
            Check(accepted.Status == 204 && setCookie.StartsWith("__host-sem-maintenance=", StringComparison.Ordinal) && setCookie.Contains("; secure") && setCookie.Contains("; samesite=strict")
                && setCookie.Contains("; httponly") && setCookie.Contains("; path=/") && !setCookie.Contains("domain="), "CodeAcceptsNormalizedInput：小文字・ハイフンなし・前後の空白と改行でも 204＋__Host- の Cookie");
            var session = accepted.SetCookie(MaintenanceAdmin.CodeCookie)!;
            Check(log.Lines.Contains("SEM_MAINTENANCE_CODE_ACCEPTED generation=1"), "コード：受理の固定語");

            // CodeOneTime・再発行
            Check(await PostCode(h, CodeBody(code)) is { Status: 400, Code: "invalid-code" }, "CodeOneTime：同じコードの2回目は 400 invalid-code");
            Check(await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute) is { Status: 404, Body: "" }, "CodeOneTime：Cookie なしの状態取得は従来どおり 404");
            Check((await PostCode(h, "{}", path: MaintenanceAdmin.RenewCodeRoute, https: false)).Status == 404, "再発行：平文HTTPは 404");
            Check(await PostCode(h, "{}", path: MaintenanceAdmin.RenewCodeRoute, origin: "https://evil.example") is { Status: 403, Code: "origin" }, "再発行：Origin 不一致は 403");
            Check((await PostCode(h, "{}", path: MaintenanceAdmin.RenewCodeRoute)).Status == 202 && log.Codes.Length == 1, "再発行：セッションがある間は 202 だけで発行しない");

            // CodeSessionStatus
            var v = await Status(h, null, session);
            Check(Str(v, "state") == "held" && Str(v, "reason") == "manual" && v.GetProperty("pending").GetArrayLength() == 1 && v.GetProperty("runnable").GetBoolean() && Str(v, "blocked") == "",
                "CodeSessionStatus：コードのセッションは 200（held・manual・pending 1件・実行可）");
            var codeCsrf = await Csrf(h, null, session);
            var page = await h.Send(HttpMethod.Get, "/", codeCookie: session);
            Check(page.Status == 503 && page.Body.Contains("<script src=\"/assets/migration-view.js\"></script>") && page.Body.Contains("データベースの更新が保留されています"), "CodeSessionGetsHeldScreen：コードのセッションには保留画面");
            Check(!v.GetProperty("codeEntry").GetBoolean(), "CodeEntry：コードのセッションには入力欄を重ねて出さない");
            Check((await h.Send(HttpMethod.Get, MaintenanceAdmin.ScriptRoute, codeCookie: session)).Status == 200, "CodeSessionStatus：コードのセッションには保留画面のスクリプト");
            Check((await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, https: false, codeCookie: session)).Status == 404, "コード：平文HTTPの Cookie は 404");
            Check((await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, host: "evil.example:19879", codeCookie: session)).Status == 404, "コード：別のHostの Cookie は 404");
            Check((await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, codeCookie: session[..^4] + "AAAA")).Status == 404, "コード：改ざんした Cookie は 404");

            // 同じ名前のコードの Cookie が2つある要求は、どちらが有効でもセッションなし。
            var junk = MaintenanceAdmin.CodeCookie + "=junk";
            foreach (var pair in new[] { junk + "; " + session, session + "; " + junk, session + "; " + session, session + "; " + junk.ToLowerInvariant() })
                Check(await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, codeCookie: pair) is { Status: 404, Body: "" }, "コード：重複した Cookie は 404");

            // CodeCsrfBound
            var adminCsrf = await Csrf(h, admin);
            Check(await Post(h, admin, RunBody(Op(), digest, word), codeCsrf) is { Status: 400, Code: "csrf" }, "CodeCsrfBound：コードのトークンを管理者 Cookie に付けると 400");
            Check(await Post(h, null, RunBody(Op(), digest, word), adminCsrf, session) is { Status: 400, Code: "csrf" }, "CodeCsrfBound：管理者のトークンをコードのセッションに付けると 400");
            Check(await h.Send(HttpMethod.Post, MaintenanceAdmin.RunsRoute, body: RunBody(Op(), digest, word), origin: "https://evil.example", csrf: codeCsrf.Token, csrfCookie: codeCsrf.Cookie, codeCookie: session) is { Status: 403, Code: "origin" }, "コード：実行も Origin 完全一致");
            Check(await Post(h, null, RunBody(Op(), digest, "適用する"), codeCsrf, session) is { Status: 400, Code: "confirm" }, "コード：実行も確認語");
            Check(Original(l) == before && PreMigrates(l).Length == 0, "コード：受け付けなかった要求は何も変えない");

            // 両方の Cookie で、どちらも止まらない：管理者の Cookie の識別を使う（CSRF も同じ識別）。
            Check(await Post(h, admin, RunBody(Op(), new string('0', 64), word), adminCsrf, session) is { Status: 409, Code: "stale" }, "両方の Cookie：どちらも止まらないときは管理者の CSRF が通る");
            Check(await Post(h, admin, RunBody(Op(), digest, word), codeCsrf, session) is { Status: 400, Code: "csrf" }, "両方の Cookie：どちらも止まらないときはコードの CSRF は通らない");
            Check(Original(l) == before && PreMigrates(l).Length == 0, "両方の Cookie：受け付けなかった要求は何も変えない");

            // CodeRun・CodeApplyingOnlyRunner
            var run = await Post(h, null, RunBody(Op(), digest, word), codeCsrf, session);
            Check(run.Status == 202 && Str(run.Json, "state") == "queued", "CodeRun：コードのセッションの実行は 202");
            var during = await Until(h, null, j => Str(j, "state") == "applying" && Str(j.GetProperty("run"), "stage") == "backup", "適用中（コード）", session);
            Check(Str(during.GetProperty("run"), "runId") == Str(run.Json, "runId"), "CodeApplyingOnlyRunner：実行したコードのセッションは 200 で進捗");
            Check(await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, admin) is { Status: 503, Body: "{\"reason\":\"maintenance\"}" }, "CodeApplyingOnlyRunner：管理者 Cookie は 503 maintenance");
            Check((await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, admin, codeCookie: session)).Status == 200, "CodeApplyingOnlyRunner：実行していない管理者の Cookie があっても、実行したコードのセッションは進捗を読める");
            // Busy：適用前に確認した管理者には固定文。確認していないブラウザーには何も変えない。
            Check(BusyPage(await h.Send(HttpMethod.Get, "/", admin)), "Busy：実行者でない確認済みの管理者には処理中の固定文");
            Check(await PostCode(h, CodeBody(WrongCode), "203.0.113.9") is { Status: 400, Code: "invalid-code" }, "Busy：サインインしていない送信の応答は変えない");
            Check(await h.Send(HttpMethod.Post, MaintenanceAdmin.CodeRoute, admin, CodeBody(WrongCode), forwardedFor: "203.0.113.9") is { Status: 409, Code: "busy" }, "Busy：確認済みの管理者のコード送信は 409 busy");
            foreach (var (other, who) in new[] { ((string?)null, "Cookie なし"), (Cookie(l, "synthetic"), "一般"), (Cookie(l, "web-privileged"), "適用前に確認していない管理者") })
                Check(CodePage(await h.Send(HttpMethod.Get, "/", other)), "Busy：" + who + "には固定文を出さない");
            Check((await h.Send(HttpMethod.Get, "/", codeCookie: session)).Body.Contains("データベースの更新が保留されています"), "Busy：実行者は従来どおりの画面");
            release.SetResult();
            Check(await SeesApplied(h, null, session), "CodeRun：成功の直後、実行したコードのセッションは run.state=applied を読める");
            Check(await Finished(h), "CodeRun：適用に成功して通常起動へ進む");
            Check(Applied(l.Db).SequenceEqual(Known) && StatusField(l, "state") == "applied" && CodeAudits(l) == 1, "CodeRun：適用済み・監査の ActorId は maintenance-code・trigger=web");
            CodeNoLeak(h, log, l, "CodeNoLeak 保留");
        }

        // 2. authSafe=false：管理者 Cookie は実行できないが、コードのセッションは実行できる。
        {
            var l = New("code-authunsafe"); AddWebUsers(l);
            var ledger = new MigrationLedger(Embedded.Migrations.Select((m, i) => i == Embedded.Migrations.Count - 1 ? m with { AuthSafe = false } : m).ToList());
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (h, log) = await StartCodeWeb(l, ledger, async s => { if (s == "backup") await release.Task; });
            await using var _ = h;
            var admin = Cookie(l, "web-admin");
            var onlyAdmin = await Status(h, admin);
            Check(Str(onlyAdmin, "blocked") == "auth-unsafe", "CodeAuthUnsafe：管理者 Cookie は auth-unsafe");
            Check(onlyAdmin.GetProperty("codeEntry").GetBoolean(), "CodeEntry：コードで越えられる保留は、管理者にコードの入力を案内する");
            var adminPage = await h.Send(HttpMethod.Get, "/", admin);
            Check(adminPage.Body.Contains("id=\"mc-code\"") && adminPage.Body.Contains("<script src=\"" + CodeScript + "\"></script>"), "CodeEntry：管理者の保留画面にコードの入力欄がある");
            Check(await h.Send(HttpMethod.Get, CodeScript, admin) is { Status: 200 } adminScript && adminScript.Content?.ContentType?.MediaType == "text/javascript", "CodeEntry：管理者にも入力欄のスクリプトを返す");
            var session = await CodeSession(h, log);
            var v = await Status(h, null, session);
            Check(Str(v, "blocked") == "" && v.GetProperty("runnable").GetBoolean(), "CodeAuthUnsafe：コードのセッションは実行できる");
            var both = await Status(h, admin, session);
            Check(Str(both, "blocked") == "" && both.GetProperty("runnable").GetBoolean() && !both.GetProperty("codeEntry").GetBoolean(), "両方の Cookie：authSafe=false はコードの識別を使い実行できる");
            var adminCsrf = await Csrf(h, admin);
            Check(await Post(h, admin, RunBody(Op(), digest, word), adminCsrf, session) is { Status: 400, Code: "csrf" }, "両方の Cookie：authSafe=false では管理者だけで得た CSRF は通らない");
            var bothCsrf = await Csrf(h, admin, session);
            Check((await Post(h, admin, RunBody(Op(), digest, word), bothCsrf, session)).Status == 202, "両方の Cookie：authSafe=false の実行は 202");
            await Until(h, admin, j => Str(j, "state") == "applying", "適用中（両方の Cookie）", session);
            Check((await h.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, admin)).Status == 503, "両方の Cookie：実行者はコードのセッションなので、管理者 Cookie だけでは 503");
            release.SetResult();
            Check(await SeesApplied(h, admin, session), "両方の Cookie：実行者は結果を読める");
            Check(await Finished(h) && Applied(l.Db).SequenceEqual(Known) && CodeAudits(l) == 1, "両方の Cookie：authSafe=false を適用し、監査は maintenance-code");
            CodeNoLeak(h, log, l, "CodeNoLeak authSafe=false");
        }

        // 3. 中断（interrupted）・台帳の不一致（ledger-mismatch）：コードのセッションは CLI だけ。拒否は拒否のまま。
        {
            var l = New("code-interrupted"); AddWebUsers(l);
            WriteStatus(l, "applying");
            var (h, log) = await StartCodeWeb(l);
            await using var _ = h;
            Check(Str(await Status(h, Cookie(l, "web-admin")), "blocked") == "", "CodeInterrupted：管理者 Cookie の経路は従来どおり実行できる");
            var session = await CodeSession(h, log);
            var v = await Status(h, null, session);
            Check(Str(v, "reason") == "interrupted" && Str(v, "blocked") == "cli-only" && !v.GetProperty("runnable").GetBoolean(), "CodeInterrupted：コードのセッションは cli-only");
            Check(await Post(h, null, RunBody(Op(), digest, word), await Csrf(h, null, session), session) is { Status: 409, Code: "blocked" } && PreMigrates(l).Length == 0, "CodeInterrupted：実行は 409 blocked");
            // 両方の Cookie：管理者の Cookie が優先し、従来どおり実行できる。
            var admin = Cookie(l, "web-admin");
            var both = await Status(h, admin, session);
            Check(Str(both, "blocked") == "" && both.GetProperty("runnable").GetBoolean(), "両方の Cookie：中断でも管理者の経路が優先し実行できる");
            var codeOnly = await Csrf(h, null, session);
            Check(await Post(h, admin, RunBody(Op(), digest, word), codeOnly, session) is { Status: 400, Code: "csrf" }, "両方の Cookie：中断ではコードだけで得た CSRF は通らない");
            Check((await Post(h, admin, RunBody(Op(), digest, word), await Csrf(h, admin, session), session)).Status == 202, "両方の Cookie：実行は 202");
            Check(await Finished(h) && Applied(l.Db).SequenceEqual(Known) && CodeAudits(l) == 0
                && Scalar(l.Db, "SELECT COUNT(*) FROM Audits WHERE Action='MigrationApplied' AND ActorId='web-admin'") == 1, "両方の Cookie：監査の ActorId は管理者");
            CodeNoLeak(h, log, l, "CodeNoLeak interrupted");
        }
        {
            var l = New("code-mismatch"); AddWebUsers(l);
            var (h, log) = await StartCodeWeb(l, new MigrationLedger(Embedded.Migrations.Skip(1).ToList()));
            await using var _ = h;
            var session = await CodeSession(h, log);
            var v = await Status(h, null, session);
            Check(Str(v, "reason") == "ledger-mismatch" && Str(v, "blocked") == "cli-only" && !v.GetProperty("runnable").GetBoolean(), "CodeLedgerMismatch：コードのセッションは cli-only");
            Check(Str(await Status(h, Cookie(l, "web-admin"), session), "blocked") == "auth-unsafe", "両方の Cookie：どちらも止まるときは管理者の Cookie の理由");
            Check(await Post(h, null, RunBody(Op(), digest, word), await Csrf(h, null, session), session) is { Status: 409, Code: "blocked" } && PreMigrates(l).Length == 0, "CodeLedgerMismatch：実行は 409 blocked");
        }
        {
            // 台帳の不一致が別の理由（前回の失敗）に隠れても、認証の表を確かめられないのでコードでも実行できない。
            var l = New("code-mismatch-failed"); AddWebUsers(l);
            WriteStatus(l, "failed");
            var (h, log) = await StartCodeWeb(l, new MigrationLedger(Embedded.Migrations.Skip(1).ToList()));
            await using var _ = h;
            var session = await CodeSession(h, log);
            var v = await Status(h, null, session);
            Check(Str(v, "reason") == "previous-failed" && Str(v, "blocked") == "auth-unsafe" && !v.GetProperty("runnable").GetBoolean(), "CodeLedgerMismatch：台帳の不一致が隠れた場合も実行不可");
            var adminView = await Status(h, Cookie(l, "web-admin"));
            Check(Str(adminView, "blocked") == "auth-unsafe" && !adminView.GetProperty("codeEntry").GetBoolean(), "CodeEntry：コードでも越えられないときは入力を案内しない");
        }
        // 状態を読めない・作業領域の残りは、中断した適用を隠しうるので、コードのセッションは CLI だけ。管理者の Cookie は従来どおり。
        foreach (var reason in new[] { "status-unreadable", "staging-present" }) {
            var l = New("code-" + reason); AddWebUsers(l);
            if (reason == "status-unreadable") File.WriteAllText(Path.Combine(l.Data, MigrationApplier.StatusFileName), "{bad");
            else Directory.CreateDirectory(Path.Combine(l.Data, MigrationApplier.WorkPrefix + new string('0', 32)), Dir700);
            var (h, log) = await StartCodeWeb(l);
            await using var _ = h;
            var a = await Status(h, Cookie(l, "web-admin"));
            Check(Str(a, "reason") == reason && Str(a, "blocked") == "" && a.GetProperty("runnable").GetBoolean(), reason + "：管理者 Cookie の経路は従来どおり実行できる");
            var session = await CodeSession(h, log);
            var v = await Status(h, null, session);
            Check(Str(v, "reason") == reason && Str(v, "blocked") == "cli-only" && !v.GetProperty("runnable").GetBoolean(), reason + "：コードのセッションは cli-only");
            Check(await Post(h, null, RunBody(Op(), digest, word), await Csrf(h, null, session), session) is { Status: 409, Code: "blocked" } && PreMigrates(l).Length == 0, reason + "：コードの実行は 409 blocked");
        }
        {
            var l = New("code-refused", full: true); AddWebUsers(l);
            Exec(l.Db, "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('29991231000000_SyntheticFuture', '10.0.0');");
            var (h, log) = await StartCodeWeb(l);
            await using var _ = h;
            var session = await CodeSession(h, log);
            var v = await Status(h, null, session);
            Check(Str(v, "state") == "refused" && Str(v, "reason") == "downgrade" && Str(v, "blocked") == "refused" && !v.GetProperty("runnable").GetBoolean(), "CodeRefused：拒否はコードでも実行不可");
        }

        // 4. コードの経路を無効にした配置（SEM_SETUP_WEB=disabled）。
        {
            var l = New("code-disabled"); AddWebUsers(l);
            var log = new CodeLog();
            var unsafeLedger = new MigrationLedger(Embedded.Migrations.Select((m, i) => i == Embedded.Migrations.Count - 1 ? m with { AuthSafe = false } : m).ToList());
            await using var h = await StartWeb(WebStartup(l, unsafeLedger, err: log.Writer), Cookie(l, "web-admin"), code: false, log.Writer);
            await Task.Delay(300);
            foreach (var path in new[] { "/", CodeScript })
                Check(await h.Send(HttpMethod.Get, path) is { Status: 503 } off && off.Body == MaintenanceHost.Page, "CodePageGenericWhenOff：コード無効は汎用画面");
            var adminView = await Status(h, Cookie(l, "web-admin"));
            Check(Str(adminView, "blocked") == "auth-unsafe" && !adminView.GetProperty("codeEntry").GetBoolean(), "CodeDisabled：コードの入力を案内しない");
            Check(!log.Lines.Any(x => x.Contains("SEM_MAINTENANCE_CODE")), "CodeDisabled：コードの行を出さない");
            Check((await PostCode(h, CodeBody(WrongCode))).Status == 404, "CodeDisabled：コードの受付は 404");
            Check((await PostCode(h, "{}", path: MaintenanceAdmin.RenewCodeRoute)).Status == 404, "CodeDisabled：再発行は 404");
            Check(!log.Lines.Any(x => x.Contains("SEM_MAINTENANCE_CODE")), "CodeDisabled：要求の後もコードの行なし");
        }

        // 5. 製品の鍵が読めない：Cookie を守れないので、コードを消費せず 503。
        {
            var l = New("code-nokeys"); AddWebUsers(l);
            foreach (var key in Directory.GetFiles(l.Keys)) File.Delete(key);
            var log = new CodeLog();
            await using var h = await LaunchWeb(WebStartup(l, err: log.Writer), code: true, log.Writer);
            var code = await log.WaitCode();
            for (var n = 0; n < 2; n++)
                Check(await PostCode(h, CodeBody(code)) is { Status: 503, Body: "{\"reason\":\"maintenance\"}" }, "CodeKeysUnreadable：503 maintenance");
            Check(!log.Lines.Any(x => x.Contains("_ACCEPTED")) && !log.Lines.Any(x => x.Contains("_INVALIDATED")), "CodeKeysUnreadable：コードを消費しない");
            CodeNoLeak(h, log, l, "CodeNoLeak 鍵なし");
        }

        // 6. 再起動：前のプロセスのコードのセッションは使えない。管理者 Cookie が始めた適用の間、コードのセッションには進捗を見せない。
        {
            var l = New("code-restart"); AddWebUsers(l);
            string oldCookie, oldCode;
            {
                var (h, log) = await StartCodeWeb(l);
                await using var _ = h;
                oldCode = log.Codes[0].Code; oldCookie = await CodeSession(h, log);
                Check((await Status(h, null, oldCookie)).GetProperty("runnable").GetBoolean(), "再起動の前：コードのセッションは有効");
            }
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (h2, log2) = await StartCodeWeb(l, hook: async s => { if (s == "backup") await release.Task; });
            await using var __ = h2;
            Check(await h2.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, codeCookie: oldCookie) is { Status: 404, Body: "" }, "CodeSessionDoesNotSurviveRestart：古い Cookie は 404");
            Check(log2.Codes is [{ Generation: 1 }] && log2.Codes[0].Code != oldCode, "CodeSessionDoesNotSurviveRestart：新しい generation=1 のコード");
            var session = await CodeSession(h2, log2);
            var admin = Cookie(l, "web-admin");
            Check((await Post(h2, admin, RunBody(Op(), digest, word), await Csrf(h2, admin))).Status == 202, "管理者 Cookie の実行は 202");
            await Until(h2, admin, j => Str(j, "state") == "applying", "適用中（管理者）");
            Check(await h2.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, codeCookie: session) is { Status: 503, Body: "{\"reason\":\"maintenance\"}" }, "CodeApplyingOnlyRunner：実行していないコードのセッションは 503");
            Check((await h2.Send(HttpMethod.Get, MaintenanceAdmin.StatusRoute, admin, codeCookie: session)).Status == 200, "CodeApplyingOnlyRunner：同じブラウザーの管理者の実行は、コードの Cookie があっても進捗を読める");
            Check(BusyPage(await h2.Send(HttpMethod.Get, "/", codeCookie: session)), "Busy：実行者でないコードのセッションには、入力欄ではなく処理中の固定文");
            Check(await h2.Send(HttpMethod.Post, MaintenanceAdmin.CodeRoute, body: CodeBody(WrongCode), codeCookie: session) is { Status: 409, Code: "busy" }, "Busy：実行者でないコードのセッションの送信は 409 busy");
            release.SetResult();
            Check(await Finished(h2), "管理者の適用は従来どおり完了");
            CodeNoLeak(h2, log2, l, "CodeNoLeak 再起動");
        }
        Console.WriteLine($"保留時のWebのコード認証 {checks - start}検査: 成功（合成DB／鍵のみ・コードは出力しない）");
    }
}
