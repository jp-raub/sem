using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Sem.Authentication.Mail;
using Sem.Web.Data;
namespace Sem.Web.Runtime;

/// <summary>
/// アカウント削除の完了メール（QNT21）。承認の時点で、宛先と表示名をデータ保護（<see cref="ProtectorPurpose"/>。既存の鍵リングを使い、鍵・設定の追加は要らない）で
/// 暗号化して <c>AccountDeletionMails</c> へ一時保存する（個人情報の消去でアドレスが無くなるため）。送信に成功した、受け付けられない設定のため送れない、または
/// 作成から7日（<see cref="Window"/>）を過ぎた行は、ワーカー（<c>NotificationWorker.AccountDeletionMail.cs</c>）が行ごと消す。宛先・本文はログ・監査へ出さない。
/// </summary>
public static class AccountDeletionMailer
{
    public const string ProtectorPurpose = "SEM.AccountDeletionMail.v1";
    public const long Window = 7 * 24 * 3600;
    sealed record Payload(string To, string Name);

    public static AccountDeletionMail Stash(IDataProtectionProvider protection, string requestId, string to, string name, long now) => new()
    {
        RequestId = requestId, Status = "Pending", Due = now, Expires = now + Window,
        ProtectedPayload = protection.CreateProtector(ProtectorPurpose).Protect(JsonSerializer.Serialize(new Payload(to, name)))
    };

    /// <summary>復号に失敗（鍵の入れ替わり等）したときは null。</summary>
    public static (string To, string Name)? Open(IDataProtectionProvider protection, string protectedPayload)
    {
        try
        {
            var p = JsonSerializer.Deserialize<Payload>(protection.CreateProtector(ProtectorPurpose).Unprotect(protectedPayload));
            return p is null || string.IsNullOrWhiteSpace(p.To) ? null : (p.To, p.Name);
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or JsonException or FormatException) { return null; }
    }

    public static OutgoingEmail Compose(string requestId, string to, string name) => new(SemMessageId.For("account-deletion-completed", requestId), to, "SEM アカウントの削除が完了しました",
        $"{name} さん\n\nSEM のアカウントの削除が完了しました。メールアドレス・パスキー・プロフィールなどは消去されています。\n\n" +
        "このメールに復旧キーは書かれていません（キーは、削除の承認をお知らせしたメールにだけ記載しています）。\n\n心当たりがない場合は、管理者へお問い合わせください。\n");
}
