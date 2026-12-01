# 担当管理者によるタイムテーブル編集（WP12 PR①：サーバーAPI）

要件F05・D02・D03。台帳の完了条件：開始基準の連鎖計算、準備null継承と0の区別、秒保持、最終保存での原子的確定と版競合。**PR①（サーバーAPIと合成検査）は ProductUI・固定mock171資産・保存モデル（migration）を変更していない。採用mockのタイムテーブル編集UIへの接続は後続PR（UI PR②以降）。** 権限・Audits・冪等・版・流量制限の流儀は [フェーズ管理](EVENT-PHASE-CONNECTION.ja.md)・[概要保存](EVENT-OVERVIEW-SAVE-CONNECTION.ja.md)、既存の詳細読取とタイムテーブル表示は [イベント詳細](EVENT-DETAIL-CONNECTION.ja.md) と同じ。

## 範囲

- **含む**：(a) 曲行の追加・編集（曲名・アーティスト・演奏時間・準備時間〔null＝既定を使う〕・行ごとのアイコン）、(b) 曲ごとのパートON/OFF、(c) 進行行（名前・所要時間）の追加・編集、(d) 行の削除（論理削除）、(e) 並べ替え、(f) 基本設定（終了予定 `PlannedEndAt`・既定の準備時間 `DefaultPrepSeconds`・時刻表示 `ClockFormat`・所要時間表示 `DurationFormat`・分への繰り上げ `RoundStarts`・既定の曲アイコン `SongIcon`）。
- **開場行は `OpensAt` から作る読取専用の先頭行で、保存しない**（編集は概要WP09）。編集用読取の `rows` には含めず、計算済みの `timetable` の先頭にだけ `kind: "Opening"`・`id: "opening"` で現れる。
- **含まない**：インポート（WP21）、登録／解除・登録者がいる曲の理由付き削除（WP15・WP16）、実績・見積・短縮（WP20）、設問（WP13）、担当管理者（WP14）。概要・フェーズ・配色・担当管理者・ヘッダー画像・参加者・登録・`SessionEvent.RowVersion`・`ProgressMarks` は書かない。
- 既存の保存モデルだけを使う（新migrationなし。77型・43 migrationのまま）：`SessionEvents`（基本設定の6列）、`TimeParts`（`Kind`・`SongId`・`Name`・`DurationSeconds`・`Icon`・`SortOrder`・`DeletedAt`）、`Songs`（`Title`・`Artist`・`PerformanceSeconds`・`PrepSeconds`・`SortOrder`・`DeletedAt`）、`SongParts`（曲×パート定義の枠）。
- 新規 `Runtime/EventTimetableEditService.cs`・`EventTimetableEditEndpoints.cs`。サービスは `AddSemEventAdmin()`（`EventCreationEndpoints.cs`）、エンドポイントは `MapSemEventOverview()` の中から `MapSemEventTimetable()` で登録する（実認証モードだけ。demoには存在しない）。`Program.cs` は変更しない。

## 連鎖計算（要件F05）

- **既存の `TimetableCalculator.Calculate`（`Core/TimetableCalculator.cs`）をそのまま呼ぶ**（複製しない）。編集用読取は保存済みの状態、保存は反映後の状態（メモリ上）を同じ関数にかけ、詳細読取（`EventDetailReader`）と同じ値になる。
- 起点は `ScheduledDate`。繰り上げONのときだけ、曲の準備開始と演奏開始を次の分へ切り上げる（進行行は繰り上げない）。時刻は秒・ミリ秒・日付跨ぎを失わない。
- **曲の `PrepSeconds` が null のときは計算のたびにその時点の `DefaultPrepSeconds` を継承し、0は「準備なし」**。既定の準備時間を変えると継承している曲だけが追従し、0の曲は動かない。DBへ継承結果を書き込まない。
- **保存するのは入力値だけで、計算結果（開始・終了時刻）は保存しない。**
- 保存時に、反映後の状態を `Calculate` にかけ、`ValidationException`（時刻範囲の超過など）が出れば400（`code: "timetable"`）。**終了予定を超えること（overrun）は保存を止めない**（応答の `overrunSeconds` で返し、警告はUIの役割）。

## API（実認証モードだけ）

### `GET /api/ui/events/{id}/timetable/editor`

読取用の流量制限（`sem-event-read`、固定窓180/分・IP別）、`Cache-Control: no-store`、クエリ・本文は400。

```
{ scheduledDate, opensAt,                                         // 明示UTC（ISO 8601 "O"）
  settings: { plannedEndAt, defaultPrepSeconds, clockFormat, durationFormat, roundStarts, songIcon },
  rows: [                                                         // 削除済み・開場行を除く。SortOrder昇順
    { id, kind: "Song", title, artist, performanceSeconds, prepSeconds /*null可*/, icon /*null＝既定*/,
      parts: [{ id, definitionId, registered: bool }] },          // 削除済みの定義を指す枠は出さない。重複枠は重複のまま出す
    { id, kind: "Transition", title, durationSeconds } ],
  definitions: [{ id, name, category }],                          // ONにできる定義（削除されていないもの）
  timetable: [{ id, kind, title, artist, icon, prepStart, start, end, lengthSeconds, prepSeconds /*継承解決後*/ }],   // サーバー計算済み。開場行を含む
  endsAt, overrunSeconds, timetableVersion }
```

**登録者のID・名前は返さない**（`registered` の真偽だけ）。`id` は `TimeParts` のID（行ID）。

### `POST /api/ui/events/{id}/timetable`

`JsonPostBoundary`（POST限定・本文**256KB**・application/json・Origin完全一致・CSRF）、IP別（60/分）＋ユーザー別（30/分）の流量制限。

```
{ operationId: <UUID>, expectedVersion: <timetableVersion>,
  settings: { plannedEndAt: <明示offset付きISO|null>, defaultPrepSeconds, clockFormat, durationFormat, roundStarts, songIcon },
  rows: [                                                         // 削除しない既存行全件＋新規を、保存後の並びで並べた完全な一覧
    { id | key, kind: "Song", title, artist, performanceSeconds, prepSeconds: <整数|null>, icon: <🎵💿🎤|null>, parts: [<ONにする定義ID>] },
    { id | key, kind: "Transition", title, durationSeconds } ],
  deleted: [<削除する既存行のID>] }
```

- **全件置換**：既存行は `id`、新規は `key`（`[A-Za-z0-9_-]{1,64}`）で指す。新しい行のIDはサーバーが生成し、クライアントは指定できない。漏れ・余分・重複・欠落（`prepSeconds` の省略を含む）・種類の変更・他イベントの行IDは400。
- 並び順＝`rows` の配列順。`TimeParts.SortOrder`（と曲の `SortOrder`）を0から振り直す。曲は `TimePart(Kind=Song, SongId)` と `Song` を1対1で作る。進行行の `Icon` は常にnull（DB制約）。
- 応答200は編集用読取と同じ形（保存後の状態）。

| 状態 | 内容 |
|---|---|
| 401 | 未認証・失効・SecurityStamp不一致・停止中 |
| 403 | 限定Cookie（登録用・復旧用・初期設定用）だけ |
| 404 | **対象なし・担当外は区別せず同じ本文**。権限確認は入力検査（400）より先 |
| 400 | 固定語の `code`（`body`・`operationId`・`expectedVersion`・`settings`・`rows`・`duplicate`・`deleted`・`title`・`artist`・`performance`・`prep`・`duration`・`icon`・`parts`・`timetable`）。入力値は返さない |
| 409 | `code`＝`timetableVersion`（`currentVersion` を返す）・`registered-part`・`registered-song`・`operationId` |
| 413／415／429／500 | 本文上限超過／Content-Type違い／流量制限／固定文言（SQL・値・例外本文を返さない） |
| 422 | 保存済みの状態が計算できない（`TimetableCalculator.Calculate` が失敗、曲と時間枠の不整合、終了予定が開始より前など）。読取側と同じ判定で、このAPIでは直さない |

### 検査と暫定値（400）

| 項目 | 検査（暫定値） |
|---|---|
| `performanceSeconds` | 1〜86400の整数 |
| `prepSeconds`・`durationSeconds`・`defaultPrepSeconds` | 0〜86400の整数。`prepSeconds` は `null` 可（＝既定を継承）。0は準備なし |
| `rows` | 合計300行まで（新規含む） |
| `title`（曲名・進行名） | trim後1〜200字（既存の列制約 `CK_Songs_Title`・`CK_TimeParts_Kind` と同じ上限）。制御文字（改行・タブ含む）・孤立サロゲート不可 |
| `artist` | trim後0〜200字（`CK_Songs_Artist`。空は可）。同上 |
| `icon`・`songIcon` | 🎵💿🎤（既存の `CK_TimeParts_Icon`・`CK_SessionEvents_TimeDisplay`）。曲の `icon` は `null`＝イベントの既定 |
| `clockFormat`・`durationFormat`・`roundStarts` | `seconds`／`minutes`・`units`／`colon`・真偽 |
| `plannedEndAt` | `null`、または明示offset付きISO（`EventListReader.Instant` と同じ形式）で、UTCの2000〜2100年かつ**現在の `ScheduledDate` 以降**（満たさない保存を許すと詳細読取が422になるため） |
| `parts` | 曲ごとに1〜64個の定義ID。重複・不明・他イベント・**削除済みの定義**は400（`parts`） |

保存は、日時が保存済みの原文と同じ時刻なら**原文のまま残し**（秒・ミリ秒・offset表記を失わない）、違うときだけ固定幅のミリ秒UTC（`yyyy-MM-ddTHH:mm:ss.fffZ`）で保存する。

## 権限（毎回DB。claimを信用しない）

BEGIN IMMEDIATE の中で、セッション（`Enabled`・`EmailConfirmed`・`SecurityStamp`・`RevokedAuthSessions`）を再確認し、`IsAdmin` であるか `EventAdmins(EventId, UserId)` に行があることを確認する。通常セッションだけで、限定Cookieは403。他イベントの管理者・一般利用者・権限の外れた管理者・存在しないIDは区別せず同じ404。

## 版：`timetableVersion`

- 新規の内容ハッシュ（SHA-256 hex 64桁）。対象は `SessionEvents` の基本設定6列、削除されていない `TimeParts` と `Songs` の入力値、`SongParts` の（id, songId, definitionId）。
- **割当（`AssignedUserId`・`PhaseId`・`SongPart.RowVersion`）は含めない**。登録のたびに編集が衝突しないようにするため。登録との競合は、保存時の条件付き削除（下記）で検出する。
- **`SessionEvent.RowVersion`（概要の版）は更新しない**。列の更新は `RowVersion` を含めない `ExecuteUpdate` で行い、1行だけ更新されたことを確認する。概要・フェーズ・配色の版は動かさない。

## 保存の手順（BEGIN IMMEDIATE・1トランザクション）

セッション・権限の再確認 → 冪等キーの照合 → 保存済みで計算できなければ422 → 版の照合（409）→ 入力の検査（400。反映後を `Calculate` にかける）→ 登録済みの保護（409）→ 反映（更新ごとに行数確認）→ Audits → コミット。途中失敗は全体をロールバックし、固定文言の500を返す（途中の更新も残らない）。

### 行・曲の反映

- 既存行は更新、新規は追加、削除は**論理削除だけ**（`TimeParts.DeletedAt`・`Songs.DeletedAt`。物理削除しない）。`TimeParts.SongId` の一意索引は削除済みも含むため、**IDは再利用しない**。
- 並び替えの前後でSortOrderの値が変わらない（行の追加・削除・移動がない）保存は、SortOrderを書き直さない。
- 曲を削除しても、その曲の未登録の `SongParts` は残す（`DeletedAt` が無く、読取側は曲の削除済みを除外するため。物理削除は行わない）。

### パートのON/OFF（`SongParts` には `DeletedAt` が無い）

曲ごとの `parts` は「ONにする定義」の一覧。定義ごとに既存の枠（`SongParts`）と突き合わせる。

- ONで既存の枠が無い → その定義で1枠を作る（削除されていない定義に限る）。
- ONのまま既に枠がある → **何も変えない**（過去にできた同種の重複枠も統合しない）。
- OFF → **未登録の枠だけを `AssignedUserId IS NULL` 条件付きで物理削除**し、消せた行数が想定と違えば409（`registered-part`）。登録者がいる枠が1つでもあるパートのOFFは、何も書かず409。
- 削除済みの定義を指す既存の枠は、受け付けず（ONにできる定義へ含めない）そのまま残す。
- 曲には少なくとも1つ、ONの（削除されていない定義の）パートが必要（mockと同じ。0個は400）。
- **登録者がいる曲の削除は409（`registered-song`）で拒否**。

## 冪等とAudits

- `Audits.Id = "evt:" + H(actor|eventId|operationId) + ":" + H(要求の正規形)`（Hは32桁hex。複数行は接尾辞 `#n`）。**ID長は69字（複数行でも `#` と数字が付くだけで、最長でも約73字）**。接頭辞 `evt:` はフェーズ（`evp:`）など既存と衝突しない。
- 同じ操作者・イベント・operationIdで正規形が同じ再送は、何も書かずに現在の状態を200で返す。正規形が違えば409（`operationId`）。
- Action：`TimetableSettingsUpdated`（`EntityId`＝イベントID）／`TimePartAdded`／`TimePartEdited`／`TimePartMoved`／`TimePartDeleted`／`SongPartsChanged`（`EntityId`＝行ID）。**操作の事実だけを書き、曲名・時間・件数などの変更内容は書かない**。変更が無い保存は監査を書かない。通知（N04）は担当管理者機能のWP14で扱う。
- `TimePartMoved` は、並べ替え後も元の相対順序を保つ最長の列に入らない行だけに付ける（削除・新規・玉突きは数えない）。

## 仮判断（未決・暫定）

1. **登録者がいる曲の削除は409で拒否する**。mockは理由を入力すれば削除できるが、解除・監査・通知を伴うため、理由付きの削除は登録／解除を扱うWP15・WP16へ送る。
2. **基本設定（終了予定・既定の準備時間・表示形式・繰り上げ・既定アイコン）をWP12に含める**。要件上はタイムテーブルの編集に属し、概要（WP09）には入れていないため。
3. **WP20（実績・見積・短縮）後の編集の扱いは未決**。実績が入った後の行編集・削除をどこまで許すかは、WP20で決める。
4. **数値の上限（秒0〜86400・行300・文字200・本文256KB）は暫定値**。既存の列制約（200字）以外は運用で見直す。
5. **開場行は保存しない**。`OpensAt` から導出する読取専用の先頭行とし、`TimeParts` に `Opening` は作らない。
6. **`SongParts` のOFFは物理削除でAuditsに記録する**。`DeletedAt` を足すにはmigrationが必要で、WP12では保存モデルを変えないため。
7. **終了予定と開始の保存順の例外規則はUI PR③で扱う**。API側は「保存時点の `ScheduledDate` 以降」だけを要求する。開始を終了予定の後へ動かす操作（概要保存は終了予定以下を要求）は、UI側で保存順を決める。
8. 保存済みの重複枠・削除済み定義の枠・曲の削除後に残る未登録枠は、読取側が既に許容しているため、このAPIでは直さない・統合しない。

## 検査

`tests/Sem.EventAdmin.Checks/TimetableChecks.cs`（`dotnet run --project tests/Sem.EventAdmin.Checks -c Release`。CIは既存の `Sem.EventAdmin.Checks` 行に載る）。実HTTP経路・合成DB・偽の時計で、認証／権限（401・403・失効・停止中・同じ404）、連鎖計算（繰り上げON/OFF・秒・日付跨ぎ・開場行・overrunが保存を止めない・詳細読取との一致）、準備nullの継承と0の区別、秒保持、既存枠の保護、版（登録で動かない・競合409・同時保存）、冪等、原子性（トリガー注入）、検証400、論理削除・ID非再利用、境界（CSRF・Origin・クエリ・本文上限・Content-Type・method・流量制限）、ログ・応答・Auditsに入力値が出ないことを確認する。`scripts/authentication-source-checks.py` に静的検査（実認証モードだけで登録・`TimetableCalculator` の再利用・`RowVersion` を更新しない・`SongParts` の削除が `AssignedUserId` 条件付き・Auditsへ内容を書かない）を加えた。ブラウザー検査・UI接続は本PRの範囲外。
