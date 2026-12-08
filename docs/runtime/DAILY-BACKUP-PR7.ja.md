# 日次バックアップ PR7「復元 第1段階（`--host-operator restore-backup`）」実装記録

設計：[DAILY-BACKUP-DESIGN.ja.md](DAILY-BACKUP-DESIGN.ja.md)（10.3 共通の復元コア・10.4 第1段階・11.2 restore drill・13章-12・14・14章のPR7行）。前提：[PR1（作成・検証）](DAILY-BACKUP-PR1.ja.md)・[PR2（保持）](DAILY-BACKUP-PR2.ja.md)・[PR4（自動実行）](DAILY-BACKUP-PR4.ja.md)。

**アプリを止めて、運用者がコマンドで戻す**第1段階だけを実装した。`SEM_BACKUP_DIRECTORY` が明示された実認証配置だけで動き、既定（demo）・未設定では従来どおり拒否する。**Web UI からの復元（第2段階。予約・再認証・起動時適用・画面）は実装していない。** `Program.cs`・`wwwroot`・migration は変更していない。**実DB・実鍵・実volumeには触れていない**（検査は一時ディレクトリの合成DB・合成鍵だけ）。

## 1. 入れたもの

| 場所 | 内容 |
|---|---|
| `src/Sem.Hosting/BackupRestorer.cs`（新規） | 復元の本体。`List`／`CheckAsync`／`ConfirmAsync`、検査用の失敗注入 `RestoreBackupHooks`／`RestoreStage`、結果 `RestoreResult`（固定語・名前・件数だけでパス・例外本文を持たない） |
| `src/Sem.Hosting/HostOperator.RestoreBackup.cs`（新規） | 引数の解釈と、結果→固定語出力・終了コードの対応だけ（`init-storage` と同じ構成） |
| `src/Sem.Hosting/HostOperator.cs` | コマンド名 `restore-backup` の追加と振り分け（設定の読込・demo拒否の後、メール設定の要求より前）。`HostOperatorEnvironment` の末尾に `RestoreBackupHooks? RestoreBackup`（既存の位置引数は不変） |
| `src/Sem.Hosting/BackupRunner.cs` | 作成の本体（コピー・検証・`verified.json`）を `CreateSnapshotAsync` に切り出し、**挙動は変えず**に復元前の退避 `CreatePreRestoreAsync` と共有。`backup.lock` の取得を `TryLock` に、`CheckIntegrity`・`CheckRoot` を `internal` に。`BackupNames` に `PreRestore`（形式 `pre-restore-<UTC>-<guid32>`）。状態ファイル更新で `lastRestore` を消さない |
| `tests/Sem.Hosting.Checks/BackupRestoreChecks.cs`（新規） | 検査（`BackupRunnerChecks` の `partial`。`BackupRunnerChecks.RunAsync` の末尾から実行＝必須CIで毎回） |
| `scripts/authentication-source-checks.py` | PR7 の静的検査 |

## 2. コマンド

```
--host-operator restore-backup --list
--host-operator restore-backup --check   <名前>
--host-operator restore-backup --confirm <名前>
```

設計書10.4では `--check --name <名前>` と書いたが、依頼に合わせて**名前は各フラグの値**にした（`--list`／`--check`／`--confirm` のどれかちょうど1つ。重複・併用・値の欠落・未知の引数は `usage` で拒否）。`--confirm` が無ければ何も書き換えない（破壊的操作は明示の確認引数が必須）。名前は出力へ反映しない。

### 2.1 `--list`（何も書き換えない）

保存先直下の**検証済み**コピー（自動・手動・復元前の退避）を新しい順に出す。未検証の残骸は件数だけ数え、形式外の名前・リンク・通常ファイルは載せない。稼働中でも実行できる。

```
SEM_HOST_OPERATOR_OK command=restore-backup mode=list result=listed count=<n> unverified=<n>
SEM_RESTORE_BACKUP_ITEM name=<名前> kind=auto|manual|pre-restore created=<UTC> migrations=match|mismatch|unreadable
```

`migrations` は `verified.json` の `migrations` が今のイメージの一覧と完全一致か（`match`＝今のイメージで戻せる）。一覧では SHA-256 や DB の中身までは検査しない（それは `--check`）。

### 2.2 `--check <名前>`（何も書き換えない）

設計10.3-1の検査だけ。保存先・今のDB・今の鍵には何も書かない。アプリが稼働中でも実行できる。順に次を調べ、最初に当たった問題の固定語で拒否する。

| 順 | 検査 | 拒否の語 |
|---|---|---|
| 1 | 名前が自動・手動・復元前の形式（`^auto-…`／`^manual-…`／`^pre-restore-…`）に完全一致 | `invalid-name` |
| 2 | 保存先・名前の経路にリンクなし、実ディレクトリ、内部にリンクなし | `link-detected`／`not-found` |
| 3 | `verified.json` が通常ファイルで JSON として読め `files` を持つ（無ければ残骸） | `not-verified` |
| 4 | 記録が `database.sqlite` と `keys/*.xml` だけ（重複・上位参照・不正なSHA-256・`migrations` 欠落を許さない） | `invalid-manifest` |
| 5 | 実体が記録どおり（余分・欠落なし。`-wal`／`-journal`・余分なディレクトリは不一致） | `file-set-mismatch` |
| 6 | 全ファイルの SHA-256 が一致 | `checksum-mismatch` |
| 7 | `PRAGMA integrity_check` が `ok`、`foreign_key_check` が空 | `integrity-failed` |
| 8 | 記録された `migrations` が**今のイメージの一覧と完全一致** | `migration-mismatch` |
| 9 | 鍵XMLに `key` 要素があり、鍵リングから暗号化器が作れる。コピーのDBの適用済みmigrationも一致 | `key-ring-invalid`／`migration-mismatch` |

成功：`SEM_HOST_OPERATOR_OK command=restore-backup mode=check result=restorable name=<名前> kind=<種別> migrations=<件数> files=<件数>`。

### 2.3 `--confirm <名前>`

`--check` の全検査を先に行い、通ったときだけ次へ進む（終了コード 0＝成功、1＝拒否・失敗、2＝確定後の後片付けだけ未完）。

1. **アプリ停止中の確認**：`sem.runtime.lock` が取れなければ `storage-not-ready`（稼働中は何も変えない）。保存先の `backup.lock` が取れなければ `busy`。今のDBが無い・鍵ディレクトリが無い配置は `target-not-ready`、前回の作業領域（`.sem-restore-*`）が残っていれば `staging-present`（人が確認するまで進めない）、今のDB・付随ファイル・各ディレクトリにリンクがあれば `symlink`。
2. **復元前の退避**（10.3-2）：今のDB＋鍵の検証済みコピー `pre-restore-*` を `BackupRunner` と同じ部品で作る。**作れなければ復元しない**（`stage=pre-restore`）。`pre-restore-*` は自動の7件・手動の3件の枠に入れず、**PR2の保持は触れない**。3件以上あれば `pre-restore-limit` で拒否し、人の整理を求める。
3. **作業領域で準備**（10.3-3）：DBと同じ場所の `.sem-restore-<guid>/` に、復元元のDB・鍵をコピーし、記録どおりのSHA-256であることを再確認する（検査後の差し替え対策）。復元元のコピーは書き換えない。
4. **作業コピー上の調整**（10.3-5・6・7。1つのトランザクション）：
   - 全利用者の `SecurityStamp`（と `ConcurrencyStamp`）を更新＝既存のログインをすべて無効にし、バックアップ以降の失効が戻ってしまう分も実質的に効かせる。
   - 未送信・送信中の配信を送らない状態にする（Q4：送らない）：`DailyDigestMails`・`BusinessNotifications`・`EventPushDeliveries` は `Pending`／`Sending`→`Cancelled`、`ManualNotificationPushDeliveries` は `Pending`／`Claimed`→`Suppressed`（`Claim`・`LeaseUntil` は空に）。送信済み・結果不明（`Unknown`）・失敗には触れない。
   - 監査 `BackupRestored`（`ActorId`＝`host-operator`、`EntityId`＝復元元の名前、`Detail`＝`source=<名前> pre=<退避の名前>`）。
5. **配置前の検証**：作業コピーで整合・鍵リング・migration を再検証。
6. **上書きしない入れ替え**（10.3-4）：今のDB（`-wal`・`-shm`・`-journal` も）と今の鍵を作業領域の `old/`・`old-keys/` へ `rename` で退避し、復元側の鍵→DBの順に上書きなしで置く。**鍵は丸ごと復元元のものに置き換わる**（バックアップ以降に増えた鍵は外れ、退避の `pre-restore-*` に残る）。
7. **配置後の検証→起動時検証**（10.3-8）：配置したDB・鍵を `lease` 保持のまま再検証し、`lease` を手放して製品と同じ `ProductStorage.OpenAsync`（起動時保全の作成を含む）を通す。
8. **失敗時の巻き戻し**：確定前（上記6〜7を含む）の失敗は、置いた新しいDB・鍵を作業領域へ移し、退避した旧DB・鍵を元の場所へ戻す。戻せたときだけ作業領域を消し、`rollback=complete`。戻しに失敗したとき（または巻き戻しに必要な `lease` を取り直せないとき）は `rollback=incomplete` とし、**退避の名前と作業領域の名前だけ**を出して何も消さない（人の判断を待つ。次の `--confirm` は `staging-present` で拒否）。
9. **記録**（10.3-7）：結果を `backup-status.json` の `lastRestore`（`result`＝`ok`／`partial`／`rolled-back`／`rollback-failed`／`refused`／`failed`、復元元・退避の名前、時刻、段階）に残す。`BackupRunner` の更新でも `lastRestore` は消えない。DB の外に残すのは、DB を戻すと DB 内の記録も戻るため。

出力（固定語・名前・件数だけ）：

```
SEM_HOST_OPERATOR_OK command=restore-backup mode=confirm result=restored name=<名前> preRestore=<名前> snapshot=<startup-…> sessions=revoked users=<n> deliveries=suppressed count=<n>
SEM_HOST_OPERATOR_NOTICE command=restore-backup reverted=revoked-sessions,permissions,passkeys,invitations,backup-schedule next=review
SEM_HOST_OPERATOR_FAILED command=restore-backup stage=<段階> [detail=<語>] rollback=complete|incomplete [preRestore=<名前>] [work=<作業領域の名前>]
SEM_HOST_OPERATOR_PARTIAL command=restore-backup result=restored name=… preRestore=… cleanup=incomplete work=… next=remove-work-directory
```

`NOTICE` は、バックアップ以降の失効・権限剥奪・パスキー削除・招待コード失効が戻っている可能性と、**実行時刻の設定もバックアップ時点に戻ること**を、復元後の確認事項として毎回示す。段階名は `pre-restore`／`prepare`／`adjust`／`verify`／`place`／`verify-placed`／`post-verify`。

### 2.4 共通の前提検査（3コマンドとも）

`ProductSettings`・`BackupSettings` を読み、demo は `demo`、設定不正・混在は `configuration`、`SEM_BACKUP_DIRECTORY` 未設定は `backup-not-configured`。root 実行は `root-not-allowed`（所有者が app の UID になるよう、app と同じ UID で実行する）。保存先がリンクなら `symlink`、無ければ `backup-directory-missing`、グループ・その他が書ければ `unsafe-permissions`。所有者UIDの照合は作らない（既存の仮判断どおり）。

## 3. 検査（`tests/Sem.Hosting.Checks/BackupRestoreChecks.cs`、合成データのみ）

`dotnet run --project tests/Sem.Hosting.Checks -c Release`（既存の検査の末尾で実行。必須CIで毎回）。

- 引数・設定：誤った引数の組合せ、不正な名前、demo・未設定・混在、root、他者が書ける保存先、リンク、保存先なし。**拒否の前後で保存先・data・起動時保全先の全体が変わらない**。
- `--list`：空、件数と新しい順、種別・migration可否（`mismatch`／`unreadable`）、残骸・形式外・リンク・通常ファイルを載せない、稼働中（lease保持）でも出る、書き換えない。
- `--check`：成功、稼働中でも成功、書き換えない（保存先・DB・鍵）。拒否は `not-found`／`not-verified`（欠落・壊れたJSON・`files`なし）／`invalid-manifest`（4種）／`checksum-mismatch`（DB・鍵）／`file-set-mismatch`（余分なファイル・ディレクトリ・鍵の欠落・`-journal`）／`link-detected`（内部リンク・名前がリンク）／`integrity-failed`（壊れたDB・外部キー違反）／`migration-mismatch`（記録の不一致・DBの履歴が未知）／`key-ring-invalid`（`key`要素なし・descriptorなし・XML不正）。各拒否で何も書き換えない。
- `--confirm` の拒否：アプリ稼働中（runtime lock保持）、`backup.lock` を他が保持、残骸、migration不一致、付随ファイルのリンク、前回の作業領域、退避が上限、今のDBなし。いずれも今のDB・鍵・data・保存先を変えず、作業領域・退避を作らない。拒否後に lock はすべて解放されている。
- `--confirm` の成功（rollback journal と WAL の2配置）：行の指紋がバックアップ時点に戻る、鍵がバックアップのものだけになる、付随ファイルが無い、全利用者の `SecurityStamp` が更新されて互いに異なる、未送信・送信中の配信は止まり送信済みは残る、監査 `BackupRestored`、復元元は不変、`pre-restore-*` が検証済みで復元前の内容を持つ、作業領域が残らない、DB・鍵が所有者のみ、起動時保全が作られる、`lastRestore` を記録しその後のバックアップでも消えない、`pre-restore-*` からも戻せる（取り消し）。
- 失敗注入：`RestoreStage` の全6段階、配置後の起動時検証の失敗（起動時保全の上限）。いずれも `rollback=complete` で元のDB・鍵・付随ファイルのバイトに戻り、復元元は不変・作業領域は残らず、`rolled-back` を記録。巻き戻せない場合（退避した旧DBが消えた）は `rollback=incomplete` ・名前だけを出し・検証済みの退避を残し・次の復元を `staging-present` で拒否。確定前にアプリが起動して lock が取れない場合は巻き戻さず `rollback=incomplete`。
- 配信の抑止（3表）：`BusinessNotifications`・`EventPushDeliveries`・`ManualNotificationPushDeliveries` を実スキーマ（CHECK制約）で止める（`DailyDigestMails` は成功の検査の中）。
- 出力：すべての実行の標準出力・標準エラー・状態ファイルに、パス・番兵・利用者ID・メール・SecurityStamp・鍵XML・例外本文が出ない。
- **restore drill**（設計11.2）：別の配置（隔離した一時領域）へ検証済みコピーを持ち込み、`--check`→`--confirm`。表ごとの行の指紋が元のバックアップと一致、復元した鍵で元の鍵が保護した値を読める、`ProductStorage.OpenAsync` が通る、全セッションが失効、未送信の配信が止まる、元の配置は書き換わらない。

## 4. 仮決定（変更したい場合は指摘してほしい）

1. **名前の渡し方**：`--check <名前>`／`--confirm <名前>`（設計書10.4の `--name <名前>` ではなく、依頼どおり）。設計書10.4の例示は実装に合わせて更新した。
2. **`pre-restore-*` からも復元できる**（取り消し）。自動・手動・復元前の3種を `--list` に載せ、`--check`／`--confirm` の対象にする。
3. **鍵は丸ごと入れ替える**（設計10.3-4）。バックアップ以降に増えた鍵は外れる（退避の `pre-restore-*` に残る）。DBが暗号化して持つ値はバックアップ時点の鍵で読める。和集合にする案は取らなかった。
4. **今のDBが壊れていて退避を作れない場合は復元しない**（設計10.3-2「作れなければ復元しない」）。DB・鍵を失った新規の配置へ戻す手順は `init-storage` で空の配置を作ってから `--confirm`（この PR では手順書にしない。PR8）。
5. **未送信配信の抑止範囲**：業務通知メール・日次ダイジェスト・イベントPush・手動通知Push の4表だけ。`EmailChangeMails`・`PasskeyRecoveryMails`（トークン付きの本人確認メール）・旧 `Deliveries` は対象外（設計書の「網羅は未確認」のまま。トークンの有効期限が短く、`SecurityStamp` の更新で関連する操作も無効になるため）。`Unknown`（結果不明）は再送されない状態なのでそのまま。
6. **`lease` の外で起動時検証**：製品と同じ `OpenAsync` は自分で `lease` を取るため、配置後の簡易検証（`lease` 保持）の後に手放して通す。この間にアプリが起動しても、起動側の検証に落ちれば巻き戻す側が `lease` を取り直せず `rollback=incomplete`（何も触らない）。
7. **拒否語**：稼働中は設計どおり `storage-not-ready`。`backup.lock` の競合は `busy`。作業領域の残りは `staging-present`（`init-storage` と同じ語）。
8. **後片付け**：確定後は作業領域（旧DB・旧鍵の退避を含む）を消す。旧状態は検証済みの `pre-restore-*` に残っているため。消せなければ終了コード2（`cleanup=incomplete`）。
9. 作りかけの退避（`pre-restore-*` で `verified.json` が無い）は残骸として残り、PR4の `failed-attempts-limit`（残骸3件）の数に入る。人が確認して消す。
10. 状態ファイルの `lastRestore.scheduleRestoredFromBackup` は常に `true`（時刻設定が戻る旨）。

## 5. 未実施

- **CI（必須6ジョブ）・実機・実NAS/volume・実バックアップの復元・人の受入は未実施**。本記録の検査は一時ディレクトリの合成DB・合成鍵で、**root 実行のため** `TreatAsRoot=false` を差し込んで実行している（`init-storage` の検査と同じ流儀。root 拒否そのものは `TreatAsRoot=true` で別に確かめた）。権限が違う実環境（UID・volumeの所有者）では未確認。
- **実機での復元の実演（設計11.3）**：隔離した配置での `--check`／`--confirm`・起動・ログインの確認は利用者作業。
- コンテナの停止・起動・`sem-cd pause`／`resume` を含む**配置・復元の手順書は PR8**（コンテナ操作の具体的な方法は既存文書でも【未確認】）。
- **第2段階（Web UI の復元予約→再起動時適用）・画面**は未実装（PR9以降。条件は10.4：合成 restore drill が通ること・実機で1回コマンドで戻せること・再起動方針の確認）。
- migration の適用（古い版のバックアップを今のイメージで開く）は未実装（`MIGRATION-APPLY-DESIGN.ja.md`）。migration が違うバックアップは `migration-mismatch` で拒否する。
- SQLite の rollback journal が残る異常停止直後の DB など、実運用の破損パターンの網羅は未確認。
