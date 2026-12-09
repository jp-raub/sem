# 観覧申込みと管理者による解除（WP16）

台帳の完了条件：通常セッションの本人が観覧を申し込め、人数上限・冪等性をサーバーが保証し、管理者が演奏枠・観覧申込みを理由付きで解除できる。名前・理由・回答本文を応答・監査・ログへ出さない。mockの根拠は `attendance.js`・`entry-refinement.js`・`app.js`・`management.js`（読むだけ。固定mockは変更しない）。

## PR①：観覧申込みのサーバーAPI（本書の現在の範囲）

### 範囲

- **含む**：`POST /api/ui/events/{id}/spectator` 1本。`EventEntryService.SpectateAsync`、入力検査 `EventEntryRules.ParseSpectate`、`EventAuditReader` の表示名「観覧申込み」。
- **含まない（未接続）**：UI（PR②で接続。下記）／管理者による演奏枠の解除・観覧申込みの削除（PR③。管理者の解除は本人の自己解除と別物）／本人の自己解除（後続で接続した。[本人による登録の取り消し](EVENT-SELF-RELEASE-CONNECTION.ja.md)）／演奏→観覧の切替（不可）／管理者の代理登録／通知。
- 既存の保存モデルだけを使う（**新migrationなし**。`Sem.Storage` は変更しない）：`EventSpectators`・`EventParticipantStates`・`RegistrationOperations`（`Kind='Spectate'`）・`Audits`・回答とコメント。
- 演奏登録（WP15）の挙動・応答・検査は変えない。回答・コメントの検査と保存、人数の数え方、参加状態の版更新は、WP15の処理を `EventEntryService` 内の共通処理へ切り出して共有する（重複実装しない）。エンドポイントの前段（境界・セッション・流量・権限確認）も共通。
- 実認証モード（`MapSemEventDetail` 経由）だけで、demoと製品 `Program.cs` には現れない。

### 要求

共通のPOST境界（POST・CSRF・Origin・Content-Type・本文320KiB・厳格JSON）＋IP別 `sem-event-entry`（登録と同じ政策）＋ユーザー別 `SpectateUserPermitLimit`（20回/分）。クエリ文字列は400。応答は全て no-store。権限・対象の確認は入力検査より先（不明・Hidden非管理者は同じ本文の404）。

```json
{"operationId":"<GUID(D)>","phaseId":"<画面が見ていた有効フェーズのID>","answers":{"<設問ID>":"<値>"},"comment":"<任意。trim後3〜2000文字>"}
```

`answers` は必須（設問が無いときは `{}`）。値の規則（YES/NO・必須設問・50件・2000文字）とコメントの規則は演奏登録と同じ。mockのコメント黙殺とは異なり、3文字未満は400。

応答200（名前・ID・本文は返さない）：

```json
{"operationId":"…","status":"registered","answersSaved":2,"commentPosted":true}
```

### 判定の順序（BEGIN IMMEDIATE の1トランザクション）

1. 本人の再確認（有効・メール確認済み・SecurityStamp・失効セッション）。2. イベント・閲覧権限（不明・Hidden非管理者は404）と保存データの判定（422）。3. 冪等：`RegistrationOperations.Id = "spe:" + H(本人|イベント|operationId)`、`Kind='Spectate'`、`RequestHash` に種別・フェーズ・回答・コメントを含める。同じ内容の再送は同じ200（何も書かない）、別内容は409 `operationId`。4. フェーズ：現在の有効フェーズと違えば409 `phaseChanged`（`currentPhaseId` を返す）、`Custom` 以外は409 `phaseClosed`。**曲数上限 `MaxPicks` は問わない**（0でも観覧は受け付ける）。5. 回答の検査（400 `answers`）とコメント期限（409 `commentClosed`）。6. 演奏者は409 `performer`（演奏→観覧の切替は不可）。7. 申込み済みは409 `already`（新しい操作番号での再申込み）。8. 人数上限は演奏＋観覧のユニーク人数（登録APIと同じ式）で、満員は409 `capacity`。9. `EventSpectators` へ追加（行数確認）。10. 参加状態の版を進める。11. 回答・コメントを保存。12. 操作記録（`Reason=''`・`ResultJson='[]'`）。13. 監査：`SpectatorRegistered`（EntityId＝イベントID）、必要なら `EventAnswersUpdated`・`CommentCreated`（種類だけ。本文・名前は書かない）。14. コミット。途中失敗は全体を巻き戻し500（詳細なし）。観覧→演奏の切替は演奏登録APIが既に行う。

### エラー

400 `body`／`operationId`／`phaseId`／`answers`／`comment`、401、403、404、422、429、500。409 は `operationId`／`phaseChanged`／`phaseClosed`／`performer`／`already`／`capacity`／`commentClosed`。

### 検査

`tests/Sem.EventEntry.Checks`：`SpectatorChecks.cs`（404統一・各400・冪等・全件拒否・監査と応答に内容なし・操作記録・強制失敗の全体巻き戻し・422・429）と `ConcurrencyChecks.cs` の追記（最後の人数枠を観覧と登録で取り合う・同一本人の観覧と登録の同時送信・同じ操作番号の同時送信）。静的検査は `scripts/authentication-source-checks.py`（判定順序・共通処理の共有・`EventSpectators` の書込み経路・Auditsに内容なし）。

### 仮判断

観覧の再送（別の操作番号）は409 `already`、流量は20回/分、通知は積まない（観覧は登録・解除メールの対象外）、管理者もHiddenでは観覧できない（`phaseClosed`）、本文上限は登録と同じ320KiB。

## UI接続（WP16 PR②：観覧のみの申込み）

イベント詳細（`ProductUI/event-view.js`）の「YOUR ENTRY」の既存ボタン `#submit-entry` を、上の `POST /api/ui/events/{id}/spectator` へ接続した（実認証モードだけ。demoは従来のmock動作のまま製品APIを呼ばない）。固定mockの画面・DOM・文言は変えず、製品側の描画だけを差し替えた。管理者による解除はPR③（サーバー）・PR④（UI）で別に接続した。

- **モード**：次の条件がすべて揃うときだけ、ボタンは観覧モード（`data-entry-mode="spectator"`・文言「観覧のみで申し込む」。コメントが3文字以上あれば「・コメント投稿」を付ける）になる。①枠を1つも選んでいない　②現在の有効フェーズが `Custom`（`MaxPicks` は問わない。0でも可）　③`selfState==='none'`（演奏者・観覧申込み済みは出さない）　④編集modeでない。枠を選ぶと従来の演奏登録モード（`data-entry-mode="parts"`）へ切り替わり、選択を外すと戻る。
- **満員**：`capacity` があり参加者（演奏＋観覧のユニーク人数）が上限以上のとき、ボタンは「参加人数上限に達しています」で無効（押しても送信しない）。最終判定はサーバー（409 `capacity`）。
- **設問・コメント欄**：`MaxPicks=0`（演奏登録は受付なし）でも、観覧のみを受け付けられる状態（Custom・未登録）なら、設問フォームとコメント欄を有効で描く（`#spectator-note`「演奏パートの登録は受け付けていませんが、観覧のみの申込みはできます。」）。演奏者・申込み済み・Custom以外・編集modeでは無効。実装は `enOpen`（演奏登録の受付中）と `enForm`（設問・コメント欄を使える状態）の分割。
- **送信**：演奏登録と同じ送信関数・規則。`{operationId, phaseId, answers, comment?}`（`slotIds` は送らない）。**必須の設問が未入力なら送信前にUIでブロック**（POSTなし）し、`answers` は有効な全設問をキー付きで送る（設問がなければ `{}`）。コメントはtrim後3文字以上のときだけ送る。送信中は入力・ボタンを無効にして二重クリックを防ぐ。結果不明（通信失敗・5xx・形式違いの200）は成功と表示せず、同じ内容（モードを含む署名）なら**同じ operationId で再送**、内容を変えたら新しい operationId。400・401・403・404・409・422・429のように何も記録されなかったと言える応答は次の送信で新しい operationId。
- **成功**：`status==='registered'`・`operationId` 一致・`answersSaved`（整数）・`commentPosted`（真偽）を検証できた200だけを成功とする。結果に「観覧のみで申し込みました」（＋回答保存・コメント投稿）を出し、詳細を再取得する（`selfState` が `spectator` になり、観覧ボタンは出なくなる）。結果は次の選択まで残す。
- **エラー（成功表示しない）**：409 `performer`（すでにパートに参加登録しているため観覧へ変更できない・再読込）／`already`（申込み済み・再読込）／`capacity`／`phaseChanged`（何も申し込まず再読込）／`phaseClosed`／`commentClosed`（コメント欄を空にして再申込み）／`operationId`、400 `answers`・`comment`・その他、401（認証へ戻す）・403・404・422・429・500。
- **状態**：本人×イベントのメモリだけ（演奏登録と同じ `en`）。localStorage／sessionStorage／Cookieへは保存しない。入力中・送信中は `editing()` が真になり定期再取得を止める。
- **未接続のまま（成功を偽らない）**：設問回答だけの更新／コメントのみの投稿／管理者による代理登録／通知。`#entry-scope`・`#detail-scope` の未接続の一覧から観覧を外し、観覧のみの申込みは接続済みと明記した。
- **mockとの差**：mockの観覧登録（`attendance.js` の `spectator()`）はlocalStorageへ保存し、回答・コメントは別の流れ。製品はサーバーの規則（`MaxPicks` を問わない・コメント3文字未満は送らない・必須はUIで先にブロック）を使い、mockの模擬保存・ダミー値は使わない。

### 仮判断（PR②）

観覧モードは既存の `#submit-entry` を枠未選択のときに切り替える（別ボタンは設けない）／満員の判定は詳細の `participants.length >= capacity`（本人が未登録のときだけ。サーバーが最終判定）／`MaxPicks=0` で本人が演奏者・観覧者の場合は設問・コメント欄を無効のまま／成功後の結果は次の選択まで残す。

### 検査（PR②）

`scripts/event-entry-browser.cjs`（`SEM_FOCUSED_EVENT_ENTRY=1 node scripts/product-authentication-browser.cjs`。`acceptance-browser-events` の専用step・上限3分）に追記：`MaxPicks=0` でも観覧を有効・設問/コメント欄の描画・必須ブロック（POSTなし）・3文字未満コメントは送らない・二重クリックで1回・本文の形（`slotIds` なし・`answers` は全設問）・結果とDB・成功後の `selfState`・コメント同時投稿・枠選択でのモード切替・満員で無効・演奏者／編集mode／閲覧フェーズでは無効・実サーバーの409（capacity／performer／already／phaseChanged）・注入した 409 commentClosed／phaseClosed／operationId・400・403・404・422・429・500・通信失敗・形式違いの200（成功表示しない）・再送の operationId・localStorage不使用・demoに観覧APIがなく製品APIを呼ばない。`scripts/authentication-source-checks.py` のWP15 UIブロックに観覧UIの境界（送信先は共通のPOST部品1箇所・観覧のモード条件・`MaxPicks` を問わないフォーム・成功の検証・`slotIds` を送らない・未接続一覧から観覧を外す）を追加した。実機・実volume・公開環境は未確認。

## UI接続（WP16 PR④：管理者による登録の解除）

イベント詳細（`ProductUI/event-view.js`）の編集モードを、`POST /api/ui/events/{id}/releases`（[サーバーAPI](EVENT-RELEASE-CONNECTION.ja.md)）へ接続した（実認証モードだけ。demoは従来のmock動作のまま製品APIを呼ばない）。固定mockの画面・DOM・文言（`app.js` の `releases`・`#unassign`・`reasonModal`、`attendance.js` の `section.spectator-management`）は変えず、製品側の描画だけを差し替えた。

- **誰に出るか**：全体管理者または当該イベントの担当管理者（`canManage`）が編集モードに入ったときだけ。閲覧モード・権限のない人には出さず（登録済みの枠は従来どおりプロフィール表示用の `data-person`）、`managedSpectators` も返らない。直接APIを呼んでも404。
- **枠の選択**：編集モードでは、タイムテーブルの編集区画の登録済みの枠が `button.cell.occupied[data-slot]`（押すと `.release` が切り替わる。`aria-pressed`・読み上げ名は「曲 / パート」で名前は含めない）になる。何か選ぶと登録欄に `button#unassign.danger`「選択した N 枠を登録解除」が出る。「画面が見ていた登録者」は詳細の `slots[].userId`（公開の詳細が既に返す。メール・氏名はAPIに含まれない）から取る。編集用取得（`registered` の真偽だけ）が詳細と食い違う枠は、解除の選択にしない。
- **理由モーダル**：「登録済みユーザーへの変更理由を入力してください。」／「理由（必須）」。空（空白だけを含む）は「理由を入力してください。」で閉じない。501文字以上・制御文字は固定文言で拒否し、入力値をエコーしない（サーバーと同じ規則：trim後1〜500コードポイント、改行・タブ可）。確定は「下書きに反映」で、通信はしない。1回の確定が `batches` の1要素（同じ理由の枠＋観覧者）になる。まとまりは20件・対象は100件まで（超えると下書きへ入れず案内）。
- **観覧区画**：`section.panel.spectator-management`（「観覧のみの申込み」。名前は名簿から。メールなし）。行ごとの「申込みを削除」→同じ理由モーダル。下書き済みの行は「削除予定（未保存）」。
- **下書き**：メモリだけ（端末ストレージ・Cookieへ保存しない）。登録欄の `#release-draft` に、まとまりごとの「曲 / パート」・観覧の件数・理由を出し、「取り消す」で外せる。編集barの未保存表示に「登録の解除」が加わる。編集モードを出る（キャンセル・離脱・認証消失）と破棄し、通信しない。
- **保存の連鎖**：「変更を保存」は 概要→フェーズ→タイムテーブル→設問→**登録の解除**→担当管理者 の順に別の要求で送る（解除は担当管理者より前＝自己解除で権限を失う前。タイムテーブルを先に送る例外規則でも設問→解除→担当管理者は最後）。一部だけ保存できたときは「登録の解除は保存済みです。担当管理者は未保存です」のように明示し、解除が失敗したときは担当管理者を送らない。成功後は解除を下書きから消し、詳細と編集用タイムテーブルを取り直す。結果は「枠の解除 N件・観覧申込みの削除 M件（既に解除・削除済み K件）」。
- **要求**：`{operationId, batches:[{reason, slots:{枠ID:画面が見ていた登録者ID}, spectators:[userId]}]}`。成功は、`operationId` 一致・対象がちょうど1回ずつ・許された状態語（枠 `released|already`、観覧 `removed|already`）・件数一致の200だけ。
- **結果不明**（通信失敗・5xx・形式違いの200）：成功と表示せず、保存ボタンが「保存結果を確認する」になり、下書きは残る。同じ内容は**同じ operationId・同じ本文**で再送し（サーバーが保存済みなら保存済みの結果を返し、解除後に別人が登録していても再解除しない）、内容を変えたら新しい operationId。
- **assignmentChanged（409）**：サーバーは全件拒否で何も書かない。画面は「何も解除していません」と、登録者が変わった枠（曲 / パート。名前は出さない）を示し、該当の枠を下書きから外し、最新を再取得する。再取得の結果で、既に空いた枠・既にない観覧申込みも下書きから外して理由を表示する（`#release-note`）。残りは新しい operationId でそのまま保存できる。画面を見た後に別の管理者が先に解除した枠は、エラーにせず項目別 `already`（「既に解除・削除済み」）。
- **その他のエラー**：400（内容を受け付けられない）／403／404（権限がなくなった）／409 `operationId`（もう一度保存）／422／429／401（認証へ戻す）。いずれも下書きを残す。
- **未接続のまま（成功を偽らない）**：管理者による代理登録／通知（登録者がいる曲の理由付き削除はタイムテーブル保存へ接続済み。[接続書](EVENT-TIMETABLE-CONNECTION.ja.md#登録者がいる曲の理由付き削除)）（登録・解除メールはWP25 PR⑩で追加した。観覧の削除には積まない。[接続書](BUSINESS-MAIL-CONNECTION.ja.md)）／コメントのみの投稿（設問回答だけの更新はWP17 PR②で接続済み）。`#entry-scope`・`#detail-scope` の未接続の一覧は、解除を接続済みへ移して実態に合わせた（登録者がいる曲の理由付き削除も接続済みへ移した）。
- **画面・通信への漏洩なし**：画面・送信本文・応答・ログ・監査にメール・名前を出さない（応答は項目別の結果と件数だけ。理由は管理者が入力して自分の画面に表示するだけで、応答・監査には含まれない）。静的検査で、解除の経路が1本・端末ストレージ／ログ／メールを使わない・理由は常に文字として表示することを確かめる。
- **mockとの差**：mockは編集モード以外でも枠を押すと即時に解除し、localStorageへ保存する。製品は編集モードの下書きにして、最後の保存で確定する（mockの「最後の保存で確定」の文言どおり）。mockの模擬保存・ダミー値は使わない。

### 仮判断（PR④）

理由モーダルは native の `required` を付けず（空のとき「理由を入力してください。」を出すため）`aria-required` にした／確定ボタンは他の製品モーダルと同じ「下書きに反映」／下書き済みの枠は押せない（取り消しは下書き欄の「取り消す」）／登録者名は編集モードの枠に表示する（詳細が既に公開している表示名。編集用取得は従来どおり名前を返さない）／観覧区画は編集modeだけ（mockと同じ）／成功後は編集モードに留まる。

### 検査（PR④）

`scripts/event-release-browser.cjs`（`SEM_FOCUSED_EVENT_RELEASE=1 node scripts/product-authentication-browser.cjs`。`acceptance-browser-focused` の専用step・上限3分。eventsの所要を抑えるため配置）：選択・理由モーダルの各エラー・下書き・取り消し・キャンセルで通信なし／保存の連鎖の順（概要→設問→解除→担当管理者）とDB・操作記録・監査（理由・名前なし）・応答／別人が先に登録（409）で全件拒否・再取得・下書きの整理・新しい operationId での保存／先に解除済み（already）／結果不明の再送（同じ operationId・同じ本文）・形式違いの200・応答を失ったあとの再送で再解除しない／連鎖の途中失敗の明示／権限のない人にUIが出ない・APIは404／メール・名前・理由が通信・ログへ出ない・端末ストレージ不使用／未接続表示。静的検査は `scripts/authentication-source-checks.py`、step構成は `scripts/browser-ci-checks.py`。実機・実volume・公開環境は未確認。

## PR③〜④

PR③（管理者解除のサーバーAPI）は [EVENT-RELEASE-CONNECTION.ja.md](EVENT-RELEASE-CONNECTION.ja.md)、PR④（管理者解除のUI）は上記。
