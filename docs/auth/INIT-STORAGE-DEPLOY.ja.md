# init-storage の配備先での実行手順（案・要確認つき）

[INIT-STORAGE](INIT-STORAGE.ja.md) のコマンドを、コンテナ配備（DXPのsem-devなど）で実行するための**手順の案**。**実行はユーザー作業**（実volume・実DB・鍵に触れるため。AIは実行しない）。未確認の前提は「要確認」として分ける。秘密値・実メール・実パスはチャット・PR・Notionへ貼らない。

## 配置の考え方

`deploy/Dockerfile` は `USER app`、`/data/keys` を作成して `/data` を `app` の所有にする。自動更新（sem-cd）は「`/data` のマウントがちょうど1つ」を要求し、停止中に `/data` を丸ごとバックアップする。このため、DB・鍵・保全先は**すべて `/data` の中**に置く。

| 環境変数 | 値の案 | 備考 |
|---|---|---|
| `SEM_AUTH_DATABASE` | `/data/db/sem.sqlite` | `/data/db` は初回に作られる |
| `SEM_AUTH_KEYS_DIRECTORY` | `/data/keys` | 既存の空ディレクトリのままでよい |
| `SEM_AUTH_BACKUP_DIRECTORY` | `/data/backup` | 初回に作られる。DB・鍵ディレクトリの内側・外側のどちらにも置けない制約に合う |
| `SEM_AUTH_ORIGIN` | 公開Origin | 値は共有しない |
| `SEM_APPLICATION_MODE` | `authenticated` | init-storage・setup-privileged の実行時に必要 |

DBを `/data/sem.sqlite` 直下に置く案は、保全先を `/data` の外へ出す必要があり、sem-cdの前提（マウント1つ）と合わないため採らない。

## 手順の案

1. **事前確認（読み取りのみ）**：稼働中のイメージdigest、`/data` のマウント、現在の環境変数名（値は不要）を確認する。`sem-cd status` で更新が止まっていないことを見る。
   `sem-cd status` の `phase` が `waiting` なら失敗ではなく、最新mainの検証済み候補の待機中（`message`に理由：リリース未作成／公開実行中／CI未成功）。`preflight-failed` の `message` には `http 403` などの分類（http状態・timeout・dns・tls・connection・invalid-response）と対象API種別が出る（応答本文・URL・例外文は出さない）。`up-to-date` は最新mainが稼働中で更新なし（`message`は`Running current main <sha12>`）。失敗の確認・解除後や事前確認の失敗後でも、更新なしの回でこの表示へ戻る（内容が変わるときだけ書く）。
2. **自動更新を一時停止する**：`sudo sem-cd pause`。`paused=true` を確認する。
3. **アプリを停止する**：初期化はアプリ稼働中（lease保持）だと `busy` で拒否される。sem-cdが管理するコンテナの停止方法は要確認（開発用の `compose.yaml` で停止・起動しない。別設定のコンテナを作ってしまうため）。
4. **前提検査**：同じイメージ・同じvolume・`app` ユーザーの単発コンテナで `--check` を実行する。
   ```
   docker run --rm --user app -v <volume名>:/data --env-file <一時の環境ファイル> <稼働中と同じdigest> --host-operator init-storage --check
   ```
   `ready-to-initialize` なら次へ。拒否の理由コードは [INIT-STORAGE](INIT-STORAGE.ja.md) の表に従う。環境ファイルは実行後に必ず消す（秘密を含めない設定だけにする）。
5. **初期化**：同じ形で `--confirm` を付けて実行する（`--check` は外す）。成功は `result=initialized migrations=<件数> keys=1`。
6. **特権初期設定**：続けて `setup-privileged`（メール送信設定が必要）を実行する。手順は [PRIVILEGED-SETUP](PRIVILEGED-SETUP.ja.md)。
7. **実認証へ切り替えて起動**：sem-cdの固定設定（root管理）に上記の環境変数を反映して起動し、`/health/ready` と起動ログに `SEM_PRODUCT_STARTUP_REJECTED` が出ないことを確認する。**固定設定の編集とsem-cdの再開手順は、既存の再設定手順に従う**（installerの再実行はしない）。
8. 確認後に `sudo sem-cd resume`。`blocked=false`、`observed_running=true` を確認する。

## ローカル通しリハーサルで分かったこと（合成環境・非rootの製品dll。実機は未確認）

`init-storage --check/--confirm` → `setup-privileged`（STARTTLSのダミーSMTP）→ 実認証で起動 → 確認リンク → パスキー登録 → ログイン → イベント作成まで通った。同じ状態での再実行は `database-present` で拒否され、アプリ稼働中の `setup-privileged` は `storage-not-ready`（lease排他）で拒否された。root実行は `root-not-allowed`。そのうえで、実機の前に知っておくこと。

1. **「data」の意味**：`init-storage` が検査する「data」は `SEM_AUTH_DATABASE` の**親ディレクトリ**（上の案では `/data/db`）で、`/data` ではない。`/data/keys` と `/data/backup` はその外の別ディレクトリとして扱われる。
2. **保全スナップショットは起動時に整理される**：コンテナ起動、`init-storage`、`setup-privileged` のたびに `startup-*` が1つ増えるが、起動時（リース取得後）に保全先直下の形式一致する `startup-<UTC時刻>-<GUID>` ディレクトリを新しい16件（今回分を含む）へ古い順に整理する。形式外の名前・通常ファイル・リンクは触れず、内部にリンクを含むものは残す。整理後も `startup-*` が32件以上になる場合（形式外の項目が多いとき）は従来どおり `SEM_PRODUCT_STARTUP_REJECTED` で拒否されるため、その場合は運用者が形式外項目を棚卸しする。整理は `backup/` 配下に限り、DB・鍵には触れない。
3. **メールはTLS必須**：STARTTLSまたはSSL接続のみで、平文は選べず、証明書は既定で検証される。自己署名・私設CAのSMTPは使えない（公的に信頼された証明書が必要）。`SEM_MAIL_FROM` は `user@host` 形式のみ。
4. **メール送信失敗時**：`setup-privileged` は作成済みのまま `mail=failed`（終了コード2）になる。原因（証明書・接続・認証）は出力に出ないため、先にSMTP設定を確認し、直したら同じ引数に `--reissue` を付けて再実行する。確認リンクの有効期間は1時間。
5. **環境変数**：必須は `SEM_APPLICATION_MODE=authenticated`・`SEM_AUTH_ORIGIN`（`https://host[:port]`）・`SEM_AUTH_DATABASE`・`SEM_AUTH_KEYS_DIRECTORY`・`SEM_AUTH_BACKUP_DIRECTORY`。プロキシ経由なら `SEM_AUTH_TRUSTED_PROXIES`（カンマ区切りのIPまたはCIDR。例 `172.18.0.0/16`・`fd00::/8`。多段プロキシは1段だけ信頼）。CIDRは /8 より広い範囲（IPv4・IPv6とも /0〜/7）、ホストビットが立った値（例 `172.18.0.1/16`）、不正なプレフィックス長、空要素、重複を `SEM_PRODUCT_INVALID_CONFIGURATION` で拒否する。メールは `SEM_MAIL_SMTP_HOST`・`SEM_MAIL_FROM`（必須）、`SEM_MAIL_SMTP_PORT`（既定587）・`SEM_MAIL_SMTP_SECURITY`（`StartTls`既定／`SslOnConnect`）・`SEM_MAIL_SMTP_USERNAME`＋`SEM_MAIL_SMTP_PASSWORD_FILE`（両方か両方なし）。`SEM_AUTH_*` と `SEM_MAIL_*` を `demo` のまま混在させると起動が拒否される。
6. **起動条件**：作業ディレクトリは `/app`（イメージの `WORKDIR`）。上書きすると `mock-manifest.json` が見つからず起動に失敗する。実認証では、HTTPSかつHostが `SEM_AUTH_ORIGIN` と一致しないリクエストはすべて400。直接の `http://127.0.0.1:8080` は、ヘルス確認を除き使えない（ヘルス確認の修正は別PR）。
7. **Data Protectionの鍵は平文XML（0600）**で保存される。バックアップの扱いに注意。

## メール送信（SMTP）にBrevoを使う場合の設定案

以前のテストと同じくBrevoのSMTPリレーを使える見込み（TLS必須・公的に信頼された証明書という製品側の条件に合う）。**Brevo側の値は管理画面で確認する**（下の値は一般的な構成で、サービス側の変更で変わりうる。製品のメール送信は実SMTPでの到達を未確認）。

| 環境変数 | 値の案 | 備考 |
|---|---|---|
| `SEM_MAIL_SMTP_HOST` | `smtp-relay.brevo.com` | Brevoの管理画面「SMTP & API」で確認 |
| `SEM_MAIL_SMTP_PORT` | `587` | 既定のまま。STARTTLS |
| `SEM_MAIL_SMTP_SECURITY` | `StartTls` | 既定のまま（465なら `SslOnConnect`） |
| `SEM_MAIL_SMTP_USERNAME` | BrevoのSMTPログイン | アカウントのメールアドレスとは別の値のことがある。共有しない |
| `SEM_MAIL_SMTP_PASSWORD_FILE` | `/data/secrets/smtp-password` など絶対パス | **SMTPキー**（アカウントのパスワードではない）を書いたファイル。値は環境変数・チャット・PR・Notionへ出さない |
| `SEM_MAIL_FROM` | Brevoで検証済みの送信元 `user@host` | 表示名なしのアドレスのみ。未検証だとBrevoが拒否する |

- パスワードファイルは `/data` の中に置く（sem-cdのバックアップ対象になる点に注意）。所有者のみ読み取り可（0600）にし、コンテナの `app` ユーザーが読めること。
- `SEM_MAIL_FROM` の送信元（または送信ドメイン）をBrevoで検証し、可能ならSPF／DKIMを設定する。未設定だと迷惑メール扱いになりうる。
- 無料枠の1日の送信数に上限がある。確認メールは数通なので通常は足りる。
- `setup-privileged` が `mail=failed` になったら、ホスト・ポート・ユーザー名・SMTPキー・送信元の検証状態を順に確認し、直したら同じ引数に `--reissue` を付けて再実行する。
- 設定値の実体は `deployment.private.json` などの固定設定側に置き、リポジトリには置かない。

## 要確認（実機で答えが必要）

- sem-cdが管理するコンテナの停止・起動方法と、固定設定（`deployment.private.json`）へ環境変数を渡す方法。
- 現在の `SEM_APPLICATION_MODE`（demoのはず）と、公開OriginおよびプロキシのIP設定。
- メール送信（SMTP）：Brevoを使う意向（上の設定案）。Brevo側のSMTPログイン・SMTPキー・検証済みの送信元の準備と、パスワードファイルの置き場所の決定（ユーザー作業）。
- volumeの所有UID（`app`。.NETイメージでは通常1654）。bind mountの場合は `lost+found` の有無（あると `data-not-empty` で拒否される）。
- `/data/backup` を置くと、sem-cdの更新時バックアップに保全スナップショットが含まれ、容量が増える（通常は最大16式）。
- 旧イメージへ戻すとmigrationが一致せず起動を拒否される。巻き戻しの運用を決める。

## 未実施の区別

この手順は**ローカルの合成検査とCIで検証したコマンド**に基づく案で、実機（DXP）・実volume・公開環境での実行は未実施。パスキーの実機ログインは、ここまでが完了してから別途確認する。
