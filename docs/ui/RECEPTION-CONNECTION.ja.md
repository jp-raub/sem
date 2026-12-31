# 受付（チェックイン）の接続（WP19）

台帳の完了条件：参加者本人が自分のチェックインQRを発行・再発行でき、受付担当の管理者がQRの読取または手動で受付を完了・取消できる。読取と受付完了は別操作で、二重受付・古い版・再発行後の旧QRは競合として拒否する。要件・順序の正本はNotion。この文書は**接続の契約と進捗**だけを持つ（要件を複製しない）。

## 進捗

| PR | 内容 | 状態 |
|---|---|---|
| ① | 受付QRの発行・再発行・本人状態API（`GET`／`POST /api/ui/events/{id}/checkin-qr`）＋検査基盤 `tests/Sem.Reception.Checks` | 完了（#231。サーバーAPIと合成検査まで。UIは未接続） |
| ② | QR読取の記録API（`POST /api/ui/events/{id}/checkin/reads`。読取だけ。受付完了は作らない） | 完了（#233。サーバーAPIと合成検査まで。UIは未接続） |
| ③ | 受付完了API（`POST /api/ui/events/{id}/receptions`。QR・手動共通） | 完了（#234。サーバーAPIと合成検査まで。UIは未接続） |
| ④ | 受付取消API（`POST /api/ui/events/{id}/receptions/cancel`。行も読取も削除しない） | 完了（#235。サーバーAPIと合成検査まで。UIは未接続） |
| ⑤ | 一覧・履歴の読取API（管理者。`GET /api/ui/events/{id}/receptions`） | 完了（#232。サーバーAPIと合成検査まで。UIは未接続） |
| ⑥ | UI：本人の「自分のチェックインQR」（イベント詳細の参加者側。①のAPIへ接続） | 完了（#236。UIだけ。ローカルの実ブラウザー検査まで） |
| ⑦ | UI：管理者の「チェックイン」タブ（一覧・検索・読取履歴。**読取専用**。⑤のAPIへ接続） | 完了（#237。UIだけ。ローカルの実ブラウザー検査まで） |
| ⑧ | UI：管理者のQR読取り→受付対応の確認→受付完了（②③のAPIへ接続。method QR） | 完了（#238。UIだけ。ローカルの実ブラウザー検査まで） |
| ⑨ | UI：管理者の手動受付（③のAPIへ接続。method Manual） | 完了（#239。UIだけ。ローカルの実ブラウザー検査まで） |
| ⑩ | UI：管理者の受付取消（④のAPIへ接続。取消後の手動の再受付を含む） | **本PR（UIだけ。ローカルの実ブラウザー検査まで）。これでWP19のUI分は完了** |
| ⑪ | サーバー・保存：チェックイン項目（受付時に参加者へ示す確認・対応事項）の編集・新規イベントの既定値・参加者本人の確認（migration `AddCheckinItems`） | **本PR（サーバーと保存だけ。画面は未接続。下の「チェックイン項目」）** |

固定mock（`wwwroot` の `event-operations.js`・`checkin-reception.js`・`checkin-reception.css`）は変更しない。本人の受付QR（PR⑥）・管理者の一覧・読取履歴（PR⑦）・管理者のQR読取り→受付完了（PR⑧）・手動受付（PR⑨）・受付の取消（PR⑩）で、受付のUIはすべて製品APIへ接続済み。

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

## PR②：QR読取の記録API

### 範囲

- **含む**：`POST /api/ui/events/{id}/checkin/reads`（管理者がQRを読み取った事実の記録と、確認用の参加者表示）。監査ログの表示名「受付QR読取」。
- **含まない（未接続）**：受付完了・取消・一覧（PR③〜⑤）、UI（PR⑥〜⑩）。**読取は受付状態を一切変えない**（`EventReceptions`・`EventReceptionStates`・`ReceptionOperations`・`EventParticipantQrs` を書かない）。
- 既存の保存モデルだけを使う（**新migration・新規一意制約・索引なし**。`Sem.Storage`・`model-provenance.json` は変更しない）：`EventQrReads`・`EventQrOperations`（`Kind='Read'`）・`Audits`。新規 `Runtime/CheckinReadService.cs`・`CheckinReadEndpoints.cs`。エンドポイントと流量制限政策は PR① の `MapSemCheckinQr()`／`AddSemCheckinQr()` から登録するので、**実認証モードだけ**で、demoと製品 `Program.cs` には現れない。`EventQrReads` を書く経路はこのサービスだけ。

### 権限

全体管理者または**そのイベントの担当管理者**（`EventReleaseService` と同型。毎回DBで確認し、claim・ロールを信用しない）。未認証・失効・停止中・メール未確認・SecurityStamp不一致は401、限定Cookieは403。**非担当・不明なイベント（本人である参加者を含む）は区別せず同じ本文・ヘッダーの404**（本文は `イベントがないか、受付する権限がありません。`・`code` なし）。入力検査（400）より先に判定する。Hiddenでも管理者は対象。

### API

- 共通の境界：no-store・クエリ文字列不可（400）・`JsonPostBoundary`（POST・CSRF・Origin・`application/json`・本文**1KiB**・厳格JSON）。
- `POST` `{ operationId, token }`（余分・欠落・重複は400 `body`、`operationId` はGUID（`D`形式・非空）で不正なら400 `operationId`、`token` は43文字のBase64Url以外なら400 `token`）→ 200
  `{ operationId, readId, readAt, actorDisplayName, participant:{ userId, displayName, reading, songs:[{ title, parts:[] }], spectatorOnly }, reception:{ state:"none"|"received", version, at, actorDisplayName, method } }`。
  - `songs` は削除されていない曲・パート定義の演奏登録だけ（曲順・パート順）。`spectatorOnly` は曲がない（観覧者）とき true。`reception` は表示専用で、`none` の間は `at`・`actorDisplayName`・`method` が null、`version` は受付状態の版（なければ0）。**メール・トークン・ハッシュ・受付メモは返さない**。
  - 判定順：401／403 → ユーザー別流量（429）→ 権限（404）→ 形式（400）→ 記録。
- **無効なQRはすべて同じ404**（`{ error:"このイベントの有効な参加者QRではありません", code:"qr" }`）：行なし・別イベントのQR・本人無効（停止中・メール未確認）・非参加者（参加を解除／曲の削除）・期限切れ・旧版（再発行後の旧QR）。イベントの404（`code` なし）とは区別できる。**無効な読取は何も記録しない**（読取・操作記録・監査のどれも）。
- 冪等：`operationId` は操作者ごと。**同じ内容（同じQR）の再送は元の `readId`・`readAt` を返し何も書かない**（再送時点でQRが無効になっていても元の結果を返す）。同じ操作番号で別のQRは **409 `operationId`**。無効な読取は操作番号を消費しない。
- 流量制限（暫定値。`CheckinQrOptions`）：ユーザー別 60回/分、**無効読取は別枠**でユーザー別 20回/10分（超過した無効読取は429。有効な読取は通る）、IP別 240回/分。超過は429（no-store）で何も書かない。窓の長さが違う枠は互いに掃除し合わないよう別の制限器（`CheckinReadGuard`）で数える。形式不正（400）は枠を消費しない。

### 保存と監査

- BEGIN IMMEDIATE の1トランザクション：操作者・権限の再確認 → 冪等照合 → `SHA-256("event-checkin-qr:"+token)` でこのイベントの受付QRを検索 → 本人（有効・メール確認済み）・現在の参加者・期限（開催日JSTの23:59:59.999まで）の確認 → `EventQrReads`（`TokenVersion`＝**読取時のQRの版**。PR③で再発行後の旧QRを弾くために使う）・`EventQrOperations`（`Id="qrr:"+H(操作者|イベント|operationId)`・`RequestHash=SHA-256("read|"+ハッシュ)`・`ResultJson={readId}`）・`Audits`（`CheckinQrRead`・操作者・イベントIDだけ）→ 同じコミット。途中の失敗は全体を巻き戻す。
- **トークン平文・ハッシュを `EventQrReads`・`EventQrOperations`・`Audits`・ログ・応答へ書かない**（トークンは入力のハッシュ化にだけ使う）。通知は書かない。

### 検査

- `tests/Sem.Reception.Checks`：`ReadChecks.cs`（認証・権限・同一404・入力境界・成功の記録・受付状態が不変・冪等・無効QR全種・強制失敗の巻戻し・Audits／応答／ログ／DBバイト列にトークン平文とハッシュが無い）・`ReadConcurrencyChecks.cs`（同じ操作番号の同時送信・読取と再発行の同時実行）・`ReadLimitChecks.cs`（流量制限）。
- 静的：`scripts/authentication-source-checks.py` のWP19ブロック（POST1本・権限をDBで確認・読取だけを書く・`EventQrReads` を書く経路は1サービス・Audits／ログにトークンを渡さない・メール／トークンを選択しない）。
- 実施範囲：ローカルの合成検査のみ。公開応答・実機・人の受入は未実施。

### 暫定値・仮判断（要確認）

1. 無効な読取の枠が尽きたときは、その無効読取を429にする（有効な読取は通す）。枠の事前確認はしない（読取の前に枠だけを理由に拒否しない）。
2. 同じ操作番号・同じQRの再送は、QRが再送時に無効でも元の結果を返す（冪等を優先）。参加者の表示・受付状態は再送時点の値。
3. 受付済みの参加者を読み取っても読取は記録する（二重受付の拒否は受付完了のPR③）。

## PR③：受付完了API（QR・手動共通）

### 範囲

- **含む**：`POST /api/ui/events/{id}/receptions`（管理者が参加者の受付を完了する。QR読取後の完了と手動受付の共通経路）。監査ログの表示名「受付完了」。
- **含まない（未接続）**：受付取消（PR④）、UI（PR⑥〜⑩）。PR③時点では取消がないため取消後の再受付の検査はDBで取消を再現していたが、PR④で本物の取消APIを使う検査に置き換えた。
- 既存の保存モデルだけを使う（**新migration・新規一意制約・索引なし**。`Sem.Storage`・`model-provenance.json` は変更しない）：`EventReceptions`・`EventReceptionStates`・`ReceptionOperations`（`Kind='Complete'`）・`Audits`。新規 `Runtime/ReceptionCompleteService.cs`・`ReceptionCompleteEndpoints.cs`。エンドポイントと流量制限政策は PR① の `MapSemCheckinQr()`／`AddSemCheckinQr()` から登録するので、**実認証モードだけ**で、demoと製品 `Program.cs` には現れない。`EventReceptions`・`EventReceptionStates`・`ReceptionOperations` を書く経路はこのサービスだけ（行の削除経路はない）。

### 権限

PR②と同じ（全体管理者または担当管理者。非担当・不明は区別せず同じ本文・ヘッダーの404、入力検査より先。Hiddenでも管理者は対象）。参加者本人は受付を完了できない。

### API

- 共通の境界：no-store・クエリ文字列不可（400）・`JsonPostBoundary`（POST・CSRF・Origin・`application/json`・本文**4KiB**・厳格JSON）。
- `POST` `{ operationId, userId, method:"QR"|"Manual", readId|null, expectedVersion, identityConfirmed:true, note }`（7項目すべて必須。余分・欠落・重複は400 `body`）。不正は400でcodeは項目名：
  `operationId`（GUID `D`形式・非空）／`userId`（1〜64文字・空白・制御文字なし）／`method`（`QR`・`Manual` 以外）／`readId`（**QRはGUID必須・手動はnull必須**）／`expectedVersion`（0以上の整数。受付状態がなければ0）／`identityConfirmed`（**`true` 以外は400**）／`note`（前後をtrimして0〜500コードポイント。改行・タブ・CRは可、それ以外の制御文字と孤立サロゲートは不可）。
- 200 `{ operationId, receptionId, userId, method, at, version, replayed }`（`version` は完了後の受付状態の版。**メモは返さない**）。
- 判定順（トランザクション内）：401／403 → ユーザー別流量（429）→ 権限（404）→ 形式（400）→ **権限再確認 → 冪等（`rcp:`）→ 409 `notParticipant` → 409 `alreadyReceived` → 409 `versionChanged` → QR時のみ 409 `readMismatch`／`qrReissued`／`readExpired`** → 追加。
  - `notParticipant`：現在の参加者（削除されていない曲・定義の演奏登録者、または観覧者）で、有効な利用者（有効・メール確認済み）でない。
  - `alreadyReceived`：取り消されていない受付がある。`{ at, method, actorDisplayName }`（現在の受付）を添える。**版の照合より先**。同時の受付に負けて一意制約に当たった場合もこの409。
  - `versionChanged`：`expectedVersion` が受付状態の版（なければ0）と違う。`{ currentVersion }` を添える。
  - `readMismatch`：`readId` がこのイベントのこの参加者の読取でない（他人・別イベント・存在しない）。**使用済みの読取（受付に使われた読取）は取消後も再利用できず**同じ409（読み取り直す）。
  - `qrReissued`：読取後に受付QRが再発行された（読取時の版と現在のQR行の版が違う）、またはQR行がない。
  - `readExpired`：読取から**30分を超えた**（ちょうど30分は有効）。
- 冪等：`operationId` は操作者ごと。**同じ内容の再送は元の結果を `replayed:true` で返し何も書かない**（後で取消されていても、参加者でなくなっていても元の結果。`version` は元の `expectedVersion+1`）。同じ操作番号で別内容（参加者・方法・読取・版・メモのどれかが違う）は **409 `operationId`**。
- 流量制限（暫定値。`CheckinQrOptions`）：ユーザー別 30回/分（`ReceptionCompleteGuard`）、IP別 240回/分。超過は429（no-store）で何も書かない。形式不正（400）も枠を消費する（権限確認の前にユーザー別を数えるため）。

### 保存と監査

- BEGIN IMMEDIATE の1トランザクション：上記の判定 → `EventReceptions` 追加（`Method`・QRは `ReadId`・`Note`）＋`EventReceptionStates`（行なしは版1で作成、あれば `RowVersion == expectedVersion` の条件付きUPDATEで+1し**行数1を確認**）＋`ReceptionOperations`（`Id="rcp:"+H(操作者|イベント|operationId)`・`RequestHash`＝SHA-256(内容)・`ReceptionId`・`Kind='Complete'`）＋`Audits`（`ReceptionCompleted`・操作者・イベントIDだけ）→ 同じコミット。途中の失敗は全体を巻き戻す（受付状態の版も戻る）。
- **メモは `EventReceptions.Note` にだけ書く**（`Audits`・操作記録・ログ・エラー・応答へ出さない。操作記録は内容のハッシュだけ）。トークン・ハッシュ・メールは扱わない。通知は書かない。

### 検査

- `tests/Sem.Reception.Checks`：`CompleteChecks.cs`（認証・権限・同一404・入力境界・手動／QRの成功・冪等・各409コード・使用済み読取・再発行後の旧QR・読取30分の境界・取消後の再受付・強制失敗の全体巻戻し・メモ／トークンが `EventReceptions.Note` 以外の全表・ログ・応答にない・監査ログの表示名・受付一覧（PR⑤）への反映）・`CompleteConcurrencyChecks.cs`（QRと手動の20並列で成功1件・同じ読取・同じ操作番号・同時の古い版・別々の参加者・受付と再発行の同時実行）・`CompleteLimitChecks.cs`（流量制限）。
- 静的：`scripts/authentication-source-checks.py` のWP19ブロック（POST1本・権限をDBで確認・BEGIN IMMEDIATE・条件付きUPDATEと行数確認・`EventReceptions` 等を書く経路は1サービス・Deleteなし・Audits／操作記録／応答／ログにメモ・トークンを渡さない・判定順）。PR②で追加した `EventQrReads` を書く経路の検査は、受付完了サービスを「読むだけ」の例外として更新した。
- 実施範囲：ローカルの合成検査のみ。公開応答・実機・人の受入は未実施。

### 暫定値・仮判断（要確認）

1. 手動のときだけ `readId` は null 必須、QRのときは `readId` 必須（逆は400 `readId`）。読取の操作者が受付の操作者と同じ管理者であることは要求しない（同じイベント・同じ参加者の読取であればよい）。
2. 使用済みの読取は取消後も再利用しない（`readMismatch`。計画にない追加の厳格化。再受付は読み取り直す）。
3. 読取の有効期間は読取から30分（ちょうど30分は有効）。QR自体の期限（開催日JSTの終わり）は読取の記録時に確認済みなので完了時には再確認しない。
4. 冪等の再送は、再送時に参加者でなくなっていても・取消されていても元の結果を返す。版は元の期待版+1。
5. 流量は暫定値（ユーザー別30回/分・IP別240回/分）。

## PR④：受付取消API

### 範囲

- **含む**：`POST /api/ui/events/{id}/receptions/cancel`（管理者が受付を取り消す）。新規 `Runtime/ReceptionCancelService.cs`・`ReceptionCancelEndpoints.cs`。監査ログの表示名「受付取消」。PR①の `MapSemCheckinQr()`／`AddSemCheckinQr()` から登録するので**実認証モードだけ**で、demoと製品 `Program.cs` には現れない。
- **含まない（未接続）**：UI（PR⑩。mockの取消UIは模擬のまま）。取消の理由は**受け取らず保存しない**（migrationなし）。
- 既存の保存モデルだけを使う（**新migration・新規一意制約・索引なし**。`Sem.Storage`・`model-provenance.json` は変更しない）：`EventReceptions`（`CancelledAt`・`CancelledBy` だけを更新）・`EventReceptionStates`・`ReceptionOperations`（`Kind='Cancel'`。`ReceptionId` は受付行への外部キー）・`Audits`。**受付行も読取（`EventQrReads`）も削除しない**。`EventReceptions` 等を書く経路は受付完了サービスとこのサービスだけ。

### 権限

PR②③と同じ（全体管理者または担当管理者。非担当・不明は区別せず同じ本文・ヘッダーの404、入力検査より先。Hiddenでも管理者は対象）。参加者本人は取り消せない。

### API

- 共通の境界：no-store・クエリ文字列不可（400）・`JsonPostBoundary`（POST・CSRF・Origin・`application/json`・本文**1KiB**・厳格JSON）。
- `POST` `{ operationId, receptionId, expectedVersion }`（3項目すべて必須。理由など余分な項目・欠落・重複は400 `body`）。不正は400でcodeは項目名：`operationId`／`receptionId`（どちらもGUID `D`形式・非空）／`expectedVersion`（0以上の整数。対象参加者の受付状態の版）。
- 200 `{ operationId, receptionId, status:"cancelled"|"already", version }`（`version` は取消後（already は現在）の受付状態の版）。
- 判定順（トランザクション内）：401／403 → ユーザー別流量（429）→ 権限（404）→ 形式（400）→ **権限再確認 → 冪等（`rcc:`）→ 受付がこのイベントに無ければ409 `receptionChanged` → 取消済みなら200 `already`（何も書かない）→ 409 `versionChanged`（`currentVersion` 付き）→ 取消**。
  - `receptionChanged`：受付IDがこのイベントの受付行でない（他イベントの受付・存在しないID。区別しない）。全体管理者でも他イベントの受付は取り消せない。
  - `already`：すでに取り消されている。**版照合より先**に判定し、版が古くても `already`（現在の版を返す）。同時の取消に負けた側もこの結果。操作記録・監査は増やさない。
  - `versionChanged`：`expectedVersion` が受付状態の版と違う（取消前）。
- 冪等：`operationId` は操作者ごと。**同じ内容の再送は元の結果（`cancelled`・元の `expectedVersion+1`）を返し何も書かない**。同じ操作番号で別内容（受付IDまたは版が違う）は **409 `operationId`**。
- 取消後の再受付：PR③の受付完了で、同じ参加者を**新しい行**として受け付けられる（有効な行の一意制約は取消済みの行を数えない）。使用済みの読取は再利用できない（読み取り直す。PR③の `readMismatch`）。
- 流量制限（暫定値。`CheckinQrOptions`）：ユーザー別 30回/分（`ReceptionCancelGuard`）、IP別 240回/分。超過は429（no-store）で何も書かない。

### 保存と監査

- BEGIN IMMEDIATE の1トランザクション：上記の判定 → `EventReceptions` を `UPDATE … SET CancelledAt, CancelledBy WHERE Id=… AND EventId=… AND CancelledAt IS NULL`（**行数1を確認**）→ `EventReceptionStates` を `RowVersion == expectedVersion` の条件付きUPDATEで+1（行数1を確認）→ `ReceptionOperations`（`Id="rcc:"+H(操作者|イベント|operationId)`・`RequestHash`・`ReceptionId`・`Kind='Cancel'`）＋`Audits`（`ReceptionCancelled`・操作者・イベントIDだけ）→ 同じコミット。途中の失敗は全体を巻き戻す（受付行の取消・版も戻る）。
- `CancelledAt`・`CancelledBy` 以外の列（参加者・受付時刻・受付者・方法・メモ・読取）は更新しない。メモ・トークン・ハッシュ・メール・理由は扱わず、`Audits`・操作記録・ログ・応答へ出さない。通知は書かない。

### 検査

- `tests/Sem.Reception.Checks`：`CancelChecks.cs`（認証・権限・同一404・入力境界・成功・`CancelledAt`／`CancelledBy` 以外の列が不変・冪等・別内容409 `operationId`・取消済み `already`（何も書かない）・版違い409・他イベントの受付ID409 `receptionChanged`・取消後も受付行と読取が残る・取消後の再受付で同じ参加者が2行・受付一覧／履歴（PR⑤）への反映・強制失敗の全体巻戻し・メモ／トークンの非漏洩・監査ログの表示名）・`CancelConcurrencyChecks.cs`（同時取消20並列で `cancelled` 1件・残りは `already`、同じ操作番号の同時送信、取消と再受付の同時実行）・`CancelLimitChecks.cs`（流量制限）。PR③の取消後の再受付の検査は、DBで取消を再現する代わりに本物の取消APIを使う。
- 静的：`scripts/authentication-source-checks.py` のWP19ブロック（POST1本・権限をDBで確認・BEGIN IMMEDIATE・条件付きUPDATEと行数確認・`CancelledAt`／`CancelledBy` 以外を更新しない・`EventReceptions` にDeleteなし・`EventReceptions` 等を書く経路は受付完了サービスと受付取消サービスだけ・Audits／ログにメモ・トークンを渡さない・判定順）。PR③の「書く経路は受付完了サービスだけ」を「受付完了サービスと受付取消サービスだけ」へ更新した。
- 実施範囲：ローカルの合成検査のみ。公開応答・実機・人の受入は未実施。

### 暫定値・仮判断（要確認）

1. 取消済みの再取消は、版が古くても200 `already`（版照合より先）。UIは `already` を「すでに取消されています」として最新状態へ更新する想定。
2. 冪等の再送は、後から再受付されていても元の結果（`cancelled`・元の `expectedVersion+1`）を返す。
3. 受付状態の行が無い受付行（直接投入などの不整合）は、期待版0で取消すると版1の行を作る（PR③と同型）。
4. 流量は暫定値（ユーザー別30回/分・IP別240回/分）。
5. `receptionId` はGUID `D` 形式だけ受け付ける（受付完了サービスが採番する形式）。

## 後続PRの契約（要点。詳細は着手時に追記）

- ⑥〜⑩：UI接続（本人のQR／管理者タブ／読取→確認→完了／手動受付／取消）。

## PR⑤：受付一覧・履歴の読取API（管理者）

### 範囲

- **含む**：`GET /api/ui/events/{id}/receptions`。新規 `Runtime/ReceptionListReader.cs`・`ReceptionListEndpoints.cs`。`AddSemEventReads()`（`AddSemReceptionList()`）と `MapSemEventDetail()`（`MapSemReceptionList()`）から登録する**実認証モードだけ**で、demoと製品 `Program.cs` には現れない。
- **含まない（未接続）**：UI（PR⑦以降）。書込み経路（PR②〜④）は未実装のため、`EventReceptions`・`EventQrReads` は検査のシードで直接作る（検査プロジェクトの合成DBだけ）。`EventAuditReader` の変更は不要。新migrationなし。

### 権限

全体管理者または担当管理者だけ（毎回DBで確認：有効・メール確認済み・SecurityStamp一致・失効なし。claim・ロールを信用しない）。未認証・失効は401、限定Cookieは403。非担当（参加者本人・観覧者・一般ユーザーを含む）・不明・長すぎるIDは**区別せず同じ本文・ヘッダーの404**（no-store）。Hiddenでも管理者は読める。クエリ文字列・本文は400。

### 応答

`{ participants[], reads[], history[] }`（no-store。メール・トークン・ハッシュ・読取IDは返さず、`EventParticipantQrs` は読まない）。

- `participants[]`：`{ userId, displayName, reading, entry:"performer"|"spectator", reception{ state:"none"|"received", version, receptionId, at, actorDisplayName, method, note }, lastRead{ at, actorDisplayName }|null }`。対象は**現在の参加者**（削除されていない曲・パート定義の演奏登録者、または観覧者。担当管理者自身も参加していれば含む）。`state` は取消されていない受付行があれば `received`（取消後の再受付は新しい行が現在の受付）、なければ `none`（読取だけ・取消だけも `none`）。未受付のとき `receptionId`・`at`・`actorDisplayName`・`method`・`note` は `null`。`version` は `EventReceptionStates.RowVersion`（行なしは0）。`lastRead` は本人の最新の読取（上限200件の影響を受けない）。並びは読み仮名（空なら表示名）→表示名→ユーザーIDの序数順。
- `reads[]`・`history[]` の並び：**At降順→`rowid`降順（同じ時刻なら後に書かれた行が先）**で最大200件。`At` は書込み側が揃える固定のUTC表記（ミリ秒まで）の文字列で、`Id` はランダムのため `Id` を二次キーにしない。受付・読取・本人の最新読取の取得だけ生SQL（`Database.SqlQuery`。値は補間文字列のパラメーター、LIKE・連結なし、トークン・ハッシュ・メールを選ばない最小投影。読取は `ORDER BY At DESC, rowid DESC LIMIT 200`）にし、メモリ上の並べ直しも時刻の実値（Ticks）→`rowid` 降順にする。`rowid` は応答へ出さない。保存モデル・migrationは変えない。将来PostgreSQL等へ切り替えるときは挿入順の列での並びへ置き換える（`EVENT-AUDIT-CONNECTION.ja.md` と同じ方針）。
- `reads[]`：`{ at, displayName, actorDisplayName }`。新しい順・最大200件。
- `history[]`：`{ receptionId, userId, at, actorDisplayName, method, cancelledAt, cancelledByDisplayName }`。取消済みも含む（取消は `cancelledAt`／`cancelledByDisplayName` で表し、行は消さない）。参加を解除した人の行も残る。新しい順・最大200件。**メモは載せない**。
- 時刻はUTC（`yyyy-MM-ddTHH:mm:ss.fffZ`）。受付メモは**現在の受付の `note` だけ**で、この管理者向けの応答にだけ載る（非管理者は404のためメモに到達しない。取消済みの受付のメモは返さない）。
- 読取専用（`BEGIN`（deferred）の1スナップショット）で、何も書かない。監査・通知も書かない。

### 流量制限（暫定値。`ReceptionListOptions`）

ユーザー別 60回/分、IP別 120回/分。超過は429（no-store）。

### 検査

- `tests/Sem.Reception.Checks/ListChecks.cs`（`Program.cs` から呼ぶ）：権限（401・403・非担当／不明／一般ユーザーの同一404）、参加者と状態の網羅（未受付・受付済み・取消後・再受付で2行・読取だけ・参加解除）、上限200と並び順（挿入順に依らない）、同一時刻の行を1行ずつ保存した並び（後に書いた行が先・上限200の境界で後の行が残る・再読取で同じ並び）、トークン・ハッシュ・メールが応答・ログに出ないこと、受付メモが管理者の応答だけに出ること、書込みがないこと、流量制限（ユーザー別・IP別）。
- 静的：`scripts/authentication-source-checks.py` のWP19ブロック（GET1本・実認証モードだけ・管理者をDBで確認・`TokenHash`／`ProtectedToken`／メールを使わない・書込みなし・ログなし）。
- 実施範囲：ローカルの合成検査のみ。公開応答・実機・人の受入は未実施。

### 暫定値・仮判断（要確認）

1. 履歴にメモを載せない（現在の受付の `note` だけ）。履歴でメモが必要になれば後続で追加する。
2. 上限200件は reads・history それぞれ。`reads`／`history` の取得は保存時刻の降順（書込み側が固定のUTC表記で保存する前提）で絞り、念のため時刻の実値で並べ直す。
3. 参加者の並びは読み仮名順（UIの並びが決まれば見直す）。
4. 流量制限の値。

## UI接続（WP19 PR⑥）：本人の「自分のチェックインQR」

**UIだけの変更**（サーバー・保存モデル・migration・`Program.cs`・`wwwroot`・`scripts/cd` は変更しない）。実装は `ProductUI/event-view.js` の「本人の『自分のチェックインQR』」部と、`ProductUI/authentication.js` の dialog 接続（確認ボタン・閉じる・`cancel()`）。新しいJSファイルは作らない（配布許可リストが固定のため）。

### 表示の条件と骨格（mockと同じDOM・文言）

- イベント詳細の参加者側 `aside.side` の末尾へ、mockと同じ `<hr>`＋`<button id="my-checkin-qr">自分のチェックインQR</button>`＋`<p class="tiny">受付状態：未受付|チェックイン済み</p>` を置く。対象は詳細の `selfState` が `performer`／`spectator` の**本人だけ**（それ以外は取得もしない）。取得した `GET /api/ui/events/{id}/checkin-qr` が **404 ならボタンも状態も出さない**。取得できていない間は何も出さず、取得失敗（通信・429・5xx・形式違いの200）は「受付QRの状態を取得できませんでした。自動で再取得します。」だけを出す（未受付とも受付済みとも言わない）。401はログイン画面へ。
- 受付状態はサーバーの `reception`（`none`＝未受付／取消済み、`received`＝チェックイン済み）だけを表示する。状態の取り直しは、再描画のうち前回の取得から30秒以上たっているときだけ（IP別60回/分の枠を自動再取得で使い切らないため）。背景の取得は `url`・`qrSvg` を捨てる。
- 編集mode中（概要の編集中）はボタンを `disabled`（mock準拠）。モーダルを開いている間は、既存の流儀どおり自動再取得を保留する（`dialog.open`）。モーダルの送信中は×・Escape・背景クリックで閉じられず（`createBusy`）、`editing()` も真になる。
- モーダルは共通 `#dialog`。題名は「イベント用チェックインQR」（mockの「（画面デモ）」を外す）。受付リンクのラベルは「受付リンク」（「模擬」を外す）。mockの「画像はダミー…模擬読取り欄」の注記は出さない。

### モーダルの内容

| 状態（開くたびにGETして確定） | 表示 |
|---|---|
| 読込中・失敗 | 「受付QRを読み込んでいます。」／失敗は「受付QRを読み込めませんでした。…」と `#retry-checkin-qr`「再読み込み」 |
| 未発行 | 「ユーザー×イベントの受付用です。プロフィールQRとは別です。」と発行の案内、`#issue-checkin`「QRを発行」（確認なしで `POST {expectedVersion:0}`） |
| 発行済み・表示可（`displayable`） | `.checkin-dummy` の中に qrSvg の `<img>`（`data:image/svg+xml`。表示前にSVGを再検査）、readonly の `#checkin-link`（ラベル「受付リンク」）、期限（日本時間）、同じ説明文、`#reissue-checkin`「QRを再発行（旧リンク無効）」 |
| 発行済みだが表示できない（復号不可など） | 「受付用QRを表示できません。「QRを再発行」で新しいQRを発行してください（旧リンクは使えなくなります）。」＋再発行ボタン |
| 期限切れ | 「受付用QRの期限（…）を過ぎています。このイベントでは再発行できません。受付担当者に手動での受付を依頼してください。」（再発行ボタンは出さない） |

- **再発行は確認を挟む**：ボタンを押すと同じモーダルが確認表示（「再発行すると、いまのQRと受付リンクは（期限内でも）すぐに使えなくなります。…」・「再発行する」・キャンセル）に変わり、「再発行する」で `POST /api/ui/events/{id}/checkin-qr` `{expectedVersion}` を1回だけ送る。送信中は全ボタン無効で二重クリックでも1回。成功すると新しいQRを再描画し「QRを再発行しました。旧QR・旧リンクは使えなくなりました。」を出す。応答は `{version,expiresAt,url,qrSvg}` の形・URLの形式（`…/#/checkin?token=<43>`）・版の増加を検査し、満たさなければ成功扱いにしない。
- **失敗の表示**（いずれも「再発行していません」を明示）：409 `versionChanged`（他の画面で更新済み。最新を取り直して表示）、409 `expired`（期限切れの案内へ）、403、404（参加者でなくなった。閉じると画面を更新）、429、400、401（ログイン画面へ）。
- **結果不明**（通信失敗・500・その他の5xx・形式違いの200・想定外の409）：同じ操作は再送せず（再送で版が進むため）、`GET` で実際の版を確かめる。版が変わっていなければ「QRは更新されていません」、変わっていれば「QRは更新されていました」と新しいQRを表示する。確かめる `GET` も失敗したときは「結果を確認する」を促し、確かめるまで再発行を送らない。

### 秘密の扱い

- トークン・URL・SVGは、モーダルを開いている間だけ `event-view.js` のクロージャのメモリ（モーダルの状態 `m`）に置く。URLは入力欄の `value` プロパティだけ（DOM属性・URL・console・`localStorage`／`sessionStorage`・Cookieへ出さない）。QR画像は `data:image/svg+xml` の `<img>`（SVGは固定構造でトークンの文字列・スクリプト・リンクを含まない）。
- モーダルを閉じる・別の画面へ移る・利用者が変わる・ログアウト・`pagehide` で破棄する。再表示は開くたびのGET（保存済みトークンの復号はサーバー側）。状態表示用の保持値（`rq`）には秘密を含めない。

### mockとの意図した差分

題名の「（画面デモ）」・リンクのラベルの「模擬」・ダミー注記・模擬の `?checkin=` リンクを外した。確認つきの再発行、発行ボタン、期限・状態の案内、エラー表示を足した（mockは確認なしで即再発行）。`.checkin-dummy` の枠（180px・黒枠）はmockと同じで、中に実QRを置く。リンクを直接開いたときの案内（`#/checkin?token=…`。トークンをURLから消して「受付担当者に提示してください」だけ表示する予定の経路）は**未接続**（管理者の読取UI＝PR⑧と併せて接続する）。

### 検査

- `scripts/reception-qr-browser.cjs`（`SEM_FOCUSED_RECEPTION_QR=1 node scripts/product-authentication-browser.cjs`。CIは `acceptance-browser-focused` の専用step・timeout 3分）。実製品ホスト・合成DB・仮想認証器。確認：参加者（演奏者・観覧者）だけに表示・非参加者は取得もしない・受付済み／取消済みの表示、GETの404／500／401／形式違い、編集mode中の無効、未発行→発行（二重クリックでPOST1回・版0）→再表示→確認つき再発行（キャンセルでは送らない・二重クリックで1回・版1）・旧ハッシュが残らない・監査、`displayable:false`・期限切れ・異常なSVG／URL、再発行の409 versionChanged／expired・401・403・404・429・500・通信失敗・形式違いの200、結果不明の再取得での確定（確かめる再取得も失敗する場合・応答だけ届かなかった本物の再発行）、トークンがURL・DOM属性・console・storage・要求に残らないこと、`pagehide` での破棄、CSP違反・外部通信なし、390／1440px×明暗で最終mockとの骨格（`.side` の3要素・モーダルの各要素）の一致、demoは従来のmock動作で製品APIを呼ばない。
- 静的：`scripts/authentication-source-checks.py` のWP19 PR⑥ブロック（受付QR APIへの接続は1か所・送信は `{expectedVersion}` だけ・Web Storage／console／Cookie／リンクを使わない・HTMLを実行しない・URLは `value` プロパティだけ・SVGの再検査と `data:` 画像・参加者だけ・編集mode・二重送信防止・秘密を `rq` に持たない・破棄の接続）、`scripts/browser-ci-checks.py`（node呼び出し17・`RECEPTION_QR` の配置と専用step）。
- 実施範囲：ローカルの実ブラウザー検査（合成データ）。**未実施**：実機・実カメラ・複数端末・公開環境・人の受入。QRを受付担当者が読み取る側（PR⑦〜⑩）は未接続。

### 暫定値・仮判断（要確認）

1. 期限切れの表示は「再発行してください」ではなく、手動受付の依頼を案内する（サーバーが期限後の再発行を409 `expired` で拒否するため。再発行ボタンを出すと必ず失敗する）。復号できない等の `displayable:false`（期限内）は「再発行してください」と案内する。
2. 500も結果不明として再取得で確かめる（500は巻き戻し後の固定文だが、応答だけが失われた場合と区別できないため）。
3. 受付状態の再取得は30秒以上あけた再描画のときだけ（モーダルを開くたびは別に1回）。管理者が受付を完了してから本人の画面に反映されるまで最大約30秒＋再描画間隔。
4. 受付QRのGETは、再発行のモーダルの確認のたびではなく、開くたびと結果不明の確認のときだけ送る。

## UI接続（WP19 PR⑦）：管理者の「チェックイン」タブ（一覧・検索・読取履歴。読取専用）

**UIだけの変更**（サーバー・保存モデル・migration・`Program.cs`・`wwwroot`・`scripts/cd`・`tests/Sem.Authentication.Fixture` は変更しない）。実装は `ProductUI/event-view.js` の「管理者の『チェックイン』タブ」部（`ck*`）。新しいJSファイルは作らない。接続先は PR⑤ の `GET /api/ui/events/{id}/receptions` **だけ**で、QRの読取の記録・受付完了・取消のAPIは呼ばない。

### 表示の条件と骨格（mockと同じDOM・文言）

- 詳細の `canManage`（全体管理者または担当管理者）が真のときだけ、`.event-tabs` の末尾へ `button[role=tab][data-ops-tab="checkin"]`「チェックイン」を足し、`.event-layout` の直後へ `section.panel.operations-pane[data-ops-pane="checkin"]`（`role=tabpanel`・`aria-labelledby`・初期は非表示）を置く。一般ユーザー・別イベントの担当管理者（このイベントでは非担当）には、タブもパネルもAPI呼出しも出ない。タブを開くまでAPIは呼ばない。
- 他のタブ（イベント・参加者名簿）とは排他（開くと他のパネルを隠し、他のタブを選ぶとチェックインのパネルを隠す）。矢印キー・Home・End の移動はチェックインのタブを含む。
- パネルの子の並びはmockと同じ：`h2`「QRチェックイン」／`p.tiny.muted`（注記）／`#scan-checkin`「QRリンクを読み取る」／`label.reception-search`／`div.table-wrap > table.checkin-table`／`details.reception-history`。
- 検索欄：`label.reception-search`（見出し「参加登録者を検索（表示名・読み）」＋mockが足す「任意」の表示）＋`#reception-search`（`type=search`・placeholder「例：表示名／よみ」）。検索の正規化はmockと同じ（NFKC・小文字化・空白除去・カタカナ→ひらがな）で、表示名と読みの両方に一致させる。入力のたびに通信せず、取得済みの一覧を絞る。該当なしは「一致する参加登録者がいません」（`colspan=6`）。
- 表の列：表示名／読み｜申込状況｜受付｜直近QR読取り｜受付完了の記録｜操作。
  - 申込状況：演奏者は曲名とパート（詳細の参加者名簿から。名簿にないときは「曲参加あり」）、観覧者は「観覧のみ」。
  - 受付：「未受付」／「チェックイン済み」（取消されていない受付行があるとき）。
  - 直近QR読取り：秒まで日本時間（`YYYY/MM/DD HH:mm:ss`）＋`<small>`で読み取った管理者。ないときは「—」。
  - 受付完了の記録：時刻＋`<small>`「管理者 ／ QR|手動」。**取消済み**（現在の受付がなく、取消された行があるとき）は同じ欄に行を残したまま `<small>取消：時刻 ／ 管理者</small>` を足す（取消済みのメモは出さない）。受付メモ（`note`）は応答にあるときだけ `<small>メモ：…</small>`（担当管理者・全体管理者の応答だけにある。空は出さない。文字として表示し、改行は保つ）。
  - 操作：PR⑦では手動受付ボタンは未接続のため無効だった。**PR⑨で接続**（受付済みの行と編集mode中だけ無効。下の「UI接続（WP19 PR⑨）」）。模擬読取り（`data-scan-user`）は出さない。
- 読取履歴：`details.reception-history`（初期は開く。開閉は再描画後も保持）、見出し「QR読取り履歴（N件）」、列「読取り時刻｜参加者｜読み取った管理者」、新しい順、空は「読取り記録はまだありません」、注記「有効な参加者QRの読取りを記録。受付をキャンセルしても読取り履歴は残ります。」。200件に達したときだけ「新しい順に最大200件を表示しています。」を足す。
- `#scan-checkin` は PR⑦ では未接続のため無効だった。**PR⑧で接続**（編集mode中だけ無効）。パネル先頭の注記は（PR⑨で）「受付の状況とQR読取りの履歴を確認できます。QRリンクの読み取りと受付完了、手動受付ができます。受付の取消は、まだ接続されていません」。「（模擬）」「デモ」の語は付けない。

### 取得・失敗の扱い

- **厳格な検証**：応答のキー・型・列挙・時刻（UTCのミリ秒付き）・件数上限（読取・履歴200、参加者5000）・取消の組（時刻と管理者が両方ある／両方ない）・受付状態と各値の整合・参加者IDの重複なしを確かめ、形式違いの200は失敗として扱う（何も成功表示しない）。
- 401：一覧を捨ててログイン画面へ（共通の `unauthorized`）。403／404：タブとパネルを取り除き、何も表示しない（元のタブへ戻る）。429・500・その他の5xx・通信失敗・形式違いの200：一覧を出さず、「受付の一覧を読み込めませんでした。空とは限りません。通信状態を確認して、もう一度お試しください。」と `#retry-reception-list`「再読み込み」だけを出す（表・履歴・検索欄・「一致する参加登録者がいません」は出さない）。
- すでに表示している一覧の再取得が失敗したとき：最後に取得できた表を残し、「最新の状態に更新できませんでした。表示は最後に取得できた内容です。空や未受付とは限りません。」と再読込みを添える（次の取得が成功すると消える）。
- 取得の契機：タブを開いたとき、およびタブを開いている間の再描画（自動再取得＝WP18。前回から5秒以上あいているときだけ）。タブを開いていない間・編集mode中は、自動では取らない（編集mode中でもタブを開いたときは1回取る）。IP別の受付一覧の上限（120回/分）・ユーザー別（60回/分）に対し、1管理者は自動再取得でも約8回/分以下。

### 自動再取得との関係（WP18と同じ保留条件・間隔）

- 間隔・非表示で停止・表示復帰で即時取得は `authentication.js` の共通のもの（変更なし）。検索欄にフォーカスがあり、操作から**30秒未満**、または**文字の変換中（IME）**は保留する（`SemEventView.editing()` に `ckHold()` を足した）。30秒操作がなく変換中でなければ再取得し、再描画の後に検索語・フォーカス・カーソル位置・選択範囲・絞り込み・開いているタブ・履歴の開閉を戻す。非同期の取得完了では検索欄を作り直さない（変換・入力を壊さない）。
- 検索語・タブの選択・取得結果は**メモリだけ**（`localStorage`／`sessionStorage`／Cookie・URLへ残さない）。ページ再読込み・別の画面へ移る・利用者が変わる・ログアウト・`pagehide` で破棄する（再読込み後はチェックインのタブは選ばれない。既存の「イベント／参加者名簿」の記憶は従来どおり）。

### mockとの意図した差分

- 注記（`p.tiny.muted`）の文言：mockの「カメラ読取りは未実装。リンク貼付または参加者の模擬読取りで操作を確認できます。」を、未接続の範囲を示す文に置き換えた。
- 「（模擬）」「模擬読取り」を出さない。操作欄は無効の「手動受付」だけ（PR⑧〜⑩で接続）。
- 受付列の表記：mockの最終DOMの「完了」ではなく、指示どおり「チェックイン済み」。申込状況：mockの「曲参加あり」を、演奏者の曲名・パートへ。
- mockの末尾の「運営操作の監査（画面デモ）」（`details.operation-audit`）は出さない（製品の監査ログは別の接続済みの画面）。
- 読み込み中・失敗・更新できなかった旨の表示、200件の注記、取消の表示を足した。

### 検査

- `scripts/reception-admin-browser.cjs`（`SEM_FOCUSED_RECEPTION_ADMIN=1 node scripts/product-authentication-browser.cjs`。CIは `acceptance-browser-focused` の専用step・timeout 3分。実測約25〜40秒）。実製品ホスト・合成DB・仮想認証器。検査用の参加者・受付・読取・取消・受付QRの行は合成DBへ直接作る（製品コードにもFixtureにも検査専用の経路を足さない）。確認：一般・別イベントの担当管理者にはタブも呼出しも無い／担当管理者・全体管理者にはある・タブを開くまで呼ばない、列・文言・並び・申込状況・受付・直近読取・受付完了の記録・取消済み・メモ（空は出さない・文字として表示）・読取履歴（件数・新しい順・秒まで日本時間）、検索（全角半角・大小文字・かな／カナ／半角カナ・空白・表示名・該当なし・通信しない）、mockとの文言・DOM・字体・余白・色の一致（390／1440px×明暗）、タブの排他・キーボード、401／403／404／429／500・通信失敗・形式違いの200（8種）の注入と再読込みでの復旧、再取得の失敗で最後の表を残す、自動再取得（保留条件・変換中・30秒後・自然な7.5秒タイマー）で検索入力の文字列・フォーカス・カーソル・絞り込み・履歴の開閉を保持、編集mode中は取らない、画面を離れると破棄、トークンのハッシュ・保護済みトークンがDOM・storage・console・要求・応答に出ない、CSP違反・外部通信なし、受付一覧へGETだけ、demoは製品APIを呼ばない。
- 静的：`scripts/authentication-source-checks.py` のWP19 PR⑦ブロック（接続先はGET1本・書込み系の語を持たない・Web Storage／console／Cookie／リンクを使わない・HTMLを実行しない（`innerHTML` は表と履歴の2か所で値はすべて `esc` 経由）・`canManage` だけ・読取と手動受付は無効・厳格検証・401／403／404の扱い・5秒間隔・WP18と同じ保留・破棄の接続・検索の正規化）、`scripts/browser-ci-checks.py`（node呼び出し18・`RECEPTION_ADMIN` の配置と専用step）。
- 実施範囲：ローカルの実ブラウザー検査（合成データ）。**未実施**：実機・複数端末（別の管理者が同時に受付を操作する場合）・実volume・公開環境・人の受入。QRの読取→受付完了（PR⑧）・手動受付（PR⑨）・取消（PR⑩）は未接続。

### 暫定値・仮判断（要確認）

1. 検索欄の見出しは、mockの最終DOM（`field-help.js` が説明の登録のない欄の「?」を隠し、「任意」を足す）に合わせ、「参加登録者を検索（表示名・読み）」＋「任意」。説明（ヘルプ）は出さない。
2. 申込状況は、演奏者は詳細の参加者名簿の曲名・パート（`曲名 パート / パート`）を出す。名簿に載らない場合は「曲参加あり」。
3. 取消済みの記録は、現在の受付がない人にだけ最新の取消済み1件を出す（再受付済みの人は現在の受付だけ）。取消履歴の全件表示は後続（PR⑩）で見直す。
4. 取得は、タブを開いたとき＋開いている間の再描画（5秒以上あけ）。タブを開いていない管理者は取得しない。
5. 一覧の再取得が失敗したときは古い表を残して案内を添える（空・未受付とは言わない）。最初の取得の失敗は表を出さない。
6. 編集mode中の自動取得は止める（タブを開いたときの1回は許す）。

## UI接続（WP19 PR⑧）：管理者のQR読取り→受付対応の確認→受付完了

**UIだけの変更**（サーバー・保存モデル・migration・`Program.cs`・`wwwroot`・`scripts/cd`・`tests/Sem.Authentication.Fixture` は変更しない）。実装は `ProductUI/event-view.js` の「管理者のQR読取→確認→受付完了」部（`sc*`）と、`ProductUI/authentication.js` の入口（モーダルの送信・閉じる・直接リンクの振り分け）。接続先は PR② の `POST /api/ui/events/{id}/checkin/reads` と PR③ の `POST /api/ui/events/{id}/receptions`（`method:"QR"`）**だけ**で、手動受付・取消・発行は呼ばない。手動受付（PR⑨で接続）・取消（PR⑩）は未接続のまま。

### 流れ

1. 管理者チェックインタブの `#scan-checkin`「QRリンクを読み取る」→ モーダル「受付QRの読取り」（`CheckinToken`。必須・1000字・`autocomplete=off`）。「（模擬）」は付けない。模擬読取り（`[data-scan-user]`）は出さない。
2. 貼付した QR リンク全文（`…/#/checkin?token=<43>`。mockの `?checkin=` も読取時だけ許容）または43文字のトークンを抽出し、形式が違えば**送らずに**案内する。正しければ `POST …/checkin/reads {operationId, token}` を1回送る。
3. 成功（200。応答は厳格に検証）→ モーダル「QR読取り・受付対応の確認」：参加者名（文字として表示）・読み・曲／パート（なければ「観覧のみ」）・「QR読取り：時刻 ／ 管理者」「読取りを記録しました。受付完了とは別の記録です。」・`ReceptionDone`（必須チェック）・`ReceptionNote`（任意・500字）・「受付確認してチェックイン完了」。**読取りだけでは受付完了にならない**。すでにチェックイン済みの参加者は「チェックイン済み：時刻 ／ 管理者。二重登録しません。」と「閉じる」だけを出す。読取りが記録されるたびに受付一覧・読取履歴を取り直す。
4. 完了 → `POST …/receptions {operationId, userId, method:"QR", readId, expectedVersion, identityConfirmed:true, note}`。成功（応答を検証できたときだけ）で、トースト「受付対応を確認してチェックインを登録しました」・モーダルを閉じる・一覧と履歴を再読込み。

### 操作ID（冪等）

`operationId` は入力ごとに `crypto.randomUUID()`（GUID）で作る。**結果不明**（通信失敗・500・その他の5xx・形式違いの200）のときだけ、同じトークン（読取り）・同じメモ（完了）の再送で**同じ値**を再利用する（サーバーが冪等に扱う。二重に記録・登録されない）。内容が変われば新しい値。二重クリックはモーダルの送信中フラグで止め、POSTは1回。送信中は送信・キャンセル・×・Escで閉じない。

### エラー表示（日本語・成功と表示しない）

- 読取り：無効QR（404 `code:"qr"`＝別イベント・期限切れ・再発行済み・未発行。「有効な参加者QRではありません…読取りは記録していません」）／権限なし（403）／流量制限（429）／400／権限を失った・イベントなし（404 codeなし＝「操作できなくなりました」。閉じると画面を更新）／401は再ログイン／結果不明（再送で二重にならないことを案内）。入力欄の内容は残す。
- 受付完了：`alreadyReceived`（受付済み・時刻と管理者）／`versionChanged`／`readMismatch`（別の参加者の読取り・使用済み）／`qrReissued`／`readExpired`（読取りから30分超）／`notParticipant`／`operationId`／403／429／400／404／401／結果不明。競合系（`alreadyReceived`・`versionChanged`・`readMismatch`・`qrReissued`・`readExpired`・`notParticipant`）は「受付は完了していません」と案内し、送信ボタンを「読み取り直す」に変える（入力へ戻る。トークン欄は空）。あわせて一覧を取り直す。403・429・400は同じ確認画面のまま再試行できる（チェックとメモは保持）。

### 秘密の扱い・直接リンク

- トークン・読取IDは**このクロージャのメモリだけ**。DOM属性・URL・console・端末ストレージへ出さない。読取り成功後・モーダルを閉じるとき・画面離脱（`pagehide`・別画面・利用者変更・ログアウト）で捨てる。入力欄の値はプロパティだけ（`value` 属性にしない）。
- 直接リンク `#/checkin?token=…`：**自動では読み取らない**。セッション確認の前に `history.replaceState` でURLを `#/checkin` へ書き換え、tokenを持たずに「受付担当者に提示してください。」だけを表示する（通信なし）。再読込みしても同じ。
- メモ・名前・曲名はすべて `textContent`（HTMLを実行しない）。受付メモは保存以外へ出さない。

### 編集modeとの関係

編集mode中（概要の編集など）は `#scan-checkin` を無効にし、他のモーダル（自分のチェックインQR等）・保存の送信中は開かない。送信中は自動再取得の保留（`SemEventView.editing()`）に含める。

### mockとの意図した差分

- モーダル題「受付QRの読取り（模擬）」→「受付QRの読取り」、「読み取って申込状況を表示」は同じ。確認モーダルの題「受付対応の確認」「QR読取り・受付対応の確認」はmockの `checkin-reception.js` に合わせた。QR読取り・受付済みの文言はmockと同じ。
- mockの「QRが変更されています」等は、サーバーの競合（`qrReissued` など）の日本語の案内に置き換えた。「読み取り直す」を足した。

### 検査

- `scripts/reception-scan-browser.cjs`（`SEM_FOCUSED_RECEPTION_SCAN=1 node scripts/product-authentication-browser.cjs`。CIは `acceptance-browser-focused` の専用step・timeout 3分。実測約10秒・80検査）。実製品ホスト・合成DB・仮想認証器。受付QR（ハッシュだけDBへ）・参加者・競合の再現は合成DBへ直接作る。確認：入口（模擬読取りなし）／形式違いは送らない／無効QR（404 qr）で読取りが記録されない／読取りの403・429・500・形式違いの200・通信失敗と再送の同一 `operationId`／確認モーダル（HTMLを実行しない・観覧のみ・`ReceptionDone`必須・メモ500字）／読取りだけでは受付が増えない／受付完了の失敗（403・429・通信失敗）と再送で1件だけ登録・本文7項目／トースト・一覧の反映／URL全文の貼付・演奏者の曲／二重クリックでPOST1回／受付済みの再読取り／本物のサーバー応答による `alreadyReceived`・`qrReissued`・`versionChanged`・`readExpired`／送信中の無効化／トークンをURL・DOM・DOM属性・storage・consoleに残さない／直接リンク（自動で読み取らない・tokenを消す・再読込み）／権限喪失の404。
- 静的：`scripts/authentication-source-checks.py` のWP19 PR⑧ブロック（送信先は2か所だけ・Web Storage／console／Cookie／`innerHTML` を使わない・直接リンクは通信しない・`operationId`・`identityConfirmed:true`・厳格検証・競合codeの網羅・編集modeの無効・破棄の接続）、`scripts/browser-ci-checks.py`（専用stepの存在とtimeout・focused jobだけ）。PR⑦の検査（`RECEPTION_ADMIN`）は読取ボタンが有効になった点だけ更新した。
- 実施範囲：ローカルの実ブラウザー検査（合成データ）。**未実施**：実機・実カメラ（カメラ読取りは未実装。貼付だけ）・複数端末（別の管理者が同時に受付を操作する場合）・実volume・公開環境・人の受入。手動受付（PR⑨）・取消（PR⑩）は未接続。

### 暫定値・仮判断（要確認）

1. 入力は貼付／手入力だけ（カメラは別途）。リンクのホストは検査しない（トークンの形式と、サーバーの有効判定だけで判断）。
2. 読取りが記録されたあと確認モーダルを閉じても、読取りは残る（受付完了とは別。サーバーの仕様）。読取りから30分を過ぎると受付完了できず、読み取り直す。
3. 受付完了後の一覧は、レスポンスを使わず取り直す（楽観更新しない）。
4. 競合時の「読み取り直す」は、同じ参加者を自動では再読取りしない（管理者がQRを再度貼り付ける）。

## UI接続（WP19 PR⑨）：管理者の手動受付

**UIだけの変更**（サーバー・保存モデル・migration・`Program.cs`・`wwwroot`・`scripts/cd`・`tests/Sem.Authentication.Fixture` は変更しない）。実装は `ProductUI/event-view.js` の「管理者の手動受付」部（`mn*`。`ckFill` が行ごとの `mnButton`、`ckPaint` が `mnBind` を呼ぶ）と、`ProductUI/authentication.js` の入口（モーダルの送信・閉じる・破棄）。接続先は PR③ の `POST /api/ui/events/{id}/receptions`（`method:"Manual"`）**だけ**で、QR読取り・取消・発行は呼ばない。受付の取消はPR⑩（次節）で接続した。

### 流れ

1. 管理者チェックインタブの各行の `[data-manual-checkin]`「手動受付」（値は参加者のID）→ モーダル「手動チェックインの確認」。**受付済みの行は無効**、編集mode中はすべて無効（`title`「編集中は使用できません」）。他のモーダル・保存の送信中は開かない。「（模擬）」は付けない。
2. 表示：参加者名（文字として表示）・読み・曲／パート（演奏者）または「観覧のみ」・「QRを使用しない管理者による手動受付です。本人・申込状況を確認してください。」・`ReceptionDone`（必須チェック）・`ReceptionNote`（任意・500字）・「受付確認してチェックイン完了」。
3. 完了 → `POST …/receptions {operationId, userId, method:"Manual", readId:null, expectedVersion, identityConfirmed:true, note}`（`expectedVersion` は一覧の行の `reception.version`）。応答を厳格に検証できたときだけ、トースト「受付対応を確認してチェックインを登録しました」・モーダルを閉じる・一覧と履歴を再読込み。

### 操作ID（冪等）

`operationId` は利用者・メモの組ごとに `crypto.randomUUID()`（GUID）で作る。**結果不明**（通信失敗・500・その他の5xx・形式違いの200）のときだけ、同じメモでの再送に**同じ値**を再利用する（サーバーが冪等に扱う）。メモが変われば新しい値。二重クリックは送信中フラグで止め、POSTは1回。送信中は送信・キャンセル・入力・×・Escで閉じない。

### エラー表示（日本語・成功と表示しない）

- `alreadyReceived`（受付済み・時刻と管理者。二重には登録しない）／`versionChanged`／`notParticipant`：「受付は完了していません」と案内し、受付対応の確認欄を消して「閉じる」だけにする。あわせて一覧を取り直す（受付済みの行は手動ボタンが無効になり、参加者でなくなった人は一覧から消える）。
- `operationId`（重複）：新しい操作番号で再試行できる。403（権限なし）／429（流量制限）／400：同じ確認画面のまま再試行できる（チェックとメモは保持）。404：「操作できなくなりました」（閉じると画面を更新）。401：再ログイン。
- 結果不明（通信失敗・500・形式違いの200）：登録されたか確認できないことを案内し、「結果を確認して再送する」（同じ操作番号。二重にならない）。一覧も取り直す。
- メモは制御文字・501字以上なら**送らずに**案内する。

### 秘密の扱い

メモは担当管理者の画面内（クロージャのメモリと入力欄）だけ。DOM属性・URL・console・端末ストレージへ出さず、モーダルを閉じると捨てる。メモの表示は従来どおり担当管理者・全体管理者の一覧（`受付完了の記録`）だけ。名前・メモはすべて `textContent`（HTMLを実行しない）。

### 検査

- `scripts/reception-manual-browser.cjs`（`SEM_FOCUSED_RECEPTION_MANUAL=1 node scripts/product-authentication-browser.cjs`。CIは `acceptance-browser-focused` の専用step・timeout 3分。実測約8秒・67検査）。実製品ホスト・合成DB・仮想認証器。参加者・競合の再現は合成DBへ直接作る。確認：入口（受付済みは無効・模擬なし）／モーダルの内容（HTMLを実行しない・`ReceptionDone`必須・メモ500字）／403・429・500・形式違いの200・通信失敗と再送の同一 `operationId`／本文7項目（`method:"Manual"`・`readId:null`）／1件だけ登録・読取りを作らない・トースト・一覧再読込／演奏者の曲表示・二重クリックでPOST1回／メモの長さ・制御文字／`alreadyReceived`・`versionChanged`・`notParticipant`（本物のサーバー応答）／取り直し後の新しい版での登録／送信中の無効化／メモを残さない／編集modeで無効／画面離脱で破棄／権限を失った404／取消・発行・読取りを呼ばない。
- 静的：`scripts/authentication-source-checks.py` のWP19 PR⑨ブロック（送信は1か所・`method:'Manual'`・`readId:null`・Web Storage／console／Cookie／`innerHTML` を使わない・`identityConfirmed:true`・厳格検証・競合codeの網羅・受付済み／編集modeの無効・破棄の接続）、`scripts/browser-ci-checks.py`（専用stepの存在とtimeout・focused jobだけ）。PR⑦の検査（`RECEPTION_ADMIN`）は手動受付ボタンが有効になった点だけ更新した。
- 実施範囲：ローカルの実ブラウザー検査（合成データ）。**未実施**：実機・複数端末（別の管理者が同時に受付を操作する場合）・実volume・公開環境・人の受入。

### 暫定値・仮判断（要確認）

1. 手動受付の確認モーダルは、開いた時点の行の版（`reception.version`）で送る。他の操作で版が変わった場合は `versionChanged` として案内し、一覧を取り直す（自動で再送しない）。
2. 取消済みで現在の受付がない行は、再び手動受付できる（サーバーが新しい行として受け付ける。取消のUIはPR⑩で接続）。

## UI接続（WP19 PR⑩）：管理者の受付取消

**UIだけの変更**（サーバー・保存モデル・migration・`Program.cs`・`wwwroot`・`scripts/cd`・`tests/Sem.Authentication.Fixture` は変更しない）。実装は `ProductUI/event-view.js` の「管理者の受付取消」部（`cn*`。`ckFill` が行ごとの `cnButton`、`ckPaint` が `cnBind` を呼ぶ）と、`ProductUI/authentication.js` の入口（モーダルの送信・閉じる・破棄）。固定mockは変更できないため、「受付を取消」ボタンは製品JSが `.reception-actions` へ動的に足す。接続先は PR④ の `POST /api/ui/events/{id}/receptions/cancel` **だけ**で、受付完了・読取り・発行は呼ばない（取消後の再受付はPR⑨の手動受付の経路）。**これでWP19のUI分（PR⑥〜⑩）は完了。**

### 流れ

1. 管理者チェックインタブの**受付済みの行**の `.reception-actions` に `[data-cancel-reception]`「受付を取消」（値は参加者のID）を出す。未受付・取消済みの行には出さない。編集mode中は無効（`title`「編集中は使用できません」）。他のモーダル・保存の送信中は開かない。「（模擬）」は付けない。
2. 既存の `#dialog` に確認モーダル「受付の取消の確認」：参加者名（文字として表示）・読み・受付の時刻／管理者／方法・「この受付を取消します。取消すると未受付に戻り、あらためて受付できます。受付の記録とQR読取りの履歴は消えず、取消済みとして残ります。」・「受付を取消す」。**理由などの入力欄は無い**（理由は保存しない）。
3. 取消 → `POST …/receptions/cancel {operationId, receptionId, expectedVersion}`（3項目だけ。`receptionId`・`expectedVersion` は一覧の行の `reception.receptionId`・`reception.version`）。応答（`operationId`・`receptionId`・`status`・`version`）を厳格に検証できたときだけ、トースト・モーダルを閉じる・一覧と履歴を再読込み。`status:"cancelled"` は「受付を取消しました」、`status:"already"`（別の管理者が先に取消済み。何も書かない）は中立に「すでに取消されています（変更はありません）」。
4. 取消後：行は「未受付」に戻り、「受付完了の記録」欄に取消の記録（`<small>取消：時刻 ／ 管理者</small>`。PR⑦の表示）が出る。取消ボタンは消え、**手動受付が再び有効**になる。手動受付（PR⑨）は新しい受付行として登録され、取消済みの行も残る。再受付後は取消ボタンが再び出る。

### 操作ID（冪等）

`operationId` は確認モーダルを開くたびに `crypto.randomUUID()`（GUID）で作る。同じモーダルでの再送（403・429・500・形式違いの200・通信失敗のあと）は**同じ値**を使い、サーバーが冪等に扱う。モーダルを閉じて開き直せば新しい値。二重クリックは送信中フラグで止め、POSTは1回。送信中は送信・キャンセル・×・Escで閉じない。

### エラー表示（日本語・成功と表示しない）

- `receptionChanged`（受付が他の操作で変わった）／`versionChanged`（版違い）：「取消は実行していません」と案内し、「閉じる」だけにする。あわせて一覧を取り直す。`operationId`（重複）：新しい操作番号で再試行できる。
- 403（権限なし）／429（流量制限）／400：同じ確認画面のまま再試行できる（「取消は完了していません」）。404：「操作できなくなりました」（閉じると画面を更新）。401：再ログイン。
- 結果不明（通信失敗・500・形式違いの200）：取消されたか確認できないことを案内し、「結果を確認して再送する」（同じ操作番号。二重には取消されない）。一覧も取り直す。

### 秘密の扱い

操作IDと受付IDはクロージャのメモリだけ（DOM属性・URL・console・端末ストレージへ出さない）。取消では氏名・メモを新たに送らない。

### 検査

- `scripts/reception-cancel-browser.cjs`（`SEM_FOCUSED_RECEPTION_CANCEL=1 node scripts/product-authentication-browser.cjs`。CIは `acceptance-browser-focused` の専用step・timeout 3分。実測約7〜18秒・67検査）。実製品ホスト・合成DB・仮想認証器。受付行・競合の再現は合成DBへ直接作る。確認：入口（受付済みの行だけ・`.reception-actions` 内・取消済みの記録・模擬なし）／モーダルの内容（HTMLを実行しない・入力欄なし・閉じるだけなら送らない）／403・429・500・形式違いの200・通信失敗と再送の同一 `operationId`／本文3項目・取消は1件だけで行・QR読取りは残る・トースト・一覧再読込／**取消後の手動の再受付**（新しい行・版・取消ボタンの復帰・再度の取消）／二重クリックでPOST1回／`already`・`versionChanged`（本物のサーバー応答）・`receptionChanged`（応答の差し替え）／送信中は閉じない／操作IDを残さない／編集mode中は無効／画面離脱で破棄／権限喪失の404。
- 静的：`scripts/authentication-source-checks.py` のWP19 PR⑩ブロック（送信は1か所・`receptions/cancel`・Web Storage／console／`innerHTML` を使わない・理由／メモの入力を持たない・厳格検証・競合codeの網羅・未受付／編集modeの無効・破棄の接続）、`scripts/browser-ci-checks.py`（専用stepの存在とtimeout・focused jobだけ）。PR⑦の検査（`RECEPTION_ADMIN`）は取消ボタンが加わった点だけ更新した。
- 実施範囲：ローカルの実ブラウザー検査（合成データ）。**未実施**：実機・複数端末（別の管理者が同時に取消す場合）・実volume・公開環境・人の受入。`receptionChanged` は本物の再現が難しいため応答の差し替えで確認した。

### 暫定値・仮判断（要確認）

1. 取消の確認モーダルは、開いた時点の行の版で送る。版違い・受付の変更は案内して一覧を取り直す（自動で再送しない）。
2. 取消済みの再取消（`already`）はエラーにせず中立のトーストで知らせる。
3. 取消の理由は入力・保存しない（PR④の仕様どおり）。

## UI統合（T55 PR55-2）：「チェックイン」タブを「参加者」タブへ統合

設計は [EVENT-TABS-MERGE-DESIGN](EVENT-TABS-MERGE-DESIGN.ja.md) の3。**UIだけの変更**（サーバー・保存モデル・migration・`wwwroot`のmockは変えない）。

- 管理者の「チェックイン」タブ（`data-ops-tab="checkin"`）は廃止した。タブ名「名簿」を「**参加者**」へ改め、`data-event-tab="roster"`・`.roster-panel`・`sem-event-tabs-v1` は不変。
- 全体管理者・担当管理者（`canManage`）だけ、名簿のパネルへ受付の部分を足し、パネルに `data-participants-reception` を付ける：表の上に `#scan-checkin`（QRリンクを読み取る）と `#reception-search`、表（`table.roster-table` を7列：表示名・参加種類・参加する曲と演奏パート・受付・直近QR読取り・受付完了の記録・操作）、表の下に `details.reception-history`。一般参加者は従来どおり3列で、受付のAPIも呼ばない。
- 行の元は詳細の参加者。受付一覧（`GET /api/ui/events/{id}/receptions`）を `userId` で突き合わせる。受付一覧にだけ居る人も行に出す。取得前は受付の列を「読み込み中」、失敗は「取得できませんでした」とし、**「未受付」とは出さない**。
- 受付一覧は、「参加者」タブが選ばれたとき（クリックと、再読込みでの選択の復元）と、選ばれている間の再描画（5秒以上あけ・編集modeでは取らない）に取得する。他のタブを選ぶと取らない。
- 権限喪失（403／404）：タブは残し、受付の部分（列・読取ボタン・検索・履歴・`data-participants-reception`）を取り除いて一般の名簿表示に戻す。401は再ログイン。
- 受付の書込み（QR読取り・手動受付・受付の取消）の契機・API・モーダルは変えない（フック `#scan-checkin`・`[data-manual-checkin]`・`[data-cancel-reception]` も同名）。
- 検査：`reception-admin／manual／scan／cancel-browser.cjs`・`progress-participant／admin-browser.cjs` を新UIへ合わせた（mockのチェックインタブとの寸法比較は、狭幅・明暗の検査へ置き換え。U01の方針変更）。`authentication-source-checks.py` の ck 節の個数・区切りを更新。

## サーバー・保存（PR⑪）：チェックイン項目と本人の確認

「チェックイン項目」は、受付時に参加者へ示す**確認・対応事項**の一覧。画面（イベントページのチェックインタブ・イベント管理・サービス管理のイベントのプリセット設定）は、タブの枠・メニューの最初のPRのマージ後に載せる（このPRは**サーバーと保存だけ**。固定mockは変更しない）。

### 保存（migration `AddCheckinItems`。表の追加だけ。区分は manual）

- `EventCheckinItems`：イベントごとの項目（`Id`・`EventId`・`Text` 1〜200字・`SortOrder`）。保存は全件置換で、載せなかった既存項目は削除する。
- `CheckinItemPresets`：新規イベントへ複写する既定の項目。イベント作成（`EventCreationService`）と同じトランザクションで複写し、作成後の変更は作成済みのイベントへ及ばない。サービス設定のバックアップ・復元の対象（古い保管に表が無いときは今の項目を変えない）。
- `EventCheckinConfirmations`：参加者本人の確認（(イベント, 利用者)ごと1行）。確認した時点の項目の内容版（`ItemsHash`）を持つ。受付の表（`EventReceptions`）には依存しない。
- イベント単位のスナップショット・ロールバックの対象は `EventCheckinItems`（確認は当日の事実として対象外）。アカウント削除の本人行の整理に `EventCheckinConfirmations` を含める。

### API（実認証モードだけ。`MapSemCheckinItems`）

| 経路 | 権限 | 内容 |
|---|---|---|
| `GET／POST /api/ui/events/{id}/checkin-items` | 担当管理者・全体管理者（非担当・不明は同じ404） | 項目の取得・全件置換の保存。`{expectedVersion, items:[{id|null, text}]}`。内容版（ID・文言・並び順のSHA-256）の不一致は409（`itemVersion`）、不明なIDは400（`itemId`）。最大30件。監査は件数だけ（文言は書かない） |
| `GET／POST /api/ui/checkin-item-presets` | 全体管理者だけ（それ以外は403） | 既定値の取得・保存。形はイベントと同じ |
| `GET／POST /api/ui/events/{id}/checkin-confirmation` | そのイベントの現在の参加者本人 | 項目と本人の状態（`requested`＝管理者が読取済み、`received`、`confirmed`）。POST `{itemsHash}` で確認を記録。管理者の読取の前は409（`notRequested`）、項目が変わっていれば409（`itemsChanged`）、項目0件は409（`noItems`）。確認済みの再送は何も書かない |
| `GET /api/ui/events/{id}/checkin-confirmations` | 担当管理者・全体管理者 | 項目と、確認の一覧（ユーザーID・時刻・`current`＝今の項目に対する確認か）。名前・メールは含めない。管理者の画面で「まだ確認していない」を示す材料 |

### 方針（コーディネーター判断。りょうすけへは結果と一緒に伝える）

- **受付は確認で止めない**：管理者は参加者が未確認でも受付を完了できる（`ReceptionCompleteService` は確認を参照しない）。未確認は管理者の画面で分かるようにする（UI接続時）。
- あとから「確認が済むまで待たせる」へ変えるときは、受付完了が `CheckinItemService.ConfirmedAsync` を呼ぶだけでよい（項目0件は確認済み扱い）。
- 管理者が項目を変えると、既存の確認は無効（`current=false`）になり、再確認を促す。

### 検査

`tests/Sem.Reception.Checks/CheckinItemChecks.cs`（権限・入力検査・競合・既定値の複写・本人の確認・受付を止めない）、`tests/Sem.Storage.Checks`（直前migrationからの更新）、`tests/Sem.Hosting.Checks`（スナップショット・サービス設定の復元）。ローカルの合成データだけの検査で、CI・実機は未実施。

### 画面（プリセット）

サービス管理の「イベントのプリセット設定 → チェックイン項目」（`#/admin/presets?f=checkin`）に `checkin-item-view.js` を接続した。項目は最初から編集でき、保存・取り消しは変更時だけ表示する。保存は `{expectedVersion, items}`、他の人が先に保存していれば409で「最新を読み込む」を出す。集中ブラウザー検査は `scripts/service-settings-browser.cjs` の `checkinPresetSection`（合成DB・ローカルのみ。実機・公開は未確認）。イベント管理の編集とチェックインタブは、イベントタブの枠のマージ後に別途接続する。

### 画面（チェックインタブ・イベント管理）

`checkin-item-view.js` が、イベント詳細の描画のたびに `event-view.js`（`ciMount`）から呼ばれて次を描く。
- **参加者（チェックインタブの `#checkin-self`）**：管理者がQRを読み取るか受付が済んだあとだけ「確認・対応事項」の一覧と「確認しました」を出す。確認すると項目のハッシュだけを送って記録し、確認済みを表示する。項目が変わると確認ボタンが戻る。
- **管理者（`.checkin-panel`）**：確認事項と、QRを読み取った参加者ごとの「確認済み／未確認」を出す。未確認でも受付は完了できる（「確認が済むまで待たせる」へ変えるときは受付完了側で `ConfirmedAsync` を呼ぶ）。
- **イベント管理タブ**：項目の編集（最初から編集可・保存ボタンは変更時だけ・版が合わないときは「最新を読み込む」）。
- 受付対応のモーダルにある固定の「受付対応の確認」チェックは、この接続では変えていない。
- 検査：`scripts/checkin-items-browser.cjs`（`SEM_FOCUSED_CHECKIN_ITEMS=1`、合成DB・ローカルのみ。実機・実カメラ・複数端末・公開は未確認）。

## 受付の確認モーダルに出す確認・対応事項（T129の残り）

- 管理者のQR読取りの確認モーダルと手動受付のモーダルに、イベントの確認・対応事項と「参加者の確認：確認済み／まだ確認していません」を出す（`SemCheckinItemView.modalBlock`。モーダルを開くたびに `checkin-items` と `checkin-confirmations` を読む。8秒以内は再読込しない）。
- 参加者が未確認でも受付は完了できる。既存の確認チェックボックス（`#reception-done`）は変えない。
- API・migrationの追加はない。確認はローカルの合成ホストのみ。実機・公開環境・人の受入は未確認。

## 履歴の続き（ページング）と受付完了・取消の履歴（F09）

- 管理者向け一覧（`GET /api/ui/events/{id}/receptions`）の `reads`／`history` は、これまでどおり新しい順の先頭200件。続きがあるときだけ、新しいキー `readsNext`／`historyNext`（次ページの起点。無ければ `null`）を返す。
- 続きは `GET /api/ui/events/{id}/reception-log?kind=reads|history&cursor=<起点>`（管理者・担当管理者だけ。非担当・不明は同じ本文の404。クエリは `kind` と `cursor` だけで、ほかは400）。1回200件、新しい順。応答は `{reads|history: […], next}`（`next` が `null` なら末尾）。起点は「受付時刻|行番号」で、同じ時刻の行も重複・欠けなく続く。読取専用で、migrationは不要。
- 画面（チェックインタブ）は「QR読取り履歴」の下に「受付完了・取消の履歴」（受付完了・参加者・方法・受付した管理者・取消）を足し、続きがあるときだけ「さらに読み込む」を出す。見出しは続きがある間「200件まで」、全件になると「N件」。一覧を取り直して先頭が変わったら、取り寄せた続きは捨てる（重複・ずれを避けるため）。
- 検査：`tests/Sem.Reception.Checks`（続きの重複・欠けなし、不正な起点・クエリは400、401・同一の404）、`scripts/reception-admin-browser.cjs`（250件超の合成履歴で、ボタンの出入り・件数・取消の表示）。実機・複数端末・公開環境は未確認。

## カメラで受付QRを読む（F09）

- 管理者のQR読取りモーダル（入力の画面）に「カメラで読み取る」を置く。押したときだけ `camera-scan.js` と、読取りライブラリ jsQR（`/assets/jsqr.js`、同一オリジンに同梱。版・ライセンス・確認値は `docs/third-party/jsQR.ja.md`）を読み込む。外部へは通信しない。
- 読み取れたリンク／トークンは入力欄へ入れるだけで、自動では送らない（管理者が内容を確かめて「読み取って申込状況を表示」を押す。読取りだけでは受付完了にならない）。貼付と手入力は残す。
- 映像は端末内のvideo要素に映すだけで、保存も送信もしない。読み取れたとき、確認の画面へ進むとき、モーダルを閉じるとき、「カメラを止める」を押したときにトラックを止める。
- カメラが使えない（許可されない・見つからない・他アプリが使用中・HTTPSでない・部品を読めない）ときは、理由の文を出して貼付・手入力へ案内する。操作は続けられる。
- CSPは変更なし（`script-src 'self'`）。Permissions-Policyは付けていない（カメラは同一オリジンで許可される既定）。migration・API追加なし。
- 検査：`scripts/reception-scan-browser.cjs`（`SEM_FOCUSED_RECEPTION_SCAN=1`）。カメラの映像は、合成のQRを描いたcanvasのストリームで模擬している。**未確認**：実機の実カメラ・端末ごとの許可の挙動・照明やピントでの読み取りやすさ（実機検証の依頼V37で確認する）・公開環境・人の受入。

## 参加者のタブでQRを直接見せる（QRQ22）

- 参加者（演奏者・観覧者）がチェックインのタブを開くと、発行済みで表示できる自分の受付QRの画像を、モーダルを開かずに見せる（既存の `GET …/checkin-qr` の応答だけを使い、通信は増やさない）。受付担当者にQRを見せる場面で素早く出せる。
- 未発行・期限切れ・表示できないときは画像を出さず、従来どおり「自分のチェックインQR」ボタンのモーダルから発行・再発行する（閲覧だけで発行はしない）。受付リンクの文字列は、モーダルを開いたときだけ出す。
- 画像は端末内のメモリ（`data:` のSVG）だけで持ち、保存しない。ログアウト・別イベントへの移動・pagehideで破棄する。画面を他の人に見られるとQRも見えるため、注意書きを添える。
- 検査：`scripts/reception-qr-browser.cjs`（`SEM_FOCUSED_RECEPTION_QR=1`）。実機は未確認。


## 受付コード（8桁）を足す（QRQ23）

QRが読み取れないとき、管理者が8桁の数字で受付できるようにする（りょうすけの回答：QRQ23＝B）。migration `AddCheckinShortCode`（`EventParticipantQrs.ShortCodeHash`）を伴う。

- **参加者**：チェックインタブのQRの下と、QRの確認モーダルに「受付コード 1234 5678」を出す。コードは本人の `GET／POST checkin-qr` の応答にだけ出る（`code`。QRと同じ寿命）。導入前に発行したQRはコードなし（`code: null`）で、モーダルに「受付コードは、QRを再発行すると使えます。」と出す。
- **管理者**：QR読取りモーダルの入力欄に、リンク・43文字のトークン・8桁のコードのどれでも入れられる（全角数字・空白・ハイフンは画面で整える）。コードは `POST …/checkin-read` へ `{operationId, code}` で送る（`token` とは同時に送れない）。読取りの記録・受付状態は、QRでの読取りと同じ。
- **当てずっぽうへの対策**：①コードは受付担当の管理者だけが入力でき、担当でない管理者・参加者は区別のない404。②コードはトークンからHMACで導くので、コードだけでは本人のQRは作れない。③無効なコードは管理者ごと（既定20回／10分）に加え、イベント全体でも数える（管理者別の3倍）。超えると429で、有効なコードの読取りは止めない。④再発行で旧コードは使えない。⑤DBにはハッシュだけを置き、イベントごとに一意。
- 動作の確認：`tests/Sem.Reception.Checks/CheckinCodeChecks.cs`、`reception-qr-browser.cjs`、`reception-scan-browser.cjs`。実機（コードを手入力する受付）はV37の確認項目に足す。
