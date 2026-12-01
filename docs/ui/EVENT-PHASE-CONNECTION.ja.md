# 担当管理者によるフェーズ管理（WP10 PR①：サーバーAPI）

要件F04。台帳の完了条件：Hidden／View固定、同時有効1つ、有効中削除禁止、境界時刻の判定。**この文書はPR①（サーバーAPIと合成検査）だけを扱う。採用mockのフェーズ編集UI（`phase-refinement.js`）への接続はPR②で、ProductUI・固定mock171資産・保存モデル（migration）は変更していない。** 作成・概要保存の流儀（仮判断・権限・Audits・冪等）は [イベント作成](EVENT-CREATE-CONNECTION.ja.md)・[概要保存](EVENT-OVERVIEW-SAVE-CONNECTION.ja.md)、読取は [一覧](EVENT-LIST-CONNECTION.ja.md) と同じ。

## 範囲

- 既存の保存モデルだけを使う（新migrationなし）：`Phases(Kind: Hidden/View/Custom, Name, MaxPicks, ActivateAt, DeactivateAt, IsActive, SortOrder, DeletedAt)`。DBが保証するもの：Hidden／Viewは各イベント1行（`Kind` 部分一意索引）、有効行は最大1行（`IsActive=1` の部分一意索引）、削除済みは有効にできない（`CK_Phases_Active`）、固定フェーズは MaxPicks=0・期間なし・削除不可（`CK_Phases_Default`）。
- 新規 `Runtime/EventPhaseEditService.cs`・`EventPhaseEditEndpoints.cs`。サービスは `AddSemEventAdmin()`、エンドポイントは `MapSemEventOverview()` の中から `MapSemEventPhases()` で登録する（実認証モードだけ。demoには存在しない）。`Program.cs` は変更しない。
- **判定規則は既存の `EventListReader.Effective` をそのまま再利用する（複製しない）**。既存と食い違う点は無かった。

## 判定規則（`EventListReader.Effective`）

- 手動上書き（`ManualPhaseOverride=true`）：削除されていない `IsActive` の1行。
- 自動判定：読み取るたびに計算する。`ActivateAt ≦ 現在 < DeactivateAt` のカスタムが候補で、複数なら有効化日時が新しいもの→`SortOrder` が小さいもの→IDの昇順。候補が無ければ `現在 ≧ ScheduledDate` なら View、前なら Hidden。
- 境界：有効化日時ちょうどは有効、無効化日時ちょうどは無効、開始日時ちょうどは View。比較は絶対時刻（`+09:00` 表記と `Z` 表記は同じ時刻）。`OpensAt`・`PlannedEndAt` は判定に使わない。
- `IsActive`・`PhaseKind` は**保存時にだけ書き直すキャッシュ列**。時刻経過で更新する常駐処理は作らない。

## API（実認証モードだけ）

### `GET /api/ui/events/{id}/phases/editor`

読取用の流量制限（`sem-event-read`、固定窓180/分・IP別）、`Cache-Control: no-store`、クエリ・本文は400。

```
{ phases: [{ id, kind, name, maxPicks, activateAt, deactivateAt, sortOrder }],   // 削除済みを除く。日時は明示UTC
  mode: "auto" | "manual", activeId: <manualのときだけ有効行のID／autoはnull>,
  effectiveId: <保存済みの状態を現在時刻で判定した有効フェーズのID>, phaseVersion: <64桁hex> }
```

### `POST /api/ui/events/{id}/phases`

`JsonPostBoundary`（POST限定・本文64KB・application/json・Origin完全一致・CSRF）、IP別（60/分）＋ユーザー別（30/分）の流量制限。

```
{ operationId: <UUID>, expectedVersion: <phaseVersion>, mode: "auto" | "manual",
  activePhaseId: <manualで既存を指す／それ以外null>, activePhaseKey: <manualで新規を指す／それ以外null>,
  custom: [{ id | key, name, maxPicks, activateAt, deactivateAt }],   // 削除しない既存カスタム全件＋新規を並べた完全な一覧
  deleted: [<削除する既存カスタムのID>] }
```

- 項目は固定（余分・欠落・重複・型違いは400。`code` は固定語で入力値は返さない）。新フェーズのIDは**サーバーが生成**し、クライアントから受けない（新規は `key`（英数字・`_`・`-`、64字まで）で指し、有効化の指定も `activePhaseKey`）。
- 成功は200で、`GET .../phases/editor` と同じ形（保存後の状態）を返す。
- `custom` は全件一覧：削除しない既存カスタムの漏れ・不明ID・同じIDの重複・削除との重複は400（`code=custom`）。固定フェーズ（Hidden／View）のIDを `custom` に含める（変更・改名）または `deleted` に含める（削除）のは400。不明・削除済みのIDを `deleted` に含めるのも400。
- 新カスタムは末尾（`SortOrder` 最大＋1。複数なら配列順）。既存の `SortOrder` は動かさない。

### 応答コード

| 状況 | 応答 |
|---|---|
| 未認証・失効・SecurityStamp不一致・停止中 | 401 |
| 登録用・復旧用・初期設定用の限定Cookie | 403 |
| 対象イベントが無い・担当外（担当管理者でも全体管理者でもない） | **同じ本文の404**（入力検査の400より先） |
| 保存済みのフェーズ・開始日時が読取側で判定できない | 422（概要保存と同じ） |
| 版が古い（`phaseVersion` 不一致） | 409 `{ error, code: "phaseVersion", currentVersion }` |
| 有効中の行の削除 | 409 `code=active-phase` |
| 同じ `operationId` で内容違い | 409 `code=operationId` |
| 入力の検査 | 400（`code` は項目名：`operationId`・`expectedVersion`・`mode`・`activePhaseId`・`activePhaseKey`・`custom`・`customId`・`customKey`・`customName`・`customMaxPicks`・`customActivateAt`・`customDeactivateAt`・`customPeriod`・`deleted`・`body`） |
| 流量制限 | 429 |
| 途中失敗 | 500（固定文言。例外本文・入力値を返さず、全体を巻き戻す） |

## 権限（毎回DB。claimを信用しない）

全体管理者（`Users.IsAdmin`）または当該イベントの担当管理者（`EventAdmins`）だけ。通常セッション（Enabled・メール確認・SecurityStamp・失効）と権限をトランザクション内で再確認する。権限が外れた後は古いセッションでも即時に404。権限の無い利用者へ項目の検査結果（400）を返さない。

## 検証（暫定値）

名前はtrim後1〜100字（制御文字・孤立サロゲート不可）、`maxPicks` は -1（無制限）または0〜999の整数、日時は**明示offset付き**ISO（`EventListReader.Instant` の形式・2000〜2100年）で `deactivateAt` > `activateAt`（保存はミリ秒の固定幅UTCで、ミリ秒未満を切り捨てた値で比較）、カスタムは合計50件まで。`activateAt`・`deactivateAt` は null を許す（既存データに期間なしのカスタムがあり得るため。`activateAt` が null のカスタムは自動判定の候補にならず、手動でだけ有効にできる）。

## 保存（BEGIN IMMEDIATE の1トランザクション）

1. セッション・権限の再確認。
2. 冪等キーの照合（後述）。
3. 保存済みの `Effective(now)` が null なら422。
4. 内容版の照合（不一致は409）。
5. 入力の検査（保存済みの状態との突き合わせ。400）。
6. 反映：先に全行の `IsActive` を外し、削除（`DeletedAt` と `IsActive=0` の論理削除だけ。物理削除しない）、既存カスタムの編集（行数1を確認）、新規の追加、最後に有効行の1行へ `IsActive=1`。**有効行はちょうど1つ**（サービス側の不変条件。手動は選んだ行、自動は反映後の判定結果をキャッシュ）。
7. `SessionEvents` の `ManualPhaseOverride`・`PhaseKind`（有効が Hidden なら Hidden、それ以外は View）・`HasEverRegistrationPhase`（後述）を同じトランザクションで書く。
8. `Audits`（後述）。途中失敗は全体をロールバック。

概要・配色・担当管理者・ヘッダー画像・参加者・パート・`SessionEvent.RowVersion` は**変更しない**（検査で不変を確認）。

### 有効中の削除禁止

次の削除は409（`code=active-phase`）で何も書かない：保存済みの状態で今有効な行（`Effective(保存済み, now)`。手動の有効行のほか、時刻によって自動で有効になっているカスタムを含む）、保存後の状態で有効になる行（手動の選択先、編集後の自動判定の結果）。**有効行の削除と別の行への切替を同じ保存で行う要求も409**（保存済みで有効な行は削除しない。切り替えてから、次の保存で削除する）。

## 版（`phaseVersion`）：内容ハッシュにした理由

フェーズ専用の内容版として、`ManualPhaseOverride` とそのイベントの全 `Phases` 行（削除済み含む・ID順）を正規化したJSONのSHA-256（hex）を使う。**`SessionEvent.RowVersion` は使わず上げない**：WP09の概要保存の競合判定（概要の版）と独立させ、概要の編集中にフェーズを保存しても、またその逆でも、互いに409にしないため。保存モデルへ列を足さない（migrationなし）ことと、フェーズ行のどの列が変わっても版が変わることが、内容ハッシュなら両立する。手動⇄自動の切替や、保存時に書き直すキャッシュ（`IsActive`）の変化も版に反映される。

## 再送（冪等）

`Audits.Id = "evp:" + H(操作者|イベントID|operationId) + ":" + H(要求の正規形)`（Hは32桁hex）。同じ接頭辞が既にあれば、正規形も一致なら（`expectedVersion` を含む）200で**現在の状態**を返し何も書かない。違えば409（`code=operationId`）。再送の照合は版の照合より先なので、保存が成功して版が進んだ後の再送も200になる。複数の操作を含む1回の保存は、該当する `Action` を複数行書き、2行目以降のIdは `…#1`・`…#2` の接尾辞で一意にする。**何も変わらない保存（読取どおりの値を返す）は監査を書かない**ため、その `operationId` の内容違いは検出されない（状態を変えないので害はない）。

## 監査（`Audits`）

`PhaseActivated`（手動切替。`EntityId`＝有効にしたフェーズID。自動→手動、または手動で別の行へ切り替えたとき）、`PhaseEdited`（作成・編集。`EntityId`＝フェーズID）、`PhaseDeleted`（`EntityId`＝フェーズID）、`PhaseAutoEvaluated`（手動から自動判定へ戻した。`EntityId`＝イベントID）。**名前・日時・MaxPicksなどの内容は書かない。**

**要件N04は未充足**：`Audits` に変更前後の内容を持つ列が無いため、フェーズの変更内容は記録されない（誰が・いつ・どのフェーズIDへ・どの種類の操作をしたか、までだけ）。変更内容の記録はWP14で判断する（保存モデルの変更が必要で、このPRでは行わない）。

## 仮判断の記録（要確認）

1. **版を内容ハッシュ**にした（上記）。
2. **「日時で再評価」→「自動判定へ戻す」**：採用mockの「日時で再評価」は、製品では `mode=auto` の保存（`ManualPhaseOverride=false`）に置き換える。有効フェーズは保存でも読取でも判定結果が正（UIはPR②）。
3. **`HasEverRegistrationPhase`の解釈**：保存後の有効フェーズが「カスタムで MaxPicks≠0」なら true にする（false へは戻さない）。時刻経過だけでそのフェーズが有効になった場合は、誰も保存しなければ true にならない。**取込（インポート）WPへの申し送り**：この列だけで「参加登録の期間が過去に一度もなかった」と判断できない。取込の可否は、フェーズの有効期間の履歴（ActivateAt・DeactivateAt）も含めて判断すること。
4. **時刻経過のみで有効になったカスタムはDBに記録されない**：自動判定は読み取りごとの計算で、`IsActive`・`PhaseKind` は最後の保存時点のキャッシュ。**参加登録WPは `IsActive` ではなく、トランザクション内で `EventListReader.Effective` を使うこと**。
5. 自動判定のとき、保存時点の判定結果を `IsActive` へキャッシュする（有効行をちょうど1つにする不変条件のため）。読取側はキャッシュを信用しない。
6. `activateAt`・`deactivateAt` は null を許す（上記）。`activePhaseId`／`activePhaseKey` は別項目（`auto` のときはどちらも null）。
7. 上限値（名前100字・50件・MaxPicks 999・本文64KB・流量制限 保存30/分）は暫定値。
8. 通知予約・進行状態（開始・終了の予約など）との連動は**未接続**。フェーズを変えても通知予約は変わらない。
9. 削除は論理削除だけで、削除済みのフェーズの復元・一覧は提供しない。`SongParts`・`RegistrationOperations` の参照は保たれる。

## 検証経路

- `tests/Sem.EventAdmin.Checks`（CIの `integration-checks-dotnet`。`PhaseChecks.cs`）：未認証401・限定Cookie403・失効／SecurityStamp／停止中401・他イベントの管理者／一般利用者／権限の外れた管理者／不明IDが同じ404・フェーズ不整合422／全体管理者は全イベント可／境界時刻（開始・有効化・無効化の ±1ミリ秒・同時刻のSortOrder・ID順・offset表記・開場と終了予定が判定に影響しない）／手動切替・自動判定へ戻す（`ManualPhaseOverride`・有効行1つ・`PhaseKind`・`HasEverRegistrationPhase`）／有効中の削除409／固定フェーズの変更・削除400／論理削除と既存割当の保持／概要・配色・担当・`RowVersion` の不変／版競合409・概要保存との非干渉／冪等（再送200・内容違い409・複数行の監査）／同時保存（複数ラウンドで成功1件・有効行は常に1つ）／途中失敗のロールバック（トリガー注入）／検証400（各項目・境界値・全件一覧）／CSRF・Origin・クエリ・本文上限・Content-Type・method・流量制限429／ログ・応答・Auditsに入力値を出さない／保存後の既存の一覧・詳細の読取への反映。
- `scripts/authentication-source-checks.py`：実認証モードだけで登録・`IsAdmin`／`Admins` をDBで再確認・`Effective` の再利用・物理削除をしない・`RowVersion` を扱わない・IDをクライアントから受けない・Auditsへ内容を書かない・ログを書かない。

## 未確認

PR②（フェーズ編集UIの接続）、実機・実volume・公開環境での確認、担当管理者の割当（WP14）、Auditsへの変更内容の記録（N04・WP14）、通知予約・進行状態との連動、参加登録（申込み）側での `Effective` の利用、取込WPでの `HasEverRegistrationPhase` の扱い、大量データ時の性能。
