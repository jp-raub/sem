# 個人の配色（テーマ・明暗）の保存と取消復帰（WP08-A）

要件F11／F12。固定mock171資産は変更せず、既存の表示設定モーダル（[段階契約](PERSONAL-DISPLAY-EDITOR.ja.md)）の「適用」を、製品の保存APIへ接続する。読取側は [APPEARANCE-READ-CONNECTION.ja.md](APPEARANCE-READ-CONNECTION.ja.md)。デモのlocalStorage保存・模擬反映は製品へ流用しない。

## 範囲

- **含む**：本人の個人の層（`UserThemePreferences`）の保存・取消。保存後の即時反映・再読込後の保持・失敗の区別表示。
- **含まない**：サイト・イベントの層の編集、テーマカタログの編集（いずれも未接続のまま。`SiteThemePreferences`・`EventThemePreferences`・`ThemeCatalogEntries` には書かない）。
- 新しいmigration・モデル変更は無い。`src/Sem.Storage`・`Sem.Authentication`・`Sem.Hosting`・`Program.cs`・`wwwroot/` は変更しない。

## API（実認証モードだけ。demoには存在しない）

実装は `Runtime/AppearanceEditService.cs`・`AppearanceEditEndpoints.cs`。`MapSemAppearance()`（製品の `Program.cs` からのみ呼ばれる）が `MapSemAppearanceEdit()` を、`AddSemProfileEdit()` が `AddSemAppearanceEdit()` を呼ぶ。

### 現在の保存値と版（既存の読取を拡張）

`GET /api/ui/appearance/editor`（および `/api/ui/events/{id}/appearance/editor`）の編集DTOへ **`version`**（`UserThemePreferences.RowVersion`、行が無ければ0）を加えた。個人の選択（`color`・`mode`）と同じ読取snapshotで返すので、画面の選択と版が食い違わない。他人向け・通常の解決DTO（`/api/ui/appearance`）には版を出さない。新しいGETは作っていない。

### `POST /api/ui/appearance/personal`

通常セッション（Application）の本人だけ。対象IDを受け取らない（`userId`・`id` 等の余分な項目は400）。限定Cookieは403、未認証・失効・SecurityStamp不一致・無効化は401。境界は共通の `JsonPostBoundary`（POST限定・クエリ禁止・`application/json`・本文4KiB・Origin完全一致・`X-CSRF-TOKEN`＋Antiforgery）。応答は全て `Cache-Control: no-store`。

```
{ "expectedVersion": 1, "themeId": "rose" | null, "mode": "system" | "light" | "dark" | null }
```

3項目すべて必須（余分・重複・欠落・型違いは400）。`null` は「下位の層（イベント→サイト→既定）へ継承」。`mode` の保存値は 0＝system／1＝light／2＝dark（既存のCHECK制約と読取側の対応のまま。APIでは既存の編集DTOと同じ文字列を使う）。

| 結果 | 内容 |
|---|---|
| 200 | `{version, themeId, mode}`（保存後の個人の層） |
| 400 | `{error, code}`。`code` は `body`／`expectedVersion`／`themeId`／`mode`。`themeId` は `^[a-z0-9]+(-[a-z0-9]+)*$`・64字以内で、かつカタログに存在するものだけ。入力値は返さない |
| 401／403 | 未認証・失効／限定Cookie |
| 409 | `{error, currentVersion}`。版の不一致 |
| 429 | IP別（既定60/分）・ユーザー別（既定30/分）の流量制限 |
| 500 | 固定文言。SQL・値・例外本文は返さず、全体を巻き戻す |

保存は BEGIN IMMEDIATE の1トランザクション：通常セッション再確認 → テーマ存在確認 → 版照合（行なし＝0）→ 行なしなら追加（版1）、あれば `RowVersion == expectedVersion` の条件付きUPDATE（版+1・行数1を確認）。同時保存は成功1件・他は409。**冪等**：版が `expectedVersion+1` で保存済みの内容が要求と一致する再送は、書き込まず200（同じ結果）を返す。

### 取消の表現と版

「個人設定を取り消す」は `themeId:null, mode:null` の保存で表す。**行は削除せず両方NULLで残し、版は戻さず+1する。** 削除して版0へ戻すと、古い画面の「版0からの保存」が、その後の別の保存を黙って上書きできる（ABA）ため。読取側はNULLの層を継承として扱うので、取消後の解決結果は「行が無い」ときと同じになる（検査で確認）。色とモードは独立して取り消せる（片方だけ `null` も可）。

## 画面（`ProductUI/appearance-view.js`・`authentication.js`）

mockの既存DOM（`#dialog` の配色・明るさ・「適用」・キャンセル）だけを使い、DOMは足さない。

- 読込成功後に「適用」を有効化する（読込失敗・不正DTOでは無効のまま）。説明文の「保存は未接続」は、保存の動作の説明へ置き換えた。
- 選択変更は従来どおり即時プレビュー（メモリだけ）。**適用**で `/api/auth/csrf` → `POST /api/ui/appearance/personal`（`expectedVersion` は読込時の `version`）。
- 200（応答が送った内容・版+1と一致）なら、同じ対象の解決結果を読取APIから取り直して適用・確定し、モーダルを閉じる。再取得に失敗した場合はプレビューと同じ合成結果を確定する（保存自体は完了している）。応答が不正なら成功と扱わず「結果を確認できません」。
- 変更なしの適用は要求を送らず閉じる（版を進めない）。
- キャンセル・×・Escape・背景は保存せず、開いた時点の確定表示へ戻る。保存中（要求中）は選択と適用を無効化する。
- 失敗は種別ごとに表示を分ける：409（他の操作で更新済み。適用を無効化し、開き直しを促す）／429／400（選択肢の変更）／5xx／通信失敗（保存されたか不明と明示）／不正な成功応答。いずれもモーダルを開いたまま、取消で保存済みの配色へ戻る。401は本人の私的表示を破棄して再ログインへ。
- 保存中にモーダルが閉じられた場合は要求を中断せず、完了後に同じ対象の解決結果だけを適用する（失敗時は何も確定しない）。
- 配色をWeb Storageへ保存しない。ログ・監査（`Audits`）にも書かない（個人の表示の好みで、認証・権限に関わらないため。メール変更等の個人設定保存の流儀に合わせ、入力値・トークンを記録しない）。

## 検証経路

- `tests/Sem.AppearanceEdit.Checks`（CIの integration-checks）：未認証401・限定Cookie403・失効後拒否・他人の行を触れない・保存→既存の読取APIの合成結果・不明themeId／範囲外modeは400・取消で既定（サイト層）へ戻る・版競合409・同時保存・再送200・CSRF／Origin／クエリ／本文上限／Content-Type・流量制限（IP別・ユーザー別）・ロールバック・ログ／応答に入力値なし。
- `scripts/appearance-editor-browser.cjs`（既存の配色集中・全接続回帰へ統合。専用stepは追加していない）：実APIでの保存・再読込・取消・失敗の区別・実409・401、Web Storage不使用。
- `scripts/authentication-source-checks.py`：実認証モードだけで登録・IDを受け取らない・行を削除しない・Audits／ログへ書かない。

## 未確認

実機（スマートフォン等）・実volume・公開環境での確認、サイト・イベントの配色編集、カタログ編集は未実施・未接続。
