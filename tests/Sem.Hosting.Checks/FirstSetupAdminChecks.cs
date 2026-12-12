using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Identity;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Hosting;
using Sem.Web.Data;
using Sem.Web.Runtime;

// 初回設定のWeb化 PR④（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.2④⑤・3.4・5章・9章④）：初期化待ちホストからの「初期管理者の作成」と、同じプロセスでの通常起動への移行の検査。
// 製品と同じ初期化待ちホスト（FirstSetupHost.cs・FirstSetupGate.cs・FirstSetupStorage.cs を同じソースでコンパイル）を in-process で起動し、
// 起動ログの SEM_SETUP_CODE 行から読んだコードで限定セッションを得て（検査の出力にはコードを出さない）、POST /api/first-setup/admin を確かめる。
// メールは記録用の送信器（MailFactory。実SMTPへ接続しない）、宛先は example.invalid の合成アドレスだけ。合成の一時ディレクトリ（番兵入りのパス）だけを使い、実DB・鍵・volume には触れない。
// パスキー登録（UV必須）→complete で Initialized=1 になることは、Web 発行（psw:）のトークンで tests/Sem.PrivilegedSetup.Checks が確かめる（製品と同じ公開API）。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static class FirstSetupAdminChecks
{
    const string Sentinel = "SENTINEL-fs4m2q"; // パスへ混ぜ、出力・応答へ漏れないことを確かめる番兵
    const string Origin = "https://localhost:19884";
    const string HostHeader = "localhost:19884";
    const string DisplayName = "合成 管理者";
    static readonly Regex CodeLine = new("^SEM_SETUP_CODE code=(?<c>[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}) generation=[0-9]+ expiresInMinutes=30$", RegexOptions.CultureInvariant);
    // ログの行は固定語だけ（コードの行を除く）。PR④で SEM_SETUP_ADMIN と SEM_SETUP_DONE の行が加わる。
    static readonly Regex Fixed = new("^(SEM_SETUP_WAITING stage=(storage|admin)|SEM_SETUP_CODE_ACCEPTED generation=[0-9]+|SEM_SETUP_CODE_INVALIDATED generation=[0-9]+ reason=(expired|attempts|session-ended)" +
        "|SEM_SETUP_STORAGE result=initialized migrations=[0-9]+ snapshot=[A-Za-z0-9-]+|SEM_SETUP_ADMIN result=pending mail=(sent|browser|failed)( reissued=yes)?" +
        "|SEM_SETUP_ADMIN result=rejected reason=[a-z-]+|SEM_SETUP_ADMIN result=failed|SEM_SETUP_DONE|SEM_SETUP_UNAVAILABLE reason=[a-z-]+|SEM_PRODUCT_STARTUP_REJECTED)$", RegexOptions.CultureInvariant);
    static readonly Regex Token = new("^[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant);
    static readonly UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    static int checks;
    static string root = "";
    static readonly List<string> AllOutput = [];   // 全ての応答本文・ログ（漏えいの検査用。トークンを返した応答は TokenBodies へ分ける）
    static readonly List<string> TokenBodies = [];  // トークンを返した応答本文（このトークンは1回だけ返してよい）
    static readonly List<string> Secrets = [];      // 入力したメールアドレス・発行されたトークン
    static void Check(bool ok, string label) { if (!ok) throw new Exception("first-setup-admin: " + label); checks++; }

    public static async Task RunAsync()
    {
        checks = 0; AllOutput.Clear(); TokenBodies.Clear(); Secrets.Clear();
        root = Path.Combine(Path.GetTempPath(), "sem-first-setup-admin-" + Sentinel + "-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root, Dir700);
        var exitCode = Environment.ExitCode;
        try {
            await StageABrowser();
            await Boundary();
            await MailSent();
            await MailFailure();
            await Expired();
            await PendingElsewhere();
            await Concurrency();
            await AlreadyAdmin();
            await AlreadyInitialized();
            NoLeak();
        } finally {
            Environment.ExitCode = exitCode;
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (Exception) { }
        }
        Console.WriteLine($"初回設定の初期管理者の作成と通常起動への移行（PR④） {checks}検査: 成功（合成の一時配置・合成メール・記録用送信器のみ。コード・トークンは出力しない）");
    }

    // ---- 合成の配置・送信器と初期化待ちホスト ------------------------------------------------------------------------------

    sealed class Layout
    {
        public string Dir = "", Data = "", Keys = "", Backup = "", Db = "";
        public bool Mail;
        public ProductSettings Product => new(Db, Backup, new AuthenticationSettings(Origin, Keys, [IPAddress.Loopback]),
            Mail ? new MailSettings("smtp.example.invalid", 587, MailSecurity.StartTls, "sem@example.invalid", null, null) : null);
    }

    static Layout New(string tag, bool mail = false)
    {
        var dir = Path.Combine(root, tag); Directory.CreateDirectory(dir, Dir700);
        var l = new Layout { Dir = dir, Data = Path.Combine(dir, "data"), Mail = mail };
        l.Keys = Path.Combine(l.Data, "keys"); l.Backup = Path.Combine(dir, "backup"); l.Db = Path.Combine(l.Data, "sem.sqlite");
        return l;
    }

    // 段階Bの雛形：CLI と同じ初期化器で DB・鍵・保全先を作る（利用者・SiteStates は作らない）。
    static async Task<Layout> NewStageB(string tag, bool mail = false)
    {
        var l = New(tag, mail);
        var made = await ProductStorageInitializer.InitializeAsync(l.Product, new StorageInitHooks(TreatAsRoot: false));
        Check(made.Outcome == StorageInitOutcome.Initialized, "段階Bの雛形（" + tag + "）");
        SqliteConnection.ClearAllPools();
        return l;
    }

    sealed class FakeMail : ISemEmailSender
    {
        public readonly List<OutgoingEmail> Sent = [];
        public EmailSendOutcome Outcome = EmailSendOutcome.Accepted;
        public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken ct) { lock (Sent) Sent.Add(mail); return Task.FromResult(Outcome); }
    }

    sealed record Resp(int Status, string Body, string[] SetCookies);

    sealed class Run : IAsyncDisposable
    {
        public readonly CancellationTokenSource Stop = new();
        public Task<bool> Task = System.Threading.Tasks.Task.FromResult(false);
        public readonly StringWriter Err = new();
        public Layout L = null!;
        public FirstSetupStartup Startup = null!;
        public readonly FakeMail Mail = new();
        public int Port;
        public Func<Task>? Released;                  // lease を手放した直後（作成の直前。同時要求の保持・割り込みの模擬）
        public string Auth = "", Csrf = "";
        readonly HttpClient http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(120) };

        public async Task<Resp> Send(HttpMethod method, string path, string? body = null, string? cookie = null, string? csrf = null, bool https = true)
        {
            using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{Port}{path}");
            request.Headers.Host = HostHeader;
            if (https) request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.40");
            if (method == HttpMethod.Post) request.Headers.Add("Origin", Origin);
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            lock (AllOutput) {
                if (text.Contains("\"token\":", StringComparison.Ordinal) && path == FirstSetupHost.AdminRoute) TokenBodies.Add(text); else AllOutput.Add(text);
                AllOutput.AddRange(response.Headers.Where(h => h.Key != "Set-Cookie").SelectMany(h => h.Value));
            }
            return new((int)response.StatusCode, text, response.Headers.TryGetValues("Set-Cookie", out var v) ? v.ToArray() : []);
        }

        public Task<Resp> Admin(string email, string name = DisplayName, string? op = null, string? cookie = null, string? csrf = null)
        {
            lock (Secrets) Secrets.Add(email.Trim().ToLowerInvariant());
            return Send(HttpMethod.Post, FirstSetupHost.AdminRoute, JsonSerializer.Serialize(new { operationId = op ?? Op(), email, displayName = name }), cookie ?? Auth, csrf ?? Csrf);
        }
        public Task<Resp> Storage() => Send(HttpMethod.Post, FirstSetupHost.StorageRoute, "{\"operationId\":\"" + Op() + "\"}", Auth, Csrf);
        public async Task<string> State() => (await Send(HttpMethod.Get, FirstSetupHost.StateRoute, cookie: Auth)).Body;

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
    static string[] AdminLines(Run r) => Lines(r.Err).Where(x => x.StartsWith("SEM_SETUP_ADMIN ", StringComparison.Ordinal)).ToArray();
    static string Op() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    static string Value(string setCookie) => setCookie.Split(';')[0];
    static string Email(string tag) => "first-setup-" + tag + "@example.invalid";

    /// <summary>初期化待ちホストを立て、コード（ログの行から）→限定セッション→CSRF まで進める。</summary>
    static async Task<Run> Start(Layout l, bool stageB, bool verify = true)
    {
        var r = new Run { L = l, Port = FreePort() };
        r.Startup = new FirstSetupStartup(l.Product, false) {
            InitHooks = new StorageInitHooks(TreatAsRoot: false),
            AfterLeaseReleased = () => r.Released?.Invoke() ?? Task.CompletedTask,
            MailFactory = _ => r.Mail,
        };
        var startup = r.Startup;
        var err = TextWriter.Synchronized(r.Err);
        r.Task = Task.Run(() => FirstSetupHost.RunStartupAsync(["--urls", $"http://127.0.0.1:{r.Port}"], startup,
            () => stageB ? startup.PlanAfterMigrationAsync() : startup.PlanBeforeMigrationAsync(), p => new { schema = 1, probe = p }, err, r.Stop.Token));
        for (var n = 0; ; n++) {
            if (r.Task.IsCompleted) throw new Exception("first-setup-admin: 初期化待ちホストが終了しました");
            if (r.Err.ToString().Contains("SEM_SETUP_CODE code=", StringComparison.Ordinal)) break;
            if (n > 400) throw new Exception("first-setup-admin: 初期化待ちホストが起動しません");
            await Task.Delay(50);
        }
        Check(Lines(r.Err)[0] == "SEM_SETUP_WAITING stage=" + (stageB ? "admin" : "storage"), "初期化待ちホストが段階" + (stageB ? "B" : "A") + "で立つ");
        if (!verify) return r;
        var code = Lines(r.Err).Select(x => CodeLine.Match(x)).Last(m => m.Success).Groups["c"].Value;
        var ok = await r.Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"" + code + "\"}");
        Check(ok.Status == 204, "コードで限定セッションを得る");
        var session = Value(ok.SetCookies.Single(c => c.StartsWith(FirstSetupHost.SessionCookie + "=", StringComparison.Ordinal)));
        var csrf = await r.Send(HttpMethod.Get, FirstSetupHost.CsrfRoute, cookie: session);
        r.Csrf = JsonDocument.Parse(csrf.Body).RootElement.GetProperty("token").GetString()!;
        r.Auth = session + "; " + Value(csrf.SetCookies.Single(c => c.StartsWith(FirstSetupHost.CsrfCookie + "=", StringComparison.Ordinal)));
        return r;
    }

    static bool LeaseHeld(Layout l)
    {
        try { using var probe = StorageLease.Acquire(l.Data); return false; } catch (InvalidOperationException) { return true; }
    }

    static bool PortFree(int port)
    {
        try { var x = new TcpListener(IPAddress.Loopback, port); x.Start(); x.Stop(); return true; } catch (SocketException) { return false; }
    }

    static async Task<bool> Opens(Layout l)
    {
        try { using var storage = await ProductStorage.OpenAsync(l.Product); return true; } catch (InvalidOperationException) { return false; }
    }

    static ApplicationDbContext Db(Layout l) => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(ProductStorage.ConnectionString(l.Db)).Options);

    sealed record Snapshot(ApplicationUser[] Users, SiteState? Site, EmailTicket[] Tickets);

    static async Task<Snapshot> Read(Layout l)
    {
        await using var db = Db(l);
        var s = new Snapshot(await db.Users.AsNoTracking().OrderBy(u => u.Id).ToArrayAsync(), await db.SiteStates.AsNoTracking().SingleOrDefaultAsync(), await db.EmailTickets.AsNoTracking().ToArrayAsync());
        SqliteConnection.ClearAllPools();
        return s;
    }

    static async Task<bool> Proceeds(Run r)
    {
        var done = await r.Task.WaitAsync(TimeSpan.FromSeconds(60));
        return done;
    }

    // ---- 段階A→DB・鍵→管理者（メール未設定＝ブラウザーへトークン）→通常起動へ／落ちた後の再開 --------------------------------------

    static async Task StageABrowser()
    {
        var l = New("stage-a-browser");
        string token, userId, stamp;
        await using (var r = await Start(l, stageB: false)) {
            var early = await r.Admin(Email("early"));
            Check(early.Status == 409 && early.Body == "{\"code\":\"state\"}" && !File.Exists(l.Db), "段階A（DB・鍵の作成前）では管理者の作成を受け付けない（409 state）");
            Check((await r.Storage()).Status == 200 && await r.State() == "{\"stage\":\"admin\"}", "DB・鍵を作ると段階B（admin）");
            var exit = Environment.ExitCode;
            var ok = await r.Admin("  First-Setup-Browser@Example.Invalid ", "  " + DisplayName + "  ");
            var json = JsonDocument.Parse(ok.Body).RootElement;
            token = json.GetProperty("token").GetString()!; lock (Secrets) Secrets.Add(token);
            Check(ok.Status == 200 && json.EnumerateObject().Select(p => p.Name).SequenceEqual(["stage", "mail", "token"]) && json.GetProperty("stage").GetString() == "handoff" &&
                json.GetProperty("mail").GetString() == "browser" && Token.IsMatch(token), "メール未設定：200 handoff・mail=browser・トークン（この1回だけ）");
            Check(r.Mail.Sent.Count == 0, "メール未設定ではメールを送らない");
            Check(await Proceeds(r) && Environment.ExitCode == exit, "初期化待ちホストを止めて、起動を拒否せずに続きの起動へ進む（RunStartupAsync が真）");
            var lines = Lines(r.Err);
            Check(lines[^2..].SequenceEqual(["SEM_SETUP_ADMIN result=pending mail=browser", "SEM_SETUP_DONE"]), "ログ：SEM_SETUP_ADMIN result=pending mail=browser → SEM_SETUP_DONE");
            Check(r.Startup.HandedOff && (await r.Startup.PlanAfterMigrationAsync()).Path == FirstSetupPath.NotApplicable,
                "同じプロセスの続きの段階Bの判定は関与しない（通常起動へ渡す）");
            Check(PortFree(r.Port) && !LeaseHeld(l), "ポートと lease を手放している（製品ホストが同じポート・lease を使える）");
            Check(await Opens(l), "製品と同じ ProductStorage.OpenAsync で開ける（通常起動の前提）");
            var s = await Read(l);
            var u = s.Users.Single();
            userId = u.Id; stamp = u.SecurityStamp!;
            Check(u.Bootstrap && !u.IsAdmin && !u.Enabled && !u.EmailConfirmed && u.Email == "first-setup-browser@example.invalid" && u.NormalizedEmail == "FIRST-SETUP-BROWSER@EXAMPLE.INVALID" &&
                u.DisplayName == DisplayName, "特権アカウント（未有効・未確認・Bootstrap）を作る。メールは前後の空白を除き小文字へ正規化、表示名は前後の空白を除く");
            Check(s.Site is { Initialized: false } site && site.PendingAdminId == u.Id, "Initialized=0 のまま（パスキー登録の完了まで初期化済みにしない）・PendingAdminId");
            var t = s.Tickets.Single();
            Check(t.Id.StartsWith(PrivilegedSetupService.WebTicketPrefix, StringComparison.Ordinal) && !t.Used && t.Hash == PrivilegedSetupService.TokenHash(token) && !t.Id.Contains(token) && t.Hash != token,
                "Web 発行（psw:）の行にトークンのハッシュだけを保存");
            Check(t.Expires - DateTimeOffset.UtcNow.ToUnixTimeSeconds() is > 840 and <= 900 && s.Site!.PendingUntil - t.Expires == 2700, "トークンは端末表示と同じ15分・待機全体は＋45分");
            Check(Lines(r.Err).All(x => !x.Contains(token, StringComparison.Ordinal)), "トークンはログへ出ない（応答本文の1回だけ）");
        }
        // ④の後・ブラウザーがトークンを使う前に落ちた：次の起動は段階B（再開待ち）。再発行として同じ利用者行を更新し、旧トークンを無効にする。
        var next = await new FirstSetupStartup(l.Product, false).PlanAfterMigrationAsync();
        Check(next.Path == FirstSetupPath.Waiting && next.Stage == FirstSetupStage.Admin, "落ちた後の次の起動：Web 発行（psw:）だけが残る待機中は段階B（再開待ち）");
        await using (var r = await Start(l, stageB: true)) {
            var ok = await r.Admin(Email("resumed"), "合成 再開");
            var token2 = JsonDocument.Parse(ok.Body).RootElement.GetProperty("token").GetString()!; lock (Secrets) Secrets.Add(token2);
            Check(ok.Status == 200 && token2 != token && await Proceeds(r), "再開：再発行して新しいトークンを1回だけ渡し、通常起動へ進む");
            Check(Lines(r.Err)[^2..].SequenceEqual(["SEM_SETUP_ADMIN result=pending mail=browser reissued=yes", "SEM_SETUP_DONE"]), "ログ：reissued=yes");
            var s = await Read(l);
            var u = s.Users.Single();
            Check(u.Id == userId && u.SecurityStamp != stamp && u.Email == Email("resumed") && u.DisplayName == "合成 再開" && !u.Enabled, "同じ利用者行を更新（SecurityStamp を更新、宛先・表示名を差し替え）");
            Check(s.Tickets.Single(x => x.Hash == PrivilegedSetupService.TokenHash(token)).Used && s.Tickets.Count(x => !x.Used) == 1 &&
                s.Tickets.Single(x => !x.Used).Hash == PrivilegedSetupService.TokenHash(token2), "旧トークンは無効（Used）・有効なのは新しいトークンだけ");
        }
    }

    // ---- 限定セッション・CSRF・入力の境界 ----------------------------------------------------------------------------------

    static async Task Boundary()
    {
        var l = await NewStageB("boundary");
        await using var r = await Start(l, stageB: true);
        var session = r.Auth.Split("; ")[0]; var csrfCookie = r.Auth.Split("; ")[1];
        var body = JsonSerializer.Serialize(new { operationId = Op(), email = Email("boundary"), displayName = DisplayName });
        foreach (var (label, resp, status, word) in new (string, Func<Task<Resp>>, int, string)[] {
            ("限定セッションなし", () => r.Send(HttpMethod.Post, FirstSetupHost.AdminRoute, body, cookie: csrfCookie, csrf: r.Csrf), 403, "session"),
            ("Cookie なし", () => r.Send(HttpMethod.Post, FirstSetupHost.AdminRoute, body), 403, "session"),
            ("X-CSRF-TOKEN なし", () => r.Send(HttpMethod.Post, FirstSetupHost.AdminRoute, body, cookie: r.Auth), 400, "csrf"),
            ("CSRF Cookie なし", () => r.Send(HttpMethod.Post, FirstSetupHost.AdminRoute, body, cookie: session, csrf: r.Csrf), 400, "csrf"),
            ("トークン改変", () => r.Send(HttpMethod.Post, FirstSetupHost.AdminRoute, body, cookie: r.Auth, csrf: r.Csrf[..^2] + "xx"), 400, "csrf"),
            ("項目の欠落", () => r.Send(HttpMethod.Post, FirstSetupHost.AdminRoute, JsonSerializer.Serialize(new { operationId = Op(), email = Email("boundary") }), r.Auth, r.Csrf), 400, "input"),
            ("未知の項目", () => r.Send(HttpMethod.Post, FirstSetupHost.AdminRoute, JsonSerializer.Serialize(new { operationId = Op(), email = Email("boundary"), displayName = DisplayName, admin = "1" }), r.Auth, r.Csrf), 400, "input"),
            ("operationId が16進32桁でない", () => r.Admin(Email("boundary"), op: "not-hex"), 400, "input"),
            ("メールの形式", () => r.Admin("not-an-address"), 400, "invalid-input"),
            ("メールにドットの無いホスト", () => r.Admin("first-setup@localhost"), 400, "invalid-input"),
            ("メールが長すぎる", () => r.Admin(new string('a', 250) + "@example.invalid"), 400, "invalid-input"),
            ("メールに空白", () => r.Admin("first setup@example.invalid"), 400, "invalid-input"),
            ("表示名が空", () => r.Admin(Email("boundary"), "   "), 400, "invalid-input"),
            ("表示名が61字", () => r.Admin(Email("boundary"), new string('名', 61)), 400, "invalid-input"),
            ("表示名に制御文字", () => r.Admin(Email("boundary"), "合成\u0007管理者"), 400, "invalid-input"),
        }) {
            var x = await resp();
            Check(x.Status == status && x.Body == "{\"code\":\"" + word + "\"}", "admin の境界：" + label + " は " + status + " " + word);
        }
        Check((await r.Send(HttpMethod.Post, FirstSetupHost.AdminRoute, body, cookie: r.Auth, csrf: r.Csrf, https: false)).Status == 404, "admin：平文HTTPは 404");
        var wrongOrigin = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{r.Port}{FirstSetupHost.AdminRoute}") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        wrongOrigin.Headers.Host = HostHeader; wrongOrigin.Headers.Add("X-Forwarded-Proto", "https"); wrongOrigin.Headers.Add("Origin", "https://attacker.example.invalid");
        wrongOrigin.Headers.Add("Cookie", r.Auth); wrongOrigin.Headers.Add("X-CSRF-TOKEN", r.Csrf);
        using (var client = new HttpClient(new SocketsHttpHandler { UseCookies = false })) {
            using var x = await client.SendAsync(wrongOrigin);
            Check((int)x.StatusCode == 403 && await x.Content.ReadAsStringAsync() == "{\"code\":\"origin\"}", "admin：Origin 不一致は 403 origin");
        }
        var s = await Read(l);
        Check(s.Users.Length == 0 && s.Site is null && s.Tickets.Length == 0 && AdminLines(r).Length == 0 && LeaseHeld(l) && !r.Task.IsCompleted,
            "境界・入力で拒否した要求では何も作らず、作成も始めない（lease を保持して待機を続ける）");
    }

    // ---- メールを送れる配置：確認メール→通常起動へ ------------------------------------------------------------------------------

    static async Task MailSent()
    {
        var l = await NewStageB("mail-sent", mail: true);
        await using var r = await Start(l, stageB: true);
        var op = Op();
        var ok = await r.Admin(Email("mail"), op: op);
        Check(ok.Status == 200 && ok.Body == "{\"stage\":\"mail-sent\",\"mail\":\"sent\"}", "メールあり：200 mail-sent（トークン・宛先を返さない）");
        Check(await Proceeds(r) && Lines(r.Err)[^2..].SequenceEqual(["SEM_SETUP_ADMIN result=pending mail=sent", "SEM_SETUP_DONE"]) && r.Startup.HandedOff,
            "確認メールを送ったら通常起動へ進む（SEM_SETUP_ADMIN mail=sent → SEM_SETUP_DONE）");
        var mail = r.Mail.Sent.Single();
        var link = Regex.Match(mail.TextBody, "https://localhost:19884/#/account/setup\\?token=(?<t>[A-Za-z0-9_-]{43})\\n");
        Check(mail.Recipient == Email("mail") && link.Success && mail.Subject == "SEM 初期設定のご案内", "確認メールは入力した宛先へ1通・リンクは設定済みOriginから（mode=terminal なし）");
        var token = link.Groups["t"].Value; lock (Secrets) Secrets.Add(token);
        var s = await Read(l);
        var t = s.Tickets.Single();
        Check(!t.Id.StartsWith("ps", StringComparison.Ordinal) && !t.Used && t.Hash == PrivilegedSetupService.TokenHash(token) && s.Site!.PendingUntil == t.Expires &&
            t.Expires - DateTimeOffset.UtcNow.ToUnixTimeSeconds() is > 3500 and <= 3600, "メールのリンクは CLI のメールと同じ行（接頭辞なし・1時間）");
        Check(s.Users.Single() is { Bootstrap: true, Enabled: false, IsAdmin: false } && s.Site is { Initialized: false }, "Initialized=0 のまま（確認＋パスキー登録で初めて初期化済み）");
        Check((await new FirstSetupStartup(l.Product, false).PlanAfterMigrationAsync()).Path == FirstSetupPath.NotApplicable,
            "次の起動でも、有効なメールのリンクがある間は通常起動（初期化待ちホストを立てない）");
        Check(!LeaseHeld(l) && await Opens(l), "lease を手放し、製品の OpenAsync で開ける");
    }

    // ---- 送信失敗：そのリンクを無効にして②へ戻り、再試行は再発行 ------------------------------------------------------------------

    static async Task MailFailure()
    {
        var l = await NewStageB("mail-failure", mail: true);
        await using var r = await Start(l, stageB: true);
        r.Mail.Outcome = EmailSendOutcome.PermanentFailure;
        var x = await r.Admin(Email("fail"));
        Check(x.Status == 502 && x.Body == "{\"code\":\"mail-failed\"}" && AdminLines(r).SequenceEqual(["SEM_SETUP_ADMIN result=pending mail=failed"]), "送信失敗：502 mail-failed（ログ mail=failed）");
        var s = await Read(l);
        Check(s.Users.Length == 1 && s.Tickets.Single().Used, "作成は取り消さないが、届かなかったリンクは無効にする");
        Check(await r.State() == "{\"stage\":\"admin\"}" && LeaseHeld(l) && !r.Task.IsCompleted, "②（admin）へ戻り、lease を持ち直して待機を続ける");
        Check((await new FirstSetupStartup(l.Product, false).PlanAfterMigrationAsync()).Path == FirstSetupPath.Waiting, "この時点で落ちても次の起動は段階B（有効なリンクが無い）");
        r.Mail.Outcome = EmailSendOutcome.Accepted;
        var ok = await r.Admin(Email("fail"));
        Check(ok.Status == 200 && ok.Body == "{\"stage\":\"mail-sent\",\"mail\":\"sent\"}" && await Proceeds(r), "再試行で送れたら通常起動へ");
        Check(AdminLines(r)[^1] == "SEM_SETUP_ADMIN result=pending mail=sent reissued=yes" && (await Read(l)).Users.Length == 1 && r.Mail.Sent.Count == 2, "再試行は同じ利用者行の再発行");
    }

    // ---- 待機の期限切れ（どの経路でも）：段階Bで再発行 --------------------------------------------------------------------------

    static async Task Expired()
    {
        var l = await NewStageB("expired", mail: true);
        string first;
        await using (var r = await Start(l, stageB: true)) {
            Check((await r.Admin(Email("expired"))).Status == 200 && await Proceeds(r), "メールのリンクを発行して通常起動へ");
            first = Regex.Match(r.Mail.Sent.Single().TextBody, "token=(?<t>[A-Za-z0-9_-]{43})").Groups["t"].Value; lock (Secrets) Secrets.Add(first);
        }
        Check((await new FirstSetupStartup(l.Product, false).PlanAfterMigrationAsync()).Path == FirstSetupPath.NotApplicable, "期限内は通常起動");
        // 期限切れを合成する（待機全体とリンクの期限を過去へ。時計は進めない）。
        using (var c = new SqliteConnection(ProductStorage.ConnectionString(l.Db))) {
            c.Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE \"SiteStates\" SET \"PendingUntil\" = 1; UPDATE \"EmailTickets\" SET \"Expires\" = 1;"; cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        Check((await new FirstSetupStartup(l.Product, false).PlanAfterMigrationAsync()) is { Path: FirstSetupPath.Waiting, Stage: FirstSetupStage.Admin }, "待機の期限切れは段階B");
        await using (var r = await Start(l, stageB: true)) {
            var ok = await r.Admin(Email("expired"));
            Check(ok.Status == 200 && await Proceeds(r) && AdminLines(r).SequenceEqual(["SEM_SETUP_ADMIN result=pending mail=sent reissued=yes"]), "期限切れの後は再発行（新しい確認メール）");
            var second = Regex.Match(r.Mail.Sent.Single().TextBody, "token=(?<t>[A-Za-z0-9_-]{43})").Groups["t"].Value; lock (Secrets) Secrets.Add(second);
            var s = await Read(l);
            Check(second != first && s.Users.Length == 1 && s.Tickets.Single(t => t.Hash == PrivilegedSetupService.TokenHash(first)).Used && s.Site!.PendingUntil > 1, "旧リンクは無効・新しい期限");
        }
    }

    // ---- Web 発行以外の有効なリンクがある待機中：Web からは無効にしない（pending-exists） -----------------------------------------------

    static async Task PendingElsewhere()
    {
        var l = await NewStageB("pending-elsewhere");
        await using var r = await Start(l, stageB: true);
        // 待機の開始後に CLI 相当の発行（端末表示 pst:）が入った状態を合成する（製品では lease で排他されるので、二重の拒否の確認）。
        await using (var db = Db(l)) {
            var issued = await new PrivilegedSetupOperator(db, TimeProvider.System, new PrivilegedSetupOptions()).IssueAsync(Email("cli"), "合成 CLI", false, default, terminal: true);
            Check(issued.Result == PrivilegedSetupIssueResult.Created, "CLI 相当の端末表示の発行（合成）");
        }
        SqliteConnection.ClearAllPools();
        var before = await Read(l);
        var x = await r.Admin(Email("web"));
        Check(x.Status == 409 && x.Body == "{\"code\":\"pending-exists\"}" && AdminLines(r).SequenceEqual(["SEM_SETUP_ADMIN result=rejected reason=pending-exists"]), "有効な CLI のリンクがあれば 409 pending-exists");
        var after = await Read(l);
        Check(after.Users.Single().SecurityStamp == before.Users.Single().SecurityStamp && after.Tickets.Single().Used == false && after.Users.Single().Email == Email("cli"),
            "CLI のリンク・利用者行に触れない（無効化・差し替えをしない）");
        Check(await r.State() == "{\"stage\":\"admin\"}" && LeaseHeld(l) && !r.Task.IsCompleted, "②へ戻り、待機を続ける");
    }

    // ---- 同時要求：作成は1件だけ・トークンは1回だけ --------------------------------------------------------------------------------

    static async Task Concurrency()
    {
        var l = await NewStageB("concurrency");
        await using var r = await Start(l, stageB: true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        r.Released = async () => { reached.TrySetResult(); await release.Task; };
        var ops = Enumerable.Range(0, 8).Select(_ => Op()).ToArray();
        using var start = new Barrier(8);
        var sends = ops.Select((op, i) => Task.Run(() => { start.SignalAndWait(); return r.Admin(Email("race-" + i), op: op); })).ToArray();
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(60));
        for (var n = 0; n < 400 && sends.Count(t => t.IsCompleted) < 7; n++) await Task.Delay(25);
        var done = sends.Where(t => t.IsCompleted).Select(t => t.Result).ToArray();
        Check(done.Length == 7 && done.All(x => x.Status == 409 && x.Body == "{\"code\":\"busy\"}"), "同時に別の operationId 8件：7件は 409 busy、作成は1件だけ");
        var index = Array.FindIndex(sends, t => !t.IsCompleted);
        Check(await r.State() == "{\"stage\":\"applying\"}", "作成中：state は applying");
        Check((await r.Storage()).Body == "{\"code\":\"busy\"}", "作成中は DB・鍵の作成も busy");
        var resend = r.Admin(Email("race-" + index), op: ops[index]);
        await Task.Delay(200);
        Check(!resend.IsCompleted, "作成中の同じ operationId の再送は結果を待つ（新しく始めない）");
        release.SetResult();
        var first = await sends[index]; var second = await resend;
        var withToken = new[] { first, second }.Where(x => x.Body.Contains("\"token\":", StringComparison.Ordinal)).ToArray();
        foreach (var w in withToken) lock (Secrets) Secrets.Add(JsonDocument.Parse(w.Body).RootElement.GetProperty("token").GetString()!);
        Check(first.Status == 200 && second.Status == 200 && withToken.Length == 1 && new[] { first, second }.Count(x => x.Body == "{\"stage\":\"handoff\",\"mail\":\"browser\"}") == 1,
            "同じ operationId の2件はどちらも 200 だが、トークンを含むのは1件だけ");
        Check(await Proceeds(r) && AdminLines(r).Length == 1 && (await Read(l)).Users.Length == 1 && (await Read(l)).Tickets.Length == 1, "作成は1回だけ（ログ1行・利用者1人・トークン1つ）");
    }

    // ---- 既に管理者がいる・初期化済み：必ず拒否（起動判定に加えた二重の拒否）し、Web 経路を閉じて次の起動判定へ --------------------------------------

    static async Task AlreadyAdmin()
    {
        var l = await NewStageB("already-admin");
        await using var r = await Start(l, stageB: true);
        await using (var db = Db(l)) {
            db.Users.Add(new ApplicationUser { Id = "existing-admin", UserName = Email("admin"), Email = Email("admin"), SecurityStamp = "synthetic-stamp", DisplayName = "合成", Enabled = true, EmailConfirmed = true, IsAdmin = true });
            await db.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();
        var exit = Environment.ExitCode;
        var x = await r.Admin(Email("late"));
        Check(x.Status == 409 && x.Body == "{\"code\":\"admin-exists\"}", "全体管理者がいれば 409 admin-exists");
        Check(await Proceeds(r) && !r.Startup.HandedOff && Environment.ExitCode == exit && !Lines(r.Err).Contains("SEM_SETUP_DONE") &&
            AdminLines(r).SequenceEqual(["SEM_SETUP_ADMIN result=rejected reason=admin-exists"]), "初期化待ちを終え、起動を拒否せず次の起動判定へ（SEM_SETUP_DONE なし）");
        Check((await r.Startup.PlanAfterMigrationAsync()).Path == FirstSetupPath.NotApplicable && (await Read(l)).Users.Length == 1, "次の判定は通常起動・特権アカウントを作らない");
    }

    static async Task AlreadyInitialized()
    {
        var l = await NewStageB("already-initialized");
        await using var r = await Start(l, stageB: true);
        await using (var db = Db(l)) {
            db.SiteStates.Add(new SiteState { Id = 1, Name = PrivilegedSetupOperator.DefaultSiteName, Initialized = true });
            await db.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();
        var x = await r.Admin(Email("late2"));
        Check(x.Status == 409 && x.Body == "{\"code\":\"already-initialized\"}" && await Proceeds(r) && !r.Startup.HandedOff, "初期化済みなら 409 already-initialized・次の起動判定へ");
        Check((await r.Startup.PlanAfterMigrationAsync()).Path == FirstSetupPath.NotApplicable && (await Read(l)).Users.Length == 0, "次の判定は通常起動・利用者を作らない");
    }

    // ---- 漏えい：応答とログに秘密・入力・パス・例外本文が無い -------------------------------------------------------------------------

    static void NoLeak()
    {
        string[] texts; string[] tokenBodies; string[] secrets;
        lock (AllOutput) { texts = AllOutput.ToArray(); tokenBodies = TokenBodies.ToArray(); }
        lock (Secrets) secrets = Secrets.Where(x => x.Length > 0).Distinct().ToArray();
        var lines = texts.SelectMany(t => t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Where(x => x.StartsWith("SEM_", StringComparison.Ordinal)).ToArray();
        Check(lines.Length > 0 && lines.All(x => CodeLine.IsMatch(x) || Fixed.IsMatch(x)), "ログはコードの行と固定語の行だけ");
        var codes = lines.Select(x => CodeLine.Match(x)).Where(m => m.Success).Select(m => m.Groups["c"].Value).ToArray();
        var rest = texts.Select(t => string.Join("\n", t.Split('\n').Where(x => !CodeLine.IsMatch(x.Trim())))).ToArray();
        Check(rest.All(t => !t.Contains(Sentinel, StringComparison.Ordinal) && !t.Contains(root, StringComparison.Ordinal) && !t.Contains("Exception", StringComparison.Ordinal) &&
                !t.Contains("@example.invalid", StringComparison.OrdinalIgnoreCase) && !t.Contains("合成", StringComparison.Ordinal) && !t.Contains("198.51.100.", StringComparison.Ordinal) &&
                secrets.All(x => !t.Contains(x, StringComparison.OrdinalIgnoreCase)) && codes.All(c => !t.Contains(c, StringComparison.Ordinal) && !t.Contains(c.Replace("-", ""), StringComparison.Ordinal))),
            "応答・ログ（コード行とトークンを返した応答を除く）にメールアドレス・表示名・トークン・パス・番兵・例外本文・IP・コードが無い");
        Check(tokenBodies.Length >= 2 && tokenBodies.All(t => !t.Contains("@", StringComparison.Ordinal) && !t.Contains("合成", StringComparison.Ordinal) && !t.Contains(Sentinel, StringComparison.Ordinal)),
            "トークンを返した応答にも入力（メールアドレス・表示名）・パスは無い");
    }
}
