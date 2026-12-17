# メール送信設定の管理画面の接続（#/admin/mail）

> **注意（T61 PR-3）**：旧API（`draft`・`test-send`・`verify`・`activate`・`rollback`）は撤去され、画面は新API（`state`・`pending`・`reauth-options`・`submit`・`resend`・`approve`）へ移行済み（PR-2）。下の「画面（区画と `data-state`）」「操作の流れ」「検証」は移行前の旧画面の記述で、現行の画面は [REWORK-DESIGN](../runtime/MAIL-SETTINGS-REWORK-DESIGN.ja.md) 4章・2.8 と `ProductUI/mail-settings-view.js` を正とする（この文書の書き直しは未了）。APIの契約は [メール送信設定API](../runtime/MAIL-SETTINGS-API.ja.md)。

要件の正本はNotionの要件・整合性・テスト観点。設計は [メール設定のWeb UI化](../runtime/MAIL-SETTINGS-WEB-DESIGN.ja.md)（10章④）、APIの契約は [メール送信設定API](../runtime/MAIL-SETTINGS-API.ja.md)（③）。ここには画面の接続範囲、状態、検証の範囲だけを置く。固定mock（`wwwroot` の171資産）は変更しない。

## 接続した範囲

- **全体管理者だけの画面 `#/admin/mail`**。固定mockに該当画面は無いため、mockの既存DOM（breadcrumb・`panel`・`notice`・`form-grid`・`compact-caption`・`field-status`・`actions`・`badge`・`button.primary`）だけで構成する（`setup-view.js` と同じ方針。CSSは足さない）。
- `ProductUI/mail-settings-view.js`（新規。`window.SemMailSettingsView`）。`authentication.js` が通常セッションの確認後に `#/admin/mail` をこのビューへ振り分ける（`SemAccountView` と同じ位置）。全体管理者以外は権限の案内だけでAPIを呼ばない。別の `.html` は作らない（migration自動適用の保留画面 `migration-view.html` はメンテナンスホスト専用で、通常ホストの画面は既存の `index.html` へ製品側JSを足す方式）。
- 呼ぶAPIは `/api/admin/mail-settings/{state,pending,reauth-options,submit,resend,approve}` だけ（旧の `draft`・`test-send`・`verify`・`activate`・`rollback` は撤去済み）。配布は既存の許可リスト（`Program.cs`）。**実認証モードだけ**で `/assets/mail-settings-view.js` を配り、demo配置では新JSもAPIも有効にならない。
- 画面の入口（QMAIL11）：実認証モードの共通メニューで、全体管理者にだけ「サービス管理」の直後へ「メール送信設定」（`#/admin/mail`）を1つ足した（`ProductUI/authentication.js`）。demo配置では出さない（採用mockは変更しない）。初期設定の限定セッション（QMAIL1）・特権設定への組込み（⑤）にはまだ触れていない。

## 画面（区画と `data-state`）

|区画|`data-state`|内容|
|---|---|---|
|`#mail-current`（現在の設定と履歴）|`loading`／`unset`／`env`／`active`／`error`|未設定は「設定がありません」、環境変数は「値は表示しない」と明記。有効な設定はホスト・ポートと接続方式・ユーザー名（応答の伏せ字）・パスワード「設定済み（表示しません）」・差出人・最終切替の日時と操作者の表示名・epoch。直前の設定（履歴）を並べる。読込失敗・形式違いは `error`（未設定・有効のどちらにも見せない）|
|`#mail-env-warning`（`#mail-current` 内）|`in-use`／`ignored`（環境変数が無ければ出ない）|設計10章⑥。`status=env` なら「環境変数の設定が使われています。DB設定に置き換えられます」（`in-use`）、`status=active` かつ `environmentConfigured` なら「環境変数の設定が残っていますが使われていません。削除してください」（`ignored`）。状態APIの既存項目だけで判定し、環境変数の値・変数名・パスワードファイルのパスは出さない|
|`#mail-form`（候補の編集）|—|「保存して確認メールを送る」。ホスト・ポート（587／465／2525）・接続方式（STARTTLS／暗黙のTLS。平文は選べない）・ユーザー名・パスワード（`type=password`・`autocomplete=new-password`）・差出人アドレス・差出人名。保存でパスキー再認証。パスワードは入力するだけで、保存後に欄を空にし、表示も保存済みの確認もできない。ユーザー名ありでパスワード空欄＝有効な設定から引き継ぐ。保存済みのユーザー名は伏せ字のため入力欄へ戻さない（必要なら入れ直し）|
|`#mail-candidate`（テスト送信と確認）|`none`／`draft`／`sent`／`verified`／`expired`|候補の内容・状態バッジ。保存すると確認メールを続けて送る。「確認メールを再送」は宛先の入力欄が無く、操作者本人（伏せ表示）にだけ送る。結果は固定の結果コードを日本語にして `#mail-test-result` に表示し、受理以外は「確認メールは送られていない」と明記。検証リンクから開いた場合は `#mail-verify-box` と「受信を確認して有効にする」を出す|
|`#mail-switch`（切り替え）|`loading`／`blocked`／`ready`|確認済みで30分以内の候補があるときだけ有効。再認証＋`expectedEpoch`|
|`#mail-rollback`（直前の設定へ戻す）|`loading`／`none`／`ready`／`confirm`|直前があるときだけ入口を出す。「戻す…」→確認表示（戻す内容を表示）→「戻す（パスキーで確認）」／「やめる」|
|`#mail-status`|`info`／`ok`／`error`|操作の進行・結果。エラーは `role=alert`|

## 操作の流れ（保存＝送信、確認＝有効化）

サーバーのAPIは変えず、画面が既存の操作を続けて呼ぶ（[FIRST-SETUP-MAIL-FIRST-DESIGN](../auth/FIRST-SETUP-MAIL-FIRST-DESIGN.ja.md) 3章）。`#/admin/mail` と初期設定（`#/account/setup`）で同じ。

1. **保存して確認メールを送る**（`#mail-save`）：`draft` に成功したら、保存した改訂へ続けて `test-send` を呼ぶ。再認証は保存の1回だけ。保存が失敗したら送らない。送信に失敗したら候補は保存されたままで、結果コードの日本語と「候補は保存しました。「確認メールを再送」で送り直せます。」を表示し、有効な設定は変わらない。テスト送信の上限（利用者ごとに1時間5回）を超えた429は、待って再送するよう表示する。
2. **受信を確認して有効にする**（`#mail-verify`。メールのリンクを開いた画面）：`verify`→`state` の読み直し→（管理画面では切り替え用のパスキー再認証）→`activate`（読み直した `epoch` が `expectedEpoch`）。読み直した候補が確認した改訂でない・切り替えられない場合は `activate` を送らない。
3. **取消・失敗時**：確認の後の再認証を取り消した・失敗した（options の失敗・通信断など）場合や、状態の読み直しに失敗した場合は「受信は確認済みです」を表示し、候補は確認済みのまま残る。確認の応答が失われて再送が400（トークンは一回限り）になった場合も、状態を読み直して確認済みならそう表示する。どの場合も自動では有効にしない。「この候補を有効にする」で確認から30分以内にやり直せる。`activate` の409（別の管理者が先に切り替えた）は反映せず、最新の状態を取り直す。

## 操作の取り扱い

- **再認証**：候補保存（`draft`）・切替（`activate`。確認に続けて呼ぶ場合と「この候補を有効にする」の両方）・巻き戻し（`rollback`）は、`reauth-options`（用途つき）→`navigator.credentials.get`（UV必須のoptions）→本体の順。assertionは本体の本文にだけ入れ、保持しない。パスキー非対応の環境では操作を無効にして理由を表示する。
- **operationId**：操作ごとに `crypto.randomUUID()`。通信そのものの失敗（結果不明）は成功にせず、同じ本文（同じ `operationId`）を保持して「同じ操作をもう一度送る」を出す。再送は再認証を重ねず、サーバーが元の結果を返す。保存の再送の後は確認メールの送信へ、確認の再送（本文は改訂IDとトークンだけ）の後は有効化へ続ける。入力欄を編集すると保持を捨てる。
- **expectedEpoch**：切替・巻き戻しは、画面が読んだ時点の `epoch` を送る。409（`expectedEpoch`）なら最新の状態を取り直し、確認表示を閉じて「他の操作で更新されています」を表示する。`operationId` の409・未確認・期限切れなども固定の日本語へ写し、状態を取り直す。
- **二重クリック**：実行中（`busy`）は全ボタンを無効にし、POSTは1回だけ。
- **検証リンク**（`#/admin/mail?revision=…&verify=…`）：受け取った時点で `history.replaceState` でURLから消し、トークンはクロージャのメモリだけで扱う。リンクを開いただけでは `verify` を呼ばず、ボタン操作でだけ呼ぶ。テスト送信した本人以外・期限切れ・使用済みは同じ固定文で拒否し、リンクを画面から消す（429だけ再試行可）。
- **エラー表示**：HTTP状態・固定の結果コード（`code`）から画面側の日本語へ写す。サーバーの本文・入力値・SMTP応答・解決したIPは表示しない。応答の形式（キー・型・値域）が違えば成功にせず「形式を確認できませんでした」を表示する。
- **フォーカス復帰・定期読取**：このビューの表示中は `authentication.js` の再読込を止め（`SemMailSettingsView.active()`）、入力中の内容を消さない。手動の「最新の状態に更新」だけがサーバーの状態を取り直す。離脱・ログアウト・`pagehide` で状態を破棄する。
- **localStorage／sessionStorage・console・innerHTML は使わない**（動的な文字列は `textContent` だけ）。パスワード・検証トークン・credentialをDOM・URL・console・保存領域へ残さない。

## mockとの意図した差分

- 固定mockに画面が無いため、既存のクラス名・部品だけで構成した（新しいCSSは無い）。デモ表記・模擬の段階送り・ダミー値は使わない。
- `/about`・ログインのヘルプの文言は変えていない。

## 検証

- 集中ブラウザー検査 `scripts/mail-settings-browser.cjs`（`SEM_FOCUSED_MAIL_SETTINGS=1`。`product-authentication-browser.cjs` から呼ぶ。CIは `acceptance-browser-focused` の専用step）。合成認証ホスト（`tests/Sem.Authentication.Fixture` の `SEM_MAIL_SETTINGS_FIXTURE=1`。合成の全体管理者2人・一般1人、loopbackの偽SMTP 3台、合成の名前解決表、テスト送信の差し込み口 `MailProbeOverride`＝internal・検査projectだけが登録）と、Chromiumの仮想認証器（CDP WebAuthn）で、再認証の実暗号検証を含めて確認する。確認する流れ（保存＝送信・確認＝有効化を含む）：配布の許可リスト・demoでは無効・未ログイン401／一般利用者は案内だけでAPI不呼出し・404／未設定の表示／必須の検査とIPリテラル拒否／候補Aの保存1回で `draft`・`test-send` 各1回（再認証は1回・本文に宛先なし・偽SMTPへ入力した認証情報で接続）／再送の二重クリックでPOST1回・429の案内／検証リンク（URL・DOMからトークンを消す・開いただけでは確認しない・他の管理者は確認できない・一回限り）／本人のボタン1回で `verify`→`state`→`reauth-options`→`activate`／候補B（パスワード引き継ぎ）で再認証を取り消すと確認済みのまま残り「この候補を有効にする」で切替／B停止→Aへ巻き戻し／古い画面は409で最新を表示／確認の後に他の管理者が切り替えたら `activate` は409で反映しない／確認の応答消失→再送400・再認証の500と通信断・状態の読み直し失敗では「確認済み」を表示し自動で有効化せず、後から有効にできる／結果コード（宛先拒否・内部アドレス拒否）／通信断の再送（保存・送信・確認。同じ本文で送り直し、続きの操作まで進む・偽SMTPへは1通）／形式違いの応答／幅320〜1440×明暗の横はみ出しなし／パスワード・トークンが応答・URL・DOM・consoleに無いこと・外部通信0・例外0。
- ⑥（環境変数の警告）：同じ集中ブラウザー検査で、環境変数のみ（`in-use`）・DBと両方（`ignored`）・なし（出ない）の表示と、値（ホスト・差出人）が出ないことを確かめる。環境変数の有無は合成ホストの `POST /fixture/mail-settings/environment?on=true|false` で切り替える（検査専用。製品には無い）。
- ⑤（初期設定への組込み）：同じ集中ブラウザー検査の15節で、利用者0人・メール未設定の別の合成ホスト（`SEM_SETUP_FIXTURE=1` と `SEM_MAIL_SETTINGS_FIXTURE=1`。端末表示の発行は検査専用の `POST /fixture/setup-issue-terminal`）を使い、端末表示のリンク→確認→メール送信設定の段階（未設定・巻き戻しの区画なし）→限定セッションでの再認証・巻き戻し・キー登録の先行の拒否→保存と確認メール送信（credentialなし。初期設定中のアカウント宛・リンクは `#/account/setup`）→ボタン1回で確認と有効化（再認証なし）→最初のパスキー→ログイン→通常の管理画面、2回目の表示の拒否、有効化後の403、使用済みリンクの拒否、トークン・パスワードがURL・DOMに無いことを確かめる。
- 静的検査：`authentication-source-checks.py`（配布・JS境界・fixture・workflow）、`browser-ci-checks.py`（CIの割当・個別timeout）、`mock-checks.py`（固定mock171資産）。

## 未接続・確認できていないこと

- **偽SMTPは平文**。TLS経路（STARTTLS・暗黙のTLS・証明書検証）、実SMTP・実メールの到達・迷惑メール判定・SPF／DKIM／DMARC・差出人名の受信側表示、実配置での切替・巻き戻し、実機（実際の端末・OS標準のパスキーUI）、人の受入は未確認（利用者作業）。
- 巻き戻し後に「Aで実際に送れる」ことは、この画面の検査では確認していない（送信器は `Sem.MailSettings.Checks` の演習で確認。画面の検査は偽SMTPが停止していても戻せることまで）。
- 入口（メニューの項）は上記のとおり実認証モードの共通メニューに足した。
- 初期設定の中のメール送信設定（⑤）：`mail-settings-view.js` を `setup-view.js` が `ctx.setup=true` で埋め込む（再認証なし・巻き戻しの区画なし・確認リンクの戻り先は `#/account/setup`）。運用者コマンドの端末判定（TTY）・実際のコンテナでの実行は画面の検査では確かめていない（`Sem.PrivilegedSetup.Checks` の差し替えで確認。実端末は利用者作業）。
