using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Data;
using Microsoft.AspNetCore.Identity;

// 日次バックアップPR1「作成と検証の部品」（BackupRunner・BackupSettings・SnapshotParts）の検査。合成の一時ディレクトリ・合成DB・合成鍵だけを使い、実DB・鍵・volumeには触れない。
// 設計書 docs/runtime/DAILY-BACKUP-DESIGN.ja.md 13章の 1・2・3・7・9・10・11 に対応する。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static partial class BackupRunnerChecks
{
    const string Sentinel = "SENTINEL-b4c1d7"; // パス・例外本文へ混ぜ、出力へ漏れないことを確かめる番兵
    static int checks;
    static void Check(bool ok, string label) { if (!ok) throw new Exception("backup: " + label); checks++; }

    sealed class FixedClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }

    sealed class Layout
    {
        public string Dir = "", Data = "", Keys = "", Startup = "", Bk = "", Db = "";
        public ProductSettings Product => new(Db, Startup, new("https://localhost:19878", Keys));
        public BackupSettings Backup => new(Bk);
        public StringWriter Err = new();
        public BackupRunner Runner2(DateTimeOffset now, int keepAuto, int manualDays) =>
            new(Product, Backup, new BackupRunnerOptions(new FixedClock(now), Err, false, 1024 * 1024, keepAuto, manualDays, RemnantLimit));
        public BackupRunner Runner(DateTimeOffset? now = null, long margin = 1024 * 1024, bool refuseRoot = false, int? remnantLimit = null) =>
            new(Product, Backup, new BackupRunnerOptions(new FixedClock(now ?? DateTimeOffset.UtcNow), Err, refuseRoot, margin, RemnantLimit: remnantLimit ?? RemnantLimit));
    }

    // 既存の検査は残骸を何件も積んで続ける（PR1・PR2の前提）ので、failed-attempts-limit は検査ごとに無効にし、専用の検査（RemnantLimitAsync）で確かめる。
    const int RemnantLimit = int.MaxValue;

    static string Root = "";
    static readonly UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    static async Task<Layout> NewAsync(string tag, bool wal = false)
    {
        var dir = Path.Combine(Root, tag + "-" + Sentinel); Directory.CreateDirectory(dir, Dir700);
        var l = new Layout { Dir = dir, Data = Path.Combine(dir, "data") };
        l.Keys = Path.Combine(l.Data, "keys"); l.Startup = Path.Combine(dir, "startup"); l.Bk = Path.Combine(dir, "bk"); l.Db = Path.Combine(l.Data, "sem.sqlite");
        foreach (var d in new[] { l.Data, l.Keys, l.Startup, l.Bk }) Directory.CreateDirectory(d, Dir700);
        var seed = new ServiceCollection(); seed.AddLogging();
        seed.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(l.Db, SqliteOpenMode.ReadWriteCreate)));
        seed.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
        await using (var provider = seed.BuildServiceProvider()) {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await SqliteStorageInitializer.InitializeAsync(db);
            db.Users.Add(new() { Id = "synthetic", UserName = "synthetic@example.invalid", Email = "synthetic@example.invalid", EmailConfirmed = true, SecurityStamp = "synthetic-stamp", DisplayName = "合成人物", Enabled = true });
            await db.SaveChangesAsync();
        }
        var keys = new ServiceCollection(); keys.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(l.Keys));
        using (var sp = keys.BuildServiceProvider()) sp.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture").Protect("synthetic-only");
        if (wal) Exec(l.Db, "PRAGMA journal_mode=WAL;");
        return l;
    }

    static void Exec(string db, string sql, bool foreignKeys = true)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, ForeignKeys = foreignKeys, Pooling = false }.ToString());
        c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }
    static long Scalar(string db, string sql, SqliteOpenMode mode = SqliteOpenMode.ReadOnly)
    {
        using var c = new SqliteConnection(ProductStorage.ConnectionString(db, mode)); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar());
    }
    static string Text(string db, string sql)
    {
        using var c = new SqliteConnection(ProductStorage.ConnectionString(db, SqliteOpenMode.ReadOnly)); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = sql; return Convert.ToString(cmd.ExecuteScalar())!;
    }
    static string Hash(string file) { using var s = File.OpenRead(file); return Convert.ToHexStringLower(SHA256.HashData(s)); }
    // 全体のバックアップ項目だけ（イベント単位の event-* は別枠。EventSnapshotChecks が見る）。
    static string[] Snapshots(Layout l) => Directory.GetDirectories(l.Bk).Select(Path.GetFileName).Select(n => n!).Where(n => !n.StartsWith("event-", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
    static bool Private(string path) => (File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) == 0;
    static string Tree(string dir) => string.Join("|", Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(p => Path.GetRelativePath(dir, p) + (File.Exists(p) ? ":" + Hash(p) : "")));
    static bool NoLeak(Layout l, params string[] outputs) =>
        outputs.All(o => !o.Contains(Sentinel) && !o.Contains(l.Dir) && !o.Contains("example.invalid") && !o.Contains("synthetic-stamp") && !o.Contains("<key") && !o.Contains("Exception"));

    public static async Task RunAsync()
    {
        Root = Path.Combine(Path.GetTempPath(), "sem-backup-check-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Root, Dir700);
        try {
            await Settings();
            await Creation(wal: false);
            await Creation(wal: true);
            await Failures();
            await Locking();
            await Environment_();
            await Concurrent(wal: false);
            await Concurrent(wal: true);
            await BusySource();
            await Isolation();
            await RetentionAsync(); // 日次バックアップPR2：保持
            await RemnantLimitAsync(); // 日次バックアップPR4：failed-attempts-limit
            await EventSnapshotsAsync(); // イベント単位のスナップショット T57 PR①：保存・自動取得
            await RestoreAsync(); // 日次バックアップPR7：復元 第1段階（--host-operator restore-backup）
            await ServiceSettingsAsync(); // サービス設定の自動バックアップ（編集時・7日保持）
        } finally { SqliteConnection.ClearAllPools(); Directory.Delete(Root, true); }
        Console.WriteLine($"バックアップ作成・検証部品 {checks}検査: 成功（合成DB／鍵のみ）");
    }

    // 設定検査：未設定・demoでは何もしない。相対・traversal・内外の重なりを拒否。
    static async Task Settings()
    {
        var l = await NewAsync("settings");
        var map = new Dictionary<string, string>();
        string? Env(string k) => map.GetValueOrDefault(k);
        void Rejects(string label, string code, ProductSettings? product)
        {
            try { BackupSettings.Load(Env, product); } catch (InvalidOperationException e) { Check(e.Message == code, label); return; }
            throw new Exception("backup: 拒否されません " + label);
        }
        Check(BackupSettings.Load(Env, l.Product) is null, "SEM_BACKUP_DIRECTORY未設定は無効（null）");
        Check(BackupSettings.Load(Env, null) is null, "demoで未設定は何もしない");
        map["SEM_BACKUP_DIRECTORY"] = l.Bk;
        Check(BackupSettings.Load(Env, l.Product)!.Directory == l.Bk, "明示設定");
        map["SEM_BACKUP_DIRECTORY"] = l.Bk + "/./";
        Check(BackupSettings.Load(Env, l.Product)!.Directory == l.Bk, "正規化した同じ場所");
        map["SEM_BACKUP_DIRECTORY"] = l.Bk;
        Rejects("demoで設定があれば混在として拒否", "SEM_PRODUCT_MIXED_CONFIGURATION", null);
        // ProductSettings.Load側（demo）も同じ変数を混在として拒否する。
        var demo = new Dictionary<string, string> { ["SEM_BACKUP_DIRECTORY"] = l.Bk };
        try { ProductSettings.Load(k => demo.GetValueOrDefault(k)); throw new Exception("backup: demo混在が通った"); }
        catch (InvalidOperationException e) { Check(e.Message == "SEM_PRODUCT_MIXED_CONFIGURATION", "ProductSettingsのdemoはSEM_BACKUP_DIRECTORY混在を拒否"); }
        Check(ProductSettings.Load(_ => null) is null, "demo既定は不変");
        foreach (var bad in new[] { "", "relative/bk", "bk", Path.Combine(l.Bk, "..", "data"), Path.Combine(l.Bk, "..", "data", "keys"), l.Data, l.Keys,
            Path.Combine(l.Data, "bk"), Path.Combine(l.Keys, "bk"), l.Startup, Path.Combine(l.Startup, "bk"), l.Dir, Root, "/", Path.Combine(l.Dir, "bk\u0000x"), l.Bk + "\n" }) {
            map["SEM_BACKUP_DIRECTORY"] = bad; Rejects("不正な保存先を拒否 [" + bad.Replace(Sentinel, "S") + "]", "SEM_PRODUCT_INVALID_CONFIGURATION", l.Product);
        }
        // 例外本文に配置値を出さない。
        map["SEM_BACKUP_DIRECTORY"] = l.Data;
        try { BackupSettings.Load(Env, l.Product); } catch (InvalidOperationException e) { Check(NoLeak(l, e.Message) && e.InnerException is null, "設定拒否の本文にパスを出さない"); }
    }

    // 作成：整合した複製・verified.json・鍵の同梱・原本不変・権限・状態・出力。
    static async Task Creation(bool wal)
    {
        var l = await NewAsync(wal ? "create-wal" : "create", wal);
        Check(Text(l.Db, "PRAGMA journal_mode;") == (wal ? "wal" : "delete"), wal ? "合成DBはWAL" : "合成DBはrollback journal");
        var before = Hash(l.Db); var keysBefore = Tree(l.Keys);
        var at = new DateTimeOffset(2026, 12, 8, 18, 30, 0, TimeSpan.Zero); // JSTでは翌9日03:30
        var r = await l.Runner(at).RunAsync(BackupKind.Auto);
        Check(r.Succeeded && r.Stage == "ok" && r.Name is not null && BackupNames.Auto.IsMatch(r.Name), "自動バックアップ成功と名前形式（wal=" + wal + "）");
        Check(r.Name!.StartsWith("auto-20261209-20261208T183000000-"), "名前はJST日付＋UTC時刻");
        var snap = Path.Combine(l.Bk, r.Name);
        var files = Directory.GetFiles(snap, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(snap, p)).Order(StringComparer.Ordinal).ToArray();
        Check(files.Contains("database.sqlite") && files.Contains("verified.json") && files.Count(f => f.StartsWith("keys/") && f.EndsWith(".xml")) == Directory.GetFiles(l.Keys).Length, "DB・鍵・verified.jsonを同梱");
        Check(!files.Any(f => f.Contains("-wal") || f.Contains("-shm") || f.Contains("-journal")), "コピーに-wal・-shm・-journalが残らない");
        using var marker = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(snap, "verified.json")));
        var m = marker.RootElement;
        var listed = m.GetProperty("files").EnumerateArray().ToDictionary(e => e.GetProperty("file").GetString()!, e => e.GetProperty("sha256").GetString()!);
        Check(listed.Count == files.Length - 1 && listed.All(kv => Hash(Path.Combine(snap, kv.Key)) == kv.Value), "verified.jsonの全ファイルsha256が一致");
        Check(m.GetProperty("schema").GetInt32() == 1 && m.GetProperty("kind").GetString() == "auto" && m.GetProperty("createdAt").GetString() == "2026-12-08T18:30:00Z", "kind・createdAt・schema");
        await using (var ef = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(ProductStorage.ConnectionString(Path.Combine(snap, "database.sqlite"), SqliteOpenMode.ReadOnly)).Options)) {
            var applied = (await ef.Database.GetAppliedMigrationsAsync()).ToArray();
            Check(m.GetProperty("migrations").EnumerateArray().Select(e => e.GetString()).SequenceEqual(applied) && applied.Length > 0, "適用済みmigrationを記録");
            Check(m.GetProperty("bytes").GetInt64() == files.Where(f => f != "verified.json").Sum(f => new FileInfo(Path.Combine(snap, f)).Length) && r.Bytes == m.GetProperty("bytes").GetInt64(), "bytesの記録");
            Check((await ef.Users.SingleAsync()).SecurityStamp == "synthetic-stamp", "行の指紋が原DBと一致");
        }
        Check(Scalar(Path.Combine(snap, "database.sqlite"), "SELECT COUNT(*) FROM AspNetUsers") == Scalar(l.Db, "SELECT COUNT(*) FROM AspNetUsers"), "行数一致");
        if (!wal) Check(Hash(l.Db) == before, "原DBのバイトが不変");
        Check(Tree(l.Keys) == keysBefore, "原鍵が不変");
        Check(Private(snap) && Private(Path.Combine(snap, "keys")) && files.All(f => Private(Path.Combine(snap, f))), "ディレクトリ0700・ファイル0600");
        Check(Private(Path.Combine(l.Bk, BackupRunner.LockFileName)) && File.Exists(Path.Combine(l.Bk, BackupRunner.StatusFileName)), "backup.lock・状態ファイルは所有者のみ");
        // 保護値を別の鍵ディレクトリ（コピー）で復号できる。
        var op = new ServiceCollection(); op.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(l.Keys));
        var cp = new ServiceCollection(); cp.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(snap, "keys")));
        using (var a = op.BuildServiceProvider()) using (var b = cp.BuildServiceProvider())
            Check(b.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture").Unprotect(a.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture").Protect("roundtrip")) == "roundtrip", "同梱した鍵で保護値を復号");
        Check(l.Err.ToString().Length == 0, "成功時は標準エラーへ何も書かない");
        using var status = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(l.Bk, BackupRunner.StatusFileName)));
        var s = status.RootElement;
        Check(s.GetProperty("lastAuto").GetProperty("result").GetString() == "ok" && s.GetProperty("lastAuto").GetProperty("name").GetString() == r.Name && s.GetProperty("consecutiveFailures").GetInt32() == 0 && s.GetProperty("remnants").GetInt32() == 0, "状態ファイル（成功）");
        Check(NoLeak(l, File.ReadAllText(Path.Combine(l.Bk, BackupRunner.StatusFileName))), "状態ファイルにパス・秘密・メールがない");
        // 手動
        var mr = await l.Runner(at.AddMinutes(1)).RunAsync(BackupKind.Manual);
        Check(mr.Succeeded && BackupNames.Manual.IsMatch(mr.Name!) && !BackupNames.Auto.IsMatch(mr.Name!), "手動バックアップの名前形式");
        Check(JsonDocument.Parse(File.ReadAllBytes(Path.Combine(l.Bk, mr.Name!, "verified.json"))).RootElement.GetProperty("kind").GetString() == "manual", "手動のkind");
        Check(Snapshots(l).Length == 2 && Snapshots(l).All(BackupNames.IsBackupName), "2件・形式一致");
        Check(Hash(Path.Combine(snap, "database.sqlite")) == listed["database.sqlite"], "既存バックアップは不変");
    }

    // 失敗注入：各段階の失敗で verified.json が無く、何も消えず、出力は固定語だけ。
    static async Task Failures()
    {
        var l = await NewAsync("fail");
        var good = await l.Runner().RunAsync(BackupKind.Auto);
        var goodTree = Tree(Path.Combine(l.Bk, good.Name!));
        int expectedFailures = 0;
        foreach (var stage in new[] { "copy", "verify", "mark" }) {
            var runner = l.Runner(); runner.StageHook = s => s == stage ? throw new IOException("path " + l.Dir + " " + Sentinel + " <key>secret</key>") : Task.CompletedTask;
            l.Err.GetStringBuilder().Clear();
            var r = await runner.RunAsync(BackupKind.Auto); expectedFailures++;
            Check(!r.Succeeded && r.Stage == stage, "段階 " + stage + " の失敗を報告");
            Check(l.Err.ToString() == "SEM_BACKUP_FAILED kind=auto stage=" + stage + Environment.NewLine, "標準エラーは固定語1行 " + stage);
            Check(NoLeak(l, l.Err.ToString(), File.ReadAllText(Path.Combine(l.Bk, BackupRunner.StatusFileName))), "失敗の出力・状態にパス・本文・秘密がない " + stage);
            var failed = Snapshots(l).Where(n => !File.Exists(Path.Combine(l.Bk, n, "verified.json"))).ToArray();
            Check(failed.Length == expectedFailures && failed.All(n => !File.Exists(Path.Combine(l.Bk, n, "verified.json"))), "失敗した段階でverified.jsonを付けない " + stage);
            Check(Tree(Path.Combine(l.Bk, good.Name!)) == goodTree, "失敗しても既存の検証済みバックアップは消えない・変わらない");
            using var st = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(l.Bk, BackupRunner.StatusFileName)));
            Check(st.RootElement.GetProperty("consecutiveFailures").GetInt32() == expectedFailures && st.RootElement.GetProperty("remnants").GetInt32() == expectedFailures && st.RootElement.GetProperty("lastAuto").GetProperty("result").GetString() == stage, "状態に失敗段階・連続失敗・残骸件数");
        }
        // 成功で連続失敗が戻る。失敗した試行を成功へ流用しない。
        var ok = await l.Runner().RunAsync(BackupKind.Manual);
        Check(ok.Succeeded && JsonDocument.Parse(File.ReadAllBytes(Path.Combine(l.Bk, BackupRunner.StatusFileName))).RootElement.GetProperty("consecutiveFailures").GetInt32() == 0, "成功で連続失敗が0へ戻る");
        Check(Snapshots(l).Count(n => File.Exists(Path.Combine(l.Bk, n, "verified.json"))) == 2, "検証済みは成功した2件だけ");

        // 停止（キャンセル）は残骸になり、成功と数えない。
        var cancel = new CancellationTokenSource(); var cr = l.Runner(); cr.StageHook = s => { if (s == "verify") cancel.Cancel(); return Task.CompletedTask; };
        l.Err.GetStringBuilder().Clear();
        var c = await cr.RunAsync(BackupKind.Auto, cancel.Token);
        Check(!c.Succeeded && c.Stage == "cancelled" && l.Err.ToString() == "SEM_BACKUP_FAILED kind=auto stage=cancelled" + Environment.NewLine, "キャンセルは cancelled");
        Check(Snapshots(l).Count(n => !File.Exists(Path.Combine(l.Bk, n, "verified.json"))) == expectedFailures + 1, "キャンセルのコピーはverified.jsonなしで残る");

        // 空き容量不足は作る前に止まる（新しいディレクトリを作らない）。
        var before = Snapshots(l); l.Err.GetStringBuilder().Clear();
        var space = await l.Runner(margin: long.MaxValue / 4).RunAsync(BackupKind.Auto);
        Check(!space.Succeeded && space.Stage == "space" && Snapshots(l).SequenceEqual(before) && l.Err.ToString() == "SEM_BACKUP_FAILED kind=auto stage=space" + Environment.NewLine, "空き容量不足は何も作らない");

        // 検証で落ちる原本：外部キー違反・migration履歴の欠落・鍵の欠落／不正。
        async Task VerifyFails(string label, Action<Layout> damage)
        {
            var d = await NewAsync("fail-" + label); damage(d); var n0 = Snapshots(d).Length;
            var r = await d.Runner().RunAsync(BackupKind.Auto);
            Check(!r.Succeeded && r.Stage == "verify", "検証失敗: " + label);
            var dirs = Snapshots(d);
            Check(dirs.Length == n0 + 1 && !File.Exists(Path.Combine(d.Bk, dirs[0], "verified.json")) && NoLeak(d, d.Err.ToString()), "検証失敗はverified.jsonなし・出力は固定語: " + label);
        }
        await VerifyFails("fk", d => Exec(d.Db, "PRAGMA foreign_keys=OFF; INSERT INTO AspNetUserClaims (UserId, ClaimType, ClaimValue) VALUES ('no-such-user','t','v');", foreignKeys: false));
        await VerifyFails("migration", d => Exec(d.Db, "DELETE FROM __EFMigrationsHistory WHERE MigrationId=(SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC LIMIT 1);"));
        await VerifyFails("key", d => { foreach (var f in Directory.GetFiles(d.Keys)) File.WriteAllText(f, "<key id='11111111-1111-1111-1111-111111111111' version='1'><creationDate>2026-01-01T00:00:00Z</creationDate><activationDate>2026-01-01T00:00:00Z</activationDate><expirationDate>2027-01-01T00:00:00Z</expirationDate></key>"); });
        await VerifyFails("dtd", d => { foreach (var f in Directory.GetFiles(d.Keys)) File.WriteAllText(f, "<!DOCTYPE x [<!ENTITY e SYSTEM 'file:///etc/passwd'>]><key>&e;</key>"); });
        // 鍵なし・DBなしは原本の前提不成立（copy段階）。コピーは作らない。
        var nokeys = await NewAsync("fail-nokeys"); foreach (var f in Directory.GetFiles(nokeys.Keys)) File.Delete(f);
        var nk = await nokeys.Runner().RunAsync(BackupKind.Auto);
        Check(!nk.Succeeded && nk.Stage == "copy" && Snapshots(nokeys).Length == 0, "鍵がなければコピーを作らない");
        var nodb = await NewAsync("fail-nodb"); File.Delete(nodb.Db);
        var nd = await nodb.Runner().RunAsync(BackupKind.Auto);
        Check(!nd.Succeeded && !File.Exists(nodb.Db) && Snapshots(nodb).All(n => !File.Exists(Path.Combine(nodb.Bk, n, "verified.json"))), "DBがなくても新規作成せずverified.jsonも付けない");
    }

    // backup.lock：他が持っていれば busy。失敗ではないので状態・標準エラーに書かない。
    static async Task Locking()
    {
        var l = await NewAsync("lock");
        var first = await l.Runner().RunAsync(BackupKind.Auto);
        var statusBefore = File.ReadAllText(Path.Combine(l.Bk, BackupRunner.StatusFileName));
        using (var other = new FileStream(Path.Combine(l.Bk, BackupRunner.LockFileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
            var busy = await l.Runner().RunAsync(BackupKind.Manual);
            Check(!busy.Succeeded && busy.Stage == "busy" && busy.Name is null, "lockを他が持てばbusy");
        }
        Check(Snapshots(l).Length == 1 && File.ReadAllText(Path.Combine(l.Bk, BackupRunner.StatusFileName)) == statusBefore && l.Err.ToString().Length == 0, "busyはコピーも状態も標準エラーも書かない");
        // 実行中の同時実行（自動と手動）：実行中の1件だけが通り、もう一方はbusy。
        var gate = new TaskCompletionSource(); var entered = new TaskCompletionSource();
        var a = l.Runner(); a.StageHook = async s => { if (s == "verify") { entered.TrySetResult(); await gate.Task; } };
        var running = a.RunAsync(BackupKind.Auto); await entered.Task;
        var b = await l.Runner().RunAsync(BackupKind.Manual);
        Check(b.Stage == "busy" && !b.Succeeded, "実行中の同時実行はbusy");
        gate.SetResult(); var done = await running;
        Check(done.Succeeded && Snapshots(l).Length == 2, "実行中の1件は完了し、busyの側は何も作らない");
        var after = await l.Runner().RunAsync(BackupKind.Manual);
        Check(after.Succeeded, "lock解放後は取れる");
    }

    // 保存先の権限・リンク・不在・root実行。
    static async Task Environment_()
    {
        var l = await NewAsync("env");
        // 不在：作らず unavailable。
        var missing = new Layout { Dir = l.Dir, Data = l.Data, Keys = l.Keys, Startup = l.Startup, Db = l.Db, Bk = Path.Combine(l.Dir, "missing-bk") };
        var mr = await missing.Runner().RunAsync(BackupKind.Auto);
        Check(!mr.Succeeded && mr.Stage == "unavailable" && !Directory.Exists(missing.Bk) && missing.Err.ToString() == "SEM_BACKUP_FAILED kind=auto stage=unavailable" + Environment.NewLine, "保存先がなければunavailable（作らない・標準エラー固定語）");
        // 保存先自体がシンボリックリンク：リンク先へ書かない。
        var target = Path.Combine(l.Dir, "link-target"); Directory.CreateDirectory(target, Dir700);
        var linked = new Layout { Dir = l.Dir, Data = l.Data, Keys = l.Keys, Startup = l.Startup, Db = l.Db, Bk = Path.Combine(l.Dir, "link-bk") };
        Directory.CreateSymbolicLink(linked.Bk, target);
        var lr = await linked.Runner().RunAsync(BackupKind.Auto);
        Check(!lr.Succeeded && lr.Stage == "unavailable" && Directory.GetFileSystemEntries(target).Length == 0, "保存先のシンボリックリンクは使わない（リンク先へ書かない）");
        // 保存先の途中がリンク。
        var parentLink = Path.Combine(l.Dir, "link-parent"); Directory.CreateSymbolicLink(parentLink, l.Dir);
        var viaParent = new Layout { Dir = l.Dir, Data = l.Data, Keys = l.Keys, Startup = l.Startup, Db = l.Db, Bk = Path.Combine(parentLink, "bk") };
        var pr = await viaParent.Runner().RunAsync(BackupKind.Auto);
        Check(!pr.Succeeded && pr.Stage == "unavailable" && Snapshots(l).Length == 0, "パスの途中のシンボリックリンクを使わない");
        // backup.lockがリンク：書かない。
        var lockTarget = Path.Combine(l.Dir, "lock-target.txt"); File.WriteAllText(lockTarget, "x");
        Directory.CreateSymbolicLink(Path.Combine(l.Bk, BackupRunner.LockFileName), lockTarget);
        var kr = await l.Runner().RunAsync(BackupKind.Auto);
        Check(!kr.Succeeded && kr.Stage == "unavailable" && File.ReadAllText(lockTarget) == "x" && Snapshots(l).Length == 0, "backup.lockがリンクなら使わない");
        File.Delete(Path.Combine(l.Bk, BackupRunner.LockFileName));
        // 状態ファイルがリンク：書かず、本体の結果は変えない。
        Directory.CreateSymbolicLink(Path.Combine(l.Bk, BackupRunner.StatusFileName), lockTarget);
        var sr = await l.Runner().RunAsync(BackupKind.Auto);
        Check(sr.Succeeded && File.ReadAllText(lockTarget) == "x", "状態ファイルがリンクでもリンク先へ書かない");
        File.Delete(Path.Combine(l.Bk, BackupRunner.StatusFileName));
        // グループ・他者が書ける保存先は使わない。
        File.SetUnixFileMode(l.Bk, Dir700 | UnixFileMode.GroupWrite);
        var wr = await l.Runner().RunAsync(BackupKind.Auto);
        Check(!wr.Succeeded && wr.Stage == "unavailable", "グループが書ける保存先は使わない");
        File.SetUnixFileMode(l.Bk, Dir700 | UnixFileMode.OtherWrite);
        Check((await l.Runner().RunAsync(BackupKind.Auto)).Stage == "unavailable", "他者が書ける保存先は使わない");
        File.SetUnixFileMode(l.Bk, Dir700);
        // root実行では使わない（既定）。この検査はroot実行のこともあるので、実際の判定と一致することだけ確かめる。
        var rr = await l.Runner(refuseRoot: true).RunAsync(BackupKind.Auto);
        Check(rr.Succeeded == !Environment.IsPrivilegedProcess, "root実行では使わない（既定）");
        // 原DB・鍵のパスがリンク：コピーを作らない。
        var src = await NewAsync("env-srclink"); var realDb = src.Db + ".real"; File.Move(src.Db, realDb); File.CreateSymbolicLink(src.Db, realDb);
        var xr = await src.Runner().RunAsync(BackupKind.Auto);
        Check(!xr.Succeeded && Snapshots(src).Length == 0, "原DBがリンクならコピーを作らない");
        // 保存先に既にある関係ないもの（人が置いたファイル・形式外・他の保全名）には触れない。
        var o = await NewAsync("env-others");
        foreach (var n in new[] { "startup-20260101T0000000000001-" + new string('a', 32), "pre-migrate-x", "notes" }) { Directory.CreateDirectory(Path.Combine(o.Bk, n)); File.WriteAllText(Path.Combine(o.Bk, n, "f"), "f"); }
        File.WriteAllText(Path.Combine(o.Bk, "human.txt"), "h");
        var oldTree = Tree(o.Bk);
        Check((await o.Runner().RunAsync(BackupKind.Auto)).Succeeded, "既存の他項目があっても作成できる");
        var newTree = Tree(o.Bk);
        Check(oldTree.Split('|').All(e => newTree.Split('|').Contains(e)), "既存の他項目（startup-*・pre-migrate-*・人のファイル）は不変");
    }

    // 作成中に別接続で書込みを続けても、コピーは整合し、書込み側はDefaultTimeoutで失敗しない。
    static async Task Concurrent(bool wal)
    {
        var l = await NewAsync("conc" + (wal ? "-wal" : ""), wal);
        var mb = int.TryParse(Environment.GetEnvironmentVariable("SEM_BACKUP_MEASURE_MB"), out var v) ? v : 24;
        Exec(l.Db, "CREATE TABLE LoadFixture (Id INTEGER PRIMARY KEY, Payload BLOB NOT NULL);");
        using (var c = new SqliteConnection(ProductStorage.ConnectionString(l.Db))) {
            c.Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO LoadFixture (Payload) VALUES ($p)"; var p = cmd.Parameters.Add("$p", SqliteType.Blob);
            var chunk = new byte[64 * 1024]; Random.Shared.NextBytes(chunk);
            for (int i = 0; i < mb * 16; i++) { p.Value = chunk; cmd.ExecuteNonQuery(); }
            tx.Commit();
        }
        var baseRows = Scalar(l.Db, "SELECT COUNT(*) FROM LoadFixture");
        var dbBytes = new FileInfo(l.Db).Length;
        using var stop = new CancellationTokenSource(); var errors = new List<string>(); long writes = 0; double maxMs = 0;
        var writer = Task.Run(() => {
            using var c = new SqliteConnection(ProductStorage.ConnectionString(l.Db)); c.Open();
            while (!stop.IsCancellationRequested) {
                var sw = Stopwatch.StartNew();
                try { using var cmd = c.CreateCommand(); cmd.CommandText = "INSERT INTO LoadFixture (Payload) VALUES (randomblob(1024)); UPDATE AspNetUsers SET DisplayName='書込み中' || (SELECT COUNT(*) FROM LoadFixture);"; cmd.ExecuteNonQuery(); writes++; }
                catch (SqliteException e) { lock (errors) errors.Add(e.SqliteErrorCode.ToString()); }
                maxMs = Math.Max(maxMs, sw.Elapsed.TotalMilliseconds); Thread.Sleep(1);
            }
        });
        await Task.Delay(100);
        var results = new List<BackupOutcome>(); var retries = new List<int>();
        for (int i = 0; i < 3; i++) { var rn = l.Runner(); results.Add(await rn.RunAsync(BackupKind.Manual)); retries.Add(rn.LastBusyRetries); }
        stop.Cancel(); await writer;
        Check(results.All(r => r.Succeeded), "書込み中でもバックアップが成功（wal=" + wal + " stage=" + string.Join(",", results.Select(r => r.Stage)) + "）");
        Check(errors.Count == 0 && writes > 0, "書込み側が失敗しない（DefaultTimeout内。件数 " + writes + "）");
        foreach (var r in results) {
            var copy = Path.Combine(l.Bk, r.Name!, "database.sqlite");
            Check(Scalar(copy, "SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check='ok'") == 1 && Scalar(copy, "SELECT COUNT(*) FROM LoadFixture") >= baseRows, "書込み中に取ったコピーが整合");
            var marker = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(l.Bk, r.Name!, "verified.json"))).RootElement;
            Check(marker.GetProperty("files").EnumerateArray().All(e => Hash(Path.Combine(l.Bk, r.Name!, e.GetProperty("file").GetString()!)) == e.GetProperty("sha256").GetString()), "書込み中のコピーのsha256が一致");
        }
        Console.WriteLine($"  [計測] journal={(wal ? "WAL" : "rollback")} DB={dbBytes / 1048576.0:F1}MiB 作成所要={string.Join("/", results.Select(r => r.Seconds.ToString("F3")))}秒 書込み={writes}件 最大書込み待ち={maxMs:F0}ms 書込み失敗={errors.Count} BUSY再取得={string.Join("/", retries)}回");
    }

    // 原DBが他の接続の書込み（EXCLUSIVE）で塞がっている間：BackupDatabaseは待たずにBUSYを返すので、取り直して成功する。長引けば失敗（copy）で、何も壊さない。
    static async Task BusySource()
    {
        var l = await NewAsync("busy");
        using (var holder = new SqliteConnection(ProductStorage.ConnectionString(l.Db))) {
            holder.Open(); using (var begin = holder.CreateCommand()) { begin.CommandText = "BEGIN EXCLUSIVE;"; begin.ExecuteNonQuery(); }
            var runner = l.Runner(); var task = runner.RunAsync(BackupKind.Manual);
            await Task.Delay(700);
            using (var end = holder.CreateCommand()) { end.CommandText = "COMMIT;"; end.ExecuteNonQuery(); }
            var r = await task;
            Check(r.Succeeded && runner.LastBusyRetries >= 1, "原DBが一時的に塞がれていても取り直して成功（再取得 " + runner.LastBusyRetries + " 回）");
            Check(Scalar(Path.Combine(l.Bk, r.Name!, "database.sqlite"), "SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check='ok'") == 1, "取り直したコピーが整合");
        }
        var held = new SqliteConnection(ProductStorage.ConnectionString(l.Db)); held.Open();
        using (var begin = held.CreateCommand()) { begin.CommandText = "BEGIN EXCLUSIVE;"; begin.ExecuteNonQuery(); }
        var sw = Stopwatch.StartNew(); l.Err.GetStringBuilder().Clear();
        var failed = await l.Runner().RunAsync(BackupKind.Auto);
        Check(!failed.Succeeded && failed.Stage == "copy" && sw.Elapsed.TotalSeconds < 15 && l.Err.ToString() == "SEM_BACKUP_FAILED kind=auto stage=copy" + Environment.NewLine, "塞がりが続けば約5秒で失敗（copy・固定語）。経過 " + sw.Elapsed.TotalSeconds.ToString("F1") + " 秒");
        Check(Snapshots(l).Where(n => BackupNames.Auto.IsMatch(n)).All(n => !File.Exists(Path.Combine(l.Bk, n, "verified.json"))), "塞がりの失敗はverified.jsonを付けない");
        held.Dispose();
        Console.WriteLine("  [計測] SQLite " + Text(l.Db, "SELECT sqlite_version();") + "（Microsoft.Data.Sqlite同梱）");
    }

    // 既存の起動時保全との分離：検証済みの形・件数・別ディレクトリ。稼働中（lease保持）でも作れる。
    static async Task Isolation()
    {
        var l = await NewAsync("iso");
        using (var runtime = await ProductStorage.OpenAsync(l.Product)) { // アプリ稼働中を模す：sem.runtime.leaseを保持
            Check(Directory.GetDirectories(l.Startup).Length == 1, "起動時保全は1件");
            var startupMarker = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(l.Startup, runtime.SnapshotId, "verified.json"))).RootElement;
            Check(startupMarker.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[] { "files", "schema" }), "起動時保全のverified.jsonの形は不変（schemaとfilesだけ）");
            Check(startupMarker.GetProperty("files").EnumerateArray().Count() == 1 + Directory.GetFiles(l.Keys).Length, "起動時保全のファイル一覧は不変（DB＋鍵）");
            var startupBefore = Directory.GetDirectories(l.Startup).Length;
            for (int i = 0; i < 20; i++) Check((await l.Runner().RunAsync(BackupKind.Manual)).Succeeded, "稼働中（lease保持）でも作成できる");
            Check(Directory.GetDirectories(l.Startup).Length == startupBefore && Snapshots(l).Length == 20, "バックアップは起動時保全の件数に影響しない（別の場所。手動は180日以内なので20件残る）");
        }
        using (var again = await ProductStorage.OpenAsync(l.Product)) Check(Directory.GetDirectories(l.Startup).Length == 2, "バックアップが何件あっても起動時保全は従来どおり増える・拒否されない");
        Check(Snapshots(l).Length == 20, "起動時保全はバックアップに触れない");
    }
}
