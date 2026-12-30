# 操作履歴・監査履歴（サービス管理の「履歴」。サーバーと保存）

2026-12-29 りょうすけの修正事項。サービス管理の「履歴」を、**操作履歴**（システム上で行われた操作。5Wの列と、操作前後の状態データ）と**監査履歴**（全体管理者・担当管理者が承認・否認した申請の履歴）に作り直す。この文書は**サーバーと保存の接続**（API・書込み・保存）で、画面は後続のPR。**通知メール送信履歴は別の区画のまま残す。**

## 操作履歴

- `GET /api/ui/admin/audit`（全体管理者だけ。担当管理者・一般は同じ404）。問合せは `before`（「秒.行番号」）・`from`／`to`（日本時間の日付）だけ。1ページ200件。応答は `rows`・`truncated`・`next`。
- 行：`id`・`at`・`actorDisplayName`（**操作者**）・`scope`（操作項目1：システム／イベント）・`item`（操作項目2：システムは設定項目、イベントはイベント名）・`action`（操作内容）・`stateRecorded`。従来の `eventTitle`・`entityKind`・`entityLabel`・`detail` も残す。設定項目と操作内容は `OperationHistoryCatalog`（Actionから引く表）で決める。
- `GET /api/ui/admin/audit/{id}`：行に加えて `before`／`after`（項目名と値の組。無ければ null）。`stateRecorded=false` は「状態データそのものが無い」（導入前の行、または状態データをまだ残さない操作）。`before` が null で `stateRecorded=true` は新規作成、`after` が null は削除。
- 状態データ（`Audits.BeforeState`／`AfterState`）は `AuditState.Build` で組み立てる：キーの順を保った1段のJSON。秘密に当たる項目名（パスワード・トークン・鍵・ハッシュ・資格情報・メール・アドレスなど）は渡すと例外。値は制御文字を除き1値500字、全体4000字（超えるときは値を短くする）。**書くのは管理者が設定する本文だけ**で、私的回答・自由コメント本文・削除済みユーザーの個人情報は渡さない。
- **これから残す分だけ**：今回状態データを書くのは、サイト設定（サイト名・説明・保持日数・日次ダイジェストの時刻）とメール文面（件名・本文、共通項目の署名）の保存・既定に戻す操作。ほかの操作は後続のPRで1つずつ接続する（それまでは `stateRecorded=false`）。過去の分は残っていない。
- 操作者・担当管理者が削除済みアカウントのときは、表示名を出さず「削除済みユーザー」。

## 監査履歴

- `ApprovalRecords`（`docs/storage/FOUNDATION.ja.md`）：アカウントの削除・履歴の引き継ぎ・招待リンクの依頼・本人の登録取り消しの判断のたびに、判断と同じコミットで1行を書く。判断の前に、各申請の側が消去する申請理由をここへ写す。
- `GET /api/ui/admin/approval-history`（全体管理者だけ）：`before`／`from`／`to`。行は `at`（判断の時刻）・`applicant`・`summary`（申請事項）・`reviewer`（確認者）・`result`（Approved／Rejected）・`id`。`recordedSince` は最初の記録の時刻（それ以前の判断は残っていない）。
- `GET /api/ui/admin/approval-history/{id}`：`kind`・`requestedAt`・`eventTitle`・`applicantReason`・`applicantReasonErased`・`decisionReason`。申請者が削除済みのときは理由を出さず `applicantReasonErased=true`。

## 食い違い・未接続（要確認）

- 以前の回答 QRL1＝A（解除メール・監査に名前は入れない）と、今回の「申請者」「操作者」の列：列は指示どおり表示名で設けた。QRL1の対象である監査の `Detail`（登録解除の対象者）には、これまでどおり名前を入れない。削除済みユーザーは名前を出さない。
- **承認・否認の理由**：現在、理由を入力できるのは招待リンクの依頼の判断だけ。ほかの3種は判断の理由を入れる画面・APIが無いため `decisionReason` は null。入力欄の追加は承認待ちボックスの担当。
- 実DB・公開版・実機での確認は未実施（ユーザー作業。公開版にはmigrationの適用が要る）。
