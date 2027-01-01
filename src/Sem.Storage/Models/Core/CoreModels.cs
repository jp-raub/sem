// 保全済み旧mainからモデル宣言のみを抽出。サービス・画面・起動処理は含めない。

namespace Sem.Web.Core;

public sealed class ServiceSettings
{
    public int Id { get; set; } = 1;
    public string Name { get; set; } = "SEM";
    public string Description { get; set; } = "";
    public long RowVersion { get; set; }
    // Retention days for finished delivery records (Push, business mail, daily digest): -1 unlimited, 0 keep none, n>=1 days. Deletion job is a later change.
    public int DeliveryRetentionDays { get; set; } = 90;
    // 日次ダイジェスト（管理者向けメール）を送り始める時刻（JST、0〜23時）。既定は8時。全体管理者が変更できる（T50）。
    public int DailyDigestHourJst { get; set; } = 8;
    // 同じ送信時刻の「分」（JST、0〜59）。既定は0分（HH:00）。全体管理者が HH:mm で選べる。
    public int DailyDigestMinuteJst { get; set; }
}

// 日次バックアップの実行時刻（唯一の行 Id=1。行なし＝既定の 03:30 JST・版0）。JST固定で、コンテナのTZに依存しない。
public sealed class BackupSchedule
{
    public int Id { get; set; } = 1;
    // JSTの0時からの分（0〜1439）。
    public int TimeOfDayMinutesJst { get; set; } = 210;
    public long Version { get; set; }
    public long UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

// メール文面テンプレート（業務通知）。種類IDごとに1行・履歴なし（docs/runtime/MAIL-TEMPLATE-STORAGE-DESIGN.ja.md 1.2）。
// 行なし＝一度も編集していない＝既定文面。「既定に戻す」は行を消さず件名・本文を NULL にして版を+1する（ABA対策）。
public sealed class MailTemplate
{
    public string KindId { get; set; } = "";
    public string? SubjectTemplate { get; set; }
    public string? BodyTemplate { get; set; }
    public long Version { get; set; } = 1;
    public long UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

// メール文面の共通項目（サービス名・署名）。唯一の行 Id=1（行なし＝SEM・署名なし・版0）。同 1.3。
public sealed class MailTemplateSettings
{
    public int Id { get; set; } = 1;
    public string ServiceName { get; set; } = "SEM";
    public string Signature { get; set; } = "";
    public long Version { get; set; } = 1;
    public long UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

// メール送信設定（SMTP）の改訂。追記で積み、上書き保存しない（docs/runtime/MAIL-SETTINGS-WEB-DESIGN.ja.md 3.2）。
// 秘密はパスワードだけで、平文の列は持たない：Data Protection（目的 SEM.MailSettings.v1）の Protect(byte[]) の出力をそのまま BLOB で置く。
public sealed class MailSettingsRevision
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Host { get; set; } = "";
    // 587／465／2525 だけ（CHECK）。
    public int Port { get; set; }
    // 0＝StartTls、1＝SslOnConnect。平文の接続方式は持たない。
    public int Security { get; set; }
    // Username と ProtectedPassword は両方NULL（認証なし）か両方非NULL。
    public string? Username { get; set; }
    public byte[]? ProtectedPassword { get; set; }
    public string FromAddress { get; set; } = "";
    public string FromDisplayName { get; set; } = "";
    public long CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public long? VerifiedAt { get; set; }
    public string? VerifiedBy { get; set; }
    // Draft／Verified／Superseded。
    public string State { get; set; } = "Draft";
    public long RowVersion { get; set; }
}

// メール送信設定の有効・直前の改訂を指す唯一の行（Id=1。行なし＝未設定）。切替ごとに Epoch+1（expectedEpoch の条件付き更新）。
public sealed class MailSettingsState
{
    public int Id { get; set; } = 1;
    public string? ActiveRevisionId { get; set; }
    public string? PreviousRevisionId { get; set; }
    public long Epoch { get; set; }
    public long ChangedAt { get; set; }
    public string ChangedBy { get; set; } = "";
}

public sealed class UserProfile
{
    public string UserId { get; set; } = "";
    public string Reading { get; set; } = "";
    public string CallName { get; set; } = "";
    public string SocialJson { get; set; } = "[]";
    public string Icon { get; set; } = "";
    public long RowVersion { get; set; }
}

public sealed class ProfileQuestion
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Text { get; set; } = "";
    public string Type { get; set; } = "Text";
    public bool Enabled { get; set; } = true;
    public int SortOrder { get; set; }
    public long RowVersion { get; set; }
}

public sealed class ProfileAnswer
{
    public string UserId { get; set; } = "";
    public string QuestionId { get; set; } = "";
    public string Value { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

public sealed class ProfileQrCredential
{
    public string UserId { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public string IssuedAt { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
    public long RowVersion { get; set; }
}

public sealed class SessionEvent
{
    public string Icon { get; set; } = "";
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string DescriptionFormat { get; set; } = "text";
    public string Location { get; set; } = "";
    public string LocationUrl { get; set; } = "";
    public string ScheduledDate { get; set; } = "";
    public string? OpensAt { get; set; }
    public string AnnouncementMessage { get; set; } = "";
    public int DefaultPrepSeconds { get; set; } = 600;
    public int? Capacity { get; set; }
    public bool RoundStarts { get; set; } = true;
    public string ClockFormat { get; set; } = "seconds";
    public string DurationFormat { get; set; } = "units";
    public string SongIcon { get; set; } = "🎵";
    public string? PlannedEndAt { get; set; }
    // Compatibility visibility cache; the active Phases row is authoritative for phase kind.
    public string PhaseKind { get; set; } = "Hidden";
    public bool ManualPhaseOverride { get; set; }
    // Server-only import guard state. Existing events remain unknown after migration.
    public bool ImportHistoryKnown { get; set; }
    public bool HasEverRegistrationPhase { get; set; }
    // 本人による登録の取り消し（my-releases）をこのイベントで許可するか。管理者がイベントごとに設定する。既定はfalse（運営へ相談。採用mockの案内と同じ）。
    public bool SelfReleaseAllowed { get; set; }
    // 観覧のキャンセル待ち：上限に達した観覧申込みをキャンセル待ちとして受け付けるか（イベントごと。既定false）。期限（WaitlistDeadline）は null なら開催日の7日前の終日（日本時間）まで。
    public bool WaitlistEnabled { get; set; }
    public string? WaitlistDeadline { get; set; }
    // 募集の期間が終わったあと、開催日時までの間の表示（QTT12=B）。false＝直前のフェーズを維持（既定）、true＝閲覧のみへ切り替える。イベント管理者以上が選ぶ。
    public bool ViewAfterRecruitment { get; set; }
    public List<EventPhase> Phases { get; set; } = [];
    public string CreatedAt { get; set; } = "";
    public long RowVersion { get; set; }
    public List<EventAdmin> Admins { get; set; } = [];
}

public sealed class EventAdmin
{
    public string EventId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string GrantedAt { get; set; } = "";
}

public sealed class RevokedAuthSession
{
    public string TokenHash { get; set; } = "";
    public string UserId { get; set; } = "";
    public string RevokedAt { get; set; } = "";
}


/// <summary>Per-user normalized image and independent optimistic-concurrency version.</summary>
public sealed class ProfileImage
{
    public string UserId { get; set; } = "";
    public byte[] Data { get; set; } = [];
    public int Width { get; set; }
    public int Height { get; set; }
    public long RowVersion { get; set; }
}

// イベント単位ロールバックの実行記録（実行1回＝1行。docs/runtime/EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md 5.1）。操作記録なので削除しない。
public sealed class EventRollbackOperation
{
    public string Id { get; set; } = "";
    public string EventId { get; set; } = "";
    public string ActorId { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public string SnapshotId { get; set; } = "";
    // auto／manual／prerb。
    public string SnapshotKind { get; set; } = "";
    public long SnapshotAt { get; set; }
    public string PreRollbackSnapshotId { get; set; } = "";
    public long PreRollbackAt { get; set; }
    public string PreviewFingerprint { get; set; } = "";
    public string Reason { get; set; } = "";
    public int AffectedUsers { get; set; }
    // Unconnected／Queued／NotRequired（通知はPR⑤で接続する）。
    public string NotificationState { get; set; } = "Unconnected";
    public long AcceptedAt { get; set; }
    // 表ごとの件数だけ（利用者ID・名前・理由は入れない）。
    public string ResultJson { get; set; } = "";
}

// ロールバックで参加登録が変わった人（実行時点の影響一覧。docs/runtime/EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md 5.2）。
public sealed class EventRollbackAffectedUser
{
    public string OperationId { get; set; } = "";
    public string UserId { get; set; } = "";
    // added／removed／changed。
    public string Change { get; set; } = "";
    // active／disabled（実行時点）。
    public string UserStatus { get; set; } = "";
    public string ChangeHash { get; set; } = "";
    // Pending／Skipped／Queued。
    public string NoticeState { get; set; } = "Pending";
}

// ロールバック後の参加登録変更の知らせのメール配信（docs/runtime/EVENT-BACKUP-ROLLBACK-DESIGN.ja.md 9・10.2、EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md 8章。T57 PR⑤）。
// 宛先メール・本文・件名は保存しない（送信時点の本人の確認済みアドレスへ、固定文＋イベント名＋日時だけで組み立てる）。理由・操作者・他人の情報は持たない。
// Id は (OperationId, UserId) から決まる値（同じ実行・同じ人は一度だけ。一意索引も同じ組）。ChangedAt は実行の時刻（本文の日時）。Error は固定語だけ。
public sealed class EventRollbackMail
{
    public string Id { get; set; } = "";
    public string OperationId { get; set; } = "";
    public string EventId { get; set; } = "";
    public string UserId { get; set; } = "";
    public long ChangedAt { get; set; }
    public long Due { get; set; }
    public long Expires { get; set; }
    // Pending／Sending／Sent／Cancelled／Failed。
    public string Status { get; set; } = "Pending";
    public int Attempts { get; set; }
    public string? Claim { get; set; }
    public long? LeaseUntil { get; set; }
    public long? SentAt { get; set; }
    public string? Error { get; set; }
}
