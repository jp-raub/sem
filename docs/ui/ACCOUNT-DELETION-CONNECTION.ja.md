# アカウントの削除（申請→全体管理者の承認→個人情報の消去）

要件の正本は Notion の要件・整合性・テスト観点。ここには、りょうすけの回答（案A：本体は完全消去、履歴だけ残す。2026-12-27）に基づく詳細要件、API、画面、検査の範囲を置く。復旧（削除済みアカウントの履歴を新しいアカウントへ引き継ぐ）は次のPR。

## 詳細要件

- **申請**：本人だけ（通常セッション）。理由は3〜500字。確認待ちは1人1件。取り消せる。全体管理者・特権アカウントは申請できない（先に権限を外す）。
- **承認**：全体管理者だけ。理由を読んで承認または却下する。**承認は復旧キーのメールが受理されたときだけ進む**（メール未設定・未受理なら何も消さず、承認を断る）。本人の申請を本人が判断することはできない。
- **復旧キー**：`SEM-XXXXX-XXXXX-XXXXX-XXXXX`（20字・100ビット）。承認時に本人の登録メールへ1通だけ送る（強制送付。画面・ログ・監査には出さない）。保存するのは用途接頭辞つきSHA-256だけ（`DeletedAccounts.RecoveryKeyHash`）。再発行しない。
- **消す情報**（承認時の1トランザクション）：メールアドレス・ログイン名・認証（パスキー等）・有効／権限、プロフィール・画像・回答・QR、通知の設定・端末・受信箱・送信待ち、イベントへの設問回答・コメント・イベント管理者の権限、進行中のメール変更・復旧の手続き。`AspNetUsers` の行は表示名以外を消去して残す（`Enabled=0`・ログイン名は `deleted:<利用者ID>`）。
- **残す情報（履歴）**：表示名と、参加登録・受付・演奏パートの割当・操作の記録など、`AspNetUsers` を参照する履歴。同じ利用者IDのまま残り、表示名で参照される。残す列の一覧は `tests/Sem.AccountDeletion.Checks`、消す列の一覧は `AccountDeletionService.Erased`。**新しい表に利用者IDの外部キーを足すと、検査が「未分類」で落ちる**（消すか残すかを決めて、どちらかへ足す）。
- **監査**：申請・取消・承認・却下を `Audits` へ残す（`AccountDeletionRequested`／`AccountDeletionCancelled`／`AccountDeleted`／`AccountDeletionRejected`。詳細は固定文言で、理由・メール・キーを書かない）。申請は全体管理者の受信箱へ、却下は本人の受信箱へ通知する。判断後は申請の理由を空へ消去する。
- **ユーザー一覧**：削除済みのアカウントは一覧に出さない（`DeletedAccounts` の行がある利用者）。

## 保存モデル（migration `AddAccountDeletion`）

表の追加だけ（既存の表・列・行は変えない）。`AccountDeletionRequests`（確認待ちは利用者ごとに1件の部分一意索引）・`DeletedAccounts`（利用者ごとに1行・復旧キーのハッシュは一意・復旧済みの記録列を持つ）。FKはすべて Restrict。イベントのスナップショットの対象外（認証区分）。区分は `manual`。**公開版では「マイグレーション適用」の対応が要る。**

## API（実認証モードだけ。demoには存在しない）

| 経路 | 内容 |
| --- | --- |
| `GET /api/ui/account/deletion` | 本人の状態（`none`／`pending`、申請できるか、できない理由） |
| `POST /api/ui/account/deletion/request` | `{reason}`。400（理由の長さ）・409（確認待ちあり）・403（全体管理者・特権） |
| `POST /api/ui/account/deletion/cancel` | `{}`。確認待ちを取り消す |
| `GET /api/ui/administration/account-deletions` | 全体管理者だけ。確認待ち（表示名・理由・申請日時）。最大100件 |
| `POST /api/ui/administration/account-deletions/{id}/decision` | 全体管理者だけ。`{decision:"approve"|"reject"}`。権限の確認（401／403）が入力検査（400）より先。メール未受理は409 |

## 画面

- マイアカウントの末尾に「アカウントの削除」の区画（`#my-deletion-slot`）。**開いたとき（details）に初めて状態を読む**（画面を開くたびのAPI呼び出しを増やさない。IP単位の読取上限に余裕がないブラウザー検査があるため）。説明（消える情報・残る情報・復旧の条件）→「申請する」→理由と確認チェック→申請中は取消。
- 管理者の承認・却下は「承認待ちボックス」（`#/admin/approvals`。[APPROVAL-BOX-CONNECTION](APPROVAL-BOX-CONNECTION.ja.md)）へ移した。ユーザー一覧の `#admin-deletion-slot` は廃止。
- 実装は `account-view.js` の末尾（`window.SemAccountDeletion`）。メニュー・画面構成の再編は別スレッドで進行中のため、区画の置き場所だけをこの2か所に限った。

## 検査

- `tests/Sem.AccountDeletion.Checks`（合成DB・記録用メール送信器）：全FK列の分類漏れ、申請・重複・取消・権限、メール未受理で何も消えないこと、承認での消去と履歴の保持、キーがハッシュだけで保存されること、監査に理由・メール・キーが出ないこと、却下。
- `tests/Sem.Storage.Checks`：直前migrationからの更新、2表だけの追加、制約。`tests/Sem.Authorization.Checks`：新経路の既定拒否。
- 画面は模擬APIでの動作確認（ブラウザー。申請・取消・承認、理由がHTMLとして解釈されないこと）。**製品ホスト・実認証・実メール・実機での確認は未実施。**
