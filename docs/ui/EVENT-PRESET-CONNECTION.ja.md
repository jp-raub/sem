# イベントプリセット（フェーズ・タイムテーブル・イベント設問）の接続

要望（りょうすけ、2026-12-27）：サービス管理の「イベントプリセット設定」に、フェーズ・演奏パート・タイムテーブル・イベント設問を置く。演奏パートは [PART-PRESET-CONNECTION.ja.md](PART-PRESET-CONNECTION.ja.md) で実装済み。ここでは残る3つを扱う。

**読み方（りょうすけへ確認中）**：管理者がサービス全体の初期値を用意し、**イベントの新規作成時にコピー**する。**作成済みのイベントは変えない**（パートのプリセットと同じ）。

## 範囲

| 区画 | プリセットに持つもの | 入れないもの |
|---|---|---|
| フェーズ | 名前・参加枠（-1＝無制限、0＝登録を受けない、〜999）の並び。最大50件、名前は100字でイベント内の重複は大文字小文字を区別しない | 開始・終了日時（イベントごとに決める）。非表示・閲覧の2つは従来どおり常に作る |
| タイムテーブル | 準備時間（秒）・開始時間の丸め・時刻の表示形式形式・所要時間の表示形式（曲のアイコンは画面に出さず、保存済みの値をそのまま送る） | 終了予定時刻・曲・タイムパート（イベントの内容） |
| イベント設問 | 設問文（200字）・種類（はい／いいえ・自由記述）・必須・集計の公開・本文の公開。最大50件 | 停止（使用しない）の状態。コピーは使用中で作る |

## 保存（migration `AddEventPresetSections`）

表 `EventPresetSections`（主キー `Section`＝`Phase`／`Timetable`／`Question`、`Body`＝検証済みJSON、`RowVersion`）。**区画ごとに1行・区画ごとに版**。行なし＝未設定（版0。フェーズ・設問は0件、タイムテーブルは組込みの既定＝準備600秒・開始時間の丸めあり・秒表示・単位つき所要時間・🎵）。区分は manual（前例どおり）。CHECK：区画名・JSONであること・65536字以下・版は1以上。実DBへの適用は未実施。`EventSnapshotCatalog` ではサイト区分（イベントのロールバックで戻さない）。

## API（実認証モードだけ。demoには存在しない）

| 経路 | 内容 |
|---|---|
| `GET /api/ui/event-presets` | `{phases:{version,items:[{name,maxPicks}]}, timetable:{version,settings:{defaultPrepSeconds,roundStarts,clockFormat,durationFormat,songIcon}}, questions:{version,items:[{text,type,required,public,publicText}]}}`。全体管理者だけ |
| `POST /api/ui/event-presets/{phases｜timetable｜questions}` | `{operationId, version, items｜settings}`。区画の全置換。応答は読取と同じ形 |

- 権限は入力検査より先（401／403）。未ログインは区画名の検査より先に401。トランザクション内で再確認（`BEGIN IMMEDIATE`）。
- 版が違えば409（`presetVersion`、現在の版つき）。同じ `operationId` は、内容が同じなら冪等（現在の状態を返す）、違えば409（`operationId`）。内容が変わらない保存は版も監査も動かさない。
- 入力は厳密（余分・重複・欠落・型違いは400で固定コードだけ。入力値は返さない）。`publicText` は種類が自由記述かつ集計を公開するときだけ（イベント設問と同じCHECK）。
- 監査：`EventPresetUpdated`（EntityId＝`event-preset:phase`など）。要約は件数だけで、名称・設問文は書かない（N04）。

## イベント作成への取り込み（`EventCreationService`）

作成のトランザクション内で現在の3区画を読み、①タイムテーブルの値を `SessionEvents` の同名の列へ、②フェーズを非表示・閲覧の後ろへ `Kind=Custom`・非有効で（並びのまま）、③設問を使用中で `EventQuestions` へ、新しいIDでコピーする。有効なフェーズは非表示のまま。**作成済みのイベント・以後のプリセット変更は互いに波及しない。**

## 画面（`ProductUI/event-preset-view.js`。`#/admin/users`）

「演奏パートのプリセット」区画の後ろに3つの区画（`#admin-event-phase-presets`・`#admin-event-timetable-presets`・`#admin-event-question-presets`）。区画ごとに「✎ 編集」→下書き→保存／キャンセル。結果が分からないとき（通信失敗）は同じ操作番号で再送して確認する。409は「最新を読み込む」。編集中は自動再取得を止める。メニューの第3階層に「フェーズ」「タイムテーブル」「イベント設問」を追加。

## 検査

- `tests/Sem.EventAdmin.Checks/EventPresetChecks.cs`：権限・入力・版・冪等・監査・作成済みイベントの不変・新規作成でのコピー。
- `tests/Sem.Storage.Checks`：直前migrationからの更新と制約。`Sem.Authorization.Checks`：認可の既定拒否。
- `scripts/service-settings-browser.cjs` の節「イベントプリセット」（`SEM_FOCUSED_SERVICE_SETTINGS`）。

未確認：実機（NAS・実DB）での適用とコピー、実利用者の操作感。
