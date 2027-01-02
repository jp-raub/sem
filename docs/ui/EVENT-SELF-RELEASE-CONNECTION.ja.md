# 本人による登録の取り消し（自己解除）とイベントごとの許可設定


> **2026-12-29 変更（申請と承認）**：本人の取り消しは「即時取り消し」から「理由を書いて申請し、担当管理者が承認して初めて取り消す」へ変わった。以下の「本人による取り消し（参加者）」「画面」「通知」のうち、即時に取り消す旨の記述はこの節が優先する。許可設定（イベントごと・既定は許可しない）は従来どおり。
>
> - **申請**：`POST /api/ui/events/{id}/my-releases`（本文に `reason`＝3〜500字を足す）。枠ごと・観覧ごとに1件の申請（表 `SelfReleaseRequests`、状態 `Pending／Approved／Rejected／Cancelled`）を作るだけで、登録は変えない。同じ対象の承認待ちが残る間は409 `requestPending`。操作番号で再送は同じ結果になる。観覧のみの登録も対象。
> - **本人**：`GET …/my-release-requests`（自分の承認待ちだけ。理由・氏名は返さない）、`POST …/my-release-requests/{requestId}/cancel`（取り下げ）。
> - **担当管理者（または全体管理者）**：一覧は理由・氏名つき。`POST …/my-release-requests/{requestId}/decision`（`{approve}`）。**取り消しが確定する場所は `EventEntryService.ConfirmSelfReleaseAsync` の1か所**で、`EventReleaseService.ApplyAsync`（枠の条件付き更新・観覧削除・操作記録・解除メール・監査）を通す。承認者を操作者、申請者を対象、申請の理由を理由として記録する。キャンセル待ちの繰り上げは `ApplyAsync` の末尾から呼ぶ（別接続）。決定すると理由は消す（保存は申請中だけ）。
> - **通知**：申請が届くと担当管理者と全体管理者（申請者本人は除く。下の「申請の通知と承認待ちボックス」が現行）へ、受信箱と管理者向け通知（種類 `self-release`）。承認・却下は申請者の受信箱へ。承認時は通常の解除メールも送る。
> - **2026-12-30 変更（観覧のみは即時）**：観覧のみの取り消し（`spectator=true`）は承認不要。申請と同じ要求の中で `ConfirmSelfReleaseAsync` を通して即時に確定し、申請行は `Approved`（理由は消去、`DecidedBy`＝本人）で保存する。確認待ちを作らず、担当管理者への申請通知も送らない（解除メール・監査・操作記録は従来どおり）。応答の観覧の行は `status=Approved`。演奏パートの取り消しは従来どおり承認が必要。画面は観覧のみのとき「取り消す」ボタンと「承認なしで、すぐに取り消されます」の案内。
> - **画面**：登録欄の「取り消しを申請」→理由つきモーダル→「承認待ち」「申請を取り下げ」。管理者は登録欄の「取り消しの申請」で理由を見て「承認して取り消す」「却下」。
> - **許可設定の置き場所（2026-12-29）**：イベント詳細の「概要を編集」の入力欄「本人による登録の取り消し」（許可しない／許可する）へ移した。概要・配色と同じく「下書きに反映」→編集barの「変更を保存」で保存し、概要の保存本文・応答・編集用読取に `selfReleaseAllowed`（真偽）が加わる。変更したときは概要の監査に加えて従来どおり `EventSelfReleaseSettingChanged`（許可しない → 許可する）も残す。登録欄の専用ボタンは廃止した。旧API `POST …/self-release-setting` は画面から呼ばない互換の経路として残す（版は見ない）。
> - **検査**：`SelfReleaseChecks.cs`（申請・取り下げ・承認・却下・同時決定・失敗時の巻き戻し）、`event-self-release-browser.cjs`（83検査）。実機・実メール・Pushは未確認。

参加者本人が、自分の演奏パートの登録と観覧のみの申込みを、受付中に自分で取り消せるようにする接続。**本人による取り消しは、イベントごとに管理者が「許可する／許可しない」を設定し、許可したイベントだけで使える（既定は許可しない）**。サーバーAPI（`POST /api/ui/events/{id}/my-releases` と、許可設定の `POST /api/ui/events/{id}/self-release-setting`）と、製品側UI（`ProductUI/event-view.js` の「自分の登録」欄・管理者向けの許可設定欄・確認モーダル）を1つのPR（#355）で接続する。既存の本人系API（[演奏登録](EVENT-ENTRY-CONNECTION.ja.md)・[観覧申込み](EVENT-SPECTATOR-RELEASE-CONNECTION.ja.md)）と管理者の解除（[EVENT-RELEASE-CONNECTION](EVENT-RELEASE-CONNECTION.ja.md)）の規則を再利用する。許可設定の保存のため **新migration `AddEventSelfReleaseSetting`**（`SessionEvents.SelfReleaseAllowed`）を追加した（[保存基盤](../storage/FOUNDATION.ja.md#本人による登録の取り消しの許可設定migration-addeventselfreleasesetting)）。

## 決定と、mockとの関係

- **オーナーの決定**：本人による取り消しは、イベントごとに管理者がOK/NGを設定する。OKのイベントだけ本人が取り消せる。
- 採用mock（`src/Sem.Web/wwwroot/`。不変）には、**本人が自分の登録を取り消す操作がない**。登録欄の末尾に「登録後のキャンセルは運営へご相談ください」とあり、登録済みの自分の枠は無効のボタン（`disabled`）で、解除できるのは管理者の「登録解除」（選択した枠を理由つきで解除。`reasonModal`）だけ。mockの解除は `localStorage` 上の模擬で、製品へは流用しない。
- したがって**既定は「許可しない」**（新規イベントも、migration前からある既存イベントも）。許可しないイベントでは、参加者にはmockと同じ「登録後のキャンセルは運営へご相談ください」を出し、「取り消す」は出さない。許可したイベントだけ、**mockに無い製品側の追加UI**（「自分の登録」欄と確認モーダル）を出す。固定mockは変更しない。
- Notionの要件は参照できていない（このPRで読んでいない）。台帳・要件との差異があれば、PRのレビューで確認する。

## 許可設定（管理者）

### 保存

- `SessionEvents.SelfReleaseAllowed`（`INTEGER NOT NULL DEFAULT 0`。EFでは `bool`、CLRの既定も false）。**既存のイベントは migration で 0（許可しない）になる**（行の書換えは無く、列の既定値で埋まる）。新規イベント（イベント作成API）も既定で 0。
- CHECK制約は付けない（SQLiteでは表の作り直しになるため、`ALTER TABLE ADD COLUMN` だけにした。値は製品が bool としてだけ読み書きする）。
- 概要の版（`SessionEvents.RowVersion`）は**変えない**。概要の編集（版照合あり）を開いている間に許可設定を変えても、概要の保存が409にならない（概要の保存はこの列を書かず、許可設定はこの列だけを書く）。

### API

`POST /api/ui/events/{id}/self-release-setting`（実認証モードだけ。demoには存在しない。`MapSemEventOverview` から登録）。

- 権限：概要の保存と同じ「イベント管理権限」＝**全体管理者または担当管理者**（通常セッションを毎回DBで再確認し、`Enabled`・`EmailConfirmed`・`SecurityStamp`・失効を見る）。**参加者・非担当の管理者・不明なイベントは区別せず同じ404**（存在を漏らさない）。権限の確認は入力検査（400）より先。限定Cookie（登録・復旧・初期設定）は403、未認証は401。
- 要求：`{ "allowed": true | false }` だけ（過不足・重複・型違いは400 `body`）。応答（200）：`{ allowed, changed }` だけ（`changed` は値が変わったか）。
- **契約は「値の指定」**：同じ値の再送は何も書かずに `changed:false` を返す（冪等）。操作番号・版は使わない（真偽値の指定なので、結果不明の再送・他の管理者が先に同じ値へ変えた場合も同じ結果になる。古い画面からの「逆の値」の指定は、確認モーダルを経た利用者の明示の操作として最後の指定を採る）。
- 書込み：`BEGIN IMMEDIATE` の1トランザクションで、現在値の確認→条件付きUPDATE（1行確認）→監査。途中失敗は全体を巻き戻し、500（詳細なし）。
- 監査：`Action = EventSelfReleaseSettingChanged`（監査ログの表示名「本人による取り消しの設定変更」）、`ActorId`＝変更した管理者、`EntityId`＝イベント、`Detail`＝「本人による登録の取り消し：許可しない → 許可する」（逆も同じ形）。値が変わったときだけ書く。
- 境界：CSRF・Origin・本文上限1KiB・`Cache-Control: no-store`・クエリ文字列は400（他の管理APIと同じ `JsonPostBoundary`）。流量はIP別が `sem-event-admin`、ユーザー別が `EventAdminOptions.SelfReleaseSettingUserPermitLimit`（既定30回／分）。
- 読取：イベント詳細の読取（`GET /api/ui/events/{id}`）の**末尾**に `selfReleaseAllowed`（真偽値）を足した。追加の読取要求は無い（詳細の読取の共有窓を余分に消費しない）。既存項目の名前・並びは不変。

### UI（管理者）

- **置き場所**：イベント詳細の**登録欄**（`#entry-panel`、閲覧表示）の「自分の登録」の下に、`#self-release-setting`（見出し「本人による登録の取り消し」、現在の設定の文 `#self-release-setting-state`、「許可する」「許可しない」の2ボタン `[data-self-release-setting]`。現在の値のボタンは押下状態・無効）。詳細の `canManage`（全体管理者・担当管理者）のときだけ出し、**編集modeでは出さない**。
- 置き場所の理由：①編集mode（概要・フェーズ・タイムテーブル・設問・担当管理者）は「下書き→編集barの『変更を保存』で一括確定」の流儀で、即時に確定するこの設定を混ぜると、下書きと保存済みの区別・部分失敗の表示が崩れる。②概要の編集モーダル（`POST .../overview`）へ足すと概要保存の契約（本文の項目・版・応答）を変えることになる。③運営タブ（チェックイン・当日進行・参加者への通知・代理登録）へ新しいタブを足すと、タブの並び・数を前提にした既存の検査と採用mockの構成を変える。④登録欄は、この設定が切り替える案内文（`#entry-scope`「登録後のキャンセルは運営へご相談ください」）と「自分の登録」欄がある場所で、閲覧表示の即時操作（確認モーダル→送信→詳細の再取得）は本人の取り消し・コメント削除と同じ流儀になる。
- 操作：押していない方のボタンで確認モーダル（既存の `#dialog`、title「本人による登録の取り消し」。許可は「参加者は受付中に…「自分の登録」欄から取り消せます」、不許可は「「登録後のキャンセルは運営へご相談ください」と表示し…管理者による解除は引き続き編集モードから」）。キャンセル・×・EscapeではPOSTしない。確認ボタン（「許可する」／「許可しない」）で即時に1回送る。送信中は×・Escape・キャンセル・ボタンを無効にし、二重クリックでも1要求。
- 結果：`{allowed, changed}` を検証できた200（`allowed` が送った値と一致）だけを成功とし、モーダルを閉じてトースト・登録欄の「処理結果」へ1行（「本人による登録の取り消しを「許可する」にしました」等、変わらなければ「すでにその設定になっています」）を出し、**詳細を取り直す**。確定した失敗（400・403・404・429）はモーダルを開いたまま「設定は変更していません。」を含む固定文。403・404は再送ボタンを無効にし、閉じると詳細を取り直す。**結果不明（通信失敗・5xx・形式違いの200・値の違う200）は成功と表示せず**、同じボタンで**同じ本文を再送**して確認する（値の指定なので操作番号は不要）。文は `textContent` だけで入れる。状態はメモリだけ。
- 配線は本人の取り消しと同じダイアログ（`dataset.selfRelease`・`selfReleaseSubmit`・`closeSelfRelease`）を使い、`authentication.js` は変えていない。

## 本人による取り消し（参加者）

### 規則

- **イベントの許可設定が「許可する」のときだけ**：許可しないイベントでは409 `selfReleaseDisabled`（固定文「このイベントでは、登録後のキャンセルは運営へご相談ください。」。何も書かない）。判定は閲覧権限の確認（不明・Hiddenを見られない利用者は同じ404＝設定の有無を漏らさない）と、保存済みの結果の再送の**後**、フェーズの照合の**前**。**許可が後で外されても、成功済みの同じ `operationId` の再送は保存済みの結果を返す**（これまでの再送の規則どおり）。管理者自身もこのAPIでは設定に従う（他人の解除は管理者の解除API）。
- **対象は本人の登録だけ**：自分が登録した演奏枠（`SongParts.AssignedUserId == 自分`）と、自分の観覧のみの申込み（`EventSpectators`）。他人の枠・存在しない枠・他イベントの枠・削除済みの曲／定義の枠が1つでも含まれれば**全件拒否**（409 `assignmentChanged`＋該当の `slotIds`。何も書かない。他人の枠と存在しない枠は区別しない）。対象者を指定する項目は無く、足しても400 `body`。
- **受付フェーズ（Custom）の間だけ**：画面のフェーズ（`phaseId`）が現在の有効フェーズと違えば409 `phaseChanged`（現在のフェーズIDを返す）、有効フェーズが `Custom` でなければ409 `phaseClosed`。曲数上限（`MaxPicks`）は問わない（0でも取り消せる）。**同じ `operationId` の再送は、フェーズが閉じた後でも保存済みの結果を返す**。
- **権限**：演奏登録・観覧申込みと同じ閲覧権限（通常セッションを毎回DBで再確認し、`Enabled`・`EmailConfirmed`・`SecurityStamp`・失効を見る。不明なイベント・Hiddenを見られない利用者は同じ404）。権限の確認は入力検査（400）より先。限定Cookie（登録・復旧・初期設定）は403。
- **冪等**：`RegistrationOperations.Id = "slf:" + H(本人|イベント|operationId) + "/" + n`（演奏登録の `reg:`・管理者の解除の `rel:` と接頭辞を分ける）。`Kind` は `Release`／`RemoveSpectator`（管理者の解除と同形式。行0に全項目の結果）、`SubjectId` も本人。同じ内容の再送は保存済みの結果を返し（何も書かない）、別の内容の同じ `operationId` は409 `operationId`。**既に空いた枠・既にない観覧は `already`**（何も書かず、操作記録も作らない）。
- **書込み**：管理者の解除と**同じ書込み部**（`EventReleaseService.ApplyAsync`。枠の条件付き更新・観覧の削除・操作記録・参加状態・監査を同じ `BEGIN IMMEDIATE` のトランザクションで）を共有する。途中失敗は全体を巻き戻し、500（詳細なし）。
- **監査**：管理者の解除と同じ `Action`（`SongPartReleased`＝演奏登録の解除、`SpectatorRemoved`＝観覧申込みの削除）で、`ActorId`＝本人。`Detail` は「本人による枠の取り消し：理由＝本人の操作」（観覧は「観覧申込みの削除：理由＝本人の操作」）。名前・メール・パート名は書かない。理由は受け取らない（操作記録の `Reason` は固定語「本人の操作」）。
- **流量**：IP別は演奏登録と同じ政策（`sem-event-entry`）、ユーザー別は `EventEntryOptions.SelfReleaseUserPermitLimit`（既定20回／分）。CSRF・Origin・本文上限（32KiB）・`Cache-Control: no-store` は本人系の他のAPIと同じ（`JsonPostBoundary`）。クエリ文字列は400。

### API

`POST /api/ui/events/{id}/my-releases`（実認証モードだけ。demoには存在しない。`MapSemEventEntry` から登録）。

- 要求：`{ "operationId": GUID, "phaseId": string, "slotIds": string[0..100], "spectator": bool }` の4項目だけ（全て必須。余分・重複・欠落は400 `body`）。枠も観覧も指定しない要求は400 `count`。`slotIds` の不正は `slotIds`、`spectator` が真偽値でなければ `spectator`、`operationId`・`phaseId` の不正はそれぞれの固定語。
- 成功（200）：`{ operationId, results: [{kind:"slot", slotId, status} | {kind:"spectator", status}], released, removed }`。`status` は `released`／`removed`／`already`。観覧の項目に利用者IDは付けない。名前・メール・本文は返さない。
- エラー：400（`body`／`operationId`／`phaseId`／`slotIds`／`spectator`／`count`）、401、403、404、409（`selfReleaseDisabled`／`operationId`／`phaseChanged`＋`currentPhaseId`／`phaseClosed`／`assignmentChanged`＋`slotIds`）、413、415、422、429、500。
- 通知：**解除メール（`BusinessNotifications`）は積まない**（本人の操作のため。管理者の解除は本人宛てに積む）。`ApplyAsync` に `mail`（既定 true）を足し、本人の取り消しだけ false を渡す。

### UI（`ProductUI/event-view.js`）

- **許可しないイベント**（詳細の `selfReleaseAllowed` が true 以外。欠落・型違いも許可しない扱い）：「自分の登録」欄も「取り消す」も出さない。登録欄の案内（`#entry-scope`）は採用mockと同じ「登録後のキャンセルは運営へご相談ください（管理者は編集モードで理由つきの解除ができます）」。
- **許可したイベント**：登録欄（`#entry-panel`）の「処理結果」の下に `#self-release`（見出し「自分の登録」）を出す。本人が演奏者なら自分の枠を「曲 / パート」で並べ、各行に「取り消す」（`button.danger[data-self-release="slot"][data-self-slot]`）。観覧のみなら「観覧のみの申込み」と「取り消す」（`data-self-release="spectator"`）。編集modeでは出さない。有効フェーズが `Custom` でないときは、行は表示するが取り消すボタンは出さず「受付期間外のため、登録の取り消しはできません。変更が必要なときは運営へご相談ください。」と案内する（`#self-release-note`）。`#entry-scope` は「自分の登録は、受付中に「自分の登録」欄から取り消せます（管理者は編集モードで理由つきの解除ができます）」。
- **確認モーダル**：「取り消す」で既存の `#dialog`（title「登録の取り消し」）を開く。本文は「「曲 / パート」の参加登録を取り消しますか？」（観覧は「観覧のみの申込みを取り消しますか？」）と、枠が空く旨の補足。文は `textContent` だけで入れる。キャンセル・×・Escapeで閉じるとPOSTしない。「取り消す」で**即時に1回**送る（下書きにしない）。送信中は×・Escape・キャンセル・ボタンを無効にし、二重クリックでも1要求。
- **送信**：本文は `{operationId, phaseId, slotIds, spectator}`（対象は1行ずつ）。`operationId` は対象ごとにメモリで保持し、**結果不明（通信失敗・5xx・形式違いの200・`operationId` の違う200）は成功と表示せず、同じ対象・同じ `operationId` で再送**して確認する。400・403・404・409・422・429のように何も記録されなかったと言える応答は、次の送信で新しい `operationId`。成功判定は、`operationId` 一致・項目の完全一致・`status` が `released`／`removed`／`already` のどれかを検証できた200だけ。
- **結果**：成功したらモーダルを閉じ、トースト「登録を取り消しました」（`already` は「既に取り消されています」）を出し、詳細を取り直す。登録欄の「処理結果」にも1行残す。失敗は**モーダルを開いたまま**「何も取り消していません。」を含む固定文で示す。403・404・422と、409の `selfReleaseDisabled`（画面を開いた後に許可が外された。「このイベントでは、登録後のキャンセルは運営へご相談ください」）／`phaseChanged`／`phaseClosed`／`assignmentChanged` は再送しても同じなので再送ボタンを無効にし、閉じると詳細を取り直す（許可が外れていれば「取り消す」が消え、案内が戻る）。
- **状態**：本人×イベントのメモリだけ。`localStorage`／`sessionStorage`／Cookieへは保存しない。認証の消失・本人の変更で捨てる（`commentActor`）。

## 仮判断（依頼の既定案から変えた点）

- 許可設定APIの本文は `{allowed}`（依頼の例 `{operationId?, value, expectedVersion?}` から、名前を `allowed` にし、操作番号・版を持たない最小の契約にした）。真偽値の指定は再送しても同じ結果になり、版（`RowVersion`）を使うと概要の編集の版照合と競合するため。
- 許可設定の置き場所は、編集modeではなく閲覧表示の登録欄（理由は上の「置き場所の理由」）。
- 許可しないイベントの `my-releases` は409 `selfReleaseDisabled`（404にはしない。閲覧できるイベントで「イベントがない」と区別できなくなるため。閲覧できないイベントは従来どおり404）。
- 他人・存在しない枠は**全件拒否の409 `assignmentChanged`**（管理者の解除と同じ形）。404にすると、本人の画面が古いだけの場合（先に管理者が解除して他人が登録した等）も「イベントがない」と区別できないため。
- Customの間だけ（曲数上限は問わない）。演奏登録は `MaxPicks == 0` で受け付けないが、取り消しは受け付ける。
- 監査の `Action` は管理者の解除と同じにし、`ActorId == 対象者` と `Detail`（「本人による…」）で区別する。許可設定の変更は新しい `Action`（`EventSelfReleaseSettingChanged`）。
- 管理者への通知は**日次ダイジェスト**（`DailyDigest`。`RegistrationOperations` の `Register`／`Release` 件数）に本人の取り消し（`Kind=Release`）も自動的に数えられる。（初版の記述。申請の即時通知は後続で接続済み。現行は下の「申請の通知と承認待ちボックス」）本人宛ての確認メールは積まない。許可設定の変更は誰にも通知しない（監査ログには残る）。
- 観覧のみの取り消しを含める（`RemoveSpectator`）。演奏→観覧の切替は無い。要求に `spectator`（真偽）を足し、枠と観覧を同じ要求で取り消せる（UIは1行ずつ送る）。

## 未確認・未接続

- **未接続**：本人宛ての確認メール、許可設定の変更の通知、`MaxPicks == 0` のフェーズでの新規登録（従来どおり受け付けない）、本人による演奏から観覧への切替、イベント作成時に許可設定を選ぶ入力（作成後に登録欄で切り替える）。
- **未実施**：実DB（実volume）への migration の適用、CI、実機（スマートフォン・タッチ・スクリーンリーダー）、実メール、公開環境、人の受入確認。ローカルで確認したのは、サーバーの合成検査（`tests/Sem.EventEntry.Checks`・`tests/Sem.Storage.Checks`）と、実製品ホスト・合成DB・仮想認証器のブラウザー検査（`scripts/event-self-release-browser.cjs` と関連の集中検査）。
- **決定（2027-01-02 ユーザー回答）**：受付済み（チェックイン済み）の参加者が取り消しても、受付の記録は変えない（`ApplyAsync` は受付を見ない。管理者の解除・代理の解除も同じ）。同じイベントへ登録し直すと、最初から「チェックイン済み」と表示され、手動受付も押せない。未受付に戻すには、管理者が「受付を取消」する（取消しても読取・完了の履歴は残り、再受付は別の記録になる）。解除に連動して受付を自動で取り消す実装は、しないと決めた。ロールバックとタイムテーブルの取込は、受付の記録が1件でもあるイベントでは元から使えない。

## 検査

- `tests/Sem.EventEntry.Checks/SelfReleaseChecks.cs`（`dotnet run --project tests/Sem.EventEntry.Checks -c Release`）：**許可設定**（既定は許可しない・許可しないイベントでは枠／観覧とも409 `selfReleaseDisabled` で何も書かず、フェーズ照合より先・不明／Hiddenは設定に関係なく同じ404・担当管理者自身も従う）、**許可設定API**（401・限定Cookie 403・参加者／非担当／Hidden／不明は同じ404で入力検査より先・本文の検査・クエリ・Origin・415・413・担当管理者と全体管理者が変更できる・監査の変更前→後・`RowVersion` を変えない・同じ値は changed:false で何も書かない・監査の失敗で巻き戻す・8並列で changed は1件・詳細の `selfReleaseAllowed`・監査ログの表示名・ユーザー別流量）、許可を外した後の成功済みの再送、と従来の検査（認証・権限・入力検査・本人の枠の取り消し・冪等・他人／存在しない枠の全件拒否・観覧・フェーズ・再登録・無効化された本人・途中失敗の巻き戻し・422・本文上限・同時実行・流量）。
- `tests/Sem.Storage.Checks`：直前migration（`AddProxyAnswersNotificationKind`）の隔離合成DBを更新し、`SessionEvents` に列が加わる以外（他の列・行・版・索引・CHECK・FK・他の表）が変わらず、既存のイベントが 0（許可しない）になり、新規作成（生SQL・EF）も 0 になることを確認する。
- `scripts/event-self-release-browser.cjs`（`SEM_FOCUSED_SELF_RELEASE=1 node scripts/product-authentication-browser.cjs`。CIは `main-integration.yml` の `acceptance-browser-focused` の専用step）：既定（許可しない）では「取り消す」を出さずmockの案内・APIも409・参加者は設定を変えられない、管理者の設定欄（キャンセル・Escape・429・結果不明の再送〔500・通信失敗・値違い／形式違いの200〕・送信中の二重クリック・DB・監査・詳細の再取得・404は再送不可）、許可後の自分の登録欄・確認モーダル・送信・DB・各エラー・結果不明の再送・実サーバーの `assignmentChanged`・受付期間外・観覧のみ、画面を開いた後に許可が外れたときの実サーバーの `selfReleaseDisabled`、管理者が「許可しない」へ戻す操作、端末ストレージ・メール表示なし。
- 既存の検査への影響：登録欄に `#self-release-setting`（管理者だけ）を足し、`#entry-scope` の文言を設定で切り替えるため、関連の集中ブラウザー検査をローカルで逐次実行して前提が壊れていないことを確認した（結果はPR本文）。


## 申請の通知と承認待ちボックス（2026-12-29 実機検証V28の指摘）

- 申請の通知（受信箱・Push）の宛先は、そのイベントの担当管理者**と全体管理者**（申請者を除く）。担当管理者がいても全体管理者へ届ける。
- 「承認待ちボックス」へ申請（`selfRelease`）を並べ、件数にも入れる。全体管理者は全イベント分、担当管理者は担当イベント分だけが見え、そこから承認・却下できる（イベントの画面からも判断できる）。
