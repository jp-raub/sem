using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace Sem.Hosting;

/// <summary>1回の書き出しの結果。<see cref="Stage"/> は固定語（ok／space／copy／verify／mark／remnant-limit）。パス・例外本文は含めない。</summary>
public sealed record EventSnapshotOutcome(string Stage, string? Name, int Events, long Bytes);

/// <summary>
/// イベントごとにSQLiteファイルを1つ作る（設計 EVENT-BACKUP-ROLLBACK-DESIGN 4.2〜4.4・T57）。
/// 自動分は、検証済みになった全体バックアップ <c>auto-*</c> のコピー（<c>database.sqlite</c>）を読み取り専用で <c>ATTACH</c> して取り出す。
/// 保存先 <c>event-auto-&lt;auto-*の時刻部&gt;/</c>：<c>source.json</c>、<c>events/&lt;sha256(eventId)&gt;.sqlite</c>、最後に <c>verified.json</c>。
/// 入れる表は <see cref="EventSnapshotCatalog.Included"/> だけ（元DBのDDLのまま）。秘密値の列を持つ表は書かない。<c>backup.lock</c> を保持したまま呼ぶ前提。
/// 失敗したコピーは消さず、<c>verified.json</c> が無いので検証済みとは扱わない。画面・API・ロールバックは含めない。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class EventSnapshotWriter(TimeProvider clock, long marginBytes = 64L * 1024 * 1024, Func<string, Task>? stageHook = null)
{
    public const int SchemaVersion = 1;

    /// <summary>イベントIDからファイル名（64桁の16進）。IDをそのままパスにしない。</summary>
    public static string FileNameFor(string eventId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(eventId))) + ".sqlite";

    /// <summary>自動の名前（<c>auto-*</c> → <c>event-auto-*</c>）。</summary>
    public static string NameFor(string fullName) => "event-" + fullName;

    public async Task<EventSnapshotOutcome> WriteAutoAsync(string root, string fullName, int remnantLimit, CancellationToken ct = default)
    {
        var stage = "copy"; string? name = null; var events = 0; long bytes = 0;
        try {
            if (!BackupNames.Auto.IsMatch(fullName)) throw new InvalidOperationException();
            stage = "remnant-limit";
            if (BackupRetention.CountEventRemnants(root) >= remnantLimit) throw new InvalidOperationException();
            var full = Path.Combine(root, fullName);
            var source = Path.Combine(full, "database.sqlite");
            StorageLease.RejectLinks(full); StorageLease.RejectLinks(source);
            stage = "space";
            if (new DriveInfo(root).AvailableFreeSpace < new FileInfo(source).Length * 2 + marginBytes) throw new InvalidOperationException();

            stage = "copy";
            name = NameFor(fullName);
            var dir = Path.Combine(root, name);
            Directory.CreateDirectory(dir, SnapshotParts.PrivateDirectory);
            var eventsDir = Path.Combine(dir, "events");
            Directory.CreateDirectory(eventsDir, SnapshotParts.PrivateDirectory);
            await Hook(stage, ct);
            var sourceVerified = Path.Combine(full, "verified.json");
            StorageLease.RejectLinks(sourceVerified);
            var createdAt = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            await using (var output = SnapshotParts.CreateNew(Path.Combine(dir, "source.json"))) {
                await JsonSerializer.SerializeAsync(output, new { schema = SchemaVersion, source = fullName, sourceVerifiedSha256 = SnapshotParts.HashFile(sourceVerified) }, cancellationToken: ct);
                output.Flush(true);
            }
            string[] eventIds, migrations;
            using (var src = new SqliteConnection(ProductStorage.ConnectionString(source, SqliteOpenMode.ReadOnly))) {
                src.Open();
                eventIds = Query(src, "SELECT \"Id\" FROM \"SessionEvents\" ORDER BY \"Id\"");
                migrations = Query(src, "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\"");
            }
            var counts = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
            foreach (var id in eventIds) {
                ct.ThrowIfCancellationRequested();
                var file = Path.Combine(eventsDir, FileNameFor(id));
                using (SnapshotParts.CreateNew(file)) { }
                counts[id] = WriteOne(source, file, id, "auto", createdAt, fullName, migrations);
                events++;
            }

            stage = "verify";
            await Hook(stage, ct);
            foreach (var id in eventIds) Verify(Path.Combine(eventsDir, FileNameFor(id)), id, counts[id], migrations);

            stage = "mark";
            await Hook(stage, ct);
            var manifest = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                .Select(p => new { file = Path.GetRelativePath(dir, p).Replace('\\', '/'), sha256 = SnapshotParts.HashFile(p), size = new FileInfo(p).Length }).ToArray();
            bytes = manifest.Sum(m => m.size);
            await using (var output = SnapshotParts.CreateNew(Path.Combine(dir, "verified.json"))) {
                await JsonSerializer.SerializeAsync(output, new {
                    schema = SchemaVersion, files = manifest.Select(m => new { m.file, m.sha256 }).ToArray(), kind = "event-auto", createdAt, migrations, events, bytes
                }, cancellationToken: ct);
                output.Flush(true);
            }
            return new("ok", name, events, bytes);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch {
            // 例外本文・パスは出さない。段階の固定語だけ。
            return new(stage, name, events, bytes);
        }
    }

    /// <summary>
    /// 手動のスナップショット（設計4.5）：稼働中DB <paramref name="liveDb"/> から1イベント分を読み取り専用の <c>ATTACH</c> で取り出し、<c>event-manual-*</c> に1ファイルだけ作る。
    /// <c>backup.lock</c> を保持したまま呼ぶ（<see cref="EventSnapshotStore.TakeManualAsync"/>）。理由と操作者は <c>SnapshotMeta</c> にだけ書く。失敗したコピーは消さず、<c>verified.json</c> が無いので検証済みとは扱わない。
    /// </summary>
    public Task<EventSnapshotOutcome> WriteManualAsync(string root, string liveDb, string eventId, string actorId, string reason, int remnantLimit, CancellationToken ct = default) =>
        WriteLiveAsync("manual", BackupNames.EventManual, root, liveDb, eventId, actorId, reason, remnantLimit, ct);

    /// <summary>
    /// ロールバック直前の退避（EVENT-ROLLBACK-EXECUTE 4.3）：手動と同じ書き方で <c>event-prerb-*</c> に1ファイルだけ作る（<c>SnapshotMeta.Kind="prerb"</c>、<c>verified.json</c> の kind は <c>event-prerb</c>）。
    /// 理由は入力のロールバック理由。<c>backup.lock</c> を呼び出し側が保持したまま呼ぶ。
    /// </summary>
    public Task<EventSnapshotOutcome> WritePreRollbackAsync(string root, string liveDb, string eventId, string actorId, string reason, int remnantLimit, CancellationToken ct = default) =>
        WriteLiveAsync("prerb", BackupNames.EventPreRollback, root, liveDb, eventId, actorId, reason, remnantLimit, ct);

    async Task<EventSnapshotOutcome> WriteLiveAsync(string kind, System.Text.RegularExpressions.Regex shape, string root, string liveDb, string eventId, string actorId, string reason, int remnantLimit, CancellationToken ct)
    {
        var stage = "copy"; string? name = null; long bytes = 0;
        try {
            stage = "remnant-limit";
            if (BackupRetention.CountEventRemnants(root, shape) >= remnantLimit) throw new InvalidOperationException();
            StorageLease.RejectLinks(liveDb);
            stage = "space";
            if (new DriveInfo(root).AvailableFreeSpace < new FileInfo(liveDb).Length * 2 + marginBytes) throw new InvalidOperationException();

            stage = "copy";
            var now = clock.GetUtcNow();
            name = "event-" + kind + "-" + now.UtcDateTime.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
            var dir = Path.Combine(root, name);
            Directory.CreateDirectory(dir, SnapshotParts.PrivateDirectory);
            var eventsDir = Path.Combine(dir, "events");
            Directory.CreateDirectory(eventsDir, SnapshotParts.PrivateDirectory);
            await Hook(stage, ct);
            string[] migrations;
            using (var src = new SqliteConnection(ProductStorage.ConnectionString(liveDb, SqliteOpenMode.ReadOnly))) {
                src.Open();
                migrations = Query(src, "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\"");
            }
            var file = Path.Combine(eventsDir, FileNameFor(eventId));
            using (SnapshotParts.CreateNew(file)) { }
            var createdAt = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var counts = WriteOne(liveDb, file, eventId, kind, createdAt, null, migrations, actorId, reason);
            if (counts["SessionEvents"] != 1) throw new InvalidOperationException(); // 同時にイベントが消えた

            stage = "verify";
            await Hook(stage, ct);
            Verify(file, eventId, counts, migrations);

            stage = "mark";
            await Hook(stage, ct);
            bytes = await Mark(dir, "event-" + kind, createdAt, migrations, 1, ct);
            return new("ok", name, 1, bytes);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch {
            return new(stage, name, name is null ? 0 : 1, bytes);
        }
    }

    // verified.json を最後に作る。manifest は全ファイルのsha256。合計バイト数を返す。
    static async Task<long> Mark(string dir, string kind, string createdAt, string[] migrations, int events, CancellationToken ct)
    {
        var manifest = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(p => new { file = Path.GetRelativePath(dir, p).Replace('\\', '/'), sha256 = SnapshotParts.HashFile(p), size = new FileInfo(p).Length }).ToArray();
        var bytes = manifest.Sum(m => m.size);
        await using var output = SnapshotParts.CreateNew(Path.Combine(dir, "verified.json"));
        await JsonSerializer.SerializeAsync(output, new {
            schema = SchemaVersion, files = manifest.Select(m => new { m.file, m.sha256 }).ToArray(), kind, createdAt, migrations, events, bytes
        }, cancellationToken: ct);
        output.Flush(true);
        return bytes;
    }

    // 1イベント分：対象表のDDL（表・索引）を元DBから写し、そのイベントの行だけを入れる。表ごとの行数を返す。
    static Dictionary<string, long> WriteOne(string source, string file, string eventId, string kind, string createdAt, string? sourceName, string[] migrations, string? actorId = null, string? reason = null)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = new Uri(file).AbsoluteUri, Mode = SqliteOpenMode.ReadWrite, ForeignKeys = false, DefaultTimeout = 5, Pooling = false }.ToString());
        c.Open();
        Exec(c, "PRAGMA journal_mode=DELETE;");
        // 元DB（全体バックアップのコピー）は読み取り専用の URI で開く（接続も file: URI で開き、ATTACH の URI を有効にする）。
        using (var attach = c.CreateCommand()) {
            attach.CommandText = "ATTACH DATABASE $uri AS src";
            attach.Parameters.AddWithValue("$uri", new Uri(source).AbsoluteUri + "?mode=ro");
            attach.ExecuteNonQuery();
        }
        using var tx = c.BeginTransaction();
        foreach (var table in EventSnapshotCatalog.Included) {
            using (var cols = c.CreateCommand()) {
                cols.Transaction = tx; cols.CommandText = "SELECT name FROM pragma_table_info($t, 'src')"; cols.Parameters.AddWithValue("$t", table.Name);
                using var r = cols.ExecuteReader();
                var any = false;
                while (r.Read()) { any = true; if (EventSnapshotCatalog.ForbiddenColumn.IsMatch(r.GetString(0))) throw new InvalidOperationException(); }
                if (!any) throw new InvalidOperationException();
            }
            var ddl = new List<string>();
            using (var q = c.CreateCommand()) {
                q.Transaction = tx;
                q.CommandText = "SELECT sql FROM src.sqlite_master WHERE tbl_name = $t AND sql IS NOT NULL AND type IN ('table','index') ORDER BY CASE type WHEN 'table' THEN 0 ELSE 1 END, name";
                q.Parameters.AddWithValue("$t", table.Name);
                using var r = q.ExecuteReader(); while (r.Read()) ddl.Add(r.GetString(0));
            }
            foreach (var sql in ddl) Exec(c, sql, tx);
            using var insert = c.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = $"INSERT INTO main.\"{table.Name}\" SELECT * FROM src.\"{table.Name}\" WHERE {table.Where}";
            insert.Parameters.AddWithValue("$e", eventId);
            counts[table.Name] = insert.ExecuteNonQuery();
        }
        Exec(c, "CREATE TABLE \"SnapshotMeta\" (\"Schema\" INTEGER NOT NULL, \"EventId\" TEXT NOT NULL, \"Kind\" TEXT NOT NULL, \"CreatedAt\" TEXT NOT NULL, \"SourceName\" TEXT NULL, \"Migrations\" TEXT NOT NULL, \"RowCounts\" TEXT NOT NULL, \"ActorId\" TEXT NULL, \"Reason\" TEXT NULL)", tx);
        using (var meta = c.CreateCommand()) {
            meta.Transaction = tx;
            meta.CommandText = "INSERT INTO \"SnapshotMeta\" (\"Schema\",\"EventId\",\"Kind\",\"CreatedAt\",\"SourceName\",\"Migrations\",\"RowCounts\",\"ActorId\",\"Reason\") VALUES ($s,$e,$k,$c,$n,$m,$r,$a,$x)";
            meta.Parameters.AddWithValue("$s", SchemaVersion); meta.Parameters.AddWithValue("$e", eventId); meta.Parameters.AddWithValue("$k", kind);
            meta.Parameters.AddWithValue("$c", createdAt); meta.Parameters.AddWithValue("$n", (object?)sourceName ?? DBNull.Value);
            meta.Parameters.AddWithValue("$a", (object?)actorId ?? DBNull.Value); meta.Parameters.AddWithValue("$x", (object?)reason ?? DBNull.Value);
            meta.Parameters.AddWithValue("$m", JsonSerializer.Serialize(migrations)); meta.Parameters.AddWithValue("$r", JsonSerializer.Serialize(counts));
            meta.ExecuteNonQuery();
        }
        tx.Commit();
        Exec(c, "DETACH DATABASE src");
        return counts;
    }

    // 書き出した1ファイルの検証：integrity_check、表の集合（対象表＋SnapshotMeta だけ）、メタの内容、行数。
    static void Verify(string file, string eventId, Dictionary<string, long> counts, string[] migrations)
    {
        foreach (var s in new[] { "-wal", "-shm", "-journal" }) if (File.Exists(file + s)) throw new InvalidOperationException();
        using var c = new SqliteConnection(ProductStorage.ConnectionString(file, SqliteOpenMode.ReadOnly));
        c.Open();
        var integrity = Query(c, "PRAGMA integrity_check");
        if (integrity.Length != 1 || integrity[0] != "ok") throw new InvalidOperationException();
        var tables = Query(c, "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name");
        var expected = EventSnapshotCatalog.Included.Select(t => t.Name).Append("SnapshotMeta").Order(StringComparer.Ordinal).ToArray();
        if (!tables.SequenceEqual(expected, StringComparer.Ordinal)) throw new InvalidOperationException();
        foreach (var t in EventSnapshotCatalog.Included) {
            using var n = c.CreateCommand(); n.CommandText = $"SELECT COUNT(*) FROM \"{t.Name}\"";
            if (Convert.ToInt64(n.ExecuteScalar(), CultureInfo.InvariantCulture) != counts[t.Name]) throw new InvalidOperationException();
        }
        using var m = c.CreateCommand(); m.CommandText = "SELECT \"Schema\", \"EventId\", \"Migrations\" FROM \"SnapshotMeta\"";
        using var r = m.ExecuteReader();
        if (!r.Read() || r.GetInt32(0) != SchemaVersion || r.GetString(1) != eventId || r.GetString(2) != JsonSerializer.Serialize(migrations) || r.Read()) throw new InvalidOperationException();
    }

    static string[] Query(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        using var r = cmd.ExecuteReader(); var list = new List<string>(); while (r.Read()) list.Add(r.GetString(0));
        return list.ToArray();
    }

    static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }

    async Task Hook(string stage, CancellationToken ct)
    {
        if (stageHook is not null) await stageHook(stage);
        ct.ThrowIfCancellationRequested();
    }
}
