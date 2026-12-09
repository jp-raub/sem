# メール送信基盤（WP01）

認証・復旧・通知メールの共通の送信口。要件の正本はNotion「要件・整合性・テスト観点」F02／F11。

## 現在の範囲

- 送信抽象 `ISemEmailSender`（`src/Sem.Authentication/Mail/`）。結果は `Accepted`／`NotConfigured`／`TransientFailure`／`PermanentFailure`。`Accepted` は送信側サーバーの受理だけで、受信・閲覧・exactly-onceは保証しない。
- 設定 `MailSettings`。環境変数で受け取り、値は診断・ログ・例外へ出さない。
- SMTP実装（`SmtpEmailSender`、MailKit 4.18.2）。設定があれば登録し、無ければ `DisabledEmailSender`（常に `NotConfigured`）。タイムアウトは15秒。
- 失敗の分類：4xx・通信断・タイムアウト・接続拒否は `TransientFailure`、5xx・認証失敗・証明書検証失敗・宛先不正は `PermanentFailure`、パスワードファイルが読めない・空は接続せず `NotConfigured`。呼び出し側のキャンセルだけは例外として伝播する。
- 証明書は既定の検証を使う。STARTTLSまたは暗黙TLSのみで、環境変数から平文は指定できない。
- ログは出さない。宛先・件名・本文・認証情報・ホストは結果コードにも含めない。
- 実配置（`SEM_APPLICATION_MODE=authenticated`）だけで登録する。demoに `SEM_MAIL_*` が混在する場合は起動を拒否する（`SEM_PRODUCT_MIXED_CONFIGURATION`）。

## 設定キー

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

- 検査はloopbackの偽SMTPで行い、**TLS経路・実SMTP・実メールの到達は未確認**（ユーザー作業）。
- パスワードファイルは所有者のみ読み取り可（0600）にすることを推奨する（実行時の強制はしていない）。
- 再試行規則と、各WPでの用途別アウトボックス利用（既存の `EmailChangeMails` 等）は各WPで扱う。
- 登録・解除メール（WP25 PR⑩。`BusinessNotifications` を `NotificationWorker` が送る）もこの送信口を使う。再試行・期限・未設定時の扱いは [登録・解除メールの接続](../ui/BUSINESS-MAIL-CONNECTION.ja.md)。
- メール設定のWeb UI化（環境変数の廃止を含む）の設計：[MAIL-SETTINGS-WEB-DESIGN](MAIL-SETTINGS-WEB-DESIGN.ja.md)（設計のみ・未実装）。
