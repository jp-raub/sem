# 演奏登録（WP15 PR①：サーバーAPI／PR②：回答・コメントの同時保存）

台帳の完了条件：通常セッションの本人が、空き枠を複数選んで一括で演奏登録でき、先着・曲数上限・兼務・人数上限・冪等性をサーバーが保証し、名前・メールを応答・監査へ出さない。**PR①はサーバーAPIと合成検査まで**、**PR②（本書の「回答・コメントの同時保存」節）は同じ要求で回答とコメントを同じトランザクションで保存する**。UI接続はPR③。

## 範囲

- **含む**：本人による演奏登録（`SongParts` の空き枠の確保）1本のAPI。登録に成功した本人の観覧の解除（観覧→演奏の切替）。詳細の読取DTOへの `phaseId`・`selfState` の追加。監査ログの表示名2件。
- **含まない（未接続）**：回答だけ・コメントだけの更新（回答だけの更新のサーバーAPIはWP17 PR①で追加した（[接続書](EVENT-ANSWER-COMMENT-CONNECTION.ja.md)）。そのUIはWP17 PR②で接続した（[UI接続](EVENT-ANSWER-COMMENT-CONNECTION.ja.md#ui接続wp17-pr②設問回答だけの更新)）。コメントのみの投稿のサーバーAPIはPR③で追加し、そのUIはWP17 PR④で接続した（[UI接続](EVENT-ANSWER-COMMENT-CONNECTION.ja.md#ui接続wp17-pr④コメントのみの投稿)））／観覧の解除（観覧の申込みはWP16 PR②で接続）／**管理者による代理登録・解除（WP16）**／**本人の変更API（作らない）**／**本人の自己解除（この段階では作らず、後続で接続した。管理者がイベントごとに許可したときだけ使える。既定は許可しない。[本人による登録の取り消し](EVENT-SELF-RELEASE-CONNECTION.ja.md)）**／通知（登録メールはWP25 PR⑩で追加した。枠を確保できた登録だけ本人へ1通積む。[接続書](BUSINESS-MAIL-CONNECTION.ja.md)）／UI（PR③）。
- 既存の保存モデルだけを使う（**新migration・新規一意制約・索引なし**）：`SongParts`・`EventSpectators`・`EventParticipantStates`・`RegistrationOperations`・`Audits`。`Sem.Storage` は変更しない。
- 新規 `Runtime/EventEntryService.cs`・`EventEntryEndpoints.cs`。サービスは `AddSemEventEntry()`（`AddSemEventReads` から登録）、エンドポイントは `MapSemEventEntry()`（`MapSemEventDetail` から登録）。**実認証モードだけ**で、demoと製品 `Program.cs` には現れない。

## API

`POST /api/ui/events/{id}/registration`。共通のPOST境界（`JsonPostBoundary`：POST・CSRF・Origin・Content-Type・本文320KiB（PR①は16KiB）・厳格JSON）＋IP別 `sem-event-entry` ＋ユーザー別 `RegisterUserPermitLimit`。クエリ文字列は400。応答は全て no-store。

```json
{"operationId":"<GUID(D)>","phaseId":"<画面が見ていた有効フェーズのID>","slotIds":["<SongParts.Id>"]}
```

キーは厳密に照合し、余分・重複・欠落・型違いは400 `body`（任意の `answers`・`comment` は後述のPR②）。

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
- **本人の変更APIは作らない**。管理者の解除はWP16。**本人の自己解除は、この段階では作らず、後続で接続した**（[本人による登録の取り消し](EVENT-SELF-RELEASE-CONNECTION.ja.md)。`POST /api/ui/events/{id}/my-releases`。UIは「自分の登録」欄。管理者がイベントごとに許可したときだけで、既定は許可しない＝「登録後のキャンセルは運営へご相談ください」）。

## 冪等とAudits

- `RegistrationOperations.Id = "reg:" + H(本人|イベントID|operationId)`（H＝SHA-256の先頭32桁hex）、`RequestHash = H(phaseId＋ソート済みslotIds)`、`Kind='Register'`、`ActorId＝SubjectId＝本人`、`Reason=''`、`ResultJson＝[{slotId,status}]` だけ。
- 同じ要求の再送は、保存済みの行別結果を返す（`ownPhaseSongs` は現在値＝元の操作のフェーズでの本人の曲数。有効フェーズが変わっても再送は成立する）。同じ操作番号で別内容は409 `operationId`。操作番号は本人・イベントごとに独立。
- **全件拒否（409）と成功0件は記録しない**（再送しても同じ判定を再度行うだけで、何も書かない）。
- Audits：成功した枠ごとに `Action="SongPartRegistered"`・`EntityId=<曲ID>`・`Id="reg:…#n"`、観覧からの切替なら `SpectatorConverted`（`EntityId=<イベントID>`）を同じコミットで1行。**内容・名前・パート名・メールは書かない**。監査ログ閲覧（WP14 PR③）の表示名は「演奏登録」「観覧から演奏へ変更」。

## 読取DTO（`GET /api/ui/events/{id}`）

既存項目は変更せず、末尾へ `phaseId`（実効フェーズのID）と `selfState`（`none`／`performer`／`spectator`）を追加した。UI（PR③）が登録要求の `phaseId` と本人の状態を取得するため。

### 登録者向けの設問読取（WP15 PR③a）

通常の登録者が設問を読む手段がサーバーに無かった（`publicAnswers` は公開設問だけ、`questions/editor` は管理者専用）ため、同じ読取DTOの末尾へ `entryQuestions`（有効な設問の `id`・`text`・`type`・`required`。`sortOrder` 順）と `ownAnswers`（本人の保存済み回答だけ。設問ID→値。未回答は含めない）を追加した。「有効な設問」の判定（イベント一致・削除なし・使用停止なし）は登録APIの回答検査と同じ `EventEntryQuestions.Active` を使う。他人の回答・氏名・メールは返さない。PR③bの製品UIは、これで設問を描き、保存済みの回答を初期値にして `answers` を送る。

## mock（`domain.js` の `register()`）との差

固定mockは曲数上限を**枠別の部分成功**として扱うが、要件（曲数超過は全件拒否）を優先し、サーバーは `pickLimit` の409で全件拒否する。PR③のUIは、選択時に超過を警告して送信を防ぎ、サーバーの409を最終判定として表示する。mockの模擬確保（localStorage）・ダミーの競合表示は使わない。

## 仮判断（未決・暫定）

流量制限（ユーザー別20/分・IP別120/分）／本文上限16KiB／1要求あたり100枠／`requestedSongs` は「保存済みでない新しい曲の数」／`unavailable` は存在しない・他イベント・削除済みを区別しない／人数上限は演奏者＋観覧者のユニーク人数（本人が既にどちらかなら判定しない）／再送の集計値は元の操作のフェーズでの現在値。

## 検査

`tests/Sem.EventEntry.Checks`（実HTTP経路・合成DB・偽の時計。`main-integration` の前半job `integration-checks` に載る）。`EntryChecks.cs`（権限・入力・フェーズ・曲数・兼務・部分成功・人数・冪等・監査・タイムテーブル編集との整合・DTO・強制失敗の巻き戻し・422）、`ConcurrencyChecks.cs`（`Task.WhenAll` による同じ枠の同時登録20回・重なる一括登録・同一本人の並行要求・同じ操作番号の同時送信・最終の人数枠・観覧→演奏の切替）、`EntryLimitChecks.cs`（流量・本文上限）。`scripts/authentication-source-checks.py` に配置境界（登録APIが製品 `Program.cs` に現れない・BEGIN IMMEDIATE・`AssignedUserId == null` の条件付き更新と行数確認・`SongParts.AssignedUserId` を書く経路が登録サービスだけ・Auditsへ内容を書かない・ログを出さない）を追加した。


## 回答・コメントの同時保存（WP15 PR②）

同じ `POST /api/ui/events/{id}/registration` の要求へ、任意項目 `answers`・`comment` を足した。**登録が1件以上成功したときだけ、同じ BEGIN IMMEDIATE のトランザクションで保存する**。全件拒否（409）・成功0件（taken／already／unavailable だけ）・入力不正・途中失敗では回答もコメントも書かない。**新migration・新規一意制約なし**（既存の `EventQuestionAnswers`・`EventComments` を使う）。

```json
{"operationId":"…","phaseId":"…","slotIds":["…"],"answers":{"<設問ID>":"YES","<設問ID>":"自由記述"},"comment":"コメント本文"}
```

- **後方互換**：`answers`・`comment` が無い要求は従来どおり（応答の項目も増えない）。どちらかを送った要求にだけ、応答へ `answersSaved`（要求した回答の件数）・`commentPosted`（コメントを保存したか。成功0件のときは0・false）を足す。回答・コメントの本文は応答に含めない。
- **`answers`**：設問IDをキーにしたオブジェクト（最大50件・IDは1〜128字）。値は文字列で、trim後2000文字以内。改行・タブは許し、その他の制御文字・孤立サロゲートは拒否する。空文字は「未回答」（既存の回答は `NULL` へクリア。回答の行が無ければ作らない）。キーの重複・型違い・null・配列は400 `answers`。
- **`comment`**：文字列。trim後 **3〜2000コードポイント**（モデルの CHECK `length(trim(Body))>=3` と独立コメント入力の規則）。足りない・超過・空白だけ・不正文字は400 `comment`。
- 設問の検査（書込み前・DB照合。違反は全体を400 `answers`）：削除・使用停止の設問、他イベントの設問、存在しないIDは拒否（**未知の設問IDは400**）／YES/NO形式は `""`・`YES`・`NO` だけ／**必須の設問は「今回の回答、無ければ保存済みの自分の回答」が空でないこと**（保存済みなら送り直さなくてよい）。送らなかった設問の回答は変えない。
- コメントの期限：詳細の `canComment` と同じ規則（日本時間の開催日の終わりまで。全体・担当管理者は例外）。過ぎていれば**全体を拒否して**409 `commentClosed`（コメントを外して送り直す）。期限内外とも、コメントなしの要求は影響を受けない。
- 順序：…フェーズ照合の後・保存データ判定（422）の前に、回答・コメントの検査（400／409 `commentClosed`）を行う。冪等の照合（同じ操作の再送）は、その前に行うので、再送は期限後でも元の結果を返す。
- **冪等**：`RequestHash` に回答（設問ID順）とコメントの内容も含める（trim後の値）。同じ内容の再送は元の結果（保存の再実行なし）、**別内容は409 `operationId`**。回答・コメントが無い要求のハッシュは PR① と同じ式なので、PR①で記録した操作の再送は成立する。回答なしで登録済みの操作番号に回答を足した要求は別内容（409）。
- **監査**：`Audits` に、値が変わった回答があれば `EventAnswersUpdated`（`EntityId`＝イベントID・1行）、コメントを保存すれば `CommentCreated`（`EntityId`＝イベントID・1行）を、登録の監査と同じコミットで書く。**回答・コメントの本文、設問ID、氏名は書かない**（件数でもなく種類だけ）。監査ログ閲覧の表示名は「設問への回答」「コメント投稿」。ログは出さない。
- コメントの削除後の再送で復活しないこと：元の操作の記録（`RegistrationOperations`）が残るので再送は保存を再実行しない。`CommentOperations`（将来の独立コメント投稿API用）は書かない。
- 本文上限：回答（最大50件×2000文字、日本語で約300KB）を受けるため **16KiB → 320KiB** へ上げた（他の項目の構造検査は変わらない。上限超過は413）。

### mock（`domain.js` の `register()`）との差

- mockは「必須の回答がなければ登録しない」「回答は有効な全設問を空も含めて上書き」「コメントが3文字未満なら**黙って無視**して登録だけ成功」「曲数上限は枠別の部分成功」。サーバーは、回答は送った設問だけを更新し（必須は保存済みでも満たす）、**コメントが3文字未満なら400**（黙って捨てない）、未知・停止中の設問IDは400。PR③のUIは3文字未満のコメントを送らない。
- mockの「設問回答だけを更新」（カスタムフェーズ中の回答のみの更新）と、コメントだけの投稿は**本APIの範囲外**（成功0件の要求は何も書かない）。
- mockの `EventAnswersUpdated`／`CommentCreated` の監査はコメント本文・設問IDを含むが、サーバーは種類だけを書く。

### 仮判断（PR②）

回答・コメントを省いた要求では必須設問の検査をしない（PR①の挙動の維持。PR③のUIは必ず `answers` を送る）／コメントの上限2000コードポイント（mockに上限なし）／期限後のコメントは全体拒否（409 `commentClosed`。コメントだけ捨てて成功にはしない）／成功0件では回答・コメントを書かず、応答で保存なしを示す／回答の件数は要求の件数（値が変わらなくても数える）／本文上限320KiB。

### 検査（PR②）

`tests/Sem.EventEntry.Checks/AnswerChecks.cs`：後方互換（応答の項目も不変）・保存内容（trim・改行・NULLクリア・更新時刻）・監査に本文を出さない・冪等（再送・別内容409・回答を足した要求は409・PR①形式の再送）・全件拒否／成功0件で書かない（曲数超過・兼務・フェーズ・受付なし・人数上限）・入力不正（未知／停止／削除／他イベントの設問ID・YES/NO・必須・上限・制御文字・孤立サロゲート・重複・51件・型違い・3文字未満／2000超のコメント・絵文字のコードポイント数）・コメント期限（日本時間の日付の境界・管理者の例外）・途中失敗の全体巻き戻し（回答／コメント／監査それぞれの強制失敗）・最大の要求が本文上限に収まること・同時実行（同じ操作の並行送信・同じ操作の別内容・同じ枠を回答つきで取り合う）。`scripts/authentication-source-checks.py` のWP15ブロックに、回答・コメントの書込み経路が登録サービスだけであること・RequestHashに内容を含めること・保存が同じ保存の中であることを追加した。

## UI接続（WP15 PR③b）

> **2026-12-30 の変更（後続の指示）**：右側の「YOUR ENTRY」の申込み欄はなくし、表の下の「演奏パート参加を申し込み」「観覧のみ参加を申し込み」のボタンと、設問に答えるモーダルに集約した（QTT8＝A、#655）。パート参加はボタンを押した時点から5分間、その枠を押さえる（QTT1、#663）。以下は、接続した当時（WP15 PR③b）の記述で、画面の操作は上の変更が新しい。

イベント詳細（`ProductUI/event-view.js`）の「YOUR ENTRY」を、上のAPIへ接続した（実認証モードだけ。demoは従来のmock動作のまま製品APIを呼ばない）。固定mockの画面・DOM・文言は変えず、製品側の描画だけを差し替えた。

- **操作**：受付中（現在の有効フェーズがCustomで `MaxPicks` が0でない）に、空き枠の「＋ 選択」（`.cell.empty[data-slot]`、選択中は `.selected`・`aria-pressed`）を押して候補（`.chip`・×で解除）に入れ、設問・コメントを入力して「選択したパートに参加登録」（`#submit-entry`）を押す。観覧からの切替は「（観覧から変更）」と表示する。受付なし・編集modeでは枠もボタンも無効。
- **設問**：詳細の `entryQuestions` から mockの `#questionnaire`（YES/NOは選択、自由記述はtextarea、必須・任意の表示）を描き、保存済みの回答（`ownAnswers`）を初期表示にする。**必須が未入力なら送信前にUIでブロック**し（POSTなし）、`answers` には有効な全設問をキー付きで送る（設問がなければ `{}`）。
- **コメント**：登録欄にインラインの `#comment-input`（mockの入力欄）を置く。trim後3文字以上のときだけ `comment` を送り、3文字未満は送らない（mockと同様に無視）。コメントのモーダル（独立コメント・保存は未接続）は変更していない。
- **送信**：`operationId`（GUID）・`phaseId`（詳細の `phaseId`）・`slotIds`・`answers`・`comment`。送信中は入力・選択・ボタンを無効にして二重クリックを防ぐ。結果不明（通信失敗・5xx・形式違いの200）は成功と表示せず、同じ内容なら**同じ operationId で再送**し、内容を変えたら新しい operationId。400・401・403・404・409・422・429のように何も記録されなかったと言える応答は次の送信で新しい operationId。
- **応答の反映**：`results[].status` を行別に表示する（`registered`＝登録完了／`taken`＝競合のため除外（他の人が先に登録）／`already`／`unavailable`。mockの `.result`・`処理結果`）。`answersSaved`・`commentPosted`・`spectatorConverted` は結果の行に出す。成功後は詳細を再取得して曲数・枠を更新し、結果の表示は残す（次の選択で消す）。
- **エラー（成功表示しない）**：409 `phaseChanged`（何も登録しない・再読込・旧フェーズの選択を解除）／`phaseClosed`／`pickLimit`（上限・登録済み・今回の新しい曲数）／`compatibility`（該当曲名）／`capacity`／`commentClosed`／`operationId`、400 `answers`・`comment`・その他、403・404・422・429・500。曲数の確実な超過（`ownPhaseSongs`＋本人の枠がない新しい曲数 > `maxPicks`）は選択時に警告して送信を防ぐ。兼務違反・他の判定の最終判断はサーバーの409。
- **状態**：本人×イベントごとにメモリだけ（選択・回答・コメント・結果・operationId）。localStorage／sessionStorage／Cookieへは保存しない。認証消失・本人変更・pagehide・別イベントへの移動で捨てる。**送信中と、入力欄の操作から30秒未満（または文字の変換中）は `editing()` が真になり、7.5秒の定期再取得を止める**（再取得で入力が消えない。30秒操作がなければフォーカス中でも取得し、カーソル位置を戻す。WP18で変更）。フェーズ変更・他の人の登録で選択が無効になれば外し、確認用のモーダルで理由を示す（WP18。[自動再取得](EVENT-REFRESH-CONNECTION.ja.md)）。
- **未接続のまま（成功を偽らない）**：管理者による代理登録（本人による登録の取り消しは後続で接続した。[本人による登録の取り消し](EVENT-SELF-RELEASE-CONNECTION.ja.md)）／管理者による代理登録・管理者による解除（コメントのみの投稿はWP17 PR④で接続した。管理者によるコメント削除はWP17 PR⑥で接続した。[UI接続](EVENT-ANSWER-COMMENT-CONNECTION.ja.md#ui接続wp17-pr⑥管理者によるコメント削除)）。登録欄の案内（`#entry-scope`）と詳細の案内文（`#detail-scope`）に明記する。**設問回答だけの更新はWP17 PR②で接続した**（[UI接続](EVENT-ANSWER-COMMENT-CONNECTION.ja.md#ui接続wp17-pr②設問回答だけの更新)）。**観覧のみの申込みはWP16 PR②で接続した**（[UI接続](EVENT-SPECTATOR-RELEASE-CONNECTION.ja.md#ui接続wp16-pr②観覧のみの申込み)。枠を選んでいないときの同じボタン）。
- **mockとの差**：曲数超過は枠別の部分成功ではなく全件拒否（サーバーの規則）。mockの模擬確保・競合の再現オプション・localStorageは使わない。3文字未満のコメントはmockと同じく送らない（サーバーは400）。

### 仮判断（PR③b）

コメント入力欄は登録欄に新設（mockの `#comment-input`）／結果は次の選択まで残す／5xx・通信失敗後の再送は同じ内容のときだけ同じ operationId／選択時の曲数警告は「本人の枠がない新しい曲」だけを数え、別フェーズの枠を持つ曲は数えない（サーバーが最終判定）／入力欄にフォーカスがある間は定期再取得を止める。

### 検査（PR③b）

`scripts/event-entry-browser.cjs`（`SEM_FOCUSED_EVENT_ENTRY=1 node scripts/product-authentication-browser.cjs`。実製品ホスト・合成DB・仮想認証器。`acceptance-browser-events` の専用step・上限3分）：骨格・設問・保存済み回答・必須ブロック・3文字未満のコメント・二重クリック・行別結果・曲数/残枠の反映・先着負け・pickLimit／compatibility／capacity／phaseChanged（実サーバーの409）・commentClosed／phaseClosed／operationId／400／403／404／422／429／500／通信失敗／形式違いの200（注入）・再送のoperationId・受付なし・編集mode・フォーカス中の再取得抑止・localStorage不使用・demoで製品APIを呼ばない・読取429なし。`scripts/authentication-source-checks.py` にUIの境界（登録API1本だけ・端末保存なし・二重送信防止・成功表示の条件・editing拡張）を追加した。実機・実volume・公開環境は未確認。
