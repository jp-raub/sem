# 管理ルールの接続

イベントごとの管理ルール（**開催通知**・**準備通知**）のON/OFFを保存するAPI。**WP25 PR⑥はサーバーのみ**（UI・`wwwroot`・`Program.cs`・migrationは変更しない。UIは次のPR⑦）。保存先は休眠テーブル `EventPushRules`（キー＝`EventId`＋`Kind`）。**このPRでは送信（予約・配信）を作らない**。ルールの状態を保存するだけ。

mockの通知事項の定義（送信時刻の算出は送信側の後続PRで実装する）：

| ルール | `kind`（経路） | 保存側の `Kind` | 送る時刻 |
|---|---|---|---|
| 開催通知 | `opening` | `OpeningReminder` | 開場（なければ開始）の120分前 |
| 準備通知 | `preparation` | `SongPreparation` | 直前パートの実開始時（直前パートがなければ準備開始の10分前） |

## 保存API

`POST /api/ui/events/{id}/notifications/rules/{kind}`（実認証モードだけ。demoには存在しない）

- 本文は `{"enabled": true|false, "expectedVersion": 0以上の整数}` だけ（過不足・型違い・重複・負数・小数は400）。上限1KiB。クエリ文字列は400。
- 応答は `{enabled, version}` だけ（`no-store`）。行がなくOFFのままなら `version` は 0。
- 権限：**全体管理者または担当管理者**（毎回DBで確認し、書込みのTx内でも再確認）。権限なし・不明イベント・未知の `kind`・長すぎるIDは区別せず**同じ本文の404**。未認証401・用途限定セッション403。
- 順序：クエリ → 境界（Origin・CSRF・本文）→ セッション → ユーザー別の流量 → 権限 → 入力 → 保存。
- 流量：ユーザー別 30回/分（暫定。`EventAdminOptions.PushRuleSaveUserPermitLimit`）＋IP別（既存 `sem-event-admin`）。
- 失敗応答は固定文だけ。入力値・例外本文・SQLは返さずログにも出さない（このAPIはログを書かない）。

## 保存の規則（BEGIN IMMEDIATE の1Tx）

| 現在の行 | 期待版 | 要求 | 結果 |
|---|---|---|---|
| なし（OFF） | 0 | OFF | 何も書かない（版0） |
| なし | 0 | ON | 版1で挿入。`ArmedAt`＝現在、`ArmedProgressVersion`＝進行の `RowVersion`（進行の行が無ければ0。DBのCHECKでONはnull不可） |
| なし | 0以外 | 任意 | 409（`code: "version"`） |
| あり | ＝現在版 | 現在値と同じ | 何も書かない（200・版そのまま。Armedを更新しない） |
| あり | ＝現在版 | 値違い | `WHERE Version = 読んだ版` の条件付きUPDATE（版+1・`ChangedAt`更新）。ONで Armed を設定、OFFで Armed 2列をnull。行数が1でなければ失敗（0は409） |
| あり | ≠現在版 | — | 直前の**同一操作の再送**（現在版＝期待版+1・同じON/OFF・同じ操作者の監査あり）なら200（二重に更新しない）。それ以外は409 |

- **有効化前の予定を遡及送信しない**：ONにした時刻とその時点の進行版を `Armed*` に記録する。OFFにすると null に戻し、再ONで改めて設定する。
- Push購読の有無は条件にしない。1つの操作が書く表は `EventPushRules`（0〜1行）と `Audits`（1行）だけ。

## 冪等性（migrationなし）

`Audits.Id = "evr:" + H(操作者|イベント|kind|新しい版|ON/OFF)`（SHA-256の先頭32桁）。同じ遷移は二重に作らない。監査の `Action` は `EventPushRuleEnabled`／`EventPushRuleDisabled`、`EntityId` はイベントIDだけ（kind・版・入力は書かない）。イベント監査ログ（`EventAuditReader`）には「管理ルールの通知を有効化／無効化」と出る。

## 読取（新規GETを増やさない）

判断：画面表示ごとの読取を増やさないため、新しいGETは追加せず、既存の `GET /api/ui/events/{id}/notifications` の `selected.rules[]` に **`version`**（行なしは0）を加えた。各要素は `kind`（`OpeningReminder`／`SongPreparation`）・`configured`（行の有無）・`enabled`・`version`。`ArmedAt` は返さない（`enabled` が真なら Armed 済みであり、時刻は送信側の内部状態）。画面（PR⑦）は `version` を `expectedVersion` として送る。この項目の追加は既存の項目を変えない。

## 検査

- `tests/Sem.EventAdmin.Checks/EventPushRuleChecks.cs`：権限・404の同一性・401／403・初回ON／OFF・版競合409・並列・冪等再送・Armedの設定／解除・Tx失敗の巻き戻し・変わる表の厳密確認・他イベント／他kindへ波及しない・監査に余分な情報が出ない・流量制限。
- 書込みルートの検査（`PresetChecks`）は緩めない（ルートに `part`／`definition` を含めない）。
- 静的検査：`scripts/authentication-source-checks.py` の WP25 PR⑥ ブロック。

## UI接続（WP25 PR⑦）

UIだけの変更（`ProductUI/notification-view.js`・`event-view.js`の文言。新規JS・Runtime・Storage・`Program.cs`・`wwwroot`・migrationは変更しない）。通知管理画面（`#/notifications/manage`）の選択イベントで、管理者（`canManage`）にだけ、開催通知・準備通知それぞれのON/OFFチェックを出す（旧「このイベントの通知事項を編集」の無効ボタンは廃止。担当外・一般には操作も説明も出さない）。

- 保存は `saveRule` の1か所：`POST /api/ui/events/{id}/notifications/rules/{opening|preparation}` ・本文 `{enabled, expectedVersion}`。`expectedVersion` は画面に表示中の `rules[].version`（未設定は0）。新しいGETは作らない。
- 成功応答は `{enabled, version}` だけを受け付け、`enabled` が要求と一致し、`version` が表示中の版と同じか+1のときだけ成功。成功したらその行（チェック・バッジ・版）だけ更新し、画面メモリへ版を保持して次の再取得までの古い版による誤409を避ける。形式不正・値違い・版の飛びは成功扱いにせず元へ戻す。
- 保存中はそのチェックを無効化（連打は1回）。失敗（429・404・409・5xx・通信不能・形式不正）は元へ戻して日本語の文言を出す。409は他の操作と重なった旨（7.5秒の既存再取得で最新の版へ追随してから再操作）。401はログインへ戻す。
- 文言（WP25 UI文言更新で改めた）：ONにした場合は「設定を保存しました。条件を満たす端末へ、配信可能な場合にPush通知を送ります（到達は保証されません）。ONにした時点以降の予定だけが対象で、過去の予定は送りません。端末の登録とサーバーの送信設定がない場合は送られません。」、OFFにした場合は「設定を保存しました。OFFにしたため、以降この通知は送りません。」。開催・準備通知は任意通知の全体送信設定（Activation）に依らない。**保存と配信を区別**し、「届く」「送信済み」とは書かない。
- 配信（予約の照合・時刻送信）はサーバー側のPR⑧で接続した（[予約と配信（PR⑧）](#予約と配信pr⑧)）。この画面の保存自体は何も送らず、ONにした時点以降の予定だけが対象になる。旧文言「配信は順次接続中です」は、WP25 UI文言更新PRで実挙動に合わせて置き換えた（静的検査・ブラウザー検査で旧文言が残らないことも確認する）。
- 検査：`scripts/notification-browser.cjs`（`SEM_FOCUSED_NOTIFICATIONS`。ON/OFF・版・競合409（実サーバー）・巻き戻し・各エラー・形式不正・権限なし時の非表示・GETを増やさない・非GETはルール保存POSTだけ・401）、`scripts/authentication-source-checks.py` のWP25 PR⑦ブロック。

## 予約と配信（PR⑧）

ルールがONのイベントについて、ワーカーの周期（30秒）ごとに予約を照合し、時刻が来たら受信対象の端末へPushを送る（サーバーのみ）。詳細は [Push配信の接続](PUSH-DELIVERY-CONNECTION.ja.md#予約と開催準備通知wp25-pr⑧)。ルールの `ArmedAt`／`ArmedProgressVersion` は、有効化前の予定・実績を起点にしないための基準として使う（遡及送信しない）。ルールをOFFにすると予約と未送信の配信が取消される。

## 次

メールの通知、開始通知（本人のON/OFF）の予約配信、Activation をONにする運用手段は後続。
