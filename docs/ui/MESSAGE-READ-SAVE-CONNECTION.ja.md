# 本人宛メッセージの既読保存（WP08-B）

要件F11。固定mock171資産は変更せず、[本人メッセージ参照](MESSAGE-READ-CONNECTION.ja.md)の本文dialogを、本人の既読を保存する製品APIへ接続する。mockの `localStorage` による既読・模擬反映は製品へ流用しない。

## 範囲

- **含む**：本人宛の1件の既読保存（未読→既読）、保存後の未読数・一覧の既読表示の更新、失敗の区別表示。
- **含まない**：未読へ戻す操作、一括・全件既読、送信、Push・通知許可要求（いずれも未接続のまま。APIも作らない）。
- 新しいmigration・モデル変更は無い。既存の `Message.ReadAt`（`long?`）だけを使う。`src/Sem.Storage`・`Sem.Authentication`・`Sem.Hosting`・`Program.cs`・`wwwroot/` は変更しない。

## API（実認証モードだけ。demoには存在しない）

実装は `Runtime/MessageReadEditService.cs`・`MessageReadEditEndpoints.cs`。`MapSemMessages()` が `MapSemMessageReadEdit()` を、`AddSemProfileEdit()` が `AddSemMessageReadEdit()` を呼ぶ（製品 `Program.cs` は変更しない）。

`POST /api/ui/messages/{id}/read`

- 通常セッション（Application）の本人だけ。限定Cookieは403、未認証・失効・SecurityStamp不一致・無効化は401。境界は共通の `JsonPostBoundary`（POST限定・`application/json`・本文1KiB・Origin完全一致・`X-CSRF-TOKEN`＋Antiforgery）。クエリ文字列は400。全応答 `Cache-Control: no-store`。
- 本文は空のJSONオブジェクト `{}` だけ（空の本文、`userId`・`readAt`・`read:false` 等の項目は400）。対象はパスのIDだけで、現在本人宛の1件。
- 別人宛のID・存在しないID・長さ不正のIDは**同じ404**（応答も同一。既存の `GET /api/ui/messages/{id}` と同じ扱い）。
- 流量制限：IP別（120/分）とユーザー別（60/分）。超過は429。調整値は暫定。

保存は BEGIN IMMEDIATE の1トランザクション：通常セッション再確認 → `UPDATE Messages SET ReadAt=@now WHERE Id=@id AND UserId=@本人 AND ReadAt IS NULL` → 1行なら新規に既読化 → 0行なら本人宛の存在確認（本人宛で既読済み＝冪等に成功、他人宛・不存在＝404）→ 本人の全件未読数を数える。失敗は全体を巻き戻し500（例外本文・SQL・件名を返さず記録しない）。

| 結果 | 内容 |
|---|---|
| 200 | `{ "read": true, "unread": <本人の全件未読数> }` だけ。件名・本文・ID・他人の情報を含めない |
| 401／403／404／400／413／415／429／500 | 上記。入力値・例外本文は返さない |

`Audits` へは書かない（個人の閲覧状態で、認証・個人情報の操作ではないため）。ログにも出さない。

### 仮判断（変更するなら新PRで）

- **時刻単位**：`ReadAt` は `Created` と同じUnix秒（`TimeProvider`の現在時刻）。
- **冪等**：既読済みへの再送は200で、`ReadAt`（最初の既読時刻）を上書きしない。同時要求でも条件付きUPDATEで1件だけが書き、他は冪等に200。
- **本文なしPOST**：共通境界がJSON本文を要求するため、クライアントは `{}` を送る。
- **未読へ戻す操作・一括既読は作らない**。PUT／DELETE／別パスは404または405。
- 保存の事実（誰がいつ読んだか）は本人の行にだけ残り、他の利用者・管理者向けの読取には出さない。

## 画面（既存DOMだけ。新しいJS・DOMなし）

`authentication.js` の `openMessage` が本文を取得して表示した**後に**、本文DTOの `isRead` が偽のときだけ既読を保存する（開く＝利用者の明示的な操作。mockの「開くと既読」と同じ導線）。

- 本文の取得に失敗・拒否（401含む）・画面移動／失効で破棄された場合は送らない。既に既読なら送らない（サーバー側も冪等）。
- 成功時：応答の `unread` を常設通知入口の未読数へ、その行の表示を「既読」へ反映する。クライアントでの減算はしない。再読込後は保存済みの値を再取得する。
- 失敗（通信失敗・429・5xx・不正な応答）：本文は読めるまま、本文dialogに「既読を保存できませんでした」と案内し、未読表示・未読数を変えない。保存できていないのに「既読」と断定しない。
- 401：本人の件名・未読数・本文を消して再ログインへ。
- 画面移動・失効後に遅れて届いた結果は、既存の世代管理で古い画面へ適用しない。
- `localStorage`／`sessionStorage` は使わない。URL・要求・consoleに件名・本文を出さない。

## 検証

- `tests/Sem.MessageRead.Checks`（合成データ・一時SQLite・loopback HTTPS・偽の時計）：未認証401・限定Cookie403・失効／stamp変更／無効化の拒否、他人宛・不存在・不正IDの同一404と他人のReadAt不変、正常系（既存の未読数・一覧・本文DTOへ反映、変わる行は対象の1件だけ）、再送の冪等と時刻保持、同時要求（複数ラウンド）、未読へ戻す入口が無いこと、CSRF・Origin・クエリ・本文・Content-Type・流量制限、応答とログに件名・本文が無いこと、途中失敗のロールバック、Messages以外の全表とAuditsの不変。CIは `integration-checks` の既存の `dotnet run` 行群へ1行追加。
- ブラウザー検査は専用stepを増やさず既存の `scripts/message-browser.cjs`（`SEM_FOCUSED_MESSAGES=1`／全接続回帰）へ統合。本文表示後の既読化・再読込後の保持・別ユーザー不変・既読済みで未送信・保存失敗（503／429／不正応答）時の案内と未読維持・本文取得失敗で未送信・401・遅延結果の破棄・Web Storage不使用・本文等の非露出を検査する。
- 静的検査は `scripts/authentication-source-checks.py`（明示認証モードだけで登録、`UserId` を条件に含む、`Audits`・ログへ書かない、一括既読なし）。

実認証の公開有効化・実機・人の受入ではない。
