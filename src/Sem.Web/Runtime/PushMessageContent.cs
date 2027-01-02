using System.Text.Json;
namespace Sem.Web.Runtime;

/// <summary>
/// Push本文の組み立て（T71 PR-T3a。設計 PUSH-PAYLOAD-ENCRYPTION-DESIGN 4章）。<c>{"v":1,"kind":"test","title":…,"body":…}</c> の UTF-8 JSON だけを作る。
/// 件名は管理者が決めたサービス名、本文はサーバーのコードに書いた固定文だけ（利用者の入力・イベント名・利用者名・URL・Id を載せない）。
/// 呼び出し側は送信後に返した配列を消す。
/// </summary>
public static class PushMessageContent
{
    public const int TitleMax = 40; // push-worker.js の MAX_TITLE と同じ（文字数）
    public const string TestBody = "テスト通知です。この端末で通知を受け取れます。";

    /// <summary>端末別のテスト通知の本文。呼び出しごとに新しい配列を返す。</summary>
    public static byte[] Test(string service = ServiceName.Default) => Build("test", Title(service), TestBody);

    /// <summary>件名（サービス名）。上限を超える名前は末尾を「…」にする。</summary>
    public static string Title(string service)
    {
        var runes = service.EnumerateRunes().ToArray();
        return runes.Length <= TitleMax ? service : string.Concat(runes.Take(TitleMax - 1)).TrimEnd() + "…";
    }

    /// <summary>種類別の固定文（T71 PR③b。既存の通知。イベント名・曲名・利用者名・日時・URL・Id は載せない）。未知の種類は null（本文なし）。</summary>
    public static byte[]? ForKind(string? kind, string service = ServiceName.Default) => kind?.StartsWith("admin:", StringComparison.Ordinal) == true ? ForAdmin(kind[6..], service) : kind switch
    {
        "manual" => Build("manual", Title(service), "お知らせが届いています。"),
        "rollback" => Build("rollback", Title(service), "参加登録の変更のお知らせが届いています。"),
        "opening" => Build("opening", Title(service), "開催のお知らせが届いています。"),
        "preparation" => Build("preparation", Title(service), "曲の準備のお知らせが届いています。"),
        "start" => Build("start", Title(service), "曲の開始のお知らせが届いています。"),
        "admin" => Build("admin", Title(service), "管理者向けのお知らせが届いています。"),
        "registration" => Build("registration", Title(service), "参加登録のお知らせが届いています。"),
        "checkin" => Build("checkin", Title(service), "受付が完了しました。"),
        "event-change" => Build("event-change", Title(service), "イベントの日時・会場の変更のお知らせが届いています。"),
        "event-published" => Build("event-published", Title(service), "イベントの公開のお知らせが届いています。"),
        "registration-open" => Build("registration-open", Title(service), "募集の開始のお知らせが届いています。"),
        "phase-change" => Build("phase-change", Title(service), "フェーズの変更のお知らせが届いています。"),
        "registration-closed" => Build("registration-closed", Title(service), "募集の終了のお知らせが届いています。"),
        _ => null
    };

    /// <summary>管理者向けの通知。承認待ちボックスの該当の申請を開くための参照（"deletion/&lt;id&gt;" など。厳密な形だけ）を、本文の "ref" に添える。形が違えば参照なしの固定文（URLは載せない）。</summary>
    public static byte[] ForAdmin(string? reference, string service = ServiceName.Default)
    {
        var title = Title(service); const string body = "管理者向けのお知らせが届いています。";
        if (!AdminApprovalLink.IsRef(reference)) return Build("admin", title, body);
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject(); w.WriteNumber("v", 1); w.WriteString("kind", "admin"); w.WriteString("title", title); w.WriteString("body", body); w.WriteString("ref", reference); w.WriteEndObject();
        }
        return stream.ToArray();
    }

    static byte[] Build(string kind, string title, string body)
    {
        if (title.EnumerateRunes().Count() is < 1 or > TitleMax || body.Length is < 1 or > 120) throw new ArgumentException("Invalid push message."); // プログラムの誤り（固定文の長さ）
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject(); w.WriteNumber("v", 1); w.WriteString("kind", kind); w.WriteString("title", title); w.WriteString("body", body); w.WriteEndObject();
        }
        return stream.ToArray();
    }
}
