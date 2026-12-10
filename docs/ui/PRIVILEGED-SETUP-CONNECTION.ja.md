# 特権初期設定の確認リンク画面の接続（WP05 PR④c）

要件の正本はNotionの要件・整合性・テスト観点。API契約・運用者コマンド・暫定値・仮判断は [PRIVILEGED-SETUP](../auth/PRIVILEGED-SETUP.ja.md)。ここには画面の接続範囲、状態、検証の範囲だけを置く。固定mock（`wwwroot` の171資産）は変更していない。サーバー側（`Sem.Authentication`・`Sem.Hosting`）・`Sem.Storage`・migrationも変更していない。

## 接続した範囲

- **運用者が発行した確認リンクを開く画面だけ**を接続した。リンクは `<公開Origin>/#/account/setup?token=…`。固定mockに特権初期設定の専用画面は無いため、mockの認証復旧（`#/account/recovery`）・招待登録（`#/account/enrollment`）と**同じ既存DOM**（breadcrumb、`preview-notice`、`flow-steps`、`panel`、`button.primary`）だけで構成し、別UIへは作り替えていない。
- `ProductUI/setup-view.js`（新規）。`recovery-view.js`／`registration-view.js` と同じ方式で、`authentication.js` が**セッション確認の前**に `#/account/setup` をこのビューへ振り分ける。限定Cookie（`__Host-SEM-Setup`）は別スキームなので、通常画面・業務APIには入れない。
- 呼ぶAPIは `/api/setup/{confirm,status,passkey-options,complete}` だけ。**初期設定の開始（特権アカウントの作成・確認リンクの発行）は画面にもHTTPにも無い**（サーバーの運用者コマンド `--host-operator setup-privileged` だけ）。この画面は発行済みのトークンを消費するだけで、公開の認証迂回経路は作らない。
- 配布は既存の許可リスト方式（`Program.cs`）。実認証モードだけで `/assets/setup-view.js` を配り、demo配置では新JSも初期設定APIも有効にならない。`/about`・ログインのヘルプ（`authentication.js`）の文言を実際の接続状況に合わせて更新した（確認リンクを開く画面は接続済み、開始は運用者コマンドだけ）。

## 画面の状態（`#setup-state` の `data-state`）

|状態|表示|
|---|---|
|`confirm`|リンクのトークンを読んだら即 `history.replaceState` でURLから消す。**ボタン操作でだけ** `confirm` を呼ぶ。読み込み・再読込では消費しない（再読込ではトークンを復元しない）。確認と最初のパスキー登録が終わるまで通常利用に入れない旨を示す|
|`passkey`|`status` の表示名・期限を表示し、ボタンで `passkey-options`→`navigator.credentials.create`→`complete`。**成功してもログインCookieは発行されない**ため、通常のログイン画面へ戻し「初期設定が完了しました。新しいパスキーでログインしてください。」と案内する|
|`intro`|トークンも限定セッションも無い場合（直接開いた・再読込）。説明だけ。「初期設定を始める操作は、この画面にはありません（運用者だけがサーバー上で行います）」と明記し、確認・登録・入力の操作を出さない|
|`logout`|通常ログイン中に開いた場合（サーバーが403）。ログアウトの案内だけ。確認ボタンを押しても403（リンクは消費しない）|
|`invalid`|`confirm` の400（誤り・期限切れ・使用済み・他用途・状態不一致・**初期設定済み**のすべて同一の固定文）、または `passkey-options`／`complete` の401（グラント切れ・stamp更新・完了済み等）。理由は区別せず、ログイン画面へ戻る導線だけを出す|
|`error`（状態行 `#setup-status`）|取消（NotAllowedError＝中断）、`InvalidStateError`、通信失敗、429（操作過多）、非対応ブラウザー、完了の拒否（400）を既存DOM内で区別。リンクを消費していない失敗（通信失敗・429・403）と取消は再試行できる|

|`mail`|メール送信設定がまだ無い配置で、運用者の端末に表示したリンク（`#/account/setup?mode=terminal&token=…`）から確認した場合（`status` の `stage` が `mail-pending`。MAIL-SETTINGS-WEB-DESIGN 10章⑤）。段階は4つ（運用者による準備済み／リンクの確認／メール送信設定／最初のパスキー登録）。`#setup-mail` に `mail-settings-view.js` を初期設定用（`setup: true`。再認証なし・巻き戻しの区画なし）で埋め込み、同じ限定セッションで候補保存→テスト送信→確認→有効化を行う。テスト送信の確認リンク `#/account/setup?revision=…&verify=…` もこの画面で受け取り、URLから消してメモリだけで渡す。有効になる（または例外が外れて403になる）と `status` を読み直し、`passkey` へ進む|

- トークンと登録用credentialはクロージャのメモリだけで扱い、DOM・URL・console・localStorage・sessionStorageへ残さない。初期設定APIのリクエストにクエリは付けない。
- フロー中（確認・認証器のダイアログ中）は `busy` を立て、フォーカス復帰・定期読取で画面を作り直さない。
- 登録途中（確認後・完了前）の限定Cookieでは通常画面に入れない。完了まで、通常ログイン（無効・鍵なし）・通常API・パスキー追加・メール変更・招待登録・復旧・管理者API はすべて入れない。

## mockとの意図した差分

- 固定mockに専用画面が無いため、認証復旧のmock（段階2・段階3）の骨格を使う。段階名は「運用者による準備済み／メール確認／最初のパスキー登録」とした。段階送りボタン・期限切れ表示ボタン・パスキー名入力・メール表示は移植しない。パスキー名はサーバー側の固定名（「最初のパスキー」）。対象は表示名だけ（status はメールを返さない）。
- 「画面・操作フローのデモです」の注意書きは実際の動作に合わせた文言へ置き換えた。ボタン文言は実動作（「保存済みのメールアドレスを確認する」「最初のパスキーを登録する」）で、ボタン幅は文言に依存するため寸法比較から除いている。
- 完了後は専用の完了画面を持たず、通常のログイン画面へ移る。

## 未接続・確認できていないこと

- **運用者コマンド本体（`--host-operator setup-privileged`）は、ブラウザー検査からは呼べない**（アプリ停止・StorageLease・保全スナップショット・SMTPが必要）。検査は、コマンドが内部で呼ぶ `PrivilegedSetupOperator.IssueAsync`（`Sem.Hosting`）を合成認証ホストの検査専用操作（`POST /fixture/setup-issue`。検査projectだけ、製品assemblyには含めない）から直接呼び、メールは記録用送信器へ送っている。コマンド本体の確認は `tests/Sem.PrivilegedSetup.Checks` の範囲で、ブラウザー検査では確認していない。
- 端末表示（`--link-to-terminal`）の流れの画面検査は `scripts/mail-settings-browser.cjs` の15節で行い、発行は検査専用の `POST /fixture/setup-issue-terminal`（`SEM_SETUP_FIXTURE=1` と `SEM_MAIL_SETTINGS_FIXTURE=1` の両方のときだけ）から `IssueAsync(terminal: true)` を直接呼ぶ。標準出力の端末判定（TTY）・コンテナでの実行は `Sem.PrivilegedSetup.Checks` の差し替えでだけ確認し、実際の端末・コンテナでは確認していない（利用者作業）。端末表示の流れで再読込した後の段階表示は3段階に戻る（`status` は端末表示かどうかを返さない。メール送信設定の段階では4段階）。
- 他用途のトークンは、招待登録・復旧などの実フローを通さず、同じ用途接頭辞付きハッシュを `EmailTickets` に挿入して作っている（サーバー側 `Sem.PrivilegedSetup.Checks` と同じ流儀。実フローの途中状態では確認していない）。
- 新規インストールでDB・鍵が無い場合の初期化、特権アカウントの有効化通知、全UIの完成は含まない（[PRIVILEGED-SETUP](../auth/PRIVILEGED-SETUP.ja.md) の「新規インストールでDBが無い場合（懸念）」）。
- **実SMTPからの到達、実メールの受信、実機（実際の端末・生体認証・OS標準のパスキーUI・同期パスキー）、人の受入は未確認。** 合成の検査は記録用メール送信器と仮想認証器だけを使う。

## 検証

`scripts/privileged-setup-browser.cjs`（`SEM_FOCUSED_SETUP=1` で `scripts/product-authentication-browser.cjs` から単独実行。CIでは専用stepで実行）。

- 合成認証ホスト（`tests/Sem.Authentication.Fixture`、`SEM_SETUP_FIXTURE=1`。`SetupFixture.cs`）は、**まだ初期設定されていない環境**（利用者0人・管理者なし・特権アカウントなし・SiteStatesの行なし）から始まり、記録用 `ISemEmailSender`、検査専用の `/fixture/setup-issue`（運用者の発行）・`setup-mail`（最後の確認リンク）・`setup-expire`（未使用トークン／グラントの期限を過去へ）・`setup-foreign-token`（他用途のトークン）・`setup-seed-user`・`setup-state`（トークン・ハッシュ・メールの平文を含まない状態）を持つ。操作回数の上限だけ検査用に緩めている（リンク・グラントの期限は暫定値のまま）。
- Chromiumの**CDP仮想認証器**（ctap2/internal、UV可）で、実際のattestation（署名・challenge・Origin・RP・UV）をIdentityに検証させ、その後の通常ログインでassertionの署名も検証させる。
- **一連**：運用者の発行→記録メールのリンクを開く（URLからトークンが消える・開いただけでは消費しない・再読込で復元しない）→ボタンで確認→新しいパスキーを作成→完了（ログインCookieは発行されない・限定Cookieを消す・`Initialized=1`・全体管理者・`Bootstrap=1` のまま・鍵1）→**新しいパスキーで実際にログイン→全体管理者として `#/admin/users`（④b）が開き、特権アカウントとして表示される**。
- **完了前は通常利用不可**（確認前・確認後のどちらも：通常ログイン・通常API・管理者API・招待登録・復旧・パスキー追加・メール変更・復旧開始が入れない）。**一回限り**：完了後の同じリンク・他用途トークンは無効と同じ表示、完了時の限定Cookie・同じcredentialでの2回目の complete／status／options は401、運用者の2人目の特権作成・再発行は `AlreadyInitialized`。
- UVなしの認証器では作成も完了もできないこと、optionsをUV不要へ書き換えて作ったUVなしの資格情報もサーバーが拒否すること、リンクの期限切れ・再発行された旧リンク・グラント切れ・他用途（招待登録・復旧・パスキー追加・メール変更・グラント）・誤ったトークンの拒否（理由を区別しない同一表示）、別のメールアドレスを添えた確認・完了の拒否、既存利用者のメールでは特権を作れないこと、取消／InvalidStateError／通信失敗／429／非対応の区別、認証器ダイアログ中にフォーカスが戻っても画面を作り直さないこと、通常ログイン中は403で拒否されること、トークン・credentialがURL・DOM・console・リクエストURLに残らないことを確認する。
- **画面から初期設定を開始する手段が無い**こと：トークンなしで開くと説明だけ（入力・フォーム・確認登録ボタンなし）、`/api/setup/{create,issue,start,begin,reissue,…}` はPOST・GETとも404で何も作られない、新JSが呼ぶのは確認・options・完了だけ。
- 固定mockとの見た目は、確認段階・登録段階それぞれについて、4幅（320・390・768・1440）× ライト／ダークで、mockの復旧画面（段階2・段階3）、および招待登録（`#/account/enrollment`）の画面と、寸法・字体・配色（panel・h1・breadcrumb・preview-notice・flow-steps）が一致し、横はみ出しがないことを確認する（段階ごとに文言が変わる箇所は比較から除外）。
- 製品ホスト（SMTP未設定）でも、トークンなしで開くと説明だけが出ること、誤ったトークンが固定文で拒否されること、新JSの配布と、合成ホストと製品ホストの `<script>` 一覧の一致、demoでは新JS・初期設定APIが有効にならないことも確認する。

仮想認証器で確認できるのは、ブラウザーのWebAuthn実装とサーバー（標準Identity）の暗号検証の取り合いまで。実際の端末の認証器・OSのUI・同期パスキー・実メール到達は含まない。
