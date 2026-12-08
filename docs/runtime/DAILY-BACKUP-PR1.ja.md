# 日次バックアップ PR1「作成と検証の部品」実装記録

設計：[DAILY-BACKUP-DESIGN.ja.md](DAILY-BACKUP-DESIGN.ja.md)（4〜6章・9章・13章・14章のPR1行）。この文書は PR1 で入れたものと、その範囲で測れた事項の記録である。**製品の起動経路（`Program.cs`）へはまだ接続していないので、既定（demo）・未設定の挙動は変わらない。** 実DB・実鍵・実volumeには触れていない（検査・計測は一時ディレクトリの合成DB・合成鍵だけ）。

## 1. 入れたもの

| 場所 | 内容 |
|---|---|
| `src/Sem.Hosting/BackupRunner.cs` | `BackupRunner`：1件のバックアップを作る。`RunAsync(BackupKind, ct)` は例外を投げず `BackupOutcome`（成否・固定語の段階・名前・バイト数・所要秒）を返す。`BackupNames`：自動・手動の名前形式（設計7.1の正規表現。保持PRが同じ判定を使う） |
| `src/Sem.Hosting/BackupSettings.cs` | `SEM_BACKUP_DIRECTORY` の設定検査。未設定は `null`（機能無効）。demo で設定されていれば `SEM_PRODUCT_MIXED_CONFIGURATION`、不正は `SEM_PRODUCT_INVALID_CONFIGURATION` |
| `src/Sem.Hosting/SnapshotParts.cs` | 起動時保全と共有する部品（鍵ファイル一覧の検査、鍵コピー、鍵XMLの検査、コピー上の鍵リング・migration検証、sha256）。`ProductStorage.OpenAsync` はこれを呼ぶ形に置き換えただけで、検査の内容・順序・例外・`verified.json` の形（`schema`と`files`だけ）は変えていない |
| `ProductSettings.cs` | demo の混在検査の名前に `SEM_BACKUP_DIRECTORY` を足しただけ |
| `tests/Sem.Hosting.Checks/BackupRunnerChecks.cs` | 検査（設計13章の 1・2・3・7・9・10・11 に対応） |

### 1.1 `BackupRunner` の手順

1. 保存先の実体確認（段階 `unavailable`）：存在・パス途中と直下にリンクなし・グループ／他者が書けない・root 実行でない（`RefuseRoot` 既定 true）。`backup.lock` をリンク拒否のうえ `FileShare.None` で開く。取れなければ `busy`（失敗ではないので状態・標準エラーに書かない）。
2. 原本の前提確認（`copy`）：鍵ファイルの条件（1〜256件・`.xml`・1MiB以下・リンクなし）、原DBがリンクでないこと。
3. 空き容量（`space`）：`(DB＋鍵の大きさ)×2＋64MiB` 未満なら何も作らない。
4. 複製（`copy`）：`<kind>-…` ディレクトリ（0700）を作り、原DBを **read-only** で開いて SQLite オンライン backup API で `database.sqlite`（0600）へ、鍵を `keys/` へ写す。複製側は `journal_mode=DELETE` にし、`-wal`・`-shm`・`-journal` を残さない（原DBがWALのとき複製もWAL形式になるため）。
5. 検証（`verify`）：鍵XML（DTD禁止）・鍵リング、`-wal`等の不在、`PRAGMA integrity_check`＝ok、`foreign_key_check`＝0行、適用済み migration が既知の一覧と完全一致（いずれも複製を read-only で開く）。
6. 印付け（`mark`）：全ファイルの sha256 を検査の**後**に取り、`verified.json`（`CreateNew`・fsync）を最後に作る。項目は `schema`(=1)・`files`・`kind`・`createdAt`・`migrations`・`seconds`・`bytes`。作成者・メールは入れない。
7. 状態ファイル `backup-status.json`（0600、一時ファイル経由で置換）：最後の自動・手動の結果（固定語・名前・時刻・バイト数・所要秒）、連続失敗回数、残骸件数。失敗時だけ標準エラーへ `SEM_BACKUP_FAILED kind=auto|manual stage=<固定語>` を1行（成功は書かない）。出力に出るのは固定語・種類・名前・時刻・件数・バイト数・所要秒だけで、パス・例外本文・鍵XML・メールは出ない。
8. 停止（キャンセル）は `cancelled`。

失敗したコピーは**削除しない**（設計7.2-5・既存の起動時保全と同じ）。`verified.json` が無いので検証済みとは扱わず、状態ファイルの残骸件数に数える。

## 2. 仮決定（設計の細部を実装で決めた点。変更したい場合は指摘してほしい）

1. **BUSY／LOCKED の取り直し**：後述の計測のとおり `BackupDatabase` は原DBがロック中だと待たずに失敗するため、`BackupRunner` が空の複製から最大50回（100ms間隔、合計約5秒）取り直す。超えれば `copy` で失敗。起動時保全（`ProductStorage`）は稼働前に1回だけ作るので変えていない。
2. **名前の時刻部**：設計7.1の正規表現（`T`＋9桁）に合わせ `yyyyMMddTHHmmssfff`（起動時保全の7桁小数とは別形式）。自動は JST 日付を前に付ける。
3. **空き容量の余裕**：64MiB（`BackupRunnerOptions.FreeSpaceMarginBytes`）。
4. **`verified.json` の `schema`** は起動時保全と同じ 1（項目を足した形）。
5. **所有者検査**：保存先の所有者までは検査していない（権限ビットとリンクだけ。`app` ユーザー前提の検査は配置文書の範囲）。
6. **`ProductSettings` の demo 混在検査**に `SEM_BACKUP_DIRECTORY` を足した（設計5.2。demo で変数があれば拒否）。
7. **`BackupSettings.Load`** は `ProductSettings` と別の読み込み（`ProductSettings` のレコード形を変えないため）。起動経路（PR4）で `ProductSettings.Load` の直後に呼ぶ想定。

## 3. 測れた事項（ローカル・合成DB。`tests/Sem.Hosting.Checks` が出力する `[計測]` 行）

| 未確認事項（設計2.2・16章） | 結果 |
|---|---|
| SQLite の版 | `Microsoft.Data.Sqlite` が同梱する `SQLitePCLRaw.lib.e_sqlite3` 2.1.12（linux-x64）で `sqlite_version()` = **3.53.3**。**イメージ内の版は未確認**（イメージを作っていない。同じ NuGet 依存なら同じ版のはず【推測】） |
| `BackupDatabase` の挙動 | 呼び出しは1回（`sqlite3_backup_step(-1)` 相当の一括コピー）。**原DBが他の接続の書込みで塞がっていると待たず即座に `SQLITE_BUSY`(5) で失敗する**（接続の `DefaultTimeout` による待ちは効かない。失敗まで約1ms）。このため上記の取り直しを入れた。書込みが途切れる合間があれば成功する（rollback journal の合成負荷で、3回の作成で再取得 0〜4回） |
| rollback journal での所要・書込みへの影響 | 25MiB：作成 0.06〜0.5秒、書込み側の最大待ち 150〜300ms・**失敗 0**。404MiB：作成 0.8〜1.3秒、最大待ち約 0.9秒・失敗 0（書込み側の `DefaultTimeout`=5秒に収まる） |
| WAL での所要・書込みへの影響 | 25MiB：作成 0.07〜0.1秒、最大待ち約 20〜40ms・失敗 0・BUSY 再取得 0。404MiB：作成 1.0〜1.7秒、最大待ち約 0.5秒・失敗 0・BUSY 再取得 0 |
| 複製の形式 | 原DBがWALでも、複製は `journal_mode=DELETE` に直すので単一ファイル（`-wal`・`-shm`なし） |

上は**この環境の合成負荷での値**（書込みは1ms間隔の小さな挿入を続ける1接続）で、実DBの大きさ・実負荷・実機のディスク／NAS での所要は**未確認**（利用者作業。`seconds` が `verified.json` と状態ファイルに残る）。実DBの journal mode（WAL か否か）も未確認のまま。

## 4. 検査（`tests/Sem.Hosting.Checks`）

`dotnet run --project tests/Sem.Hosting.Checks -c Release` が従来の2検査群（製品配置・保全、init-storage）に続けて実行する。

- 設定：未設定は無効、demo は何もしない・変数があれば拒否、相対パス・`..` traversal・制御文字・空・`/`・DB／鍵／保全先の内外を拒否、例外本文にパスを出さない。
- 作成：sha256・行の指紋・原DB／原鍵のバイト不変・権限（0700／0600）・鍵で保護値を復号・`verified.json` の項目・migration 記録・自動／手動の名前・JST 日付・状態ファイル。rollback journal と WAL の両方。
- 失敗注入：`copy`／`verify`／`mark` の各段階、キャンセル、空き容量不足、外部キー違反・migration 履歴欠落・鍵不正・DTD、鍵なし・DBなし。いずれも `verified.json` を付けず、既存の検証済みは不変、標準エラーは固定語1行、パス・番兵・鍵XML・メールが出力に出ない。成功で連続失敗が戻る。
- 書込み中の作成（rollback／WAL）と、原DBが塞がっているときの取り直し・長引いたときの失敗。
- `backup.lock`：他が保持すれば `busy`（状態・標準エラーに書かない）、実行中の同時実行は片方が `busy`。
- パス・権限：保存先の不在・リンク・途中のリンク・`backup.lock`／状態ファイルがリンク・グループ／他者が書ける・root 実行・原DBがリンク。
- 非干渉：既存の他項目（`startup-*`・`pre-migrate-*`・人のファイル）は不変。アプリ稼働中（`sem.runtime.lock` 保持）でも作成できる。バックアップが起動時保全の件数・`verified.json` の形に影響しない。起動時保全の既存検査はそのまま通る。

root で実行した場合の注意：`RefuseRoot` の検査は「root なら拒否・非 root なら成功」の一致だけを確かめ、その他は `RefuseRoot=false` で実行している。

## 5. 範囲外（後続PR）

保持（PR2）、時刻設定・migration（PR3）、自動実行 `BackupWorker`・`Program.cs` への登録（PR4）、手動API（PR5）、画面、復元。この PR は `/backup` を作る側の部品だけで、実volume・実NAS・実機での確認は利用者作業として未実施。
