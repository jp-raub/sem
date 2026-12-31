using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sem.Hosting;

// サービス設定を保管の時点へ戻す（ServiceSettingsRestorer）の検査。合成の一時ディレクトリ・合成DB・合成鍵だけ。実DB・鍵・volumeには触れない。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static partial class BackupRunnerChecks
{
    static string SsId(string name) => name.Substring(name.Length - 32);
    static string Q(Layout l, string sql) => Text(l.Db, sql);
    static string Fixed(Layout l) => string.Join("|", new[] {
        "SELECT \"Name\"||\"Description\"||\"DeliveryRetentionDays\"||\"DailyDigestHourJst\" FROM \"ServiceSettings\"", "SELECT group_concat(\"TimeOfDayMinutesJst\") FROM \"BackupSchedules\"",
        "SELECT group_concat(\"KindId\"||ifnull(\"SubjectTemplate\",'-')||ifnull(\"BodyTemplate\",'-')) FROM \"MailTemplates\"", "SELECT group_concat(\"ServiceName\"||\"Signature\") FROM \"MailTemplateSettings\"",
        "SELECT group_concat(\"Id\"||\"Text\"||\"Enabled\"||\"SortOrder\") FROM (SELECT * FROM \"ProfileQuestions\" ORDER BY \"Id\")", "SELECT group_concat(\"Id\"||\"Name\"||ifnull(\"DeletedAt\",'-')) FROM (SELECT * FROM \"PartPresets\" ORDER BY \"Id\")",
        "SELECT group_concat(\"Id\"||\"Text\"||\"SortOrder\") FROM (SELECT * FROM \"CheckinItemPresets\" ORDER BY \"Id\")", "SELECT group_concat(\"Section\"||\"Body\") FROM \"EventPresetSections\"", "SELECT group_concat(\"Id\"||\"Name\"||\"Accent\") FROM (SELECT * FROM \"ThemeCatalogEntries\" WHERE \"BuiltIn\"=0 ORDER BY \"Id\")",
        "SELECT group_concat(ifnull(\"ThemeId\",'-')||ifnull(\"Mode\",'-')) FROM \"SiteThemePreferences\"" }.Select(s => Q(l, s)));

    static async Task ServiceSettingsRestoreAsync()
    {
        var l = await NewAsync("ss-restore");
        const string Q1 = "00000000-0000-0000-0000-0000000000a1", Q2 = "00000000-0000-0000-0000-0000000000a2", Q3 = "00000000-0000-0000-0000-0000000000a3";
        // ---- 状態A（保管する時点） ----
        Exec(l.Db, "INSERT OR REPLACE INTO \"ServiceSettings\" (\"Id\",\"Name\",\"Description\",\"RowVersion\",\"DeliveryRetentionDays\",\"DailyDigestHourJst\") VALUES (1,'A名','A説明',2,90,8)");
        Exec(l.Db, "INSERT INTO \"BackupSchedules\" (\"Id\",\"TimeOfDayMinutesJst\",\"Version\",\"UpdatedAt\",\"UpdatedBy\") VALUES (1,120,1,1,'synthetic')");
        Exec(l.Db, "INSERT INTO \"MailTemplates\" (\"KindId\",\"SubjectTemplate\",\"BodyTemplate\",\"Version\",\"UpdatedAt\",\"UpdatedBy\") VALUES ('invite','件名A','本文A',1,1,'synthetic')");
        Exec(l.Db, "INSERT INTO \"MailTemplateSettings\" (\"Id\",\"ServiceName\",\"Signature\",\"Version\",\"UpdatedAt\",\"UpdatedBy\") VALUES (1,'A会','署名A',1,1,'synthetic')");
        Exec(l.Db, "INSERT INTO \"ProfileQuestions\" (\"Id\",\"Text\",\"Type\",\"Enabled\",\"SortOrder\",\"RowVersion\") VALUES ('" + Q1 + "','好きな曲','Text',1,0,1)");
        Exec(l.Db, "INSERT INTO \"PartPresets\" (\"Id\",\"Name\",\"NormalizedName\",\"Category\",\"SortOrder\",\"DeletedAt\") VALUES ('p1','ギター','ぎたー','Play',0,NULL),('p2','ベース','べーす','Play',1,NULL)");
        Exec(l.Db, "INSERT OR REPLACE INTO \"PartPresetStates\" (\"Id\",\"RowVersion\") VALUES (1,3)");
        Exec(l.Db, "INSERT INTO \"EventPresetSections\" (\"Section\",\"Body\",\"RowVersion\") VALUES ('Phase','{\"a\":1}',1)");
        Exec(l.Db, "INSERT INTO \"CheckinItemPresets\" (\"Id\",\"Text\",\"SortOrder\") VALUES ('c1','確認事項A1',0),('c2','確認事項A2',1)");
        Exec(l.Db, "INSERT INTO \"ThemeCatalogEntries\" (\"Id\",\"Name\",\"Accent\",\"Background\",\"Surface\",\"Text\",\"BuiltIn\",\"RowVersion\") VALUES ('forest','森','#112233','#FFFFFF','#EEEEEE','#000000',0,1)");
        Exec(l.Db, "INSERT OR REPLACE INTO \"SiteThemePreferences\" (\"Id\",\"ThemeId\",\"Mode\",\"RowVersion\") VALUES (1,'forest',1,1)");
        Exec(l.Db, "INSERT INTO \"MailSettingsRevisions\" (\"Id\",\"Host\",\"Port\",\"Security\",\"FromAddress\",\"FromDisplayName\",\"CreatedAt\",\"CreatedBy\",\"State\",\"RowVersion\") VALUES ('00000000-0000-0000-0000-000000000009','smtp.example.invalid',587,0,'from@example.invalid','合成',1,'synthetic','Draft',1)");
        var snap = await SsWriter(l).RunAsync();
        Check(snap.Stage == "ok" && snap.Name is not null, "（前提）状態Aを保管");
        var id = SsId(snap.Name!);
        var stateA = Fixed(l);

        // ---- 状態B（保管のあとに設定を変える） ----
        Exec(l.Db, "UPDATE \"ServiceSettings\" SET \"Name\"='B名',\"Description\"='B説明',\"RowVersion\"=5");
        Exec(l.Db, "UPDATE \"BackupSchedules\" SET \"TimeOfDayMinutesJst\"=300,\"Version\"=4");
        Exec(l.Db, "UPDATE \"MailTemplates\" SET \"SubjectTemplate\"='件名B',\"BodyTemplate\"='本文B',\"Version\"=3");
        Exec(l.Db, "INSERT INTO \"MailTemplates\" (\"KindId\",\"SubjectTemplate\",\"BodyTemplate\",\"Version\",\"UpdatedAt\",\"UpdatedBy\") VALUES ('other','件名','本文',1,1,'synthetic')");
        Exec(l.Db, "UPDATE \"MailTemplateSettings\" SET \"ServiceName\"='B会',\"Version\"=2");
        Exec(l.Db, "UPDATE \"ProfileQuestions\" SET \"Text\"='変更後',\"RowVersion\"=7 WHERE \"Id\"='" + Q1 + "'");
        Exec(l.Db, "INSERT INTO \"ProfileQuestions\" (\"Id\",\"Text\",\"Type\",\"Enabled\",\"SortOrder\",\"RowVersion\") VALUES ('" + Q2 + "','回答あり','Text',1,1,1),('" + Q3 + "','回答なし','Text',1,2,1)");
        Exec(l.Db, "INSERT INTO \"ProfileAnswers\" (\"UserId\",\"QuestionId\",\"Value\",\"UpdatedAt\") VALUES ('synthetic','" + Q2 + "','答え','2026-12-20T00:00:00Z')");
        Exec(l.Db, "UPDATE \"PartPresets\" SET \"DeletedAt\"='2026-12-20T00:00:00Z' WHERE \"Id\"='p1'");
        Exec(l.Db, "INSERT INTO \"PartPresets\" (\"Id\",\"Name\",\"NormalizedName\",\"Category\",\"SortOrder\",\"DeletedAt\") VALUES ('p3','ドラム','どらむ','Play',2,NULL)");
        Exec(l.Db, "UPDATE \"EventPresetSections\" SET \"Body\"='{\"a\":2}',\"RowVersion\"=4");
        Exec(l.Db, "UPDATE \"CheckinItemPresets\" SET \"Text\"='確認事項B1' WHERE \"Id\"='c1'");
        Exec(l.Db, "DELETE FROM \"CheckinItemPresets\" WHERE \"Id\"='c2'");
        Exec(l.Db, "INSERT INTO \"CheckinItemPresets\" (\"Id\",\"Text\",\"SortOrder\") VALUES ('c3','確認事項B3',1)");
        Exec(l.Db, "INSERT INTO \"EventPresetSections\" (\"Section\",\"Body\",\"RowVersion\") VALUES ('Question','{}',1)");
        Exec(l.Db, "INSERT INTO \"ThemeCatalogEntries\" (\"Id\",\"Name\",\"Accent\",\"Background\",\"Surface\",\"Text\",\"BuiltIn\",\"RowVersion\") VALUES ('sea','海','#445566','#FFFFFF','#EEEEEE','#000000',0,1)");
        Exec(l.Db, "UPDATE \"ThemeCatalogEntries\" SET \"Name\"='森B' WHERE \"Id\"='forest'");
        Exec(l.Db, "UPDATE \"SiteThemePreferences\" SET \"ThemeId\"='sea',\"Mode\"=2,\"RowVersion\"=6");
        var stateB = Fixed(l);
        Check(stateA != stateB, "（前提）AとBは違う");

        // ---- 整合の確認（Load） ----
        var (content, migrations, stage) = ServiceSettingsRestorer.Load(l.Bk, id);
        Check(stage == "ok" && content is not null && migrations!.Length > 0, "保管を探して整合を確認できる");
        Check(ServiceSettingsRestorer.Load(l.Bk, new string('f', 32)).Stage == "not-found" && ServiceSettingsRestorer.Load(l.Bk, "../x").Stage == "not-found" && ServiceSettingsRestorer.Load(l.Bk, "ABCDEF" + new string('0', 26)).Stage == "not-found", "無い・不正な指定は not-found");
        // 形の版：保管に記録される。版が違えば戻さない。版の記録が無い古い保管は1とみなして戻せる。
        var markerPath = Directory.EnumerateDirectories(l.Bk).Where(d => d.EndsWith("-" + id, StringComparison.Ordinal)).Select(d => Path.Combine(d, "verified.json")).Single();
        var markerText = File.ReadAllText(markerPath);
        Check(markerText.Contains("\"shapeVersion\":" + ServiceSettingsRestorer.ShapeVersion, StringComparison.Ordinal), "保管に形の版が記録される");
        File.WriteAllText(markerPath, markerText.Replace("\"shapeVersion\":" + ServiceSettingsRestorer.ShapeVersion, "\"shapeVersion\":" + (ServiceSettingsRestorer.ShapeVersion + 1), StringComparison.Ordinal));
        Check(ServiceSettingsRestorer.Load(l.Bk, id).Stage == "schema", "形の版が違う保管は戻さない（schema）");
        File.WriteAllText(markerPath, markerText.Replace("\"shapeVersion\":" + ServiceSettingsRestorer.ShapeVersion + ",", "", StringComparison.Ordinal));
        Check(ServiceSettingsRestorer.Load(l.Bk, id).Stage == "ok", "形の版の記録が無い古い保管は1とみなして戻せる");
        File.WriteAllText(markerPath, markerText);
        var unver = SsFake(l, SsNow.AddDays(-1), verified: false);
        Check(ServiceSettingsRestorer.Load(l.Bk, SsId(unver)).Stage == "unverified", "作成途中の保管は戻せない（unverified）");

        // ---- 試算：何も変えない ----
        var dry = ServiceSettingsRestorer.Apply(l.Db, content!, "synthetic", SsNow, dryRun: true);
        Check(dry.Stage == "ok" && dry.Total > 0 && dry.Tables.All(t => t.Changed > 0), "試算：全項目に変更がある " + string.Join(",", dry.Tables.Select(t => t.Table + "=" + t.Changed)));
        Check(Fixed(l) == stateB, "試算は何も変えない");

        // ---- 適用 ----
        var vBefore = Scalar(l.Db, "SELECT \"RowVersion\" FROM \"ServiceSettings\"");
        var done = ServiceSettingsRestorer.Apply(l.Db, content!, "synthetic", SsNow, dryRun: false);
        Check(done.Stage == "ok" && done.Total == dry.Total, "適用：試算と同じ件数");
        var after = Fixed(l);
        // 回答ありの設問Q2・使われている配色は残る（使わない／別の扱い）ので、Aとの差はそれだけになる。
        Check(Q(l, "SELECT \"Name\" FROM \"ServiceSettings\"") == "A名" && Q(l, "SELECT \"Description\" FROM \"ServiceSettings\"") == "A説明" && Q(l, "SELECT \"TimeOfDayMinutesJst\" FROM \"BackupSchedules\"") == "120", "共通設定・バックアップ時刻が戻る");
        Check(Q(l, "SELECT \"SubjectTemplate\" FROM \"MailTemplates\" WHERE \"KindId\"='invite'") == "件名A" && Q(l, "SELECT ifnull(\"SubjectTemplate\",'既定') FROM \"MailTemplates\" WHERE \"KindId\"='other'") == "既定"
            && Q(l, "SELECT \"ServiceName\" FROM \"MailTemplateSettings\"") == "A会", "メール文面が戻り、後から編集した種類は既定へ戻る");
        Check(Q(l, "SELECT \"Text\" FROM \"ProfileQuestions\" WHERE \"Id\"='" + Q1 + "'") == "好きな曲" && Scalar(l.Db, "SELECT count(*) FROM \"ProfileQuestions\" WHERE \"Id\"='" + Q3 + "'") == 0
            && Scalar(l.Db, "SELECT \"Enabled\" FROM \"ProfileQuestions\" WHERE \"Id\"='" + Q2 + "'") == 0 && Scalar(l.Db, "SELECT count(*) FROM \"ProfileAnswers\"") == 1, "設問が戻り、回答なしは削除・回答ありは「使わない」にして回答は残す");
        Check(Q(l, "SELECT \"DeletedAt\" IS NULL FROM \"PartPresets\" WHERE \"Id\"='p1'") == "1" && Q(l, "SELECT \"DeletedAt\" IS NOT NULL FROM \"PartPresets\" WHERE \"Id\"='p3'") == "1" && Q(l, "SELECT \"DeletedAt\" IS NULL FROM \"PartPresets\" WHERE \"Id\"='p2'") == "1"
            && Scalar(l.Db, "SELECT \"RowVersion\" FROM \"PartPresetStates\"") == 4, "演奏パートが戻り、後から作ったものは削除済みにし、版を上げる");
        Check(Q(l, "SELECT group_concat(\"Id\"||\"Text\"||\"SortOrder\") FROM (SELECT * FROM \"CheckinItemPresets\" ORDER BY \"Id\")") == "c1確認事項A10,c2確認事項A21", "チェックイン項目の既定値が戻り、後から作った項目は削除される");
        Check(Q(l, "SELECT \"Body\" FROM \"EventPresetSections\" WHERE \"Section\"='Phase'") == "{\"a\":1}" && Scalar(l.Db, "SELECT count(*) FROM \"EventPresetSections\" WHERE \"Section\"='Question'") == 0, "イベントの雛形が戻り、後から作った区画は取り除く");
        Check(Q(l, "SELECT \"Name\" FROM \"ThemeCatalogEntries\" WHERE \"Id\"='forest'") == "森" && Scalar(l.Db, "SELECT count(*) FROM \"ThemeCatalogEntries\" WHERE \"Id\"='sea'") == 0 && Q(l, "SELECT \"ThemeId\" FROM \"SiteThemePreferences\"") == "forest", "追加の配色・サイトの既定が戻り、後から作った配色は取り除く");
        Check(Scalar(l.Db, "SELECT \"RowVersion\" FROM \"ServiceSettings\"") == vBefore + 1 && Scalar(l.Db, "SELECT \"Version\" FROM \"BackupSchedules\"") == 5 && Scalar(l.Db, "SELECT \"RowVersion\" FROM \"ProfileQuestions\" WHERE \"Id\"='" + Q1 + "'") == 8, "版は現在の版+1（開いている編集は競合になる）");
        Check(Scalar(l.Db, "SELECT count(*) FROM \"MailSettingsRevisions\"") == 1 && Q(l, "SELECT \"State\" FROM \"MailSettingsRevisions\"") == "Draft", "メール送信設定には触れない");
        Check(Q(l, "SELECT \"UpdatedBy\" FROM \"BackupSchedules\"") == "synthetic" && Scalar(l.Db, "SELECT \"UpdatedAt\" FROM \"BackupSchedules\"") == SsNow.ToUnixTimeSeconds(), "更新者・時刻は戻した操作の値");
        // 2回目は変更なし（同じ内容に触れない・版も上げない）
        var again = ServiceSettingsRestorer.Apply(l.Db, content!, "synthetic", SsNow, dryRun: false);
        Check(again.Stage == "ok" && again.Total == 0 && Fixed(l) == after && Scalar(l.Db, "SELECT \"RowVersion\" FROM \"ServiceSettings\"") == vBefore + 1, "もう一度戻しても変更なし（版も上げない）");

        // ---- 拒否・失敗 ----
        // 形の判定（migrationの一覧は見ない）：無関係なmigrationが増えても、列が合えば戻せる。
        Exec(l.Db, "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\",\"ProductVersion\") VALUES ('29991231000000_Unrelated','10.0.0')");
        var moreMig = ServiceSettingsRestorer.Apply(l.Db, content!, "synthetic", SsNow, dryRun: true);
        Check(moreMig.Stage == "ok", "保管のあとにmigrationが増えても、設定の表の形が同じなら戻せる");
        Exec(l.Db, "ALTER TABLE \"ServiceSettings\" ADD COLUMN \"NewNullable\" TEXT NULL");
        Exec(l.Db, "ALTER TABLE \"ServiceSettings\" ADD COLUMN \"NewWithDefault\" INTEGER NOT NULL DEFAULT 5");
        Check(ServiceSettingsRestorer.Apply(l.Db, content!, "synthetic", SsNow, dryRun: true).Stage == "ok", "今の表にだけある列が省略できる（NULL可・既定値あり）なら戻せる");
        string Mutate(Action<System.Text.Json.Nodes.JsonObject> f) { var n = System.Text.Json.Nodes.JsonNode.Parse(content!)!.AsObject(); f(n["tables"]!["ServiceSettings"]![0]!.AsObject()); return n.ToJsonString(); }
        var extra = System.Text.Encoding.UTF8.GetBytes(Mutate(o => o["GoneColumn"] = 1));
        var missing = System.Text.Encoding.UTF8.GetBytes(Mutate(o => o.Remove("Name")));
        Check(ServiceSettingsRestorer.Apply(l.Db, extra, "synthetic", SsNow, dryRun: false).Stage == "schema" && Fixed(l) == after, "保管にあって今の表に無い列（削除・改名）があれば戻さない（schema）");
        Check(ServiceSettingsRestorer.Apply(l.Db, missing, "synthetic", SsNow, dryRun: false).Stage == "schema" && Fixed(l) == after, "今の表の必須の列が保管に無ければ戻さない（schema）");
        Exec(l.Db, "CREATE TABLE \"ZzNeedsColumn\" (\"A\" INTEGER)"); // 戻す対象外の表の追加は影響しない
        Check(ServiceSettingsRestorer.Apply(l.Db, content!, "synthetic", SsNow, dryRun: true).Stage == "ok", "戻す対象でない表の追加は影響しない");
        Exec(l.Db, "UPDATE \"ServiceSettings\" SET \"Name\"='C名'");
        var bad = JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, tables = ServiceSettingsBackupCatalog.Tables.ToDictionary(t => t, t => t switch {
            "ServiceSettings" => (object)new[] { new Dictionary<string, object?> { ["Id"] = 1, ["Name"] = "Z名", ["Description"] = "", ["RowVersion"] = 1, ["DeliveryRetentionDays"] = 90, ["DailyDigestHourJst"] = 8 } },
            "ProfileQuestions" => new[] { new Dictionary<string, object?> { ["Id"] = "x", ["Text"] = "t", ["Type"] = "Bad", ["Enabled"] = 1, ["SortOrder"] = 0, ["RowVersion"] = 1 } },
            _ => Array.Empty<object>() }) });
        var failed = ServiceSettingsRestorer.Apply(l.Db, bad, "synthetic", SsNow, dryRun: false);
        Check(failed.Stage == "failed" && Q(l, "SELECT \"Name\" FROM \"ServiceSettings\"") == "C名" && NoLeak(l, failed.Stage), "途中で失敗したら全体を取り消す（先に書いた共通設定も戻らず元のまま）");
        // 古い版で取った保管（あとから増えた表・列が無い）を、migrationのあとに戻す：表が無ければ今のまま、列が無ければ既定。
        var legacyNode = System.Text.Json.Nodes.JsonNode.Parse(content!)!.AsObject();
        var legacyTables = legacyNode["tables"]!.AsObject();
        legacyTables.Remove("CheckinItemPresets"); legacyTables.Remove("EventPresetSections");
        foreach (var row in legacyTables["ServiceSettings"]!.AsArray()) row!.AsObject().Remove("DailyDigestMinuteJst");
        foreach (var row in legacyTables["SiteThemePreferences"]!.AsArray()) { row!.AsObject().Remove("CustomCss"); row!.AsObject().Remove("CustomCssEnabled"); }
        var legacy = System.Text.Encoding.UTF8.GetBytes(legacyNode.ToJsonString());
        Exec(l.Db, "UPDATE \"ServiceSettings\" SET \"DailyDigestMinuteJst\"=30");
        Exec(l.Db, "UPDATE \"CheckinItemPresets\" SET \"Text\"='今の項目' WHERE \"Id\"='c1'");
        Exec(l.Db, "UPDATE \"EventPresetSections\" SET \"Body\"='{\"now\":1}' WHERE \"Section\"='Phase'");
        var legacyDry = ServiceSettingsRestorer.Apply(l.Db, legacy, "synthetic", SsNow, dryRun: true);
        Check(legacyDry.Stage == "ok", "古い版の保管（表・列が足りない）でも試算できる。実際：" + legacyDry.Stage);
        Check(legacyDry.Kept is { Count: 2 } && legacyDry.Kept.Any(k => k.Contains("チェックイン項目", StringComparison.Ordinal)) && legacyDry.Kept.Any(k => k.Contains("イベントの雛形", StringComparison.Ordinal)), "試算で、保管に無く今のまま残る項目が分かる。実際：" + string.Join(",", legacyDry.Kept ?? []));
        Check(ServiceSettingsRestorer.Apply(l.Db, content!, "synthetic", SsNow, dryRun: true).Kept is { Count: 0 }, "保管に全部ある場合は、今のまま残る項目は無い");
        var legacyDone = ServiceSettingsRestorer.Apply(l.Db, legacy, "synthetic", SsNow, dryRun: false);
        Check(legacyDone.Stage == "ok" && Q(l, "SELECT \"Name\" FROM \"ServiceSettings\"") == "A名", "古い版の保管でも、ある表は戻る");
        Check(Scalar(l.Db, "SELECT \"DailyDigestMinuteJst\" FROM \"ServiceSettings\"") == 0, "古い保管に無い列は、その時点では既定（ダイジェストの分は0）へ戻る");
        Check(Q(l, "SELECT \"Text\" FROM \"CheckinItemPresets\" WHERE \"Id\"='c1'") == "今の項目" && Q(l, "SELECT \"Body\" FROM \"EventPresetSections\" WHERE \"Section\"='Phase'") == "{\"now\":1}",
            "古い保管に無い表（チェックイン項目・雛形の節）は、今のまま残る");
        var noBase = System.Text.Encoding.UTF8.GetBytes(Mutate2(n => n["tables"]!.AsObject().Remove("ServiceSettings")));
        Check(ServiceSettingsRestorer.Apply(l.Db, noBase, "synthetic", SsNow, dryRun: true).Stage == "schema", "共通設定の無い保管は戻さない（schema）");
        string Mutate2(Action<System.Text.Json.Nodes.JsonObject> f) { var n = System.Text.Json.Nodes.JsonNode.Parse(content!)!.AsObject(); f(n); return n.ToJsonString(); }
        // 改ざん（チェックサム）
        var dir = Path.Combine(l.Bk, snap.Name!); File.WriteAllText(Path.Combine(dir, "settings.json"), "{\"schema\":1,\"tables\":{}}");
        Check(ServiceSettingsRestorer.Load(l.Bk, id).Stage == "checksum", "中身が書き換わった保管は戻せない（checksum）");
    }
}
