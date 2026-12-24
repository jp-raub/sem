# イベントのヘッダー画像の保存・削除（入力10MiB・安全な縮小保存）

要件F04（イベント概要）の画像部分。保留（運用区分＝保留）だった「概要ヘッダー画像｜入力10MiBと安全な縮小保存」を、2026-12-24 のユーザー指示（開発の全面再開）で再開して接続する。固定mock171資産は変更しない。mockのlocalStorage・data URL保存は製品へ流用しない。

## 範囲

- **含む**：担当管理者または全体管理者による、イベントのヘッダー画像の**保存（置換）と削除**。概要編集モーダルの「ヘッダー画像」欄（選択・プレビュー・削除・結果表示）。
- **含まない**：画像の版管理（下記）、トリミングの指定、複数画像、ヘッダー画像のロールバック表示の変更（スナップショットは既存どおり `EventHeaderImages` を全置換する）。
- 新しいmigration・モデル変更は無い。保存先は既存の `EventHeaderImages`（イベントごとに1行：PNG・幅・高さ）。

## API（実認証モードだけ。demoには存在しない）

実装は `Runtime/EventHeaderImageEndpoints.cs`・`EventHeaderImageService.cs`・`EventHeaderImageProcessor.cs`。`MapSemEventOverview()` の中で登録し、サービスは `AddSemEventAdmin()` から登録する。読取は既存の `GET /api/ui/events/{id}/header`（正規化済みPNGだけを配信）のまま。

| 操作 | 内容 |
|---|---|
| `PUT /api/ui/events/{id}/header` | 本文は画像のバイト列（`application/octet-stream` または `image/*`。`Content-Length` 必須・最大10MiB）。応答 `{hasHeader:true, changed, width, height}` |
| `DELETE /api/ui/events/{id}/header` | 本文なし。画像が無くても成功（`changed:false`）。応答 `{hasHeader:false, changed, width:0, height:0}` |

- 境界検査（クエリ禁止・Content-Type／Encoding・Origin完全一致・`X-CSRF-TOKEN`＋Antiforgery・10MiB超は413）と、同時変換数のゲート（429）はプロフィール画像と共通（`ProfileImageEndpoints.Boundary`・`ProfileImageGate`）。ユーザー別の流量制限は `EventAdminOptions.HeaderImageUserPermitLimit`（既定10回／窓）。
- **権限は入力検査・変換より先に確認する**。未認証401、限定Cookie403、非担当・一般・不明なイベントは区別せず同じ404（本文・ヘッダーも同一）。権限の無い利用者へ画像の検査結果（415／400）は返さない。書込みでは同じトランザクション（BEGIN IMMEDIATE）内で再確認する。
- 応答は全て `Cache-Control: no-store`。画像のバイト・ファイル名・例外本文は応答・ログ・監査へ出さない。

## 変換（保存時にサーバーで行う）

1. デコード前に、先頭バイトで形式（JPEG・PNG・GIF先頭フレーム・WebP）を判別し、ヘッダーの寸法・画素数（長辺12000px・2400万画素まで）を判定する。さらに、原寸の展開がImageMagickのメモリ上限（256MiB）を超える画像（実測：約2000万画素までは通り、6000x4000の2400万画素は超える）は、変換中に検出して400 `dimensions` で拒否する（スマホの約4800万画素の写真は縮小してから選ぶ必要がある）。許可形式でなければ415 `format`、寸法超過は400 `dimensions`、壊れた画像は400 `decode`。ImageMagickにもポリシー・資源制限を設定する（プロフィール画像と同じ二重の防御）。
2. EXIFの回転を適用してからメタデータを全削除する。**切り出さず縦横比を保ち**、長辺を1600px以下へ縮小する（拡大しない）。
3. PNGで出力し、必要なチャンク（IHDR・PLTE・tRNS・IDAT・IEND）以外を取り除く。出力が1MiBを超えるときは、色数（256色→64色）、それでも超えるときは長辺（1200px→800px）を段階的に下げる。最後まで超えれば400 `output` で拒否する。
4. 保存済みの値は既存の読取が再検査する（PNG署名・IHDRと幅高さの一致・1600px以下・1MiB以下。違えば422）。

## 送信前の縮小（ブラウザー）

スマホの写真（約2400万〜4800万画素・10MiB超）は、サーバーの上限（10MiB・約2000万画素。ImageMagickのメモリ上限256MiB）を緩めずに保存できるよう、**送信前にブラウザーで縮小する**。ファイルが3MiBを超える、または長辺が3200pxを超えるときだけ、`createImageBitmap`（EXIFの向きを適用）で読み、長辺2400pxのJPEG（品質0.9。透明部分は白）へ描き直して `PUT` する。小さい画像は原本をそのまま送る。ブラウザーが読めない・縮小できないときは原本を送り、10MiBを超えれば「縮小できませんでした」と表示する。原本の上限は100MiB（それ以上は読み込まない）。サーバーは縮小済みかどうかを信用せず、常に同じ検査・変換を行う。

## 保存・競合・監査

- 画像は概要の下書き・保存（`POST …/overview`）とは**独立**。`SessionEvents.RowVersion`・概要・配色は変えない。選んだ時点で保存し、削除は即時。
- 画像の版は持たない（最後の操作が残る）。同じ画像の再送は、保存済みとバイト一致なら書かず、監査も増やさない（`changed:false`）。
- 書く表は `EventHeaderImages` と `Audits` だけ。監査は `EventHeaderImageSaved`（Detail＝「ヘッダー画像を設定」または「ヘッダー画像を変更」）と `EventHeaderImageDeleted`（Detail＝「ヘッダー画像を削除」）。イベント監査画面では「ヘッダー画像の設定／削除」・分類「設定の変更」で表示する。

## 画面（`ProductUI/event-view.js`）

概要編集モーダルの「ヘッダー画像」欄（採用mockのDOM：`#header-upload`・`#image-preview`・`#remove-image`）を有効にし、案内の `#header-status`（`role=status`）を足した。
ファイルを選ぶとすぐ `PUT`、「画像を削除」で `DELETE`。送信中は選択・削除を無効にし、結果は固定語で表示する（形式・読取不可・寸法・出力上限・10MiB超・権限・流量制限・通信失敗）。画像を選んでも「下書きに反映」「変更を保存」は不要で、概要の入力中の下書きには影響しない。

## 検査

- `tests/Sem.EventAdmin.Checks/HeaderImageChecks.cs`（`--header-image` で単体実行。coreにも含む）：認可（未認証・限定Cookie・非担当・一般・不明の同一404・入力検査より先に拒否）、境界（Origin・CSRF・Content-Type・クエリ・本文つきDELETE・10MiB超・極端に短い本文）、形式・寸法・出力上限の拒否、変換結果（1600x800へ縮小・補助チャンク除去・小さい画像は拡大しない・EXIF回転・約2000万画素のJPEG・WebP・アニメーションGIFの先頭フレーム・2400万画素の拒否）、書く表の限定、冪等、置換・削除、監査画面の表示、流量制限。
- `scripts/event-overview-browser.cjs`（`SEM_FOCUSED_OVERVIEW=1`）：選択→保存→プレビュー、画像でないファイルの拒否、2400万画素（6000x4000）の画像がブラウザーで縮小されて保存される（1600x1067）、削除。

## 未確認（実施していないこと）

実機・実volume・公開環境での画像の保存・表示、実カメラの写真での変換結果、人の受入。検査は合成画像（PNG、EXIF回転つきJPEG、約2000万画素のJPEG、WebP、アニメーションGIF）だけで、API検査はローカルで実施した。
