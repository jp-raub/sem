using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Data;
using Sem.Web.Runtime;

// 初回設定のWeb化 PR①（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.1・3.2・8章・9章①）：起動判定と初期化待ちホストの骨組み（作成操作なし）の検査。
// コードと限定セッション（PR②）は FirstSetupCodeChecks.cs。
// 判定の表（段階A／前提検査の拒否／段階B／待機中の再開規則／初期化済み／SEM_SETUP_WEB=disabled／配置の誤り・busy）と、
// 製品と同じ初期化待ちホスト（FirstSetupHost.cs を同じソースでコンパイル）を in-process で起動し、lease の保持・HTTPの面・ログの固定語を確かめる。
// 合成の一時ディレクトリ・合成DB（init-storage と同じ初期化器で作る）・合成鍵・合成の利用者（example.invalid）だけを使い、実DB・鍵・volumeには触れない。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static class FirstSetupChecks
{
    const string Sentinel = "SENTINEL-fs1q8w"; // パスへ混ぜ、出力・応答へ漏れないことを確かめる番兵
    const string Origin = "https://localhost:19881";
    static readonly UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    static readonly StorageInitHooks NotRoot = new(TreatAsRoot: false);
    static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    static int checks;
    static string root = "", template = "";
    static void Check(bool ok, string label) { if (!ok) throw new Exception("first-setup: " + label); checks++; }

    sealed class FixedClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }

    sealed class Layout
    {
        public string Dir = "", Data = "", Keys = "", Backup = "", Db = "";
        public ProductSettings Product => new(Db, Backup, new AuthenticationSettings(Origin, Keys, [IPAddress.Loopback]));
        public FirstSetupStartup Startup(bool disabled = false, bool asRoot = false) =>
            new(Product, disabled, new FixedClock(Now)) { InitHooks = asRoot ? new StorageInitHooks(TreatAsRoot: true) : NotRoot };
    }

    static Layout New(string tag, bool withDatabase = false)
    {
        var dir = Path.Combine(root, tag + "-" + Sentinel); Directory.CreateDirectory(dir, Dir700);
        var l = new Layout { Dir = dir, Data = Path.Combine(dir, "data") };
        l.Keys = Path.Combine(l.Data, "keys"); l.Backup = Path.Combine(dir, "backup"); l.Db = Path.Combine(l.Data, "sem.sqlite");
        if (withDatabase) {
            foreach (var d in new[] { l.Data, l.Keys, l.Backup }) Directory.CreateDirectory(d, Dir700);
            File.Copy(Path.Combine(template, "sem.sqlite"), l.Db);
            foreach (var k in Directory.GetFiles(Path.Combine(template, "keys"))) File.Copy(k, Path.Combine(l.Keys, Path.GetFileName(k)));
        }
        return l;
    }

    // 相対パス・種類・sha256（何も作らない・書かないことの比較用）。SQLite が読み取りで作る -wal／-shm は除く。
    static string Tree(string dir) => !Directory.Exists(dir) ? "" : string.Join("|", Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories)
        .Where(p => !p.EndsWith("-wal", StringComparison.Ordinal) && !p.EndsWith("-shm", StringComparison.Ordinal)).Order(StringComparer.Ordinal)
        .Select(p => Path.GetRelativePath(dir, p) + (File.Exists(p) ? ":" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(p))) : "/")));

    static ApplicationDbContext Open(Layout l) => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(ProductStorage.ConnectionString(l.Db)).Options);

    static async Task AddUser(Layout l, string id, bool admin = false, bool bootstrap = false)
    {
        await using var db = Open(l);
        db.Users.Add(new ApplicationUser { Id = id, UserName = id + "@example.invalid", Email = id + "@example.invalid", SecurityStamp = id + "-stamp", DisplayName = "合成人物", Enabled = !bootstrap, EmailConfirmed = !bootstrap, IsAdmin = admin, Bootstrap = bootstrap });
        await db.SaveChangesAsync();
    }

    static async Task Pending(Layout l, long until, params (string Id, long Expires, bool Used)[] tickets)
    {
        await AddUser(l, "pending", bootstrap: true);
        await using var db = Open(l);
        db.SiteStates.Add(new SiteState { Id = 1, Name = PrivilegedSetupOperator.DefaultSiteName, Initialized = false, PendingAdminId = "pending", PendingUntil = until });
        foreach (var t in tickets) db.EmailTickets.Add(new EmailTicket { Id = t.Id, UserId = "pending", Hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(t.Id))), Expires = t.Expires, Used = t.Used });
        await db.SaveChangesAsync();
    }

    static bool Is(FirstSetupPlan p, FirstSetupPath path, FirstSetupStage? stage = null, string? reason = null) => p.Path == path && p.Stage == stage && p.Reason == reason;

    public static async Task RunAsync()
    {
        checks = 0;
        root = Path.Combine(Path.GetTempPath(), "sem-first-setup-check-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root, Dir700);
        var exitCode = Environment.ExitCode;
        try {
            // 段階Bの雛形：init-storage と同じ初期化器で、空の配置へDB（全migration適用）・鍵1本を作る（利用者・SiteStates は無い）。
            var t = New("template");
            var init = await ProductStorageInitializer.InitializeAsync(t.Product, NotRoot);
            Check(init.Outcome == StorageInitOutcome.Initialized, "雛形の初期化");
            SqliteConnection.ClearAllPools();
            template = Path.Combine(root, "template-db"); Directory.CreateDirectory(Path.Combine(template, "keys"), Dir700);
            File.Copy(t.Db, Path.Combine(template, "sem.sqlite"));
            foreach (var k in Directory.GetFiles(t.Keys)) File.Copy(k, Path.Combine(template, "keys", Path.GetFileName(k)));

            Settings();
            await StorageStage();
            await AdminStage();
            await Hosts();
        } finally {
            Environment.ExitCode = exitCode; // 拒否の経路が立てた終了コードを検査の結果へ持ち越さない
            SqliteConnection.ClearAllPools(); Directory.Delete(root, true);
        }
        Console.WriteLine($"初回設定の起動判定・初期化待ちホスト（PR①） {checks}検査: 成功（合成DB／鍵のみ）");
    }

    // ---- 設定値 ------------------------------------------------------------------------------------------------

    static void Settings()
    {
        Check(!FirstSetupStartup.LoadDisabled(_ => null) && !FirstSetupStartup.LoadDisabled(_ => ""), "SEM_SETUP_WEB 未設定・空は有効（QSETUP1）");
        Check(FirstSetupStartup.LoadDisabled(n => n == FirstSetupStartup.VariableName ? "disabled" : null), "SEM_SETUP_WEB=disabled は無効");
        foreach (var bad in new[] { "disable", "Disabled", "enabled", "0" }) {
            try { FirstSetupStartup.LoadDisabled(n => n == FirstSetupStartup.VariableName ? bad : null); Check(false, "不明な値を拒否"); }
            catch (InvalidOperationException e) { Check(e.Message == "SEM_PRODUCT_INVALID_CONFIGURATION", "SEM_SETUP_WEB の不明な値（" + bad + "）は配置の誤りとして拒否"); }
        }
        // demo は実配置値を持たない（ProductSettings が null）ので、初回設定の判定も呼ばれない（Program.cs は product が null なら FirstSetupStartup を作らない）。
        Check(ProductSettings.Load(n => n == FirstSetupStartup.VariableName ? "disabled" : null) is null, "demo：SEM_SETUP_WEB があっても demo のまま（初期化待ちホストの判定をしない）");
    }

    // ---- 段階A（DBなし） ---------------------------------------------------------------------------------------

    static async Task StorageStage()
    {
        {
            var l = New("a-empty"); var before = Tree(l.Dir);
            Check(Is(await l.Startup().PlanBeforeMigrationAsync(), FirstSetupPath.Waiting, FirstSetupStage.Storage), "段階A：DBが無く配置が空（data なし）なら初期化待ち");
            Check(Tree(l.Dir) == before && !Directory.Exists(l.Data), "段階Aの判定は何も作らない");
            Check(Is(await l.Startup().PlanAfterMigrationAsync(), FirstSetupPath.NotApplicable), "段階Bの判定はDBが無ければ関与しない");
            Check(Is(await l.Startup(disabled: true).PlanBeforeMigrationAsync(), FirstSetupPath.NotApplicable), "SEM_SETUP_WEB=disabled：未初期化でも関与しない");
            Check((await new MigrationStartup(l.Product, null).PlanAsync()).Path == MigrationStartupPath.Rejected && !File.Exists(l.Db), "SEM_SETUP_WEB=disabled：従来どおり migration判定が database-missing で起動拒否（DBを作らない）");
        }
        {
            var l = New("a-data"); Directory.CreateDirectory(l.Data, Dir700); File.WriteAllBytes(Path.Combine(l.Data, "sem.runtime.lock"), []);
            Check(Is(await l.Startup().PlanBeforeMigrationAsync(), FirstSetupPath.Waiting, FirstSetupStage.Storage), "段階A：空の data と lock ファイルだけなら初期化待ち");
        }
        // 配置の誤り（init-storage の拒否語）：起動拒否。何も作らない。
        foreach (var (tag, reason, arrange, asRoot) in new (string, string, Action<Layout>, bool)[] {
            ("a-keys", "keys-present", l => { Directory.CreateDirectory(l.Keys, Dir700); File.WriteAllText(Path.Combine(l.Keys, "key-x.xml"), "<key/>"); }, false),
            ("a-staging", "staging-present", l => Directory.CreateDirectory(Path.Combine(l.Data, ".sem-init-" + Guid.NewGuid().ToString("N")), Dir700), false),
            ("a-notempty", "data-not-empty", l => { Directory.CreateDirectory(l.Data, Dir700); File.WriteAllText(Path.Combine(l.Data, "other.txt"), "x"); }, false),
            ("a-backup", "backup-present", l => { Directory.CreateDirectory(l.Backup, Dir700); File.WriteAllText(Path.Combine(l.Backup, "x"), "x"); }, false),
            ("a-residue", "database-residue-present", l => { Directory.CreateDirectory(l.Data, Dir700); File.WriteAllText(l.Db + "-wal", "x"); }, false),
            ("a-perm", "unsafe-permissions", l => { Directory.CreateDirectory(l.Data, Dir700); File.SetUnixFileMode(l.Data, Dir700 | UnixFileMode.OtherWrite); }, false),
            ("a-root", "root-not-allowed", _ => { }, true),
            ("a-link", "symlink", l => { var real = Path.Combine(l.Dir, "real"); Directory.CreateDirectory(real, Dir700); Directory.CreateSymbolicLink(l.Data, real); }, false),
        }) {
            var l = New(tag);
            if (tag == "a-staging") Directory.CreateDirectory(l.Data, Dir700);
            arrange(l);
            var before = Tree(l.Dir);
            var p = await l.Startup(asRoot: asRoot).PlanBeforeMigrationAsync();
            Check(Is(p, FirstSetupPath.Rejected, reason: reason), "配置の誤り " + reason + "：起動拒否（拒否語は init-storage と同じ）");
            Check(Tree(l.Dir) == before, "配置の誤り " + reason + "：何も作らない");
        }
        {
            // 判定から lease 取得までの変化（TOCTOU）は lease 取得後の再判定で拒否になる。
            var l = New("a-toctou");
            Check(Is(await l.Startup().PlanBeforeMigrationAsync(), FirstSetupPath.Waiting, FirstSetupStage.Storage), "TOCTOU：判定時は段階A");
            using (var lease = l.Startup().TryHoldLease(FirstSetupStage.Storage)) {
                Check(lease is not null && (File.GetUnixFileMode(l.Data) & ~Dir700) == 0, "段階Aの lease：data を 0700 で作って保持");
                Check(Is(l.Startup().RecheckUnderLease(FirstSetupStage.Storage), FirstSetupPath.Waiting, FirstSetupStage.Storage), "自分の lease と lock ファイルは前提検査を壊さない");
                Directory.CreateDirectory(l.Keys, Dir700); File.WriteAllText(Path.Combine(l.Keys, "key-x.xml"), "<key/>");
                Check(Is(l.Startup().RecheckUnderLease(FirstSetupStage.Storage), FirstSetupPath.Rejected, reason: "keys-present"), "TOCTOU：lease 取得後の再判定で拒否");
            }
        }
    }

    // ---- 段階B（DBあり・管理者なし）と再開規則・初期化済み ------------------------------------------------------------

    static async Task AdminStage()
    {
        var past = Now.AddMinutes(-1).ToUnixTimeSeconds(); var future = Now.AddMinutes(10).ToUnixTimeSeconds();
        {
            var l = New("b-fresh", withDatabase: true); var before = Tree(l.Dir);
            Check((await new MigrationStartup(l.Product, null).PlanAsync()).Path == MigrationStartupPath.Normal, "段階Bの前提：migration判定は最新（通常起動の判定）");
            Check(Is(await l.Startup().PlanBeforeMigrationAsync(), FirstSetupPath.NotApplicable), "DBがあれば段階Aの判定は関与しない");
            Check(Is(await l.Startup().PlanAfterMigrationAsync(), FirstSetupPath.Waiting, FirstSetupStage.Admin), "段階B：DBあり・SiteStates なし・管理者なしなら初期化待ち");
            Check(Is(await l.Startup(disabled: true).PlanAfterMigrationAsync(), FirstSetupPath.NotApplicable), "SEM_SETUP_WEB=disabled：段階Bでも関与しない");
            Check(Tree(l.Dir) == before, "段階Bの判定は何も書かない（読み取り専用SQL）");
        }
        {
            var l = New("b-general", withDatabase: true); await AddUser(l, "general");
            Check(Is(await l.Startup().PlanAfterMigrationAsync(), FirstSetupPath.Waiting, FirstSetupStage.Admin), "段階B：一般利用者だけで管理者がいなければ初期化待ち");
        }
        {
            var l = New("b-admin", withDatabase: true); await AddUser(l, "admin", admin: true);
            Check(Is(await l.Startup().PlanAfterMigrationAsync(), FirstSetupPath.NotApplicable), "初期化済み：全体管理者がいれば立てない");
        }
        {
            var l = New("b-initialized", withDatabase: true);
            await using (var db = Open(l)) { db.SiteStates.Add(new SiteState { Id = 1, Name = "合成", Initialized = true }); await db.SaveChangesAsync(); }
            Check(Is(await l.Startup().PlanAfterMigrationAsync(), FirstSetupPath.NotApplicable), "初期化済み：Initialized=1 なら立てない");
        }
        // 待機中（PendingAdminId あり）の再開規則（設計 3.4）。
        foreach (var (tag, until, tickets, waiting, label) in new (string, long, (string, long, bool)[], bool, string)[] {
            ("b-mail", future, [(Guid.NewGuid().ToString(), future, false)], false, "CLI の確認メールのリンクが有効なら通常起動"),
            ("b-terminal", future, [("pst:" + Guid.NewGuid().ToString("N"), future, false)], false, "CLI の端末表示のリンク（pst:）が有効なら通常起動"),
            ("b-grant", future, [("pst:" + Guid.NewGuid().ToString("N"), future, true), ("pstg:" + Guid.NewGuid().ToString("N"), future, false)], false, "確認後の限定セッション（pstg:）が有効なら通常起動"),
            ("b-web", future, [("psw:" + Guid.NewGuid().ToString("N"), future, false)], true, "Web 発行（psw:）だけが残る待機中は再開待ち＝段階B"),
            ("b-used", future, [(Guid.NewGuid().ToString(), future, true)], true, "有効な確認トークンが無い待機中は再開待ち＝段階B"),
            ("b-ticket-expired", future, [(Guid.NewGuid().ToString(), past, false)], true, "確認トークンの期限切れは再発行として段階B"),
            ("b-expired", past, [(Guid.NewGuid().ToString(), future, false)], true, "待機の期限切れ（どの経路でも）は再発行として段階B"),
        }) {
            var l = New(tag, withDatabase: true); await Pending(l, until, tickets);
            var p = await l.Startup().PlanAfterMigrationAsync();
            Check(waiting ? Is(p, FirstSetupPath.Waiting, FirstSetupStage.Admin) : Is(p, FirstSetupPath.NotApplicable), "再開規則：" + label);
        }
        {
            // 他の利用者の有効なトークン（招待・メール変更など）は、待機中の特権アカウントの判定に数えない。
            var l = New("b-other-ticket", withDatabase: true); await Pending(l, future, ("psw:" + Guid.NewGuid().ToString("N"), future, false));
            await AddUser(l, "general");
            await using (var db = Open(l)) { db.EmailTickets.Add(new EmailTicket { Id = Guid.NewGuid().ToString(), UserId = "general", Hash = "x", Expires = future }); await db.SaveChangesAsync(); }
            Check(Is(await l.Startup().PlanAfterMigrationAsync(), FirstSetupPath.Waiting, FirstSetupStage.Admin), "再開規則：他の利用者のトークンは数えない");
        }
        {
            // 判定できない・不整合は関与しない（初期化待ちホストを立てない。起動時検証は既存の経路に任せる）。
            var l = New("b-orphan", withDatabase: true); await AddUser(l, "orphan", bootstrap: true);
            Check(Is(await l.Startup().PlanAfterMigrationAsync(), FirstSetupPath.NotApplicable), "不整合（特権アカウントだけで待機の印なし）は関与しない");
            var broken = New("b-broken", withDatabase: true);
            using (var c = new SqliteConnection(ProductStorage.ConnectionString(broken.Db))) { c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "DROP TABLE SiteStates;"; cmd.ExecuteNonQuery(); }
            Check(Is(await broken.Startup().PlanAfterMigrationAsync(), FirstSetupPath.NotApplicable), "表が無い（読めない）DBは関与しない");
        }
    }

    // ---- 初期化待ちホスト（in-process） ------------------------------------------------------------------------------

    sealed record Resp(int Status, string Body, string? ContentType, string? RetryAfter, string? Csp);

    sealed class HostRun : IAsyncDisposable
    {
        public readonly CancellationTokenSource Stop = new();
        public Task<bool> Run = Task.FromResult(false);
        public int Port;
        public readonly StringWriter Err = new();
        public readonly List<string> Bodies = [];
        readonly HttpClient http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };

        public async Task<Resp> Send(HttpMethod method, string path, bool https = true, string host = "localhost:19881", string? body = null)
        {
            using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{Port}{path}");
            request.Headers.Host = host;
            if (https) { request.Headers.Add("X-Forwarded-Proto", "https"); request.Headers.Add("X-Forwarded-For", "127.0.0.1"); }
            if (method == HttpMethod.Post) request.Headers.Add("Origin", Origin);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Bodies.Add(text);
            return new((int)response.StatusCode, text, response.Content.Headers.ContentType?.MediaType,
                response.Headers.RetryAfter?.ToString(), response.Headers.TryGetValues("Content-Security-Policy", out var csp) ? csp.FirstOrDefault() : null);
        }

        public async Task<bool> StopAsync()
        {
            Stop.Cancel();
            return await Run.WaitAsync(TimeSpan.FromSeconds(60));
        }

        public async ValueTask DisposeAsync()
        {
            Stop.Cancel();
            try { await Run.WaitAsync(TimeSpan.FromSeconds(60)); } catch (Exception) { }
            http.Dispose();
        }
    }

    static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    static async Task<HostRun> Start(FirstSetupStartup startup, Func<Task<FirstSetupPlan>> plan)
    {
        var h = new HostRun { Port = FreePort() };
        h.Run = Task.Run(() => FirstSetupHost.RunStartupAsync(["--urls", $"http://127.0.0.1:{h.Port}"], startup, plan, p => new { schema = 1, probe = p }, TextWriter.Synchronized(h.Err), h.Stop.Token));
        for (var n = 0; n < 200; n++) {
            if (h.Run.IsCompleted) return h;
            if (h.Err.ToString().Contains("SEM_SETUP_CODE code=", StringComparison.Ordinal)) return h; // PR②：待機の行の直後にコードの行
            await Task.Delay(50);
        }
        throw new Exception("first-setup: 初期化待ちホストが起動しません");
    }

    static string[] Lines(StringWriter w) => w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    // PR②：コードの行は値が毎回変わるので形だけを比べる（値は FirstSetupCodeChecks.cs が検査する）。
    static string[] Shape(StringWriter w) => Lines(w).Select(x => System.Text.RegularExpressions.Regex.Replace(x, "^SEM_SETUP_CODE code=[0-9A-Z]{4}(-[0-9A-Z]{4}){3} ", "SEM_SETUP_CODE code=* ")).ToArray();

    static void NoLeak(Layout l, HostRun h, string label)
    {
        var texts = h.Bodies.Append(h.Err.ToString()).ToArray();
        Check(texts.All(x => !x.Contains(Sentinel) && !x.Contains(l.Dir) && !x.Contains(root) && !x.Contains('/' + "data") && !x.Contains("example.invalid") && !x.Contains("Exception")),
            label + "：応答・ログにパス・番兵・利用者情報・例外本文なし");
    }

    static async Task Hosts()
    {
        {
            // 段階A：lease を保持して待機し、HTTPの面は 8章の PR① の範囲だけ。作成操作は無い。
            var l = New("host-a"); var s = l.Startup();
            await using var h = await Start(s, () => s.PlanBeforeMigrationAsync());
            Check(!h.Run.IsCompleted && Shape(h.Err).SequenceEqual(["SEM_SETUP_WAITING stage=storage", "SEM_SETUP_CODE code=* generation=1 expiresInMinutes=30"]), "段階A：初期化待ちホストが立ち、ログは SEM_SETUP_WAITING stage=storage（コードなし）と SEM_SETUP_CODE の2行だけ");
            Check(Directory.Exists(l.Data) && (File.GetUnixFileMode(l.Data) & ~Dir700) == 0, "段階A：data を 0700 で作って待機");
            var busy = false; try { using var other = StorageLease.Acquire(l.Data); } catch (InvalidOperationException) { busy = true; }
            Check(busy, "待機中は lease を保持（他のプロセスは busy）");
            var envMap = new Dictionary<string, string> { ["SEM_APPLICATION_MODE"] = "authenticated", ["SEM_AUTH_ORIGIN"] = Origin, ["SEM_AUTH_DATABASE"] = l.Db, ["SEM_AUTH_KEYS_DIRECTORY"] = l.Keys, ["SEM_AUTH_BACKUP_DIRECTORY"] = l.Backup };
            var o = new StringWriter(); var e = new StringWriter();
            var code = await HostOperator.RunAsync(["init-storage", "--confirm"], k => envMap.GetValueOrDefault(k), o, e, new HostOperatorEnvironment(InitStorage: NotRoot));
            Check(code != 0 && e.ToString().Contains("reason=busy", StringComparison.Ordinal) && !File.Exists(l.Db) && !Directory.Exists(l.Keys), "待機中の CLI init-storage --confirm は busy で何も作らない");

            var ready = await h.Send(HttpMethod.Get, "/health/ready", https: false);
            Check(ready.Status == 503 && JsonDocument.Parse(ready.Body).RootElement.GetProperty("status").GetString() == FirstSetupStartup.Pending, "/health/ready は 503 setup-pending");
            Check((await h.Send(HttpMethod.Get, "/health/ready?x=1", https: false)).Status == 400, "/health/ready の不明なクエリは 400");
            Check((await h.Send(HttpMethod.Get, "/health/live", https: false)).Status == 200, "/health/live は 200");
            Check((await h.Send(HttpMethod.Get, "/api/version", https: false)).Status == 200, "/api/version は既存どおり");
            var page = await h.Send(HttpMethod.Get, "/");
            var screen = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ProductUI", "first-setup.html"));
            Check(page.Status == 503 && page.ContentType == "text/html" && page.Body == screen && page.RetryAfter == MaintenanceHost.RetryAfterSeconds && page.Csp == FirstSetupHost.ScreenContentSecurityPolicy,
                "GET / は初期設定の画面（503・Retry-After・CSP。コード・未初期化の詳細・パスを出さない）");
            Check((await h.Send(HttpMethod.Get, "/account/setup")).Body == screen, "他の画面GETも同じ画面");
            var view = await h.Send(HttpMethod.Get, FirstSetupHost.ScriptRoute);
            Check(view.Status == 200 && view.ContentType == "text/javascript" && view.Body == File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ProductUI", "first-setup-view.js")) && view.Csp == FirstSetupHost.ScreenContentSecurityPolicy,
                "GET /assets/first-setup-view.js は画面のscript（200）");
            var plain = await h.Send(HttpMethod.Get, "/", https: false);
            Check(plain.Status == 503 && plain.Body == MaintenanceHost.Page && plain.Csp == MaintenanceHost.ContentSecurityPolicy, "平文HTTPの直接アクセスには画面を配らず、汎用の固定文のまま");
            var state = await h.Send(HttpMethod.Get, FirstSetupHost.StateRoute);
            Check(state.Status == 200 && state.Body == "{\"stage\":\"code\"}", "GET /api/first-setup/state は段階語だけ（セッション前は code）");
            Check((await h.Send(HttpMethod.Get, FirstSetupHost.StateRoute, https: false)).Status == 404, "state：平文HTTP（直接の接続）には存在を示さない（404）");
            Check((await h.Send(HttpMethod.Get, FirstSetupHost.StateRoute, host: "evil.invalid")).Status == 404, "state：公開Originでない Host は 404");
            Check((await h.Send(HttpMethod.Get, FirstSetupHost.StateRoute + "?x=1")).Status == 404, "state：クエリつきは 404");
            // コード検証・CSRF・再発行（PR②）は FirstSetupCodeChecks.cs、DB・鍵の作成（PR③）は FirstSetupStorageChecks.cs、管理者の作成（PR④）は FirstSetupAdminChecks.cs。通常APIは無い。
            var storageWithoutSession = await h.Send(HttpMethod.Post, FirstSetupHost.StorageRoute, body: "{\"operationId\":\"" + new string('a', 32) + "\"}");
            Check(storageWithoutSession.Status == 403 && storageWithoutSession.Body == "{\"code\":\"session\"}", "DB・鍵の作成（PR③）は限定セッション必須（なしは 403 session）");
            var adminWithoutSession = await h.Send(HttpMethod.Post, FirstSetupHost.AdminRoute, body: "{\"operationId\":\"" + new string('a', 32) + "\",\"email\":\"x@example.invalid\",\"displayName\":\"x\",\"serviceName\":\"合成\"}");
            Check(adminWithoutSession.Status == 403 && adminWithoutSession.Body == "{\"code\":\"session\"}", "管理者の作成（PR④）は限定セッション必須（なしは 403 session）");
            foreach (var (method, path) in new[] { (HttpMethod.Get, FirstSetupHost.AdminRoute),
                         (HttpMethod.Post, FirstSetupHost.StateRoute), (HttpMethod.Get, FirstSetupHost.CodeRoute), (HttpMethod.Post, FirstSetupHost.CsrfRoute), (HttpMethod.Get, "/api/events"), (HttpMethod.Post, "/api/setup/confirm") }) {
                var r = await h.Send(method, path, body: method == HttpMethod.Post ? "{}" : null);
                Check(r.Status == 503 && r.Body == "{\"reason\":\"maintenance\"}", "作成操作・通常API・別メソッドは無い（" + method + " " + path + " は 503 maintenance）");
            }
            Check(!File.Exists(l.Db) && !Directory.Exists(l.Keys) && !Directory.Exists(l.Backup) && Directory.GetFileSystemEntries(l.Data).Select(Path.GetFileName).SequenceEqual(["sem.runtime.lock"]),
                "段階A：待機中に DB・鍵・保全先を作らない（data には lock だけ）");
            Check(!await h.StopAsync() && Environment.ExitCode != 1, "停止要求で終わる（通常起動へ進まない・拒否扱いにしない）");
            using (StorageLease.Acquire(l.Data)) Check(true, "停止後は lease を手放す");
            NoLeak(l, h, "段階A");
        }
        {
            // 段階B：DB はバイト不変、保全も作らない。待機中は製品のストレージ（setup-privileged などの CLI が使う）を開けない。
            var l = New("host-b", withDatabase: true); var before = Tree(l.Dir); var s = l.Startup();
            await using var h = await Start(s, () => s.PlanAfterMigrationAsync());
            Check(!h.Run.IsCompleted && Shape(h.Err).SequenceEqual(["SEM_SETUP_WAITING stage=admin", "SEM_SETUP_CODE code=* generation=1 expiresInMinutes=30"]), "段階B：初期化待ちホストが立ち、ログは SEM_SETUP_WAITING stage=admin と SEM_SETUP_CODE の2行だけ");
            var rejected = false; try { using var storage = await ProductStorage.OpenAsync(l.Product); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "待機中は製品のストレージを開けない（CLI の setup-privileged は storage-not-ready）");
            var ready = await h.Send(HttpMethod.Get, "/health/ready", https: false);
            Check(ready.Status == 503 && ready.Body.Contains(FirstSetupStartup.Pending, StringComparison.Ordinal), "段階B：/health/ready は 503 setup-pending");
            Check((await h.Send(HttpMethod.Get, FirstSetupHost.StateRoute)).Body == "{\"stage\":\"code\"}", "段階B：state は code");
            Check(!await h.StopAsync(), "段階B：停止要求で終わる");
            SqliteConnection.ClearAllPools();
            Check(Tree(l.Dir).Replace("|data/sem.runtime.lock:" + Convert.ToHexStringLower(SHA256.HashData([])), "") == before, "段階B：DB・鍵・保全先は不変（増えたのは lock ファイルだけ）");
            NoLeak(l, h, "段階B");
        }
        {
            // 初期化済み：ホストを立てず、次の起動処理へ進む（/api/first-setup/* は存在しない）。
            var l = New("host-done", withDatabase: true); await AddUser(l, "admin", admin: true); var s = l.Startup();
            var h = await Start(s, () => s.PlanAfterMigrationAsync());
            Check(h.Run.IsCompleted && await h.Run && h.Err.ToString() == "", "初期化済み：初期化待ちホストを立てず、通常起動へ進む（出力なし）");
            using (StorageLease.Acquire(l.Data)) Check(true, "初期化済み：lease を持ち続けない");
            await h.DisposeAsync();
            var d = New("host-disabled"); var ds = d.Startup(disabled: true);
            var hd = await Start(ds, () => ds.PlanBeforeMigrationAsync());
            Check(hd.Run.IsCompleted && await hd.Run && hd.Err.ToString() == "" && !Directory.Exists(d.Data), "SEM_SETUP_WEB=disabled：関与せず既存の判定へ（従来どおり database-missing で拒否）");
            await hd.DisposeAsync();
        }
        {
            // 配置の誤り：SEM_SETUP_UNAVAILABLE reason=<語> を1行加えて従来どおり拒否（値・パスなし）。
            var l = New("host-keys"); Directory.CreateDirectory(l.Keys, Dir700); File.WriteAllText(Path.Combine(l.Keys, "key-x.xml"), "<key/>"); var s = l.Startup();
            Environment.ExitCode = 0;
            var h = await Start(s, () => s.PlanBeforeMigrationAsync());
            Check(h.Run.IsCompleted && !await h.Run && Environment.ExitCode == 1 && Lines(h.Err).SequenceEqual(["SEM_SETUP_UNAVAILABLE reason=keys-present", "SEM_PRODUCT_STARTUP_REJECTED"]),
                "配置の誤り：SEM_SETUP_UNAVAILABLE reason=keys-present と SEM_PRODUCT_STARTUP_REJECTED（終了コード1）");
            NoLeak(l, h, "配置の誤り");
            await h.DisposeAsync();
            Environment.ExitCode = 0;
            // busy：別のプロセス（CLI の初期化など）が lease を保持していれば立てずに拒否する。
            var b = New("host-busy"); Directory.CreateDirectory(b.Data, Dir700); var bs = b.Startup();
            using (StorageLease.Acquire(b.Data)) {
                var hb = await Start(bs, () => bs.PlanBeforeMigrationAsync());
                Check(hb.Run.IsCompleted && !await hb.Run && Environment.ExitCode == 1 && Lines(hb.Err).SequenceEqual(["SEM_SETUP_UNAVAILABLE reason=busy", "SEM_PRODUCT_STARTUP_REJECTED"]),
                    "lease 保持中（busy）：立てずに拒否");
                await hb.DisposeAsync();
            }
            Environment.ExitCode = 0;
        }
    }
}
