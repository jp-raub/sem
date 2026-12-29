using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Sem.Hosting;

/// <summary>保管の一覧の1件（バックアップ管理の「バックアップ一覧」）。<see cref="Id"/>＝名前の末尾32桁（名前・パスは返さない）、<see cref="Reason"/>＝取得理由の固定語、<see cref="At"/>＝取得時刻（UTC・UNIX秒）。</summary>
public sealed record BackupCatalogItem(string Id, string Reason, long At, bool Valid, long? Bytes);
public sealed record BackupCatalogView(IReadOnlyList<BackupCatalogItem> Items, bool Truncated);
/// <summary>削除の結果。<see cref="Stage"/>＝ok／not-found／busy／failed。ok のときだけ <see cref="Reason"/>・<see cref="At"/> を持つ（監査用）。</summary>
public sealed record BackupDeleteResult(string Stage, string? Reason, long At);

/// <summary>
/// サービス全体のバックアップの一覧と削除（全体の復旧・設定の復元の候補になる保管：日次の自動・手動・復旧前の退避・migration適用前・サービス設定の自動保管）。
/// イベント単位のスナップショット（<c>event-*</c>）は対象外。保存先の直下の実ディレクトリだけを見て、リンクは辿らない。
/// </summary>
public static class BackupCatalog
{
    public const int ScanLimit = 5000, ItemLimit = 200;
    static readonly (string Reason, Regex Shape)[] Kinds =
    [
        ("auto", BackupNames.Auto), ("manual", BackupNames.Manual), ("pre-restore", BackupNames.PreRestore), ("pre-migrate", BackupNames.PreMigrate), ("settings", BackupNames.ServiceSettings)
    ];

    static string? ReasonOf(string name, out Regex? shape)
    {
        foreach (var (r, s) in Kinds) if (s.IsMatch(name)) { shape = s; return r; }
        shape = null; return null;
    }

    static long? StampUnix(string name)
    {
        var i = name.IndexOf('T');
        return DateTimeOffset.TryParseExact(name.Substring(i - 8, 8 + 1 + 9), "yyyyMMdd'T'HHmmssfff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t.ToUnixTimeSeconds() : null;
    }

    static (bool Valid, long? Bytes) Marker(string dir)
    {
        if (!BackupRetention.IsVerified(dir)) return (false, null);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "verified.json")));
            return (true, doc.RootElement.TryGetProperty("bytes", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt64(out var n) && n >= 0 ? n : null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return (true, null); }
    }

    static bool RealDirectory(string path) { var d = new DirectoryInfo(path); return d.Exists && d.LinkTarget is null && (d.Attributes & FileAttributes.ReparsePoint) == 0; }

    /// <summary>新しい順に <see cref="ItemLimit"/> 件まで。保存先を読めなければ null。</summary>
    public static BackupCatalogView? List(string root)
    {
        try
        {
            root = Path.GetFullPath(root);
            if (!RealDirectory(root)) return null;
            var found = new List<(string Name, string Reason, long At)>(); var truncated = false; var scanned = 0;
            foreach (var entry in Directory.EnumerateDirectories(root))
            {
                if (++scanned > ScanLimit) { truncated = true; break; }
                var name = Path.GetFileName(entry);
                if (ReasonOf(name, out _) is not { } reason || StampUnix(name) is not { } at) continue;
                found.Add((name, reason, at));
            }
            found.Sort((a, b) => a.At != b.At ? b.At.CompareTo(a.At) : string.CompareOrdinal(b.Name, a.Name));
            if (found.Count > ItemLimit) truncated = true;
            var items = new List<BackupCatalogItem>();
            foreach (var (name, reason, at) in found.Take(ItemLimit))
            {
                var path = Path.Combine(root, name);
                if (!RealDirectory(path)) continue;
                var (valid, bytes) = Marker(path);
                items.Add(new(name[^32..], reason, at, valid, bytes));
            }
            return new(items, truncated);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// 識別子（名前の末尾32桁）の1件を消す（元に戻せない）。他のバックアップ・復元が保存先を使用中なら busy（消さない）。
    /// 呼び出し側は、復旧の予約が有効なときは呼ばない（予約された保管を消さない）。
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static BackupDeleteResult Delete(string root, string id)
    {
        if (id.Length != 32 || !id.All(Uri.IsHexDigit) || id != id.ToLowerInvariant()) return new("not-found", null, 0);
        FileStream? held = null;
        try
        {
            root = Path.GetFullPath(root);
            if (!RealDirectory(root)) return new("failed", null, 0);
            held = BackupRunner.TryLock(root);
            if (held is null) return new("busy", null, 0);
            string? name = null; string? reason = null; Regex? shape = null;
            foreach (var entry in Directory.EnumerateDirectories(root))
            {
                var n = Path.GetFileName(entry);
                if (!n.EndsWith("-" + id, StringComparison.Ordinal) || ReasonOf(n, out shape) is not { } r) continue;
                name = n; reason = r; break;
            }
            if (name is null || reason is null || shape is null || StampUnix(name) is not { } at) return new("not-found", null, 0);
            return BackupRetention.DeleteOne(root, name, shape) == 1 ? new("ok", reason, at) : new("failed", null, 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return new("failed", null, 0); }
        finally { held?.Dispose(); }
    }
}
