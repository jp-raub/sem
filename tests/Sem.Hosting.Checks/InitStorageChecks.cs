using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Authentication.Mail;
using Sem.Hosting;
using Sem.Web.Data;

// 運用者コマンド init-storage（新規インストール初期化）の検査。合成の一時ディレクトリだけを使い、実DB・鍵・volumeには触れない。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static class InitStorageChecks
{
    const string Sentinel = "SENTINEL-7f3a9c"; // パス・例外本文へ混ぜ、出力へ漏れないことを確かめる番兵
    static readonly Regex LineFormat = new(@"^SEM_HOST_OPERATOR_(OK|REJECTED|FAILED|PARTIAL)( [A-Za-z]+=[A-Za-z0-9._-]+)*$");
    const UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    static int checks;
    static string root = "";
    static bool Report(string line, bool ok) { if (!ok) Console.Error.WriteLine("不一致の出力行: " + line); return ok; }
    static void Check(bool ok, string label) { if (!ok) throw new Exception("init-storage: " + label); checks++; }

    sealed class FakeMail : ISemEmailSender
    {
        public int Count;
        public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken ct) { Interlocked.Increment(ref Count); return Task.FromResult(EmailSendOutcome.Accepted); }
    }

    sealed class Layout
    {
        public string Dir = "", Data = "", Keys = "", Backup = "", Db = "";
        public Dictionary<string, string> Env = new();
        public ProductSettings Settings => ProductSettings.Load(k => Env.GetValueOrDefault(k))!;
        public void Reconfigure()
        {
            Env["SEM_AUTH_DATABASE"] = Db; Env["SEM_AUTH_KEYS_DIRECTORY"] = Keys; Env["SEM_AUTH_BACKUP_DIRECTORY"] = Backup;
        }
    }

    static Layout New(string tag)
    {
        var dir = Path.Combine(root, tag + "-" + Sentinel);
        Directory.CreateDirectory(dir, Dir700);
        var l = new Layout { Dir = dir, Data = Path.Combine(dir, "data") };
        l.Keys = Path.Combine(l.Data, "keys"); l.Backup = Path.Combine(dir, "backup"); l.Db = Path.Combine(l.Data, "sem.sqlite");
        l.Env = new() { ["SEM_APPLICATION_MODE"] = "authenticated", ["SEM_AUTH_ORIGIN"] = "https://localhost:19877" };
        l.Reconfigure();
        return l;
    }

    static StorageInitHooks Hooks(Func<StorageInitStage, Task>? fault = null, bool root = false) => new(fault, root);

    static async Task<(int Code, string[] Out, string[] Err)> Run(Layout l, string[] args, StorageInitHooks? hooks = null, FakeMail? mail = null)
    {
        var o = new StringWriter(); var e = new StringWriter();
        var code = await HostOperator.RunAsync(args, k => l.Env.GetValueOrDefault(k), o, e,
            new HostOperatorEnvironment(MailFactory: mail is null ? null : _ => mail, InitStorage: hooks ?? Hooks()));
        string[] Lines(StringWriter w) => w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var (ol, el) = (Lines(o), Lines(e));
        foreach (var line in ol.Concat(el))
            Check(Report(line, LineFormat.IsMatch(line)) && !line.Contains(Sentinel) && !line.Contains('/') && !line.Contains("Exception") && !line.Contains(l.Dir), "出力は固定語だけ（番兵・パス・例外本文なし）");
        return (code, ol, el);
    }

    // 相対パス・種類・サイズ・mode・sha256（リンクは辿らない）。
    static string[] Tree(string path)
    {
        var lines = new List<string>();
        void Walk(string p)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(p).Order(StringComparer.Ordinal))
            {
                var rel = Path.GetRelativePath(path, entry);
                var link = new FileInfo(entry).LinkTarget;
                if (link is not null) { lines.Add($"L|{rel}|{link}"); continue; }
                var mode = File.GetUnixFileMode(entry);
                if (Directory.Exists(entry)) { lines.Add($"D|{rel}|{mode}"); Walk(entry); }
                else if (Path.GetFileName(entry) == "sem.runtime.lock") lines.Add($"F|{rel}|{new FileInfo(entry).Length}|{mode}|lock"); // 保持中のlockは開けない
                else { using var s = File.OpenRead(entry); lines.Add($"F|{rel}|{s.Length}|{mode}|{Convert.ToHexString(SHA256.HashData(s))}"); }
            }
        }
        if (!Directory.Exists(path)) return ["MISSING"];
        lines.Add($"D|.|{File.GetUnixFileMode(path)}");
        Walk(path);
        return lines.ToArray();
    }

    static async Task Reject(Layout l, string[] args, string reason, string label, StorageInitHooks? hooks = null)
    {
        var before = Tree(l.Dir);
        var r = await Run(l, args, hooks);
        Check(r.Code == 1 && r.Out.Length == 0 && r.Err.SequenceEqual(["SEM_HOST_OPERATOR_REJECTED reason=" + reason]), $"拒否 {reason}: {label}");
        Check(before.SequenceEqual(Tree(l.Dir)), $"拒否は何も作らない・変えない: {label}");
    }

    static readonly string[] Confirm = ["init-storage", "--confirm"];

    static bool NoStaging(string dir) => !Directory.EnumerateFileSystemEntries(dir, ".sem-init-*", SearchOption.AllDirectories).Any();

    static async Task AssertInitialized(Layout l, (int Code, string[] Out, string[] Err) r, string label)
    {
        Check(r.Code == 0 && r.Err.Length == 0 && r.Out.Length == 1, label + ": 終了0");
        var m = Regex.Match(r.Out[0], @"^SEM_HOST_OPERATOR_OK command=init-storage result=initialized migrations=(\d+) keys=1 snapshot=(startup-[A-Za-z0-9-]+)$");
        Check(m.Success && int.Parse(m.Groups[1].Value) > 0, label + ": 固定語の成功行");
        Check(File.Exists(l.Db) && new FileInfo(l.Db).Length > 0, label + ": DB配置");
        Check(File.GetUnixFileMode(l.Db) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), label + ": DBは0600");
        foreach (var d in new[] { l.Data, l.Keys, l.Backup }) Check(File.GetUnixFileMode(d) == Dir700, label + ": directoryは0700");
        var keyFiles = Directory.GetFileSystemEntries(l.Keys);
        Check(keyFiles.Length == 1 && keyFiles[0].EndsWith(".xml") && File.GetUnixFileMode(keyFiles[0]) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), label + ": 鍵は1本・.xml・0600");
        Check(System.Xml.Linq.XDocument.Load(keyFiles[0]).Root?.Name.LocalName == "key", label + ": 鍵XMLのroot要素はkey");
        Check(NoStaging(l.Dir), label + ": 作業領域は残らない");
        Check(Directory.GetFileSystemEntries(l.Data).Select(Path.GetFileName).Order().SequenceEqual(["keys", "sem.runtime.lock", "sem.sqlite"]), label + ": dataはDB・keys・ロックだけ");
        Check(!new[] { "-wal", "-shm", "-journal" }.Any(s => File.Exists(l.Db + s)), label + ": 補助ファイルなし");
        using (var storage = await ProductStorage.OpenAsync(l.Settings)) Check(storage.SnapshotId.StartsWith("startup-"), label + ": 製品のOpenAsyncが成功");
        // 鍵の往復（自動生成は無効のまま既存の1本だけで保護・復号できる）。
        string Protect(string text, bool unprotect)
        {
            var services = new ServiceCollection();
            services.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(l.Keys)).DisableAutomaticKeyGeneration();
            using var sp = services.BuildServiceProvider();
            var protector = sp.GetRequiredService<IDataProtectionProvider>().CreateProtector("init-storage-check");
            return unprotect ? protector.Unprotect(text) : protector.Protect(text);
        }
        Check(Protect(Protect("synthetic", false), true) == "synthetic", label + ": Data Protection往復");
        Check(Directory.GetFileSystemEntries(l.Keys).Length == 1, label + ": 往復で鍵は増えない");
    }

    static ApplicationDbContext Open(Layout l) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(ProductStorage.ConnectionString(l.Db)).Options);

    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsLinux()) throw new Exception("Linuxの隔離環境で実行してください");
        root = Path.Combine(Path.GetTempPath(), "sem-init-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, Dir700);
        var isRoot = Environment.IsPrivilegedProcess;
        try
        {
            // ---- 正常系 ----
            var ok = New("ok-empty");
            var before = Tree(ok.Dir);
            var probe = await Run(ok, ["init-storage", "--check"]);
            Check(probe.Code == 0 && probe.Out.SequenceEqual(["SEM_HOST_OPERATOR_OK command=init-storage result=ready-to-initialize"]) && probe.Err.Length == 0, "--checkは前提検査だけ");
            Check(before.SequenceEqual(Tree(ok.Dir)), "--checkは何も作らない（leaseも取らない）");
            var run = await Run(ok, Confirm);
            await AssertInitialized(ok, run, "空状態");
            // 同じ環境で特権初期設定へ進める。利用者はまだ作られていない。
            await using (var db = Open(ok)) Check(!await db.Users.AnyAsync(), "初期化は利用者を作らない");
            var mail = new FakeMail();
            ok.Env["SEM_MAIL_SMTP_HOST"] = "mail.example.invalid"; ok.Env["SEM_MAIL_FROM"] = "sem@example.invalid";
            var setup = await Run(ok, ["setup-privileged", "--email", "operator-record@example.invalid", "--display-name", "合成運用者", "--confirm"], mail: mail);
            Check(setup.Code == 0 && mail.Count == 1, "初期化直後にsetup-privilegedが終了0");
            await using (var db = Open(ok))
            {
                var bootstrap = await db.Users.Where(u => u.Bootstrap).ToListAsync();
                Check(bootstrap.Count == 1 && (await db.SiteStates.SingleAsync()).PendingAdminId == bootstrap[0].Id, "Bootstrap=1とSiteStates.PendingAdminId");
            }
            ok.Env.Remove("SEM_MAIL_SMTP_HOST"); ok.Env.Remove("SEM_MAIL_FROM");
            // 再実行は拒否。DBのバイトは不変。
            var hashBefore = Tree(ok.Dir);
            await Reject(ok, Confirm, "database-present", "初期化済みの再実行");
            await Reject(ok, ["init-storage", "--check"], "database-present", "初期化済みの--check");
            Check(hashBefore.SequenceEqual(Tree(ok.Dir)), "再実行でDB・鍵のハッシュ不変");

            var emptyKeys = New("ok-emptykeys"); Directory.CreateDirectory(emptyKeys.Data, Dir700); Directory.CreateDirectory(emptyKeys.Keys, Dir700);
            await AssertInitialized(emptyKeys, await Run(emptyKeys, Confirm), "空keys/から");
            var emptyBackup = New("ok-emptybackup"); Directory.CreateDirectory(emptyBackup.Backup, Dir700);
            await AssertInitialized(emptyBackup, await Run(emptyBackup, Confirm), "保全先が空directory");
            var existingData = New("ok-lockfile"); Directory.CreateDirectory(existingData.Data, Dir700);
            using (StorageLease.Acquire(existingData.Data)) { }
            await AssertInitialized(existingData, await Run(existingData, Confirm), "既存の空data＋ロックファイルから");

            // ---- 拒否（何も作らない）----
            var l = New("usage");
            await Reject(l, ["init-storage"], "confirm-required", "確認なし");
            await Reject(l, ["init-storage", "--confirm", "--confirm"], "usage", "重複引数");
            await Reject(l, ["init-storage", "--confirm", "--check"], "usage", "confirmとcheckの同時指定");
            await Reject(l, ["init-storage", "--confirm", "extra-" + Sentinel], "usage", "未知引数（値を出力しない）");
            await Reject(l, ["init-storage", "--confirm=" + Sentinel], "usage", "値付き引数");
            await Reject(l, ["init-storage", "--email", Sentinel, "--confirm"], "usage", "他コマンドの引数");
            await Reject(l, Confirm, "root-not-allowed", "root実行", Hooks(root: true));
            l.Env["SEM_APPLICATION_MODE"] = "demo"; foreach (var k in new[] { "SEM_AUTH_ORIGIN", "SEM_AUTH_DATABASE", "SEM_AUTH_KEYS_DIRECTORY", "SEM_AUTH_BACKUP_DIRECTORY" }) l.Env.Remove(k);
            await Reject(l, Confirm, "demo", "demo配置");
            l.Env["SEM_APPLICATION_MODE"] = "authenticated";
            await Reject(l, Confirm, "configuration", "設定欠落");

            var withDb = New("db-present"); Directory.CreateDirectory(withDb.Data, Dir700); File.WriteAllText(withDb.Db, "x");
            await Reject(withDb, Confirm, "database-present", "既存DB");
            var emptyDb = New("db-empty"); Directory.CreateDirectory(emptyDb.Data, Dir700); File.WriteAllBytes(emptyDb.Db, []);
            await Reject(emptyDb, Confirm, "database-present", "0バイトDB");
            var dirDb = New("db-dir"); Directory.CreateDirectory(dirDb.Db, Dir700);
            await Reject(dirDb, Confirm, "database-present", "DB名のdirectory");
            var onlyKeys = New("keys-only"); Directory.CreateDirectory(onlyKeys.Keys, Dir700); File.WriteAllText(Path.Combine(onlyKeys.Keys, "key-x.xml"), "<key/>");
            await Reject(onlyKeys, Confirm, "keys-present", "鍵だけ");
            var fullBackup = New("backup-full"); Directory.CreateDirectory(fullBackup.Backup, Dir700); File.WriteAllText(Path.Combine(fullBackup.Backup, "startup-old"), "x");
            await Reject(fullBackup, Confirm, "backup-present", "保全先に中身");
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            {
                var residue = New("residue" + suffix); Directory.CreateDirectory(residue.Data, Dir700); File.WriteAllText(residue.Db + suffix, "x");
                await Reject(residue, Confirm, "database-residue-present", "残存 " + suffix);
            }
            var unknown = New("unknown"); Directory.CreateDirectory(unknown.Data, Dir700); File.WriteAllText(Path.Combine(unknown.Data, "memo.txt"), "x");
            await Reject(unknown, Confirm, "data-not-empty", "未知ファイル");
            var unknownDir = New("unknown-dir"); Directory.CreateDirectory(Path.Combine(unknownDir.Data, "other"), Dir700);
            await Reject(unknownDir, Confirm, "data-not-empty", "未知directory");
            var lockBytes = New("lock-bytes"); Directory.CreateDirectory(lockBytes.Data, Dir700); File.WriteAllText(Path.Combine(lockBytes.Data, "sem.runtime.lock"), "x");
            await Reject(lockBytes, Confirm, "data-not-empty", "中身のあるロックファイル");
            var stagingData = New("staging-data"); Directory.CreateDirectory(Path.Combine(stagingData.Data, ".sem-init-x"), Dir700);
            await Reject(stagingData, Confirm, "staging-present", "dataの作業領域残存");
            var stagingKeys = New("staging-keys"); Directory.CreateDirectory(Path.Combine(stagingKeys.Keys, ".sem-init-x"), Dir700);
            await Reject(stagingKeys, Confirm, "staging-present", "keysの作業領域残存");

            // lease保持中（起動中のアプリ・別の初期化）
            var busy = New("busy"); Directory.CreateDirectory(busy.Data, Dir700);
            using (StorageLease.Acquire(busy.Data))
            {
                await Reject(busy, Confirm, "busy", "lease保持中");
                var checkWhileBusy = await Run(busy, ["init-storage", "--check"]);
                Check(checkWhileBusy.Code == 0, "--checkはleaseを取らないので保持中でも前提検査できる");
            }

            // リンク
            var other = Path.Combine(root, "other-" + Sentinel); Directory.CreateDirectory(other, Dir700);
            var linkData = New("link-data"); Directory.CreateDirectory(Path.Combine(linkData.Dir, "real"), Dir700); Directory.CreateSymbolicLink(linkData.Data, Path.Combine(linkData.Dir, "real"));
            await Reject(linkData, Confirm, "symlink", "data=symlink");
            var linkKeys = New("link-keys"); Directory.CreateDirectory(linkKeys.Data, Dir700); Directory.CreateSymbolicLink(linkKeys.Keys, other);
            await Reject(linkKeys, Confirm, "symlink", "keys=symlink");
            var linkBackup = New("link-backup"); Directory.CreateSymbolicLink(linkBackup.Backup, other);
            await Reject(linkBackup, Confirm, "symlink", "backup=symlink");
            var brokenDb = New("link-db"); Directory.CreateDirectory(brokenDb.Data, Dir700); File.CreateSymbolicLink(brokenDb.Db, Path.Combine(brokenDb.Dir, "nowhere"));
            await Reject(brokenDb, Confirm, "symlink", "リンク切れのDB");
            var brokenWal = New("link-wal"); Directory.CreateDirectory(brokenWal.Data, Dir700); File.CreateSymbolicLink(brokenWal.Db + "-wal", Path.Combine(brokenWal.Dir, "nowhere"));
            await Reject(brokenWal, Confirm, "symlink", "リンク切れの-wal");
            Check(Directory.GetFileSystemEntries(other).Length == 0, "リンク先へ何も書かない");

            // 配置
            var noParent = New("no-parent"); noParent.Db = Path.Combine(noParent.Dir, "missing", "data", "sem.sqlite"); noParent.Keys = Path.Combine(noParent.Dir, "missing", "data", "keys"); noParent.Reconfigure();
            await Reject(noParent, Confirm, "invalid-layout", "親directoryが無い");
            var deepKeys = New("deep-keys"); deepKeys.Keys = Path.Combine(deepKeys.Data, "a", "keys"); deepKeys.Reconfigure();
            await Reject(deepKeys, Confirm, "invalid-layout", "keysの親が無い（mkdir -pしない）");
            var keysFile = New("keys-file"); Directory.CreateDirectory(keysFile.Data, Dir700); File.WriteAllText(keysFile.Keys, "x");
            await Reject(keysFile, Confirm, "invalid-layout", "keysが通常ファイル");

            // 権限
            var wide = New("unsafe-data"); Directory.CreateDirectory(wide.Data, Dir700); File.SetUnixFileMode(wide.Data, (UnixFileMode)0b111_111_111);
            await Reject(wide, Confirm, "unsafe-permissions", "data=0777");
            var wideBackup = New("unsafe-backup"); Directory.CreateDirectory(wideBackup.Backup, Dir700); File.SetUnixFileMode(wideBackup.Backup, Dir700 | UnixFileMode.GroupWrite);
            await Reject(wideBackup, Confirm, "unsafe-permissions", "backup=0770");
            var wideKeys = New("unsafe-keys"); Directory.CreateDirectory(wideKeys.Keys, Dir700); File.SetUnixFileMode(wideKeys.Keys, Dir700 | UnixFileMode.OtherWrite);
            await Reject(wideKeys, Confirm, "unsafe-permissions", "keys=0702");
            if (isRoot) Console.WriteLine("init-storage: 未実施（root実行のため）: 親directory 0500 のpermission-denied");
            else
            {
                var denied = New("denied"); File.SetUnixFileMode(denied.Dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                try { await Reject(denied, Confirm, "permission-denied", "親が書込不可"); } finally { File.SetUnixFileMode(denied.Dir, Dir700); }
            }

            // ---- 途中失敗の注入（確定点前）：巻き戻して元の状態へ、そのまま再実行で成功 ----
            var stages = new (StorageInitStage Stage, string Name)[] {
                (StorageInitStage.AfterCreateDatabase, "create-database"), (StorageInitStage.AfterMigrate, "migrate"), (StorageInitStage.AfterGenerateKeys, "generate-keys"),
                (StorageInitStage.AfterVerify, "verify"), (StorageInitStage.AfterKeysPlaced, "place") };
            foreach (var (stage, name) in stages)
            {
                foreach (var preexisting in new[] { false, true })
                {
                    if (preexisting && stage is StorageInitStage.AfterCreateDatabase or StorageInitStage.AfterMigrate or StorageInitStage.AfterVerify) continue;
                    var f = New($"fault-{name}-{(preexisting ? "pre" : "new")}");
                    if (preexisting) { Directory.CreateDirectory(f.Data, Dir700); Directory.CreateDirectory(f.Keys, Dir700); Directory.CreateDirectory(f.Backup, Dir700); }
                    var original = Tree(f.Dir);
                    var r = await Run(f, Confirm, Hooks(s => s == stage ? throw new IOException(Sentinel + " /secret/path") : Task.CompletedTask));
                    Check(r.Code == 1 && r.Out.Length == 0 && r.Err.SequenceEqual([$"SEM_HOST_OPERATOR_FAILED command=init-storage stage={name} rollback=complete"]), $"失敗 {name}: 終了1・rollback=complete");
                    Check(NoStaging(f.Dir) && !File.Exists(f.Db), $"失敗 {name}: 作業領域とDBは残らない");
                    // 元から在ったものは残り、今回作ったものは消える。残る差分は再実行で許容されるロックファイルだけ。
                    var after = Tree(f.Dir).Where(x => !x.Contains("sem.runtime.lock")).ToArray();
                    var expected = original.ToList();
                    if (!preexisting) expected.Add($"D|data|{Dir700}");
                    Check(after.Order().SequenceEqual(expected.Order()), $"失敗 {name}: {(preexisting ? "元の空keys/・空backupが残る" : "今回作ったkeys・backupが消える")}");
                    await AssertInitialized(f, await Run(f, Confirm), $"失敗 {name} 後の再実行");
                }
            }

            // ---- 事後検証の失敗（確定後）：配置物は残り、終了2 ----
            var post = New("post-verify");
            StorageLease? held = null;
            try
            {
                var r = await Run(post, Confirm, Hooks(s => { if (s == StorageInitStage.BeforePostVerify) held = StorageLease.Acquire(post.Data); return Task.CompletedTask; }));
                Check(r.Code == 2 && r.Out.Length == 0 && r.Err.SequenceEqual(["SEM_HOST_OPERATOR_PARTIAL command=init-storage result=initialized verify=failed next=check-startup"]), "事後検証失敗は終了2・verify=failed");
                Check(File.Exists(post.Db) && Directory.GetFileSystemEntries(post.Keys).Length == 1 && NoStaging(post.Dir), "確定済みの配置物は消さない");
            }
            finally { held?.Dispose(); }
            using (var storage = await ProductStorage.OpenAsync(post.Settings)) Check(true, "lease解放後はOpenAsyncが成功");

            // ---- 二重実行 ----
            var twice = New("twice");
            var both = await Task.WhenAll(Run(twice, Confirm), Run(twice, Confirm));
            Check(both.Count(x => x.Code == 0) == 1, "二重実行でOKはちょうど1件");
            foreach (var x in both.Where(x => x.Code != 0))
                Check(x.Code == 1 && x.Err.Single() is "SEM_HOST_OPERATOR_REJECTED reason=busy" or "SEM_HOST_OPERATOR_REJECTED reason=database-present", "もう一方はbusyかdatabase-present");
            await AssertInitialized(twice, both.Single(x => x.Code == 0), "二重実行の成功側");

            Console.WriteLine($"init-storage {checks}検査: 成功（合成DB／鍵のみ{(isRoot ? "。root実行のため権限系の一部は未実施" : "")}）");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var p in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)) try { File.SetUnixFileMode(p, Dir700); } catch { }
            Directory.Delete(root, true);
        }
    }
}
