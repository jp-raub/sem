# メール送信基盤（WP01）

認証・復旧・通知メールの共通の送信口。要件の正本はNotion「要件・整合性・テスト観点」F02／F11。

## 現在の範囲

- 送信抽象 `ISemEmailSender`（`src/Sem.Authentication/Mail/`）。結果は `Accepted`／`NotConfigured`／`TransientFailure`／`PermanentFailure`。`Accepted` は送信側サーバーの受理だけで、受信・閲覧・exactly-onceは保証しない。
- 設定 `MailSettings`。環境変数で受け取り、値は診断・ログ・例外へ出さない。
- **SMTP実装は未接続**。それまでは設定の有無にかかわらず `NotConfigured` を返し、成功を偽装しない。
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

## 後続

SMTP実装（MailKit）、再試行規則、各WPでの用途別アウトボックス利用（既存の `EmailChangeMails` 等）は別PRで扱う。
