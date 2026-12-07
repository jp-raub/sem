# 管理者による解除（WP16 PR③：サーバーAPI）

台帳の完了条件：担当管理者（または全体管理者）が、登録済みの演奏枠の解除と観覧申込みの削除を、理由つきで複数まとめて行え、登録者が画面と違う枠は全件拒否し、冪等・原子的で、理由・名前・メールを応答・監査へ出さない。**PR③はサーバーAPIと合成検査まで**。UI接続はPR④で行った（[UI接続](EVENT-SPECTATOR-RELEASE-CONNECTION.ja.md#ui接続wp16-pr④管理者による登録の解除)。観覧申込み側のAPIも同じ文書）。

## 範囲

- **含む**：`POST /api/ui/events/{id}/releases` 1本（演奏枠の解除・観覧申込みの削除）。詳細の読取DTOの末尾への `managedSpectators`（管理者だけ）。監査ログの表示名2件。
- **含まない（未接続）**：管理者による代理登録／通知（登録者がいる曲の理由付き削除は、解除の書込み部 `EventReleaseService.ApplyAsync` を共有してタイムテーブル保存へ接続した。[タイムテーブル](EVENT-TIMETABLE-CONNECTION.ja.md#登録者がいる曲の理由付き削除)）（登録・解除メールはWP25 PR⑩で追加した。解除した本人へ理由つきで1通積む。[接続書](BUSINESS-MAIL-CONNECTION.ja.md)）／本人の自己解除（作らない）。UIはPR④で接続済み（編集モードの下書き・理由モーダル・保存の連鎖）。
- 既存の保存モデルだけを使う（**新migration・新規一意制約・索引なし**）：`SongParts`・`EventSpectators`・`EventParticipantStates`・`RegistrationOperations`（`Kind` の `Release`・`RemoveSpectator`、`Reason` ≦500字は既存のCHECK）・`Audits`。`Sem.Storage` は変更しない。
- 新規 `Runtime/EventReleaseService.cs`・`EventReleaseEndpoints.cs`。サービスは `EventCreationEndpoints` の登録（`AddScoped<EventReleaseService>`）、エンドポイントは `MapSemEventRelease()`（`MapSemEventOverview` から登録）。**実認証モードだけ**で、demoと製品 `Program.cs` には現れない。

## 権限

全体管理者、または当該イベントの担当管理者（`EventAdmins`）。**毎回DBで確認**し（通常セッション・有効・メール確認済み・SecurityStamp一致・失効なし）、claimを信用しない。非担当・不明なイベントは**区別せず同じ本文・ヘッダーの404**で、入力検査（400）より先に判定する。Hiddenのイベントでも管理者は解除できる。書込みでは同じトランザクション内で再確認する。

## API

共通のPOST境界（`JsonPostBoundary`：POST・CSRF・Origin・Content-Type・本文**32KiB**・厳格JSON）＋IP別 `sem-event-admin` ＋ユーザー別 `ReleaseUserPermitLimit`（30回/分）。クエリ文字列は400。応答は全て no-store。

```json
{"operationId":"<GUID(D)>",
 "batches":[{"reason":"<理由>","slots":{"<SongParts.Id>":"<画面が見ていた登録者のユーザーID>"},"spectators":["<観覧者のユーザーID>"]}]}
```

- `batches` は1〜20件。対象（枠＋観覧者）は全体で1〜100件、各 `batch` に1件以上。枠ID・観覧者IDは要求全体で重複不可（同じ人が複数の枠を持つのは可）。
- `reason` は前後trim後に1〜500コードポイント（改行・タブ可。それ以外の制御文字・孤立サロゲートは不可）。まとまりごとの理由が、そのまとまりの対象の操作記録へ入る。
- **`slots` は配列でなく `{枠ID: 登録者ID}` の対象表**。共通の入力境界の最大深さが4（根・`batches`・`batch`・`slots`）なので、配列の中のオブジェクトにできない（計画の `[{slotId,userId}]` から形だけ変えた）。
- キーは厳密に照合し、余分・重複・欠落・型違いは400。

応答200：

```json
{"operationId":"…","results":[{"kind":"slot","slotId":"…","status":"released"},{"kind":"spectator","userId":"…","status":"removed"}],"released":1,"removed":1}
```

`results` は要求の順（まとまりごとに 枠 → 観覧者）。`status`：枠は `released`（解除した）／`already`（既に空き）、観覧者は `removed`／`already`（既に申込みがない）。**名前・メール・理由は返さない**。変更が1件も無くても200で、何も書かない。

### エラー（固定のcodeだけ。入力値・例外本文・SQLは返さずログにも出さない）

| status | code | 内容 |
|---|---|---|
| 400 | `body` | 構造（余分・欠落・重複・非オブジェクト・壊れたJSON・深すぎる入れ子） |
| 400 | `operationId` | GUID（空GUID不可）でない |
| 400 | `batches` | `batches`・各 `batch` の型・項目の違反 |
| 400 | `count` | `batch` が0件・21件以上／対象が0件の `batch`／対象が全体で101件以上 |
| 400 | `reason` | 空（空白のみ）・501コードポイント以上・不正文字・型違い |
| 400 | `slotId`／`userId` | 空・128字超・不正文字・型違い・重複 |
| 401 | — | 未認証・停止中・メール未確認・SecurityStamp不一致・失効セッション |
| 403 | — | 限定Cookie・Origin不一致 |
| 404 | — | 非担当・不明なイベント（区別しない） |
| 409 | `operationId` | 同じ操作番号で内容が違う |
| 409 | `assignmentChanged` | 対象の枠に不一致がある（`slotIds` に該当の枠ID）。**全件拒否で何も書かない** |
| 413／415 | — | 本文上限超過（32KiB）／`application/json` 以外 |
| 422 | — | 保存済みのイベント・フェーズを判定できない（詳細・登録と同じ基準） |
| 429 | — | ユーザー別の流量制限 |
| 500 | — | 途中失敗（詳細なし。全体を巻き戻す） |

## 判定と書込み（BEGIN IMMEDIATE の1トランザクション）

1. 操作者・イベント・管理権限の再確認。保存済みデータ（`StoredEventValid`・有効フェーズ）の確認。
2. **冪等照合**。3. **対象照合**。4. 枠の**条件付き更新**。5. 観覧の**条件付き削除**。6. 参加状態。7. 操作記録。8. Audits。9. コミット。途中失敗は全体を巻き戻す。

- **対象照合**：存在しない・他イベント・削除済みの曲／定義の枠、または**登録者が `slots` の登録者と違う枠**が1つでもあれば、全件拒否の409 `assignmentChanged`（有効な項目・観覧者も書かない）。既に空いた枠・既にない観覧は、項目別の `already`（書込みなし）。
- **枠の更新**：`UPDATE SongParts SET AssignedUserId=NULL, PhaseId=NULL, RowVersion=RowVersion+1 WHERE Id=@id AND EventId=@e AND AssignedUserId=@expected`。**行数が1でなければ全体を巻き戻して409**。
- **観覧の削除**：`EventSpectators` を `(EventId, UserId)` で条件付きに削除（行数0は `already`）。
- フェーズの制限・人数上限の判定は無い（解除は常にできる）。
- **参加状態**：実際に変更した対象者ごとに `EventParticipantStates.RowVersion` を+1（無ければ作る）。
- **操作記録**（`RegistrationOperations`）：(まとまり, 対象者, 種類)ごとに1行（同じ対象者の複数枠は1行）。実際に変更した対象者だけ。`Kind` は `Release`／`RemoveSpectator`、`SubjectId` は対象者、`Reason` はそのまとまりの理由（trim済み）、`PhaseId` は処理時点の有効フェーズ。`RequestHash` は全行同値。`ResultJson` は行0に全項目の結果、他の行は `[]`。
- **Audits**：枠ごとに `SongPartReleased`（`EntityId`＝曲ID）、観覧者ごとに `SpectatorRemoved`（`EntityId`＝イベントID）。**`Detail`（N04）には対象の区別と管理者が入力した理由だけを書く**（「枠の解除：理由＝○○」「観覧申込みの削除：理由＝○○」。理由は制御文字を除き100字まで。要件F06「対象と理由を明示し監査する」）。**対象者の表示名・メール・内部ID・パート名は書かない**。変更なし（already）・冪等再送では監査行もDetailも増えない。タイムテーブル保存・設問保存・管理者による登録解除／観覧申込み削除はDetail記録済み。未記録の操作（インポート・コメント削除・プリセット・プロフィール設問・イベント作成等）は後続（N04全体は未完成）。監査ログの表示名は「演奏登録の解除」「観覧申込みの削除」。
- **冪等性**（migrationなし）：`RegistrationOperations.Id = "rel:" + H(操作者|イベント|operationId) + "/" + n`。同じ（操作者, イベント, operationId）の記録があれば、`RequestHash`（順序つきの要求の正規形）が一致するときだけ保存済みの結果を返し（**解除後に別の人が登録していても再解除しない**）、違えば409 `operationId`。変更が1件も無い要求は記録しない。操作番号は操作者ごとに独立。

## 詳細の読取DTO

`EventDetailView` の末尾（`ownAnswers` の次）へ `managedSpectators`。**全体管理者・当該イベントの担当管理者だけ** `[{userId, registeredAt}]`（申込み順・同時刻はID順。名前・メールなし。名前は名簿の同じIDから引く）、それ以外は `null`。

## 検査（合成データ・一時SQLite・loopback HTTPS）

`tests/Sem.EventEntry.Checks/ReleaseChecks.cs`（認証・404統一・境界・各400・冪等・全件拒否・already・フェーズ非依存・Hidden・422・強制失敗の全体巻戻し・理由の境界・監査／操作記録／応答／ログに理由・名前・メールなし・`managedSpectators`・流量）と `ReleaseConcurrencyChecks.cs`（解除と登録の同時実行・2管理者の同じ枠の同時解除・同じ操作番号の同時送信・誤った登録者の主張）。静的検査は `scripts/authentication-source-checks.py`。

## 暫定値・判断

理由上限500・batch20・対象100・流量30回/分・本文32KiB（`slots` を対象表にした理由は上記）。理由500字×20件の全角最大は32KiBを超えるが、通常の運用（短い理由・少数の対象）では収まる。
