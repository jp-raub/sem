# 送信記録の保持日数による削除

`ServiceSettings.DeliveryRetentionDays`（既定90。`-1`＝無制限、`0`＝残さない。設定の行が無ければ90）に従い、完了して期限が過ぎた送信記録を削除するジョブ。**サーバーのみ**（migration・UI・`wwwroot`・`Program.cs`・新規JSは変更しない）。保持日数の保存API／UIは後続PR（このPRは値を読むだけ）。

実装は `src/Sem.Web/Runtime/Delivery/NotificationWorker.Retention.cs`（`NotificationWorker` の partial）。`RunOnceAsync` の最後で呼ばれる。

## いつ動くか

- 前回の実行から**1時間以上**たったときだけ（`TimeProvider` で判定。前回時刻はワーカーのメモリ。再起動後は最初の周期で動く）。
- `-1` は何もしない。設定の読取や削除が失敗しても配信の周期は止めない（内容は記録せず、次の実行でやり直す）。`ILogger`／`Console` は使わない。

## 何を消すか

判定時刻 `cutoff` ＝ 現在 − 日数×86400秒。**完了状態かつ期限超過**の行だけを、**行ごと**削除する。

| 表 | 完了状態 | 期限の条件 |
|---|---|---|
| `EventPushDeliveries`（開催・準備・開始通知） | Accepted／Cancelled／Failed | `Expires <= cutoff` |
| `ManualNotificationPushDeliveries`（任意通知Push） | Accepted／Expired／Suppressed／Failed | `ExpiresAt <= cutoff` |
| `BusinessNotifications`（登録・解除メール） | Sent／Cancelled／Failed | `Due + MailWindowSeconds（24時間） <= cutoff` |
| `DailyDigestMails`（日次ダイジェスト） | Sent／Cancelled／Failed | `DeadlineOf(Day) <= cutoff`（`Day` の翌々日 00:00 JST。`Day <= JSTの日付(cutoff−48時間)` と同値） |
| `EventMailDeliveries`（開催・準備・開始のメール。T64-2） | Sent／Cancelled／Failed | `Expires <= cutoff` |

- Pending／再試行待ち／Sending／Claimed、任意通知の `Unknown`（結果不明）は、期限が過ぎていても消さない。
- **期限超過だけ**を消す理由：予約・開始通知の照合（`NotificationScheduler`／`StartNotificationScheduler`）は期限内の配信行が無ければ作り直す。期限が切れた行は照合が作り直さない（`now >= expires` は展開しない）ので、再送されない。日次ダイジェストは `DailyDigestRuns` を残すので、同じ日を作り直さない。

## 消さないもの

`DailyDigestRuns`、`ManualNotificationOperations`／`Recipients`／`PushAdmissions`／`PushPreparations`、`ManualNotificationPushActivations`・`ActivationOperations`、`Audits`、`RegistrationOperations`、`NotificationReservations`／`NotificationScheduleStates`、`ForceReason`（保持日数では消さない）。冪等・重複防止・証跡のキーはこれらが担う。

## 負荷と整合性

- 1回あたり各表**500件まで**。`DELETE … WHERE Id IN (SELECT Id … ORDER BY Id LIMIT 500)` の1文（＝表ごとの短い暗黙トランザクション）。残りは次回以降（1時間おき）。
- 4表はどれも他の表から参照されない末端で、削除順による外部キー違反は起きない（検査で `PRAGMA foreign_key_check` も確認）。新しい索引は不要（既存の `(Status, Due)` 等と主キーで足りる量）。

## 検査

- `tests/Sem.Notification.Checks/RetentionChecks.cs`（偽の時計・合成DB）：-1／行なし＝90日／0、各表の状態と境界、消さない表、500件上限、1時間間隔、外部キー、削除後に予約・開始通知・日次ダイジェストの周期を回しても行が作り直されず再送されないこと。
- 静的：`scripts/authentication-source-checks.py`（ピン）。

## 仮判断・未実施

- 任意通知の `Unknown` は完了と断定できないため消さない（残り続ける）。
- 期限超過の判定は各表の既存の期限列を使い、`Cancelled` など送らず終わった行も同じ基準で消す。
- 保持日数の設定API／UI、実DB・実volumeでの動作、公開応答、実機、人の受入は未実施。
