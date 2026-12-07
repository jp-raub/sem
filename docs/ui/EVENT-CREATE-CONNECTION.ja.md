# 全体管理者によるイベント作成（WP09 PR①）

要件F04。固定mock171資産は変更せず、既存の一覧画面の「＋ 新規イベント作成」と採用mockの作成モーダルを、製品の作成APIへ接続する。mockのlocalStorage・模擬作成は製品へ流用しない。読取側は [一覧の接続](EVENT-LIST-CONNECTION.ja.md)・[詳細の接続](EVENT-DETAIL-CONNECTION.ja.md)・[概要入力](EVENT-OVERVIEW-INPUT.ja.md)。

## 範囲

- **含む**：全体管理者によるイベントの新規作成（題名・開始日時・開場日時〔任意〕・演奏パート）。作成直後のイベントは非公開（開始前）で、既存の一覧・詳細・概要の読取APIにそのまま現れる。
- **含まない（別PR・保留）**：概要の保存（WP09 PR②）、担当管理者の割当（WP14）、ヘッダー画像（10MiBの扱いは保留のまま着手しない）、テーマ行・通知・進行・受付の状態行の作成、場所の入力（下記）。
- 新しいmigration・モデル変更は無い（77型・43 migrationのまま）。`src/Sem.Storage`・`Sem.Authentication`・`Sem.Hosting`・`Program.cs`・`wwwroot/` は変更しない。

## API（実認証モードだけ。demoには存在しない）

実装は `Runtime/EventCreationService.cs`・`EventCreationEndpoints.cs`。`MapSemEventList()`（製品の `Program.cs` からのみ呼ばれる）が `MapSemEventCreation()` を、`AddSemProfileEdit()` が `AddSemEventAdmin()` を呼ぶ。

### 権限

**全体管理者（`Users.IsAdmin`）のみ。** claimを信用せず、毎回DBから確認する（書込みは BEGIN IMMEDIATE の中で、セッション〔Enabled・EmailConfirmed・SecurityStamp・失効〕と `IsAdmin` を再確認する）。通常セッションだけで、登録用・復旧用・初期設定用の限定Cookieは403。未認証・失効・SecurityStamp不一致・停止中は401、全体管理者でない（一般利用者・担当管理者）は403。入力検査（400）より先に権限を確認するため、非管理者へ項目の検査結果は返さない。

### `GET /api/ui/event-creation/editor`

全体管理者専用・no-store・クエリと本文は拒否。応答は `{version, presets:[{id,name,category}]}`。`version` は `PartPresetStates.RowVersion`、`presets` は削除されていない `PartPresets`（表示順）。作成モーダルを開く直前に取得する。

### `POST /api/ui/events`（一覧の `GET` と同じパス）

共通の `JsonPostBoundary`（POST限定・クエリ禁止・`application/json`・本文32KiB・Origin完全一致・`X-CSRF-TOKEN`＋Antiforgery）。応答は全て `Cache-Control: no-store`。本文は厳密で、余分・重複・欠落・型違いは400。

```
{ "operationId": "<UUID>", "title": "...", "scheduledDate": "2030-05-06T19:00:00+09:00", "opensAt": "...|null",
  "location": "", "presetVersion": 0, "presetIds": ["preset-vo", ...], "addedParts": [{"name":"Sax","category":"Play"}] }
```

イベントIDは**サーバーが生成**する（クライアントの指定は受けない。`id`・`eventId` 等の項目は400）。

| 項目 | 検査（400のとき `code` は項目名。入力値は返さない） |
|---|---|
| `operationId` | UUID形式（ゼロ不可。大文字小文字は同一視） |
| `title` | trim後1〜200字・制御文字（改行含む）不可 |
| `scheduledDate`／`opensAt` | `EventListReader.Instant` と同じ形式（明示offset付きISO）。UTCで2000年1月1日〜2100年12月31日。`opensAt` は `null` 可で、`scheduledDate` 以前（同時刻可） |
| `location` | trim後0〜200字（下記） |
| `presetVersion` | 0以上の整数。現在の版と違えば**409**（`code:"presetVersion"`） |
| `presetIds` | 重複なし・現在有効なプリセットだけ（不明・削除済みは400）。合計は追加パートと併せて50件以下 |
| `addedParts` | `{name,category}` だけ。名前はtrim後1〜40字・`< > & " ' \|` と改行・制御文字は不可（mockのsafeName）、分類は `Sing`／`Play`。正規化後（大文字化）の名前は、追加同士・選択したプリセットとも重複不可 |

題名・場所の重複は許す（別イベントとして作る）。**過去の開始日時での作成も許可**する（mockどおり）。この場合は自動判定により作成の直後から「閲覧」（View）として一般利用者にも見える。

| 結果 | 内容 |
|---|---|
| 200 | `{id}` だけ。再送（下記）も200 |
| 400 | `{error, code}`。入力値・SQL・例外本文は返さない |
| 401／403 | 未認証・失効・停止中／限定Cookie・全体管理者でない |
| 409 | `code:"presetVersion"`（プリセット更新済み）／`code:"operationId"`（同じoperationIdで内容が違う） |
| 429 | IP別（既定60/分）・ユーザー別（作成は既定10/分、編集用読取は30/分）の流量制限 |
| 500 | 固定文言。全体を巻き戻す |

### 同時に作る行と作らない行

1つのコミットで次を追加する。途中で失敗したら全体を巻き戻す（トリガー注入で全表が増えないことを検査）。

- `SessionEvents`：`Id`＝サーバー生成のGUID、`PhaseKind=Hidden`、`ManualPhaseOverride=false`、`ImportHistoryKnown=true`、`HasEverRegistrationPhase=false`、`CreatedAt`＝UTC、`RowVersion=1`。日時は固定幅のUTC文字列（`yyyy-MM-ddTHH:mm:ss.fffZ`）で保存する。
- `Phases`：`Hidden`（名前「非表示」・有効）と `View`（名前「閲覧」・無効）。既存の命名（`{eventId}:hidden`／`:view`）と制約（Hidden／Viewの一意索引・`CK_Phases_*`）に合わせる。Custom期間は作らない。
- `EventPartDefinitions`：選択したプリセットのコピー（`SourcePresetId` 設定・プリセットの表示順）＋追加パート。`(EventId, NormalizedName)` の一意索引に違反しないよう、保存前に正規化名の重複を拒否する。
- `Audits`：`Action=EventCreated`、`ActorId`＝作成者、`EntityId`＝イベントID。`Detail`（N04第5段階）は「イベント作成：タイトル」（制御文字を除き40字）だけ。**場所・日付・パート名は書かない。**

作らない行：`EventAdmins`（担当管理者はWP14。作成直後は担当者なしで、全体管理者だけが見える）、テーマ行、ヘッダー画像、通知・進行・受付の状態行。

### 冪等性（migrationなし）

`Audits.Id = "evc:" + H(操作者|operationId) + ":" + H(要求の正規形)`（Hは SHA-256 の16進小文字の先頭32字。全体で69字。`Audits.Id` はTEXT・長さ制約なし）。同じトランザクション内で `evc:`+H(操作者|operationId)+`:` の接頭辞を検索し、

- 一致＋要求の正規形も一致：書かずに元のイベントIDを200で返す（再送）。プリセットが更新された後の再送も同様（版の照合より先に判定する）。
- 接頭辞だけ一致（内容が違う）：409（`code:"operationId"`）。
- 別の全体管理者の同じoperationIdは別の操作として扱う（操作者をキーに含める）。

要求の正規形では、プリセットの並びは集合として扱い、追加パートは正規化名で固定する。BEGIN IMMEDIATEで直列化するため、同じoperationIdの同時送信は1件だけ作られる。失敗（ロールバック）は記録を残さないので、同じoperationIdで作り直せる。

## 画面（`ProductUI/event-view.js`・`authentication.js`）

採用mockの最終DOM（イベント名・開始日時・演奏パートの選択と追加・開場日時、`compact-caption`・`field-status`・`field-help`）だけを使い、DOMは足さない。

- 「＋ 新規イベント作成」は全体管理者のときだけ表示・有効（これまでは無効）。一般利用者・担当管理者には表示しない。開く直前に編集用読取を取得してから描画する。
- **場所**：採用mockの最終の作成モーダルには場所の入力欄が無い（`completion.js` が除去し、概要編集で後から入力する）ため、場所は空で作成する（APIは `location` に空文字を許す）。
- **カレンダーピッカーは未接続**（日時はテキスト入力 `yyyy/MM/dd HH:mm`、Asia/Tokyo。概要編集と同じ）。
- 送信前にクライアントでも検査し（日時の存在・範囲、題名、パート名・重複）、項目別の固定文言をモーダル内のエラー欄へ出す。**入力値はエコーしない。** 送信中はボタン・入力を無効化し、Escape・背景・キャンセルでは閉じない（二重クリックも1回だけ送る）。
- 成功したら `#/events/{id}` へ移動し、一覧へ戻ると再取得される。
- 失敗は区別して表示する：400（項目別）、409プリセット更新（開き直しを案内。再送不可）、409operationId、401（再ログイン案内・私的表示を消去）、403（全体管理者でなくなった）、429、通信失敗・5xx・不正な成功応答は**結果不明**（成功と断定せず、入力を固定して「結果を確認する」で**同じoperationIdと同じ内容**を再送し、作成済みなら元のIDへ移動する。新しいIDで再実行しない）。400・401・403・429・プリセット409だけは「何も書かれていない」と言えるため、次の送信で新しいoperationIdを使う。
- localStorage・sessionStorageを使わない。operationIdはクライアントで生成し、URL・DOM・consoleに出さない。

## 仮判断の記録（要確認）

1. **過去の開始日時での作成を許可**する（mockどおり）。自動判定で即「閲覧」になる。
2. **担当管理者は空**で作る（WP14で割り当てる）。作成者本人も担当にしない。
3. **`Audits.Id` を冪等キーに流用**した（新しい表・migrationを足さないため）。`Audits` に一意索引・長さ制約が無いことと、IDを主キー（TEXT）として使えることに依存する。将来 `Audits` の主キーの扱いを変える場合は再検討する。
4. **文字数の上限は暫定値**：題名200字、場所200字、パート名40字（DBのCHECK制約と同じ）、パート合計50件、本文32KiB、流量制限（IP別60/分・作成10/分・編集用読取30/分）。
5. **場所は空を許す**（上記。要件の「場所」入力は概要編集のPR②で保存する）。
6. 制御文字・孤立サロゲートを題名・場所・パート名で拒否する。
7. 開始日時の範囲は **UTC** で2000〜2100年（日本時間の2000/01/01 00:00はUTCで1999年のため不可）。

## 検証経路

- `tests/Sem.EventAdmin.Checks`（CIの `integration-checks-dotnet`。PR②の検査も同じprojectへ追加する）：未認証401・限定Cookie403・失効・SecurityStamp・停止中の全体管理者は401／権限が外れた後・一般利用者・担当管理者は403／正常系（作成→既存の一覧・詳細・概要の読取に現れる。Phases・パート定義・Auditの内容と全表の行数）／検証400（各項目・境界値・重複パート・不明preset・日時範囲）／presetVersion不一致409／冪等（再送200・内容違い409・同時の二重送信で1件）／同時作成（複数ラウンドで別ID・一意索引違反なし）／途中失敗のロールバック（トリガー注入）／CSRF・Origin・クエリ・本文上限・Content-Type・余分な項目／流量制限429／IDをクライアントが指定できない／応答・ログ・監査に入力値なし／ヘッダー画像・EventAdmins・テーマ行を作らない。
- `scripts/event-admin-browser.cjs`（CIの `acceptance-browser-events` の専用step。`SEM_FOCUSED_EVENT_ADMIN=1`）：担当管理者に入口なし→全体管理者で入口有効→モーダルで入力・パート追加／OFF→二重クリックで1件→詳細へ移動・一覧に現れる／クライアント・サーバーの項目別エラーとDB不変／応答喪失後の同じoperationIdでの確認再送（二重に作らない）／プリセット更新409／送信中に閉じられない／失効後の送信は401案内／demoに新API・製品UIなし／2幅で固定mockの作成モーダルと採用スタイルが一致／URL・DOM・console・Web Storageに入力値・operationIdなし。
- `scripts/authentication-source-checks.py`：実認証モードだけで登録・IDをクライアントから受けない・`IsAdmin` をDBで再確認・Auditsへ題名等を書かない・状態行を作らない。

## 未確認

実機・実volume・公開環境での確認、担当管理者の割当（WP14）、概要の保存（PR②）、ヘッダー画像（保留）、カレンダーピッカー、大量イベント時の性能は未実施・未接続。
