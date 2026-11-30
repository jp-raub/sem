using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sem.Web.Core;
namespace Sem.Web.Runtime;

/// <summary>入力の拒否。<see cref="Code"/>は項目別の固定語だけ（入力値・例外本文を含めない）。</summary>
public sealed class ProfileInputException(string code) : Exception("入力内容を確認してください。")
{
    public string Code { get; } = code;
}

public sealed record ProfileTextAnswer(string Id, string Value);
/// <summary>正規化・検証済みの本人プロフィール文面。<c>Answers</c>の値は設問の種別での検査前（種別は保存時にDBで確認する）。</summary>
public sealed record ProfileTextInput(string OperationId, long ExpectedVersion, string DisplayName, string Reading, string CallName, string Icon,
    PublicSocial[] Social, ProfileTextAnswer[] Answers);

/// <summary>
/// プロフィール文面の正規化と検証（WP06 PR①）。旧実装（保全版 812b2784…）の値を踏襲する。
/// 自由記述・名前・SNSは文字として保存し、HTMLエスケープは表示側の責務（保存値は加工しない）。
/// </summary>
public static class ProfileTextRules
{
    public const int MaxDisplayName = 60, MaxReading = 80, MaxCallName = 60, MaxIconBytes = 64, MaxSocialItems = 64,
        MaxServiceName = 60, MaxSocialUrl = 500, MaxSocialJson = 32000, MaxAnswerValue = 1000, MaxAnswers = 100, MaxOperationId = 64, MaxQuestionId = 128;
    static readonly Regex ReadingPattern = new("^[ぁ-ゖー・ 　]*\\z", RegexOptions.CultureInvariant);
    static readonly Regex CallNamePattern = new("^[ぁ-ゖァ-ヶー・ 　]*\\z", RegexOptions.CultureInvariant);
    static readonly Regex KatakanaPattern = new("[ァ-ヶ]", RegexOptions.CultureInvariant);
    static readonly Regex OperationIdPattern = new("^[A-Za-z0-9._:-]{1,64}\\z", RegexOptions.CultureInvariant);
    static readonly string[] Fields = ["operationId", "expectedVersion", "displayName", "reading", "callName", "icon", "social", "answers"];

    static ProfileInputException Reject(string code) => new(code);

    /// <summary>対の無いサロゲート等の不正なUTF-16。</summary>
    static bool HasInvalidUtf16(string value)
    {
        for (var i = 0; i < value.Length;)
            if (Rune.DecodeFromUtf16(value.AsSpan(i), out _, out var consumed) != System.Buffers.OperationStatus.Done) return true;
            else i += consumed;
        return false;
    }

    /// <summary>1行の名前類。制御・書式（ゼロ幅・双方向制御を含む）・行/段落区切り・私用領域・未割当・不正サロゲートを拒否する。</summary>
    static bool IsCleanLine(string value)
    {
        if (HasInvalidUtf16(value)) return false;
        foreach (var rune in value.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or
                UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.Surrogate) return false;
        return true;
    }

    public static string DisplayName(string raw)
    {
        var value = raw.Trim();
        if (value.Length is < 1 or > MaxDisplayName || !IsCleanLine(value)) throw Reject("displayName");
        return value;
    }

    public static string Reading(string raw)
    {
        if (HasInvalidUtf16(raw)) throw Reject("reading");
        var value = raw.Trim().Normalize(NormalizationForm.FormKC);
        value = KatakanaPattern.Replace(value, m => ((char)(m.Value[0] - 0x60)).ToString()).Trim();
        if (value.Length > MaxReading || !ReadingPattern.IsMatch(value)) throw Reject("reading");
        return value;
    }

    public static string CallName(string raw)
    {
        if (HasInvalidUtf16(raw)) throw Reject("callName");
        var value = raw.Trim().Normalize(NormalizationForm.FormKC).Trim();
        if (value.Length > MaxCallName || !CallNamePattern.IsMatch(value)) throw Reject("callName");
        return value;
    }

    /// <summary>絵文字1書記素・UTF-8で64バイト以下。空は「アイコン無し」。旧実装の絵文字範囲を踏襲する。</summary>
    public static string Icon(string raw)
    {
        var value = raw.Trim();
        if (value.Length == 0) return "";
        if (HasInvalidUtf16(value) || Encoding.UTF8.GetByteCount(value) > MaxIconBytes || new StringInfo(value).LengthInTextElements != 1) throw Reject("icon");
        var hasEmoji = false;
        foreach (var rune in value.EnumerateRunes())
        {
            var code = rune.Value;
            var emoji = code is >= 0x1F300 and <= 0x1FAFF or >= 0x2600 and <= 0x26FF or >= 0x2700 and <= 0x27BF or >= 0x1F1E6 and <= 0x1F1FF
                or 0x00A9 or 0x00AE or 0x203C or 0x2049 or 0x2122 or 0x2139 or 0x3030 or 0x303D or 0x3297 or 0x3299;
            if (emoji) { hasEmoji = true; continue; }
            if (code is 0x200D or 0xFE0E or 0xFE0F or 0x20E3 or >= 0x1F3FB and <= 0x1F3FF) continue;
            throw Reject("icon");
        }
        if (!hasEmoji) throw Reject("icon");
        return value;
    }

    /// <summary>SNS。保存時は除外せず拒否する（保存値と表示を一致させる）。同一URL（絶対URI正規形）の重複も拒否する。</summary>
    public static PublicSocial[] Social(IReadOnlyList<(string Service, string Url)> raw)
    {
        if (raw.Count > MaxSocialItems) throw Reject("social");
        var result = new List<PublicSocial>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (rawService, rawUrl) in raw)
        {
            var service = rawService.Trim();
            var url = rawUrl.Trim();
            if (service.Length is < 1 or > MaxServiceName || !IsCleanLine(service)) throw Reject("social");
            // 書式文字（双方向制御等）を含むURLは、表示の偽装につながるため拒否する。
            if (url.Length > MaxSocialUrl || HasInvalidUtf16(url) || !EventLocationLink.IsSafe(url) ||
                url.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is UnicodeCategory.Format)) throw Reject("social");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !seen.Add(uri.AbsoluteUri)) throw Reject("social");
            result.Add(new PublicSocial(service, url));
        }
        return result.ToArray();
    }

    /// <summary>回答値の共通検査。種別（YesNo／Text）ごとの検査は保存時に設問を引いて行う。</summary>
    public static string AnswerValue(string raw)
    {
        var value = raw.Trim();
        if (value.Length > MaxAnswerValue || HasInvalidUtf16(value) || value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) throw Reject("answers");
        return value;
    }

    public static string TypedAnswer(string type, string value) => type switch
    {
        "Text" => value,
        "YesNo" when value is "" or "YES" or "NO" => value,
        _ => throw Reject("answers")
    };

    public static string SocialJson(PublicSocial[] social)
    {
        // プロパティ名はPascalCase（ProfileReaderの読み取りと同じ）。HTMLへは埋め込まないため、日本語を\\u表記にしない。
        var json = JsonSerializer.Serialize(social, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        if (json.Length > MaxSocialJson) throw Reject("social");
        return json;
    }

    /// <summary>要求本文の厳格な解析。余分・重複・欠落・型違いの項目は固定語「body」で拒否する。</summary>
    public static ProfileTextInput Parse(JsonElement root)
    {
        try
        {
            if (root.ValueKind != JsonValueKind.Object) throw Reject("body");
            var properties = root.EnumerateObject().ToArray();
            if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
                !Fields.All(f => properties.Any(p => p.Name == f))) throw Reject("body");
            JsonElement P(string name) => properties.Single(p => p.Name == name).Value;
            string Str(string name, string code)
            {
                var element = P(name);
                if (element.ValueKind != JsonValueKind.String) throw Reject(code);
                return element.GetString() ?? throw Reject(code);
            }

            var operationId = Str("operationId", "operationId");
            if (!OperationIdPattern.IsMatch(operationId)) throw Reject("operationId");
            var version = P("expectedVersion");
            if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var expected) || expected is < 0 or > (1L << 53)) throw Reject("expectedVersion");
            var displayName = DisplayName(Str("displayName", "displayName"));
            var reading = Reading(Str("reading", "reading"));
            var callName = CallName(Str("callName", "callName"));
            var icon = Icon(Str("icon", "icon"));

            var socialElement = P("social");
            if (socialElement.ValueKind != JsonValueKind.Array || socialElement.GetArrayLength() > MaxSocialItems) throw Reject("social");
            var socialRaw = new List<(string, string)>();
            foreach (var item in socialElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw Reject("social");
                var members = item.EnumerateObject().ToArray();
                if (members.Length != 2 || members.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() != 2 ||
                    members.Any(m => m.Value.ValueKind != JsonValueKind.String) || !members.Any(m => m.Name == "service") || !members.Any(m => m.Name == "url")) throw Reject("social");
                socialRaw.Add((members.Single(m => m.Name == "service").Value.GetString()!, members.Single(m => m.Name == "url").Value.GetString()!));
            }
            var social = Social(socialRaw);
            SocialJson(social);

            var answersElement = P("answers");
            if (answersElement.ValueKind != JsonValueKind.Array || answersElement.GetArrayLength() > MaxAnswers) throw Reject("answers");
            var answers = new List<ProfileTextAnswer>();
            foreach (var item in answersElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw Reject("answers");
                var members = item.EnumerateObject().ToArray();
                if (members.Length != 2 || members.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() != 2 ||
                    members.Any(m => m.Value.ValueKind != JsonValueKind.String) || !members.Any(m => m.Name == "id") || !members.Any(m => m.Name == "value")) throw Reject("answers");
                var id = members.Single(m => m.Name == "id").Value.GetString()!;
                if (id.Length is < 1 or > MaxQuestionId || id.Any(char.IsControl) || HasInvalidUtf16(id)) throw Reject("answers");
                answers.Add(new ProfileTextAnswer(id, AnswerValue(members.Single(m => m.Name == "value").Value.GetString()!)));
            }
            if (answers.Select(a => a.Id).Distinct(StringComparer.Ordinal).Count() != answers.Count) throw Reject("answers");
            return new ProfileTextInput(operationId, expected, displayName, reading, callName, icon, social, answers.ToArray());
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or ArgumentException) { throw Reject("body"); }
    }
}
