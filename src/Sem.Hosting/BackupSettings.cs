namespace Sem.Hosting;

// 日次バックアップの保存先（SEM_BACKUP_DIRECTORY、コンテナ内の通常 /backup）。未設定なら機能全体が無効（null）。
// demoでは設定されていれば混在として拒否する。DB・鍵・起動時保全先とは互いに内外に置かない。
public sealed record BackupSettings(string Directory)
{
    public const string VariableName = "SEM_BACKUP_DIRECTORY";

    public static BackupSettings? Load(Func<string, string?> env, ProductSettings? product)
    {
        var raw = env(VariableName);
        if (raw is null) return null;
        if (product is null) throw new InvalidOperationException("SEM_PRODUCT_MIXED_CONFIGURATION");
        try {
            // 相対パス・制御文字・空は拒否。".." などは正規化した上で下の内外検査にかける。
            if (raw.Length == 0 || !Path.IsPathFullyQualified(raw) || raw.Any(char.IsControl)) throw new ArgumentException();
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            var data = Path.GetDirectoryName(product.Database)!;
            var others = new[] { data, product.Database, product.Authentication.KeysDirectory, product.BackupDirectory };
            if (directory == Path.GetPathRoot(directory) || others.Any(o => Within(directory, o) || Within(o, directory))) throw new ArgumentException();
            return new(directory);
        } catch (Exception e) when (e is ArgumentException or NotSupportedException) {
            throw new InvalidOperationException("SEM_PRODUCT_INVALID_CONFIGURATION");
        }
    }

    static bool Within(string a, string b) => a == b || a.StartsWith(b.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}
