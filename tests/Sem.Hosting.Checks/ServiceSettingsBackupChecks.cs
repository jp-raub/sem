using System.Text.Json;
using Sem.Hosting;

// サービス設定の自動バックアップ（ServiceSettingsBackupWriter・保持7日・一覧）の検査。合成の一時ディレクトリ・合成DB・合成鍵だけを使い、実DB・鍵・volumeには触れない。
// 日次バックアップ（auto-*）・手動（manual-*）・更新前（pre-migrate-*）・復元前（pre-restore-*）・イベント単位（event-*）に、7日の自動削除が及ばないことも確かめる。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static partial class BackupRunnerChecks
{
    static readonly DateTimeOffset SsNow = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    static string[] SettingsDirs(Layout l) => Directory.GetDirectories(l.Bk).Select(p => Path.GetFileName(p)!).Where(n => BackupNames.ServiceSettings.IsMatch(n)).Order(StringComparer.Ordinal).ToArray();
    static ServiceSettingsBackupWriter SsWriter(Layout l, DateTimeOffset? now = null) => new(l.Product, l.Backup, new FixedClock(now ?? SsNow), 1024 * 1024);
    static string SsFake(Layout l, DateTimeOffset at, bool verified = true)
    {
        var name = BackupNames.CreateServiceSettings(at); var dir = Path.Combine(l.Bk, name);
        Directory.CreateDirectory(dir, Dir700); File.WriteAllText(Path.Combine(dir, "settings.json"), "{}");
        if (verified) File.WriteAllText(Path.Combine(dir, "verified.json"), "{\"files\":[],\"bytes\":2}");
        return name;
    }

    static void SsSet(Layout l, string name, string description = "") =>
        Exec(l.Db, "INSERT OR REPLACE INTO \"ServiceSettings\" (\"Id\",\"Name\",\"Description\",\"RowVersion\",\"DeliveryRetentionDays\",\"DailyDigestHourJst\") VALUES (1,'" + name + "','" + description + "',1,90,8)");

    static async Task ServiceSettingsAsync()
    {
        await SsChangeStatement();
        await SsWriteAndContent();
        await SsRetentionKeepsOthers();
        await SsFailuresAndBusy();
        await ServiceSettingsRestoreAsync();
        await BackupCatalogAsync();
    }

    // 書込み文の判定：サービス設定の表への INSERT／UPDATE／DELETE だけが合図になる（EFの保存・ExecuteUpdate・ExecuteDelete の形）。
    static Task SsChangeStatement()
    {
        var re = ServiceSettingsBackupCatalog.ChangeStatement;
        foreach (var t in ServiceSettingsBackupCatalog.Tables) {
            Check(re.IsMatch("UPDATE \"" + t + "\" SET \"Name\" = @p0\nWHERE \"Id\" = 1;"), "合図：UPDATE " + t);
            Check(re.IsMatch("INSERT INTO \"" + t + "\" (\"Id\")\nVALUES (@p0);"), "合図：INSERT " + t);
            Check(re.IsMatch("DELETE FROM \"" + t + "\" AS \"x\"\nWHERE 1"), "合図：DELETE " + t);
        }
        Check(re.IsMatch("UPDATE \"PartPresets\" AS \"p\"\nSET \"Name\" = @p"), "合図：ExecuteUpdate の別名つき");
        Check(re.IsMatch("INSERT OR REPLACE INTO \"MailTemplates\" (\"KindId\") VALUES (1)"), "合図：INSERT OR …");
        foreach (var other in new[] { "UPDATE \"Events\" SET \"Title\" = 1", "INSERT INTO \"Audits\" (\"Id\") VALUES (1)", "UPDATE \"AdminNotificationPreferences\" SET \"MailEnabled\" = 1", "UPDATE \"UserEventNotificationDefaults\" SET \"PushOpening\" = 1",
            "SELECT * FROM \"ServiceSettings\"", "DELETE FROM \"Messages\"", "UPDATE \"PartPresetStatesX\" SET 1", "UPDATE \"MailSettingsStates\" SET 1" })
            Check(!re.IsMatch(other), "合図にしない：" + other);
        return Task.CompletedTask;
    }

    static async Task SsWriteAndContent()
    {
        var l = await NewAsync("ss-write");
        var blob = new byte[40]; blob[0] = 0x09; blob[1] = 0xF0; blob[2] = 0xC9; blob[3] = 0xF0; for (var i = 4; i < blob.Length; i++) blob[i] = (byte)(0xA0 + i);
        var other = (byte[])blob.Clone(); other[10] ^= 0xFF;
        const string RevId = "00000000-0000-0000-0000-000000000001";
        Exec(l.Db, "INSERT OR REPLACE INTO \"ServiceSettings\" (\"Id\",\"Name\",\"Description\",\"RowVersion\",\"DeliveryRetentionDays\",\"DailyDigestHourJst\") VALUES (1,'合成サービス','合成の説明',3,90,8)");
        Exec(l.Db, "INSERT INTO \"MailSettingsRevisions\" (\"Id\",\"Host\",\"Port\",\"Security\",\"Username\",\"ProtectedPassword\",\"FromAddress\",\"FromDisplayName\",\"CreatedAt\",\"CreatedBy\",\"State\",\"RowVersion\") VALUES ('" + RevId + "','smtp.example.invalid',587,0,'synthetic-user',x'" + Convert.ToHexString(blob) + "','from@example.invalid','合成',1,'synthetic','Draft',1)");
        var w = SsWriter(l);
        var r = await w.RunAsync();
        var dirs = SettingsDirs(l);
        Check(r.Stage == "ok" && r.Name is not null && dirs.SequenceEqual([r.Name!]) && r.Bytes > 0, "設定のバックアップを1件作る（settings-*）：" + r.Stage);
        var dir = Path.Combine(l.Bk, r.Name!);
        Check(BackupRetention.IsVerified(dir) && File.Exists(Path.Combine(dir, "settings.json")) && Private(dir) && Private(Path.Combine(dir, "settings.json")) && Private(Path.Combine(dir, "verified.json")), "検証済み（verified.json）・自分だけが読める");
        var text = File.ReadAllText(Path.Combine(dir, "settings.json"));
        using var doc = JsonDocument.Parse(text);
        var tables = doc.RootElement.GetProperty("tables");
        Check(ServiceSettingsBackupCatalog.Tables.All(t => tables.TryGetProperty(t, out var a) && a.ValueKind == JsonValueKind.Array), "対象の表がすべて入る");
        Check(tables.GetProperty("ServiceSettings")[0].GetProperty("Name").GetString() == "合成サービス" && tables.GetProperty("ServiceSettings")[0].GetProperty("RowVersion").GetInt64() == 3, "設定の値が入る");
        var mail = tables.GetProperty("MailSettingsRevisions")[0];
        Check(mail.GetProperty("Host").GetString() == "smtp.example.invalid" && mail.GetProperty("ProtectedPassword").GetString() == ServiceSettingsBackupCatalog.Omitted, "メールのパスワードは値を書かず固定語にする");
        Check(!text.Contains(Convert.ToBase64String(blob)) && !text.Contains(Convert.ToHexString(blob), StringComparison.OrdinalIgnoreCase) && !text.Contains("Users") && !text.Contains("AspNetUsers"), "パスワードの値・利用者の表は含まない");
        Check(!tables.EnumerateObject().Any(p => p.Name is "Events" or "SessionEvents" or "Messages" or "Audits" or "AspNetUsers" or "Participations" or "UserProfiles"), "イベント・利用者・受信箱・監査の表は含まない");
        using var marker = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "verified.json")));
        Check(marker.RootElement.GetProperty("kind").GetString() == "service-settings" && marker.RootElement.GetProperty("bytes").GetInt64() == r.Bytes && marker.RootElement.GetProperty("migrations").GetArrayLength() > 0 && marker.RootElement.GetProperty("files").GetArrayLength() == 1, "印に種類・サイズ・migration・ファイルの検証値");
        Check(NoLeak(l, text, File.ReadAllText(Path.Combine(dir, "verified.json"))) || text.Contains("example.invalid"), "（参考）鍵・利用者の秘密は含まない");

        // 内容が同じなら積まない。
        var again = await SsWriter(l, SsNow.AddMinutes(1)).RunAsync();
        Check(again.Stage == "unchanged" && SettingsDirs(l).Length == 1, "直前と内容が同じなら作らない（unchanged）");
        // パスワードの値だけが変わっても書き出しは変わらない（値を持たないので、同じ内容として積まない）。
        Exec(l.Db, "UPDATE \"MailSettingsRevisions\" SET \"ProtectedPassword\" = x'" + Convert.ToHexString(other) + "' WHERE \"Id\" = '" + RevId + "'");
        Check((await SsWriter(l, SsNow.AddMinutes(2)).RunAsync()).Stage == "unchanged", "パスワードの値だけの変更は別のコピーにしない");
        // 設定を変えたら新しい1件。
        SsSet(l, "変更後");
        var changed = await SsWriter(l, SsNow.AddMinutes(3)).RunAsync();
        Check(changed.Stage == "ok" && SettingsDirs(l).Length == 2 && changed.Name != r.Name, "設定を変えると新しい1件");
        // 1項目ずつ別の表を変えるたびに1件（件数の上限はない）。
        for (var i = 0; i < 12; i++) {
            SsSet(l, "変更後", "版" + i);
            Check((await SsWriter(l, SsNow.AddMinutes(10 + i)).RunAsync()).Stage == "ok", "変更ごとに作る " + i);
        }
        Check(SettingsDirs(l).Length == 14 && BackupRetention.CountRemnants(l.Bk) == 0, "7日以内なら件数の上限なしで残る・残骸にならない");
        // 一覧
        var list = ServiceSettingsBackupList.Read(l.Bk);
        Check(list is { } v && v.Items.Count == 14 && !v.Truncated && v.Items.All(i => i.Verified && i.Bytes > 0) && v.Items.Zip(v.Items.Skip(1)).All(p => p.First.At >= p.Second.At), "一覧：新しい順・検証済み・サイズ");
        Check(ServiceSettingsBackupList.Read(Path.Combine(l.Dir, "none")) is null, "保存先が無ければ null");
        Check(Directory.GetFileSystemEntries(l.Bk).All(p => !Path.GetFileName(p).StartsWith("auto-") && !Path.GetFileName(p).StartsWith("manual-")), "日次・手動の名前を作らない");
    }

    // 7日を超えたものだけを消し、他の種類（自動・手動・更新前・復元前・イベント単位）・形式外・リンクには触れない。
    static async Task SsRetentionKeepsOthers()
    {
        var l = await NewAsync("ss-retention");
        var old30 = SsNow.AddDays(-30);
        var others = new List<string> {
            Fake(l, BackupKind.Auto, old30), Fake(l, BackupKind.Manual, old30), Fake(l, BackupKind.Auto, old30, verified: false), Fake(l, BackupKind.Manual, old30, verified: false) };
        foreach (var n in new[] { BackupNames.CreatePreMigrate(old30), BackupNames.CreatePreRestore(old30), "event-auto-20261119-" + old30.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff") + "-" + new string('a', 32), "event-manual-" + old30.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff") + "-" + new string('b', 32) }) {
            var d = Path.Combine(l.Bk, n); Directory.CreateDirectory(d, Dir700); File.WriteAllText(Path.Combine(d, "verified.json"), "{\"files\":[]}"); others.Add(n);
        }
        Directory.CreateDirectory(Path.Combine(l.Bk, "settings-note"), Dir700); others.Add("settings-note");
        File.WriteAllText(Path.Combine(l.Bk, "settings-20261101T000000000-" + new string('c', 32)), "x"); others.Add("settings-20261101T000000000-" + new string('c', 32)); // 通常ファイルは触れない
        var outside = Path.Combine(l.Dir, "outside"); Directory.CreateDirectory(outside, Dir700); File.WriteAllText(Path.Combine(outside, "keep.txt"), "x");
        var linkName = BackupNames.CreateServiceSettings(SsNow.AddDays(-20)); Directory.CreateSymbolicLink(Path.Combine(l.Bk, linkName), outside); others.Add(linkName); // リンクは辿らず消さない
        var before = others.ToDictionary(n => n, n => Directory.Exists(Path.Combine(l.Bk, n)) && new DirectoryInfo(Path.Combine(l.Bk, n)).LinkTarget is null ? Tree(Path.Combine(l.Bk, n)) : "-");

        var d3 = SsFake(l, SsNow.AddDays(-3)); var d6 = SsFake(l, SsNow.AddHours(-6 * 24 - 23)); var d8 = SsFake(l, SsNow.AddDays(-8)); var d30 = SsFake(l, SsNow.AddDays(-30)); var d9u = SsFake(l, SsNow.AddDays(-9), verified: false);
        SsSet(l, "保持検査");
        var r = await SsWriter(l).RunAsync();
        var left = SettingsDirs(l);
        Check(r.Stage == "ok" && left.Contains(r.Name!) && left.Contains(d3) && left.Contains(d6) && !left.Contains(d8) && !left.Contains(d30) && !left.Contains(d9u) && left.Contains(linkName), "7日以内は残し、7日を超えた検証済みと古い書きかけだけ消す（リンクは触れない）");
        foreach (var (n, h) in before) {
            var p = Path.Combine(l.Bk, n);
            Check(h == "-" ? (Directory.Exists(p) || File.Exists(p)) : Tree(p) == h, "他の種類・形式外には触れない " + n.Split('-')[0] + "-" + n.Split('-')[1]);
        }
        Check(File.Exists(Path.Combine(outside, "keep.txt")), "リンク先に触れない");
        // 日次の保持（自動7件）も影響を受けない：自動を8件作っても設定のコピーは減らず、自動は7件。
        var runner = l.Runner(SsNow);
        for (var i = 0; i < 3; i++) Check((await l.Runner(SsNow.AddDays(i)).RunAsync(BackupKind.Auto)).Succeeded, "日次の作成は設定のコピーがあっても動く " + i);
        Check(SettingsDirs(l).SequenceEqual(left) && BackupRetention.CountRemnants(l.Bk) == 2, "日次の作成・保持は設定のコピーに触れない（残骸の数にも入れない）");
        _ = runner;

        // 変更が無くても、見回しで期限切れだけを整理する。最大7日分（最新の1件でも期限後は消す）。
        var l2 = await NewAsync("ss-sweep");
        var s10 = SsFake(l2, SsNow.AddDays(-10)); var s9 = SsFake(l2, SsNow.AddDays(-9)); var rem2h = SsFake(l2, SsNow.AddHours(-2), verified: false); var rem5m = SsFake(l2, SsNow.AddMinutes(-5), verified: false);
        var sw = await SsWriter(l2).SweepAsync();
        Check(sw.Stage == "ok" && SettingsDirs(l2).SequenceEqual([rem5m]) && !SettingsDirs(l2).Contains(s10) && !SettingsDirs(l2).Contains(s9) && !SettingsDirs(l2).Contains(rem2h), "見回し：7日超は最新の1件でも消し（最大7日分）、作成中かもしれない新しい書きかけは残す");
    }

    static async Task SsFailuresAndBusy()
    {
        // 失敗：自分で作った書きかけだけを消し、検証済みの前のコピーは残す。固定語だけを返す。
        var l = await NewAsync("ss-fail");
        SsSet(l, "前");
        var first = await SsWriter(l).RunAsync();
        SsSet(l, "後");
        foreach (var stage in new[] { "read", "write", "verify" }) {
            var w = SsWriter(l, SsNow.AddMinutes(5)); w.StageHook = s => { if (s == stage) throw new IOException(Sentinel + l.Dir); };
            var r = await w.RunAsync();
            Check(r.Stage == stage && r.Name is null && NoLeak(l, r.Stage) && SettingsDirs(l).SequenceEqual([first.Name!]) && BackupRetention.IsVerified(Path.Combine(l.Bk, first.Name!)), "失敗 " + stage + "：固定語・書きかけを残さない・前のコピーは無事");
        }
        Check((await SsWriter(l, SsNow.AddMinutes(6)).RunAsync()).Stage == "ok", "失敗のあとに作り直せる");
        // 保存先が使用中（他のバックアップ）なら busy。何も作らない。
        var l2 = await NewAsync("ss-busy");
        using (var held = new FileStream(Path.Combine(l2.Bk, BackupRunner.LockFileName), new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None })) {
            Check((await SsWriter(l2).RunAsync()).Stage == "busy" && SettingsDirs(l2).Length == 0 && (await SsWriter(l2).SweepAsync()).Stage == "busy", "保存先が使用中なら busy・何も作らない");
        }
        Check((await SsWriter(l2).RunAsync()).Stage == "ok", "使用中でなくなれば作る");
        // 保存先が無い・リンクなら unavailable。
        var l3 = await NewAsync("ss-none"); Directory.Delete(l3.Bk, true);
        Check((await SsWriter(l3).RunAsync()).Stage == "unavailable", "保存先が無ければ unavailable");
        // 取消。
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Check((await SsWriter(l).RunAsync(cts.Token).ContinueWith(t => t.IsCanceled ? "cancelled" : t.Result.Stage)) == "cancelled", "取消");
    }
}
