# 日次バックアップ PR8「配置・運用の手順書」

設計：[DAILY-BACKUP-DESIGN.ja.md](DAILY-BACKUP-DESIGN.ja.md)（5・9・10.4・11.3・14章のPR8行）。実装記録：[PR1（作成・検証）](DAILY-BACKUP-PR1.ja.md)・[PR2（保持）](DAILY-BACKUP-PR2.ja.md)・[PR4（自動実行）](DAILY-BACKUP-PR4.ja.md)・[PR7（復元 第1段階）](DAILY-BACKUP-PR7.ja.md)・[手動の保持180日](DAILY-BACKUP-MANUAL-RETENTION.ja.md)。既存の配置文書：[INIT-STORAGE-DEPLOY](../auth/INIT-STORAGE-DEPLOY.ja.md)・[MIGRATION-APPLY-DESIGN](MIGRATION-APPLY-DESIGN.ja.md)・[MIGRATION-AUTOMATION-DESIGN](MIGRATION-AUTOMATION-DESIGN.ja.md)・[CD-WAKE](../../deploy/CD-WAKE.ja.md)。

**この文書は手順の案（記述だけ）である。実行はユーザー作業**（実volume・実NAS・実DB・鍵に触れるため。AIは実行しない）。コード・mock・migration・workflow は変更しない。実DB・鍵・volume には触れておらず、秘密値・実メール・実パスは書かない（`<…>` は利用者が置き換える）。凡例：**【事実】**＝コード・既存文書で確認した内容、**【未確認】**＝既存文書でも未確定の事柄（推測で書かない）。

## 1. `/backup` マウントと `SEM_BACKUP_DIRECTORY`

### 1.1 設定

| 項目 | 内容 |
|---|---|
| 環境変数 | `SEM_BACKUP_DIRECTORY=/backup`（絶対パス。**未設定ならバックアップ機能は全体が無効**。demo で設定すると起動拒否）【事実：PR1・PR4】 |
| マウント | コンテナ内 `/backup` を、`/data` とは**別のマウント**として固定 compose へ足す（利用者作業）。sem-cd は `/data` のマウントがちょうど1つかだけを検査するので、コード上は追加を拒まない【事実：設計1.4-5】。**実機の固定 compose に足せるか・NAS の共有の選び方は【未確認】** |
| 置き場所の制約 | DB の親・鍵・`SEM_AUTH_BACKUP_DIRECTORY`（起動時保全先）の内外のどちらにも置けない。不正なら `SEM_PRODUCT_INVALID_CONFIGURATION` で起動拒否 |
| なぜ `/data` の外か | sem-cd の更新前 `data.tar` と更新時の空き容量見積もりに入らない。NAS の別共有・別ディスクに置けば障害の範囲も分けられる（選択は運用側）【事実：設計5.1】 |
| 起動時保全との関係 | `startup-*`・`pre-migrate-*`・sem-cd の `backup_root` とは名前空間も場所も別で、互いに読み書き・削除しない【事実：設計1.5】 |

設定値の実体は固定設定側（`deployment.private.json` などの root 管理）に置き、リポジトリ・チャット・PR・Notion には書かない（既存の方針どおり）。固定設定へ環境変数を渡す具体的な方法は INIT-STORAGE-DEPLOY の「要確認」と同じく**【未確認】**。

### 1.2 必要な権限

- `/backup` は**コンテナの `app` ユーザーが所有**し、ディレクトリ 0700・ファイル 0600 で使われる。グループ・その他が書ける保存先は使われない（`unavailable`）。**root 実行は拒否**される【事実：設計5.3・PR1】。
- `app` の UID は .NET イメージで通常 1654 だが、**実機のイメージと NAS 共有側の UID 対応は【未確認】**（bind mount ならホスト側の所有者・`lost+found` の有無も確認する）。
- 保存先のパス途中・直下がシンボリックリンクだと拒否される。
- 起動時に `/backup` が無い・書けなくても**アプリは起動する**（状態が `unavailable` になるだけ）。つまり**マウントの誤りで起動が止まらない代わりに、静かにバックアップが取れない**。導入直後に 2.1 で必ず確認する。

### 1.3 空き容量の見方

- 作成のたびに、`/backup` の空きが「**（DB＋鍵の大きさ）×2＋64MiB**」未満なら**何も作らず**失敗（`space`）として記録される【事実：PR1】。
- 常時たまる量の目安：**自動7件＋手動（件数上限なし・作成から180日で期限切れ）＋`pre-restore-*`（自動では消えない）**。1件の大きさは「DB＋鍵」。
- **手動は取り続けると180日分がたまる**。件数では減らず、手動を取った回にだけ期限切れが整理される（手動を取らない期間は期限切れが残る）。利用者は `/backup` の空きを時々確認し、不要になった手動コピーは**人が**整理する【事実：MANUAL-RETENTION 3・4】。バックアップの削除 API は無い。
- 見方の例（読み取りのみ。パスは利用者の環境のもの）：`/backup` のマウント元のファイルシステムの空き容量、`/backup` 直下の `auto-*`・`manual-*`・`pre-restore-*` の件数と合計サイズ。1件のサイズは `backup-status.json` の最後の結果の `bytes` が目安になる。
- 実DBの大きさ・所要時間は**【未確認】**（実機で `seconds`・`bytes` を見て見積もる）。
- **NAS 外への退避と暗号化はアプリの責任範囲外（運用側）**。バックアップには Data Protection 鍵（平文XML）と DB が**一緒に**入る。バックアップ全体を秘密として扱い、`/backup` の共有を他の利用者・サービスへ公開せず、NAS 外へ出すときは暗号化する【事実：設計5.4】。同じ NAS 上のバックアップは NAS・ディスクごとの喪失を防がない。

## 2. 稼働の確認方法

### 2.1 導入直後の確認

1. 実認証モードで起動し、`SEM_BACKUP_DIRECTORY` を設定したコンテナが起動できること（起動拒否 `SEM_PRODUCT_STARTUP_REJECTED` が出ていないこと）。
2. ワーカーは**起動から5分間は何もしない**（起動時保全と負荷を重ねないため）。5分後、当日の指定時刻を過ぎていて当日分が未作成なら、次の周期（最大約60秒後）に1件作られる【事実：PR4】。
3. `/backup` 直下に `auto-<JST日付>-<UTC時刻>-<GUID>` ができ、中に `database.sqlite`・`keys/`・`verified.json` があること。`verified.json` が**無いものは検証済みではない**。
4. `backup-status.json`（2.2）の `lastAuto` が成功を示すこと。

### 2.2 `backup-status.json`

`/backup/backup-status.json`（0600）に、固定語だけの状態が書かれる【事実：設計9章・PR1・PR2・PR4・PR7】。

| 項目 | 内容 |
|---|---|
| `lastAuto`／`lastManual` | 最後の自動・手動の結果（名前・時刻・stage の固定語・バイト数・所要秒） |
| `consecutiveFailures` | 連続失敗回数（成功で 0 に戻る） |
| `remnants` | 未検証の残骸の件数（3 件以上で `failed-attempts-limit`、3章） |
| `retention` | 保持の結果：`kind`・`result`（`ok`／`clock-rewind`／`delete-failed`／`scan-failed`）・削除数・失敗数・触れなかった数 |
| `lastRestore` | 復元の結果：`result`（`ok`／`partial`／`rolled-back`／`rollback-failed`／`refused`／`failed`）・復元元と退避の名前・段階。バックアップの更新でも消えない |

管理画面（イベント詳細の運営タブ「バックアップ」。[BACKUP-SCREEN-CONNECTION](../ui/BACKUP-SCREEN-CONNECTION.ja.md)）で、実行時刻の設定・手動実行・保管一覧・自動バックアップの最終結果を確認できる。ただし画面で分かるのは段階の固定語までで、原因の詳細はこの状態ファイルと標準エラーで見る（通知は作らない。確定事項）。`/health/ready` にはバックアップの結果を反映しない。

### 2.3 標準エラーの固定語

失敗時だけ標準エラーへ1行出る（成功は書かない。製品モードはログ出力先を消しているため、画面が使えない障害時に `docker logs` 相当で追える唯一の手がかり）。コンテナのログの見方の具体的なコマンドは**【未確認】**（sem-cd が管理するコンテナの扱いは既存文書でも未確定）。

| 行 | 意味 |
|---|---|
| `SEM_BACKUP_FAILED kind=auto\|manual stage=<固定語>` | 作成の失敗。stage は `unavailable`・`space`・`copy`・`verify`・`mark`・`failed-attempts-limit` など。パス・例外本文・鍵XML・メールは出ない |
| `SEM_BACKUP_RETENTION_FAILED kind=auto\|manual stage=delete\|scan` | 作成は成功したが整理（削除・走査）に失敗。作成の成功は取り消されない |

実行主体が固定語1行しか出さないので、原因の詳細はここには出ない。`stage` から 3章の表で見当をつける。

### 2.4 実行時刻（`BackupSchedules`・既定 03:30 JST）

- 管理者が指定できる時刻の保存先は DB の `BackupSchedules`（唯一の行、`TimeOfDayMinutesJst`）【事実：PR3 の API。実装記録は [BACKUP-SCHEDULE-CONNECTION](../ui/BACKUP-SCHEDULE-CONNECTION.ja.md)】。**行が無い・読めない・範囲外のときの既定は 03:30 JST**。JST はコードで固定でコンテナの TZ に依存しない。
- ワーカーは**毎周期（60秒）DB から読み直す**ので、再起動は不要。その JST 日付の検証済み自動コピーが無く、現在が指定時刻以降なら1件作る（**1 JST 日に1件**。手動は数えない。過去の日へは遡らない）。
- 時刻は管理画面の「バックアップ」タブで設定する（[BACKUP-SCHEDULE-CONNECTION](../ui/BACKUP-SCHEDULE-CONNECTION.ja.md)）。設定 API は全体管理者だけ。**復元すると時刻設定もバックアップ時点の値に戻る**。

## 3. 失敗時の見方

| 見るもの | 意味と対応 |
|---|---|
| `stage=unavailable` | `/backup` が無い・書けない・他者が書ける・リンク・root 実行。1.2 を確認 |
| `stage=space` | 空き容量不足。1.3。**手動の期限切れを待たず、人が不要なコピーを整理する** |
| `stage=copy`／`verify`／`mark` | コピー・検証・印付けの失敗。**失敗したコピーは消されず残骸になる**（`verified.json` が無い）。原因の詳細は出力されない |
| `busy` | 別の作成・復元が実行中、または `backup.lock` を他が保持。**失敗には数えない**。自動は次の周期（60秒後）に判定し直す |
| 連続失敗 | 同じ日の再試行は**30分あける**。1日に最大約3件の残骸で止まる |
| `failed-attempts-limit` | **残骸（未検証のコピー）が種類を問わず3件以上**あると、自動・手動とも**新しい作成をしない**。自動は翌 JST 日の0時まで再実行しない。**人が確認して消すまで続く** |

### 3.1 残骸3件で止まったとき（人の作業）

1. `/backup` 直下の `auto-*`・`manual-*`・`pre-restore-*` のうち `verified.json` が無いディレクトリが残骸。`--host-operator restore-backup --list` の出力の `unverified=<件数>` でも数が分かる（読み取りのみ・稼働中でも実行できる【事実：PR7 2.1】。実行の形は 5章の手順 4 と同じ）。
2. 原因を `backup-status.json` の `lastAuto`／`lastManual` の stage と標準エラーで見極める（空き容量・権限・保存先の不調が多い想定。**実際の原因分布は【未確認】**）。
3. 原因を直したうえで、残骸を**人が**削除する（アプリは残骸を自動で消さない。検証済みのコピー・`startup-*`・人のファイルは消さない）。残骸が3件未満になれば、**自動は翌日の指定時刻以降**に再開し、手動は直ちに取れる。
4. 残骸の削除はファイルシステム上の操作で、実環境のため利用者作業。**どのコマンドで消すかは環境依存でここには書かない**。
5. 手動 API では、現状 `failed-attempts-limit` が固定語 `failed`（500）に丸められる（PR4 仮決定3。画面接続後も同じ。保管一覧の最終結果（`BackupListService`）では `failed-attempts-limit` のまま見える）。

## 4. 保持の規則（確認用）

- 自動：検証済みの新しい**7件**を残し、8件目以降を消す（日数は使わない。長く止まっても最後の7件は残る）。
- 手動：自動とは**別枠**。件数の上限なし、**作成から180日を超えたものだけ**期限切れ。最新の検証済み1件は期限後も残す。
- `pre-restore-*`（復元前の退避）：枠に入れず**自動では消さない**。**3件以上で復元を拒否**（`pre-restore-limit`）するので、人が整理する。
- 整理は今回のバックアップが検証済みになった後だけ。作成に失敗した回は何も消さない。形式外の名前・リンク・通常ファイル・人が置いたファイルには触れない。

## 5. 復元の手順書（第1段階：運用者がコマンドで戻す）

**Web UI からの復元（第2段階）は未実装**。現状は運用者がホストでコンテナを操作して行う。**実行はユーザー作業**で、以下は手順の案。具体的なコンテナ操作が既存文書で未確定の箇所は**【未確認】**と明記し、推測で書かない。

### 5.1 前提

- コマンドは `SEM_BACKUP_DIRECTORY` が設定された実認証配置でだけ動く。demo は `demo`、未設定は `backup-not-configured` で拒否。
- **root 実行は `root-not-allowed`**。`app` と同じ UID で実行する（`--user app`）。
- 復元は**アプリが止まっている間だけ**できる。アプリは `sem.runtime.lock` を持ち続けるので、稼働中の `--confirm` は `storage-not-ready` で拒否され何も変わらない。`--list`・`--check` は稼働中でも実行できる（何も書き換えない）。
- 戻せるのは**今のイメージと migration が完全一致**するバックアップだけ（`migration-mismatch` で拒否）。古い版のバックアップを今のイメージで開く手段（migration の適用）は未実装。6.2 を参照。
- 復元前に、**今の DB＋鍵の検証済みコピー `pre-restore-*`** が自動で作られる。作れなければ復元しない。

### 5.2 手順

1. **事前確認（読み取りのみ）**：`sudo sem-cd status` で更新が進行中・失敗で止まっていないことを見る。
2. **自動更新を一時停止する**：`sudo sem-cd pause`。出力の `paused=true` を確認する（更新タイマーが復元の最中にアプリを止めたり起動したりするのを防ぐ）。
3. **アプリのコンテナを停止する**：**【未確認】** sem-cd が管理するコンテナの停止方法は既存文書でも未確定。**開発用の `compose.yaml` で停止・起動しない**（別設定のコンテナを作ってしまうため。INIT-STORAGE-DEPLOY の注意）。停止後に `sudo sem-cd status` で `observed_running=false` を確認できる【事実：updater.py の status 出力】。
4. **一覧と検査**：稼働中と同じイメージ digest・同じ volume・`app` ユーザーの単発コンテナで実行する。形は INIT-STORAGE-DEPLOY の手順4と同型で、`/backup` のマウントと必要な環境変数（`SEM_APPLICATION_MODE`・`SEM_AUTH_*`・`SEM_BACKUP_DIRECTORY`）を足す。**この形そのものの実機での確認は【未確認】**（案）。
   ```
   docker run --rm --user app -v <dataのvolume>:/data -v <backupの保存先>:/backup --env-file <一時の環境ファイル> <稼働中と同じdigest> --host-operator restore-backup --list
   docker run --rm … --host-operator restore-backup --check <名前>
   ```
   環境ファイルは実行後に必ず消す（秘密を含めない設定だけにする）。`--list` は保持中の検証済みコピーを新しい順に出す（`migrations=match` が今のイメージで戻せるもの）。`--check` は `result=restorable` になること。拒否の語（`not-verified`・`checksum-mismatch`・`migration-mismatch` など）は [PR7 の記録](DAILY-BACKUP-PR7.ja.md) 2.2 の表に従う。
5. **復元**：同じ形で `--confirm <名前>` を実行する。成功は `result=restored name=<名前> preRestore=<名前> sessions=revoked deliveries=suppressed` と、`NOTICE`（戻ってしまう可能性のある事項）。終了コードは 0＝成功、1＝拒否・失敗、2＝確定後の後片付けだけ未完（`cleanup=incomplete work=<作業領域の名前>` を人が確認して消す）。
6. **失敗時**：確定前の失敗は自動で巻き戻される（`rollback=complete`）。巻き戻せなかった場合は `rollback=incomplete` と**退避の名前と作業領域の名前だけ**が出て、何も消されない。**人の判断を待つ**（次の `--confirm` は `staging-present` で拒否される）。`pre-restore-*` から取り消しの復元もできる。
7. **起動する**：**【未確認】** コンテナの起動方法（sem-cd の固定設定を使う。開発用 compose は使わない）。起動時に起動時保全（`startup-*`）が1件増える。
8. **確認**：`/health/ready` と起動ログに `SEM_PRODUCT_STARTUP_REJECTED` が出ないこと。管理者が再ログインできること。`backup-status.json` の `lastRestore.result` が `ok`。復元後の確認事項（5.3）を確かめる。
9. **自動更新を再開する**：`sudo sem-cd resume`。`blocked=false`・`observed_running=true` を確認する。`resume` は失敗・中断で止まった更新の blocked を解かない（6.1）。

### 5.3 復元後に必ず確認すること

復元は DB をバックアップ時点へ戻すため、次が起こる【事実：PR7 2.3】。

- **全利用者のログインが無効**になる（`SecurityStamp` を更新）。パスキーは残るので、各自が再ログインすればよい。
- バックアップ以降の**失効・権限の剥奪・パスキーの削除・招待コードの失効が戻っている可能性**がある（`NOTICE` の `reverted=…`）。権限・招待コードを復元後に見直す。
- **時刻設定（`BackupSchedules`）もバックアップ時点の値に戻る**。
- **鍵は丸ごとバックアップ時点のものになる**（以降に増えた鍵は外れ、退避の `pre-restore-*` に残る）。
- **未送信・送信中の通知（業務通知メール・日次ダイジェスト・イベントPush・任意通知Push）は送られない**（`Cancelled`／`Suppressed`）。必要な連絡は復元後に**手動で**行う。トークン付きの本人確認メールなど対象外の表がある（網羅は未確認）。
- バックアップ以降の変更（イベント・回答など）は**失われる**。

### 5.4 検証のために全部リセットする（`scripts/ops/reset-data.sh`）

公開版のデータ（アカウント・イベント・設定・履歴・鍵・`/backup` の中身）を空にし、初回設定の画面からやり直す。**実行はユーザー作業**。引数なしは確認だけで、変更は `--reset`（退避してから空にする）・`--finish`（初回設定の続きを待ち、更新役を再開する）・`--restore`（リセット前へ戻す）・`--purge`（退避を完全に消す）を1つずつ付けて行う。

- 退避先は更新役の `backup_root` の `reset-<UTC時刻>`。DB・鍵・設定ファイル・Push用の秘密鍵を含む。自動では消えない。
- Push用の鍵は新しく作り直し、設定ファイルの公開鍵も書き換える（所有者・権限はそのまま）。
- 設定ファイルからは、あとから足した `SEM_SHEET_IMPORT`・`SEM_EVENT_ROLLBACK`・`SEM_EVENT_ROLLBACK_EVENTS`・`SEM_MAIL_*` だけを外す。シートの取り込みをまた使うときは `sheet-import-switch.sh --enable` を実行する。
- 更新役の更新前バックアップと、運用スクリプトが残した設定の控え（更新役の状態の場所の `*-backup`）は、退避へ移す。
- 残すもの：起動と自動更新に要る設定（公開URL・保存先・信頼プロキシ・Pushの連絡先・マウント・更新役の設定とプログラム）。
- メールの送信設定もDBにあるため消える。初回設定でSMTPの接続情報を入れ直す。以前のパスキーとプッシュの登録は使えなくなる。
- 更新役は、初回設定が終わるまで一時停止のままにする（途中の更新で初回設定が中断しないように）。

## 6. 復元の権限・監査

- 第1段階のコマンドは、**アプリの停止と DB・鍵の volume を操作できる運用者**（ホストで Docker を操作できる人）が行う。新しい権限は要らない。
- 設計上、**復元は全体管理者のみ**（担当管理者・一般は不可）。Web UI の復元（第2段階）では全体管理者の毎回のパスキー再認証（UV 必須）を求める設計だが、**未実装**。第1段階のコマンドには利用者としての認可はなく、ホストの操作権限が境界になる。
- **監査 `BackupRestored`**：復元で入れ替わる DB の作業コピーに追記してから入れ替えるので、復元後の DB に残る（`ActorId`＝`host-operator`、`EntityId`＝復元元の名前、`Detail`＝`source=<名前> pre=<退避の名前>`）。加えて DB の外の `backup-status.json` の `lastRestore` に固定語で残る（DB を戻すと DB 内の記録も戻るため）。
- **復元後に、バックアップ時点で未送信だった通知は送らない**（Q4 の確定）。
- 手動バックアップは全体管理者と担当管理者が取れる（削除は不可。監査 `BackupManualRun`）。バックアップの削除 API は無い。

## 7. sem-cd の更新失敗との関係・migration を含む更新の注意

### 7.1 sem-cd の更新失敗

sem-cd は更新時にアプリを**停止**し、`/data` 全体の tar（`data.tar`）・旧イメージ・設定を `backup_root` へ保全してから新イメージを起動する【事実：updater.py】。このバックアップは**日次バックアップとは別物で、互いに消さない**。更新が成功して稼働を確認できたあと（`ready`。migration保留からの自動再開も含む）に、`backup_root` 直下の `<UTC>Z-<commit12>` だけを**新しい10件**残して消す（2026-12-24 りょうすけさんの回答。`auto-*`・`manual-*`・`pre-migrate-*`・ほかの名前・ファイル・シンボリックリンクには触れない。失敗した更新・保留中の更新では消さない。消す処理が失敗しても更新の結果は変わらない）。この整理は、更新役（sem-cd）の入れ替え後から効く【事実：`updater.py` の `prune_backups`。実機は未確認】。

| 状態（`sem-cd status` の `phase`） | 意味と、バックアップとの関係 |
|---|---|
| `failed-before-start` | 新イメージの起動前に失敗。旧コンテナの再開を試みる。`blocked=true`。**自動ダウングレードはしない** |
| `failed-after-start` | 新イメージを起動した後（ヘルス失敗を含む）の失敗。失敗したコンテナを止めて `blocked=true`。**旧イメージへ自動で戻さない**（新プロセスが DB を触った可能性があるため） |
| `migrating` | 新イメージが `/health/ready` で `migration-applying` を返している間（起動時の migration 適用中）。**失敗扱いにしない**。ヘルス待ちを最大30分（QMIG5）まで延長する。`blocked=true` のまま。30分を超えると `failed-after-start` |
| `migration-held` | 新イメージが `migration-held`（適用が保留）か `migration-failed`（適用に失敗。原DBは不変）を返した。`blocked=true`。新イメージは**止めず**、旧イメージへも戻さない。候補が稼働中で ready になるまで続き、なれば sem-cd が自動で解く（7.3） |
| `setup-pending` | 新イメージが `/health/ready` で 503 `setup-pending`／`setup-applying`（初回設定のWeb化の初期化待ち）を返した。**失敗ではない**（QSETUP8）。`blocked=true`。新イメージは**止めず**、旧イメージへも戻さない。人が初回設定を終えるまで続く（7.4） |
| `interrupted` | 更新の途中で止まった（`migrating` の最中の中断を含む）。**自動で再実行しない**。`blocked=true` |
| `manual-required` | 手動確認が要る更新。`paused=true`。アプリは変わらない |
| `blocked=true` | 人が確認するまで更新を進めない。`sem-cd resume` では解けない。`paused` にして局所確認・復旧のうえ `sem-cd acknowledge-failure` で解く（例外は `migration-held` の自動再開だけ。7.3） |

- `failed-after-start`・`interrupted` の後にデータを戻すかどうかは**人の判断**。使える手段は、(a) sem-cd の更新前バックアップ（`data.tar`。復元手順は**【未確認】**）と、(b) 日次バックアップ（5章。**今のイメージと migration が一致するものだけ**）。旧イメージへ戻す運用（巻き戻し）は既存文書でも**未決**。
- `sem-cd pause` 中は更新が進まない。復元の前後は 5.2 のとおり `pause`→作業→`resume` を守る。`resume` は blocked を解かないので、失敗で止まっているときは先に原因を解消して `acknowledge-failure` が要る。
- sem-cd が `/backup` を見ることはなく、`/backup` の容量・状態は更新の判定に影響しない。

### 7.2 新しい migration を含む更新が既存 DB で失敗しうる現状

- **既存 DB へ migration を適用する手段は運用者コマンド `--host-operator apply-migrations --check｜--confirm`**（[MIGRATION-AUTOMATION-DESIGN](MIGRATION-AUTOMATION-DESIGN.ja.md) 8.1。処理は適用コア〔[MIGRATION-APPLY-CORE](MIGRATION-APPLY-CORE.ja.md)〕）。**起動時の自動適用（③）と保留時のWeb実行（⑤）は未実装**なので、新しい migration を含むイメージを稼働中の DB にそのまま当てると、今も**起動が `SEM_PRODUCT_STORAGE_NOT_READY` で拒否**される（起動時保全のコピーを作った**後**で、未検証コピーが `startup-*` に積まれる。**`failed-after-start` で止まりうる**）。
- **運用は「保留時（migration を含む更新）は `apply-migrations`」**（QMIG11。従来の「開発完了宣言まで、migration が変わったら DB を作り直す」を置き換える。③の実装後は分類台帳で `auto` のものだけ起動時に自動適用）。手順は設計 8.1：`sem-cd pause`→アプリ停止→新しいイメージで `--check`（`next=confirm`）→`--confirm`（適用前バックアップ `pre-migrate-*` が `/backup` に作られる）→新しいイメージで起動→`resume`。`SEM_BACKUP_DIRECTORY` が未設定の配置では適用しない（`backup-not-configured`）。DB の作り直し（`init-storage`、[INIT-STORAGE-DEPLOY](../auth/INIT-STORAGE-DEPLOY.ja.md)）は空の配置だけの手段として残る。
- **migration が変わると、変わる前の日次バックアップは今のイメージでは戻せない**（`migration-mismatch`）。戻すときは**当時のイメージ**で復元する（`--list` の `migrations=mismatch` がそれを示す）。適用前バックアップ `pre-migrate-*` も旧イメージで `restore-backup --confirm` して戻す（`pre-migrate-*` を認識する版を先に配置しておく。MIGRATION-APPLY-CORE 3章）。
- `pre-migrate-*` は、適用に成功した後にだけ、今回分を含む新しい3件を残して自動削除される（失敗した適用の分は次に成功するまでたまる）。4回以上前の適用直前には戻せない。残したいものは `pre-migrate-` 以外の名前で別の場所へ移す。削除できなくても適用は成功のままで、`SEM_BACKUP_RETENTION_FAILED kind=pre-migrate` がログに出る。削除が途中で失敗して残った未検証の残骸には以後触れないので、人が確認して消す。
- `apply-migrations` の実機での実行（コンテナの停止・起動、所要時間）は**未実施**（8章の15）。

### 7.3 sem-cd 側の運用（保留・適用中・復旧）【③の実装後に有効】

sem-cd（`updater.py`）は `/health/ready` の503の本文の `status`（固定語だけ。他の値は読まない・記録しない）を次のとおり扱う（設計 3.4。QMIG5・QMIG6。失敗の扱いと自動再開は [MIGRATION-UPDATE-FLOW-REDESIGN](MIGRATION-UPDATE-FLOW-REDESIGN.ja.md) 5章）。**③（起動統合）が未配置の間は、このステータス語がまだ返らない**ので、新しい migration を含む更新は 7.2 のとおり `failed-after-start` になりうる。`migration-failed` の扱いと自動再開は、`/opt/sem-cd` の `updater.py` を差し替えた後に有効になる（下の手順）。

| 新イメージの `/health/ready` | `sem-cd status` の `phase` | 見え方・人の作業 |
|---|---|---|
| 200 | `ready` | 通常どおり（`blocked=false`） |
| 503 `migration-applying` | `migrating`（`blocked=true`、message「Database migration in progress…」） | 待つ。30分（QMIG5）を超えたら `failed-after-start`（7.1）。適用中は `sem-cd` がコンテナを止めない |
| 503 `migration-held` | `migration-held`（`blocked=true`、message「Migration held; apply via the maintenance screen (log code) or apply-migrations; sem-cd resumes automatically when ready」） | 失敗ではない。下の復旧手順 |
| 503 `migration-failed` | `migration-held`（`blocked=true`、message「Migration failed without changing the database; retry via the maintenance screen or apply-migrations; sem-cd resumes automatically when ready」） | 失敗からの待ち。原DBは不変で公開は503のまま、コンテナは**動いたまま**。下の復旧手順で再試行する |
| 503 `migration-refused` | `failed-after-start` | 7.1 と同じ（失敗コンテナを止め、人が確認） |
| 503 `setup-pending`／`setup-applying` | `setup-pending`（`blocked=true`、message「Initial setup pending; complete it in the browser or with init-storage, then acknowledge-failure」） | 失敗ではない。7.4 |
| 503 `setup-failed` | `failed-after-start` | 初期化待ちホストが作成に失敗して停止した状態。失敗として扱い、コンテナを止めて人が確認（7.4） |

`sudo sem-cd status` は上の `phase`・`blocked`・`message`・`candidate_commit`・`candidate_image` を表示する（`observed_running` は新イメージが動いていれば `true`。保留中も `true`）。

**保留（`migration-held`。失敗からの待ちを含む）からの復旧**（QMIG6 は、次の条件の範囲で自動再開に改めた）：

1. 適用する。(a) 保留画面を開き、`docker logs` の `SEM_MAINTENANCE_CODE` 行のコードを入れて実行する（管理者のログイン済み Cookie でもよい。[MIGRATION-WEB-CONNECTION](MIGRATION-WEB-CONNECTION.ja.md)）か、(b) 運用者が `apply-migrations --check`→`--confirm`（7.2、設計 8.1）。適用前バックアップ `pre-migrate-*` が `/backup` に作られる。コードで実行できない理由（中断・台帳の不一致など）が画面に出た場合は (b)。
2. `/health/ready` が 200 になれば、次の `tick`（前回の実行が終わってから約5分後）で sem-cd が自動で `blocked` を解き、`phase=ready`・`current_commit`／`current_image`＝候補になる（message「Migration completed; update resumed automatically」）。同じ版は配置し直さない。
3. 自動で解くのは、`blocked=true`・`phase=migration-held`・`paused=false` で、稼働中コンテナのイメージが `candidate_image` と一致し、`/health/ready` が 200 のときだけ。解けない場合（`setup-pending`・`failed-after-start`・`interrupted` など、または別のイメージで起動し直した場合）は人が `sudo sem-cd pause` → 原因の確認・復旧 → `sudo sem-cd acknowledge-failure`（`paused` のときだけ受け付ける）で `blocked` を解く。`resume` だけでは `blocked` は解けない。
   - **`acknowledge-failure` の後に `resume` すると、同じ候補をもう一度配置する**。`acknowledge-failure` は `current_commit`／`current_image` を書かないので、次の `tick` は未配置の候補とみなし、コンテナの停止→`/data` の保全→配置をやり直す。
   - 同じ版を配置し直したくないときは、**main が修正版へ進むまで sem-cd を `pause` のままにする**（`resume` しない）。
4. `cd-observe`（公開後照合）は保留中は `/health/ready` が200でないため失敗する。これは「準備できていない」を正しく示すので変えない。

**前提：migration を含む最初の更新より前に、下の `updater.py` の差し替えを済ませる。** 古い `updater.py` は `migration-failed` でコンテナを止め、自動では再開せず、`acknowledge-failure` の後は同じ候補を配置し直す。

**保留中の注意**：

- 試行の回数は適用が成功するまで戻らない。失敗を重ねた後は、修正したイメージでも CLI だけになる。
- 保留画面の Cookie を失うと、無操作15分が過ぎるまで新しいコードは出せない（コンテナの再起動でもよい）。
- コンテナが止まっている間、`sem-cd` は再開しない。

**作業領域が残ったとき（`staging-present`）**：後の適用が成功すれば、以前の失敗の作業領域は自動で消える。次のものは残る（`SEM_MIGRATION_LEFTOVER kept=<n>`、`apply-migrations --check` の `staging=<件数>`）：中断の戻しで退けたDB（`interrupted-database.sqlite*`）や退避したDB（`old/` の中）があるもの、リンクや想定外の中身があるもの、削除に失敗したもの。残っていると次の更新は `staging-present` で保留になる（コードでは実行できず、管理者の Cookie か CLI の `--confirm` で越える）。人が次の順で片付ける。

1. `data/migration-status.json` の `state` が `applied` で、`/health/ready` が 200、ログインと内容に問題がないことを確かめる。`rollback-failed` の場合は `old/` が唯一の原DBのことがあるので、この手順では扱わない（[MIGRATION-APPLY-CORE](MIGRATION-APPLY-CORE.ja.md) 4章）。
2. `sudo sem-cd pause` → アプリのコンテナを停止する。
3. data の volume の `.sem-migrate-<32桁の16進>` を、volume の外の運用者だけが読める場所へ移す（DB と利用者情報を含む）。volume の操作方法は【未確認】。
4. アプリを起動し、`/health/ready` が 200 なら `sudo sem-cd resume`。移したものは、不要と確認してから消す。

**`/opt/sem-cd` の差し替え**（利用者の作業。NAS の `/opt/sem-cd` は自動では入れ替わらない。`install.sh` は**再実行しない**）。内容を確認した固定の版を取得したディレクトリで：

```sh
sudo sem-cd status   # 差し替え前の paused の値を控える
sudo sem-cd pause
sudo install -o root -g root -m 0644 scripts/cd/updater.py /opt/sem-cd/updater.py
sudo sem-cd status   # 読めることを確認
sudo sem-cd resume   # 差し替え前が paused=false だった場合だけ実行する
```

差し替え前から `paused=true` だった場合は `resume` しない（止めた理由が残っている）。

**旧イメージへ戻す必要が出たとき（QMIG3）**：適用前バックアップ `pre-migrate-*` を旧イメージで `restore-backup --confirm` して戻す。ただし**旧イメージの復元コマンドは `pre-migrate-*` の名前を知らない版がある**（`auto`／`manual`／`pre-restore` だけ）。`pre-migrate-*` を認識する版を、**migration を含まない更新として先に配置しておく**こと。配置していない場合は `pre-migrate-*` を旧イメージで復元できない。

- 実機（実際の sem-cd の更新・コンテナの停止・起動・30分待ち・保留表示・`/opt/sem-cd` の差し替え・**自動再開**）での確認は**未実施**（8章の15）。ここまでの検査は合成（`scripts/cd/updater_checks.py`。実 Docker の `docker_updater_checks.py` は CI だけ）。

### 7.4 初回設定のWeb化（初期化待ち）との関係

空の配置（DB・鍵なし）で起動した新イメージは、初期化待ちホストとして 503 `setup-pending`（作成中は `setup-applying`）を返し続ける（[FIRST-SETUP-WEB-DESIGN](../auth/FIRST-SETUP-WEB-DESIGN.ja.md) 3.2）。これは人がブラウザーで入力する待ちなので、sem-cd は `migration-held` と同じく**失敗にせず、止めず、戻さない**。`migration-held` と違い、**自動では解かない**（QSETUP8）。`/health/ready` の固定語 `status` だけを読み、他の値は記録しない。

1. `sudo sem-cd status` が `phase=setup-pending`・`blocked=true`・`observed_running=true` を示す間に、運用者が [INIT-STORAGE-DEPLOY](../auth/INIT-STORAGE-DEPLOY.ja.md) の「Web経路」で初回設定を完了する。
2. `/health/ready` が 200 になったことを確認し、`sudo sem-cd pause` → `sudo sem-cd acknowledge-failure` → `sudo sem-cd resume`（`setup-pending` は自動再開の対象外。`resume` だけでは `blocked` は解けない）。`acknowledge-failure` は `current_*` を書かないので、`resume` の次の `tick` は同じ候補をもう一度配置する（7.3 の手順3）。
3. `setup-failed`（作成に失敗して停止）は失敗として `failed-after-start` になり、失敗コンテナは止まる。原因は起動ログの `SEM_SETUP_STORAGE`／`SEM_SETUP_ADMIN` の行で確認し、CLI（`init-storage`・`setup-privileged`）で復旧する。
4. 実機（実際の sem-cd の更新で初期化待ちを経て完了後に `observed_running=true` になること）の確認は**未実施**。ここまでの検査は合成（`scripts/cd/updater_checks.py`）だけ。

## 8. 実機で人が確認すべき項目（**すべて未実施**）

実装・テスト・CI は**一時ディレクトリの合成DB・合成鍵と偽の時計**で行った。次は**すべて未実施**で、利用者作業である（実機の確認を CI や合成の結果で代替しない）。

| # | 項目 | 状態 |
|---|---|---|
| 1 | 固定 compose に `/backup` マウントを足せること。sem-cd の検査（`/data` のマウントがちょうど1つ）に通ること | 未実施 |
| 2 | NAS 共有の選び方、`app` の UID（通常 1654）との対応、権限 0700／0600、他者書込み不可、`lost+found` の有無 | 未実施 |
| 3 | `SEM_BACKUP_DIRECTORY` を固定設定へ渡す方法。マウント誤りで静かに `unavailable` になっていないこと | 未実施 |
| 4 | 実際に 03:30 JST に1件作られ、`verified.json`・`backup-status.json` が正しいこと。実時間の60秒周期・起動後5分の挙動 | 未実施 |
| 5 | 実DB の journal mode（WAL か否か）、大きさ、所要時間（`seconds`）、バックアップ中の書込みへの影響 | 未実施 |
| 6 | イメージ内の SQLite の版（ローカルの NuGet では 3.53.3。イメージは未確認） | 未実施 |
| 7 | 空き容量の見積もりどおりか。手動を取り続けたときの容量の増え方（180日分） | 未実施 |
| 8 | 失敗の気づき方：標準エラーの `SEM_BACKUP_FAILED` を実機でどう見るか（コンテナのログの見方は【未確認】） | 未実施 |
| 9 | 残骸3件で `failed-attempts-limit` になったときの確認・削除の手順 | 未実施 |
| 10 | **restore drill（設計11.3）**：実機の `/backup` から1件を選び、**本番の DB には触れず**、隔離した別ディレクトリの一時コンテナで `--list`／`--check`、可能なら隔離した配置への `--confirm` と起動・ログインまで。**`--list`・`--check`・`--confirm` までは `scripts/ops/restore-drill.sh`（引数なし。稼働中のコンテナから image と /backup のホスト側パスを読み取りだけで自動取得する。`curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/restore-drill.sh | bash`）で1回の実行にできる**（公開版の `/data` は mount せず、選んだ1件を一時ディレクトリへ読み取りだけでコピーして、空の合成配置へ復元し、最後に作業領域を消す。コンテナ内の実行は未確認で、シェルの流れだけを偽の docker で確かめた） | 未実施 |
| 11 | 5.2 の停止・起動・`sem-cd pause`／`resume` の実際のコマンドと所要時間。`pause` 中に更新が進まないこと | 未実施 |
| 12 | 復元後の確認：全員の再ログイン、権限・招待コードの見直し、`lastRestore.result=ok`、時刻設定が戻ること | 未実施 |
| 13 | 復元失敗時の `rollback=incomplete`／`staging-present` の人の確認手順 | 未実施 |
| 14 | sem-cd の更新失敗（`failed-after-start`）後にデータを戻す手順（`data.tar` と日次バックアップの使い分け）。旧イメージへ戻す運用 | 未実施 |
| 15 | sem-cd の `migrating`／`migration-held` の表示・復旧手順・自動再開と `/opt/sem-cd` の差し替え（7.3）・migration を含む更新が既存 DB で拒否されるときの挙動（`SEM_PRODUCT_STORAGE_NOT_READY`）と `apply-migrations --check`／`--confirm` の手順（MIGRATION-AUTOMATION-DESIGN 8.1）・旧イメージでの `pre-migrate-*` の復元 | 未実施 |
| 16 | NAS 外への退避と暗号化の運用（アプリの責任外）。バックアップ全体を秘密として扱えていること | 未実施 |

頻度の提案（設計11.3）：**導入直後に1回**、その後**月1回**（少なくとも3か月に1回）、**migration を含む更新の後**・**復元手順やバックアップ先を変えた後**に臨時で1回。実施日・使ったバックアップ名・結果（固定語）を台帳に記録する。「合成で実施／実機で未実施」を混ぜない。

## 9. 未実施の区別

- この文書は**手順の記述だけ**。コード・mock・migration・workflow は変更していない。**実DB・実鍵・実volume・実NAS には触れていない**。
- 実施したのは docs の静的検査（相対リンクの存在確認と `scripts/` の静的検査）だけ。CI（必須6ジョブ）・実機・実NAS/volume・実バックアップの復元・人の受入は**未実施**。
- 未確定のまま残した事項：コンテナの停止・起動・ログの具体的な方法、固定設定へ環境変数を渡す方法、固定 compose への `/backup` 追加、sem-cd の更新失敗後の復元手順、旧イメージへ戻す運用。これらは INIT-STORAGE-DEPLOY の「要確認」と同じく、**実機での確認後に追記する**。
- 実装済み：管理画面（時刻設定・手動実行・保管一覧と最終結果）、migration の適用（`apply-migrations`・保留画面）。後続：復元 第2段階（Web UI。PR9以降）。
