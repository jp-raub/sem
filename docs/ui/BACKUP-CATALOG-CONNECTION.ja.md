# バックアップ一覧（全保管の統合）と削除の接続

サービス管理「バックアップ管理」の「バックアップ一覧」用のAPI。日次の自動・手動・復旧前の退避・migration適用前・サービス設定の自動保管を1つの表にまとめ、1件ずつ消せる。イベント単位のスナップショット（`event-*`）は対象外（イベントページの担当）。画面は `#/admin/backups?f=list`（バックアップ一覧）。

## API（全体管理者だけ。実認証モードだけ。未認証401・一般/担当管理者403）

- `GET /api/ui/admin/backup-catalog` → `{state（disabled／unavailable／ready）, items[{id, reason, at, valid, bytes}], truncated}`。新しい順・最大200件。`id`＝名前の末尾32桁（名前・パスは返さない）、`reason`＝`auto`／`manual`／`pre-restore`／`pre-migrate`／`settings`、`at`＝取得時刻（UTC・UNIX秒）、`valid`＝検証済みの印がある（作成途中は false・サイズは null）。クエリ・本文は400。
- `POST /api/ui/admin/backup-catalog/delete` 本文は `{id, confirm:"削除"}` だけ（真偽値・別の語・不足・余計な項目は400）。**元に戻せない**。200 `{deleted:true}`、404（無い）、409（復旧の予約が有効／保存先が使用中／保存先なし）、500（消せなかった）。

## 安全側の扱い

- 消す前に、保存先のロック（ほかのバックアップ・復元と排他）を取り、直下の実ディレクトリ（リンクなし）だけを消す。リンクを含むものは消さない。印を先に消してから消すので、途中で失敗しても半端なものが検証済みには見えない。
- 復旧の予約が有効なあいだは、どれも消せない。
- 監査（`BackupDeleted`・実行者・種類と取得時刻（JST））に残す。名前・パスは書かない。
- 日次の自動を消すと、指定時刻を過ぎていれば次の周期で作り直される。

## 戻す操作（画面は一覧の操作メニューから）

- 設定の保管：`GET /api/ui/admin/service-settings-backups/{id}/preview`＋`POST …/restore`（確認の語「戻す」）。
- サービス全体のコピー：既存の `/api/ui/admin/service-restore`（コピー名の入力＋パスキー）。`id` は名前の末尾32桁と一致する。

## 検査（ローカルのみ。CI・実機は未実施）

`tests/Sem.Hosting.Checks`（`--part backup`。`BackupCatalogChecks.cs`）、`tests/Sem.EventAdmin.Checks`（`--service-settings-backup`）。

## 画面（`ProductUI/admin-users-view.js` の `SemServiceRestoreView`）

- バックアップ設定（`?f=settings`）：自動バックアップの実行時刻（`#backup-schedule`。`GET／POST /api/ui/admin/backup-schedule`・変更したときだけ保存ボタン・版の食い違いは入力を残して知らせる）、手動バックアップの説明、サービス設定の自動保管の説明。イベントページの「バックアップ」タブの時刻設定は、この画面の公開後に外す（別スレッド）。
- バックアップ一覧（`?f=list`）：`#cat-list`（取得時刻・取得理由・サイズ・操作）。既定は有効なものだけ。「無効なデータも表示する」で作成途中のものも出す（ロールバックは不可・削除は可）。操作は行ごとに「ロールバック」「削除」。
  - ロールバック（設定の保管）：試算 → 「戻す」と入力 → 実行。
  - ロールバック（サービス全体のコピー）：既存の確認（コピー名の入力＋同意＋パスキー）で復旧を予約する。版が違う・予約中・復旧前の退避が上限のときは押せない（理由を `title` に出す）。
  - 削除：「削除」と入力 → 実行。復旧の予約中は押せない。
- 既存の機能（サービス全体の復旧の説明・予約の取り消し・前回の結果・再起動の待機）は、一覧の枠にそのまま残す。
