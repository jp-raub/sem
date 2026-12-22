# メール設定のWeb UI化（設計）

> 履歴：これは初期設計。環境変数 `SEM_MAIL_*` の記述は T31 段2で廃止済み（現行は [MAIL.ja.md](MAIL.ja.md)・[MAIL-SETTINGS-REWORK-DESIGN](MAIL-SETTINGS-REWORK-DESIGN.ja.md)）。

メール送信設定（SMTP）を、環境変数ではなくWeb UIで設定・変更できるようにするための**設計書**。このPRは文書だけで、コード・migration・`wwwroot`・`Program.cs` は変更しない。要件の正本はNotion「要件・整合性・テスト観点」（F02／F11）。送信基盤の現行契約は [MAIL](MAIL.ja.md)、実配置手順は [PUSH-MAIL-SETUP](PUSH-MAIL-SETUP.ja.md)。

タグ：【事実】＝リポジトリで確認した内容（根拠のファイル行つき）／【推測】＝未確認の見込み／【判断】＝本書の提案（利用者の確認待ちは末尾の QMAILx）。

利用者の決定（変更しない）：特権設定の画面で初回設定し、のちに管理者が変更できる。環境変数は使わない。**メールが実際に届くことの確認（メール検証）を最終の切り替え条件にする**。差出人名などの表示名もWeb UIで設定する。秘密値はコード・PR・ログ・Notionへ出さず、保存はデータ保護の対象にする。

## 1. 現状

### 1.1 送信基盤

- 【事実】送信抽象は `ISemEmailSender.SendAsync`。結果は `Accepted`／`NotConfigured`／`TransientFailure`／`PermanentFailure` で、例外を業務へ投げない（`src/Sem.Authentication/Mail/ISemEmailSender.cs:6,28-32`）。`OutgoingEmail` は宛先・件名・Message-IDの改行・NULを拒否する（同 `:22-24`）。
- 【事実】設定は `MailSettings(Host, Port, Security, From, Username, PasswordFile)`。6つの環境変数 `SEM_MAIL_*` から読み、全て未指定なら `null`、一部だけ・不正なら例外（`MailSettings.cs:8-44`）。**差出人は表示名なしのアドレスだけ**（`:31` が `address.Address != from` を拒否）。パスワードは値ではなく**絶対パスのファイル**（`:40-41`）。
- 【事実】`SmtpEmailSender` は MailKit。送信のたびにパスワードファイルを読み、読めない・空なら `NotConfigured`（`SmtpEmailSender.cs:27-33`）。TLSはSTARTTLS／暗黙TLSだけで証明書検証は既定（`:9,16`）。From は `MailboxAddress.Parse(settings.From)`（`:38`）。
- 【事実】DIは起動時に1回だけ決まる：設定ありなら `MailSettings` と `SmtpEmailSender` をsingleton、無ければ `DisabledEmailSender`（`MailServiceCollectionExtensions.cs:9-15`、呼び出しは `src/Sem.Web/Program.cs:44`）。**実行中に設定を差し替える仕組みは無い。**
- 【事実】`ProductSettings.Load` が `MailSettings.Load(env)` を読む。demo配置に `SEM_MAIL_*` があれば `SEM_PRODUCT_MIXED_CONFIGURATION` で起動拒否（`src/Sem.Hosting/ProductSettings.cs:14,35`）。

### 1.2 送信器の利用者

- 【事実】`ISemEmailSender` を注入して使う：`JoinService.cs:94`、`EmailChangeService.cs:38`、`AccountPasskeyService.cs:55`、`PasskeyRecoveryService.cs:42`、`PasskeyRecoveryCompletionService.cs:36`、`NotificationWorker.cs:23`（登録・解除メール＝`BusinessNotifications`、日次ダイジェスト）。
- 【事実】`NotificationWorker` は `NotConfigured` を試行に数えず1分後へ回し、24時間で `Expired`（`NotificationWorker.Mail.cs:14,84-85`）。登録・解除メールの宛先等は Data Protection（目的 `SEM.BusinessMail.v1`）で保護した列にだけ置く（`src/Sem.Web/Runtime/BusinessMail.cs:15,22`）。
- 【事実】運用者コマンドは DI を通さず `new SmtpEmailSender(product.Mail)` で直接送る：`setup-privileged`（`src/Sem.Hosting/HostOperator.cs:47,86-88`）と緊急復旧（`HostOperator.Emergency.cs:26,63`）。**どちらもメール設定が無いと `mail-not-configured` で拒否する。**

### 1.3 特権設定

- 【事実】特権アカウントの作成と確認リンクの発行は運用者コマンド `--host-operator setup-privileged` だけ。HTTPに作成・発行の経路は無い（`docs/auth/PRIVILEGED-SETUP.ja.md:8-9,84`、`PrivilegedSetupOperator.cs:22-27`）。
- 【事実】確認リンクは**メールでだけ**届き、コマンド出力にトークンを出さない（`PRIVILEGED-SETUP.ja.md:28,40`）。公開APIは `/api/setup/{status,confirm,passkey-options,complete}` で、完了で `Initialized=1`・全体管理者・`Bootstrap=1` になる（`PrivilegedSetupService.cs:106-142`）。
- 【事実】画面 `#/account/setup`（`ProductUI/setup-view.js`）は固定mockに専用画面が無いため、復旧・招待登録の既存DOMで構成している（`docs/ui/PRIVILEGED-SETUP-CONNECTION.ja.md:7-8,27-31`）。
- 【事実】**メール設定は特権設定より前に必要**：`setup-privileged` は確認メールを送れない配置では何も作らない（`HostOperator.cs:47`）。よって「特権設定の画面でメールを設定する」は現行の順序と循環する（4.1・QMAIL1）。

### 1.4 保存・鍵・権限の前提

- 【事実】Data Protection の鍵は `/data/keys` に**平文XML（0600）**（`docs/auth/INIT-STORAGE-DEPLOY.ja.md:45`）。保全・バックアップは DB と `keys/*.xml` を一緒に持つ（`docs/runtime/DAILY-BACKUP-DESIGN.ja.md:193`）。
- 【事実】単一行の設定は `ServiceSettings`（`Id=1`、送信記録の保持日数など。`src/Sem.Storage/Models/Core/CoreModels.cs:5-13`）や `BackupSchedule`（`:16-24`）の流儀。全体スイッチは Epoch＋`expectedEpoch` の条件付きUPDATE（`docs/ui/MANUAL-PUSH-ACTIVATION-CONNECTION.ja.md` の「保存・Epoch」）。
- 【事実】監査は `Audits`（`ActorId`・`Action`・`EntityId`・`At`・`Detail`。Detail は秘密・メールを含めない短文、`src/Sem.Storage/Models/Runtime/Models.cs:24-26`）。
- 【事実】パスキーでの再認証（UV必須、セッション発行なし）は `IPasskeyReauthentication`（`src/Sem.Authentication/PasskeyReauthentication.cs:8-18`）で、メール変更・パスキー追加が使う（`AuthenticationPipeline.cs:44-53`）。
- 【事実】特権アカウント（`Bootstrap`）の権限は管理画面のAPIでは変えられない（`src/Sem.Web/Runtime/AdminRoleEditService.cs:174-175`）。
- 【事実】新しいmigrationは分類台帳 `src/Sem.Hosting/migration-classes.json` へ区分（`auto`／`manual`）・`kinds`・`authSafe`・`sha256` を宣言し、`scripts/storage-source-checks.py` が整合を検査する（`docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md:108-111`）。
- 【事実】採用mockに SMTP・差出人・メール設定の画面や文言は無い（`wwwroot` を `SMTP|差出人|メール設定|送信元` で検索して0件。`qa/`・`*.md` は除外）。

## 2. 目的と非目的

目的：
- 実配置（`authenticated`）で、SMTP接続情報・差出人アドレス・差出人名をWeb UIから設定・変更できる。
- 変更は「候補を保存→テスト送信→受信の確認（メール検証）→切り替え」の順だけで有効になり、検証前・失敗時は旧設定のまま送る。
- 秘密値（SMTPパスワード／キー）は書込み専用で、Data Protection で保護して保存し、画面・API応答・ログ・監査・例外へ出さない。
- 最終的に `SEM_MAIL_*` 環境変数とパスワードファイルを廃止する。

非目的（本設計に含めない）：
- HTTP API型の送信（Brevo API 等）。【判断】SMTPのみ（QMAIL5）。
- 本文テンプレート・件名・文面の編集、宛先別の差出人、複数送信経路の振り分け・冗長化。
- 受信（バウンス処理・Webhook）、SPF／DKIM／DMARC の自動確認。DNS設定・Brevoでの送信ドメイン認証は従来どおり**利用者作業**。
- demo配置での送信（demoには送信器・本画面とも登録しない）。
- Push（VAPID）設定のWeb UI化。

## 3. 設定項目と保存先

### 3.1 項目

| 項目 | 入力 | 検証 | 秘密 |
|---|---|---|---|
| SMTPホスト | 文字列 | 253字以下・`Uri.CheckHostName` がDns。IPリテラルは拒否【判断】（7.1） | いいえ（ただし応答・ログへは出さない） |
| ポート | 選択 | 587／465／2525 の許可リスト【判断】（QMAIL6） | いいえ |
| 接続方式 | 選択 | `StartTls`／`SslOnConnect`。平文は選べない（現行と同じ） | いいえ |
| ユーザー名 | 文字列 | 256字以下・制御文字なし。空＝認証なし | 準秘密（応答では末尾を伏せる） |
| パスワード（SMTPキー） | **書込み専用** | 1〜1024字・制御文字なし。空送信＝「変更しない」 | **はい** |
| 差出人アドレス | 文字列 | `MailAddress.TryCreate` かつ表示名なし（現行 `MailSettings.cs:31` と同じ） | いいえ |
| 差出人名（表示名） | 文字列 | 1〜64字・改行／制御文字なし。ヘッダーは MimeKit の `MailboxAddress(name, address)` で符号化 | いいえ |
| 返信先 | 任意 | 差出人アドレスと同じ検証。【判断】初版は持たない（QMAIL7） | いいえ |

【判断】件名の接頭辞（サイト名）は既存の `ServiceSettings.Name` を使い、本設定に持たない。

### 3.2 データモデル案（migration は10章①で実装済み）

【判断】改訂（revision）を積む方式にし、「有効」「直前」を1行の状態表が指す。上書き保存をしないので、失敗・巻き戻しで旧設定が消えない。

- `MailSettingsRevisions`（追記のみ。秘密を含む列は1つ）
  - `Id`（GUID）、`Host`、`Port`、`Security`（CHECK：0/1）、`Username`（NULL可）、`ProtectedPassword`（NULL可。Data Protection 目的 `SEM.MailSettings.v1` で `Protect` した値。①の実装では `Protect(byte[])` の出力をそのまま BLOB で保存し、文字列・平文の列は持たない。10章）、`FromAddress`、`FromDisplayName`
  - `CreatedAt`・`CreatedBy`（利用者ID）、`VerifiedAt`（NULL可）・`VerifiedBy`、`State`（CHECK：`Draft`／`Verified`／`Superseded`）
  - CHECK：`Port` の許可値、`Username` と `ProtectedPassword` は両方NULLか両方非NULL（現行 `MailSettings.cs:32-35` と同じ規則）
- `MailSettingsState`（唯一の行 `Id=1`。行なし＝未設定）
  - `ActiveRevisionId`（NULL可）、`PreviousRevisionId`（NULL可）、`Epoch`（切替ごとに+1、`expectedEpoch` の条件付きUPDATE）、`ChangedAt`・`ChangedBy`
- 検証トークンは既存の `EmailTickets` を用途接頭辞 `mail-settings-verify:`＋改訂ID でハッシュして使う（`PrivilegedSetupService.cs:29-36` と同じ流儀。【推測】`EmailTickets` の列で足りるため表を増やさない）。

migration 方針：
- 【判断】migration は**実装PR①とは別の単独PR**で追加（`/sem-migration`）。適用済みmigration・`model-provenance.json` の由来は変えない。
- 【判断】分類台帳の区分宣言：`kinds=["create-table","create-index"]`、`authSafe=true`（`AspNetUsers` 等の認証表に触れない）、`class` は QMIG2 の流儀で **`auto` 候補**（表の追加だけ。最終判断は QMAIL9）。
- 【推測】旧イメージへ戻しても新表は読まれないだけで害は無い（表の追加のみのため）。

### 3.3 秘密値の保護

- 【判断】パスワードは受信直後に `IDataProtector("SEM.MailSettings.v1")` で保護し、平文はリクエスト処理と送信の間だけメモリに置く。`ToString` は伏せる（現行 `MailSettings.cs:13` と同じ）。
- 【判断】API は `passwordSet: true/false` だけ返す。値・長さ・ハッシュは返さない。
- 【事実】鍵は DB と同じ `/data` にあり、バックアップにも同梱される（1.4）。よって**DBと鍵の両方を持つ者には復号できる**。【判断】これは現行のパスワードファイル（同じvolume外ファイルを読める者には読める）と同等の扱いとし、バックアップの取扱い注意を配置文書へ追記する（QMAIL8）。
- 【判断】鍵のローテーション後も古い鍵で復号できる（Data Protection の既定。鍵は失効しても削除しない）。鍵を失った場合は `NotConfigured` になり成功扱いにしない（再入力を案内）。

## 4. 権限

### 4.1 初回設定（特権設定との循環の解消）

【事実】現行は「メール設定→`setup-privileged`→確認メール→特権画面」の順で、特権画面より前にメール設定が要る（1.3）。決定どおり「特権設定の画面で設定」するには、メール以外で特権画面へ入る経路が要る。

| 案 | 内容 | 長所 | 短所 |
|---|---|---|---|
| **A（既定案）** | `setup-privileged --link-to-terminal`：メール設定が無いときに限り、確認リンクを**運用者の端末へ1回だけ表示**（送信はしない）。特権画面に「メール設定」段階を加え、そこでテスト送信→**特権アカウント自身のアドレスでメール検証**し、検証できたら `EmailConfirmed` も満たす | 決定どおり画面で初回設定できる。メール検証が特権アカウントの本人確認も兼ねる | 現行の「出力にトークンを出さない」（`PRIVILEGED-SETUP.ja.md:40`）の例外になる。コンテナログに残らない実行方法（`docker run --rm`／`exec` の対話端末）に限定する注意が要る |
| B | 運用者コマンド `--host-operator mail-settings` が標準入力から設定を受け取りDBへ保存（環境変数ではない）。以後は画面で変更 | 既存の特権設定フローを変えない | 初回は画面ではなくCLI。決定の「特権設定の画面で設定」と一部ずれる |
| C | 初回だけ環境変数を残す | 実装が小さい | 決定「環境変数は使わない」に反する |

【判断】既定は A。端末表示は「アプリ停止中・volume操作権限あり」の運用者だけが実行でき（`PRIVILEGED-SETUP.ja.md:19,118`）、メール受信者と同等以上の信頼境界にある。**メール検証が完了するまで特権アカウントは有効化しない**（`complete` の条件に「有効なメール設定がある」を加える）。QMAIL1。

- 【判断】緊急復旧（`HostOperator.Emergency.cs:26`）は DB の有効設定を読む。有効設定が無ければ従来どおり `mail-not-configured`。

### 4.2 変更

- 【判断】変更できるのは**全体管理者（`IsAdmin=1`）**。特権アカウントも全体管理者なので含む（QMAIL2）。担当管理者・一般は404（`MANUAL-PUSH-ACTIVATION-CONNECTION` の非公開方針と同じ）。
- 【判断】**候補の保存と切り替えの直前にパスキー再認証（UV必須）**を要求する（`IPasskeyReauthentication`）。読取（伏せた値）は再認証なし。メール変更と同じ強さ（QMAIL3）。
- 【判断】限定セッション（登録用・復旧用・初期設定用Cookie）は403。ただし初回設定（4.1 A）だけは初期設定用の限定セッションで、`Initialized=0` の間に限り許す。

## 5. 切り替えと検証フロー

```
候補を保存（Draft）──テスト送信（検証リンク）──受信者がリンクを開きボタンで確認（Verified）──切り替え（Active）
     │                    │ 失敗（結果コードだけ表示）          │ 期限切れ・候補の変更で無効
     └── いつでも破棄      └── 旧設定のまま送り続ける            └── 旧設定のまま
```

1. **候補の保存**：入力検査（3.1）→再認証→ `Draft` の改訂を追加。有効設定は変えない。パスワード空欄は「直前の有効改訂から引き継ぐ」（保護済みの値を複製し、平文へ戻さない）。
2. **テスト送信**：候補の設定で、**操作者本人のアカウントのメールアドレス宛て**（任意の宛先へは送らない＝踏み台化の防止。QMAIL4）に検証メールを直接送る。送信結果は固定の結果コード（`accepted`／`auth-failed`／`tls-failed`／`connect-failed`／`rejected`／`timeout`）だけを返し、SMTP応答本文・ホストは返さない。`Accepted` は「受理」であって検証済みではない（1.1）。
3. **メール検証**：検証メールのリンク（256bitトークン。`EmailTickets` にハッシュだけ・30分【判断】・一回限り）を、**同じ操作者がログインした状態で開き、ボタン操作で**確認する（開いただけでは消費しない。既存の確認リンクと同じ流儀）。成功で改訂を `Verified`。
4. **切り替え**：`Verified` かつ検証から30分以内【判断】の改訂だけ。1トランザクションで `MailSettingsState` を `expectedEpoch` 条件付きで更新（`PreviousRevisionId`←旧 `Active`、`ActiveRevisionId`←候補、`Epoch+1`）。0行なら409、何も変えない。
5. **反映**：送信器は送信のたびに `Epoch` を確認し、変わっていれば有効改訂を読み直す（【判断】プロセス内キャッシュ、再起動不要）。送信中の1通は開始時点の設定で送る。

失敗時の扱い：
- テスト送信の失敗・検証の期限切れ・候補の保存後に別の候補が保存された場合、いずれも**有効設定は変わらない**。未検証の候補は切り替えられない（APIでも拒否）。
- 有効設定の送信が切り替え後に失敗し続けても自動では戻さない【判断】。管理者が「直前の設定へ戻す」を選ぶ。

巻き戻し（演習を含む）：
- 「直前の設定へ戻す」は `ActiveRevisionId` と `PreviousRevisionId` を入れ替える（再認証必須・`expectedEpoch` 条件付き）。直前の改訂は過去に検証済みなので、【判断】再検証なしで戻せる（緊急時に送れない状態を長引かせない。QMAIL10）。
- 演習：合成ホスト（偽SMTP 2台）で「A有効→B候補→検証→切替→Bを停止→Aへ戻す→Aで送れる」を検査で固定する（10章 PR④）。

## 6. 既存の環境変数・配置からの移行

| 段階 | 挙動 | 配置側の作業 |
|---|---|---|
| ① 併存（実装PR②の配置） | DBに有効設定があればDB、無ければ `SEM_MAIL_*`（現行どおり）。両方あれば**DBを優先**し、起動時に `SEM_MAIL_ENV_IGNORED` を固定語で1行出す（値は出さない） | なし |
| ② 取り込み | 画面に「環境変数の設定を候補として取り込む」は**作らない**【判断】（パスワードファイルを読むWeb経路を増やさない）。管理者が同じ値を画面で入力し、検証・切替する | Brevo の値を画面で入力（利用者作業） |
| ③ 警告 | DBに有効設定があり `SEM_MAIL_*` も残っている間、管理画面に「環境変数は使われていません。削除してください」を表示 | 配置から `SEM_MAIL_*` とパスワードファイルを削除 |
| ④ 廃止（別PR・十分後） | `SEM_MAIL_*` があれば起動拒否（`SEM_PRODUCT_RETIRED_CONFIGURATION`）。`MailSettings.Load(env)` と関連文書を削除 | — |

- 【判断】①〜③の間、運用者コマンド（`setup-privileged`・緊急復旧）も「DB優先、無ければ環境変数」に揃える。
- 【判断】demo配置に `SEM_MAIL_*` があれば起動拒否する現行（`ProductSettings.cs:14`）は④まで維持。
- 【推測】既存の sem-dev 配置は環境変数で動いている可能性があり、①で何も変わらないことを検査で固定する必要がある。

## 7. 画面

- 【判断】採用mock（`wwwroot` の171資産）は変更しない。mockに該当画面が無いため（1.4）、`ProductUI/` に新規ビュー（例 `mail-settings-view.js`）を置き、既存DOM部品（breadcrumb・`panel`・`preview-notice`・フォーム要素・`button.primary`）だけで構成する（`setup-view.js` と同じ方針）。配布は `Program.cs` の許可リストで実認証モードだけ。
- 【判断】入口：サービス管理（`#/admin/users`）に「メール送信設定」の項を1つ足し、`#/admin/mail` へ遷移（QMAIL11）。初回は特権設定 `#/account/setup` の段階に「メール設定」を挿入（4.1 A）。

画面構成案（`#/admin/mail`）：
1. **現在の設定**（読取）：状態（未設定／有効／環境変数で動作中）、ホスト（全体表示するか伏せるかは QMAIL12。既定は表示）、ポート・方式、ユーザー名（末尾4字以外を伏せる）、パスワード「設定済み」、差出人名・アドレス、最終切替日時と操作者の表示名。
2. **候補の編集**：3.1 の項目。パスワード欄は常に空で表示し「空欄なら変更しない」。「保存して確認メールを送る」で再認証し、保存に続けてテスト送信する。
3. **テスト送信と検証**：宛先は自分のアドレス（伏せて表示）。結果コードの日本語表示と「確認メールを再送」。メールのリンクを開いた画面の「受信を確認して有効にする」で、確認に続けて切り替える（切り替え用の再認証を1回。[FIRST-SETUP-MAIL-FIRST-DESIGN](../auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md) 3章）。
4. **切り替え**：検証済みのときだけ有効。再認証。確認後の再認証を取り消した・失敗した場合のやり直し口（確認から30分以内）。
5. **直前の設定へ戻す**：直前の改訂があるときだけ。再認証・確認ダイアログ。

状態表示は既存の接続文書と同じく `data-state`（`unset`／`env`／`active`／`draft`／`sent`／`verified`／`error`）で区別し、未検証・送信失敗を成功表示にしない。

- **例外（初回設定の③。[FIRST-SETUP-MAIL-FIRST-DESIGN](../auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md) 4.4）**：管理者がまだいない初回設定では、テスト送信の宛先は入力した任意のアドレス。使えるのは起動ログのコードを通した1ブラウザーだけで、本文は固定文、送信は1分に1回・1プロセスで10回まで。

## 8. 監査・ログ

- 【判断】`Audits` に固定語の Action だけを書く：`mail-settings.draft`／`mail-settings.test-sent`／`mail-settings.verified`／`mail-settings.activated`／`mail-settings.rolled-back`。`EntityId`＝改訂ID。`Detail` は「変更された項目名の一覧」と結果コードだけ（値・ホスト・ユーザー名・宛先・パスワードの有無以外の情報は書かない）。
- 【判断】ログ・例外・診断へ出さない：パスワード、ユーザー名、宛先、SMTP応答本文、ホスト名。結果コードと改訂IDだけ。
- 【事実】現行の `SmtpEmailSender` はログを出さない方針（`docs/runtime/MAIL.ja.md:12`）。本設計でも維持する。

## 9. 脅威とリスク

| 脅威 | 対策【判断】 |
|---|---|
| SSRF（管理者入力のホストへサーバーが接続する） | IPリテラル拒否・ポート許可リスト（3.1）。名前解決後の全アドレスが loopback／private／link-local／ULA／メタデータ範囲なら拒否し、**検証したIPへ接続**（MailKit の `ConnectAsync(Socket, host, …)` でSNI・証明書検証はホスト名のまま）して DNS rebinding を防ぐ。失敗理由は固定語だけでバナー・応答本文を返さない（ポートスキャナー化の防止）。テスト送信はユーザー別・IP別に流量制限 |
| ヘッダー注入 | 差出人名・アドレス・ユーザー名の改行／NUL／制御文字を拒否（`OutgoingEmail` と同じ）。差出人名は `MailboxAddress(name, address)` で符号化し、文字列連結でヘッダーを作らない |
| 資格情報の漏えい | 書込み専用・Data Protection 保護（3.3）。応答・ログ・監査・例外・`ToString` に出さない。パスワードを返すAPIを作らない。TLS必須・証明書検証を緩めない |
| 設定の巻き戻し・競合 | 改訂の追記のみ＋ `Epoch` の条件付き更新。検証から切替までの期限。バックアップ復元で旧設定へ戻った場合は、画面に「最終切替日時」を出して気付けるようにする（復元自体は既存手順） |
| 踏み台（任意宛てへの送信） | テスト送信の宛先は操作者本人のアドレスに固定（QMAIL4）。流量制限。例外：初回設定の③（下の注） |
| 権限の奪取後の設定改ざん | 再認証（UV）必須・全体管理者だけ・監査。差出人変更は検証済みでないと有効にならない |
| 鍵とDBの同時流出 | 3.3 のとおり現行と同等。配置文書でバックアップの保管注意を明記 |

## 10. 実装PR分割案（1接続＝1PR）

| PR | 内容 | 合成で検証できる範囲 | 実メール等が必要な範囲 |
|---|---|---|---|
| ⓪ 本書 | 設計のみ | 静的検査 | — |
| ① migration | `MailSettingsRevisions`・`MailSettingsState`、分類台帳の宣言（`/sem-migration`） | `storage-source-checks.py`、`Sem.Storage` 系検査、`model-provenance` 差分 | — |
| ② 送信器の動的化 | `ConfiguredEmailSender`（DB有効設定→無ければ環境変数→無ければ `NotConfigured`）、Epoch による再読込、差出人名の付与、運用者コマンドの読み先変更。画面なし | 偽SMTP（loopback）で：DB優先、環境変数のみで現行と同一、設定なしで `NotConfigured`、差出人名の符号化・注入拒否、ログに秘密なし | TLS経路・実SMTP（利用者） |
| ③ 設定API | 読取・候補保存・テスト送信・検証・切替・巻き戻しのAPI、再認証、流量制限、SSRF対策、監査 | 合成認証ホスト＋偽SMTP 2台：権限（404/403）、再認証なし拒否、未検証の切替拒否、期限切れ、`expectedEpoch` 競合、private IP 拒否、パスワードが応答・DB平文・ログに無い | — |
| ④ 管理画面 | `ProductUI/mail-settings-view.js`・入口・配布許可リスト | 集中ブラウザー検査（`SEM_FOCUSED_MAIL_SETTINGS`）：一連の流れ（保存＝確認メール送信、受信確認＝有効化、再認証の取消・競合）・巻き戻し演習・4幅×ライト/ダーク・DOM/URL/consoleに秘密なし・demoで無効・`mock-checks.py` | — |
| ⑤ 特権設定への組込み | `--link-to-terminal`、`#/account/setup` のメール設定段階、`complete` の条件追加 | `Sem.PrivilegedSetup.Checks`・`privileged-setup-browser.cjs` の拡張 | 運用者コマンドの実行（利用者） |
| ⑥ 環境変数の警告 | 6章③ | 起動時の固定語・状態API・集中ブラウザー検査 | — |
| ⑦ 環境変数の廃止 | 6章④、文書の更新 | 起動拒否の検査 | 実配置で環境変数を削除（利用者） |

- **①実装済み**（migration `20261209172009_AddMailSettings`、ブランチ `claude/mail-settings-storage`）：表 `MailSettingsRevisions`・`MailSettingsState` と外部キー列の索引5件の追加だけで、既存の表・列・行は変更せず、既存DBへ行も作らない（行なし＝未設定）。**送信経路（`MailSettings.Load`・`SmtpEmailSender`・DI）は変えていない**（どのコードも新表を読まない。②で接続）。3.2 からの具体化：
  - `ProtectedPassword` は **BLOB**（`Protect(byte[])` の出力）。CHECK で「BLOB型・長さ36〜8192・Data Protection の保護済みペイロードの先頭 `09F0C9F0`」を要求し、文字列や平文のバイト列は保存できない。`Username` と `ProtectedPassword` は両方NULLか両方非NULL。
  - CHECK：`Port IN (587,465,2525)`、`Security IN (0,1)`（0＝StartTls、1＝SslOnConnect）、`Host` 1〜253字、`Username` 1〜256字、`FromAddress` 3〜254字、`FromDisplayName` 1〜64字、`Id` 36字、`State`（`Verified` は検証日時・検証者が必須、`Draft` は検証日時なし、検証日時は作成以後）、`RowVersion>0`。状態表は `Id=1`・`Epoch>0`・直前は有効があるときだけで有効と異なる。
  - FK は全て Restrict（作成者・検証者・変更者→`AspNetUsers`、有効・直前→`MailSettingsRevisions`）。`RowVersion`（改訂）と `Epoch`（状態）を並行トークンにする。
  - 分類台帳：`kinds=["create-index","create-table"]`・`authSafe=true`・`autoCandidate=true`、`class` は QMIG2 に従い `manual`（`auto` への変更は QMAIL9 の承認後に別途）。`model-provenance.json` の `postBaselineChanges` に差分を記録し、適用済みmigrationと既存の由来は変更していない。
  - 検証（ローカル・合成DBのみ）：`Sem.Storage.Checks`（直前migrationからの更新で既存schema・行・FK不変、各CHECK・FK、平文のパスワードを置けないこと、使い捨て鍵で保護した合成値がDBの全値・DBファイルのバイト列に平文で出ないこと）、`storage-source-checks.py`。実DB・実鍵・CI・人の受入は未実施（PRのCIで確認）。
- **②実装済み**（ブランチ `claude/mail-settings-sender`。画面・API・migration なし）：送信器 `ConfiguredEmailSender`（`src/Sem.Authentication/Mail/ConfiguredEmailSender.cs`）を `AddSemMail` が常に登録する。5章・6章①からの具体化：
  - 読み先は **DBの有効設定**（`MailSettingsState.ActiveRevisionId` が指す改訂）→無ければ**環境変数 `SEM_MAIL_*`**（現行と同じ `SmtpEmailSender`。差出人は表示名なし・パスワードは送信のたびにファイルから読む）→無ければ `NotConfigured`。状態行が無い・`ActiveRevisionId` がNULLのどちらも「DBに有効設定なし」。
  - 送信のたびに状態表の `Epoch` と有効改訂IDを読み、どちらかが変われば改訂を読み直す（プロセス内キャッシュ・再起動不要）。送信中の1通は開始時点の設定で送る。
  - DBに有効設定があるのに使えない場合（`VerifiedAt` が無い・`Draft`、送信側の再検査で不正、鍵の喪失や目的違いで復号できない、Data Protection が無い）は**環境変数へ戻らず `NotConfigured`**（成功扱いにしない）。DBを読めない場合も `NotConfigured`（例外を業務へ投げない）。
  - 送信側の再検査：ホストは環境変数と同じ規則（253字以下・`Uri.CheckHostName`）、ポートは 587／465／2525、差出人アドレスは表示名なしのアドレスだけ、差出人名は1〜64字で改行・NUL・制御文字・行区切り（U+2028／2029）・空白だけを拒否。差出人は `new MailboxAddress(名前, アドレス)` で作り、日本語は RFC 2047 で符号化される（文字列連結でヘッダーを作らない）。IPリテラルの拒否・名前解決後のSSRF対策（7.1・9章）は入力を受ける③で行う。
  - パスワードは Data Protection（目的 `SEM.MailSettings.v1`）で保護済みのBLOBを送信のたびに `Unprotect` し、UTF-8の平文は認証にだけ使って復号バッファを消す。ログは出さず、送信器・設定の `ToString` は伏せる。
  - 業務側の「メールを使えるか」（`MailAvailable`）は型ではなく `SemMail.IsAvailable`（環境変数がある、またはDBに有効設定がある）で判定する。DBも環境変数も無い配置では従来どおり使えない判定・`NotConfigured`。
  - 起動時、DBの有効設定と `SEM_MAIL_*` の両方があれば標準エラーへ固定語 `SEM_MAIL_ENV_IGNORED` を1行だけ出す（値は出さない。`Program.cs`）。
  - 運用者コマンド（`setup-privileged`・緊急復旧。`HostOperator.Mail.cs`）も同じ読み先。環境変数が無いときは、保全スナップショットを作る前に状態表だけを読み取り専用で確かめ、有効設定が無ければ従来どおり `mail-not-configured`（DB無し・表無しも同じ）。開いた後は製品と同じ鍵リング（鍵は作らない）で `ConfiguredEmailSender` を作り、両方あれば `SEM_MAIL_ENV_IGNORED` を1行出す。確認リンクの端末表示（QMAIL1・4.1 A）は⑤で扱い、ここでは変えていない。検査の差し込み口 `HostOperatorEnvironment.MailFactory` は解決済みの送信器を受け取る形に変えた。
  - 検証（ローカル・合成DB／合成鍵／loopbackの偽SMTPのみ。DBへは検査が直接行を入れる）：`Sem.Mail.Checks`（DB優先、環境変数だけなら現行の送信器と Date 以外が同一、設定なしで `NotConfigured`、差出人名の符号化・注入拒否・記号を含む名前でも差出人は1つ、Epoch・改訂IDの変更で再読込／同じ間はキャッシュ、未検証・別の鍵・目的違い・Data Protection なしで送らず環境変数へ戻らない、DBを読めないとき、取消の伝播、ログ・`ToString`・DBファイルに平文の秘密なし）、`Sem.PrivilegedSetup.Checks`（DBだけ／DBと環境変数／環境変数だけの運用者コマンド、固定語1行、出力に値なし）、既存の認証・保存・起動・通知の各検査と静的検査の回帰。TLS経路・実SMTP・実メール・CI・人の受入は未実施。
- **③実装済み**（ブランチ `claude/mail-settings-api`。画面・migration なし。契約は [MAIL-SETTINGS-API](MAIL-SETTINGS-API.ja.md)）：`/api/admin/mail-settings/{state,reauth-options,draft,test-send,verify,activate,rollback}` を実認証モードの配線（`MapSemNativeAuthentication`）だけに登録。QMAIL2〜7・10・12 は既定案どおり。4・5・9章からの具体化：
  - 権限：未認証401・限定セッション403・全体管理者以外404（入力検査より先）。初回設定で初期設定用の限定セッションを許す例外（4.2・QMAIL1）は⑤で扱い、ここでは403のまま。
  - 再認証：`reauth-options` が UV 必須の options を発行し、challenge を**用途（候補保存／切替／巻き戻し）とセッションに束縛**して `EmailTickets` にハッシュだけ置く（5分・一回限り）。新しい表は作らない。
  - 検証トークン：`EmailTickets` に `mail-settings-verify:`＋改訂ID＋トークンのハッシュ（3.2）。改訂ごとに1つ（送り直すと前のリンクは無効・送信失敗でも無効）で、テスト送信した本人だけが確認できる。
  - 冪等：`operationId` を `Audits.Id`（`msa:`＋操作者とのハッシュ）に使う（migrationなし。イベント作成と同じ流儀）。テスト送信の監査は送信前に「sending」で書き、送信後に結果コードへ更新する。
  - テスト送信の結果コードに `address-rejected`（SSRF対策で接続しなかった）を加えた。送信本体（`MailProbe`）は MailKit を直接使い、②の送信器・有効設定を変えない。
  - SSRF：`MailEndpointGuard`（9章）をテスト送信と、②の送信器の**DBの有効設定での製品経路**の両方に入れた（名前解決後の全アドレスを検査・検査したIPへ接続・SNIと証明書検証はホスト名）。環境変数の設定での送信（現行どおり）は変えていない。
  - 改訂の状態：新しい候補の保存で、有効・直前以外の `Draft`／`Verified` を `Superseded` にする。切替で押し出された旧の直前も `Superseded`。有効・直前は `Verified` のまま（巻き戻しで再検証しない）。
  - 検証（ローカル・合成のみ）：`Sem.MailSettings.Checks`（合成認証ホスト・一時SQLite・使い捨て鍵・loopbackの偽SMTP 2台・合成の名前解決表。項目は接続契約の「検証」）、既存の `Sem.Mail.Checks`・`Sem.Authentication.Checks`・`Sem.Hosting.Checks`・`Sem.Storage.Checks`・`Sem.PrivilegedSetup.Checks`・`Sem.EmailChange.Checks`・`Sem.Notification.Checks` と静的検査の回帰。パスキーの実暗号検証・TLS経路・実SMTP・実メール・CI・人の受入は未実施。
- **④実装済み**（ブランチ `claude/mail-settings-admin-ui`。API・migration・送信器は変えない。接続は [MAIL-SETTINGS-CONNECTION](../ui/MAIL-SETTINGS-CONNECTION.ja.md)）：`#/admin/mail`（全体管理者のみ）を製品側 `ProductUI/mail-settings-view.js` として実装し、③のAPIへ接続。7章の5区画（現在の設定と履歴・候補の編集・テスト送信と確認・切り替え・直前へ戻す）を `data-state` で区別し、未検証・送信失敗・読込失敗を成功表示にしない。配布は `Program.cs` の許可リストで実認証モードだけ（demoには出さない）。10章の「入口」のうち、サービス管理（`#/admin/users`）の直後への項「メール送信設定」は**実装済み**（QMAIL11＝C。実認証モードの共通メニューだけ。全体管理者のみ表示。demoは出さない）。初期設定の限定セッション（QMAIL1）・特権設定への組込み（⑤）にも触れていない。7章からの具体化：
  - パスワードは入力するだけ（`type=password`）で、保存後に欄を空にする。応答にも無く（有無だけ）、画面・URL・console・保存領域へ出さない。保存済みのユーザー名は伏せ字のため入力欄へ戻さない（ユーザー名ありでパスワード空欄＝引き継ぎ）。
  - 検証リンクのトークンは受け取った時点でURLから消し、ボタン操作でだけ `verify` を呼ぶ。保存・切替・巻き戻しはパスキー再認証、`operationId` は操作ごと、結果不明は同じ本文で再送、切替・巻き戻しは読込時点の `epoch` を `expectedEpoch` に付け、409なら最新を表示する。
  - エラーは固定の結果コード・HTTP状態から日本語へ写す（サーバーの本文は表示しない）。`address-rejected` は「宛先の拒否、または接続先として許可されないアドレス」と表示する。
  - 検証（ローカル・合成のみ）：集中ブラウザー検査 `scripts/mail-settings-browser.cjs`（`SEM_FOCUSED_MAIL_SETTINGS`。合成認証ホスト＋偽SMTP 3台＋仮想認証器。CIは `acceptance-browser-focused`）。A有効→B候補→検証→切替→Bを停止→Aへ戻す演習（画面操作）、他の管理者の確認拒否、古い画面の409、通信断の再送、二重クリックでPOST1回、4幅×ライト/ダーク、DOM／URL／consoleに秘密なし、demoで無効。静的検査 `authentication-source-checks.py`・`browser-ci-checks.py`・`mock-checks.py`。TLS経路・実SMTP・実メール・実機・人の受入は未確認（下の利用者作業）。
  - 画面の流れの変更（初回設定のメール先行 PR①。APIは変えない）：保存に続けて `test-send`、確認（`verify`）に続けて `state` の読み直しと `activate` を呼ぶ。⑤の初期設定の画面も同じ（再認証なし）。
- **⑥実装済み**（ブランチ `claude/mail-settings-env-warning`。migration・送信の読み先・API の項目は変えない。6章③の具体化）：環境変数 `SEM_MAIL_*` が残っている間の警告を、起動時と管理画面に出す。環境変数の廃止（⑦）・特権設定への組込み（⑤）・QMAIL1の例外には触れていない。
  - 起動時（`Program.cs`。`ConfiguredEmailSender.EnvironmentNoticeAsync`）：環境変数の設定があるときだけ、標準エラーへ固定語を1行。DBに有効設定がある＝`SEM_MAIL_ENV_IGNORED`（環境変数は使われていない。削除してよい）、無い＝`SEM_MAIL_ENV_IN_USE`（環境変数で動作中。画面でDB設定へ置き換え可能）。ホスト・アドレス・ユーザー名・パスワードファイルのパスは出さない。運用者コマンド（`setup-privileged`・緊急復旧）の出力は変えない（②の `SEM_MAIL_ENV_IGNORED` のまま）。
  - 管理画面 `#/admin/mail`：状態APIの既存項目（`status`＝`env`／`active`、`environmentConfigured`）だけで判定し、**APIへ項目は足していない**。`env` なら `#mail-env-warning`（`data-state="in-use"`）に「環境変数の設定が使われています。DB設定に置き換えられます」、`active` かつ `environmentConfigured` なら `data-state="ignored"` に「環境変数の設定が残っていますが使われていません。削除してください」を出す。値は一切出さない。
  - 検証（ローカル・合成のみ）：`Sem.MailSettings.Checks`（環境変数なし／のみ／DBと両方の起動時の固定語と状態APIの `environmentConfigured`・応答に環境変数の値なし）、集中ブラウザー検査 `scripts/mail-settings-browser.cjs`（環境変数のみ／両方／なしの表示と値の非表示。環境変数の有無は合成ホストの `/fixture/mail-settings/environment` で切り替える）、`authentication-source-checks.py`。実配置の起動ログ・実環境変数の削除・CI・人の受入は未実施（実配置での削除は⑦の前の利用者作業）。
- **⑤実装済み**（ブランチ `claude/mail-settings-setup-integration`。migration なし。QMAIL1＝案A、QMAIL1〜13は既定どおりの回答による）：メール未設定の配置でだけ、`setup-privileged` の確認リンクを運用者の端末へ1回表示し、その初期設定用の限定セッションで `#/account/setup` からメール送信設定の初回設定（候補保存→テスト送信→到達の確認→切替）を行えるようにした。③の「限定セッションは403」は、次の範囲だけ緩めた。
  - 運用者コマンド：`setup-privileged … --confirm --link-to-terminal`（[PRIVILEGED-SETUP](../auth/PRIVILEGED-SETUP.ja.md)）。DBの有効設定も環境変数も無いときだけ。設定済みなら `reason=mail-configured`（何も作らない）。**標準出力が対話端末でなければ**（パイプ・ファイル・コンテナのログへ流れる）リンクを作らず表示もせず、従来どおり `reason=mail-not-configured`。判定はストレージを開く前（保全も作らない）。表示するのは標準出力の3行（固定語・リンク・案内）だけで、メールは送らず、標準エラー・ログへは出さない。
  - 1回限り・短寿命・ハッシュのみ：端末表示のリンクは15分（`TerminalTokenLifetime`）、確認後の限定セッションは45分（`TerminalGrantLifetime`。初期設定全体は1時間）。保存は既存の `EmailTickets` にハッシュだけで、端末表示の行は `Id` の接頭辞（`pst:`／`pstg:`）で区別する（migration なし）。有効なリンク・限定セッションがある間の2回目の表示（`--reissue --link-to-terminal`）は `reason=terminal-link-active` で拒否し、期限切れの後だけ新しいリンクを1回表示できる（古いリンクは無効）。
  - 限定セッションで許す操作：`state`・`draft`・`test-send`・`verify`・`activate` だけ（`reauth-options`・`rollback` は403）。条件は毎回DBで確認し、端末表示から始めた限定セッション（`pstg:` の行が有効）・環境変数なし・DBの有効設定なしの全部が揃うときだけ。どれかが外れると403（設定済みなら例外は無効）。範囲外の操作は固定語 `setup-session-out-of-scope` で記録する。確認メールから始めた（端末表示でない）限定セッションは③のまま403。
  - 再認証：特権アカウントはまだパスキーを持たないため、初期設定の段階では再認証を求めない（本文に `credential` があれば400）。代わりに、テスト送信は特権アカウントの保存済みアドレスへだけ送り、**切替は特権アカウント自身が到達を確認した候補だけ**（他の利用者が確認した候補は `not-verified`）。テスト送信の確認リンクは `#/account/setup?revision=…&verify=…`。
  - 段階：確認後の段階は `mail-pending`（状態APIは3項目のまま `stage` だけが変わる）。端末表示から始めた初期設定は、特権アカウント自身が確認した設定が有効になるまで `passkey-options`・`complete` を409にし、有効になると `passkey-pending` へ進む。確認メールから始めた初期設定の `complete` の条件は変えていない（確認メールが届いた時点でメール設定はあるため）。
  - 画面：`setup-view.js` が `mode=terminal` のリンクでは4段階（運用者による準備済み・リンクの確認・メール送信設定・最初のパスキー登録）を表示し、`mail-pending` では `mail-settings-view.js` を初期設定用（`setup: true`。再認証なし・巻き戻しの区画なし）に埋め込む。トークン・確認リンクの値はURLから消してメモリだけで扱う。
  - 検証（ローカル・合成のみ）：`Sem.PrivilegedSetup.Checks`（端末でないときの拒否・端末表示の出力と保存・2回目の拒否・設定済み（環境変数／DB）での無効・期限切れ・使い回し・段階と409・自分で確認した設定のあとの完了）、`Sem.MailSettings.Checks`（限定セッションで許す／許さない操作、credential付きの400、他人が確認した候補の拒否、テスト送信の宛先とリンク、設定済み・確認メールの限定セッション・環境変数・期限切れでの403、監査・ログに秘密なし）、集中ブラウザー検査 `scripts/mail-settings-browser.cjs` の15節（端末表示のリンク→確認→メール送信設定→テスト送信→確認リンク→有効化→最初のパスキー→ログイン→通常の管理画面。仮想認証器・偽SMTP）、`authentication-source-checks.py`。実際の対話端末・コンテナでの実行、実SMTP・実メール・実機・人の受入は未実施（利用者作業）。
- 実メールが必要な確認（**すべて利用者作業**）：Brevo 等での実到達、迷惑メール判定、SPF／DKIM／DMARC、差出人名の受信側表示（文字化けしないこと）、実配置での切替と巻き戻し。結果は台帳へ「実機・人の受入」として記録し、合成検査と混ぜない。

## 11. 利用者に確認したい点

| 番号 | 質問 | 既定案 |
|---|---|---|
| QMAIL1 | 初回設定の循環（4.1）をどう解くか | A：メール未設定時だけ確認リンクを運用者端末へ1回表示し、特権画面でメール設定と検証を行う |
| QMAIL2 | 変更できるのは誰か | 全体管理者（特権アカウントを含む） |
| QMAIL3 | 再認証の要否 | 候補保存・切替・巻き戻しの直前にパスキー再認証（UV） |
| QMAIL4 | テスト送信の宛先 | 操作者本人のアカウントのアドレスに固定（任意宛ては不可） |
| QMAIL5 | 対応する送信方式 | SMTPのみ（Brevo API 等は後続） |
| QMAIL6 | ポートの許可値 | 587／465／2525 |
| QMAIL7 | 返信先（Reply-To）を設定項目に入れるか | 初版は入れない |
| QMAIL8 | 秘密の保存を Data Protection（鍵は `/data/keys`・バックアップ同梱）で十分とするか | 十分とする（現行のパスワードファイルと同等）。配置文書に注意を追記 |
| QMAIL9 | 新migrationの区分 | `auto`（表の追加のみ・`authSafe=true`） |
| QMAIL10 | 直前の設定へ戻すときに再検証を要するか | 不要（過去に検証済みのため。再認証は要する） |
| QMAIL11 | 画面の入口 | サービス管理（`#/admin/users`）から `#/admin/mail` |
| QMAIL12 | SMTPホスト名を画面に表示するか | 全体管理者には表示（秘密ではない）。ログ・監査には出さない |
| QMAIL13 | 環境変数の廃止時期 | DB設定での実到達を利用者が確認した後、別PRで起動拒否へ |
