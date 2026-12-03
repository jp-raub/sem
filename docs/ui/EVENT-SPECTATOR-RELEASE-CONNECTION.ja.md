# 観覧申込みと管理者による解除（WP16）

台帳の完了条件：通常セッションの本人が観覧を申し込め、人数上限・冪等性をサーバーが保証し、管理者が演奏枠・観覧申込みを理由付きで解除できる。名前・理由・回答本文を応答・監査・ログへ出さない。mockの根拠は `attendance.js`・`entry-refinement.js`・`app.js`・`management.js`（読むだけ。固定mockは変更しない）。

## PR①：観覧申込みのサーバーAPI（本書の現在の範囲）

### 範囲

- **含む**：`POST /api/ui/events/{id}/spectator` 1本。`EventEntryService.SpectateAsync`、入力検査 `EventEntryRules.ParseSpectate`、`EventAuditReader` の表示名「観覧申込み」。
- **含まない（未接続）**：UI（PR②）／管理者による演奏枠の解除・観覧申込みの削除（PR③。管理者の解除は本人の自己解除と別物）／本人の自己解除／演奏→観覧の切替（不可）／管理者の代理登録／通知。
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

## PR②〜④

PR②（観覧申込みのUI）、PR③（管理者解除のサーバーAPI）、PR④（管理者解除のUI）は別PR。未実装。
