# 当日進行の接続（WP20）

台帳の完了条件：開催日に、管理者が進行（開場・曲・進行）の各点を記録し、参加者が現在位置・次・自分の出番の最新予定を見られる。当初計画は不変のまま、実績・当日見積から最新予定と遅れを計算し、遅れには短縮案（承認制）を出せる。UIは固定mock（`progress-refinement.js`・`progress-audience.js`・`time-comparison.js`・`progress-emphasis.js`・`live-buffer-proposal.js`）へ接続する。要件は Notion「要件・整合性・テスト観点」（F10／T05／U07）、保存設計は DB設計§7。

## 進捗

| PR | 内容 | 状態 |
|---|---|---|
| ① | 読取API（`GET /api/ui/events/{id}/progress`。参加者・管理者の投影）＋`Core/ProgressCalculator`＋検査基盤 `tests/Sem.Progress.Checks` | **本PR（サーバーAPIと合成検査まで。UIは未接続）** |
| ② | 記録API（`POST …/progress/records`） | 未着手 |
| ③ | 当日見積API（`POST …/progress/estimates`。短縮の可否を含む） | 未着手 |
| ④ | 短縮案（管理者投影へ `proposal` 追加）と承認API（`POST …/progress/shortening/approve`） | 未着手 |
| ⑤ | 当初計画の保護（進行開始後のタイムテーブル保存・開始／開場の変更を409 `progressStarted`） | 未着手 |
| ⑥〜⑩ | UI：参加者表示／管理者表示（記録ボタン無効）／記録／当日見積／短縮案の承認 | 未着手 |

固定mock（`wwwroot`）は変更しない。UIは後続のPRで `event-view.js` へ追加する（このPRでは変更しない）。

## PR①：読取API

### 範囲

- **含む**：`GET /api/ui/events/{id}/progress`、`Core/ProgressCalculator.cs`（当初計画の形式・最新予定・行の状態・次の操作・health）、`Runtime/ProgressReader.cs`・`ProgressEndpoints.cs`。サービスと流量制限政策は `AddSemEventReads()`（`AddSemProgress()`）、エンドポイントは `MapSemEventDetail()` の `MapSemProgress()` から登録する。**実認証モードだけ**で、demoと製品 `Program.cs` には現れない。
- **含まない（未接続）**：記録・当日見積・短縮案の承認（②〜④）、当初計画の凍結の書込み（②で最初の書込みと同じトランザクションで行う）、当初計画の保護（⑤）、UI（⑥〜⑩）、通知（WP25）。
- 既存の保存モデルだけを使う（**新migration・新規一意制約・索引なし**。`Sem.Storage`・`model-provenance.json` は変更しない）：`EventProgressStates`（運営版 `RowVersion`・凍結した当初計画 `PlanJson`）・`ProgressMarks`（イベント・パート・点ごとの実績）・`ProgressEstimates`（準備秒・所要時間の当日見積）・`EventShorteningPolicies`（`Live` の短縮可否）を**読むだけ**。**何も書かず、進行状態も作らない**。

### 対象と権限

通常セッションの本人だけ（毎回DBで確認：有効・メール確認済み・SecurityStamp・失効なし。claimを信用しない）。イベントが**見える**ことが条件で、Hiddenは全体管理者・担当管理者だけ。

- 未認証・失効は401、限定Cookie（登録用・復旧用・初期設定用）は403。
- 不明なイベント・開催日時が読めないイベント・Hiddenで非管理者・長すぎるIDは、**区別せず同じ本文・ヘッダーの404**。
- 全体管理者・担当管理者には**管理者投影**、それ以外のログイン済みユーザー（参加者・非参加者）には**参加者投影**（`mine` は自分が演奏登録された曲だけ。非参加者は空）。

### API

- 共通の境界：no-store・クエリ文字列不可（400）・本文不可（400）。GETだけ（このPRに書込みはない）。
- 操作期間（`eventDay`）：**開催日（JST）の0:00から翌日（JST）の終わりまで**（`[開催日0:00, 翌々日0:00)`）。外では `{ view, serverNow, eventDay:false }` だけを返す（計画は計算しない）。
- 200（`eventDay:true`）の共通キー：`view`（`participant`|`manager`）・`serverNow`・`eventDay`・`started`（実績が1つでもある）・`version`（運営版。進行状態がなければ0）・`health{deltaMs, behind}`・`current`・`next`・`mine`。
  - `current`＝`{partId, kind, title, phase, target, targetKind}`｜`null`（全完了・行なし）。`kind`＝`opening`|`song`|`transition`、`phase`＝`waiting`|`prep`|`performing`|`running`、`target`＝次の操作の点の最新予定、`targetKind`＝`PrepStart`|`Start`|`End`。
  - `next`＝現在の次の行 `{partId, kind, title, prepStart|null, start, end}`（最新予定）｜`null`。
  - `mine`＝`[{partId, title, prepStart, start}]`（最新予定）。
- 管理者投影はさらに：
  - `rows[]`＝`{partId, kind, title, artist, icon, status, prepSeconds|null, lengthSeconds, prepInput|null, points[{point, original, latest, actual|null}], shorten{allow, minSeconds}|null, estimable}`。`status`＝`waiting`|`prep`|`performing`|`running`|`done`。`points` は曲が `PrepStart`・`Start`・`End`、開場・進行が `Start`・`End`。`shorten` は当日（`Live`）の方針だけ（曲は準備、進行は所要時間。事前計画の `Plan` は使わない。開場は常に `null`）。`estimable`＝開場でなく、終了済み・演奏開始済みの曲でない。
  - `nextAction`＝`{partId, point, label, also:{partId, point}|null}`｜`null`。`canRecord`（操作期間内で次の操作がある。UIの記録ボタンは⑧まで無効）。`target`（`PlannedEndAt`、なければ当初の最終終了）。
- 時刻はすべてUTCの `yyyy-MM-ddTHH:mm:ss.fffZ`（ミリ秒保持）。参加者名・メール・回答・受付メモは返さず、参加者投影には管理者のキーを一切含めない（`artist`・`prepInput`・`shorten`・`estimable` も出さない）。
- 保存された計画が計算できない（`PlanJson` の形式不正・版違い、未開始でタイムテーブルが計算不能）ときは **422**（固定文。内容は出さない）。500は固定文。
- 流量制限（暫定値。`ProgressReadOptions`）：ユーザー別 60回/分、IP別 600回/分（会場の共有回線を考慮）。超過は429（no-store）。

### 計算（`Core/ProgressCalculator`）

- **当初計画**：進行状態がなければ現在のタイムテーブル（`TimetableCalculator`）から都度計算する。最初の書込み（記録・見積・承認）で同じトランザクション内に `PlanJson` へ凍結し（②以降）、以後は `PlanJson` だけを使う（タイムテーブルを変えても読取は変わらない）。形式は `ProgressPlan`（`v:1`・行ごとの当初の `prepStart`／`start`／`end`・準備秒・曲自身の準備設定）。読み戻しは厳格に検査し、不正なら422。
- **最新予定**：実績のある点はその時刻、ない点は直前の最新終了から連鎖する（早まれば後続も繰り上がる。`RoundStarts` のときは曲の準備開始・演奏開始を分単位に切り上げ、その段差が出る）。実績は**ミリ秒まで保持**し切り上げない。予定超過で実績を自動生成しない。
- **見積**：曲は `PrepSeconds`（`null`＝計画のまま、`0`＝準備なし）、進行は `DurationSeconds` だけを読む。曲の演奏の長さは入出力とも扱わない。
- **次の操作**：最初の未完了行の、未記録の最初の点。曲の準備開始が未記録で最新の準備が0秒なら次の操作は演奏開始で、準備開始を同時に記録する（`also`）。終了には次の行の最初の点（曲は準備開始、進行は開始）を同時刻で続け（ラベル「終了＋{次}の準備開始／開始」）、最後の行の終了は単独（「終了（イベント完了）」）。
- **health**：**当初計画との比較だけ**（短縮案の効果を含めない）。開始済み＝`max(実開始−当初開始, 現在−当初終了)`、準備中＝`max(実準備開始−当初準備開始, 現在−当初開始)`、未開始＝`max(0, 現在−当初の最初の点)`、全完了＝最終終了の最新と当初の差。`behind` は `deltaMs > 0`。
- 時刻はサーバー（`TimeProvider`）だけ。クライアントの時刻は受け取らない。

### 検査

`dotnet run --project tests/Sem.Progress.Checks -c Release`（合成データ・一時SQLite・loopback HTTPS・偽の時計）。実HTTP経路を通す。

- `CalculatorChecks`：当初計画の形式検査（不正12種）、分単位の切上げ、繰上げ、ミリ秒保持、準備null／0、進行の所要時間、演奏不変、次の操作の連鎖、health、全完了、無関係な実績の無視、開場、`eventDay` 境界。
- `ReadChecks`：401／403／同一404（本文・ヘッダー）、キー集合（参加者に管理者キーなし）、`eventDay` 境界（JST、ミリ秒）、未開始（現在のタイムテーブル・進行状態を作らない）と凍結後（`PlanJson`のみ）、準備null／0、繰上げ、日付跨ぎ、遅れ、短縮方針（`Live` だけ）、保存データ不正の422、書込みなし、氏名・メールの非漏えい（応答・ログ）、流量制限（ユーザー別・IP別）。
- 静的検査：`scripts/authentication-source-checks.py` の「WP20 PR①」ブロック（実認証のみ・GET1本・読取専用・`TimeProvider`のみ・ログなし・参加者投影に管理者キーなし・`Sem.Storage` 差分なし）。CIは `main-integration.yml` の `integration-checks-dotnet` で実行する。

### 暫定値・仮判断（要確認）

1. 操作期間は開催日JST 0:00〜翌日（JST）の終わり。
2. 誤記録の取消・訂正は提供しない（上書き拒否の想定。必要なら別要件＋migration）。
3. 当初計画は最初の書込みで凍結し、以後のタイムテーブル・開始／開場の変更は409（⑤）。
4. 当日見積は開場・終了済み・演奏開始済みの曲では不可。
5. 事前計画（`Plan`）の短縮可否のUIは後続。
6. 通知は WP25。
7. 読取の流量（ユーザー別60回/分・IP別600回/分）。画面の再取得は管理者5秒・参加者10秒を想定（⑥以降）。
8. 時刻の精度はミリ秒（切捨て）。
9. 読取はHiddenイベントを管理者だけに見せ、参加していない一般ユーザーにも参加者投影（`mine` 空）を返す（イベント詳細と同じ可視性）。
10. `canRecord` は「操作期間内で次の操作がある」だけを表す。記録APIの権限・競合の判定は②で行う。
