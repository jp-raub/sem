using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Sem.Web.Runtime;

/// <summary>
/// <c>Audits.BeforeState</c>／<c>AfterState</c>（操作履歴の「操作前・操作後の状態データ」）の組み立て。
/// 呼び出し側が項目名と値の組を渡し、サーバーが <b>キーの順を保った1段のJSONオブジェクト</b>へ整える（値は文字列・数値・真偽・文字列の配列・null）。
/// 守ること：①秘密に当たる項目名（パスワード・トークン・鍵・ハッシュ・資格情報・メール・アドレスなど）は渡せない（渡すとプログラムの誤りとして例外）。
/// ②文字列は制御・書式文字・行／段落区切りを除き、改行は空白にし、1値500字まで。③全体は4000字以内（超えるときは長い値から順に短くし、それでも収まらなければ「内容が長すぎるため記録していません」の1項目だけ）。
/// 利用者の入力をそのまま入れるのは、管理者が編集する設定の本文（サービス名・文面など）に限る。私的回答・自由コメント本文・削除済みユーザーの個人情報は渡さない。
/// </summary>
public static class AuditState
{
    public const int Max = 4000, ValueMax = 500;
    public const string TooLong = "内容が長すぎるため記録していません";

    static readonly Regex Forbidden = new("pass(word|phrase)?|secret|token|hash|credential|cookie|api.?key|private.?key|e-?mail|address|smtp.?user", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>項目名と値から状態データを作る。項目が無ければ null（新規作成の「操作前」・削除の「操作後」）。</summary>
    public static string? Build(params (string Key, object? Value)[] fields)
    {
        if (fields.Length == 0) return null;
        foreach (var (key, _) in fields)
            if (string.IsNullOrWhiteSpace(key) || Forbidden.IsMatch(key)) throw new ArgumentException("状態データへ入れられない項目名です：" + key, nameof(fields));
        for (var limit = ValueMax; limit >= 20; limit /= 2)
        {
            var json = Serialize(fields, limit);
            if (json.Length <= Max) return json;
        }
        return Serialize([("注記", TooLong)], ValueMax);
    }

    static string Serialize((string Key, object? Value)[] fields, int limit)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) // 日本語を \\uXXXX にせず、4000字の上限へ余裕を持たせる。保存値は読取時にJSONとして解析し、画面へは文字として出す
        {
            w.WriteStartObject();
            foreach (var (key, value) in fields)
            {
                w.WritePropertyName(AuditDetailText.Text(key, 60));
                switch (value)
                {
                    case null: w.WriteNullValue(); break;
                    case bool b: w.WriteBooleanValue(b); break;
                    case int i: w.WriteNumberValue(i); break;
                    case long l: w.WriteNumberValue(l); break;
                    case IEnumerable<string> list:
                        w.WriteStartArray();
                        foreach (var item in list.Take(50)) w.WriteStringValue(AuditDetailText.Text(item, limit));
                        w.WriteEndArray();
                        break;
                    default: w.WriteStringValue(AuditDetailText.Text(value.ToString(), limit)); break;
                }
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>保存済みの状態データを、読取時にも防御して返す（JSONのオブジェクトでなければ・4000字を超えれば null）。画面は項目名と値の組として表示する。</summary>
    public static IReadOnlyList<(string Key, string Value)>? Parse(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || stored.Length > Max) return null;
        try
        {
            using var doc = JsonDocument.Parse(stored);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var rows = new List<(string, string)>();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (rows.Count >= 100) break;
                var value = p.Value.ValueKind switch
                {
                    JsonValueKind.String => AuditDetailText.Text(p.Value.GetString(), ValueMax),
                    JsonValueKind.Null => "（なし）",
                    JsonValueKind.True => "はい",
                    JsonValueKind.False => "いいえ",
                    JsonValueKind.Number => p.Value.GetRawText(),
                    JsonValueKind.Array => string.Join("、", p.Value.EnumerateArray().Take(50).Select(e => e.ValueKind == JsonValueKind.String ? AuditDetailText.Text(e.GetString(), ValueMax) : e.GetRawText())),
                    _ => "",
                };
                rows.Add((AuditDetailText.Text(p.Name, 60), value));
            }
            return rows;
        }
        catch (JsonException) { return null; }
    }
}
