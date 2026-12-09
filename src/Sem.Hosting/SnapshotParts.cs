using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sem.Web.Data;
namespace Sem.Hosting;

// 起動時保全（ProductStorage）と日次バックアップ（BackupRunner）が共有する、DB＋鍵のコピーの作成・検証部品。
// 起動時保全の挙動は変えない：検査の内容・順序・例外は従来のProductStorage.OpenAsyncと同じで、呼び出し側が段階ごとに使う。
internal static class SnapshotParts
{
    internal const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    internal const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // 鍵ディレクトリ直下の鍵ファイル一覧（1〜256件・.xml・1MiB以下・リンク不可）。条件外はInvalidOperationException。
    internal static string[] ListKeyFiles(string keysDirectory)
    {
        var keys = Directory.GetFileSystemEntries(keysDirectory);
        if (keys.Length == 0 || keys.Length > 256 || keys.Any(p => !File.Exists(p) || Path.GetExtension(p) != ".xml" || new FileInfo(p).Length > 1024 * 1024))
            throw new InvalidOperationException();
        foreach (var key in keys) StorageLease.RejectLinks(key);
        return keys;
    }

    internal static FileStream CreateNew(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        return new(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = PrivateFile });
    }

    internal static async Task CopyKeysAsync(string[] keys, string destination, CancellationToken ct)
    {
        foreach (var key in keys) {
            using var source = File.OpenRead(key);
            using var target = CreateNew(Path.Combine(destination, Path.GetFileName(key)));
            await source.CopyToAsync(target, ct);
        }
    }

    // コピー側の鍵XMLが読め、key要素を持つこと（外部参照・DTDは禁止）。
    internal static void RequireKeyElement(string keysDirectory)
    {
        bool hasKey = false;
        foreach (var key in Directory.GetFiles(keysDirectory)) {
            using var xml = System.Xml.XmlReader.Create(key, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
            var document = System.Xml.Linq.XDocument.Load(xml);
            hasKey |= document.Root?.Name.LocalName == "key";
        }
        if (!hasKey) throw new InvalidOperationException();
    }

    // コピー上で鍵リング・適用済みmigration（既知の一覧と完全一致）を検証する。続けて呼び出し側の追加処理（起動時保全の初期化器など）を同じ範囲で実行する。
    // 未適用migrationは原DBへ適用せず拒否する。適用済みIDの一覧を返す。
    // allowPending（migration適用前のバックアップ pre-migrate-* だけ）：適用済みが既知一覧の空でない先頭一致であればよい（未適用分があってよい）。
    internal static async Task<string[]> VerifyCopyAsync(string copy, string keysDirectory, SqliteOpenMode mode,
        Func<ApplicationDbContext, Task>? afterMigrations, CancellationToken ct, bool allowPending = false)
    {
        var services = new ServiceCollection(); services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(ProductStorage.ConnectionString(copy, mode)));
        services.AddDataProtection().SetApplicationName(Sem.Authentication.AuthenticationPipeline.ProtectionApplicationName).PersistKeysToFileSystem(new DirectoryInfo(keysDirectory)).DisableAutomaticKeyGeneration();
        services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        try {
            var ring = scope.ServiceProvider.GetRequiredService<IKeyManager>().GetAllKeys();
            if (ring.Count == 0 || ring.Any(k => k.CreateEncryptor() is null)) throw new InvalidOperationException();
        } catch (Exception e) when (e is NullReferenceException or ArgumentException or FormatException or CryptographicException or InvalidOperationException) {
            // 標準鍵parserが欠損descriptorを例外化しても、配置値や鍵XMLは診断へ出さない。
            throw new InvalidOperationException("SEM_PRODUCT_INVALID_KEY_RING");
        }
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var known = db.Database.GetMigrations().ToArray();
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        if (known.Length == 0) throw new InvalidOperationException();
        if (allowPending ? applied.Length == 0 || applied.Length > known.Length || !known.Take(applied.Length).SequenceEqual(applied, StringComparer.Ordinal)
                         : !known.SequenceEqual(applied, StringComparer.Ordinal)) throw new InvalidOperationException();
        if (afterMigrations is not null) await afterMigrations(db);
        return applied;
    }

    internal static string HashFile(string path) { using var stream = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(stream)); }
}
