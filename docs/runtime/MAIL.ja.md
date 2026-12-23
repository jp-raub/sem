# メール送信基盤（WP01）

認証・復旧・通知メールの共通の送信口。要件の正本はNotion「要件・整合性・テスト観点」F02／F11。

## 現在の範囲

- 送信抽象 `ISemEmailSender`（`src/Sem.Authentication/Mail/`）。結果は `Accepted`／`NotConfigured`／`TransientFailure`／`PermanentFailure`。`Accepted` は送信側サーバーの受理だけで、受信・閲覧・exactly-onceは保証しない。
- 設定の読み先（[MAIL-SETTINGS-REWORK-DESIGN](MAIL-SETTINGS-REWORK-DESIGN.ja.md) 5.3 段1）：**DBの有効設定だけ**（表 `MailSettingsState` が指す検証済みの改訂）。無ければ `NotConfigured`。環境変数 `SEM_MAIL_*` は**読まない**（値も検査しない）。値は診断・ログ・例外へ出さない。
- 送信器は `ConfiguredEmailSender` を常に登録する。DBに有効設定が無い間は常に `NotConfigured`（従来の `DisabledEmailSender` と同じ）。業務メール・認証メール・通知メールは同じ送信器を通る。（`MailSettings` 型・`SmtpEmailSender` の環境変数用の経路は、段2＝PR-5で削除する。）
- DBの有効設定では、差出人名つき（`MailboxAddress(名前, アドレス)` で符号化。改行・制御文字の名前は送らない）で送り、パスワードは Data Protection（目的 `SEM.MailSettings.v1`）で保護済みの値を送信のたびに復号する。状態表の `Epoch`・有効改訂IDが変われば次の送信から読み直す（再起動不要）。有効設定が使えない（未検証・復号できない・値の不正）ときは環境変数へ戻らず `NotConfigured`。
- 配置に `SEM_MAIL_*` が1つでも残っていれば、起動は続け、値は読まず、起動時に固定語 `SEM_MAIL_ENV_RETIRED` を1行だけ出す（Q45=A。自動更新で起動が止まらないため。値は出さない）。以前の版は DBの有効設定があるとき `SEM_MAIL_ENV_IGNORED`、環境変数だけで動作中のとき `SEM_MAIL_ENV_IN_USE` を出していた（`mail-env-check.sh` は3つとも読む）。
- 失敗の分類：4xx・通信断・タイムアウト・接続拒否は `TransientFailure`、5xx・認証失敗・証明書検証失敗・宛先不正は `PermanentFailure`、DBの設定のパスワードが空・復号できない場合は接続せず `NotConfigured`。DBを読めないときも `NotConfigured`。呼び出し側のキャンセルだけは例外として伝播する。
- 証明書は既定の検証を使う。STARTTLSまたは暗黙TLSのみで、環境変数・DBの設定から平文は指定できない。
- ログは出さない。宛先・件名・本文・認証情報・ホストは結果コードにも含めない。
- 実配置（`SEM_APPLICATION_MODE=authenticated`）だけで登録する。環境変数 `SEM_MAIL_*` は読まないため、demoに混在しても起動は拒否しない。

## 設定の入力先

SMTPの設定は管理画面（`#/admin/mail`、初回設定では③）だけで行う。環境変数 `SEM_MAIL_*` とパスワードファイルは使えない（T31 段2で `MailSettings`・環境変数の経路を削除した）。DBに有効設定が無ければ送信しない。

## 未確認・後続

- 検査はloopbackの偽SMTPと合成DB・合成鍵で行い、**TLS経路・実SMTP・実メールの到達・差出人名の受信側表示は未確認**（ユーザー作業）。
- パスワードファイルは所有者のみ読み取り可（0600）にすることを推奨する（実行時の強制はしていない）。
- 再試行規則と、各WPでの用途別アウトボックス利用（既存の `EmailChangeMails` 等）は各WPで扱う。
- 登録・解除メール（WP25 PR⑩。`BusinessNotifications` を `NotificationWorker` が送る）もこの送信口を使う。再試行・期限・未設定時の扱いは [登録・解除メールの接続](../ui/BUSINESS-MAIL-CONNECTION.ja.md)。
- メール設定のWeb UI化（環境変数の廃止を含む）の設計：[MAIL-SETTINGS-WEB-DESIGN](MAIL-SETTINGS-WEB-DESIGN.ja.md)。①表の追加・②送信器の動的化・③設定API（[MAIL-SETTINGS-API](MAIL-SETTINGS-API.ja.md)）・画面（④）・特権設定への組込み（⑤）・環境変数の警告（⑥）は実装済み。環境変数の廃止（⑦）は未実装。

## 配置に残った `SEM_MAIL_*` とパスワードファイルの削除（T31の利用者作業）

`SEM_MAIL_*` は使われません（PR-4以降は読まれません。起動時に固定語 `SEM_MAIL_ENV_RETIRED` が1行出るだけ。以前の版では管理画面の設定が有効なとき `SEM_MAIL_ENV_IGNORED`）。残っていても、起動も送信も止まりません（`tests/Sem.MailSettings.Checks` で、存在しないパスワードファイルを指す `SEM_MAIL_*` が残った状態でも、DBの有効設定で送信が成功することを確認）。ただし、紛らわしいので削除します。

1. 事前確認：`curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/mail-env-check.sh | bash`（`OK ... 環境変数 SEM_MAIL_* は読まれていません…` または `OK ... DBの設定で動作中（…削除してよい状態）` が出ること。`NG ... 環境変数で動作中` なら削除してはいけない）。
2. 削除対象の確認（何も変更しない。値は表示しない）：`curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/remove-mail-env.sh | sudo bash`。更新役の固定設定（`/etc/sem-cd/config.json`）が指す設定ファイルの `SEM_MAIL_*` の項目名と、パスワードファイルの場所（コンテナ内・ホスト側）が出る。
3. 削除と作り直し：`curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/remove-mail-env.sh | sudo bash -s -- --apply`。更新の最中（status の in_progress）なら終わるまで待つ（上限40分。`--wait <分>` で変更、0で待たず中止。上限に達したら何も変えずに終わる。更新役が動いていないのに途中段階が残る場合は、`pulling` だけ続け、それ以外は中止）／更新役を一時停止／設定を退避（権限・所有者を保つ）／`SEM_MAIL_*` の項目だけを削除／更新役と同じ引数（image.override・`--no-deps`）でSEMのコンテナだけを作り直す／準備完了と変数の消滅を確認／失敗したら退避した設定へ戻す。`/secrets` のマウントは外さない（ほかの秘密ファイルが入っている可能性）。パスワードファイル本体はこの手順では消さない（別の手順で、参照が無いことを確かめてから削除する）。元へ戻す：同じURLに `--restore`。実機（NAS）での実行は未実施。
4. 確認：アプリを再作成したあと、もう一度 `mail-env-check.sh` を実行し、固定語が `SEM_MAIL_ENV_RETIRED`（#537より前の版では `SEM_MAIL_ENV_IGNORED`）から、何も出ない状態（`??` の案内。起動ログに固定語が無いだけで異常ではない）に変わること。管理画面（`#/admin/mail`）は引き続き「設定されています」のまま。（画面の「環境変数の設定が残っています」の警告は T31 段2（#538）で廃止した。#538より前の版では、削除後に消える。）
5. もし送信に問題が出たら、管理画面でDBの設定を確認する（環境変数へ戻す必要はない）。
