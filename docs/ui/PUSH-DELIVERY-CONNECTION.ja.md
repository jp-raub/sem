# Push配信の接続

管理者の任意通知（[MANUAL-NOTIFICATION-CONNECTION](MANUAL-NOTIFICATION-CONNECTION.ja.md)）を、購読済みの端末（[PUSH-DEVICE-CONNECTION](PUSH-DEVICE-CONNECTION.ja.md)）へWeb Pushで届ける送信基盤。**WP25 PR⑤はサーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない）。休眠していた `ManualNotificationPushActivation`／`Admission`／`Preparation`／`Delivery` を使う。**本物のPushサービスへの送信は検査していない**（偽の送信器とloopbackの偽HTTPサーバーだけ）。

## 構成

| 部品 | 内容 |
|---|---|
| `Runtime/Delivery/IPushSender.cs` | `IPushSender.SendAsync(PushTarget, ct)` → `Accepted`／`NotConfigured`／`Transient`／`Permanent`／`Gone`。`DisabledPushSender`（常に NotConfigured）。`PushTarget` は endpoint を持つので `ToString` は値を出さない |
| `Runtime/Delivery/HttpPushSender.cs` | VAPID送信。**payloadなし**（本文0バイト。暗号化は実装しない。受け取った Service Worker は固定文言を表示する）。`ProductionPushEndpointPolicy`（本番の規則）と `IPushEndpointPolicy` |
| `Runtime/Delivery/PushVapid.cs` | 設定の読込み（`PushVapidSettings`）と ES256 JWT の署名（`PushVapidSigner`） |
| `Runtime/Delivery/ManualPushPlanner.cs` | 任意通知の受付（送信Tx内で Admission・Preparation・Delivery を作る） |
| `Runtime/Delivery/NotificationWorker.cs` | `BackgroundService`（`PeriodicTimer`＋`TimeProvider`・30秒）。本体は `RunOnceAsync` |
| `Runtime/Delivery/PushDeliveryServiceCollectionExtensions.cs` | `AddSemPushDelivery`。**`AddSemEventReads`（実認証モード）の中だけ**で呼ぶ。demo・`Program.cs` には現れない |

外部へHTTPで送るのは `HttpPushSender` だけ（静的検査で確認）。

## 設定（実認証モード）

| 環境変数 | 内容 |
|---|---|
| `SEM_PUSH_VAPID_PUBLIC_KEY` | 既存。購読用の公開鍵（base64url・65バイトの非圧縮P-256） |
| `SEM_PUSH_VAPID_PRIVATE_KEY_FILE` | VAPID秘密鍵のファイルパス（PKCS#8 PEM・P-256。4KB以下）。鍵の値は環境変数へ置かない |
| `SEM_PUSH_VAPID_SUBJECT` | `mailto:…` または `https://…`（VAPIDの `sub`） |

- 3つが揃わない・不正なら `DisabledPushSender`（常に NotConfigured）。**成功にしない**。
- 公開鍵と秘密鍵の一致は**起動時ではなく送信時**に確認する（秘密鍵から導出した公開鍵が `SEM_PUSH_VAPID_PUBLIC_KEY` と一致しなければ NotConfigured）。失敗は保持せず、鍵ファイルを直せば再起動なしで次の送信から有効になる。
- 鍵・endpoint・JWT・応答本文は、ログ・監査・例外・保存列へ出さない（ワーカーはログを書かない）。

## 送信（`HttpPushSender`）

- `POST <endpoint>`、本文なし（`Content-Length: 0`）。`Authorization: vapid t=<JWT>, k=<公開鍵>`（JWT：`alg=ES256`・`aud`＝endpointのorigin・`exp`＝送信時刻＋1時間〔12時間以下〕・`sub`）、`TTL`（残り期限・最大600秒）、`Urgency: normal`。
- HttpClient：タイムアウト10秒・接続5秒、**リダイレクト不追従**、プロキシ・Cookie不使用、応答本文は読まない。
- **SSRF対策**：endpoint は登録時と同じ `PushDeviceRules` の許可規則（https・443・許可ホストの完全一致・IPリテラル／localhost不可）を**送信直前にも**検査し、さらに接続時に名前解決先アドレスを検査する（ループバック・プライベート・リンクローカル・CGNAT・マルチキャスト・予約・IPv4射影アドレスは接続しない＝許可ホストのDNSが内部を指しても遮断）。拒否は Permanent。
- 検査用にloopbackを許す規則は `tests/Sem.Notification.Checks` の中だけにあり、本番のDI登録（`ProductionPushEndpointPolicy` 固定）から到達できない（静的検査で確認）。
- 分類：2xx＝Accepted／404・410＝Gone／408・429・5xx・タイムアウト・接続失敗＝Transient／その他（400・401・403・413・3xxを含む）＝Permanent。呼び出し側のキャンセルだけは例外。

## 受付（任意通知の送信Tx）

`ManualNotificationService` の送信トランザクション（`BEGIN IMMEDIATE`）の最後に `ManualPushPlanner.AdmitAsync` を呼ぶ。

- `ManualNotificationPushActivation`（Id=1。**行が無ければOFF**）が `Enabled` のときだけ作る。OFFなら何も作らない＝**ON前に送られた通知は、後でONにしても遡及して送られない**（Admission は元の受付Txでしか作らない）。
- `Admission`：操作Id・Epoch（受付時点のActivationの値）・受付時刻・期限（受付＋600秒）。`Preparation`：宛先ごとに1行（有効な端末があれば `Prepared`＋端末数、無ければ `NoDevice`）。`Delivery`：受付時点で有効な端末（利用者の現在のSecurityStampと一致・セッション未失効）ごとに1行。`Delivery` は endpoint・鍵・SecurityStamp・セッションを複製せず、端末Idと**束縛の指紋**（SHA-256）だけを持つ。
- 受付Txがロールバックされれば何も作られない（操作・受信箱・宛先・Admission等が1つも残らない）。`ManualNotificationRecipient.PushState` は `Pending` のまま（DBのCHECK）。

## ワーカー（`NotificationWorker`）

1周期：(1) 期限切れの `Pending`→`Expired`、lease切れの `Claimed`→`Pending`（試行が上限なら `Failed`、期限切れなら `Expired`）→ (2) 期日の来た `Pending` を最大50件、1件ずつ条件付きUPDATEで claim（Claim＝乱数・lease＝120秒〔期限を超えない〕・Attempts＋1。同時に動く別ワーカーとは同じ行を取り合わず片方だけが成功）→ (3) トランザクションの外で最大20並列に再確認＋送信 → (4) **claim が一致する行だけ**を結果で確定（lease切れで他へ移っていれば何もしない）。

### 送信直前の再確認（満たさなければ送らず `Suppressed`／`Expired`）

期限内／Activation がONでAdmissionのEpochが現在値／宛先が受付時の受信者／利用者が有効かつメール確認済み／端末が存在し持ち主・束縛の指紋が受付時と一致／端末のSecurityStampが利用者の現在値と一致／セッション失効なし／`NotificationReader.IsVisible`（イベントが本人に見える。管理者はHiddenでも見える）。

### 結果と再試行

| 結果 | 遷移 |
|---|---|
| Accepted | `Accepted`（`ProviderAcceptedAt`）。受理＝Pushサービスが受け取っただけで、端末への到達・表示は保証しない |
| NotConfigured | 試行を消費せず1分後へ（`Pending`・Reason `NotConfigured`）。期限が来れば `Expired`（遅れて送らない） |
| Transient | 試行1〜4回目の後は1・5・15・60分後へ（`Pending`）。5回目の失敗は `Failed`（`RetryLimit`）。次の予定が期限（受付＋600秒）以後なら `Expired`（`RetryWindow`）。送信器の想定外の例外もここ |
| Permanent | `Failed`（再試行しない） |
| Gone | `Failed`（`Gone`）＋その端末行を削除（同じTx）。監査 `PushDeviceGone`（端末Idだけ） |

- **受付の期限は600秒**なので、実際に効く再試行は「即時→1分後→5分後」まで（15分・60分は表の上の仕様で、期限内には到達しない）。
- 結果不明（送信中に落ちた等）は lease切れで `Pending` に戻して再送する。受理の重複は起こり得る（exactly-onceは保証しない）。
- 停止（キャンセル）では確定せず、claim が残って lease切れで回復する。

## 未実装・要確認

- **Activation をONにする運用者の手段**：`--host-operator`（`setup-privileged`／`emergency-recovery`／`init-storage`）に該当コマンドは無い。本PRは実装しない。提案：`--host-operator push-activation --enable|--disable --confirm`（アプリ停止＋DB操作権限が認可。`ManualNotificationPushActivationOperation` に冪等キー・期待Epochを記録し、遷移ごとにEpochを増やす）。それまでは本番で常にOFF（Pushは送られない）。
- UIの文言：イベント詳細の「Push通知は送りません」等（`ProductUI/event-view.js`）は本PRでは変更していない。WP25 PR⑦で実挙動に合わせて更新した（[管理ルールのUI接続](PUSH-RULE-CONNECTION.ja.md#ui接続wp25-pr⑦)）。
- 開始通知（本人のON/OFFと管理者ルール）の予約配信（`EventPushDelivery`）：生成する側が未実装のため、本ワーカーは扱わない。

## ユーザー作業（未実施）

- 本番VAPID鍵の生成と保管：P-256の鍵ペアを生成し、秘密鍵をPKCS#8 PEMとして配置先のsecret（volume外の権限限定ファイル）に置き、公開鍵（base64url）を `SEM_PUSH_VAPID_PUBLIC_KEY` に設定する。秘密鍵・実endpointをリポジトリ・PR・Notion・ログへ出さない。
- 実端末での受信・表示・クリックの確認、実Pushサービス（FCM・Mozilla・Apple）への送信確認、公開環境・人の受入。

## 検査

- `tests/Sem.Notification.Checks`（`integration-checks` の専用step・2分上限）：偽の送信器と一時SQLiteで、受付（OFF＝何も作らない・ON＝Admission／Preparation／Delivery・冪等・ロールバック）、遡及なし、各結果の遷移、バックオフ・リトライ上限（決定的な時計）、lease回復・claim不一致、再確認の各条件（利用者停止・メール未確認・SecurityStamp・セッション失効・可視性・端末削除／差替え／持ち主変更・Activation OFF／Epoch変更・期限・Admission欠落）、並列の二重claim防止（3ワーカー×5反復）・1周期50件、監査・ログ・保存列に endpoint・鍵が出ないこと。`HttpPushSender` はloopbackの偽HTTPサーバーと合成鍵で、ヘッダー（VAPID形式・JWTの aud／exp／ES256署名の検証・TTL・Urgency）、payloadなし、各状態の分類、リダイレクト不追従、タイムアウト、キャンセル、NotConfigured（鍵なし・不一致・不正）、SSRF（IP・localhost・プライベート・非https・許可外ホスト・名前解決先が内部）の遮断。
- `scripts/authentication-source-checks.py` の WP25 PR⑤ ブロック（ログ・`Console` なし、HttpClientの設定、`TimeProvider`、payloadなし、`Program.cs` 無変更、外部送信は `HttpPushSender` だけ）。
