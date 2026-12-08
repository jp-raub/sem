# 日次バックアップ PR4「自動実行ワーカー」実装記録

設計：[DAILY-BACKUP-DESIGN.ja.md](DAILY-BACKUP-DESIGN.ja.md)（3章・4.4・9章・13章-4・7・10・14章のPR4行）。前提：[PR1（作成・検証）](DAILY-BACKUP-PR1.ja.md)・[PR2（保持）](DAILY-BACKUP-PR2.ja.md)・[PR3（時刻設定）](../ui/BACKUP-SCHEDULE-CONNECTION.ja.md)・[PR5（手動API）](../ui/BACKUP-MANUAL-CONNECTION.ja.md)。

**`SEM_BACKUP_DIRECTORY` が明示された実認証モードだけ**で自動実行が動く。未設定（既定）では何も登録せず、demo の挙動は変わらない。**実DB・実鍵・実volumeには触れていない**（検査は一時ディレクトリの合成DB・合成鍵・偽の時計だけ）。UI・`wwwroot`・migration は変更していない（画面は PR6）。

## 1. 入れたもの

| 場所 | 内容 |
|---|---|
| `src/Sem.Web/Runtime/BackupWorker.cs`（新規） | `BackupWorker : BackgroundService`（60秒周期の判定）、`IBackupAutoExecutor`／`BackupRunnerAutoExecutor`（`BackupRunner` を自動種別で呼ぶ）、`BackupWorkerOptions`（周期・起動後の猶予・再試行間隔・標準エラー。検査で差し替える）、`AddSemBackup`（登録条件） |
| `src/Sem.Web/Program.cs` | `ProductSettings.Load` の直後に `BackupSettings.Load`（同じ try の中。設定が不正・demo で設定ありなら従来どおり `SEM_PRODUCT_STARTUP_REJECTED`）。登録は実認証ブロックの中の `AddSemBackup(product, backup)` 1行だけ |
| `src/Sem.Hosting/BackupRunner.cs`・`BackupRetention.cs` | `failed-attempts-limit`（残骸が3件以上なら作成を始めない）を追加。`BackupRetention` と `IsVerified` を public にし、残骸の数え方を `CountRemnants` に集約（状態ファイルの `remnants` と同じ定義） |
| `tests/Sem.EventAdmin.Checks/BackupWorkerChecks.cs`（新規） | ワーカーの検査（後述）。`Program.cs` から実行 |
| `scripts/authentication-source-checks.py` | PR4 の静的検査（登録位置・時計の注入・読むだけ・固定語・検査の網羅・文書） |

### 1.1 判定（設計4.4。毎周期）

周期ごとに次を順に判定する（`RunOnceAsync`）。

1. 起動（またはワーカー生成）から **5分未満**なら何もしない（起動時保全と負荷を重ねない）。
2. 直前に失敗していて待ちの途中なら何もしない（1.3）。
3. JST の現在時刻を求め、`BackupSchedules`（Id=1）の `TimeOfDayMinutesJst` を**毎周期DBから読み直す**。行なし・読めない・範囲外は既定の 03:30 JST（210分）。この読込（`BackupSchedules を読む`）はワーカーの唯一のDBアクセスで、書かない・監査に書かない。
4. 現在時刻が指定時刻より前なら何もしない。
5. 保存先に **その JST 日付の検証済みの自動コピー**（`auto-<JST日付>-…`、`verified.json` あり、リンクでない）があれば何もしない。手動・未検証の残骸は数えない。
6. 無ければ `BackupRunner` を自動種別で1回呼ぶ（保持 PR2 込み）。

「その日に作ったか」は保存先の実体で見る（メモリの記録に頼らない）。そのため再起動をまたいでも1日1件で、**時計が巻き戻っても作成済みの日には重ねて作らない**。名前の日付は作成時の JST 日付なので、過去の日付へは遡らない。

### 1.2 取りこぼし

停止中に指定時刻が過ぎても、起動から5分後以降の最初の周期で、当日分が無ければ作る（設計4.4）。前日以前の分は作らない。

### 1.3 失敗・busy・停止

| 結果 | 扱い |
|---|---|
| 成功 | 連続失敗を0に戻す |
| `busy`（`backup.lock` を他が保持） | **失敗ではない**。何も作られていないので、記録せず待ちも作らず、次の周期（60秒後）に判定し直す |
| `cancelled`（停止要求） | 失敗に数えない。ループは例外なく終わる |
| 上記以外の失敗（`unavailable`／`space`／`copy`／`verify`／`mark`／`failed`） | 連続失敗に数え、**同じ日の再試行は30分あける**（毎分残骸を増やさない） |
| `failed-attempts-limit`（残骸3件以上） | 人の確認が要るので**翌 JST 日の0時まで再実行しない**。翌日の指定時刻以降に判定し直す（毎日標準エラーに1行出る） |
| 実行部が例外を投げた | 失敗として握りつぶし、標準エラーへ `SEM_BACKUP_FAILED kind=auto stage=failed` の1行だけ。例外本文・パスは出さない |

時計が巻き戻ったときは、起動後の猶予も失敗後の待ちも巻き戻り後から数え直す（巻き戻りで連続実行にならず、永久に待ちもしない）。ワーカーの例外はループの中で握りつぶし、アプリを落とさない。通知は作らない（設計9章）。失敗は `BackupRunner` が状態ファイル（`consecutiveFailures`・`remnants`・`lastAuto`）と標準エラー1行（固定語）へ残す。

### 1.4 登録条件（`AddSemBackup`）

| 条件 | 結果 |
|---|---|
| `SEM_BACKUP_DIRECTORY` 未設定（`BackupSettings.Load` が null） | 何も登録しない（自動実行なし・手動APIは `disabled`）。既定の挙動は不変 |
| demo（実認証の設定なし）で設定あり | `BackupSettings.Load` が混在として拒否（起動拒否。PR1 の仕様どおり） |
| 実認証＋設定あり（Linux） | 1つの `BackupRunner` から `IBackupManualExecutor`（`BackupRunnerExecutor`）・`IBackupAutoExecutor`・`BackupWorker`（`IHostedService`）を登録。**手動API（PR5）は `disabled` でなくなる** |
| Linux 以外 | 登録しない（`BackupRunner` は Linux のみ） |

## 2. 仮決定（変更したい場合は指摘してほしい）

1. **失敗後の再試行は30分あける**（設計に数値は無い）。60秒ごとの再試行は残骸を急速に増やすため。残骸3件で止まる `failed-attempts-limit` と併せ、1日に最大約3件で止まる。値は `BackupWorkerOptions` で変えられる。
2. **`failed-attempts-limit` はこの PR で実装した**（PR2 で PR4/PR5 送りとしたもの）。判定は `BackupRunner` の中（`backup.lock` 取得後・作成前）に置き、自動・手動の両方に効く。残骸は種類を問わず3件以上（設計7.2-5）で、人が消すまで続く。
3. **手動APIでの `failed-attempts-limit` の見え方は PR5 のまま**：応答・監査の固定語は `ResultWords` に無いので `failed`（500）に丸められる（作成はされず、成功にも見えない）。設計8.3の 503 `failed-attempts-limit` への対応は PR5 の語彙の拡張で、画面（PR6）と一緒に直すのが自然なので、ここでは変えていない。
4. **残骸上限の翌日待ち**：同じ日に何度呼んでも状況は変わらないため。人が残骸を消した後も、翌日の指定時刻まで自動は動かない（手動は直ちに取れる）。
5. **起動後5分は常に適用**：停止後の再起動だけでなく、アプリが動き続けているときの判定も、ワーカー生成から5分は何もしない（実害は無い）。
6. **ワーカーは `Sem.Web` に置く**：DB の時刻設定を読むため（`Sem.Hosting` は `Sem.Storage` を参照しない）。`BackupRunner` は従来どおり `Sem.Hosting`。
7. **`BackupRunnerOptions` の末尾に `RemnantLimit`（既定3）を追加**（既存の位置引数は不変）。`BackupRetention`／`IsVerified` を public にしたのはワーカーが同じ判定を使うため。
8. 手動と自動の同時実行はプロセス内では別系統で、`backup.lock` の `busy` が防ぐ（設計3.2-3）。`busy` を受けた側が結果を失わない（自動は次の周期、手動は応答 `busy`）。

## 3. 検査（`tests/Sem.EventAdmin.Checks/BackupWorkerChecks.cs`、合成データのみ）

`dotnet run --project tests/Sem.EventAdmin.Checks -c Release`（全検査は長い。この区画だけ反復するときは末尾に `-- --backup-worker`）。`failed-attempts-limit` は `tests/Sem.Hosting.Checks/BackupRemnantLimitChecks.cs`（既定は3件・種類を問わず数える・検証済みと形式外は数えない・自動も手動も作らず固定語1行と状態へ記録・残骸を減らすと再開）。既存の `BackupRunnerChecks` は残骸を何件も積んで続ける前提なので、検査用の `Runner()` では上限を無効（`int.MaxValue`）にしている。時計は偽（`FakeClock`）と、`PeriodicTimer` を進める `ManualTimeProvider`。**実時間は待たない**（長時間 sleep なし。待つのはループが1周期進むまでの数ミリ秒の確認だけ）。

- 既定 03:30（行なし）：03:29:59 は未到達・03:30:00 で1件・同日は作らない。JST 日付の境（UTC の前日 18:30）で判定。
- 設定変更の再読込：作成済みの日に変えても同日は作らない・翌日から新しい時刻・早い時刻へ変更で次の周期に作る・遅い時刻へ変更で待つ・23:59 指定で 00:01 は前日分を作らない。読めない（DBが使えない）ときは既定 03:30。
- 手動・未検証の自動は当日分に数えない。
- 取りこぼし：起動後5分の猶予（4分59秒は待つ・5分で作る）・前日分へ遡らない・起動後に巻き戻っても猶予を数え直す。
- 時計の巻き戻り：作成済みの日へ戻っても重ねて作らない。失敗後に巻き戻っても待ちを数え直し、連続実行しない。
- busy：失敗に数えず、毎周期判定し直し、標準エラーなし。失敗の連続：30分未満は再試行しない・30分後に再試行・成功で連続0。`failed-attempts-limit`：同日は再実行せず翌日に再開。
- 例外：実行部の例外は握りつぶして固定語1行（番兵・パスなし）。取消：実行中の取消は例外で伝わり失敗に数えない・`cancelled` も数えない。
- ループ：60秒ごとの判定（4周期で4回）・03:30 の周期で1件・停止（キャンセル）で例外なく終わる・実行中の停止で実行部へ取消が届く・例外が出てもループが生き続ける。
- 登録条件：未設定は何も登録しない・demo で設定ありは混在拒否・`Program.cs` の位置（`ProductSettings.Load` の直後・実認証ブロックの中だけ）・設定ありでワーカー／手動／自動の実行部が登録される。**手動API が登録した実 `BackupRunner` で `idle`→実行→検証済みの手動コピー**。
- 実 `BackupRunner`（合成DB・合成鍵）：自動の名前形式で検証済みコピー・`verified.json` の `kind=auto`・状態ファイル `lastAuto`・`backup.lock` 保持中は busy（何も作らず失敗に数えず標準エラーなし）・残骸3件で `failed-attempts-limit`（作らない・状態と標準エラー1行・パスなし）・残骸を消すと翌日に再開。
- 既存の検査（`Sem.Hosting.Checks` ほか全検査・`scripts/*.py`）は変更なしで通す。

## 4. 未実施

- CI（必須6ジョブ）・実機・実NAS/volume・**実時間での運用**（実際に60秒ごとに回り、03:30 JST に作られることの確認）・長期間の自動運用・人の受入は**未実施**。
- root 実行の環境のため、権限系の一部は `RefuseRoot=false` で実行している（PR1 同様）。
- 画面（時刻設定・手動実行・一覧・結果。PR6）・復元（PR7 以降）・配置文書（PR8）・手動APIの `failed-attempts-limit` 固定語（仮決定3）は後続。
