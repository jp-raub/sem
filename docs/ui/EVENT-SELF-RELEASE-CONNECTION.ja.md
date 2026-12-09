# 本人による登録の取り消し（自己解除）

参加者本人が、自分の演奏パートの登録と観覧のみの申込みを、受付中に自分で取り消せるようにする接続。サーバーAPI（`POST /api/ui/events/{id}/my-releases`）と、製品側UI（`ProductUI/event-view.js` の「自分の登録」欄・確認モーダル）を1つのPRで接続する。既存の本人系API（[演奏登録](EVENT-ENTRY-CONNECTION.ja.md)・[観覧申込み](EVENT-SPECTATOR-RELEASE-CONNECTION.ja.md)）と管理者の解除（[EVENT-RELEASE-CONNECTION](EVENT-RELEASE-CONNECTION.ja.md)）の規則を再利用し、**新migrationはない**（保存モデルは変更しない）。

## mockと要件の確認（設計の根拠）

- 採用mock（`src/Sem.Web/wwwroot/`。不変）には、**本人が自分の登録を取り消す操作がない**。登録欄の末尾に「登録後のキャンセルは運営へご相談ください」とあり、登録済みの自分の枠は無効のボタン（`disabled`）で、解除できるのは管理者の「登録解除」（選択した枠を理由つきで解除。`reasonModal`）だけ。観覧の取り消しも無い。mockの解除は `localStorage` 上の模擬で、製品へは流用しない。
- したがって本接続は、**mockに無い製品側の追加UI**（固定mockは変更しない）。確認ダイアログは既存の製品ダイアログ（`#dialog`。本人によるコメント削除の確認と同じ流儀）、結果表示は登録欄の「処理結果」とトーストを使う。
- Notionの要件は参照できていない（このPRで読んでいない）。台帳・要件との差異があれば、PRのレビューで確認する。docsに残る記述は、演奏登録の接続書の「本人の自己解除・変更APIは作らない。管理者の解除はWP16」と、観覧申込みの接続書の「本人の自己解除は未接続」だけで、いずれも「まだ作らない」という段階の記録であり、禁止の理由は書かれていない。

## 規則（仮判断を含む。下の「仮判断」を参照）

- **対象は本人の登録だけ**：自分が登録した演奏枠（`SongParts.AssignedUserId == 自分`）と、自分の観覧のみの申込み（`EventSpectators`）。他人の枠・存在しない枠・他イベントの枠・削除済みの曲／定義の枠が1つでも含まれれば**全件拒否**（409 `assignmentChanged`＋該当の `slotIds`。何も書かない。他人の枠と存在しない枠は区別しない）。対象者を指定する項目は無く、足しても400 `body`。管理者でも、このAPIで取り消せるのは自分の登録だけ（他人の解除は管理者の解除API）。
- **受付フェーズ（Custom）の間だけ**：画面のフェーズ（`phaseId`）が現在の有効フェーズと違えば409 `phaseChanged`（現在のフェーズIDを返す）、有効フェーズが `Custom` でなければ409 `phaseClosed`。曲数上限（`MaxPicks`）は問わない（0でも取り消せる）。**同じ `operationId` の再送は、フェーズが閉じた後でも保存済みの結果を返す**。
- **権限**：演奏登録・観覧申込みと同じ閲覧権限（通常セッションを毎回DBで再確認し、`Enabled`・`EmailConfirmed`・`SecurityStamp`・失効を見る。不明なイベント・Hiddenを見られない利用者は同じ404）。権限の確認は入力検査（400）より先。限定Cookie（登録・復旧・初期設定）は403。
- **冪等**：`RegistrationOperations.Id = "slf:" + H(本人|イベント|operationId) + "/" + n`（演奏登録の `reg:`・管理者の解除の `rel:` と接頭辞を分ける）。`Kind` は `Release`／`RemoveSpectator`（管理者の解除と同形式。行0に全項目の結果）、`SubjectId` も本人。同じ内容の再送は保存済みの結果を返し（何も書かない）、別の内容の同じ `operationId` は409 `operationId`。**既に空いた枠・既にない観覧は `already`**（何も書かず、操作記録も作らない）。
- **書込み**：管理者の解除と**同じ書込み部**（`EventReleaseService.ApplyAsync`。枠の条件付き更新・観覧の削除・操作記録・参加状態・監査を同じ `BEGIN IMMEDIATE` のトランザクションで）を共有する。途中失敗は全体を巻き戻し、500（詳細なし）。
- **監査**：管理者の解除と同じ `Action`（`SongPartReleased`＝演奏登録の解除、`SpectatorRemoved`＝観覧申込みの削除）で、`ActorId`＝本人。`Detail` は「本人による枠の取り消し：理由＝本人の操作」（観覧は「観覧申込みの削除：理由＝本人の操作」）。名前・メール・パート名は書かない。理由は受け取らない（操作記録の `Reason` は固定語「本人の操作」）。
- **流量**：IP別は演奏登録と同じ政策（`sem-event-entry`）、ユーザー別は `EventEntryOptions.SelfReleaseUserPermitLimit`（既定20回／分）。CSRF・Origin・本文上限（32KiB）・`Cache-Control: no-store` は本人系の他のAPIと同じ（`JsonPostBoundary`）。クエリ文字列は400。

## API

`POST /api/ui/events/{id}/my-releases`（実認証モードだけ。demoには存在しない。`MapSemEventEntry` から登録）。

- 要求：`{ "operationId": GUID, "phaseId": string, "slotIds": string[0..100], "spectator": bool }` の4項目だけ（全て必須。余分・重複・欠落は400 `body`）。枠も観覧も指定しない要求は400 `count`。`slotIds` の不正は `slotIds`、`spectator` が真偽値でなければ `spectator`、`operationId`・`phaseId` の不正はそれぞれの固定語。
- 成功（200）：`{ operationId, results: [{kind:"slot", slotId, status} | {kind:"spectator", status}], released, removed }`。`status` は `released`／`removed`／`already`。観覧の項目に利用者IDは付けない。名前・メール・本文は返さない。
- エラー：400（`body`／`operationId`／`phaseId`／`slotIds`／`spectator`／`count`）、401、403、404、409（`operationId`／`phaseChanged`＋`currentPhaseId`／`phaseClosed`／`assignmentChanged`＋`slotIds`）、413、415、422、429、500。
- 通知：**解除メール（`BusinessNotifications`）は積まない**（本人の操作のため。管理者の解除は本人宛てに積む）。`ApplyAsync` に `mail`（既定 true）を足し、本人の取り消しだけ false を渡す。

## UI（`ProductUI/event-view.js`）

- **自分の登録欄**：登録欄（`#entry-panel`）の「処理結果」の下に `#self-release`（見出し「自分の登録」）を出す。本人が演奏者なら自分の枠を「曲 / パート」で並べ、各行に「取り消す」（`button.danger[data-self-release="slot"][data-self-slot]`）。観覧のみなら「観覧のみの申込み」と「取り消す」（`data-self-release="spectator"`）。編集modeでは出さない。有効フェーズが `Custom` でないときは、行は表示するが取り消すボタンは出さず「受付期間外のため、登録の取り消しはできません。変更が必要なときは運営へご相談ください。」と案内する（`#self-release-note`）。
- **確認モーダル**：「取り消す」で既存の `#dialog`（title「登録の取り消し」）を開く。本文は「「曲 / パート」の参加登録を取り消しますか？」（観覧は「観覧のみの申込みを取り消しますか？」）と、枠が空く旨の補足。文は `textContent` だけで入れる。キャンセル・×・Escapeで閉じるとPOSTしない。「取り消す」で**即時に1回**送る（下書きにしない）。送信中は×・Escape・キャンセル・ボタンを無効にし、二重クリックでも1要求。
- **送信**：本文は `{operationId, phaseId, slotIds, spectator}`（対象は1行ずつ）。`operationId` は対象ごとにメモリで保持し、**結果不明（通信失敗・5xx・形式違いの200・`operationId` の違う200）は成功と表示せず、同じ対象・同じ `operationId` で再送**して確認する。400・403・404・409・422・429のように何も記録されなかったと言える応答は、次の送信で新しい `operationId`。成功判定は、`operationId` 一致・項目の完全一致・`status` が `released`／`removed`／`already` のどれかを検証できた200だけ。
- **結果**：成功したらモーダルを閉じ、トースト「登録を取り消しました」（`already` は「既に取り消されています」）を出し、詳細を取り直す（枠が空き、`selfState` が更新され、観覧なら「観覧のみで申し込む」が戻る）。登録欄の「処理結果」にも1行残す。失敗は**モーダルを開いたまま**「何も取り消していません。」を含む固定文で示す。403・404・422と、409の `phaseChanged`／`phaseClosed`／`assignmentChanged` は再送しても同じなので再送ボタンを無効にし、閉じると詳細を取り直す。
- **状態**：本人×イベントのメモリだけ。`localStorage`／`sessionStorage`／Cookieへは保存しない。認証の消失・本人の変更で捨てる（`commentActor`）。
- **案内文**：登録欄の `#entry-scope` の「登録後のキャンセルは運営へご相談ください」を「自分の登録は、受付中に「自分の登録」欄から取り消せます」へ置き換えた（管理者による代理登録の未接続の記述はこのPRでは変えていない）。

## 仮判断（依頼の既定案から変えた点）

依頼の既定案①〜⑦は、次の点を除きそのまま採用した。

- ①の「404/403は存在を漏らさない」：他人・存在しない枠は**全件拒否の409 `assignmentChanged`**（管理者の解除と同じ形）にした。404にすると、本人の画面が古いだけの場合（先に管理者が解除して他人が登録した等）も「イベントがない」と区別できないため。
- ②：Customの間だけ（曲数上限は問わない）。演奏登録は `MaxPicks == 0` で受け付けないが、取り消しは受け付ける（既にある登録を外すだけで、他の人の登録を妨げないため）。
- ④：監査の `Action` は管理者の解除と同じにし、`ActorId == 対象者` と `Detail`（「本人による…」）で区別する（新しい `Action` を足さない。監査ログの表示名は既存のまま）。
- ⑤：管理者への通知は、**日次ダイジェスト**（`DailyDigest`。`RegistrationOperations` の `Register`／`Release` 件数をイベントごとに集計し、管理者へ1日1回）が既存の仕組みで、本人の取り消し（`Kind=Release`）も自動的に「解除」の件数へ数えられる（コード変更なし）。**即時の通知（取り消した直後に担当管理者へ知らせる）は無く、今回も付けない（未接続）**。本人宛てのメールも積まない。
- ⑦：観覧のみの取り消しを含める（`RemoveSpectator`）。演奏→観覧の切替（演奏者が観覧へ変わる）は無い。
- 要求に `spectator`（真偽）を足し、枠と観覧を同じ要求で取り消せる（UIは1行ずつ送る）。
- 本人の操作は `slf:` の接頭辞で、`Release` の `Kind` を管理者の解除と共有する。日次ダイジェスト・`ProxyChangesAsync`（管理者・代理による変更を本人へ知らせる表示。`ActorId != 本人` だけ）は、本人の取り消しを「管理者による変更」として扱わない。

## 未確認・未接続

- **未接続**：担当管理者への即時通知、本人宛ての確認メール、`MaxPicks == 0` のフェーズでの新規登録（従来どおり受け付けない）、本人による演奏から観覧への切替、取り消しの理由入力。
- **未確認（このPRで確認していないこと）**：CI、実機（スマートフォン・タッチ・スクリーンリーダー）、実メール、実volume・公開環境、人の受入確認。ローカルで確認したのは、サーバーの合成検査（`tests/Sem.EventEntry.Checks`）と、実製品ホスト・合成DB・仮想認証器のブラウザー検査（`scripts/event-self-release-browser.cjs`）。
- **既知の限り**：受付済み（チェックイン済み）の参加者が取り消した場合の受付状態は、このPRでは扱っていない（`ApplyAsync` は受付を見ない。管理者の解除と同じ）。

## 検査

- `tests/Sem.EventEntry.Checks/SelfReleaseChecks.cs`（`dotnet run --project tests/Sem.EventEntry.Checks -c Release`）：認証・権限（401・限定Cookie 403・不明／Hiddenは同じ404・入力検査より先）、入力検査（4項目・型・件数・余分な項目＝他人を指定できない）、本人の枠の取り消し（行版・操作記録 `slf:`・監査・参加状態・メール／通知なし・詳細の `selfState`）、冪等（再送・別内容は409・別人の同じ操作番号・already）、他人／存在しない／他イベント／削除済みの枠は全件拒否、観覧のみの取り消し、フェーズ（phaseChanged／phaseClosed／Hiddenは404／`MaxPicks == 0` は可／閉じた後の再送は保存済みの結果）、再登録できること、無効化された本人は401、途中失敗の巻き戻し（枠・操作記録・監査）、422、本文上限、同時実行（同じ操作番号10並列・別の操作番号8並列・管理者の解除との競合）、流量。
- `scripts/event-self-release-browser.cjs`（`SEM_FOCUSED_SELF_RELEASE=1 node scripts/product-authentication-browser.cjs`。CIは `main-integration.yml` の `acceptance-browser-focused` の専用step）：自分の登録欄・確認モーダル（キャンセル・×・Escape）・送信中の二重クリック・本文・DB・各エラー（400／409／422／403／phaseClosed）・結果不明の再送（500・通信失敗・形式違いの200）・実サーバーの `assignmentChanged`・受付期間外・観覧のみ・端末ストレージ・メール表示なし。
- 既存の検査への影響：`#entry-scope` の文言と登録欄の構成（`#self-release`）を足したため、`SEM_FOCUSED_EVENT_ENTRY`・`EVENT_RELEASE`・`EVENT_ANSWER_COMMENT`・`EVENT_COMMENT_DELETE`・`EVENT_REFRESH`・`PROXY_UI*`・`RECEPTION_ADMIN`・`PROGRESS_*`・`BACKUP_SCREEN` をローカルで逐次実行して前提が壊れていないことを確認した（結果はPR本文）。
