# 一般配布向けの導入手順（Docker・直接TLS／信頼プロキシ・ドメイン移転）

SEMを、特定のホスト（DXP・NAS）やsem-cd（自動更新）に依存せず、Dockerだけで導入するための手順。**この文書の範囲は導入設定の案と、ローカルでの合成検査まで**。実環境への導入・公開は運用者の作業で、AIは行わない。秘密値・実メール・実ドメインをリポジトリ・PR・台帳・ログへ書かない。

## 前提と範囲

- 配る単位はDockerイメージ（`deploy/Dockerfile`。linux/amd64、非root `app`、`/data` が保存領域、内部ポートは8080）。設定は環境変数だけで、設定ファイルは要らない。
- 設定例：[`deploy/examples/compose.direct-tls.yaml`](../../deploy/examples/compose.direct-tls.yaml)（直接TLS）、[`deploy/examples/compose.trusted-proxy.yaml`](../../deploy/examples/compose.trusted-proxy.yaml)（信頼プロキシ）。どちらも `<...>` を埋める例で、そのままでは起動しない。
- 含まない（別の判断・作業）：イメージの配布先と公開範囲（現在のCDはghcr.ioへ公開する運用で、配布先はGitHubのコンテナレジストリに決定。公開設定の状態は下の「イメージの取得先」）、自動更新の仕組み、PostgreSQL、実機での導入確認。
- 現行の運用環境（sem-cd・NPM・固定ホスト）の手順は [INIT-STORAGE-DEPLOY](../auth/INIT-STORAGE-DEPLOY.ja.md) のままで、この文書は置き換えない。

## イメージの取得先と版の選び方

- 取得先は `ghcr.io/jp-raub/sem`（GitHubのコンテナレジストリ。QDI1で決定）。**公開パッケージであれば、ログインなしで `docker pull` できる**。対応は `linux/amd64` だけ。
- タグは `sha-<コミット>-run-<番号>-<回>` の形だけで、`latest` や版番号のタグは無い。**版は、GitHubのリリースの `candidate.json` にある `image`（`ghcr.io/jp-raub/sem@sha256:…`）をdigestで固定して使う**（リリースは `sem-cd-<コミット>-…` の名前で、検証済みの候補ごとに作られる。プレリリース表示）。例のcomposeの `<digest>` はこの値で置き換える。
- 版を上げるときは、`/data` と `/backup` を複製してからdigestを差し替える。**新しい版のmigrationを適用した後に古い版へ戻すと、migrationが一致せず起動を拒否される**ので、戻す場合は複製から戻す。
- 更新の自動化（sem-cd）は、この配布構成には含まれない。

## 共通の設定

|環境変数|内容|
|---|---|
|`SEM_APPLICATION_MODE`|`authenticated`（実認証）。未指定は画面デモで、保存しない|
|`SEM_AUTH_ORIGIN`|利用者が開く正式なHTTPS Origin（`https://<ホスト名>[:ポート]`、末尾スラッシュなし）。**ホスト名がパスキーのRP IDになる**ため、運用開始後に変えると既存のパスキーは使えなくなる（後述）。HTTPSかつHostがこの値と一致しない要求は、ヘルス確認を除きすべて400|
|`SEM_AUTH_DATABASE`・`SEM_AUTH_KEYS_DIRECTORY`・`SEM_AUTH_BACKUP_DIRECTORY`|`/data` の中のDB・鍵・保全先（例は `/data/db/sem.sqlite`・`/data/keys`・`/data/backup`）。3つは互いに入れ子にしない|
|`SEM_AUTH_TRUSTED_PROXIES`|信頼プロキシだけで設定（後述）。直接TLSでは設定しない|

メールの送信設定（SMTP）は環境変数ではなく、初回設定の画面（または管理画面の「メール設定」）で入れる。TLS必須（STARTTLSまたはSSL）で、公的に信頼された証明書が要る。

## 初回の導入の流れ

1. 構成を選び、例のcomposeを複製して `<...>` を埋める（下の「直接TLS」か「信頼プロキシ」）。
2. 空の `sem-data` volumeで起動する。DB・鍵が無い実認証の配置は、初期化待ちのWeb画面で受ける（既定で有効）。
3. 起動ログ（`docker compose logs sem`）の `SEM_SETUP_CODE` の行のコードを、公開Originの画面へ入力し、画面の案内に従ってDB・鍵の作成、メール送信（SMTP）の確認、初期管理者の登録（メールのリンクでパスキー登録）を行う。ログが外部へ転送される配置では、Web経路を使わずCLIで初期化する（`SEM_SETUP_WEB=disabled`）。詳細と信頼境界は [INIT-STORAGE-DEPLOY](../auth/INIT-STORAGE-DEPLOY.ja.md) の「Web経路」。
4. `/health/ready` が200になることを確認する。

## 構成A：直接TLS（プロキシなし）

- イメージ内のKestrelが証明書を読んでHTTPSで待ち受ける。例は `ASPNETCORE_URLS=https://+:8443` に、証明書（PEMの全チェーン）と秘密鍵のパスを `ASPNETCORE_Kestrel__Certificates__Default__Path`／`…__KeyPath` で渡す（ASP.NET Coreの標準設定で、SEM固有の設定ではない）。公開の443をコンテナの8443へ割り当てる。
- 証明書と鍵は読み取り専用でマウントし、`app` ユーザーが読める権限にする。**証明書は起動時にだけ読み込まれる**ため、更新（例：ACMEクライアントによる更新）の後はコンテナを再起動する。
- `SEM_AUTH_TRUSTED_PROXIES` は設定しない（転送ヘッダーを一切信頼しない）。
- 例のcomposeにはコンテナのhealthcheckを入れていない（イメージにcurlが無い）。稼働確認は外から `https://<ホスト名>/health/ready` を見る。
- アプリはHSTSを出さない。必要なら、前段（直接TLSでは前段が無いので、運用側の方針）で別途決める。

## 構成B：信頼プロキシ（TLS終端はプロキシ）

- プロキシ（自前のCaddy・nginx・Traefikなど）がHTTPSを終端し、同じdockerネットワーク経由でアプリの8080（平文）へ転送する。アプリはホストへ公開しない。
- `SEM_AUTH_TRUSTED_PROXIES` に、**プロキシが接続してくるIPまたはCIDR**を書く（例はネットワークのサブネットを固定した `172.30.0.0/24`）。そのネットワークへはプロキシだけを参加させる。信頼した範囲のコンテナは、`X-Forwarded-Proto` と `X-Forwarded-For` を偽れる。/8より広い範囲、ホストビットが立った値、空要素、重複は設定エラーになる。
- プロキシの要件：
  - `Host` を公開ホスト名のまま転送する（`SEM_AUTH_ORIGIN` と一致する）。
  - `X-Forwarded-Proto: https` と `X-Forwarded-For` を付ける。クライアントから来た同名ヘッダーは上書きする。
  - 多段プロキシは1段だけ信頼する。
- `/health/live`・`/health/ready` は、平文HTTP・別Hostでも応答する（GET／HEADのこの2パスだけ）。ネットワーク内のhealth確認に使える。

## 日次バックアップ

- `SEM_BACKUP_DIRECTORY=/backup` を設定し、`/backup` を `/data` とは**別のvolume**として渡す（例のcomposeに入れてある）。**未設定ならバックアップ機能は全体が無効**で、静かに取られない。マウントを誤っても起動は止まらず、状態が `unavailable` になるだけなので、導入直後に必ず確認する。
- 実行時刻は管理画面で指定する（既定は毎日03:30 JST）。保持は自動7件、手動は作成から180日。アプリは平文のバックアップを `/backup` に置くところまでを担う。
- 置き場所：DB・鍵・`SEM_AUTH_BACKUP_DIRECTORY` の内側にも外側にも置けない。`app`（UID 1654が通常）が所有するディレクトリが必要で、root実行は拒否される。イメージは `/backup` を `app` 所有で用意するので、**名前付きvolume（例のcompose）は初回にその所有を引き継ぐ**。bind mountは引き継がないので、ホスト側の所有者を先に `app` へ合わせる（所有者が違うと、起動はするがバックアップは取れず `unavailable` になる）。
- 容量：作成のたびに空きが「（DB＋鍵）×2＋64MiB」未満なら何も作らず失敗する。
- **バックアップにはDBとData Protection鍵（平文XML）が一緒に入る**。全体を秘密として扱い、共有を公開せず、`/backup` の外（別の場所・別の機器）へ複製するときは暗号化する。同じ機器の中のバックアップは、機器の喪失を防がない。複製と暗号化は運用側の責任。
- 確認・失敗時の見方・復元は [DAILY-BACKUP-DEPLOY](DAILY-BACKUP-DEPLOY.ja.md)（`backup-status.json` の読み方、復元の手順、実機で確認する項目）。sem-cd前提の記述（`data.tar`・固定設定）はこの配布構成には当てはまらない。
- 検証の区別は末尾の表。別volumeでの作成・復元は実Dockerで一度確認した（検証では初期設定のWeb経路を無効化し、管理者なしで起動している）。

## 使い捨ての試行（初回設定をWebで通す確認）

`scripts/ops/first-setup-trial.sh` は、配布イメージの最新の版から使い捨てのコンテナ `sem-trial`（volume `sem-trial-data`・`sem-trial-certs`、`127.0.0.1:18443`）を1つ立て、初回設定をWebで通すためのもの。本番の配置・volume・sem-cdには触れず、名前かポートが使用中なら何も作らずに止まる。`start` / `code` / `status` / `restart` / `down` の5つ。

- 開く先は `https://localhost:18443`（パスキーのRP IDにIPは使えないため。NASなら `ssh -L 18443:127.0.0.1:18443 …` で手元へ転送）。証明書は使い捨ての自己署名なので警告を進める。
- NASのsshdが `AllowTcpForwarding no` で `ssh -L` が通らないときは、手元のPCで `scripts/ops/ssh-relay.py <SSH接続先>` を動かす（Mac は `python3`、Windows は `python`。どちらも Python 3.8 以上と OpenSSH が要り、鍵でパスワードなしに入れること）。ポート転送ではなく、SSH先の bash の `/dev/tcp` を ssh の標準入出力へつなぐだけで、SSH先の設定は変えず、手元は 127.0.0.1 だけで待ち受ける。
- メール設定は公開されたSMTPが要る（IPアドレス・ループバック・私設アドレスは製品が拒否する）。接続情報は画面へ自分で入力する。
- 使い捨てのDocker（GitHub Actions）で確認済みなのは、起動・二重startの拒否・コード受理・保存先の作成・メール設定の画面までと、down後に何も残らないこと。メール送信・初期管理者・パスキー登録・ログインは、人が実メールで通すまで未確認。

## 鍵の保全（DBと鍵は一組）

- `SEM_AUTH_KEYS_DIRECTORY` のData Protection鍵は、ログインのセッション、招待リンク、チェックインのQR、Pushの購読、メール送信設定のパスワードなど、DBに保存した保護済みの値を守るために使われる（コード上の保護目的の一覧による。個別の挙動は実機で未確認）。**DBと鍵は一組**で、片方だけを入れ替えたり、新しい鍵で既存のDBを開いたりしない。
- 鍵を失う・別の鍵に替えると、保護済みの値は読めなくなる。想定される影響は、全員の再ログイン、未使用の招待リンク・QRの作り直し、Push購読の取り直し、メール送信設定の再入力。パスキー自体はDBにあるが、再ログインの前提として他の保護済みの値を失う点に注意する。
- 鍵は平文のXML（0600）で保存される。volume・バックアップ・複製を、DBと同じ強さで保護する。鍵の自動生成はしない（起動時に無い・不正なら起動を拒否する）。
- バックアップ・復元は鍵も一緒に扱う（[日次バックアップ](#日次バックアップ)）。

## ドメイン（Origin）を移転するとき

パスキーはRP ID（`SEM_AUTH_ORIGIN` のホスト名）に結び付く。**ホスト名が変わると、旧ホストで登録したパスキーは新ホストでは使えない**（SEMはホスト名そのものをRP IDにする。サブドメインの変更も同じ）。旧ドメインのパスキーが新しいドメインで引き続き使えると案内しない。

1. 事前：全体管理者・特権アカウントの利用者と、メールが届くことを確認する。新ドメインのDNSと証明書（またはプロキシ）を用意する。イベントの開催中・直前の移転は避ける。
2. 停止して `/data` と `/backup` を一式複製する。
3. `SEM_AUTH_ORIGIN`（と、使っていれば信頼プロキシ・証明書）を新ドメインへ変えて起動する。メール・QR内のリンクは新Originで作られる。**旧メール・旧QRのリンクは使えない**ので、配布済みのものは作り直す。
4. 全利用者はパスキーを再登録する。
   - 一般の利用者・イベント管理者：全体管理者が管理画面から復旧を始める（[PASSKEY-RECOVERY](../auth/PASSKEY-RECOVERY.ja.md)）。
   - 特権アカウント・最後の全体管理者：管理者起点の復旧の対象外なので、運用者が `--host-operator emergency-recovery` で復旧リンクを送る（同文書「PR③b」）。**全体管理者がログインできないと管理画面から復旧を始められないので、この人を先に復旧する**。
5. 旧ドメインの経路を止める（旧Originでの公開を閉じる。リダイレクトしてもパスキーは移らない）。Pushの購読は端末・Origin単位のため、利用者は新Originで通知を許可し直す想定（**要確認**）。
6. 戻す場合は `SEM_AUTH_ORIGIN` を旧値へ戻す。旧ドメインで登録したパスキーは、旧ドメインで再び使える。

## 検証の区別

|区分|内容|状態|
|---|---|---|
|ローカル（合成環境）|公開した `Sem.Web` を、合成の自己署名証明書で直接TLS起動（init-storage→authenticated）。`/health/*`・`/api/version`・`/` がHTTPSで200、Hostが違うと400|実施|
|ローカル（合成環境）|信頼プロキシ：平文HTTP＋`X-Forwarded-Proto: https` は、`SEM_AUTH_TRUSTED_PROXIES` に接続元（127.0.0.1/32）があるときだけ200。信頼なしだと400|実施|
|静的検査|例のcomposeが、実在する環境変数名だけを使い、秘密値・特定ホスト名を含まない|`scripts/authentication-source-checks.py`|
|実Docker（GitHub Actionsの使い捨て環境・合成データ・1回限り）|`deploy/Dockerfile` からビルドしたイメージで、直接TLS例（自己署名証明書）と信頼プロキシ例（同じネットワークからの `X-Forwarded-Proto`）を起動。直接TLSは health／version／トップが200・別Host 400。別volumeの `/backup` に自動バックアップが作られ（起動から約6分後）、停止して `restore-backup` の `--list`／`--check`／`--confirm` で戻し、再起動して health 200。信頼プロキシは平文400・転送HTTPS 200|実施（2026-12-24。最初の2回は、`/backup` が root 所有になる問題と、検証側の設定の誤りで失敗。前者はイメージ修正で解消）|
|未実施|実プロキシ（Caddy・nginx等）、実証明書（ACME）、実ドメイン、ドメイン移転の再登録、初回設定のWeb経路・メール・パスキーの通し、ログインなしでの取得（公開設定後）、実機（NAS等）|未実施|
