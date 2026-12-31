# Push購読の接続（WP24）

要件の正本はNotion「要件・整合性・テスト観点」の通知・Push節と、決定 PUSH-001（承認済み）。
本書はWP24の各PRで接続した内容と、その時点の未接続を記録する。PR④（UI・service worker・ログイン／ログアウト連携）まで接続済み。PR⑤（開始通知のチェックボックス）まで接続済み。manifest・実Push送信は後続（下記）。**WP25 PR⑤で、任意通知のPush送信基盤と配信ワーカーをサーバー側だけ接続した**（[Push配信の接続](PUSH-DELIVERY-CONNECTION.ja.md)。既定はOFF・実VAPID鍵・実送信・実端末到達はユーザー作業）。

## Push購読の登録API（WP24 PR①）

`GET /api/ui/push/config`、`POST /api/ui/push/current/status`、`POST /api/ui/push/current` を `MapSemEventCreation` の中の `MapSemPush`（実認証モードだけ・`Program.cs` は変更なし）に追加した。**サーバーのみ（UI未接続）**。実Pushの送信、サーバーから endpoint への接続、migration、`wwwroot` の変更はない。

### API

| メソッド・パス | 内容 |
|---|---|
| `GET /api/ui/push/config` | `{available, applicationServerKey}`。VAPID公開鍵は環境変数 `SEM_PUSH_VAPID_PUBLIC_KEY`（`IConfiguration`）から読む。base64url（パディング無し）の65バイト・先頭 `0x04`・nistP256の有効な点でなければ `{available:false, applicationServerKey:null}`。鍵の値は検証失敗時も応答・ログへ出さない。 |
| `POST /api/ui/push/current/status` | 本文 `{endpoint, p256dh, auth}` → `{state:"bound"\|"unbound"}`。読取専用。現在のセッションに紐付き両鍵が一致する行だけ `bound`。他人に紐付いた行・存在しない行・鍵不一致・同じ利用者の別セッション・復号できない旧形式の行は区別せず `unbound`（応答も同一）。 |
| `POST /api/ui/push/current` | 本文 `{endpoint, p256dh, auth}` → 200 `{state:"bound"}`。下の判定表。 |

共通：通常セッション必須（未認証・失効・停止・メール未確認・SecurityStamp違いは401、用途限定セッション（登録・復旧・初期設定）は403）。全応答 `Cache-Control: no-store`。クエリ文字列は400。POSTは既存の境界（Content-Type・Origin・CSRF・本文4KiB）を通り、入力検査（400）はセッション確認・流量制限の後。エラーは固定文言と `code` だけで、入力値・例外本文を反映しない。

### 入力検査

- 本文は `endpoint`・`p256dh`・`auth` の3項目だけ（余分・欠落・重複・型違い・孤立サロゲートは `code:"body"` または該当項目）。
- `endpoint`：ASCII印字文字だけの1〜2048字・`Uri.AbsoluteUri` と完全一致（大文字ホスト・明示ポート・バックスラッシュ・ドットセグメント等は不一致）・https・443・userinfo／fragment／query不可・ホストはDNS名（IPリテラル・localhost不可）・パスは `/` より長い・ホストは `fcm.googleapis.com`、`updates.push.services.mozilla.com`、`web.push.apple.com` のいずれかと完全一致（サブドメイン・Edge等は含めない）。
- `p256dh`：base64url（パディング無し・正規形だけ）→65バイト・先頭 `0x04`・`ECDiffieHellman.ImportParameters` でnistP256の点として検証。`auth`：base64url（パディング無し・正規形）→16バイト。
- エラーコード：`body`／`endpoint`／`p256dh`／`auth`。

### 登録の判定（BEGIN IMMEDIATE の1トランザクション）

セッション（利用者・SecurityStamp・SessionHash）をトランザクション内で再確認したうえで、endpointで既存行を探す。

1. 同endpointの行なし：同じ（UserId, SessionHash）の別行を削除して挿入。監査 `PushDeviceRegistered`。
2. あり・両鍵一致・同じ利用者／SecurityStamp／セッション：変更なし・監査なし（200）。
3. あり・両鍵一致・どれかが違う：旧行を削除し、新しいIdで挿入。監査 `PushDeviceRebound`。
4. あり・鍵が一致しない：409 `code:"binding"`。旧行は不変（endpointだけでの移管は拒否）。

そのほか：Idはサーバーが新しいGuidを生成。1利用者20行まで（超過時は失効行＝SecurityStamp違い・失効セッション・未記録を先に削除し、なお超過なら409 `limit`）。復号できない旧形式の行は「無効」として扱い、再登録で置き換える（409にしない）。一意索引違反は409で返し500にしない。途中失敗は500・固定文言で全体を巻き戻す。

### 秘密値の扱い

- `P256dh`・`Auth` は目的別Data Protection（用途名 `Sem.Push.Subscription.v1`）で暗号化して保存する。比較は復号して `CryptographicOperations.FixedTimeEquals`（両鍵を `&` で評価）。endpointは一意索引のため平文。
- endpoint・鍵・SessionHashは応答・監査・ログ・例外へ出さない。監査は `ActorId` と `EntityId`（端末Id）だけ。`ILogger`／`Console` を使わず、時刻は `TimeProvider` だけ。

### 流量

IP別は既存の `sem-event-admin`。ユーザー別は `EventAdminOptions` に追加：登録 `PushRegisterUserPermitLimit`＝10回/分、状態確認・設定取得 `PushStatusUserPermitLimit`＝30回/分（暫定値。解除・release・開始通知の上限はPR②③で追加）。

### 仮判断

- パスが `/` だけの endpoint は拒否する（実際のPushサービスのendpointは必ずパスを持つため）。
- 同じ利用者でも別セッションの再登録は、鍵が一致するときだけ受け付け（再紐付け）、鍵が違えば `binding`（他人と同じ扱い）。
- 設定取得（config）のユーザー別上限は状態確認と同じ値（別の枠）。
- 上限（20行）の失効判定は SecurityStamp 違い・セッション失効・SecurityStamp／SessionHash 未記録の行。

### 検証

`tests/Sem.Push.Checks`（`dotnet run --project tests/Sem.Push.Checks -c Release`。CIは `main-integration` の `integration-checks-dotnet`）：入力検査の組合せ、移管拒否と旧行不変、両鍵一致の再紐付け、冪等、endpoint差し替え、復号できない旧行、20行上限と失効行、並行登録（5反復×5シナリオ）、`unbound` 統一、config（鍵あり／なし／不正9種）、認可、no-store、CSRF／Origin／本文上限／クエリ／method、429、500巻き戻し（トリガー注入）、応答・監査・ログに秘密値が出ないこと、DBが暗号文であること。静的検査は `scripts/authentication-source-checks.py` のWP24ブロック。

### 未接続・未実施

UI（許可要求・購読・状態表示）、service worker、manifest、解除・release（PR②。下記で実装済み）、開始通知の保存（PR③）、ログイン・ログアウト連携（PR④）、実Push送信（WP25）は未接続。本番VAPID鍵の生成・保管、実機での許可・登録・到達確認、公開環境・人の受入は未実施（ユーザー作業）。

## Push購読の解除とrelease（WP24 PR②）

`POST /api/ui/push/current/unregister` と `POST /api/ui/push/current/release` を `MapSemPush` に追加した。**サーバーのみ（UI未接続）**。実Pushの送信、サーバーからendpointへの接続はしない。`Program.cs`・migration・`wwwroot` は変更なし。

### API

| メソッド・パス | 内容 |
|---|---|
| `POST /api/ui/push/current/unregister` | 本文 `{endpoint}` → 200 `{state:"unbound"}`。**Endpoint・UserId・SecurityStamp・SessionHash がすべて一致する行だけ**を条件付きで削除する。 |
| `POST /api/ui/push/current/release` | 本文 `{endpoint, p256dh, auth}` → 200 `{state:"unbound"}`。ログイン直後にブラウザーへ残った古い購読を切り離す用。保存済みの p256dh と auth の**両方**を復号して固定時間比較し、両方一致した行だけを**所有者・セッションに関係なく**削除する（鍵を持っていること＝証明）。 |

共通：通常セッション必須（401／用途限定403）、no-store、クエリ400、境界（Content-Type・Origin・CSRF・4KiB）、ユーザー別流量（`PushUnregisterUserPermitLimit`＝30回/分・`PushReleaseUserPermitLimit`＝30回/分。暫定値。登録・状態の枠とは別）、固定語エラー、`ILogger`／`Console` なし、時刻は `TimeProvider` だけ。順序は登録と同じ（クエリ → 境界 → セッション → 流量 → 入力検査 → 書込み）。書込みは `BEGIN IMMEDIATE` の1トランザクションで、セッション（利用者・SecurityStamp・失効）を再確認してから行い、削除件数と監査を同じコミットにする（失敗は全体を巻き戻して500・固定語）。

### 入力検査

- unregister：本文は `endpoint` だけ（余分・欠落・重複・型違いは `code:"body"`。endpointの検査は登録と同じ `PushDeviceRules`）。
- release：登録と同じ3項目（`PushDeviceRules.Parse` を再利用）。

### 応答を区別させない

成功は常に `{state:"unbound"}`（同一本文）。削除した場合も、存在しない・他人の行・別セッションの行・SecurityStamp違いの行・鍵不一致（release）・復号できない旧形式の行で削除しなかった場合も、同じ応答で、存在の有無を判別できない。0行でも成功（冪等）。

### 監査

`PushDeviceUnregistered`／`PushDeviceReleased`：**削除した場合だけ**1行（`ActorId`＝呼んだ利用者、`EntityId`＝削除した端末Id）。endpoint・鍵・SessionHashは書かない。

### ログアウトの端末削除（既存の検査固定）

既存のログアウト（`/api/auth/logout`。`ApplicationLoginEndpoints`）は現セッションの端末行（UserId・SessionHash 一致）だけを削除し、同じ利用者の別セッションの行・他人の行は残す。認証復旧は本人の全行を削除する。PR②で実際のログアウトAPIを呼ぶ検査を `tests/Sem.Push.Checks` へ追加して固定した（コードは変更なし）。

### 仮判断

- release は「現在の通常セッションの本人であること」だけを呼べる条件とし、削除対象の所有者・セッションは問わない（鍵の保持が証明）。
- release は、復号できない旧形式の行（鍵を比較できない）を削除しない。
- unregister と release の流量は、それぞれ別の枠（ユーザー別30回/分）。

### 検証

`tests/Sem.Push.Checks`（`PushChecks.Removal.cs`）：一致する行だけの削除、別セッション・古いSecurityStamp・他人の行・存在しない行の同一応答と不変、冪等、監査が削除時だけ、release（両鍵一致のみ・片方不一致は残る・他人の行も両鍵一致なら削除・旧形式は残る）、認可（401／403）、入力検査、no-store・CSRF・Origin・本文上限・クエリ・method、429、500巻き戻し（トリガー注入）、並行（解除の20並列・登録と解除・releaseの2人並列・releaseと登録の競合を5反復）、ログアウトが現セッションの行だけ削除すること、応答・監査・ログに秘密値が出ないこと。静的検査は `scripts/authentication-source-checks.py` のWP24ブロック。

### 未接続・未実施

UI（許可要求・購読・解除・状態表示）、service worker、manifest、開始通知の保存（PR③）、ログイン・ログアウトでのブラウザー側の `unsubscribe` ・release呼び出し（PR④）、実Push送信（WP25）は未接続。本番VAPID鍵の生成・保管、実機での確認、公開環境・人の受入は未実施（ユーザー作業）。

UI（許可要求・購読・状態表示）、service worker、manifest、解除・release（PR②）、開始通知の保存（PR③）、ログイン・ログアウト連携（PR④）、実Push送信（WP25）は未接続。本番VAPID鍵の生成・保管、実機での許可・登録・到達確認、公開環境・人の受入は未実施（ユーザー作業）。

## 本人の開始通知の保存API（WP24 PR③）

`POST /api/ui/events/{id}/notifications/starts/{rowId}` を `MapSemEventCreation` の中の `MapSemStartNotifications`（実認証モードだけ・`Program.cs` は変更なし）に追加した。**サーバーのみ（UI未接続）**。本人の「このパートの開始を通知する」ON/OFFを `PartStartPreferences` へ保存する。実Pushの送信、予約・配信、migration、`wwwroot` の変更はない。Push購読の有無は条件にしない（購読が無くても保存でき、通知の配信可否とは別）。

### API

| 項目 | 内容 |
|---|---|
|要求|本文は `{"enabled": true\|false}` だけ（bool以外・過不足・重複・型違いは400。上限1KiB）。クエリは400。通常セッション必須（未認証401・用途限定403）。|
|応答|200 `{enabled, version}`（行が無くOFFのままなら `version:0`）。no-store。他人の情報・イベントの隠し情報は含めない。|
|404|不存在のイベント・Hiddenで担当外のイベント・現在のタイムテーブルに無い（削除済み・別イベントの）パート・長すぎるID（イベント129字以上・パート101字以上）は区別せず同一の404（本文・ヘッダーとも同じ）。|
|500|固定語。保存の途中失敗は全体を巻き戻す。|
|流量|IP別は既存の `sem-event-admin`。ユーザー別は `EventAdminOptions.PushStartSaveUserPermitLimit`＝60回/分（暫定値）。|

### 可視判定と対象

- イベントが本人に見えること：通知の読取（`GET /api/ui/events/{id}/notifications`）と同じ判定を `NotificationReader.IsVisible` に切り出して共用する（有効フェーズ・開始時刻の妥当性・Hiddenは全体管理者／担当者だけ。参加・演奏の有無は条件にしない）。読取の挙動は変えない。
- パートは `NotificationReader.LoadTimetableAsync`（読取と同じ時刻表の計算・整合確認）の現在の行にあること。開場・曲・転換のどの行も対象。

### 保存の規則（BEGIN IMMEDIATE の1トランザクション）

通常セッションの再確認 → 可視 → 時刻表 → 本人の行を読んで判定。

| 現状 → 要求 | 動作 |
|---|---|
|行なし → OFF|何も書かない（OFFが既定値）。200 `{false, 0}`|
|行なし → ON|`Version=1` で挿入。`ArmedAt`・`ChangedAt`＝現在（Unix秒）、`ArmedProgressVersion`＝進行（`EventProgressStates.RowVersion`）。進行の行が無ければ null|
|同値|変更なし（時刻・Versionも据え置き）。200|
|値違い|`WHERE Version = 読んだ値` の条件付きUPDATE。`Version+1`・`ChangedAt` 更新。ONでArmed 2列を設定、OFFで2列ともnull|

更新の行数が1でなければ読み直して現状値で再判定する（上限3回。なお競合なら変更せず500）。BEGIN IMMEDIATE で書込みが直列化されるため、実運用で競合に当たることは通常ない。他人の行は読まず・変えない。監査は書かない（個人の状態のため。既読保存と同様）。ログへは何も書かない。

### 仮判断

- パスは `/notifications/starts/{rowId}`（rowId＝時刻表の行ID）。`/notifications/parts/{partId}` にしなかったのは、既存の `Sem.EventAdmin.Checks` のルート検査（パート・定義を書く書込みルートは `/api/ui/part-presets` だけ）が、パスに `part` を含む書込みルートを一律に拒否するため（検査は変更していない）。
- 版競合は409ではなく再判定にした（同じ要求は冪等で、利用者が再操作する意味がないため）。解消しない異常だけ固定語の500。
- パートIDの不正文字は個別に検査せず、時刻表の行との完全一致だけで判定する（一致しなければ同一の404）。長さ超過（保存側のCHECK 1〜100に合わせる）も同じ404。NULを含むパスはKestrelが先に400で拒否する。
- 進行の行が無いイベントの `ArmedProgressVersion` は null（まだ進行が始まっていない）。後続の通知予約（WP25）が null を「進行前」として扱う。
- 時刻表が不整合（読取では422）のイベントは、保存では404（理由を区別して見せない）。

### 検証

`tests/Sem.Push.Checks` の `StartNotificationChecks`（`dotnet run --project tests/Sem.Push.Checks -c Release`）：OFF既定・ON→行作成・OFF→Armed null・再ON・同値の冪等、404の同一性（本文・ヘッダー）、Hiddenの担当者・全体管理者の可視と開始後の変化、他人の行の不変、Push未登録で保存可、読取への反映、認可（401・403・SecurityStamp変更）、no-store・CSRF・Origin・本文上限・クエリ・不正bool・method、並行（同じ利用者の20並列×5反復）、500巻き戻し（トリガー注入）、429。静的検査は `scripts/authentication-source-checks.py` のWP24 PR③ブロック。

### 未接続・未実施

開始通知のPush配信はWP25 PR⑨でサーバー側だけ接続済み（[本人の開始通知の配信（PR⑨）](PUSH-DELIVERY-CONNECTION.ja.md#本人の開始通知の配信pr⑨)）。実Pushサービスへの送信の確認は未実施。UIの開始通知の説明は、WP25のUI文言更新PRで「ONにした後の実開始から、通知を送ります（過去の開始は送りません）」などへ更新した。任意通知のPush配信の基盤はPR⑤でサーバー側だけ接続済み（UIの開始通知checkbox＝PR⑤、解除・release＝PR②、service worker・許可UI＝PR④は接続済み。下記）。実機・公開環境・人の受入は未実施（ユーザー作業）。

## Push許可UI・service worker・ログイン／ログアウト連携（WP24 PR④）

通知管理画面（`#/notifications/manage`、旧 `#/account/notifications`）の「このブラウザーの通知を有効にする／解除」を、PR①②のAPIへ接続した。**UI・service workerだけの追加**（サーバーAPI・保存モデル・`Program.cs`・migration・`wwwroot`（固定mock）は変更なし。実Pushの送信・サーバーからendpointへの接続・manifest・iOSホーム画面のアプリ化・開始通知のチェックボックス（PR⑤）は含まない）。

### UI契約

| 操作 | 呼ぶもの |
|---|---|
|ページ読込・ログイン・画面遷移・イベント選択・7.5秒の自動再取得|**Push系のAPIもブラウザーAPIの許可・登録・購読も一切呼ばない**|
|通知画面へ**入った時**（ハッシュ遷移・再読込。別画面へ出て戻ると再度）|`GET /api/ui/push/config` 1回 → `getRegistration('/sem-push/')`→（登録があれば）`getSubscription()`→（購読があれば）`POST …/current/status`。許可要求・SW登録・購読の生成はしない。定期再取得・選択・フォーカス復帰では読み直さない（読取予算を増やさない）|
|`#enable-push` を**押した時だけ**|`Notification.requestPermission()` → `serviceWorker.register('/push-worker', {scope:'/sem-push/'})` → `pushManager.subscribe({userVisibleOnly:true, applicationServerKey})` → `POST …/current`。直後に1回だけ購読の読取と状態確認|
|`#disable-push` を押した時|`POST …/current/unregister`（`{endpoint}`）→ `subscription.unsubscribe()`。直後に読取|
|ログアウト|サーバーのログアウトの**前**に `subscription.unsubscribe()`（2秒で打ち切り、失敗しても続行）。自動で再購読しない|
|ログイン成功後|許可は求めず `getRegistration`→`getSubscription`。購読が残っていれば `POST …/current/release`→`unsubscribe()`（失敗しても続行）。購読が無ければ何も送らない|
|401（セッション失効）|ログイン画面へ戻るとき、この画面が把握している購読はブラウザー側から外す（サーバー側の行は次のログインの release か、失効行の整理で消える）|

- 許可要求の `Notification.requestPermission()` は、許可済み・未選択のどちらでも押すたびに1回呼ぶ（結果は即時に戻る）。拒否済みの環境では有効化ボタンを押せず、許可要求へ進まない。
- 設定（config）が `available:false`、ブラウザーがPush非対応、許可が拒否のときは有効化を押せず、固定の案内文を出す（mockの文言を採用。拒否時はブラウザー／OSのサイト設定で許可へ戻す案内）。通知なしでも通常利用できる旨を併記する。
- 既存購読の `applicationServerKey` が現在の設定と違うときは、押した時に 古い購読の release → `unsubscribe()` → 新しい鍵で `subscribe()` → 登録。`subscribe` が `InvalidStateError` を返したときも、既存を外して1回だけ再試行する。
- 結果が分からない（通信断・5xx・設定取得の失敗）ときは固定語で案内し、ブラウザー側の購読を残して同じ操作を再実行できる（登録は冪等で二重にならない）。409 は固定語（`binding`＝この通知先は登録できません…／`limit`＝端末の上限）で、拒否された購読はブラウザーから外す。429・400 も固定語。
- 画面の表示（購読・紐付け）：確認中／登録済み／未登録（このブラウザーに購読が残っている場合はその旨）／確認できませんでした／非対応。許可済みだけで「登録済み」「配信可能」としない。購読・紐付けは「登録済み」でも配信を保証するものではない。
- **テストボタン・模擬の「許可拒否の案内を表示」ボタン・模擬状態表示は置かない**（mockの `account-notifications.js` にある `#test-push`・`#deny-push`・`#mock-push-state` は製品へ入れない）。
- endpoint・p256dh・auth・SessionHash は、通信の本文に使う関数内の変数だけで扱い、DOM・Web Storage・Cookie・URL・consoleへ出さない。購読まわりのDOM書込みは `textContent` だけ。状態はこのスクリプトのメモリだけ（`localStorage` 等を使わない）。

### Service Worker（`ProductUI/push-worker.js`）

- 配信：`GET /push-worker`（`MapSemPush`。実認証モードだけ・**認証不要**・秘密を含まない固定ファイル）。`Content-Type: text/javascript; charset=utf-8`、`X-Content-Type-Options: nosniff`、`Cache-Control: no-cache`（常に更新確認）、`Service-Worker-Allowed: /sem-push/`。拡張子なしの経路で配るため、`Program.cs` の `.js` 遮断・配布許可リストは変更しない。製品UIの配置は既存の `ProductUI/**` のコピー規則に含まれる。`/push-worker.js`（拡張子つき）・POST は配らない。
- 範囲：scope は `/sem-push/`（ページが存在しない専用の範囲）。Service Workerはページを制御せず、通知の受信とクリックだけを扱う。
- 内容（最小）：`push` で固定の汎用文言（「SEMからの通知があります」）を `showNotification`（payload・`event.data` は解釈しない。通知の中身・送信はWP25）。`notificationclick` で `/` を開く。キャッシュ・`fetch` の横取り・通信・保存・同期・ログはしない（静的検査と `tests/Sem.Push.Checks` で固定）。

### mockとの差分

mock（`wwwroot/account-notifications.js`）は模擬の有効化・解除・テスト通知・拒否案内の表示ボタンと「画面デモ上の状態」を持つ。製品は 実際の許可状態・実際の購読の有無・サーバーでの紐付けだけを表示し、テスト通知・拒否の模擬・模擬状態を持たない。見出し・パネル・ボタンの位置・説明文は採用mockのまま（購読の状態表示の1行と、操作結果の案内1行、拒否時の案内をDOM上の同じ位置に持つ）。

### 仮判断

- `getRegistration` の引数は scope の `/sem-push/`（クライアントURLとして scope と一致する登録を引く）。別のscopeで過去に登録されたSWは見ない。
- 401（セッション失効）は、**この画面が購読を把握している（有効化した・購読を読み取った）場合だけ**ブラウザー側を外す。何も把握していない（例：タブを閉じている間に失効し、再度開いた）ときは、次のログインの release に任せる。サーバー側の行は release か失効行の整理（20行上限時）で消える。
- ログイン直後の release は画面の表示を待たせない（完了を待たずに次へ進む）。有効化・読取・解除は、残っている release/unsubscribe の完了（最大3秒）を待ってから進む。
- 有効化を押すたびに `Notification.requestPermission()` を呼ぶ（許可済みでも1回）。許可済みなら即時に `granted` が戻る。
- ログアウト時のunsubscribeが固まる・失敗しても、サーバーのログアウトは続行する（セキュリティ側の削除はサーバーが現セッションの端末行を削除する）。購読がブラウザーに残った場合は次のログインで release する。
- 設定取得（config）は画面へ入った時の1回。有効化の押下ではその値を使い、取得できていないときだけ取得し直す。

### 検証

- 静的：`scripts/authentication-source-checks.py` の WP24 PR④ ブロック（許可要求・SW登録・購読の生成の呼び出しは `enable` の中だけで `#enable-push` の onclick だけが呼ぶ／他のビュー・アダプターに無い／アダプターはログアウトのunsubscribe→サーバーのログアウト、ログイン成功後のrelease、失効時の解除を持ち、7.5秒の自動再取得（`autoTick`）はPush系を呼ばない／送信先はPush APIだけ／Web Storage・console・テストボタン・`new Notification`・開始通知の保存先を持たない／SWの内容・配信ヘッダー・`Program.cs` 不変／VAPID鍵の固定値がリポジトリにない）。
- .NET：`tests/Sem.Push.Checks` の `PushChecks.Worker.cs`（`/push-worker` の認証不要の配信・Content-Type・nosniff・Service-Worker-Allowed・no-cache・本文一致・SWの禁止事項・POST 405・`.js` つきの404）。
- ブラウザー：`scripts/push-browser.cjs`（`SEM_FOCUSED_PUSH=1`。CIは `main-integration` の `acceptance-browser-progress` の専用step・上限3分）。実製品ホスト・合成DB・仮想認証器のログイン。ブラウザーのPush API（`Notification.requestPermission`・`ServiceWorkerContainer.register／getRegistration`・`PushManager.subscribe／getSubscription`・`PushSubscription.unsubscribe`）はプロトタイプを差し替えて呼出しを数える（ヘッドレスChromiumはFCMへ届かないため）。合成購読は、p256dh＝`crypto.subtle` で毎回生成したP-256公開点（65バイト）、auth＝16バイト乱数、endpoint＝`https://fcm.googleapis.com/fcm/send/sem-synthetic-<乱数>`。VAPID公開鍵は実行ごとに検査側で合成し、環境変数で製品ホストへ渡す。確認する観点：押す前は許可・登録・購読・各APIが0（ホーム・画面へ入った時の読取は設定＋getRegistrationだけ・選択と7.5秒の自動再取得で増えない）／押すと各1回・この順・DBに本人の端末行（鍵は暗号化）／再読込は読取だけ／解除でunregister→unsubscribe・DBの行が消える／鍵の変更で release→unsubscribe→再購読／拒否・未選択・押して拒否・非対応・設定取得の失敗・VAPID鍵なし／不正の各案内と、許可要求へ進まないこと／通信断・503で購読を残して再実行でき端末行は二重にならない／endpointだけ一致する別ユーザー（DBで所有者を付け替えた行）の登録が409で固定語・他人の行は不変・購読を外す／ログアウトでunsubscribeがサーバーのログアウトより先・失敗しても完了／再ログインで両鍵一致の行（別ユーザー所有）が release で消え unsubscribe される／購読が無ければ release を送らず自動再購読しない／unsubscribeが固まっても2秒で打ち切る／401でログインへ戻り購読を残さない／endpoint・鍵・SessionHash が DOM・storage・Cookie・URL・console に残らない／テストボタンなし／外部通信0。さらに別のChromium（証明書エラーを無視）で、実のService Workerが `/push-worker` を scope `/sem-push/` で登録・有効化できること。**別ユーザーのログイン自体は作れない**（仮想認証器の鍵は合成利用者1人分）ため、所有者の付け替えで代用している。
- 既存の `scripts/notification-browser.cjs` は、新契約（画面へ入った時の購読の読取は許可・登録・購読の生成ではない）に合わせて期待値を更新した（購読の紐付け「未確認」→「未登録」、VAPID鍵のない環境では有効化・解除とも押せない）。許可要求・SW登録・購読の取得／生成が0であること、非GETが0であることの検査は維持している。

### 未接続・未実施

manifest・iOSホーム画面、開始通知の予約・配信、実Push送信・通知の中身（WP25。任意通知のサーバー側配信はPR⑤で接続済みだが、実送信は未確認）は未接続。本番VAPID鍵の生成・保管、実機での許可・登録・到達確認、通知の表示・クリック（実Pushサービスを通した動作）、公開環境・人の受入は未実施（ユーザー作業）。実のService Workerの通知表示（`showNotification`）・`notificationclick` はヘッドレスの自動検査では確認していない。

## 本人の開始通知のチェックボックス接続（WP24 PR⑤）

通知管理画面（`#/notifications/manage`）の「本人の開始通知」のチェックボックスを、PR③のAPI `POST /api/ui/events/{id}/notifications/starts/{rowId}`（本文 `{enabled:bool}`→`{enabled, version}`）へ接続した（`src/Sem.Web/ProductUI/notification-view.js` の `saveStart` だけ。サーバー・`Program.cs`・migration・`wwwroot` は変更なし）。

- 表示：既存の通知読取（`GET /api/ui/events/{id}/notifications`）の `parts[].enabled` をそのまま使う。**読取の応答に `version` は含まれない**（Versionはサーバー内の条件付き更新用）ため、クライアントはversionを送らず、保存のための新規GETも増やさない。
- 送信：CSRF取得・POST・`Content-Type: application/json`・`X-CSRF-TOKEN` は、PR④のPush APIと同じ共通の `api()` を使う。本文は `{enabled}` だけ。成功は `{enabled, version}` の形・型を検査し、満たさなければ成功扱いにしない。
- 連打：保存中のパートはcheckboxを無効化し、同じパートの二重送信をしない（画面の再描画をまたいでも保存中は無効のまま）。別のパートは独立して操作できる。
- 失敗：500・不正な応答・通信不能は元の値へ戻し、「保存できませんでした」「通信できず、保存結果を確認できませんでした」を表示。429は「操作が多すぎます」、404は「通知の対象が見つかりません」。409／応答の値が要求と違う場合は応答の値に合わせ「他の操作と重なったため保存できませんでした」を表示（現在のAPIは競合を内部で再試行し、なお競合なら500。409は将来の契約変更への備え）。401は既存の失効処理でログインへ戻し、私有設定を消す。
- 予定時刻の表示は実開始・送信実績ではない。開始通知のPush配信はWP25 PR⑨でサーバー側を接続済みで、UIの文言はWP25のUI文言更新PRで更新した。

### 検証

- 静的：`scripts/authentication-source-checks.py` の WP24 PR④ ブロック末尾（範囲：`notification-view.js` の `saveStart`）。`/notifications/starts/` の呼び出しは `saveStart` の1か所で本文は `{enabled}` だけ、保存中の無効化・巻き戻し・401・429・競合、無効固定のcheckboxが残っていないこと、`Armed`・`PartStartPreference` をクライアントに持たないこと。
- ブラウザー：`scripts/notification-browser.cjs`（`SEM_FOCUSED_NOTIFICATIONS=1`）。ON→OFFの保存と実DB（合成）の値、送信中の無効化・連打で1回、500／429／404／409／通信不能／形式不正／値違いの巻き戻しと文言、401でログインへ戻ること、非GETが本人の開始通知POSTだけであること、許可要求・購読の呼び出しが0であること。

### 未接続・未実施

manifest・iOSホーム画面、通知の中身（Pushはpayloadなし）は未接続。開始通知・開催／準備通知・任意通知のPush配信はサーバー側で接続済み（UIの文言は更新済み）だが、実Pushサービスへの送信は未確認。実機・公開環境・人の受入は未実施（ユーザー作業）。

## 本人の購読端末の管理API（T40 PR-1）

設計は `docs/runtime/DEVICE-PUSH-DESIGN.ja.md`。サーバーのみ（UI・テスト送信・migrationなし）。実認証モードだけ（`MapSemEventCreation` 経由）。通常セッションの本人だけ。管理者でも他人の端末は一覧・解除とも扱えない。パスキー再認証は求めない（確定回答 Q67＝A）。新しい経路は `PushDeviceEndpoints.cs`（`PushEndpoints.cs` の固定構成を変えない）。

| 経路 | 内容 |
|---|---|
| `GET /api/ui/push/devices` | `{limit, devices:[{id, current, service, registeredAt, active}]}`。本人の行だけ。`no-store`。クエリ・本文は400 |
| `POST /api/ui/push/devices/remove` | 本文 `{id}`（小文字・ハイフン付きのGuidだけ）。条件は Id と UserId の一致だけ。存在しない・他人・既に消えた Id でも常に同一の `{state:"unbound"}`（冪等） |
| `POST /api/ui/push/devices/remove-others` | 本文 `{}` だけ。現在のセッション以外の本人の行（SessionHash なしを含む）を1トランザクションで削除し `{removed:件数}`。現在の端末の行は残す（確定回答 Q65＝A。現在の端末を含める選択肢は持たない）。**画面からは呼ばない**（2026-12-31 QHD10＝B：「ほかの端末をすべて解除」の画面と検査を削除。APIと保存済みの行は残す） |

- 項目：`current`＝行の SessionHash が現セッションと一致／`service`＝endpoint のホストから `fcm`・`mozilla`・`apple`（それ以外は `unknown`）／`registeredAt`＝本人の監査 `PushDeviceRegistered`・`PushDeviceRebound` の最新の時刻（UTC・秒。無ければ `null`で推測しない）／`active`＝SecurityStamp が現在値と一致しセッションが失効していない（`false` の行には通知が届かない）。並びは current が先頭、次に registeredAt の新しい順（null は最後）、同じなら Id。
- 出さないもの：endpoint・p256dh・auth・SessionHash・SecurityStamp。応答・監査・ログへも出さない。
- 境界・順序は既存の登録系と同じ（クエリ → 4KiB・Origin・CSRF → セッション → ユーザー別の流量 → 入力検査 → BEGIN IMMEDIATE の書込み）。流量は `EventAdminOptions` の `PushDeviceListUserPermitLimit`・`PushDeviceRemoveUserPermitLimit`・`PushDeviceRemoveOthersUserPermitLimit`（各30回/分・暫定値・互いに別の枠）。
- 監査：削除した行ごとに `PushDeviceRemoved`（`ActorId`＝本人・`EntityId`＝端末Id・Detail なし）。削除しなかった呼び出しは何も書かない。
- 解除は `PushDevices` と `Audits` だけを変える。配信の表は変えないので、他の通知の重複抑止・試行回数・保持日数には影響しない。解除した端末へ予約済みの配信は、送信直前の再確認で止まる（既存の動作）。
- 検査：`tests/Sem.Push.Checks/PushChecks.Devices.cs`。静的検査は `scripts/authentication-source-checks.py`。

## 端末別テスト送信API（T40 PR-2＋T71 PR③a）

設計は `docs/runtime/DEVICE-PUSH-DESIGN.ja.md` 5章と `docs/runtime/PUSH-PAYLOAD-ENCRYPTION-DESIGN.ja.md`。サーバーのみ（画面は T40 PR-4。migrationなし）。実認証モードだけ・通常セッションの本人だけ。

- 経路：`POST /api/ui/push/devices/test`（`PushDeviceTestEndpoints.cs`）。本文 `{operationId, id}`。応答は固定語だけ：200 `{result: accepted|gone|retry|failed|not-configured|sending}`、400（`body`・`operationId`・`id`）、409（`device`・`inactive`・`operationId`）、429（`cooldown`・`throttled`）。他人の端末と存在しない端末は同じ 409 `device`。
- 本文：サーバーの固定のテスト文だけ（任意の文字列を受ける入口はない）。本人の端末の行から購読の鍵（p256dh・auth）を送信の直前だけ復号し、RFC 8291 で暗号化して送る。鍵・平文・暗号文・endpoint を応答・監査・ログに出さない。送信後（例外・中断でも）鍵と平文の配列を消す。
- 冪等：同じ `operationId` の再送は送らず、記録した結果を返す。端末別 cooldown（1分）と本人の1時間上限（暫定値）。送信は1回だけ（再試行しない）。Gone のときは本人のその端末の行だけ削除する。
- 実機の確認（受信・表示・古い Service Worker の端末）は `verifications` の V12（仮）。

## 通知を受け取る端末の画面（T40 PR-4）

製品側 `ProductUI/notification-view.js` の「この端末の通知」区画の下に「通知を受け取る端末」を足した（新しいJSファイル・migration・`wwwroot` の変更なし。実認証モードだけ）。T62（マイアカウント）の切替は未着手のため、今は `#/notifications/manage` の `#push-device` の中に置く（T62 側で `renderDevice()` へ移す）。

- 一覧：`GET /api/ui/push/devices` を、区画を表示したときと、解除・テスト・この端末の有効化／解除の直後だけ読む。7.5秒の自動再取得・Push推奨の案内からは読まない。応答の形は厳密に検査し（項目・端末Idの形・`service` の3値と `unknown`・`registeredAt` は日時または `null`・`current` は最大1件）、合わなければ区画の中だけに固定語を出す（上の「この端末の通知」は壊さない）。401 はログインへ戻る。
- 表示：「このブラウザー」の印・ブラウザーなどの種類の固定語（Chrome・Edge・Android など／Firefox／Safari／不明）・登録日時（記録が無ければ「不明」）・状態（通知を受け取れる状態／このログインは終了しています）。endpoint・鍵・端末Idは画面・属性・consoleへ出さない（表示は `textContent` だけ。端末Idは関数の変数だけ）。
- 個別解除：行の「解除」→同じ行の確認（解除する／やめる。`confirm()` は使わない）。このブラウザーの行は既存の「解除」（unregister→unsubscribe）へ渡す。別の端末は `POST /api/ui/push/devices/remove {id}`。通信できなかったときは成功にせず、固定語を出して一覧を読み直す。
- 他端末の一括解除：画面から削除した（2026-12-31 QHD10＝B）。`POST /api/ui/push/devices/remove-others {}`（API）は残し、画面からは呼ばない。端末ごとの「解除」だけを使う。
- 端末別テスト：有効な端末の行だけ押せる。押すたびに新しい `operationId`（32桁の小文字16進）。通信断・結果不明・`sending` だけ、同じ `operationId` で「結果を確認」できる（自動では送り直さない）。`retry` は送信を試みた結果なので、次に押すと新しい送信になる。`accepted` は到達を保証しない文言（「テスト通知です」または古い版の固定文が出るか確認。出ない場合の案内つき）、`gone` は「登録は無効になったため、一覧から削除しました」（一覧とこのブラウザーの状態表示を読み直す）。409（`device`／`inactive`／`operationId`）・429（`cooldown`／`throttled`）・400 は固定語。
- Q71＝B：テストを新しく押したときだけ、送信の前に Service Worker の更新確認（`registration.update()`）を1回（scope `/sem-push/` の登録。失敗・3秒で打ち切り・送信は止めない）。「結果を確認」では繰り返さない。案内文（通知が古い表示のとき）を区画に常設した。
- 検査：静的検査は `scripts/authentication-source-checks.py`。実ブラウザー検査は `scripts/push-browser.cjs` の「13b」（`SEM_FOCUSED_PUSH=1`。実サーバー・合成DBで一覧と解除、テスト送信APIだけ `page.route` の合成応答。ローカルでは未実施・CIで実行）。実機での受信・表示は `verifications` の V12（仮）。
