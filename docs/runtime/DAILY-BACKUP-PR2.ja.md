# 日次バックアップ PR2「保持」実装記録

設計：[DAILY-BACKUP-DESIGN.ja.md](DAILY-BACKUP-DESIGN.ja.md)（7章・13章-8・14章のPR2行）。前提：[DAILY-BACKUP-PR1.ja.md](DAILY-BACKUP-PR1.ja.md)。**製品の起動経路（`Program.cs`）・ワーカーへはまだ接続していない（PR4）ので、既定（demo）・未設定の挙動は変わらない。** 実DB・実鍵・実volumeには触れていない（検査は一時ディレクトリの合成DB・合成鍵だけ）。

## 1. 入れたもの

| 場所 | 内容 |
|---|---|
| `src/Sem.Hosting/BackupRetention.cs`（新規） | 保持の本体。`BackupRetention.Apply(root, newName, kind, keepAuto, manualRetentionDays, now)` が `RetentionResult`（固定語の結果・削除数・失敗数・触れなかった数）を返す。例外は外へ出さない |
| `src/Sem.Hosting/BackupRunner.cs` | 今回の作成が `verified.json` まで成功した後、**`backup.lock` を保持したまま**同じ種類の枠だけを整理する。`BackupRunnerOptions` に `KeepAuto`（既定7）・`ManualRetentionDays`（既定180。初版は `KeepManual`＝3件だった）を末尾へ追加（既存の位置引数は不変）。状態ファイルに `retention` を追加。`remnants` の数え方を「`verified.json` が無い」から「検証済みでない」へ揃えた（7.2-7） |
| `tests/Sem.Hosting.Checks/BackupRetentionChecks.cs`（新規） | 保持の検査（`BackupRunnerChecks` を `partial` にして部品を共有）。`BackupRunnerChecks.RunAsync` の末尾から実行 |

### 1.1 規則（設計7.2との対応）

1. **今回が検証済みのときだけ整理**（7.2-1）：整理は作成成功の直後だけ。作成・検証に失敗した回は何も消さず、`retention` も書かない。
2. **自動は新しい7件**（7.2-2）：検証済みの自動を名前の時刻（`yyyyMMddTHHmmssfff`、同時刻は名前の辞書順）で新しい順に並べ、8件目以降を消す。日数は使わない。
3. **手動は別枠で、作成から180日で期限切れ（件数上限なし）**（7.2-3、Q1 M1。初版の「新しい3件」は[手動保持の変更](DAILY-BACKUP-MANUAL-RETENTION.ja.md)で置き換えた）：手動の整理は手動だけ、自動の整理は自動だけを対象にする。互いの枠を押し出さない。
4. **時計の巻き戻り**（7.2-4）：同じ種類に今回より新しい時刻の検証済みがあれば整理しない（`clock-rewind`）。今回分は消さない。
5. **残骸は数えず消さない**（7.2-5・7）：検証済みの判定は `verified.json` が通常ファイル（リンクでない）で、JSON として読め、`files` 配列があること。無い・壊れている・`files` 欠落・空のものは残骸で、枠の数にも削除にも含めない（`remnants` に数える）。残骸の上限3件で作成を止める `failed-attempts-limit` は、この PR では入れていない（後述の仮決定4）。
6. **削除失敗は残して次回へ**（7.2-6）：失敗しても今回の作成の成功は取り消さず、連続失敗にも数えない。
7. **最新の検証済みは消さない**：枠の設定が0以下でも最低1件を残す。今回分（`newName`）は常に除外する。

### 1.2 削除の安全策

- 対象は `/backup` **直下の実ディレクトリ**で、名前が自動／手動の正規表現に完全一致するものだけ。`pre-restore-*`・形式外の名前・通常ファイル・リンク・人のファイルには触れない。
- 保存先全体に `RejectLinks`（途中のリンク拒否）を行い、各削除の**直前に**もう一度、直下であること・名前の形式・パス途中のリンクなし・実ディレクトリであること・**内部にリンクを含まないこと**を確かめる。内部にリンクを含むコピーは超過でも消さず、`skipped` に数える（リンク先は辿らない）。
- 削除は先に `verified.json` を消してから `Directory.Delete`。途中で失敗しても半端なコピーが検証済みに見えることはない（残骸になり、`remnants` に数える）。
- 保存先を列挙できない場合は何も消さず `scan-failed`。

### 1.3 状態ファイルと標準エラー

`backup-status.json` の `retention` に `{kind, result, deleted, failed, skipped, at}`。`result` は固定語 `ok`／`clock-rewind`／`delete-failed`／`scan-failed`。削除失敗・走査失敗のときだけ標準エラーへ `SEM_BACKUP_RETENTION_FAILED kind=auto|manual stage=delete|scan` を1行（成功・巻き戻りは書かない）。パス・例外本文・メールは出ない。作成に失敗した回は前回の `retention` を残す。

## 2. 仮決定（変更したい場合は指摘してほしい）

1. **保持は `BackupRunner.RunAsync` の中で行う**（設計3.1「実行器を1つにして保持を1か所に集める」）。ワーカー（PR4）・手動API（PR5）は何も足さずに保持が効く。保持だけを呼ぶ口は作っていない。
2. **手動の枠内外**：手動は自動の7件に数えない（別枠）。手動を取った回に整理されるのは手動だけで、自動の件数は手動では変わらない。
3. **内部にリンクを含む検証済みコピー**は、枠の数には**数える**が削除しない（超過分が残り得る）。数えない案だと有効なコピーが余計に消えるため、安全側にした。
4. **`failed-attempts-limit`（残骸3件で作成を止める）はこの PR に入れない**。PR1 の作成の挙動を変えるため、判定を持つ PR4（ワーカー）または手動API（PR5）で扱う。状態ファイルの `remnants` は既に数えている。
5. **名前の時刻だけで新旧を決める**（`verified.json` の `createdAt` は読まない）。同時刻は名前の辞書順。
6. **`remnants` の定義変更**：PR1 では「`verified.json` が無い」だった数を、保持の検証済み判定に揃えた（壊れた `verified.json` も残骸）。PR1 の検査には影響しない。
7. **既存検査の期待値を1か所だけ更新**：`Isolation`（手動を20件取って20件残る前提）を、保持の既定どおり手動3件に更新した（その後、手動は180日保持になり、20件残る前提へ再更新した）。

## 3. 検査（`tests/Sem.Hosting.Checks`、合成データのみ）

`dotnet run --project tests/Sem.Hosting.Checks -c Release`（バックアップ検査は213検査）。

- 自動7件：7件までは消えない（間が数日空いても）・8件目で最古だけ消える・5件なら消えない・状態に結果と件数。
- 手動別枠：手動を5回取っても自動7件は不変・手動は件数で消えず（180日以内なら全部残る。現行の検査は[手動保持の記録](DAILY-BACKUP-MANUAL-RETENTION.ja.md)）・自動を足しても手動は減らない・自動の枠（2）と手動の日数の設定に従う。
- 残骸・形式外：`verified.json` なし／壊れ／`files` 欠落／空は数えず消さない。`pre-restore-*`・形式外・大文字の名前・形式一致の通常ファイル・人のファイルは不変。作成・検証に失敗した回は何も消さず `retention` を書かない。
- リンク：内部リンクを含む検証済み・保存先直下のリンク・`verified.json` がリンクのコピーに触れない。リンク先（保存先の外）が不変。
- 並行実行：6並列を3ラウンド（成功かbusyだけ・手動は成功した数だけ残る（180日以内）・残骸なし）。整理（削除）の最中に入った別の実行は busy。
- 最新保護：枠0・負でも最新1件は残る。時計の巻き戻りでは整理せず `clock-rewind`。今回分が検証済みでなければ何も消さない。
- 削除失敗：作成の成功は取り消さない・検証済みは元のまま・状態に `delete-failed`（固定語）・標準エラー1行・出力にパス・本文・秘密なし・連続失敗に数えない・次回に持ち越し分も消えて `ok` に戻る・1件の失敗でも他の超過分は整理・保存先を列挙できなければ `scan-failed`。

## 4. 未実施

- CI（必須6ジョブ）・実機・実NAS/volume・実際の保持運用（長期間の自動運用）・人の受入は**未実施**。
- root 実行の環境のため、`Environment.IsPrivilegedProcess` に依存する権限系の一部は PR1 同様に `RefuseRoot=false` で実行している。
- ワーカー・`Program.cs`・手動API・画面・復元・`failed-attempts-limit`（後続PR）。
