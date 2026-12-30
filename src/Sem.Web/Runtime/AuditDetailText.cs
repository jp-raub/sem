using System.Globalization;
using System.Text;
namespace Sem.Web.Runtime;

/// <summary>
/// <c>Audits.Detail</c>（N04）へ入れる要約の部品。サーバーが組み立てた短い日本語だけを作り、利用者の入力をそのまま入れない。
/// 名称（表示名・タイトル）は制御文字などを除き最大40字、全体は1000字以内（超過は「…ほかN件」）。
/// </summary>
internal static class AuditDetailText
{
    public const int NameMax = 40, ReasonMax = 100, DetailMax = 1000;

    /// <summary>名称：制御・書式・行／段落区切りを除き、前後の空白を除いて最大40字（サロゲート対を割らない）。空は <paramref name="empty"/>。</summary>
    public static string Name(string? name, string empty = "（無題）") => Clean(name, NameMax, empty);

    /// <summary>登録解除などの理由：<see cref="Name"/> と同じ整形で最大100字。空は <paramref name="empty"/>。</summary>
    public static string Reason(string? reason, string empty = "（理由なし）") => Clean(reason, ReasonMax, empty);

    /// <summary>状態データ（<c>Audits.BeforeState</c>／<c>AfterState</c>）の文字列値用：<see cref="Name"/> と同じ整形で、改行は空白1つにして最大 <paramref name="max"/> 字。空は空文字。</summary>
    public static string Text(string? value, int max) => Clean(value?.Replace('\r', ' ').Replace('\n', ' '), max, "");

    /// <summary>見えない結合文字（U+034F・異体字選択子 U+FE00〜FE0F／U+E0100〜E01EF・囲み記号 Me）。メール設定の承認の理由（<c>MailSettingsRules.Hidden</c>）と同じ式（静的検査で一致を固定）。</summary>
    internal static bool Hidden(Rune r) =>
        r.Value == 0x34F || r.Value is >= 0xFE00 and <= 0xFE0F || r.Value is >= 0xE0100 and <= 0xE01EF || Rune.GetUnicodeCategory(r) == UnicodeCategory.EnclosingMark;

    static string Clean(string? name, int max, string empty)
    {
        var sb = new StringBuilder();
        foreach (var r in (name ?? "").EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(r);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse or UnicodeCategory.Surrogate || Hidden(r)) continue;
            sb.Append(r.ToString());
        }
        var clean = sb.ToString().Trim();
        if (clean.Length == 0) return empty;
        var elements = new List<string>();
        var en = StringInfo.GetTextElementEnumerator(clean);
        while (en.MoveNext() && elements.Count < max + 1) elements.Add((string)en.Current);
        return elements.Count <= max ? clean : string.Concat(elements.Take(max)) + "…";
    }

    /// <summary>複数の部分は「；」区切り。全体を1000字以内に収め、超過分は「…ほかN件」。</summary>
    public static string Summary(params string[] parts)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < parts.Length; i++)
        {
            var piece = (i == 0 ? "" : "；") + parts[i];
            var tail = "；…ほか" + (parts.Length - i) + "件";
            if (sb.Length + piece.Length + (i < parts.Length - 1 ? tail.Length : 0) > DetailMax)
            {
                if (i == 0) return parts[0][..(DetailMax - 1)] + "…";
                return sb + tail;
            }
            sb.Append(piece);
        }
        return sb.ToString();
    }
}
