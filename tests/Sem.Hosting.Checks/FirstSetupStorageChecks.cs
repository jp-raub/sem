using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Runtime;

// 初回設定のWeb化 PR③（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.2③・3.3・4.4・9章③）：初期化待ちホストからの「DB・鍵の作成」の検査。
// 製品と同じ初期化待ちホスト（FirstSetupHost.cs・FirstSetupGate.cs・FirstSetupStorage.cs を同じソースでコンパイル）を in-process で起動し、
// 起動ログの SEM_SETUP_CODE 行から読んだコードで限定セッションを得て（検査の出力にはコードを出さない）、POST /api/first-setup/storage を確かめる。
// 失敗は既存の StorageInitHooks（各段階の直後の失敗注入）と、lease を手放した直後の口（割り込んだ CLI の模擬）で起こす。
// 合成の一時ディレクトリ（番兵入りのパス）・合成のIP（文書用アドレス）だけを使い、実DB・鍵・volume・実メールには触れない。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static class FirstSetupStorageChecks
{
    const string Sentinel = "SENTINEL-fs3k7p"; // パスへ混ぜ、出力・応答へ漏れないことを確かめる番兵
    const string Origin = "https://localhost:19883";
    const string HostHeader = "localhost:19883";
    static readonly Regex CodeLine = new("^SEM_SETUP_CODE code=(?<c>[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}) generation=[0-9]+ expiresInMinutes=30$", RegexOptions.CultureInvariant);
    // ログの行は固定語だけ（コードの行を除く）。PR③で SEM_SETUP_STORAGE の行が加わる。
    static readonly Regex Fixed = new("^(SEM_SETUP_WAITING stage=(storage|admin)|SEM_SETUP_CODE_ACCEPTED generation=[0-9]+|SEM_SETUP_CODE_INVALIDATED generation=[0-9]+ reason=(expired|attempts|session-ended)" +
        "|SEM_SETUP_STORAGE result=initialized migrations=[0-9]+ snapshot=[A-Za-z0-9-]+|SEM_SETUP_STORAGE result=failed stage=[a-z-]+ rollback=(complete|incomplete)" +
        "|SEM_SETUP_STORAGE result=partial( verify=failed)?( cleanup=incomplete)?|SEM_SETUP_STORAGE result=rejected reason=[a-z-]+" +
        "|SEM_SETUP_UNAVAILABLE reason=[a-z-]+|SEM_PRODUCT_STARTUP_REJECTED)$", RegexOptions.CultureInvariant);
    static readonly UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    static int checks;
    static string root = "";
    static readonly List<string> AllOutput = []; // 全ての応答本文・ログ（漏えいの検査用）
    static void Check(bool ok, string label) { if (!ok) throw new Exception("first-setup-storage: " + label); checks++; }

    public static async Task RunAsync()
    {
        checks = 0; AllOutput.Clear();
        root = Path.Combine(Path.GetTempPath(), "sem-first-setup-storage-" + Sentinel + "-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root, Dir700);
        var exitCode = Environment.ExitCode;
        try {
            await Success();
            await Boundary();
            await Precondition();
            await RetryAfterRollback();
            await RetryLimit();
            await RollbackIncomplete();
            await AfterCommit();
            await Concurrency();
            await InterruptingCli();
            await AlreadyInitialized();
            await StageB();
            NoLeak();
        } finally {
            Environment.ExitCode = exitCode; // 拒否の経路が立てた終了コードを検査の結果へ持ち越さない
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (Exception) { }
        }
        Console.WriteLine($"初回設定のDB・鍵の作成（PR③） {checks}検査: 成功（合成の一時配置のみ・コードは出力しない）");
    }

    // ---- 合成の配置と初期化待ちホスト -------------------------------------------------------------------------------------

    sealed class Layout
    {
        public string Dir = "", Data = "", Keys = "", Backup = "", Db = "";
        public ProductSettings Product => new(Db, Backup, new AuthenticationSettings(Origin, Keys, [IPAddress.Loopback]));
    }

    static Layout New(string tag)
    {
        var dir = Path.Combine(root, tag); Directory.CreateDirectory(dir, Dir700);
        var l = new Layout { Dir = dir, Data = Path.Combine(dir, "data") };
        l.Keys = Path.Combine(l.Data, "keys"); l.Backup = Path.Combine(dir, "backup"); l.Db = Path.Combine(l.Data, "sem.sqlite");
        return l;
    }

    sealed record Resp(int Status, string Body, string[] SetCookies);

    sealed class Run : IAsyncDisposable
    {
        public readonly CancellationTokenSource Stop = new();
        public Task<bool> Task = System.Threading.Tasks.Task.FromResult(false);
        public readonly StringWriter Err = new();
        public Layout L = null!;
        public int Port;
        public Func<StorageInitStage, Task>? Fault;   // 失敗注入（各段階の直後）
        public Func<Task>? Released;                  // lease を手放した直後（割り込んだ CLI の模擬）
        public string Auth = "", Token = "";          // 限定セッション＋CSRF の Cookie と X-CSRF-TOKEN
        readonly HttpClient http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(120) };

        public async Task<Resp> Send(HttpMethod method, string path, string? body = null, string? cookie = null, string? csrf = null, bool https = true, string ip = "198.51.100.30")
        {
            using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{Port}{path}");
            request.Headers.Host = HostHeader;
            if (https) request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", ip);
            if (method == HttpMethod.Post) request.Headers.Add("Origin", Origin);
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            lock (AllOutput) { AllOutput.Add(text); AllOutput.AddRange(response.Headers.Where(h => h.Key != "Set-Cookie").SelectMany(h => h.Value)); }
            return new((int)response.StatusCode, text, response.Headers.TryGetValues("Set-Cookie", out var v) ? v.ToArray() : []);
        }

        public Task<Resp> Storage(string operationId, string? cookie = null, string? csrf = null) =>
            Send(HttpMethod.Post, FirstSetupHost.StorageRoute, "{\"operationId\":\"" + operationId + "\"}", cookie ?? Auth, csrf ?? Token);
        public async Task<string> State(string? cookie = null) => (await Send(HttpMethod.Get, FirstSetupHost.StateRoute, cookie: cookie ?? Auth)).Body;
        public async Task<string> Ready() => (await Send(HttpMethod.Get, "/health/ready", https: false)).Body;

        public async ValueTask DisposeAsync()
        {
            Stop.Cancel();
            try { await Task.WaitAsync(TimeSpan.FromSeconds(120)); } catch (Exception) { }
            lock (AllOutput) AllOutput.Add(Err.ToString());
            http.Dispose();
            SqliteConnection.ClearAllPools();
        }
    }

    static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    static string[] Lines(StringWriter w) => w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    static string[] StorageLines(Run r) => Lines(r.Err).Where(x => x.StartsWith("SEM_SETUP_STORAGE ", StringComparison.Ordinal)).ToArray();
    static string Op() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    static string Value(string setCookie) => setCookie.Split(';')[0];

    /// <summary>初期化待ちホストを立て、コード（ログの行から）→限定セッション→CSRF まで進める。</summary>
    // 空きportを調べてから起動するため、並列実行の別プロセスが先に同じportを使うと、起動が拒否されて終わる（接続の競合）。
    // 起動の拒否（SEM_PRODUCT_STARTUP_REJECTED）で、まだ初期化待ちに入る前に終わったときだけ、新しいportで最大3回までやり直す。配置の誤りなら毎回同じく失敗する。
    static async Task<Run> Start(Layout l, bool stageB = false, bool verify = true)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await StartOnce(l, stageB, verify); }
            catch (Exception e) when (attempt < 3 && e.Message.Contains("初期化待ちホストが終了しました", StringComparison.Ordinal) && e.Message.Contains("SEM_PRODUCT_STARTUP_REJECTED", StringComparison.Ordinal)) { await Task.Delay(200); }
        }
    }

    static async Task<Run> StartOnce(Layout l, bool stageB = false, bool verify = true)
    {
        var r = new Run { L = l, Port = FreePort() };
        var startup = new FirstSetupStartup(l.Product, false) {
            InitHooks = new StorageInitHooks(Fault: s => r.Fault?.Invoke(s) ?? Task.CompletedTask, TreatAsRoot: false),
            AfterLeaseReleased = () => r.Released?.Invoke() ?? Task.CompletedTask,
        };
        var err = TextWriter.Synchronized(r.Err);
        r.Task = Task.Run(() => FirstSetupHost.RunStartupAsync(["--urls", $"http://127.0.0.1:{r.Port}"], startup,
            () => stageB ? startup.PlanAfterMigrationAsync() : startup.PlanBeforeMigrationAsync(), p => new { schema = 1, probe = p }, err, r.Stop.Token));
        for (var n = 0; ; n++) {
            if (r.Task.IsCompleted) throw new Exception("first-setup-storage: 初期化待ちホストが終了しました（" + HostExitDiagnostics.Describe(r.Task, r.Err) + "）");
            if (r.Err.ToString().Contains("SEM_SETUP_CODE code=", StringComparison.Ordinal)) break;
            if (n > 400) throw new Exception("first-setup-storage: 初期化待ちホストが起動しません");
            await Task.Delay(50);
        }
        Check(Lines(r.Err)[0] == "SEM_SETUP_WAITING stage=" + (stageB ? "admin" : "storage"), "初期化待ちホストが段階" + (stageB ? "B" : "A") + "で立つ");
        if (!verify) return r;
        var code = Lines(r.Err).Select(x => CodeLine.Match(x)).Last(m => m.Success).Groups["c"].Value;
        var ok = await r.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"" + code + "\"}");
        Check(ok.Status == 204, "コードで限定セッションを得る");
        var session = Value(ok.SetCookies.Single(c => c.StartsWith(FirstSetupHost.SessionCookie + "=", StringComparison.Ordinal)));
        var csrf = await r.Send(HttpMethod.Get, FirstSetupHost.CsrfRoute, cookie: session);
        r.Token = JsonDocument.Parse(csrf.Body).RootElement.GetProperty("token").GetString()!;
        r.Auth = session + "; " + Value(csrf.SetCookies.Single(c => c.StartsWith(FirstSetupHost.CsrfCookie + "=", StringComparison.Ordinal)));
        return r;
    }

    static bool LeaseHeld(Layout l)
    {
        try { using var probe = StorageLease.Acquire(l.Data); return false; } catch (InvalidOperationException) { return true; }
    }

    // data には lock だけ（DB・鍵・保全先・作業領域を残さない）。
    static bool OnlyLock(Layout l) => !File.Exists(l.Db) && !Directory.Exists(l.Keys) && !Directory.Exists(l.Backup) &&
        Directory.GetFileSystemEntries(l.Data).Select(Path.GetFileName).SequenceEqual(["sem.runtime.lock"]);

    static bool Residue(Layout l) => Directory.GetFileSystemEntries(l.Data, ".sem-init-*").Length != 0 || Directory.Exists(l.Keys) && Directory.GetFileSystemEntries(l.Keys, ".sem-init-*").Length != 0;

    static async Task<bool> Opens(Layout l)
    {
        try { using var storage = await ProductStorage.OpenAsync(l.Product); return true; } catch (InvalidOperationException) { return false; }
    }

    static async Task<(int Code, string Err)> Cli(Layout l)
    {
        var env = new Dictionary<string, string> { ["SEM_APPLICATION_MODE"] = "authenticated", ["SEM_AUTH_ORIGIN"] = Origin, ["SEM_AUTH_DATABASE"] = l.Db, ["SEM_AUTH_KEYS_DIRECTORY"] = l.Keys, ["SEM_AUTH_BACKUP_DIRECTORY"] = l.Backup };
        var o = new StringWriter(); var e = new StringWriter();
        var code = await HostOperator.RunAsync(["init-storage", "--confirm"], k => env.GetValueOrDefault(k), o, e, new HostOperatorEnvironment(InitStorage: new StorageInitHooks(TreatAsRoot: false)));
        return (code, o + e.ToString());
    }

    static async Task WaitState(Run r, string stage)
    {
        for (var n = 0; n < 400; n++) { if ((await r.State()).Contains("\"stage\":\"" + stage + "\"", StringComparison.Ordinal)) return; await Task.Delay(25); }
        throw new Exception("first-setup-storage: 状態が " + stage + " になりません");
    }

    // ---- 段階Aでの作成成功 ---------------------------------------------------------------------------------------------

    static async Task Success()
    {
        var l = New("success");
        await using var r = await Start(l);
        Check(await r.State() == "{\"stage\":\"storage\"}" && OnlyLock(l) && LeaseHeld(l), "作成前：state は storage、data には lock だけ、lease を保持");
        var op = Op();
        var ok = await r.Storage(op);
        Check(ok.Status == 200 && ok.Body == "{\"stage\":\"mail\"}", "段階Aで作成：200 {\"stage\":\"mail\"}（メール未設定の配置は③が先）");
        Check(File.Exists(l.Db) && Directory.GetFiles(l.Keys, "*.xml").Length == 1 && Directory.GetFileSystemEntries(l.Keys).Length == 1 && Directory.GetDirectories(l.Backup).Length == 1 && !Residue(l),
            "DB・鍵1本・保全先（起動保全1件）を作り、作業領域を残さない");
        Check(StorageLines(r) is [var line] && Regex.IsMatch(line, "^SEM_SETUP_STORAGE result=initialized migrations=[1-9][0-9]* snapshot=startup-[0-9A-Za-z-]+$"),
            "ログ：SEM_SETUP_STORAGE result=initialized migrations=<件数> snapshot=<ID> を1行");
        Check(LeaseHeld(l), "作成後に lease を持ち直す（待機中は保持）");
        Check(await r.State() == "{\"stage\":\"mail\"}" && (await r.Ready()).Contains("\"setup-pending\"", StringComparison.Ordinal), "作成後：state は mail（段階B）、/health/ready は setup-pending");
        var again = await r.Storage(op);
        Check(again.Status == 200 && again.Body == ok.Body && StorageLines(r).Length == 1, "同じ operationId の再送は同じ結果（2回作らない）");
        var other = await r.Storage(Op());
        Check(other.Status == 409 && other.Body == "{\"code\":\"state\"}" && StorageLines(r).Length == 1, "作成後の別の operationId は 409 state（段階Bでは作成を受け付けない）");
        var cli = await Cli(l);
        Check(cli.Code != 0 && cli.Err.Contains("reason=busy", StringComparison.Ordinal), "作成後の待機中も CLI の init-storage は busy");
        Check(!r.Task.IsCompleted, "作成後も初期化待ちホストは生存（管理者の作成を待つ）");
        r.Stop.Cancel(); Check(!await r.Task.WaitAsync(TimeSpan.FromSeconds(60)), "停止要求で終わる");
        Check(await Opens(l), "作った DB・鍵を製品と同じ OpenAsync で開ける（合成配置）");
        var plan = await new FirstSetupStartup(l.Product, false).PlanAfterMigrationAsync();
        Check(plan.Path == FirstSetupPath.Waiting && plan.Stage == FirstSetupStage.Admin, "次の起動判定は段階B（DBあり・管理者なし）");
    }

    // ---- 限定セッション・CSRF・入力の境界 --------------------------------------------------------------------------------

    static async Task Boundary()
    {
        var l = New("boundary");
        await using var r = await Start(l);
        var session = r.Auth.Split("; ")[0]; var csrfCookie = r.Auth.Split("; ")[1];
        var body = "{\"operationId\":\"" + Op() + "\"}";
        foreach (var (label, resp, status, word) in new (string, Task<Resp>, int, string)[] {
            ("限定セッションなし", r.Send(HttpMethod.Post, FirstSetupHost.StorageRoute, body, cookie: csrfCookie, csrf: r.Token), 403, "session"),
            ("Cookie なし", r.Send(HttpMethod.Post, FirstSetupHost.StorageRoute, body), 403, "session"),
            ("X-CSRF-TOKEN なし", r.Send(HttpMethod.Post, FirstSetupHost.StorageRoute, body, cookie: r.Auth), 400, "csrf"),
            ("CSRF Cookie なし", r.Send(HttpMethod.Post, FirstSetupHost.StorageRoute, body, cookie: session, csrf: r.Token), 400, "csrf"),
            // 改変は先頭の1文字を必ず別の文字へ替える（末尾を固定文字で替えると、たまたま同じ値・同じ復号結果になって有効なまま通り、まれに落ちる）。
            ("トークン改変", r.Send(HttpMethod.Post, FirstSetupHost.StorageRoute, body, cookie: r.Auth, csrf: (r.Token[0] == 'A' ? 'B' : 'A') + r.Token[1..]), 400, "csrf"),
            ("operationId が16進32桁でない", r.Storage("not-hex"), 400, "input"),
            ("operationId が大文字", r.Storage(Op().ToUpperInvariant()), 400, "input"),
            ("項目が違う", r.Send(HttpMethod.Post, FirstSetupHost.StorageRoute, "{\"id\":\"" + Op() + "\"}", r.Auth, r.Token), 400, "input"),
        }) {
            var x = await resp;
            Check(x.Status == status && x.Body == "{\"code\":\"" + word + "\"}", "storage の境界：" + label + " は " + status + " " + word);
        }
        Check((await r.Send(HttpMethod.Post, FirstSetupHost.StorageRoute, body, cookie: r.Auth, csrf: r.Token, https: false)).Status == 404, "storage：平文HTTPは 404");
        Check(OnlyLock(l) && StorageLines(r).Length == 0 && LeaseHeld(l), "境界で拒否した要求では何も作らず、作成も始めない");
    }

    // ---- 前提不成立の拒否（何も作らない・②へ戻る・失敗として数えない） ------------------------------------------------------

    static async Task Precondition()
    {
        var l = New("precondition");
        await using var r = await Start(l);
        // 待機の後に配置が変わった（keys に鍵らしきファイルが置かれた）：初期化器の前提検査のやり直しで keys-present。
        Directory.CreateDirectory(l.Keys, Dir700); var stray = Path.Combine(l.Keys, "stray.xml"); File.WriteAllText(stray, "<synthetic/>");
        var x = await r.Storage(Op());
        Check(x.Status == 409 && x.Body == "{\"code\":\"keys-present\"}", "前提不成立は 409 と拒否語（keys-present）");
        Check(StorageLines(r).SequenceEqual(["SEM_SETUP_STORAGE result=rejected reason=keys-present"]) && !File.Exists(l.Db) && !Directory.Exists(l.Backup) && !Residue(l) && File.Exists(stray),
            "拒否で何も作らない・既存のファイルに触れない（ログは result=rejected reason=keys-present）");
        Check(await r.State() == "{\"stage\":\"storage\"}" && LeaseHeld(l), "拒否の後は②（storage）へ戻り、lease を持ち直す");
        File.Delete(stray); Directory.Delete(l.Keys);
        var ok = await r.Storage(Op());
        Check(ok.Status == 200 && File.Exists(l.Db), "原因を取り除けば作成できる（拒否は再試行の回数に数えない）");
    }

    // ---- 確定前の失敗：巻き戻しと再試行 ------------------------------------------------------------------------------------

    static async Task RetryAfterRollback()
    {
        var l = New("retry");
        await using var r = await Start(l);
        foreach (var (stage, word) in new[] { (StorageInitStage.AfterMigrate, "migrate"), (StorageInitStage.AfterVerify, "verify") }) {
            r.Fault = s => s == stage ? throw new IOException("synthetic " + Sentinel + " " + l.Dir) : Task.CompletedTask;
            var left = stage == StorageInitStage.AfterMigrate ? 2 : 1;
            var x = await r.Storage(Op());
            Check(x.Status == 500 && x.Body == "{\"stage\":\"failed\",\"step\":\"" + word + "\",\"retryLeft\":" + left + "}", "確定前の失敗（" + word + "）は 500 failed・段階語・残り " + left + " 回");
            Check(StorageLines(r)[^1] == "SEM_SETUP_STORAGE result=failed stage=" + word + " rollback=complete", "ログ：result=failed stage=" + word + " rollback=complete");
            Check(OnlyLock(l) && LeaseHeld(l), "巻き戻し完了：data には lock だけ（DB・鍵・保全先・作業領域なし）・lease を持ち直す");
            Check(await r.State() == x.Body && (await r.Ready()).Contains("\"setup-pending\"", StringComparison.Ordinal), "state は failed（段階語・残り回数）、/health/ready は setup-pending（②）");
        }
        r.Fault = null;
        var ok = await r.Storage(Op());
        Check(ok.Status == 200 && ok.Body == "{\"stage\":\"mail\"}" && await r.State() == "{\"stage\":\"mail\"}", "Webからの再試行（2回目）で作成できる");
        Check(Directory.GetFiles(l.Keys, "*.xml").Length == 1 && !Residue(l), "再試行の成功で鍵は1本だけ・作業領域なし");
    }

    static async Task RetryLimit()
    {
        var l = New("retry-limit");
        await using var r = await Start(l);
        r.Fault = s => s == StorageInitStage.AfterGenerateKeys ? throw new InvalidOperationException("synthetic") : Task.CompletedTask;
        var bodies = new List<Resp>();
        for (var i = 0; i < 3; i++) bodies.Add(await r.Storage(Op()));
        Check(bodies[0].Body.EndsWith("\"retryLeft\":2}", StringComparison.Ordinal) && bodies[1].Body.EndsWith("\"retryLeft\":1}", StringComparison.Ordinal),
            "再試行は2回まで（初回の失敗で残り2、2回目で残り1）");
        Check(bodies[2].Status == 500 && bodies[2].Body == "{\"stage\":\"stopped\"}", "3回目の失敗で停止状態（stopped。以後は CLI・手動確認）");
        Check(StorageLines(r).Length == 3 && StorageLines(r).All(x => x == "SEM_SETUP_STORAGE result=failed stage=generate-keys rollback=complete") && OnlyLock(l), "3回とも巻き戻し完了（data には lock だけ）");
        r.Fault = null;
        var refused = await r.Storage(Op());
        Check(refused.Status == 409 && refused.Body == "{\"code\":\"state\"}" && StorageLines(r).Length == 3 && OnlyLock(l), "停止状態では Web からの作成を受け付けない（409 state・何もしない）");
        Check(await r.State() == "{\"stage\":\"stopped\"}" && (await r.Ready()).Contains("\"setup-failed\"", StringComparison.Ordinal), "停止状態：state は stopped、/health/ready は setup-failed");
    }

    // ---- 巻き戻し不完全：停止 ----------------------------------------------------------------------------------------------

    static async Task RollbackIncomplete()
    {
        var l = New("rollback-incomplete");
        await using var r = await Start(l);
        // 鍵を配置した直後に失敗させ、巻き戻しの移動先（作業領域）に同名のファイルを置いて鍵を戻せなくする（権限に依らない。root でも成り立つ）。
        r.Fault = s => {
            if (s != StorageInitStage.AfterKeysPlaced) return Task.CompletedTask;
            var stage = Directory.GetDirectories(l.Keys, ".sem-init-*").Single();
            foreach (var key in Directory.GetFiles(l.Keys, "*.xml")) File.WriteAllText(Path.Combine(stage, Path.GetFileName(key)), "<synthetic/>");
            throw new IOException("synthetic");
        };
        var x = await r.Storage(Op());
        Check(x.Status == 500 && x.Body == "{\"stage\":\"stopped\"}", "巻き戻し不完全は停止状態（500 stopped・再試行を出さない）");
        Check(StorageLines(r).SequenceEqual(["SEM_SETUP_STORAGE result=failed stage=place rollback=incomplete"]), "ログ：result=failed stage=place rollback=incomplete");
        Check(!File.Exists(l.Db) && Directory.GetFiles(l.Keys, "*.xml").Length == 1, "DBは確定していない・戻せなかった鍵は自動で清掃しない（人の判断）");
        r.Fault = null;
        Check((await r.Storage(Op())).Body == "{\"code\":\"state\"}" && StorageLines(r).Length == 1, "停止状態では再試行させない（409 state）");
        Check(await r.State() == "{\"stage\":\"stopped\"}" && (await r.Ready()).Contains("\"setup-failed\"", StringComparison.Ordinal), "state は stopped、/health/ready は setup-failed");
        Check(LeaseHeld(l), "停止状態でも lease を保持（他の起動・CLI は busy）");
    }

    // ---- 確定後の検証失敗：停止 --------------------------------------------------------------------------------------------

    static async Task AfterCommit()
    {
        {
            // 事後検証の前に別のプロセスが lease を持つ：OpenAsync が失敗（Partial・verify=failed）。
            var l = New("partial");
            await using var r = await Start(l);
            StorageLease? other = null;
            r.Fault = s => { if (s == StorageInitStage.BeforePostVerify) other = StorageLease.Acquire(l.Data); return Task.CompletedTask; };
            var x = await r.Storage(Op());
            Check(x.Status == 500 && x.Body == "{\"stage\":\"stopped\"}", "確定後の検証失敗（Partial）は停止状態");
            Check(StorageLines(r).SequenceEqual(["SEM_SETUP_STORAGE result=partial verify=failed"]) && File.Exists(l.Db), "ログ：result=partial verify=failed（確定済みの DB は消さない）");
            other?.Dispose();
            r.Fault = null;
            Check((await r.Storage(Op())).Body == "{\"code\":\"state\"}" && await r.State() == "{\"stage\":\"stopped\"}", "Partial の後も Web からは何もしない");
        }
        {
            // 確定後の想定外の例外：確定の前後が分からないので安全側で停止（例外本文は出さない）。
            var l = New("post-throw");
            await using var r = await Start(l);
            r.Fault = s => s == StorageInitStage.BeforePostVerify ? throw new IOException("synthetic " + Sentinel) : Task.CompletedTask;
            var x = await r.Storage(Op());
            Check(x.Status == 500 && x.Body == "{\"stage\":\"stopped\"}" && StorageLines(r).SequenceEqual(["SEM_SETUP_STORAGE result=failed stage=unknown rollback=incomplete"]),
                "確定後の想定外の例外は停止状態（stage=unknown rollback=incomplete）");
            Check(LeaseHeld(l), "停止状態でも lease を持ち直す");
        }
    }

    // ---- 二重実行・同時要求 -------------------------------------------------------------------------------------------------

    static async Task Concurrency()
    {
        var l = New("concurrency");
        await using var r = await Start(l);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        r.Fault = async s => { if (s == StorageInitStage.AfterCreateDatabase) { reached.TrySetResult(); await release.Task; } };
        // 別々の operationId を同時に8件：作成は1件だけ、他は 409 busy。
        var ops = Enumerable.Range(0, 8).Select(_ => Op()).ToArray();
        using var start = new Barrier(8);
        var sends = ops.Select(op => Task.Run(() => { start.SignalAndWait(); return r.Storage(op); })).ToArray();
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(60));
        for (var n = 0; n < 400 && sends.Count(t => t.IsCompleted) < 7; n++) await Task.Delay(25);
        var done = sends.Where(t => t.IsCompleted).Select(t => t.Result).ToArray();
        Check(done.Length == 7 && done.All(x => x.Status == 409 && x.Body == "{\"code\":\"busy\"}"), "同時に別の operationId 8件：7件は 409 busy、作成は1件だけ");
        var index = Array.FindIndex(sends, t => !t.IsCompleted); var running = ops[index];
        Check(await r.State() == "{\"stage\":\"applying\"}" && (await r.Ready()).Contains("\"setup-applying\"", StringComparison.Ordinal), "作成中：state は applying、/health/ready は setup-applying");
        Check((await r.Send(HttpMethod.Get, FirstSetupHost.StateRoute)).Body == "{\"stage\":\"busy-elsewhere\"}", "作成中もセッションのない要求には busy-elsewhere だけ");
        var busy = await r.Storage(Op());
        Check(busy.Status == 409 && busy.Body == "{\"code\":\"busy\"}", "作成中の別の operationId は 409 busy");
        var cli = await Cli(l);
        Check(cli.Code != 0 && cli.Err.Contains("reason=busy", StringComparison.Ordinal), "作成中は初期化器が lease を持つ（CLI の init-storage は busy）");
        var resend = r.Storage(running); // 作成中の同じ operationId の再送：同じ結果を待つ
        await Task.Delay(200);
        Check(!resend.IsCompleted, "作成中の同じ operationId の再送は結果を待つ（新しく始めない）");
        release.SetResult();
        var first = await sends[index]; var second = await resend;
        Check(first.Status == 200 && first.Body == "{\"stage\":\"mail\"}" && second.Status == 200 && second.Body == first.Body, "作成した要求と同じ operationId の再送は同じ結果（200 mail）");
        Check(StorageLines(r).Length == 1 && Directory.GetFiles(l.Keys, "*.xml").Length == 1 && !Residue(l), "作成は1回だけ（ログ1行・鍵1本・作業領域なし）");
    }

    // ---- lease を手放した間に割り込んだ CLI ----------------------------------------------------------------------------------

    static async Task InterruptingCli()
    {
        var l = New("interrupt");
        await using var r = await Start(l);
        StorageLease? cli = null;
        r.Released = () => { cli = StorageLease.Acquire(l.Data); return Task.CompletedTask; }; // 手放した瞬間に別のプロセスが lease を取った
        var x = await r.Storage(Op());
        Check(x.Status == 409 && x.Body == "{\"code\":\"busy\"}" && StorageLines(r).SequenceEqual(["SEM_SETUP_STORAGE result=rejected reason=busy"]) && OnlyLock(l),
            "割り込まれたら busy で何も作らない（ログ result=rejected reason=busy）");
        Check(await r.State() == "{\"stage\":\"storage\"}" && !r.Task.IsCompleted, "②（storage）へ戻り、待機を続ける");
        cli!.Dispose(); r.Released = null;
        var ok = await r.Storage(Op());
        Check(ok.Status == 200 && File.Exists(l.Db) && LeaseHeld(l), "割り込みが終われば Web から作成でき、lease を持ち直す（busy は再試行の回数に数えない）");
    }

    // ---- 既に初期化済み（CLI が先に確定させた）：必ず拒否し、初期化待ちを終える -----------------------------------------------------

    static async Task AlreadyInitialized()
    {
        var l = New("already");
        await using var r = await Start(l);
        string? before = null;
        r.Released = async () => { var c = await Cli(l); if (c.Code != 0) throw new Exception("first-setup-storage: CLI の初期化に失敗"); before = Tree(l.Data) + Tree(l.Backup); };
        var exit = Environment.ExitCode;
        var x = await r.Storage(Op());
        Check(x.Status == 409 && x.Body == "{\"code\":\"database-present\"}", "既に初期化済み（CLI が先に確定）は 409 database-present");
        Check(before is not null && Tree(l.Data) + Tree(l.Backup) == before, "既存の DB・鍵・保全先に触れない（上書き・追加なし）");
        var proceeded = await r.Task.WaitAsync(TimeSpan.FromSeconds(60));
        var lines = Lines(r.Err);
        // PR④：起動拒否（再起動待ち）ではなく、同じプロセスで次の起動判定（migration 判定→段階Bか通常起動）へ進む。
        Check(proceeded && Environment.ExitCode == exit && lines[^1] == "SEM_SETUP_STORAGE result=rejected reason=database-present" && !lines.Any(x => x.StartsWith("SEM_PRODUCT_STARTUP_REJECTED", StringComparison.Ordinal)),
            "初期化待ちを終え、起動を拒否せずに同じプロセスで次の起動判定へ進む（PR④）");
        var next = await new FirstSetupStartup(l.Product, false).PlanAfterMigrationAsync();
        Check(next.Path == FirstSetupPath.Waiting && next.Stage == FirstSetupStage.Admin, "続きの判定は段階B（CLI が DB・鍵だけを作った配置）");
        Environment.ExitCode = exit;
        using (StorageLease.Acquire(l.Data)) Check(true, "終了後は lease を手放す");
    }

    static string Tree(string dir) => !Directory.Exists(dir) ? "" : string.Join("|", Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories)
        .Where(p => !p.EndsWith("-wal", StringComparison.Ordinal) && !p.EndsWith("-shm", StringComparison.Ordinal) && Path.GetFileName(p) != "sem.runtime.lock").Order(StringComparer.Ordinal)
        .Select(p => Path.GetRelativePath(dir, p) + (File.Exists(p) ? ":" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(p))) : "/")));

    // ---- 段階B（DBあり・管理者なし）では作成操作を受け付けない ---------------------------------------------------------------------

    static async Task StageB()
    {
        var l = New("stage-b");
        var made = await ProductStorageInitializer.InitializeAsync(l.Product, new StorageInitHooks(TreatAsRoot: false));
        Check(made.Outcome == StorageInitOutcome.Initialized, "段階Bの雛形（CLI と同じ初期化器で DB・鍵を作る）");
        SqliteConnection.ClearAllPools();
        var before = Tree(l.Data) + Tree(l.Backup);
        await using var r = await Start(l, stageB: true);
        Check(await r.State() == "{\"stage\":\"mail\"}", "段階B：state は mail（メール未設定の配置）");
        var x = await r.Storage(Op());
        Check(x.Status == 409 && x.Body == "{\"code\":\"state\"}" && StorageLines(r).Length == 0, "段階Bでは作成操作を受け付けない（409 state・初期化器を呼ばない）");
        Check(Tree(l.Data) + Tree(l.Backup) == before, "段階Bの拒否で DB・鍵・保全先は不変");
    }

    // ---- 漏えい：応答とログに秘密・パス・例外本文が無い -------------------------------------------------------------------------

    static void NoLeak()
    {
        string[] texts; lock (AllOutput) texts = AllOutput.ToArray();
        var lines = texts.SelectMany(t => t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Where(x => x.StartsWith("SEM_", StringComparison.Ordinal)).ToArray();
        Check(lines.Length > 0 && lines.All(x => CodeLine.IsMatch(x) || Fixed.IsMatch(x)), "ログはコードの行と固定語の行だけ");
        var codes = lines.Select(x => CodeLine.Match(x)).Where(m => m.Success).Select(m => m.Groups["c"].Value).ToArray();
        var rest = texts.Select(t => string.Join("\n", t.Split('\n').Where(x => !CodeLine.IsMatch(x.Trim())))).ToArray();
        Check(rest.All(t => !t.Contains(Sentinel, StringComparison.Ordinal) && !t.Contains(root, StringComparison.Ordinal) && !t.Contains("/data", StringComparison.Ordinal) &&
                !t.Contains("Exception", StringComparison.Ordinal) && !t.Contains("synthetic", StringComparison.Ordinal) && !t.Contains("198.51.100.", StringComparison.Ordinal) &&
                codes.All(c => !t.Contains(c, StringComparison.Ordinal) && !t.Contains(c.Replace("-", ""), StringComparison.Ordinal))),
            "応答・ログ（コード行を除く）にパス・番兵・例外本文・注入した例外の文言・IP・コードが無い");
    }
}
