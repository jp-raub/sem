# GitHub Actionsの分類と運用

workflowは「いつ起動するか」で分ける。ファイル名は `<区分>-<内容>.yml`、Actionsの表示名は `<区分> / <内容>` とする。

## 恒常workflow

役目が終わらず、残し続けるもの。

| 起動のタイミング | 区分 | 表示名 | ファイル | 実行対象・目的 |
| --- | --- | --- | --- | --- |
| PR・main push（自動） | CI | `CI / 統合検証` | `main-integration.yml` | main向けPR、mainへのpush、手動実行。全体に共通する検証を実施し、変更範囲に応じて一部検査を選ぶ。 |
| PR・main push（関連ファイル変更時のみ） | CI | `CI / CD通知の安全性検証` | `ci-cd-wake.yml` | 通知機能や関連workflowの変更時に、通知コード・systemd連携を検証する。 |
| mainの統合検証が成功した後（連鎖） | CD | `CD / 検証済みイメージの公開` | `cd-image.yml` | 統合検証完了後の候補判定とイメージ公開。対象PRではCD契約・イメージを検証する。 |
| イメージ公開が成功した後（連鎖・手動） | CD | `CD / 公開版の通知・稼働確認` | `cd-observe.yml` | 正式候補の公開完了後、DXPへ認証付き通知を送り、公開URLの稼働版・readinessを待機・照合する。手動実行時は照合のみ。現在のmainの統合・公開が未完了または非成功で候補がまだ無い場合は `deferred`（失敗にせず通知もしない。固定語 `INTEGRATION_PENDING`／`INTEGRATION_NOT_SUCCESSFUL`／`PUBLICATION_PENDING`）とし、次の公開周期が観測する。公開版が候補の版で起動し、`/health/ready` が人の作業待ち（`migration-held`／`migration-failed`／`migration-applying`／`setup-pending`／`setup-applying`）を3回連続で返す場合は `human-wait`（成功扱いにせず、警告注釈を出して終了コード0）。`migration-refused`／`setup-failed` は失敗のまま。 |
| 人の操作（コメント・issue） | 運用 | `運用 / Claudeへの作業依頼` | `ops-claude.yml` | コメント等での明示的な `@claude` 指示に応じて起動する。 |
| 人の操作（ラベル付け） | 運用 | `運用 / ClaudeによるPRレビュー` | `ops-claude-review.yml` | PRに `ai-review` ラベルが付いた場合の任意レビュー。認証はSecret `CLAUDE_CODE_OAUTH_TOKEN`（値は文書・ログへ出さない）。実行が約2秒・費用0で異常終了するときは、トークンの無効・期限切れを先に疑い、`claude setup-token` で再発行して更新する（2026-12-26に更新後、実行の成功を確認）。マージ済みのPRへの再実行はコメントを付けない。 |

各機能の実装検証の多くは共通CIの変更範囲に応じたジョブ・stepに入っている。workflowが存在することと、すべてのPRで全stepが実行されたことは別である。実行条件と結果は各workflowの定義とActionsの実行結果で確認する。

## 単発workflow

特定の目的のために一時的に作るもの。起動は原則 `workflow_dispatch`（または対象パスを絞った `pull_request`）とし、恒常workflowの起動条件には混ぜない。

| 区分 | ファイル | 表示名 | 用途 |
| --- | --- | --- | --- |
| feat | `feat-<機能名>.yml` | `feat / <機能名>` | 開発中の機能の検証。 |
| temp | `temp-<目的>.yml` | `temp / <目的>` | 上記以外の一時的な調査・作業。 |

### 作るとき

先頭にコメントで次の3つを書く。PRにも同じ内容を残す。

```yaml
# 目的：何を確かめる／行うためのworkflowか
# 終了条件：何が済んだら削除するか
# 所有者：誰が削除まで見るか
```

### 役目を終えたとき

- 削除する。参照先・必須チェック・外部連携を確認してから消す。過去の実行履歴の保存期間はGitHubの設定・仕様に従う。
- `feat` の検証が継続的な回帰防止に必要なら、検査を共通CI（`main-integration.yml`）へ移してから削除する。恒常化する場合は `feat-` を外し、上の恒常workflowの区分（`ci-`・`cd-`・`ops-`）へ改名して、この表に加える。
- `temp` は残さない。

## テスト用workflowの運用

- 共通CIとCD通知の安全性検証は継続的な回帰防止に必要なため、テストが成功しても削除しない。後者は関連ファイルの変更時だけ実行する。
- 一時的な調査・検証用workflowの扱いは上の「単発workflow」に従う。

## 旧方式

旧実装向けの手動実行スタブ（`旧方式・参考 —`）は削除済み。機能別検証は現在の共通CIまたは上記のCI workflowを参照する。旧workflowの外部参照や手動実行は利用できなくなるが、過去の実行履歴はGitHubの保存期間・仕様に従う。

## ファイル名と表示名の変更

### ファイル名（パス）は変えない

`main-integration.yml`・`cd-image.yml` のパスは変更しない。`scripts/cd/updater.py`・`scripts/cd/release_gate.py` がGitHub APIでこのパスを指定して統合検証・公開の実行を照合する。実機（DXP）に導入済みの更新コードも同じパスを固定で参照する。そのため `main-integration.yml` だけは `ci-` の接頭辞を持たない例外とする。

### 表示名を変えるとき

表示名（`name:`）は実機の更新コードからは参照されない（パスとworkflow IDで照合する）。ただし次の参照があるため、同じ変更で更新する。

- `cd-image.yml`・`cd-observe.yml` の `workflow_run.workflows`（連鎖の起点の表示名）。
- `scripts/cd/observe_checks.py` の表示名の検査。
- このファイルと `deploy/CD-WAKE.ja.md` の記載。

ブランチ保護の必須チェックは変更前にリポジトリ設定で確認する。

## 公開後の確認

イメージ公開と実際の稼働版一致は別の結果。通知のHTTP 202は受理を意味し、更新完了ではない。DXP側は署名通知を起点として独立に候補を検証し、既存timerもフォールバックとして維持する。公開workflowが終了する前にDXP反映を待つと循環するため、公開後の独立workflowで照合する。公開URLの成功は応答した版の確認であり、全機能や全レプリカの受入ではない。
