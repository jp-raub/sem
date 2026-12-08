# 日次バックアップ 手動バックアップの保持変更（180日）実装記録

設計：[DAILY-BACKUP-DESIGN.ja.md](DAILY-BACKUP-DESIGN.ja.md)（7章・15.2章 Q1）。前提：[PR2（保持）](DAILY-BACKUP-PR2.ja.md)・[手動API](../ui/BACKUP-MANUAL-CONNECTION.ja.md)。**サーバーのみ**（UI・`wwwroot`・migrationは変更しない）。実DB・実鍵・実volumeには触れていない（検査は一時ディレクトリの合成データ）。

## 1. 変更点（利用者の回答）

利用者の回答：手動は自動の7回分に**含めない（別枠）**は維持。**最大件数は指定しないが、180日で期限切れにしたい**。

| 項目 | 変更前 | 変更後 |
|---|---|---|
| 手動の保持 | 検証済みの新しい3件 | **作成から180日を超えた検証済みだけ削除**（件数上限なし） |
| 自動の保持 | 新しい7件 | 変更なし |
| `pre-restore-*` | 保持の対象外 | 変更なし（触れない） |
| `BackupRunnerOptions` | `KeepManual`（3） | **`ManualRetentionDays`（既定 `BackupRetention.DefaultManualRetentionDays`＝180）**。位置は同じ |
| `BackupRetention.Apply` | `(root, newName, kind, keepAuto, keepManual, beforeDelete)` | `(root, newName, kind, keepAuto, manualRetentionDays, now, beforeDelete)` |

ワーカー・手動APIの登録箇所は `BackupRunnerOptions` の既定値を使うため変更なし。状態ファイル `retention` の語（`kind`＝auto／manual、`result`＝ok／clock-rewind／delete-failed／scan-failed）は固定語のまま。

## 2. 規則

1. 期限の判定は**コピー名の時刻**（`yyyyMMddTHHmmssfff`、UTC）と現在時刻（`BackupRunner` の注入可能な `TimeProvider`）。**180日を超えたものだけ**削除（ちょうど180日は残す）。`verified.json` の `createdAt` は読まない。
2. 整理は今回の手動が検証済みになった後だけ、`backup.lock` を保持したまま、**手動だけ**を対象にする（自動・`pre-restore-*` には触れない）。
3. 安全側の規則は従来のまま：検証済みでないもの（残骸）は数えず消さない／リンク・形式外・通常ファイルは消さない／削除の直前に再確認／先に `verified.json` を消してから削除／削除失敗は成功扱いにせず `delete-failed`（固定語）で状態ファイルへ／時計の巻き戻り（同じ種類に今回より新しい時刻がある）では何も消さず `clock-rewind`。
4. **最新の検証済み1件は期限が過ぎても残す**（全体で最後の検証済みを消さない）。手動の整理は今回の作成の直後に走るので、通常は今回分が最新として残る。
5. 時刻名が読めない場合は消さない側に倒す。

## 3. 容量と運用上の注意（件数上限なし）

- 手動には件数の上限がないため、**手動を取り続けると180日分がたまる**。1件の大きさ（DB＋鍵）×取った回数が、そのまま `/backup` の使用量になる。
- 空き容量の検査は既存（PR1）のまま：作成のたびに空き容量を確かめ、足りなければ作らない（`insufficient-space`）。件数で自動的に減ることはないので、**利用者は `/backup` の空きを時々確認し、不要になった手動コピーは人が整理する**。必要なら手動の取りすぎ（短い間隔の連続実行）を控える。
- 手動のクールダウン（手動API）は従来のまま。

## 4. 仮決定（変更したい場合は指摘してほしい）

1. 日数の境界は「**180日を超えた**（`now - 作成時刻 > 180日`）」。ちょうど180日は残す。
2. 日数は定数（既定180）で、環境変数・画面の設定は設けない。検査・将来の設定のため `BackupRunnerOptions.ManualRetentionDays` で上書きできる。
3. 手動の整理は手動を取った回にだけ走る（自動の実行では手動の期限切れを消さない）。手動を取らない期間は期限切れが残る。
4. 日数に0以下を指定されても最低1日として扱う。

## 5. 検査

`dotnet run --project tests/Sem.Hosting.Checks -c Release`（`BackupRetentionChecks.cs`。偽の時計で、実時間待ちなし）。

- 境界：179日・ちょうど180日は残り、180日と1ミリ秒・181日・300日は消える。`retention` は `kind=manual`・`ok`・削除3件。
- 最新保護：期限切れでも唯一の検証済みは消さない。
- 非干渉：古い自動・`pre-restore-*`・残骸には触れない／自動の回は手動に触れない／手動を5回取っても自動7件は不変。
- 巻き戻り：同じ種類に未来の時刻があれば期限切れがあっても何も消さず `clock-rewind`。
- 削除失敗：`delete-failed`・標準エラー固定語1行（`kind=manual stage=delete`）。
- 設定：自動の枠（2）・手動の日数（3）に従う。並行実行・`Isolation` は「180日以内なら全部残る」へ更新。

手動API・ワーカーの検査（`tests/Sem.EventAdmin.Checks`）は `BackupRunnerOptions` の既定値を使う経路で再実行して成功を確認した。

## 6. 未実施

- CI（必須6ジョブ）・実機・実NAS/volume・180日経過後の実運用・人の受入は**未実施**。
