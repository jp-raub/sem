# 通知ごとのPush指定と強制送信の接続

管理者の任意通知（[MANUAL-NOTIFICATION-CONNECTION](MANUAL-NOTIFICATION-CONNECTION.ja.md)）に、**通知ごとのPush指定**（オフ／オン／強制）を足す接続。保存列は #293 で追加済みの `ManualNotificationOperations.PushMode`（`'Off'|'On'|'Forced'`、既定 `'On'`）と `ForceReason`（Forced のときだけ1〜200字、他はNULL）。**migrationは追加しない**。新規JSファイル・`wwwroot`・`Program.cs` は変更しない（既存の `ProductUI/event-view.js` の `nx*` 部と `authentication.js` の呼び出し1か所を拡張）。**実Push・実VAPID鍵・実DBには触れていない**（合成データ・一時SQLiteの検査だけ）。

受信箱（`Messages`）への配信は、どの指定でも従来どおり（Pushの指定は受信箱に影響しない）。

## 作成API

`POST /api/ui/events/{id}/notifications/manual`（既存）の本文に `pushMode` を足した。

| 項目 | 内容 |
|---|---|
| `title`・`body`・`requestId` | 従来どおり（必須） |
| `pushMode` | 省略可。`"off"`／`"on"`／`"force"`。**省略は `"on"`**（旧3項目の本文はそのまま通る）。それ以外の語・型・null は400 `pushMode` |
| `forceReason` | `pushMode` が `"force"` のときだけ**必須**（前後の空白除去後1〜200字。制御文字・改行は不可）。無い・空・長すぎる・文字列でないは400 `forceReason`。`force` 以外で付けたら400 `body` |

- 未知の項目・重複・欠落は従来どおり400 `body`。**エラー応答へ入力（理由を含む）を反映しない**。ログにも出さない。
- 応答は `{id, recipientCount, sentAt, pushMode, pushAdmitted}`（**`forceReason` は返さない**）。`pushMode` は `"off"|"on"|"force"`、`pushAdmitted` は「Push配信の受付（Admission）が作られたか」の真偽（Off・全体スイッチOFFなら false）。**端末への到達ではない**。履歴の `pushAdmitted` と同じ意味。再送（冪等）も同じ値を返す。
- 順序は従来どおり（クエリ → 境界 → セッション → 流量 → 権限（DB）→ 入力 → 書込み）。**強制の権限・理由・流量の確認は保存トランザクション内**（`BEGIN IMMEDIATE`）。

### 権限

`force` を使えるのは、全体管理者と、そのイベントの担当管理者（＝任意通知を送れる人と同じ）。毎回DBで確認し、保存Tx内で再確認する（非担当・一般は従来どおり404で、入力検査より先）。

### 流量制限（強制だけ）

**1管理者あたり24時間に最大3回**（暫定値。`ManualNotificationService.ForceLimit`／`ForceWindowSeconds` の1か所の定数）。数えるのは保存済みの操作行（`PushMode='Forced'`・操作者・受付時刻が直近24時間）。超過は **429 `{code:"forceLimit"}`**（固定文言・入力を返さない・何も書かない）。

- 管理者ごとの枠（別の管理者は独立）。イベントをまたいで数える。
- **保存済みの再送（冪等）は数えず、上限に達していても保存済みの結果を返す**（再送の判定は上限判定より先）。
- off／on／省略は上限の対象外。既存のユーザー別の送信枠（`ManualNotificationUserPermitLimit`）とIP別の枠はそのまま。
- プレビュー（宛先人数）は変更しない。**オプトアウト人数は出さない**。

### 冪等

操作Id・監査Idの計算は従来どおり。**canonical key**（要求の正規形）は、`pushMode` が `on` のときは**旧3要素のまま**（旧形式・省略時・`"on"` 明示のどれで再送しても同じキー）。`off` は4要素目に `"off"`、`force` は `"force"` と理由を足す。同じ `requestId` で内容（Push指定・理由を含む）が違えば409 `requestId`。

### 監査

`ManualNotificationSent` は**種別・操作者・イベントIDだけ**（従来どおり）。強制の理由・Push指定は入れない。理由は `ManualNotificationOperations.ForceReason` だけに保存する（応答・履歴・ログへも出さない）。

## 送信履歴

`GET /api/ui/events/{id}/notifications/manual` の各行に `pushMode`（`"off"|"on"|"force"`）と `pushAdmitted`（真偽）を追加した。強制の理由は返さない。

## 配信の優先順位（Planner／Worker）

受付（`ManualPushPlanner`）と送信直前の再確認（`NotificationWorker`）は、次の順で判断する。

1. 全体スイッチ／Epoch（OFF・Epoch不一致なら `Suppressed`／`Deactivated`。受付時はAdmissionを作らない）
2. `PushMode=Off`（受付時はAdmissionを作らない。送信直前は `Suppressed`／`ModeOff`）
3. 期限（`Expired`）
4. 利用者の有効性・権限（有効・メール確認済み・見える通知か）
5. オプトアウト：**Forced かつ、強制した管理者が送信時点でも権限ありなら無視**。権限を失っていれば本人のオプトアウトを尊重（`Suppressed`／`OptedOut`）。権限＝有効・メール確認済み・全体管理者または担当管理者（`ManualPushPlanner.ActorMayForceAsync`）
6. 有効な端末（端末なしは Preparation `NoDevice`、受付後に消えたら `Suppressed`／`NoDevice`）
7. VAPID設定（送信器が未設定なら `NotConfigured` のまま待つ。受理にしない）

- **強制でも、端末がない・端末の通知許可がない（購読が失効）場合は送れない**。それは正常な結果として記録し（`NoDevice`／`Failed`＋`Gone`）、成功扱いにしない。
- 受付時、強制は Preparation の `OptedOut` を作らず、オプトアウトした人の端末にも Delivery を作る（強制した管理者の権限は保存Tx内で確認済み）。
- 受信箱への配信は常に従来どおり。

## UI

`ProductUI/event-view.js`（既存）の「参加者への通知」に追加した。

- 「Push通知」の選択（ラジオ）：**オフ**（受信箱のみ）／**オン**（既定。受信者の設定に従う）／**強制**。
- **強制を選んだときだけ**、理由の入力（必須・200文字・文字数表示）と注意文「利用者がオプトアウトしていても送ります。実行理由は記録されます。」を出す。端末・通知許可がない人には送れない旨も併記する。
- 確認モーダルに指定と（強制のときは）理由を表示し、強制は送信ボタンも「強制して送る」にする。成功後は指定をオンへ戻す。
- 全体スイッチがOFFのときは「サイト全体のPush配信が停止中のため、Pushは送られません」を表示する。**全体管理者（`options.isAdmin`）のときだけ**、既存の `GET /api/ui/admin/manual-push` を1回だけ読む（担当管理者は読めないため出さない・失敗や形式違いでも何も出さない＝OFFと断定しない）。
> **廃止（VAPIDの有無で決まる方式へ変更）**：この節の全体スイッチ（API・画面）は廃止した。現行は [サービス全体のPush配信（VAPIDの有無）](MANUAL-PUSH-ACTIVATION-CONNECTION.ja.md) を参照。
- 履歴に「Push」列（オフ／オン／強制、受付済み／Push未受付）を追加。応答の形（`pushMode`・`pushAdmitted`）を厳密に検査し、不正なら履歴の読取失敗にする。作成の成功応答も形・`pushMode` が要求と一致するかを検査し、一致しなければ成功扱いにしない。
- 429 `forceLimit` は「強制送信は24時間に3回までです」と案内し、入力を残す。

## 検査

- サーバー：`tests/Sem.EventAdmin.Checks/ManualPushModeChecks.cs`（省略＝on・off／on／force・理由の必須と長さ・制御文字・権限404・24時間3回で429・窓の経過・再送・理由違いの409・監査に理由なし・履歴の pushMode／pushAdmitted・全体スイッチOFFではAdmissionなし）。既存の `ManualNotificationChecks.cs` は新しい応答形状へ更新。
- 配信優先：`tests/Sem.Notification.Checks/WorkerChecks.cs`（`ManualPushModeAsync`：Off・受付後Off・強制でオプトアウト無視・受付後のオプトアウト・強制者が権限喪失〔担当解除／停止／メール未確認／降格〕でオプトアウト尊重・全体スイッチOFF／期限／利用者無効が強制より先・端末なし／端末消失・購読失効Gone・VAPID未設定NotConfigured・強制の再送）。
- 静的：`scripts/authentication-source-checks.py`（定数1か所・Tx内の確認順・監査に理由なし・canonical key・Worker優先順・UIのfetch数と表示条件）。
- ブラウザー：`scripts/manual-notification-browser.cjs` の「通知ごとのPush指定・強制送信」節と更新済みの形状検査。集中実行は `SEM_FOCUSED_MANUAL_NOTIFY=1`。

## 仮判断・未実施

- 流量制限の24時間3回は暫定値。操作行の受付時刻で数える（受付が成功した強制だけを数え、失敗・拒否は数えない）。
- 強制の canonical key は、理由違いの再送を別内容（409）にするため、`force` では理由も含める（`on` は旧形式のまま）。
- 作成の成功応答にも `pushMode`・`pushAdmitted` を足した（UIが履歴を再取得せず即時に正しい表示にするため。仕様の「履歴の取得API」に加えた仮判断）。
- 強制を選べる人は「任意通知を送れる人」と同じにした（全体管理者・担当管理者）。強制専用の権限段階は設けていない。
- 実Push・実VAPID鍵・実機への到達、公開環境、人の受入は未実施。
