// 保全済み旧mainからモデル宣言のみを抽出。サービス・画面・起動処理は含めない。

namespace Sem.Web.Runtime;

/// <summary>
/// A purpose-specific, one-use proof for deleting one passkey. Credential
/// identifiers are stored only as a one-way digest; the assertion itself and
/// its client data are never persisted.
/// </summary>
public sealed class PasskeyDeletionProof
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string UserId { get; set; } = "";
    public string CredentialHash { get; set; } = "";
    public string SessionHash { get; set; } = "";
    public string SecurityStamp { get; set; } = "";
    public string? ChallengeHash { get; set; }
    public long CreatedAt { get; set; }
    public long ExpiresAt { get; set; }
    public long? VerifiedAt { get; set; }
    public long? ConsumedAt { get; set; }
    // メールのリンクでの確認（QNT16・18）。リンクのトークンはハッシュだけを保存する。確認済みでなければ削除を完了できない。いずれもNULL可（既存の行は未確認のまま＝期限切れで消える）。
    public string? EmailTokenHash { get; set; }
    public long? EmailSentAt { get; set; }
    public long? EmailConfirmedAt { get; set; }
}