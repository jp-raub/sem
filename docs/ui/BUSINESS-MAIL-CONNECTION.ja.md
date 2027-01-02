# 登録・解除メールの接続

本人の演奏登録・解除が確定したとき、**本人のメールアドレスへ1通連絡する**ための outbox と送信。**WP25 PR⑩はサーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない）。休眠していた `BusinessNotifications`（`Id` は `RegistrationOperations.Id` への1:1 FK・`Kind` は `Register`／`Release`・`ProtectedPayload`）を使う。送信は既存のメール送信口 `ISemEmailSender`（[メール送信基盤](../runtime/MAIL.ja.md)）の背後だけで、**本物のSMTP／Brevoへの送信・資格情報・到達の確認はユーザー作業**（検査は偽の送信器とloopbackの偽SMTPだけ）。

## 構成

| 部品 | 内容 |
|---|---|
| `Runtime/BusinessMail.cs` の `BusinessMailOutbox` | 通知を積む**唯一の経路**。登録（`EventEntryService`）・解除（`EventReleaseService`）の BEGIN IMMEDIATE のトランザクション内で、操作記録・監査と**同じ `SaveChanges`** に載せる（確定しなければ消える）。payload を Data Protection（purpose `SEM.BusinessMail.v1`）で保護して保存する |
| `Runtime/BusinessMail.cs` の `BusinessMailComposer` | 件名・本文の組み立て（送信時）。固定の日本語＋イベント名＋開催日時（日本時間）＋曲とパート＋（解除は理由）。Message-ID は `SemMessageId.For("sem-business-mail", 通知Id)` |
| `Runtime/Delivery/NotificationWorker.Mail.cs` | 送信。`NotificationWorker.RunOnceAsync` の周期（既定30秒。Push・予約の後ろ）の末尾で、claim／lease／再確認／確定を行う（新しいタイマーなし）。`ISemEmailSender` は DI（`AddSemMail`）で受け取り、登録が無ければ `DisabledEmailSender`（常に `NotConfigured`） |

## 積む条件（outbox）

実際に状態が変わった**本人の**登録・解除だけを、操作記録と同じ `Id` で1通積む。

- **登録（`Register`）**：枠を1件以上確保できた登録。宛先は本人。複数枠でも1通。
- **解除（`Release`）**：管理者が枠を解除した対象者の操作（まとまり×対象者ごとに操作記録の行がある）。宛先は**解除された本人**（担当管理者へは送らない）。同じ対象者でも、まとまり（理由）が違えば別の操作なので別の1通になる。**理由**（`RegistrationOperations.Reason`）を本文に含められる。
- **積まない**：冪等な再送（同じ操作番号）・`already`・全件拒否・成功0件・入力不正（いずれも操作記録を書かないため通知もない）／観覧の申込み（`Spectate`）・観覧者の削除（`RemoveSpectator`）・回答だけの更新・コメント（**仮判断**：`BusinessNotifications.Kind` の制約が `Register`／`Release` だけのため対象外。観覧の連絡が必要になったら、新しいmigrationで `Kind` を広げる別PR）／宛先が無効な本人（停止中・メール未確認・メールなし）。登録・解除そのものは成功する。
- 確定しなければ積まない：同じ `SaveChanges` なので、通知・操作記録・監査・参加状態・枠のどれかが失敗すれば全体が巻き戻る（通知だけが残る・通知だけ失敗して登録が成功する、はない）。
- 並列：操作記録の主キー＝通知の主キーなので、同じ操作の同時再送でも1通。同じ枠の同時登録・同時解除は勝者の1回だけ。

## ProtectedPayload と平文の扱い

宛先メール・イベント名・開催日時（ISO）・解除の理由・曲とパートの行を JSON にして Data Protection で保護し `ProtectedPayload` へ入れる。**件名・本文は保存しない**（送信時に固定文言から組み立てる）。DB列（`Error` を含む）・監査・操作記録・ログへ、宛先・イベント名・理由・曲名・パート名・本文を平文で出さない（`Error` は `NotConfigured`／`Transient`／`Permanent`／`RetryLimit`／`Expired`／`User`／`EmailChanged`／`Operation`／`Payload`／`LeaseExpired` の固定語だけ）。送信は監査行を増やさない。ワーカーはログを書かない。イベント名の制御文字（改行など）は空白にして積む。鍵は既存の Data Protection の鍵（登録した配置の鍵置き場。[メール送信基盤](../runtime/MAIL.ja.md)のSMTP設定とは別）。**Data Protection の鍵を失うと未送信の通知は復号できず `Failed`（`Payload`）になる**。

## 文面

mock（`wwwroot`）に登録・解除メールの文面のプレビューは無く、本人宛のメール文面の指定も見つからなかったため、固定文言で組み立てた（**仮判断**。差し替えは `BusinessMailComposer` だけ）。

- 件名：`【SEM】演奏登録を受け付けました：{イベント名}`／`【SEM】演奏登録を解除しました：{イベント名}`
- 本文：「SEM（Session Event Manager）です。」＋ 登録／解除の一文 ＋ `イベント：…` ＋ `開催日時：2026年10月25日（日）09:00（日本時間）`（日時が読めなければ欄ごと省く）＋`登録した曲とパート：`／`解除された曲とパート：`（下記）＋（解除で理由があれば `解除の理由：` と本文）＋ 心当たりがない場合の案内・送信専用の注意。
- 曲とパート（2026-12 ユーザー要望。本人の登録・代理登録・解除の3つ。代理の回答更新には無い）：その操作で**実際に登録・解除した本人の枠だけ**を、曲ごとに1行 `曲名：ボーカル、ギター`。曲はタイムテーブルの順、パートは列の順。`already`・`taken`・残っている登録は出さない。値は積込み時に固定して payload（`Songs`・`More`）にだけ置く（DB列・監査・ログへ出さない。件名は変えない）。
  - 整形と上限：曲名・パート名は制御文字・書式文字・行区切りを除き各40字（超過は「…」、曲名が空なら「（無題）」）。1行のパートは10まで（超過は「ほかN件」）、曲の行は50まで（超過は「ほかN曲は省略しました。」）。
  - 項目の無い積み済み payload は従来どおりの本文で送る。
- 含めない：こちらで付けるURL・本人の氏名・他の利用者の名前・メールアドレス（曲名・イベント名は入力された値をそのまま使う）。

## 送信（claim／lease／再確認／確定）

`NotificationWorker` の既存方式（Push と同じ流儀）。Status は `Pending`／`Sending`／`Sent`／`Cancelled`／`Failed`、理由は `Error` の固定語。

1. lease切れの `Sending` を整理（試行が上限なら `Failed`＝`RetryLimit`、そうでなければ `Pending`＝`LeaseExpired`）。
2. 期日の来た `Pending`（試行5回未満）を最大20件、1件ずつ条件付きUPDATEで claim（`Sending`・乱数Claim・lease120秒・Attempts＋1）。同時に動く別ワーカーとは同じ行を取り合わず片方だけが成功する。
3. トランザクションの外で最大5並列に再確認＋送信。4. claim が一致する行だけを確定する（lease切れで他へ移っていれば何もしない）。結果不明（lease切れ）は**再送を許容**する（受理の重複はあり得る。Message-ID が同じなので受信側で判別できる）。

### 送信直前の再確認（満たさなければ送らない）

| 条件 | 満たさないとき |
|---|---|
| 作成から24時間以内（`MailWindowSeconds`） | `Failed`＝`Expired` |
| 操作記録が現在もあり、Kind・対象者・イベントが一致 | `Cancelled`＝`Operation` |
| 利用者が有効かつメール確認済み・メールあり | `Cancelled`＝`User` |
| 宛先メールが積んだときから変わっていない（大文字小文字は同一） | `Cancelled`＝`EmailChanged` |
| payload を復号でき、件名・宛先に使える値 | `Failed`＝`Payload` |

### 結果とリトライ

| `ISemEmailSender` の結果 | 動作 |
|---|---|
| `Accepted` | `Sent`（`SentAt` を記録。受理は「送信側サーバーが受け取った」だけで、到達・閲覧は保証しない） |
| `NotConfigured`（SMTP未設定） | **成功にしない**。`Pending` のまま・試行を消費せず1分後へ（`Error`＝`NotConfigured`）。作成から24時間で `Failed`＝`Expired`（遅れて送らない） |
| `TransientFailure` | 1・5・15・60分後へ再試行。試行5回で `Failed`＝`RetryLimit`。次の予定が24時間を超えるなら `Failed`＝`RetryWindow` |
| `PermanentFailure` | `Failed`＝`Permanent`（再試行しない） |
| 送信器の例外 | `TransientFailure` として扱う（内容は記録しない） |

再試行でも Message-ID・件名・本文は同じ。

## 設定（ユーザー作業）

送信は `SEM_APPLICATION_MODE=authenticated` の実配置だけ（demoにはワーカーがない）。SMTPはDBの有効設定（管理画面 `#/admin/mail`）を使う。環境変数 `SEM_MAIL_*` は読まれない（T31 段2）。

**ユーザー作業（未実施。本PRでは実施・確認していない）**

- Brevo のSMTP資格情報の発行と、パスワードは管理画面から入力する（保存時に保護される。パスワードファイルは使わない）。資格情報をリポジトリ・PR・Notion・ログへ出さない。
- 送信ドメイン（差出人）の認証（SPF・DKIM・DMARC）と、差出人アドレスの確定。
- 実メールの到達確認（受信箱・迷惑メール判定・件名の文字化けがないこと）、公開環境での挙動、人の受入。TLS経路も実SMTPでは未確認。

## 検査

- `tests/Sem.EventEntry.Checks/BusinessMailChecks.cs`（積む側。実HTTP経路・合成DB）：登録・解除で操作記録と同じIdの1通だけ／再送・already・全件拒否・成功0件・観覧・メールなしの本人では増えない／本人宛だけ／通知・監査の書込み失敗で全体が巻き戻る／並列（同じ枠・同じ操作の同時再送・別々の枠）でも1通／payload を Data Protection で復号でき、別 purpose では復号できない／保存列・監査・ログへ宛先・イベント名・理由を出さない。既存の `EntryChecks`／`ReleaseChecks`／`AnswerOnlyChecks` の「変わる表」の厳密確認は、通知の行（全列）を含めた。
- `tests/Sem.Notification.Checks/BusinessMailChecks.cs`（送信側。偽の `ISemEmailSender`・loopbackの偽SMTP・一時SQLite・FakeClock）：文面／Pending→Sent・1回だけ・本人宛・Message-ID／`NotConfigured`（DisabledEmailSender・送信器なし・偽の送信器）は成功にならず24時間で `Expired`／Transient のバックオフ（1・5・15・60分）と5回で打切り・Message-ID一定／Permanent／送信器の例外／再確認（停止・メール未確認・メールなし・メール変更・操作の食い違い・payload破損・別purpose・改行）／lease（再送・上限で `Failed`・claim不一致は上書きしない）／4ワーカー同時でも各1回／実際の `SmtpEmailSender` を通して件名・本文・宛先・Message-ID・Cc/Bccなし・550・451・切断・接続拒否。
- `scripts/authentication-source-checks.py` の WP25 PR⑩ ブロック：通知を足す経路は outbox だけ・状態を更新する経路は送信ワーカーだけ・登録／解除のサービスは同じ `SaveChanges` で積む・ログ／`Console`／生SQL／時刻直読みなし・`Program.cs` 無変更・文書の追随。

## 未実装・要確認

- 観覧の申込み・削除、取り消し申請の受付のメールは、2026-12-31 の #725 で接続した（下の「2026-12-31 追記」）。管理者による代理登録・回答・コメントの連絡の扱いは、上の仮判断のまま。
- UIの文言（イベント詳細などで「メールは送らない」と読める箇所）は本PRでは変更していない。**次のUI PRで実挙動（登録・解除が確定したときだけ、メールが設定されていれば本人へ1通・到達は保証しない）に合わせて更新する**。
- 送信の失敗（`Failed`）を管理者や本人へ知らせる画面・再送操作は無い（`BusinessNotifications` の `Status`／`Error` を読む運用・UIは後続）。
- 日次の保持期間（`Sent`／`Failed`／`Cancelled` の行の整理）は決めていない（後続）。
- 日次ダイジェスト（PR⑪）：管理者向けの日次の件数メール（`DailyDigestMails`）は同じ周期・同じ流儀で別に送る。詳細は [管理者向け日次ダイジェストの接続](DAILY-DIGEST-CONNECTION.ja.md)。本メール（`BusinessNotifications`）とは行も Message-ID の用途（`sem-daily-digest`）も独立。

## 2026-12-31 追記（#725・#726・#727・#731）

- **観覧・取り消し申請の受付も1通にまとめる（#725）**：観覧の確定・キャンセル待ち・観覧の取り消し・参加の取り消し申請の受付のメールは、送信待ちの表 `RegistrationMailItems` へ積み、最後の操作から5分・最初から10分を上限に、登録・解除と合わせて1通で送る（`BusinessNotifications`。migrationなし）。種類の違う通知が混ざるときは、件名を「申し込み内容の変更のお知らせ」にして、本文で登録・解除・観覧などを1件ずつ並べる。1種類だけのときは従来の件名と文面。
- **アカウント新規登録の完了メール（#726）**：招待からの登録が完了した（有効化とパスキーの保存まで確定した）あと、本人の確認済みアドレスへ「登録が完了しました」を1通送る（Notion「通知の種類定義」#23。メールのみ・強制。リンクなし）。送信は完了のコミットのあとで、失敗しても完了は取り消さない。文面は「メール文面の編集」の対象（認証まわり `join.completed`）。
- **受信箱の通知のメールを編集できる（#727）**：日時・会場の変更・繰り上げ・フェーズの変更・チェックインなど、受信箱の通知から作るメールは、メール文面の編集の「お知らせメール」（`notice.user`）で件名・本文を直せる。受信箱の通知の固定文は `{{notice_title}}`・`{{notice_body}}` で差し込む。編集した文面が無い、または展開できないときは、従来と同じ固定の枠で送る（送信は止めない）。
- **パスキー削除の確認とアカウント削除の3通も編集できる（#731）**：パスキー削除の確認（`passkey.delete.verify`。リンクつき）と、アカウント削除の受付・承認（復旧キーつき）・完了（`account.deletion.*`）を、メール文面の編集の対象に加えた。復旧キーは承認のメールだけの必須の値で、安全の一文は固定部品。既定の文面は現行の送信文と同じで、編集文面が読めない・組めないときは現行の文面で送る。定義表は22種から26種（ユーザー向け23・管理者向け3）。編集画面の説明の「ログイン・認証のメールはここでは変えられません」は実際と食い違っていたため直した。
- **アカウント削除の知らせは復旧キーつきの1通だけ（2027-01-02、実機検証V34の指摘）**：承認のメール（`account.deletion.approved`）に「アカウントを削除しました」と復旧キーを入れ、削除完了だけのメール（`account.deletion.completed`）は送らない・宛先の一時保存（`AccountDeletionMails`）もしない。定義表は30種（ユーザー向け27・管理者向け3）。復旧キーのメールを送れないときは削除を承認できない守りと、申請の受付メール（QNT22）は変えない。編集済みの `account.deletion.completed` の文面は保存したまま使わない。`AccountDeletionMails` の表と、廃止前に積まれた行を送り切る処理は残している（表の削除はmigrationが要るため別に判断）。
- 観覧・取り消し申請・混在メールの編集の可否と変数の設計は、質問待ち（実装していない）。
- 実施：CI（統合検証）。未実施：実メールの到達、実機・人の受入。
