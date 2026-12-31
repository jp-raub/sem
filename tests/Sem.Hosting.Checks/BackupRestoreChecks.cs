using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Authentication;
using Sem.Hosting;
using Sem.Web.Data;

// 日次バックアップPR7「復元 第1段階」（--host-operator restore-backup --list|--check|--confirm。BackupRestorer）の検査。
// 合成の一時ディレクトリ・合成DB・合成鍵だけを使い、実DB・鍵・volumeには触れない。設計書 docs/runtime/DAILY-BACKUP-DESIGN.ja.md 10.3・13章-12・14 に対応する。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static partial class BackupRunnerChecks
{
    static readonly DateTimeOffset RestBase = new(2026, 12, 5, 3, 30, 0, TimeSpan.Zero);
    static readonly RestoreBackupHooks NotRoot = new(TreatAsRoot: false);

    sealed record Op(int Code, string Out, string Err);

    static Dictionary<string, string> EnvMap(Layout l, bool withBackup = true, string? backupDir = null)
    {
        var map = new Dictionary<string, string> {
            ["SEM_APPLICATION_MODE"] = "authenticated", ["SEM_AUTH_ORIGIN"] = "https://localhost:19878", ["SEM_AUTH_DATABASE"] = l.Db,
            ["SEM_AUTH_KEYS_DIRECTORY"] = l.Keys, ["SEM_AUTH_BACKUP_DIRECTORY"] = l.Startup };
        if (withBackup) map["SEM_BACKUP_DIRECTORY"] = backupDir ?? l.Bk;
        return map;
    }

    static async Task<Op> RunOp(Layout l, string[] args, RestoreBackupHooks? hooks = null, TimeProvider? clock = null, Dictionary<string, string>? env = null)
    {
        var map = env ?? EnvMap(l); var o = new StringWriter(); var e = new StringWriter();
        var code = await HostOperator.RunAsync(["restore-backup", .. args], k => map.GetValueOrDefault(k), o, e, new HostOperatorEnvironment(clock, null, null, hooks ?? NotRoot));
        var op = new Op(code, o.ToString(), e.ToString());
        Check(NoLeak(l, op.Out, op.Err) && !op.Out.Contains(l.Bk) && !op.Err.Contains(l.Bk), "復元：出力にパス・番兵・利用者情報・例外本文を出さない");
        return op;
    }

    static bool Rejected(Op op, string reason) => op.Code == 1 && op.Out.Length == 0 && op.Err.Trim() == "SEM_HOST_OPERATOR_REJECTED reason=" + reason;
    static string State(Layout l) => Tree(l.Bk) + "#" + Tree(l.Data) + "#" + Tree(l.Startup);

    static async Task<string> MakeBackup(Layout l, BackupKind kind, DateTimeOffset at)
    {
        var r = await l.Runner(at).RunAsync(kind); Check(r.Succeeded, "復元：検査用のバックアップ作成"); return r.Name!;
    }

    // data配下にlockファイルを先に作る（拒否の前後で「何も変わらない」を比べるため）。
    static void TouchLease(Layout l) { using var _ = StorageLease.Acquire(l.Data); }

    static void Reseal(string dir)
    {
        var path = Path.Combine(dir, "verified.json"); var node = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var files = new JsonArray();
        foreach (var p in Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Where(p => Path.GetRelativePath(dir, p) != "verified.json").Order(StringComparer.Ordinal))
            files.Add(new JsonObject { ["file"] = Path.GetRelativePath(dir, p), ["sha256"] = Hash(p) });
        node["files"] = files; File.WriteAllText(path, node.ToJsonString());
    }

    static void EditMarker(string dir, Action<JsonObject> edit)
    {
        var path = Path.Combine(dir, "verified.json"); var node = JsonNode.Parse(File.ReadAllText(path))!.AsObject(); edit(node); File.WriteAllText(path, node.ToJsonString());
    }

    static async Task AddUser(Layout l, string id)
    {
        var services = new ServiceCollection(); services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(l.Db)));
        services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = services.BuildServiceProvider(); await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.Users.Add(new() { Id = id, UserName = id + "@example.invalid", Email = id + "@example.invalid", EmailConfirmed = true, SecurityStamp = id + "-stamp", DisplayName = "合成" + id, Enabled = true });
        await db.SaveChangesAsync();
    }

    // バックアップ時点の行の指紋。復元で意図して変わる列・表（SecurityStamp・ConcurrencyStamp・Audits・配信の状態）は除く。
    static string Fingerprint(string db, params string[] skipTables)
    {
        using var c = new SqliteConnection(ProductStorage.ConnectionString(db, SqliteOpenMode.ReadOnly)); c.Open();
        var tables = new List<string>();
        using (var cmd = c.CreateCommand()) { cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name"; using var r = cmd.ExecuteReader(); while (r.Read()) tables.Add(r.GetString(0)); }
        var text = new System.Text.StringBuilder();
        foreach (var t in tables.Where(t => t is not ("Audits" or "DailyDigestMails") && !skipTables.Contains(t))) {
            var cols = new List<string>();
            using (var cmd = c.CreateCommand()) { cmd.CommandText = $"PRAGMA table_info(\"{t}\")"; using var r = cmd.ExecuteReader(); while (r.Read()) cols.Add(r.GetString(1)); }
            if (t == "AspNetUsers") cols.RemoveAll(x => x is "SecurityStamp" or "ConcurrencyStamp");
            var rows = new List<string>();
            using (var cmd = c.CreateCommand()) {
                cmd.CommandText = "SELECT " + string.Join(",", cols.Select(x => "\"" + x + "\"")) + $" FROM \"{t}\"";
                using var r = cmd.ExecuteReader();
                while (r.Read()) rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "∅" : r.GetValue(i) is byte[] b ? Convert.ToHexString(b) : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            }
            text.Append(t).Append(':').Append(string.Join("\n", rows.Order(StringComparer.Ordinal))).Append(';');
        }
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));
    }

    static string[] KeyNames(string keys) => Directory.GetFiles(keys).Select(Path.GetFileName).Select(n => n!).Order(StringComparer.Ordinal).ToArray();
    static string KeyTree(string keys) => string.Join("|", Directory.GetFiles(keys).Order(StringComparer.Ordinal).Select(p => Path.GetFileName(p) + ":" + Hash(p)));

    static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to, Dir700);
        foreach (var d in Directory.GetDirectories(from)) CopyDirectory(d, Path.Combine(to, Path.GetFileName(d)));
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
    }

    static void AddNewerKey(string keys)
    {
        var services = new ServiceCollection(); services.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(keys));
        using var sp = services.BuildServiceProvider(); var now = DateTimeOffset.UtcNow;
        sp.GetRequiredService<IKeyManager>().CreateNewKey(now, now.AddDays(90));
    }

    // 配信の行を含む合成データ（DailyDigestMails：未送信・送信中・送信済み）と2人の利用者。
    static async Task SeedRestoreData(Layout l)
    {
        await AddUser(l, "synthetic2");
        Exec(l.Db, "INSERT INTO DailyDigestRuns (Day, CreatedAt) VALUES ('2026-12-01', 1);");
        Exec(l.Db, "INSERT INTO DailyDigestRuns (Day, CreatedAt) VALUES ('2026-12-02', 1);");
        Exec(l.Db, "INSERT INTO DailyDigestMails (Id, Day, UserId, Due, Status, Attempts, Claim, LeaseUntil, SentAt) VALUES ('m-pending','2026-12-01','synthetic',10,'Pending',0,NULL,NULL,NULL);");
        Exec(l.Db, "INSERT INTO DailyDigestMails (Id, Day, UserId, Due, Status, Attempts, Claim, LeaseUntil, SentAt) VALUES ('m-sending','2026-12-01','synthetic2',10,'Sending',1,'claim-x',99,NULL);");
        Exec(l.Db, "INSERT INTO DailyDigestMails (Id, Day, UserId, Due, Status, Attempts, Claim, LeaseUntil, SentAt) VALUES ('m-sent','2026-12-02','synthetic',10,'Sent',1,NULL,NULL,5);");
    }

    static async Task RestoreAsync()
    {
        await RestUsageAndConfig();
        await RestList();
        await RestCheck();
        await RestConfirmRefusals();
        await RestConfirmSuccess();
        await RestFaultInjection();
        await RestDrill();
        await RestAdjustTables();
        await RestServiceRestore();
    }

    // 引数・設定・権限：誤った引数は何も変えず拒否する。--confirm が無ければ何も書き換えない。
    static async Task RestUsageAndConfig()
    {
        var l = await NewAsync("rest-usage"); var good = await MakeBackup(l, BackupKind.Manual, RestBase); TouchLease(l);
        var before = State(l);
        foreach (var args in new string[][] { [], ["--confirm"], ["--check"], ["--list", "--confirm", good], ["--list", "extra"], ["--confirm", "--check"], ["--check", "--confirm", good], ["--check", good, "--check"], ["--name", good], ["--confirm", good, "--yes"] })
            Check(Rejected(await RunOp(l, args), "usage"), "復元：引数の誤りは usage で拒否 [" + string.Join(" ", args).Replace(good, "<name>") + "]");
        foreach (var bad in new[] { "../" + good, "startup-20260101T0000000000001-" + new string('0', 32), "auto-x", good + "/", "AUTO-" + good, "", " " + good, good + "\n", Sentinel })
            foreach (var mode in new[] { "--check", "--confirm" })
                Check(Rejected(await RunOp(l, [mode, bad]), "invalid-name"), "復元：不正な名前は invalid-name（名前を出力に反映しない）");
        Check(State(l) == before, "復元：拒否では何も書き換えない");
        var noBackup = await RunOp(l, ["--list"], env: EnvMap(l, withBackup: false));
        Check(Rejected(noBackup, "backup-not-configured"), "復元：SEM_BACKUP_DIRECTORY未設定は拒否");
        var demo = await RunOp(l, ["--list"], env: new() { ["SEM_BACKUP_DIRECTORY"] = l.Bk }); Check(Rejected(demo, "configuration"), "復元：demoに保存先だけがあれば混在として拒否");
        var plainDemo = await RunOp(l, ["--list"], env: new()); Check(Rejected(plainDemo, "demo"), "復元：demo配置では動かない");
        foreach (var args in new string[][] { ["--list"], ["--check", good], ["--confirm", good] })
            Check(Rejected(await RunOp(l, args, new RestoreBackupHooks(TreatAsRoot: true)), "root-not-allowed"), "復元：root実行は拒否 " + args[0]);
        File.SetUnixFileMode(l.Bk, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite);
        foreach (var args in new string[][] { ["--list"], ["--check", good], ["--confirm", good] })
            Check(Rejected(await RunOp(l, args), "unsafe-permissions"), "復元：他者が書ける保存先は拒否 " + args[0]);
        File.SetUnixFileMode(l.Bk, Dir700);
        var link = Path.Combine(l.Dir, "bk-link"); Directory.CreateSymbolicLink(link, l.Bk);
        Check(Rejected(await RunOp(l, ["--list"], env: EnvMap(l, backupDir: link)), "symlink"), "復元：リンクの保存先は拒否");
        var missing = Path.Combine(l.Dir, "no-such-bk");
        Check(Rejected(await RunOp(l, ["--list"], env: EnvMap(l, backupDir: missing)), "backup-directory-missing"), "復元：保存先が無ければ拒否");
        Check(State(l) == before, "復元：設定・権限の拒否でも何も書き換えない");
    }

    static async Task RestList()
    {
        var l = await NewAsync("rest-list"); TouchLease(l);
        var empty = await RunOp(l, ["--list"]);
        Check(empty.Code == 0 && empty.Out.Trim() == "SEM_HOST_OPERATOR_OK command=restore-backup mode=list result=listed count=0 unverified=0" && empty.Err.Length == 0, "復元：空の保存先の一覧");
        var old = await MakeBackup(l, BackupKind.Auto, RestBase);
        var man = await MakeBackup(l, BackupKind.Manual, RestBase.AddHours(5));
        var pre = (await l.Runner(RestBase.AddHours(9)).CreatePreRestoreAsync(l.Bk, CancellationToken.None)).Name!;
        var remnant = await MakeBackup(l, BackupKind.Manual, RestBase.AddHours(11)); File.Delete(Path.Combine(l.Bk, remnant, "verified.json"));
        var mismatch = await MakeBackup(l, BackupKind.Manual, RestBase.AddHours(7)); EditMarker(Path.Combine(l.Bk, mismatch), n => n["migrations"] = new JsonArray("0_Other"));
        var unreadable = await MakeBackup(l, BackupKind.Manual, RestBase.AddHours(6)); EditMarker(Path.Combine(l.Bk, unreadable), n => n.Remove("migrations"));
        Directory.CreateDirectory(Path.Combine(l.Bk, "random-dir"), Dir700); File.WriteAllText(Path.Combine(l.Bk, "note.txt"), "n");
        var target = Path.Combine(l.Dir, "link-target"); CopyDirectory(Path.Combine(l.Bk, man), target);
        Directory.CreateSymbolicLink(Path.Combine(l.Bk, BackupNames.Create(BackupKind.Manual, RestBase.AddHours(20))), target);
        File.WriteAllText(Path.Combine(l.Bk, BackupNames.Create(BackupKind.Manual, RestBase.AddHours(21))), "file-with-backup-name");
        var before = State(l);
        using (StorageLease.Acquire(l.Data)) { // アプリ稼働中（lease保持）でも一覧は出せる
            var list = await RunOp(l, ["--list"]);
            var lines = list.Out.Trim().Split('\n');
            Check(list.Code == 0 && list.Err.Length == 0 && lines[0] == "SEM_HOST_OPERATOR_OK command=restore-backup mode=list result=listed count=5 unverified=1", "復元：一覧の件数（検証済み5・残骸1。リンク・通常ファイル・形式外は載せない）");
            Check(lines.Skip(1).Select(x => Regex.Match(x, @"^SEM_RESTORE_BACKUP_ITEM name=(\S+) kind=(\S+) created=(\S+) migrations=(\S+)$")).All(m => m.Success) && lines.Length == 6, "復元：一覧の各行は固定語・名前・種別・日時・migration可否だけ");
            var names = lines.Skip(1).Select(x => x.Split(' ')[1][5..]).ToArray();
            Check(names.SequenceEqual([pre, mismatch, unreadable, man, old]), "復元：新しい順（復元前の退避も載る）");
            Check(lines[1].Contains("kind=pre-restore") && lines[2].EndsWith("migrations=mismatch") && lines[3].EndsWith("migrations=unreadable") && lines[4].Contains("kind=manual") && lines[4].EndsWith("migrations=match") && lines[5].Contains("kind=auto") && lines[5].EndsWith("migrations=match"), "復元：種別と migration の一致可否");
            Check(lines[5].Contains("created=2026-12-05T03:30:00Z"), "復元：作成時刻はUTC");
            Check(!list.Out.Contains(remnant) && !list.Out.Contains("random-dir") && !list.Out.Contains("note.txt"), "復元：残骸・形式外は載せない");
        }
        Check(State(l) == before, "復元：--list は何も書き換えない");
    }

    static async Task RestCheck()
    {
        var l = await NewAsync("rest-check"); TouchLease(l);
        var good = await MakeBackup(l, BackupKind.Manual, RestBase);
        var dbBefore = Hash(l.Db); var before = State(l);
        using (StorageLease.Acquire(l.Data)) { // 稼働中でも検査できる（書き換えない）
            var ok = await RunOp(l, ["--check", good]);
            Check(ok.Code == 0 && ok.Err.Length == 0 && Regex.IsMatch(ok.Out, "^SEM_HOST_OPERATOR_OK command=restore-backup mode=check result=restorable name=" + good + @" kind=manual migrations=\d+ files=2\r?\n$"), "復元：--check 成功（固定語・名前・件数）");
        }
        Check(State(l) == before && Hash(l.Db) == dbBefore, "復元：--check は保存先・今のDB・鍵に何も書かない");
        Check(Rejected(await RunOp(l, ["--check", BackupNames.Create(BackupKind.Manual, RestBase.AddDays(1))]), "not-found"), "復元：存在しない名前は not-found");

        var tick = 0;
        async Task Rejects(string label, string reason, Action<string>? tamper = null, string? useName = null)
        {
            var name = useName ?? await MakeBackup(l, BackupKind.Manual, RestBase.AddMinutes(++tick));
            if (tamper is not null) tamper(Path.Combine(l.Bk, name));
            var s = State(l);
            Check(Rejected(await RunOp(l, ["--check", name]), reason), "復元：--check 拒否 " + label + " → " + reason);
            Check(State(l) == s, "復元：--check の拒否でも何も書き換えない " + label);
        }
        await Rejects("verified.jsonなし（残骸）", "not-verified", d => File.Delete(Path.Combine(d, "verified.json")));
        await Rejects("verified.jsonが壊れている", "not-verified", d => File.WriteAllText(Path.Combine(d, "verified.json"), "{not json"));
        await Rejects("filesなし", "not-verified", d => File.WriteAllText(Path.Combine(d, "verified.json"), "{\"schema\":1}"));
        await Rejects("migrationsなし", "invalid-manifest", d => EditMarker(d, n => n.Remove("migrations")));
        await Rejects("manifestが上位を指す", "invalid-manifest", d => EditMarker(d, n => n["files"]!.AsArray().Add(new JsonObject { ["file"] = "../database.sqlite", ["sha256"] = new string('0', 64) })));
        await Rejects("manifestのsha256が不正", "invalid-manifest", d => EditMarker(d, n => n["files"]![0]!["sha256"] = "XYZ"));
        await Rejects("manifestの重複", "invalid-manifest", d => EditMarker(d, n => n["files"]!.AsArray().Add(n["files"]![0]!.DeepClone())));
        await Rejects("DBが改ざんされた", "checksum-mismatch", d => File.AppendAllText(Path.Combine(d, "database.sqlite"), "x"));
        await Rejects("鍵が改ざんされた", "checksum-mismatch", d => File.AppendAllText(Directory.GetFiles(Path.Combine(d, "keys")).First(), " "));
        await Rejects("余分なファイル", "file-set-mismatch", d => File.WriteAllText(Path.Combine(d, "extra.txt"), "e"));
        await Rejects("余分なディレクトリ", "file-set-mismatch", d => Directory.CreateDirectory(Path.Combine(d, "extra-dir")));
        await Rejects("鍵ファイルの欠落", "file-set-mismatch", d => File.Delete(Directory.GetFiles(Path.Combine(d, "keys")).First()));
        await Rejects("-journalの残り", "file-set-mismatch", d => File.WriteAllText(Path.Combine(d, "database.sqlite-journal"), ""));
        await Rejects("内部にリンク", "link-detected", d => File.CreateSymbolicLink(Path.Combine(d, "keys", "link.xml"), Path.Combine(d, "database.sqlite")));
        {   // 名前そのものがリンク
            var real = await MakeBackup(l, BackupKind.Manual, RestBase.AddDays(2)); var alias = BackupNames.Create(BackupKind.Manual, RestBase.AddDays(3));
            Directory.CreateSymbolicLink(Path.Combine(l.Bk, alias), Path.Combine(l.Bk, real));
            Check(Rejected(await RunOp(l, ["--check", alias]), "link-detected"), "復元：名前がリンクなら拒否");
            Directory.Delete(Path.Combine(l.Bk, alias)); // 保持で実体が消えても宙に浮かないよう、検査の後で外す
        }
        await Rejects("DBが壊れている（整合）", "integrity-failed", d => { File.WriteAllText(Path.Combine(d, "database.sqlite"), new string('x', 4096)); Reseal(d); });
        await Rejects("外部キー違反", "integrity-failed", d => { Exec(Path.Combine(d, "database.sqlite"), "INSERT INTO DailyDigestMails (Id, Day, UserId, Due, Status, Attempts) VALUES ('x','2000-01-01','nouser',1,'Pending',0);", foreignKeys: false); Reseal(d); });
        await Rejects("記録されたmigrationが違う", "migration-mismatch", d => EditMarker(d, n => n["migrations"] = new JsonArray("0_Other")));
        await Rejects("DBのmigration履歴が未知（新しいイメージで作られた）", "migration-mismatch", d => { Exec(Path.Combine(d, "database.sqlite"), "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('99999999999999_Future','10.0.0');"); Reseal(d); });
        await Rejects("鍵にkey要素がない", "key-ring-invalid", d => { File.WriteAllText(Directory.GetFiles(Path.Combine(d, "keys")).First(), "<notkey/>"); Reseal(d); });
        await Rejects("鍵のdescriptorがない", "key-ring-invalid", d => { File.WriteAllText(Directory.GetFiles(Path.Combine(d, "keys")).First(), "<key id='11111111-1111-1111-1111-111111111111' version='1'><creationDate>2026-01-01T00:00:00Z</creationDate><activationDate>2026-01-01T00:00:00Z</activationDate><expirationDate>2027-01-01T00:00:00Z</expirationDate></key>"); Reseal(d); });
        await Rejects("鍵のXMLが壊れている", "key-ring-invalid", d => { File.WriteAllText(Directory.GetFiles(Path.Combine(d, "keys")).First(), "<key"); Reseal(d); });
        Check(Hash(l.Db) == dbBefore, "復元：どの --check も今のDBを変えない");
    }

    static async Task RestConfirmRefusals()
    {
        var l = await NewAsync("rest-refuse"); TouchLease(l);
        var good = await MakeBackup(l, BackupKind.Manual, RestBase);
        Exec(l.Db, "UPDATE AspNetUsers SET DisplayName='変更後';");
        var dbHash = Hash(l.Db); var keysTree = KeyTree(l.Keys); var before = State(l);
        void Unchanged(string label) { Check(State(l) == before && Hash(l.Db) == dbHash && KeyTree(l.Keys) == keysTree, "復元：" + label + "は何も変えない"); Check(!Directory.GetFileSystemEntries(l.Data, ".sem-restore-*").Any() && !Directory.GetDirectories(l.Bk, "pre-restore-*").Any(), "復元：" + label + "は作業領域・退避を作らない"); }
        using (StorageLease.Acquire(l.Data))
            Check(Rejected(await RunOp(l, ["--confirm", good]), "storage-not-ready"), "復元：アプリ稼働中（runtime lock保持）は拒否");
        Unchanged("稼働中の拒否");
        using (StorageLease.Acquire(l.Data)) { } // 拒否の後もlockは解放されている
        using (var other = new FileStream(Path.Combine(l.Bk, BackupRunner.LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Check(Rejected(await RunOp(l, ["--confirm", good]), "busy"), "復元：backup.lock を他が保持していれば拒否");
        using (StorageLease.Acquire(l.Data)) { }
        Unchanged("backup.lock保持中の拒否");
        var remnant = await MakeBackup(l, BackupKind.Manual, RestBase.AddHours(1)); File.Delete(Path.Combine(l.Bk, remnant, "verified.json")); before = State(l);
        Check(Rejected(await RunOp(l, ["--confirm", remnant]), "not-verified"), "復元：検証済みでないコピーは復元しない");
        var bad = await MakeBackup(l, BackupKind.Manual, RestBase.AddHours(2)); EditMarker(Path.Combine(l.Bk, bad), n => n["migrations"] = new JsonArray("0_Other")); before = State(l);
        Check(Rejected(await RunOp(l, ["--confirm", bad]), "migration-mismatch"), "復元：migration不一致は復元しない（今のイメージで開けない）");
        Unchanged("検査の拒否");
        File.CreateSymbolicLink(l.Db + "-wal", l.Db); before = State(l);
        Check(Rejected(await RunOp(l, ["--confirm", good]), "symlink"), "復元：今のDBの付随ファイルがリンクなら拒否"); File.Delete(l.Db + "-wal");
        Directory.CreateDirectory(Path.Combine(l.Data, ".sem-restore-leftover"), Dir700); before = State(l);
        Check(Rejected(await RunOp(l, ["--confirm", good]), "staging-present"), "復元：前回の作業領域が残っていれば拒否（人が確認する）"); Directory.Delete(Path.Combine(l.Data, ".sem-restore-leftover"));
        // 復元前の退避が3件たまっていれば拒否（自動では消さない）。
        for (int i = 0; i < BackupRunner.PreRestoreLimit; i++) Check((await l.Runner(RestBase.AddDays(3 + i)).CreatePreRestoreAsync(l.Bk, CancellationToken.None)).Succeeded, "復元：退避の作成 " + i);
        var preCount = Directory.GetDirectories(l.Bk, "pre-restore-*").Length; before = State(l);
        Check(Rejected(await RunOp(l, ["--confirm", good]), "pre-restore-limit"), "復元：退避が上限なら拒否");
        Check(Directory.GetDirectories(l.Bk, "pre-restore-*").Length == preCount && Hash(l.Db) == dbHash && KeyTree(l.Keys) == keysTree, "復元：退避の上限では何も増やさず・置き換えない");
        Check(RetStatus(l).GetProperty("lastRestore").GetProperty("result").GetString() == "refused", "復元：拒否も状態ファイルに残す");
        // 今のDBが無い配置（新規）は復元しない。
        File.Delete(l.Db);
        foreach (var d in Directory.GetDirectories(l.Bk, "pre-restore-*")) Directory.Delete(d, true);
        Check(Rejected(await RunOp(l, ["--confirm", good]), "target-not-ready"), "復元：今のDBが無い配置は拒否（先に init-storage）");
    }

    static async Task RestConfirmSuccess()
    {
        foreach (var wal in new[] { false, true }) {
            var l = await NewAsync("rest-ok" + (wal ? "-wal" : ""), wal); await SeedRestoreData(l); TouchLease(l);
            var backupAt = RestBase.AddHours(1);
            var name = await MakeBackup(l, BackupKind.Manual, backupAt);
            var other = await MakeBackup(l, BackupKind.Auto, backupAt.AddHours(1));
            var fingerprint = Fingerprint(l.Db); var keysAtBackup = KeyTree(l.Keys); var users = Scalar(l.Db, "SELECT count(*) FROM AspNetUsers");
            var sourceTree = Tree(Path.Combine(l.Bk, name));
            // バックアップ後の変更：表示名・鍵・利用者の安全情報・配信。
            Exec(l.Db, "UPDATE AspNetUsers SET DisplayName='変更後', SecurityStamp='after-stamp'; DELETE FROM DailyDigestMails WHERE Id='m-sent';");
            AddNewerKey(l.Keys); var keysAfter = KeyTree(l.Keys);
            Check(keysAfter != keysAtBackup && KeyNames(l.Keys).Length == KeyNames(Path.Combine(l.Bk, name, "keys")).Length + 1, "復元：前提（バックアップ後に鍵が増えた）");
            File.WriteAllText(l.Db + "-journal", ""); // 空のjournalの残りも退避される
            var mutatedFingerprint = Fingerprint(l.Db);
            var at = new DateTimeOffset(2026, 12, 8, 1, 2, 3, TimeSpan.Zero);
            var op = await RunOp(l, ["--confirm", name], clock: new FixedClock(at));
            var m = Regex.Match(op.Out, @"^SEM_HOST_OPERATOR_OK command=restore-backup mode=confirm result=restored name=(\S+) preRestore=(\S+) snapshot=(startup-\S+) sessions=revoked users=(\d+) deliveries=suppressed count=(\d+)\r?\nSEM_HOST_OPERATOR_NOTICE command=restore-backup reverted=revoked-sessions,permissions,passkeys,invitations,backup-schedule next=review\r?\n$");
            Check(op.Code == 0 && op.Err.Length == 0 && m.Success && m.Groups[1].Value == name && BackupNames.PreRestore.IsMatch(m.Groups[2].Value) && m.Groups[4].Value == users.ToString() && m.Groups[5].Value == "2", "復元：成功の出力（固定語・名前・件数・確認事項）");
            var pre = m.Groups[2].Value;
            Check(Fingerprint(l.Db) == fingerprint && Fingerprint(l.Db) != mutatedFingerprint, "復元：バックアップ時点の行の指紋に戻る（バックアップ以降の変更は消える）");
            Check(Text(l.Db, "SELECT DisplayName FROM AspNetUsers WHERE Id='synthetic'") == "合成人物", "復元：表示名がバックアップ時点");
            Check(KeyTree(l.Keys) == keysAtBackup && !File.Exists(l.Db + "-journal") && !File.Exists(l.Db + "-wal") && !File.Exists(l.Db + "-shm"), "復元：鍵はバックアップのものだけ（新しい鍵は外れる）・付随ファイルなし");
            Check(Scalar(l.Db, "SELECT count(*) FROM AspNetUsers WHERE SecurityStamp IN ('synthetic-stamp','synthetic2-stamp','after-stamp')") == 0 &&
                  Scalar(l.Db, "SELECT count(DISTINCT SecurityStamp) FROM AspNetUsers") == users && Scalar(l.Db, "SELECT count(*) FROM AspNetUsers WHERE length(SecurityStamp)<>32") == 0, "復元：全利用者のSecurityStampを更新（既存ログインの失効）");
            Check(Text(l.Db, "SELECT Status FROM DailyDigestMails WHERE Id='m-pending'") == "Cancelled" && Text(l.Db, "SELECT Status FROM DailyDigestMails WHERE Id='m-sending'") == "Cancelled" &&
                  Scalar(l.Db, "SELECT count(*) FROM DailyDigestMails WHERE Claim IS NOT NULL OR LeaseUntil IS NOT NULL") == 0 && Text(l.Db, "SELECT Status FROM DailyDigestMails WHERE Id='m-sent'") == "Sent", "復元：未送信・送信中の配信は止め、送信済みはそのまま");
            Check(Scalar(l.Db, "SELECT count(*) FROM Audits WHERE Action='BackupRestored'") == 1 && Text(l.Db, "SELECT ActorId FROM Audits WHERE Action='BackupRestored'") == "host-operator" &&
                  Text(l.Db, "SELECT EntityId FROM Audits WHERE Action='BackupRestored'") == name && Text(l.Db, "SELECT Detail FROM Audits WHERE Action='BackupRestored'") == "source=" + name + " pre=" + pre &&
                  Scalar(l.Db, "SELECT At FROM Audits WHERE Action='BackupRestored'") == at.ToUnixTimeSeconds(), "復元：監査 BackupRestored（運用者ID・復元元・退避の名前）");
            Check(Tree(Path.Combine(l.Bk, name)) == sourceTree && BackupRetention.IsVerified(Path.Combine(l.Bk, name)) && BackupRetention.IsVerified(Path.Combine(l.Bk, other)), "復元：復元元のコピーは書き換えない");
            Check(BackupRetention.IsVerified(Path.Combine(l.Bk, pre)) && Text(Path.Combine(l.Bk, pre, "database.sqlite"), "SELECT DisplayName FROM AspNetUsers WHERE Id='synthetic'") == "変更後" &&
                  KeyTree(Path.Combine(l.Bk, pre, "keys")) == keysAfter, "復元：復元前の今のDB＋鍵の検証済みコピー（pre-restore）が残る");
            using (var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(l.Bk, pre, "verified.json")))) Check(doc.RootElement.GetProperty("kind").GetString() == "pre-restore", "復元：退避の種別は pre-restore");
            Check(!Directory.GetFileSystemEntries(l.Data, ".sem-restore-*").Any() && Private(l.Db) && Directory.GetFiles(l.Keys).All(Private), "復元：作業領域は残らず、配置したDB・鍵は所有者のみ");
            Check(Directory.GetDirectories(l.Startup, "startup-*").Any(BackupRetention.IsVerified), "復元：製品と同じ起動時検証（起動時保全の作成）を通った");
            var status = RetStatus(l); var lr = status.GetProperty("lastRestore");
            Check(lr.GetProperty("result").GetString() == "ok" && lr.GetProperty("source").GetString() == name && lr.GetProperty("preRestore").GetString() == pre && lr.GetProperty("scheduleRestoredFromBackup").GetBoolean() &&
                  status.GetProperty("lastManual").GetProperty("name").GetString() == name, "復元：結果をDBの外（状態ファイル）にも記録し、既存の記録を残す");
            Check(NoLeak(l, File.ReadAllText(Path.Combine(l.Bk, BackupRunner.StatusFileName))), "復元：状態ファイルにパス・秘密なし");
            using (StorageLease.Acquire(l.Data)) { }
            using (var bk = new FileStream(Path.Combine(l.Bk, BackupRunner.LockFileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            // 復元後は runtime lock も backup.lock も解放されている（上の2行が取れた）。
            var next = await l.Runner(at.AddHours(1)).RunAsync(BackupKind.Manual);
            Check(next.Succeeded && RetStatus(l).TryGetProperty("lastRestore", out _), "復元：その後のバックアップでも復元の記録は消えない");
            Check(Scalar(Path.Combine(l.Bk, next.Name!, "database.sqlite"), "SELECT count(*) FROM Audits WHERE Action='BackupRestored'") == 1, "復元：復元後の新しいバックアップに監査が入る");

            // 復元前の退避から戻す（取り消し）：もう一度同じ手順で、バックアップ以降の変更のある状態へ。
            var beforeUndo = Directory.GetDirectories(l.Bk, "pre-restore-*").Length;
            var undo = await RunOp(l, ["--confirm", pre], clock: new FixedClock(at.AddHours(2)));
            Check(undo.Code == 0 && Text(l.Db, "SELECT DisplayName FROM AspNetUsers WHERE Id='synthetic'") == "変更後" && KeyTree(l.Keys) == keysAfter && Directory.GetDirectories(l.Bk, "pre-restore-*").Length == beforeUndo + 1, "復元：pre-restore からも戻せる（さらに退避を1件作る）");
        }
    }

    static async Task RestFaultInjection()
    {
        // 置換の各段階で失敗しても、退避から巻き戻して元のDB・鍵に戻る。
        var l = await NewAsync("rest-fault"); await SeedRestoreData(l); TouchLease(l);
        var name = await MakeBackup(l, BackupKind.Manual, RestBase);
        Exec(l.Db, "UPDATE AspNetUsers SET DisplayName='変更後';"); AddNewerKey(l.Keys);
        File.WriteAllText(l.Db + "-journal", "");
        var dbHash = Hash(l.Db); var keysTree = KeyTree(l.Keys); var dataTree = Tree(l.Data); var sourceTree = Tree(Path.Combine(l.Bk, name));
        foreach (RestoreStage stage in Enum.GetValues<RestoreStage>()) {
            var hooks = new RestoreBackupHooks(s => s == stage ? throw new IOException("injected " + Sentinel) : Task.CompletedTask, false);
            var op = await RunOp(l, ["--confirm", name], hooks);
            Check(op.Code == 1 && op.Out.Length == 0 && Regex.IsMatch(op.Err, @"^SEM_HOST_OPERATOR_FAILED command=restore-backup stage=[a-z-]+ rollback=complete preRestore=pre-restore-\S+\r?\n$"), "復元：失敗注入 " + stage + " は rollback=complete で終わる");
            Check(Hash(l.Db) == dbHash && KeyTree(l.Keys) == keysTree && Tree(l.Data) == dataTree && File.Exists(l.Db + "-journal"), "復元：失敗注入 " + stage + " の後は元のDB・鍵・付随ファイルに戻る");
            Check(Tree(Path.Combine(l.Bk, name)) == sourceTree && !Directory.GetFileSystemEntries(l.Data, ".sem-restore-*").Any(), "復元：失敗注入 " + stage + " でも復元元は不変で作業領域は残らない");
            Check(RetStatus(l).GetProperty("lastRestore").GetProperty("result").GetString() == "rolled-back", "復元：失敗は状態ファイルに rolled-back");
            using (StorageLease.Acquire(l.Data)) { }
            foreach (var d in Directory.GetDirectories(l.Bk, "pre-restore-*")) Directory.Delete(d, true); // 退避の上限（3件）に当たらないよう、検査側で片付ける
        }
        // 配置後のOpenAsyncが失敗する（起動時保全の上限）場合も巻き戻る。
        for (int i = 0; i < 32; i++) Directory.CreateDirectory(Path.Combine(l.Startup, "startup-synthetic-" + i));
        var startupBefore = Tree(l.Startup); dataTree = Tree(l.Data);
        var post = await RunOp(l, ["--confirm", name]);
        Check(post.Code == 1 && post.Err.Contains("stage=post-verify rollback=complete") && Hash(l.Db) == dbHash && KeyTree(l.Keys) == keysTree && Tree(l.Startup) == startupBefore && Tree(l.Data) == dataTree, "復元：起動時検証の失敗も退避から巻き戻す");
        foreach (var d in Directory.GetDirectories(l.Startup)) Directory.Delete(d, true);
        foreach (var d in Directory.GetDirectories(l.Bk, "pre-restore-*")) Directory.Delete(d, true);

        // 巻き戻しに失敗する場合（退避した旧DBが作業領域から消えた）：rollback=incomplete・退避と作業領域の名前だけを出し、残りは触らない。
        var (l2, name2) = await FaultLayout("rest-fault2");
        var hookIncomplete = new RestoreBackupHooks(s => {
            if (s != RestoreStage.AfterDbPlaced) return Task.CompletedTask;
            foreach (var f in Directory.GetFiles(Directory.GetFileSystemEntries(l2.Data, ".sem-restore-*").Single(), "*", SearchOption.AllDirectories).Where(f => f.Contains("/old/"))) File.Delete(f);
            throw new IOException("injected");
        }, false);
        var incomplete = await RunOp(l2, ["--confirm", name2], hookIncomplete);
        Check(incomplete.Code == 1 && Regex.IsMatch(incomplete.Err, @"^SEM_HOST_OPERATOR_FAILED command=restore-backup stage=place rollback=incomplete preRestore=pre-restore-\S+ work=\.sem-restore-[0-9a-f]{32}\r?\n$"), "復元：巻き戻せなければ rollback=incomplete（退避と作業領域の名前だけを出す）");
        Check(RetStatus(l2).GetProperty("lastRestore").GetProperty("result").GetString() == "rollback-failed" && Directory.GetDirectories(l2.Bk, "pre-restore-*").Length == 1 && BackupRetention.IsVerified(Directory.GetDirectories(l2.Bk, "pre-restore-*").Single()), "復元：rollback-failed を記録し、検証済みの退避は残す");
        Check(Rejected(await RunOp(l2, ["--confirm", name2]), "staging-present"), "復元：巻き戻せなかった後は、人が確認するまで次の復元を拒否");
        Check(BackupRestorer.Blocked(new BackupSettings(l2.Bk)) && File.Exists(Path.Combine(l2.Bk, BackupRestorer.BlockFileName)), "復元：巻き戻せなかったときは通常起動を止める印（restore-blocked）を残す");

        // 巻き戻しにlease（runtime lock）が要る：確定前にアプリが起動していれば、何も触らない。
        var (l3, name3) = await FaultLayout("rest-fault3");
        StorageLease? taken = null;
        var hookBusy = new RestoreBackupHooks(s => { if (s == RestoreStage.BeforePostVerify) { taken = StorageLease.Acquire(l3.Data); throw new IOException("injected"); } return Task.CompletedTask; }, false);
        var busy = await RunOp(l3, ["--confirm", name3], hookBusy);
        Check(busy.Code == 1 && busy.Err.Contains("rollback=incomplete") && taken is not null, "復元：確定前の失敗後にlockが取れなければ巻き戻さず rollback=incomplete");
        taken?.Dispose();
        Check(BackupRestorer.Blocked(new BackupSettings(l3.Bk)), "復元：lockが取れず巻き戻せなかったときも印を残す（何も触らず、通常起動もしない）");

        // 印は、復元が成功すると外れる（運用者が復旧前の退避から戻した場合）。印だけでは新しい復元を妨げない。
        var (l4, name4) = await FaultLayout("rest-block-clear");
        File.WriteAllText(Path.Combine(l4.Bk, BackupRestorer.BlockFileName), "rollback-failed\n");
        Check(BackupRestorer.Blocked(new BackupSettings(l4.Bk)), "復元：印があれば起動を止める判定になる");
        var okRun = await RunOp(l4, ["--confirm", name4]);
        Check(okRun.Code == 0 && !BackupRestorer.Blocked(new BackupSettings(l4.Bk)), "復元：成功すると印が外れる");
    }

    // 失敗注入用の配置：バックアップを取った後でDB・鍵を変える。
    static async Task<(Layout L, string Name)> FaultLayout(string tag)
    {
        var l = await NewAsync(tag); await SeedRestoreData(l); TouchLease(l);
        var name = await MakeBackup(l, BackupKind.Manual, RestBase);
        Exec(l.Db, "UPDATE AspNetUsers SET DisplayName='変更後';"); AddNewerKey(l.Keys);
        return (l, name);
    }

    // restore drill：検証済みコピーを別の配置（隔離した一時領域）へ復元し、整合・鍵・起動時検証を確かめる（設計11.2）。
    static async Task RestDrill()
    {
        var a = await NewAsync("rest-drill-a"); await SeedRestoreData(a);
        var source = await MakeBackup(a, BackupKind.Auto, RestBase);
        var expected = Fingerprint(a.Db);
        var services = new ServiceCollection(); services.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(a.Keys));
        string protectedValue; using (var sp = services.BuildServiceProvider()) protectedValue = sp.GetRequiredService<IDataProtectionProvider>().CreateProtector("drill").Protect("synthetic-drill");
        var b = await NewAsync("rest-drill-b"); TouchLease(b);
        Exec(b.Db, "UPDATE AspNetUsers SET DisplayName='別の配置';"); AddNewerKey(b.Keys);
        Check(Fingerprint(b.Db) != expected, "drill：前提（別の配置は内容が違う）");
        CopyDirectory(Path.Combine(a.Bk, source), Path.Combine(b.Bk, source)); // 保存先から隔離した配置へ持ち込む
        var chk = await RunOp(b, ["--check", source]); Check(chk.Code == 0, "drill：隔離した配置で --check");
        var conf = await RunOp(b, ["--confirm", source]); Check(conf.Code == 0 && conf.Err.Length == 0, "drill：隔離した配置へ --confirm");
        Check(Fingerprint(b.Db) == expected, "drill：表ごとの行の指紋が元のバックアップと一致");
        var rings = new ServiceCollection(); rings.AddDataProtection().SetApplicationName(AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(b.Keys)).DisableAutomaticKeyGeneration();
        using (var sp = rings.BuildServiceProvider()) Check(sp.GetRequiredService<IDataProtectionProvider>().CreateProtector("drill").Unprotect(protectedValue) == "synthetic-drill", "drill：復元した鍵で既存の保護値を読める");
        using (await ProductStorage.OpenAsync(b.Product)) Check(true, "drill：復元後に製品と同じ ProductStorage.OpenAsync が通る");
        Check(Scalar(b.Db, "SELECT count(*) FROM AspNetUsers WHERE SecurityStamp LIKE '%-stamp'") == 0, "drill：全セッションが失効している");
        Check(Scalar(b.Db, "SELECT count(*) FROM DailyDigestMails WHERE Status IN ('Pending','Sending')") == 0, "drill：未送信の配信は送られない状態");
        Check(Fingerprint(a.Db) == expected, "drill：元の配置は書き換わらない");
    }

    // 配信の抑止：DailyDigestMails 以外の7表（BusinessNotifications・RegistrationMailItems・EventPushDeliveries・EventMailDeliveries・EventRollbackMails・ManualNotificationMailDeliveries・ManualNotificationPushDeliveries）も、実スキーマの制約を満たして止まる。
    static async Task RestAdjustTables()
    {
        var l = await NewAsync("rest-adjust"); var scratch = Path.Combine(l.Dir, "scratch.sqlite"); File.Copy(l.Db, scratch);
        var sql = new[] {
            "INSERT INTO BusinessNotifications (Id,EventId,UserId,Kind,CreatedAt,ProtectedPayload,Due,Status,Attempts,Claim,LeaseUntil,SentAt,Error) VALUES ('b1','e','synthetic','Register','x','p',1,'Pending',0,NULL,NULL,NULL,NULL),('b2','e','synthetic','Register','x','p',1,'Sending',1,'c',9,NULL,NULL),('b3','e','synthetic','Release','x','p',1,'Sent',1,NULL,NULL,5,NULL),('b4','e','synthetic','Release','x','p',1,'Failed',5,NULL,NULL,NULL,'x');",
            "INSERT INTO RegistrationMailItems (Id,EventId,UserId,Kind,OperationId,CreatedAt,ProtectedPayload,Due,Status,Attempts,Claim,LeaseUntil,SentAt,Error) VALUES ('i1','e','synthetic','SpectatorConfirmed',NULL,'x','p',1,'Pending',0,NULL,NULL,NULL,NULL),('i2','e','synthetic','SpectatorWaiting',NULL,'x','p',1,'Sending',1,'c',9,NULL,NULL),('i3','e','synthetic','SpectatorReleased',NULL,'x','p',1,'Sent',1,NULL,NULL,5,NULL),('i4','e','synthetic','ReleaseRequested',NULL,'x','p',1,'Failed',5,NULL,NULL,NULL,'x');",
            "INSERT INTO EventPushDeliveries (Id,EventId,EntryId,Kind,UserId,DeviceId,DeviceFingerprint,SourceFingerprint,RuleVersion,Due,Expires,Status,Attempts,Claim,LeaseUntil,AcceptedAt,Error) VALUES ('p1','e','n','PartStart','synthetic','d1','f','s',1,1,9,'Pending',0,NULL,NULL,NULL,NULL),('p2','e','n','PartStart','synthetic','d2','f','s',1,1,9,'Sending',1,'c',9,NULL,NULL),('p3','e','n','PartStart','synthetic','d3','f','s',1,1,9,'Accepted',1,NULL,NULL,5,NULL);",
            "INSERT INTO EventMailDeliveries (Id,EventId,EntryId,Kind,UserId,SourceFingerprint,RuleVersion,Due,Expires,Status,Attempts,Claim,LeaseUntil,SentAt,Error) VALUES ('m1','e','opening','OpeningReminder','synthetic','s',1,1,9,'Pending',0,NULL,NULL,NULL,NULL),('m2','e','prep:p','SongPreparation','synthetic','s',1,1,9,'Sending',1,'c',9,NULL,NULL),('m3','e','start:p','PartStart','synthetic','s',1,1,9,'Sent',1,NULL,NULL,5,NULL),('m4','e','opening','OpeningReminder','synthetic2','s',1,1,9,'Failed',5,NULL,NULL,NULL,'x');",
            "INSERT INTO EventRollbackMails (Id,OperationId,EventId,UserId,ChangedAt,Due,Expires,Status,Attempts,Claim,LeaseUntil,SentAt,Error) VALUES ('" + new string('5', 64) + "','erb:" + new string('1', 64) + "','e','synthetic',1,1,9,'Pending',0,NULL,NULL,NULL,NULL),('" + new string('6', 64) + "','erb:" + new string('1', 64) + "','e','synthetic2',1,1,9,'Sending',1,'c',9,NULL,NULL),('" + new string('7', 64) + "','erb:" + new string('1', 64) + "','e','synthetic3',1,1,9,'Sent',1,NULL,NULL,5,NULL),('" + new string('8', 64) + "','erb:" + new string('1', 64) + "','e','synthetic4',1,1,9,'Failed',5,NULL,NULL,NULL,'x');",
            "INSERT INTO ManualNotificationMailDeliveries (RecipientId,Due,Expires,Status,Attempts,Claim,LeaseUntil,SentAt,Error) VALUES ('" + new string('a', 64) + "',1,9,'Pending',0,NULL,NULL,NULL,NULL),('" + new string('b', 64) + "',1,9,'Sending',1,'c',9,NULL,NULL),('" + new string('c', 64) + "',1,9,'Sent',1,NULL,NULL,5,NULL),('" + new string('d', 64) + "',1,9,'Failed',5,NULL,NULL,NULL,'x');",
            "INSERT INTO ManualNotificationPushDeliveries (Id,RecipientId,DeviceId,BindingFingerprint,ExpiresAt,DueAt,State,Reason,Attempts,Claim,LeaseUntil,ProviderAcceptedAt) VALUES ('" + new string('1', 64) + "','r1','d1','" + new string('a', 64) + "',100,1,'Pending','Prepared',0,NULL,NULL,NULL),('" + new string('2', 64) + "','r1','d2','" + new string('a', 64) + "',100,1,'Claimed','Prepared',1,'c',50,NULL),('" + new string('3', 64) + "','r1','d3','" + new string('a', 64) + "',100,1,'Accepted','Prepared',1,NULL,NULL,5),('" + new string('4', 64) + "','r1','d4','" + new string('a', 64) + "',100,1,'Unknown','Prepared',1,NULL,NULL,NULL);" };
        foreach (var s in sql) Exec(scratch, s, foreignKeys: false);
        var (users, suppressed, _) = BackupRestorer.Adjust(scratch, "manual-x", "pre-restore-x", RestBase);
        SqliteConnection.ClearAllPools();
        Check(users == 1 && suppressed == 2 + 2 + 2 + 2 + 2 + 2 + 2, "復元：配信の抑止の件数（未送信・送信中だけ）");
        Check(Scalar(scratch, "SELECT count(*) FROM BusinessNotifications WHERE Status='Cancelled'") == 2 && Text(scratch, "SELECT Status FROM BusinessNotifications WHERE Id='b3'") == "Sent" && Text(scratch, "SELECT Status FROM BusinessNotifications WHERE Id='b4'") == "Failed", "復元：業務通知メールの抑止");
        Check(Scalar(scratch, "SELECT count(*) FROM RegistrationMailItems WHERE Status='Cancelled' AND Claim IS NULL AND LeaseUntil IS NULL") == 2 && Text(scratch, "SELECT Status FROM RegistrationMailItems WHERE Id='i3'") == "Sent" && Text(scratch, "SELECT Status FROM RegistrationMailItems WHERE Id='i4'") == "Failed", "復元：観覧・取り消し申請の受付メールの送信待ちの抑止");
        Check(Scalar(scratch, "SELECT count(*) FROM EventPushDeliveries WHERE Status='Cancelled' AND Claim IS NULL AND LeaseUntil IS NULL") == 2 && Text(scratch, "SELECT Status FROM EventPushDeliveries WHERE Id='p3'") == "Accepted", "復元：イベントPushの抑止");
        Check(Scalar(scratch, "SELECT count(*) FROM EventMailDeliveries WHERE Status='Cancelled' AND Claim IS NULL AND LeaseUntil IS NULL") == 2 && Text(scratch, "SELECT Status FROM EventMailDeliveries WHERE Id='m3'") == "Sent" && Text(scratch, "SELECT Status FROM EventMailDeliveries WHERE Id='m4'") == "Failed", "復元：開催・準備・開始のメールの抑止（T64-2）");
        Check(Scalar(scratch, "SELECT count(*) FROM EventRollbackMails WHERE Status='Cancelled' AND Claim IS NULL AND LeaseUntil IS NULL") == 2 && Text(scratch, "SELECT Status FROM EventRollbackMails WHERE Id='" + new string('7', 64) + "'") == "Sent" && Text(scratch, "SELECT Status FROM EventRollbackMails WHERE Id='" + new string('8', 64) + "'") == "Failed", "復元：ロールバック後の知らせのメールの抑止（T57 PR⑤。送信済み・失敗には触れない）");
        Check(Scalar(scratch, "SELECT count(*) FROM ManualNotificationMailDeliveries WHERE Status='Cancelled' AND Claim IS NULL AND LeaseUntil IS NULL") == 2 && Text(scratch, "SELECT Status FROM ManualNotificationMailDeliveries WHERE RecipientId='" + new string('c', 64) + "'") == "Sent" && Text(scratch, "SELECT Status FROM ManualNotificationMailDeliveries WHERE RecipientId='" + new string('d', 64) + "'") == "Failed", "復元：任意通知のメールの抑止（T58 PR-1。送信済み・失敗には触れない）");
        Check(Scalar(scratch, "SELECT count(*) FROM ManualNotificationPushDeliveries WHERE State='Suppressed' AND Claim IS NULL AND LeaseUntil IS NULL") == 2 && Text(scratch, "SELECT State FROM ManualNotificationPushDeliveries WHERE Id='" + new string('3', 64) + "'") == "Accepted" && Text(scratch, "SELECT State FROM ManualNotificationPushDeliveries WHERE Id='" + new string('4', 64) + "'") == "Unknown", "復元：手動通知Pushの抑止（送信済み・結果不明には触れない）");
    }
}
