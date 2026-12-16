# イベント単位のバックアップとロールバック：設計案（T57）

**状態：設計案（未実装）。** この文書だけを追加し、コード・migration・`model-provenance.json`・`migration-classes.json`・workflow・固定mockは変更しない。実DB・鍵・volume・実バックアップ領域には触れていない。

凡例：**【確定】**＝利用者が決めた要件。**【事実】**＝コード・文書で確認した内容（根拠のファイル・行）。**【案】**＝この設計の提案。**【私の判断】**＝要件の範囲内で設計者が決めたこと（覆せる）。**【未確認】**＝確かめていないこと。**【要確認】**＝利用者の判断が要る点（15章）。

## 0. 確定した要件

| # | 要件【確定】 |
|---|---|
| R1 | バックアップは**イベント単位**。ロールバックの対象は、そのイベントの情報すべて（参加登録・回答・タイムテーブルなど、イベントに属するもの） |
| R2 | イベントのスナップショットは**日次の全体バックアップと同時に自動取得**。保管世代数は日次バックアップと同じ |
| R3 | 手動取得は管理者が**理由つき**で行う |
| R4 | ロールバックでは**参加登録が変わるユーザーの一覧**を出し、**全員の変更内容を1人ずつチェックしない限り実行させない** |
| R5 | ロールバックは**操作理由の記録の対象** |
| R6 | ロールバック後、参加登録が変わったユーザーへ**メールとPushで強制通知**（オプトアウト中でも送る） |
| R7 | 実行できるのは担当管理者・全体管理者。非管理者には存在を明かさない（同じ404） |

## 1. 目的と非目的

### 1.1 目的

1. イベントごとに、ある時点の「イベントの情報」を取り出して保管する（自動：日次バックアップと同じ時点・同じ世代数。手動：理由つき）。
2. 管理者が保管中の1件を選び、**稼働中のまま**そのイベントの情報だけをその時点へ戻す。他のイベント・利用者・認証・監査には触れない。
3. 戻す前に影響（参加登録が変わる人）を示し、1人ずつの確認と理由を必須にし、戻した後に本人へ知らせる。

### 1.2 全体DBの復元との違い

| 観点 | 全体の復元（既存。`BackupRestorer`） | イベントのロールバック（本設計） |
|---|---|---|
| 範囲 | DB全体＋Data Protection鍵 | 1イベントに属する表の行だけ |
| 実行者 | 運用者（`--host-operator restore-backup`、アプリ停止中）【事実】`DAILY-BACKUP-DESIGN.ja.md` 10.4 | 担当管理者・全体管理者（画面から、稼働中） |
| 方式 | ファイルの入れ替え。全利用者のSecurityStamp更新・未送信配信の取消【事実】`BackupRestorer.cs:332-343` | 稼働中DBで、BEGIN IMMEDIATE の1トランザクション内に対象行だけ置き換える |
| 利用者・認証・監査 | すべて戻る | **戻さない** |
| 通知 | 送らない（未送信は取消） | 登録が変わった人へ強制通知 |

### 1.3 非目的

- 削除されたイベントの復活、イベントの新規作成としての復元。
- 利用者・認証（パスキー・セッション・失効）・招待・サイト設定・監査の巻き戻し。
- 全体の復元（既存）の置き換え。既存の `auto-*`・`manual-*`・`pre-restore-*`・`pre-migrate-*` の形式・保持・復元手順は変えない。
- migration が違う版で取ったスナップショットの変換（6.4）。
- 実バックアップ領域・実メール・実Pushでの確認（利用者の実機検証。10.3）。

## 2. 既存の仕組み（設計の土台。事実）

| 項目 | 内容 | 根拠 |
|---|---|---|
| 全体バックアップの作成 | `BackupRunner.RunAsync`：`backup.lock`（`FileShare.None`）→残骸上限→オンラインbackup APIでコピー→コピー上で検証→`verified.json` を最後に作成→同じ種類の保持整理→状態ファイル | `src/Sem.Hosting/BackupRunner.cs:67-100,159-202` |
| 名前 | `auto-<JST日付>-<UTC>-<guid>`／`manual-<UTC>-<guid>`／`pre-restore-*`／`pre-migrate-*` の正規表現 | `BackupRunner.cs:16-43` |
| 保持 | 自動は検証済みの新しい7件、手動は作成から180日（最新1件は残す）。形式外・リンク・未検証には触れない。削除は `verified.json` を先に消す | `src/Sem.Hosting/BackupRetention.cs:14-21,60-89,117-131` |
| 自動の時刻判定 | 60秒周期。`BackupSchedules` の時刻以降で当日の検証済み `auto-*` が無ければ1件 | `src/Sem.Web/Runtime/BackupWorker.cs:85-120` |
| 復元の検証 | `verified.json` の `files` は `database.sqlite` と `keys/*.xml` だけを許し、実ファイル集合の一致を求める | `src/Sem.Hosting/BackupRestorer.cs:144-151` |
| 一覧API | 自動・手動の名前形式だけを見る。パス・名前は返さない | `src/Sem.Web/Runtime/BackupListService.cs:9-38` |
| 画面 | イベント詳細の運営タブの末尾「バックアップ」（`data-ops-tab="backup"`、`canManage` のときだけ。内容はどのイベントでも同じ） | `docs/ui/BACKUP-SCREEN-CONNECTION.ja.md:7-21` |
| 手動バックアップの権限・CSRF・流量 | 全体管理者と担当管理者。`JsonPostBoundary.ReadAsync`（antiforgery）、利用者別の窓（`AccountPasskeyUserLimiter`）、IP別ポリシー | `src/Sem.Web/Runtime/BackupManualEndpoints.cs:35-39,55-60,79-102`、`DAILY-BACKUP-DESIGN.ja.md` 8.1 |
| 参加登録の保存 | 演奏枠＝`SongParts.AssignedUserId`＋`PhaseId`（CHECKで両方NULLか両方非NULL）、観覧＝`EventSpectators`、参加状態＝`EventParticipantStates.RowVersion` | `ApplicationDbContext.cs:492-499,559`、`EventEntryService.cs:525-529,605-607` |
| 登録の書込み | BEGIN IMMEDIATE、条件付きUPDATE（`AssignedUserId IS NULL`）、操作記録・Audits・業務メールを同じコミット | `EventEntryService.cs:300-303,363-387` |
| 管理権限の判定 | 有効・メール確認済み・SecurityStamp一致・失効なし、かつ `IsAdmin` または `EventAdmins` に本人。非担当・不明は同じNotFound | `EventEntryService.cs:333-345` |
| 強制Push | 任意通知の `PushMode=Forced` はオプトアウトを無視。ただし全体スイッチ `ManualNotificationPushActivation` が OFF なら何も作らない。強制は管理者ごとに24時間3回まで（サービス側の制限） | `Delivery/ManualPushPlanner.cs:38-58`、`ManualNotificationService.cs:116,248-254` |
| 強制の理由 | `ManualNotificationOperation.ForceReason`（1〜200字）。監査は種別とIDだけ | `Models/Core/ManualNotifications.cs:18-19` |
| 業務メール | `BusinessNotifications`（Kind は `Register`/`Release`/`Answers` のCHECK、Id は `RegistrationOperations.Id` へのFK）。送信直前に再確認、1・5・15・60分で再試行、5回・24時間で打切り。宛先は保護済みペイロード | `ApplicationDbContext.cs:340-350`、`Delivery/NotificationWorker.Mail.cs:9-20`、`BusinessMail.cs:20-35` |
| Push予約 | `NotificationScheduler` が周期ごとに現在の登録から予約・配信を再計算し、食い違う Pending を Cancelled にする | `Delivery/NotificationScheduler.cs:16-17,43-58,134-138` |
| 監査表示 | `EventAuditReader`（EntityId がイベントID・`<eventId>/…`・そのフェーズ／タイムパート／曲／設問のID）と `GlobalAuditReader`（全体管理者だけ、同じラベル表）。`Audits.Detail` は1〜1000字のCHECK | `EventAuditReader.cs:10-60`、`GlobalAuditReader.cs:10-40`、`ApplicationDbContext.cs:304-305` |
| 理由の監査の先例 | 管理者の登録解除は `Detail` に「枠の解除：理由＝○○」（制御文字除去・100字） | `docs/ui/EVENT-AUDIT-CONNECTION.ja.md:62` |
| 利用者の削除 | `src` に利用者の削除処理は見当たらない（`Users.Remove`／`DeleteAsync(user` の grep で0件）。停止（`Enabled=false`）はある | grep |

## 3. 対象とする表（スナップショットとロールバック）

`EventId` を持つ表と、イベントの子を経由してイベントに属する表を洗い出した（`ApplicationDbContext.cs:8-76` の DbSet と 160-560 の設定）。

### 3.1 対象にする表【案】

| 表 | 主キー | 置き換えの仕方（6.2） | 備考 |
|---|---|---|---|
| `SessionEvents`（1行） | Id | UPDATE（列ごと） | **REPLACE禁止**：`Phases`・`EventAdmins`・`EventHeaderImages` が Cascade【事実】`ApplicationDbContext.cs:436,453,561` |
| `Phases` | Id | UPSERT＋余剰は論理削除 | `RegistrationOperations` が (EventId, PhaseId) で参照（Restrict）【事実】:503 |
| `EventPartDefinitions` | Id | UPSERT＋余剰は論理削除 | `SongParts` が参照 |
| `Songs` | Id | UPSERT＋余剰は論理削除 | `TimeParts`・`SongParts` が参照 |
| `TimeParts` | Id | UPSERT＋余剰は論理削除 | `EventShorteningPolicies` が参照 |
| `SongParts` | Id | UPSERT＋余剰は物理削除 | **参加登録（演奏枠）**。参照するFKは無い |
| `EventShorteningPolicies` | (EventId, PartId, Scope) | 全置換 | |
| `EventQuestions` | Id | UPSERT＋余剰は論理削除 | `EventQuestionAnswers` が参照 |
| `EventQuestionAnswers` | (QuestionId, UserId) | 全置換（このイベントの設問の分） | **回答** |
| `EventSpectators` | (EventId, UserId) | 全置換 | **参加登録（観覧）** |
| `EventParticipantStates` | (EventId, UserId) | 全置換（版は6.3） | 参加状態の版 |
| `EventComments` | Id | 全置換 | コメント（管理者が削除したものも戻る。7.3で件数を示す） |
| `EventPushRules` | (EventId, Kind) | 全置換（版は6.3） | 管理者の通知ルール |
| `EventHeaderImages` | EventId | 全置換 | 画像（最大1MiB） |
| `EventThemePreferences` | EventId | 全置換（版は6.3） | 配色 |

### 3.2 対象にしない表

| 表 | 理由 |
|---|---|
| `AspNetUsers` ほか認証・`UserProfiles`・`UserNotificationPreferences` | 利用者・認証は戻さない（1.3） |
| `EventAdmins` | **権限**。戻すと解除済みの担当管理者が復活しうる【私の判断】 |
| `Audits` | 監査は追記のみ。ロールバック自体も記録として残す |
| 操作記録：`RegistrationOperations`・`CommentOperations`・`ProgressOperations`・`ShorteningOperations`・`EventQrOperations`・`ReceptionOperations`・`EventImportOperations` | 冪等照合と履歴。戻すと冪等キーが再利用され、二重処理を招く【私の判断】 |
| 送信済み・送信待ちの通知：`ManualNotificationOperations`/`Recipients`/Push表、`BusinessNotifications`、`EventPushDeliveries`、`Messages` | 既に送った事実。送信待ちは6.5で扱う |
| 予約：`NotificationScheduleStates`・`NotificationReservations` | 現在の登録から周期ごとに再計算される派生状態【事実】`NotificationScheduler.cs:43-58` |
| `PartStartPreferences`・`UserEventNotificationDefaults`・`EventNotificationSettings` | 本人の個人設定【私の判断】（後者2表は T64-1 で追加。戻さない） |
| 受付・QR：`EventReceptionStates`・`EventReceptions`・`EventParticipantQrs`・`EventQrReads` | 当日の物理的な事実。`EventParticipantQrs` は `TokenHash`・`ProtectedToken`（秘密）を持つ【事実】`Models/Core/EventParticipantQr.cs` 【要確認 Q1】 |
| 当日進行：`EventProgressStates`・`ProgressMarks`・`ProgressEstimates` | 当日の記録。`ProgressMarks` は保持する `ProgressOperations` を参照【要確認 Q1】 |
| `TestEvent`（`Events`）・`Participation` | 旧モデルの表。製品の画面・APIから使われていない【未確認：書込み元の有無を実装PRで grep】 |

### 3.3 未来の表の取りこぼし防止【案】

表の分類（対象／対象外と理由）をコードの1か所（`EventSnapshotCatalog`）に置き、検査で「`sqlite_master` 上の `EventId` 列を持つ全ての表が、どちらかに分類されている」ことを確かめる。新しい表を足したPRは分類しない限り検査が落ちる。

## 4. スナップショットの保存形式と置き場所

### 4.1 候補の比較

| 観点 | **A：イベントごとのSQLiteファイル（推奨）** | B：イベントごとのJSON | C：別ファイルを作らず、全体バックアップの `database.sqlite` から都度読む |
|---|---|---|---|
| 「イベント単位で保存」（R1） | 満たす | 満たす | 満たさない（手動のイベント単位取得ができない） |
| 型の忠実さ | 元のDDLをそのまま使うので型・NULL・BLOB（画像）が崩れない | BLOBはbase64、数値・NULLの扱いを表ごとに自作 | 完全 |
| 差分計算・ロールバック | `ATTACH` してSQLで比較・取り込みできる | 読み込み・変換のコードが表ごとに要る | Aと同じ（ATTACH） |
| 検証 | `integrity_check`、行数、`verified.json` の sha256 | sha256 だけ | 全体バックアップの検証を流用 |
| 大きさ | イベントの行だけ（画像込みで概ね数MB以下【推測】） | Aより大きい（base64） | 追加0 |
| 全体の復元への影響 | 別ディレクトリに置けば無し（2章：復元はファイル集合の一致を求める） | 同左 | 無し |

**推奨：A。** 自動分は、検証済みになった全体バックアップのコピー（`auto-*/database.sqlite`）を読み取り専用で `ATTACH` して取り出す。これで「全体バックアップと同じ時点」（R2）が厳密に成り立ち、稼働中DBに追加の読み取り負荷をかけない。

### 4.2 置き場所と名前【案】

`/backup` 直下に、既存と重ならない接頭辞の**別ディレクトリ**を作る（`auto-*` の中に入れると、復元の `file-set-mismatch` に掛かる【事実】`BackupRestorer.cs:151`）。

```
/backup/
  auto-20261216-…-<guid>/                 # 既存（変更なし）
  event-auto-20261216-<UTC>-<guid>/       # 自動：その全体バックアップと同じ時刻部
    source.json                           # 元の全体バックアップ名・その verified.json の sha256
    events/<sha256(eventId)>.sqlite       # イベントごと1ファイル
    verified.json                         # 最後に作る（files の sha256、migrations、件数）
  event-manual-<UTC>-<guid>/              # 手動（1イベント1件）
    events/<sha256(eventId)>.sqlite
    verified.json
  event-prerb-<UTC>-<guid>/               # ロールバック直前の退避（6.1-4。1イベント1件）
```

- 名前の正規表現（`BackupNames` に追加）：`^event-auto-[0-9]{8}-[0-9]{8}T[0-9]{9}-[0-9a-f]{32}\z`、`^event-manual-…`、`^event-prerb-…`。既存の `IsBackupName`・`IsRestorableName`・`CountRemnants` には**含めない**（全体の一覧・復元・残骸の数に影響させない）。
- ファイル名はイベントIDのsha256（64桁の16進）。IDをそのままパスにしない。
- 権限は既存と同じ（ディレクトリ0700・ファイル0600、リンク拒否）【事実】`BackupRunner.cs:105-112,171-175`。

### 4.3 1ファイルの中身【案】

- 3.1 の表を、元DBの `sqlite_master` のDDLのまま作り、そのイベントの行だけを入れる（FK・CHECK・索引もDDLのまま。スナップショット側は `ForeignKeys=false` で開く。利用者表は入れないため）。
- `SnapshotMeta`（1行）：`Schema`（1）、`EventId`、`Kind`（auto／manual／prerb）、`CreatedAt`（UTC秒）、`SourceName`（自動のみ）、`Migrations`（適用済み一覧のJSON）、`StateFingerprint`（7.1 の指紋）、`ActorId`（手動・退避のみ。内部ID）、`Reason`（手動・退避のみ。1〜200字）、表ごとの行数。
- **入れないもの**：メールアドレス・表示名・パスワード・パスキー・SecurityStamp・セッション・Data Protection鍵・QRトークン・保護済みメール本文。3.1 の表にこれらの列は無い（`ApplicationDbContext.cs` の該当表の定義で確認）。ただし**回答・コメント本文・利用者IDという個人情報は含む**ので、バックアップ全体と同じく秘密として扱う（全体バックアップは既に同じ情報を含む【事実】`DAILY-BACKUP-DESIGN.ja.md` 5.4）。
- 理由をファイル内にも持つのは、全体の復元でDBの監査が戻っても一覧に理由を出せるようにするため【私の判断】。

### 4.4 自動取得（全体バックアップと同時）【案】

`BackupRunner.RunAsync`（自動のときだけ）の、全体バックアップが検証済みになった直後・保持整理の前に `EventSnapshotWriter.WriteAutoAsync(root, fullName)` を呼ぶ。`backup.lock` を保持したまま行う。

1. `auto-*/database.sqlite` を読み取り専用で開き、`SessionEvents` の全IDを取る。
2. イベントごとに一時ファイルへ書き出し（`ATTACH` → DDL → `INSERT … SELECT … WHERE` → `DETACH`）、`integrity_check`。
3. 全イベントの後に `verified.json` を作る。
4. **失敗しても全体バックアップの成功は取り消さない**。状態ファイルに `eventSnapshots`（固定語：`ok`／`copy`／`verify`／`mark`／`space`／`remnant-limit`）を書き、標準エラーへ `SEM_EVENT_SNAPSHOT_FAILED stage=…` を1行（既存の作法【事実】`BackupRunner.cs:96-98`）。
5. 保持：`event-auto-*` は検証済みの新しい7件を残す（`BackupRetention.Apply` と同じ規則・時計の巻き戻り対策・最新保護）。全体の `auto-*` と同じ世代数（R2）。未検証の `event-*` は消さず、3件で以降の作成を止める（既存の残骸規則と同じ形、ただし数は別枠）。

イベント数が多い場合の所要時間は【未確認】（実機の件数次第）。全体バックアップと同じ背景処理なので画面の応答には影響しない。

### 4.5 手動取得（理由つき）【案】

- `POST /api/ui/events/{id}/snapshots`（本文：`operationId`、`reason`）。権限は全体管理者と当該イベントの担当管理者（R7）。
- 稼働中DBから、BEGIN（読み取り）のスナップショット内で1イベント分を書き出す（ATTACH はトランザクション外で行い、読み取りは1トランザクションの中で行う。実装で書込みの待ち時間を計測する【未確認】）。`backup.lock` を取れなければ 409 `busy`。
- 監査 `EventSnapshotTaken`（`EntityId`＝イベントID、`Detail`＝「手動スナップショット：理由＝○○」100字）を、ファイルが検証済みになった後に書く。冪等は `Audits.Id = "esn:"+H(操作者|イベント|operationId)+":"+H(理由)`（既存の型【事実】`ManualNotificationService.cs:106`）。
- 間隔：同じイベントで1分に1件、利用者別の流量制限を既存の窓で【私の判断】。
- 保持：作成から180日（全体の手動と同じ。最新1件は残す）【私の判断】。

## 5. 一覧・差分のAPI【案】

| API | 内容 |
|---|---|
| `GET /api/ui/events/{id}/snapshots` | 状態（`disabled`／`idle`／`busy`）と、そのイベントを含む検証済みスナップショットの一覧：`snapshotId`（ディレクトリ名とイベントIDからのsha256。パスは返さない）、種類、時刻、取得者の現在の表示名と理由（手動・退避）、**この版で戻せるか**（`Migrations` 一致）。新しい順、最大100件 |
| `POST /api/ui/events/{id}/rollback-previews` | 本文 `snapshotId`。差分（7章）を返す。何も保存しない |
| `POST /api/ui/events/{id}/rollbacks` | 実行（6章）。本文：`operationId`、`snapshotId`、`previewFingerprint`、`reason`、`checks[]` |

いずれも実認証モードだけで登録（demoには無い）。`SEM_BACKUP_DIRECTORY` 未設定なら `disabled`（未接続を成功表示しない）。

## 6. ロールバックの方式

### 6.1 手順（1回の実行）【案】

1. 入力検査の前に権限確認（401／404の優先。非管理者は項目の検査結果を見せない）【事実の先例】`BackupManualEndpoints.cs:96-97`。
2. `backup.lock` を取る（取れなければ 409 `busy`）。実行の間、保持が元のスナップショットを消せない。
3. スナップショットを検証：`verified.json` の sha256、`integrity_check`、`SnapshotMeta.EventId` がURLのイベントと一致、`Migrations` が現在の一覧と完全一致（不一致は 409 `migration-mismatch`）。
4. **直前の退避**：現在のそのイベントを `event-prerb-*` に書き出し、その `StateFingerprint` を得る（理由は入力の理由）。ATTACH はトランザクション内で使えないため、退避はDB書込みの前に行う。
5. BEGIN IMMEDIATE（書込みを直列化）：
   1. 権限の再確認（同じ条件。途中で担当を外されたら 404）。
   2. 冪等照合（`Audits.Id = "erb:"+H(操作者|イベント|operationId)+":"+H(正規形)`）。同じ内容の再送は保存済みの結果、別内容は 409 `operationId`。
   3. 現在の `StateFingerprint` を計算し、**手順4の退避の指紋**と**プレビューの指紋**（7.2）の両方と一致することを確認。不一致は 409 `changed`（何も変えない。退避ファイルは残り、保持で消える）。
   4. `PRAGMA defer_foreign_keys=ON`（FK検査をコミット時へ）。
   5. 表ごとの置き換え（6.2）を、親→子の順で行う。
   6. 版の更新（6.3）。
   7. 送信待ちの扱い（6.5）。
   8. 操作記録 `EventRollbackOperations`、通知の積込み（9章）、監査（8章）。
   9. `PRAGMA foreign_key_check` が空であることを確かめてからコミット。
6. `backup.lock` を放す。結果（登録が変わった人数・通知の積込み数・退避の時刻）を返す。

途中の失敗（例外・FK違反・制約違反）は**トランザクション全体を巻き戻し**、DBは実行前のまま（既存の `InTransactionAsync` の型【事実】`EventEntryService.cs:365-387`）。例外本文・SQL・値は返さず記録もしない。

### 6.2 表ごとの置き換え規則【案】

`ATTACH`（スナップショットは読み取り専用）を手順5の前に行い、トランザクション内では `snap.<表>` と `main.<表>` の間のSQLだけを使う。

| 種類 | 規則 |
|---|---|
| UPDATE（`SessionEvents`） | 主キーで1行を列ごとに更新。`REPLACE`・削除→挿入はしない（Cascadeで子が消えるため） |
| UPSERT＋余剰は論理削除（`DeletedAt` を持つ表） | スナップショットにある行：無ければINSERT、あれば全列UPDATE（`DeletedAt` もスナップショットの値に）。スナップショットに無く現在ある行：**物理削除せず** `DeletedAt=now`（`Phases` は加えて `IsActive=0`）。保持する操作記録・監査の参照先とラベルを壊さないため |
| UPSERT＋余剰は物理削除（`SongParts`） | 上と同じだが、余剰は削除（参照元が無い） |
| 全置換（その他） | このイベントの行を削除し、スナップショットの行を挿入 |

順序：`SessionEvents` → `Phases` → `EventPartDefinitions` → `Songs` → `TimeParts` → `SongParts` → `EventShorteningPolicies` → `EventQuestions` → `EventQuestionAnswers` → `EventSpectators` → `EventParticipantStates` → `EventComments` → `EventPushRules` → `EventHeaderImages` → `EventThemePreferences`。

一意索引との衝突（例：有効フェーズは1つ【事実】`ApplicationDbContext.cs:454`、パート名の一意 :468）は、論理削除・更新を先に、挿入を後に行うことで避ける。衝突が残れば全体を巻き戻して 409 `conflict`。

### 6.3 版（RowVersion／Version）と楽観ロック【案】

戻した行の版を**スナップショットの値にしない**。版が過去の値に戻ると、ロールバック前に画面を開いていた別の管理者の保存が「版一致」で通ってしまう（ABA）。対象の行は `版 = max(現在の版, スナップショットの版) + 1` にする（新規挿入の行は `スナップショットの版 + 1`、ただし CHECK の下限を守る）。対象：`SessionEvents.RowVersion`、`SongParts.RowVersion`、`EventParticipantStates.RowVersion`、`EventPushRules.Version`、`EventThemePreferences.RowVersion`。結果として、ロールバック前に読んだ画面からの保存は既存の409（版不一致）になる。

`SessionEvents.RowVersion` が上がることで、Push予約の再計算も次の周期で走る【推測。予約の指紋に `EventVersion` が入る：`Models/Core/NotificationReservations.cs`。実装PRで確認】。

### 6.4 同時操作・冪等・その他【案】

- **他の利用者の同時操作**：登録・編集は BEGIN IMMEDIATE なので、ロールバックのトランザクションと直列になる。プレビュー後に誰かが登録すれば指紋が変わり 409 `changed`（もう一度プレビューして確認し直す）。登録受付中のイベントでも実行できるが、変化が続く間は成立しにくい。画面で「受付を一時的に止める（フェーズを変える）とやり直しが減る」と案内する【私の判断】。
- **冪等**：同じ `operationId` の再送は保存済みの結果を返し、二度戻さない。通知も二重に積まない。
- **スナップショット後に作られた利用者**：スナップショットにその人の行は無いので、その人の登録・回答はロールバックで**消える**。7章の一覧に「消える」として出し、通知の対象になる。
- **スナップショットにいて、今は停止中の利用者**：行は戻す（FKは満たす。利用者は削除されない）。一覧に「（停止中）」と出し、チェックは必要。通知は送らない（9.3）。
- **migration の違い**：`Migrations` が一致しないスナップショットは戻せない（一覧で「この版では戻せません」）。列の対応づけによる変換は作らない【要確認 Q4】。
- **ロールバックを戻す**：直前の退避 `event-prerb-*` を選んでロールバックすれば元に戻せる（同じ手順・同じ確認）。

### 6.5 送信待ちの通知【案】

- `BusinessNotifications`（このイベント、`Pending`）：消さない。送信直前の再確認は操作記録の存在だけを見る【事実】`NotificationWorker.Mail.cs:12`ため、戻した後に「登録しました」が届きうる。ロールバックの知らせ（9章）が後から届くので、**取り消さずに送る**【私の判断】（取り消すと本人の操作の確認が届かない）。
- `EventPushDeliveries`（このイベント、`Pending`）：予約の再計算が現在の登録と食い違うものを Cancelled にする【事実】`NotificationScheduler.cs:134-138`。ロールバック側では何もしない。

## 7. 影響ユーザー一覧と1人ずつのチェック

### 7.1 差分の作り方【案】

参加登録（R4）＝演奏枠（`SongParts.AssignedUserId`）と観覧（`EventSpectators`）。利用者ごとに次を比べる。

- 現在：その人の演奏枠の集合 {SongPart Id → 曲名・パート名・フェーズ}、観覧の有無。
- 戻した後：スナップショットの同じもの（曲名・パート名はスナップショット側の名前）。

| 区分 | 条件 |
|---|---|
| `added`（登録が戻る） | 現在は無く、戻すと増える枠・観覧だけ |
| `removed`（登録が消える） | 現在あり、戻すと無くなる枠・観覧だけ |
| `changed` | 増える・消えるの両方がある |

変わらない人は一覧に出さない。回答・コメントの変化は R4 の対象外として、**人数と件数だけ**を別に示す（内容は出さない。チェック・通知の対象外）【私の判断】。

`StateFingerprint`：3.1 の全表のこのイベントの行を、表名・主キー順に正規化して並べた sha256（版の列を含む）。スナップショット作成時と、プレビュー・実行時に同じ関数で計算する。

### 7.2 プレビューの応答【案】

```
previewFingerprint = H(snapshotId | 現在の StateFingerprint | 正規化した影響一覧)
users[]: { key, displayName, status(active|disabled), change, before[], after[], changeHash }
  key        = H(previewFingerprint | userId) の先頭32桁（内部IDを返さない）
  changeHash = H(userId | before | after)
counts: { users, answersChangedUsers, commentsAdded, commentsRemoved, songsAdded, songsRemoved, … }
```

表示名は現在の値（イベント監査と同じく、メール・内部IDは返さない【事実】`EventAuditReader.cs:13`）。影響が0人のときは `users=[]` で、チェックなしで実行できる。

### 7.3 1人ずつのチェックをサーバーでも強制する【案】

実行要求の `checks[]` は `{ key, changeHash }` の配列。サーバーはトランザクション内（6.1-5-3）で影響一覧を**作り直し**、次をすべて満たさなければ 400／409 で拒否し、何も変えない。

1. `previewFingerprint` が作り直した値と一致（不一致＝状態が変わった：409 `changed`）。
2. `checks[]` の `key` の集合が影響一覧の全員と**過不足なく一致**し、重複が無い（不足・余分は 400 `checks`）。
3. 各 `changeHash` が作り直した値と一致（400 `checks`）。

サーバーは状態を持たず、毎回作り直して比べるので、改ざん・古い画面・別スナップショットへのすり替えは通らない（任意通知のプレビュー指紋と同じ考え方【事実】`ManualNotificationOperation.PreviewFingerprint`）。ただし、**人が本当に1人ずつ見たか**まではサーバーは証明できない。画面は「全員をチェック」ボタンを置かず、1行ずつの操作だけにする（R4）。

## 8. 操作理由の記録と監査表示【案】

- 理由：前後の空白を除いて1〜200コードポイント、制御文字・孤立サロゲート不可（任意通知の強制理由と同じ上限と検査【事実】`ManualNotificationService.cs:32,251`）。画面に「個人情報・秘密を書かないでください」と添える。
- 保存場所：全文は `EventRollbackOperations.Reason`。監査 `Audits` には `Detail` に要約だけ。
- 監査行（同じコミット）：
  - `EventRolledBack`：`EntityId`＝イベントID、`ActorId`＝操作者、`Detail`＝「ロールバック：12月15日 03:30（自動）の時点へ；登録の変更N人；理由＝○○」（理由は制御文字を除き100字。名前・メール・内部IDは書かない）。
  - `EventSnapshotTaken`（4.5）。
- 表示：`EventAuditReader.ActionLabels` に「イベントのロールバック」「スナップショットの取得」を足す。EntityId がイベントIDなので、T56の「監査」タブとT63の全体監査履歴（同じラベル表）の両方に出る。
- ロールバックで `Audits` は戻らないので、ロールバック前の監査もそのまま残る。
- 全体の復元（`BackupRestorer`）でDBが戻ると、これらの監査も戻る。スナップショットのファイルと `SnapshotMeta.Reason` は残る（4.3）。

## 9. 強制通知（メール＋Push）

### 9.1 宛先【案】

7.1 の影響一覧の全員のうち、実行時点で有効（`Enabled`）かつメール確認済みの人。停止中・未確認は送らない（一覧に「通知しない」と出す）。管理者本人が影響一覧に入っていても送る。

### 9.2 送り方【案】

| 経路 | 方法 |
|---|---|
| 受信箱 | 常に配信。任意通知と同じ受信箱の行（`Messages`）を作る |
| Push | 任意通知の仕組みを再利用する：`ManualNotificationOperation`（`PushMode=Forced`、`ForceReason`＝「ロールバック」の固定語と理由の先頭）、宛先ごとの `ManualNotificationRecipient`、`ManualPushPlanner.AdmitAsync(forced)`。オプトアウトは無視される【事実】`ManualPushPlanner.cs:48-54`。**管理者ごとの強制3回／24時間の制限は適用しない**（ロールバック側から planner を直接呼ぶ。制限はサービス側にある【事実】`ManualNotificationService.cs:254`）。全体スイッチ OFF の扱いは【要確認 Q3】 |
| メール | 新しい送信表 `EventRollbackMails`（9.4）。業務メールと同じく本人の設定の対象外（＝強制） |

本文（固定文言）：「『<イベント名>』の参加登録が管理者により変更されました（<スナップショットの時刻>の状態へ戻しました）。現在の登録：<曲：パート…>／観覧」。理由・操作者名を載せるかは【私の判断】で**載せない**（理由は管理者向けの記録。本人には現在の登録と問い合わせ先の案内だけ）。

### 9.3 失敗時の再送【案】

- メール：業務メールと同じ流儀（claim・lease・1／5／15／60分・5回・24時間で打切り、SMTP未設定は試行を消費しない）【事実】`NotificationWorker.Mail.cs:10-15`。送信直前に利用者が有効・メール確認済みかを再確認し、宛先は**送信時点の確認済みアドレス**を使う（本人の登録の知らせなので、途中でメールを変えた人にも届ける）【私の判断】。保護済みペイロードにメールを保存しない。
- Push：任意通知のPush配信と同じ（受付から600秒の期限、端末ごとの再試行）【事実】`ManualPushPlanner.cs:16,44`。
- 結果は実行結果の画面（ロールバックの履歴）に人ごとに「メール：送信済み／再試行中／失敗／送らない」「Push：受付／端末なし／スイッチOFF」で出す。失敗を成功表示しない。

### 9.4 オプトアウトの無視の範囲【案】

無視するのは**この知らせのメールとPushだけ**。任意通知・日次ダイジェスト・開催等の本人設定は変えない。端末が無い・ブラウザーの通知許可が無い人へはPushは届かない（受信箱とメールで補う）。

## 10. 保存モデル・migration

新しい migration が**要る**（スナップショット本体はファイルなので、DBに要るのは操作記録とメールの送信表だけ）。`/sem-migration` に従い、既存migrationは触らず、`model-provenance.json` の差分記録と `migration-classes.json` の末尾への分類の追加を行う。表の追加だけなので分類は `auto` の見込み（`python3 scripts/migration_class_lib.py` の結果に従う）。

### 10.1 `EventRollbackOperations`【案】

| 列 | 型 | 制約 |
|---|---|---|
| `Id` | TEXT PK | `"erb:"+…`（Audits.Id と同じ） |
| `EventId` | TEXT | FK `SessionEvents` Restrict |
| `ActorId` | TEXT(450) | FK `AspNetUsers` Restrict |
| `SnapshotId` | TEXT | `length=64` |
| `SnapshotKind` | TEXT | `IN ('auto','manual','prerb')` |
| `SnapshotAt` | INTEGER | `>=0` |
| `PreRollbackSnapshotId` | TEXT | `length=64` |
| `PreviewFingerprint` | TEXT | `length=64` |
| `Reason` | TEXT | `length(trim(Reason)) BETWEEN 1 AND 200` |
| `AffectedUsers` | INTEGER | `>=0` |
| `ManualNotificationOperationId` | TEXT NULL | FK `ManualNotificationOperations` Restrict（Push・受信箱を積んだとき） |
| `AcceptedAt` | INTEGER | `>=0` |
| `ResultJson` | TEXT | `json_valid`（表ごとの件数など。個人情報なし） |

索引：`(EventId, AcceptedAt)`。

### 10.2 `EventRollbackMails`【案】

| 列 | 型 | 制約 |
|---|---|---|
| `Id` | TEXT PK | 決定的（操作Id＋利用者Id のハッシュ） |
| `OperationId` | TEXT | FK `EventRollbackOperations` Restrict |
| `EventId` | TEXT | FK `SessionEvents` Restrict |
| `UserId` | TEXT(450) | FK `AspNetUsers` Restrict |
| `Change` | TEXT | `IN ('Added','Removed','Changed')` |
| `ProtectedPayload` | TEXT | Data Protection（目的 `SEM.EventRollbackMail.v1`）。イベント名・時刻・戻した後の登録だけ。メール・理由は入れない |
| `Due`／`Status`／`Attempts`／`Claim`／`LeaseUntil`／`SentAt`／`Error` | | `BusinessNotifications` と同じCHECK（状態語・試行0〜5・claim と lease の整合・Sent と SentAt の整合）【事実】`ApplicationDbContext.cs:344-350` |

索引：`(Status, Due)`、`(OperationId, UserId)` 一意。

`BusinessNotifications` の Kind を増やす案は採らない：Kind の CHECK と `RegistrationOperations` の Kind の CHECK を両方変える必要があり、SQLiteでは表の作り直し（`manual` 分類）になるため【私の判断】。

### 10.3 既存への追加の変更

- `BackupRestorer.Adjust`：全体の復元時に `EventRollbackMails` の `Pending`／`Sending` も `Cancelled` にする（既存の未送信抑止と同じ）【事実】`BackupRestorer.cs:340-343`。
- 送信記録の保持日数削除（`NotificationWorker.Retention`）の対象に `EventRollbackMails` を足す【未確認：既存の対象表の一覧は実装PRで確認】。

## 11. 権限・セキュリティ【案】

| 観点 | 方針 |
|---|---|
| 認可 | すべてのAPIで毎回DB確認：通常セッション（限定Cookieは403）、有効・メール確認済み・SecurityStamp一致・失効なし、かつ全体管理者または当該イベントの担当管理者。実行はトランザクション内で再確認 |
| 存在を明かさない | 一般利用者・他イベントの担当・存在しないイベントは、同じ本文・同じヘッダーの404（R7）。`snapshotId` が別イベントのものでも404 |
| CSRF | POSTは `JsonPostBoundary.ReadAsync`（antiforgery）【事実の先例】`BackupManualEndpoints.cs:84` |
| 流量 | IP別（既存の管理系ポリシー）＋利用者別（`AccountPasskeyUserLimiter`、`event-rollback-preview`／`event-rollback-run`／`event-snapshot-manual`）。プレビューは差分計算が重いので1分あたりの上限を小さく |
| 入力検証 | 余分・重複・欠落・型違いの項目は固定語で400。`checks` は最大1000件、`key`・`changeHash` は16進の固定長。クエリ文字列は400 |
| 再認証 | 【要確認 Q5】（パスキーの再認証を求めるか） |
| ログ・出力 | 例外本文・SQL・パス・メール・内部ID・理由をログ・応答・標準エラーへ出さない。標準エラーは固定語1行だけ |
| ファイル | 保存先の直下だけを見る。名前は正規表現で厳密に、リンクは拒否（既存と同じ） |
| 秘密 | スナップショットに秘密値（鍵・トークン・SecurityStamp・メール）を入れない（4.3）。個人情報（回答・コメント）を含むので保存先はバックアップと同じ扱い |

## 12. 画面【案】

置き場所：イベント詳細の運営タブ「バックアップ」（既存。`canManage` のときだけ出る【事実】`BACKUP-SCREEN-CONNECTION.ja.md:15-21`）の中に、全体バックアップの区画の下へ**「このイベントのスナップショット」**区画を足す。`ProductUI/event-view.js` だけを変え、固定mock（`wwwroot`）は変えない。

流れ：

1. **一覧**：時刻・種類（自動／手動／直前の退避）・取得者と理由（手動）・「この版では戻せません」。「今の状態を保存（理由）」ボタン（手動取得）。
2. **選択→プレビュー**：「この時点へ戻す」を押すと差分を取得。
3. **影響ユーザー一覧**：1行1人（表示名・区分・今→戻した後の枠と観覧・停止中なら「通知しない」）。各行にチェック欄。**全員チェックのボタンは置かない**。回答・コメントの変化は人数と件数だけ。
4. **理由**：必須の入力欄（200字）。
5. **実行**：全員チェック済みかつ理由ありのときだけ押せる。確認ダイアログ「N人の参加登録が変わり、メールとPushで知らせます」。
6. **結果**：成功／`changed`（「その間に登録が変わりました。もう一度確認してください」と再プレビュー）／`busy`／`migration-mismatch`。成功時は通知の状況（9.3）と「直前の状態を保存しました（これを選ぶと元に戻せます）」。

影響が0人なら3は「参加登録が変わる人はいません」と出し、4〜5へ進める。

## 13. 検証計画

### 13.1 .NET の検査（合成データ・一時SQLiteだけ）【案】

`tests/Sem.Hosting.Checks`（書き出し・保持）と `tests/Sem.EventAdmin.Checks`（API・ロールバック）に足す。実DB・実鍵・実メールは使わない。

1. **書き出し**：合成の全体バックアップから `event-auto-*` を作り、各ファイルの行がそのイベントの行と一致、他イベントの行が無い、秘密列（3.2の表）が無い、`verified.json` の sha256 一致。
2. **同時取得**：`BackupRunner.RunAsync(Auto)` の後に同じ時刻部の `event-auto-*` がある。イベント書き出しを失敗させても全体は `ok`・状態ファイルに `eventSnapshots` の固定語。
3. **保持**：`event-auto-*` 7件・手動180日・未検証3件で停止。既存の `auto-*`・`manual-*`・`pre-*` の数・削除・一覧・復元（`file-set-mismatch` を含む）が変わらない。
4. **分類の網羅**（3.3）：`EventId` 列を持つ全表が分類済み。
5. **差分**：added／removed／changed／変化なし、スナップショット後に作られた利用者、停止中の利用者、回答だけの変化は一覧に出ない。
6. **チェックの強制**：不足・余分・重複・`changeHash` 違い・古い `previewFingerprint` を拒否し、DBの全行の指紋が不変。
7. **置き換え**：戻した後の3.1の全表がスナップショットと一致（論理削除の行を除く）、3.2の表（操作記録・監査・EventAdmins・受付）は不変、他イベントは不変、`foreign_key_check` が空、`REPLACE` による Cascade 消失が無い。
8. **版**：戻した行の版が以前より大きく、ロールバック前の版での保存が409。
9. **同時操作**：プレビュー後の登録で 409 `changed`。実行中の別接続の書込みが待たされて成功する（直列化）。
10. **途中失敗**：各段階で例外を注入し、DBが実行前と一致（全表の指紋）、通知が積まれない。
11. **冪等**：同じ `operationId` で二度実行しても1回分、別内容は409。
12. **通知**：宛先＝有効・確認済みの影響者だけ、オプトアウト中の人にもPushの配信行ができる、強制3回制限に掛からない、メールの再試行・打切り、全体スイッチOFFの扱い（Q3の決定どおり）、全体の復元で `Pending` が取り消される。
13. **権限**：非管理者・他イベントの担当・存在しないイベント・別イベントの `snapshotId` が同じ404、限定Cookieが403、未ログインが401、CSRFトークン無しが400、流量制限が429。
14. **出力**：応答・標準エラー・状態ファイルにパス・メール・内部ID・理由・例外本文が出ない。
15. **監査**：`EventRolledBack`／`EventSnapshotTaken` の `Detail` が理由100字で切られ、T56とT63の読取に日本語ラベルで出る。

### 13.2 ブラウザー検査（scripts/*.cjs）【案】

`scripts/event-rollback-browser.cjs`（集中検査 `SEM_FOCUSED_EVENT_ROLLBACK`）。合成HTTPS・仮想認証器・合成データで：

- 管理者だけに区画が出る。一般利用者はタブもAPI呼出しも無い。
- 1人でも未チェックなら実行ボタンが押せない。全員チェックのボタンが無い。理由が空なら押せない。
- 実行後に一覧・登録表示が戻った状態になり、結果に通知状況が出る。
- `changed`・`busy`・`migration-mismatch`・通信失敗で、成功を表示しない。
- 監査タブに「イベントのロールバック」が出る。

### 13.3 利用者の実機検証（ローカル・CIでは確かめられない）

| ID案 | 関連 | 期待する状態 | 回答の形 |
|---|---|---|---|
| V-T57-1 | 自動取得 | 実機の `/backup` に `auto-*` と同じ日の `event-auto-*` があり、7世代で古いものが消える | 日付と件数（ディレクトリ名の一覧の数だけ） |
| V-T57-2 | 実メール | ロールバック後、影響を受けた合成ユーザーのアドレスに知らせのメールが届く | 届いた／届かない、届いた時刻 |
| V-T57-3 | 実Push | オプトアウト中の合成ユーザーの端末にPushが届く | 届いた／届かない、端末の種類 |
| V-T57-4 | 所要時間 | 実機のイベント数で、日次バックアップの所要秒の増加が許容内 | 状態ファイルの `seconds` の前後 |

## 14. PRの分け方

| PR | 内容 | migration |
|---|---|---|
| ① 保存・自動取得 | `EventSnapshotCatalog`（分類と網羅検査）、`EventSnapshotWriter`（自動・`BackupRunner` から呼ぶ）、名前の正規表現、`event-auto-*` の保持・残骸、状態ファイル。画面・API なし | なし |
| ② 一覧・手動・差分API | `GET …/snapshots`、`POST …/snapshots`（理由・監査 `EventSnapshotTaken`）、`POST …/rollback-previews`（差分・指紋）。読取と手動取得だけで、DBの業務行は変えない | なし |
| ③ ロールバック実行 | `POST …/rollbacks`（6章・7.3・監査 `EventRolledBack`）、`EventRollbackOperations`。通知はまだ積まない（結果に「通知は未接続」と出し、成功に見せない） | **要**（`EventRollbackOperations`） |
| ④ 画面 | 「このイベントのスナップショット」区画（12章）、集中ブラウザー検査 | なし |
| ⑤ 通知 | 受信箱＋強制Push（任意通知の仕組み）、`EventRollbackMails` と送信処理、全体の復元での取消、保持日数削除 | **要**（`EventRollbackMails`） |

③と⑤の間は「戻したが知らせない」期間になる。R6を満たすまで③の実行APIを画面に出さない（④は⑤の後に統合する）か、③と⑤を続けて統合する【私の判断：④は⑤の後】。

## 15. 利用者に確認が必要な点

| # | 質問 | 選択肢 | 推奨 |
|---|---|---|---|
| Q1 | **受付（チェックイン・QR）と当日進行の記録**もロールバックで戻しますか？ | A：戻さない（当日の事実として残す）／B：戻す（QRトークンは除く） | **A**。会場で実際に起きたことを消すと受付・進行の表示が実態と食い違う。QRトークンは秘密値でスナップショットに入れたくない |
| Q2 | **手動スナップショットの保持**は全体の手動バックアップと同じ「作成から180日（件数上限なし）」でよいですか？ | A：180日／B：イベントごとに最新N件／C：自動と同じ7件 | **A**（既存の規則と揃い、説明が1つで済む） |
| Q3 | 任意通知Pushの**全体スイッチがOFF**のとき、ロールバックの知らせのPushはどうしますか？ | A：スイッチに従い送らない（メール・受信箱は送る。画面に「Push無効のため未送信」）／B：スイッチを無視して送る | **A**。スイッチは運用側がPushを止めるための手段で、強制でも越えない方が安全。R6の「Pushで送る」はスイッチONが前提になる |
| Q4 | **migration（保存モデル）が変わる前**に取ったスナップショットは戻せなくてよいですか？ | A：戻せない（一覧に理由を出す）／B：列の対応づけで戻せるようにする | **A**。7世代（約1週間）なので影響は更新直後の数日に限られる。Bは表ごとの変換規則と検査が大きく、誤って壊す危険がある |
| Q5 | ロールバックの実行時に**パスキーの再認証**を求めますか？ | A：求めない（1人ずつの確認＋理由＋監査で足りる）／B：毎回求める（UV必須） | **A**。担当管理者が当日に使う場面を想定し、手順を増やさない。直前の退避で元に戻せる |

## 16. 私の判断（確認不要・覆せる）

- 権限表 `EventAdmins`・操作記録・監査・個人の通知設定は戻さない（3.2）。
- 論理削除を持つ表の余剰は物理削除せず論理削除（6.2）。版は上げる（6.3）。
- 送信待ちの業務メールは取り消さない（6.5）。
- 回答・コメントの変化は人数・件数だけ示し、チェック・通知の対象外（7.1）。
- 本人への知らせに理由と操作者名は載せない。メールは送信時点の確認済みアドレスへ（9.2・9.3）。
- 業務メールの表は広げず、新しい送信表にする（10.2）。
- 画面は既存の「バックアップ」タブの中（12章）。画面のPRは通知のPRの後に統合（14章）。

## 17. 未確認の事柄

- イベント数・画像の大きさに対する、書き出しの所要時間とファイルの大きさ（実機）。
- 手動取得・退避の読み取りトランザクションが書込みを待たせる長さ（実装で計測）。
- 予約の指紋に `SessionEvents.RowVersion` が効くか（6.3。実装PRで `NotificationScheduler` を確認）。
- `TestEvent`・`Participation`（旧モデル）の書込み元の有無（3.2）。
- 送信記録の保持日数削除の対象表の一覧（10.3）。
- 要件正本（Notion）の T57 の記述。この文書は依頼文の確定要件とリポジトリ内の文書・コードだけを根拠にした。

## 18. 未実施の区別

この文書は設計案である。実装・.NETの検査・ブラウザー検査・CI・実機・実バックアップ領域・実メール・実Push・人の受入は**すべて未実施**。

## 19. 読んだ主なファイル

- `CLAUDE.md`、`.claude/skills/sem-migration/SKILL.md`
- `docs/runtime/DAILY-BACKUP-DESIGN.ja.md`、`docs/runtime/NOTIFICATION-CHANNELS-DESIGN.ja.md`、`docs/runtime/NOTIFICATION-INVENTORY.ja.md`
- `docs/ui/BACKUP-SCREEN-CONNECTION.ja.md`（1-21行）、`docs/ui/EVENT-AUDIT-CONNECTION.ja.md`（1-20・62行）
- `src/Sem.Hosting/BackupRunner.cs`、`src/Sem.Hosting/BackupRetention.cs`、`src/Sem.Hosting/BackupRestorer.cs`（該当行の grep）
- `src/Sem.Web/Runtime/BackupWorker.cs`、`BackupListService.cs`（1-40行）、`BackupManualEndpoints.cs`
- `src/Sem.Web/Runtime/EventEntryService.cs`（1-80・325-395行と grep）、`ManualNotificationService.cs`（1-60行と grep）、`EventAuditReader.cs`（1-60行）、`GlobalAuditReader.cs`（1-40行）、`BusinessMail.cs`（20-35行）
- `src/Sem.Web/Runtime/Delivery/ManualPushPlanner.cs`（1-75行）、`NotificationWorker.Mail.cs`（1-40行）、`NotificationScheduler.cs`（40-62行と grep）
- `src/Sem.Storage/Data/ApplicationDbContext.cs`（DbSet一覧と270-645行、160-260行は grep）
- `src/Sem.Storage/Models/Core/*.cs`（イベント関連のモデル宣言）、`src/Sem.Storage/Models/Runtime/Models.cs`
