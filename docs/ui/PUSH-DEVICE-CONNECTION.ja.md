# Push購読の接続（WP24）

要件の正本はNotion「要件・整合性・テスト観点」の通知・Push節と、決定 PUSH-001（承認済み）。
本書はWP24の各PRで接続した内容と、その時点の未接続を記録する。UI・service worker・manifest・開始通知保存・実Push送信は後続（下記）。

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

UI（開始通知checkboxの有効化＝PR⑤）、解除・release（PR②）、service worker・許可UI（PR④）、通知の予約・配信・実Push送信（WP25）は未接続。実機・公開環境・人の受入は未実施（ユーザー作業）。
