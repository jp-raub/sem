using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sem.Hosting;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>保管中の1件の表示用の値。名前・パス・内部の詳細は持たない。<see cref="At"/> はコピー名の時刻（UTC・UNIX秒）。</summary>
public sealed record BackupListItem(string Kind, long At, bool Verified, long? Bytes);
/// <summary>状態ファイルの最後の自動の結果（固定語・時刻・バイト数・所要秒だけ。名前は持たない）。</summary>
public sealed record BackupLastAuto(string Result, long? At, long? Bytes, double? Seconds);
/// <summary>次回の自動実行（全体管理者だけに返す）。<see cref="At"/> は UNIX 秒（目安）、<see cref="TodayDone"/> はその JST 日付の検証済みの自動があるか。</summary>
public sealed record BackupNextAuto(long At, int TimeOfDayMinutesJst, bool TodayDone);
public sealed record BackupListView(string State, IReadOnlyList<BackupListItem> Items, bool Truncated, BackupLastAuto? LastAuto, int ConsecutiveFailures, BackupNextAuto? NextAuto);

/// <summary>
/// 保管一覧の読取（読み取り専用）。保存先の直下だけを見る：自動／手動の名前形式に一致し、リンクでない実ディレクトリだけが対象。
/// 形式外・リンク・通常ファイル・<c>pre-restore-*</c> は一覧に出さず辿らない。<c>verified.json</c> が無い（または壊れた）ものは <c>verified=false</c>（残骸）として固定語で別扱い。
/// 走査は <see cref="ScanLimit"/> 件で打ち切り、一覧は名前の時刻の新しい順に <see cref="ItemLimit"/> 件まで（超えれば <c>truncated</c>）。
/// </summary>
public static class BackupListReader
{
    public const int ScanLimit = 5000, ItemLimit = 100, StatusLimitBytes = 64 * 1024, MarkerLimitBytes = 16 * 1024 * 1024;
    // BackupRunner が状態ファイルへ書く結果の固定語（busy は記録されない）。未知は failed に丸める。
    static readonly string[] ResultWords = [.. BackupManualRules.ResultWords, "failed-attempts-limit"];

    public static BackupListView? Read(string root)
    {
        try
        {
            root = Path.GetFullPath(root);
            var rootInfo = new DirectoryInfo(root);
            if (!rootInfo.Exists || rootInfo.LinkTarget is not null || (rootInfo.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            var named = new List<(string Name, string Kind, long At)>();
            var truncated = false;
            var scanned = 0;
            foreach (var entry in Directory.EnumerateDirectories(root))
            {
                if (++scanned > ScanLimit) { truncated = true; break; }
                var name = Path.GetFileName(entry);
                var kind = BackupNames.Auto.IsMatch(name) ? "auto" : BackupNames.Manual.IsMatch(name) ? "manual" : null;
                if (kind is null || StampTime(name) is not { } at) continue;
                named.Add((name, kind, at.ToUnixTimeSeconds()));
            }
            named.Sort((a, b) => a.At != b.At ? b.At.CompareTo(a.At) : string.CompareOrdinal(b.Name, a.Name));
            if (named.Count > ItemLimit) truncated = true;
            var items = new List<BackupListItem>();
            foreach (var (name, kind, at) in named.Take(ItemLimit))
            {
                var dir = new DirectoryInfo(Path.Combine(root, name));
                if (!dir.Exists || dir.LinkTarget is not null || (dir.Attributes & FileAttributes.ReparsePoint) != 0) continue; // リンクは辿らない・一覧に出さない
                var (verified, bytes) = Marker(dir.FullName);
                items.Add(new(kind, at, verified, verified ? bytes : null));
            }
            var (lastAuto, failures) = Status(root);
            return new BackupListView("ready", items, truncated, lastAuto, failures, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>その JST 日付の検証済みの自動があるか（一覧に載せた範囲ではなく、保存先の名前で判定する）。</summary>
    public static bool HasVerifiedAuto(string root, string date)
    {
        try
        {
            var prefix = "auto-" + date + "-";
            var n = 0;
            foreach (var d in Directory.EnumerateDirectories(root))
            {
                if (++n > ScanLimit) return false;
                var name = Path.GetFileName(d);
                if (name.StartsWith(prefix, StringComparison.Ordinal) && BackupNames.Auto.IsMatch(name) && new DirectoryInfo(d).LinkTarget is null && BackupRetention.IsVerified(d)) return true;
            }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static DateTimeOffset? StampTime(string name)
    {
        var i = name.IndexOf('T');
        return DateTimeOffset.TryParseExact(name.Substring(i - 8, 8 + 1 + 9), "yyyyMMdd'T'HHmmssfff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;
    }

    // BackupRetention.IsVerified と同じ規則（実ファイル・JSONで files の配列）に、サイズ（bytes）の読取を足した1回の読み。
    static (bool Verified, long? Bytes) Marker(string directory)
    {
        try
        {
            var marker = new FileInfo(Path.Combine(directory, "verified.json"));
            if (!marker.Exists || marker.LinkTarget is not null || (marker.Attributes & FileAttributes.ReparsePoint) != 0 || marker.Length > MarkerLimitBytes) return (false, null);
            using var doc = JsonDocument.Parse(File.ReadAllBytes(marker.FullName));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return (false, null);
            return (true, root.TryGetProperty("bytes", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt64(out var n) && n >= 0 ? n : null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return (false, null); }
    }

    static (BackupLastAuto? LastAuto, int Failures) Status(string root)
    {
        try
        {
            var file = new FileInfo(Path.Combine(root, "backup-status.json"));
            if (!file.Exists || file.LinkTarget is not null || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > StatusLimitBytes) return (null, 0);
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file.FullName));
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return (null, 0);
            var failures = r.TryGetProperty("consecutiveFailures", out var f) && f.ValueKind == JsonValueKind.Number && f.TryGetInt32(out var n) ? Math.Clamp(n, 0, 1_000_000) : 0;
            if (!r.TryGetProperty("lastAuto", out var a) || a.ValueKind != JsonValueKind.Object) return (null, failures);
            var word = a.TryGetProperty("result", out var w) && w.ValueKind == JsonValueKind.String && w.GetString() is { } s && ResultWords.Contains(s) ? s : "failed";
            long? at = a.TryGetProperty("at", out var t) && t.ValueKind == JsonValueKind.String && DateTimeOffset.TryParseExact(t.GetString(), "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when) ? when.ToUnixTimeSeconds() : null;
            long? bytes = word == "ok" && a.TryGetProperty("bytes", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt64(out var bn) && bn >= 0 ? bn : null;
            double? seconds = word == "ok" && a.TryGetProperty("seconds", out var sec) && sec.ValueKind == JsonValueKind.Number && sec.TryGetDouble(out var sn) && double.IsFinite(sn) && sn >= 0 ? sn : null;
            return (new BackupLastAuto(word, at, bytes, seconds), failures);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return (null, 0); }
    }
}

/// <summary>保管一覧の組み立て。保存先未構成は <c>disabled</c>、読めなければ <c>unavailable</c>。次回の自動実行は全体管理者だけ（時刻設定が全体管理者だけの権限のため）。</summary>
public sealed class BackupListService(ApplicationDbContext db, TimeProvider clock, IServiceProvider services)
{
    static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    public async Task<BackupListView> ReadAsync(bool isAdmin, CancellationToken ct)
    {
        if (services.GetService<BackupSettings>() is not { } settings) return new("disabled", [], false, null, 0, null);
        var view = await Task.Run(() => BackupListReader.Read(settings.Directory), ct);
        if (view is null) return new("unavailable", [], false, null, 0, null);
        if (!isAdmin) return view;
        int minutes;
        try
        {
            var row = await db.BackupSchedules.AsNoTracking().Where(s => s.Id == 1).Select(s => (int?)s.TimeOfDayMinutesJst).SingleOrDefaultAsync(ct);
            minutes = row is >= 0 and <= BackupScheduleRules.MaxMinutes ? row.Value : BackupScheduleRules.DefaultMinutes;
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException) { minutes = BackupScheduleRules.DefaultMinutes; }
        var jst = clock.GetUtcNow().ToOffset(Jst);
        var date = jst.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var done = await Task.Run(() => BackupListReader.HasVerifiedAuto(settings.Directory, date), ct);
        // 当日分が済んでいれば翌日の指定時刻、未作成なら当日の指定時刻（過ぎていれば次の周期で作る目安）。
        var day = new DateTimeOffset(jst.Year, jst.Month, jst.Day, 0, 0, 0, Jst).AddDays(done ? 1 : 0).AddMinutes(minutes);
        return view with { NextAuto = new BackupNextAuto(day.ToUnixTimeSeconds(), minutes, done) };
    }
}
