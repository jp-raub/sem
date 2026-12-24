# Push・メールの実配置手順（ユーザー作業）

実際のPush（VAPID）とメール（Brevo SMTP）を使うための手順。**これらはリポジトリ・PR・Notion・ログへ値を書かない**（鍵・パスワード・実メール・端末情報）。本書の検査コマンドは使い捨ての値でコマンドの形を確認したもので、**実配置・実到達は未実施**。

前提：実配置は `SEM_APPLICATION_MODE=authenticated` のときだけ有効（demoには送信ワーカーがない）。sem-dev を認証モードへ切り替える作業も、あなたの作業。

## 0. 全体の順序

1. VAPID鍵を作る（§1）→ 2. Brevoを用意する（§2）→ 3. 配置先へ置く（§3）→ 4. 再起動して確認（§4）→ 5. 実機で確認（§5）。

任意通知のPushは、全体管理者が切り替える「全体スイッチ」がONのときだけ送られる（既定はOFF）。全体スイッチはサービス管理（`#/admin/users`）の「任意通知のPush配信」で切り替える（[契約](../ui/MANUAL-PUSH-ACTIVATION-CONNECTION.ja.md)）。送信設定（VAPID）が未設定だと、ONでも送られない（画面に警告が出る）。通知ごとのPush指定（オフ／オン／強制）は作成画面で選ぶ（[契約](../ui/MANUAL-PUSH-MODE-CONNECTION.ja.md)）。利用者は通知管理画面で任意通知のPush・日次ダイジェストのオプトアウトを選べる（[契約](../ui/NOTIFICATION-OPTOUT-CONNECTION.ja.md)）。強制送信はオプトアウトを無視して送るが、全体管理者・担当管理者だけが使え、理由が必須で記録される（端末が無い・通知を許可していない場合は送れない）。送信記録の保持日数はサービス管理の「送信記録の保持」で設定でき（既定90日・整数・-1は無期限・0は保持しない）、期限を過ぎた完了済みの送信記録は1時間ごとの削除ジョブが500件ずつ消す（[契約](../ui/NOTIFICATION-RETENTION-CONNECTION.ja.md)）。開催・準備・開始通知のPushは、鍵が揃えば本人の設定どおりに送られる。

## 1. VAPID鍵

自分のPC（作業用の安全な場所）で作る。サーバー上でも可。

1回で済ませる場合は、補助スクリプト（値は表示しない。出すのは公開鍵だけ）を使える。`openssl` と `bash` だけで動く。

```bash
curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/push-mail-setup.sh | bash -s -- vapid "$HOME/sem-secrets"
```

NASなどで**すでに動いているSEM**のPush設定（公開鍵・秘密鍵ファイル・subject）が入っているかは、環境変数を `export` せずに、次の1行で確かめられる（読み取りだけ。docker が使える権限で。値は表示しない）。

```bash
curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/push-mail-setup.sh | sudo bash -s -- live
```

`live`が「注意 秘密鍵ファイル: 権限が広すぎます」と出したときは、送信はできますが安全面の注意です。権限を安全に狭める1行を用意している（確認だけ→変更の順。コンテナの実行ユーザーが読めなくなるときは変更せず、変更後に読めなければ元の権限へ戻す）。

```bash
# 確認だけ（変更しない）
curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/push-mail-setup.sh | sudo bash -s -- key-perms
```

```bash
# 変更（確認で問題がなかったときだけ）
curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/push-mail-setup.sh | sudo bash -s -- key-perms --apply
```

手元のシェルへ環境変数を入れて、形・鍵の一致を確かめたいとき（このシェルの環境変数を読む。動いているSEMの設定は読まない。3つとも空だと「このシェルでは3つとも未設定」と出る）：

```bash
curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/push-mail-setup.sh | bash -s -- check
```

メールの設定は環境変数ではなく管理画面（`#/admin/mail`）で行うため、どちらの検査もメールは対象外。

手で行う場合は次のとおり。

```bash
openssl ecparam -name prime256v1 -genkey -noout -out vapid-ec.pem
openssl pkcs8 -topk8 -nocrypt -in vapid-ec.pem -out vapid-private.pem
```

公開鍵（base64url・パディングなし・87文字）は次で得る。

```bash
openssl ec -in vapid-ec.pem -pubout -outform DER 2>/dev/null | tail -c 65 | base64 -w0 | tr '+/' '-_' | tr -d '='
```

- `vapid-private.pem`（PKCS#8・P-256・4KB以下）が秘密鍵。`vapid-ec.pem` は作業後に削除する。
- 秘密鍵は**volume外の権限限定ファイル**（所有者のみ読取、0600）に置く。バックアップはパスワード管理など別経路で。紛失・漏えいしたら鍵を作り直し、既存の購読は無効になる（利用者は再登録が必要）。
- 公開鍵と秘密鍵が一致しないと送信しない（NotConfigured。成功にしない）。

## 2. Brevo（SMTP）

1. Brevoのアカウントを作り、**送信ドメイン**を追加して認証する：DNSへ Brevo が示す **SPF・DKIM** のレコードを追加し、**DMARC**（`_dmarc` のTXT。最初は `p=none` で監視から）も設定する。認証が通るまで到達率が落ちる。
2. 差出人アドレス（送信ドメインのアドレス）を送信元として登録・確認する。
3. SMTP＆APIの画面で **SMTPキー**を発行する（Brevoのログイン用アドレスがユーザー名、SMTPキーがパスワード）。
4. パスワード（SMTPキー）を、volume外の権限限定ファイル（0600）に1行で書く。

## 3. 配置先の設定

環境変数（値は配置先の設定へ。リポジトリへは書かない）。

| キー | 値 |
|---|---|
| `SEM_PUSH_VAPID_PUBLIC_KEY` | §1の公開鍵（87文字） |
| `SEM_PUSH_VAPID_PRIVATE_KEY_FILE` | `vapid-private.pem` の絶対パス |
| `SEM_PUSH_VAPID_SUBJECT` | `mailto:`＋運用者の連絡先、または `https://` の自サイトURL |

メールの送信設定は環境変数ではなく管理画面（`#/admin/mail`）で行う（`SEM_MAIL_*` は読まれない。T31 段2）。Pushの3つ（公開鍵・秘密鍵ファイル・subject）が揃わなければ、Pushは何も送らず成功にもしない（未送信のまま期限で取消）。メールの設定（管理画面）が無ければ送らない。詳細は [メール設定キー](MAIL.ja.md#設定キー)、[Push配信の接続](../ui/PUSH-DELIVERY-CONNECTION.ja.md)。

## 4. 起動後の確認

- 起動できること（設定の不整合は起動拒否で分かる）。
- 利用者側で通知を許可し、Pushが購読できること（アカウントの通知設定）。
- 失敗したメールは `Failed` として残り、成功扱いにならない（運用画面は未実装。確認はDBの検査用クエリで、**実DBへの接触はあなたの作業**）。

## 5. 実機確認チェックリスト（人の受入）

- **iPhone／iPad**：ホーム画面へ追加したWebアプリでのみWeb Pushが使える（iOS 16.4以降）。ホーム画面から開き、通知を許可する。
- **Android（Chrome）／PC（Chrome・Edge・Firefox）**：サイトで通知を許可する。
- 確認項目：購読→開催通知（準備・開始を含む）が届く／通知を押すと該当画面が開く／購読解除で止まる／任意通知（全体スイッチON・オン／強制・オプトアウトの各場合。強制は理由が記録される）／登録・解除メールが届く（迷惑メールに入らない・SPF/DKIM/DMARCがpass）／日次ダイジェストが翌朝8時（JST）以降に届く／権限を失った管理者に届かない。
- 通知の本文はPushに載せない仕様（固定の汎用文言）。内容は受信箱で見る。
- 結果は台帳へ「実機・人の受入」として記録する（ローカル・CIの検証と混ぜない）。

## 注意

- 鍵・SMTPキー・個人のメールアドレスを、PR・Notion・ログ・スクリーンショットへ出さない。
- 実配置を試す前に、バックアップとロールバック手順を確認する（`docs/auth/INIT-STORAGE-DEPLOY.ja.md`・`PRIVILEGED-SETUP.ja.md`）。
