# 画面デザインの選択（A〜Dの4スタイル）

配色（テーマ）・明るさとは別に、画面の「形・余白・罫線」を4種類から選べる。**サイトの既定はサービス管理 → 共通設定 →「サイトのテーマ設定」**、**個人の上書きは「表示設定」**。優先順は 個人 → サイト既定 → A。イベントごとの層は持たない。

| 値（API） | 保存値 | 名前 | 特徴 |
|---|---|---|---|
| `soft` | 0 | A やわらか | 現在の見た目そのもの（何も上書きしない。既定） |
| `clean` | 1 | B クリーン | 角丸8px・余白小さめ・罫線細め。表や一覧を多く載せても疲れにくい |
| `tonal` | 2 | C トーナル | 大きな丸み（24px）・ボタンはピル型・面を薄い色で塗り枠線なし |
| `sharp` | 3 | D シャープ | 角丸なし（チェック・ラジオの枠も四角）・黒の細い罫線・表の見出し行は反転・見出しに下線 |

## 仕組み

- 保存：`UserThemePreferences.Style`・`SiteThemePreferences.Style`（[保存基盤](../storage/FOUNDATION.ja.md)）。
- 読取：`GET /api/ui/appearance`（と編集用 `…/editor`）が `style`（文字列）を返す。編集用には本人の選択（`style`、未設定は `null`）と継承値（`inherited.style`）を含む。
- 保存：個人は `POST /api/ui/appearance/personal` の `style`（必須。`null`＝継承）、サイトは `POST /api/ui/themes`（サイトの既定）の `site.style`（必須。`null`＝A）。値は `soft／clean／tonal／sharp` か `null` だけ。範囲外・型違い・欠落は400（`code: style`）。
- 表示：`appearance-view.js` が `<html data-style>` を切り替える。スタイルは固定のスタイルシート（`#sem-design-style`）で、色は配色の変数に従う。**利用者の入力はCSSに入らない**（CSSの上書きは別の仕組みで扱う）。
- 固定mock（`wwwroot/`）は変更していない。mockとの食い違いは製品側の方針どおり。

## 未実施

- 実機・実環境での目視（スマホ幅・ダーク）は未確認。ローカル（合成DB・HTTPS）の検査まで。
