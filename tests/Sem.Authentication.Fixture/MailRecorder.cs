using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Sem.Authentication.Mail;

// 招待登録・アカウントのパスキー追加のブラウザー検査用。メモリ上の記録用送信器で、実SMTP・実メールには接続しない。
// この型は検査専用projectにだけ置き、製品assemblyへは含めない。
public sealed class MailRecorder : ISemEmailSender
{
    // 本文中の確認リンク。通知メールのようにリンクの無い送信は、リンクを探す側が無視する。
    public static readonly Regex Enrollment = new(@"https?://\S+/#/account/enrollment\?token=[A-Za-z0-9_\-]+", RegexOptions.Compiled);
    public static readonly Regex Deletion = new(@"https?://\S+/#/account/passkeys\?deletion=[A-Za-z0-9_\-]+", RegexOptions.Compiled);
    public static readonly Regex Addition = new(@"https?://\S+/#/account/passkeys\?addition=[A-Za-z0-9_\-]+", RegexOptions.Compiled);
    public static readonly Regex Recovery = new(@"https?://\S+/#/account/recovery\?token=[A-Za-z0-9_\-]+", RegexOptions.Compiled);
    public static readonly Regex Setup = new(@"https?://\S+/#/account/setup\?token=[A-Za-z0-9_\-]+", RegexOptions.Compiled);
    public static readonly Regex Change = new(@"https?://\S+/#/account/email\?change=[A-Za-z0-9_\-]+", RegexOptions.Compiled);
    readonly ConcurrentQueue<(string To, string Subject, string Body)> sent = new();

    public Task<EmailSendOutcome> SendAsync(OutgoingEmail mail, CancellationToken cancellationToken)
    {
        sent.Enqueue((mail.Recipient, mail.Subject, mail.TextBody));
        return Task.FromResult(EmailSendOutcome.Accepted);
    }

    // 最後に送られた、指定の確認リンク。無ければnull。Countは記録した全送信数（リンクの有無によらない）。
    public (int Count, string? Link, string? To) Last(Regex pattern, string? to = null)
    {
        var all = sent.ToArray();
        for (var i = all.Length - 1; i >= 0; i--)
        {
            if (to is not null && !string.Equals(all[i].To, to, StringComparison.OrdinalIgnoreCase)) continue;
            var m = pattern.Match(all[i].Body);
            if (m.Success) return (all.Length, m.Value, all[i].To);
        }
        return (all.Length, null, null);
    }

    // 宛先別の件名の一覧（本文・リンクは返さない）。通知メールの記録を数える検査用。
    public (int Count, string[] Subjects) For(string to)
    {
        var all = sent.ToArray();
        var mine = all.Where(m => string.Equals(m.To, to, StringComparison.OrdinalIgnoreCase)).Select(m => m.Subject).ToArray();
        return (all.Length, mine);
    }

    // 宛先別の、指定の文字列を本文に含む送信の数（メール変更の通知に新しいアドレスを書かないことの検査用。本文そのものは返さない）。
    public int CountContaining(string to, string text) =>
        sent.ToArray().Count(m => string.Equals(m.To, to, StringComparison.OrdinalIgnoreCase) && m.Body.Contains(text, StringComparison.OrdinalIgnoreCase));
}
