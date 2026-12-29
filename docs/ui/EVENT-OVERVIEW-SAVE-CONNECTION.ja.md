# 担当管理者によるイベント概要の保存と版競合（WP09 PR②）

要件F04。固定mock171資産は変更せず、既存の概要編集モーダル（[概要入力](EVENT-OVERVIEW-INPUT.ja.md)）と編集barの「変更を保存」を、製品の保存APIへ接続する。mockのlocalStorage・模擬保存は製品へ流用しない。作成は [EVENT-CREATE-CONNECTION](EVENT-CREATE-CONNECTION.ja.md)、読取は [一覧](EVENT-LIST-CONNECTION.ja.md)・[詳細](EVENT-DETAIL-CONNECTION.ja.md)。版の考え方は [配色の保存](APPEARANCE-SAVE-CONNECTION.ja.md) と同じ（行なし＝0・条件付き更新・再送）。

## 範囲

- **含む**：担当管理者（`EventAdmins`）または全体管理者（`Users.IsAdmin`）による、イベントの**概要**（題名・開始／開場日時・場所・場所URL・アイコン・参加人数上限・概要の形式と原文・お知らせ）と**配色（イベント層）**の一括保存。版競合。
- **含まない（未接続のまま）**：ヘッダー画像（10MiBの扱いは保留。`EventHeaderImages`・`GET /api/ui/events/{id}/header`・1MiB制約・画像操作UIは変更しない）、参加登録（パートの登録／解除）・担当管理者（WP14）。フェーズはWP10 PR②、タイムテーブル（曲・進行行・曲ごとのパートON/OFF・基本設定）はWP12 PR③、イベント設問（[WP13 PR②](EVENT-QUESTION-CONNECTION.ja.md)）で同じ編集barの「変更を保存」へ接続した（[フェーズ管理](EVENT-PHASE-CONNECTION.ja.md)・[タイムテーブル編集](EVENT-TIMETABLE-CONNECTION.ja.md)。概要→フェーズ→タイムテーブル→設問の順に別の通信で送り、概要の版は共有しない）。「変更を保存」は概要・配色・フェーズ・タイムテーブル・設問を保存し、残りは未接続と画面に明記する。
- 新しいmigration・モデル変更は無い（77型・43 migrationのまま）。`src/Sem.Storage`・`Sem.Authentication`・`Sem.Hosting`・`Program.cs`・`wwwroot/` は変更しない。

## 読取DTOの変更

`GET /api/ui/events/{id}/overview/editor`（担当管理者・全体管理者だけの編集用読取）のDTOへ、保存用の **`version`**（`SessionEvents.RowVersion`）と **`themeVersion`**（`EventThemePreferences.RowVersion`、行なし＝0）を追加した。他人向け・一般閲覧のDTO（一覧・詳細）には出さない。これに伴い [EVENT-OVERVIEW-INPUT](EVENT-OVERVIEW-INPUT.ja.md) の「DBのRowVersionを含めない」は「保存用の版（`version`・`themeVersion`）だけを含め、鍵・メール・秘密トークン・画像バイナリは含めない」へ改めた。キー集合は `Sem.EventOverview.Checks`・`event-view.js` の `overviewKeys` で照合する。

## API（実認証モードだけ。demoには存在しない）

実装は `Runtime/EventOverviewEditService.cs`・`EventOverviewEditEndpoints.cs`。`MapSemEventOverview()`（製品の `Program.cs` からのみ）の中で `MapSemEventOverviewEdit()` を登録し、サービスは `AddSemEventAdmin()` から登録する。

### `POST /api/ui/events/{id}/overview`

共通の `JsonPostBoundary`（POST限定・クエリ禁止・`application/json`・Origin完全一致・`X-CSRF-TOKEN`＋Antiforgery）。本文上限は768KiB（概要10万字をUTF-8で送れる大きさ）。応答は全て `Cache-Control: no-store`。

```
{ "expectedVersion": 1, "expectedThemeVersion": 0, "title": "...", "scheduledDate": "2031-01-02T13:00:00+09:00", "opensAt": "...|null",
  "location": "...", "locationUrl": "", "icon": "🎸", "capacity": null, "descriptionFormat": "text|markdown|html", "description": "...",
  "announcementMessage": "...", "themeId": "rose|null", "mode": "system|light|dark|null" }
```

14項目が厳密で、余分・重複・欠落・型違い（`eventId` 等の指定を含む）は400（`code:"body"`）。

### 権限（毎回DB。claimを信用しない）

BEGIN IMMEDIATE の中で、セッション（`Enabled`・`EmailConfirmed`・`SecurityStamp`・`RevokedAuthSessions`）を再確認し、`IsAdmin` であるか `EventAdmins(EventId, UserId)` に行があることを確認する。通常セッションだけで、登録用・復旧用・初期設定用の限定Cookieは403、未認証・失効・SecurityStamp不一致・停止中は401。**対象が無い・非担当（他イベントの管理者・一般利用者・権限の外れた管理者を含む）は区別せず同じ404**（本文も同一。存在を漏らさない）。保存済みのフェーズ・開始日時が読取側で表示できない（`EventListReader.Effective` がnull）イベントは422。入力検査（400）より先に権限を確認するため、権限の無い利用者へ項目の検査結果は返さない。

### 検査（400。`code` は項目名。入力値は返さない）

| 項目 | 検査 |
|---|---|
| `expectedVersion`／`expectedThemeVersion` | 0以上の整数 |
| `title` | trim後1〜200字・制御文字（改行含む）不可 |
| `scheduledDate`／`opensAt` | 明示offset付きISO（`EventListReader.Instant` と同じ）、UTCで2000〜2100年。`opensAt` は `null` 可で `scheduledDate` 以前。**予定終了（`PlannedEndAt`）がある場合は新しい開始 ≤ 予定終了**（満たさない保存を許すと詳細読取が422になるため） |
| `location` | trim後0〜200字・制御文字不可（概要編集で入力する欄なので空可） |
| `locationUrl` | 空、または `EventLocationLink.Validate` を通るHTTP(S)（ユーザー情報・空白なし、2048字以内） |
| `icon` | trim後0〜20字 |
| `capacity` | `null`、または0〜100万の整数で、**同じトランザクション内で数えた現在の参加人数以上**（`EventOverviewReader` と同じ数え方＝有効な曲・パート定義の担当者と観覧者のユニーク人数） |
| `descriptionFormat` | `text`／`markdown`／`html` |
| `description` | 10万字以下。改行・タブ以外の制御文字不可。**trimせず原文のまま保存** |
| `announcementMessage` | 2000字以下。同上 |
| `themeId`／`mode` | `themeId` は `AppearanceEditRules` と同じ形かつカタログに存在、`mode` は `system`／`light`／`dark`／`null` |

孤立サロゲートは全文字列で拒否する。

### 保存（一括・条件付き更新）

概要（`SessionEvents`）と配色（`EventThemePreferences`）を**1トランザクション**で保存する。

1. 概要の版が `expectedVersion`、配色の版（行なし＝0）が `expectedThemeVersion` と一致しなければ **409** `{error, currentVersion, currentThemeVersion}`。
2. 概要は `RowVersion == expectedVersion` の条件付き `ExecuteUpdate`（1行確認）で更新し、**版を毎回+1**する。
3. 配色は**値が変わるときだけ**更新する：行が無く値も継承（`null,null`）なら行を作らない（版0のまま）。行が無く値があれば追加（版1）、行があり値が変われば条件付き更新（版+1）。値が同じなら配色の版は動かない。継承へ戻す保存は行を削除せず両方 `null` で残し、版を戻さない（古い画面の版0の保存が別の保存を黙って上書きできないようにするため。配色の保存と同じ）。
4. `Audits` に `EventOverviewSaved`（`ActorId`＝保存者、`EntityId`＝イベントID、時刻）を同じトランザクションで1行。`Detail`（N04第3段階）には、サーバーが組み立てた**変更された項目名だけ**を書く（例「概要変更：タイトル・開催日・場所」「配色変更」。項目名は タイトル・開催日・開場日時・場所・場所URL・アイコン・定員・概要の形式・概要本文・お知らせ）。**値そのもの（概要本文・お知らせ・URL・場所など）は書かない**（概要本文は自由記述で個人情報を含み得るため）。例外としてタイトルだけ「タイトル：旧 → 新」を各40字（制御文字除去・空は「（無題）」）で書く。全体1000字以内（超過は「…ほかN件」）。変更が無い保存（版だけ進む）は `Detail` を書かない（null）。冪等再送では監査行も `Detail` も増えない。概要・担当管理者は `Detail` 記録済みで、タイムテーブル・設問・登録解除などは後続（N04全体は未完成）。
5. どこかで失敗したら全体を巻き戻し、固定文言の500（例外本文・SQL・入力値を返さない）。

ヘッダー画像・担当管理者・フェーズ・参加者・パートは**読まず書かず**、`ManualPhaseOverride`・`PhaseKind` も変えない。**開始日時を変えると、自動判定の場合の実効フェーズ（開始前＝非公開／開始後＝閲覧）が読取時に変わり得る**（読取側の挙動であり、本APIは判定の列を書き換えない）。

### 日時の原文の扱い

編集用読取は日時を明示UTC（`O` 形式）で返す。サーバーは、保存済みの原文が送られた日時と**同じ時刻**を表すなら**原文のまま残し**（秒・ミリ秒・offset表記を失わない）、違う時刻のときだけ固定幅のUTC（`yyyy-MM-ddTHH:mm:ss.fffZ`）で保存する。画面側も、入力欄の文字列を触れていない日時・原文（改行コードCRLFを含む）は元の値をそのまま送り返す。

### 再送（冪等）

概要の版が `expectedVersion + 1` で、保存済みの内容（全項目・配色）が要求と一致し、配色の版が据え置きまたは+1のときは、書かずに同じ結果（最新の版と保存後の値）を200で返す。応答が失われた後の同じ内容の再送で二重に保存されない。内容が違えば409。次の保存が入った後の古い要求は409。

| 結果 | 内容 |
|---|---|
| 200 | `{version, themeVersion, title, scheduledDate, opensAt, location, locationUrl, icon, capacity, descriptionFormat, description, announcementMessage, themeId, mode}`（最新の版と保存後の値） |
| 400 | `{error, code}` |
| 401／403／404／422 | 未認証・失効・停止中／限定Cookie／対象なし・非担当／保存済みの状態を読取側が表示できない |
| 409 | `{error, currentVersion, currentThemeVersion}` |
| 429 | IP別（既定60/分。作成・編集用読取と同じ枠）・ユーザー別（保存は既定30/分）の流量制限 |
| 500 | 固定文言。全体を巻き戻す |

## 画面（`ProductUI/event-view.js`・`authentication.js`）

採用mockの最終DOM（編集bar・概要モーダル）だけを使い、DOMは足さない。

- **mockとの意図した差分**：「場所」は**任意**にする（作成モーダルに場所の入力欄が無いため。mockは必須）。場所が空のイベントは、詳細の見出しの区切り「/」と一覧の場所の行を出さない。

- **「下書きに反映」**：モーダルの入力を検査し（日時の存在・範囲、題名、場所URL、アイコン、参加人数下限、文字数。項目別の固定文言を `#modal-error` に出し、入力値はエコーしない）、変更した項目だけをメモリ上の下書きにする。保存はしない。反映後は編集barに「概要に未保存の変更があります」を出し、「変更を保存」を有効化する。モーダルを開き直すと下書きを重ねて表示する。キャンセル・×・Escape・背景はモーダルの入力だけを破棄し、反映済みの下書きは残る。編集barの「キャンセル」・画面移動・再読込・失効では下書きと編集modeを破棄する（保存されない）。
- **「変更を保存」**：下書きだけで有効。二重クリックでも1回だけ送り、送信中は保存・キャンセル・概要入口を無効にする（送信中に画面を閉じても通信は中断しない）。成功したら詳細を再取得して反映する。画面には「概要・配色・フェーズ・タイムテーブル・設問を保存します（概要→フェーズ→タイムテーブル→設問の順に別の通信で送ります）。参加登録・担当管理者・ヘッダー画像は未接続です」と常に明記する（WP10 PR②でフェーズ、WP12 PR③でタイムテーブル、WP13 PR②で設問を接続済みに更新。概要だけ・フェーズだけの保存の表示と、片方だけ成功したときの表示は [フェーズ管理のUI接続](EVENT-PHASE-CONNECTION.ja.md)、タイムテーブルを含む3つの保存順（終了予定と開始日時の前後関係の例外を含む）・途中失敗の表示は [タイムテーブル編集のUI接続](EVENT-TIMETABLE-CONNECTION.ja.md) を参照）。
- **失敗の区別**：400（項目別）、401（再ログイン案内・下書きと私有表示を消去）、403、404（権限がなくなった）、409（下書きを保ったまま、開き直して確認するよう案内。自動では上書きしない）、422、429、通信失敗・5xx・不正な成功応答は**結果不明**（成功と断定せず、ボタンが「保存結果を確認する」に変わり、同じ内容・同じ版で再送して確認する。保存済みなら200で、二重に保存しない）。400・403・404・409・422・429・結果不明では下書きを保つ。
- **409の後の流れ**：「概要を編集」を開き直すと最新の内容を再取得し、**下書きで変更した項目だけ**を重ねて表示する（他の更新はそのまま見える）。確認して「下書きに反映」すると最新の版を基準にし直すので、保存し直せる。利用者の明示操作なしに版を取り直さない。
- 配色の選択（配色・明るさ）は既に概要モーダルにあるため `themeId`／`mode` として一括保存に含める。**配色の入力中プレビュー・ヘッダー画像の操作・入力中のHTML／Markdownプレビューは未接続のまま**（画像の入力欄は無効のまま）。
- localStorage・sessionStorageを使わない。送信本文・入力値をURL・DOM・consoleへ出さない。

## 仮判断の記録（要確認）

1. **概要と配色の一括保存**。両方の版を照合し、どちらかが古ければ全体を409にする（概要だけ・配色だけを別々に保存するAPIは作らない）。
2. **配色の版**は値が変わるときだけ進める（概要の版は毎回+1）。行が無く継承のままなら行を作らない。
3. **日時の原文**はサーバー側で保つ（同じ時刻なら保存済みの原文を残す）。編集用読取の日時はUTC表記のままで、原文の別表記は返さない。
4. **開始日時の変更**は、手動切替でない自動判定のイベントでは読取時の実効フェーズを変え得る（過去の日時へ変えると即「閲覧」）。確認の画面は出さない。
5. **参加人数上限**は現在の参加人数以上（0〜100万）。人数が増えた後に古い下書きを保存すると400になる。現在の人数が上限を超えている既存イベントは、上限を直すまで保存できない。
6. **文字数の上限は暫定値**：題名・場所200字、アイコン20字（DBは64字）、概要10万字、お知らせ2000字（読取側の上限は広い）。これを超える既存データは、触れていなくても保存時に400になる。流量制限（保存30/分・IP別60/分）、本文768KiB。
7. 制御文字・孤立サロゲートを題名・場所・アイコン・URLで拒否し、概要・お知らせでは改行・タブだけを許す。
8. **結果不明**は読取での確認ではなく、同じ内容の再送（冪等）で確認する。
9. **下書き**は「最後に反映した時点の最新の取得値（版を含む）」と差分だけをメモリに持つ。概要の取得に失敗した場合は編集modeごと破棄する（既存の取得失敗の契約）。
10. 監査の `EventOverviewSaved` は変更前後の値を持たない。`Detail` は変更項目名（とタイトルの旧→新）だけの要約で、本文・URLなどの値は書かない方針（N04第3段階。必要なら別途設計する）。

## 検証経路

- `tests/Sem.EventAdmin.Checks`（CIの `integration-checks-dotnet`。`OverviewChecks.cs`）：未認証401・限定Cookie403・失効／SecurityStamp／停止中401・他イベントの管理者／一般利用者／権限の外れた管理者／不明IDが同じ404（本文も同一・検査結果の400を返さない）・フェーズ不整合422／全体管理者は全イベント可／正常系（保存→編集用読取・詳細・一覧に反映、版+1、日時の原文保持、Auditsだけが増える、画像・担当・フェーズ・観覧者・手動切替・他イベントが不変）／検証400（各項目・境界値・PlannedEnd超過・参加人数未満・不正URL・不正テーマ・サロゲート）／版競合409（概要・配色・未来の版）と同時保存（複数ラウンドで成功1件）／再送200（内容一致かつ版+1、配色据え置き、内容違いは409）／配色行の作成・据え置き・変更・継承へ戻す／途中失敗のロールバック（トリガー注入。Audits・概要・配色の追加）／CSRF・Origin・クエリ・本文上限・Content-Type・method／流量制限／応答・ログ・監査に入力値なし。`Sem.EventOverview.Checks` は編集用DTOのキー集合と版。
- `scripts/event-admin-browser.cjs`（`SEM_FOCUSED_EVENT_ADMIN=1`。作成の検査の続きに同じstepで実行）：担当管理者の下書き→保存／キャンセルで未保存／不正入力の項目別エラーとDB不変／サーバー400／二重クリックで1回／日時・配色の保存と配色の版／版が進んだ409と下書き保持・開き直し／結果不明の再送／403・404・422・429・5xx／送信中の無効化／移動・401での破棄／非担当に入口なしと404／全体管理者は担当でなくても可／画像操作は未接続／URL・console・DOM・Web Storageに入力値なし／demoにAPIなし。`scripts/event-overview-browser.cjs`（`SEM_FOCUSED_OVERVIEW=1`・全接続回帰）は、保存前提だった期待（下書き反映の無効）を新挙動へ更新した。
- `scripts/authentication-source-checks.py`：実認証モードだけで登録・`IsAdmin`／`Admins` をDBで再確認・条件付き更新・Auditsの列へ内容を書かず Detail は項目名の要約だけ・画像／担当／フェーズ／パートを触らない・Web Storage不使用。

## 未確認

実機・実volume・公開環境での確認、担当管理者の割当（WP14）、ヘッダー画像（保留）、配色の入力中プレビュー、入力中のHTML／Markdownプレビュー、カレンダーピッカー、大量データ時の性能、参加人数の数え方のうち「曲・パートの担当者」を含む経路のHTTP検査（現行の検査は観覧者で人数を作る。数え方自体は `EventOverviewReader` と同じ式）は未実施・未接続。

## 本人による登録の取り消しの許可（2026-12-29）

概要の保存本文に `selfReleaseAllowed`（必須・真偽）を加えた。概要モーダルの「本人による登録の取り消し」（許可しない／許可する）で選び、概要・配色と同じ版（概要の版）で保存する。値が変わるときは `Audits` に概要の保存と `EventSelfReleaseSettingChanged` の2件を同じコミットで書く。詳細は `docs/ui/EVENT-SELF-RELEASE-CONNECTION.ja.md`。
