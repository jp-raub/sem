using Sem.Authentication;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// アカウント保護の「完了」通知（パスキーの追加・削除、メールアドレスの変更。Notion「通知の種類定義」#28・31・33、QNT14）を、受信箱とPush（本人の種類ごとの設定）へ出す。
/// メールは各認証サービスが従来どおり直接送る（強制）ので、ここでは受信箱とPushだけを受け付ける（<see cref="NoticeDeliveryPlanner"/> のメールは別経路）。
/// 認証サービスが持つ <c>ApplicationDbContext</c> の追跡を壊さないよう、専用のスコープで書く。文面は固定文で、氏名・メール・資格情報IDを含まない。
/// 同じ操作での再呼び出しは、受信箱の通知Idが一定なので重ならない。
/// </summary>
public sealed class AccountSecurityNotifier(IServiceScopeFactory scopes, TimeProvider clock) : IAccountSecurityNotifier
{
    static readonly Dictionary<string, (string Title, string Body)> Texts = new(StringComparer.Ordinal)
    {
        [AccountSecurityNoticeKinds.PasskeyAdded] = ("パスキーが追加されました", "アカウントにパスキーが追加されました。心当たりがない場合は、ログイン後にパスキー一覧を確認し、管理者へ連絡してください。"),
        [AccountSecurityNoticeKinds.PasskeyDeleted] = ("パスキーが削除されました", "アカウントからパスキーが削除されました。心当たりがない場合は、ログイン後にパスキー一覧を確認し、管理者へ連絡してください。"),
        [AccountSecurityNoticeKinds.EmailChanged] = ("メールアドレスが変更されました", "アカウントのメールアドレスが変更されました。以後、ログインには新しいメールアドレスを使用してください。心当たりがない場合は、管理者へ連絡してください。"),
    };

    public async Task NotifyAsync(string userId, string kind, string operationId, CancellationToken ct)
    {
        if (!Texts.TryGetValue(kind, out var text) || string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(operationId)) throw new ArgumentException("kind");
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await InboxNotifications.AddAsync(db, kind, operationId, [userId], text.Title, text.Body, now, ct);
        await NoticeDeliveryPlanner.AdmitAsync(db, kind, kind, operationId, [userId], now, null, ct);
        await tx.CommitAsync(ct);
    }
}
