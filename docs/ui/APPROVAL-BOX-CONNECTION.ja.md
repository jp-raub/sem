# 承認待ちボックス（管理者）

依頼：管理者の承認待ちを1か所で見て判断できるページ（りょうすけ 2026-12-27。案A：独立ページ、メニューは「サービス管理」の次、件数は名前の横）。mockは更新せず、`ProductUI/admin-users-view.js` の `SemApprovalsView` と `ProductUI/authentication.js` だけで行う。

## 範囲

- 経路 `#/admin/approvals`（全体管理者だけ。それ以外は権限の案内）。`#/admin/approvals/<deletion|recovery|invitation>/<id>` はその申請へ移動して目立たせる（見つからなければ処理済みの案内）。
- 並べるもの：アカウントの削除、履歴の引き継ぎ（復旧）、招待リンクの依頼の確認待ち。申請の古い順。誰の申請か・理由（説明）・申請からの日数を出す。
- 判断：削除・復旧はその場で承認／却下（承認は確認のチェックが必須）。既存の `POST .../account-deletions/{id}/decision`・`.../account-recoveries/{id}/decision` をそのまま使う。招待もその場で、許可／拒否とコメント（任意・500字まで）を選んで確定する（既存の `POST ./api/ui/administration/invitations/requests/{id}/decision`。結果不明の再送は同じ操作番号）。権限・メール不可の拒否・監査・本人への通知は変えない。
- 判断後は一覧から消える。記録は監査履歴に残る。
- 旧置き場の削除：ユーザー一覧（`#/admin/accounts`）の `#admin-deletion-slot`・`#admin-recovery-slot` と、メニューの「アカウント削除の承認」を外した。招待管理（`#/invitations/manage`）の依頼の表は、履歴として残す（判断の入口は承認待ちボックスと同じ画面）。

## API（実認証モードだけ。demoには存在しない）

| 経路 | 内容 |
| --- | --- |
| `GET /api/ui/administration/approvals` | 全体管理者だけ。3種類の確認待ちを申請の古い順に（各種類100件まで）。メール・ハッシュ・復旧キーは出さない |
| `GET /api/ui/administration/approvals/count` | 件数だけ（メニュー用。種類ごとに100件までで数える） |

## メニュー・通知

- メニューの「承認待ちボックス」（サービス管理の次）の横に件数。取得できないときは件数を出さない（0件とは見せない）。60秒以内は取り直さない。
- 受信箱の通知文は「メニューの『承認待ちボックス』で…」へ変更。
- プッシュ：管理者向けの通知（kind=admin）は専用tag（`sem-push-admin`）で表示し、クリックで `/#/admin/approvals` を開く。URLは本文から取らず、固定の2つ（`/`・`/#/admin/approvals`）だけ。
- メール：本文にURLを載せない方針のため、リンクは付けていない（文面は受信箱の通知と同じ）。メールから直接開く動作は未対応。

## 検査と未確認

- ローカル実施：`scripts/approvals-browser.cjs`（`SEM_FOCUSED_ADMIN_NOTIFICATIONS=1` の段の末尾で実行。実製品ホスト・合成DB・仮想認証器）、`scripts/push-worker-checks.cjs`、`Sem.Authorization.Checks`、`Sem.AccountDeletion.Checks`、`Sem.Notification.Checks`、静的検査。
- 未確認：承認の成功（メール送信器が要る。検査はメール不可で断られることまで）、プッシュのクリックの実機、CI、公開環境、人の受入。
