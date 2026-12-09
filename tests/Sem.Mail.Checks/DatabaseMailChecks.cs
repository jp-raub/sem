using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MimeKit;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Hosting;
using Sem.Web.Core;
using Sem.Web.Data;

// 送信器の動的化（MAIL-SETTINGS-WEB-DESIGN 10章②）の検査。合成DB（全migration適用済み）・合成鍵・loopbackの偽SMTPだけを使い、
// DBへは検査が直接行を入れる（設定APIはまだ無い）。実DB・実鍵・実SMTP・実メールへ接続しない。
static class DatabaseMailChecks
{
    const string Password = "synthetic-db-password-sentinel";
    const string Username = "synthetic-db-user-sentinel";
    const string EnvPassword = "synthetic-env-password-sentinel";

    sealed class CapturingLogs : ILoggerProvider
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public ILogger CreateLogger(string category) => new L(this);
        public void Dispose() { }
        sealed class L(CapturingLogs owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format) =>
                owner.Lines.Enqueue(format(state, e) + " " + e);
        }
    }

    public static async Task<int> RunAsync(Action<bool, string> check)
    {
        var count = 0;
        void Check(bool ok, string label) { check(ok, label); count++; }
        var dir = Path.Combine(Path.GetTempPath(), "sem-mail-db-check-" + Guid.NewGuid().ToString("N"));
        var keys = Path.Combine(dir, "keys"); var dbPath = Path.Combine(dir, "sem.sqlite");
        Directory.CreateDirectory(keys);
        var logs = new CapturingLogs();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(dbPath, SqliteOpenMode.ReadWriteCreate)));
        services.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(keys));
        // モデルは製品ホストと同じIdentityスキーマ版（パスキー表を含む）で作る。
        services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = Microsoft.AspNetCore.Identity.IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
        var provider = services.BuildServiceProvider();
        try {
            const string userId = "00000000-0000-4000-8000-0000000000aa";
            await using (var scope = provider.CreateAsyncScope()) {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await SqliteStorageInitializer.InitializeAsync(db);
                db.Users.Add(new ApplicationUser { Id = userId, UserName = "admin@example.invalid", NormalizedUserName = "ADMIN@EXAMPLE.INVALID", Email = "admin@example.invalid",
                    NormalizedEmail = "ADMIN@EXAMPLE.INVALID", EmailConfirmed = true, Enabled = true, IsAdmin = true, DisplayName = "合成 管理者",
                    SecurityStamp = Guid.NewGuid().ToString("N"), ConcurrencyStamp = Guid.NewGuid().ToString("N") });
                await db.SaveChangesAsync();
            }
            var protector = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector(ConfiguredEmailSender.ProtectionPurpose);
            async Task Db(Func<ApplicationDbContext, Task> body) { await using var s = provider.CreateAsyncScope(); await body(s.ServiceProvider.GetRequiredService<ApplicationDbContext>()); }
            long epoch = 0;
            async Task<string> Revision(string from, string name, bool auth = true, bool verified = true, byte[]? protectedPassword = null, int port = 587, int security = 0)
            {
                var r = new MailSettingsRevision { Host = "127.0.0.1", Port = port, Security = security, Username = auth ? Username : null,
                    ProtectedPassword = auth ? protectedPassword ?? protector.Protect(Encoding.UTF8.GetBytes(Password)) : null, FromAddress = from, FromDisplayName = name,
                    CreatedAt = 1, CreatedBy = userId, VerifiedAt = verified ? 2 : null, VerifiedBy = verified ? userId : null, State = verified ? "Verified" : "Draft", RowVersion = 1 };
                await Db(async d => { d.MailSettingsRevisions.Add(r); await d.SaveChangesAsync(); });
                return r.Id;
            }
            // 切替を模す（③のAPIの代わりに状態表を直接更新する）。Epoch を必ず進める。
            async Task Activate(string? id)
            {
                epoch++;
                await Db(async d => {
                    var st = await d.MailSettingsStates.FirstOrDefaultAsync(s => s.Id == 1);
                    if (st is null) d.MailSettingsStates.Add(new MailSettingsState { Id = 1, ActiveRevisionId = id, Epoch = epoch, ChangedAt = 3, ChangedBy = userId });
                    else { st.PreviousRevisionId = null; st.ActiveRevisionId = id; st.Epoch = epoch; }
                    await d.SaveChangesAsync();
                });
            }
            var mail = new OutgoingEmail(SemMessageId.For("db-check", "1"), "to@example.invalid", "Synthetic subject", "synthetic-db-body");
            var envPasswordFile = Path.Combine(dir, "env-password");
            File.WriteAllText(envPasswordFile, EnvPassword + "\n");
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var dp = provider.GetRequiredService<IDataProtectionProvider>();
            static string WithoutDate(string m) => string.Join('\n', m.Split('\n').Where(l => !l.StartsWith("Date:", StringComparison.OrdinalIgnoreCase)));
            static MimeMessage Parse(string m) => MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(m)));
            string[] Received(FakeSmtpServer s) { lock (s.Messages) return s.Messages.ToArray(); }

            await using var envServer = new FakeSmtpServer("accept");
            await using var dbServer = new FakeSmtpServer("accept");
            var env = new MailSettings("127.0.0.1", envServer.Port, MailSecurity.StartTls, "env@example.invalid", "synthetic-env-user", envPasswordFile);
            var transport = new MailTransportOverride(MailKit.Security.SecureSocketOptions.None, TimeSpan.FromSeconds(5), dbServer.Port);
            var none = new ConfiguredEmailSender(scopes, dp, null, transport);
            var withEnv = new ConfiguredEmailSender(scopes, dp, env, transport);

            // 設定なし（DBの状態行なし・環境変数なし）：NotConfigured。接続しない。
            Check(await none.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.NotConfigured && !none.IsConfigured && !SemMail.IsAvailable(none), "（DB）設定なしは NotConfigured・使えない判定");
            Check(!await none.DatabaseActiveAsync(CancellationToken.None) && envServer.Connections == 0 && dbServer.Connections == 0, "（DB）設定なしでは接続しない");

            // 環境変数だけ（DBに有効設定なし）：現行の SmtpEmailSender と同一の送信（Date 以外のバイト列が一致）。
            Check(await withEnv.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.Accepted && withEnv.IsConfigured && SemMail.IsAvailable(withEnv), "（DB）環境変数だけなら現行どおり送る");
            Check(await new SmtpEmailSender(env, MailKit.Security.SecureSocketOptions.None, TimeSpan.FromSeconds(5)).SendAsync(mail, CancellationToken.None) == EmailSendOutcome.Accepted, "（DB）比較用：現行の送信器で送る");
            var pair = Received(envServer);
            Check(pair.Length == 2 && WithoutDate(pair[0]) == WithoutDate(pair[1]) && envServer.AuthUser == "synthetic-env-user" && envServer.AuthPassword == EnvPassword, "（DB）環境変数だけの送信は現行の送信器と同一の内容・認証");
            Check(Parse(pair[0]).From.Mailboxes.Single() is { Name: "" or null, Address: "env@example.invalid" } && !await withEnv.DatabaseActiveAsync(CancellationToken.None), "（DB）環境変数の差出人は表示名なし（現行どおり）");
            // 状態行はあるが有効改訂が無い：環境変数へ。
            await Activate(null);
            Check(await withEnv.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.Accepted && Received(envServer).Length == 3 && dbServer.Connections == 0, "（DB）有効改訂なしの状態行では環境変数で送る");
            Check(await none.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.NotConfigured && !none.IsConfigured, "（DB）有効改訂なし・環境変数なしは NotConfigured");

            // DBの有効設定：環境変数より優先。差出人名は符号化して付け、パスワードは保護済みの値を復号して認証する。
            var a = await Revision("sender@example.invalid", "合成 送信者");
            await Activate(a);
            Check(await withEnv.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.Accepted && Received(envServer).Length == 3 && Received(dbServer).Length == 1, "（DB）DBの有効設定を環境変数より優先する");
            Check(await withEnv.DatabaseActiveAsync(CancellationToken.None) && none.IsConfigured && SemMail.IsAvailable(none), "（DB）DBの有効設定があれば使える判定（環境変数なしでも）");
            Check(dbServer.AuthUser == Username && dbServer.AuthPassword == Password, "（DB）保護済みパスワードを復号して認証する");
            var raw = Received(dbServer)[0];
            var fromHeader = raw.Split('\n').First(l => l.StartsWith("From:", StringComparison.OrdinalIgnoreCase));
            Check(fromHeader.Contains("=?utf-8?", StringComparison.OrdinalIgnoreCase) && !fromHeader.Contains("合成") && fromHeader.Contains("<sender@example.invalid>"), "（DB）日本語の差出人名はRFC 2047で符号化する");
            Check(Parse(raw).From.Mailboxes.Single() is { Name: "合成 送信者", Address: "sender@example.invalid" }, "（DB）差出人名とアドレスを復元できる");
            Check(await none.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.Accepted && Received(dbServer).Length == 2, "（DB）環境変数なしでもDBの有効設定で送る");

            // Epoch による再読込：Epoch が同じ間は読み直さず、変われば次の送信から新しい有効改訂で送る（再起動しない）。
            var b = await Revision("second@example.invalid", "Second Sender", auth: false);
            await Db(d => d.Database.ExecuteSqlRawAsync("UPDATE \"MailSettingsState\" SET \"ActiveRevisionId\" = {0} WHERE \"Id\" = 1", b));
            await withEnv.SendAsync(mail, CancellationToken.None);
            Check(Received(dbServer).Length == 3 && Parse(Received(dbServer)[2]).From.Mailboxes.Single().Address == "second@example.invalid", "（DB）有効改訂IDが変われば読み直す");
            await Db(d => d.Database.ExecuteSqlRawAsync("UPDATE \"MailSettingsRevisions\" SET \"FromDisplayName\" = 'Edited Sender' WHERE \"Id\" = {0}", b));
            await withEnv.SendAsync(mail, CancellationToken.None);
            Check(Parse(Received(dbServer)[3]).From.Mailboxes.Single().Name == "Second Sender", "（DB）Epoch が同じ間はキャッシュした設定で送る");
            epoch++;
            await Db(d => d.Database.ExecuteSqlRawAsync("UPDATE \"MailSettingsState\" SET \"Epoch\" = {0} WHERE \"Id\" = 1", epoch));
            await withEnv.SendAsync(mail, CancellationToken.None);
            Check(Parse(Received(dbServer)[4]).From.Mailboxes.Single().Name == "Edited Sender", "（DB）Epoch が変われば再読込する");
            await Activate(a);
            await withEnv.SendAsync(mail, CancellationToken.None);
            Check(Parse(Received(dbServer)[5]).From.Mailboxes.Single() is { Name: "合成 送信者", Address: "sender@example.invalid" } && dbServer.AuthPassword == Password, "（DB）切替で元の改訂へ戻せる");

            // 差出人名のヘッダー注入：改行・NUL・制御文字・行区切りは送らない（NotConfigured・接続しない）。記号は引用して1つの差出人にする。
            foreach (var bad in new[] { "Evil\r\nBcc: x@example.invalid", "Evil\nBcc: x@example.invalid", "Evil\0", "Evil\u2028Bcc", "Evil\tName", "   " }) {
                var id = await Revision("sender@example.invalid", bad, auth: false);
                await Activate(id);
                var connections = dbServer.Connections;
                Check(await withEnv.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.NotConfigured && dbServer.Connections == connections && Received(envServer).Length == 3, "（DB）差出人名の注入を拒否し、環境変数へも戻らない");
            }
            Check(!ConfiguredEmailSender.ValidDisplayName(new string('a', 65)) && ConfiguredEmailSender.ValidDisplayName(new string('a', 64)) && !ConfiguredEmailSender.ValidDisplayName(""), "（DB）差出人名は1〜64字");
            Check(!ConfiguredEmailSender.ValidAddress("A <a@example.invalid>") && !ConfiguredEmailSender.ValidAddress("a@example.invalid\r\nBcc: b@example.invalid") && ConfiguredEmailSender.ValidAddress("a@example.invalid"), "（DB）差出人アドレスは表示名なしのアドレスだけ");
            var tricky = await Revision("sender@example.invalid", "\"Attacker\" <evil@example.invalid>, x@example.invalid", auth: false);
            await Activate(tricky);
            Check(await withEnv.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.Accepted, "（DB）記号を含む差出人名は送れる");
            var trickyMessage = Parse(Received(dbServer).Last());
            Check(trickyMessage.From.Mailboxes.Count() == 1 && trickyMessage.From.Mailboxes.Single().Address == "sender@example.invalid" && trickyMessage.Bcc.Count == 0 && trickyMessage.To.Mailboxes.Single().Address == "to@example.invalid", "（DB）記号を含む差出人名でも差出人は1つ（ヘッダーを増やさない）");
            var badAddress = await Revision("Name <sender@example.invalid>", "Name", auth: false);
            await Activate(badAddress);
            Check(await withEnv.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.NotConfigured, "（DB）表示名つきの差出人アドレスは送らない");

            // 使えない有効設定：未検証・別の鍵で保護・鍵なし は NotConfigured（環境変数へ戻らない・接続しない）。
            var draft = await Revision("sender@example.invalid", "Draft", verified: false);
            await Activate(draft);
            var before = dbServer.Connections;
            Check(await withEnv.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.NotConfigured && dbServer.Connections == before && Received(envServer).Length == 3, "（DB）未検証の改訂では送らない");
            var foreign = await Revision("sender@example.invalid", "Foreign", protectedPassword: new EphemeralDataProtectionProvider().CreateProtector(ConfiguredEmailSender.ProtectionPurpose).Protect(Encoding.UTF8.GetBytes(Password)));
            await Activate(foreign);
            Check(await withEnv.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.NotConfigured && dbServer.Connections == before, "（DB）別の鍵で保護したパスワード（鍵の喪失）は復号できず送らない");
            var purpose = await Revision("sender@example.invalid", "Purpose", protectedPassword: dp.CreateProtector("SEM.Other.v1").Protect(Encoding.UTF8.GetBytes(Password)));
            await Activate(purpose);
            Check(await withEnv.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.NotConfigured && dbServer.Connections == before, "（DB）目的の違う保護値は復号できず送らない");
            await Activate(a);
            Check(await new ConfiguredEmailSender(scopes, null, null, transport).SendAsync(mail, CancellationToken.None) == EmailSendOutcome.NotConfigured && dbServer.Connections == before, "（DB）Data Protection が無ければ認証ありの改訂では送らない");

            // 有効設定を外せば（Epoch+1）環境変数へ戻る。
            await Activate(null);
            Check(await withEnv.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.Accepted && Received(envServer).Length == 4, "（DB）有効設定を外せば環境変数で送る");

            // DBを読めない：例外を投げず NotConfigured。DbContext が無い（DI未登録）なら環境変数・未設定の現行どおり。
            var broken = new ServiceCollection();
            broken.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(Path.Combine(dir, "missing.sqlite"))));
            await using (var brokenProvider = broken.BuildServiceProvider()) {
                var s = new ConfiguredEmailSender(brokenProvider.GetRequiredService<IServiceScopeFactory>(), dp, env, transport);
                Check(await s.SendAsync(mail, CancellationToken.None) == EmailSendOutcome.NotConfigured && !await s.DatabaseActiveAsync(CancellationToken.None), "（DB）DBを読めなければ NotConfigured（例外を投げない）");
            }
            await using (var bare = new ServiceCollection().BuildServiceProvider()) {
                Check(await new ConfiguredEmailSender(bare, null).SendAsync(mail, CancellationToken.None) == EmailSendOutcome.NotConfigured, "（DB）DBの登録が無く環境変数も無ければ NotConfigured");
                var count0 = Received(envServer).Length;
                Check(await new ConfiguredEmailSender(bare.GetRequiredService<IServiceScopeFactory>(), null, env, transport).SendAsync(mail, CancellationToken.None) == EmailSendOutcome.Accepted && Received(envServer).Length == count0 + 1, "（DB）DBの登録が無ければ環境変数で送る");
            }
            // 呼び出し側の取消は伝播する。
            await Activate(a);
            using (var cancelled = new CancellationTokenSource()) {
                cancelled.Cancel();
                try { await withEnv.SendAsync(mail, cancelled.Token); Check(false, "（DB）取消は伝播する"); } catch (OperationCanceledException) { Check(true, "（DB）取消は伝播する"); }
            }

            // DI：AddSemMail は常に ConfiguredEmailSender。DBの有効設定は環境変数なしの配置でも使える判定になる。
            var di = new ServiceCollection();
            di.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(dbPath)));
            di.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(keys));
            await using (var diProvider = di.AddSemMail(null).BuildServiceProvider()) {
                var resolved = diProvider.GetRequiredService<ISemEmailSender>();
                Check(resolved is ConfiguredEmailSender && SemMail.IsAvailable(resolved), "（DB）AddSemMail(null) でもDBの有効設定があれば使える");
            }

            // 秘密：ToString・ログ・DBファイルに平文のパスワード・ユーザー名・ホストを出さない。
            var secrets = new[] { Password, Username, EnvPassword, "127.0.0.1", "sender@example.invalid", "合成 送信者" };
            Check(!secrets.Any(s => withEnv.ToString().Contains(s)) && !secrets.Any(s => ConfiguredEmailSender.Validate(new MailSettingsRevision { Id = a, Host = "127.0.0.1", Port = 587, Username = Username, ProtectedPassword = [1], FromAddress = "sender@example.invalid", FromDisplayName = "合成 送信者", VerifiedAt = 2, State = "Verified" })!.ToString().Contains(s)), "（DB）送信器・設定の文字列表現に値を出さない");
            var logText = string.Join("\n", logs.Lines);
            Check(!logText.Contains(Password) && !logText.Contains(EnvPassword) && !logText.Contains(Username), "（DB）ログにパスワード・ユーザー名を出さない");
            SqliteConnection.ClearAllPools();
            var dbBytes = File.ReadAllBytes(dbPath).Concat(File.Exists(dbPath + "-wal") ? File.ReadAllBytes(dbPath + "-wal") : []).ToArray();
            Check(!Contains(dbBytes, Encoding.UTF8.GetBytes(Password)) && !Contains(dbBytes, Encoding.Unicode.GetBytes(Password)), "（DB）DBファイルに平文のパスワードが無い");
        } finally {
            await provider.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
        return count;
    }

    static bool Contains(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Length; i++)
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return true;
        return false;
    }
}
