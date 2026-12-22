# メール送信基盤（WP01）

認証・復旧・通知メールの共通の送信口。要件の正本はNotion「要件・整合性・テスト観点」F02／F11。

## 現在の範囲

- 送信抽象 `ISemEmailSender`（`src/Sem.Authentication/Mail/`）。結果は `Accepted`／`NotConfigured`／`TransientFailure`／`PermanentFailure`。`Accepted` は送信側サーバーの受理だけで、受信・閲覧・exactly-onceは保証しない。
- 設定の読み先（[MAIL-SETTINGS-REWORK-DESIGN](MAIL-SETTINGS-REWORK-DESIGN.ja.md) 5.3 段1）：**DBの有効設定だけ**（表 `MailSettingsState` が指す検証済みの改訂）。無ければ `NotConfigured`。環境変数 `SEM_MAIL_*` は**読まない**（値も検査しない）。値は診断・ログ・例外へ出さない。
- 送信器は `ConfiguredEmailSender` を常に登録する。DBに有効設定が無い間は常に `NotConfigured`（従来の `DisabledEmailSender` と同じ）。業務メール・認証メール・通知メールは同じ送信器を通る。（`MailSettings` 型・`SmtpEmailSender` の環境変数用の経路は、段2＝PR-5で削除する。）
- DBの有効設定では、差出人名つき（`MailboxAddress(名前, アドレス)` で符号化。改行・制御文字の名前は送らない）で送り、パスワードは Data Protection（目的 `SEM.MailSettings.v1`）で保護済みの値を送信のたびに復号する。状態表の `Epoch`・有効改訂IDが変われば次の送信から読み直す（再起動不要）。有効設定が使えない（未検証・復号できない・値の不正）ときは環境変数へ戻らず `NotConfigured`。
- 配置に `SEM_MAIL_*` が1つでも残っていれば、起動は続け、値は読まず、起動時に固定語 `SEM_MAIL_ENV_RETIRED` を1行だけ出す（Q45=A。自動更新で起動が止まらないため。値は出さない）。以前の版は DBの有効設定があるとき `SEM_MAIL_ENV_IGNORED`、環境変数だけで動作中のとき `SEM_MAIL_ENV_IN_USE` を出していた（`mail-env-check.sh` は3つとも読む）。
- 失敗の分類：4xx・通信断・タイムアウト・接続拒否は `TransientFailure`、5xx・認証失敗・証明書検証失敗・宛先不正は `PermanentFailure`、パスワードファイルが読めない・空（DBの設定では復号できない）は接続せず `NotConfigured`。DBを読めないときも `NotConfigured`。呼び出し側のキャンセルだけは例外として伝播する。
- 証明書は既定の検証を使う。STARTTLSまたは暗黙TLSのみで、環境変数・DBの設定から平文は指定できない。
- ログは出さない。宛先・件名・本文・認証情報・ホストは結果コードにも含めない。
- 実配置（`SEM_APPLICATION_MODE=authenticated`）だけで登録する。demoに `SEM_MAIL_*` が混在する場合は起動を拒否する（`SEM_PRODUCT_MIXED_CONFIGURATION`）。

## 設定キー（環境変数。DBに有効設定が無いときだけ使う）

| キー | 必須 | 内容 |
|---|---|---|
| `SEM_MAIL_SMTP_HOST` | はい | SMTPホスト |
| `SEM_MAIL_FROM` | はい | 差出人（表示名なしのアドレス） |
| `SEM_MAIL_SMTP_PORT` | いいえ | 既定587 |
| `SEM_MAIL_SMTP_SECURITY` | いいえ | `StartTls`（既定）／`SslOnConnect`。平文は指定できない |
| `SEM_MAIL_SMTP_USERNAME` | 認証時 | `SEM_MAIL_SMTP_PASSWORD_FILE` と両方指定する |
| `SEM_MAIL_SMTP_PASSWORD_FILE` | 認証時 | パスワードを書いたファイルの絶対パス。値そのものは環境変数で渡さない |

一部だけの指定・不正な値は起動を拒否する（`SEM_PRODUCT_INVALID_CONFIGURATION`）。全て未指定なら送信しない。

## 未確認・後続

- 検査はloopbackの偽SMTPと合成DB・合成鍵で行い、**TLS経路・実SMTP・実メールの到達・差出人名の受信側表示は未確認**（ユーザー作業）。
- パスワードファイルは所有者のみ読み取り可（0600）にすることを推奨する（実行時の強制はしていない）。
- 再試行規則と、各WPでの用途別アウトボックス利用（既存の `EmailChangeMails` 等）は各WPで扱う。
- 登録・解除メール（WP25 PR⑩。`BusinessNotifications` を `NotificationWorker` が送る）もこの送信口を使う。再試行・期限・未設定時の扱いは [登録・解除メールの接続](../ui/BUSINESS-MAIL-CONNECTION.ja.md)。
- メール設定のWeb UI化（環境変数の廃止を含む）の設計：[MAIL-SETTINGS-WEB-DESIGN](MAIL-SETTINGS-WEB-DESIGN.ja.md)。①表の追加・②送信器の動的化・③設定API（[MAIL-SETTINGS-API](MAIL-SETTINGS-API.ja.md)）・画面（④）・特権設定への組込み（⑤）・環境変数の警告（⑥）は実装済み。環境変数の廃止（⑦）は未実装。

## 配置に残った `SEM_MAIL_*` とパスワードファイルの削除（T31の利用者作業）

`SEM_MAIL_*` は使われません（PR-4以降は読まれません。起動時に固定語 `SEM_MAIL_ENV_RETIRED` が1行出るだけ。以前の版では管理画面の設定が有効なとき `SEM_MAIL_ENV_IGNORED`）。残っていても、起動も送信も止まりません（`tests/Sem.MailSettings.Checks` で、存在しないパスワードファイルを指す `SEM_MAIL_*` が残った状態でも、DBの有効設定で送信が成功することを確認）。ただし、紛らわしいので削除します。

1. 事前確認：`curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/mail-env-check.sh | bash`（`OK ... 環境変数 SEM_MAIL_* は読まれていません…` または `OK ... DBの設定で動作中（…削除してよい状態）` が出ること。`NG ... 環境変数で動作中` なら削除してはいけない）。
2. 配置（Composeファイル・`.env`）から `SEM_MAIL_*` の行をすべて削除し、パスワードファイルのマウント指定（`volumes:` の該当行）と、ファイル本体（NAS上）を削除する。
3. アプリを再作成する（更新役が管理するCompose配置の場合は、設定ファイルを直したあと、通常の手順でコンテナを作り直す）。
4. 確認：もう一度 `mail-env-check.sh` を実行し、固定語が `SEM_MAIL_ENV_RETIRED`（以前の版では `SEM_MAIL_ENV_IGNORED`）から、何も出ない状態（`??` の案内）に変わること。管理画面（`#/admin/mail`）が引き続き「設定されています」で、「環境変数の設定が残っています」の警告が消えること。
5. もし送信に問題が出たら、管理画面でDBの設定を確認する（環境変数へ戻す必要はない）。
