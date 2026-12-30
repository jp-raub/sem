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
}

// 開催・準備・開始のメール配信（T64-2。docs/runtime/NOTIFICATION-CHANNELS-DESIGN.ja.md）。宛先メールは持たず、送信時点の本人の確認済みアドレスへ送る（保存列に個人情報を置かない）。
// Id は (EventId, EntryId, UserId) から決まる値で、同じ人・同じ通知は一度だけ（一意索引も同じ組）。EntryId は opening／prep:{partId}／start:{partId}。
// SourceFingerprint と RuleVersion は EventPushDelivery と同じ意味（予約・本人の開始設定の内容の指紋と版）。Error は固定語だけ。
public sealed class EventMailDelivery {
 public string Id {get;set;}=""; public string EventId {get;set;}=""; public string EntryId {get;set;}=""; public string Kind {get;set;}=""; public string UserId {get;set;}="";
 public string SourceFingerprint {get;set;}=""; public long RuleVersion {get;set;} public long Due {get;set;} public long Expires {get;set;}
 public string Status {get;set;}="Pending"; public int Attempts {get;set;} public string? Claim {get;set;} public long? LeaseUntil {get;set;} public long? SentAt {get;set;} public string? Error {get;set;}
}

// 利用者ごとの最終ログイン日時（要件F01）。パスキーでのログイン成功（セッション発行）の時だけ更新し、行がない人は「不明」（作成日時などで推測補完しない）。
// LastLoginAt はUTCのUnix秒。認証表（AspNetUsers）を変えないよう別表にする。
public sealed class UserLastLogin {
 public string UserId {get;set;}=""; public long LastLoginAt {get;set;}
}

// 本人宛てのサービス通知（イベントに属さないもの）のうち、本人がオフにした種類。行がない＝オン（既定。現在の動作と同じ）。
// 本人確認・安全に関わる種類は、ここに行があっても常に送る（コードの一覧 ServiceNoticeKinds が決める）。
public sealed class UserServiceNoticeOptOut {
 public string UserId {get;set;}=""; public string Kind {get;set;}=""; public long ChangedAt {get;set;}
}

// 本人の通知の種類ごとの受け取り設定（メール・プッシュ・何分前）。行がない＝既定（コードの NotificationKindRules が本人の状況から決める）。
// 保存する値は本人の「設定」で、プッシュが使えない間のメール必須などの実効値は保存せず、読むときにコードが決める。LeadMinutes は「何分前」がある種類だけ（NULL＝その種類の既定）。
public sealed class UserNotificationKindSetting {
 public string UserId {get;set;}=""; public string Kind {get;set;}="";
 public bool MailEnabled {get;set;} public bool PushEnabled {get;set;} public int? LeadMinutes {get;set;}
 public long Version {get;set;} public long ChangedAt {get;set;}
}

// アクセスした端末の最小の記録。ログイン成功時に、種類（PC・スマートフォン・タブレット）・ブラウザー・OSの粗い分類で1行にまとめる。
// IPアドレス・生のUser-Agent・端末の識別子（Cookie等）は残さない。同じ分類の端末は区別できない。
public sealed class AccountDevice {
 public string Id {get;set;}=""; public string UserId {get;set;}=""; public string DeviceClass {get;set;}=""; public string Browser {get;set;}=""; public string Os {get;set;}="";
 public long FirstSeenAt {get;set;} public long LastSeenAt {get;set;}
}
