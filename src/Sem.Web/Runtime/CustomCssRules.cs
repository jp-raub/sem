using System.Text.RegularExpressions;
namespace Sem.Web.Runtime;

/// <summary>
/// 画面CSSの上書き（管理者のサイト全体・利用者の自分の画面）の保存前検査。生のCSSを受け取るため、外部への読み込み・実行・難読化に使える記法を拒否する。
/// 返すのは固定コードだけで、入力の断片は返さない。許すのは通常の宣言と <c>@media</c>・<c>@supports</c>・<c>@keyframes</c> だけ。
/// <c>!important</c> は使えない（アプリ側の保護規則を上書きさせないため）。バックスラッシュによる文字の組み立ても拒否する。
/// </summary>
public static class CustomCssRules
{
    public const int MaxLength = 16384;
    public static readonly string[] Codes = ["size", "control", "escape", "markup", "comment", "url", "import", "at-rule", "script", "important", "braces", "quote"];

    static readonly Regex Comments = new(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex AtRule = new(@"@([a-z-]*)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex Important = new(@"!\s*important", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.IgnoreCase);
    /// <summary>IEの <c>behavior:</c>（<c>scroll-behavior</c> などは除く）。</summary>
    static bool HasBehavior(string tight)
    {
        for (var i = tight.IndexOf("behavior:", StringComparison.Ordinal); i >= 0; i = tight.IndexOf("behavior:", i + 1, StringComparison.Ordinal))
            if (i == 0 || !(char.IsAsciiLetter(tight[i - 1]) || tight[i - 1] == '-')) return true;
        return false;
    }
    static readonly string[] AllowedAtRules = ["media", "supports", "keyframes"];
    // 外部の資源を読み込む関数（空白・コメントを除いた小文字で照合）。
    static readonly string[] Loaders = ["url(", "src(", "image(", "image-set(", "cross-fade(", "element(", "paint(", "-webkit-image-set(", "-webkit-cross-fade("];
    static readonly string[] Scripts = ["expression(", "-moz-binding", "javascript:", "vbscript:", "data:", "@charset"];

    /// <summary>問題がなければnull。あれば <see cref="Codes"/> のいずれか。</summary>
    public static string? Validate(string css)
    {
        if (css.Length > MaxLength) return "size";
        foreach (var ch in css)
            if (char.IsControl(ch) && ch is not ('\n' or '\r' or '\t')) return "control";
        if (css.Contains('\\')) return "escape";
        if (css.Contains('<')) return "markup";
        var stripped = Comments.Replace(css, "");
        if (stripped.Contains("/*") || stripped.Contains("*/")) return "comment";   // 閉じていない・対にならないコメント
        var plain = Comments.Replace(css, " ");
        var tight = Whitespace.Replace(plain, "").ToLowerInvariant();
        if (tight.Contains("@import")) return "import";
        if (Loaders.Any(tight.Contains)) return "url";
        if (Scripts.Any(tight.Contains) || HasBehavior(tight)) return "script";
        if (Important.IsMatch(plain)) return "important";
        foreach (Match m in AtRule.Matches(plain.ToLowerInvariant()))
            if (!AllowedAtRules.Contains(m.Groups[1].Value) && !(m.Groups[1].Value.StartsWith('-') && m.Groups[1].Value.EndsWith("keyframes"))) return "at-rule";
        var depth = 0;
        foreach (var ch in plain)
        {
            if (ch == '{') depth++;
            else if (ch == '}' && --depth < 0) return "braces";
        }
        if (depth != 0) return "braces";
        if (plain.Count(c => c == '"') % 2 != 0 || plain.Count(c => c == '\'') % 2 != 0) return "quote";
        return null;
    }
}
