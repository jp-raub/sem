# 端末別テスト通知と全端末管理の設計書（T40・QPUSH＝C）

対象：T40「端末別テスト通知と全端末管理（QPUSH＝C）」。台帳の記述は「設計書から着手。実Pushの確認はユーザー作業」。

この文書は設計だけを扱う。コード・migration・検査・固定mock（`wwwroot/`）は変更していない。

- 土台：`origin/main` の `29931e9`（2026-12-17 時点）。
- 「事実」は読んだファイルと行番号を示す。「推測」「提案」「判断」は、そうと書く。
- ブラウザー検査（`scripts/*.cjs`）はこの環境では実行していない（CIでだけ動く）。検査への影響は、コードを読んで判断したもので、実行して確かめたものではない。
- 関連する未マージの設計：アカウント画面の組み替え（`docs/ui/ACCOUNT-SCREENS-DESIGN.ja.md`、PR #439・ブランチ `claude/account-screens-design`。Q55〜Q62）。本書はその設計の「この端末の通知」区画と両立するように作る（7章）。

---

## 1. 根拠にした資料

| 資料 | 読めたか | 使った内容 |
|---|---|---|
| Notion「要件・整合性・テスト観点」 | 読めた | **F11 最終項**「段階承認を維持：現在ブラウザーの状態・明示登録／再紐付け・解除が先行範囲。endpointだけの移管不可、鍵の所有証明とuser／stamp／session境界を確認する。端末別テスト・複数購読の原要件は削除しないが、テストボタン、全端末一覧／遠隔削除は後続範囲で、現在段階へ勝手に追加しない」、F11「配信予約・端末別試行を永続化し…失効購読整理…」、F11「明示操作だけで許可を要求し、非対応・拒否でも通常利用を妨げない」、F13「本人の通知許可管理（端末のPush許可）をマイアカウントへ統合」、D03「不明な過去の…を推測生成しない」、D04「通常ログへ…購読情報を出さない」、N01「購読情報をログ／公開DTO／監査へ露出させない」、N04「受理を受信・閲覧保証としない」、T05「配信受理と物理端末到達を別に確認する」、O03「Pushテスト／全端末遠隔管理：原要件と現ブラウザー段階承認を区別…遠隔操作は後続設計」 |
| Notion 台帳「Push範囲整理｜端末別テスト・複数購読と全端末管理の後続段階を確定する」 | 読めた | 元要件（アーカイブ「要求整理」）は「端末ごとの登録・解除・テスト通知と、1ユーザーの複数端末購読」。「全端末管理と複数購読の保存は同じではない」。「現在端末限定テストの宛先固定・再認証／所有証明・送信頻度・結果表示、全端末一覧に表示できる情報と削除単位を設計上分離する」。旧方式の test-push はアカウント全体へ送っていたため「現在端末だけへのテストと表示してはいけない」 |
| Notion 台帳「PUSH-001｜現在ブラウザー限定の通知管理を承認」 | 読めた | 承認内容：現在ブラウザーから段階統合し、全端末一覧／遠隔削除は別段階。テスト通知ボタンは追加しない。理由「推測の端末名や誤削除を避ける」 |
| ダッシュボードのタスクデータ（T09・T40・T67） | 読めた | T09「Push登録・開始通知設定」完了（Push実到達は V7・2026-12-13 で確認済み）。T40「端末別テスト通知と全端末管理（QPUSH＝C）」案から・P3・規模大・触る所「通知・保存」。T67「Push推奨の案内」完了・実機確認 V11 は未実施 |
| **QPUSH の問いの本文と選択肢 A〜C** | **読めなかった** | ダッシュボードの質問一覧は Q01〜Q08 に振り直された際に QPUSH を含まず（回答済みとして外れている）、Notion の検索でも見つからなかった。過去のダッシュボードのタスク行の題「Push：端末別テスト通知と全端末管理まで実装（QPUSH＝C）。範囲の設計書から着手」を根拠に、**C＝「端末別テスト通知と全端末管理（一覧・遠隔解除）まで実装する」**と解釈する（推測。A・B はそれより狭い範囲だったと見られるが、本文は確認できていない）。この解釈で F11 最終項の「後続範囲」を今回の範囲に入れる |
| `docs/ui/ACCOUNT-SCREENS-DESIGN.ja.md`（PR #439） | 読めた | 4.3節：端末の区画は `SemNotificationView.renderDevice(root,{actorId,unauthorized})` を足して公開し、中で既存の `bindPush` を呼ぶ。許可要求・登録は `notification-view.js` の `enable()` だけ。新しいJSファイルは作らない。5.1節：T40 は「今後マイアカウントの端末の区画の下に足すのが自然（推測）。本書では作らない」。Q55〜Q62 を使用済み |

**要件の更新が要る（事実）**：F11 最終項・O03 は「テストボタン、全端末一覧／遠隔削除は後続範囲で、現在段階へ勝手に追加しない」と書いている。QPUSH＝C の回答で範囲に入ったので、実装に入る前に要件の正本の F11・O03 を「QPUSH＝C で採用。範囲は本書」と書き換える必要がある（親の作業。本書は Notion を変更していない）。

---

## 2. 結論（先に要点）

1. **migration は要らない（推奨）。** 既存の `PushDevices` 表と `Audits` 表だけで作れる。登録日時は監査の `PushDeviceRegistered`／`PushDeviceRebound` の時刻から引き、無ければ「不明」と出す（D03）。
2. **全端末管理**＝本人の購読の一覧（GET）・1件ずつの解除・ほかの端末の一括解除（POST）。見えるのは本人の行だけ。管理者にも他人の端末一覧は出さない。
3. **端末別テスト通知**＝一覧の各端末に「テスト通知を送る」。送信はリクエストの中で直接 `IPushSender` を呼び、結果（受理／失効で削除／失敗／再試行可／未設定）をその場で返す。予約・配信の表は使わないので、他の通知の重複抑止・回数・保持日数に影響しない。
4. **通知の文言は今と同じ「SEMからの通知があります」になる**（事実：Pushは payload なしで、Service Worker が固定文を出す）。テストかどうかを端末側で区別させるには payload の暗号化（RFC 8291）が要る。今回は入れない案を推奨（Q63）。
5. 実際に端末へ届くか・Pushサービスが 404／410 を返すかは**実機でしか確かめられない**（利用者の作業。6章の V12 案）。CI は偽の送信器で、API・認可・冪等・流量・失効時の削除・画面の呼び出し回数までを確かめる。
6. PR は4本（サーバー2本→画面2本）。画面の2本は T62（マイアカウント）の PR-1〜PR-3 の後に、マイアカウントの「この端末の通知」区画の下へ足す（7章）。

---

## 3. 現行実装の事実

### 3.1 保存（`PushDevices`）

- モデル：`src/Sem.Storage/Models/Runtime/Models.cs:18` の `PushDevice` は `Id`・`UserId`・`Endpoint`・`P256dh`・`Auth`・`SecurityStamp`・`SessionHash` だけ。**登録日時・端末名・User-Agent の列は無い。**
- 索引：`src/Sem.Storage/Data/ApplicationDbContext.cs:670` の `Endpoint` の一意索引だけ。
- 鍵は目的別 Data Protection（`Sem.Push.Subscription.v1`）で暗号化、endpoint は平文（`src/Sem.Web/Runtime/PushDeviceService.cs:15-31`）。
- 1行＝1利用者×1ログインセッションのブラウザー：登録時に同じ（UserId, SessionHash）の別行を削除する（`PushDeviceService.cs:130-132`）。1利用者20行まで（`DeviceLimit = 20`、`:31`。超過時は失効行を先に消し、なお超過なら409 `limit`。`:136-144`）。
- 複数端末の購読は既に保存できる（別セッションの行は残る）。ログアウトは現セッションの行だけを消す（`src/Sem.Authentication/ApplicationLoginEndpoints.cs:201`）。認証復旧は本人の全行を消す（`src/Sem.Authentication/PasskeyRecoveryService.cs:285`、`PasskeyRecoveryCompletionService.cs:167`）。
- 監査：登録 `PushDeviceRegistered`・再紐付け `PushDeviceRebound`・解除 `PushDeviceUnregistered`・切り離し `PushDeviceReleased`（`PushDeviceService.cs:29-30`）。`ActorId`＝利用者、`EntityId`＝端末Id、`At`＝Unix秒。endpoint・鍵・SessionHash は書かない（`:153-157`）。監査は保持日数の削除対象外（`src/Sem.Web/Runtime/Delivery/NotificationWorker.Retention.cs:12`）。
- `Audits` に `ActorId`・`EntityId`・`Action` の索引は無い（`ApplicationDbContext.cs` で `Audit` の `HasIndex` は見当たらない。322-323行は `Detail` の長さだけ）。

### 3.2 API（`src/Sem.Web/Runtime/PushEndpoints.cs`）

- 実認証モードだけ（`MapSemEventCreation` の中の `MapSemPush`）。`GET /api/ui/push/config`・`POST /api/ui/push/current/status`・`POST /api/ui/push/current`・`POST …/current/unregister`・`POST …/current/release`・`GET /push-worker`（9-17行、32-70行）。
- 順序：クエリ → 境界（4KiB・Origin・CSRF）→ セッション → ユーザー別の流量 → 入力検査 → 書込み（16行、100-123行）。
- 解除・release の成功は常に同じ `{state:"unbound"}`（存在を区別させない。153-170行）。
- ユーザー別の流量は `AccountPasskeyUserLimiter.TryEnter("push-"+kind+":"+UserId, …, limit, o.Window)`（74-78行）。上限は `EventAdminOptions`：登録10・状態30・解除30・release30回／分（`src/Sem.Web/Runtime/EventCreationEndpoints.cs:64-70`、窓は1分 `:109`）。
- **事実（流量の注意）**：`AccountPasskeyUserLimiter`（`src/Sem.Authentication/AccountPasskeyThrottle.cs:37-58`）は1つの辞書を全呼び出しで共有し、掃除は**呼び出し側が渡した窓**で行う。1時間の窓のキーを同じインスタンスに入れると、1分の窓で呼ぶ他の操作の掃除で消える。長い窓には別インスタンスが要る（メール設定のテスト送信は別の `limiter.Sends` を使う。`src/Sem.Authentication/MailSettingsEndpoints.cs:311`、上限 `MailSettingsOptions.cs:17-20`）。
- いまは**本人の他端末を一覧・解除するAPIは無い**。解除は「現セッションに紐付く行」だけ（`PushDeviceService.cs:163-177`）。

### 3.3 送信（`src/Sem.Web/Runtime/Delivery/`）

- `IPushSender.SendAsync(PushTarget, ct)` → `Accepted`／`NotConfigured`／`Transient`／`Permanent`／`Gone`（`IPushSender.cs:4-16`）。`PushTarget.ToString()` は内容を出さない（`:24-36`）。
- `HttpPushSender`：VAPID（ES256 JWT）・**payload なし（空本文のPOST）**・`TTL`・`Urgency`。リダイレクト不追従・プロキシ不使用・タイムアウト10秒（接続5秒）。endpoint は送信直前に登録時と同じ規則で再検証し、接続先IPも内部アドレスを拒否（SSRF対策）。応答本文は読まない（`HttpPushSender.cs:1-48`、`:100-118`）。分類は 2xx＝Accepted、404／410＝Gone、408／429／5xx＝Transient、他＝Permanent（`:120-127`）。
- VAPID鍵が無い／読めないときは `DisabledPushSender` か `NotConfigured`（成功にしない。`IPushSender.cs:44-49`、`PushDeliveryServiceCollectionExtensions.cs`）。DIは実認証モードだけ。
- ワーカー（`NotificationWorker.cs`）：配信表の claim／lease、送信直前の再確認（利用者の有効性・端末の束縛の指紋・SecurityStamp・セッション失効・可視性。`:140-174`）。**Gone は配信を Failed にし、同じトランザクションで端末行を Id と endpoint の一致で削除し、監査 `PushDeviceGone` を残す**（`:182-202`。開催・準備の配信も同じ。`NotificationWorker.Scheduled.cs:139-140`）。Permanent は端末を消さない。
- Service Worker（`src/Sem.Web/ProductUI/push-worker.js:5-7`）：`push` を受けたら固定文「SEMからの通知があります」を `tag:'sem-push'` で表示する。payload は解釈しない。**同じ tag なので、表示中の通知は新しい通知で置き換わる。**

### 3.4 画面（`src/Sem.Web/ProductUI/notification-view.js`）

- 端末のPushの区画 `#push-device`（`render`。297-299行）：許可状態・「このブラウザーの購読・本人への紐付け」・`#enable-push`／`#disable-push`。購読まわりの値は関数内の変数だけで、DOM・Web Storage・console へ出さない（12行）。
- 許可要求・SW登録・購読の生成は `enable()` の中だけ（100行〜）。状態の読取は画面に入った時と操作の直後だけ（91行 `enter`、75行 `readState`）。7.5秒の自動再取得では呼ばない。
- 「テストボタン・模擬の拒否ボタン・模擬状態は置かない」（`docs/ui/PUSH-DEVICE-CONNECTION.ja.md:177`）。

### 3.5 今の検査で、この機能が当たるもの（事実）

| 検査 | 行 | 内容 | 本書での扱い |
|---|---|---|---|
| `scripts/authentication-source-checks.py` | 1788 | `PushEndpoints.cs` の `MapPost(` が4、`RequireRateLimiting` が5 | 新しいAPIは**別ファイル**に置けば壊れない（推奨） |
|  | 1798 | `PushDeviceService.cs` の `db.PushDevices.Remove(` が3、`new Audit {` が3、`ExecuteDelete` 無し | PR-1 で数を更新する |
|  | 1822 | `Sem.Web` で `PushDevices` を書くのは `PushDeviceService.cs` だけ | そのまま守る（解除・Gone の削除もこのサービスに置く） |
|  | 1823 | `PushDeviceService` を使うのは `EventCreationEndpoints.cs`・`PushEndpoints.cs` だけ | PR-1・PR-2 で新ファイルを許可一覧に足す |
|  | 1895 | `notification-view.js` が呼ぶ `/api/ui/push/…` の集合が5本ちょうど | PR-3・PR-4 で集合を広げる |
|  | 1901 | `notification-view.js` に `test-push`・`テスト通知`・`new Notification(`・`showNotification` が無い | PR-4 で「`テスト通知` の語」だけ外す。mockの `#test-push`・ローカル通知の禁止は残す |
|  | 1890-1891 | `autoTick` に `SemNotificationView` と小文字の `push` を書かない | 一覧の読取を自動再取得に入れない（守る） |
| `scripts/push-browser.cjs`（`SEM_FOCUSED_PUSH`） | 133 | `#test-push,#deny-push,#mock-push-state` が0、画面に「テスト通知」の文字が無い | PR-4 で「テスト通知」の文字の条件だけ外す |
| `scripts/notification-browser.cjs` | 25 | 同じく `#test-push` 等が0 | id を `#test-push` にしなければ壊れない |
| `scripts/menu-browser.cjs` | 33 | 未接続の経路で呼んでよいAPIは `/api/ui/push/config`・`/current/status` ほか | 一覧APIを未接続経路・Push推奨の案内で呼ばなければ壊れない |

---

## 4. 設計

### 4.1 範囲

| 機能 | 内容 | 今回 |
|---|---|---|
| 全端末の一覧 | 本人の購読（`PushDevices` の本人の行）を一覧する | 入れる |
| 個別解除（遠隔） | 一覧の1件を解除する。別の端末の行も消せる | 入れる |
| 一括解除 | ほかの端末をすべて解除する（範囲は Q65） | 入れる |
| 端末別テスト通知 | 一覧の1件へ、1回だけPushを送る | 入れる |
| アカウント全体へのテスト | 全端末へ一斉に送る | **入れない**（旧 test-push の誤表示の再発を避ける。台帳「Push範囲整理」） |
| 他人の端末の一覧・解除（管理者） | — | **入れない**（本人の端末情報は本人だけのもの） |
| 端末名（利用者が付ける名前・UAから推測した名前） | — | 入れない案を推奨（Q66） |
| 通知の本文を「テスト」と表示する | payload暗号化（RFC 8291） | 入れない案を推奨（Q63） |

### 4.2 一覧のAPI

`GET /api/ui/push/devices`

- 通常セッション必須（未認証・失効401、用途限定403）。`Cache-Control: no-store`。クエリ・本文は400。IP別は既存 `sem-event-admin`、ユーザー別は新しい `PushDeviceListUserPermitLimit`（暫定30回／分。`EventAdminOptions` に追加）。
- 読取は deferred トランザクションの中で、既存の `SessionCoreAsync`（有効・メール確認・SecurityStamp・失効。`PushDeviceService.cs:37-42`）を再確認してから、`UserId == s.UserId` の行だけを読む。
- 応答（200）：

```json
{ "limit": 20,
  "devices": [
    { "id": "…（端末Id）", "current": true, "service": "fcm", "registeredAt": "2026-12-17T01:23:45Z", "active": true }
  ] }
```

| 項目 | 由来 | 見せる理由・見せないもの |
|---|---|---|
| `id` | `PushDevices.Id`（サーバーが作るGuid） | 解除・テストの対象の指定に使う。推測できない値。本人の行の Id だけを返す |
| `current` | 行の `SessionHash` が現セッションのハッシュと一致 | 「このブラウザー」の印。1行＝1セッションなので、開いているブラウザーの行が分かる。**SessionHash そのものは返さない** |
| `service` | endpoint のホスト（`fcm.googleapis.com`→`fcm`、`updates.push.services.mozilla.com`→`mozilla`、`web.push.apple.com`→`apple`。許可ホストは3つだけ。`PushDeviceRules.cs:20`） | 端末を見分ける手がかり。画面では「Chrome・Edge・Android など」「Firefox」「Safari（iPhone・iPad・Mac）」と表示。**endpoint（URL）は返さない** |
| `registeredAt` | 監査の `PushDeviceRegistered`／`PushDeviceRebound` のうち、`EntityId`＝端末Id・`ActorId`＝本人の最新の `At` | 見つからなければ `null`→画面は「不明」（D03。推測で埋めない） |
| `active` | `SecurityStamp` が利用者の現在値と一致し、`SessionHash` が失効記録に無い | `false` の行には通知が届かない（ワーカーの再確認で止まる。`NotificationWorker.cs:168-169`）。画面は「このログインは終了しています（通知は届きません）」 |

- 並び：`current` が先頭、次に `registeredAt` の新しい順（`null` は最後）、同じなら `id`。
- 出さないもの：endpoint・p256dh・auth・SessionHash・SecurityStamp・IP・User-Agent・最終送信の結果。
- 推測（未確認）：ログアウトや失効記録を経ずにセッションの期限が切れた行は、`active:true` のまま区別できない可能性がある（通常セッションの期限の扱いはこの設計では確認していない）。実装PRで確認し、区別できなければ画面の説明に「ログアウトせずに使わなくなった端末も表示されます」と書く。
- 監査の検索は `Audits` を `EntityId IN (本人の端末Id≦20件)`・`Action IN (2種)`・`ActorId = 本人` で引く。索引が無いので表の走査になる（推測：今の規模なら問題にならない。重くなったら索引の追加を別の migration で検討）。

### 4.3 解除のAPI

`POST /api/ui/push/devices/remove`　本文 `{ "id": "…" }`

- 既存の解除と同じ境界（クエリ400 → 4KiB・Origin・CSRF → セッション → ユーザー別の流量 `PushDeviceRemoveUserPermitLimit` 暫定30回／分 → 入力検査 → BEGIN IMMEDIATE の書込み）。
- 削除の条件は **`Id == id && UserId == s.UserId` だけ**（他人の行は消えない）。SecurityStamp・セッションは問わない（失効した自分の行も消せるようにするため）。
- 成功は常に `{state:"unbound"}`。存在しない Id・他人の Id・既に消えた Id も同じ応答（存在を区別させない。既存の解除と同じ流儀。`PushEndpoints.cs:153-162`）。0行でも成功（冪等）。
- 監査：削除したときだけ新しい `PushDeviceRemoved`（`ActorId`＝本人、`EntityId`＝端末Id、`Detail` なし）。現セッションの行を消した場合も同じ（「この端末の解除」の既存APIは `PushDeviceUnregistered` のまま）。
- 削除した行に未送信の配信が残っていても、ワーカーの再確認で `NoDevice` として止まる（`NotificationWorker.cs:165-166`。既存の動作）。

`POST /api/ui/push/devices/remove-others`　本文 `{ "includeCurrent": false }`

- 本人の行のうち、`includeCurrent:false` なら現セッション以外の全行、`true` なら全行を、1トランザクションで削除する（Q65 の答えで画面に出す方を決める。APIは両方を持つか、片方だけにする）。
- 成功は `{removed: <件数>}`。本人の行だけを数えるので、件数は存在の漏えいにならない。
- 監査：削除した行ごとに `PushDeviceRemoved`（最大20行）。
- `includeCurrent:true` で現セッションの行を消したときは、画面がこのブラウザーの購読も外す（`unsubscribe()`。`notification-view.js` の既存の `drop()` を使う。61行）。

### 4.4 テスト通知のAPI

`POST /api/ui/push/devices/test`　本文 `{ "operationId": "<32桁の小文字16進>", "id": "<端末Id>" }`

**誰が・どの端末へ**：ログイン中の本人が、**自分の端末1つ**へ（Q64：一覧の他の端末へも送れる案を推奨）。管理者が他人の端末へ送る機能は作らない。アカウント全体への一斉送信もしない。

**手順**（メール設定のテスト送信 `MailSettingsService.TestSendAsync`〔`src/Sem.Authentication/MailSettingsService.cs:305-334`〕と同じ流儀）：

1. 境界・セッション・流量（下）・入力検査。
2. 冪等の確認：監査の Id＝`"pst:" + SHA256(UserId + "|" + operationId)` の行があれば、送らずにその結果を返す（同じ端末なら記録済みの結果。別の端末なら409 `operationId`）。
3. BEGIN IMMEDIATE で：セッション再確認 → 端末行 `Id == id && UserId == s.UserId` を読む（無ければ409 `device`。他人の行と区別しない）→ `active` でなければ409 `inactive`（送らない）→ 監査 `PushDeviceTestSent`（`EntityId`＝端末Id、`Detail`＝`テスト送信：結果=sending`）を挿入してコミット。endpoint はメモリの変数だけに持つ。
4. トランザクションの外で `IPushSender.SendAsync(new PushTarget(endpoint, ttl: 60, urgency: "normal"))` を1回だけ呼ぶ（再試行しない）。
5. 結果で監査の `Detail` を `テスト送信：結果=<code>` に書き換える（`CancellationToken.None`。要求が途中で切れても記録は残す）。
6. `Gone` のときは、ワーカーと同じく **`Id` と endpoint が一致する行だけ**を削除し、監査 `PushDeviceGone` を残す（`NotificationWorker.cs:182-202` と同じ条件。書込みは `PushDeviceService` の新しいメソッドで行う＝3.5節の検査1822行を守る）。

**応答**（200 `{result}`。`result` は固定語）：

| result | 送信器の結果 | 画面の文言（案） |
|---|---|---|
| `accepted` | Accepted | 「Pushサービスが受け付けました。端末に『SEMからの通知があります』が表示されれば成功です（表示までの時間・到達は保証されません）」 |
| `gone` | Gone（404／410） | 「この端末の通知の登録は無効になっていたため、一覧から削除しました」 |
| `retry` | Transient | 「Pushサービスが一時的に受け付けませんでした。時間をおいてもう一度お試しください」 |
| `failed` | Permanent | 「この端末へは送れませんでした。端末で通知を一度解除し、もう一度有効にしてください」 |
| `not-configured` | NotConfigured | 「サーバーのPush送信設定がありません。管理者に連絡してください」（成功にしない） |
| `sending` | （再送で、記録が送信中のまま） | 「前回の送信の結果を確認できませんでした」（自動で送り直さない。U05） |

エラー：401／403（セッション）、400（入力。`code`＝`body`／`operationId`／`id`）、409（`device`＝見つからない／`inactive`＝ログインが終了している端末／`operationId`＝別の内容に使われたId）、429（`throttled`＝本人の上限／`cooldown`＝同じ端末へは1分に1回）、500（固定語）。

**流量（暫定値）**：

- 同じ端末へ1分に1回（`cooldown`）。本人あたり1時間に10回（`throttled`）。IP別は既存の `sem-event-admin`。
- 3.2節の事実により、1時間の窓は**専用の制限器インスタンス**（例：`PushTestLimiter`。シングルトン）で数える。既存の `AccountPasskeyUserLimiter` には入れない。
- メモリ上の制限なので再起動で数え直しになる（メール設定のテスト送信と同じ扱い。判断）。

**本文**：【T71で更新】サーバーが作った固定のテスト文（`{v:1,kind:'test',title,body}`）を RFC 8291 で暗号化して載せる（Q63=B・Q70=A。`PUSH-PAYLOAD-ENCRYPTION-DESIGN.ja.md` 4・5.2節）。個人情報・イベント名・利用者名・endpoint は含めない。端末が古い Service Worker のままなら従来の固定文「SEMからの通知があります」で出る。

**冪等**：同じ `operationId` の再送は送信しない（監査の行で判定）。画面は押すたびに新しい `operationId` を作り、通信断・結果不明のときは同じ `operationId` で「結果を確認」できる。別の `operationId` で押し直すと、もう1通送る（流量の範囲内）。

### 4.5 送信の安全

| 観点 | 設計 |
|---|---|
| endpoint を外へ出さない | 一覧・テストの応答・監査・画面に endpoint・鍵・SessionHash を出さない。`service` はホストから作る3値だけ。endpoint は送信直前にDBから読み、メモリの変数と `PushTarget`（`ToString` は伏せ字）にだけ置く |
| ログに書かない | 新しいサービス・APIでも `ILogger`／`Console` を使わない（既存の静的検査 `authentication-source-checks.py` の Push ブロックと同じ禁止語を新ファイルにも当てる）。監査の `Detail` は固定語の結果コードだけ |
| 宛先の再検証 | 送信は既存の `HttpPushSender` だけを使う（許可ホストの再検証・内部アドレスの拒否・リダイレクト不追従・タイムアウト）。テスト用の別の送信経路を作らない |
| 失効した購読の自動無効化 | 404／410（Gone）は端末行を削除し `PushDeviceGone` を残す（ワーカーと同じ）。Permanent（400・401・403・413 ほか）は削除しない（VAPID鍵の誤りなど端末側でない原因があり得るため。ワーカーと同じ） |
| 他の通知の抑止規則・回数制限に影響しない | テストは**配信表（`ManualNotificationPushDeliveries`・`EventPushDeliveries` など）に行を作らない**。よって 重複抑止のId（`ManualPushPlanner.DeliveryId`）、試行回数（`MaxAttempts`）、受付の Preparation、保持日数の削除、送信記録の件数に関係しない。流量も専用のキー・制限器で数え、既存の `push-*` の枠を使わない |
| 本人の設定・全体スイッチ | テストは本人が自分で押すものなので、任意通知のPushのオプトアウト・全体スイッチ（`ManualNotificationPushActivation`）は見ない（判断。覆せる）。送信設定が無ければ `not-configured` |
| 端末での表示の置き換え | Service Worker は同じ tag で表示するので、表示中の通知がテストの通知で置き換わる（文言は同じ固定文なので、失う情報は無い。3.3節の事実） |
| 認可 | すべて `UserId == s.UserId` の条件付き。管理者でも他人の端末は扱えない。再認証（パスキー）は求めない案を推奨（Q67） |

### 4.6 画面

置き場所：マイアカウント（T62）の「この端末の通知」区画の下に、小見出し「通知を受け取る端末」を足す（7章）。DOMは `SemNotificationView` の中で作る（新しいJSファイルは作らない）。

```
この端末の通知（h2）           ← 既存（T09・T62）
  ブラウザーの許可・紐付け・「有効にする／解除」
通知を受け取る端末（h3）       ← 新規（T40）
  説明：このアカウントで通知を有効にした端末です（最大20件）。端末の名前は表示できません。
  表：端末 ／ 登録日時 ／ 状態 ／ 操作
    「このブラウザー」 Chrome・Edge・Android など  2026-12-17 10:23  届きます       [テスト通知を送る] [解除]
    Safari（iPhone・iPad・Mac）               不明              ログイン終了    [解除]
  [ほかの端末をすべて解除]（Q65）
  結果の表示（role="status"）
```

- 読取：区画を表示したときと、解除・テストの直後に1回だけ `GET /api/ui/push/devices`。7.5秒の自動再取得・Push推奨の案内（T67）からは呼ばない（3.5節の検査）。
- テストボタンは `active:true` の行だけ押せる。押している間は無効化（同じ行の連打をしない）。結果は4.4節の文言を `textContent` で出す。`gone` なら一覧を読み直し、それが「このブラウザー」なら既存の `readState` で状態表示も更新する。
- 個別解除：その行の「解除」→ 同じ行に「解除する／やめる」の確認を出す（`confirm()` は使わない。既存の静的検査 1897 行の禁止語）。「このブラウザー」の行の解除は、既存の `#disable-push`（`unregister`→`unsubscribe`）と同じ処理へ渡す（ブラウザー側の購読も外すため）。
- 一括解除：ボタン → 同じ区画に「n件の端末の通知を解除します。よろしいですか」の確認 → 実行。
- 一覧が0件・読取の失敗・401 は区画の中だけで表示し、上の「この端末の通知」は壊さない（ACCOUNT-SCREENS-DESIGN 4.3節「区画ごとに失敗を表示」と同じ流儀）。401 は既存どおりログインへ戻す。
- id の命名：mock の `#test-push`・`#deny-push`・`#mock-push-state` は使わない（3.5節の検査が引き続きそれらの不在を確かめる）。例：`#push-devices`、行は `[data-push-device]`、ボタンは `[data-push-test]`・`[data-push-remove]`、一括は `#push-remove-others`。

---

## 5. 保存モデル

| 案 | 内容 | migration | 評価 |
|---|---|---|---|
| **A（推奨）** | 既存表だけ。登録日時は監査から、テストの冪等・結果は監査の行、流量はメモリ | **不要** | 既存の流儀（メール設定のテスト送信が監査の行を冪等の鍵にしている）と同じ。過去の行の登録日時は監査があれば出せ、無ければ「不明」 |
| B | `PushDevices` に `RegisteredAt`（NULL可）を足す | 要る（`add-nullable-column`。分類は `auto` の候補。`/sem-migration`） | 既存行は `null`（「不明」）のまま。監査の走査が要らなくなるが、利点は小さい |
| C | テスト送信の表 `PushTestSends`（操作Id・端末・結果・時刻）を新設し、ワーカーで送る | 要る（`create-table`。`auto` の候補） | 結果が非同期になり、画面で待ち合わせが要る。表が増え、保持日数の削除の対象も増える。今回の規模には重い |
| D | 利用者が付ける端末名 `Label`（NULL可・1〜40字） | 要る（`add-nullable-column`） | Q66＝B のときだけ |

**推奨は A（migration なし）。** B・D を選ぶ場合は、`/sem-migration` の手順で新しい migration と `src/Sem.Hosting/migration-classes.json` の宣言を足し（`python3 scripts/migration_class_lib.py <ID>` の出す分類に従う。NULL可の列追加は `auto` 候補）、適用済み migration と `model-provenance.json` の由来は変えない。

影響するファイル（A の場合。推定）：

| ファイル | 変更 |
|---|---|
| `src/Sem.Web/Runtime/PushDeviceService.cs` | 一覧（読取）・`RemoveByIdAsync`・`RemoveOthersAsync`・`RemoveGoneAsync`（テストのGone）を追加。監査の定数 `PushDeviceRemoved`・`PushDeviceTestSent` |
| `src/Sem.Web/Runtime/PushDeviceTestService.cs`（新） | テスト送信（冪等・端末の確認・`IPushSender` 呼び出し・結果の記録） |
| `src/Sem.Web/Runtime/PushDeviceEndpoints.cs`（新） | `MapSemPushDevices`（4本）。`PushEndpoints.cs` の本数の検査（1788行）を壊さないため別ファイル |
| `src/Sem.Web/Runtime/EventCreationEndpoints.cs` | `MapSemPushDevices` の呼び出し・サービス登録・`EventAdminOptions` の上限の追加 |
| `src/Sem.Web/ProductUI/notification-view.js` | 一覧・解除・一括解除・テストの描画と処理（PR-3・PR-4） |
| `scripts/authentication-source-checks.py` | 3.5節の行（1798・1823・1895・1901）の更新と、新しいブロック |
| `tests/Sem.Push.Checks/*` | 新しい検査（偽の `IPushSender` を登録できるようにハーネスを広げる） |
| `scripts/push-browser.cjs` | 一覧・解除・テストの観点（133行の条件の変更を含む） |
| `docs/ui/PUSH-DEVICE-CONNECTION.ja.md` | 177行（テストボタンを置かない）の記述を、T40 の契約へ置き換える |

---

## 6. 実機でしか確かめられないこと（ユーザー作業）と検証の手順案

### 6.1 切り分け

| 確かめること | どこで |
|---|---|
| APIの契約・認可（他人の行に触れない）・冪等・流量・no-store・CSRF・入力検査・応答に endpoint が出ないこと | CI（`tests/Sem.Push.Checks`） |
| テストの結果の分類（Accepted／Gone で行が消える／Permanent で残る／Transient／NotConfigured）・配信表に行が増えないこと・他の通知の配信に影響しないこと | CI（偽の `IPushSender`。`tests/Sem.Notification.Checks` の `FakeSender` と同じ型） |
| 画面の読取の回数・押した時だけ送ること・自動再取得で呼ばないこと・DOMに endpoint が無いこと・確認の手順・失敗の表示 | CI（`push-browser.cjs`。ブラウザーのPush APIは差し替え、合成購読） |
| 実のPushサービス（FCM・Mozilla・Apple）が受け付けること、実端末に通知が出ること | **実機だけ** |
| 実のPushサービスが、解除済み・サイトデータ消去後の購読に 404／410 を返すか、いつ返すか | **実機だけ**（サービスごとに挙動が違い、すぐ 410 にならないこともある。推測） |
| iPhone・iPad のホーム画面Webアプリ、Android の実ブラウザー、端末のロック中・省電力での表示 | **実機だけ**（T05） |

### 6.2 実機検証の案（V12。番号は仮。`verifications` に載せる。PR-4 が sem-dev に入った後）

- 前提：sem-dev で Push の送信設定（VAPID）があること。同じアカウントでログインできる実端末2台（例：Android の Chrome と、iPhone のホーム画面に追加したSEM）。
- 手順と期待する状態：

| # | 操作 | 期待する状態 |
|---|---|---|
| 1 | 端末Aでマイアカウントを開き、この端末の通知を有効にする | 「通知を受け取る端末」に1件、「このブラウザー」の印・端末の種類・登録日時・「届きます」 |
| 2 | 端末Bでも有効にし、端末Aで画面を開き直す | 2件。端末Bの行には「このブラウザー」の印が無い |
| 3 | 端末Aで、端末Bの行の「テスト通知を送る」を押す | 端末Aに「受け付けました」。端末Bに「SEMからの通知があります」が表示される |
| 4 | 端末Aで、自分の行の「テスト通知を送る」を押す | 端末Aに同じ通知が表示される |
| 5 | 続けてもう一度押す（1分以内） | 送られず「1分ほど待ってから」の表示 |
| 6 | 端末Aで端末Bの行の「解除」→「解除する」 | 一覧から消える。端末Bに以後の通知が届かない（任意通知などで確認）。端末Bで画面を開くと「未登録（このブラウザーに購読が残っています）」 |
| 7 | 端末Bでもう一度有効にし、端末Aで「ほかの端末をすべて解除」 | 端末Aの行だけ残る |
| 8 | 端末Bでもう一度有効にし、端末Bのブラウザーでこのサイトのデータを消去する。端末Aから端末Bへテストを送る | 「無効になっていたため削除しました」なら合格。「受け付けました」のままの場合は、その旨を記録する（Pushサービスの挙動の観察。不合格ではない） |

- 回答の書式（案）：各 # に「OK／NG／未実施」と、NG・観察のときは画面の文言（固定語）と端末の種類。endpoint・端末の識別子・個人情報は書かない。
- V11（Push推奨の案内）：手順2の「通知の設定を開く」の行き先は T62 の切替で変わる（ACCOUNT-SCREENS-DESIGN 5.2節）。V12 と同じ機会にまとめて確認できる（両方とも実端末で、同じ前提）。

---

## 7. T62（マイアカウント）との関係と PR分割案

### 7.1 置き場所の決め方（判断）

- ACCOUNT-SCREENS-DESIGN の PR-1 で `SemNotificationView.renderDevice()` ができ、PR-3 で端末の区画が `#/notifications/manage` から `#/account` へ移る。
- T40 の画面（PR-3・PR-4）は、**T62 の PR-3（切替）の後**に、`renderDevice()` の中へ足す。先に `#/notifications/manage` へ足すと、T62 の切替で検査をもう一度動かすことになるため。
- サーバーの PR-1・PR-2 は T62 と独立に先に進められる（画面を変えない）。
- T62 が先に進まない場合は、PR-3・PR-4 を `#/notifications/manage` の `#push-device` の下へ足し、T62 の PR-3 がまとめて移す（その場合 T62 PR-2〔検査の両対応化〕の対象に `push-browser.cjs` の T40 部分も入る）。

### 7.2 PR分割（1接続＝1PR）

| PR | 内容 | 主なファイル | 検査観点 |
|---|---|---|---|
| PR-1 | サーバー：一覧・個別解除・一括解除のAPI（UIなし・migrationなし） | `PushDeviceService.cs`・`PushDeviceEndpoints.cs`（新）・`EventCreationEndpoints.cs`・`authentication-source-checks.py` | 本人の行だけが一覧に出る／他人の行・他人の Id の解除は同一応答で不変／失効した自分の行も解除できる／`current` は現セッションの行だけ／`service` が3値・endpoint・鍵・SessionHash が応答・監査・ログに無い／`registeredAt` が監査から出て、監査の無い行は `null`／一括解除の `includeCurrent` の両方／監査は削除時だけ／401・403・no-store・CSRF・Origin・本文上限・クエリ・method・429／並行（解除と登録・一括解除と登録）／500で巻き戻し／demo に経路が無い |
| PR-2 | サーバー：テスト送信API（UIなし・migrationなし） | `PushDeviceTestService.cs`（新）・`PushDeviceService.cs`（Gone の削除）・`PushDeviceEndpoints.cs`・`authentication-source-checks.py`・`tests/Sem.Push.Checks`（偽の送信器） | 結果5種の応答と監査の `Detail`／Gone で行が消え `PushDeviceGone`、Permanent では残る／`inactive` は送信器を呼ばない／同じ `operationId` の再送で送信器の呼び出しが増えない・別端末なら409／`cooldown`（同じ端末1分）・`throttled`（本人1時間10回）と、それが他の `push-*` の枠に影響しないこと／**配信表の行数が増えないこと**・同時に動くワーカーの配信が変わらないこと／送信器の呼び出しは1回（再試行しない）・TTL 60／他人の端末Idは409 `device`／endpoint・鍵がログ・応答・監査に出ない／送信設定なしで `not-configured` |
| PR-3 | 画面：一覧・個別解除・一括解除 | `notification-view.js`・`authentication-source-checks.py`・`push-browser.cjs`・`PUSH-DEVICE-CONNECTION.ja.md` | 区画を開いた時と操作の直後だけ一覧を読む（自動再取得・案内で増えない）／確認の手順（`confirm()` なし）／「このブラウザー」の解除は既存の解除と同じ順（unregister→unsubscribe）／一括解除で現セッションを含む場合は unsubscribe／読取の失敗・0件・401 の表示が区画の中だけ／DOM・storage・URL・console に endpoint が無い／4幅×明暗ではみ出しなし |
| PR-4 | 画面：テスト通知ボタン | `notification-view.js`・`authentication-source-checks.py`（1901行の「テスト通知」の語の禁止だけ外す）・`push-browser.cjs`（133行）・`PUSH-DEVICE-CONNECTION.ja.md` | `active` の行だけ押せる／押している間は無効・1回だけ送る／結果5種と429・409の文言／通信断で同じ `operationId` の確認ができる・自動で送り直さない／`gone` で一覧と状態表示を読み直す／mock の `#test-push` 等は引き続き無い／`new Notification`・`showNotification` は無い（ローカルで通知を出さない） |

PR-4 のマージ後に、V12（6.2節）を `verifications` へ載せる。要件の正本の F11 最終項・O03 の書き換え（1章）は PR-1 の前に行う。

---

## 8. リスク

| リスク | 影響 | 対策 |
|---|---|---|
| テストの通知が本物の通知と同じ文言 | 利用者がテストか本物か区別できない | 画面に「この文言で表示されれば成功」と書く（Q63＝A）。区別が必要なら Q63＝B で payload 暗号化を別タスクにする |
| 遠隔解除の誤操作 | 自分の別端末に通知が届かなくなる | 行ごと・一括とも同じ区画での確認を挟む。解除しても端末側で再度有効にすれば戻る |
| セッションを乗っ取られた場合 | 本人の端末をすべて解除される／テストを送られる | 影響は通知が止まる・固定文が届くだけ。流量で回数を抑える。再認証は求めない案（Q67） |
| 全体の監査履歴がテストの記録で埋まる | 全体の監査履歴は最新 Max 件を出す（`src/Sem.Web/Runtime/GlobalAuditReader.cs:41-46`） | 本人1時間10回の上限で抑える。気になる場合は Q68＝B（記録しない） |
| Pushサービスの 404／410 の挙動差 | 失効した購読がすぐ消えない | 観察を V12 の手順8 に含める。消えない行は利用者が手で解除できる |
| 監査の走査（索引なし） | 一覧の読取が重くなる | 本人の端末Id 20件までに絞る。重くなれば索引を別 migration で |

---

## 9. 利用者に確認が必要な未決事項（Q63〜Q68）

推奨を先頭に置く。

- **Q63 テスト通知で端末に出る文言**
  - A（推奨）：今のまま「SEMからの通知があります」（payload なし）。画面に「この文言が表示されれば成功です」と案内する。追加の暗号化処理は作らない
  - B：payload の暗号化（RFC 8291）を実装し、テストのときは「テスト通知です」と出す（Service Worker と送信器の変更が大きく、別タスクになる）
- **Q64 テスト通知を送れる端末**
  - A（推奨）：一覧の自分の端末のどれへでも1台ずつ送れる（別の端末の受信も確かめられる）
  - B：このブラウザーだけ
- **Q65 一括解除の範囲**
  - A（推奨）：「ほかの端末をすべて解除」だけ（このブラウザーは既存の「解除」で外す）。紛失した端末を外す使い方に合う
  - B：「すべての端末を解除（このブラウザーも含む）」だけ
  - C：両方のボタンを置く
- **Q66 一覧で端末をどう見分けるか**
  - A（推奨）：「このブラウザー」の印・通知サービスの種類（Chrome系／Firefox／Safari）・登録日時（記録が無ければ「不明」）・届くかどうか。migration なし
  - B：Aに加えて、利用者が端末に名前を付けられる（新しい列＝migration が要る）
  - C：ブラウザーの情報（User-Agent）から端末名を推測して出す（推奨しない：PUSH-001 で避けた「推測の端末名」にあたる）
- **Q67 解除・テストの前のパスキー再認証**
  - A（推奨）：求めない（通常のログインのまま操作できる。影響は通知が止まる・固定文が届くだけのため）
  - B：一括解除のときだけ求める
  - C：解除・一括解除・テストのすべてで求める
- **Q68 テスト送信を監査に残すか**
  - A（推奨）：残す（結果の固定語だけ。押し直しの二重送信を防ぐ記録にも使う。全体の監査履歴に「その他の操作」として出る）
  - B：残さない（二重送信の防止はメモリだけになり、再起動の直後は防げない）

---

## 10. 対象外（この設計で行わないこと）

- 管理者が他人の端末を一覧・解除・テストする機能。
- アカウント全体（全端末）への一斉テスト。
- payload の暗号化と通知文言の出し分け（Q63＝B のときに別タスク）。
- manifest・iOS のホーム画面アプリ化の変更、Service Worker の変更。
- 実端末・実Pushサービスでの確認（利用者の作業。6章）。
- Notion の要件・台帳・ダッシュボードの更新（親の作業。1章の F11・O03 の書き換えを含む）。

## 付録A. 利用者の回答（2026-12-17）

- **Q63=B**：端末のテスト通知には、暗号化した本文を載せ、端末に「テスト通知です」と出す。**これは「別タスク」**（Web Push のペイロード暗号化＝aes128gcm の実装。現行の Push は中身なしで、端末には固定文「SEMからの通知があります」が出る）。別タスクが終わるまで、テスト送信のPR（PR-2・PR-4）は着手しない。端末一覧と解除のPR（PR-1・PR-3）は、これと独立に進められる。
- **Q64=A**：テスト通知は、自分の端末のどれにでも、1台ずつ送れる。
- **Q65=A**：一括解除は「ほかの端末をすべて解除」だけ。
- **Q66=A**：端末の見分けは、「この端末」の印・ブラウザーの種類・登録した時刻・通知を受け取れる状態（migrationなし）。
- **Q67=A**：端末の解除・テスト送信にパスキー再認証は求めない。
- **Q68=A**：テスト送信は監査に記録する（結果の符号だけ。二重送信も防ぐ）。
