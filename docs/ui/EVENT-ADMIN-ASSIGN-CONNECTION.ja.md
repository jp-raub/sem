# 担当管理者の割当（WP14 PR①：サーバーAPI）

台帳の完了条件：イベントごとの担当管理者を、担当管理者または全体管理者が追加・解除でき、権限は毎回DBで確認し、メールアドレスを画面・応答・監査へ出さない。**PR①（本書）はサーバーAPI・合成検査・docsだけ**で、ProductUI・固定mock171資産・保存モデル（migration）・workflow・`scripts/cd` は変更していない。**UI接続はPR②、監査の閲覧はPR③。要件N04（変更前後の内容の記録）は `Audits` に内容を持つ列が無いため別承認で、本PRでは扱わない（記録するのは操作の事実だけ）。**

## 範囲

- **含む**：イベントの担当管理者（`EventAdmins`）の全件置換の保存、編集用の読取、追加候補の検索。
- **含まない（別PR・保留）**：UI接続（PR②）、監査の閲覧（PR③）、N04（変更前後の内容の記録）、通知、イベント作成時の担当の指定（作成直後は担当なしのまま）、担当管理者の一括招待。
- 既存の保存モデルだけを使う（新migrationなし）：`EventAdmins(EventId, UserId, GrantedAt)`（主キー `(EventId, UserId)`、版列なし。イベント削除はCascade、利用者はRestrict）。
- 新規 `Runtime/EventAdminAssignService.cs`・`EventAdminAssignEndpoints.cs`。サービスは `AddSemEventAdmin()`（`EventCreationEndpoints.cs`。`EventAdminOptions.AdminAssignUserPermitLimit`・`AdminCandidateUserPermitLimit` 既定各30/分）、エンドポイントは `MapSemEventOverview()` の中から `MapSemEventAdminAssign()` で登録する（実認証モードだけ。demoと `Program.cs` には現れない）。

## API（実認証モードだけ）

### `GET /api/ui/events/{id}/admins/editor`
読取用の流量制限（`EventDetailEndpoints.ReadPolicy`）・no-store・クエリ／本文は400。応答：

```json
{"adminVersion":"<hex64>","canManage":true,"admins":[{"userId":"…","displayName":"…","self":false}]}
```

**メールアドレスは返さない。** `self` は操作者本人。並びは表示名→Id。`adminVersion` は、そのイベントの `EventAdmins` 全行を UserId の序数順に並べた `UserId|GrantedAt`（改行区切り）の SHA-256（hex64）。0人の版は空文字列のSHA-256。`canManage` は「全体管理者、または（保存後も）担当管理者」。編集用読取は権限があるときだけ200なので常に `true`。

### `POST /api/ui/events/{id}/admins`
共通のPOST境界（`JsonPostBoundary`：CSRF・Origin・Content-Type・本文8KiB）＋ `EventCreationEndpoints.Policy`（IP別）＋ユーザー別 `AdminAssignUserPermitLimit`。本文は **全件置換**：

```json
{"operationId":"<GUID>","expectedVersion":"<hex64>","userIds":["<利用者ID>"]}
```

キーは厳密に照合し、余分・重複・欠落・型違いは400。**空配列（0人）を許可**する。応答200は編集用読取と同じ形（`canManage` は保存**後**の状態）。

| code | 内容 |
|---|---|
| `body` | 構造（余分・欠落・非オブジェクト・壊れたJSON・孤立サロゲート） |
| `operationId`／`expectedVersion` | GUID（空GUID不可）／hex64 |
| `userIds` | 配列でない・要素が文字列でない・空・128字超・制御文字・重複 |
| `count` | 21件以上（上限20） |
| `userId` | 追加対象が、存在しない・停止中・メール未確認のいずれか（**理由は区別しない**） |

409：`adminVersion`（`currentVersion` 付き）／`operationId`（同一 operationId で内容違い）。

## 権限（毎回DB。claimを信用しない）

通常セッション（限定Cookieは403）を毎回DBで再確認（有効・メール確認済み・SecurityStamp・失効。未認証・失効・停止中は401）し、全体管理者（`IsAdmin`）または当該イベントの担当管理者だけが使える。**一般利用者・他イベントの担当・存在しないイベントは区別せず同じ本文・同じヘッダーの404**（検査で確認）。権限確認は入力検査（400）より先で、保存では同じトランザクション内で再確認する。

## 保存の手順（BEGIN IMMEDIATE・1トランザクション）

流量 → 権限 → 入力の解析（400）→ BEGIN IMMEDIATE → セッション・権限の再確認 → 冪等照合 → 版照合（409）→ 追加対象の検査（400 `userId`）→ **差分だけ**を DELETE／INSERT（行数を確認）→ Audits → コミット。途中失敗は全体ロールバック（固定文言の500。例外本文・入力値を返さない）。

- **追加できるのは有効（`Enabled`）かつメール確認済みの利用者だけ**。解除は状態を問わない（停止中・未確認の担当も外せる）。
- **自己解除を許可**する。解除後の応答は同じ形で `canManage` が `false` になりうる（本人はそのイベントの管理APIが404になる）。**0人を許可**する（全体管理者は担当がいなくても常に管理できる）。
- **変更が無い保存（並びだけの違いを含む）は版も監査も書かず200**。
- 概要・フェーズ・タイムテーブル・設問・回答・`SessionEvent.RowVersion` には書かない。

## 候補検索

### `POST /api/ui/events/{id}/admins/candidates`
本文 `{"query":"…"}`（trim後2〜50字・制御文字／改行不可・クエリ文字列は400）。**書込みなし**・CSRF付き・no-store。権限は保存と同じ。専用の流量制限：IP別（`EventCreationEndpoints.Policy`）＋利用者別 `AdminCandidateUserPermitLimit`（既定30/分。超過は429）。

候補＝有効・メール確認済み・**当該イベントで未担当**で、(a) 表示名の部分一致、または (b) 正規化後のメールの**完全一致**。最大10件（表示名→Id順）。応答は `{"candidates":[{"userId","displayName"}]}` だけで、**メールは返さず、画面にも出さない**。メールで見つかったかどうかを応答から区別できない（形・項目が同じ）。0件でも200 `{"candidates":[]}`。メールの部分一致では見つからない。LIKEのワイルドカード（`%` `_`）と `\` はエスケープし、文字として一致させる。

## 冪等とAudits

- `Audits.Id = "eva:" + H(actor|eventId|operationId) + ":" + H(要求の正規形)`（複数行は `#n`）。正規形は `expectedVersion` と `userIds`（並びは内容でないので序数順）。既存の接頭辞（`evc`・`evp`・`evs`・`evt`・`evq`・`evf`）と衝突しない（静的検査と合成検査）。長さは `eva:`＋32＋`:`＋32＋`#n` で約75字（検査で80字以内を確認）。
- 再送（同じ操作者・イベント・operationId・同じ内容）は200で現在の状態を返し、増えない。同一operationIdで内容違いは409 `operationId`。
- Action：`EventAdminGranted`／`EventAdminRevoked`、**EntityId＝`<イベントID>/<利用者ID>`**（イベントID最大128字＋`/`＋利用者ID36字）、ActorId＝操作者。**メール・利用者ID（EntityId以外）・内部IDは監査にもログにも書かない**。`Detail`（N04第3段階）には、サーバーが組み立てた短い要約だけを書く：「追加：表示名」「解除：表示名」（自己解除は「解除：表示名（自己解除）」）。表示名は制御文字を除き40字に切り詰め、未設定・空は「（表示名なし）」。複数の追加・解除は1人1行。冪等再送・変更なしの保存では監査行も `Detail` も増えない。概要・担当管理者は `Detail` 記録済みで、タイムテーブル・設問・登録解除などは後続（N04全体は未完成）。表示名はログへは出さない。

## 仮判断（未決・暫定）

自己解除・0人を許す／追加は有効かつメール確認済みだけ／上限20人／候補は10件・2〜50字・メールは完全一致のみ／流量制限は各30/分（暫定値）／LIKEの大文字小文字の無視はSQLiteの既定（ASCIIのみ。日本語の字種の違いは区別する）／自己解除後の応答は同じ形で `canManage:false`（その後の再送は権限が無いので404）／本文上限8KiB／`adminVersion` は内容ハッシュ（同じ内容へ戻れば同じ版）。いずれも要件の確定で変わりうる。

## 検査

`tests/Sem.EventAdmin.Checks/AdminAssignChecks.cs`（実HTTP経路・合成DB・偽の時計。既存の `integration-checks-dotnet` に載る）。401／限定Cookie403／失効・Stamp不一致・停止中、非担当と不明の同一404（本文・ヘッダー）、各400 code、版409・再送・operationId内容違い、変更なし保存、追加不可の利用者、自己解除・0人、候補（メールを出さない・部分一致0件・完全一致1件・ワイルドカード・10件・既存担当の除外）、流量429（IP・利用者別）、同時保存、トリガー注入での全体ロールバック、監査の複合EntityId、prefix非衝突。静的検査は `scripts/authentication-source-checks.py`。**未実施**：UI接続・ブラウザー検査（PR②）、実DB・実機・人の受入。

## UI接続（WP14 PR②）

編集modeの「イベント限定管理者設定」区画を製品APIへ接続した。変更は `ProductUI/event-view.js`（新規JSなし）と検査（`scripts/event-admin-browser.cjs` の既存step）、docsだけで、固定mock171資産・保存モデル・`Program.cs`・`scripts/cd` は変更していない。

- **DOM**：固定mockの最終DOM（`app.js` の `adminPanel`・`management.js` の `adminSearch`・`ui-layout-refinement.js` の並び）と同じ骨格・クラス・文言。区画の並びは …イベント設問 → イベント限定管理者設定。mockの監査ログ区画は作らない（PR③）。0人は「イベント限定管理者は未登録です。」（mock文言）。
- **下書き**：検索欄（350msのデバウンス、2文字以上でだけ `POST .../admins/candidates`）→候補（**表示名だけ**。メールはAPIが返さず、画面にも出さない。同名の区別は付けない）→選んで「追加」→下書きの一覧へ。各行「解除」も下書き。下書きで追加した人は候補から除く。上限20人はクライアントでも案内する。端末ストレージ・ダミーは使わない。
- **自分の解除**：確認（`window.confirm`。mockに管理者解除の確認が無く、既存の `SemEventView`（タイムテーブルの終了予定超過）の確認手段を踏襲）。取り消すと下書きは変わらない。
- **保存**：「変更を保存」の連鎖は 概要→フェーズ→タイムテーブル→設問→**担当管理者（最後）**。変更が無ければ送らない（追加→解除で元に戻ると未変更）。一部だけ成功したときは「…は保存済みです。担当管理者は未保存です。」と明示する。送信本文は `operationId`・`expectedVersion`・`userIds`（序数順）だけ。
  - 409 `adminVersion`：下書きを保ち、「最新の担当管理者を取得して下書きを重ねる」で最新へ重ねる（他の操作で増えた・減った人は最新に従い、自分の追加・解除だけを重ねる）。自動では上書きしない。409 `operationId`：もう一度保存。
  - 結果不明（通信失敗・5xx・不正な成功応答）：成功と断定せず「保存結果を確認する」で**同じoperationId・同じ内容**を再送する（自動再送なし。保存済みなら二重に保存されない）。
  - 400 `userId`：「追加できないユーザーが含まれています」（無効・メール未確認・不明は区別しない）。403／404／422／429は固定文言で、いずれも下書きを保つ。
- **自己解除後**：保存成功の応答が `canManage:false` なら編集modeを閉じ、閲覧表示へ戻して「担当管理者から外れたため、このイベントは閲覧のみになります。」を出す（全体管理者は常に `canManage:true`。ナビゲーション・再読み込みで消える）。**仮判断**：非公開（Hidden）のイベントは担当を外れると閲覧権限もなくなり、再取得の結果「イベントを表示できません」になるため、この案内は閲覧できるイベントでだけ見える。
- **読取**：編集用取得（`GET .../admins/editor`）は他の編集用取得と同時に並列で行う。失敗は区画だけ失敗表示（再読み込みボタン）で、他の区画・保存は使える。編集中の定期更新・フォーカス更新は既存の `SemEventView.editing()` で止まる。
- **補助DOM（mockに無いもの、最小限）**：①候補の案内文（「2文字以上で入力してください。」「候補はありません。」と、429・権限喪失・取得失敗の固定文言。`.admin-candidates` の中の `p.tiny.muted`）、②読込中・失敗の表示（`#admin-status`・`#admin-retry`）、③409のときだけ出す「最新の担当管理者を取得して下書きを重ねる」（`#admin-reload`）、④自己解除後の通知（`#admin-lost-notice`、`.notice`）。入力欄に `maxlength="50"`・`aria-controls` を付けた。
- **未接続の明示**：編集barの案内・詳細下部の範囲表示から「担当管理者」を外し、「監査ログの閲覧・ヘッダー画像は未接続」を残した（監査ログ区画は編集modeに出さない）。
- **検査**：`scripts/event-admin-browser.cjs`（`SEM_FOCUSED_EVENT_ADMIN`）へ統合。0人→全体管理者が候補検索（表示名の部分一致・メールの完全一致でも結果にメールが出ない）→追加・保存→追加された担当で再ログインして同イベントを編集→自己解除（確認）→閲覧へ戻り、このイベントの管理APIが404→409→最新を読み込む→結果不明の再送→400／403／404／422／429／5xxの表示→編集中のフォーカス更新で下書きが消えない→固定mockとの骨格・スタイル一致（390・1440px、候補の表示を含む）→demoにAPIなし。**未実施**：実DB・実機・人の受入。
