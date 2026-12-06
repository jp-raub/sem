# 任意通知Pushの全体スイッチの接続

管理者の任意通知（[MANUAL-NOTIFICATION-CONNECTION](MANUAL-NOTIFICATION-CONNECTION.ja.md)）を**Pushでも届けるかどうかの全体ゲート**（`ManualNotificationPushActivation`。Id=1・`Enabled`・`Epoch`）を、全体管理者がアプリ内からON/OFFするAPI。**WP25 PR⑩はサーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない。UIは次のPR）。休眠していた `ManualNotificationPushActivationOperation`（冪等・Epochの操作行）を初めて使う。**実Push・実VAPID鍵・実DBには触れていない**（合成データ・一時SQLiteの検査だけ）。

これにより、配信側（[Push配信の接続](PUSH-DELIVERY-CONNECTION.ja.md)）で「運用者がActivationをONにする手段が無い」としていた件は、アプリ内APIで解消した。`--host-operator push-activation` 案は廃止ではなく**不要になった**（実装しない）。

## API

実認証モード（`MapSemEventCreation` 経由）だけに登録され、demoには存在しない。`Program.cs` は変更しない。

| メソッド・経路 | 内容 |
|---|---|
| `GET /api/ui/admin/manual-push` | `{enabled, epoch, senderConfigured}`。行が無ければ `{false, 0, …}`（OFF） |
| `POST /api/ui/admin/manual-push` | 本文 `{operationId, expectedEpoch, enabled}` → `{enabled, epoch}` |

- **権限**：全体管理者だけ（毎回DBで確認。変更はトランザクション内で再確認）。未認証は401、限定セッション（登録用・復旧用・初期設定用のCookie）は403、**全体管理者以外（一般・担当管理者・降格後）は読取・変更とも404**（非公開方針。本文は同一で、状態・入力検査の結果を返さない）。権限は入力検査（400）より先に確認する。
- **`senderConfigured`**：送信器が有効（`IPushSender` が `DisabledPushSender` でない＝VAPID設定が揃っている）かの**真偽だけ**。鍵・設定値・送信器の中身は返さない。`false` のままONにしても配信は成功扱いにならない（NotConfigured）。
- **境界**：実認証・共通のPOST境界（CSRF・Origin・`application/json`・本文1KiB上限）・`no-store`・クエリ文字列は400。流量制限は既存の `EventAdminOptions` の流儀で、IP別（既存の `sem-event-admin`／読取政策）＋ユーザー別（`ManualPushActivationUserPermitLimit`＝30回/分〔暫定値〕。読取と変更は別の枠）。
- **入力検査**（400。入力値は応答へ反映しない）：項目はちょうど3つ（余分・重複・欠落は `body`）。`operationId` は空でない36字のGUID（`operationId`）、`expectedEpoch` は 0 以上の整数（`expectedEpoch`）、`enabled` は真偽値（`enabled`）。

## 保存・Epoch

- 行が無い＝OFF・Epoch 0。**値が変わる遷移ごとに新しいEpochを使う**（再利用しない）：行なし→ON は Epoch 1 で INSERT、行あり（ON⇔OFF）は `UPDATE … WHERE Epoch = expectedEpoch` の行数確認で Epoch+1。例：行なし → ON(1) → OFF(2) → ON(3)。
- **同じ値の要求は Activation を書かない**（ON→ON、OFF→OFF、行なしのOFFを含む）。操作行だけ冪等のために保存する（`Changed=0`・`ResultEpoch=ExpectedEpoch`。CHECK制約に適合）。
- `expectedEpoch` が現在値と違えば **409 `{code:"version"}`**（現在値は返さない。画面は再読込して確認する）。何も書かない（操作行も残さない）。
- 1トランザクション（`BEGIN IMMEDIATE`）：権限の再確認 → 操作行による冪等照合 → Epoch照合 → Activation → 操作行 → 監査（変更があった遷移だけ）。途中失敗は全体を巻き戻す（500・固定文言・例外本文なし）。

## 冪等

`ManualNotificationPushActivationOperation.Id` ＝ `operationId`。同じ操作者・同じ内容（`enabled`・`expectedEpoch`）の再送は、**保存済みの結果**（`{enabled, epoch=ResultEpoch}`）を200で返す（現在の状態が進んでいても再適用しない・何も書かない）。内容違い・別操作者は **409 `{code:"operationId"}`**（操作者・操作番号は返さない）。

## 監査

`ManualPushActivationEnabled`／`ManualPushActivationDisabled`、EntityId=`site`。**変更があった遷移だけ**（同値の要求は監査を残さない）。種別とIDだけで、Epoch・入力値・鍵は書かない。イベント別の監査ログには混ざらない（EntityIdがイベントではない）。

## OFFの意味

- OFFにすると、受付済み（Admission）で**未送信**の任意通知のPushは、次のワーカー周期の送信直前の再確認（Activation がONかつ Admission のEpochが現在値と一致）で `Suppressed`（`Deactivated`）になり送られない。**再ONしても止めた分は遡及して送られない**（再ONは新しいEpochで、古いEpochのAdmissionとは一致しない）。再ON後に受け付けた通知だけが対象。
- **送信中の最大数件は止まらない可能性**がある。ワーカーは送信直前に再確認してから送るため、その確認を通過してHTTP送信中の配信（周期あたり最大の並列数＝20件まで）は、OFFにした後でも完了しうる。OFFは「新たな送信の開始」を止める操作で、すでに送信器へ渡った送信を取り消すものではない。
- 受信箱（`Messages`）への配信はこのスイッチと無関係（Pushだけを止める）。開催・準備通知・本人の開始通知もこのスイッチを参照しない。

## 検査

- `tests/Sem.EventAdmin.Checks/ManualPushActivationChecks.cs`（実HTTP経路・合成DB・FakeClock）：権限（未認証401・限定Cookie403・失効／停止／Stamp変更401・一般／担当管理者／降格後404）・入力400・行なし→ON(1)→OFF(2)→ON(3)・同値は書かない・行なしのOFF・409 version（現在値なし）・冪等（同一再送・内容違い・別操作者・同値の再送）・並列（同じ `expectedEpoch` の20並列で成功1件、同じ操作番号の並列）・監査（種別とsiteだけ・同値は残さない）・変わる表の厳密確認（全テーブルの指紋）・Tx失敗で全巻き戻し（トリガー注入）・流量制限・ログへ入力値を出さない・`senderConfigured` が送信器の値を返さない。
- `tests/Sem.Notification.Checks/WorkerChecks.cs`（`SwitchApiAsync`）：APIと同じサービスでOFF→未送信のAdmissionが `Suppressed`（`Deactivated`）になる。再ONでも止めた分は送られず、再ON後に受け付けた通知だけが送られる。
- `scripts/authentication-source-checks.py`：登録点（`MapSemEventCreation` 経由だけ・`Program.cs` 不変）・ILogger／Console／自前の時刻なし・TimeProviderだけ・Tx内の権限再確認・条件付きUPDATEと行数確認・監査種別・書込み経路がこのサービスだけ。

## 未実施・次

- 実VAPID鍵・実Pushサービス・実端末への到達は未確認（ユーザー作業）。
- UI（管理者向けのスイッチ・`senderConfigured` の表示・OFFの注意書き）は下の「UI接続（WP25 PR⑪）」で接続した。

## UI接続（WP25 PR⑪）

上のAPI（`GET／POST /api/ui/admin/manual-push`）を、サービス管理（`#/admin/users`。全体管理者のみ）の既存の編集モードへ接続した。**UIだけ**（`ProductUI/admin-users-view.js` の拡張と `authentication.js` の読取1行。新規JS・サーバー・`wwwroot`・`Program.cs`・migrationは変更しない。実Push・実VAPID鍵・実DBには触れていない）。

### 画面の挙動

- **区画**：「サイトの基本設定」の直後に「任意通知のPush配信」を置く（`.panel`・既存のクラスだけ。新しいCSSは足さない）。現在の状態（ON／OFF）、スイッチ（チェックボックス）、「受信箱への配信には影響しません」の補足、OFFの注意書き（「OFFにすると未送信分は止まり、再びONにしても止めた分は送られません。送信中の数件は止まらない場合があります」）を常に出す。閲覧（編集モード外）ではスイッチは操作できない。
- **送信設定の注意**：`senderConfigured=false` のときだけ「送信設定（VAPID）が未設定のため、ONでも送られません。」を出す（`true` では出さない）。
- **読取**：`authentication.js` の `loadAdministration` が、サイト設定の読取の直後に `GET /api/ui/admin/manual-push` を**別に**呼ぶ（共有の応答形状は変えない）。応答は strict に検査する（キーは `enabled`・`epoch`・`senderConfigured` ちょうど、型は真偽・0以上の整数・真偽、本文1KiB以内）。失敗・形式違い（キー欠落・型違い・負のEpoch・余分なキー）はこの区画だけ「表示できません。OFFという意味ではありません」の失敗表示＋再読み込みにし、他の区画は残す（編集モードには入れない。他の区画と同じ流儀）。401はログインへ戻す。
- **編集**：編集モードで下書きにする。変更があれば編集バーに「Push配信に未保存の変更があります」と出し、保存すると「ON」／「OFF」に変わることを区画に示す。
- **保存**：「変更を保存」で、**サイト設定→Push配信→テーマ→プリセット→プロフィールの追加設問→権限**の順に確定する（Push配信はサイト設定の直後）。変更したときだけ1要求 `{operationId, expectedEpoch, enabled}`（`expectedEpoch` は読込時の値）。成功は `{enabled, epoch}` のキー・型・「送った値と同じ `enabled`」「Epochが進んだ」を検査したときだけ受け入れる。違う形の200は結果不明として扱う。
- **ONの確認**：ONにする保存の前に、画面内の確認（`confirm()` は使わない）を出す。文言は「ONにすると、管理者が送る任意通知がPushで参加者の端末へ届くようになります。OFFにすると未送信分は止まり、再びONにしても止めた分は送られません。送信中の数件は止まらない場合があります」。「ONにして保存」で確定、「戻る」で閉じる（下書きは保持・何も送らない）。OFFの保存、および結果不明の再送（確認済みの同じ内容）では確認を出さない。スイッチを切り替えると確認はやり直す。
- **失敗の区別**（下書きを保持し、状態は巻き戻さず、成功と表示しない）：400（入力内容の確認）／401（ログインへ戻す）／403・404（全体管理者の権限が必要。404は非公開方針による）／429／409 `version`（「最新を読み込む」で最新のON・OFFを取り直す。触っていなければ最新の値にし、選んだ値は下書きとして残す）／409 `operationId`（別の内容で使用済み）／通信断・5xx・形式違いの200は結果不明（「保存結果を確認する」で同じ `operationId`・同じ内容を再送。サーバーが保存済みなら二重には保存されない）。途中の対象で止まったときは「保存済み」「未送信」を明示する。
- 値は必ずエスケープ。Web Storageは使わない。demoでは製品APIを呼ばない（demoには存在しない）。

### mockとの意図した差分

- 固定mockにこの区画は無い（任意通知のPush配信は製品側の区画）。見た目は「サイトの基本設定」と同じ `.panel`・`.notice`・`.tiny muted`・`.actions` を使い、新しいCSSは足していない。

### 仮判断

- 読取に失敗したときは、他の区画と同じく編集モードに入れない（読めない状態で保存しない）。
- 確認はスイッチを「ON」へ切り替えた保存のときだけ（OFFは止める操作なので確認しない）。
- 保存後の `senderConfigured` は直前の読取の値を保つ（POSTの応答には含まれない）。保存後は読み直すので、画面は最新の値になる。

### 検証と未確認

- **ローカル実施（合成DB・仮想認証器・実製品ホスト）**：`scripts/service-settings-browser.cjs` の節「任意通知のPush配信（全体スイッチ）」（`SEM_FOCUSED_SERVICE_SETTINGS=1`）。区画の位置・OFF→ON→OFF→ONの保存（Epoch 1→2→3）・確認文（戻る／確定・OFFでは出ない）・保存順（サイト設定→Push配信）・`senderConfigured` の注意（実ホストはfalse、注入でtrue）・読取失敗／形式違い／401・実サーバーの409 `version`（再読込→再保存）・注入の409 `operationId`／400／403／404／429／500／通信断／形式違いの200・結果不明（応答だけ失われた場合の同じ `operationId` の再送）・サイト設定が保存済みでPush配信だけ失敗・幅390／1440と暗色・401（保存時）・全体管理者でなければ区画も入口も出ない（APIは404）。既存の権限・サイト設定の節も新しい読取で変わらず成功。
- 全体の所要は約400秒（読取の流量制限〔IP別180回／分〕の窓待ちを含む。節の追加分は約120秒）。CIの該当ステップの `timeout-minutes` を 6→8 に上げ、`scripts/browser-ci-checks.py` の期待値も合わせた。併せて、既存の節「検証のブロック」の入口を、再ログイン直後の再描画と重ならないよう読み込み直しに変えた（全体実行で2回に1回ほど、入力が新しい画面へ届かず失敗する既存の競合をローカルで確認したため）。
- 他のサービス管理系の検査（`SEM_FOCUSED_ADMIN_USERS`＝185検査・`SEM_FOCUSED_THEME_SETTINGS`＝148検査）も新しい読取のもとで成功を確認した。
- 静的検査 `scripts/authentication-source-checks.py` のUI境界（送信先・保存順・`confirm()` なし・端末保存なし・読取の位置）。
- **未確認**：CI（push後）、実VAPID鍵・実Pushサービス・実端末への到達、公開応答、実機、人の受入、実DB。
