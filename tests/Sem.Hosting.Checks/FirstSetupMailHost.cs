using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using MimeKit;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Hosting;
using Sem.Web.Runtime;

// 初回設定の画面の集中検査（scripts/first-setup-browser.cjs）用の合成ホスト。`Sem.Hosting.Checks.dll --first-setup-mail-host <stage-a|env-mail>`
// （SEM_FIRST_SETUP_MAIL_DIRECTORY に合成の一時ディレクトリ、ASPNETCORE_URLS に待ち受け先）で動き、通常の検査は走らせない。
// 製品と同じ FirstSetupHost を、合成の一時配置・loopback の偽SMTP・記録用の送信器で起動する。実DB・鍵・volume・実SMTPには触れない。
// stage-a：空の配置（段階A。DBがあれば段階B＝再起動の確認）。env-mail：SEM_MAIL_* 相当の設定がある段階B（③を飛ばす配置）。
// ③の確認メールの本文は <dir>/mail-<n>.txt、④のメールの本文は <dir>/admin-mail.txt（どちらも 0600）。
// <dir>/clock-offset に秒数を書くと時計がその分進む（送信の間隔・期限の確認）。初期管理者を作って通常起動へ渡したら終了コード0で終わる。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static class FirstSetupMailHost
{
    const string Marker = "sem-first-setup-mail-synthetic-v1";
    static readonly UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    sealed class FileClock(string file) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            var offset = 0L;
            try { if (File.Exists(file)) long.TryParse(File.ReadAllText(file), NumberStyles.Integer, CultureInfo.InvariantCulture, out offset); } catch (IOException) { }
            return DateTimeOffset.UtcNow.AddSeconds(offset);
        }
    }

    sealed class FileMail(string path) : ISemEmailSender
    {
        public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken ct) { Write(path, mail.TextBody); return Task.FromResult(EmailSendOutcome.Accepted); }
    }

    static void Write(string path, string text)
    {
        using (var stream = new FileStream(path + ".tmp", new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
            stream.Write(Encoding.UTF8.GetBytes(text));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    public static async Task<int> RunAsync(string mode, string[] args)
    {
        if (mode is not ("stage-a" or "env-mail")) throw new InvalidOperationException("未知の検査モード");
        var directory = Environment.GetEnvironmentVariable("SEM_FIRST_SETUP_MAIL_DIRECTORY") ?? throw new InvalidOperationException("合成領域を指定してください");
        if (!Path.IsPathFullyQualified(directory)) throw new InvalidOperationException("絶対パスの合成領域だけを指定してください");
        var marker = Path.Combine(directory, "synthetic-first-setup.marker");
        if (!Directory.Exists(directory)) {
            Directory.CreateDirectory(directory, Dir700);
            File.WriteAllText(marker, Marker);
        }
        if (!File.Exists(marker) || File.ReadAllText(marker) != Marker) throw new InvalidOperationException("新規か、この検査で作った合成領域だけを指定してください");
        var data = Path.Combine(directory, "data");
        var product = new ProductSettings(Path.Combine(data, "sem.sqlite"), Path.Combine(directory, "startup"),
            new AuthenticationSettings("https://localhost:19876", Path.Combine(data, "keys"), [IPAddress.Loopback]),
            mode == "env-mail" ? new MailSettings("smtp.example.invalid", 587, MailSecurity.StartTls, "sem@example.invalid", null, null) : null);
        var hooks = new StorageInitHooks(TreatAsRoot: false);
        if (mode == "env-mail" && !File.Exists(product.Database)) {
            var made = await ProductStorageInitializer.InitializeAsync(product, hooks);
            if (made.Outcome != StorageInitOutcome.Initialized) throw new InvalidOperationException("合成配置を作れません");
            SqliteConnection.ClearAllPools();
        }

        await using var smtp = new FakeSmtpServer("accept");
        var received = 0;
        smtp.Received = raw => {
            var message = MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(raw.Replace("\n", "\r\n"))));
            Write(Path.Combine(directory, "mail-" + Interlocked.Increment(ref received).ToString(CultureInfo.InvariantCulture) + ".txt"), message.TextBody!);
        };
        var startup = new FirstSetupStartup(product, false, new FileClock(Path.Combine(directory, "clock-offset"))) {
            InitHooks = hooks, MailFactory = _ => new FileMail(Path.Combine(directory, "admin-mail.txt")),
        };
        // smtp.example.invalid だけを偽SMTP（loopback）へ。他の名前は内部アドレス扱いで拒否される（接続先の間違いの確認）。
        var probe = new SetupMailProbeHooks {
            AllowLoopback = true, Plaintext = true, PortMap = _ => smtp.Port,
            Resolve = (host, _) => Task.FromResult(new[] { IPAddress.Parse(host == "smtp.example.invalid" ? "127.0.0.1" : "10.0.0.1") }),
        };
        var proceed = await FirstSetupHost.RunStartupAsync(args, startup,
            () => File.Exists(product.Database) ? startup.PlanAfterMigrationAsync() : startup.PlanBeforeMigrationAsync(),
            p => new { schema = 1, probe = p }, Console.Error, mailProbe: probe);
        return proceed ? 0 : Environment.ExitCode;
    }
}
