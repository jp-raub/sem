using System.Text.RegularExpressions;
using Sem.Authentication.Mail;
namespace Sem.Web.Runtime;

/// <summary>
/// 承認依頼の通知（メール・Push）から、承認待ちボックスの該当申請のモーダルを直接開くための参照とリンク。
/// 参照は <c>deletion/&lt;id&gt;</c>・<c>recovery/&lt;id&gt;</c>・<c>invitation/&lt;id&gt;</c>・<c>selfRelease/&lt;id&gt;</c>・<c>partException/&lt;id&gt;</c> の形だけを許し（Id は英数とハイフン64文字まで）、リンクは公開オリジン（設定値）＋固定の道筋＋参照だけで作る。利用者の入力・名前・理由は載せない。
/// 開いた先は通常のログインと管理者権限の確認を通るため、リンクを知っていても判断や内容は見えない。
/// </summary>
public static partial class AdminApprovalLink
{
    public const int ScanMax = 500;
    [GeneratedRegex(@"^(deletion|recovery|invitation|selfRelease|partException)/[A-Za-z0-9:-]{1,64}\z")] private static partial Regex RefPattern();
    public static bool IsRef(string? reference) => reference is not null && RefPattern().IsMatch(reference);

    /// <summary>リンク。参照が解決できないとき（申請が処理済みなど）は、承認待ちボックスの一覧のリンクにする。オリジンが使えなければ null。</summary>
    public static string? Url(string? origin, string? reference) =>
        origin is not null && origin.StartsWith("https://", StringComparison.Ordinal) && !origin.EndsWith('/')
            ? origin + "/#/admin/approvals" + (IsRef(reference) ? "/" + reference : "") : null;

    /// <summary>メール本文の末尾へリンクの1行を添える。リンクが作れなければ、メニューから開く固定の案内の1行を添える。</summary>
    public static OutgoingEmail Append(OutgoingEmail email, string? origin, string? reference)
    {
        var url = Url(origin, reference);
        var line = url is null ? "承認待ちボックスは、SEMのメニューの「承認待ちボックス」から開けます。" : (IsRef(reference) ? "承認待ちボックスで開く（要ログイン）：" : "承認待ちボックスの一覧を開く（要ログイン）：") + url; // リンクが作れないときも固定の案内を添える（メールの経路が新しい版かどうかを、受け取った側が見分けられる）
        return new OutgoingEmail(email.MessageId, email.Recipient, email.Subject, email.TextBody.TrimEnd('\n') + "\n\n" + line + "\n");
    }
}
