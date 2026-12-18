using System.Security.Cryptography;
namespace Sem.Web.Runtime;

/// <summary>
/// 復号した購読の鍵（p256dh＝65バイトの非圧縮点・auth＝16バイト。T71 PR-T3a）。購読の登録サービスだけが作る。
/// 送信の間だけ持ち、使い終えたら <see cref="Clear"/> で消す（フィールド・キャッシュ・配信表へ置かない）。値は <see cref="ToString"/>・例外へ出さない。
/// </summary>
public sealed class PushSubscriptionKeys
{
    public byte[] P256dh { get; }
    public byte[] Auth { get; }
    internal PushSubscriptionKeys(byte[] p256dh, byte[] auth) { P256dh = p256dh; Auth = auth; }
    public void Clear() { CryptographicOperations.ZeroMemory(P256dh); CryptographicOperations.ZeroMemory(Auth); }
    public override string ToString() => "PushSubscriptionKeys(redacted)";
}
