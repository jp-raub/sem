# サービス全体のPush配信（VAPIDの有無）

サービス全体のPush配信に**切り替えのスイッチは無い**。VAPID設定（`SEM_PUSH_VAPID_PRIVATE_KEY_FILE`・`SEM_PUSH_VAPID_SUBJECT`・`SEM_PUSH_VAPID_PUBLIC_KEY`）が揃い送信器（`IPushSender`）が有効なら有効、無ければ無効。旧・任意通知Pushの全体スイッチ（`ManualNotificationPushActivation`・API `POST /api/ui/admin/manual-push`・サービス管理のスイッチ）は廃止した。**利用者ごとの通知設定（オプトアウト・イベントごとの設定）は変えていない。** 実Push・実VAPID鍵・実DBには触れていない（合成データの検査だけ）。

## 振る舞い

- 判定は `PushAvailability.IsConfigured(IPushSender?)`（`DisabledPushSender` または送信器なし＝無効）の1か所。開催・準備・本人の開始通知は従来から送信器だけで決まる。
- 任意通知：無効のときは受信箱だけに届け、Push受付（Admission・Preparation・Delivery）を作らない（履歴の `pushAdmitted` は false）。有効なら従来どおり受け付ける。**無効の間に送った通知は、後で有効になっても遡って送らない**（Admissionが無いため送信直前の再確認で `Suppressed`／`Deactivated`）。
- ロールバックの知らせ（`mrb:`）は従来どおりAdmissionを作らず、強制で送る。
- 表 `ManualNotificationPushActivations`／`…ActivationOperations` は残す（migrationは足さない・どこからも書かない・保持日数の削除でも消さない）。`ManualNotificationPushAdmissions.Epoch` は参照せず、固定値1を入れる。
- 既存の旧Admission（旧スイッチON中に受け付けた未送信分）は、Epochを見なくなったため有効なら送られる。

## API（読取専用）

`GET /api/ui/admin/push-service` → `{enabled}`（全体管理者のみ。非管理者は404・未認証401・`no-store`・クエリ不可）。`enabled` はVAPID設定ありの真偽だけで、鍵・設定値は返さない。

## 画面

- サービス管理（`#/admin/users`）の「サイトの基本設定」の直後に、読取専用の「サービス全体のPush配信」（現在の状態：有効／無効、無効なら「VAPIDが未設定」の注意）。操作部品・保存・確認は無い。読取失敗はこの区画だけ「表示できません。無効という意味ではありません」＋再読み込み。
- 参加者への通知（イベント）：全体管理者だけ同じGETで1回確認し、無効のときだけ「Pushは送られません（受信箱へは届きます）」を出す。

## 検査

- `tests/Sem.EventAdmin.Checks/PushServiceStatusChecks.cs`（認可・形・書かない・切替APIが無い）、`ManualPushModeChecks.cs`（無効→有効の受付）。
- `tests/Sem.Notification.Checks/WorkerChecks.cs`（`SwitchApiAsync`：無効の間の分は遡及しない）、`RollbackNoticeChecks.cs`、`RetentionChecks.cs`。
- `scripts/authentication-source-checks.py`、`scripts/service-settings-browser.cjs`（読取専用の区画）。

## 未実施

実VAPID鍵・実Pushサービス・実端末への到達は未確認（ユーザー作業）。
