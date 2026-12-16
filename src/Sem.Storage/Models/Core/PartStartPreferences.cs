// 保全済み旧mainからモデル宣言のみを抽出。サービス・画面・起動処理は含めない。
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
namespace Sem.Web.Core;
// A personal opt-in, not a device permission, recipient snapshot or delivery queue.
public sealed class PartStartPreference {
 public string EventId {get;set;}=""; public string UserId {get;set;}=""; public string PartId {get;set;}="";
 public bool Enabled {get;set;} public long Version {get;set;} public long ChangedAt {get;set;} public long?ArmedAt{get;set;} public long?ArmedProgressVersion{get;set;}
}

// Personal opt-out of optional notifications. No row means the user receives both (opt-out model).
public sealed class UserNotificationPreference {
 public string UserId {get;set;}=""; public bool ManualPushOptedOut {get;set;} public bool DailyDigestOptedOut {get;set;} public long Version {get;set;} public long ChangedAt {get;set;}
}

// 利用者ごとの「イベントの既定」（開催・曲準備・曲開始 × Push・メール。T64・docs/runtime/NOTIFICATION-CHANNELS-DESIGN.ja.md）。
// 行なし＝コード上の既定値（Push＝開催ON・準備ON・開始OFF／メール＝すべてOFF。NotificationDefaults の1か所）・Version 0。既定を変えても作成済みのイベントには影響しない。
public sealed class UserEventNotificationDefault {
 public string UserId {get;set;}="";
 public bool PushOpening {get;set;} public bool PushPreparation {get;set;} public bool PushPartStart {get;set;}
 public bool MailOpening {get;set;} public bool MailPreparation {get;set;} public bool MailPartStart {get;set;}
 public long Version {get;set;} public long ChangedAt {get;set;}
}

// イベント×利用者の「あなたへの通知」。行なし＝設定なし（既存イベントは現在の規則のまま。Push判定は絞り込まない）。管理者の EventPushRule の内側でだけ効く。
// CopiedFromDefaultAt は、その時点の既定をコピーした（遅延コピー・デフォルトに戻す）時刻。コピーしていない行（直接保存）は null。
public sealed class EventNotificationSetting {
 public string EventId {get;set;}=""; public string UserId {get;set;}="";
 public bool PushOpening {get;set;} public bool PushPreparation {get;set;} public bool PushPartStart {get;set;}
 public bool MailOpening {get;set;} public bool MailPreparation {get;set;} public bool MailPartStart {get;set;}
 public long Version {get;set;} public long ChangedAt {get;set;} public long? CopiedFromDefaultAt {get;set;}
}
