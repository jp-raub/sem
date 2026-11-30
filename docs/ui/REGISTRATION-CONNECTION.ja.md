# 招待登録画面の接続（WP02 PR②）

要件の正本はNotionの要件・整合性・テスト観点。API契約は [JOIN](../auth/JOIN.ja.md)。ここには画面の接続範囲、状態、検証の範囲だけを置く。固定mock（`wwwroot` の171資産）は変更していない。

## 接続した範囲

- `ProductUI/registration-view.js`（新規）が、固定mockの最終DOM（breadcrumb・`flow-steps`・`#register-form`・`field-help`）を再現して `/api/join/*` へ接続する。`authentication.js` は**セッション確認の前**に `#/register` と `#/account/enrollment` をこのビューへ振り分ける。
- 配布は既存の許可リスト方式（`Program.cs`）。実認証モードだけで `/assets/registration-view.js` を配り、demo配置では新JSも登録APIも有効にならない。
- 通常ログイン画面の未接続案内を更新した（登録は接続済み、復旧・メール変更・パスキー追加は未接続のまま）。

## 画面の状態

|画面|状態（`data-state`）|表示|
|---|---|---|
|`#/register`|`accepted`|どの場合も同じ「受け付けました。届かない場合は時間をおいて再試行してください。」。送信成功やアカウントの有無は示さない|
||`error`（400）|招待が使えない（失効・満員・無効・不明）、または入力不正。サーバーの固定文言を表示|
||`error`（503）|「メール送信が未設定」。受付表示とは別|
||`error`（その他）|429は操作過多、通信失敗は通信失敗として区別|
|`#/account/enrollment`|`confirm`|リンクのトークンを読んだら即 `history.replaceState` でURLから消し、**ボタン操作でだけ** `confirm` を呼ぶ。読み込みでは消費しない|
||`passkey`|`status` の表示名・期限を表示し、ボタンで `passkey-options`→`navigator.credentials.create`→`complete`。成功で通常セッションが発行され、既存のセッション確認へ戻る|
||`invalid`|リンクが無効・期限切れ・使用済み、または登録の手続き自体が無効。招待登録へ戻る導線のみ|
||`error`|取消（NotAllowedError＝中断）、通信失敗、非対応ブラウザー、完了の拒否を区別。取消・通信失敗は再試行できる|

- トークンと登録用credentialはクロージャのメモリだけで扱い、DOM・URL・console・localStorage・sessionStorageへ残さない。再読み込みではトークンを復元しない（`status` による段階の復元だけ行う）。
- 登録途中の限定Cookieは別スキームのため、ブラウザーの通常画面・業務APIには入れない。

## mockとの意図した差分

- パスコード欄、デモ用の模擬登録、段階送りボタン、期限切れ表示ボタンは移植しない。「画面・操作フローのデモです」の注意書きは、実際の動作に合わせた文言へ置き換えた。
- 送信ボタンの文言は「確認メールを送る」（mockは「（送信なし）」）。ボタン幅は文言に依存するため寸法比較から除いている。
- 完了後は専用の完了画面を持たず、通常のログイン後画面（イベント一覧）へ移る。

## 未接続・確認できていないこと

- 復旧・メール変更の画面操作（パスキー追加・削除は [ACCOUNT-PASSKEY-CONNECTION](ACCOUNT-PASSKEY-CONNECTION.ja.md) で接続済み）。確認メールの再送は、同じ招待登録画面からやり直す（サーバー側で再開・再送抑制）。
- **実SMTPからの到達、実メールの受信、実機（実際の端末・生体認証・OS標準のパスキーUI）、人の受入は未確認。** 合成の検査は記録用メール送信器と仮想認証器だけを使う。

## 検証

`scripts/join-browser.cjs`（`SEM_FOCUSED_JOIN=1` で `scripts/product-authentication-browser.cjs` から単独実行。CIでは専用stepで実行）。

- 合成認証ホスト（`tests/Sem.Authentication.Fixture`、`SEM_JOIN_FIXTURE=1`）が、合成招待（有効・容量1・期限切れ・満員・無効）、メモリ上の記録用 `ISemEmailSender`、検査専用の `/fixture/join-mail`（最後の確認リンク）と、製品UI配布物の静的配信を持つ。これらは検査projectにだけ置き、製品assemblyへは含めない。ログイン後に最小限の画面が成立するよう、一覧・配色・未読数の合成スタブだけを足している（実際の業務APIの認可はここでは検査しない）。
- Chromiumの**CDP仮想認証器**（ctap2/internal、UV可）で、実際のattestation（署名・challenge・Origin・RP・UV）をIdentityに検証させ、その後の通常ログインでassertionの署名も検証させる。UVなしの認証器では完了できないこと、UV不要へ書き換えたoptionsで作ったUVなしの資格情報もサーバーが拒否すること、確認リンクの二重使用・期限切れ・満員の招待・無効な招待の拒否、満員になった招待での後続の拒否、登録途中の業務画面・業務APIへの不可、URLからのトークン消去、DOM・consoleへのトークン／credential非残存を確認する。
- 固定mockとの見た目は、狭幅（320・390）と通常幅（768・1440）× ライト／ダークで、register画面の寸法・字体・配色を demo の最終mockと比べ、横はみ出しがないことを確認する。
- 製品ホスト（SMTP未設定）では503が「メール送信が未設定」と表示されること、新JSの配布と、合成ホストと製品ホストの `<script>` 一覧の一致も確認する。

仮想認証器で確認できるのは、ブラウザーのWebAuthn実装とサーバー（標準Identity）の暗号検証の取り合いまで。実際の端末の認証器・OSのUI・同期パスキー・実メール到達は含まない。
