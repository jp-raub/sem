# サービス設定の自動バックアップの接続

サービス管理の各項目を**編集・保存したとき**に、サービスの設定情報だけを自動でバックアップする。保管は作成から**7日間**で、件数の上限はない。一覧はバックアップ管理（`#/admin/backups`）で見られる。**画面から戻す機能は、この接続には含まない。** `wwwroot`（固定mock）・`model-provenance.json`・適用済みmigrationは変更せず、**migrationも不要**（DBの形は変えない。保管先は既存のバックアップ先 `SEM_BACKUP_DIRECTORY`）。実DB・実鍵・実volumeには触れていない（検査は合成DB・一時ディレクトリだけ）。

## 方式と、選んだ理由

| 案 | 内容 | 判断 |
|---|---|---|
| 全体バックアップを編集のたびに取る | 既存の `BackupRunner`（DB＋鍵の全体コピー）を呼ぶ | 採らない。DBには全イベント・全利用者が入り、編集のたびに丸ごと取ると、件数無制限×7日で容量が読めない。メールのパスワード（暗号化済み）・鍵まで増殖する |
| **設定の表だけをJSONに書き出す（採用）** | `settings-<時刻>-<乱数>/settings.json` ＋ `verified.json`。数十KB | 容量が小さく、件数無制限でも問題ない。人が読める。イベント・利用者・鍵を含まない |

- **対象の表**（`ServiceSettingsBackupCatalog.Tables`）：`ServiceSettings`（サービス名・説明・保持日数・日次ダイジェスト時刻）、`SiteThemePreferences`・`ThemeCatalogEntries`（サイトのテーマ）、`ProfileQuestions`（プロフィール設問）、`PartPresetStates`・`PartPresets`・`EventPresetSections`（イベントプリセット設定）、`MailTemplates`・`MailTemplateSettings`（メール文面）、`MailSettingsRevisions`・`MailSettingsState`（メール送信設定）、`BackupSchedules`（バックアップの実行時刻）。
- **含めないもの**：イベント・参加登録・利用者・プロフィールの回答・パスキー・受信箱・配信記録・監査・鍵・画像。管理者ごとの通知の受け取り方法（`AdminNotificationPreferences`）と利用者ごとの通知の既定も、サービスの設定ではなく個人の設定なので含めない。
- **秘密の扱い**：メール送信設定のパスワードは**値を書かない**（`ProtectedPassword` は固定語 `[omitted]` に置き換え、無ければ null）。既存の全体バックアップはDBを丸ごとコピーするため暗号化済みのパスワードを含むが、こちらは別の小さな保管なので、必要のないものは最初から入れない（方針は「秘密を出さない」に合わせた）。保管のディレクトリ・ファイルは自分だけが読める権限（700／600）。

## 取るタイミング

編集の入口ごとに処理を足さず、**DBへの書込み文**を見る（`ServiceSettingsChangeInterceptor`。EFの保存でも `ExecuteUpdate`／`ExecuteDelete` でも同じ。対象の表への INSERT／UPDATE／DELETE で、1行以上変わったときだけ）。入口が増えても漏れない。

1. 合図が来たら、**最後の合図から5秒**（保存が続く間は最長30秒）待ってから**1回だけ**取る（`ServiceSettingsBackupTrigger`）。続けて何項目保存しても1件にまとまり、保存の途中の状態は取らない。
2. 取る前に前回の保管と**内容を比べ**、同じなら作らない（`unchanged`。取り消された保存・パスワードだけの変更では積まない）。
3. 他のバックアップが保存先を使用中（`backup.lock`）なら失敗ではなく少し待ってやり直す（3回まで。それでも駄目なら標準エラーへ固定語1行 `SEM_SETTINGS_BACKUP_FAILED stage=…`）。
4. バックアップが失敗しても、**利用者の保存は成功のまま**（検知は保存を妨げない）。失敗した書きかけは自分で作ったものだけ消す。

## 7日の削除（他のバックアップに及ばない）

`BackupRetention.ApplyServiceSettings`：名前の時刻から7日を超えた**検証済みの `settings-*` だけ**を消す（「最大7日分」の指定どおり、最新の1件でも期限後は残さない。書きかけは作成から1時間後に掃除）。1時間ごとの見回しで、編集がなくても期限切れを消す。`auto-*`・`manual-*`・`pre-migrate-*`・`pre-restore-*`・`event-*`・形式外・リンクには触れない（検査で、30日前の各種コピーが無傷で残ることを確認）。`settings-*` は全体の一覧・復旧候補・残骸の数・日次の保持（自動7件・手動180日）に含まれない。

## API（読み取り専用）

`GET /api/ui/admin/service-settings-backups`（**全体管理者だけ**。担当管理者・一般は403、未認証401。実認証モードだけ。GETだけで削除・復元・更新の経路はない。専用の読取窓 `sem-backup-state`）。
応答＝`{state（disabled／unavailable／ready）, retentionDays（7）, items[{at（UNIX秒・UTC）, verified, bytes}]（新しい順・最大200件）, truncated}`。名前・パス・設定の値・例外本文は返さない。

## 画面

バックアップ管理（`#/admin/backups`）の「サービス設定の自動バックアップ」。説明（保存のたびに・7日・件数の上限なし・パスワードは含まない）と、最新30件（作成時刻・状態・サイズ）。**戻す・消す操作は出さず**、「画面から戻す機能はまだありません。下の復旧（サービス全体）とは別のものです」と明記する。未検証は「作成途中（使えません）」、読めないときは「保管されていないという意味ではありません」と表示し、成功に見せない。

## 画面から戻せるか

**戻せない（この接続では未実装）。** 保管は確認用の記録で、設定の値は `settings.json` に残る。サービス全体の復旧画面（[SERVICE-RESTORE-CONNECTION](SERVICE-RESTORE-CONNECTION.ja.md)）は全体コピー（`auto-*`・`manual-*`・`pre-*`）だけを候補にし、`settings-*` は候補に出ない。設定だけを戻す機能（保管から選び、現在の値との差分を見せて、版つきで書き戻す）は、戻す範囲・競合（版）・パスワードを含めない前提の扱いを決めてから、別の接続で行う。

## 検査（ローカルのみ。CI・実機・実volume・人の受入は未実施）

- `tests/Sem.Hosting.Checks/ServiceSettingsBackupChecks.cs`（`--part backup`）：書込み文の判定、作成・内容・秘密を書かないこと・権限、同内容は積まない、変更ごとに作る（件数上限なし）、7日保持と他の種類（自動・手動・更新前・復元前・イベント単位・形式外・リンク）に触れないこと、書きかけの掃除、失敗の注入（read／write／verify）、使用中（busy）、保存先なし、取消。
- `tests/Sem.EventAdmin.Checks/ServiceSettingsBackupChecks.cs`（`--service-settings-backup`）：実DBコンテキストでの検知（保存・ExecuteUpdate・ExecuteDelete・対象外の表・0行更新）、まとめ（5秒／30秒・時計の巻き戻り）、取得から保管まで、busyの再試行、1時間ごとの見回し、一覧API（全体管理者・担当管理者／一般403・未認証401・クエリ400・読むだけ・名前を返さない・保存先不変）、登録（未設定では何も入らない）。
- `scripts/backup-screen-browser.cjs`（`SEM_FOCUSED_BACKUP_SCREEN=1`）：一覧の表示・0件・未構成・読めない・形の合わない応答・31件目以降、戻す操作が出ないこと、一般の利用者には出ないこと。
