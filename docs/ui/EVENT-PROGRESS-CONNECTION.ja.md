# 当日進行の接続（WP20）

台帳の完了条件：開催日に、管理者が進行（開場・曲・進行）の各点を記録し、参加者が現在位置・次・自分の出番の最新予定を見られる。当初計画は不変のまま、実績・当日見積から最新予定と遅れを計算し、遅れには短縮案（承認制）を出せる。UIは固定mock（`progress-refinement.js`・`progress-audience.js`・`time-comparison.js`・`progress-emphasis.js`・`live-buffer-proposal.js`）へ接続する。要件は Notion「要件・整合性・テスト観点」（F10／T05／U07）、保存設計は DB設計§7。

## 進捗

| PR | 内容 | 状態 |
|---|---|---|
| ① | 読取API（`GET /api/ui/events/{id}/progress`。参加者・管理者の投影）＋`Core/ProgressCalculator`＋検査基盤 `tests/Sem.Progress.Checks` | 完了（サーバーAPIと合成検査まで。UIは未接続） |
| ② | 記録API（`POST …/progress/records`） | 完了（サーバーAPIと合成検査まで。UIは未接続） |
| ③ | 当日見積API（`POST …/progress/estimates`。短縮の可否を含む） | 完了（サーバーAPIと合成検査まで。UIは未接続） |
| ④ | 短縮案（管理者投影へ `proposal` 追加）と承認API（`POST …/progress/shortening/approve`） | 完了（サーバーAPIと合成検査まで。UIは未接続） |
| ⑤ | 当初計画の保護（進行開始後のタイムテーブル保存・開始／開場の変更を409 `progressStarted`） | 完了（サーバーと合成検査まで。UIの文言は⑥で対応） |
| ⑥ | UI：参加者表示（「当日進行」タブ・カウントダウン）。併せて409 `progressStarted` の専用文言 | 完了（UIのみ） |
| ⑦ | UI：管理者表示（読取専用。記録・当日見積・短縮案の承認のボタンは無効） | 完了（UIのみ） |
| ⑧ | UI：実績の記録（管理者表示の「時刻を記録」→ `POST …/progress/records`） | 完了（UIのみ） |
| ⑨ | UI：当日見積モーダル（各行の「当日見積」→ `POST …/progress/estimates`） | 完了（UIのみ） |
| ⑩ | UI：短縮案の承認（「この提案を承認」→ `POST …/progress/shortening/approve`） | **本PR（UIのみ。サーバー・保存モデルは変更しない）。これでWP20のUI（参加者表示・管理者表示・記録・当日見積・短縮案の承認）が揃う** |

固定mock（`wwwroot`）は変更しない。UIは `event-view.js` へ追加する（①〜⑤では変更しない。⑥・⑦・⑧・⑨・⑩）。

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

## PR②：記録API

### 範囲

- **含む**：`POST /api/ui/events/{id}/progress/records`（`Runtime/ProgressRecordEndpoints.cs`・`ProgressRecordService.cs`）、当初計画の取得を読取と共有する `Runtime/ProgressPlanSource.cs`（`ProgressReader` から切り出し。読取の挙動は変えない）、監査ログの表示名「進行の記録」（`EventAuditReader`）。登録は既存の `AddSemProgress()`／`MapSemProgress()` の中から行い、**実認証モードだけ**。demoと製品 `Program.cs` には現れない。
- **含まない**：当日見積（③）・短縮案の承認（④）・当初計画の保護（⑤）・UI（⑥〜⑩）・通知（WP25）。**UIは未接続**（記録ボタンは⑧）。
- 既存の保存モデルだけを使う（**新migration・新規一意制約・索引なし**。`Sem.Storage`・`model-provenance.json` は変更しない）。`EventProgressStates`・`ProgressMarks`・`ProgressOperations` を書く経路は記録サービスだけで、`ProgressMarks` は**追加だけ**（Update／Deleteを書かない）。

### 入力と判定順

入力は `{operationId, expectedVersion, partId, point}` の4項目だけ（本文1KiB）。`point`＝`PrepStart`|`Start`|`End`。**時刻項目は受け付けない**（余分な項目は400 `body`）。時刻はサーバー（`TimeProvider`）が決め、`yyyy-MM-ddTHH:mm:ss.fffZ`（ミリ秒切捨て）で保存する。

1. 401（未認証・失効）／403（限定Cookie・Origin）
2. ユーザー別の流量制限（429）。暫定値は `ProgressRecordOptions`：ユーザー別30回/分、IP別240回/分（IP別は先に判定）
3. 権限（全体管理者または担当管理者。毎回DB確認）：非担当・不明は**同じ404**（入力検査より先）
4. 形式（400。`code`＝`body`／`operationId`／`expectedVersion`／`partId`／`point`）
5. 1つのトランザクション（`BEGIN IMMEDIATE`）：権限再確認 → 冪等 → 当初計画の取得（不能は422）→ 操作期間（409 `notEventDay`）→ 版（409 `versionChanged`＋`currentVersion`）→ 次の操作との一致（409 `stateChanged`）→ 時刻の逆行（409 `timeReversed`）→ 追加

### 動作

- **次の操作だけを記録できる**：`(partId, point)` が読取API（`nextAction`）の次の操作と一致しなければ409 `stateChanged`（記録済みの点・次でない行・未知の行・全完了後を含む）。版が違えば先に409 `versionChanged`。
- **連鎖は同一時刻の2点を同じトランザクションで**：終了に次の行の最初の点（曲は準備開始、進行は開始）、準備0秒の曲は演奏開始に準備開始を同時刻で記録する。最後の行の終了は1点だけ。応答 `marks` に記録した全ての点を返す。予定を過ぎても実績を自動生成しない（遅れは読取APIのhealthが示す）。
- **時刻の逆行**：サーバー時刻（ミリ秒）が既存の実績の最大時刻より前なら409 `timeReversed`（同時刻は可）。既存の実績は書き換えない。
- **操作期間**：開催日（JST）0:00〜翌日（JST）の終わり。外は409 `notEventDay`（状態も作らない）。日付（UTC・JST）を跨いでも記録できる。
- **初回の書込みで当初計画を凍結**：進行状態がなければ現在のタイムテーブルから計算した `ProgressPlan`（`v:1`）を `PlanJson` へ凍結し、**版1でINSERT**（`expectedVersion` は0）。以後は `PlanJson` だけを使い、`RowVersion = expected` の条件付きUPDATEで版+1（行数1を確認）。
- **冪等**：操作記録のキーは `"prr:" + H(操作者|イベント|operationId)`（操作番号の平文は保存しない）、`Fingerprint` は内容のハッシュ。同じ操作番号・同じ内容の再送は元の結果を返す（`replayed:true`。進行が進んだ後でも書込みなし）。別内容は409 `operationId`。操作番号は操作者ごと。
- **原子性**：実績・進行状態・操作記録・監査は1回の `SaveChanges` と1コミット。主キー違反（同じ点がすでにある）は全体を巻き戻して409 `stateChanged`、その他の失敗は500（固定文）で全体を巻き戻す。
- **監査**：`ProgressRecorded`（表示名「進行の記録」）。種類とイベントIDだけで、部品・点・時刻・操作番号は書かない。ログ・例外へ内容を出さない。
- 200：`{operationId, version, marks:[{partId, point, at}], replayed}`。no-store。

### 検査

`dotnet run --project tests/Sem.Progress.Checks -c Release`（`RecordChecks`／`RecordConcurrencyChecks`／`RecordLimitChecks`）。

- `RecordChecks`：401／403／同一404（形式不正でも非管理者は404）、入力境界（時刻項目・欠落・重複・型・長さ・413・クエリ文字列・CSRF）、初回の凍結（`PlanJson` が現在の計算と一致し、その後タイムテーブルを変えても不変）と版1、各409、連鎖（同一時刻・ミリ秒保持・最後は1点・準備0の同時記録・同時刻は可）、予定超過で自動生成なし、冪等と別内容409、日付跨ぎと操作期間の境界、既存実績投入後の `stateChanged`、不正な保存データの422、強制失敗の全体巻戻し（初回・連鎖の2点目）、監査・ログ・応答・DBバイト列に内容がないこと。
- `RecordConcurrencyChecks`：20並列で成功1件（初回・連鎖）、同じ操作番号の同時送信は全員200でreplayed:falseは1件、別内容、別イベントは互いに止めない。
- `RecordLimitChecks`：ユーザー別・IP別の429（no-store・何も書かない）。
- 静的検査：`scripts/authentication-source-checks.py` の「WP20 PR②」ブロック（実認証のみ・POST1本・`BEGIN IMMEDIATE`・条件付きUPDATE＋行数確認・実績の書込み経路は記録サービスだけでUpdate／Deleteなし・入力に時刻項目なし・`DateTime.Now` 不使用・Auditsに内容なし）。

### 暫定値・仮判断（要確認）

1. 記録の流量（ユーザー別30回/分・IP別240回/分）。
2. 誤記録の取消・訂正は提供しない（上書き拒否。必要なら別要件＋migration）。
3. 準備0秒の曲は、直前の終了で準備開始が記録される場合は演奏開始が単独の次の操作になる（準備開始だけが未記録のときに限り、演奏開始で準備開始を同時記録する）。読取APIの `nextAction` と同じ規則。
4. 時刻の逆行は既存の実績の最大時刻との比較だけ（予定との比較はしない）。同時刻は可。
5. `SourceVersion` には凍結時のイベントの版（`SessionEvent.RowVersion`）を入れる。

## PR③：当日見積API

### 範囲

- **含む**：`POST /api/ui/events/{id}/progress/estimates`（`Runtime/ProgressEstimateEndpoints.cs`・`ProgressEstimateService.cs`）、監査ログの表示名「当日見積の保存」（`EventAuditReader`）。登録は既存の `AddSemProgress()`／`MapSemProgress()` の中から行い、**実認証モードだけ**。demoと製品 `Program.cs` には現れない。
- **含まない**：短縮案の算出・承認（④）・当初計画の保護（⑤）・UI（⑥〜⑩。見積モーダルは⑨）・通知（WP25）。**UIは未接続**。
- 読取API（①）は当初から `ProgressEstimates` を最新予定へ反映する（曲の準備・進行の所要時間）ので、読取側の変更はない。**当初計画（`PlanJson`・`original`）は不変**で、`latest` だけが変わる。
- 既存の保存モデルだけを使う（**新migration・新規一意制約・索引なし**。`Sem.Storage`・`model-provenance.json` は変更しない）。`ProgressEstimates` と当日（`Live`）の `EventShorteningPolicies` を書く経路は見積サービスだけ。`ProgressMarks`（実績）は書かない。

### 入力と判定順

入力は `{operationId, expectedVersion, partId, prepSeconds:int|null, durationSeconds:int|null, shorten:{allow:bool, minSeconds:int}}` の項目だけ（本文1KiB。6項目は必須で、`prepSeconds`／`durationSeconds` は欠落とnullを区別する）。秒は整数0〜86400。

1. 401／403
2. ユーザー別の流量制限（429）。暫定値は `ProgressEstimateOptions`：ユーザー別30回/分、IP別240回/分
3. 権限（全体管理者または担当管理者。毎回DB確認）：非担当・不明は**同じ404**（入力検査より先）
4. 形式（400。`code`＝`body`／`operationId`／`expectedVersion`／`partId`／`prepSeconds`／`durationSeconds`／`shorten`／`minSeconds`）
5. 1つのトランザクション（`BEGIN IMMEDIATE`）：権限再確認 → 冪等（`"pre:" + H(操作者|イベント|operationId)`。同内容は元の結果を `replayed:true`、別内容は409 `operationId`）→ 当初計画の取得（不能は422）→ 409 `notEventDay` → 409 `versionChanged`（`currentVersion`付き）→ 409 `partChanged`（凍結した当初計画にない行）→ 409 `partLocked`（開場・終了済みの行・演奏開始済みの曲）→ 400（型依存）→ 400 `range`（連鎖が日時の範囲を超える）→ 書込み

### 動作

- **曲**：`durationSeconds` は必ずnull（演奏の長さは見積れない。非nullは400 `durationSeconds`。0もnullではないので400）。`prepSeconds` は null＝計画のまま／0＝準備なし／秒。`ProgressEstimates.DurationSeconds` は常にnullで保存する。
- **進行**：`prepSeconds` は必ずnull（非nullは400 `prepSeconds`）、`durationSeconds` は必須（nullは400 `durationSeconds`。0秒は可）。
- **短縮の可否**（`shorten`）：`allow:true` のとき `minSeconds` は見積値以下（超えれば400 `minSeconds`。曲の準備がnullのときの見積値は凍結計画の実効の準備秒）。`allow:false` のときは入力の `minSeconds` を使わず最短＝見積値で保存する。当日（`Live`）の方針へupsertし、曲は準備だけ許可（`AllowPrep`。`AllowDuration` は常にfalse）、進行は所要時間だけ許可（`AllowDuration`。`AllowPrep` はfalse）。事前計画（`Plan`）の方針は書かない。
- **初回の書込みで当初計画を凍結**：進行状態がなければ現在のタイムテーブルから計算した `ProgressPlan`（`v:1`）を `PlanJson` へ凍結し**版1でINSERT**（`expectedVersion` は0）。以後は `RowVersion = expected` の条件付きUPDATEで版+1（行数1を確認）。既存の `PlanJson` は書き換えない。版は記録と共有する（記録後は版が進み、古い版の見積は409）。
- **原子性**：進行状態・見積・短縮方針・操作記録・監査は1回の `SaveChanges` と1コミット。失敗（強制失敗を含む）は500（固定文）で全体を巻き戻す。
- **監査**：`ProgressEstimateSaved`（表示名「当日見積の保存」）。種類とイベントIDだけで、部品・秒数・短縮可否・操作番号は書かない。ログ・例外へ内容を出さない。
- 200：`{operationId, version, replayed}`。no-store。

### 検査

`dotnet run --project tests/Sem.Progress.Checks -c Release`（`EstimateChecks`／`EstimateConcurrencyChecks`／`EstimateLimitChecks`）。

- `EstimateChecks`：401／403／同一404、入力境界（欠落とnullの区別・型・範囲・`shorten` の形・413・クエリ文字列・CSRF）、初回の凍結（`PlanJson` 不変・以後も不変）と版1、`original` 不変で `latest` だけ前倒し、null／0／秒の区別とupsert、進行の所要時間、曲の `durationSeconds` の400、最短＞見積値の400、各409（`versionChanged`／`partLocked`（開場・終了済み・演奏開始済み）／`partChanged`（存在しない・凍結後に追加・削除済み・他イベント）／`notEventDay`）、記録APIとの版の共有、冪等と別内容409、不正な保存データの422、連鎖が日時の範囲を超える400 `range`、強制失敗の全体巻戻し（初回・更新）、全イベントで曲に `AllowDuration=true`・`DurationSeconds` が保存されないこと、監査・ログ・応答・DBバイト列に内容がないこと。
- `EstimateConcurrencyChecks`：20並列で成功1件（初回・同じ部品）、同じ操作番号の同時送信は全員200でreplayed:falseは1件、別内容、見積と記録の同版競合、別イベントは互いに止めない。
- `EstimateLimitChecks`：ユーザー別・IP別の429（no-store・何も書かない）。
- 静的検査：`scripts/authentication-source-checks.py` の「WP20 PR③」ブロック（実認証のみ・POST1本・`BEGIN IMMEDIATE`・条件付きUPDATE＋行数確認・曲のDurationSecondsを書かない・`AllowDuration` は進行だけ・見積／方針の書込み経路は見積サービスだけ・実績は書かない・Auditsに内容なし）。

### 暫定値・仮判断（要確認）

1. 見積の流量（ユーザー別30回/分・IP別240回/分。記録と同程度）。
2. 秒の上限は86400（24時間）。上限内でも連鎖が日時の範囲を超えれば400 `range`。
3. 曲の準備が null（計画のまま）で短縮を許可するときの最短の上限は、凍結計画の実効の準備秒（イベント既定・曲の設定を反映済み）。
4. 短縮を許可しない（`allow:false`）ときは最短＝見積値で保存し、入力の `minSeconds` は検査のみ（0〜86400）で使わない。
5. 曲の方針の `MinDurationSeconds` は演奏の長さ（当初）、進行の `MinPrepSeconds` は0を初期値にする（使われない側の値で、`AllowDuration`／`AllowPrep` は常にfalse）。
6. 見積の取消（見積前に戻す）は専用の操作を設けず、準備null（計画のまま）や元の所要時間の再保存で行う。
7. 準備中（準備開始済み・演奏開始前）の曲は、実際の準備開始時刻から新しい準備秒で最新予定を再計算する。

## PR④：短縮案と承認API

### 範囲

- **含む**：`Core/ShorteningCalculator`（短縮案の純粋計算）、`GET …/progress` の管理者投影への `proposal` の追加（`ProgressReader`／`ProgressEndpoints`。表示だけで何も書かない・参加者投影には出さない）、`POST /api/ui/events/{id}/progress/shortening/approve`（`Runtime/ProgressShorteningEndpoints.cs`・`ProgressShorteningService.cs`）、監査ログの表示名「短縮案の承認」（`EventAuditReader`）。登録は既存の `AddSemProgress()`／`MapSemProgress()` の中から行い、**実認証モードだけ**。demoと製品 `Program.cs` には現れない。
- **含まない**：当初計画の保護（⑤）・UI（⑥〜⑩。短縮案の承認UIは⑩）・通知（WP25）。**UIは未接続**。
- 既存の保存モデルだけを使う（**新migration・新規一意制約・索引なし**。`Sem.Storage`・`model-provenance.json` は変更しない）。承認が書くのは `ProgressEstimates`・`ShorteningOperations`（`Kind=Approve`）・`Audits`・進行状態（初回の凍結と版+1）だけ。短縮方針（`EventShorteningPolicies`）・実績（`ProgressMarks`）・`ProgressOperations`・当初計画（`PlanJson`）は書かない。

### 短縮案の計算

- **目標**＝凍結した当初計画の終了予定（`PlannedEndAt`）。なければ当初計画の最終終了。**遅れ**＝最新の最終終了−目標（秒切上げ。0未満は0）。
- 先頭の行から順に、次の行は**対象外**：開場／いずれかの点（準備開始・演奏開始・終了）が記録済みの行（準備中も含めて行全体）／当日（`Live`）の短縮方針で許可していない行。
- 曲は**準備だけ**（許可は `AllowPrep`、最短は `MinPrepSeconds`）、進行は**所要時間だけ**（許可は `AllowDuration`、最短は `MinDurationSeconds`）。**曲の演奏（Duration）は入力にも出力にも扱わない**（曲に `AllowDuration=true` があっても読まない）。
- 削る量は最短時間の範囲で、目標に収まる**最大の秒数**を二分探索で求める（曲の分単位の切上げによる繰上げの段差を考慮するため、削った秒数＝回復した秒数ではない。例：1分の遅れを、進行の所要時間を120→90秒（30秒削減）で吸収する場合がある）。最短まで削っても収まらなければ最短まで削り、残りを `remainingSeconds` に出す。目標に収まった時点で後続の行は削らない。
- `token`＝凍結計画・実績・見積・当日方針・運営版（`RowVersion`）・イベントのSHA-256（小文字64桁の16進）。事前計画（`Plan`）の方針は入力にしない。時刻（現在時刻）は入力にしない。

### 管理者投影の `proposal`

`GET …/progress`（管理者投影だけ）に `proposal:{token, target, delaySeconds, absorbedSeconds, remainingSeconds, cuts:[{partId, title, field:"prep"|"duration", beforeSeconds, afterSeconds}]}` を追加する。`target` は行がないときnull。読取は何も書かない（進行状態も作らない）。参加者投影には `proposal` もトークンも削減量も出さない。

### 承認API

入力は `{operationId, expectedVersion, proposalToken}` の3項目だけ（本文1KiB。削減量・時刻の項目は400 `body`。`proposalToken` は小文字64桁の16進）。

1. 401／403
2. ユーザー別の流量制限（429）。暫定値は `ProgressShorteningOptions`：ユーザー別10回/分、IP別120回/分
3. 権限（全体管理者または担当管理者。毎回DB確認）：非担当・不明は**同じ404**（入力検査より先）
4. 形式（400。`code`＝`body`／`operationId`／`expectedVersion`／`proposalToken`）
5. 1つのトランザクション（`BEGIN IMMEDIATE`）：権限再確認 → 冪等（`"sha:" + H(操作者|イベント|operationId)`。同内容は元の結果を `replayed:true`、別内容は409 `operationId`）→ 当初計画の取得（不能は422）→ 409 `notEventDay` → 409 `versionChanged`（`currentVersion`付き）→ **短縮案を再計算**（クライアントの削減量は受け取らない）→ tokenの不一致は409 `proposalChanged` → 削る枠がなければ409 `noCuts` → 書込み

書込み：削る枠を `ProgressEstimates` へ反映（曲＝`PrepSeconds` の**明示秒**、進行＝`DurationSeconds`。曲の `DurationSeconds` は書かない）／初回は当初計画を `PlanJson` へ凍結して版1でINSERT、以降は `RowVersion = expected` の条件付きUPDATEで版+1（行数1を確認。記録・見積と版を共有）／`ShorteningOperations`（`Kind=Approve`。`ResultJson` は `{version, remainingSeconds, cuts}`）／監査 `ShorteningApproved`（表示名「短縮案の承認」。種類とイベントIDだけ。部品・秒数・token・操作番号は書かない）。1回の `SaveChanges` と1コミット。失敗（強制失敗を含む）は500（固定文）で全体を巻き戻す。

200：`{operationId, version, cuts, remainingSeconds, replayed}`（`cuts` は案と同じ形）。no-store。

**承認後も health は変わらない**：health は当初計画との比較だけで、承認（見積の更新）の効果を含めない。短縮案を承認しても現在の遅れは隠れない（`latest` の予定だけが前倒しになる）。当初計画（`PlanJson`・`original`）も不変。

### 検査

`dotnet run --project tests/Sem.Progress.Checks -c Release`（`ShorteningChecks`／`ShorteningConcurrencyChecks`／`ShorteningLimitChecks`）。

- `ShorteningChecks`：計算（先頭から順・曲は準備だけ・進行は所要時間だけ・演奏は短縮されない・開始済み／開場／許可なしは対象外・最短時間・見積済みの値・終了予定の有無・秒切上げ・二分探索と繰上げ段差・吸収できない残量・行なし・tokenの入力依存）、読取（`proposal` の形・参加者投影に出ない・読むだけでは書かない）、401／403／同一404、入力境界、初回の承認（凍結・版1）、承認の反映（`DurationSeconds`／`PrepSeconds` の明示秒・方針と実績と当初計画は不変・health不変・最新だけ前倒し）、各409（`operationId`／`notEventDay`／`versionChanged`／`proposalChanged`／`noCuts`）、冪等、強制失敗の全体巻戻し（監査・操作記録・見積の追加／更新・版の更新・状態の作成）、不正な保存データの422、曲に演奏の見積が保存されないこと、監査・ログ・応答・DBバイト列に内容がないこと。
- `ShorteningConcurrencyChecks`：20並列で成功1件、同じ操作番号の同時送信は全員200でreplayed:falseは1件、承認と記録／見積の同版競合、別イベントは互いに止めない。
- `ShorteningLimitChecks`：ユーザー別・IP別の429（no-store・何も書かない）。
- 静的検査：`scripts/authentication-source-checks.py` の「WP20 PR④」ブロック（実認証のみ・POST1本・`BEGIN IMMEDIATE`・条件付きUPDATE＋行数確認・再計算してからtoken照合・曲のDurationSecondsを書かない・方針／実績／`ProgressOperations` は書かない・`ShorteningOperations` を書く経路は承認サービスだけ・`proposal` は管理者投影だけ・Auditsに内容なし）。

### 暫定値・仮判断（要確認）

1. 承認の流量（ユーザー別10回/分・IP別120回/分）。
2. 短縮案の遅れは「最新の最終終了−目標」（現在の未記録点の超過は短縮案に含めず、health側の警告表示だけ）。
3. 最短まで削っても目標に収まらない行も、最短まで削る案にする（残りは `remainingSeconds`）。回復が0秒の削減（分単位の切上げの段差で効果がない）も案に残す。
4. 承認で `ResultJson` に残すのは版・残量・削る枠（部品IDと秒）。監査・ログには出さない。
5. 承認は方針（`EventShorteningPolicies`）を書き換えない。承認後の次の案は、見積済みの値（承認後の秒）を現在値として最短との差で求める。
6. 承認の取消は専用の操作を設けない（見積APIで準備null＝計画のまま／元の所要時間を再保存する）。
7. 遅れが0（目標に収まっている）の場合は削る枠が空になり、承認は409 `noCuts`。

## PR⑤：当初計画の保護

進行状態（`EventProgressStates`）の行が存在する（記録・見積・承認のどれかが最初に書き込まれ、当初計画を凍結した）後は、凍結した当初計画とずれないよう次の保存を拒否する。**migration・`Sem.Storage` の変更なし**（読むだけ。進行状態の行は書かない）。

- `POST /api/ui/events/{id}/timetable`（`EventTimetableEditService`）：行数・内容・版によらず常に拒否する。
- `POST /api/ui/events/{id}/overview`（`EventOverviewEditService`）：開始日時（`scheduledDate`）または開場日時（`opensAt`。解除を含む）を変える保存だけを拒否する。題名・場所・概要・お知らせ・定員・配色など、他の項目だけの保存は開始後も従来どおり。時刻は同じ時刻を表す別表記なら「変えない」とみなす。
- 応答は `409 {error, code:"progressStarted"}`。`error` は固定の日本語文言（タイムテーブル：「当日進行が始まっているため、タイムテーブルは変更できません。」／概要：「当日進行が始まっているため、開始日時・開場日時は変更できません。」）で、入力・題名・IDを含めない。`currentVersion` は返さない（概要は `currentVersion`／`currentThemeVersion` も返さない）。
- 判定位置：保存と同じ `BEGIN IMMEDIATE` のトランザクション内で、**冪等の再送の照合より後・版の照合より先**。進行開始前に成功した保存の再送は、開始後も元の結果（200）を返し続ける。同じ操作番号の別内容は従来どおり409 `operationId`（タイムテーブル）。版が古い保存でも、拒否の対象なら `progressStarted` が先に返る（版違いの再読込みを促さない）。
- 記録（`BEGIN IMMEDIATE`）と保存は直列化される。保存が先に成立すれば、凍結される当初計画はその保存後の内容になり、記録が先なら保存は必ず拒否される。凍結後に保存が割り込む順序は存在しない。
- 拒否では何も書かない（タイムテーブル・概要・進行・監査のどの行も変わらない）。通知は書かない（WP25）。

### UIへの追加提案（⑥で反映済み）

現行の `event-view.js` は、タイムテーブルの409を `currentVersion` が文字列のとき、概要の409を `currentVersion` が数値のときだけ「他の操作で更新されています」と扱い、それ以外は「保存できたか確認できませんでした…同じ内容で再送」（結果不明の案内）になる。`progressStarted` は版を返さないため、**そのままでは「結果不明・再送」と誤って案内される**。UI接続のPR（⑥〜⑩のうち編集画面側）で、`code==='progressStarted'` を専用に分岐し、再送を促さない次の文言を出す提案：

- タイムテーブル：「当日進行が始まっているため、タイムテーブルは変更できません。下書きは保持していますが、保存はできません。」
- 概要（開始・開場の変更を含むとき）：「当日進行が始まっているため、開始日時・開場日時は変更できません。この2つを元に戻すと、他の項目は保存できます。」

### 検査

`tests/Sem.Progress.Checks/ProtectChecks.cs`（`dotnet run --project tests/Sem.Progress.Checks -c Release`。製品の登録経路を通す同じ合成ホスト。タイムテーブル・概要の保存APIは実HTTP経路で通す）。

- 進行開始前は保存できる／開始後はタイムテーブル保存（内容同じ・版古い・全体管理者・行追加を含む）と概要の開始・開場の変更（開場の解除・版古いを含む）が409 `progressStarted`／概要の他項目は開始後も200／開始・開場を変えない保存の版違いは従来の409。
- 拒否は固定文言で内容・IDを含まず、DB（タイムテーブル・概要・進行・監査）が変わらない。記録以外の経路で進行状態ができても同じ。別イベントは影響を受けない。
- 冪等：開始前に成功した保存（タイムテーブル・概要の開始変更）の再送は開始後も200、同じ操作番号の別内容は409 `operationId`、新しい操作番号は409 `progressStarted`。
- 並列：開始後の20並列は全て409でDB不変。記録と保存（タイムテーブル／概要の開始変更）の同時実行6組で、保存は成功か `progressStarted` のどちらか・凍結した当初計画は保存済みの内容と常に一致し・記録の後の保存は必ず拒否される。
- 静的検査：`scripts/authentication-source-checks.py` の「WP20 PR⑤」ブロック（両サービスが `EventProgressStates` を読んで拒否・判定位置が冪等の後で版の照合の前・開始／開場を変えない保存は拒否しない・`EventProgressStates` を書かない・検査と文書の追随）。`Sem.Storage` は変更しない。

### 暫定値・仮判断（要確認）

1. 拒否は「進行状態の行の存在」だけで判定する（記録・見積・承認のどれで作られたかを問わない）。進行開始前の事前計画（Plan scope）の編集は従来どおり。
2. 概要の他項目（題名・場所・お知らせ等）は開始後も保存可。開始・開場は当初計画の起点なので拒否する。
3. 拒否の文言は固定で、保存済みの内容を返さない。

## PR⑥：参加者表示UI（UI接続）

### 範囲

- **含む**：`ProductUI/event-view.js` の `pg*` 部（詳細の開催日がクライアント日付（JST）の前後1日以内のときだけ `GET …/progress` を呼び、`eventDay:true` のときだけ「当日進行」タブとパネルを動的に足す）、参加者向けの表示（`section.participant-progress`）、タイムテーブル・概要の保存が409 `progressStarted` のときの専用文言、既存のチェックインのタブと共通のタブ操作（矢印キー・Home／End・排他）。
- **含まない**：管理者表示（PR⑦で追加した。⑥の時点では管理者にも**参加者投影**だけを表示していた）、通知、サーバー・保存モデル・`Program.cs`・`wwwroot`・`tests/Sem.Authentication.Fixture` の変更（**UIだけの変更**）。
- 送信先は進行GETの1か所だけ（読取専用）。demo配置ではこのUIを読み込まず製品APIを呼ばない。

### 動作

- **取得の条件**：`scheduledDate` のJST日付がクライアントのJST日付の前後1日以内のときだけGET。外なら呼ばずタブも出さない。応答が `eventDay:false` ならタブを出さない（出ていれば取り除いて元のタブへ戻す）。403・404は何も出さずタブごと取り除く。401は再ログイン。
- **タブ**：mockと同じ `data-ops-tab="progress"`（ラベル「当日進行」）と `[data-ops-pane="progress"]`。タブはチェックインの後ろ（管理者は「概要」「参加者」「チェックイン」「当日進行」、参加者は「概要」「参加者」「当日進行」）、パネルは `.event-layout` の直後（mockと同じ）。他のタブと排他で、矢印キー・Home／Endは全タブを巡回する（チェックインのタブも共通の処理へ寄せた）。選択はメモリだけ（端末ストレージへ書かない）。デモ日時帯・「（模擬）」・ReadyLead／FixedAtの注記・通知タブは出さない。
- **表示**（固定mock `progress-audience.js` の `simple` と同じ骨格・文言）：`h2`「イベントの進行」、`.schedule-health.behind|on-time`（「ビハインド（N分遅れ／1分未満遅れ）」「オンスケ（N分先行）」＋注記）、`.participant-current`（バッジ 開始待ち／準備中／演奏中／進行中、`h3`、`.phase-deadline`「{準備開始|演奏開始|進行開始|次パートの準備開始|次パートの進行開始|イベント終了}予定：<time>」、`.phase-countdown[role=timer][aria-live=off]`、「状態は管理者の記録で切り替わります。予定時刻だけでは自動で切り替えません。」）、`.participant-next`（`dl.next-part-times`）、`.participant-mine`（自分の曲のうち終わっていない先頭の準備開始の見込み）。イベント終了（`current:null` かつ `started`）は「終了」「イベントが終了しました」だけ（次・自分・カウントダウンなし）。未開始で進行する行が無いときは「開始待ち」「進行するタイムパートがありません」（「終了」と言わない）。時刻はJSTの `HH:mm:ss`（開催日と別の日は日付つき）。値はすべて文字として扱う（HTMLを実行しない）。
- **カウントダウン**：残り＝`target` − （端末の現在時刻＋補正）。補正＝`serverNow` − 送信・受信時刻の中点（端末とサーバーの時計がずれていても同じ残りになる）。文言は `time-comparison.js` の `countdown` と同一（1分未満は秒、以上は分の切上げ、遅れは秒／分秒（秒は2桁）、ちょうど0は「切替予定時刻です」）。1秒ごとに文言だけを更新し、取得はしない（非表示の間は止める）。**状態（開始待ち・準備中…・終了）は端末の時計では進めない**（サーバーの記録だけ）。
- **再取得**：WP18の自動再取得の再描画（`autoTick`。5〜10秒）に乗せ、独自の取得タイマーは持たない。間隔は参加者10秒以上・管理者5秒以上（前回の完了から）。ページが非表示の間・ダイアログ表示中・送信中・概要の編集中は取得しない（表示へ戻ると1回取り直す）。タブを選んだときも、前回から間隔を過ぎていれば取り直す。
- **失敗時**：応答は厳格に検証する（キー集合・型・時刻形式・`behind` と `deltaMs` の整合・`phase`／`targetKind` と種類の整合）。形式違いの200・429・500・422・通信失敗は失敗として扱う。**最初の取得の失敗**はタブを出し（開催日の近くで読めなかったことを隠さない）、「進行を読み込めませんでした。空や終了とは限りません。…」と「再読み込み」だけを表示する（偽の「終了」「オンスケ」を出さない）。**取得済みの後の失敗**は最後の表示を保ち、「最新の進行に更新できませんでした。表示は最後に取得できた内容です。オンスケや終了とは限りません。」と「再読み込み」を添える。管理者の応答にある短縮案のトークン・行は保持せず、DOM・URL・storage・console・属性へ残さない。
- **409 `progressStarted`**（PR⑤）：タイムテーブルの保存は「当日進行が始まっているため、タイムテーブルは変更できません。下書きは保持していますが、保存はできません。」、概要の保存は「当日進行が始まっているため、開始日時・開場日時は変更できません。この2つを元に戻すと、他の項目は保存できます。下書きは保持しています。」。どちらも `currentVersion` を持たない応答を、結果不明（「保存できたか確認できません」）と案内しない。

### 検査

- `scripts/progress-participant-browser.cjs`（`SEM_FOCUSED_PROGRESS_PARTICIPANT=1 node scripts/product-authentication-browser.cjs`。CIは `acceptance-browser-focused` の専用step（timeout 3分））。実製品ホスト・合成DB・仮想認証器。開催日は「JSTの今日」でシードし、JST 0時の前後90秒は待つ。
  - 実サーバー：未開始から記録APIで最後まで進め、各段階で表示（バッジ・見出し・次の予定・健康表示・次のパート）が投影と一致する。タブの位置・属性・排他・矢印キー／Home／End（参加者・管理者）。明日・3日前・遠い未来のイベント（GETの有無・タブなし）。管理者にも参加者投影だけ（記録・見積・切替ボタンなし・模擬要素なし）。
  - 応答の差し替え＋`Date.now` の固定：カウントダウンの文言（`MockTimePresentation.countdown` と同じ・境界・遅れ・時計のずれ±）、健康表示の境界、各状態と次の予定のラベル、次のパート・自分の曲・終了・未開始、日付つき表示、HTMLを実行しない。
  - 失敗：形式違いの200（14種＋JSONでない本文）・429／500／422／400・通信失敗は最後の表示を保って更新できない旨を出し、最初の取得の失敗は偽の成功を出さず再読み込みだけを出す。403／404はタブなし。
  - 再取得：間隔の境界（`Date.now` を進める）・非表示中と編集中は取得しない・表示へ戻ると1回・自動の再描画でもタブの選択とフォーカスを保つ・管理者は5秒以上の間隔。
  - demoは製品APIを呼ばず `SemEventView` も読み込まない。短縮案のトークンがDOM・URL・storage・consoleに残らない。タイムテーブルの409（実サーバー）・概要の409（応答の差し替え。実サーバーの409は `Sem.Progress.Checks`）の専用文言。
- 静的検査：`scripts/authentication-source-checks.py` の「WP20 PR⑥」ブロック（送信先は進行GET1か所・Web Storage／consoleを使わない・タイマーは1秒の文言更新だけ・厳格検証・失敗時に成功表示をしない・間隔と保留・文言の規則・409文言の優先順）と `scripts/browser-ci-checks.py`（専用step・timeout 3分・focusedジョブにだけ置く）。

### 暫定値・仮判断（要確認）

1. 最初の取得が失敗したときは、`eventDay` が分からなくてもタブ（読み込めなかった旨と再読み込み）を出す（開催日の近くで進行が読めないことを隠さないため）。`eventDay:false` と分かればタブを出さない。
2. （⑥の時点）管理者にも参加者投影を表示する。⑦で管理者表示へ置き換え、参加者表示は切替で見られる。
3. 取得の間隔は参加者10秒以上・管理者5秒以上だが、再描画（WP18）の周期（約7.5秒）に乗るため、実際は参加者で約15秒・管理者で約7.5秒ごとになる。短縮したい場合は⑦以降で再描画の周期を見直す。
4. 「自分の曲」は、応答に行の状態がないため「現在の行、またはその後の行（開始予定が現在の次の予定より後）」の先頭とする（0秒の行が現在の予定と同時刻のときは表示されない場合がある）。
5. 健康表示の「（N分先行）」はmockの規則どおり（−1分以下のとき）。
6. 日付をまたぐ予定は日付つきで表示する（mockと同じ）。

## PR⑦：管理者表示UI（UI接続・読取専用）

### 範囲

- **含む**：`ProductUI/event-view.js` の `pg*` 部の管理者表示。応答が `view:"manager"`（全体管理者・担当管理者）のときだけ、当日進行のパネルに次を mock の骨格・文言どおりに描く（`progress-audience.js`／`progress-refinement.js`／`time-comparison.js`／`progress-emphasis.js`／`live-buffer-proposal.js`）。
  - `.progress-perspective`（「参加者表示／管理者表示」の切替。既定は管理者表示。選択はメモリだけ）。
  - `.schedule-health`、`.live-record-bar`（現在時刻・N / M 完了・現在のパート名・`#next-record`「次の記録：{`nextAction.label`}」・`#advance-progress`「時刻を記録」）。**記録ボタンは無効**で「記録は未接続です。」を添える。
  - `#show-progress-plan`（`aria-expanded`。開くとパネルに `show-plan`。スマートフォン幅では詳細比較は閉じており、記録バーが上部に固定される。デスクトップ幅では常に表示し、ボタンは出ない。mockのCSSに従う）と `.progress-planning`：「当日タイムテーブル」・注記・`table.time-comparison`（記録点ごとの 当初計画／最新計画（当初と違えば `revised-plan`）／実績（未記録は「未記録」）、状態バッジ、各行（開場・終了済みを除く）の「当日見積」ボタン＝**無効**）・遅延段階 `data-delay-level`（none／1分未満＝low／1〜5分未満＝medium／5分以上＝high）と `small.record-delay`・`p.current-part-alert`。
  - `section.live-buffer-proposal`：終了目標・遅れ・吸収可能・残る遅れ・対象パート表（準備／進行・現在の見積・短縮後・短縮量）。空は「短縮できる未開始の許可枠がありません。」（遅れあり）／「現在は短縮が必要な遅れがありません。」。「この提案を承認」は**無効**で「承認は未接続です。」を添える。
  - `details`「進行操作の監査」：「監査ログはイベント詳細の『監査』で確認できます。」の案内だけ（このパネルへ監査ログは載せない）。
- **含まない**：記録（⑧）・当日見積（⑨）・短縮案の承認（⑩）。サーバー・保存モデル・`Program.cs`・`wwwroot`・Fixtureは変更しない（**UIだけの変更**）。送信先は進行GETの1か所だけで、POSTは一切出さない。

### 動作

- **管理者表示を出す条件**：GETの応答が `view:"manager"` のときだけ（利用者の権限の推測や `canManage` では決めない）。参加者の応答（管理者のキーを含まない）には切替も管理者表示も出さない。参加者投影に管理者のキー（`rows`・`proposal` など）が混ざった応答は、キー集合が違うため失敗として扱う。管理者が「参加者表示」を選ぶと、PR⑥の参加者画面（記録バー・比較表なし）を出す。
- **時刻と遅れ**：時刻はUTCの `…fffZ` をJST表示（開催日と別の日は日付つき）。差分・遅れは当初計画と最新計画のサーバー値から計算し、現在の行の**次の記録点**だけ、予定を過ぎた分（端末の現在時刻＋`serverNow`補正）も遅れに数える（mockの `progress-emphasis.js` と同じ）。1秒ごとに文言・時刻だけを更新し、取得はしない。**実績は作らない**（予定を過ぎても実績は「未記録」・最新計画も変えない）。
- **厳格な検証**：管理者の項目も、キー集合・型・範囲・記録点の順序（曲＝準備開始・演奏開始・終了、ほか＝開始・終了）・`status` と種類の整合・`nextAction` が実在する行と点を指すこと・現在の行と `nextAction` の一致・`proposal` の合計（`absorbed + remaining = delay`）・`cuts` が削っていること・トークンが64桁の16進であること、を確かめる。**形式違いの200は失敗扱い**（取得済みなら最後の表示を保って更新できない旨と再読み込み、最初の取得なら管理者表示も偽の成功も出さず再読み込みだけ）。
- **短縮案のトークン**：形式の検証だけで、保持しない（DOM・属性・URL・storage・console・`window.name` へ残さない）。承認（⑩）で必要になったときに再取得して使う。
- **再取得**：PR⑥と同じ（WP18の再描画に乗せる。管理者5秒以上・非表示中／ダイアログ／送信中／編集中は保留）。描画は取得しない。描画のたびにフォーカス（切替・開閉ボタン）と開閉の選択（メモリ）を保つ。
- **出さないもの**：デモ日時帯・「（模擬）」・通知タブ・ReadyLead／FixedAt の注記・旧「短縮を提案」ボタン。

### 検査

- `scripts/progress-admin-browser.cjs`（`SEM_FOCUSED_PROGRESS_ADMIN=1 node scripts/product-authentication-browser.cjs`。CIは `acceptance-browser-focused` の専用step（timeout 3分）。実測は約30秒）。実製品ホスト・合成DB・仮想認証器。開催日は「JSTの今日」でシードし、JST 0時の前後90秒は待つ。
  - 実サーバー：テスト側が記録API（未開始→全完了）と当日見積APIで状態を進め、各段階で比較表（パート・記録点・当初／最新計画・実績・状態バッジ・当日見積ボタン）・N/M完了・現在のパート名・「次の記録：…」・健康表示・短縮案（許可なし／許可あり）が投影と一致する。骨格（並び・ID・文言・切替の aria-pressed）、無効ボタンが強制クリック・キーでも何も送らないこと、**画面からの進行系の書込み要求が検査全体で0**。
  - 応答の差し替え＋`Date.now` の固定：遅延段階（0／59秒／60秒／299秒／300秒の境界・文言）、現在パートの警告（遅れているときだけ・過去の行の遅れでは出さない）、予定超過を時計で数えて実績を作らないこと、時計のずれ（サーバーが進んでいる場合）、短縮案（許可あり／許可なし／遅れなし／目標なし）、HTMLを実行しない。
  - 権限：一般の参加者・参加者の応答には管理者表示が出ない／担当管理者（全体管理者でない）には出る／応答が参加者投影なら管理者の利用者にも出ない／参加者投影に管理者のキーが混ざった応答は失敗扱い。
  - 失敗：形式違いの200（28種＋JSONでない本文）・429／500／422／400・通信失敗は最後の表示を保って更新できない旨と再読み込みを出し、最初の取得の失敗は管理者表示も偽の成功も出さない。403はタブなし。
  - 表示切替・開閉（メモリだけ・storageへ書かない・フォーカス保持）、スマートフォン幅（詳細比較は開閉式・記録バーは上部固定・横はみ出しなし）／デスクトップ幅、トークン・氏名・メールが残らない、demoは製品APIを呼ばない。
- 参加者表示の検査 `scripts/progress-participant-browser.cjs` は、管理者の既定が管理者表示になったことに合わせ、管理者の「参加者表示」への切替と、参加者の検査用の利用者を担当管理者から外す変更を加えた（参加者の確認内容は変更なし）。
- 静的検査：`scripts/authentication-source-checks.py` の「WP20 PR⑦」ブロック（管理者表示は応答が `view:"manager"` のときだけ・管理者の項目の厳格検証・トークンを保持しない・記録／当日見積／承認のボタンは常に disabled で処理を付けない・遅延段階の規則・描画は取得しない）と `scripts/browser-ci-checks.py`（専用step・timeout 3分・focusedジョブにだけ置く）。

### 暫定値・仮判断（要確認）

1. 管理者表示は、応答が `view:"manager"` の人だけ。既定は管理者表示で、切替の選択はメモリだけ（再読込で既定に戻る）。
2. 現在の行の遅延警告・遅延段階は、サーバーの `nextAction` が指す記録点だけを予定超過の対象にする。準備0秒の曲で次の操作が「演奏開始」（準備開始と同時記録）のときは、準備開始の点には予定超過分を数えない。
3. 記録バーの現在のパート名は `nextAction` の行。行が1つもないときは「タイムパートなし」（「イベント完了」とは言わない）。mockの時刻表示は模擬時計だったため、製品では `serverNow` 補正した現在時刻（JST）にした。
4. 「当日見積」ボタンは mock と同じ条件（開場でなく、終了していない行）で表示し、すべて無効。短縮案の「承認」とあわせ、「未接続」の注記は記録・承認の近くと比較表の注記に置く。
5. 「進行操作の監査」は案内だけ（監査ログの閲覧は既存のイベント監査）。
6. 再取得の周期は⑥と同じ（再描画に乗るため管理者で約7.5秒）。
7. `proposal.target` が `null`（行なし）のときの終了目標は「未設定」。

## PR⑧：記録UI（UI接続）

### 範囲

- **含む**：`ProductUI/event-view.js` の `pg*` 部。管理者表示の `#advance-progress`「時刻を記録」を有効にし、`POST /api/ui/events/{id}/progress/records`（PR②）へ接続する。ラベルは表示中の `nextAction.label`（「終了＋Aの準備開始」など）を「次の記録：…」として記録バーに表示する（PR⑦済み）。
- **含まない**：当日見積（⑨）・短縮案の承認（⑩）。これらのボタンは無効のまま。サーバー・保存モデル・`Program.cs`・`wwwroot`・Fixtureは変更しない（**UIだけの変更**）。

### 動作

- **送る内容**：`{operationId, expectedVersion, partId, point}` の4項目だけ。`expectedVersion` は表示中のGETの `version`、`partId`・`point` は表示中の `nextAction`。**時刻は送らない**（記録の時刻はサーバー時刻）。クエリ文字列なし。CSRFは既存の送信共通部（`overviewSend`）。
- **ボタンの状態**：有効なのは、管理者表示・`canRecord:true`・`nextAction` あり・編集中でない・他のモーダル（ダイアログ）がない・送信中でないとき。無効のときは理由を `#record-status` に出す（「編集中は記録できません。」「他の操作を完了してから記録してください。」「開催日の操作期間外のため記録できません。」「全パートの終了を記録済みです。」「記録するパートがありません。」）。参加者表示・一般の参加者には記録ボタンそのものを出さない。
- **二重クリック**：送信中は即座に無効（「記録しています。」）にし、POSTは1回。送信中は再取得を保留する。
- **成功**：応答（`operationId` 一致・`marks` 1〜2点・`replayed`・`version`）を厳格に検証して初めて成功とする。画面の記録は応答の `marks` で楽観更新せず、GETを取り直して表示する。トースト「時刻を記録しました（{パート名} {記録点}、… {サーバー時刻（JST）}）」。`replayed:true` も同じ成功扱い。送信中に取得が走っていた場合に備え、成功後は必ず取り直す。
- **結果不明**（通信失敗・5xx・形式違いの200・想定外の応答）：成功とは表示せず、「結果を確認する」を出す。押すと**同じ operationId・同じ内容**で明示的に再送する（自動再送はしない。サーバーは冪等で、記録済みなら `replayed:true`）。この間に画面の表示が進んでも、再送の内容は最初の要求のまま。
- **既知の失敗**（記録していないことが確実なもの。次は新しい operationId で送る）：409 `versionChanged`／`stateChanged`＝「他の操作で記録が進みました。最新の状態を表示します。」（GETを取り直す・自動再送しない）、409 `timeReversed`＝「サーバー時刻が既存の記録より前です。時刻を確認してください。」、409 `notEventDay`＝「開催日の操作期間外です。」、409 `operationId`＝「操作番号が重複しました。」、400・403・404・422・429（「しばらく待ってから（1分ほど後に）もう一度」）は個別の日本語。401は再ログイン。
- **残さないもの**：operationId・partId・時刻を端末ストレージ・URL・console・`window.name` へ残さない。operationId は DOM にも出さない（partId は PR⑦の比較表の既存の `data-comparison-part` 属性にだけある）。「（模擬）」「未接続」を出さない。demo配置は製品APIを呼ばない。

### 検査

- `scripts/progress-record-browser.cjs`（`SEM_FOCUSED_PROGRESS_RECORD=1 node scripts/product-authentication-browser.cjs`。CIは `acceptance-browser-focused` の専用step（timeout 3分）。実測は約70秒（進行GETの流量制限＝ユーザー別60回/分に当てないよう待つ時間を含む））。実製品ホスト・合成DB・仮想認証器。開催日は「JSTの今日」でシードし、JST 0時の前後90秒は待つ。
  - 実サーバー：開場→曲A（準備あり）→進行→曲B（準備0）→終了まで UI から押して記録し、各回で送信内容（4項目・表示中の nextAction と version）・応答の `marks`・投影の新しい実績・トースト・実績列のサーバー時刻・「次の記録」の更新が一致する。連鎖（終了＋次の準備開始）は2点が同じ時刻、準備0の曲の演奏開始は単独、最後は1点だけ。全点の実績がサーバーにあり重複しない。全完了後はボタン無効。
  - 二重クリックでPOST1回。結果不明（サーバーは記録済みで応答が届かない／要求が届かない／500／502／形式違いの200／JSONでない200／別の操作IDを返す200）はすべて「結果を確認する」になり、再送は同じ operationId・同じ内容で、記録済みなら `replayed:true`（二重記録なし）。
  - 既知の失敗の注入（400／403／404／422／429／409の各code）：個別の文言を出し、偽の成功を出さず、次は新しい operationId。409 は取り直す。実競合（別セッションが先に記録して実サーバーが409 `versionChanged`）。
  - `canRecord:false`・編集中・他のダイアログ中・管理者の参加者表示・一般の参加者：無効または出さない（プログラムから押してもPOSTなし）。
  - 画面が出した書込みはすべて `POST …/progress/records`（クエリなし・4項目だけ）、操作ID・氏名・メールが残らない、demoは製品APIを呼ばない、ページ例外・CSP違反なし。
- PR⑦の `scripts/progress-admin-browser.cjs` は、記録ボタンが有効になったことに合わせて更新した（読取の検査内容は変更なし。記録の送信はこちらで検査）。
- 静的検査：`scripts/authentication-source-checks.py` の「WP20 PR⑧」ブロック（POSTは `progress/records` の1本・送る項目は4つだけで時刻なし・応答の厳格検証・結果不明の再送・storage／console／属性への非残存・当日見積／承認の送信先なし）と `scripts/browser-ci-checks.py`（専用step・3分・focusedジョブだけ）。

### 暫定値・仮判断（要確認）

1. 429 の案内は、応答の再試行間隔を読まず「1分ほど後に」の固定文言（流量はユーザー別30回/分）。
2. 結果不明の状態は、画面を離れる・再読込するまで続く（メモリだけ。再読込後は最新の状態から新しい操作として押す。記録済みなら次の記録が進んで見える）。
3. 記録の取消・訂正は提供しない（PR②の仮判断どおり。誤記録は上書き拒否）。
4. 失敗メッセージは次の操作（または成功）まで残る。成功時のトーストは約3秒（要件U06・採用mockに合わせた）。
5. 比較表の `data-comparison-part` など PR⑦の partId 属性は変更しない（記録の送信にはDOM属性を使わず、メモリの投影から作る）。

## PR⑨：当日見積UI（UI接続）

### 範囲

- **含む**：`ProductUI/event-view.js` の `pg*` 部の見積（`pgEst*`）と、既存ダイアログ（`#dialog`）の送信・閉じる処理への接続（`ProductUI/authentication.js` の2行）。管理者表示の比較表で、応答の行の `estimable:true` の行（開場・終了済みの行・演奏開始済みの曲を除く）だけに「当日見積」ボタンを出し、押すとモーダル「当日見積・短縮可否」を開いて `POST /api/ui/events/{id}/progress/estimates`（PR③）へ接続する。
- **含まない**：短縮案の承認（⑩。ボタンは無効のまま）。事前計画（Plan）の短縮可否UI（後続）。通知（WP25）。サーバー・保存モデル・`Program.cs`・`wwwroot`・Fixtureは変更しない（**UIだけの変更**）。GETの応答の形はPR①のまま（行の `prepInput`・`shorten` を読むだけで、新しい項目は要らない）。

### 動作

- **モーダルの項目**：mock（`progress-refinement.js` の `estimate`）の骨格を製品用に絞った。入力は `m:ss`／`h:mm:ss`（タイムテーブルの編集と同じ解釈。0秒〜24時間）。
  - 曲：「準備時間」（現在の見積。**空欄＝計画のまま＝`prepSeconds:null`**、`0:00`＝準備なし＝`prepSeconds:0`、秒数＝その時間）、「所要時間（演奏時間）」は **readonly で表示だけ**（送るのは `durationSeconds:null`）、短縮可否「準備を短縮可」＋「最短準備時間」、注記「演奏時間は短縮不可（時間を確保）」。
  - 進行（MC など）：「所要時間」（必須。`0:00` は可）、短縮可否「所要時間を短縮可」＋「最短時間」。準備欄は出さない（`prepSeconds:null`）。
  - ボタン「当日見積を保存」。短縮可のチェックを外すと最短は入力不可。保存済みの見積・方針（`prepInput`・`shorten`）が初期値。
- **送る内容**：`{operationId, expectedVersion, partId, prepSeconds, durationSeconds, shorten:{allow, minSeconds}}` の6項目だけ。`expectedVersion` は表示中のGETの `version`。時刻は送らない。短縮不可（`allow:false`）のときの `minSeconds` はサーバーが使わない（見積値で保存する）ので、分かる見積値（なければ0）を送る。クエリ文字列なし。CSRFは既存の送信共通部（`overviewSend`）。
- **送る前の検査**（POSTは出さず項目別に表示）：形式（準備・所要時間・最短）、短縮可で最短が空、**最短 ＞ 見積値**（曲の準備が空欄で見積値が画面から分からないときはサーバー側の400 `minSeconds` に任せる）。サーバーの400（`prepSeconds`・`durationSeconds`・`minSeconds`）は該当項目に、`range`（連鎖が日時の範囲を超える）などは全体に表示する。
- **二重クリック・送信中**：送信中は即座に送信・キャンセル・入力を無効にし、POSTは1回。Esc・×・外側クリックでも閉じない。進行の自動再取得も保留する。
- **成功**：応答（キー集合 `operationId`・`replayed`・`version`、`operationId` 一致、`version = expectedVersion + 1`）を厳格に検証して初めて成功とする（形式違いの200は成功にしない）。モーダルを閉じ、トースト「当日見積を保存しました（{パート名}）」を出し、**画面の見積は応答で更新せずGETを取り直す**。`replayed:true` も同じ成功扱い。
- **結果不明**（通信失敗・503を含む5xx・形式違いの200・想定外の応答）：成功とは表示せず、入力を固定して「結果を確認して再送する」を出す。押すと**同じ operationId・同じ内容**で明示的に再送する（自動再送しない。サーバーは冪等で、保存済みなら `replayed:true`）。operationId は保存操作ごとに作り、この間だけ再利用する。503は「サーバーが一時的に利用できません。」と区別して案内する（保存の有無は不明なので同じ再送の扱い）。
- **保存していないことが確実な失敗**（次は新しい operationId）：409 `versionChanged`（他の操作で進行の状態が更新された）／`partChanged`（当初計画にない行）／`partLocked`（開場・終了済み・演奏開始済みの曲）／`notEventDay`（開催日の操作期間外）は、個別の日本語で案内し、**最新の状態を取得して**モーダルは「閉じる」だけにする（自動再送しない）。409 `operationId` は新しい操作番号でやり直せる。400・403・429は個別の日本語でモーダルを開いたまま（編集可）。404・422は案内して「閉じる」だけにし、最新を取得する。401は再ログイン（モーダルを閉じる）。
- **入口の条件**：管理者表示・`estimable:true`・編集中でない・他のダイアログがない・記録の送信中でないとき。編集中・他の操作中は入口が無効（理由は `title`）。参加者表示・一般の参加者には出さない。
- **残さないもの**：入力値・operationId・partId を端末ストレージ・URL・console・`window.name`・DOM属性へ残さない（partId は PR⑦の比較表の既存の `data-comparison-part` と、入口ボタンの `data-progress-estimate`（PR⑦から存在する属性）にだけある）。「（模擬）」・デモ日時帯・ReadyLead・FixedAt の注記・通知は出さない。demo配置は製品APIを呼ばない。

### 検査

- `scripts/progress-estimate-browser.cjs`（`SEM_FOCUSED_PROGRESS_ESTIMATE=1 node scripts/product-authentication-browser.cjs`。CIは `acceptance-browser-progress` の専用step（timeout 3分）。ローカルの実測は約60秒（流量制限＝見積ユーザー別30回/分に当てないよう、実サーバーへ届いた分を数えて待つ））。実製品ホスト・合成DB・仮想認証器。開催日は「JSTの今日」でシードし、JST 0時の前後90秒は待つ。
  - 実サーバー：モーダルの項目・注記・ボタン、曲の準備（`0:00` と空欄のちがい、秒、短縮可否の保存と再表示）、進行の所要時間と短縮可否、送信内容（6項目・曲は `durationSeconds:null`・進行は `prepSeconds:null`・expectedVersion）、DB（`ProgressEstimates`・`EventShorteningPolicies`(Live)・版）、**当初計画の不変**（`PlanJson`・投影の `original`。`latest` だけが前倒しされる）、事前計画（Plan）の方針と実績を書かないこと。
  - 送る前の検査（形式・最短 ＞ 見積）はPOSTなし。二重クリックでPOST1回・送信中はEscでも閉じず再取得もしない。結果不明（サーバーは保存済みで応答が届かない／要求が届かない／500／502／503／形式違いの200／JSONでない200／別の操作IDを返す200）はすべて「結果を確認して再送する」になり、再送は同じ operationId・同じ内容で、保存済みなら `replayed:true`（二重保存なし）。
  - 失敗の注入（400の各code・403・429・409 `operationId` は開いたまま、404・422・409 `versionChanged`／`partChanged`／`partLocked`／`notEventDay` は案内＋取り直し・閉じるだけ、401はモーダルを閉じる）。実競合（別セッションが先に保存して実サーバーが409 `versionChanged`／演奏開始済みの曲で実サーバーが409 `partLocked`）。
  - `estimable:false` の行に入口なし、編集中・他のダイアログ中は無効、管理者の参加者表示・一般の参加者には出ない。幅390／1440でモーダルが収まる。操作ID・氏名・メールが残らない、画面の書込みはすべて `POST …/progress/estimates`（クエリなし・6項目だけ）、demoは製品APIを呼ばない、ページ例外・CSP違反なし。
- PR⑦の `scripts/progress-admin-browser.cjs` は、「当日見積」が有効になったことに合わせて更新した（入口は `estimable` の行だけ・有効。承認は無効のまま）。
- 静的検査：`scripts/authentication-source-checks.py` の「WP20 PR⑨」ブロック（POSTは `progress/estimates` の1本・送る項目は6つで時刻・トークンなし・応答の厳格検証・各409／400／401／403／404／422／429／503の文言・二重送信と結果不明の再送・storage／console／属性への非残存）と `scripts/browser-ci-checks.py`（専用step・3分・progressジョブにだけ置く）。

### 確認できていないこと

- ローカルの実ブラウザー検査（合成データ）まで。CI・実機・複数端末の同時操作・実volume・公開環境・人の受入は**未確認**。短縮案の承認は⑩で接続。

### 暫定値・仮判断（要確認）

1. 入力形式は `m:ss`／`h:mm:ss`（タイムテーブルの編集と同じ）。「N秒」「N分」のような単位つき入力は受けない（空欄・`0:00` の区別を保つため）。
2. 曲の準備が空欄のときの「最短 ＞ 見積」の検査は、画面から見積値が分かる場合（現在の準備が既定値継承）だけクライアントで行い、分からない場合はサーバーの400に任せる。
3. 入口は `canRecord`（操作期間）では絞らず、期間外はサーバーの409 `notEventDay` の案内にする。
4. 短縮可の初期値は保存済みの方針。方針がなければ「未チェック」（時間を確保）。最短の初期値は現在の見積値。
5. 409・404・422 の後はモーダルを「閉じる」だけにし、開き直して最新の値から入力し直す（自動で入力値を引き継がない）。
6. 結果不明の間は入力を固定する（別の内容を同じ操作番号で送らないため）。内容を変えたいときは閉じて開き直す（新しい操作として保存する。保存済みなら版が進んでいるので409 `versionChanged` になり得る）。

## PR⑩：短縮案の承認UI（UI接続）

### 範囲

- **含む**：`ProductUI/event-view.js` の `pg*` 部の短縮案の承認（`pgApprove` など）。管理者表示の `section.live-buffer-proposal`（PR⑦で表示済み）の「この提案を承認」（`#approve-live-buffer`）を有効にし、`POST /api/ui/events/{id}/progress/shortening/approve` へ接続する。表示は GET の管理者投影 `proposal{token, target, delaySeconds, absorbedSeconds, remainingSeconds, cuts[{partId, title, field, beforeSeconds, afterSeconds}]}` をそのまま使う（mock は `wwwroot/live-buffer-proposal.js`。変更しない）。
- **含まない**：事前計画（Plan）の短縮可否UI（後続）。通知（WP25）。サーバー・保存モデル・`Program.cs`・`wwwroot`・Fixtureは変更しない（**UIだけの変更**。サーバーの承認API・提案の計算はPR④のまま）。

### 動作

- **表示と承認の一致**：送るのは `{operationId, expectedVersion, proposalToken}` の3項目だけ。`expectedVersion` は表示中のGETの `version`、`proposalToken` は表示中の `proposal.token` で、承認の直前に取り直さない（画面に出している案をそのまま承認する）。削減量・時刻は送らない（サーバーが再計算し、トークンが合わなければ409 `proposalChanged`）。トークンはGETの検証後にメモリの投影へ置くだけで、DOM・属性・URL・storage・consoleへは出さない。
- **ボタンの状態**：`cuts` が1件以上のときだけ有効。削る枠がない（noCuts。`cuts` が空）ときは無効にして「承認できる短縮案がありません。」を添える（遅れの有無は既存の空の文言）。編集中は「編集中は承認できません。」、記録・見積・承認の送信中や他のダイアログがあるときも無効（理由はボタン横の注記）。管理者の「参加者表示」・一般の参加者には短縮案も承認も出さない（応答にもトークンはない）。
- **成功**：応答（キー集合 `cuts`・`operationId`・`remainingSeconds`・`replayed`・`version`、`operationId` 一致、`version = expectedVersion + 1`、`cuts` の件数が送った案と同じで各要素が形・`field`（`prep`／`duration` だけ）・減少を満たす）を厳格に検証して初めて成功とする（形式違いの200は成功にしない）。トースト「表示中の短縮提案を当日見積へ反映しました」を出し、**画面は応答で更新せずGETを取り直す**（承認後の提案は残る遅れだけになり、削る枠はなくなる）。`replayed:true` も同じ成功扱い。
- **曲の演奏時間は短縮されない**：`cuts` の `field` は曲では `prep`（準備）、進行では `duration`（所要時間）だけ。表の「対象時間」は「準備」「進行」だけで、曲の演奏時間は案にも結果にも出ない。承認後も曲の `lengthSeconds`・`ProgressEstimates` の曲の `DurationSeconds`（NULL）は変わらない。
- **承認後も health は変わらない**：health は当初計画との比較だけで、承認（見積の更新）の効果を含めない。当初計画（`PlanJson`・`original`）も不変で、`latest` だけが前倒しされる（PR④の仕様どおり。実サーバーで確認）。
- **二重クリック・送信中**：送信中は即座に承認を無効にし、POSTは1回。進行の自動再取得も保留する。
- **失敗**（成功とは表示しない。承認は反映していない旨を添える）：
  - 409 `proposalChanged`：「短縮案が更新されました。…内容を確認してから、もう一度承認してください。」を出し、最新を取得して表示する。**自動再送しない**（利用者が新しい案を確認して押すと、最新のトークン・版・新しい operationId で送る）。
  - 409 `noCuts`／`versionChanged`／`notEventDay`／`progressStarted` など：それぞれ個別の文言で案内し、最新の状態を取得する（`operationId` の409だけは取得せず「もう一度お試しください」）。
  - 400・403・404・422・429：個別の日本語（404・422は最新を取得）。401は再ログインへ。
  - **結果不明**（通信失敗・503を含む5xx・形式違いの200・想定外の応答）：成功と表示せず、ボタンを「結果を確認する」にして、**同じ operationId・同じ内容**で利用者が押したときだけ再送する（自動再送しない。サーバーは冪等で、承認済みなら `replayed:true`。二重には適用されない）。結果不明の間に提案が変わって（承認済みで空になって）も、この再送は押せる。
- **残さないもの**：トークン・operationId・partId・時刻を端末ストレージ・URL・console・`window.name`・DOM属性へ残さない。「（模擬）」・デモ日時帯・ReadyLead・FixedAt の注記・通知は出さない。demo配置は製品APIを呼ばない。

### 検査

- `scripts/progress-shortening-browser.cjs`（`SEM_FOCUSED_PROGRESS_SHORTENING=1 node scripts/product-authentication-browser.cjs`。CIは `acceptance-browser-progress` の専用step（timeout 3分）。ローカルの実測は約30秒（承認API＝ユーザー別10回/分に当てないよう、実サーバーへ届いた分を数えて待つ））。実製品ホスト・合成DB・仮想認証器。開催日は「JSTの今日」でシードし、JST 0時の前後90秒は待つ。
  - 実サーバー：提案の表示（遅れ・吸収可能・残る遅れ・対象パート表が投影と一致）、承認（トークン・版を表示どおりに送る・送る項目は3つだけ）、DB（`ProgressEstimates` に削る枠が反映・曲の `DurationSeconds` はNULL・`ShorteningOperations(Approve)` 1件・運営版+1）、**演奏時間・当初計画（`PlanJson`・`original`）の不変・healthの不変**、承認後は空の提案（削る枠なし）。二重クリックでPOST1回。
  - 実サーバーの409：古いトークン（版は最新）→ `proposalChanged`・別セッションが先に見積を変更 → `versionChanged`・削る枠がない表示を差し替えて承認 → `noCuts`。いずれも案内して最新を取得し、自動再送せず、承認は保存されない。そのあと最新の案を確認して押すと承認できる。
  - 結果不明（500／502／503／形式違いの200／JSONでない200／別の操作IDを返す200／通信失敗）はすべて「結果を確認する」になり、再送は同じ operationId・同じ内容（要求が届かなかったときは `replayed:false` で1回だけ適用、承認済みで応答だけ失われたときは `replayed:true` で二重適用なし）。結果不明の間も操作ID・トークンはDOM・URL・storage・consoleに残らない。
  - 失敗の注入（400・403・429・409 `operationId` は押し直せる、404・422・409 `proposalChanged`／`noCuts`／`versionChanged`／`notEventDay`／`progressStarted`／未知のcode は案内＋取り直し、401は再ログイン）。
  - 編集中・他のダイアログ中は無効、管理者の参加者表示・一般の参加者（非管理者）には出ず応答にもトークンがない。幅390／1440で収まる。画面の書込みはすべて `POST …/progress/shortening/approve`（クエリなし・3項目だけ）、demoは製品APIを呼ばない、ページ例外・CSP違反なし。
- PR⑦の `scripts/progress-admin-browser.cjs` は、承認が有効になったことに合わせて更新した（削る枠がなければ無効＋案内、あれば有効）。
- 静的検査：`scripts/authentication-source-checks.py` の「WP20 PR⑩」ブロック（POSTは `progress/shortening/approve` の1本・送る項目は3つで時刻・削減量なし・応答の厳格検証・各409／400／401／403／404／422／429／503の文言・二重送信と結果不明の再送・storage／console／属性への非残存）と `scripts/browser-ci-checks.py`（専用step・3分・progressジョブにだけ置く）。

### 確認できていないこと

- ローカルの実ブラウザー検査（合成データ）まで。CI・実機・複数端末の同時操作・実volume・公開環境・人の受入は**未確認**。
- 開催日（JSTの今日）に実時間で進めた検査であり、日付をまたぐ操作や、開催日外の409 `notEventDay` の実サーバーでの再現はUIの検査では行っていない（応答の注入で文言だけ確認。サーバー側はPR④の検査）。

### WP20のUIの完結

⑥〜⑩で、当日進行のUI（参加者表示・管理者表示・記録・当日見積・短縮案の承認）はすべて製品APIへ接続した。以降に残るのは、事前計画（Plan）の短縮可否UI、通知（WP25）、実機・公開環境・人の受入（いずれも未確認）。静的ページ（イベント詳細）の `#detail-scope`・`#timetable-scope` の注記には「当日進行はまだ接続していません」「実績／見積／短縮は未接続」という古い表記が残っているが、固定の注記文言で多くのブラウザー検査が参照するため本PRでは変えない（後続で注記の更新を検討する）。

### 暫定値・仮判断（要確認）

1. 承認の直前にGETを取り直さず、画面に出している案のトークン・版をそのまま送る（古ければサーバーが409で止める）。
2. 結果不明の再送は、提案が変わっても（承認済みで空になっても）押せる。内容を変える場合は、結果を確認してから新しい案を承認する。
3. 入口は `canRecord`（操作期間）では絞らず、期間外はサーバーの409 `notEventDay` の案内にする（見積と同じ）。
4. 承認の成功後に残る遅れは、再取得した提案の「残る遅れ」として表示する（承認で消えたとは表示しない）。

## 当日進行のタブ分離（QTD1。UIのみ）

要件の2026-12-16の決定（当日進行は参加者向け・管理者向けの別タブ）に合わせ、管理者の「参加者表示／管理者表示」の切替ボタン（`.progress-perspective`・`data-progress-view`）をなくし、タブで分ける。サーバー・API・保存モデルは変えない。上の PR⑥〜⑩ の「切替」「参加者表示」の記述は、この節で置き換える。

- **タブ**：応答が `view:"manager"` の人だけ、「当日進行」（`data-ops-tab="progress"`）の直後に「当日進行（管理）」（`data-ops-tab="progress-admin"`）を足す。参加者の応答には管理のタブを出さない（出ていれば取り除き、管理のタブを選んでいたときは「当日進行」へ戻す）。
- **表示**：「当日進行」は管理者にも参加者投影だけ（記録・見積・短縮案の操作なし）。「当日進行（管理）」は従来の管理者表示（記録・当日見積・短縮案の承認）。既定の選択は「当日進行」（以前の既定は管理者表示）。
- **パネル**：2つのタブは同じ `[data-ops-pane="progress"]` を共有する（`aria-controls` は同じ。選ぶと `aria-labelledby` を選んだタブへ付け替える）。選択はメモリだけ。矢印キー・Home／Endは、管理者では6つのタブ（概要・参加者・当日進行・当日進行（管理）・参加者への通知・監査）を巡回する。
- **検査**：`progress-participant`／`-admin`／`-record`／`-estimate`／`-shortening` の5本を、切替ボタンの操作からタブの操作へ書き換えた（ローカルで5本とも成功。CIは未実施）。
