# 画面のカスタムCSS（管理者・利用者の上書き）

管理者は**サイト全体**、利用者は**自分の画面だけ**に、生のCSSを上書きできる。入口は、個人が「表示設定」の「カスタムCSSを編集…」、管理者が「サービス管理 → サイトのテーマ設定」の「サイトのカスタムCSSを編集…」。適用の順は、固定のスタイル（A〜D）→ サイトのCSS → 個人のCSS → 保護規則。

## サーバーの検査（保存時。`CustomCssRules`）

保存できるのは、通常の宣言と `@media`・`@supports`・`@keyframes` だけ。次は固定コード（`code`）で400を返し、入力の断片は返さない。

| code | 拒否するもの |
|---|---|
| `size` | 16384文字を超える |
| `control` | 改行・タブ以外の制御文字 |
| `escape` | バックスラッシュ（`\`）。文字の組み立てによる難読化を防ぐ |
| `markup` | `<` |
| `comment` | 閉じていない・対にならないコメント |
| `url` | `url()`・`src()`・`image()`・`image-set()`・`cross-fade()`・`element()`・`paint()`（コメント・空白で割っても検出） |
| `import` | `@import` |
| `at-rule` | 上記以外の `@` ルール（`@font-face`・`@namespace` など） |
| `script` | `expression()`・`behavior:`・`-moz-binding`・`javascript:`・`vbscript:`・`data:`・`@charset` |
| `important` | `!important`（アプリ側の保護規則を上書きさせない） |
| `braces`・`quote` | 波かっこ・引用符の不整合 |

本文が空のまま有効にはできない（`enabled`）。有効→無効にしても本文は残る（直して再び有効にできる）。DB上の本文が今の検査を通らない場合（検査の強化・保管の復元・直接変更）は、読取で `enabled=false` として返す。

## 保存・API

- 保存：`UserThemePreferences`・`SiteThemePreferences` の列 `CustomCss`（TEXT NULL）・`CustomCssEnabled`（INTEGER NOT NULL DEFAULT 0）。CHECK で有効は0/1・本文は16384文字まで（migration `AddCustomCss`。[保存基盤](../storage/FOUNDATION.ja.md)）。版は各行の `RowVersion`（配色の保存と共通）。
- `GET /api/ui/custom-css`：`{site:{css,enabled,version}, personal:{…}}`。ログイン済みなら誰でも読める（CSSは秘密ではない）。専用の流量制限（IP別。配色の読取の枠を使い切らせない）。
- `POST /api/ui/custom-css/personal`：本人の層。`{expectedVersion,css,enabled}`。CSRF・通常セッション・ユーザー別の流量制限。版が違えば409、同じ内容の再送は同じ結果。
- `POST /api/ui/custom-css/site`：サイトの層（全体管理者だけ。一般は403）。**同じコミットで監査へ記録**（`SiteCustomCssChanged`・EntityId `site`・Detail は「有効／無効；N文字」。本文は書かない）。個人の層は、本人の設定として監査の対象外。
- サービス設定の自動バックアップ・復元（`ServiceSettingsRestorer`）にサイトの層を含む。この列が無い古い保管は「なし・無効」へ戻す。

## 画面での安全策

- 適用は `<style id="sem-custom-css-site">`・`…-personal` の2枚（`textContent` に入れるだけで、HTMLとして解釈しない）。CSPは `default-src 'self'; img-src 'self' data:` のまま。外部への読み込みは `url()` の拒否とCSPの二重で止める。個人のCSSは本人のブラウザーにだけ適用される。
- 保護規則（`#sem-custom-css-guard`。最後に置く）：警告・状態表示・確認ボタン・ダイアログを `visibility`・`opacity`・`clip-path`・`pointer-events`・`transform`・`filter` で隠せない。保存側が `!important` を拒否するので、利用者のCSSはこの規則を上書きできない。
- 実測による自動無効化：CSSを外したときは見えていた重要な表示（警告・確認ボタン・開いているダイアログ）が、適用すると見えなくなったら（`display:none`・大きさ0など）、そのページではCSSの適用を止め、理由を `role="alert"` で表示する（保存値は変えない）。
- 逃げ道：URLに `?sem-css=off` を付けると、サイト・個人のCSSを適用せずに開ける。壊れたCSSで操作できなくなったときも、ここから直せる。

## 未実施

- 実機・実環境での確認は未実施（公開版では migration の適用が要る）。ローカル（合成DB・HTTPS・実ブラウザー）の検査まで。
- サイトのCSSを画面から保存する操作の実ブラウザー検査は未整備（APIの認可・監査はAPI検査で確認）。
