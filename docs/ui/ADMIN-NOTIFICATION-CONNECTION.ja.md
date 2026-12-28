# 管理者向け通知の設定（受け取り方法の選択とメール・Pushの配信）

サービス管理 → 通知設定 → 「管理者向け通知の設定」（`#/admin/admin-notifications`）。承認の依頼（招待リンクの依頼・アカウント削除の申請など）が管理者へ届くとき、**通知の種類ごと**に、受信箱に加えてメール・プッシュでも受け取るかを、**管理者本人が自分の分だけ**選ぶ。要望の原文は りょうすけの回答 QAN1=A。要件の正本は Notion。ここには接続の事実と未確認だけを書く。

## 仕様（実装済み）

- **受信箱**：設定に関わらず全管理者へ常に届く（従来どおり。固定文）。
- **既定**：メールなし・プッシュあり（端末を登録している管理者にだけ届く）。行がない＝既定。
- **種類**：`AdminNotificationKinds.All`（招待リンクの依頼 `InvitationRequested`・アカウント削除の申請 `account-deletion-request`・アカウント復旧の申請 `account-recovery-request`）。
- **担当管理者向けの種類 `self-release`（QSR1=B）**：参加者が自分の登録（演奏枠・観覧）を取り消した直後に、そのイベントの**担当管理者**（取り消した本人を除く）へ、受信箱の通知と配信行（メール・Push）を同じトランザクションで作る。実際に変わった件数があるときだけ。全体管理者向けの設定画面には並べず、受け取り方法は既定（Pushのみ・端末登録者だけ）で固定。送信時の再確認は「全体管理者」の代わりに「有効な担当管理者（または全体管理者）」で行う。日次ダイジェストの件数集計は従来どおり。
- **メール**：本人の確認済みアドレスへ、固定の件名・本文のみ（依頼者の理由・メール・人数は含めない）。文面は既存の「メール文面」で編集できる（種類 `admin.notice`、差し込みは `notice_title`・`notice_body`）。期限は24時間。
- **プッシュ**：端末ごとに送る（最大10台、期限10分、本文は固定の一文）。購読が失効した端末（404・410）は削除して監査を残す。サービスのPush配信が無効（VAPIDなし）のときは行を作らず、画面にも「届かない」と示す。
- **受付と送信**：発生元の業務操作と**同じトランザクション**で配信行（`AdminNotificationDeliveries`）を作る。送信直前に、期限・受信箱の通知・宛先が現在も有効な管理者か・**本人が送信時点でもその経路を有効にしているか**・（メール）アドレス・（Push）有効な端末を再確認し、満たさなければ送らない（`Cancelled`）。メール未設定は試行を消費せず後で再試行し、成功にしない。

## API（実認証モードだけ。demoには存在しない）

| 経路 | 内容 |
| --- | --- |
| `GET /api/ui/administration/admin-notifications` | 種類ごとの本人の選択・版・既定か、メール／Push／アドレス／端末の状態 |
| `POST /api/ui/administration/admin-notifications` | `{changes:[{kind,mail,push,expectedVersion}]}`。401・403（全体管理者だけ）・400（未知の種類・余分な項目）・409（版の競合。上書きしない）・429 |

同じ値の保存は版を上げない。監査 `AdminNotificationPreferencesChanged` は事実だけ（選択内容は書かない）。

## 保存（migration `AddAdminNotifications`）

表の追加だけ（`AdminNotificationPreferences`・`AdminNotificationDeliveries`）。既存の表・行は変えない。アカウント削除では本人の2表の行を消す。バックアップの復元では送信待ちを `Cancelled` にする。**公開版への適用は「マイグレーション適用」が必要**（未実施）。

## 種類を足すには

1. `AdminNotificationKinds.All` に `(kind, 表示名, 説明)` を足す（`Sem.Web/Runtime/AdminNotifications.cs`）。
2. 受信箱の通知を作る `InboxNotifications.AddAsync(...)` の直後に、同じトランザクションで `AdminNotificationPlanner.AdmitAsync(db, kind, businessId, admins, now, ct)` を呼ぶ。
3. 画面・API・送信は種類の一覧から自動で広がる。検査は `tests/Sem.Notification.Checks/AdminNoticeChecks.cs` を参考にする。

## 仮判断（りょうすけの確認待ち）

- 設定は管理者本人の分だけ（サービス全体の一括設定ではない）。
- 既定はメールなし・プッシュあり。メールの期限は24時間、プッシュは10分。
- 受信箱は常に届く（外せない）。

## 検証の区別

| 区分 | 内容 |
| --- | --- |
| ローカル実施 | `Sem.Notification.Checks`（受付・送信・再確認・結果・設定サービス・文面・保持日数）、`Sem.Storage.Checks`、`Sem.Authorization.Checks`、`Sem.AccountDeletion.Checks`、`Sem.EventAdmin.Checks`、各 `scripts/*.py`、`SEM_FOCUSED_ADMIN_NOTIFICATIONS`（実製品ホスト・合成DB・仮想認証器のブラウザー検査） |
| CI | PRのCIで確認する（このファイルの時点では未確認） |
| 未実施 | 実SMTPでのメール到達、実VAPID・実端末でのプッシュ到達、公開版への migration 適用、人の受入 |
