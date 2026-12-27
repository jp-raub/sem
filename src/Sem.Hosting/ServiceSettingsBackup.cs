using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
namespace Sem.Hosting;

/// <summary>1回の結果。<see cref="Stage"/>は固定語（ok／unchanged／busy／unavailable／space／read／write／verify／cancelled）。パス・例外本文は含めない。</summary>
public sealed record ServiceSettingsBackupOutcome(string Stage, string? Name, long Bytes);

/// <summary>
/// サービス管理の設定情報として書き出す表と、書き出さない列。設定を作る・直す・消す文（<see cref="ChangeStatement"/>）がこれらの表に触れたら、自動バックアップの合図にする。
/// 対象は「サービス管理」の各ページで編集する設定だけ：共通設定（サービス名・説明・保持日数・日次ダイジェスト時刻・プロフィール設問・サイトのテーマ設定）、イベントプリセット設定（イベントの雛形・演奏パート）、
/// 通知設定・メール文面（共通項目・文面）・メール送信設定（SMTP。パスワードは含めない）、バックアップの実行時刻。
/// 含めない：イベント・参加登録・利用者・プロフィールの回答・パスキー・受信箱・配信記録・監査・鍵・画像。個人ごとの通知の選び方（管理者ごとの受け取り方法）も、サービスの設定ではないので含めない。
/// </summary>
public static class ServiceSettingsBackupCatalog
{
    public const int Schema = 1;
    public static readonly string[] Tables = [
        "ServiceSettings", "SiteThemePreferences", "ThemeCatalogEntries", "ProfileQuestions",
        "PartPresetStates", "PartPresets", "EventPresetSections",
        "MailTemplates", "MailTemplateSettings", "MailSettingsRevisions", "MailSettingsState",
        "BackupSchedules"];
    /// <summary>値を書き出さない列（秘密）。値があれば固定語 <see cref="Omitted"/> に置き換え、無ければ null のまま書く。</summary>
    public static readonly (string Table, string Column)[] Redacted = [("MailSettingsRevisions", "ProtectedPassword")];
    public const string Omitted = "[omitted]";

    /// <summary>これらの表への INSERT／UPDATE／DELETE（EF の保存でも ExecuteUpdate でも同じ形）。</summary>
    public static readonly Regex ChangeStatement = new(
        @"\b(?:INSERT(?:\s+OR\s+\w+)?\s+INTO|UPDATE|DELETE\s+FROM)\s+""(?:" + string.Join("|", Tables) + @")""",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);
}

/// <summary>
/// サービス設定の自動バックアップを1件作る（<c>settings-*</c>）。<c>backup.lock</c> を保存先で取り、DBを読み取り専用で開いて1つのトランザクションで対象の表を読み、
/// <c>settings.json</c> に書く。直前の検証済みと内容が同じなら作らない（<c>unchanged</c>。同じ内容を何件も積まない）。<c>verified.json</c> を最後に付けて検証済みにする。
/// 作成のあと、7日を超えたものだけを消す。自動・手動・更新前・復元前・イベント単位には触れない。失敗した書きかけは、自分で作ったものなのでその場で消す。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class ServiceSettingsBackupWriter(ProductSettings product, BackupSettings backup, TimeProvider? clock = null, long freeSpaceMarginBytes = 8L * 1024 * 1024)
{
    public const string SettingsFile = "settings.json";
    static readonly TimeSpan RemnantAge = TimeSpan.FromHours(1);
    readonly TimeProvider time = clock ?? TimeProvider.System;
    /// <summary>失敗注入（検査用）。段階名（read／write／verify）に入る直前に呼ぶ。</summary>
    internal Action<string>? StageHook { get; set; }

    public Task<ServiceSettingsBackupOutcome> RunAsync(CancellationToken ct = default) => Task.Run(() => Run(ct), ct);

    /// <summary>変更が無くても、期限切れの整理と書きかけの掃除だけを行う（定期の見回し）。</summary>
    public Task<ServiceSettingsBackupOutcome> SweepAsync(CancellationToken ct = default) => Task.Run(() => Sweep(ct), ct);

    ServiceSettingsBackupOutcome Sweep(CancellationToken ct)
    {
        FileStream? held = null;
        try {
            ct.ThrowIfCancellationRequested();
            var root = Path.GetFullPath(backup.Directory);
            StorageLease.RejectLinks(root);
            if (!Directory.Exists(root)) return new("unavailable", null, 0);
            held = BackupRunner.TryLock(root);
            if (held is null) return new("busy", null, 0);
            Retain(root, null);
            return new("ok", null, 0);
        } catch (OperationCanceledException) { return new("cancelled", null, 0); }
        catch { return new("unavailable", null, 0); }
        finally { held?.Dispose(); }
    }

    ServiceSettingsBackupOutcome Run(CancellationToken ct)
    {
        var stage = "unavailable"; string? name = null; string? dir = null; long bytes = 0; FileStream? held = null;
        try {
            ct.ThrowIfCancellationRequested();
            var root = Path.GetFullPath(backup.Directory);
            StorageLease.RejectLinks(root);
            if (!Directory.Exists(root)) return new("unavailable", null, 0);
            held = BackupRunner.TryLock(root);
            if (held is null) return new("busy", null, 0);

            stage = "space";
            StorageLease.RejectLinks(product.Database);
            if (new DriveInfo(root).AvailableFreeSpace < new FileInfo(product.Database).Length + freeSpaceMarginBytes) throw new InvalidOperationException();

            stage = "read"; StageHook?.Invoke(stage);
            var (content, migrations) = Read(product.Database);
            var contentSha = Convert.ToHexStringLower(SHA256.HashData(content));
            if (LatestContentSha(root) == contentSha) { Retain(root, null); return new("unchanged", null, 0); }

            stage = "write"; StageHook?.Invoke(stage);
            var now = time.GetUtcNow();
            name = BackupNames.CreateServiceSettings(now);
            dir = Path.Combine(root, name);
            Directory.CreateDirectory(dir, SnapshotParts.PrivateDirectory);
            var file = Path.Combine(dir, SettingsFile);
            using (var output = SnapshotParts.CreateNew(file)) { output.Write(content); output.Flush(true); }

            stage = "verify"; StageHook?.Invoke(stage);
            var written = File.ReadAllBytes(file);
            if (!written.AsSpan().SequenceEqual(content)) throw new InvalidOperationException();
            using (var doc = JsonDocument.Parse(written)) if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidOperationException();

            stage = "mark";
            bytes = written.Length;
            using (var marker = SnapshotParts.CreateNew(Path.Combine(dir, "verified.json"))) {
                JsonSerializer.Serialize(marker, new {
                    schema = ServiceSettingsBackupCatalog.Schema, kind = "service-settings",
                    createdAt = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                    files = new[] { new { file = SettingsFile, sha256 = SnapshotParts.HashFile(file) } },
                    contentSha256 = contentSha, migrations, bytes
                });
                marker.Flush(true);
            }
            Retain(root, name);
            return new("ok", name, bytes);
        } catch (OperationCanceledException) {
            Discard(dir);
            return new("cancelled", name, bytes);
        } catch {
            // 例外本文・パスは出さない。自分で作った書きかけだけを消す（他の種類には触れない）。
            Discard(dir);
            return new(stage, null, 0);
        } finally { held?.Dispose(); }
    }

    // 期限切れ（7日超）と書きかけの整理。newName が無ければ、最新の検証済みを基準にする。
    void Retain(string root, string? newName)
    {
        try {
            var now = time.GetUtcNow();
            if (newName is null) newName = Verified(root).FirstOrDefault().Name;
            if (newName is not null) BackupRetention.ApplyServiceSettings(root, newName, now);
            BackupRetention.SweepServiceSettingsRemnants(root, RemnantAge, now);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { } // 整理の失敗で、作れたコピーを失敗にしない
    }

    static void Discard(string? dir)
    {
        try {
            if (dir is null || !Directory.Exists(dir) || !BackupNames.ServiceSettings.IsMatch(Path.GetFileName(dir)) || new DirectoryInfo(dir).LinkTarget is not null) return;
            File.Delete(Path.Combine(dir, "verified.json"));
            Directory.Delete(dir, true);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // 検証済みの settings-*（実ディレクトリ）を、名前の時刻の新しい順に。
    internal static List<(string Name, string Dir)> Verified(string root) =>
        Directory.EnumerateDirectories(root).Select(p => (Name: Path.GetFileName(p), Dir: p))
            .Where(x => BackupNames.ServiceSettings.IsMatch(x.Name) && new DirectoryInfo(x.Dir).LinkTarget is null && BackupRetention.IsVerified(x.Dir))
            .OrderByDescending(x => x.Name.Substring(9, 18), StringComparer.Ordinal).ThenByDescending(x => x.Name, StringComparer.Ordinal).ToList();

    static string? LatestContentSha(string root)
    {
        try {
            var latest = Verified(root).FirstOrDefault();
            if (latest.Name is null) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(latest.Dir, "verified.json")));
            return doc.RootElement.TryGetProperty("contentSha256", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>
    /// 対象の表を1つのトランザクションで読み、JSON（表名→行の配列。行は列名→値）にする。行は並べ替えて、同じ内容なら同じバイト列になるようにする。
    /// 時刻・名前は入れない（内容の比較に使うため）。BLOBは書かない（秘密の列は固定語に置き換え）。あわせて適用済みmigrationの一覧を返す。
    /// </summary>
    internal static (byte[] Content, string[] Migrations) Read(string database)
    {
        using var connection = new SqliteConnection(ProductStorage.ConnectionString(database, SqliteOpenMode.ReadOnly));
        connection.Open();
        using var tx = connection.BeginTransaction();
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, Readable)) {
            w.WriteStartObject();
            w.WriteNumber("schema", ServiceSettingsBackupCatalog.Schema);
            w.WriteStartObject("tables");
            foreach (var table in ServiceSettingsBackupCatalog.Tables) {
                var rows = new List<string>();
                using (var cmd = connection.CreateCommand()) {
                    cmd.Transaction = tx;
                    cmd.CommandText = "SELECT * FROM \"" + table + "\"";
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) rows.Add(Row(table, r));
                }
                rows.Sort(StringComparer.Ordinal);
                w.WriteStartArray(table);
                foreach (var row in rows) w.WriteRawValue(row);
                w.WriteEndArray();
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        var migrations = new List<string>();
        using (var cmd = connection.CreateCommand()) {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\"";
            using var r = cmd.ExecuteReader();
            while (r.Read()) migrations.Add(r.GetString(0));
        }
        return (stream.ToArray(), [.. migrations]);
    }

    // 日本語をそのまま書く（人が読める。HTMLには出さないファイルなので、文字を\u表記にしない）。
    static readonly JsonWriterOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static string Row(string table, SqliteDataReader r)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, Readable)) {
            w.WriteStartObject();
            for (var i = 0; i < r.FieldCount; i++) {
                var column = r.GetName(i);
                w.WritePropertyName(column);
                if (r.IsDBNull(i)) { w.WriteNullValue(); continue; }
                if (ServiceSettingsBackupCatalog.Redacted.Any(x => x.Table == table && x.Column == column)) { w.WriteStringValue(ServiceSettingsBackupCatalog.Omitted); continue; }
                switch (r.GetValue(i)) {
                    case long l: w.WriteNumberValue(l); break;
                    case double d when double.IsFinite(d): w.WriteNumberValue(d); break;
                    case string s: w.WriteStringValue(s); break;
                    case byte[]: w.WriteStringValue(ServiceSettingsBackupCatalog.Omitted); break; // 想定外のBLOBは書かない
                    default: w.WriteNullValue(); break;
                }
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}

/// <summary>保管一覧（読み取り専用）に出す1件。名前・パスは持たない。<see cref="At"/> はコピー名の時刻（UTC・UNIX秒）。</summary>
public sealed record ServiceSettingsBackupItem(long At, bool Verified, long? Bytes);

/// <summary>保存先直下の <c>settings-*</c>（リンクでない実ディレクトリ）を新しい順に読む。一覧は <see cref="ItemLimit"/> 件まで。</summary>
public static class ServiceSettingsBackupList
{
    public const int ItemLimit = 200, ScanLimit = 20000;

    /// <summary>読めなければ null。</summary>
    public static (IReadOnlyList<ServiceSettingsBackupItem> Items, bool Truncated)? Read(string root)
    {
        try {
            root = Path.GetFullPath(root);
            var info = new DirectoryInfo(root);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            var named = new List<(string Name, long At)>(); var truncated = false; var scanned = 0;
            foreach (var d in Directory.EnumerateDirectories(root)) {
                if (++scanned > ScanLimit) { truncated = true; break; }
                var name = Path.GetFileName(d);
                if (!BackupNames.ServiceSettings.IsMatch(name)) continue;
                if (!DateTimeOffset.TryParseExact(name.Substring(9, 18), "yyyyMMdd'T'HHmmssfff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)) continue;
                named.Add((name, t.ToUnixTimeSeconds()));
            }
            named.Sort((a, b) => a.At != b.At ? b.At.CompareTo(a.At) : string.CompareOrdinal(b.Name, a.Name));
            if (named.Count > ItemLimit) truncated = true;
            var items = new List<ServiceSettingsBackupItem>();
            foreach (var (name, at) in named.Take(ItemLimit)) {
                var dir = new DirectoryInfo(Path.Combine(root, name));
                if (!dir.Exists || dir.LinkTarget is not null || (dir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var verified = BackupRetention.IsVerified(dir.FullName);
                long? bytes = null;
                if (verified) {
                    try {
                        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir.FullName, "verified.json")));
                        if (doc.RootElement.TryGetProperty("bytes", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt64(out var n) && n >= 0) bytes = n;
                    } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
                }
                items.Add(new(at, verified, bytes));
            }
            return (items, truncated);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}
