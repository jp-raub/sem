# 担当管理者によるタイムテーブル編集（WP12 PR①：サーバーAPI）

要件F05・D02・D03。台帳の完了条件：開始基準の連鎖計算、準備null継承と0の区別、秒保持、最終保存での原子的確定と版競合。**PR①（サーバーAPIと合成検査）は ProductUI・固定mock171資産・保存モデル（migration）を変更していない。採用mockのタイムテーブル編集UIへの接続はPR③で、末尾の「UI接続（WP12 PR③）」に記す（APIの挙動は変えていない）。** 権限・Audits・冪等・版・流量制限の流儀は [フェーズ管理](EVENT-PHASE-CONNECTION.ja.md)・[概要保存](EVENT-OVERVIEW-SAVE-CONNECTION.ja.md)、既存の詳細読取とタイムテーブル表示は [イベント詳細](EVENT-DETAIL-CONNECTION.ja.md) と同じ。

## 範囲

- **含む**：(a) 曲行の追加・編集（曲名・アーティスト・演奏時間・準備時間〔null＝既定を使う〕・行ごとのアイコン）、(b) 曲ごとのパートON/OFF、(c) 進行行（名前・所要時間）の追加・編集、(d) 行の削除（論理削除）、(e) 並べ替え、(f) 基本設定（終了予定 `PlannedEndAt`・既定の準備時間 `DefaultPrepSeconds`・時刻表示 `ClockFormat`・所要時間表示 `DurationFormat`・分への繰り上げ `RoundStarts`・既定の曲アイコン `SongIcon`）。
- **開場行は `OpensAt` から作る読取専用の先頭行で、保存しない**（編集は概要WP09）。編集用読取の `rows` には含めず、計算済みの `timetable` の先頭にだけ `kind: "Opening"`・`id: "opening"` で現れる。
- **含まない**：インポート（WP21。CSVの取込は別PR③で「↓ インポート」を接続した。仕様は [タイムテーブル取込](EVENT-IMPORT-CONNECTION.ja.md#pr③ui接続csv)。URL取込は保留）、登録／解除（WP15・WP16。登録者がいる曲の理由付き削除は [下記](#登録者がいる曲の理由付き削除) で接続済み）、実績・見積・短縮（WP20）、設問（WP13）、担当管理者（WP14）。概要・フェーズ・配色・担当管理者・ヘッダー画像・参加者・登録・`SessionEvent.RowVersion`・`ProgressMarks` は書かない。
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
| 409 | `code`＝`timetableVersion`（`currentVersion` を返す）・`registered-part`・`registered-song`・`assignmentChanged`・`operationId` |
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
- **登録者がいる曲の削除は、理由つきの解除（`releases`）が付いていなければ409（`registered-song`）で拒否**。理由つきの削除は [下記](#登録者がいる曲の理由付き削除)。

## 冪等とAudits

- `Audits.Id = "evt:" + H(actor|eventId|operationId) + ":" + H(要求の正規形)`（Hは32桁hex。複数行は接尾辞 `#n`）。**ID長は69字（複数行でも `#` と数字が付くだけで、最長でも約73字）**。接頭辞 `evt:` はフェーズ（`evp:`）など既存と衝突しない。
- 同じ操作者・イベント・operationIdで正規形が同じ再送は、何も書かずに現在の状態を200で返す。正規形が違えば409（`operationId`）。
- Action：`TimetableSettingsUpdated`（`EntityId`＝イベントID）／`TimePartAdded`／`TimePartEdited`／`TimePartMoved`／`TimePartDeleted`／`SongPartsChanged`（`EntityId`＝行ID）。**操作の事実（既存の行の粒度は変えない）に加え、先頭の1行だけに `Detail`（N04）として件数と種別の要約を書く**（例「曲 追加2・編集1・削除1；並べ替え；基本設定変更」「進行 追加1」「パートON/OFF変更1曲」。曲・進行の別ごとの追加・編集・削除件数、並べ替え、パートON/OFF、基本設定の変更だけ。インポートを含む保存は先頭に「取込N件」を加える（N04第5段階）。**曲名・進行名・アーティスト・時間・内部IDは書かない**。全体1000字以内。変更なしの保存・冪等再送では監査行もDetailも増えない。インポートを含む保存は後続のためDetailを書かない）。タイムテーブル保存・設問保存・管理者による登録解除／観覧申込み削除はDetail記録済み。未記録の操作（インポート・コメント削除・プリセット・プロフィール設問・イベント作成等）は後続（N04全体は未完成）。変更が無い保存は監査を書かない。通知（N04）は担当管理者機能のWP14で扱う。
- `TimePartMoved` は、並べ替え後も元の相対順序を保つ最長の列に入らない行だけに付ける（削除・新規・玉突きは数えない）。

## 仮判断（未決・暫定）

1. **登録者がいる曲の削除は、理由（`releases`）が無ければ409で拒否する**。mockは理由を入力すれば削除できる。理由付きの削除は解除（WP16 PR③）の書込みを共有して後から接続した（[下記](#登録者がいる曲の理由付き削除)）。
2. **基本設定（終了予定・既定の準備時間・表示形式・繰り上げ・既定アイコン）をWP12に含める**。要件上はタイムテーブルの編集に属し、概要（WP09）には入れていないため。
3. **WP20で当初計画を保護する（WP20 PR⑤で実装済み）**。進行状態（`EventProgressStates`）の行が存在する（記録・見積・承認が始まった）後は、このAPIの保存を行数・内容・版によらず409 `progressStarted` で拒否する（`BEGIN IMMEDIATE` 内・冪等の再送の照合より後・版の照合より先。開始前に成功した保存の再送は元の結果を返す）。概要保存は開始日時・開場日時を変える保存だけを同様に拒否する。詳細は [当日進行の接続 PR⑤](EVENT-PROGRESS-CONNECTION.ja.md#pr⑤当初計画の保護)。UIは未対応のため、現行の409表示では結果不明の案内になる（提案文言は同文書）。
4. **数値の上限（秒0〜86400・行300・文字200・本文256KB）は暫定値**。既存の列制約（200字）以外は運用で見直す。
5. **開場行は保存しない**。`OpensAt` から導出する読取専用の先頭行とし、`TimeParts` に `Opening` は作らない。
6. **`SongParts` のOFFは物理削除でAuditsに記録する**。`DeletedAt` を足すにはmigrationが必要で、WP12では保存モデルを変えないため。
7. **終了予定と開始の保存順の例外規則はUI PR③で扱う**。API側は「保存時点の `ScheduledDate` 以降」だけを要求する。開始を終了予定の後へ動かす操作（概要保存は終了予定以下を要求）は、UI側で保存順を決める。
8. 保存済みの重複枠・削除済み定義の枠・曲の削除後に残る未登録枠は、読取側が既に許容しているため、このAPIでは直さない・統合しない。

## 検査

`tests/Sem.EventAdmin.Checks/TimetableChecks.cs`（`dotnet run --project tests/Sem.EventAdmin.Checks -c Release`。CIは既存の `Sem.EventAdmin.Checks` 行に載る）。実HTTP経路・合成DB・偽の時計で、認証／権限（401・403・失効・停止中・同じ404）、連鎖計算（繰り上げON/OFF・秒・日付跨ぎ・開場行・overrunが保存を止めない・詳細読取との一致）、準備nullの継承と0の区別、秒保持、既存枠の保護、版（登録で動かない・競合409・同時保存）、冪等、原子性（トリガー注入）、検証400、論理削除・ID非再利用、境界（CSRF・Origin・クエリ・本文上限・Content-Type・method・流量制限）、ログ・応答・Auditsに入力値が出ないことを確認する。`scripts/authentication-source-checks.py` に静的検査（実認証モードだけで登録・`TimetableCalculator` の再利用・`RowVersion` を更新しない・`SongParts` の削除が `AssignedUserId` 条件付き・Auditsへ内容を書かない）を加えた。ブラウザー検査・UI接続はPR③（末尾）で行った。

## UI接続（WP12 PR③）

採用mockの最終DOM（`domain.js`・`enhancements.js`・`event-features.js`・`settings-refinement.js`・`interaction-refinement.js` の編集時のタイムテーブル区画：「＋ 曲パート」「＋ 進行パート」「↓ インポート」「基本設定」・行の `⠿`＋タイトルのクリック編集・↑↓・曲パート追加／編集モーダル・進行パート追加／編集モーダル・タイムテーブル基本設定モーダル）の形を製品側（`ProductUI/event-view.js`、モーダルの配線は `authentication.js`）で描画する。固定mock171資産・PR①のAPI・保存モデルは変更していない。新しいJSファイルは作っていない。担当管理者または全体管理者の編集modeにだけ出る（概要・フェーズの編集と同じ条件。非担当・一般利用者・権限の外れた管理者には編集入口も区画も出ない）。

- **接続する操作**（mockにあるものだけ）：(a) 曲行の追加・編集（曲名・アーティスト・曲長・曲別の準備時間・行ごとのアイコン）、(b) 曲ごとのパートON/OFF、(c) 進行行（名前・所要時間）の追加・編集、(d) 行の削除（編集モーダル内の「この項目を削除」）、(e) 並べ替え（`⠿` のドラッグと↑↓）、(f) 基本設定モーダル（終了予定時刻・既定の曲準備時間・時刻の表示・所要時間の表示・分への繰り上げ・曲パートの既定アイコン）。**開場行は読取専用の先頭行**で、概要の開場日時（下書きがあればその値）から作る。保存せず、編集・並べ替えの入口もない。
- **インポート（WP21 PR③）**：「↓ インポート」は、編集modeでフェーズが保存済み・下書きともに非表示のときだけ有効（それ以外は無効で理由を title に出す）。CSVの取込モーダルと保存の `import.keys` は [タイムテーブル取込](EVENT-IMPORT-CONNECTION.ja.md#pr③ui接続csv)。**URL（Google Spreadsheet）取込は保留で、UIに出さない**。
- **未接続のまま**：URL取込（PR④で接続。既定は無効）、登録／解除の編集区画内の操作（登録は閲覧表示の登録欄へWP15、管理者の解除は編集modeの登録済み枠へWP16 PR④で接続済み。登録者がいる曲の理由付き削除も接続済み。この編集区画の空き枠ボタンは現在も無効）、実績・見積・短縮（WP20。mockの「事前計画の短縮可否・最短時間」は出さない）。空き枠のボタンは登録が未接続のため無効にする。
- **表示**：編集modeに入ると `GET /api/ui/events/{id}/timetable/editor`（PR①の編集用取得）の値で区画を描画する（取得中・失敗は区画の先頭に表示し、読取表示のまま残す。再読み込みで復帰できる）。登録者のID・名前は返らないので、登録済みの枠は「登録済み」とだけ表示する（名前は出さない）。登録済みのパートはOFFにできず（チェックは無効＋🔒）、登録者がいる曲は削除ボタンを無効にして理由を表示する。名前・曲名・アーティスト・パート名はすべて文字として表示し、HTMLとして実行しない。localStorage・sessionStorageは使わない。
- **下書き**：操作はすべてメモリ上の下書き（保存しない）。下書きは「削除しない既存行全件＋新規（`key`）の完全な一覧」・削除する既存行のID・基本設定で持ち、保存本文（PR①のAPI）へそのまま変換する。曲別の準備時間は**空欄＝既定を使う（`prepSeconds: null`）、`0:00`＝準備なし（0）**で、欄の placeholder に既定の準備時間を表示する（mockの最終DOMと同じ。mockの「既定の準備時間を使用」チェックは非表示の補助なので出さない）。曲長・準備・所要時間は `m:ss`／`h:mm:ss`（秒を保持）。終了予定時刻はmockどおり時刻（`HH:mm:ss`）の入力で、開始より早い時刻は翌日として日時へ変換する（触れていなければ保存済みの日時のまま送る）。モーダルの検査は項目別の固定文言（曲名1〜200字・アーティスト200字・曲長1秒〜24時間・準備／所要0秒〜24時間・パート1つ以上・合計300行まで）で、入力値をエコーしない。モーダルを閉じても反映済みの下書きは残り、編集barのキャンセル・画面移動・再読込・失効では破棄する。
- **連鎖計算の表示**：下書きの表示用に `TimetableCalculator.Calculate` の小さなJS移植版（`timetableCalc`。表示専用・ミリ秒精度）で連鎖計算する（起点＝イベントの開始日時〔概要の下書きがあればその値〕。曲は準備開始→演奏開始→終了、進行は開始→終了。繰り上げONは曲の準備開始と演奏開始だけ次の分へ。準備nullは既定の準備時間を継承、0は準備なし。秒・日付跨ぎを保持）。**保存済みの状態（下書きなし）と保存後は、サーバー計算済みの行（`timetable`）をそのまま表示する**（サーバーの計算が最終判断）。保存済みの状態でJSの結果とサーバー計算済みの行が一致することは、繰り上げON/OFF・秒あり・開場行・日付跨ぎでブラウザー検査する（`window.SemEventView.timetablePreview` を検査用に公開）。終了予定を超えるとき（overrun）は、区画に警告を表示し、保存時に確認する（`window.confirm`。取り消せば送信せず下書きを保つ。結果不明の確認の再送では聞き直さない）。保存は止めない。
- **保存の順序**：編集barの「変更を保存」で、**概要（変更があれば）→フェーズ（変更があれば）→タイムテーブル（変更があれば）の順に別の要求で送る**（WP13 PR②でイベント設問を接続した後は、この後に設問を常に最後として送る。[設問](EVENT-QUESTION-CONNECTION.ja.md)）。**例外**：開始日時を保存済みの終了予定より後ろへ動かす概要の変更があり、同時に終了予定も動かす（概要の保存が先だと開始日時が終了予定を超えて400になる）ときだけ、**タイムテーブル→概要→フェーズ**の順にする。終了予定が（下書きの）開始日時より前になる組み合わせは、送信せず理由を表示して下書きを保つ。CSRFトークンは1回の保存の中で使い回す。概要の版（`SessionEvent.RowVersion`）・フェーズの版（`phaseVersion`）・タイムテーブルの版（`timetableVersion`）は独立で、互いに409にしない。
- **途中で止まったとき**：どれが保存済みでどれが未保存かを明示する（例：「概要は保存済みです。フェーズは未保存です。タイムテーブルは送信していません（未保存です）。…」）。後続の要求は送らず、下書きは未保存側だけが残る（編集barの未保存表示も未保存側だけになる）。もう一度保存すると未保存側だけを送り、保存済みの側は再送しない。成功を装わない。
- **409**：`timetableVersion` の不一致・`registered-part`・`registered-song`・`assignmentChanged` は、下書きを保ったまま知らせ、自動では上書きしない。区画に「最新のタイムテーブルを取得して下書きを重ねる」ボタンを出す（製品側が生成する補助要素。下記）。押すと最新を取得し、旧下書きの変更（設定・編集した既存行・新規・削除・並び順）だけを重ねる（存在しなくなった対象は落とす。登録者がいる定義はOFFにしない）。重ねた後に確認して保存し直す。`operationId` の内容違い409は新しい `operationId` で保存し直すよう案内する。
- **結果不明**（通信失敗・5xx・不正な成功応答）：成功と断定せず、編集barのボタンが「保存結果を確認する」に変わる。**同じ `operationId`・同じ内容（版を含む）で再送して確認する**（自動再送はしない。PR①の冪等により、保存済みなら200で現在の状態を返し二重に保存しない）。下書きを変えたら新しい `operationId`。
- **状態別の表示**：400（項目別の固定文言）・401（再ログイン案内。下書きと私有表示を消す）・403・404（権限がなくなった）・409（上記）・422・429・通信失敗を区別する。二重送信は防ぎ、送信中はタイムテーブル・概要・フェーズの操作とキャンセルを無効にし、送信中に画面を閉じても通信は中断しない。保存成功後は保存応答（PR①は保存後の状態を返す）を採用し、詳細を再取得して反映する。
- **編集中は自動再取得を止める**：編集中（概要・フェーズ・タイムテーブルのいずれかの編集mode）は、7.5秒周期の再取得とウィンドウのフォーカス復帰の再取得を止め、下書きを上書きしない。保存・明示の再読込・画面移動では通常どおり取得する。

### 仮判断（UI接続）

1. **JS移植版は表示専用**。保存の可否・保存後の値・保存済みの表示はサーバーの計算が最終判断で、移植版は下書き中の時刻表示と超過の警告にだけ使う。ミリ秒未満の端数（保存済みの原文が100ナノ秒単位のとき）は移植版で切り捨てるため、保存後の表示（サーバー）と食い違い得る（検査は秒・ミリ秒精度）。
2. **保存順と例外規則**：上記のとおり。概要の保存が400になる組み合わせ（開始を終了予定より後ろへ動かし、終了予定も遅らせる）だけタイムテーブルを先に送る。判定は「概要の開始日時の下書き ＞ 保存済みの終了予定」で、それ以外は概要が先。
3. **片方成功時の表示**：上記。エラー文言は「保存済み」「未保存」「送信していません」を明示し、保存後に詳細を再取得して保存済みの側を反映する。
4. **確認はブラウザー標準の `window.confirm`**（mockと同じ）。取り消しは「保存を中止しました」を表示して下書きを保つ。
5. **製品側が生成する補助要素（最小限）**：(a) 区画の先頭の取得中・失敗の表示（`#timetable-status`）と再読み込みボタン（`#timetable-retry`）、(b) 409時の「最新のタイムテーブルを取得して下書きを重ねる」ボタン（`#timetable-reload`）、(c) 区画の末尾の注記（`#timetable-scope`：変更は最後の保存で確定・未接続の範囲・登録者の保護）、(d) 終了予定超過の警告（`#timetable-overrun`。読取表示の `.notice` と同じ形）、(e) 区画の `id="timetable-section"`。ほかはmockの最終DOMだけを使う。mockの「既定の準備時間を使用」チェックと「事前計画の短縮可否・最短時間」は出さない。空き枠・登録済みの枠のボタンは未接続のため無効（登録済みの枠は名前を出さず「登録済み」）。
6. **終了予定時刻は時刻だけの入力**（mockと同じ）。開始日時の日の同時刻（開始より早ければ翌日）の日時へ変換する。保存済みの終了予定が24時間以上先のときは、触れなければそのまま保つ。開始日時を後ろへ動かして終了予定が開始より前になったときは、基本設定を開いて「下書きに反映」すると、同じ時刻で開始日時の日へ置き直す。
7. **削除は下書き**：mockの確認ダイアログは省き、行を一覧から外す。保存すると論理削除（PR①）になる。登録者がいる曲は、理由モーダル（mockの `reasonModal`）で理由を入力して下書きに載せる（[下記](#登録者がいる曲の理由付き削除)）。
8. **行の並べ替え**：ドラッグ（HTML5 drag and drop。`⠿` を持って行へ落とす）と↑↓。タッチ専用の並べ替えはmockのタイムテーブルにも無いので作らない（↑↓を使う）。
9. **新しい曲の既定のパート**：mockと同じく Vo・Gt・Ba・Dr（名前が無ければ全定義）をONにする。

### 検証経路（UI）

- `scripts/event-timetable-browser.cjs`（`SEM_FOCUSED_EVENT_TIMETABLE=1`。CIは `acceptance-browser-events` の専用step〔個別上限3分〕。ジョブは増やしていない）：担当管理者・全体管理者の編集mode→区画（固定mockの骨格・開場行・インポートの無効）／曲・進行行の追加（準備の空欄と0の違い・秒の入力）・編集・パートON/OFF・行のアイコン・↑↓・ドラッグ・削除は下書き（POST 0・DB不変）／不正入力の項目別エラー（クライアント・サーバー400）とDB不変／基本設定と超過の警告・確認（取り消すと送らない）／保存（二重クリックで1回・`TimeParts` の順序・`Songs` の入力値〔`PrepSeconds` のnull/0〕・論理削除・`SongParts`・`SessionEvent.RowVersion`／概要／フェーズ不変・Auditsに内容なし）／再読込後も保持／キャンセルで破棄／**JS移植版とサーバー計算済みの行の一致**（繰り上げON/OFF・秒あり・開場行・日付跨ぎ）／300行超／登録済みのパートのOFF不可・登録者がいる曲の削除不可（DB側で登録済みの枠を作る。サーバーの409も確認）／別画面で版が進んだ409・下書き保持・最新取得して重ねて再保存／**概要・フェーズ・タイムテーブルの同時保存の順序（二重クリックで各1回）・途中失敗の明示・例外規則・終了予定が開始前になる組み合わせ**／結果不明の再送（同じ `operationId`・二重保存なし）／送信中の無効化／401／403・404・422・429・503・不正な成功応答の区別／非担当・一般利用者に入口なし・APIは同じ404／全体管理者は担当でなくても可／入力値のescape・Web Storage・URL・console・DOM／demoに新APIなし／固定mockとの骨格・採用スタイル一致（390・1440の2幅。マウス退避とアニメーション完了待ちの `settle` を前置）。注入した429はモックなので読取制限の監視から外す（既存の流儀）。保存の流量制限（IP別60/分・利用者別30/分）は、送信数をその範囲に収めて避ける。
- `scripts/authentication-source-checks.py`：UIが製品APIだけを使い、Web Storage・デモ時計・mockの模擬保存を使わず、曲名等をescして表示し、保存順・編集中の再取得停止・新JSファイルなしを静的に確認する。`scripts/browser-ci-checks.py`：専用stepと個別上限の契約。
- 既存の検査の更新：`scripts/event-admin-browser.cjs`（「変更を保存」の案内文が「概要・配色・フェーズ・タイムテーブルを保存」になった）。

### 未確認（UI）

実機・実volume・公開環境での確認、タイムテーブル編集UIの人による受入（実機の狭幅・キーボード・読み上げ・ドラッグ操作）、タッチ操作での並べ替え、登録／解除（WP15・WP16）、インポート（WP21）、実績・見積・短縮（WP20）、担当管理者の割当（WP14）、Auditsへの変更内容の記録のうち、タイムテーブル保存は件数と種別をDetailへ記録済み（インポート等の他の操作は後続のN04）、大量行（300行）での操作性能、ミリ秒未満の端数を持つ日時での表示用計算の一致。

## 登録者がいる曲の理由付き削除

mockの `deleteRow`（登録者がいる曲の削除は `reasonModal` で理由を必須入力）に対応する。**新しいAPI・migrationは作らず**、既存の `POST /api/ui/events/{id}/timetable` へ省略可能な `releases` を足す。

### API

- 本文の末尾に任意の `releases`：`{"<削除する曲の行ID>": {"reason": "<理由>", "slots": {"<枠ID>": "<画面が見ていた登録者のユーザーID>"}}}`。深さは根・`releases`・項目・`slots` の4（共通のPOST境界の上限）。`deleted` に含まれる曲の行（種類が曲）だけに付けられる（それ以外は400 `releases`）。1〜20曲・枠は合計1〜100件。`reason` は解除（[EVENT-RELEASE-CONNECTION](EVENT-RELEASE-CONNECTION.ja.md)）と同じ検査（前後trim後1〜500コードポイント・改行とタブ以外の制御文字と孤立サロゲートは不可。検査部品 `EventReleaseRules` を共有）。キーの余分・欠落・型違いは400（`releases`）。
- **登録者の照合（全件拒否）**：削除する曲の現在の登録者つきの枠が、`slots` の（枠ID, 登録者）と**ちょうど一致**しなければ、409 `assignmentChanged`（何も書かない）。登録者が別人・画面が見ていない登録者が増えた・既に解除されて空・登録者がいない曲に `releases` を付けた、のいずれも拒否。削除済みの定義を指す枠に登録者がいる曲も拒否する（画面に出ない登録者を黙って解除しない）。`releases` が無く登録者がいる曲を削除する要求は従来どおり409 `registered-song`。
- **書込み**（BEGIN IMMEDIATE・保存の1トランザクション。進行状態の保護 `progressStarted`・版の照合・入力検査の後）：当該曲の全パート枠を解除（解除の書込み部 `EventReleaseService.ApplyAsync` を**共有**。`AssignedUserId == 画面の登録者` の条件付き更新・行数確認・`RowVersion+1`・参加状態・`RegistrationOperations`（Kind=`Release`、理由）・解除メール（WP25 PR⑩。解除した本人へ理由つき1通、同じコミット）・Audits `SongPartReleased`）→ 曲と行を論理削除（既存）→ 既存のタイムテーブルの監査。途中失敗は全体を巻き戻す。解除の操作記録の接頭辞は `Prefix(操作者, イベント, "timetable:"+operationId)`（解除APIの操作番号とは名前空間が違う）。
- **冪等**：既存どおり `Audits` の `evt:` キー。正規形へ `releases` を加える（`releases` が無い要求の正規形・保存済みの記録は従来のまま）。同じ操作番号・同じ内容の再送は200で、再解除しない。内容が違えば409 `operationId`。
- **監査**：解除の行は `SongPartReleased`（曲ID）。Detailは「曲の削除に伴う枠の解除：理由＝○○」（解除と同じく理由は制御文字を除き100字まで。氏名・メール・内部ID・パート名は書かない）。タイムテーブルの先頭行のDetailへは「登録解除N枠」の件数だけを加える（理由は入れない）。応答・ログに理由・名前・メールを出さない。
- 応答は従来の保存の応答（最新の状態）。解除の結果は返さない。

### UI

- 編集モードの行モーダルで、登録者がいる曲の「この項目を削除」を有効にする（登録者のIDを最新の詳細〔`rl.v`〕から取れないときは無効。「登録者を確認できない」と表示）。押すと**採用mockの `reasonModal` と同じ文言**（題「登録者のある曲を削除」、「登録済みユーザーへの変更理由を入力してください。」「理由（必須）」）の理由入力へ切り替え、理由の検査は解除UIと共通の `rlReason`。「下書きに反映」は下書きにするだけで、保存はしない。
- 下書き：行を一覧から外し、`deleted` へ加え、`releases`（理由・（枠ID,登録者ID））を下書きに持つ。区画に「曲「○○」の削除（登録解除N枠）／理由／取り消す」を表示する（理由は文字として表示）。「取り消す」で元の位置へ戻す。確定は編集barの「変更を保存」（既存のタイムテーブル保存へ `releases` を載せる）。**別の解除要求は出さない**（保存の連鎖は変わらない）。
- 409 `assignmentChanged`：何も削除・解除していない旨を示し、理由つきの下書きは破棄（登録者を確認し直すため）、詳細を再取得（`overviewSaved`）。「最新のタイムテーブルを取得して下書きを重ねる」で、削除の下書きは「登録枠の集合が下書きと同じ曲」だけ重ね、変わった曲は削除を外す。409 `registered-song` は「理由を付けないと削除できません」。
- 端末ストレージは使わない。理由・登録者を画面・通信（保存要求の本文を除く）・ログへ出さない。

### 仮決定（迷う点は保守的に）

1. 理由は**曲ごと**に1つ（mockの削除は曲ごとのモーダル）。上限は解除APIと同じ理由500字・対象100件、曲20件まで。
2. 理由は解除と同じく監査Detailへ100字まで残す（要件F06「対象と理由を明示し監査する」。解除APIの既存の記録方式）。タイムテーブルの先頭行のDetailは件数だけ。
3. 登録者の集合が画面と違う場合は、不足・過剰・別人を区別せず全件拒否（解除APIと同じ）。削除済みの定義を指す枠に登録者がいる曲は削除できない（保守的に拒否。管理者が先に別途対応する）。
4. 同じ曲へ解除下書き（登録解除UI）と曲の削除の両方がある場合、先にタイムテーブル保存が解除するため、後続の解除は `already`（二重に解除しない）。
5. メールは解除と同じ（登録者が有効・メール確認済みのときだけ積む）。送信は構成次第で、積むことは送信完了を意味しない。

### 検査

`tests/Sem.EventAdmin.Checks/TimetableChecks.cs`（形の400・別人／増えた登録者／登録者なしの全件拒否と不変・`registered-song` の維持・成功時の解除→論理削除・操作記録・解除メール・監査・参加状態・冪等再送と別内容の409・権限404・`progressStarted`）。静的検査は `scripts/authentication-source-checks.py`。ブラウザー検査は `scripts/event-release-browser.cjs` の5b（CIで確認する。ローカルでは未実施）。未確認：実機・実volume・公開環境、人による受入。
