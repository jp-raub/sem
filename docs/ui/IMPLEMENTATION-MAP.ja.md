# 採用モックの画面基準と機能接続順

## 正本と現在地

- 要件の正本はNotion「要件・整合性・テスト観点」。この資料は**実装用の画面・接続対応表**で、要件を追加・変更しない。
- UI基準：`9cf8b031258fa1c9afe9668f54e61f002c4bce17` の `mock/`。`wwwroot` の171資産と読み込み順を保持する。
- 機能の参照元：保全済み旧main `812b2784212e9015ecbbce31280e48cb0bc65e84`。**旧Razor画面・CSS・描画は戻さない**。旧コードの存在は新mainへの移植完了を意味しない。
- 既定公開配置はUIデモ。明示実認証モードでは既存パスキー認証とDBの一覧・イベント詳細・プロフィール・本人アカウント・保存済み配色の参照と個人の配色の保存を接続済み。メール、参加登録、通知、管理者の手動受付・取消は実接続前（本人の受付QRの発行・表示・再発行はWP19 PR⑥、管理者の受付一覧・QR読取履歴の表示はWP19 PR⑦、管理者のQR読取り→受付完了はWP19 PR⑧で接続済み）（プロフィールの保存・プロフィールQRの発行・閲覧は接続済み）。`/about`、`/api/version` と公開版照合だけは実装済み。
- `app.js` 単体で判断しない。`management-navigation.js` → `invitation-approval.js` → `invitation-administration.js` を含む、`index.html` の全ラッパー適用後を基準にする。

## 招待管理者の参照・入力接続

[全体依頼・台帳・判断／直接発行／失効入力](INVITATION-ADMINISTRATION-CONNECTION.ja.md)を採用位置へ接続する。サーバーの現DB全体権限で認可し、秘密コードは取得しない。確定保存・通知は未接続と明示し、サービス管理全体の完成にはしない。

## 共通メニューの接続追補

[共通メニューの契約と未接続経路](COMMON-MENU-CONNECTION.ja.md)。採用mockの役割別項目順・文言・補助表示設定と、同URL／外側／Escapeの閉じる動作を揃える。通知・招待・サービス等の未接続URLを一覧へ偽装せず、未接続範囲・権限不足・不明URLを分ける。これらの業務画面全体・保存・許可要求等の完成にはしない。

## 独立コメント入力の接続

保存済みイベント参照に、[独立コメント入力UI](COMMENT-EDITOR-CONNECTION.ja.md)を追加した。サーバーの受付ヒントと開く直前の再取得、×／Escapeの本人×イベント下書き保持、明示キャンセルの破棄、背景非閉鎖を接続する。投稿保存・参加登録／設問回答との同時保存は未接続で、投稿ボタンは無効。既定公開配置のdemo・固定171資産・実volume保護は維持し、全UI完成とはしない。

## 固定画面一覧

機械可読の基準は `tests/fixtures/ui-route-baseline.json`。18経路 × 未ログイン／参加者／イベント限定管理者／全体管理者の72表示を記録する。動的IDの代表値は `e1`（募集中）、`e2`（非公開）、`e3`（閲覧）、`u1`（プロフィール）。モック内の権限別**表示**であり、製品APIの認可試験ではない。

|経路|画面・扱い|
|---|---|
|`#/`|未ログインの入口／イベント一覧、並べ替え、新規イベント入口|
|`#/login`|パスキーログインの模擬画面|
|`#/register?invite=SESSION-DEMO`|招待登録。人数・期限・失効の分岐は別状態|
|`#/account/enrollment`|メール確認→初回パスキー登録の模擬フロー|
|`#/account/recovery`|認証復旧の模擬フロー|
|`#/profile`|プロフィール管理、SNS・追加設問・登録履歴・プロフィールQR|
|`#/profiles/u1`|プロフィール閲覧（動的な本人／他者）|
|`#/account/manage`|アカウント管理の統合入口|
|`#/account`|マイアカウント（プロフィール枠＋アカウント管理枠＋この端末の通知。共通メニューの入口。T62）|
|`#/account/passkeys`|パスキー管理。旧入口も残る|
|`#/account/email`|メールアドレス変更|
|`#/account/notifications`|端末の通知設定。旧入口も残る|
|`#/notifications/manage`|通知管理。許可設定と通知事項の定義|
|`#/invitations/manage`|本人リクエスト／管理者許可・拒否・直接発行|
|`#/messages`|メッセージボックス|
|`#/admin/users`|サービス管理。全体管理者以外の拒否表示も固定|
|`#/admin/accounts`|ユーザー一覧（T29 PR-5）。アカウント表と行の詳細・認証リセット開始。権限の編集はこのページの編集モード（`#acct-roles-edit`。サービス管理の編集モードとは別の下書き）。メニューは未切替|
|`#/events/e1`|募集中イベント、名簿、担当管理者のチェックイン・通知タブ|
|`#/events/e2`|非公開イベント。担当外の拒否／全体管理者の表示|
|`#/events/e3`|閲覧イベント。担当外では管理タブを出さない|

イベントはタブ切替でURLが変わらない。22個の表示タブについて選択、表示パネル、ARIA関連付けを実ブラウザーで検証する。モーダルも別URLではなく、次表で追跡する。

## 主要状態の接続チェックリスト

**列挙済み＝自動検証済み／実装済みではない。** 画面基準回帰が確認するのは上記72表示と22タブ、および代表4モーダル（プロフィール編集・招待リクエスト・直接発行・イベント作成）の表示／フォーカス／閉じるだけ。未記載の細部は固定モックの該当操作を確認して追加する。合成モックに存在しない通信待ち・通信失敗は、接続時に既存DOM内の状態として実装する（別UIへ作り替えない）。

|領域|同一画面で保持する主要状態・操作|主な固定モックの実装|
|---|---|---|
|共通|メニュー開閉、役割別項目、ヘルプ、必須／任意、狭幅、ライト／ダーク、サイト→イベント→個人テーマ|`site-ui.js`, `management-navigation.js`, `settings-refinement.js`|
|認証|利用可能／非対応／中断／失敗、招待不正・期限・人数・失効、メール確認待ち・再送・期限切れ、初回登録、復旧限定状態|`account-notifications.js`, `account-management.js`|
|一覧|募集中／閲覧／非公開、空一覧、題名／開催日時ソート、新規作成、プリセット選択（新規作成の製品接続はWP09 PR①：[EVENT-CREATE-CONNECTION](EVENT-CREATE-CONNECTION.ja.md)）|`app.js`, `definitions.js`, `event-opening.js`|
|イベント|タイムテーブル、占有枠の本人表示、空枠選択、兼務、上限、統合申込み、観覧、取消、部分成功・競合|`entry-refinement.js`, `attendance.js`, `event-rules.js`, `event-features.js`|
|編集|概要、曲／進行、秒単位、準備継承、並べ替え、フェーズ、パート、設問、管理者、下書き反映、欄だけ取消、全体保存／取消、理由必須削除|`event-refinement.js`, `settings-refinement.js`, `phase-refinement.js`, `preset-refinement.js`, `modal-overview.js`|
|進行|現在・次曲、開始／停止・補正、予実時刻、余裕時間、遅れ、操作取消、一般／管理者の表示差|`progress-refinement.js`, `progress-audience.js`, `time-comparison.js`, `live-buffer-proposal.js`|
|名簿・プロフィール|検索・並べ替え、公開回答、本人／他者、SNS、追加設問、未登録、プロフィール編集・画像即時保存と文面保存の分離、登録履歴、QR発行／更新／拡大|`profiles.js`, `completion.js`, `profile-history.js`, `ux-complete.js`|
|受付|QR発行・再発行・読取、読取と受付の区別、手動受付、本人確認チェック、受付メモ、完了／取消、履歴、無効・別イベントのQR|`event-operations.js`, `checkin-reception.js`|
|通知・受信箱|端末許可、非対応・拒否、購読・解除、テスト、イベントルール追加／編集／削除・有効化、対象・即時／日時／相対、未読／既読|`account-notifications.js`, `event-operations.js`, `invitation-approval.js`|
|招待|本人リクエスト、許可／拒否、期限・人数・方式、直接発行、リンク一覧、即時失効、理由・操作者の記録|`invitation-approval.js`, `invitation-administration.js`|
|サービス|権限変更（接続済み。WP22 PR②）、特権保護、認証リセット、イベント管理者、パートプリセット（接続済み）、プロフィール設問（接続済み）、テーマ定義の編集・保存／取消（接続済み。WP22 PR⑥）|`management.js`, `account-management.js`, `definitions.js`, `preset-refinement.js`|

## 機能接続の実施順と旧機能の再利用境界

依存順に小さく実装する。各段階で、接続した操作だけを実機能として扱い、未接続操作の模擬成功を混ぜない。認証完了前に実DBの書込みAPIをUIから使わせない。

|順|対象|旧mainの再利用候補（`src/Sem.Web/` 配下）|着手／完了の境界|
|---|---|---|---|
|1|認証・データ基盤と読み取りセッション|`Data/ApplicationDbContext.cs`, `Data/ApplicationUser.cs`, `Runtime/DeploymentSettings.cs`, `Runtime/LiveAuthenticationSession.cs`, `Runtime/ApplicationLoginEndpoints.cs`|既存DB・Identity・鍵とマイグレーションの互換を隔離コピーで検査してから接続。CSRF・Origin・本文上限・レート制限・失効確認を保持。デモのロール選択を実認証に使わない|
|2|招待登録・アカウントの実接続|`Runtime/ApplicationJoinService.cs`, `ApplicationJoinEndpoints.cs`, `AccountPasskeyService.cs`, `AccountPasskeyEndpoints.cs`, `PasskeyAdditionService.cs`, `EmailChangeService.cs`, `PasskeyRecoveryService.cs`|上記基盤に加え短期・一回限り・用途限定の証明、メール、直近再認証が必要。ログインだけを移植して追加・復旧の保護を落とさない|
|3|イベント・プロフィールの読取り→限定した保存|`Runtime/SemEndpoints.cs`, `Runtime/Models.cs`, `Data/ApplicationDbContext.cs`|旧の大きなエンドポイントから契約・ドメイン処理を分離し、固定モックの描画へDTOを接続。版競合・保存と取消・画像即時保存の区別を守る|
|4|申込み・管理編集・当日進行・QR受付|`Runtime/SemEndpoints.cs`, `Runtime/Models.cs` と対応エンティティ|サーバー側の権限・フェーズ・上限・競合・部分成功・監査が必要。QR読取を受付完了と混同せず、旧実装と最新要件の差を先に照合する|
|5|通知・招待管理・受信箱|`Runtime/DeviceNotificationService.cs`, `NotificationService.cs`, `InvitationManagementService.cs`, `InboxService.cs` と各Endpoints|業務確定分だけを通知。閲覧権限と本人分離、失効購読、再試行、招待の人数・期限を再検証。実Push端末到達は別証拠|
|6|残機能とリリース境界|全接続結果と要件正本の照合|全UI接続後にまとめて必要な限定受入。既存端末のメール入力なしログインは後続要求として実装し、現在のデモで満たしたとしない|

旧DB・鍵はこの台帳作成では読み書きしない。旧 `ApplicationLoginEndpoints` は `UserManager`／`SignInManager` に加え `PasskeyAdditionService` のセッションclaimと `SemEndpoints.Secret()` に依存する。単独コピーで認証基盤が復旧したことにはならない。

## 高速な検証

```sh
# dotnet publish とローカル起動後。PlaywrightのあるNODE_PATHを指定する。
python3 scripts/ui-inventory-checks.py
node scripts/ui-inventory-browser.cjs
```

- 画面基準回帰は既存の同じブラウザーCI jobで実行する。別の長いfull suiteや追加承認待ちは作らない。
- 毎変更：変更領域の集中的なドメイン／API検証＋固定モック資産一致＋必要な画面回帰。境界：認証・権限・整合性・復元をリスクに応じて確認する。
- 未ログインと3ロールは毎回新規ブラウザーコンテキスト。基準値の自動再生成、実個人情報入力、外部送信、公開サイトへの検証書込みはしない。
- 72表示の一致・22タブの到達性は見た目の全ピクセル一致、全モーダル・全組合せ、実認証、DB永続化、全端末の証明ではない。

## 保存基盤の分離段階
[保存基盤の分離と検証](../storage/FOUNDATION.ja.md)として、旧モデル・migration・初期化を独立ライブラリへ移植した。これは上表の接続順1の準備部分で、公開ホストの参照・実セッション読取り・実認証はまだ接続していない。UI資産と画面基準は変更していない。

## 認証の製品接続段階

[実認証モードと配置・保全・固定ログインDOM](../auth/PRODUCT-CONNECTION.ja.md)を追加した。既定は引き続きdemoで、明示配置時だけ既存アカウントの標準パスキー認証・最小本人セッション・ログアウトを接続する。最終mockと4幅×明暗の寸法・字体・配色を比較する。新規登録／復旧、保存済みテーマ、イベント以降のDTO・保存はまだ後続であり、デモの模擬成功は混ぜない。実volumeの接続・公開実認証の有効化は別の配置工程である。

## イベント一覧の接続段階

[一覧接続の契約と境界](EVENT-LIST-CONNECTION.ja.md)を追加した。明示実認証モードの一覧だけを保存データへ接続し、公開・担当非公開・現ロール・有効期間を読取り時に再判定する。参照はDBを変更せず、本文や他人の割当等を返さない。採用mockの一覧・3指標・列ソートを実装し、未接続の詳細・作成・保存を成功表示しない。招待／メール／限定権限を安易に単独移植せず、既存認証で安全に参照できるこの範囲を先に接続した。既定公開配置はdemoのままで、全UI完成や実volume有効化ではない。

## イベント詳細の参照接続

[詳細接続の契約と限界](EVENT-DETAIL-CONNECTION.ja.md)。固定mockの概要・予定表・現在名簿・コメント表示へ最小DTOを接続した。画像にも毎回同じ認可を適用する。登録・編集・投稿等の操作は無効または未接続案内とし、模擬成功を返さない。上の一覧接続記録にある「未接続の詳細」はその段階の履歴であり、現在は読み取りだけ接続済み。実volume有効化や全UI完成を意味しない。

## プロフィールの参照接続

[プロフィール接続の範囲と公開境界](PROFILE-READ-CONNECTION.ja.md)。固定mockの本人／メンバー／コンパクト表示と、閲覧権内の現在登録へ最小DTOを接続した。画像にも現認証・対象有効性を再確認する。この参照接続の時点では編集・画像更新・QR・未ログイン共有は未接続だった（編集・画像は下のWP06、プロフィールQRと未ログイン閲覧はWP07 PR②で接続済み）。通常の個別承認依頼は作らない。既定公開配置はdemo、実volume未接触。

## イベント概要の管理者入力UI

[概要編集の読取・入力・取消契約](EVENT-OVERVIEW-INPUT.ja.md)。採用した編集mode入口とhero内の概要フォームを接続する。現在管理者だけへ保存済み原文と形式・イベント層の配色を渡し、公開HTMLを原文へ逆変換しない。8行の最終レイアウト・入力・取消を扱う（保存はWP09 PR②で接続：[EVENT-OVERVIEW-SAVE-CONNECTION](EVENT-OVERVIEW-SAVE-CONNECTION.ja.md)）。画像操作・入力中のHTML／配色プレビュー・他の管理機能は未接続と明示する。

## 本人アカウント入力の接続追補

[メール入力・追加入口・削除確認](ACCOUNT-INPUT-CONNECTION.ja.md)を採用UIへ接続する。入力と確認だけを扱い、実再認証・メール確認・保存の完了を偽装しない。デモの段階送りは移植せず、追加フローは未確認の最初の段階だけを表示する。

## 本人アカウント参照の接続段階

[アカウント参照契約](ACCOUNT-READ-CONNECTION.ja.md)として、採用account hub・旧キー入口・メール変更入口を独立アダプターへ接続する。本人の保存済みメールと標準Identityパスキーの名前・登録日時だけを返し、Credential ID・公開鍵・署名回数等は返さない。当初（この契約の時点）は変更・キー追加／削除・メール送信は未接続で、画面だけで完了した表示へ進ませなかった。**現在の接続状況（パスキー追加・削除・メール変更は接続済み、復旧は未接続）は後続の各節を参照。**

## 公開回答集計の参照接続

[集計接続の公開境界と操作](PUBLIC-ANSWER-CONNECTION.ja.md)。イベント詳細の同一認可snapshotからYES／NOの割合帯・公開自由記述の人数棒・本文非公開の回答者数を接続する。固定mock最終グラフを保持し、要件U07の表確認は補助開閉で提供する。ホバー／実touch／キーボード・内部プロフィール遷移・外側閉鎖を扱い、公開解除・失効・失敗で古い表示を消す。設問編集・回答保存・保存直後更新は後続であり、参照接続だけで完了扱いにしない。

## 保存済み配色の参照適用

[配色の読取・初回適用契約](APPEARANCE-READ-CONNECTION.ja.md)。個人→対象イベント→サイト→既定の色とモードを独立に解決し、現在本人／対象へ束縛した最小DTOを固定mockの最終色計算へ接続する。初回の通常画面移動・端末モード変更を扱い、遅延・失効・不正色・取得失敗では前の私的適用を消す。選択／保存／プレビュー／取消／カタログ編集はこの参照接続だけで完了扱いにしない。

## 個人表示設定の選択・プレビュー・取消

[個人表示設定UIの段階契約](PERSONAL-DISPLAY-EDITOR.ja.md)。補助メニューから採用モーダルを開き、認可済みの現在選択・10テーマ／カスタム候補・独立した継承を参照する。選択は即時プレビュー、閉じる／Escape／背景／キャンセルは確定色へ復帰。**個人の配色の適用保存・取消復帰はWP08-Aで接続した**（[保存の接続](APPEARANCE-SAVE-CONNECTION.ja.md)。編集用読取の`version`から`POST /api/ui/appearance/personal`へ送る）。サイト・イベントの配色とカタログの編集は未接続。固定資産は不変で、デモのlocalStorage保存・成功表示は製品へ移さない。

## 本人メッセージの参照接続

[本人メッセージ参照の契約](MESSAGE-READ-CONNECTION.ja.md)。常設未読入口・採用ボックス・本人限定の本文モーダルへ保存済みMessageを接続する。一覧と未読数に本文を含めず、本人・失効を各入口で再確認。100件単位で古い記録へ到達し、不明な時刻／遷移先を推測しない。本人の既読保存はWP08-Bで接続した（[既読保存の接続](MESSAGE-READ-SAVE-CONNECTION.ja.md)。本文を表示できた後に `POST /api/ui/messages/{id}/read`）。一覧・未読数・本文の取得自体は状態を変えない。送信・一括既読・実Pushは未接続。

## 全体管理者によるイベント作成（WP09 PR①）

[イベント作成の接続](EVENT-CREATE-CONNECTION.ja.md)。一覧の「＋ 新規イベント作成」（全体管理者だけ）と採用mockの作成モーダルを、`GET /api/ui/event-creation/editor`・`POST /api/ui/events` へ接続する。権限は毎回DBの `IsAdmin` で確認し、イベントIDはサーバーが生成する。1コミットで `SessionEvents`・`Phases`（非表示／閲覧）・`EventPartDefinitions`・`Audits` を作り、冪等性は `Audits.Id`（migrationなし）で担保する。採用mockの作成モーダルに場所の入力欄が無いため場所は空で作成する。**概要の保存はPR②で接続した（下記）。担当管理者の割当（WP14）・ヘッダー画像（保留）は未接続のまま。** 検査は `tests/Sem.EventAdmin.Checks`・`scripts/event-admin-browser.cjs`（`SEM_FOCUSED_EVENT_ADMIN=1`）。

## 担当管理者によるイベント概要の保存と版競合（WP09 PR②）

[概要保存の接続](EVENT-OVERVIEW-SAVE-CONNECTION.ja.md)。既存の概要編集モーダルの「下書きに反映」（メモリ上の下書き）と編集barの「変更を保存」を、`POST /api/ui/events/{id}/overview` へ接続する。担当管理者（`EventAdmins`）または全体管理者だけが毎回DB確認で保存でき、非担当・不明は同じ404。概要（`SessionEvents`）と配色（`EventThemePreferences`）を両方の版（編集用読取DTOへ追加した `version`・`themeVersion`）で照合して一括保存し、競合は409（下書きを保ったまま開き直して確認）、同じ内容の再送は200。`Audits` に `EventOverviewSaved`（`Detail` には変更された項目名だけを書き、概要本文・URLなどの値は書かない。タイトルだけ旧→新を各40字。概要・担当管理者は `Detail` 記録済みで、タイムテーブル・設問・登録解除などは後続）。migrationなし。**ヘッダー画像（保留）・参加登録・担当管理者の保存は未接続のまま（設問はWP13 PR②で接続済み。フェーズはWP10 PR②、タイムテーブルはWP12 PR③で同じ編集barへ接続した）。** 検査は `tests/Sem.EventAdmin.Checks`（`OverviewChecks.cs`）・`scripts/event-admin-browser.cjs`（`SEM_FOCUSED_EVENT_ADMIN=1`）。

## イベントのヘッダー画像の保存・削除（保留の再開）

[ヘッダー画像の接続](EVENT-HEADER-IMAGE-CONNECTION.ja.md)。概要編集モーダルの画像欄を、`PUT／DELETE /api/ui/events/{id}/header`（入力10MiB・長辺1600px以下・1MiB以下のPNGへ縮小・メタデータ除去・権限優先・監査）へ接続する。選ぶ・削除するは下書きで、編集モードの「変更を保存」で確定する（概要とは別の通信）。新しいmigrationは無い。実機・実写真・人の受入は未確認。

## 担当管理者によるフェーズ管理（WP10 PR①：サーバーAPI、PR②：UI接続）

[フェーズ管理の接続](EVENT-PHASE-CONNECTION.ja.md)。`GET /api/ui/events/{id}/phases/editor`・`POST /api/ui/events/{id}/phases` を、既存の `MapSemEventOverview` の登録（実認証モードだけ）へ追加した。担当管理者（`EventAdmins`）または全体管理者だけが毎回DB確認で使え、非担当・不明は同じ404。手動切替・自動判定へ戻す・カスタムの作成／編集／論理削除を、フェーズ専用の内容版（`phaseVersion`。`SessionEvent.RowVersion` は動かさない）で照合して一括保存し、有効行は常に1つ、有効中の行の削除は409。判定は既存の `EventListReader.Effective` を再利用し、境界（有効化＝有効・無効化＝無効・開始＝閲覧）を合成検査で確認した。冪等性は `Audits.Id`（migrationなし）。**フェーズ変更は `Audits.Detail` へ変更内容を記録済み（N04の第2段階。サーバー組立の短い要約）。概要保存（変更項目名のみ）と担当管理者の追加・解除（表示名と追加／解除）は第3段階で記録済み。タイムテーブル・設問・登録解除などは後続でN04全体は未完成。****WP10 PR②で、採用mockのフェーズ設定区画（有効ラジオ・カスタム作成／編集モーダル）を編集modeへ接続した**（`ProductUI/event-view.js`。操作はすべてメモリ上の下書きで、編集barの「変更を保存」が概要→フェーズの順に最大2回送る。「日時で再評価」はデモ時計なので「自動判定に戻す」へ置き換え、片方だけ成功したときは「概要は保存済み／フェーズは未保存」と明示する。詳細は [フェーズ管理の接続](EVENT-PHASE-CONNECTION.ja.md) の「UI接続（WP10 PR②）」）。**並べ替え（mockに無い）・通知予約との連動は未接続。** 検査は `scripts/event-admin-browser.cjs`（`SEM_FOCUSED_EVENT_ADMIN=1`）。

## 全体管理者によるパートのプリセット管理（WP11 PR①：サーバーAPI）

[プリセット管理の接続](PART-PRESET-CONNECTION.ja.md)。`POST /api/ui/part-presets`（追加・改名・分類変更・論理削除・並び替えの一括保存）を、既存の `MapSemEventCreation` の登録（実認証モードだけ）へ追加した。読取は既存の `GET /api/ui/event-creation/editor` を再利用する。全体管理者だけが毎回DB確認で使え、版は `PartPresetState.RowVersion`（変更があった時だけ+1）、名前の入替えは一時名を経由して部分一意索引を破らない。イベント内の定義（`EventPartDefinitions`）・曲・枠・イベント本体には書かず、作成後の定義を書き換えるAPIは作らない（最終mockに画面が無い）。冪等性は `Audits.Id`（migrationなし）。**UI接続（サービス管理のプリセット編集画面）はPR②、曲のパートON/OFFはWP12、兼務判定はWP15で、未接続のまま。** 検査は `tests/Sem.EventAdmin.Checks`（`PresetChecks.cs`）。

**WP11 PR②でUIへ接続した**（[UI接続](PART-PRESET-CONNECTION.ja.md#ui接続wp11-pr2)）。`#/admin/users` の全体管理者だけに「演奏パートのプリセット」区画と「✎ サービス設定を編集」を出し、追加・改名・分類変更・削除・並び替えをメモリ上の下書きにして、「変更を保存」で全件置換の1要求として確定する。編集中は自動再取得を止め、プリセット以外（アカウント表・招待台帳）は無効にして未接続と明示する。プロフィール設問・テーマ・サイト名の編集は未接続のまま。検査は `SEM_FOCUSED_EVENT_ADMIN=1` の既存step（`scripts/event-admin-browser.cjs`）に統合した。

イベントプリセットのうちフェーズ・タイムテーブル・イベント設問は [イベントプリセットの接続](EVENT-PRESET-CONNECTION.ja.md)（管理者の初期値を新規作成時にコピー。作成済みのイベントは変えない）。

## 担当管理者によるタイムテーブル編集（WP12 PR①：サーバーAPI）

[タイムテーブル編集の接続](EVENT-TIMETABLE-CONNECTION.ja.md)。`GET /api/ui/events/{id}/timetable/editor`・`POST /api/ui/events/{id}/timetable` を、既存の `MapSemEventOverview` の登録（実認証モードだけ）へ追加した。担当管理者（`EventAdmins`）または全体管理者だけが毎回DB確認で使え、非担当・不明は同じ404。曲行・進行行の追加／編集／削除／並べ替え、曲ごとのパートON/OFF、基本設定（終了予定・既定の準備時間・時刻／所要時間の表示・分への繰り上げ・既定の曲アイコン）を、全件置換の1要求（`operationId`・`timetableVersion` の版照合）で原子的に確定する。連鎖計算は既存の `TimetableCalculator.Calculate` をそのまま使い、保存するのは入力値だけ（準備nullは既定を継承、0は準備なし）。**PR①は ProductUI・固定mock171資産・保存モデル（migration）を変更していない。PR③でUI接続した**：編集modeにフェーズ設定の次のタイムテーブル編集区画（曲・進行行の追加／編集／削除・パートON/OFF・ドラッグと↑↓の並べ替え・基本設定モーダル。開場行は読取専用。インポート・登録／解除・実績／見積／短縮は未接続）を出し、編集barの「変更を保存」で概要→フェーズ→タイムテーブルの順に別の要求で確定する（開始日時と終了予定の前後関係による例外だけタイムテーブルが先）。下書きの時刻表示はJS移植版（表示専用）で、保存済みの表示と保存後はサーバー計算済みの行。途中失敗は保存済み／未保存を明示し、409は最新を取得して下書きを重ねる、結果不明は同じ `operationId` で再送して確認する。編集中は自動再取得を止める。検査は `scripts/event-timetable-browser.cjs`（`SEM_FOCUSED_EVENT_TIMETABLE=1`。CIは `acceptance-browser-events` の専用step）。詳細・仮判断は [タイムテーブル編集のUI接続](EVENT-TIMETABLE-CONNECTION.ja.md)。

## 担当管理者によるイベント設問の管理（WP13 PR①：サーバーAPI／PR②：UI接続）

[イベント設問管理の接続](EVENT-QUESTION-CONNECTION.ja.md)。`GET /api/ui/events/{id}/questions/editor`・`POST /api/ui/events/{id}/questions` を、既存の `MapSemEventOverview` の登録（実認証モードだけ）へ追加した。担当管理者（`EventAdmins`）または全体管理者だけが毎回DB確認で使え、非担当・不明は同じ404。設問の追加・改名・必須・使用停止・集計の公開・本文の公開・並び替え・論理削除を、全件置換の1要求（`operationId`・`questionVersion` の版照合）で原子的に確定する。**回答の値は返さず、回答のある設問の削除は409 `questionAnswered`、停止・改名・公開設定の変更では回答に一切書かない**（停止すると既存の公開集計から隠れる）。削除は `deleted` に明示し、新規の設問は集計も本文も非公開で始める。**PR①は ProductUI・固定mock171資産・保存モデル（migration）を変更していない。**

**WP13 PR②でUIへ接続した**（[UI接続](EVENT-QUESTION-CONNECTION.ja.md)）。担当管理者または全体管理者の編集modeに、採用mockの最終DOMの「イベント設問」区画（追加・編集モーダル・使用停止／再開・↑↓・削除・回答一覧の枠）を出し、操作はすべてメモリ上の下書きにして、編集barの「変更を保存」で概要→フェーズ→タイムテーブル→設問の順（設問は常に最後）に別の要求で確定する。回答形式は作成後に変更できず、回答がある設問は削除できない（使用停止を使う）。**回答の入力（WP17。参加者側は別PRで接続済み）・プロフィール設問は未接続**（回答一覧〔管理者のみ〕は後続PRで接続した。下の「イベント設問の回答一覧」）（担当管理者の割当はWP14 PR②で接続）。

## 担当管理者によるイベントの担当管理者の割当（WP14 PR①：サーバーAPI／PR②：UI接続）

[担当管理者の割当の接続](EVENT-ADMIN-ASSIGN-CONNECTION.ja.md)。`GET /api/ui/events/{id}/admins/editor`・`POST /api/ui/events/{id}/admins`（全件置換）・`POST /api/ui/events/{id}/admins/candidates`（候補検索）を、既存の `MapSemEventOverview` の登録（実認証モードだけ）へ追加した。担当管理者または全体管理者だけが毎回DB確認で使え、非担当・不明は同じ404。追加できるのは有効かつメール確認済みの利用者だけで、自己解除・0人を許可する（全体管理者は常に管理できる）。**メールアドレスは応答にも監査にも出さない**（候補は `userId` と表示名だけ。メールは正規化後の完全一致でのみ検索）。監査は `EventAdminGranted`／`EventAdminRevoked`（EntityId＝`<イベントID>/<利用者ID>`）。PR①はProductUI・固定mock・保存モデルを変更していない。

**WP14 PR②でUIへ接続した**（[UI接続](EVENT-ADMIN-ASSIGN-CONNECTION.ja.md#UI接続wp14-pr②)）。編集modeに、採用mockの最終DOMの「イベント限定管理者設定」区画（検索欄・追加・解除）を、イベント設問の次（監査ログの前）に出す。追加・解除はメモリ上の下書きで、編集barの「変更を保存」で概要→フェーズ→タイムテーブル→設問→担当管理者の順（担当管理者は常に最後。自己解除で権限を失う前に他を保存する）に別の要求で確定する。候補は表示名だけを出し（メールは出さない）、自分の解除は確認を取る。自己解除の保存後は編集modeを閉じ、閲覧表示へ戻して理由を示す。**監査ログの閲覧（PR③）・要件N04（変更前後の内容の記録。別承認）は未接続。** 担当管理者の追加・解除は `Audits.Detail` に「追加：表示名」「解除：表示名」（自己解除は「（自己解除）」付き。メール・内部IDは書かない）を記録済み（N04第3段階。概要・担当管理者は記録済みで、タイムテーブル・設問・登録解除などは後続）。

## 担当管理者によるイベント監査ログの閲覧（WP14 PR③：サーバーAPI＋UI接続）

[イベント監査ログ閲覧の接続](EVENT-AUDIT-CONNECTION.ja.md)。`GET /api/ui/events/{id}/audit`（読取専用）を、既存の `MapSemEventOverview` の登録（実認証モードだけ。demoには存在しない）へ追加した。担当管理者または全体管理者だけが毎回DB確認で使え、非担当・不明は同じ404。当該イベントの `Audits` 行（イベント・担当管理者・フェーズ・タイムパート・曲・設問）を新しい順に最大100件、日時・操作者の現在の表示名・種別と現在の名称・操作名だけで返す（メール・内部IDは返さない。変更内容は `detail`（nullable）で返す。**N04：イベント管理操作の変更内容の記録は第5段階で完了、認証系は秘密保護のため `Detail` を書かない**：列 `Audits.Detail`（migration `AddAuditDetail`）と読取・表示に加え、フェーズ・概要・担当管理者・タイムテーブル〔インポート含む〕・設問・登録解除／観覧申込み削除・コメント削除・プリセット・プロフィール設問・イベント作成・システムテーマの行に `Detail` を記録済み。認証・招待・パスキー・復旧・権限、サイト設定・通知・Push・受付・進行・利用者本人の操作は意図的に `detail=null`。人の受入・実機は未実施）。編集modeの末尾（イベント限定管理者設定の次）に、採用mockの「監査ログ」区画（`.audit-scroll`／`.audit-table`）を出し、取得失敗は区画だけの失敗表示と再試行にして、編集中の下書きには触れない。検査は `tests/Sem.EventAdmin.Checks/AuditChecks.cs` と `scripts/event-admin-browser.cjs`（`SEM_FOCUSED_EVENT_ADMIN`）の既存stepへの追加。 N04の第4段階として、タイムテーブル保存・設問保存・管理者による登録解除／観覧申込み削除、第5段階として、インポート・コメント削除・プリセット・プロフィール設問・イベント作成・システムテーマの保存はDetail記録済み（仕様と「書かない操作」の理由は [イベント監査ログ閲覧の接続](EVENT-AUDIT-CONNECTION.ja.md)）。

## イベント設問の回答一覧（管理者のみ）

[回答一覧の接続](EVENT-ANSWER-LIST-CONNECTION.ja.md)。`GET /api/ui/events/{id}/questions/answers` を、既存の `MapSemEventOverview` の登録（実認証モードだけ。demoには存在しない）へ追加し、編集modeの「イベント設問」区画の「回答一覧（管理者のみ）」へ手動の「最新を取得」で表示する。**利用者の決定により、担当管理者（`EventAdmins`）と全体管理者には回答者の現在の表示名と回答内容を見せる**（メール・内部ID・認証情報は返さない）。**閲覧は `Audits` に `EventAnswersViewed`（件数だけの固定要約）として残し、同じ管理者・同じイベントの10分以内の再取得では増やさない**。新規migrationなし・`wwwroot`の171資産・新規JSファイルなし。**実機・人の受入・実volume・公開環境は未実施**で、全UIの完成を意味しない。

## 本人による演奏登録（WP15 PR①：サーバーAPI）

[演奏登録の接続](EVENT-ENTRY-CONNECTION.ja.md)。`POST /api/ui/events/{id}/registration`（空き枠の一括登録）を、既存の `MapSemEventDetail` の登録（実認証モードだけ。demoには存在しない）へ追加した。通常セッションの本人だけが毎回DB確認で使え、不明・Hidden非管理者は同じ404。曲数超過・兼務違反・人数上限は全件拒否、他者が先に確保した枠などは項目別の部分成功で、先着はBEGIN IMMEDIATE＋`AssignedUserId IS NULL` の条件付き更新で保証する。操作番号による冪等再送、観覧→演奏の切替、監査（内容なし）を持つ。詳細の読取DTOへ `phaseId`・`selfState` を追加した。**WP15 PR②で、同じ要求の任意項目 `answers`・`comment` を登録と同じトランザクションで保存するようにした**（登録が1件以上成功したときだけ・全件拒否／成功0件では書かない・`RequestHash` に内容を含めて冪等・別内容は409・未知の設問IDは400・コメント期限後は409 `commentClosed`・監査は種類だけ・本文上限は320KiB。新migrationなし。mockのコメント黙殺とは異なり3文字未満は400）。**未接続**：回答だけ・コメントだけの更新・観覧・管理者の代理登録／解除（WP16）・UI（PR③）。本人の自己解除APIは作らない。mockの `register()`（曲数上限を枠別の部分成功にする）との差は接続書に記す。

登録者向けの設問読取（WP15 PR③a）：詳細の読取DTOの末尾へ `entryQuestions`（有効な設問）と `ownAnswers`（本人の保存済み回答だけ）を追加した。PR③bの製品UIが使う。

**WP15 PR③bでUIへ接続した**（[UI接続](EVENT-ENTRY-CONNECTION.ja.md#ui接続wp15-pr③b)）。イベント詳細の「YOUR ENTRY」で、空き枠の選択・設問回答（必須はUIで先にブロック）・コメント同時投稿（3文字以上だけ送る）を `POST /api/ui/events/{id}/registration` へ接続し、行別結果（登録完了／先着負け）・各409・結果不明の再送（同じ operationId）を表示する。状態はメモリだけで、入力中・送信中は定期再取得を止める。登録の解除・回答のみの更新・コメントのみの投稿・管理者による代理登録は未接続（観覧のみの申込みはWP16 PR②で接続）。集中検査は `SEM_FOCUSED_EVENT_ENTRY`（`acceptance-browser-events`）。

## 全体管理者によるプロフィール設問の管理（WP13 PR③：サーバーAPI／PR④：UI接続）

[プロフィール設問管理の接続](PROFILE-QUESTION-CONNECTION.ja.md)。`GET /api/ui/profile-questions/editor`・`POST /api/ui/profile-questions` を、既存の `MapSemEventCreation` の登録（実認証モードだけ）へ追加した。全体管理者だけが毎回DB確認で使え、一般利用者・担当管理者は403。追加・改名・使用停止／再開・並び替え・削除を全件置換の1要求（`operationId`・内容版 `profileQuestionVersion`）で確定する。**回答の値は返さず、回答がある設問の削除は409 `questionAnswered`、回答が無い設問だけ物理削除（`DeletedAt` が無いため）。停止・改名・並べ替えでは `ProfileAnswers` に一切書かず**、停止すると既存の本人の保存（`skippedQuestions`）・公開側から隠れて再開で戻る。「必須」は列が無いため未実装（新migrationが必要）。冪等性は `Audits.Id`（migrationなし）。検査は `tests/Sem.EventAdmin.Checks`（`ProfileQuestionChecks.cs`）。PR③は ProductUI・固定mock171資産・保存モデルを変更していない。

**WP13 PR④でUIへ接続した**（[UI接続](PROFILE-QUESTION-CONNECTION.ja.md#ui接続wp13-pr④)）。`#/admin/users` の全体管理者だけに、プリセット区画の次・招待台帳の前へ「プロフィールの追加設問」区画を出し、既存の「サービス設定を編集」の1つの編集モードで、プリセットと設問をメモリ上の下書きにする。追加（形式を選択。既存の形式は変更不可）・改名・使用停止／再開・並び替え（↑↓・ドラッグ）・削除を扱い、**回答がある設問（`hasAnswers`）は削除を無効にして使用停止を案内し、サーバーの409 `questionAnswered` も固定文言で示す**。「変更を保存」はプリセット→設問の順に別の要求で確定し、一部成功は保存済み／未保存を明示する。409は下書きを保って「最新を読み込む」で重ね、結果不明は同じ `operationId` で確認する（自動再送なし）。使用停止は本人のプロフィール画面から隠れ、再開で回答ごと戻る。**「必須」は保存先が無いので作らない。** 読取失敗は区画だけの失敗表示。検査は `scripts/event-admin-browser.cjs`（既存のstepに統合）。新しいJS・workflow・ジョブは作っていない。

## 管理者による演奏枠の解除・観覧申込みの削除（WP16 PR③：サーバーAPI）

[解除の接続](EVENT-RELEASE-CONNECTION.ja.md)。`POST /api/ui/events/{id}/releases`（理由つきの演奏枠の解除・観覧申込みの削除を複数まとめて）を、既存の `MapSemEventOverview` の登録（実認証モードだけ。demoには存在しない）へ追加した。全体管理者または担当管理者だけが毎回DBで確認され、非担当・不明は同じ404（入力検査より先）。枠は `AssignedUserId == 画面の登録者` の条件付き更新（行数確認）で、登録者が画面と違う枠が1つでもあれば全件拒否の409 `assignmentChanged`。冪等（`rel:` の操作記録）・原子的で、監査に理由・名前を書かない。詳細の読取DTOの末尾へ管理者だけの `managedSpectators` を追加した。新migrationなし。`slots` は `{枠ID: 登録者ID}` の対象表。

**WP16 PR④でUIへ接続した**（[UI接続](EVENT-SPECTATOR-RELEASE-CONNECTION.ja.md#ui接続wp16-pr④管理者による登録の解除)）。編集モードで、登録済みの枠（`button.cell.occupied[data-slot]`）を選び「選択した N 枠を登録解除」→理由モーダル→下書きへ。観覧区画（`section.panel.spectator-management`）の「申込みを削除」も同じ理由モーダルで下書きへ。「変更を保存」の連鎖は 概要→フェーズ→タイムテーブル→設問→登録の解除→担当管理者。一部だけ保存できたときは明示し、結果不明は同じ operationId・同じ内容で再送する。409 `assignmentChanged` は何も解除せず、再取得して該当の下書きを外し理由を示す。権限のない人にはUIを出さない。管理者による代理登録・登録者がいる曲の理由付き削除・通知・設問回答だけの更新・コメントのみの投稿は未接続。

**登録者がいる曲の理由付き削除（WP16。タイムテーブル編集の接続）**：編集モードの行モーダルで、登録者がいる曲の削除に採用mockの `reasonModal` と同じ理由入力を出し、保存は既存の `POST /api/ui/events/{id}/timetable` へ省略可能な `releases`（曲の行ID→`{reason, slots:{枠ID:登録者ID}}`）を載せる。サーバーは同一トランザクションで 当該曲の全パート枠を解除（解除の書込み部 `EventReleaseService.ApplyAsync` を共有。操作記録・解除メール・監査）→曲を論理削除し、登録者が画面と違えば全件拒否（409 `assignmentChanged`）、`releases` が無ければ従来どおり409 `registered-song`。新API・migrationなし。[仕様](EVENT-TIMETABLE-CONNECTION.ja.md#登録者がいる曲の理由付き削除)。ローカルはC#検査（`Sem.EventAdmin.Checks`・`Sem.EventEntry.Checks`）と静的検査まで実施。ブラウザー検査（`event-release-browser.cjs` 5b）はCIで確認。

## 本人プロフィール編集の入力UI

[プロフィール編集UIの契約と保存境界](PROFILE-EDITOR-CONNECTION.ja.md)。本人用画面から現在値を再取得して採用モーダルの基本項目・SNS・設問・絵文字プレビューへ接続する。入力段階は未送信入力と取消だけを扱った。**WP06 PR③で、文面の保存・画像の即時保存／削除をPR①②のAPIへ接続した**（[プロフィール編集モーダルの保存・画像](PROFILE-SAVE-CONNECTION.ja.md)。編集用取得 `GET /api/ui/profile/editor` から版を得て、`POST /api/ui/profile/text`・`POST`／`DELETE /api/ui/profile/image` へ送る）。画像は選択・削除の時点で即時保存し、文面の保存／取消とは独立。**プロフィールQRの発行・再発行と、QRから開く未ログイン閲覧は WP07 PR②で接続した**（[プロフィールQR接続](PROFILE-QR-CONNECTION.ja.md)。`GET`／`POST /api/ui/profile/qr`、`POST /api/ui/profile-qr/resolve`、`#/profile-qr`）。未接続として残るQRは受付QR（WP19）だけ。他人の編集・模擬保存・localStorage共有データは追加しない。

## 招待管理の本人参照と入力

[招待参照・入力の段階契約](INVITATION-READ-EDITOR.ja.md)。採用した本人向け2区画へ保存済み依頼と発行記録を最小DTOで接続し、本人を再照合した中央リクエスト入力と取消を実装する。秘密コードの復号・登録用URL表示、リクエスト送信と通知、管理者の判断・直接発行・全体台帳・失効は未接続のまま。全体管理者についても本人の参照だけで管理UI全体の完成とはしない。

## 通知管理の現在ブラウザー・本人設定参照

[通知管理参照の契約と未接続範囲](NOTIFICATION-READ-CONNECTION.ja.md)。採用した通知許可と通知事項の2区画に、実際のブラウザー許可表示と本人の閲覧可能イベント別開始通知を接続する。許可済みと購読・本人紐付け済みを混同せず、サーバーの参照は秘密の購読情報を読まない（このブラウザーの購読の読取・有効化・解除は[WP24 PR④](PUSH-DEVICE-CONNECTION.ja.md#push許可uiservice-workerログインログアウト連携wp24-pr④)）。保存ON/OFFと未設定、予定と実開始を区別する。本人設定保存・管理者編集・実配信は後続で、全UI完成とはしない。旧通知URLも同じ入口へ接続する。

## 招待登録の接続

[招待登録の接続範囲と検証](REGISTRATION-CONNECTION.ja.md)。固定mockの `#/register?invite=…` と `#/account/enrollment` のDOMへ、招待登録API（[JOIN](../auth/JOIN.ja.md)）を接続した。招待・表示名・読み・メールの送信、メール内リンクからのボタン操作による確認、パスキー登録（`navigator.credentials.create`）、通常セッションへの移行までを製品の動作として扱う。メール送信は設定された配置だけで動作する。**全UIの完成、実SMTPからの到達、実機のパスキー、人の受入を意味しない。** 復旧は未接続のまま（パスキー追加・削除・メール変更は下の節）。

## パスキー追加・削除の接続

[パスキー追加・削除の接続範囲と検証](ACCOUNT-PASSKEY-CONNECTION.ja.md)。固定mockの既存DOM（追加3段階・削除確認）へ、アカウントのパスキーAPI（[ACCOUNT-PASSKEYS](../auth/ACCOUNT-PASSKEYS.ja.md)）を接続した。既存パスキーでの再認証、メール確認（リンクを開いただけでは確認せずボタン操作で確認）、名前付きの作成、本人の任意の鍵での削除、最後の1本の削除拒否を製品の動作として扱う。メール送信が使える配置だけで追加できる。追加・削除の通知メールの到達は画面で保証しない。**復旧は未接続のまま（メール変更は下の節）。全UIの完成、実SMTPからの到達、実機のパスキー、人の受入を意味しない。**

## メールアドレス変更の接続

[メールアドレス変更の接続範囲と検証](ACCOUNT-EMAIL-CONNECTION.ja.md)（WP04 PR②）。固定mockの `#/account/email`（入力→再認証ダイアログ→新アドレス確認）の既存DOMへ、メール変更API（[EMAIL-CHANGE](../auth/EMAIL-CHANGE.ja.md)）を接続した。新アドレス入力、既存パスキーでの再認証、新アドレスへの確認メール依頼、再送、取消、メールのリンクからのボタン操作による確定（リンクを開いただけでは確定しない）、確定後の全セッション失効と新アドレスでのログイン案内を製品の動作として扱う。メール送信が使える配置だけで変更できる。確認・通知メールの到達は画面で保証しない。**復旧は未接続のまま。全UIの完成、実SMTPからの到達、実機のパスキー、人の受入を意味しない。**

## 本人側の復旧の接続

[本人側の復旧画面の接続範囲と検証](ACCOUNT-RECOVERY-CONNECTION.ja.md)（WP05 PR④a）。固定mockの `#/account/recovery`（管理者承認済み→保存済みメール確認→新しいパスキー登録）の既存DOMへ、本人側の完了API（[PASSKEY-RECOVERY](../auth/PASSKEY-RECOVERY.ja.md)）を接続した。リンクを開いただけでは消費せずボタン操作で確認、新しいパスキーの作成（`navigator.credentials.create`）、完了後は通常のログイン画面へ戻して新しいパスキーでログインしてもらうまでを製品の動作として扱う。管理者起点・ホスト運用者起点のどちらのリンクも同じ画面で完了する。メール送信が使える配置だけで動作する。**管理者が復旧を開始する画面（PR④b）と特権初期設定の画面（PR④c）は未接続のまま。** 仮想認証器でIdentityの実暗号検証と復旧後の実ログインを確認したが、**実SMTPからの到達、実機のパスキー、運用者コマンド経由の準備、人の受入は未確認で、全UIの完成を意味しない。**

## サービス管理のアカウント表と復旧の開始の接続

[アカウント表と復旧の開始の接続範囲と検証](ADMIN-USERS-CONNECTION.ja.md)（WP05 PR④b）。固定mockの `#/admin/users`「ユーザーアカウント」表（表示名・権限タグ・最終ログイン）と閲覧モーダル（プロフィール（閲覧専用）／権限／認証のリセット）の既存DOMへ、全体管理者だけが読める読み取り投影 `/api/ui/admin/users`（最小項目。メール・鍵情報・トークンを返さず、最終ログインは記録列が無いため常に「不明」）と、管理者が復旧を始める復旧API（[PASSKEY-RECOVERY](../auth/PASSKEY-RECOVERY.ja.md)：`begin`→管理者の再認証→`start`、状態表示・再送・取消）を接続した。復旧は下書き・保存／取消に触れない即時操作。プロフィール編集・権限変更・アカウント削除・サービス設定は**未接続（無効と明示）**で、特権アカウントの復旧は運用者の手順のまま。仮想認証器で管理者の再認証と、本人側画面（④a）での完了・新しいパスキーでのログインまで確認したが、**実SMTPからの到達、実機のパスキー、人の受入は未確認で、全UIの完成を意味しない。**

## 特権初期設定の確認リンク画面の接続

[特権初期設定の確認リンク画面の接続範囲と検証](PRIVILEGED-SETUP-CONNECTION.ja.md)（WP05 PR④c）。固定mockに専用画面が無いため、認証復旧・招待登録と同じ既存DOMだけで `#/account/setup?token=…`（運用者が発行した確認リンク）を構成し、`/api/setup/*`（確認→メール確認済み→最初のパスキー登録。完了ではログインCookieなし→新しいパスキーで通常ログイン）へ接続した。**初期設定の開始（特権アカウントの作成・リンクの発行）は画面になく、サーバーの運用者コマンドだけ。** 仮想認証器で実際のattestation検証と、設定後の実ログイン・全体管理者としての `#/admin/users` まで確認したが、**運用者コマンド本体のブラウザーからの実行（検査は内部の `PrivilegedSetupOperator` を直接呼ぶ）、実SMTPからの到達、実機のパスキー、人の受入は未確認で、全UIの完成を意味しない。**

## 観覧申込みのサーバーAPI（WP16 PR①）

[観覧申込みと管理者による解除](EVENT-SPECTATOR-RELEASE-CONNECTION.ja.md)。`POST /api/ui/events/{id}/spectator`（カスタムフェーズ中の観覧申込み。`MaxPicks=0` でも可）を、既存の `MapSemEventEntry` へ追加した（実認証モードだけ）。回答・コメントの検査と保存は演奏登録と共通の処理で、`RegistrationOperations`（`Kind='Spectate'`）で冪等、人数上限は演奏＋観覧のユニーク人数。演奏者は409 `performer`、申込み済みは409 `already`。新migrationなし。**管理者による解除（PR③④）は未接続。** 検査は `tests/Sem.EventEntry.Checks`（`SpectatorChecks.cs`）。

**WP16 PR②でUIへ接続した**（[UI接続](EVENT-SPECTATOR-RELEASE-CONNECTION.ja.md#ui接続wp16-pr②観覧のみの申込み)）。イベント詳細の「YOUR ENTRY」で、枠を選んでいないとき既存の登録ボタンが「観覧のみで申し込む」（`data-entry-mode="spectator"`。Custom・本人が未登録・編集modeでない・`MaxPicks` は問わない）になり、`POST /api/ui/events/{id}/spectator` へ接続する。満員は「参加人数上限に達しています」で無効、必須設問はUIで先にブロック、`answers` は全設問・コメントは3文字以上だけ送り、二重クリック防止・同じ内容は同じ operationId で再送・各409（performer／already／capacity／phaseChanged／phaseClosed／commentClosed／operationId）と400/401/403/404/422/429/500を成功表示しない。`MaxPicks=0` でも設問・コメント欄を観覧のみ受付状態で描く。状態はメモリだけ。**未接続**：管理者による解除、登録の解除、設問回答だけの更新、コメントのみの投稿、管理者による代理登録。集中検査は `SEM_FOCUSED_EVENT_ENTRY`（`event-entry-browser.cjs` に追記）。

## 設問回答だけの更新のサーバーAPI（WP17 PR①）

[設問回答だけの更新・コメント投稿・コメント削除](EVENT-ANSWER-COMMENT-CONNECTION.ja.md)。`POST /api/ui/events/{id}/answers`（カスタムフェーズ中に、参加者＝演奏者または観覧者の本人が、枠・参加状態を変えずに設問回答とコメントだけを保存する）を、既存の `MapSemEventEntry` の登録（実認証モードだけ）へ追加した。登録・観覧と同じ境界・権限確認（入力検査より先）・`BEGIN IMMEDIATE`、`MaxPicks` と人数上限は問わない。空文字で送った回答は消し、送らない設問は現状維持。参加者でなければ409 `notParticipant`、Custom以外は管理者も409 `phaseClosed`。冪等は `RegistrationOperations`（`Kind='Answers'`・`"ans:"`、新migrationなし）、監査は種類だけ。保存直後の詳細取得で公開集計が変わる。**未接続**：UI（PR②）、コメントのみの投稿のUI（PR④）、管理者によるコメント削除（PR⑤・⑥）。


**WP17 PR②でUIへ接続した**（[UI接続](EVENT-ANSWER-COMMENT-CONNECTION.ja.md#ui接続wp17-pr②設問回答だけの更新)）。イベント詳細の「YOUR ENTRY」で、枠を選んでおらず、本人が演奏者または観覧者で、使用中の設問が1件以上あるとき（Custom・編集modeでない。`MaxPicks` は問わない）、既存の登録ボタンが「設問回答を更新」（`data-entry-mode="answers"`。コメント3文字以上で「・コメント投稿」）になり、`POST /api/ui/events/{id}/answers` へ全設問の回答（空欄は空文字）とコメントを送る。必須は送信前にUIでブロックし、成功は検証済みの200（`status==='updated'`）だけを表示する。成功後に詳細を取り直し、公開集計のグラフ・表を即時に再描画する。未送信の入力は残し、コメントは投稿できたときだけ空にする。409 `notParticipant` を追加で扱う。実ブラウザー検査は `SEM_FOCUSED_EVENT_ANSWER_COMMENT`。**未接続**：コメントのみの投稿のUI（PR④）、管理者によるコメント削除（PR⑤・⑥）、管理者による代理登録。

## コメントのみの投稿のサーバーAPI（WP17 PR③）

[設問回答だけの更新・コメント投稿・コメント削除](EVENT-ANSWER-COMMENT-CONNECTION.ja.md#pr③コメントのみの投稿のサーバーapi)。`POST /api/ui/events/{id}/comments`（ログイン済みで閲覧できる本人が、フェーズ・参加の有無を問わず、日本時間の開催日の終わりまで（全体・担当管理者は期限なし）にコメントだけを投稿する）を、既存の `MapSemEventEntry`（実認証モードだけ）へ追加した。要求は `{operationId, comment}`、応答は `{operationId, status:"posted"}`（本文・名前・IDは返さない）。冪等は `CommentOperations`（`Kind='Post'`・`"cmt:"`・64桁のハッシュ、新migrationなし）で、コメントが後で削除されても再送で作り直さない。監査は `CommentCreated`（本文なし）。**未接続**：UI（PR④。`openComment` は未接続のまま）／管理者によるコメント削除のUI（PR⑥）。

**WP17 PR④でUIへ接続した**（[UI接続](EVENT-ANSWER-COMMENT-CONNECTION.ja.md#ui接続wp17-pr④コメントのみの投稿)）。独立モーダル「コメントのみ投稿」の「コメントを投稿」（trim後3文字以上で有効）と、主ボタンの `comment` モード（枠未選択・コメント3文字以上・受付中のとき「コメントを投稿」。観覧のみ・回答更新・枠選択より後ろ）から `POST /api/ui/events/{id}/comments` へ `{operationId, comment}` だけを送る。インラインのコメント欄はフォームに依存せず、受付中なら閲覧フェーズ・設問なし・未参加でも有効。成功は検証済みの200だけで、下書きを破棄・モーダルを閉じ・トースト「コメントを投稿しました」・詳細の取り直しでコメント一覧を更新する。結果不明は同じ本文・同じ operationId で再送できる。送信中は×・Escape・キャンセルで閉じない。**未接続**：管理者によるコメント削除（PR⑤サーバー・PR⑥UI）。

## 管理者によるコメント削除のサーバーAPI（WP17 PR⑤）

[設問回答だけの更新・コメント投稿・コメント削除](EVENT-ANSWER-COMMENT-CONNECTION.ja.md#pr⑤管理者によるコメント削除のサーバーapi)。`POST /api/ui/events/{id}/comment-deletions`（全体管理者または担当管理者だけが、フェーズ・期限を問わずコメントを物理削除する。一般利用者・非担当・不明なイベントは同じ404）を、既存の `MapSemEventEntry`（実認証モードだけ）へ追加した。要求は `{operationId, commentId}`、応答は `{operationId, status:"deleted"|"already"}`（本文・名前・IDは返さない）。対象がない（存在しない・他イベント・削除済み）ときは `already` で何も書かない。冪等は `CommentOperations`（`Kind='Delete'`・`"cmd:"`・64桁のハッシュ、新migrationなし）。監査は `CommentDeleted`（表示名「コメント削除」・本文・コメントIDなし）。**UIはPR⑥で接続した**（次の段落）。

**WP17 PR⑥でUIへ接続した**（[UI接続](EVENT-ANSWER-COMMENT-CONNECTION.ja.md#ui接続wp17-pr⑥管理者によるコメント削除)）。イベント詳細で、詳細の `canManage`（全体管理者または担当管理者）のときだけ、各コメントに `button.danger[data-delete-comment]`「削除」を出す（編集modeでも出す。mock準拠）。押すと確認モーダル「コメントを削除」／「このコメントを削除しますか？」／「削除する」を開き、「削除する」で `POST /api/ui/events/{id}/comment-deletions`（共通のPOST部品経由）を即時に1回だけ送る（下書きにしない。キャンセル・×・EscapeではPOSTしない。送信中は閉じず二重クリックでも1回）。本文は `{operationId, commentId}` だけ。成功（`deleted`／`already`）はトースト「コメントを削除しました」／「既に削除されています」と詳細の取り直しで一覧を更新する。結果不明（通信失敗・5xx・形式違いの200）は、同じコメントなら確認モーダルを開き直しても同じ operationId で再送できる。一般利用者・非担当にはボタンを出さない（直接APIも404）。詳細DTOの `comments[].id` はGUIDとして検査する。実ブラウザー検査は専用step `SEM_FOCUSED_EVENT_COMMENT_DELETE`（`scripts/event-comment-delete-browser.cjs`）。**WP17 PR⑦で本人のコメントの削除も接続した**（[契約・UI](EVENT-ANSWER-COMMENT-CONNECTION.ja.md#pr⑦本人のコメントの削除サーバーui編集は未接続)）：`POST /api/ui/events/{id}/my-comment-deletions`（本人のコメントだけ。他人・存在しない・削除済みは200 `already` で何も書かない。監査は新しい `CommentOwnDeleted`〔表示名「コメント削除（本人）」〕）と、詳細DTOの `comments[].isOwn`。本人（`canManage` でない利用者）の自分のコメントにも既存の `button.danger[data-delete-comment]` を出し、同じ確認モーダルで本人用のAPIへ送る。**本人のコメントの編集は未接続のまま**（mockに編集の見た目の位置がなく、`Kind='Edit'`・更新日時の保存に新migrationが要るため）。**未接続**：削除の理由の入力と記録・本人のコメントの編集・通知・管理者による代理登録。

## イベント詳細の自動再取得（WP18）

[自動再取得](EVENT-REFRESH-CONNECTION.ja.md)。**UIだけの変更**（サーバー・保存モデルは変更なし）。`authentication.js` の定期取得（7.5秒・最短5秒）に、表示へ戻ったときの即時取得（`visibilitychange`）、自動取得の失敗を黙って次回へ回す扱い（3回連続で `#refresh-stale` の案内だけ）を足し、`event-view.js` で入力欄にフォーカスがあっても30秒操作がなく変換中でなければ取得してフォーカス・カーソルを戻し、選択していた枠が他の人に登録された・フェーズ変更・受付終了・人数上限・本人が登録済みになったときは、当該の選択だけを外して確認用モーダル（共通の `notice`）で1回だけ知らせる。編集mode・保存中・ダイアログ表示中・認証消失・画面離脱の扱いは従来どおり。実ブラウザー検査は `scripts/event-refresh-browser.cjs`（`SEM_FOCUSED_EVENT_REFRESH`・focusedジョブの専用step）。実機・実際のIME・会場規模のIP共有での流量は未確認。

## 受付QRのサーバーAPI（WP19 PR①）

[受付（チェックイン）の接続](RECEPTION-CONNECTION.ja.md)。`GET`／`POST /api/ui/events/{id}/checkin-qr`（参加者＝演奏者または観覧者の本人が、自分の受付QRの状態取得・発行・再発行）を、既存の `MapSemEventDetail` の登録へ追加した（実認証モードだけ・サービスと流量制限は `AddSemEventReads` 経由）。トークン平文はDBへ置かず（SHA-256＋目的別Data Protection）、本人のGET／POST応答だけに出す。非参加者・不明・Hidden非管理者は同じ404、期限は開催日（日本時間）の終わり、再発行で旧QRは即無効。新migrationなし（既存の `EventParticipantQrs`）。**UIは未接続**（mockの「自分のチェックインQR」・受付状態は模擬のまま。PR⑥で接続）。QR読取・受付完了・取消・一覧（PR②〜⑤）も未接続。検査は `tests/Sem.Reception.Checks`（合成データのみ）。

## QR読取の記録API（WP19 PR②）

[受付（チェックイン）の接続](RECEPTION-CONNECTION.ja.md#pr②qr読取の記録api)。`POST /api/ui/events/{id}/checkin/reads`（全体管理者または担当管理者が `{operationId, token}` を送り、QRの読取だけを記録して参加者の表示名・読み・曲／パート・受付状態を返す）を、`MapSemCheckinQr` の登録へ追加した（実認証モードだけ）。**読取は受付状態を変えない**（受付完了はPR③）。非担当・不明は同じ404、無効なQR（行なし・別イベント・本人無効・非参加者・期限切れ・旧版）はすべて同じ404 `code:"qr"` で記録しない。同じ内容の再送は元の `readId`、別内容は409 `operationId`。流量はユーザー別60回/分・無効読取は別枠20回/10分・IP別240回/分。トークン平文・ハッシュは `Audits`・操作記録・応答・ログへ出さない。新migrationなし。**UIは未接続**（mockの `#scan-checkin`・読取りは模擬のまま。PR⑧で接続）。検査は `tests/Sem.Reception.Checks`（合成データのみ）。

受付一覧・履歴の読取API（WP19 PR⑤）。`GET /api/ui/events/{id}/receptions`（全体管理者・担当管理者だけ。非担当・不明は同じ404、no-store、ユーザー別・IP別の流量制限）を、既存の `MapSemEventDetail` の登録へ追加した（実認証モードだけ・サービスと流量制限は `AddSemEventReads` 経由）。参加者の受付状態・最終読取・読取履歴・受付履歴（取消済みを含む）を新しい順・最大200件で返し、トークン・ハッシュ・メールは返さない。受付メモは管理者向けの現在の受付だけ。新migrationなし。**UIは未接続**。契約は [RECEPTION-CONNECTION.ja.md](RECEPTION-CONNECTION.ja.md)。

## 受付完了API（WP19 PR③）

[受付（チェックイン）の接続](RECEPTION-CONNECTION.ja.md#pr③受付完了apiqr手動共通)。`POST /api/ui/events/{id}/receptions`（全体管理者または担当管理者が `{operationId, userId, method:"QR"|"Manual", readId|null, expectedVersion, identityConfirmed:true, note}` を送り、QR・手動共通で受付を完了する）を、`MapSemCheckinQr` の登録へ追加した（実認証モードだけ）。非担当・不明は同じ404。二重受付は409 `alreadyReceived`、古い版は409 `versionChanged`、非参加者は409 `notParticipant`、QR時は読取の不一致・再発行後の旧QR・読取30分超を409（`readMismatch`／`qrReissued`／`readExpired`）で拒否する。同じ内容の再送は元の結果（`replayed:true`）、別内容は409 `operationId`。受付状態は条件付きUPDATEと行数確認で更新し、メモは `EventReceptions.Note` にだけ保存する（Audits・操作記録・ログ・応答へ出さない）。流量はユーザー別30回/分・IP別240回/分（暫定）。新migrationなし。**UIは未接続**（mockの手動受付・確認モーダルは模擬のまま。PR⑧⑨で接続）。検査は `tests/Sem.Reception.Checks`（合成データのみ）。

## 受付取消API（WP19 PR④）

[受付（チェックイン）の接続](RECEPTION-CONNECTION.ja.md#pr④受付取消api)。`POST /api/ui/events/{id}/receptions/cancel`（全体管理者または担当管理者が `{operationId, receptionId, expectedVersion}` を送り、受付を取り消す。理由は受け取らず保存しない）を、`MapSemCheckinQr` の登録へ追加した（実認証モードだけ）。**受付行も読取も削除せず**、`CancelledAt`／`CancelledBy` だけを条件付きUPDATEで入れて受付状態の版を+1する。非担当・不明は同じ404、他イベントの受付IDは409 `receptionChanged`、取消済みは200 `status:"already"`（何も書かない）、版違いは409 `versionChanged`。同じ内容の再送は元の結果、別内容は409 `operationId`。取消後は同じ参加者を新しい行として再受付できる。流量はユーザー別30回/分・IP別240回/分（暫定）。監査ログの表示名は「受付取消」。新migrationなし。**UIは未接続**（mockの取消UIは模擬のまま。PR⑩で接続）。検査は `tests/Sem.Reception.Checks`（合成データのみ）。

## 本人の「自分のチェックインQR」UI（WP19 PR⑥）

[受付（チェックイン）の接続](RECEPTION-CONNECTION.ja.md#ui接続wp19-pr⑥本人の自分のチェックインqr)。**UIだけの変更**（サーバー・保存モデル・`Program.cs`・`wwwroot` は変更しない）。イベント詳細の参加者側（`selfState` が演奏者または観覧者の本人）に、mockと同じ `<hr>`＋`#my-checkin-qr`「自分のチェックインQR」＋「受付状態：未受付|チェックイン済み」を、`GET /api/ui/events/{id}/checkin-qr` の結果で表示する（404なら出さない）。モーダル（共通 `#dialog`。「（画面デモ）」「模擬」を外した）は、未発行なら「QRを発行」、表示可なら qrSvg（再検査して `data:image/svg+xml` の `<img>`）と readonly の `#checkin-link`・期限・`#reissue-checkin`「QRを再発行（旧リンク無効）」を出し、再発行は確認のうえ `POST {expectedVersion}` を1回だけ送る（二重送信防止）。409 versionChanged／expired・401・403・404・429・500・通信失敗・形式違いの200は明示のエラー、結果不明は再取得で確定してから再開する。トークン・URL・SVGはクロージャのメモリだけ（DOM属性・URL・console・storageへ残さない・`pagehide`で破棄）。編集mode中は押せず、モーダルを開いている間は自動再取得を保留する。管理者の読取・受付完了・取消・一覧のUI（PR⑦〜⑩）、リンクを直接開いたときの案内は未接続。集中検査 `scripts/reception-qr-browser.cjs`（`SEM_FOCUSED_RECEPTION_QR=1`）。

## 管理者の「チェックイン」タブUI（WP19 PR⑦）

> **T55 PR55-2で統合済み**：このタブは廃止し、受付の部分は「参加者」タブの名簿へ移った（[RECEPTION-CONNECTION](RECEPTION-CONNECTION.ja.md#ui統合t55-pr55-2チェックインタブを参加者タブへ統合)）。以下は統合前の記録。

[受付（チェックイン）の接続](RECEPTION-CONNECTION.ja.md#ui接続wp19-pr⑦管理者のチェックインタブ一覧検索読取履歴読取専用)。**UIだけの変更**（サーバー・保存モデル・`Program.cs`・`wwwroot`・`tests/Sem.Authentication.Fixture` は変更しない）。全体管理者または担当管理者（詳細の `canManage`）のイベント詳細に、mockと同じ `data-ops-tab="checkin"`「チェックイン」タブと `[data-ops-pane="checkin"]`（`h2`「QRチェックイン」・無効の `#scan-checkin`・`label.reception-search`／`#reception-search`・`table.checkin-table`・`details.reception-history`）を、`GET /api/ui/events/{id}/receptions` の結果で表示する（**読取専用**）。一覧（表示名・読み・申込状況・受付・直近QR読取り・受付完了の記録・取消済み・メモ）と読取履歴（新しい順）を秒まで日本時間で出し、検索は表示名・読みをNFKC・小文字・空白除去・カタカナ→ひらがなで絞る。応答は厳格に検証し（形式違いの200は失敗）、401は再ログイン、403／404は何も出さず、429・500・通信失敗は「読み込めませんでした。空とは限りません」と再読込みを出す。取得はタブを開いたときと開いている間の自動再取得（WP18と同じ保留条件・間隔。検索語・フォーカス・カーソルを保持）で、検索語・タブ状態・取得結果はメモリだけ。QRリンクの読取・手動受付・受付の取消は未接続のため無効で、成功を表示しない（PR⑧〜⑩）。一般ユーザー・非担当管理者にはタブもAPI呼出しも出さず、demoは製品APIを呼ばない。検査は `scripts/reception-admin-browser.cjs`（`SEM_FOCUSED_RECEPTION_ADMIN=1`。CIは `acceptance-browser-focused` の専用step）。実機・複数端末・実volume・公開環境・人の受入は未確認。

## 管理者のQR読取り→受付完了UI（WP19 PR⑧）

[受付（チェックイン）の接続](RECEPTION-CONNECTION.ja.md#ui接続wp19-pr⑧管理者のqr読取り受付対応の確認受付完了)。**UIだけの変更**（サーバー・保存モデル・`Program.cs`・`wwwroot`・`tests/Sem.Authentication.Fixture` は変更しない）。管理者チェックインタブの `#scan-checkin`「QRリンクを読み取る」を接続した：QRリンク全文（`…/#/checkin?token=<43>`）または43文字のトークンを貼り付けると `POST /api/ui/events/{id}/checkin/reads` で読取りだけを記録し、モーダル「QR読取り・受付対応の確認」（参加者名・読み・曲／パート・受付状態・`ReceptionDone` 必須・`ReceptionNote` 500字）で確認してから `POST …/receptions`（`method:"QR"`・`readId`・`expectedVersion`・`identityConfirmed:true`）で受付を完了する。成功トースト「受付対応を確認してチェックインを登録しました」のあと一覧・履歴を再読込み。`operationId` はGUIDで、結果不明の再送だけ同じ値を使う。無効QR・`alreadyReceived`・`versionChanged`・`readMismatch`・`qrReissued`・`readExpired`・権限なし・流量制限・通信失敗は日本語で表示し、成功と表示しない。トークンはメモリだけでURL・DOM属性・console・端末ストレージへ残さない。直接リンク `#/checkin?token=` は自動では読み取らず、tokenをURLから消して「受付担当者に提示してください。」だけを表示する。編集mode中は無効。模擬読取り（`[data-scan-user]`）・「（模擬）」は出さない。取消（PR⑩）は未接続（手動受付はPR⑨で接続）。検査は `scripts/reception-scan-browser.cjs`（`SEM_FOCUSED_RECEPTION_SCAN=1`。CIは `acceptance-browser-focused` の専用step）。実機・実カメラ・複数端末・実volume・公開環境・人の受入は未実施。

## 管理者の手動受付UI（WP19 PR⑨）

[受付（チェックイン）の接続](RECEPTION-CONNECTION.ja.md#ui接続wp19-pr⑨管理者の手動受付)。**UIだけの変更**（サーバー・保存モデル・`Program.cs`・`wwwroot`・`tests/Sem.Authentication.Fixture` は変更しない）。管理者チェックインタブの各行 `[data-manual-checkin]`「手動受付」を接続した：モーダル「手動チェックインの確認」（参加者名・読み・曲／パート・`ReceptionDone` 必須・`ReceptionNote` 500字）で確認してから `POST /api/ui/events/{id}/receptions`（`method:"Manual"`・`readId:null`・行の `reception.version` を `expectedVersion`・`identityConfirmed:true`）で受付を完了する。成功トースト「受付対応を確認してチェックインを登録しました」のあと一覧・履歴を再読込み。`operationId` はGUIDで、結果不明の再送だけ同じ値を使う。`alreadyReceived`・`versionChanged`・`notParticipant`・権限なし・流量制限・通信失敗は日本語で表示し、成功と表示しない。受付済みの行と編集mode中は無効。メモはDOM属性・URL・console・端末ストレージへ残さない。「（模擬）」は出さない。受付の取消はPR⑩で接続。検査は `scripts/reception-manual-browser.cjs`（`SEM_FOCUSED_RECEPTION_MANUAL=1`。CIは `acceptance-browser-focused` の専用step）。実機・複数端末・実volume・公開環境・人の受入は未実施。

## 管理者の受付取消UI（WP19 PR⑩）

[受付（チェックイン）の接続](RECEPTION-CONNECTION.ja.md#ui接続wp19-pr⑩管理者の受付取消)。**UIだけの変更**（サーバー・保存モデル・`Program.cs`・`wwwroot`・`tests/Sem.Authentication.Fixture` は変更しない）。管理者チェックインタブの受付済みの行の `.reception-actions` へ、製品JSが `[data-cancel-reception]`「受付を取消」を動的に足した（mockは変更しない）。既存の `#dialog` の確認モーダル「受付の取消の確認」（理由入力なし）で確認してから `POST /api/ui/events/{id}/receptions/cancel`（`operationId`・`receptionId`・行の `reception.version` を `expectedVersion` の3項目）で取り消す。成功トースト「受付を取消しました」のあと一覧・履歴を再読込みし、取消済みは「受付完了の記録」欄に「取消：時刻 ／ 管理者」を表示、手動受付が再び有効になる（取消後の再受付は新しい行）。`status:"already"` は中立に「すでに取消されています」。`operationId` はGUIDで、同じモーダルの再送だけ同じ値を使う。`receptionChanged`・`versionChanged`・権限なし・流量制限・通信失敗は日本語で表示し、成功と表示しない。編集mode中は無効。「（模擬）」は出さない。検査は `scripts/reception-cancel-browser.cjs`（`SEM_FOCUSED_RECEPTION_CANCEL=1`。CIは `acceptance-browser-focused` の専用step）。**これでWP19のUI分（PR⑥〜⑩）は完了。** 実機・複数端末・実volume・公開環境・人の受入は未実施。

## 当日進行の読取API（WP20 PR①）

[当日進行の接続](EVENT-PROGRESS-CONNECTION.ja.md)。`GET /api/ui/events/{id}/progress`（見えるイベントの通常セッション本人。全体管理者・担当管理者には管理者投影、それ以外には参加者投影。不明・Hidden非管理者は同じ404、no-store、ユーザー別・IP別の流量制限）を、既存の `MapSemEventDetail` の登録へ追加した（実認証モードだけ・サービスと流量制限は `AddSemEventReads` 経由）。操作期間（開催日JST 0:00〜翌日の終わり）の外は `eventDay:false` だけを返す。当初計画は進行状態がなければ現在のタイムテーブルから計算し、あれば凍結済みの `PlanJson` だけを使い、実績・当日見積から最新予定・次の操作・health（当初計画との比較）を `Core/ProgressCalculator` で計算する。読取専用で何も書かず、参加者投影に管理者キー・氏名・メールを含めない。新migrationなし（`Sem.Storage` 変更なし）。記録・見積・承認は後続のPR。**UIは未接続**。検査は `dotnet run --project tests/Sem.Progress.Checks -c Release`。

## 当日進行の記録API（WP20 PR②）

[当日進行の接続](EVENT-PROGRESS-CONNECTION.ja.md)。`POST /api/ui/events/{id}/progress/records`（全体管理者・担当管理者だけ。入力は `{operationId, expectedVersion, partId, point}` の4項目で時刻項目は400。非担当・不明は同じ404、ユーザー別30回/分・IP別240回/分）を、既存の `AddSemProgress`／`MapSemProgress` の登録へ追加した（実認証モードだけ）。判定順は 権限 → 形式 → `BEGIN IMMEDIATE` 内で 冪等（`prr:`）→ 422 → 409 `notEventDay`／`versionChanged`／`stateChanged`／`timeReversed` → 実績の追加。終了＋次の開始・準備0の曲の準備＋演奏開始は同一時刻の2点を同じトランザクションで記録し、初回の書込みで当初計画（`ProgressPlan v:1`）を `PlanJson` へ凍結して版1でINSERT、以降は条件付きUPDATEで版+1。実績は追加だけ（Update／Deleteなし）、予定超過でも自動生成しない。監査は種類だけ（「進行の記録」）。新migrationなし（`Sem.Storage` 変更なし）。見積・承認は後続のPR。**UIは未接続**。検査は `dotnet run --project tests/Sem.Progress.Checks -c Release`。


## 当日見積API（WP20 PR③）

[当日進行の接続](EVENT-PROGRESS-CONNECTION.ja.md)。`POST /api/ui/events/{id}/progress/estimates`（全体管理者・担当管理者だけ。入力は `{operationId, expectedVersion, partId, prepSeconds|null, durationSeconds|null, shorten{allow,minSeconds}}`。非担当・不明は同じ404、ユーザー別30回/分・IP別240回/分）を、既存の `AddSemProgress`／`MapSemProgress` の登録へ追加した（実認証モードだけ）。曲は準備（null＝計画のまま／0／秒）だけを見積り（演奏の `durationSeconds` は400、保存も常にnull・`AllowDuration` は常にfalse）、進行は所要時間だけを見積る。判定順は 権限 → 形式 → `BEGIN IMMEDIATE` 内で 冪等（`pre:`）→ 422 → 409 `notEventDay`／`versionChanged`／`partChanged`（凍結計画にない行）／`partLocked`（開場・終了済み・演奏開始済みの曲）→ 400（型依存・`range`）→ 書込み。初回は当初計画（`PlanJson`）を凍結して版1、以降は条件付きUPDATEで版+1（記録と共有）。当初計画・`original` は不変で、読取の `latest` だけが変わる。監査は種類だけ（「当日見積の保存」）。新migrationなし（`Sem.Storage` 変更なし）。短縮案の承認は次のPR（④）。**UIは未接続**。検査は `dotnet run --project tests/Sem.Progress.Checks -c Release`。

## 短縮案と承認API（WP20 PR④）

[当日進行の接続](EVENT-PROGRESS-CONNECTION.ja.md)。管理者投影の `GET …/progress` に `proposal{token,target,delaySeconds,absorbedSeconds,remainingSeconds,cuts[]}` を追加した（表示だけで何も書かない。参加者投影には出さない）。`POST /api/ui/events/{id}/progress/shortening/approve`（全体管理者・担当管理者だけ。入力は `{operationId, expectedVersion, proposalToken}` の3項目。非担当・不明は同じ404、ユーザー別10回/分・IP別120回/分）を、既存の `AddSemProgress`／`MapSemProgress` の登録へ追加した（実認証モードだけ）。短縮案は目標（終了予定、なければ当初最終終了）に対する遅れを、先頭の行から順に、曲は準備だけ・進行は所要時間だけ（最短時間の範囲・繰上げ段差を考慮した二分探索）で削る。開場・記録済みの点がある行・許可なしの行は対象外で、**曲の演奏は短縮しない**。承認は `BEGIN IMMEDIATE` 内で 冪等（`sha:`）→ 422 → 409 `notEventDay`／`versionChanged` → 再計算してtoken照合（不一致は409 `proposalChanged`）→ 削る枠なしは409 `noCuts` → 見積へ反映（準備は `PrepSeconds` の明示秒、進行は `DurationSeconds`）＋初回の凍結／版+1＋`ShorteningOperations`（`Approve`）＋監査（「短縮案の承認」）。承認後も health（当初計画との比較）・当初計画は変わらない。新migrationなし（`Sem.Storage` 変更なし）。**UIは未接続**。検査は `dotnet run --project tests/Sem.Progress.Checks -c Release`。

## 当初計画の保護（WP20 PR⑤）

[当日進行の接続](EVENT-PROGRESS-CONNECTION.ja.md#pr⑤当初計画の保護)。進行状態（`EventProgressStates`）の行がある後は、`POST /api/ui/events/{id}/timetable` を常に、`POST /api/ui/events/{id}/overview` を開始日時・開場日時を変える保存のときだけ、`409 {code:"progressStarted"}`（固定の日本語文言）で拒否する。判定は保存と同じ `BEGIN IMMEDIATE` 内で、冪等の再送の照合より後・版の照合より先（開始前に成功した保存の再送は元の結果を返す）。概要の他項目は開始後も保存できる。migration・`Sem.Storage` の変更なし。サーバーと合成検査（`tests/Sem.Progress.Checks`）まで。**UIは未変更**で、現行の409表示では結果不明の案内になるため、編集画面側で `progressStarted` を専用に扱う文言を後続のUI PRで足す（提案は接続文書）。

## 当日進行の参加者表示（WP20 PR⑥）

[当日進行の接続](EVENT-PROGRESS-CONNECTION.ja.md#pr⑥参加者表示uiui接続)。`GET /api/ui/events/{id}/progress` を、イベント詳細の開催日がクライアント日付（JST）の前後1日以内のときだけ呼び、`eventDay:true` のときだけ mock と同じ位置（チェックインの後）に `data-ops-tab="progress"`「当日進行」と `[data-ops-pane="progress"]` を動的に足す（他のタブと排他・矢印キー／Home／End・選択はメモリのみ）。`section.participant-progress` を mock の骨格・文言どおりに描画し、`serverNow` と送受信時刻の中点で補正して1秒ごとにカウントダウンする（文言は `time-comparison.js` と同一。状態は端末時計では進めない）。再取得はWP18の再描画に乗せ（参加者10秒以上・管理者5秒以上・非表示中／ダイアログ／送信中／編集中は保留）、失敗時は偽の「終了」「オンスケ」を出さず再読み込みを出す。管理者にもこのPRでは参加者投影だけ（管理者表示はPR⑦）。タイムテーブル・概要の保存の409 `progressStarted` は専用文言。**UIだけの変更**（サーバー・保存モデル・`Program.cs`・`wwwroot`・Fixtureは変更しない）。`scripts/progress-participant-browser.cjs`（`SEM_FOCUSED_PROGRESS_PARTICIPANT=1`）・静的検査の「WP20 PR⑥」ブロック。実機・複数端末・実volume・公開環境は未確認。

## 当日進行の管理者表示（WP20 PR⑦）

[当日進行の接続](EVENT-PROGRESS-CONNECTION.ja.md#pr⑦管理者表示uiui接続読取専用)。`GET /api/ui/events/{id}/progress` の応答が `view:"manager"`（全体管理者・担当管理者）のときだけ、当日進行のパネルに「参加者表示／管理者表示」の切替（既定は管理者表示・メモリだけ）、`.schedule-health`・`.live-record-bar`（現在時刻・N/M完了・現在のパート名・「次の記録：…」）・`#show-progress-plan`（スマートフォン幅は詳細比較を開閉式）・`.progress-planning`（`table.time-comparison`：当初計画／最新計画／実績・遅延段階・`p.current-part-alert`）・`section.live-buffer-proposal`（終了目標・遅れ・吸収可能・残る遅れ・対象パート表／空の文言）・「進行操作の監査」の案内を mock の骨格・文言どおりに描く。**記録・当日見積・短縮案の承認のボタンは無効**（記録はPR⑧で接続。当日見積・承認は⑨⑩）で、このPRではPOSTは一切出ない。遅れはサーバー値と `serverNow` 補正の時計だけで数え、実績は作らない。応答は厳格に検証し（形式違いの200は失敗扱い）、短縮案のトークンは保持しない。**UIだけの変更**（サーバー・保存モデル・`Program.cs`・`wwwroot`・Fixtureは変更しない）。`scripts/progress-admin-browser.cjs`（`SEM_FOCUSED_PROGRESS_ADMIN=1`）・静的検査の「WP20 PR⑦」ブロック。実機・複数端末・実volume・公開環境は未確認。

## 当日進行の記録（WP20 PR⑧）

[当日進行の接続](EVENT-PROGRESS-CONNECTION.ja.md#pr⑧記録uiui接続)。管理者表示の「時刻を記録」（`#advance-progress`）を有効にし、表示中のGETの `nextAction`（`partId`・`point`）と `version` を `POST /api/ui/events/{id}/progress/records` へ送る（`{operationId, expectedVersion, partId, point}` の4項目だけ。時刻は送らない＝サーバー時刻）。二重クリックはPOST1回、結果不明（通信失敗・5xx・形式違いの200）は「結果を確認する」で同じ operationId・同じ内容を明示再送（自動再送しない・replayed は同じ成功扱い）、成功は応答を検証してからトースト「時刻を記録しました（…）」を出しGETを取り直す（楽観更新しない）。409 `versionChanged`／`stateChanged` は案内して取り直し、`timeReversed`・`notEventDay`・`operationId`・400・401・403・404・422・429・500は個別の日本語。編集中・他のダイアログ中・`canRecord:false`・送信中・参加者表示では無効（または出さない）。operationId・partId・時刻を端末ストレージ・URL・console へ残さない。当日見積・短縮案の承認は未接続のまま（⑨⑩）。**UIだけの変更**（サーバー・保存モデル・`Program.cs`・`wwwroot`・Fixtureは変更しない）。`scripts/progress-record-browser.cjs`（`SEM_FOCUSED_PROGRESS_RECORD=1`）・静的検査の「WP20 PR⑧」ブロック。実機・複数端末・実volume・公開環境は未確認。

## 当日進行の当日見積（WP20 PR⑨）

[当日進行の接続](EVENT-PROGRESS-CONNECTION.ja.md#pr⑨当日見積uiui接続)。管理者表示の比較表の各行（応答の `estimable:true` の行だけ）の「当日見積」を有効にし、モーダル「当日見積・短縮可否」から `POST /api/ui/events/{id}/progress/estimates` へ接続する。曲は準備（空欄＝計画のまま＝`null`／`0:00`＝準備なし／`m:ss`）と短縮可否（「準備を短縮可」＋最短準備）、進行は所要時間と短縮可否（「所要時間を短縮可」＋最短時間）を入力し、演奏時間は readonly で送らない（「演奏時間は短縮不可」）。送るのは `{operationId, expectedVersion, partId, prepSeconds, durationSeconds, shorten:{allow, minSeconds}}` の6項目だけ（`expectedVersion` は表示中のGETの `version`。時刻は送らない）。最短 ＞ 見積は送る前に項目別に拒否し、応答は厳格に検証して成功後にGETを取り直す。二重クリックはPOST1回・送信中は閉じず再取得も保留、結果不明（通信失敗・5xx・形式違いの200）は同じ operationId で明示再送、409（`versionChanged`・`partChanged`・`partLocked`・`notEventDay`）・400・401・403・404・422・429・503は個別の日本語で案内し自動再送しない。**UIだけの変更**（サーバー・保存モデル・`Program.cs`・`wwwroot`・Fixtureは変更しない）。短縮案の承認は次のPR⑩で接続。検査は `scripts/progress-estimate-browser.cjs`（`SEM_FOCUSED_PROGRESS_ESTIMATE=1`。CIは `acceptance-browser-progress` の専用step）。ローカルの実ブラウザー検査（合成データ）まで。CI・実機・複数端末・実volume・公開環境・人の受入は未確認。

## 当日進行の短縮案の承認（WP20 PR⑩）

[当日進行の接続](EVENT-PROGRESS-CONNECTION.ja.md#pr⑩短縮案の承認uiui接続)。管理者表示の短縮案（`section.live-buffer-proposal`）の「この提案を承認」を有効にし、`POST /api/ui/events/{id}/progress/shortening/approve` へ接続する。送るのは `{operationId, expectedVersion, proposalToken}` の3項目だけで、表示中のGETの `version` と `proposal.token` をそのまま送る（削減量・時刻は送らない）。`cuts` が空（noCuts）のときは無効＋案内。成功は応答を厳格に検証してからトースト「表示中の短縮提案を当日見積へ反映しました」を出しGETを取り直す（承認後も health・当初計画は不変、曲の演奏時間は短縮されない）。二重クリックはPOST1回、結果不明（通信失敗・5xx・形式違いの200）は同じ operationId で明示再送、409 `proposalChanged`（古いトークン）・`noCuts`・`versionChanged`・`notEventDay` などと400・401・403・404・422・429は個別に案内し自動再送しない。**UIだけの変更**（サーバー・保存モデル・`Program.cs`・`wwwroot`・Fixtureは変更しない）。これでWP20のUI（参加者表示・管理者表示・記録・当日見積・短縮案の承認）が揃った。検査は `scripts/progress-shortening-browser.cjs`（`SEM_FOCUSED_PROGRESS_SHORTENING`。CIは `acceptance-browser-progress` の専用step）と静的検査。ローカルの実ブラウザー検査（合成データ）まで。CI・実機・複数端末・実volume・公開環境・人の受入は未確認。

## タイムテーブル取込のプレビュー（WP21 PR①）

[タイムテーブル取込の接続](EVENT-IMPORT-CONNECTION.ja.md)。`POST /api/ui/events/{id}/timetable/import/preview` を `MapSemEventTimetable` の中（実認証モードだけ）に追加した。貼付けCSVを解析して「追加・スキップ・エラー」と反映可否（`applicable`）を返す読取専用のAPIで、DBへ書かず、外向き通信もしない。取込資格は共通関数 `EventImportEligibility.CheckAsync`（PR②で再利用）。新migrationなし。ProductUI・固定mock・`Program.cs` は変更していない。反映はPR②、UI接続はPR③、URL取込は保留。

## タイムテーブル取込の反映（WP21 PR②）

[タイムテーブル取込の接続](EVENT-IMPORT-CONNECTION.ja.md#pr②取込の反映保存apiへのimport)。既存の `POST /api/ui/events/{id}/timetable` に省略可能な `import: { keys: [...] }`（本文の新規行のうち取込由来の行のkey）を追加した。import があるときだけ、`BEGIN IMMEDIATE` の中で `EventImportEligibility.CheckAsync`（409 `importNotAllowed`＋`reason`）を、`progressStarted` の後・422／版照合の前に判定する。取込行の重複は400 `import-duplicate`、`keys` の不正は400 `import`。監査は行ごとの `TimePartAdded` に加え `TimePartsImported` を1行（内容なし）。応答の形・import無しの動作・冪等キーは不変。**サーバーのみ**（ProductUI・固定mock・保存モデル・`Program.cs` は変更なし。新migrationなし）。検査は `tests/Sem.EventAdmin.Checks/ImportChecks.cs`（`RunApplyAsync`）と静的検査まで。**ローカルの合成検査まで**で、CI・実機・公開応答・人の受入は未確認。UI接続（PR③）は未着手。

## タイムテーブル取込のUI接続（WP21 PR③）

[タイムテーブル取込の接続](EVENT-IMPORT-CONNECTION.ja.md#pr③ui接続csv)。タイムテーブル編集の「↓ インポート」を接続した（`ProductUI/event-view.js`、モーダルの配線は `authentication.js`。新しいJSファイル・APIは追加しない）。採用mockの「未登録データを追加インポート」の最終DOM（サンプルCSV・CSVファイル・貼付け・検証・プレビュー・下書きへ追加）に一致させ、**Spreadsheet URL取込のdetailsは出さない（保留）**。送信先は `POST .../timetable/import/preview` と、既存の `POST .../timetable`（取込行があるときだけ `import.keys` を付ける）の2つだけ。「下書きへ追加」はメモリ上の下書きへ足すだけで、保存は編集barの「変更を保存」（非表示フェーズのときだけ）。検査は `scripts/event-import-browser.cjs`（`SEM_FOCUSED_EVENT_IMPORT=1`）。**ローカルの合成検査まで。CI・実機・公開応答・人の受入は未確認。**

## 全体管理者の権限変更API（WP22 PR①）

[ユーザー管理の接続](ADMIN-USERS-CONNECTION.ja.md#権限の変更apiwp22-pr①)。`POST /api/ui/admin/users/roles` を `MapSemEventCreation` の中（実認証モードだけ）に追加した。全体管理者だけが、他の利用者の全体管理権限を付与・解除できる（一般・担当管理者は403）。**サーバーのみで、UIは未接続**（モーダルの権限チェックは無効のまま。接続はWP22 PR②）。`Sem.Storage`・migration・Program.cs・ProductUI・wwwrootは変更していない。検査は `tests/Sem.EventAdmin.Checks/RoleChecks.cs`（ローカル・合成DB）と `scripts/authentication-source-checks.py` のWP22ブロック。CI・実機・人の受入は未実施。

## 全体管理者の権限変更UI（WP22 PR②）

[ユーザー管理の接続](ADMIN-USERS-CONNECTION.ja.md#権限の変更uiwp22-pr②)。PR①のAPIを、サービス管理の既存の編集モード（`ProductUI/admin-users-view.js`。新しいJSファイル・API・DTOは追加しない）へ接続した。編集モード中に、アカウント表の表示名から開くモーダルの「全体管理者」チェックを有効にして「権限を下書きに反映」し、確定は編集バーの「変更を保存」（保存順：プリセット→プロフィールの追加設問→権限）。特権アカウント・停止中・メール未確認・復旧中は付与・解除の入口を無効にして理由を示し、自己降格は追加確認を挟む。アカウントの削除は**提供しない**（文言を変更）。検査は `scripts/service-settings-browser.cjs`（`SEM_FOCUSED_SERVICE_SETTINGS=1`。後続のサイト設定・テーマも同じscriptへ積む）。**ローカルの合成検査まで。CI・実機・公開応答・人の受入は未確認。**

## サイト設定API（WP22 PR③）

[ユーザー管理の接続](ADMIN-USERS-CONNECTION.ja.md#サイト設定apiwp22-pr③)。`GET /api/ui/site-settings/editor`・`POST /api/ui/site-settings`（全体管理者のみ。一般・担当管理者は403）と、`GET /api/ui/site`（通常の認証済みセッションなら誰でも。名前・説明のみ）を `MapSemEventCreation` の中（実認証モードだけ）に追加した。`ServiceSettings` の版つき更新・冪等（`sst:`）・監査（`SiteSettingsUpdated`）で、`SiteStates` には書かない。**サーバーのみで、UIは未接続**（サイト名・説明の編集は下の「サイト設定UI（WP22 PR④）」で接続）。`Sem.Storage`・migration・Program.cs・ProductUI・wwwrootは変更していない。検査は `tests/Sem.EventAdmin.Checks/SiteSettingsChecks.cs`（ローカル・合成DB）と `scripts/authentication-source-checks.py` のWP22ブロック。CI・実機・人の受入は未実施。


## サイト設定UI（WP22 PR④）

[ユーザー管理の接続](ADMIN-USERS-CONNECTION.ja.md#サイト設定uiwp22-pr④)。PR③のAPIを、サービス管理の既存の編集モード（`ProductUI/admin-users-view.js`。新しいJSファイル・API・DTOは追加しない）とヘッダーのブランド（`authentication.js`）へ接続した。見出しの直後に固定mock（`site-ui.js`）と同じDOMの「サイトの基本設定」（サイト名・表示説明）を置き、編集モードで入力するたびにヘッダーへ下書きプレビュー（サーバーへは送らない。キャンセル・ルート移動・401・ログアウト・pagehideで戻す）、「変更を保存」で最初に `POST /api/ui/site-settings` へ確定する（保存順：サイト設定→（テーマ）→プリセット→プロフィールの追加設問→権限）。必須・字数はUIで先に止め（mockのtoast文言）、409 `siteVersion` は下書きを保って「最新を読み込む」、結果不明は同じoperationIdで明示再送する。ヘッダーの説明は認証後に `GET /api/ui/site` のメモリキャッシュから表示し、画面遷移・既存の自動再取得のたびに取り直す（他者の変更は次回の取得で反映）。`#unconnected-scope` の案内文は「サイト名・説明の変更は接続済み、テーマ定義などは未接続」に更新した。検査は `scripts/service-settings-browser.cjs` のサイト設定の節（ローカル・合成DB・実製品ホスト）と静的検査のUI境界。CI・実機・公開応答・人の受入は未確認。テーマ定義・選択はWP22 PR⑤⑥。


## テーマAPI（WP22 PR⑤）

[ユーザー管理の接続](ADMIN-USERS-CONNECTION.ja.md#テーマapiwp22-pr⑤)。`GET /api/ui/themes/editor`・`POST /api/ui/themes`（全体管理者のみ。一般・担当管理者は403）を `MapSemEventCreation` の中（実認証モードだけ）に追加した。テーマ（`ThemeCatalogEntries`）の作成・更新・削除とサイト既定（`SiteThemePreferences`）の変更を、版つき・冪等（`thm:`）・監査（`SystemTheme*`／`SiteThemeChanged`）で1つのトランザクションにまとめ、使用中（個人・イベント・サイト既定）のテーマの削除は409 `themeInUse` で全体を巻き戻す。組み込みは名前・色の編集のみ可。**サーバーのみ（UI未接続）**。UIはWP22 PR⑥（テーマ区画・下書きプレビュー）で接続する。

## テーマ設定UI（WP22 PR⑥）

[ユーザー管理の接続](ADMIN-USERS-CONNECTION.ja.md#テーマ設定uiwp22-pr⑥)。PR⑤のAPIを、サービス管理の編集モード（`ProductUI/admin-users-view.js`・`appearance-view.js`。新しいJSファイルなし）へ接続した。カスタムテーマの追加・名前・色・削除、サイトの既定テーマ・モード、POST 0回の下書きプレビュー（取消・ルート移動・401・ログアウト・pagehideで復元）、保存順 サイト→テーマ→プリセット→設問→権限、409／結果不明の明示再送、保存後の外観の取り直し。テーマの読取は編集モードへ入るときだけ。検査は `SEM_FOCUSED_THEME_SETTINGS`（`scripts/theme-settings-browser.cjs`。CIは events ジョブの別ステップ）。CI・実機・人の受入は未実施。

## 招待依頼の送信API（WP23 PR①）

[招待管理者の接続](INVITATION-ADMINISTRATION-CONNECTION.ja.md#招待依頼の送信apiwp23-pr①)。`POST /api/ui/invitations/requests`（通常セッションの全員）を `MapSemEventCreation` の中の `MapSemInvitationWrites`（実認証モードだけ）に追加した。`InvitationRequests` 1行（`Pending`）＋`Audits`（`InvitationRequested`。理由は書かない）を1トランザクションで書き、冪等（`ivq:`）・確認待ち1件（409 `pendingExists`）・ユーザー別5回/分を持つ。通知は書かない（WP25）。**サーバーのみ（UI未接続）**。判断・直接発行・失効・リンク表示はPR④、UIは後続PR。

## 招待依頼の判断と直接発行API（WP23 PR②）

[招待管理者の接続](INVITATION-ADMINISTRATION-CONNECTION.ja.md#招待依頼の判断と直接発行apiwp23-pr②)。`POST /api/ui/administration/invitations/requests/{id}/decision`（許可・拒否）と `POST /api/ui/administration/invitations/direct`（直接発行）を `MapSemInvitationWrites`（実認証モードだけ）に追加した。全体管理者だけ（毎回DB確認）。許可は `Pending` 条件付きUPDATEで二重判断を防ぎ、依頼者を所有者とする招待を1本作る。トークンは乱数＋`JoinService` と同形式のハッシュ＋Data Protectionで、応答・監査・ログへ出さない。冪等（`ivd:`／`ivi:`）、ユーザー別 判断30・直接発行10回/分。通知は書かない（WP25）。**サーバーのみ（UI未接続）**。失効・リンク表示・UIは後続PR。

## 招待の緊急失効API（WP23 PR③）

[招待管理者の接続](INVITATION-ADMINISTRATION-CONNECTION.ja.md#招待の緊急失効apiwp23-pr③)。`POST /api/ui/administration/invitations/{id}/revoke` を `MapSemInvitationWrites`（実認証モードだけ）に追加した。全体管理者だけ（毎回DB確認）。未失効を条件にしたUPDATEで `Invitations` の該当1行（`Disabled`・`RevokedBy`・`RevokedAt`・`RevocationReason`・`ProtectedToken` 空。`TokenHash` は残す）と `Audits` 1行（`InvitationEmergencyRevoked`。理由は書かない）だけを書く。**新規登録だけを拒否し、既存ユーザー（SecurityStamp・Enabled・パスキー・セッション）は失効させない**。冪等（`ivr:`）、ユーザー別30回/分。通知は書かない（WP25）。**サーバーのみ（UI未接続）**。リンク表示・UIは後続PR。

## 招待リンクの表示API（WP23 PR④）

[招待管理者の接続](INVITATION-ADMINISTRATION-CONNECTION.ja.md#招待リンクの表示apiwp23-pr④)。`GET /api/ui/invitations/{id}/link`（本人＝所有者）と `GET /api/ui/administration/invitations/{id}/link`（全体管理者）を `MapSemInvitationWrites` から呼ぶ登録（実認証モードだけ）に追加した。**読取専用**（DB・監査を書かない）。有効なときだけ `{token}` を返し（有効でなければ409、他人・存在しないIDは404、復号失敗は422、`no-store`）、返す値は保存済み `TokenHash` と一致を確認する。流量はIP＝既存の読取政策、ユーザー別30回/分。**サーバーのみ（UI未接続）**。UIは後続PR。

## 本人の招待画面の依頼送信・リンク表示UI（WP23 PR⑤）

[招待管理者の接続](INVITATION-ADMINISTRATION-CONNECTION.ja.md#本人の招待画面の依頼送信リンク表示uiwp23-pr⑤)。`#/invitations/manage` の本人側だけを書込みAPIへ接続した（UIだけの変更。Runtime・Storage・Program.cs・固定mockは変更なし）。依頼フォームは `POST /api/ui/invitations/requests` へ送信し（理由必須・人数1〜5・日数1〜7、400／409 pendingExists／429／500の固定文言、結果不明は同じ操作番号で再送）、有効なリンクは「リンクを表示」を押したときだけ `GET /api/ui/invitations/{id}/link` で取得して表示・コピーする。**管理者側（判断・直接発行・失効・台帳リンク）はPR⑥で接続した（次の節）**。専用検査は `scripts/invitation-write-browser.cjs`（`SEM_FOCUSED_INVITATION_WRITE`、acceptance-browser-events の専用step）。

## 管理者の招待管理UI（WP23 PR⑥）

[招待管理者の接続](INVITATION-ADMINISTRATION-CONNECTION.ja.md#管理者の招待管理uiwp23-pr⑥)。`#/invitations/manage`（全体管理者）と `#/admin/users` の台帳を書込みAPI・リンク表示APIへ接続した（UIだけの変更。Runtime・Storage・Program.cs・固定mockは変更なし。新しいJSファイルなし）。判断（許可＝リンク1つ発行／拒否＋コメント）は `POST .../requests/{id}/decision`、直接発行（目的・人数1〜5・日数1〜7）は `POST .../direct`、緊急失効（理由必須。**新規登録だけを止め、登録済みのユーザーには影響しない**）は `POST .../{id}/revoke`。成功は形式検査済みの200だけで、一覧の再取得は1回。409 `requestDecided`・`alreadyRevoked`・404は最新を再取得して案内し、結果不明（通信断・5xx・形式違いの200）は入力を固定して同じ操作番号で再送する。台帳／発行カードの「リンクを表示」は押したときだけ `GET .../{id}/link` を呼び、読取専用の入力欄の値だけで表示する（PR⑤と同じ扱い。自動再取得の間隔・回数は変えない）。受信箱通知・メールはWP25のため「通知は未接続」の注記を残す。専用検査は `scripts/invitation-admin-write-browser.cjs`（`SEM_FOCUSED_INVITATION_ADMIN_WRITE`、acceptance-browser-events の専用step）。**WP23のUI分（PR⑤⑥）はこれで完了。** 実機・実volume・公開環境・人の受入・通知・招待を使った登録の完了は未実施。

## Push購読の登録API（WP24 PR①）

[Push購読の接続](PUSH-DEVICE-CONNECTION.ja.md#push購読の登録apiwp24-pr①)。`GET /api/ui/push/config`・`POST /api/ui/push/current/status`・`POST /api/ui/push/current` を `MapSemEventCreation` の中の `MapSemPush`（実認証モードだけ・`Program.cs`・migration・`wwwroot` は変更なし）に追加した。**サーバーのみ（UI未接続）**。VAPID公開鍵は環境変数 `SEM_PUSH_VAPID_PUBLIC_KEY`（nistP256の有効点だけ `available:true`）。登録は同endpointの両鍵一致のときだけ再紐付け（endpointだけの移管は409 `binding`）・同じセッションの別行は置換・1利用者20行（409 `limit`）・鍵は目的別Data Protectionで暗号化して固定時間比較。endpoint・鍵・SessionHashは応答・監査・ログへ出さない。専用検査は `tests/Sem.Push.Checks`（CIの `integration-checks-dotnet`）。UI・service worker・解除・開始通知保存・実Push送信・実機確認は未接続・未実施。

## Push購読の解除とrelease（WP24 PR②）

[Push購読の接続](PUSH-DEVICE-CONNECTION.ja.md#push購読の解除とreleasewp24-pr②)。`POST /api/ui/push/current/unregister`（Endpoint・UserId・SecurityStamp・SessionHash 全一致の行だけ削除）と `POST /api/ui/push/current/release`（p256dh・auth の両鍵一致の行だけを所有者・セッションに関係なく削除）を `MapSemPush` に追加した（`Program.cs`・migration・`wwwroot` は変更なし）。**サーバーのみ（UI未接続）**。成功は常に同一の `{state:"unbound"}`（存在を区別させない・冪等）、監査 `PushDeviceUnregistered`／`PushDeviceReleased` は削除時だけ。既存ログアウトが現セッションの端末行だけを削除することを、実APIを呼ぶ検査で固定した。専用検査は `tests/Sem.Push.Checks`。UI・service worker・開始通知保存・実Push送信・実機確認は未接続・未実施。

## 本人の開始通知の保存API（WP24 PR③）

[開始通知の保存](PUSH-DEVICE-CONNECTION.ja.md#本人の開始通知の保存apiwp24-pr③)。`POST /api/ui/events/{id}/notifications/starts/{rowId}`（`{enabled:bool}`→`{enabled, version}`）を `MapSemEventCreation` の中の `MapSemStartNotifications`（実認証モードだけ・`Program.cs`・migration・`wwwroot` は変更なし）に追加した。**サーバーのみ（UI未接続。UIはPR⑤で接続済み）**。可視判定・時刻表は通知の読取と共通化（`NotificationReader.IsVisible`／`LoadTimetableAsync`。読取の挙動は不変）。見えないイベント・不存在・時刻表にないパートは同一の404。行なし＆OFFは行を作らず、ONは `Version=1`＋Armed設定、値違いは条件付きUPDATE（OFFでArmed 2列null）。Push購読が無くても保存でき、監査・ログ・実Push送信はない。検査は `tests/Sem.Push.Checks`。開始通知checkboxの有効化（PR⑤）・解除（PR②）・UI・実機確認は未接続・未実施。

## Push許可UI・service worker・ログイン／ログアウト連携（WP24 PR④）

[Push許可UIの接続](PUSH-DEVICE-CONNECTION.ja.md#push許可uiservice-workerログインログアウト連携wp24-pr④)。通知管理画面の「このブラウザーの通知を有効にする／解除」を PR①②のAPI へ接続した（UI・service workerだけ。サーバーAPI・`Program.cs`・migration・`wwwroot` は変更なし）。許可要求・SW登録（`/push-worker`・scope `/sem-push/`）・購読の生成は**有効化ボタンを押した時だけ**（ページ読込・ログイン・遷移・7.5秒の再取得・イベント選択では呼ばない）。購読の読取（`getRegistration`→`getSubscription`→購読があれば `status`）は画面に入った時と操作直後だけ。ログアウトはサーバーのログアウトの前に `unsubscribe()`（2秒で打ち切り）、ログイン成功後は残った購読を `release`→`unsubscribe`（許可は求めず自動再購読もしない）。service worker（`ProductUI/push-worker.js`）は `push` で固定の汎用文言を表示し `notificationclick` で `/` を開くだけ（payload・キャッシュ・fetchなし）。テストボタンは置かない。検査は `scripts/push-browser.cjs`（`SEM_FOCUSED_PUSH`、CIは `acceptance-browser-progress`）と `tests/Sem.Push.Checks`（SWの配信）。開始通知のチェックボックス（PR⑤）・manifest・実Push送信（WP25）・実機確認は未接続・未実施。

## 本人の開始通知のチェックボックス接続（WP24 PR⑤）

[開始通知checkboxの接続](PUSH-DEVICE-CONNECTION.ja.md#本人の開始通知のチェックボックス接続wp24-pr⑤)。通知管理画面の本人の開始通知のチェックボックスを、PR③の保存API（`{enabled}`→`{enabled, version}`）へ接続した（UIだけ。サーバー・`Program.cs`・migration・`wwwroot` は変更なし）。表示は既存の通知読取の `parts[].enabled` を使い、保存のための新規GETを増やさない。送信中は無効化し、失敗・429・404・競合・通信不能は元へ戻して文言を表示、401はログインへ戻す。通知の予約・配信・実Push送信（WP25）、管理者ルール編集は未接続。実機・公開環境・人の受入は未実施。

## 招待の受信箱通知（WP25 PR①）

[招待管理者の接続](INVITATION-ADMINISTRATION-CONNECTION.ja.md#受信箱通知wp25-pr①)。招待依頼の受信（全体管理者へ）と判断結果（依頼者へ）を、業務確定と同じ `BEGIN IMMEDIATE` Tx内で `Messages` へ書く（`Runtime/InboxNotifications.cs` が唯一の書込み口。**サーバーのみ**・UI変更なし・migration／`Program.cs`／`wwwroot` は変更なし・外部送信なし）。固定文言で理由・コメント・メール・トークンを含めず、Idは `ntf:`＋SHA256先頭60桁で冪等。UIの「通知は未接続です」の文言は PR② で更新した（下記）。検査は `tests/Sem.EventAdmin.Checks`（ローカル）と `scripts/authentication-source-checks.py`。ブラウザー・実機・人の受入は未実施。

[招待管理者の接続](INVITATION-ADMINISTRATION-CONNECTION.ja.md#通知文言の更新wp25-pr②uiのみ)。招待画面・管理画面の「通知は未接続です」を、受信箱への通知という実挙動の文言へ更新した（**UIの文言だけ**・新規JSなし・サーバー／migration／`Program.cs`／`wwwroot` は変更なし）。直接発行は通知を作らない旨を述べ、Push・メール・既読・到達は保証しない。検査は `scripts/authentication-source-checks.py` と招待のブラウザー検査（`invitation-write-browser.cjs`・`invitation-admin-write-browser.cjs`）。

## 管理者の任意通知API（WP25 PR③）

[任意通知の接続](MANUAL-NOTIFICATION-CONNECTION.ja.md)。`POST /api/ui/events/{id}/notifications/manual/preview`（宛先人数）・`POST /api/ui/events/{id}/notifications/manual`（送信）・`GET /api/ui/events/{id}/notifications/manual`（履歴）を `MapSemEventCreation` の中の `MapSemManualNotifications`（実認証モードだけ）に追加した（**サーバーのみ**・UI／`wwwroot`／`Program.cs`／migrationは変更なし）。全体管理者または担当管理者だけ（毎回DB確認・非担当は404）。宛先は現在の参加登録者のうち有効・メール確認済み（送信者本人も参加登録者なら含める＝仮判断）、受信箱（`Messages`）だけでPush・メールは送らない。1Tx（操作1行＋宛先行＋受信箱＋監査）で、`requestId` による冪等・Tx失敗で全巻き戻し。監査は種別とイベントIDだけ。宛先は最大1000人（`InboxNotifications` の既定200は他通知のまま）。検査は `tests/Sem.EventAdmin.Checks`（`ManualNotificationChecks`・ローカル）と `scripts/authentication-source-checks.py`。UIは[PR④](#管理者の任意通知uiwp25-pr④)で接続した。実機・人の受入は未実施。

## 管理者の任意通知UI（WP25 PR④）

[任意通知の接続（UI節）](MANUAL-NOTIFICATION-CONNECTION.ja.md#ui接続wp25-pr④)。イベント詳細の「参加者への通知」タブ（管理者だけ。mockの `data-ops-tab="messages"`）の入力（件名80字・本文2000字）・確認モーダル（宛先人数をプレビューAPIで取得して表示）・送信・送信履歴を、PR③の3APIへ接続した（UIだけの変更。`ProductUI/event-view.js` の既存モジュールへ拡張し、新しいJSファイル・Runtime・Storage・`Program.cs`・migration・固定mockの変更なし）。`requestId` はクライアントで生成し、結果不明の再試行だけ同じ値で再送する。失敗（400／404／409／429／通信不能／形式違い）は日本語で案内して入力を残し、401は既存の失効処理。成功は履歴へ応答から即時反映する。履歴GETはタブを最初に開いたとき1回だけ（定期再取得に入れない）。**受信箱へ届けるだけで、Push通知・メールは送らず、既読・到達は保証しない**とUIにも明記し、予約通知（開催・準備）は「未接続」と明示する。専用検査は `scripts/manual-notification-browser.cjs`（`SEM_FOCUSED_MANUAL_NOTIFY`、`acceptance-browser-focused` の専用step）。実機・受信箱への実到達・人の受入は未実施。

## Push配信（WP25 PR⑤）

[Push配信の接続](PUSH-DELIVERY-CONNECTION.ja.md)。**サーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない）。`IPushSender`（`DisabledPushSender`／`HttpPushSender`＝VAPID ES256・payloadなし・リダイレクト不追従・SSRF遮断）、`NotificationWorker`（`AddSemEventReads` の中だけで登録。30秒周期・claim50・送信20並列・試行5回・バックオフ1／5／15／60分）、任意通知の受付（`ManualPushPlanner`。Activation がONのときだけ送信Tx内で Admission・Preparation・Delivery を作る＝ON前の通知は遡及して送らない）。送信直前に利用者・SecurityStamp・セッション・可視性・Epoch・期限を再確認する。設定は `SEM_PUSH_VAPID_PRIVATE_KEY_FILE`・`SEM_PUSH_VAPID_SUBJECT`・既存の `SEM_PUSH_VAPID_PUBLIC_KEY`（無ければ NotConfigured＝成功にしない）。専用検査は `tests/Sem.Notification.Checks`（`integration-checks` の専用step・2分上限）。**Activation をONにする手段は全体管理者のアプリ内API（[任意通知Pushの全体スイッチ](MANUAL-PUSH-ACTIVATION-CONNECTION.ja.md)。UIは次のPR）**。UIの「Push通知は送りません」等の文言は次のPRで更新する。実VAPID鍵・実送信・実端末到達はユーザー作業。

## 管理ルールの保存API（WP25 PR⑥）

[管理ルールの接続](PUSH-RULE-CONNECTION.ja.md)。**サーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない）。`POST /api/ui/events/{id}/notifications/rules/{kind}`（`opening`／`preparation`。本文 `{enabled, expectedVersion}`）で休眠テーブル `EventPushRules` を書く。権限は全体管理者または担当管理者（Tx内で再確認）。新規ルールはOFF（行なし）。ONで Armed を設定し、遡及送信しない。読取は既存の `GET /api/ui/events/{id}/notifications` の `rules[].version` を使い、新規GETは増やさない。UIは次のPR⑦。

## 管理ルールのON/OFF UI（WP25 PR⑦）

[管理ルールのUI接続](PUSH-RULE-CONNECTION.ja.md#ui接続wp25-pr⑦)。**UIだけ**（`ProductUI/notification-view.js` の `saveRule`・`event-view.js` の文言。新規JS・サーバー・`wwwroot`・`Program.cs`・migrationは変更しない）。通知管理の選択イベントで、管理者だけに開催通知・準備通知のチェックを出し、`POST …/notifications/rules/{opening|preparation}`（`{enabled, expectedVersion}`）へ保存する。保存中は無効化、失敗・競合・429・404・形式不正は元へ戻し、401はログインへ。ONにした時点以降の予定だけが対象（過去は送らない）、Pushは端末登録・全体設定ONの場合だけで到達は保証しない旨を明示し、保存と配信（PR⑧で接続）を区別する。あわせてイベント詳細の任意通知タブとPush画面の古い文言（「Push通知は送りません」「Push配信はまだ接続していません」）を実挙動へ更新。検査：`SEM_FOCUSED_NOTIFICATIONS`・`SEM_FOCUSED_MANUAL_NOTIFY`。

## 予約と開催・準備通知（WP25 PR⑧）

[Push配信の接続](PUSH-DELIVERY-CONNECTION.ja.md#予約と開催準備通知wp25-pr⑧)。**サーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない）。管理ルール（開催通知・準備通知）がONのイベントについて、`NotificationWorker.RunOnceAsync` の周期で予約（`NotificationScheduleStates`／`NotificationReservations`）を照合し（開催通知＝開場〔なければ開始〕の120分前、準備通知＝直前パートの実開始の記録が起点・直前が無ければ準備開始の10分前。ONにした時点以降の予定だけで、有効化前は遡及しない。OFFで予約・未送信の配信を取消）、Due の予約を受信対象の有効な端末ごとの `EventPushDelivery` へ展開して、任意通知と同じ claim／lease／送信直前の再確認／確定で送る。送信は `IPushSender` の背後だけで、VAPID設定が無い間は成功扱いにしない（任意通知の Activation には依らない）。UIの旧文言「配信は順次接続中です」は、WP25のUI文言更新PR（UIのみ）で実挙動に合わせて更新した。検査：`tests/Sem.Notification.Checks/SchedulerChecks.cs`。

## 本人の開始通知の配信（WP25 PR⑨）

[Push配信の接続](PUSH-DELIVERY-CONNECTION.ja.md#本人の開始通知の配信pr⑨)。**サーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない）。本人が `PartStartPreference` をONにしたパートの実開始（進行の実開始の記録。予定時刻ではない）を、`NotificationWorker.RunOnceAsync` の周期（PR⑧の照合の直後）で照合し、ONにした時点（`ArmedAt`／`ArmedProgressVersion`）より後の実開始だけ、**本人の**有効な端末ごとの `EventPushDelivery`（`Kind=PartStart`・期限は実開始＋5分）へ展開して、PR⑤⑧と同じ claim／lease／送信直前の再確認／確定で送る。OFF・パート削除・実開始の変更で未送信を取消。送信は `IPushSender` の背後だけ（VAPID未設定の間は成功扱いにしない）。UIの文言は未更新（次のUI PRで更新が必要）。検査は `tests/Sem.Notification.Checks/StartDeliveryChecks.cs`。実Push送信・実端末への到達は未確認。

## 登録・解除メールのoutboxと送信（WP25 PR⑩）

[登録・解除メールの接続](BUSINESS-MAIL-CONNECTION.ja.md)。**サーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない）。演奏登録（`EventEntryService`）と管理者の解除（`EventReleaseService`）が確定する**同じ BEGIN IMMEDIATE のトランザクション内**で、休眠していた `BusinessNotifications`（`Id`＝`RegistrationOperation.Id`・`Kind`＝`Register`／`Release`）へ本人宛の1通を積む（`BusinessMailOutbox`。実際に状態が変わった操作だけ・再送・already・全件拒否・観覧は積まない・宛先は有効かつメール確認済みの本人・解除は理由つき）。宛先・イベント名・日時・理由・曲とパートの行は Data Protection（`SEM.BusinessMail.v1`）で保護して保存し、`NotificationWorker.RunOnceAsync` の周期の末尾で claim／lease／送信直前の再確認（利用者・宛先メール・操作）／確定を行い `ISemEmailSender` へ送る（Accepted＝`Sent`／NotConfigured＝成功にせず `Pending` のまま24時間で打切り／Transient＝1・5・15・60分後・5回で `Failed`／Permanent＝`Failed`。Message-ID は再試行でも一定）。検査は偽の送信器・loopbackの偽SMTPだけで、**Brevo SMTP資格情報・送信ドメイン・実メールの到達確認はユーザー作業（未実施）**。UIの文言（メールは送らない等）は未更新。

## 管理者向け日次ダイジェスト（WP25 PR⑪）

[管理者向け日次ダイジェストの接続](DAILY-DIGEST-CONNECTION.ja.md)。**サーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない）。休眠していた `DailyDigestRuns`／`DailyDigestMails`（`Day`×`UserId` で一意）を使い、送信日（前日の翌日）の 08:00 JST 以降の最初の `NotificationWorker` の周期で、**前日（JST）に確定した演奏登録・解除の件数**（`RegistrationOperations`。成功分だけ・イベント別）を、全体管理者と担当管理者（管理できるイベントの分だけ・0件は送らない）へ1日1通作る（BEGIN IMMEDIATEで並列でも重複しない・過去の日は遡って作らない）。送信は登録・解除メールと同じ claim／lease／送信直前の再確認（期限・有効かつメール確認済み・管理者のまま・件数が残っている）／確定で `ISemEmailSender` へ（SMTP未設定は成功にせず期限で `Failed`＝`Expired`・Transient は1・5・15・60分後で5回まで・Message-ID一定）。氏名・メール・曲名は含めず、送信行に payload 列は無いため本文は送信時に組み立てる。**仮判断**：文面は固定（mockは「当日・曲・参加者ごと」の一文のみで本仕様と異なる）。**要確認：オプトアウトの列が必要ならmigration**。検査は偽の送信器・FakeClock・一時SQLiteだけで、**Brevo SMTP資格情報・実メールの到達確認はユーザー作業（未実施）**。

## 任意通知Pushの全体スイッチAPI（WP25 PR⑩）

[任意通知Pushの全体スイッチの接続](MANUAL-PUSH-ACTIVATION-CONNECTION.ja.md)。**サーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない。UIは次のPR⑪）。`GET／POST /api/ui/admin/manual-push` を `MapSemEventCreation` の中の `MapSemManualPushActivation`（実認証モードだけ）に追加した。全体管理者だけ（毎回DB確認・Tx内で再確認。全体管理者以外は404）。`ManualNotificationPushActivation`（行なし＝OFF・Epoch 0）を、値が変わる遷移だけ新しいEpochで更新し（行なし→ON＝1、`WHERE Epoch=期待値` の条件付きUPDATEでEpoch+1）、同値の要求は書かない（操作行 `ManualNotificationPushActivationOperation` だけ保存）。`expectedEpoch` 不一致は409 `version`（現在値は返さない）、`operationId` の冪等（同一再送は保存済みの結果・内容違い／別操作者は409 `operationId`）、監査は `ManualPushActivationEnabled`／`ManualPushActivationDisabled`（変更があった遷移だけ・種別とsiteのみ）。`senderConfigured` は送信器が有効かの真偽だけ。OFFで未送信のPushは次の周期で止まり再ONでも遡及しない（**送信中の最大数件は止まらない可能性**）。検査は `tests/Sem.EventAdmin.Checks/ManualPushActivationChecks.cs`・`tests/Sem.Notification.Checks/WorkerChecks.cs`（`SwitchApiAsync`）・`scripts/authentication-source-checks.py`（ローカル）。実VAPID鍵・実Push・実端末への到達は未確認（ユーザー作業）。
> **廃止（VAPIDの有無で決まる方式へ変更）**：この節の全体スイッチ（API・画面）は廃止した。現行は [サービス全体のPush配信（VAPIDの有無）](MANUAL-PUSH-ACTIVATION-CONNECTION.ja.md) を参照。

## 任意通知Pushの全体スイッチUI（WP25 PR⑪）

[任意通知Pushの全体スイッチの接続（UI節）](MANUAL-PUSH-ACTIVATION-CONNECTION.ja.md)。**UIだけ**（`ProductUI/admin-users-view.js` の拡張と `authentication.js` の読取1行。新規JS・サーバー・`wwwroot`・`Program.cs`・migrationは変更しない）。サービス管理（`#/admin/users`。全体管理者のみ）の「サイトの基本設定」の直後に「任意通知のPush配信」区画を足し、`GET／POST /api/ui/admin/manual-push` でON／OFFできる。編集モードの下書き→「変更を保存」で、保存順は**サイト設定→Push配信→テーマ→プリセット→プロフィールの追加設問→権限**。ONにする保存の前に画面内の確認文（`confirm()` は使わない）、`senderConfigured=false` は「送信設定（VAPID）が未設定のため、ONでも送られません。」の注意、OFFの注意書き（再ONでも止めた分は送られない・送信中の数件は止まらない場合がある）を常に表示する。失敗（400・403・404・409 `version`／`operationId`・429・通信断・形式違い）は下書きを保ったままその場に示し、成功と表示しない。検査は `scripts/service-settings-browser.cjs` の節「任意通知のPush配信（全体スイッチ）」（`SEM_FOCUSED_SERVICE_SETTINGS=1`。ローカル）と `scripts/authentication-source-checks.py`。実VAPID鍵・実Push・実端末への到達は未確認（ユーザー作業）。
> **廃止（VAPIDの有無で決まる方式へ変更）**：この節の全体スイッチ（API・画面）は廃止した。現行は [サービス全体のPush配信（VAPIDの有無）](MANUAL-PUSH-ACTIVATION-CONNECTION.ja.md) を参照。

## 通知オプトアウト（利用者側）

[通知オプトアウトの接続](NOTIFICATION-OPTOUT-CONNECTION.ja.md)。**migrationなし・新規JSなし・`wwwroot`・`Program.cs` 不変**（#293 の `UserNotificationPreferences` を使う）。`GET /api/ui/notifications` に `manualPush:{optedOut,version}`・`dailyDigest:{optedOut}|null`（受信対象の全体管理者・担当管理者だけ非null）を追加し、`POST /api/ui/notification-preferences` {expectedVersion, manualPushOptedOut, dailyDigestOptedOut}（`MapSemEventCreation` 内。実認証モードだけ）で保存する。行なし＝両方受け取る（版0）・同じ版で2項目を管理・`BEGIN IMMEDIATE`＋版の条件付きUPDATE＋行数確認（409 `version`）・監査は種別と `self` だけ・IP＋ユーザー別（30回/分）の流量制限。配信は、任意通知Pushを受付で端末0（`OptedOut`）・送信直前に `Suppressed/OptedOut`、日次ダイジェストを `Cancelled/OptedOut`（スキップとして記録し送った扱いにしない）とし、受信箱は影響させない。UIは `ProductUI/notification-view.js` の「通知の受け取り設定」（下書き方式・失敗でも下書きを保つ・日次ダイジェストは受信対象だけ表示）。検査は `NotificationPreferenceChecks`・`WorkerChecks`・`DailyDigestChecks`・`scripts/notification-browser.cjs`（`SEM_FOCUSED_NOTIFICATIONS=1`）・静的検査。`PushMode=Forced` は後続PR。

## 通知ごとのPush指定と強制送信

[通知ごとのPush指定と強制送信の接続](MANUAL-PUSH-MODE-CONNECTION.ja.md)。**migrationなし・新規JSなし・`wwwroot`・`Program.cs` 不変**（#293 の `PushMode`／`ForceReason` 列を使う）。作成APIの本文に `pushMode`（`off`／`on`／`force`。省略＝`on`）・`forceReason`（forceのとき必須・1〜200字）を追加し、応答と送信履歴に `pushMode`・`pushAdmitted` を追加した。強制は全体管理者・担当管理者だけ（保存Tx内で再確認）・1管理者あたり24時間に3回まで（超過は429 `forceLimit`。再送は数えない）・理由は操作行だけに保存して監査へ入れない。配信優先は 全体スイッチ → Off → 期限 → 利用者 → オプトアウト（強制かつ強制者が送信時点でも権限ありなら無視）→ 端末 → VAPID。強制でも端末・通知許可が無ければ送れず、成功扱いにしない。UIは「参加者への通知」にPush指定（オフ／オン／強制）・強制のときだけ理由と注意文・全体スイッチOFFの表示（全体管理者だけ既存GETを読む）・履歴のPush列を追加。集中ブラウザー検査は `SEM_FOCUSED_MANUAL_NOTIFY=1`。

## 送信記録の保持日数による削除

[送信記録の保持日数による削除](NOTIFICATION-RETENTION-CONNECTION.ja.md)。**サーバーのみ（migration・新規JS・`wwwroot`・`Program.cs` 不変）**。`NotificationWorker.Retention.cs` が `ServiceSettings.DeliveryRetentionDays` を読み、完了して期限が過ぎた配信行（`EventPushDeliveries`／`ManualNotificationPushDeliveries`／`BusinessNotifications`／`DailyDigestMails`）を1時間に1回・各表500件まで行ごと削除する。操作・受付・予約・`DailyDigestRuns`・監査は消さない。設定の保存API／UIは後続PR。

## 送信記録の保持日数の欄（UI）

[ユーザー管理の接続](ADMIN-USERS-CONNECTION.ja.md#送信記録の保持日数-deliveryretentiondaysサーバーとuiの欄)。**UIだけ**（`ProductUI/admin-users-view.js` の拡張。新規JS・サーバー・migration・`wwwroot` 不変）。サービス管理の「サイトの基本設定」区画の末尾へ、固定mockの骨格の後ろに1つの塊（`#site-retention`）として保持日数の数値入力を足し、既存のサイト設定保存へ含める（値が変わったときだけ項目を送る）。値が元より小さくなる保存（-1＝無制限から有限値を含む）は画面内の確認文を挟む。整数以外・-2以下・`int` 上限超は送らずエラー表示。#301 の `readSiteSettings` の応答検査の条件式の誤りも直した。検査：`scripts/service-settings-browser.cjs` の節「送信記録の保持日数の欄」、`scripts/authentication-source-checks.py` のピン。

## メールなしログイン（サーバー）

[メールなしログイン：サーバー](../auth/EMAILLESS-LOGIN-SERVER.ja.md)。**サーバーのみ（PR①。migration・`ProductUI`・`wwwroot` 不変）**。`POST /api/auth/passkey-options`（空の `{}`・`allowCredentials` 空・ユーザー非依存）を追加し、送信は既存の `login` を使う。試行台帳の容量・流量の区画をメール指定と分けた。UI（conditional UI）は下のPR②。実機・実ブラウザーでの確認は未実施のため、順6の「後続要求」は人の受入まで未達のまま。

## メールなしログイン（conditional UI）

[メールなしログインの画面接続](EMAILLESS-LOGIN-CONNECTION.ja.md)。**製品UIのJSだけ（PR②。`ProductUI/authentication.js`。新規JS・サーバー・migration・`wwwroot`・DOM・文言は不変）**。ログイン画面の表示中、`isConditionalMediationAvailable()` が真なら `passkey-options`（`{}`）を取り、メール欄の候補を `mediation:'conditional'` で待機し、選ばれた署名を既存の `login` へ送る。従来のボタン・画面遷移・非表示・期限で中断する。429・通信失敗・取消は静かに扱う。明示ボタン・端末の目印は無し。検査：`scripts/product-authentication-browser.cjs` 末尾の区画（CDP仮想認証器。候補UIの操作は代替）、`scripts/authentication-source-checks.py` のピン。

## メールなしログイン（過去ログインの自動確認）

[メールなしログインの画面接続](EMAILLESS-LOGIN-CONNECTION.ja.md)の「過去ログインの自動確認（PR③）」。**製品UIのJSだけ（`ProductUI/authentication.js`。新規JS・サーバー・migration・`wwwroot`・DOM・文言は不変）**。判断Q13（過去にログインできていればそのままパスキー確認、できなければメール入力）。このブラウザーで成功したことを示す固定値 `'1'` のlocalStorage 1件（`sem.passkey-hint`。メール・ID・資格情報IDを含まない。認証・権限・セッションの根拠にしないヒント）が目印で、あればログイン画面の表示時に `passkey-options`（`{}`）→通常の `navigator.credentials.get` を自動で1回開始し、既存の `login` へ送る。取消・失敗・タイムアウト・429・サーバー拒否ではメール入力へ戻してフォーカスを当てる。目印は成功で立て、ログアウト・自動確認の不成功で消す。検査：`scripts/product-authentication-browser.cjs` 末尾の区画（CDP仮想認証器）、`scripts/authentication-source-checks.py` のピン。


## 日次バックアップの実行時刻設定（サーバー。バックアップPR3）

[日次バックアップの実行時刻設定の接続](BACKUP-SCHEDULE-CONNECTION.ja.md)（設計：[日次バックアップ設計書](../runtime/DAILY-BACKUP-DESIGN.ja.md) 4章・14章PR3）。**サーバーのみ**（UI・`wwwroot`・`Program.cs` は変更しない。画面はPR6で、採用mockに画面が無いため利用者と置き場所を決めてから）。新しい表 `BackupSchedules`（唯一の行 Id=1。`TimeOfDayMinutesJst`＝0〜1439のCHECK・`Version`・`UpdatedAt`・`UpdatedBy`）をmigration `AddBackupSchedule` で追加（`/sem-migration` の手順。差分は `model-provenance.json` の `postBaselineChanges`。既存DBへ行は作らない＝行なしは既定の 03:30 JST・版0）。`GET／POST /api/ui/admin/backup-schedule` を `MapSemEventCreation` の中の `MapSemBackupSchedule`（実認証モードだけ・demoに無い）に追加した。全体管理者だけ（毎回DB確認。担当管理者・一般は403）。入力は `{operationId, expectedVersion, timeOfDayMinutesJst}`（0〜1439の整数。範囲外・小数・文字列・余分・欠落は400固定語）。保存は `BEGIN IMMEDIATE`・`expectedVersion` 不一致は409 `version`・`operationId` の冪等（監査行のId。操作者ごと。同じ操作者で内容違いは409 `operationId`）。監査は `BackupScheduleChanged`（EntityId=`backup`・`Detail`＝「03:30→04:15（JST）」の時刻の前後だけ）。**この設定はまだ何も読まれない**（自動実行 `BackupWorker` はPR4、作成部品はPR1）。検査は `tests/Sem.Storage.Checks`（新規migration）・`tests/Sem.EventAdmin.Checks/BackupScheduleChecks.cs`・`scripts/storage-source-checks.py`・`scripts/authentication-source-checks.py`（ローカル）。実機・実volumeでの確認は未実施（ユーザー作業）。

## 手動バックアップAPI（サーバー。バックアップPR5）

[手動バックアップAPIの接続](BACKUP-MANUAL-CONNECTION.ja.md)（設計：[日次バックアップ設計書](../runtime/DAILY-BACKUP-DESIGN.ja.md) 8章・14章PR5）。**サーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない。画面はPR6で、採用mockに画面が無いため利用者と置き場所を決めてから）。`GET／POST /api/ui/admin/backup-runs` を `MapSemEventCreation` の中の `MapSemBackupManual`（実認証モードだけ・demoに無い）に追加した。全体管理者だけ（毎回DB確認。担当管理者・一般は403）。POSTは `{operationId}` だけ。単一実行（実行中の別操作は409 `busy`、同じ操作者・同じ操作番号は同じ実行へ合流）・記録済みの再送は再実行せず結果を返す・手動の受理から10分は429 `cooldown`（全体共通。再起動後も監査から復元）・保存先を他が使用中（`backup.lock`）は409 `busy`（記録せずクールダウンも消費しない）。実行は要求の寿命から切り離し、完了を5秒待っても終わらなければ202 `running`（結果はGET）。成功（200 `ok`）は検証済み（`verified.json`まで）のときだけで、失敗は固定語の段階（`space`／`copy`／`verify`／`mark`／`cancelled`／`unavailable`／`failed`）を500／503で返す。実行部 `IBackupManualExecutor` は未登録＝503 `disabled`（`Program.cs` への登録は自動実行PR4）。監査は `BackupManualRun`（EntityId=`backup`・`Detail`＝結果の固定語だけ）。検査は `tests/Sem.EventAdmin.Checks/BackupManualChecks.cs`（合成の実行部＋一時ディレクトリの実 `BackupRunner`）・`scripts/authentication-source-checks.py`（ローカル）。実機・実volumeでの確認は未実施（ユーザー作業）。

## 日次バックアップの自動実行（サーバー。バックアップPR4）

[自動実行ワーカーの実装記録](../runtime/DAILY-BACKUP-PR4.ja.md)（設計：[日次バックアップ設計書](../runtime/DAILY-BACKUP-DESIGN.ja.md) 3章・4.4・14章PR4）。**サーバーのみ**（UI・`wwwroot`・migrationは変更しない）。`BackupWorker`（`BackgroundService`）が60秒ごとに、`BackupSchedules` の時刻（行なしは 03:30 JST。毎周期DBから読み直し）に達し、その JST 日付の検証済みの自動コピーが無ければ `BackupRunner` を自動種別で実行する（保持込み。取りこぼしは起動5分後以降に当日分だけ・失敗後は30分あけて再試行・`busy` は失敗に数えない）。`Program.cs` は `ProductSettings.Load` の直後に `BackupSettings.Load`、実認証ブロックの中で `AddSemBackup` を呼ぶ：`SEM_BACKUP_DIRECTORY` が明示されたときだけ、同じ `BackupRunner` から手動APIの実行部（PR5の `disabled` が解ける）・自動の実行部・ワーカーを登録する（未設定・demo では何も登録しない）。`failed-attempts-limit`（残骸3件で作成を止める）を `BackupRunner` に追加した。検査は `tests/Sem.EventAdmin.Checks/BackupWorkerChecks.cs`・`scripts/authentication-source-checks.py`（ローカル）。実機・実volume・実時間の運用は未実施（ユーザー作業）。

## 日次バックアップの管理画面（UI。バックアップPR6）

[日次バックアップの管理画面の接続](BACKUP-SCREEN-CONNECTION.ja.md)（設計：[日次バックアップ設計書](../runtime/DAILY-BACKUP-DESIGN.ja.md) 8.5・14章PR6）。イベント詳細の運営タブ「バックアップ」（mockに無い追加。`wwwroot` は変更しない）から、時刻設定（全体管理者のみ）・手動実行（全体管理者・担当管理者）を既存APIへ接続する。バックアップ先が未構成・権限なしのときはタブを出さない。**保管中の一覧・自動バックアップの結果・復元・削除・自動の停止は含まない**（一覧のAPIは追加済み・画面は別PR）。検査：`scripts/backup-screen-browser.cjs`（`SEM_FOCUSED_BACKUP_SCREEN=1`。ローカルの合成HTTPSのみ。CI・実機・実volumeは未実施）。

[イベント単位ロールバックの画面の接続](EVENT-ROLLBACK-SCREEN-CONNECTION.ja.md)（T57 PR④。設計：[バックアップ・ロールバック設計](../runtime/EVENT-BACKUP-ROLLBACK-DESIGN.ja.md) 12・13章）。運営タブ「バックアップ」の末尾に区画「このイベントのスナップショット」（一覧・理由つき手動取得・影響の確認・全員チェック・パスキー再認証つき実行・通知状況）を足す。`wwwroot` は変更しない。実行系の404は「無効」と表示する。集中検査 `SEM_FOCUSED_EVENT_ROLLBACK`。

## 日次バックアップの保管一覧API（サーバーのみ。画面は別PR）

[保管一覧の読取APIの接続](BACKUP-LIST-CONNECTION.ja.md)。`GET /api/ui/admin/backups`（全体管理者・担当管理者。GETだけ・削除復元なし）が、保管中のコピーの一覧（種類・時刻・検証済みか・サイズ。名前・パスは出さず、リンク・形式外は辿らない。走査5000件・一覧100件の上限）と自動バックアップの最後の成功／失敗（状態ファイルの固定語）を返す。次回の自動実行は全体管理者にだけ含める。専用の読取窓 `sem-backup-state`（`sem-event-read` を消費しない）。画面接続（[BACKUP-SCREEN-CONNECTION](BACKUP-SCREEN-CONNECTION.ja.md) の「未接続」の解消）は別PR。検査：`tests/Sem.EventAdmin.Checks/BackupListChecks.cs`（ローカル。CI・実機・実volumeは未実施）。

[サービス設定の自動バックアップの接続](SERVICE-SETTINGS-BACKUP-CONNECTION.ja.md)。サービス管理の設定（共通設定・イベントプリセット・通知・メール文面・メール送信設定・バックアップ時刻）を保存するたびに、設定の表だけをJSONで `settings-*` へ自動保管する（DBへの書込み文を見て検知・5秒まとめて1件・同内容は積まない・メールのパスワードは書かない）。作成から7日を超えたものだけを消し、件数の上限はない（自動・手動・更新前・復元前・イベント単位には触れない）。`GET /api/ui/admin/service-settings-backups`（全体管理者のみ）と一覧表示、さらに選んだ時点へ戻す機能（試算 `GET …/{id}/preview`・実行 `POST …/restore`。戻す前の状態も保管・1トランザクション・SMTP設定は戻さない）。migration不要。検査：Hosting.Checks／EventAdmin.Checks `ServiceSettingsBackupChecks`・`SEM_FOCUSED_BACKUP_SCREEN`（ローカル。CI・実機・実volumeは未実施）。

## 管理者による代理登録・代理の回答更新（設計＋サーバーAPIを実装済み。UIは検索・現状表示まで接続）

[代理登録・代理の回答更新の設計書](PROXY-REGISTRATION-DESIGN.ja.md)。イベント管理の新タブ（mockに無い追加のため利用者の承認が前提）で、パートの登録・削除と設問回答の更新を管理者が代行するための設計と、利用者への確認事項（Q）。画面（UI）は未実装。

[代理登録の対象者の検索・現状読取の接続](PROXY-SUBJECT-READ-CONNECTION.ja.md)（設計書6.3のPR②）。`POST /api/ui/events/{id}/proxy/subjects/search`・`POST /api/ui/events/{id}/proxy/subject` を、既存の `MapSemEventOverview` の登録（実認証モードだけ）に追加した。**読み取りのみ**（代理の登録・回答更新・通知・画面は後続PR）。全体管理者または当該イベントの担当管理者だけが使え、担当外・不明は同じ404。メールは返さず、現状読取は回答を返すため閲覧の監査（`ProxySubjectViewed`）を残す。新migrationなし。

[代理登録APIの接続](PROXY-REGISTRATION-CONNECTION.ja.md)（設計書6.3のPR③）。`POST /api/ui/events/{id}/proxy/registrations` を、同じ `MapSemEventOverview` の登録（実認証モードだけ）に追加した。全体管理者または当該イベントの担当管理者が、対象者に代わってパートを登録する（曲数・人数・先着・兼務の通常規則は回避させない）。**本人へのメール通知は同一トランザクションで必ず積み（省略する経路なし）、積めなければ409 `notifyUnavailable` で何も保存しない**。メールに変更者の表示名・操作日時・種別を示し、理由は出さない。監査は新Action（`SongPartRegisteredByProxy`・`SpectatorConvertedByProxy`）。新migrationなし。本人への画面表示・UIは後続PR。

[代理の回答更新APIの接続](PROXY-REGISTRATION-CONNECTION.ja.md#post-apiuieventsidproxyanswerspr④代理の回答更新)（設計書6.3のPR④）。`POST /api/ui/events/{id}/proxy/answers` を同じ登録（実認証モードだけ）に追加した。全体管理者または担当管理者が、対象者の設問回答を本人と同じ規則（Custom中のみ・有効な設問・YES/NO・必須・参加者）で更新する。設問ごとの `expectedAt` が1つでも現在と違えば409 `answerChanged` で何も保存しない。値が変わったときは本人宛メール（`Kind=Answers`）を同一トランザクションで必ず積み、積めなければ409 `notifyUnavailable`。監査は新Action `EventAnswersUpdatedByProxy`（YES/NOの前後・自由記述は「更新」だけ・対象者の表示名）。新migration `AddProxyAnswersNotificationKind`（`BusinessNotifications.Kind` のCHECKへ `Answers`。[保存基盤](../storage/FOUNDATION.ja.md)）。本人への画面表示・UIは後続PR。

[本人への表示の接続](PROXY-REGISTRATION-CONNECTION.ja.md#本人への表示pr⑤)（設計書6.3のPR⑤）。イベント詳細の既存読取（`GET /api/ui/events/{id}`）の末尾へ `proxyChanges`（種別・日時・変更者の表示名。最大3件。理由・回答値は出さない）を追加し、「YOUR ENTRY」へ読取専用の注意書きを製品側JSだけで出す（追加の要求・migrationなし。`wwwroot`不変）。

**【T28 PR28-4で廃止：画面はタイムテーブルの「代理で操作」へ移った。以下は当時の接続の記録】** [代理登録UIの第1段の接続](PROXY-UI-SEARCH-CONNECTION.ja.md)（設計書6.3のPR⑥）。イベント詳細の運営タブ列の末尾へ「代理登録」タブ（mockに無い追加。`wwwroot` は変更しない）を製品側 `ProductUI/event-view.js` だけで足し、対象者の検索（`proxy/subjects/search`）と選択した対象者の現状（`proxy/subject`。登録パート・設問回答）を**読み取り専用**で表示する。読むのは検索・候補選択・「最新を取得」のときだけ（開く・開き直し・定期再取得では読まない）。サーバー・migrationは変更なし。登録・削除・回答の更新の操作はPR⑦・⑧。集中検査は `SEM_FOCUSED_PROXY_UI`（`scripts/proxy-ui-browser.cjs`）。CI・実機・実メール・人の受入は未確認。

**【T28 PR28-4で廃止：画面はタイムテーブルの「代理で操作」へ移った。以下は当時の接続の記録】** [代理登録UIの第2段の接続](PROXY-UI-REGISTER-CONNECTION.ja.md)（設計書6.3のPR⑦）。選んだ対象者の現状に「＋ パートを代理登録」「削除」を足し、既存の製品ダイアログで理由（必須）を入れて送る。登録は `proxy/registrations`（本人へ通知が強制され、積めなければ409 `notifyUnavailable` で何も保存しない）、削除は既存の `/releases`。成功は応答を検査してから表示し、一部だけ・0件・すでに解除済みは成功に見せず、結果不明（通信失敗・5xx・形式違いの200）は入力を固定して同じ操作番号・同じ内容でだけ再送する。送信中の二重送信・閉じる操作を防ぐ。サーバー・`wwwroot`・migrationは変更なし。回答の更新はPR⑧。集中検査は `SEM_FOCUSED_PROXY_UI_REGISTER`（`scripts/proxy-ui-register-browser.cjs`）。CI・実機・実メール・人の受入は未確認。

**【T28 PR28-4で廃止：画面はタイムテーブルの「代理で操作」へ移った。以下は当時の接続の記録】** [代理登録UIの第3段の接続](PROXY-UI-ANSWERS-CONNECTION.ja.md)（設計書6.3のPR⑧）。現状の「設問への回答」に「回答を変更」を足し、下書き（YES/NO・自由記述。メモリだけ）→確認ダイアログ（変更前→変更後の差分。自由記述は確認画面にだけ）→理由（必須）→送信の流れで `proxy/answers` へ接続する。送るのは変更した設問だけで、各設問へ現状読取の `updatedAt` を `expectedAt` として付ける。409 `answerChanged` は最新を取得し直して差分を再確認させ（黙って上書きしない）、結果不明は登録・削除と同じ規則（同じ操作番号・同じ内容・入力固定）。全件変更のときだけtoast、changed=0は「変更はありません」。対象者の切替・「最新を取得」は、下書きがあれば破棄の確認を挟む（設計書2.4）。サーバー・`wwwroot`・migrationは変更なし。集中検査は `SEM_FOCUSED_PROXY_UI_ANSWERS`（`scripts/proxy-ui-answers-browser.cjs`）。CI・実機・実メール・人の受入は未確認。

[代理で操作（タイムテーブル）の接続](PROXY-TIMETABLE-CONNECTION.ja.md)（T28のPR28-1〜3。設計：[タブ整理の設計書](EVENT-TABS-MERGE-DESIGN.ja.md) 2章・Q52＝A・Q53＝A）。イベント詳細のタイムテーブルに「代理で操作」モード（既定OFF・管理者だけ・編集モード中は出さない）を足し、バーでの対象者の検索・選択、空き枠の代理選択→代理登録、対象者の枠の即時の代理解除、他の人の枠での対象者の切替、バー内の回答の更新を、既存の代理登録タブと同じ状態・関数・API（新しい通信先なし）で行う。モード中は本人の登録を無効にし、本人の未送信の選択は終了後に戻る。**代理登録タブは PR28-4 で廃止した**（案内文は「タイムテーブルの『代理で操作』から」。タブの3検査は削除し、観点は `proxy-timetable-browser.cjs` が引き継ぐ）。サーバー・`wwwroot`・migration・`authentication.js` は変更しない。集中検査は `proxy-timetable-browser.cjs`（`SEM_FOCUSED_PROXY_TIMETABLE`。CIだけで動き、作成時点では未実行）。

[本人による登録の取り消しとイベントごとの許可設定](EVENT-SELF-RELEASE-CONNECTION.ja.md)。**オーナー決定：本人による取り消しは、イベントごとに管理者が「許可する／許可しない」を設定し、許可したイベントだけで使える。既定は許可しない**（新規・既存のイベントとも。採用mockの「登録後のキャンセルは運営へご相談ください」と同じ）。保存は新migration `AddEventSelfReleaseSetting`（`SessionEvents.SelfReleaseAllowed`。列の追加だけ・`model-provenance.json` に差分記録）、設定は `POST /api/ui/events/{id}/self-release-setting`（本文 `{allowed}`・全体管理者／担当管理者だけ・他は同じ404・同じ値は何も書かない・`RowVersion` は変えない・監査 `EventSelfReleaseSettingChanged`）、詳細の読取の末尾に `selfReleaseAllowed`。管理者の設定欄は登録欄（閲覧表示）の `#self-release-setting`（確認モーダル→結果→詳細の再取得）。許可しないイベントの `my-releases` は409 `selfReleaseDisabled`。参加者本人が、許可されたイベントで、自分の演奏枠・観覧のみの申込みを受付中（Customフェーズ）に取り消せる。`POST /api/ui/events/{id}/my-releases` を既存の `MapSemEventEntry` の登録（実認証モードだけ）へ追加し、書込み部は管理者の解除（`EventReleaseService.ApplyAsync`）と共有した（解除メールは積まない）。他人の枠・不明な枠は全件拒否の409 `assignmentChanged`、フェーズ外は409 `phaseClosed`、操作番号は `slf:`（migrationなし）、監査は管理者の解除と同じ `Action` で `ActorId`＝本人。UIは登録欄の「自分の登録」と既存ダイアログの確認モーダル（採用mockに本人の取り消しは無く、製品側の追加。固定mockは不変）。**担当管理者への即時通知は未接続**（日次ダイジェストの件数には含まれる）。検査は `tests/Sem.EventEntry.Checks`（`SelfReleaseChecks.cs`）・`tests/Sem.Storage.Checks`・`scripts/event-self-release-browser.cjs`（`SEM_FOCUSED_SELF_RELEASE=1`）。実DBへのmigration適用・CI・実機・実メール・人の受入は未確認。

[メール送信設定の管理画面の接続](MAIL-SETTINGS-CONNECTION.ja.md)（メール設定のWeb UI化 設計書10章④）。`#/admin/mail`（全体管理者のみ）を製品側 `ProductUI/mail-settings-view.js` として追加（固定mockは変更しない）。③のAPI（state・reauth-options・draft・test-send・verify・activate・rollback）へ接続し、現在の設定と履歴・候補保存（パスキー再認証）・テスト送信（本人宛だけ）・検証リンクのボタン確認・切替と巻き戻し（再認証・expectedEpoch・operationId）・固定結果コードの日本語表示を実装。パスワードは入力のみ。入口（共通メニューの「メール送信設定」。実認証モードの全体管理者のみ。QMAIL11）は実装済み。初期設定の限定セッション・特権設定への組込みは未実装。

[イベント詳細の案内文の更新](EVENT-DETAIL-CONNECTION.ja.md#案内文の更新接続済みの管理機能を未接続と案内しない)。**UI文言のみ（サーバー・保存モデル・`wwwroot`・`Program.cs` 不変）**。イベント詳細の `#detail-scope` が「管理者の受付・通知・当日進行はまだ接続していません」と案内していたが、チェックイン（WP19）・参加者への通知（WP25）・当日進行（WP20）は各タブへ接続済みのため、接続済みと正しく案内し、未接続は「ヘッダー画像の操作と本人のコメントの編集」だけに絞った。検査は `scripts/event-entry-browser.cjs`（`SEM_FOCUSED_EVENT_ENTRY=1`）と `scripts/authentication-source-checks.py`。CI・実機・人の受入は未確認。

## 公開Spreadsheet URL取込（T42）

[タイムテーブル取込の接続 PR④](EVENT-IMPORT-CONNECTION.ja.md#pr④公開spreadsheet-url取込t42サーバーが初めて外向き通信を持つ)。`POST /api/ui/events/{id}/timetable/import/sheet-preview`（実認証モードだけ）とモーダルの「Google Spreadsheetから読み込む」を接続した。サーバーがdocs.google.comのexport CSVを取得し、既存のCSVプレビューと同じ形で返す。取得先はIDとgidだけから組み立て、リダイレクトは許可ホストへ最大3回だけ手動で追い・接続先アドレス検査・1MiB・UTF-8に限る。**既定は無効**（`SEM_SHEET_IMPORT=1`）。資格がなければ外向き通信しない。新migrationなし。固定mock・`Program.cs` は変更しない。ローカルの合成検査まで。**実際のGoogleへの接続・CI・公開応答・人の受入は未確認。**

## アカウントの削除（申請→管理者の承認→個人情報の消去）

[アカウント削除の接続](ACCOUNT-DELETION-CONNECTION.ja.md)。本人の申請・取消と、全体管理者の承認・却下。表示名と履歴だけを残して個人情報を消去し、復旧キーを本人のメールへ送る。復旧（履歴の引き継ぎ）は[アカウント復旧の接続](ACCOUNT-HISTORY-RECOVERY-CONNECTION.ja.md)。

## アカウントの復旧（履歴の引き継ぎ）

[アカウント復旧の接続](ACCOUNT-HISTORY-RECOVERY-CONNECTION.ja.md)。新しいアカウントの登録から1週間以内・参加登録前に、復旧キーと説明で申請し、全体管理者の承認で、削除済みアカウントの履歴だけを付け替える。メール・パスキー・プロフィールは戻さない。
- 検査：`tests/Sem.AccountDeletion.Checks`（復旧の節）、`Sem.Storage.Checks`、`Sem.Authorization.Checks`。実メール・実機・公開版は未確認。

## サービス全体の復旧（バックアップ管理）

[サービス全体の復旧画面の接続](SERVICE-RESTORE-CONNECTION.ja.md)。`#/admin/backups`（全体管理者）で、保管中のコピーからサービス全体を戻す予約をパスキー再認証つきで作り、次回起動で適用する。イベントは各イベントから個別に戻す。削除済みアカウントの個人情報は復元後に再び消去する。実NASでの復旧・再起動は未確認。

[アカウント削除の接続](ACCOUNT-DELETION-CONNECTION.ja.md)。本人の申請・取消と、全体管理者の承認・却下。表示名と履歴だけを残して個人情報を消去し、復旧キーを本人のメールへ送る。復旧（履歴の引き継ぎ）は次のPR。

## 管理者向け通知の設定（受け取り方法の選択とメール・Pushの配信）

[管理者向け通知の接続](ADMIN-NOTIFICATION-CONNECTION.ja.md)。サービス管理の通知設定に「管理者向け通知の設定」（`#/admin/admin-notifications`）を置き、承認の依頼など管理者へ届く通知の種類ごとに、本人が受信箱に加えてメール・プッシュで受け取るかを選ぶ。配信（メール・Push）と文面編集（`admin.notice`）を含む。種類の追加手順は同書。実SMTP・実VAPID・実端末・公開版への migration 適用は未確認。

## 画面デザインの選択（A やわらか／B クリーン／C トーナル／D シャープ）

[画面デザインの選択](DESIGN-STYLE-CONNECTION.ja.md)。配色・明るさとは別に、形・余白・罫線の4スタイルを、サイトの既定（サービス管理のサイトのテーマ設定）と個人の表示設定で選べる。既定はA（現在の見た目）。CSSの上書き（管理者・利用者）は [画面のカスタムCSS](CUSTOM-CSS-CONNECTION.ja.md)。固定mockは変更していない。公開版への migration 適用・実機での目視は未確認。

[画面のカスタムCSS](CUSTOM-CSS-CONNECTION.ja.md)。管理者はサイト全体、利用者は自分の画面だけに、生のCSSを上書きできる（表示設定／サイトのテーマ設定から）。サーバーが保存時に危険な記法（`url()`・`@import`・`!important`・エスケープ・実行系など）とサイズ上限を検査し、サイトの変更は監査へ記録。重要な表示は隠せず、隠れたら自動で無効。URLの `?sem-css=off` で無効のまま開ける。固定mockは変更していない。公開版への migration（`AddCustomCss`）の適用は未実施。

[操作履歴・監査履歴](HISTORY-CONNECTION.ja.md)。サービス管理の「履歴」を、操作履歴（5Wの列と操作前後の状態データ）と監査履歴（承認・否認の履歴）に分ける。サーバーと保存（migration `AddOperationHistory`）まで接続済み。画面・ほかの操作への状態データの接続は後続。
[バックアップ一覧と削除の接続](BACKUP-CATALOG-CONNECTION.ja.md)。バックアップ管理の「バックアップ一覧」用に、全保管（日次の自動・手動・復旧前の退避・migration適用前・設定の自動保管）を1つにまとめた `GET /api/ui/admin/backup-catalog` と、1件を消す `POST …/delete`（確認の語「削除」・予約中と使用中は消さない・監査）を追加（全体管理者のみ）。画面は別PR。migration不要。
