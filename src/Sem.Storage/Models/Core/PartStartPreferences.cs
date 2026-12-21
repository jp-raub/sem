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
// ManualMailOptedIn（T58 Q41=A）は管理者の任意通知をメールでも受け取るオプトイン。既定 false（行なし・既存の行とも受け取らない）。
public sealed class UserNotificationPreference {
 public string UserId {get;set;}=""; public bool ManualPushOptedOut {get;set;} public bool DailyDigestOptedOut {get;set;} public bool ManualMailOptedIn {get;set;} public long Version {get;set;} public long ChangedAt {get;set;}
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
 // 曲の開始通知の範囲（T66）。"PerSong"＝曲ごとの指定（PartStartPreference）がある曲だけ、"All"＝本人が担当する全曲。"All" にした時点より後の実開始だけが対象（遡及しない）：
 // PartStartScopeArmedAt（切替時刻）・PartStartScopeArmedProgressVersion（切替時の進行の版）は "All" のときだけ値を持つ（PartStartPreference の ArmedAt／ArmedProgressVersion と同じ意味）。
 public string PartStartScope {get;set;}="PerSong"; public long? PartStartScopeArmedAt {get;set;} public long? PartStartScopeArmedProgressVersion {get;set;}
}

// 開催・準備・開始のメール配信（T64-2。docs/runtime/NOTIFICATION-CHANNELS-DESIGN.ja.md）。宛先メールは持たず、送信時点の本人の確認済みアドレスへ送る（保存列に個人情報を置かない）。
// Id は (EventId, EntryId, UserId) から決まる値で、同じ人・同じ通知は一度だけ（一意索引も同じ組）。EntryId は opening／prep:{partId}／start:{partId}。
// SourceFingerprint と RuleVersion は EventPushDelivery と同じ意味（予約・本人の開始設定の内容の指紋と版）。Error は固定語だけ。
public sealed class EventMailDelivery {
 public string Id {get;set;}=""; public string EventId {get;set;}=""; public string EntryId {get;set;}=""; public string Kind {get;set;}=""; public string UserId {get;set;}="";
 public string SourceFingerprint {get;set;}=""; public long RuleVersion {get;set;} public long Due {get;set;} public long Expires {get;set;}
 public string Status {get;set;}="Pending"; public int Attempts {get;set;} public string? Claim {get;set;} public long? LeaseUntil {get;set;} public long? SentAt {get;set;} public string? Error {get;set;}
}
