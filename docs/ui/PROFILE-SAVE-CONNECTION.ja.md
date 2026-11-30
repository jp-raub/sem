# プロフィール文面の保存（WP06 PR①：サーバー側API＋合成検査）

要件の正本はNotionの要件・整合性・テスト観点。ここには実装の契約・仮判断・未接続範囲だけを置く。旧実装（保全版 `812b2784…` の `CoreProfileExtensions`）は設計と入力規則の参考にしただけで、旧Razor・旧UI・旧DBは戻していない。

## 位置づけ

- 実装は `src/Sem.Web/Runtime/`（`ProfileEditService`・`ProfileEditEndpoints`・`ProfileTextRules`）。`MapSemProfiles()`（実認証モードだけで呼ばれる）から登録されるため、**demoには存在しない**。製品の `Program.cs` は `AddSemProfileEdit()`（サービス・IP別の流量制限・調整値）の1行だけ。
- **画面（ProductUI）・画像API・固定mock（`wwwroot/`）はこのPRに含めない。** 画像はPR②、画面接続はPR③。
- 新しいmigrationは作らない。Sem.Storageのモデル・DbContextも変更していない。既存の `UserProfiles`・`AspNetUsers.DisplayName`・`ProfileQuestions`・`ProfileAnswers` だけを使う。
- `Sem.Authentication` に `InternalsVisibleTo Include="Sem.Web"` を追加し、`JsonPostBoundary`（POST境界検査）と `AccountPasskeyEndpoints.SessionAsync`（通常セッションの確認）を再利用する。**InternalsVisibleToは依存ではない**（`Sem.Authentication` は `Sem.Web` を参照しない）。再利用のための可視性の変更は無い。

## エンドポイント

どちらも**本人の行だけ**を対象にし、リクエストにIDを受け取らない（IDOR無し。本文に `id`・`userId` 等の余分な項目を入れると400）。通常セッション（Application）だけが入口で、毎回DBで有効・メール確認済み・SecurityStamp一致・失効していないことを確認する。登録用・復旧用・初期設定用の限定Cookieだけの場合は**403**、Cookieなし・失効は**401**。IP別の流量制限（`sem-profile-edit`、1分60回）に加え、認証後にユーザー別（1分30回、`AccountPasskeyUserLimiter`をキー接頭辞付きで共用）を数える。応答は no-store。

### `GET /api/ui/profile/editor`

本人専用の編集用取得。クエリ・本文は400。応答は既存の読取DTOと同じ項目から、公開用の登録一覧・画像有無を除き、**`textVersion`**（`UserProfiles.RowVersion`。行が無ければ0）を加えたもの。

`{id, displayName, reading, callName, icon, social:[{service,url}], answers:[{id,text,type,value}], textVersion}`

- `answers` は現在有効な設問（`Enabled`）だけ。`value` は未回答なら `null`（NOと区別）。停止中の設問・回答は出さない。
- 保存済みJSONが不正・32000字超・設問種別が不正なら固定の422（値を含めない）。保存済みSNSのうち安全でないURLは読取APIと同じく含めない。
- **他人向けの読取DTO（`/api/ui/profiles/{id}`）には版を出さない**（既存の挙動を変えない）。画像の版（`imageVersion`）はPR②で足す。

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
| 画像ライブラリ | Magick.NET | PR②で導入。このPRでは追加していない |
| 冪等 | 内容一致を再送とみなす（`operationId` は形式検査のみ・保存しない） | 新migrationなし |
| SNS上限 | 64件 | 現在のUI上限に合わせた |
| 画像 | 正方形512px | PR② |
| 画像削除 | mockの既存操作を使う | PR②。新しいUIを足さない |
| SNS重複 | 拒否 | 黙って除去しない |
| 回答の `UpdatedAt` | 値が変わった行だけ | |
| 流量制限 | IP別60回／分、ユーザー別30回／分 | `ProfileEditOptions` |

## 未接続範囲

- 画像API（アップロード・削除・`imageVersion`）＝PR②。
- ProductUI（編集モーダルの保存ボタン・結果不明時の再取得・409の扱い）＝PR③。保存ボタンと画像選択は現状どおり無効。
- QR発行。
- 監査（Audits）への記録（WP14の後続）。入力値をログへ出さない方針は検査済み。
- 保存済みの既存値が新しい上限を超える場合（例：旧データの長い表示名）は、編集用取得では返し、保存時に拒否する。UI側で「編集を開けない」と報告する扱いはPR③。
