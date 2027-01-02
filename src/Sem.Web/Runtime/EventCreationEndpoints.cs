using Microsoft.Extensions.DependencyInjection.Extensions;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using Sem.Authentication;
namespace Sem.Web.Runtime;

/// <summary>イベント管理（作成）の調整値（暫定値）。IP別は固定窓のレート制限、ユーザー別は認証後に数える。</summary>
public sealed class EventAdminOptions
{
    public int IpPermitLimit { get; set; } = 60;
    public int CreateUserPermitLimit { get; set; } = 10;
    public int EditorUserPermitLimit { get; set; } = 30;
    /// <summary>概要保存（WP09 PR②）のユーザー別上限（暫定値）。</summary>
    public int OverviewSaveUserPermitLimit { get; set; } = 30;
    /// <summary>ヘッダー画像の保存・削除のユーザー別上限（暫定値。画像変換はCPUを使うため低め）。</summary>
    public int HeaderImageUserPermitLimit { get; set; } = 10;
    /// <summary>ヘッダー画像の出力PNGの上限。既定・上限とも1MiB（検査では小さくして上限超過の拒否を確認する）。</summary>
    public int HeaderImageMaxOutputBytes { get; set; } = EventHeaderImageProcessor.MaxOutputBytes;
    /// <summary>フェーズ保存（WP10 PR①）のユーザー別上限（暫定値）。</summary>
    public int PhaseSaveUserPermitLimit { get; set; } = 30;
    /// <summary>パートのプリセット保存（WP11 PR①）のユーザー別上限（暫定値）。</summary>
    public int PartPresetSaveUserPermitLimit { get; set; } = 30;
    /// <summary>イベントプリセット（フェーズ・タイムテーブル・設問）の保存のユーザー別上限（暫定値）。</summary>
    public int EventPresetSaveUserPermitLimit { get; set; } = 30;
    /// <summary>タイムテーブル保存（WP12 PR①）のユーザー別上限（暫定値）。</summary>
    public int TimetableSaveUserPermitLimit { get; set; } = 30;
    /// <summary>タイムテーブル取込のプレビュー（WP21 PR①）のユーザー別上限（暫定値）。</summary>
    public int TimetableImportUserPermitLimit { get; set; } = 20;
    /// <summary>公開Spreadsheet取込（T42）を有効にするか。既定は無効（外向き通信を持つため、運用者が環境変数 SEM_SHEET_IMPORT=1 で明示する）。</summary>
    public bool SheetImportEnabled { get; set; }
    /// <summary>公開Spreadsheet取込（T42）のユーザー別上限（外向き通信を伴うため、CSVのプレビューより低い暫定値）。</summary>
    public int SheetImportUserPermitLimit { get; set; } = 6;
    /// <summary>イベント設問の保存（WP13 PR①）のユーザー別上限（暫定値）。</summary>
    public int QuestionSaveUserPermitLimit { get; set; } = 30;
    /// <summary>イベント設問の回答一覧の閲覧のユーザー別上限（暫定値。IP別は既存の読取の枠）。</summary>
    public int AnswerListUserPermitLimit { get; set; } = 30;
    /// <summary>プロフィール設問の保存（WP13 PR③）のユーザー別上限（暫定値）。</summary>
    public int ProfileQuestionSaveUserPermitLimit { get; set; } = 30;
    /// <summary>担当管理者の割当の保存（WP14 PR①）のユーザー別上限（暫定値）。</summary>
    public int AdminAssignUserPermitLimit { get; set; } = 30;
    /// <summary>担当管理者の候補検索（WP14 PR①）のユーザー別上限（暫定値）。</summary>
    public int AdminCandidateUserPermitLimit { get; set; } = 30;
    /// <summary>代理登録の対象者の検索・一覧（PR②。入力に合わせた絞り込みで連続して呼ぶため多め。IPは既存の sem-event-admin）。</summary>
    public int ProxySearchUserPermitLimit { get; set; } = 120;
    /// <summary>代理登録の対象者の現状読取（PR②）：ユーザー別の1窓あたりの回数（暫定値。IPは既存の sem-event-admin）。</summary>
    public int ProxySubjectUserPermitLimit { get; set; } = 30;
    /// <summary>管理者による代理登録（PR③）：ユーザー別の1窓あたりの回数（暫定値。IPは既存の sem-event-admin）。</summary>
    public int ProxyRegisterUserPermitLimit { get; set; } = 20;
    /// <summary>管理者による代理の回答更新（PR④）：ユーザー別の1窓あたりの回数（暫定値。IPは既存の sem-event-admin）。</summary>
    public int ProxyAnswersUserPermitLimit { get; set; } = 20;
    /// <summary>管理者による演奏枠の解除・観覧申込みの削除（WP16 PR③）：ユーザー別の1窓あたりの回数。</summary>
    public int ReleaseUserPermitLimit { get; set; } = 30;
    /// <summary>本人による登録の取り消しの許可設定（イベントごと）：ユーザー別の1窓あたりの回数（暫定値。IPは既存の sem-event-admin）。</summary>
    public int SelfReleaseSettingUserPermitLimit { get; set; } = 30;
    /// <summary>全体管理権限の付与・解除（WP22 PR①）：ユーザー別の1窓あたりの回数（暫定値。権限変更は頻繁でない）。</summary>
    public int AdminRoleUserPermitLimit { get; set; } = 10;
    /// <summary>サイト設定の保存（WP22 PR③）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int SiteSettingsUserPermitLimit { get; set; } = 30;
    /// <summary>メール文面・共通項目の保存と既定へ戻す（T30 ③-3）：ユーザー別の1窓あたりの回数（暫定値。保存と既定へ戻すで同じ枠を共有する）。</summary>
    public int MailTemplateSaveUserPermitLimit { get; set; } = 10;
    /// <summary>リンクつき認証メールの文面の保存の再認証（T30 ⑤ 段階B-2）：options発行のユーザー別の1窓あたりの回数。</summary>
    public int MailTemplateReauthUserPermitLimit { get; set; } = 10;
    /// <summary>その再認証の失敗がこの回数に達した利用者は、<see cref="MailTemplateReauthFailureWindow"/> の間、options・保存とも 429 reauth-locked。</summary>
    public int MailTemplateReauthFailureLimit { get; set; } = 5;
    public TimeSpan MailTemplateReauthFailureWindow { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>テーマの保存（WP22 PR⑤）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int ThemeSaveUserPermitLimit { get; set; } = 30;
    /// <summary>招待依頼の送信（WP23 PR①）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int InvitationRequestUserPermitLimit { get; set; } = 5;
    /// <summary>招待依頼の判断（WP23 PR②）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int InvitationDecisionUserPermitLimit { get; set; } = 30;
    /// <summary>招待の直接発行（WP23 PR②）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int InvitationDirectUserPermitLimit { get; set; } = 10;
    /// <summary>招待の緊急失効（WP23 PR③）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int InvitationRevokeUserPermitLimit { get; set; } = 30;
    /// <summary>招待リンクの表示（WP23 PR④）：ユーザー別の1窓あたりの回数（暫定値。IPは既存の読取政策）。</summary>
    public int InvitationLinkUserPermitLimit { get; set; } = 30;
    /// <summary>Push購読の登録（WP24 PR①）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int PushRegisterUserPermitLimit { get; set; } = 10;
    /// <summary>Push購読の状態確認・設定取得（WP24 PR①）：ユーザー別の1窓あたりの回数（暫定値。解除・release・開始通知はPR②③で追加）。</summary>
    public int PushStatusUserPermitLimit { get; set; } = 30;
    /// <summary>Push購読の解除（unregister）（WP24 PR②）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int PushUnregisterUserPermitLimit { get; set; } = 30;
    /// <summary>Push購読の切り離し（release）（WP24 PR②）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int PushReleaseUserPermitLimit { get; set; } = 30;
    /// <summary>本人の購読端末の一覧（T40 PR-1）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int PushDeviceListUserPermitLimit { get; set; } = 30;
    /// <summary>本人の購読端末の個別解除（T40 PR-1）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int PushDeviceRemoveUserPermitLimit { get; set; } = 30;
    /// <summary>本人の「ほかの端末をすべて解除」（T40 PR-1）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int PushDeviceRemoveOthersUserPermitLimit { get; set; } = 30;
    /// <summary>端末別のテスト送信（T71 PR-T3a。T40 PR-2）：ユーザー別の1窓あたりの回数（暫定値。本人あたり1時間の上限とは別）。</summary>
    public int PushDeviceTestUserPermitLimit { get; set; } = 30;
    /// <summary>端末別のテスト送信：本人あたりの上限（暫定値。専用の制限器で数える）。</summary>
    public int PushDeviceTestHourlyLimit { get; set; } = 10;
    /// <summary><see cref="PushDeviceTestHourlyLimit"/> の窓（暫定値）。</summary>
    public TimeSpan PushDeviceTestHourlyWindow { get; set; } = TimeSpan.FromHours(1);
    /// <summary>端末別のテスト送信：同じ端末へ続けて送れない間隔（暫定値）。</summary>
    public TimeSpan PushDeviceTestCooldown { get; set; } = TimeSpan.FromMinutes(1);
    /// <summary>本人の開始通知（パートごとON/OFF）の保存（WP24 PR③）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int PushStartSaveUserPermitLimit { get; set; } = 60;
    /// <summary>管理者の任意通知の送信（WP25 PR③）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int ManualNotificationUserPermitLimit { get; set; } = 5;
    /// <summary>管理者の任意通知の宛先人数プレビュー（WP25 PR③）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int ManualNotificationPreviewUserPermitLimit { get; set; } = 30;
    /// <summary>管理者の任意通知の送信履歴（WP25 PR③）：ユーザー別の1窓あたりの回数（暫定値。IPは既存の sem-event-admin）。</summary>
    public int ManualNotificationHistoryUserPermitLimit { get; set; } = 30;
    /// <summary>管理ルール（開催通知・準備通知）の保存（WP25 PR⑥）：ユーザー別の1窓あたりの回数（暫定値。IPは既存の sem-event-admin）。</summary>
    public int PushRuleSaveUserPermitLimit { get; set; } = 30;
    /// <summary>サービス全体のPush配信の状態の読取：ユーザー別の1窓あたりの回数（暫定値。IPは既存の sem-event-admin／読取政策）。</summary>
    public int PushServiceReadUserPermitLimit { get; set; } = 30;
    /// <summary>日次バックアップの実行時刻設定の読取・保存：ユーザー別の1窓あたりの回数（暫定値。読取と保存は別の枠。IPは既存の sem-event-admin／読取政策）。</summary>
    public int BackupScheduleUserPermitLimit { get; set; } = 30;
    /// <summary>手動バックアップ（PR5）の状態取得・実行：ユーザー別の1窓あたりの回数（暫定値。読取と実行は別の枠。実行は別に10分のクールダウンがある）。</summary>
    public int BackupManualUserPermitLimit { get; set; } = 30;
    /// <summary>手動バックアップの実行要求が完了を待つ時間（暫定値）。超えたら 202 running を返し、実行は続く（結果はGETで取る）。</summary>
    public TimeSpan BackupManualWait { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>イベント単位スナップショットの一覧の読取（T57 PR②）：ユーザー別の1窓あたりの回数（暫定値）。</summary>
    public int EventSnapshotReadUserPermitLimit { get; set; } = 30;
    /// <summary>イベント単位スナップショットの手動取得（T57 PR②）：ユーザー別の1窓あたりの回数（暫定値。同じイベントは別に1分1件）。</summary>
    public int EventSnapshotManualUserPermitLimit { get; set; } = 5;
    /// <summary>ロールバックの影響プレビュー（T57 PR②）：ユーザー別の1窓あたりの回数（暫定値。差分計算が重いので小さく）。</summary>
    public int EventRollbackPreviewUserPermitLimit { get; set; } = 6;
    /// <summary>ロールバックの再認証のoptions発行（T57 PR③a）：ユーザー別の1窓あたりの回数（暫定値。設計 EVENT-ROLLBACK-EXECUTE-DESIGN 3.7）。</summary>
    public int EventRollbackReauthUserPermitLimit { get; set; } = 10;
    /// <summary>ロールバックの実行（T57 PR③c）：ユーザー別の1窓あたりの回数（暫定値。③aでは調整値だけ置き、実行APIはまだ無い）。</summary>
    public int EventRollbackRunUserPermitLimit { get; set; } = 3;
    /// <summary>ロールバックの再認証の失敗がこの回数に達した利用者は、<see cref="EventRollbackReauthFailureWindow"/> の間、options・実行とも 429 reauth-locked（暫定値）。</summary>
    public int EventRollbackReauthFailureLimit { get; set; } = 5;
    /// <summary>失敗を数える窓、および上限到達後のロック時間（暫定値）。</summary>
    public TimeSpan EventRollbackReauthFailureWindow { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>ロールバックの実行系API（再認証のoptions・実行）を有効にするか。<b>既定 false</b>（false の間は両方がイベント不明と同じ404。設計 4.11。既定を true にするのはPR⑤。検査ハーネスだけが true にする）。</summary>
    public bool EventRollbackExecuteEnabled { get; set; }
    /// <summary>ロールバックの実行系を使えるイベントを絞る（QRQ18＝A。検証用イベントだけで確かめるため）。空のときは絞らない（<see cref="EventRollbackExecuteEnabled"/> が true なら全イベント）。値は環境変数 <c>SEM_EVENT_ROLLBACK_EVENTS</c>（イベントIDをカンマ区切り）。</summary>
    public HashSet<string> EventRollbackOnlyEventIds { get; set; } = new(StringComparer.Ordinal);
    /// <summary>実行系を、このイベントで使えるか。無効の間、または許可リストにないイベントは false（どちらも不明イベントと同じ404にする）。</summary>
    public bool EventRollbackAllowed(string eventId) => EventRollbackExecuteEnabled && (EventRollbackOnlyEventIds.Count == 0 || EventRollbackOnlyEventIds.Contains(eventId));
    /// <summary>本人の通知オプトアウトの保存：ユーザー別の1窓あたりの回数（暫定値。IPは既存の sem-event-admin）。</summary>
    public int NotificationPreferenceUserPermitLimit { get; set; } = 30;
    /// <summary>本人の通知の既定（メール／Push × 開催・準備・開始）の読取・保存：ユーザー別の1窓あたりの回数（暫定値。T64-1）。</summary>
    public int NotificationDefaultsUserPermitLimit { get; set; } = 30;
    /// <summary>本人のイベントごとの通知設定（読取・保存・戻す）の1窓あたりの上限（T65。既定のAPIと同じ暫定値）。</summary>
    public int NotificationEventSettingsUserPermitLimit { get; set; } = 30;
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// 全体管理者のイベント作成API（WP09 PR①）。実認証モード（<c>MapSemEventList</c> 経由）だけに登録され、demoには存在しない。
/// 作成者は通常セッションの全体管理者だけ（用途限定セッションは403）。イベントIDはサーバーが生成し、クライアントから受けない。
/// </summary>
public static class EventCreationEndpoints
{
    public const string Policy = "sem-event-admin";
    public const string BackupStatePolicy = "sem-backup-state";
    /// <summary>イベントの通知読取（イベント管理タブの「通知のルール」。管理者が管理タブを開くたびに1回読まれる）：イベント詳細の読取（sem-event-read）の窓を食わないよう、IP別の別の窓にする。</summary>
    public const string NotificationReadPolicy = "sem-event-notification-read";
    public const int BodyLimit = 32 * 1024;
    const string Unauthenticated = "ログインしてください。";
    const string Forbidden = "この操作はこのログイン状態では使用できません。";
    const string NotAdmin = "イベントを作成できるのは全体管理者だけです。";
    const string Throttled = "時間をおいてお試しください。";
    const string Failed = "作成できませんでした。時間をおいて再度お試しください。";
    const string PresetConflict = "パートのプリセットが更新されています。開き直して最新の内容を確認してください。";
    const string OperationConflict = "この操作番号は別の内容で使用済みです。イベント一覧を確認してから開き直してください。";

    public static IServiceCollection AddSemEventAdmin(this IServiceCollection services)
    {
        services.AddOptions<EventAdminOptions>();
        services.Configure<EventAdminOptions>(o => o.SheetImportEnabled = Environment.GetEnvironmentVariable("SEM_SHEET_IMPORT") == "1"); // 検査の Configure は後から上書きできる
        // ロールバックの実行系（QRQ18＝A）：既定は無効。運用者が SEM_EVENT_ROLLBACK=1 で全イベント、SEM_EVENT_ROLLBACK_EVENTS=<id>,<id> で指定したイベントだけ有効にする（IDを指定すると、そのイベント以外は 1 でも無効）。
        services.Configure<EventAdminOptions>(o =>
        {
            var ids = (Environment.GetEnvironmentVariable("SEM_EVENT_ROLLBACK_EVENTS") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(x => x.Length <= 64 && x.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_')).Take(20);
            foreach (var x in ids) o.EventRollbackOnlyEventIds.Add(x);
            o.EventRollbackExecuteEnabled = Environment.GetEnvironmentVariable("SEM_EVENT_ROLLBACK") == "1" || o.EventRollbackOnlyEventIds.Count > 0;
        });
        services.TryAddSingleton<IPublicSheetFetcher>(_ => new HttpPublicSheetFetcher()); // 検査は先に別実装を登録する
        services.AddScoped<EventCreationService>();
        services.AddScoped<EventOverviewEditService>();
        services.AddScoped<EventHeaderImageService>();
        services.AddScoped<EventPhaseEditService>();
        services.AddScoped<EventTimetableEditService>();
        services.AddScoped<EventTimetableImportService>();
        services.AddScoped<EventQuestionEditService>();
        services.AddScoped<CheckinItemService>();
        services.AddScoped<EventAnswerListService>();
        services.AddScoped<EventAdminAssignService>();
        services.AddScoped<ProxySubjectService>();
        services.AddScoped<EventReleaseService>();
        services.AddScoped<EventSelfReleaseSettingService>();
        services.AddScoped<EventWaitlistSettingService>();
        services.AddScoped<PartPresetEditService>();
        services.AddScoped<EventPresetService>();
        services.AddScoped<AdminRoleEditService>();
        services.AddScoped<SiteSettingsEditService>();
        services.AddScoped<MailTemplateEditService>();
        services.AddScoped<ThemeEditService>();
        services.AddScoped<InvitationRequestService>();
        services.AddScoped<InvitationIssueService>();
        services.AddScoped<InvitationRevokeService>();
        services.AddScoped<AccountDeletionService>(); // アカウント削除（申請・承認・消去）
        services.AddScoped<AccountRecoveryService>(); // アカウント復旧（履歴の引き継ぎの申請・承認）
        services.AddScoped<AdminNotificationService>(); // 管理者向け通知の受け取り方法（メール・Push）
        services.AddScoped<InvitationLinkService>();
        services.AddScoped<ManualNotificationService>();
        services.AddScoped<PushDeviceService>();
        services.AddScoped<PushDeviceTestService>(); // 端末別テスト送信（T71 PR-T3a）
        services.AddSingleton<PushTestLimiter>();
        services.AddScoped<StartNotificationService>();
        services.AddScoped<EventPushRuleService>();
        services.AddScoped<PushServiceStatusService>();
        services.AddScoped<DeliveryFailureService>();
        services.AddScoped<BackupScheduleService>();
        // 手動バックアップ（PR5）。実行部（IBackupManualExecutor）は未登録＝無効（Program.csはPR4まで登録しない）。
        services.AddScoped<BackupManualStore>();
        services.AddSingleton<BackupManualCoordinator>();
        services.AddScoped<BackupListService>();
        services.AddScoped<ServiceSettingsRestoreService>();
        services.AddScoped<BackupCatalogService>();
        services.AddScoped<ServiceRestoreService>(); // サービス全体の復旧（予約まで。適用は次の起動時）
        services.TryAddSingleton<IServiceRestoreShutdown, HostServiceRestoreShutdown>(); // 予約の後にアプリを止める（検査は別実装を先に登録する）
        services.AddSingleton<MailTemplateReauthLock>(); // リンクつき認証メールの文面の保存の再認証の失敗ロック（メモリ上・有界。T30 ⑤ 段階B-2）
        services.AddSingleton<EventRollbackReauthLock>(); // ロールバックの再認証の失敗ロック（メモリ上・有界。T57 PR③a）
        services.AddScoped<EventSnapshotService>(); // イベント単位のスナップショット（T57 PR②。BackupSettings が未登録なら disabled）
        services.AddScoped<NotificationPreferenceService>();
        services.AddScoped<NotificationKindService>(); // 種類ごとの通知設定（QNT9・36）
        services.AddSingleton<Sem.Authentication.IAccountSecurityNotifier, AccountSecurityNotifier>(); // アカウント保護の完了通知を受信箱・Pushへ（メールは認証サービスが送る）
        services.AddScoped<NotificationSettingsService>(); // 通知の既定とイベントごとの設定（T64-1。画面は T62／T65）
        services.AddScoped<ProfileQuestionEditService>();
        services.AddRateLimiter(o => o.AddPolicy(Policy, c =>
        {
            var limits = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|event-admin",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.IpPermitLimit, Window = limits.Window, QueueLimit = 0 });
        }));
        services.AddRateLimiter(o => o.AddPolicy(NotificationReadPolicy, c =>
        {
            var limits = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|event-notification-read",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.IpPermitLimit, Window = limits.Window, QueueLimit = 0 });
        }));
        // 手動バックアップの状態の読取は、イベント詳細の読取（sem-event-read）の窓を食わないよう、IP別の別の窓にする（管理画面のタブの可否のため、管理者がイベント詳細を開くたびに1回読まれる）。
        services.AddRateLimiter(o => o.AddPolicy(BackupStatePolicy, c =>
        {
            var limits = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter((c.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|backup-state",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.IpPermitLimit, Window = limits.Window, QueueLimit = 0 });
        }));
        return services;
    }

    public static void MapSemEventCreation(this WebApplication app)
    {
        app.MapGet("/api/ui/event-creation/editor", async (HttpContext c, EventCreationService service) =>
        {
            try { await Editor(c, service); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        app.MapPost("/api/ui/events", async (HttpContext c, EventCreationService service, IAntiforgery antiforgery, AuthenticationSettings settings) =>
        {
            try { await Create(c, service, antiforgery, settings); }
            catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        }).RequireRateLimiting(Policy);
        // パートのプリセット管理（WP11 PR①）。同じ全体管理者向けの登録に載せる（実認証モードだけ）。
        app.MapSemPartPresets();
        // イベントプリセット（フェーズ・タイムテーブル・設問）の管理。同じ全体管理者向けの登録に載せる（実認証モードだけ）。
        app.MapSemEventPresets();
        // サイト共通のプロフィール設問の管理（WP13 PR③）。同じ全体管理者向けの登録に載せる（実認証モードだけ）。
        app.MapSemProfileQuestions();
        // 全体管理権限の付与・解除（WP22 PR①）。同じ全体管理者向けの登録に載せる（実認証モードだけ）。
        app.MapSemAdminRoles();
        // サイト設定（サービス名・説明）の読取・保存（WP22 PR③）。同じ全体管理者向けの登録に載せる（実認証モードだけ）。
        app.MapSemSiteSettings();
        // メール文面（業務通知8種）と共通項目の読取・保存・既定へ戻す（T30 ③-3）。同じ全体管理者向けの登録に載せる（実認証モードだけ）。
        app.MapSemMailTemplates();
        // 任意通知のPush全体スイッチ（WP25 PR⑩）。同じ全体管理者向けの登録に載せる（実認証モードだけ。Program.csは変えない）。
        app.MapSemPushServiceStatus();
        // メール・Pushの送信失敗の読取（読み取りだけ・移行なし）。同じ全体管理者向けの登録に載せる。
        app.MapSemDeliveryFailures();
        // 日次バックアップの実行時刻設定（PR3）。同じ全体管理者向けの登録に載せる（実認証モードだけ。Program.csは変えない）。
        app.MapSemBackupSchedule();
        // 手動バックアップ（PR5）。同じ全体管理者向けの登録に載せる（実認証モードだけ。Program.csは変えない）。
        app.MapSemBackupManual();
        app.MapSemBackupList(); // 保管一覧の読取（GETだけ。画面は別PR）
        app.MapSemBackupCatalog(); // バックアップ一覧（全保管の統合）と削除（全体管理者だけ）
        app.MapSemServiceSettingsBackups(); // サービス設定の自動バックアップの一覧（全体管理者だけ・GETだけ）
        app.MapSemServiceRestore(); // サービス全体の復旧の予約（全体管理者だけ。適用は次の起動時）
        app.MapSemEventSnapshots(); // イベント単位のスナップショットの一覧・手動取得・ロールバックのプレビュー（T57 PR②。実行は別PR）
        // テーマの編集用読取・保存（WP22 PR⑤）。同じ全体管理者向けの登録に載せる（実認証モードだけ）。
        app.MapSemThemes();
        // 招待の書込み（WP23。PR①＝招待依頼の送信、PR②＝判断・直接発行）。同じ登録に載せる（実認証モードだけ）。
        app.MapSemInvitationWrites();
        app.MapSemAccountDeletion(); // アカウント削除（本人の申請・取消、全体管理者の承認）
        app.MapSemAccountRecovery(); // アカウント復旧（本人の申請・取消、全体管理者の承認）
        app.MapSemAdminApprovals(); // 管理者の承認待ちボックス（3種類の確認待ちを1か所へ。読み取りだけ）
        app.MapSemAdminNotifications(); // 管理者向け通知の受け取り方法（全体管理者本人の設定）
        // 招待リンクの表示（WP23 PR④。読取専用）。同じ登録に載せる（実認証モードだけ）。
        app.MapSemInvitationLinks();
        // Push購読の登録・状態確認・設定取得（WP24 PR①）。同じ登録に載せる（実認証モードだけ。Program.csは変えない）。
        app.MapSemPush();
        // 本人の購読端末の一覧・個別解除・ほかの端末の一括解除（T40 PR-1）。同じ登録に載せる（実認証モードだけ）。
        app.MapSemPushDevices();
        app.MapSemPushDeviceTest(); // 端末別のテスト送信（T71 PR-T3a。T40 PR-2）
        // 本人の開始通知（パートごとON/OFF）の保存（WP24 PR③）。同じ登録に載せる（実認証モードだけ）。
        app.MapSemStartNotifications();
        // 本人の通知オプトアウト（任意通知のPush・日次ダイジェスト）の保存。同じ登録に載せる（実認証モードだけ）。
        app.MapSemNotificationPreferences();
        app.MapSemServiceNotices(); // 本人宛てのサービス通知のオン・オフと、アクセスした端末の一覧
        app.MapSemNotificationKinds(); // 種類ごとの通知設定（本人の既定の置き換え。QNT36=A）
        app.MapSemNotificationDefaults(); // 本人の通知の既定（メール／Push × 開催・準備・開始。T64-1）
        app.MapSemNotificationEventSettings(); // 本人のイベントごとの通知設定（「あなたへの通知」タブ。T65 PR-3）
        app.MapSemEventPushRules();
        // 管理者の任意通知（WP25 PR③。受信箱のみ・Pushなし）。同じ登録に載せる（実認証モードだけ）。
        app.MapSemManualNotifications();
    }

    static Task Error(HttpContext c, int status, string message) => JsonPostBoundary.WriteError(c, status, message);

    static bool UserAllowed(HttpContext c, AccountPasskeySession s, string kind, int limit)
    {
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        return c.RequestServices.GetRequiredService<AccountPasskeyUserLimiter>().TryEnter("event-admin-" + kind + ":" + s.UserId, c.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(), limit, o.Window);
    }

    static async Task<bool> Reject(HttpContext c, EventAdminStatus status)
    {
        switch (status)
        {
            case EventAdminStatus.Ok: return false;
            case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); return true;
            case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); return true;
            default: await Error(c, StatusCodes.Status500InternalServerError, Failed); return true;
        }
    }

    static async Task Editor(HttpContext c, EventCreationService service)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding")) { await Error(c, StatusCodes.Status400BadRequest, "本文は使用できません。"); return; }
        var session = await ProfileEditEndpoints.Session(c);
        if (session is null) return;
        var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
        if (!UserAllowed(c, session, "editor", o.EditorUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
        var r = await service.EditorAsync(session, c.RequestAborted);
        if (await Reject(c, r.Status)) return;
        await c.Response.WriteAsJsonAsync(new
        {
            version = r.Editor!.Version,
            presets = r.Editor.Presets.Select(p => new { id = p.Id, name = p.Name, category = p.Category })
        }, c.RequestAborted);
    }

    static async Task Create(HttpContext c, EventCreationService service, IAntiforgery antiforgery, AuthenticationSettings settings)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (c.Request.QueryString.HasValue) { await Error(c, StatusCodes.Status400BadRequest, "クエリ文字列は使用できません。"); return; }
        JsonDocument? document;
        try { document = await JsonPostBoundary.ReadAsync(c, settings, antiforgery, BodyLimit, static (_, _) => { }); }
        catch (Exception e) when (e is JsonException or ValidationException or AntiforgeryValidationException)
        {
            await WriteInvalid(c, "body");
            return;
        }
        if (document is null) return;
        using (document)
        {
            var session = await ProfileEditEndpoints.Session(c);
            if (session is null) return;
            var o = c.RequestServices.GetRequiredService<IOptions<EventAdminOptions>>().Value;
            if (!UserAllowed(c, session, "create", o.CreateUserPermitLimit)) { await Error(c, StatusCodes.Status429TooManyRequests, Throttled); return; }
            // 入力の検査より先に権限を確認する（非管理者へ項目の検査結果を返さない）。書込みでは同じトランザクション内で再確認する。
            if (await Reject(c, await service.AuthorizeAsync(session, c.RequestAborted))) return;
            EventCreationInput input;
            try { input = EventCreationRules.Parse(document.RootElement); }
            catch (EventCreationInputException e) { await WriteInvalid(c, e.Code); return; }
            catch (InvalidOperationException) { await WriteInvalid(c, "body"); return; } // 変換できない文字列（孤立サロゲート等）
            var r = await service.CreateAsync(session, input, c.RequestAborted);
            switch (r.Status)
            {
                case EventAdminStatus.Ok: await c.Response.WriteAsJsonAsync(new { id = r.EventId }, c.RequestAborted); break;
                case EventAdminStatus.Unauthorized: await Error(c, StatusCodes.Status401Unauthorized, Unauthenticated); break;
                case EventAdminStatus.Forbidden: await Error(c, StatusCodes.Status403Forbidden, NotAdmin); break;
                case EventAdminStatus.Conflict:
                    c.Response.StatusCode = StatusCodes.Status409Conflict;
                    await c.Response.WriteAsJsonAsync(new { error = r.Code == "operationId" ? OperationConflict : PresetConflict, code = r.Code }, c.RequestAborted);
                    break;
                case EventAdminStatus.Invalid: await WriteInvalid(c, r.Code ?? "body"); break;
                default: await Error(c, StatusCodes.Status500InternalServerError, Failed); break;
            }
        }
    }

    /// <summary>項目別の固定コードだけを返す。入力値・例外本文は含めない。</summary>
    static async Task WriteInvalid(HttpContext c, string code)
    {
        c.Response.StatusCode = StatusCodes.Status400BadRequest;
        await c.Response.WriteAsJsonAsync(new { error = JsonPostBoundary.InvalidInput, code }, c.RequestAborted);
    }
}
