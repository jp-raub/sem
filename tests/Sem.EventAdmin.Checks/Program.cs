// WP09：全体管理者によるイベント作成（PR①）。合成データ・一時SQLite・loopback HTTPS・偽の時計。
// 実HTTP経路（境界→通常セッション→権限→作成→既存の一覧／詳細／概要の読取API）を通す。
// PR②（概要保存）の検査は OverviewChecks.cs、WP10 PR①（フェーズ管理）の検査は PhaseChecks.cs、WP11 PR①（プリセット管理）の検査は PresetChecks.cs、WP12 PR①（タイムテーブル編集）の検査は TimetableChecks.cs、WP13 PR①（イベント設問管理）の検査は QuestionChecks.cs、WP13 PR③（プロフィール設問管理）の検査は ProfileQuestionChecks.cs、WP14 PR①（担当管理者の割当）の検査は AdminAssignChecks.cs、WP21 PR①（タイムテーブル取込のプレビュー）・PR②（取込の反映）の検査は ImportChecks.cs、WP14 PR③（イベント監査ログ閲覧）の検査は AuditChecks.cs、WP22 PR①（全体管理権限の付与・解除。専用DBで人数・並行を検査）の検査は RoleChecks.cs、WP22 PR③（サイト設定API）の検査は SiteSettingsChecks.cs、WP22 PR⑤（テーマAPI）の検査は ThemeChecks.cs、WP23 PR①（招待依頼の送信API）の検査は InvitationRequestChecks.cs、WP23 PR②（招待依頼の判断と直接発行API）の検査は InvitationIssueChecks.cs（同じ実HTTP経路・同じ合成DB。発行トークンは実際の JoinService で使えることまで確認）、WP23 PR④（招待リンクの表示API）の検査は InvitationLinkChecks.cs（読取専用・DB不変・復号失敗422・ハッシュ一致）、WP23 PR③（招待の緊急失効API）の検査は InvitationRevokeChecks.cs（全テーブルの指紋で失効が書く表を限定し、既存ユーザーが失効後も使えること・失効後の登録の拒否を実際の JoinService で確認）、WP25 PR⑥（管理ルールの保存API）の検査は EventPushRuleChecks.cs（版による条件付き更新・Armed・冪等再送・Tx失敗で巻き戻し・変わる表の厳密確認）、通知オプトアウトの保存API（本人の任意通知Push・日次ダイジェストの受け取り設定）の検査は NotificationPreferenceChecks.cs（版による条件付き更新・行なし初回・競合409・権限・流量制限・巻き戻し・変わる表の厳密確認）、WP25 PR③（管理者の任意通知API）の検査は ManualNotificationChecks.cs（受信箱のみ・Push表は0行・全テーブルの指紋で書く表を限定・冪等・並列・Tx失敗で全巻き戻し・宛先1000人の上限）。
if (args.Length == 1 && args[0] == "--mail-template") {
    await MailTemplateEditChecks.RunAsync(); // メール文面API（T30 ③-3。反復用）
    Console.WriteLine($"メール文面API {Checks.Count}検査: 成功（合成データ・一時SQLiteのみ）"); return;
}
if (args.Length == 1 && args[0] == "--header-image") {
    await HeaderImageChecks.RunAsync(); // ヘッダー画像の保存・削除（反復用）
    Console.WriteLine($"ヘッダー画像API {Checks.Count}検査: 成功（合成データ・一時SQLiteのみ）"); return;
}
if (args.Length == 1 && args[0] == "--manual-through") {
    await ManualNotificationChecks.RunThroughAsync(); // 任意通知の通し（反復用）
    Console.WriteLine($"任意通知の通し {Checks.Count}検査: 成功（合成データ・偽の送信器のみ）"); return;
}
if (args.Length == 1 && args[0] == "--audit") {
    await using var h = await Harness.StartAsync();
    await AuditChecks.RunAsync(h); await AuditChecks.RunLimitAsync(h); // イベント監査ログ（T56。反復用）
    Console.WriteLine($"イベント監査ログAPI {Checks.Count}検査: 成功（合成データ・一時SQLiteのみ）"); return;
}
if (args.Length == 1 && args[0] == "--service-restore") {
    await ServiceRestoreChecks.RunAsync(); // サービス全体の復旧の予約API（反復用）
    Console.WriteLine($"サービス全体の復旧API {Checks.Count}検査: 成功（合成データ・一時SQLite・一時ディレクトリのみ）"); return;
}
if (args.Length == 1 && args[0] == "--backup-list") {
    await BackupListChecks.RunAsync(); // 保管一覧の読取だけ（反復用）
    Console.WriteLine($"保管一覧 {Checks.Count}検査: 成功（合成データ・一時SQLite・一時ディレクトリのみ）"); return;
}
if (args.Length == 1 && args[0] == "--event-rollback-reauth") {
    await EventRollbackReauthChecks.RunAsync(); // ロールバックの再認証（T57 PR③a。反復用）
    Console.WriteLine($"ロールバックの再認証 {Checks.Count}検査: 成功（合成データ・一時SQLite・一時ディレクトリのみ）"); return;
}
if (args.Length == 1 && args[0] == "--event-rollback") {
    await EventRollbackChecks.RunAsync(); // ロールバックの実行（T57 PR③c。反復用）
    Console.WriteLine($"ロールバックの実行 {Checks.Count}検査: 成功（合成データ・一時SQLite・一時ディレクトリのみ）"); return;
}
if (args.Length == 1 && args[0] == "--event-snapshot") {
    await EventSnapshotChecks.RunAsync(); // イベント単位のスナップショット（T57 PR②。反復用）
    Console.WriteLine($"イベント単位スナップショット {Checks.Count}検査: 成功（合成データ・一時SQLite・一時ディレクトリのみ）"); return;
}
if (args.Length == 1 && args[0] == "--service-settings-backup") {
    await ServiceSettingsBackupChecks.RunAsync(); // サービス設定の自動バックアップだけ（反復用）
    Console.WriteLine($"サービス設定の自動バックアップ {Checks.Count}検査: 成功（合成データ・一時SQLite・一時ディレクトリのみ）"); return;
}
if (args.Length == 1 && args[0] == "--backup-worker") {
    // 日次バックアップの自動実行だけを実行する（全検査は長いので、この区画の反復用）。
    await BackupWorkerChecks.RunAsync();
    Console.WriteLine($"バックアップ自動実行 {Checks.Count}検査: 成功（合成データ・一時SQLite・一時ディレクトリのみ）"); return;
}
// 区画の分割（テスト高速化 手順3）：--part core|admin|notify で1区画だけ実行する。引数なしは全区画を順に実行する（従来どおり）。
// 区画は互いに独立（各自の一時SQLite・ランダムport）。CIは3区画をプロセス並列で流す。実測の目安：core 約100秒・admin 約100秒・notify 約120秒（全体は約360秒）。
var part = args.Length == 2 && args[0] == "--part" ? args[1] : args.Length == 0 ? "all" : throw new ArgumentException("--part core|admin|notify");
if (part is not ("all" or "core" or "admin" or "notify")) throw new ArgumentException("--part core|admin|notify");
async Task Core()
{
    await using var h = await Harness.StartAsync();
    await CreateChecks.RunAsync(h);
    await CreateChecks.RunLimitsAsync();
    await OverviewChecks.RunAsync(h);
    await OverviewChecks.RunLimitsAsync();
    await HeaderImageChecks.RunAsync(); // イベントのヘッダー画像の保存・削除
    await PhaseChecks.RunAsync(h);
    await PhaseChecks.RunLimitsAsync();
    await PresetChecks.RunAsync(h);
    await PresetChecks.RunLimitsAsync();
    await EventPresetChecks.RunAsync(h);
    await TimetableChecks.RunAsync(h);
    await TimetableChecks.RunLimitsAsync();
    await QuestionChecks.RunAsync(h);
    await QuestionChecks.RunLimitsAsync();
    await AnswerListChecks.RunAsync(h);
    await AnswerListChecks.RunLimitsAsync();
    await ProfileQuestionChecks.RunAsync(h);
    await ProfileQuestionChecks.RunLimitsAsync();
    await AdminAssignChecks.RunAsync(h);
    await AdminAssignChecks.RunLimitsAsync();
    await ProxySubjectChecks.RunAsync(h); // 代理登録 PR②：対象者の検索・現状読取（読み取りのみ）
    await ProxySubjectChecks.RunLimitsAsync();
    await ImportChecks.RunAsync(h);
    await ImportChecks.RunEligibilityAsync(h);
    await ImportChecks.RunApplyAsync(h);
    await ImportChecks.RunLimitsAsync();
    await SheetImportChecks.RunUnitAsync(); // T42 公開Spreadsheet URL取込
    await SheetImportChecks.RunApiAsync();
    await AuditChecks.RunAsync(h);
    await AuditChecks.RunLimitAsync(h);
    await GlobalAuditChecks.RunAsync(h);
    await ApprovalHistoryChecks.RunAsync(h);
    await PrivateLeakChecks.RunAsync(h);
    await EventSnapshotChecks.RunAsync(); // イベント単位のスナップショットの一覧・手動取得・差分プレビュー（T57 PR②）
    await EventRollbackReauthChecks.RunAsync(); // ロールバックの再認証のoptions発行と消費（T57 PR③a）
}
async Task Admin()
{
    await RoleChecks.RunAsync();
    await SiteSettingsChecks.RunAsync();
    await MailTemplateEditChecks.RunAsync(); // メール文面API（T30 ③-3）
    await ThemeChecks.RunAsync();
    await InvitationRequestChecks.RunAsync();
    await InvitationIssueChecks.RunAsync();
    await InvitationRevokeChecks.RunAsync();
    await InvitationLinkChecks.RunAsync();
    await BackupWorkerChecks.RunAsync(); // 日次バックアップの自動実行（設計書3・4.4章・PR4）
    await NotificationPreferenceChecks.RunAsync();
    await NotificationKindChecks.RunAsync(); // 種類ごとの通知設定（QNT9・36=A。従来の「通知の既定」への書き写し）
    await NotificationSettingsChecks.RunAsync(); // T64-1：通知の既定・イベントごとの設定（遅延コピー・デフォルトに戻す）
}
async Task Notify()
{
    await ManualNotificationChecks.RunAsync();
    await ManualPushModeChecks.RunAsync(); // 通知ごとのPush指定・強制送信（pushMode／forceReason）
    await PushServiceStatusChecks.RunAsync(); // サービス全体のPush配信の状態（読取専用。VAPIDの有無で決まる）
    await ManualNotificationMailChecks.RunAsync(); // 任意通知のメール送付の受付（T58 PR-3。mail・冪等・Admission・配信行・書く表の限定・巻き戻し）
    await EventPushRuleChecks.RunAsync();
await DeliveryFailureChecks.RunAsync(); // 送信失敗の読取（読み取りだけ・移行なし）
    await BackupScheduleChecks.RunAsync(); // 日次バックアップの実行時刻設定（設計書4章・PR3）
    await BackupManualChecks.RunAsync(); // 手動バックアップ（設計書8章・PR5）
    await BackupListChecks.RunAsync(); // 保管一覧の読取（設計書8.2）
    await ServiceSettingsBackupChecks.RunAsync(); // サービス設定の自動バックアップ（編集の検知・まとめ・7日保持・一覧）
    await ServiceRestoreChecks.RunAsync(); // サービス全体の復旧の予約API（全体管理者・再認証・予約1件・取り消し）
    await EventRollbackChecks.RunAsync(); // ロールバックの実行（T57 PR③c。直前の退避・1トランザクションの置き換え・冪等・巻き戻し・Q30の拒否）
}
if (part is "all" or "core") await Core();
if (part is "all" or "admin") await Admin();
if (part is "all" or "notify") await Notify();
Console.WriteLine($"イベント管理API{(part == "all" ? "" : "（区画 " + part + "）")} {Checks.Count}検査: 成功（合成データ・一時SQLiteのみ）");
