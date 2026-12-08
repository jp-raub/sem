# 管理者による代理登録API（設計書6.3 PR③：サーバーAPI）

[代理登録・代理の回答更新の設計書](PROXY-REGISTRATION-DESIGN.ja.md) 3.2・3.4・4・5・6.1〜6.4のPR③。**サーバーAPI・合成検査・docsだけ**で、画面（UI）・`wwwroot`・migration・代理の回答更新・本人への画面表示は含まない。

## 範囲

- **含む**：`POST /api/ui/events/{id}/proxy/registrations`（管理者が対象者に代わってパートを登録する書込み）、**本人宛メール通知の強制**、メール文面の代理用の分岐、監査（新Action）、検査。
- **含まない（後続PR）**：代理の回答更新・`answerChanged`・回答更新メール（PR④。`BusinessNotifications.Kind` に `Answers` を足す新migrationが要る見込み）、本人への画面の注意書き（PR⑤）、UI（PR⑥〜⑧）、既存の解除メール・`/releases` の監査Detailへの操作者名・対象者名の追記（下記「見送った点」）。本APIは何からも呼ばれない（画面は未接続）。
- 既存の保存モデルだけを使う（**新migrationなし**）。`RegistrationOperations` は `Actor≠Subject` の `Kind=Register` で代理を表し、`BusinessNotifications` は `Kind=Register` のまま。新規 `Runtime/ProxyRegistrationEndpoints.cs`・`ProxyRegistrationUsers.cs`。登録コア（`EventEntryService.RegisterCoreAsync`）に代理の分岐を足した（本人の `/registration` は同じコードを `proxyReason=null` で通り、挙動は変わらない）。エンドポイントは `MapSemEventOverview()` 配下（実認証モードだけ。**demoには存在しない**）。

## 共通の規則

POSTのみ・クエリ文字列は400・`Cache-Control: no-store`・`JsonPostBoundary`（CSRF・Origin・Content-Type・本文32KiB・厳格JSON）・IP別の流量（`EventCreationEndpoints.Policy`）・ユーザー別の流量（`EventAdminOptions.ProxyRegisterUserPermitLimit`。既定20/分）。確認順は クエリ → 境界 → 通常セッション → 流量 → **権限（DB）** → 入力 → 書込み（書込みトランザクション内でも権限・対象者を再確認）。

- **権限**：通常セッション（有効・メール確認済み・SecurityStamp・失効を毎回DBで確認。限定Cookieは403、未認証・失効・停止・メール未確認は401）かつ、全体管理者または当該イベントの担当管理者。**担当外の管理者・一般利用者・不明なイベントは同じ本文・同じヘッダーの404**（入力が不正でも先に404）。担当権限は他イベントへ波及しない。全体管理者は担当でないイベントでも使える。
- **対象者の条件**：有効（`Enabled`）・メール確認済み・**メールを持つ**。不明・停止中・メール未確認・メールなし・**操作者本人**は区別せず400 `subjectId`（本人の操作は通常のAPIを使う＝Q8の既定）。他の管理者を対象にするのは可。**本人の事前同意は求めない**（Q7の既定。事後に通知し、監査に残す）。
- 入力値・例外本文・SQLは応答にもログにも出さない（固定語のコードだけ）。

## `POST /api/ui/events/{id}/proxy/registrations`

本文（5項目だけ。全て必須。余分・重複・欠落は400 `body`）：

```json
{"operationId":"<GUID>","subjectId":"<対象者のユーザーID>","phaseId":"<画面が見ていたフェーズID>","reason":"<理由 1〜500字>","slotIds":["<枠ID>", "…"]}
```

- `reason` は**必須**（trim後1〜500コードポイント。改行・タブは可、他の制御文字・孤立サロゲートは不可。Q3）。`slotIds` は1〜100件・重複なし。**通知の有無を変える項目（`notify` 等）は存在せず、足しても余分な項目として400 `body`**（通知を省略する経路を作らない）。
- 応答（200・固定キー。名前・メール・理由を含まない）：`{operationId, subjectId, results:[{slotId,status}], registered, ownPhaseSongs, maxPicks, spectatorConverted}`。`status` は `registered`／`taken`（他人が確保済み）／`already`（対象者の枠）／`unavailable`（存在しない・他イベント・削除済みの曲／定義）。部分成功は成功枠だけを確定する。成功0件・全件拒否は書込みなし（操作記録・監査・通知なし）。

| status | code | 内容 |
|---|---|---|
| 400 | `body`／`operationId`／`subjectId`／`phaseId`／`reason`／`slotIds`／`count` | 構造・型・長さ。`subjectId` は上記の不適格をすべて同一の応答で返す |
| 401／403／404 | — | 認証・限定Cookie／担当外・不明イベント（区別しない） |
| 409 | `operationId` | 同じ操作番号が別の内容（対象者・フェーズ・理由・枠のどれかが違う）で使用済み |
| 409 | `phaseChanged`／`phaseClosed` | 画面のフェーズが現在と違う（現在のフェーズIDを返す）／現在のフェーズが Custom でない・登録曲数上限が0 |
| 409 | `pickLimit`／`compatibility`／`capacity` | 曲数上限・兼務（同じ曲は1パート、または声1つ＋楽器1つ）・人数上限の超過。**全件拒否で何も書かない** |
| 409 | `notifyUnavailable` | 本人へ通知を積めないため**何も保存しない** |
| 422／429／500 | — | 保存データ判定不能／ユーザー別の流量／途中失敗（全体を巻き戻す。詳細なし） |

### 通常規則を回避させない

登録コアは本人の登録と同じ：フェーズ照合・Custom中のみ（受付期間外は管理者でも409 `phaseClosed`）・兼務・人数上限（観覧→演奏の切替は人数を増やさない）・曲数上限（**対象者の既存の登録も数える**）・条件付き更新（`AssignedUserId IS NULL`・行数確認）・観覧の解除・参加状態の版。判定は `BEGIN IMMEDIATE` の1トランザクション内で再計算するため、本人が同時に自分で登録しても同じ枠は1名だけ。

### 冪等

`RegistrationOperations.Id = "prg:" + H(操作者|イベント|操作番号)`（本人の `reg:` と別の接頭辞）。`RequestHash` に**対象者・フェーズ・理由・枠**を束縛する。同じ内容の再送は保存済みの行別結果を返し（再実行しない・通知は1通のまま）、別内容・別の対象者・別の理由での再利用は409 `operationId`。別の操作者が同じ操作番号を使っても別の操作（キーは操作者に束縛）。

### 本人への通知（強制）

- 実際に枠を確保した代理登録は、**操作記録と同じトランザクション**で本人宛の通知（`BusinessNotifications`・`Kind=Register`・`Id`＝操作記録の `Id`）を**必ず**積む。積み込みは `BusinessMailOutbox.AddAsync` の1か所（本人の登録と共通）で、代理のときだけ変更者の表示名を渡す。
- **積めなければ操作全体を巻き戻して409 `notifyUnavailable`**（枠・操作記録・監査・参加状態・通知のどれも残らない）。積めないのは、保存済みメールに制御文字がある等の異常時（メールなし・空は対象者の段階で400 `subjectId`）。何も確保できない要求（成功0件）は書込みが無いので通知も要らず、200で返す。
- 配送そのもの（SMTP）の失敗では業務を取り消さない（既存のoutbox：再送・24時間で `Failed`。F11）。本人の画面の注意書き（メールが届かなくても必ず出る最終の保証）はPR⑤。
- **payload（暗号化JSON）**：後方互換の任意項目 `By`（変更者＝操作した管理者の表示名。制御文字除去・40字）・`Op`（`ProxyRegister`）・`On`（操作の確定時刻）を足した。いずれも積込み時の値で固定（のちの改名・無効化で文面が変わらない）。旧payload（項目なし）は従来どおり読める。`Op` が未知、または `Op` があって `By` が無いpayloadは壊れた扱い（誤った文面で送らない）。**理由の本文は payload に入れない**（Q4-bの既定）。
- **文面**（`BusinessMailComposer`）：件名「【SEM】管理者があなたの演奏登録を行いました：{イベント名}」、本文「{変更者の表示名} さん（管理者）が、あなたの代わりに演奏登録を行いました。」＋種類・イベント名・開催日時・操作日時（日本時間）。**理由・本人名・曲・パート・URL・メールアドレスは出さない**。心当たりがない場合は主催者へ連絡する旨を添える。本人の通常の登録メール・解除メールの文面は変更なし。
- 送信側（`NotificationWorker.Mail.cs`）は変更していない。`RegistrationOperations` の `Kind`・`SubjectId` の再確認（`Kind=Register`・`SubjectId`＝宛先）は代理の登録でもそのまま通る。
- 日次ダイジェスト：`Kind=Register` の確定件数に代理の登録も1件として入る（Q10の既定。検査で確認）。

### 監査（`Audits.Detail` 方式）

`ActorId`＝操作した管理者、`Id`＝操作記録の `Id` ＋ `#n`。新Action（`EventAuditReader.ActionLabels` に表示名を追加）：

| Action | 表示名 | EntityId | Detail（サーバー組立） |
|---|---|---|---|
| `SongPartRegisteredByProxy` | 代理による演奏登録 | 曲ID | `代理登録：対象＝<対象者の表示名>；パート＝<パート名>；空き→登録；理由＝<理由（100字まで）>` |
| `SpectatorConvertedByProxy` | 代理による観覧から演奏への変更 | イベントID | `代理登録に伴い観覧を解除：対象＝<対象者の表示名>` |

**メール・利用者ID・自由記述の本文は書かない**（表示名は制御文字除去・40字、全体1000字以内）。理由の全文は操作記録の `Reason` 列（500字まで）にだけ残る。書込みに失敗したら全体を巻き戻す。ログへは何も出さない。

## 確認できること（ローカル）

`dotnet run --project tests/Sem.EventEntry.Checks -c Release`（`ProxyRegisterChecks.cs`。合成データ・一時SQLite・loopback HTTPS・偽の時計）と `tests/Sem.Notification.Checks`（`BusinessMailChecks.cs` の代理の通知の送信）で確認した。

- 認証・権限：全体管理者・担当管理者は可。担当外の管理者・一般・不明イベントは同一の404（入力不正でも先に404）。未認証・失効・SecurityStamp不一致・停止中・メール未確認は401、限定Cookieは403。担当権限は他イベントへ波及しない。
- 入力：クエリ・Origin・CSRF・Content-Type・余分／重複／欠落の項目（`notify`・`skipMail` を足すと400）・`operationId`・`subjectId`・`phaseId`・`reason`（必須・1〜500字・制御文字）・`slotIds` の各不正。入力不正・権限エラー・対象者不適格では何も書かない。
- 対象者：不明・停止中・メール未確認・メールなし・メール空白・本人（担当管理者・全体管理者）はすべて同一の400 `subjectId`。他の管理者は可。
- 登録：操作記録（`prg:`・Actor＝管理者・Subject＝対象者・理由つき）、枠の持ち主は対象者、参加状態、監査（新Action・表示名・Detail・メール／IDなし）、通知1通（操作記録と同じId・`Kind=Register`・payload の代理の印・変更者名・理由なし）。
- 通常規則：曲数上限（対象者の既存の登録を含む）・兼務・人数上限・先着（`taken`／`already`／`unavailable` の部分成功）・観覧→演奏の切替（人数を増やさず、代理用の監査）・受付期間外（View／Hidden／上限0）・フェーズ不一致。全件拒否は何も書かない。
- 冪等：同じ操作番号の再送は元の結果・通知1通、別の枠・別の対象者・別の理由・別のフェーズは409、別の操作者・本人の `/registration` と同じ操作番号でも衝突しない、同時の再送でも1通。
- **通知の強制**：保存メールが使えない対象者は409 `notifyUnavailable` で**何も残らない**（応答にメール・IDを出さない）。通知・監査・操作記録の書込みを強制失敗させる（SQLiteのトリガー）と全体が巻き戻る（500。通知だけ・監査だけが残らない）。
- メール文面：代理の件名・本文（変更者の表示名・種別・操作日時・イベント）、理由・本人名・曲・パート・URL・メールを含まない、`Op` が無ければ本人の通常メール、改名後も変更者名は積込み時の値、長い・制御文字を含む表示名の整形。送信側は既存の再確認を通って1通送られる。
- 本人との同時操作（同じ枠は1名だけ・通知は勝者の1通）、ユーザー別の流量（429）、日次ダイジェストの件数。
- 保存列・監査・応答・ログへメール・理由・名前・利用者IDが出ない。**既存の `/registration`・`/releases` 等の挙動不変**（`Sem.EventEntry.Checks` の既存の全検査・`Sem.EventAdmin.Checks` が従来どおり成功。本人の登録メールのpayloadに `By`・`Op` を足さない）。

## 確認できないこと・見送った点

- **CI**、PostgreSQLでの確認（SQLite固有の構文は既存と同じ型を踏襲し、新しい固有構文は足していない）。ブラウザー・実機・**実メール・実SMTP**・実認証での確認（合成データのみ。メールは偽の送信器で内容だけ確認した）。人の受入。
- **見送った点（設計書6.3のPR③の行にあるが本PRでは未実施）**：既存の解除メールへの操作者の表示名の追加、既存 `/releases` の監査Detailへの対象者の表示名の追記（既存の文面・監査・検査の期待値を変えるため、別PRで差分を明示して行う）。
- **PR②の検索・現状読取はメールを持たない対象者を除外していない**（候補に出るが、登録は400 `subjectId`）。UIが候補を出す前に揃えるかを決める。
- 設計書の未回答事項（Q4-b 理由を本人へ出すか・Q4-c・Q7・Q8・Q10・Q11）の利用者承認。本PRは既定（理由は出さない・事前同意なし・本人は400・ダイジェストに含める・兼務例外は範囲外）で実装している。
- 本人への画面の注意書き（PR⑤）が無いため、メールが届かない場合（`Failed`）に本人が知る手段は現状ない。
