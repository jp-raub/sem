# 受付（チェックイン）の接続（WP19）

台帳の完了条件：参加者本人が自分のチェックインQRを発行・再発行でき、受付担当の管理者がQRの読取または手動で受付を完了・取消できる。読取と受付完了は別操作で、二重受付・古い版・再発行後の旧QRは競合として拒否する。要件・順序の正本はNotion。この文書は**接続の契約と進捗**だけを持つ（要件を複製しない）。

## 進捗

| PR | 内容 | 状態 |
|---|---|---|
| ① | 受付QRの発行・再発行・本人状態API（`GET`／`POST /api/ui/events/{id}/checkin-qr`）＋検査基盤 `tests/Sem.Reception.Checks` | **本PR（サーバーAPIと合成検査まで。UIは未接続）** |
| ② | QR読取の記録API（読取だけ。受付完了は作らない） | 未着手 |
| ③ | 受付完了API（QR・手動共通） | 未着手 |
| ④ | 受付取消API | 未着手 |
| ⑤ | 一覧・履歴の読取API（管理者） | 未着手 |
| ⑥〜⑩ | UI接続（本人のQR／管理者タブ／読取→確認→完了／手動受付／取消） | 未着手 |

固定mock（`wwwroot` の `event-operations.js`・`checkin-reception.js`・`checkin-reception.css`）は変更しない。UIはPR⑥以降で接続するまで、模擬のまま（受付QR・受付状態は未接続で、成功表示しない）。

## PR①：受付QRの発行・再発行・本人状態API

### 範囲

- **含む**：`GET`／`POST /api/ui/events/{id}/checkin-qr`（本人の状態取得・発行・再発行）。監査ログの表示名「受付QR発行」。
- **含まない（未接続）**：QR読取の記録・受付完了・受付取消・受付一覧（PR②〜⑤）、UI（PR⑥〜⑩）、管理者による代理発行（作らない。管理者の代行は手動受付）。
- 既存の保存モデルだけを使う（**新migration・新規一意制約・索引なし**。`Sem.Storage`・`model-provenance.json` は変更しない）：`EventParticipantQrs`（(イベント, 利用者)ごと1行。`RowVersion>0`・`TokenHash` 64桁一意・`ProtectedToken`）・`EventReceptions`（本人状態の読取だけ）・`Audits`。
- 新規 `Runtime/CheckinQrService.cs`・`CheckinQrEndpoints.cs`。サービスと流量制限政策は `AddSemEventReads()`（`AddSemCheckinQr()`）、エンドポイントは `MapSemEventDetail()` の `MapSemCheckinQr()` から登録する。**実認証モードだけ**で、demoと製品 `Program.cs` には現れない。QRのSVG生成は既存の `ProfileQrSvg.Create(text, label)` を共用する（QRライブラリを使うのは `ProfileQr*.cs` だけ）。

### 対象と権限

通常セッションの**本人だけ**（対象のIDは受け取らない）で、そのイベントの**現在の参加者**＝削除されていない曲・パート定義の演奏登録者、または観覧者。毎回DBで確認し（通常セッション・有効・メール確認済み・SecurityStamp一致・失効なし）、claimを信用しない。

- 未認証・失効は401、限定Cookie（登録用・復旧用・初期設定用）は403。
- 不明なイベント・開催日時が読めないイベント・非参加者（全体管理者・担当管理者でも参加していなければ）・参加を解除された人・Hiddenで非管理者は、**区別せず同じ本文・ヘッダーの404**。入力検査（400）より先に判定する。
- 非公開（Hidden）でも、管理者である参加者は対象。

### API

- 共通の境界：no-store・クエリ文字列不可（400）。GETは本文なし。POSTは `JsonPostBoundary`（POST・CSRF・Origin・`application/json`・本文**1KiB**・厳格JSON・最大深さ4）。
- **`GET`** → `{ issued, version, expiresAt, expired, displayable, reception, url?, qrSvg? }`。`version` は未発行0。`expiresAt` は未発行でもイベントの期限（UTC表記）。`reception` は `none`（未受付・取消済み）または `received`。`url`・`qrSvg` は `displayable`（発行済み・期限内・保存したトークンを復号でき保存ハッシュと一致）のときだけ。復号できない（鍵の喪失・改ざん・ハッシュ不一致）ときは `displayable:false` で、**再発行で回復**する。期限後も `displayable:false`。
- **`POST`** `{ expectedVersion }`（余分・欠落・重複した項目は400 `body`。数値でない・負・2^53超は400 `expectedVersion`。未発行は0）→ `{ version, expiresAt, url, qrSvg }`。
  - 判定順：権限（401／403／404）→ 入力検査（400）→ 期限後は **409 `expired`**（版より先）→ 版違いは **409 `versionChanged`＋`currentVersion`** → 発行。
  - 行なしは版1で追加、あれば `RowVersion == expectedVersion` の条件付きUPDATEで版+1（行数1を確認、0なら409）。ハッシュと保護済みトークンを置換するので、**旧QRは即無効**（旧ハッシュはDBに残らない）。
  - 冪等再送は無い（再送で版が進む。結果不明のときはGETで版を取り直す）。
- 流量制限（暫定値。`CheckinQrOptions`）：発行はユーザー別 5回/10分（既定）とIP別 20回/10分、状態取得はIP別 60回/分。超過は429（no-store）。
- エラー本文は固定語だけ。入力値・例外・SQL・トークンは返さずログにも出さない。500は全体を巻き戻した後の固定文。

### トークン・URL・期限

- トークン：`RandomNumberGenerator` 32バイトのBase64Url（パディングなし43文字）。**DBにはトークン平文を置かない**。`TokenHash` ＝ `SHA-256("event-checkin-qr:" + token)`（大文字16進64桁。プロフィールQRの `profile-qr:` とは接頭辞・表・期限を共用しない）。`ProtectedToken` ＝ 目的別Data Protection（`SEM.EventCheckinQr.Token.v1`）で保護した値（再表示用）。
- URL：`{PublicOrigin}/#/checkin?token=<43文字>`。公開オリジンは配置設定（`AuthenticationSettings.PublicOrigin`）で、要求のHostヘッダーは使わない。トークンはフラグメントに置き、サーバーへ送られない。クエリ・Cookie・ログに置かない。
- QR：サーバー生成の固定構造SVG（`aria-label="受付QR"`。スクリプト・リンクなし・トークンの文字列を含まない）。
- 期限：**イベント開催日（日本時間）の23:59:59.999まで**（開催日時から計算。ちょうど期限は有効、1ミリ秒後から無効）。保存はしない（期限列なし）ので、開催日時を変えれば期限も追随する。

### 保存と監査

- 発行は `BEGIN IMMEDIATE` の1トランザクション：本人・参加者の再確認 → 期限 → 版照合 → 追加／条件付きUPDATE → `Audits`（種類 `CheckinQrIssued`・操作者・イベントID だけ。トークン・ハッシュ・期限は書かない）→ 同じコミット。途中の失敗は全体を巻き戻し、版も進めない。
- 本人状態の読み取りは読取専用トランザクションで、何も書かず期限も延長しない。
- 通知（`BusinessNotifications`）は書かない。

### 検査

- `dotnet run --project tests/Sem.Reception.Checks -c Release`（`integration-checks-dotnet` の後半に追加）。実HTTP経路・合成DB（一時SQLite）・偽の時計。`QrChecks.cs`（権限・入力境界・版違い・期限・再発行・復号不可・参加解除・強制失敗の巻戻し・トークン平文の非漏えい）・`QrConcurrencyChecks.cs`（同時の初回発行／同時再発行で成功1件・旧ハッシュが残らない・別々の本人は干渉しない）・`QrLimitChecks.cs`（流量制限）。
- 静的：`scripts/authentication-source-checks.py` の WP19 ブロック（実認証モードだけ・BEGIN IMMEDIATE・条件付き更新と行数確認・接頭辞の分離・QRライブラリは `ProfileQr*.cs` だけ・Auditsとログにトークンを渡さない）。
- 実施範囲：ローカルの合成検査のみ。公開応答・実機・人の受入は未実施。

### 暫定値・仮判断（要確認）

1. 保存済みトークンを復号して**QRを再表示する**（`ProtectedToken` を使用）。鍵を失った場合は再発行で回復する。
2. 期限＝開催日（日本時間）の終わり。有効期間を持つ列は作らない。
3. 発行は本人だけ（管理者の代行は手動受付）。
4. 流量制限の値（発行 5回/10分、状態取得 60回/分）。
5. QR内容は `{PublicOrigin}/#/checkin?token=<43>`。リンクを直接開いても自動で読み取らない（PR⑥以降のUIで、トークンを消して「受付担当者に提示してください」だけ表示する予定）。

## 後続PRの契約（要点。詳細は着手時に追記）

- ② `POST …/checkin/reads`：読取だけを記録（`EventQrReads`・`EventQrOperations`）。受付状態は変えない。無効な読取（行なし・別イベント・非参加者・期限切れ・旧版）はすべて同じ404。
- ③ `POST …/receptions`：QR・手動共通。二重受付・古い版・再発行後の旧QR・読取の鮮度を競合として拒否。
- ④ `POST …/receptions/cancel`：行も読取も削除しない（取消日時・取消者を記録）。
- ⑤ `GET …/receptions`：管理者の一覧・履歴。`TokenHash`・`ProtectedToken` は選択しない。
