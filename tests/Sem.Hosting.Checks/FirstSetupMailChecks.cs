using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;
using Sem.Web.Runtime;

// 初回設定のメール先行 PR②（docs/auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md 4章）：初期化待ちホストの③（メール設定の保存・確認）と、④の一括有効化の検査。
// 製品と同じ初期化待ちホストを in-process で起動する。SMTPは loopback の偽サーバー（検査用の差し込み口 SetupMailProbeHooks。名前解決も差し替える）、
// ④の確認メールは記録用の送信器（MailFactory）。宛先・ホスト・資格情報は example.invalid の合成値だけ。合成の一時ディレクトリだけを使い、実DB・鍵・volume・実SMTPには触れない。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static class FirstSetupMailChecks
{
    const string Sentinel = "SENTINEL-fsm7r1";
    const string Origin = "https://localhost:19876";
    const string HostHeader = "localhost:19876";
    const string DisplayName = "合成 管理者";
    const string SmtpHost = "smtp-a.example.invalid", InternalHost = "internal.example.invalid";
    const string SmtpUser = "synthetic-user-q8", SmtpPassword = "  synthetic pass-w9  ";
    const string From = "sender-fsm@example.invalid", Recipient = "recipient-fsm@example.invalid";
    static readonly Regex CodeLine = new("^SEM_SETUP_CODE code=(?<c>[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}) generation=[0-9]+ expiresInMinutes=30$", RegexOptions.CultureInvariant);
    static readonly Regex Fixed = new("^(SEM_SETUP_WAITING stage=(storage|admin)|SEM_SETUP_CODE_ACCEPTED generation=[0-9]+|SEM_SETUP_CODE_INVALIDATED generation=[0-9]+ reason=(expired|attempts|session-ended)" +
        "|SEM_SETUP_STORAGE result=initialized migrations=[0-9]+ snapshot=[A-Za-z0-9-]+|SEM_SETUP_ADMIN result=pending mail=(sent|failed)( reissued=yes)?|SEM_SETUP_ADMIN result=failed" +
        "|SEM_SETUP_MAIL result=(accepted|address-rejected|connect-failed|tls-failed|auth-failed|rejected|timeout)|SEM_SETUP_MAIL_VERIFIED|SEM_SETUP_DONE)$", RegexOptions.CultureInvariant);
    static readonly Regex Link = new("https://localhost:19876/#mail-verify=(?<t>[A-Za-z0-9_-]+)", RegexOptions.CultureInvariant);
    static readonly UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    static int checks;
    static string root = "";
    static readonly List<string> AllOutput = [];
    static readonly List<string> Tokens = [];
    static void Check(bool ok, string label) { if (!ok) throw new Exception("first-setup-mail: " + label); checks++; }

    public static async Task RunAsync()
    {
        checks = 0; AllOutput.Clear(); Tokens.Clear();
        root = Path.Combine(Path.GetTempPath(), "sem-first-setup-mail-" + Sentinel + "-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root, Dir700);
        var exitCode = Environment.ExitCode;
        try {
            Parsing();
            await Boundary();
            await StageA();
            await SaveSends();
            await DoubleSubmit();
            await ProbeFailure();
            await SendLimit();
            await KeysUnreadable();
            await VerifyTokens();
            await SessionTime();
            await SessionEndDuringSend();
            await ResaveDuringSend();
            await AdminDuringResave();
            await SameOperationDifferentInput();
            await SessionEndWhileReadingBody();
            await VerifiedIsCopy();
            await AdminBundle();
            await AdminBundleExisting();
            await AdminBundleRollback();
            await AdminMailFailed();
            await EnvDoesNotSkipMailStep();
            await RestartLosesMail();
            NoLeak();
        } finally {
            Environment.ExitCode = exitCode;
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (Exception) { }
        }
        Console.WriteLine($"初回設定のメール設定の保存・確認と一括有効化（メール先行 PR②） {checks}検査: 成功（合成の一時配置・偽SMTP・記録用送信器のみ。コード・トークンは出力しない）");
    }

    // ---- 合成の配置・送信器・初期化待ちホスト -----------------------------------------------------------------------------

    sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        long ticks = start.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(TimeSpan d) => Interlocked.Add(ref ticks, d.Ticks);
    }

    sealed class Layout
    {
        public string Dir = "", Data = "", Keys = "", Backup = "", Db = "";
        public bool EnvironmentMail;
        public ProductSettings Product => new(Db, Backup, new AuthenticationSettings(Origin, Keys, [IPAddress.Loopback]),
            EnvironmentMail); // SEM_MAIL_* は読まない（有無だけ）
    }

    static Layout New(string tag, bool environmentMail = false)
    {
        var dir = Path.Combine(root, tag); Directory.CreateDirectory(dir, Dir700);
        var l = new Layout { Dir = dir, Data = Path.Combine(dir, "data"), EnvironmentMail = environmentMail };
        l.Keys = Path.Combine(l.Data, "keys"); l.Backup = Path.Combine(dir, "backup"); l.Db = Path.Combine(l.Data, "sem.sqlite");
        return l;
    }

    static async Task<Layout> NewStageB(string tag, bool environmentMail = false)
    {
        var l = New(tag, environmentMail);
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
        public readonly FakeMail Mail = new();
        public readonly ManualClock Clock = new(DateTimeOffset.UtcNow);
        public FakeSmtpServer Smtp = null!;
        public FirstSetupMail Held = null!;               // ホストが持つ③の保持（routes の口から取り出す）
        public Func<Task>? Resolving;                     // 名前解決の直前（送信中の保持・割り込みの模擬）
        public Func<Task>? ReadingBody;                   // ③の本文を読み始める直前（境界の検査の後。割り込みの模擬）
        public int Port;
        public string Auth = "", Csrf = "";
        readonly HttpClient http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };

        public async Task<Resp> Send(HttpMethod method, string path, string? body = null, string? cookie = null, string? csrf = null, bool https = true, string origin = Origin)
        {
            using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{Port}{path}");
            request.Headers.Host = HostHeader;
            if (https) request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.41");
            if (method == HttpMethod.Post) request.Headers.Add("Origin", origin);
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            lock (AllOutput) {
                if (!(path == FirstSetupHost.AdminRoute && text.Contains("\"token\":", StringComparison.Ordinal)) && path != FirstSetupHost.CsrfRoute) AllOutput.Add(text);
                AllOutput.AddRange(response.Headers.Where(h => h.Key != "Set-Cookie").SelectMany(h => h.Value));
            }
            return new((int)response.StatusCode, text, response.Headers.TryGetValues("Set-Cookie", out var v) ? v.ToArray() : []);
        }

        public Task<Resp> Post(string path, string body) => Send(HttpMethod.Post, path, body, Auth, Csrf);
        public Task<Resp> Save(string? op = null, string host = SmtpHost, object? port = null, string? username = SmtpUser, string? password = SmtpPassword, string recipient = Recipient) =>
            Post(FirstSetupHost.MailRoute, Settings(op, host, port, username, password, recipient));
        public Task<Resp> Verify(string token) => Post(FirstSetupHost.MailVerifyRoute, JsonSerializer.Serialize(new { token }));
        public Task<Resp> Admin(string email) => Post(FirstSetupHost.AdminRoute, JsonSerializer.Serialize(new { operationId = Op(), email, displayName = DisplayName }));
        public async Task<string> State() => (await Send(HttpMethod.Get, FirstSetupHost.StateRoute, cookie: Auth)).Body;

        /// <summary>偽SMTPが最後に受け取った1通の本文。</summary>
        public MimeMessage LastMessage()
        {
            string raw; lock (Smtp.Messages) raw = Smtp.Messages[^1];
            return MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(raw.Replace("\n", "\r\n"))));
        }

        public string LastToken()
        {
            var t = Link.Match(LastMessage().TextBody!).Groups["t"].Value;
            lock (Tokens) Tokens.Add(t);
            return t;
        }

        /// <summary>コード（ログの最後の行から）→限定セッション→CSRF。</summary>
        public async Task SignIn()
        {
            var code = Lines(Err).Select(x => CodeLine.Match(x)).Last(m => m.Success).Groups["c"].Value;
            var ok = await Send(HttpMethod.Post, FirstSetupHost.CodeRoute, "{\"code\":\"" + code + "\"}");
            Check(ok.Status == 204, "コードで限定セッションを得る");
            var session = Value(ok.SetCookies.Single(c => c.StartsWith(FirstSetupHost.SessionCookie + "=", StringComparison.Ordinal)));
            var csrf = await Send(HttpMethod.Get, FirstSetupHost.CsrfRoute, cookie: session);
            Csrf = JsonDocument.Parse(csrf.Body).RootElement.GetProperty("token").GetString()!;
            Auth = session + "; " + Value(csrf.SetCookies.Single(c => c.StartsWith(FirstSetupHost.CsrfCookie + "=", StringComparison.Ordinal)));
        }

        public async ValueTask DisposeAsync()
        {
            Stop.Cancel();
            try { await Task.WaitAsync(TimeSpan.FromSeconds(60)); } catch (Exception) { }
            lock (AllOutput) AllOutput.Add(Err.ToString());
            http.Dispose();
            await Smtp.DisposeAsync();
            SqliteConnection.ClearAllPools();
        }
    }

    /// <summary>最初の読取の前に待つ本文。</summary>
    sealed class HeldBody(Stream inner, Func<Task> wait) : Stream
    {
        bool waited;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!waited) { waited = true; await wait(); }
            return await inner.ReadAsync(buffer, ct);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>以後の割り込み口を1回分だけ止める。戻り値は「到達」と「解放」。</summary>
    static (Task Reached, Action Release) Hold(Action<Func<Task>> set)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        set(async () => { reached.TrySetResult(); await release.Task; });
        return (reached.Task.WaitAsync(TimeSpan.FromSeconds(30)), () => release.TrySetResult());
    }

    static string Settings(string? op = null, string host = SmtpHost, object? port = null, string? username = SmtpUser, string? password = SmtpPassword, string recipient = Recipient) =>
        JsonSerializer.Serialize(new { operationId = op ?? Op(), host, port = port ?? 587, security = "starttls", username = username ?? "", password = password ?? "", fromAddress = From, fromDisplayName = "SEM 合成", recipient });

    static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }
    static string[] Lines(StringWriter w) => w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    static string[] MailLines(Run r) => Lines(r.Err).Where(x => x.StartsWith("SEM_SETUP_MAIL", StringComparison.Ordinal)).ToArray();
    static string Op() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    static string Value(string setCookie) => setCookie.Split(';')[0];
    static string Email(string tag) => "first-setup-mail-" + tag + "@example.invalid";
    static bool Is(Resp r, int status, string body) => r.Status == status && r.Body == body;
    const string Accepted = "{\"stage\":\"mail-sent-verify\",\"result\":\"accepted\"}";
    const string VerifiedBody = "{\"stage\":\"admin\"}";
    const string Verification = "{\"code\":\"verification\"}";

    // 空きportを調べてから起動するため、並列実行の別プロセスが先に同じportを使うと、起動が拒否されて終わる（接続の競合）。

    // 起動の拒否（SEM_PRODUCT_STARTUP_REJECTED）で、まだ初期化待ちに入る前に終わったときだけ、新しいportで最大3回までやり直す。配置の誤りなら毎回同じく失敗する。

    static async Task<Run> Start(Layout l, bool stageB = true, string smtp = "accept")

    {

        for (var attempt = 1; ; attempt++)

        {

            try { return await StartOnce(l, stageB, smtp); }

            catch (Exception e) when (attempt < 3 && e.Message.Contains("初期化待ちホストが終了しました", StringComparison.Ordinal) && e.Message.Contains("SEM_PRODUCT_STARTUP_REJECTED", StringComparison.Ordinal)) { await Task.Delay(200); }

        }

    }


    static async Task<Run> StartOnce(Layout l, bool stageB = true, string smtp = "accept")
    {
        var r = new Run { Port = FreePort(), Smtp = new FakeSmtpServer(smtp) };
        var startup = new FirstSetupStartup(l.Product, false, r.Clock) {
            InitHooks = new StorageInitHooks(TreatAsRoot: false),
            MailFactory = _ => r.Mail,
        };
        var hooks = new SetupMailProbeHooks {
            AllowLoopback = true, Plaintext = true, PortMap = _ => r.Smtp.Port,
            Resolve = async (host, _) => {
                if (r.Resolving is { } wait) await wait();
                return [IPAddress.Parse(host == InternalHost ? "10.0.0.1" : "127.0.0.1")];
            },
        };
        var err = TextWriter.Synchronized(r.Err);
        r.Task = Task.Run(() => FirstSetupHost.RunStartupAsync(["--urls", $"http://127.0.0.1:{r.Port}"], startup,
            () => stageB ? startup.PlanAfterMigrationAsync() : startup.PlanBeforeMigrationAsync(), p => new { schema = 1, probe = p }, err, r.Stop.Token,
            routes: (app, _) => {
                r.Held = app.Services.GetRequiredService<FirstSetupMail>();
                app.Use(async (c, next) => {
                    if (r.ReadingBody is { } wait && c.Request.Path == FirstSetupHost.MailRoute) c.Request.Body = new HeldBody(c.Request.Body, wait);
                    await next(c);
                });
            }, mailProbe: hooks));
        for (var n = 0; ; n++) {
            if (r.Task.IsCompleted) throw new Exception("first-setup-mail: 初期化待ちホストが終了しました（" + HostExitDiagnostics.Describe(r.Task, r.Err) + "）");
            if (r.Err.ToString().Contains("SEM_SETUP_CODE code=", StringComparison.Ordinal)) break;
            if (n > 400) throw new Exception("first-setup-mail: 初期化待ちホストが起動しません");
            await Task.Delay(50);
        }
        await r.SignIn();
        return r;
    }

    static ApplicationDbContext Db(Layout l) => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(ProductStorage.ConnectionString(l.Db)).Options);

    sealed record Snapshot(ApplicationUser[] Users, SiteState? Site, EmailTicket[] Tickets, MailSettingsRevision[] Revisions, MailSettingsState? State, Audit[] Audits);

    static async Task<Snapshot> Read(Layout l)
    {
        await using var db = Db(l);
        var s = new Snapshot(await db.Users.AsNoTracking().ToArrayAsync(), await db.SiteStates.AsNoTracking().SingleOrDefaultAsync(), await db.EmailTickets.AsNoTracking().ToArrayAsync(),
            await db.MailSettingsRevisions.AsNoTracking().ToArrayAsync(), await db.MailSettingsStates.AsNoTracking().SingleOrDefaultAsync(), await db.Audits.AsNoTracking().ToArrayAsync());
        SqliteConnection.ClearAllPools();
        return s;
    }

    static string Unprotect(Layout l, byte[] value)
    {
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(l.Keys)).DisableAutomaticKeyGeneration();
        using var provider = services.BuildServiceProvider();
        return Encoding.UTF8.GetString(provider.GetRequiredService<IDataProtectionProvider>().CreateProtector(ConfiguredEmailSender.ProtectionPurpose).Unprotect(value));
    }

    static void Sql(Layout l, string sql)
    {
        using (var c = new SqliteConnection(ProductStorage.ConnectionString(l.Db))) { c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        SqliteConnection.ClearAllPools();
    }

    // ---- ③の入力の解析 --------------------------------------------------------------------------------------------------

    static void Parsing()
    {
        static string Field(string json)
        {
            using var doc = JsonDocument.Parse(json);
            try { MailSettingsRules.ParseFirstSetup(doc.RootElement); return "ok"; } catch (MailSettingsInputException e) { return e.Code; }
        }
        using (var doc = JsonDocument.Parse(Settings(op: new string('a', 32), recipient: "  " + Recipient + "  "))) {
            var (op, input) = MailSettingsRules.ParseFirstSetup(doc.RootElement);
            Check(op == new string('a', 32) && input.Host == SmtpHost && input.Port == 587 && input.Security == MailSecurity.StartTls && input.Username == SmtpUser &&
                input.Password == SmtpPassword && input.FromAddress == From && input.Recipient == Recipient, "解析：パスワードは前後の空白を保ち、他は前後の空白を除く");
            Check(input.ToString() == "SetupMailInput(redacted)", "入力の ToString は伏せる");
        }
        Check(Field(Settings(username: null, password: null)) == "ok", "認証なし（ユーザー名・パスワードとも空）");
        Check(Field(Settings(password: null)) == "password", "ユーザー名ありでパスワード空は password（引き継ぐ有効設定が無い）");
        Check(Field(Settings(username: null)) == "password", "ユーザー名なしでパスワードだけは password");
        Check(Field(Settings(recipient: "not-an-address")) == "recipient" && Field(Settings(recipient: "名前 <a@example.invalid>")) == "recipient" &&
            Field(Settings(recipient: new string('a', 250) + "@example.invalid")) == "recipient" && Field(Settings(recipient: "")) == "recipient", "recipient の形式・長さ");
        Check(Field(Settings(port: 25)) == "port" && Field(Settings(host: "localhost.")) == "host" && Field(Settings(op: new string('A', 32))) == "operationId" &&
            Field(Settings(op: new string('a', 33))) == "operationId" && Field(Settings(host: InternalHost).Replace("starttls", "none")) == "security", "port・host・operationId・security");
        Check(Field("[]") == "body" && Field("{}") == "body" && Field(Settings()[..^1] + ",\"credential\":\"x\"}") == "body" &&
            Field(Settings()[..^1] + ",\"host\":\"x.example.invalid\"}") == "body", "項目の欠落・余分・重複は body");
    }

    // ---- ③の境界 --------------------------------------------------------------------------------------------------------

    static async Task Boundary()
    {
        var l = await NewStageB("boundary");
        await using var r = await Start(l);
        var body = Settings();
        var session = r.Auth.Split("; ")[0]; var csrfCookie = r.Auth.Split("; ")[1];
        foreach (var route in new[] { FirstSetupHost.MailRoute, FirstSetupHost.MailVerifyRoute }) {
            Check((await r.Send(HttpMethod.Post, route, body, r.Auth, r.Csrf, https: false)).Status == 404, route + "：平文HTTPは 404");
            Check(Is(await r.Send(HttpMethod.Post, route, body, r.Auth, r.Csrf, origin: "https://attacker.example.invalid"), 403, "{\"code\":\"origin\"}"), route + "：Origin 不一致 403");
            Check(Is(await r.Send(HttpMethod.Post, route, body, csrfCookie, r.Csrf), 403, "{\"code\":\"session\"}"), route + "：セッションなし 403");
            Check(Is(await r.Send(HttpMethod.Post, route, body, r.Auth), 400, "{\"code\":\"csrf\"}"), route + "：CSRF なし 400");
            Check(Is(await r.Send(HttpMethod.Post, route, body, session, r.Csrf), 400, "{\"code\":\"csrf\"}"), route + "：CSRF Cookie なし 400");
        }
        Check((await r.Post(FirstSetupHost.MailRoute, Settings(password: new string('p', 9000)))).Status == 413, "本文 8KiB 超は 413");
        Check((await r.Verify(new string('t', 1100))).Status == 413, "確認の経路の本文上限は 1KiB のまま");
        Check(Is(await r.Save(port: "587"), 400, "{\"code\":\"invalid-input\",\"field\":\"port\"}"), "port が文字列は invalid-input port");
        Check(Is(await r.Save(host: "192.0.2.1"), 400, "{\"code\":\"invalid-input\",\"field\":\"host\"}"), "IPリテラルは invalid-input host");
        Check(Is(await r.Save(op: Guid.NewGuid().ToString()), 400, "{\"code\":\"invalid-input\",\"field\":\"operationId\"}"), "operationId が GUID 形式は invalid-input operationId");
        Check(Is(await r.Post(FirstSetupHost.MailRoute, body[..^1] + ",\"x\":\"1\"}"), 400, "{\"code\":\"input\"}"), "余分な項目は input");
        Check(Is(await r.Post(FirstSetupHost.MailRoute, "{\"host\":"), 400, "{\"code\":\"input\"}"), "壊れた JSON は input");
        Check(Is(await r.Post(FirstSetupHost.MailRoute, body.Replace("\"" + SmtpHost + "\"", "\"\\ud800\"")), 400, "{\"code\":\"input\"}"), "不正なサロゲートは input");
        Check(Is(await r.Post(FirstSetupHost.MailVerifyRoute, "{\"token\":1}"), 400, "{\"code\":\"input\"}"), "確認の token が文字列でなければ input");
        Check(r.Smtp.Connections == 0 && MailLines(r).Length == 0 && r.Held.Stage == "mail", "拒否した要求では送信も保持もしない");
        var big = Settings(password: new string('p', 1024));
        Check(big.Length > 1024 && Is(await r.Post(FirstSetupHost.MailRoute, big), 200, Accepted), "1KiB を超え 8KiB 以下の本文（長いパスワード）は受け付ける");
    }

    static async Task StageA()
    {
        var l = New("stage-a");
        await using var r = await Start(l, stageB: false);
        Check(Is(await r.Save(), 409, "{\"code\":\"state\"}") && r.Smtp.Connections == 0 && !File.Exists(l.Db), "段階A（②の前）は 409 state");
        Check((await r.Post(FirstSetupHost.StorageRoute, "{\"operationId\":\"" + Op() + "\"}")).Status == 200, "②DB・鍵の作成");
        Check(Is(await r.Save(), 200, Accepted), "②の後は受け付ける（②で作った鍵でパスワードを保護）");
    }

    // ---- ③保存して送信 --------------------------------------------------------------------------------------------------

    static async Task SaveSends()
    {
        var l = await NewStageB("save-sends");
        await using var r = await Start(l);
        Check(Is(await r.Save(), 200, Accepted), "accepted：200 mail-sent-verify");
        Check(r.Smtp.Messages.Count == 1 && r.Smtp.AuthUser == SmtpUser && r.Smtp.AuthPassword == SmtpPassword, "偽SMTPに1通・認証は入力どおり（前後の空白を含む）");
        var message = r.LastMessage();
        Check(message.To.Mailboxes.Single().Address == Recipient && message.From.Mailboxes.Single().Address == From && message.Subject == "SEM 初期設定：メール送信の確認", "宛先は recipient・差出人・件名");
        var links = Link.Matches(message.TextBody!);
        Check(links.Count == 1 && links[0].Groups["t"].Value.Length == 43 && message.TextBody!.Contains("30分以内に1回だけ有効", StringComparison.Ordinal), "本文にリンクが1つ（43字）と期限の説明");
        r.LastToken();
        Check(MailLines(r).SequenceEqual(["SEM_SETUP_MAIL result=accepted"]), "ログは SEM_SETUP_MAIL result=accepted が1行");
        Check(await r.State() == "{\"stage\":\"mail-sent-verify\"}" && r.Held.Stage == "mail-sent-verify" && r.Held.Verified is null, "画面の段階語は mail-sent-verify・確認前は有効化の対象にしない");
        var s = await Read(l);
        Check(s.Revisions.Length == 0 && s.State is null && s.Users.Length == 0, "③は DB へ何も書かない");
        var ready = await r.Send(HttpMethod.Get, "/health/ready");
        Check(Is(ready, 503, "{\"status\":\"setup-pending\"}"), "/health/ready は setup-pending のまま");
    }

    static async Task DoubleSubmit()
    {
        var l = await NewStageB("double");
        await using var r = await Start(l);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        r.Resolving = async () => { reached.TrySetResult(); await release.Task; };
        var op = Op();
        var first = r.Save(op);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Check(Is(await r.Save(), 409, "{\"code\":\"busy\"}"), "送信中の別の要求は 409 busy");
        release.SetResult();
        Check(Is(await first, 200, Accepted), "先の要求は成功");
        r.Resolving = null;
        Check(Is(await r.Save(op), 200, Accepted) && r.Smtp.Messages.Count == 1 && MailLines(r).Length == 1, "同じ operationId の再送は同じ応答で送信を増やさない");
    }

    static async Task ProbeFailure()
    {
        var l = await NewStageB("probe-auth");
        await using (var r = await Start(l, smtp: "authfail")) {
            Check(Is(await r.Save(), 200, "{\"stage\":\"mail\",\"result\":\"auth-failed\"}") && MailLines(r).SequenceEqual(["SEM_SETUP_MAIL result=auth-failed"]), "認証の失敗：200 mail・auth-failed");
            Check(r.Held.Stage == "mail" && r.Held.Verified is null && r.Smtp.Messages.Count == 0, "失敗ではリンクも確認済みも持たない");
        }
        l = await NewStageB("probe-address");
        await using (var r = await Start(l)) {
            Check(Is(await r.Save(host: InternalHost), 200, "{\"stage\":\"mail\",\"result\":\"address-rejected\"}") && r.Smtp.Connections == 0, "内部向けの接続先は address-rejected・接続0");
            Check(MailLines(r).SequenceEqual(["SEM_SETUP_MAIL result=address-rejected"]), "ログは固定の結果コードだけ");
        }
    }

    static async Task SendLimit()
    {
        var l = await NewStageB("limit");
        await using var r = await Start(l);
        Check(Is(await r.Save(), 200, Accepted), "1回目");
        r.Clock.Advance(FirstSetupMail.SendInterval - TimeSpan.FromSeconds(1));
        Check(Is(await r.Save(), 429, "{\"code\":\"rate-limited\"}") && r.Smtp.Messages.Count == 1 && MailLines(r).Length == 1, "1分以内の2回目は 429（送信しない・ログなし）");
        r.Clock.Advance(TimeSpan.FromSeconds(1));
        Check(Is(await r.Save(), 200, Accepted), "1分後は送れる");
        for (var i = 2; i < FirstSetupMail.SendLimit; i++) { r.Clock.Advance(FirstSetupMail.SendInterval); Check(Is(await r.Save(), 200, Accepted), "合計10回まで"); }
        r.Clock.Advance(FirstSetupMail.SendInterval);
        Check(FirstSetupMail.SendLimit == 10 && Is(await r.Save(), 429, "{\"code\":\"send-limit\"}") && r.Smtp.Messages.Count == 10, "11回目は 429 send-limit（待っても送れないので1分の制限と区別する）");
        r.Held.Clear();
        Check(Is(await r.Save(), 429, "{\"code\":\"send-limit\"}"), "保持を捨てても回数の上限は戻らない");
    }

    static async Task KeysUnreadable()
    {
        var l = await NewStageB("keys");
        var keys = Directory.GetFiles(l.Keys, "*.xml");
        Check(keys.Length > 0, "鍵ファイルがある");
        var aside = Path.Combine(l.Dir, "aside"); Directory.CreateDirectory(aside, Dir700);
        foreach (var f in keys) File.Move(f, Path.Combine(aside, Path.GetFileName(f)));
        await using var r = await Start(l);
        Check(Is(await r.Save(), 503, "{\"reason\":\"maintenance\"}") && r.Smtp.Connections == 0 && r.Held.Stage == "mail" && MailLines(r).Length == 0, "鍵を読めない：503・送信0・保持なし");
        Check(Directory.GetFiles(l.Keys, "*.xml").Length == 0, "鍵は作らない");
        foreach (var f in keys) File.Move(Path.Combine(aside, Path.GetFileName(f)), f);
        Check(Is(await r.Save(), 200, Accepted), "鍵を戻せば送れる（失敗は回数・間隔に数えない）");
    }

    // ---- ③の受信確認 ----------------------------------------------------------------------------------------------------

    static async Task VerifyTokens()
    {
        var l = await NewStageB("verify");
        await using var r = await Start(l);
        Check(Is(await r.Verify(new string('A', 43)), 400, Verification), "送信前は verification");
        Check(Is(await r.Save(), 200, Accepted), "送信");
        var first = r.LastToken();
        Check(Is(await r.Verify(new string('A', 43)), 400, Verification) && Is(await r.Verify("short"), 400, Verification), "誤ったトークンは verification");
        r.Clock.Advance(FirstSetupMail.SendInterval);
        Check(Is(await r.Save(), 200, Accepted), "保存し直し");
        var second = r.LastToken();
        Check(second != first && Is(await r.Verify(first), 400, Verification) && r.Held.Verified is null, "保存し直すと前のリンクは無効");
        var other = await r.Send(HttpMethod.Post, FirstSetupHost.MailVerifyRoute, JsonSerializer.Serialize(new { token = second }), r.Auth.Split("; ")[1], r.Csrf);
        Check(Is(other, 403, "{\"code\":\"session\"}") && r.Held.Stage == "mail-sent-verify", "別のブラウザー（セッションなし）は 403 session で、トークンを消費しない");
        Check(Is(await r.Verify(second), 200, VerifiedBody) && r.Held.Stage == "verified" && Lines(r.Err).Count(x => x == "SEM_SETUP_MAIL_VERIFIED") == 1, "正しいトークンは 200 admin");
        var v = r.Held.Verified!;
        Check(v.Host == SmtpHost && v.Port == 587 && v.Security == MailSecurity.StartTls && v.Username == SmtpUser && v.FromAddress == From &&
            Unprotect(l, v.ProtectedPassword!) == SmtpPassword && v.ToString() == "SetupMailActivation(redacted)", "確認済みの内容：パスワードは製品の鍵で保護した値だけ");
        Check(Is(await r.Verify(second), 400, Verification), "一回限り");
        r.Clock.Advance(FirstSetupMail.SendInterval);
        Check(Is(await r.Save(), 200, Accepted) && r.Held.Verified is null && r.Held.Stage == "mail-sent-verify", "確認済みの後に保存し直すと確認済みの印が消える");
        var third = r.LastToken();
        Check(Is(await r.Verify(third), 200, VerifiedBody), "確認し直し");
        r.Clock.Advance(FirstSetupMail.SendInterval);
        Check((await r.Save(host: InternalHost)).Body.Contains("address-rejected", StringComparison.Ordinal) && r.Held.Verified is null && r.Held.Stage == "mail", "確認済みの後の送信失敗でも確認済みは消える");
        r.Clock.Advance(FirstSetupMail.SendInterval);
        Check(Is(await r.Save(), 200, Accepted), "送信");
        var late = r.LastToken();
        for (var i = 0; i < 3; i++) { r.Clock.Advance(TimeSpan.FromMinutes(10)); await r.State(); }
        Check(FirstSetupMail.TokenLifetime == TimeSpan.FromMinutes(30) && Is(await r.Verify(late), 400, Verification) && r.Held.Stage == "mail", "30分で期限切れ");
    }

    // ---- 限定セッションの期限と保持 ----------------------------------------------------------------------------------------

    static async Task SessionTime()
    {
        var l = await NewStageB("session");
        await using var r = await Start(l);
        Check(Is(await r.Save(), 200, Accepted), "送信");
        var token = r.LastToken();
        for (var i = 0; i < 2; i++) { r.Clock.Advance(TimeSpan.FromMinutes(10)); Check(await r.State() == "{\"stage\":\"mail-sent-verify\"}", "確認待ちの読取でセッションが延びる"); }
        Check(Is(await r.Verify(token), 200, VerifiedBody), "無操作15分を超えて待っても、読取を続けていれば確認できる");
        for (var i = 0; i < 3; i++) { r.Clock.Advance(TimeSpan.FromMinutes(10)); await r.State(); }
        Check(r.Held.Verified is not null, "50分：確認済みは残る");
        Check(Is(await r.Save(), 200, Accepted), "送り直し");
        var last = r.LastToken();
        r.Clock.Advance(TimeSpan.FromMinutes(10));
        Check(await r.State() == "{\"stage\":\"code\"}" && r.Held.Stage == "mail" && r.Held.Verified is null, "絶対60分でセッション終了・③の保持を捨てる");
        Check((await r.Send(HttpMethod.Post, FirstSetupHost.RenewRoute, "{}")).Status == 202, "新しいコード");
        await r.SignIn();
        Check(Is(await r.Verify(last), 400, Verification) && r.Held.Stage == "mail", "新しいセッションで旧トークンは無効");
    }

    static async Task SessionEndDuringSend()
    {
        var l = await NewStageB("session-send");
        await using var r = await Start(l);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        r.Resolving = async () => { reached.TrySetResult(); await release.Task; };
        var op = Op();
        var pending = r.Save(op);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        r.Clock.Advance(TimeSpan.FromMinutes(15));
        Check(await r.State() == "{\"stage\":\"code\"}", "送信中にセッションが終わる");
        release.SetResult();
        Check(Is(await pending, 409, "{\"code\":\"state\"}") && r.Held.Stage == "mail", "終わったセッションの送信結果は保持しない");
        r.Resolving = null;
        var token = r.LastToken(); // メールは届くが、リンクは使えない
        Check((await r.Send(HttpMethod.Post, FirstSetupHost.RenewRoute, "{}")).Status == 202, "新しいコード");
        await r.SignIn();
        Check(Is(await r.Verify(token), 400, Verification), "そのリンクは新しいセッションでも無効");
        r.Clock.Advance(FirstSetupMail.SendInterval);
        Check(Is(await r.Save(op), 200, Accepted) && r.Smtp.Messages.Count == 2, "直前の結果の記憶も捨てる（同じ operationId は新しい送信）");
    }

    // ---- 保存し直しは送信の開始で前のリンクと確認済みを捨てる -----------------------------------------------------------

    static async Task ResaveDuringSend()
    {
        var l = await NewStageB("resave-send");
        await using var r = await Start(l);
        Check(Is(await r.Save(), 200, Accepted), "送信");
        var old = r.LastToken();
        r.Clock.Advance(FirstSetupMail.SendInterval);
        var (reached, release) = Hold(f => r.Resolving = f);
        var pending = r.Save();
        await reached;
        Check(Is(await r.Verify(old), 400, Verification) && r.Held.Stage == "mail" && r.Held.Verified is null, "保存し直しの送信中は前のリンクを受け付けない");
        release();
        Check(Is(await pending, 200, Accepted), "送信は成功");
        r.Resolving = null;
        Check(Is(await r.Verify(r.LastToken()), 200, VerifiedBody), "新しいリンクで確認");
        r.Clock.Advance(FirstSetupMail.SendInterval);
        (reached, release) = Hold(f => r.Resolving = f);
        pending = r.Save();
        await reached;
        Check(r.Held.Verified is null && r.Held.Stage == "mail", "確認済みの後の保存し直しは、送信の開始で確認済みが消える");
        release();
        Check(Is(await pending, 200, Accepted), "送信は成功");
    }

    static async Task AdminDuringResave()
    {
        var l = await NewStageB("admin-during-resave");
        await using var r = await Start(l);
        await VerifiedRun(r);
        r.Clock.Advance(FirstSetupMail.SendInterval);
        var (reached, release) = Hold(f => r.Resolving = f);
        var pending = r.Save(recipient: "another-fsm@example.invalid");
        await reached;
        var admin = await r.Admin(Email("during"));
        release(); // ④でホストを止める前に、処理中の③を終わらせる
        Check(Is(admin, 409, "{\"code\":\"mail-required\"}"), "保存し直しの送信中の④は、前の確認済みの設定を使わない（409 mail-required）");
        await pending;
        var s = await Read(l);
        Check(s.Revisions.Length == 0 && s.State is null && s.Audits.Length == 0 && r.Mail.Sent.Count == 0, "古い設定は有効化せず、その設定で送らない");
    }

    static async Task SameOperationDifferentInput()
    {
        var l = await NewStageB("same-operation");
        await using var r = await Start(l);
        var op = Op();
        Check(Is(await r.Save(op), 200, Accepted), "送信");
        Check(Is(await r.Verify(r.LastToken()), 200, VerifiedBody), "確認");
        Check(Is(await r.Save(op, recipient: "another-fsm@example.invalid"), 429, "{\"code\":\"rate-limited\"}") && r.Held.Stage == "verified", "同じ operationId でも内容が違えば直前の結果を返さない（新しい保存として間隔の制限を受ける）");
        r.Clock.Advance(FirstSetupMail.SendInterval);
        Check(Is(await r.Save(op, recipient: "another-fsm@example.invalid"), 200, Accepted) && r.Smtp.Messages.Count == 2 && r.Held.Stage == "mail-sent-verify" &&
            r.LastMessage().To.Mailboxes.Single().Address == "another-fsm@example.invalid", "宛先が違えば新しい送信になり、確認済みは消える");
        r.Clock.Advance(FirstSetupMail.SendInterval);
        Check(Is(await r.Save(op, recipient: "another-fsm@example.invalid", password: "changed-synthetic"), 200, Accepted) && r.Smtp.Messages.Count == 3, "パスワードだけが違っても新しい送信");
        Check(Is(await r.Save(op, recipient: "another-fsm@example.invalid", password: "changed-synthetic"), 200, Accepted) && r.Smtp.Messages.Count == 3, "同じ内容の再送は直前の結果");
    }

    static async Task SessionEndWhileReadingBody()
    {
        var l = await NewStageB("reading-body");
        await using var r = await Start(l);
        var (reached, release) = Hold(f => r.ReadingBody = f);
        var pending = r.Save();
        await reached;
        r.Clock.Advance(FirstSetupGate.SessionIdle);
        release();
        Check(Is(await pending, 403, "{\"code\":\"session\"}"), "本文を読む間にセッションが終われば 403 session");
        Check(r.Smtp.Connections == 0 && r.Held.Stage == "mail" && MailLines(r).Length == 0, "送信も保持もしない");
    }

    static async Task VerifiedIsCopy()
    {
        var l = await NewStageB("copy");
        await using var r = await Start(l);
        await VerifiedRun(r);
        var activation = r.Held.Verified!;
        Array.Clear(r.Held.Verified!.ProtectedPassword!);
        Check(Unprotect(l, r.Held.Verified!.ProtectedPassword!) == SmtpPassword, "返した値を書き換えても保持は変わらない");
        r.Held.Clear();
        Check(Unprotect(l, activation.ProtectedPassword!) == SmtpPassword, "保持を捨てても、④へ渡した保護済みパスワードは消えない");
    }

    // ---- ④の一括有効化 --------------------------------------------------------------------------------------------------

    static async Task VerifiedRun(Run r)
    {
        Check(Is(await r.Save(), 200, Accepted), "③送信");
        Check(await r.State() == "{\"stage\":\"mail-sent-verify\"}", "送信後の state は mail-sent-verify");
        Check(Is(await r.Verify(r.LastToken()), 200, VerifiedBody), "③確認");
        Check(await r.State() == VerifiedBody, "確認後の state は admin");
    }

    const string SentBody = "{\"stage\":\"mail-sent\",\"mail\":\"sent\"}";

    static async Task AdminBundle()
    {
        var l = await NewStageB("bundle");
        await using var r = await Start(l);
        await VerifiedRun(r);
        Check(Is(await r.Admin(Email("admin")), 200, SentBody) && await r.Task.WaitAsync(TimeSpan.FromSeconds(60)), "④：200 mail-sent・通常起動へ");
        var s = await Read(l);
        var user = s.Users.Single();
        var rev = s.Revisions.Single();
        Check(rev.State == "Verified" && rev.CreatedBy == user.Id && rev.VerifiedBy == user.Id && rev.VerifiedAt == rev.CreatedAt && rev.RowVersion == 1, "改訂は検証済み・作成者と検証者は作成した利用者");
        Check(rev.Host == SmtpHost && rev.Port == 587 && rev.Security == 0 && rev.Username == SmtpUser && rev.FromAddress == From && rev.FromDisplayName == "SEM 合成" &&
            Unprotect(l, rev.ProtectedPassword!) == SmtpPassword, "改訂の値は入力どおり・パスワードは製品の鍵で復号できる");
        Check(s.State is { Epoch: 1, PreviousRevisionId: null } state && state.ActiveRevisionId == rev.Id && state.ChangedBy == user.Id && state.ChangedAt == rev.CreatedAt, "有効化（Epoch=1）");
        var audit = s.Audits.Single(a => a.Action == "mail-settings.activated");
        Check(audit.ActorId == user.Id && audit.EntityId == rev.Id && audit.Detail == "初回設定の切替：変更項目=host,port,security,username,password,fromAddress,fromDisplayName",
            "監査は固定語と項目名だけ");
        Check(!s.Tickets.Single().Id.StartsWith("ps", StringComparison.Ordinal) && !s.Tickets.Single().Used && s.Site!.PendingAdminId == user.Id, "確認トークンは psw: でない（メールのリンク）");
        Check(r.Mail.Sent.Count == 1 && r.Mail.Sent[0].Recipient == Email("admin"), "④の確認メールは登録するアドレスへ1通");
        Check(r.Held.Stage == "mail" && r.Held.Verified is null, "成功したら③の内容は消える");
    }

    static async Task AdminBundleExisting()
    {
        var l = await NewStageB("bundle-existing");
        // 前の試行（送信失敗の後など）の合成：特権アカウント・有効設定（Epoch=1）・迷子の Draft。
        await using (var db = Db(l)) {
            var issued = await new PrivilegedSetupOperator(db, TimeProvider.System, new PrivilegedSetupOptions()).IssueAsync(Email("existing"), DisplayName, false, default, web: true);
            var old = new MailSettingsRevision { Host = "old.example.invalid", Port = 465, Security = 1, FromAddress = From, FromDisplayName = "SEM 合成", CreatedAt = 1, VerifiedAt = 1, CreatedBy = issued.UserId!, VerifiedBy = issued.UserId, State = "Verified", RowVersion = 1 };
            var stray = new MailSettingsRevision { Host = "stray.example.invalid", Port = 587, FromAddress = From, FromDisplayName = "SEM 合成", CreatedAt = 2, CreatedBy = issued.UserId!, State = "Draft", RowVersion = 1 };
            db.MailSettingsRevisions.AddRange(old, stray);
            db.MailSettingsStates.Add(new MailSettingsState { Id = 1, ActiveRevisionId = old.Id, Epoch = 1, ChangedAt = 1, ChangedBy = issued.UserId! });
            await db.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();
        Sql(l, "UPDATE \"EmailTickets\" SET \"Id\" = 'psw:' || \"Id\";");
        await using var r = await Start(l);
        await VerifiedRun(r);
        Check(Is(await r.Admin(Email("existing")), 200, SentBody), "④（再発行）");
        var s = await Read(l);
        var active = s.Revisions.Single(x => x.Host == SmtpHost);
        Check(s.Users.Length == 1 && s.State is { Epoch: 2, PreviousRevisionId: null } && s.State.ActiveRevisionId == active.Id, "Epoch=2・直前は空（確認し直す前の設定へ戻れない）");
        Check(s.Revisions.Where(x => x.Id != active.Id).All(x => x.State == "Superseded" && x.RowVersion == 2), "旧有効と迷子の Draft は Superseded");
        Check(s.Audits.Single(a => a.Action == "mail-settings.activated").Detail == "初回設定の切替：変更項目=host,port,security,username,password", "旧有効と違う項目名だけ");
    }

    // 製品の起動保全は schema 全体（triggerを含む）を照合するので、trigger の注入は運用者の処理を直接呼ぶ。HTTP の経路は、データだけで有効化を失敗させる（Epoch の CHECK）。
    static async Task AdminBundleRollback()
    {
        var l = await NewStageB("bundle-rollback-operator");
        Sql(l, "CREATE TRIGGER fail_mail BEFORE INSERT ON \"MailSettingsState\" BEGIN SELECT RAISE(ABORT, 'synthetic'); END;");
        var activation = new SetupMailActivation(SmtpHost, 587, MailSecurity.StartTls, null, null, From, "SEM 合成");
        await using (var db = Db(l)) {
            var issued = await new PrivilegedSetupOperator(db, TimeProvider.System, new PrivilegedSetupOptions()).IssueAsync(Email("rollback"), DisplayName, false, default, web: true, mail: activation);
            Check(issued.Result == PrivilegedSetupIssueResult.Failed && issued.Token is null, "状態行の追加の失敗は Failed（状態行なし）");
        }
        SqliteConnection.ClearAllPools();
        var s = await Read(l);
        Check(s.Users.Length == 0 && s.Site is null && s.Tickets.Length == 0 && s.Revisions.Length == 0 && s.State is null && s.Audits.Length == 0, "利用者・待機・トークン・改訂・監査を全部巻き戻す");

        l = await NewStageB("bundle-rollback-host");
        string userId;
        await using (var db = Db(l)) {
            var issued = await new PrivilegedSetupOperator(db, TimeProvider.System, new PrivilegedSetupOptions()).IssueAsync(Email("before"), DisplayName, false, default, web: true);
            userId = issued.UserId!;
            var old = new MailSettingsRevision { Host = "old.example.invalid", Port = 465, Security = 1, FromAddress = From, FromDisplayName = "SEM 合成", CreatedAt = 1, VerifiedAt = 1, CreatedBy = userId, VerifiedBy = userId, State = "Verified", RowVersion = 1 };
            db.MailSettingsRevisions.Add(old);
            db.MailSettingsStates.Add(new MailSettingsState { Id = 1, ActiveRevisionId = old.Id, Epoch = long.MaxValue, ChangedAt = 1, ChangedBy = userId });
            await db.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();
        Sql(l, "UPDATE \"EmailTickets\" SET \"Id\" = 'psw:' || \"Id\";");
        var before = await Read(l);
        await using var r = await Start(l);
        await VerifiedRun(r);
        Check(Is(await r.Admin(Email("rollback")), 500, "{\"code\":\"failed\"}"), "有効化の失敗は 500 failed");
        s = await Read(l);
        Check(s.Users.Single() is var u && u.Email == Email("before") && u.SecurityStamp == before.Users.Single().SecurityStamp &&
            s.Tickets.Single() is { Used: false } t && t.Hash == before.Tickets.Single().Hash && s.Revisions.Single() is { State: "Verified", RowVersion: 1 } &&
            s.State!.Epoch == long.MaxValue && s.Audits.Length == 0 && r.Mail.Sent.Count == 0, "利用者の更新・旧トークンの無効化・改訂の差し替えも全部巻き戻す");
        Sql(l, "UPDATE \"MailSettingsState\" SET \"Epoch\" = 1;");
        Check(r.Held.Verified is not null && Is(await r.Admin(Email("rollback")), 200, SentBody), "③の内容は残り、④を再試行できる");
    }

    static async Task AdminMailFailed()
    {
        var l = await NewStageB("bundle-mail-failed");
        await using var r = await Start(l);
        await VerifiedRun(r);
        r.Mail.Outcome = EmailSendOutcome.PermanentFailure;
        Check(Is(await r.Admin(Email("failed")), 502, "{\"code\":\"mail-failed\"}"), "④の送信失敗は 502 mail-failed");
        var s = await Read(l);
        Check(s.State is { Epoch: 1 } && s.State.ActiveRevisionId == s.Revisions.Single().Id && s.Tickets.Single().Used && r.Held.Verified is not null, "有効設定は残り、リンクは無効・③の内容は残る");
        Check(await r.State() == VerifiedBody, "送信失敗の後も state は admin（確認済みが残る）");
        r.Mail.Outcome = EmailSendOutcome.Accepted;
        Check(Is(await r.Admin(Email("failed")), 200, SentBody), "もう一度の④は成功");
        s = await Read(l);
        Check(s.Users.Length == 1 && s.State is { Epoch: 2, PreviousRevisionId: null } && s.Revisions.Count(x => x.State == "Verified") == 1, "同じ利用者行の再発行");
    }

    // 環境変数 SEM_MAIL_* は読まないので、残っていても③は飛ばせない（DB に有効設定があってもなくても同じ）。
    static async Task EnvDoesNotSkipMailStep()
    {
        var l = await NewStageB("env-no-skip", environmentMail: true);
        await using (var r = await Start(l)) {
            Check(await r.State() == "{\"stage\":\"mail\"}", "SEM_MAIL_* ありでも③（mail）を飛ばさない");
            Check(Is(await r.Admin(Email("env")), 409, "{\"code\":\"mail-required\"}") && r.Mail.Sent.Count == 0 && (await Read(l)).Users.Length == 0, "未確認の④は 409 mail-required・環境変数の設定では送らず、作成しない");
            var s = await Read(l);
            Check(s.Revisions.Length == 0 && s.State is null && s.Audits.Length == 0, "メール設定の行は書かない");
        }
        l = await NewStageB("env-db-active", environmentMail: true);
        await using (var db = Db(l)) {
            var user = new ApplicationUser { Id = "synthetic-old", UserName = Email("old"), Email = Email("old"), SecurityStamp = "synthetic-stamp", DisplayName = "合成" };
            var revision = new MailSettingsRevision { Host = "old.example.invalid", Port = 465, Security = 1, FromAddress = From, FromDisplayName = "SEM 合成", CreatedAt = 1, VerifiedAt = 1, CreatedBy = user.Id, VerifiedBy = user.Id, State = "Verified", RowVersion = 1 };
            db.Users.Add(user); db.MailSettingsRevisions.Add(revision);
            db.MailSettingsStates.Add(new MailSettingsState { Id = 1, ActiveRevisionId = revision.Id, Epoch = 1, ChangedAt = 1, ChangedBy = user.Id });
            await db.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();
        await using (var r = await Start(l)) {
            Check(await r.State() == "{\"stage\":\"mail\"}", "SEM_MAIL_* ありでも DB に有効設定があれば③（mail）");
            Check(Is(await r.Admin(Email("env-db")), 409, "{\"code\":\"mail-required\"}") && r.Mail.Sent.Count == 0 && (await Read(l)).Users.Length == 1, "未確認の④は 409 mail-required・作成しない");
        }
    }

    static async Task RestartLosesMail()
    {
        var l = await NewStageB("restart");
        await using (var r = await Start(l)) await VerifiedRun(r);
        var s = await Read(l);
        Check(s.Revisions.Length == 0 && s.State is null, "再起動の前：DB にメール設定は無い");
        await using (var r = await Start(l)) Check(r.Held.Stage == "mail" && r.Held.Verified is null && await r.State() == "{\"stage\":\"mail\"}", "再起動の後は③からやり直し（state は mail）");
    }

    // ---- 漏えい --------------------------------------------------------------------------------------------------------

    static void NoLeak()
    {
        string[] texts, tokens;
        lock (AllOutput) texts = AllOutput.ToArray();
        lock (Tokens) tokens = Tokens.Where(t => t.Length > 0).Distinct().ToArray();
        var lines = texts.SelectMany(t => t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Where(x => x.StartsWith("SEM_", StringComparison.Ordinal)).ToArray();
        Check(lines.Length > 0 && lines.All(x => CodeLine.IsMatch(x) || Fixed.IsMatch(x)), "ログはコードの行と固定語の行だけ");
        var rest = texts.Select(t => string.Join("\n", t.Split('\n').Where(x => !CodeLine.IsMatch(x.Trim())))).ToArray();
        var secrets = new[] { "smtp-a", InternalHost, "smtp.example", SmtpUser, SmtpPassword.Trim(), "@example.invalid", new string('p', 64), Sentinel, root, "Exception", "10.0.0.1", "合成" }.Concat(tokens).ToArray();
        Check(tokens.Length >= 5 && rest.All(t => secrets.All(x => !t.Contains(x, StringComparison.OrdinalIgnoreCase))), "応答・ログにホスト・ユーザー名・パスワード・アドレス・トークン・パス・例外本文が無い");
    }
}
