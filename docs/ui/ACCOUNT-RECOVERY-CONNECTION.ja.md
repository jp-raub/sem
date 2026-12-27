# 本人側の復旧画面の接続（WP05 PR④a）

要件の正本はNotionの要件・整合性・テスト観点。API契約・暫定値・仮判断は [PASSKEY-RECOVERY](../auth/PASSKEY-RECOVERY.ja.md)。ここには画面の接続範囲、状態、検証の範囲だけを置く。固定mock（`wwwroot` の171資産）は変更していない。

## 接続した範囲

- 固定mockの `#/account/recovery`（認証復旧・パスキー再登録：管理者承認済み→保存済みメール確認→新しいパスキー登録）のDOM・文言（breadcrumb、`preview-notice`、`flow-steps`）へ、本人側の完了API（`/api/recovery/status`・`confirm`・`passkey-options`・`complete`）を接続した。
- `ProductUI/recovery-view.js`（新規）。招待登録の `registration-view.js` と同じ方式で、`authentication.js` が**セッション確認の前**に `#/account/recovery` をこのビューへ振り分ける。復旧用の限定Cookie（`__Host-SEM-Recovery`）は別スキームなので、通常画面・業務APIには入れない。
- 配布は既存の許可リスト方式（`Program.cs`）。実認証モードだけで `/assets/recovery-view.js` を配り、demo配置では新JSも復旧APIも有効にならない。`/about` と通常ログイン画面・アカウント画面の「未接続」文言を、実際の接続状況（本人側の完了は接続済み、管理者が復旧を開始する画面は未接続）に合わせて更新した。
- 復旧リンクは管理者起点・ホスト運用者起点のどちらも `<公開Origin>/#/account/recovery?token=…`。画面側は起点を区別しない（status がモードを返さない）。

## 画面の状態（`#recovery-state` の `data-state`）

|状態|表示|
|---|---|
|`confirm`|リンクのトークンを読んだら即 `history.replaceState` でURLから消す。**ボタン操作でだけ** `confirm` を呼ぶ。読み込み・再読込では消費しない（再読込ではトークンを復元しない）。確認すると旧キーがすべて使えなくなる旨を事前に示す|
|`passkey`|`status` の表示名・期限を表示し、ボタンで `passkey-options`→`navigator.credentials.create`→`complete`。**成功してもログインCookieは発行されない**ため、通常のログイン画面へ戻し「復旧が完了しました。新しいパスキーでログインしてください。」と案内する|
|`intro`|トークンも限定セッションも無い場合（直接開いた・再読込）。説明だけ。確認・登録の操作は出さない|
|`invalid`|`confirm` の400（誤り・期限切れ・使用済み・他用途・取消・メール変更・stamp更新のすべて同一の固定文）、または `passkey-options`／`complete` の401（グラント切れ等）。理由は区別せず、ログイン画面へ戻る導線だけを出す|
|`error`（状態行 `#recovery-status`）|取消（NotAllowedError＝中断）、`InvalidStateError`、通信失敗、429（操作過多）、非対応ブラウザー、完了の拒否（400）を既存DOM内で区別。リンクを消費していない失敗（通信失敗・429・403）と取消は再試行できる|

- トークンと登録用credentialはクロージャのメモリだけで扱い、DOM・URL・console・localStorage・sessionStorageへ残さない。復旧APIのリクエストにクエリは付けない。
- フロー中（確認・認証器のダイアログ中）は `busy` を立て、フォーカス復帰・定期読取で画面を作り直さない。
- 通常ログイン中に復旧APIを呼ぶと403（サーバーが固定文を返す）。画面はその文言を表示し、リンクは消費されていないので再試行できる。

## mockとの意図した差分

- 段階送りボタン（「確認済みに進む（デモ）」等）、期限切れ表示ボタン、パスキー名入力、対象のメール表示は移植しない。パスキー名はサーバー側の固定名（「復旧後のパスキー」）。対象は表示名だけ（status はメールを返さない）。
- 「画面・操作フローのデモです」の注意書きは実際の動作に合わせた文言へ置き換えた。ボタンはmockの `button.primary` と同じ位置・同じ見た目で、文言は実動作（「保存済みのメールアドレスを確認する」「新しいパスキーを登録する」）。ボタン幅は文言に依存するため寸法比較から除いている。
- 段階の対応：リンクを開いた時点で管理者（または運用者）の承認は済んでいるため、確認前を「保存済みメール確認」（mockの段階2）、登録を「新しいパスキー登録」（段階3）とした。ホスト運用者起点でも段階名は「管理者承認済み」のまま（mockの文言を変えていない）。
- 完了後は専用の完了画面を持たず、通常のログイン画面へ移る。

## 未接続・確認できていないこと

- 管理者が復旧を開始する画面（`#/admin/users` の復旧モーダル・状況表示）は WP05 PR④b として接続した（[ADMIN-USERS-CONNECTION](ADMIN-USERS-CONNECTION.ja.md)）。この④aの検査（`account-recovery-browser.cjs`）は引き続き、PR①のAPIを直接呼んで復旧を始めている。
- **特権初期設定（`/api/setup/*`）の画面（PR④c）は未接続のまま**。
- ホスト緊急復旧の**準備**（運用者コマンド `--host-operator emergency-recovery`）は画面ではなくコマンドで、ブラウザー検査からは呼べない。検査は、コマンドが内部で呼ぶ `HostEmergencyOperator.IssueAsync` を合成認証ホストの検査専用操作から直接呼んで `HostPrepared` の行を作り、リンクを記録用送信器へ送っている。コマンド本体（保全スナップショット・StorageLease・SMTP・出力）の確認は `tests/Sem.HostEmergency.Checks` の範囲で、ブラウザー検査では確認していない。
- **実SMTPからの到達、実メールの受信、実機（実際の端末・生体認証・OS標準のパスキーUI・同期パスキー）、人の受入は未確認。** 合成の検査は記録用メール送信器と仮想認証器だけを使う。

## 検証

`scripts/account-recovery-browser.cjs`（`SEM_FOCUSED_RECOVERY=1` で `scripts/product-authentication-browser.cjs` から単独実行。CIでは専用stepで実行）。

- 合成認証ホスト（`tests/Sem.Authentication.Fixture`、`SEM_RECOVERY_FIXTURE=1`。`RecoveryFixture.cs`）が、合成利用者（全体管理者1人・対象の一般利用者・特権アカウント）、記録用 `ISemEmailSender`、検査専用の `/fixture/recovery-mail`（最後の復旧リンク）・`recovery-state`・`recovery-expire`（期限を過去へ）・`recovery-tamper`（メール変更・stamp更新）・`recovery-host-prepare` を持つ。製品assemblyには含めない。復旧の送信間隔・回数・操作回数の上限だけ検査用に緩めている（リンク・グラントの期限、本人側の失敗上限は暫定値のまま）。
- Chromiumの**CDP仮想認証器**（ctap2/internal、UV可）で、実際のattestation（署名・challenge・Origin・RP・UV）をIdentityに検証させ、その後の通常ログインでassertionの署名も検証させる。
- **管理者起点**：検査が全体管理者としてログイン（実assertion）し、実際の `/api/admin/recovery/begin`→`start` で復旧を開始（管理者本人のassertion・UV必須）。旧キー全削除・旧セッション失効・ID／役割／業務データ保持を確認し、記録メールのリンクを開く（URLからトークンが消える・開いただけでは消費しない・再読込で復元しない）→ボタンで確認→新しいパスキーを作成→完了（ログインCookieは発行されない）→**新しいパスキーで実際にログインでき、旧キーのassertionはサーバーが拒否する**ことまで確認する。
- **ホスト緊急復旧**（特権アカウント）：準備だけではアカウント・旧キー・既存セッションに何も起きず旧キーでログインできること、リンクを開いても何も起きないこと、確認ボタンで初めて旧キー全削除・無効化・既存セッション失効、新キー登録後に新キーで実ログインできること（Bootstrap・全体管理者のまま）、再発行で旧リンクが無効になること、期限切れ・stamp更新後の確認は拒否されアカウントに何も起きないことを確認する。
- UVなしの認証器では作成できないこと、optionsをUV不要へ書き換えて作ったUVなしの資格情報もサーバーが拒否すること、リンクの二重使用・期限切れ・グラント切れ・メール変更・stamp更新後・他用途（招待登録）のトークン・誤ったトークンの拒否（理由を区別しない同一表示。他用途のトークンは消費されない）、別のメールアドレスを添えた完了の拒否、復旧中の利用者が通常セッション・業務API・管理者API・他フローに入れないこと、取消／InvalidStateError／通信失敗／429／非対応の区別、認証器ダイアログ中にフォーカスが戻っても画面を作り直さないこと、トークン・credentialがURL・DOM・console・リクエストURLに残らないことを確認する。
- 固定mockとの見た目は、確認段階・登録段階それぞれについて、4幅（320・390・768・1440）× ライト／ダークで、mockの復旧画面（段階2・段階3）と寸法・字体・配色が一致し、横はみ出しがないことを確認する（段階ごとに文言が変わる箇所は比較から除外）。
- 製品ホスト（SMTP未設定）でも、トークンなしで開くと説明だけが出ること、新JSの配布と、合成ホストと製品ホストの `<script>` 一覧の一致、demoでは新JS・復旧APIが有効にならないことも確認する。

仮想認証器で確認できるのは、ブラウザーのWebAuthn実装とサーバー（標準Identity）の暗号検証の取り合いまで。実際の端末の認証器・OSのUI・同期パスキー・実メール到達は含まない。
