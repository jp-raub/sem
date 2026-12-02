# 全体管理者によるプロフィール設問の管理（WP13 PR③：サーバーAPI）

要件F07／F12：プロフィール設問は全体管理者が管理する。台帳の完了条件：回答が参照している設問を無断で削除しない。停止・改名しても過去の回答を残す。**PR③はサーバーAPIと合成検査だけ。UI（ProductUI）の接続はPR④で、本PRはProductUI・固定mock171資産・保存モデル（migration）・CI workflowを変更しない。**方針と流儀は [イベント設問](EVENT-QUESTION-CONNECTION.ja.md)（サイト単位・全体管理者のみ・全件置換・冪等は [プリセット](PART-PRESET-CONNECTION.ja.md)）と同じ。

## 範囲

- **含む**：サイト共通のプロフィール設問（`ProfileQuestions`）の追加・改名・使用停止／再開・並び替え・削除を、全件置換の1要求で原子的に確定する。
- **含まない**：UI接続（PR④）、本人の回答の入力・保存（WP06で実装済み：[PROFILE-SAVE-CONNECTION](PROFILE-SAVE-CONNECTION.ja.md)）、公開集計（WP17）、回答一覧（未接続）。回答（`ProfileAnswers`）・本人のプロフィールには書かない。
- 既存の保存モデルだけを使う（新migrationなし。77型・43 migrationのまま）：`ProfileQuestions(Id, Text, Type, Enabled, SortOrder, RowVersion)`（`DeletedAt` なし。CHECK：trim後1〜200字・`SortOrder>=0`）、`ProfileAnswers`（`QuestionId` への外部キーはRestrict）。
- 新規 `Runtime/ProfileQuestionEditService.cs`・`ProfileQuestionEditEndpoints.cs`。サービスは `AddSemEventAdmin()`（`EventAdminOptions.ProfileQuestionSaveUserPermitLimit` 既定30）、エンドポイントは `MapSemEventCreation()` の `MapSemPartPresets()` の隣（`MapSemProfileQuestions()`）。実認証モードだけで、demoと `Program.cs` には現れない。

## API（実認証モードだけ）

### `GET /api/ui/profile-questions/editor`
読取用の流量制限（`EventDetailEndpoints.ReadPolicy`）・no-store・クエリ／本文は400・**全体管理者のみ**。応答 `{profileQuestionVersion, questions:[{id, text, type, enabled, hasAnswers}]}`。並びは `SortOrder`。`hasAnswers` は回答の行が1件以上あるか（**回答の値は返さない・読まない**）。

### `POST /api/ui/profile-questions`
共通のPOST境界（`JsonPostBoundary`：CSRF・Origin・Content-Type・本文32KiB）＋ `EventCreationEndpoints.Policy`（IP別）＋ユーザー別 `ProfileQuestionSaveUserPermitLimit`。本文：

```json
{"operationId":"<GUID>","expectedVersion":"<hex64>",
 "questions":[{"id":"<既存ID>|null","text":"…","type":"YesNo|Text","enabled":true}],
 "deleted":["<設問ID>"]}
```

キーは厳密に照合し、余分・重複・欠落・型違いは400。応答200は編集用読取と同じ形。新規は `id:null`（Idはサーバー生成）。

### 検査と暫定値（400。項目別の固定コードだけを返し、入力値は返さない）

| code | 内容 |
|---|---|
| `body`／`questions`／`deleted` | 構造（余分・重複・欠落・型違い・孤立サロゲート）。`deleted` は200件まで・重複不可 |
| `operationId`／`expectedVersion` | GUID（空GUID不可）／hex64 |
| `text` | trim後1〜200字。制御文字・改行・孤立サロゲートは不可。**重複は拒否しない**（仮判断） |
| `type` | `YesNo`／`Text`。**既存IDの種類が保存値と違えば400**（作成後の形式変更は不可。保存済みの回答の意味が変わるため） |
| `enabled` | 真偽値のみ |
| `count` | 設問は50件まで（0件可） |
| `questionId` | 不明なID・重複・`questions` と `deleted` の両方にある・**`questions` にも `deleted` にも無い既存ID**（消し忘れを削除にしない） |

### 権限・競合・冪等

- 権限：全体管理者（`Users.IsAdmin`）のみ。**毎回DBで確認**し、入力検査より先に判定する。未認証・失効・SecurityStamp不一致・停止中は401、限定Cookieは403、一般利用者・担当管理者は403（イベントという資源が無いので404統一は対象外。プリセットと同じ）。書込みでは同じトランザクション内で再確認する。
- 競合：409 `profileQuestionVersion`＋`currentVersion`。回答がある設問の削除は409 `questionAnswered`。同一 `operationId` で内容違いは409 `operationId`。
- 冪等：`Audits.Id = "evf:" + H(actor|operationId) + ":" + H(正規形)`（複数行は `#n`。いずれも固定長で120字未満）。再送は200で版・監査は増えない。変更が無い保存は版も監査も書かず200（同じoperationIdの再利用は検出されない）。
- 監査 Action：`ProfileQuestionUpdated`（追加・改名）／`ProfileQuestionEnabledChanged`／`ProfileQuestionMoved`（EntityId＝`site`）／`ProfileQuestionDeleted`。**質問文は書かない**。
- トランザクション（BEGIN IMMEDIATE）：流量 → 権限 → 入力の解析（400）→ セッション・権限の再確認 → 冪等照合 → 版照合（409）→ Idの突き合わせ（400）→ 回答の参照確認（409）→ 反映（行数確認）→ Audits → コミット。途中失敗は全体を巻き戻し、固定文言の500。

## 回答の保護（完了条件）

- 回答の行（`ProfileAnswers.QuestionId`）が1件以上ある設問の削除は **409 `questionAnswered`**。判定はトランザクション内で、削除の更新条件にも「回答の行が無い」を含める（二重の防御）。外部キーのRestrictが最後の防壁。1件でも回答がある設問が混じれば全体を拒否する。
- `ProfileQuestions` には `DeletedAt` が無いので、**回答が無い設問だけを物理削除**する。回答がある設問は「使用停止」にする。
- **停止・改名・並べ替えで `ProfileAnswers` に一切書かない**。停止すると既存の `ProfileEditService`（本人の保存。停止中の設問は無視して `skippedQuestions`）と `ProfilePublicProjection`（`Enabled` のみ）から隠れ、再開で回答ごと戻る。読取側の変更は不要。

## 版と並び順

- 版 `profileQuestionVersion`：全行（Id・Text・Type・Enabled・SortOrder・RowVersion）の正規形のSHA-256 hex64。**変わった行だけ `RowVersion` を+1する**ので、改名A→B→Aのように内容が元に戻っても版は元に戻らず、古い版での保存は409になる。
- 本人の回答保存は設問の行に書かないため、版を動かさず、管理者側の409を誘発しない（合成検査で確認）。
- 並び順：配列の順番がそのまま `SortOrder` 0..n-1（一意索引は無く一時値は不要）。生き残る既存設問の相対順が変わらず新規も無い保存では書き直さない。

## 仮判断（正本との差・後続）

- **「必須」は作らない**：mockにも保存モデルにも列が無い。要件F07の文言との差。実装するには `ProfileQuestions` への列追加（新migration）が必要で、本PRの範囲外。
- 質問文の重複は許可、件数は50件、物理削除は回答なしのみ、形式（種類）変更不可、新規の種類の既定はUI側（自由記述）。
- **申し送り**：設問の物理削除と本人のプロフィール編集が重なると、`ProfileEditService` は存在しないIdを400 `answers` として返すため、本人の保存が1回失敗する（再読込で復旧。頻度が低いので許容し、WP06の契約は変えない）。
- 回答の入力・保存はWP06で実装済み、公開集計はWP17、回答一覧は未接続。UI接続はPR④。

## 検査

`tests/Sem.EventAdmin.Checks/ProfileQuestionChecks.cs`（実HTTP経路・合成DB。CIは既存の `Sem.EventAdmin.Checks` 行）：権限・検証・回答の保護・停止／再開と公開側・本人の保存への反映・版（A→B→A）・冪等・同時保存・途中失敗の巻き戻し・CSRF／Origin／流量・ログと監査に質問文／回答の値が出ないこと。静的検査は `scripts/authentication-source-checks.py`（明示認証モードだけの登録、`IsAdmin` のDB確認、`ProfileAnswers` に書かない、Auditsに内容を書かない）。
