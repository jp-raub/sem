# 新規インストールの初期化（運用者コマンド `init-storage`）

要件の正本はNotionの要件・整合性・テスト観点。ここには実装の契約・安全設計・手順の仕様だけを置く。**実volume（sem-dev等）での実行はユーザー作業であり、本書は手順の仕様**（このリポジトリの検査は合成の一時ディレクトリだけで行う）。

## 目的と範囲

- 作るもの：**DB（既存migrationを全て適用済み）・Data Protection鍵1本・保全先directory**だけ。
- 作らないもの：利用者・`SiteStates`の内容・メール・パスキー。管理者の作成は続けて `setup-privileged`（[PRIVILEGED-SETUP.ja.md](PRIVILEGED-SETUP.ja.md)）で行う。
- 新しいmigration・モデル変更は伴わない。適用するのは既存の `SqliteStorageInitializer`（空DBへ既存migrationを適用）だけ。
- アプリの起動時に自動でDB・鍵を作ることは**しない**（[PRODUCT-CONNECTION.ja.md](PRODUCT-CONNECTION.ja.md)）。新規作成はこのコマンドだけ。

## 前提

- Linux。**root以外**で実行する（`root-not-allowed`）。所有者UIDの照合は作らない（PRIVILEGED-SETUPの既存の仮判断に従う）。
- アプリ・worker・他の保守処理が停止している（同じ `sem.runtime.lock` を `StorageLease` で排他する）。
- 本番と同じ環境変数：`SEM_APPLICATION_MODE=authenticated`・`SEM_AUTH_ORIGIN`・`SEM_AUTH_DATABASE`・`SEM_AUTH_KEYS_DIRECTORY`・`SEM_AUTH_BACKUP_DIRECTORY`、任意で `SEM_AUTH_TRUSTED_PROXIES`。`SEM_MAIL_*` は読まれない（メールはDBの有効設定だけ）。
- 配置が「空」であること：
  - DB（`-wal`・`-shm`・`-journal` を含む）が無い。
  - `data`（DBの親directory）の中身は、空の `keys/` と `sem.runtime.lock`（0バイトの通常ファイル）だけ。
  - 鍵directory・保全directoryは「無い」か「空directory」。
  - 既存directoryにグループ・その他の書込権限が無い（0700を推奨）。親directoryは存在する（`mkdir -p` はしない）。
  - リンク（symlink。リンク切れを含む）が経路に無い。

## 実行方法

```
dotnet Sem.Web.dll --host-operator init-storage --check     # 前提検査のみ。何も作らず、leaseも取らない
dotnet Sem.Web.dll --host-operator init-storage --confirm   # 初期化
```

- `--check` と `--confirm` は同時に指定できない。未知・重複・値付きの引数は `usage` で拒否する（値は出力しない）。
- Webホストへは進まず、終了コードで終わる。

## 結果

|終了|出力|意味|
|---|---|---|
|0|`SEM_HOST_OPERATOR_OK command=init-storage result=initialized migrations=<件数> keys=1 snapshot=<ID>`|初期化し、製品と同じ検査（`ProductStorage.OpenAsync`）で事後検証済み|
|0|`SEM_HOST_OPERATOR_OK command=init-storage result=ready-to-initialize`|`--check` のみ。前提を満たす|
|1|`SEM_HOST_OPERATOR_REJECTED reason=<語>`|何も作らずに拒否（下表）|
|1|`SEM_HOST_OPERATOR_FAILED command=init-storage stage=<段階> rollback=complete\|incomplete`|確定前に失敗し巻き戻した。段階は `create-database`・`migrate`・`generate-keys`・`verify`・`place`・`cleanup`|
|2|`SEM_HOST_OPERATOR_PARTIAL command=init-storage result=initialized verify=failed` または `cleanup=incomplete`（`next=check-startup`）|配置は確定済み。事後検証または後片付けが失敗した（配置物は消さない）|
|1|`SEM_HOST_OPERATOR_FAILED stage=unexpected type=<型名>`|想定外の例外（型名だけ）|

拒否の語：`usage`（引数）・`confirm-required`・`configuration`（設定不正）・`demo`・`unsupported-platform`・`symlink`・`invalid-layout`（親が無い等）・`unsafe-permissions`（他者が書ける既存directory）・`root-not-allowed`・`permission-denied`・`busy`（leaseを保持中。アプリ起動中や別の初期化）・`database-present`・`database-residue-present`（`-wal`等の残存）・`keys-present`・`backup-present`・`data-not-empty`・`staging-present`（作業領域の残存）。

出力はこの固定語・件数・スナップショットID・例外の型名だけで、パス・環境変数の値・鍵XML・例外本文・SQLite本文を出さない。DataProtection／EFのログ出力先は登録しない。

## 安全設計（順序が本体）

1. lease無しで前提を検査する（何も作らない）。リンク・DB残存・中身のある鍵／保全先・未知ファイル・作業領域残存・権限・root・親directoryを確認する。
2. `data` が無ければ0700で作り、`StorageLease` を取る（失敗は `busy`）。取得後に前提検査をやり直す（検査と取得の間の変化への備え）。無い鍵／保全directoryを0700で作る。
3. 作業領域 `<data>/.sem-init-<id>/`（DB・保全先・`manifest.json`）と `<keys>/.sem-init-<id>/`（鍵）で作る。DBは0バイトの空ファイルを0600で作ってから開き、既存migrationを適用して閉じる（`-wal`等が残らないことを確認）。鍵は標準の `IKeyManager.CreateNewKey` で1本だけ（自動生成は無効）、0600。`manifest.json` にDBと鍵のsha256を記録する。
4. 作業領域だけで組んだ設定に、**製品の受入条件そのもの**（`ProductStorage.OpenAsync`）を実行して配置前に検証する。
5. 配置：鍵 → **DBを最後**に、上書きなしで移す。DBの配置が**確定点**。途中で止まっても、DBが無い間は製品の検査が「DB無し」で拒否する。
6. 今回の作業領域だけを削除し、lease解放後に本番設定で `OpenAsync` を実行して事後検証する。

確定点前の失敗は、配置済みの鍵を作業領域へ戻して作業領域を削除し、**今回作った**空の鍵／保全directoryだけを消す。元からあったもの（空の `keys/`・空の保全directory・`sem.runtime.lock`）と、今回作った `data`（ロックファイルを含むため）は消さない。巻き戻した後は、そのまま再実行できる。自動の再開・清掃はしない。

## 中断された場合の手動確認（`staging-present`・`keys-present` で拒否されたとき）

プロセスの強制終了などで巻き戻しが走らなかった場合、次の残骸が残り得る。**DBが無い（`SEM_AUTH_DATABASE` のファイルが存在しない）ことを最初に確認する。DBがあるなら初期化は確定済みで、消すものは無い。**

1. アプリ・他の保守処理が停止していることを確認する。
2. `data` 配下の `.sem-init-<id>/manifest.json` を読む（DBと鍵のsha256が書いてある）。
3. 鍵directoryに `key-*.xml` が残っている場合は、`manifest.json` の鍵ファイル名・sha256と**一致するものだけ**を、作業領域 `keys/.sem-init-<id>/` の鍵と同じ内容であることを確かめてから除去する。manifestに無い鍵は初期化と無関係なので触らない。
4. `data/.sem-init-<id>/` と `keys/.sem-init-<id>/` を除去する。
5. `--check` で前提を満たすことを確認してから `--confirm` を再実行する。

## 続けて `setup-privileged` へ進む

1. 初期化が `result=initialized`（終了0）であることを確認する。終了2のときは、アプリ停止のまま `setup-privileged` を試すか、起動して `SEM_PRODUCT_STARTUP_REJECTED` が出ないことを確認する（`next=check-startup`）。
2. DBにメールの有効設定がある配置で（環境変数 `SEM_MAIL_*` では送れない）`setup-privileged --email … --display-name … --confirm` を実行する。以降は [PRIVILEGED-SETUP.ja.md](PRIVILEGED-SETUP.ja.md) のとおり。
3. 事後検証の `OpenAsync` は保全スナップショット（`startup-*`）を保全先に1つ作る。起動時の整理（新しい16件を残して古い形式一致の保全を削除）は製品の`OpenAsync`が共通で行うため、`init-storage`にも同じ方針が適用される。

## 検証（合成のみ）

`tests/Sem.Hosting.Checks`（`InitStorageChecks.cs`）：一時ディレクトリの合成配置で、正常系（空状態・空 `keys/`・空の保全先・ロックファイルのみ）、拒否14種以上（何も作らないことをTree一致で確認）、確定前の失敗注入5段階（巻き戻しと再実行）、事後検証の失敗（終了2）、二重実行、出力に番兵・パス・例外本文が出ないこと、初期化直後の `setup-privileged` が終了0になること。権限系（親0500の `permission-denied`）はroot実行では未実施で、その旨を出力する。**実volume・実機・公開応答は検証していない。**

## 仮判断

- 所有者UID・グループの照合は作らない（既存の仮判断に従う）。
- ディレクトリのfsyncは行わない（ファイルは `Flush(true)`）。配置後の事後検証で読み戻しを確認する。
- 中断残骸の自動清掃はしない（誤って他のデータを消さないため、手動手順を用意する）。

配備先（コンテナ）での実行手順の案は [INIT-STORAGE-DEPLOY](INIT-STORAGE-DEPLOY.ja.md)。
