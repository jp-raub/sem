# 設問回答だけの更新・コメント投稿・コメント削除（WP17）

台帳の完了条件：参加者が登録・観覧の申込みとは別に設問回答を更新でき、公開集計へ反映される。コメントの投稿・管理者による削除は後続のPRで接続する。名前・回答本文・コメント本文を応答・監査・ログへ出さない。mockの根拠は `attendance.js`・`entry-refinement.js`・`domain.js`（読むだけ。固定mockは変更しない）。

## PR①：回答だけの更新のサーバーAPI（本書の現在の範囲）

### 範囲

- **含む**：`POST /api/ui/events/{id}/answers` 1本。`EventEntryService.AnswersOnlyAsync`、入力検査 `EventEntryRules.ParseAnswersOnly`、ユーザー別流量 `AnswersUserPermitLimit`。監査の表示名は既存の「設問への回答」「コメント投稿」を使う。
- **含まない（未接続）**：UI（PR②）／コメントのみの投稿（PR③・④）／管理者によるコメント削除（PR⑤・⑥）／管理者による他人の回答の代理更新／本人のコメントの編集・削除／通知。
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
