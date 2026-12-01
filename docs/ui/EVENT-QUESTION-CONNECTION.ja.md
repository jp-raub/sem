# 担当管理者によるイベント設問の管理（WP13 PR①：サーバーAPI）

要件F07。台帳の完了条件：回答が参照している設問を無断で削除しない。停止・改名しても過去の回答を残す。集計の公開と本文の公開は互いに独立させ、新規の設問は非公開で始める。**PR①（サーバーAPIと合成検査）は ProductUI・固定mock171資産・保存モデル（migration）を変更していない。採用mockの設問編集UIへの接続は後続PRで、プロフィール設問（`ProfileQuestions`）は別PR。**

## 範囲

- **含む**：イベント設問（`EventQuestions`）の追加・編集（質問文・必須・使用停止・集計の公開・本文の公開）・並び替え・論理削除を、全件置換の1要求で原子的に確定する。
- **含まない**：回答の入力・保存・公開集計の即時更新（WP17）、担当管理者の割当（WP14）、回答一覧（管理者のみ。WP17以降）、プロフィール設問。回答（`EventQuestionAnswers`）・概要・フェーズ・タイムテーブル・担当管理者・`SessionEvent.RowVersion` には書かない。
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
- 再送（同じ操作者・イベント・operationId・同じ内容）は200で現在の状態を返す。同一operationIdで内容違いは409 `operationId`。**変更が無い保存は版も監査も書かず200**。
- Action：`EventQuestionUpdated`（追加・改名・必須の変更）／`EventQuestionEnabledChanged`（Disabled）／`EventQuestionMoved`（並び替え。EntityId＝イベントID）／`EventQuestionDeleted`／`EventQuestionVisibilityChanged`（Public）／`EventQuestionBodyVisibilityChanged`（PublicText）。EntityId＝設問Id。**質問文などの内容は書かない**。新規は `Updated` に加え、既定でない項目（停止・公開）だけ追加で1行ずつ。

## 仮判断（未決・暫定）

形式変更不可・削除は明示・回答参照ありは409・重複許可・件数50・質問文200字・版は内容ハッシュ・回答一覧は WP17 以降・プロフィール設問は別PR。いずれも要件の確定で変わりうる。

## 検査

`tests/Sem.EventAdmin.Checks/QuestionChecks.cs`（実HTTP経路・合成DB・偽の時計。`Sem.EventAdmin.Checks` に載り、CI は既存の `integration-checks-dotnet`）。静的検査は `scripts/authentication-source-checks.py`。**未実施**：UI接続・ブラウザー検査（後続PR）、実DB・実機・人の受入。
