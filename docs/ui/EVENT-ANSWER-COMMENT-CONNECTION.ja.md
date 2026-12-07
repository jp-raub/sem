# 設問回答だけの更新・コメント投稿・コメント削除（WP17）

台帳の完了条件：参加者が登録・観覧の申込みとは別に設問回答を更新でき、公開集計へ反映される。コメントのみの投稿と管理者によるコメント削除がUIまで接続されている。名前・回答本文・コメント本文を応答・監査・ログへ出さない。mockの根拠は `attendance.js`・`entry-refinement.js`・`domain.js`（読むだけ。固定mockは変更しない）。

## WP17 完了条件の接続状況（PR⑥時点）

| 完了条件 | サーバーAPI | UI | 実ブラウザー検査 |
|---|---|---|---|
| 設問回答だけの更新（参加者・Customフェーズ。枠は変えない） | PR① `POST /api/ui/events/{id}/answers` | PR②（主ボタン `answers` モード） | `event-answer-comment-browser.cjs`（〔1〕〜〔5〕） |
| 公開集計の即時更新（保存成功の直後に詳細を取り直して再描画） | 変更なし（詳細取得のたびに集計を計算） | PR② | 同上（〔2〕） |
| コメントのみの投稿（フェーズ・参加を問わず期限内） | PR③ `POST /api/ui/events/{id}/comments` | PR④（主ボタン `comment` モード・独立モーダル） | 同上（〔6〕） |
| 管理者によるコメント削除（全体管理者・担当管理者） | PR⑤ `POST /api/ui/events/{id}/comment-deletions` | **PR⑥（本書の現在の範囲。各コメントの「削除」ボタンと確認モーダル）** | `event-comment-delete-browser.cjs`（別step） |
| 再送で削除済みコメントを作り直さない | PR③⑤（`CommentOperations` の冪等。投稿の再送は元の200） | 結果不明は同じ operationId で再送（投稿・削除とも） | サーバー検査 `CommentChecks.cs`・`CommentDeleteChecks.cs`／UIの再送は〔6〕・別step |

未接続のまま（`#detail-scope` に明記）：管理者による代理登録・本人のコメントの編集（本人の削除はPR⑦で接続）・削除の理由の入力と記録・通知・当日進行。**確認できないこと**：実機・実volume・公開環境、人の受入（いずれも未実施）。

## PR①：回答だけの更新のサーバーAPI

### 範囲

- **含む**：`POST /api/ui/events/{id}/answers` 1本。`EventEntryService.AnswersOnlyAsync`、入力検査 `EventEntryRules.ParseAnswersOnly`、ユーザー別流量 `AnswersUserPermitLimit`。監査の表示名は既存の「設問への回答」「コメント投稿」を使う。
- **含まない（未接続）**：UI（PR②で接続。下の節）／コメントのみの投稿のUI（PR④で接続。サーバーAPIはPR③で追加）／管理者によるコメント削除（PR⑤でサーバー、PR⑥でUIを接続）／管理者による他人の回答の代理更新／本人のコメントの編集・削除／通知。
- 既存の保存モデルだけを使う（**新migrationなし**。`Sem.Storage` は変更しない）：`EventQuestionAnswers`・`EventComments`・`RegistrationOperations`（`Kind='Answers'`。列挙は既存）・`Audits`。
- 回答・コメントの検査と保存（`CheckAnswersAndCommentAsync`・`SaveAnswerRowsAsync`）は演奏登録・観覧申込みと共通で、重複実装しない。`BEGIN IMMEDIATE` のトランザクション実行も共通の `InTransactionAsync` へ寄せた（登録・観覧の挙動は不変）。回答・コメントを書く経路は引き続き `EventEntryService` だけ。
- 実認証モード（`MapSemEventDetail` 経由）だけで、demoと製品 `Program.cs` には現れない。

### 要求

共通のPOST境界（POST・CSRF・Origin・Content-Type・本文320KiB・厳格JSON）＋IP別 `sem-event-entry`（登録と同じ政策）＋ユーザー別 `AnswersUserPermitLimit`（20回/分）。クエリ文字列は400。応答は全て no-store。権限・対象の確認は入力検査より先（不明・Hidden非管理者は同じ本文の404）。

```json
{"operationId":"<GUID(D)>","phaseId":"<画面が見ていた有効フェーズのID>","answers":{"<設問ID>":"<値>"},"comment":"<任意。trim後3〜2000文字>"}
```

`answers` は必須（`{}` 可）。値の規則（YES/NO・必須設問・50件・2000文字）とコメントの規則は演奏登録・観覧申込みと同じ。**空文字で送った回答は消し、送らなかった設問は現状維持**。必須の設問は「今回送った値、なければ保存済みの回答」が空でないことで判定する。50件×2000文字（日本語）とコメントを同じ要求で送っても約307KBで、本文上限320KiBに収まる（検査で確認）。

応答200（名前・ID・本文は返さない）：

```json
{"operationId":"…","status":"updated","answersSaved":2,"commentPosted":true}
```

### 判定の順序（BEGIN IMMEDIATE の1トランザクション）

1. 本人の再確認。2. イベント・閲覧権限（不明・Hidden非管理者は404）と保存データの判定（422）。3. 冪等：`RegistrationOperations.Id = "ans:" + H(本人|イベント|operationId)`、`Kind='Answers'`、`RequestHash` に種別・フェーズ・回答・コメントを含める。同じ内容の再送は同じ200（何も書かない）、別内容は409 `operationId`。4. フェーズ：現在の有効フェーズと違えば409 `phaseChanged`（`currentPhaseId` を返す）、`Custom` 以外は管理者でも409 `phaseClosed`。**曲数上限 `MaxPicks` は問わない**。5. 回答の検査（400 `answers`）とコメント期限（409 `commentClosed`。管理者は期限なし）。6. **参加者（削除されていない曲・定義の枠を持つ演奏者、または観覧者）でなければ409 `notParticipant`**（人数上限は見ない。管理者も同じ）。7. 回答・コメントを保存。8. 操作記録（`Reason=''`・`ResultJson='[]'`・`PhaseId`＝現在のフェーズ。**値が変わらなくても記録する**）。9. 監査：値が変わった回答があれば `EventAnswersUpdated`、コメントがあれば `CommentCreated`（EntityId＝イベントID。本文・設問ID・名前は書かない）。10. コミット。途中失敗は全体を巻き戻し500（詳細なし）。

**枠（`SongParts`）・観覧（`EventSpectators`）・参加状態の版は変えない**（回答の更新は参加の変更ではない）。公開集計はGETごとにサーバーが計算するため、保存直後の詳細取得に反映される。

### エラー

400 `body`／`operationId`／`phaseId`／`answers`／`comment`、401、403、404、422、429、500。409 は `operationId`／`phaseChanged`／`phaseClosed`／`notParticipant`／`commentClosed`。

### 検査

`tests/Sem.EventEntry.Checks`：`AnswerOnlyChecks.cs`（404統一・各400・上書き／クリア／送らない設問の現状維持・必須判定・冪等＝別内容409・値が変わらなくても操作記録・非参加者／管理者／削除済みの曲・定義の枠だけの人は409 `notParticipant`・Custom以外は管理者も409・`MaxPicks=0` や人数上限超過でも可・コメント期限と管理者の例外・監査・応答・ログに内容なし・強制失敗の全体巻き戻し・422・413・429・保存直後のGETで公開集計が変わる）と `ConcurrencyChecks.cs` の追記（同じ操作番号の同時送信は記録1件・回答更新と管理者の解除の同時実行・同一本人の登録と回答更新の同時実行）。静的検査は `scripts/authentication-source-checks.py`（POST本数・判定順序・`Kind="Answers"`・`MaxPicks`／`SongParts`／`EventSpectators`／参加状態を書かない・Program.csに現れない・回答・コメントを書く経路は `EventEntryService` だけ）。

### 仮判断

回答更新にコメントを同一要求・同一トランザクションで含める、流量は20回/分、`answers` は `{}` 可、「回答の記録はあるが参加していない人」と管理者による他人回答の代理更新は対象外（409 `notParticipant`）、通知は書かない。解除された人の古い回答が公開集計に残る点は現状（mock・現行サーバーと同じ）のまま。


## UI接続（WP17 PR②：設問回答だけの更新）

`src/Sem.Web/ProductUI/event-view.js`（WP15 PR③b・WP16 PR②の `enButtonState`／`enSubmit`／`enFail`／`enForm` の型）。**固定mock（`wwwroot/`）は変更しない**。サーバー（`Sem.Web/Runtime`・`Sem.Storage`）も変更しない。

### 範囲

- **含む**：既存の登録ボタン（`#submit-entry`）の `answers` モード、回答だけの更新の送信（`POST /api/ui/events/{id}/answers`。共通のPOST部品 `overviewSend` 経由で、登録・観覧と同じ送信関数）、成功後の詳細の取り直しと公開集計の即時再描画、409 `notParticipant` の文言、未接続の一覧（`#entry-scope`・`#detail-scope`）から「設問回答だけの更新」を外す。
- **含まない（未接続）**：コメントのみの投稿のUI（PR④で接続。下の節）／管理者によるコメント削除（PR⑤でサーバー、PR⑥でUIを接続）／管理者による代理登録／本人のコメントの編集・削除／通知。

### モード条件

mockの `entry-refinement.js` の `state()`（`answers`＝Customで参加済みかつ設問あり）に合わせる。優先順は「編集mode（無効）→枠を選んだ（`parts`）→未参加（`spectator`）→参加者（`answers`）」。

| 条件 | 主ボタン |
|---|---|
| 編集mode | 「編集を保存してから参加登録」（無効・`parts`） |
| 枠を選んだ | `parts`（従来。観覧者なら「（観覧から変更）」） |
| 枠なし・Custom・本人が未参加 | `spectator`（WP16） |
| 枠なし・Custom・本人が演奏者または観覧者・使用中の設問が1件以上 | **`answers`「設問回答を更新」**（コメント3文字以上で「設問回答を更新・コメント投稿」）。`MaxPicks` を問わない |
| 上記以外（Custom以外・使用中の設問なし） | `parts`（無効） |

`enForm`（設問・コメント欄を描く条件）は、従来の「`MaxPicks!==0` または未参加」に「参加者で設問あり」を加えた。`MaxPicks=0` でも設問・コメント欄は有効、枠の選択は無効のまま。使用停止にした設問は `entryQuestions` に含まれないので数えない。

### 送信

- 本文：`{operationId, phaseId, answers, comment?}`。`answers` は使用中の**全設問**をキー付きで送り、空欄は空文字（サーバーで回答を消す）。`slotIds` は送らない。`comment` はtrim後3文字以上のときだけ。
- 必須の設問が未入力なら送信前にブロックし（POSTなし・成功を表示しない）、コメント期限切れ（`canComment` が偽）で3文字以上のコメントがあるときも送らない。二重クリックは `busy` で防ぐ。
- operationId：登録・観覧と同じ規則（`{mode, …本文}` の署名が同じなら同じ operationId、内容を変えたら新しい。確定的な4xxで破棄、結果不明の5xx・通信失敗・形式違いの200では保持して同じ内容を再送）。
- 成功の判定：`status===200`・`operationId` 一致・`status==='updated'`・`answersSaved` が整数・`commentPosted` が真偽値。形式違いの200は成功にせず、「更新されたかどうかを確認できません」を示して再送を促す。
- 成功後：結果「設問回答を更新しました（登録パートと登録数は変更していません）」（コメントも投稿されたら「コメントを投稿しました」を追加）、`overviewSaved()` で詳細を取り直し、`publicAnswers` から公開集計のグラフ（YES/NO）・本文別の行を再描画する（ページ再読込なし）。

### 未送信入力の扱い（仮判断）

mockは、回答更新にコメントが付いているとき `postComment` が欄を空にする（`input.value=''`）。製品UIは同じく**コメントが実際に投稿できたとき（`commentPosted===true`）だけ欄を空にする**（演奏登録・観覧と同じ。3文字未満のコメントや、投稿を伴わない回答更新・失敗では欄を残す）。回答の入力値・コメントは、成功・失敗・詳細の取り直しのどれでも保持する（`enSync` は既存のキーを上書きしない）。

### エラー表示

409：`phaseChanged`（何も更新していない旨・取り直し）／`phaseClosed`（現在は更新できない・取り直し）／`notParticipant`（演奏または観覧に参加していないため更新できない・取り直し。画面は未参加の状態へ戻る）／`commentClosed`（コメント欄を空にして再度更新する案内。回答も保存されていない）／`operationId`。400・403・404・422・429・5xx・通信失敗は登録・観覧と同じ型の文言（「何も更新していません」「更新されたか確認できません」）。

### 検査

- 実ブラウザー：`scripts/event-answer-comment-browser.cjs`（`SEM_FOCUSED_EVENT_ANSWER_COMMENT=1 node scripts/product-authentication-browser.cjs`。CIは `acceptance-browser-focused` の専用step・上限3分）。モード条件（演奏者・観覧者・未参加・枠選択・`MaxPicks=0`・Custom以外・編集mode・設問なし・使用停止のみ）、必須ブロック（POSTなし）、本文の形、DBの値（回答・操作記録 `Kind=Answers`・登録パート不変）、成功直後の公開集計の変化（YES→NO の移動・空欄で未回答へ・公開テキストの行）、未送信コメントの保持と投稿時だけ空にする、実サーバーの409 `phaseChanged`／`notParticipant`／`commentClosed`、注入した409・400・403・404・422・429・500・通信失敗・形式違いの200、結果不明の再送の operationId、localStorageを使わない、名前・メールが通信に出ない、demoに回答APIがない。
- 静的：`scripts/authentication-source-checks.py`（送信先は共通のPOST部品1経路・answersモード条件・`MaxPicks` を問わない・成功の検証・`slotIds` を送らない・未接続の一覧から外す）、`scripts/browser-ci-checks.py`（stepと上限）。
- **確認できないこと**：実機・実volume・公開環境、人の受入。コメントのみの投稿のUIはPR④で接続した（下の節。同じ検査ファイルへ追記）。管理者によるコメント削除（PR⑤・⑥）はPR⑥で接続した（別ファイル `event-comment-delete-browser.cjs`・別step）。

## PR③：コメントのみの投稿のサーバーAPI

### 範囲

- **含む**：`POST /api/ui/events/{id}/comments` 1本。`EventEntryService.CommentOnlyAsync`、入力検査 `EventEntryRules.ParseCommentOnly`、ユーザー別流量 `CommentUserPermitLimit`、本文上限 `EventEntryEndpoints.CommentBodyLimit`（32KiB。共通の `Begin()` へ本文上限を引数で渡す）。監査は既存の `CommentCreated`（表示名「コメント投稿」）。
- **含まない（未接続）**：UI（PR④で接続。下の節）／管理者によるコメント削除のUI（PR⑥。サーバーAPIはPR⑤）／本人のコメントの編集・削除／通知。
- **新migrationなし**。`EventComments`・`CommentOperations`（`Kind='Post'`。CommentIdに外部キーなし＝コメントを後で削除しても記録は残る）・`Audits` だけを書く。`EventComments`・`CommentOperations` を書く経路は `EventEntryService` だけ（静的検査）。コメントの規則（`ParseComment`）・期限（`CommentOpen`）は既存の共通処理を使う。
- 実認証モード（`MapSemEventDetail` 経由）だけで、demoと製品 `Program.cs` には現れない。

### 要求

共通のPOST境界（POST・CSRF・Origin・Content-Type・本文32KiB・厳格JSON）＋IP別 `sem-event-entry`（登録と同じ政策）＋ユーザー別 `CommentUserPermitLimit`（20回/分。キー `event-entry-comment:`）。クエリ文字列は400。応答は全て no-store。権限・対象の確認は入力検査より先（不明・Hidden非管理者は同じ404）。

```json
{"operationId":"<GUID(D)>","comment":"<trim後3〜2000コードポイント>"}
```

項目はこの2つだけ（`phaseId`・`answers` などの余分な項目は400 `body`）。コメントは前後の空白をtrimし、絵文字などはコードポイントで数える。改行・タブは許し、その他の制御文字・孤立サロゲートは拒否する。

応答200（名前・本文・IDは返さない）：

```json
{"operationId":"…","status":"posted"}
```

### 判定の順序（BEGIN IMMEDIATE の1トランザクション）

1. 本人の再確認。2. イベント・閲覧権限（不明・Hidden非管理者は404）と保存データの判定（422）。**フェーズ・参加の有無は問わない**（Viewフェーズでも、演奏者・観覧者・非参加者のどれでも投稿できる）。3. 冪等：`CommentOperations.Id = "cmt:" + H(本人|イベント|operationId)`、`Kind='Post'`、`RequestHash`＝`SHA-256("post\n" + 本文)` の64桁。同じ内容の再送は元の200を返し、**コメントが後で削除されていても・期限を過ぎていても作り直さない**。別内容は409 `operationId`。4. 期限：日本時間の開催日の終わりまで。過ぎれば409 `commentClosed`（全体管理者・担当管理者は期限なし）。5. `EventComments` へ追加。6. `CommentOperations` を記録（`CommentId` 付き）。7. 監査 `CommentCreated`（`EntityId`＝イベントID・本文なし）。8. コミット。途中の失敗は全体を巻き戻して500（詳細なし）。通知・ログは書かない。

枠・観覧・参加状態・回答は変えない。保存直後の詳細取得の `comments` に反映される。

### エラー

400 `body`／`operationId`／`comment`、401、403、404、413（本文32KiB超）、422、429、500。409 は `operationId`／`commentClosed`。

### 検査

`tests/Sem.EventEntry.Checks`：`CommentChecks.cs`（404統一・各400・3文字未満／空白のみ／絵文字のコードポイント数／2000超・期限の日付境界と管理者の例外・Viewフェーズ／非参加者／演奏者／観覧者でも投稿可・冪等＝別内容409・コメントを直接削除してから同じ要求を再送しても作り直さない・監査と操作記録に本文なし・`CommentOperations` の内容・強制失敗（コメント／操作記録／監査）で全体巻戻し・422・413・429・DTOの `comments` への反映）、`ConcurrencyChecks.cs`（同じ操作番号の20並列でコメント1件・別内容の同時送信は先着1件・別々の操作番号は全て保存）。静的検査 `scripts/authentication-source-checks.py`（MapPost 4本・判定順・RequestHashが64桁・`CommentOperations` を書く経路が `EventEntryService` だけ・フェーズ／参加／枠を見ない）。

### 仮判断

流量は20回/分、本文上限は32KiB（2000コードポイントを日本語・`\u` 表記でも収める）、冪等の再送は期限・コメントの現存を見ない（元の成功を返す）、同じ操作番号でも利用者が違えば別の操作、通知は書かない。

## UI接続（WP17 PR④：コメントのみの投稿）

`src/Sem.Web/ProductUI/event-view.js`（PR②の `enButtonState`／`enSubmit`／`enFail` と、独立コメントモーダルの `commentContent`／`bindComment`／`commentSubmit`）と `ProductUI/authentication.js`（`openComment`・モーダルの送信の配線）。**固定mock（`wwwroot/`）・サーバー・`Sem.Storage` は変更しない**。

### 範囲

- **含む**：主ボタンの `comment` モード、独立モーダル「コメントのみ投稿」の「コメントを投稿」、どちらも `POST /api/ui/events/{id}/comments`（共通のPOST部品 `overviewSend` 経由。入口はこの2つだけ）、成功後の詳細の取り直し（コメント一覧の更新）、各エラーの表示、未接続の一覧（`#entry-scope`・`#detail-scope`）の更新。
- **含まない（未接続）**：管理者によるコメント削除（PR⑤サーバー・PR⑥UI。PR⑥で接続した）／管理者による代理登録／本人のコメントの編集・削除／通知。

### 主ボタンの `comment` モード（mockの `state()` に準拠）

mockの優先順は「編集mode（無効）→枠を選んだ（`parts`）→Customで未参加（`spectator`）→Customで参加済み・設問あり（`answers`）→コメント3文字以上（`comment`。受付中だけ有効）→その他（無効）」。製品も同じ順にした。

| 条件 | 主ボタン |
|---|---|
| 編集mode | 「編集を保存してから参加登録」（無効・`parts`） |
| 枠を選んだ | `parts`（コメント3文字以上なら「・コメント投稿」で同時投稿。従来どおり） |
| 枠なし・Custom・未参加 | `spectator`（WP16。観覧のみの申込みが優先） |
| 枠なし・Custom・参加者・設問あり | `answers`（PR②。コメント同時投稿） |
| **枠なし・上記以外・コメント（trim後）3文字以上・`canComment`** | **`comment`「コメントを投稿」**（有効。送信中は無効） |
| 上記以外 | `parts`（無効） |

`comment` モードになるのは、Custom以外（閲覧）のフェーズ、設問のない参加者、`MaxPicks=0` で設問のない参加者、使用停止の設問だけのイベントなど。参加の有無・フェーズは問わない（サーバーも問わない）。

**インラインのコメント欄**は、従来の「フォーム（`enForm`）が有効なときだけ」をやめ、**`canComment`（受付中）かつ編集modeでないとき**だけ有効にした（mockも `disabled` を編集modeでだけ切り替える）。閲覧フェーズでも、設問のないイベントでも、参加していなくても、コメント欄を使える。受付終了（`canComment` が偽）と編集modeでは無効。入力に合わせて主ボタンの文言・状態・`data-entry-mode` を更新する。

### 送信（主ボタン・モーダル共通の規則）

- 本文：`{operationId, comment}` の2項目だけ（`comment` はtrim後3〜2000コードポイント）。`phaseId`・`slotIds`・`answers` は送らない。
- 二重送信防止：主ボタンは `busy`、モーダルは送信中に「コメントを投稿」・キャンセルを無効にして本文を読取専用にし、×・Escape・背景では閉じない（`createBusy()` に含める）。
- operationId：本文（trim後）が同じ間は同じ operationId を保持し、本文を変えたら新しい operationId。確定的な4xxで破棄する。結果不明（通信失敗・5xx・形式違いの200）では保持して同じ内容を再送できる。モーダルは×・Escapeで閉じても下書きと operationId をメモリに残し、キャンセル・認証消失・本人変更・pagehide・成功で両方を破棄する（結果不明のままキャンセルする前に、コメント一覧を確認するよう案内する）。
- 成功の判定：`status===200`・項目が `operationId` と `status` だけ・`operationId` 一致・`status==='posted'`。形式違いの200は成功にせず、「投稿されたかどうかを確認できません」を示して再送を促す。
- 成功後：主ボタンは結果に「コメントを投稿しました」を示してコメント欄を空にする。モーダルは下書きを破棄して閉じ、トースト「コメントを投稿しました」を出す。どちらも `overviewSaved()`（詳細の取り直し）でコメント一覧を更新する。
- 端末ストレージ（localStorage／sessionStorage）・Cookieへ本文を保存しない。名前・メールを通信へ含めない。

### エラー表示（何も投稿していない旨）

409 `commentClosed`（コメントの受付期限を過ぎている。主ボタンは詳細を取り直す。モーダルは「コメントを投稿」を無効にして本文は残す）／409 `operationId`（別の内容で記録済み）／400 `comment`（3文字以上2000文字以内）・その他の400／401（ログインへ戻し、下書きと operationId を消す）／403・404・422・429。5xx・通信失敗・形式違いの200は「確認できません」と再送の案内。

### 仮判断

- インラインのコメント入力欄を `canComment` だけで有効にする（mockの最終形と同じ。フォームに依存しない）。
- 主ボタンの成功は結果表示のみで、トーストはモーダルのときだけ。
- 結果不明のあとに本文を変えて再送すると別の投稿として扱う（利用者が内容を変えた操作のため。重複の可能性は案内文で示す）。
- モーダルの 409 `commentClosed` では、投稿ボタンを無効にして本文を残す（本文を編集すれば再び有効になる。再確認はサーバーの判定）。

### 検査

- 実ブラウザー：`scripts/event-answer-comment-browser.cjs` の〔6〕（`SEM_FOCUSED_EVENT_ANSWER_COMMENT=1`。CIは `acceptance-browser-focused` の同じstep）。`comment` モードの条件（設問なしの演奏者・Viewフェーズ・枠選択との優先・編集mode）、モーダルの有効化条件（空白だけ・trim後2文字・絵文字のコードポイント数）、×／Escape／キャンセルでPOSTなし、送信中は閉じず二重クリックでも1回、本文の形、DBの値（コメント・`CommentOperations`・監査・登録と回答は不変）、一覧への反映、トースト、非参加者・Viewフェーズでも投稿可、注入した409・400・403・404・422・429・500・通信失敗・形式違いの200・401、再送の operationId（本文を変えたら新しい値）、実サーバーの409 `commentClosed`、localStorage不使用、名前・メールが通信に出ない、demoにコメントAPIがない。読取（IP別180回/分）を使い切らないよう、画面を開く前に直近の読取数を見て待つ。
- `scripts/comment-editor-browser.cjs`（main jobの区画）：「POSTなし・未接続」を「×・Escape・キャンセルを含む入力・取消・保持ではPOSTなし、投稿ボタンでだけPOST1回」へ改めた。
- 静的：`scripts/authentication-source-checks.py`（送信先は共通のPOST部品経由の2入口・本文の形・成功の検証・モードの優先順・未接続の一覧から外す）。
- **確認できないこと**：実機・実volume・公開環境、人の受入。管理者によるコメント削除はPR⑥で接続した（下の節）。

## PR⑤：管理者によるコメント削除のサーバーAPI

### 範囲

- **含む**：`POST /api/ui/events/{id}/comment-deletions` 1本。`EventEntryService.DeleteCommentAsync`、入力検査 `EventEntryRules.ParseCommentDelete`、ユーザー別流量 `CommentDeleteUserPermitLimit`、本文上限 `EventEntryEndpoints.CommentDeleteBodyLimit`（4KiB）。監査は新しい `CommentDeleted`（表示名「コメント削除」。`EventAuditReader` に追加。mock `management.js` の表示名と一致）。
- **含まない（未接続）**：UI（PR⑥で接続。下の節）／削除の理由の記録／本人のコメントの編集・削除／通知。
- **新migrationなし**。`EventComments`（物理削除）・`CommentOperations`（`Kind='Delete'`。CommentIdに外部キーなし）・`Audits` だけを書く。`EventComments` を消す経路は `EventEntryService` のこの1本だけ、`CommentOperations` を書く経路は `EventEntryService` だけ（静的検査）。
- 実認証モード（`MapSemEventDetail` 経由）だけで、demoと製品 `Program.cs` には現れない。

### 要求

共通のPOST境界（POST・CSRF・Origin・Content-Type・本文4KiB・厳格JSON）＋IP別 `sem-event-entry`（登録と同じ政策）＋ユーザー別 `CommentDeleteUserPermitLimit`（30回/分。キー `event-entry-comment-delete:`）。クエリ文字列は400。応答は全て no-store。

**権限は全体管理者または担当管理者だけ**（毎回DBで確認）。一般利用者・別イベントの担当管理者・不明なイベントは区別せず同じ404で、入力検査（400）より先に確認する（Hiddenのイベントでも管理者は対象にできる）。

```json
{"operationId":"<GUID(D)>","commentId":"<GUID(D)>"}
```

項目はこの2つだけ（理由などの余分な項目は400 `body`）。`commentId` は大文字小文字を区別せず同じコメントとして扱う。

応答200（名前・本文・IDは返さない）：

```json
{"operationId":"…","status":"deleted"}
```

`status` は `deleted`（今回消した）または `already`（対象が既にない）。

### 判定の順序（BEGIN IMMEDIATE の1トランザクション）

1. 操作者の再確認。2. 管理権限（全体管理者または担当管理者。非担当・不明は404）と保存データの判定（422）。3. 冪等：`CommentOperations.Id = "cmd:" + H(操作者|イベント|operationId)`、`Kind='Delete'`、`RequestHash`＝`SHA-256("delete\n" + commentId)` の64桁。同じ内容の再送は元の200（`deleted`）を返し、別内容の同じ操作番号は409 `operationId`。4. `EventComments` の条件付き物理削除（`Id == commentId && EventId == イベントID`）。行数1なら `deleted`。0（存在しない・他イベントのコメント・削除済み）なら `already` を返し、**何も書かない**（操作記録・監査なし。他イベントのコメントは消えない）。5. `CommentOperations` を記録（`CommentId` 付き。本文は残さない）。6. 監査 `CommentDeleted`（`EntityId`＝イベントID。`Detail`〔N04第5段階〕は固定語彙「コメント1件の削除」だけ。理由は無い。本文・名前・コメントIDなし）。7. コミット。途中の失敗は全体を巻き戻して500（詳細なし）。

フェーズ・コメントの期限による制限はない。通知・ログは書かない。削除後に同じ内容の投稿（PR③）を再送しても、コメントは作り直されない。保存直後の詳細取得の `comments` から消える。

### エラー

400 `body`／`operationId`／`commentId`、401、403、404、413（本文4KiB超）、422、429、500。409 は `operationId`。

### 検査

`tests/Sem.EventEntry.Checks`：`CommentDeleteChecks.cs`（一般利用者・非担当・不明なイベントは同じ404で入力検査より先・各400・`deleted`／`already`（存在しない・削除済み・他イベントのコメントIDは消さない）・冪等＝別内容409・他の操作者の同じ操作番号は別の操作・削除後に投稿を再送してもコメントを作り直さない・フェーズ／期限／Hiddenの制限なし・監査と操作記録に本文・名前・コメントIDなし・強制失敗（コメント削除／操作記録／監査）で全体巻戻し・422・413・429・DTOの `comments` からの消去）、`ConcurrencyChecks.cs`（2人の管理者の同時削除は `deleted` と `already` が1件ずつ・同じ操作番号の20並列は1回だけ書く・別内容の同時送信は先着1件・削除と投稿／投稿の再送の同時実行で矛盾しない）。静的検査 `scripts/authentication-source-checks.py`（MapPost 5本・判定順・管理権限の確認が入力検査より先・コメントを消す経路が1か所・`CommentOperations` を書く経路が `EventEntryService` だけ・監査にコメントIDなし）。

### 仮判断

流量は30回/分、本文上限は4KiB、削除対象なしは200 `already`（記録しない）、冪等の再送は元の成功を返す、同じ操作番号でも操作者が違えば別の操作、削除の理由は記録しない、保存データが判定できないイベントは管理者に422（一般利用者には同じ404）。

## UI接続（WP17 PR⑥：管理者によるコメント削除）

`src/Sem.Web/ProductUI/event-view.js`（コメント一覧の「削除」ボタン、確認モーダル `cdOpen`、送信 `commentDeleteSubmit`、失敗の表示 `cdFail`）と `ProductUI/authentication.js`（モーダルの送信・閉じる・切替の配線）。**固定mock（`wwwroot/`）・サーバー・`Sem.Storage` は変更しない**（サーバーAPIはPR⑤）。mockの根拠は `app.js` の `button.danger[data-delete-comment]`「削除」・確認モーダル「コメントを削除」／「このコメントを削除しますか？」／「削除する」・`admin(e)`（読むだけ）。

### 範囲

- **含む**：詳細の `canManage`（全体管理者または担当管理者）のときだけ、各コメントに `button.danger[data-delete-comment]`「削除」（**編集modeでも出す**。mock準拠）。押すと確認モーダル、「削除する」で `POST /api/ui/events/{id}/comment-deletions`（共通のPOST部品 `overviewSend` 経由。入口はこの1つだけ）を**即時に1回**（下書きにしない）。成功後は結果表示（`deleted`＝トースト「コメントを削除しました」／`already`＝「既に削除されています」）と詳細の取り直し（コメント一覧の更新）。各エラーの表示。詳細DTOの `comments[].id`（GUID）を `valid()` で検査する（形が違えば詳細ごと拒否）。
- **含まない（未接続）**：削除の理由の入力と記録（mockにもない）／本人のコメントの編集・削除／通知／管理者による代理登録。`#detail-scope` にその旨を明記し、未接続の一覧から「管理者によるコメント削除」を外した。
- 権限のない人（一般利用者・別イベントの担当管理者）にはボタンを出さない。直接APIを呼んでも404（PR⑤）で、コメントは消えない。

### 送信の規則

- 本文：`{operationId, commentId}` の2項目だけ。名前・メール・コメント本文は通信・ログへ出さない（確認モーダルにも本文を出さない）。
- 二重送信防止：送信中は「削除する」・キャンセルを無効にし（`aria-busy`）、×・Escape・背景では閉じない（`createBusy()` に含める）。キャンセル・×・EscapeではPOSTしない。
- operationId：コメントIDごとにメモリへ保持する。結果不明（通信失敗・5xx・形式違いの200）では保持し、確認モーダルを開き直しても同じコメントなら同じ operationId で再送する（削除済みか確認でき、作り直しも起きない）。別のコメントは新しい operationId。確定した4xx・成功・401・本人の変更で破棄する。端末ストレージ（localStorage／sessionStorage）・Cookieは使わない。
- 成功の判定：`status===200`・項目が `operationId` と `status` だけ・`operationId` 一致・`status` が `deleted` か `already`。形式違いの200は成功にせず、「削除されたかどうかを確認できません」と再送の案内を示す。
- 成功後：モーダルを閉じてトースト、`overviewSaved()`（詳細の取り直し）で一覧を更新する。

### エラー表示

409 `operationId`（別の内容で記録済み。何も削除していない）／400（入力内容を受け付けられない）／401（ログインへ戻し、operationId を消す）／403・404（権限を失った可能性。「削除する」を無効にして文言を示し、モーダルを閉じたときに詳細を取り直して削除ボタンを消す）／422／429。5xx・通信失敗・形式違いの200は「確認できません」と再送の案内（キャンセルする場合は先にコメント一覧を確認する）。

### 仮判断

- 編集mode中も削除ボタンを出す（mock準拠）。保存処理の送信中（`overviewSave.busy`）だけ無効にする。
- 403／404 の確定した失敗では、その場で画面を取り直さず（取り直すと開いているモーダルの状態が `refresh` の `cancel()` で消える）、モーダルを閉じたときに取り直す。×・Escapeで閉じた場合は取り直さない（次の操作・再読み込みで更新される）。
- 同じコメントの結果不明の再送は、確認モーダルを開き直しても同じ operationId（本文の署名はなく、対象のコメントIDだけが内容）。

### 検査

- 実ブラウザー：`scripts/event-comment-delete-browser.cjs`（`SEM_FOCUSED_EVENT_COMMENT_DELETE=1 node scripts/product-authentication-browser.cjs`。CIは `acceptance-browser-focused` の専用step・上限3分。`event-answer-comment-browser.cjs` は読取の流量制限（IP別180回/分）の待ちで所要が約2分40秒になったため、削除は別ファイル・別stepに分けた。補助関数は同名のものと同じ形）。ボタンの出る条件（全体管理者・担当管理者・編集modeでも／一般・非担当は出ず直接APIも404でコメントは消えない）、確認モーダルの文言、キャンセル・×・EscapeでPOSTなし、送信中は閉じず二重クリックでも1回、本文は `commentId,operationId` だけ、DB（該当コメントだけが消え、他のコメント・他のイベントのコメントは残る。操作記録 Kind=Delete・64桁・`cmd:`、監査 `CommentDeleted` は1件で本文・名前なし）、トーストと一覧の更新、`already`（他の管理者が先に削除。何も記録しない）、注入した 409 operationId／400×2／422／429／403／404／500／通信失敗／形式違いの200×5／401、結果不明の再送の operationId（確認モーダルを開き直しても同じ・別コメントは新しい）、全体管理者の編集modeでの削除、localStorage不使用・名前メール本文が通信に出ない・consoleに出さない・demoにAPIなし。
- 静的：`scripts/authentication-source-checks.py`（送信先は共通のPOST部品経由の1入口・本文の形・成功の検証・`canManage` 条件・`comments[].id` 検査・未接続の一覧から外す）、`scripts/browser-ci-checks.py`（新stepの配置・上限・キー一覧・node呼び出し数）。
- 検査用の固定合成データ：`tests/Sem.Authentication.Fixture/EventDetailFixture.cs` のコメントIDを、GUID形式（`00000000-0000-4000-8000-0000000000c1`）へ変えた（`valid()` の形検査のため。表示・既存の検査に影響なし）。
- **確認できないこと**：実機・実volume・公開環境、人の受入。CI上の所要・不安定さ（ローカル実測のみ）。削除の理由・本人の編集削除・通知は未接続。

## PR⑦：本人のコメントの削除（サーバー＋UI）。編集は未接続

### 判断（編集は接続しない）

- mock `wwwroot/app.js` のコメント欄には、**編集の見た目の位置がない**（コメントごとにあるのは管理者向け `button.danger[data-delete-comment]`「削除」だけ）。固定mock（171資産）は変更しない。
- 保存モデルにも足りないものがある：`EventComments` に更新日時の列がなく、`CommentOperations` の `CK_CommentOperation_Kind` は `('Post','Delete')` だけ。編集の冪等（`Kind='Edit'`）と編集済みの表示には **新migration** が要る（本PRは「migrationは原則なし」）。
- よって**編集は未接続のまま**とし、本PRは**削除側だけ**を接続する。編集は、mockに位置が採用された時点で、新migration（`Kind='Edit'`・`EditedAt`）と差分記録つきの別PRで行う（本文3文字以上の既存規則 `ParseComment` と、`コメント` の期限 `CommentOpen` は流用する想定）。`#detail-scope` に「本人のコメントの編集は未接続」と明記した。
- 本人の削除ボタンは、mockにある既存の要素 `button.danger[data-delete-comment]` と確認モーダルをそのまま使う（新しい見た目は足さない）。

### サーバー：`POST /api/ui/events/{id}/my-comment-deletions`

- `EventEntryService.DeleteOwnCommentAsync`（入力検査は管理者の削除と共通の `EventEntryRules.ParseCommentDelete`。項目は `operationId`・`commentId` だけ）、ユーザー別流量 `OwnCommentDeleteUserPermitLimit`（30回/分。キー `event-entry-my-comment-delete:`）、本文上限 `CommentDeleteBodyLimit`（4KiB）。IP別は `sem-event-entry`。クエリ文字列は400、応答は全て no-store。
- **権限**は演奏登録・コメント投稿と同じ閲覧権限（不明なイベント・Hiddenを見られない利用者は同じ本文の404。入力検査より先）。消せるのは**本人のコメントだけ**。管理者の削除（PR⑤）とはAPIも冪等キーも別。
- 判定の順序（BEGIN IMMEDIATE の1トランザクション）：操作者・閲覧権限の再確認 → 保存データ（422）→ 冪等（`CommentOperations.Id = "cmo:" + H(操作者|イベント|operationId)`、`Kind='Delete'`、`RequestHash`＝`SHA-256("ownDelete\n" + commentId)` の64桁。同内容の再送は元の200、別内容の同じ操作番号は409 `operationId`）→ `EventComments` の条件付き物理削除（`Id == commentId && EventId == イベントID && UserId == 本人`）→ 操作記録 → 監査 → コミット。途中の失敗は全体を巻き戻して500（詳細なし）。
- 応答200は `{"operationId":"…","status":"deleted"|"already"}` の2項目だけ。**0行**（存在しない・削除済み・他イベント・**他人のコメント**）は `already` を返し、**何も書かない**（操作記録・監査なし）。他人のコメントは消えず、存在の有無も応答で区別しない。
- フェーズ・コメントの期限による制限はない（自分の投稿はいつでも取り下げられる）。通知は書かない。削除後に投稿（PR③）を同じ内容で再送しても作り直さない。
- 監査は新しい種類 `CommentOwnDeleted`（`EntityId`＝イベントID。表示名「コメント削除（本人）」を `EventAuditReader` に追加）。`Detail` は共有の `AuditDetailText.Summary` で組み立てた固定語彙「本人によるコメント1件の削除」だけ（本文・名前・コメントIDなし）。管理者の削除 `CommentDeleted` とは種類を分け、監査ログで本人削除と管理者削除を区別できる。
- 詳細DTOの `comments[].isOwn`（boolean。本人のコメントだけ true。利用者IDは出さない）を足した。UIは厳格に検査し、真偽値でなければ詳細ごと拒否する。

### UI

- `event-view.js`：`v.canManage||c.isOwn` のときだけ各コメントに「削除」ボタンを出す。管理者（`canManage`）は従来どおり `comment-deletions`、そうでない本人は `my-comment-deletions` へ、同じ確認モーダル・同じ送信規則（即時1回・二重送信防止・結果不明は同じ operationId で再送・成功は `deleted`／`already` を厳格に検証・403／404 は閉じた後に取り直す）で送る。送信先は共通のPOST部品 `overviewSend` の1入口で、`m.path` で選ぶ。
- 管理者が自分のコメントを消すときも管理者APIを使う（監査は `CommentDeleted`）。本人APIは `canManage` でない利用者だけが使う。

### 検査

- C#：`tests/Sem.EventEntry.Checks/OwnCommentDeleteChecks.cs`（未認証401・限定Cookie403・不明／Hiddenの404が入力検査より先・各400・`deleted`／`already`〔他人・存在しない・削除済み・他イベント〕・応答に本文／名前／IDなし・操作記録 `cmo:`・監査 `CommentOwnDeleted` と Detail・冪等〔別内容は409・他の操作者は別操作〕・削除後の投稿再送で作り直さない・フェーズ／期限／Hiddenの制限・強制失敗3種で全体巻戻し・422・413・同じ操作番号の10並列で1回だけ・本人と管理者の同時削除・429・`isOwn`）。
- 静的：`scripts/authentication-source-checks.py`（MapPost 6本・本人削除の判定順・条件付き削除に `UserId == me`・監査にコメントIDなし・UIの出し分けと送信先）。旧アサーション（Audits の組立に `Text` を含めない・`InTransactionAsync` の呼出し数・`CommentOperations.Add` の数・`#detail-scope` の文言）は新しい挙動に合わせて更新した。
- 実ブラウザー：`scripts/event-comment-delete-browser.cjs` の 7-1（一般・非担当は自分のコメントにだけボタン）と 7-3b（本人削除のUI・本文・DB・監査・直接APIで他人のコメントは `already`）。**このローカル環境ではブラウザー検査を実行できない**ため、`acceptance-browser-focused` の同じstep（`SEM_FOCUSED_EVENT_COMMENT_DELETE`）で確認する（CIで未確認）。
- **確認できないこと**：実機・実volume・公開環境、人の受入、CI上のブラウザー検査（いずれも未実施）。編集・削除の理由・通知は未接続。

### 仮判断

- 他人のコメント・存在しない・削除済みは区別せず200 `already`（存在の有無を漏らさず、再送を安全にする）。404や403にはしない。
- 編集は接続しない（上の理由）。管理者による他人のコメントの編集も作らない。
- 本人の削除は期限・フェーズの制限なし（管理者の削除と同じ）。Hiddenのイベントでは閲覧権限がない本人は404。
- 流量は30回/分、本文上限は4KiB（管理者の削除と同じ）。
