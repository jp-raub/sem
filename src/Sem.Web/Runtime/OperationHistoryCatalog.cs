namespace Sem.Web.Runtime;

/// <summary>
/// サービス管理の「操作履歴」の列「操作項目2（システムの設定項目）」と「操作内容」を決める表。<c>Audits.Action</c>（各サービスの定数と同じ文字列。サービスは直接参照しない）から引く。
/// 表にある操作は「システム」の操作として扱い、無い操作は、対象がイベントなら「イベント」（操作内容は <see cref="EventAuditReader.ActionLabel"/>）、それ以外は「システム／その他」とする。
/// 設定項目の名前は、サービス管理のメニュー（共通設定・イベントのプリセット設定・通知設定・ユーザー管理・バックアップ管理）に合わせる。
/// </summary>
public static class OperationHistoryCatalog
{
    public const string Other = "その他", UnknownAction = "その他の操作";

    static readonly Dictionary<string, (string Item, string Label)> System = new(StringComparer.Ordinal)
    {
        ["SiteSettingsUpdated"] = ("共通設定／サイトの設定", "サイト名・説明などの変更"),
        ["DeliveryRetentionChanged"] = ("共通設定／サイトの設定", "送信記録の保持日数の変更"),
        ["DailyDigestHourChanged"] = ("共通設定／サイトの設定", "日次ダイジェストの送信時刻の変更"),
        ["SiteThemeChanged"] = ("共通設定／UIの設定", "サイトの既定のデザイン・配色の変更"),
        ["SiteCustomCssChanged"] = ("共通設定／UIの設定", "サイトのカスタムCSSの変更"),
        ["SystemThemeCreated"] = ("共通設定／UIの設定", "配色の追加"),
        ["SystemThemeUpdated"] = ("共通設定／UIの設定", "配色の変更"),
        ["SystemThemeDeleted"] = ("共通設定／UIの設定", "配色の削除"),
        ["ProfileQuestionUpdated"] = ("共通設定／プロフィールの設問", "プロフィール設問の変更"),
        ["ProfileQuestionEnabledChanged"] = ("共通設定／プロフィールの設問", "プロフィール設問の使用状態の変更"),
        ["ProfileQuestionMoved"] = ("共通設定／プロフィールの設問", "プロフィール設問の並び替え"),
        ["ProfileQuestionDeleted"] = ("共通設定／プロフィールの設問", "プロフィール設問の削除"),
        ["NoticeQuestionSetCreated"] = ("参加者への通知／設問セット", "通知の設問セットの作成"),
        ["NoticeQuestionSetUpdated"] = ("参加者への通知／設問セット", "通知の設問セットの変更"),
        ["NoticeQuestionSetDeleted"] = ("参加者への通知／設問セット", "通知の設問セットの削除"),
        ["EventPresetUpdated"] = ("イベントのプリセット設定", "イベントのプリセットの変更"),
        ["PartPresetUpdated"] = ("イベントのプリセット設定／演奏パート", "演奏パートのプリセットの変更"),
        ["PartPresetMoved"] = ("イベントのプリセット設定／演奏パート", "演奏パートのプリセットの並び替え"),
        ["PartPresetDeleted"] = ("イベントのプリセット設定／演奏パート", "演奏パートのプリセットの削除"),
        // 本人が行う、通知を受け取る端末の操作（マイアカウント）。操作者がその利用者本人。
        ["PushDeviceRegistered"] = ("マイアカウント／通知を受け取る端末", "端末の登録"),
        ["PushDeviceRebound"] = ("マイアカウント／通知を受け取る端末", "端末の登録の更新（登録済みの端末の付け替え）"),
        ["PushDeviceUnregistered"] = ("マイアカウント／通知を受け取る端末", "端末の登録の解除"),
        ["PushDeviceReleased"] = ("マイアカウント／通知を受け取る端末", "端末の登録の解放（端末側からの解除）"),
        ["PushDeviceRemoved"] = ("マイアカウント／通知を受け取る端末", "端末の削除"),
        ["PushDeviceGone"] = ("マイアカウント／通知を受け取る端末", "端末の登録の失効（送信で購読が無効と分かった）"),
        ["PushDeviceTestSent"] = ("マイアカウント／通知を受け取る端末", "テスト通知の送信"),
        // サーバー側（起動時・保守画面・運用者）が書く操作。操作者は利用者ではなく、固定の名前で示す（GlobalAuditReader）。
        ["MigrationApplied"] = ("サービスの運用／データベースの更新", "マイグレーションの適用（データベースの更新）"),
        ["BackupRestored"] = ("バックアップ管理／サービス全体の復旧", "バックアップからのサービス全体の復旧"),
        ["BackupDeleted"] = ("バックアップ管理／バックアップ一覧", "バックアップの削除"),
        // メールの送信サーバー（SMTP）の設定。操作の名前は Authentication の MailSettingsService の定数（ドット区切り）。旧の4つは既存の行の表示用（いまは書かない）。
        ["mail-settings.submitted"] = ("通知設定／メールの送信サーバー", "送信サーバーの設定の変更の申請"),
        ["mail-settings.resent"] = ("通知設定／メールの送信サーバー", "変更の承認メールの再送"),
        ["mail-settings.approved"] = ("通知設定／メールの送信サーバー", "送信サーバーの設定の変更の承認（有効化）"),
        ["mail-settings.cancelled"] = ("通知設定／メールの送信サーバー", "送信サーバーの設定の変更の取り下げ"),
        ["mail-settings.activated"] = ("通知設定／メールの送信サーバー", "送信サーバーの初回設定の有効化"),
        ["mail-settings.draft"] = ("通知設定／メールの送信サーバー", "送信サーバーの設定の下書き（旧）"),
        ["mail-settings.test-sent"] = ("通知設定／メールの送信サーバー", "テスト送信（旧）"),
        ["mail-settings.verified"] = ("通知設定／メールの送信サーバー", "接続の確認（旧）"),
        ["mail-settings.rolled-back"] = ("通知設定／メールの送信サーバー", "設定を前の状態へ戻す（旧）"),
        ["MailTemplateUpdated"] = ("通知設定／メール文面", "メール文面の変更"),
        ["MailTemplateReset"] = ("通知設定／メール文面", "メール文面を既定に戻す"),
        ["MailTemplateSettingsUpdated"] = ("通知設定／メール通知の署名", "共通項目（サービス名・署名）の変更"),
        ["MailTemplateSettingsReset"] = ("通知設定／メール通知の署名", "共通項目（サービス名・署名）を既定に戻す"),
        ["AdminNotificationPreferencesChanged"] = ("通知設定／管理者向け通知", "管理者向け通知の受け取り方法の変更"),
        ["NotificationPreferencesChanged"] = ("個人の通知設定", "通知の受け取り方法の変更"),
        ["BackupManualRun"] = ("バックアップ管理", "手動バックアップの実行"),
        ["BackupScheduleChanged"] = ("バックアップ管理／バックアップ設定", "バックアップの設定変更"),
        ["BackupRestoreRequested"] = ("バックアップ管理", "サービス全体の復旧の依頼"),
        ["BackupRestoreCancelled"] = ("バックアップ管理", "サービス全体の復旧の取り消し"),
        ["ServiceSettingsRestored"] = ("バックアップ管理", "サービス設定を保管の時点へ戻す"),
        ["InvitationRequested"] = ("ユーザー管理／招待", "招待リンクの依頼"),
        ["InvitationRequestApproved"] = ("ユーザー管理／招待", "招待リンクの依頼を承認"),
        ["InvitationRequestRejected"] = ("ユーザー管理／招待", "招待リンクの依頼を否認"),
        ["InvitationDirectIssued"] = ("ユーザー管理／招待", "招待リンクの発行"),
        ["InvitationEmergencyRevoked"] = ("ユーザー管理／招待", "招待リンクの無効化"),
        ["ProfileQRLinkIssued"] = ("ユーザー管理／招待", "プロフィールQRのリンク発行"),
        ["JoinCompleted"] = ("ユーザー管理／登録", "招待からの登録の完了"),
        ["PrivilegedSetupCompleted"] = ("ユーザー管理／登録", "特権アカウントの初期設定の完了"),
        ["AdminRoleGranted"] = ("ユーザー管理／権限", "管理者権限の付与"),
        ["AdminRoleRevoked"] = ("ユーザー管理／権限", "管理者権限の解除"),
        ["AccountDeletionRequested"] = ("ユーザー管理／アカウント", "アカウント削除の申請"),
        ["AccountDeletionCancelled"] = ("ユーザー管理／アカウント", "アカウント削除の申請の取り下げ"),
        ["AccountDeleted"] = ("ユーザー管理／アカウント", "アカウント削除の承認"),
        ["AccountDeletionRejected"] = ("ユーザー管理／アカウント", "アカウント削除の否認"),
        ["AccountRecoveryRequested"] = ("ユーザー管理／アカウント", "履歴の引き継ぎの申請"),
        ["AccountRecoveryCancelled"] = ("ユーザー管理／アカウント", "履歴の引き継ぎの申請の取り下げ"),
        ["AccountRecovered"] = ("ユーザー管理／アカウント", "履歴の引き継ぎの承認"),
        ["AccountRecoveryRejected"] = ("ユーザー管理／アカウント", "履歴の引き継ぎの否認"),
        ["PasskeyRecoveryStarted"] = ("ユーザー管理／アカウント", "パスキー復旧の開始"),
        ["PasskeyRecoveryCompleted"] = ("ユーザー管理／アカウント", "パスキー復旧の完了"),
        ["PasskeyRecoveryCancelled"] = ("ユーザー管理／アカウント", "パスキー復旧の取り消し"),
    };

    /// <summary>システムの操作なら（設定項目, 操作内容）。イベントの操作・未知の操作は null。</summary>
    public static (string Item, string Label)? SystemOperation(string action) => System.TryGetValue(action, out var v) ? v : null;
}
