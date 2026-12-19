# 通知オプトアウトの接続

利用者本人が、**管理者からの任意通知のPush**と**管理者向け日次ダイジェスト（メール）**を受け取るかどうかを、通知管理画面から切り替える接続。保存先は #293 で追加済みの `UserNotificationPreferences`（`UserId` 主キー・`ManualPushOptedOut`・`DailyDigestOptedOut`・`Version`・`ChangedAt`）。**migrationは追加しない**。新規JSファイル・`wwwroot`・`Program.cs` は変更しない（既存の `ProductUI/notification-view.js` を拡張）。**実Push・実メール・実DBには触れていない**（合成データ・一時SQLiteの検査だけ）。

行が無い＝**両方受け取る**（Version 0）。2つの項目は**同じ `Version`** で管理する。

## 読取

既存の `GET /api/ui/notifications` に次を追加した（イベント別の `GET /api/ui/events/{id}/notifications` も同じ共有形状）。新しいGETは作らない。

| 項目 | 内容 |
|---|---|
| `manualPush` | `{optedOut, version}`。任意通知のPush。常に含む |
| `dailyDigest` | `{optedOut}`、または `null`。日次ダイジェストの受信対象（全体管理者・担当管理者）だけ非null。対象外には項目自体を見せない |

- 受信対象の判定は、送信直前の再確認（`NotificationWorker.Digest.cs`）と同じ規則（全体管理者、または担当管理者のいずれか）。`NotificationPreferenceService.DigestEligibleAsync` に集約した。
- 本人の行だけを投影する（他人の設定・内部列は含めない）。

## 保存 API

`POST /api/ui/notification-preferences`（実認証モード＝`MapSemEventCreation` 経由だけ。demoには存在しない）。

- 本文は `{expectedVersion, manualPushOptedOut, dailyDigestOptedOut}` の**ちょうど3項目**（過不足・重複・型違いは400。固定コード `body`／`expectedVersion`／`manualPushOptedOut`／`dailyDigestOptedOut`。入力値は応答へ反響しない）。
- 応答は `{manualPush:{optedOut,version}, dailyDigest:{optedOut}|null}`。`Cache-Control: no-store`。
- 順序：クエリ文字列（400）→ 共通のPOST境界（CSRF・Origin・`application/json`・本文1KiB）→ 通常セッション（未認証401・用途限定403）→ IP別（既存の `sem-event-admin`）＋ユーザー別（`NotificationPreferenceUserPermitLimit`＝30回/窓の暫定値）の流量制限（429）→ 入力検査 → 保存。
- 保存は `BEGIN IMMEDIATE` の1トランザクション：通常セッションの再確認（有効・メール確認済み・SecurityStamp一致・セッション未失効）→ 版の照合 → **行なしは INSERT（`expectedVersion=0` → Version 1）**／行ありは `UPDATE ... WHERE UserId = 本人 AND Version = 期待版` の**行数確認**（Version+1）→ 監査 → コミット。期待版が現在の版と違えば **409 `version`**（現在値は返さない）。途中失敗は全体を巻き戻し、固定文言の500（例外本文を出さない）。
- 同じ値の再保存でも版は進める。`operationId` は持たない（版で十分）ため、結果不明の再実行は 409 になり得る（画面を開き直して最新を確認する）。
- 日次ダイジェストは受信対象だけが変更できる。**対象外の利用者が送った `dailyDigestOptedOut` は無視**し、保存済みの値を保つ（降格しても過去の選択は消さない。応答の `dailyDigest` は null）。
- 時刻は `TimeProvider` だけ。`ILogger`／`Console` は使わない。監査は種別（`NotificationPreferencesChanged`）と `EntityId=self` だけ（設定値・個人情報なし）。
- `UserNotificationPreferences` を書く経路は `NotificationPreferenceService` だけ（配信側は読むだけ）。静的検査で固定している。

## 配信への反映

- **任意通知のPush**：`ManualPushOptedOut` の利用者へは送らない。受付（`ManualPushPlanner`）で端末（Delivery）を作らず、Preparation の Outcome を `OptedOut`（端末0）にする。受付後にオプトアウトした場合も、送信直前の再確認（`NotificationWorker`）で `Suppressed／OptedOut` とし送らない。**受信箱（メッセージボックス）への配信は影響させない**（宛先行・既読は従来どおり）。`PushMode=Forced`（強制）の例外は [MANUAL-PUSH-MODE-CONNECTION](MANUAL-PUSH-MODE-CONNECTION.ja.md) で実装した（強制かつ強制した管理者が送信時点でも権限ありのときだけオプトアウトを無視する）。
- **日次ダイジェスト**：`DailyDigestOptedOut` の管理者へは送らない。送信直前の再確認で `Cancelled／OptedOut` として記録する（**送った扱いにしない**＝`Sent` にならない・`SentAt` なし）。オプトアウトしていない管理者の分は従来どおり。
- 任意通知Pushのオプトアウトは日次ダイジェストを止めず、日次ダイジェストのオプトアウトは任意通知Pushを止めない（別項目）。

## UI

`ProductUI/notification-view.js`（既存）の通知管理画面に「通知の受け取り設定」区画を追加した。

- 「管理者からの任意通知をPushで受け取る」「日次ダイジェスト（管理者向けのメール）を受け取る」（チェック＝受け取る。保存値 `optedOut` の反対）。日次ダイジェストは `dailyDigest` が null でない場合だけ表示。
- **下書き方式**：チェックを変えても「保存」を押すまで送信しない（未保存の旨を表示）。保存失敗（429・409・500・通信不能・形式不正の成功応答）でも**下書きを保ち**、日本語で原因と「まだ保存されていません」を表示する。成功応答は形・要求との一致・版（期待版+1）を厳密に検査し、一致しなければ成功扱いにしない。401はログインへ戻す。
- **任意通知メールの受け取り（T58 PR-2 画面）**：「管理者からの任意通知をメールでも受け取る」を追加。**オプトイン**（チェック＝受け取る。初期はオフ。Pushと向きが逆）。保存は同じ下書き・同じ保存ボタン・同じ版で、本文は `{expectedVersion,manualPushOptedOut,dailyDigestOptedOut,manualMail}` の4項目を常に送る。成功応答の `manualMail` が要求と一致しなければ成功扱いにしない。管理者がメールを選んだ任意通知だけが対象で、開催・曲準備・曲開始のメール設定とは別と画面に明示する。サーバー（保存・読取）はT58 PR-2のサーバー部分で実装済み。
- 読取応答の共有検証（`valid`）に `manualPush`・`dailyDigest` を追加した。形が不正な応答は表示せず読取失敗にする。
- 「保存しても、Pushの到達やメールの送信を保証するものではありません」と明示する。受信箱への配信には影響しない旨も表示する。

## 検査

- サーバー：`tests/Sem.EventAdmin.Checks/NotificationPreferenceChecks.cs`（認可・入力検査・行なし初回・409・版・同時保存・巻き戻し・変わる表の厳密確認・流量制限）。配信除外は `tests/Sem.Notification.Checks`（`WorkerChecks.OptOutAsync`・再確認の `OptedOut`、`DailyDigestChecks` の `OptedOut`）。
- 静的：`scripts/authentication-source-checks.py`（書込み経路・Tx・版条件・監査・流量・UIの保存呼び出し1か所・共有形状）。
- ブラウザー：`scripts/notification-browser.cjs` の「通知の受け取り設定（オプトアウト）」節。集中実行は `SEM_FOCUSED_NOTIFICATIONS=1`。

## 仮判断・未実施

- 版の競合時は現在値を返さず、再読込を促す（既存の保存APIと同じ）。`operationId` は持たない。
- 日次ダイジェストの項目の表示対象は「全体管理者または担当管理者」（送信直前の再確認と同じ）。
- `PushMode=Forced` と強制理由は [MANUAL-PUSH-MODE-CONNECTION](MANUAL-PUSH-MODE-CONNECTION.ja.md) で実装済み。送信記録の保持日数による削除は [NOTIFICATION-RETENTION-CONNECTION](NOTIFICATION-RETENTION-CONNECTION.ja.md) で実装済み（設定の保存API／UIは後続）。実機・公開応答・人の受入は未実施。
