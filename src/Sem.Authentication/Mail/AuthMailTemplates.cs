namespace Sem.Authentication.Mail;

/// <summary>
/// 認証まわりの通知メール（本人宛の知らせ）の文面を、保存された編集文面で作る口（T30 ⑤）。実装は Sem.Web（保存表 <c>MailTemplates</c>・共通項目を読む）。
/// 未登録（検査用ホストなど）のときは、各サービスの現行の直書き文面で送る。どの場合も送信は止めない。
/// </summary>
public interface IAuthMailTemplates
{
    /// <summary>種類IDと差し込み値から件名・本文を作る。編集文面→既定文面→<paramref name="legacy"/>（現行の直書き）の順に安全側へ倒す。</summary>
    Task<(string Subject, string Body)> ComposeAsync(string kindId, IReadOnlyDictionary<string, string> values, Func<(string Subject, string Body)> legacy, CancellationToken ct);
}

/// <summary>認証まわりの通知メールの種類ID（文面テンプレートの定義表と同じ値）。</summary>
public static class AuthMailKinds
{
    public const string JoinNotice = "join.notice", PasskeyAdded = "passkey.added", PasskeyDeleted = "passkey.deleted",
        EmailChangeUnavailable = "email.change.unavailable", EmailChanged = "email.changed", RecoveryCompleted = "recovery.completed", JoinCompleted = "join.completed",
        JoinVerify = "join.verify", PasskeyAddVerify = "passkey.add.verify", EmailChangeVerify = "email.change.verify", RecoveryLink = "recovery.link", PasskeyDeleteVerify = "passkey.delete.verify";
}

public static class AuthMailComposer
{
    /// <summary>件名・本文を作る。テンプレートの口が無い・失敗したときは現行の直書き文面（<paramref name="subject"/>・<paramref name="body"/>）を返す（理由は記録しない）。</summary>
    public static async Task<(string Subject, string Body)> ComposeAsync(IAuthMailTemplates? templates, string kindId, IReadOnlyDictionary<string, string> values, string subject, string body, CancellationToken ct)
    {
        if (templates is null) return (subject, body);
        try { return await templates.ComposeAsync(kindId, values, () => (subject, body), ct); }
        catch (Exception e) when (e is not OperationCanceledException) { return (subject, body); }
    }

    /// <summary>リンクつきメールの差し込み値（リンクと有効期間の文言）。</summary>
    public static IReadOnlyDictionary<string, string> LinkValues(string link, string validFor) => new Dictionary<string, string>(StringComparer.Ordinal) { ["link"] = link, ["valid_for"] = validFor };

    public static readonly IReadOnlyDictionary<string, string> NoValues = new Dictionary<string, string>(StringComparer.Ordinal);
}
