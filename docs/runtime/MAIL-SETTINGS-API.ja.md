# メール送信設定API（接続契約）

[メール設定のWeb UI化](MAIL-SETTINGS-WEB-DESIGN.ja.md) 10章③の実装。画面（④ `#/admin/mail`）は実装済み（[接続](../ui/MAIL-SETTINGS-CONNECTION.ja.md)）で、ここには含まない。環境変数の警告と廃止（⑥⑦）は含まない。特権設定への組込み（⑤）による例外は下の「初期設定の限定セッション（⑤）」に記す。送信器（②）は [MAIL](MAIL.ja.md)。

## 配置と権限

- 経路は `/api/admin/mail-settings/{action}`。実認証モードの配線（`MapSemNativeAuthentication`）だけに登録し、demoには存在しない。`Program.cs` に固有の配線は無い。
- 未認証は401、限定セッション（登録用・復旧用・初期設定用Cookie）は403、**全体管理者（`IsAdmin`。特権アカウントを含む）以外は404**（QMAIL2。権限は入力検査より先に確認し、書込みのトランザクション内でも毎回DBで再確認する）。初期設定用Cookieの403だけは、下の⑤の範囲で例外がある。

## 初期設定の限定セッション（⑤・QMAIL1 案A）

- 対象：運用者の端末へ表示したリンク（`setup-privileged --link-to-terminal`）から `/api/setup/confirm` で得た初期設定用の限定セッションだけ。確認メールから始めた限定セッションは403のまま。
- 許す操作：`state`・`draft`・`test-send`・`verify`・`activate`。`reauth-options`・`rollback` は403（固定語 `setup-session-out-of-scope`）。
- 条件（毎回DBで確認）：端末表示の限定セッションが有効、環境変数 `SEM_MAIL_*` なし、DBの有効設定なし。どれかが外れたら403（設定済みなら例外は無効）。
- 本文：`draft` と `activate` に `credential` を入れない（あれば `code: "body"` の400）。再認証の代わりに、テスト送信の宛先は特権アカウントの保存済みアドレスだけ、`activate` は特権アカウント自身が確認した候補だけ（他の利用者が確認した候補は409 `not-verified`）。
- テスト送信の確認リンクは `#/account/setup?revision=…&verify=…`（通常は `#/admin/mail?…`）。冪等の `operationId`・`expectedEpoch`・流量制限は通常と同じ（利用者別の上限は特権アカウントで数える）。
- 有効にした後は、同じ限定セッションの操作はすべて403になり、初期設定は最初のパスキー登録（`/api/setup/passkey-options`）へ進む。
- 状態を変える要求は共通境界（POST限定・本文上限・`application/json`・Origin完全一致・`X-CSRF-TOKEN`＋Antiforgery・厳格JSON）を通す。本文上限は `draft`／`activate`／`rollback` が64KiB（credentialを含むため）、他は1KiB。応答は `no-store`。
- 流量制限（暫定値。`MailSettingsOptions`）：IP別 60回/分（ポリシー `sem-admin-mail-settings`）、利用者別 30回/分、テスト送信は利用者別 5回/時かつIP別 10回/時、検証は利用者別 5回/15分。超過は429。

## 操作

| action | 方法 | 本文 | 再認証 | 成功時の応答 |
|---|---|---|---|---|
| `state` | GET | なし | 不要 | `{status, epoch, environmentConfigured, active, previous, candidate, changedAt, changedBy, operatorAddress}` |
| `reauth-options` | POST | `{purpose}`（`draft`／`activate`／`rollback`） | — | `{options, expiresAt}`（UV必須・本人の鍵だけ・5分・一回限り） |
| `draft` | POST | `{operationId, credential, host, port, security, username, password, fromAddress, fromDisplayName}` | 要（`draft`） | `{candidate}` |
| `test-send` | POST | `{operationId, revisionId}` | 不要 | `{result, recipient, expiresAt}` |
| `verify` | POST | `{revisionId, token}` | 不要 | `{candidate}` |
| `activate` | POST | `{operationId, credential, revisionId, expectedEpoch}` | 要（`activate`） | `state` と同じ形 |
| `rollback` | POST | `{operationId, credential, expectedEpoch}` | 要（`rollback`） | `state` と同じ形 |

- 改訂の表示（`active`・`previous`・`candidate.revision`）：`id`・`state`（`draft`／`verified`／`superseded`）・`host`（全体管理者には表示。QMAIL12）・`port`・`security`（`starttls`／`ssl`）・`username`（末尾4字以外を伏せる）・`passwordSet`（有無だけ。値・長さ・ハッシュは返さない）・`fromAddress`・`fromDisplayName`・`createdAt`・`verifiedAt`。
- `status`：`active`（DBの有効設定あり）／`env`（DBに無く環境変数 `SEM_MAIL_*` で動作中。値は返さない）／`unset`。`environmentConfigured` は環境変数の設定が配置にあるか（真偽だけ）。`status=active` かつ `true` ＝環境変数は残っているが使われていない（10章⑥。画面と起動時の警告の判定に使う）。`operatorAddress` は操作者本人のアドレスを伏せた表示（先頭1字＋ドメイン）。
- 入力検査（項目はちょうどその組。余分・重複・欠落・型違いは `code: "body"`）：ホストはASCIIのDNS名・253字以下で**IPリテラルは拒否**、ポートは587／465／2525、接続方式は `starttls`／`ssl`（平文は選べない）、ユーザー名は空＝認証なし・256字以下、パスワードは空＝**有効な改訂から引き継ぐ**（保護済みの値を複製。有効な改訂が無ければ `code: "password"`）・1〜1024字、差出人アドレスは表示名なし、差出人名は1〜64字。改行・NUL・制御文字・行区切りは拒否（ヘッダー注入）。Reply-To は持たない（QMAIL7）。エラーは固定文と項目別の `code` だけで、入力値を返さない。

## 流れと状態

1. `reauth-options`→`draft`：再認証（challengeを用途・セッションに束縛して一回限りで消費→assertionの本人一致・UV）→ `Draft` の改訂を追加。古い候補（有効・直前以外の `Draft`／`Verified`）は `Superseded` になり、その検証リンクも消える。有効設定は変えない。
2. `test-send`：候補（`Draft`）の設定で、**操作者本人のアカウントのアドレスだけ**へ検証リンクを1通送る（QMAIL4。宛先は入力から受けない）。結果は固定の結果コード `accepted`／`address-rejected`／`connect-failed`／`tls-failed`／`auth-failed`／`rejected`／`timeout` だけ（SMTP応答本文・ホストは返さない）。送り直すと前のリンクは無効、送信に失敗したリンクも無効。
3. `verify`：検証メールのリンク（`#/admin/mail?revision=…&verify=…`。画面は④）を、**テスト送信した本人がログインした状態でボタン操作**して呼ぶ。30分以内・一回限り。成功で `Verified`。
4. `activate`：`Verified` かつ検証から30分以内の候補だけ。`expectedEpoch` が現在の Epoch（行なし＝0）と違えば409（`code: "expectedEpoch"`）で何も変えない。旧の有効は直前へ、旧の直前は `Superseded`。未検証は409（`not-verified`）、期限切れは409（`verification-expired`）。
5. `rollback`：有効と直前を入れ替える。**再検証は不要・再認証は必要**（QMAIL10）。`expectedEpoch` 条件付き。直前が無ければ409（`no-previous`）。
- 送信器（②）は送信のたびに Epoch を確かめて読み直すため、切替・巻き戻しは再起動なしで反映される。

## 冪等・競合

- `draft`／`test-send`／`activate`／`rollback` は `operationId`（GUID）を取る。キーは `Audits.Id = "msa:" + H(操作者|operationId)`（migrationなし）。同じキーの再送は、同じ内容なら元の結果（現在の状態）を返し、別の操作・別の内容なら409（`code: "operationId"`）。再送では再認証を消費しない。テスト送信の再送は送り直さない。
- 書込みは BEGIN IMMEDIATE の1トランザクション（権限の再確認→冪等照合→状態の照合→本体→監査）。同じ `expectedEpoch` の同時切替は1件だけ成功し、他は409。

## 秘密・SSRF・監査

- パスワードは受信直後に Data Protection（目的 `SEM.MailSettings.v1`。②と同じ）で保護したBLOBだけを保存し、平文は保護とテスト送信の直前の復号の間だけメモリに置く（使い終えたバッファは消す）。応答・監査・ログ・例外へ出さない。
- テスト送信と、有効設定での送信（②の送信器の製品経路）は `MailEndpointGuard` を通す：名前解決後の**全**アドレスを検査し、ループバック・プライベート・リンクローカル（169.254.169.254 を含む）・CGNAT・ULA・サイトローカル・マルチキャスト・未指定・文書用・6to4／NAT64／Teredo・IPv4互換を1つでも含めば接続しない。接続は**検査したIP**へ行い（DNS rebinding 対策）、TLSのSNI・証明書検証はホスト名のまま（緩めない）。ループバックを許す差し込み口（`MailProbeOverride`）は internal で tests だけが登録する。
- 監査（`Audits`）は固定語の Action（`mail-settings.draft`／`.test-sent`／`.verified`／`.activated`／`.rolled-back`）・操作者・改訂ID・時刻と、Detail に「変更された項目名の一覧」または結果コードだけ。ホスト・ユーザー名・アドレス・パスワード・トークンは書かない。診断ログは段階と理由の固定語（`SEM_MAIL_SETTINGS_BOUNDARY`）だけ。

## 検証

- `tests/Sem.MailSettings.Checks`（合成認証ホスト・一時SQLite・使い捨て鍵・loopbackの偽SMTP 2台・合成の名前解決表。CI の統合検査に追加）：権限（401／403／404）・境界（Origin・CSRF・本文上限・no-store）、再認証なし／用途違い／他人のchallenge／UVなし／一回限り／期限切れの拒否、入力検査（IPリテラル・ポート・ヘッダー注入）、未検証の切替拒否、検証リンクの期限・一回限り・本人限定・再送で無効、検証から切替までの期限、`expectedEpoch` の競合、同時切替（1件だけ成功）、A→B→Bを停止→Aへ巻き戻し→Aで送れる、冪等の再送（候補保存・テスト送信・巻き戻し）、SSRF（private／メタデータ／ULA／混在／IPv4写像／ループバック）、結果コード、流量制限、パスワード・トークンが応答・DBの値・DBファイル・ログ・監査に無いこと。
- 未実施：パスキーの実暗号検証（固定結果の差し替え境界で代替。④のブラウザー検査で確認）、TLS経路（STARTTLS／暗黙TLS・証明書検証。偽SMTPは平文）、実SMTP・実メールの到達、実配置での切替・巻き戻し（いずれも利用者作業）。
