# migrationの自動適用と、保留時のWeb実行：設計案

**状態：承認済み（QMIG1〜12 は既定どおり）。実装中（8章。②③④まで）。** 本文は設計時点の記述で、1章の【事実】は作成時点のコードを指す。実DB・鍵・volume・NASには触れていない。

凡例：**【事実】**＝読んだコード・文書で確認した内容（根拠のファイル・行。行番号は作成時点の `origin/main` 9508fb6）。**【推測】**＝未確認の見立て。**【判断】**＝利用者の承認が要る点（6章の QMIGx）。

前提の設計：[既存DBへのmigration適用手段（MIGRATION-APPLY-DESIGN）](MIGRATION-APPLY-DESIGN.ja.md)。同文書は「案A（`--host-operator apply-migrations`）を推奨、案B（起動時の適用）は採らない」としていた。**この文書はオーナーの新しい要望（下記）により案Bの方向を条件付きで採り直す**もので、案Aの適用コア（作業コピー→検証→入れ替え）はそのまま部品として使う。承認されたら同文書の4章「案Bは採らない」に本書への参照を足す（5.3）。

> オーナーの要望：マイグレーションは基本的に自動で適用してほしい（実機検証に時間がかかるため）。自動でできない場合は、Web にマイグレーションの指示を載せ、特権管理者または全体管理者だけがそれを実行できるようにしたい。**Web で実行を指示すると、バックグラウンドで実際に migration が動く**こと（実行ボタン→確認→バックグラウンド適用）。

## 0. 結論

| 項目 | 推奨 |
|---|---|
| 起動時の挙動 | 未適用migrationを見つけたら、拒否して終了する（現状）のではなく、**メンテナンスホスト**（最小のWebホスト。通常APIは503）として起動し、lease を持ったまま判定する |
| 自動適用 | 未適用分が**すべて「自動可」に分類**され、**直前の検証済みバックアップを作れ**、前回の適用失敗の記録がなく、DBが既知の履歴の先頭一致なら、**作業コピー上で適用→検証→入れ替え**を自動で行い、成功したら同じプロセス内で通常起動へ進む |
| 保留 | 上の条件を1つでも満たさなければ**保留**。Webには一般向けの汎用メンテナンス表示だけを出し、**特権管理者または全体管理者**にだけ詳細と「実行」ボタンを出す。実行は 202 で受け付けて**バックグラウンド**で行い、進捗はポーリングで表示する |
| 分類の根拠 | migration本体は変えない（適用済みは不変）。**別表（分類台帳）**に migration ID ごとの区分を宣言し、CIの静的検査が「宣言した区分と `Up()` の操作が整合するか」を検証する。実行時は分類台帳だけを信じ、台帳にないIDは保留 |
| 認証が使えない保留 | 未適用分が認証に使う列・表に触れる（`authSafe=false`）場合や管理者が居ない場合は、Web実行を出さず **CLI `--host-operator apply-migrations`** だけにする |
| 失敗時 | 原DBは入れ替えまで不変（作業コピー方式）。失敗は固定語で表示し、自動ダウングレードはしない。sem-cd は「適用中」「保留」を失敗と区別する |
| 最初の一歩 | ① 分類台帳と静的検査（コード挙動は変えない） |

## 1. 現状

### 1.1 起動時に何が起きるか【事実】

| 順 | 処理 | 根拠 |
|---|---|---|
| 1 | `--host-operator` なら運用コマンドを実行して終わる（Webへ進まない） | `src/Sem.Web/Program.cs:15-18` |
| 2 | `ProductSettings.Load`（null＝demo）、`BackupSettings.Load`（`SEM_BACKUP_DIRECTORY` 未設定なら null）、実認証なら `ProductStorage.OpenAsync` | `Program.cs:22-25`、`src/Sem.Hosting/BackupSettings.cs:3-9` |
| 3 | `OpenAsync`：リンク拒否→DB・鍵・保全先の存在確認→`sem.runtime.lock` を取得→`startup-*` を16件へ整理（32件以上なら拒否）→**DB（オンラインbackup）と鍵をコピー**→コピー上で検証 | `src/Sem.Hosting/ProductStorage.cs:55-82` |
| 4 | 検証：鍵リング、**既知migration一覧と適用済み一覧の完全一致**、続けてコピー上で `SqliteStorageInitializer.InitializeAsync`（schema・整合性） | `ProductStorage.cs:84-85`、`src/Sem.Hosting/SnapshotParts.cs:57-79`（完全一致は76行） |
| 5 | 不一致などの例外は `SEM_PRODUCT_STORAGE_NOT_READY`。**作ったコピーは消さない**（`verified.json` なし） | `ProductStorage.cs:93-96` |
| 6 | `Program.cs` は例外を `SEM_PRODUCT_STARTUP_REJECTED` として標準エラーへ1行出し、終了コード1で終わる | `Program.cs:26-28` |

- **原DBへ migration を適用する処理は起動経路に無い。** `EnsureCreated` は使っておらず、`Migrate` 系は `SqliteStorageInitializer.InitializeAsync` の中（`src/Sem.Storage/Data/SqliteStorageInitializer.cs:86`）だけで、起動時は**コピー上**でしか呼ばれない（しかも完全一致の後なので適用する分が無い）。`Program.cs` が `SqliteStorageInitializer.InitializeAsync` を直接呼ばないことは `scripts/storage-source-checks.py` の末尾が検査している。
- DBを新規作成・migration適用するのは `--host-operator init-storage`（空の配置だけ。`ProductStorageInitializer.cs` の `MigrateAsync`、221-235行）だけ。運用コマンドは `setup-privileged`／`emergency-recovery`／`init-storage`／`restore-backup` の4つ（`HostOperator.cs:23-26,34`）。
- `restore-backup` はバックアップの `migrations` が**今のイメージの一覧と完全一致**しないと `migration-mismatch` で拒否する（`BackupRestorer.cs:156`）。復元できる名前は `auto-*`／`manual-*`／`pre-restore-*` だけ（`BackupRunner.cs:16-24` の `BackupNames`）。
- 有効migrationは47件（`scripts/storage-source-checks.py:29`）。

### 1.2 sem-cd の `failed-after-start`（candidate 06b20db）

【事実】
- 06b20db は「日次バックアップPR3」（#327）で、migration `20261208033409_AddBackupSchedule` を追加したコミット。
- sem-cd の `execute` は「停止→`/data` 全体の tar（`data.tar`）→新イメージ起動（`activated=True`）→ヘルス確認」。ヘルス確認は最大60周、`/health/live` と `/health/ready` がともに200を3回連続で返すことを求め、コンテナが Running でなければ即 False（`scripts/cd/updater.py:440-466`）。起動後の失敗は新コンテナを止めて `failed-after-start`・`blocked=true`、**旧イメージへ自動で戻さない**（`updater.py:528-566`）。
- `/health/ready` は mock資産と ProductUI の整合性だけを見る（`Program.cs:81-85,102`）。DB準備は `OpenAsync` を通れたかどうか（通れなければプロセス自体が終わる）でしか表れない。

【推測】原因候補（実機ログは未確認。可能性の高い順）

| # | 候補 | 根拠・確認方法 |
|---|---|---|
| 1 | **実機DBが `AddBackupSchedule` より前の版で、`OpenAsync` の完全一致で拒否→プロセス終了→ヘルス失敗** | 1.1の流れそのもの。コンテナログに `SEM_PRODUCT_STARTUP_REJECTED` が1行出ているはず。`/data/...` の保全先に `verified.json` の無い `startup-*` が増えているはず |
| 2 | 同PR系列で `SEM_BACKUP_DIRECTORY` を設定したが `/backup` のマウント・権限が無く `BackupSettings.Load` が例外 | 同じ `SEM_PRODUCT_STARTUP_REJECTED`。区別できない（固定語が同じ）ので、ログでは見分けられない。後述の状態ファイルで区別できるようにする（3.5） |
| 3 | 起動失敗の繰り返しで `startup-*` が32件以上になり `OpenAsync` が拒否 | `ProductStorage.cs:69-70`。再起動ポリシー（【未確認】）しだい |

- いずれも「自動ダウングレードなし」の方針どおり止まっており、データ破損の兆候ではない（原DBは読み取り専用でしか開いていない：`ProductStorage.cs:77`）。
- 現在の運用は「開発完了宣言まで、migration が変わったら DB を作り直す」（`docs/runtime/DAILY-BACKUP-DEPLOY.ja.md:172`）。本書はこの運用の置き換えを提案する（5.3）。

## 2. 目標の挙動

### 2.1 起動時の判定（状態遷移）

```
起動 → lease取得 → 読み取り専用の事前検査（履歴・schema・整合性・分類）
  ├─ 未適用なし ……………………………… 通常起動（現状と同じ OpenAsync）
  ├─ 自動可 …………………………………… [applying] 適用前バックアップ→作業コピーで適用→検証→入れ替え→事後検証
  │                                        ├─ 成功 → 通常起動（同じプロセス内）
  │                                        └─ 失敗 → [failed]（原DBは不変。保留と同じWeb表示）
  ├─ 保留 ……………………………………………… [held]（メンテナンスホスト。管理者の実行指示 or CLI を待つ）
  └─ 拒否（未知の履歴・ダウングレード・整合性破損）… [refused]（メンテナンスホスト。Web実行は出さない。CLI・復元の案内だけ）
```

- `held`・`failed`・`refused` の間も**プロセスは終了しない**（メンテナンスホストとして lease を保持）。終了・再起動ループで `startup-*` が積み上がる問題（1.1-5）を避ける。
- 【推測】同じプロセス内で「メンテナンスホストを止める→通常の `WebApplication` を組み立てる」は可能（`Program.cs` はトップレベル文で、`WebApplication` を順に2つ作れる）。再起動ポリシー（【未確認】）に依存しないためにこの形を推奨する。実装PR③で検証する。

### 2.2 自動適用してよい条件（すべて満たすとき）

| # | 条件 | 判定方法 |
|---|---|---|
| A1 | 未適用migrationが**すべて**分類台帳で `auto` | 分類台帳（2.4）。台帳に無いIDは `held` |
| A2 | DB の適用済み履歴が既知一覧の**先頭一致**で、schema・`integrity_check`・`foreign_key_check` が通る | `SqliteStorageInitializer` と同じ検査を読み取り専用で（MIGRATION-APPLY-DESIGN 案A `--check` の切り出し） |
| A3 | **直前の検証済みバックアップ**（DB＋鍵、`verified.json` 付き）を今回作れた | 既存の `BackupRunner` の作成・検証部品を再利用（3.1） |
| A4 | 前回の適用が失敗・中断していない | 状態ファイル `migration-status.json`（3.5）。`failed`／`interrupted` が残っていれば `held` |
| A5 | 単一インスタンス | `sem.runtime.lock`（既存）と `backup.lock`（既存。`BackupRunner.cs:43`）を両方取れる |
| A6 | 見積もりが小さい | 分類台帳の `rebuildTables` について、対象表の行数が上限（【判断】QMIG4。既定 10万行）以下。DB全体の大きさが上限（既定 1GiB）以下 |
| A7 | 空き容量 | バックアップ＋作業コピーで DB の約2倍＋余裕（`BackupRunner` の空き容量判定と同じ考え方） |

### 2.3 保留にする条件（どれか1つで `held`）

| 区分 | 例 | 理由 |
|---|---|---|
| 破壊的変更 | `DropTable`・`DropColumn`・`RenameColumn`・`RenameTable` | データが消える／旧イメージと非互換 |
| データ変換 | `Sql(`・`InsertData`・`UpdateData`・`DeleteData`・NOT NULL で既定値なしの列追加・CHECKの**縮小** | 既存行で失敗・意味変化しうる |
| 時間がかかる | A6 の上限超え、表の再作成対象が大きい | sem-cd のヘルス待ち（最大60周。1周あたり数秒のため【推測】約2〜5分）を超えうる |
| バックアップ未検証 | `SEM_BACKUP_DIRECTORY` 未設定、作成・検証失敗、容量不足 | 戻れる保証がない |
| 前回失敗 | `migration-status.json` が `failed`／`interrupted` | 同じ失敗の自動反復を避ける |
| 台帳に無い | 分類台帳に ID が無い、台帳の hash が不一致 | 宣言なしは安全側 |

次は `held` ではなく **`refused`**（Web実行を出さない）：
- **未知のバージョン**：適用済み履歴に既知一覧に無いIDがある、または先頭一致しない。
- **ダウングレード検出**：適用済みが既知一覧より**多い**（新しいイメージで適用したDBへ旧イメージを当てた）。→ 案内は「新しいイメージに戻す」か「当時のバックアップを当時のイメージで復元」。
- schema不一致・整合性破損・旧テストイベント残り（`SqliteStorageInitializer.cs:62-75` の拒否）。

### 2.4 分類の宣言と検証（誰がどこで）

| 項目 | 推奨 |
|---|---|
| 置き場所 | `src/Sem.Hosting/migration-classes.json`（埋め込みリソース）。**migrationファイル自体には属性を足さない**（適用済みmigrationと `model-provenance.json` の由来を変えないため。CLAUDE.md 4） |
| 中身 | migration ID ごとに `class`（`auto`／`manual`）、`kinds`（`create-table`／`add-nullable-column`／`add-defaulted-column`／`create-index`／`check-widen-rebuild` など）、`rebuildTables`（SQLiteで表を作り直す表名）、`authSafe`（認証に使う表・列〔`AspNetUsers` など〕に触れないか）、`sha256`（migration `.cs` の hash） |
| 宣言する人 | migration を追加する実装PR（`/sem-migration` の手順に1段足す）。レビューで承認 |
| CIの検証 | `scripts/storage-source-checks.py` に追加：全47件＋新規が台帳にあること、`sha256` 一致、`auto` の `Up()` に禁止操作（2.3の表の語、`PRAGMA`）が無いこと、`check-widen-rebuild` は `DropCheckConstraint`／`AddCheckConstraint` の対だけで、新しい許可値が旧許可値の**上位集合**であること（既存の `AddProxyAnswersNotificationKind` の検査と同型。同スクリプト 57-66行）、`authSafe=true` なら認証表の名前が `Up()` に無いこと |
| 既存47件 | 実機DBはどの版かを問わず新しい差分だけが未適用になるので、既存分は機械的に `manual` で台帳に載せてもよい。【判断】QMIG2：直近数件（`AddNotificationPreferences` 以降の4件。いずれも表・列の追加かCHECKの拡大。`docs/storage/FOUNDATION.ja.md` 60-110行）を `auto` にするか |
| 実行時 | 台帳と分類だけを信じる。実行時に `Up()` を解析しない（解析の誤りを実行時に持ち込まない） |

**SQLiteの表の再作成（CHECK置換）を `auto` に含める理由**：EF の SQLite プロバイダーは `Drop/AddCheckConstraint` を表の再作成で行い、行・索引・FKは保たれる（`docs/storage/FOUNDATION.ja.md:106`）。作業コピー方式（3.1）なので途中失敗でも原DBは不変。所要は行数に比例するので A6 で抑える。

## 3. 安全策

### 3.1 適用コア（自動・Web・CLIで共通）

`BackupRestorer.ConfirmAsync`（`BackupRestorer.cs:181-`）と `ProductStorageInitializer`（「作業領域→検証→上書きなしで配置」）と同じ型にする。新しいクラス（仮称 `MigrationApplier`、`Sem.Hosting`）。

| 段階（固定語） | 内容 | 失敗時 |
|---|---|---|
| `precheck` | 2.2・2.3 の判定（読み取り専用） | 何も書かない |
| `backup` | `/backup` に**適用前バックアップ**（DB＋鍵、`verified.json`）を作る。`BackupRunner` の作成・検証部品を再利用し、`backup.lock` を保持 | 適用しない |
| `prepare` | そのバックアップのDBを、DBと同じファイルシステムの作業領域（例：`.sem-migrate-<id>/`）へ写す | 作業領域を残し `failed` |
| `apply` | 作業コピー上で `SqliteStorageInitializer.InitializeAsync`（履歴の先頭一致・schema・整合性の検査込みで `MigrateAsync`） | 同上。原DBは不変 |
| `verify` | 作業コピーを製品と同じ検証（完全一致・`integrity_check`・`foreign_key_check`・鍵リング）。監査行 `MigrationApplied` を作業コピーへ書く（`BackupRestorer.Adjust` が `BackupRestored` を書くのと同じ要領。`BackupRestorer.cs:331-343`） | 同上 |
| `swap` | 原DB（`-wal`／`-shm`／`-journal` も）を `rename` で退避し、作業コピーを配置 | 退避を戻して `rolled-back`。戻せなければ `rollback-failed`（何も消さず人の判断） |
| `post-verify` | 通常起動と同じ `OpenAsync` | 退避を戻して `rolled-back` |
| `done` | 退避を削除（失敗しても成功は取り消さず `partial`） | — |

- **適用前バックアップの名前**：【判断】QMIG3（既定どおり `pre-migrate-*` で実装済み。配置順の注意は [MIGRATION-APPLY-CORE](MIGRATION-APPLY-CORE.ja.md) 3章）。推奨は新しい接頭辞 `pre-migrate-*` を `BackupNames` の復元可能な名前に加えること。ただし**旧イメージの復元コマンドは新しい接頭辞を知らない**（`BackupNames.IsRestorableName` は `auto`／`manual`／`pre-restore` だけ）ため、`pre-migrate-*` を認識する版を、**migration を含まない更新として先に配置**しておく必要がある。代案は `manual-*` 形式で作る（旧イメージでも復元できるが、手動の180日保持と区別できない）。
- **自動ダウングレードはしない**（sem-cd・復元の方針と整合）。戻す手段は人が選ぶ：(a) 旧イメージで `restore-backup --confirm <適用前バックアップ>`（migration一覧が旧イメージと一致するので通る）、(b) sem-cd の `data.tar`（復元手順は【未確認】。`DAILY-BACKUP-DEPLOY.ja.md` 7.1）。

### 3.2 排他とクラッシュ回復

- `sem.runtime.lock`（プロセス全体）と `backup.lock`（保存先）を適用の全期間保持する。2つ目のプロセス・CLI は `busy`。
- 実行は**1プロセス内の単一実行器**（1件だけ。待ち行列なし）。Web からの二重指示は 4.3。
- 段階の開始ごとに `migration-status.json` を**先に**書く（sem-cd の「破壊的操作の前に意図を永続化」と同じ作法。`updater.py:494-498`）。
- 起動時に状態が `backup`〜`swap` のまま残っていれば **`interrupted`** とし、**自動再開しない**（`held`）。判定：
  - 原DBが退避されたまま配置されていない → 退避を戻す処理だけは自動で行う（原DBの状態に戻すだけで、適用は進めない）。戻せなければ `refused`（人の判断）。
  - 作業領域が残っている → 削除せず残し、件数だけ表示（`BackupRestorer` の `staging-present` と同じ扱い）。その後の適用が成功したら、以前の失敗の作業領域は片付ける（退けたDB・退避したDBがあるものは残す。[MIGRATION-APPLY-CORE](MIGRATION-APPLY-CORE.ja.md) 3章）。
- 【推測】EF Core の `MigrateAsync` は migration ごとにトランザクションで包むが、作業コピー方式なので途中の中間状態は原DBに出ない。

### 3.3 適用中・保留中の公開状態

| 経路 | `applying` | `held`／`failed`／`refused` |
|---|---|---|
| `GET /` ほか画面 | 汎用メンテナンス画面（「メンテナンス中です。しばらくお待ちください」。詳細なし） | 同じ汎用画面。管理者がログイン済みなら 4章の画面 |
| `/api/**`（通常API） | 503 `{"reason":"maintenance"}`、`Retry-After` | 同じ |
| `/api/maintenance/**` | 4章（管理者のみ） | 4章 |
| `/health/live` | 200 | 200 |
| `/health/ready` | **503** `{"status":"migration-applying"}` | **503** `{"status":"migration-held"／"migration-failed"／"migration-refused"}` |
| `/api/version` | 現状どおり | 現状どおり |

- 通常の業務ワーカー（`BackupWorker`・通知等）は**起動しない**（メンテナンスホストは通常のサービス登録をしない）。
- メンテナンス画面は採用mockに無い追加なので `wwwroot` を変えず ProductUI 側に置く（CLAUDE.md 1）。文言・見た目は【判断】QMIG9。

### 3.4 sem-cd との連携

| 状態 | sem-cd の扱い（推奨） |
|---|---|
| `migration-applying` | 失敗扱いにしない。ヘルス待ちを延長（上限は【判断】QMIG5。既定 30分）し、`phase=migrating` を記録 |
| `migration-held` | 新しい phase **`migration-held`**（`blocked=true`、旧イメージへ戻さない、`failed` ではない）。メッセージは「Web の管理画面または `apply-migrations` で適用が必要」 |
| `migration-failed`／`migration-refused` | `failed-after-start` と同じ扱い（`blocked=true`、人の確認）（改定：MIGRATION-UPDATE-FLOW-REDESIGN。`migration-failed` は `migration-held` と同じ人の作業待ちで、止めない。[MIGRATION-UPDATE-FLOW-REDESIGN](MIGRATION-UPDATE-FLOW-REDESIGN.ja.md) 5章） |
| 適用成功後 | 通常の `ready` 判定（現状どおり） |

- sem-cd は `/health/ready` の本文の `status` を読むだけ（固定語）。本文の他の値は読まない・記録しない。
- `held` から管理者が Web で適用し通常起動へ進んだ場合、sem-cd は `blocked` のままなので、次の `tick` で `/health/ready` が200なら `ready` へ戻す処理を足すか、人が `acknowledge-failure` するか【判断】QMIG6。
- `cd-observe`（公開後照合）は `/health/ready` の200を求めるので、保留中は照合が失敗する。これは「準備できていない」を正しく示すので変えない。

### 3.5 記録

| 記録 | 内容 | 根拠となる先例 |
|---|---|---|
| `migration-status.json`（DBと同じディレクトリ、`sem.runtime.lock` の隣。DBの外。`/backup` 未設定の配置でも書ける） | `state`（`up-to-date`／`applying`／`held`／`failed`／`interrupted`／`refused`／`applied`）、`stage`（3.1の固定語）、`reason`（固定語）、未適用IDの一覧、適用前バックアップ名、実行の `runId`・開始・終了時刻（UTC）、実行種別（`auto`／`web`／`cli`）、試行回数 | `backup-status.json`（`BackupRunner.cs:44`、DAILY-BACKUP-DESIGN 9章） |
| 標準エラー1行 | `SEM_MIGRATION_APPLIED count=<n> backup=<名前>`、`SEM_MIGRATION_HELD reason=<固定語> pending=<n>`、`SEM_MIGRATION_FAILED stage=<固定語>` | `SEM_BACKUP_FAILED`（`BackupRunner.cs:88`） |
| 監査（DB内） | 適用後DBに `MigrationApplied`（Actor＝実行した管理者／自動は固定ID、`Detail`＝件数・バックアップ名）。Web受付時の記録はDB外（状態ファイル）。理由：受付時のDBは未適用の旧schemaで、適用後のDBへ入れ替わるため | `BackupRestored`（`BackupRestorer.cs:343`） |

- 出力は固定語・ID・件数・時刻・バックアップ名だけ。パス・例外本文・SQL・鍵・メール・利用者の表示名を出さない。

### 3.6 前提の確認

- 単一インスタンス・単一ホスト（SQLite）。複数のアプリが同じDBを共有しないこと（`sem.runtime.lock` は同じファイルシステム上でのみ有効。NFS等は【未確認】）。
- 再起動ポリシー・コンテナのログの見方は実機で【未確認】（DAILY-BACKUP-DEPLOY 8章）。

## 4. 保留時の Web

### 4.1 表示（誰に何を）

| 利用者 | 表示 |
|---|---|
| 未ログイン・一般・担当管理者 | 汎用メンテナンス画面だけ（未適用の名前・理由・バックアップの有無を**出さない**） |
| **特権管理者**（`ApplicationUser.Bootstrap`）・**全体管理者**（`IsAdmin`） | 下記の保留画面 |

保留画面の項目：状態（`held`／`applying`／`failed`／`refused`）、未適用migrationの ID と分類（`auto`／`manual`）・保留の理由（固定語の日本語表記）、推奨手順（固定文。例：「実行前に、手動バックアップが作られることを確認してください」）、直前バックアップの有無と名前・時刻、前回の結果、**実行ボタン**（`held`・`failed` のときだけ。`refused` は出さず CLI・復元の案内）。

### 4.2 認証：保留中でも管理者を確かめられるか（ブートストラップ問題）

【事実】通常の認証は Identity の EF ストア（`AddIdentityCore`＋`AddEntityFrameworkStores`、`HostOperator.cs:57-58` と同型）と Cookie（Data Protection の鍵はファイル）で成り立つ。新しいイメージの EF モデルは**適用後の schema** を前提にする。
【推測】未適用分が `AspNetUsers` など認証に使う表へ列を足す場合、新モデルの EF クエリは旧schemaのDBで失敗する。

| 案 | 内容 | 利点 | 欠点 |
|---|---|---|---|
| W1 | 通常の認証パイプラインをそのまま使う | 実装が少ない | 認証表に触れる migration で破綻。保留中に業務APIの部品を読み込む |
| **W2（推奨）** | メンテナンスホスト専用の**最小の検証**：Cookie を同じ Data Protection 鍵で検証し、利用者の `Id`・`IsAdmin`・`Bootstrap`・`Enabled`・`SecurityStamp` だけを**列名を固定した読み取り専用SQL**で照合。`authSafe=false` の migration が未適用に含まれるときは Web 実行を出さない（W4へ） | 旧schemaでも動く範囲を静的検査で保証できる。業務の部品を読み込まない | Cookie 検証の部品を切り出す必要がある（【推測】`AuthenticationSession` 周りの再利用可否は実装PR⑤で確認） |
| W3 | ホスト運用者トークン：メンテナンスホストが起動時に一回限りのトークンを `/data` の 0600 ファイルへ書き、運用者が読んで画面に入力 | 認証表に依存しない | トークンを扱う手順が増える。ログへ出さない運用の徹底が要る。運用者＝volume 権限者なので W4 と権限は同じ |
| **W4（必須のフォールバック）** | CLI `--host-operator apply-migrations --check｜--confirm`（MIGRATION-APPLY-DESIGN 案A）。アプリを止めて単発コンテナで実行 | 認証に一切依存しない。既存の運用コマンドの作法 | 実機での手作業（pause→停止→実行→起動） |

**推奨：W2＋W4。** W3 は採らない（W4 と同じ権限で手順だけ増える）。Web 実行が使えない条件（`authSafe=false`・有効な特権／全体管理者が0人・Cookie の鍵が読めない）では、保留画面の代わりに汎用画面と「サーバーの運用者が `apply-migrations` を実行してください」だけを出す。

再認証：保留中は Identity のパスキー再認証（`IPasskeyReauthentication`、`PasskeyReauthentication.cs:13-26`）が新モデルで動く保証がないため、**既定は「確認語の入力」**（未適用件数と「適用する」の入力）とする。パスキー再認証を必須にするかは【判断】QMIG7。

### 4.3 実行指示の受付（バックグラウンド実行）

| API（案） | 内容 |
|---|---|
| `GET /api/maintenance/migrations` | 4.1 の項目と現在の実行（`runId`・`state`・`stage`・開始時刻・経過秒・前回結果）。管理者以外は 404（存在を示さない） |
| `POST /api/maintenance/migrations/runs` | 本文 `{operationId, pendingDigest, confirm}`。`pendingDigest`＝画面に出した未適用ID一覧の hash（表示と実行の対象のずれを防ぐ）。**受付後すぐ 202** `{runId, state:"queued"}` を返し、適用はバックグラウンドの単一実行器で行う |

受付の検査（この順）：

1. POST・本文上限・Content-Type・**Origin 完全一致**・**X-CSRF-TOKEN＋Antiforgery**（既存の `JsonPostBoundary` と同じ順序。`src/Sem.Authentication/JsonPostBoundary.cs:10-22`。internal なので共通化か同等の実装かは PR⑤で決める）。
2. W2 の管理者確認（毎回DBを読む。`SecurityStamp` 照合）。
3. `state` が `held` または `failed` であること（`applying` 中は下記、`refused`・`up-to-date` は 409 `state`）。
4. `pendingDigest` が現在の未適用一覧と一致（不一致は 409 `stale`。画面を読み直させる）。
5. `confirm` が確認語と一致（不一致は 400 `confirm`）。

冪等・再送・二重実行：

| 状況 | 応答 |
|---|---|
| 同じ `operationId` の再送 | 最初の受付と同じ `runId` と現在の状態（200）。二重に実行しない |
| 実行中に別の `operationId` | 409 `busy`（実行者を問わず1件だけ） |
| CLI・自動が実行中（lock を他が保持） | 409 `busy` |
| `failed` 後の再実行 | 新しい `operationId` で受け付ける。試行回数の上限（既定2回）を超えたら 409 `attempts`（CLI のみ）【判断】QMIG8 |
| 流量 | 管理者ごとの既存の書込み制限と同等 |

`operationId` と `runId` は `migration-status.json` に記録する（DB の外。DB は入れ替わるため）。

### 4.4 進捗と結果の表示

- 画面は `GET` を数秒おきにポーリングし、段階（`backup`→`prepare`→`apply`→`verify`→`swap`→`post-verify`）を順に表示する。再読込・別端末でも `migration-status.json` から同じ表示になる。
- 成功（`applied`）：メンテナンスホストは**応答を返し終えた後**に停止し、同じプロセスで通常起動へ進む（2.1）。画面は `GET` が 503 `maintenance` でなくなった時点で「適用しました。再読み込みしてください」。適用後は通常のログイン状態が引き継がれるか【推測】（Cookie と `SecurityStamp` は変えないので引き継がれる見込み）。
- 失敗（`failed`）：表示は**段階の固定語**と、「データベースは適用前のままです（自動で元の版へは戻しません）」「適用前バックアップ：<名前>」「復旧の手順：<固定文。旧イメージで `restore-backup`、または運用者へ連絡>」。生の例外・パス・SQL・秘密は出さない。
- `rollback-failed`：「自動で元に戻せませんでした。サーバーの運用者の確認が必要です」と固定文だけ。Web 実行ボタンは出さない。

### 4.5 実行中の他API・プロセス停止

- 実行中は 3.3 のとおり通常APIは 503、`/api/maintenance/migrations` の `GET` だけ応答する。
- 実行中にプロセスが落ちた場合：次の起動で 3.2 の `interrupted` 判定 → 退避の戻しだけ自動 → `held`（Web に「前回の実行は中断されました」と表示）。自動で再適用しない。
- 適用中にコンテナを止める操作（sem-cd の `stop_failed` 等）が入らないよう、3.4 の `migration-applying` の待ちを延長する。

## 5. 実装計画

### 5.1 PR分割（1PR＝1接続）

| PR | 内容 | 検証（合成のみ。実DB・実volumeは触らない） | 完了条件 |
|---|---|---|---|
| ① 分類台帳と静的検査 | `migration-classes.json`（既存47件。区分は QMIG2）、`storage-source-checks.py` の検査（2.4）、`/sem-migration` の手順に「分類を宣言」を追加。**実行時の挙動は変えない** | `python3 scripts/storage-source-checks.py`（禁止語を含む合成 migration 文字列で失敗することも確認） | 台帳の全件一致・hash一致・禁止操作検出が CI で動く |
| ② 適用コア | `MigrationApplier`（3.1の段階・失敗注入フック・`migration-status.json`・標準エラー固定語・`pre-migrate-*` 名の認識。`BackupRunner` の作成・検証部品の共有は最小の切り出し） | `tests/Sem.Hosting.Checks`：前版まで適用した合成DBで成功・既存行保持、冪等（`up-to-date`）、各段階の**失敗注入**で原DB不変、**クラッシュ注入**（`swap` 途中で打ち切り→次回 `interrupted`・退避の戻し）、未知履歴・ダウングレード・整合性破損で `refused`、出力に秘密・パスなし。`tests/Sem.Storage.Checks` の回帰 | 合成で全観点が通る。起動経路は未接続 |
| ③ 起動統合 | `Program.cs`：判定→メンテナンスホスト（汎用画面・503・`/health/ready` の status）→自動適用→同じプロセスで通常起動。`storage-source-checks.py` の `Program.cs` 検査を新しい境界（台帳 `auto` の場合だけ）に合わせて更新 | `Sem.Hosting.Checks`／`scripts/runtime-checks.py`・集中ブラウザー検査（合成配置で `auto`・`held`・`refused` の起動）。demo 配置で何も変わらないこと | 自動可は起動だけで適用、保留は 503 で生存 |
| ④ CLI | `--host-operator apply-migrations --check｜--confirm`（W4。②のコアを使う） | `Sem.Hosting.Checks`（稼働中は `busy`、`--check` は何も書かない） | 保留・`authSafe=false` の逃げ道ができる |
| ⑤ Web の保留画面と実行API | 4章（W2認証・CSRF/Origin・冪等・202・ポーリング・失敗表示）。画面は ProductUI 側（`wwwroot` 不変） | `tests/` の API 検査（権限 403/404、`busy`・`stale`・`confirm`・再送）、集中ブラウザー検査（合成HTTPSで実行→進捗→成功／失敗注入→固定語表示）、`mock-checks.py` | 管理者だけが実行でき、バックグラウンドで完了まで表示 |
| ⑥ sem-cd 連携・runbook | `updater.py` の `migrating`／`migration-held`（3.4）、`updater_checks.py`、配置文書（DAILY-BACKUP-DEPLOY 7.2 の置き換え、復旧手順） | `python3 scripts/cd/updater_checks.py`・`docker_updater_checks.py`。実機は未実施として区別 | 保留が失敗扱いにならない |

順序の理由：①は挙動を変えずに安全側の宣言を固める。②④を先に作れば、③⑤の前でも CLI で既存DBを更新できる（現在の「作り直し」運用から抜けられる）。④は②の直後に前倒ししてもよい。

### 5.2 移行リスク

| リスク | 対策 |
|---|---|
| 起動時に書込みを持つ（MIGRATION-APPLY-DESIGN 案Bの懸念） | 条件（2.2）・作業コピー・適用前バックアップ・自動再開しない・台帳に無いものは保留 |
| 旧イメージで `pre-migrate-*` を復元できない | QMIG3。認識する版を migration なしで先に配置 |
| sem-cd のヘルス待ちと適用時間の競合 | A6 の上限＋⑥の待ち延長。⑥の前は上限を小さく |
| メンテナンスホストの認証の切り出しで既存認証を壊す | 既存のパイプラインは変えず、別の最小実装として足す。既存の認証検査の回帰を必須にする |
| 実機の再起動ポリシー・ログ・NFS | 【未確認】。実機確認は利用者作業 |

### 5.3 文書・方針の更新提案（承認後）

- `docs/runtime/DAILY-BACKUP-DEPLOY.ja.md` 7.2 の「開発完了宣言まで、migration が変わったら DB を作り直す」を、②④の実装後に「保留時は `apply-migrations`、③以降は自動適用」へ更新する。
- `docs/storage/FOUNDATION.ja.md:56`・`/sem-migration` の「起動すれば無条件に実DBへmigrationする変更」の禁止は維持し、「分類台帳で `auto` のものだけ、適用前バックアップ後に作業コピーで適用する」を例外として明記する。
- `MIGRATION-APPLY-DESIGN.ja.md` 4章の「案Bは採らない」に本書への参照を足す（本PRでは冒頭の相互リンクだけ）。

## 6. 未決事項と既定案（利用者が承認する点）

| # | 論点 | 既定案 |
|---|---|---|
| QMIG1 | 方式：起動時の条件付き自動適用＋保留時の Web 実行（本書）を採るか | 採る。CLI（W4）も必ず作る |
| QMIG2 | 既存47件の分類 | 全件 `manual`。ただし `AddNotificationPreferences` 以降の4件は `auto` 候補として個別に確認 |
| QMIG3 | 適用前バックアップの名前 | `pre-migrate-*`（新接頭辞）。認識する版を migration なしで先に配置。適用に成功した後にだけ、新しい3件を残して自動削除。4回以上前の適用直前には戻せない。残したいものは `pre-migrate-` 以外の名前で別の場所へ（[更新の流れの見直し](MIGRATION-UPDATE-FLOW-REDESIGN.ja.md) 3.1 で改定） |
| QMIG4 | 自動適用の規模上限 | 再作成する表の行数10万行以下、DB 1GiB以下 |
| QMIG5 | sem-cd の適用中の待ち時間上限 | 30分 |
| QMIG6 | Web で適用後の sem-cd の `blocked` の解き方 | 人の `acknowledge-failure`（自動では解かない）（改定：MIGRATION-UPDATE-FLOW-REDESIGN。条件を満たせば sem-cd が自動で解く。[MIGRATION-UPDATE-FLOW-REDESIGN](MIGRATION-UPDATE-FLOW-REDESIGN.ja.md) 5章） |
| QMIG7 | 保留中の実行に再認証を求めるか | 確認語の入力のみ（パスキー再認証は保留中に動く保証がないため） |
| QMIG8 | 失敗後の Web 再実行回数 | 2回まで。超えたら CLI のみ |
| QMIG9 | メンテナンス画面・保留画面の文言と置き場所（採用mockに無い） | 汎用画面は1枚の固定文。保留画面は管理者だけに出す1画面。文言は実装PR⑤で提示して承認を得る |
| QMIG10 | `SEM_BACKUP_DIRECTORY` 未設定の配置 | 自動適用しない（`held`）。Web 実行も不可、CLI のみ |
| QMIG11 | CLAUDE.md・DAILY-BACKUP-DEPLOY の「開発完了宣言まで作り直し」の扱い | ②④実装後に 5.3 のとおり更新 |
| QMIG12 | 06b20db の `failed-after-start` の原因確認（実機のコンテナログで `SEM_PRODUCT_STARTUP_REJECTED`、保全先の未検証 `startup-*` の増加） | 利用者作業。確認まで1.2は推測のまま |

## 7. 未実施の区別

この文書は設計案である。実装・テスト・CI・実機・実volume・人の受入は**すべて未実施**。実施したのは docs の静的検査（リンク先の存在確認と `scripts/` の検査）だけ。

## 8. 実装状況

| PR | 状態 | 記録 |
|---|---|---|
| ① 分類台帳と静的検査 | マージ済み（#358） | [FOUNDATION](../storage/FOUNDATION.ja.md) の「migration分類台帳」 |
| ② 適用コア | マージ済み（#360。`src/Sem.Hosting/MigrationApplier.cs`。台帳の埋め込み、`pre-migrate-*` の認識、`migration-status.json`、標準エラーの固定語、失敗・クラッシュ注入の検査） | [MIGRATION-APPLY-CORE](MIGRATION-APPLY-CORE.ja.md) |
| ④ CLI | **実装**（`src/Sem.Hosting/HostOperator.ApplyMigrations.cs`。`--host-operator apply-migrations --check｜--confirm`。処理は②のコア。`Program.cs` は既存の `--host-operator` 分岐のまま変えていない） | 8.1 |
| ③ 起動統合 | **実装**（`src/Sem.Hosting/MigrationStartup.cs`＝判定と自動の経路、`src/Sem.Web/Runtime/MaintenanceHost.cs`＝メンテナンスホスト、`Program.cs` から呼ぶ） | 8.2 |
| ⑤ Web の保留画面と実行API | **実装**（`src/Sem.Web/Runtime/MaintenanceAdmin.cs`＝W2の管理者確認・保留画面・状態／実行API、`src/Sem.Hosting/MigrationWeb.cs`＝Webの経路〔`trigger=web`〕、`src/Sem.Web/ProductUI/migration-view.html`・`.js`＝保留画面。QMIG7＝確認語だけ・QMIG8＝失敗後の再実行2回・QMIG9＝管理者だけの1画面〔文言はPRで承認待ち〕・QMIG10＝バックアップ先なしは実行不可） | [MIGRATION-WEB-CONNECTION](MIGRATION-WEB-CONNECTION.ja.md)・8.3 |
| ⑥ sem-cd 連携・runbook | **実装**（`scripts/cd/updater.py`：`migration-applying`→`phase=migrating`・待ち最大30分〔QMIG5〕、`migration-held`→`phase=migration-held`〔`blocked=true`・止めない・戻さない・自動では解かない＝QMIG6〕、`migration-failed`／`migration-refused`→`failed-after-start`。`updater_checks.py`・`docker_updater_checks.py`） | [DAILY-BACKUP-DEPLOY](DAILY-BACKUP-DEPLOY.ja.md) 7.3（改定：MIGRATION-UPDATE-FLOW-REDESIGN。`migration-failed` は `phase=migration-held` で止めず、条件を満たせば自動再開する。[MIGRATION-UPDATE-FLOW-REDESIGN](MIGRATION-UPDATE-FLOW-REDESIGN.ja.md) 5章） |

- ②③④⑥の検証は合成DB・合成鍵・合成配置・偽の時計とプローブのローカル実行とCIまで。実機の sem-cd・実コンテナ・30分待ち・実DB・実volume・人の受入は未実施。⑤の検証は合成DB・合成鍵・合成Cookie・合成HTTPSのローカル実行まで（CIはPRで確認。実機・実DB・実volume・公開HTTPS・文言の承認を含む人の受入は未実施）。
- ⑥が読む `/health/ready` の `status` 語（`migration-applying`／`migration-held`／`migration-failed`／`migration-refused`）は、③の実装と一致していることを確認済み。
- 既存分は全件 `manual`（QMIG2）なので、③を配置しても製品の台帳のままでは自動適用は起きず、未適用のmigrationがあれば保留（`held reason=manual`）のメンテナンスホストになる。④の `--confirm`（運用者の明示の指示）なら、この保留を越えて適用できる。

### 8.1 使い方：`--host-operator apply-migrations`（④・W4）

運用者が、**アプリを止めて**単発コンテナで実行する（`restore-backup` と同じ作法。[DAILY-BACKUP-DEPLOY](DAILY-BACKUP-DEPLOY.ja.md) 5.2 の停止・起動・`sem-cd pause`／`resume` と同じ手順で、コンテナの停止・起動方法は同文書どおり【未確認】）。実行は利用者作業。

| 引数 | 動作 |
|---|---|
| `--check` | 読み取り専用の判定（②の `AssessAsync`）。DB・鍵・保存先・状態ファイルへ何も書かず、lockも作らない。未適用の ID と台帳の区分を `SEM_APPLY_MIGRATIONS_PENDING id=<ID> class=<auto|manual|unlisted>` で、判定を `result=<up-to-date|auto|held|refused|busy> reason=<固定語> pending=<件数> authSafe=<yes|no> staging=<件数> next=<none|confirm>` で表示する |
| `--confirm` | 運用者の明示の指示として適用する（②の `RunAsync(Cli)`）。方針上の保留（`manual`・`too-large`・`ledger-mismatch`・`previous-failed`・`interrupted`・`staging-present`・`status-unreadable`）は越える。拒否（`unknown-history`・`downgrade`・`integrity-failed`・`schema-mismatch`・`no-history`・`rollback-failed` など）と物理的な前提の保留（`backup-not-configured`・`backup-unavailable`・`space`）は適用しない |

手順（案）：
1. `sudo sem-cd pause` → アプリのコンテナを停止（稼働中は `result=busy reason=busy` で何も変わらない）。
2. 稼働中と同じ digest・同じ volume・`/backup`・`app` ユーザー（root は `root-not-allowed`）で `--check`。形は `restore-backup` と同型：
   ```
   docker run --rm --user app -v <dataのvolume>:/data -v <backupの保存先>:/backup --env-file <一時の環境ファイル> <新しいイメージのdigest> --host-operator apply-migrations --check
   ```
   `next=confirm` なら次へ。終了コード1（`result=refused`・物理的な前提の `held`）なら適用できないので、理由の固定語に従う（`downgrade` は新しいイメージへ戻す、`backup-not-configured` は `SEM_BACKUP_DIRECTORY` を設定）。`pre-migrate-*` は適用に成功した後にだけ新しい3件を残して自動削除するので件数では止まらない（4回以上前の適用直前には戻せない。残したいものは `pre-migrate-` 以外の名前で別の場所へ）。
3. 同じ形で `--confirm`。成功は `result=applied count=<件数> backup=<pre-migrate-名>`。適用前バックアップの名前を記録する。
4. 新しいイメージで起動し、`/health/ready` と起動ログに `SEM_PRODUCT_STARTUP_REJECTED` が出ないことを確かめる → `sudo sem-cd resume`。
5. 戻すとき（自動ダウングレードはしない）：**旧イメージ**で `restore-backup --confirm <pre-migrate-名>`（[MIGRATION-APPLY-CORE](MIGRATION-APPLY-CORE.ja.md) 3章の配置順の注意を守る）。

| 終了コード | 意味 |
|---|---|
| 0 | `--check`：最新（`next=none`）、または `--confirm` で適用できる（`next=confirm`）。`--confirm`：適用した、または最新（冪等） |
| 1 | 拒否・保留・`busy`・失敗。何も確定していない（失敗は退避から巻き戻し済み。`rollback=incomplete` のときは人の判断。次は `refused reason=rollback-failed`） |
| 2 | 適用は確定したが作業領域の後片付けが未完（`cleanup=incomplete next=remove-work-directory`） |

- 出力は固定語・migration ID・件数・バックアップ名・実行IDだけ。パス・環境変数の値・例外本文・秘密・利用者情報を出さない（標準エラーには②の `SEM_MIGRATION_*` の1行も出る）。
- 監査は適用後DBの `MigrationApplied`（ActorId `host-operator`、`trigger=cli`）。状態は `data/migration-status.json`。

### 8.2 起動統合（③）：起動時の挙動と運用

明示の実認証モード（`SEM_APPLICATION_MODE=authenticated`）の起動時だけ、`Program.cs` が設定の読込の後・通常の起動時検証（`ProductStorage.OpenAsync`）の前に判定する。**demo は何も変わらない**（判定もメンテナンスホストも通らない）。

| 判定（②の `AssessAsync`） | 起動 | `/health/ready` | 標準エラー |
|---|---|---|---|
| `up-to-date` | 従来どおり通常起動 | 200 `mock-ui-ready`（従来どおり） | なし |
| `auto`（台帳で未適用分が全て `auto`、かつ 2.2 の条件） | メンテナンスホストを立て、自動の経路（`trigger=auto`）で適用。成功したらメンテナンスホストを止め、**同じプロセス**で通常起動（起動時検証を含む）へ進む | 適用中は 503 `migration-applying`。成功後は通常どおり | `SEM_MIGRATION_APPLIED count=<n> backup=<pre-migrate-名>` |
| `held`（`manual`・`backup-not-configured` など） | メンテナンスホストのまま生存（自動では適用しない。中断の痕跡があれば退避の戻しだけ行う） | 503 `migration-held` | `SEM_MIGRATION_HELD reason=<語> pending=<n>` |
| 適用の失敗 | メンテナンスホストのまま生存（原DBは不変。次の起動は `previous-failed` で保留） | 503 `migration-failed` | `SEM_MIGRATION_FAILED stage=<語> rollback=<complete\|incomplete>` |
| `refused`（`downgrade`・`unknown-history`・`integrity-failed`・`schema-mismatch`・`rollback-failed` など） | メンテナンスホストのまま生存（Web実行は出さない） | 503 `migration-refused` | `SEM_MIGRATION_REFUSED reason=<語>` |
| 配置の誤り（`symlink`・`database-missing`）・`busy`（稼働中） | **従来どおり**起動を拒否して終了（終了コード1） | — | `SEM_PRODUCT_STARTUP_REJECTED` |

- **`SEM_PRODUCT_STARTUP_REJECTED` との関係**：設定の誤り・配置の誤り・稼働中（lease を取れない）・未適用なしで起動時検証に失敗、は従来どおり終了コード1で終わる。**変わるのは「未適用のmigrationがある」場合だけ**で、以前は起動時検証の完全一致で拒否・終了していたものが、メンテナンスホストとして生存する（終了・再起動の繰り返しで `startup-*` が積み上がらない）。メンテナンスホストは生存中 `sem.runtime.lock` を保持するので、運用者コマンド（`apply-migrations` など）は `busy` になる（8.1 の手順どおり、アプリを止めてから実行する）。
- **refused（設計 3.4）**：プロセスは落とさず 503 `migration-refused` で生存する。sem-cd は `failed-after-start` と同じ扱い（`blocked=true`・人の確認。⑥で実装）。⑥の前の sem-cd はヘルス待ちの上限で `failed-after-start` になる（旧イメージへ自動では戻さない方針は同じ）。
- **メンテナンスホスト**（`MaintenanceHost.cs`。設計 3.3・5.2）：通常のサービス登録（認証・業務API・ワーカー・静的配信）をせず、既存の認証パイプラインを読み込まない別の最小ホスト。応答は `/health/live` 200、`/health/ready` 503 `{"status":"migration-*"}`（クエリの照合は従来どおり）、`/api/version` は従来どおり、`/api/**` と画面以外のメソッドは 503 `{"reason":"maintenance"}`（`Retry-After: 30`）、それ以外の画面は 503 の**汎用メンテナンス画面**（固定文1枚：「メンテナンス中です／しばらくお待ちください。時間をおいて再読み込みしてください。」。scriptなし・状態・理由・migration名・パス・例外本文を出さない。QMIG9）。ログは出さない（実認証モードと同じ）。`wwwroot` は変えていない。特権管理者・全体管理者には⑤の保留画面を出す（8.3）。
- **検査用の台帳差し替え**：`MigrationStartup.LedgerOverride`／`StageHook` は `internal`（`Sem.Hosting.Checks` だけが見える）。製品は埋め込みの台帳だけを使う。

運用（利用者作業。実機の確認は未実施）：

1. 新しいイメージの起動後、`/health/ready` の `status` とコンテナログの `SEM_MIGRATION_*`／`SEM_PRODUCT_STARTUP_REJECTED` の行を見る。
2. `migration-held`：`sudo sem-cd pause` → アプリを止める → 8.1 の `apply-migrations --check`／`--confirm` → アプリを起動（同じイメージ。今度は `up-to-date` で通常起動）→ `/health/ready` が 200 → `sudo sem-cd resume`。`reason=backup-not-configured` なら先に `SEM_BACKUP_DIRECTORY` を設定する（QMIG10）。
3. `migration-failed`：原DBは適用前のまま。状態ファイル `data/migration-status.json` の `stage` と適用前バックアップ名を記録し、原因を確かめてから 2 と同じ手順（`--confirm` は `previous-failed` を越える）。戻すときは旧イメージで `restore-backup --confirm <pre-migrate-名>`。
4. `migration-refused`：適用しない。`downgrade` は新しいイメージへ戻す、`rollback-failed` はDB・作業領域を人が確かめてから状態ファイルを退避する（[MIGRATION-APPLY-CORE](MIGRATION-APPLY-CORE.ja.md) 4章）。

検証（③）：

| 区分 | 内容 | 状態 |
|---|---|---|
| ローカル | `dotnet run --project tests/Sem.Hosting.Checks -c Release`（`MigrationStartupChecks.cs`：最新＝通常起動・判定は何も書かない、製品の台帳で `held`・自動の経路でも適用しない・lease 保持中の2つ目は拒否、合成の台帳で `applying`→適用→通常、バックアップ先なし＝`held`、失敗注入＝`failed`→次は `held`、クラッシュ注入→`held`・退避の戻し、ダウングレード・未知履歴＝`refused`、DBなし・リンク＝従来どおり拒否、出力に秘密・パスなし） | 実施 |
| ローカル | `scripts/migration-startup-browser.cjs`（実製品ホスト：demo 不変、前版DBで 503 `migration-held` の汎用画面のまま生存・2つ目の起動は `SEM_PRODUCT_STARTUP_REJECTED`、ダウングレードで 503 `migration-refused` のまま生存、DBなしは終了コード1、適用後の配置は通常起動。合成ホスト（`Sem.Hosting.Checks --migration-startup-host`、製品と同じ `MaintenanceHost.cs`）：503 `migration-applying` の画面→適用→同じプロセス・同じURLで通常へ。画面は幅320〜1440×明暗・scriptなし・外部通信0）。root で実行すると製品はバックアップを拒否するので、保留の理由は `backup-unavailable`（非rootでは `manual`） | 実施（ローカルは root） |
| ローカル | `scripts/storage-source-checks.py`・`authentication-source-checks.py`・`browser-ci-checks.py`・`mock-checks.py`、既存の実製品の集中検査の回帰 | 実施 |
| CI・実機・実DB・実volume・sem-cd との結合・人の受入 | — | 未実施 |

### 8.3 保留時の Web（⑤）

- 保留中（`held`・`failed`）のメンテナンスホストで、特権管理者・全体管理者が通常どおりログインしたブラウザーで開くと、汎用画面の代わりに保留画面（状態・理由・未適用の一覧・前回の結果・失敗の回数）を出す。人が越えられる保留（`manual`・`previous-failed` など）だけ「`<件数>件を適用する`」の入力で実行できる（QMIG7）。実行は適用コア（`trigger=web`）で、成功すれば同じプロセスで通常起動へ進む。
- 実行できないとき（`SEM_BACKUP_DIRECTORY` なし〔QMIG10〕・バックアップ先を使えない・`authSafe=false`・失敗後の再実行が2回を超えた〔QMIG8〕・`refused`）は、実行欄を出さず 8.1 の運用者コマンドの案内だけを出す。それ以外の利用者には③と同じ汎用画面（APIは 404）。（改定：MIGRATION-UPDATE-FLOW-REDESIGN。`authSafe=false` でも、起動ログのコードなら Web から実行できる。[MIGRATION-UPDATE-FLOW-REDESIGN](MIGRATION-UPDATE-FLOW-REDESIGN.ja.md) 4章）
- API・検査の順・文言・検証は [MIGRATION-WEB-CONNECTION](MIGRATION-WEB-CONNECTION.ja.md)。
