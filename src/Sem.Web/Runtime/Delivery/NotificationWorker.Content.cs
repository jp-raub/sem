using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
namespace Sem.Web.Runtime.PushDelivery;

/// <summary>
/// 既存の通知（任意・開催・準備・開始）へ本文を載せる部分（T71 PR③b。設計 PUSH-PAYLOAD-ENCRYPTION-DESIGN 11章）。
/// 送信直前の再確認が読んだ端末行の保護済みの鍵を、<see cref="PushDeviceService.OpenProtected"/>（復号は登録サービスの1か所）で開き、サーバーの固定文（<see cref="PushMessageContent.ForKind"/>）と組にして
/// <see cref="PushContent"/> にする。鍵と平文は送信1回分だけ持ち、送信後に <see cref="Wipe"/> で消す（再試行・次の周期へ使い回さない）。
/// 復号できない・暗号化が使えない・種類が未知・想定外の例外のときは null（本文なしで送る。固定の汎用文が出る。端末行は消さず、状態も変えない）。
/// </summary>
public sealed partial class NotificationWorker
{
    /// <summary>保護済み（Data Protection の暗号文）の鍵。<see cref="Verdict"/> の ToString に値が出ないよう伏せ字にする。</summary>
    sealed class SealedKeys(string p256dh, string auth)
    {
        public string P256dh { get; } = p256dh;
        public string Auth { get; } = auth;
        public override string ToString() => "SealedKeys(redacted)";
    }

    static string? MessageOf(string kind) => kind switch
    {
        NotificationScheduler.Opening => "opening",
        NotificationScheduler.Preparation => "preparation",
        StartNotificationScheduler.Kind => "start",
        _ => null
    };

    static PushContent? BuildContent(IDataProtectionProvider? protection, string? message, SealedKeys? keys, string service)
    {
        if (protection is null || message is null || keys is null || !PushPayloadEncryption.IsSupported) return null;
        PushSubscriptionKeys? opened = null; byte[]? plaintext = null;
        try
        {
            opened = PushDeviceService.OpenProtected(protection, keys.P256dh, keys.Auth);
            plaintext = opened is null ? null : PushMessageContent.ForKind(message, service);
            if (opened is null || plaintext is null) { opened?.Clear(); return null; }
            return new PushContent(plaintext, opened.P256dh, opened.Auth);
        }
        catch (Exception)
        {
            opened?.Clear();
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
            return null; // 想定外の失敗でも通知そのものは落とさない（内容は記録しない）
        }
    }

    static void Wipe(PushContent? content)
    {
        if (content is null) return;
        CryptographicOperations.ZeroMemory(content.Plaintext); CryptographicOperations.ZeroMemory(content.P256dh); CryptographicOperations.ZeroMemory(content.Auth);
    }
}
