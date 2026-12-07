# イベント監査ログの閲覧（WP14 PR③：サーバーAPI＋UI接続）

台帳の完了条件：担当管理者または全体管理者が、そのイベントの操作記録（いつ・誰が・どの対象に・何をしたか）を閲覧できる。権限は毎回DBで確認し、メール・内部ID・変更内容を画面・応答へ出さない。PR③の時点の変更は `src/Sem.Web`（サービス・ProductUI）・検査・docsだけで、固定mock171資産・保存モデル（migration）・`Sem.Storage`／`Sem.Authentication`／`Sem.Hosting`・`Program.cs`・`scripts/cd` は変更していない。新規JSファイルもない。**N04の第1段階（`Audits.Detail` 列の追加と読取表示。末尾の「変更内容の列（N04の第1段階）」）だけは、migration `AddAuditDetail` と `Sem.Storage` を変更する。**

## 範囲

- **含む**：`Audits` の読取（当該イベント分）、編集modeの「監査ログ」区画。
- **含まない**：**変更内容の書込み（N04の残り）**。N04の第1段階として `Audits.Detail` 列と読取・表示は接続したが、各サービスが値を入れる書込みは後続PRで1サービスずつ行うため、現時点で `Detail` を書くのはフェーズ変更・イベント概要の保存・担当管理者の追加／解除・タイムテーブル保存・イベント設問の保存・管理者による登録解除／観覧申込み削除だけ（他の行は `detail=null`）。区画の「詳細」列は、`detail` が null なら固定文言「変更内容は記録していません」、あれば文字列を表示する。案内文は「変更内容の記録は一部のみ接続」（フェーズ変更・概要・担当管理者・タイムテーブル・設問・登録解除は記録済み）。サービス全体の監査（招待・プリセット・プロフィール設問など、イベントに属さない操作）の閲覧、絞り込み・ページ送り・期間指定・書き出しも対象外。

## API（実認証モードだけ）

`GET /api/ui/events/{id}/audit`。読取用の流量制限（`EventDetailEndpoints.ReadPolicy`）・no-store・クエリ／本文は400。`Runtime/EventAuditReader.cs`（`EventAuditReader`＋`EventAuditEndpoints`）。登録は `MapSemEventOverview()` の中の `MapSemEventAudit()`（demoと `Program.cs` には現れない）。書込み・版・冪等prefixは無い。応答：

```json
{"rows":[{"at":"2026-10-26T00:00:00.0000000+00:00","actorDisplayName":"…","entityKind":"担当管理者","entityLabel":"…","action":"イベント管理者追加","detail":null}],"truncated":false}
```

- **権限（毎回DB）**：通常セッション（限定Cookieは403）を再確認（有効・メール確認済み・SecurityStamp・失効。未認証・失効・停止中は401）し、全体管理者（`IsAdmin`）または当該イベントの担当管理者だけが使える。一般利用者・他イベントの担当・存在しないイベントは**区別せず同じ本文・同じヘッダーの404**。読取は1つの読取専用スナップショットの中で行う。
- **対象行**：`Audits.EntityId` が (a) 当該イベントのID、(b) `<イベントID>/…`（担当管理者の割当。`<イベントID>/<利用者ID>`）、(c) 当該イベントのフェーズ・タイムパート（`TimeParts`）・曲（`Songs`）・設問（`EventQuestions`）のID（**論理削除済みを含む**）。(c) は相関副問い合わせで、IDの列挙もパラメーターの個数制限も無い。他イベントの行は混ざらない。
- **前方一致はLIKEを使わない**：`EntityId >= "<イベントID>/" AND < "<イベントID>0"`（BINARY照合の順序比較。`/` の次の文字が `0`）。ID中の `%`・`_` がワイルドカードにならず、大文字小文字の違うIDも一致しない（LIKEのエスケープより単純で、取り違えが構造的に起きない）。値はすべてパラメーター化。
- **並び・上限**：`At` の降順、同時刻は `Id` の降順。最大100件（101件目があれば `truncated: true`）。ページ送りは無い。
- **返す項目**：`at`（UTCのISO 8601）・`actorDisplayName`（**現在の**表示名。ユーザーが存在しない・空は「不明なユーザー」）・`entityKind`・`entityLabel`・`action`・`detail`（nullable string。N04の第1段階）だけ。**メール・EntityId・操作者IDは返さない**。`detail` は `Audits.Detail`（サーバーが組み立てた短い要約）を読取時にも防御して返す（制御文字・書式文字・行／段落区切りを除き、前後の空白を除いて1000字までに切り詰め、空になれば null）。
- **entityKind／entityLabel**：イベント＝イベント名、`<イベントID>/<利用者ID>`＝「担当管理者」＋その利用者の現在の表示名、フェーズ／タイムパート／曲／設問＝その種別＋現在の名称（設問は文面）。論理削除済みは固定文言「削除済みのフェーズ」等（旧名・旧文を出さない）。長い名称は40字で省略する。該当が見つからない行（物理削除済み等）は「その他」＋「削除済み」。
- **action**：コードに実在する `Audits.Action`（`EventCreated`・`EventOverviewSaved`・`TimetableSettingsUpdated`・`TimePartAdded`／`Edited`／`Moved`／`Deleted`・`SongPartsChanged`・`PhaseActivated`／`Edited`／`Deleted`／`AutoEvaluated`・`EventQuestionUpdated`／`EnabledChanged`／`Moved`／`Deleted`／`VisibilityChanged`／`BodyVisibilityChanged`・`EventAdminGranted`／`Revoked`）を、固定mockの文言（`management.js` の `actions`）に合わせた日本語ラベルへ対応付ける。未知の値は「その他の操作」。

## UI（編集modeの末尾）

編集modeの区画の並びは …イベント設問 → イベント限定管理者設定 → **監査ログ**。採用mockの「監査ログ」区画（`management.js` の `auditPanel`）と同じ骨格・クラスを使う：`h2「監査ログ」`・説明文（`p.tiny.muted`）・`.audit-scroll`（`tabindex=0`・`aria-label`・5行分の高さ266px）内の `.audit-table`（列：時刻・操作者・エンティティ・操作内容・詳細）。

- 取得は製品API（`GET .../audit`）だけ。編集モードに入ったとき1回、保存の成功後に1回（表示中の行を残したまま取り直す）取得する。端末ストレージ・mockの模擬データは使わない。名前・名称はすべて `esc` して文字として表示する。時刻は既存の `dateText`（Asia/Tokyo）。
- **0件**：固定文言「このイベントの操作記録はまだありません。」。**100件を超える場合**：「古い記録は表示していません（最新100件のみ）。」。
- **取得失敗**：区画だけを失敗表示（`#audit-status`・`role=alert`）にして「再試行」を出す。他の編集区画・保存は使える。403／404は権限喪失の可能性を案内する固定文言。401は既存どおり再ログインへ。
- **下書きを消さない**：監査ログ区画は他の区画の描画に触れない（読取専用で、独立した状態）。再試行・最新取得は編集中の入力・下書きを変えない。
- **案内文の更新**：編集barの案内は「監査ログは下の区画で閲覧できます（変更内容の記録は一部のみ接続）。参加登録・ヘッダー画像は未接続です。」とし、詳細下部の範囲表示は「イベント監査ログの閲覧まで接続済み（…監査ログの変更内容の記録は一部のみ接続）」に改めた。
- **補助DOM（mockに無いもの、最小限）**：①読込中・失敗の表示（`#audit-status`・`#audit-retry`）、②「最新を取得」ボタン（`#audit-reload`）、③0件・100件超の固定文言（`#audit-empty`・`#audit-truncated`）。

## 仮判断（未決・暫定）

- 対象の範囲は、イベント自身・担当管理者の割当・フェーズ・タイムパート・曲・設問に限る。参加登録・コメント・パート定義など、現時点で `Audits` へ書かれない（またはイベント単位でない）操作は対象外（書かれ始めたら対象IDの種別を足す）。`PartPreset*`（サービス全体のプリセット）は含めない。
- 上限100件・ページ送りなし・絞り込みなし。件数が増えたら別PRでカーソル方式を検討する。
- `Audits` に `EntityId` の索引が無く、行数が増えると全走査になる（migrationを作らない方針のため据え置き。上限100件で結果は小さい）。
- 長い名称は40字で省略する。時刻はUTCで返し、画面で Asia/Tokyo にする。
- 流量制限は他の読取と共通の `ReadPolicy`（固定窓180/分・IP別）。専用の制限は置かない。

## 検査

- `tests/Sem.EventAdmin.Checks/AuditChecks.cs`（実HTTP経路・合成DB。投入は直接で軽量）：401／限定Cookie403／失効・Stamp不一致・停止中、非担当・一般・不明・他イベントの同一404（本文・ヘッダー）、クエリは400、各行の項目の限定、他イベント・接頭辞違い・大文字小文字違いの非混入、新しい順、全体管理者・担当管理者の閲覧、操作者の現在の表示名・不明なユーザー、現在の名称・論理削除済みの固定文言、未知のActionの「その他の操作」、実際の割当の監査行（`<イベントID>/<利用者ID>`）、メール・内部ID・内容・他イベント名が応答に出ない、IDの `_`・`%` が誤一致しない、130行→100件・`truncated`・ちょうど100行・同時刻の切り捨て順、閲覧が何も書かない・ログへ出ない。
- `scripts/event-admin-browser.cjs`（`SEM_FOCUSED_EVENT_ADMIN`）の既存stepへ短い節を追加：取得失敗の区画だけ失敗＋再試行・0件文言・編集中の入力を消さない、実サーバーの行の骨格（固定mockの `.audit-scroll`／`.audit-table`・列見出し・5行分の枠）と詳細の固定文言、メール・利用者IDを出さない、GETだけ、demoにAPIが無い、他イベントは404。
- `scripts/authentication-source-checks.py`：GET 1本・実認証モードだけに登録・LIKE不使用・書込み／メール／ログ無し・応答へ内部IDを入れない・UIの取得と表示。

## 未実施・対象外

N04（変更内容の記録）、イベント以外の監査の閲覧、実機・実volume・公開環境での確認（ユーザー作業）。

## 変更内容の列（N04の第1段階：`Audits.Detail`）

要件N04（監査は「理由・変更内容」を持つ）の**一部だけ**を接続した。**N04は未完成**で、完成とは扱わない。

- **列（migration `AddAuditDetail`）**：`Audits.Detail`（nullable TEXT。NULL か 長さ1〜1000のCHECK `CK_Audit_Detail`）。挙動を変えない列追加のみで、既存行は NULL、既存migration・`model-provenance.json` の既存の由来は変更しない（新migration＋`postBaselineChanges` の差分記録）。詳細は [FOUNDATION](../storage/FOUNDATION.ja.md)。
- **`Detail` に入れてよい値**：サーバーが組み立てた、**秘密・メール・私的回答・自由コメント本文を含まない短い要約だけ**。利用者の入力をそのまま入れない。
- **読取（今回）**：`GET /api/ui/events/{id}/audit` の各行に `detail`（nullable string）を追加した。読取時にも制御文字・書式文字を除き1000字までに切り詰める（保存側のCHECKだけに頼らない）。UIの「詳細」列は、`detail` が null なら従来の固定文言「変更内容は記録していません」、あれば `textContent` 相当（`esc`）で表示する（`innerHTML` へ生で入れない）。
- **書込み（第3段階：フェーズ変更・概要保存・担当管理者の追加／解除を記録済み）**：`POST /api/ui/events/{id}/phases` は、監査行と同じトランザクション内で `Detail` を書く（有効フェーズの旧→新・モード変更・カスタムの追加／名称変更／削除の名称。例「有効フェーズ：準備 → 開催中」「カスタム追加：撤収」。仕様は [フェーズ管理の接続](EVENT-PHASE-CONNECTION.ja.md) の「監査」）。**第3段階**として、`POST /api/ui/events/{id}/overview` は変更された項目名だけ（例「概要変更：タイトル・開催日・場所」「配色変更」。値は書かず、タイトルだけ旧→新を各40字）、担当管理者の追加・解除（`POST /api/ui/events/{id}/admins`）は対象者の表示名（40字・空は「（表示名なし）」）と「追加」「解除」（自己解除は「（自己解除）」付き）だけを書く（メール・内部ID・概要本文は書かない。仕様は [概要保存の接続](EVENT-OVERVIEW-SAVE-CONNECTION.ja.md)・[担当管理者の接続](EVENT-ADMIN-ASSIGN-CONNECTION.ja.md)）。**第4段階**として、タイムテーブル保存（`POST /api/ui/events/{id}/timetable`）は先頭の1行に件数と種別（例「曲 追加2・編集1・削除1；並べ替え；基本設定変更」。曲名・進行名は書かない）、イベント設問の保存は先頭の1行に件数と種別（例「設問 追加2・編集1・使用停止1・再開1・削除1；並べ替え」。設問本文は書かない）、管理者による登録解除・観覧申込み削除（`POST /api/ui/events/{id}/releases`）は各行に対象の区別と理由（制御文字を除き100字まで。「枠の解除：理由＝○○」「観覧申込みの削除：理由＝○○」。対象者の名前・メール・内部IDは書かない）を書く（仕様は [タイムテーブルの接続](EVENT-TIMETABLE-CONNECTION.ja.md)・[設問の接続](EVENT-QUESTION-CONNECTION.ja.md)・[登録解除の接続](EVENT-RELEASE-CONNECTION.ja.md)）。**未記録の操作（インポート・コメント削除・プリセット・プロフィール設問・イベント作成等）は後続PRで1サービスずつ**で、それらの行は引き続き `detail=null`（N04全体は未完成）。他のサービスで何を要約として入れるか（文面・長さ・個人情報の扱い）は、そのPRで個別に決める。
- **検査**：`tests/Sem.EventAdmin.Checks/AuditChecks.cs`（`Detail` を直接入れた合成行の表示・null行・制御文字の除去・長さの切り詰め・サロゲート対・ログへ出さない）、`scripts/event-admin-browser.cjs`（`SEM_FOCUSED_EVENT_ADMIN`。`Detail` のある行とない行の両方の表示、HTMLを解釈しない）、`tests/Sem.Storage.Checks`（直前migrationからの更新比較、CHECK、既存行NULL）。

## 未実施・対象外（追記）

N04の残り（未記録の操作〔インポート・コメント削除・プリセット・プロフィール設問・イベント作成等〕の `Detail` の書込み、変更前後の値の表示の設計、理由の記録）。