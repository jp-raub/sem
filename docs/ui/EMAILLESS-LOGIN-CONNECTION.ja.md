# メールなしログインの画面接続（PR②：conditional UI）

要件の正本はNotionの要件・整合性・テスト観点。方式・判断点は [設計](../auth/EMAILLESS-LOGIN-DESIGN.ja.md)（案A）、API契約は [サーバー（PR①）](../auth/EMAILLESS-LOGIN-SERVER.ja.md)。ここには画面の接続範囲、状態、検証の範囲、未確認事項だけを置く。

## 接続した範囲

- `ProductUI/authentication.js` のログイン画面だけ。**固定mock（`wwwroot`・171資産）、DOM、文言、新しいJSファイル、製品 `Program.cs`、サーバー、migrationは変えない。** 明示ボタンは足さない（設計の判断点Q13の既定）。端末の目印（localStorage等）は持たない。
- 実認証モードでだけ動く（`ProductUI` は実認証の配置でだけ配布される。demoにはAPIも製品JSも無い）。
- ログイン画面を描いた直後、`PublicKeyCredential.isConditionalMediationAvailable()` が真なら `POST /api/auth/passkey-options`（本文 `{}`）でoptionsを取り、`navigator.credentials.get({mediation:'conditional', publicKey, signal})` で待機する。メール欄の既存の `autocomplete="username webauthn"` にパスキー候補が出る（候補はブラウザー／OSの表示）。
- 候補が選ばれたら、署名を **既存の `login`（`{credential}`）** へ送り、成功時は従来の「パスキーでログイン」と同じ遷移（`#/`、同じ画面なら再取得）。

## 状態と中断

|状況|動き|
|---|---|
|表示（対応）|待機を開始。何も表示しない（画面に「待機中」等は出さない）|
|表示（非対応・判定関数なし・非セキュア）|何もしない。認証通信も起こさない。従来経路だけ|
|メールを入れて「パスキーでログイン」|待機中のconditional要求を `AbortController` で中断してから従来経路を実行（1画面で同時に1要求）。従来経路が失敗・取消で終わったら待機を取り直す|
|画面遷移・再描画（`cancel()` 経由）・ログアウト|中断。ログイン画面を描き直したときだけ新しく待機|
|タブ非表示|中断（試行台帳を占有し続けない。設計§4.2）。表示へ戻ると取り直す|
|5分近く待機|期限（試行5分）の前に中断して取り直す（270秒）|
|`passkey-options` が429・通信失敗・不正応答|**静かに何もしない**（表示なし・再試行しない）。従来経路は使える|
|利用者の取消（`NotAllowedError`）・中断（`AbortError`）|静かに何もしない|
|選択後の `login`／セッション確認の失敗|既存の固定文言「ログインできませんでした。ページを再読み込みしてお試しください。」（429は「操作が多すぎます…」）。成功を偽装しない。**待機は取り直さない**（再読み込みか従来経路）|

- 待機中は `pending` を取らない（従来のボタンを妨げない）。候補が選ばれて `login` を送る間だけ `pending` を取り、ボタンを無効にして二重送信を防ぐ。
- 認証器へ渡すoptions・credentialはクロージャのメモリだけ。DOM・URL・console・端末保存へ出さない。CSRFは毎回 `/api/auth/csrf` から取り直す（従来と同じ）。
- 流量：`passkey-options` はサーバー側の専用区画（毎分20・IP別。PR①）。CSRF取得は従来の区画（毎分60）を1回使う。ウィンドウフォーカス復帰の再取得（`refresh()`）でログイン画面が描き直されると待機も取り直されるため、フォーカスの出入りが多い環境ではoptionsの再発行が増える（置き換え規則で枠は占有されない）。

## 検証

実施した（ローカル、合成データのみ。実製品ホスト＋合成認証ホスト＋CDP仮想認証器・discoverable／resident key）：

- `scripts/product-authentication-browser.cjs`（既存スクリプトの末尾の区画。CIのworkflow呼び出し・環境変数は変えない）
  - 表示時に本文 `{}` の `passkey-options` を1回取り、`get` が `mediation:'conditional'`・`allowCredentials` 空で待機する／DOMが増えない／メール欄の属性・必須表示が不変。
  - 従来経路の開始で待機を中断し、従来の `get` で入れる（`login` 本文はcredentialだけ）。画面の再構築で待機を中断し同時に1要求。
  - 選択（`mediation` を外した同じ `get` で代替。**候補UIの操作ではない**）→既存 `login`→従来と同じ遷移。選択後の `login` 失敗は固定文言。
  - 利用者の取消・`passkey-options` の429／通信失敗は静かに扱う。判定が偽・判定関数なしの環境では `passkey-options` を取らない。端末保存（local／session）が増えない。
  - **ブラウザー本来の conditional 要求**：この環境のChromiumでは仮想認証器が自動で応答し、利用者の操作なしに `login` まで通った（実暗号検証はIdentityが行う）。応答しない環境では結果だけ表示し、検査の成否には数えない。
- 既存の検査を壊さない対応：仮想認証器は conditional 要求にも自動で応答し、従来経路の検査（見た目比較・401復帰等）の途中で勝手にログインしてしまうため、`product-authentication-browser.cjs` が作る全 context（集中検査 `SEM_FOCUSED_JOIN`・`ACCOUNT_PASSKEY`・`ACCOUNT_EMAIL`・`RECOVERY`・`ADMIN_USERS`・`SETUP` の各ログイン操作を含む）で、`browser.newContext` を包んで判定を偽にするinit scriptを足した（`window.__realConditional` が真のときだけ本物の判定）。新しい区画がそれを有効にする。製品の挙動は変えていない。上の6つの集中検査は、この変更後に個別に実行して成功を確認した。
- `scripts/authentication-source-checks.py`：配線（空本文の `passkey-options`・conditional・中断・既存 `login`／`login-options` の呼び出し数・DOM／端末保存／console無し）。古い「製品JSに `passkey-options` が無い」旨のピンは、この接続に合わせて置き換えた。

**未確認**（実機・人の受入）：ブラウザー／OSの候補表示・選択・UV（自動入力UI）、複数アカウント選択、同期パスキー・セキュリティキー・近接端末、各ブラウザーの `isConditionalMediationAvailable` の差、公開応答。仮想認証器が通ったことを「既存端末で使える」根拠にしない。

## 古いアサーションの洗い出し

- ログイン画面のDOM（メール必須・`autocomplete`・文言・幾何）は変えていないため、「メール必須」「最終mockとの見た目比較」の検査は有効のまま。
- 変わったのは、(1) `authentication-source-checks.py` の `'passkey-options' not in authentication.js`（PR①の時点のピン）、(2) 従来経路の検査が仮想認証器の自動応答で待機に奪われる点（上のinit scriptで回避）。
- 案内文（「パスキーを利用できない場合」・ログイン画面の補足文）は変えていない（設計の判断点3は未回答）。

## 仮決定

- 発行の契機は「ログイン画面の表示」（設計§4.2の「メール欄にフォーカスが来たとき」までは絞っていない）。代わりに非表示で中断・期限前の取り直しで占有を抑える。
- 失敗後に待機を取り直すのは従来経路の失敗・取消のときだけ（conditionalの `login` 失敗後は取り直さない。自動応答する認証器で失敗を繰り返さないため）。
- 案Bの明示ボタン・案内文の更新・Signal APIは含めない（利用者の承認待ち）。
