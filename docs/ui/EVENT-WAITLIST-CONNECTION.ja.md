# 観覧のキャンセル待ち（接続）

要件の正本はNotion。ここは実装の契約と、確認できること／できないことを記す。

## 振る舞い

- 対象は観覧の申込みだけ（演奏登録は対象外）。参加人数（演奏＋観覧のユニーク人数）が上限に達しているとき、イベントの設定が「受け入れる」かつ期限内なら、観覧の申込みはキャンセル待ちになる。受け入れない（既定）、または期限後は従来どおり `409 capacity`／`409 waitlistClosed`。
- 枠が空くと先着順に繰り上げる：管理者の解除、上限の引き上げ（概要の保存）。繰り上げは同じトランザクションで `EventSpectators` へ移し、本人の受信箱へ通知する。共通の入口は `EventWaitlistService.PromoteAsync`。
- 上限を減らせるのは、キャンセル待ちがいなく、参加人数を下回らないときだけ（`400 capacityWaitlist`／`400 capacity`）。
- 期限は設定（`WaitlistDeadline`）か、既定の「開催日の7日前の終日（日本時間 23:59:59.999）」。期限後は新しい申込みも繰り上げも止まる（待ちは残り、本人が取り下げられる）。
- 取り下げは承認なし（確定した登録ではないため）。受け入れ設定は、待ちの人がいる間は止められない（`409 waitlistExists`）。

## API

| 経路 | 内容 |
|---|---|
| `POST /api/ui/events/{id}/spectator` | 応答 `status` は `registered`／`waitlisted`。409 の固定語に `waiting`・`waitlistClosed` を追加 |
| `POST /api/ui/events/{id}/my-waitlist-cancel` | 本文は `{}`。`cancelled`／`already` |
| `POST /api/ui/events/{id}/waitlist-setting` | 管理者。`{enabled, deadline|null}`。応答 `{enabled, deadline, custom, changed}`。画面からは使わない（設定は概要の保存へ移した。V28 で設定欄が見つからなかったため） |
| `POST /api/ui/events/{id}/overview` | 概要の保存に `waitlistEnabled`（真偽）・`waitlistDeadline`（日時または null）を含める。「概要を編集」の参加人数上限の隣で設定し、概要と同じ「変更を保存」で保存する。待ちの人がいる間に受け入れを止めると `400 waitlistExists` |
| `GET /api/ui/events/{id}` | 末尾に `waitlist`（本人の `position`、管理者だけ `count`・`waiters`） |

保存：`SessionEvents.WaitlistEnabled`・`WaitlistDeadline`、表 `EventSpectatorWaits`（migration `AddEventWaitlist`）。監査：`SpectatorWaitRegistered`・`SpectatorWaitCancelled`・`SpectatorPromoted`・`EventWaitlistSettingChanged`。

## 確認したこと／していないこと

- 確認：`tests/Sem.EventEntry.Checks/WaitlistChecks.cs`、`scripts/event-waitlist-browser.cjs`（`SEM_FOCUSED_WAITLIST`）。いずれも合成DB・仮想認証器。
- 繰り上げの通知：受信箱とPushは接続済み（#708。設定は参加の確定・解除と同じ種類で、本人の操作は操作した端末を除く）。メールは未接続。「参加状況の更新を促す通知」は、管理者の画面で提案を出し、既存の「参加者への通知」タブへ案内するだけで、自動では送らない。本人による取り消し（承認制）・アカウント削除からの繰り上げは、それぞれ `PromoteAsync` を呼んで接続済み（#617・#620）。
- 未確認：実機・実volume・公開環境・人の受入。

## 設定の置き場所（V28 の指摘で変更）

- 受け入れの有無と期限は「概要を編集」（参加人数上限の次の行）に置く。登録取り消しの許可と同じ並びで、概要と同じ「変更を保存」で保存する。
- イベント詳細の登録欄（管理者）には、現在の設定の表示・待ちの人の一覧・「更新を促す通知」の提案だけを置く。
