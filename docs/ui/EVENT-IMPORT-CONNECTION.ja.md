# タイムテーブル取込（WP21 PR①：プレビューAPI）

要件F05の取込。**PR①（サーバーのプレビューAPIと合成検査）は ProductUI・固定mock171資産・保存モデル（migration）・`Program.cs` を変更していない。** 反映（保存）はPR②（下記。サーバーのみ）、UI接続（CSV）はPR③（末尾の節）。権限・流量制限・境界の流儀は [タイムテーブル編集](EVENT-TIMETABLE-CONNECTION.ja.md)、取込の元仕様は採用mockの `enhancements.js`（`importRows`／`importForm`）・`domain.js`（`importGuard`）。

## 範囲

- **含む**：貼付けたCSV文字列を解析し、「追加する行／スキップする行／エラー行」と「全体を反映できるか（`applicable`）」を返す。**サーバーに状態を持たず、DBへ1行も書かない**（Auditsも書かない）。
- **含まない**：反映（PR②）、UI（PR③）、**URLからの取込（PR①の時点では保留。外向きHTTPは入れなかった。後の「PR④：公開Spreadsheet URL取込」で追加）**、`EventImportOperations`（A7。使わない）、ファイルの文字コード判定（クライアント側。PR③）。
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


## PR②：取込の反映（保存APIへのimport）

**サーバーのみ**（ProductUI・固定mock171資産・保存モデル〔新migrationなし〕・`Program.cs` は変更していない）。新しいエンドポイントは作らず、既存の `POST /api/ui/events/{id}/timetable`（全件置換保存）に**省略可能な** `import` を足した。

- 要求：`import: { keys: [...] }`。`keys` は本文 `rows` の**新規行（`key` で指す行）のうち取込由来の行**のkey。取込行の中身は通常の新規行と同じ形で、プレビュー（PR①）の `add` をクライアントが `rows` へ載せる想定（サーバーは取込のCSVを受け取らない）。`import` が無い保存の挙動・応答・冪等キーは従来どおり。**応答の形は変えない**（`import` の有無で同じ）。
- 処理順（`BEGIN IMMEDIATE` の1トランザクション）：セッション・権限の再確認（404は同一本文）→ 冪等キー照合（要求の正規形へ**import がある場合だけ**ソート済み keys を含める。import の有無・keys が違う再送は409 `operationId`）→ 409 `progressStarted` → **import があるときだけ** `EventImportEligibility.CheckAsync`（409 `importNotAllowed`＋`reason`＝`phase`｜`history`）→ 422 → 版照合（409 `timetableVersion`）→ 入力検査 → 既存の反映 → 監査 → コミット。途中失敗は全体ロールバック（500・固定文言）。資格の判定が書込みトランザクションの中にあるため、保存の直前にフェーズが変わった場合も、保存と資格が同じ時点の状態で直列化される。
- 入力検査（400）：`import` の形（`keys` だけ・文字列・key書式）は `import`。`keys` が1〜300個・重複なし・すべて本文の新規行のkey、取込行の書式（U+FFFD・制御文字・孤立サロゲートなし、曲の演奏1〜86400秒、準備0〜86400秒、パート64個以下、進行行に曲名以外の曲用項目なし）違反は `import`。取込行が**残す既存行**（反映後の値）や他の取込行と重複（曲＝曲名＋アーティスト、進行＝名前）は `import-duplicate`。削除する既存行との同名は重複にしない。取込行も、通常の保存検査（曲名200字・パート定義の存在・全体300行・計算可能など）をすべて通す。
- 既存行は変更しない。割当・受付履歴は消さない（資格の履歴判定に加え、既存の `registered-part`／`registered-song` の409も残る）。
- 監査：既存の行ごとの `TimePartAdded` に加え、`TimePartsImported` を1行（`EntityId`＝イベントID。曲名・時間・keyは書かない。保存の先頭行の `Detail`〔N04第5段階〕に「取込N件」を含む件数の要約だけを書く）。監査ログの表示名は「タイムパート取込」。
- 400／409のエラー応答に入力値・条件の詳細を出さない（固定コードと `reason` のみ）。`HttpClient`・`ILogger`・`Console` は使わない。
- 検査：`tests/Sem.EventAdmin.Checks/ImportChecks.cs` の `RunApplyAsync`（合成データ・一時SQLite・実HTTP経路）。資格なし（phase／history）で全テーブルのハッシュ不変、成功時の `TimeParts`／`Songs`／`SongParts`・既存行不変・版の前進・監査、import無しの従来動作、冪等、版409、progressStarted優先、keys・取込行の不正、重複、フェーズ変更との直列化（書込みロック保持中に保存を開始）、トリガー注入のロールバック、20並列で成功1件、非担当・一般利用者の同一404、ログに入力値なし。静的検査は `scripts/authentication-source-checks.py`（import があるときだけ資格関数・順序・外向き通信なし・新エンドポイントなし）。demoには登録されない（既存の `MapSemEventTimetable` 経由のまま）。
- 実施範囲：**ローカルの合成検査まで**。CI・実機・公開応答・人の受入は未確認。UI接続（PR③）・URL取込（保留）は未着手。

### 仮判断（PR②）

- B1 取込行のkeyは、サーバーが `import.keys` で「取込由来」と受けるだけで、取込行の内容がプレビューと一致しているかは検証しない（保存の入力検査と資格で守る）。
- B2 `import` の `keys` が資格より先に検査されるのは形（型・key書式）だけで、件数・重複・本文との対応は資格（409）の後に検査する。
- B3 `registered-part`／`registered-song` は、資格を満たす（割当なし）状態では通常起こらないため、取込付き保存の検査では再現していない（既存の保存検査が担保）。


## PR③：UI接続（CSV）

**UIだけの変更**（`ProductUI/event-view.js`・`authentication.js`）。固定mock171資産・保存モデル〔新migrationなし〕・API・`Program.cs` は変更していない。新しいJSファイルは作らない。**URL（Google Spreadsheet）取込は保留**で、mockの `details`（`#sheet-url`・`#fetch-sheet`）はUIに出さない（製品の実動作に見せない）。

- **入口**：タイムテーブル編集の「↓ インポート」。編集mode中で、フェーズが**保存済み・下書きともに非表示**のときだけ有効（フェーズの下書きを手動の非表示にした場合は有効、自動のまま下書きが変わっているときは保存後の判定が分からないため無効）。資格（受付に入った履歴など）はクライアントでは判定せず、プレビュー押下時の409 `importNotAllowed` の `reason` で表示する（`phase`＝非表示へ戻せば可、`history`＝取込不可）。閲覧mode・非担当・一般利用者・demoには入口がない。
- **モーダル**（mockの最終DOM）：見出し「未登録データを追加インポート」、サンプルCSV（既存の `/sample-import.csv` へのリンク。補助）、CSVファイル（`.csv`、1MB以下）、貼付け欄、`#parse-import`「検証・プレビュー」、`#import-preview` の表（行／曲・進行名／結果）、送信「下書きへ追加」。結果の文言はmockと同じ（追加／スキップ：既存・重複／スキップ：担当者情報あり／エラー：理由）。エラー理由は固定の文言だけで、CSVの値は出さない。
- **入力**：ファイルは1MiB超でエラー、`TextDecoder('utf-8',{fatal:true})` で読み、失敗時は「CSV UTF-8 形式で保存し直してください」。貼付けも UTF-8で1MiB超は送らない。入力（ファイル／貼付）を変えるとプレビュー結果を無効化して送信を無効にする。
- **プレビュー**：`POST .../timetable/import/preview` へ `{csv}` だけを送る（二重クリックでも1回。送信中は入力・ボタンを無効化）。応答はキー集合・型・パートIDを厳密に検査し、形式違いの200は成功にしない。`timetableVersion` が編集中の版と違えば採用せず、「最新を取得して重ねてから取り直す」を案内する。400（`csv`／`header`／`rows`／`size`／`encoding`）・401（再ログイン）・403・404・409（`progressStarted`／`importNotAllowed`）・422・429・500・通信失敗は固定の文言で表示する（再試行は利用者の操作。プレビューは何も書かない）。
- **下書きへ追加**：エラー行が0件・追加1件以上・`applicable:true`・（下書きの行数＋追加）が300以下のときだけ有効。追加候補は、**下書き内の既存・新規行とも重複判定し直し**（曲＝曲名＋アーティスト、進行＝名前。該当は「スキップ：既存・重複」）、残った行を `key:'imp-'+UUID`・Prepはnull（既定継承）の新規行として下書きの末尾へ足す。POSTせず、保存は編集barの「変更を保存」。
- **保存**：取込行（`imp` の印のある新規行）の key を `import.keys` として、**既存の** `POST .../timetable` の本文へ付ける（取込行が無い・全部削除・キャンセルなら付けない。保存に成功すると印は消え、次の保存には付かない）。取込行を含み、フェーズ下書きが非表示以外（または判定不能）のときは何も送らず「インポートを含む編集は非表示フェーズで保存してください」を表示する。409 `importNotAllowed`（`phase`／`history`）・409 `progressStarted`・400 `import`／`import-duplicate` は下書きを保ったまま理由を表示する。途中失敗（保存済み／未保存）・409 `timetableVersion`・結果不明の同operationId再送は既存の流儀（概要→フェーズ→タイムテーブルの順・二重には保存されない）。Web Storageは使わない。
- **検査**：`scripts/event-import-browser.cjs`（`SEM_FOCUSED_EVENT_IMPORT=1`。実製品ホスト・合成DB・仮想認証器。CIは `acceptance-browser-events` の専用step〔個別上限3分〕）。入口の有効／無効、モーダルの骨格と検証・プレビュー表の固定mockとの一致（390／1440）、貼付け・ファイル（UTF-8／非UTF-8／1MiB超）、add／skip／error、エラーで送信不可、下書きへ追加でPOSTなし・DB不変、保存後の `TimeParts`／`Songs`／`SongParts`／`Audits`（`TimePartAdded`＋`TimePartsImported`・内容なし）、取込行の削除で keys から外れる、非表示以外のフェーズ下書きの保存ブロック、実サーバーの資格409（phase／history）、各エラー注入、結果不明の再送、300行上限、入力値がURL／console／Web Storage／キャンセル後のDOMに残らないこと、非担当・一般利用者に入口がないこと、demoに新APIがないこと。静的検査は `scripts/authentication-source-checks.py`（送信先はプレビューと既存の保存の2つだけ・端末保存なし・二重送信防止・成功表示の条件・URL取込なし）と `scripts/browser-ci-checks.py`（専用stepの契約）。
- **実施範囲と未確認**：ローカルの合成検査まで。**CI・実機・公開応答・人の受入（実機の狭幅・キーボード・読み上げ・ファイル選択など）は未確認**。URL取込は保留（未着手）。

### 仮判断（PR③）

- C1 自動フェーズのまま下書きが変わっている間は、保存後の有効フェーズが分からないため、取込の入口を無効にし、取込行の保存もブロックする（手動で非表示を選べば可）。
- C2 プレビューの `timetableVersion` が編集中の版（`base`）と違うときは、結果を採用しない（他の操作で更新された状態の上に取込行を載せない）。
- C3 下書き内の重複は、サーバーが返す「追加」を下書きの行と見直して「スキップ：既存・重複」に変える（サーバー側の重複判定は保存済みの行だけが対象）。
- C4 取込行は通常の新規行として編集・削除できる。編集しても取込行の印は残り、保存時の `import.keys` に含める（サーバーはプレビューとの一致を検証しない。B1）。
- C5 サンプルCSVはmockの `sample-import.csv`（相対リンク）ではなく `/sample-import.csv`（既存資産への絶対パス）にした。


## PR④：公開Spreadsheet URL取込（T42。サーバーが初めて外向き通信を持つ）

**API＋UIを1PRで接続**（新migrationなし・固定mock171資産・`Program.cs` は変更していない）。CSVの解析・プレビュー・反映は既存のまま再利用し、**CSVの入手経路だけ**を足した。

- **API**：`POST /api/ui/events/{id}/timetable/import/sheet-preview`、本文 `{ "url": "<文字列>" }` だけ（8KiB・余分な項目は400 `body`）。応答200は `import/preview` と同じ形。境界・Origin・CSRF・`no-store`・クエリ400は同じ。流量はIP別が既存、ユーザー別が `SheetImportUserPermitLimit`（既定6/分。外向き通信を伴うためCSVより低い）。
- **処理順**：401／権限404（非担当・不明は同じ本文）→ 形式400（`body`・`url`）→ **無効なら409 `sheetUnavailable`** → 進行開始409／取込資格409（`PreflightAsync`。**資格がなければ外向き通信しない**。DBのスナップショットは通信の前に閉じる）→ 取得（失敗は **502 `sheetFetch`**、`reason`＝`notPublic`｜`tooLarge`｜`notCsv`｜`unreachable`）→ CSVと同じ文字検査（400 `encoding`）→ 解析・プレビュー（資格は解析時に再確認）。
- **既定は無効**：`EventAdminOptions.SheetImportEnabled`（環境変数 `SEM_SHEET_IMPORT=1` で運用者が明示。未設定なら常に409 `sheetUnavailable`）。外向きHTTPS（docs.google.com:443）を許す配置でだけ有効にする。
- **無効のときは欄を隠す（QRQ17＝A）**：取込モーダルを開くと `GET /api/ui/events/{id}/timetable/import/options`（権限は取込と同じ。401／404。クエリ・本文は400。読取の窓 `sem-event-read`）で `{ "sheetImportEnabled": bool }` だけを読み、`false` のときは「Google Spreadsheetから読み込む」の欄（`#sheet-import`）を隠してCSVだけを出す。読めなかったとき（通信失敗・形式違い）は隠さず、送ったときの409の案内に任せる。有効になる条件は、運用者が環境変数 `SEM_SHEET_IMPORT=1` を設定したときだけ（上の「既定は無効」。切替は `scripts/ops/sheet-import-switch.sh`）。
- **SSRF対策**（`Runtime/EventTimetableSheetFetcher.cs`。外向き通信はこの1ファイルと既存の `HttpPushSender` だけ）：
  1. 利用者のURLは検査だけに使う：https・ホストが `docs.google.com` の完全一致・既定ポート・userinfoなし・パスが `/spreadsheets/d/{ID(20〜100字の英数-_)}` ・gidは数字だけ（#でも?でも可。複数は不可）・2000字以下・制御文字なし。
  2. 取得先は**IDとgidだけから**組み立てる：`https://docs.google.com/spreadsheets/d/{ID}/export?format=csv[&gid=N]`。利用者の文字列をそのまま送らない。
  3. リダイレクトは自動では追わず、**手動で最大3回**、許可ホスト（https・既定ポート・userinfoなし・IPリテラルなし・`docs.google.com` の完全一致、または `.googleusercontent.com` 配下）へだけ追う。それ以外（ログイン画面など）は「公開されていない」扱い。各接続でアドレス検査を行う。プロキシ・Cookie不使用、接続5秒・全体10秒。
  4. 接続時にDNS解決結果を検査し、ループバック・プライベート・リンクローカル等へは接続しない（`ProductionPushEndpointPolicy` と同じ規則）。
  5. 応答は 200・`text/csv`・1MiB以下・UTF-8だけ（超過・別の型・不正な文字コードは拒否）。読み取りは上限+1バイトで打ち切る。
  6. URL・ID・本文はエラー・ログ・応答へ出さない（固定語と固定文言だけ）。DBへは書かず、監査も書かない（CSVのプレビューと同じ）。
- **UI**（`ProductUI/event-view.js`）：モーダルのmockと同じ位置の `details`「Google Spreadsheetから読み込む」（`#sheet-url`・`#fetch-sheet`）。**ブラウザーはGoogleへ接続しない**（`fetch`・`new URL` を使わない）。URLだけを `sheet-preview` へ送り、サーバーが返すプレビューをCSVと同じ表に出す。以後の「下書きへ追加」「変更を保存」はCSVと同じ。クライアント側でもdocs.google.comのURL以外は送らない。URLを変える・入力を変えるとプレビューを無効化する。409 `sheetUnavailable`・502の各 `reason`・400 `url` は固定の文言で案内する。取得したCSVはブラウザーへ返らない。
- **検査**：`tests/Sem.EventAdmin.Checks/SheetImportChecks.cs`（URL検査の許可・拒否、取得先の組立、内部アドレス拒否、偽ハンドラーでの応答の扱い〔3xx／401／403／404／5xx／text/html／不正UTF-8／1MiB超・ちょうど1MiB／通信失敗〕、偽の取得口でのAPI〔権限・順序・取得しない条件・400／409／502・全テーブル指紋でDB不変・IDを返さない・流量〕）。ブラウザー：`scripts/event-import-browser.cjs` の7b（実サーバーの409、注入の502／400／不正200／成功、Googleへ接続しない・URLがconsole・リクエストURLに出ない）。静的検査：`scripts/authentication-source-checks.py`（取得口は1ファイル・リダイレクトは許可ホストへ最大3回・アドレス検査・docs.google.com固定・既定無効・資格→取得の順・ブラウザーは直接通信しない）。
- **未確認**：**実際のGoogleへの接続**（実機・実環境。取得先（export）の応答とリダイレクトの有無、時間・数値セルの書式、公開／非公開の判定は未確認）、CI、公開応答、人の受入、配置先の外向き通信可否。このため既定は無効で、運用者が確認してから `SEM_SHEET_IMPORT=1` にする。ウェブ公開リンク（`/d/e/…`）・共有ドライブ・Googleログインが必要なシートは対象外。

### 仮判断（PR④）

- D1 取得は `export?format=csv`。公式の記述で、リダイレクトの有無（`*.googleusercontent.com` への307の可否）を確認できなかったため、許可ホストへの手動リダイレクト追従で両方に備える（実Googleでの確認は未実施）。gviz（`tq?tqx=out:csv`）は列ラベルが欠ける報告があるため採らない。
- D2 1行目はヘッダー行として扱う（CSVの仕様どおり）。
- D3 既定は無効（運用者が環境変数で明示）。UIは常に入口を出し、無効なら409の案内を出す（有効かどうかを事前に問い合わせるAPIは作らない）。
- D4 ユーザー別の流量は6/分（暫定）。

### 実機での有効化・確認（PR④）

NASのホストで、`scripts/ops/sheet-import-switch.sh`（検査：`sheet_import_switch_checks.py`）を使う。既定は確認だけ（設定の有無・稼働中のコンテナの状態・コンテナから `docs.google.com:443` への名前解決とTCP接続）。`--enable` は更新役の設定の最初のcomposeファイルの `environment` に `SEM_SHEET_IMPORT=1` だけを足し、`--disable` は消す。どちらも、更新の最中なら待つ／更新役を一時停止（元から停止中なら停止のまま）／設定を退避／SEMのコンテナだけを作り直す／準備完了と変数の有無を確認／失敗なら退避へ戻す（`remove-mail-env.sh` と同じ流儀）。疎通の確認はコンテナ内の `bash` の `/dev/tcp` だけを使い、データは送らない（イメージは `aspnet` で bash を含む前提。未確認）。
