using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Runtime;

// 初回設定のWeb化 PR②（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 4.1〜4.6・5章・9章②）：一回限りのコードと検証済み限定セッションの検査。
// 前半は状態（FirstSetupGate.cs）を偽の時計で直接、後半は製品と同じ初期化待ちホスト（FirstSetupHost.cs）を in-process で起動して HTTP の面を確かめる。
// コードは製品と同じく標準エラーの SEM_SETUP_CODE 行から読み、検査の出力にはコードを出さない（照合の成否だけ）。
// 合成の一時ディレクトリ（空の配置）・合成のIP（文書用アドレス 198.51.100.0/24・203.0.113.0/24）だけを使い、実DB・鍵・volume・実メールには触れない。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static class FirstSetupCodeChecks
{
    const string Origin = "https://localhost:19882";
    const string HostHeader = "localhost:19882";
    const string SessionRoute = "/api/first-setup/check-session"; // 検査だけが足す経路（セッション必須の POST の境界を通す）
    static readonly Regex CodeLine = new("^SEM_SETUP_CODE code=(?<c>[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}) generation=(?<g>[0-9]+) expiresInMinutes=30$", RegexOptions.CultureInvariant);
    static readonly Regex Fixed = new("^(SEM_SETUP_WAITING stage=(storage|admin)|SEM_SETUP_CODE_ACCEPTED generation=[0-9]+|SEM_SETUP_CODE_INVALIDATED generation=[0-9]+ reason=(expired|attempts|session-ended))$", RegexOptions.CultureInvariant);
    static readonly UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    static readonly DateTimeOffset T0 = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    static int checks;
    static void Check(bool ok, string label) { if (!ok) throw new Exception("first-setup-code: " + label); checks++; }

    /// <summary>進められる偽の時計。</summary>
    sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        long ticks = start.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(TimeSpan d) => Interlocked.Add(ref ticks, d.Ticks);
    }

    static string[] Lines(StringWriter w) => w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    static List<(string Code, int Generation)> Codes(StringWriter w) =>
        Lines(w).Select(x => CodeLine.Match(x)).Where(m => m.Success).Select(m => (m.Groups["c"].Value, int.Parse(m.Groups["g"].Value, System.Globalization.CultureInfo.InvariantCulture))).ToList();
    static string Last(StringWriter w) => Codes(w)[^1].Code;

    public static async Task RunAsync()
    {
        checks = 0;
        Generation();
        OneTime();
        await Concurrency();
        Expiry();
        Attempts();
        Renewal();
        Sessions();
        SessionEndedNotice();
        LineName();
        await Http();
        await Untrusted();
        Console.WriteLine($"初回設定のコードと限定セッション（PR②） {checks}検査: 成功（合成のみ・コードは出力しない）");
    }

    // ---- コードの生成（形式・エントロピーの形・再生成） --------------------------------------------------------------

    static void Generation()
    {
        Check(FirstSetupGate.Alphabet.Length == 32 && FirstSetupGate.Alphabet.Distinct().Count() == 32 && !FirstSetupGate.Alphabet.Any(ch => "ILOU".Contains(ch)),
            "Crockford Base32（32字。I L O U を含まない）");
        Check(FirstSetupGate.CodeLength * 5 == 80, "16字＝80bit");
        var log = new StringWriter(); var g = new FirstSetupGate(new ManualClock(T0), log); g.Start();
        Check(Lines(log).Length == 1 && CodeLine.IsMatch(Lines(log)[0]) && Codes(log)[0].Generation == 1, "起動時に SEM_SETUP_CODE を1行だけ（XXXX-XXXX-XXXX-XXXX・generation=1・expiresInMinutes=30）");
        // 起動ごとに再生成：別のプロセス（別の状態）を多数作り、重複なし・全記号の出現・各桁の偏りがないこと（形だけの確認。統計検定ではない）。
        var codes = new List<string>();
        for (var i = 0; i < 400; i++) { var w = new StringWriter(); new FirstSetupGate(new ManualClock(T0), w).Start(); codes.Add(Last(w).Replace("-", "")); }
        Check(codes.Distinct(StringComparer.Ordinal).Count() == codes.Count, "起動ごとに別のコード（400件で重複なし）");
        var all = string.Concat(codes);
        Check(FirstSetupGate.Alphabet.All(ch => all.Contains(ch)) && all.All(ch => FirstSetupGate.Alphabet.Contains(ch)), "全32記号が現れ、それ以外の文字は無い");
        var counts = FirstSetupGate.Alphabet.Select(ch => all.Count(x => x == ch)).ToArray(); // 期待値 200
        Check(counts.Min() > 100 && counts.Max() < 320, "記号の出現に大きな偏りがない（期待値200に対し 100〜320）");
        Check(Enumerable.Range(0, FirstSetupGate.CodeLength).All(p => codes.Select(c => c[p]).Distinct().Count() >= 28), "各桁に28種以上の記号が現れる（桁ごとの固定・偏りがない）");
        // 正規化：大文字小文字・ハイフン・空白を無視し、O→0・I/L→1。
        Check(FirstSetupGate.Normalize("ab0o-1il L") == "AB001111" && FirstSetupGate.Normalize(null) == "" && FirstSetupGate.Normalize(new string('A', 65)) == "", "正規化（O→0・I/L→1・ハイフン／空白除去・上限超過は空）");
    }

    static FirstSetupGate New(out StringWriter log, out ManualClock clock)
    {
        log = new StringWriter(); clock = new ManualClock(T0);
        var g = new FirstSetupGate(clock, log); g.Start(); return g;
    }

    static string Ip(int n) => "198.51.100." + n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // ---- ログ行の名前（メンテナンスホストと共用。docs/runtime/MIGRATION-UPDATE-FLOW-REDESIGN.ja.md 4.2） -------------

    static void LineName()
    {
        var mlog = new StringWriter(); var clock = new ManualClock(T0); var mg = new FirstSetupGate(clock, mlog, "SEM_MAINTENANCE_CODE"); mg.Start();
        Check(Regex.IsMatch(Lines(mlog)[0], "^SEM_MAINTENANCE_CODE code=[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3} generation=1 expiresInMinutes=30$") && !mlog.ToString().Contains("SEM_SETUP_CODE"), "行の名前を引数にできる");
        clock.Advance(FirstSetupGate.CodeLifetime); mg.Access(null);
        Check(Lines(mlog).Contains("SEM_MAINTENANCE_CODE_INVALIDATED generation=1 reason=expired"), "失効の行も同じ名前（expired）");
        Check(mg.Renew(), "行の名前の検査：再発行");
        var code = Lines(mlog)[^1].Split("code=")[1].Split(' ')[0];
        Check(mg.Verify(code, Ip(1), out _) == FirstSetupVerify.Accepted && Lines(mlog)[^1] == "SEM_MAINTENANCE_CODE_ACCEPTED generation=2", "受理の行も同じ名前");
        clock.Advance(FirstSetupGate.SessionIdle); mg.Access(null);
        Check(Lines(mlog)[^1] == "SEM_MAINTENANCE_CODE_INVALIDATED generation=2 reason=session-ended" && !mlog.ToString().Contains("SEM_SETUP_CODE"), "失効の行も同じ名前（session-ended）");
        foreach (var bad in new[] { "bad name", "SEM_", "SEM_X\n", "OTHER_CODE", "SEM_code" }) {
            var threw = false; try { new FirstSetupGate(new ManualClock(T0), new StringWriter(), bad); } catch (ArgumentException) { threw = true; }
            Check(threw, "形式外の行の名前は拒否");
        }
    }

    // ---- 一回限り・照合 ----------------------------------------------------------------------------------------------

    static void OneTime()
    {
        {
            var g = New(out var log, out _); var code = Last(log);
            Check(g.Access(null) == FirstSetupAccess.Code, "セッション前は code");
            Check(g.Verify("0000-0000-0000-0000", Ip(1), out var none) == FirstSetupVerify.Invalid && none is null, "誤りコードは Invalid（セッションなし）");
            Check(g.Verify(code, Ip(1), out var s) == FirstSetupVerify.Accepted && s is { Length: 43 }, "正しいコードで Accepted（256bit のセッション値）");
            Check(Lines(log)[^1] == "SEM_SETUP_CODE_ACCEPTED generation=1", "受理で SEM_SETUP_CODE_ACCEPTED generation=1");
            Check(g.Verify(code, Ip(2), out var again) == FirstSetupVerify.Invalid && again is null, "一回限り：同じコードの2回目は Invalid（使用済みを区別しない）");
            // 改変は先頭の字で行う（末尾の字は Base64 の余りビットを含み、A↔B の差が復号結果に現れないことがあるため）。
            Check(g.Access(s) == FirstSetupAccess.Verified && g.Access(null) == FirstSetupAccess.BusyElsewhere && g.Access((s![0] == 'A' ? "B" : "A") + s[1..]) == FirstSetupAccess.BusyElsewhere,
                "セッションは1つ：持つ要求だけ Verified、他（なし・改変）は busy-elsewhere");
            Check(!g.Renew() && Codes(log).Count == 1, "セッションが有効な間は新しいコードを発行しない");
            for (var i = 0; i < 12; i++) Check(g.Verify("WRONG", Ip(3), out _) == FirstSetupVerify.Invalid, "有効なコードが無い間の失敗は数えない（429 にならない）");
        }
        // 読み違いの正規化で受理（小文字・ハイフンなし・空白・O／I／L）。一回限りなので別の状態で確かめる。
        foreach (var (label, variant) in new (string, Func<string, string>)[] {
            ("小文字", c => c.ToLowerInvariant()), ("ハイフンなし", c => c.Replace("-", "")), ("空白区切り", c => c.Replace("-", " ")),
            ("0→O・1→I／L", c => c.Replace('0', 'O').Replace("1", "l")),
        }) {
            var g = New(out var log, out _);
            Check(g.Verify(variant(Last(log)), Ip(4), out _) == FirstSetupVerify.Accepted, "正規化して受理（" + label + "）");
        }
        {
            // 形式の誤り（長さ・記号・null）は誤りと同じ結果。
            var g = New(out var log, out _); var code = Last(log);
            var n = 50;
            foreach (var bad in new string?[] { null, "", code + "0", code[..^1], code.Replace(code[0], '!'), new string('A', 200) })
                Check(g.Verify(bad, Ip(n++), out _) == FirstSetupVerify.Invalid, "形式の誤りも Invalid（同じ経路）");
        }
    }

    static async Task Concurrency()
    {
        // 同時に正しいコード8件で成功は1件だけ。
        for (var round = 0; round < 5; round++) {
            var g = New(out var log, out _); var code = Last(log);
            using var start = new Barrier(8);
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => { start.SignalAndWait(); return g.Verify(code, Ip(10 + i), out _); })));
            Check(results.Count(r => r == FirstSetupVerify.Accepted) == 1 && results.Count(r => r == FirstSetupVerify.Invalid) == 7, "同時に正しいコード8件で成功1件（他は invalid-code）");
            Check(Lines(log).Count(x => x.StartsWith("SEM_SETUP_CODE_ACCEPTED", StringComparison.Ordinal)) == 1, "受理の行も1回だけ");
        }
    }

    // ---- 期限（偽の時計） ------------------------------------------------------------------------------------------

    static void Expiry()
    {
        {
            var g = New(out var log, out var clock); var code = Last(log);
            clock.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1));
            Check(g.Verify(code, Ip(20), out _) == FirstSetupVerify.Accepted, "期限の直前（29分59秒）は受理");
        }
        {
            var g = New(out var log, out var clock); var code = Last(log);
            clock.Advance(TimeSpan.FromMinutes(30));
            Check(g.Verify(code, Ip(21), out _) == FirstSetupVerify.Invalid, "30分で失効（正しいコードも Invalid）");
            Check(Lines(log).Count(x => x == "SEM_SETUP_CODE_INVALIDATED generation=1 reason=expired") == 1, "失効を SEM_SETUP_CODE_INVALIDATED reason=expired で1回だけ記録");
            Check(g.Renew() && Codes(log).Count == 2 && Codes(log)[1].Generation == 2 && Codes(log)[1].Code != code, "期限後の再発行で次の世代（generation=2・別のコード）");
            var next = Codes(log)[1].Code;
            Check(g.Verify(code, Ip(21), out _) == FirstSetupVerify.Invalid, "旧世代のコードは使えない");
            Check(g.Verify(next, Ip(21), out _) == FirstSetupVerify.Accepted, "新しい世代のコードは使える");
        }
    }

    // ---- 試行制限（IP別・全体） ---------------------------------------------------------------------------------------

    static void Attempts()
    {
        {
            var g = New(out var log, out var clock); var code = Last(log);
            for (var i = 0; i < FirstSetupGate.PerIpFailureLimit; i++) Check(g.Verify("WRONG-" + i, Ip(30), out _) == FirstSetupVerify.Invalid, "IP別：5回までは invalid-code");
            Check(g.Verify(code, Ip(30), out _) == FirstSetupVerify.RateLimited, "IP別：15分で5回を超えると正しいコードでも rate-limited");
            clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
            Check(g.Verify(code, Ip(30), out _) == FirstSetupVerify.RateLimited, "IP別：15分の窓の間は続く");
            Check(g.Verify("WRONG", Ip(31), out _) == FirstSetupVerify.Invalid, "IP別：他のIPは制限されない");
            clock.Advance(TimeSpan.FromSeconds(1));
            Check(g.Verify(code, Ip(30), out _) == FirstSetupVerify.Accepted, "IP別：15分後は再び照合できる");
        }
        {
            var g = New(out var log, out _); var code = Last(log);
            for (var i = 0; i < FirstSetupGate.GenerationFailureLimit - 1; i++) g.Verify("WRONG", Ip(100 + i), out _);
            Check(g.Verify(code, Ip(200), out _) == FirstSetupVerify.Accepted, "全体：49回の失敗の後も正しいコードは通る");
        }
        {
            var g = New(out var log, out _); var code = Last(log);
            for (var i = 0; i < FirstSetupGate.GenerationFailureLimit; i++) g.Verify("WRONG", Ip(100 + i), out _);
            Check(Lines(log)[^1] == "SEM_SETUP_CODE_INVALIDATED generation=1 reason=attempts", "全体：1世代50回で世代を失効（reason=attempts）");
            Check(g.Verify(code, Ip(201), out _) == FirstSetupVerify.Invalid, "全体：失効した世代の正しいコードは Invalid");
            Check(Lines(log).Count(x => x.Contains("INVALIDATED", StringComparison.Ordinal)) == 1, "失効の行は1回だけ");
        }
    }

    // ---- 再発行の上限（1分1回・1プロセス20回） -------------------------------------------------------------------------

    static void Renewal()
    {
        var g = New(out var log, out var clock);
        Check(!g.Renew(), "有効なコードがある間は再発行しない（他人の押下で正規のコードを無効にしない）");
        var ip = 1000;
        void Burn() { for (var i = 0; i < FirstSetupGate.GenerationFailureLimit; i++) g.Verify("WRONG", "client-" + (ip++).ToString(System.Globalization.CultureInfo.InvariantCulture), out _); }
        Burn();
        Check(!g.Renew(), "1分以内の再発行は抑止");
        clock.Advance(TimeSpan.FromMinutes(1));
        Check(g.Renew() && Codes(log).Count == 2, "1分後に再発行（世代2）");
        while (Codes(log).Count < FirstSetupGate.IssueLimit) { Burn(); clock.Advance(TimeSpan.FromMinutes(1)); Check(g.Renew(), "再発行（20回まで）"); }
        Burn(); clock.Advance(TimeSpan.FromMinutes(10));
        Check(!g.Renew() && Codes(log).Count == 20 && Codes(log).Select(c => c.Code).Distinct().Count() == 20, "1プロセス20回（起動時を含む）を超える発行は抑止（以後は再起動が必要）");
        Check(Codes(log).Select(c => c.Generation).SequenceEqual(Enumerable.Range(1, 20)), "世代番号は1から連番");
    }

    // ---- 限定セッションの期限 ------------------------------------------------------------------------------------------

    static void Sessions()
    {
        {
            var g = New(out var log, out var clock);
            g.Verify(Last(log), Ip(40), out var s);
            clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
            Check(g.Access(s) == FirstSetupAccess.Verified, "無操作15分の直前は有効（操作で延長）");
            clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
            Check(g.Access(s) == FirstSetupAccess.Verified, "操作のたびに無操作の期限を延長");
            clock.Advance(TimeSpan.FromMinutes(15));
            Check(g.Access(s) == FirstSetupAccess.Code && Lines(log)[^1] == "SEM_SETUP_CODE_INVALIDATED generation=1 reason=session-ended", "無操作15分で終了（code に戻る・reason=session-ended）");
            Check(g.Renew() && Codes(log).Count == 2, "セッション終了後は再発行できる");
        }
        {
            var g = New(out var log, out var clock);
            g.Verify(Last(log), Ip(41), out var s);
            for (var i = 0; i < 5; i++) { clock.Advance(TimeSpan.FromMinutes(10)); Check(g.Access(s) == FirstSetupAccess.Verified, "発行から60分未満は有効"); }
            clock.Advance(TimeSpan.FromMinutes(10));
            Check(g.Access(s) == FirstSetupAccess.Code, "発行から60分で終了（操作していても延長しない）");
        }
    }

    // ---- 限定セッションの終了の通知（初回設定のメール先行：③の保持内容を捨てる） --------------------------------------

    static void SessionEndedNotice()
    {
        var g = New(out var log, out var clock);
        var ended = 0; g.SessionEnded = () => ended++;
        g.Verify(Last(log), Ip(42), out var s);
        clock.Advance(FirstSetupGate.SessionIdle); g.Access(s);
        Check(ended == 1, "無操作で終わったら SessionEnded を1回");
        clock.Advance(TimeSpan.FromMinutes(1));
        Check(g.Renew() && ended == 1, "終了の通知の後は再発行できる（通知は増えない）");
        g.Verify(Last(log), Ip(42), out s);
        for (var i = 0; i < 6; i++) { clock.Advance(TimeSpan.FromMinutes(10)); g.Access(s); }
        Check(ended == 2, "絶対期限でも1回");
        g.Access(null); g.Access(s); Check(ended == 2, "終わった後の読取では呼ばない");
        // 期限に気付くのが発行・照合でも通知する。
        foreach (var path in new Action<FirstSetupGate>[] { x => x.Renew(), x => x.Verify("WRONG", Ip(43), out _) }) {
            var h = New(out var hlog, out var hclock); var n = 0; h.SessionEnded = () => n++;
            h.Verify(Last(hlog), Ip(42), out _); hclock.Advance(FirstSetupGate.SessionAbsolute); path(h);
            Check(n == 1, "Renew・Verify が期限に気付いた場合も1回");
        }
    }

    // ---- HTTP（製品と同じ初期化待ちホスト） --------------------------------------------------------------------------------

    sealed record Resp(int Status, string Body, string[] SetCookies);

    sealed class Client(int port) : IDisposable
    {
        readonly HttpClient http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        public readonly List<string> Seen = [];

        public async Task<Resp> Send(HttpMethod method, string path, string? body = null, string ip = "198.51.100.200", string? cookie = null, string? csrf = null,
            bool https = true, string host = HostHeader, string? origin = Origin, string contentType = "application/json", string? encoding = null)
        {
            using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{port}{path}");
            request.Headers.Host = host;
            if (https) request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", ip);
            if (origin is not null && method == HttpMethod.Post) request.Headers.Add("Origin", origin);
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
            if (body is not null) {
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
                request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                if (encoding is not null) request.Content.Headers.ContentEncoding.Add(encoding);
            }
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            var cookies = response.Headers.TryGetValues("Set-Cookie", out var v) ? v.ToArray() : [];
            Seen.Add(text);
            Seen.AddRange(response.Headers.Where(h => h.Key != "Set-Cookie").SelectMany(h => h.Value));
            return new((int)response.StatusCode, text, cookies);
        }

        public void Dispose() => http.Dispose();
    }

    sealed class Run : IAsyncDisposable
    {
        public readonly CancellationTokenSource Stop = new();
        public Task<bool> Task = System.Threading.Tasks.Task.FromResult(false);
        public readonly StringWriter Err = new();
        public Client Http = null!;
        public string Root = "";
        public async ValueTask DisposeAsync()
        {
            Stop.Cancel();
            try { await Task.WaitAsync(TimeSpan.FromSeconds(60)); } catch (Exception) { }
            Http.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(Root, true); } catch (Exception) { }
        }
    }

    static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    // 空きportを調べてから起動するため、並列実行の別プロセスが先に同じportを使うと、起動が拒否されて終わる（接続の競合）。

    // 起動の拒否（SEM_PRODUCT_STARTUP_REJECTED）で、まだ初期化待ちに入る前に終わったときだけ、新しいportで最大3回までやり直す。配置の誤りなら毎回同じく失敗する。

    static async Task<Run> Start(TimeProvider clock, IPAddress[] trusted)

    {

        for (var attempt = 1; ; attempt++)

        {

            try { return await StartOnce(clock, trusted); }

            catch (Exception e) when (attempt < 3 && e.Message.Contains("初期化待ちホストが終了しました", StringComparison.Ordinal) && e.Message.Contains("SEM_PRODUCT_STARTUP_REJECTED", StringComparison.Ordinal)) { await Task.Delay(200); }

        }

    }


    static async Task<Run> StartOnce(TimeProvider clock, IPAddress[] trusted)
    {
        var root = Path.Combine(Path.GetTempPath(), "sem-first-setup-code-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root, Dir700);
        var data = Path.Combine(root, "data");
        var product = new ProductSettings(Path.Combine(data, "sem.sqlite"), Path.Combine(root, "backup"), new AuthenticationSettings(Origin, Path.Combine(data, "keys"), trusted));
        var startup = new FirstSetupStartup(product, false, clock) { InitHooks = new StorageInitHooks(TreatAsRoot: false) };
        var port = FreePort();
        var r = new Run { Root = root, Http = new Client(port) };
        var err = TextWriter.Synchronized(r.Err);
        r.Task = System.Threading.Tasks.Task.Run(() => FirstSetupHost.RunStartupAsync(["--urls", $"http://127.0.0.1:{port}"], startup, () => startup.PlanBeforeMigrationAsync(),
            p => new { schema = 1, probe = p }, err, r.Stop.Token, (app, boundary) => app.MapPost(SessionRoute, async (HttpContext c) => {
                if (await boundary(c, ["operationId"]) is null) return;
                c.Response.StatusCode = StatusCodes.Status204NoContent;
            })));
        for (var n = 0; n < 200; n++) {
            if (r.Task.IsCompleted) throw new Exception("first-setup-code: 初期化待ちホストが終了しました（" + HostExitDiagnostics.Describe(r.Task, r.Err) + "）");
            if (r.Err.ToString().Contains("SEM_SETUP_CODE code=", StringComparison.Ordinal)) return r;
            await System.Threading.Tasks.Task.Delay(50);
        }
        throw new Exception("first-setup-code: 初期化待ちホストが起動しません");
    }

    static string Stage(Resp r) => JsonDocument.Parse(r.Body).RootElement.GetProperty("stage").GetString()!;
    static string Value(string setCookie) => setCookie.Split(';')[0];

    static async Task Http()
    {
        var clock = new ManualClock(T0);
        await using var r = await Start(clock, [IPAddress.Loopback]);
        var h = r.Http;
        Check(Lines(r.Err)[0] == "SEM_SETUP_WAITING stage=storage" && Codes(r.Err).Count == 1, "ホスト：待機の行の後に SEM_SETUP_CODE を1行");
        var code = Last(r.Err);
        Check(Stage(await h.Send(HttpMethod.Get, FirstSetupHost.StateRoute)) == "code", "state：セッション前は code");

        // 境界（設計 4.6）：照合に届かない拒否は失敗として数えない。
        Check((await h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"x\"}", https: false)).Status == 404, "code：平文HTTP（信頼プロキシの https なし）は 404");
        Check((await h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"x\"}", host: "evil.invalid")).Status == 404, "code：公開Originでない Host は 404");
        foreach (var (label, resp, status, word) in new (string, Task<Resp>, int, string)[] {
            ("Origin 不一致", h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"x\"}", origin: "https://evil.invalid"), 403, "origin"),
            ("Origin なし", h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"x\"}", origin: null), 403, "origin"),
            ("Origin の大文字違い", h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"x\"}", origin: Origin.ToUpperInvariant()), 403, "origin"),
            ("フォーム送信", h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "code=x", contentType: "application/x-www-form-urlencoded"), 415, "input"),
            ("text/plain", h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"x\"}", contentType: "text/plain"), 415, "input"),
            ("圧縮", h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"x\"}", encoding: "gzip"), 415, "input"),
            ("本文1KiB超", h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"" + new string('A', 1100) + "\"}"), 413, "input"),
            ("未知の項目", h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"x\",\"extra\":\"y\"}"), 400, "input"),
            ("重複項目", h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"x\",\"code\":\"y\"}"), 400, "input"),
            ("文字列でない", h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":123}"), 400, "input"),
            ("クエリつき", h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute + "?x=1", "{\"code\":\"x\"}"), 400, "input"),
        }) {
            var x = await resp;
            Check(x.Status == status && x.Body == "{\"code\":\"" + word + "\"}", "code の境界：" + label + " は " + status + " " + word);
        }

        // 試行制限（信頼プロキシ1段の X-Forwarded-For で IP を区別）。
        for (var i = 0; i < 5; i++) {
            var x = await h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"0000-0000-0000-000" + i + "\"}", ip: "198.51.100.7");
            Check(x.Status == 400 && x.Body == "{\"code\":\"invalid-code\"}" && x.SetCookies.Length == 0, "誤りコードは 400 invalid-code（Cookie なし・残り回数なし）");
        }
        var limited = await h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"" + code + "\"}", ip: "198.51.100.7");
        Check(limited.Status == 429 && limited.Body == "{\"code\":\"rate-limited\"}" && limited.SetCookies.Length == 0, "IP別の上限を超えると正しいコードでも 429 rate-limited");
        var spoof = await h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"0000\"}", ip: "198.51.100.8, 198.51.100.7");
        Check(spoof.Status == 429, "X-Forwarded-For は1段だけ：末尾（信頼プロキシが付けた接続元）で区別し、先頭に足した詐称では制限を逃れられない");
        Check((await h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"0000\"}", ip: "198.51.100.9")).Status == 400, "他のIPは制限されない");

        // 再発行：有効なコードがある間は抑止（応答は常に 202 で区別しない）。
        var renew = await h.Send(HttpMethod.Post, FirstSetupHost.RenewRoute, "{}");
        Check(renew.Status == 202 && renew.Body == "" && Codes(r.Err).Count == 1, "renew：常に 202（有効なコードがある間は発行しない）");
        Check((await h.Send(HttpMethod.Post, FirstSetupHost.RenewRoute, "{\"x\":\"1\"}")).Status == 400, "renew：本文は {} だけ");
        Check((await h.Send(HttpMethod.Post, FirstSetupHost.RenewRoute, "{}", origin: "https://evil.invalid")).Status == 403, "renew：Origin 不一致は 403");

        // 同時に正しいコード8件：成功（204＋Cookie）は1件だけ。
        var tries = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"" + code.ToLowerInvariant() + "\"}", ip: "203.0.113." + (10 + i))));
        Check(tries.Count(x => x.Status == 204) == 1 && tries.Count(x => x.Status == 400 && x.Body == "{\"code\":\"invalid-code\"}") == 7, "HTTP：同時に正しいコード8件で 204 は1件、他は 400 invalid-code");
        var ok = tries.Single(x => x.Status == 204);
        var set = ok.SetCookies.Single(c => c.StartsWith(FirstSetupHost.SessionCookie + "=", StringComparison.Ordinal)).ToLowerInvariant();
        Check(ok.Body == "" && set.Contains("; path=/") && set.Contains("; secure") && set.Contains("; samesite=strict") && set.Contains("; httponly") && !set.Contains("expires") && !set.Contains("max-age") && !set.Contains("domain"),
            "限定セッションの Cookie：__Host-・Secure・HttpOnly・SameSite=Strict・Path=/・非永続");
        var session = Value(ok.SetCookies.Single(c => c.StartsWith(FirstSetupHost.SessionCookie + "=", StringComparison.Ordinal)));
        Check(Lines(r.Err)[^1] == "SEM_SETUP_CODE_ACCEPTED generation=1", "受理で SEM_SETUP_CODE_ACCEPTED");
        Check((await h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"" + code + "\"}", ip: "203.0.113.50")).Status == 400, "一回限り：受理後の同じコードは 400");

        // state：セッションの有無を段階語で返す。
        Check(Stage(await h.Send(HttpMethod.Get, FirstSetupHost.StateRoute, cookie: session)) == "storage", "state：この要求のセッションが有効なら段階語（storage）");
        Check(Stage(await h.Send(HttpMethod.Get, FirstSetupHost.StateRoute)) == "busy-elsewhere", "state：セッションなしは busy-elsewhere（別のブラウザーで初期設定中）");
        var tampered = session[..^2] + (session[^2] == 'A' ? "B" : "A") + session[^1];
        Check(Stage(await h.Send(HttpMethod.Get, FirstSetupHost.StateRoute, cookie: tampered)) == "busy-elsewhere", "state：改変した Cookie は無効（一時鍵で保護）");
        Check((await h.Send(HttpMethod.Get, "/health/ready", https: false)).Body.Contains(FirstSetupStartup.Pending, StringComparison.Ordinal), "検証済みでも /health/ready は setup-pending");

        // CSRF（セッション必須・セッションに束縛）。
        var noSession = await h.Send(HttpMethod.Get, FirstSetupHost.CsrfRoute);
        Check(noSession.Status == 403 && noSession.Body == "{\"code\":\"session\"}", "csrf：セッションなしは 403 session");
        Check((await h.Send(HttpMethod.Get, FirstSetupHost.CsrfRoute, cookie: session, https: false)).Status == 404, "csrf：平文HTTPは 404");
        var csrf = await h.Send(HttpMethod.Get, FirstSetupHost.CsrfRoute, cookie: session);
        var token = JsonDocument.Parse(csrf.Body).RootElement.GetProperty("token").GetString()!;
        var csrfSet = csrf.SetCookies.Single(c => c.StartsWith(FirstSetupHost.CsrfCookie + "=", StringComparison.Ordinal));
        Check(csrf.Status == 200 && token.Length > 20 && csrfSet.ToLowerInvariant().Contains("samesite=strict") && csrfSet.ToLowerInvariant().Contains("secure") && csrfSet.ToLowerInvariant().Contains("httponly"),
            "csrf：トークンと CSRF Cookie（Secure・HttpOnly・SameSite=Strict）");
        var both = session + "; " + Value(csrfSet);
        var body = "{\"operationId\":\"" + new string('a', 32) + "\"}";
        foreach (var (label, resp, status, word) in new (string, Task<Resp>, int, string)[] {
            ("セッションなし", h.Send(HttpMethod.Post, SessionRoute, body, cookie: Value(csrfSet), csrf: token), 403, "session"),
            ("X-CSRF-TOKEN なし", h.Send(HttpMethod.Post, SessionRoute, body, cookie: both), 400, "csrf"),
            ("CSRF Cookie なし", h.Send(HttpMethod.Post, SessionRoute, body, cookie: session, csrf: token), 400, "csrf"),
            // 改変は先頭の1文字を必ず別の文字へ替える（末尾を固定文字で替えると、たまたま同じ値・同じ復号結果になって有効なまま通り、まれに落ちる）。
            ("トークン改変", h.Send(HttpMethod.Post, SessionRoute, body, cookie: both, csrf: (token[0] == 'A' ? 'B' : 'A') + token[1..]), 400, "csrf"),
            ("Origin 不一致", h.Send(HttpMethod.Post, SessionRoute, body, cookie: both, csrf: token, origin: "https://evil.invalid"), 403, "origin"),
            ("JSON でない", h.Send(HttpMethod.Post, SessionRoute, body, cookie: both, csrf: token, contentType: "text/plain"), 415, "input"),
            ("未知の項目", h.Send(HttpMethod.Post, SessionRoute, "{\"operationId\":\"a\",\"x\":\"y\"}", cookie: both, csrf: token), 400, "input"),
        }) {
            var x = await resp;
            Check(x.Status == status && x.Body == "{\"code\":\"" + word + "\"}", "セッション必須の POST：" + label + " は " + status + " " + word);
        }
        Check((await h.Send(HttpMethod.Post, SessionRoute, body, cookie: both, csrf: token)).Status == 204, "セッション必須の POST：セッション＋CSRF＋JSON で通る");

        // 期限：無操作15分でセッションが終わり、code に戻る。再発行で次の世代、旧セッションの CSRF は新しいセッションで使えない。
        clock.Advance(TimeSpan.FromMinutes(15));
        Check(Stage(await h.Send(HttpMethod.Get, FirstSetupHost.StateRoute, cookie: session)) == "code" && Lines(r.Err)[^1] == "SEM_SETUP_CODE_INVALIDATED generation=1 reason=session-ended",
            "無操作15分で限定セッションが終わる（code・reason=session-ended）");
        Check((await h.Send(HttpMethod.Post, SessionRoute, body, cookie: both, csrf: token)).Status == 403, "終わったセッションでは操作できない");
        Check((await h.Send(HttpMethod.Post, FirstSetupHost.RenewRoute, "{}")).Status == 202 && Codes(r.Err) is [_, (var next, 2)] && next != code, "セッション終了後の renew で generation=2");
        var ok2 = await h.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"" + Last(r.Err) + "\"}", ip: "203.0.113.60");
        var session2 = Value(ok2.SetCookies.Single(c => c.StartsWith(FirstSetupHost.SessionCookie + "=", StringComparison.Ordinal)));
        Check(ok2.Status == 204 && session2 != session, "新しい世代のコードで新しいセッション");
        var mixed = await h.Send(HttpMethod.Post, SessionRoute, body, cookie: session2 + "; " + Value(csrfSet), csrf: token);
        Check(mixed.Status == 400 && mixed.Body == "{\"code\":\"csrf\"}", "CSRF トークンはセッションに束縛（旧セッションのトークンは 400 csrf）");

        // 漏えい：ログはコードの行以外は固定語だけ。応答・ログ（コード行を除く）にコード・IP・セッション・CSRF・パスが無い。
        var lines = Lines(r.Err);
        Check(lines.All(x => CodeLine.IsMatch(x) || Fixed.IsMatch(x)), "ログは固定語の行だけ");
        var codes = Codes(r.Err).Select(c => c.Code).ToArray();
        var secrets = codes.Concat(codes.Select(c => c.Replace("-", ""))).Concat(codes.Select(c => c.ToLowerInvariant()))
            .Concat([session.Split('=', 2)[1], session2.Split('=', 2)[1], Value(csrfSet).Split('=', 2)[1]]).ToArray();
        var rest = string.Join("\n", lines.Where(x => !CodeLine.IsMatch(x)));
        Check(secrets.All(s => !rest.Contains(s, StringComparison.Ordinal)) && !rest.Contains("198.51.100.", StringComparison.Ordinal) && !rest.Contains("203.0.113.", StringComparison.Ordinal),
            "ログ（コード行を除く）にコード・セッション・CSRF・IPが無い");
        var seen = string.Join("\n", h.Seen.Where(x => x != csrf.Body));
        Check(secrets.All(s => !seen.Contains(s, StringComparison.Ordinal)) && !seen.Contains("198.51.100.", StringComparison.Ordinal) && !seen.Contains(r.Root, StringComparison.Ordinal) && !seen.Contains("Exception", StringComparison.Ordinal),
            "応答（本文・Set-Cookie 以外のヘッダー）にコード・セッション・IP・パス・例外本文が無い");
    }

    // 信頼プロキシでない接続元の X-Forwarded-* は使わない（HTTPS とみなさず 404。IP も接続元）。
    static async Task Untrusted()
    {
        await using var r = await Start(new ManualClock(T0), [IPAddress.Parse("192.0.2.1")]);
        Check((await r.Http.Send(HttpMethod.Get, FirstSetupHost.StateRoute)).Status == 404, "信頼プロキシ以外の X-Forwarded-Proto は無視（state 404）");
        Check((await r.Http.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"" + Last(r.Err) + "\"}")).Status == 404 && !r.Err.ToString().Contains("ACCEPTED", StringComparison.Ordinal),
            "信頼プロキシ以外からはコードを照合しない（404）");
    }
}
