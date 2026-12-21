# 曲の開始通知：「全曲一括」と「曲単位」（T66 設計）

状態：**設計。実装は PR-1（保存と配信。migration `AddPartStartScope`）まで済み、画面は PR-2**。根拠：[NOTIFICATION-EVENT-TAB-DESIGN.ja.md](NOTIFICATION-EVENT-TAB-DESIGN.ja.md) 4.3・付録A（Q40=B と補足）、[NOTIFICATION-CHANNELS-DESIGN.ja.md](NOTIFICATION-CHANNELS-DESIGN.ja.md)。実施：コードとdocsの読み取りだけ。実機・実配信は未確認。

## 1. 現状【事実】

- 開始通知の起点は曲ごとの指定 `PartStartPreference`（EventId・UserId・PartId、`Enabled`・`Version`・`ArmedAt`）。入口は通知管理の「イベント別の開始通知」（`POST /api/ui/events/{id}/notifications/starts/{rowId}`）。ON にした後の実開始だけを送る（遡及しない）。
- Push は曲ごとの指定だけで決まる。メールは曲ごとの指定があり、かつ `MailPartStart` が ON の人だけ（Q40=B：イベント別の `PushPartStart` は Push の条件に加えない）。
- イベントの「あなたへの通知」タブ（T65）の「曲開始」行は、いまは「曲ごとの指定がある曲が対象」と注記するだけ。

## 2. 利用者の要望（Q40=B の補足）

曲の開始通知は**「全曲一括」か「曲単位」の2択**にする。**全曲一括を選んだら、曲単位の指定は選べない**ようにする。

## 3. 案（推奨：A）

### 3.1 保存

`EventNotificationSettings` に列 `PartStartScope`（`PerSong`＝曲単位、`All`＝全曲一括。既定 `PerSong`）を足す（新migration。適用済みmigrationは変えない）。イベント×利用者の1つの値で、版（`Version`）は既存の行の版を共有する。従来のイベント（行なし）は今のまま曲単位だけで、2択は出さない。

- `All`：その人が担当する曲（現在のタイムテーブルで本人が演奏者の曲）すべての開始を通知する。曲ごとの `PartStartPreference` は見ない（残すが無効扱い）。切り替え時に遡及しない（切り替え時刻より後の開始だけ）。
- `PerSong`：今のとおり、曲ごとの指定がある曲だけ。
- 方法（Push／メール）は従来どおり `PushPartStart`／`MailPartStart` が決める。Q40=B を保つため、`PushPartStart` が OFF でも曲単位の指定があれば Push は送る。一方 `All` のときは `PushPartStart`／`MailPartStart` が ON の方法で送る（「全曲」を選んでも方法がすべて OFF なら何も届かない旨を画面に出す）。

### 3.2 画面

- 置き場所は2か所の**同じ値**を見せる：①「あなたへの通知」タブの「曲開始」行に、「曲単位」「全曲一括」のラジオを足す（変更もここ）。②タイムテーブルの本人の曲の行に「開始通知」列を足し、`PerSong` のときだけ曲ごとのスイッチを出す。`All` のときは列を無効にし「全曲一括にしているため曲ごとには選べません（あなたへの通知で変更）」と出す。
- 通知管理の「イベント別の開始通知」は、新方式のイベントではタブへの案内だけにする（従来のイベントは今のまま）。

### 3.3 配信

`StartNotificationScheduler` の対象人数の展開で、利用者ごとに `PartStartScope` を見る。`All` なら本人担当の全曲、`PerSong` なら `Enabled` な指定のある曲。送信直前の再確認でも同じ判定を使う（予約が変わったら `Cancelled`）。Q39=A（行なしの人は現在の既定に従う）の共通関数に、この判定も入れる。

## 4. 代案

- B：2択を曲ごとの画面側だけに置く（タブには置かない）。変更箇所は少ないが、イベント単位の設定がタブとタイムテーブルに分かれて分かりにくい。
- C：`PartStartScope` を持たず、`PushPartStart`／`MailPartStart` の ON を「全曲」と解釈する。Q40=B（イベント別の設定は Push の条件に加えない）と矛盾するため採らない。

## 5. 実装の分け方（1機能1PR）

1. 保存と配信（列・migration・`NotificationSettingsService`・scheduler・API。検査は .NET）。
2. 画面（タブのラジオ、タイムテーブルの列、通知管理の案内。ブラウザー検査）。

## 6. 確認したい点（回答待ちでも推奨Aで進める）

- Q: 全曲一括のとき、通知の対象は「本人が演奏者として割り当てられた曲」でよいか（見学登録だけの曲は含めない）。
- Q: `All` の切り替え時、すでに始まった曲・直近の曲はどう扱うか（推奨：切り替え時刻より後の開始だけ）。
