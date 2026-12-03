# 観覧申込みと管理者による解除（WP16）

台帳の完了条件：通常セッションの本人が観覧を申し込め、人数上限・冪等性をサーバーが保証し、管理者が演奏枠・観覧申込みを理由付きで解除できる。名前・理由・回答本文を応答・監査・ログへ出さない。mockの根拠は `attendance.js`・`entry-refinement.js`・`app.js`・`management.js`（読むだけ。固定mockは変更しない）。

## PR①：観覧申込みのサーバーAPI（本書の現在の範囲）

### 範囲

- **含む**：`POST /api/ui/events/{id}/spectator` 1本。`EventEntryService.SpectateAsync`、入力検査 `EventEntryRules.ParseSpectate`、`EventAuditReader` の表示名「観覧申込み」。
- **含まない（未接続）**：UI（PR②で接続。下記）／管理者による演奏枠の解除・観覧申込みの削除（PR③。管理者の解除は本人の自己解除と別物）／本人の自己解除／演奏→観覧の切替（不可）／管理者の代理登録／通知。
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

観覧の再送（別の操作番号）は409 `already`、流量は20回/分、通知は書かない、管理者もHiddenでは観覧できない（`phaseClosed`）、本文上限は登録と同じ320KiB。

## UI接続（WP16 PR②：観覧のみの申込み）

イベント詳細（`ProductUI/event-view.js`）の「YOUR ENTRY」の既存ボタン `#submit-entry` を、上の `POST /api/ui/events/{id}/spectator` へ接続した（実認証モードだけ。demoは従来のmock動作のまま製品APIを呼ばない）。固定mockの画面・DOM・文言は変えず、製品側の描画だけを差し替えた。管理者による解除（PR③④）は未接続。

- **モード**：次の条件がすべて揃うときだけ、ボタンは観覧モード（`data-entry-mode="spectator"`・文言「観覧のみで申し込む」。コメントが3文字以上あれば「・コメント投稿」を付ける）になる。①枠を1つも選んでいない　②現在の有効フェーズが `Custom`（`MaxPicks` は問わない。0でも可）　③`selfState==='none'`（演奏者・観覧申込み済みは出さない）　④編集modeでない。枠を選ぶと従来の演奏登録モード（`data-entry-mode="parts"`）へ切り替わり、選択を外すと戻る。
- **満員**：`capacity` があり参加者（演奏＋観覧のユニーク人数）が上限以上のとき、ボタンは「参加人数上限に達しています」で無効（押しても送信しない）。最終判定はサーバー（409 `capacity`）。
- **設問・コメント欄**：`MaxPicks=0`（演奏登録は受付なし）でも、観覧のみを受け付けられる状態（Custom・未登録）なら、設問フォームとコメント欄を有効で描く（`#spectator-note`「演奏パートの登録は受け付けていませんが、観覧のみの申込みはできます。」）。演奏者・申込み済み・Custom以外・編集modeでは無効。実装は `enOpen`（演奏登録の受付中）と `enForm`（設問・コメント欄を使える状態）の分割。
- **送信**：演奏登録と同じ送信関数・規則。`{operationId, phaseId, answers, comment?}`（`slotIds` は送らない）。**必須の設問が未入力なら送信前にUIでブロック**（POSTなし）し、`answers` は有効な全設問をキー付きで送る（設問がなければ `{}`）。コメントはtrim後3文字以上のときだけ送る。送信中は入力・ボタンを無効にして二重クリックを防ぐ。結果不明（通信失敗・5xx・形式違いの200）は成功と表示せず、同じ内容（モードを含む署名）なら**同じ operationId で再送**、内容を変えたら新しい operationId。400・401・403・404・409・422・429のように何も記録されなかったと言える応答は次の送信で新しい operationId。
- **成功**：`status==='registered'`・`operationId` 一致・`answersSaved`（整数）・`commentPosted`（真偽）を検証できた200だけを成功とする。結果に「観覧のみで申し込みました」（＋回答保存・コメント投稿）を出し、詳細を再取得する（`selfState` が `spectator` になり、観覧ボタンは出なくなる）。結果は次の選択まで残す。
- **エラー（成功表示しない）**：409 `performer`（すでにパートに参加登録しているため観覧へ変更できない・再読込）／`already`（申込み済み・再読込）／`capacity`／`phaseChanged`（何も申し込まず再読込）／`phaseClosed`／`commentClosed`（コメント欄を空にして再申込み）／`operationId`、400 `answers`・`comment`・その他、401（認証へ戻す）・403・404・422・429・500。
- **状態**：本人×イベントのメモリだけ（演奏登録と同じ `en`）。localStorage／sessionStorage／Cookieへは保存しない。入力中・送信中は `editing()` が真になり定期再取得を止める。
- **未接続のまま（成功を偽らない）**：管理者による演奏枠の解除・観覧申込みの削除（PR③④）／本人の登録の解除／設問回答だけの更新／コメントのみの投稿／管理者による代理登録／通知。`#entry-scope`・`#detail-scope` の未接続の一覧から観覧を外し、観覧のみの申込みは接続済みと明記した。
- **mockとの差**：mockの観覧登録（`attendance.js` の `spectator()`）はlocalStorageへ保存し、回答・コメントは別の流れ。製品はサーバーの規則（`MaxPicks` を問わない・コメント3文字未満は送らない・必須はUIで先にブロック）を使い、mockの模擬保存・ダミー値は使わない。

### 仮判断（PR②）

観覧モードは既存の `#submit-entry` を枠未選択のときに切り替える（別ボタンは設けない）／満員の判定は詳細の `participants.length >= capacity`（本人が未登録のときだけ。サーバーが最終判定）／`MaxPicks=0` で本人が演奏者・観覧者の場合は設問・コメント欄を無効のまま／成功後の結果は次の選択まで残す。

### 検査（PR②）

`scripts/event-entry-browser.cjs`（`SEM_FOCUSED_EVENT_ENTRY=1 node scripts/product-authentication-browser.cjs`。`acceptance-browser-events` の専用step・上限3分）に追記：`MaxPicks=0` でも観覧を有効・設問/コメント欄の描画・必須ブロック（POSTなし）・3文字未満コメントは送らない・二重クリックで1回・本文の形（`slotIds` なし・`answers` は全設問）・結果とDB・成功後の `selfState`・コメント同時投稿・枠選択でのモード切替・満員で無効・演奏者／編集mode／閲覧フェーズでは無効・実サーバーの409（capacity／performer／already／phaseChanged）・注入した 409 commentClosed／phaseClosed／operationId・400・403・404・422・429・500・通信失敗・形式違いの200（成功表示しない）・再送の operationId・localStorage不使用・demoに観覧APIがなく製品APIを呼ばない。`scripts/authentication-source-checks.py` のWP15 UIブロックに観覧UIの境界（送信先は共通のPOST部品1箇所・観覧のモード条件・`MaxPicks` を問わないフォーム・成功の検証・`slotIds` を送らない・未接続一覧から観覧を外す）を追加した。実機・実volume・公開環境は未確認。

## PR③〜④

PR③（管理者解除のサーバーAPI）、PR④（管理者解除のUI）は別PR。未実装。
