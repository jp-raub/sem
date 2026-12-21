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

## UI接続（T65 PR-4）

イベント詳細の運用タブに「あなたへの通知」（`data-ops-tab="my-notifications"`）を足した（`ProductUI/event-view.js`）。

- 表示条件：GET が 200 かつ `mode=event` のときだけタブを出す。**旧方式（`mode=legacy`）・404・失敗・形式違いはタブを出さない**。設計書（3.1）は「旧方式は説明を出す」だったが、旧方式のイベントでは変更できないため、説明用のタブも出さない方針に変えた（既存の検査が使う旧方式イベントの画面を変えないためでもある）。取得に失敗したときは、イベントを開き直すまで取り直さない。
- 表：開催・曲準備・曲開始 × Push・メールの6つのチェック。管理者が送らない規則（開催／曲準備）の行には注記を出す。曲開始は「曲ごとの指定がある曲だけが対象」と注記する（Q40=B）。
- 保存：版つきの7項目をPOSTし、応答（完全な状態）で表示を置き換える。変更がなければ保存は押せない。
- デフォルトに戻す：既定どおり（または本人の行がなく既定に従っている）なら押せない。押すと、変わる項目を示す確認を出し、「戻す」で版だけをPOSTする。
- 競合（409 `version`）：入力中の内容は残し、保存せず「開き直す」を出す。押すと最新へ置き換える。409 `legacy` は変更できない旨を出す。
- 結果不明（通信失敗・形式違いの200）：自動で再送しない。読み直し、版が期待値+1で値も一致すれば成功とみなし、そうでなければ「結果を確認できませんでした」を出して入力を残す。
- 行なし（新方式で本人の行がない）：「いまは、あなたの既定に従っています」と出し、表示しただけでは行を作らない。保存で版1の行を作る。
- 端末への保存：運用タブの選択の記憶（`sem-event-tabs-v1`）以外は保存しない。

検査：`scripts/event-notification-tab-browser.cjs`（`SEM_FOCUSED_EVENT_NOTIFICATIONS=1`）。実施：ローカル（52検査、実製品ホスト・合成DB・仮想認証器）。CIは `acceptance-browser-focused`。**未実施：** 実Push・実メール・実機・複数端末・人の受入。

## 曲の開始通知の範囲（T66 PR-1。APIと配信。画面は PR-2）

設計：[NOTIFICATION-PART-START-DESIGN.ja.md](../runtime/NOTIFICATION-PART-START-DESIGN.ja.md)。保存は `EventNotificationSettings.PartStartScope`（`PerSong`／`All`。既定 `PerSong`）と、`All` にした時刻・そのときの進行の版（migration `AddPartStartScope`。[FOUNDATION](../storage/FOUNDATION.ja.md)）。

- **読取**：応答の鍵に `partStartScope`（`PerSong`／`All`）を足した。行なしの人は `PerSong`。
- **保存**：本文は従来の7項目に、任意で `partStartScope` を足せる（8項目）。省略は今の範囲を変えない。語が `PerSong`／`All` 以外・型違い・余分な項目は400。`All` へ切り替えた保存は、切替時刻と進行の版を記録する（その後の実開始だけが対象で、遡及しない）。同じ範囲の再保存は基準を動かさない。`PerSong` へ戻すと基準を消す。
- **デフォルトに戻す**：範囲も `PerSong` へ戻す。
- **曲ごとの指定の保存**（`POST /api/ui/events/{id}/notifications/starts/{rowId}`）：その人が `All` のイベントで ON にしようとすると 409（`code=scopeAll`）。OFF にする操作は通す。曲ごとの指定の行は残るが、`All` の間は配信に使わない。
- **配信**（`StartNotificationScheduler`・送信直前の再確認は共通の `ArmAsync`）：
  - `All` の人は、本人が担当する曲（現在のタイムテーブルの曲に、本人が割り当てられた担当がある）の実開始を、切替より後のものだけ通知する。配信の `RuleVersion` は切替時刻（他の設定を保存しても取り消されない）。
  - 送る方法は本人の開始設定：Push は `PushPartStart` が ON のとき、メールは `MailPartStart` が ON のとき。`PerSong` の人は従来どおり（曲ごとの指定が起点。メールはさらに `MailPartStart`。Push は `PushPartStart` を見ない〔Q40=B〕）。
  - 送信直前に範囲・切替時刻・担当・開始設定を読み直し、変わっていれば送らない（Cancelled）。
- 画面（PR-2）では範囲の切替とタイムテーブルの列を足す。PR-1 の画面は応答の `partStartScope` を検証するだけで、範囲を変えない（保存でも省略する）。

検査（実施：ローカルのみ）：`Sem.Storage.Checks`（migration）、`Sem.EventAdmin.Checks`（API）、`Sem.Notification.Checks/StartScopeChecks`（配信：担当・遡及・Push／メールの開始設定・曲ごとの指定の無視・曲単位へ戻す・再保存）、通知タブの専用ブラウザー検査。未実施：実Push・実メール・実機・人の受入。

## T66 PR-2：曲開始通知の対象（画面）

- 「あなたへの通知」タブに「曲開始通知の対象」（曲ごとに選ぶ／全曲一括）のラジオを追加。全曲一括でPush・メールの曲開始がどちらもオフなら、何も届かない旨を表示する。
- 保存は対象が変わったときだけ `partStartScope` を送る。「デフォルトに戻す」は対象も曲ごとへ戻す。
- 全曲一括の間、通知管理からの曲ごとの開始通知のオンは409（`code=scopeAll`）で、画面は固定文言を出す。
- 未実施：イベントページの曲ごとの「開始通知」列と通知管理の案内化（後続PR）。実Push・実メール・実機は未確認。

## T66 PR-3：通知管理の案内

- 通知管理の「本人の開始通知」に、全曲一括の設定先（イベントページの「あなたへの通知」）への案内リンクを追加。
- 見送り：イベントページのタイムテーブルへの曲ごと「開始通知」列。表示形が固定検証されており、通知読取の追加GET（読取429）と複数の検査への影響が大きいため、必要性を確認してから別PRで行う。
