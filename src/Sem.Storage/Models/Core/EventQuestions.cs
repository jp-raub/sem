// 保全済み旧mainからモデル宣言のみを抽出。サービス・画面・起動処理は含めない。

namespace Sem.Web.Core;
public sealed class EventQuestion {
 public string Id {get;set;}=Guid.NewGuid().ToString();public string EventId {get;set;}="";
 public string Text {get;set;}="";public string Type {get;set;}="YesNo";
 public bool Required {get;set;}public bool Disabled {get;set;}public bool Public {get;set;}public bool PublicText {get;set;}
 public int SortOrder {get;set;}public string? DeletedAt {get;set;}
}

// Answers are written only through validated participation operations; management plans never expose values.
public sealed class EventQuestionAnswer {
 public string QuestionId {get;set;}="";public string UserId {get;set;}="";
 public string? Value {get;set;}public string UpdatedAt {get;set;}="";
}

/// <summary>イベントのチェックイン項目：受付時に参加者へ示す確認・対応事項の1件。保存は全件置換（並び順＝SortOrder）。</summary>
public sealed class EventCheckinItem {
 public string Id {get;set;}=Guid.NewGuid().ToString();public string EventId {get;set;}="";
 public string Text {get;set;}="";public int SortOrder {get;set;}
}

/// <summary>新規イベントへ複写するチェックイン項目の既定値（サービス管理のイベントプリセット）。</summary>
public sealed class CheckinItemPreset {
 public string Id {get;set;}=Guid.NewGuid().ToString();
 public string Text {get;set;}="";public int SortOrder {get;set;}
}

/// <summary>参加者本人によるチェックイン項目の確認の記録。受付の完了とは別に持ち、未確認でも受付は止めない（将来「確認まで待つ」へ変えられるよう受付の表には依存させない）。</summary>
public sealed class EventCheckinConfirmation {
 public string EventId {get;set;}="";public string UserId {get;set;}="";
 public string ConfirmedAt {get;set;}="";public string ItemsHash {get;set;}="";
}
