// 保全済み旧mainからモデル宣言のみを抽出。サービス・画面・起動処理は含めない。
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Data;
namespace Sem.Web.Runtime;
public class SiteState { public int Id { get; set; } = 1; public string Name { get; set; } = "SEM"; public string? PendingAdminId { get; set; } public long PendingUntil { get; set; } public bool Initialized { get; set; } }

public class Invitation { public string Id { get; set; } = Guid.NewGuid().ToString(); public string TokenHash { get; set; } = ""; public string OwnerId { get; set; } = ""; public string IssuerId { get; set; } = ""; public string? RequestId { get; set; } public int Limit { get; set; } public int Uses { get; set; } public long Expires { get; set; } public long Created { get; set; } public bool Disabled { get; set; } public string? RevokedBy { get; set; } public string? RevocationReason { get; set; } public long? RevokedAt { get; set; } public string ProtectedToken { get; set; } = ""; public string? Purpose { get; set; } public string? IssuanceSource { get; set; } }

public class InvitationRequest { public string Id { get; set; } = Guid.NewGuid().ToString(); public string UserId { get; set; } = ""; public string Reason { get; set; } = ""; public int Count { get; set; } = 1; public int Days { get; set; } = 1; public string Status { get; set; } = "Pending"; public string? DecidedBy { get; set; } public long Created { get; set; } public long? DecidedAt { get; set; } public string? DecisionComment { get; set; } }

public class EmailTicket { public string Id { get; set; } = Guid.NewGuid().ToString(); public string UserId { get; set; } = ""; public string Hash { get; set; } = ""; public long Expires { get; set; } public bool Used { get; set; } }

public class Message { public string Id { get; set; } = Guid.NewGuid().ToString(); public string UserId { get; set; } = ""; public string Title { get; set; } = ""; public string Body { get; set; } = ""; public long Created { get; set; } public long? ReadAt { get; set; } }

public class Delivery { public string Id { get; set; } = Guid.NewGuid().ToString(); public string UserId { get; set; } = ""; public string Kind { get; set; } = "Email"; public string Subject { get; set; } = ""; public string ProtectedBody { get; set; } = ""; public long Due { get; set; } public int Attempts { get; set; } public long? SentAt { get; set; } public string? Error { get; set; } }

public class PushDevice { public string? AccountDeviceId {get;set;} /* アクセスのあった端末（AccountDevices.Id）。端末の一覧にプッシュの状況を出すための紐付け。無ければ未紐付け */ public string? SecurityStamp {get;set;} public string? SessionHash {get;set;}  public string Id { get; set; } = Guid.NewGuid().ToString(); public string UserId { get; set; } = ""; public string Endpoint { get; set; } = ""; public string P256dh { get; set; } = ""; public string Auth { get; set; } = ""; }

public class TestEvent { public string Id { get; set; } = Guid.NewGuid().ToString(); public string Title { get; set; } = ""; public string ManagerId { get; set; } = ""; public long Starts { get; set; } public long? Opens { get; set; } public int Capacity { get; set; } = 20; public string Phase { get; set; } = "Hidden"; }

public class Participation { public string Id { get; set; } = Guid.NewGuid().ToString(); public string EventId { get; set; } = ""; public string UserId { get; set; } = ""; }

public class Audit { public string Id { get; set; } = Guid.NewGuid().ToString(); public string ActorId { get; set; } = ""; public string Action { get; set; } = ""; public string EntityId { get; set; } = ""; public long At { get; set; }
    // Short server-built summary only (no secrets, email, private answers or free-comment bodies). Null for existing rows. 1-1000 chars (CHECK). Writers are added service by service later.
    public string? Detail { get; set; }
    // 操作前・操作後の状態データ（サーバーが組み立てた短いJSON。秘密値・メール・私的回答・自由コメント本文を含めない）。BeforeState＝新規作成のときはNULL、AfterState＝削除のときはNULL。
    // 導入前の行と、まだ接続していない操作の行はどちらもNULL（画面は「記録なし」と示す）。各1〜4000文字（CHECK）。
    public string? BeforeState { get; set; }
    public string? AfterState { get; set; } }

/// <summary>
/// 承認・否認の判断の履歴（サービス管理の「監査履歴」）。判断した時点で、申請の1件につき1行を、判断と同じトランザクションで書く。
/// <c>Kind</c>：AccountDeletion／AccountRecovery／InvitationRequest／SelfRelease。<c>RequestId</c> は元の申請のId（<c>Kind</c> と合わせて一意）。<c>EventId</c> はイベントに属する申請だけ。
/// <c>Summary</c> はサーバーが組み立てた申請事項の短い要約（200字まで。個人情報・メールを含めない）。<c>ApplicantReason</c> は申請理由、<c>DecisionReason</c> は承認・否認の理由（各500字まで。無ければNULL）。
/// 申請者が削除されたときは、理由の2つをNULLへ消去する（<c>AccountErasure</c>）。<c>ApplicantId</c>・<c>ReviewerId</c> は利用者ID（表示名は読取時に現在の値を引く。削除済みは出さない）。
/// <c>Result</c>：Approved／Rejected。時刻はUTCのUnix秒。
/// </summary>
public sealed class ApprovalRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Kind { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string? EventId { get; set; }
    public string ApplicantId { get; set; } = "";
    public string ReviewerId { get; set; } = "";
    public string Result { get; set; } = "";
    public long RequestedAt { get; set; }
    public long DecidedAt { get; set; }
    public string Summary { get; set; } = "";
    public string? ApplicantReason { get; set; }
    public string? DecisionReason { get; set; }
}

public class PasskeyAddition
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string UserId { get; set; } = "";
    public string SessionHash { get; set; } = "";
    public string Email { get; set; } = "";
    public string SecurityStamp { get; set; } = "";
    public string? ReauthenticationChallengeHash { get; set; }
    public string? CreationChallengeHash { get; set; }
    public string? EmailTokenHash { get; set; }
    public long Created { get; set; }
    public long Expires { get; set; }
    public long? ReauthenticatedAt { get; set; }
    public long? EmailVerifiedAt { get; set; }
    public long? RegistrationUntil { get; set; }
    public long? CompletedAt { get; set; }
    public bool Cancelled { get; set; }
}

// アカウント削除（利用者の申請→全体管理者の承認→個人情報の消去）の保存モデル。
/// <summary>
/// 本人によるアカウント削除の申請。承認は全体管理者だけ。利用者1人につき「確認待ち」は1件まで（部分一意索引）。
/// <c>Reason</c> は申請理由（3〜500字）。判断すると空文字へ消去する（管理者が読んだ後に自由記述を残さない）。
/// <c>Status</c>：Pending／Approved／Rejected／Cancelled。時刻はUTCのUnix秒。
/// </summary>
public sealed class AccountDeletionRequest
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string UserId { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Status { get; set; } = "Pending";
    public long CreatedAt { get; set; }
    public long? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
}

/// <summary>
/// 削除済みアカウントの印。<c>AspNetUsers</c> の行は履歴（参加登録・受付・操作記録）の参照先として残し、表示名以外を消去する。
/// <c>RecoveryKeyHash</c> は復旧キーの用途接頭辞付きSHA-256（キー本体は保存しない）。<c>RecoveredAt</c>／<c>RecoveredToUserId</c> は復旧で履歴を引き継いだ記録。
/// </summary>
public sealed class DeletedAccount
{
    public string UserId { get; set; } = "";
    public long DeletedAt { get; set; }
    public string RecoveryKeyHash { get; set; } = "";
    public string RequestId { get; set; } = "";
    public long? RecoveredAt { get; set; }
    public string? RecoveredToUserId { get; set; }
}

/// <summary>
/// 削除済みアカウントの復旧（履歴の引き継ぎ）の申請。<c>UserId</c> は復旧先の新しいアカウント、<c>DeletedUserId</c> は復旧キーで特定した削除済みアカウント。
/// <c>Explanation</c> は本人の説明（3〜500字）で、判断すると空文字へ消去する。キー本体は保存しない。
/// <c>Status</c>：Pending／Approved／Rejected／Cancelled。時刻はUTCのUnix秒。
/// </summary>
public sealed class AccountRecoveryRequest
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string UserId { get; set; } = "";
    public string DeletedUserId { get; set; } = "";
    public string Explanation { get; set; } = "";
    public string Status { get; set; } = "Pending";
    public long CreatedAt { get; set; }
    public long? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
}

// 管理者向け通知（承認の依頼など）の受け取り方法の設定と、メール・Pushの配信記録。
/// <summary>
/// 管理者が、通知の種類（<c>Kind</c>＝受信箱の通知種別。例 <c>InvitationRequested</c>）ごとに選ぶ受け取り方法。行が無い種類は既定（メール＝受け取らない・Push＝受け取る）。
/// 受信箱（<c>Messages</c>）は常に届く（ここでは変えない）。<c>Version</c> は楽観的排他（保存ごとに+1。行ごと）。
/// </summary>
public sealed class AdminNotificationPreference
{
    public string UserId { get; set; } = "";
    public string Kind { get; set; } = "";
    public bool MailEnabled { get; set; }
    public bool PushEnabled { get; set; }
    public long Version { get; set; } = 1;
    public long ChangedAt { get; set; }
}

/// <summary>
/// 管理者向け通知のメール・Pushの配信記録（通知1件×経路1行。主キー＝受信箱のメッセージId＋経路）。件名・本文・宛先・端末は持たない（送信時に受信箱の行・本人の確認済みアドレス・有効な端末から組み立てる）。
/// <c>Channel</c>：Mail／Push。<c>Status</c>：Pending／Sending／Sent／Cancelled／Failed。<c>Error</c> は固定語だけ。
/// </summary>
public sealed class AdminNotificationDelivery
{
    public string MessageId { get; set; } = "";
    public string Channel { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Kind { get; set; } = "";
    public long Due { get; set; }
    public long Expires { get; set; }
    public string Status { get; set; } = "Pending";
    public int Attempts { get; set; }
    public string? Claim { get; set; }
    public long? LeaseUntil { get; set; }
    public long? SentAt { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// 受信箱の通知（<c>Messages</c>）のメール・Push配信キュー（管理者向けの <see cref="AdminNotificationDelivery"/> を、種類を限定せず一般化したもの）。
/// 受信箱の通知Id（<c>MessageId</c>）と経路（Mail／Push）で1行。通知を作る業務のトランザクションの中で、本人の選択が有効な経路だけを積む。件名・本文・宛先アドレス・端末（endpoint・鍵）は保存しない（送信直前に組み立てる）。
/// <c>ExcludeSessionHash</c>：その操作をした端末（ログインセッション）の指紋。Push はこのセッションに結びつく端末へは送らない（操作した端末への二重の通知を避ける）。無ければ全端末が対象。
/// <c>Status</c>：Pending／Sending／Sent／Cancelled／Failed。<c>Error</c> は固定語だけ。時刻はUTCのUnix秒。
/// </summary>
public sealed class NoticeDelivery
{
    public string MessageId { get; set; } = "";
    public string Channel { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Kind { get; set; } = "";
    public long Due { get; set; }
    public long Expires { get; set; }
    public string Status { get; set; } = "Pending";
    public int Attempts { get; set; }
    public string? Claim { get; set; }
    public long? LeaseUntil { get; set; }
    public long? SentAt { get; set; }
    public string? Error { get; set; }
    public string? ExcludeSessionHash { get; set; }
}

/// <summary>
/// アカウント削除の完了メール（QNT21）の一時保存。アカウントの削除でメールアドレスが消えるため、承認の時点で宛先と表示名を暗号化（データ保護。用途は固定）して持ち、
/// 削除後に送る。<b>送信に成功したら、または <c>Expires</c>（作成から7日）を過ぎたら、行ごと消す</b>（宛先を長く持たない）。ユーザーへのFKは持たない（削除済みの利用者を指すため）。
/// <c>Status</c>：Pending／Sending／Sent／Cancelled／Failed。<c>Error</c> は固定語だけ。時刻はUTCのUnix秒。
/// </summary>
public sealed class AccountDeletionMail
{
    public string RequestId { get; set; } = "";
    public string ProtectedPayload { get; set; } = "";
    public string Status { get; set; } = "Pending";
    public int Attempts { get; set; }
    public long Due { get; set; }
    public long Expires { get; set; }
    public string? Claim { get; set; }
    public long? LeaseUntil { get; set; }
    public long? SentAt { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// フェーズの変更通知（QNT37・38）の基準。イベントごとに最大1行。有効なフェーズは時刻から計算するため切り替えの瞬間が記録されないので、通知ワーカーが最後に見た状態（<c>Observed*</c>）を持ち、
/// 変わったときだけ全登録ユーザーへ送る。<c>Published</c> は一度でも非表示でなくなったか（「公開」は1イベント1回）。手動の切り替えは最後から10分で1通にまとめるため、待ち始めの状態（<c>PendingBase*</c>）と
/// 最後に変わった時刻（<c>PendingAt</c>）を持つ（元に戻ったら送らない）。<c>ObservedClass</c>／<c>PendingBaseClass</c> は Hidden／Registration／Other。個人情報・宛先は持たない。時刻はUTCのUnix秒。
/// </summary>
public sealed class EventPhaseNotice
{
    public string EventId { get; set; } = "";
    public string ObservedClass { get; set; } = "Hidden";
    public string? ObservedPhaseId { get; set; }
    public bool Published { get; set; }
    public string? PendingBaseClass { get; set; }
    public string? PendingBasePhaseId { get; set; }
    public long? PendingAt { get; set; }
    public long UpdatedAt { get; set; }
}

/// <summary>
/// 登録・解除メールの集約（QNT32〜35）に載せる、観覧の確定・キャンセル待ち・観覧の取り消し・参加の取り消し申請の受付の送信待ち。<c>BusinessNotifications</c> は主キーが操作記録の1:1のため、
/// 操作記録を持たない種類（取り消し申請の受付）は載せられない。そこで同じ流儀（<c>Status</c>／<c>Claim</c>／<c>LeaseUntil</c>／<c>Attempts</c>／<c>Due</c>）の別の表へ積み、
/// 同じイベント・本人のグループの送信待ちを1通にまとめて送る（<c>BusinessNotifications</c> の行とも1通にする）。<c>OperationId</c> は操作記録がある種類だけ（任意）。
/// 宛先・イベント名は <c>ProtectedPayload</c>（Data Protection）にだけ置く。<c>Kind</c> は SpectatorConfirmed／SpectatorWaiting／SpectatorReleased／ReleaseRequested。時刻はUTCのUnix秒（<c>CreatedAt</c> は文字列）。
/// </summary>
public sealed class RegistrationMailItem
{
    public string Id { get; set; } = "";
    public string EventId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? OperationId { get; set; }
    public string CreatedAt { get; set; } = "";
    public string ProtectedPayload { get; set; } = "";
    public long Due { get; set; }
    public string Status { get; set; } = "Pending";
    public int Attempts { get; set; }
    public string? Claim { get; set; }
    public long? LeaseUntil { get; set; }
    public long? SentAt { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// 本人による登録の取り消しの申請（演奏枠1つ、または観覧のみの申込み）。本人が理由を書いて申請し、そのイベントの担当管理者（または全体管理者）が承認したときに初めて取り消される。
/// <c>Target</c> は枠のId、観覧は <c>spectator</c>（本人×イベント×対象で、確認待ちは1件まで〔部分一意索引〕）。<c>Reason</c> は申請理由（3〜500字）で、判断・取り下げをすると空文字へ消去する。
/// <c>Status</c>：Pending／Approved／Rejected／Cancelled（本人の取り下げ）。時刻はUTCのUnix秒。
/// </summary>
public sealed class SelfReleaseRequest
{
    public string Id { get; set; } = "";
    public string EventId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Target { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Status { get; set; } = "Pending";
    public long CreatedAt { get; set; }
    public long? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
}

/// <summary>
/// 兼務の例外の申請（同じ曲で通常の組み合わせを超えるパート1つ。F06・QRQ19）。本人が理由を書いて申請し、そのイベントの担当管理者（または全体管理者）が承認したときに初めて登録される。
/// 申請中も枠は確保しない。<c>SlotId</c> は演奏枠のId（本人×イベント×枠で、確認待ちは1件まで〔部分一意索引〕）。<c>Reason</c> は申請理由（3〜500字）で、判断・取り下げをすると空文字へ消去する。
/// <c>Status</c>：Pending／Approved／Rejected／Cancelled（本人の取り下げ）。時刻はUTCのUnix秒。
/// </summary>
public sealed class PartExceptionRequest
{
    public string Id { get; set; } = "";
    public string EventId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string SlotId { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Status { get; set; } = "Pending";
    public long CreatedAt { get; set; }
    public long? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
}
