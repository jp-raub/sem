# メール送信設定API（接続契約）

[メール設定のWeb UI化](MAIL-SETTINGS-WEB-DESIGN.ja.md) 10章③の実装。画面（④ `#/admin/mail`）は実装済み（[接続](../ui/MAIL-SETTINGS-CONNECTION.ja.md)）で、ここには含まない。環境変数の警告と廃止（⑥⑦）は含まない。**旧の操作（`draft`・`test-send`・`verify`・`activate`・`rollback`）は T61 PR-3 で撤去した**（404。仕様の正本は [REWORK-DESIGN](MAIL-SETTINGS-REWORK-DESIGN.ja.md) の2.8・12章）。特権設定への組込み（⑤）による例外は下の「初期設定の限定セッション（⑤）」に記す。送信器（②）は [MAIL](MAIL.ja.md)。

## 配置と権限

- 経路は `/api/admin/mail-settings/{action}`。実認証モードの配線（`MapSemNativeAuthentication`）だけに登録し、demoには存在しない。`Program.cs` に固有の配線は無い。
- 未認証は401、限定セッション（登録用・復旧用・初期設定用Cookie）は403、**全体管理者（`IsAdmin`。特権アカウントを含む）以外は404**（QMAIL2。権限は入力検査より先に確認し、書込みのトランザクション内でも毎回DBで再確認する）。初期設定用Cookieの403だけは、下の⑤の範囲で例外がある。

## 初期設定の限定セッション（⑤・QMAIL1 案A。T61 で新しい操作へ移行）

- 対象：運用者の端末へ表示したリンク（`setup-privileged --link-to-terminal`）から `/api/setup/confirm` で得た初期設定用の限定セッションだけ。確認メールから始めた限定セッションは403のまま。
- 許す操作：`state`・`pending`・`submit`・`resend`・`approve`。`reauth-options` は403（固定語 `setup-session-out-of-scope`）。旧の5操作は存在しない（404）。
- 条件（毎回DBで確認）：端末表示の限定セッションが有効、環境変数 `SEM_MAIL_*` なし、DBの有効設定なし。どれかが外れたら403（設定済みなら例外は無効）。
- 本文：`submit` と `approve` に `credential` を入れない・`approve` に `reason` も入れない（あれば `code: "body"` の400）。再認証の代わりに、確認メールの宛先は特権アカウントの保存済みアドレスだけ、承認の理由は固定文「初期設定」、承認できるのは特権アカウント自身が保存した候補だけ。完了条件は、特権アカウント自身が承認した有効な設定（`VerifiedBy`）。
- 確認メールのリンクは `#/account/setup?revision=…&approve=…`（通常は `#/admin/mail?…`）。冪等の `operationId`・`expectedEpoch`・流量制限は通常と同じ（利用者別の上限は特権アカウントで数える）。
- 有効にした後は、同じ限定セッションの操作はすべて403になり、初期設定は最初のパスキー登録（`/api/setup/passkey-options`）へ進む。
- 状態を変える要求は共通境界（POST限定・本文上限・`application/json`・Origin完全一致・`X-CSRF-TOKEN`＋Antiforgery・厳格JSON）を通す。本文上限は `submit`／`approve` が64KiB（credentialを含むため）、他は1KiB。応答は `no-store`。
- 流量制限（暫定値。`MailSettingsOptions`）：IP別 60回/分（ポリシー `sem-admin-mail-settings`）、利用者別 30回/分、確認メールの送信（`submit`・`resend` の合計）は利用者別 5回/時かつIP別 10回/時、承認は利用者別 5回/15分。超過は429（再認証の消費・保存より前）。

## 操作

| action | 方法 | 本文 | 再認証 | 成功時の応答 |
|---|---|---|---|---|
| `state` | GET | なし | 不要 | `{status, epoch, environmentConfigured, active, changedAt, operatorAddress}` |
| `pending` | GET | なし | 不要 | `{pending: null \| {state, revisionId, expiresAt, summary}}`（`state`＝`awaiting`／`expired`／`other`。要約は保存した本人にだけ） |
| `reauth-options` | POST | `{purpose}`（`submit`／`approve`） | — | `{options, expiresAt}`（UV必須・本人の鍵だけ・5分・一回限り）。旧の用途（`draft`／`activate`／`rollback`）は400 |
| `submit` | POST | `{operationId, credential, host, port, security, username, password, fromAddress, fromDisplayName}` | 要（`submit`） | `{revisionId, stage, result, recipient, expiresAt}` |
| `resend` | POST | `{operationId, revisionId}` | 不要（保存した本人だけ） | `submit` と同じ形 |
| `approve` | POST | `{operationId, credential, revisionId, token, reason, expectedEpoch}` | 要（`approve`） | `state` と同じ形 |

- `state` は `candidate`・`previous`・`changedBy` を返さない（T61 PR-3。承認待ちの候補の接続先・差出人を他の管理者へ見せない。Q49）。変更内容の要約は `pending`（保存した本人にだけ）。
- 改訂の表示（`active`）：`id`・`state`（`draft`／`verified`／`superseded`）・`host`（全体管理者には表示。QMAIL12）・`port`・`security`（`starttls`／`ssl`）・`username`（末尾4字以外を伏せる）・`passwordSet`（有無だけ。値・長さ・ハッシュは返さない）・`fromAddress`・`fromDisplayName`・`createdAt`・`verifiedAt`。
- `status`：`active`（DBの有効設定あり）／`env`（DBに無く環境変数 `SEM_MAIL_*` で動作中。値は返さない）／`unset`。`environmentConfigured` は環境変数の設定が配置にあるか（真偽だけ）。`operatorAddress` は操作者本人のアドレスを伏せた表示（先頭1字＋ドメイン）。
- 入力検査（項目はちょうどその組。余分・重複・欠落・型違いは `code: "body"`）：ホストはASCIIのDNS名・253字以下で**IPリテラルは拒否**、ポートは587／465／2525、接続方式は `starttls`／`ssl`（平文は選べない）、ユーザー名は空＝認証なし・256字以下、パスワードは空＝host・port・方式・ユーザー名がすべて有効な改訂と同じときだけ**引き継ぐ**（違えば `code: "password"`）・1〜1024字、差出人アドレスは表示名なし、差出人名は1〜64字で書式文字（Cf）も拒否。改行・NUL・制御文字・行区切りは拒否（ヘッダー注入）。Reply-To は持たない（QMAIL7）。エラーは固定文と項目別の `code` だけで、入力値を返さない。
- 承認の理由 `reason`：前後の空白を除いて1〜500字。制御・書式・行／段落区切り・未割当・私用・孤立サロゲートを含まない。**セミコロン類を一切受けない**：NFKC で `;` になる文字（`；`・`﹔`・`;`・U+037E など）は拒否し、見えない結合文字（U+034F・異体字選択子 U+FE00〜FE0F／U+E0100〜E01EF・囲み記号）も拒否する（`code: "reason"`）。監査 Detail の区切りが「；」なので、理由の中に区切りが作れず、「；理由=」「；変更項目=」で表示を偽装できない。保証するのは「理由に区切りが入らない」ことだけで、理由の内容の真偽や、他の紛らわしい文字までは防がない。

## 流れと状態

1. `reauth-options`→`submit`：再認証（challengeを用途・セッションに束縛して一回限りで消費→assertionの本人一致・UV）→ `Draft` の改訂を追加（古い候補は `Superseded`、旧の `msv:` 行・新の `msp:` 行はすべて消える）→**接続確認**（接続・TLS・ログインまで。メールは送らない。`MailEndpointGuard` を通る）→成功したら承認トークン（`msp:`・30分・一回限り）を作る→**確認メール**を操作者本人のアドレスだけへ送る（変更承認URL）。失敗は固定の結果コード `address-rejected`／`connect-failed`／`tls-failed`／`auth-failed`／`rejected`／`timeout` と段階（`check`／`send`）だけ。有効設定は変えない。
2. `resend`：保存した本人が、最新の `Draft` について接続確認からやり直して新しいトークンで確認メールを送る（前のリンクは無効）。
3. `approve`：確認メールのリンク（`#/admin/mail?revision=…&approve=…`）を、保存した本人がログインした状態で開き、理由を書いてボタン操作して呼ぶ（リンクを開いただけでは何も変わらない）。1トランザクションで 権限・冪等・`expectedEpoch`（違えば409）→トークンの消費→`Draft`・最新・保存した本人の確認→`Verified`・状態表の切替（旧の有効は直前へ、旧の直前は `Superseded`）→監査 `mail-settings.approved`（変更項目と理由）。どこかで外れたら全体を巻き戻す（トークンの消費も戻る）。
- 「巻き戻し」専用の操作は無い。前の設定へ戻すときは、その設定を新しい変更として `submit`→`approve`（理由必須）で行う（理由なしで有効設定を入れ替える手段を残さない）。直前の改訂 `PreviousRevisionId` は履歴として書き続けるが、API では返さない。
- 送信器（②）は送信のたびに Epoch を確かめて読み直すため、承認は再起動なしで反映される。
- **旧の検証トークン（`msv:`）**：発行も消費もしない。移行前の行が残っていても承認は `msp:` の行・用途 `mail-settings-approve:` のハッシュだけを見るので使えず、次の `submit` で掃除される。旧の `draft`／`test-send` が作った `Draft`／`Verified` の改訂も、次の `submit` で `Superseded` になる。

## 冪等・競合

- `submit`／`resend`／`approve` は `operationId`（GUID）を取る。キーは `Audits.Id = "msa:" + H(操作者|operationId)`（migrationなし）。同じキーの再送は、同じ内容なら元の結果を返し、別の操作・別の内容なら409（`code: "operationId"`）。再送では再認証を消費せず、接続確認・送信も繰り返さない。
- 書込みは BEGIN IMMEDIATE の1トランザクション（権限の再確認→冪等照合→状態の照合→本体→監査）。同じ承認の同時要求は1件だけ成功する。

## 秘密・SSRF・監査

- パスワードは受信直後に Data Protection（目的 `SEM.MailSettings.v1`。②と同じ）で保護したBLOBだけを保存し、平文は保護と接続確認・送信の直前の復号の間だけメモリに置く（使い終えたバッファは消す）。応答・監査・ログ・例外へ出さない。
- 接続確認・確認メール送信と、有効設定での送信（②の送信器の製品経路）は `MailEndpointGuard` を通す：名前解決後の**全**アドレスを検査し、ループバック・プライベート・リンクローカル（169.254.169.254 を含む）・CGNAT・ULA・サイトローカル・マルチキャスト・未指定・文書用・6to4／NAT64／Teredo・IPv4互換を1つでも含めば接続しない。接続は**検査したIP**へ行い（DNS rebinding 対策）、TLSのSNI・証明書検証はホスト名のまま（緩めない）。ループバックを許す差し込み口（`MailProbeOverride`）は internal で tests だけが登録する。
- 監査（`Audits`）は固定語の Action（`mail-settings.submitted`／`.resent`／`.approved`。初回設定の端末経路は `.activated`）・操作者・改訂ID・時刻と、Detail に「変更された項目名の一覧」と結果コード（承認は利用者が書いた理由）だけ。ホスト・ユーザー名・アドレス・パスワード・トークンは書かない。移行前に書かれた旧の Action（`.draft`／`.test-sent`／`.verified`／`.rolled-back`）の行は履歴として残る。診断ログは段階と理由の固定語（`SEM_MAIL_SETTINGS_BOUNDARY`）だけ。

## 検証

- `tests/Sem.MailSettings.Checks`（合成認証ホスト・一時SQLite・使い捨て鍵・loopbackの偽SMTP・合成の名前解決表。CI の統合検査に追加）：権限（401／403／404）・境界（Origin・CSRF・本文上限・no-store）、旧操作（`draft`・`test-send`・`verify`・`activate`・`rollback`）が管理者・限定セッションでも404・旧の再認証用途が400、`state` の項目が6つだけ（`candidate`・`previous`・`changedBy` なし）、再認証なし／用途違い／他人のchallenge／UVなし／一回限り／期限切れの拒否、入力検査、接続確認の失敗で送らない・有効設定不変、承認リンクの期限・一回限り・本人限定・再送で無効、理由の必須・長さ・セミコロン類と見えない結合文字の拒否、`expectedEpoch` の競合、同時承認（1件だけ成功）、A→B→Bを停止→Aを新しい変更として承認→Aで送れる、冪等の再送、SSRF、結果コード、流量制限、**移行期の旧 `msv:` 行・旧 `Draft`／`Verified` の改訂が残っていても承認が拒否され次の保存で掃除されること**、初期設定（端末表示の限定セッション）の流れとログ・監査・DBにトークン・確認リンク・パスワードが無いこと。
- 未実施：パスキーの実暗号検証（固定結果の差し替え境界で代替。ブラウザー検査で確認）、TLS経路（STARTTLS／暗黙TLS・証明書検証。偽SMTPは平文）、実SMTP・実メールの到達、実配置での切替（いずれも利用者作業）。
