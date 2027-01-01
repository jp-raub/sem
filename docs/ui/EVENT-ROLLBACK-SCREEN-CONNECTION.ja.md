# イベント単位ロールバックの画面の接続（T57 PR④）

設計の正本：[バックアップ・ロールバック設計 12・13章](../runtime/EVENT-BACKUP-ROLLBACK-DESIGN.ja.md)、[ロールバック実行の追補](../runtime/EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md)（3・4・8章）。APIは PR①〜⑤で実装済み。サーバー側は変更していない。

## 置き場所

- イベント詳細の運営タブ「バックアップ」（[BACKUP-SCREEN-CONNECTION](BACKUP-SCREEN-CONNECTION.ja.md)）の末尾に、区画「このイベントのスナップショット」（`#snapshot-section`）を足す。`ProductUI/event-view.js` だけを変え、固定mock（`wwwroot`）は変えない。既存のタブ・既存区画のDOM・固定語は変えない。
- 表示は `canManage`（担当管理者・全体管理者）だけ。タブ自体の出し方（全体バックアップの状態が `idle`／`running`）は既存のまま。一般の利用者・権限を失った人には区画もAPI呼出しも無い。

## 接続するAPI

| 操作 | API | 画面の扱い |
|---|---|---|
| 一覧 | `GET /api/ui/events/{id}/snapshots` | タブを開いたとき（約60秒を過ぎて開き直したとき）・再読み込みだけ。`disabled` は「未構成」と出し操作を出さない。失敗は「なし」に見せず再読み込みを出す |
| 手動取得 | `POST …/snapshots` | 理由（必須・200字）→ `{operationId, reason}`。同じ内容の再送は同じ operationId |
| 影響の確認 | `POST …/rollback-previews` | 影響ユーザー（表示名・変更・今→戻した後。メールは出ない）。`reception-exists`・`incompatible` は一覧も実行も出さない |
| 再認証 | `POST …/rollback-reauth-options` → `navigator.credentials.get`（UV必須はサーバー） | 実行の直前に毎回行う |
| 実行 | `POST …/rollbacks` | 6項目・全員分の `checks`・`credential`。結果の `notification.state`（queued／not-required／not-connected）を正直に表示 |
| 通知の積み直し | `POST …/rollbacks`（同じ本文） | 結果が `not-connected`（実行は成功・知らせを積めなかった）のときだけ「通知を積み直す」を出す。同じ `operationId`・同じ本文を再認証なしで再送すると、サーバーが保存済みの影響者一覧から知らせだけを積み直す（実行は二重にならない）。本文（credential込み）は画面のメモリにだけ置き、端末の保存先・URL・consoleへは置かない。まだ積めなければ `not-connected` のまま積んだように見せない |

## 「実行が無効」の扱い

**有効にする手段（QRQ18＝A。2026-12-31）**：既定は無効のまま。運用者が環境変数で有効にする。`SEM_EVENT_ROLLBACK=1` は全イベントで有効、`SEM_EVENT_ROLLBACK_EVENTS=<イベントID>,<イベントID>`（英数字・`-`・`_`、64文字以下、20件まで）は指定したイベントだけ有効（IDを指定すると `SEM_EVENT_ROLLBACK=1` を併せて付けても、そのイベント以外は無効）。無効のイベントは、これまでと同じ不明イベントの404を返す（実行の有無は出さない）。NASでの切替は `scripts/ops/event-rollback-switch.sh`（確認／`--enable --event <ID>`／`--disable`。`SEM_SHEET_IMPORT` の切替と同じ作りで、更新役の停止・退避・作り直し・失敗時の復旧を行う。検査は `scripts/ops/event_rollback_switch_checks.py`）。公開版では、検証用イベントのIDだけを指定して確認を終えてから、全イベントでの有効化を判断する（手順：`/mnt/project-files/rollback/rollback-verification-plan-2026-12-31.md`）。

実行系（再認証のoptionsと実行）は `EventRollbackExecuteEnabled`（既定 false）の間、権限があっても不明イベントと同じ404を返す。画面はこの404を、失敗や成功ではなく「ロールバックは現在無効（または権限なし）。何も実行していません」と表示し、実行ボタンを無効にする。事前に有効かどうかを知る専用の応答は無いため、**検知は実行ボタンを押した時点**（再認証のoptionsが404）。区画の注記で「実行が有効なときだけ行える」ことを先に示す。

## 守っていること

- 全員を1人ずつチェックするまで実行は押せない（「全員チェック」のボタンは無い。サーバー側でも強制）。理由が空でも押せない。確認（人数・知らせる旨）を挟んでからAPIを呼ぶ。
- 二重クリックはAPI1回。結果が不明（通信失敗・形式違いの200）のときは「実行されたか確認できない」と出し、再送は同じ operationId（再認証はやり直す）。`changed` は再確認へ誘導しチェックを外す。
- 失敗コードは固定語だけ（理由・パス・内部情報を出さない）。DOMは `textContent` だけで組み立てる。操作番号・理由・credential は端末ストレージ・URL・consoleへ置かない。

## 検査と未確認

- 検査：`scripts/event-rollback-browser.cjs`（集中検査 `SEM_FOCUSED_EVENT_ROLLBACK=1`。実製品ホスト・合成DB・仮想認証器。API応答は注入）。
- 未確認：実ロールバックの置き換え・通知の積み方は .NET 検査の範囲。実メール・実Push・実volume・実機・公開環境・人の受入は確認していない。
