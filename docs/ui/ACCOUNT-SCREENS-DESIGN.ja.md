# マイアカウントの統合とユーザー一覧の分離の設計書（T29・T62・T36）

対象：T29（マイアカウントとサービス内アカウント管理を分け、ユーザー一覧を別ページにする）、T62（マイアカウントとプロフィール設定を1画面にし、本人の通知許可＝端末のPush許可もここへ入れる）、T36（招待・アカウント画面の未接続分。T29と重なるため本書で分け方を決める）。

この文書は設計だけを扱う。コード・migration・検査は変更していない。画面の並び・見出しは台帳で「進めながら確認する」とされているため、案として示し、16章の質問（Q55〜）で確認する。

- 土台：`origin/main` の `913a755`（2026-12-17 時点）。
- 「事実」は読んだファイルと行番号を示す。「推測」「提案」は、そうと書く。
- ブラウザー検査（`scripts/*.cjs`）はこの環境では実行できず、CIでだけ動く。本書の検査への影響は、コードを読んで判断したもので、実行して確かめたものではない。

---

## 1. 根拠にした資料

| 資料 | 読めたか | 使った内容 |
|---|---|---|
| Notion「要件・整合性・テスト観点」 | 読めた | F01（権限変更は下書き保存／取消、本人以外のプロフィールを管理者が編集する機能は提供しない、最終ログインは認証成功に基づく）、F02（キーの識別名管理）、F08（認証メール・キー管理は別のアカウント画面へ分離）、F11（端末の許可は明示操作だけで要求）、**F13「アカウント・プロフィール：マイアカウントとプロフィール設定を1画面へ統合し、本人の通知許可管理（端末のPush許可）もここへ統合する。ユーザー一覧はサービス内アカウント管理と分けた別ページにする」**、U02（メニューの主順序）、U07（通知管理は「現在ブラウザー」と「本人のイベント別開始通知」を同じ入口に置く／サービスのアカウント表） |
| Notion 台帳の行「アカウント管理｜マイアカウントとサービス内アカウント管理を分ける（ユーザー一覧は別ページ）」 | 読めた | 2026-12-12 の利用者の意見。「管理者向けのユーザーアカウント一覧を別ページにし、アカウント管理を『マイアカウント』と『サービス内アカウント管理』に分ける。現状：本人は #/account/manage ほか、管理者はサービス管理（#/admin/users）」 |
| Notion「改修要望まとめ｜2026-12-12〜13」 | 読めた | 「mockは変えず製品側で対応」「画面や文面は作る前に案を見せる」 |
| ダッシュボードのタスクデータ（T29・T36・T62・T67） | 読めた | T29「Q04=A：製品側だけで組み替える。mockは更新しない（役割終了）」／T62「画面の並び・見出しは進めながら確認する」／T36「T29と重なる。T29の方針が決まってから分ける」／T67「Push推奨の案内。実機確認（V11）は未実施」 |
| Q04 の回答本文 | **読めなかった**（ダッシュボードの質問一覧からは回答済みとして外れている） | T29のタスク行の記述「Q04=A：製品側だけで組み替える。mockは更新しない」と、CLAUDE.md・要件U01の方針（2026-12-16：mockは役割を終えた）を根拠にする |
| T36 の台帳の行 | **見つからなかった**（Notion検索で該当行を特定できなかった） | ダッシュボードの題名「招待・アカウント画面の未接続分」と、コード上に残る「未接続」の文言（3.6節）を根拠にする |

要件どうしの食い違い（事実）：U07「通知管理は『現在ブラウザー』と『本人のイベント別開始通知』を同じ入口に置く」と、F13（2026-12-16 追加）「端末のPush許可をマイアカウントへ統合」は、そのままでは両立しない。F13 が新しいため F13 を優先する前提で設計し、要件の正本の U07 を直す必要がある（Q57 の回答後に反映）。

---

## 2. 結論（先に要点）

1. **サーバーの変更は要らない。** 使うAPIはすべて既存（4章）。画面の経路はハッシュ（`#/…`）なのでサーバーの経路も増えない。新しいJSファイルも作らない（静的検査が `ProductUI/*.js` の一覧を固定しているため。3.7節）。
2. マイアカウントは**新しい経路 `#/account`** に作り、プロフィール・メールとパスキー・この端末の通知の3区画を、区画ごとに失敗表示できる形で並べる（案。Q55・Q56）。
3. ユーザー一覧は**新しい経路 `#/admin/accounts`**（全体管理者だけ）に作り、サービス管理（`#/admin/users`）から外す。全体管理者の権限の変更は、ユーザー一覧ページだけの編集モード（下書き→保存）へ移す（案。Q58・Q59）。
4. 既存の画面・経路・DOMに依存するブラウザー検査が多いので、**追加 → 検査の両対応化 → 切替 → 後片付け** の順に、1接続＝1PRで進める（9章）。
5. 壊れる検査：**確実に壊れるもの13ファイル**（ブラウザー検査12・静的検査1）、**進め方次第で壊れるもの7ファイル**。`ui-inventory-checks.py`・`ui-route-baseline.json`・`ui-inventory-browser.cjs` は壊れない（demo配置の固定mockだけを見るため）。詳細は7章。

---

## 3. 現行の画面・経路・DOM（事実）

### 3.1 配信のしくみ

- 実認証モードでは、固定mockの `<script>` とデモバーを取り除き、`ProductUI/` の15ファイルを読み込む（`src/Sem.Web/Program.cs` 128〜136行の `Index()`）。配信の許可リストは80〜101行、起動時の存在確認は110行。
- demo配置（既定）では `ProductUI/` は読み込まれない。したがって固定mockの画面基準（`ui-route-baseline.json`）は製品側の変更の影響を受けない。

### 3.2 メニューと経路の振り分け（`ProductUI/authentication.js`）

- メニュー（19行）：全体管理者だけ「サービス管理 `#/admin/users`」「メール送信設定 `#/admin/mail`」「全体の監査履歴 `#/admin/audit`」、全員に「イベント一覧ページ `#/`」「プロフィール管理 `#/profile`」「アカウント管理 `#/account/manage`」「通知管理 `#/notifications/manage`」「招待管理 `#/invitations/manage`」、最後に「ログアウト」。
- 振り分け（246行 `refresh()`）：
  - `#/notifications/manage`・`#/account/notifications` → `loadNotifications`（227行）
  - `#/invitations/manage`・`#/admin/users`（全体管理者） → `loadAdministration`（235行）
  - `SemAccountView.route()` が真（`#/account/manage|passkeys|email` と、メールの確認リンク `?addition=`・`?change=`） → `loadAccount`（190行）
  - `#/profile` → `loadProfile(person.id)`（193行）、`#/profiles/{id}` → 他人のプロフィール
  - それ以外 → `unconnected()`（240〜245行。`#/admin/users` を全体管理者以外が開くと「サービス管理を表示できません」）
- 通知画面以外へ移ると `SemNotificationView.leave()` を呼ぶ（246行の冒頭。対象は `#/notifications/manage`・`#/account/notifications` の2つ）。
- 7.5秒の自動再取得（251行 `autoTick`）の対象：`#/events/*`・`#/profiles/*`・`#/profile`・`#/messages`・`#/invitations/manage`・`#/admin/users`・`#/notifications/manage`・`#/account/notifications`・`#/account/manage`・`#/account/passkeys`・`#/account/email`。`SemAccountView.active()`・`SemAdminUsers.editing()`・`SemEventView.editing()`・ダイアログ表示中は止める。
- Push推奨の案内（T67。75〜95行）：通知画面の2経路では出さない（81行）。「通知の設定を開く」は `#/notifications/manage` へ移す（91行）。

### 3.3 アカウント（`ProductUI/account-view.js`）

- 経路（7行・43行）：`#/account/manage`（見出し「アカウント管理」、メールの要約＋パスキー表）、`#/account/passkeys`（「パスキー管理」）、`#/account/email`（「メールアドレス変更」）。メールの確認リンク `#/account/passkeys?addition=…`・`#/account/email?change=…` はトークンを取り込んでURLから消す（44〜62行）。
- 表示（273〜284行 `content()`）：`#account-scope`（説明）・`h1`・`.account-email-summary`（`#account-email`・`#manage-email`。hubだけ）・パスキー表（`#account-delete-{n}`・`#add-passkey`）・`<details>運用者の緊急復旧</details>`。hub の `section` には `.account-management-hub` が付く。
- 追加・メール変更の手続き中は、画面全体を手続きの画面（`.flow-steps`・`#cancel-account-flow`「アカウント管理へ戻る」）に置き換える（76〜100行・221行）。
- 画面移動のたびに状態を捨てる（36行 `hashchange` → `reset()`）。
- 読取：`/api/ui/account` と `/api/account/passkeys/state` を同時に読み、本人IDの一致を確かめる（`authentication.js` 188行）。失敗すると画面全体を「アカウント情報を表示できません」に置き換える（190行）。

### 3.4 プロフィール（`ProductUI/profile-view.js`）

- 本人画面（12〜15行）：`.profile-layout` の中に `section.panel.profile-card`（`h1`＝表示名・`#edit-profile`・SNS・自己紹介・`#member-profile-link`）と `#profile-history`（参加登録の履歴）、右に `aside.panel.profile-qr`（プロフィールQR）。末尾に `#profile-scope` と `#auth-status`。
- **`#/profile` という経路名に4か所で直接依存している**：51行（`hashchange` で `#/profile` 以外ならQRの状態を捨てる）、75行（保存のお知らせの表示）、95行（保存後の読み直し）、273行（QR欄の描画は `location.hash==='#/profile'` のときだけ）。`authentication.js` 193行でも `ownPage:location.hash==='#/profile'` で本人画面かどうかを決めている。
- 読取：`/api/ui/profiles/{本人ID}`（表示）、`/api/ui/profile/editor`（編集用）、QRは `/api/ui/profile/qr`。

### 3.5 通知管理（`ProductUI/notification-view.js`）

- 表示（297〜305行 `render()`）：`app.innerHTML` を丸ごと書き換える。区画は3つ。
  1. `section.panel.notification-device#push-device`（`h1`「通知管理」・`h2`「通知許可設定」・`#browser-notification-permission`・`#push-binding`・`#enable-push`・`#disable-push`・`#push-message`・`#push-denied`）＝**この端末のPush許可（T09）**
  2. `#notification-preferences`「通知の受け取り設定」（任意通知Push・日次ダイジェストのオプトアウト）
  3. `.notification-definitions`「通知事項の定義」「本人のイベント別開始通知」（`#notification-event` でイベントを選び、パートごとにON/OFF。管理者にはイベント別ルール）
- 端末のPushの操作（224〜230行 `bindPush(v,ctx)`）が使う値は `v.actorId` だけ。許可要求・Service Worker登録・購読の生成は `enable()` の中だけ（2〜5行のコメントと静的検査）。
- 公開関数（319行）：`valid, render, permission, leave, signOut, afterLogin, sessionLost, deviceState`。区画1だけを別の場所へ描く関数は**まだ無い**。
- 読取：`/api/ui/notifications`（索引と受け取り設定）、`/api/ui/events/{id}/notifications`（選択イベント）、Pushは `/api/ui/push/config`・`/api/ui/push/current/status` ほか。

### 3.6 サービス管理（`#/admin/users`）

- 組み立ての順（事実）：`invitation-administration-view.js` 156行が `h1`「サービス管理」と `#unconnected-scope`（接続範囲の説明）を描き、157行が招待台帳 `.invitation-admin-ledger` を足す。続いて `admin-users-view.js` の `mount()`（71〜80行）が `#unconnected-scope` の直後へ `section#admin-users`「ユーザーアカウント」（`table.account-table`・`.account-name`／`[data-account-id]`・`#admin-users-prev|next`）を入れ、`mountSite()`（140〜166行）が「サイトの基本設定」「任意通知のPush配信」「演奏パートのプリセット」「プロフィールの追加設問」「サイトの既定テーマ」「テーマ定義」を差し込む。
- 「✎ サービス設定を編集」（`#begin-site`）の1つの編集モードで、**全体管理者の権限もサイト設定などと一緒に下書きにし、最後に「変更を保存」で順に確定する**。保存順は `サイト設定→Push配信→テーマ→プリセット→プロフィールの追加設問→権限`（377行・387行の `label:`）。編集中はアカウント表の表示名ボタン以外と招待台帳を無効にする（218〜223行 `lockOthers`）。
- アカウント表の行を押すと、閲覧専用プロフィール・権限・認証のリセット（復旧の開始）のモーダルを出す（1196〜1212行）。復旧は下書きに触れない即時操作。
- 読取：`/api/ui/admin/users`（`/page/{n}`）・`/api/ui/administration/invitations`・サイト設定・Push配信・プリセット・設問など（`authentication.js` 235行）。
- 残っている「未接続」の文言（T36の候補。事実）：
  - `authentication.js` 241行・`invitation-administration-view.js` 156行・`admin-users-view.js` 66行・1202行：「プロフィールの編集などはまだ接続していません」。**要件F01では、本人以外のプロフィールを管理者が編集する機能は提供しない**ため、「未接続」ではなく「提供しません」が正しい。
  - `admin-users-view.js` 202行・222行：「招待の無効化・メンバー編集は未接続です」。招待の緊急失効は接続済み（IMPLEMENTATION-MAP の WP23 PR⑥）。
  - `authentication.js` 38行（ログイン画面「登録・保存等はまだ接続していません」）、158行（一覧「参加登録・曲の編集など…まだ接続していません」）：アカウント画面ではないが同じ種類の古い文言。
  - 最終ログイン：`Runtime/AdminUsersReader.cs` 14行「認証成功の記録の列がまだ無いため、現在は常にnull（不明）」。要件F01は認証成功に基づく表示を求めている。
  - パスキーの名前変更：`/api/account/passkeys/{action}` の操作は `add-*` と `delete-*` だけ（`src/Sem.Authentication/AccountPasskeyEndpoints.cs` 88〜144行）。要件F02の「識別名管理」のうち名前の変更は無い。

### 3.7 変更の制約になる静的検査（事実）

`scripts/authentication-source-checks.py`：

- 492行：`ProductUI/*.js` の一覧を固定（新しいJSファイルを作ると落ちる。作るなら `Program.cs` の配布許可リストの変更も要る）。
- 15行：`authentication.js` の `localStorage` の出現回数は7、`sem.push-nudge-day` の書込みは1回。
- 899行：`autoTick` の範囲に `window.SemAccountView.active()` などがあり、`refresh(true,true)` は1回。
- 1871〜1878行：許可要求・SW登録・購読の生成は `notification-view.js` の `enable()` の中だけ。`onclick=enable` と `enable(` はそれぞれ1回。他のビュー（`account-view.js` など）に `requestPermission`・`pushManager`・`serviceWorker` という語を書くと落ちる。
- 1889行：`window.SemNotificationView.render(` の直後200文字に `unauthorized:()=>profileFailure({unauthorized:true})`。
- 1890〜1891行：`autoTick` の中に `SemNotificationView` と小文字の `push` を書かない（経路名に `push` を含めると落ちる）。
- 1719〜1722行：`admin-users-view.js` の POST 先の一覧・`method:'POST'` が2回・保存順の `label:` が `['サイト設定','Push配信','テーマ','プリセット','プロフィールの追加設問','権限']`。
- 1734行：`authentication.js` と `invitation-administration-view.js` に「アカウントの削除は提供しません」、`authentication.js` に「全体管理者の権限の変更」。
- 1718行：`role_ui` は `admin-users-view.js` の「全体管理者の権限（WP22 PR②）」節から「復旧API」節までを切り出して検査する（節の見出しコメントを変えると落ちる）。

`scripts/ui-inventory-checks.py` 25行は `src/Sem.Web/wwwroot/*.js`（固定mock）だけを調べ、`ProductUI` は見ない。`scripts/ui-inventory-browser.cjs` 23〜24行は `.demo-bar`・`[data-demo]` のあるdemo配置だけで動く。

### 3.8 サーバーがメールに書く経路（事実）

`src/Sem.Authentication/AccountPasskeyService.cs` 229・266行 `#/account/passkeys?addition=`、`EmailChangeService.cs` 266行 `#/account/email?change=`、`PasskeyRecoveryService.cs` 422行 `#/account/recovery?token=`、`JoinService.cs` 184行 `#/account/enrollment?token=`。送信済みのメールが期限内に開かれるため、**これらの経路は変えない**。

### 3.9 合成認証ホスト（`tests/Sem.Authentication.Fixture/Program.cs`）

パスキー追加・メール変更・復旧・特権初期設定・ユーザー一覧の検査は、製品ホストではなくこの合成ホストで動く。ここにある読取APIは `/api/ui/events`・`/api/ui/appearance`・`/api/ui/messages/unread`・`/api/ui/account`・`/api/ui/admin/users`・`/api/ui/administration/invitations` だけで、**`/api/ui/profiles/*`・`/api/ui/notifications`・`/api/ui/push/*` は無い**（106〜251行）。

---

## 4. 目標の画面構成

### 4.1 画面の一覧（提案）

| 画面 | 経路 | 見られる人 | 中身 | 使う既存API |
|---|---|---|---|---|
| マイアカウント（新） | `#/account` | ログインした本人 | プロフィール（カード・編集・QR）、参加登録の履歴、メールアドレスとパスキー、この端末の通知（Push許可） | `/api/ui/profiles/{本人}`・`/api/ui/profile/editor|text|image|qr`・`/api/ui/account`・`/api/account/passkeys/state`・`/api/account/passkeys/*`・`/api/account/email/*`・`/api/ui/push/*` |
| パスキーの追加・メール変更の手続き | `#/account/passkeys`（`?addition=`）・`#/account/email`（`?change=`） | 本人 | 今の手続き画面のまま。戻り先をマイアカウントにする | 同上 |
| 通知管理 | `#/notifications/manage` | 本人（管理者はイベント別ルールも） | 受け取り設定・本人のイベント別開始通知・管理者のルール。端末のPush許可はマイアカウントへの案内に置き換える（Q57） | `/api/ui/notifications`・`/api/ui/events/{id}/notifications`・`/api/ui/notification-preferences` ほか |
| サービス管理 | `#/admin/users` | 全体管理者 | サイトの基本設定・Push配信・プリセット・追加設問・テーマ・招待台帳。**ユーザーアカウント表と権限の下書きは外す** | 今と同じ（`/api/ui/admin/users` は読まなくなる） |
| ユーザー一覧（＝サービス内アカウント管理。新） | `#/admin/accounts` | 全体管理者 | ユーザーアカウント表（表示名・権限・最終ログイン）、行のモーダル（閲覧専用プロフィール・権限・認証のリセット）、権限の編集モード | `/api/ui/admin/users`・`/api/ui/admin/users/page/{n}`・`POST /api/ui/admin/users/roles`・`/api/admin/recovery/*` |

権限の考え方は今と変えない（サーバーが毎回DBで現在権限を確かめる）。画面の出し分けは表示だけで、認可の根拠にしない。

### 4.2 マイアカウントの並び・見出し（案。Q55で確認）

**案A（推奨）：プロフィールを先頭、認証と端末設定を後ろ**

```
h1 マイアカウント
├ プロフィール（h2）……カード・「プロフィールを編集」・SNS・自己紹介・「公開時の表示を確認」
│   └ 右（狭い画面では上）に プロフィールQR（h2）
├ 参加登録したイベント・曲・パート（h2）
├ メールアドレスとパスキー（h2）……メールアドレス・「メールアドレスを変更」・パスキー表・「パスキーを追加」
├ この端末の通知（h2）……ブラウザーの許可状態・本人への紐付け・「この端末の通知を有効にする／解除」
└ 運用者の緊急復旧（details）
```

- 理由：利用頻度が高いのはプロフィールの確認・編集で、メール・パスキーの操作はまれ。端末の通知は一度設定すれば触らない。
- 案B：認証（メール・パスキー）を先頭にする。安全上の操作を目立たせたい場合。
- 案C：ページ内タブ（プロフィール／ログインとセキュリティ／通知）。1画面に収まるが、タブの記憶・ARIA・検査の追加が増える（T53のタブ記憶の仕組みとも重なる）。

メニューの名前は「マイアカウント」（推奨。Q55）。今の「プロフィール管理」「アカウント管理」の2項目を1項目にする。

### 4.3 マイアカウントの作り（提案）

- **新しいJSファイルは作らない。** 組み立ては `account-view.js`（新関数 `myAccount()` など）、読込は `authentication.js` に `loadMyAccount()` を足す。
- **区画ごとに読み、区画ごとに失敗を表示する。** プロフィールの読取に失敗しても、メール・パスキーと端末の通知は表示する（逆も同じ）。401だけは今と同じくログインへ戻す。サービス管理の `loadAdministration`（235行）と同じ流儀。
- プロフィール区画は `SemProfileView.content()` に「本人の統合画面」の描き方を足す（`h1` を `h2` にする、`#auth-status` を重複させない）。**`profile-view.js` の `#/profile` 直書き4か所（51・75・95・273行）と `authentication.js` 193行**は、「本人のプロフィールを表示している経路か」を返す1つの判定（`#/profile` または `#/account`）にまとめる。
- メール・パスキー区画は `SemAccountView.content()` の hub 部分を区画として返す関数を足す。手続き（追加・メール変更）は今の手続き画面（`#/account/passkeys`・`#/account/email`）へ移して行い、「アカウント管理へ戻る」は「マイアカウントへ戻る」（`#/account`）にする。
- 端末の通知区画は `SemNotificationView` に **`renderDevice(root,{actorId,unauthorized})` を足して公開** し、中で既存の `bindPush` を呼ぶ。`#push-device` 以下のDOM（id・文言）は今の区画1と同じにする。こうすると、許可要求・登録の処理は `notification-view.js` の `enable()` だけに残り、静的検査（3.7節 1871〜1878行）に合う。`account-view.js` には `requestPermission` などの語を書かない。
- `refresh()` の `leave()` の対象（246行）と、Push推奨の案内を出さない経路（81行）に `#/account` を足す。案内の「通知の設定を開く」（91行）は `#/account` の端末の通知区画へ移す（Q57=A の場合）。
- 自動再取得（251行）の対象に `#/account` を足す。**自動再取得ではプロフィールとアカウントだけを読み直し、通知の索引（`/api/ui/notifications`）は読まない**（受け取り設定を通知管理に残す Q57=A なら、マイアカウントはそもそも通知の索引を使わない）。端末の通知区画は、今と同じく画面に入ったときと操作の直後だけ状態を読む。
- 読取の回数（推測）：自動再取得1回あたり、`/api/ui/appearance`・`/api/ui/messages/unread`・`/api/ui/profiles/{本人}`・`/api/ui/account`・`/api/account/passkeys/state` の5件程度。7.5秒ごとなら1分で40件程度。製品の読取制限 `sem-event-read` は IP ごとに 180件/分（`Runtime/EventDetailEndpoints.cs` 10行）で、他の画面と共有。

### 4.4 ユーザー一覧（サービス内アカウント管理）の作り（提案）

- 組み立ては `admin-users-view.js`、読込は `authentication.js`（`#/admin/accounts` の振り分けと、全体管理者以外への「表示できません」）。新しいJSファイルは作らない。
- 表と行のモーダル（閲覧専用プロフィール・権限・認証のリセット）は今の `panel()`・`open()` をそのまま使う。
- **権限の変更はこのページだけの編集モード**（「✎ 権限を編集」→下書き→「変更を保存」／「キャンセル」）にする。保存は既存の `POST /api/ui/admin/users/roles` の1要求（今の保存順の最後の段と同じ内容）。サービス管理の編集モードからは「権限」の段を外す。要件F01「全体管理者の権限変更は通常の下書き保存／取消」を保つ。
- サービス管理（`#/admin/users`）からは `/api/ui/admin/users` の読取とアカウント表をなくす。接続範囲の説明（`#unconnected-scope`）は書き直す。招待台帳はサービス管理に残す（Q62）。
- 合成認証ホストには `/api/ui/admin/users` があるため、ユーザー一覧の検査は今と同じく合成ホストで動かせる（3.9節）。

### 4.5 サーバーの変更が要るか

| 項目 | 要否 | 根拠 |
|---|---|---|
| マイアカウント・ユーザー一覧の画面 | **不要** | 使うAPIはすべて既存（4.1節）。経路はハッシュでサーバーに届かない |
| `Program.cs` の配布許可リスト | **不要** | 新しいJSファイルを作らない（3.7節 492行） |
| メールに書く経路 | **不要**（変えない） | 3.8節 |
| 合成認証ホスト | **不要** | マイアカウントの検査は製品ホストで行い、合成ホストではユーザー一覧と手続き画面だけを検査する（9章） |
| パスキーの名前変更（T36候補） | **要る**（新しいAPIと検査） | 3.6節。T29・T62とは別タスクにする（Q61） |
| 最終ログインの記録（T36候補） | **要る**（新しい列＝migration、読取の変更） | 3.6節。`/sem-migration` の手順で別タスクにする（Q61） |

---

## 5. 本人の通知許可管理（端末のPush許可）

### 5.1 関係するタスク

| タスク | 中身 | マイアカウントとの関係 |
|---|---|---|
| T09（完了） | この端末のPush登録・開始通知設定 | 端末の区画（`#push-device`）の中身そのもの。区画をマイアカウントへ移す |
| T67（完了・実機確認V11は未実施） | Pushを有効にしていない利用者へ1日1回の案内 | 案内の行き先を `#/account` の端末の区画へ変える（3.2節 91行）。V11 の手順（「通知管理の画面へ移る」）も書き換えが要る |
| T40（案から） | 端末別テスト通知と全端末管理（QPUSH＝C） | 全端末の一覧・遠隔解除は、今後マイアカウントの端末の区画の下に足すのが自然（推測）。本書では作らない。要件F11の段階承認（テストボタン・全端末一覧は後続）を守る |
| T64・T65 | メール／Pushの独立した有効化、利用者ごとの既定と「あなたへの通知」タブ | 受け取り設定（オプトアウト）の置き場所はT64・T65で作り直すため、今回は通知管理に残す案（Q57=A） |

### 5.2 実機でしか確かめられないことの切り分け

| 確かめること | どこで確かめるか |
|---|---|
| 区画の表示・ボタンの有効／無効・許可状態4種（未選択・許可・拒否・非対応）の出し分け・許可要求を押すまで出さないこと | CI（`notification-browser.cjs` の4分岐、`push-browser.cjs` の偽の送信器・合成VAPID鍵）。マイアカウントでも同じ検査を通す |
| 許可→SW登録→購読→登録APIの順、失敗・結果不明・401 | CI（`push-browser.cjs`） |
| OSの許可ダイアログ・iOSのホーム画面Webアプリ・Androidの実ブラウザー・通知の実到達・案内（1日1回）の実際の出方 | **実機だけ**（利用者の作業）。V11 を「マイアカウントへ移る」に書き換え、マイアカウントからの有効化・解除を確かめる実機検証を1件足す（切替PRの後） |

---

## 6. 経路の移行（提案。Q56で確認）

| 今の経路 | 追加・両対応の段階 | 切替の後 | 後片付けの後 |
|---|---|---|---|
| `#/profile` | 今のまま | 今のまま（メニューからは外れる） | `#/account` へ置き換え（`history.replaceState`） |
| `#/account/manage` | 今のまま | 今のまま（メニューからは外れる） | `#/account` へ置き換え |
| `#/account/passkeys`（トークンなし） | 今のまま | 今のまま | `#/account` へ置き換え（一覧はマイアカウントにある） |
| `#/account/passkeys?addition=…`・`#/account/email`・`#/account/email?change=…` | 今のまま | 今のまま | **残す**（手続き画面。メールのリンク先。3.8節） |
| `#/account/notifications`（mockの旧入口） | 今のまま | 今のまま | `#/account` へ置き換え（端末の設定の旧入口のため） |
| `#/notifications/manage` | 今のまま | 端末の区画を案内に置き換え | 同左 |
| `#/admin/users` | 今のまま（表もある） | 表と権限の段を外す | 同左 |
| （新）`#/account`・`#/admin/accounts` | 追加 | メニューに出す | 同左 |

`#/profiles/{本人ID}`（公開時の表示の確認）は変えない。

---

## 7. 壊れる検査の洗い出し

凡例：**確実**＝提案どおりに進めると、どこかの段階で必ず書き換えが要る。**条件付き**＝進め方（経路を畳むか、DOMのidを保つか、メニューの位置）次第で壊れる。各行の「段階」は9章のPR番号。

### 7.1 ブラウザー検査（確実：12ファイル）

| # | ファイル（CIでの呼ばれ方） | 行 | 前提にしている内容 | 壊れる段階 |
|---|---|---|---|---|
| 1 | `menu-browser.cjs`（全接続回帰で実行） | 7・13 | 本人のメニュー項目が `['イベント一覧ページ','プロフィール管理','アカウント管理','通知管理','招待管理','ログアウト']`、管理者は先頭に `サービス管理・メール送信設定・全体の監査履歴` と**完全一致** | PR-3（マイアカウント）・PR-7（ユーザー一覧） |
|  |  | 15 | メール送信設定・全体の監査履歴を除いた項目が**固定mockのメニューと完全一致** | PR-3・PR-7 |
| 2 | `product-authentication-browser.cjs`（全接続回帰） | 158〜159 | `#/profile` の本人プロフィールを固定mockと比較（`#app .profile-card`・`.profile-avatar`・`.profile-card h1`・`.profile-answer`・`.profile-event` の寸法・書体・配色） | PR-4（`#/profile` を畳むとき） |
|  |  | 160 | メニューの `a[href="#/profile"]` を押すと `#edit-profile` が出る。`#member-profile-link` | PR-3 |
|  |  | 171 | メニューの `a[href="#/account/manage"]` を押すと `.account-management-hub` と `#account-email` | PR-3 |
|  |  | 172〜174 | `#/account/manage`・`#/account/passkeys` を固定mockと比較（`#app section.panel` の最初・`#app h1`・`#app table`・`#app th`・`#app tbody td`・`.account-email-summary`）、`a[href="#/account/email"]` の最後 | PR-4 |
|  |  | 175〜178 | `#/account/manage` で `/api/ui/account` を止める・503・他人のDTO・401 のとき `#account-email`・`#app tbody` が消え `#retry-account` が出る | PR-4 |
| 3 | `account-input-browser.cjs`（全接続回帰） | 7〜22 | `#/account/email` の入力・確認モーダルと固定mockの比較 | 条件付き（手続き画面を残せば壊れない） |
|  |  | 26〜27 | `#/account/manage` で `#add-passkey`→`.flow-steps`、固定mockと比較（`.preview-page`・`#app .panel`・`#app h1`）、`#cancel-account-flow` で戻ると `#account-email` | PR-4（戻り先が `#/account` になる段階。PR-1で戻り先を変える場合はPR-1） |
|  |  | 30〜34 | `#/account/manage` の `#account-delete-0`・`#retry-account`・`#app tbody` の数、失敗で画面全体が消えること | PR-4 |
| 4 | `account-passkey-browser.cjs`（合成ホスト・`SEM_FOCUSED_ACCOUNT_PASSKEY`） | 103・165・255・513 | `#/account/passkeys` を開く | PR-4（トークンなしの `#/account/passkeys` を畳むとき） |
|  |  | 182 | 固定mockを `#/account/manage` で開いて段階を進める（mock側。製品の経路変更では壊れない） | — |
|  |  | 205〜215 | `#app tbody tr td:first-child` がキー名だけ、`#account-scope` の文言、`#/account/manage`・`#/account/passkeys` の一覧を固定mockと比較（`#app section.panel`・`#app h1`・`#app table`・`#app th`） | PR-4 |
|  |  | 208（ループ） | 合成ホストで `#/account/manage` を開く。**合成ホストにはプロフィール・通知のAPIが無い**（3.9節）ため、ここをマイアカウントへ向けると区画の失敗表示になる | PR-4 |
| 5 | `account-email-browser.cjs`（合成ホスト・`SEM_FOCUSED_ACCOUNT_EMAIL`） | 363〜365 | 変更完了後に `#/account/manage` を開き `#account-email` が新しいアドレス | PR-4 |
|  |  | 107・188・227・326・612・639 | `#/account/email`（`?change=`）の手続き画面 | 壊れない（手続き画面は残す） |
| 6 | `notification-browser.cjs`（全接続回帰） | 20〜24 | `#/notifications/manage` に `.notification-device,.notification-definitions` が**2つ**、`#enable-push`・`#disable-push` が無効、`#push-binding`「未登録」 | PR-3（端末の区画を通知管理から外すとき） |
|  |  | 27〜29 | 固定mockと比較（`#app .preview-page > section.panel`・`#app h1`・`#app h2`・`.notification-definitions`・`#enable-push`） | PR-3 |
|  |  | 35 | `#/account/notifications` で `#app h1` が「通知管理」 | PR-3（旧入口の行き先を変えるとき）またはPR-4 |
|  |  | 44〜50 | 許可状態4種：`#/notifications/manage` で `#browser-notification-permission`・`#push-binding` | PR-3 |
| 7 | `push-browser.cjs`（`SEM_FOCUSED_PUSH`） | 110・140・264 | 画面に入る補助関数が `#/notifications/manage` を開き `#notification-event` を待つ（13か所で `#notification-event` を待つ） | PR-3 |
|  |  | 132〜258 | `#enable-push`・`#disable-push`・`#push-binding`・`#push-message`・`#push-denied`・`#browser-notification-permission` | 壊れない（idを保つ。経路だけ変える） |
| 8 | `admin-users-browser.cjs`（合成ホスト・`SEM_FOCUSED_ADMIN_USERS`） | 102〜103・318 | `#/admin/users` を開き `#admin-users table.account-table` を待つ | PR-7 |
|  |  | 171〜180 | 全体管理者以外は `#/admin/users` で「サービス管理を表示できません」、`#admin-users,table,[data-account-id]` が0、メニューに `#/admin/users` が無い | PR-7（新経路の拒否・メニューの検査を足す） |
|  |  | 190〜209 | 表の3列・100件のページ送り・`#admin-users button` が 100+2 | PR-7 |
|  |  | 215 | 追加設問区画の失敗表示と同時に `#admin-users table.account-table` が1つ（同じ画面にある前提） | PR-7 |
|  |  | 255〜257 | `#admin-users` に印を付け、定期読取で作り直さない | PR-7 |
|  |  | 444〜468 | 固定mockを `#/admin/users` で開き、`#app > section` のうち h2「ユーザーアカウント」の区画と比較 | PR-7（製品側の経路を変える。mock側は `#/admin/users` のまま比べられる） |
| 9 | `service-settings-browser.cjs`（`SEM_FOCUSED_SERVICE_SETTINGS`） | 78・664 | 画面に入る補助関数 `visit()` が `#admin-users tbody tr` と `#begin-site` を待つ。**権限以外の4節（サイト設定・Push配信・保持日数・送信時刻）も同じ `visit()` を使う** | PR-7 |
|  |  | 80・105・110・115〜188・131・184 | 権限の節：`[data-account-id]`・`#admin-users-notice`・h2に「ユーザーアカウント」、編集モードで `.account-name` だけ有効、保存後の表 | PR-7（権限の節をユーザー一覧へ移す） |
|  |  | 124 | 一般利用者に `.account-table,[data-account-id]` が0、メニューに `#/admin/users` が無い | PR-7（新経路の検査を足す） |
|  |  | 651・921 | 失敗時に残る区画の一覧に `#admin-users`、診断に `#admin-users-notice` | PR-7 |
| 10 | `theme-settings-browser.cjs`（`SEM_FOCUSED_THEME_SETTINGS`） | 84 | `visit()` が `#admin-users tbody tr` を待つ | PR-7 |
| 11 | `event-admin-browser.cjs`（`SEM_FOCUSED_EVENT_ADMIN`） | 1086 | プリセットの編集モードで `#admin-users button:not(.account-name)` が無効、`#admin-users .account-name` が有効 | PR-7 |
|  |  | 1048 | `#/admin/users` を開くたびの読取を16件と見積もる（読取予算） | 壊れない（読取が1件減るだけ） |
|  |  | 1266 | `#/profile` で `#edit-profile` を待ち `.profile-answer h3` を読む | 条件付き（7.2節） |
| 12 | `privileged-setup-browser.cjs`（合成ホスト・`SEM_FOCUSED_SETUP`） | 484〜487 | 初期設定の後、`#/admin/users` で `#admin-users table.account-table` に本人が「特権」として出る | PR-7 |

### 7.2 ブラウザー検査（条件付き：7ファイル）

| ファイル | 行 | 前提 | 壊れる条件 |
|---|---|---|---|
| `mail-settings-browser.cjs`（`SEM_FOCUSED_MAIL_SETTINGS`） | 189〜195 | 管理者のメニューで「メール送信設定」が「サービス管理」の**直後** | 「ユーザー一覧」を両者の間に入れる場合（Q58の推奨の位置）。1行の書き換えで済む |
| `profile-editor-browser.cjs`（全接続回帰） | 9・21・31 | `#/profile` と `#edit-profile`、mockの比較 | `#/profile` を畳み、かつ置き換え先で `#edit-profile` を保たない場合 |
| `profile-save-browser.cjs`（`SEM_FOCUSED_PROFILE_SAVE`） | 123・167〜215 | `#/profile`、`#edit-profile`、`aside.profile-qr`・`#issue-profile-qr`・`#profile-qr-url`・`.profile-qr strong` | 同上。**QR欄の描画が `#/profile` に依存している（profile-view.js 273行）ため、判定をまとめずに経路だけ変えると、QR欄が「確認しています」のまま止まる** |
| `appearance-browser.cjs`（全接続回帰） | 13 | `#/profile` で `#edit-profile` を待ち、配色トークンを固定mockと比較 | 同上 |
| `appearance-editor-browser.cjs`（全接続回帰） | 15・19・27・30・35・44 | `#/profile` で `#edit-profile` を待つ | 同上 |
| `message-browser.cjs`（全接続回帰） | 44・60 | 受信箱から `#/profile` へ移り `#edit-profile` を待つ（遅延応答の破棄） | 同上 |
| `public-answer-browser.cjs`（全接続回帰） | 16 | 回答者のリンクから `#profile-scope` が出る（他人の `#/profiles/{id}`） | 他人のプロフィール画面のidを変える場合だけ（本書では変えない） |

`invitation-administration-browser.cjs` 20行・`invitation-admin-write-browser.cjs` 13行（招待台帳が `#/admin/users` にある前提）は、招待台帳をサービス管理に残せば壊れない（Q62）。

### 7.3 静的検査

| ファイル | 行 | 内容 | 壊れる段階 |
|---|---|---|---|
| `authentication-source-checks.py`（**確実**） | 1722 | 保存順の `label:` が `[…,'権限']` で終わる | PR-7（サービス管理から権限の段を外す） |
|  | 1719〜1720 | POST先の一覧・`method:'POST'` の回数 | 条件付き（ユーザー一覧の保存を同じ保存関数で行えば変わらない） |
|  | 1718 | `role_ui` の節の見出しコメント | 条件付き（見出しコメントを保てば壊れない） |
|  | 1734 | 「アカウントの削除は提供しません」「全体管理者の権限の変更」の文言 | 条件付き（文言を整理するT36のPRで、この文言を残す） |
|  | 1871〜1891 | 許可要求などは `enable()` だけ、`autoTick` に `push` を書かない、`render(` の後の `unauthorized` | 条件付き（4.3節の作り方なら壊れない。経路名に `push` を使わない） |
|  | 492 | `ProductUI/*.js` の一覧 | 新しいJSファイルを作らなければ壊れない |
| `ui-inventory-checks.py`・`tests/fixtures/ui-route-baseline.json`・`ui-inventory-browser.cjs`・`runtime-browser.cjs` | — | 固定mock（demo配置）だけを見る（3.1節・3.7節） | **壊れない** |

### 7.4 件数のまとめ

- 確実に壊れる：**13ファイル**（ブラウザー検査12＋静的検査1）。
- 条件付き：**7ファイル**（ブラウザー検査。7.2節）。進め方の推奨（DOMのidを保つ、判定を1つにまとめる、招待台帳を残す）に沿えば、`mail-settings-browser.cjs` の1行以外は壊れない見込み（推測）。
- 壊れない：`ui-inventory-checks.py`・`ui-route-baseline.json`・`ui-inventory-browser.cjs`・`runtime-browser.cjs`・`invitation-*-browser.cjs`。

---

## 8. 失敗のリスクを下げる進め方

1. **追加**：新しい経路（`#/account`・`#/admin/accounts`）を足す。既存の経路・DOM・メニューは1文字も変えない。新しい経路の検査を足す。この段階で既存の検査は1つも壊れないはず。
2. **検査の両対応化**：壊れる予定の検査（7章）を、経路・待つ要素を引数にして、**今の経路でも新しい経路でも通る形**にする。製品コードは変えない。CIで今の経路のまま全部通ることを確かめる。
3. **切替**：メニューと行き先を新しい経路へ変え、古い区画（通知管理の端末の区画、サービス管理のアカウント表と権限の段）を外す。両対応にした検査の引数を新しい経路へ切り替える。
4. **後片付け**：古い経路を置き換え（`replaceState`）にし、検査の両対応の分岐と、古い経路だけを見ていた固定mockとの比較を整理する（Q60）。

その他の注意：

- ブラウザー検査はCIでだけ動くため、各PRで「CIで確認した／未実施」を分けて報告する。ローカルでは静的検査（`python3 scripts/authentication-source-checks.py` など）と `dotnet build` まで。
- 合成認証ホストで動く検査（`account-passkey`・`account-email`・`admin-users`・`privileged-setup`）は、マイアカウントへ向けない（プロフィール・通知のAPIが無い。3.9節）。手続き画面とユーザー一覧だけを合成ホストで検査する。
- 同じ機能のPRが2回続けてCIで失敗したら止めて知らせる（CLAUDE.md の自律サイクル）。

---

## 9. PR分割案（1接続＝1PR）

順番の推奨：T62（PR-1〜4）→ T29（PR-5〜8）→ T36（PR-9）。T62は権限に触れず、T29は権限の編集を動かすため、先に画面の組み替えの型をT62で固める（推測にもとづく提案。逆順でも依存は無い）。メニューは両方が触るので、PR-3とPR-7は同時に開かない。

| PR | タスク | 中身 | 製品コードの変更 | 検査の変更・観点 |
|---|---|---|---|---|
| PR-1 | T62 追加 | `#/account`（マイアカウント）。区画ごとの読取と失敗表示。`profile-view.js` の本人経路の判定を1つにまとめる。`SemNotificationView.renderDevice()` を足す。`leave()`・案内を出さない経路・自動再取得に `#/account` を足す。メニュー・既存経路は変えない | `account-view.js`・`profile-view.js`・`notification-view.js`・`authentication.js` | 新しい検査（全接続回帰から呼ぶモジュールを1つ足す）：本人だけ・区画ごとの失敗（プロフィール503でもパスキー表が出る、など）・401で全区画が消える・他人のDTOを拒否・自動再取得で入力とフォーカスを保つ・開くだけでは許可要求0・4幅×明暗で横はみ出しなし。`push-browser.cjs` に `#/account` からの有効化・解除を1往復足す。静的検査（3.7節）がそのまま通ること |
| PR-2 | T62 両対応化 | 製品コードは変えない | なし | `push-browser.cjs` の画面に入る補助関数・待つ要素を引数にする。`notification-browser.cjs` の端末の区画の検査を関数にまとめ、経路を引数にする。`menu-browser.cjs` の期待値を1つの表から作る。今の経路のままCIで全部通ること |
| PR-3 | T62 切替 | メニューを「マイアカウント」1項目に。案内の行き先を `#/account` へ。通知管理の端末の区画を、マイアカウントへの案内に置き換える（Q57=A） | `authentication.js`・`notification-view.js` | `menu-browser.cjs`（7・13・15行）、`product-authentication-browser.cjs`（160・171行）、`notification-browser.cjs`（20〜50行）、`push-browser.cjs` の引数を新経路へ。固定mockとのメニュー比較は「製品で名前を変えた項目」を対応表で読み替える（Q60）。V11 の手順を書き換え、マイアカウントでの実機検証を `verifications` に足す |
| PR-4 | T62 後片付け | `#/profile`・`#/account/manage`・トークンなしの `#/account/passkeys`・`#/account/notifications` を `#/account` へ置き換え。手続き画面の戻り先を `#/account` に | `account-view.js`・`authentication.js`・`profile-view.js` | `product-authentication-browser.cjs`（158〜159・172〜178行）、`account-input-browser.cjs`（26〜34行）、`account-passkey-browser.cjs`（103・165・205〜215・255・513行）、`account-email-browser.cjs`（363行）。固定mockとの比較は、手続き画面（mockと同じDOM）だけ残し、統合画面は製品だけの検査（幅・はみ出し・明暗・フォーカス）へ置き換える（Q60）。`#/profile` を待つ検査（7.2節）は、置き換え後も `#edit-profile` などのidが出ることを確かめる |
| PR-5 | T29 追加 | `#/admin/accounts`（ユーザー一覧）。表・行のモーダル・復旧の開始・権限の編集モード（このページだけ）。全体管理者以外は「表示できません」。サービス管理・メニューは変えない | `admin-users-view.js`・`authentication.js` | `admin-users-browser.cjs` に新経路の節を足す（合成ホスト。表・100件のページ送り・拒否表示・未ログイン・復旧の開始）。`service-settings-browser.cjs` に新経路での権限の節を足す（下書き・保存・409・401・429・結果不明・二重送信）。保存は既存の保存関数を使い、静的検査1719〜1722行を変えずに通す |
| PR-6 | T29 両対応化 | 製品コードは変えない | なし | `service-settings-browser.cjs`・`theme-settings-browser.cjs` の `visit()` を `#begin-site` だけ待つ形に。`event-admin-browser.cjs` 1086行と `privileged-setup-browser.cjs` 484〜487行を、表がどちらの経路にあっても通る形に。`admin-users-browser.cjs` の主な流れの経路を引数に |
| PR-7 | T29 切替 | メニューに「ユーザー一覧」（位置はQ58）。サービス管理からアカウント表・`/api/ui/admin/users` の読取・保存順の「権限」の段を外し、接続範囲の説明を書き直す | `admin-users-view.js`・`authentication.js`・`invitation-administration-view.js` | 7.1節 #8〜#12 を新経路へ。`authentication-source-checks.py` 1722行の保存順から「権限」を外し、ユーザー一覧の保存が権限だけであることを足す。`menu-browser.cjs`・`mail-settings-browser.cjs`（位置による）。一般利用者・担当管理者にユーザー一覧のメニューも表も出ないこと |
| PR-8 | T29 後片付け | 両対応の分岐を消す | なし（またはごく小さい） | 検査の両対応の分岐を消す |
| PR-9 | T36 | アカウント・招待まわりの古い「未接続」の文言を、実際の状態（「提供しません」「接続済み」）へ直す（3.6節） | `authentication.js`・`admin-users-view.js`・`invitation-administration-view.js` | 静的検査1734行の文言を保つ。文言を見ている検査（`admin-users-browser.cjs` 224・228行の「アカウントの削除は提供しません」など）が通ること |

T36 のうちサーバーの変更が要るもの（パスキーの名前変更・最終ログインの記録）は、Q61 の回答に応じて別タスクとして台帳に起こす。

---

## 10. リスク

| リスク | 影響 | 対策 |
|---|---|---|
| 区画を1画面に集めると、1つのAPIの失敗で全体が消える作りになりやすい | 合成ホストの検査が通らない／一時的な失敗で本人がメール・パスキーを操作できない | 区画ごとに読み、失敗を区画ごとに表示する（4.3節）。401だけは全体をログインへ |
| `profile-view.js` が `#/profile` に直接依存（4か所） | マイアカウントでQR欄が出ない・保存後に読み直さない | 判定を1つにまとめる（PR-1）。`profile-save-browser.cjs` のQRの流れを `#/account` でも通す |
| 端末の区画を別の場所に描くと、許可要求の処理が2か所に増えやすい | 静的検査1871〜1878行が落ちる／画面を開いただけで許可を要求する危険 | `notification-view.js` に描画関数だけを足し、`bindPush`・`enable` は1つのまま（4.3節） |
| 自動再取得の読取が増える | 読取制限（IPごと180件/分、他画面と共有）に近づく。CIの読取予算（`event-admin-browser.cjs` 1048行など）に影響 | マイアカウントでは通知の索引を読まない。端末の状態は画面に入ったときと操作の直後だけ |
| 画面全体を描き直すと、入力中の内容・フォーカス・スクロールが消える | メール入力・QRのURL選択が消える | 今の `loadAccount`（190行）の入力・選択範囲の復元と、QRの `qrPaint` の復元を区画単位で使う |
| 権限の編集が切替前に2か所（サービス管理とユーザー一覧）にある | 利用者が混乱する。下書きの二重化 | PR-5〜PR-7を続けて進め、間を空けない。サーバーは `expectedIsAdmin` で古い下書きを拒否するため、データの不整合は起きない（既存の仕組み） |
| 固定mockとの比較を外しすぎる | 見た目の崩れを見落とす | 手続き画面などmockと同じDOMの画面は比較を残す。外す画面は製品だけの検査（幅・はみ出し・明暗・フォーカス）を足す（Q60） |
| 要件 U07 と F13 の食い違い | 次の作業で古い要件に戻される | Q57 の回答後、要件の正本の U07 を直す |
| 実Push・OSの許可ダイアログはCIで確かめられない | 実機で動かない可能性が残る | 実機検証（V11の書き換えと1件追加）を `verifications` に載せ、未実施と明記する |
| 送信済みのメールのリンク | 経路を変えると、期限内のリンクが開けなくなる | メールに書く経路（3.8節）は変えない |

---

## 11. 利用者に確認が必要な未決事項（Q55〜Q62）

各問いの先頭が推奨。画面の並び・見出しは「進めながら確認する」とされているため、案を示して確認する形にしている。

- **Q55 マイアカウントの並び・見出し・メニュー名**
  - A（推奨）：プロフィール（QRを右）→参加登録の履歴→メールアドレスとパスキー→この端末の通知→運用者の緊急復旧。見出しは「マイアカウント」、メニュー名も「マイアカウント」（4.2節）
  - B：メールアドレスとパスキーを先頭にする
  - C：ページ内タブ（プロフィール／ログインとセキュリティ／通知）
- **Q56 マイアカウントのURLと古いURL**
  - A（推奨）：新しい `#/account` に作り、後片付けで `#/profile`・`#/account/manage`・トークンなしの `#/account/passkeys`・`#/account/notifications` を `#/account` へ置き換える。パスキー追加・メール変更の手続き画面とメールのリンク先は残す（6章）
  - B：今の `#/account/manage` を統合画面にする（固定mockとの比較と、合成ホストの検査が同じ経路で壊れるため、検査の書き換えが増える）
  - C：今の `#/profile` を統合画面にする
- **Q57 通知のどこまでをマイアカウントへ移すか**
  - A（推奨）：端末のPush許可（今の「通知許可設定」区画）だけを移す。通知管理には「この端末の通知はマイアカウントで設定します」の案内を置く。受け取り設定（任意通知Push・日次ダイジェストのオプトアウト）と本人のイベント別開始通知は通知管理に残す（T64・T65で作り直すため）。Push推奨の案内の行き先もマイアカウントにする
  - B：端末のPush許可と受け取り設定の両方を移す
  - C：端末の区画を両方の画面に出す
- **Q58 「サービス内アカウント管理」の範囲・名前・メニューの位置**
  - A（推奨）：ユーザー一覧のページ（表・閲覧専用プロフィール・権限・認証のリセット）を「サービス内アカウント管理」とし、メニュー名は「ユーザー一覧」、経路は `#/admin/accounts`、位置は「サービス管理」の直後（このとき `mail-settings-browser.cjs` の1行を書き換える）
  - B：Aと同じで、位置を「全体の監査履歴」の後ろにする（検査の書き換えは不要）
  - C：「ユーザー一覧」と「サービス内アカウント管理（1人ずつの管理）」を別々のページにする
- **Q59 全体管理者の権限の変更のしかた**
  - A（推奨）：ユーザー一覧ページだけの編集モード（下書き→「変更を保存」／「キャンセル」）。サービス設定の保存とは別にする（要件F01の下書き保存／取消を保つ）
  - B：サービス管理の編集モードに残し、ユーザー一覧は閲覧と復旧だけにする
  - C：1人ずつの即時保存（確認つき。要件F01の変更が要る）
- **Q60 固定mockと見た目を比べる検査の扱い**
  - A（推奨）：古い経路を畳むPRで、その画面のmockとの比較を、製品だけの検査（4幅×明暗・横はみ出し・フォーカス・失敗表示）へ置き換える。手続き画面などmockと同じDOMの画面は比較を残す。メニューのmock比較は、名前を変えた項目を対応表で読み替える
  - B：古い経路を残し続け、mockとの比較もそのまま残す
- **Q61 T36（招待・アカウント画面の未接続分）の分け方**
  - A（推奨）：古い「未接続」の文言の整理（3.6節）をT36としてPR-9で行う。パスキーの名前変更（新API）と最終ログインの記録（migration）は、それぞれ別タスクとして台帳に起こす。招待の通知のPush・メールはT58・T64の範囲に回す
  - B：上の全部をT36の中で続けて行う
  - C：文言の整理だけで T36 を完了にし、残りは起こさない
- **Q62 招待台帳の置き場所**
  - A（推奨）：サービス管理に残す（招待の検査2本を書き換えずに済む）
  - B：ユーザー一覧へ移す

---

## 12. 対象外（この設計で行わないこと）

- 固定mock（`src/Sem.Web/wwwroot/`）の変更。mock検査（`mock-checks.py`）を外すこと。
- 端末別テスト通知・全端末一覧（T40）、通知の作り直し（T64・T65）。
- 他人のプロフィールを管理者が編集する機能（要件F01で提供しない）、アカウントの削除。
- 実機・実メール・実Pushでの確認（利用者の作業。5.2節）。

## 付録A. 利用者の回答（2026-12-17）

- **Q55=B（別の並び）**：マイアカウントは次の2つの枠にまとめる。①**プロフィール枠**＝プロフィール、参加履歴。②**アカウント管理枠**＝メールアドレス、パスキー、通知設定。**緊急復旧は不要**（マイアカウントに置かない）。
- **Q56=A**：新しい経路 `#/account` を作り、古い経路は後片付けで置き換える。
- **Q57=B**：通知の設定もすべてマイアカウントへ移す（端末のPush許可に加え、受け取り設定とイベント別の開始通知も。通知管理の画面の扱いは、PR 分割の中で決める。要件 U07 の更新が要る）。
- **Q58=A**：ユーザー一覧はメニュー名「ユーザー一覧」、経路 `#/admin/accounts`、位置はサービス管理の直後。
- **Q59=A**：権限の変更は、ユーザー一覧ページだけの編集モードで行う。
- **Q60=A**：古い経路を畳む画面の、固定mockとの見た目の比較検査は、製品だけの検査に置き換える（手続き画面の比較は残す）。
- 未回答：Q61（T36 の範囲）・Q62（招待台帳）。T36 と招待台帳の移動は、回答までやらない。

- **Q61=A（追記）**：T36 は古い「未接続」の文言の整理だけを扱う。パスキーの名前変更（新しいAPI）と最終ログインの記録（migration）は別タスクに起こす。
- **Q62=A（追記）**：招待台帳はサービス管理に残す。
- 上の「未回答：Q61・Q62」は解消した。

---

## 付録B. 実装状況

- **T62 PR-1（実装）**：`#/account`（マイアカウント）を追加した。メニュー・既存の経路は変えていない（URLを直接開くと入れる）。
  - 構成（Q55=B）：h1「マイアカウント」→ 枠①「プロフィール」（`SemProfileView.content(…,{embedded:true})`。参加登録の履歴・プロフィールQRを含む）→ 枠②「アカウント管理」（`SemAccountView.content(…,'#/account')` のメールアドレス・パスキー、`SemNotificationView.renderDevice()` の端末の通知許可）。「運用者の緊急復旧」は置かない。受け取り設定・イベント別の開始通知は通知管理に残している（Q57=B の移行は PR-3 以降）。
  - 区画ごとに読み、失敗は区画ごとに表示する（`authentication.js` の `loadMyAccount`）。401だけは全体をログインへ戻す。本人以外の応答は拒否する。
  - 本人のプロフィール経路の判定は `profile-view.js` の `ownHash()`（`#/profile` または `#/account`）の1か所にまとめた。
  - 端末の通知は `renderDevice` が描画だけを足し、許可要求・登録・購読は既存の `bindPush`／`enable` のまま。開くだけでは許可を要求しない。自動再取得では端末の通知の区画を描き直さない。
  - パスキー追加は今の手続き画面（画面全体の置き換え）を使い、戻ると `#/account` へ復帰する。
  - 検査：`scripts/my-account-browser.cjs`（`SEM_FOCUSED_MY_ACCOUNT=1`。CIは `acceptance-browser-focused` の専用step）。
- 未実施：実機のOS許可ダイアログ、実Push、人の受入。PR-2 以降（両対応化・切替・後片付け）は未着手。
- **T62 PR-3（メニュー切替。範囲を絞って実施）**：共通メニューの「プロフィール管理」「アカウント管理」を「マイアカウント」1項目（`#/account`）にまとめ、Push推奨の案内の「通知の設定を開く」の行き先を `#/account` にした。固定mockのメニューとの比較は、製品の「マイアカウント」をmockの2項目へ読み替えて行う（Q60=A）。\n  - **この段階では移していないもの**：通知管理の端末の区画（`#push-device`）。マイアカウントと通知管理の両方に出るため、端末のPush許可は2か所から操作できる状態が続く。通知管理側の端末の区画を案内に置き換える変更（`notification-browser.cjs`・`push-browser.cjs` の経路の差し替えを伴う）と、旧経路 `#/profile`・`#/account/manage` の置き換えは、次のPRで行う。\n- **T62 PR-4（旧経路の置き換え）**：`#/profile`・`#/account/manage`・トークンなしの `#/account/passkeys`・`#/account/notifications` は、読取の前に `#/account` へ置き換える（`authentication.js` の `refresh` 冒頭。履歴を増やさない）。手続きの経路（`#/account/passkeys?addition=…`・`#/account/email`）とメールのリンク先は変えない。追加の手続きを取り消すと `#/account` へ戻る（完了のお知らせがあるときは、結果を見せるためにその画面に残る）。手続き画面の戻るボタンは「マイアカウントへ戻る」。固定mockとの本人プロフィール・アカウント管理一覧の比較は外し、置き換え・幅・明暗・はみ出しの検査に置き換えた（Q60=A。メンバー表示・手続き画面の比較は残す）。T62 は PR-1〜4 で完了（残：受け取り設定・イベント別開始通知のマイアカウントへの移行はQ57=Bの別タスク）。
- **T62 PR-3（メニュー切替。範囲を絞って実施）**：共通メニューの「プロフィール管理」「アカウント管理」を「マイアカウント」1項目（`#/account`）にまとめ、Push推奨の案内の「通知の設定を開く」の行き先を `#/account` にした。固定mockのメニューとの比較は、製品の「マイアカウント」をmockの2項目へ読み替えて行う（Q60=A）。\n  - **この段階では移していないもの**：通知管理の端末の区画（`#push-device`）。マイアカウントと通知管理の両方に出るため、端末のPush許可は2か所から操作できる状態が続く。通知管理側の端末の区画を案内に置き換える変更（`notification-browser.cjs`・`push-browser.cjs` の経路の差し替えを伴う）と、旧経路 `#/profile`・`#/account/manage` の置き換えは、次のPRで行う。\n- **T62 PR-3b（端末の通知の移動）**：通知管理の「通知許可設定」区画（`#push-device`）を、マイアカウントの「この端末の通知」へ移した。通知管理には「この端末の通知はマイアカウントで設定します」の案内（`#push-device-guide`・`#open-my-account-device`）だけを置く。許可要求・登録・購読は引き続き `notification-view.js` の `enable()` だけ。`push-browser.cjs` は `#/account` を入口に、`notification-browser.cjs` は端末の操作を `#/account`・通知管理を案内と本人イベント設定の検査に分けた。固定mockとの通知区画の見た目比較は外した（Q60=A。製品だけの幅・明暗・はみ出し検査に置換）。受け取り設定・本人のイベント別開始通知は通知管理に残している（Q57=B の残りは別PR）。
- **T29 PR-5（ユーザー一覧の新ルート）**：`#/admin/accounts` を追加した（`loadAdminAccounts`／`SemAdminUsers.mountAccounts`）。全体管理者だけにアカウント表（100件ずつ）・行の詳細・認証リセット開始を出し、それ以外は「ユーザー一覧を表示できません」、未ログインはログイン画面。メニューとサービス管理は変えていない。権限の編集は新ページではまだ接続せず、サービス管理の編集モードを案内する（PR-5の続きの小片で接続し、PR-7で切り替える）。検査は `scripts/admin-users-browser.cjs`（`SEM_FOCUSED_ADMIN_USERS=1`）。未実施：実機・人の受入。
- **T29 PR-5 第2段（ユーザー一覧の権限編集）**：`#/admin/accounts` に権限の編集モード（Q59=A）を接続した。「✎ 権限を編集」で各行にチェックを出し、下書き（このページだけの状態）を「変更を保存」で1回の `POST /api/ui/admin/users/roles` にして確定する。変更した行だけ・期待値つき・結果不明は同じ操作IDで再確認・自己降格は確認チェックが必要。特権・停止中・メール未確認・復旧中は変更不可で理由を示す。編集中はページ送りと自動再取得を止める。送信先の記述は `rolesPost` の1か所にまとめ、サービス管理の編集モード側も同じ関数を使う（権限の保存はまだ両方から可能。PR-7でサービス管理側の権限編集を外す）。検査は `scripts/service-settings-browser.cjs` の節「ユーザー一覧ページの権限編集」（実製品ホスト・合成DB）と `scripts/admin-users-browser.cjs`（合成ホストでは下書きと取消まで）。未実施：CI・実機・人の受入。
- **T29 PR-7 第1段（メニューへ「ユーザー一覧」を追加）**：全体管理者の共通メニューに「ユーザー一覧」（`#/admin/accounts`）を「サービス管理」の直後へ追加した（Q58=A）。サービス管理のアカウント表・権限の編集は、この段階では残している（撤去は次の段階）。メニュー比較は、実認証だけの追加項として「ユーザー一覧」を除いて最終mockと比べる。未実施：CI・実機・人の受入。
- **T29 PR-7 第2段（サービス管理からアカウント表を外す）**：`#/admin/users`（サービス管理）のアカウント表を「ユーザー一覧を開く」の案内（`#admin-users-moved`）に置き換えた。アカウントの閲覧・認証の復旧の開始・権限の編集は `#/admin/accounts` だけで行う。招待台帳・サイト設定・テーマ・プリセット・追加設問は今までどおりサービス管理に残る（Q62=A）。サービス管理の編集モードの権限の下書きはもう画面から作れない（コードの撤去はPR-8）。検査：`admin-users-browser.cjs`・`privileged-setup-browser.cjs` は新ルートへ移し、`service-settings-browser.cjs` の旧い権限の節は新しい節「ユーザー一覧ページの権限編集」に置き換えた。アカウント表の固定mockとの寸法比較は外した（Q60=A。製品だけの収まり検査に置換。モーダルの比較は維持）。未実施：CI・実機・人の受入。
- **T29 PR-8（後片付け）**：`admin-users-view.js` から、サービス管理の編集モード側の権限の下書き・保存の経路（`site.roles`・権限のモーダル・「最新を読み込む」・保存順の「権限」の段）を撤去した。権限の編集はユーザー一覧ページ（`#/admin/accounts`）の1か所だけで、保存順はサイト設定→Push配信→テーマ→プリセット→プロフィールの追加設問になった。ユーザー詳細モーダルの権限チェックは表示専用で、変更先をユーザー一覧ページの「✎ 権限を編集」へ案内する。静的検査（`authentication-source-checks.py` の権限UIの節）は新しい1か所の実装を見るように直し、`service-settings-browser.cjs` の使われていない補助関数を外した。サーバー・DTO・mock・migrationは変えていない。検査：静的検査・`SEM_FOCUSED_ADMIN_USERS`はローカル成功。未実施：CI・実機・人の受入。
- **T36（古い「未接続」文言の整理）**：「プロフィールの編集などはまだ接続していません」を「他の人のプロフィールの編集は提供しません（本人だけが自分のプロフィールを編集できます）」へ（要件F01）。編集モードの案内の「招待の無効化・メンバー編集は未接続です」を「招待の緊急失効などは招待管理で行います」へ。ログイン画面・一覧の「登録・保存等はまだ接続していません」は別の種類の文言のため今回は変えない。パスキーの名前変更・最終ログインの記録は新しいAPI／migrationが要るため別タスク（Q61）。検査：`admin-users-browser.cjs`・`event-admin-browser.cjs` の文言の確認を追随。未実施：CI・実機・人の受入。
