# 管理者の任意通知の接続

mockの `event-operations.js`（イベント画面の管理者「参加者への通知」）の「任意の通知を作成」を、製品の保存へ接続するための契約。**WP25 PR③はサーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない）。UIは[PR④](#ui接続wp25-pr④)で接続した。通知は**受信箱（`Messages`）が基本**で、メールは送らない。Pushは**WP25 PR⑤でサーバー側だけ接続**した（Activation がONのときだけ。既定はOFF。[Push配信の接続](PUSH-DELIVERY-CONNECTION.ja.md)）。**UIの文言（「Push通知は送りません」等）は次のPRで実挙動に合わせる必要がある。**

## 範囲

- 本PR：プレビュー・送信・履歴の3API、サービス、検査、静的検査、文書。
- 含まない（PR③の時点）：UI、Push配信（休眠の `ManualNotificationPush*` は使わなかった。PR⑤で接続：[Push配信の接続](PUSH-DELIVERY-CONNECTION.ja.md)。`PushState` は `Pending` のまま）、予約送信、宛先の個別選択、取消、既読・到達の保証。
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

- 当該イベントの送信を **AcceptedAt降順→`rowid`降順（同じ秒なら後に書かれた行が先）** で最大50件（超えれば `truncated: true`）。`AcceptedAt` は秒精度で `Id` は要求由来のため `Id` を二次キーにしない。取得だけ生SQL（`Database.SqlQuery`。`ORDER BY AcceptedAt DESC, rowid DESC LIMIT 51`。値は補間文字列のパラメーター、LIKE・連結なし、要求ハッシュ・強制理由・操作者を選ばない最小投影）にし、保存モデル・migrationは変えない。将来PostgreSQL等へ切り替えるときは挿入順の列での並びへ置き換える（`EVENT-AUDIT-CONNECTION.ja.md` と同じ方針）。件名・本文・宛先人数・日時だけ。宛先・メール・操作者は返さない。読取専用（スナップショット）。
- **読取予算**：UIの扱いはPR④（[下](#ui接続wp25-pr④)）。履歴はタブを最初に開いたときの1回だけ読み、送信後は応答から更新する。

### 流量（暫定値・`EventAdminOptions`）

- IP別：既存の `sem-event-admin`。ユーザー別：送信 `ManualNotificationUserPermitLimit`＝5回/分、プレビュー `ManualNotificationPreviewUserPermitLimit`＝30回/分、履歴 `ManualNotificationHistoryUserPermitLimit`＝30回/分（それぞれ独立の枠）。超過は429。

## 受信者側

受信箱の表示・既読は既存の `MessageReader`（本人宛だけが読める）。本文は文字として扱う（HTMLとして解釈しない）。

## 検査

- `tests/Sem.EventAdmin.Checks/ManualNotificationChecks.cs`（ローカル・合成データ・一時SQLite・実HTTP経路）：権限（一般・他イベントの担当・不明・停止・失効・権限剥奪）、宛先の絞り込み、入力検査（境界80／2000・絵文字・サロゲート・制御文字）、変わる表の厳密確認、冪等・内容違い409・12並列、Tx失敗（Audits／Operations／Messages／Recipients のINSERTトリガー）で全テーブル不変、監査・応答・ログに本文／メールが出ない、`MessageReader` で宛先本人だけが読める、履歴の件数・新しい順、同一秒60行＋1秒古い5行を1行ずつ保存した並び（後に書いた行が先・50件の境界で後の行が残る・再読取で同じ並び）、流量制限、宛先1000人／1001人。サービス直接呼び出しでTx内の権限再確認も確認。
- `scripts/authentication-source-checks.py` の WP25 PR③ ブロック。

## UI接続（WP25 PR④）

イベント詳細の「参加者への通知」（mockの `data-ops-tab="messages"`）の管理者向け区画へ、上の3APIを接続した。**UIだけの変更**（`ProductUI/event-view.js` と `ProductUI/authentication.js` の入口。Runtime・Storage・`Program.cs`・migration・`wwwroot`・新規JSファイルなし）。

### 画面

- **タブ**：詳細の `canManage`（全体管理者または担当管理者）のときだけ「参加者への通知」を出す（当日進行タブの後ろ＝mockの順）。一般の利用者・非担当・権限を失った管理者にはタブもAPI呼出しも出さない（直接APIも404）。
- **入力**：件名（必須・80字まで・改行不可）と本文（必須・2000字まで・改行可）。前後の空白は除いて数え、文字数はコードポイント（絵文字1個＝1字）。不正（空・超過・使えない制御文字）は送らず、その場で日本語で案内して入力を残す。サーバーの検査が最終で、画面の検査は先回りの案内。
- **確認モーダル**：「内容を確認して送信」で既存の共通ダイアログを開き、宛先人数を `…/manual/preview`（本文 `{}`）で取得して「宛先：N人」を示す。0人・上限（1000人）超過は送信できない（「閉じる」だけ）。人数の取得に失敗したら送信せず「宛先の人数を確認し直す」。文言は「受信箱へ届ける」だけを述べ、**Push通知・メールは送らないこと、既読や到達は保証しないこと**を明示する。
- **送信**：「受信箱へ送る」で `…/manual`（`{title, body, requestId}`）。送信中はボタン・戻るを無効にし、二重クリックでもPOSTは1回。成功は形式検査した200だけで、トースト「N人の受信箱へ届けました」・入力を空に戻す・履歴の先頭へ応答から即時に反映する（履歴は取り直さない）。
- **履歴**：新しい順の表（件名・本文・宛先人数・送信日時〔JST〕）。件名・本文は文字として表示（HTMLを実行しない）。最大50件の注記。宛先人数は送信時点の値で、既読・到達ではないと注記する。
- **編集mode**：概要の編集中は「内容を確認して送信」を無効にする（mockと同じ）。
- **mockとの意図した差**：mockの「Push表示をプレビュー」「期限到来分の通知を評価（デモ）」・運営操作の監査表（画面デモ）は移植しない（予約通知は後続）。同じ区画に「開催・準備の通知ルール（ON/OFF）は「通知管理」画面で設定します。ルールがONの開催・準備の通知は、予約に基づき、端末の登録とサーバーの送信設定がある場合だけPush通知が送られます（到達は保証されません）」と明示する（WP25 UI文言更新で「順次接続中」から改めた）。PR⑦で、旧文言「Push通知・メールは送りません」を実挙動（PR⑤）に合わせ、「受信箱へ届けます。Push通知は、受信者が端末を登録し、サイト全体のPush配信が有効な場合に限り、別途送られることがあります。メールは送りません。既読や到達は保証しません」へ改めた。

### 失敗の扱い（入力は常に残す。成功を応答で確認するまで成功と表示しない）

| 応答 | 表示 |
|---|---|
| 400 `noRecipients` | 「宛先がいません。送信できません」（送信していない） |
| 400 その他 | 入力を受け付けられなかった旨（送信していない） |
| 404 | 「このイベントの通知を送れなくなりました」。閉じるとタブを消す |
| 409 `recipientLimit` | 宛先が上限を超えた旨（送信していない） |
| 409 `requestId` | 送信番号の重複。新しい `requestId` で押し直せる |
| 429／403 | 日本語で案内（送信していない） |
| 401 | 既存の失効処理（ログインへ戻す） |
| 通信不能・500・形式違いの200 | 「送信されたか確認できません」。もう一度押すと**同じ `requestId`** で再送する（サーバーが冪等に扱い1件のまま）。内容を変えたら新しい `requestId` |

### 読取予算・保存

- 履歴のGETはタブを最初に開いたとき1回だけ（失敗時の「再読み込み」で再取得）。定期再取得・タブの切替では取らない。プレビューは確認モーダルを開いたときだけ。
- `requestId`・入力・送信内容はこのクロージャのメモリだけで、DOM属性・URL・console・端末ストレージへ出さない。画面離脱・利用者変更で破棄する。

### 検査

- `scripts/manual-notification-browser.cjs`（`SEM_FOCUSED_MANUAL_NOTIFY=1`。CIは `acceptance-browser-focused` の専用step・3分上限）：実製品ホスト・合成DB・仮想認証器で、権限なしの非表示とAPI 0回、履歴GET 1回、入力検査（80／2000・絵文字・制御文字）、宛先4人（停止中・メール未確認・非参加者を除く）、二重クリックでPOST 1回、応答喪失後の同じ `requestId` 再送で1件、各エラー表示と入力保持、権限喪失、401、履歴の失敗・50件・形式違い、編集mode、幅・明暗、外部通信0・例外0・秘密の非残存。実サーバーへ届く送信は流量（5回/分）内の4回で、他は応答を差し替えて確認する。
- `scripts/authentication-source-checks.py` の WP25 PR④ ブロック（POSTの呼出し箇所・requestId・送信中無効化・401/404/409/429・Push/メール到達を断定しない文言・新規JSなし）。

## 未実施・後続

Push配信の実端末への到達（PR⑤でサーバー側は接続済み。実VAPID鍵・実送信・実機はユーザー作業）、予約通知（開催・準備）、実機・公開環境・人の受入。受信箱への実際の到達（受信者側の表示）はこの検査では確認しない（サーバー側は `ManualNotificationChecks` が `MessageReader` で確認）。

## 通知ごとのPush指定・強制送信

作成API・送信履歴・UIに `pushMode`（off／on／force）・`forceReason`・`pushAdmitted` を追加した。契約は [MANUAL-PUSH-MODE-CONNECTION](MANUAL-PUSH-MODE-CONNECTION.ja.md)。`pushMode` 省略は on で、旧3項目の本文・冪等キーは互換のまま。

## メールの選択（T58 PR-4）

設計は [MANUAL-NOTIFICATION-MAIL-DESIGN](../runtime/MANUAL-NOTIFICATION-MAIL-DESIGN.ja.md)。サーバーの受付・配信は PR-3（#454）で実装済み。本PRは**応答・履歴の `mail` と画面**を同時に足す（UIが応答の項目を厳密に検査するため、同じPRにする）。migrationなし。

- **応答**：作成応答（再送を含む）と履歴の各行に `mail`（真偽）を足した。値は「メールの Admission があるか」だけで、宛先・件数は返さない。
- **画面**：「参加者への通知」に「メールでも送る」（既定オン＝既定は「両方」）を追加。送信本文は常に `mail` を明示（`true`／`false`）。確認モーダルに「メール：送る／送りません」、履歴に「メール」列（受付済み／送らない）、成功文を追加。応答の `mail` が要求と違えば成功扱いにしない（結果不明として同じ `requestId` で再送）。
- **強制**：強制は Push だけ（T59 で扱う）。画面にも「メールの受け取り設定は上書きしません」と明示。
- **判断（覆せる）**：設計書 Q42（「受信箱のみ」を出さない）の推奨どおりにせず、既存の Push 指定（オフ／オン／強制）を残したままメールのチェックを足した。メール・Push ともにオフ（受信箱のみ）も選べる。選択肢の整理は T59 で強制をサブメニューへ移すときに行う。
- **検査**：`ManualNotificationMailChecks`・`ManualNotificationChecks`（応答・履歴の形と値）、`manual-notification-browser.cjs`（`SEM_FOCUSED_MANUAL_NOTIFY=1`。メールの初期オン・外した送信・不一致応答・履歴列）、`authentication-source-checks.py`。実メール・実機・人の受入は未実施。
