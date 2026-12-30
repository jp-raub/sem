// 保全済み旧mainからモデル宣言のみを抽出。サービス・画面・起動処理は含めない。

namespace Sem.Web.Core;
public sealed class EventSpectator {
 public string EventId {get;set;}="";public string UserId {get;set;}="";
 public string RegisteredAt {get;set;}="";public string RegisteredBy {get;set;}="";
}

/// <summary>観覧のキャンセル待ち。上限に達した観覧申込みを、先着順（Sequence。イベント内で単調増加）に並べる。枠が空くと先頭から <c>EventSpectators</c> へ繰り上げて行を消す。</summary>
public sealed class EventSpectatorWait {
 public string EventId {get;set;}="";public string UserId {get;set;}="";
 public long Sequence {get;set;}
 public string RegisteredAt {get;set;}="";public string RegisteredBy {get;set;}="";
}

/// <summary>パート参加の仮申し込みのロック（5分。期限は <c>ExpiresAt</c>）。1枠＝1行（主キー SlotId）で、ロック中の枠は他の人が選べない。期限切れの行は次の操作で消す。</summary>
public sealed class EventSlotLock {
 public string SlotId {get;set;}="";public string EventId {get;set;}="";public string UserId {get;set;}="";
 public string LockedAt {get;set;}="";public string ExpiresAt {get;set;}="";
}

public sealed class RegistrationOperation {
 public string Id {get;set;}="";public string EventId {get;set;}="";
 public string ActorId {get;set;}="";public string SubjectId {get;set;}="";
 public string PhaseId {get;set;}="";public string Kind {get;set;}="";
 public string Reason {get;set;}="";public string At {get;set;}="";
 public string RequestHash {get;set;}="";public string ResultJson {get;set;}="";
}


public sealed class EventParticipantState {
 public string EventId {get;set;}="";public string UserId {get;set;}="";public long RowVersion {get;set;}
}

/// <summary>日時・会場の変更通知の送信待ち（イベントごとに最大1行）。概要の保存で開催日・開場日時・会場が変わるたびに記録し、最後の変更から10分たったら現在値と比べて通知する（QNT27・30・31）。
/// Base* は最初の変更の直前の値（連続して直しても変更前は最初の値のまま）。通知を送る（または元に戻っていて不要）と行を消す。</summary>
public sealed class EventChangeNotice {
 public string EventId {get;set;}="";
 public string BaseScheduledDate {get;set;}=""; public string? BaseOpensAt {get;set;} public string BaseLocation {get;set;}="";
 public long LastChangedAt {get;set;}
}
