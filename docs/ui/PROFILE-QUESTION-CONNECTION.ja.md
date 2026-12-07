# 全体管理者によるプロフィール設問の管理（WP13 PR③：サーバーAPI／PR④：UI接続）

要件F07／F12：プロフィール設問は全体管理者が管理する。台帳の完了条件：回答が参照している設問を無断で削除しない。停止・改名しても過去の回答を残す。**PR③はサーバーAPIと合成検査だけ（ProductUI・固定mock171資産・保存モデル〔migration〕・CI workflowは変更しない）。UI接続はPR④で、末尾の「UI接続（WP13 PR④）」に記す。**方針と流儀は [イベント設問](EVENT-QUESTION-CONNECTION.ja.md)（サイト単位・全体管理者のみ・全件置換・冪等は [プリセット](PART-PRESET-CONNECTION.ja.md)）と同じ。

## 範囲

- **含む**：サイト共通のプロフィール設問（`ProfileQuestions`）の追加・改名・使用停止／再開・並び替え・削除を、全件置換の1要求で原子的に確定する。
- **含まない**：UI接続（PR④で実施。末尾）、本人の回答の入力・保存（WP06で実装済み：[PROFILE-SAVE-CONNECTION](PROFILE-SAVE-CONNECTION.ja.md)）、公開集計（WP17）、回答一覧（未接続）。回答（`ProfileAnswers`）・本人のプロフィールには書かない。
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
- 監査 Action：`ProfileQuestionUpdated`（追加・改名）／`ProfileQuestionEnabledChanged`／`ProfileQuestionMoved`（EntityId＝`site`）／`ProfileQuestionDeleted`。**質問文は書かない**。先頭の監査行にだけ `Detail`（N04第5段階）として「プロフィール設問 追加N・改名N・使用停止N・再開N・削除N；並べ替え；改名：旧 → 新」（改名の旧→新の設問文だけ各40字・全体1000字。追加・削除した設問文・回答は書かない）を書く。変更なし・冪等再送では増えない。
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
- 回答の入力・保存はWP06で実装済み、公開集計はWP17、回答一覧は未接続。UI接続はPR④（実施済み。末尾）。

## 検査

`tests/Sem.EventAdmin.Checks/ProfileQuestionChecks.cs`（実HTTP経路・合成DB。CIは既存の `Sem.EventAdmin.Checks` 行）：権限・検証・回答の保護・停止／再開と公開側・本人の保存への反映・版（A→B→A）・冪等・同時保存・途中失敗の巻き戻し・CSRF／Origin／流量・ログと監査に質問文／回答の値が出ないこと。静的検査は `scripts/authentication-source-checks.py`（明示認証モードだけの登録、`IsAdmin` のDB確認、`ProfileAnswers` に書かない、Auditsに内容を書かない）。

## UI接続（WP13 PR④）

`#/admin/users`（`admin-users-view.js`。新しいJSは作らず、`authentication.js` の `loadAdministration` で読取を足すだけ）。固定mock（`completion.js`・`management.js`・`completion.css`）の最終DOM（「プロフィールの追加設問」区画：`＋ 設問を追加`・設問ごとの「編集」「使用停止／再開」「↑」「↓」「削除」・ドラッグの握り）をそのまま使い、模擬の保存・`localStorage`・回答の参照（`db.users`）は移植しない。

- **配置と読取**：全体管理者だけ。区画順はユーザー→プリセット→**プロフィールの追加設問**→招待台帳（テーマ区画は未接続でmockの順序だけを保つ）。読取は `GET /api/ui/profile-questions/editor`（キー・版hex64・件数・`hasAnswers` の真偽を検証）で、`loadAdministration` がプリセットの次に読む。読取失敗はこの区画だけに「0件という意味ではありません」と再読み込みを出し、アカウント表・プリセット・招待台帳を消さない。編集入口（`✎ サービス設定を編集`）は**プリセットと設問の両方を読めたときだけ**出す。
- **1つの編集モード**：既存の「サービス設定を編集」に、プリセットと設問を同時に下書きにする（編集barは1つ）。下書きはメモリだけで、`POST` は0回・DB不変。編集中はプリセットと同じく、7.5秒周期・フォーカス復帰の再取得を止める（`SemAdminUsers.editing()`）。
- **操作**（mockにあるものだけ）：追加（回答形式を `自由記述`／`YES / NO` から選ぶ。既定は自由記述）、改名（形式は作成後に変更不可なので編集モーダルの形式は無効）、使用停止／再開、並び替え（↑↓・ドラッグ）、削除（確認モーダル「下書きで削除」）。**「必須」は保存先が無いので作らない**（UIにも出さず、未接続とも書かない）。新規の設問は使用中で始まり、保存後の並びが保存順。質問文はエスケープして表示する。
- **回答の保護**：`hasAnswers` が真の設問は削除ボタンを無効にし、行に「回答があるため削除できません。使用停止にしてください。」を示す（`title` も同じ）。最終判断はサーバーで、他の操作で回答が付いた設問を削除する保存は409 `questionAnswered` となり、同じ固定文言と「最新を読み込む」を出して下書きを保つ。読み込むと、回答が付いた設問は削除の下書きから外れ（行を戻し削除は無効）、使用停止にして保存し直せる。
- **保存（プリセット→プロフィールの追加設問の順に別の要求）**：変更がある側だけを、それぞれ全件置換の1要求（`{operationId, expectedVersion, questions:[{id|null,text,type,enabled}], deleted:[]}`）で送る。二重クリックでも各1回、送信中は操作を無効化する。全部成功したら編集モードを終えて読み直し、「保存しました」を区画ごとに通知する。止まったときは、保存済みの側と未送信の側を明示する（例：「プロフィールの追加設問：質問文は1〜200字…プリセットは保存済みです。」）。保存済みの側の下書きは保存済みの内容へ置き換わるので、再試行は未保存の側だけを送る（二重に保存しない）。
  - **結果不明**（通信失敗・5xx・不正な成功応答）：成功と断定せず、確認までは編集を止め、「保存結果を確認する」で**同じ operationId・同じ内容**を再送する（自動再送なし）。キャンセルは下書きを捨てて最新を読み直す。
  - **409 `profileQuestionVersion`**：下書きを保ち、固定文言と「最新を読み込む」を出す（自動では上書きしない）。読み込むと、未編集の項目は最新の値、編集した項目は下書き、他の画面で追加された項目は末尾、他の画面で削除された項目の下書きは新規として重ねる。409 `operationId`・400（項目別コード `text`・`type`・`count`・`questionId`・`body` などの固定文言。入力値は出さない）・403・429は区別して表示し、下書きを保つ。401は再ログインを案内し、下書き・私有表示を残さない。
- **入力検査**：保存前にもサーバーと同じ範囲で検査する（質問文は1〜200字・制御文字と改行は不可・50件まで・形式は2種類）。重複は許可（サーバーの仮判断と同じ）。
- **本人の画面への反映**：保存は `ProfileQuestions` だけに書き、`ProfileAnswers` には書かない。使用停止にした設問は本人のプロフィール画面から隠れ、再開すると回答ごと戻る（合成検査で確認）。
- **未接続の区画**：編集モードの間は、アカウント表の復旧・ページ送り・招待台帳を無効にし（表示名は権限モーダルの入口として有効。WP22 PR②）、サイト名・テーマ・招待の無効化・メンバー編集は未接続と明示する（「プロフィール設問」は接続済みなので未接続の一覧から外した）。回答一覧は未接続のまま（回答の値は取得も表示もしない）。
- **製品側が足す補助要素**（最小限）：(a) 保存結果の通知 `#admin-profile-questions-notice`、(b) 409時の「最新を読み込む」`#profile-question-reload`、(c) 0件のときの案内 `#admin-profile-questions-empty`、(d) 読取失敗の区画と再読み込み `#retry-admin-profile-questions`。ほかは固定mockの骨格（`h2`・`＋ 設問を追加`・`article.profile-question-definition`）のまま。mockとの意図した差分は、設問の行の説明に「新規（未保存）」「回答があるため削除できません」を足したことだけ（モーダルは固定mockと項目・文言・寸法が一致）。
- **仮判断（PR④）**：両方の読取が成功したときだけ編集を始められる／保存順はプリセットが先／回答が付いた設問の削除は下書きの段階で無効（他の操作で付いた分だけ409で知る）／質問文の重複は許可。
- **検査**：`scripts/event-admin-browser.cjs`（`SEM_FOCUSED_EVENT_ADMIN=1`。プリセット編集UIと同じ実製品ホスト・合成DB・仮想認証器のstepに統合。新しいstep・ジョブは作らない）：権限、閲覧表示、下書き（POST0・DB不変）、追加・改名・停止／再開・↑↓・ドラッグ・削除、回答ありの削除不可、入力検査、編集中の自動再取得停止、保存（プリセット→設問の順・各1回・版・監査に質問文なし・回答不変）、本人のプロフィール画面への反映（停止で隠れ再開で戻る）、409 `questionAnswered`→最新を読み込む、409 `profileQuestionVersion`→最新を読み込む、状態別、結果不明の同じ内容の再送、一部成功、401、50／51件、固定mockとの骨格・モーダルの一致（390・1440px）、demoにAPIなし。`scripts/admin-users-browser.cjs`（合成認証ホスト）は、API無しの読取失敗が区画だけの失敗表示になること、案内文の更新を確認する。`scripts/authentication-source-checks.py` は読取・保存のAPI、保存順、「必須」を作らないことを検査する。

## 未確認（UI）

実機・人の受入（設問編集UIの狭幅・キーボード・読み上げ）、実volume・公開環境、回答一覧（未接続）。
