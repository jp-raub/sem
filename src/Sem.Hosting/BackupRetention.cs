using System.Text.Json;
using System.Text.RegularExpressions;
namespace Sem.Hosting;

/// <summary>保持の結果。<see cref="Result"/>は固定語（ok／clock-rewind／delete-failed／scan-failed）。パス・例外本文は含めない。</summary>
public sealed record RetentionResult(string Result, int Deleted, int Failed, int Skipped);

/// <summary>
/// バックアップ先の保持（設計7章）。自動は検証済みの新しい7件を残す。手動は別枠で件数上限を持たず、作成から<see cref="DefaultManualRetentionDays"/>日を超えた検証済みだけを消す（最新の検証済み1件は期限後も残す）。
/// 対象は保存先直下の実ディレクトリで、名前が自動／手動の形式に一致し、<c>verified.json</c>（JSONで<c>files</c>あり）を持つものだけ。
/// 未検証の残骸・形式外・リンク・通常ファイル・<c>pre-restore-*</c>は数えず、触れない。<see cref="BackupRunner"/>が<c>backup.lock</c>を保持している間に呼ぶ。
/// migration適用前の <c>pre-migrate-*</c> は別の入口 <see cref="ApplyPreMigrate"/> だけが扱う（<see cref="Apply"/> は触れない）。
/// </summary>
public static class BackupRetention
{
    public const int DefaultKeepAuto = 7;
    /// <summary>手動の保持日数（作成から。件数上限なし）。コピー名の時刻と現在時刻で判定し、これを超えたものだけ消す。</summary>
    public const int DefaultManualRetentionDays = 180;

    /// <summary>残骸（検証済みでない名前形式のコピー）がこの件数以上あれば、新しい作成をしない（設計書7.2-5・<c>failed-attempts-limit</c>）。</summary>
    public const int DefaultRemnantLimit = 3;

    /// <summary>保存先の残骸の件数（名前形式に一致し、リンクでなく、検証済みでないディレクトリ）。</summary>
    public static int CountRemnants(string root) =>
        Directory.EnumerateDirectories(root).Count(d => BackupNames.IsBackupName(Path.GetFileName(d)) && new DirectoryInfo(d).LinkTarget is null && !IsVerified(d));

    public static bool IsVerified(string directory)
    {
        try {
            var marker = new FileInfo(Path.Combine(directory, "verified.json"));
            if (!marker.Exists || marker.LinkTarget is not null || (marker.Attributes & FileAttributes.ReparsePoint) != 0 || marker.Length > 16 * 1024 * 1024) return false;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(marker.FullName));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    // 名前の時刻部（yyyyMMddTHHmmssfff）。形式は呼び出し前に正規表現で検証済み。
    private static string Stamp(string name) { var i = name.IndexOf('T'); return name.Substring(i - 8, 8 + 1 + 9); }

    // 名前の時刻部をUTCとして読む。読めなければnull（期限判定では消さない側に倒す）。
    private static DateTimeOffset? StampTime(string name) =>
        DateTimeOffset.TryParseExact(Stamp(name), "yyyyMMdd'T'HHmmssfff", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var t) ? t : null;

    private static bool IsRealDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        return info.Exists && info.LinkTarget is null && (info.Attributes & FileAttributes.ReparsePoint) == 0;
    }

    private static bool ContainsLink(string dir)
    {
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly)) {
            if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0) return true;
            if (entry is DirectoryInfo child && ContainsLink(child.FullName)) return true;
        }
        return false;
    }

    /// <summary>今回作った<paramref name="newName"/>が検証済みになった後に呼ぶ。同じ種類の枠だけを整理する（別の種類には触れない）。</summary>
    public static RetentionResult Apply(string root, string newName, BackupKind kind, int keepAuto, int manualRetentionDays, DateTimeOffset now, Action<string>? beforeDelete = null)
    {
        int deleted = 0, failed = 0, skipped = 0;
        try {
            root = Path.GetFullPath(root);
            StorageLease.RejectLinks(root);
            var regex = kind == BackupKind.Auto ? BackupNames.Auto : BackupNames.Manual;
            var keep = Math.Max(1, keepAuto); // 最新の検証済みは必ず残す
            var verified = Directory.EnumerateDirectories(root)
                .Select(p => Path.GetFileName(p)).Where(n => regex.IsMatch(n) && IsRealDirectory(Path.Combine(root, n)) && IsVerified(Path.Combine(root, n)))
                .OrderByDescending(n => Stamp(n), StringComparer.Ordinal).ThenByDescending(n => n, StringComparer.Ordinal).ToList();
            if (!verified.Contains(newName)) return new("ok", 0, 0, 0); // 今回分が検証済みでなければ何も消さない
            // 時計の巻き戻り：同じ種類に今回より新しい時刻があれば、今回分を最古と誤認して消さないよう整理しない。
            if (verified.Any(n => n != newName && string.CompareOrdinal(Stamp(n), Stamp(newName)) > 0)) return new("clock-rewind", 0, 0, 0);
            // 手動：件数ではなく、名前の時刻から日数を超えたものだけが対象。最新の検証済み1件（verified[0]）は期限後も残す。
            var expired = new List<string>();
            if (kind == BackupKind.Auto) expired.AddRange(verified.Skip(keep));
            else {
                var limit = TimeSpan.FromDays(Math.Max(1, manualRetentionDays));
                foreach (var n in verified.Skip(1)) if (StampTime(n) is { } t && now - t > limit) expired.Add(n);
            }
            foreach (var name in expired) {
                if (name == newName) continue;
                switch (Delete(root, name, regex, beforeDelete)) { case 1: deleted++; break; case 0: skipped++; break; default: failed++; break; }
            }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) {
            return new("scan-failed", deleted, failed, skipped);
        }
        return new(failed > 0 ? "delete-failed" : "ok", deleted, failed, skipped);
    }

    /// <summary>
    /// 適用に成功した後に、今回の適用前バックアップ<paramref name="newName"/>を指定して呼ぶ。検証済みの <c>pre-migrate-*</c> の実ディレクトリだけを名前の時刻の新しい順に
    /// <paramref name="keep"/>件残して消す（更新の流れの見直し 3.1）。他の接頭辞・形式外・未検証・リンク・通常ファイルは数えず、触れない。
    /// </summary>
    public static RetentionResult ApplyPreMigrate(string root, string newName, int keep, Action<string>? beforeDelete = null) =>
        KeepNewest(root, newName, keep, BackupNames.PreMigrate, beforeDelete);

    /// <summary>
    /// イベント単位の自動スナップショット <c>event-auto-*</c>（設計 EVENT-BACKUP-ROLLBACK-DESIGN 4.4-5）の保持。検証済みの新しい<paramref name="keep"/>件（全体の <c>auto-*</c> と同じ世代数）を残す。
    /// 時計の巻き戻り・最新保護・リンク拒否は <see cref="ApplyPreMigrate"/> と同じ規則。<c>auto-*</c> など他の名前には触れない。
    /// </summary>
    public static RetentionResult ApplyEventAuto(string root, string newName, int keep, Action<string>? beforeDelete = null) =>
        KeepNewest(root, newName, keep, BackupNames.EventAuto, beforeDelete);

    /// <summary>イベント単位の自動スナップショットの残骸（名前形式に一致し、リンクでなく、検証済みでないディレクトリ）。全体の残骸（<see cref="CountRemnants"/>）には含めない。</summary>
    public static int CountEventRemnants(string root) => CountEventRemnants(root, BackupNames.EventAuto);

    /// <summary>指定した形式（<c>event-auto-*</c>／<c>event-manual-*</c>）の残骸の件数。</summary>
    public static int CountEventRemnants(string root, Regex shape) =>
        Directory.EnumerateDirectories(root).Count(d => shape.IsMatch(Path.GetFileName(d)) && new DirectoryInfo(d).LinkTarget is null && !IsVerified(d));

    /// <summary>
    /// イベント単位の手動スナップショット <c>event-manual-*</c> の保持（Q25=A）。件数上限なし。名前の時刻から<paramref name="days"/>日を超えた検証済みだけを消し、最新の検証済み1件は期限後も残す。
    /// 時計の巻き戻り・リンク拒否は <see cref="ApplyEventAuto"/> と同じ。<c>manual-*</c> など他の名前には触れない。
    /// </summary>
    public static RetentionResult ApplyEventManual(string root, string newName, int days, DateTimeOffset now, Action<string>? beforeDelete = null) =>
        ApplyEventDays(root, newName, days, now, BackupNames.EventManual, beforeDelete);

    /// <summary>ロールバック直前の退避 <c>event-prerb-*</c> の保持（設計 EVENT-ROLLBACK-EXECUTE 4.3）。手動と同じ規則（作成から<paramref name="days"/>日・最新の検証済み1件は残す）。</summary>
    public static RetentionResult ApplyEventPreRollback(string root, string newName, int days, DateTimeOffset now, Action<string>? beforeDelete = null) =>
        ApplyEventDays(root, newName, days, now, BackupNames.EventPreRollback, beforeDelete);

    /// <summary>サービス設定の自動バックアップ <c>settings-*</c> の保持日数（件数の上限なし）。</summary>
    public const int ServiceSettingsDays = 7;

    /// <summary>
    /// サービス設定の自動バックアップ <c>settings-*</c> の保持：名前の時刻から<see cref="ServiceSettingsDays"/>日を超えた検証済みを消す（「最大7日分」の指定どおり、最新の1件でも期限後は残さない）。
    /// <c>auto-*</c>・<c>manual-*</c>・<c>pre-*</c>・<c>event-*</c> など他の名前には触れない。リンク・形式外・未検証は触れない（未検証は <see cref="SweepServiceSettingsRemnants"/>）。
    /// </summary>
    public static RetentionResult ApplyServiceSettings(string root, DateTimeOffset now, Action<string>? beforeDelete = null)
    {
        int deleted = 0, failed = 0, skipped = 0;
        try {
            root = Path.GetFullPath(root);
            StorageLease.RejectLinks(root);
            var limit = TimeSpan.FromDays(ServiceSettingsDays);
            var expired = Directory.EnumerateDirectories(root).Select(p => Path.GetFileName(p))
                .Where(n => BackupNames.ServiceSettings.IsMatch(n) && IsRealDirectory(Path.Combine(root, n)) && IsVerified(Path.Combine(root, n)) && StampTime(n) is { } t && now - t > limit).ToList();
            foreach (var name in expired)
                switch (Delete(root, name, BackupNames.ServiceSettings, beforeDelete)) { case 1: deleted++; break; case 0: skipped++; break; default: failed++; break; }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) {
            return new("scan-failed", deleted, failed, skipped);
        }
        return new(failed > 0 ? "delete-failed" : "ok", deleted, failed, skipped);
    }

    /// <summary>書きかけで残った <c>settings-*</c>（検証済みでない）を、作成から<paramref name="minAge"/>を過ぎたものだけ消す。作成中のものに触れないための猶予。消した件数を返す。</summary>
    public static int SweepServiceSettingsRemnants(string root, TimeSpan minAge, DateTimeOffset now, Action<string>? beforeDelete = null)
    {
        var deleted = 0;
        try {
            root = Path.GetFullPath(root);
            StorageLease.RejectLinks(root);
            foreach (var name in Directory.EnumerateDirectories(root).Select(p => Path.GetFileName(p)).Where(n => BackupNames.ServiceSettings.IsMatch(n)).ToList()) {
                var dir = Path.Combine(root, name);
                if (!IsRealDirectory(dir) || IsVerified(dir) || StampTime(name) is not { } t || now - t <= minAge) continue;
                if (Delete(root, name, BackupNames.ServiceSettings, beforeDelete) == 1) deleted++;
            }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        return deleted;
    }

    static RetentionResult ApplyEventDays(string root, string newName, int days, DateTimeOffset now, Regex shape, Action<string>? beforeDelete)
    {
        int deleted = 0, failed = 0, skipped = 0;
        try {
            root = Path.GetFullPath(root);
            StorageLease.RejectLinks(root);
            var verified = Directory.EnumerateDirectories(root)
                .Select(p => Path.GetFileName(p)).Where(n => shape.IsMatch(n) && IsRealDirectory(Path.Combine(root, n)) && IsVerified(Path.Combine(root, n)))
                .OrderByDescending(n => Stamp(n), StringComparer.Ordinal).ThenByDescending(n => n, StringComparer.Ordinal).ToList();
            if (!verified.Contains(newName)) return new("ok", 0, 0, 0);
            if (verified.Any(n => n != newName && string.CompareOrdinal(Stamp(n), Stamp(newName)) > 0)) return new("clock-rewind", 0, 0, 0);
            var limit = TimeSpan.FromDays(Math.Max(1, days));
            foreach (var name in verified.Skip(1)) {
                if (name == newName || StampTime(name) is not { } t || now - t <= limit) continue;
                switch (Delete(root, name, shape, beforeDelete)) { case 1: deleted++; break; case 0: skipped++; break; default: failed++; break; }
            }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) {
            return new("scan-failed", deleted, failed, skipped);
        }
        return new(failed > 0 ? "delete-failed" : "ok", deleted, failed, skipped);
    }

    private static RetentionResult KeepNewest(string root, string newName, int keep, Regex shape, Action<string>? beforeDelete)
    {
        int deleted = 0, failed = 0, skipped = 0;
        try {
            root = Path.GetFullPath(root);
            StorageLease.RejectLinks(root);
            var verified = Directory.EnumerateDirectories(root)
                .Select(p => Path.GetFileName(p)).Where(n => shape.IsMatch(n) && IsRealDirectory(Path.Combine(root, n)) && IsVerified(Path.Combine(root, n)))
                .OrderByDescending(n => Stamp(n), StringComparer.Ordinal).ThenByDescending(n => n, StringComparer.Ordinal).ToList();
            if (!verified.Contains(newName)) return new("ok", 0, 0, 0); // 今回分が検証済みでなければ何も消さない
            if (verified.Any(n => n != newName && string.CompareOrdinal(Stamp(n), Stamp(newName)) > 0)) return new("clock-rewind", 0, 0, 0);
            foreach (var name in verified.Skip(Math.Max(1, keep))) {
                if (name == newName) continue;
                switch (Delete(root, name, shape, beforeDelete)) { case 1: deleted++; break; case 0: skipped++; break; default: failed++; break; }
            }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) {
            return new("scan-failed", deleted, failed, skipped);
        }
        return new(failed > 0 ? "delete-failed" : "ok", deleted, failed, skipped);
    }

    /// <summary>管理者の操作で1件を消す（<see cref="BackupCatalog.Delete"/>）。判定は期限切れの削除と同じ（保存先の直下の実ディレクトリ・リンクなし）。1＝削除　0＝触れなかった　-1＝失敗。</summary>
    public static int DeleteOne(string root, string name, Regex shape) => Delete(root, name, shape, null);

    // 1：削除した　0：リンクを含む／実体が変わっていて触れなかった　-1：削除に失敗
    private static int Delete(string root, string name, Regex shape, Action<string>? beforeDelete)
    {
        try {
            var path = Path.GetFullPath(Path.Combine(root, name));
            // 保存先の直下の実ディレクトリ（リンクなし・範囲内）であることを、削除の直前にもう一度確かめる。
            if (Path.GetDirectoryName(path) != root || Path.GetFileName(path) != name || !shape.IsMatch(name)) return 0;
            StorageLease.RejectLinks(path);
            if (!IsRealDirectory(path) || ContainsLink(path)) return 0;
            beforeDelete?.Invoke(name);
            // 先に印を消す。途中で失敗しても、半端なコピーが検証済みに見えることはない（残骸として残る）。
            File.Delete(Path.Combine(path, "verified.json"));
            Directory.Delete(path, true);
            return 1;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return -1; }
    }
}
