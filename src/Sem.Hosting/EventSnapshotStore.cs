using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace Sem.Hosting;

/// <summary>保管中のイベント単位スナップショット1件（読み取り専用の表示用）。<see cref="SnapshotId"/> は保存先の名前とイベントIDからのsha256（パスを含まない不透明なID）。</summary>
public sealed record EventSnapshotEntry(string SnapshotId, string Kind, long At, string DirectoryName, string FilePath, string[] Migrations, string? ActorId, string? Reason, long Bytes);

/// <summary>
/// イベント単位のスナップショットの一覧・検索・手動取得（設計 EVENT-BACKUP-ROLLBACK-DESIGN 4.5・5章・T57 PR②）。
/// 保存先の直下だけを見る：<c>event-auto-*</c>／<c>event-manual-*</c>／<c>event-prerb-*</c>（ロールバック直前の退避）の名前形式に一致し、リンクでない実ディレクトリで、<c>verified.json</c> を持ち、
/// そのイベントのファイル（<c>events/&lt;sha256(eventId)&gt;.sqlite</c>）が実ファイルで存在するものだけが対象。形式外・リンク・未検証は一覧に出さず辿らない。
/// 一覧・検索は読み取り専用（何も書かない）。手動取得だけが書き、<c>backup.lock</c> を取れなければ <c>busy</c>。パス・例外本文は返さない。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public static class EventSnapshotStore
{
    public const int ScanLimit = 5000, ItemLimit = 100, MarkerLimitBytes = 16 * 1024 * 1024;

    public static string SnapshotIdFor(string directoryName, string eventId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(directoryName + "|" + eventId)))[..32];

    /// <summary>保存先として使えるか（存在・リンクなし・所有者以外が書けない）。使えなければ null。</summary>
    public static string? UsableRoot(string root)
    {
        try {
            root = Path.GetFullPath(root);
            StorageLease.RejectLinks(root);
            if (!Directory.Exists(root) || (File.GetUnixFileMode(root) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0) return null;
            return root;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>別の実行（日次バックアップ・手動）が <c>backup.lock</c> を保持しているか。取れたらすぐ手放す（何も作らない）。</summary>
    public static bool IsBusy(string root)
    {
        try { using var held = BackupRunner.TryLock(root); return held is null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    /// <summary>一覧・検索の対象の名前（自動・手動・ロールバック直前の退避）。</summary>
    public static bool IsEventName(string name) => BackupNames.EventAuto.IsMatch(name) || BackupNames.EventManual.IsMatch(name) || BackupNames.EventPreRollback.IsMatch(name);

    static string? KindOf(string name) => BackupNames.EventAuto.IsMatch(name) ? "auto" : BackupNames.EventManual.IsMatch(name) ? "manual" : BackupNames.EventPreRollback.IsMatch(name) ? "prerb" : null;

    // 名前の時刻部（yyyyMMddTHHmmssfff）をUTCとして読む。
    static long? StampSeconds(string name)
    {
        var i = name.IndexOf('T');
        return i >= 8 && DateTimeOffset.TryParseExact(name.Substring(i - 8, 8 + 1 + 9), "yyyyMMdd'T'HHmmssfff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t.ToUnixTimeSeconds() : null;
    }

    static string Stamp(string name) { var i = name.IndexOf('T'); return name.Substring(i - 8, 8 + 1 + 9); }

    /// <summary>そのイベントを含む検証済みスナップショットを新しい順に最大 <paramref name="limit"/> 件。保存先が使えなければ null。</summary>
    public static (IReadOnlyList<EventSnapshotEntry> Items, bool Truncated)? List(string root, string eventId, int limit = ItemLimit)
    {
        if (UsableRoot(root) is not { } usable) return null;
        try {
            var names = new List<string>(); var truncated = false; var scanned = 0;
            foreach (var d in Directory.EnumerateDirectories(usable)) {
                if (++scanned > ScanLimit) { truncated = true; break; }
                var n = Path.GetFileName(d);
                if (IsEventName(n)) names.Add(n);
            }
            names.Sort((a, b) => { var c = string.CompareOrdinal(Stamp(b), Stamp(a)); return c != 0 ? c : string.CompareOrdinal(b, a); });
            var items = new List<EventSnapshotEntry>();
            foreach (var n in names) {
                if (items.Count >= limit) { truncated = true; break; }
                if (Read(usable, n, eventId) is { } entry) items.Add(entry);
            }
            return (items, truncated);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    /// <summary>ID（<see cref="SnapshotIdFor"/>）から1件を探す。別イベントのID・存在しないID・壊れたものは null。</summary>
    public static EventSnapshotEntry? Find(string root, string eventId, string snapshotId)
    {
        if (UsableRoot(root) is not { } usable) return null;
        try {
            var scanned = 0;
            foreach (var d in Directory.EnumerateDirectories(usable)) {
                if (++scanned > ScanLimit) return null;
                var n = Path.GetFileName(d);
                if (!IsEventName(n) || SnapshotIdFor(n, eventId) != snapshotId) continue;
                return Read(usable, n, eventId);
            }
            return null;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    static EventSnapshotEntry? Read(string root, string name, string eventId)
    {
        try {
            var dir = Path.Combine(root, name);
            var info = new DirectoryInfo(dir);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0 || !BackupRetention.IsVerified(dir)) return null;
            var file = new FileInfo(Path.Combine(dir, "events", EventSnapshotWriter.FileNameFor(eventId)));
            if (!file.Exists || file.LinkTarget is not null || (file.Attributes & FileAttributes.ReparsePoint) != 0 || StampSeconds(name) is not { } at) return null;
            using var c = new SqliteConnection(ProductStorage.ConnectionString(file.FullName, SqliteOpenMode.ReadOnly));
            c.Open();
            var columns = new HashSet<string>(StringComparer.Ordinal);
            using (var pragma = c.CreateCommand()) {
                pragma.CommandText = "SELECT name FROM pragma_table_info('SnapshotMeta')";
                using var r = pragma.ExecuteReader(); while (r.Read()) columns.Add(r.GetString(0));
            }
            if (!columns.IsSupersetOf(["Schema", "EventId", "Kind", "Migrations"])) return null;
            using var q = c.CreateCommand();
            q.CommandText = "SELECT \"Schema\", \"EventId\", \"Kind\", \"Migrations\", " + (columns.Contains("ActorId") ? "\"ActorId\"" : "NULL") + ", " + (columns.Contains("Reason") ? "\"Reason\"" : "NULL") + " FROM \"SnapshotMeta\"";
            using var m = q.ExecuteReader();
            if (!m.Read() || m.GetInt32(0) != EventSnapshotWriter.SchemaVersion || m.GetString(1) != eventId) return null;
            var kind = m.GetString(2);
            if (kind is not ("auto" or "manual" or "prerb") || KindOf(name) != kind) return null;
            var migrations = JsonSerializer.Deserialize<string[]>(m.GetString(3)) ?? [];
            var actor = m.IsDBNull(4) ? null : m.GetString(4); var reason = m.IsDBNull(5) ? null : m.GetString(5);
            return new(SnapshotIdFor(name, eventId), kind, at, name, file.FullName, migrations, actor, reason, file.Length);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException or JsonException) { return null; }
    }

    /// <summary>
    /// そのイベントのファイルが <c>verified.json</c> の記録（sha256）と一致するか。差分の元にする前に確かめる（改ざん・破損を成功扱いにしない）。
    /// </summary>
    public static bool VerifyFile(EventSnapshotEntry entry)
    {
        try {
            var dir = Path.GetDirectoryName(Path.GetDirectoryName(entry.FilePath))!;
            var marker = new FileInfo(Path.Combine(dir, "verified.json"));
            if (!marker.Exists || marker.LinkTarget is not null || marker.Length > MarkerLimitBytes) return false;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(marker.FullName));
            if (!doc.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return false;
            var relative = "events/" + Path.GetFileName(entry.FilePath);
            foreach (var f in files.EnumerateArray()) {
                if (f.ValueKind == JsonValueKind.Object && f.TryGetProperty("file", out var n) && n.GetString() == relative && f.TryGetProperty("sha256", out var h))
                    return string.Equals(h.GetString(), SnapshotParts.HashFile(entry.FilePath), StringComparison.OrdinalIgnoreCase);
            }
            return false;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    /// <summary>
    /// 手動取得。保存先が使えなければ <c>unavailable</c>、<c>backup.lock</c> を他が保持していれば <c>busy</c>（何も作らない）。
    /// 成功時は <c>event-manual-*</c> を作り、同じ種類を保持（180日）で整理する。固定語の段階だけ返し、パス・例外本文は含めない。
    /// </summary>
    public static async Task<EventSnapshotOutcome> TakeManualAsync(string root, string liveDb, string eventId, string actorId, string reason, TimeProvider clock,
        int manualRetentionDays = BackupRetention.DefaultManualRetentionDays, int remnantLimit = BackupRetention.DefaultRemnantLimit, long marginBytes = 64L * 1024 * 1024, CancellationToken ct = default)
    {
        if (UsableRoot(root) is not { } usable) return new("unavailable", null, 0, 0);
        FileStream? held;
        try { held = BackupRunner.TryLock(usable); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return new("unavailable", null, 0, 0); }
        if (held is null) return new("busy", null, 0, 0);
        using (held) {
            var outcome = await new EventSnapshotWriter(clock, marginBytes).WriteManualAsync(usable, liveDb, eventId, actorId, reason, remnantLimit, ct);
            if (outcome.Stage == "ok") BackupRetention.ApplyEventManual(usable, outcome.Name!, manualRetentionDays, clock.GetUtcNow());
            return outcome;
        }
    }
}
