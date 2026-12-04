# サービス管理のアカウント表と、管理者が復旧を始める画面の接続（WP05 PR④b）

要件の正本はNotionの要件・整合性・テスト観点。復旧APIの契約・暫定値・仮判断は [PASSKEY-RECOVERY](../auth/PASSKEY-RECOVERY.ja.md)、本人側の完了画面は [ACCOUNT-RECOVERY-CONNECTION](ACCOUNT-RECOVERY-CONNECTION.ja.md)、同じ画面にある招待台帳は [INVITATION-ADMINISTRATION-CONNECTION](INVITATION-ADMINISTRATION-CONNECTION.ja.md)。ここには画面の接続範囲、読み取り投影の項目、状態、検証の範囲だけを置く。固定mock（`wwwroot` の171資産）、`Sem.Storage`・migration、復旧のサーバー側API（`Sem.Authentication`・`Sem.Hosting`）は変更していない。

## 接続した範囲

固定mockの `#/admin/users`「ユーザーアカウント」表（表示名・権限タグ・最終ログイン）と、表示名から開くモーダル（プロフィール（閲覧専用）／権限／認証のリセット）のDOM・文言を、実認証モードの全体管理者に接続した。

- **アカウント表（閲覧専用）**：読み取り投影 `GET /api/ui/admin/users`（`/page/{n}`）から、表示名・権限タグ・最終ログインを表示する。招待台帳（同じ画面）の上に置き、台帳の表示・操作は変えていない。
- **復旧（認証リセット）の開始**：理由（3〜500文字）と確認チェックの後、管理者本人のパスキーで再認証し、`/api/admin/recovery/begin`→`navigator.credentials.get`→`start` で開始する。対象の旧パスキーの全削除・既存ログインの失効・アカウント停止はサーバー側で一括確定する（[PASSKEY-RECOVERY](../auth/PASSKEY-RECOVERY.ja.md)）。
- **進行中の復旧の状態表示・再送・取消**：モーダルに `GET /api/admin/recovery/state` の状態を表示し、再送（`resend-begin`→再認証→`resend`。トークンだけ入れ替わり期限は延びない）と取消（`cancel`。取り消しても旧キーは戻らずアカウントは停止のまま）を提供する。取消・期限切れ後は、同じ画面から再開始できる。
- 復旧は**即時操作**。下書き・保存／取消の状態に触れず、他の未保存設定を確定せず、取消・再読込でも取り消さない。書込みは復旧APIのPOSTだけ（検査で確認）。

## 未接続（無効と明示）

- **プロフィールの編集**：提供しない（本人以外のプロフィールを管理者が編集する機能は要件上ない）。モーダルは表示名と、既存の閲覧ページ（`#/profiles/{id}`）への入口だけ。読み方・メール・SNS・設問の回答は読み取り投影に含めず、モーダルにも出さない。
- **権限の変更**（全体管理者のON/OFF）：WP22 PR②で接続した（[権限の変更UI](#権限の変更uiwp22-pr②)）。編集モードの間だけチェックが有効で、編集モード外・特権アカウントなどは無効のまま理由を表示する。
- **アカウントの削除**：**提供しない**（要件にない。画面にも入口を作らず、モーダルと案内文に「アカウントの削除は提供しません」と示す）。
- **演奏パートのプリセット**：WP11 PR②で接続した（[PART-PRESET-CONNECTION](PART-PRESET-CONNECTION.ja.md#ui接続wp11-pr2)）。同じ画面にユーザー→プリセット→招待台帳の順で区画を出し、編集モード中はこの表の復旧・ページ送りと招待台帳の操作を無効にして（表示名はWP22 PR②で権限モーダルの入口として有効）「未接続（編集モードの間は無効）」と示す。復旧は即時操作のため、編集モードを終えてから使う。
- **サービス設定全般**（サイト名・テーマ定義など）：未接続のまま（プロフィール設問はWP13 PR④で接続）。同じ画面の案内文（`#unconnected-scope`）と `authentication.js` の未接続文言を、アカウント表の閲覧と復旧の開始は接続済み、それ以外は未接続、に更新した。
- 招待台帳の確定保存（発行・許可／拒否・失効）は後続（既存どおり）。
- 特権アカウント（Bootstrap）の復旧：運用者の手順だけ。ここでは入口を無効にし、運用者の手順である旨を案内する。

## 読み取り投影（`Runtime/AdminUsersReader.cs`・`AdminUsersEndpoints.cs`）

実認証モードだけで登録する（demoには存在しない）。GETのみ・query／本文は400・読取制限（既存の180回／分）・no-store。毎回、同じSQLite読取snapshotで、実セッション（有効・メール確認済み・stamp一致・失効なし・多重claim拒否）と**現在のDBの全体管理者**を確認する（`ServiceAdmin` claimだけでは許可しない）。未認証・限定Cookie（登録用・復旧用）・失効は401、現DBの非全体管理者（一般利用者・イベント管理者）は403。不正なページは400。DB・WAL・監査は変更しない。表示名の順（同順は内部ID）で100件ずつ（101件目は続きの判定だけに使う）。

返す項目（利用者ごと。これが全て）：

|項目|内容|
|---|---|
|`id`|内部の利用者ID（復旧APIの `targetId` と同じもの。既存の読み取りAPIが返すIDと同じ流儀）|
|`displayName`|表示名（HTMLは実行せず文字として表示する）|
|`isAdmin`／`privileged`／`eventAdmin`|権限タグの種別だけ（全体管理者／特権アカウント（Bootstrap）／イベント管理者）。担当イベント名・件数は返さない|
|`lastLoginAt`|**常に `null`（画面は「不明」）**。認証成功を記録する列がDBに無いため。作成日時・更新日時・stampで推測しない。列が追加されたらそれを読む|
|`enabled`／`emailConfirmed`／`self`|有効か／メール確認済みか（**真偽だけ。メールは返さない**）／呼び出し者自身か|
|`canRecover`|復旧の対象にできるか。復旧APIの資格（存在・自分自身でない・`Bootstrap=0`・メール確認済み・進行中の復旧なし・有効、または管理者起点で停止した行が取消・期限切れ・無効化で終わっている）の写し。**表示のためで、実際の可否はAPIがその時点で再確認する**|
|`recovery`|進行中または終了済みの復旧の最小情報（`operationId`・`mode`・`status`（`Pending`／`EmailConfirmed`／`HostPrepared`／`Expired`／`Cancelled`／`Invalidated`）・`expiresAt`・`emailConfirmed`）。完了（`Completed`）は返さない|

メール・パスワードハッシュ・SecurityStamp・ConcurrencyStamp・パスキーの鍵情報（Credential ID・公開鍵）・トークン／ハッシュ・復旧の理由・管理者のIDは返さない。クライアントは未知の項目・型違い・重複ID・自分自身（`self`と`actorId`の不整合）・特権／自分自身／メール未確認で`canRecover`が真のDTOを拒否し、失敗時は「0件」ではなく再読み込み付きのエラーを出す（招待台帳は残す）。

## 画面の状態と挙動

- 表：固定mockと同じ3列。最終ログインは全員「不明」（記録なし）。タグは特権アカウント／全体管理者／イベント管理者／ユーザー。100件を超える場合だけ「前の100件／次の100件」を出す。
- 閲覧モーダル：認証のリセットの状態（有効／復旧中の状態／取消・期限切れ後は再開始可）。復旧ボタンは、特権アカウント・自分自身・停止中（再開始の対象でない）・メール未確認・進行中で無効にし、理由を表示する。
- 追加確認モーダル：理由（3〜500文字）と確認チェック。**キャンセル・Escape・背景クリック・×は未送信の入力を破棄し、復旧APIを呼ばない**（固定mockと同じ）。実行中は入力を無効化し、ダイアログを開いている間は定期読取・フォーカス復帰で画面を作り直さない。
- 失敗の区別（既存DOMの `#modal-error`）：通信失敗・429（操作過多）・503（メール未設定）・認証器の中断（NotAllowedError）・UVなし等で再認証が通らない場合（`start` の拒否。理由は区別しない）・対象にできない（`begin` の同一の400）。いずれも入力を保ち再試行できる。確定要求（`start`）の通信失敗は「結果を確認できない。復旧が始まっている可能性」とし、成功・失敗のどちらにも断定しない。
- 成功：「復旧を開始しました。対象の保存済みメールへ復旧リンクを送りました（到達は確認できません）。」と、旧パスキー・ログインの失効、取り消しても戻らないこと、リンクの期限（再送しても延びない）を表示する。メール送信が受け付けられなかった（`mailAccepted=false`）場合はそう表示し、再送を案内する。トークン・credential・メールは画面・URL・DOM・consoleに出さない。
- 確定要求の送信後に画面を閉じた場合は中断せず、結果を一覧の通知（`#admin-users-notice`）へ出して一覧を読み直す。

## mockとの意図した差分

- 表の「最終ログインはデモ内のログイン/ユーザー切替日時です」を、認証成功の記録に基づき記録がなければ「不明」の説明に置き換えた。mockの「記録なし」表示は使わない（要件の「記録がない過去値を推測しない」に合わせ「不明」）。
- 「登録メール・日次ダイジェストを確認（送信なし）」ボタン、メール表示、プロフィールの詳細・SNS・設問、担当イベント名は移植しない。「（デモ）」表記と模擬の「管理者のパスキー再認証が完了した状態で進める」チェックは、実際の再認証と確認チェックに置き換えた。
- 復旧ボタンの文言は「認証をリセットする」（デモ表記なし）。進行中のときは再送・取消のボタンを同じ欄に足した。

## 検証

- `tests/Sem.AdminUsers.Checks`（合成DB）：全体管理者以外（一般・イベント管理者）・匿名・限定principal・stale stamp・多重claim・失効session・無効／メール未確認の呼び出し者の拒否、現在権限の剥奪の即時反映、返す項目が最小で秘密・メールが含まれない、DB・WAL不変、最終ログインが全員 `null`、復旧の資格（自分自身・特権・停止・メール未確認・進行中・期限切れ・取消後・運用者起点・完了）の投影、100件ページング・範囲外・不正ページ。
- `scripts/admin-users-browser.cjs`（`SEM_FOCUSED_ADMIN_USERS=1`。合成認証ホスト＋CDP仮想認証器。実暗号検証）：全体管理者がログインして表を表示 → 復旧モーダル → 理由・確認 → 管理者の実assertion → 開始（対象の旧キー全削除・旧セッション401・メールは対象宛1通・ID等保持）→ 状態表示 → 再送（期限が延びない）→ 取消（旧キーは戻らない）→ 再開始。さらに本人側画面（`#/account/recovery`）で完了し新しいパスキーで実ログインできること、特権・自分自身・停止・メール未確認の無効化、一般利用者・イベント管理者・未ログインの拒否、失敗の区別、取消方式4種、入力中に画面を作り直さないこと、書込みが復旧APIのPOSTだけであること、メール・トークン・credentialがDOM・console・応答に出ないこと、4幅×ライト／ダークの寸法・字体・配色（表・閲覧モーダル・追加確認モーダル）と横はみ出しなし、demoで新JS・APIが有効にならないことを確認する。
- 合成認証ホスト（`tests/Sem.Authentication.Fixture`、`SEM_ADMIN_USERS_FIXTURE=1`、`AdminUsersFixture.cs`）は、製品の読み取り投影と**同じソース**（`AdminUsersReader.cs`）をコンパイルして使う（製品ホストは参照しない）。招待台帳は合成スタブ（実体は `Sem.InvitationAdministration.Checks` と実製品ホストの検査で別に確認）。復旧の送信間隔・回数・操作回数の上限だけ検査用に緩めている。
- 合成認証ホストにはプリセットのAPIが無いため、`scripts/admin-users-browser.cjs` ではプリセット区画が「0件ではなく取得失敗（再読み込み付き）」になり編集入口が出ないことを確認する。実製品ホストでの編集は `event-admin-browser.cjs` で確認する。
- 既存の招待管理者・復旧・登録・アカウントの各集中検査と全接続回帰は、共通のscript一覧・未接続文言の更新に合わせて維持している。

## 確認できていないこと

- **最終ログイン**：認証成功の記録列が無いため「不明」しか表示できない。記録あり／なしの両方の表示は未検査（記録する列・処理は別途）。
- 実SMTPからの到達・実メールの受信、実機（実際の端末・生体認証・OSのパスキーUI・同期パスキー）、人の受入、ホスト運用者の緊急復旧（特権アカウント）の準備は未確認。仮想認証器で確認できるのは、ブラウザーのWebAuthn実装とサーバー（標準Identity）の暗号検証の取り合いまで。
- 一覧は復旧の可否を表示用に写しており、同時に別の管理者が操作した場合の最終判断は常に復旧APIが行う（画面は同一の拒否として「対象にできない」を示す）。
- 全UIの完成ではない（プロフィールの編集、サイト名・テーマなどのサービス設定、特権初期設定の画面（④c）は未接続。権限の変更はWP22 PR②で接続、アカウントの削除は提供しない）。

## 権限の変更API（WP22 PR①）

全体管理者による全体管理権限（`AspNetUsers.IsAdmin`）の付与・解除を、**サーバーのAPIだけ**追加した。このPRの時点ではモーダルの権限チェックは無効で、画面からは呼ばない（UIはWP22 PR②で接続した。下の「権限の変更UI」）。DTO・読み取り投影・`Sem.Storage`・migration・Program.cs・ProductUI・wwwrootは変更していない。実装は `Runtime/AdminRoleEditService.cs`・`AdminRoleEditEndpoints.cs`（登録は `AddSemEventAdmin`／`MapSemEventCreation`。demoには存在しない）。

### `POST /api/ui/admin/users/roles`

- 要求（16KiB・JSON・CSRF・Origin・クエリ400）：`{ "operationId": GUID, "changes": [ { "userId", "expectedIsAdmin", "isAdmin" } ] }`。1〜100件、`userId` の重複不可、`expectedIsAdmin == isAdmin`（変更でない項目）は400 `changes`。
- 応答200：`{ "users": [ { "id", "isAdmin" } ] }`（要求の順・保存後の値）。エラー応答へ入力値・名前・メール・対象IDを出さない。
- 400：`body`／`operationId`／`changes`／`userId`。401（未認証・失効・停止・stamp不一致）、403（全体管理者でない。限定Cookieも403。入力検査より先に判定）、429、500（全体を巻き戻す）。
- 409（`code`）：`roleChanged`（対象なし・期待値と違う。一括で巻き戻す）／`privileged`（特権アカウント＝Bootstrap。付与も解除も拒否）／`notEligible`（付与資格なし）／`lastAdmin`／`operationId`（同じ操作番号で内容違い）。
- 順序：流量（IP別は既存の `sem-event-admin`、ユーザー別は `AccountPasskeyUserLimiter` 10回／分）→ 権限（毎回DB）→ 形式 → BEGIN IMMEDIATE 内で、操作者の再確認 → 冪等 → 対象の読込と期待値 → 特権 → 付与資格 → 使える管理者数 → 行ごとの `UPDATE … WHERE Id AND IsAdmin = 期待値 AND Bootstrap = 0`（行数1を確認。0なら `roleChanged`／`privileged` を再判定して全体を巻き戻す）→ 監査。
- 書く列は `IsAdmin` と `ConcurrencyStamp` だけ。`Bootstrap`・`SecurityStamp` は書かない（既存セッションは失効しないが、権限は毎回DBで確認するため、降格は次の要求から即時に効く）。
- 冪等：`Audits.Id = "adr:" + H(操作者|operationId) + ":" + H(要求の正規形)`（複数行は `#n`）。正規形は利用者ID順で送信順に依存しない。同じ内容の再送は200で現在の状態を返し、再適用・監査追加をしない。
- 監査：`AdminRoleGranted`／`AdminRoleRevoked`（`EntityId`＝対象の利用者ID、`ActorId`＝操作者。名前・メール・理由は書かない）。イベント別の監査ログ（`EventAuditReader`）には混ざらない。

### 仮判断（暫定値）

- **自己降格は許す**。使える全体管理者（`IsAdmin` かつ有効かつメール確認済み）が変更後に1人未満になる保存は `lastAdmin` で拒否する。特権アカウントを無効にした環境でも、この規則で最後の管理者を守る。
- **付与資格**：有効・メール確認済み・進行中の復旧がない（`HostPrepared`／`EmailConfirmed`、期限内の `Pending`。表示用 `canRecover` の「進行中」と同じ判定）。解除は資格を問わない（停止中・メール未確認の管理者も解除できる）。
- 特権アカウント（Bootstrap）は付与・解除とも拒否。アカウント削除は作らない。再認証は求めない（SecurityStampも変えない）。
- 変更の件数上限100、ユーザー別10回／分は暫定値。

### 検証と未確認

- **ローカル実施（合成DB）**：`tests/Sem.EventAdmin.Checks/RoleChecks.cs` — 認可（未認証・限定Cookie・失効・stamp・停止・降格後・一般・担当）、入力400、付与・解除（変わる列・表・監査）、期待値不一致・特権・付与資格・lastAdminでの一括巻き戻し（全テーブルの指紋比較）、冪等・内容違い409、降格後の即403、CSRF・Origin・本文上限・クエリ・429・500（トリガー注入）、更新直前の競合（トリガーで再現）、互いを同時に降格（HTTPと、独立した2つのDbContextの両方で、成功1件・使える管理者が残る）。静的検査は `scripts/authentication-source-checks.py` のWP22ブロック（`IsAdmin` を書く経路・Bootstrap／SecurityStampを書かない・Auditsに名前なし・ログ／通信なし・実認証モードだけに登録・Program.csに出ない）。
- **未実施**：CI、ブラウザー検査（UI未接続のため対象外）、実機・人の受入、実DB。UI接続（権限の下書き反映・保存・自己降格の確認）はWP22 PR②。

## 権限の変更UI（WP22 PR②）

PR①のAPI（`POST /api/ui/admin/users/roles`）を、既存の編集モード（「✎ サービス設定を編集」）へ接続した。変更は `ProductUI/admin-users-view.js`（新しいJSファイルは作らない）と、案内文の `authentication.js`・`invitation-administration-view.js` だけ。API・DTO（読み取り投影）・`Sem.Storage`・migration・Program.cs・wwwroot（固定mock）は変更していない。

### 画面の挙動

- **入口**：全体管理者の編集モード中だけ、アカウント表の表示名から開くモーダルの「全体管理者」チェックが有効になり、「権限を下書きに反映」で下書きにする。表のタグに「権限付与（下書き）」「権限解除（下書き）」を示す。確定は編集バーの「変更を保存」で、キャンセルは下書きを捨てる（POSTは出さない）。編集モード外・非全体管理者には入口がない（非全体管理者はサービス管理自体が403の表示）。
- **編集モード中の他の操作**：復旧・プロフィールページ・ページ送り・招待台帳は無効のまま。権限モーダルは保存済みの一覧（編集モードに入った時点の読み取り）から開き、復旧の確認・実行は開かない。
- **無効にする条件と理由**（既存のDTOだけからクライアントで計算。DTOは変えない。最終判断は常にサーバー）：特権アカウント（「全体管理権限の解除・付与ができません」。付与も解除も不可）／停止中／メール未確認／復旧が進行中（`EmailConfirmed`・`HostPrepared`・期限内の `Pending`）。付与資格は付与だけに適用し、解除は資格を問わない（PR①と同じ）。
- **自己降格**：自分自身の行は有効で、外すと追加確認（理由の説明と確認チェック）を挟む。保存が成功すると、読み直して権限なしの表示（サービス管理を表示できません）になる。使える全体管理者が残らない保存は、サーバーが `lastAdmin` で拒否する。
- **保存**：保存順はプリセット→プロフィールの追加設問→権限（権限は最後）。権限は**変更した行だけ**を1要求（`{operationId, changes:[{userId, expectedIsAdmin, isAdmin}]}`）で送り、`expectedIsAdmin` は編集モードに入った時点の値。送信中は編集バー・表示名を無効にし、二重クリックでも1回だけ送る。
- **失敗の区別**（固定文言。入力値・名前・IDは出さない。いずれも下書きを保持）：400（項目別）／401（ログインへ）／403／429／409 `roleChanged`（「最新を読み込む」を出す）・`privileged`・`notEligible`（固定文言。確認のため「最新を読み込む」も出す）・`lastAdmin`（固定文言）・`operationId`（別内容で使用済み）。通信失敗・500・形式違いの200（利用者・値・形が送った変更と違う）は**結果不明**とし、成功と表示せず、「保存結果を確認する」で**同じoperationId・同じ本文**を明示再送する（サーバーは冪等）。結果不明の間は編集を止め、取消は可能（結果を確認できていない旨を示す）。
- **最新を読み込む**：他者の変更・特権化・資格喪失を見つけたとき、明示操作で一覧を読み直し、すでに反映された項目・変更できなくなった項目を下書きから外して残りを保つ（自動では上書きしない）。
- 「（模擬）」「（デモ）」の注記・localStorage／sessionStorageは使わない。demoでは製品APIを呼ばない。値は文字として表示する。

### 検証と未確認

- **ローカル実施（合成DB・仮想認証器・実製品ホスト）**：`scripts/service-settings-browser.cjs`（`SEM_FOCUSED_SERVICE_SETTINGS=1`）— 入口の有無、チェックの有効／無効（特権・停止中・メール未確認・復旧中）と理由、下書き反映でPOST 0・DB不変・取消で戻る、自己降格の追加確認、保存→DBの `IsAdmin`・`ConcurrencyStamp`・`Audits`（種類・対象・操作者のIDだけ。名前なし）・`SecurityStamp` 不変、二重クリックで1回、応答を失った保存の同一operationId再送で二重に保存しない、実サーバーの409（`roleChanged`＝保存直前にDBで他者が変更・`privileged`・`notEligible`・`lastAdmin`）、各エラー注入（400／401／403／429／409 operationId／500／通信失敗／形式違いの200）、非管理者に入口なし、操作ID・メールをDOM／URL／console／保存領域に残さない、幅390／1440、demoにAPIなし。読取の流量制限（IP別180回／分）と書込みの利用者別10回／分は、検査が窓を待って避ける（このscriptは専用のCI stepで、他の検査とホストを共有しない）。後続PR（サイト設定・テーマ）が同じscriptへセクションを足す。
- 静的検査 `scripts/authentication-source-checks.py` のUI境界：送信先は権限の保存（roles）だけ・端末保存なし・二重送信防止・成功表示は送った変更と同じ応答だけ・アカウント削除や特権移譲の入口なし。`scripts/browser-ci-checks.py`：専用stepを `acceptance-browser-focused` に1回だけ（3分）。
- 既存の `admin-users-browser.cjs`（合成認証ホストにプリセットAPIがなく編集入口が出ないため、チェックは無効のまま理由を示す）と `event-admin-browser.cjs`（編集モード中はページ送り・招待台帳を無効にし、表示名は有効）を文言・挙動に合わせて更新した。
- **未確認**：CI（push後の `acceptance-browser-focused`）、実機（実際の端末・OSのパスキーUI）、公開応答、人の受入。降格した時点で進行中だった復旧は有効のまま残る（PR①の仕様どおり。権限の解除は復旧を取り消さない）。複数の全体管理者が同時に同じ対象を編集した場合の最終判断はサーバー（`roleChanged`・`lastAdmin`）で、画面は固定文言を示すだけ。

## サイト設定API（WP22 PR③）

サイト名・説明（`ServiceSettings` の唯一の行）の読取と保存を、**サーバーのAPIだけ**追加した。画面（サービス管理のサイト名・説明の編集）は未接続で、UIはWP22 PR④で接続する。DTO・既存の読み取り投影のキー集合・`Sem.Storage`・migration・Program.cs・ProductUI・wwwrootは変更していない（新エンドポイントとして追加）。実装は `Runtime/SiteSettingsEditService.cs`・`SiteSettingsEditEndpoints.cs`（登録は `AddSemEventAdmin`／`MapSemEventCreation`。demoには存在しない）。

### `GET /api/ui/site-settings/editor`（全体管理者のみ）

- 応答200：`{ "name", "description", "version" }`。`ServiceSettings` の行がなければ、既存の読取（アカウント表・プロフィール等）と同じ順序 `SiteStates` → `"SESSION ROOM"` で名前を解決し、説明は空・version 0。
- 401（未認証・失効・停止・stamp不一致）、403（一般・担当管理者・限定Cookie）、400（クエリ・本文）、429（読取の流量制限 IP別180回／分）。no-store。

### `POST /api/ui/site-settings`（全体管理者のみ）

- 要求（4KiB・JSON・CSRF・Origin・クエリ400）：`{ "operationId": GUID, "expectedVersion": 0以上の整数, "name", "description" }`。名前は前後の空白を除いて1〜60字、説明は同0〜80字（Unicodeの1文字を1と数える）。制御文字・書式文字（ゼロ幅等）・孤立サロゲート・空白だけの名前は不可。保存値は空白を除いた値。
- 応答200：`{ "name", "description", "version" }`（保存後）。行なしは版1でINSERT（`expectedVersion` が0のときだけ）、あれば `UPDATE … WHERE RowVersion = 期待値`（行数1を確認）で版+1。`SiteStates` には書かない。
- 400：`body`／`operationId`／`expectedVersion`／`name`／`description`。401、403（入力検査より先に判定）、429、500（全体を巻き戻す）。409：`siteVersion`（`currentVersion` 付き。行なしで0以外・行ありで0／古い版／先の版を含む）／`operationId`（同じ操作番号で内容違い）。エラー応答へ入力値・保存値を出さない。
- 順序：流量（IP別は既存の `sem-event-admin`、ユーザー別は `AccountPasskeyUserLimiter` 30回／分）→ 権限（毎回DB）→ 形式 → BEGIN IMMEDIATE 内で、操作者の全体管理者の再確認 → 冪等 → 版の照合 → 書込み → 監査。
- 冪等：`Audits.Id = "sst:" + H(操作者|operationId) + ":" + H(要求の正規形)`。同じ内容の再送は200で現在の状態を返し、再適用・監査追加をしない。操作番号は操作者ごとに独立。
- 監査：`SiteSettingsUpdated`（`EntityId`＝`site`、`ActorId`＝操作者。名前・説明は書かない）。イベント別の監査ログ（`EventAuditReader`）には混ざらない。

### `GET /api/ui/site`（通常の認証済みセッションなら誰でも）

- 応答200：`{ "name", "description" }`（版は返さない）。一般・担当管理者も読める。未認証は401、限定Cookieは403。400（クエリ・本文）、429（読取の流量制限）、no-store。ログイン前の画面にはサイト名を返さない（暫定）。

### 仮判断（暫定値）

- 名前1〜60字・説明0〜80字、本文4KiB、ユーザー別30回／分は暫定値。保存値はtrim後（前後の空白は保持しない）。
- 公開用の読取はログイン前（未認証）へ返さない。既存の読み取り投影（アカウント表・プロフィール等）の `siteName` は従来どおり（キー集合は変えない）。UI側の表示への反映はPR④以降で扱う。
- 権限は一般・担当管理者とも403（資源がイベントでないため404統一の対象外）。

### 検証と未確認

- **ローカル実施（合成DB）**：`tests/Sem.EventAdmin.Checks/SiteSettingsChecks.cs` — 認可（未認証・限定Cookie・失効・stamp・停止・降格後・一般・担当）、GETの解決順（行なし／`SiteStates`あり／あり）と応答のキー集合、境界値（名前60／61字・説明80／81字・絵文字・空白だけ・制御文字・ゼロ幅・孤立サロゲート・型違い・余分／欠落／重複項目）、版（行なし→1、更新で+1、古い版・先の版・行なしでの0以外は409 `siteVersion`＋`currentVersion`）、冪等（再送200・内容違い409・操作者ごと）、20並列で成功1件、一般・担当の `GET /api/ui/site` に保存後の値、全テーブルの指紋比較で変わる表が `ServiceSettings`・`Audits` だけ（`SiteStates` 不変）、監査に名前・説明なし・イベント別の監査へ混ざらない、CSRF・Origin・本文上限・クエリ・method・no-store・429（ユーザー別・IP別・読取）・500（トリガー注入で全体を巻き戻す。行なし／行ありの両方）。静的検査は `scripts/authentication-source-checks.py` のWP22ブロック（`ServiceSettings` を書く経路はこのサービスだけ・`SiteStates` に書かない・ログ／通信／生SQLなし・実認証モードだけに登録・Program.csに出ない）。
- **未実施**：CI、ブラウザー検査（UI未接続のため対象外）、実機・人の受入、実DB。UI接続はWP22 PR④。
