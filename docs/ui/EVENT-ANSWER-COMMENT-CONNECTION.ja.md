# 設問回答だけの更新・コメント投稿・コメント削除（WP17）

台帳の完了条件：参加者が登録・観覧の申込みとは別に設問回答を更新でき、公開集計へ反映される。コメントの投稿・管理者による削除のサーバーAPIはPR③・PR⑤で追加し、UIは後続のPRで接続する。名前・回答本文・コメント本文を応答・監査・ログへ出さない。mockの根拠は `attendance.js`・`entry-refinement.js`・`domain.js`（読むだけ。固定mockは変更しない）。

## PR①：回答だけの更新のサーバーAPI

### 範囲

- **含む**：`POST /api/ui/events/{id}/answers` 1本。`EventEntryService.AnswersOnlyAsync`、入力検査 `EventEntryRules.ParseAnswersOnly`、ユーザー別流量 `AnswersUserPermitLimit`。監査の表示名は既存の「設問への回答」「コメント投稿」を使う。
- **含まない（未接続）**：UI（PR②）／コメントのみの投稿のUI（PR④。サーバーAPIはPR③で追加）／管理者によるコメント削除（PR⑤・⑥）／管理者による他人の回答の代理更新／本人のコメントの編集・削除／通知。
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

## PR③：コメントのみの投稿のサーバーAPI

### 範囲

- **含む**：`POST /api/ui/events/{id}/comments` 1本。`EventEntryService.CommentOnlyAsync`、入力検査 `EventEntryRules.ParseCommentOnly`、ユーザー別流量 `CommentUserPermitLimit`、本文上限 `EventEntryEndpoints.CommentBodyLimit`（32KiB。共通の `Begin()` へ本文上限を引数で渡す）。監査は既存の `CommentCreated`（表示名「コメント投稿」）。
- **含まない（未接続）**：UI（PR④。`openComment` は未接続のまま）／管理者によるコメント削除のUI（PR⑥。サーバーAPIはPR⑤）／本人のコメントの編集・削除／通知。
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

## PR⑤：管理者によるコメント削除のサーバーAPI（本書の現在の範囲）

### 範囲

- **含む**：`POST /api/ui/events/{id}/comment-deletions` 1本。`EventEntryService.DeleteCommentAsync`、入力検査 `EventEntryRules.ParseCommentDelete`、ユーザー別流量 `CommentDeleteUserPermitLimit`、本文上限 `EventEntryEndpoints.CommentDeleteBodyLimit`（4KiB）。監査は新しい `CommentDeleted`（表示名「コメント削除」。`EventAuditReader` に追加。mock `management.js` の表示名と一致）。
- **含まない（未接続）**：UI（PR⑥。各コメントの削除ボタン・確認モーダルは未接続のまま）／削除の理由の記録／本人のコメントの編集・削除／通知。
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

1. 操作者の再確認。2. 管理権限（全体管理者または担当管理者。非担当・不明は404）と保存データの判定（422）。3. 冪等：`CommentOperations.Id = "cmd:" + H(操作者|イベント|operationId)`、`Kind='Delete'`、`RequestHash`＝`SHA-256("delete\n" + commentId)` の64桁。同じ内容の再送は元の200（`deleted`）を返し、別内容の同じ操作番号は409 `operationId`。4. `EventComments` の条件付き物理削除（`Id == commentId && EventId == イベントID`）。行数1なら `deleted`。0（存在しない・他イベントのコメント・削除済み）なら `already` を返し、**何も書かない**（操作記録・監査なし。他イベントのコメントは消えない）。5. `CommentOperations` を記録（`CommentId` 付き。本文は残さない）。6. 監査 `CommentDeleted`（`EntityId`＝イベントID。本文・名前・コメントIDなし）。7. コミット。途中の失敗は全体を巻き戻して500（詳細なし）。

フェーズ・コメントの期限による制限はない。通知・ログは書かない。削除後に同じ内容の投稿（PR③）を再送しても、コメントは作り直されない。保存直後の詳細取得の `comments` から消える。

### エラー

400 `body`／`operationId`／`commentId`、401、403、404、413（本文4KiB超）、422、429、500。409 は `operationId`。

### 検査

`tests/Sem.EventEntry.Checks`：`CommentDeleteChecks.cs`（一般利用者・非担当・不明なイベントは同じ404で入力検査より先・各400・`deleted`／`already`（存在しない・削除済み・他イベントのコメントIDは消さない）・冪等＝別内容409・他の操作者の同じ操作番号は別の操作・削除後に投稿を再送してもコメントを作り直さない・フェーズ／期限／Hiddenの制限なし・監査と操作記録に本文・名前・コメントIDなし・強制失敗（コメント削除／操作記録／監査）で全体巻戻し・422・413・429・DTOの `comments` からの消去）、`ConcurrencyChecks.cs`（2人の管理者の同時削除は `deleted` と `already` が1件ずつ・同じ操作番号の20並列は1回だけ書く・別内容の同時送信は先着1件・削除と投稿／投稿の再送の同時実行で矛盾しない）。静的検査 `scripts/authentication-source-checks.py`（MapPost 5本・判定順・管理権限の確認が入力検査より先・コメントを消す経路が1か所・`CommentOperations` を書く経路が `EventEntryService` だけ・監査にコメントIDなし）。

### 仮判断

流量は30回/分、本文上限は4KiB、削除対象なしは200 `already`（記録しない）、冪等の再送は元の成功を返す、同じ操作番号でも操作者が違えば別の操作、削除の理由は記録しない、保存データが判定できないイベントは管理者に422（一般利用者には同じ404）。
