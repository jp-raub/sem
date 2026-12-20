# 「あなたへの通知」タブのAPI接続（T65 PR-3。画面は PR-4）

設計：[NOTIFICATION-EVENT-TAB-DESIGN.ja.md](../runtime/NOTIFICATION-EVENT-TAB-DESIGN.ja.md) 3.1。実認証モードだけ（demo には無い）。通常セッションの本人だけ。キーは常にセッションの利用者で、他人を指定する入力は無い。

| 操作 | 経路 | 本文 | 応答 |
|---|---|---|---|
| 読取 | `GET /api/ui/events/{id}/notification-settings` | なし（クエリ・本文は400） | 下記。**何も書かない** |
| 保存 | `POST …/notification-settings` | `expectedVersion`＋6つの bool のちょうど7項目 | 保存後の値（読取と同じ形） |
| デフォルトに戻す | `POST …/notification-settings/reset` | `expectedVersion` だけ | 戻した後の値（読取と同じ形） |

## 読取の応答（鍵は固定集合）

- 従来のイベント（そのイベントの行が1つもない）：`{"mode":"legacy"}` だけ。
- 新方式：`mode="event"`、`source`（`event`＝本人の行あり／`default`＝行なしで本人の現在の既定を表示）、6つの bool、`version`（行なしは0）、`copiedFromDefaultAt`・`changedAt`（ISO 8601／null）、`defaults`（本人の現在の既定＋`version`）、`rules`（管理者のルールの ON／OFF。`opening`・`preparation`）。

## 規則

- 新方式のイベント＝行が1つ以上ある（作成時のコピー。PR-2）。従来のイベントへの書込みは 409 `code=legacy`、行は作らない。
- 保存：行なしは期待版0のときだけ INSERT（版1・`copiedFromDefaultAt` なし）。行ありは版つき UPDATE（版+1・`copiedFromDefaultAt` は変えない）。版の不一致は 409 `code=version`（現在値は返さない）。
- 「戻す」：現在の既定で上書き（版+1・`copiedFromDefaultAt`＝`changedAt`＝現在）。行なしは期待版0のときだけ行を作る。
- 見えない・存在しない・長すぎる（101文字以上）のイベントIDは区別せず 404。応答は入力の反響ではなく保存後の値。監査行は作らない。
- 流量：利用者別の上限 `NotificationEventSettingsUserPermitLimit`（既定30回／窓。読取・保存・戻すで共通）。超えると 429。
- 結果不明は、画面側で自動再送せず、読み直して版が期待版+1かつ値が一致すれば成功とみなす（PR-4）。

## 遅延コピーの廃止

T64-1 の `GetEventSettingAsync`（読むと行を作る）は廃止した。読取は書かない。行は「戻す（期待版0）」か保存で初めて作る。配信の判定（行がなければ Push は除かない・メールは送らない）はこの PR では変えない。

## 検査（実施：ローカルのみ）

`Sem.EventAdmin.Checks/NotificationSettingsChecks`：認可（401・見えない404）、読取が書かない、作成時コピーの行と行なしの人、保存・戻す・版の競合、本文の過不足、従来イベント（legacy）、管理者ルール、流量、巻き戻し。
