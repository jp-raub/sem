# メール送信設定の作り直し（設計：T60・T61・T31）

メール送信設定（`#/admin/mail`）を「保存→SMTP接続確認→確認メール（変更承認URL）→画面で承認（理由を記録）→有効化」の流れに作り直し（T61）、「現在の設定値」の表示エリアを外し（T60）、環境変数 `SEM_MAIL_*` による送信設定を廃止する（T31）ための**設計書**。このPRは文書だけで、コード・migration・`wwwroot`・`Program.cs` は変更しない。

- 前提の設計：[メール設定のWeb UI化](MAIL-SETTINGS-WEB-DESIGN.ja.md)（以下「旧設計」）、[メール送信設定API](MAIL-SETTINGS-API.ja.md)、[画面の接続](../ui/MAIL-SETTINGS-CONNECTION.ja.md)、[初回設定のメール先行](../auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md)。ここには差分だけを書く。
- タグ：【事実】＝リポジトリ・Notionで確認した内容（根拠つき）／【推測】＝未確認の見込み／【判断】＝本書の提案（利用者の確認が要るものは 8章の Q45〜）。
- 対象版：`main` の `72cbe96`（2026-12-17 時点の origin/main と同じ）。

## 1. 要件と現行実装の事実

### 1.1 要件（出典）

- 【事実】要件の正本（Notion「要件・整合性・テスト観点」F13「メール送信設定」、2026-12-16 利用者判断）の原文の要点：
  - 「現在の設定値の表示欄、テスト送信、切り替え、直前の設定へ戻す機能は**設けない**」。
  - 代わりに「保存→SMTP接続確認（**メールは送らない**）→成功したら確認メールを送る→メールの**変更承認URL**を開き、画面で変更承認を操作して有効にする」。
  - 「変更承認の操作は**理由記録の対象**」。「接続確認が失敗したら有効にせず**今の設定を保つ**」。
  - 「環境変数（`SEM_MAIL_*`）による送信設定は廃止（**完全に削除**）」。
  - F13 末尾：「上記は決定事項で、実装・検証・実環境受入の完了ではない」。
- 【事実】関連する他の要件：D04「確認トークンの平文保存を避け、用途・本人・期限・一回限り消費を管理」「SMTP資格情報をアクセス制限した永続領域で管理し、通常ログへ出さない」。N04「監査は操作者／システム、UTC日時、対象、操作、理由・変更内容を持つ」。U01「未接続機能を実動作に見せない」（2026-12-16 方針：mockは役割を終え、画面は製品側だけで変える）。
- 【事実】ダッシュボード（タスク表 `tasks.json`、2026-12-17 時点）：
  - T60「メール送信設定から『現在の設定値』の表示エリアを外す（T61と同じ画面・同じPR）」小・画面・P3・着手可。
  - T61「…『保存→SMTP接続確認→確認メール（変更承認URL）→画面で承認（理由を記録）→有効』にし、テスト送信・切り替え・直前へ戻す機能を外す」大・サーバー・画面・保存・P2。
  - T31「メール設定のWeb化の最後の1件。環境変数による送信設定を廃止する」中・設定・起動。補足「Q05=A。21ファイルに及び、T60・T61と同じ場所を触るため、同じPRの束で進める」。
  - T21「メール設定を特権画面で保存・検証・切替（PR 366〜377）」完了。補足「実SMTPの送信・切替はV2・V3で確認済み」。
  - T22「メール設定→受信確認→特権管理者登録の順で、Webから初期化（PR 381・397〜399）」完了・実環境受入待ち（V8の残り・V10）。
  - T47「メール送信元に表示名を付ける（`SEM_MAIL_FROM` を『表示名 user@host』形式でも扱えるようにする）」小・案から・P3。補足「表示名の制御文字・長さ・ヘッダーインジェクション対策を設計してから」。
- 【事実】確定回答：Q05=A（環境変数の廃止）、Q21=A（.NET SDK を `~/.dotnet` に入れてよい＝.NET の検査はローカルで実行できる）。
- 【事実】統合タスク台帳（Notion）には T番号の行は無く、T47 に当たる行「メール送信元の表示名｜SEM_MAIL_FROMを『表示名 user@host』形式でも扱えるようにする」（未対応）だけが見つかった。本書の要件の根拠は上の要件ページとダッシュボードのタスク文。

### 1.2 読んだファイル

`src/Sem.Authentication/MailSettingsService.cs`（全文）、`MailSettingsEndpoints.cs`（全文）、`MailSettingsOptions.cs`、`Mail/MailSettings.cs`、`Mail/ConfiguredEmailSender.cs`、`Mail/MailSettingsProbe.cs`、`Mail/SetupMailProbe.cs`、`Mail/MailServiceCollectionExtensions.cs`、`BoundActionReauthentication.cs`（冒頭）、`src/Sem.Hosting/ProductSettings.cs`、`HostOperator.Mail.cs`、`FirstSetupStartup.cs`（該当部）、`src/Sem.Web/Program.cs`（該当部）、`ProductUI/mail-settings-view.js`（該当部）、`Runtime/AuditDetailText.cs`、`Runtime/Delivery/MailTemplate.cs:136`、`src/Sem.Storage/Models/Core/CoreModels.cs:28-61`、`Models/Runtime/Models.cs:12,24-26`、migration `20261209172009_AddMailSettings.cs` の CHECK 行（grep）、`scripts/authentication-source-checks.py:2443-2531`、`.github/workflows/main-integration.yml`（job名・該当行）、上記の docs 4本。`*.Designer.cs`・`ApplicationDbContextModelSnapshot.cs`・`wwwroot/qa/`・`wwwroot/*.md` は読んでいない。

### 1.3 現行の状態遷移（T21・T22）

【事実】改訂（`MailSettingsRevisions`）を追記で積み、唯一の行 `MailSettingsState`（`Id=1`）が有効・直前を指す（`CoreModels.cs:28-61`）。改訂の状態は `Draft`／`Verified`／`Superseded` の3つで、DBの CHECK が固定している（`AddMailSettings.cs` の `CK_MailSettingsRevision_State`・`_Verified`）。

```
draft（再認証）──► Draft ──test-send──► Draft＋検証トークン（30分）──verify（ボタン）──► Verified
                                │ 送信失敗：トークン無効                         │
                                ▼                                               ▼ activate（再認証・30分以内・expectedEpoch）
                        Draft のまま（再送可）                         Active（旧Active→Previous、旧Previous→Superseded）
                                                                        ▲  rollback（再認証・expectedEpoch・再検証なし）
                                                                        └─ Active と Previous を入れ替え
新しい draft の保存：有効・直前以外の Draft／Verified を Superseded にし、検証トークン（msv:）を全部消す
```

- 【事実】操作は `/api/admin/mail-settings/{state,reauth-options,draft,test-send,verify,activate,rollback}`（`MailSettingsEndpoints.cs:190`）。全体管理者以外は404、限定セッションは403（同 `:171,316-356`）。
- 【事実】`draft`：再認証（`ConsumeReauthAsync`、用途とセッションに束縛、`EmailTickets` の `msr:`）→改訂を `Draft` で追加。パスワード空欄は有効な改訂の保護済みBLOBを複製（`MailSettingsService.cs:217-262`）。
- 【事実】`test-send`：候補の設定で、**操作者本人のアドレスだけ**へ検証リンクを送る。トークンは 256bit、`EmailTickets` に `msv:`＋改訂IDの行でハッシュだけ・30分・一回限り（`:305-337`）。送信は `MailProbe.SendAsync`（接続→TLS→認証→送信を1回で行う。`MailSettingsProbe.cs:109-149`）。結果は固定コード `accepted`／`address-rejected`／`connect-failed`／`tls-failed`／`auth-failed`／`rejected`／`timeout`。
- 【事実】`verify`：送信した本人・ボタン操作・期限内・一回限りで `Verified`（`:378-397`）。`activate`：`Verified` かつ検証から30分以内（`ActivationWindow`）・`expectedEpoch` 一致で切替（`:409-460`）。`rollback`：Active と Previous の入れ替え（同）。
- 【事実】送信器 `ConfiguredEmailSender` は送信のたびに `Epoch`・有効改訂IDを確かめ、①DBの有効改訂→②無ければ環境変数 `SEM_MAIL_*`→③無ければ `NotConfigured`（`ConfiguredEmailSender.cs:103-121`）。**有効化されるまで新しい候補では送らない**（現行設定のまま送る）ことは、この読み先で既に満たされている。
- 【事実】冪等：`Audits.Id = "msa:" + H(操作者|operationId)`（migrationなし。`:45,81`）。書込みは `BEGIN IMMEDIATE` の1トランザクション（`:471-488`）。
- 【事実】監査 Action は `mail-settings.draft`／`.test-sent`／`.verified`／`.activated`／`.rolled-back` で、Detail は変更項目名と結果コードだけ（`:62-63,257-258,325,392,454-455`）。**理由を記録する欄は無い**。
- 【事実】秘密：パスワードは Data Protection（目的 `SEM.MailSettings.v1`）で保護した BLOB だけを保存（DBの CHECK がペイロード先頭 `09F0C9F0` を要求）、応答は `passwordSet` の有無だけ（`:155-157`）。
- 【事実】初期設定の例外（T22／旧設計10章⑤）：運用者端末に表示したリンクの限定セッションは、`SetupAllowedAsync`（端末の限定セッションが有効・**環境変数なし**・DBの有効設定なし。`:101-107`）の間だけ `state`・`draft`・`test-send`・`verify`・`activate` を再認証なしで使える（`MailSettingsEndpoints.cs:192`）。
- 【事実】Web初回設定（初期化待ちホストの③）は別経路：`/api/first-setup/mail`・`/mail/verify`、メモリだけに保持、宛先は任意（1分1回・10回まで）。部品は `MailSettingsRules.ParseFirstSetup`・`SetupMailProbe`（`FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md` 4章、`SetupMailProbe.cs`）。③を飛ばすのは「環境変数あり・DBの有効設定なし」の配置だけ（`FirstSetupStartup.cs:115-125`）。

### 1.4 現行の画面

【事実】`ProductUI/mail-settings-view.js` の5区画（`:271-285`）：

| 区画 | 内容 | T60／T61 後 |
|---|---|---|
| `#mail-current`「現在の設定と履歴」 | 状態、有効な設定の**値**（ホスト・ポート・方式・伏せたユーザー名・差出人）、最終切替・操作者、epoch、直前の設定（`:153-174`）、`#mail-env-warning`（`:163-168`） | **外す**（T60）。状態と最終確認日時だけを残す（4章） |
| `#mail-form`「候補の編集」 | 有効／候補の値を初期値に入れる（`prefill`、`:262-269`） | 初期値の扱いは Q47 |
| `#mail-candidate`「テスト送信と確認」 | 候補の値・結果・「確認メールを再送」 | 「承認待ち」区画へ置き換え |
| `#mail-switch`「切り替え」 | 確認済みの候補の有効化 | **外す**（承認＝有効化） |
| `#mail-rollback`「直前の設定へ戻す」 | 巻き戻し（`:219-233,476-484`） | **外す** |

- 【事実】固定mock（`wwwroot`）にはメール設定の画面・文言が無い（旧設計1.4）。本作業は製品側（`ProductUI/`）だけで行い、mockは変えない。
- 【事実】静的検査 `authentication-source-checks.py:2508-2531` が現行の流れ（7つの操作名、`saveAndSend` の `draft`→`test-send` の順、`confirmAndActivate` の `verify`→`state`→`activate` の順、`#mail-env-warning`）を文字列で固定している。画面を変えるPRは同時にこの検査を直す必要がある。

## 2. 新しい流れの状態遷移（T61）

### 2.1 全体

```
[保存] 入力検査 → 再認証(submit) → 改訂を Draft で追加（古い候補は Superseded、古い承認トークンは削除）
   │
   ▼
[SMTP接続確認] 名前解決と接続先の検査 → 接続 → TLS → 認証（ユーザー名があるとき） ※メールは送らない
   │失敗：結果コードを返す。Draft は承認トークンなし（承認できない）。有効な設定は変えない
   ▼成功
[確認メール送信] 承認トークン（256bit・30分・一回限り）を発行し、変更承認URLを候補の設定で操作者本人へ送る
   │失敗：トークンを無効にし結果コードを返す。有効な設定は変えない。「接続確認と確認メールをやり直す」で再試行
   ▼受理（accepted）
[承認待ち] 承認URLを開く（開いただけでは何もしない）
   │期限切れ（30分）：承認できない。やり直しは再試行または再保存
   ▼
[承認] 理由を入力 → 再認証(approve) → 1トランザクションで：トークン消費・Draft→Verified・状態表の切替（Epoch+1）・監査（理由つき）
   ▼
[有効] 送信器が次の送信から新しい設定を読む（再起動不要）
```

- 【判断】**承認＝有効化を1トランザクションにする**。現行の「verify で Verified → 別の要求で activate」の間に生じる「確認済みだが未切替」の中間状態（`MAIL-SETTINGS-CONNECTION.ja.md` 24-30行の取消・失敗時の扱い）が無くなり、`ActivationWindow`（検証から切替まで30分）も不要になる。
- 【判断】**改訂の状態値は増やさない**（`Draft`／`Verified`／`Superseded` のまま。CHECK を変える migration が要らない）。接続確認・送信の結果は応答と監査 Detail に置き、「承認待ちか」は承認トークンの有無・期限で判定する（現行の `verificationPending` と同じ判定。`MailSettingsService.cs:133-136`）。
- 【判断】接続確認と確認メール送信は**同じ要求（`submit`）の中で続けて行う**。1回のSMTPセッションで「接続・TLS・認証（＝接続確認）」が成功したときだけ送信へ進めてよい（接続確認の段階ではメールを送らない、という要件を満たす）。応答は段階（`check`／`send`）と結果コードを分けて返し、画面は「接続確認に失敗」と「確認メールの送信に失敗」を区別して表示する。

### 2.2 各状態と失敗時

| 状態（画面の `data-state`） | DB | 承認できるか | 送信器が使う設定 |
|---|---|---|---|
| `none` 候補なし | 候補の Draft なし | — | 現行（Active、無ければ送らない） |
| `check-failed` 接続確認に失敗 | Draft・承認トークンなし | いいえ | 現行のまま |
| `send-failed` 確認メールの送信に失敗 | Draft・トークンは使用済み扱い | いいえ | 現行のまま |
| `awaiting` 承認待ち | Draft・有効なトークン（`Expires>now`、未使用） | はい（送信した本人だけ） | 現行のまま |
| `expired` 期限切れ | Draft・期限切れトークン | いいえ | 現行のまま |
| `active` 有効 | Verified・`ActiveRevisionId` が指す | — | 新しい設定 |
| — 置換 | Superseded | いいえ | — |

- 【事実】接続確認・送信の失敗・期限切れのどれでも `MailSettingsState` は変わらないので、要件「接続確認が失敗したら有効にせず今の設定を保つ」は、送信器の読み先（1.3）により成り立つ。
- 【判断】画面再読込の後に `check-failed`／`send-failed` を区別して出すには、結果をどこかに残す必要がある。初版は**応答でだけ**表示し、再読込後は「承認待ちの変更はありません（確認メールが届いていない場合は、やり直してください）」と出す（監査 Detail を状態APIのために読むことはしない）。

### 2.3 タイムアウト・再送

- 【判断】接続確認と送信を合わせた上限は現行の `TestSendTimeout` 15秒を段階ごとに使う（接続確認15秒＋送信15秒で最大30秒）。期限内に終わらなければ `timeout`。
- 【判断】承認トークンの期限は30分（現行 `VerificationLifetime` を `ApprovalLifetime` と読み替える）。`ActivationWindow` は削除。
- 【判断】再送は新しい操作 `resend`（`{operationId, revisionId}`）：同じ Draft について接続確認からやり直し、成功したら新しいトークンで送る（前のリンクは無効）。再認証は求めない（現行の `test-send` と同じ。保存時に再認証済みで、宛先は本人だけのため）。流量制限は現行のテスト送信の上限（利用者別 1時間5回・IP別 1時間10回。`MailSettingsOptions.cs:18-21`）を `submit`＋`resend` の合計に適用する。
- 【判断】入力内容を変えたいときは再保存（`submit`）。古い Draft は Superseded になり、そのリンクは無効。

### 2.4 旧設定の維持

- 【事実】承認まで `MailSettingsState` を変えないので、送信器は旧設定（DBの Active、または T31 完了までは環境変数）で送り続ける（`ConfiguredEmailSender.cs:103-121`）。
- 【判断】確認メールだけは**候補の設定で**送る（新しい設定で実際に届くことの確認になる。現行の `test-send` と同じ。`MailSettingsService.cs:346-363`）。業務メールは旧設定のまま。
- 【判断】承認の後、送信中の1通は開始時点の設定で送る（現行どおり）。旧の Active は `PreviousRevisionId` に移す（巻き戻しには使わないが、履歴として残す。列と CHECK を変えないため）。旧の Previous は Superseded。

### 2.5 承認URLのトークン設計

- 【判断】形式：256bit の乱数（Base64URL 43字。現行 `NewToken`、`:79`）。保存は `EmailTickets` に**ハッシュだけ**、行の `Id` は新しい接頭辞（例 `msp:`）＋改訂ID、ハッシュの用途接頭辞は `mail-settings-approve:`。**旧の `msv:`／`mail-settings-verify:` とは別にし、作り直し前に発行された検証リンクは承認に使えないようにする**（展開直後に残っている旧リンクは固定文で拒否）。
- 【判断】改訂ごとに1つ。再送で前のトークンを消す。新しい `submit` で全部消す（現行 `:248` と同じ）。
- 【判断】一回限り：承認のトランザクション内で `Used=0→1` の条件付き UPDATE が1行のときだけ続行。トランザクションが途中で失敗（`expectedEpoch` の競合など）すれば消費も巻き戻り、期限内なら同じリンクで承認し直せる。
- 【判断】期限30分。期限・使用済み・他人・存在しないの区別は応答に出さない（同じ固定文と `code: "approval"`）。
- 【判断】**承認できるのは、保存して確認メールを受け取った本人だけ**（トークン行の `UserId`＝送信した操作者、承認時のセッションの利用者と一致）。かつ要求時点で全体管理者（毎回DB）。根拠：確認メールは本人のアドレスへだけ送るので、承認の操作は「そのメールボックスで受信した本人」であることの確認を兼ねる（Q51）。
- 【判断】URL：`<公開Origin>/#/admin/mail?revision=<改訂ID>&approve=<トークン>`（初期設定の画面は `#/account/setup?…`）。画面は受け取った時点で `history.replaceState` でURLから消し、メモリだけで持つ（現行の扱いを踏襲。`MAIL-SETTINGS-CONNECTION.ja.md:38`）。**開いただけでは承認しない**（メールの事前読み込みで確定しないため）。
- 【推測】未ログインで承認URLを開いた場合にログイン後へトークンを引き継げるかは、`authentication.js` の現在の振り分けを実装時に確かめる。引き継げない場合は「ログインしてからメールのリンクをもう一度開いてください」と案内する（トークンを保存領域へ置かない）。

### 2.6 パスキー再認証

- 【判断】既定案：**保存（`submit`）と承認（`approve`）の両方で再認証する**（Q50）。保存は管理者が指定したホストへサーバーから接続しメールを送る操作で、承認はすべてのメールの送り先SMTPを切り替える操作のため。現行も保存と切替の2回（`MailSettingsPurpose`、`:21`）で、利用者の負担は変わらない。
- 【判断】実装は現行の `MailSettingsService.ConsumeReauthAsync`（用途とセッションに束縛、`msr:`）を用途 `submit`／`approve` で使う。`BoundActionReauthentication`（用途・セッション・対象に束縛。`BoundActionReauthentication.cs:29-33,97`）は用途を `event-rollback` に限定しているため、使うなら用途の追加が要る。承認は対象（改訂ID）に束縛したほうが強いが、トークン自体が改訂IDに束縛されているので、初版は既存の部品で足りる。
- 【事実】初期設定の限定セッション（端末経路）では特権アカウントがまだパスキーを持たないため再認証しない（`:221-222,415`）。この扱いは維持する（Q46）。

### 2.7 理由の記録

- 【判断】承認の本文に `reason`（必須）を持たせる。検査は既存の理由と同じ流儀：制御文字・書式文字・孤立サロゲート不可、前後の空白を除いて1〜100字（`AuditDetailText.ReasonMax=100`、`AuditDetailText.cs:11,17`）。100字にすると監査の Detail へ切り詰めなしで入る（Q48）。
- 【判断】記録先：監査 `mail-settings.approved`（`EntityId`＝改訂ID）の Detail に「承認：変更項目=<項目名>；理由=<整形済みの理由>」。全体の監査履歴（T63）でそのまま見える。
- 【事実】`AuditDetailText` は `Sem.Web` の internal で、`MailSettingsService` のある `Sem.Authentication` からは参照できない（`Sem.Authentication.csproj` は `Sem.Storage` だけを参照）。【判断】同じ整形規則を `Sem.Authentication` 側に置くか、`Sem.Storage` へ移して共有する（実装PRで決める。規則を変えないこと）。
- 【判断】画面には「理由は監査記録に残り、全体管理者が閲覧できます。パスワードなどの秘密は書かないでください」と表示する（入力の中身はサーバーで判定できないため）。

### 2.8 PR-1 で確定した実装（12.1〜12.2 の反映。2.1〜2.7 と食い違う点はこちらを正とする）

【事実】実装は `MailSettingsService.SubmitAsync`・`ResendAsync`・`ApproveAsync`・`ReadPendingAsync` と `MailProbe.CheckAsync`。旧操作（`draft`／`test-send`／`verify`／`activate`／`rollback`）と状態APIの形は PR-3／PR-2 まで変えない。回答は Q46=A・Q47=C（画面。PR-2）・Q48=A・Q49=A・Q50=A・Q51=A。

- **実行単位（12.2 の4）**：2.1 の「1回のSMTPセッションで続けて行う」は採らない。**接続確認と確認メール送信は別々のSMTP接続**で、どちらも `MailEndpointGuard` を通す（接続確認＝接続・TLS・ログインで止めて QUIT、メールは送らない）。各段階の上限は `TestSendTimeout`（15秒）で、最大30秒。結果コードは既存の語（`address-rejected`／`connect-failed`／`tls-failed`／`auth-failed`／`timeout`、送信は `accepted`／`rejected` ほか）。
- **`submit` の処理順**：①流量制限（利用者別・IP別。`submit` と `resend` の合計。再認証の消費・保存より前）→②再認証（用途 `submit`。初期設定の限定セッションは不要）→③**トランザクション1**（`BEGIN IMMEDIATE`）：権限・冪等の再確認→パスワード引き継ぎの判定（12.1）→古い候補を Superseded・旧新両方の確認リンク行（`msv:`・`msp:`）を全削除→改訂を `Draft` で追加→冪等用の監査行（`msa:`、Action `mail-settings.submitted`）を `…；段階=check；結果=checking` で作る→④接続確認→失敗なら監査行を `段階=check；結果=<コード>` にして応答（**トークンは作らない**）→⑤**トランザクション2**：権限・「`State=Draft`・最新の候補・`CreatedBy`＝操作者」を再確認してから承認トークン行（`msp:`＋改訂ID、ハッシュのみ・30分）を作る。外れたら `not-candidate` でメールは送らない→⑥確認メール送信（候補の設定・操作者本人だけ）→監査行を `段階=send；結果=<コード>`。送信が `accepted` 以外ならトークンを使用済みにする。
- **`awaiting` に見える時間**：トークンは接続確認の成功後にだけ作るので、接続確認中・接続確認の失敗では承認待ちに出ない。残るのは⑤〜⑥の送信中（最大15秒）で、この間に届いていないリンクは誰も持っていないので承認できない。
- **冪等**：`submit`／`resend` の結果（段階・結果コード）は `msa:` の監査行 Detail の末尾 `；段階=…；結果=…` に残す。同じ `operationId`・同じ内容の再送は、この値と（`accepted` かつ未使用・未期限切れなら）トークンの期限を返し、接続確認も送信も繰り返さない。内容が違えば 409（`operationId`）。接続確認・送信の途中で止まった要求の再送は `checking`／`sending` を返す（再実行はしない。やり直しは `resend`）。
- **`resend`**：`State=Draft`・最新の候補・**`CreatedBy`＝操作者**のときだけ（他人の改訂は `not-candidate`）。トランザクション1で前の `msp:` 行を消し、同じ手順で接続確認→トークン→送信。再認証は不要。
- **`approve`**：再認証（用途 `approve`。初期設定は不要）→1トランザクション：権限・冪等・`expectedEpoch`→トークンを `Used=0→1`（行ID・ハッシュ・`UserId`＝操作者・期限内）→`State=Draft`・最新の候補・`CreatedBy`＝操作者・有効／直前でないことを確認→改訂を `Verified`（`VerifiedAt`・`VerifiedBy`）→状態表を切替（Epoch+1。旧の有効→直前、旧の直前→Superseded）→監査 `mail-settings.approved`（`EntityId`＝改訂ID、Detail＝`承認：変更項目=<項目名>；理由=<理由>`）。途中で外れたら全体を巻き戻し、トークンの消費も戻る。承認の流量制限は利用者別（`VerifyUserLimit`・`VerifyWindow` を `approve|` キーで別に数える）で再認証の消費より前。
- **理由**：前後の空白を除き 1〜**500字**（UTF-16の文字数。1000字の監査 Detail に切り詰めなしで入る長さ）。`AuditDetailText` と同じ除外カテゴリ（制御・書式・行／段落区切り・未割当・私用・孤立サロゲート）を含む文字は**受け付けない**ので、監査へ書く文字列は入力と同一。`AuditDetailText` は `Sem.Web` の internal のため、同じ除外式を `MailSettingsRules.Excluded` へ写し、`authentication-source-checks.py` が両方の式の一致を固定する。初期設定は固定文「初期設定」。
- **パスワード引き継ぎ（12.1）**：host・port・暗号化方式・username のすべてが有効改訂と同じときだけ（`InheritPassword`）。旧 `draft` と新 `submit` の両方に適用。違えば `password` の入力エラー（400・改訂を作らず接続もしない）。
- **旧操作との並存（12.2 の3）**：旧新どちらの保存も `msv:`・`msp:` の両方を消す。旧 `test-send`・`activate` は、監査に `submitted`／`resent`／`approved` のある改訂（＝新しい流れの候補・承認済みの改訂）を扱えない（`not-candidate`／`not-verified`）。旧 `rollback` は PR-3 で撤去した（理由の記録なしで有効設定を入れ替えられる状態は解消。前の設定へ戻すときは新しい変更として `submit`→`approve`）。PR-3 の実装後は旧操作の5つはすべて404、状態APIは `candidate`・`previous`・`changedBy` を返さず（Q49）、承認の理由にセミコロン類（NFKC で `;` になる文字）と見えない結合文字を含められない（監査 Detail の区切り「；」を理由で作れない）。旧の `msv:` 行・旧 `Draft`／`Verified` の改訂は、残っていても承認に使われず、次の `submit` で掃除される。
- **状態API `pending`（GET）**：`{pending: null | {state: 'awaiting'|'expired'|'other', revisionId, expiresAt, summary}}`。`summary`（ホスト・ポート・方式・差出人アドレス・差出人名。パスワード・ユーザー名なし。Q49）は**保存した本人にだけ**。他の管理者の承認待ちは `{state:'other'}` だけ。接続確認・送信に失敗した候補（有効なリンクが無い）は null。既存の `state` の形は変えない。
- **初期設定（12.2 の5・Q46=A）**：`SetupActions` に `pending`・`submit`・`resend`・`approve` を追加（旧操作は PR-3 で外す）。`submit`（`credential` なし）・`approve`（`credential`・`reason` なし。理由は固定文「初期設定」）。確認メールのリンクは `#/account/setup?revision=…&approve=…`。完了条件 `VerifiedBySetupUserAsync`（`VerifiedBy`＝特権アカウント）は、`approve` が `VerifiedBy` に操作者を書くのでそのまま満たされる。
- **差出人名**：`submit` の入力検査で書式文字（Cf）も拒否（6章）。旧 `draft` は変えない。

## 3. 保存モデル・秘密値

### 3.1 migration の要否

- 【判断】**T60・T61・T31 のどれにも migration は不要**（Q48 で A を選んだ場合）。
  - 改訂の状態値は増やさない（2.1）。承認＝`Verified` と `VerifiedAt`／`VerifiedBy` をそのまま使う（`VerifiedAt` は「承認日時」と読み替える）。
  - 承認トークン・再認証は既存の `EmailTickets`、冪等は既存の `Audits.Id`、理由は `Audits.Detail`。
  - `PreviousRevisionId` は巻き戻しに使わなくなるが、列・CHECK はそのまま（履歴として書き続ける）。
- 【判断】Q48 で B（改訂表に `ApprovalReason` 列）を選ぶ場合だけ migration が要る。区分は既存の流儀どおり `manual`（`autoCandidate=true` でも QMIG2 の流儀で `manual`。旧設計10章①）で、`/sem-migration` の手順・`model-provenance.json` の差分記録・`migration-classes.json`・`storage-source-checks.py`・`Sem.Storage.Checks` を同じPRで更新する。SQLite の列追加に CHECK を付けると EF がテーブル再作成を生成する【推測】ため、`authSafe` の判定と既存行の保持の検査を厚くする必要がある。
- 【事実】既存DBの行への影響：作り直し前に `Verified` まで進んで未切替の候補（有効・直前以外）は、新しい承認の対象にならず（承認は `Draft` だけ）、次の保存で `Superseded` になる。旧の `msv:` トークンは新しい承認に使えない（2.5）。データの変換は不要。

### 3.2 影響ファイル（T61・T60）

| ファイル | 変更 |
|---|---|
| `src/Sem.Authentication/MailSettingsService.cs` | `SubmitAsync`（保存＋接続確認＋送信）・`ResendAsync`・`ApproveAsync`（理由・トークン消費・切替を1トランザクション）。状態の読取を4章の形へ。旧 `TestSendAsync`／`VerifyAsync`／`ActivateAsync`／`RollbackAsync` は撤去PRで削除 |
| `src/Sem.Authentication/MailSettingsEndpoints.cs` | 操作 `submit`・`resend`・`approve` と入力検査（`reason` を含む）。`reauth-options` の用途を `submit`／`approve` に。本文上限は `submit`／`approve` が64KiB（credential を含む） |
| `src/Sem.Authentication/Mail/MailSettingsProbe.cs` | `MailProbe` に「接続確認だけ」（接続・TLS・認証で止める）の段階を足す。結果コードは既存の語を使い、段階を区別する |
| `src/Sem.Authentication/MailSettingsOptions.cs` | `ActivationWindow` 削除、`VerificationLifetime`→承認の期限 |
| `src/Sem.Web/ProductUI/mail-settings-view.js` | 4章の画面（通常・初期設定の両モード） |
| `src/Sem.Web/Runtime/Delivery/MailTemplate.cs:136` | 編集不可の種類名 `mailsettings.verify`／`.verify.setup` は【判断】**名前を変えない**（T30 の設計書の参照を壊さない）。件名・本文は「変更承認」の文面へ変える |
| `tests/Sem.MailSettings.Checks`・`tests/Sem.Authentication.Fixture`・`scripts/mail-settings-browser.cjs`・`scripts/authentication-source-checks.py` | 新しい流れの検査（7章） |
| docs：`MAIL-SETTINGS-API.ja.md`・`MAIL-SETTINGS-CONNECTION.ja.md`・`MAIL-SETTINGS-WEB-DESIGN.ja.md`（作り直しへの参照）・`MAIL-TEMPLATE-PLACEHOLDERS.ja.md`（#22・#23 の行番号と文面）・`IMPLEMENTATION-MAP.ja.md` | 追随 |

### 3.3 秘密値（SMTPパスワード）の保護

- 【事実・維持】受信直後に Data Protection（目的 `SEM.MailSettings.v1`）で保護し、平文は保護と接続確認・送信の直前の復号の間だけメモリに置き、使い終えたバッファを消す（`:224-229,346-357`）。DBの CHECK が保護済みペイロード以外を拒否する。
- 【規則】応答に出さない：パスワードは値・長さ・ハッシュ・有無も含めて**状態APIから外す**（T60で現在値の表示をやめるため、`passwordSet` も不要）。ユーザー名・ホスト・差出人も状態APIに出さない（Q49 で承認画面に候補の要約を出す場合だけ、承認する本人へ、パスワードを除く要約を返す）。
- 【規則】監査に残さない：ホスト・ユーザー名・アドレス・パスワード・トークン・credential・SMTP応答本文。残すのは固定語の Action、改訂ID、変更項目名、結果コード、承認の理由（利用者が書いた文。2.7 の注意つき）。
- 【規則】ログ：診断は固定語 `SEM_MAIL_SETTINGS_BOUNDARY` の段階と理由だけ（`MailSettingsEndpoints.cs:204-206`）。接続確認の失敗理由も結果コードだけ。
- 【規則】画面：パスワードは `type=password`・`autocomplete=new-password`、保存後に欄を空にする。承認トークン・credential を DOM・URL・console・保存領域へ置かない（現行の静的検査の項目を維持）。
- 【事実】鍵は `/data/keys`（DBと同じボリューム、バックアップ同梱）。DBと鍵の両方を持つ者は復号できる（旧設計3.3・QMAIL8 は回答済み）。本作業で変わらない。

## 4. API契約と画面（T60）

### 4.1 API（作り直し後）

| action | 方法 | 本文 | 再認証 | 成功時の応答 |
|---|---|---|---|---|
| `state` | GET | なし | 不要 | `{status, epoch, confirmedAt, pending, operatorAddress}` |
| `reauth-options` | POST | `{purpose}`（`submit`／`approve`） | — | `{options, expiresAt}`（現行と同じ） |
| `submit` | POST | `{operationId, credential, host, port, security, username, password, fromAddress, fromDisplayName}` | 要 | `{revisionId, stage, result, recipient, expiresAt}` |
| `resend` | POST | `{operationId, revisionId}` | 不要 | `submit` と同じ形 |
| `approve` | POST | `{operationId, credential, revisionId, token, reason, expectedEpoch}` | 要 | `state` と同じ形 |

- `status`：`unset`／`active`（T31 の段1までは `env` も残す。4.3）。`confirmedAt`：有効な設定が承認（有効化）された日時（`MailSettingsState.ChangedAt`。無ければ null）。`epoch`：承認の競合検出用（画面には出さない）。
- `pending`：操作者本人の承認待ちがあれば `{revisionId, state: 'awaiting'|'expired', expiresAt}`、無ければ null。他の管理者の承認待ちは「別の管理者が変更を進めています」だけを示す（`{state: 'other'}`。値も宛先も出さない）【判断】。
- `stage`／`result`：`stage='check'` の失敗は `address-rejected`／`connect-failed`／`tls-failed`／`auth-failed`／`timeout`、`stage='send'` は `accepted`／`rejected`／`timeout`／`connect-failed`。`recipient` は本人のアドレスの伏せ表示（現行 `MaskAddress`）。
- エラー：入力400（項目別 `code`）、再認証失敗400（`reauthentication`）、承認の拒否400（`approval`。期限・使用済み・他人を区別しない）、`expectedEpoch` 409、`operationId` 409、候補でない409（`not-candidate`）、流量429。権限は現行どおり（401／403／404）。
- 冪等：`submit`／`resend`／`approve` は `operationId`。`submit` の再送は保存済みの改訂と内容が同じなら元の結果を返し、接続確認・送信を繰り返さない（現行の `test-send` の再送と同じ）。
- 【PR-1で確定】承認待ちの読取は、既存 `state` の形を変えずに別の GET `pending` で返す（形と返す相手は 2.8）。`submit`／`approve` の本文・応答・エラーは上の表のとおり（`approve` の失敗は固定の `approval`、`reason` の入力エラーは項目別コード `reason`）。
- 削除する操作：`draft`・`test-send`・`verify`・`activate`・`rollback`（撤去PR）。状態APIから削除する項目：`active`・`previous`・`candidate`・`changedBy`・`environmentConfigured`（T31）。

### 4.2 画面 `#/admin/mail`（製品側のみ。固定mockは変えない）

| 区画 | `data-state` | 内容 |
|---|---|---|
| `#mail-summary`「状態」 | `loading`／`unset`／`active`／`error`（T31段1までは `env`） | 「設定されています」／「設定がありません（確認メールなどを送れません）」と**最終確認日時だけ**。ホスト・差出人・ユーザー名・パスワードの有無・操作者・epoch・直前の設定は出さない（T60）。読込失敗は `error`（未設定に見せない） |
| `#mail-form`「設定の変更」 | — | 入力欄（初期値は Q47）と「保存して接続を確認する（パスキーで確認）」。成功時は続けて確認メールを送る旨を明記 |
| `#mail-pending`「承認待ち」 | `none`／`check-failed`／`send-failed`／`awaiting`／`expired`／`other` | 結果コードの日本語、送信先（伏せ）、期限、「接続確認と確認メールをやり直す」 |
| `#mail-approve`「変更の承認」（承認URLから開いたときだけ） | `ready`／`done`／`rejected` | （Q49 が A なら候補の要約）、理由の入力欄（必須・100字）、「変更を承認して有効にする（パスキーで確認）」 |
| `#mail-status` | `info`／`ok`／`error` | 進行・結果。エラーは `role=alert` |

- 外す区画：`#mail-current`（値・履歴）、`#mail-candidate`（テスト送信）、`#mail-switch`、`#mail-rollback`、`#mail-env-warning`（T31段1で）。
- 維持する取り扱い：operationId と結果不明の同じ本文での再送、二重クリック防止、`expectedEpoch` の409で最新を取り直す、エラーは固定コードから日本語へ写す、localStorage／sessionStorage／console／innerHTML を使わない、表示中は `authentication.js` の定期再読込を止める（`MAIL-SETTINGS-CONNECTION.ja.md` 32-41行）。
- 初期設定（`#/account/setup` の埋め込み、`ctx.setup=true`）：同じ区画から再認証を除いたもの（Q46）。

### 4.3 T31 との境目（画面の表示）

- 【判断】T61 の画面PRが T31 より先に入る場合、`status=env` は「環境変数の設定で動作中です（廃止予定）。この画面で設定して承認すると置き換わります」とだけ表示し、値は出さない。現行の `env` 表示と同じ情報量で、未設定に見せない（U01）。T31 段1で `env` を削除する。

## 5. 環境変数による送信設定の廃止（T31）

### 5.1 影響範囲

【事実】`grep SEM_MAIL_`（docs 以外）は次の **21ファイル**。ただし `SEM_MAIL_SETTINGS_FIXTURE`（検査用ホストの切替）・`SEM_MAIL_SETTINGS_BOUNDARY`（診断ログの固定語）・`SEM_MAIL_SETTINGS_VERBOSE` は**環境変数の送信設定ではなく残す名前**。

| 区分 | ファイル | 内容と対応 |
|---|---|---|
| 読み取り本体 | `src/Sem.Authentication/Mail/MailSettings.cs` | 6変数の読み取り（`:10-44`）。**削除** |
| 送信器 | `src/Sem.Authentication/Mail/ConfiguredEmailSender.cs` | ②環境変数の分岐・`SEM_MAIL_ENV_IGNORED`／`_IN_USE`（`:23,33-35,53-54,64,90-91,105-111`）。環境変数の分岐を削除し「DB→NotConfigured」 |
| 境界 | `src/Sem.Authentication/MailSettingsEndpoints.cs` | 一致は診断の固定語だけ。状態APIの `environmentConfigured` を削除 |
| 起動 | `src/Sem.Web/Program.cs` | `AddSemMail(product.Mail)`・起動時の固定語（`:56,62-65`）。引数と固定語を Q45 に合わせる |
| 初回設定 | `src/Sem.Web/Runtime/FirstSetupHost.cs`・`src/Sem.Hosting/FirstSetupStartup.cs` | ③を飛ばす条件（`FirstSetupStartup.cs:115-125`）。常に③（DBに有効設定がなければ必要） |
| 運用者コマンド | `src/Sem.Hosting/HostOperator.Mail.cs` | 「DB→環境変数」（`:13-31,46-51`）。DBだけ |
| 画面 | `src/Sem.Web/ProductUI/mail-settings-view.js`・`first-setup-view.js` | `env` 表示・警告（`:163-168`）、初回設定の「環境変数ありの配置」分岐（`first-setup-view.js:169,269`）。削除 |
| 静的検査 | `scripts/authentication-source-checks.py` | `SEM_MAIL_ENV_*` の検査（`:2448,2528-2530`）と、**docs に `SEM_MAIL_SMTP_HOST` の語があることを要求する検査**（`:2147,2166`。`BUSINESS-MAIL-CONNECTION`・`DAILY-DIGEST-CONNECTION` 等）。docs と同時に直さないと落ちる |
| ブラウザー検査 | `scripts/mail-settings-browser.cjs`・`scripts/first-setup-browser.cjs` | 環境変数あり／なしの節（`mail-settings-browser.cjs:207`〜、`first-setup-browser.cjs:373-390`）。削除・置換 |
| 検査 | `tests/Sem.Mail.Checks/Program.cs` | `MailSettings.Load` の検査（`:16-55`）。削除し、`SEM_MAIL_*` があるときの起動の扱い（Q45）を検査 |
| 検査 | `tests/Sem.MailSettings.Checks/Program.cs`・`Harness.cs` | 環境変数の模擬・固定語（`Program.cs:121-124,240-241`、`Harness.cs:114`）。削除 |
| 検査 | `tests/Sem.Authentication.Fixture/Program.cs`・`MailSettingsFixture.cs` | `EnvironmentSettings()`・`/fixture/mail-settings/environment`（`MailSettingsFixture.cs:38-40`）。削除（`SEM_MAIL_SETTINGS_FIXTURE` は残す） |
| 検査 | `tests/Sem.PrivilegedSetup.Checks/Harness.cs`・`tests/Sem.HostEmergency.Checks/Harness.cs` | 「メールあり」の配置を環境変数で作っている（`:173`、`:169`）。**DBに有効設定を入れる準備へ置き換え** |
| 検査 | `tests/Sem.Hosting.Checks/FirstSetupMailChecks.cs`・`FirstSetupMailHost.cs`・`InitStorageChecks.cs` | ③を飛ばす配置（`FirstSetupMailChecks.cs:727-747`）、`env-mail` の段階、`InitStorageChecks.cs:150,158`。削除・置換 |

【事実】`SEM_MAIL_` の文字列は無いが、環境変数の型 `MailSettings`（`Host, Port, Security, From, Username, PasswordFile`）や `ProductSettings.Mail` に依存する追加のファイル：

- `src/Sem.Hosting/ProductSettings.cs`（`Mail` 引数、`MailSettings.Load(env)`、demo配置で `SEM_MAIL_*` があれば `SEM_PRODUCT_MIXED_CONFIGURATION`。`:6,13,34`）
- `src/Sem.Hosting/HostOperator.cs:56,60`・`HostOperator.Emergency.cs:26`（`product.Mail` の判定）
- `src/Sem.Authentication/Mail/MailServiceCollectionExtensions.cs`（`AddSemMail(MailSettings?)`）
- `src/Sem.Authentication/Mail/SmtpEmailSender.cs:26-31,58`（環境変数用のコンストラクターとパスワードファイルの読み取り）
- `src/Sem.Authentication/MailSettingsService.cs:103,140`（`GetService<MailSettings>()`）
- 検査：`tests/Sem.Hosting.Checks/FirstSetupAdminChecks.cs:75`、`tests/Sem.Mail.Checks/DatabaseMailChecks.cs:95,106,198-204`、`tests/Sem.Notification.Checks/BusinessMailChecks.cs:379,417`（偽SMTPへ送る送信器を作るために `MailSettings` を使っている。検査用の作り方へ置き換えが要る）
- docs（`SEM_MAIL_` を含む15本）：`docs/runtime/MAIL.ja.md`・`MAIL-SETTINGS-API.ja.md`・`MAIL-SETTINGS-WEB-DESIGN.ja.md`・`PUSH-MAIL-SETUP.ja.md`・`EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md`、`docs/auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md`・`FIRST-SETUP-WEB-DESIGN.ja.md`・`INIT-STORAGE-DEPLOY.ja.md`・`INIT-STORAGE.ja.md`・`PRIVILEGED-SETUP.ja.md`、`docs/ui/BUSINESS-MAIL-CONNECTION.ja.md`・`DAILY-DIGEST-CONNECTION.ja.md`・`MAIL-SETTINGS-CONNECTION.ja.md`・`PRIVILEGED-SETUP-CONNECTION.ja.md`、`docs/superpowers/plans/2026-12-14-first-setup-mail-first.md`（計画の履歴。【判断】書き換えない）。
- 【事実】`deploy/`・`.github/workflows/` に `SEM_MAIL_*` の設定は無い（workflow の一致は `SEM_FOCUSED_MAIL_SETTINGS` だけ）。実配置（NAS）の環境変数の有無はリポジトリからは分からない。

### 5.2 起動時の移行・互換

- 【事実】T21 の補足「実SMTPの送信・切替はV2・V3で確認済み」から、実配置は既にDBの有効設定で送っている見込み【推測】。ただし配置に `SEM_MAIL_*` が残っているかは不明。
- 【判断】廃止後に `SEM_MAIL_*` が配置に残っている場合の扱いは Q45。既定案：**起動は続け、値は読まず、変数名の有無だけを見て固定語 `SEM_MAIL_ENV_RETIRED` を標準エラーへ1行出す**（自動更新（sem-cd）で起動拒否による停止を起こさないため）。DBに有効設定が無ければ送信は `NotConfigured`（成功扱いにしない）で、画面は「設定がありません」と表示する。
- 【判断】demo配置で `SEM_MAIL_*` があれば起動拒否（`SEM_PRODUCT_MIXED_CONFIGURATION`）する現行は、名前の一覧だけを `ProductSettings` に残して維持する（demo と実配置の取り違えの検出のため）。
- 【判断】初回設定（Web・端末の両経路）は「環境変数あり」の分岐が無くなり、常に③（メール設定の確認）を通る。端末経路の `--link-to-terminal` の条件「環境変数なし・DBの有効設定なし」は「DBの有効設定なし」になる。
- 【判断】運用者コマンド（`setup-privileged`・緊急復旧）は DB の有効設定だけを見る。無ければ従来どおり `mail-not-configured`。
- 【判断】データの移行（環境変数の値をDBへ取り込む）は**行わない**（旧設計6章②の判断を維持。パスワードファイルを読むWeb経路を作らない）。

### 5.3 段階的な廃止順序

1. **利用者作業（事前確認）**：実配置の管理画面が `active`（DBの設定で動作中）であること、起動ログに `SEM_MAIL_ENV_IGNORED`／`SEM_MAIL_ENV_IN_USE` のどちらが出ているかを確認する。`IN_USE` なら先に画面でDB設定を承認・有効化する。→ 実機検証の項目として依頼（7.3）。
2. **段1（読まない）**：送信器・状態API・画面・初回設定・運用者コマンドが環境変数を読まない。`MailSettings` 型は残し、`ProductSettings` は名前の有無だけを見る。検査の「メールあり」の配置をDB準備へ置き換え。
3. **利用者作業**：配置から `SEM_MAIL_*` とパスワードファイルを削除（起動ログの固定語が消えることを確認）。
4. **段2（削除・文書）**：`MailSettings` 型・`SmtpEmailSender` の環境変数用コンストラクター・パスワードファイルの読み取りを削除。docs（5.1 の15本）と静的検査の docs 語の要求を更新。

## 6. T47（送信元の表示名）との関係

- 【事実】DB設定には差出人名 `FromDisplayName`（必須・1〜64字）が既にあり、送信は `new MailboxAddress(名前, アドレス)`（MimeKit が RFC 2047 で符号化。文字列連結でヘッダーを作らない）で行う（`MailSettingsProbe.cs:135`、旧設計10章②）。改行・NUL・制御文字（`char.IsControl`）・行／段落区切り・空白だけは入力（`MailSettingsEndpoints.cs:36-45,120-121`）と送信側の再検査（`ConfiguredEmailSender.cs:124-148`）の両方で拒否し、DBの CHECK が長さを固定している。
- 【事実】T47 の題「`SEM_MAIL_FROM` を『表示名 user@host』形式でも扱う」は環境変数の拡張で、Q05=A（環境変数の廃止）と両立しない。
- 【判断】T47 は**環境変数ではなく、DB設定の `FromDisplayName` で満たされたものとして閉じる**ことを提案する（`SEM_MAIL_FROM_NAME` などの新しい変数は作らない）。残るのは実メールでの受信側の表示（文字化けしないこと）の確認だけで、これは利用者作業。
- 【事実】現在の拒否規則は Unicode の書式文字（一般カテゴリ Cf。例：右から左への上書き U+202E、ゼロ幅文字）を拒否していない（`char.IsControl` は Cc だけ）。【推測】受信側で差出人名の見た目を偽装できる余地がある（ヘッダー注入ではない）。【判断】T61 の保存の入力検査（`submit`）で、差出人名の Cf も拒否する（監査の整形 `AuditDetailText` が既に Cf を除いているのと揃える）。既存の有効改訂は送信側の再検査で弾かない（既存の設定が突然送れなくならないよう、入力側だけ厳しくする）。

## 7. PR分割と検査観点

### 7.1 PR分割（1接続＝1PR。いずれも migration なし。Q48=B の場合だけ PR-1 の前に migration の単独PRを足す）

| PR | 内容 | 検査（ローカル＝.NET・静的／CIだけ＝ブラウザー） |
|---|---|---|
| **PR-1 新API（追加だけ）** T61 | `submit`・`resend`・`approve`、接続確認の段階、承認トークン（`msp:`）、理由、再認証の用途追加、差出人名の Cf 拒否。旧操作・画面は残す | `Sem.MailSettings.Checks`：接続確認の失敗で送らない・有効設定不変、接続確認の成功だけ送る、偽SMTPに届いたメールのリンクで承認、理由の必須・長さ・制御文字、理由が監査 Detail にある、承認は送った本人だけ・一回限り・30分・旧 `msv:` トークン不可・期限切れ、承認と切替が同じトランザクション（`expectedEpoch` 競合でトークンが消費されない）、再送で前のリンク無効、流量制限、冪等の再送、権限（401／403／404）、パスワード・トークンが応答・DB平文・ログ・監査に無い。既存の `Sem.Mail.Checks`・`Sem.Authentication.Checks`・`Sem.Hosting.Checks`・`Sem.PrivilegedSetup.Checks` と静的検査の回帰 |
| **PR-2 画面** T60＋T61 | `mail-settings-view.js` を4章の画面へ（通常・初期設定の両モード）。状態APIを4.1の形へ（`env` は残す）。現在値の表示・テスト送信・切替・巻き戻しの区画を外す | 静的検査 `authentication-source-checks.py`（新しい操作名・順序・`#mail-env-warning` の扱い）、`mock-checks.py`（固定mock不変）、`browser-ci-checks.py`。**集中ブラウザー検査 `mail-settings-browser.cjs`（`SEM_FOCUSED_MAIL_SETTINGS`）は書き直しが大きく、CIの `acceptance-browser-focused` でだけ動く**：保存1回で `submit` 1回・再認証1回、接続確認の失敗表示（未承認のまま）、承認URLでトークンがURL・DOMから消える、開いただけでは承認しない、理由なしは送れない、他の管理者は承認できない、承認後に状態が `active` と最終確認日時だけ、現在値・直前の設定・巻き戻しが画面に無い、4幅×明暗、DOM／URL／consoleに秘密なし、demoで無効、初期設定の節（15節）の新しい流れ |
| **PR-3 旧操作の撤去** T61 | `draft`・`test-send`・`verify`・`activate`・`rollback` と対応するサービス・検査・docs（API契約・接続文書） | `Sem.MailSettings.Checks`（旧操作は404）、静的検査 |
| **PR-4 T31 段1（読まない）** | 5.3 の2。`env` の状態・警告・初回設定の分岐・運用者コマンドの環境変数経路を削除。起動時の扱い（Q45） | `Sem.Mail.Checks`（環境変数があっても読まない・固定語1行・値なし）、`Sem.MailSettings.Checks`、`Sem.Hosting.Checks`（常に③）、`Sem.PrivilegedSetup.Checks`・`Sem.HostEmergency.Checks`（DB準備で「メールあり」）、静的検査。ブラウザー：`mail-settings-browser.cjs`・`first-setup-browser.cjs` の環境変数の節の削除（CIだけ）。**事前に 5.3 の1（利用者の確認）が要る** |
| **PR-5 T31 段2（削除・文書）** | `MailSettings` 型・パスワードファイル読取の削除、検査の送信器の作り方の置換、docs 15本と静的検査の docs 語の更新 | `Sem.Mail.Checks`・`Sem.Notification.Checks`・`Sem.Hosting.Checks` ほか全 .NET 検査の build、静的検査。`grep SEM_MAIL_` が残す名前（`SEM_MAIL_SETTINGS_*`・`SEM_MAIL_ENV_RETIRED`）と履歴文書だけになること |
| （PR-6 初回設定）Q46=A の場合 | Web初回設定（③）と端末経路に接続確認の段階を足す。理由は固定文「初期設定」を監査へ | `Sem.Hosting.Checks`（`FirstSetupMailChecks`）、`Sem.PrivilegedSetup.Checks`、`first-setup-browser.cjs`（CIだけ） |

- 【判断】順序：PR-1→PR-2→PR-3 を先に（利用者に見える変更）、T31 は PR-4→PR-5。PR-2 は `status=env` を残すので、T31 の利用者確認を待たずに進められる（4.3）。PR-4 は利用者の確認（5.3 の1）の後。
- 【判断】PR-1 は状態APIの形を変えない（変えると現行画面とブラウザー検査が壊れるため。応答の形の変更は画面と同じPRに入れる。T58 の補足にある既存の流儀）。

### 7.2 検証の区分

- **ローカル**：.NET の検査（Q21=A。`~/.dotnet`）、静的検査（py）。
- **CIだけ**：ブラウザー検査（`mail-settings-browser.cjs`・`first-setup-browser.cjs`・`product-authentication-browser.cjs`。`acceptance-browser-focused`）。ローカルで動かしたと報告しない。
- **合成でも確かめられないもの**：偽SMTPは平文のため、TLS経路（STARTTLS・暗黙のTLS・証明書検証）と、実際のプロバイダーでの「接続確認は通るが送信で拒否される」挙動は合成では確認できない。

### 7.3 利用者作業（実SMTP・実メール・実機。検証できない）

以下はAIでは確かめられない。ダッシュボードの `verifications` へ載せる候補：

1. 実配置で起動ログの固定語（`SEM_MAIL_ENV_IGNORED`／`_IN_USE`）と管理画面の状態を確認する（PR-4 の前提）。期待：DBの設定で動作中。
2. 実SMTPで保存→接続確認が成功し、確認メール（変更承認URL）が実際に届く。誤ったパスワードで「接続確認に失敗」になり、送信設定が変わらないこと。
3. 実メールの承認URLから理由を入力して承認し、以後の業務メールが新しい設定で届く。差出人名が受信側で文字化けしない（T47）。
4. PR-4／PR-5 の後、配置から `SEM_MAIL_*` とパスワードファイルを削除して再起動し、メールが送れること。
5. 実端末のパスキーでの再認証（保存・承認）。

## 8. 利用者に確認が必要な未決事項

| 番号 | 質問 | 選択肢（先頭が推奨） |
|---|---|---|
| Q45 | 廃止後に配置へ `SEM_MAIL_*` が残っていたら起動をどうするか | **A：起動は続け、値は読まず、固定語を1行だけ出す**（自動更新での停止を避ける）／B：起動を拒否する（設定の取り違えを確実に止める。自動更新で止まる恐れ）／C：何も出さず無視する |
| Q46 | 初期設定（端末リンク経路・Webの初回設定）にも新しい流れを当てはめるか | **A：接続確認の段階だけ足す。理由は求めず「初期設定」と固定で記録する**（パスキー未登録のため再認証もしない）／B：理由の入力も求める／C：初期設定は今のまま |
| Q47 | 「設定の変更」の入力欄に初期値を入れるか | **A：空欄で始める（現在値を画面に出さない＝T60）。ユーザー名を入れてパスワードを空にしたら今のパスワードを引き継ぐ動作は残す**／B：空欄で始め、引き継ぎもやめる（毎回パスワードまで入力）／C：秘密以外の現在値を初期値に入れる（T60と食い違う） |
| Q48 | 承認の理由の長さと記録先 | **A：1〜100字。監査（全体の監査履歴に出る）だけに記録し、migrationなし**／B：1〜200字。設定の表に列を足して全文を残し、監査には先頭100字（migrationあり） |
| Q49 | 承認画面に「承認する変更の内容」（ホスト・ポート・方式・差出人。パスワードは出さない）を表示するか | **A：承認画面にだけ表示する（何を承認するか分かるように。現在値ではない）**／B：表示しない（理由とボタンだけ） |
| Q50 | パスキーでの本人確認をどこで求めるか | **A：保存と承認の両方（今と同じ回数）**／B：承認だけ |
| Q51 | 誰が承認できるか | **A：保存して確認メールを受け取った本人だけ**／B：リンクを持つ全体管理者なら誰でも（メールの転送で他の管理者が承認できる） |

### 8.1 回答の状況（2026-12-22 追記）

- Q46＝A・Q47＝C（画面）・Q48＝A・Q49＝A・Q50＝A・Q51＝A は 2.8 のとおり実装済み（PR-1〜PR-3）。
- **Q45＝A（起動は続け、値は読まず、固定語を1行だけ出す）は、推奨Aで仮に決定**（コーディネーターの判断。りょうすけの承認ではない。希望があれば変更する）。固定語は `SEM_MAIL_ENV_RETIRED`。移行がなく、あとから変えられる。
- 実装：PR-4（T31 段1）。`ProductSettings.Load` は `SEM_MAIL_*` を読まず（値も検査しない）、有無だけを `MailEnvironmentPresent` に控える。送信器・運用者コマンド・初回設定は DB の有効設定だけを見る。初回設定の③は常に通る。実配置は事前確認（5.3 の1）で `SEM_MAIL_ENV_IGNORED`（DBの設定で動作中）だったため、停止の恐れはない（A2の出力）。
- 実装：PR-5（T31 段2）。`MailSettings` 型と環境変数の経路（`SmtpEmailSender` の環境変数用コンストラクター・パスワードファイル読み取り）、状態APIの `env`／`environmentConfigured`、画面の `#mail-env-warning` を削除。`MailSecurity` 列挙は残す。環境変数の有無の検知（`MailEnvironment.AnyPresent`、固定語の1行）は残す。

## 9. 参照

- 要件：Notion「要件・整合性・テスト観点」F13・D04・N04・U01（2026-12-15 版を 2026-12-17 に取得）。
- ダッシュボード：タスク表 T21・T22・T31・T47・T60・T61（2026-12-17 07:37 UTC 版）。
- コード：1.2 のファイル（`main` `72cbe96`）。

## 12. 独立レビュー（2026-12-17。Opus・読み取り専用）の指摘と、実装前に反映すること

設計書の作者とは別のレビューが、現行コードと突き合わせて見つけたもの。**以下を満たさない実装は採らない**。行番号はレビュー時点（`72cbe96` 以降 src・scripts・tests に差分なし）。確認できたことと推測を分けて書く。

### 12.1 実装前に直す（高）

1. **パスワード空欄の引き継ぎが、既存のSMTPパスワードを別ホストへ送る経路になる（確認済み）。** 現行の `MailSettingsService.cs:238-243` は、ユーザー名があってパスワードが空なら、ホストやポートが変わっていても有効改訂の保護済みパスワードを複製する。`MailSettingsProbe.cs:131` はその平文で認証する。本設計の 2.1（保存直後に自動で接続確認＝認証まで行う）、Q47 推奨A（空欄なら現在を維持）、T60（現在のホストを画面に出さない）が重なると、`host=攻撃者の公開ホスト`・`username=現行と同じ`・`password=""` の送信で、承認の前に本物のパスワードが届く。ホスト名の打ち間違いでも同じ。
   **規則：パスワード空欄の引き継ぎは、host・port・暗号化方式・username のすべてが有効改訂と同じときだけ許す。1つでも違えば `password` の入力エラーにする。** 3.3 と Q47 に反映し、PR-1 の検査に「ホストだけ変えて空パスワード→拒否」を入れる。Q50（パスキーの確認回数）が B（承認時のみ）でも、この規則は変えない。

### 12.2 実装前に直す（中）

2. **`resend` が他の管理者の候補に使えると、Q51「本人だけ」が崩れる（確認済み）。** 現行の `TestSendAsync`（`:320`）は `State=="Draft"` だけを見て `CreatedBy` を確かめず、トークンの `UserId` は送信を呼んだ人になる（`:324`）。**規則：`resend` と、Q49 の候補要約は `revision.CreatedBy == 操作者` に限る。** 検査に「別の管理者の revisionId では resend も要約も拒否」を入れる。
3. **旧操作と新操作が並存する期間（PR-1〜PR-3）の規則を決める（推測を含む）。** 現行の `draft` は `msv:` だけを消す（`:248`）。新しい候補に旧 `test-send`→`verify`→`activate` を使うと、理由を記録せず有効化できる（F13 の理由記録を回避）。**規則：新旧どちらの保存でも `msv:` と `msp:` の両方を消す。`approve` は同じトランザクション内で「`State=Draft` かつ最新の候補」を確かめる。旧 `test-send`／`activate` は新しい流れの候補を扱えないようにするか、PR-1 の時点で旧操作を止める。**
4. **接続確認と送信の実行単位、トークンを発行する時点を決める。** 2.1（1回のSMTPセッションで続けて行う）、3.2（`MailProbe` に接続確認だけの段階を足す）、2.3（15秒＋15秒）が食い違う。2.2 の check-failed は「トークンなし」だが、現行の流れ（トークンを保存してから送信し、失敗したら使用済み。`:315-335`）を踏襲すると、確認中も `pending=awaiting` に見える。**トークン行をいつ・どのトランザクションで作るか（その時点で `Draft` を再確認するか）、`submit` の結果を冪等用の監査行（`msa:`）の Detail にどう残すかを、実装前に 2 章へ書く。**
5. **初期設定（端末リンク）の経路が新しい流れで定義されていない（確認済み）。** `SetupActions` は `["state","draft","test-send","verify","activate"]`（`MailSettingsEndpoints.cs:192`）、完了条件 `VerifiedBySetupUserAsync`（`:116-119`）は `VerifiedBy==特権アカウント` に依存する。PR-3 で旧操作を消すと、初期設定が新しい操作へ移っていない限り動かない。**初期設定用の `submit`／`approve` の本文（credential なし・理由は固定文）と `SetupActions` の変更を PR-1／PR-2 に明記する。Q46 の選択肢 C（初期設定は今のまま）は PR-3 と両立しない。C が選ばれたら PR-3 は止める。**
6. **T31 段1（PR-4）が自動マージ・自動配備で先に入ると、ロックアウトになる経路（確認済み＋推測）。** `ConfiguredEmailSender.cs:111` は、DBに有効設定がなければ環境変数を使う。緊急復旧は `HostOperator.Emergency.cs:26` で、メール未設定なら `mail-not-configured` で拒否する。実配置が `SEM_MAIL_ENV_IN_USE`（DBに有効設定なし）のまま PR-4 が配備されると、業務メール・復旧メール・緊急復旧がすべて止まり、パスキーを失った管理者は復旧できない。5.3 の「利用者確認の後」を止める仕組みが、CLAUDE.md の自律サイクル（必須CIが通れば自動マージ）には無い。**規則：PR-4 は、利用者の実機確認（`verifications`）の回答が届くまでドラフトのままにし、自動マージを有効にしない。あわせて「環境変数あり・DBに有効設定なし」の間は、起動ログと管理画面で強く警告する。**
7. **静的検査の固定箇所の漏れ（確認済み。`scripts/authentication-source-checks.py`）。** T61（PR-1／PR-3）：`:2493`（`TestSendAsync(AccountPasskeySession` で分割しているため、メソッドを消すと IndexError）、`:2494`（`Options.ActivationWindow`・`verification-expired` を要求）。T31（PR-4／PR-5）：`:2140`・`:2160`・`:2465`（`AddSemMail(product.Mail)`）、`:2461`（`product.Mail is null && !await MailMaybeConfiguredAsync`）、`:2462`（`EnvironmentIgnoredNotice`）、`:2465`（`configuredMail.EnvironmentNoticeAsync` が1回）。本設計が挙げた `:2448, 2508-2531, 2528-2530, 2147, 2166` に加え、これらを該当PRで更新する。

### 12.3 後でよい（低）

- Q49 の推奨A と 4.1 の食い違い：`state`／`pending` に候補要約の項目が無い。項目と返す相手（作成者本人だけ）を書き足す。
- 承認の流量制限が未記載（256bitトークンなので総当たりは実質無いが、記載する）。`submit` の処理順（流量制限を、再認証の消費と保存より前に置く）も書く。
- 接続確認の結果コード（`connect-failed`／`timeout`／`tls-failed`／`auth-failed`）の差が、公開ホストへのポート調査や資格情報の当否判定に使える。利用者別1時間5回・IP別10回で抑えられているため、残るリスクとして書く程度。
- 平文パスワードがメモリに残る（`string`・`JsonDocument`）。現行と同じ。3.3 の「バッファを消す」は byte[] に限ると補記する。
- 理由欄は全体の監査履歴で全管理者に見える（2.7 の注意書きで足りる）。
- `timeout` でも実際には届いていて、リンクが使用済みになる場合がある（安全側だが案内文が要る）。

### 12.4 問題なしと判断された観点（読んだ範囲）

承認トークンの再利用・同時承認・期限直前（`Used=0→1` の条件付きUPDATEと期限判定が `BEGIN IMMEDIATE` 内）／別ユーザーによる承認（`t.UserId == s.UserId` と毎回の全体管理者確認。12.2 の2を除く）／CSRF・リンクプレビュー（トークンはURLのフラグメント、承認はPOSTで Origin 完全一致・Antiforgery・本人のセッション・パスキー再認証）／接頭辞変更による旧リンクの失効／SSRF（`MailEndpointGuard` が名前解決した全アドレスを検査し、検査したIPへ直接接続。IPリテラル拒否・ポート3つ・証明書検証は緩めない）／応答・ログ・監査への秘密値（固定語だけ・静的検査 `:2497-2499` が固定）。設計書が引く行番号10件以上の抜き取りは、すべて一致した。

注：レビュアーは「設計書が main に入っていない」と報告したが、これは squash マージで履歴が分岐しているための誤りで、`origin/main` にこの設計書が存在し、`2fd177e` の内容と差分が無いことを確認した。
