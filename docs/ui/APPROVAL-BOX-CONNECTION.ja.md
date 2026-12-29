# 承認待ちボックス（管理者）

依頼：管理者の承認待ちを1か所で見て判断できるページ（りょうすけ 2026-12-27。案A：独立ページ、メニューは「サービス管理」の次、件数は名前の横）。mockは更新せず、`ProductUI/admin-users-view.js` の `SemApprovalsView` と `ProductUI/authentication.js` だけで行う。

## 範囲

- 経路 `#/admin/approvals`（全体管理者だけ。それ以外は権限の案内）。一覧だけを表示するメールボックス型。行（種類・誰の申請か・理由の冒頭・申請からの日数）を押すと、モーダル（`#approval-dialog`）に詳細と判断の操作が出る。`#/admin/approvals/<deletion|recovery|invitation>/<id>` はその申請のモーダルを直接開く（閉じると一覧のURLへ戻す。見つからなければ処理済みの案内）。
- 並べるもの：アカウントの削除、履歴の引き継ぎ（復旧）、招待リンクの依頼、本人による登録の取り消しの申請（`selfRelease`。全イベント分。行にイベント名・対象・理由を出し、モーダルで承認／却下。判断は既存の `POST /api/ui/events/{id}/my-release-requests/{requestId}/decision`）の確認待ち。担当管理者（全体管理者でないが、いずれかのイベントの担当。2026-12-29 りょうすけ「自分が関わるものだけ見せたい」）にもこのページを開き、**自分が担当するイベントの取り消しの申請だけ**を一覧・件数に出す（絞り込みはサーバー側。ほかのイベント・アカウント削除・復旧・招待の依頼は存在も件数も見せない）。担当イベントが無い通常の利用者は403。メニューの表示は `/api/auth/session` の `managesEvents`（担当イベントが1つ以上あるか。権限の詳細は返さない）で決める。通知（受信箱・Push・メール）のリンクは `#/admin/approvals/selfRelease/<id>`。申請の古い順。一覧には判断の操作を出さない。
- 判断（モーダルの中）：削除・復旧はその場で承認／却下（承認は確認のチェックが必須）。既存の `POST .../account-deletions/{id}/decision`・`.../account-recoveries/{id}/decision` をそのまま使う。招待もその場で、許可／拒否とコメント（任意・500字まで）を選んで確定する（既存の `POST ./api/ui/administration/invitations/requests/{id}/decision`。結果不明の再送は同じ操作番号）。権限・メール不可の拒否・監査・本人への通知は変えない。
- 判断後はモーダルが閉じ、一覧から消える。記録は監査履歴に残る。
- 旧置き場の削除：ユーザー一覧（`#/admin/accounts`）の `#admin-deletion-slot`・`#admin-recovery-slot` と、メニューの「アカウント削除の承認」を外した。招待管理（`#/invitations/manage`）の依頼の表は、履歴として残す（判断の入口は承認待ちボックスと同じ画面）。

## API（実認証モードだけ。demoには存在しない）

| 経路 | 内容 |
| --- | --- |
| `GET /api/ui/administration/approvals` | 全体管理者だけ。3種類の確認待ちを申請の古い順に（各種類100件まで）。メール・ハッシュ・復旧キーは出さない |
| `GET /api/ui/administration/approvals/count` | 件数だけ（メニュー用。種類ごとに100件までで数える） |

## メニュー・通知

- メニューの「承認待ちボックス」（サービス管理の次）の横に件数。取得できないときは件数を出さない（0件とは見せない）。60秒以内は取り直さない。
- 受信箱の通知文は「メニューの『承認待ちボックス』で…」へ変更。
- プッシュ：管理者向けの通知（kind=admin）は専用tag（`sem-push-admin`）で表示し、クリックで `/#/admin/approvals` を開く。URLは本文から取らず、固定の接頭辞（`/`・`/#/admin/approvals`）と、本文の `ref`（`deletion|recovery|invitation` / 英数・ハイフン64字まで。サーバーが申請から解決し、worker が厳密に再検査）だけ。`ref` が正しければ tag を `sem-push-admin:<ref>` にし、クリックで `/#/admin/approvals/<ref>`（その申請のモーダル）を開く。解決できない・形が違うときは一覧を開く。
- メール：承認依頼のメールの末尾に「承認待ちボックスで開く（要ログイン）：<公開オリジン>/#/admin/approvals/<ref>」を添える（2026-12-28 りょうすけの要望により、従来の「メールにURLを載せない」を承認依頼のメールだけ変更。申請者名・理由は載せない）。申請が処理済みなどで解決できない通知は、一覧のリンク（`/#/admin/approvals`）にする。公開オリジンが使えない構成は、メニューから開く案内の1行だけを添える。リンク先はログインと全体管理者の確認を通る。

## 検査と未確認

- ローカル実施：`scripts/approvals-browser.cjs`（`SEM_FOCUSED_ADMIN_NOTIFICATIONS=1` の段の末尾で実行。実製品ホスト・合成DB・仮想認証器）、`scripts/push-worker-checks.cjs`、`Sem.Authorization.Checks`、`Sem.AccountDeletion.Checks`、`Sem.Notification.Checks`、静的検査。
- 未確認：承認の成功（メール送信器が要る。検査はメール不可で断られることまで）、プッシュのクリックの実機・メールのリンクを押しての表示、CI、公開環境、人の受入。
