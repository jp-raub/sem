# プロフィール文面の保存（WP06 PR①：サーバー側API＋合成検査）

要件の正本はNotionの要件・整合性・テスト観点。ここには実装の契約・仮判断・未接続範囲だけを置く。旧実装（保全版 `812b2784…` の `CoreProfileExtensions`）は設計と入力規則の参考にしただけで、旧Razor・旧UI・旧DBは戻していない。

## 位置づけ

- 実装は `src/Sem.Web/Runtime/`（`ProfileEditService`・`ProfileEditEndpoints`・`ProfileTextRules`）。`MapSemProfiles()`（実認証モードだけで呼ばれる）から登録されるため、**demoには存在しない**。製品の `Program.cs` は `AddSemProfileEdit()`（サービス・IP別の流量制限・調整値）の1行だけ。
- **画面（ProductUI）・画像API・固定mock（`wwwroot/`）はこのPRに含めない。** 画像API・`imageVersion` はPR②（本書の「画像API」）、画面接続はPR③。
- 新しいmigrationは作らない。Sem.Storageのモデル・DbContextも変更していない。既存の `UserProfiles`・`AspNetUsers.DisplayName`・`ProfileQuestions`・`ProfileAnswers` だけを使う。
- `Sem.Authentication` に `InternalsVisibleTo Include="Sem.Web"` を追加し、`JsonPostBoundary`（POST境界検査）と `AccountPasskeyEndpoints.SessionAsync`（通常セッションの確認）を再利用する。**InternalsVisibleToは依存ではない**（`Sem.Authentication` は `Sem.Web` を参照しない）。再利用のための可視性の変更は無い。

## エンドポイント

どちらも**本人の行だけ**を対象にし、リクエストにIDを受け取らない（IDOR無し。本文に `id`・`userId` 等の余分な項目を入れると400）。通常セッション（Application）だけが入口で、毎回DBで有効・メール確認済み・SecurityStamp一致・失効していないことを確認する。登録用・復旧用・初期設定用の限定Cookieだけの場合は**403**、Cookieなし・失効は**401**。IP別の流量制限（`sem-profile-edit`、1分60回）に加え、認証後にユーザー別（1分30回、`AccountPasskeyUserLimiter`をキー接頭辞付きで共用）を数える。応答は no-store。

### `GET /api/ui/profile/editor`

本人専用の編集用取得。クエリ・本文は400。応答は既存の読取DTOと同じ項目から、公開用の登録一覧・画像有無を除き、**`textVersion`**（`UserProfiles.RowVersion`。行が無ければ0）を加えたもの。

`{id, displayName, reading, callName, icon, social:[{service,url}], answers:[{id,text,type,value}], textVersion}`

- `answers` は現在有効な設問（`Enabled`）だけ。`value` は未回答なら `null`（NOと区別）。停止中の設問・回答は出さない。
- 保存済みJSONが不正・32000字超・設問種別が不正なら固定の422（値を含めない）。保存済みSNSのうち安全でないURLは読取APIと同じく含めない。
- **他人向けの読取DTO（`/api/ui/profiles/{id}`）には版を出さない**（既存の挙動を変えない）。画像の版（`imageVersion`）はPR②で足した（本人専用の編集用取得だけ）。

### `POST /api/ui/profile/text`

境界検査は共通の `JsonPostBoundary`（POST限定・クエリ禁止・Content-Type `application/json`・圧縮拒否・本文64KiB・UTF-8/JSON厳格・Origin完全一致・`X-CSRF-TOKEN`＋Antiforgery）。

```
{ "operationId": "…", "expectedVersion": 3, "displayName": "…", "reading": "…", "callName": "…", "icon": "🎸",
  "social": [{"service":"…","url":"https://…"}], "answers": [{"id":"…","value":"…"}] }
```

全項目が必須で、余分・重複・欠落・型違いは400。

| 結果 | 内容 |
|---|---|
| 200 | `{version, displayName, reading, callName, icon, social, skippedQuestions}`（正規化後の値） |
| 400 | `{error, code}`。`code` は `body`／`operationId`／`expectedVersion`／`displayName`／`reading`／`callName`／`icon`／`social`／`answers` のいずれか。入力値を返さない |
| 401／403 | 上記のとおり |
| 409 | `{error, currentVersion}` |
| 413／415 | 本文上限／Content-Type |
| 429 | 流量制限 |
| 500 | 保存の途中失敗。全体を巻き戻し、固定文だけを返す |

## 版と原子性

`BEGIN IMMEDIATE` の1トランザクションで、(1) 通常セッションの再確認 → (2) `UserProfiles.RowVersion` と `expectedVersion` の照合 → (3) 条件付きUPDATE（`WHERE UserId=@u AND RowVersion=@expected`）で版を+1し**更新行数が1**であることを確認 → (4) 表示名（`AspNetUsers.DisplayName`）と設問回答を同じコミットで保存する。0行・不正・例外のどれでも全体を巻き戻す（表示名・SNS・回答のどれも元のまま）。

- 版に `AspNetUsers.ConcurrencyStamp` は使わない。メール変更・画像の更新・パスキー操作で文面の版は変わらない（画像は `ProfileImages.RowVersion` で独立）。
- **`UserProfiles` の行が無い利用者（版0）は、期待値0なら行を作る（版1）。** 旧実装・招待登録（`RowVersion = 1`、`Reading=""`）と同じ作り方で、IMMEDIATEトランザクション内なので競合しない。期待値が0以外なら409（`currentVersion` 0）。

### 冪等（新migrationなし・仮判断）

`operationId` は形式検査（1〜64文字、`A-Z a-z 0-9 . _ : -`）だけで、**保存も監査・ログへの記録もしない**。再送は内容で判定する：版が `expectedVersion + 1` で、保存済みの内容が要求の正規化後の内容と一致すれば、書き込まずに200で同じ結果を返す。内容が違えば409。なお、別の端末が同じ内容を保存した場合も再送と区別されない（結果が同じなので安全）。

## 正規化と検証

自由記述・名前・SNSは**文字として保存**する（HTMLエスケープは表示側。保存値は加工しない）。

| 項目 | 規則 |
|---|---|
| 表示名 | trim後 1〜60字。制御文字・双方向制御（U+202A–202E、U+2066–2069）・書式文字（ゼロ幅等）・行/段落区切り・私用領域・未割当・不正なサロゲートは拒否。NFKCは掛けない |
| 読み | NFKC → カタカナ（`[ァ-ヶ]`）を−0x60でひらがなへ → 0〜80字、`^[ぁ-ゖー・ 　]*\z`（半角・全角スペースだけ。`\s`ではない） |
| 対面呼称 | NFKC → 0〜60字、`^[ぁ-ゖァ-ヶー・ 　]*\z` |
| 絵文字 | 空は「アイコン無し」。1書記素（`StringInfo`）・UTF-8で64バイト以下。旧実装と同じ絵文字範囲（ZWJ・異体字選択・肌色・キーキャップ結合は連結用に許可）。絵文字でない文字は拒否 |
| SNS | 最大64件。サービス名はtrim後1〜60字（表示名と同じ文字種規則）。URLは `EventLocationLink.IsSafe`（http(s)・host・userinfoなし・空白/制御/バックスラッシュなし）に加えて500字以下・書式文字なし。**保存時は除外ではなく拒否**（保存値と表示を一致させる）。`SocialJson` は日本語を `\u` 表記にしない正規化JSON（プロパティ名は読取側と同じ `Service`／`Url`）で32000字以下 |
| SNSの重複 | 同一URL（絶対URI正規形。scheme・hostの大文字小文字を同一視）は**拒否**（黙って除去しない。保存値と表示を一致させるため） |

## 設問回答（仮判断）

- 現在有効な設問（`Enabled`）にだけ保存する。**Text**＝trim後0〜1000字（改行・タブは許可、他の制御文字は拒否）、空なら行を削除。**YesNo**＝`YES`／`NO`／空（空は行を削除。**NOと未回答を区別する**）。
- 要求に含まれない設問は変更しない。**停止中（`Enabled=0`）の設問は、保存済みの値に触れず無視して `skippedQuestions` に設問IDだけ返す**（保存全体は拒否しない。値の形式も検査しない）。存在しない設問IDは400（`answers`）。同じ設問IDの重複・100件超も400。
- `UpdatedAt` は、**値を変えた（新規・更新）行だけ**を更新する。値が同じ回答や要求に無い設問は触れない。

## 検査

`dotnet run --project tests/Sem.ProfileEdit.Checks -c Release`（合成データ・一時SQLite・loopback HTTPS・偽の時計。製品の `MapSemNativeAuthentication`／`MapSemProfiles` をそのまま通す）。未認証401・限定Cookie403・失効／stamp変更／無効化後の拒否、IDOR、全項目の保存→読取APIで同じ値、読み・呼称・表示名・絵文字・SNS・設問の規則、版競合（409）・無関係な更新で版が変わらない・同時保存（5ラウンド×4並列で成功1件）・再送、トリガー注入による全体ロールバック、CSRF・Origin・クエリ・本文上限・Content-Type・余分な項目、ログ・応答に入力値を出さない（センチネル）、他人向けDTOに版が出ない、ユーザー別流量制限。`scripts/authentication-source-checks.py` に、demoに存在しない・IDを受け取らない・`Audits`に書かない・`ConcurrencyStamp`を版に使わない・画像を含まない、の静的検査を追加した。

**実ブラウザー・実機・実volume・実認証公開の確認は含まない。** demoで存在しないことは静的検査（`MapSemProfiles` が `if (product is not null)` の中だけ）で確認しており、demoホストの実行では確認していない。

## 仮判断の記録（正本で未確定。確定したら変更する）

| 項目 | 仮判断 | 備考 |
|---|---|---|
| 画像ライブラリ | Magick.NET | PR②で導入（下の「画像API」参照） |
| 冪等 | 内容一致を再送とみなす（`operationId` は形式検査のみ・保存しない） | 新migrationなし |
| SNS上限 | 64件 | 現在のUI上限に合わせた |
| 画像 | 正方形512px | PR② |
| 画像削除 | mockの既存操作を使う | PR②。新しいUIを足さない |
| SNS重複 | 拒否 | 黙って除去しない |
| 回答の `UpdatedAt` | 値が変わった行だけ | |
| 流量制限 | IP別60回／分、ユーザー別30回／分 | `ProfileEditOptions` |

## 未接続範囲

- 画像API（アップロード・削除・`imageVersion`）＝PR②（下の「画像API」）。
- ProductUI（編集モーダルの保存ボタン・結果不明時の再取得・409の扱い）＝PR③。保存ボタンと画像選択は現状どおり無効。
- QR発行。
- 監査（Audits）への記録（WP14の後続）。入力値をログへ出さない方針は検査済み。
- 保存済みの既存値が新しい上限を超える場合（例：旧データの長い表示名）は、編集用取得では返し、保存時に拒否する。UI側で「編集を開けない」と報告する扱いはPR③。

# 画像API（WP06 PR②：サーバー側API＋合成検査）

実装は `src/Sem.Web/Runtime/`（`ProfileImageEndpoints`・`ProfileImageService`・`ProfileImageProcessor`）。文面APIと同じく `MapSemProfiles()`（実認証モードだけ）から登録され、**demoには存在しない**（静的検査）。製品の `Program.cs` は変更していない（`AddSemProfileEdit()` の中で `AddSemProfileImage()` を呼ぶ）。新しいmigration・`Sem.Storage` の変更は無い（既存の `ProfileImages` 表：`Data`・`Width`・`Height`・`RowVersion`、CHECK＝空または8B〜1MiB・寸法1..512）。**画面（ProductUI）はPR③**で、このPRには含めない。

## エンドポイント

どちらも本人の行だけを対象にし、IDを受け取らない（クエリ付きは400）。通常セッションだけが入口で、限定Cookieは403・未認証／失効は401。応答は no-store。境界検査は文面APIの `JsonPostBoundary` と同じ順序（クエリ → 本文の形・Content-Type／Encoding → Origin完全一致 → `X-CSRF-TOKEN`＋Antiforgery）で、画像用に本文を生バイトとして受ける実装を持つ（`JsonPostBoundary` はJSON専用のため）。**multipart/form-dataは使わない**（ファイル名・追加パートを受け取らない）。

### `POST /api/ui/profile/image`

| 項目 | 内容 |
|---|---|
| 本文 | 画像の生バイト。`Content-Type` は `application/octet-stream` または `image/<種別>`（パラメーター・ワイルドカード不可） |
| `Content-Length` | 必須（無ければ411）。上限10MiB（超過は413。本文を読む前に拒否） |
| `X-Sem-Expected-Image-Version` | 整数（0〜2^53）。**無い＝0**。不正・重複は400（`code: expectedVersion`） |
| `X-Sem-Operation-Id` | 必須。文面APIの `operationId` と同じ形式検査（1〜64文字、`A-Z a-z 0-9 . _ : -`）だけ。保存も記録もしない（400 `code: operationId`） |

| 結果 | 内容 |
|---|---|
| 200 | `{imageVersion, width, height}`（保存した寸法） |
| 400 | `{error, code}`。`code` は `decode`（壊れている・途中で切れている・読み取れない）／`dimensions`（寸法・画素数の上限超過）／`output`（出力が1MiBを超える）／`body`／`expectedVersion`／`operationId`。入力内容・寸法・例外本文を返さない |
| 401／403 | 上記のとおり |
| 409 | `{error, currentVersion}` |
| 411／413／415 | Content-Length無し／入力10MiB超／Content-Type不正・圧縮本文・**許可形式でない画像**（`code: format`） |
| 429 | IP別・ユーザー別の流量制限、または同時変換数の上限 |
| 500 | 保存の途中失敗。全体を巻き戻し、固定文だけを返す |

### `DELETE /api/ui/profile/image`

本文なし。ヘッダー `X-Sem-Expected-Image-Version`・`X-Sem-Operation-Id` は上と同じ。既存の削除系の前例が無いため、HTTPの意味に合わせて `DELETE` とした（変更するならPR③の前に決める）。応答は 200 `{imageVersion, width:0, height:0}`／409 `{currentVersion}`。

## 形式・サイズ・変換

- 受理する形式は**JPEG・PNG・GIF（先頭フレームのみ）・WebP**。先頭バイトで判別し、拡張子・Content-Type・ファイル名を信用しない（ファイル名は読まない・保存しない・記録しない）。SVG・HEIC・TIFF・BMP・PDF・動画・不明は415（`format`）。PNGの名前を付けたテキストも同じ。
- **デコード前**に、自前のヘッダー解析（PNG IHDR・JPEG SOF・GIFの論理画面と先頭フレーム・WebP VP8/VP8L/VP8X）で寸法を取り、一辺12000以下・24M画素以下でなければ400（`dimensions`）。ImageMagick側にもポリシー（読み：JPEG・PNG・GIF・WebPだけ、書き：PNGだけ。delegate・その他のモジュールは全て拒否）とリソース制限（memory・map・disk=0・width・height・area・list-length・thread・time）を設定する二重の防御。
- 変換：EXIFの回転を適用 → 中央を正方形に切り出し → 一辺が512を超えるときだけ512×512へ縮小（**拡大しない**。短辺が512未満ならその短辺の正方形のまま）→ メタデータ全削除 → PNGで出力。出力PNGは `IHDR`・`PLTE`・`tRNS`・`IDAT`・`IEND` 以外のチャンク（日時・テキスト・EXIF・色空間）を落とす。ICCプロファイルは色変換せず除去する（広色域の画像は色が少し変わりうる）。GIF・WebP・APNGは先頭フレームだけ。
- 出力が1MiBを超えるときは256色→64色へ量子化して再試行し、それでも超えれば400（`output`）。
- 変換は `Task.Run` で行い（リクエストスレッドを塞がない）、**同時変換数は全体で2**（`ProfileImageOptions.MaxConcurrentConversions`）。空きが無ければ待たずに429。形式・寸法の拒否は変換へ進まないのでゲートを使わない。
- 失敗の応答・ログ・DBに、画像バイト・ファイル名・EXIF・寸法・例外本文を出さない。製品コードのログ呼び出し・`Audits` への書き込みは無い（静的検査）。

## 版・原子性・冪等

`BEGIN IMMEDIATE` の1トランザクションで、(1) 通常セッションの再確認 → (2) `ProfileImages.RowVersion` と期待版の照合 → (3) 条件付きUPDATE（`WHERE UserId=@u AND RowVersion=@expected`）で版を+1し**更新行数が1**であることを確認（行が無く期待版0なら作成＝版1）。途中失敗は全体を巻き戻し、元の画像が残る。**画像の版は文面（`UserProfiles.RowVersion`）と独立**で、一方の保存・削除が他方の版を変えない。

- **削除は行を消さず、空のデータ（`Data` 空・寸法0）にして版を+1する**（既存CHECK制約が許す形で、旧実装と同じ）。行を消すと版が0へ戻り、古い画面からの上書きを検出できなくなるため。画像が無い（行が無い／空）状態での削除は、期待版が現在版と一致していれば書き込まずに200（冪等）。削除後も読取APIは空画像を配信せず（404）、画像有無は `false`。`imageVersion` は削除後も維持される（例：保存→削除で2）。
- 再送の判定は内容で行う（`operationId` は保存しない）：版が期待版+1で、保存済みの画像が今回の変換結果とバイト一致すれば書き込まずに200で同じ結果。削除は版が期待版+1で既に空なら200。違えば409（`currentVersion`）。同時の保存は成功1件・他は409（複数ラウンドで検査）。
- `GET /api/ui/profile/editor` に **`imageVersion`**（`ProfileImages.RowVersion`、行が無ければ0）を追加した。他人向けの読取DTOには出さない。
- 画像の配信は既存の読取側（`/api/ui/profiles/{id}/image`。PNG・1MiB以下・512px以下・IHDRと保存寸法の一致だけ）をそのまま使い、変更していない。

## 流量制限

IP別（`sem-profile-image`、1分30回）に加え、認証後にユーザー別（1分10回、保存・削除を合算）。画像は文面（60／30回）より厳しい。値は `ProfileImageOptions`。

## 採用理由・確認結果

- **Magick.NET（`Magick.NET-Q8-AnyCPU` 15.1.1、Apache-2.0）**：旧実装（保全版 `812b2784…`）が同じ系統で、ポリシーによるコーダー限定とリソース制限・EXIF回転・メタデータ除去・GIF／WebPの扱いを一つのライブラリで賄える。パッケージ追加は `src/Sem.Web` だけ（`Sem.Authentication`・`Sem.Storage`・`Sem.Hosting` には追加していない）。
- **既知の脆弱性**：`dotnet list package --vulnerable --include-transitive`（`Sem.Web`）で「no vulnerable packages」。ネイティブ側（ImageMagick本体）の脆弱性はNuGetの脆弱性DBに現れないため、バージョン追従（Dependabot等）が必要。
- **依存検査**：`scripts/` に `PackageReference` を見る検査は無く、`deploy/Dockerfile` は `dotnet restore`／`publish` が自動で取り込むため変更不要（`cd-image.yml` は `Sem.Web.csproj` の変更を契機に動く）。
- **コンテナ**：ネイティブ（`Magick.Native-Q8-x64.dll.so`）が必要とするのは `libc`・`libm`・`libpthread`・`libresolv`・`ld-linux` だけ（コーデックは静的に組み込み済み、必要な最大のGLIBCは2.29）。基底の `mcr.microsoft.com/dotnet/aspnet:10.0`（Debian系・glibc 2.36以上）で足りる見込み。**開発環境にDockerデーモンが無く、コンテナ内での実行は未確認**（CDの初回で `docker run` による確認が必要）。注意点：(1) Magick.NETは初期化時に設定XMLを `Path.GetTempPath()`（通常 `/tmp`）へ書き出すため、**`--read-only` のコンテナでは `/tmp` に書き込める領域（tmpfs等）が必要**。(2) publishの成果物は全RID分のネイティブを含み、約55MB → 約290MB（ほぼMagick分。linux-x64だけなら約40MB）。RIDの絞り込みは別途検討する。

## 検査

`dotnet run --project tests/Sem.ProfileImage.Checks -c Release`（合成画像・一時SQLite・loopback HTTPS・偽の時計。製品の `MapSemNativeAuthentication`／`MapSemProfiles` をそのまま通す）。JPEG・GIF・WebPは、検査プロセスでは製品のImageMagickポリシー（書き込みはPNGだけ）が有効なため、コードで作った単色の帯のバイト列を `Fixtures.cs` に固定して持つ（実写真は使わない）。内容：未認証401・限定Cookie403・失効／stamp変更／無効化後の拒否、IDOR（クエリ・ヘッダー・パス）、CSRF・Origin・クエリ・Content-Length欠落・10MiB超・Content-Type・圧縮本文・版／操作IDヘッダー、各形式の保存→読取APIで同じバイト（PNG・512px以下・1MiB以下）、**中央正方形の切り出し（出力寸法と中央ピクセルの色）**・縮小・拡大しない、EXIF回転の適用とメタデータ除去（出力に補助チャンクが無い）、SVG・BMP・TIFF・PDF・HEIC・MP4・拡張子偽装・壊れた／途中で切れた画像・ピクセル数爆弾（PNG・JPEG・GIF・WebPのヘッダー偽装、巨大な論理画面・巨大な先頭フレーム）・アニメーションGIFの先頭フレーム、出力1MiB超（量子化で収める／収まらなければ400）、版競合・同時保存5ラウンド・再送、削除（行なし・あり・版不一致・再送・削除後の再保存）、文面と画像の版の独立、トリガー注入による全体ロールバック、同時変換数の上限（429）・IP別／ユーザー別の流量制限、ログ・応答に画像バイト・ファイル名を出さない・`Audits` へ書かない。`scripts/authentication-source-checks.py` に静的検査（明示認証モードだけで登録、IDを受け取らない、`Audits`・ログへ書かない、ファイル名を扱わない、Magickは変換器だけ、パッケージは `Sem.Web` だけ）を追加した。

**実ブラウザー・実機・実volume・コンテナ内実行・実認証公開の確認は含まない。**

## 仮判断の追記

| 項目 | 仮判断 | 備考 |
|---|---|---|
| 画像削除のHTTPメソッド | `DELETE` | 既存の削除系が無いため |
| 画像削除後の版 | 行を残して空にし、版を+1 | 版を戻さない。既存CHECK制約と旧実装に合わせた |
| 受理形式 | JPEG・PNG・GIF（先頭）・WebP | APNG・アニメWebPは先頭フレーム |
| 入力・寸法・画素数の上限 | 10MiB／一辺12000／24M画素 | 旧実装と同じ |
| 同時変換数 | 全体2（超過は429） | `ProfileImageOptions` |
| 流量制限 | IP別30回／分、ユーザー別10回／分 | 文面より厳しく |
| `X-Sem-Operation-Id` | 必須（形式検査のみ・保存しない） | 文面と同じ |
| ICCプロファイル | 色変換せず除去 | 広色域の画像は色が少し変わりうる |

## 未接続範囲

- ProductUI（編集モーダルの画像選択・削除・プレビュー・409／429／413の扱い）＝PR③。画像選択は現状どおり無効。
- QR発行。
- 監査（Audits）への記録（WP14の後続）。
- コンテナ内でのネイティブ実行の確認（上記）。
