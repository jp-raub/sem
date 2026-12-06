# 任意通知Pushの全体スイッチの接続

管理者の任意通知（[MANUAL-NOTIFICATION-CONNECTION](MANUAL-NOTIFICATION-CONNECTION.ja.md)）を**Pushでも届けるかどうかの全体ゲート**（`ManualNotificationPushActivation`。Id=1・`Enabled`・`Epoch`）を、全体管理者がアプリ内からON/OFFするAPI。**WP25 PR⑩はサーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない。UIは次のPR）。休眠していた `ManualNotificationPushActivationOperation`（冪等・Epochの操作行）を初めて使う。**実Push・実VAPID鍵・実DBには触れていない**（合成データ・一時SQLiteの検査だけ）。

これにより、配信側（[Push配信の接続](PUSH-DELIVERY-CONNECTION.ja.md)）で「運用者がActivationをONにする手段が無い」としていた件は、アプリ内APIで解消した。`--host-operator push-activation` 案は廃止ではなく**不要になった**（実装しない）。

## API

実認証モード（`MapSemEventCreation` 経由）だけに登録され、demoには存在しない。`Program.cs` は変更しない。

| メソッド・経路 | 内容 |
|---|---|
| `GET /api/ui/admin/manual-push` | `{enabled, epoch, senderConfigured}`。行が無ければ `{false, 0, …}`（OFF） |
| `POST /api/ui/admin/manual-push` | 本文 `{operationId, expectedEpoch, enabled}` → `{enabled, epoch}` |

- **権限**：全体管理者だけ（毎回DBで確認。変更はトランザクション内で再確認）。未認証は401、限定セッション（登録用・復旧用・初期設定用のCookie）は403、**全体管理者以外（一般・担当管理者・降格後）は読取・変更とも404**（非公開方針。本文は同一で、状態・入力検査の結果を返さない）。権限は入力検査（400）より先に確認する。
- **`senderConfigured`**：送信器が有効（`IPushSender` が `DisabledPushSender` でない＝VAPID設定が揃っている）かの**真偽だけ**。鍵・設定値・送信器の中身は返さない。`false` のままONにしても配信は成功扱いにならない（NotConfigured）。
- **境界**：実認証・共通のPOST境界（CSRF・Origin・`application/json`・本文1KiB上限）・`no-store`・クエリ文字列は400。流量制限は既存の `EventAdminOptions` の流儀で、IP別（既存の `sem-event-admin`／読取政策）＋ユーザー別（`ManualPushActivationUserPermitLimit`＝30回/分〔暫定値〕。読取と変更は別の枠）。
- **入力検査**（400。入力値は応答へ反映しない）：項目はちょうど3つ（余分・重複・欠落は `body`）。`operationId` は空でない36字のGUID（`operationId`）、`expectedEpoch` は 0 以上の整数（`expectedEpoch`）、`enabled` は真偽値（`enabled`）。

## 保存・Epoch

- 行が無い＝OFF・Epoch 0。**値が変わる遷移ごとに新しいEpochを使う**（再利用しない）：行なし→ON は Epoch 1 で INSERT、行あり（ON⇔OFF）は `UPDATE … WHERE Epoch = expectedEpoch` の行数確認で Epoch+1。例：行なし → ON(1) → OFF(2) → ON(3)。
- **同じ値の要求は Activation を書かない**（ON→ON、OFF→OFF、行なしのOFFを含む）。操作行だけ冪等のために保存する（`Changed=0`・`ResultEpoch=ExpectedEpoch`。CHECK制約に適合）。
- `expectedEpoch` が現在値と違えば **409 `{code:"version"}`**（現在値は返さない。画面は再読込して確認する）。何も書かない（操作行も残さない）。
- 1トランザクション（`BEGIN IMMEDIATE`）：権限の再確認 → 操作行による冪等照合 → Epoch照合 → Activation → 操作行 → 監査（変更があった遷移だけ）。途中失敗は全体を巻き戻す（500・固定文言・例外本文なし）。

## 冪等

`ManualNotificationPushActivationOperation.Id` ＝ `operationId`。同じ操作者・同じ内容（`enabled`・`expectedEpoch`）の再送は、**保存済みの結果**（`{enabled, epoch=ResultEpoch}`）を200で返す（現在の状態が進んでいても再適用しない・何も書かない）。内容違い・別操作者は **409 `{code:"operationId"}`**（操作者・操作番号は返さない）。

## 監査

`ManualPushActivationEnabled`／`ManualPushActivationDisabled`、EntityId=`site`。**変更があった遷移だけ**（同値の要求は監査を残さない）。種別とIDだけで、Epoch・入力値・鍵は書かない。イベント別の監査ログには混ざらない（EntityIdがイベントではない）。

## OFFの意味

- OFFにすると、受付済み（Admission）で**未送信**の任意通知のPushは、次のワーカー周期の送信直前の再確認（Activation がONかつ Admission のEpochが現在値と一致）で `Suppressed`（`Deactivated`）になり送られない。**再ONしても止めた分は遡及して送られない**（再ONは新しいEpochで、古いEpochのAdmissionとは一致しない）。再ON後に受け付けた通知だけが対象。
- **送信中の最大数件は止まらない可能性**がある。ワーカーは送信直前に再確認してから送るため、その確認を通過してHTTP送信中の配信（周期あたり最大の並列数＝20件まで）は、OFFにした後でも完了しうる。OFFは「新たな送信の開始」を止める操作で、すでに送信器へ渡った送信を取り消すものではない。
- 受信箱（`Messages`）への配信はこのスイッチと無関係（Pushだけを止める）。開催・準備通知・本人の開始通知もこのスイッチを参照しない。

## 検査

- `tests/Sem.EventAdmin.Checks/ManualPushActivationChecks.cs`（実HTTP経路・合成DB・FakeClock）：権限（未認証401・限定Cookie403・失効／停止／Stamp変更401・一般／担当管理者／降格後404）・入力400・行なし→ON(1)→OFF(2)→ON(3)・同値は書かない・行なしのOFF・409 version（現在値なし）・冪等（同一再送・内容違い・別操作者・同値の再送）・並列（同じ `expectedEpoch` の20並列で成功1件、同じ操作番号の並列）・監査（種別とsiteだけ・同値は残さない）・変わる表の厳密確認（全テーブルの指紋）・Tx失敗で全巻き戻し（トリガー注入）・流量制限・ログへ入力値を出さない・`senderConfigured` が送信器の値を返さない。
- `tests/Sem.Notification.Checks/WorkerChecks.cs`（`SwitchApiAsync`）：APIと同じサービスでOFF→未送信のAdmissionが `Suppressed`（`Deactivated`）になる。再ONでも止めた分は送られず、再ON後に受け付けた通知だけが送られる。
- `scripts/authentication-source-checks.py`：登録点（`MapSemEventCreation` 経由だけ・`Program.cs` 不変）・ILogger／Console／自前の時刻なし・TimeProviderだけ・Tx内の権限再確認・条件付きUPDATEと行数確認・監査種別・書込み経路がこのサービスだけ。

## 未実施・次

- 実VAPID鍵・実Pushサービス・実端末への到達は未確認（ユーザー作業）。
- UI（管理者向けのスイッチ・`senderConfigured` の表示・OFFの注意書き）は次のPR。UIの文言では「送信中の最大数件は止まらない可能性」を明記する。
