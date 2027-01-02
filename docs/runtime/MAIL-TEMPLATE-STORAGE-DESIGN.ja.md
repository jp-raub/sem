# メール文面テンプレート（T30）第3段：保存表とAPIの設計

状態：**設計案（未実装）**。この文書だけを追加した。コード・migration・`model-provenance.json`・`migration-classes.json`・固定mockは変更していない。実DB・鍵・volumeには触れていない。画面は第4段のため含めず、ここではAPIの契約だけを決める。

- 【事実】＝2026-12-17 時点のリポジトリで、ファイルと行を確かめたこと。第2段（#431、`498ea40`）は main で確かめた。
- 【案】＝この文書で決める設計。【私の判断】＝確認不要だが覆せる判断。【未確認】＝確かめていないこと。
- 例はすべて合成値。実アドレス・秘密値・トークンは書かない。

## 0. 前提（確定した利用者回答と、第1・2段で実装済みのもの）

| 回答 | 内容 | この段への影響 |
|---|---|---|
| Q32=B | 業務通知8種を先に、続けて認証・通知10種 | **この段の保存・APIは業務通知8種だけ**（6章） |
| Q33=A | リンク付き認証メール4種の文面編集にはパスキー再認証を要する | この段では使わない。第5段の差し込み口だけ決める（6章） |
| Q34=A | 安全の一文は必須・文言変更不可の固定部品 | 保存対象に含めない・APIで受け取らない（4.1） |
| Q35=A | テスト送信は設けない。プレビューのみ（副作用なし・メール送信なし） | プレビューAPIはDB書込み・監査・送信をしない（3.4） |
| Q29=A（前例） | 新しいmigrationの区分は `manual` | この段のmigrationも `manual`（1.4） |

実装済み【事実】：

- `MailTemplateRenderer`（`src/Sem.Web/Runtime/Delivery/MailTemplate.cs:11-121`）：`Validate(kindId, subject, body)` は原因コードの配列を返す（`unknown-kind`／`not-editable`／`subject-length`／`subject-control-char`／`body-length`／`body-control-char`／`subject-syntax`／`body-syntax`／`unknown-placeholder`／`placeholder-not-allowed-in-subject`／`too-many-placeholders`／`missing-required`）。入力の文字は返さない。上限は件名120・本文4000（C#の `string.Length`＝UTF-16の単位数）、差し込み項目の出現50個まで（同:13）。`Render` は検証→置換→固定部品（`FixedTrailer`）の付加→展開後の再検証（`subject-result-invalid`／`body-result-too-long`）、値の欠落・超過は `missing-value`／`value-too-long`（同:48-72）。
- `MailTemplateCatalog`（同:130-191）：編集可能な8種（`registration.accepted`・`registration.released`・`proxy.register`・`proxy.answers`・`digest.daily`・`event.opening`・`event.preparation`・`event.start`）。編集不可5種（`setup.guide`・`recovery.emergency`・`setup.mailprobe`・`mailsettings.verify`・`mailsettings.verify.setup`）は `Find` が `Editable=false` の定義を返す。それ以外は `null`。認証・通知10種はまだ表に無い。
- `MailTemplateDefinition.FixedTrailer`：安全の一文＋「このメールは送信専用です。」。テンプレート本文とは別で、`Render` が常に末尾へ付ける（同:67、Q34=A）。
- `MailTemplateValues`（同:194-）：`service_name` は定数 `"SEM"`（同:196,252）。`signature` は値を渡していない（空）。既定本文は `{{signature}}` を使っていない。
- 第2段【事実：main `498ea40`】：`MailTemplateOverride(string Subject, string Body)`（null＝既定文面）と `MailTemplateComposition.Build(kindId, values, template, legacy)`。順に (1) 編集文面を展開、(2) できなければ既定文面、(3) 既定文面でも展開できない（値が無害化で変わる等）なら現行の直書き文面（`ComposeLegacy`）。どの場合も送信は止めない。記録は `Console.Error` に固定語と種類IDだけ。
  - `BusinessMailComposer.Compose(..., MailTemplateOverride? template = null)`・`EventMailComposer.Compose(...)`・`DailyDigestComposer.Compose(...)` の3つが受け口を持つ。
  - 送信ワーカーは**まだ渡していない**：`NotificationWorker.Mail.cs:112`、`.EventMail.cs:153`、`.Digest.cs:103` はどれも `template` を省略して呼ぶ。

## 1. 保存モデル

### 1.1 方針【案】

- **表は1つ**：`MailTemplates`（種類IDごとに1行。行が無い＝一度も編集していない＝既定文面）。
- **過去版の履歴は表に持たない**（現在の1版だけ）。`MAIL-TEMPLATE-PLACEHOLDERS.ja.md` 5-2の判断（確認不要・覆せる）を引き継ぐ。変更の事実は監査（5章）にハッシュ・文字数で残る。
  - 比較：メール送信設定は改訂を追記で積む（`MailSettingsRevision`／`MailSettingsState`、`CoreModels.cs:28-61`）。ただしそちらは「検証済みの候補へ切り替える」「直前へ巻き戻す」操作があるために履歴を持つ。文面テンプレートには切替・巻き戻しの操作が無く、戻したいときは「既定に戻す」か書き直す。履歴を持つと保持・削除の規則と画面が増えるため、今回は持たない。
- **「既定に戻す」は行を消さない**【案。`MAIL-TEMPLATE-PLACEHOLDERS.ja.md` 5-1の「削除案を推奨」を**上書き**】。件名・本文の列を NULL にし、版を+1する。
  - 理由（ABA）：行を消すと版が0に戻る。A が版1を読む→B が既定に戻す（削除）→C が保存（新規・版1）→A が `expectedVersion=1` で保存すると**C の内容を黙って上書きできてしまう**。行を残して版を単調に増やせば、A は409になる。

### 1.2 `MailTemplates`【案】

| 列 | 型 | 制約 |
|---|---|---|
| `KindId` | TEXT PK（最大64） | `CK_MailTemplates_KindId`：`length BETWEEN 1 AND 64 AND "KindId" GLOB '[a-z]*' AND "KindId" NOT GLOB '*[^a-z0-9._]*'`（**形式だけ**。許可リストはコードの `MailTemplateCatalog`） |
| `SubjectTemplate` | TEXT NULL | `CK_MailTemplates_Content`：`("SubjectTemplate" IS NULL) = ("BodyTemplate" IS NULL)` かつ、NULLでなければ `length("SubjectTemplate") BETWEEN 1 AND 120 AND length("BodyTemplate") BETWEEN 1 AND 4000` |
| `BodyTemplate` | TEXT NULL | 同上。改行は LF に正規化した値を置く（4.2） |
| `Version` | INTEGER NOT NULL | `"Version" >= 1`。`IsConcurrencyToken()` |
| `UpdatedAt` | INTEGER NOT NULL | `>= 0`（UNIX秒） |
| `UpdatedBy` | TEXT NOT NULL（最大450） | FK `AspNetUsers(Id)` **Restrict**（前例：`BackupSchedule.UpdatedBy`、`ApplicationDbContext.cs:400-401`） |

- 索引：`IX_MailTemplates_UpdatedBy`（FK。EF が作る）。`KindId` は PK のため一意索引は別に要らない。
- `KindId` の CHECK を許可リスト（8種の列挙）にしない理由【私の判断】：第5段で10種を足すたびに CHECK を変える migration（SQLite では表の作り直し）が要るため。種類の可否はコードの `MailTemplateCatalog.Find(...) is { Editable: true }` で毎回判定し、表に入っている未知の種類（将来の差し戻し等）は送信側・APIとも無視する（4.4、3章）。
- 長さの数え方の食い違い【事実＋案】：レンダラーは UTF-16 の単位数（`string.Length`）、SQLite の `length()` は文字数（コードポイント）。サロゲートペアでは UTF-16 の方が大きいので、**C# の検証を通った値は必ず CHECK も通る**（CHECK は最後の防御で、検証より緩い）。画面（第4段）の残り文字数は UTF-16 単位で数えること。
- データ保護：文面は秘密値ではないので平文で置く（Data Protection は使わない）【私の判断】。管理者が書いた文面であり、利用者の個人情報は入らない（差し込みは送信時に行い、展開結果は保存しない）。
- モデル：既存の `src/Sem.Storage/Models/Core/CoreModels.cs` に `MailTemplate` クラスを1つ足す（前例：`AddMailSettings`・`AddEventRollbackOperations` が同じファイルへ足した。新しいファイルにすると `model-provenance.json` の `entries` が増える）。`ApplicationDbContext` に `DbSet<MailTemplate> MailTemplates` と `OnModelCreating`（PK・`ValueGeneratedNever`・最大長・FK Restrict・CHECK・同時実行トークン）。

### 1.3 共通項目（サービス名・署名）の保存

> 2027-01-02 更新：サービス名は共通設定の1か所（`ServiceSettings.Name`）に統一し、メール専用の名前は廃止した。現在の契約は [サービス名の接続](../ui/SERVICE-NAME-CONNECTION.ja.md)。以下の「サービス名」の保存・既定の書き出しは当時の記録。

`MAIL-TEMPLATE-PLACEHOLDERS.ja.md` 5-1 は `MailTemplateSettings`（1行：`ServiceName`、`Signature`）を案にしていた。現状【事実】：`service_name` は定数 `"SEM"`、`signature` は値なし。既存の `ServiceSettings.Name` はサイト名で、行が無いときの既定は `"SESSION ROOM"`（`SiteSettingsEditService.cs:99,103,137-138`）であり、メールの「SEM」とは別の値。

→ この段で共通項目の保存を入れるかは **Q37**（8章）。推奨Bのとき、上の表と**同じmigration**に次の1表を足す（migration を2本に分けると manual の適用を運用者が2回行うことになるため）。

| 列 | 型 | 制約 |
|---|---|---|
| `Id` | INTEGER PK | `= 1`（唯一の行。行なし＝`SEM`・署名なし・版0） |
| `ServiceName` | TEXT NOT NULL | `length BETWEEN 1 AND 30`（コード側で1行・制御文字不可を検証） |
| `Signature` | TEXT NOT NULL | `length <= 200`（空可。改行可、他の制御文字不可・`{{` を含まないはコード側） |
| `Version`・`UpdatedAt`・`UpdatedBy` | `MailTemplates` と同じ | 同じ |

表名は `MailTemplateSettings`。以下、Q37=B を前提に書き、A のときは `MailTemplateSettings` に関わる行を除く。

### 1.4 migration と、その影響を受けるもの【案】

migration は1本（仮名 `AddMailTemplates`）。表の追加だけで、既存の表・列・行・索引・CHECK・FK は変えない。手順は `/sem-migration` と `EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md` 5.4 の手順（一時の設計時プロジェクト、生成後の `grep` 確認）に従う。`*.Designer.cs`・`ApplicationDbContextModelSnapshot.cs` は読まない・手で編集しない。

| 対象 | 変更 | 根拠【事実：現行の値】 |
|---|---|---|
| `src/Sem.Hosting/migration-classes.json` | 末尾に項目を足す。`class: "manual"`（Q29=A と同じ運用。auto への変更は別承認）。`kinds`・`rebuildTables`・`authSafe`・`sha256` は `python3 scripts/migration_class_lib.py <ID>` の出力。`note` に「メール文面テンプレートの保存表（MailTemplates・MailTemplateSettings）の追加のみ（T30 第3段）。区分は manual」 | 直近2件（`AddEventRollbackOperations`・`AddEventRollbackMails`）が同じ形の `manual` |
| `src/Sem.Storage/model-provenance.json` | `entries` の `Models/Core/CoreModels.cs` の `models` に2クラス、`outputSha256` 更新。`unchangedFiles` の `Data/ApplicationDbContext.cs`・スナップショットの `sha256` 更新と新しい `.cs`・`.Designer.cs` 2項目。`migrationIds` 末尾。`postBaselineChanges` 末尾（`appliedMigrationsUnchanged: true`、`changedModelFiles: ["Models/Core/CoreModels.cs","Data/ApplicationDbContext.cs"]`）。**既存の由来は変えない** | 前例：PR #413 |
| `scripts/storage-source-checks.py` | `len(models) == 87`→**89**（Q37=A なら88）、`len(v['unchangedFiles']) == 113`→**115**、`len(ids) == 54`→**55**。末尾からの位置 `ids[-10]`〜`ids[-1]`（`:44`〜`:178`）を1つずつずらす。新migrationの検査ブロック（表名・CHECK名・`ReferentialAction.Restrict`、`Cascade`／`DropTable`／`AlterColumn`／`Sql(`／`AspNet` 変更の不在、`Down()` の `DropTable`）。`:283` の完了メッセージの件数 | `storage-source-checks.py:21,26,30,44-178,283` |
| `tests/Sem.Storage.Checks` | migration件数 54→55。直前の `AddEventRollbackMails` まで当てた合成DBを最新へ更新し、増えたのが新表と索引だけ・既存の行とFKが不変・各CHECKが範囲外を拒否（`KindId` の形式、件名・本文の片方だけNULL、長さ超過、`Version=0`）・FKがRestrict | 前例：`AddEventRollbackOperations` の検査 |
| `EventSnapshotCatalog.Excluded` | `["MailTemplates"] = Site`、`["MailTemplateSettings"] = Site`（「サイト全体の設定・状態・共通の一覧（イベントに属さない）」）。**イベント単位スナップショットの対象外**。足さないと `Unclassified` の網羅検査が落ちる | `EventSnapshotCatalog.cs:36,56`（`ServiceSettings`・`MailSettingsRevisions` が同じ `Site`） |
| `BackupRestorer` | **変更不要**。DB全体を置き換えるので新表も一緒に戻る。`Adjust` は送信待ちの取消だけで、文面の表は送信待ちを持たない。`KnownMigrations()` は `GetMigrations()` から作るので、migration前のコピーは一覧で `mismatch` と出る（既存の動作） | `BackupRestorer.cs:45-49,106-113,332-345` |
| 保持日数による削除 | **対象外**（送信記録ではなく設定）。`NotificationWorker.Retention.cs` の「消さないもの」の注記に2表を足すだけ（コードは変えない） | `NotificationWorker.Retention.cs:6-11` |
| `Audits` | **migration不要**。`Action` に CHECK は無く、`Detail` だけが 1〜1000字の CHECK | `ApplicationDbContext.cs:322-323` |
| `docs/storage/FOUNDATION.ja.md` | 節を足す（有効migration 55件、生成方法、検査、実DBへの適用は未実施） | 前例どおり |

実DBへの適用は運用者の手動（manual）で、この段のPRでは行わない。適用前のバックアップ・適用手順は既存の manual の運用に従う。

## 2. 認可

【案】**全体管理者だけ**（`ApplicationUser.IsAdmin`）。担当管理者（`EventAdmins`）・一般利用者は不可。メール文面はサイト全体に効くため。

- 確認の仕方は `SiteSettingsEditService` と同じ【事実：`SiteSettingsEditService.cs:118-131`】：毎回DBで、通常セッション・有効・メール確認済み・SecurityStamp一致・失効なし（`RevokedAuthSessions`）、かつ `IsAdmin`。書込みではトランザクションの中で再確認する。
- 権限なしの応答は **403**（`SiteSettingsEditEndpoints` と同じ）【私の判断】。
  - 既存の流儀は2つある【事実】：サイト設定・利用者の権限変更は403（`SiteSettingsEditEndpoints.cs:10,51`、`AdminRoleEditEndpoints.cs:40`。注記「資源がイベントでないため404統一は対象外」）、メール送信設定・全体の監査履歴は404（`MailSettingsEndpoints.cs:367`、`GlobalAuditReader.cs:39`）。
  - 文面テンプレートは「サイト全体の設定」で存在自体は秘密でないため、サイト設定に合わせる。メール送信設定が404なのは秘密値（SMTPパスワード）を扱う画面の存在を伏せるためで、文面にはその理由が無い。
- 未ログイン401、限定Cookie（初期設定の端末表示など）は `ProfileEditEndpoints.Session(c)` の既存の扱い（401／403）。
- 実認証モードだけに登録（`MapSemEventCreation` の中で `MapSemSiteSettings()` と同様。`EventCreationEndpoints.cs:201`）。demo には存在しない。

## 3. API契約

共通【案】：

- 接頭辞 `/api/ui/admin/mail-templates`（全体管理者用の既存の接頭辞 `/api/ui/admin/…` に合わせる。`GlobalAuditReader.cs:97`、`AdminRoleEditEndpoints.cs:26`）。
- 書込み・プレビューは **POST だけ**（`JsonPostBoundary.ReadAsync`：POST限定・Content-Type・Origin完全一致・X-CSRF-TOKEN＋Antiforgery・厳格JSON）。PUT／DELETE は使わない（既存の境界が POST 前提のため）。
- 応答は常に `Cache-Control: no-store`。クエリ文字列は400。GET に本文があれば400（`SiteSettingsEditEndpoints.cs:58-60` と同じ）。
- 判定の順序（全エンドポイント共通）：クエリ→400／本文の境界（POSTのみ）→400 `body`／セッション→401・403／利用者別流量→429／**権限→403**／種類ID→404／入力→400／処理。権限を入力検査より先に確かめ、非管理者に検査結果を返さない（`SiteSettingsEditEndpoints.cs:89-90` と同じ）。
- 種類ID：`MailTemplateCatalog.Find(kindId) is { Editable: true }` 以外は **404**（未知・編集不可の5種・まだ表に無い認証・通知10種のどれも同じ本文。`MAIL-TEMPLATE-PLACEHOLDERS.ja.md` 2-1）。
- **応答に入れないもの**：メールアドレス、利用者ID、他人の表示名（`UpdatedBy` は返さない。誰が変えたかは全体の監査履歴で見る）、入力した件名・本文のエコー（保存・取得の結果として返す「現在の文面」は除く）、例外本文・SQL。
- エラーの形は既存どおり `{ error: 固定文, code: 固定語 }`。テンプレートの検証エラーだけ `errors: [原因コード…]` を足す（レンダラーの固定語。入力の文字・位置は含めない）。

### 3.1 一覧 `GET /api/ui/admin/mail-templates`

200：

```json
{
  "items": [
    { "kindId": "registration.accepted", "label": "演奏登録の受付", "group": "business",
      "customized": true, "version": 3, "updatedAt": 1781000000, "valid": true }
  ]
}
```

- `items` は `MailTemplateCatalog.Editable` の並び（8件）。表に行が無い種類は `customized:false, version:0, updatedAt:null`。行があり件名・本文が NULL（既定に戻した）なら `customized:false` で `version`・`updatedAt` は行の値。
- `valid`：保存済みの文面を**今のカタログ**で `Validate` した結果が空か（コードの更新で必須項目が増えた等で通らなくなった文面を画面に示すため。通らない文面は送信時に既定へ倒れる＝4.4）。`customized:false` なら常に true。
- `label`・`group` は新設のコード定数（カタログに日本語名を足す。migration なし）。
- Q37=B のとき、同じ応答に `"common": { "serviceName": "SEM", "signature": "", "version": 0 }` を足す（3.6）。
- 流量：IP別 `EventDetailEndpoints.ReadPolicy`。

### 3.2 取得 `GET /api/ui/admin/mail-templates/{kindId}`

200：

```json
{
  "kindId": "event.opening", "label": "開催通知", "group": "business",
  "version": 3, "customized": true, "updatedAt": 1781000000, "valid": true,
  "subject": "…（現在有効な件名テンプレート。customized:false なら既定）",
  "body": "…（同じく本文テンプレート。安全の一文は含まない）",
  "defaultSubject": "…", "defaultBody": "…",
  "fixedTrailer": "このメールに心当たりがない場合は、破棄してください。\nこのメールは送信専用です。\n",
  "items": [ { "name": "event_title", "label": "イベント名", "required": true, "subjectOk": true, "block": false } ],
  "limits": { "subject": 120, "body": 4000, "placeholders": 50 }
}
```

- `fixedTrailer` は**表示専用**（編集欄ではない。Q34=A）。
- `items` はその種類の許可リスト（`MailTemplateDefinition.Items`）＋日本語の説明（新設のコード定数）。
- 404：種類が編集可能でない。

### 3.3 保存 `POST /api/ui/admin/mail-templates/{kindId}`

本文（ちょうどこの4項目。余分・重複・欠落・型違いは400 `body`。`credential` もこの段では余分として400）：

```json
{ "operationId": "（GUID 36字）", "expectedVersion": 3, "subject": "…", "body": "…" }
```

- `expectedVersion`：取得で得た `version`（行が無いときは0）。0〜2^53。
- 本文上限：32KiB（件名120＋本文4000字を JSON の `\uXXXX` で書いても収まる大きさ）。
- 成功200：3.2 と同じ形（保存後の状態）＋ `"replayed": false`。
- 冪等【案。前例：`SiteSettingsEditService.cs:97,203-213`】：`Audits.Id = "mtp:" + H(actor | operationId) + ":" + H(正規形)`。`H` は SHA-256 の16進先頭32字（前例と同じ）、正規形は `JSON配列["save", kindId, expectedVersion, subject, LF正規化した body]`。同じ操作番号・同じ内容の再送は現在の状態を200（`replayed:true`）、内容違いは409 `operationId`。接頭辞 `mtp:` は既存の `sst:`・`erb:` 等と重ならない（`src` を grep して未使用を確認）。
- 版の照合：`BEGIN IMMEDIATE` の中で 操作者の再確認→冪等照合→`expectedVersion` と現在の版（行なし＝0）の比較→行なしで0なら INSERT（版1）、あれば `UPDATE … WHERE KindId=? AND Version=?` の行数が1であることを確認して版+1→監査→コミット。途中失敗は全体を巻き戻す（`SiteSettingsEditService.SaveAsync` と同じ形）。
- 409 `version`：`{ error, code: "version", currentVersion }`（前例 `siteVersion` と同じ形）。
- 400 `template`：`{ error, code: "template", errors: ["missing-required", …] }`（4.1）。
- 流量：利用者別 `mail-template-save:<UserId>`（`AccountPasskeyUserLimiter`、窓は `EventAdminOptions.Window`）、上限 `MailTemplateSaveUserPermitLimit = 10`／窓。IP別 `EventCreationEndpoints.Policy`。検査ハーネスの緩い上限の一覧（`tests/Sem.EventAdmin.Checks/Harness.cs` の `Configure<EventAdminOptions>` 等）にも足す。

### 3.4 既定に戻す `POST /api/ui/admin/mail-templates/{kindId}/reset`

本文：`{ "operationId": "…", "expectedVersion": 3 }`（ちょうど2項目）。

- 行があれば `SubjectTemplate`・`BodyTemplate` を NULL・版+1（1.1）。行が無い（`expectedVersion=0`）か既に NULL のときは**何も書かずに現在の状態を200**（監査もしない。変化が無いため）【私の判断】。
- 冪等：保存と同じ `mtp:` の規則（正規形 `["reset", kindId, expectedVersion]`）。409 `version`／`operationId` も同じ。
- 成功200：3.2 と同じ形（`customized:false`、`subject`・`body` は既定）。
- 流量：保存と同じ枠を共有。

### 3.5 プレビュー `POST /api/ui/admin/mail-templates/{kindId}/preview`

本文：`{ "subject": "…", "body": "…" }`（ちょうど2項目。`operationId`・`expectedVersion` は持たない）。

- **副作用なし**（Q35=A）：DBへ書かない・監査しない・メールを送らない・ログに入力を出さない。読むのは権限の確認だけ。
- 合成の見本値（種類ごとのコード定数。例：`event_title`＝「秋のセッション」、日時は固定の合成時刻）で `MailTemplateRenderer.Render` を呼ぶ。実在の利用者・イベントのデータは使わない。`service_name` は送信時と同じ値（Q37=B なら保存済みのサービス名、A なら `SEM`）。
- 200（検証に通らなくても200で結果を返す）：

```json
{ "ok": true, "subject": "【SEM】まもなく開催です：秋のセッション", "body": "…（安全の一文まで含めた完成形）", "errors": [] }
```

`ok:false` のときは `subject`・`body` が空で `errors` に原因コード。

- 本文上限：保存と同じ32KiB。流量：利用者別 `mail-template-preview:<UserId>` 上限 `MailTemplatePreviewUserPermitLimit = 30`／窓、IP別 `EventCreationEndpoints.Policy`。
- 管理者自身へのテスト送信APIは**作らない**（Q35=A）。

### 3.6 共通項目（Q37=B のときだけ）

- `POST /api/ui/admin/mail-templates/common`（本文 `{operationId, expectedVersion, serviceName, signature}`）と `POST /api/ui/admin/mail-templates/common/reset`。冪等・版・流量は保存と同じ規則（正規形の先頭を `"common"`／`"common-reset"`）。`common` は種類IDの形式（`[a-z]…` かつ `.` を含む）と衝突しないよう、ルートを種類IDより先に登録する【案】。
- 検証：サービス名は前後の空白を除いて1〜30字・1行・制御／書式文字不可（`SiteSettingsEditRules.Clean` と同じ判定）。署名は0〜200字・改行可・他の制御文字不可・`{{` と `}}` を含まない。

### 3.7 エラー語の一覧

| 状態 | code | 場面 |
|---|---|---|
| 400 | `body`（JSONの形・余分／欠落／重複／型違いの項目・CSRF）／`operationId`／`expectedVersion`／`template`（レンダラーの検証・試し展開。`errors` 付き）／`serviceName`／`signature` | 入力 |
| 401 | — | 未ログイン |
| 403 | — | 全体管理者でない・限定セッション |
| 404 | — | 種類が編集可能でない |
| 409 | `version`（`currentVersion` 付き）／`operationId` | 競合 |
| 429 | — | 流量 |
| 500 | — | 失敗（詳細は返さない・記録しない） |

## 4. 保存時の検証と、送信時の読み出し

### 4.1 保存時の検証【案】

順に行い、1つでも外れたら**保存しない**（部分保存なし）。

1. JSON の形（3.3）。文字列が変換できない（孤立サロゲート等）なら400 `body`（`SiteSettingsEditRules.Parse` と同じ扱い）。
2. 本文の改行を LF に正規化（CRLF・CR→LF）。件名は変えない（前後の空白も除かない。制御文字は次の検証で拒否される）。
3. **`MailTemplateRenderer.Validate(kindId, subject, body)` を必ず通す**。空でなければ400 `template`（`errors` は原因コード）。
4. **合成見本値での試し展開**：`MailTemplateRenderer.Render(kindId, subject, body, 見本値)` が `Ok` であること。外れたら400 `template`（`subject-result-invalid` 等）。プレビューと同じ見本値を使う。
5. 安全の一文：**保存の対象に無い**。APIの項目に無く（余分な項目は400 `body`）、表にも列が無い。展開時に `FixedTrailer` が必ず付くので、テンプレートの記述で消す・変えることはできない（Q34=A）。本文に同じ文を書いても重複して表示されるだけで、固定部品は変わらない。
6. 長さ：件名1〜120、本文1〜4000（UTF-16 単位。`Validate` が見る）。展開後の上限（件名400・本文24000）は `Render` が見る。

【未決】本文中のURLの直書き（`http://`・`https://`・`javascript:` 等）を業務通知でも拒否するかは **Q38**（8章）。レンダラーは現状この検査を持たない【事実：`MailTemplate.cs:18-45`】。

### 4.2 送信時の読み出し【案】

ワーカーが保存文面を `MailTemplateOverride` として渡す箇所は3つ【事実：呼び出し行】。

| 箇所 | 種類IDの決め方 | 渡し方 |
|---|---|---|
| `NotificationWorker.Mail.cs:112`（`VerifyMailAsync`） | `MailTemplateValues.ForBusiness(row.Kind, payload).KindId`（純粋関数。代理の印で4種に分かれる） | `BusinessMailComposer.Compose(row.Id, row.Kind, payload, template)` |
| `NotificationWorker.EventMail.cs:153`（`VerifyEventMailAsync` 相当） | `MailTemplateValues.ForEvent(row.Kind, …).KindId`（開催・準備・開始） | `EventMailComposer.Compose(…, template)` |
| `NotificationWorker.Digest.cs:103`（`VerifyDigestAsync`） | 常に `digest.daily` | `DailyDigestComposer.Compose(…, template)` |

- 読み出しは新設の `MailTemplateStore.FindAsync(db, kindId, ct)`（Sem.Web、`Runtime/Delivery/`）：`MailTemplates` を `AsNoTracking()` で `KindId` の PK 検索し、件名・本文が NULL でなく、かつ `MailTemplateCatalog.Find(kindId) is { Editable: true }` のときだけ `MailTemplateOverride` を返す。それ以外は null（＝既定文面）。
- 読み出しは既存の「送信直前の再確認」（同じ `db`・読取だけ）の最後、`Compose` の直前で行う。`ForX` が投げる `ArgumentException` は既存の `catch (ArgumentException)` の中に入れて扱いを変えない。
- 読み出しの失敗（`SqliteException` 等）は**既定文面で送る**（null 扱い。固定語と種類IDだけを `Console.Error` へ。前例：`MailTemplateComposition.Build`）。文面の表が読めないことを理由に送信を止めない【私の判断。第2段の「送信は止めない」に揃える】。
- **キャッシュしない**【私の判断】：送信1通ごとに PK 検索1回で軽い。送信時点の版を使う規則（`MAIL-TEMPLATE-PLACEHOLDERS.ja.md` 1-2：登録・解除は送信時に組み立てる）がそのまま保てる。保存直後の送信にも新しい文面が使われ、無効化の仕組みが要らない。
- Q37=B のとき、`service_name`・`signature` の値も同じ周期で `MailTemplateSettings` から読み、`MailTemplateValues` の `"SEM"` 定数の代わりに使う（行なし＝`SEM`・空）。`MailTemplateValues.ForX` に共通値を渡す引数を足す。**既定（行なし）のとき出力は現行と1文字も違わない**ことを検査で確かめる。
  - 注意【事実】：`MailTemplateComposition` は既定文面について「値が無害化で変わるなら直書きへ退避」する（`Unaltered`）。直書き（`ComposeLegacy`）は `SEM` 固定なので、サービス名を変えた環境で値が無害化に引っかかると、直書きへ倒れて「SEM」表記に戻る。この退避は「既定文面でも展開できない」まれな場合だけで、送信は止まらない。第3段では `ComposeLegacy` を変えない（既定出力の同一性の基準のため）【私の判断】。

### 4.3 保存文面が展開不能のときの規則【事実：既存の規則をそのまま使う】

`MailTemplateComposition.Build`：編集文面→（展開できない）→既定文面→（それも不可）→現行の直書き文面。送信は止めない。記録は固定語と種類IDだけ（理由・値・アドレスは出さない）。第3段はこの規則を変えない。

### 4.4 カタログと保存文面の食い違い

- コードの更新で必須項目が増えた・項目名が変わった等で、保存済みの文面が `Validate` を通らなくなった場合：送信時は 4.3 で既定へ倒れる。一覧・取得APIは `valid:false` を返し、画面（第4段）が「この文面は使われていません（既定で送っています）」と示せるようにする。**自動で行を書き換えない**。
- 表に、カタログに無い種類IDの行がある場合（将来の差し戻し等）：送信側・APIとも無視する（404・送信は既定）。

## 5. 監査と個人情報

### 5.1 監査【案】

| 事象 | `Action` | 書くとき |
|---|---|---|
| 文面の保存 | `MailTemplateUpdated` | 3.3 の成功（新しい版を書いたとき）。再送（`replayed`）は書かない |
| 既定に戻す | `MailTemplateReset` | 3.4 で実際に NULL にしたとき |
| 共通項目の変更（Q37=B） | `MailTemplateSettingsUpdated`／`MailTemplateSettingsReset` | 3.6 |

- `Id`＝冪等キー（`mtp:…`。3.3）、`ActorId`＝操作者、`EntityId`＝`"mail-template:" + kindId`（共通項目は `"mail-template:common"`）、`At`＝秒。**保存と同じコミット**。
- `Detail`（1〜1000字の CHECK 内）＝サーバーが組み立てる短い要約だけ：`種類：<日本語名>／版 <旧>→<新>／件名 <N>字・本文 <M>字／内容 <SHA-256 の16進先頭12字>`。既定に戻すは `種類：<日本語名>／版 <旧>→<新>／既定に戻した`。
  - **件名・本文・署名・サービス名の文字そのものは書かない**（`Detail` にもログにも）。ハッシュは件名と本文を `JSON配列[subject, body]` で直列化した値の SHA-256（同じ内容かどうかを照合するための不変識別。復元はできない）。
- 表示：`EventAuditReader.ActionLabels` に `MailTemplateUpdated`→「メール文面の変更」、`MailTemplateReset`→「メール文面を既定に戻す」（共通項目も同様）。`GlobalAuditReader` の `Entity()` は `mail-template:` を「その他」として扱う現状のままでも表示は壊れないが【事実：`GlobalAuditReader.cs:69-79` は未知の EntityId を「その他」へ】、種類の日本語名を出すため `mail-template:` の分岐を1つ足す【案】。
- 失敗（検証拒否・409・権限なし）とプレビューは監査しない（状態を変えないため）。ログは固定語の段階・原因コードだけ。

### 5.2 個人情報の扱い

- 保存する文面は管理者が書いた定型文で、差し込みの値（イベント名・表示名・理由等）は保存しない（送信時に展開し、展開結果も保存しない）。
- APIの応答は文面・カタログ・版・時刻だけ。メールアドレス・利用者ID・他人の表示名を出さない（`UpdatedBy` は返さない）。
- プレビューは合成見本値だけを使い、実在の利用者・イベントを読まない。
- 新表はバックアップ・復元で DB と同じ扱い（`UpdatedBy` に利用者IDを持つため）。イベント単位のロールバックでは戻らない（1.4）。

## 6. 認証メール（リンク付き4種）との境界と、Q33 の差し込み口

### 6.1 この段の範囲

- 保存・APIの対象は**業務通知8種だけ**（`MailTemplateCatalog.Editable`）。認証・通知10種（`join.verify`・`passkey.add.verify`・`email.change.verify`・`recovery.link` のリンク付き4種と、通知6種）はカタログに無いので、APIは404、表に行があっても送信側は無視する（4.4）。
- 認証メールの送信経路（`JoinService`・`AccountPasskeyService`・`EmailChangeService`・`PasskeyRecoveryService` 等、Sem.Authentication）はこの段で触らない。

### 6.2 第5段で足すもの（拡張点）【案】

1. **カタログ**：10種の定義を足し、`MailTemplateDefinition` に `RequiresReauth`（リンク付き4種＝true）を足す。`{{link}}` は本文に1〜2回必須・件名不可、URLの直書き禁止（`MAIL-TEMPLATE-PLACEHOLDERS.ja.md` 4-6）をレンダラーの検証へ足す。**表・migration は変えない**（`KindId` の CHECK は形式だけのため。1.2）。
2. **再認証（Q33=A）**：`BoundActionReauthentication` を再利用する【事実：`BoundActionReauthentication.cs:31-41` は用途 `event-rollback` だけを受け付ける】。
   - 用途 `mail-template` を `RequirePurpose` の許可に足す（Sem.Authentication の変更。`IPasskeyReauthentication` を Sem.Authentication の外で参照しない規則を守る＝`authentication-source-checks.py`）。
   - options の発行：`POST /api/ui/admin/mail-templates/{kindId}/reauth-options`、本文 `{operationId, expectedVersion, contentHash}`（`contentHash`＝`SHA-256(UTF-8(subject + NUL + body))` の16進64字）。`RequiresReauth` でない種類は404。
   - 束縛：`binding = sha256hex(JSON配列["mail-template/v1", kindId, expectedVersion, operationId, contentHash])`。サーバーは保存要求の本文から `contentHash` を作り直すので、再認証のあとで文面をすり替えると通らない。
   - 保存（3.3）の本文に `credential` を足す（`RequiresReauth` の種類では必須・それ以外は今までどおり余分として400）。順序は「冪等照合（再送なら消費せず保存済みの結果）→ `ConsumeAsync` → `BEGIN IMMEDIATE`」。`ConsumeAsync` は成功時に署名カウンターをDBへ書くため、書込みトランザクションを開く**前に**呼ぶ（`EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md` 3.2-2）。失敗は400 `reauthentication`（理由を区別しない）。
   - 失敗ロック：`EventRollbackReauthLock` と同じ型の利用者別ロック（または用途を引数に取る形へ一般化）を使い、`EventAdminOptions` に専用の調整値を足す。
   - 既定に戻す（3.4）は**再認証を求めない**【私の判断】：戻せるのはコードの既定文面だけで、フィッシング文面を作れないため。
3. **送信側**：各認証サービスの本文組み立てを `MailTemplateComposition.Build` 相当へ通し、`MailTemplateStore` から読む。Sem.Authentication から Sem.Web の型をどう参照するか（レンダラーの置き場所）は第5段の設計で決める【未確認：プロジェクト参照の向き】。

第3段のAPIは、第5段で上の2の項目を**足すだけ**で済むように、(a) 保存要求の厳格な項目検査（余分な `credential` は400）、(b) 冪等照合を保存処理の先頭に置く、(c) 書込みは `BEGIN IMMEDIATE` の1か所、の形にしておく。

## 7. PR分割案と各PRの検査観点

1接続＝1PR。順序は ③-1 → ③-2 → ③-3（第4段の画面はその後）。

| PR | 内容 | migration | 依存 |
|---|---|---|---|
| **③-1 保存モデル** | 1章のモデル・migration（`manual`）・provenance・分類台帳・`storage-source-checks.py`・`Sem.Storage.Checks`・`EventSnapshotCatalog.Excluded`・FOUNDATION。**どのコードも新表を読み書きしない**（前例：`AddMailSettings`①、`AddEventRollbackOperations`③b） | **あり** | なし |
| **③-2 送信側の読み出し** | `MailTemplateStore.FindAsync`、ワーカー3か所で `template` を渡す、（Q37=B なら）共通項目の読み出しと `MailTemplateValues` への引数。**書く経路はまだ無い**ので本番の動作は変わらない（行が無い＝既定） | なし | ③-1 |
| **③-3 API** | 3章の5（＋共通項目2）エンドポイント、`MailTemplateEditService`、見本値・日本語名の定数、監査・ラベル、流量の調整値 | なし | ③-1・③-2 |

送信側（③-2）をAPI（③-3）より先にする理由【私の判断】：APIが先に入ると「保存できたが送信に使われない」期間ができる（未接続を成功に見せない、CLAUDE.md 2）。逆順なら、APIが入った時点で保存がすぐ送信に効く。③-2 の検査は表へ直接行を入れて行う。

各PRの検査観点（すべてローカル・CI。合成データ・一時SQLite・偽SMTP・偽の時計。実メール・実DB・実鍵・実volumeに触れない）：

- **③-1**：`python3 scripts/storage-source-checks.py`、`dotnet run --project tests/Sem.Storage.Checks -c Release`（新migrationの更新・CHECK・FK Restrict・既存行の不変）、`dotnet run --project tests/Sem.Hosting.Checks -c Release`（スナップショット分類の網羅、`migration-classes.json` の照合）。生成物の確認（`Up()` が `CreateTable`・`CreateIndex` だけ、既存migrationの変更なし、スナップショットの削除行が0か極小）。
- **③-2**（`tests/Sem.Notification.Checks`）：
  1. 行なし・件名本文 NULL（既定に戻した）の両方で、8種の出力が現行（`ComposeLegacy`）と完全一致。
  2. 有効な保存文面が、業務・開催／準備／開始・ダイジェストの各経路で使われる（件名・本文が期待どおり、末尾に `FixedTrailer`）。
  3. `Validate` を通らない保存文面（例：必須欠落を表へ直接入れる）で既定文面へ倒れ、送信は成功し、記録に文面・値・アドレスが無い。
  4. カタログに無い種類IDの行・編集不可の種類IDの行は無視される。
  5. 保存直後の次の送信に新しい版が使われる（キャッシュしないこと）。
  6. 文面の表の読み出しが失敗しても既定で送られる。
  7. Q37=B：共通項目の行なしで出力不変、サービス名・署名を入れると件名・本文に反映され、署名が空なら空行が増えない。
- **③-3**（API。`Sem.Authentication.Fixture` の合成認証ホスト、実HTTPS経路）：
  1. 権限：未ログイン401、一般・担当管理者403、限定セッション403、全体管理者200。権限なしに入力検査の結果を返さない（壊れた本文でも403）。
  2. 種類：未知・編集不可5種・認証10種の識別子は404（同じ本文）。
  3. 保存：`Validate` の各原因コードで400 `template`、試し展開の失敗で400、余分な項目（`credential`・`trailer` 等）で400 `body`、CRLF の正規化、長さ上限ちょうど・超過。
  4. 版：409 `version`（`currentVersion`）、行なしで `expectedVersion=1` は409、既定に戻した後に古い版で保存すると409（ABA が起きない）。同時2要求で1つだけ成功。
  5. 冪等：同じ `operationId`・同じ内容の再送は200 `replayed:true` で監査が増えない、内容違いは409 `operationId`。
  6. プレビュー：DBの全表の指紋が前後で同じ、`Audits` が増えない、偽SMTPへ送信が無い。合成見本値だけが出る。
  7. 監査：`MailTemplateUpdated`／`MailTemplateReset` が1件ずつ・同じコミット。`Audits` 全体を検索して、合成の件名・本文の断片が**どこにも無い**こと。`Detail` が1000字以内。
  8. 応答：メールアドレス・利用者ID・他人の表示名を含まない（合成の値で全文検索）。no-store。
  9. 流量：保存・プレビューの利用者別429。
  10. 保存→（③-2 の経路で）送信の結合：保存した文面で偽SMTPに届く件名・本文。
- 実施できないもの（未実施として区別して報告）：実SMTPでの到達・受信側での見え方、実DBへの migration 適用、実機。

## 8. 利用者に確認が必要な点

### Q37 共通項目（サービス名・署名）を第3段で保存できるようにするか

- **B（推奨）**：第3段で `MailTemplateSettings`（サービス名・署名）を同じ migration で足し、共通項目のAPI（3.6）と送信側の読み出しも入れる。既定は `SEM`・署名なしで、出力は今と同じ。要望「冒頭の SEM 表記を変えられる」を、8種を1つずつ書き換えずに1か所で満たせる。migration を後から別に足すと manual の適用がもう1回要るため、まとめるのが安い。
- A：第3段は種類ごとの文面だけ。サービス名は `SEM` のまま固定し、変えたい場合は各文面の `{{service_name}}` を文字で書き換えてもらう。表・APIが少ない。
- C：既存のサイト名（`ServiceSettings.Name`）をそのまま使う。設定画面は増えないが、サイト名を設定済みの環境では**全メールの「SEM」が即座にサイト名に変わる**（行が無い環境の既定は `SESSION ROOM`）。今の出力が変わるため推奨しない。

### Q38 業務通知の本文に、URLを直接書けるようにするか

- **A（推奨）**：書けない（`http://`・`https://`・`javascript:` 等の直書きを保存時に拒否）。全体管理者のセッションが乗っ取られた場合に、正規の送信元から偽のリンク入りメールを全参加者へ送られる危険を減らす。必要になれば後で緩められる（逆は既存の保存文面との食い違いを生む）。第5段の認証メールと同じ規則になる。
- B：書ける。サイトのURLや外部の案内ページを自由に載せられるが、上の危険が残る（業務通知8種には再認証が無い＝Q33 は認証4種だけ）。

## 9. 私の判断（確認不要・覆せる）

- 過去版の履歴は表に持たない（1.1。`MAIL-TEMPLATE-PLACEHOLDERS.ja.md` 5-2 を引き継ぐ）。
- 「既定に戻す」は行を消さず NULL＋版+1（1.1。ABA を防ぐ。同文書 5-1 の削除案を上書き）。
- `KindId` の CHECK は形式だけ（1.2）。
- 権限なしは403（2章。サイト設定に合わせる）。
- 既定に戻すときに変化が無ければ書かず監査もしない（3.4）。
- 送信時はキャッシュしない。読み出し失敗は既定で送る（4.2）。
- 第3段では `ComposeLegacy`（直書き）を変えない（4.2）。
- PRは ③-1 保存 → ③-2 送信側 → ③-3 API の順（7章）。
- 第5段の「既定に戻す」は再認証を求めない（6.2）。

## 10. 未確認の事柄

- 合成見本値の具体（種類ごとの日時・曲名など）。③-3 で定数として決める。
- 第5段で Sem.Authentication の送信経路からレンダラー・`MailTemplateStore` をどう参照するか（プロジェクト参照の向き。6.2-3）。
- `EventAdminOptions` に置く流量の値（10／30）は暫定。既存の `SiteSettingsUserPermitLimit = 30`（`EventCreationEndpoints.cs:50`）より保存を厳しくした。

## 11. 読んだ主なファイル

- `CLAUDE.md`、`docs/runtime/MAIL-TEMPLATE-PLACEHOLDERS.ja.md`（全文）、`docs/runtime/NOTIFICATION-CHANNELS-DESIGN.ja.md`（全文）、`docs/runtime/EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md`（3章・4.8〜6章）
- `src/Sem.Web/Runtime/Delivery/MailTemplate.cs`（全文。第2段の差分は `git show 498ea40`）、`BusinessMail.cs`・`DailyDigest.cs`・`Delivery/EventMailComposer.cs`（第2段の差分のみ）
- `src/Sem.Web/Runtime/Delivery/NotificationWorker.Mail.cs:85-118`、`.EventMail.cs:130-156`、`.Digest.cs:85-106`、`.Retention.cs:1-40`
- `src/Sem.Web/Runtime/SiteSettingsEditService.cs`・`SiteSettingsEditEndpoints.cs`（全文）、`GlobalAuditReader.cs`（全文）、`EventRollbackReauthLock.cs`（全文）
- `src/Sem.Authentication/BoundActionReauthentication.cs`（全文）、`MailSettingsEndpoints.cs:180-215`・grep
- `src/Sem.Hosting/EventSnapshotCatalog.cs`（全文）、`BackupRestorer.cs:1-130`・grep、`migration-classes.json`（末尾）
- `src/Sem.Storage/Models/Core/CoreModels.cs:1-90`、`Models/Runtime/Models.cs:24-26`、`Data/ApplicationDbContext.cs`（grep・該当行）、`scripts/storage-source-checks.py`（grep・該当行）
- 読まなかったもの：`*.Designer.cs`、`ApplicationDbContextModelSnapshot.cs`、`wwwroot/qa/`、`wwwroot/*.md`、Notion台帳

## 付録A. 利用者の回答（2026-12-17）

- **Q37=B**：サービス名・署名の共通項目を、同じ migration の `MailTemplateSettings`（既定は「SEM」・署名なしで、出力は今と同じ）として保存できるようにする。
- **Q38=A**：業務通知8種の本文に URL（リンク）を書くことは、保存時に拒否する。

## 付記B. 認証まわりの通知6種（T30 ⑤ 段階A、実装済み）

- 対象：`join.notice`・`passkey.added`・`passkey.deleted`・`email.change.unavailable`・`email.changed`・`recovery.completed`（リンクなしの本人宛の知らせ）。リンクつき4種（`join.verify`・`passkey.add.verify`・`email.change.verify`・`recovery.link`）は再認証（`mail-template` 用途）とあわせた段階Bで足す。この段で `MailTemplateCatalog.Editable` は14種、編集画面・APIの一覧にも載る（`group` は業務通知＝`business`、認証まわり＝`authentication`）。
- 既定の件名・本文は現行の直書きと同一出力（サービス名が既定「SEM」のとき。検査で6種ともバイト一致を確かめる）。安全の一文は種類ごとの固定部品（`FixedTrailer`、先頭に空行つき）で、業務通知のような導入文・「送信専用」の案内は持たない（現行の文面と同じ）。`join.notice` のログイン画面のアドレスはシステムが入れる値 `{{site_url}}`（URLは「値」としては入るが、テンプレートの記述に書くことは Q38=A のとおり拒否）。
- 送信側：`Sem.Authentication` は Sem.Web の型を参照できないため、差し込み口 `IAuthMailTemplates`（`Sem.Authentication.Mail`）を置き、実装 `AuthMailTemplates`（Sem.Web）が `MailTemplateStore`＋`MailTemplateComposition.Build` で作る。登録は実配置の `AddSemAuthMailTemplates()` だけ。口が無い・失敗したときは各サービスの直書き文面で送る（送信は止めない）。`join.notice` はコミット後に文面を作る（トランザクションの中で表を読まない）。
- migration は無し（`KindId` の CHECK は形式だけ）。共通項目（サービス名・署名）はこの6種にも入る。

## 付記C. 認証まわりのリンクつき4種（T30 ⑤ 段階B-1、実装済み）

- 対象：`join.verify`・`passkey.add.verify`・`email.change.verify`・`recovery.link`。送信側は4サービスとも保存表・共通項目を通す（編集文面→既定→現行の直書き）。既定の出力は現行と同一（検査で1文字違わず一致）。
- 差し込み値：`{{link}}`（本文に1〜2回必須・件名不可。値として入るのでURLは本文の記述に書かない）、`{{valid_for}}`（有効期間の文言。固定部品の中だけで使う）。有効期間の文と安全の一文は、一体の固定部品（`FixedTrailer`）としてシステムが付ける。テンプレートの記述では消せず、実際の期限と食い違わない。レンダラーは固定部品の中の `{{…}}` だけをシステムの値で展開する。
- この段（B-1）ではAPIも編集できなかった（`UserEditable=false`）。B-2a で下の付記Dのとおり再認証つきの保存を入れた。

## 付記D. リンクつき4種の再認証つき保存API・画面（T30 ⑤ 段階B-2a／B-2b、実装済み）

- 用途 `mail-template` を `BoundActionReauthentication` に追加（Sem.Authentication の変更。呼べるのは `EventSnapshotService` と `MailTemplateEditService`／`MailTemplateEditEndpoints` だけ。`authentication-source-checks.py` が確かめる）。
- `POST /api/ui/admin/mail-templates/{kindId}/reauth-options`：本文 `{operationId, expectedVersion, contentHash}`（`contentHash`＝`SHA-256(UTF-8(subject + NUL + body))` の小文字16進64字）。`RequiresReauth` でない・未知・編集不可の種類は404。応答 `{options, expiresAt}`。
- 束縛 `sha256hex(JSON配列["mail-template/v1", kindId, expectedVersion, operationId, contentHash])`。保存要求の本文からサーバーが作り直すので、再認証のあとで文面をすり替えると通らない。操作者（セッション）にも束縛される。
- 保存（`POST …/{kindId}`）：`RequiresReauth` の種類は本文 `{operationId, expectedVersion, subject, body, credential}` のちょうど5項目（それ以外の種類へ `credential` を付けると余分な項目として400）。順序は「入力・文面の検査（失敗は資格情報を消費しない）→ 冪等照合（同じ操作番号の記録があれば再認証を消費せず、保存済みの結果／操作番号の衝突）→ 失敗ロック → 再認証の消費（BEGIN IMMEDIATE の前）→ 通常の保存」。失敗は理由を区別せず 400 `reauthentication`。
- 失敗ロック `MailTemplateReauthLock`（ロールバックとは別の計数・調整値 `MailTemplateReauthFailureLimit`＝5・`…Window`＝15分）。上限でoptions・保存とも 429 `reauth-locked`。options発行は利用者別 `MailTemplateReauthUserPermitLimit`＝10回/窓。
- 「既定に戻す」は再認証を求めない（6.2）。`GET …/{kindId}` は4種も返す。一覧（`GET …/`）にも出す（`ListReauthKinds=true`、18種。種類の詳細に `requiresReauth`）。画面（B-2b）は保存の確認のあと、`reauth-options`→`navigator.credentials.get`→保存の順に進み、再認証の結果（credential）は画面に残さない。再認証に失敗・取消・429（reauth-locked）のときは入力を残して案内する。
