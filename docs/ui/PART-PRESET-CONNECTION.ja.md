# 全体管理者によるパートのプリセット管理（WP11 PR①：サーバーAPI）

要件F05（パート定義・既存枠の保護）・F12（プリセットは全体管理者が管理）・D02（プリセットは独立した版で照合）。固定mock171資産・ProductUI・保存モデル・migrationは変更しない。UI接続はPR②。作成側は [イベント作成の接続](EVENT-CREATE-CONNECTION.ja.md)。

## 範囲

- **含む**：パートのプリセットの追加・改名・分類変更・削除（論理削除）・並び替え。1回の保存で配列全体を送る一括保存。
- **含まない**：
  - **イベント内の定義（`EventPartDefinitions`）を作成後に書き換えるAPI**（最終mockに編集画面が無い）。作成時のコピー（`POST /api/ui/events`）が唯一の書込み経路で、静的検査と合成検査（ルート一覧）で固定する。これにより「使用中の定義の削除・分類変更の禁止」は、そもそも変更経路が無いことで成り立つ。
  - プリセットの「有効／無効」の切替（mockに無い。削除＝論理削除だけ）。
  - 曲ごとのパートON/OFF（`SongParts` の作成・削除。WP12）、兼務判定への `Category` の利用（WP15）、担当管理者の割当（WP14）。

## API

実認証モードだけ（`AddSemEventAdmin()` にサービスを追加し、`MapSemEventCreation()` から `MapSemPartPresets()` を呼ぶ。demoには存在しない）。

| 経路 | 内容 |
|---|---|
| `GET /api/ui/event-creation/editor` | **既存を再利用**（読取は新設しない）。`{presets:[{id,name,category}], version}`。応答のキー集合は変更していない。有効なプリセットを表示順で返す。 |
| `POST /api/ui/part-presets` | 本文 `{operationId, version, presets:[{id\|null, name, category}]}`。**配列の順序がそのまま表示順**。配列に無い既存のプリセットは削除（`DeletedAt`＝論理削除。物理削除しない）。`id:null` は新規でIdはサーバー生成（GUID）。応答200 `{version, presets}`（保存後の状態）。 |

- 境界は `JsonPostBoundary`（CSRF・Origin・Content-Type・本文上限32KiB・クエリ拒否）。流量制限は `EventCreationEndpoints.Policy`（IP別）＋ユーザー別（`PartPresetSaveUserPermitLimit`、暫定30回/分）。応答は `no-store`。
- 本文は厳密：キー一致（余分・重複・欠落は400）。要素は `id`・`name`・`category` の3キーだけ。
- 検査の順序（権限が先）：流量 → 権限（401／403）→ 入力形式の検査（400）→ トランザクション内で権限の再確認 → 冪等照合 → 版照合（409）→ 保存済みとの突き合わせ（不明・削除済みのIdは400）。

### 検証規則（暫定値を含む）

| 項目 | 規則 | コード |
|---|---|---|
| 名前 | trim後1〜40字。`< > & " ' \| 改行`・制御文字・孤立サロゲートを拒否（採用mockの safeName と保存モデルのCHECKに合わせる）。 | `name` |
| 重複 | `EventCreationRules.Normalize`（`ToUpperInvariant`）後の名前が、有効なプリセットの中で一意。**削除済みの名前は再利用できる**（部分一意索引 `DeletedAt IS NULL`）。 | `duplicate` |
| 分類 | `Sing`／`Play`（厳密一致）。 | `category` |
| 件数 | 有効なプリセットは50件以下（作成エディターの上限と同じ）。**0件は許可**。 | `count` |
| Id | 同じIdの重複、不明なId、論理削除済みのId（復活させない）は400。 | `presetId` |
| その他 | `operationId`（GUID・ゼロ不可）、`version`（0〜2^53の整数）、本文の形。 | `operationId`・`version`・`body` |

400は項目別の固定コードだけ（`{error, code}`）を返し、**入力値・例外本文をエコーしない**。ログにも入力値を出さない。

### 409

- `presetVersion`：`PartPresetState.RowVersion` と本文の `version` が違う。応答に `currentVersion`（現在の版）を付ける。
- `operationId`：同じ（操作者, operationId）で内容が違う。

## 権限

全体管理者（`Users.IsAdmin`）だけ。毎回DBで確認し、claimを信用しない（トランザクション内でも再確認）。未認証・失効・SecurityStamp不一致・停止中は401、限定Cookie（登録・復旧・初期設定）は403、一般利用者・担当管理者は403。イベントという資源が無いため、他のイベント管理APIの「非担当は404」統一の対象外。権限確認は入力検査（400）より先で、権限の無い利用者へ検査結果を返さない。

## 版（`PartPresetState(Id=1).RowVersion`）

- 内容ハッシュは使わず、既存の `RowVersion` を照合する（D02：プリセットは独立した版）。
- **実際に変更があったときだけ+1**。変更の無い保存（同じ内容の再保存）は200で、版・行・監査のどれも動かさない（冪等）。変更なしでも版が古ければ409。
- 版が上がると、開いたままのイベント作成モーダルは既存どおり `409 presetVersion` になり、開き直しで最新を取得する（作成側の既存挙動のまま）。

## 一意索引の一時違反を避ける処理順

同じ保存の中の名前の入替え（A↔B）・循環・玉突き・「削除してから同名を追加」は、更新順次第で部分一意索引（`NormalizedName`、`DeletedAt IS NULL`）に**一時的に**違反し得る。全体を1つの BEGIN IMMEDIATE の中で次の順に処理する。

1. 削除（`DeletedAt` を付ける）。以後その名前は一意索引の対象外。
2. `NormalizedName` が変わる行を一時値 `~tmp:` ＋Id にする（大文字化した実名は小文字の `t` を含まないので一時値と衝突しない）。
3. 全ての既存行を最終値（名前・正規化名・分類・表示順）にする。
4. 新規を追加する。

最終状態の一意性は入力検査（正規化名の重複拒否）で保証済みなので、2→3 の間に衝突は起きない。失敗時は全体をロールバックし、一時名は残らない。

## 冪等と監査

- `Audits.Id = "evs:" + H(操作者|operationId) + ":" + H(要求の正規形)`（H＝SHA-256のhexの先頭32字。migrationなし。`evs:` は他に未使用）。複数行の保存は先頭行がこのキー、以降が `#1`、`#2`…。
- 同一要求の再送は200で**現在の状態**を返す（反映は1回だけ）。同一operationIdで内容違い（並びだけの違いも内容違い）は409（`operationId`）。同じ内容の同時送信も1回だけ反映される。
- 変更の無い保存は監査を書かないため、そのoperationIdの再利用は検出されない（何も書かない保存なので安全）。
- Action：`PartPresetUpdated`（追加・改名・分類変更。EntityId＝プリセットId）／`PartPresetMoved`（残る既存行どうしの相対順が変わったとき1行。EntityId＝`site`）／`PartPresetDeleted`（EntityId＝プリセットId）。**名前・分類は書かない**（N04：変更内容の記録は未充足のままWP14で判断）。

## 既存イベントの保護

`SessionEvents`・`EventPartDefinitions`・`SongParts`・`Songs`・`Phases` へは一切書かない（`SessionEvent.RowVersion` も動かさない）。`SourcePresetId` にFKは無いため、プリセットの削除・改名・分類変更は、コピー済みの定義へ波及しない。合成検査は、既存イベントとその枠（割当済み・未割当）の**全列**が保存の前後で同一であることを確認する。保存後に作る新規イベントは新しい内容でコピーされる。

## 仮判断

- イベント内の定義を作成後に書き換えるAPI・画面は作らない（最終mockに無い）。
- プリセット0件を許可する（イベントはプリセットなしでも、追加パートだけで作成できる）。
- 50件・40字は暫定値（作成エディターの上限・保存モデルのCHECKと揃えた）。
- 版は `PartPresetState.RowVersion` を使い、変更があった時だけ+1。
- 本APIのキー名・400のコード名（`name`・`duplicate`・`category`・`count`・`presetId`・`operationId`・`version`・`body`）はPR②のUI接続で必要なら既存検査と同じPRで見直す。`operationId`・`version` の形式違いも項目別コードで返す（作成APIと同じ流儀）。
- 他WPとの境界：WP12は曲のパートON/OFF（`SongParts` の作成・削除、既存枠の保護）、WP15は `Category`（Sing／Play）を兼務判定に使う。WP14は担当管理者の割当と、監査へ変更内容を書くかの判断。本PRはこれらに触れない。

## 検査

- `tests/Sem.EventAdmin.Checks/PresetChecks.cs`（実HTTP経路・合成DB）：認証・権限（未認証・限定Cookie・失効・停止・SecurityStamp・降格・一般・担当）／検証の境界（40字・41字・50件・51件・大文字小文字の重複・禁止文字・制御文字・不明な分類・Id）／入替え・循環・玉突き・削除後の同名再追加／順序／版（409・変更なしは据え置き・変更で+1）／冪等（再送200・内容違い409・同時の二重送信）／同時保存（同じ版から成功1件）／途中失敗のロールバック（トリガー注入）／既存イベントの全列不変／保存後の作成（新しい内容でコピー・古い版は409）／論理削除／監査に名前が無い／境界（CSRF・Origin・クエリ・本文上限・Content-Type・method）／流量制限429／ルート一覧に定義を書く入口が無い。
- `scripts/authentication-source-checks.py`：明示認証モードだけで登録、`IsAdmin` のDB確認、BEGIN IMMEDIATE・版照合・一時名・反映順、イベント関連の表へ書かない、Auditsに名前を書かない、`EventPartDefinitions` を書く経路が作成API以外に無いこと。
- demoに存在しないことは `scripts/event-admin-browser.cjs`（`SEM_FOCUSED_EVENT_ADMIN=1`）のdemo区間で確認する。

## 未確認

UI（サービス管理のパートプリセット編集画面。mockの `preset-refinement.js`）への接続（PR②）、実機・実volume・公開環境、人の受入、大量データ時の性能、監査への変更内容の記録（N04・WP14）。
