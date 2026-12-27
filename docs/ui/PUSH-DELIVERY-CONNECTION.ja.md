# Push配信の接続

> **T71 PR③b（本文）**：下の「payloadなし」の記述は PR⑤・⑧・⑨の時点のもの。現在は、任意通知・開催・準備・開始の送信直前に、ワーカーが端末行の保護済みの鍵を `PushDeviceService.OpenProtected` で復号し、サーバーの固定の種類別文（`PushMessageContent.ForKind`。イベント名・利用者名・Id・URL を含まない）を暗号化して載せる（`NotificationWorker.Content.cs`）。復号できない・暗号化が使えない・種類が未知なら本文なしで送る（固定の汎用文が出る。端末行も配信の状態も変えない）。鍵と平文は送信1回分だけで、送信後に消す。設計は [PUSH-PAYLOAD-ENCRYPTION-DESIGN](../runtime/PUSH-PAYLOAD-ENCRYPTION-DESIGN.ja.md) 11章。実Pushサービス・実ブラウザーでの表示は未確認（実機）。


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

## 予約と開催・準備通知（WP25 PR⑧）

管理ルール（[PUSH-RULE-CONNECTION](PUSH-RULE-CONNECTION.ja.md)。開催通知＝`OpeningReminder`／準備通知＝`SongPreparation`）がONのイベントについて、予約を照合して時刻にPushを送る。**サーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない）。休眠していた `NotificationScheduleStates`／`NotificationReservations`／`EventPushDeliveries` を使う。`EventPushRules` は読むだけ（書く経路は `EventPushRuleService` のみ）。**本物のPushサービスへは送らない**（検査は偽の送信器）。

| 部品 | 内容 |
|---|---|
| `Runtime/Delivery/NotificationScheduler.cs` | 予約の照合・差分更新と、Due の予約の配信行の展開。`NotificationWorker.RunOnceAsync` の先頭で呼ぶ（既存の周期30秒。新しいタイマーなし） |
| `Runtime/Delivery/NotificationWorker.Scheduled.cs` | `EventPushDelivery` の claim／lease／送信直前の再確認／確定（任意通知と同じ流儀の `partial`） |

### 通知する時刻

| 通知 | 起点 | 送る時刻 |
|---|---|---|
| 開催通知（予約Id `opening`） | 開場日時（なければ開始） | 起点の120分前（Basis `OpensAt`／`Start`） |
| 準備通知（予約Id `prep:{行Id}`。曲だけ） | 直前パート（開場を除くタイムテーブルの直前の行）の**実開始の記録** | 記録された時刻＝そのとき（Basis `PreviousStart`。記録までは `WaitingActual`。時刻は持たない） |
| 準備通知（直前パートが無い曲） | その曲の準備開始 | 準備開始の10分前（Basis `PrepStart`） |

### 予約の照合（決定的・イベントごとにBEGIN IMMEDIATEの1Tx）

1. 対象イベント＝ルールがONのイベント、または取消されていない予約があるイベント（上限200件／周期）。ルールがすべてOFFで予約も無ければ**何も作らない**（新規ルールはOFF）。
2. 現在のタイムテーブル（`NotificationReader.LoadTimetableAsync`）と進行の実開始（`ProgressMarks` の `Start`）から「あるべき予約」を計算し、既存の予約と差分更新する（種別・対象・起点・時刻・状態のどれかが変われば版+1。`Planned` ↔ `Due` は時刻だけで進む）。同じ入力＝同じ予約（重複しない・並列ワーカーも同じ結果）。予約の指紋 `SourceFingerprint`＝予約の内容（種別・対象・起点・時刻）のSHA-256。予定が変われば指紋が変わる。
3. **有効化前を遡及しない**：期日が `ArmedAt` より前の予定、`ArmedAt` より前（または有効化時の進行版以前）の実開始を起点にする準備通知は、予約自体を作らない。ルールをOFFにして再度ONにしても、過ぎた期日の予定は送らない。
4. 取消（`Cancelled`）の理由は既存のCHECKに合わせ2種：`TargetStarted`＝開催（開場／開始）に達した・対象の曲が始まった・開催の終了から24時間後、`PartRemoved`＝対象が無くなった（ルールOFF・パートの削除・有効化前・対象外になった）。再び対象になれば同じ予約が `Planned`／`Due` へ戻る。
5. 予約・ルールと食い違う `Pending` の配信（指紋・RuleVersion・予約がDueでない）は `Cancelled`（`Error`＝`Changed`）。

### 配信の展開

予約が `Due` で期限内のとき、受信対象×有効な端末ごとに `EventPushDelivery` を作る（一意索引 `EventId, EntryId, UserId, DeviceId`。`EntryId`＝予約Id。Idは決定的ハッシュ）。

- 受信対象（仮判断）：開催通知＝そのイベントの現在の参加登録者（削除されていない曲・パートの演奏登録者、または観覧者）、準備通知＝**その曲の演奏登録者**。いずれも有効（Enabled）・メール確認済みで、`NotificationReader.IsVisible`（イベントが本人に見える）を満たす人。端末は受付時と同じ条件（SecurityStampが利用者と一致・セッション未失効）。
- 期限：開催通知＝期日＋60分（開場／開始より後にはしない）、準備通知＝期日＋10分。期限を過ぎた予約は配信を作らず、作った行も `Cancelled`（`Expired`）にする（遅れて送らない）。
- 受理済み・失敗の行は予定が変わっても作り直さない（二重に送らない）。予定が変わって取消された未送信の行だけ、新しい予定で `Pending` へ戻す。

### 送信と再確認

`NotificationWorker` の既存方式（最大50件・20並列・lease120秒・条件付きUPDATEのclaim）。Status は `Pending`／`Sending`／`Accepted`／`Cancelled`／`Failed`、理由は `Error` の固定語。

- 送信直前の再確認（満たさなければ送らず `Cancelled`）：期限内（`Expired`）／ルールがONでRuleVersion一致（`Rule`）／予約が`Due`で指紋一致（`Changed`）／利用者が有効・メール確認済み（`User`）／端末が存在（`NoDevice`）・持ち主と束縛の指紋が一致（`DeviceChanged`）／SecurityStamp一致（`Stamp`）／セッション失効なし（`Session`）／`IsVisible`（`NotVisible`）／現在も受信対象（`Recipient`）。
- 結果：Accepted＝`Accepted`／NotConfigured＝試行を消費せず1分後（成功にしない）／Transient＝1・5・15・60分後（試行5回で `Failed`。次の予定が期限以後なら `Cancelled`＝`RetryWindow`。開催通知の期限は60分なので実際は4回目で打ち切り、準備通知は10分なので2回程度）／Permanent＝`Failed`／Gone＝`Failed`＋端末行を削除（監査 `PushDeviceGone`）。
- **全体の送信ゲート**：任意通知の全体設定（`ManualNotificationPushActivation`）は**任意通知のPushだけ**に関係し、開催・準備通知は参照しない。送信は同じ `IPushSender` を通り、VAPID設定が無い（`DisabledPushSender`）間は常に NotConfigured＝**成功扱いにしない**（配信は `Pending` のまま期限で `Cancelled`）。
- payloadなし（PR⑤と同じ）。endpoint・鍵・宛先をログ・監査・保存列へ出さない（予約・配信は監査行を増やさない）。時刻は `TimeProvider` だけ。

### 検査

`tests/Sem.Notification.Checks/SchedulerChecks.cs`（FakeClock・偽の送信器・一時SQLite）：OFF＝何も作らない／開場あり・なしの時刻／Planned→Due→送信・再送なし／有効化前の遡及なし（期日・実開始。ON後に変わった予定は対象）／ルールOFFで予約・未送信の配信を取消・再ONでも遡及なし／予定変更で再計算・古い配信の取消・受理済みは再送しない／準備通知（直前なし＝10分前、直前あり＝実開始が起点、宛先はその曲の演奏者、始まったら取消）／パート削除・直前の変更／再確認での抑止（利用者停止・メール未確認・SecurityStamp・セッション失効・可視性・受信対象外・端末削除・差替え・指紋・期限）／結果の遷移・バックオフ・Gone／DisabledPushSender／4並列ワーカーでの重複なし／決定的／監査・ログ・保存列の秘密。

## 本人の開始通知の配信（PR⑨）

本人が `PartStartPreference.Enabled` をONにしたパート（曲・進行・開場）の**実開始**（進行の実開始の記録）を、その本人の端末へPushで知らせる。**サーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない）。休眠していた `EventPushDelivery`（`Kind=PartStart`）と、PR③⑤で保存する `PartStartPreference`（`ArmedAt`／`ArmedProgressVersion`／`Version`）を使う。設定の既定はOFF。

| 部品 | 内容 |
|---|---|
| `Runtime/Delivery/StartNotificationScheduler.cs` | 照合と配信行の展開。`NotificationWorker.RunOnceAsync` で `NotificationScheduler.RunAsync`（PR⑧）の直後に呼ぶ（既存の周期30秒。新しいタイマーなし） |
| `Runtime/Delivery/NotificationWorker.Start.cs` | `Kind=PartStart` の送信直前の再確認（`VerifyStartAsync`）。claim／lease／送信／確定は PR⑧ の `NotificationWorker.Scheduled.cs` と共通（`ScheduledKinds` に `PartStart` を加え、`VerifyScheduledAsync` が分岐する） |

### 起点と遡及の防止

- 起点は**実開始の記録**（`ProgressMarks` の `Point=Start`）。予定時刻・タイムテーブル上の開始では送らない（予定を過ぎても記録が無ければ送らない）。予約表（`NotificationReservations`）は使わない（予定ではなく記録が起点のため）。
- 送る条件（すべて）：設定が `Enabled`・パートが現在のタイムテーブルにある・実開始の時刻 ≥ `ArmedAt`・現在の進行の版 > `ArmedProgressVersion`（進行の行が無いときにONにした設定は `null`＝0扱い）。ONにする前に始まったパートは遡及して送らない。OFF→再ONでも、再ONの時点（新しい `ArmedAt`）より前の実開始は送らない。
- 確定成功分だけ：実開始の記録がコミットされた後に、別のトランザクションで読む（未確定の記録を読まない）。

### 照合と展開（イベントごとにBEGIN IMMEDIATEの1Tx）

1. 対象イベント＝期限内の実開始があるパートに本人がONを付けているイベント、または未送信（`Pending`）の開始通知があるイベント（上限200件／周期）。設定が無い・OFFのイベントには何も作らない。
2. 設定・実開始の記録と食い違う `Pending` の配信（OFFにした・パートが無くなった・設定の版や実開始の記録が変わった）を `Cancelled`（`Error`＝`Changed`）にする。
3. 期限内（実開始＋300秒）の通知だけ、**設定した本人だけ**の有効な端末ごとに配信を作る（一意索引 `EventId, EntryId, UserId, DeviceId`。`EntryId`＝`start:{パートId}`・`RuleVersion`＝設定の `Version`・`SourceFingerprint`＝イベント・パート・本人・実開始の時刻のハッシュ・Idは決定的ハッシュ）。端末は SecurityStamp 一致・セッション失効なし。他人の設定の行は、その本人の端末への配信を作る目的でだけ読み、他人の端末へは展開しない。
4. 実開始の記録が変わって取消された未送信の行だけ、新しい記録（期限内）で `Pending` へ戻す。受理済み・失敗の行は作り直さない（二重に送らない）。

### 期限（根拠）

実開始を知らせる通知は遅れると意味を失うため、期限は**実開始の記録から5分**（`StartNotificationScheduler.WindowSeconds`）。周期30秒で即時に送り、失敗時の再試行は1分後までが期限内（次の5分後は期限以後のため `Cancelled`＝`RetryWindow`）。期限を過ぎてから照合が動いても配信を作らない（遅れて送らない）。

### 送信直前の再確認（満たさなければ送らず `Cancelled`）

期限内（`Expired`）／本人の設定がまだONで版が一致（`Preference`）／利用者が有効・メール確認済み（`User`）／`IsVisible`（`NotVisible`）／ON後の実開始が記録済みで指紋が一致（`Changed`）／パートが現在もある（`Part`）／端末が存在（`NoDevice`）・持ち主と束縛の指紋が一致（`DeviceChanged`）／SecurityStamp一致（`Stamp`）／セッション失効なし（`Session`）。読む設定は本人の行だけ。結果の遷移・全体の送信ゲート（VAPID未設定＝`DisabledPushSender` の間は常に NotConfigured＝成功にしない）・payloadなし・ログ／監査に endpoint・鍵を出さない点は PR⑤⑧ と同じ。開始通知は監査行を増やさない。

### 検査

`tests/Sem.Notification.Checks/StartDeliveryChecks.cs`（FakeClock・偽の送信器・一時SQLite。設定は製品の `StartNotificationService` で保存）：既定OFF＝何も作らない／ON後の実開始だけ送る・実開始前（予定のみ）は送らない／ON前の実開始は遡及しない（時刻の条件・進行の版の条件を別々に検査。OFF→再ONも）／OFF・パート削除・実開始の記録の変更で未送信を取消／受信者は本人の端末だけ（他人・端末なし・別パートのONへ送らない。端末の持ち主が違えば送らない）／再確認の各条件（利用者停止・メール未確認・SecurityStamp・セッション失効・可視性・端末削除・endpoint差替え・設定OFF・設定の版・実開始・パート。設定・パートは照合を空振りさせて送信直前の再確認だけで検査）／期限切れ・遅れて送らない・VAPID未設定は成功にしない・結果ごとの遷移／4ワーカー同時でも1端末1回／同じ入力から同じ配信（端末Idの順序に依らない比較）／endpoint・鍵がログ・保存列・監査に出ない。遡及防止の2条件（`ArmedAt`・進行の版）をそれぞれ外すと検査が失敗することを確認済み。

## 登録・解除メール（PR⑩）

同じ `NotificationWorker.RunOnceAsync` の周期の末尾（`NotificationWorker.Mail.cs`）で、登録・解除メール（`BusinessNotifications`）も同じ流儀（claim／lease／再確認／確定）で送る。送信口は `IPushSender` ではなく `ISemEmailSender`。詳細は [登録・解除メールの接続](BUSINESS-MAIL-CONNECTION.ja.md)。Pushの端末・VAPID設定とは独立（SMTP未設定でもPushは送れ、VAPID未設定でもメールは送れる）。

## 未実装・要確認

- **Activation をONにする運用者の手段**：全体管理者がアプリ内APIでON/OFFできる（[任意通知Pushの全体スイッチ](MANUAL-PUSH-ACTIVATION-CONNECTION.ja.md)。`GET／POST /api/ui/admin/manual-push`。冪等キー・期待Epochを `ManualNotificationPushActivationOperation` に記録し、遷移ごとにEpochを増やす）。当初案の `--host-operator push-activation --enable|--disable --confirm` は**不要になった**（実装しない）。UIは次のPR。それまで（行が無い間）は常にOFF（Pushは送られない）。OFFにしても送信直前の再確認を通過して送信中の最大数件は止まらない可能性がある。
> **廃止（VAPIDの有無で決まる方式へ変更）**：この節の全体スイッチ（API・画面）は廃止した。現行は [サービス全体のPush配信（VAPIDの有無）](MANUAL-PUSH-ACTIVATION-CONNECTION.ja.md) を参照。
- UIの文言：イベント詳細の「Push通知は送りません」等（`ProductUI/event-view.js`）は本PRでは変更していない。WP25 PR⑦で実挙動に合わせて更新した（[管理ルールのUI接続](PUSH-RULE-CONNECTION.ja.md#ui接続wp25-pr⑦)）。
- 開始通知（`PartStart`。本人のON/OFF）の配信：PR⑨で接続済み（上記）。実Pushサービスへの送信・端末での表示は未確認。
- UIの文言（`ProductUI/notification-view.js`・`event-view.js`）：WP25のUI文言更新PR（UIのみ）で実挙動に合わせて更新した（ONにした後の実開始から5分以内・開催準備は予約に基づく・端末登録とサーバーの送信設定がある場合だけ・到達は保証されない）。
- 準備通知の「直前パート」（仮判断）：開場を除く直前の行（曲または進行）。受信対象は準備する曲の演奏登録者。開催通知は参加登録者全員。

## ユーザー作業（未実施）

- 本番VAPID鍵の生成と保管：P-256の鍵ペアを生成し、秘密鍵をPKCS#8 PEMとして配置先のsecret（volume外の権限限定ファイル）に置き、公開鍵（base64url）を `SEM_PUSH_VAPID_PUBLIC_KEY` に設定する。秘密鍵・実endpointをリポジトリ・PR・Notion・ログへ出さない。
- 実端末での受信・表示・クリックの確認、実Pushサービス（FCM・Mozilla・Apple）への送信確認、公開環境・人の受入。

## 検査

- `tests/Sem.Notification.Checks`（`integration-checks` の専用step・2分上限）：偽の送信器と一時SQLiteで、受付（OFF＝何も作らない・ON＝Admission／Preparation／Delivery・冪等・ロールバック）、遡及なし、各結果の遷移、バックオフ・リトライ上限（決定的な時計）、lease回復・claim不一致、再確認の各条件（利用者停止・メール未確認・SecurityStamp・セッション失効・可視性・端末削除／差替え／持ち主変更・Activation OFF／Epoch変更・期限・Admission欠落）、並列の二重claim防止（3ワーカー×5反復）・1周期50件、監査・ログ・保存列に endpoint・鍵が出ないこと。`HttpPushSender` はloopbackの偽HTTPサーバーと合成鍵で、ヘッダー（VAPID形式・JWTの aud／exp／ES256署名の検証・TTL・Urgency）、payloadなし、各状態の分類、リダイレクト不追従、タイムアウト、キャンセル、NotConfigured（鍵なし・不一致・不正）、SSRF（IP・localhost・プライベート・非https・許可外ホスト・名前解決先が内部）の遮断。
- `scripts/authentication-source-checks.py` の WP25 PR⑤ ブロック（ログ・`Console` なし、HttpClientの設定、`TimeProvider`、payloadなし、`Program.cs` 無変更、外部送信は `HttpPushSender` だけ）。
