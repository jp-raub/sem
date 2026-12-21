# 通知の既定（イベントの既定）の画面接続（T65 PR-1）

設計：[NOTIFICATION-EVENT-TAB-DESIGN.ja.md](../runtime/NOTIFICATION-EVENT-TAB-DESIGN.ja.md)（PR-1）・[NOTIFICATION-CHANNELS-DESIGN.ja.md](../runtime/NOTIFICATION-CHANNELS-DESIGN.ja.md)。Q57=B（通知設定はマイアカウントへ）に従い、置き場所は通知管理ではなく **マイアカウント（`#/account`）の「イベントの既定」区画**（`#my-defaults-frame`）。

## 接続

- 読取：`GET /api/ui/notification-defaults`（本人だけ）。応答は6つの bool（`pushOpening`・`pushPreparation`・`pushPartStart`・`mailOpening`・`mailPreparation`・`mailPartStart`）と `version` の7項目ちょうど。形が違う応答は表示しない。
- 保存：`POST /api/ui/notification-defaults`（CSRF。`expectedVersion` ＋6つの bool）。
- 表：行＝開催・曲準備・曲開始、列＝Push・メール。既定値は Push＝開催ON・曲準備ON・曲開始OFF、メール＝すべてOFF（サーバーの既定。画面に既定値は持たない）。

## 状態の扱い

| 応答 | 画面 |
|---|---|
| 200 | 保存値と下書きを同じにし「保存しました。これから作るイベントに使われます」 |
| 401 | ログインへ戻す（私的な値を残さない） |
| 404 | 実認証でない環境。区画ごと隠す（デモ・合成認証ホスト） |
| 409 | 下書きを残し「最新を読み込む」を出す（押すと下書きを捨てて再取得） |
| 400／429／その他 | 固定文言。入力値を反響しない |
| 通信失敗・形式違いの200 | 「結果を確認できませんでした」。自動では再送せず、もう一度「既定を保存」で再実行 |

自動再取得では描き直さない（入力中の下書きを消さない）。作成済みのイベントには影響しない。

## 範囲外（後続）

イベントごとの「あなたへの通知」タブ・作成時コピー（PR-2〜4）、曲ごと（T66）、受け取り設定（オプトアウト）・曲ごとの開始通知の通知管理からの移動は後続。

## 検査（実施：ローカルのみ）

`scripts/notification-browser.cjs`（`SEM_FOCUSED_NOTIFICATIONS`）：既定値の表示・変更で保存可・409・結果不明・保存後のサーバー値。実メール・実Push・実機は未確認。
