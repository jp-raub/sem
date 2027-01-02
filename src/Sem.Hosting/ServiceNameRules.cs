using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
namespace Sem.Hosting;

/// <summary>
/// サービス名（運用者が決める、利用者に見せる名前。「SEM」はアプリの名前）の入力規則。初回設定・共通設定の保存・メールへの差し込みが同じ規則を使う。
/// 前後の空白を除いて1〜60字（文字数はUnicodeの1文字を1とする）。メール・Pushの件名にも入るため、制御文字・書式文字・孤立サロゲート・URL・<c>{{</c>・<c>}}</c> は不可。
/// </summary>
public static class ServiceNameRules
{
    public const int Max = 60;

    /// <summary>規則を通る値（前後の空白を除いたもの）。外れたら null（値はどこへも出さない）。</summary>
    public static string? Normalize(string? value)
    {
        if (value is null || !Clean(value)) return null;
        var name = value.Trim();
        return name.Length == 0 || Length(name) > Max || name.Contains("{{", StringComparison.Ordinal) || name.Contains("}}", StringComparison.Ordinal) || ContainsUrl(name) ? null : name;
    }

    public static bool Clean(string s)
    {
        for (var i = 0; i < s.Length;)
        {
            if (Rune.DecodeFromUtf16(s.AsSpan(i), out var rune, out var consumed) != OperationStatus.Done) return false;
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or
                UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) return false;
            i += consumed;
        }
        return true;
    }

    public static int Length(string s) => s.EnumerateRunes().Count();

    static readonly Regex Scheme = new(@"(?<![a-z0-9])(https?|ftps?|sftp|file|javascript|vbscript|data|mailto|blob)\s*:", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly Regex Www = new(@"(?<![a-z0-9])www\s*\.", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly Regex HostPath = new(@"(?<![a-z0-9@._-])[a-z0-9][a-z0-9-]*(\.[a-z0-9-]+)*\.[a-z]{2,}/", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>メールに載せる文字列がURLを含むか（Q38=A）。全角・ゼロ幅文字の挿入で回避させない。</summary>
    public static bool ContainsUrl(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormKC))
        {
            var category = char.GetUnicodeCategory(c);
            if (category is UnicodeCategory.Format or UnicodeCategory.Control && c is not ('\n' or '\r' or '\t')) continue; // ゼロ幅文字などの挿入で回避させない
            sb.Append(char.ToLowerInvariant(c));
        }
        var s = sb.ToString();
        return s.Contains("://", StringComparison.Ordinal) || Scheme.IsMatch(s) || Www.IsMatch(s) || HostPath.IsMatch(s);
    }
}
