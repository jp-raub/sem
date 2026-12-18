# 参加者への任意通知に「メール」を送付方法として加える設計（T58）

管理者の任意通知（`POST /api/ui/events/{id}/notifications/manual`）に、送付方法として **メール** を加える設計。送付方法は **メール／Push／両方**（既定は両方）で、**受信箱へは常に配信する**（確定回答 Q14=A）。強制送付をサブメニューへ移し、対象人数の入力確認を加えるのは後続の T59（Q13=A）で、本書は T59 との境界だけを決める。

表記：**【事実】** は読んだファイル・要件の記述そのもの（`ファイル:行` は main `72cbe96` 時点）。**【推測】** はコードから導いたが実行で確かめていないこと。**【提案】** は本書で決める案。本書の作成で実行したのは、ファイルの読取・`grep`・`git log` と、Notion の要件ページ・ダッシュボードの読取だけで、ビルド・検査は実行していない。

---

## 1. 要件と現行実装の事実

### 1.1 要件（出典つき）

| 出典 | 内容 |
|---|---|
| 要件 F13「管理者の任意通知」【事実】 | 送付方法はメール・Push・両方から選べる（既定は両方）。受信箱へは常に配信して記録を残す。**通常はオプトアウトした利用者へは送らない。** 通知送付ボタンのサブメニューに「強制送付」を設け、オプトアウトの利用者へも送られる旨と対象人数（オプトアウト者を含む）を表示し、同じ人数を入力しないと送信できない確認にする。強制送付は操作理由の記録対象 |
| 要件 F13「通知モデル」【事実】 | メールと Push を独立に有効化できる。**メールはオプトイン、Push はオプトアウト** |
| 要件 F11【事実】 | 任意通知は演奏／観覧のユニーク参加者が対象。Push は件名等の最小情報とボックス遷移を案内し、本文は本人認証・宛先認可後に表示する。オプトアウトした宛先へは送らず、送った扱い（Sent）にしない。送信記録は保持日数に従い削除する |
| 要件 N04【事実】 | メール・Push の受理を受信・閲覧保証としない。exactly-once を約束しない |
| `NOTIFICATION-INVENTORY.ja.md:18,28`【事実】 | 任意通知の行は「オプトアウトには通常送らない。強制は理由記録」。T58 は「メール／Push／両方（既定は両方）。受信箱は常に配信」 |
| `NOTIFICATION-INVENTORY.ja.md:32-39`・`NOTIFICATION-CHANNELS-DESIGN.ja.md:3`【事実】 | 利用者が設定できる事柄は開催・曲準備・曲開始の3種類だけ。任意通知は利用者の（イベントごとの）設定に含めず、送付方法は管理者が選ぶ案（Q20=A で採用されたと `NOTIFICATION-CHANNELS-DESIGN` が記す） |
| 確定回答 Q14=A（依頼文）【事実】 | 受信箱は常に配信。メールと Push の有無を選ぶ。既定は両方 |
| 確定回答 Q13=A（依頼文）【事実】 | 強制送付はサブメニュー＋対象人数（オプトアウト者を含む）の入力確認（T59） |

### 1.2 現行実装（任意通知）

- **入力**【事実】：`ManualNotificationRules.ParseSend`（`ManualNotificationService.cs:69-97`）。必須 `title`・`body`・`requestId`、任意 `pushMode`（`off`／`on`／`force`、省略＝`on`）、`forceReason`（`force` のときだけ必須）。それ以外の項目は 400 `body`。
- **冪等の正規形**【事実】：`Canonical`（同 `:124-130`）。`on` は旧3要素 `[eventId,title,body]`、`off` は `[…,"off"]`、`force` は `[…,"force",reason]`。監査Id＝`mnt:`＋H(操作者|イベント|requestId)＋`:`＋H(正規形)、操作Id＝`mno:`＋H(同上)（同 `:117,231-238`）。
- **宛先**【事実】：`RecipientsAsync`（同 `:142-153`）。現在の演奏登録者（削除されていない曲・パート定義）＋観覧者のうち、有効・メール確認済み。上限 1000（`InboxNotifications.ManualRecipientMax`、`InboxNotifications.cs:16`）。
- **送信トランザクション**【事実】：`SendCoreAsync`（同 `:225-283`）。BEGIN IMMEDIATE の中で、権限再確認 → 冪等照合 → 強制の流量（`:248-256`。1管理者24時間に3回、`mrb:` は数えない）→ 宛先確定 → 操作行＋監査 → 受信箱（`InboxNotifications.AddAsync`）→ 宛先行（`ManualNotificationRecipient`。Id＝受信箱のメッセージId）→ Push受付（`ManualPushPlanner.AdmitAsync`、`:280`）。途中失敗は全体を巻き戻す。
- **応答**【事実】：作成は `{id, recipientCount, sentAt, pushMode, pushAdmitted}`（`ManualNotificationEndpoints.cs:119`）、履歴の各行は `{id,title,body,recipientCount,sentAt,pushMode,pushAdmitted}`＋`truncated`（同 `:133-137`）。履歴は `mrb:` の操作を除く（`ManualNotificationService.cs:191`）。
- **メールは今は送らない**【事実】：`ManualNotificationService.cs` に `OutgoingEmail` の生成は無い。UI の成功文は「…メールは送っていません。」（`ProductUI/event-view.js:2078`）、確認モーダルは「メールは送りません」（`scripts/manual-notification-browser.cjs:154` が検査）。
- **保存モデル**【事実】：`ManualNotificationOperation`（`Models/Core/ManualNotifications.cs:11-26`。`Subject`・`Body`・`PushMode`・`ForceReason` を持つ）、`ManualNotificationRecipient`（同 `:28-36`）。CHECK は `ApplicationDbContext.cs:214-229`。

### 1.3 現行実装（Push の受付・送信直前の判断）

- `ManualPushPlanner.AdmitAsync`（`ManualPushPlanner.cs:38-48`）【事実】：`Off` なら何もしない。全体スイッチ（`ManualNotificationPushActivation`）が OFF なら何もしない。ON なら Admission（期限600秒）→ `PrepareAsync`（`:61-`）で宛先ごとの Preparation（`OptedOut`／`NoDevice`／`Prepared`）と端末ごとの Delivery。`Forced` はオプトアウト（`UserNotificationPreference.ManualPushOptedOut`）を無視。
- `ManualPushPlanner.AdmitRollbackAsync`（同 `:55-59`）【事実】：`mrb:` の操作Idだけを受け付け、全体スイッチ・Admission を見ない強制Push（T57、Q26=B）。
- `NotificationWorker.VerifyAsync`（`NotificationWorker.cs:140-175`）【事実】：`mrb:` だけ全体スイッチ・Admission・表示権限を見ない。それ以外は従来どおり（スイッチ／Epoch → `ModeOff` → 期限 → 利用者 → オプトアウト〔強制かつ強制者が今も権限ありなら無視〕→ 端末 → 表示権限）。

### 1.4 現行実装（メール配信の既存の流儀）

- **開催・準備・開始のメール** `EventMailDeliveries`（`NotificationWorker.EventMail.cs`）【事実】：期限切れ・lease切れの整理 → Pending を最大20件、1件ずつ条件付きUPDATEで claim（Sending・乱数Claim・lease120秒〔期限を超えない〕・Attempts＋1）→ トランザクションの外で最大5並列に送信直前の再確認＋送信 → claim が一致する行だけ確定（`:19-100`）。宛先メールは保存せず、送信時点の確認済みアドレスへ。本人のイベント設定でメールが**送信時点でも** ON であることを再確認（`:102-`）。
- **ロールバックの知らせのメール** `EventRollbackMails`（`NotificationWorker.RollbackMail.cs`）【事実】：同じ流儀。強制のため本人の設定・全体スイッチを見ない（`:8-16`、`storage-source-checks.py:199` が固定）。期限は実行から24時間（`EventRollbackRunner.cs:56`）。行の作成は実行トランザクションの SAVEPOINT 内の生SQL（`EventRollbackRunner.cs:353`）。表は `(OperationId, UserId)` の一意索引で重複防止、宛先・件名・本文・理由・操作者の列を持たない（`CoreModels.cs` の `EventRollbackMail`、`storage-source-checks.py:181-186`）。
- **結果の扱い（両者共通）**【事実】：Accepted＝Sent／NotConfigured＝試行を消費せず1分後へ（成功にしない。期限で Cancelled＝`Expired`）／Transient＝1・5・15・60分後に再試行（5回で Failed＝`RetryLimit`、期限超えは Cancelled＝`RetryWindow`）／Permanent＝Failed。Message-ID は配信行のIdから一定（`SemMessageId.For`）。
- **保持日数削除**【事実】：`NotificationWorker.Retention.cs:24-41,62-74`。完了状態（Sent／Cancelled／Failed）かつ `Expires <= cutoff` を各表500件まで削除。操作記録・Admission・Preparation は消さない（同 `:12`）。
- **バックアップの復元**【事実】：`BackupRestorer.cs:340-345` が未送信のメール・Push を `Cancelled`／`Suppressed` にする（復元後に送らない）。
- **イベント単位スナップショット**【事実】：`EventSnapshotCatalog.cs:55,57` で配信表・任意通知の表は `Sent`（戻さない）に分類。分類漏れは `Unclassified` が検出する（同 `:64-69`）。
- **業務メール** `BusinessNotifications`（`BusinessMail.cs:12-60`）【事実】：宛先・内容を Data Protection の `ProtectedPayload` に保存する別方式。本書では採らない（理由は 3.2）。
- **メール文面テンプレート**（T30）【事実】：`MailTemplateCatalog`（`Delivery/MailTemplate.cs:129-191`）は業務通知8種＋編集不可5種。任意通知もロールバックの知らせも定義表に無い。`MAIL-TEMPLATE-PLACEHOLDERS.ja.md:54-55` は「任意通知のメールは存在しない」と記す。

### 1.5 現行実装（メールのオプトイン）

- `UserEventNotificationDefault`／`EventNotificationSetting`（`Models/Core/PartStartPreferences.cs:20-34`）【事実】：開催・準備・開始 × Push・メールの6値。メールの既定は3種類とも OFF。開催・準備のメールの宛先は「該当のメールが ON の行がある人」（`NotificationScheduler.MailRecipientsAsync`、`NotificationScheduler.cs:214-221`）。**任意通知用のメールの値は無い。**
- `UserNotificationPreference`（同 `:14-16`）【事実】：`ManualPushOptedOut`（任意通知の Push を受け取らない）と `DailyDigestOptedOut`。行なし＝受け取る（オプトアウト型）。CHECK `CK_UserNotificationPreference_Flags`（`ApplicationDbContext.cs:330`）。入力は `expectedVersion`・`manualPushOptedOut`・`dailyDigestOptedOut` のちょうど3項目（`NotificationPreferenceService.cs:17-32`）。

### 1.6 UI の厳密な形の検査（後方互換に効く事実）

- `ProductUI/event-view.js` の履歴検査は `ckKeys(x,'body,id,pushAdmitted,pushMode,recipientCount,sentAt,title')`、作成応答の検査は `nxSentOk`（`ckKeys(b,'id,pushAdmitted,pushMode,recipientCount,sentAt')`、`:1949-1951`）で、**項目が1つでも増えると読取失敗・成功扱いしない**【事実】。
- したがって**サーバーの応答に項目を足す変更は、UI の更新と同じPRでなければ、既存の画面が壊れる**【推測：コードから確実】。8章のPR分割はこれに合わせる。

---

## 2. 送付方法の選択：API契約の変更【提案】

### 2.1 本文の追加項目

`POST /api/ui/events/{id}/notifications/manual` の本文に、省略可能な **`mail`**（真偽）を足す。`pushMode` は意味を変えない。

| 項目 | 内容 |
|---|---|
| `mail` | 省略可。`true`＝メールでも送る、`false`＝送らない。**省略は `false`**（旧形式の本文・既存の冪等キーと同じ結果）。真偽以外（文字列・null・数値）は 400 `mail` |
| `pushMode` | 従来どおり `off`／`on`／`force`（省略＝`on`） |

画面の送付方法と本文の対応：

| 画面の選択 | 本文 |
|---|---|
| **両方（既定）** | `mail:true, pushMode:"on"` |
| メール | `mail:true, pushMode:"off"` |
| Push | `mail:false, pushMode:"on"`（`mail` を省略しても同じ） |
| 受信箱のみ（Q42 の回答による） | `mail:false, pushMode:"off"` |

- 「既定は両方」は**画面の既定**で満たす。API の省略を `true` にしないのは、(1) 旧形式の本文で同じ `requestId` を再送したときに別内容（409）や結果の変化を起こさないため、(2) `pushMode` 省略＝`on` と同じく「省略＝従来の結果」で揃えるため【私の判断】。
- 受信箱は `mail`・`pushMode` に関わらず常に配信（現行どおり）。
- `pushMode:"force"` の意味は T58 では変えない（**Push だけ**の強制）。メールの強制は T59（Q44）。

### 2.2 冪等の正規形

`mail` が省略または `false` のときは**現行の正規形のまま**（既存のキーと互換）。`true` のときだけ末尾に `"mail"` を足す。

| `pushMode` | `mail` 省略／false | `mail:true` |
|---|---|---|
| on | `[e,t,b]`（旧形式） | `[e,t,b,"on","mail"]` |
| off | `[e,t,b,"off"]` | `[e,t,b,"off","mail"]` |
| force | `[e,t,b,"force",reason]` | `[e,t,b,"force",reason,"mail"]` |

要素数・並びがすべて異なるので、既存のキーと衝突しない【推測：JSON配列の直列化から確実】。同じ `requestId` で `mail` だけを変えた再送は 409 `requestId`（現行の規則のまま）。

### 2.3 応答・履歴

- 作成応答に `mail`（真偽。**メールの受付を作ったか**）を足す：`{id, recipientCount, sentAt, pushMode, pushAdmitted, mail}`。再送（冪等）も同じ値。
- 履歴の各行にも `mail` を足す。`mrb:` は従来どおり除外。
- `mail:true` は「受け付けた」だけで、**誰に届いたか・何人に送るかは返さない**（Push のオプトアウト人数を出さない現行の判断〔`MANUAL-PUSH-MODE-CONNECTION.ja.md`「流量制限」節〕と揃える。T59 で対象人数を出すのは別の値で、2.5）。
- 1.6 のとおり、応答の項目追加は UI の更新と**同じPR**（8章の PR-4）で行う。それまでのPR（PR-3）では応答の形を変えない。

### 2.4 変えないもの

- 順序（クエリ → 境界 → セッション → 流量 → 権限 → 入力 → 書込み）、エラー語、上限（宛先1000・件名80・本文2000）、ユーザー別の送信枠（`ManualNotificationUserPermitLimit`）、強制の流量（24時間3回）、監査（`ManualNotificationSent` に種別とイベントIDだけ。`mail` も書かない）。

### 2.5 プレビュー

`POST …/manual/preview` は変えない（`{recipientCount, recipientMax}`）。`recipientCount` は宛先全員（オプトアウト者・メール未オプトインを含む）の人数で、T59 の「対象人数（オプトアウト者を含む）」はこの値をそのまま使える【推測】。

---

## 3. メール配信のデータモデルと migration【提案】

### 3.1 新表（2つ）

**(a) `ManualNotificationMailAdmissions`**（操作ごと1行。保持日数では消さない）

| 列 | 内容 |
|---|---|
| `OperationId`（主キー、64＋4字） | `ManualNotificationOperations(Id)` への FK（Restrict）。`mno:` だけ（CHECK `substr(OperationId,1,4)='mno:'`） |
| `Mode` | `'On'`／`'Forced'`（CHECK）。T58 では常に `'On'`。`'Forced'` は T59（Q44=A のとき）のために先に許可しておく（前例：T57 PR③b が PR⑤ の状態値を先に CHECK へ入れた） |
| `AcceptedAt`・`ExpiresAt` | Unix秒。`ExpiresAt = AcceptedAt + 24時間`（CHECK で `ExpiresAt > AcceptedAt`） |

用途：履歴・作成応答の `mail`、冪等再送の結果。`PushAdmissions` と同じ役割で、配信行（b）が保持日数で消えても「メールを選んだ」記録が残る。

**(b) `ManualNotificationMailDeliveries`**（宛先ごと1行。保持日数で消す）

| 列 | 内容 |
|---|---|
| `RecipientId`（主キー、64字） | `ManualNotificationRecipients(Id)` への FK（Restrict）。受信箱のメッセージIdと同じ値。**主キーなので同じ宛先へ二重に行を作れない**（重複防止） |
| `Due`・`Expires` | 期日（受付時刻）と期限（Admission の `ExpiresAt`） |
| `Status` | `Pending`／`Sending`／`Sent`／`Cancelled`／`Failed`（`EventRollbackMails` と同じ CHECK） |
| `Attempts`（0〜5）・`Claim`・`LeaseUntil`・`SentAt`・`Error`（固定語・32字） | `EventRollbackMails` と同じ意味と CHECK（Sending のときだけ Claim・LeaseUntil、Sent のときだけ SentAt） |

索引：`(Status, Due)`。操作・利用者・イベントは `RecipientId` から `ManualNotificationRecipients` を引いて得る（列を複製しない＝食い違いを作らない）。

**持たない列**：宛先メール・件名・本文・理由・操作者・保護済みペイロード（`EventRollbackMails` と同じ。`storage-source-checks.py:185` の禁止語の流儀）。件名・本文は送信時に `ManualNotificationOperations.Subject`／`Body`（受付時に固定済み・不変）から組み立てる。

### 3.2 既存表の流用をしない理由【私の判断】

- `EventMailDeliveries` は `(EventId, EntryId, UserId)` と予約の指紋・ルール版を前提にした表で、送信直前の再確認もルール・予約に結び付いている（`NotificationWorker.EventMail.cs:102-`）。任意通知の行を入れると判定に分岐が増え、開催・準備・開始の規則に手を入れることになる。
- `EventRollbackMails` は `EventRollbackOperations(Id)` への FK を持ち、強制（本人の設定を見ない）を検査で固定している（`storage-source-checks.py:196-199`）。任意通知は本人の設定を見るので混ぜられない。
- `BusinessNotifications` の保護ペイロード方式は、本文の複製を作る。任意通知の本文はすでに操作行にあるので、複製は要らない。
- `ManualNotificationOperations` に列を足す案（`MailMode`）は、CHECK の追加で表の作り直し（rebuild）になる（前例 `AddNotificationPreferences` が同表を rebuild。`migration-classes.json`）【事実】。表の作り直しは参照される側の表で危険が大きく、ロールバックの知らせ（`EventRollbackNotice.cs:63-67`）も同表へ書くので、新表の追加だけにする。

### 3.3 受付（送信トランザクションの中）

`SendCoreAsync` の Push 受付（`ManualPushPlanner.AdmitAsync`）の**後**に、新しい `ManualMailPlanner.AdmitAsync(db, operationId, recipients, mail, now, ct)` を1回呼ぶ（同じ BEGIN IMMEDIATE・同じコミット。失敗は全体を巻き戻す）。

1. `mail` が false なら何もしない。
2. Admission を1行作る（`Mode='On'`）。
3. 宛先（確定済みの `recipients`）のうち、**受付時点でメールの受け取りが有効な人**（4章。Q41 の回答で決まる）かつ有効・メール確認済みで、アドレスがあり制御文字を含まない人だけに、配信行を `Pending` で作る。該当0人でも Admission は作る（「メールを選んだが、受け取る人がいなかった」を成功の受付として残す。配信行0は失敗ではない）。
4. 宛先メールは読み取るだけで保存しない。

サービス本体（`ManualNotificationService.cs`）は配信表を直接触らない（Push と同じく Planner 経由。`authentication-source-checks.py:1994` が `ManualNotificationPush` の直書きを禁じている流儀に `ManualNotificationMail` も加える）。

### 3.4 送信（ワーカー）

`NotificationWorker.ManualMail.cs` を新設し、`RunOnceAsync` の末尾（`RunRollbackMailAsync` の後、`NotificationWorker.cs:68`）に `RunManualMailAsync` を足す。流儀は `EventRollbackMails` と同一：

- 整理：期限切れ Pending → Cancelled（`Expired`）、lease切れ Sending → 期限・試行回数に応じて Cancelled／Failed（`RetryLimit`）／Pending（`LeaseExpired`）。
- claim：Pending かつ `Due <= now < Expires`・`Attempts < 5` を最大20件、条件付きUPDATEで Sending（乱数Claim・lease120秒〔期限を超えない〕・Attempts＋1）。最大5並列。表ごとに別の Take なので、大量の任意通知メールが他の種類のメールを止めない【推測：各 `RunXAsync` が独立に20件取るため】。
- 送信直前の再確認（読取だけ。満たさなければ送らず Cancelled、理由は固定語）：
  1. 期限内（`Expired`）
  2. 宛先行・操作行がある（`Recipient`）。操作Idが `mno:` で始まる（`mrb:` には行が作られない設計だが、念のため `Recipient`）
  3. 利用者が有効・メール確認済みでアドレスがある（`User`）
  4. **送信時点でも**メールの受け取りが有効（`Recipient`。受付後に無効にした人へは送らない。Push の送信直前のオプトアウト再確認と同じ考え方）。T59 で `Mode='Forced'` を足す場合は、ここだけを「強制者が今も権限ありなら無視」に分岐する（Push の `ActorMayForceAsync` と同じ規則）
  5. イベントがあり、本人に見える（`NotificationReader.IsVisible`。`NotVisible`）。任意通知の Push の再確認と同じ（`NotificationWorker.cs:172-173`。`mrb:` の例外は持ち込まない）
- 結果の扱い（Accepted／NotConfigured／Transient／Permanent）・Message-ID（`SemMessageId.For("sem-manual-notification-mail", RecipientId)`）は 1.4 と同じ。SMTP 未設定の間は期限（24時間）まで1分ごとに待ち、期限で Cancelled（成功にしない）。
- 宛先・件名・本文はログ・監査・例外・保存列へ出さない（このクラスはログを書かない）。時刻は `TimeProvider` だけ。

### 3.5 期限・保持・復元

- **期限**：受付から24時間【私の判断】。業務メール（`NotificationWorker.Mail.cs:20`）・ロールバックの知らせ（`EventRollbackRunner.cs:56`）と同じ。任意通知の Push の600秒より長いのは、メールは即時性より到達を優先する手段で、SMTP の一時障害を越えられるようにするため。
- **保持日数削除**：`NotificationWorker.Retention.cs` に `PurgeManualMailAsync` を足し、完了状態（Sent／Cancelled／Failed）かつ `Expires <= cutoff` の配信行を500件まで削除。Admission・操作行・宛先行・受信箱は消さない（現行の「消さないもの」に Admission を足す）。配信行は他から参照されない末端なので FK 違反は起きない。
- **バックアップの復元**：`BackupRestorer.cs` の取消の列に `UPDATE ManualNotificationMailDeliveries SET Status='Cancelled', Claim=NULL, LeaseUntil=NULL WHERE Status IN ('Pending','Sending');` を足す（復元後に古い任意通知のメールを送らない）。
- **イベント単位スナップショット・ロールバック**：`EventSnapshotCatalog.Excluded` に2表を `Sent`（送信記録として戻さない）で足す。`EventRollbackRunner.NoticeTables`（`EventRollbackRunner.cs:58`）は変えない（ロールバックの知らせは新表へ書かない）。

### 3.6 migration と影響を受けるもの

新しい migration（仮名 `AddManualNotificationMail`）が**必要**。内容は3.1の2表の追加（CreateTable 2・CreateIndex）と、Q41=A のときだけ 4.2 の列の追加。`/sem-migration` の手順で作る。

| 対象 | 変更 |
|---|---|
| `Models/Core/ManualNotifications.cs`（＋Q41=A なら `PartStartPreferences.cs`）・`Data/ApplicationDbContext.cs` | エンティティ・FK（Restrict だけ）・CHECK・索引 |
| `model-provenance.json` | `entries`（変更したモデルファイルの sha256）と `postBaselineChanges` に1件（`appliedMigrationsUnchanged: true`、`changedModelFiles`、`reason`・`added`）。**適用済みの migration・既存の由来は変えない** |
| `src/Sem.Hosting/migration-classes.json` | 末尾に1件。`class: "manual"`（前例 Q29=A。`AddEventRollbackOperations`・`AddEventRollbackMails` と同じ運用。auto への変更は別承認）。`kinds`・`rebuildTables`・`sha256` は `scripts/migration_class_lib.py` の出力 |
| `EventSnapshotCatalog.cs` | 2表を `Sent` に分類 |
| `BackupRestorer.cs` | 3.5 の UPDATE を1行 |
| `scripts/storage-source-checks.py` | `len(models) == 87` → 89、`len(ids) == 54` → 55、末尾からの位置（`ids[-10]` など）を1つずらす。新 migration の検査ブロック（表名・CHECK名・`ReferentialAction.Restrict`・Cascade／SetNull／DropTable／AlterColumn／`Sql(`／AspNet の不在、禁止列 `Email`・`Subject`・`Body`・`Reason`・`ActorId`・`Payload`）。`["…"] = Sent` と `BackupRestorer` の UPDATE の存在。新表を書くファイルの限定（Planner・ワーカー・Retention・Restorer・Catalog・モデル） |
| `tests/Sem.Storage.Checks`・`tests/Sem.Hosting.Checks/BackupRestoreChecks.cs` | 新表の作成・FK・CHECK、復元での取消 |
| `docs/storage/FOUNDATION.ja.md` | 新表の節 |

- **Q41=A の列の追加**（`UserNotificationPreferences.ManualMailOptedIn`、既定0）は、CHECK `CK_UserNotificationPreference_Flags` の変更を伴うので **`UserNotificationPreferences` の作り直し（rebuild）** になる【推測：EF Core の SQLite で CHECK を変えると作り直しになる。前例 `AddDailyDigestHour`（`ServiceSettings` を rebuild）と同じ形】。小さい末端の表（他の表から参照されない）なので許容できると判断するが、manual の適用時に作り直しが入ることを分類台帳の `rebuildTables` で明示する。
- 2本に分けると manual の適用が2回になるため、**1本にまとめる**【私の判断】（`MAIL-TEMPLATE-STORAGE-DESIGN.ja.md` 1.3 と同じ理由）。
- 並行する T30 第3段（`MailTemplates`）の migration が先に入った場合は、件数・位置の数字をその分ずらす（`storage-source-checks.py` の数値は統合順で決まる）。
- 実DBへの適用は運用者の手動（manual）で、このPRでは行わない。

---

## 4. メールを受け取る人の決め方

### 4.1 規則【提案】

メールの宛先＝**任意通知の宛先（受信箱の宛先と同じ集合）のうち、メールの受け取りが有効な人**。受け取りが有効かどうかの持ち方は **Q41**。

- 「メールを選んだがオプトインしていない人」：**メールは送らない。受信箱には届く**（Q14=A）。Push は Push の規則（オプトアウト・端末）で別に決まる。
- 管理者の画面には「メールは、管理者からのお知らせをメールでも受け取る設定にしている人にだけ届きます」と常に表示する（誰が・何人かは出さない。2.3）。
- 強制（`pushMode:"force"`）は T58 では **Push だけ**に効き、メールのオプトインは尊重する。メールにも強制を効かせるかは Q44（T59）。

### 4.2 Q41=A（推奨）のときの持ち方

- `UserNotificationPreferences` に `ManualMailOptedIn`（真偽、既定 false＝オプトイン）を足す。行なし＝受け取らない。
- 通知管理（`ProductUI/notification-view.js` の「任意通知の Push を受け取らない」の隣）に「管理者からのお知らせをメールでも受け取る」を置く。保存APIは本文に任意の4項目目 `manualMailOptedIn` を足す（省略＝変更しない。現行の3項目の本文はそのまま通る）。応答に `manualMail:{optedIn}` を足す（UI の厳密検査に合わせ、UI と同じPR）。
- T64 の「イベントの既定」「あなたへの通知」タブ（開催・準備・開始の6値）には**入れない**（`NOTIFICATION-INVENTORY.ja.md` の案と Q20=A：任意通知は利用者のイベント設定に含めない）。T62（アカウント画面への統合）では、Push のオプトアウトと一緒に移す。

### 4.3 他の案（Q41 の B・C）の持ち方

- B：そのイベントの `EventNotificationSetting` で開催・準備・開始のメールのどれかが ON の人。migration は新表だけになるが、「開催のメールを ON にした＝管理者のお知らせもメールで受ける」と読み替えることになり、従来のイベント（行が無い）では誰にも届かない（T65 の 2.4）。
- C：オプトアウト型。全員へ送り、`UserNotificationPreferences.ManualMailOptedOut`（既定 false）で辞退できる。要件 F13 の「メールはオプトイン」と食い違う。

---

## 5. メール文面と、本文の個人情報・URL【提案】

### 5.1 文面（固定文＋管理者が書いた件名・本文）

`ManualNotificationMailComposer.Compose(recipientId, to, eventTitle, subject, body)`（新設。`EventRollbackMailComposer` と同じ形）。

- 件名：`【SEM】` ＋ 件名（管理者入力。1行・80字以内）。
- 本文：
  ```
  SEM（Session Event Manager）です。

  次のイベントの管理者から、お知らせが届きました。

  イベント：{イベント名（CleanTitle：制御文字除去・40字）}
  件名：{件名}

  {本文（Q43=A のとき）}

  同じお知らせは、SEM のメッセージ（受信箱）でも確認できます。
  このメールは、SEM の通知設定で「管理者からのお知らせをメールでも受け取る」にしているため送っています。設定はいつでも変えられます。
  このメールに心当たりがない場合は、破棄してください。
  このメールは送信専用です。
  ```
- text/plain だけ。HTML にしない（本文の文字をそのまま文字として出す。リンクへの変換をしない）。
- 件名・本文は受付時に検査済み（件名は改行不可、本文は LF 以外の制御・書式文字不可：`ManualNotificationService.cs:52-64`）。送信時も件名に制御文字があれば `Payload`（Failed）にする（既存の `ArgumentException` の扱い）。

### 5.2 含めないもの

操作者の名前・Id、他の利用者の名前・メール、宛先の人数、内部ID（操作Id・メッセージId）、URL（SEM のアドレスを含む。既存の通知メールと同じ。`EventMailComposer.cs:34`・`EventRollbackMailComposer.cs:7`）、強制の理由（`ForceReason`）。

### 5.3 本文に載る個人情報・URL

- 本文は管理者が自由に書いたもので、**メールでは本人認証なしに読める**。要件 F11 は Push について「本文は本人認証・宛先認可後に表示」とするが、メールについての定めは無い【事実】。本文をメールに載せるかは **Q43**。
- 本文中の URL（`https://…` 等）は、受付時に拒否していない【事実：`ManualNotificationService.cs:52-64` に URL の検査は無い】。メールでも文字のまま出す（こちらからリンクにしない）が、メールソフトが自動でリンクにすることはある【推測】。T30 の Q38（業務通知の本文に URL を書けるか）とは別の入力で、本書では拒否を足さない【私の判断】。管理者の画面に「メールでは本文がそのまま送られます。個人情報やパスワードを書かないでください」と添える。

### 5.4 MailTemplate（T30）との関係【私の判断】

T58 では **MailTemplate の定義表に入れず、固定文**にする。理由：(1) 本文の大部分は毎回管理者が書くので、文面テンプレートで変えられるのは前後の数行だけ、(2) T30 の第3段（保存表・API）が未統合で、送信側の読み出しの形（`MailTemplateOverride` の取得）が決まっていない、(3) 定義表に入れると「本文」の差し込みに長い複数行の項目（`Block`）が要り、`BlockValueMax`（20000）・`BodyMax`（24000）の範囲には収まるが、検査・既定文面の同一出力の検査を増やす。T30 の後続段で任意通知の種類（例：`manual.notification`）を足すときは、`EventMailComposer.Compose` と同じく `MailTemplateComposition.Build` で包み、既定文面の出力を本書の固定文と同一にする。

---

## 6. 他の通知の抑止規則・回数制限を変えないことの根拠【提案】

| 既存の規則 | 置き場所 | T58 で変えないことの担保 |
|---|---|---|
| Push の受付（全体スイッチ・Admission・オプトアウト・強制） | `ManualPushPlanner.AdmitAsync`／`PrepareAsync`（`:38-`） | 呼び出し・引数を変えない。メールは別の Planner・別の表。`storage-source-checks.py:204` の「Activation を読むのは AdmitAsync だけ」の検査をそのまま通す |
| ロールバックの強制 Push（`mrb:`） | `AdmitRollbackAsync`・`NotificationWorker.VerifyAsync` の `mrb:` 判定 | 新表・新ワーカーは `EventRollbackNotice.OperationPrefix`・`mrb:` に触れない。`storage-source-checks.py:205-220` の「`mrb:`・`AdmitRollbackAsync` が現れてよいファイル」の集合を広げない |
| Push の送信直前の再確認 | `NotificationWorker.VerifyAsync`（`:140-175`） | 編集しない。新ワーカーは別ファイル（`NotificationWorker.ManualMail.cs`） |
| 強制の流量（24時間3回、`mrb:` は数えない） | `ManualNotificationService.cs:252-256` | 数える条件（`PushMode='Forced'`）を変えない。`mail:true` は流量の対象外。メールだけを選んでも強制回数を消費しない |
| 送信枠（ユーザー別・IP別） | `ManualNotificationEndpoints`・`EventAdminOptions` | 変えない（1回の送信で受信箱・Push・メールを合わせて1回） |
| 冪等の正規形 | `Canonical`（`:124-130`） | `mail` 省略・false は既存と同一（2.2）。既存の検査（`ManualPushModeChecks.cs` の旧3項目の再送）がそのまま通ることを確かめる |
| 開催・準備・開始のメール・Push | `NotificationScheduler`・`StartNotificationScheduler`・`NotificationWorker.EventMail.cs`・`.Scheduled.cs`・`.Start.cs` | 触れない。本人のイベント設定（6値）も読まない（Q41=A のとき） |
| ロールバックの知らせのメール | `NotificationWorker.RollbackMail.cs`・`EventRollbackRunner` | 触れない。`storage-source-checks.py:196` の「`EventRollbackMail` を書くファイル」の集合を広げない |
| 業務メール・日次ダイジェスト | `NotificationWorker.Mail.cs`・`.Digest.cs` | 触れない。`DailyDigestOptedOut`・`ManualPushOptedOut` の意味も変えない |
| 受信箱 | `InboxNotifications.AddAsync` | 呼び出しを変えない（常に配信） |

静的検査（`authentication-source-checks.py`・`storage-source-checks.py`）に、上の各ファイルの該当部分が変わっていないこと（呼び出しの数・条件式の文字列）と、新表を書くファイルの限定を足す。

---

## 7. T59（強制送付のサブメニュー・対象人数の入力確認）との境界【提案】

| T58 で行う | T59 で行う |
|---|---|
| `mail` の追加、メールの受付・配信、送付方法の選択（メール／Push／両方、既定は両方） | 「強制送付」をサブメニューへ移す（今の「強制」の選択肢をやめる） |
| 強制（`pushMode:"force"`）は現行の形のまま残す（T58 の画面では送付方法の選択とは別に「Push を強制する（理由必須）」を、Push を含むときだけ出す） | 対象人数（オプトアウト者を含む）を表示し、同じ人数の入力がないと送れない確認。人数は `preview` の `recipientCount`（2.5）。サーバー側でも入力人数と宛先人数の一致を保存トランザクション内で確認するか（例：`confirmCount` 項目、不一致は409）を T59 で決める |
| `ManualNotificationMailAdmissions.Mode` に `'Forced'` を**許可だけ**しておく（T58 では書かない） | Q44=A のとき、強制送付でメールの受け取りが無効な人にも送る（Admission の `Mode='Forced'`、送信直前は強制者の権限を再確認）。メール本文の末尾に、ロールバックの知らせと同じ趣旨の「受け取らない設定でも送っています」を足す |
| 強制の流量・理由の保存は現行のまま | 強制送付の理由記録（現行の `ForceReason` を流用するか）と、流量（24時間3回）をメールの強制にも数えるか |

T58 が T59 の前提を壊さないこと：プレビューの値・強制の流量・理由の保存は変えない。T59 は migration なしで済む（`Mode='Forced'` を先に許可するため）【推測】。

---

## 8. PR 分割（1接続＝1PR）と各PRの検査観点【提案】

| PR | 内容 | migration | 依存 |
|---|---|---|---|
| **PR-1 保存モデル** | 3章の2表（＋Q41=A の列）、`model-provenance.json`・`migration-classes.json`（manual）・`EventSnapshotCatalog`・`BackupRestorer` の取消・`storage-source-checks.py`・`Sem.Storage.Checks`・`Sem.Hosting.Checks`・FOUNDATION。**どのコードも新表を読み書きしない**（前例：`AddEventRollbackOperations` ③b） | **あり** | Q41・Q44 の回答 |
| **PR-2 メールの受け取り設定**（Q41=A のとき） | 通知の設定の読取・保存APIに `manualMail` を足す（任意の4項目目）、通知管理の画面にスイッチ。配信はまだ無いので、画面に「管理者がメールを選んだお知らせだけ届きます」と書く | なし | PR-1 |
| **PR-3 受付と配信（サーバー）** | `mail` の入力・正規形、`ManualMailPlanner`、`NotificationWorker.ManualMail.cs`、`ManualNotificationMailComposer`、Retention。**応答・履歴の形は変えない**（1.6。UI が送らない間は行が作られない） | なし | PR-1（PR-2 が無いと Q41=A では宛先が0人のまま） |
| **PR-4 画面（任意通知）** | 応答・履歴に `mail` を足す変更と、`event-view.js` の送付方法（メール／Push／両方、既定は両方）・確認モーダル・成功文・履歴の列・文言の更新を同じPRで | なし | PR-3 |

> **PR-3 の実装確認**：強制のメールは T59。Q44=A の適用も T59。PR-3 では `pushMode:"force"` はメールに効かず（Push だけが強制）、`Mode='Forced'` の Admission を作る経路も強制の再確認もコードに無い。`force`＋`mail:true` でも、メールは受け取りを有効にした人にだけ送る。

各PRの検査観点（合成データ・一時SQLite・偽の時計・偽の送信器。実メール・実SMTP・実DBは使わない）：

- **PR-1**：`storage-source-checks.py`（表・CHECK・FK Restrict・禁止列・分類・復元の UPDATE・件数）、`Sem.Storage.Checks`（新規DB・データ入りの旧版からの適用で既存行が変わらない。Q41=A なら `UserNotificationPreferences` の作り直しで既存の行・値が保たれる）、`Sem.Hosting.Checks`（復元で Pending／Sending が Cancelled、`Unclassified` が空）、`migration_class_lib.py` の台帳検査。
- **PR-2**：`tests/Sem.EventAdmin.Checks`（または通知設定の検査）で、3項目の旧本文が通る・4項目目の型違いは400・版の競合・応答の形。`authentication-source-checks.py` の UI 静的検査。ブラウザー検査（通知管理の該当節）は **CI でのみ動く**（ローカルでは実行しない。結果は CI の該当ジョブで確かめる）。
- **PR-3**：
  - 受付（`tests/Sem.EventAdmin.Checks/ManualNotificationMailChecks.cs` 新設）：`mail` 省略＝現行と同一の結果・同じ冪等キー（旧3項目の再送で409にならない）、`mail:true` で Admission 1行＋受け取り有効な人だけ配信行、0人でも Admission、`mail` の型違い400、`mail` だけ違う再送は409、失敗時に全体が巻き戻る（受信箱・Push・メールのどれも残らない）、強制の流量が `mail` で変わらない、監査に `mail` が無い、`mrb:` の操作に配信行が作られない。
  - 配信（`tests/Sem.Notification.Checks/ManualMailChecks.cs` 新設）：Accepted→Sent、NotConfigured で試行を消費せず期限で Cancelled（成功にしない）、Transient の再試行と5回で Failed、期限超えで `RetryWindow`、lease切れの回復、送信直前に受け取りを無効にした人・停止・メール未確認・見えなくなったイベントで Cancelled、Message-ID が再試行で同じ、件名・本文・宛先がログに出ない、文面に操作者・内部ID・URL・理由が無い。
  - 既存の回帰：`WorkerChecks.cs`（Push の優先順）・`RollbackNoticeChecks.cs`・`EventMailChecks.cs`・`RetentionChecks.cs`（新表の削除と既存表の件数）・`ManualPushModeChecks.cs`・`ManualNotificationChecks.cs` がそのまま通る。
  - 静的：6章の「変えない」部分の固定、新表を書くファイルの限定、`ManualNotificationService.cs` が `ManualNotificationMail` を直書きしない。
- **PR-4**：`authentication-source-checks.py`（`ckKeys` の新しい形、本文の組み立て `{…,mail:true}`、既定が両方、文言「メールは送っていません」の置き換え）、`scripts/manual-notification-browser.cjs`（集中実行 `SEM_FOCUSED_MANUAL_NOTIFY=1`）に送付方法の節を足す。**ブラウザー検査は CI でのみ動く**（`scripts/browser-ci-checks.py:158` の focused ジョブ）。実メールの到達は CI では確かめられないので、`verifications` に「任意通知のメールが、受け取りを有効にした実アドレスに届く／無効の人には届かない」を載せる。

各PRは `/sem-verify` の該当分＋上の検査 → PR（日本語・小さく）→ 必須CI全成功で自動マージ。

---

## 9. 利用者に確認が必要な未決事項

### Q41 任意通知のメールを、誰に送るか（メールの受け取り設定の持ち方）

- **A（推奨）**：新しい本人の設定「管理者からのお知らせをメールでも受け取る」（既定OFF＝オプトイン）を通知管理に置き、ON の人にだけ送る。要件の「メールはオプトイン」とそのまま合う。ただし最初は誰も ON にしていないので、管理者が「両方」で送っても、しばらくはメールがほとんど届かない（画面にその旨を出す）。保存の表の作り直しが1つ増える（3.6）。
- B：そのイベントの「あなたへの通知」で、開催・曲準備・曲開始のメールのどれかを ON にしている人に送る。設定を増やさずに済むが、「開催のメールを受ける」を「管理者のお知らせもメールで受ける」と読み替えることになり、以前からのイベント（設定の行が無い）では誰にも届かない。
- C：オプトアウト型にする。全員へ送り、「管理者からのお知らせのメールを受け取らない」を選んだ人には送らない。届く人は多いが、要件の「メールはオプトイン」と食い違う。

### Q42 送付方法に「受信箱だけ（メールもPushも送らない）」を残すか

いまの画面には「Push：オフ（受信箱のみ）」があります。要件の選択肢は「メール／Push／両方」です。

- **A（推奨）**：画面の選択肢はメール／Push／両方の3つにし、「受信箱だけ」は出さない（受信箱へは常に届くので、どれを選んでも記録は残る）。APIは以前の形（受信箱だけ）も受け付けたままにし、履歴にはそのまま表示する。
- B：「受信箱だけ」を4つ目の選択肢として残す。

### Q43 メールに、管理者が書いた本文をそのまま載せるか

Push は本文を出さず受信箱へ案内する決まりですが、メールについての決まりはありません。

- **A（推奨）**：件名と本文をそのまま載せる。メールを選ぶ目的（アプリを開かない人にも内容を届ける）に合う。管理者の画面に「メールでは本文がそのまま送られます。個人情報を書かないでください」と表示する。
- B：件名だけを載せ、本文は SEM の受信箱で読むよう案内する（Push と同じ考え方。メールが転送されても本文は漏れないが、読むにはログインが要る）。

### Q44 強制送付（T59）のとき、メールの受け取りを無効にしている人にもメールを送るか

T58 では、強制は Push だけに効く今の形のままにします。T59 で強制送付をサブメニューへ移すときの扱いを、保存の形に先に反映したいので確認します。

- **A（推奨）**：送る。強制送付で選んだ送付方法（メール・Push）のどちらも、受け取らない設定を上書きする。ロールバックの知らせ（メールと Push の両方を強制）と同じ考え方で、要件の「オプトアウトの利用者へも送られる」をメールにも当てはめる。メールの本文に「受け取らない設定でも送っています」と書く。
- B：送らない。強制は Push だけで、メールはいつも本人の設定に従う。

---

## 10. 私の判断（確認不要・覆せる）

- API の `mail` の省略は `false`（既定の「両方」は画面で満たす。2.1）。
- メールの期限は受付から24時間（3.5）。
- 新表2つの追加で、既存の任意通知の表に列を足さない（3.2）。
- 配信行は受け取り有効な人だけに作り、無効の人の行は作らない（Push の Preparation のような `OptedOut` の記録は持たない）。受付時点で誰が対象外だったかは保存しない＝個人の設定の履歴を増やさない。
- プレビュー・応答にメールの人数を出さない（2.3・2.5）。
- 文面は固定文で、MailTemplate の定義表には T58 では入れない（5.4）。
- migration は1本、区分は manual（3.6）。
- 応答の形の変更は UI と同じPR（1.6・8章）。

## 11. 未確認の事柄

- 依頼文の確定回答 Q13・Q14 の Notion 上の原文（要件 F13 の記述と依頼文で確認した）。統合タスク台帳の T58・T59 の行は今回読めていない（ダッシュボードの `tasks` はファイル参照で、本文は読んでいない）。
- EF Core の SQLite で、`UserNotificationPreferences` の CHECK 変更が作り直しになること（Q41=A のとき。PR-1 で `migration_class_lib.py` の出力で確かめる）。
- 担当管理者が、メール送信設定（SMTP）の有無を画面で知る手段があるか（`/api/ui/admin/...` は全体管理者向けのものが多い）。無ければ画面は「メールの送信を受け付けました（到達は保証しません）」とだけ書き、未設定を成功に見せない（配信行は期限で Cancelled）。
- 大量（最大1000通）のメールを短時間に送るときの、SMTP 側の流量制限（実環境依存。20件／30秒周期・5並列で約1000通に25分程度【推測】）。
- T30 の後続段に任意通知の種類を入れる予定があるか（5.4）。

## 12. 未実施の区別

本書は設計で、実装・.NET の検査・静的検査・ブラウザー検査・CI・実メール・実SMTP・実機・人の受入は**すべて未実施**。

## 13. 読んだもの

- `CLAUDE.md`、Notion「要件・整合性・テスト観点」（F11・F13・N04）、ダッシュボード `datasets/tasks`（メタ情報のみ）
- `src/Sem.Web/Runtime/ManualNotificationService.cs`・`ManualNotificationEndpoints.cs`・`EventRollbackNotice.cs`・`BusinessMail.cs`（1-60行）・`InboxNotifications.cs`（grep）・`NotificationPreferenceService.cs`（grep）・`NotificationReader.cs`（grep）
- `src/Sem.Web/Runtime/Delivery/ManualPushPlanner.cs`・`NotificationWorker.cs`（1-72・130-175行）・`NotificationWorker.EventMail.cs`・`NotificationWorker.RollbackMail.cs`・`NotificationWorker.Retention.cs`・`EventMailComposer.cs`・`EventRollbackMailComposer.cs`・`MailTemplate.cs`（1-80・120-200行）・`NotificationScheduler.cs`（214-270行）・`NotificationWorker.Mail.cs`（grep）
- `src/Sem.Storage/Models/Core/ManualNotifications.cs`・`PartStartPreferences.cs`・`CoreModels.cs`（`EventRollbackMail`）、`Data/ApplicationDbContext.cs`（該当行）、`model-provenance.json`（構造と末尾）
- `src/Sem.Hosting/BackupRestorer.cs`（grep）・`EventSnapshotCatalog.cs`（40-70行）・`EventRollbackRunner.cs`（grep）・`migration-classes.json`（末尾と rebuild の前例）
- `src/Sem.Web/ProductUI/event-view.js`（grep：1923-2087行）
- `scripts/storage-source-checks.py`（15-32・170-220行）・`authentication-source-checks.py`（grep）・`manual-notification-browser.cjs`（grep）・`migration_class_lib.py`（grep）・`browser-ci-checks.py`（grep）
- `docs/runtime/NOTIFICATION-INVENTORY.ja.md`・`NOTIFICATION-CHANNELS-DESIGN.ja.md`・`MAIL-TEMPLATE-STORAGE-DESIGN.ja.md`（見出しと grep）・`EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md`（8-15章）・`NOTIFICATION-EVENT-TAB-DESIGN.ja.md`（2.4・3.2・7-9章。Q39・Q40 が使用済みであることの確認）、`docs/ui/MANUAL-PUSH-MODE-CONNECTION.ja.md`・`NOTIFICATION-OPTOUT-CONNECTION.ja.md`（grep）
- 読んでいないもの：`*.Designer.cs`、`ApplicationDbContextModelSnapshot.cs`、`wwwroot/qa/`、`wwwroot/*.md`

## 付録A. 利用者の回答（2026-12-17）

- **Q41=A**：新しい本人の設定「管理者からのお知らせをメールでも受け取る」（既定オフ）を通知管理に置き、オンの人にだけ送る。
- **Q42=A**：画面の選択肢はメール／プッシュ／両方の3つ。API は旧形式（受信箱だけ）も受け付けたままにする。
- **Q43=A**：メールに件名と本文を載せ、管理者の送信画面に「メールに本文が載る」注意文を出す。
- **Q44=A**：強制送付（T59）では、メールの受け取りを無効にしている人にもメールを送る（ロールバックの知らせと同じ扱い。オプトアウトを無視する旨を本文に明記）。
