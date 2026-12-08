# 日次バックアップの実行時刻設定の接続

全体管理者が、日次バックアップの**実行時刻**（JST）を指定するAPI。設計は [日次バックアップ設計書](../runtime/DAILY-BACKUP-DESIGN.ja.md) 4章、PR 分けは同14章の **PR3**。**この接続はサーバーのみ**（画面・`wwwroot`・`Program.cs` は変更しない。画面は設計書8.5・14章のとおりPR6で、採用mockにバックアップの画面が無いため利用者と置き場所を決めてから）。**バックアップの作成・自動実行・保持はここに含めない**（作成部品はPR1、自動実行の `BackupWorker` はPR4）。**実DB・実鍵・実volumeには触れていない**（合成データ・一時SQLiteの検査だけ）。

この設定は「保存してあるだけ」で、現時点では何も読まない（PR4の `BackupWorker` が毎周期DBから読み直して使う。表が無い・行が無い・読めないときの既定は **03:30 JST**）。

## 保存モデル（migration `AddBackupSchedule`）

新しい表 `BackupSchedules`（既存の表・列・行は変更しない。既存DBへ行は作らない）。`model-provenance.json` の `postBaselineChanges` に差分を記録し、適用済みmigration・既存の由来は変更していない（[保存基盤](../storage/FOUNDATION.ja.md)）。

| 列 | 内容 |
|---|---|
| `Id` | 主キー。CHECK `Id = 1`（唯一の行） |
| `TimeOfDayMinutesJst` | JSTの0時からの分。CHECK `0〜1439`（`210`＝03:30） |
| `Version` | 同時更新の照合に使う版。CHECK `> 0`（行なし＝版0は表に持たない）。更新ごとに+1 |
| `UpdatedAt` | 最後に保存した時刻（UNIX秒。CHECK `>= 0`） |
| `UpdatedBy` | 最後に保存した全体管理者（`AspNetUsers` へ **Restrict**） |

- **行なし＝既定**：03:30 JST（210分）・版0。`BackupScheduleRules.DefaultMinutes` が唯一の定義で、後続のPR4も同じ値を使う。
- 設計書4.1どおり、サイト設定（`ServiceSettings`）とは**別表**で、サイト設定の版と競合させない。
- 復元するとこの設定もバックアップ時点の値に戻る（設計書4.1）。

## API

実認証モード（`MapSemEventCreation` 経由）だけに登録され、**demoには存在しない**。`Program.cs` は変更しない。

| メソッド・経路 | 内容 |
|---|---|
| `GET /api/ui/admin/backup-schedule` | `{timeOfDayMinutesJst, version, isDefault, updatedAt, defaultTimeOfDayMinutesJst}` |
| `POST /api/ui/admin/backup-schedule` | 本文 `{operationId, expectedVersion, timeOfDayMinutesJst}` → 同じ形（保存後の値） |

- `timeOfDayMinutesJst`：0〜1439の整数（JSTの0時からの分）。画面は「時:分」で入力し、`時×60＋分` に直して送る（分は1分単位。設計書4.2）。
- `version`：行なしは `0`（`isDefault=true`・`updatedAt=null`）。保存のたびに+1。`updatedAt` はUNIX秒（保存時刻）。**変更者（利用者ID）・メールは返さない**。`defaultTimeOfDayMinutesJst` は常に `210`（画面の「既定に戻す」用）。
- **権限**：全体管理者だけ（毎回DBで確認。変更はトランザクション内で再確認）。未認証は401、限定セッション（登録用・復旧用・初期設定用のCookie）は403、**全体管理者以外（一般・担当管理者・降格後）は読取・変更とも403**（設計書4.3。同じ全体管理者向けのサイト設定と同じ扱い）。権限は入力検査（400）より先に確認し、非管理者へ入力検査の結果を返さない。
- **境界**：実認証・共通のPOST境界（CSRF・Origin・`application/json`・本文1KiB上限）・`no-store`・クエリ文字列は400。流量制限は既存の `EventAdminOptions` の流儀で、IP別（既存の `sem-event-admin`／読取政策）＋ユーザー別（`BackupScheduleUserPermitLimit`＝30回/分〔暫定値〕。読取と変更は別の枠）。
- **入力検査**（400。固定語 `{error, code}` で、入力値は応答へ反映しない）：項目はちょうど3つ（余分・重複・欠落・本文が配列やJSONでない場合は `body`）。`operationId` は空でない36字のGUID（`operationId`）、`expectedVersion` は 0 以上の整数（`expectedVersion`）、`timeOfDayMinutesJst` は **0〜1439の整数**（`timeOfDayMinutesJst`。範囲外・小数〔`210.0` を含む〕・指数表記・文字列・真偽値・null・桁あふれは不可）。
- **JSTの固定**：時刻はJSTの0時からの分で表し、コンテナのタイムゾーンに依存しない（日次ダイジェストと同じ。JSTに夏時間は無い）。

## 同時更新・冪等

- **同時更新（競合）**：変更は `BEGIN IMMEDIATE` の1トランザクションで直列化する。`expectedVersion` が現在の版（行なしは0）と違えば **409 `{code:"version"}`**（現在値は返さない。画面は再読込して確認する）。何も書かない（監査も残さない）。行ありの更新は `UPDATE … WHERE Version = 期待値` の行数確認で、行なしは `expectedVersion=0` のときだけINSERT。同じ `expectedVersion` の同時実行は1件だけ成功し、残りは409 `version`。
- **冪等**：監査行のId（`bks:`＋H(操作者|operationId)＋`:`＋H(要求の正規形)）で照合する（migrationなし。サイト設定と同じ型）。同じ操作者・同じ操作番号・同じ内容の再送は、**何も書かず現在の状態**を200で返す（後で他の変更があっても再適用しない）。同じ操作者の同じ操作番号で内容違いは **409 `{code:"operationId"}`**（操作者・操作番号は返さない）。照合は操作者ごとなので、別の全体管理者が同じ操作番号を送っても再送とは扱わず、通常の別操作として版を照合する（古ければ409 `version`。他人の保存済みの結果は返さない）。
- 同じ時刻への保存（現在値と同じ）も成功し、版が進み、監査を残す（「03:30→03:30（JST）」）。
- 途中失敗（表・監査の書込みの失敗）は全体を巻き戻し、500（固定文言・例外本文なし）。同じ操作を保存し直せる。

## 監査

`BackupScheduleChanged`、`EntityId` ＝ `backup`、`ActorId` ＝ 操作者。**`Detail`（`Audits.Detail`）は「03:30→04:15（JST）」の時刻の前後だけ**（設計書4.3。時刻は秘密・個人情報ではなく、障害時の追跡に役立つため。行なしの「前」は既定の03:30）。操作番号・利用者ID・メール・パスは書かない。サイト設定が `Detail` を書かないのは名前・説明が自由記述だからで、この設定は固定形式の時刻だけなので書く。イベント別の監査ログには混ざらない（`EntityId` がイベントではない）。

## 検査

- `tests/Sem.Storage.Checks`：直前migration（`AddAuditDetail`）の隔離合成DBを更新し、増えたのが表 `BackupSchedules` とその索引だけであること、既存のschema・全表の行・FKが一致すること、各CHECK（Id・時刻の両端と範囲外・版・更新日時・NULL）と主キー・FK（Restrict）、EF経由の既定（Id=1・210分）、再初期化で全体が不変であること。
- `tests/Sem.EventAdmin.Checks/BackupScheduleChecks.cs`（実HTTP経路・合成DB・FakeClock。設計書13章-5）：権限（未認証401・限定Cookie403・失効／停止／Stamp変更401・一般／担当管理者／降格後403）・入力400（時刻の範囲・形式の網羅）・行なし→版1→版2…・両端（00:00・23:59）・409 version（現在値なし）・冪等（同一再送・内容違い・別操作者の同じ操作番号）・並列（同じ `expectedVersion` の20並列で成功1件、同じ操作番号の並列）・監査（`BackupScheduleChanged`・`Detail` の前後・秘密なし）・変わる表の厳密確認（全テーブルの指紋）・Tx失敗で全巻き戻し（トリガー注入）・CSRF／Origin／本文上限・流量制限・ログへ入力値を出さない。
- `scripts/storage-source-checks.py`・`scripts/authentication-source-checks.py`：provenance・migration内容・登録点（`MapSemEventCreation` 経由だけ・`Program.cs` 不変）・Tx内の権限再確認・条件付きUPDATEと行数確認・書込み経路がこのサービスだけ。

## 未実施・次

- 自動実行（PR4。`BackupWorker` が60秒ごとにこの設定を読み直す。設計書4.4の判定・追いつき・「1日1件」）、作成部品（PR1）、保持（PR2）は別PR。この設定は現時点で実行時刻に影響しない。
- 画面（時刻の入力・次回の予定・本日分の表示）はPR6（利用者と置き場所を決めてから）。画面の注意文（案）：「利用の少ない時間帯を選んでください。日次ダイジェスト（08:00 JST）と重ねないことをおすすめします。」
- 実機（実DB・実volume・NAS）での確認はユーザー作業。
