# 演奏登録（WP15 PR①：サーバーAPI）

台帳の完了条件：通常セッションの本人が、空き枠を複数選んで一括で演奏登録でき、先着・曲数上限・兼務・人数上限・冪等性をサーバーが保証し、名前・メールを応答・監査へ出さない。**PR①（本書）はサーバーAPIと合成検査まで**で、UI接続はPR③、PR②は別途（台帳に従う）。

## 範囲

- **含む**：本人による演奏登録（`SongParts` の空き枠の確保）1本のAPI。登録に成功した本人の観覧の解除（観覧→演奏の切替）。詳細の読取DTOへの `phaseId`・`selfState` の追加。監査ログの表示名2件。
- **含まない（未接続）**：回答（イベント設問への回答）／コメント／観覧の登録・解除／**管理者による代理登録・解除（WP16）**／**本人の自己解除・変更API（作らない）**／通知（`BusinessNotifications` は書かない）／UI（PR③）。
- 既存の保存モデルだけを使う（**新migration・新規一意制約・索引なし**）：`SongParts`・`EventSpectators`・`EventParticipantStates`・`RegistrationOperations`・`Audits`。`Sem.Storage` は変更しない。
- 新規 `Runtime/EventEntryService.cs`・`EventEntryEndpoints.cs`。サービスは `AddSemEventEntry()`（`AddSemEventReads` から登録）、エンドポイントは `MapSemEventEntry()`（`MapSemEventDetail` から登録）。**実認証モードだけ**で、demoと製品 `Program.cs` には現れない。

## API

`POST /api/ui/events/{id}/registration`。共通のPOST境界（`JsonPostBoundary`：POST・CSRF・Origin・Content-Type・本文16KiB・厳格JSON）＋IP別 `sem-event-entry` ＋ユーザー別 `RegisterUserPermitLimit`。クエリ文字列は400。応答は全て no-store。

```json
{"operationId":"<GUID(D)>","phaseId":"<画面が見ていた有効フェーズのID>","slotIds":["<SongParts.Id>"]}
```

キーは厳密に照合し、余分・重複・欠落・型違いは400 `body`。

応答200：

```json
{"operationId":"…","results":[{"slotId":"…","status":"registered"}],"registered":1,"ownPhaseSongs":1,"maxPicks":2,"spectatorConverted":false}
```

| status | 意味 |
|---|---|
| `registered` | 本人が確保した（今回の登録） |
| `taken` | 他の人が先に確保していた（先着） |
| `already` | 既に本人の枠 |
| `unavailable` | 存在しない・他イベントの枠・削除済みの曲／定義の枠（**区別しない**） |

`results` は要求の順。`registered` は成功件数、`ownPhaseSongs` はその時点の本人の現在フェーズのユニーク曲数、`maxPicks` は現在フェーズの上限（-1＝無制限）。**名前・メール・利用者IDは返さない**。成功0件でも200で、何も書かない。

### エラー（固定のcodeだけ。入力値・例外本文・SQLは返さずログにも出さない）

| status | code | 内容 |
|---|---|---|
| 400 | `body` | 構造（余分・欠落・重複・非オブジェクト・壊れたJSON） |
| 400 | `operationId`／`phaseId` | GUID（空GUID不可）／空・128字超・制御文字・孤立サロゲート |
| 400 | `slotIds`／`count` | 配列でない・要素が文字列でない・空・128字超・制御文字・孤立サロゲート・重複／0件・101件以上（1〜100件） |
| 401 | － | 未認証・失効・停止中・メール未確認・SecurityStamp不一致 |
| 403 | － | 限定Cookie（登録用・復旧用・初期設定用） |
| 404 | － | 不明なイベント・Hidden（非管理者）。**同じ本文・ヘッダー**。入力検査（400）より先に判定する |
| 409 | `operationId` | 同じ操作番号で別内容 |
| 409 | `phaseChanged` | 画面のフェーズと現在の有効フェーズが違う（`currentPhaseId` 付き） |
| 409 | `phaseClosed` | 現在の有効フェーズがCustomでない、または `MaxPicks=0`（受付なし） |
| 409 | `pickLimit` | 曲数超過（`maxPicks`・`currentSongs`・`requestedSongs` 付き。`requestedSongs`＝保存済みでない新しい曲の数） |
| 409 | `compatibility` | 兼務違反（`songIds` 付き） |
| 409 | `capacity` | 人数上限 |
| 422 | － | 保存データを判定できない（`EventDetailReader.StoredEventValid` と、曲とタイムパートの対応・タイムテーブルの計算可否。詳細の読取と同じ基準） |
| 429 | － | 流量制限（ユーザー別 20/分・IP別 120/分。暫定値） |
| 500 | － | 想定外（詳細なし。全体を巻き戻す） |

**曲数超過・兼務違反・人数上限は全件拒否**（何も書かない）。他者が先に確保した枠・既に本人の枠・存在しない枠は項目別の結果として**部分成功**にする。

## 権限（毎回DB。claimを信用しない）

通常セッション（限定Cookieは403）を毎回DBで再確認（有効・メール確認済み・SecurityStamp・失効。未認証・失効・停止中は401）し、`EventListReader.Effective` の実効フェーズでイベントを閲覧できる利用者だけ（Hiddenは全体管理者・担当管理者だけ）が登録できる。入力検査の前に権限を確認し、書込みでは同じトランザクション内で再確認する。

## 登録の手順（BEGIN IMMEDIATE・1トランザクション）

1. 本人の再確認　2. イベント・閲覧権限（不明・Hidden非管理者は404）、保存データの判定（422）　3. 冪等照合　4. フェーズ照合（`phaseChanged`／`phaseClosed`）　5. 枠の分類（削除されていない曲・定義の枠だけが候補。他者保有＝`taken`、本人＝`already`、他＝`unavailable`）　6. 兼務　7. 人数　8. 曲数　9. 候補0件なら書込みなしで200　10. `SongParts` の条件付き更新　11. 観覧の解除　12. 参加状態　13. 操作記録　14. 監査　15. コミット。途中の失敗は全体をロールバックする。

- **兼務**：同じ曲で持てるのは「1枠」か「声（Sing）1＋楽器（Play）1」まで。本人の既存枠（全フェーズ）と今回の登録できる候補を合わせて曲ごとに判定する。
- **人数上限**（`SessionEvent.Capacity`、null＝無制限、0＝誰も新規に登録できない）：演奏者でも観覧者でもない本人が新たに加わる場合だけ判定する。人数は**演奏者と観覧者のユニーク人数**で数え、観覧→演奏の切替では増えない。
- **曲数上限**：現在有効なフェーズの `MaxPicks`（-1＝無制限）に対し、本人の `PhaseId = 現在フェーズ` の曲の集合＋今回の候補の曲の集合のユニーク数で判定する（兼務は1曲）。フェーズごとに独立。
- **先着**：`UPDATE SongParts SET AssignedUserId=@me, PhaseId=@phase, RowVersion=RowVersion+1 WHERE Id=@id AND EventId=@e AND AssignedUserId IS NULL`（`ExecuteUpdateAsync`）。行数が1でなければ `taken`。BEGIN IMMEDIATE（書込みの直列化）と条件付き更新の二重で、同じ枠は必ず1名にする。
- **観覧の解除**：1枠以上成功したとき、本人の `EventSpectators` の行を削除し `spectatorConverted=true`。
- **参加状態**：`EventParticipantStates` の本人行の `RowVersion` を+1（無ければ版1で作る）。
- **本人の自己解除・変更APIは作らない**。管理者の解除はWP16。

## 冪等とAudits

- `RegistrationOperations.Id = "reg:" + H(本人|イベントID|operationId)`（H＝SHA-256の先頭32桁hex）、`RequestHash = H(phaseId＋ソート済みslotIds)`、`Kind='Register'`、`ActorId＝SubjectId＝本人`、`Reason=''`、`ResultJson＝[{slotId,status}]` だけ。
- 同じ要求の再送は、保存済みの行別結果を返す（`ownPhaseSongs` は現在値＝元の操作のフェーズでの本人の曲数。有効フェーズが変わっても再送は成立する）。同じ操作番号で別内容は409 `operationId`。操作番号は本人・イベントごとに独立。
- **全件拒否（409）と成功0件は記録しない**（再送しても同じ判定を再度行うだけで、何も書かない）。
- Audits：成功した枠ごとに `Action="SongPartRegistered"`・`EntityId=<曲ID>`・`Id="reg:…#n"`、観覧からの切替なら `SpectatorConverted`（`EntityId=<イベントID>`）を同じコミットで1行。**内容・名前・パート名・メールは書かない**。監査ログ閲覧（WP14 PR③）の表示名は「演奏登録」「観覧から演奏へ変更」。

## 読取DTO（`GET /api/ui/events/{id}`）

既存項目は変更せず、末尾へ `phaseId`（実効フェーズのID）と `selfState`（`none`／`performer`／`spectator`）を追加した。UI（PR③）が登録要求の `phaseId` と本人の状態を取得するため。

## mock（`domain.js` の `register()`）との差

固定mockは曲数上限を**枠別の部分成功**として扱うが、要件（曲数超過は全件拒否）を優先し、サーバーは `pickLimit` の409で全件拒否する。PR③のUIは、選択時に超過を警告して送信を防ぎ、サーバーの409を最終判定として表示する。mockの模擬確保（localStorage）・ダミーの競合表示は使わない。

## 仮判断（未決・暫定）

流量制限（ユーザー別20/分・IP別120/分）／本文上限16KiB／1要求あたり100枠／`requestedSongs` は「保存済みでない新しい曲の数」／`unavailable` は存在しない・他イベント・削除済みを区別しない／人数上限は演奏者＋観覧者のユニーク人数（本人が既にどちらかなら判定しない）／再送の集計値は元の操作のフェーズでの現在値。

## 検査

`tests/Sem.EventEntry.Checks`（実HTTP経路・合成DB・偽の時計。`main-integration` の前半job `integration-checks` に載る）。`EntryChecks.cs`（権限・入力・フェーズ・曲数・兼務・部分成功・人数・冪等・監査・タイムテーブル編集との整合・DTO・強制失敗の巻き戻し・422）、`ConcurrencyChecks.cs`（`Task.WhenAll` による同じ枠の同時登録20回・重なる一括登録・同一本人の並行要求・同じ操作番号の同時送信・最終の人数枠・観覧→演奏の切替）、`EntryLimitChecks.cs`（流量・本文上限）。`scripts/authentication-source-checks.py` に配置境界（登録APIが製品 `Program.cs` に現れない・BEGIN IMMEDIATE・`AssignedUserId == null` の条件付き更新と行数確認・`SongParts.AssignedUserId` を書く経路が登録サービスだけ・Auditsへ内容を書かない・ログを出さない）を追加した。
