# 既存DBへのmigration適用手段：設計案

**状態：設計案（未実装・未承認）。** 起動時の条件付き自動適用と保留時のWeb実行は後続の [MIGRATION-AUTOMATION-DESIGN](MIGRATION-AUTOMATION-DESIGN.ja.md)（案Bの方向を条件付きで採り直す提案。本書の案Aは同書のCLIフォールバックとして残る）。 このPRは文書だけで、コード・migration・`model-provenance.json`・workflow・sem-cdは変更しない。実DB・鍵・volumeには触れておらず、記載の動作は読んだコードからの事実か、明示した推測である。

凡例：**【事実】**＝コードまたは文書で確認した内容（根拠のファイル・行つき）。**【推測】**＝未確認の見立て。**【判断】**＝利用者の決定が要る点。

## 1. 現状と制約（事実）

### 1.1 既存DBへmigrationを適用する経路が無い

1. **【事実】** ホスト運用コマンドは `setup-privileged`・`emergency-recovery`・`init-storage` の3つだけで、他は `usage` で拒否される（`src/Sem.Hosting/HostOperator.cs:23-25,33`）。
2. **【事実】** `init-storage` は空の配置にだけ働き、DB・`-wal`等の痕跡・鍵・保全先・`data` 内の他物があれば `database-present` などで拒否する（`ProductStorageInitializer.cs` の `Precheck`。`Exists(db)` → `database-present`、`keys-present`、`backup-present`、`data-not-empty`）。作業領域で全migrationを適用し、鍵→DBの順に上書きなしで移す（同 `InitializeAsync`、`MigrateAsync`）。既存DBを更新する経路ではない。
3. **【事実】** `setup-privileged`／`emergency-recovery` と製品ホスト起動（`src/Sem.Web/Program.cs:21-24`）は、すべて `ProductStorage.OpenAsync` を通る。`OpenAsync` は **コピー上で** 既知migration一覧と適用済み一覧を比較し、一致しなければ `InvalidOperationException` → `SEM_PRODUCT_STORAGE_NOT_READY` で拒否する（`ProductStorage.cs:112-113`。コメント「未適用migrationは原DBへ適用せず拒否する」は96行）。運用コマンド側は `storage-not-ready` として拒否する（`HostOperator.cs:48`、`HostOperator.Emergency.cs:30`）。
4. **【事実】** したがって migration を含む新イメージを稼働中のDBへ当てると、起動が拒否される。現在の運用は「migrationが変わったらDBを作り直す」（利用者判断。依頼文）。

### 1.2 部品として既にあるもの

| 部品 | 内容 | 根拠 |
|---|---|---|
| `SqliteStorageInitializer.InitializeAsync` | 既存DBの履歴が既知migrationの**先頭一致（prefix）**であること、実schemaが期待schemaと一致すること、`integrity_check`・`foreign_key_check` が通ることを1トランザクションで検査したあと `MigrateAsync` で未適用分を適用する。未知履歴・schema差・旧テストイベント残りは拒否し「no upgrade was applied」とする | `src/Sem.Storage/Data/SqliteStorageInitializer.cs:15-87`（先頭一致 38-41、schema比較 60-66、整合性 67、`MigrateAsync` 86、旧イベント拒否 70-75） |
| 同初期化子を既存DBへ当てる検査 | 直前migration（`AddEventIcon` など）の隔離合成DBを最新へ更新し、既存行が保持されることを確認している | `tests/Sem.Storage.Checks/Program.cs:62-63,86-87,121` ほか |
| 起動時保全（スナップショット） | DBはSQLiteオンラインbackup APIで整合コピー、鍵はファイルコピー、`verified.json` にsha256を記録。`startup-<UTC>-<GUID>` を16件まで保持し、整理後32件以上なら拒否 | `ProductStorage.cs:72-95,115-122,23-39` |
| 排他 | `sem.runtime.lock` を `FileShare.None` で保持。アプリ稼働中は取得に失敗し `busy` | `StorageLease.cs`、`ProductStorage.cs:69` |
| 運用コマンドの形 | 引数は `--confirm`／`--check`（排他）。出力は固定語・件数・スナップショットIDのみで、パス・例外本文を出さない。結果は 0=成功、1=拒否・失敗、2=部分成功 | `HostOperator.InitStorage.cs:11-44` |
| sem-cdの更新時保全 | 更新時にコンテナを**停止**し、`/data` 全体のtar（`data.tar`）・旧イメージ・設定をバックアップ、ハッシュ検証してから新イメージを起動。ヘルス失敗時は自動ダウングレードをせず `failed-after-start` で止まる | `scripts/cd/updater.py:399-425,531-560` |
| 実行形態 | イメージのENTRYPOINTは `dotnet Sem.Web.dll`。運用コマンドは同じイメージの単発コンテナで `--host-operator …` を実行する（`--user app`、同じvolume） | `deploy/Dockerfile`（ENTRYPOINT）、`docs/auth/INIT-STORAGE-DEPLOY.ja.md` の手順4-5 |

### 1.3 重要な制約（事実）

1. **`OpenAsync` は未適用migrationのDBでも先にスナップショットを作る。** 順序は「lease取得→スナップショット作成（DB+鍵コピー）→コピー上で検証」で、migration不一致の拒否は**コピー作成の後**（`ProductStorage.cs:69-113`）。拒否時、コピーは削除されない（125行）。つまり、更新済みイメージを未更新DBに当てて起動を繰り返すと、`verified.json` の無い未検証コピーが `startup-*` に積み上がる（形式一致分は次回起動時に16件へ整理されるが、`ProductStorage.cs:36-39`）。**このコピーは「適用前の保全」としては使えない**（検証済みの証拠ではない）。
2. **`OpenAsync` は通過時にコピー上でも `SqliteStorageInitializer.InitializeAsync` を呼ぶが、直前に「完全一致」を要求している**（113-114行）。このため未適用migrationの適用を `OpenAsync` に任せることはできず、適用専用の経路が要る。
3. **旧イメージへ戻すとmigrationが一致せず起動を拒否される。** 巻き戻し運用は未決（`docs/auth/INIT-STORAGE-DEPLOY.ja.md` の「要確認」末尾）。EF Coreのmigrationは前進のみを前提にしており、旧イメージ復帰にはDBの復元が必要。
4. **SQLiteのDDLは一部トランザクション外で動く。** `GenerateScript(… NoTransactions)`（`SqliteStorageInitializer.cs:47`）が示すとおり、適用途中の失敗が「どこまで進んだか」はmigration単位でしか保証されない。**【推測】** EF Coreの `MigrateAsync` はmigrationごとにトランザクションで包むため、1つのmigration内は原子的だが、複数migrationにまたがる途中失敗は中間状態になりうる。だから**適用前のDBコピーからの復元**を失敗時の保証にする。
5. **sem-cdは新イメージ起動前に止まったアプリのデータを丸ごとバックアップする**が、migration適用は起動前に行わない（新イメージの起動 `activate` が最初のDB接触）。ここへ適用を挟む位置はsem-cd側にまだ無い（`updater.py:539-553`）。
6. **ブラウザー・機能の側には影響しない**：UIはmigration適用を前提にしない。この設計は運用経路だけの話である。

## 2. 要件

| # | 要件 | 補足 |
|---|---|---|
| R1 | **失敗時にDBを壊さない** | 原DBへ直接適用しない。適用は作業コピー上で行い、検証に通ったものだけを原DBと入れ替える（`init-storage` の「作業領域→検証→配置」と同型）。入れ替えは `rename`（同一ファイルシステム）で、失敗時に元のDBが残る |
| R2 | **適用前の保全** | 適用開始前に、検証済み（`verified.json`＋sha256）の保全スナップショットを作る。保全が作れなければ適用しない。保全先は既存の `startup-*` 形式と区別できる名前（例：`pre-migrate-*`）にし、16件整理の対象外にするか別枠で保持する（【判断】） |
| R3 | **冪等** | 適用済み・未適用なしで再実行しても何も変えず、成功（`result=up-to-date`）を返す。途中で止まった再実行は、作業領域が残っていれば自動再開せず拒否して手動確認とする（`init-storage` の方針と同じ） |
| R4 | **`--check`（確認だけ）** | DB・鍵・保全先へ**一切書かない**。適用済み／未適用の件数とID、適用可否（schema一致・整合性・履歴が先頭一致）だけを報告する。lease取得も読み取り専用とする（稼働中のアプリがあれば `busy` を報告し、DBは開かない） |
| R5 | **sem-cdの更新フローとの接続** | 更新時にアプリ停止→保全（既存）→**migration適用**→新イメージ起動、の順序にできること。失敗時は新イメージを起動せず、既存の `failed-before-start` 系の扱い（旧コンテナ再開）か、適用済みなら止まって手動復旧、のどちらかが明確なこと |
| R6 | **権限・鍵・秘密値** | 新しい権限を持たない。運用者は既存の「アプリ停止＋DB・鍵のvolumeを操作できる権限」（`HostOperator.cs:14`）のまま。鍵は**コピーのみ**（スナップショット内）で、内容を読まず・出力しない。出力はID・件数・固定語・スナップショットIDだけで、パス・例外本文を出さない。root実行は拒否する（`init-storage` と同じ `root-not-allowed`） |
| R7 | **由来の不変** | 適用済みmigration・`model-provenance.json` を変更しない。この機能は既存のmigrationを**適用するだけ**で、migrationを生成・変更しない |
| R8 | **失敗を成功扱いしない** | 結果は `up-to-date`／`applied`／`ready-to-apply`／拒否／失敗／部分成功を区別する。適用後は製品と同じ `ProductStorage.OpenAsync` で事後検証する |

## 3. 案

### 案A：`--host-operator apply-migrations` コマンド（`init-storage` と同型）

`HostOperator` に4つ目のコマンド `apply-migrations --check | --confirm` を足す。処理は `ProductStorageInitializer` と並ぶ新クラス（仮：`ProductStorageMigrator`）に置く。

**流れ（`--confirm`）**
1. 設定読込（デモは拒否）、root拒否、リンク拒否、`StorageLease` 取得（稼働中は `busy`）。
2. DB・鍵・保全先の存在と権限の事前検査（`init-storage` の `Precheck` と逆の条件：DBが**ある**こと）。
3. 保全：`OpenAsync` と同じ要領でDB（オンラインbackup）＋鍵をコピーし、`verified.json` を作る（`pre-migrate-*`）。この時点の履歴・件数を記録。
4. 作業コピー（`.sem-migrate-<id>/database.sqlite`）をスナップショットから作り、そこで `SqliteStorageInitializer.InitializeAsync` を実行（履歴の先頭一致・schema一致・整合性の検査込み。未知DBは拒否）。
5. 作業コピーを製品と同じ検証（既知＝適用済み、整合性、鍵リング）にかける。
6. lease保持のまま、原DBを `rename` で退避（`database.sqlite.pre-migrate`）→作業コピーを配置→`-wal`・`-shm` が無いことを確認。失敗したら退避を戻す。
7. lease解放後に本番設定で `ProductStorage.OpenAsync` による事後検証。結果は `SEM_HOST_OPERATOR_OK command=apply-migrations result=applied from=<件数> to=<件数> snapshot=<ID>`。

**`--check`**：1・2の読み取り版＋原DBを `Mode=ReadOnly` で開き履歴を比較するだけ。`ready-to-apply pending=<件数>`／`up-to-date`／拒否理由を返す。**【推測】** 先頭一致・schema一致の検査は、原DBを読み取り専用で開いたままメモリ上の参照DBと比較する形に切り出せる（現行は `BeginTransaction` を使う書込み可能接続前提のため、読み取り専用版の切り出しが要る）。

- **利点**：既存の運用コマンドの作法（固定語出力・`--check/--confirm`・lease・巻き戻し）に揃う。sem-cdから切り離して単独で検証・運用できる。原DBは入れ替えまで不変で、R1〜R4・R6〜R8を満たしやすい。`docs/auth/INIT-STORAGE-DEPLOY.ja.md` と同じ手順（pause→停止→`--check`→`--confirm`）で使える。
- **リスク**：新しいコードが `OpenAsync` と重複する（保全・検証）。`OpenAsync` の保全部分を共通化する改修が要る場合、既存経路の回帰リスクがある。入れ替え（`rename`）のクラッシュ途中の状態（退避済み・未配置）を扱う復旧手順が要る。手動実行なので、sem-cdの更新と手順がずれると「新イメージが起動拒否」状態が残る。
- **テスト**：`tests/Sem.Hosting.Checks` に合成DB（前migrationまで適用）を作り、(a) `--check` が何も書かない（DBのsha256とファイル一覧が不変）、(b) `--confirm` で最新へ更新され既存行が保持される、(c) 再実行が `up-to-date`、(d) 未知schema・履歴非prefix・整合性破損・旧イベント残りで拒否し原DB不変、(e) 失敗注入（`StorageInitHooks` と同型のフック）で各段階の失敗が巻き戻る、(f) 稼働中（lease保持）で `busy`、(g) 出力に秘密・パス・例外本文が出ない、を確認する。`tests/Sem.Storage.Checks` の隔離合成DBの更新検査と、`scripts/storage-source-checks.py` は変更しない。

### 案B：起動時の明示フラグによる適用（`SEM_AUTH_APPLY_MIGRATIONS=1` など）

`Program.cs` の起動時に、明示フラグがあるときだけ `OpenAsync` の前に適用処理を走らせる。

- **利点**：運用者が別コマンドを実行せず、sem-cdの更新（新イメージ起動）と自然につながる。コンテナ1回の起動で完結する。
- **リスク**：**CLAUDE.md・`docs/storage/FOUNDATION.ja.md:56` が禁じる「起動すれば無条件に実DBへmigrationする」へ近づく**（フラグが残ったままの再起動・環境変数の持ち越しで、意図しない適用が起こりうる）。起動処理（Webホスト）が書込みを持つことになり、`--host-operator` が持つ「Webホストへ進まない」境界（`HostOperator.cs:12`）を崩す。`--check` に相当する確認専用の経路がない。失敗時のコンテナ再起動ループで保全が積み上がる（1.3-1）。**【推測】** ヘルス確認待ちのsem-cdと組み合わせると、適用途中のタイムアウトでsem-cdが失敗と判定し、適用中のコンテナを停止する恐れがある。
- **テスト**：フラグなしでは何も適用されないこと、フラグ付きの適用と失敗時の起動拒否、フラグの持ち越しの検査が要る。**非推奨**（理由は4章）。

### 案C：sem-cdの更新手順へ組み込む（案Aのコマンドを更新フローから呼ぶ）

sem-cdの `execute`（`updater.py:531-560`）で、`backup` 完了後・`activate` 前に、**新イメージで**単発コンテナを起動して `--host-operator apply-migrations --confirm` を実行する。失敗時は新イメージを起動せず、旧コンテナを再開できるか（保全から復元できるか）を判定する。

- **利点**：更新が自動化され、「migrationのある更新を当てて起動拒否で止まる」状態が起きにくい。sem-cdの停止後バックアップ（`data.tar`）が適用前保全として使える（既に検証済みハッシュつき）。
- **リスク**：sem-cdは公開・更新の中枢で、変更は影響が大きい（`scripts/cd/updater.py`・`updater_checks.py`・`docker_updater_checks.py` の変更、更新の失敗モードの追加）。「適用後に失敗したとき旧イメージへ戻せない」（1.3-3）を自動で扱うには、`data.tar` からの復元手順の設計が要る。実機（DXP）でしか確認できない部分が多い。CLAUDE.mdは「CI改善は低優先度」とし、独立したバックエンド拡張を先行しない方針。
- **テスト**：`scripts/cd/updater_checks.py`・`docker_updater_checks.py` に、適用成功・適用失敗（新イメージ未起動で止まる）・適用中断のフェーズ（`interrupted`）の検査を足す。実機・公開応答での確認は別枠（未実施の区別を保つ）。

## 4. 推奨案と段階的な実装

**推奨：案A（コマンド）を先に作り、手動運用で使えるようにする。案Cは案Aが実機で使われて安定してから、別の判断で行う。案Bは採らない。**

理由：
- 案Aは既存の作法（`init-storage`）と同型で、小さく安全に検証できる。DBを壊さない保証（作業コピー→検証→入れ替え、適用前保全）を単独のコードで持てる。
- 現在の利用者運用（作り直し）から、本番運用前の更新手段へ最小の追加で進める。sem-cdは変更不要で、運用手順（停止→`--check`→`--confirm`→起動）として回せる。
- 案Bは起動時に書込みを持ち込み、CLAUDE.mdの方針と衝突する。
- 案Cは案Aの出力（固定語・終了コード）を前提にするので、順序として案Aの後になる。

**実装PRの分割（1PR＝1接続）**

| PR | 内容 | 検証 |
|---|---|---|
| PR1 | `ProductStorageMigrator`の**`--check`のみ**：`apply-migrations --check`（読み取り専用の事前検査。DB・鍵・保全先へ書かない）。`SqliteStorageInitializer` の検査部分を読み取り専用で再利用できる形へ最小限に切り出す（既存の挙動は変えない） | `Sem.Hosting.Checks`（書込み不在の指紋比較・各拒否理由）、`Sem.Storage.Checks`（既存検査の回帰） |
| PR2 | `--confirm`：適用前保全（`pre-migrate-*`）→作業コピーで適用→検証→入れ替え→事後検証。巻き戻しと失敗注入フック | `Sem.Hosting.Checks`（成功・冪等・失敗注入・稼働中・原DB不変・出力に秘密なし）、`Sem.Storage.Checks` |
| PR3 | 運用文書：`docs/auth/INIT-STORAGE-DEPLOY.ja.md` と同形式の更新手順（pause→停止→`--check`→`--confirm`→起動→resume）と、失敗時の復元手順（保全スナップショットからの戻し） | `python3 scripts/` の静的検査。実機は未実施 |
| PR4（任意・後続） | sem-cdの更新フローへ案Cの組み込み | `updater_checks.py`・`docker_updater_checks.py`。実機確認は別枠 |
| 別枠 | 日次バックアップ（後続）。この設計の保全は**適用直前の1回**で、日次バックアップの代わりにしない | — |

PR1とPR2は同じクラスを拡張するが、`--check` を先に出すことで、読み取り専用の検査の挙動を先に固定できる。

## 5. 利用者の判断が要る点

1. **方式**：案A（推奨）で進めてよいか。案C（sem-cd組み込み）を将来行う意向か。
2. **保全スナップショットの保持**：`pre-migrate-*` を `startup-*` の16件整理の対象外にして別枠で保持するか（容量と、sem-cdの `data.tar` に含まれる点に注意）。保持件数・手動削除でよいか。
3. **失敗時の復元の扱い**：復元（保全から原DBへ戻す）を、運用文書の手順（手動）だけにするか、`apply-migrations --restore` のような機能を後続で足すか。
4. **旧イメージへ戻す運用**：migration適用後の旧イメージ復帰は「保全から復元」で行う前提でよいか（1.3-3）。
5. **旧テストイベント残りの扱い**：`SqliteStorageInitializer` は旧テストイベントが残るDBを拒否する（`SqliteStorageInitializer.cs:70-75`）。この拒否を維持してよいか（現状の運用で該当する既存DBがあるか）。
6. **適用のタイミング**：停止中の手動実行だけでよいか。sem-cdの自動更新（timer）との関係（migrationを含む更新だけは `blocked` にして手動適用を待つ運用か）。
7. **実機での確認**：実DXP・実volumeでの実行は利用者作業で、この設計の範囲外。確認の日程と、実DBのコピーを使う合成検証の可否。

## 6. 未実施の区別

この文書は設計案である。実装・テスト・CI・実機・実volume・人の受入は**すべて未実施**。根拠の行番号は作成時点（`origin/main` 1a67073）のものである。
