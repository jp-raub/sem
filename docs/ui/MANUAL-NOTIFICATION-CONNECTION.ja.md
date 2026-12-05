# 管理者の任意通知の接続

mockの `event-operations.js`（イベント画面の管理者「参加者への通知」）の「任意の通知を作成」を、製品の保存へ接続するための契約。**WP25 PR③はサーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない。UIは次のPR④）。通知は**受信箱（`Messages`）だけ**で、Push・メールは送らない。

## 範囲

- 本PR：プレビュー・送信・履歴の3API、サービス、検査、静的検査、文書。
- 含まない：UI、Push配信（休眠の `ManualNotificationPush*` の Activation／Admission／Preparation／Delivery は使わない。`PushState` は `Pending` のまま）、予約送信、宛先の個別選択、取消、既読・到達の保証。
- 新しい表・migrationはない。休眠テーブル `ManualNotificationOperations`／`ManualNotificationRecipients` を使う。

## API（実認証モードだけ。`MapSemEventCreation` → `MapSemManualNotifications`。demoには存在しない）

| メソッド・パス | 内容 |
|---|---|
| `POST /api/ui/events/{id}/notifications/manual/preview` | 宛先人数だけ。本文は `{}` のみ。応答 `{recipientCount, recipientMax}` |
| `POST /api/ui/events/{id}/notifications/manual` | 送信。本文 `{title, body, requestId}`。応答 `{id, recipientCount, sentAt}` |
| `GET /api/ui/events/{id}/notifications/manual` | 送信履歴。応答 `{notifications:[{id,title,body,recipientCount,sentAt}], truncated}` |

共通：応答は `Cache-Control: no-store`、クエリ文字列は400。順序は クエリ → 境界（CSRF・Origin・本文32KB）→ セッション → 流量 → 権限（DB）→ 入力 → 書込み。401／404は入力検査（400）より先なので、権限のない利用者へ項目の検査結果を返さない。

### 権限

- 全体管理者、またはそのイベントの担当管理者。**毎回DBで確認**（claimを信用しない）し、書込みでは同じトランザクション内で再確認する。
- 一般の利用者・他イベントの担当管理者・不明なイベントは**区別せず同じ本文の404**。失効・停止・メール未確認・SecurityStamp変更は401。用途限定セッション（登録・復旧・初期設定）は403。

### 入力（`ManualNotificationRules`）

- 項目は `title`／`body`／`requestId` だけ（余分・重複・欠落・型違いは `code: body` など固定語の400。入力値は返さない）。
- 件名1〜80・本文1〜2000（**前後の空白を除いたUnicodeコードポイント数**。絵文字は1文字。DBのCHECKと同じ上限）。件名は改行不可、本文はCRLF→LFで改行可。LF以外の制御・書式文字・孤立サロゲートは不可。
- `requestId`：GUID標準形（36字・空GUID不可）の冪等キー。

### 宛先

- そのイベントの**現在の参加登録者**（削除されていない曲・パート定義の演奏登録者、または観覧者。受付一覧と同じ定義）のうち、**有効（Enabled）・メール確認済み**の利用者。演奏と観覧の重複は1人。非参加者・他イベント・停止中・メール未確認・削除済みの曲／定義にだけ登録のある人は含めない。
- **仮判断**：送信者本人が参加登録者なら宛先に含める（mockの `MockAttendance.participants(e)` も除外しない。送信内容を自分の受信箱で確認できる）。除外へ変えるときは `RecipientsAsync` だけを直す。
- 0人は `400 {code:"noRecipients"}`（何も書かない）。
- 上限：`InboxNotifications.ManualRecipientMax = 1000`（既定の200は他の通知用のまま。`AddAsync` の `maxRecipients` 引数で任意通知だけ1000まで、絶対上限1000）。超えると `409 {code:"recipientLimit"}`で何も書かない。プレビューは実人数と `recipientMax` を返す（UIが送信前に警告できる）。

### 送信（1トランザクション・`BEGIN IMMEDIATE`）

1. 操作者・担当権限の再確認 → 2. 冪等照合 → 3. 宛先の確定 → 4. `ManualNotificationOperation` 1行＋`Audits` 1行 → 5. `InboxNotifications.AddAsync`（Messages。`kind=ManualNotification`・業務ID＝操作Id・Id決定的） → 6. 宛先ごとの `ManualNotificationRecipient`（`Id` は受信箱の `Messages.Id` と同じ64字・`PushState=Pending`） → コミット。途中失敗は全体を巻き戻し、500・固定文言で何も残らない（同じ `requestId` で送り直せる）。

- 冪等（migrationなし）：`Audits.Id = "mnt:" + H(操作者|イベント|requestId) + ":" + H(要求の正規形)`、`Operation.Id = "mno:" + H(操作者|イベント|requestId)`。同じ `requestId`・同じ内容の再送は保存済みの結果（同じ `id`・`sentAt`）を200で返し再作成しない。内容違いは `409 {code:"requestId"}`。並列の同一送信は1件だけ作る。`requestId` の範囲は操作者ごと。
- 監査 `ManualNotificationSent`：種別・操作者・イベントIDだけ（`EntityId`＝イベントID。イベント監査ログに「任意通知の送信」と出る）。**件名・本文・宛先・メールは書かない**。
- 時刻は `TimeProvider` 由来のUnix秒。`ILogger`／`Console` は使わず、入力・メール・宛先を応答・ログへ出さない。

### 履歴

- 当該イベントの送信を新しい順に最大50件（超えれば `truncated: true`）。件名・本文・宛先人数・日時だけ。宛先・メール・操作者は返さない。読取専用（スナップショット）。
- **読取予算**：UIが画面表示ごとに新規GETを増やす場合はPR④で扱う（既存の読取に載せる／送信直後だけ取り直す等）。本PRは応答形のみ決める。

### 流量（暫定値・`EventAdminOptions`）

- IP別：既存の `sem-event-admin`。ユーザー別：送信 `ManualNotificationUserPermitLimit`＝5回/分、プレビュー `ManualNotificationPreviewUserPermitLimit`＝30回/分、履歴 `ManualNotificationHistoryUserPermitLimit`＝30回/分（それぞれ独立の枠）。超過は429。

## 受信者側

受信箱の表示・既読は既存の `MessageReader`（本人宛だけが読める）。本文は文字として扱う（HTMLとして解釈しない）。

## 検査

- `tests/Sem.EventAdmin.Checks/ManualNotificationChecks.cs`（ローカル・合成データ・一時SQLite・実HTTP経路）：権限（一般・他イベントの担当・不明・停止・失効・権限剥奪）、宛先の絞り込み、入力検査（境界80／2000・絵文字・サロゲート・制御文字）、変わる表の厳密確認、冪等・内容違い409・12並列、Tx失敗（Audits／Operations／Messages／Recipients のINSERTトリガー）で全テーブル不変、監査・応答・ログに本文／メールが出ない、`MessageReader` で宛先本人だけが読める、履歴の件数・新しい順、流量制限、宛先1000人／1001人。サービス直接呼び出しでTx内の権限再確認も確認。
- `scripts/authentication-source-checks.py` の WP25 PR③ ブロック。

## 未実施・後続

UI（PR④）、Push配信、実機・公開環境・人の受入。ブラウザー検査は未実施。
