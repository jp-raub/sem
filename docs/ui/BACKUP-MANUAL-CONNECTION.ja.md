# 手動バックアップAPIの接続

全体管理者と担当管理者（いずれかのイベントの担当）が、**任意の時点でバックアップを1件取る**API。設計は [日次バックアップ設計書](../runtime/DAILY-BACKUP-DESIGN.ja.md) 8章、PR 分けは同14章の **PR5**。**この接続はサーバーのみ**（画面・`wwwroot`・`Program.cs`・migrationは変更しない。画面は設計書8.5・14章のとおりPR6で、採用mockにバックアップの画面が無いため利用者と置き場所を決めてから）。作成・検証・`backup.lock`・状態ファイルは既存の `BackupRunner`（PR1）に任せ、**保持（PR2）・自動実行と `Program.cs` への登録（PR4）はここに含めない**。**実DB・実鍵・実volumeには触れていない**（合成データ・一時SQLite・一時ディレクトリの検査だけ）。

## 現時点の挙動（重要）

実行部（`IBackupManualExecutor`）を登録するのはPR4（`Program.cs` の起動経路。`SEM_BACKUP_DIRECTORY` が明示されたときだけ）なので、**この時点の製品では常に未構成＝ `disabled`**：`GET` は `state:"disabled"`、`POST` は 503 `disabled`。何も作らず、何も書かない（未構成を成功・待機に見せない）。PR4で `new BackupRunnerExecutor(runner)` を登録すれば、このAPIはそのまま動く。（PR4で登録済み：`SEM_BACKUP_DIRECTORY` が明示された実認証モードでは `AddSemBackup` が実行部を登録するので `disabled` ではなくなる。[PR4の記録](../runtime/DAILY-BACKUP-PR4.ja.md)）

## API

実認証モード（`MapSemEventCreation` 経由）だけに登録され、**demoには存在しない**。

| メソッド・経路 | 内容 |
|---|---|
| `GET /api/ui/admin/backup-runs` | `{state, cooldownRemainingSeconds, lastManual}`。`state` は `disabled`（未構成）／`idle`／`running`。`lastManual` は `null` または `{result, at, name, bytes, seconds}`（`at` はUNIX秒。`name` は成功時だけの手動の名前形式のディレクトリ名。再起動後はDBの記録から `result`・`at` だけを復元し、他は `null`） |
| `POST /api/ui/admin/backup-runs` | 本文 `{operationId}`（これだけ）→ 下表 |

設計書8.2の `/api/ui/admin/backups`（保持中の一覧・自動の予定を含む状態）は、保持（PR2）が入ってから足す。**経路名を `backup-runs` にしたのは仮決定**（この接続は「実行」と「その状態」だけを扱うため。一覧の接続時に `/backups` と合わせるか決める）。

| 応答 | 意味 | 本文 |
|---|---|---|
| 200 | 完了。**検証済み（`verified.json` まで付いた）ときだけ** | `{state:"completed", result:"ok", at, name, bytes, seconds}` |
| 202 | 実行中（完了を `BackupManualWait`〔暫定5秒〕待っても終わらない。実行は続く。`GET` で結果を取る） | `{state:"running"}` |
| 409 `busy` | 別の手動が実行中、または保存先を他が使用中（`backup.lock`）。**何も作らず・記録せず・クールダウンを消費しない** | `{error, code}` |
| 429 `cooldown` | 前回の手動から10分以内（実行者が複数いても共通） | `{error, code, retryAfterSeconds}` |
| 503 `disabled` | 保存先が未構成（実行部が未登録） | `{error, code}` |
| 503 `unavailable` | 保存先を使えない（存在しない・書けない・リンク等） | `{error, code, state:"failed", result, at}` |
| 500 | 失敗。段階の固定語（`space`／`copy`／`verify`／`mark`／`cancelled`／不明は `failed`）。**成功として返さない** | `{error, code, state:"failed", result, at}` |
| 400 | 入力不正（`body`／`operationId`。入力値は返さない） | `{error, code}` |
| 401／403／413／415／429 | 未認証・権限なし／限定セッション・本文上限・Content-Type・流量制限（既存の管理APIと同じ） | 固定文言 |

- **権限**：全体管理者、またはいずれかのイベントの担当管理者（`EventAdmins` に行がある利用者。毎回DBで確認）。未認証は401、限定セッション（登録用・復旧用・初期設定用のCookie）は403、**それ以外（一般・降格後で担当なし・担当を外された利用者）は状態取得・実行とも403**（利用者決定 QB2：担当管理者にも許可）。**バックアップの削除・更新のAPIは無い**（この経路は GET と POST だけ。検査で固定）。監査 `BackupManualRun` の `ActorId` に操作者IDを残す（メール・パス・名前は書かない）。権限は入力検査（400）より先に確認し、非管理者へ入力検査の結果を返さない。
- **境界**：実認証・共通のPOST境界（CSRF・Origin・`application/json`・本文512B上限）・`no-store`・クエリ文字列は400。流量制限は既存の流儀で、IP別（`sem-event-admin`／読取政策。状態の読取 GET だけは専用の `sem-backup-state`）＋ユーザー別（`BackupManualUserPermitLimit`＝30回/分〔暫定値〕。状態取得と実行は別の枠）。
- **応答に出るもの**：固定語・時刻・バイト数・所要秒・手動の名前形式に一致する名前だけ。**パス・例外本文・利用者ID・メール・操作番号は出さない**（実行部が返した段階語・名前が形式外なら固定語 `failed`／`null` に丸める）。

## 受付・同時実行・冪等

- **単一実行**：アプリ内で同時に走る手動は1件。実行中に別の操作番号が来れば409 `busy`。同じ操作者・同じ操作番号の再送は**同じ実行へ合流**する（二重に作らない）。保存先を他（自動実行など）が使用中なら `BackupRunner` が `backup.lock` で `busy` を返し、409 `busy` になる。
- **冪等**：結果の監査行（`Id` ＝ `bkm:`＋H(操作者｜operationId)）で照合する（migrationなし）。**完了済みの操作番号の再送は再実行せず、記録した結果を返す**（クールダウン中でも。記録から復元するので `result`・`at` だけで、`name` 等は `null`）。照合は操作者ごと（別の全体管理者の同じ操作番号は別の操作）。
- **クールダウン**：最後に実行した手動（メモリ上の受理時刻と、DBの `BackupManualRun` の最新時刻の遅いほう）から10分は実行しない。再起動をまたいで効く。**失敗した実行も対象**（容量・保存先の負荷を守るため。やり直しは10分後）。`busy` は何も作っていないので対象外。
- **要求から切り離した実行**：実行は要求の寿命に縛られず、**クライアントの切断では止まらない**。止まるのはアプリの停止（`ApplicationStopping`）だけで、そのときは `BackupRunner` が `cancelled` として残骸を残し成功とは数えない。アプリ再起動で実行中の手動は失われる（結果の記録は無く、残骸は `BackupRunner` の状態ファイルの件数に出る）。
- 受付の枠は例外・要求の取消でも必ず解放する（実行部が例外を投げても `failed` として完了する）。

## 監査

`BackupManualRun`、`EntityId` ＝ `backup`、`ActorId` ＝ 操作者、`At` ＝ 完了時刻。**`Detail` は結果の固定語だけ**（`ok`／`space`／`copy`／`verify`／`mark`／`cancelled`／`unavailable`／`failed`）。操作番号・利用者ID・メール・バックアップ名・パスは書かない。**バックアップのコピーより後に書く**ので、そのコピー自体には含まれない（次のバックアップに入る）。`busy`・`cooldown`・`disabled` の拒否は実行していないので書かない。イベント別の監査ログには混ざらない（`EntityId` がイベントではない）。

設計書8.6は `BackupRequested`／`BackupCompleted`／`BackupFailed` の3種を案としていたが、PR5では**結果の固定語1行（`BackupManualRun`）**にした（仮決定。受理時点の行を作らないので、冪等・クールダウンの根拠も完了時の1行に一本化できる）。

## 仮決定（変更したい場合は指摘してほしい）

1. 経路名 `backup-runs`（上記）。設計書の `backups` は一覧の接続時に統合するか決める。
2. 設計書8.2の「実行は `BackupWorker` が行う・受付列」は、`BackupWorker`（PR4）が未実装なので、**この接続の `BackupManualCoordinator`（シングルトン）が要求とは別のタスクで直接実行**する。完了を5秒待って終われば200／失敗応答、超えれば202。PR4の `BackupWorker` は同じ `BackupRunner` を使い、自動と手動の同時実行は `backup.lock` の `busy` が防ぐ（プロセス内の `SemaphoreSlim` は設計書3.2のとおり将来 `BackupRunner` 側へ寄せてもよい）。
3. 監査は1種（`BackupManualRun`）で完了時にだけ書く（上記）。
4. 失敗もクールダウンの対象。
5. `BackupManualUserPermitLimit`＝30回/分・`BackupManualWait`＝5秒（どちらも暫定値）。
6. 再起動後の `lastManual` はDBの記録（`result`・`at`）だけを復元する（`BackupRunner` の `backup-status.json` は読まない。PR2以降の一覧の接続で扱う）。

## 検査

`tests/Sem.EventAdmin.Checks/BackupManualChecks.cs`（実HTTP経路・合成DB・FakeClock。設計書13章-6・7・11）：

- 権限：未認証401・限定Cookie403・失効／停止／Stamp変更401・一般／降格後（担当なし）403、担当管理者は200（実行・状態取得・冷却共有・冪等・監査の操作者ID）、削除・更新のメソッドは404／405（入力検査の結果を返さない・実行しない・何も書かない）。
- 入力400：操作番号の形式・余分／欠落／重複／配列・JSONでない本文。拒否では実行も記録もしない。
- 成功：200 completed（手動の名前形式・実行1回・変わる表は `Audits` だけ・監査の `Detail` は `ok` だけ）。状態（idle・クールダウン600秒・最後の結果）。
- クールダウン：10分以内は429（別の管理者・別の操作番号でも）・599秒後も429（残り1秒）・10分後に実行可。
- 冪等：同じ操作番号の再送は再実行せず記録済みの結果・別の操作者の同じ操作番号は別の操作・古い操作番号の再送も最初の結果のまま。
- busy：実行器の `busy` は409で記録なし・クールダウン消費なし／実行中の別操作は409・同じ操作の再送は合流（202）／20並列（別々の操作番号）で実行1回・19件が409／同じ操作番号の10並列で実行1回。
- 失敗注入：`copy`・`verify`・`mark`・`space`・`cancelled` は500 failed、`unavailable` は503（成功にしない・監査は固定語・失敗もクールダウンの対象）。実行部の異常（例外・パスを含む段階語・矛盾した結果・形式外の名前）は固定語へ丸め、本文・パスを出さない。
- 202 running：完了前は何も記録せず、状態は `running`・最後の結果なし。完了後に idle・結果 ok。クライアントの切断で実行は止まらず、実行へ渡す取消はアプリの停止だけ。
- 未構成：`disabled`（状態・実行とも。権限と入力検査が先）。再起動後の復元：DBの記録からクールダウン・最後の結果・再送を復元。
- 境界：CSRF・Origin・クエリ・本文上限・Content-Type・method・`no-store`・流量制限（ユーザー別・IP別）。
- **実 `BackupRunner`**（一時ディレクトリの合成DB・合成鍵。`RefuseRoot=false`）：手動の名前形式で検証済みのコピー（`verified.json` の `kind=manual`・`migrations`・作成者なし）・`backup.lock` を他が保持すれば409 `busy`（コピーも記録も増えない・クールダウン未消費）・保存先が無ければ503 `unavailable`（パスを出さない）。
- 出力：全応答・監査・ログに例外本文・パス・メール・番兵が出ない。
- `scripts/authentication-source-checks.py`：登録点（`MapSemEventCreation` 経由だけ・`Program.cs` 不変）・権限は毎回DBで確認・`BackupManualRun` を書く経路がこのサービスだけ・`BackupRunner` を手動で呼ぶだけ・時刻は `TimeProvider` だけ・ログ／ファイル／例外本文なし。

## 未実施・次

- **手動バックアップの保持**：手動は自動の7件に含めず、**件数の上限なし・作成から180日で期限切れ**（`BackupRunner` が作成後に整理する。[保持の記録](../runtime/DAILY-BACKUP-MANUAL-RETENTION.ja.md)）。この API は何も足さずに保持が効く。手動を取り続けると180日分がたまるので、容量に注意する（同記録）。
- 実行部の登録と自動実行（PR4）、保持（PR2）、画面（PR6。置き場所を利用者と決めてから）は別PR。
- CI・実機（実DB・実volume・NAS）での確認は未実施（ローカルの検査だけ。実機はユーザー作業）。
