# mock起点の保存基盤：旧Identity・モデル・migrationの分離

## 今回の到達点と接続しない境界

固定mockのUIへ実機能を接続する前段として、保全済み旧main `812b2784212e9015ecbbce31280e48cb0bc65e84` の保存モデルを `src/Sem.Storage` へ分離した。技術基盤は従来の.NET 10・Identity・EF Coreを維持し、独自の認証ストアにはしない。

**分離段階（PR130）では公開ホスト `Sem.Web` は未参照だった。後続の[製品接続](../auth/PRODUCT-CONNECTION.ja.md)で明示モードの参照を追加した。既定demoでは実DB・鍵・volumeへ接続せず、migration自動適用・業務保存・メール／Push workerも起動しない。** `/about` と `mock-ui-ready` のデモ版説明も変更しない。これは全機能版への切替ではない。

要件IDはF02、D01〜D05、T01・T04・T06、N01〜N03。要件正本はNotion、画面と接続順は[UI対応表](../ui/IMPLEMENTATION-MAP.ja.md)、この資料は内部実装・検証境界を記録する。旧物理モデルを最新要件へ完全対応済みと主張しない。

## 保持したもの

- `ApplicationDbContext`、`SqliteStorageInitializer`、migration関連89ファイルは元ソースのバイト列をそのまま保持（合計91ファイル）。適用済みmigrationの内容・ID・snapshotを変更しない。
- 有効migrationは**43件**。ほかに、旧ソースで既に非発見扱いだった `00000000000000_CreateIdentitySchema` のテンプレート対も保存する。ファイル対の数を有効migration数と取り違えない。
- DBモデル77型を元の31ソースからC#構文木で抽出。プロパティ・属性・継承・namespaceを維持し、同じファイルにあった業務サービス・配送・画面・起動処理を持ち込まない。未使用の `using WebPush` だけを除き、配送パッケージへの依存を作らない。
- モデル名／namespaceと既存DBのテーブル・キー・参照・制約・migration履歴を維持する。IdentityユーザーID・SecurityStamp・passkeyストア・認証失効情報を再生成しない。
- 由来・元ファイルのSHA-256・抽出後のSHA-256・migration IDは `model-provenance.json` に固定。`storage-source-checks.py` が脱落・意図しない差分を検出する。意図的にモデルを変更する際は由来を偽ってhashだけ更新せず、追加migrationと差分記録を用意する。

## 合成データによる集中検証

`dotnet run --project tests/Sem.Storage.Checks -c Release`

メモリ内SQLiteと、その場で生成・削除する合成ファイルDBだけを使う。実メールアドレス・有効なWebAuthn資格情報・実鍵は不要。

| 検証 | 確認すること |
| --- | --- |
| 新規初期化 | Identity schema Version3のモデルとsnapshot一致、43 migration適用 |
| 再初期化 | 全schema／全行の指紋が不変。ID・管理者・stamp・合成passkey・失効情報を保持 |
| 履歴のない既知baseline | 正確な既知schemaだけを採用し、最新まで更新してID・stamp・passkeyを保持 |
| 合成ファイルの隔離コピー | baselineデータ入りコピーを最新へ更新し、元ファイルのSHA-256を変更しない |
| 未知DB・未知migration・履歴欠落・schema差 | 拒否し、既存schemaとデータの指紋を変えない |

初回にmigration数の誤った期待値、テストSQLのJSON文字列の扱い、awaitを跨ぐspan比較を修正した。これらの失敗は成功へ流用せず、最終ソースで22検査を再実行している。

検証は実DBの全業務データ移行、実鍵での認証継続、物理パスキー、PostgreSQL、全業務ルールの回帰ではない。ライブラリを公開バイナリへまだ接続していないため、既存の公開readinessをDB準備済みの証拠にも使わない。

## 抽出の再現

開発用の任意の空ディレクトリへ固定旧ソースを展開してから実行する。稼働DBのパスを引数に取るツールではない。

```sh
mkdir -p /tmp/sem-old-source
# リポジトリで固定旧commitを取得済みであること
git archive 812b2784212e9015ecbbce31280e48cb0bc65e84 src/Sem.Web | tar -x -C /tmp/sem-old-source
dotnet run --project tools/Sem.ModelExtractor -- /tmp/sem-old-source/src/Sem.Web /tmp/sem-storage-extracted
python3 scripts/storage-source-checks.py
```

抽出ツールは.NET SDK同梱のRoslynを使用する。モデルと保存ファイルの再抽出が一致することもローカルで確認した。移植元の固定commitの由来は、抽出先の任意のソース内容から推測せず、上記 `git archive` の固定refを用いる。

## 次の接続

1. 独立した認証サービス登録と設定検証を用意する。`IdentitySchemaVersions.Version3`、同じIdentityユーザー型・migration assembly、永続Data Protection鍵・Cookie、公開Origin／RP／信頼プロキシの契約を合わせる。
2. 旧ログインを単独コピーせず、失効検証、セッションclaim、CSRF、Origin、入力上限、レート制限、登録途中／復旧の限定状態を必要範囲で移植する。デモ切替とlocalStorageを実認証へ使わない。
3. 隔離した合成環境で認証APIと固定mockのログインUIを接続・回帰する。実データ接続の前に保全・互換・復元の必要な検証と、デモ／実機能の分離を確認する。
4. この段階の未接続ガードを変更するPRで、公開ホストの実データ利用開始を明記する。起動すれば無条件に実DBへmigrationする変更を紛れ込ませない。

PostgreSQL切替と日次保全は要件として残すが、今回のSQLite移植で実装完了にはしない。UI資産171ファイルは変更せず、旧Razor UIや旧full一式は戻さない。

## 通知設定拡張の保存基盤（migration `AddNotificationPreferences`）

有効migrationは**44件**（上記の「43件」は分離時点。以後 `model-provenance.json` の `postBaselineChanges` に差分を記録する）。この変更は列・表の追加だけで、アプリの挙動（Reader／Service／Worker／UI）は変えない。利用する実装は後続PR。

| 追加 | 内容 |
| --- | --- |
| 表 `UserNotificationPreferences` | 利用者ごとの任意通知のオプトアウト。`UserId`（主キー・`AspNetUsers`へRestrict）、`ManualPushOptedOut`、`DailyDigestOptedOut`、`Version`（>0。本人変更のたびに+1）、`ChangedAt`。`PartStartPreferences` に合わせ版・時刻は `long`。 |
| 列 `ManualNotificationOperations.PushMode` | `Off`／`On`／`Forced`（CHECK）。既定・既存行は `On`（従来もゲート付きでPushを要求していた実態）。受付後に変わらない行の一部。 |
| 列 `ManualNotificationOperations.ForceReason` | `Forced` のときだけ必須（trim後1〜200字）、それ以外はNULL（CHECK）。強制送信は全体管理者・担当管理者が指定でき、実行理由を証跡として残す。監査は kind＋id のみの方針なので、理由の本文はこの操作行にだけ保存する。200字の上限は暫定。 |
| 列 `ServiceSettings.DeliveryRetentionDays` | 送信記録の保持日数。既定・既存行は90。`-1`以上の整数（`-1`＝無制限・削除しない、`0`＝残さない・完了後すぐ削除対象、`1`以上＝その日数。上限なし、CHECK `>= -1`）。 |

- **行なし＝受信**：オプトアウト方式。`UserNotificationPreferences` は既存利用者へ行を作らず、行がなければ任意通知のPushも日次ダイジェストも受け取る。
- **保持対象（削除ジョブは実装済み）**：完了して期限が過ぎた送信記録（開催・準備・開始通知のPush配信、任意通知のPush配信、登録・解除メール、日次ダイジェスト）の行を、`NotificationWorker.Retention.cs` が1時間に1回・各表500件まで削除する（[詳細](../ui/NOTIFICATION-RETENTION-CONNECTION.ja.md)）。保持日数の保存API／管理UIは後続PR。
- **重複送信防止のキーは残す**：操作・受付・予約・`DailyDigestRuns`・監査などは保持日数で消さない。`0`（残さない）でも、期限内の行と未完了の行は消さないので、予約・開始通知・日次ダイジェストの照合が行を作り直して再送することはない。
- 検査：`tests/Sem.Storage.Checks` が直前migration（`AddEventIcon`）の隔離合成DBを更新し、追加分以外のschema（索引・CHECK・FK）と全表の既存列の行が一致すること、各CHECKと既定値、FK Restrict、既存形のEF INSERTで `PushMode` が `On` になることを確認する。比較は行の順序に依存しない。`scripts/storage-source-checks.py` はmigration内容と差分記録を検査する。

## 監査の変更内容列（migration `AddAuditDetail`。N04の第1段階）

有効migrationは**45件**。この変更は列の追加だけで、アプリの書込み（各サービスが `Audits` へ入れる値）は変えない。`model-provenance.json` の `postBaselineChanges` に差分を記録し、適用済みmigrationと既存の由来は変更していない。

| 追加 | 内容 |
| --- | --- |
| 列 `Audits.Detail` | nullable TEXT。NULL か 長さ1〜1000（CHECK `CK_Audit_Detail`）。既存行は NULL。サーバーが組み立てた、秘密・メール・私的回答・自由コメント本文を含まない短い要約だけを入れる列。 |

- **書込み**：この変更（第1段階）自体は列と読取だけ。その後、第2〜5段階でイベント管理操作（フェーズ・概要・担当管理者・タイムテーブル〔インポート含む〕・設問・登録解除／観覧申込み削除・コメント削除・プリセット・プロフィール設問・イベント作成・システムテーマ）のサービスが、サーバー組立の短い要約を `Detail` へ書く（migrationなし）。**認証・招待・パスキー・復旧・権限などの認証系、サイト設定・通知・Push・受付・進行・利用者本人の操作は、秘密・メール・私的回答を扱いうるため意図的に書かない**（理由は [イベント監査ログ閲覧の接続](../ui/EVENT-AUDIT-CONNECTION.ja.md)）。人の受入・実機・実volumeは未実施。
- 検査：`tests/Sem.Storage.Checks` が直前migration（`AddNotificationPreferences`）の隔離合成DBを更新し、`Audits` の追加列とCHECK以外のschema・全表の既存列の行が一致すること、既存行が NULL であること、CHECK（空文字・1001字を拒否、1・1000字を許可）、既存形のEF INSERTで NULL になることを確認する。`scripts/storage-source-checks.py` はmigration内容と差分記録を検査する。

## バックアップ時刻設定の表（migration `AddBackupSchedule`。日次バックアップPR3）

有効migrationは**46件**。この変更は**表の追加だけ**で、既存の表・列・行は変更しない（既存DBへ行も作らない。行なし＝既定の03:30 JST）。`model-provenance.json` の `postBaselineChanges` に差分を記録し、適用済みmigrationと既存の由来は変更していない。設計は [日次バックアップ設計書](../runtime/DAILY-BACKUP-DESIGN.ja.md) 4章、API・監査は [接続](../ui/BACKUP-SCHEDULE-CONNECTION.ja.md)。

| 追加 | 内容 |
| --- | --- |
| 表 `BackupSchedules` | 唯一の行（CHECK `Id = 1`）。`TimeOfDayMinutesJst`（JSTの0時からの分。CHECK `0〜1439`）、`Version`（CHECK `> 0`。同時更新の照合に使う並行トークン）、`UpdatedAt`（UNIX秒。CHECK `>= 0`）、`UpdatedBy`（最後に保存した全体管理者。`AspNetUsers` へ Restrict。索引 `IX_BackupSchedules_UpdatedBy`）。 |

- **行なし＝既定**：行が無い・読めないときは 03:30 JST。サイト設定（`ServiceSettings`）とは別表（版を競合させない）。
- 検査：`tests/Sem.Storage.Checks` が直前migration（`AddAuditDetail`）の隔離合成DBを更新し、増えたのが表 `BackupSchedules` とその索引だけで、既存のschema・全表の行・FKが一致すること、各CHECK・主キー・FK Restrict、EF経由の既定、再初期化での不変を確認する。

## 代理の回答更新の通知種別（migration `AddProxyAnswersNotificationKind`。代理登録の設計書 PR④）

有効migrationは**47件**。この変更は `BusinessNotifications.Kind` のCHECK（`CK_BusinessNotifications_Kind`）の許可値に `Answers` を足すだけ（`Register／Release` → `Register／Release／Answers`）で、列・既存行・索引・他のCHECK・FKは変更しない。`model-provenance.json` の `postBaselineChanges` に差分を記録し、適用済みmigrationと既存の由来は変更していない。理由と使い方は [代理登録・代理の回答更新の設計書](../ui/PROXY-REGISTRATION-DESIGN.ja.md) 3.2・6.3、API・通知は [接続](../ui/PROXY-REGISTRATION-CONNECTION.ja.md)。

| 変更 | 内容 |
| --- | --- |
| CHECK `CK_BusinessNotifications_Kind` | `"Kind" IN ('Register','Release','Answers')`。管理者による代理の回答更新の本人宛メールを、操作記録（`RegistrationOperations.Kind=Answers`）と同じ語で積むため。送信側が操作記録の `Kind` との一致を再確認する不変条件をそのまま保つ。 |

- **SQLiteでは表の作り直し**：EF Core の `DropCheckConstraint`／`AddCheckConstraint` は SQLite では表の再構築になる。行・索引（3件）・他のCHECK（`Status`・`Attempts`・`Claim` 等）・FK・主キーは保たれるが、**物理的な列の並びは名前順になる**（アプリは列名で読み書きするため影響なし）。migrationは EF の操作だけで、生SQL・PRAGMA・SQLite固有の新しい構文は使っていない（PostgreSQLでは `ALTER TABLE … DROP/ADD CONSTRAINT`）。
- **Down**：CHECKを `Register／Release` へ戻す。`Kind=Answers` の行が残っていると失敗するため、戻す場合は先に該当行の扱いを決める。
- 生成：`dotnet ef` ツールが使えない環境のため、キャッシュ済みの `Microsoft.EntityFrameworkCore.Design` 10.0.12 の `IMigrationsScaffolder` を一時のコンソールから呼んで生成した（`dotnet ef migrations add` と同じ部品。snapshotの差分は1行）。
- 検査：`tests/Sem.Storage.Checks` が直前migration（`AddBackupSchedule`）の隔離合成DBへ `SessionEvents`・フェーズ・操作記録・通知3行（Pending／Sent／Sending）を入れて更新し、更新前は `Answers` が拒否されること、更新後に表・索引の集合、`BusinessNotifications` 以外のschema、索引の定義、他のCHECK、列の集合と全行、FK（違反なし・integrity ok）が一致すること、`Answers` が受け付けられ他の値は拒否されること、EF経由の挿入、再初期化での不変を確認する。`storage-source-checks.py` はmigrationがCHECKの置換だけであること（禁止操作・生SQLなし）を確認する。
- **実DB・PostgreSQLへの適用は未実施**（合成の一時SQLiteだけ）。

## 本人による登録の取り消しの許可設定（migration `AddEventSelfReleaseSetting`）

有効migrationは**48件**。この変更は `SessionEvents` へ列 `SelfReleaseAllowed` を足すだけで、既存の表・列・行・索引・CHECK・FKは変更しない。`model-provenance.json` の `postBaselineChanges` に差分を記録し（変更したモデルファイルは `Models/Core/CoreModels.cs`）、適用済みmigrationと既存の由来は変更していない。理由とAPI・UIは [本人による登録の取り消しとイベントごとの許可設定](../ui/EVENT-SELF-RELEASE-CONNECTION.ja.md)。

| 追加 | 内容 |
| --- | --- |
| 列 `SessionEvents.SelfReleaseAllowed` | `INTEGER NOT NULL DEFAULT 0`（EFでは `bool`）。本人による登録の取り消し（`POST /api/ui/events/{id}/my-releases`）をこのイベントで許可するか。管理者がイベントごとに設定する（オーナー決定）。**既定は 0＝許可しない**（採用mockの「登録後のキャンセルは運営へご相談ください」と同じ扱い）。 |

- **既存のイベントは 0（許可しない）**：migrationは列の既定値で埋めるだけで、行の書換え（`UpdateData`・生SQL）はしない。既存行の `RowVersion` も変わらない。新規イベントも、列を指定しない挿入・EF経由のどちらでも 0。
- **表の作り直しをしない**：`ALTER TABLE ADD COLUMN` だけ（SQLite）。CHECK制約（`IN (0,1)`）は、SQLiteでは表の作り直しになるため付けない（値は製品が bool としてだけ読み書きする）。`HasDefaultValue` も使わない（CLRの既定 false と列の既定 0 が一致する）。
- **Down**：列を削除する。
- 生成：`dotnet ef` ツールが使えない環境のため、キャッシュ済みの `Microsoft.EntityFrameworkCore.Design` 10.0.12 の `IMigrationsScaffolder` を一時のコンソールから呼んで生成した（前例どおり。snapshotの差分は列の追加1か所）。
- 検査：`tests/Sem.Storage.Checks` が直前migration（`AddProxyAnswersNotificationKind`）の隔離合成DBへイベント2行・フェーズ・担当管理者・監査を入れて更新し、表・索引の集合、`SessionEvents` 以外のschema、`SessionEvents` の変更が列の追加だけであること、既存の列の定義、全表の既存列の行、FK（違反なし・integrity ok）が一致し、既存イベントが 0・版が不変、NULLを拒否、新規作成（生SQL・EF）が 0、EFで読めること、再初期化での不変を確認する。`storage-source-checks.py` はmigrationが列の追加だけであること（禁止操作・生SQL・CHECK・`defaultValue: true` なし）を確認する。
- **実DB・PostgreSQLへの適用は未実施**（合成の一時SQLiteだけ）。

## メール設定の表（migration `AddMailSettings`。メール設定のWeb UI化 ①）

有効migrationは**49件**（当時）。この変更は**表の追加だけ**で、既存の表・列・行・索引・CHECK・FKは変更しない（既存DBへ行も作らない。行なし＝未設定）。`model-provenance.json` の `postBaselineChanges` に差分を記録し（変更したモデルファイルは `Models/Core/CoreModels.cs`・`Data/ApplicationDbContext.cs`）、適用済みmigrationと既存の由来は変更していない。設計は [メール設定のWeb UI化](../runtime/MAIL-SETTINGS-WEB-DESIGN.ja.md) 3.2・10章。**送信経路は変えていない**（どのコードも新表を読まない。送信器の動的化は②）。

| 追加 | 内容 |
| --- | --- |
| 表 `MailSettingsRevisions` | SMTP設定の改訂（追記で積む）。`Id`（GUID 36字）、`Host`（1〜253字）、`Port`（CHECK `587／465／2525`）、`Security`（CHECK `0／1`＝StartTls／SslOnConnect）、`Username`（1〜256字かNULL）、`ProtectedPassword`（**BLOB**。Data Protection 目的 `SEM.MailSettings.v1` の `Protect(byte[])` の出力。CHECK で BLOB型・長さ36〜8192・保護済みペイロードの先頭 `09F0C9F0` を要求し、**平文の列は無い**）、`FromAddress`（3〜254字）、`FromDisplayName`（1〜64字）、`CreatedAt`・`CreatedBy`、`VerifiedAt`・`VerifiedBy`（両方NULLか両方非NULL）、`State`（`Draft／Verified／Superseded`）、`RowVersion`（`> 0`・並行トークン）。`Username` と `ProtectedPassword` は両方NULLか両方非NULL。作成者・検証者は `AspNetUsers` へ Restrict（索引 `IX_MailSettingsRevisions_CreatedBy`・`_VerifiedBy`）。 |
| 表 `MailSettingsState` | 唯一の行（CHECK `Id = 1`）。`ActiveRevisionId`・`PreviousRevisionId`（`MailSettingsRevisions` へ Restrict。直前は有効があるときだけで有効と異なる）、`Epoch`（`> 0`・並行トークン。切替ごとに+1）、`ChangedAt`（`>= 0`）、`ChangedBy`（`AspNetUsers` へ Restrict）。索引 `IX_MailSettingsState_ActiveRevisionId`・`_PreviousRevisionId`・`_ChangedBy`。 |

- 分類台帳は `kinds=["create-index","create-table"]`・`authSafe=true`・`autoCandidate=true`、`class` は QMIG2 に従い `manual`。
- **Down**：2表を削除する（保存済みの設定も消える）。
- 生成：`dotnet ef` ツールが使えない環境のため、キャッシュ済みの `Microsoft.EntityFrameworkCore.Design` 10.0.12 の `IMigrationsScaffolder` を一時のコンソールから呼んで生成した（前例どおり。Identity スキーマ Version3 をアプリのサービスとして渡し、passkey表を含む snapshot との差分が2表と索引だけであることを確認。snapshotの差分は追加だけ）。
- 検査：`tests/Sem.Storage.Checks` が直前migration（`AddEventSelfReleaseSetting`）の隔離合成DBを更新し、増えたのが2表と索引5件だけで既存のschema・全表の行・FKが一致すること、各CHECK・主キー・FK Restrict、列の型（`ProtectedPassword` だけが BLOB・平文の秘密列なし）、文字列や平文のバイト列のパスワードを拒否すること、EF経由の保存と同じ目的の保護器での復元・別の鍵では復元できないこと、**使い捨て鍵で保護した合成の秘密値がDBの全表・全列とDBファイルのバイト列に平文で出ないこと**、再初期化での不変を確認する。`storage-source-checks.py` はmigrationが表と索引の追加だけであること（禁止操作・生SQL・Cascadeなし）、送信経路のファイルが新表を参照しないことを確認する。
- **実DB・実鍵・PostgreSQLへの適用は未実施**（合成の一時SQLiteだけ）。

## migration分類台帳（自動適用の設計 PR①）

[設計](../runtime/MIGRATION-AUTOMATION-DESIGN.ja.md) 2.4 の `src/Sem.Hosting/migration-classes.json` を置いた。**実行時の挙動は変えない**（PR①の時点ではどのコードも台帳を読まなかった。PR②で台帳を `Sem.Hosting` の埋め込みリソースにし、適用コア `MigrationApplier` が読む〔[MIGRATION-APPLY-CORE](../runtime/MIGRATION-APPLY-CORE.ja.md)〕。起動経路・CLI・Webへの接続は後続PR）。適用済みmigration・`model-provenance.json` の由来は変えていない。

- 有効migration 49件を ID 昇順で全件載せる。既存の49件（`AddMailSettings` まで）の区分（`class`）は QMIG2 により全件 `manual` で固定。`AddNotificationPreferences` 以降の6件（設計書の「4件」は `AddEventSelfReleaseSetting`・`AddMailSettings` の追加前の数）は `autoCandidate: true` と記録として注記しただけで、区分は変えない。以後の migration に `autoCandidate` は付けない。
- 各項目：`kinds`（`Up()` から検出した操作の種類）、`rebuildTables`（SQLiteで表が作り直される既存表）、`authSafe`（`AspNet*` 表を変更しない。FKの参照先は変更に数えない）、`sha256`（`<id>.cs` のバイト列。`.Designer.cs` は含めない）。`[Migration]` 属性の無い旧ファイル `00000000000000_CreateIdentitySchema` は有効一覧にないため対象外（`unregisteredFiles`）。
- `scripts/storage-source-checks.py`（部品は `scripts/migration_class_lib.py`）が、台帳と有効migrationの全件一致、hash一致、宣言と `Up()` の整合、区分の方針（既存49件は `manual`。以後の `auto` は検査が許す場合だけで、慎重を期して `manual` にするのは可）を検査する。検査は許す操作の一覧方式で、`auto` は表の追加・NULL可／既定値ありの列の追加・index・CHECK の追加／拡大だけ。一覧にない操作、`migrationBuilder` の認識できない使い方（別名・helper への受け渡し・呼び出し以外の参照）、補間文字列、静的に読めない引数（位置引数、リテラルでない表名・`unique`）、既存の表への一意 index、禁止操作（`DropTable`・`DropColumn`・`RenameColumn`・`RenameTable`・`AlterColumn`・`Sql(`・`PRAGMA`・データ変更・NOT NULLで既定値なしの列追加・CHECKの縮小・認証表の変更）は `manual` になる。一覧外の操作や禁止語を含む合成migrationで失敗することもセルフテストする。
- 新しいmigrationを足すときは `/sem-migration` の手順3aで台帳へ項目を足す。`auto` と書けるのは `python3 scripts/migration_class_lib.py <ID>` が `auto` を出す場合だけで、最初の `auto` は適用前バックアップの保持（[更新の流れの見直し](../runtime/MIGRATION-UPDATE-FLOW-REDESIGN.ja.md) 3.1）の後に限る（`storage-source-checks.py` が強制する）。

## 日次ダイジェストの送信時刻（migration `AddDailyDigestHour`。T50）

有効migrationは**50件**（当時）。既存の表 `ServiceSettings` へ列 `DailyDigestHourJst`（INTEGER NOT NULL・既定8・CHECK `CK_ServiceSettings_DailyDigestHourJst` で0〜23）を足しただけで、既存行は既定の8時（JST）になり、動作は変わらない（前例：`DeliveryRetentionDays`）。`model-provenance.json` の `postBaselineChanges` に差分を記録した（変更したモデルファイルは `Models/Core/CoreModels.cs`・`Data/ApplicationDbContext.cs`）。分類台帳には `manual` で足した（`autoCandidate` は付けない）。

- 生成：`dotnet ef`（ツール 10.0.16）を、Identity スキーマ Version3 を渡す一時の設計時ファクトリー（リポジトリには入れない）で呼んで生成した。
- 使い方：日次ダイジェストの作成（`DailyDigestPlanner`）が、周期ごとに `ServiceSettings.DailyDigestHourJst`（行がなければ8）を読み、その時刻以降に前日分を作る。送信予定（`Due`）は作成時点の設定で固定する。**変更する画面・APIはこの変更に含めない**（次のPR）。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DBを更新し、既存行が8になること・範囲外の拒否・他の表の行とFKの不変）、`tests/Sem.Notification.Checks`（送信時刻を変えたときの対象日と送信予定）。実DBへの適用は未実施。

## 通知のメール／Push独立有効化と既定値（migration `AddNotificationSettings`。T64-1）

有効migrationは**51件**。この変更は**表の追加だけ**で、既存の表・列・行・索引・CHECK・FKは変更しない（既存DBへ行も作らない。行なし＝既定値／設定なし）。設計は [NOTIFICATION-CHANNELS-DESIGN.ja.md](../runtime/NOTIFICATION-CHANNELS-DESIGN.ja.md)（要件F13・Q20=A）。`model-provenance.json` の `postBaselineChanges` に差分を記録した（変更したモデルファイルは `Models/Core/PartStartPreferences.cs`・`Data/ApplicationDbContext.cs`。モデルは `models` 一覧へ2件を追記）。分類台帳へは `manual` で足した（`auto` へ上げる別承認は未実施）。

| 追加 | 内容 |
| --- | --- |
| `UserEventNotificationDefaults` | 主キー `UserId`。利用者ごとの「イベントの既定」。`PushOpening`・`PushPreparation`・`PushPartStart`・`MailOpening`・`MailPreparation`・`MailPartStart`（INTEGER NOT NULL。0／1）、`Version`（>0）、`ChangedAt`。FK `UserId`→`AspNetUsers`（Restrict）。 |
| `EventNotificationSettings` | 主キー `EventId, UserId`。イベント×利用者の同じ6つの値、`Version`（>0）、`ChangedAt`、`CopiedFromDefaultAt`（NULL可。NULLか正。既定をコピーした時刻）。FK `EventId`→`SessionEvents`・`UserId`→`AspNetUsers`（Restrict）。索引 `IX_EventNotificationSettings_UserId`。 |

- 削除の挙動：どちらも Restrict（`PartStartPreferences`・`UserNotificationPreferences` と同じ）。利用者・イベントは物理削除せず、本人の選択を巻き込んで消さない。
- 既定値（Push＝開催ON・準備ON・開始OFF／メール＝3種類ともOFF）は**表のDEFAULTにせず**、コードの1か所（`NotificationDefaults`。`Runtime/NotificationSettingsService.cs`）に置く。行は保存時・遅延コピー時に値を明示して作る。
- 使い方：本人の既定の読み書き（`GET/POST /api/ui/notification-defaults`。実認証モードだけ。版による条件付き更新）。イベント単位は、初めて読むときに本人の現在の既定をコピーする遅延コピーと、「デフォルトに戻す」のサービス関数まで（画面・イベント作成時のコピーは T62／T65）。開催・準備のPush宛先判定（`NotificationScheduler.RecipientsAsync`）は、本人の行があり該当のPushがOFFの人を除く。行がなければ現在の規則のまま（判定は行を作らない）。開始通知は曲ごとの本人の設定を優先したまま変えない。メール配信はこの変更に含めない（T64-2）。
- 生成：`dotnet ef`（ツール 10.0.16）を、Identity スキーマ Version3 を渡す一時の設計時ファクトリー（リポジトリには入れない）で呼んで生成した。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DBを更新し、既存schema・行・FKの不変、2表と索引だけの追加、CHECK・主キー・FK・Restrict）、`tests/Sem.EventAdmin.Checks`（読み書き・権限・版競合・他人の設定が読めない・遅延コピー・デフォルトに戻す・巻き戻し）、`tests/Sem.Notification.Checks`（宛先判定への反映・既存動作の維持）。実DBへの適用は未実施。

## 開催・準備・開始のメール配信（migration `AddNotificationMailDelivery`。T64-2）

有効migrationは**52件**。この変更は**表の追加だけ**で、既存の表・列・行・索引・CHECK・FKは変更しない（既存DBへ行も作らない＝既存イベント・既存利用者へはメールを送らない）。設計は [NOTIFICATION-CHANNELS-DESIGN.ja.md](../runtime/NOTIFICATION-CHANNELS-DESIGN.ja.md)。`model-provenance.json` の `postBaselineChanges` に差分を記録した（変更したモデルファイルは `Models/Core/PartStartPreferences.cs`・`Data/ApplicationDbContext.cs`。モデルは `models` 一覧へ1件を追記）。分類台帳へは `manual` で足した（`auto` へ上げる別承認は未実施）。

| 追加 | 内容 |
| --- | --- |
| `EventMailDeliveries` | 主キー `Id`（`EventId, EntryId, UserId` から決まるハッシュ）。`EventId`・`EntryId`（`opening`／`prep:{partId}`／`start:{partId}`）・`Kind`（`OpeningReminder`／`SongPreparation`／`PartStart`）・`UserId`・`SourceFingerprint`・`RuleVersion`（>0）・`Due`・`Expires`・`Status`（`Pending`／`Sending`／`Sent`／`Cancelled`／`Failed`）・`Attempts`（0〜5）・`Claim`・`LeaseUntil`・`SentAt`・`Error`（固定語）。**宛先メール・件名・本文は持たない**（送信時点の本人の確認済みアドレスへ送る）。FK `EventId`→`SessionEvents`・`UserId`→`AspNetUsers`（Restrict）。索引：`(EventId, EntryId, UserId)` 一意（同じ人・同じ通知は一度だけ）・`(Status, Due)`・`UserId`。CHECK：Status／Kindの許可値、Version・Attemptsの範囲、`Sending` のときだけ `Claim`・`LeaseUntil`、`Sent` のときだけ `SentAt`。 |

- 使い方：`NotificationScheduler`（開催・準備）と `StartNotificationScheduler`（開始）が、Pushと同じ判断で配信行を作り、`NotificationWorker`（`NotificationWorker.EventMail.cs`）が登録・解除メールと同じ流儀（claim／lease／再確認／再試行／期限切れ）で `ISemEmailSender` へ送る。宛先は「管理者の `EventPushRule` がON（開始は曲ごとの本人の指定）」かつ「本人の `EventNotificationSettings` の該当メールがON」かつ「有効・メール確認済みでアドレスがある利用者」。行がない人には送らない（メール既定OFF）。送信直前にも同じ条件を再確認する。
- 期限：開催＝期日＋60分（開場／開始より後にしない）・準備＝期日＋10分・開始＝実開始＋5分（Pushと同じ。期限を過ぎたら送らず `Cancelled`＝`Expired`）。保持日数による削除は他の送信記録と同じ（完了状態かつ `Expires` 超過）。
- 分類：`EventSnapshotCatalog` では送信記録（`Sent`）に分類し、イベントのロールバックでは戻さない。バックアップの復元（`BackupRestorer.Adjust`）では、未送信（Pending・Sending）を `Cancelled` にして復元後に送らない。
- 生成：`dotnet ef`（ツール 10.0.16）を、Identity スキーマ Version3 を渡す一時の設計時ファクトリー（リポジトリには入れない）で呼んで生成した。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DBを更新し、既存schema・行・FKの不変、1表と索引3件だけの追加、CHECK・一意索引・FK・Restrict）、`tests/Sem.Notification.Checks`（`EventMailChecks`：宛先判定・重複送信防止・送信直前の再確認・再試行と期限・本文の個人情報・保持日数・既存配信の不変）、`tests/Sem.Hosting.Checks`（分類・復元の抑止）。実DBへの適用・実メールの送信は未実施。

## イベント単位ロールバックの実行記録（migration `AddEventRollbackOperations`。T57 PR③b）

有効migrationは**53件**。この変更は**表の追加だけ**で、既存の表・列・行・索引・CHECK・FKは変更しない（既存DBへ行も作らない）。設計は [EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md](../runtime/EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md) 5章。**この変更ではどのコードも新しい表を読み書きしない**（実行API・サービスは PR③c）。`model-provenance.json` の `postBaselineChanges` に差分を記録した（変更したモデルファイルは `Models/Core/CoreModels.cs`・`Data/ApplicationDbContext.cs`。モデルは `models` 一覧へ2件を追記）。分類台帳へは `manual` で足した（利用者回答 Q29=A。`auto` へ上げる別承認は未実施）。

| 追加 | 内容 |
| --- | --- |
| `EventRollbackOperations` | 実行1回＝1行。主キー `Id`（`erb:`＋64文字）。`EventId`（SessionEvents）・`ActorId`（AspNetUsers）・`RequestHash`・`SnapshotId`（32文字）・`SnapshotKind`（`auto`／`manual`／`prerb`）・`SnapshotAt`・`PreRollbackSnapshotId`・`PreRollbackAt`・`PreviewFingerprint`・`Reason`（1〜200字）・`AffectedUsers`・`NotificationState`（`Unconnected`／`Queued`／`NotRequired`。既定 `Unconnected`）・`AcceptedAt`・`ResultJson`（妥当なJSONで16384字以内）。索引：`EventId+AcceptedAt`・`ActorId` |
| `EventRollbackAffectedUsers` | 参加登録が変わった人。主キー `OperationId+UserId`。`Change`（`added`／`removed`／`changed`）・`UserStatus`（`active`／`disabled`）・`ChangeHash`（64文字）・`NoticeState`（`Pending`／`Skipped`／`Queued`。既定 `Pending`）。索引：`UserId` |

- 削除：FK はすべて Restrict（Cascade／SetNull なし）。両表とも操作記録なので保持日数による削除の対象にしない。
- 分類：`EventSnapshotCatalog.Excluded` へ2表を足し、イベントのロールバックでは戻さない（戻すと冪等キーと履歴が壊れる）。`BackupRestorer.Adjust` は送信待ちを持たないため変更しない。
- 生成：`dotnet ef`（ツール 10.0.16）を、Identity スキーマ Version3 を渡す一時の設計時ファクトリー（リポジトリには入れない）で呼んで生成した。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DBを更新し、既存schema・行・FKの不変、2表と索引3件だけの追加、各CHECK・主キー・FK・Restrict・既定値）、`scripts/storage-source-checks.py`（Up／Downの内容・新表を読み書きするコードが無いこと）、`tests/Sem.Hosting.Checks`（分類の網羅）。実DBへの適用は未実施。

## ロールバック後の知らせのメール配信（migration `AddEventRollbackMails`。T57 PR⑤）

有効migrationは**54件**。この変更は**表の追加だけ**で、既存の表・列・行・索引・CHECK・FKは変更しない（既存DBへ行も作らない）。設計は [EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md](../runtime/EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md) 8章・[EVENT-BACKUP-ROLLBACK-DESIGN.ja.md](../runtime/EVENT-BACKUP-ROLLBACK-DESIGN.ja.md) 9・10.2章。`model-provenance.json` の `postBaselineChanges` に差分を記録した（変更したモデルファイルは `Models/Core/CoreModels.cs`・`Data/ApplicationDbContext.cs`。モデルは `models` 一覧へ1件を追記）。分類台帳へは `manual` で足した（利用者回答 Q29=A。`autoCandidate` なし。`auto` へ上げる別承認は未実施）。

| 追加 | 内容 |
| --- | --- |
| `EventRollbackMails` | ロールバック後の参加登録変更の知らせのメール配信。主キー `Id`（64文字。`(OperationId, UserId)` から決まる）。`OperationId`（EventRollbackOperations）・`EventId`（SessionEvents）・`UserId`（AspNetUsers）・`ChangedAt`（実行の時刻＝本文の日時）・`Due`・`Expires`（実行から24時間）・`Status`（`Pending`／`Sending`／`Sent`／`Cancelled`／`Failed`）・`Attempts`（0〜5）・`Claim`・`LeaseUntil`・`SentAt`・`Error`（固定語だけ）。**宛先メール・件名・本文・理由・操作者は持たない**（送信時点の本人の確認済みアドレスへ、固定文＋イベント名＋日時だけで組み立てる）。索引：`OperationId+UserId`（一意。同じ実行・同じ人へは一度だけ）・`Status+Due`・`EventId`・`UserId` |

- 削除：FK はすべて Restrict（Cascade／SetNull なし）。送信記録なので、保持日数による削除（`ServiceSettings.DeliveryRetentionDays`。完了状態かつ `Expires` が cutoff 以前の行だけ、500件まで）の対象にする。操作記録（EventRollbackOperations）は消さない。
- 分類：`EventSnapshotCatalog` では送信記録（`Sent`）に分類し、イベントのロールバックでは戻さない。バックアップの復元（`BackupRestorer.Adjust`）では、未送信（Pending・Sending）を `Cancelled` にして復元後に送らない。
- 作る側：`EventRollbackRunner`（Sem.Hosting）が、ロールバックの実行トランザクションの中の SAVEPOINT で、受信箱・強制Push（`EventRollbackNotice`）と一緒にこの表の行を作る。知らせの作成だけが失敗したら SAVEPOINT へ戻し、実行は成功のまま `NotificationState`＝`Unconnected`・`NoticeState`＝`Pending` を残す（送られていない）。送る側は `NotificationWorker.RollbackMail.cs`（本人のオプトアウト・全体スイッチを見ない強制）。
- 生成：`dotnet ef`（ツール 10.0.16）を、Identity スキーマ Version3 を渡す一時の設計時ファクトリー（リポジトリには入れない）で呼んで生成した。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DBを更新し、既存schema・行・FKの不変、1表と索引4件だけの追加、各CHECK・一意索引・FK・Restrict、宛先・本文の列を持たないこと）、`scripts/storage-source-checks.py`、`tests/Sem.Notification.Checks`・`tests/Sem.EventAdmin.Checks`・`tests/Sem.Hosting.Checks`（宛先・強制・重複防止・再試行と期限・復元での取消・保持日数削除・本文）。実DBへの適用・実メール・実Pushの送信は未実施。

## メール文面テンプレートの保存表（migration `AddMailTemplates`。T30 第3段 ③-1）

有効migrationは**55件**。この変更は**表の追加だけ**で、既存の表・列・行・索引・CHECK・FKは変更しない（既存DBへ行も作らない。行なし＝既定文面・サービス名 SEM・署名なし）。設計は [MAIL-TEMPLATE-STORAGE-DESIGN.ja.md](../runtime/MAIL-TEMPLATE-STORAGE-DESIGN.ja.md) 1章（利用者回答 Q37=B）。`model-provenance.json` の `postBaselineChanges` に差分を記録した（変更したモデルファイルは `Models/Core/CoreModels.cs`・`Data/ApplicationDbContext.cs`。モデルは `models` 一覧へ2件を追記）。分類台帳へは `manual` で足した（利用者回答 Q29=A。`autoCandidate` なし。`auto` へ上げる別承認は未実施）。この段は保存モデルだけで、読み書きするコード（Store・API・送信ワーカーの読み出し）は後続の段（③-2・③-3）。

| 追加 | 内容 |
| --- | --- |
| `MailTemplates` | 業務通知の文面テンプレート。種類IDごとに1行・履歴なし。主キー `KindId`（最大64。CHECK は**形式のみ**：先頭 a-z・`a-z0-9._` のみ。許可リストはコードの `MailTemplateCatalog`）。`SubjectTemplate`・`BodyTemplate`（両方NULL＝既定文面。片方だけは不可。件名1〜120字・本文1〜4000字）、`Version`（楽観排他の同時実行トークン。1以上）、`UpdatedAt`（0以上）、`UpdatedBy`（AspNetUsers へ Restrict）。「既定に戻す」は行を消さず件名・本文を NULL にして版を+1する（削除すると版が0へ戻り、古い版での保存が他人の内容を黙って上書きするため） |
| `MailTemplateSettings` | 文面の共通項目。`Id`＝1の唯一の行（CHECK）。`ServiceName`（既定 `SEM`・1〜30字）、`Signature`（既定 空・200字以内）、`Version`・`UpdatedAt`・`UpdatedBy`（同上） |

- 索引：`IX_MailTemplates_UpdatedBy`・`IX_MailTemplateSettings_UpdatedBy`（FK。EF が作る）。
- 削除：FK はすべて Restrict（Cascade／SetNull なし）。送信記録ではなく設定なので、保持日数による削除の対象にしない（`NotificationWorker.Retention.cs` の「消さないもの」に注記した）。
- 分類：`EventSnapshotCatalog.Excluded` へ2表を `Site`（サイト全体の設定）として足し、イベント単位のスナップショットの対象外にした。`BackupRestorer` は変更しない（DB全体を置き換えるので新表も一緒に戻り、文面の表は送信待ちを持たない）。
- 生成：`dotnet ef`（ツール 10.0.16）を、Identity スキーマ Version3 を渡す一時の設計時ファクトリー（リポジトリには入れない）で呼んで生成した。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DBを更新し、既存schema・行・FKの不変、2表と索引2件だけの追加、KindId形式・件名と本文のNULLの対・長さ・版のCHECK、主キー・重複拒否、FK・Restrict、共通項目の既定値と Id=1、既定に戻す＝NULL化＋版+1の表現）、`scripts/storage-source-checks.py`（Up／Downの内容）、`tests/Sem.Hosting.Checks`（分類の網羅）。実DBへの適用は未実施（manual のため運用者が手動で行う）。

## 任意通知のメール送付の保存モデル（migration `AddManualNotificationMail`。T58 PR-1）

有効migrationは**56件**。この変更は**新表2つの追加**と、`UserNotificationPreferences` への**既定0の列1つ**の追加で、既存の行・値は変更しない（既存DBへ行も作らない。`ManualMailOptedIn` は既存の行も0＝受け取らない）。設計は [MANUAL-NOTIFICATION-MAIL-DESIGN.ja.md](../runtime/MANUAL-NOTIFICATION-MAIL-DESIGN.ja.md) 3章・4.2（利用者回答 Q41=A）。`model-provenance.json` の `postBaselineChanges` に差分を記録した（変更したモデルファイルは `Models/Core/ManualNotifications.cs`・`Models/Core/PartStartPreferences.cs`・`Data/ApplicationDbContext.cs`。モデルは `models` 一覧へ2件を追記）。分類台帳へは `manual` で足した（利用者回答 Q29=A。`autoCandidate` なし）。

| 追加 | 内容 |
| --- | --- |
| `ManualNotificationMailAdmissions` | 任意通知でメールを選んだ操作ごとの受付記録（1操作1行・保持日数では消さない）。主キー `OperationId`（`ManualNotificationOperations(Id)` へ Restrict・CHECK で `mno:` だけ）。`Mode`（`On`／`Forced`。`Forced` は T59 のために先に許可）、`AcceptedAt`（0以上）、`ExpiresAt`（`AcceptedAt` より後。運用は受付から24時間） |
| `ManualNotificationMailDeliveries` | 宛先ごとの配信行（保持日数で消す）。主キー `RecipientId`（`ManualNotificationRecipients(Id)` へ Restrict。主キーなので同じ宛先へ二重に行を作れない）。`Due`・`Expires`・`Status`（`Pending`／`Sending`／`Sent`／`Cancelled`／`Failed`）・`Attempts`（0〜5）・`Claim`・`LeaseUntil`（`Sending` のときだけ）・`SentAt`（`Sent` のときだけ）・`Error`（固定語・32字）。宛先メール・件名・本文・理由・操作者・ペイロードの列は持たない（送信時に操作行と本人の確認済みアドレスから組み立てる） |
| `UserNotificationPreferences.ManualMailOptedIn` | 管理者の任意通知をメールでも受け取るオプトイン（INTEGER・既定0）。`CK_UserNotificationPreference_Flags` へ `IN (0,1)` を追加 |

- **作り直し（rebuild）**：CHECK の置き換え（DropCheckConstraint→AddCheckConstraint）を伴うため、SQLite では `UserNotificationPreferences` が作り直される（`migration_class_lib.py` の出力で `check-change`・`rebuildTables: ["UserNotificationPreferences"]` を確認し、台帳へ明示した。前例 `AddDailyDigestHour` の `ServiceSettings`）。この表は他の表から参照されない末端の表で、`Sem.Storage.Checks` で既存の行・値が保たれることを確かめた。manual の適用時に作り直しが入る。
- 索引：`IX_ManualNotificationMailDeliveries_Status_Due`。`ManualNotificationMailAdmissions` の外部キー列は主キーなので追加の索引なし。
- 削除：FK はすべて Restrict（Cascade／SetNull なし）。
- 分類：`EventSnapshotCatalog.Excluded` へ2表を `Sent`（送信記録として戻さない）で足した。`BackupRestorer` は `ManualNotificationMailDeliveries` の `Pending`／`Sending` を `Cancelled` にする（復元後に古い任意通知のメールを送らない）。
- **このPRでは、どのコードも新表・新列を読み書きしない**（API・ワーカー・画面は PR-2〜4）。
- 生成：`dotnet ef`（ツール 10.0.16）を、Identity スキーマ Version3 を渡す一時の設計時ファクトリー（リポジトリには入れない）で呼んで生成した。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DBを更新し、既存schema・行・FKの不変、2表と索引1件だけの追加、`UserNotificationPreferences` の既存の行・値の保持と `ManualMailOptedIn`＝0、各CHECK・主キー・FK・Restrict、宛先・本文の列を持たないこと）、`scripts/storage-source-checks.py`（Up／Downの内容・新表を書くファイルの限定）、`tests/Sem.Hosting.Checks`（復元での取消・分類の網羅）。実DBへの適用は未実施（manual のため運用者が手動で行う）。

## 曲の開始通知の範囲（migration `AddPartStartScope`）

有効migrationは**57件**（のち撤去で58件。下の節）。`EventNotificationSettings`（イベント×利用者の通知設定）に、曲の開始通知の範囲を表す列を3つ足す（設計：[NOTIFICATION-PART-START-DESIGN.ja.md](../runtime/NOTIFICATION-PART-START-DESIGN.ja.md)）。`model-provenance.json` の `postBaselineChanges` に差分を記録し、適用済みmigrationと既存の由来は変更していない。

| 変更 | 内容 |
| --- | --- |
| 列 `PartStartScope` | TEXT・NOT NULL・既定 `PerSong`（`PerSong`＝曲ごとの指定がある曲だけ／`All`＝本人が担当する全曲）。既存の行は `PerSong`（従来どおり）。 |
| 列 `PartStartScopeArmedAt`・`PartStartScopeArmedProgressVersion` | INTEGER・NULL可。`All` にした時刻と、そのときの進行の版。`All` より前の実開始は通知しない（遡及しない）ための基準で、`PartStartPreference` の `ArmedAt`／`ArmedProgressVersion` と同じ意味。 |
| CHECK `CK_EventNotificationSetting_PartStartScope` | `PerSong` は Armed 2列がNULL、`All` は `ArmedAt` がNULLでなく0より大きく、版がNULLでなく0以上。NULLを通さないよう `IS NOT NULL` を明示。 |

- **SQLiteでは表の作り直し**：CHECK の追加のため同表だけ作り直しになる（行・FK・主キー・他のCHECKは保たれる。物理的な列の並びは変わりうるが、アプリは列名で読み書きする）。migrationは EF の操作だけで、生SQLは使っていない。区分は `manual`（Q29=A の前例どおり）。
- **Down**：列3つとCHECKを落とす。`All` の設定は失われ、曲ごとの指定だけに戻る。
- 生成：`dotnet ef` が使えない環境のため、`Microsoft.EntityFrameworkCore.Design` の `IMigrationsScaffolder` を、Identity スキーマ Version3 を渡す一時のコンソールから呼んで生成した（前例どおり。snapshotの差分は列3つとCHECKだけ）。
- 検査：`tests/Sem.Storage.Checks` が直前migration（`AddManualNotificationMail`）の隔離合成DBへ設定の行を入れて更新し、既存の行・値、他の表・schema、FK、`PerSong`・Armed 2列NULL、CHECK（NULLを通さない・`All` の条件・他の語の拒否）を確認する。`storage-source-checks.py` はmigrationが列3つとCHECKの追加だけであること（禁止操作・生SQLなし）を確認する。
- **実DB・PostgreSQLへの適用は未実施**（合成の一時SQLiteだけ）。

## 曲の開始通知の範囲の撤去（migration `DropPartStartScope`）

有効migrationは**58件**。「全曲一括」の状態（範囲）をイベント設定に持つ設計をやめ、ボタンが各曲の設定（`PartStartPreferences`）を一括で書き換える設計へ変えた（利用者回答 QT66a 補足）ため、直前の `AddPartStartScope` で足した列3つとCHECKを落とす。適用済みmigrationは変更しない。

- 削除：`EventNotificationSettings.PartStartScope`・`PartStartScopeArmedAt`・`PartStartScopeArmedProgressVersion`、CHECK `CK_EventNotificationSetting_PartStartScope`。
- SQLiteでは同表の作り直し（行・FK・他のCHECKは保たれる）。区分は manual。
- Down：列3つとCHECKを戻す（値は `PerSong` 既定）。
- 検査：`tests/Sem.Storage.Checks` が直前migrationの隔離合成DBへ `All` の行を入れて更新し、列とCHECKだけが消え、他の値・表・FKが保たれることを見る。

## 最終ログイン（migration `AddUserLastLogin`。要件F01）

有効migrationは**59件**。**表 `UserLastLogins` の追加だけ**（主キー `UserId`・`LastLoginAt`＝UTCのUnix秒でCHECK >0・FK `AspNetUsers` Restrict）。認証表は変えず、既存DBへ行も作らない（行なし＝「不明」。作成日時などで推測しない）。分類台帳へは `manual`。`model-provenance.json` の `postBaselineChanges` に記録した。

- 使い方：パスキーのログインでセッションを発行できたときだけ、`ApplicationLoginEndpoints` が現在時刻を記録する（時計が戻っても新しい方を保つ。記録の失敗はログインを取り消さない）。サービス管理のアカウント表（`AdminUsersReader`）が `lastLoginAt` として返す。
- イベントのロールバックでは戻さない（`EventSnapshotCatalog` で認証区分）。
- 検査：`tests/Sem.Storage.Checks`（直前migrationからの更新・他の表の不変・制約）、`Sem.Authentication.Checks`（成功時だけ記録・更新）、`Sem.AdminUsers.Checks`。実DBへの適用は未実施（公開版では「マイグレーション適用」の対応が要る）。

## アカウント削除（migration `AddAccountDeletion`）

有効migrationは**60件**。**表 `AccountDeletionRequests`・`DeletedAccounts` の追加だけ**（既存の表・列・行は変更しない。既存DBへ行も作らない）。FKはすべて `AspNetUsers`（および削除済みの印→申請）へ Restrict。`AccountDeletionRequests` は確認待ちを利用者ごとに1件に制限する部分一意索引と、判断後は理由が空であるCHECKを持つ。`DeletedAccounts` は復旧キーのハッシュ（64字・一意）だけを持ち、キー本体は保存しない。`model-provenance.json` の `postBaselineChanges` に記録し（変更したモデルファイルは `Models/Runtime/Models.cs`・`Data/ApplicationDbContext.cs`）、適用済みmigrationは変更していない。分類台帳へは `manual`。`EventSnapshotCatalog` では認証区分（戻さない）。

- 生成：`dotnet ef`（ツール 10.0.16）相当の `IMigrationsScaffolder` を、Identity スキーマ Version3 を渡す一時のコンソール（リポジトリには入れない）から呼んで生成した。snapshotの差分は追加だけ。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DBを更新し、既存の全表の行の不変、2表だけの追加、部分一意索引・CHECK・FK Restrict）、`scripts/storage-source-checks.py`。使い方・画面は [アカウント削除の接続](../ui/ACCOUNT-DELETION-CONNECTION.ja.md)。
- **実DB・公開版への適用は未実施**（公開版では「マイグレーション適用」の対応が要る）。

## イベントプリセット（migration `AddEventPresetSections`）

有効migrationは**61件**。**表 `EventPresetSections` の追加だけ**（主キー `Section`＝`Phase`／`Timetable`／`Question`・`Body`＝JSON・`RowVersion`。CHECK：区画名・`json_valid` かつ65536字以下・版≥1）。既存の表・列・行・索引・FK・認証表は変えず、既存DBへ行も作らない（行なし＝未設定）。区分は manual。理由・API・イベント作成への取り込みは [イベントプリセットの接続](../ui/EVENT-PRESET-CONNECTION.ja.md)。

- 生成：`dotnet ef` 10.0.16 と、一時の設計時ファクトリー（Identity スキーマ Version3 を渡す）を使った。snapshotの差分は追加だけ（26行）。
- イベントのロールバックでは戻さない（`EventSnapshotCatalog` でサイト区分）。
- 検査：`tests/Sem.Storage.Checks`（直前migrationからの更新・他の表の不変・制約）。実DBへの適用は未実施。

## アカウント復旧（migration `AddAccountRecovery`）

有効migrationは**62件**。**表 `AccountRecoveryRequests` の追加だけ**（既存の表・列・行は変更しない。既存DBへ行も作らない）。FKはすべて `AspNetUsers` へ Restrict。確認待ちは復旧先ごと・削除済みごとに1件（部分一意索引）。区分は `manual`。要件は [ACCOUNT-HISTORY-RECOVERY-CONNECTION](../ui/ACCOUNT-HISTORY-RECOVERY-CONNECTION.ja.md)。
- 生成：削除と同じく、`IMigrationsScaffolder` を Identity Version3 の一時コンソールから呼んだ。スナップショットは追加のみ。
- 検査：`tests/Sem.Storage.Checks`、`scripts/storage-source-checks.py`、`Sem.Hosting.Checks`。
- **実DB・公開版への適用は未実施**（公開版では「マイグレーション適用」の対応が要る）。

## 管理者向け通知（migration `AddAdminNotifications`）

有効migrationは**63件**。**表 `AdminNotificationPreferences`（管理者×種類ごとの受け取り方法。版つき）・`AdminNotificationDeliveries`（メール・Pushの配信行。主キーは通知Id×経路）の追加だけ**。既存の表・列・行は変更せず、既存DBへ行も作らない。FKは `AspNetUsers` Restrict。生成は一時のコンソールから `IMigrationsScaffolder`（Identity Version3）で行い、区分は manual。

- アカウント削除では本人の2表の行を消す（`AccountDeletionService.Erased`）。バックアップの復元では送信待ちを `Cancelled` にする。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DB、制約・FK）、`scripts/storage-source-checks.py`。
- **実DB・公開版への適用は未実施**（公開版では「マイグレーション適用」の対応が要る）。接続の内容は [管理者向け通知](../ui/ADMIN-NOTIFICATION-CONNECTION.ja.md)。

## 本人の登録取り消しの申請（migration `AddSelfReleaseRequests`）

有効migrationは**64件**（画面デザインの選択を足して65件）。**表 `SelfReleaseRequests` の追加だけ**（既存の表・列・行は変更しない。既存DBへ行も作らない）。1行＝1件の申請（枠または観覧）。主キー `Id`（`srr:`＋ハッシュ）、`EventId`（SessionEvents）・`UserId`（AspNetUsers）はFK Restrict、`Target`（枠IDまたは `spectator`）、`Reason`（申請中は3〜500字。決定・取り下げ後は空）、`Status`（`Pending／Approved／Rejected／Cancelled`）、`CreatedAt`・`DecidedAt`・`DecidedBy`。CHECK：`CK_SelfReleaseRequest_Status`／`_Reason`（承認待ちだけ理由あり・決定者なし）／`_At`。索引：`(EventId, Status)`、`(EventId, UserId, Target)` の**部分一意（`Status='Pending'`）**＝同じ対象の承認待ちは1件、`UserId`。区分は manual（前例どおり。公開版では更新役が適用する）。イベントの保存・復元（EventSnapshot）の対象外、アカウント削除時は `UserId` で消去する。

## 画面デザインの選択（migration `AddDesignStyle`）

有効migrationは**65件**。**既存の表 `UserThemePreferences`（本人）・`SiteThemePreferences`（サイト既定）へ、列 `Style`（INTEGER・NULL可。CHECK `CK_*_Style` で0〜3）を足すだけ**。0＝A やわらか、1＝B クリーン、2＝C トーナル、3＝D シャープ。NULL＝未設定（個人は継承、サイトは既定のA）。既存行はNULLのまま動作は変わらない。`model-provenance.json` の `postBaselineChanges` に差分を記録し（変更したモデルファイルは `Models/Core/ThemeSelectionPreference.cs`・`Data/ApplicationDbContext.cs`）、適用済みmigrationと既存の由来は変更していない。分類台帳へは `manual` で足した（SQLiteのCHECK追加で2表は作り直しになる）。

- イベントごとの層（`EventThemePreferences`）には持たせない（デザインは個人とサイトの2層）。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DB。既存行の保持・CHECK）、`scripts/storage-source-checks.py`。
- **実DB・公開版への適用は未実施**（公開版では「マイグレーション適用」の対応が要る）。接続の内容は [画面デザインの選択](../ui/DESIGN-STYLE-CONNECTION.ja.md)。

## 画面のカスタムCSS（migration `AddCustomCss`）

有効migrationは**66件**。**既存の表 `UserThemePreferences`（本人）・`SiteThemePreferences`（サイト）へ、列 `CustomCss`（TEXT・NULL可）・`CustomCssEnabled`（INTEGER NOT NULL DEFAULT 0）を足すだけ**。CHECK `CK_*_CustomCss` で有効は0/1・本文は16384文字まで。危険な記法の拒否は保存時のサーバー検査（DBのCHECKではない）。既存行は本文なし・無効。2表は作り直しになる（台帳の `rebuildTables`。区分は manual）。

- migrationのIDは、先にマージされたもの（`AddEventWaitlist` など）より後ろへ付ける。`scripts/storage-source-checks.py` が、直前のコミットの一覧が先頭一致で残ることを検査する。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DB。既存行の保持・既定値・CHECK）、`scripts/storage-source-checks.py`。接続の内容は [画面のカスタムCSS](../ui/CUSTOM-CSS-CONNECTION.ja.md)。
- **実DB・公開版への適用は未実施**。

## 操作履歴・監査履歴（migration `AddOperationHistory`）

有効migrationは**67件**（直前は `AddCustomCss`）。**`Audits` へ列 `BeforeState`・`AfterState`（TEXT・NULL可。各1〜4000文字のCHECK `CK_Audit_State`）を足し（SQLiteの表の作り直しを伴う）、新表 `ApprovalRecords`（承認・否認の判断の履歴）を作る。** 既存の行は変更しない（既存の監査行の状態データはNULL＝記録なし。承認履歴の行は作らない）。認証表は変えない。区分は manual。

- `ApprovalRecords`：`Kind`（AccountDeletion／AccountRecovery／InvitationRequest／SelfRelease）・`RequestId`（`Kind` と合わせて一意）・`EventId`・`ApplicantId`・`ReviewerId`・`Result`（Approved／Rejected）・`RequestedAt`・`DecidedAt`・`Summary`（1〜200字）・`ApplicantReason`／`DecisionReason`（NULLか1〜500字）。FKは持たない（申請の元の行は申請者の削除で消えるため）。
- 申請者がアカウントを削除したとき、2つの理由だけをNULLにする（`AccountErasure`）。行は残す。
- migrationのIDは、先にマージされたものより後ろへ付ける。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DB）、`scripts/storage-source-checks.py`。**実DB・公開版への適用は未実施**（公開版では「マイグレーション適用」の対応が要る）。接続の内容は [操作履歴・監査履歴](../ui/HISTORY-CONNECTION.ja.md)。

## 通知の何分前（migration `AddEventNotificationLeadMinutes`。通知の決定QNT8）

有効migrationは**69件**。この変更は `EventPushRules` へ列 `LeadMinutes` を足すだけで、既存の表・行・索引・CHECK・FKは変更しない。`model-provenance.json` の `postBaselineChanges` に記録した。

| 追加 | 内容 |
| --- | --- |
| 列 `EventPushRules.LeadMinutes` | `INTEGER NULL`（EFでは `int?`）。開催通知・準備通知を何分前に送るか。NULL＝サービスの既定（開催120分前・準備10分前）。既存行は NULL のまま |

- **範囲はサーバーで守る**：1〜1440分。保存API（`POST /api/ui/events/{id}/notifications/rules/{kind}`）が範囲外・型違いを400で拒否し、スケジューラーも範囲外の値は既定へ戻す（DBのCHECKは足さない。表の作り直しを避けるため）。
- **保存の流れ**：本文に任意の `leadMinutes` を加えられる（なければ変えない。応答に `leadMinutes` を含めるのは送ってきたときだけ）。何分前だけの変更は版を進めるが、有効化の時刻（`ArmedAt`）・進行の版は変えない。監査は種別 `EventPushRuleLeadChanged` だけ。OFFにしても値は残る。
- **画面は未接続**：読取（`GET .../notifications`）の `rules[]` には出していない。入力画面は別PRで接続する。
- 検査：`tests/Sem.Storage.Checks` が直前migration（`AddOperationHistory`）の隔離合成DBを更新し、増えるのが列 `LeadMinutes` だけで、既存の全表の行が一致し、既存行は NULL のままであることを確かめる。サービス・API・スケジューラーの検査は `Sem.EventAdmin.Checks`・`Sem.Notification.Checks`。
- 生成：`dotnet ef` ツールが使えない環境のため、`Microsoft.EntityFrameworkCore.Design` 10.0.16 の `IMigrationsScaffolder` を一時のコンソールから呼んで生成した（Identity スキーマ Version3 をアプリのサービスとして渡し、snapshotの差分が列の追加1か所だけであることを確認）。
- **実DB・PostgreSQLへの適用は未実施**（合成の一時SQLiteだけ）。

## 管理者向け通知の受け取り方法の統合（migration `MergeAdminNotificationKinds`。通知の決定QNT24・25）

有効migrationは**71件**。この変更は**データだけ**（表・列・索引・CHECK・FKは変更しない）。`model-provenance.json` の `postBaselineChanges` に記録した（`changedModelFiles` は空）。

| 変更 | 内容 |
| --- | --- |
| `AdminNotificationPreferences` の行 | 旧3種類（`InvitationRequested`・`account-deletion-request`・`account-recovery-request`）の行を、新しい1種類 `approval-required`（「承認が必要な項目がある」）の1行へ引き継ぎ、旧行を消す |

- **引き継ぎの規則**：旧3種類のどれか1つでもオンの経路は、新しい1行でもオン。行のない種類は既定（Push＝オン・メール＝オフ）として数える（行が3種類そろっていなければ Push はオン）。受け取り方法の行を持たない管理者には行を作らない（既定のまま）。版は1、`ChangedAt` は旧行の最大値。
- **通知そのものは変えない**：受信箱の通知と配信の行（`AdminNotificationDeliveries.Kind`）は発生元の種類のまま（申請1件につき1通）。受け取り方法の行だけが `approval-required` で保存される（`AdminNotificationKinds.PreferenceKind`）。登録の取り消しの申請（`self-release`）も同じ設定を使う。
- **メール・Pushの文面**：種類名と承認待ちボックスの案内だけの固定文（`AdminNotificationKinds.NoticeTitle`／`NoticeBody`）。申請者名・イベント名・理由は載せない（受信箱の通知は申請ごとの文面のまま）。
- **実際に使う受け取り方法**（`AdminNotificationPlanner.Resolve`）：どちらも選んでいなければ既定の Push にし、端末がない間はメールを必須にする。保存した選択は変えない（端末を登録すれば元の選択に戻る）。設定の保存はどちらも選ばない組み合わせを拒否する（400）。
- **Down**：1行を旧3種類へ分け直す元の情報がないため何もしない（新しい行はそのまま残り、旧3種類は既定に戻る）。
- 検査：`tests/Sem.Storage.Checks` が直前migration（`AddEventNotificationLeadMinutes`）の隔離合成DBに旧3種類の行を入れて更新し、引き継ぎの結果・旧行の削除・他の全表の行が一致することを確かめる。通知の送信は `tests/Sem.Notification.Checks`。
- **実DB・PostgreSQLへの適用は未実施**（合成の一時SQLiteだけ）。

## 通知の種類ごとの設定の表（migration `AddUserNotificationKindSettings`。通知の決定QNT9）

有効migrationは**73件**。この変更は表 `UserNotificationKindSettings` を足すだけで、既存の表・列・行・索引・CHECK・FKは変更しない。`model-provenance.json` の `postBaselineChanges` に記録した（`changedModelFiles`＝`Models/Core/PartStartPreferences.cs`・`Data/ApplicationDbContext.cs`）。

| 追加 | 内容 |
| --- | --- |
| 表 `UserNotificationKindSettings` | 主キー `UserId`＋`Kind`。`MailEnabled`・`PushEnabled`（0/1）、`LeadMinutes`（NULLか1〜1440。「何分前」がある種類だけ）、`Version`（1以上）、`ChangedAt`（0より大きい）。FK `AspNetUsers` へ Restrict。 |

- **行なし＝既定**：既存DBへは行を作らない。既定値と、プッシュが使えない間のメール必須などの実効値は、保存せずコードが読むときに決める（本人の「設定」は保持する）。
- **既存の設定は変えない**：本人がすでに変えた設定（特にオフ）が切り替えで初期値に戻らないよう、既存5表（任意通知・イベントの既定・イベントごと・サービス通知のオフ・管理者向け）は残す。送信側の切り替えと、既存の表・列の整理は別PR（整理は表を消すmigrationが要るため、先に知らせる）。
- **アカウント削除・スナップショット**：本人の行は `AccountErasure` が削除し、`EventSnapshotCatalog` は「本人の個人設定」に分類する。
- 検査：`tests/Sem.Storage.Checks` が直前migration（`MergeAdminNotificationKinds`）の隔離合成DBを更新し、増えるのが1表だけで、既存の全表の行が一致し、行は作らず、主キー・FK・CHECKが働くことを確かめる。
- **実DB・PostgreSQLへの適用は未実施**（合成の一時SQLiteだけ）。

## パート参加の仮申し込みのロック（migration `AddEventSlotLocks`）

有効migrationは**71件**（直前は `AddServiceNoticeAndDevices`）。**表 `EventSlotLocks` の追加だけ**（既存の表・列・行は変更しない。既存DBへ行も作らない）。1行＝1枠の仮申し込み。主キー `SlotId`、`EventId`・`UserId`・`LockedAt`・`ExpiresAt`（UTCの固定長の文字列。期限＝確保＋5分）。索引 `EventId, UserId`。FK `EventId`→`SessionEvents`・`UserId`→`AspNetUsers`（Restrict）。

- 期限が切れた行は、次のロック操作（取得）で消す。詳細の読取と登録の判定は、期限内の行だけを見る。
- アカウント削除では本人の行を消す（`AccountErasure`）。イベントのロールバックでは戻さない（一時の行。`EventSnapshotCatalog.Excluded`）。
- 区分は前例どおり manual（`migration-classes.json`）。
- 生成：`dotnet ef`（ツール 10.0.16）を、Identity スキーマ Version3 を渡す一時の設計時ファクトリー（リポジトリには入れない）で呼んで生成した。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DB）、`scripts/storage-source-checks.py`、`tests/Sem.EventEntry.Checks`（`LockChecks`）。**実DB・公開版への適用は未実施**（公開版では「マイグレーション適用」の対応が要る）。画面の動線は [イベントページのタブの作り直し](../ui/EVENT-TABS-RESTRUCTURE.ja.md)。

## 日時・会場の変更通知の送信待ち（migration `AddEventChangeNotices`）

### パスキー削除のメール確認・アカウント削除の完了メール（migration `AddAccountMailSchema`）

有効migrationは**81件**（直前は `AddNoticeDeliveries`）。
- `PasskeyDeletionProofs` へNULL可の列3つを足す：`EmailTokenHash`（確認リンクのトークンのハッシュ。最大64字）・`EmailSentAt`・`EmailConfirmedAt`。既存の行は変わらず、新しい列はNULL（未確認。証明の期限で消える）。
- 新しい表 `AccountDeletionMails` を足す：アカウント削除の完了メール（QNT21）の一時保存。アカウントの削除でメールアドレスが消えるため、承認の時点で宛先と表示名を暗号化して持ち、削除後に送る。主キー `RequestId`（削除の申請のId）、`ProtectedPayload`（暗号化した宛先・表示名。空にできない）、`Status`・`Attempts`・`Due`・`Expires`・`Claim`・`LeaseUntil`・`SentAt`・`Error`。ユーザーへのFKは持たない（削除済みの利用者を指すため）。
- 暗号化は、既存のデータ保護の鍵（`Authentication.KeysDirectory` のキーリング。業務メールの `BusinessNotifications` と同じ）を、用途の名前だけ新しくして使う。**鍵・設定の追加は要らない**。送信に成功したら、または `Expires`（作成から7日）を過ぎたら、行ごと消す。復元後は未送信を取り消す（`BackupRestorer`）。
- この変更は表と列を足すだけで、動作は変えない（動作は後続のPRで足す）。
- 動作（2026-12-31）：承認の同じトランザクションで `AccountDeletionMailer.Stash` が行を作り、通知ワーカー（`NotificationWorker.AccountDeletionMail.cs`）が完了メールを送る。送れた・恒久失敗・期限切れ（作成から7日）・復号できない行は、行ごと消す。SMTP未設定は試行を消費せず1分後へ、一時失敗は1・5・15・60分で再試行する。申請の受付メール（QNT22）は、申請のコミット後に送るだけで保存しない。

### 受信箱の通知の配信キュー（migration `AddNoticeDeliveries`）

- 新しい表 `NoticeDeliveries` を足すだけ（既存の表・列・データは変えない。最初は空）。受信箱の通知（`Messages`）のId×経路（Mail／Push）で1行。管理者向けの `AdminNotificationDeliveries` を、種類を限定せず一般化したもの。
- 件名・本文・宛先アドレス・端末（endpoint・鍵）は持たない（送信直前に組み立てる）。`ExcludeSessionHash` は、その操作をしたログインセッションの指紋で、Pushはこのセッションに結びつく端末へ送らない。
- 利用者へのFKは Restrict（アカウント削除は `AccountErasure` が行を消す）。復元後は未送信を取り消す（`BackupRestorer`）。完了した行は保持日数で削除する。

有効migrationは**77件**（直前は `AddTableDensity`）。**表 `EventChangeNotices` の追加だけ**（既存の表・列・行は変更しない。既存DBへ行も作らない）。決定はQNT27（変更を参加者へ通知）・QNT29（宛先は確定した参加者と観覧者だけ）・QNT30（最後の変更から10分たったら1通）・QNT31（本文に変更前後の日時・会場）。

- 1行＝1イベントの送信待ち。主キー `EventId`（`SessionEvents` へのFK・Restrict）、`BaseScheduledDate`・`BaseOpensAt`（NULL可）・`BaseLocation`（最初の変更の直前の値）、`LastChangedAt`（最後に変えたUnix秒。CHECK 1以上）。
- 概要の保存（`EventOverviewEditService`）が、開催日・開場日時・会場の変更を同じトランザクションで記録する。行があれば時刻だけ進める（変更前は最初の値のまま）。
- `NotificationWorker` の周期が `EventChangeNotices.RunAsync` を呼ぶ。最後の変更から10分たった行を、BEGIN IMMEDIATE の1トランザクションで比べる。現在値が変更前と同じ（元に戻した）なら送らず行だけ消す。違えば、`Participations`・`EventSpectators`（キャンセル待ち・管理者は含めない）の有効な利用者の受信箱へ変更前後つきの通知を1通ずつ足し、行を消す。
- 送るのは受信箱だけ。メール・Pushは種類ごとの設定（QNT36）へ接続してから足す。
- アカウント削除に本人の列はない（受信箱の通知が本人の行）。イベントのロールバックでは戻さない（時刻を基準にする派生状態。`EventSnapshotCatalog.Excluded`）。
- 区分は前例どおり manual（`migration-classes.json`）。生成は前例と同じ設計時ファクトリー。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DB）、`tests/Sem.Notification.Checks`（`ChangeNoticeChecks`）、`scripts/storage-source-checks.py`。**実DB・公開版への適用は未実施**。

### フェーズの変更通知の基準（migration `AddEventPhaseNotices`）

有効migrationは**82件**（直前は `AddAccountMailSchema`）。**表 `EventPhaseNotices` の追加だけ**（既存の表・列・行は変更しない。既存DBへ行も作らない）。決定はQNT37・38。

- 1行＝1イベント。主キー `EventId`（`SessionEvents` へのFK・Restrict）、`ObservedClass`（Hidden／Registration／Other。CHECK）、`ObservedPhaseId`（NULL可）、`Published`（一度でも非表示でなくなったか。「公開」を1イベント1回にするため）、`PendingBaseClass`／`PendingBasePhaseId`／`PendingAt`（手動の切り替えを最後から10分で1通にまとめる待ち。3つはそろってNULLか、そろって入る。CHECK）、`UpdatedAt`（CHECK 1以上）。
- 有効なフェーズは時刻から計算するため切り替えの瞬間が記録されない。通知ワーカーが最後に見た状態を持ち、変わったときだけ送る（後続のPR）。個人情報・宛先・鍵は持たない。
- この変更は表を足すだけで、動作は変えない。既存のイベントの行は、後続のPRの通知ワーカーが初回に「通知済み」として黙って作る（適用の直後に通知は出ない）。
- イベントのロールバックでは戻さない（派生状態。`EventSnapshotCatalog`）。区分は前例どおり manual。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DB）、`scripts/storage-source-checks.py`。

### 登録メール集約の送信待ち（migration `AddRegistrationMailItems`）

有効migrationは**83件**（直前は `AddEventPhaseNotices`）。**表 `RegistrationMailItems` の追加だけ**（既存の表・列・行は変更しない。`BusinessNotifications` も変えない）。決定はQNT32〜35（申込み・解除メールの集約）。

- 観覧の確定・キャンセル待ち・観覧の取り消し・参加の取り消し申請の受付のメールを1通にまとめるための送信待ち。`BusinessNotifications` は主キーが操作記録の1:1で、操作記録のない取り消し申請の受付を載せられないため、同じ流儀（`Status`／`Claim`／`LeaseUntil`／`Attempts`／`Due`）の別の表にする。
- 主キー `Id`。`EventId`（`SessionEvents`）・`UserId`（`AspNetUsers`）・`OperationId`（NULL可。`RegistrationOperations`）はいずれもFK・Restrict。`Kind` は CHECK（SpectatorConfirmed／SpectatorWaiting／SpectatorReleased／ReleaseRequested）。宛先・イベント名は `ProtectedPayload`（Data Protection）にだけ置く。
- この変更は表を足すだけで、動作は変えない。積む・まとめる・送る処理は後続のPR（migrationなし）。イベントのロールバックでは戻さない（`EventSnapshotCatalog`）。区分は前例どおり manual。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DB）、`scripts/storage-source-checks.py`。

### 受付コード（migration `AddCheckinShortCode`）

有効migrationは**84件**（直前は `AddRegistrationMailItems`）。**表 `EventParticipantQrs` へ、NULL可の列 `ShortCodeHash` を足すだけ**（既存の列・行は変更しない）。決定はQRQ23（短い受付コードを足す）。

- QRが読み取れないとき、管理者が8桁の数字で受付できるようにするためのコード。コードは受付QRのトークンから導き（HMAC-SHA256）、保存は `ShortCodeHash`（SHA-256のハッシュ。CHECK：NULLまたは64桁）だけ。平文は保存しない。
- 一意索引 `(EventId, ShortCodeHash)`。コードはイベントごとに引き、同じイベントで同じコードが2行に付かない（SQLiteはNULLを重複扱いしないので、コードのない行は複数あってよい）。
- 適用前に発行したQRはコードなし（NULL）のまま。本人がQRを再発行するとコードが付く。再発行で旧コードは使えなくなる。
- CHECKの追加で SQLite は `EventParticipantQrs` を作り直す（既存の列・行・索引は保つ）。認証表は変えない。区分は manual。イベントのロールバックでは、受付QRの扱いは従来どおり。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DB）、`tests/Sem.Reception.Checks`（`CheckinCodeChecks`）、`scripts/storage-source-checks.py`。

### 設問の本文の公開を集計の公開と別にする（migration `RelaxEventQuestionPublicText`）

有効migrationは**85件**（直前は `AddCheckinShortCode`）。**表 `EventQuestions` のCHECK `CK_EventQuestions_PublicText` を緩めるだけ**（`PublicText=0 OR (Type='Text' AND Public=1)` → `PublicText=0 OR Type='Text'`。列・行・FKは変えない）。決定はQRQ15（12/31 りょうすけ：集計の公開と自由記述の本文の公開を別々に切り替えられるようにする）。

- 緩めるだけなので、既存の行はすべて新しい条件を満たす。表は再作成（SQLiteのCHECK変更）だが、行はそのまま移す。`EventQuestionAnswers` のFKは変えない。
- 公開の見え方：集計の公開（`Public`）＝回答数と回答者の公開。本文の公開（`PublicText`）＝自由記述の回答本文の公開（自由記述の設問だけ）。本文だけ公開のときは、回答者の名前も本文ごとの件数も出さず、本文を1件ずつ出す。
- 区分は前例どおり manual（CHECKの変更を含むため）。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DB）、`scripts/storage-source-checks.py`、`tests/Sem.EventAdmin.Checks`（設問の保存・プリセット）、`tests/Sem.PublicAnswer.Checks`（公開の回答の投影）。

### 兼務の例外の申請（migration `AddCombinedPartRequests`）

有効migrationは**86件**（直前は `RelaxEventQuestionPublicText`）。**表 `PartExceptionRequests` の追加**と、判断の記録 `ApprovalRecords` の `Kind` のCHECKへ `PartException` を足すことだけ（列・行・索引は変えない。SQLiteのため `ApprovalRecords` は作り直しになる）。決定はQRQ19＝B（要件F06）。

- 同じ曲で通常の組み合わせを超えるパート1つを、本人が理由を書いて申請し、管理者が承認したときに登録する。形は `SelfReleaseRequests` と同じ（確認待ちは本人×イベント×枠で1件まで、理由は判断・取り下げで消去）。
- 主キー `Id`（`per-`＋32桁）。`EventId`・`UserId` はFK・Restrict。`SlotId` はFKなし（曲・枠が後で消えても申請の記録は残す）。
- イベントのロールバックでは戻さない（`EventSnapshotCatalog`）。アカウント削除では本人の行を消す（`AccountErasure`）。認証表は変えない。区分は前例どおり manual。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DB。`ApprovalRecords` の行の保持を含む）、`scripts/storage-source-checks.py`。

### 募集終了後の表示（migration `AddEventViewAfterRecruitment`）

有効migrationは**87件**（直前は `AddCombinedPartRequests`）。**表 `SessionEvents` へ列 `ViewAfterRecruitment`（INTEGER NOT NULL・既定0）を足すだけ**（既存の列・行・索引・CHECKは変更しない）。決定はQTT12=B（募集の期間が終わってから開催日時までの表示を、イベント管理者以上が「直前のフェーズを維持（0）」「閲覧のみへ切り替える（1）」から選ぶ）。

- 既存のイベントはすべて0（維持）になり、表示は変わらない。読取（`EventListReader.Effective`）と、フェーズの保存（`EventPhaseEditService`）だけがこの列を使う。
- イベントのロールバックは、`SessionEvents` を列ごとに戻すため、この列もスナップショットの値に戻る。
- 認証表は変えない。区分は前例どおり manual。
- 検査：`tests/Sem.Storage.Checks`（直前migrationの隔離合成DB）、`scripts/storage-source-checks.py`、`tests/Sem.EventAdmin.Checks`（`PhaseChecks`）、`scripts/event-admin-browser.cjs`。

