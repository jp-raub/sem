# migration適用コア（自動適用の設計 PR②）

設計：[MIGRATION-AUTOMATION-DESIGN](MIGRATION-AUTOMATION-DESIGN.ja.md)（2章の判定・3章の安全策・5.1の②、QMIG3／QMIG4／QMIG10 は既定どおり）。前段：PR①の分類台帳 `src/Sem.Hosting/migration-classes.json`（[FOUNDATION](../storage/FOUNDATION.ja.md) の「migration分類台帳」）。

**このPRは適用コアだけ。** その後、CLI `--host-operator apply-migrations`（④。[設計](MIGRATION-AUTOMATION-DESIGN.ja.md) 8.1）がこのコアを呼ぶ。起動経路への接続（③）は `MigrationStartup`（自動の経路だけ）とメンテナンスホスト（[設計](MIGRATION-AUTOMATION-DESIGN.ja.md) 8.2）。Webの保留画面＝⑤は後続PR。migration・`model-provenance.json`・`wwwroot` は変えていない。

## 1. 入口

| API | 内容 |
|---|---|
| `new MigrationApplier(product, backup, options)` | `backup` は `SEM_BACKUP_DIRECTORY`（`BackupSettings`。未設定なら null） |
| `AssessAsync()` | 読み取り専用の判定。DB・鍵・保存先・状態ファイルへ書かず、lockも作らない。結果 `MigrationAssessment(Decision, Reason, Pending, AuthSafe, Staging)` |
| `RunAsync(trigger, actorId)` | 判定→適用。`trigger` は `Auto`／`Web`／`Cli`。`Web` は監査の ActorId に管理者IDを渡す。結果 `MigrationResult(State, Reason, Stage, Pending, Applied, Backup, RollbackComplete, RunId)` |
| `MigrationLedger.LoadEmbedded()` | 分類台帳（埋め込みリソース `Sem.Hosting.migration-classes.json`。csproj で埋め込み）。実行時は台帳だけを信じ、`Up()` は解析しない |

- `Auto` は判定が `auto`（未適用分が**全て**台帳で `auto`）のときだけ適用する。既存49件は QMIG2 で全件 `manual` なので、**製品の台帳のままでは自動適用は起きない**（判定は `held reason=manual`）。
- `Web`・`Cli`（人の判断）は、方針上の保留（下表の「人が越えてよい」）を越えて適用できる。拒否と物理的な前提の保留はどの経路でも適用しない。
- 失敗後の再実行回数の上限（QMIG8）・確認語・Web の認証は⑤、`--check`／`--confirm` の引数は④で決めた（`--confirm` が人の判断＝`Cli`）。コアは試行回数（`attempts`）を状態ファイルに数えるだけ。

## 2. 判定（設計 2.2・2.3）

判定は次の順。最初に当たったもので決まる。

| 結果 | 理由（固定語） | 条件 | 人が越えてよい |
|---|---|---|---|
| `refused` | `symlink`／`database-missing` | 配置のリンク・DBが無い（DBは作らない） | いいえ |
| `busy` | — | `sem.runtime.lock`（稼働中のアプリ・他の実行）または `backup.lock` を取れない | — |
| `up-to-date` | — | 適用済み＝既知一覧（DBは読むだけ） | — |
| `refused` | `no-history`／`unknown-history`／`downgrade` | 履歴が無い・既知一覧の先頭一致でない・既知より多い（新しいイメージで適用済み） | いいえ |
| `refused` | `integrity-failed`／`legacy-events`／`schema-mismatch` | `integrity_check`・`foreign_key_check`、旧テストイベント残り、schema不一致 | いいえ |
| `held` | `backup-not-configured` | `SEM_BACKUP_DIRECTORY` 未設定（QMIG10） | いいえ |
| `held` | `backup-unavailable`／`space` | 保存先が使えない・DB約2倍＋余裕の空きが無い（`pre-migrate-*` の件数では保留しない。3章） | いいえ |
| `held` | `interrupted`／`previous-failed`／`status-unreadable` | 前回が中断・失敗、状態ファイルが読めない（A4） | はい |
| `held` | `staging-present` | `.sem-migrate-*` が残っている | はい |
| `held` | `ledger-mismatch`／`manual` | 台帳と既知一覧が全件・同順で一致しない、未適用分に `manual` がある（A1） | はい |
| `held` | `too-large` | DBが1GiB超、または未適用分の `rebuildTables` の行数が10万行超（QMIG4） | はい |
| `auto` | — | 上のどれにも当たらない | — |

- schema の検査は、製品の初期化器（`SqliteStorageInitializer.InitializeAsync`）を**原DBのDDLと履歴の行だけを写したメモリ上のDB**に対して実行する（`Sem.Storage` は由来固定のため変えない）。原DBは読み取り専用でしか開かない。
- SQLite は WAL のDBを読み取り専用で開いても `-wal`／`-shm`（SQLite自身の共有ファイル）を作ることがある。DB本体のバイトは変わらない。
- `AuthSafe` は未適用分が全て台帳で `authSafe=true` か（⑤で Web 実行を出す条件に使う）。

## 3. 適用の段階（設計 3.1）

| 段階 | 内容 | 失敗時 |
|---|---|---|
| `backup` | `/backup` に `pre-migrate-<UTC>-<GUID>`（DB＋鍵・`verified.json`）を `BackupRunner` の作成・検証部品で作る。`verified.json` の `migrations` は**適用前**の一覧 | 何も変えていない。`failed` |
| `prepare` | そのDBを `data/.sem-migrate-<runId>/` へ写し、SHA-256 一致を確かめる | 作業領域を残して `failed` |
| `apply` | 作業コピー上で `SqliteStorageInitializer.InitializeAsync`（履歴の先頭一致・schema・整合性の検査込みで `MigrateAsync`） | 同上（原DB不変） |
| `verify` | 作業コピーへ監査 `MigrationApplied`（ActorId：自動 `host-migration`／CLI `host-operator`／Web は管理者ID、Detail：件数・バックアップ名・経路）を書き、整合性・既知一覧との完全一致・鍵リングを検証 | 同上 |
| `swap` | 原DB（`-wal`・`-shm`・`-journal` も。**DB本体を最初に**）を作業領域の `old/` へ退避し、作業コピーを上書きなしで置く | 置いたDBを作業領域へ移し、退避を逆順に戻す（`rolled-back`。戻せなければ `rollback-failed`） |
| `post-verify` | lease を手放し、製品と同じ `ProductStorage.OpenAsync`（起動時保全を含む）。その lease を持ったまま `applied` を記録して確定 | 同上 |
| `done` | 今回の作業領域（退避した原DBを含む）を削除し、以前の失敗した実行の作業領域を片付ける（下の条件） | 成功は取り消さず `partial`（以前の分が残っても `applied` のまま） |

- 置いたDBは rollback journal（`DELETE`）形式になる（復元・バックアップのコピーと同じ）。
- 失敗した実行の作業領域は、人が調べられるようにその時点では残す。後の適用が成功したら（lock を持ったまま）片付ける。残すと次の更新が `staging-present` で止まり続けるため。消すのは、名前が `.sem-migrate-<32桁の16進>` の実ディレクトリで、中身が通常ファイルと空の `old/` だけのもの。リンク（中のリンクを含む）はたどらず残す。中断の戻しで退けたDB（`interrupted-database.sqlite*`）、退避したDB（`old/` が空でない）、想定外の中身があるものも残す。残した（消せなかった場合を含む）ときは `SEM_MIGRATION_LEFTOVER kept=<n>` を出す。片付け方は [DAILY-BACKUP-DEPLOY](DAILY-BACKUP-DEPLOY.ja.md) 7.3。
- 自動ダウングレードはしない。戻すときは**旧イメージ**で `restore-backup --confirm <pre-migrate-*>`（`migrations` が旧イメージと一致するので通る）。

### QMIG3：`pre-migrate-*` を認識する版を先に配置する

`BackupNames.IsRestorableName` は本PRから `pre-migrate-*` を受け付ける（復元の一覧では `kind=pre-migrate`、今のイメージでは `migrations=mismatch`）。**それより前のイメージの `restore-backup` は `pre-migrate-*` を `invalid-name` で拒否する。** 適用前バックアップを旧イメージで戻せるよう、本PRを含む版を **migration を含まない更新として先に配置**してから、migration を含む更新を当てる。`pre-migrate-*` は日次の保持（`auto-*`／`manual-*` の整理）・残骸の数の対象外。**適用に成功した後にだけ**、検証済みの `pre-migrate-*` を名前の日時の新しい順に、今回分を含めて3件残して古いものを自動削除する（自動・Web・CLI で共通。他の名前・未検証・リンクには触れない）。失敗・巻き戻し・中断では何も削除せず、失敗分は次に成功するまでたまる。4回以上前の適用直前には戻せないので、残したいものは `pre-migrate-` 以外の名前で別の場所へ移す。削除に失敗しても適用の成功は取り消さず、`SEM_BACKUP_RETENTION_FAILED kind=pre-migrate stage=<scan|delete|clock-rewind>` を出す。削除が途中で失敗して残った未検証の残骸には以後触れないので、人が確認して消す。

## 4. 記録と出力（設計 3.5）

`data/migration-status.json`（DBと同じディレクトリ。DBの外・0600・一時ファイル経由で置換）。段階の**開始前**に書く。

| 項目 | 値 |
|---|---|
| `state` | `up-to-date`／`applying`／`held`／`failed`／`interrupted`／`refused`／`applied` |
| `stage`・`reason`・`rollback` | 段階・理由の固定語、`rolled-back`／`rollback-failed` |
| `pending`・`backup`・`runId`・`trigger`・`startedAt`・`finishedAt`・`attempts`・`work` | 未適用ID、適用前バックアップ名、実行ID、`auto`／`web`／`cli`、UTC時刻、試行回数、作業領域の名前（パスではない） |

- 巻き戻しが完了しなかった（`rollback=rollback-failed`）記録があれば、どの経路でも `refused reason=rollback-failed`。人がDB・作業領域を確かめてから状態ファイルを退避する。
- `failed`・`interrupted` は人が確認するまで残す（次の自動判定は `previous-failed`／`interrupted` で保留）。人の判断での成功で `applied` に変わる。
- **中断**（`applying` のまま残っている）：次の `RunAsync` は再開せず、退避（`old/`）にDB本体があれば、置かれた新しいDB（あれば）を作業領域へ移してから退避を戻す。結果は `held reason=interrupted`。戻せなければ `refused reason=rollback-failed`。作業領域は削除しない。
- 標準エラー（1行・固定語だけ。パス・例外本文・SQL・鍵・利用者情報を出さない）：`SEM_MIGRATION_APPLIED count=<n> backup=<名前>[ cleanup=incomplete]`、`SEM_MIGRATION_HELD reason=<語> pending=<n>`、`SEM_MIGRATION_FAILED stage=<語> rollback=complete|incomplete`、`SEM_MIGRATION_REFUSED reason=<語>`、`SEM_MIGRATION_INTERRUPTED stage=<語> rollback=complete`、`SEM_MIGRATION_LEFTOVER kept=<n>`。`up-to-date`・`busy` は何も出さない。

## 5. 検証

| 区分 | 内容 | 状態 |
|---|---|---|
| ローカル | `dotnet run --project tests/Sem.Hosting.Checks -c Release`（`MigrationApplierChecks`：製品の台帳で `held manual`・事前判定は書かない、合成の台帳で `auto`→成功・既存行保持・監査・適用前バックアップ・復元の一覧・冪等、CLI・Web の適用、7段階の失敗注入で原DB・鍵がバイト不変・次回 `previous-failed`、4か所のクラッシュ注入→`interrupted`・退避の戻し・CLI で再適用、戻せない中断→`refused rollback-failed`（何も消さず、以後どの経路でも進めない）、`unknown-history`／`downgrade`／`integrity-failed`／`schema-mismatch`／`no-history`／`database-missing` で拒否、QMIG10／QMIG4／台帳不一致／上限で保留、`busy`、出力・状態ファイルに秘密・パスなし） | 実施 |
| ローカル | `tests/Sem.Storage.Checks`・`tests/Sem.Authentication.Checks` の回帰、`scripts/*source-checks.py`・`mock-checks.py` | 実施 |
| CI・実機・実DB・実volume・人の受入 | — | 未実施（このPRの範囲外。起動経路は未接続） |
