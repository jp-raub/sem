# タイムテーブル取込（WP21 PR①：プレビューAPI）

要件F05の取込。**PR①（サーバーのプレビューAPIと合成検査）は ProductUI・固定mock171資産・保存モデル（migration）・`Program.cs` を変更していない。** 反映（保存）はPR②、UI接続はPR③。権限・流量制限・境界の流儀は [タイムテーブル編集](EVENT-TIMETABLE-CONNECTION.ja.md)、取込の元仕様は採用mockの `enhancements.js`（`importRows`／`importForm`）・`domain.js`（`importGuard`）。

## 範囲

- **含む**：貼付けたCSV文字列を解析し、「追加する行／スキップする行／エラー行」と「全体を反映できるか（`applicable`）」を返す。**サーバーに状態を持たず、DBへ1行も書かない**（Auditsも書かない）。
- **含まない**：反映（PR②）、UI（PR③）、**URLからの取込（保留。外向きHTTPは一切入れない）**、`EventImportOperations`（A7。使わない）、ファイルの文字コード判定（クライアント側。PR③）。
- 新migrationなし。既存の `SessionEvents.ImportHistoryKnown`・`HasEverRegistrationPhase` と、既存の読取テーブルだけを使う。
- 新規 `Runtime/EventTimetableImportService.cs`・`EventTimetableImportEndpoints.cs`。サービスは `AddSemEventAdmin()`、エンドポイントは `MapSemEventTimetable()` の中（実認証モードだけ。demoには存在しない）。

## API（実認証モードだけ）

`POST /api/ui/events/{id}/timetable/import/preview`。`JsonPostBoundary`（POST限定・本文**2MiB**・application/json・Origin完全一致・CSRF）、`Cache-Control: no-store`、クエリは400。流量：IP別は既存の `EventCreationEndpoints.Policy`、ユーザー別は `EventAdminOptions.TimetableImportUserPermitLimit`（既定20/分）。権限は担当管理者または全体管理者で、DBを毎回確認する（非担当・不明は区別せず同じ404）。

要求：`{ "csv": "<文字列>" }`（この1項目だけ。余分な項目・型違いは400 `body`）。

処理順：401／403 → 流量（429）→ 権限（404）→ 形式（400 `body`・`size`・`encoding`）→ 当日進行の開始（409 `progressStarted`）→ 取込資格（409 `importNotAllowed`）→ 解析（400 `csv`・`header`・`rows`、行の判定）。

応答200：

```
{ timetableVersion,                       // 編集用読取と同じ版（PR②の expectedVersion に使う）
  rows: [{ line, kind|null, title|null, status: "add"|"skip-existing"|"skip-assignee"|"error", code?,
           add?: { kind:"Song", title, artist, performanceSeconds, prepSeconds|null, parts:[definitionId] }
               | { kind:"Transition", title, durationSeconds } }],
  summary: { add, skip, error },
  applicable }                            // エラー0 かつ 追加1件以上 かつ（既存行＋追加）が300行以下
```

エラー行の `code`：`columns`（列数がヘッダーと違う）・`kind`・`title`・`artist`・`duration`・`prep`・`parts`。`kind`／`title` は有効なときだけ返す。

| 状態 | 内容 |
|---|---|
| 400 | `code`＝`body`（本文の形）・`size`（UTF-8で1MiB超）・`encoding`（NUL・U+FFFD・孤立サロゲート）・`csv`（引用符の不正）・`header`（必須列欠如・列名重複・ヘッダー無し）・`rows`（データ行なし・300行超・21列以上・セル1001字以上） |
| 401／403 | 未認証・失効・SecurityStamp不一致・停止中／限定Cookieだけ |
| 404 | 対象なし・担当外は同じ本文。権限確認は形式検査（400）より先 |
| 409 | `progressStarted`（最優先）／`importNotAllowed`（`reason`＝`phase`｜`history`） |
| 413／415／429／500 | 本文上限超過／Content-Type違い／流量制限／固定文言 |
| 422 | 保存済みの曲と時間枠が対応していない（編集APIと同じ考え方。このAPIでは直さない） |

**入力値・CSVの内容・行の値はエラー文・監査・ログへ出さない**（固定コードと行番号だけ）。`ILogger`・`Console` は使わない。

## CSV仕様（mock準拠）

- 列 `Kind,Title,Artist,Duration,Prep,Parts`。必須は `Kind`・`Title`・`Duration`。列名は大文字小文字を区別し、並びは自由。未知の列は無視する。ヘッダー行は前後を trim する。
- `Kind` は `Song`／`Transition`（大文字小文字を区別）。曲の演奏は `Duration`＝1〜86400秒、進行の所要は0〜86400秒。`Prep` は0〜86400秒で、**空＝`null`（既定を継承）、`0:00`＝0（準備なし）**。時間は `m:ss`／`h:mm:ss`（分・秒は00〜59）。
- 曲名は trim 後1〜200字、アーティストは200字以下（タイムテーブル保存と同じ）。制御文字（セル内改行を含む）・孤立サロゲート・NUL・U+FFFD は不可。先頭の `= + - @` は書き換えない（保存時の表示は必ずescする。**将来CSVを出力する機能では、先頭がこれらの文字のセルを無害化すること**）。
- `Parts` は `|` 区切り。各名前を trim し、そのイベントの**削除されていないパート定義名と完全一致**（大文字小文字を区別）で対応づける。該当なし・同名の定義が複数・同じパートの重複・名前が1つもない・65個以上は行エラー `parts`。空の要素（`Vo||Gt`）は無視する。進行行は `Artist`・`Prep`・`Parts` を使わない。
- 形式：先頭のBOMを除去、CRLF／LF（単独のCRも改行）、引用符（`""` エスケープ、セル内改行）。引用符はセルの先頭だけで、閉じた後は区切りか行末だけ（それ以外は400 `csv`）。空白だけの行は読み飛ばす。**行番号は、そのレコードが始まる物理行**（ヘッダーが1行目）。
- 上限：CSV 1MiB（UTF-8）、データ行300、列20、セル1000字。解析は1回の走査。超えたら400（`size`／`rows`）。
- 行の判定順：`columns` → `kind` → `title` → `artist`（曲のみ）→ `duration` → 担当者列（`skip-assignee`）→ 重複（`skip-existing`）→ `prep` → `parts`。
  - 担当者列：ヘッダーが `Assigned|Assignee|UserId|UserToken|担当者` を含み（大文字小文字不問）、その行に値があれば `skip-assignee`。
  - 重複：曲＝曲名＋アーティスト、進行＝名前（trim後・完全一致）。既存の行、またはCSV内で先に追加された行と同じなら `skip-existing`。エラー行は重複判定に数えない。

## 取込資格（共通関数 `EventImportEligibility.CheckAsync`）

PR②（反映）でも同じ関数を再利用する。次のいずれかなら409 `importNotAllowed`。**どの条件かの詳細は返さない**。`reason` は2種だけ：`history`（永久不可）と `phase`（フェーズを Hidden へ戻せば可）。履歴の判定を先に行い、重なれば `history`。

1. `ImportHistoryKnown == false`（履歴を確認できない）→ history
2. `HasEverRegistrationPhase == true` → history
3. Customフェーズ（**削除済みを含む**）で `ActivateAt <= 現在` かつ（`DeactivateAt` が無いか `ActivateAt` より後）の行がある → history（境界：`ActivateAt` が現在の1ms後なら対象外。時刻を読めないものは安全側＝history）
4. Auditsに、そのイベントのCustomフェーズIDを `EntityId` とする `PhaseActivated` がある → history
5. 次のテーブルにそのイベントの行が1件でもある → history：`SongParts`（`AssignedUserId` が非null）、`EventSpectators`、`RegistrationOperations`、`EventParticipantStates`、`EventQuestionAnswers`（設問経由）、`EventParticipantQrs`、`EventQrReads`、`EventQrOperations`、`EventReceptions`、`EventReceptionStates`、`ReceptionOperations`
6. 現在の有効フェーズ（`EventListReader.Effective`）が判定不能（null）または Hidden 以外 → phase

`progressStarted`（`EventProgressStates` に行がある）は、資格より先に409で返す。

## 仮判断（A1〜A8。PR②・PR③の前に確認する）

- A1 列・書式はmock準拠（上記）。ただしmockの「`Prep` 空＝0:00」は、製品では「空＝`null`（既定継承）」にした（mockの取込後の処理 `inherited` と同じ結果）。
- A2 パートは名前の完全一致。曖昧な対応（同名複数・大文字小文字違い）は行エラーにして推測しない。
- A3 文字上限は既存のタイムテーブル保存と同じ（曲名1〜200・アーティスト0〜200・秒0〜86400・全体300行）。
- A4 UTF-8のみ。文字コードの判定はクライアント側（PR③）。サーバーは受けた文字列を扱い、不正文字は `encoding`。
- A5 要件の「受付」は、カスタムフェーズ（参加受付）と解釈し、安全側に倒して受付関連データが1件でもあれば拒否する（`EventQrOperations` も数えた）。
- A6 取込できるのは有効フェーズが Hidden のときだけ。
- A7 `EventImportOperations` は使わない（プレビューは状態を持たない）。
- A8 サンプルCSVは既存の `/sample-import.csv`（mock資産）へのリンクにする（PR③）。
- 追加の判断：データ行なし（ヘッダーだけ）・300行超・21列以上・セル1001字以上は、行ごとではなく全体を400 `rows` にした。

## 検査と未確認

- 検査：`tests/Sem.EventAdmin.Checks/ImportChecks.cs`（合成データ・一時SQLite・loopback HTTPS・偽の時計。実HTTP経路）。認証・権限・同一404、資格の各条件と境界、書式、スキップ、パート対応、上限、CSRF／Origin／Content-Type／本文上限／429／クエリ、**全テーブルの内容ハッシュでDB不変**、ログ・エラー応答に入力値が出ないこと。静的検査は `scripts/authentication-source-checks.py`（HttpClient・ILogger・Console不使用、実認証モードだけに登録、`Program.cs` に現れない）。
- **未確認**：実機、公開応答（実環境）、人の受入。UIからの接続（PR③）、反映（PR②）。URL取込は保留。
