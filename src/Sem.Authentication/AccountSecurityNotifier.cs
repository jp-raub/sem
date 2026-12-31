namespace Sem.Authentication;

/// <summary>
/// アカウント保護の「完了」通知（パスキーの追加・削除、メールアドレスの変更）を、受信箱・Pushへも出すための口。メールは各サービスが従来どおり直接送る（強制）。
/// 実装は Sem.Web（受信箱・配信キューが Sem.Web にあるため）。確定のコミット後に呼び、失敗しても確定は取り消さない（呼び出し側が結果の種別だけを記録する）。
/// <paramref name="operationId"/> は操作ごとに一定の識別子（再送でも同じ通知を重ねない）。氏名・メール・秘密値は渡さない。
/// </summary>
public interface IAccountSecurityNotifier
{
    Task NotifyAsync(string userId, string kind, string operationId, CancellationToken ct);
}

/// <summary>アカウント保護の完了通知の種類ID（通知の種類の設定の <c>Id</c> と同じ値）。</summary>
public static class AccountSecurityNoticeKinds
{
    public const string PasskeyAdded = "passkey-added", PasskeyDeleted = "passkey-deleted", EmailChanged = "email-changed";
    public static readonly IReadOnlyList<string> All = [PasskeyAdded, PasskeyDeleted, EmailChanged];
}
