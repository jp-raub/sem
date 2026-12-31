using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace Sem.Hosting;

/// <summary>登録1件（演奏枠または観覧）。<see cref="Kind"/> は <c>part</c>／<c>spectator</c>。</summary>
public sealed record RollbackSlot(string Kind, string? Song, string? Part, string? Phase);

/// <summary>参加登録が変わる1人。<see cref="Before"/> は現在、<see cref="After"/> は戻した後の全登録。<see cref="Status"/> は <c>active</c>／<c>disabled</c>／<c>missing</c>、<see cref="Change"/> は <c>added</c>／<c>removed</c>／<c>changed</c>。</summary>
public sealed record RollbackUserChange(string UserId, string Key, string? DisplayName, string Status, string Change, IReadOnlyList<RollbackSlot> Before, IReadOnlyList<RollbackSlot> After, string ChangeHash);

/// <summary>回答・コメントなど登録以外の変化は人数・件数だけ（内容は持たない）。</summary>
public sealed record RollbackCounts(int Users, int AnswersChangedUsers, int CommentsAdded, int CommentsRemoved, int CommentsChanged, int SongsAdded, int SongsRemoved);

/// <summary><see cref="Status"/> は <c>ok</c>／<c>incompatible</c>（保存モデルの版が違う）／<c>failed</c>。</summary>
public sealed record RollbackPreviewResult(string Status, string? PreviewFingerprint = null, IReadOnlyList<RollbackUserChange>? Users = null, RollbackCounts? Counts = null, IReadOnlyList<string>? KeptTables = null);

/// <summary>
/// ロールバックの影響プレビュー（設計 EVENT-BACKUP-ROLLBACK-DESIGN 7章・T57 PR②）。スナップショット（読み取り専用）と稼働中DB（読み取り専用の <c>ATTACH</c>）を
/// 1つの読み取りトランザクションで比べ、参加登録（演奏枠の担当・観覧）が増える／消える／変わる利用者を返す。<b>何も書かない・何も保存しない</b>。
/// 回答・コメント・曲の変化は人数・件数だけ。メールアドレス・認証情報は選択しない（利用者表からは Id・DisplayName・Enabled だけ）。
/// 状態の指紋は、対象表（<see cref="EventSnapshotCatalog.Included"/>）のこのイベントの行を表の順・全列の昇順に正規化して並べたsha256（版の列を含む）。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public static class EventRollbackPreview
{
    public static RollbackPreviewResult Compute(EventSnapshotEntry entry, string liveDb, string eventId)
    {
        try {
            StorageLease.RejectLinks(liveDb); StorageLease.RejectLinks(entry.FilePath);
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = new Uri(entry.FilePath).AbsoluteUri, Mode = SqliteOpenMode.ReadOnly, ForeignKeys = false, DefaultTimeout = 5, Pooling = false }.ToString());
            c.Open();
            using (var attach = c.CreateCommand()) {
                attach.CommandText = "ATTACH DATABASE $uri AS src";
                attach.Parameters.AddWithValue("$uri", new Uri(liveDb).AbsoluteUri + "?mode=ro");
                attach.ExecuteNonQuery();
            }
            using var tx = c.BeginTransaction();
            return ComputeOn(c, tx, "src", "main", entry.SnapshotId, entry.Migrations, eventId);
        } catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException) {
            return new("failed");
        }
    }

    /// <summary>
    /// 比較の本体。<paramref name="liveSchema"/> が稼働中（現在）、<paramref name="snapSchema"/> が戻す先（スナップショット）。プレビューは live=<c>src</c>・snap=<c>main</c>、
    /// ロールバックの実行は live=<c>main</c>・snap=<c>snap</c>。同じ状態からは同じ <c>previewFingerprint</c>・<c>key</c>・<c>changeHash</c> になる（検査 E-2）。何も書かない。
    /// </summary>
    public static RollbackPreviewResult ComputeOn(SqliteConnection c, SqliteTransaction tx, string liveSchema, string snapSchema, string snapshotId, IReadOnlyList<string> migrations, string eventId)
    {
            // 戻せるかは、migrationの一覧ではなく対象の表の形で見る（保管のmigration一覧 migrations は参考値で、判定には使わない）。
            if (!EventSnapshotCatalog.ShapeCompatible(c, tx, liveSchema, snapSchema)) return new("incompatible");

            var stateFingerprint = StateFingerprint(c, tx, liveSchema, eventId);
            var before = Registrations(c, tx, liveSchema, eventId); // 現在
            var after = Registrations(c, tx, snapSchema, eventId); // 戻した後（スナップショット）
            var changes = new List<(string UserId, string Change, List<RollbackSlot> Before, List<RollbackSlot> After, string Hash)>();
            foreach (var userId in before.Keys.Union(after.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)) {
                var b = before.GetValueOrDefault(userId) ?? []; var a = after.GetValueOrDefault(userId) ?? [];
                var added = a.Keys.Except(b.Keys, StringComparer.Ordinal).Any(); var removed = b.Keys.Except(a.Keys, StringComparer.Ordinal).Any();
                if (!added && !removed) continue;
                var change = added && removed ? "changed" : added ? "added" : "removed";
                var beforeList = b.OrderBy(x => x.Key, StringComparer.Ordinal).ToList(); var afterList = a.OrderBy(x => x.Key, StringComparer.Ordinal).ToList();
                var hash = Hex(userId + "\n" + string.Join("\n", beforeList.Select(Describe)) + "\n--\n" + string.Join("\n", afterList.Select(Describe)));
                changes.Add((userId, change, beforeList.Select(x => x.Value).ToList(), afterList.Select(x => x.Value).ToList(), hash));
            }

            var counts = Counts(c, tx, liveSchema, snapSchema, eventId, changes.Count);
            var fingerprintText = new StringBuilder(snapshotId).Append('\n').Append(stateFingerprint).Append('\n');
            foreach (var x in changes) fingerprintText.Append(x.UserId).Append('|').Append(x.Change).Append('|').Append(x.Hash).Append('\n');
            fingerprintText.Append(string.Join(",", counts.Users, counts.AnswersChangedUsers, counts.CommentsAdded, counts.CommentsRemoved, counts.CommentsChanged, counts.SongsAdded, counts.SongsRemoved));
            var fingerprint = Hex(fingerprintText.ToString());

            var users = new List<RollbackUserChange>();
            foreach (var x in changes) {
                var (name, status) = User(c, tx, liveSchema, x.UserId);
                users.Add(new(x.UserId, Hex(fingerprint + "|" + x.UserId)[..32], name, status, x.Change, x.Before, x.After, x.Hash));
            }
            return new("ok", fingerprint, users, counts, EventSnapshotCatalog.KeptTables(c, tx, snapSchema));
    }

    static string Hex(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    static string Describe(KeyValuePair<string, RollbackSlot> x) => x.Key + "|" + x.Value.Song + "|" + x.Value.Part + "|" + x.Value.Phase;

    // 利用者ごとの登録（キー＝演奏枠のID／観覧）。曲・パートが論理削除された枠は登録として数えない（詳細表示と同じ）。
    static Dictionary<string, Dictionary<string, RollbackSlot>> Registrations(SqliteConnection c, SqliteTransaction tx, string schema, string eventId)
    {
        var result = new Dictionary<string, Dictionary<string, RollbackSlot>>(StringComparer.Ordinal);
        Dictionary<string, RollbackSlot> Of(string userId) => result.TryGetValue(userId, out var d) ? d : result[userId] = new(StringComparer.Ordinal);
        using (var q = c.CreateCommand()) {
            q.Transaction = tx;
            q.CommandText = $"SELECT sp.\"Id\", sp.\"AssignedUserId\", so.\"Title\", d.\"Name\", ph.\"Name\" FROM {schema}.\"SongParts\" sp " +
                $"JOIN {schema}.\"Songs\" so ON so.\"Id\" = sp.\"SongId\" AND so.\"EventId\" = $e AND so.\"DeletedAt\" IS NULL " +
                $"JOIN {schema}.\"EventPartDefinitions\" d ON d.\"Id\" = sp.\"PartDefinitionId\" AND d.\"EventId\" = $e AND d.\"DeletedAt\" IS NULL " +
                $"LEFT JOIN {schema}.\"Phases\" ph ON ph.\"Id\" = sp.\"PhaseId\" WHERE sp.\"EventId\" = $e AND sp.\"AssignedUserId\" IS NOT NULL";
            q.Parameters.AddWithValue("$e", eventId);
            using var r = q.ExecuteReader();
            while (r.Read()) Of(r.GetString(1))["part:" + r.GetString(0)] = new("part", r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4));
        }
        using (var q = c.CreateCommand()) {
            q.Transaction = tx;
            q.CommandText = $"SELECT \"UserId\" FROM {schema}.\"EventSpectators\" WHERE \"EventId\" = $e";
            q.Parameters.AddWithValue("$e", eventId);
            using var r = q.ExecuteReader();
            while (r.Read()) Of(r.GetString(0))["spectator"] = new("spectator", null, null, null);
        }
        return result;
    }

    static RollbackCounts Counts(SqliteConnection c, SqliteTransaction tx, string liveSchema, string snapSchema, string eventId, int users)
    {
        static Dictionary<string, string> Map(SqliteConnection c, SqliteTransaction tx, string sql, string eventId, int keyColumns)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            using var q = c.CreateCommand(); q.Transaction = tx; q.CommandText = sql; q.Parameters.AddWithValue("$e", eventId);
            using var r = q.ExecuteReader();
            while (r.Read()) map[string.Join("|", Enumerable.Range(0, keyColumns).Select(i => r.GetString(i)))] = r.IsDBNull(keyColumns) ? "" : r.GetString(keyColumns);
            return map;
        }
        string Answers(string s) => $"SELECT \"QuestionId\", \"UserId\", \"Value\" FROM {s}.\"EventQuestionAnswers\" WHERE \"QuestionId\" IN (SELECT \"Id\" FROM {s}.\"EventQuestions\" WHERE \"EventId\" = $e)";
        string Comments(string s) => $"SELECT \"Id\", \"Body\" FROM {s}.\"EventComments\" WHERE \"EventId\" = $e";
        string Songs(string s) => $"SELECT \"Id\", '' FROM {s}.\"Songs\" WHERE \"EventId\" = $e AND \"DeletedAt\" IS NULL";
        var answersNow = Map(c, tx, Answers(liveSchema), eventId, 2); var answersThen = Map(c, tx, Answers(snapSchema), eventId, 2);
        var answerUsers = answersNow.Keys.Union(answersThen.Keys, StringComparer.Ordinal)
            .Where(k => answersNow.GetValueOrDefault(k, "") != answersThen.GetValueOrDefault(k, "")).Select(k => k.Split('|')[1]).Distinct(StringComparer.Ordinal).Count();
        var commentsNow = Map(c, tx, Comments(liveSchema), eventId, 1); var commentsThen = Map(c, tx, Comments(snapSchema), eventId, 1);
        var songsNow = Map(c, tx, Songs(liveSchema), eventId, 1); var songsThen = Map(c, tx, Songs(snapSchema), eventId, 1);
        return new(users, answerUsers, commentsThen.Keys.Except(commentsNow.Keys, StringComparer.Ordinal).Count(), commentsNow.Keys.Except(commentsThen.Keys, StringComparer.Ordinal).Count(),
            commentsNow.Keys.Intersect(commentsThen.Keys, StringComparer.Ordinal).Count(k => commentsNow[k] != commentsThen[k]),
            songsThen.Keys.Except(songsNow.Keys, StringComparer.Ordinal).Count(), songsNow.Keys.Except(songsThen.Keys, StringComparer.Ordinal).Count());
    }

    // 利用者表からは Id・DisplayName・Enabled だけを選ぶ（メール・認証情報は選択しない）。
    static (string? Name, string Status) User(SqliteConnection c, SqliteTransaction tx, string liveSchema, string userId)
    {
        using var q = c.CreateCommand(); q.Transaction = tx;
        q.CommandText = $"SELECT \"DisplayName\", \"Enabled\" FROM {liveSchema}.\"AspNetUsers\" WHERE \"Id\" = $u";
        q.Parameters.AddWithValue("$u", userId);
        using var r = q.ExecuteReader();
        if (!r.Read()) return (null, "missing");
        return (r.IsDBNull(0) ? null : r.GetString(0), r.GetInt64(1) != 0 ? "active" : "disabled");
    }

    /// <summary>指定スキーマ（プレビューでは稼働中DBの <c>src</c>、実行では <c>main</c>／退避の <c>pre</c>）のこのイベントの対象表の行を、表の順・全列の昇順で並べたsha256。型の区別（NULL・整数・実数・文字列・BLOB）を含め、値の長さで区切る。</summary>
    public static string StateFingerprint(SqliteConnection c, SqliteTransaction tx, string schema, string eventId)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string s) { var b = Encoding.UTF8.GetBytes(s); hash.AppendData(BitConverter.GetBytes(b.Length)); hash.AppendData(b); }
        foreach (var table in EventSnapshotCatalog.Included) {
            int columns;
            using (var n = c.CreateCommand()) {
                n.Transaction = tx; n.CommandText = "SELECT COUNT(*) FROM pragma_table_info($t, $schema)"; n.Parameters.AddWithValue("$schema", schema); n.Parameters.AddWithValue("$t", table.Name);
                columns = Convert.ToInt32(n.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            if (columns == 0) throw new InvalidOperationException();
            Add("table:" + table.Name);
            using var q = c.CreateCommand(); q.Transaction = tx;
            q.CommandText = $"SELECT * FROM {schema}.\"{table.Name}\" WHERE {table.WhereFor(schema)} ORDER BY {string.Join(",", Enumerable.Range(1, columns))}";
            q.Parameters.AddWithValue("$e", eventId);
            using var r = q.ExecuteReader();
            while (r.Read()) {
                Add("row");
                for (var i = 0; i < r.FieldCount; i++) {
                    if (r.IsDBNull(i)) { Add("N"); continue; }
                    switch (r.GetValue(i)) {
                        case long l: Add("I" + l.ToString(CultureInfo.InvariantCulture)); break;
                        case double d: Add("R" + BitConverter.DoubleToInt64Bits(d).ToString(CultureInfo.InvariantCulture)); break;
                        case string s: Add("T" + s); break;
                        case byte[] bytes: Add("B" + Convert.ToHexStringLower(SHA256.HashData(bytes))); break;
                        default: throw new InvalidOperationException();
                    }
                }
            }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>一覧の「戻せる」表示用：保管の表の形が、稼働中のDBと合うか（読み取りだけ。開けなければ false）。</summary>
    public static bool ShapeMatches(EventSnapshotEntry entry, string liveDb)
    {
        try {
            StorageLease.RejectLinks(liveDb); StorageLease.RejectLinks(entry.FilePath);
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = new Uri(entry.FilePath).AbsoluteUri, Mode = SqliteOpenMode.ReadOnly, ForeignKeys = false, DefaultTimeout = 5, Pooling = false }.ToString());
            c.Open();
            using (var attach = c.CreateCommand()) {
                attach.CommandText = "ATTACH DATABASE $uri AS src";
                attach.Parameters.AddWithValue("$uri", new Uri(liveDb).AbsoluteUri + "?mode=ro");
                attach.ExecuteNonQuery();
            }
            using var tx = c.BeginTransaction();
            return EventSnapshotCatalog.ShapeCompatible(c, tx, "src", "main");
        } catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) {
            return false;
        }
    }
}
