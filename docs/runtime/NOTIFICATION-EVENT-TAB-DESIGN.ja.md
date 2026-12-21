# イベント作成時のコピー・「あなたへの通知」タブ・「デフォルトに戻す」の設計（T65）

T65 の実装前の設計書です。前提の保存モデルは [NOTIFICATION-CHANNELS-DESIGN.ja.md](NOTIFICATION-CHANNELS-DESIGN.ja.md)（T64）、通知の一覧は [NOTIFICATION-INVENTORY.ja.md](NOTIFICATION-INVENTORY.ja.md)（T68・Q20=A）です。

表記：**【事実】** は読んだファイル・台帳の記述そのもの。**【推測】** はコードを読んで導いたが実行では確かめていないこと。**【提案】** はこの設計で決めたいこと。未決事項は 7 章（Q39〜）にまとめます。

---

## 1. 要件と現行実装

### 1.1 要件（出典つき）

| 出典 | 要点 |
|---|---|
| Notion 要件の正本「要件・整合性・テスト観点」F13「通知モデル」 | メールと Push は別々に有効にできる。**メールはオプトイン、Push はオプトアウト**。事柄は「開催／曲準備／曲開始」の3種類。Push の既定は **開催ON・曲準備ON（演奏パートに登録した曲の準備）・曲開始OFF**。既存の通知設定は引き継ぎ、無いものはメールOFF。 |
| 同 F13「通知設定の持ち方」 | 利用者ごとに「イベントの既定」を持つ。**イベント作成時にその既定をコピー**し、イベントページの **「あなたへの通知」タブ**でイベントごとに管理する。**作成済みのイベントは今の挙動のまま（新方式は新規イベントだけ）**。イベント側に **「デフォルトに戻す」** ボタンを置き、押すとサービス側の既定をコピーする。曲パートの通知設定はタイムテーブルの表示を流用する（通知設定の列を検討）。 |
| 同 F11 | 本人の開始通知は、閲覧できる任意の曲・進行・開場について個別に ON／OFF。既定OFF・本人だけ。演奏担当・参加登録を条件にしない。曲準備通知とは別のオプトイン。 |
| 同 U02 | イベント内のタブは権限と開催条件に合わせる。選択は「イベント×本人×ブラウザータブ」単位で覚えて復元する。権限外のパネルを生成しない。 |
| ダッシュボードのタスク表（`datasets/tasks`）T65 | 「Q17=B：これから作るイベントだけ新方式。『デフォルトに戻す』ボタン（利用者の既定をコピー）を付ける。T64の後」 |
| 同 T64 | T64-1・T64-2（#421・#422）はマージ済み。残りが T65（本書）、続いて T66（曲ごと）・T62。 |
| 同 T66 | 「あなたへの通知」の曲パート通知を、タイムテーブル表示の流用（通知設定の列）で設定する。T65の後。 |
| 同 T62 | マイアカウントとプロフィール設定を1画面に統合し、端末の Push 許可の管理もここへ入れる。 |
| 同 T68 | Q20=A：NOTIFICATION-INVENTORY の案どおり（設定できるのは開催・曲準備・曲開始の3種類×メール／Push）。 |
| [EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md](EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md) Q26 | Q26=B：ロールバックの知らせの Push は、任意通知の全体スイッチが OFF でも強制で送る。本書の3種類の通知とは別の経路。 |

台帳（Notion「統合タスク台帳」）について：【事実】台帳のデータソースをタスク名で検索（`T6%`・`%T65%` 等）しても、T62・T64・T65・T66 の行は見つかりませんでした。T 番号の記述はダッシュボードのタスク表と要件 F13（「進捗はダッシュボードと統合タスク台帳（T26〜T31・T50・T55〜T70）で管理する」）にあります。本書は上の表の記述を要件として扱います。

### 1.2 現行実装の事実（main `498ea40` 時点）

**T64-1 でできていること【事実】**

- 表 `UserEventNotificationDefaults`（主キー `UserId`）と `EventNotificationSettings`（主キー `EventId, UserId`）。列は6つの bool（`PushOpening`・`PushPreparation`・`PushPartStart`・`MailOpening`・`MailPreparation`・`MailPartStart`）・`Version`・`ChangedAt`、後者は `CopiedFromDefaultAt`（NULL可）も持つ（`src/Sem.Storage/Models/Core/PartStartPreferences.cs`、`ApplicationDbContext.cs` 333〜350行）。表の DEFAULT は持たない。
- 既定値はコードの1か所だけ：`NotificationDefaults.Value`（Push＝開催ON・準備ON・開始OFF／メール＝すべてOFF。`src/Sem.Web/Runtime/NotificationSettingsService.cs`）。
- API：`GET／POST /api/ui/notification-defaults`（本人の既定。実認証モードだけ。`NotificationDefaultsEndpoints.cs`）。本文はちょうど7項目（`expectedVersion`＋6つの bool）、応答は6つの bool＋`version`、期待版の不一致は 409 `code=version`。
- サービス関数（エンドポイント無し）：`GetEventSettingAsync`（行が無ければその時点の本人の既定をコピーして行を作る＝遅延コピー）、`ResetEventSettingAsync`（デフォルトに戻す。版照合）。見えない／存在しないイベントは区別せず NotFound。監査行は作らない。
- Push の宛先判定（`NotificationScheduler.RecipientsAsync`）：行があり、該当の Push（開催＝`PushOpening`、準備＝`PushPreparation`）が OFF の人を除く。行が無ければ除かない（判定は行を作らない）。
- 検査：`tests/Sem.EventAdmin.Checks/NotificationSettingsChecks.cs`（既定API・遅延コピー・デフォルトに戻す）、`tests/Sem.Notification.Checks/NotificationSettingsDeliveryChecks.cs`（Push 宛先への反映）。

**T64-2 でできていること【事実】**

- 配信表 `EventMailDeliveries`（`EventMailDelivery`）と `NotificationWorker.EventMail.cs`。開催・準備のメール宛先（`NotificationScheduler.MailRecipientsAsync`）は、行があり該当のメールが **ON** の人だけ。**行が無い人には送らない**。
- 開始メール（`StartNotificationScheduler.ExpandMailAsync`）は、曲ごとの `PartStartPreference` が ON（ON後の実開始）**かつ** `MailPartStart` が ON の人だけ。送信直前も `MailPartStart` を再確認する（`VerifyEventMailAsync`）。

**できていないこと【事実】**

- イベント作成時のコピー：`EventCreationService.CreateCoreAsync` は `SessionEvents`・`Phases`・`EventPartDefinitions`・`Audits` だけを追加し、通知設定の行を作らない。
- イベントごとの設定の読み書き API・画面：`GetEventSettingAsync`／`ResetEventSettingAsync` を呼ぶエンドポイントは無い。イベントごとの「保存」関数も無い。
- 既定の編集画面：`src/Sem.Web/ProductUI/` に `notification-defaults` を呼ぶJSは無い（T64 設計の「T62までの間は既存の通知設定画面に最小限の表を足す」は未実施）。利用者は今、既定を画面から変えられない。
- `PushPartStart` はどの配信判定にも使われていない。開始の Push（`StartNotificationScheduler`）は曲ごとの `PartStartPreference` だけで決まり、`NotificationSettingsDeliveryChecks.cs` 95〜108行が「イベント単位の `PushPartStart` が OFF でも曲ごとに ON なら送る」ことを検査している（意図した現状）。
- 既存イベントと新規イベントの区別：保存上の印は無い。現在の区別は「本人の行があるか」だけ。

---

## 2. イベント作成時のコピー

### 2.1 タイミング【提案】

- `EventCreationService.CreateCoreAsync` の**同じトランザクション（BEGIN IMMEDIATE）・同じ `SaveChangesAsync`** で、イベント本体と一緒に `EventNotificationSettings` の行を追加する。途中で失敗すれば全体を巻き戻す（作成は成功・コピーは失敗、という半端な状態を作らない）。
- 対象：作成の時点で `Users.Enabled && EmailConfirmed` の利用者全員。担当管理者・参加者に限らない（作成直後は参加者がいない。Hidden 中は管理者以外に見えないが、行は先に作っておき、見えるかどうかは配信時に `NotificationReader.IsVisible` で判定する＝現行どおり）。
- 値：本人の `UserEventNotificationDefaults` の行、無ければ `NotificationDefaults.Value`。`Version = 1`、`ChangedAt = CopiedFromDefaultAt = 作成時刻`。
- 冪等な再送（同じ操作Idで同じ内容）は既存どおり元のイベントIdを返すだけで、コピーをやり直さない。
- `expected`（`SaveChangesAsync` の期待行数）に利用者数を足す。人数は小規模の前提だが、上限は設けず1文の INSERT …SELECT ではなく EF の追加で足りる【推測：招待制の想定人数では問題にならない】。

### 2.2 新方式のイベントと従来のイベントの見分け方【提案】

Q17=B により、作成済みのイベントは今の挙動のままにする必要があります。ところが現行の `GetEventSettingAsync` は、**作成済みのイベントでも**行が無ければ遅延コピーで行を作ります。このままタブを公開すると、本人がタブを開いただけで既存イベントが新方式（メールが届く等）に変わり得ます。

そこで、次の不変条件で区別します（migration なし）。

- **新方式のイベント＝`EventNotificationSettings` にそのイベントの行が1つ以上あるイベント。**
  - 作成時のコピーは、作成した全体管理者（有効・メール確認済み）を必ず含むので、新しいイベントには必ず1行以上ある【事実：`AuthorizeCoreAsync` が作成者の Enabled・EmailConfirmed・IsAdmin を確認している】。
  - 表は FK `Restrict` で、行を消す経路は無い【事実：`ApplicationDbContext.cs`。ユーザー削除機能も無い（要件 F01）】。イベント単位のロールバックはこの表を戻さない（`EventSnapshotCatalog.cs` 53行「本人の個人設定」）。
- **従来のイベント＝行が1つも無いイベント。** 行を作るすべての経路（保存・デフォルトに戻す・遅延コピー）で、そのイベントが新方式であることを同じトランザクション内で確認し、従来のイベントには**行を作らない**。
- 本番DBには今、この表の行は無いはず【推測：行を作るエンドポイントがまだ無いため。T64-1 の migration も既存DBへ行を作らない（`tests/Sem.Storage.Checks/Program.cs` 549行）】。したがって既存イベントはすべて「従来」に分類される。

明示的な印（新しい表またはイベントの列）を持つ案は 5 章で比較します。

### 2.3 作成後に参加した人・作成後にアカウントができた人

作成時のコピーは「その時点の有効な利用者全員」なので、行が無いのは **作成後に登録を終えた利用者**（招待で後から入った人）だけです。この人の扱いは Q39 で確認します。推奨（Q39=A）は次のとおりです。

- 行が無い間は、**本人の現在の既定**（`UserEventNotificationDefaults`、無ければ `NotificationDefaults.Value`）をそのイベントの設定として扱う（読むだけで行は作らない）。
- 本人がタブで保存する、または「デフォルトに戻す」を押したときに初めて行を作る。

これに合わせて、現行の `GetEventSettingAsync` の「読むと行を作る」動作は**やめる**（GET で書き込まない。行が無ければ「既定に従っている」と返す）。T64 設計の「私の判断：遅延コピー」をこの点だけ変更します。理由：GET を書込みにしないため（CSRF・競合の心配が減る。行の無い人が初めて保存するときの期待版が 0 で一貫する）と、配信側の判定と画面の表示を同じ規則（2.4）にそろえるため。

### 2.4 実効設定の規則（1か所にまとめる）【提案】

| イベント | 本人の行 | 実効の設定 |
|---|---|---|
| 従来（行が1つも無い） | — | **従来の規則**：Push は既存の規則で送る（イベント単位の設定で除かない）、メールは送らない。開始の Push は曲ごとの指定だけで決まる。 |
| 新方式 | あり | その行の6つの値 |
| 新方式 | なし | Q39 の回答による（推奨A：本人の現在の既定） |

この判定を `NotificationSettingsService` 側の1つの関数（例：`EffectiveAsync(eventId, userIds)`）にまとめ、タブの GET、`NotificationScheduler.RecipientsAsync`／`MailRecipientsAsync`、`StartNotificationScheduler`、送信直前の再確認（`VerifyScheduledAsync`・`VerifyStartAsync`・`VerifyEventMailAsync`）が同じものを使う。現行の「行が無ければ Push は除かない・メールは送らない」は、従来のイベントの行としてそのまま残る。

### 2.5 既定を変えたとき

作成済みのイベントの行は変わらない（T64 設計どおり）。行の無い人（2.3）は Q39=A なら既定に追従する。これは「本人がまだそのイベントで選んでいない」状態の表示として画面に明記する（3.4）。

---

## 3. 「あなたへの通知」タブ

### 3.1 API 契約【提案】

いずれも実認証モードだけ（`MapSemEventCreation` 経由で登録。demo には存在しない）。通常セッションの本人だけで、キーは常にセッションの利用者（他人を指定する入力は無い）。順序・境界は `NotificationDefaultsEndpoints` と同じ：クエリ拒否 →（POST は本文 1KiB・Origin・CSRF）→ セッション（未認証 401・用途限定 403）→ 利用者別の流量（429）→ 入力検査（400）→ 処理。`Cache-Control: no-store`。

**読取** `GET /api/ui/events/{id}/notification-settings`

- 見えない／存在しないイベントは区別せず 404（`NotificationReader.IsVisible`。参加の有無は条件にしない＝開始通知の保存APIと同じ）。
- 従来のイベント：`{"mode":"legacy"}` だけを返す（200）。
- 新方式：

```json
{
  "mode": "event",
  "source": "event | default",
  "pushOpening": true, "pushPreparation": true, "pushPartStart": false,
  "mailOpening": false, "mailPreparation": false, "mailPartStart": false,
  "version": 3,
  "copiedFromDefaultAt": "2026-12-20T01:23:45Z | null",
  "changedAt": "… | null",
  "defaults": { "pushOpening": true, "…": "6つの bool", "version": 0 },
  "rules": { "opening": true, "preparation": false }
}
```

  - `source=default`・`version=0`・`copiedFromDefaultAt=null` は行が無い状態（2.3）。
  - `defaults` は本人の現在の既定（「デフォルトに戻す」で何が変わるかを画面に示すため）。
  - `rules` は管理者のルール（`EventPushRule`）が ON か。既存の通知読取（`/api/ui/events/{id}/notifications` の `rules`）でも本人に返している情報で、新たな公開範囲は増えない。
  - 他人の設定・端末・予約・送信記録は返さない。応答の鍵は固定集合で、JS は過不足を拒否する（既存の `keys(...)` 検査の流儀）。

**保存** `POST /api/ui/events/{id}/notification-settings`

- 本文：`{expectedVersion, pushOpening, pushPreparation, pushPartStart, mailOpening, mailPreparation, mailPartStart}` のちょうど7項目（`NotificationSettingsRules.Parse` をそのまま使う）。
- BEGIN IMMEDIATE の1トランザクションで：セッション再確認 → イベントが見えること → 新方式であること（従来なら 409 `code=legacy`）→ 版照合（不一致は 409 `code=version`。現在値は返さない）→ 行なしは INSERT（期待版0→`Version 1`、`CopiedFromDefaultAt=null`）／行ありは `UPDATE … WHERE Version=期待版`（`Version+1`。`CopiedFromDefaultAt` は変えない）。
- 応答は GET と同じ形（入力値の反響ではなく保存後の値）。監査行は作らない（T64-1 と同じ。本人の好み）。

**デフォルトに戻す** `POST /api/ui/events/{id}/notification-settings/reset`

- 本文：`{expectedVersion}` だけ。
- 既存の `ResetEventSettingAsync` に「新方式であること」の確認（従来なら 409 `code=legacy`）を足して使う。行ありは現在の既定で上書き（`Version+1`、`CopiedFromDefaultAt=ChangedAt=現在`）、行なしは期待版0のときだけコピーして行を作る。
- 応答は GET と同じ形。

**エラー語**（既存の文言を流用）

| 状態 | HTTP | 本文 |
|---|---|---|
| 未認証 | 401 | 「ログインしてください。」 |
| 用途限定セッション | 403 | `ProfileEditEndpoints.Session` の既存文言 |
| 見えない・存在しない | 404 | 「通知の対象が見つかりません。」（`StartNotificationEndpoints` と同じ） |
| 入力の形が違う | 400 | `JsonPostBoundary.InvalidInput`＋`code`（`body`・`expectedVersion`・項目名） |
| 版の競合 | 409 `code=version` | 「設定は他の操作で更新されています。開き直して最新の状態を確認してください。」 |
| 従来のイベントへの書込み | 409 `code=legacy` | 「このイベントは以前からの通知方式のため、ここでは変更できません。」（新規文言） |
| 流量 | 429 | 「時間をおいてお試しください。」 |
| その他 | 500 | 「保存できませんでした。時間をおいて再度お試しください。」 |

**冪等・結果不明**：操作Idは持たず、版で守る（既定APIと同じ）。同じ要求を再送すると2回目は 409 `version` になる。画面は通信失敗・形式違いの 200 などの「結果不明」では自動再送せず、GET で読み直し、`version` が期待版＋1で値が送った内容と一致すれば成功として表示する（U05「結果不明は自動再送しない」）。

**流量**：新しい利用者別の上限 `NotificationEventSettingsUserPermitLimit`（既定値は既定APIと同じ 30／窓）を `EventAdminOptions` に足す【提案】。GET は `EventDetailEndpoints.ReadPolicy`、POST は `EventCreationEndpoints.Policy`（既定APIと同じ）。

### 3.2 メール／Push の規則と画面上の説明

- 既定：メールは3種類とも OFF（オプトイン）。Push は開催ON・曲準備ON・曲開始OFF（オプトアウト）。値は `NotificationDefaults.Value` の1か所。
- 管理者の「送る／送らない」（`EventPushRule`）の内側でだけ効く（T64 設計の判断）。ルールが OFF の事柄は、本人が ON でも届かない。画面はその事柄の行に「このイベントでは管理者が送らない設定です」と出す（`rules`）。
- 曲開始は曲ごとの指定が起点（4.3）。曲開始の行には「曲ごとの指定（通知管理の『イベント別の開始通知』。T66 でタイムテーブルの列へ移す）がある曲だけ」と添える。
- Push を受けるには、この端末（ブラウザー）の登録が別に必要。タブには「この端末の Push 登録は通知管理で行います」と `#/notifications/manage` へのリンクを置く。タブからは許可要求・購読操作をしない（既存方針：許可要求は通知管理の明示操作だけ。`notification-view.js` 冒頭のコメント）。
- サーバーの Push 送信設定（VAPID）が無い環境では、`GET /api/ui/push/config` の `available:false` を見て「この環境では Push を送れません」と表示し、Push の ON を成功に見せない。

**Push の全体スイッチとの関係【事実】**

- 管理者の「任意通知の Push 配信」の全体スイッチ（`ManualNotificationPushActivation`）と、本人の「任意通知の Push を受け取らない」（`UserNotificationPreference.ManualPushOptedOut`）は、**任意通知（`ManualNotificationPushDelivery`）だけ**に効く（`NotificationWorker.cs` の `VerifyAsync`）。開催・準備・開始の Push（`EventPushDelivery`）の再確認（`VerifyScheduledAsync`・`VerifyStartAsync`）はどちらも見ない。
- したがって本タブの Push の ON／OFF とこれらのスイッチは独立。タブには「管理者が手で送るお知らせの受け取り設定は通知管理にあります」と一文で区別を書く【提案】。T64 の範囲でこの関係を変える要件は見当たらない。

### 3.3 画面の構成（製品側 `ProductUI` だけ。固定mockは変えない）

- 置き場所：`src/Sem.Web/ProductUI/event-view.js` の既存のタブ追加の流儀（チェックイン・当日進行・参加者への通知・バックアップ・代理登録と同じ）に合わせる。`<div class="tabs event-tabs" role="tablist">` に `data-ops-tab="my-notifications"`・`id="{prefix}-my-notifications-tab"` のボタンを足し、`.operations-pane` の `section.panel`（`role="tabpanel"`・`data-ops-pane="my-notifications"`）を足す。切替は既存の `opsDeactivate` を使う。
- 出す条件：実認証モードで、GET が 200 を返したときだけタブを足す（「自分のチェックインQR」と同じく、API が 404・未接続ならタブもパネルも出さない）。一般利用者・管理者の両方に出す（本人の設定なので）。位置は管理者向けの運営タブより前（「参加者名簿」の直後）【提案】。
- 従来のイベント（`mode=legacy`）：タブは出し、「このイベントは以前からの通知方式です（Push は従来どおり届き、メールは送られません）。曲ごとの開始通知は通知管理で設定できます」と説明し、表と保存ボタンは出さない【私の判断・覆せる】。
- 新方式：
  - 見出し「あなたへの通知」、説明1行（このイベントだけの設定であること）。
  - 表：行＝開催通知／曲準備通知／曲開始通知、列＝Push／メール。セルはチェックボックス（角丸・Space 操作・フォーカス表示は既存の共通スタイル）。管理者のルールが OFF の行は注記。
  - 状態の1行：`source=event` なら「既定からコピー：日時（その後変更あり／なし）」、`source=default` なら「いまは既定に従っています（このイベント用にはまだ保存していません）」。
  - ボタン：「変更を保存」（変更が無ければ無効）・「デフォルトに戻す」（既定と同じ値なら無効。押すと確認ダイアログで変わる項目を示してから送る）。
  - 結果：成功は既存の右上トースト。409 `version` は下書きを保ったまま「開き直す」ボタンで再取得。結果不明は 3.1 のとおり。
  - 状態はこのタブのクロージャのメモリだけ（Web Storage に保存しない）。イベント・利用者が変わったら破棄する（既存の `key` 比較の流儀）。
- タブ選択の記憶：既存の `selected()` は `main`／`roster` だけを覚え、運営タブは覚えない【事実：`event-view.js` 24行】。本タブもまずは既存と同じ扱いにし、記憶の拡張（U02）は別の課題として残す【私の判断】。

### 3.4 本人の既定の編集画面

既定を編集する画面が無いままだと、作成時のコピーも「デフォルトに戻す」も常に組込みの既定値になり、機能が実質的に確かめられません。T62（アカウント画面への統合）の前に、通知管理（`#/notifications/manage`、`notification-view.js`）へ既定の表（同じ3×2）を最小限に足す PR を先に入れることを提案します（T64 設計 55行の方針どおり。6 章 PR-1）。T62 ではこの表をアカウント画面へ移す。

---

## 4. 通知スケジューラ・ワーカーへの影響

### 4.1 `NotificationScheduler.CoreAsync` の Pending 取消（指摘の確認結果）

**事実（コード）**：`src/Sem.Web/Runtime/Delivery/NotificationScheduler.cs` 133〜138行で、Push の Pending を取り消す対象を

```csharp
db.Set<EventPushDelivery>().AsNoTracking().Where(d => d.EventId == eventId && d.Status == "Pending")
```

で読み、予約（`NotificationReservations`）に一致しないものを `Cancelled`／`Error="Changed"` にしています。**Kind の絞り込みが無い**ため、開始通知（`Kind="PartStart"`・`EntryId="start:{partId}"`）の Pending も対象に入ります。開始通知の EntryId は予約表に存在しないので、必ず「食い違い」と判定されます。メール側（141行）は `d.Kind != StartNotificationScheduler.Kind` で除いており、Push 側だけが漏れています。

**推測（実行では未確認）**：次の条件がそろうと、開始通知の Push が送られずに取り消されます。

1. そのイベントが `NotificationScheduler` の対象になっている（開催・準備のルールのどれかが ON、または取消されていない予約がある。50〜52行・83行）。
2. 開始通知の Pending が周期をまたいで残る。1周期の順序は `NotificationScheduler` → `StartNotificationScheduler` → 送信（`NotificationWorker.RunOnceAsync`）なので、作られた周期の初回送信は取消より後に走り、影響を受けない。残るのは、一時失敗の再試行（Transient：1分後）、送信設定なし（NotConfigured：1分後）、lease 切れでの差し戻し、1周期の claim 上限（50件）を超えた分。
3. 次の周期の先頭で `NotificationScheduler` が `Cancelled`（`Changed`）にする。その後の `StartNotificationScheduler` は「同じ指紋で取消済みの行は触らない」（121〜125行）ので復活しない。

結果として、開催・準備のルールが ON のイベントでは、開始通知の **再試行と上限超過分が失われる**。既存の検査（`tests/Sem.Notification.Checks/StartDeliveryChecks.cs` 314〜321行の Transient の検査）はルールを ON にしていないため、この組合せを確かめていません。

**修正【提案】**：134行の条件に `&& d.Kind != StartNotificationScheduler.Kind` を足す（メール側と同じ）。T65 本体とは独立の小さな修正として先に入れる（6 章 PR-0）。検査：ルール ON のイベントで開始通知を Transient にし、次の周期で再試行されて Accepted になること／開催・準備の Pending の取消は従来どおりであること。

### 4.2 本書の変更が配信に与える影響

- 作成時コピーで、新しいイベントには最初から行がある。Push の開催・準備は「行があり OFF なら除く」のままなので、既定が組込み値の人には挙動の差は無い。メールは「ON の行がある人だけ」なので、既定でメールを ON にした人には新しいイベントからメールが届く（これが T65 の目的）。
- 行の無い人（2.3）の扱いを Q39=A にする場合、`RecipientsAsync`・`MailRecipientsAsync`・`StartNotificationScheduler.ExpandMailAsync`・各再確認を 2.4 の共通関数へ置き換える。**従来のイベントでは結果が今と同じであること**（Push は除かない・メールは送らない）を検査で固定する。
- 設定の変更（OFF にした）は、送信直前の再確認で止まる（Push：`RecipientsAsync` を再評価、メール：`Recipient`）。ON にした場合は、予約が Due で期限内なら次の周期の展開で行が作られる。これは現行の仕組みのままで、新しい処理は要らない【事実：`CoreAsync` 148〜154行は毎周期 Due の予約を展開する】。

### 4.3 開始通知（PushPartStart／MailPartStart）と T66 の境界

**現状【事実】**

- 開始通知の起点は**曲ごとの指定**（`PartStartPreference`、通知管理の「イベント別の開始通知」から `POST /api/ui/events/{id}/notifications/starts/{rowId}`）。ON にした時点より後の実開始だけを送る（遡及しない）。
- Push：曲ごとの指定だけで送る。イベント単位の `PushPartStart` は見ない。
- メール：曲ごとの指定がある曲について、`MailPartStart` が ON の人だけ送る（イベント単位の開始設定だけでは送らない）。

**T65 で扱うこと【提案】**：タブの「曲開始」の行は、Push・メールそれぞれ「曲ごとの指定がある曲を、この方法でも受け取るか」のスイッチとして表示する。Push の側を実際に配信判定へ効かせるかは Q40 で確認する（推奨A：新方式のイベントでは効かせる。従来のイベントは今のまま）。

**T66 で扱うこと（本書の範囲外）**：曲ごとの指定の入口を、通知管理の一覧からイベントページのタイムテーブルの列へ移す（見せ方は T66 で案を作る）。T65 の間は通知管理の既存の入口をそのまま使い、タブからはそこへ案内する。曲ごとの指定の保存（`StartNotificationService`）・配信（`StartNotificationScheduler`）は T65 では変えない（Q40=A の場合の `PushPartStart` の判定追加を除く）。

---

## 5. migration の要否

**推奨：migration なし**（T64 設計 52行の見込みどおり）。

- 作成時コピー・API・画面・スケジューラの判定変更は、既存の2表の行の読み書きだけで実現できる。
- 新方式／従来の区別は 2.2 の不変条件（「そのイベントの行が1つ以上あるか」）で行う。

**比較した代案：明示的な印を持つ**

| 案 | 内容 | 利点 | 欠点 |
|---|---|---|---|
| 印なし（推奨） | 行の有無で区別 | migration・スナップショット分類の追加が無い。PR が小さい | 不変条件（従来のイベントに行を作らない）を全書込み経路で守る必要がある。検査で固定する |
| 新しい表 | `EventNotificationModes(EventId 主キー, AdoptedAt)` を作成時に1行 | 区別が明示的。将来「既存イベントを新方式へ切り替える」機能を足しやすい | 新しい migration。`scripts/migration_class_lib.py` の判定では表の追加だけなので `auto` 候補だが、`auto` が出せるのは適用前バックアップ保持のマージ後に限られる（`/sem-migration` 3a）。慎重には `manual` |
| イベントの列 | `SessionEvents` に NULL 可の列を追加 | 同上 | `SessionEvents` はイベント単位のスナップショット・ロールバックの対象。分類（`EventSnapshotCatalog.cs`）と復元の扱いを決め直す必要があり、影響が広い |

代案を採る場合の影響ファイル（新しい表の案）：`src/Sem.Storage/Models/Core/PartStartPreferences.cs`（またはモデルの新ファイル）、`src/Sem.Storage/Data/ApplicationDbContext.cs`、`src/Sem.Storage/Data/Migrations/`（新 migration。既存は触らない）、`src/Sem.Storage/model-provenance.json`（`postBaselineChanges` と `models`）、`src/Sem.Hosting/migration-classes.json`（末尾に項目。推奨は `manual`）、`src/Sem.Hosting/EventSnapshotCatalog.cs`（分類「本人の個人設定」ではなく「イベントの構成」相当。戻さない）、`scripts/storage-source-checks.py`、`tests/Sem.Storage.Checks/Program.cs`、`docs/storage/FOUNDATION.ja.md`。

---

## 6. PR 分割（1接続＝1PR）と検査観点

ブラウザー検査（`scripts/*-browser.cjs`。`scripts/product-authentication-browser.cjs` から `SEM_FOCUSED_*` で集中実行）は **CI でのみ動く**前提で、ローカルでは .NET の検査と静的検査までを行い、ブラウザー検査は「CI で確認」と区別して報告する。

| PR | 内容 | 主な変更ファイル | 検査観点 |
|---|---|---|---|
| **PR-0** 修正 | 4.1 の Pending 取消に Kind の絞り込みを足す | `Runtime/Delivery/NotificationScheduler.cs` | `Sem.Notification.Checks`：ルール ON のイベントで開始 Push の Transient 再試行が取り消されず Accepted／claim 上限超過分も翌周期に送られる／開催・準備の食い違い取消は従来どおり。静的検査（`authentication-source-checks.py` 等）は該当があれば追随 |
| **PR-1** 既定の表 | 通知管理へ「イベントの既定」（3×2）の表と保存を足す（既存 `GET/POST /api/ui/notification-defaults` へ接続。サーバー変更なし） | `ProductUI/notification-view.js`、`docs/ui/NOTIFICATION-DEFAULTS-CONNECTION.ja.md`（新規）、`scripts/notification-browser.cjs` | ブラウザー（CI・`SEM_FOCUSED_NOTIFICATIONS`）：表示・保存・409 で下書き保持と再取得・結果不明で自動再送しない・4幅×明暗・例外／外部通信／429 なし。T62 でアカウント画面へ移す前提 |
| **PR-2** 作成時コピーと実効規則 | 2.1 のコピー、2.2 の不変条件（従来のイベントに行を作らない）、2.4 の共通関数、GET で行を作らない変更、イベントごとの保存関数、Q40 の結果に応じた開始 Push の判定 | `Runtime/EventCreationService.cs`、`Runtime/NotificationSettingsService.cs`、`Runtime/Delivery/NotificationScheduler.cs`・`StartNotificationScheduler.cs`・`NotificationWorker.Scheduled.cs`・`NotificationWorker.Start.cs`・`NotificationWorker.EventMail.cs`、`docs/storage/FOUNDATION.ja.md`（使い方の記述） | `Sem.EventAdmin.Checks`：作成時に有効・確認済みの全員分の行（既定の行あり／なし）・無効／未確認の人は作らない・冪等再送で増えない・途中失敗で全体が巻き戻る・作成後の既定変更が行に影響しない。`Sem.Notification.Checks`：**従来のイベントの結果が変わらない**（Push 除外なし・メールなし・開始 Push は曲ごとだけ）、新方式で行あり／行なし（Q39）の宛先、送信直前の再確認でも同じ判定、不変条件（従来のイベントへの保存・リセット・読取で行が増えない） |
| **PR-3** タブの API | 3.1 の GET・POST・reset | `Runtime/NotificationEventSettingsEndpoints.cs`（新規）、`Runtime/EventCreationEndpoints.cs`（登録・流量の設定）、`docs/ui/NOTIFICATION-EVENT-TAB-CONNECTION.ja.md`（新規） | `Sem.EventAdmin.Checks`：本人だけ（他人の行を読めない・作らない）、見えない／存在しないは404で区別しない、legacy は GET が `mode` だけ・POST は 409 `legacy`、7項目の過不足・型違い・重複は400、409 `version`、同時保存は1つだけ成功、クエリ・本文過大・Origin・CSRF・401／403／429、応答の鍵の固定集合、ログ・応答に入力値を反響しない |
| **PR-4** タブの画面 | 3.3 の「あなたへの通知」タブ | `ProductUI/event-view.js`、`scripts/event-notification-tab-browser.cjs`（新規）＋ `product-authentication-browser.cjs` へ `SEM_FOCUSED_EVENT_NOTIFICATIONS`、`scripts/browser-ci-checks.py` の対応 | ブラウザー（CI のみ）：一般利用者・担当管理者・全体管理者でタブが出る／APIが404・demo では出さない、legacy の説明表示、保存・デフォルトに戻す（確認ダイアログ）・409 で下書き保持・結果不明で自動再送しない、管理者ルール OFF の注記、Push 未設定環境の表示、別イベント・別利用者への遅延応答を捨てる、タブ切替・キーボード操作、320／390／768／1440 幅×明暗、例外・外部通信・429 なし。固定mock資産は変えない（`scripts/mock-checks.py` が通ること） |

順序：PR-0 → PR-1 → PR-2 → PR-3 → PR-4。PR-0・PR-1 は互いに独立。PR-2 は Q39・Q40 の回答後。T66（曲ごとをタイムテーブルの列へ）と T62（アカウント画面へ統合）は本書の後。

実機でしか確かめられないもの（実端末への Push 到達、実メールの受信）は、ダッシュボードの `verifications` に載せて利用者へ依頼する（質問にはしない）。

---

## 7. 利用者に確認が必要な未決事項

### Q39 イベントを作った後に登録を終えた人の、そのイベントでの通知設定

作成時のコピーは「その時点で登録済みの人」だけが対象です。後から招待で入った人には、そのイベントの設定の行がありません。

- **A（推奨）**：本人がそのイベントで保存するまでは、本人の**現在の**既定に従う（既定を変えると、まだ保存していないイベントにも反映される）。タブには「いまは既定に従っています」と表示する。
- B：初めて通知を送るかどうかを判断した時点の既定で固定する（サーバーが自動で行を作る。本人の保存と競合したときに「他の操作で更新されています」が出ることがある）。
- C：既定ではなく組込みの値（Push＝開催・曲準備ON、メール＝OFF）で扱う（本人が既定でメールを ON にしていても、タブで保存するまで届かない）。

### Q40 「曲開始」の Push を、イベントの設定でも止められるようにするか

いま曲開始の Push は、曲ごとに ON にしたものが届き、イベント単位の「曲開始の Push」は使われていません（メールのほうはイベント単位の設定が ON のときだけ届きます）。要件の Push の既定は「曲開始OFF」です。

- **A（推奨）**：新しいイベントでは、曲ごとの指定に加えてイベントの「曲開始の Push」が ON のときだけ届く（メールと同じ扱い。既定は OFF なので、曲ごとに ON にした人はタブで「曲開始の Push」も ON にする。曲ごとに ON にしたのにイベント側が OFF のときは、タブと通知管理でそのことを表示する）。以前からのイベントは今のまま。
- B：今のまま（曲ごとに ON にすれば Push は届く。タブの「曲開始の Push」は表示しない、または「曲ごとの指定に従います」とだけ表示する）。
- C：イベントの「曲開始の Push」を ON にすると、本人が演奏する曲すべての開始を自動で通知する（曲ごとの指定は T66 で個別に外す）。

---

## 8. 私の判断（確認不要・覆せる）

- 新方式／従来の区別は migration を足さず、行の有無で行う（5章）。全書込み経路で「従来のイベントに行を作らない」を守り、検査で固定する。
- イベントごとの設定の GET は行を作らない（2.3）。T64 設計の「読むと遅延コピー」はこの点だけ変える。
- 従来のイベントでもタブは出し、編集できない理由を説明する（3.3）。タブを隠すより、なぜ設定できないかが分かるため。
- 作成時コピーの対象は有効・メール確認済みの全員とし、担当管理者・参加者に限らない。作成直後は参加者がいないため。
- 本人のイベント設定の変更は監査に載せない（T64-1 と同じ。本人の好みの変更で、管理者向けの履歴の対象外）。
- タブの選択の記憶（U02）は既存の運営タブと同じく今回は広げない。

## 9. 読んだもの

- Notion：要件の正本「要件・整合性・テスト観点」（F11・F13・U02）、統合タスク台帳（データソースの検索。T6x の行は該当なし）、「改修要望まとめ｜2026-12-12〜13」。
- ダッシュボードのデータ：`datasets/tasks`（T62・T64・T65・T66・T68）、`requests`（Q37・Q38＝使用済みの Q 番号の確認）。
- コード：`src/Sem.Web/Runtime/NotificationSettingsService.cs`・`NotificationDefaultsEndpoints.cs`・`EventCreationService.cs`・`EventCreationEndpoints.cs`（登録部分）・`NotificationReader.cs`・`StartNotificationEndpoints.cs`（文言）、`src/Sem.Web/Runtime/Delivery/NotificationScheduler.cs`・`StartNotificationScheduler.cs`・`NotificationWorker.cs`・`NotificationWorker.Scheduled.cs`・`NotificationWorker.Start.cs`・`NotificationWorker.EventMail.cs`、`src/Sem.Storage/Models/Core/PartStartPreferences.cs`、`src/Sem.Storage/Data/ApplicationDbContext.cs`（該当行）、`src/Sem.Hosting/EventSnapshotCatalog.cs`（該当行）、`src/Sem.Web/ProductUI/notification-view.js`・`event-view.js`（タブの部分）。
- 検査：`tests/Sem.EventAdmin.Checks/NotificationSettingsChecks.cs`・`tests/Sem.Notification.Checks/NotificationSettingsDeliveryChecks.cs`・`StartDeliveryChecks.cs`（該当箇所）・`tests/Sem.Storage.Checks/Program.cs`（該当行）。
- 文書：`docs/runtime/NOTIFICATION-CHANNELS-DESIGN.ja.md`・`NOTIFICATION-INVENTORY.ja.md`・`EVENT-ROLLBACK-EXECUTE-DESIGN.ja.md`（Q26）、`docs/storage/FOUNDATION.ja.md`（T64 の節）、`.claude/skills/sem-migration`・`sem-verify`・`sem-ui-connect`。

本書の作成にあたって、検査・ビルドは実行していません（4.1 の不具合は読んだコードからの推測で、再現は PR-0 の検査で行います）。

## 付録A. 利用者の回答（2026-12-17）

- **Q39=A**：イベント作成後に登録を終えた人は、その人が自分で保存するまで、その人の「現在の既定」に従う。**補足：保存前の既定値（利用者の既定の行が無いとき）は、システムの既定（組み込みの初期値）でよい。**
- **Q40=B**：イベント別の「曲開始Push」設定は、曲開始Pushの条件に加えない（現状どおり、曲ごとの指定だけで送る）。**補足（新しい要望）：曲の開始通知は「全曲一括」か「曲単位」の2択にする。全曲一括を選んだ場合は、曲単位の指定は選べないようにする。** この2択の置き場所（イベント別設定か、曲ごとの指定の画面か）と、既存の曲ごとの指定との関係は、T66 の設計で決める（未確定。確認が必要なら新しい質問にする）。

## 付記B（T65 PR-2：作成時のコピーと「従来のイベント」の保護）

- `EventCreationService.CreateCoreAsync` の同じ保存で、作成時点の有効・メール確認済みの全員へ `EventNotificationSettings` の行を足す（値＝本人の既定、行がなければ組込みの既定。Version 1・`CopiedFromDefaultAt`＝`ChangedAt`＝作成時刻）。途中で失敗すれば全体を巻き戻す（トリガー注入で検査）。
- 新方式のイベント＝そのイベントの行が1つ以上ある。`NotificationSettingsService` の遅延コピー・「デフォルトに戻す」（行なし）は、従来のイベント（行が1つもない）には行を作らず `Conflict`（`Code="legacy"`）を返す。API への対応（GET は `mode`、POST は 409 `legacy`）は PR-3。
- 未実施（後続）：2.3 の「行の無い人は現在の既定に従う」（Q39=A）と、配信側の判定の共通関数化。この PR では配信の判定は変えていない（行がなければ Push は除かない・メールは送らない）。
- 検査：`Sem.EventAdmin.Checks`（`CreateChecks`・`NotificationSettingsChecks`）。実施：ローカルのみ。

## 付記C（T64 配信側への反映：Q39=Aの共通関数）

- `Runtime/Delivery/EventNotificationResolver.cs` を追加し、そのイベントでの本人の実効の設定を1か所で決める。従来のイベント（行が1つもない）は Push を除かず・メールは送らない。新方式のイベントは、本人の行があればその値、なければ本人の現在の既定（`UserEventNotificationDefaults`、無ければ組込みの既定）。読むだけで行は作らない。
- 使う場所：`NotificationScheduler.RecipientsAsync`（Push）・`MailRecipientsAsync`（メール）、`StartNotificationScheduler.ExpandMailAsync`（開始のメール展開）、`NotificationWorker.EventMail` の開始メールの送信直前の再確認。開催・準備のメールの再確認は `MailRecipientsAsync` を再評価するので同じ規則になる。Push の送信直前の再確認も `RecipientsAsync` 経由。
- 変えないもの：Q40=B（開始のPushは曲ごとの指定だけで決める）、migration、画面。
- 検査：`Sem.Notification.Checks`（`NotificationSettingsDeliveryChecks.DefaultFollowAsync` を追加。1399検査成功・ローカルのみ）。未実施：CI・実メール・実Push・実機。

