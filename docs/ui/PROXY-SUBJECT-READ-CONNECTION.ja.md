# 代理登録の対象者の検索・現状読取（設計書6.3 PR②：サーバーAPI・読み取りのみ）

[代理登録・代理の回答更新の設計書](PROXY-REGISTRATION-DESIGN.ja.md) 6.1・6.3のPR②。**サーバーAPI・合成検査・docsだけ**で、画面（UI）・`wwwroot`・migration・代理の書込み・通知は含まない。設計書と食い違う点は無い（件数は設計書6.1どおり最大10件で、ページングは設けない）。

## 範囲

- **含む**：対象者の検索 `POST /api/ui/events/{id}/proxy/subjects/search`、対象者の現状読取 `POST /api/ui/events/{id}/proxy/subject`、閲覧の監査（`ProxySubjectViewed`）と監査ログの表示名。
- **含まない（後続PR）**：代理登録（PR③）、代理の回答更新・`answerChanged`・回答更新メール（PR④）、本人への表示（PR⑤）、UI（PR⑥〜⑧）。本PRのAPIは何からも呼ばれない（画面は未接続）。
- 既存の保存モデルだけを使う（**新migrationなし**）。新規 `Runtime/ProxySubjectService.cs`・`ProxySubjectEndpoints.cs`。サービスは `AddSemEventAdmin()` で登録し、エンドポイントは `MapSemEventOverview()` 配下（実認証モードだけ。**demoには存在しない**）。

## 共通の規則

POSTのみ（GETは通らない）・クエリ文字列は400・`Cache-Control: no-store`・`JsonPostBoundary`（CSRF・Origin・Content-Type・本文32KiB・厳格JSON）・IP別の流量（`EventCreationEndpoints.Policy`）・ユーザー別の流量（`EventAdminOptions.ProxySearchUserPermitLimit`・`ProxySubjectUserPermitLimit`。既定各30/分。検索と現状読取は別の枠）。確認順は クエリ → 境界 → 通常セッション → 流量 → **権限（DB）** → 入力 → 読取。

- **権限**：通常セッション（有効・メール確認済み・SecurityStamp・失効を毎回DBで確認。限定Cookieは403、未認証・失効・停止・メール未確認は401）かつ、全体管理者（`IsAdmin`）または当該イベントの担当管理者。**担当外の管理者・一般利用者・不明なイベントは同じ本文・同じヘッダーの404**で、入力が不正でも先に404（権限が入力検査より先）。全体管理者は担当でないイベントでも使える。
- **対象者の条件**：有効（`Enabled`）かつメール確認済み。**操作者本人は対象にできない**（設計書Q8の既定。本人の操作は通常のAPIを使う）。他の管理者を対象にするのは可。
- 入力値・例外本文・SQLは応答にもログにも出さない（固定語のコードだけ）。

## `POST /api/ui/events/{id}/proxy/subjects/search`

本文 `{"query":"…"}`（trim後2〜50字・制御文字／改行・孤立サロゲート不可。余分・欠落・型違いは400）。**書込みなし**（監査も書かない）。候補＝有効・メール確認済み・操作者本人でない利用者で、(a) 表示名の部分一致（`%` `_` はエスケープして文字として扱う）、または (b) 正規化後のメールの**完全一致**。**最大10件**（表示名→Id順。ページングなし）。応答：

```json
{"candidates":[{"userId":"…","displayName":"…","participation":"performer|spectator|none"}]}
```

`participation` は**当該イベント**での状態（削除済みの曲・パート定義の枠と他イベントの登録は数えない）。**メールは選択も返却もしない**。メールの完全一致で見つかったかは応答から分からない（見つかった場合も `userId`・`displayName`・`participation` だけ。未確認・存在しないメールは同じ空の結果）。検索語は監査・ログへ出さない。

| code（400） | 内容 |
|---|---|
| `body` | 構造（余分・欠落・非オブジェクト・壊れたJSON・別名の項目） |
| `query` | 文字列でない・trim後2文字未満／50字超・制御文字・孤立サロゲート |

## `POST /api/ui/events/{id}/proxy/subject`

本文 `{"userId":"…"}`（1〜128字・制御文字不可。**対象者IDはURL・クエリへ入れない**）。応答（固定キー）：

```json
{"userId":"…","displayName":"…","selfState":"performer|spectator|none","phaseId":"…","ownPhaseSongs":1,"maxPicks":3,
 "slots":[{"slotId":"…","songId":"…","partName":"Vocal"}],
 "questions":[{"id":"…","text":"…","type":"YesNo|Text","required":false,"value":"","updatedAt":""}]}
```

- `selfState`・`slots`（対象者本人の枠だけ。枠ID順。削除済みの曲・パート定義の枠は含めない）・`phaseId`・`maxPicks`・`ownPhaseSongs` は、本人向けの詳細の読取（`EventDetailReader`）と同じ基準（実効フェーズ・実効フェーズの枠がある曲数）。
- `questions` は有効な設問（削除済み・使用停止・他イベントを除く）を設問順に。`value` は未回答なら空文字。**`updatedAt` は `EventQuestionAnswers.UpdatedAt` の保存値そのまま**（後続の代理の回答更新が送る `expectedAt` と同じ値。回答の行が無ければ空文字。回答を消した行は値が空文字・`updatedAt` は行の値）。
- 保存済みデータが判定できない（実効フェーズを決められない・設問50件超・値2000字超）ときは422。
- **不明・停止中・メール未確認・操作者本人は区別せず400 `subjectId`**（本文・ヘッダーが同一）。`body`（構造）も400。

### 閲覧の監査

回答を返すため、`BEGIN IMMEDIATE` の1トランザクションで 権限・対象者の再確認 → 読取 → 監査 → コミット。**監査を書けなければ回答を返さない**（巻き戻して500。詳細は返さない）。

- 行：`Action=ProxySubjectViewed`・`ActorId`＝操作者・`EntityId`＝イベントID・`Id="pxv:"+H(操作者|イベント|対象者)+":"+<At 12桁>`・`Detail="代理操作のため回答を閲覧：対象＝<表示名>"`（表示名は制御文字を除き40字まで）。
- **メール・利用者ID・回答の値・IP は書かない**（`Id` は対象者IDのハッシュで、IDそのものを含まない）。
- **同じ操作者・同じイベント・同じ対象者の10分以内の再取得は監査行を増やさない**（`Id` の範囲検索。別の管理者・別の対象者は別に記録）。拒否された要求（権限・入力・流量・対象者不適格）では監査を書かない。
- イベント監査ログ（`GET /api/ui/events/{id}/audit`）には「代理操作での回答閲覧」として表示される（`EventAuditReader.ActionLabels`）。

## 確認できること（ローカル）

`dotnet run --project tests/Sem.EventAdmin.Checks -c Release`（`ProxySubjectChecks.cs`。合成データ・一時SQLite・loopback HTTPS・偽の時計）で、次を実HTTP経路で確認した。

- 認証・権限：全体管理者・担当管理者は可。担当外の管理者・一般・不明イベントは同一の404（入力不正でも）。未認証・失効・SecurityStamp不一致・停止中・メール未確認は401、限定Cookieは403。
- 検索：参加状態の判定、停止中・未確認・本人の除外、他の管理者は対象にできる、ワイルドカードのエスケープ、メール完全一致（応答にメールが出ない・未確認と不存在が同一）、最大10件と並び、入力検査（形式不正・長さ・制御文字・サロゲート・余分な項目・Content-Type・本文上限・クエリ・Origin・CSRF）、**何も書かない**。
- 現状読取：項目と値（`updatedAt` が保存値と一致）、有効な設問だけ、他イベントの枠・回答を含めない、**登録・観覧・回答・コメント・操作記録・通知を変更しない**、対象者不適格・本人の400が同一、閲覧の監査（内容・デデュープ・別管理者・10分経過・書込み失敗で500かつ回答を返さない）。
- 流量制限（検索と現状読取が別の枠。他の利用者へ及ばない。429で監査を増やさない）。
- 応答・監査・ログにメール・回答の値・入力値が出ない。**既存API（回答一覧・担当管理者の候補検索・編集用読取・監査ログ）の挙動不変**。

## 確認できないこと（未実施）

- **CI**、PostgreSQLでの確認（SQLite固有の構文は既存と同じ型を踏襲し、新しい固有構文は足していない）。
- ブラウザー・実機での確認（本PRに画面はない）。実DB・実メール・実認証での確認（合成データのみ）。
- 代理の書込み（登録・回答更新・削除への対象者名の追記）・本人宛の通知・日次ダイジェストへの影響（PR③以降）。
- 設計書の未回答事項（Q4-b・Q4-c・Q7・Q8・Q10・Q11）の利用者承認。本PRはQ8を「400で拒否」の既定で実装している。
- 負荷時の検索性能（表示名の部分一致はインデックスを使わない全走査。利用者数が増えたら見直す）。
