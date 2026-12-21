# イベント詳細のタブ整理：代理登録のタイムテーブル移行（T28）と「参加者」タブへの統合（T55）の設計

## 位置づけ

イベント詳細の2つの変更を、どの順序・どのPRで、**CIでしか動かないブラウザー検査を壊さずに**進めるかを決める設計書。**この文書自体はコード・migration・検査を変更しない。**

- **T28**：「イベント」タブのタイムテーブルから代理登録・代理の削除・代理の回答更新を行えるようにし、今の「代理登録」タブをなくす。
- **T55**：「参加者名簿」タブと「チェックイン」タブを、タブ名「参加者」の1つにまとめる。1つの表に受付状態の列と受付操作（管理者だけ）を置く。

表記：**【事実】**＝このリポジトリのコード・検査・docsで確認した（ファイル・行を併記）。**【要件】**＝Notion「要件・整合性・テスト観点」（2026-12-15 17:47 編集版を取得して確認）。**【推測】**＝コードから見込んだもので、実行して確かめていない。**【未確認】**＝確かめていない。ブラウザー検査はこの環境では実行していない（CIでのみ動く）。行番号は `origin/main`＝`3973d04` 時点。

### 根拠（利用者の確定回答と要件）

| 根拠 | 内容 | 確認方法 |
|---|---|---|
| **Q03＝A** | 代理登録をすべてタイムテーブルへ移し、今のタブはなくす | ダッシュボードのタスクデータ T28（`blocker` 欄に「Q03=A：代理登録をすべてタイムテーブルへ移し、今のタブはなくす」）。Notion「改修要望まとめ｜2026-12-12〜13の利用者確認」の検索結果に、元の問い「代理登録：削除と回答の更新もタイムテーブル側に置くか。いまのタブを残すか。」が見えた（本文全体は読んでいない）。Notionの台帳行「代理登録｜イベントタブのタイムテーブルから登録できるようにする」（2026-12-12）は「着手時に確認：既存タブを残すか、代理の削除・回答の更新をどこに置くか」としており、Q03＝Aがその答え。 |
| **Q11＝A** | タブ名「参加者」。1つの表に受付状態の列と受付操作（管理者だけ） | ダッシュボードのタスクデータ T55（`blocker` 欄）。**Q11の問い・選択肢の原文は読めなかった**（依頼データには回答済みの質問が残っておらず、Notionの検索でも見つからなかった）。以下は要件 F13 の記述を根拠にする。 |
| 【要件】F13「イベント画面」 | 「『参加者名簿』と『受付（チェックイン）』を、タブ名『参加者』の1つにまとめ、1つの表に受付状態の列と受付操作（管理者だけ）を置く。**一般参加者は今の名簿と同じ見え方。**当日進行は参加者向け・管理者向けの別タブにする。代理登録はタイムテーブルへすべて移し、今のタブはなくす。」 | 要件ページ本文 |
| 【要件】F07 | 公開参加者名簿は現在の演奏／観覧を1人1行にまとめ、曲と全パートを表示する。**受付詳細・メール・管理者専用回答を混ぜない。** | 同上。統合後も一般参加者へ受付列を出さない根拠 |
| 【要件】F09・U07 | 受付は表示名／読み検索、申込み・現在受付・直近読取・受付完了記録・操作の表、読取履歴と完了／取消履歴を分け、QR／手動の本人確認は中央モーダル | 同上 |
| 【要件】U02 | タブは権限と開催条件に合わせて提供。イベント×本人×ブラウザータブ単位で選択だけ記憶し復元。他人の管理タブや権限外パネルを生成しない | 同上 |
| 【要件】U01（2026-12-16 方針変更） | 採用mockは原本ではない。画面は製品側（ProductUI）だけで変え、mockと食い違ってよい | 同上・CLAUDE.md「守ること1」 |
| 【要件】F06・F11 | 管理者の解除は対象と理由を明示し監査。代理の変更は本人へ通知（既存の代理登録設計で実装済み） | 同上・[代理登録の設計書](PROXY-REGISTRATION-DESIGN.ja.md) |

関連タスク（ダッシュボード）：**T27**（ユーザー用と管理者用のタブの見分け）、**T53**（受付・当日進行・通知のタブ選択も記憶・復元）、**T56**（管理者だけの「監査」タブ。「タブ化は既存ブラウザー検査（data-ops-tab）への影響が大きく後回し」と記録あり）、**T66**（タイムテーブル表示を流用した通知設定の列）。いずれもタブ列・タイムテーブルに触れるため、本設計の順序に合わせる（6章）。

## 1. 現行実装の事実

### 1.1 読んだファイル

- `src/Sem.Web/ProductUI/event-view.js`（全3049行のうち、以下の行）
- `src/Sem.Web/Runtime/EventDetailReader.cs:12,59,74-91`、`ReceptionListReader.cs:46-102`、`Proxy*Endpoints.cs`、`Reception*Endpoints.cs`・`Checkin*Endpoints.cs` の `Route`
- `src/Sem.Web/Program.cs:70-112`（ProductUI の配信は実認証モードだけ）
- `tests/Sem.Authentication.Fixture/Program.cs:79`、`EventListFixture.cs:11-20`
- `scripts/*.cjs` のうち 2章・4章で列挙したもの、`scripts/authentication-source-checks.py`、`scripts/browser-ci-checks.py`、`scripts/ui-inventory-checks.py`、`scripts/ui-inventory-browser.cjs`、`tests/fixtures/ui-route-baseline.json`、`.github/workflows/main-integration.yml:38,165,300-430,511-557`
- `docs/ui/PROXY-REGISTRATION-DESIGN.ja.md`（1〜3章・6章）、`docs/ui/RECEPTION-CONNECTION.ja.md`（見出し）、`docs/ui/IMPLEMENTATION-MAP.ja.md:44,274-310,546-550`

### 1.2 タブ列の構成【事実】

| タブ | DOM | 作る場所 | 表示条件 | 記憶 |
|---|---|---|---|---|
| イベント | `button[role=tab][data-event-tab="main"]`／パネル `.event-layout` | `render()` のテンプレート（`event-view.js:36`） | 全員 | `sem-event-tabs-v1` |
| 参加者名簿 | `button[data-event-tab="roster"]`／パネル `section.panel.roster-panel` の `#roster-content` | 同上（`:36`）、表は `roster()`（`:49`） | 全員 | 同上 |
| チェックイン | `button[data-ops-tab="checkin"]`／`section.panel.operations-pane[data-ops-pane="checkin"]` | `ckBuild`（`:1865-1886`）。`nav.append(tab)`・`layout.after(pane)` | `v.canManage` のときだけ（`ckMount` `:1857-1864`） | **しない** |
| 当日進行 | `data-ops-tab="progress"` | `pgBuild`（`:1391-1400`）。`nav.insertBefore(tab, [data-ops-tab="messages"])` | 開催日（JST）の前後で、GETの応答が `eventDay:true` のとき | しない |
| 参加者への通知 | `data-ops-tab="messages"` | `nxBuild`（`:1964-`） | `canManage` | しない |
| バックアップ | `data-ops-tab="backup"` | `bkBuild`（`:2173-2182`）。`nav.append(tab)` | `canManage`、かつ非同期の確認（`bkProbe`）の後 | しない |
| 代理登録 | `data-ops-tab="proxy"`／`[data-ops-pane="proxy"]` | `pxBuild`（`:2536-2546`）。`nav.append(tab)` | `canManage` | しない |

- 並び：`ckMount→pgMount→nxMount→bkMount→pxMount` の順に毎回の再描画で付け直す（`:50`）。管理者の典型的な並びは「イベント／参加者名簿／チェックイン／（当日進行）／参加者への通知／（バックアップ）／代理登録」。バックアップは非同期の確認後に付くため、初回描画では末尾になりうる【推測】。
- 選択の排他：`opsDeactivate`（`:1357-1359`）が `[data-event-tab],[data-ops-tab]` 全体から1つだけ選ぶ。キー操作は `opsKeys`（`:1360-1362`）で全タブを巡回。
- 記憶：`selected()`（`:24`）は `'roster'` 以外を `'main'` に読み替える。`remember()`（`:25`）は `data-event-tab` のクリックだけが呼ぶ（`:47`）。**運営タブ（`data-ops-tab`）の選択は記憶されず、URL（hash）にもタブを表す部分は無い**。したがって「代理登録」タブへの深いリンク・記憶された選択は存在しない。
- 権限喪失：各運営タブは 403／404 で自分のタブ・パネルを取り除き、選択中だったら「イベント」タブへ戻す（`ckGone` `:1888`、`pxGone` `:2534`、`pgDrop` `:1385`）。

### 1.3 タイムテーブルの枠の描画【事実】

`render()` の `rows`（`event-view.js:35`）で、曲行×パート定義ごとに次の3種類を出す。

| 枠の状態 | 条件 | DOM |
|---|---|---|
| 空き | `s.displayName===null` | `enCell`（`:99`）＝`button.cell.empty[data-slot][aria-pressed]`「＋ 選択」。本人の演奏登録の選択（`en.selected`）に使う |
| 登録済み（編集モード・管理者） | `editingOverview&&rl&&s.userId` | `rlCell`（`:1010`）＝解除候補（編集モードの理由つき解除。保存はタイムテーブルの保存要求に載る） |
| 登録済み（通常） | 上記以外 | `span.assigned-profile > button.cell.occupied[data-person]`。クリックでプロフィール |

- 詳細DTOの枠 `PublicSlot(Id,SongId,DefinitionId,DisplayName,IsOwn,UserId)`（`EventDetailReader.cs:12,88`）は、**閲覧者の権限によらず `UserId` を含む**。名簿 `participants[{id,displayName,spectator,songs}]` も同じDTOにある。
- 「代理登録」タブは、詳細の `v.slots` から空き枠を作り（`PX_RES` 周辺 `:2617-` の注記）、選んだ対象者に対して送る。

### 1.4 代理登録タブとAPI【事実】

| 操作 | 画面 | API（サーバー） | 権限 |
|---|---|---|---|
| 対象者の検索 | `#proxy-query`→`#proxy-candidates [data-proxy-user]` | `POST /api/ui/events/{id}/proxy/subjects/search`（`ProxySubjectEndpoints.cs:25`） | 全体管理者・担当管理者。他は404 |
| 対象者の現状（登録パート・回答。閲覧を監査） | `#proxy-subject` | `POST …/proxy/subject`（`:30`） | 同上 |
| 代理登録 | `#proxy-register`→確認ダイアログ（`#dialog`、理由必須） | `POST …/proxy/registrations`（`ProxyRegistrationEndpoints.cs:29`）。本人への通知を強制 | 同上 |
| 代理の削除 | `[data-proxy-release]`→確認ダイアログ | 既存 `POST …/releases` | 同上 |
| 代理の回答更新 | `#proxy-answers-edit`→下書き→確認ダイアログ（差分・理由） | `POST …/proxy/answers`（`ProxyAnswersEndpoints.cs:30`）。`expectedAt` の競合は409 `answerChanged` | 同上 |
| 本人への表示 | YOUR ENTRY の `#proxy-changes`（`proxyHTML` `:8`） | 詳細DTOの `proxyChanges` | 本人だけ |

- 画面の状態はクロージャ `px`（`:2511`・`pxMount` `:2525-2532`）のメモリだけ。対象者IDは本文だけに入れ、URL・ストレージへ出さない（`:2501-2507` の注記）。
- **編集モード中は代理登録タブのボタンを無効にする**（`pxMount` `:2525-2532`）。
- 案内文：`#detail-scope` は「管理者による代理登録も接続済みです（編集モードから行います）」、`#entry-scope` は「管理者による代理登録は接続済みです（管理者は編集モードから行えます）」（`:36`・`:116`）。**実際の入口は編集モードではなく「代理登録」タブで、案内文は現状でも実態と食い違っている**。

### 1.5 名簿とチェックインの表【事実】

| | 参加者名簿（全員） | チェックイン（管理者） |
|---|---|---|
| データ | 詳細DTOの `v.participants`（`EventDetailReader.cs:78-81`。削除されていない曲・定義の演奏者＋観覧者） | `GET /api/ui/events/{id}/receptions`（`ReceptionListReader.cs:46-52`。同じ定義の演奏者＋観覧者、読みの順。最大5000件） |
| 列 | 表示名（プロフィールへのリンク）／参加種類（並べ替え）／参加する曲と演奏パート | 表示名／読み／申込状況（観覧のみ、または曲とパート）／受付／直近QR読取り／受付完了の記録／操作（手動受付・受付を取消） |
| DOM | `table.roster-table`、`[data-roster-sort]`、`a[data-profile]` | `table.checkin-table`、`#reception-search`、`#scan-checkin`、`details.reception-history`、`[data-manual-checkin]`、`[data-cancel-reception]`、`#retry-reception-list` |
| 取得 | 詳細の取得・自動再取得（7.5秒）に含まれる | タブを開いたとき、開いている間の再描画（5秒以上あけ、編集モードでは取らない）。`ckLoad`（`:1889`） |
| 失敗 | 詳細の失敗表示 | 401は再ログイン、403／404はタブごと消す（`ckGone`）、他は「空とは限りません」＋再読込み（`ckNote`） |

- 受付の書込み（QR読取り `sc*`・手動受付 `mn*`・取消 `cn*`）は、表に結び付く（`mnBind(table)`・`cnBind(table)` `:1905`）。各節はファイル末尾（`:2814-`・`:2865-`・`:2932-`）。
- 名簿とチェックインの参加者集合は、どちらも「削除されていない曲・パート定義の演奏者＋観覧者」で**同じ定義**（取得時刻の差だけずれうる）【事実（定義）／推測（実際の一致）】。

### 1.6 ProductUI が動くのは実認証モードだけ【事実】

`Program.cs:89,110` は製品設定（`product`）があるときだけ `/assets/event-view.js` を配信・注入する。既定配置の demo（固定mock）では製品のタブは出ない。したがって **mock を対象にした検査（`ui-inventory-browser.cjs`・`tests/fixtures/ui-route-baseline.json`・`ui-inventory-checks.py`）は本件の影響を受けない**。

## 2. T28：タイムテーブルからの代理操作

### 2.1 方針（推奨。Q52）

**「代理で操作」モード**をタイムテーブルに置く。モードを切ったとき（既定）の画面・DOMは今と同じにする（既存の検査を壊さないための条件。4章）。

```
[イベント] [参加者] [参加者への通知] …           ← 「代理登録」タブは無い
┌ タイムテーブル ───────────────────────── [代理で操作] ┐   ← 管理者・編集モード外だけ
│ ┌ 代理で操作中 ──────────────────────────── [終了] ┐ │   ← モードON のときだけ（#proxy-bar）
│ │ 対象：[表示名またはメール（2文字以上）][検索]  候補… │ │
│ │ 山田 太郎 さん：演奏参加・このフェーズ 2/3曲          │ │
│ │ 選んだ空き枠：2  [選んだ枠を代理で登録]               │ │
│ │ ▸ 設問への回答（3）  [回答を変更]                      │ │
│ └──────────────────────────────────────┘ │
│ 曲      … | Vo          | Gt           | Ba            │
│ Song A  … | [山田 太郎 ✕] | [＋ 代理で選択] | 佐藤 花子      │   ← 対象者の枠＝削除、空き枠＝代理の選択
└───────────────────────────────────────┘
```

| 要素 | モードOFF（既定） | モードON |
|---|---|---|
| 入口ボタン `#proxy-mode`「代理で操作」 | `canManage` かつ編集モード外だけ。タイムテーブルの見出し行（`.toolbar`）の右 | 「終了」に変わる |
| 対象者バー `#proxy-bar` | 無い（DOMに出さない） | タイムテーブルの区画内、表の上。検索・候補・現状（参加状態・曲数）・選んだ枠の数・送信・回答 |
| 空き枠 | 本人の選択（`enCell`）のまま | 対象者のための選択（本人の `en.selected` とは別の集合）。対象者未選択・受付期間外・上限0なら無効 |
| 対象者の登録枠 | プロフィール | 「削除」付きの表示。押すと確認ダイアログ（理由必須）→既存 `/releases` |
| 他の人の登録枠 | プロフィール | **押すとその人を対象者に切り替える**（回答の下書きがあれば破棄の確認。Q52の付随） |
| 本人（操作者）の登録枠 | プロフィール | 非操作（本人は対象者にできない。サーバーも400 `subjectId`） |
| YOUR ENTRY（本人の登録） | 今のまま | 本人の枠選択・送信を無効にし、「代理で操作中は自分の登録はできません」と出す。モードに入るとき本人の未送信の選択があれば確認を出す |

- **サーバー変更は不要**【事実に基づく判断】：必要な操作はすべて既存APIで足りる（1.4の表）。枠の `userId` は詳細DTOに既にあり（1.3）、登録済み枠から対象者を選ぶときは `proxy/subject` に `userId` を渡すだけでよい（検索を経由しない）。未参加の人は従来どおり検索で探す。新しいAPI・migration・DTOの項目は要らない。
- **権限**：入口・バー・セルの代理表示は `v.canManage`（全体管理者または当該イベントの担当管理者）のときだけ作る。一般利用者・担当外の管理者には要素自体が無い（U02）。サーバー側は従来どおり非担当を404にする。404を受けたらモードを終了してバーを消し、タイムテーブルは通常表示へ戻す（従来の `pxGone` は「タブを消してイベントへ戻す」。タブが無くなるので「モードを消す」へ置き換える）。401は再ログイン。
- **編集モードとの関係**：編集モード中は入口を出さず、モードONのまま編集モードに入ったらモードを終了する（今の代理登録タブが編集中に無効なのと同じ扱い）。編集モードの「理由つき解除」（`rlCell`。タイムテーブルの保存に載る）は従来どおり残る。**同じタイムテーブルに「代理の削除（即時）」と「編集モードの解除（保存時）」の2つの入口が並ぶ**ことになる（Q53）。
- **本人の表示との関係**：対象者本人の画面は変えない（`proxyChanges` の注意書き・通知メールは既存どおり。サーバー無変更のため）。操作者自身の YOUR ENTRY は上の表のとおり無効化し、代理の選択と本人の選択を混ぜない（誤って本人の登録として送る事故を防ぐ）。
- **状態の保持**：今の `px` と同じく、イベント×操作者ごとのメモリだけ。詳細の自動再取得（7.5秒）で `render()` が `app.innerHTML` を作り直しても、モード・対象者・選択・回答の下書きを保つ（今の `pxHold`／`pxSnap` と同じ型で、入力中・送信中は再描画を保留し、フォーカス・カーソルを戻す）。対象者の現状は再取得しない（読むと閲覧監査が増えるため。今と同じく「最新を取得」の明示操作だけ）。ただし詳細の再取得で対象者の枠が他人に取られた・消えた場合は、その選択だけを外して知らせる（F06の再取得規則）。
- **確認ダイアログ・結果の扱い**：今の代理登録タブの `pxModal`（理由必須1〜500字、送信中は閉じられない、結果不明は同じ operationId・同じ内容でだけ再送、一部成功・0件・`already` を成功に見せない、`answerChanged` は最新を取り直して差分を再確認）をそのまま使う。
- **狭い画面**：バーは表の上（タイムテーブルの区画内）に置き、1500px以下で表の下へ回る YOUR ENTRY（U01）とは離す。表の横スクロールは今のまま。

### 2.2 代理登録タブの廃止手順

1. タイムテーブルの代理モードを**追加**し、代理登録タブは残したまま新しい集中検査で全観点を確かめる（PR28-1〜3）。
2. 新しい検査が旧タブの3検査の観点をすべて覆ったこと（5.2の対応表）を確認してから、タブを**削除**する（PR28-4）。
3. **深いリンク**：無い（1.2：運営タブは記憶されず、hashにも出ない）。`sem-event-tabs-v1` には `proxy` が書かれていないので、保存済みの値の移行も要らない【事実】。
4. 案内文（`#detail-scope`・`#entry-scope`）は「編集モードから」を「タイムテーブルの『代理で操作』から」へ直す。**このとき既存検査が探している部分文字列「管理者による代理登録」「代理登録は接続済み」を残す**（4.3の条件付きの検査を壊さない）。
5. docs：`PROXY-UI-SEARCH／REGISTER／ANSWERS-CONNECTION.ja.md` の冒頭に「画面はタイムテーブルの代理モードへ移った（T28）」と追記し、`IMPLEMENTATION-MAP.ja.md:546-550` を差し替える。`PROXY-REGISTRATION-DESIGN.ja.md` 2.2（位置）に置き場所の変更を追記する。**source-check が見出し文字列と検査ファイルの存在を確かめている**（`authentication-source-checks.py:1977-1979`）ので、同じPRで直す。

## 3. T55：「参加者」タブ

### 3.1 タブの扱い

- **`data-event-tab="roster"` の値・ID（`…-roster-tab`／`…-roster-panel`）・パネルのクラス `.roster-panel` は変えず、表示名だけ「参加者名簿」→「参加者」に変える**（推奨。利用者への確認は不要と判断）。理由：①`sem-event-tabs-v1` に保存済みの `'roster'` がそのまま復元される（`selected()` `:24`）、②`data-event-tab="roster"`・`.roster-panel` を前提にした検査（`product-authentication-browser.cjs:142,149-151`、`event-overview-browser.cjs:14,16`、`progress-*`）を壊さない。値を変えると、保存済みの選択の読み替えと多数の検査の書き換えが要る。
- パネル見出し `h2` も「参加者」にする。
- **「チェックイン」タブ（`data-ops-tab="checkin"`）は作らない**。タブ列は管理者で「イベント／参加者／（当日進行）／参加者への通知／（バックアップ）」になる（T28の後）。
- 受付の取得は「参加者」タブが選ばれたとき（クリック、**および再読込みでの選択の復元**）と、選ばれている間の再描画（5秒以上あけ、編集モードでは取らない）。今は「チェックインは記憶されず、再読込み後は取得しない」（`reception-admin-browser.cjs:236` が確認）が、統合後は「参加者」が記憶されるため、**管理者が参加者タブを開いたまま再読込みすると受付一覧を取得する**（挙動の変更。T53の方向と一致）。

### 3.2 表の構成（推奨。Q54）

**一般参加者**：今の名簿と同じ（列・並べ替え・プロフィールリンク・件数表示。F07）。受付の列・検索・読取ボタン・履歴は出さず、受付APIも呼ばない。

**管理者（`canManage`）**：名簿の表に受付の列を足した1つの表にする。

```
参加者
[QRリンクを読み取る]   参加登録者を検索（表示名・読み）[         ]
5人。表示名 / 昇順 ▲
┌────────────┬────────┬──────────────┬──────────┬────────────┬──────────────┬──────────────┐
│表示名 ▲    │参加種類 ↕│参加する曲と演奏パート │受付        │直近QR読取り  │受付完了の記録    │操作            │
│山田 太郎   │パート参加│Song A Vo           │チェックイン済│2026/… 管理者│2026/… 管理者／QR│[手動受付][受付を取消]│
│ やまだ たろう│ あり    │                    │み          │            │                │                │
└────────────┴────────┴──────────────┴──────────┴────────────┴──────────────┴──────────────┘
▸ QR読取り履歴（N件）
```

- 行の元は**詳細DTOの `v.participants`**（いつも手元にある）とし、受付一覧（`/receptions`）を `userId` で突き合わせて受付の4列を埋める。受付一覧を読み込み中・失敗のときは、名簿の3列は出したまま、受付の列を「読み込み中」／「取得できませんでした」にし、**「未受付」と表示しない**（失敗を成功・未受付に見せない。CLAUDE.md 5）。失敗の注記と再読込み（`#retry-reception-list`）は表の上に出す。
- 受付一覧にだけ居る人（詳細の取得との時刻差）も行に出す（名簿の3列は受付一覧の `entry` と詳細の曲で埋める）【推測：まれ】。
- 表示名の下に読み（受付一覧の `reading`）を小さく出す。検索は今の正規化（NFKC・小文字・空白除去・カタカナ→ひらがな）のまま、表示名と読みで絞る。受付一覧が無いあいだは表示名だけで絞る。
- 並べ替えは名簿の「表示名」「参加種類」を管理者にも残す（既定は表示名の昇順＝名簿と同じ）。
- 操作列は今の `mnButton`・`cnButton`（手動受付・受付を取消）。QR読取りボタン・検索欄・QR読取り履歴（`details.reception-history`）は表の上下に置く。編集モード中は読取・手動受付・取消を無効（今と同じ）。
- **権限喪失（受付一覧の403／404）**：タブは消さず、受付の列・検索・読取ボタン・履歴を取り除いて一般の名簿表示に戻す（今の `ckGone` は「タブを消してイベントへ戻す」）。401は再ログイン。
- **DOMの名前**：表は `table.roster-table`（管理者だけ `checkin-table` も併記するかは実装PRで決める。4.4）。受付の部分のフック `#reception-search`・`#scan-checkin`・`#retry-reception-list`・`details.reception-history`・`[data-manual-checkin]`・`[data-cancel-reception]` は**今の名前を残す**（受付の書込み節・source-check・検査のセレクターを生かす）。受付部分の入れ物に新しい属性 `data-participants-reception` を付ける（`data-ops-pane` は運営タブのパネル専用の意味なので使わない）。
- 私的項目：一般参加者のDTO・DOMには受付・メモ・読みを出さない（F07・D04。`T54` の検査の観点を維持）。

## 4. 壊れる検査の一覧と、検査を更新する方針

### 4.1 前提と数え方

- ブラウザー検査（`scripts/*.cjs`）は **CIでのみ動く**。この環境では実行していない。下表は**静的に読んで「この行の前提が変わる」と判断したもの**で、実際の失敗は【推測】。
- `authentication-source-checks.py` と `browser-ci-checks.py` は Python の静的検査で、ローカルでも実行できる（CIの main-integration でも実行）。
- 「確定」＝推奨案どおりに変えると必ず前提が崩れる。「条件付き」＝実装の選び方しだいで避けられる。

**件数の要約**：確定で壊れるブラウザー検査 **9ファイル**（T28で6・T55で6、うち3ファイルは両方に該当）、静的検査 **2ファイル**（`authentication-source-checks.py`・`browser-ci-checks.py`）、条件付き **6ファイル**。

### 4.2 T28（代理登録タブの廃止）で壊れる検査

| # | ファイル:行 | 前提にしている内容 | 区分 |
|---|---|---|---|
| 1 | `scripts/proxy-ui-browser.cjs` 全体（`:10` `TAB='[data-ops-tab="proxy"]'`、`:112-113` 骨格「代理登録」・末尾、`:119,124` 開く・End、`:230-231` 404でタブが消える） | 代理登録タブ・パネル | 確定（廃止・置換） |
| 2 | `scripts/proxy-ui-register-browser.cjs` 全体（`:9` TAB／PANE） | 同上 | 確定（廃止・置換） |
| 3 | `scripts/proxy-ui-answers-browser.cjs` 全体（`:9` TAB／PANE） | 同上 | 確定（廃止・置換） |
| 4 | `scripts/reception-admin-browser.cjs:217,219` | `sel` が5タブ（`'false,false,true,false,false'`＝イベント・名簿・チェックイン・通知・代理登録） | 確定 |
| 5 | `scripts/reception-admin-browser.cjs:224-227` | 右矢印で「通知→代理登録（末尾）→先頭へ戻る」 | 確定 |
| 6 | `scripts/progress-participant-browser.cjs:172` | 管理者のタブ列 `…,ops:messages:false:-1,ops:proxy:false:-1` | 確定 |
| 7 | `scripts/progress-participant-browser.cjs:175-176` | キー巡回 `roster,ops:checkin,ops:progress,ops:messages,ops:progress,ops:proxy,main` | 確定 |
| 8 | `scripts/progress-admin-browser.cjs:192` | タブ列 `…,ops:messages:false,ops:proxy:false` | 確定 |
| 9 | `scripts/authentication-source-checks.py:1954-1979` | `// ---- 代理登録（PR⑥`〜`// ---- 管理者の受付取消（WP19 PR⑩）` の区切りで切り出し、`'data-ops-tab':'proxy'`・`pxMount(v,options,editingOverview,cks);`・`pxPost(c,` の個数（読取部2・書込み部1・回答部1）・docs見出し・`proxy-ui-*.cjs` の存在を確認 | 確定（静的） |
| 10 | `scripts/authentication-source-checks.py:855,1970` | `createBusy` に `!!pxModal?.busy`、アダプタの `dialog.dataset.proxyEdit`・`closeProxy` | 条件付き（確認ダイアログを流用すれば残る） |
| 11 | `scripts/authentication-source-checks.py:1946` | バックアップ節を `// ---- 代理登録（PR⑥` で切る | 条件付き（区切りの文字列を消すと切り出し範囲が変わる） |
| 12 | `scripts/browser-ci-checks.py:293-321` | step名「代理登録UIの第1〜3段」と `SEM_FOCUSED_PROXY_UI*` が acceptance-browser-focused に各1回 | 確定（stepを消す・改名する場合） |
| 13 | `.github/workflows/main-integration.yml:406-430`、`scripts/product-authentication-browser.cjs:113-115` | 3つのstep・3つの振り分け | 確定（検査の置換に伴い書き換え） |
| 14 | `scripts/event-entry-browser.cjs:280-281`、`event-release-browser.cjs:346-347`、`event-self-release-browser.cjs:164`、`authentication-source-checks.py:824,952` | `#detail-scope` に「管理者による代理登録」、`#entry-scope` に「代理登録は接続済み」「代理登録」 | 条件付き（2.2の4で部分文字列を残せば壊れない） |
| 15 | `scripts/event-timetable-browser.cjs:451-457` | **編集モード**のタイムテーブル区画の子の並び（`shape`）・`.toolbar .actions` の子・セルの構造を固定mockと比較 | 条件付き（入口ボタン・バーを編集モードで出さなければ壊れない） |

### 4.3 T55（参加者タブへの統合）で壊れる検査

| # | ファイル:行 | 前提にしている内容 | 区分 |
|---|---|---|---|
| 1 | `scripts/reception-admin-browser.cjs:97-104` | `TAB='[data-ops-tab="checkin"]'`、`PANE='[data-ops-pane="checkin"]'`、`[data-ops-pane="checkin"] .checkin-table tbody tr` | 確定 |
| 2 | 同 `:133` | 一般ユーザーに TAB・PANE・`#reception-search` が無い | 確定（TAB・PANEの意味が変わる） |
| 3 | 同 `:143-144` | タブの骨格：文言「チェックイン」・次が `messages`・パネルが `.event-layout` の直後 | 確定 |
| 4 | 同 `:151-157` | パネルの `h2`「QRチェックイン」、子の並び `h2・p.tiny.muted・button・label.reception-search・div.table-wrap・details.reception-history` | 確定 |
| 5 | 同 `:169-170,187` | 操作列が5列目（`td:nth-child(5)`）、該当なしの `colspan="6"` | 確定（列が7つになる） |
| 6 | 同 `:194-204` | demoの固定mockのチェックインタブと骨格・寸法を比較 | 確定（mockのタブと製品の構造が別になる。U01の方針変更により比較をやめる） |
| 7 | 同 `:216-236` | `vis()`（`.roster-panel` とチェックインパネルの排他）、5タブの `sel`、名簿→チェックインの右矢印、再読込みでチェックインが選ばれず取得もしない | 確定 |
| 8 | 同 `:243,267-273,290,300-301,307,315-337,359` | 失敗表示の数え方、権限喪失で `[data-ops-tab="checkin"]` が消える、編集モード、画面離脱・`pagehide` で TAB・PANE が消える、行の `children[2]` が受付 | 確定 |
| 9 | `scripts/reception-manual-browser.cjs:79-84,150,164,188,193,252,266` | TAB／PANE、`children[2]`＝受付、権限喪失でタブが消える | 確定 |
| 10 | `scripts/reception-scan-browser.cjs:79-81,93,114,152,176,270,284` | TAB／PANE、`children[3]`＝直近QR、`children[2]`＝受付、権限喪失でタブが消える | 確定 |
| 11 | `scripts/reception-cancel-browser.cjs:79-81,257,271` | TAB／PANE／ROWS、権限喪失でタブが消える | 確定 |
| 12 | `scripts/progress-participant-browser.cjs:169-177` | 管理者のタブの出現を `[data-ops-tab="checkin"]` で待つ、タブ列・キー巡回に `ops:checkin`、チェックインのタブをクリック | 確定 |
| 13 | `scripts/progress-admin-browser.cjs:192` | タブ列に `ops:checkin:false` | 確定 |
| 14 | `scripts/authentication-source-checks.py:1101,1343,1344` | `role:'tab','data-ops-tab':'checkin'`・`'data-ops-pane':'checkin'`、`ckMount(…);pgMount(…);nxMount(…);` の並び、`ckBuild` 内の `opsKeys(app)`・`ckShow` 内の `opsDeactivate` | 確定（静的） |
| 15 | `scripts/authentication-source-checks.py:1095-1108` | `// ---- 管理者の「チェックイン」タブ（WP19 PR⑦。読取専用）` から `window.addEventListener('hashchange',()=>{if(ck&&` までを切り出し、`fetch(` 1回・`innerHTML` 2回・`esc(` 14回以上・禁止語（`sessionStorage` 等）を確認 | 条件付き（区切りと個数を保てば通る。名簿の描画を ck 節へ入れると個数が変わる） |
| 16 | `scripts/authentication-source-checks.py:953`、`event-entry-browser.cjs:280` | 「管理者の受付（チェックイン）・参加者への通知・当日進行は、それぞれのタブから接続済みです」 | 条件付き（文言を変えなければ壊れない。統合後も事実に反しない） |
| 17 | `scripts/product-authentication-browser.cjs:142,149-151` | **合成ユーザー `synthetic-user` は全体管理者**（`tests/Sem.Authentication.Fixture/Program.cs:79` `IsAdmin=true`）。`public` イベントで右矢印→`[data-event-tab=roster]`、`.roster-table tbody tr` が3行、`[data-roster-sort=type]` と2列目の `aria-sort`、再読込み後に `.roster-panel` が表示 | 条件付き（3.2の推奨＝管理者も `.roster-table`・名簿の3列・並べ替えを先頭に保つなら通る【推測】。受付の取得が増えて定期読取の回数 `:149` に影響しないことは要確認） |

### 4.4 影響しない（確認済み）検査

| ファイル | 理由 |
|---|---|
| `scripts/ui-inventory-browser.cjs`、`tests/fixtures/ui-route-baseline.json`（`:288-700` のタブ「参加者名簿」「チェックイン」）、`scripts/ui-inventory-checks.py` | demoの固定mock（`.demo-bar`・`data-demo`）だけを対象にする（1.6）。mockは変えない |
| `sessionStorage` のキーを確かめる約20か所（`event-entry-browser.cjs:279,466`、`event-release-browser.cjs:345`、`event-admin-browser.cjs:222,444,747,1019,1113,1323`、`event-timetable-browser.cjs:448`、`event-import-browser.cjs:360`、`event-question-browser.cjs:429,527`、`event-answer-comment-browser.cjs:329,566`、`event-comment-delete-browser.cjs:298`、`event-refresh-browser.cjs:357`、`reception-qr-browser.cjs:216`、`join`／`mail-settings`／`privileged-setup`／`admin-users`／`account-*` の `storageClean`） | キー `sem-event-tabs-v1` だけを許す。**キー名を変えず、新しいキーを足さない**限り通る（3.1） |
| `scripts/backup-screen-browser.cjs:137-138` | バックアップタブが末尾（`last`）。代理登録タブが無くなると常に末尾になり、むしろ安定する【推測】 |
| `scripts/backup-screen-browser.cjs:405-408` | 比較相手はdemoのmockのチェックインタブ（mockは不変） |
| `scripts/event-rollback-browser.cjs:126-130`、`manual-notification-browser.cjs`、`event-overview-browser.cjs:13-17` | `backup`・`messages` のタブと `roster`・`.roster-panel` を見るだけ |
| `scripts/event-release-browser.cjs:116,151,282,289`、`event-entry-browser.cjs`、`event-refresh-browser.cjs` 等の枠（`.cell.occupied[data-person]`・`[data-slot]`）の検査 | 代理モードOFF（既定）で枠のDOMを変えない限り通る（2.1）。**代理モードの既定をONにする・新しい列を足すと壊れる** |
| `tests/Sem.*.Checks`（`ProxySubjectChecks.cs`・`ProxyRegisterChecks.cs`・`ProxyAnswersChecks.cs`・`Sem.Reception.Checks`） | サーバー・APIは変えない |

### 4.5 失敗リスクを下げる進め方

CIでしか動かない検査が多いため、**1つのPRで「新UIの追加」「旧UIの削除」「検査の書き換え」を同時に行わない**。

1. **追加（旧UIを残す）**：新しい画面を足し、新しい集中検査を足す。旧タブと旧検査はそのまま。既定の見た目・DOMを変えないので、既存の検査は全部そのまま通るはず。CIで新検査だけが新しい観点を確かめる。
2. **検査の両対応（T55のみ。旧UIのまま）**：受付の検査の共通部分（タブを開く・行と列の取り方）を「旧UIでも新UIでも動く」書き方へ直す。例：タブを開く関数は `[data-ops-tab="checkin"]` があればそれ、無ければ `[data-event-tab="roster"]` を押す。受付の入れ物は `'[data-ops-pane="checkin"], [data-participants-reception]'`。列は**位置でなく見出しの文言**（「受付」「直近QR読取り」）で探す。**このPRは旧UIに対してCIで通ることを確かめる**（検査の書き換えミスを、UIの変更と切り離して見つける）。
3. **移行（UIの切替）**：UIを新しい形にし、両対応にできない構造の検査（タブの骨格・mockとの寸法比較・タブ列・キー巡回・再読込みの記憶）だけを書き換える。
4. **削除（後片付け）**：旧UIのコード・旧検査・両対応の分岐・不要になったCIのstepを消す。

その他の注意：

- **source-check の区切り文字列を壊さない**：`authentication-source-checks.py` は event-view.js を `// ---- …` の見出しで切り出して、`pxPost(c,` 等の**個数**を数える（`:1955-1972`）。新しいコードを既存の区切りの**内側**に入れると個数が変わって失敗する。T28の新コードは独立した見出し（例 `// ---- 代理で操作（タイムテーブル。T28）`）を `// ---- 管理者の受付取消（WP19 PR⑩）` より後ろ、または `// ---- 代理登録（PR⑥` より前に置き、新しい区切りで同じ型の検査（送信先・`fetch(` を使わない・ストレージ・console・HTML挿入なし・通知を省く項目なし）を足す。source-check はローカルで実行できるので、PRの前に必ず回す。
- **集中検査のstepは acceptance-browser-focused に置き、上限時間を持たせる**（既存の流儀。`browser-ci-checks.py` の `test_focused_*_stage_bounded` を同じPRで足す）。events・progress のジョブへ混ぜない。
- **編集モードでは新しい要素を出さない**（4.2 #15：編集モードの区画は mock と比較されている）。
- **既定の表示を変えない**：代理モードの既定はOFF、一般参加者の名簿は不変、`data-event-tab="roster"` と `sem-event-tabs-v1` は不変。
- 失敗した検査を skip・成功扱いにしない。書き換えた検査は「何を確かめなくなったか」をPR本文に書く（特に mock との寸法比較をやめる箇所）。

## 5. PR分割案と各PRの検査観点

### 5.1 PRの一覧と順序

| PR | 内容 | 変えるファイル（主） | 既存検査への影響 |
|---|---|---|---|
| **PR28-1** 代理モード：入口・対象者の選択・現状表示（読取） | `#proxy-mode`・`#proxy-bar`、検索・候補・登録済み枠からの対象者選択・現状表示・「最新を取得」。セルはまだ選べない | `event-view.js`、新 `scripts/proxy-timetable-browser.cjs`、`product-authentication-browser.cjs`（振り分け1行）、`main-integration.yml`（step）、`browser-ci-checks.py`、`authentication-source-checks.py`（新しい区切り）、docs（新しい接続書 `PROXY-TIMETABLE-CONNECTION.ja.md`・IMPLEMENTATION-MAP） | なし（追加だけ） |
| **PR28-2** 代理モード：代理登録・削除 | 空き枠の代理選択・対象者の枠の削除・確認ダイアログ・結果表示・本人のYOUR ENTRYの無効化 | 同上 | なし（モードOFFで不変） |
| **PR28-3** 代理モード：回答の更新 | バー内の回答の下書き・差分・`answerChanged`・切替時の破棄確認 | 同上 | なし |
| **PR28-4** 代理登録タブの廃止（**実装済み**：タブの描画・3検査・3つのstepを削除。新検査に「旧タブが無い」「案内文」の確認を追加） | `px` のタブ・パネル部分を削除（確認ダイアログ・状態は代理モードが使う）、案内文の修正、旧3検査と3つのstepの削除 | `event-view.js`、`proxy-ui-*.cjs`（削除）、`reception-admin-browser.cjs:217-227`、`progress-participant-browser.cjs:172-176`、`progress-admin-browser.cjs:192`、`authentication-source-checks.py:1954-1979`、`browser-ci-checks.py:293-321`、`main-integration.yml:406-430`、`product-authentication-browser.cjs:113-115`、docs | 4.2 の確定分 |
| **PR55-1** 受付検査の両対応化（検査だけ） | 4.5の2。UIは変えない | `reception-admin／manual／scan／cancel-browser.cjs`、`progress-participant-browser.cjs:169` | なし（旧UIで通ることをCIで確認） |
| **PR55-2** 「参加者」タブへの統合 | タブ名「参加者」、管理者の表（3.2）、チェックインタブの削除、受付の取得の契機、権限喪失の扱い | `event-view.js`、`reception-admin-browser.cjs`（構造の検査の書き換え）、`progress-*`、`authentication-source-checks.py:1095-1108,1343-1344`、docs（`RECEPTION-CONNECTION.ja.md` のUI節に追記、IMPLEMENTATION-MAP `:294-310`、`EVENT-DETAIL-CONNECTION.ja.md`） | 4.3 の確定分 |
| **PR55-3** 後片付け | 両対応の分岐を消す。CIのstep名「管理者の『チェックイン』タブUI」を改名するならここで（`browser-ci-checks.py:385-393` と同時） | 検査・CI設定 | 検査だけ |

**順序**：

```
PR28-1 → PR28-2 → PR28-3 ─┐
                            ├→ PR28-4 → PR55-2 → PR55-3
PR55-1 ─────────────────────┘
```

- **T28とT55は機能として独立**（使うAPI・画面の場所が別）。追加系（PR28-1〜3）と検査の両対応（PR55-1）は触るファイルが重ならないので**並行してよい**。
- **切替・削除（PR28-4・PR55-2）は順番に**行う。どちらも `reception-admin-browser.cjs:216-227`・`progress-*` のタブ列・`authentication-source-checks.py`・`event-view.js` のタブまわりを書き換え、同時に進めると衝突し、CIの失敗の原因を切り分けにくい。**PR28-4 を先**にする（推奨）：代理登録タブは mock に無い製品側だけの追加で、消してもタブ列が mock の並びに近づくだけ。受付は当日運営で実際に使う機能なので、タブ列が整理された後に1回で切り替える。
- T56（監査タブ）・T53（タブの記憶）・T27（タブの見分け）は、PR55-2 の後に着手する（同じタブ列の検査を何度も書き換えないため）。T66（タイムテーブルの通知設定の列）は PR28-4 の後（タイムテーブルの「モード」の作り方をそろえる）。

### 5.2 各PRの検査観点

**PR28-1〜3（新 `scripts/proxy-timetable-browser.cjs`、`SEM_FOCUSED_PROXY_TIMETABLE`。合成HTTPS・合成DB・仮想認証器のみ）** は、旧3検査の観点を次のとおり引き継ぐ。

| 旧検査の観点 | 新検査での確かめ方 |
|---|---|
| 一般利用者・担当外にタブもAPIも無い（`proxy-ui-browser` 1） | 入口 `#proxy-mode`・`#proxy-bar` が無く、代理のAPIを呼ばない |
| 開くだけでは読まない（同 2） | モードONだけでは検索・現状読取を呼ばない（現状読取は閲覧監査を書くため） |
| 検索：2文字未満は送らない・0件・429（同 3） | 同じ |
| 現状の表示・私的回答をストレージへ出さない（同 4・5） | 同じ。加えて、登録済み枠を押して対象者を選ぶと `proxy/subject` が1回だけ・本文に `userId` |
| 401／403／404／429／500・通信失敗・形式違いの200を成功に見せない（同 6） | 同じ。404はモードを終了しバーを消す（タブではない） |
| 遅延した古い応答を新しい対象者へ適用しない（同 7） | 同じ（セルからの切替と検索からの切替の両方） |
| 編集モード中は使えない（同 8） | 編集モードでは入口が無い。モードON→編集モードでモード終了 |
| 全体管理者・読取の窓（同 9） | 同じ |
| 見た目：幅・明暗（同 10） | 390px・1440px・明暗で、バー・表の横はみ出しなし、ボタンが押せる大きさ |
| demoにタブもAPIも無い（同 11） | demoに入口が無い |
| 登録・削除の確認ダイアログ・理由必須・二重送信なし・結果不明の再送・各結果（`proxy-ui-register`） | 同じ（セルから選んだ枠で）。曲数上限超過の409は全件拒否、先着負けは行別、受付期間外・上限0は空き枠が無効で削除は可 |
| 回答の下書き・差分・`answerChanged`・changed=0・切替時の破棄確認（`proxy-ui-answers`） | 同じ（バー内で） |
| （新）本人の登録との分離 | モードON中は本人の枠選択・送信が無効。代理の選択が本人の `registration` へ送られない。モード終了で本人の選択が元に戻る |
| （新）詳細の自動再取得 | 再取得で `render()` が作り直されても、モード・対象者・選択・回答の下書き・入力中のフォーカスを保つ。対象者の枠が他人に取られたら、その選択だけを外して知らせる |
| （新）モードOFFの不変 | モードOFFでは `.cell.empty[data-slot]`・`.cell.occupied[data-person]` の数と構造が変わらない |

**PR28-4**：上の新検査がそのまま通ること。旧タブの要素（`[data-ops-tab="proxy"]`）が誰にも無いこと。案内文（`#detail-scope`・`#entry-scope`）が「タイムテーブルの『代理で操作』から」を示し、既存の部分文字列を保つこと。source-check（ローカル実行）。

**PR55-1**：検査だけの変更。CIで reception-admin／manual／scan／cancel・progress-participant が**旧UIのまま**通ること。

**PR55-2**（既存の受付4検査を書き換え、名簿の観点を足す）：

- 一般参加者：タブ名「参加者」、名簿の3列・並べ替え・件数・プロフィールリンクが今と同じ、受付の列・検索・読取ボタン・履歴が無く `/receptions` を呼ばない。
- 管理者：7列の見出し、行は名簿と受付一覧の突き合わせ、受付一覧の読込み中・失敗で「未受付」と出さない（名簿の3列は残る）、検索（かな／カナ／全角半角）、QR読取・手動受付・取消が今と同じに動く（既存の観点をそのまま移す）。
- タブ：管理者のタブ列から `ops:checkin` が消え、キー巡回が残りのタブを回る。「参加者」の選択が再読込み後に復元され、そのとき受付一覧を1回取得する。
- 権限喪失（403／404）：タブは残り、受付部分だけが消えて一般の名簿表示になる。401は再ログイン。
- 編集モード：読取・手動受付・取消が無効、受付一覧を取得しない。
- 再取得：検索欄の入力・変換・カーソルを保つ（今の `ckHold`・`ckRefocus` の観点）。
- 狭幅：390pxで表は表内の横スクロール、ページの横はみ出しなし。明暗。
- 私的項目：一般参加者のDOMに読み・受付メモ・受付者名が出ない。
- mockのチェックインタブとの寸法比較（`reception-admin-browser.cjs:194-204`）は削除し、上の狭幅・明暗の検査で置き換える（U01の方針変更。PR本文に明記）。

**PR55-3**：両対応の分岐が消えても全検査が通ること。

## 6. リスクと未決事項

### 6.1 リスク

| リスク | 内容 | 対策 |
|---|---|---|
| CIでしか分からない失敗 | ブラウザー検査はこの環境で実行できない。切替PRで複数の検査が同時に落ちると原因の切り分けが難しい | 4.5の4段階。切替PRは T28→T55 の順に1つずつ。source-check・`browser-ci-checks.py` はローカルで先に回す |
| source-check の個数検査 | 区切りの内側へコードを入れると `pxPost(c,` 等の個数が変わる | 新しい区切りを作る（4.5） |
| 代理と本人の操作の混同 | 管理者が自分の選択と代理の選択を取り違えて送る | モードON中は本人の選択・送信を無効にし、バーに対象者名を常に出す。確認ダイアログに対象者名 |
| 削除の入口が2つ | 代理モードの「削除」（即時・`/releases`）と編集モードの「解除」（保存時） | Q53。どちらも同じAPI・同じ通知・同じ監査なので、結果の違いは「いつ送るか」だけ。案内文で区別する |
| 閲覧監査の増加 | 登録済み枠を押すだけで対象者の回答を読む（閲覧監査）ことになる | 現状読取は「対象者に切り替える」明示操作のときだけ。自動再取得では読まない |
| 受付一覧の取得が増える | 「参加者」が記憶されるため、再読込みで受付一覧を取る。自動再取得中も5秒以上あけて取る | 今の間隔・流量（IP別・ユーザー別）を変えない。`product-authentication-browser.cjs:149` の詳細の定期読取の回数に受付一覧が混ざらないことを確認（パスが別なので混ざらない【推測】） |
| 名簿と受付一覧のずれ | 取得時刻の差で片方にだけ居る人が出る | 3.2のとおり和集合で出し、受付列は取得結果だけで埋める。「未受付」を推測で出さない |
| 一般参加者への受付情報の漏れ | 統合で同じ表を使うため、権限の分岐を誤ると受付・読みが一般参加者に出る | 受付の列は `canManage` かつ受付一覧の取得成功のときだけ作る。一般参加者の検査で、受付APIを呼ばない・DOMに出ないことを確かめる。サーバーは従来どおり404 |
| mockとの比較の削除 | 受付タブのmock寸法比較（`reception-admin-browser.cjs:194-204`）を消すと、見た目の退行を検査で拾えなくなる | 狭幅・明暗・はみ出しの検査で置き換え、人の見た目受入はダッシュボードの `verifications` に載せる |
| 実機 | QR読取（カメラ）を「参加者」タブから使う流れは実機でしか確かめられない | 実機検証として依頼する（人の受入）。CIの合成確認と分けて報告する |

### 6.2 利用者に確認したい未決事項

**Q52（T28：タイムテーブルでの代理操作の入口）**
- **A（推奨）**：タイムテーブルの右上に「代理で操作」ボタンを置き、押すと「代理モード」になる。表の上で対象の参加者を選び（検索、または表の登録済みの名前を押す）、表の空き枠を選んで「代理で登録」、対象者の枠の「✕」で削除、回答は表の上の欄で変更する。モード中は自分の登録はできない。普段の表示は今と同じ。
- B：モードは作らず、管理者が空き枠を押すたびに「自分で選ぶ／代理で登録する」を選ばせ、登録済みの枠を押すと「プロフィール／この登録を削除／この人の回答を変更」のメニューを出す（操作のたびに1手増え、自分の登録の操作も変わる）。
- C：曲の行ごとに「代理」ボタンの列を足す（表の列が増え、狭い画面で横スクロールが長くなる）。

**Q53（T28：削除の入口）**
- **A（推奨）**：代理モードにも「削除」を置く（その場で理由を入れて削除。本人へ通知）。編集モードの「理由つき解除」（保存時にまとめて反映）も今のまま残す。
- B：代理モードには削除を置かず、削除は編集モードの解除だけにする（入口は1つになるが、代理の操作が2か所に分かれる）。

**Q54（T55：管理者の「参加者」の表の列）**
- **A（推奨）**：今の名簿の3列（表示名・参加種類・参加する曲と演奏パート）の右に、受付・直近QR読取り・受付完了の記録・操作の4列を足す（計7列。名簿の並べ替えも残す。一般参加者は今の名簿の3列だけ）。
- B：今のチェックインの表（表示名／読み・申込状況・受付・直近QR読取り・受付完了の記録・操作の6列）を管理者の表にする（列は少ないが、一般参加者と見え方が違う）。

## 7. この文書の確認状況

- 実施：コード・検査・CI設定・docsの静的な読み取り（`origin/main`＝`3973d04`）。Notionの要件ページ（2026-12-15版）、台帳の T28 行、改修要望まとめの検索結果、ダッシュボードのタスクデータ（T27・T28・T53・T55・T56・T66）。
- 未実施：ブラウザー検査・source-check・.NET検査の実行（設計書だけの変更のため）。Q11の問いの原文（読めなかった）。改修要望まとめの本文全体。
- 4章の「壊れる」はすべて静的な判断【推測】で、実際の失敗はCIでしか確かめられない。

## 付録A. 利用者の回答（2026-12-17）

- **Q52=A**：タイムテーブルに「代理で操作」モードを置く。
- **Q53=A**：代理モードにも即時の削除を置き、編集モードの解除も残す。
- **Q54=A**：管理者の「参加者」タブの表は、名簿3列＋受付4列の計7列。

## 付記（T53：運営タブの選択の記憶）

運営タブ（`data-ops-tab`：受付・当日進行・通知・バックアップ・監査）の選択も、イベント×本人×ブラウザータブ単位で `sessionStorage`（`sem-event-tabs-v1`、キー `user:event:ops`）へ記憶し、再読込みで復元する。保存するのは選択のキー（英小文字）だけ。イベントのタブ（メイン・参加者）を選ぶと記憶を消す。復元は各タブが現れた時点（当日進行などは非同期で現れる）に、ページ読込みごと1回だけクリックする。検査は `event-admin-browser.cjs`（実施：ローカルのみ）。

## 付記（T27：管理者だけのタブの見分け）

管理者だけに出る運営タブ（参加者への通知・バックアップ・監査）に、小さな「管理」の印（疑似要素 `:after`）と薄い背景を付け、誰でも使うタブ（概要・参加者・当日進行）と見分けられるようにした。mockのCSSは固定のため、製品側の `event-view.js` が `<style id="product-ops-style">` を1回だけ足す（CSPは `style-src 'unsafe-inline'` を許可済み）。タブの属性・文言・順序は変えない（mockとの骨格比較を保つ）。検査は `event-admin-browser.cjs`（実施：ローカルのみ）。
