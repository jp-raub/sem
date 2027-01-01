# 管理者による代理登録・代理の回答更新API（設計書6.3 PR③・PR④：サーバーAPI）

[代理登録・代理の回答更新の設計書](PROXY-REGISTRATION-DESIGN.ja.md) 3.2・3.4・4・5・6.1〜6.4のPR③（代理登録）とPR④（代理の回答更新。後半の節）。**サーバーAPI・合成検査・docs（PR④は新migration 1件）だけ**で、画面（UI）・`wwwroot`・本人への画面表示は含まない。

## 範囲

- **含む**：`POST /api/ui/events/{id}/proxy/registrations`（管理者が対象者に代わってパートを登録する書込み）、**本人宛メール通知の強制**、メール文面の代理用の分岐、監査（新Action）、検査。
- **含まない（後続PR）**：本人への画面の注意書き（PR⑤）、UI（PR⑥〜⑧）、既存の解除メール・`/releases` の監査Detailへの操作者名・対象者名の追記（下記「見送った点」）。本APIは何からも呼ばれない（画面は未接続）。
- 既存の保存モデルだけを使う（**新migrationなし**）。`RegistrationOperations` は `Actor≠Subject` の `Kind=Register` で代理を表し、`BusinessNotifications` は `Kind=Register` のまま。新規 `Runtime/ProxyRegistrationEndpoints.cs`・`ProxyRegistrationUsers.cs`。登録コア（`EventEntryService.RegisterCoreAsync`）に代理の分岐を足した（本人の `/registration` は同じコードを `proxyReason=null` で通り、挙動は変わらない）。エンドポイントは `MapSemEventOverview()` 配下（実認証モードだけ。**demoには存在しない**）。

## 共通の規則

POSTのみ・クエリ文字列は400・`Cache-Control: no-store`・`JsonPostBoundary`（CSRF・Origin・Content-Type・本文32KiB・厳格JSON）・IP別の流量（`EventCreationEndpoints.Policy`）・ユーザー別の流量（`EventAdminOptions.ProxyRegisterUserPermitLimit`。既定20/分）。確認順は クエリ → 境界 → 通常セッション → 流量 → **権限（DB）** → 入力 → 書込み（書込みトランザクション内でも権限・対象者を再確認）。

- **権限**：通常セッション（有効・メール確認済み・SecurityStamp・失効を毎回DBで確認。限定Cookieは403、未認証・失効・停止・メール未確認は401）かつ、全体管理者または当該イベントの担当管理者。**担当外の管理者・一般利用者・不明なイベントは同じ本文・同じヘッダーの404**（入力が不正でも先に404）。担当権限は他イベントへ波及しない。全体管理者は担当でないイベントでも使える。
- **対象者の条件**：有効（`Enabled`）・メール確認済み・**メールを持つ**。不明・停止中・メール未確認・メールなし・**操作者本人**は区別せず400 `subjectId`（本人の操作は通常のAPIを使う＝Q8の既定）。他の管理者を対象にするのは可。**本人の事前同意は求めない**（Q7の既定。事後に通知し、監査に残す）。
- 入力値・例外本文・SQLは応答にもログにも出さない（固定語のコードだけ）。

## `POST /api/ui/events/{id}/proxy/registrations`

本文（次の5項目が必須。任意は下記の `partException` だけ。余分・重複・欠落は400 `body`）：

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

### 兼務の例外（QRQ19・F06）

任意項目 `partException`（真偽。型違いは400 `partException`、省略は偽）を `true` にすると、**同じ曲の兼務の制限だけ**を外して登録する（楽器2つ、声2つ、3つ目など）。曲数・人数・先着・フェーズ・権限・通知の強制は変わらない。理由は必須のまま。`RequestHash` にも束縛するので、例外の有無だけが違う再利用は409 `operationId`。監査の Detail は、制限を超えた曲の枠だけ「空き→登録（兼務の例外）」になる（制限内の枠は従来どおり）。自分自身は対象にできない（400 `subjectId`。QEX2の回答待ち）。

画面は、409 `compatibility` を受けたあとだけ、確認ダイアログに「兼務の例外として登録する」のチェック（`#proxy-part-exception`）を出す。本人からの申請と管理者の承認は、続くPRで作る。

### 冪等

`RegistrationOperations.Id = "prg:" + H(操作者|イベント|操作番号)`（本人の `reg:` と別の接頭辞）。`RequestHash` に**対象者・フェーズ・理由・枠**を束縛する。同じ内容の再送は保存済みの行別結果を返し（再実行しない・通知は1通のまま）、別内容・別の対象者・別の理由での再利用は409 `operationId`。別の操作者が同じ操作番号を使っても別の操作（キーは操作者に束縛）。

### 本人への通知（強制）

- 実際に枠を確保した代理登録は、**操作記録と同じトランザクション**で本人宛の通知（`BusinessNotifications`・`Kind=Register`・`Id`＝操作記録の `Id`）を**必ず**積む。積み込みは `BusinessMailOutbox.AddAsync` の1か所（本人の登録と共通）で、代理のときだけ変更者の表示名を渡す。
- **積めなければ操作全体を巻き戻して409 `notifyUnavailable`**（枠・操作記録・監査・参加状態・通知のどれも残らない）。積めないのは、保存済みメールに制御文字がある等の異常時（メールなし・空は対象者の段階で400 `subjectId`）。何も確保できない要求（成功0件）は書込みが無いので通知も要らず、200で返す。
- 配送そのもの（SMTP）の失敗では業務を取り消さない（既存のoutbox：再送・24時間で `Failed`。F11）。本人の画面の注意書き（メールが届かなくても必ず出る最終の保証）はPR⑤。
- **payload（暗号化JSON）**：後方互換の任意項目 `By`（変更者＝操作した管理者の表示名。制御文字除去・40字）・`Op`（`ProxyRegister`）・`On`（操作の確定時刻）を足した。いずれも積込み時の値で固定（のちの改名・無効化で文面が変わらない）。旧payload（項目なし）は従来どおり読める。`Op` が未知、または `Op` があって `By` が無いpayloadは壊れた扱い（誤った文面で送らない）。**理由の本文は暗号化payloadの `Reason` に入れる**（QPROXY2。管理者入力のみ。1〜500字）。
- **文面**（`BusinessMailComposer`）：件名「【SEM】管理者があなたの演奏登録を行いました：{イベント名}」、本文「{変更者の表示名} さん（管理者）が、あなたの代わりに演奏登録を行いました。」＋種類・イベント名・開催日時・操作日時（日本時間）。本文に**管理者が入力した理由**（「管理者が入力した理由：」の節。プレーンテキストのまま・改行は `\n` へ揃える・件名には入れない）を出す。登録した曲とパートを曲ごとに1行で出す（[登録・解除メールの接続](BUSINESS-MAIL-CONNECTION.ja.md#文面)）。**本人名・URL・メールアドレスは出さない**。心当たりがない場合は主催者へ連絡する旨を添える。本人の通常の登録メール・解除メールにも同じ曲とパートの節がある。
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
- 登録：操作記録（`prg:`・Actor＝管理者・Subject＝対象者・理由つき）、枠の持ち主は対象者、参加状態、監査（新Action・表示名・Detail・メール／IDなし）、通知1通（操作記録と同じId・`Kind=Register`・payload の代理の印・変更者名・理由）。
- 通常規則：曲数上限（対象者の既存の登録を含む）・兼務・人数上限・先着（`taken`／`already`／`unavailable` の部分成功）・観覧→演奏の切替（人数を増やさず、代理用の監査）・受付期間外（View／Hidden／上限0）・フェーズ不一致。全件拒否は何も書かない。
- 冪等：同じ操作番号の再送は元の結果・通知1通、別の枠・別の対象者・別の理由・別のフェーズは409、別の操作者・本人の `/registration` と同じ操作番号でも衝突しない、同時の再送でも1通。
- **通知の強制**：保存メールが使えない対象者は409 `notifyUnavailable` で**何も残らない**（応答にメール・IDを出さない）。通知・監査・操作記録の書込みを強制失敗させる（SQLiteのトリガー）と全体が巻き戻る（500。通知だけ・監査だけが残らない）。
- メール文面：代理の件名・本文（変更者の表示名・種別・操作日時・イベント）、理由の本文は出る（記号・改行を含んでも件名・宛先へ影響しない・空なら節なし）。本人名・URL・メールを含まない・曲とパートは曲ごとに1行、`Op` が無ければ本人の通常メール、改名後も変更者名は積込み時の値、長い・制御文字を含む表示名の整形。送信側は既存の再確認を通って1通送られる。
- 本人との同時操作（同じ枠は1名だけ・通知は勝者の1通）、ユーザー別の流量（429）、日次ダイジェストの件数。
- 保存列・監査・応答・ログへメール・理由・名前・利用者IDが出ない。**既存の `/registration`・`/releases` 等の挙動不変**（`Sem.EventEntry.Checks` の既存の全検査・`Sem.EventAdmin.Checks` が従来どおり成功。本人の登録メールのpayloadに `By`・`Op` を足さない）。

## `POST /api/ui/events/{id}/proxy/answers`（PR④：代理の回答更新）

本文（5項目だけ。全て必須。余分・重複・欠落は400 `body`。**`comment`・`notify` 等は余分な項目**）：

```json
{"operationId":"<GUID>","subjectId":"<対象者のユーザーID>","phaseId":"<画面が見ていたフェーズID>","reason":"<理由 1〜500字>","answers":{"<設問ID>":{"value":"<YES／NO／自由記述／空文字＝消去>","expectedAt":"<画面が見ていた UpdatedAt。行が無ければ空文字>"}}}
```

- 共通の規則・権限・対象者の条件・`reason` は代理登録と同じ（本文上限は本人の回答更新と同じ320KiB、ユーザー別の流量は `EventAdminOptions.ProxyAnswersUserPermitLimit`。既定20/分）。`answers` は1〜50件のオブジェクトで、各設問は `value`（2000字まで・制御文字不可）と `expectedAt`（64字まで）の2項目だけ。違反は400 `answers`。
- 応答（200・固定キー。名前・メール・理由・回答の値を含まない）：`{operationId, subjectId, status:"updated", changed}`（`changed`＝値が変わった設問の数）。

| status | code | 内容 |
|---|---|---|
| 400 | `body`／`operationId`／`subjectId`／`phaseId`／`reason`／`answers` | 構造・型・長さ・回答の規則（未知・使用停止の設問、YES/NO以外、必須の設問の未回答） |
| 401／403／404 | — | 代理登録と同じ |
| 409 | `operationId` | 同じ操作番号が別の内容（対象者・フェーズ・理由・値・`expectedAt` のどれかが違う）で使用済み |
| 409 | `phaseChanged`／`phaseClosed` | 画面のフェーズが現在と違う（現在のフェーズIDを返す）／現在のフェーズが Custom でない（上限0の Custom は本人と同じく可） |
| 409 | `answerChanged` | 設問の `expectedAt` が1つでも現在の `UpdatedAt` と違う（本人や別の管理者が先に更新）。不一致の設問IDを `questionIds` で返し、**合っている設問も含めて何も保存しない** |
| 409 | `notParticipant` | 対象者が演奏者でも観覧者でもない |
| 409 | `notifyUnavailable` | 値が変わるのに本人へ通知を積めないため**何も保存しない** |
| 422／429／500 | — | 代理登録と同じ |

- **通常規則を回避させない**：回答コア（`AnswersOnlyCoreAsync`）を本人の `/answers` と共有する。フェーズ照合・Custom中のみ・有効な設問・YES/NO・必須（保存済みの回答で補う規則も同じ）・参加者の判定は本人と同じ。判定・照合・書込みは `BEGIN IMMEDIATE` の1トランザクション内。
- **冪等**：`RegistrationOperations.Id = "pra:" + H(操作者|イベント|操作番号)`（本人の `ans:`・代理登録の `prg:` と別）、`Kind=Answers`。`RequestHash` に対象者・フェーズ・理由・各設問の値と `expectedAt` を束縛。再送は保存済みの `changed` を返す（`expectedAt` が古くなっていても再実行しない）。照合に失敗した要求は記録しない。
- **値の変化なし**：全ての値が現在と同じなら `changed=0` で、通知・監査を書かない（操作記録だけ。本人の回答更新と同じ）。
- **本人への通知（強制）**：値が変わったときは操作記録と同じトランザクションで `BusinessNotifications`（**`Kind=Answers`**・`Id`＝操作記録の `Id`）を必ず積み、積めなければ全体を巻き戻して409 `notifyUnavailable`。本人の `/answers` は従来どおり通知を積まない（`Kind=Answers` の通知は代理の印つきだけ受け付ける）。payload は `Op=ProxyAnswers`・`By`（変更者の表示名）・`On`（操作日時）で、**理由・回答の値は入れない**。送信側の再確認（`RegistrationOperations` の `Kind` と `SubjectId` の一致）は変更していない。
- **文面**：件名「【SEM】管理者があなたの回答を更新しました：{イベント名}」、本文「{変更者の表示名} さん（管理者）が、あなたの代わりに設問への回答を更新しました。」＋種類「代理による回答の更新」・イベント名・開催日時・操作日時、「回答の内容は SEM のイベントページで確認できます。」。**理由・設問・回答の値・本人名・URL・メールは出さない**。`Kind` と `Op` の組が合わない（`Answers` で印なし、`Register` に `ProxyAnswers` 等）は文面を作らない（送らない）。
- **監査**：新Action `EventAnswersUpdatedByProxy`（表示名「代理による設問回答の更新」・EntityId＝イベントID）。Detail は `代理更新：対象＝<対象者の表示名>；理由＝<理由（100字まで）>；<設問名>：YES→NO；<設問名>（自由記述）：更新`（設問は表示順。YES/NOは前後の値、空は「未回答」、自由記述は「更新」だけ）。理由を設問より前に置くのは、全体1000字の切り詰め（「…ほかN件」）でも理由を残すため（設計書4.1の例からの変更）。本人の回答更新の監査（`EventAnswersUpdated`）は書かない。
- **保存基盤**：`BusinessNotifications.Kind` のCHECKへ `Answers` を足す新migration `20261208124027_AddProxyAnswersNotificationKind`（[保存基盤](../storage/FOUNDATION.ja.md)・`model-provenance.json` の差分記録）。

### 確認できること（ローカル・PR④）

`tests/Sem.EventEntry.Checks/ProxyAnswersChecks.cs`・`tests/Sem.Notification.Checks/BusinessMailChecks.cs`（代理の回答更新の通知）・`tests/Sem.Storage.Checks`（新migration）で確認した。

- 権限（全体・担当は可、一般・本人・担当外・不明イベントは同一の404で入力検査より先、未認証・停止・SecurityStamp不一致は401、限定Cookieは403）、入力の各不正（`notify`・`skipMail`・`comment` を足すと400）、対象者の不適格（不明・停止中・未確認・メールなし・本人）が同一の400 `subjectId`。いずれも何も書かない。
- 成功時の回答・`UpdatedAt`・操作記録（`pra:`・理由・変わった件数）・通知1通（`Kind=Answers`・payload の代理の印・変更者名・理由なし）・監査Detail（YES/NOの前後・自由記述は「更新」・表示名）。担当管理者の操作・消去（`→未回答`）・観覧者の回答。
- `expectedAt`：1設問だけの不一致・空と時刻の取り違え・全件の不一致で、409 `answerChanged`（設問ID）・何も保存しない。最新値で送り直せば成功。
- 冪等（再送・別の値／`expectedAt`／対象者／理由／フェーズは409・本人の `ans:` と衝突しない・同時の再送でも1通）。
- 回避させないこと（未知・使用停止の設問、YES/NO以外、必須の消去・必須未回答の対象者、非参加者、受付期間外 View／Hidden、フェーズ不一致、他イベントの担当）。
- 通知の強制（保存メールが使えない対象者は409 `notifyUnavailable` で何も残らない。値が変わらない要求は通知不要で200）、通知・監査・回答の書込みの強制失敗で全体が巻き戻る（500）。
- 本人との同時更新（6回。代理が先なら本人の後勝ち＋通知1通、本人が先なら代理は `answerChanged` で本人の値を上書きしない）。表示名・設問名の整形、流量（429）、保存列・監査・応答・ログへメール・理由・回答・名前・利用者IDが出ないこと。
- 送信側：`Answers` の代理通知が送られる、操作記録の `Kind` 不一致は取消（`Operation`）、本人の回答更新では積めない、`Op` の取り違えは `Payload` 失敗。
- **既存の `/answers` の挙動不変**（`Sem.EventEntry.Checks` の既存の全検査が従来どおり成功。本人の回答更新は通知を積まない）。

## 確認できないこと・見送った点

- **CI**、**新migrationの実DB・PostgreSQLへの適用**（合成の一時SQLiteでのみ確認。CHECKの置換だけで、SQLite固有の新しい構文は足していない）、PostgreSQLでの確認（SQLite固有の構文は既存と同じ型を踏襲し、新しい固有構文は足していない）。ブラウザー・実機・**実メール・実SMTP**・実認証での確認（合成データのみ。メールは偽の送信器で内容だけ確認した）。人の受入。
- **見送った点（設計書6.3のPR③の行にあるが本PRでは未実施）**：既存の解除メールへの操作者の表示名の追加、既存 `/releases` の監査Detailへの対象者の表示名の追記（既存の文面・監査・検査の期待値を変えるため、別PRで差分を明示して行う）。
- **PR②の検索・現状読取はメールを持たない対象者を除外していない**（候補に出るが、登録は400 `subjectId`）。UIが候補を出す前に揃えるかを決める。
- 設計書の未回答事項（Q4-c・Q7・Q8・Q10・Q11）の利用者承認。本PRは既定（Q4-bは「代理登録・解除は理由を出す」で回答済み＝QPROXY2、回答更新の理由は出さない・事前同意なし・本人は400・ダイジェストに含める・兼務例外は範囲外）で実装している。
- PR④：`expectedAt` は `UpdatedAt`（ミリ秒）との一致のため、同じミリ秒内の本人と管理者の更新は理論上検出できない。新migrationの Down は `Kind=Answers` の通知行が残っていると失敗する。
- ~~本人への画面の注意書き（PR⑤）が無い~~ → PR⑤で追加した（下記）。

## 本人への表示（PR⑤）

設計書3.3・6.3のPR⑤。**新しいエンドポイント・migration・要求は追加せず**、既存の `GET /api/ui/events/{id}`（`sem-event-read`の同じ1要求）の応答の**末尾へ `proxyChanges` を追加**した（`managedSpectators` の後ろ）。読取は同じSQLite読取snapshot内の1クエリで、読取レート枠を余分に消費しない（要求数は不変）。

- 内容：`[{kind:"register|answers|release", at, byName}]`（新しい順・**最大3件**）。**本人が対象（`SubjectId`＝本人）かつ操作者が別人（`ActorId`≠本人）**の `RegistrationOperations`（`Register`／`Answers`／`Release`／`RemoveSpectator`。後ろ2つは `release`）から派生する。本人自身の操作は出ない。**理由・回答値・操作者のID・メールは選ばない**（Q4-bの既定）。値が1つも変わらなかった代理の回答更新（`changed=0`）は本人の状態に影響がないので除く。
- `byName`：操作者の**現在の表示名**（`AuditDetailText.Name`で整形・40字）。設計書3.3の「積込み時の値を操作記録側に残せない場合は操作者のIDから現在の表示名を引く」を採った（`RegistrationOperations`に表示名列がなく、新migrationを避けるため。のちの改名は画面へ反映される。メール文面は積込み時の値で固定のまま）。
- UI（`ProductUI/event-view.js`）：「YOUR ENTRY」の枠内、`#entry-panel` の上に `div.notice.proxy-changes#proxy-changes[role=status]`を出す。文は種別ごとに、何が起きたかがそのまま分かる形にする（代理の登録：「管理者（山田 管理）が、あなたの代わりに演奏パートを登録しました」／代理の回答：「…設問の回答を更新しました」／管理者の解除：「管理者が、あなたの演奏パートの登録を解除しました」「…観覧のみの申込みを解除しました」／本人の取り消し申請が承認された記録（操作記録のキーが `slf:`）：「あなたの取り消しの申請が承認され、登録を取り消しました」。いずれも末尾に（日時））。**解除・承認された取り消しでは管理者の名前を出さない**（解除メール・監査に名前を入れない決まり QRL1＝A と同じ。`byName` は null）。代理の登録・回答は操作した管理者の名前を出す（代理操作の設計どおり）。名前・日時は文字として挿入。読取専用の派生表示で、**既読管理（新しい保存）・消す操作はない**。`wwwroot` は変更しない（mockに無い注意書き＝製品側だけ。Q1=Aと同じ扱い）。本人の `ownAnswers`・枠は元から最新値の再取得で反映され、入力中の下書きは既存の `enSync` の規則のまま（上書きしない）。
- 設計書との差：①設計書は「直近N件（既定3件）」と「5件まで」が併記されている→**3件**に統一。②`byName` は積込み時固定ではなく現在の表示名。③設計書の「管理者名が他の画面で既に公開されているか」（3.3 4.）は未確認のまま（メールでは設計どおり名前を出している）。
- 検査：`Sem.EventEntry.Checks`（`ProxyAnswersChecks` の「本人への表示」）で、本人の詳細にだけ出る・種別／日時／表示名の3項目だけ・理由／操作者ID／回答値／メールを含まない・操作した管理者・担当管理者・別の利用者には出ない・`changed=0` と本人自身の操作は出ない、を確認。`Sem.EventDetail.Checks`・`QuestionReadChecks`・`EntryChecks` の末尾項目の検査を更新。登録（`Register`）・解除（`Release`）由来の表示は同じクエリ・同じ写像だが、専用の自動検査は未追加。
- 未実施：CI、実機、実メール、人の受入、集中ブラウザー検査（`SEM_FOCUSED_*`。代理の専用stepはUI（PR⑥〜⑧）で追加予定）。

## 本人による兼務の例外の申請（QRQ19・F06）

本人が理由を書いて申請し、担当管理者（または全体管理者）が承認したときに登録する。migration `AddCombinedPartRequests`。

- API：`POST /api/ui/events/{id}/part-exception-requests`（`{operationId, phaseId, slotId, reason}`）、`GET` 同（管理者は全件・理由つき、参加者は自分の分だけ）、`POST …/{requestId}/cancel`（`{}`）、`POST …/{requestId}/decision`（`{approve[, reason]}`）。
- 申請できるのは、受付中のフェーズで、追加する枠が空いていて、通常の登録では兼務の制限で断られる場合だけ（それ以外は409 `notNeeded`／`slotUnavailable`／`pickLimit` 等）。1申請＝1枠。
- 申請中は枠を確保しない（QEX1の回答待ち。おすすめのAで実装）。承認のときにフェーズ・曲数・人数・空きを判定し直し、外すのは兼務の判定だけ。満たさなければ409で、申請は確認待ちのまま残る（却下・取り下げはできる）。
- 管理者は自分の申請を承認も却下もできない（409 `selfDecision`。QEX2の回答待ち。取り消し申請と同じ扱い）。
- 通知：申請→担当管理者と全体管理者へ「承認が必要な項目がある」。承認→本人への登録の確定の通知（受信箱・Push・メール）を1回だけ。却下→本人の受信箱。
- 監査：承認は代理登録と同じ記録（「空き→登録（兼務の例外）」、理由は固定文）。申請・判断の理由は承認の履歴（`ApprovalRecords`）にだけ残し、申請の行からは消す。
- 画面：イベントの登録欄（制限で断られたあと、1つだけ選んでいるときに「理由を書いて兼務を申請」）、同じ欄の「兼務の例外の申請」、承認待ちボックス（`#/admin/approvals/partException/<id>`）。
- 検査：`Sem.EventEntry.Checks`（`PartExceptionChecks`）、`SEM_FOCUSED_SELF_RELEASE` のブラウザー検査の「3y」。
