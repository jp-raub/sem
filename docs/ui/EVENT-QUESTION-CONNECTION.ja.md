# 担当管理者によるイベント設問の管理（WP13 PR①：サーバーAPI／PR②：UI接続）

要件F07。台帳の完了条件：回答が参照している設問を無断で削除しない。停止・改名しても過去の回答を残す。集計の公開と本文の公開は互いに独立させ、新規の設問は非公開で始める。**PR①（サーバーAPIと合成検査）は ProductUI・固定mock171資産・保存モデル（migration）を変更していない。採用mockの設問編集UIへの接続はPR②で、末尾の「UI接続（WP13 PR②）」に記す（APIの挙動は変えていない）。プロフィール設問（`ProfileQuestions`）は別PR。**

## 範囲

- **含む**：イベント設問（`EventQuestions`）の追加・編集（質問文・必須・使用停止・集計の公開・本文の公開）・並び替え・論理削除を、全件置換の1要求で原子的に確定する。
- **含まない**：回答の入力・保存・公開集計の即時更新（WP17）、担当管理者の割当（WP14）、プロフィール設問。回答一覧（管理者のみ）は別PRで接続した（[EVENT-ANSWER-LIST-CONNECTION](EVENT-ANSWER-LIST-CONNECTION.ja.md)。この文書の編集用取得・保存APIは回答の値・回答者を扱わないまま）。回答（`EventQuestionAnswers`）・概要・フェーズ・タイムテーブル・担当管理者・`SessionEvent.RowVersion` には書かない。
- 既存の保存モデルだけを使う（新migrationなし。77型・43 migrationのまま）：`EventQuestions(Id, EventId, Text, Type, Required, Disabled, Public, PublicText, SortOrder, DeletedAt)`（`RowVersion` なし。CHECK：`Type IN ('YesNo','Text')`・`length(Text)` 1〜200・`PublicText=0 OR (Type='Text' AND Public=1)`）。回答側のFKはRestrict。
- 新規 `Runtime/EventQuestionEditService.cs`・`EventQuestionEditEndpoints.cs`。サービスは `AddSemEventAdmin()`（`EventCreationEndpoints.cs`。`EventAdminOptions.QuestionSaveUserPermitLimit` 既定30）、エンドポイントは `MapSemEventOverview()` の中から `MapSemEventQuestions()` で登録する（実認証モードだけ。demoには存在しない）。`Program.cs` は変更しない。

## API（実認証モードだけ）

### `GET /api/ui/events/{id}/questions/editor`
読取用の流量制限（`EventDetailEndpoints.ReadPolicy`）・no-store・クエリ／本文は400。応答 `{questionVersion, questions:[{id, text, type, required, disabled, public, publicText, hasAnswers}]}`。削除済みは含めず、並びは `SortOrder`（同値は Id）。**回答の値・回答者は返さない**。`hasAnswers` は削除ボタンの事前判定用で、回答の行が1件以上（`Value` が null の行も含める）。

### `POST /api/ui/events/{id}/questions`
共通のPOST境界（`JsonPostBoundary`：CSRF・Origin・Content-Type・本文32KiB）＋ `EventCreationEndpoints.Policy`（IP別）＋ユーザー別 `QuestionSaveUserPermitLimit`。本文：

```json
{"operationId":"<GUID>","expectedVersion":"<hex64>",
 "questions":[{"id":"<既存ID>|null","text":"…","type":"YesNo|Text","required":false,"disabled":false,"public":false,"publicText":false}],
 "deleted":["<設問ID>"]}
```

キーは厳密に照合し、余分・重複・欠落・型違いは400。応答200は編集用読取と同じ形。新規は `id:null`（Idはサーバーが生成。クライアントからIDを受けない）。

### 検査と暫定値（400。項目別の固定コードだけを返し、入力値は返さない）

| code | 内容 |
|---|---|
| `body`／`questions`／`deleted` | 構造（余分・重複・欠落・型違い・孤立サロゲート）。`deleted` は200件まで・重複不可 |
| `operationId`／`expectedVersion` | GUID（空GUID不可）／hex64 |
| `text` | trim後1〜200字。制御文字・改行・孤立サロゲートは不可。**重複は拒否しない**（mockが検査していない。仮判断） |
| `type` | `YesNo`／`Text`。**既存IDの種類が保存値と違えば400**（作成後の形式変更は不可） |
| `required`／`disabled`／`public`／`publicText` | 真偽値のみ |
| `publicText` | `true` は `type=Text` かつ `public=true` のときだけ（DBのCHECKと同じ条件） |
| `count` | 生きている設問は50件まで（0件可） |
| `questionId` | 不明・他イベントのID・削除済みIDの復活・重複・`questions` と `deleted` の両方にある・**`questions` にも `deleted` にも無い既存ID** |

**削除は明示する**：「一覧から消し忘れた」を削除として扱わない（`questionId` で拒否）。全件を消すときも `deleted` に挙げる。

## 権限（毎回DB。claimを信用しない）

通常セッション（限定Cookieは403）を毎回DBで再確認（有効・メール確認済み・SecurityStamp・失効）し、全体管理者（`IsAdmin`）または当該イベントの担当管理者（`EventAdmins`）だけが使える。**対象なし・担当外は区別せず同じ本文の404**。権限確認は入力検査（400）より先で、書込みでは同じトランザクション内で再確認する。

## 版：`questionVersion`

そのイベントの全行（削除済みも含む・Id順）の正規形（Id・Text・Type・Required・Disabled・Public・PublicText・SortOrder・DeletedAt）の SHA-256（hex64）。**概要の版・`SessionEvent.RowVersion` は動かさない**（保存チェーンの中で互いに409を起こさない）。競合は409 `questionVersion` ＋ `currentVersion`。内容ハッシュなので、同じ内容へ戻れば同じ版に戻る（その状態に対する保存は安全）。追加→論理削除→再作成は、削除済みの行も含むため同じ表示でも版が戻らない。

## 保存の手順（BEGIN IMMEDIATE・1トランザクション）

流量 → 権限 → 入力の解析（400）→ BEGIN IMMEDIATE → セッション・権限の再確認 → 冪等照合 → 版照合（409）→ Idの突き合わせ（400）→ **回答の参照確認（409）** → 反映（行数を確認）→ Audits → コミット。途中失敗は全体ロールバック（固定文言の500。例外本文・入力値を返さない）。

### 回答の保護
- 削除は、回答の行が1件以上ある設問を **409 `questionAnswered`** で拒否する（BEGIN IMMEDIATE内で判定。1件でも含まれれば全体を拒否し、他の設問も削除しない）。更新条件にも「回答の行が無い」を含める（二重の防御）。回答が無い設問だけ `DeletedAt` で論理削除する（物理削除しない。復活は400）。
- **停止（`Disabled`）・改名・公開設定の変更では回答テーブルに一切書かない**。回答の値は読まない（存在判定は `QuestionId` 列だけ）。
- 停止すると、既存の `PublicAnswerProjection`（`!Disabled && Public`）が次の再取得から隠す。再開すれば戻る。読取側の変更はない。
- 形式の変更を禁じる理由：`YesNo` の設問へ YES/NO 以外の回答が残ると `ProfileEditService`／`ProfilePublicProjection` が不正扱いにするため。「使用停止して新しい設問を追加」で代替する。
- 集計の公開（`Public`）と本文の公開（`PublicText`）は独立した項目で、新規は両方 false で始まる。本文の公開は集計の公開が前提（CHECK）。

### 並び順
配列の順番がそのまま `SortOrder` 0..n-1。生き残る既存設問の相対順が変わらず新規も無い保存では、`SortOrder` を書き換えない（記録の無い版の変化を作らない）。論理削除した行は値を残す。

## 冪等とAudits

- `Audits.Id = "evq:" + H(actor|eventId|operationId) + ":" + H(要求の正規形)`（複数行は `#n`）。既存の接頭辞（`evc`・`evp`・`evt`・`evs`）と衝突しない。長さは `evq:`＋32＋`:`＋32＋`#n` で約75字（検査で80字以内を確認）。
- 再送（同じ操作者・イベント・operationId・同じ内容）は200で現在の状態を返す。同一operationIdで内容違いは409 `operationId`。**変更が無い保存は版も監査も書かず200**。先頭の1行だけに `Detail`（N04）として件数と種別の要約を書く（例「設問 追加2・編集1・使用停止1・再開1・公開設定変更1・削除1；並べ替え」。**設問の本文・選択肢の値・回答は書かない**。全体1000字以内。冪等再送でDetailは増えない）。タイムテーブル保存・設問保存・管理者による登録解除／観覧申込み削除はDetail記録済み。未記録の操作（インポート・コメント削除・プリセット・プロフィール設問・イベント作成等）は後続（N04全体は未完成）。
- Action：`EventQuestionUpdated`（追加・改名・必須の変更）／`EventQuestionEnabledChanged`（Disabled）／`EventQuestionMoved`（並び替え。EntityId＝イベントID）／`EventQuestionDeleted`／`EventQuestionVisibilityChanged`（Public）／`EventQuestionBodyVisibilityChanged`（PublicText）。EntityId＝設問Id。**質問文などの内容は書かない**。新規は `Updated` に加え、既定でない項目（停止・公開）だけ追加で1行ずつ。

## 仮判断（未決・暫定）

形式変更不可・削除は明示・回答参照ありは409・重複許可・件数50・質問文200字・版は内容ハッシュ・回答一覧は別PR（接続済み。EVENT-ANSWER-LIST-CONNECTION）・プロフィール設問は別PR。いずれも要件の確定で変わりうる。

## 検査

`tests/Sem.EventAdmin.Checks/QuestionChecks.cs`（実HTTP経路・合成DB・偽の時計。`Sem.EventAdmin.Checks` に載り、CI は既存の `integration-checks-dotnet`）。静的検査は `scripts/authentication-source-checks.py`。ブラウザー検査・UI接続はPR②（末尾）で行った。**未実施**：実DB・実機・人の受入。

## UI接続（WP13 PR②）

採用mockの最終DOM（`domain.js`・`completion.js`・`ux-complete.js`・`management.js` の編集時の「イベント設問」区画：「＋ 設問を追加」・設問ごとの「編集」「使用停止／再開」「↑」「↓」「削除」・「回答一覧（管理者のみ）」、追加／編集モーダルの質問文・回答形式・必須回答・回答数と回答者の公開・自由記述の回答本文の公開）の形を製品側（`ProductUI/event-view.js`、モーダルの配線は `authentication.js`）で描画する。固定mock171資産・PR①のAPI・保存モデルは変更していない。新しいJSファイルは作っていない。担当管理者または全体管理者の編集modeにだけ出る（概要・フェーズ・タイムテーブルの編集と同じ条件。非担当・一般利用者・権限の外れた管理者には編集入口も区画も出ない）。

- **接続する操作**（mockにあるものだけ）：追加（質問文・回答形式。既定は YES/NO・任意・集計も本文も非公開）、改名、必須（`Required`）、使用停止／再開（`Disabled`）、集計の公開（`Public`）、本文の公開（`PublicText`。**自由記述かつ集計公開のときだけ有効**。条件を外れる操作〔形式をYES/NOへ、集計の公開を外す〕では連動して無効＋OFFになる）、並べ替え（↑↓）、削除。**作成後の形式変更は不可**（既存設問の形式の選択欄は無効。サーバーも400 `type`）。**回答がある設問（`hasAnswers:true`。値のない回答の行も含む）は削除ボタンを無効にし、使用停止を案内する**（サーバーも409 `questionAnswered`）。
- **回答一覧（管理者のみ）は後続PRで接続した**：区画内の「回答一覧（管理者のみ）」へ、手動の「最新を取得」で製品API（`GET .../questions/answers`）の結果を表示する（契約は [EVENT-ANSWER-LIST-CONNECTION](EVENT-ANSWER-LIST-CONNECTION.ja.md)。この文書のPR②当時は「未接続」と明示していた）。設問の編集用取得・保存（この文書のAPI）は引き続き回答の値・回答者を取得も表示もしない。
- **この文書の範囲外（その後に接続済み）**：回答の入力・公開集計の即時更新（WP17 PR②。[EVENT-ANSWER-COMMENT-CONNECTION](EVENT-ANSWER-COMMENT-CONNECTION.ja.md)）、担当管理者の割当（WP14 PR②。[EVENT-ADMIN-ASSIGN-CONNECTION](EVENT-ADMIN-ASSIGN-CONNECTION.ja.md)）、プロフィール設問（WP13 PR③④。[PROFILE-QUESTION-CONNECTION](PROFILE-QUESTION-CONNECTION.ja.md)）。
- **表示**：編集modeに入ると `GET /api/ui/events/{id}/questions/editor`（PR①）の値で区画を描画する（取得中・失敗は区画の見出しの下に表示し、再読み込みで復帰できる。形式の正しくない応答は「編集を開けません」と表示して入口を出さない）。区画は採用mockと同じく、タイムテーブル・コメントの後（編集modeの左カラムの末尾）に置く。質問文はすべて文字として表示し、HTMLとして実行しない。localStorage・sessionStorageは使わない。
- **下書き**：操作はすべてメモリ上の下書き（保存しない）。下書きは「削除しない既存設問全件＋新規（`id:null`）の保存後の並び」と「削除する既存設問のID」で持ち、保存本文（PR①のAPI）へそのまま変換する（新規のIDはサーバーが作る）。モーダルの検査は項目別の固定文言（質問文 trim後1〜200字・制御文字不可、設問は50件まで）で、入力値をエコーしない。モーダルを閉じても反映済みの下書きは残り、編集barのキャンセル・画面移動・再読込・失効では破棄する。未保存の新規は「新規（未保存）」と表示する。
- **保存の順序**：編集barの「変更を保存」で、**概要 → フェーズ → タイムテーブル → 設問の順に別の要求で送る。設問は常に最後**（開始日時と終了予定の前後関係でタイムテーブルを先に送る例外規則があるときも、設問は最後）。CSRFトークンは1回の保存の中で使い回す。設問の版（`questionVersion`）は概要・フェーズ・タイムテーブルの版と独立で、互いに409にしない。
- **途中で止まったとき**：どれが保存済みでどれが未保存かを明示する（例：「タイムテーブルは保存済みです。設問は未保存です。」「概要は保存済みです。フェーズは未保存です。タイムテーブルは送信していません（未保存です）。設問は送信していません（未保存です）。」）。後続は送らず、下書きは未保存側だけが残る。もう一度保存すると未保存側だけを送る。
- **409**：`questionVersion` の不一致は、下書きを保ったまま知らせ、自動では上書きしない。区画に「最新の設問を取得して下書きを重ねる」ボタンを出す（製品側が生成する補助要素。下記）。押すと最新を取得し、旧下書きの変更（改名・必須・停止・公開設定・追加・削除・並び順）だけを重ねる（存在しなくなった対象は落とす）。**`questionAnswered`（回答が付いた設問の削除）も同じ入口で、最新を取得すると回答が付いた設問の削除は取り消されて残り、削除ボタンは無効になる**。`operationId` の内容違い409は新しい `operationId` で保存し直すよう案内する。
- **結果不明**（通信失敗・5xx・不正な成功応答）：成功と断定せず、編集barのボタンが「保存結果を確認する」に変わる。**同じ `operationId`・同じ内容（版を含む）で再送して確認する**（自動再送はしない。PR①の冪等により、保存済みなら200で現在の状態を返し二重に保存しない）。下書きを変えたら新しい `operationId`。
- **状態別の表示**：400（項目別の固定文言：`text`・`type`・`publicText`・`count`・`questionId`・`body`。入力値は返らない）・401（再ログイン案内。下書きと私有表示を消す）・403・404（権限がなくなった）・409（上記）・422・429・通信失敗を区別する。二重送信は防ぎ、送信中は設問・概要・フェーズ・タイムテーブルの操作とキャンセルを無効にし、送信中に画面を閉じても通信は中断しない。保存成功後は保存応答（PR①は保存後の状態を返す）を採用し、あわせて詳細と編集用取得を再取得して反映する。
- **編集中は自動再取得を止める**：既存の `SemEventView.editing()`（編集mode）により、7.5秒周期の再取得とウィンドウのフォーカス復帰の再取得を止め、下書きを上書きしない。

### 仮判断（UI接続）

1. **保存順は設問が最後**。設問の版は独立（概要の版を動かさない）なので順序の依存はなく、概要・フェーズ・タイムテーブルで止まったときに設問の下書きだけを安全に残すため、常に最後にする。
2. **削除の確認ダイアログは省く**。mockは「下書きで削除」の確認モーダルを開くが、削除は下書きで、保存まで取り消せる（キャンセルで破棄）ため、タイムテーブルの行削除と同じく即時に下書きから外す。
3. **区画の位置**：mockの最終DOM（コメントの後）に合わせ、編集modeの左カラムの末尾に置く。担当管理者区画・演奏パート定義区画は未接続のため存在しない。
4. **製品側が生成する補助要素（最小限）**：(a) 区画の取得中・失敗の表示（`#question-status`）と再読み込みボタン（`#question-retry`）、(b) 409時の「最新の設問を取得して下書きを重ねる」ボタン（`#question-reload`）、(c) 区画末尾の注記（`#question-scope`：件数・変更は最後の保存で確定・形式変更不可・回答がある設問は削除不可・停止で公開側から隠れる・未接続の範囲）、(d) 区画の `id="question-section"`、(e) 設問ごとの補足文（`small`）へ公開設定・回答の有無・新規（未保存）を追記、(f) 回答一覧の枠に「未接続」の注記。ほかはmockの最終DOMだけを使う。
5. **回答の有無（`hasAnswers`）は事前判定**。他の画面で回答が付いた場合に備え、最終判断はサーバー（409 `questionAnswered`）。
6. **質問文の重複は拒否しない**（PR①の仮判断のまま）。

### 検証経路（UI）

- `scripts/event-question-browser.cjs`（`SEM_FOCUSED_EVENT_QUESTIONS=1`。CIは `acceptance-browser-events` の専用step〔個別上限3分〕。ジョブは増やしていない）：担当管理者・全体管理者の編集mode→区画（回答一覧の表示・失敗・非管理者の検査は EVENT-ANSWER-LIST-CONNECTION の末尾）／追加（既定は非公開・YES/NO）・改名・必須・停止／再開・公開設定の連動・↑↓・削除は下書き（POST 0・DB不変）／不正入力（空・201字・制御文字・51件目）の項目別エラー／保存（二重クリックで1回・`EventQuestions` の順序・`Public`／`PublicText`／`Disabled`・論理削除・**回答の行が不変**・`SessionEvent.RowVersion`／概要／フェーズ／タイムテーブル不変・Auditsに内容なし）／**停止すると公開側（イベント詳細の公開集計）から隠れ、再開で戻る**／再読込後も保持／キャンセルで破棄／回答がある設問は削除ボタンが無効・API直接は409・画面を開いた後に回答が付いた設問の削除は409で下書きを保ち、最新取得で削除が取り消される／サーバーの400（`text`・`type`・`publicText`・`count`・`questionId`・`body`）／別画面で版が進んだ409・下書き保持・最新取得して重ねて再保存／**概要・フェーズ・タイムテーブル・設問の同時保存の順序（設問が最後。例外規則のときも）・途中失敗の明示（設問だけ失敗するときも）**／結果不明の再送（同じ `operationId`・二重保存なし）／送信中の無効化／401／403・404・422・429・503・不正な成功応答・不正な編集用DTOの区別／非担当・一般利用者に入口なし・APIは同じ404／全体管理者は担当でなくても可／質問文のescape・Web Storage・URL・console・DOM／demoに新APIなし／固定mockとの骨格・採用スタイル一致（390・1440の2幅。マウス退避とアニメーション完了待ちの `settle` を前置）。注入した429はモックなので読取制限の監視から外す（既存の流儀）。保存の流量制限（IP別60/分・利用者別30/分）は、送信数をその範囲に収める。
- `scripts/authentication-source-checks.py`：UIが製品APIだけを使い、Web Storage・デモ時計・mockの模擬保存・回答の値を使わず、質問文をescして表示し、保存順（設問が最後）・編集中の再取得停止・新JSファイルなしを静的に確認する。`scripts/browser-ci-checks.py`：専用stepと個別上限の契約。
- 既存の検査の更新：`scripts/event-admin-browser.cjs`（「変更を保存」の案内文が「概要・配色・フェーズ・タイムテーブル・設問を保存」になった）。

### 未確認（UI）

実機・実volume・公開環境での確認、設問編集UIの人による受入（実機の狭幅・キーボード・読み上げ）、回答一覧（管理者のみ）の実機・人の受入は EVENT-ANSWER-LIST-CONNECTION の未確認に記す。回答の入力・公開集計の即時更新（WP17）、担当管理者の割当（WP14）、Auditsへの変更内容の記録のうち、イベント設問の保存は件数と種別をDetailへ記録済み（プロフィール設問等の他の操作は後続のN04）、プロフィール設問（別PR）。
