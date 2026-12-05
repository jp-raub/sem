# 管理者向け日次ダイジェストの接続

JSTの日ごとに、管理者へ「**前日に確定した演奏登録・解除の件数**」を1通だけメールで送る。**WP25 PR⑪はサーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない）。休眠していた `DailyDigestRuns`（Day単位の実行記録。主キー＝`Day`）と `DailyDigestMails`（`Day`×`UserId` で一意の送信行）を使う。送信口は既存の `ISemEmailSender`（[メール送信基盤](../runtime/MAIL.ja.md)）の背後だけで、**本物のSMTP／Brevoへの送信・資格情報・到達の確認はユーザー作業**（検査は偽の送信器だけ）。流儀は [登録・解除メールの接続](BUSINESS-MAIL-CONNECTION.ja.md) と同じ。

## 構成

| 部品 | 内容 |
|---|---|
| `Runtime/DailyDigest.cs` の `DailyDigestPlanner` | 作成と集計。`NotificationWorker` の周期（既定30秒）の末尾から呼ばれる（新しいタイマーなし）。BEGIN IMMEDIATE の1トランザクションで Run と宛先ごとの Mail を作る |
| `Runtime/DailyDigest.cs` の `DailyDigestComposer` | 件名・本文の組み立て（送信時）。Message-ID は `SemMessageId.For("sem-daily-digest", 送信行のId)` |
| `Runtime/Delivery/NotificationWorker.Digest.cs` | 送信。claim／lease／再確認／確定（登録・解除メールと同じ流儀）。`ISemEmailSender` は DI（`AddSemMail`）で受け取り、登録が無ければ `DisabledEmailSender`（常に `NotConfigured`） |

送信行のIdは `dd:{Day}:{UserId}`（決定的。宛先メールを含めない）。

## 時刻と作成

- `Day`＝集計対象の前日（JST、`yyyy-MM-dd`）。**送信日（`Day`の翌日）の 08:00 JST 以降の最初の周期**で作る。08:00 JST 前は何も作らない。送信予定（`Due`）は送信日 08:00 JST。
- 期限は送信日の終わり（翌々日 00:00 JST）。以後は作らず・送らない（遅れて送らない。`Failed`＝`Expired`）。
- **遡及しない**：作るのは「今日（JST）の前日」の分だけ。ワーカーが数日止まっても、初回稼働が遅れても、過去の日の分は作らない・一斉送信しない（上限＝直近1日分）。対象日に件数が0でも Run は作る（その日は処理済み）が、Mail は作らない。
- **1日1通・並列でも重複しない**：BEGIN IMMEDIATE で直列化し、待たされた側は Run の有無を読み直して何もしない。`Day`×`UserId` はDBの一意索引でも守る。
- 宛先の決定は作成時：有効かつメール確認済み・メールありの**全体管理者**、および**件数のあるイベントの担当管理者**（`EventAdmins`）。作成後に管理者になった人へは、その日の分は作らない。

## 集計定義

対象日（JST 00:00〜24:00。`RegistrationOperations.At` はUTC文字列なので、境界をUTCへ直して `[開始, 終了)` で比べる）に**確定した** `RegistrationOperations` のうち `Kind`＝`Register`／`Release` の**操作記録の数**を、イベント別に数える。

- 成功分だけ：失敗・全件拒否・取消・冪等な再送・`already` は操作記録が書かれないため含まれない。観覧（`Spectate`／`RemoveSpectator`）は数えない。
- 件数は「確定した操作の数」（登録＝本人の1回の登録操作、解除＝解除された対象者×まとまりごとの1操作）。枠・曲・パートの数ではない。
- 宛先が**管理できるイベントだけ**：全体管理者は全イベント、担当管理者は担当のイベントだけ（他イベント・権限外のイベントは含めない）。存在しないイベントは含めない。
- 件数が0の管理者には作らない・送らない。
- **含めない**：氏名・メール・曲名・パート名・理由・URL。イベント名と日付と件数だけ。

## 文面（仮判断）

mock（`wwwroot`。`account-management.js`／`account-notifications.js`）の文面プレビューは「当日分の登録・解除をイベント・曲・参加者ごとにまとめます。部分成功では成功分のみを対象にします。」という一文だけで、**対象日（当日）と粒度（曲・参加者ごと）が本仕様と異なる**。個人情報を含めない方針と、確定済み記録から無理なく集計できる範囲に合わせ、**前日のイベント別の件数**とした（固定の日本語文面。差し替えは `DailyDigestComposer` だけ。mockは変更しない）。

- 件名：`【SEM】日次ダイジェスト：{M月d日}の演奏登録・解除`
- 本文：「SEM（Session Event Manager）です。」＋ `2026年10月25日（日）（日本時間）に確定した演奏登録・解除の件数です。成功した操作だけを数えています。` ＋ イベントごとに `■ {イベント名}` と `登録 n件・解除 m件` ＋ `合計：…` ＋ 心当たりがない場合の案内・送信専用の注意。

## 保存と平文

**送信行に payload 列は無い**ため、宛先・件名・本文は保存せず、送信時に現在の確認済みメールと集計から組み立てる（Data Protection の payload は無い）。DB列（`Error` を含む）・監査・ログへ、宛先・氏名・曲名・イベント名・本文を出さない（`Error` は `NotConfigured`／`Transient`／`Permanent`／`RetryLimit`／`RetryWindow`／`Expired`／`User`／`Role`／`Empty`／`Payload`／`LeaseExpired` の固定語だけ）。送信は監査行を増やさない。ワーカーはログを書かない。

## 送信（claim／lease／再確認／確定）

登録・解除メールと同じ（Status は `Pending`／`Sending`／`Sent`／`Cancelled`／`Failed`）。lease切れの整理 → 期日の来た `Pending` を最大20件 claim（lease120秒・試行＋1）→ トランザクションの外で最大5並列に再確認＋送信 → claim が一致する行だけを確定。結果不明（lease切れ）は再送を許容する（Message-ID が同じ）。

### 送信直前の再確認（満たさなければ送らない）

| 条件 | 満たさないとき |
|---|---|
| 期限内（送信日の 24:00 JST まで） | `Failed`＝`Expired` |
| 宛先が現在も有効かつメール確認済み・メールあり | `Cancelled`＝`User` |
| 全体管理者または担当管理者のまま | `Cancelled`＝`Role` |
| 管理できるイベントの成功した登録・解除が現在も1件以上 | `Cancelled`＝`Empty` |
| 件名・宛先に使える値 | `Failed`＝`Payload` |

**宛先メールの変更（仮判断）**：送信行に宛先の列が無いため、「積んだ時点と同じメールか」は比べられない。代わりに**送信時点の確認済みメールへだけ**送る（変更後に未確認なら `User` で送らない）。旧メールへは送らない。

### 結果とリトライ

登録・解除メールと同じ：`Accepted`＝`Sent`／`NotConfigured`（SMTP未設定）＝**成功にしない**・`Pending` のまま試行を消費せず1分後（期限で `Failed`＝`Expired`）／`TransientFailure`＝1・5・15・60分後・5回で `Failed`＝`RetryLimit`・次の予定が期限を超えるなら `Failed`＝`RetryWindow`／`PermanentFailure`＝`Failed`＝`Permanent`／送信器の例外は Transient 扱い。再試行でも Message-ID・本文は同じ。

## 設定（ユーザー作業）

送信は `SEM_APPLICATION_MODE=authenticated` の実配置だけ。SMTPは既存の `SEM_MAIL_*`（[設定キー](../runtime/MAIL.ja.md#設定キー)）：`SEM_MAIL_SMTP_HOST`・`SEM_MAIL_FROM`（必須）、`SEM_MAIL_SMTP_PORT`・`SEM_MAIL_SMTP_SECURITY`・`SEM_MAIL_SMTP_USERNAME`・`SEM_MAIL_SMTP_PASSWORD_FILE`（任意）。**設定が無い間は `NotConfigured`**（送信日の終わりまで `Pending`、過ぎれば `Failed`＝`Expired`。翌日の分は新しく作る）。

**ユーザー作業（未実施。本PRでは実施・確認していない）**

- Brevo のSMTP資格情報の発行と、パスワードの置き場（`SEM_MAIL_SMTP_PASSWORD_FILE`＝volume外の権限限定ファイル）。資格情報をリポジトリ・PR・Notion・ログへ出さない。
- 送信ドメイン（`SEM_MAIL_FROM`）の認証（SPF・DKIM・DMARC）と差出人アドレスの確定。
- 実メールの到達確認（受信箱・迷惑メール判定・文字化け）、公開環境での挙動、人の受入。毎朝 08:00 JST 付近の実運用の確認。

## 検査

`tests/Sem.Notification.Checks/DailyDigestChecks.cs`（偽の `ISemEmailSender`・FakeClock・一時SQLite。実SMTP・実メールへは接続しない）：08:00 JST 前は作らない（07:59／08:00の境界）／以後1日1通・翌日は前日分だけ／並列（4ワーカー×3回）でも Run 1・Mail 各1通・送信各1回／遡及しない（初回稼働が数日後でも前日分だけ）／集計は成功分だけ（日の境界の内外・観覧除外）・全体管理者は全イベント、担当管理者は担当だけ・担当外や件数0のイベントの担当には送らない／0件は Run だけ／再確認（無効・メール未確認・メールなし・権限喪失・全体管理者の降格・件数の消失・担当の付け替え・メール変更・期限）／SMTP未設定（DisabledEmailSender・送信器なし・偽の送信器）は成功にならず期限で `Expired`／Transient のバックオフと5回で打切り・`RetryWindow`・Permanent・送信器の例外／lease／Message-ID一定／氏名・曲名・理由・メール・URL が本文・保存列・ログに出ない／`Day`×`UserId` の一意制約。比較は実行ごとに変わるIDの順序に依存させない（Idで並べてから比べる）。`scripts/authentication-source-checks.py` の WP25 PR⑪ ブロックが、作る経路・更新する経路・ログ／時刻直読みなし・`Program.cs` 無変更・文書の追随を検査する。

## 未実装・要確認

- **要確認：オプトアウト**。管理者本人が日次ダイジェストをOFFにする手段は作っていない（仮判断。全体管理者・担当管理者は全員受け取る）。OFFの列（利用者または担当ごと）が要るなら、**新しいmigration**（列の追加と差分記録）と設定UIを別PRで行う。
- 日次の保持期間（`DailyDigestRuns`／`DailyDigestMails` の整理）は決めていない（後続）。
- 失敗（`Failed`）を知らせる画面・再送操作は無い。UI・mockの文面（前日・件数のみ）への合わせ込みは未実施。
- 実メールの到達・SMTP実接続・TLS経路は未確認（ユーザー作業）。
