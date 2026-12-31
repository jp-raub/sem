using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace Sem.Hosting;

/// <summary>1つの表の変更件数（<see cref="Changed"/>＝追加・書き換え・既定へ戻す・削除・無効化の合計）。表の名前は固定語。</summary>
public sealed record ServiceSettingsRestoreTable(string Table, int Changed);

/// <summary>
/// 戻す（または試す）結果。<see cref="Stage"/> は固定語：ok／not-found／unverified／checksum／schema／migrations／busy／backup／failed。
/// 失敗のときは何も書き換えていない（1つのトランザクション）。<see cref="Tables"/> は ok のときだけ。
/// </summary>
public sealed record ServiceSettingsRestoreResult(string Stage, IReadOnlyList<ServiceSettingsRestoreTable> Tables, IReadOnlyList<string>? Kept = null)
{
    public int Total => Tables.Sum(t => t.Changed);
}

/// <summary>
/// サービス設定の自動バックアップ（<c>settings-*</c>）の時点へ、サービス設定を戻す。
/// 戻す範囲：共通設定（サービス名・説明・保持日数・日次ダイジェスト時刻）、サイトのテーマ設定（追加した配色・サイトの既定）、プロフィール設問、イベントプリセット設定（演奏パート・イベントの雛形）、
/// メール文面、バックアップの実行時刻。<b>戻さない</b>：メール送信設定（SMTP。パスワードは保管に入れていない・有効な設定の切替は送信に直結するため）、組込みのテーマ、イベント・利用者・回答など設定でないもの。
/// 戻し方：保管にある項目は値を書き込み、<b>保管に無い項目は既定へ戻す</b>（メール文面・時刻・サービス設定・サイトの既定）か、後から作られたものを取り除く（追加の配色・演奏パートは削除済みにする・イベントの雛形は削除する）。
/// ただし回答のあるプロフィール設問は消さず「使わない」にし、使われている配色は残す。書いた行の版は <b>現在の版+1</b>（開いている編集画面は競合として再読み込みを促す）。
/// 保管と現在で内容が同じ項目には触れない（版も上げない）。すべて1つのトランザクションで、1か所でも失敗したら全体を取り消す。
/// 保管の migration 一覧と今のDBが完全に一致しないときは戻さない（列が変わっている可能性があるため）。
/// </summary>
public static class ServiceSettingsRestorer
{
    sealed record Spec(string Table, string[] Key, string[] Data, string? Version, bool UpdatedBy, Dictionary<string, object?>? Defaults);

    static readonly Spec[] Singles = [
        new("ServiceSettings", ["Id"], ["Name", "Description", "DeliveryRetentionDays", "DailyDigestHourJst", "DailyDigestMinuteJst"], "RowVersion", false,
            new() { ["Name"] = "SEM", ["Description"] = "", ["DeliveryRetentionDays"] = 90L, ["DailyDigestHourJst"] = 8L, ["DailyDigestMinuteJst"] = 0L }),
        new("BackupSchedules", ["Id"], ["TimeOfDayMinutesJst"], "Version", true, new() { ["TimeOfDayMinutesJst"] = 210L }),
        new("MailTemplateSettings", ["Id"], ["ServiceName", "Signature"], "Version", true, new() { ["ServiceName"] = "SEM", ["Signature"] = "" }),
        new("MailTemplates", ["KindId"], ["SubjectTemplate", "BodyTemplate"], "Version", true, new() { ["SubjectTemplate"] = null, ["BodyTemplate"] = null }),
    ];

    /// <summary>画面に出す表の名前（固定）。</summary>
    public static readonly (string Table, string Label)[] Labels = [
        ("ServiceSettings", "共通設定（サービス名・説明・保持日数・ダイジェスト時刻）"), ("ThemeCatalogEntries", "サイトのテーマ設定（追加した配色）"), ("SiteThemePreferences", "サイトのテーマ設定（サイトの既定）"),
        ("ProfileQuestions", "プロフィール設問"), ("PartPresets", "イベントプリセット設定（演奏パート）"), ("EventPresetSections", "イベントプリセット設定（イベントの雛形）"), ("CheckinItemPresets", "イベントプリセット設定（チェックイン項目）"),
        ("MailTemplates", "メール文面"), ("MailTemplateSettings", "メール文面（サービス名・署名）"), ("BackupSchedules", "バックアップの実行時刻")];

    /// <summary>戻さないもの（画面で明示する）。</summary>
    /// <summary>実行の確認として、利用者が入力する語（ボタンの押下だけでは実行しない）。</summary>
    public const string ConfirmWord = "戻す";

    /// <summary>
    /// 設定の「形の版」。列名が同じまま値の意味が変わるmigration（列の意味の変更・単位の変更・値の集合の変更）を入れるときは、この番号を1つ上げる。
    /// 上げると、それ以前に取った保管は戻せなくなる（<c>schema</c>）。列の追加・削除は表の形の照合（<see cref="ShapeCompatible"/>）が見るので、上げなくてよい。
    /// 保管（verified.json の <c>shapeVersion</c>）に記録する。無い古い保管は 1 とみなす。
    /// </summary>
    public const int ShapeVersion = 1;

    public const string NotRestored = "メール送信設定（SMTP）・組込みのテーマ・イベント・アカウント・回答などは戻しません。";

    // 保管は整数も 90.0 のように書くことがある。整数値は long に戻す（実数のまま書くと列がREALになる）。
    static object Whole(double d) => d == Math.Floor(d) && Math.Abs(d) < 9e15 ? (long)d : d;

    static object? V(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : Whole(e.GetDouble()),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.True => 1L,
        JsonValueKind.False => 0L,
        _ => throw new InvalidOperationException()
    };

    /// <summary>名前の乱数部（32桁16進）から、検証済みの <c>settings-*</c> を探して中身を返す。</summary>
    public static (byte[]? Content, string[]? Migrations, string Stage) Load(string root, string id)
    {
        try {
            if (id.Length != 32 || !id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) return (null, null, "not-found");
            root = Path.GetFullPath(root);
            StorageLease.RejectLinks(root);
            var entry = ServiceSettingsBackupWriter.Verified(root).Concat(Directory.EnumerateDirectories(root).Select(p => (Name: Path.GetFileName(p), Dir: p))
                .Where(x => BackupNames.ServiceSettings.IsMatch(x.Name) && !BackupRetention.IsVerified(x.Dir))).FirstOrDefault(x => x.Name.EndsWith("-" + id, StringComparison.Ordinal));
            if (entry.Name is null || new DirectoryInfo(entry.Dir).LinkTarget is not null) return (null, null, "not-found");
            if (!BackupRetention.IsVerified(entry.Dir)) return (null, null, "unverified");
            using var marker = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(entry.Dir, "verified.json")));
            var m = marker.RootElement;
            if (!m.TryGetProperty("kind", out var kind) || kind.GetString() != "service-settings" || !m.TryGetProperty("schema", out var schema) || schema.GetInt32() != ServiceSettingsBackupCatalog.Schema) return (null, null, "schema");
            if ((m.TryGetProperty("shapeVersion", out var sv) && sv.ValueKind == JsonValueKind.Number ? sv.GetInt32() : 1) != ShapeVersion) return (null, null, "schema");
            var file = Path.Combine(entry.Dir, ServiceSettingsBackupWriter.SettingsFile);
            var info = new FileInfo(file);
            if (!info.Exists || info.LinkTarget is not null || info.Length > 16 * 1024 * 1024) return (null, null, "unverified");
            var sha = m.GetProperty("files").EnumerateArray().Where(f => f.GetProperty("file").GetString() == ServiceSettingsBackupWriter.SettingsFile).Select(f => f.GetProperty("sha256").GetString()).FirstOrDefault();
            if (!string.Equals(sha, SnapshotParts.HashFile(file), StringComparison.OrdinalIgnoreCase)) return (null, null, "checksum");
            return (File.ReadAllBytes(file), m.GetProperty("migrations").EnumerateArray().Select(x => x.GetString()!).ToArray(), "ok");
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or InvalidCastException or FormatException) { return (null, null, "unverified"); }
    }

    /// <summary>
    /// 保管の内容を、DB <paramref name="database"/> へ適用する（<paramref name="dryRun"/> なら適用せず件数だけ）。<paramref name="actor"/> は更新者として書く利用者ID（存在する利用者）。
    /// 呼び出し側が、直前の状態の保管を取り、保管の整合（<see cref="Load"/>）を確認してから呼ぶ。
    /// </summary>
    public static ServiceSettingsRestoreResult Apply(string database, byte[] content, string actor, DateTimeOffset now, bool dryRun)
    {
        try {
            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.GetProperty("schema").GetInt32() != ServiceSettingsBackupCatalog.Schema) return new("schema", []);
            var tables = doc.RootElement.GetProperty("tables");
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true, DefaultTimeout = 10, Pooling = false }.ToString());
            c.Open();
            using var tx = c.BeginTransaction(deferred: false); // BEGIN IMMEDIATE
            if (!ShapeCompatible(c, tx, tables)) return new("schema", []);
            var counts = new Dictionary<string, int>();
            var run = new Run(c, tx, actor, now.ToUnixTimeSeconds(), counts);
            // 保管に無い表（取ったあとに増えた表）は、触れずに今のまま残す。
            bool Has(string t) => tables.TryGetProperty(t, out var v) && v.ValueKind == JsonValueKind.Array;
            // 配色（追加分）→ サイトの既定 → 追加の配色の取り除き（使われていないものだけ）
            if (Has("ThemeCatalogEntries")) run.Themes(Rows(tables, "ThemeCatalogEntries"));
            if (Has("SiteThemePreferences")) run.Site(Rows(tables, "SiteThemePreferences"));
            if (Has("ThemeCatalogEntries")) run.RemoveExtraThemes(Rows(tables, "ThemeCatalogEntries"));
            foreach (var s in Singles) if (Has(s.Table)) run.Keyed(s, Rows(tables, s.Table));
            if (Has("ProfileQuestions")) run.Questions(Rows(tables, "ProfileQuestions"));
            if (Has("PartPresets")) run.Presets(Rows(tables, "PartPresets"));
            if (Has("EventPresetSections")) run.Sections(Rows(tables, "EventPresetSections"));
            if (Has("CheckinItemPresets")) run.CheckinPresets(Rows(tables, "CheckinItemPresets"));
            if (dryRun) tx.Rollback(); else tx.Commit();
            return new("ok", Labels.Select(l => new ServiceSettingsRestoreTable(l.Table, counts.GetValueOrDefault(l.Table))).ToArray(), Labels.Where(l => !Has(l.Table)).Select(l => l.Label).ToArray()); // 保管に無く、今のまま残る項目
        } catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6) { return new("busy", []); }
        catch (Exception e) when (e is SqliteException or JsonException or KeyNotFoundException or InvalidOperationException or InvalidCastException or FormatException or IOException) { return new("failed", []); }
    }


    /// <summary>
    /// 保管の表の形が、いまのDBの形に合うか。migrationの一覧は見ない（無関係な表の追加のたびに、すべての保管が戻せなくなるため）。
    /// 戻す対象の表ごとに、保管の行の列がすべて今の表にあり、今の表にだけある列は省略できる（NULL可・既定値あり）なら合う。
    /// 列の削除・改名・必須列の追加など、形が合わない保管は戻さない（<c>schema</c>）。列の意味が変わる変更（同じ列名で値の意味が変わる等）は、列名では分からないので、
    /// 制約（CHECK・外部キー・NOT NULL）に反すれば適用の途中で失敗して全体を取り消す。
    /// </summary>
    static bool ShapeCompatible(SqliteConnection c, SqliteTransaction tx, JsonElement tables)
    {
        foreach (var (table, _) in Labels)
        {
            if (!tables.TryGetProperty(table, out var rows) || rows.ValueKind != JsonValueKind.Array)
            {
                if (table == "ServiceSettings") return false; // 共通設定が無い保管は、古い版でも別物でもなく、壊れている
                continue; // 取ったあとに増えた表は、今のまま残す
            }
            var columns = new Dictionary<string, bool>(StringComparer.Ordinal); // 列名 → 省略できるか
            using (var q = c.CreateCommand())
            {
                q.Transaction = tx; q.CommandText = "SELECT name, \"notnull\", dflt_value, pk FROM pragma_table_info($t)"; q.Parameters.AddWithValue("$t", table);
                using var r = q.ExecuteReader();
                while (r.Read()) columns[r.GetString(0)] = r.GetInt64(1) == 0 || !r.IsDBNull(2);
            }
            if (columns.Count == 0) return false;
            HashSet<string>? first = null;
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) return false;
                var names = row.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                if (first is null) first = names; else if (!first.SetEquals(names)) return false;
            }
            if (first is null) continue; // 空の表：書き込む列は今のコードが決める
            if (first.Any(n => !columns.ContainsKey(n))) return false;
            if (columns.Any(kv => !first.Contains(kv.Key) && !kv.Value)) return false;
        }
        return true;
    }

    static List<Dictionary<string, object?>> Rows(JsonElement tables, string table) =>
        tables.GetProperty(table).EnumerateArray().Select(r => r.EnumerateObject().ToDictionary(p => p.Name, p => V(p.Value))).ToList();

    sealed class Run(SqliteConnection c, SqliteTransaction tx, string actor, long now, Dictionary<string, int> counts)
    {
        void Count(string table, int n = 1) => counts[table] = counts.GetValueOrDefault(table) + n;

        SqliteCommand Cmd(string sql, params (string, object?)[] ps)
        {
            var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
            return cmd;
        }

        Dictionary<string, object?>? Get(string table, string[] key, Dictionary<string, object?> keyValues)
        {
            using var cmd = Cmd("SELECT * FROM \"" + table + "\" WHERE " + string.Join(" AND ", key.Select((k, i) => "\"" + k + "\" = $k" + i)), key.Select((k, i) => ("$k" + i, keyValues[k])).ToArray());
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            var row = new Dictionary<string, object?>();
            for (var i = 0; i < r.FieldCount; i++) row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            return row;
        }

        static bool Same(object? a, object? b) => a is null || b is null ? a is null && b is null : a is long or int or bool && b is long or int or bool ? Convert.ToInt64(a, CultureInfo.InvariantCulture) == Convert.ToInt64(b, CultureInfo.InvariantCulture) : Equals(a, b);

        // 1行を書く。現在と同じなら何もしない（版も上げない）。新規は版=保管の版+1、既存は現在の版+1。戻り値：書いたか。
        bool Write(string table, string[] key, Dictionary<string, object?> keyValues, Dictionary<string, object?> data, string? version, bool updatedBy, long? snapshotVersion)
        {
            var existing = Get(table, key, keyValues);
            if (existing is not null && data.All(d => Same(existing[d.Key], d.Value))) return false;
            var set = new Dictionary<string, object?>(data);
            if (version is not null) set[version] = existing is null ? Math.Max(1, (snapshotVersion ?? 0) + 1) : Convert.ToInt64(existing[version], CultureInfo.InvariantCulture) + 1;
            if (updatedBy) { set["UpdatedAt"] = now; set["UpdatedBy"] = actor; }
            var ps = new List<(string, object?)>();
            string Param(string col, object? v) { var p = "$p" + ps.Count; ps.Add((p, v)); return p; }
            if (existing is null)
            {
                foreach (var k in key) set[k] = keyValues[k];
                var cols = set.Keys.ToArray();
                using var ins = Cmd("INSERT INTO \"" + table + "\" (" + string.Join(",", cols.Select(x => "\"" + x + "\"")) + ") VALUES (" + string.Join(",", cols.Select(x => Param(x, set[x]))) + ")", ps.ToArray());
                // Param を先に評価するため、パラメータは文字列の組み立て後に付け直す
                ins.Parameters.Clear(); foreach (var (n, v) in ps) ins.Parameters.AddWithValue(n, v ?? DBNull.Value);
                ins.ExecuteNonQuery();
            }
            else
            {
                var assign = set.Keys.Select(x => "\"" + x + "\" = " + Param(x, set[x])).ToArray();
                var where = key.Select(k => "\"" + k + "\" = " + Param(k, keyValues[k])).ToArray();
                using var upd = Cmd("UPDATE \"" + table + "\" SET " + string.Join(",", assign) + " WHERE " + string.Join(" AND ", where));
                foreach (var (n, v) in ps) upd.Parameters.AddWithValue(n, v ?? DBNull.Value);
                upd.ExecuteNonQuery();
            }
            return true;
        }

        public void Keyed(Spec s, List<Dictionary<string, object?>> rows)
        {
            var seen = new HashSet<string>();
            foreach (var r in rows)
            {
                var key = s.Key.ToDictionary(k => k, k => r[k]); seen.Add(KeyText(key));
                var data = s.Data.ToDictionary(d => d, d => r.TryGetValue(d, out var v) ? v : s.Defaults![d]); // この列が無い古い保管は、その時点では既定
                if (Write(s.Table, s.Key, key, data, s.Version, s.UpdatedBy, s.Version is null ? null : Convert.ToInt64(r[s.Version], CultureInfo.InvariantCulture))) Count(s.Table);
            }
            // 保管に無い行＝その時点では既定。今ある行を既定へ戻す（行は消さない）。
            foreach (var cur in All(s.Table, s.Key))
                if (!seen.Contains(KeyText(cur)) && Write(s.Table, s.Key, cur, s.Defaults!, s.Version, s.UpdatedBy, null)) Count(s.Table);
        }

        static string KeyText(Dictionary<string, object?> key) => string.Join("|", key.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => Convert.ToString(k.Value, CultureInfo.InvariantCulture)));

        List<Dictionary<string, object?>> All(string table, string[] key)
        {
            var list = new List<Dictionary<string, object?>>();
            using var cmd = Cmd("SELECT " + string.Join(",", key.Select(k => "\"" + k + "\"")) + " FROM \"" + table + "\"");
            using var r = cmd.ExecuteReader();
            while (r.Read()) { var d = new Dictionary<string, object?>(); for (var i = 0; i < r.FieldCount; i++) d[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i); list.Add(d); }
            return list;
        }

        // 追加した配色（組込みでないもの）。組込みは触れない。
        public void Themes(List<Dictionary<string, object?>> rows)
        {
            foreach (var r in rows.Where(r => Convert.ToInt64(r["BuiltIn"], CultureInfo.InvariantCulture) == 0))
                if (Write("ThemeCatalogEntries", ["Id"], new() { ["Id"] = r["Id"] }, new() { ["Name"] = r["Name"], ["Accent"] = r["Accent"], ["Background"] = r["Background"], ["Surface"] = r["Surface"], ["Text"] = r["Text"], ["BuiltIn"] = 0L },
                        "RowVersion", false, Convert.ToInt64(r["RowVersion"], CultureInfo.InvariantCulture))) Count("ThemeCatalogEntries");
        }

        // サイトの既定。指す配色が（組込み・追加とも）今のカタログに無ければ、その項目は空にする（外部キーを壊さない）。
        public void Site(List<Dictionary<string, object?>> rows)
        {
            var r = rows.FirstOrDefault();
            var themeId = r?["ThemeId"] as string; var mode = r?["Mode"];
            object? style = null; if (r is not null) r.TryGetValue("Style", out style); // 画面デザイン。この列が無い古い保管は「未設定」（既定のA）
            object? css = null, cssOn = null; if (r is not null) { r.TryGetValue("CustomCss", out css); r.TryGetValue("CustomCssEnabled", out cssOn); } // 画面CSSの上書き。この列が無い古い保管は「なし・無効」
            cssOn = cssOn is null || Convert.ToInt64(cssOn, CultureInfo.InvariantCulture) == 0 || css is null ? 0L : 1L;
            if (themeId is not null && Get("ThemeCatalogEntries", ["Id"], new() { ["Id"] = themeId }) is null) themeId = null;
            if (Get("SiteThemePreferences", ["Id"], new() { ["Id"] = 1L }) is null && themeId is null && mode is null && style is null && css is null) return;
            if (Write("SiteThemePreferences", ["Id"], new() { ["Id"] = 1L }, new() { ["ThemeId"] = themeId, ["Mode"] = mode, ["Style"] = style, ["CustomCss"] = css, ["CustomCssEnabled"] = cssOn }, "RowVersion", false, r is null ? 0 : Convert.ToInt64(r["RowVersion"], CultureInfo.InvariantCulture))) Count("SiteThemePreferences");
        }

        // 保管に無い追加の配色は、誰にも使われていなければ取り除く（使われているものは残す）。
        public void RemoveExtraThemes(List<Dictionary<string, object?>> rows)
        {
            var keep = rows.Select(r => (string)r["Id"]!).ToHashSet();
            foreach (var cur in All("ThemeCatalogEntries", ["Id", "BuiltIn"]).Where(x => Convert.ToInt64(x["BuiltIn"], CultureInfo.InvariantCulture) == 0 && !keep.Contains((string)x["Id"]!)))
            {
                using var del = Cmd("DELETE FROM \"ThemeCatalogEntries\" WHERE \"Id\" = $i AND \"BuiltIn\" = 0 AND NOT EXISTS (SELECT 1 FROM \"UserThemePreferences\" WHERE \"ThemeId\" = $i) AND NOT EXISTS (SELECT 1 FROM \"EventThemePreferences\" WHERE \"ThemeId\" = $i) AND NOT EXISTS (SELECT 1 FROM \"SiteThemePreferences\" WHERE \"ThemeId\" = $i)", ("$i", cur["Id"]));
                if (del.ExecuteNonQuery() > 0) Count("ThemeCatalogEntries");
            }
        }

        // プロフィール設問：保管の設問を書き、後から作られた設問は回答がなければ削除、あれば「使わない」にする。
        public void Questions(List<Dictionary<string, object?>> rows)
        {
            foreach (var r in rows)
                if (Write("ProfileQuestions", ["Id"], new() { ["Id"] = r["Id"] }, new() { ["Text"] = r["Text"], ["Type"] = r["Type"], ["Enabled"] = r["Enabled"], ["SortOrder"] = r["SortOrder"] }, "RowVersion", false, Convert.ToInt64(r["RowVersion"], CultureInfo.InvariantCulture))) Count("ProfileQuestions");
            var keep = rows.Select(r => (string)r["Id"]!).ToHashSet();
            foreach (var cur in All("ProfileQuestions", ["Id", "Enabled"]).Where(x => !keep.Contains((string)x["Id"]!)))
            {
                using var del = Cmd("DELETE FROM \"ProfileQuestions\" WHERE \"Id\" = $i AND NOT EXISTS (SELECT 1 FROM \"ProfileAnswers\" WHERE \"QuestionId\" = $i)", ("$i", cur["Id"]));
                if (del.ExecuteNonQuery() > 0) { Count("ProfileQuestions"); continue; }
                if (Write("ProfileQuestions", ["Id"], new() { ["Id"] = cur["Id"] }, new() { ["Enabled"] = 0L }, "RowVersion", false, null)) Count("ProfileQuestions");
            }
        }

        // 演奏パート：名前の一意（有効な行）に当たらないよう、保管で有効でない今の有効行を先に削除済みにしてから書く。
        public void Presets(List<Dictionary<string, object?>> rows)
        {
            var activeInSnapshot = rows.Where(r => r["DeletedAt"] is null).Select(r => (string)r["Id"]!).ToHashSet();
            var stamp = DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var changed = 0;
            foreach (var cur in All("PartPresets", ["Id", "DeletedAt"]).Where(x => x["DeletedAt"] is null && !activeInSnapshot.Contains((string)x["Id"]!)))
            {
                using var upd = Cmd("UPDATE \"PartPresets\" SET \"DeletedAt\" = $d WHERE \"Id\" = $i", ("$d", stamp), ("$i", cur["Id"]));
                changed += upd.ExecuteNonQuery();
            }
            foreach (var r in rows)
                if (Write("PartPresets", ["Id"], new() { ["Id"] = r["Id"] }, new() { ["Name"] = r["Name"], ["NormalizedName"] = r["NormalizedName"], ["Category"] = r["Category"], ["SortOrder"] = r["SortOrder"], ["DeletedAt"] = r["DeletedAt"] }, null, false, null)) changed++;
            if (changed > 0)
            {
                Count("PartPresets", changed);
                using var bump = Cmd("INSERT INTO \"PartPresetStates\" (\"Id\",\"RowVersion\") VALUES (1,1) ON CONFLICT(\"Id\") DO UPDATE SET \"RowVersion\" = \"RowVersion\" + 1");
                bump.ExecuteNonQuery();
            }
        }

        // チェックイン項目の既定値：保管の項目を書き、保管に無い項目は削除する（全置換と同じ結果）。
        public void CheckinPresets(List<Dictionary<string, object?>> rows)
        {
            foreach (var r in rows)
                if (Write("CheckinItemPresets", ["Id"], new() { ["Id"] = r["Id"] }, new() { ["Text"] = r["Text"], ["SortOrder"] = r["SortOrder"] }, null, false, null)) Count("CheckinItemPresets");
            var keep = rows.Select(r => (string)r["Id"]!).ToHashSet();
            foreach (var cur in All("CheckinItemPresets", ["Id"]).Where(x => !keep.Contains((string)x["Id"]!)))
            {
                using var del = Cmd("DELETE FROM \"CheckinItemPresets\" WHERE \"Id\" = $i", ("$i", cur["Id"]));
                if (del.ExecuteNonQuery() > 0) Count("CheckinItemPresets");
            }
        }

        // イベントの雛形（区画）：保管の区画を書き、保管に無い区画は削除する（行なし＝未設定）。
        public void Sections(List<Dictionary<string, object?>> rows)
        {
            foreach (var r in rows)
                if (Write("EventPresetSections", ["Section"], new() { ["Section"] = r["Section"] }, new() { ["Body"] = r["Body"] }, "RowVersion", false, Convert.ToInt64(r["RowVersion"], CultureInfo.InvariantCulture))) Count("EventPresetSections");
            var keep = rows.Select(r => (string)r["Section"]!).ToHashSet();
            foreach (var cur in All("EventPresetSections", ["Section"]).Where(x => !keep.Contains((string)x["Section"]!)))
            {
                using var del = Cmd("DELETE FROM \"EventPresetSections\" WHERE \"Section\" = $s", ("$s", cur["Section"]));
                if (del.ExecuteNonQuery() > 0) Count("EventPresetSections");
            }
        }
    }
}
